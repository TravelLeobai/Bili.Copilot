// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Richasy.BiliKernel.Bili.Search;
using Richasy.BiliKernel.Models;
using Richasy.BiliKernel.Models.Media;
using BiliCopilot.UI.Services.Kernel;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Models.Search;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 视频搜索分区详情视图模型.
/// </summary>
public sealed partial class VideoSearchSectionDetailViewModel : ViewModelBase, ISearchSectionDetailViewModel
{
    /// <summary>
    /// Initializes a new instance of the <see cref="VideoSearchSectionDetailViewModel"/> class.
    /// </summary>
    public VideoSearchSectionDetailViewModel(
        ISearchService service,
        IBiliCookiesResolver cookiesResolver)
    {
        _service = service;
        _cookiesResolver = cookiesResolver;
        _logger = this.Get<ILogger<VideoSearchSectionDetailViewModel>>();
        Sorts = [.. Enum.GetValues<ComprehensiveSearchSortType>()];
    }

    private readonly IBiliCookiesResolver _cookiesResolver;

    /// <inheritdoc/>
    public void Initialize(string keyword, SearchPartition partition)
    {
        Clear();
        Sort = ComprehensiveSearchSortType.Default;
        _keyword = keyword;
    }

    /// <inheritdoc/>
    public void Clear()
    {
        _keyword = string.Empty;
        IsEmpty = false;
        _isPreventLoadMore = false;
        _canRequest = false;

        // 代次 +1：在飞的那次响应回来会被判定为过时并丢弃，同时触发原生取消释放 Rust 请求.
        // 刷新路径会自己把 _currentPage 归 1，这里只负责作废旧响应.
        _loadToken++;
        var prevCts = Interlocked.Exchange(ref _loadCts, null);
        if (prevCts is not null)
        {
            try
            {
                prevCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                prevCts.Dispose();
            }
        }

        CancelInterestRerank();
        this.Get<DispatcherQueue>().TryEnqueue(DispatcherQueuePriority.Low, Items.Clear);
    }

