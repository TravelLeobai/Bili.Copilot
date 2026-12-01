// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Reactor;
using BiliCopilot.UI.Controls.Common;
using BiliCopilot.UI.ViewModels.Components;
using Microsoft.UI.Reactor.Hosting;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Controls.Player;

/// <summary>
/// 播放列表面板区域，内容由 Reactor 渲染.
/// </summary>
public sealed partial class VideoPlaylistSection : VideoPlaylistSectionBase
{
    private ReactorHostControl? _reactorHost;
    private VideoPlayerPlaylistSectionDetailViewModel? _mountedViewModel;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoPlaylistSection"/> class.
    /// </summary>
    public VideoPlaylistSection() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded() => MountPanel(ViewModel);

    /// <inheritdoc/>
    protected override void OnControlUnloaded() => ReleaseHostDeferred();

    /// <summary>
    /// 延后一拍释放 Reactor 树。
    /// <para>
    /// reparent（主题重载 / DPI 变化 / 侧栏拖拽）也会走 Unloaded，但控件随即会被挂回去，
    /// 这时候立刻 Dispose 会把整个分区拆掉重建（播放列表回顶部、封面重新解码）。
    /// 不能靠「Loaded 到来就撤销」：基类在第一次 Unloaded 时就把自己的 Loaded/Unloaded 退订了。
    /// </para>
    /// <para>
    /// 回调里两个判据缺一不可：
    /// ① 先确认「还是当初那个宿主」——排队期间 ViewModel 变了会触发 MountPanel 换新宿主，
    ///   只按字段释放就会把新宿主 Dispose 掉，面板从此空白到下次重挂；
    /// ② 再用树状态判断是否真的离树——Parent / XamlRoot 还在说明已经挂回去了。
    /// </para>
    /// </summary>
    private void ReleaseHostDeferred()
    {
        var host = _reactorHost;
        if (host is null)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!ReferenceEquals(_reactorHost, host))
            {
                Serilog.Log.Debug("播放列表分区：排队期间换了新宿主，跳过释放");
                return;
            }

            if (Parent is not null || XamlRoot is not null)
            {
                Serilog.Log.Debug("播放列表分区：Unloaded 后仍在树上（reparent），保留 Reactor 树不重建");
                return;
            }

            host.Dispose();
            _reactorHost = null;
            _mountedViewModel = null;
            RootGrid.Children.Clear();
            Serilog.Log.Debug("播放列表分区：确认已离开可视树，释放 Reactor 树");
        });
    }

    /// <inheritdoc/>
    protected override void OnViewModelChanged(VideoPlayerPlaylistSectionDetailViewModel? oldValue, VideoPlayerPlaylistSectionDetailViewModel? newValue)
        => MountPanel(newValue);

    private void MountPanel(VideoPlayerPlaylistSectionDetailViewModel? viewModel)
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
        _reactorHost.Mount(new VideoPlaylistPanel(viewModel));
    }
}

/// <summary>
/// 播放列表面板基类.
/// </summary>
public abstract class VideoPlaylistSectionBase : ReattachAwareControlBase<VideoPlayerPlaylistSectionDetailViewModel>
{
}