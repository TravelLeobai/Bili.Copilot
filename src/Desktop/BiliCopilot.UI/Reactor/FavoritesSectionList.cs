// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Specialized;
using System.ComponentModel;
using BiliCopilot.UI.Controls.Components;
using BiliCopilot.UI.Controls.Favorites;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using BiliCopilot.UI.ViewModels.View;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using static Microsoft.UI.Reactor.Factories;
using System.Collections.Frozen;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 收藏页侧栏分区列表的属性.
/// </summary>
/// <param name="ViewModel">收藏页视图模型.</param>
public sealed record FavoritesSectionListProps(FavoritesPageViewModel ViewModel);

/// <summary>
/// 收藏页左侧分区列表（Reactor 管结构与选中态）.
/// <para>
/// 原来是 <c>ItemsView</c> + 4 个 DataTemplate + 模板选择器：选中由 ItemsView 自己维护，
/// <c>x:Bind</c> 又是 OneTime，控件卸载再挂回来列表就空了。这里把「有哪些行、哪一行选中」
/// 交给 Reactor 算，行内容仍然用原来的三个 XAML 侧栏项。
/// </para>
/// <para>
/// 列表只有几十条，不需要虚拟化：VStack 直接铺，行控件按
/// <see cref="IFavoriteSectionDetailViewModel.SectionKey"/> 缓存复用，
/// 分类刷新（Sections.Clear + 重建）时既不整列表重建控件，也不丢选中。
/// </para>
/// <para>
/// 【生命周期契约】根元素类型永远不变：外层恒为两行 <c>Grid</c>（列表 + 加载条），
/// 加载只切加载条的可见性。之前是「加载中返回 Grid、否则返回 ScrollView」，根元素类型一变
/// Reactor 就会把整棵子树 unmount/remount，行里的 Border 与 XAML 卡片一起被回收；
/// 而元素池只在 <c>Count &lt; 32</c> 时才会把 Child 置空，池满/合成器脏/强制脱离抛 COMException
/// 三条路径都会静默跳过清理，孤儿 Parent 留着，下次 <c>Border.Child = row</c> 抛
/// <c>E_INVALIDARG</c>（0x80070057）。分区数一多就必然踩到，所以根元素不许换类型。
/// </para>
/// <para>
/// 【VM 契约】<see cref="FavoritesSectionListProps.ViewModel"/> 在整个组件生命周期内不更换
/// （由 FavoritesShell 构造一次传进来）；下面的订阅依赖都按「VM 实例」登记，
/// 若将来要支持换 VM，需要把依赖改成 <c>Props.ViewModel</c> 并重新订阅。
/// </para>
/// </summary>
public sealed class FavoritesSectionList : Component<FavoritesSectionListProps>
{
    /// <summary>行与行之间的竖向间距.</summary>
    private const double RowSpacing = 8d;

    /// <summary>行左右外缩进（与旧侧栏 ItemsView 的 Padding 对齐）.</summary>
    private const double RowInset = 8d;

    /// <summary>行内左右内边距（与旧模板 ContentControl Padding="12,0" 对齐）.</summary>
    private const double RowPadding = 12d;

    /// <summary>行最小高度（与旧模板 ItemContainer MinHeight="40" 对齐）.</summary>
    private const double RowMinHeight = 40d;

    /// <summary>选中描边厚度.</summary>
    private const double SelectionBorderThickness = 2d;

    /// <summary>行底部分隔线厚度.</summary>
    private const double DividerThickness = 1d;

    /// <summary>圆角兜底值（取不到 ControlCornerRadius 时用）.</summary>
    private const double DefaultCornerRadius = 4d;

