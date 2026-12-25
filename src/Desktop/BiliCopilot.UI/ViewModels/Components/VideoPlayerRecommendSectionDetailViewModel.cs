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
        Items = [.. filtered.Select(p => new VideoItemViewModel(p, VideoCardStyle.PlayerRecommend, playAction: Play))];

        if (Services.AiVideoFilterService.IsEnabled
            && Services.AiVideoFilterService.ApplyToPlayerRecommend
            && Services.AiVideoFilterService.IsAutoMonitorEnabled
            && filtered.Count > 0)
        {
            var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            _ = FilterRecommendationsWithAiAsync(filtered.ToList(), dispatcher);
        }
    }

    private async Task FilterRecommendationsWithAiAsync(
        IReadOnlyList<VideoInformation> candidates,
        Microsoft.UI.Dispatching.DispatcherQueue? dispatcher)
    {
        try
        {
            var kept = await Services.AiVideoFilterService.FilterAsync(candidates);
            if (kept.Count == candidates.Count)
            {
                return;
            }

            var keptIds = kept.Select(static v => v.Identifier.Id ?? string.Empty).ToHashSet(StringComparer.OrdinalIgnoreCase);
            void Apply()
            {
                Items = [.. Items.Where(i => keptIds.Contains(i.Data?.Identifier.Id ?? string.Empty))];
            }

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
            Serilog.Log.Debug(ex, "播放页相关推荐 AI 过滤失败");
        }
    }

    /// <inheritdoc/>
    public string Title { get; } = ResourceToolkit.GetLocalizedString(StringNames.Recommend);

    public VideoConnectorViewModel Page { get; init; }

    [RelayCommand]
    private static Task TryFirstLoadAsync()
        => Task.CompletedTask;

    private void Play(VideoItemViewModel vm)
    {
        var snapshot = new MediaSnapshot(vm.Data, Page.IsPrivatePlay);
        Page.Parent.InitializeCommand.Execute(snapshot);
    }
}
