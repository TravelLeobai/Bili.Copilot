// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Specialized;
using BiliCopilot.UI.Controls.Components;
using BiliCopilot.UI.Controls.Favorites;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using BiliCopilot.UI.ViewModels.View;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static Microsoft.UI.Reactor.Factories;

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
/// </summary>
public sealed class FavoritesSectionList : Component<FavoritesSectionListProps>
{
    private const double RowSpacing = 8d;
    private const double RowInset = 8d;
    private const double RowPadding = 12d;
    private const double SelectionBorderThickness = 2d;
    private const double DefaultCornerRadius = 4d;

    /// <summary>
    /// 行控件缓存：SectionKey → 该分区的 XAML 侧栏项。
    /// 分类刷新会重建视图模型实例，但业务 Id 不变，所以这些控件能继续被复用.
    /// </summary>
    private readonly Dictionary<string, FrameworkElement> _rows = new(StringComparer.Ordinal);

    /// <summary>
    /// 底部「正在加载」条，与原来 XAML 里的 SideBottomLoadingWidget 是同一个控件.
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
        var vm = UseObservableTree(Props.ViewModel);

        // UseObservableTree 只订 PropertyChanged：Sections 是 ObservableCollection，
        // Clear/Add 走的是 CollectionChanged。不订这一条，「刷新分类」之后列表不会重画.
        var (version, setVersion) = UseState(0);
        _ = version;

        UseEffect(
            () =>
            {
                void OnSectionsChanged(object? sender, NotifyCollectionChangedEventArgs e) => setVersion(++_version);
                vm.Sections.CollectionChanged += OnSectionsChanged;
                return () => vm.Sections.CollectionChanged -= OnSectionsChanged;
            },
            Array.Empty<object>());

        // 悬停是纯视觉的局部状态，不进视图模型：选中态才是唯一真相，来自 CurrentSection.
        var (hoveredKey, setHoveredKey) = UseState<string?>(null);

        var current = vm.CurrentSection;
        var rows = new List<Element>(vm.Sections.Count);
        var alive = new HashSet<string>(StringComparer.Ordinal);

        foreach (var section in vm.Sections)
        {
            var key = section.SectionKey;
            if (!alive.Add(key))
            {
                // 业务 key 撞车（接口把同一个收藏夹返回了两次）：只画第一份，
                // 否则 Reactor 的 keyed diff 会把两行认成同一个元素、把状态复用到错误的行上.
                continue;
            }

            var control = GetOrCreateRow(section);
            var isSelected = ReferenceEquals(current, section);
            var isHovered = string.Equals(hoveredKey, key, StringComparison.Ordinal);

            rows.Add(
                Border(ViewLaterShell.Host(control, target => ApplyRow(target, section)))
                    .Padding(RowPadding, 0, RowPadding, 0)
                    .Margin(RowInset, 0, RowInset, 0)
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
                            vm.SelectSectionCommand.Execute(section);
                            e.Handled = true;
                        }
                    })
                    .OnTapped((_, _) => vm.SelectSectionCommand.Execute(section))
                    .OnPointerEntered((_, _) => setHoveredKey(key))
                    .OnPointerExited((_, _) =>
                    {
                        if (string.Equals(hoveredKey, key, StringComparison.Ordinal))
                        {
                            setHoveredKey(null);
                        }
                    })
                    .WithKey(key));
        }

        PruneRows(alive);

        var list = ScrollView(
            VStack(RowSpacing, rows.ToArray())
                .Padding(2, 8, 8, 8))
            .VerticalScrollMode(ScrollingScrollMode.Enabled);

        if (!vm.IsLoading)
        {
            return list;
        }

        return Grid(
            [GridSize.Star()],
            [GridSize.Star(), GridSize.Auto],
            list.Grid(row: 0, column: 0),
            ViewLaterShell.Host(_loadingWidget, _ => { }).Grid(row: 1, column: 0));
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

        var control = CreateRow(section) ?? new Grid();
        _rows[key] = control;
        return control;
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
    /// 丢掉已经不在 Sections 里的行控件，避免反复刷新后缓存无限增长.
    /// </summary>
    private void PruneRows(HashSet<string> alive)
    {
        if (_rows.Count <= alive.Count)
        {
            return;
        }

        foreach (var key in _rows.Keys.ToList())
        {
            if (!alive.Contains(key))
            {
                _rows.Remove(key);
            }
        }
    }

    /// <summary>
    /// 行背景：正常 / 悬停 / 选中三档，全部复用 ItemContainer 那套主题资源，
    /// 与 AppItemContainerStyle 里的 ItemContainerBackground / PointerOver / Selected 一一对应.
    /// </summary>
    private static Brush ResolveRowBrush(bool isSelected, bool isHovered)
    {
        if (isSelected)
        {
            return ViewLaterShell.ResolveBrush("ItemContainerSelectedBackground");
        }

        return isHovered
            ? ViewLaterShell.ResolveBrush("ItemContainerPointerOverBackground")
            : ViewLaterShell.ResolveBrush("CardBackgroundFillColorDefaultBrush");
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
}