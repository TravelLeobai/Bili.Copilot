// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Specialized;
using BiliCopilot.UI.Controls.Components;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 动态卡片瀑布流.
/// Reactor 负责列数与分布，每列用一个 XAML StackPanel 承载原有卡片，保持卡片布局不变.
/// </summary>
public sealed class MomentWaterfall : ReactiveComponentBase
{
    private const double TwoColumnWidth = 900d;
    private const double ThreeColumnWidth = 1250d;
    private const double LoadMoreThreshold = 600d;
    private const double CardGap = 12d;

    private readonly MomentUperSectionViewModel _viewModel;
    private readonly List<StackPanel> _columnPanels = [];
    private readonly Dictionary<string, double> _itemHeights = new(StringComparer.OrdinalIgnoreCase);
    private Microsoft.UI.Xaml.Controls.Grid? _columnsGrid;
    private ScrollView? _scrollView;
    private DevWinUI.BackToTop? _backToTop;

    /// <summary>
    /// 集合变更的版本号。用来在 Items.CollectionChanged 里触发重绘（必须是字段自增，
    /// 用闭包捕获的值会永远 set 同一个数，被 Reactor 的等值短路吃掉）.
    /// </summary>
    private int _version;

    /// <summary>
    /// 底部哨兵的「滚到底再补一批」触发器（瀑布流没有虚拟化，一次只建一屏的卡片）.
    /// </summary>
    private readonly MomentSentinelPager _pager;

    /// <summary>
    /// Initializes a new instance of the <see cref="MomentWaterfall"/> class.
    /// </summary>
    public MomentWaterfall(MomentUperSectionViewModel viewModel)
    {
        _viewModel = viewModel;
        _pager = new MomentSentinelPager("综合", viewModel.LoadNextBatch);
    }

