// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Settings;
using BiliCopilot.UI.ViewModels.View;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Reactor.Hooks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// Reactor 重写的设置页面外壳：顶部 BreadcrumbBar 层级导航 + 左侧分类栏 + 右侧内容页.
/// <para>
/// 三级结构：设置（首页总览）→ 分类（该类的子页列表）→ 子页（具体设置控件）.
/// 面包屑点「设置」回首页，点分类回分类页；左侧分类栏同理。
/// </para>
/// <para>
/// 设置控件仍是原有一批 XAML 控件，首次进入某个子页时才构造；打开过后保持挂载，切换时只切
/// Visibility —— 这类控件（LayoutUserControlBase）的 OnUnloaded 会退订 Loaded/Unloaded 事件，
/// 卸载后重挂 OnControlLoaded 不会再触发，状态订阅会丢.
/// </para>
/// </summary>
public sealed class SettingsShell : Component
{
    private readonly List<SettingCategory> _categories;
    private readonly SettingsPageViewModel _viewModel;

    /// <summary>已构造的设置控件缓存（按 leaf key），只增不回收.</summary>
    private readonly Dictionary<string, FrameworkElement> _controlCache = new(StringComparer.Ordinal);

    private BreadcrumbBar? _breadcrumb;
    private int _crumbCount;
    private Action<int>? _crumbClicked;

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsShell"/> class.
    /// </summary>
    /// <param name="viewModel">设置页视图模型.</param>
    public SettingsShell(SettingsPageViewModel viewModel)
    {
        _viewModel = viewModel;
        _categories =
        [
            new("theme", "主题与背景", FluentIcons.Common.Symbol.Color,
                [
                    new("settings-theme", "主题与背景", "应用主题与亚克力背景", null, () => SettingsCards.ThemePage(_viewModel)),
                ]),
            new("layout", "动态卡片布局", FluentIcons.Common.Symbol.Grid,
                [
                    new("settings-layout", "动态卡片布局", "动态视频卡片密度与已看标记", null, () => SettingsCards.LayoutPage(_viewModel)),
                ]),
            new("scroll", "滚动", FluentIcons.Common.Symbol.ArrowSort,
                [
                    new("settings-scroll", "滚动", "列表滚动加速", null, () => SettingsCards.ScrollPage(_viewModel)),
                ]),
            new("navigation", "导航栏", FluentIcons.Common.Symbol.Navigation,
                [
                    new("settings-navigation", "导航栏", "侧边导航与顶栏可见项", null, () => SettingsCards.NavigationPage(_viewModel)),
                ]),
            new("close-behavior", "关闭行为", FluentIcons.Common.Symbol.Dismiss,
                [
                    new("settings-close-behavior", "关闭行为", "关闭窗口时的行为", null, () => SettingsCards.CloseBehaviorPage(_viewModel)),
                ]),
            new("player-control", "播放控制", FluentIcons.Common.Symbol.VideoClip,
                [
                    new("settings-player-control", "播放控制", "编码偏好、快进快退与倍速", null, () => SettingsCards.PlayerControlPage(_viewModel)),
                ]),
            new("player-behavior", "播放行为", FluentIcons.Common.Symbol.EyeOff,
                [
                    new("settings-player-behavior", "播放行为", "解码、画质与自动连播", null, () => SettingsCards.PlayerBehaviorPage(_viewModel)),
                ]),
            new("mpv-extra", "MPV 进阶", FluentIcons.Common.Symbol.Edit,
                [
                    new("settings-mpv-extra", "MPV 进阶", "渲染设备、音频与缓存参数", null, () => SettingsCards.MpvExtraPage(_viewModel)),
                ]),
            new("screenshot", "截图", FluentIcons.Common.Symbol.Screenshot,
                [
                    new("settings-screenshot", "截图", "截图目录与截图后行为", null, () => SettingsCards.ScreenshotPage(_viewModel)),
                ]),
            new("quality-unlock", "画质解锁", FluentIcons.Common.Symbol.Hd,
                [
                    new("settings-quality-unlock", "画质解锁", "画质偏好与解锁服务器", null, () => SettingsCards.QualityUnlockPage(_viewModel)),
                ]),
            new("proxy", "播放代理与加速", FluentIcons.Common.Symbol.Globe,
                [
                    new("settings-proxy", "播放代理与加速", "代理、CDN 替换与预取", null, () => SettingsCards.ProxyPage(_viewModel)),
                ]),
            new("ad-skip", "空降助手", FluentIcons.Common.Symbol.History,
                [
                    new("settings-ad-skip", "空降助手", "跳过片头、弹幕跳转与广告分析", null, () => SettingsCards.AdSkipPage(_viewModel)),
                ]),
            new("download", "下载", FluentIcons.Common.Symbol.ArrowDownload,
                [
                    new("settings-download", "下载", "下载目录、弹幕与外部下载器", null, () => SettingsCards.DownloadPage(_viewModel)),
                ]),
            new("cache", "缓存", FluentIcons.Common.Symbol.Image,
                [
                    new("settings-cache", "缓存", "图像缓存", null, () => SettingsCards.CachePage(_viewModel)),
                ]),
            new("notification", "通知", FluentIcons.Common.Symbol.Alert,
                [
                    new("settings-notification", "通知", "动态、直播、回复与后台通知", null, () => SettingsCards.NotificationPage(_viewModel)),
                ]),
            new("search", "搜索", FluentIcons.Common.Symbol.Search,
                [
                    new("settings-search", "搜索", "搜索页推荐显示", null, () => SettingsCards.SearchPage(_viewModel)),
                ]),
            new("logger", "日志", FluentIcons.Common.Symbol.Document,
                [
                    new("settings-logger", "日志", "日志模块与日志级别", null, () => SettingsCards.LoggerPage(_viewModel)),
                ]),
            new("invalid-favorite", "失效收藏恢复", FluentIcons.Common.Symbol.Star,
                [
                    new("settings-invalid-favorite", "失效收藏恢复", "恢复失效的收藏视频", null, () => SettingsCards.InvalidFavoriteRestorePage(_viewModel)),
                ]),
            new("about", "关于", FluentIcons.Common.Symbol.Info,
                [
                    new("settings-about", "关于", "版本与项目信息", null, () => SettingsCards.AboutPage(_viewModel)),
                ]),
        ];
    }

