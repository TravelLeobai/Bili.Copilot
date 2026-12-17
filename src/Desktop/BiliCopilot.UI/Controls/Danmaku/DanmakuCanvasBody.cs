// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Advanced.Win2D;
using static Microsoft.UI.Reactor.Advanced.Factories;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// Reactor.Advanced 的 <c>Win2DAnimatedCanvas</c> 宿主：把 <see cref="NativeDanmakuCanvas"/> 接到
/// <c>onDraw(session, args, state)</c> 与 <c>onUpdate(args, state)</c> 上.
/// <para>
/// 绘制本体仍然是 <see cref="NativeDanmakuCanvas"/> 里的那一套（图集 / SpriteBatch / 防崩守卫原样）：
/// 这里只是把它从「<c>new CanvasAnimatedControl</c> + <c>RootGrid.Children.Add</c>」换成 Reactor 的声明式画布.
/// state 直接传 <see cref="NativeDanmakuCanvas"/> 实例（组件实例在挂载期间不变，等价 UseDrawState 的稳态）.
/// </para>
/// </summary>
internal sealed class DanmakuCanvasBody : Component
{
    private readonly NativeDanmakuCanvas _owner;

    /// <summary>
    /// Initializes a new instance of the <see cref="DanmakuCanvasBody"/> class.
    /// </summary>
    /// <param name="owner">绘制本体.</param>
    public DanmakuCanvasBody(NativeDanmakuCanvas owner)
        => _owner = owner;

    /// <inheritdoc/>
    public override Element Render()
    {
        // preview.17 里 Win2DAnimatedCanvasElement 的 ClearColor / UseSharedDevice 是 init-only 属性，
        // 只能在对象初始值设定项里设；工厂方法返回的实例改不了它们 —— 这里不加，画布用控件默认值
        // （透明背景），真机若发现合成不对再改成 new Win2DAnimatedCanvasElement { ... } 直接构造.
        // preview.17 里 ClearColor / UseSharedDevice 是 init-only 属性，这里按默认值走；
        // 帧步长（TargetElapsedTime）由 .Set(Action<CanvasAnimatedControl>) 拿到底层控制后，交给面板的
        // SyncDanmakuFrameRate 与旧路径同一套逻辑设置（hw = Max(60, Min(panelHz, 240))）.
        var canvas = Win2DAnimatedCanvas(
            onUpdate: static (args, state) => ((NativeDanmakuCanvas)state!).ReactorUpdateHandler?.Invoke(args),
            onDraw: static (session, args, state) => ((NativeDanmakuCanvas)state!).DrawFromReactor(session, args),
            drawState: _owner);

        // 与旧路径对齐的两个画布属性（preview.17 里是 init-only，只能在对象初始化/with 里设）：
        // 透明底（ClearColor）+ 共享设备（UseSharedDevice，和图集/纹理用的共享设备一致）.
        canvas = canvas with
        {
            ClearColor = Microsoft.UI.Colors.Transparent,
            UseSharedDevice = true,
        };
        canvas = canvas.Set(_owner.AttachReactorControl);

        // 目标帧率：面板 SyncDanmakuFrameRate 算出的 hz（Max(60, Min(panelHz, 240))）经 .TargetFps 交给 Reactor；
        // 未设时保持 Reactor 默认（60），与旧路径未设步长前的行为一致.
        var fps = _owner.ReactorTargetFps;
        return fps > 0 ? canvas.TargetFps(fps) : canvas;
    }
}

/// <summary>
/// 弹幕画布暂停态的空壳：<see cref="NativeDanmakuCanvas.SetPaused"/> 暂停时把 Reactor 根换成它，
/// 让原 <c>DanmakuCanvasBody</c>（及其 Win2D <c>CanvasAnimatedControl</c>）整棵卸载 —— Unloaded 后
/// Win2D 会停掉游戏线程，Draw 回调与 Present 都不再发生；恢复时重新挂 <see cref="DanmakuCanvasBody"/>.
/// <para>
/// 为什么不用 <c>CanvasAnimatedControl.Paused</c>/Reactor 的 <c>IsPaused</c>：
/// ① Reactor 的 <c>IsPaused</c> 只跳过 onUpdate，onDraw 仍每 tick 触发，停不了 Draw+Present；
/// ② Win2D-on-WinUI3 下切 <c>CanvasAnimatedControl.Paused</c> 会唤醒一 tick 后永久停住游戏线程，
/// 同一控制实例恢复不回来。卸载/重挂是唯一既能停 Present 又能可靠恢复的路径.
/// </para>
/// </summary>
internal sealed class DanmakuCanvasPausedBody : Component
{
    /// <inheritdoc/>
    public override Element Render()
        => TextBlock(string.Empty);
}
