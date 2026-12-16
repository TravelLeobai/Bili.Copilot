// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Favorites;
using BiliCopilot.UI.Controls.History;
using BiliCopilot.UI.Controls.LivePartition;
using BiliCopilot.UI.Controls.ViewLater;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using BiliCopilot.UI.ViewModels.View;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using static Microsoft.UI.Reactor.Factories;
using System.Collections.Frozen;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 稍后再看页面外壳.
/// 56 高顶栏 + 分割线 + 内容，和原 XAML 的三行布局一致.
/// </summary>
public sealed class ViewLaterShell : Component
{
    private readonly ViewLaterPageViewModel _viewModel;
    private readonly ViewLaterHeader _header = new();
    private readonly ViewLaterBody _body = new();
    private readonly Controls.Common.AiInterestBanner _banner = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ViewLaterShell"/> class.
    /// </summary>
    public ViewLaterShell(ViewLaterPageViewModel viewModel) => _viewModel = viewModel;

    /// <inheritdoc/>
    public override Element Render()
    {
        // 外壳不整树订阅 VM：_header 与 _body 是 XAML 控件自行 x:Bind，
        // 仅在列表加载/更新时刷新顶部 AI 兴趣分析条，避免 IsLoading / SelectedCount 抖动重建外壳。
        UseEffect(
            () =>
            {
                void OnListUpdated(object? sender, EventArgs e)
                    => _ = _banner.RefreshAsync("viewlater", _viewModel.Videos, null);

                _viewModel.ListUpdated += OnListUpdated;
                return () => _viewModel.ListUpdated -= OnListUpdated;
            },
            _viewModel);

        return Grid(
            [GridSize.Star()],
            [GridSize.Px(56), GridSize.Px(1), GridSize.Auto, GridSize.Star()],
            Host(_header, control => control.ViewModel = _viewModel).Grid(row: 0),
            Divider().Grid(row: 1),
            Host(_banner, control => _ = control.RefreshAsync("viewlater", _viewModel.Videos, null)).Grid(row: 2),
            Host(_body, control => control.ViewModel = _viewModel).Grid(row: 3));
    }

    /// <summary>
    /// 把一个已有的 XAML 控件挂进 Reactor 树，并在更新时把数据写进去。
    /// </summary>
    /// <param name="control">要挂的控件（调用方持有，不在这里 new）。</param>
    /// <param name="apply">把当前数据写进控件的动作。</param>
    /// <remarks>
    /// 历史上有第三个参数 <c>state</c>（注释写着「用来触发更新的状态」），但实现从未读过它：
    /// 更新完全靠 <see cref="XamlHostElement"/> 的 updater，而 updater 每次 Render 都会重跑。
    /// 留着它只会让调用点误以为「传了 state 就会跟着变 / 不传就不更新」，已删除。
    /// </remarks>
    internal static Element Host<T>(T control, Action<T> apply)
        where T : Microsoft.UI.Xaml.FrameworkElement
        => new XamlHostElement(
            () => control,
            _ => apply(control))
        {
            // 【P0 修复】TypeKey 必须按控件类型区分。
            // 历史页把「直播/专栏/视频」三种不同分区控件挂在同一个 Grid 行的同一个位置上：
            // TypeKey 全为 null 时 Reactor 的 CanUpdate 认为「还是同一个元素」，于是树上永远留着
            // 第一个挂上去的控件，而 updater 把新 VM 写给了没上树的新控件 —— 用户看到的症状就是
            // 「切『视频/直播/专栏』内容不跟着换」。用类型名当 key，类型一变就重建宿主。
            TypeKey = control.GetType().Name,
        };

    internal static Element Divider()
        => Grid([GridSize.Star()], [GridSize.Px(1)])
            .Background(ResolveBrush("DividerStrokeColorDefaultBrush"));

    internal static Brush ResolveBrush(string name)
        => Application.Current.Resources.TryGetValue(name, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
}

/// <summary>
/// 历史记录页面外壳.
/// </summary>
public sealed class HistoryShell : ReactiveComponentBase
{
    private static readonly FrozenSet<string> ShellProperties = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(HistoryPageViewModel.IsSearchMode),
        nameof(HistoryPageViewModel.SelectedSection),
        nameof(HistoryPageViewModel.Sections),
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly HistoryPageViewModel _viewModel;
    private readonly HistoryHeader _header = new();
    private readonly Controls.Common.AiInterestBanner _banner = new();
    private readonly HistoryVideoSearchSection _searchSection = new();
    private readonly VideoHistorySection _videoSection = new();
    private readonly LiveHistorySection _liveSection = new();
    private readonly ArticleHistorySection _articleSection = new();
    private VideoHistorySectionDetailViewModel? _bannerHookedSection;

    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryShell"/> class.
    /// </summary>
    public HistoryShell(HistoryPageViewModel viewModel) => _viewModel = viewModel;