    /// <inheritdoc/>
    public override Element Render()
    {
        var (sectionIndex, setSectionIndex) = UseState(-1);
        var (query, setQuery) = UseState(string.Empty);
        var (tick, setTick) = UseState(0);
        _ = tick;

        // Reactor 版卡片的可见性/选项依赖 VM 属性（比如画质解锁开着时隐藏「画质偏好」），
        // VM 一改就整页重渲染一次（设置页属性都是低频，不做白名单）.
        UseEffect(
            () =>
            {
                void OnVmChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => setTick(tick + 1);
                _viewModel.PropertyChanged += OnVmChanged;
                return () => _viewModel.PropertyChanged -= OnVmChanged;
            },
            Array.Empty<object>());

        void Navigate(int index)
        {
            setQuery(string.Empty);
            setSectionIndex(index);
        }

        // 面包屑点击：把 setter 存到字段里（点击回调在 Render 之外执行）.
        // 只有两级：设置（首页总览）→ 分类，点「设置」回首页.
        _crumbClicked = index =>
        {
            if (index <= 0)
            {
                Navigate(-1);
            }
        };

        var currentCategory = sectionIndex >= 0 && sectionIndex < _categories.Count ? _categories[sectionIndex] : null;
        var crumbs = currentCategory is null
            ? new[] { "设置" }
            : new[] { "设置", currentCategory.Title };
        _crumbCount = crumbs.Length;

        var breadcrumb = BuildBreadcrumb(crumbs);

        // 左侧分类栏（搜索框 + 首页 + 各分类），搜索框固定在顶部、不随列表滚动.
        var navItems = new List<Element>
        {
            BuildNavItem("首页", FluentIcons.Common.Symbol.Home, sectionIndex < 0, () => Navigate(-1)),
        };
        for (var i = 0; i < _categories.Count; i++)
        {
            var index = i;
            navItems.Add(BuildNavItem(_categories[i].Title, _categories[i].Icon, sectionIndex == i,
                () => Navigate(index)));
        }

        var nav = ScrollView(VStack(8, [.. navItems]).Padding(0, 0, 0, 8))
            .VerticalScrollMode(ScrollingScrollMode.Enabled);

        var searchBox = TextBox(query, q => setQuery(q ?? string.Empty), placeholderText: "搜索设置")
            .Padding(12, 6, 12, 6)
            .MinHeight(40)
            .Margin(0, 8, 0, 12)
            .AutomationName("搜索设置");
        var sidebar = Grid(
            columns: [GridSize.Star()],
            rows: [GridSize.Auto, GridSize.Star()],
            searchBox.Grid(row: 0),
            nav.Grid(row: 1))
            .Margin(8, 0, 8, 0);

        var filter = query.Trim();
        Element content;
        if (filter.Length > 0)
        {
            var allItems = new List<Element>();
            var previousFilter = SettingsCards.SearchFilter;
            try
            {
                SettingsCards.SearchFilter = filter;
                foreach (var category in _categories)
                {
                    foreach (var leaf in category.Leaves)
                    {
                        if (leaf.Builder is not null)
                        {
                            allItems.Add(leaf.Builder());
                        }
                    }
                }
            }
            finally
            {
                SettingsCards.SearchFilter = previousFilter;
            }

            content = ScrollView(VStack(8, [.. allItems]))
                .Padding(16, 0, 16, 16)
                .VerticalScrollMode(ScrollingScrollMode.Enabled);
        }
        else
        {
            content = currentCategory is null
                ? BuildOverview(i => setSectionIndex(i))
                : BuildCategoryContent(currentCategory);
        }

        var body = Grid(
            columns: [GridSize.Px(228), GridSize.Star()],
            rows: [GridSize.Star()],
            sidebar.Grid(row: 0, column: 0),
            content.Grid(row: 0, column: 1));

        return Grid(
            columns: [GridSize.Star()],
            rows: [GridSize.Auto, GridSize.Star()],
            breadcrumb.Grid(row: 0),
            body.Grid(row: 1));
    }

