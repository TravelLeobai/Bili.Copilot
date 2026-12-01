// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Richasy.BiliKernel.Bili.Search;
using Richasy.BiliKernel.Models;
using Richasy.BiliKernel.Models.Media;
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
        ISearchService service)
    {
        _service = service;
        _logger = this.Get<ILogger<VideoSearchSectionDetailViewModel>>();
        Sorts = [.. Enum.GetValues<ComprehensiveSearchSortType>()];
    }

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

        // 代次 +1：在飞的那次响应回来会被判定为过时并丢弃.
        // 刷新路径会自己把 _currentPage 归 1，这里只负责作废旧响应.
        _loadToken++;
        this.Get<DispatcherQueue>().TryEnqueue(DispatcherQueuePriority.Low, Items.Clear);
    }

    internal void SetFirstPageData(IReadOnlyList<VideoInformation> videos, int? initialOffset)
    {
        _canRequest = true;
        _currentPage = initialOffset;
        this.Get<DispatcherQueue>().TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            Items.Clear();
            _isPreventLoadMore = videos is null || videos.Count == 0;

            if (!_isPreventLoadMore)
            {
                foreach (var item in videos)
                {
                    if (Items.Any(p => p.Data.Equals(item)))
                    {
                        continue;
                    }

                    Items.Add(new VideoItemViewModel(item, VideoCardStyle.Search));
                }

                ListUpdated?.Invoke(this, EventArgs.Empty);
            }

            IsEmpty = Items.Count == 0;
        });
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
        try
        {
            IsLoading = true;
            var (videos, nextOffset) = await _service.GetComprehensiveSearchResultAsync(_keyword, _currentPage, Sort);

            // 期间用户点了刷新 / 切了排序：这份响应已经过时，整段丢掉.
            if (token != _loadToken)
            {
                return;
            }

            _currentPage = nextOffset;
            _canRequest = _currentPage != null;
            foreach (var item in videos)
            {
                if (Items.Any(p => p.Data.Equals(item)))
                {
                    continue;
                }

                Items.Add(new VideoItemViewModel(item, VideoCardStyle.Search));
            }

            ListUpdated?.Invoke(this, EventArgs.Empty);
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
