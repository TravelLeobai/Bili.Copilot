// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.View;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Richasy.BiliKernel.Bili.Moment;
using Richasy.BiliKernel.Models.Moment;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.Items;

/// <summary>
/// 动态点赞者条目视图模型.
/// </summary>
public sealed partial class MomentUperSectionViewModel : ViewModelBase<MomentProfile>
{
    /// <summary>
    /// 每次往界面补多少张卡片（瀑布流没有虚拟化，一次建太多卡片和封面会卡）.
    /// </summary>
    private const int PageBatchSize = 12;

    /// <summary>
    /// Initializes a new instance of the <see cref="MomentUperSectionViewModel"/> class.
    /// </summary>
    public MomentUperSectionViewModel(MomentProfile data)
        : base(data)
    {
        _service = this.Get<IMomentDiscoveryService>();
        _logger = this.Get<ILogger<MomentUperSectionViewModel>>();
        IsTotal = data is null;
        Avatar = data?.User?.Avatar.Uri;
        Name = data?.User?.Name ?? ResourceToolkit.GetLocalizedString(StringNames.AllDynamic);
        HasUnread = data?.IsUnread ?? false;
    }

    private static bool CanFilter => Services.AiVideoFilterService.IsEnabled
        && Services.AiVideoFilterService.ApplyToComprehensiveMoment;

    private static bool CanMonitor => CanFilter && Services.AiVideoFilterService.IsAutoMonitorEnabled;

    private bool? _lastFilterMode;
    private bool? _lastMonitorMode;

    internal void InjectFirstPageData(MomentView momentView)
    {
        CancelPendingFilters();
        IsEmpty = false;
        _preventLoadMore = momentView.HasMoreMoments != true;
        _offset = momentView.Offset;
        _baseline = momentView.UpdateBaseline;
        this.Get<DispatcherQueue>().TryEnqueue(() =>
        {
            CancelPendingFilters();
            _allItems.Clear();
            Items.Clear();
            _lastFilterMode = CanFilter;
            _lastMonitorMode = CanMonitor;
            var added = new List<MomentInformation>();
            var filterLocal = CanFilter;
            foreach (var item in momentView.Moments)
            {
                if (filterLocal && Services.AiVideoFilterService.ShouldHideMomentLocal(item, out _))
                {
                    continue;
                }

                _allItems.Add(new MomentItemViewModel(item, MomentCardStyle.Comprehensive, ShowComment));
                added.Add(item);
            }

            _visibleCount = PageBatchSize;
            ApplyVisibleWindow();
            IsEmpty = Items.Count == 0 && _preventLoadMore;
            ListUpdated?.Invoke(this, EventArgs.Empty);

            if (added.Count > 0 && filterLocal && CanMonitor)
            {
                var ct = GetOrCreateFilterToken(out var generation);
                _ = FilterAddedMomentsAsync(added, generation, ct);
            }
        });
    }

    [RelayCommand]
    private async Task InitializeAsync()
    {
        if (Items.Count > 0 || _preventLoadMore)
        {
            return;
        }

        await LoadItemsAsync();
    }

    [RelayCommand]
    private void Refresh()
    {
        if (IsTotal)
        {
            throw new Exception("请在外层视图模型中刷新综合动态，以便更新 UP 列表");
        }

        if (Items.Count > 0)
        {
            _ = RefreshInPlaceAsync();
            return;
        }

        CancelPendingFilters();
        _offset = default;
        _baseline = default;
        IsEmpty = false;
        _preventLoadMore = false;
        _visibleCount = PageBatchSize;
        _allItems.Clear();
        Items.Clear();

        this.Get<DispatcherQueue>().TryEnqueue(DispatcherQueuePriority.Low, async () =>
        {
            await LoadItemsAsync();
        });
    }

