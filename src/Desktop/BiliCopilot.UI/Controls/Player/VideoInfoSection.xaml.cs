// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Reactor;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Controls.Common;
using BiliCopilot.UI.ViewModels.Components;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Controls.Player;

/// <summary>
/// 视频信息区域，内容由 Reactor 渲染（内部沿用原有信息与操作控件）.
/// </summary>
public sealed partial class VideoInfoSection : VideoInfoSectionBase
{
    private ReactorHostControl? _reactorHost;
    private VideoPlayerInfoSectionDetailViewModel? _mountedViewModel;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoInfoSection"/> class.
    /// </summary>
    public VideoInfoSection() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded() => MountPanel(ViewModel);

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        // reparent（主题重载 / DPI 变化 / 侧栏拖拽）也会走 Unloaded，但控件随即会被挂回去；
        // 这时候立刻 Dispose 会把整个分区拆掉重建（UP 主头像、简介重新解码/首屏闪一下）。
        // 不能靠「Loaded 到来就撤销」：基类在第一次 Unloaded 时就把自己的 Loaded/Unloaded 退订了。
        // 所以改成「延后一拍 + 用树状态判断」：Parent / XamlRoot 还在就说明已经挂回去了，撤销释放。
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (Parent is not null || XamlRoot is not null)
            {
                Serilog.Log.Debug("信息分区：Unloaded 后仍在树上（reparent），保留 Reactor 树不重建");
                return;
            }

            if (_reactorHost is not null)
            {
                _reactorHost.Loaded -= OnPanelLoaded;
            }

            _reactorHost?.Dispose();
            _reactorHost = null;
            _mountedViewModel = null;
            RootGrid.Children.Clear();
            Serilog.Log.Debug("信息分区：确认已离开可视树，释放 Reactor 树");
        });
    }

    /// <inheritdoc/>
    protected override void OnViewModelChanged(VideoPlayerInfoSectionDetailViewModel? oldValue, VideoPlayerInfoSectionDetailViewModel? newValue)
        => MountPanel(newValue);

    private void MountPanel(VideoPlayerInfoSectionDetailViewModel? viewModel)
    {
        if (viewModel is null || ReferenceEquals(viewModel, _mountedViewModel))
        {
            return;
        }

        _reactorHost?.Dispose();
        RootGrid.Children.Clear();

        _mountedViewModel = viewModel;
        _reactorHost = new ReactorHostControl();

        // 性能探针：侧栏根元素的 Loaded 才算"真的挂上去了"，在这里收尾 Detail.Panel.Mount。
        // 探针关闭时不挂事件，零开销.
        if (PerfProbe.IsEnabled)
        {
            _reactorHost.Loaded += OnPanelLoaded;
        }

        RootGrid.Children.Add(_reactorHost);
        _reactorHost.Mount(new VideoInfoPanel(viewModel));

        // 性能探针：在挂载这一刻投一个低优先级回调，测"UI 线程跑到下一个空闲点"要多久，
        // 近似于挂载后的第一次布局/渲染.
        PerfProbe.QueueDetailPanelFirstRenderProbe();
    }

    private void OnPanelLoaded(object sender, RoutedEventArgs e)
    {
        if (_reactorHost is not null)
        {
            _reactorHost.Loaded -= OnPanelLoaded;
        }

        PerfProbe.CompleteDetailPanelMountProbe();
    }
}

/// <summary>
/// 视频信息区域基类.
/// </summary>
public abstract class VideoInfoSectionBase : ReattachAwareControlBase<VideoPlayerInfoSectionDetailViewModel>
{
}