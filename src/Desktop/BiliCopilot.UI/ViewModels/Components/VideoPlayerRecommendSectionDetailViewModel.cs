// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Richasy.BiliKernel.Models.Media;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 视频播放器推荐区域详情视图模型.
/// </summary>
public sealed partial class VideoPlayerRecommendSectionDetailViewModel : ViewModelBase, IPlayerSectionDetailViewModel
{
    [ObservableProperty]
    public partial List<VideoItemViewModel> Items { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoPlayerRecommendSectionDetailViewModel"/> class.
    /// </summary>
    public VideoPlayerRecommendSectionDetailViewModel(
        VideoConnectorViewModel page,
        IList<VideoInformation> items)
    {
        Page = page;
        var filtered = Services.AiVideoFilterService.IsEnabled && Services.AiVideoFilterService.ApplyToPlayerRecommend
            ? items.Where(p => !Services.AiVideoFilterService.ShouldHideLocal(p, out _)).ToList()
            : items;
        Items = [.. filtered.Select(p => new VideoItemViewModel(p, VideoCardStyle.PlayerRecommend, playAction: Play, notInterestedAction: OnNotInterestedVideo, interestedAction: OnInterestedVideo))];

        var shouldFilter = Services.AiVideoFilterService.IsEnabled
            && Services.AiVideoFilterService.ApplyToPlayerRecommend
            && Services.AiVideoFilterService.IsAutoMonitorEnabled;
        if (filtered.Count > 0 && (shouldFilter || Services.AiInterestRecommendationService.IsEnabled))
        {
            var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            _ = RefreshRecommendationsAsync(filtered.ToList(), shouldFilter, dispatcher);
        }
    }

    private async Task RefreshRecommendationsAsync(
        List<VideoInformation> candidates,
        bool shouldFilter,
        Microsoft.UI.Dispatching.DispatcherQueue? dispatcher)
    {
        try
        {
            IReadOnlyList<VideoInformation> current = candidates;
            if (shouldFilter)
            {
                current = await Services.AiVideoFilterService.FilterAsync(candidates);
            }

            if (Services.AiInterestRecommendationService.IsEnabled && current.Count > 1)
            {
                current = await Services.AiInterestRecommendationService.RerankAsync(current, "player_recommend");
            }

            var initial = Items.ToList();
            var byId = new Dictionary<string, VideoItemViewModel>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in initial)
            {
                var id = item.Data?.Identifier.Id;
                if (!string.IsNullOrEmpty(id))
                {
                    byId[id] = item;
                }
            }

            var updated = new List<VideoItemViewModel>(current.Count);
            foreach (var video in current)
            {
                var id = video.Identifier.Id;
                if (!string.IsNullOrEmpty(id) && byId.TryGetValue(id, out var item))
                {
                    item.RefreshAiRecommendation("player_recommend");
                    updated.Add(item);
                }
            }

            if (updated.Count == 0)
            {
                updated = [.. initial.Where(i => current.Any(v => string.Equals(v.Identifier.Id, i.Data?.Identifier.Id, StringComparison.OrdinalIgnoreCase)))];
            }

            if (updated.Count == initial.Count && updated.SequenceEqual(initial))
            {
                return;
            }

            void Apply() => Items = updated;
            if (dispatcher is null || dispatcher.HasThreadAccess)
            {
                Apply();
            }
            else
            {
                dispatcher.TryEnqueue(Apply);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "播放页相关推荐 AI 过滤/兴趣重排失败");
        }
    }

    /// <inheritdoc/>
    public string Title { get; } = ResourceToolkit.GetLocalizedString(StringNames.Recommend);

    public VideoConnectorViewModel Page { get; init; }

    [RelayCommand]
    private static Task TryFirstLoadAsync()
        => Task.CompletedTask;

    private void OnInterestedVideo(VideoItemViewModel item)
    {
        if (Services.AiInterestRecommendationService.IsEnabled && Items.Count > 1)
        {
            var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            _ = RefreshRecommendationsAsync(Items.Select(static i => i.Data).ToList(), false, dispatcher);
        }
    }

    private void OnNotInterestedVideo(VideoItemViewModel item)
    {
        var next = Items.ToList();
        if (next.Remove(item))
        {
            Items = next;
        }
    }

    private void Play(VideoItemViewModel vm)
    {
        var snapshot = new MediaSnapshot(vm.Data, Page.IsPrivatePlay);
        Page.Parent.InitializeCommand.Execute(snapshot);
    }
}
