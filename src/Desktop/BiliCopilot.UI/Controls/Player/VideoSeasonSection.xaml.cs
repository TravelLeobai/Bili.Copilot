// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Reactor;
using BiliCopilot.UI.Controls.Common;
using BiliCopilot.UI.ViewModels.Components;
using Microsoft.UI.Reactor.Hosting;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Controls.Player;

/// <summary>
/// 视频合集（UGC 合集）区域，内容由 Reactor 渲染.
/// </summary>
public sealed partial class VideoSeasonSection : VideoSeasonSectionBase
{
    private ReactorHostControl? _reactorHost;
    private VideoPlayerSeasonSectionDetailViewModel? _mountedViewModel;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoSeasonSection"/> class.
    /// </summary>
    public VideoSeasonSection() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded() => MountPanel(ViewModel);

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        // reparent（主题重载 / DPI 变化 / 侧栏拖拽）也会走 Unloaded，但控件随即会被挂回去；
        // 这时候立刻 Dispose 会把整个分区拆掉重建（列表回顶部、表情包重新拉取）。
        // 这里不能靠「Loaded 到来就撤销」：LayoutUserControlBase.OnUnloaded 自己会
        // `Loaded -= OnLoaded; Unloaded -= OnUnloaded;`，也就是第一次 Unloaded 之后 Loaded 不会再触发。
        // 所以改成「延后一拍 + 用树状态判断」：Parent / XamlRoot 还在就说明已经挂回去了，撤销释放。
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (Parent is not null || XamlRoot is not null)
            {
                Serilog.Log.Debug("合集分区：Unloaded 后仍在树上（reparent），保留 Reactor 树不重建");
                return;
            }

            _reactorHost?.Dispose();
            _reactorHost = null;
            _mountedViewModel = null;
            RootGrid.Children.Clear();
            Serilog.Log.Debug("合集分区：确认已离开可视树，释放 Reactor 树");
        });
    }

    /// <inheritdoc/>
    protected override void OnViewModelChanged(VideoPlayerSeasonSectionDetailViewModel? oldValue, VideoPlayerSeasonSectionDetailViewModel? newValue)
        => MountPanel(newValue);

    private void MountPanel(VideoPlayerSeasonSectionDetailViewModel? viewModel)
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
        _reactorHost.Mount(new VideoSeasonPanel(viewModel));
    }
}

/// <summary>
/// 视频合集区域基类.
/// </summary>
public abstract class VideoSeasonSectionBase : ReattachAwareControlBase<VideoPlayerSeasonSectionDetailViewModel>
{
}