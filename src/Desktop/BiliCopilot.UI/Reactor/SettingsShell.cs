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

    /// <summary>已经打开过的叶子页 key（保持常驻挂载，切换只切 Visibility）.</summary>
    private readonly HashSet<string> _openedLeaves = new(StringComparer.Ordinal);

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
            new("appearance", "外观与布局", FluentIcons.Common.Symbol.Color,
                [
                    new("settings-theme", "主题与背景", "应用主题与亚克力背景", null, () => SettingsCards.ThemePage(_viewModel)),
                    new("settings-layout", "动态卡片布局", "动态视频卡片密度与已看标记", null, () => SettingsCards.LayoutPage(_viewModel)),
                    new("settings-scroll", "滚动", "列表滚动加速", null, () => SettingsCards.ScrollPage(_viewModel)),
                ]),
            new("navigation", "导航与窗口", FluentIcons.Common.Symbol.Window,
                [
                    new("settings-navigation", "导航栏", "侧边导航与顶栏可见项", null, () => SettingsCards.NavigationPage(_viewModel)),
                    new("settings-close-behavior", "关闭行为", "关闭窗口时的行为", null, () => SettingsCards.CloseBehaviorPage(_viewModel)),
                ]),
            new("player", "播放器", FluentIcons.Common.Symbol.Play,
                [
                    new("settings-player-control", "播放控制", "编码偏好、快进快退与倍速", null, () => SettingsCards.PlayerControlPage(_viewModel)),
                    new("settings-player-behavior", "播放行为", "解码、画质与自动连播", null, () => SettingsCards.PlayerBehaviorPage(_viewModel)),
                    new("settings-MpvExtraSettingControl", "MPV 进阶", "渲染设备、音频与缓存参数", () => new MpvExtraSettingControl()),
                    new("settings-screenshot", "截图", "截图目录与截图后行为", null, () => SettingsCards.ScreenshotPage(_viewModel)),
                ]),
            new("network", "网络与画质", FluentIcons.Common.Symbol.Globe,
                [
                    new("settings-quality-unlock", "画质解锁", "画质偏好与解锁服务器", null, () => SettingsCards.QualityUnlockPage(_viewModel)),
                    new("settings-ProxySettingControl", "播放代理与加速", "代理、CDN 替换与预取", () => new ProxySettingControl()),
                ]),
            new("automation", "自动化", FluentIcons.Common.Symbol.History,
                [
                    new("settings-AdSkipSettingControl", "空降助手", "跳过片头、弹幕跳转与广告分析", () => new AdSkipSettingControl()),
                ]),
            new("storage", "下载与缓存", FluentIcons.Common.Symbol.ArrowDownload,
                [
                    new("settings-download", "下载", "下载目录、弹幕与外部下载器", null, () => SettingsCards.DownloadPage(_viewModel)),
                    new("settings-cache", "缓存", "图像缓存", null, () => SettingsCards.CachePage(_viewModel)),
                ]),
            new("notify", "通知与搜索", FluentIcons.Common.Symbol.Alert,
                [
                    new("settings-NotificationSettingControl", "通知", "动态、直播、回复与后台通知", () => new NotificationSettingControl()),
                    new("settings-search", "搜索", "搜索页推荐显示", null, () => SettingsCards.SearchPage(_viewModel)),
                ]),
            new("ai", "AI 平台", FluentIcons.Common.Symbol.BotSparkle,
                [
                    new("settings-ai-response", "AI 响应", "流式响应开关", null, () => SettingsCards.AiResponsePage(_viewModel)),
                    new("settings-prompt-template", "提示词模板", "自定义各场景提示词", null, () => SettingsCards.PromptTemplatePage(_viewModel)),
                ]),
            new("system", "系统与关于", FluentIcons.Common.Symbol.Info,
                [
                    new("settings-LoggerSettingControl", "日志", "日志模块与日志级别", () => new LoggerSettingControl()),
                    new("settings-invalid-favorite", "失效收藏恢复", "恢复失效的收藏视频", null, () => SettingsCards.InvalidFavoriteRestorePage(_viewModel)),
                    new("settings-AboutSettingControl", "关于", "版本与项目信息", () => new AboutSettingControl()),
                ]),
        ];
    }

    /// <inheritdoc/>
    public override Element Render()
    {
        var (sectionIndex, setSectionIndex) = UseState(-1);
        var (leafIndex, setLeafIndex) = UseState(-1);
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

        // 面包屑点击：把 setter 存到字段里（点击回调在 Render 之外执行）.
        _crumbClicked = index =>
        {
            if (index <= 0)
            {
                setSectionIndex(-1);
                setLeafIndex(-1);
            }
            else if (index == 1)
            {
                setLeafIndex(-1);
            }
        };

        var currentCategory = sectionIndex >= 0 && sectionIndex < _categories.Count ? _categories[sectionIndex] : null;
        var currentLeaf = currentCategory is not null && leafIndex >= 0 && leafIndex < currentCategory.Leaves.Length
            ? currentCategory.Leaves[leafIndex]
            : null;

        var crumbs = currentLeaf is not null
            ? new[] { "设置", currentCategory!.Title, currentLeaf.Title }
            : currentCategory is not null
                ? new[] { "设置", currentCategory.Title }
                : new[] { "设置" };
        _crumbCount = crumbs.Length;

        if (currentLeaf is not null)
        {
            _openedLeaves.Add(currentLeaf.Key);
        }

        var breadcrumb = BuildBreadcrumb(crumbs);

        // 左侧分类栏（首页 + 各分类）.
        var navItems = new List<Element>
        {
            BuildNavItem("首页", FluentIcons.Common.Symbol.Home, sectionIndex < 0, () => { setSectionIndex(-1); setLeafIndex(-1); }),
        };
        for (var i = 0; i < _categories.Count; i++)
        {
            var index = i;
            navItems.Add(BuildNavItem(_categories[i].Title, _categories[i].Icon, sectionIndex == i,
                () => { setSectionIndex(index); setLeafIndex(-1); }));
        }

        var nav = ScrollView(VStack(8, [.. navItems]).Padding(8, 0, 8, 8))
            .VerticalScrollMode(ScrollingScrollMode.Enabled);

        // 右侧内容：叶子控件宿主常驻（只切 Visibility），首页/分类页按需另建.
        var contentChildren = new List<Element>
        {
            BuildLeavesHost(currentLeaf),
        };
        if (currentLeaf is null)
        {
            contentChildren.Add(currentCategory is null
                ? BuildOverview(i => { setSectionIndex(i); setLeafIndex(-1); })
                : BuildCategoryPage(currentCategory, setLeafIndex));
        }

        var content = Grid(
            columns: [GridSize.Star()],
            rows: [GridSize.Star()],
            [.. contentChildren]);

        var body = Grid(
            columns: [GridSize.Px(228), GridSize.Star()],
            rows: [GridSize.Star()],
            nav.Grid(row: 0, column: 0),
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
            item = item.Background(ResolveBrush("ControlFillColorSecondaryBrush"));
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

    private static Element BuildCategoryPage(SettingCategory category, Action<int> openLeaf)
    {
        var cards = new List<Element>();
        for (var i = 0; i < category.Leaves.Length; i++)
        {
            var index = i;
            var leaf = category.Leaves[i];
            cards.Add(BuildCard(leaf.Title, leaf.Description, category.Icon, () => openLeaf(index)));
        }

        return ScrollView(VStack(8, [.. cards]))
            .Padding(16, 0, 16, 16)
            .VerticalScrollMode(ScrollingScrollMode.Enabled);
    }

    private Element BuildLeavesHost(SettingLeaf? currentLeaf)
    {
        var cells = new List<Element>();
        foreach (var category in _categories)
        {
            foreach (var leaf in category.Leaves)
            {
                if (!_openedLeaves.Contains(leaf.Key))
                {
                    continue;
                }

                var isVisible = currentLeaf is not null && string.Equals(leaf.Key, currentLeaf.Key, StringComparison.Ordinal);
                cells.Add(ScrollView(leaf.Builder is not null ? leaf.Builder() : Control(leaf))
                    .Padding(16, 0, 16, 16)
                    .VerticalScrollMode(ScrollingScrollMode.Enabled)
                    .IsVisible(isVisible));
            }
        }

        return Grid(
            columns: [GridSize.Star()],
            rows: [GridSize.Star()],
            [.. cells]);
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
