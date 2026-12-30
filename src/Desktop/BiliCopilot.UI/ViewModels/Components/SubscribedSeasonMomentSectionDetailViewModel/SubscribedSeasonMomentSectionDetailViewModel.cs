// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.ObjectModel;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Richasy.BiliKernel.Bili.User;
using Richasy.BiliKernel.Models.Media;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 动态页「订阅合集」分区：汇总关注的订阅合集最近更新的视频.
/// 卡片框架复用视频页的 VideoCardControl + MomentLayout.
/// </summary>
public sealed partial class SubscribedSeasonMomentSectionDetailViewModel : ViewModelBase, IMomentSectionDetailViewModel
{
    private const int MaxSeasons = 30;
    private const int MaxVideosPerSeason = 3;
    private const int MaxVideos = 60;

    private readonly IFavoriteService _service;
    private readonly ILogger<SubscribedSeasonMomentSectionDetailViewModel> _logger;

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
    /// 卡片列表.
    /// </summary>
    public ObservableCollection<VideoItemViewModel> Items { get; } = new();

    /// <summary>
    /// 正在加载.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// 没有内容.
    /// </summary>
    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    /// <summary>
    /// 加载订阅合集更新.
    /// </summary>
    [RelayCommand]
    private async Task InitializeAsync()
    {
        if (IsLoading || Items.Count > 0)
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
                    var seasonTitle = season.Title ?? string.Empty;
                    return videos?
                        .Where(p => p?.Identifier is not null && !string.IsNullOrWhiteSpace(p.Identifier.Id))
                        .OrderByDescending(p => p.PublishTime ?? DateTimeOffset.MinValue)
                        .Take(MaxVideosPerSeason)
                        .Select(p => (Video: p, CollectionTitle: seasonTitle))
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
            var all = new List<(VideoInformation Video, string CollectionTitle)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in batches.SelectMany(static p => p)
                         .OrderByDescending(p => p.Video.PublishTime ?? DateTimeOffset.MinValue))
            {
                var id = entry.Video.Identifier.Id ?? string.Empty;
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
        IReadOnlyList<(VideoInformation Video, string CollectionTitle)> videos)
    {
        _logger.LogInformation("订阅合集更新：{SeasonCount} 个合集，{VideoCount} 条视频", seasons.Count, videos.Count);
        this.Get<DispatcherQueue>().TryEnqueue(() =>
        {
            Items.Clear();
            foreach (var entry in videos)
            {
                Items.Add(new VideoItemViewModel(entry.Video, VideoCardStyle.Recommend)
                {
                    CollectionTitle = entry.CollectionTitle,
                });
            }

            IsEmpty = Items.Count == 0;
            IsLoading = false;
        });
    }
}
