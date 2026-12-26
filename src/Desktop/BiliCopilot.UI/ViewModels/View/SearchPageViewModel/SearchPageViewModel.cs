// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Pages.Overlay;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Search;
using Richasy.BiliKernel.Models.Media;
using BiliCopilot.UI.Services.Kernel;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Models.Search;
using System.Diagnostics;

namespace BiliCopilot.UI.ViewModels.View;

/// <summary>
/// 搜索页面视图模型.
/// </summary>
public sealed partial class SearchPageViewModel : LayoutPageViewModelBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SearchPageViewModel"/> class.
    /// </summary>
    public SearchPageViewModel(
        ISearchService service,
        IBiliCookiesResolver cookiesResolver,
        ILogger<SearchPageViewModel> logger)
    {
        _service = service;
        _cookiesResolver = cookiesResolver;
        _logger = logger;
    }

    private readonly IBiliCookiesResolver _cookiesResolver;

    /// <inheritdoc/>
    protected override string GetPageKey()
        => nameof(SearchPage);

    /// <summary>
    /// 当前这次搜索的令牌. 每次 <see cref="SearchAsync"/> 自增，回来时比对；
    /// 旧搜索的响应晚到就直接丢弃，不会覆盖新结果、也不会把 <see cref="HasError"/> 写脏.
    /// </summary>
    private int _searchToken;

    [RelayCommand]
    private async Task SearchAsync(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return;
        }

        // 关键词和上次一样、而且上次确实搜出结果了，就不重复请求。
        // 上次失败（HasError）时必须放行，否则错误态上的「重试」会被这个 if 直接挡掉.
        if (keyword == Keyword && Sections is { Count: > 0 } && !HasError)
        {
            return;
        }

        if (keyword.StartsWith("av", StringComparison.InvariantCultureIgnoreCase))
        {
            var videoId = keyword[2..];

            // videoId should be a number.
            if (long.TryParse(videoId, out var id))
            {
                this.Get<NavigationViewModel>().Back();
                var video = new VideoInformation(new MediaIdentifier(videoId, default, default), default);
                new VideoItemViewModel(video, VideoCardStyle.Search).PlayCommand.Execute(default);
                return;
            }
        }
        else if (keyword.StartsWith("BV"))
        {
            try
            {
                var video = new VideoInformation(new MediaIdentifier(IdToolkit.Bv2Av(keyword).ToString(), default, default), default);
                this.Get<NavigationViewModel>().Back();
                new VideoItemViewModel(video, VideoCardStyle.Search).PlayCommand.Execute(default);
                return;
            }
            catch (Exception)
            {
                Debug.WriteLine("尝试解析BV号时失败.");
            }
        }

        Keyword = keyword;

        // 换关键词时不立刻把 Sections 清空：清空会让分类栏整条消失一帧（t56 实测），
        // 而新结果回来又要重建一次。这里保留上一轮的分区，等新结果到了再原子替换；
        // 请求失败时再清（见 catch 里的 HasError 分支），避免旧分区挂在新关键词下。
        HasError = false;

        // 抢一次令牌：连续输入/连续点重试时，后发起的那个才算数，同时原生取消上一轮 Rust 搜索请求.
        var token = ++_searchToken;
        var prevCts = Interlocked.Exchange(ref _searchCts, new CancellationTokenSource());
        if (prevCts is not null)
        {
            try
            {
                await prevCts.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                prevCts.Dispose();
            }
        }

        var ct = _searchCts!.Token;

        try
        {
            IsSearching = true;
            // 统一三层路由：视频综合搜索优先走 Rust BiliKernel（WBI）；失败才回退原版 BiliKernel.
            IReadOnlyList<VideoInformation> videos;
            int? nextVideoOffset;
            var cookie = _cookiesResolver?.GetCookieString() ?? string.Empty;
            var rustHandled = await Task.Run(() =>
            {
                var ok = RustKernelBridge.TrySearchVideo(cookie, keyword, 1, 0, out var rustVideos, out var rustNext, out var rustError, ct);
                return (ok, rustVideos, rustNext, rustError);
            }, ct);
            if (ct.IsCancellationRequested || token != _searchToken)
            {
                return;
            }

            if (rustHandled.ok)
            {
                videos = rustHandled.rustVideos;
                nextVideoOffset = rustHandled.rustNext;
                _logger.LogInformation("Kernel 路由：search_video(first) → rust（{Count} 条，next={Next}）", videos.Count, nextVideoOffset);
            }
            else if (string.Equals(rustHandled.rustError, "cancelled", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            else
            {
                _logger.LogWarning("Kernel 路由：search_video(first) → legacy（rust 不可用：{Reason}）", rustHandled.rustError);
                (videos, nextVideoOffset) = await _service.GetComprehensiveSearchResultAsync(keyword);
            }

            // 期间又发起了新的搜索：这次的结果已经过时，整段丢弃.
            if (token != _searchToken)
            {
                return;
            }

            var sections = new List<ISearchSectionDetailViewModel>
            {
                CreateVideoSection(videos, nextVideoOffset),
                CreateSection(SearchSectionType.Anime),
                CreateSection(SearchSectionType.Cinema),
                CreateSection(SearchSectionType.Live),
                CreateSection(SearchSectionType.User),
                CreateSection(SearchSectionType.Article),
            };
            Sections = [.. sections];
            SelectSection(Sections.FirstOrDefault());
            SectionInitialized?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            // 用户重新搜索或离开页面时主动取消，不点亮错误态.
        }
        catch (Exception ex)
        {
            // 首屏失败时原来只记日志，页面就停在一片空白上；现在标记出来，
            // 结果区渲染错误态 + 重试按钮（重试复用本命令）.
            // 只有仍然是「当前这次搜索」才允许把错误态点亮，否则旧请求会把新结果的界面写脏.
            if (token == _searchToken)
            {
                // 这次搜索失败了：上一轮的分区不能再留在栏里（它们属于旧关键词），
                // 清空后由错误态接管结果区。
                Sections = default;
                SelectedSection = default;
                HasError = true;
            }

            _logger.LogError(ex, "尝试获取搜索结果时失败.");
        }
        finally
        {
            if (token == _searchToken)
            {
                IsSearching = false;
            }
        }
    }

    /// <summary>
    /// 选择分区.
    /// </summary>
    [RelayCommand]
    private void SelectSection(ISearchSectionDetailViewModel section)
    {
        if (section is null || section == SelectedSection)
        {
            return;
        }

        SelectedSection = section;
        section.TryFirstLoadCommand.Execute(default);
    }

    private VideoSearchSectionDetailViewModel CreateVideoSection(IReadOnlyList<VideoInformation> videos, int? page)
    {
        var newSection = new VideoSearchSectionDetailViewModel(_service, _cookiesResolver);
        newSection.Initialize(Keyword, new SearchPartition(0, ResourceToolkit.GetLocalizedString(StringNames.Video)));
        newSection.SetFirstPageData(videos, page);
        return newSection;
    }

    private ISearchSectionDetailViewModel CreateSection(SearchSectionType type)
    {
        var sectionDetail = type switch
        {
            SearchSectionType.Anime or SearchSectionType.Cinema => (ISearchSectionDetailViewModel)new PgcSearchSectionDetailViewModel(_service),
            SearchSectionType.Live => new LiveSearchSectionDetailViewModel(_service),
            SearchSectionType.User => new UserSearchSectionDetailViewModel(_service),
            SearchSectionType.Article => new ArticleSearchSectionDetailViewModel(_service),
            _ => default
        };

        var partition = type switch
        {
            SearchSectionType.Anime => new SearchPartition(7, ResourceToolkit.GetLocalizedString(StringNames.Anime)),
            SearchSectionType.Cinema => new SearchPartition(8, ResourceToolkit.GetLocalizedString(StringNames.Cinema)),
            SearchSectionType.Live => new SearchPartition(4, ResourceToolkit.GetLocalizedString(StringNames.Live)),
            SearchSectionType.User => new SearchPartition(2, ResourceToolkit.GetLocalizedString(StringNames.User)),
            SearchSectionType.Article => new SearchPartition(6, ResourceToolkit.GetLocalizedString(StringNames.Article)),
            _ => default
        };

        sectionDetail?.Initialize(Keyword, partition);
        return sectionDetail;
    }
}
