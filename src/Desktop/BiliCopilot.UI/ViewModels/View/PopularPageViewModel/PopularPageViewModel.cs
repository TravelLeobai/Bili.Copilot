// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Pages;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Richasy.BiliKernel.Bili.Media;

namespace BiliCopilot.UI.ViewModels.View;

/// <summary>
/// 流行视频页面视图模型.
/// </summary>
public sealed partial class PopularPageViewModel : LayoutPageViewModelBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PopularPageViewModel"/> class.
    /// </summary>
    public PopularPageViewModel(
        IVideoDiscoveryService discoveryService,
        ILogger<PopularPageViewModel> logger)
    {
        _service = discoveryService;
        _logger = logger;
        _lastOpenedVideoId = SettingsToolkit.ReadLocalSetting(SettingNames.LastOpenedPopularVideoId, string.Empty);
        _openedMarkStyle = SettingsToolkit.ReadLocalSetting(
            SettingNames.MomentVideoOpenedMarkStyle,
            MomentVideoOpenedMarkStyle.AccentBorder);
    }

    /// <summary>
    /// 更新最近打开标记样式.
    /// </summary>
    public void SetVideoOpenedMarkStyle(MomentVideoOpenedMarkStyle style)
    {
        _openedMarkStyle = style;
        foreach (var item in Videos)
        {
            item.OpenedMarkStyle = style;
        }

        foreach (var item in _videoCache.Values.SelectMany(p => p))
        {
            item.OpenedMarkStyle = style;
        }
    }

    private void MarkVideoOpened(VideoItemViewModel openedItem)
    {
        _lastOpenedVideoId = openedItem.Data.Identifier.Id;
        SettingsToolkit.WriteLocalSetting(SettingNames.LastOpenedPopularVideoId, _lastOpenedVideoId);
        foreach (var item in Videos)
        {
            item.IsLastOpened = ReferenceEquals(item, openedItem);
        }

        foreach (var item in _videoCache.Values.SelectMany(p => p))
        {
            item.IsLastOpened = item.Data.Identifier.Id == _lastOpenedVideoId;
        }
    }

    /// <inheritdoc/>
    protected override string GetPageKey() => nameof(PopularPage);

    [RelayCommand]
    private async Task InitializeAsync()
    {
        if (Sections.Count > 0)
        {
            return;
        }

        Sections.Add(new PopularSectionItemViewModel(FluentIcons.Common.Symbol.Balloon, ResourceToolkit.GetLocalizedString(StringNames.Recommend), PopularSectionType.Recommend));
        Sections.Add(new PopularSectionItemViewModel(FluentIcons.Common.Symbol.Fire, ResourceToolkit.GetLocalizedString(StringNames.Hot), PopularSectionType.Hot));
        Sections.Add(new PopularSectionItemViewModel(FluentIcons.Common.Symbol.RibbonStar, ResourceToolkit.GetLocalizedString(StringNames.Rank), PopularSectionType.Rank));
        await LoadPartitionsAsync();
        await Task.Delay(200);
        var lastSelectedSectionId = SettingsToolkit.ReadLocalSetting(SettingNames.PopularPageLastSelectedSectionId, PopularSectionType.Recommend.ToString());
        if (int.TryParse(lastSelectedSectionId, out var partitionId))
        {
            var section = Sections.OfType<PopularRankPartitionViewModel>().FirstOrDefault(p => p.Data.Id == partitionId.ToString());
            if (section != null)
            {
                SelectSectionCommand.Execute(section);
            }
            else
            {
                SelectSectionCommand.Execute(Sections.First());
            }
        }
        else if (Enum.TryParse<PopularSectionType>(lastSelectedSectionId, out var sectionType))
        {
            var section = Sections.OfType<PopularSectionItemViewModel>().First(p => p.Type == sectionType);
            SelectSectionCommand.Execute(section);
        }
        else
        {
            SelectSectionCommand.Execute(Sections.First());
        }

        SectionInitialized?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void SelectSection(IPopularSectionItemViewModel vm)
    {
        if (vm is null || vm == SelectedSection)
        {
            return;
        }

        if (Videos.Count > 0)
        {
            _videoCache[SelectedSection] = Videos.ToList();
        }

        SelectedSection = vm;
        _interestRerankVersion++;
        var sectionId = vm switch
        {
            PopularSectionItemViewModel section => section.Type.ToString(),
            PopularRankPartitionViewModel partition => partition.Data.Id,
            _ => string.Empty
        };
        SettingsToolkit.WriteLocalSetting(SettingNames.PopularPageLastSelectedSectionId, sectionId);

        this.Get<DispatcherQueue>().TryEnqueue(DispatcherQueuePriority.Low, async () =>
        {
            Videos.Clear();
            if (_videoCache.TryGetValue(vm, out var cacheVideos))
            {
                foreach (var video in cacheVideos)
                {
                    Videos.Add(video);
                }

                VideoListUpdated?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                await LoadVideosAsync();
            }
        });
    }

    [RelayCommand]
    private async Task LoadVideosAsync()
    {
        if (IsVideoLoading)
        {
            return;
        }

        if (SelectedSection is PopularSectionItemViewModel section2 && section2.Type == PopularSectionType.Rank && Videos.Count > 0)
        {
            return;
        }

        IsVideoLoading = true;
        if (SelectedSection is PopularSectionItemViewModel section)
        {
            if (section.Type == PopularSectionType.Recommend)
            {
                await LoadRecommendVideosAsync();
            }
            else if (section.Type == PopularSectionType.Hot)
            {
                await LoadHotVideosAsync();
            }
            else if (section.Type == PopularSectionType.Rank && Videos.Count == 0)
            {
                await LoadTotalRankVideosAsync();
            }
        }
        else if (SelectedSection is PopularRankPartitionViewModel partition && Videos.Count == 0)
        {
            await LoadPartitionRankVideosAsync(partition.Data);
        }

        VideoListUpdated?.Invoke(this, EventArgs.Empty);
        this.Get<DispatcherQueue>().TryEnqueue(() => IsVideoLoading = false);
    }

    [RelayCommand]
    private async Task RefreshVideoAsync()
    {
        if (IsVideoLoading)
        {
            return;
        }

        _interestRerankVersion++;
        _videoCache.Remove(SelectedSection);
        if (SelectedSection is PopularSectionItemViewModel section)
        {
            if (section.Type == PopularSectionType.Recommend)
            {
                _recommendOffset = 0;
            }
            else if (section.Type == PopularSectionType.Hot)
            {
                _hotOffset = 0;
            }
        }

        if (Videos.Count == 0)
        {
            await LoadVideosAsync();
            return;
        }

        // 原地 shimmer 刷新：保留现有卡片，不清空列表、不弹出全屏 loading.
        var oldIds = Videos.Select(item => item.Data.Identifier.Id).ToList();
        foreach (var item in Videos)
        {
            item.IsRefreshing = true;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var fresh = await FetchSectionVideosAsync();
            if (fresh is not null)
            {
                var hasNewContent = RefreshShimmerHelper.HasNewContent(
                    oldIds,
                    fresh,
                    item => item.Data.Identifier.Id);
                if (!hasNewContent)
                {
                    _logger.LogInformation("流行视频上游无新增内容，取消 shimmer 并保留现有卡片");
                    return;
                }

                await RefreshShimmerHelper.EnsureMinDurationAsync(sw);
                RefreshShimmerHelper.ReconcileInPlace(Videos, fresh);
                VideoListUpdated?.Invoke(this, EventArgs.Empty);
                ScheduleInterestRerank();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "原地刷新流行视频失败，保留旧卡片");
        }
        finally
        {
            this.Get<DispatcherQueue>().TryEnqueue(() =>
            {
                foreach (var item in Videos)
                {
                    item.IsRefreshing = false;
                }
            });
        }
    }

    [RelayCommand]
    private async Task PlayCuratedListAsync()
    {
        try
        {
            var videos = await _service.GetCuratedPlaylistAsync();
            var firstSnapshot = new MediaSnapshot(videos[0]) { Playlist = videos.ToList().ConvertAll(p => new MediaSnapshot(p)) };
            this.Get<AppViewModel>().OpenPlayerCommand.Execute(firstSnapshot);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取精选视频时失败");
        }
    }
}
