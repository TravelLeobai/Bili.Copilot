// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.ObjectModel;
using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Pages.Overlay;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Richasy.BiliKernel.Bili.User;
using Richasy.BiliKernel.Models.Media;
using Richasy.BiliKernel.Models.User;
using Richasy.WinUIKernel.Share.Base;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 动态页「订阅合集」分区：左侧按合集筛选，右侧汇总订阅合集的最近更新.
/// </summary>
public sealed partial class SubscribedSeasonMomentSectionDetailViewModel : ViewModelBase, IMomentSectionDetailViewModel
{
    private const int MaxSeasons = 30;
    private const int MaxVideosPerSeason = 3;
    private const int MaxVideos = 60;

    private readonly IFavoriteService _service;
    private readonly ILogger<SubscribedSeasonMomentSectionDetailViewModel> _logger;
    private readonly List<CollectionVideoEntry> _allEntries = [];
    private string? _selectedSeasonId;
    private bool _isUnsubscribing;

    /// <summary>
    /// Initializes a new instance of the <see cref="SubscribedSeasonMomentSectionDetailViewModel"/> class.
    /// </summary>
    /// <param name="service">收藏/合集服务.</param>
    public SubscribedSeasonMomentSectionDetailViewModel(IFavoriteService service)
    {
        _service = service;
        _logger = this.Get<ILogger<SubscribedSeasonMomentSectionDetailViewModel>>();
    }

    /// <inheritdoc/>
    public MomentSectionType SectionType => MomentSectionType.SubscribedSeason;

    /// <summary>
    /// 左侧合集筛选项（第一项为「全部订阅合集」）.
    /// </summary>
    public ObservableCollection<SubscribedSeasonCollectionViewModel> Collections { get; } = new();

    /// <summary>
    /// 当前筛选后显示的视频卡片.
    /// </summary>
    public ObservableCollection<VideoItemViewModel> Items { get; } = new();

    /// <summary>
    /// 正在加载.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// 当前筛选下没有内容.
    /// </summary>
    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    /// <summary>
    /// 刷新中（保留现有卡片并在上面叠加 shimmer）.
    /// </summary>
    [ObservableProperty]
    public partial bool IsRefreshing { get; set; }

    /// <summary>
    /// 进入该合集的 UP 主空间，并直接切到「订阅合集」分区.
    /// </summary>
    public void OpenUserSpace(SubscribedSeasonCollectionViewModel? collection)
    {
        var profile = collection?.User;
        if (collection is null || collection.IsAll || profile is null || string.IsNullOrWhiteSpace(profile.Id))
        {
            return;
        }

        this.Get<NavigationViewModel>().NavigateToOver(
            typeof(UserSpacePage),
            new UserSpaceNavigationArgs(profile, OpenSeason: true));
    }