    /// <summary>
    /// 原地刷新动态列表：保留现有卡片并叠加 shimmer，请求返回后原位替换内容并柔和淡出.
    /// </summary>
    internal async Task RefreshInPlaceAsync(Action<IReadOnlyList<MomentProfile>?>? onUsersRefreshed = null)
    {
        if (IsLoading || _isRefreshing)
        {
            return;
        }

        CancelPendingFilters();
        _isRefreshing = true;
        var oldIds = Items.Select(item => item.Data.Id).ToList();
        foreach (var item in Items)
        {
            item.IsRefreshing = true;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            IReadOnlyList<MomentInformation>? freshMoments = null;
            string? nextOffset = null;
            string? nextBaseline = null;
            var hasMore = false;

            if (IsTotal)
            {
                var view = await _service.GetComprehensiveMomentsAsync();
                if (view is not null)
                {
                    freshMoments = view.Moments;
                    nextOffset = view.Offset;
                    nextBaseline = view.UpdateBaseline;
                    hasMore = view.HasMoreMoments == true;
                    onUsersRefreshed?.Invoke(view.Users);
                }
            }
            else
            {
                var (moments, offset, more) = await _service.GetUserMomentsAsync(Data.User, default);
                freshMoments = moments;
                nextOffset = offset;
                hasMore = more && !string.IsNullOrEmpty(offset);
                if (HasUnread)
                {
                    HasUnread = false;
                }
            }

            if (freshMoments is not null)
            {
                var filterLocal = CanFilter;
                var newItems = new List<MomentItemViewModel>();
                var added = new List<MomentInformation>();
                var newlyHidden = false;
                foreach (var moment in freshMoments)
                {
                    if (filterLocal && Services.AiVideoFilterService.ShouldHideMomentLocal(moment, out _))
                    {
                        newlyHidden |= _allItems.Any(existing => existing.Data.Id == moment.Id);
                        continue;
                    }

                    newItems.Add(new MomentItemViewModel(moment, MomentCardStyle.Comprehensive, ShowComment));
                    added.Add(moment);
                }

                var hasNewContent = RefreshShimmerHelper.HasNewContent(
                    oldIds,
                    newItems,
                    item => item.Data.Id);
                // 刷新会取消旧的分析。即使上游没有新增，也要补完未完成的监测，
                // 并在本地规则移除了原有条目时更新列表。
                if (!hasNewContent && !newlyHidden && _lastFilterMode == filterLocal && _lastMonitorMode == CanMonitor)
                {
                    if (CanMonitor && added.Count > 0)
                    {
                        var ct = GetOrCreateFilterToken(out var generation);
                        _ = FilterAddedMomentsAsync(added, generation, ct);
                    }

                    _logger.LogInformation("综合动态上游无新增内容，取消 shimmer 并保留现有卡片");
                    return;
                }

                await RefreshShimmerHelper.EnsureMinDurationAsync(sw);

                this.Get<DispatcherQueue>().TryEnqueue(() =>
                {
                    _lastFilterMode = filterLocal;
                    _lastMonitorMode = CanMonitor;
                    _offset = nextOffset;
                    _baseline = nextBaseline;
                    _preventLoadMore = !hasMore;
                    _allItems.Clear();
                    _allItems.AddRange(newItems);
                    _visibleCount = Math.Max(PageBatchSize, Math.Min(Items.Count, _allItems.Count));
                    var target = Math.Min(_visibleCount, _allItems.Count);
                    RefreshShimmerHelper.ReconcileInPlace(Items, _allItems.Take(target).ToList());
                    IsEmpty = Items.Count == 0 && _preventLoadMore;
                    ListUpdated?.Invoke(this, EventArgs.Empty);

                    if (added.Count > 0 && filterLocal && CanMonitor)
                    {
                        var ct = GetOrCreateFilterToken(out var generation);
                        _ = FilterAddedMomentsAsync(added, generation, ct);
                    }
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "原地刷新动态列表失败，保留旧卡片");
        }
        finally
        {
            this.Get<DispatcherQueue>().TryEnqueue(() =>
            {
                foreach (var item in _allItems)
                {
                    item.IsRefreshing = false;
                }

                foreach (var item in Items)
                {
                    item.IsRefreshing = false;
                }

                _isRefreshing = false;
            });
        }
    }

    private bool _isRefreshing;

    [RelayCommand]
    private async Task LoadItemsAsync()
    {
        if (IsLoading || _preventLoadMore)
        {
            return;
        }

        try
        {
            IsLoading = true;
            if (IsTotal)
            {
                await LoadComprehensiveItemsAsync();
            }
            else
            {
                await LoadUperItemsAsync();
                if (HasUnread)
                {
                    HasUnread = false;
                }
            }
        }
        catch (Exception ex)
        {
            _preventLoadMore = true;
            _logger.LogError(ex, "加载动态列表失败.");
        }
        finally
        {
            IsEmpty = Items.Count == 0 && _preventLoadMore;
            IsLoading = false;
        }
    }

    private async Task LoadComprehensiveItemsAsync()
    {
        var view = await _service.GetComprehensiveMomentsAsync(_offset, _baseline);
        if (view is not null)
        {
            _offset = view.Offset;
            _baseline = view.UpdateBaseline;
            _preventLoadMore = view.HasMoreMoments != true;
            var added = new List<MomentInformation>();
            var filterLocal = CanFilter;
            foreach (var moment in view.Moments)
            {
                if (filterLocal && Services.AiVideoFilterService.ShouldHideMomentLocal(moment, out _))
                {
                    continue;
                }

                _allItems.Add(new MomentItemViewModel(moment, MomentCardStyle.Comprehensive, ShowComment));
                added.Add(moment);
            }

            ApplyVisibleWindow();
            ListUpdated?.Invoke(this, EventArgs.Empty);

            if (added.Count > 0 && filterLocal && CanMonitor)
            {
                var ct = GetOrCreateFilterToken(out var generation);
                _ = FilterAddedMomentsAsync(added, generation, ct);
            }
        }
    }

    private async Task LoadUperItemsAsync()
    {
        var (moments, offset, hasMore) = await _service.GetUserMomentsAsync(Data.User, _offset);
        _offset = offset;
        _preventLoadMore = !hasMore || string.IsNullOrEmpty(offset);
        if (moments is not null)
        {
            var added = new List<MomentInformation>();
            var filterLocal = CanFilter;
            foreach (var moment in moments)
            {
                if (filterLocal && Services.AiVideoFilterService.ShouldHideMomentLocal(moment, out _))
                {
                    continue;
                }

                _allItems.Add(new MomentItemViewModel(moment, MomentCardStyle.Comprehensive, ShowComment));
                added.Add(moment);
            }

            ApplyVisibleWindow();
            ListUpdated?.Invoke(this, EventArgs.Empty);

            if (added.Count > 0 && filterLocal && CanMonitor)
            {
                var ct = GetOrCreateFilterToken(out var generation);
                _ = FilterAddedMomentsAsync(added, generation, ct);
            }
        }
    }

    /// <summary>
    /// 取消当前分区尚未完成的 AI 动态过滤任务，并使旧结果失效.
    /// </summary>
    public void CancelPendingFilters()
    {
        Interlocked.Increment(ref _filterGeneration);
        var cts = Interlocked.Exchange(ref _filterCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }
    }

    private CancellationToken GetOrCreateFilterToken(out int generation)
    {
        generation = Volatile.Read(ref _filterGeneration);
        _filterCts ??= new CancellationTokenSource();
        return _filterCts.Token;
    }

    private async Task FilterAddedMomentsAsync(List<MomentInformation> batch, int generation, CancellationToken cancellationToken)
    {
        try
        {
            if (!CanMonitor || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var kept = await Services.AiVideoFilterService.FilterMomentsAsync(batch, _logger, cancellationToken);
            if (cancellationToken.IsCancellationRequested || generation != Volatile.Read(ref _filterGeneration))
            {
                return;
            }

            var keptIds = new HashSet<string>(
                kept.Select(static m => m.Id).Where(static id => !string.IsNullOrEmpty(id))!,
                StringComparer.OrdinalIgnoreCase);
            var batchIds = new HashSet<string>(
                batch.Select(static m => m.Id).Where(static id => !string.IsNullOrEmpty(id))!,
                StringComparer.OrdinalIgnoreCase);

            var removedIds = new HashSet<string>(batchIds.Where(id => !keptIds.Contains(id)), StringComparer.OrdinalIgnoreCase);
            if (removedIds.Count == 0)
            {
                return;
            }

            this.Get<DispatcherQueue>().TryEnqueue(() =>
            {
                if (!CanMonitor || cancellationToken.IsCancellationRequested || generation != Volatile.Read(ref _filterGeneration))
                {
                    return;
                }

                for (var i = _allItems.Count - 1; i >= 0; i--)
                {
                    if (!string.IsNullOrEmpty(_allItems[i].Data.Id) && removedIds.Contains(_allItems[i].Data.Id))
                    {
                        _allItems.RemoveAt(i);
                    }
                }

                for (var i = Items.Count - 1; i >= 0; i--)
                {
                    if (!string.IsNullOrEmpty(Items[i].Data.Id) && removedIds.Contains(Items[i].Data.Id))
                    {
                        Items.RemoveAt(i);
                    }
                }

                ApplyVisibleWindow();
                IsEmpty = Items.Count == 0 && _preventLoadMore;
                ListUpdated?.Invoke(this, EventArgs.Empty);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "AI 动态过滤失败");
        }
    }

    /// <summary>
    /// 已经加载、但还没铺到界面上的条目（等用户滚到底再补）.
    /// </summary>
    public bool HasHiddenItems => Items.Count < _allItems.Count;

    /// <summary>
    /// 再往界面补一批卡片（瀑布流滚到底时由界面调用）；没有更多就返回 <c>false</c>.
    /// </summary>
    /// <returns>是否真的补进来了新卡片.</returns>
    public bool LoadNextBatch()
    {
        if (Items.Count >= _allItems.Count)
        {
            return false;
        }

        _visibleCount = Math.Min(_allItems.Count, Items.Count + PageBatchSize);
        ApplyVisibleWindow();
        Serilog.Log.Information("动态哨兵（综合）：补到 {Shown}/{Total}", Items.Count, _allItems.Count);
        return true;
    }

    /// <summary>
    /// 把已加载条目里落在当前窗口内的那一段铺到界面上。
    /// 只往后追加，不动已有的卡片（<c>MomentWaterfall</c> 会按身份复用卡片，不会重建）.
    /// </summary>
    private void ApplyVisibleWindow()
    {
        var target = Math.Min(Math.Max(_visibleCount, 0), _allItems.Count);
        for (var i = Items.Count; i < target; i++)
        {
            Items.Add(_allItems[i]);
        }

        while (Items.Count > target)
        {
            Items.RemoveAt(Items.Count - 1);
        }
    }

    private void ShowComment(MomentItemViewModel item)
        => this.Get<MomentPageViewModel>().ShowCommentCommand.Execute(item.Data);
}