    /// <summary>
    /// 侧栏真正渲染到的视图模型属性白名单.
    /// <para>
    /// 原来用 <c>UseObservableTree</c> 整树订阅：Sections 里每加一条、每个分区 VM 的
    /// IsLoading/IsEmpty 抖动都会把侧栏整棵重跑一遍（几十行 Border + XAML 宿主）。
    /// 现在只认这两个：选中态与加载条。集合的增删另有 CollectionChanged 订阅。
    /// </para>
    /// </summary>
    private static readonly FrozenSet<string> SectionListPropertyNames = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(FavoritesPageViewModel.CurrentSection),
        nameof(FavoritesPageViewModel.IsLoading),
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// 行控件缓存：SectionKey → 该分区的 XAML 侧栏项。
    /// 分类刷新会重建视图模型实例，但业务 Id 不变，所以这些控件能继续被复用.
    /// </summary>
    private readonly Dictionary<string, FrameworkElement> _rows = new(StringComparer.Ordinal);

    /// <summary>
    /// 底部「正在加载」条，与原来 XAML 里的 SideBottomLoadingWidget 是同一个控件.
    /// 它常驻在树的固定位置，只切可见性（见类注释里的根元素契约）.
    /// </summary>
    private readonly SideBottomLoadingWidget _loadingWidget = new()
    {
        VerticalAlignment = VerticalAlignment.Bottom,
        Text = ResourceToolkit.GetLocalizedString(StringNames.LoadingAndWait),
    };

    private int _version;

    /// <inheritdoc/>
    public override Element Render()
    {
        // 只取实例、不整树订阅：重渲染一律由下面两条白名单订阅触发（同 SearchShell 的做法）.
        var viewModel = Props.ViewModel;
        var (version, setVersion) = UseState(0);
        _ = version;

        UseEffect(
            () =>
            {
                void OnProperty(object? sender, PropertyChangedEventArgs e)
                {
                    if (string.IsNullOrEmpty(e.PropertyName) || SectionListPropertyNames.Contains(e.PropertyName))
                    {
                        setVersion(++_version);
                    }
                }

                viewModel.PropertyChanged += OnProperty;
                return () => viewModel.PropertyChanged -= OnProperty;
            },

            // 依赖是 VM 实例本身：VM 不换就不重订（见类注释的 VM 契约）.
            viewModel);

        // 集合增删走 CollectionChanged（PropertyChanged 覆盖不到 ObservableCollection）.
        // 依赖同样是 VM 实例：Sections 是 get-only 集合，生命周期跟 VM 一致.
        UseEffect(
            () =>
            {
                void OnSectionsChanged(object? sender, NotifyCollectionChangedEventArgs e) => setVersion(++_version);
                viewModel.Sections.CollectionChanged += OnSectionsChanged;
                return () => viewModel.Sections.CollectionChanged -= OnSectionsChanged;
            },
            viewModel);

        var current = viewModel.CurrentSection;
        var rows = new List<Element>(viewModel.Sections.Count);
        var alive = new HashSet<string>(StringComparer.Ordinal);

        foreach (var section in viewModel.Sections)
        {
            var key = section.SectionKey;
            if (!alive.Add(key))
            {
                // 业务 key 撞车（接口把同一个收藏夹返回了两次）：只画第一份，
                // 否则 Reactor 的 keyed diff 会把两行认成同一个元素、把状态复用到错误的行上.
                continue;
            }

            var isSelected = ReferenceEquals(current, section);

            // 悬停状态原来放在本组件里：鼠标每划过一个分区就 setHoveredKey → 整个侧栏
            // （几十个 Border + XAML 宿主）重渲染一次。这里把行拆成独立组件，悬停状态
            // 留在行内（UseState<bool>）—— 鼠标移动只重渲染当前这一行；
            // 选中态仍由 props 的 IsSelected 驱动，只有选中/取消的这两行会跟着重渲染.
            rows.Add(
                Component<FavoriteSectionRow, FavoriteSectionRowProps>(
                    new FavoriteSectionRowProps(viewModel, section, isSelected))
                    .WithKey(key));
        }

        PruneRows(alive);

        var list = ScrollView(
            VStack(RowSpacing, rows.ToArray())
                .Padding(2, 8, 8, 8))
            .VerticalScrollMode(ScrollingScrollMode.Enabled);

        // 根元素恒为这个 Grid：加载中只改第二行的可见性，不换根类型、不 unmount 列表.
        return Grid(
            [GridSize.Star()],
            [GridSize.Star(), GridSize.Auto],
            list.Grid(row: 0, column: 0),
            // 可见性只由 IsVisible 一处决定：宿主 updater 再写一次 Visible 会与 IsVisible(IsLoading)
            // 打架（结果虽对，但白写一次、也容易误导读代码的人），所以这里保持空 updater（t85 low1）.
            ViewLaterShell.Host(_loadingWidget, _ => { })
                .Grid(row: 1, column: 0)
                .IsVisible(viewModel.IsLoading));
    }

