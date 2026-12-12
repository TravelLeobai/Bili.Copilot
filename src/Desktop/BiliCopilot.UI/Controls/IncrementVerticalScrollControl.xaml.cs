using Microsoft.UI.Dispatching;
using Richasy.WinUIKernel.Share.Base;
using System.Windows.Input;

namespace BiliCopilot.UI.Controls;

public sealed partial class IncrementVerticalScrollControl : LayoutUserControlBase
{
    private bool _loadCheckQueued;

    // 合并回调复用同一个委托实例：滚动/尺寸事件高频触发 CheckItemsCount，
    // 原来每次排队都 new 一个捕获 this 的闭包，回收复用列表里这是稳定的小分配源.
    private readonly DispatcherQueueHandler _executePendingItemsCheck;

    /// <summary>
    /// 临时暂停自动加载，避免调整分栏时发起新请求.
    /// </summary>
    public bool IsLoadMorePaused { get; set; }

    public static readonly DependencyProperty ElementProperty =
        DependencyProperty.Register(nameof(Element), typeof(object), typeof(IncrementVerticalScrollControl), new PropertyMetadata(default));

    public static readonly DependencyProperty LoadMoreCommandProperty =
        DependencyProperty.Register(nameof(LoadMoreCommand), typeof(ICommand), typeof(IncrementVerticalScrollControl), new PropertyMetadata(default));

    public IncrementVerticalScrollControl()
    {
        InitializeComponent();
        _executePendingItemsCheck = ExecutePendingItemsCheck;

        // 页面被隐藏（Overlay 页是把子元素 Visibility 切掉，不是卸载）时 IsLoaded 仍为 true，
        // 原来只靠 IsLoaded 判断，隐藏页会在每次 SizeChanged 时继续分页。这里跟踪可见性，
        // 隐藏期间不发分页；重新可见时补一次检查，避免「回到页面但列表没补齐」。
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => OnVisibilityChanged());
    }

    /// <summary>
    /// 滚动位置已变化，供时间线等关联视图同步位置.
    /// </summary>
    public event EventHandler? ScrollPositionChanged;

    public object Element
    {
        get => (object)GetValue(ElementProperty);
        set => SetValue(ElementProperty, value);
    }

    /// <summary>
    /// 内部的 <see cref="ScrollView"/>：给视口哨兵（预取）订阅滚动与尺寸变化用。
    /// 只暴露读与事件，改滚动位置请走 <see cref="ResetScrollPosition"/> / <see cref="GetScrollPosition"/>.
    /// </summary>
    public ScrollView ScrollHost => View;

    public ICommand LoadMoreCommand
    {
        get => (ICommand)GetValue(LoadMoreCommandProperty);
        set => SetValue(LoadMoreCommandProperty, value);
    }

    public async Task DelayCheckItemsAsync()
    {
        await Task.Delay(500);
        CheckItemsCount();
    }

    public void ResetScrollPosition()
    {
        if (View is null)
        {
            return;
        }

        View.ScrollTo(0, 0);
    }

    public double GetScrollPosition()
    {
        if (View is null)
        {
            return 0;
        }

        return View.VerticalOffset;
    }

    protected override void OnControlLoaded()
    {
        View.ViewChanged += OnViewChanged;
        View.SizeChanged += OnViewSizeChanged;
    }

    protected override void OnControlUnloaded()
    {
        View.ViewChanged -= OnViewChanged;
        View.SizeChanged -= OnViewSizeChanged;

        // 卸载时把合并标志清零：若有一拍检查正排在 dispatcher 里没跑，重新加载后
        // 不该被一个永远不会复位的旧标志挡住（与上游 7c71c1e 的卸载复位一致）.
        _loadCheckQueued = false;
    }

    private void OnViewChanged(ScrollView sender, object e)
    {
        CheckItemsCount();
        ScrollPositionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 100)
        {
            CheckItemsCount();
        }
    }

    private void CheckItemsCount()
    {
        if (IsLoadMorePaused || _loadCheckQueued || !CanPaginate)
        {
            return;
        }

        _loadCheckQueued = true;

        // TryEnqueue 在 dispatcher 已关闭时返回 false。不复位标志的话 _loadCheckQueued
        // 会永远停在 true，这个实例之后再也排不进检查 —— 分页彻底卡死.
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, _executePendingItemsCheck))
        {
            _loadCheckQueued = false;
        }
    }

    private void ExecutePendingItemsCheck()
    {
        _loadCheckQueued = false;

        // 排队期间页面可能被隐藏/卸载，执行前再判一次。
        if (CanPaginate && View.ExtentHeight - View.ViewportHeight - View.VerticalOffset <= 800)
        {
            LoadMoreCommand?.Execute(default);
        }
    }

    /// <summary>
    /// 是否处于「可以分页」的状态：已上树、可见、有真实高度、未被暂停。
    /// 隐藏页（Visibility=Collapsed 但未卸载）不算。
    /// </summary>
    private bool CanPaginate
        => !IsLoadMorePaused && IsLoaded && Visibility == Visibility.Visible && View is { ActualHeight: > 0 };

    private void OnVisibilityChanged()
    {
        // 从隐藏回到可见：列表可能还没填满视口，补一次检查（走同一套合并逻辑）。
        if (Visibility == Visibility.Visible)
        {
            CheckItemsCount();
        }
    }
}
