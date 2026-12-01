// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Richasy.BiliKernel.Bili.Search;
using Richasy.BiliKernel.Models.Search;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// PGC搜索分区详情视图模型.
/// </summary>
public sealed partial class PgcSearchSectionDetailViewModel : ViewModelBase, ISearchSectionDetailViewModel
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PgcSearchSectionDetailViewModel"/> class.
    /// </summary>
    public PgcSearchSectionDetailViewModel(
        ISearchService service)
    {
        _service = service;
        _logger = this.Get<ILogger<PgcSearchSectionDetailViewModel>>();
    }

    /// <inheritdoc/>
    public void Initialize(string keyword, SearchPartition partition)
    {
        Clear();
        SectionType = (SearchSectionType)partition.Id;
        _partition = partition;
        IsEmpty = false;
        _canRequest = !IsEmpty;
        _keyword = keyword;
    }

    /// <inheritdoc/>
    public void Clear()
    {
        _partition = default;
        _keyword = string.Empty;
        _offset = default;
        IsEmpty = false;
        _canRequest = false;

        // 列表清了，游标也得回到第一页；否则刷新拉回来的是「上次的下一页」.
        // 代次 +1：在飞的那次响应回来会被判定为过时并丢弃.
        _loadToken++;
        this.Get<DispatcherQueue>().TryEnqueue(DispatcherQueuePriority.Low, Items.Clear);
    }

    [RelayCommand]
    private Task TryFirstLoadAsync()
        => Items.Count > 0 ? Task.CompletedTask : LoadItemsAsync();

    [RelayCommand]
    private async Task LoadItemsAsync()
    {
        if (!_canRequest || IsEmpty || IsLoading)
        {
            return;
        }

        var token = _loadToken;
        try
        {
            IsLoading = true;
            var (result, nextOffset) = await _service.GetPartitionSearchResultAsync(_keyword, _partition, _offset);

            // 期间用户点了刷新 / 重新搜索：这份响应已经过时，整段丢掉.
            if (token != _loadToken)
            {
                return;
            }

            _offset = nextOffset;
            _canRequest = !string.IsNullOrEmpty(_offset);
            foreach (var item in result)
            {
                if (Items.Any(p => p.Data.Equals(item.Season)))
                {
                    continue;
                }

                Items.Add(new SeasonItemViewModel(item.Season, SeasonCardStyle.Search));
            }

            ListUpdated?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"加载{SectionType}搜索结果时出错.");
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
        var keyword = _keyword;
        var partition = _partition;
        var isBusy = IsLoading;
        Initialize(keyword, partition);

        if (isBusy)
        {
            // 已有请求在飞：Initialize → Clear 已经把列表清了、并作废了它，
            // 这里再调 LoadItemsAsync 只会被 IsLoading 早退挡掉（原来就这么变空白的）。
            // 先排一笔，等它在 finally 收尾后再拉.
            _isReloadPending = true;
            return;
        }

        await LoadItemsAsync();
    }
}
