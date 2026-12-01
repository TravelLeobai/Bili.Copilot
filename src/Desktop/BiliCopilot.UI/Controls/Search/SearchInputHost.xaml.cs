// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Components;
using BiliCopilot.UI.ViewModels.Components;

namespace BiliCopilot.UI.Controls.Search;

/// <summary>
/// 搜索输入区的粗粒度宿主.
/// <para>
/// 目的只有一个：让 <see cref="AppSearchBox"/> <b>只被创建一次</b>。
/// Reactor 的 <c>XamlHostElement</c> 每次 Render 都会现造一个宿主元素对象（<c>ViewLaterShell.Host</c> 就是这种），
/// 一旦外面那层容器换了 key（比如搜索页跨过 1000 DIP 断点时 <c>search-header</c> ↔ <c>search-header-narrow</c>），
/// Reactor 会把旧子树摘掉再挂新的；如果那层子树里直接 <c>new AppSearchBox()</c>，输入框、Flyout、焦点、
/// 建议集合全都跟着重建。这个控件把实例钉在自己身上，外面怎么重排都只是"挪动"，不是"重建"。
/// </para>
/// <para>
/// 它自己不订阅 Loaded/Unloaded。基类 <c>LayoutUserControlBase</c> 在 Unloaded 里会退订自己的
/// Loaded/Unloaded（反编译确认），控件被摘下来再挂回去就再也收不到 Loaded —— 这个坑不往下传。
/// </para>
/// </summary>
public sealed partial class SearchInputHost : UserControl
{
    /// <summary>
    /// 搜索框视图模型.
    /// 留空时沿用 <see cref="AppSearchBox"/> 自己从 DI 拿到的 <see cref="SearchBoxViewModel"/> 单例，
    /// 所以 Reactor 侧不传也不会把搜索框弄坏.
    /// </summary>
    public static readonly DependencyProperty ViewModelProperty = DependencyProperty.Register(
        nameof(ViewModel),
        typeof(SearchBoxViewModel),
        typeof(SearchInputHost),
        new PropertyMetadata(null, OnViewModelChanged));

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchInputHost"/> class.
    /// </summary>
    public SearchInputHost() => InitializeComponent();

    /// <summary>
    /// 搜索框视图模型. 换绑只换数据源，不重建 <see cref="AppSearchBox"/>.
    /// </summary>
    public SearchBoxViewModel? ViewModel
    {
        get => (SearchBoxViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    /// <summary>
    /// 里面那个搜索框实例. 常规入口都在本类上，这个只在需要时兜底.
    /// </summary>
    public AppSearchBox SearchBox => SearchBoxControl;

    /// <summary>
    /// 预填搜索词：带上当前关键词，用户点一下清空、直接开新搜索.
    /// </summary>
    /// <param name="keyword">要预填的关键词.</param>
    public void PrefillKeyword(string keyword)
        => SearchBoxControl.PrefillKeyword(keyword);

    /// <summary>
    /// 压制建议浮层（结果页顶栏用：浮层是 Popup，会挡住下面的分区栏）。
    /// 幂等，可以在每次 Reactor Render 里调.
    /// </summary>
    public void SuppressSuggestions()
        => SearchBoxControl.SuppressSuggestions();

    /// <summary>
    /// 收起已经展开的浮层（建议列表 + 热搜），不动已输入文本，也不动数据源.
    /// </summary>
    public void CollapsePopups()
        => SearchBoxControl.CollapseOverlays();

    /// <summary>
    /// 聚焦并把输入框内容全选.
    /// </summary>
    public void FocusAndSelectAll()
        => SearchBoxControl.FocusAndSelectAll();

    /// <summary>
    /// 取消还在飞的建议请求（页面离开 / 宿主卸载时调）.
    /// </summary>
    public void CancelPendingRequests()
        => SearchBoxControl.CancelPendingRequests();

    /// <summary>
    /// 把搜索框放回 / 移出 Tab 序列.
    /// </summary>
    /// <param name="isTabStop">是否作为 Tab 停靠点.</param>
    public void SetTabStop(bool isTabStop)
        => SearchBoxControl.IsTabStop = isTabStop;

    private static void OnViewModelChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not SearchInputHost host)
        {
            return;
        }

        // null 表示"跟随 AppSearchBox 自带的 DI 单例"，不能把它写进去 ——
        // AppSearchBoxBase 里所有成员都默认 ViewModel 非空，写 null 等于把搜索框拆掉.
        if (args.NewValue is SearchBoxViewModel viewModel)
        {
            host.SearchBoxControl.ViewModel = viewModel;
        }
    }
}
