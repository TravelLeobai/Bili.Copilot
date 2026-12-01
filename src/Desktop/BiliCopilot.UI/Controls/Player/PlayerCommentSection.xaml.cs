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
    /// Initializes a new instance of the <see cref="PlayerCommentSection"/> class.
    /// </summary>
    public PlayerCommentSection() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded() => MountPanel(ViewModel);

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        // reparent（主题重载 / DPI 变化 / 侧栏拖拽）也会走 Unloaded，但控件随即会被挂回去；
        // 这时候立刻 Dispose 会把整个分区拆掉重建（评论列表回顶部、表情包重新拉取）。
        // 不能靠「Loaded 到来就撤销」：基类在第一次 Unloaded 时就把自己的 Loaded/Unloaded 退订了。
        // 所以改成「延后一拍 + 用树状态判断」：Parent / XamlRoot 还在就说明已经挂回去了，撤销释放。
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (Parent is not null || XamlRoot is not null)
            {
                Serilog.Log.Debug("评论分区：Unloaded 后仍在树上（reparent），保留 Reactor 树不重建");
                return;
            }

            _reactorHost?.Dispose();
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
        _reactorHost.Mount(new CommentPanel(viewModel));
    }
}

/// <summary>
/// 播放页侧边栏评论列表基类.
/// </summary>
public abstract class PlayerCommentSectionBase : ReattachAwareControlBase<CommentMainViewModel>
{
}