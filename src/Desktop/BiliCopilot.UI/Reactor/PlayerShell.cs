using System.Collections.Frozen;
// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Core;
using BiliCopilot.UI.ViewModels.Core;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 播放器窗口外壳（Reactor 版）.
/// <para>
/// 壳负责窗口级排布与状态切换：全屏层叠容器、成熟 XAML 控件 <see cref="PlayerOverlay"/> 的稳定宿主、
/// 无媒体时的空态占位。播放器的加载态/错误态/弹幕/传输控件/直播面板/统计浮层仍在
/// <see cref="PlayerOverlay"/> 内按原模板与 x:Bind 渲染（保留 VisualState、Composition 动画与无障碍名）.
/// </para>
/// <para>
/// 【生命周期铁律】本组件绝不 new <see cref="PlayerViewModel"/> / <c>PlayerSurface</c>，
/// 也不在渲染中重建 <see cref="PlayerOverlay"/>：两者都由 <see cref="PlayerViewModel"/> 在窗口首次
/// 显示时创建一次并持有；壳只通过 <see cref="XamlHostElement"/> 把同一个实例挂进树。
/// Reactor 重渲染时 XamlHostElement 的就地更新不会重跑工厂，因此底层 mpv client / 播放控件不重建。
/// </para>
/// </summary>
public sealed class PlayerShell : ReactiveComponentBase
{
    /// <summary>
    /// 壳层真正渲染到的属性白名单（不用 UseObservableTree：PositionText / 弹幕等高频属性不触发壳重渲染）.
    /// </summary>
    private static readonly FrozenSet<string> ShellProperties = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(PlayerViewModel.IsConnecting),
        nameof(PlayerViewModel.Player),
        nameof(PlayerViewModel.ErrorMessage),
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly PlayerViewModel _viewModel;
    private readonly PlayerOverlay _overlay;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlayerShell"/> class.
    /// </summary>
    /// <param name="viewModel">播放器视图模型（由 PlayerViewModel 持有，壳不创建也不释放）.</param>
    /// <param name="overlay">成熟的 XAML 播放器覆盖层实例（只创建一次，壳只托管）.</param>
    public PlayerShell(PlayerViewModel viewModel, PlayerOverlay overlay)
    {
        _viewModel = viewModel;
        _overlay = overlay;
    }

    /// <summary>
    /// 被托管的 XAML 覆盖层实例（供窗口级提示/标题栏内边距等既有代码直接访问）.
    /// </summary>
    public PlayerOverlay Overlay => _overlay;

    /// <inheritdoc/>
    public override Element Render()
    {
        var viewModel = _viewModel;
        var overlay = _overlay;

        UsePropertySubscription(viewModel, ShellProperties);

        // 数据变化在 Render 里直接赋值给成熟控件（XamlHostElement 的工厂只在挂载时执行一次）.
        if (!ReferenceEquals(overlay.ViewModel, viewModel))
        {
            overlay.ViewModel = viewModel;
        }

        // 壳层空态：已结束连接、没有可用 Player 且没有错误文案时，才显示占位；
        // 加载中（IsConnecting）与非空错误由 PlayerOverlay 内既有 LoadingWidget / NextTip 负责，不重复绘制.
        var showEmpty = !viewModel.IsConnecting
            && viewModel.Player is null
            && string.IsNullOrEmpty(viewModel.ErrorMessage);

        Element stateLayer = showEmpty
            ? Border(
                    TextBlock("暂无播放内容")
                        .FontSize(14)
                        .Opacity(0.7)
                        .HAlign(HorizontalAlignment.Center)
                        .VAlign(VerticalAlignment.Center))
                .IsHitTestVisible(false)
                .WithKey("player-shell-empty")
            : TextBlock(string.Empty).Height(0);

        return Grid(
            [GridSize.Star()],
            [GridSize.Star()],
            new XamlHostElement(() => overlay, _ => { })
                .WithKey("player-overlay-host")
                .Grid(row: 0, column: 0),
            stateLayer
                .Grid(row: 0, column: 0))
            .WithKey("player-shell");
    }
}
