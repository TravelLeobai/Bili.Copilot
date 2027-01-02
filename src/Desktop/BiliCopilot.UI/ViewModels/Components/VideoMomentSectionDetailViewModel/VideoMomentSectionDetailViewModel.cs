// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Items;
using BiliCopilot.UI.ViewModels.View;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Richasy.BiliKernel.Bili.Moment;
using Richasy.BiliKernel.Bili.User;
using Richasy.BiliKernel.Models;
using Richasy.BiliKernel.Models.Media;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 视频动态分区详情视图模型.
/// </summary>
public sealed partial class VideoMomentSectionDetailViewModel : ViewModelBase, IMomentSectionDetailViewModel
{
    /// <summary>
    /// 每次往界面补多少张卡片（这个网格是两到三列，12 张差不多一屏）.
    /// </summary>
    private const int PageBatchSize = 12;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoMomentSectionDetailViewModel"/> class.
    /// </summary>
    public VideoMomentSectionDetailViewModel(
        IMomentDiscoveryService service)
    {
        _service = service;
        _logger = this.Get<ILogger<VideoMomentSectionDetailViewModel>>();
        _lastOpenedMomentId = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.LastOpenedMomentVideoId, string.Empty);
        _openedMarkStyle = SettingsToolkit.ReadLocalSetting(
            Models.Constants.SettingNames.MomentVideoOpenedMarkStyle,
            Models.Constants.MomentVideoOpenedMarkStyle.AccentBorder);
    }

    [RelayCommand]
    private async Task InitializeAsync()
    {
        if (_allItems.Count > 0 || _preventLoadMore)
        {
            return;
        }

        await LoadItemsAsync();
        await LoadUpersAsync();
        SaveLastTenMomentIds();
    }

    [RelayCommand]
    private void Refresh()
    {
        if (IsLoading || IsHistoryLoading || _areTimelineUpdatesSuspended || _isRefreshing)
        {
            return;
        }

        if (_allItems.Count > 0)
        {
            _ = RefreshInPlaceAsync();
            return;
        }

        CancelPendingFilters();
        _offset = default;
        _baseline = default;
        IsEmpty = false;
        _preventLoadMore = false;
        _rebuildPending = true;
        _visibleCount = PageBatchSize;
        _unwatched.Clear();
        Items.Clear();
        _allItems.Clear();
        _watchedTimeline.Clear();
        _momentIds.Clear();
        WatchedItems.Clear();
        IsWatchedEmpty = true;
        _timelineAnchor = null;
        _isAtTop = true;
        TimelineTip = null;
        _historyOffset = 0;
        _historyExhausted = false;
        _historyScannedThrough = DateTimeOffset.MaxValue;
        this.Get<DispatcherQueue>().TryEnqueue(DispatcherQueuePriority.Low, async () =>
        {
            await LoadItemsAsync();
            SaveLastTenMomentIds();
        });
    }

    private bool _isRefreshing;

    private async Task RefreshInPlaceAsync()
    {
        CancelPendingFilters();
        _isRefreshing = true;
        var oldItems = _allItems.ToList();
        var oldIds = oldItems.Select(item => item.Data.Id).ToList();
        foreach (var item in oldItems)
        {
            item.IsRefreshing = true;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var view = await _service.GetVideoMomentsAsync();
            if (view is not null)
            {
                var filterLocal = Services.AiVideoFilterService.IsEnabled;
                var newItems = new List<MomentItemViewModel>();
                var newIds = new HashSet<string>();
                var added = new List<Richasy.BiliKernel.Models.Moment.MomentInformation>();
                var oldById = new Dictionary<string, MomentItemViewModel>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in oldItems)
                {
                    var oldId = item.Data?.Id;
                    if (!string.IsNullOrEmpty(oldId))
                    {
                        oldById.TryAdd(oldId, item);
                    }
                }

                foreach (var moment in view.Moments)
                {
                    if (filterLocal && Services.AiVideoFilterService.ShouldHideMomentLocal(moment, out _))
                    {
                        continue;
                    }

                    if (newIds.Add(moment.Id))
                    {
                        // 同一条动态复用原 VM：卡片容器保持不变，shimmer 结束后原地露出的就是它；
                        // 只有真正新增的动态才创建新 VM.
                        var vm = oldById.TryGetValue(moment.Id, out var existing)
                            ? existing
                            : CreateItem(moment);
                        newItems.Add(vm);
                        added.Add(moment);
                    }
                }

                var hasNewContent = RefreshShimmerHelper.HasNewContent(oldIds, newIds, id => id);
                if (!hasNewContent)
                {
                    _logger.LogInformation("视频动态上游无新增内容，取消 shimmer 并保留现有卡片");
                    return;
                }

                await RefreshShimmerHelper.EnsureMinDurationAsync(sw);

                this.Get<DispatcherQueue>().TryEnqueue(() =>
                {
                    _offset = view.Offset;
                    _baseline = view.UpdateBaseline;
                    _preventLoadMore = view.HasMoreMoments != true;
                    _momentIds.Clear();
                    foreach (var id in newIds)
                    {
                        _momentIds.Add(id);
                    }

                    _allItems.Clear();
                    _allItems.AddRange(newItems);
                    _visibleCount = Math.Max(PageBatchSize, Math.Min(Items.Count, _allItems.Count));
                    _timelineAnchor = null;
                    _isAtTop = true;
                    TimelineTip = null;
                    SynchronizeWatchedItems();
                    IsEmpty = _allItems.Count == 0;
                    SaveLastTenMomentIds();
                    foreach (var item in oldItems)
                    {
                        item.IsRefreshing = false;
                    }

                    foreach (var item in _allItems)
                    {
                        item.IsRefreshing = false;
                    }

                    ListUpdated?.Invoke(this, EventArgs.Empty);

                    if (added.Count > 0 && filterLocal && Services.AiVideoFilterService.IsAutoMonitorEnabled)
                    {
                        var ct = GetOrCreateFilterToken(out var generation);
                        _ = FilterAddedMomentsAsync(added, generation, ct);
                    }
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "原地刷新视频动态失败，保留旧卡片");
        }
        finally
        {
            this.Get<DispatcherQueue>().TryEnqueue(() =>
            {
                // 刷新成功后 _allItems 已经换成新的 VM；旧卡片的容器可能还被 ItemsRepeater
                // 复用着，所以新旧两份都要清掉，否则旧 VM 的 IsRefreshing 会一直为 true，
                // 表现为只露出一两张新卡片、其余卡片一直停在 shimmer.
                foreach (var item in oldItems)
                {
                    item.IsRefreshing = false;
                }

                foreach (var item in _allItems)
                {
                    item.IsRefreshing = false;
                }

                _isRefreshing = false;
            });
        }
    }

    [RelayCommand]
    private async Task LoadUnwatchedItemsAsync()
    {
        // 还有没铺出来的卡片时先别去拉新数据：列表只有一屏高，「到底了」的判定会一直成立，
        // 后台就会一页接一页把整条动态拉干净；等用户滚到底把这一批补完再去拿下一页.
        if (HasHiddenItems)
        {
            return;
        }

        // 左侧空了以后由右侧滚动触发加载，避免空列表自动拉完整条动态.
        if (Items.Count > 0 || _allItems.Count == 0)
        {
            await LoadItemsCommand.ExecuteAsync(null);
        }
    }

    [RelayCommand]
    private async Task LoadItemsAsync()
    {
        if (IsEmpty || IsLoading || IsHistoryLoading || _preventLoadMore || _areTimelineUpdatesSuspended)
        {
            return;
        }

        try
        {
            IsLoading = true;
            var view = await _service.GetVideoMomentsAsync(_offset, _baseline);
            if (view is not null)
            {
                _offset = view.Offset;
                _baseline = view.UpdateBaseline;
                _preventLoadMore = view.HasMoreMoments != true;
                var added = new List<Richasy.BiliKernel.Models.Moment.MomentInformation>();
                var filterLocal = Services.AiVideoFilterService.IsEnabled;
                foreach (var moment in view.Moments)
                {
                    if (filterLocal && Services.AiVideoFilterService.ShouldHideMomentLocal(moment, out _))
                    {
                        continue;
                    }

                    if (_momentIds.Add(moment.Id))
                    {
                        _allItems.Add(CreateItem(moment));
                        added.Add(moment);
                    }
                }

                SynchronizeWatchedItems();

                if (added.Count > 0 && filterLocal && Services.AiVideoFilterService.IsAutoMonitorEnabled)
                {
                    var ct = GetOrCreateFilterToken(out var generation);
                    _ = FilterAddedMomentsAsync(added, generation, ct);
                }
            }
            else
            {
                _preventLoadMore = true;
            }
        }
        catch (Exception ex)
        {
            _preventLoadMore = true;
            _logger.LogError(ex, "加载动态列表失败.");
        }
        finally
        {
            IsEmpty = _allItems.Count == 0;
            IsLoading = false;
        }

        await SynchronizeHistoryAsync();
        ListUpdated?.Invoke(this, EventArgs.Empty);

        if (_rebuildPending)
        {
            // 刷新后整批重来：通知界面把卡片元素从零重建，避免回收元素留着上一条的封面/头像.
            _rebuildPending = false;
            ItemsRebuilt?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// 取消尚未完成的 AI 视频动态过滤任务，并使旧结果失效.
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

    private async Task FilterAddedMomentsAsync(
        List<Richasy.BiliKernel.Models.Moment.MomentInformation> batch,
        int generation,
        CancellationToken cancellationToken)
    {
        try
        {
            var kept = await Services.AiVideoFilterService.FilterMomentsAsync(batch, _logger, cancellationToken);
            if (cancellationToken.IsCancellationRequested || generation != Volatile.Read(ref _filterGeneration))
            {
                return;
            }

            var keptIds = new HashSet<string>(
                kept.Select(static m => m.Id).Where(static id => !string.IsNullOrEmpty(id))!,
                StringComparer.OrdinalIgnoreCase);
            var removedIds = new HashSet<string>(
                batch.Select(static m => m.Id).Where(id => !string.IsNullOrEmpty(id) && !keptIds.Contains(id))!,
                StringComparer.OrdinalIgnoreCase);
            if (removedIds.Count == 0)
            {
                return;
            }

            this.Get<DispatcherQueue>().TryEnqueue(() =>
            {
                if (cancellationToken.IsCancellationRequested || generation != Volatile.Read(ref _filterGeneration))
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

                SynchronizeWatchedItems();
                IsEmpty = _allItems.Count == 0;
                // 过滤删除后通知界面重新检查布局/补批次，避免 ItemsRepeater 留下空列或缺口.
                ListUpdated?.Invoke(this, EventArgs.Empty);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "AI 视频动态过滤失败");
        }
    }

    private void ShowComment(MomentItemViewModel item)
        => this.Get<MomentPageViewModel>().ShowCommentCommand.Execute(item.Data);

    /// <summary>
    /// 切换头像条选中的 UP 主，null 或全部动态表示不过滤.
    /// </summary>
    [RelayCommand]
    private void SelectUper(MomentUperSectionViewModel? item)
        => SelectedAuthor = item is null || item.IsTotal ? null : item.Name;

    partial void OnSelectedAuthorChanged(string? value)
        => SynchronizeWatchedItems();

    private async Task LoadUpersAsync()
    {
        if (Upers.Count > 0)
        {
            return;
        }

        try
        {
            Upers.Add(new MomentUperSectionViewModel(default));
            var response = await _service.GetComprehensiveMomentsAsync();
            if (response?.Users is not null)
            {
                foreach (var user in response.Users)
                {
                    Upers.Add(new MomentUperSectionViewModel(user));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加载关注 UP 主头像列表失败.");
        }
    }

    /// <summary>
    /// 更新最近打开标记的显示样式.
    /// </summary>
    public void SetOpenedMarkStyle(Models.Constants.MomentVideoOpenedMarkStyle style)
    {
        _openedMarkStyle = style;
        foreach (var item in _allItems)
        {
            item.OpenedMarkStyle = style;
        }
    }

    private MomentItemViewModel CreateItem(Richasy.BiliKernel.Models.Moment.MomentInformation data)
    {
        return new MomentItemViewModel(data, Models.Constants.MomentCardStyle.Video, ShowComment, MarkOpened)
        {
            IsLastOpened = data.Id == _lastOpenedMomentId,
            OpenedMarkStyle = _openedMarkStyle,
        };
    }

    private void MarkOpened(MomentItemViewModel openedItem)
    {
        _lastOpenedMomentId = openedItem.Data.Id;
        SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.LastOpenedMomentVideoId, _lastOpenedMomentId);
        foreach (var item in _allItems)
        {
            item.IsLastOpened = ReferenceEquals(item, openedItem);
        }
    }

    private void SaveLastTenMomentIds()
    {
        var momentIds = _allItems.Take(10).Select(p => p.Data.Id).ToList();
        var lastTenMomentIds = string.Join(',', momentIds);
        SettingsToolkit.WriteLocalSetting(Models.Constants.SettingNames.LastTenMomentIds, lastTenMomentIds);
    }

    /// <summary>
    /// 按本地和云端观看记录重新划分动态，两侧共用同一条时间线.
    /// </summary>
    public void SynchronizeWatchedItems()
    {
        if (_areTimelineUpdatesSuspended)
        {
            _hasDeferredWatchedUpdate = true;
            return;
        }

        _unwatched.Clear();
        _watchedTimeline.Clear();
        for (var i = 0; i < _allItems.Count; i++)
        {
            var item = _allItems[i];
            if (SelectedAuthor is not null && !string.Equals(item.Author, SelectedAuthor, StringComparison.Ordinal))
            {
                continue;
            }

            if (IsWatched(item))
            {
                _watchedTimeline.Add((item, i));
            }
            else
            {
                _unwatched.Add(item);
            }
        }

        ApplyVisibleWindow();
        IsUnwatchedEmpty = _allItems.Count > 0 && _unwatched.Count == 0;
        UpdateWatchedTimeline();
    }

    /// <summary>
    /// 已经加载、但还没铺到界面上的条目（等用户滚到底再补）.
    /// </summary>
    public bool HasHiddenItems => Items.Count < _unwatched.Count;

    /// <summary>
    /// 再往界面补一批卡片（滚动到底时由界面调用）；已经没有隐藏的条目就返回 <c>false</c>.
    /// </summary>
    /// <returns>是否真的补进来了新卡片.</returns>
    public bool LoadNextBatch()
    {
        if (Items.Count >= _unwatched.Count)
        {
            return false;
        }

        _visibleCount = Math.Min(_unwatched.Count, _visibleCount + PageBatchSize);
        ApplyVisibleWindow();
        Serilog.Log.Information("动态哨兵（视频）：补到 {Shown}/{Total}", Items.Count, _unwatched.Count);
        return true;
    }

    /// <summary>
    /// 把已经加载的动态里「未看过」的那一段按当前窗口大小铺到界面上。
    /// 只铺窗口内的条目，其余等用户滚到底再补，避免一次把整条动态都建成卡片.
    /// </summary>
    private void ApplyVisibleWindow()
        => UpdateCollection(Items, _unwatched.Take(Math.Max(_visibleCount, 0)).ToList());

    /// <summary>
    /// 跟随左侧顶部一行最右边的视频定位已看时间线.
    /// </summary>
    public void UpdateTimelineAnchor(MomentItemViewModel? anchor, bool isAtTop)
    {
        if (_areTimelineUpdatesSuspended || (ReferenceEquals(anchor, _timelineAnchor) && isAtTop == _isAtTop))
        {
            return;
        }

        _timelineAnchor = anchor;
        _isAtTop = isAtTop;
        TimelineTip = anchor?.Tip;
        UpdateWatchedTimeline();
    }

    /// <summary>
    /// 拖动分栏时延后集合更新，结束后只补一次同步.
    /// </summary>
    public void SetTimelineUpdatesSuspended(bool suspended)
    {
        _areTimelineUpdatesSuspended = suspended;
        if (!suspended && _hasDeferredWatchedUpdate)
        {
            _hasDeferredWatchedUpdate = false;
            SynchronizeWatchedItems();
        }
    }

    /// <summary>
    /// 重新进入页面时从最新记录同步，避免漏掉其他设备新增的历史分页.
    /// </summary>
    public void ResetHistoryCursor()
    {
        if (!IsHistoryLoading)
        {
            _historyOffset = 0;
            _historyExhausted = false;
            _historyScannedThrough = DateTimeOffset.MaxValue;
        }
    }

    /// <summary>
    /// 回到动态页时重新检查其他设备的最近观看记录.
    /// </summary>
    [RelayCommand]
    private async Task SynchronizeHistoryAsync()
    {
        if (IsHistoryLoading)
        {
            return;
        }

        IsHistoryLoading = true;
        HasHistoryError = false;
        try
        {
            // 历史记录按观看时间分页。观看必定晚于发布，因此只需扫描到
            // 当前已加载动态中最早的发布时间；缺少时间时保守地扫描到末尾.
            var cutoff = _allItems.Select(p => MomentTimelineToolkit.GetPublishLowerBound(p.PublishTime, p.Tip))
                .DefaultIfEmpty(DateTimeOffset.MinValue).Min();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var service = this.Get<IViewHistoryService>();
            var offset = 0L;
            var isRecentPage = true;
            while (isRecentPage || (!_historyExhausted && _historyScannedThrough >= cutoff))
            {
                var group = await service.GetViewHistoryAsync(ViewHistoryTabType.Video, offset, timeout.Token);
                foreach (var video in group?.Videos ?? Enumerable.Empty<VideoInformation>())
                {
                    var progress = video.GetExtensionIfNotNull<int?>(VideoExtensionDataId.Progress);
                    if (MomentTimelineToolkit.IsWatchedProgress(progress, video.Duration))
                    {
                        MomentWatchHistoryToolkit.MarkWatched($"video_{video.Identifier.Id}", false);
                    }
                }

                var next = group?.Offset ?? 0;
                if (!isRecentPage || (_historyOffset == 0 && !_historyExhausted))
                {
                    _historyExhausted = next == 0 || next == offset;
                    _historyOffset = next;
                    // Offset 是服务游标，只使用记录中的观看日期判断扫描范围.
                    _historyScannedThrough = (group?.Videos ?? Enumerable.Empty<VideoInformation>())
                        .Select(p => p.GetExtensionIfNotNull<DateTimeOffset?>(VideoExtensionDataId.CollectTime)
                            ?? DateTimeOffset.MaxValue)
                        .DefaultIfEmpty(DateTimeOffset.MaxValue).Min();
                }

                isRecentPage = false;
                offset = _historyOffset;
                SynchronizeWatchedItems();
            }
        }
        catch (Exception ex)
        {
            HasHistoryError = true;
            _logger.LogWarning(ex, "同步动态已看记录失败，将保留已同步和本地的观看状态.");
        }
        finally
        {
            IsHistoryLoading = false;
            ListUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    private static bool IsWatched(MomentItemViewModel item)
        => item.WatchHistoryKey is { } key && MomentWatchHistoryToolkit.IsWatched(key);

    private void UpdateWatchedTimeline()
    {
        var anchorIndex = _timelineAnchor is null ? 0 : _allItems.IndexOf(_timelineAnchor);
        var watched = _watchedTimeline.Where(entry => MomentTimelineToolkit.IsInWatchedWindow(
                entry.Item.PublishTime, entry.Index, _timelineAnchor?.PublishTime, anchorIndex, _isAtTop))
            .Select(entry => entry.Item).ToList();
        UpdateCollection(WatchedItems, watched);
        IsWatchedEmpty = WatchedItems.Count == 0;
        RequestInterestAnalysis();
    }

    private static void UpdateCollection(
        System.Collections.ObjectModel.ObservableCollection<MomentItemViewModel> target,
        List<MomentItemViewModel> source)
    {
        if (target.Count == source.Count && target.SequenceEqual(source))
        {
            return;
        }

        var included = source.ToHashSet();
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!included.Contains(target[i]))
            {
                target.RemoveAt(i);
            }
        }

        for (var i = 0; i < source.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], source[i]))
            {
                continue;
            }

            var oldIndex = target.IndexOf(source[i]);
            if (oldIndex >= 0)
            {
                target.Move(oldIndex, i);
            }
            else
            {
                target.Insert(i, source[i]);
            }
        }
    }

    /// <summary>
    /// 触发一次观看兴趣分析（去抖 + 结果签名判重）.
    /// </summary>
    private void RequestInterestAnalysis()
    {
        if (!AiInterestAnalyzer.IsEnabled || !AiInterestAnalyzer.IsConfigured)
        {
            return;
        }

        var samples = WatchedItems
            .Take(12)
            .Select(p => new InterestSample(
                p.VideoTitle ?? string.Empty,
                p.Author ?? string.Empty,
                p.Description?.Text ?? string.Empty,
                p.VideoCover?.ToString() ?? string.Empty,
                FindInnerVideoId(p)))
            .Where(p => !string.IsNullOrWhiteSpace(p.Title))
            .ToList();

        if (samples.Count == 0)
        {
            WatchedInterestText = null;
            IsInterestAnalyzing = false;
            return;
        }

        var signature = string.Join('|', samples.Select(p => p.Title));
        if (signature == _interestSignature)
        {
            return;
        }

        _interestSignature = signature;
        _interestCts?.Cancel();
        _interestCts = new CancellationTokenSource();
        var token = _interestCts.Token;

        IsInterestAnalyzing = true;
        _ = Task.Run(
            async () =>
            {
                try
                {
                    // 用户滚动很快时只在停下来的那一版上跑，省请求.
                    await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
                    var cookie = this.Get<Richasy.BiliKernel.Bili.Authorization.IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;
                    var text = await AiInterestAnalyzer.AnalyzeAsync(samples, _logger, cookie).ConfigureAwait(false);
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        Services.AiInterestRecommendationService.RecordLog("moment_video", text);
                    }

                    this.Get<DispatcherQueue>().TryEnqueue(() =>
                    {
                        WatchedInterestText = text;
                        OnPropertyChanged(nameof(HasWatchedInterest));
                        IsInterestAnalyzing = false;
                    });
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "分析观看兴趣失败");
                    this.Get<DispatcherQueue>().TryEnqueue(() => IsInterestAnalyzing = false);
                }
            },
            token);
    }

    /// <summary>
    /// 从动态卡片里捞出内嵌视频的 bvid（取不到返回 null，抓不了字幕就跳过）.
    /// </summary>
    /// <param name="item">动态卡片.</param>
    /// <returns>bvid.</returns>
    private static string? FindInnerVideoId(ViewModels.Items.MomentItemViewModel? item)
    {
        if (item is null)
        {
            return null;
        }

        try
        {
            var video = item.FindInnerContent<Richasy.BiliKernel.Models.Media.VideoInformation>();
            return video is null ? null : video.Identifier.Id;
        }
        catch
        {
            return null;
        }
    }
}