    /// <inheritdoc/>
    public override Element Render()
    {
        var vm = _viewModel;
        UsePropertySubscription(vm, ShellProperties);
        SyncHistoryBannerHook(vm.SelectedSection as VideoHistorySectionDetailViewModel);

        Element content;
        if (vm.IsSearchMode)
        {
            content = ViewLaterShell.Host(_searchSection, control => control.ViewModel = vm);
        }
        else
        {
            content = vm.SelectedSection switch
            {
                LiveHistorySectionDetailViewModel live => ViewLaterShell.Host(_liveSection, c => c.ViewModel = live),
                ArticleHistorySectionDetailViewModel article => ViewLaterShell.Host(_articleSection, c => c.ViewModel = article),
                VideoHistorySectionDetailViewModel video => ViewLaterShell.Host(_videoSection, c => c.ViewModel = video),
                _ => TextBlock(string.Empty),
            };
        }

        // 分区栏不再由 HistoryHeader 自己维护（它原来是手写 Clear/Add + 自己同步选中，
        // 指示器和 VM 的分区是两套状态）。改成像搜索页那样由 Reactor 受控渲染。
        //
        // 但**不再叠在头部那一格里**：t90/S2 指出，叠层会居中压在整个 56px 行上，
        // 而旧实现是「中间列 + 横向 ScrollViewer」，永远碰不到标题与右侧按钮；
        // 窄窗（640 DIP）下居中的条子会盖住「清除历史」，而且它在上层，会把按钮的命中测试吃掉。
        // 改成单独一行：布局上就没有重叠的可能。行高 Auto —— 搜索模式或分区未就绪时
        // 渲染空文本，这一行自然塌成 0，不留下空白占位（与原来的 Visibility 语义等价）。
        var tabsRow = vm.IsSearchMode ? (Element)TextBlock(string.Empty) : HistoryTabs.Build(vm);

        return Grid(
            [GridSize.Star()],
            [GridSize.Px(56), GridSize.Auto, GridSize.Px(1), GridSize.Auto, GridSize.Star()],
            ViewLaterShell.Host(_header, control => control.ViewModel = vm).Grid(row: 0),
            tabsRow.Grid(row: 1),
            ViewLaterShell.Divider().Grid(row: 2),
            ViewLaterShell.Host(
                _banner,
                control => _ = control.RefreshAsync(
                    "history",
                    vm.SelectedSection is VideoHistorySectionDetailViewModel videoSection ? videoSection.Items : [],
                    null))
                .Grid(row: 3),
            content.Grid(row: 4));
    }

    private void SyncHistoryBannerHook(VideoHistorySectionDetailViewModel? section)
    {
        if (ReferenceEquals(_bannerHookedSection, section))
        {
            return;
        }

        if (_bannerHookedSection is not null)
        {
            _bannerHookedSection.ListUpdated -= OnHistoryBannerSectionUpdated;
        }

        _bannerHookedSection = section;
        if (section is not null)
        {
            section.ListUpdated += OnHistoryBannerSectionUpdated;
        }
    }

    private void OnHistoryBannerSectionUpdated(object? sender, EventArgs e)
    {
        if (sender is VideoHistorySectionDetailViewModel section && ReferenceEquals(_bannerHookedSection, section))
        {
            _ = _banner.RefreshAsync("history", section.Items, null);
        }
    }
}

/// <summary>
/// 收藏页面外壳.
/// 左侧导航栏（可收起）+ 右侧内容，分栏拖拽仍交给原来的 ColumnSplitter.
/// </summary>
public sealed class FavoritesShell : ReactiveComponentBase
{
    private static readonly FrozenSet<string> ShellProperties = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(FavoritesPageViewModel.IsNavColumnManualHide),
        nameof(FavoritesPageViewModel.NavColumnWidth),
        nameof(FavoritesPageViewModel.CurrentSection),
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly FavoritesPageViewModel _viewModel;
    private readonly FavoritesPageSideHeader _sideHeader = new();

    /// <summary>
    /// 侧栏分区列表交给 Reactor 组件：行结构与选中态都在 <see cref="FavoritesSectionList"/> 里算，
    /// 行内容仍是原来的三个 XAML 侧栏项。外壳只负责把它摆在第 2 行.
    /// </summary>
    private readonly FavoritesSectionListProps _sideListProps;