    /// <summary>
    /// 退订该合集；成功后从侧栏和视频列表里移除.
    /// </summary>
    public async Task UnsubscribeAsync(SubscribedSeasonCollectionViewModel? collection)
    {
        if (collection is null || collection.IsAll || string.IsNullOrWhiteSpace(collection.SeasonId) || _isUnsubscribing)
        {
            return;
        }

        _isUnsubscribing = true;
        try
        {
            var service = this.Get<SeasonSubscriptionService>();
            var ok = await service.SetSubscribedAsync(collection.SeasonId, false).ConfigureAwait(true);
            if (!ok)
            {
                this.Get<AppViewModel>().ShowTipCommand.Execute(("退订合集失败", InfoType.Error));
                return;
            }

            var wasSelected = string.Equals(_selectedSeasonId, collection.SeasonId, StringComparison.OrdinalIgnoreCase);
            Collections.Remove(collection);
            _allEntries.RemoveAll(p => string.Equals(p.SeasonId, collection.SeasonId, StringComparison.OrdinalIgnoreCase));
            if (wasSelected)
            {
                _selectedSeasonId = null;
                foreach (var item in Collections)
                {
                    item.IsSelected = item.IsAll;
                }
            }

            ApplyFilter();
            this.Get<AppViewModel>().ShowTipCommand.Execute(("已退订合集", InfoType.Success));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "退订合集失败：{SeasonId}", collection.SeasonId);
            this.Get<AppViewModel>().ShowTipCommand.Execute(("退订合集失败", InfoType.Error));
        }
        finally
        {
            _isUnsubscribing = false;
        }
    }

    /// <summary>
    /// 选中某个合集筛选（由侧栏卡片点击调用）.
    /// </summary>
    public void SelectCollection(SubscribedSeasonCollectionViewModel? collection)
    {
        if (collection is null)
        {
            return;
        }

        _selectedSeasonId = collection.IsAll ? null : collection.SeasonId;
        foreach (var item in Collections)
        {
            item.IsSelected = ReferenceEquals(item, collection);
        }

        ApplyFilter();
    }

    /// <summary>
    /// 加载订阅合集更新.
    /// </summary>
    [RelayCommand]
    private async Task InitializeAsync()
    {
        if (IsLoading || IsRefreshing || Collections.Count > 0)
        {
            return;
        }

        await LoadAsync(false);
    }

    /// <summary>
    /// 刷新.
    /// </summary>
    [RelayCommand]
    private void Refresh() => _ = LoadAsync(true);

    private async Task LoadAsync(bool isRefresh)
    {
        if (IsLoading || IsRefreshing)
        {
            return;
        }

        // 已有卡片时不清空列表：给原卡片叠 shimmer，请求回来再原地替换内容.
        var useShimmer = isRefresh && Items.Count > 0;
        var oldVideoIds = useShimmer
            ? _allEntries.Select(entry => entry.Item.Data.Identifier.Id).ToList()
            : [];
        var oldSeasonIds = useShimmer
            ? Collections.Where(collection => !collection.IsAll).Select(collection => collection.SeasonId).ToList()
            : [];
        if (useShimmer)
        {
            IsRefreshing = true;
            foreach (var entry in _allEntries)
            {
                entry.Item.IsRefreshing = true;
            }

            foreach (var collection in Collections)
            {
                collection.IsRefreshing = true;
            }
        }
        else
        {
            IsLoading = true;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var (groups, _) = await _service.GetVideoFavoriteGroupsAsync();
            var seasons = groups?
                .SelectMany(p => p.Folders)
                .Where(p => p.IsUgcSeason == true)
                .Take(MaxSeasons)
                .ToList() ?? [];
            if (seasons.Count == 0)
            {
                if (useShimmer)
                {
                    _logger.LogInformation("订阅合集上游未返回合集，取消 shimmer 并保留旧卡片");
                    this.Get<DispatcherQueue>().TryEnqueue(StopShimmer);
                    return;
                }

                Apply([], [], useShimmer, null);
                return;
            }

            var subscriptionService = this.Get<SeasonSubscriptionService>();
            var repairedCount = 0;
            using var gate = new SemaphoreSlim(4);
            var tasks = seasons.Select(async season =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var (videos, _, _) = await _service.GetUgcSeasonVideosAsync(season, 0).ConfigureAwait(false);
                    var ordered = videos?
                        .Where(p => p?.Identifier is not null && !string.IsNullOrWhiteSpace(p.Identifier.Id))
                        .OrderByDescending(p => p.PublishTime ?? DateTimeOffset.MinValue)
                        .Take(MaxVideosPerSeason)
                        .ToList() ?? [];

                    var seasonTitle = string.IsNullOrWhiteSpace(season.Title) ? "未命名合集" : season.Title;
                    var seasonCover = season.Cover?.Uri;
                    var needRepair = SeasonSubscriptionService.IsInvalidSeasonTitle(season.Title)
                        || SeasonSubscriptionService.IsPlaceholderCover(seasonCover);
                    if (needRepair && ordered.Count > 0)
                    {
                        var repaired = await subscriptionService.TryRepairSeasonDisplayAsync(
                            season.Id,
                            ordered[0].Identifier.Id,
                            ordered[0].Identifier.Cover?.Uri).ConfigureAwait(false);
                        if (repaired is { } fixedMeta)
                        {
                            seasonTitle = fixedMeta.Title;
                            seasonCover = fixedMeta.Cover ?? seasonCover;
                            Interlocked.Increment(ref repairedCount);
                        }
                        else if (SeasonSubscriptionService.IsPlaceholderCover(seasonCover))
                        {
                            seasonCover = ordered[0].Identifier.Cover?.Uri ?? seasonCover;
                        }
                    }

                    var repairedEntryList = ordered
                        .Select(p => (Video: p, CollectionTitle: seasonTitle, SeasonId: season.Id))
                        .ToList();
                    return (Entries: repairedEntryList, SeasonId: season.Id, Title: seasonTitle, Cover: seasonCover);
                }
                catch
                {
                    return (Entries: [], SeasonId: season.Id, Title: season.Title ?? "未命名合集", Cover: season.Cover?.Uri);
                }
                finally
                {
                    gate.Release();
                }
            });

            var batches = await Task.WhenAll(tasks).ConfigureAwait(false);
            var repairedMetaMap = new Dictionary<string, (string Title, Uri? Cover)>(StringComparer.OrdinalIgnoreCase);
            foreach (var batch in batches)
            {
                repairedMetaMap[batch.SeasonId] = (batch.Title, batch.Cover);
            }

            if (repairedCount > 0)
            {
                _logger.LogInformation("订阅合集：已通过视频详情修复 {Count}/{Total} 个「已失效」占位合集元数据", repairedCount, seasons.Count);
            }

            var all = new List<(VideoInformation Video, string CollectionTitle, string SeasonId)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in batches.SelectMany(static p => p.Entries)
                         .OrderByDescending(p => p.Video.PublishTime ?? DateTimeOffset.MinValue))
            {
                var id = entry.Video.Identifier.Id;
                if (id.Length > 0 && seen.Add(id))
                {
                    all.Add(entry);
                    if (all.Count >= MaxVideos)
                    {
                        break;
                    }
                }
            }

            if (useShimmer)
            {
                var oldSeasonSet = oldSeasonIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var hasNewSeason = seasons.Any(season => !oldSeasonSet.Contains(season.Id));
                var hasNewVideo = RefreshShimmerHelper.HasNewContent(
                    oldVideoIds,
                    all,
                    entry => entry.Video.Identifier.Id);
                if (!hasNewSeason && !hasNewVideo)
                {
                    _logger.LogInformation("订阅合集上游无新增内容，取消 shimmer 并保留现有卡片");
                    this.Get<DispatcherQueue>().TryEnqueue(StopShimmer);
                    return;
                }

                await RefreshShimmerHelper.EnsureMinDurationAsync(sw).ConfigureAwait(false);
            }

            Apply(seasons, all, useShimmer, repairedMetaMap);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加载订阅合集更新失败");
            if (useShimmer)
            {
                // 刷新失败保留旧卡片，只把 shimmer 停掉.
                this.Get<DispatcherQueue>().TryEnqueue(StopShimmer);
            }
            else
            {
                Apply([], [], false, null);
            }
        }
    }

    private void StopShimmer()
    {
        foreach (var entry in _allEntries)
        {
            entry.Item.IsRefreshing = false;
        }

        foreach (var collection in Collections)
        {
            collection.IsRefreshing = false;
        }

        IsRefreshing = false;
        IsLoading = false;
    }

    private void Apply(
        IReadOnlyList<VideoFavoriteFolder> seasons,
        IReadOnlyList<(VideoInformation Video, string CollectionTitle, string SeasonId)> videos,
        bool wasRefreshing,
        IReadOnlyDictionary<string, (string Title, Uri? Cover)>? repairedMetaMap)
    {
        _logger.LogInformation("订阅合集更新：{SeasonCount} 个合集，{VideoCount} 条视频（shimmer={Shimmer}）", seasons.Count, videos.Count, wasRefreshing);
        this.Get<DispatcherQueue>().TryEnqueue(() =>
        {
            try
            {
            if (!string.IsNullOrEmpty(_selectedSeasonId)
                && seasons.All(p => !string.Equals(p.Id, _selectedSeasonId, StringComparison.OrdinalIgnoreCase)))
            {
                _selectedSeasonId = null;
            }

            var desiredCollections = new List<SubscribedSeasonCollectionViewModel>
            {
                new(
                    string.Empty,
                    "全部订阅合集",
                    null,
                    $"{seasons.Count} 个合集",
                    null,
                    isAll: true)
                {
                    IsSelected = string.IsNullOrEmpty(_selectedSeasonId),
                },
            };
            foreach (var season in seasons)
            {
                // 收藏夹接口有时只给 UP 主昵称不给头像；用该合集首条视频的 UP 主信息补全，
                // 避免侧栏名字左侧一直空着.
                var fallbackVideo = videos.FirstOrDefault(entry =>
                    string.Equals(entry.SeasonId, season.Id, StringComparison.OrdinalIgnoreCase));
                var fallbackUser = fallbackVideo.Video?.Publisher?.User;
                var authorName = season.User?.Name;
                if (string.IsNullOrWhiteSpace(authorName))
                {
                    authorName = fallbackUser?.Name ?? string.Empty;
                }

                var avatarUri = season.User?.Avatar?.Uri ?? fallbackUser?.Avatar?.Uri;
                var displayTitle = season.Title ?? "未命名合集";
                var displayCover = season.Cover?.Uri;
                if (repairedMetaMap is not null && repairedMetaMap.TryGetValue(season.Id, out var fixedMeta))
                {
                    if (!string.IsNullOrWhiteSpace(fixedMeta.Title))
                    {
                        displayTitle = fixedMeta.Title;
                    }

                    displayCover = fixedMeta.Cover ?? displayCover;
                }

                desiredCollections.Add(new SubscribedSeasonCollectionViewModel(
                    season.Id,
                    displayTitle,
                    displayCover,
                    authorName,
                    avatarUri,
                    user: season.User)
                {
                    IsSelected = string.Equals(_selectedSeasonId, season.Id, StringComparison.OrdinalIgnoreCase),
                });
            }

            ReconcileCollections(desiredCollections);

            _allEntries.Clear();
            foreach (var entry in videos)
            {
                _allEntries.Add(new CollectionVideoEntry(
                    new VideoItemViewModel(entry.Video, VideoCardStyle.Recommend)
                    {
                        CollectionTitle = entry.CollectionTitle,
                        IsRefreshing = false,
                    },
                    entry.SeasonId));
            }

            ApplyFilter();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "应用订阅合集刷新结果失败");
            }
            finally
            {
                // 立即关闭 shimmer；覆盖层自己负责淡出，不再依赖低优调度（低优回调可能被持续渲染饿住）.
                StopShimmer();
                _logger.LogInformation("订阅合集刷新完成：{Count} 张卡片，shimmer 已关闭", Items.Count);
            }
        });
    }

    private void ReconcileCollections(IReadOnlyList<SubscribedSeasonCollectionViewModel> desired)
    {
        for (var i = 0; i < desired.Count; i++)
        {
            if (i < Collections.Count)
            {
                var existing = Collections[i];
                if (string.Equals(existing.SeasonId, desired[i].SeasonId, StringComparison.OrdinalIgnoreCase)
                    && existing.IsAll == desired[i].IsAll
                    && string.Equals(existing.Title, desired[i].Title, StringComparison.Ordinal)
                    && Equals(existing.CoverUri, desired[i].CoverUri))
                {
                    existing.IsSelected = desired[i].IsSelected;
                    existing.IsRefreshing = false;
                    continue;
                }

                Collections[i] = desired[i];
            }
            else
            {
                Collections.Add(desired[i]);
            }
        }

        while (Collections.Count > desired.Count)
        {
            Collections.RemoveAt(Collections.Count - 1);
        }
    }

    private void ApplyFilter()
    {
        var visible = _allEntries
            .Where(entry => string.IsNullOrEmpty(_selectedSeasonId)
                || string.Equals(entry.SeasonId, _selectedSeasonId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        for (var i = 0; i < visible.Count; i++)
        {
            var item = visible[i].Item;
            if (i < Items.Count)
            {
                if (!ReferenceEquals(Items[i], item))
                {
                    Items[i] = item;
                }
            }
            else
            {
                Items.Add(item);
            }
        }

        while (Items.Count > visible.Count)
        {
            Items.RemoveAt(Items.Count - 1);
        }

        IsEmpty = Items.Count == 0;
    }

    private sealed record CollectionVideoEntry(VideoItemViewModel Item, string SeasonId);
}
