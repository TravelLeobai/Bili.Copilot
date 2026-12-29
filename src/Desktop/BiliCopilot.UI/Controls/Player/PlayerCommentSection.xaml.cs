// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Reactor;
using BiliCopilot.UI.Controls.Common;
using BiliCopilot.UI.ViewModels.Components;
using Microsoft.UI.Reactor.Hosting;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Controls.Player;

/// <summary>
/// 播放页侧边栏评论列表，内容由 Reactor 渲染.
/// </summary>
public sealed partial class PlayerCommentSection : PlayerCommentSectionBase
{
    private ReactorHostControl? _reactorHost;
    private CommentMainViewModel? _mountedViewModel;

    /// <summary>
    /// 是否隐藏评论区内部顶栏（仅视频播放页侧栏使用，将排序下拉框移到顶部 SelectorBar 右侧）.
    /// </summary>
    public bool HideHeader { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="PlayerCommentSection"/> class.
    /// </summary>
    public PlayerCommentSection() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded() => MountPanel(ViewModel);

    /// <inheritdoc/>
    protected override void OnControlUnloaded() => ReleaseHostDeferred();

    /// <summary>
    /// 延后一拍释放 Reactor 树。
    /// <para>
    /// reparent（主题重载 / DPI 变化 / 侧栏拖拽）也会走 Unloaded，但控件随即会被挂回去，
    /// 这时候立刻 Dispose 会把整个分区拆掉重建（评论列表回顶部、表情包重新拉取）。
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
                Serilog.Log.Debug("评论分区：排队期间换了新宿主，跳过释放");
                return;
            }

            if (Parent is not null || XamlRoot is not null)
            {
                Serilog.Log.Debug("评论分区：Unloaded 后仍在树上（reparent），保留 Reactor 树不重建");
                return;
            }

            host.Dispose();
            _reactorHost = null;
            _mountedViewModel = null;
            RootGrid.Children.Clear();
            Serilog.Log.Debug("评论分区：确认已离开可视树，释放 Reactor 树");
        });
    }

    /// <inheritdoc/>
    protected override void OnViewModelChanged(CommentMainViewModel? oldValue, CommentMainViewModel? newValue)
        => MountPanel(newValue);

    private void MountPanel(CommentMainViewModel? viewModel)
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
        _reactorHost.Mount(new CommentPanel(viewModel, HideHeader));
    }
}

/// <summary>
/// 播放页侧边栏评论列表基类.
/// </summary>
public abstract class PlayerCommentSectionBase : ReattachAwareControlBase<CommentMainViewModel>
{
}