    private readonly FavoritesPageMainHeader _mainHeader = new();
    private readonly FavoritesPageMainBody _mainBody = new();
    private readonly Controls.Common.AiInterestBanner _banner = new();
    private VideoFavoriteSectionDetailViewModel? _bannerSection;
    private VideoFavoriteSectionDetailViewModel? _bannerHookedSection;

    private readonly Richasy.WinUIKernel.Share.Base.ColumnSplitter _splitter;

    /// <summary>
    /// Initializes a new instance of the <see cref="FavoritesShell"/> class.
    /// </summary>
    public FavoritesShell(FavoritesPageViewModel viewModel)
    {
        _viewModel = viewModel;
        _sideListProps = new FavoritesSectionListProps(viewModel);
        _splitter = new Richasy.WinUIKernel.Share.Base.ColumnSplitter();
        // 传统 Binding 需要源实现 ICustomProperty，普通 ObservableObject 会抛 NotSupportedException，改成手动同步.
        _splitter.ColumnWidth = viewModel.NavColumnWidth;
        _splitter.IsHide = viewModel.IsNavColumnManualHide;
        // ColumnSplitter 没有宽度变更事件，拖完用指针释放把结果写回 VM.
        _splitter.PointerReleased += (s, _) =>
            viewModel.NavColumnWidth = ((Richasy.WinUIKernel.Share.Base.ColumnSplitter)s).ColumnWidth;

        // 收起按钮点下去只改了 ColumnSplitter.IsHide，VM 那边一直是 false —— 面板收起来后
        // 再进页面又自己展开（分区页早就用回调处理了，这里漏了）。
        _splitter.RegisterPropertyChangedCallback(
            Richasy.WinUIKernel.Share.Base.ColumnSplitter.IsHideProperty,
            (_, _) => viewModel.IsNavColumnManualHide = _splitter.IsHide);
    }
    /// <inheritdoc/>
    public override Element Render()
    {
        var vm = _viewModel;
        UsePropertySubscription(vm, ShellProperties);
        var navVisible = !vm.IsNavColumnManualHide;
        var navWidth = vm.NavColumnWidth;

        var side = navVisible
            ? Grid(
                [GridSize.Star()],
                [GridSize.Px(56), GridSize.Px(1), GridSize.Star()],
                ViewLaterShell.Host(_sideHeader, control => control.ViewModel = vm).Grid(row: 0).Margin(0, 0, -6, 0),
                ViewLaterShell.Divider().Grid(row: 1),
                Component<FavoritesSectionList, FavoritesSectionListProps>(_sideListProps).Grid(row: 2).Margin(0, 0, -6, 0))
            : (Element)TextBlock(string.Empty);

        return Grid(
            [GridSize.Px(navVisible ? navWidth : 0), GridSize.Auto, GridSize.Star()],
            [GridSize.Star()],
            side.Grid(row: 0, column: 0),
            ViewLaterShell.Host(_splitter, _ => { }).Grid(row: 0, column: 1),
            BuildMain(vm).Grid(row: 0, column: 2));
    }

    // 只有「默认收藏夹」这一栏挂 AI 兴趣条，其他收藏夹、番剧、合集、订阅都不挂.
    // 行结构固定为 4 行：Reactor 的 Host 复用同一个控件实例，中间插一行会让
    // 位置对不上、抛「Element is already the child of another element」，所以
    // 不显示时把 banner 折起来（Auto 行高变 0），而不是改变子元素数量.
    private Element BuildMain(FavoritesPageViewModel vm)
    {
        var videoSection = vm.CurrentSection as VideoFavoriteSectionDetailViewModel;
        var showBanner = videoSection?.IsDefault == true;

        SyncBannerHook(showBanner ? videoSection : null);

        return Grid(
            [GridSize.Star()],
            [GridSize.Px(56), GridSize.Px(1), GridSize.Auto, GridSize.Star()],
            ViewLaterShell.Host(_mainHeader, control => control.ViewModel = vm).Grid(row: 0).Margin(-6, 0, 0, 0),
            ViewLaterShell.Divider().Grid(row: 1),
            ViewLaterShell.Host(_banner, control =>
            {
                if (!showBanner || videoSection is null)
                {
                    control.Visibility = Visibility.Collapsed;
                    return;
                }

                control.Visibility = Visibility.Visible;
                RefreshBanner(control, videoSection);
            }).Grid(row: 2),
            ViewLaterShell.Host(_mainBody, control => control.ViewModel = vm).Grid(row: 3).Margin(-6, 0, 0, 0));
    }

