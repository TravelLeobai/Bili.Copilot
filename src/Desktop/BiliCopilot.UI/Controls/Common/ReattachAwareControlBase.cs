// Copyright (c) Bili Copilot. All rights reserved.

using Richasy.WinUIKernel.Share.Base;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.Controls.Common;

/// <summary>
/// 能承受「摘下再挂回」的控件基类。
/// <para>
/// 背景（反编译 Richasy.WinUIKernel.Share.Base.LayoutUserControlBase 得到的事实）：
/// 它在构造函数里 <c>Loaded += OnLoaded; Unloaded += OnUnloaded;</c>，
/// 而它自己的 <c>OnUnloaded</c> 里第一件事就是
/// <code>
/// Loaded -= OnLoaded;
/// Unloaded -= OnUnloaded;
/// ControlBindings?.StopTracking?.Invoke();
/// </code>
/// 也就是说：<b>这类控件一生只经历一次 Loaded→Unloaded</b>。被 reparent（主题重载、DPI 变化、
/// 侧栏拖拽、Reactor 换 key 重排）之后，即使重新进入可视树，基类的 <c>OnLoaded</c> 也不会再来，
/// 派生类覆写的 <c>OnControlLoaded</c> 就再也不会执行 —— 订阅不再恢复、Reactor 宿主不再挂载、
/// 面板空白、列表不刷新。同一时刻基类还停了 x:Bind 跟踪，OneWay 绑定也会一起冻住。
/// </para>
/// <para>
/// 这里补上这条边：自己在构造函数里另挂一条 <c>Loaded</c>／<c>Unloaded</c>（基类的私有 handler 拿不到，
/// 只能挂自己的）。首次加载仍由基类负责，之后的每一次重挂/重卸由这里转发到派生类的
/// <c>OnControlLoaded</c>／<c>OnControlUnloaded</c>，并补回基类本该做的
/// <c>ControlBindings.Initialize</c>／<c>StopTracking</c>。
/// </para>
/// <para>
/// 派生类必须保证 <c>OnControlLoaded</c>／<c>OnControlUnloaded</c> 成对可重入：
/// 重挂会再调一次 <c>OnControlLoaded</c>，所以里面挂的事件必须能在 <c>OnControlUnloaded</c> 里
/// 一一退订，否则重挂一次就多一份订阅。
/// </para>
/// <para>
/// <b>这个基类救不了「同一轮里移除又加回」。</b> WinUI 有已知缺陷：元素在同一个布局轮里被摘掉再加回去，
/// 框架认为它「没有真正离开过」，于是<b>根本不发 Loaded</b>（microsoft-ui-xaml#8342，
/// 期望在 WinAppSDK 2.0 之前不会修）—— 这里挂的 <c>Loaded</c> 同样不会触发，重挂后的
/// <c>OnControlLoaded</c> 也就不会来。那种情况只能靠「延后一拍 + 用 Parent/XamlRoot 判断」
/// 兜住（见播放器侧栏六个分区的 ReleaseHostDeferred）。两者互补，<b>不能因为有这个基类就删掉延后逻辑</b>。
/// </para>
/// </summary>
/// <typeparam name="TViewModel">视图模型类型.</typeparam>
public abstract class ReattachAwareControlBase<TViewModel> : LayoutUserControlBase<TViewModel>
    where TViewModel : ViewModelBase
{
    private bool _hasLoadedOnce;

    private bool _hasUnloadedOnce;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReattachAwareControlBase{TViewModel}"/> class.
    /// </summary>
    protected ReattachAwareControlBase()
    {
        // 基类构造函数先跑、先订阅，所以首次 Loaded 时基类的 OnLoaded 一定排在前面，
        // 首次加载不会因为这里多挂一条而重复初始化.
        Loaded += OnSelfLoaded;
        Unloaded += OnSelfUnloaded;
    }

    private void OnSelfLoaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (!_hasLoadedOnce)
        {
            _hasLoadedOnce = true;
            if (!_hasUnloadedOnce)
            {
                // 真·首次加载：基类已经调过 OnControlLoaded，也只在这里调一次.
                return;
            }
        }

        // 走到这里说明基类已经退订（它只活到第一次 Unloaded），补上它本该做的事.
        ControlBindings?.Initialize?.Invoke();
        OnControlLoaded();
    }

    private void OnSelfUnloaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (!_hasUnloadedOnce)
        {
            // 首次卸载：基类的 OnUnloaded 已经 StopTracking + 调过 OnControlUnloaded，这里只记账.
            _hasUnloadedOnce = true;
            return;
        }

        // 之后每一次卸载都由这里补位，动作顺序与基类保持一致（先停止跟踪，再通知派生类）.
        ControlBindings?.StopTracking?.Invoke();
        OnControlUnloaded();
    }
}