    /// <summary>
    /// 按分区类型取（或建）对应的 XAML 侧栏项.
    /// 这三个控件的模板同时在主区 Header 里用，这里只挂数据、不改它们的 XAML.
    /// </summary>
    private FrameworkElement GetOrCreateRow(IFavoriteSectionDetailViewModel section)
    {
        var key = section.SectionKey;
        if (_rows.TryGetValue(key, out var existing) && IsCompatible(existing, section))
        {
            return existing;
        }

        // 类型变了（同 key 换了分区类型，理论上不该发生）：把旧控件从父级摘掉再换新的，
        // 免得它被 Reactor 回收后仍挂着 Parent，下次谁再把它塞进 Border 就抛 E_INVALIDARG.
        if (existing is not null)
        {
            DetachFromParent(existing);
        }

        var control = CreateRow(section) ?? new Grid();
        _rows[key] = control;
        return control;
    }

    /// <summary>
    /// 显式把控件从当前父级摘下来.
    /// <para>
    /// Reactor 的元素池只在池未满（&lt; 32）时才把 <c>Border.Child</c> 置空，池满 / 合成器脏 /
    /// 强制脱离抛 COMException 三条路径都会静默跳过；残留的 Parent 会让下一次
    /// <c>Border.Child = control</c> 抛 0x80070057。这里在接进新父级之前自己摘一次.
    /// </para>
    /// </summary>
    private static void DetachFromParent(FrameworkElement control)
    {
        switch (control.Parent)
        {
            case Border { } border when ReferenceEquals(border.Child, control):
                border.Child = null;
                break;
            case Panel panel:
                panel.Children.Remove(control);
                break;
            default:
                break;
        }
    }

    private static FrameworkElement? CreateRow(IFavoriteSectionDetailViewModel section)
        => section switch
        {
            VideoFavoriteSectionDetailViewModel => new VideoFavoriteSideItem(),
            PgcFavoriteSectionDetailViewModel => new PgcFavoriteSideItem(),
            UgcSeasonFavoriteSectionDetailViewModel => new UgcFavoriteSideItem(),
            SubscribedSeasonSectionDetailViewModel => CreateSubscriptionRow(),
            _ => null,
        };