    /// <inheritdoc/>
    public override Element Render()
    {
        var viewModel = _viewModel;
        UsePropertySubscription(viewModel, nameof(MomentUperSectionViewModel.IsLoading));
        var (columnCount, setColumnCount) = UseState(1);

        // 集合变更必须自己订一次：PropertyChanged 订阅只覆盖视图模型的标量属性（IsLoading），
        // 而哨兵 LoadNextBatch() 往 Items 里 Add 的时候，视图模型上一个标量属性都没变 ——
        // 没人触发重绘，卡片就停在上一次铺出来的结果（表现是「滚到底不动」，
        // 或者憋几批之后靠 IsLoading 翻转顺带刷一次、突然跳出一大片）.
        var (version, setVersion) = UseState(0);
        _ = version;

        UseEffect(
            () =>
            {
                void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
                {
                    // 数据变了就排队做两件事：内容够不够撑满一屏（不够继续补）、用户是否正停在底部
                    // （是就顺手放一批，别让他再滚一下）。
                    // 这两件事原来挂在下面那条按 contentSignature 触发的 effect 上，但那一条只在
                    // 「已经发生重绘」时才会跑，补不上「没人触发重绘」这个洞.
                    _pager.QueueRevealIfAtBottom();
                    _pager.QueueFillCheck();

                    // 字段自增：闭包捕获一个常量再 set 同一个值会被等值短路吃掉（LiveInteractionList 踩过）.
                    setVersion(++_version);
                }

                viewModel.Items.CollectionChanged += OnCollectionChanged;
                return () => viewModel.Items.CollectionChanged -= OnCollectionChanged;
            },
            Array.Empty<object>());

        var items = viewModel.Items;

        // UseMemo：分列是 items 的纯函数 —— 只有列数或集合版本（items 变化会 +1）变了才重算；
        // IsLoading 之类无关状态触发的重渲染直接复用上次的分桶结果.
        // 注意：所有 hook 都必须在下面的空列表提前 return 之前调用；否则 items 从 0 条变成
        // 有数据时 hook 数量会变化，Reactor 会抛异常或把上一次的 hook 槽位错位复用。
        var buckets = UseMemo(() => PartitionColumns(items, columnCount), columnCount, version, items);

        // 所有列面板由一个 XAML Grid 宿主持有，提交后按当前桶同步。这样不再依赖多个
        // 带 key 的 XamlHostElement 各自 apply 回调，AI 过滤删卡后任何一列都不会停空.
        UseEffect(
            () => SyncColumns(_columnsGrid, buckets, columnCount),
            columnCount, version, items);

        if (items.Count == 0)
        {
            if (viewModel.IsLoading)
            {
                return LoadingView.Create();
            }

            return Grid(
                columns: new[] { GridSize.Star() },
                rows: new[] { GridSize.Star() },
                BiliCopilot.UI.Controls.EmptyStateThemeHelper.BuildReactorCard("暂无动态", "moment-empty")
                    .Grid(row: 0, column: 0));
        }

        var columnsElement = new XamlHostElement(
                () => new Microsoft.UI.Xaml.Controls.Grid
                {
                    VerticalAlignment = VerticalAlignment.Top,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                },
                element =>
                {
                    var grid = (Microsoft.UI.Xaml.Controls.Grid)element;
                    if (!ReferenceEquals(_columnsGrid, grid))
                    {
                        ResetColumnPanels();
                        _columnsGrid = grid;
                    }

                    SyncColumns(_columnsGrid, buckets, columnCount);
                })
            .WithKey("moment-waterfall-columns")
            .HAlign(HorizontalAlignment.Stretch)
            .VAlign(VerticalAlignment.Top)
            .OnSizeChanged((_, e) =>
            {
                var count = GetColumnCount(e.NewSize.Width);
                if (count != columnCount)
                {
                    setColumnCount(count);
                }
            })
            .OnUnmountAdd(element =>
            {
                if (ReferenceEquals(_columnsGrid, element))
                {
                    ResetColumnPanels();
                    _columnsGrid = null;
                }
            });

        var footer = viewModel.IsLoading
            ? LoadingView.Create()
            : TextBlock(string.Empty);

        // 底部哨兵：1px 透明元素，挂载时由触发器找到外层 ScrollView；
        // 之后只有「滚到底 + 又往下滚了一段」才补 12 张，不滚就不动.
        var sentinel = new XamlHostElement(
            () => new Border { Height = 1, Opacity = 0, IsHitTestVisible = false },
            element => _pager.Attach(element))
            .WithKey("moment-waterfall-sentinel")
            .OnUnmountAdd(_ => _pager.Detach());

        // 数据变化的触发已经交给上面的 Items.CollectionChanged 订阅：
        // 每次增删都会重绘，重绘时按当前 Items 重新分列铺卡，所以这里不再需要内容指纹 effect
        // （它只能在「已经重绘」时补做一次排队，救不了「根本没重绘」）.

        var scrollElement = ScrollView(
            VStack(
                8,
                columnsElement,
                footer,
                sentinel)
            .Margin(CardGap, CardGap, CardGap, CardGap))
            .VerticalScrollMode(ScrollingScrollMode.Enabled)
            .OnMountAdd(element =>
            {
                if (element is ScrollView scroll)
                {
                    _scrollView = scroll;
                    // 垂直列表位于顶栏与 UP 主头像栏下方：保持视口裁剪，避免滚上去的卡片遮挡顶栏与标题栏.
                    scroll.CanContentRenderOutsideBounds = false;
                    if (_backToTop is not null)
                    {
                        _backToTop.Target = scroll;
                    }
                    scroll.ViewChanged += OnScrollViewChanged;
                }
            })
            .OnUnmountAdd(element =>
            {
                if (element is ScrollView scroll)
                {
                    scroll.ViewChanged -= OnScrollViewChanged;
                    if (ReferenceEquals(_scrollView, scroll))
                    {
                        _scrollView = null;
                        if (_backToTop is not null)
                        {
                            _backToTop.Target = null;
                        }
                    }
                }
            });

        var backToTopElement = new XamlHostElement(
            () =>
            {
                _backToTop ??= new DevWinUI.BackToTop
                {
                    ShowTicks = false,
                    ShowPercentage = false,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 24, 24),
                    Target = _scrollView,
                };
                return _backToTop;
            },
            element =>
            {
                if (element is DevWinUI.BackToTop btt)
                {
                    btt.ShowTicks = false;
                    btt.ShowPercentage = false;
                    if (_scrollView is not null && !ReferenceEquals(btt.Target, _scrollView))
                    {
                        btt.Target = _scrollView;
                    }
                }
            })
            .WithKey("moment-waterfall-back-to-top");