    // 收藏夹刷新是「Sections.Clear() + 重建」：CurrentSection 会换成新实例。
    // 老写法用 bool 记住"已经挂过"，换实例后既不解绑老分区（把它挂在事件上），
    // 也不再挂新分区（AI 兴趣条从此不刷新）。这里按实例比对，换一个换一次订阅.
    private void SyncBannerHook(VideoFavoriteSectionDetailViewModel? section)
    {
        if (ReferenceEquals(_bannerHookedSection, section))
        {
            return;
        }

        if (_bannerHookedSection is not null)
        {
            _bannerHookedSection.ListUpdated -= OnBannerSectionUpdated;
        }

        _bannerHookedSection = section;

        if (section is null)
        {
            // 换成别的收藏夹/分区后 banner 折起来了，回来时按新的 Items 再刷一次.
            _bannerSection = null;
            return;
        }

        section.ListUpdated += OnBannerSectionUpdated;
    }

    private void RefreshBanner(Controls.Common.AiInterestBanner banner, VideoFavoriteSectionDetailViewModel section)
    {
        if (ReferenceEquals(_bannerSection, section))
        {
            return;
        }

        _bannerSection = section;
        _ = banner.RefreshAsync("favorites_default", section.Items, null);
    }

    private void OnBannerSectionUpdated(object? sender, EventArgs e)
    {
        if (sender is VideoFavoriteSectionDetailViewModel section && ReferenceEquals(_bannerSection, section))
        {
            _ = _banner.RefreshAsync("favorites_default", section.Items, null);
        }
    }


}

/// <summary>
/// 直播页外壳：顶栏（标题 + 筛选 + 刷新）、关注 UP 主条、瀑布流卡片.
/// 左边栏已经去掉，分区选择收进顶栏的筛选按钮.
/// </summary>
public sealed class LivePartitionShell : ReactiveComponentBase
{
    private static readonly FrozenSet<string> ShellProperties = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(LivePartitionPageViewModel.IsFollowRoomsEmpty),
        nameof(LivePartitionPageViewModel.SelectedDetail),
        nameof(LivePartitionPageViewModel.SelectedMainSection),
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly LivePartitionPageViewModel _viewModel;
    private readonly LiveRecommendMainBody _recommendBody = new();
    private readonly LiveSubPartitionMainBody _partitionBody = new();
    private readonly FollowedLiveBar _followedBar = new();
    private Flyout? _filterFlyout;
    private TextBlock? _filterLabel;
    private Button? _filterButton;

    /// <summary>
    /// Initializes a new instance of the <see cref="LivePartitionShell"/> class.
    /// </summary>
    /// <param name="viewModel">页面视图模型.</param>
    public LivePartitionShell(LivePartitionPageViewModel viewModel)
    {
        _viewModel = viewModel;
        _followedBar.ViewModel = viewModel;
    }

    /// <inheritdoc/>
    public override Element Render()
    {
        var vm = _viewModel;
        UsePropertySubscription(vm, ShellProperties);
        var followVisible = !vm.IsFollowRoomsEmpty;
        var inPartition = vm.SelectedDetail is not null;


        // 控件 ViewModel 在这里直接写：Host 的 apply 只在元素挂载时跑一次，
        // 切换分区后元素被复用，靠 apply 永远拿不到新的 SelectedDetail.
        _recommendBody.ViewModel = vm;
        if (vm.SelectedDetail is { } detail)
        {
            _partitionBody.ViewModel = detail;
        }

        // 顶栏按钮文字和自动化名字都跟着当前分区走.
        var filterLabel = GetFilterLabel(vm);
        if (_filterLabel is not null && _filterLabel.Text != filterLabel)
        {
            _filterLabel.Text = filterLabel;
        }

        if (_filterButton is not null)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_filterButton, filterLabel);
        }

