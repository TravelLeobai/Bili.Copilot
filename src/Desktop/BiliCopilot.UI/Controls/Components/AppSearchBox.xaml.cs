// Copyright (c) Bili Copilot. All rights reserved.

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
        // 这里只清数据、只关浮层，不碰 ItemsSource（它是 OneTime 绑定，置空就再也回不来）.
        ClearSuggestionsQuietly();
        Box.IsSuggestionListOpen = false;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            ClearSuggestionsQuietly();
            Box.IsSuggestionListOpen = false;
        });
    }

    /// <summary>
    /// 强制收起建议浮层（结果页顶栏用：浮层是 Popup，会挡住下面的分区栏）.
    /// 这个方法会被 Reactor 每次 Render 调用一次，所以这里必须便宜且幂等.
    /// </summary>
    public void SuppressSuggestions()
    {
        EnsureListSources();

        // 已经压制、浮层也关着、集合本来就空：什么都不用做。
        // 空集合上的 Clear() 一样会发 Reset 通知，绑在同一个单例集合上的列表会被无谓地刷一遍.
        if (_suppressSuggestions && !Box.IsSuggestionListOpen && ViewModel.Suggestion.Count == 0)
        {
            return;
        }

        _suppressSuggestions = true;
        ClearSuggestionsQuietly();
        Box.IsSuggestionListOpen = false;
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
    /// 取消还在飞的建议请求.
    /// </summary>
    public void CancelPendingRequests()
        => ViewModel.TryCancelSuggestCommand.Execute(default);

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
        var textBox = FindInnerTextBox(Box);
        if (textBox is null)
        {
            return false;
        }

        textBox.Focus(FocusState.Programmatic);
        textBox.SelectAll();
        return true;
    }

    /// <summary>
    /// WinUI 3 的 AutoSuggestBox 没有公开的 TextBox 属性（已核对 Microsoft.WinUI 1.8 元数据），
    /// 全选只能从模板树里把那个 TextBox 找出来.
    /// </summary>
    private static TextBox? FindInnerTextBox(DependencyObject root)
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
                if (child is TextBox textBox)
                {
                    return textBox;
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
    /// 清空建议集合，但集合本来就空就不发通知.
    /// <see cref="SuppressSuggestions"/> 会被 Reactor 每帧调一次，空集合上的 Clear() 依然会发 Reset，
    /// 绑在同一个单例集合上的列表（搜索首页那个 Suggestions 列表）就会被无谓地重刷.
    /// </summary>
    private void ClearSuggestionsQuietly()
    {
        if (ViewModel?.Suggestion is { Count: > 0 } suggestions)
        {
            suggestions.Clear();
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
            ViewModel.ReloadSuggestionsCommand.Execute(default);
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
        Box.IsSuggestionListOpen = false;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            Box.IsSuggestionListOpen = false;
            ClearSuggestionsQuietly();
        });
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
