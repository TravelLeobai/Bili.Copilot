// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Extensions;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Xaml.Media;
using Richasy.BiliKernel.Models.Search;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Controls.Components;

/// <summary>
/// 应用搜索框.
/// <para>
/// 生命周期约定（Reactor 复用这个控件时必须遵守）：
/// 实例只创建一次；建议/热搜两个列表的 <c>ItemsSource</c> 由 XAML 的 <c>x:Bind</c> 挂一次，
/// <b>代码里不许再把它们置空</b> —— <c>x:Bind</c> 默认 OneTime，置空之后不会自己绑回来，
/// 表现就是"建议浮层再也没有内容、热搜永远是空的"。
/// </para>
/// </summary>
public sealed partial class AppSearchBox : AppSearchBoxBase
{
    private string _prefilledText = string.Empty;
    private bool _suppressSuggestions;
    private bool _lifecycleHooked;
    private bool _isLoaded;
    private bool _queryButtonHooked;

    /// <summary>
    /// Initializes a new instance of the <see cref="AppSearchBox"/> class.
    /// </summary>
    public AppSearchBox()
    {
        InitializeComponent();
        HookLifecycle();
    }

    /// <summary>
    /// 预填搜索词.
    /// 搜索结果页顶栏复用这个搜索框：进来时带上当前关键词，用户点一下（点击或获得焦点）就会清空，
    /// 等于直接开始新搜索.
    /// </summary>
    /// <param name="keyword">要预填的关键词.</param>
    public void PrefillKeyword(string keyword)
    {
        // 先把两个列表源补齐：这一步是幂等空操作，历史遗留的"已经被置空"的实例能在这里自愈.
        EnsureListSources();

        var text = keyword ?? string.Empty;
        _prefilledText = text;
        _suppressSuggestions = true;
        ViewModel.Keyword = text;
        Box.Text = text;

        // 预填不该把建议列表也弹出来：浮层是 Popup，会浮在分区栏上面把点击吃掉。
        // 这里只关浮层，既不碰 ItemsSource（它是 OneTime 绑定，置空就再也回不来），
        // 也不清集合 —— ViewModel 是单例，Suggestion 是首页搜索框和结果页顶栏共用的同一份，
        // 在这里 Clear() 会把首页正在显示的建议一起清掉。集合由 ViewModel 在"发起新请求"时清.
        CloseSuggestionOverlay();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, CloseSuggestionOverlay);
    }

    /// <summary>
    /// 强制收起建议浮层（结果页顶栏用：浮层是 Popup，会挡住下面的分区栏）.
    /// 这个方法会被 Reactor 每次 Render 调用一次，所以这里必须便宜且幂等.
    /// <para>
    /// 只关本控件自己的浮层，不动 <see cref="SearchBoxViewModel.Suggestion"/>：
    /// ViewModel 是单例，那个集合是首页搜索框和结果页顶栏共用的同一份，
    /// 在这里 Clear() 会把首页正在显示的建议一起清空（审查 F3）。
    /// 集合该清的时候由 ViewModel 在"发起新请求"时清，并且带令牌校验.
    /// </para>
    /// </summary>
    public void SuppressSuggestions()
    {
        EnsureListSources();

        // 已经压制、浮层也关着：什么都不用做（每帧都会进来，这里基本都是这条路）.
        if (_suppressSuggestions && !Box.IsSuggestionListOpen)
        {
            return;
        }

        _suppressSuggestions = true;
        CloseSuggestionOverlay();
    }

    /// <summary>
    /// 收起已经展开的浮层（建议列表 + 热搜），不动已输入文本，也不动数据源.
    /// </summary>
    public void CollapseOverlays()
    {
        EnsureListSources();
        Box.IsSuggestionListOpen = false;
        HotSearchFlyout.Hide();
    }

    /// <summary>
    /// 取消还在飞的建议请求 —— 只取消<b>本控件发起</b>的那个.
    /// <para>
    /// ViewModel 是单例，首页搜索框和结果页顶栏共用同一个实例、同一份在飞请求：
    /// 卸载时无条件取消会把另一个搜索框正在等的响应掐掉，而且对方不会自动重发（审查 F4）。
    /// 这里把 <c>this</c> 当 owner 传进去，由 ViewModel 比对发起者：
    /// 不是自己发的就原样留着，响应回来后由令牌判断归属.
    /// </para>
    /// </summary>
    public void CancelPendingRequests()
        => ViewModel.TryCancelSuggestCommand.Execute(this);

    /// <summary>
    /// 聚焦并把输入框内容全选.
    /// </summary>
    public void FocusAndSelectAll()
    {
        EnsureListSources();
        Box.Focus(FocusState.Programmatic);

        if (TrySelectAllText())
        {
            return;
        }

        // 模板还没套上（控件刚建、还没进可视图）时拿不到内部 TextBox，等一帧再试.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => TrySelectAllText());
    }

    private bool TrySelectAllText()
    {
        var textBox = FindDescendant<TextBox>(Box);
        if (textBox is null)
        {
            return false;
        }

        textBox.Focus(FocusState.Programmatic);
        textBox.SelectAll();
        return true;
    }

    /// <summary>
    /// WinUI 3 的 AutoSuggestBox 没有公开的 TextBox / QueryButton 属性，
    /// 从模板树里按类型（与可选条件）广度优先查找子控件.
    /// </summary>
    private static T? FindDescendant<T>(DependencyObject root, Func<T, bool>? predicate = null)
        where T : DependencyObject
    {
        var pending = new Queue<DependencyObject>();
        pending.Enqueue(root);
        while (pending.Count > 0)
        {
            var node = pending.Dequeue();
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                if (child is T target && (predicate is null || predicate(target)))
                {
                    return target;
                }

                pending.Enqueue(child);
            }
        }

        return null;
    }

    /// <summary>
    /// 把 <see cref="AppSearchBox"/> 自己的 Loaded/Unloaded 挂上，只挂一次.
    /// <para>
    /// 不在这里于 Unloaded 时退订，是故意的：<c>LayoutUserControlBase</c> 在 Unloaded 里会退订它自己的
    /// Loaded/Unloaded，控件被 Reactor 摘下来再挂回去（跨断点换 key 就会发生）就再也收不到 Loaded。
    /// 这里订阅的是本实例自己的事件，不构成对外引用，所以让它活到实例结束才是安全的做法。
    /// </para>
    /// </summary>
    private void HookLifecycle()
    {
        if (_lifecycleHooked)
        {
            return;
        }

        _lifecycleHooked = true;
        Loaded -= OnSearchBoxLoaded;
        Loaded += OnSearchBoxLoaded;
        Unloaded -= OnSearchBoxUnloaded;
        Unloaded += OnSearchBoxUnloaded;
    }

    private void OnSearchBoxLoaded(object sender, RoutedEventArgs e)
    {
        // 同一次可见期内 Loaded 可能重复触发（模板重套、父级重排），这里只认第一次.
        if (_isLoaded)
        {
            return;
        }

        _isLoaded = true;
        EnsureListSources();
        AttachQueryButtonAnimatedIcon();
    }

    private void AttachQueryButtonAnimatedIcon()
    {
        if (_queryButtonHooked || Box is null || SearchQueryAnimatedIcon is null)
        {
            return;
        }

        var queryButton = FindDescendant<Button>(Box, static button => string.Equals(button.Name, "QueryButton", StringComparison.Ordinal));
        if (queryButton is not null)
        {
            _queryButtonHooked = true;
            AnimatedIconHelper.Attach(queryButton, SearchQueryAnimatedIcon);
            return;
        }

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_queryButtonHooked || Box is null || SearchQueryAnimatedIcon is null)
            {
                return;
            }

            var deferredButton = FindDescendant<Button>(Box, static button => string.Equals(button.Name, "QueryButton", StringComparison.Ordinal));
            if (deferredButton is not null)
            {
                _queryButtonHooked = true;
                AnimatedIconHelper.Attach(deferredButton, SearchQueryAnimatedIcon);
            }
        });
    }

    private void OnSearchBoxUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_isLoaded)
        {
            return;
        }

        _isLoaded = false;

        // 卸载清理三件事：掐掉还在飞的建议请求、收掉两个浮层、把列表源补齐。
        // 不重置 _suppressSuggestions / _prefilledText：实例被 Reactor 摘下来再挂回去时要保持原状，
        // 否则跨断点重排之后"点一下清空预填词"就失效了.
        CancelPendingRequests();
        CollapseOverlays();
        EnsureListSources();
    }

    /// <summary>
    /// 两个列表的 ItemsSource 是 XAML 里的 x:Bind（OneTime）。正常路径上永远不会为 null，
    /// 这里只是在被外部置空过的实例上补回一次，成本是两次引用比较.
    /// </summary>
    private void EnsureListSources()
    {
        if (ViewModel is null)
        {
            return;
        }

        if (Box is not null && Box.ItemsSource is null)
        {
            Box.ItemsSource = ViewModel.Suggestion;
        }

        if (HotSearchView is not null && HotSearchView.ItemsSource is null)
        {
            HotSearchView.ItemsSource = ViewModel.HotSearchItems;
        }
    }

    /// <summary>
    /// 收起本控件自己的建议浮层，已经关着就不写（空写也会走一遍依赖属性，每帧调用要省）.
    /// 只动浮层，不动 <see cref="SearchBoxViewModel.Suggestion"/> —— 那是单例共享集合.
    /// </summary>
    private void CloseSuggestionOverlay()
    {
        if (Box is not null && Box.IsSuggestionListOpen)
        {
            Box.IsSuggestionListOpen = false;
        }
    }

    private void OnBoxPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        // 用户开始自己操作了，放开建议.
        _suppressSuggestions = false;

        // 只有"还是上次预填的那个词"才清空：用户自己输入的过程中点击不该被抹掉.
        if (!string.IsNullOrEmpty(_prefilledText) && string.Equals(Box.Text, _prefilledText, StringComparison.Ordinal))
        {
            _prefilledText = string.Empty;
            Box.Text = string.Empty;
            ViewModel.Keyword = string.Empty;
            Box.IsSuggestionListOpen = false;
        }
    }

    private void OnKeywordChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_suppressSuggestions)
        {
            // 预填阶段不拉建议，也不让列表弹出来.
            Box.IsSuggestionListOpen = false;
            return;
        }

        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            // 带上自己的实例当 owner：取消/归属判定都按"谁发的"来算，单例共享状态下才不会互相误伤.
            ViewModel.ReloadSuggestionsCommand.Execute(this);
        }
    }

    private void OnBoxGettingFocus(UIElement sender, Microsoft.UI.Xaml.Input.GettingFocusEventArgs args)
    {
        if (!Box.IsSuggestionListOpen)
        {
            ViewModel.Keyword = " ";
            ViewModel.Keyword = string.Empty;
        }
    }

    private void OnHotSearchFlyoutOpened(object sender, object e)
        => ViewModel.LoadHotSearchCommand.Execute(default);

    private void OnHotSearchItemInvoked(object sender, ItemClickEventArgs args)
    {
        var context = args.ClickedItem as HotSearchItem;
        if (context is not null)
        {
            ViewModel.Keyword = context.Keyword;
            var vm = new SearchSuggestItemViewModel(new SearchSuggestItem(context.Keyword, context.Keyword));
            ViewModel.SearchCommand.Execute(vm);
        }

        HotSearchFlyout.Hide();
    }

    private void OnQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is SearchSuggestItemViewModel item)
        {
            ViewModel.SearchCommand.Execute(item);
        }
        else if (!string.IsNullOrEmpty(args.QueryText))
        {
            var vm = new SearchSuggestItemViewModel(new SearchSuggestItem(args.QueryText, args.QueryText));
            ViewModel.SearchCommand.Execute(vm);
        }

        CancelPendingRequests();

        // 建议浮层是 Popup，跳到结果页后它还会浮在最上层，提交时就要收掉.
        // 这里只收浮层，不清集合：集合是单例共享的，清了会顺手清掉另一个搜索框正在显示的建议.
        CloseSuggestionOverlay();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, CloseSuggestionOverlay);
    }
}

/// <summary>
/// 应用搜索框的基类.
/// </summary>
public abstract class AppSearchBoxBase : LayoutUserControlBase<SearchBoxViewModel>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AppSearchBoxBase"/> class.
    /// </summary>
    protected AppSearchBoxBase() => ViewModel = this.Get<SearchBoxViewModel>();
}