        Element body = inPartition
            ? ViewLaterShell.Host(_partitionBody, _ => { }).Grid(row: 3).Margin(16, 0, 16, 0).WithKey("live-partition")
            : ViewLaterShell.Host(_recommendBody, _ => { }).Grid(row: 3).Margin(16, 0, 16, 0).WithKey("live-recommend");
        return Grid(
            [GridSize.Star()],
            [GridSize.Px(56), GridSize.Px(followVisible ? 76 : 0), GridSize.Px(1), GridSize.Star()],
            BuildHeader(vm).Grid(row: 0),
            followVisible
                ? ViewLaterShell.Host(_followedBar, control => control.ViewModel = vm).Grid(row: 1)
                : TextBlock(string.Empty),
            ViewLaterShell.Divider().Grid(row: 2),
            body);
    }

    private Element BuildHeader(LivePartitionPageViewModel vm)
        => Grid(
            [GridSize.Star(), GridSize.Auto],
            [GridSize.Star()],
            TextBlock("直播")
                .FontSize(18)
                .FontWeight(Microsoft.UI.Text.FontWeights.SemiBold)
                .VAlign(VerticalAlignment.Center)
                .Margin(16, 0, 0, 0)
                .Grid(row: 0, column: 0),
            HStack(
                8,
                BuildFilterButton(vm),
                BuildRefreshButton(vm))
                .Grid(row: 0, column: 1)
                .Margin(0, 0, 16, 0)
                .VAlign(VerticalAlignment.Center));

    private static Element BuildRefreshButton(LivePartitionPageViewModel vm)
        => new XamlHostElement(
            () =>
            {
                var button = CreateToolbarButton("刷新", FluentIcons.Common.Symbol.ArrowSync);
                button.Click += (_, _) => vm.RefreshCommand.Execute(default);
                return button;
            },
            _ => { })
            .WithKey("live-refresh");

    private static string GetFilterLabel(LivePartitionPageViewModel vm)
    {
        var section = vm.SelectedMainSection;
        return section is null || section.Data.Id == "_" ? "筛选" : section.Title;
    }

    private Element BuildFilterButton(LivePartitionPageViewModel vm)
        => new XamlHostElement(
            () =>
            {
                var button = CreateToolbarButton(GetFilterLabel(vm), FluentIcons.Common.Symbol.Filter);
                _filterButton = button;
                _filterLabel = (TextBlock)((StackPanel)button.Content).Children[1];
                button.Click += (_, _) => ShowFilterFlyout(vm, button);
                return button;
            },
            _ => { })
            .WithKey("live-filter");

    private static Button CreateToolbarButton(string text, FluentIcons.Common.Symbol symbol)
    {
        var icon = new FluentIcons.WinUI.SymbolIcon
        {
            Symbol = symbol,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ViewLaterShell.ResolveBrush("AccentTextFillColorPrimaryBrush"),
        };

        var label = new TextBlock
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(icon);
        panel.Children.Add(label);
        var button = new Button
        {
            Content = panel,
            VerticalAlignment = VerticalAlignment.Center,
        };

        // Content 是面板时自动化名字是空的，补一个给 UIA 用.
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text);
        return button;
    }

    private void ShowFilterFlyout(LivePartitionPageViewModel vm, FrameworkElement anchor)
    {
        var panel = new StackPanel { MinWidth = 200, Spacing = 2 };

        var all = vm.MainSections.FirstOrDefault(p => p.Data.Id == "_");
        panel.Children.Add(CreateSectionRow(vm, all, "全部直播"));

        // 「推荐的直播分区」只是分组标题，不是能筛的分区，跳过.
        var groupTitle = global::BiliCopilot.UI.Toolkits.ResourceToolkit.GetLocalizedString(
            global::BiliCopilot.UI.Models.Constants.StringNames.RecommendLivePartition);

        foreach (var section in vm.MainSections)
        {
            if (ReferenceEquals(section, all) || string.Equals(section.Title, groupTitle, StringComparison.Ordinal))
            {
                continue;
            }

            panel.Children.Add(CreateSectionRow(vm, section, section.Title));
        }

        _filterFlyout = new Flyout
        {
            Placement = FlyoutPlacementMode.Bottom,
            Content = new ScrollViewer
            {
                MaxHeight = 420,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = panel,
            },
        };

        _filterFlyout.ShowAt(anchor);
    }

    private Button CreateSectionRow(LivePartitionPageViewModel vm, PartitionViewModel? section, string title)
    {
        var isSelected = section is not null && section.Equals(vm.SelectedMainSection);

        // 选中的分区前面打勾，没选中的留同宽空位，文字不会左右跳.
        var check = new FluentIcons.WinUI.SymbolIcon
        {
            Symbol = FluentIcons.Common.Symbol.Checkmark,
            FontSize = 12,
            Width = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed,
        };

        var label = new TextBlock
        {
            Text = title,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(check);
        panel.Children.Add(label);

        var button = new Button
        {
            Content = panel,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(12, 8, 12, 8),
        };

        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, title);

        button.Click += (_, _) =>
        {
            if (section is not null && !section.Equals(vm.SelectedMainSection) && vm.SelectMainSectionCommand.CanExecute(section))
            {
                vm.SelectMainSectionCommand.Execute(section);
            }

            _filterFlyout?.Hide();
        };

        return button;
    }
}


