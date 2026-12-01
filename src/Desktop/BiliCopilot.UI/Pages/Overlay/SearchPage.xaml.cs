// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Reactor;
using BiliCopilot.UI.ViewModels.View;
using Microsoft.UI.Reactor.Hosting;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Pages.Overlay;

/// <summary>
/// 搜索结果页面.
/// 页面本身只留一个 <see cref="ReactorHostControl"/> 挂载点，顶栏、分区栏、结果区与三种状态
/// 全部由 Reactor 的 <see cref="SearchShell"/> 渲染.
/// </summary>
public sealed partial class SearchPage : SearchPageBase, IParameterPage
{
    private ReactorHostControl? _reactorHost;
    private string _keyword = string.Empty;

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchPage"/> class.
    /// </summary>
    public SearchPage()
    {
        InitializeComponent();
        Loaded += OnShellLoaded;
        Unloaded += OnShellUnloaded;
        MountShell();
    }

    public void SetParameter(object? parameter)
    {
        if (parameter is string keyword)
        {
            _keyword = keyword;
        }
    }

    /// <inheritdoc/>
    protected override void OnPageLoaded()
    {
        if (!string.IsNullOrEmpty(_keyword))
        {
            ViewModel.SearchCommand.Execute(_keyword);
        }
    }

    protected override void OnPageUnloaded()
        => _keyword = string.Empty;

    /// <summary>
    /// 页面被重新挂回树上时兜底重挂一次（上一次卸载已经把宿主 Dispose 掉了）。
    /// </summary>
    private void OnShellLoaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
        => MountShell();

    /// <summary>
    /// 页面卸载时把宿主拆掉：不 Dispose 的话 Reactor 的渲染循环和订阅会跟着页面实例一起留着。
    /// 宿主里面的搜索框由 AppSearchBox 自己在 Unloaded 里 cancel/收浮层/补数据源，这里不用管.
    /// </summary>
    private void OnShellUnloaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
        => UnmountShell();

    private void MountShell()
    {
        if (_reactorHost is not null)
        {
            return;
        }

        _reactorHost = new ReactorHostControl();
        RootGrid.Children.Add(_reactorHost);
        _reactorHost.Mount(new SearchShell(ViewModel));
    }

    private void UnmountShell()
    {
        _reactorHost?.Dispose();
        _reactorHost = null;
        RootGrid.Children.Clear();
    }
}

/// <summary>
/// 搜索页面基类.
/// </summary>
public abstract class SearchPageBase : LayoutPageBase<SearchPageViewModel>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SearchPageBase"/> class.
    /// </summary>
    protected SearchPageBase() => ViewModel = this.Get<SearchPageViewModel>();
}
