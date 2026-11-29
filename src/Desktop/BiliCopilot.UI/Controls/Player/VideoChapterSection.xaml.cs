// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Reactor;
using BiliCopilot.UI.ViewModels.Components;
using Microsoft.UI.Reactor.Hosting;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Controls.Player;

/// <summary>
/// 播放器侧栏「章节」分区：列表由 Reactor 渲染，点卡片跳章节.
/// </summary>
public sealed partial class VideoChapterSection : VideoChapterSectionBase
{
    private ReactorHostControl? _reactorHost;
    private VideoPlayerChapterSectionDetailViewModel? _mountedViewModel;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoChapterSection"/> class.
    /// </summary>
    public VideoChapterSection() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded() => MountPanel(ViewModel);

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        _reactorHost?.Dispose();
        _reactorHost = null;
        _mountedViewModel = null;
        RootGrid.Children.Clear();
    }

    /// <inheritdoc/>
    protected override void OnViewModelChanged(VideoPlayerChapterSectionDetailViewModel? oldValue, VideoPlayerChapterSectionDetailViewModel? newValue)
        => MountPanel(newValue);

    private void MountPanel(VideoPlayerChapterSectionDetailViewModel? viewModel)
    {
        if (viewModel is null || ReferenceEquals(viewModel, _mountedViewModel))
        {
            return;
        }

        _reactorHost?.Dispose();
        RootGrid.Children.Clear();

        _mountedViewModel = viewModel;
        _reactorHost = new ReactorHostControl();
        RootGrid.Children.Add(_reactorHost);
        _reactorHost.Mount(new VideoChapterPanel(viewModel));
    }
}

/// <summary>
/// 章节分区基类.
/// </summary>
public abstract class VideoChapterSectionBase : LayoutUserControlBase<VideoPlayerChapterSectionDetailViewModel>
{
}