    /// <summary>
    /// 「订阅合集」原来没有独立控件（模板里是图标 + 文本），这里照原样拼一个.
    /// </summary>
    private static FrameworkElement CreateSubscriptionRow()
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };

        panel.Children.Add(new FluentIcons.WinUI.SymbolIcon
        {
            Symbol = FluentIcons.Common.Symbol.Collections,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
        });

        panel.Children.Add(new TextBlock
        {
            Text = "订阅合集",
            VerticalAlignment = VerticalAlignment.Center,
        });

        return panel;
    }

    private static bool IsCompatible(FrameworkElement control, IFavoriteSectionDetailViewModel section)
        => section switch
        {
            VideoFavoriteSectionDetailViewModel => control is VideoFavoriteSideItem,
            PgcFavoriteSectionDetailViewModel => control is PgcFavoriteSideItem,
            UgcSeasonFavoriteSectionDetailViewModel => control is UgcFavoriteSideItem,
            SubscribedSeasonSectionDetailViewModel => control is Panel,
            _ => false,
        };

    private static void ApplyRow(FrameworkElement control, IFavoriteSectionDetailViewModel section)
    {
        switch (control)
        {
            case VideoFavoriteSideItem video when section is VideoFavoriteSectionDetailViewModel videoSection:
                video.ViewModel = videoSection;
                break;
            case PgcFavoriteSideItem pgc when section is PgcFavoriteSectionDetailViewModel pgcSection:
                pgc.ViewModel = pgcSection;
                break;
            case UgcFavoriteSideItem ugc when section is UgcSeasonFavoriteSectionDetailViewModel ugcSection:
                ugc.ViewModel = ugcSection;
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// 丢掉已经不在 Sections 里的行控件，避免反复刷新后缓存无限增长。
    /// 分区只有几十个，直接遍历全部 key 比「按数量早退」更简单也不会漏.
    /// </summary>
    private void PruneRows(HashSet<string> alive)
    {
        foreach (var key in _rows.Keys.ToList())
        {
            if (!alive.Contains(key))
            {
                // 【已知取舍 · t85 low2】这里在 Reactor 卸载该行之前先手动摘父级：目的是封掉
                // 「行 Border 回收进池 → 池跳过 Child 清理 → Border 复用到别的 key → Border.Child=新控件
                // 抛 0x80070057」那条硬崩路径（0x80070057 一旦命中就是整页不可用）。
                // 代价是该行的 XAML 宿主在 Reactor 侧会留下一个陈旧 ReactorState（GetCurrentChild 已为 null，
                // 旧子控件走不到正常 unmount）——它不崩、可被 GC 回收，属可接受的视觉/内存噪声。
                // 两者相权取「不崩」：宁留陈旧状态，也不放开那道崩溃保险.
                DetachFromParent(_rows[key]);
                _rows.Remove(key);
            }
        }
    }

    /// <summary>
    /// 行背景：正常态透明（细线撑网格）、悬停淡底、选中用强调底色，
    /// 与 AppItemContainerStyle 里的 PointerOver / Selected 一一对应；正常态不再铺卡片底色.
    /// </summary>
    private static Brush ResolveRowBrush(bool isSelected, bool isHovered)
    {
        if (isSelected)
        {
            return ViewLaterShell.ResolveBrush("ItemContainerSelectedBackground");
        }

        return isHovered
            ? ViewLaterShell.ResolveBrush("ItemContainerPointerOverBackground")
            : TransparentBrush();
    }

    private static Brush ResolveSelectionBorder(bool isSelected)
        => isSelected
            ? ViewLaterShell.ResolveBrush("ItemContainerSelectionVisualBackground")
            : TransparentBrush();

    private static SolidColorBrush TransparentBrush()
        => new(Microsoft.UI.Colors.Transparent);

    /// <summary>
    /// 圆角取主题里的 ControlCornerRadius，取不到退回 4（与 AppItemContainerStyle 一致）.
    /// </summary>
    private static CornerRadius ResolveCornerRadius()
        => Application.Current.Resources.TryGetValue("ControlCornerRadius", out var value) && value is CornerRadius radius
            ? radius
            : new CornerRadius(DefaultCornerRadius);

    /// <summary>
    /// 单个分区行的 props：选中态从外面传进来，悬停态是行内局部状态.
    /// </summary>
    private sealed record FavoriteSectionRowProps(
        FavoritesPageViewModel ViewModel,
        IFavoriteSectionDetailViewModel Section,
        bool IsSelected);

    /// <summary>
    /// 收藏页侧栏的单行组件.
    /// <para>
    /// 拆成独立组件是为了把「鼠标悬停」这种高频局部状态关在行内：原来悬停键在列表组件里，
    /// 鼠标每换一行就整列表重渲染；现在只有当前行自己的 <c>Render</c>
    /// 会因悬停重跑。行外观、边距、无障碍与点击语义与拆出前逐项一致.
    /// </para>
    /// </summary>
    private sealed class FavoriteSectionRow : Component<FavoriteSectionRowProps>
    {
        /// <inheritdoc/>
        public override Element Render()
        {
            var props = Props;
            var viewModel = props.ViewModel;
            var section = props.Section;
            var isSelected = props.IsSelected;
            var (isHovered, setIsHovered) = UseState(false);

            // 选中动作回调稳定化（UseCallback）：悬停/选中重渲染时复用同一个委托，
            // 点击与回车/空格两条路径共用，不再每次 Render 新建闭包.
            var select = UseCallback(
                () => viewModel.SelectSectionCommand.Execute(section),
                viewModel,
                section);

            // 行底 1px 细线：ui-design.md 的「细线撑网格」——列表行用分隔线，不是每行一张卡.
            // 细线在 Border 内底对齐，跟着行一起被点击/悬停覆盖.
            // 列：[Star]；行：[Star, Px(1)]——首行必须是 Star，才能吸收 MinHeight(40) 多出来的高度、
            // 把 1px 分隔线压到行底；用 Auto 的话细线会紧贴文字下方、行底留一大块空白（t85 R1）.
            var rowContent = Grid(
                [GridSize.Star()],
                [GridSize.Star(), GridSize.Px(DividerThickness)],
                // 行内容在 Star 行里垂直居中，与旧模板 ContentControl VerticalAlignment="Center" 对齐；
                // UserControl 默认 Stretch 会把文字顶到行上沿.
                HStack(
                        10,
                        new XamlHostElement(
                            () => new FluentIcons.WinUI.SymbolIcon { Symbol = SectionIcon(section) },
                            _ => { }),
                        TextBlock(section.SectionTitle).FontSize(14))
                    .Grid(row: 0, column: 0)
                    .VAlign(VerticalAlignment.Center),
                Rectangle()
                    .Fill(ViewLaterShell.ResolveBrush("DividerStrokeColorDefaultBrush"))
                    .Grid(row: 1, column: 0));

            return Border(rowContent)
                .Padding(RowPadding, 0, RowPadding, 0)
                .Margin(RowInset, 0, RowInset, 0)
                .MinHeight(RowMinHeight)
                .CornerRadius(ResolveCornerRadius())
                .Background(ResolveRowBrush(isSelected, isHovered))

                // 选中描边常驻 2px，未选中时透明：选中/取消前后行内容不会左右跳 2px，
                // 和 ItemContainer 模板（BorderThickness 2 + Opacity 切换）同一个做法.
                .WithBorder(ResolveSelectionBorder(isSelected), SelectionBorderThickness)

                // 行是「可点的容器」，得自己进 Tab 序列并处理回车/空格，
                // 否则只剩鼠标能选（Reactor 的 REACTOR_A11Y_004 会直接报错）.
                .IsTabStop()
                .AutomationName(section.SectionTitle)
                .OnKeyDown((_, e) =>
                {
                    if (e.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space)
                    {
                        select();
                        e.Handled = true;
                    }
                })
                .OnTapped((_, _) => select())
                .OnPointerEntered((_, _) => setIsHovered(true))
                .OnPointerExited((_, _) => setIsHovered(false));
        }

        private static FluentIcons.Common.Symbol SectionIcon(IFavoriteSectionDetailViewModel section) => section switch
        {
            VideoFavoriteSectionDetailViewModel => FluentIcons.Common.Symbol.Video,
            PgcFavoriteSectionDetailViewModel => FluentIcons.Common.Symbol.ShoppingBag,
            _ => FluentIcons.Common.Symbol.Document,
        };
    }
}