    internal void SetFirstPageData(IReadOnlyList<VideoInformation> videos, int? initialOffset)
    {
        _canRequest = true;
        _currentPage = initialOffset;
        var token = _loadToken;
        this.Get<DispatcherQueue>().TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (token != _loadToken)
            {
                return;
            }

            Items.Clear();
            _isPreventLoadMore = videos is null || videos.Count == 0;

            if (!_isPreventLoadMore)
            {
                var added = AppendFilteredVideos(videos!);
                ListUpdated?.Invoke(this, EventArgs.Empty);
                ScheduleAiFilterIfNeeded(added, token);
                ScheduleInterestRerank(token);
            }

            IsEmpty = Items.Count == 0;
        });
    }

    private List<VideoInformation> AppendFilteredVideos(IReadOnlyList<VideoInformation> videos)
    {
        var added = new List<VideoInformation>();
        var filterLocal = AiVideoFilterService.IsEnabled;
        foreach (var item in videos)
        {
            if (filterLocal && AiVideoFilterService.ShouldHideLocal(item, out _))
            {
                continue;
            }

            if (Items.Any(p => p.Data.Equals(item)))
            {
                continue;
            }

            Items.Add(new VideoItemViewModel(item, VideoCardStyle.Search, notInterestedAction: OnNotInterestedVideo));
            added.Add(item);
        }

        return added;
    }

    private void OnNotInterestedVideo(VideoItemViewModel item)
    {
        if (Items.Remove(item))
        {
            IsEmpty = Items.Count == 0;
            ListUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    private void CancelInterestRerank()
    {
        var previous = Interlocked.Exchange(ref _interestCts, null);
        if (previous is null)
        {
            return;
        }

        try
        {
            previous.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            previous.Dispose();
        }
    }

    /// <summary>
    /// 搜索结果加载后按兴趣日志做一次 AI 重排；不阻塞列表先显示.
    /// </summary>
    private void ScheduleInterestRerank(int token)
    {
        if (!AiInterestRecommendationService.IsEnabled || Items.Count < 2)
        {
            return;
        }

        var snapshot = Items
            .Select(static p => p.Data)
            .Where(static p => p?.Identifier is not null)
            .ToList();
        if (snapshot.Count < 2)
        {
            return;
        }

        CancelInterestRerank();
        var cts = new CancellationTokenSource();
        _interestCts = cts;
        _ = RerankSearchResultsAsync(snapshot, token, cts.Token);
    }

    private async Task RerankSearchResultsAsync(
        IReadOnlyList<VideoInformation> snapshot,
        int token,
        CancellationToken cancellationToken)
    {
        try
        {
            var ordered = await AiInterestRecommendationService.RerankAsync(
                snapshot,
                "search",
                _logger,
                cancellationToken).ConfigureAwait(false);
            var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < ordered.Count; i++)
            {
                var id = ordered[i]?.Identifier.Id;
                if (!string.IsNullOrEmpty(id))
                {
                    rank[id] = i;
                }
            }

            if (cancellationToken.IsCancellationRequested || token != _loadToken)
            {
                return;
            }

            this.Get<DispatcherQueue>().TryEnqueue(() =>
            {
                if (cancellationToken.IsCancellationRequested || token != _loadToken)
                {
                    return;
                }

                var current = Items.ToList();
                var reordered = current
                    .Where(p => !AiInterestRecommendationService.IsNotInterested(p.Data?.Identifier.Id))
                    .OrderBy(p => rank.TryGetValue(p.Data.Identifier.Id ?? string.Empty, out var index) ? index : int.MaxValue)
                    .ToList();
                foreach (var item in reordered)
                {
                    item.RefreshAiRecommendation("search");
                }

                if (reordered.SequenceEqual(current))
                {
                    return;
                }

                Items.Clear();
                foreach (var item in reordered)
                {
                    Items.Add(item);
                }

                IsEmpty = Items.Count == 0;
                _logger.LogInformation("搜索结果已按兴趣日志重排（{Count} 条）", Items.Count);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "搜索结果兴趣重排失败");
        }
    }

    private void ScheduleAiFilterIfNeeded(List<VideoInformation> batch, int token)
    {
        if (batch.Count == 0 || !AiVideoFilterService.IsEnabled || !AiVideoFilterService.IsAutoMonitorEnabled)
        {
            return;
        }

        _ = FilterAddedVideosAsync(batch, token);
    }

    private async Task FilterAddedVideosAsync(List<VideoInformation> batch, int token)
    {
        try
        {
            var kept = await AiVideoFilterService.FilterAsync(batch, _logger);
            if (token != _loadToken)
            {
                return;
            }

            var keptIds = new HashSet<string>(
                kept.Select(static v => v.Identifier.Id).Where(static id => !string.IsNullOrEmpty(id))!,
                StringComparer.OrdinalIgnoreCase);

            var batchIds = new HashSet<string>(
                batch.Select(static v => v.Identifier.Id).Where(static id => !string.IsNullOrEmpty(id))!,
                StringComparer.OrdinalIgnoreCase);

            this.Get<DispatcherQueue>().TryEnqueue(() =>
            {
                if (token != _loadToken)
                {
                    return;
                }

                var removed = 0;
                for (var i = Items.Count - 1; i >= 0; i--)
                {
                    var id = Items[i].Data.Identifier.Id;
                    if (!string.IsNullOrEmpty(id) && batchIds.Contains(id) && !keptIds.Contains(id))
                    {
                        Items.RemoveAt(i);
                        removed++;
                    }
                }

                if (removed > 0)
                {
                    _logger.LogInformation("搜索结果 AI 过滤：已隐藏 {Count} 个视频", removed);
                    IsEmpty = Items.Count == 0;
                    ListUpdated?.Invoke(this, EventArgs.Empty);
                }
            });
        }
        catch (OperationCanceledException)
        {
            // 刷新或切换排序时主动取消.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "搜索结果 AI 过滤异常");
        }
    }

    [RelayCommand]
    private static async Task TryFirstLoadAsync() => await Task.CompletedTask;

    [RelayCommand]
    private async Task LoadItemsAsync()
    {
        if (!_canRequest || IsEmpty || _isPreventLoadMore || IsLoading || _currentPage == null)
        {
            return;
        }

        var token = _loadToken;
        _loadCts ??= new CancellationTokenSource();
        var ct = _loadCts.Token;
        try
        {
            IsLoading = true;
            // 统一三层路由：翻页/排序的视频搜索也优先走 Rust BiliKernel，失败回退原版.
            IReadOnlyList<VideoInformation> videos;
            int? nextOffset;
            var cookie = _cookiesResolver?.GetCookieString() ?? string.Empty;
            var rustSort = Sort switch
            {
                ComprehensiveSearchSortType.Play => 1,
                ComprehensiveSearchSortType.Danmaku => 2,
                ComprehensiveSearchSortType.Newest => 3,
                _ => 0,
            };
            var rustPage = _currentPage ?? 1;
            var rustHandled = await Task.Run(() =>
            {
                var ok = RustKernelBridge.TrySearchVideo(cookie, _keyword, rustPage, rustSort, out var rustVideos, out var rustNext, out var rustError, ct);
                return (ok, rustVideos, rustNext, rustError);
            }, ct);
            if (ct.IsCancellationRequested || token != _loadToken)
            {
                return;
            }

            if (rustHandled.ok)
            {
                videos = rustHandled.rustVideos;
                nextOffset = rustHandled.rustNext;
                _logger.LogInformation("Kernel 路由：search_video(page={Page},sort={Sort}) → rust（{Count} 条，next={Next}）", rustPage, rustSort, videos.Count, nextOffset);
            }
            else if (string.Equals(rustHandled.rustError, "cancelled", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            else
            {
                _logger.LogWarning("Kernel 路由：search_video(page={Page}) → legacy（rust 不可用：{Reason}）", rustPage, rustHandled.rustError);
                (videos, nextOffset) = await _service.GetComprehensiveSearchResultAsync(_keyword, _currentPage, Sort);
            }

            // 期间用户点了刷新 / 切了排序：这份响应已经过时，整段丢掉.
            if (token != _loadToken)
            {
                return;
            }

            _currentPage = nextOffset;
            _canRequest = _currentPage != null;
            var added = AppendFilteredVideos(videos);
            ListUpdated?.Invoke(this, EventArgs.Empty);
            ScheduleAiFilterIfNeeded(added, token);
            ScheduleInterestRerank(token);
        }
        catch (OperationCanceledException)
        {
            // 刷新或切换排序时主动取消，不锁死 _isPreventLoadMore.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加载视频搜索结果时出错.");

            // 过时的那次失败不该把 _isPreventLoadMore 锁死：锁住了排队中的那次就又被早退挡掉.
            if (token == _loadToken)
            {
                _isPreventLoadMore = true;
            }
        }
        finally
        {
            // 只有最新那次请求才收尾. 过时的那次此刻列表刚被清空，写 IsEmpty 会把「无结果」点亮，
            // 而刷新按钮的 IsEnabled 反绑在 IsEmpty 上，点亮了就再也点不动.
            if (token == _loadToken)
            {
                IsEmpty = Items.Count == 0;
            }

            IsLoading = false;

            // 刷新时排下的那一次，等这次真正结束之后再跑：既不会丢请求，也不会两份并列.
            if (_isReloadPending)
            {
                _isReloadPending = false;
                await LoadItemsAsync();
            }
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        this.Get<DispatcherQueue>().TryEnqueue(DispatcherQueuePriority.Low, async () =>
        {
            var keyword = _keyword;
            var isBusy = IsLoading;
            _currentPage = 1;
            Clear();
            _keyword = keyword;
            _canRequest = true;

            if (isBusy)
            {
                // 已有请求在飞：Clear 已经把列表清了、并作废了它，
                // 这里再调 LoadItemsAsync 只会被 IsLoading 早退挡掉（原来就这么变空白的）。
                // 先排一笔，等它在 finally 收尾后再拉.
                _isReloadPending = true;
                return;
            }

            await LoadItemsAsync();
        });

        await Task.CompletedTask;
    }

    [RelayCommand]
    private void ChangeSortType(ComprehensiveSearchSortType type)
    {
        if (Sort == type)
        {
            return;
        }

        Sort = type;
        RefreshCommand.Execute(default);
    }
}