        return Grid(
            columns: [GridSize.Star()],
            rows: [GridSize.Star()],
            scrollElement.Grid(row: 0, column: 0),
            backToTopElement.Grid(row: 0, column: 0));
    }

    private static int GetColumnCount(double width)
    {
        if (width >= ThreeColumnWidth)
        {
            return 3;
        }

        return width >= TwoColumnWidth ? 2 : 1;
    }

    private void OnScrollViewChanged(ScrollView sender, object args)
    {
        if (sender.ScrollableHeight - sender.VerticalOffset < LoadMoreThreshold)
        {
            // 还有没铺出来的卡片时先别去拉新数据：列表只有一屏高，「到底了」的判定会一直成立，
            // 就会一页接一页把整条动态拉干净；等滚到底把这一批补完再去拿下一页.
            if (_viewModel.HasHiddenItems)
            {
                return;
            }

            _viewModel.LoadItemsCommand.Execute(default);
        }
    }

    private void ResetColumnPanels()
    {
        foreach (var panel in _columnPanels)
        {
            ClearColumn(panel);
            if (panel.Parent is Microsoft.UI.Xaml.Controls.Panel parent)
            {
                parent.Children.Remove(panel);
            }
        }

        _columnPanels.Clear();
    }

    private void SyncColumns(
        Microsoft.UI.Xaml.Controls.Grid? root,
        List<MomentItemViewModel>[] buckets,
        int columnCount)
    {
        if (root is null)
        {
            return;
        }

        // 若 _columnPanels 中残留的面板不属于当前 root（例如从空态恢复、或宿注重建），
        // 先清空并重建，避免出现 _columnPanels.Count >= columnCount 但新 Grid 没有任何子面板的整屏空白.
        if (_columnPanels.Count > 0 && !ReferenceEquals(_columnPanels[0].Parent, root))
        {
            ResetColumnPanels();
        }

        while (root.ColumnDefinitions.Count < columnCount)
        {
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        while (root.ColumnDefinitions.Count > columnCount)
        {
            root.ColumnDefinitions.RemoveAt(root.ColumnDefinitions.Count - 1);
        }

        if (root.RowDefinitions.Count == 0)
        {
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        while (_columnPanels.Count < columnCount)
        {
            var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
            _columnPanels.Add(panel);
            root.Children.Add(panel);
            Microsoft.UI.Xaml.Controls.Grid.SetColumn(panel, _columnPanels.Count - 1);
        }

        while (_columnPanels.Count > columnCount)
        {
            var last = _columnPanels[_columnPanels.Count - 1];
            _columnPanels.RemoveAt(_columnPanels.Count - 1);
            ClearColumn(last);
            root.Children.Remove(last);
        }

        for (var i = 0; i < columnCount && i < buckets.Length; i++)
        {
            var panel = _columnPanels[i];
            panel.Margin = new Thickness(0, 0, i < columnCount - 1 ? CardGap : 0, 0);
            SyncColumn(panel, buckets[i]);
        }
    }

    private static void ClearColumn(StackPanel panel)
    {
        for (var i = panel.Children.Count - 1; i >= 0; i--)
        {
            if (panel.Children[i] is MomentCardControl card)
            {
                card.ViewModel = null;
            }

            panel.Children.RemoveAt(i);
        }
    }

    private void SyncColumn(StackPanel panel, IReadOnlyList<MomentItemViewModel> items)
    {
        // 回收多余卡片时先解绑：让卡片里的图片控件把旧请求取消、旧源清掉，
        // 否则这些卡片被复用给新数据时，会先闪一下上一个内容的图.
        while (panel.Children.Count > items.Count)
        {
            var last = panel.Children.Count - 1;
            if (panel.Children[last] is MomentCardControl stale)
            {
                RecordHeight(stale);
                stale.ViewModel = null;
            }

            panel.Children.RemoveAt(last);
        }

        for (var i = 0; i < items.Count; i++)
        {
            MomentCardControl card;
            if (i < panel.Children.Count && panel.Children[i] is MomentCardControl existing)
            {
                card = existing;
            }
            else
            {
                card = new MomentCardControl
                {
                    Margin = new Thickness(0, 6, 0, 6),
                    VerticalAlignment = VerticalAlignment.Top,
                    Style = ResolveCardStyle(),
                };
                card.SizeChanged += OnCardSizeChanged;

                if (i < panel.Children.Count)
                {
                    panel.Children[i] = card;
                }
                else
                {
                    panel.Children.Add(card);
                }
            }

            // 身份比对：索引相同不等于同一条数据（插入/重排后索引会整体错位）。
            // 换数据时先记录旧卡片高度并解绑再绑，避免旧图在新卡片上残留一瞬、或把旧高度记给新 ID；
            // 内容没变就不动，免得每次重排都重新请求一遍图片.
            if (!ReferenceEquals(card.Tag, items[i]))
            {
                if (card.Tag is not null && !ReferenceEquals(card.ViewModel, items[i]) && !items[i].IsRefreshing)
                {
                    RecordHeight(card);
                    card.ViewModel = null;
                }

                card.Tag = items[i];
                card.ViewModel = items[i];
            }
        }

        // 集合删卡后 StackPanel 高度会变，主动失效测量，避免父 Grid 仍按旧列高留出空列.
        panel.InvalidateMeasure();
    }

    private void OnCardSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is MomentCardControl card && e.NewSize.Height > 0)
        {
            var id = card.ViewModel?.Data?.Id;
            if (!string.IsNullOrEmpty(id))
            {
                _itemHeights[id] = e.NewSize.Height;
            }
        }
    }

    private void RecordHeight(MomentCardControl card)
    {
        var id = card.ViewModel?.Data?.Id ?? (card.Tag as MomentItemViewModel)?.Data?.Id;
        if (!string.IsNullOrEmpty(id) && card.ActualHeight > 0)
        {
            _itemHeights[id] = card.ActualHeight;
        }
    }

    private static Style? ResolveCardStyle()
    {
        if (Application.Current.Resources.TryGetValue("FullMomentCardStyle", out var value)
            && value is Style style)
        {
            return style;
        }

        return null;
    }

    /// <summary>
    /// 把 items 分到各列：首轮每列先放一条，之后每次放入当前估算高度最低的列。
    /// 不再用 i % columnCount，删掉/屏蔽中间某条动态后不会因为固定取模把某列整列抽空，
    /// 同时按卡片真实高度（未知时按内容估算）做瀑布流均衡.
    /// </summary>
    /// <param name="items">动态条目.</param>
    /// <param name="columnCount">列数.</param>
    /// <returns>每列一个列表.</returns>
    private List<MomentItemViewModel>[] PartitionColumns(
        IReadOnlyList<MomentItemViewModel> items,
        int columnCount)
    {
        var buckets = new List<MomentItemViewModel>[columnCount];
        var heights = new double[columnCount];
        for (var i = 0; i < columnCount; i++)
        {
            buckets[i] = new List<MomentItemViewModel>();
        }

        for (var i = 0; i < items.Count; i++)
        {
            int target;
            if (i < columnCount)
            {
                // 先给每列一条，保证 items.Count >= columnCount 时没有空列.
                target = i;
            }
            else
            {
                target = 0;
                for (var c = 1; c < columnCount; c++)
                {
                    if (heights[c] < heights[target])
                    {
                        target = c;
                    }
                }
            }

            buckets[target].Add(items[i]);
            heights[target] += EstimateHeight(items[i]);
        }

        return buckets;
    }

    private double EstimateHeight(MomentItemViewModel item)
    {
        var id = item.Data?.Id;
        if (!string.IsNullOrEmpty(id) && _itemHeights.TryGetValue(id, out var measured) && measured > 0)
        {
            return measured;
        }

        // 尚未实测过的新卡片：按正文长度和视频/图片内容给一个保守估值，用于首次分列.
        var textLength = item.Description?.Text?.Length ?? 0;
        var estimate = 150d + Math.Min(220d, textLength * 0.45d);
        if (!string.IsNullOrWhiteSpace(item.VideoTitle))
        {
            estimate += 44d;
        }

        return estimate;
    }
}

