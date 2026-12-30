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
        if (IsLoading || Collections.Count > 0)
        {
            return;
        }

        await LoadAsync();
    }

    /// <summary>
    /// 刷新.
    /// </summary>
    [RelayCommand]
    private void Refresh() => _ = LoadAsync();

    private async Task LoadAsync()
    {
        if (IsLoading)
        {
            return;
        }

        IsLoading = true;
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
                Apply([], []);
                return;
            }

            using var gate = new SemaphoreSlim(4);
            var tasks = seasons.Select(async season =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var (videos, _, _) = await _service.GetUgcSeasonVideosAsync(season, 0).ConfigureAwait(false);
                    var seasonTitle = string.IsNullOrWhiteSpace(season.Title) ? "未命名合集" : season.Title;
                    return videos?
                        .Where(p => p?.Identifier is not null && !string.IsNullOrWhiteSpace(p.Identifier.Id))
                        .OrderByDescending(p => p.PublishTime ?? DateTimeOffset.MinValue)
                        .Take(MaxVideosPerSeason)
                        .Select(p => (Video: p, CollectionTitle: seasonTitle, SeasonId: season.Id))
                        .ToList() ?? [];
                }
                catch
                {
                    return [];
                }
                finally
                {
                    gate.Release();
                }
            });

            var batches = await Task.WhenAll(tasks).ConfigureAwait(false);
            var all = new List<(VideoInformation Video, string CollectionTitle, string SeasonId)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in batches.SelectMany(static p => p)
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

            Apply(seasons, all);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加载订阅合集更新失败");
            Apply([], []);
        }
    }

    private void Apply(
        IReadOnlyList<VideoFavoriteFolder> seasons,
        IReadOnlyList<(VideoInformation Video, string CollectionTitle, string SeasonId)> videos)
    {
        _logger.LogInformation("订阅合集更新：{SeasonCount} 个合集，{VideoCount} 条视频", seasons.Count, videos.Count);
        this.Get<DispatcherQueue>().TryEnqueue(() =>
        {
            if (!string.IsNullOrEmpty(_selectedSeasonId)
                && seasons.All(p => !string.Equals(p.Id, _selectedSeasonId, StringComparison.OrdinalIgnoreCase)))
            {
                _selectedSeasonId = null;
            }

            Collections.Clear();
            Collections.Add(new SubscribedSeasonCollectionViewModel(
                string.Empty,
                "全部订阅合集",
                null,
                $"{seasons.Count} 个合集",
                null,
                isAll: true)
            {
                IsSelected = string.IsNullOrEmpty(_selectedSeasonId),
            });
            foreach (var season in seasons)
            {
                Collections.Add(new SubscribedSeasonCollectionViewModel(
                    season.Id,
                    season.Title ?? "未命名合集",
                    season.Cover?.Uri,
                    season.User?.Name ?? string.Empty,
                    season.User?.Avatar?.Uri,
                    user: season.User)
                {
                    IsSelected = string.Equals(_selectedSeasonId, season.Id, StringComparison.OrdinalIgnoreCase),
                });
            }

            _allEntries.Clear();
            foreach (var entry in videos)
            {
                _allEntries.Add(new CollectionVideoEntry(
                    new VideoItemViewModel(entry.Video, VideoCardStyle.Recommend)
                    {
                        CollectionTitle = entry.CollectionTitle,
                    },
                    entry.SeasonId));
            }

            ApplyFilter();
            IsLoading = false;
        });
    }

    private void ApplyFilter()
    {
        Items.Clear();
        foreach (var entry in _allEntries)
        {
            if (string.IsNullOrEmpty(_selectedSeasonId)
                || string.Equals(entry.SeasonId, _selectedSeasonId, StringComparison.OrdinalIgnoreCase))
            {
                Items.Add(entry.Item);
            }
        }

        IsEmpty = Items.Count == 0;
    }

    private sealed record CollectionVideoEntry(VideoItemViewModel Item, string SeasonId);
}
