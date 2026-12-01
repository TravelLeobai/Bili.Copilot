// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Reactor;
using BiliCopilot.UI.ViewModels.View;
using Microsoft.UI.Reactor.Hosting;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Pages;

/// <summary>
/// 流行视频页，布局由 Reactor 渲染.
/// </summary>
public sealed partial class PopularPage : PopularPageBase
{
    private ReactorHostControl? _host;
    private long _visibilityToken;

    /// <summary>
    /// Initializes a new instance of the <see cref="PopularPage"/> class.
    /// </summary>
    public PopularPage()
    {
        InitializeComponent();
        MountHost();

        // MainFrame 导航时只切 Visibility、页面实例一直留在 RootGrid 里（既不会 Unloaded，
        // 也没人 Dispose），访问过的页面就会永久驻留并继续跑 Render。这里自己盯 Visibility：
        // 被折叠就释放渲染宿主，重新可见时再挂一个新的.
        _visibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);
    }

    /// <inheritdoc/>
    protected override void OnPageLoaded() => ViewModel.InitializeCommand.Execute(default);

    /// <inheritdoc/>
    protected override void OnPageUnloaded()
    {
        // 真被摘下树时（浮层页 GoBack 会走到，主框架页不会）顺手把宿主也放掉，
        // 否则这个即将被丢弃的实例会把整棵 Reactor 树挂到 GC 根上.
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
        host.Mount(new PopularShell(ViewModel));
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
/// 流行视频页面基类.
/// </summary>
public abstract class PopularPageBase : LayoutPageBase<PopularPageViewModel>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PopularPageBase"/> class.
    /// </summary>
    protected PopularPageBase() => ViewModel = this.Get<PopularPageViewModel>();
}