    private Element BuildBreadcrumb(IReadOnlyList<string> crumbs)
    {
        if (_breadcrumb is null)
        {
            var bar = new BreadcrumbBar
            {
                Height = 56,
                Padding = new Thickness(16, 0, 16, 0),
                Margin = new Thickness(13, 11, 0, 0),
            };

            // 与动态/消息/直播页的顶栏同一套字号：Title 18 / SemiBold（见 MomentHeader.xaml）.
            bar.Resources["BreadcrumbBarItemThemeFontSize"] = 18d;
            bar.Resources["BreadcrumbBarItemFontWeight"] = Microsoft.UI.Text.FontWeights.SemiBold;
            bar.Resources["BreadcrumbBarChevronFontSize"] = 14d;
            bar.ItemClicked += OnBreadcrumbItemClicked;
            _breadcrumb = bar;
        }

        // XamlHostElement 的 apply 回调只在挂载时跑一次：数据变了要在这里直接给控件赋新值.
        _breadcrumb.ItemsSource = crumbs;
        return new XamlHostElement(() => _breadcrumb, _ => { })
            .WithKey("settings-breadcrumb")
            .VAlign(VerticalAlignment.Center);
    }

    private void OnBreadcrumbItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Index < _crumbCount - 1)
        {
            _crumbClicked?.Invoke(args.Index);
        }
    }

    private static Element BuildNavItem(string title, FluentIcons.Common.Symbol icon, bool selected, Action onClick)
    {
        var iconElement = new XamlHostElement(() => new FluentIcons.WinUI.SymbolIcon { Symbol = icon }, _ => { });
        var item = Button(HStack(10, iconElement, TextBlock(title).FontSize(14)), onClick)
            .AutomationName(title)
            .SubtleButton()
            .HAlign(HorizontalAlignment.Stretch)
            .HorizontalContentAlignment(HorizontalAlignment.Left)
            .Padding(12, 0, 12, 0)
            .MinHeight(40);

        item = item.CornerRadius(4);
        if (selected)
        {
            // 选中描边沿用收藏侧栏那一档（ItemContainerSelectionVisualBackground，粗 2）.
            item = item
                .Background(ResolveBrush("ControlFillColorSecondaryBrush"))
                .WithBorder(ResolveBrush("ItemContainerSelectionVisualBackground"), 2);
        }

        return item;
    }

    private static Element BuildCard(string title, string description, FluentIcons.Common.Symbol icon, Action onClick)
        => Button(
                HStack(
                    12,
                    new XamlHostElement(() => new FluentIcons.WinUI.SymbolIcon { Symbol = icon }, _ => { }),
                    VStack(2,
                        TextBlock(title).FontSize(14).SemiBold(),
                        TextBlock(description).FontSize(12).Opacity(0.7))),
                onClick)
            .AutomationName(title)
            .SubtleButton()
            .HAlign(HorizontalAlignment.Stretch)
            .HorizontalContentAlignment(HorizontalAlignment.Left)
            .Padding(16, 12, 16, 12)
            .CornerRadius(6)
            .Background(ResolveBrush("CardBackgroundFillColorDefaultBrush"));

    private Element BuildOverview(Action<int> openCategory)
    {
        var cards = new List<Element>();
        for (var i = 0; i < _categories.Count; i++)
        {
            var index = i;
            var category = _categories[i];
            cards.Add(BuildCard(category.Title, $"{category.Leaves.Length} 组设置", category.Icon, () => openCategory(index)));
        }

        return ScrollView(VStack(8, [.. cards]))
            .Padding(16, 0, 16, 16)
            .VerticalScrollMode(ScrollingScrollMode.Enabled);
    }

    private Element BuildCategoryContent(SettingCategory category)
        => ScrollView(VStack(8, [.. BuildCategoryItems(category)]))
            .Padding(16, 0, 16, 16)
            .VerticalScrollMode(ScrollingScrollMode.Enabled);

    private List<Element> BuildCategoryItems(SettingCategory category)
    {
        var items = new List<Element>();
        foreach (var leaf in category.Leaves)
        {
            if (leaf.Builder is not null)
            {
                items.Add(leaf.Builder());
            }
            else
            {
                // 还没转成 Reactor 卡片的旧控件：缓存实例，换分类再回来时不重建.
                items.Add(Control(leaf));
            }
        }

        return items;
    }

    private Element Control(SettingLeaf leaf)
        => new XamlHostElement(
                () => GetOrCreateControl(leaf),
                _ => { })
            .WithKey(leaf.Key);

    private FrameworkElement GetOrCreateControl(SettingLeaf leaf)
    {
        if (!_controlCache.TryGetValue(leaf.Key, out var control))
        {
            control = leaf.Factory!();
            _controlCache[leaf.Key] = control;
        }

        return control;
    }

    private static Brush ResolveBrush(string name)
        => Application.Current.Resources.TryGetValue(name, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    /// <summary>子页：对应一个设置控件.</summary>
    private sealed record SettingLeaf(string Key, string Title, string Description, Func<FrameworkElement>? Factory, Func<Element>? Builder = null);

    /// <summary>分类：一组子页.</summary>
    private sealed record SettingCategory(string Key, string Title, FluentIcons.Common.Symbol Icon, SettingLeaf[] Leaves);
}
