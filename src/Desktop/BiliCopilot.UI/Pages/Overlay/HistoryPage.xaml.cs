// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Reactor;
using BiliCopilot.UI.ViewModels.View;
using Microsoft.UI.Reactor.Hosting;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Pages.Overlay;

/// <summary>
/// HistoryPage 页面，布局由 Reactor 渲染.
/// </summary>
public sealed partial class HistoryPage : HistoryPageBase
{
    private ReactorHostControl? _host;
    private long _visibilityToken;

    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryPage"/> class.
    /// </summary>
    public HistoryPage()
    {
        InitializeComponent();
        MountHost();

        // 浮层页在 OverlayFrame 里同样只切 Visibility（切到别的浮层时被折叠），
        // 所以「离开页面」只能靠 Visibility 变化识别：折叠即释放渲染宿主，重新可见再挂新的.
        _visibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);
    }

    /// <inheritdoc/>
    protected override void OnPageLoaded()
        => ViewModel.InitializeCommand.Execute(default);

    /// <inheritdoc/>
    protected override void OnPageUnloaded()
    {
        // OverlayFrame.GoBack / ClearBackStack 会把页面从树里摘掉，这时才是真 Unloaded；
        // 该实例此后不再复用，顺手释放宿主与回调.
        UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityToken);
        ReleaseHost();
        base.OnPageUnloaded();
    }

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (Visibility == Visibility.Visible)
        {
            MountHost();
            return;
        }

        ReleaseHost();
    }

    private void MountHost()
    {
        if (_host is not null)
        {
            return;
        }

        var host = new ReactorHostControl();
        _host = host;
        RootGrid.Children.Add(host);
        host.Mount(new HistoryShell(ViewModel));
    }

    // ReactorHostControl.Dispose 不可逆：Dispose 之后 RequestRender 见到 _disposed 直接 return，
    // reconciler 也已 Dispose、Loaded/Unloaded 处理器已摘，同一个实例再 Mount 只会留一块空白，
    // 所以释放之后要挂就必须整只换新的.
    private void ReleaseHost()
    {
        var host = _host;
        if (host is null)
        {
            return;
        }

        _host = null;
        RootGrid.Children.Clear();
        host.Dispose();
    }
}

/// <summary>
/// HistoryPage 基类.
/// </summary>
public abstract class HistoryPageBase : LayoutPageBase<HistoryPageViewModel>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryPageBase"/> class.
    /// </summary>
    protected HistoryPageBase() => ViewModel = this.Get<HistoryPageViewModel>();
}