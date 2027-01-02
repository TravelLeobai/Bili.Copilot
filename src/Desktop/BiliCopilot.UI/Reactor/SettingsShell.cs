// Copyright (c) Bili Copilot. All rights reserved.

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
/// 设置页使用两级导航，分类与搜索共用 Reactor 设置卡片。
/// </summary>
public sealed class SettingsShell : ReactiveComponentBase
{
    private readonly List<SettingCategory> _categories;
    private readonly SettingsPageViewModel _viewModel;

    /// <summary>
    /// 侧栏导航条目（首页 + 各分类）。构造后不再变化，供 UseMemoCellsByKey 按 Key 复用行元素.
    /// CategoryIndex 为 -1 表示首页.
    /// </summary>
    private readonly NavEntry[] _navEntries;

    private BreadcrumbBar? _breadcrumb;
    private int _crumbCount;
    private Action<int>? _crumbClicked;
    private bool _summariesReady;
    private Button? _searchIconButton;
    private AnimatedIcon? _searchAnimatedIcon;
    private readonly Dictionary<string, Grid> _stickyCategoryViews = new();
    private static readonly Microsoft.UI.Xaml.Controls.AnimatedVisuals.AnimatedFindVisualSource FindVisualSource = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsShell"/> class.
    /// </summary>
    /// <param name="viewModel">设置页视图模型.</param>
    public SettingsShell(SettingsPageViewModel viewModel)
    {
        _viewModel = viewModel;
        var themeLeaf = new SettingLeaf("settings-theme", "主题与背景", "应用主题、亚克力背景与搜索页背景", () => SettingsCards.ThemePage(_viewModel));
        var fontLeaf = new SettingLeaf("settings-font", "字体", "界面拉丁字族与中文字体", () => SettingsCards.FontPage(_viewModel));
        var layoutLeaf = new SettingLeaf("settings-layout", "动态卡片布局", "动态视频卡片密度与已看标记", () => SettingsCards.LayoutPage(_viewModel));
        var searchLeaf = new SettingLeaf("settings-search", "搜索", "搜索页推荐显示", () => SettingsCards.SearchPage(_viewModel));
        var scrollLeaf = new SettingLeaf("settings-scroll", "滚动", "列表滚动加速", () => SettingsCards.ScrollPage(_viewModel));
        var navigationLeaf = new SettingLeaf("settings-navigation", "导航栏", "侧边导航与顶栏可见项", () => SettingsCards.NavigationPage(_viewModel));
        var closeBehaviorLeaf = new SettingLeaf("settings-close-behavior", "关闭行为", "关闭窗口时的行为", () => SettingsCards.CloseBehaviorPage(_viewModel));
        var screenshotLeaf = new SettingLeaf("settings-screenshot", "截图", "截图目录与截图后行为", () => SettingsCards.ScreenshotPage(_viewModel));
        var downloadLeaf = new SettingLeaf("settings-download", "下载", "下载目录、弹幕与外部下载器", () => SettingsCards.DownloadPage(_viewModel));
        var cacheLeaf = new SettingLeaf("settings-cache", "缓存", "图像缓存", () => SettingsCards.CachePage(_viewModel));
        var loggerLeaf = new SettingLeaf("settings-logger", "日志", "日志模块与日志级别", () => SettingsCards.LoggerPage(_viewModel));
        var invalidFavoriteLeaf = new SettingLeaf("settings-invalid-favorite", "失效收藏恢复", "恢复失效的收藏视频", () => SettingsCards.InvalidFavoriteRestorePage(_viewModel));
        var notificationLeaf = new SettingLeaf("settings-notification", "通知", "动态、直播、回复与后台通知", () => SettingsCards.NotificationPage(_viewModel));
        var playerControlLeaf = new SettingLeaf("settings-player-control", "播放控制", "编码偏好、快进快退与倍速", () => SettingsCards.PlayerControlPage(_viewModel));
        var audioLeaf = new SettingLeaf("settings-audio", "音频", "音频独占、声道布局与最大音量", () => SettingsCards.AudioPage(_viewModel));
        var playbackBehaviorLeaf = new SettingLeaf("settings-player-behavior", "播放行为", "窗口与连播、播放源与过滤", () => SettingsCards.PlayerBehaviorPage(_viewModel));
        var decodeRenderLeaf = new SettingLeaf("settings-decode-render", "解码与渲染", "解码方式、MPV 配置与显卡选择", () => SettingsCards.DecodeRenderPage(_viewModel));
        var frameInterpolationLeaf = new SettingLeaf("settings-frame-interpolation", "帧插值（补帧）", "模式、倍数、模型与 GPU", () => SettingsCards.FrameInterpolationPage(_viewModel));
        var danmakuLeaf = new SettingLeaf("settings-danmaku", "弹幕", "显示样式、合并、账号屏蔽规则与直播过滤", () => SettingsCards.DanmakuPage(_viewModel));
        var subtitleLeaf = new SettingLeaf("settings-subtitle", "字幕", "默认开关、AI 字幕过滤与字体字号", () => SettingsCards.SubtitlePage(_viewModel));
        var proxyServerLeaf = new SettingLeaf("settings-proxy", "播放代理", "启用播放代理与解析服务器", () => SettingsCards.ProxyServerPage(_viewModel));
        var qualityUnlockLeaf = new SettingLeaf("settings-quality-unlock", "画质解锁", "画质偏好与解锁服务器", () => SettingsCards.QualityUnlockPage(_viewModel));
        var cdnLeaf = new SettingLeaf("settings-cdn", "CDN 加速", "CDN 替换与节点选择", () => SettingsCards.CdnPage(_viewModel));
        var prefetchLeaf = new SettingLeaf("settings-prefetch", "媒体预取", "字节缓存代理与主动预取", () => SettingsCards.PrefetchPage(_viewModel));
        var sponsorLeaf = new SettingLeaf("settings-sponsor", "空降助手", "SponsorBlock 赞助、片头片尾跳过", () => SettingsCards.SponsorBlockPage(_viewModel));
        var danmakuJumpLeaf = new SettingLeaf("settings-danmaku-jump", "弹幕空降", "弹幕时间戳识别与跳转", () => SettingsCards.DanmakuJumpPage(_viewModel));
        var aiProviderLeaf = new SettingLeaf("settings-ai-provider", "AI 接口与余额", "提供商余额查询、接口地址、密钥与模型配置", () => SettingsCards.AiProviderPage(_viewModel));
        var aiAdLeaf = new SettingLeaf("settings-ai-ad", "AI 广告与兴趣", "AI 广告识别、音频转写、搜索关键词过滤与推荐、AI 评分参考字幕、视频类型与兴趣反馈", () => SettingsCards.AiAdPage(_viewModel));
        var aiCommentFilterLeaf = new SettingLeaf("settings-ai-comment-filter", "AI 评论过滤", "正则与 AI 识别并屏蔽低质量评论", () => SettingsCards.AiCommentFilterPage(_viewModel));
        var aiVideoFilterLeaf = new SettingLeaf("settings-ai-video-filter", "AI 推荐过滤", "本地规则与 AI 屏蔽推荐视频和综合动态", () => SettingsCards.AiVideoFilterPage(_viewModel));
        var adCloudLeaf = new SettingLeaf("settings-ad-cloud", "云端广告数据", "社区云端广告片段数据库", () => SettingsCards.AdCloudInterestPage(_viewModel));
        var aboutLeaf = new SettingLeaf("settings-about", "关于", "版本与项目信息", () => SettingsCards.AboutPage(_viewModel));
        _categories =
        [
            new("appearance", "界面与页面", FluentIcons.Common.Symbol.Color,
                [themeLeaf, fontLeaf, layoutLeaf, searchLeaf],
                [
                    new("appearance-theme", "主题与背景", "影响主窗口与搜索首页的外观及背景", [themeLeaf]),
                    new("appearance-font", "字体", "影响全局界面、评论、文章、弹幕与字幕的字体", [fontLeaf]),
                    new("appearance-layout", "动态卡片布局", "影响动态页视频卡片密度与已看标记", [layoutLeaf]),
                    new("appearance-search", "搜索", "影响搜索页的推荐内容显示", [searchLeaf]),
                ]),
            new("window", "窗口与导航", FluentIcons.Common.Symbol.Navigation,
                [navigationLeaf, scrollLeaf, closeBehaviorLeaf],
                [
                    new("window-navigation", "导航栏", "影响侧边栏与顶栏可见入口", [navigationLeaf]),
                    new("window-scroll", "滚动", "影响列表滚动加速", [scrollLeaf]),
                    new("window-close", "关闭行为", "影响关闭主窗口时的行为", [closeBehaviorLeaf]),
                ]),
            new("output", "截图与下载", FluentIcons.Common.Symbol.Screenshot,
                [screenshotLeaf, downloadLeaf],
                [
                    new("output-screenshot", "截图", "影响截图保存目录与截图后的处理", [screenshotLeaf]),
                    new("output-download", "下载", "影响下载目录、弹幕与外部下载器", [downloadLeaf]),
                ]),
            new("maintenance", "缓存与维护", FluentIcons.Common.Symbol.Image,
                [cacheLeaf, loggerLeaf, invalidFavoriteLeaf],
                [
                    new("maintenance-cache", "图像缓存", "影响图片缓存占用与清理", [cacheLeaf]),
                    new("maintenance-log", "日志", "影响日志模块与日志级别", [loggerLeaf]),
                    new("maintenance-favorite", "失效收藏恢复", "影响失效收藏视频的恢复开关", [invalidFavoriteLeaf]),
                ]),
            new("notification", "通知", FluentIcons.Common.Symbol.Alert, [notificationLeaf]),
            new("player-control", "播放控制与音频", FluentIcons.Common.Symbol.VideoClip,
                [playerControlLeaf, audioLeaf],
                [
                    new("player-control-basic", "播放控制", "影响编码偏好、快进快退与倍速", [playerControlLeaf]),
                    new("player-control-audio", "音频", "影响 mpv 音频独占、声道布局与最大音量", [audioLeaf]),
                ]),
            new("player-behavior", "播放行为", FluentIcons.Common.Symbol.EyeOff, [playbackBehaviorLeaf]),
            new("decode-render", "解码与渲染", FluentIcons.Common.Symbol.Video,
                [decodeRenderLeaf, frameInterpolationLeaf],
                [
                    new("decode-render-basic", "解码与渲染", "影响解码方式、MPV 配置与显卡选择", [decodeRenderLeaf]),
                    new("decode-render-rife", "帧插值（补帧）", "影响补帧模式、倍数、模型与预处理分辨率", [frameInterpolationLeaf]),
                ]),
            new("danmaku-subtitle", "弹幕与字幕", FluentIcons.Common.Symbol.Chat,
                [danmakuLeaf, subtitleLeaf],
                [
                    new("danmaku-subtitle-danmaku", "弹幕", "影响弹幕样式、合并规则、账号屏蔽同步与直播过滤", [danmakuLeaf]),
                    new("danmaku-subtitle-subtitle", "字幕", "影响默认字幕开关、AI 字幕过滤与字号字体", [subtitleLeaf]),
                ]),
            new("proxy-unlock", "播放代理与解锁", FluentIcons.Common.Symbol.Globe,
                [qualityUnlockLeaf, proxyServerLeaf],
                [
                    new("proxy-unlock-quality", "画质解锁", "影响画质解锁偏好与解析服务器", [qualityUnlockLeaf]),
                    new("proxy-unlock-proxy", "播放代理", "影响港澳台等区域内容的取流地址", [proxyServerLeaf]),
                ]),
            new("cdn", "CDN 加速", FluentIcons.Common.Symbol.Globe, [cdnLeaf]),
            new("prefetch", "媒体预取", FluentIcons.Common.Symbol.ArrowDownload, [prefetchLeaf]),
            new("sponsor", "空降与广告", FluentIcons.Common.Symbol.History,
                [sponsorLeaf, danmakuJumpLeaf, adCloudLeaf],
                [
                    new("sponsor-block", "空降助手", "SponsorBlock 赞助、片头片尾跳过与节点测速", [sponsorLeaf]),
                    new("sponsor-danmaku-jump", "弹幕空降", "弹幕时间戳识别与跳转细项设置", [danmakuJumpLeaf]),
                    new("sponsor-ad-cloud", "云端广告数据", "从社区云端数据库拉取已标注的广告片段", [adCloudLeaf]),
                ]),
            new("ai", "AI 功能", FluentIcons.Common.Symbol.Sparkle,
                [aiProviderLeaf, aiAdLeaf, aiCommentFilterLeaf, aiVideoFilterLeaf],
                [
                    new("ai-provider", "接口与余额", "统一配置 AI 提供商并在顶部查看剩余余额", [aiProviderLeaf]),
                    new("ai-ad", "广告与兴趣", "AI 广告识别、口播音频分析与观看兴趣排序", [aiAdLeaf]),
                    new("ai-comment-filter", "低质量评论过滤", "内置/自定义正则与 AI 语义过滤低质评论", [aiCommentFilterLeaf]),
                    new("ai-video-filter", "视频推荐过滤", "本地黑白名单、缓存与自动 AI 过滤推荐视频", [aiVideoFilterLeaf]),
                ]),
            new("about", "关于", FluentIcons.Common.Symbol.Info, [aboutLeaf]),
        ];
        _navEntries =
        [
            new NavEntry("home", "首页", FluentIcons.Common.Symbol.Home, -1),
            .. _categories.Select((category, index) => new NavEntry(category.Key, category.Title, category.Icon, index)),
        ];
    }

    /// <inheritdoc/>
    public override Element Render()
    {
        var (sectionIndex, setSectionIndex) = UseState(-1);
        var (query, setQuery) = UseState(string.Empty);
        var (tick, setTick) = UseState(0);
        var (bodyFamily, smallFamily, displayFamily) = UseUiFonts();
        var fontSet = UseMemo(
            () => new ReactorFontSet(bodyFamily, smallFamily, displayFamily),
            bodyFamily,
            smallFamily,
            displayFamily);

        // Reactor 版卡片的可见性/选项依赖 VM 属性（比如画质解锁开着时隐藏「画质偏好」），
        // VM 一改就整页重渲染一次（设置页属性都是低频，不做白名单）.
        UseEffect(
            () =>
            {
                var revision = tick;
                void OnVmChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
                    => setTick(System.Threading.Interlocked.Increment(ref revision));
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
        // 只在切换分类时更新导航数据，搜索输入不重置面包屑。
        var crumbs = UseMemo(
            () => currentCategory is null ? new[] { "设置" } : new[] { "设置", currentCategory.Title },
            sectionIndex);
        _crumbCount = crumbs.Length;

        var breadcrumb = BuildBreadcrumb(crumbs);

        // 主题变量进 Memo 依赖：切换应用主题时重建，平常（比如搜索框每敲一个字）复用元素.
        var colorScheme = UseColorScheme();

        // 左侧分类栏（搜索框 + 首页 + 各分类），搜索框固定在顶部、不随列表滚动.
        // UseMemoCellsByKey：行元素按业务 key 缓存，行的「选中态」放进条目值里参与等值比较，
        // 选中变化只重建「旧选中 + 新选中」两行；搜索输入触发的重渲染则一行都不重建.
        // 点击回调里的 setQuery / setSectionIndex 是 UseState 的稳定 setter，复用旧行不会点到旧状态.
        var navStates = _navEntries
            .Select(entry => new NavItemState(
                entry,
                sectionIndex == entry.CategoryIndex,
                fontSet,
                setQuery,
                setSectionIndex))
            .ToList();
        var navCells = this.UseMemoCellsByKey(navStates, static state => state.Entry.Key, BuildNavCell, colorScheme);

        var nav = ScrollView(VStack(8, navCells).Padding(0, 0, 0, 8))
            .VerticalScrollMode(ScrollingScrollMode.Enabled);

        var searchInput = TextBox(query, q => setQuery(q ?? string.Empty), placeholderText: "搜索设置")
            .Padding(12, 3, 32, 3)
            .MinHeight(32)
            .AutomationName("搜索设置");
        var searchIconElement = new XamlHostElement(
            () =>
            {
                if (_searchIconButton is null)
                {
                    _searchAnimatedIcon = new AnimatedIcon
                    {
                        Width = 14,
                        Height = 14,
                        Source = FindVisualSource,
                        FallbackIconSource = new SymbolIconSource { Symbol = Symbol.Find },
                    };
                    _searchIconButton = new Button
                    {
                        Width = 28,
                        Height = 28,
                        MinWidth = 0,
                        MinHeight = 0,
                        Padding = new Thickness(0),
                        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                        BorderThickness = new Thickness(0),
                        Content = _searchAnimatedIcon,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 2, 0),
                    };
                    BiliCopilot.UI.Extensions.AnimatedIconHelper.Attach(_searchIconButton, _searchAnimatedIcon);
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_searchIconButton, "搜索设置");
                }

                return _searchIconButton;
            },
            _ => { }).WithKey("settings-search-animated-icon");
        var searchBox = Grid(
            columns: [GridSize.Star()],
            rows: [GridSize.Auto],
            searchInput.Grid(row: 0),
            searchIconElement.IsVisible(query.Length == 0).Grid(row: 0))
            .Margin(0, 4, 0, 10);
        var sidebar = Grid(
            columns: [GridSize.Star()],
            rows: [GridSize.Auto, GridSize.Star()],
            searchBox.Grid(row: 0),
            nav.Grid(row: 1))
            .Margin(8, 0, 8, 0);

        var filter = query.Trim();

        // 设置页 VM 首次初始化是异步的：集合字段就绪前 LayoutPage/PlayerControlPage 等会取不到值，
        // 所以标题采集放在 Render 里；VM 属性变化会触发重渲染，直到所有分类都采到设置项为止.
        if (!_summariesReady)
        {
            RefreshCategorySummaries();
            _summariesReady = _categories.All(static category => category.Items.Length > 0);
        }

        // 首页卡片同样按分类 Key 复用元素（hook 必须无条件调用，保持在 Render 里的固定顺序）.
        var overviewStates = _categories
            .Select((category, index) => new OverviewCardState(category, index, fontSet, setSectionIndex))
            .ToList();
        var overviewCards = this.UseMemoCellsByKey(
            overviewStates,
            static state => state.Category.Key + "|" + BuildCategorySummary(state.Category),
            BuildOverviewCell,
            colorScheme);
        Element content;
        if (filter.Length > 0)
        {
            var allItems = new List<Element>();
            foreach (var category in _categories)
            {
                if (category.Key == "about")
                {
                    continue;
                }

                foreach (var leaf in category.Leaves)
                {
                    if (SettingsCards.SearchPageCards(filter, leaf.Builder) is { } matches)
                    {
                        allItems.Add(matches.WithKey("search-" + leaf.Key));
                    }
                }
            }

            if (allItems.Count == 0)
            {
                allItems.Add(TextBlock("没有找到匹配的设置").Opacity(0.7).Margin(0, 12, 0, 0));
            }

            content = ScrollView(VStack(0, [.. allItems]))
                .Padding(16, 0, 16, 16)
                .VerticalScrollMode(ScrollingScrollMode.Enabled);
        }
        else
        {
            content = currentCategory is null
                ? BuildOverview(overviewCards)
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
            body.Grid(row: 1))
            .Provide(ReactorFontContext.UiFonts, fontSet);
    }

    private Element BuildBreadcrumb(IReadOnlyList<string> crumbs)
    {
        if (_breadcrumb is null)
        {
            var bar = new BreadcrumbBar
            {
                Height = 40,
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
        if (!ReferenceEquals(_breadcrumb.ItemsSource, crumbs))
        {
            _breadcrumb.ItemsSource = crumbs;
        }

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

    // 用静态方法组当 UseMemoCellsByKey 的 builder（而非 lambda）：
    // 闭包捕获全部经由条目状态传入，REACTOR_HOOKS_007 才能确认依赖齐全.
    private static Element BuildNavCell(NavItemState state, int _)
        => BuildNavItem(state.Entry.Title, state.Entry.Icon, state.IsSelected, state.Fonts, () =>
            {
                state.SetQuery(string.Empty);
                state.SetSectionIndex(state.Entry.CategoryIndex);
            })
            .WithKey("nav-" + state.Entry.Key);

    private static Element BuildOverviewCell(OverviewCardState state, int _)
        => BuildCard(state.Category.Title, BuildCategorySummary(state.Category), state.Category.Icon, state.Fonts,
                () => state.SetSectionIndex(state.Index))
            .WithKey(state.Category.Key);

    private void RefreshCategorySummaries()
    {
        foreach (var category in _categories)
        {
            string[] titles = [];
            foreach (var leaf in category.Leaves)
            {
                titles = [.. titles, .. SettingsCards.CollectPageTitles(leaf.Builder)];
            }

            category.Items = titles.Distinct(StringComparer.Ordinal).ToArray();
        }
    }

    private static string BuildCategorySummary(SettingCategory category)
    {
        var items = category.Items;
        if (items.Length == 0)
        {
            return $"{category.Leaves.Length} 组设置";
        }

        const int MaxItems = 4;
        return items.Length > MaxItems
            ? $"{string.Join("、", items.Take(MaxItems))}等"
            : string.Join("、", items);
    }

    private static Element BuildNavItem(string title, FluentIcons.Common.Symbol icon, bool selected, ReactorFontSet fonts, Action onClick)
    {
        var iconElement = new XamlHostElement(() => new FluentIcons.WinUI.SymbolIcon { Symbol = icon }, _ => { });
        var item = Button(HStack(10, iconElement, TextBlock(title).FontFamily(fonts.Body).FontSize(14)), onClick)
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

    private static Element BuildCard(string title, string description, FluentIcons.Common.Symbol icon, ReactorFontSet fonts, Action onClick)
        => Button(
                HStack(
                    12,
                    new XamlHostElement(() => new FluentIcons.WinUI.SymbolIcon { Symbol = icon }, _ => { }),
                    VStack(2,
                        TextBlock(title).FontFamily(fonts.Body).FontSize(14).SemiBold(),
                        TextBlock(description).FontFamily(fonts.Small).FontSize(12).Opacity(0.7))),
                onClick)
            .AutomationName(title)
            .SubtleButton()
            .HAlign(HorizontalAlignment.Stretch)
            .HorizontalContentAlignment(HorizontalAlignment.Left)
            .Padding(16, 12, 16, 12)
            .CornerRadius(6)
            .Background(ResolveBrush("CardBackgroundFillColorDefaultBrush"));

    private Element BuildOverview(Element[] cards)
        => ScrollView(VStack(8, cards))
            .Padding(16, 0, 16, 16)
            .VerticalScrollMode(ScrollingScrollMode.Enabled);

    private Element BuildCategoryContent(SettingCategory category)
    {
        if (category.Groups is { Length: > 0 } groups)
        {
            return new XamlHostElement(() => GetOrCreateStickyCategoryView(category, groups), _ => { })
                .WithKey("category-sticky-" + category.Key);
        }

        return ScrollView(VStack(8, BuildCategoryItems(category)))
            .Padding(16, 0, 16, 16)
            .VerticalScrollMode(ScrollingScrollMode.Enabled);
    }

    private Grid GetOrCreateStickyCategoryView(SettingCategory category, SettingGroup[] groups)
    {
        if (_stickyCategoryViews.TryGetValue(category.Key, out var cached))
        {
            return cached;
        }

        var root = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };

        var contentStack = new StackPanel
        {
            Spacing = 14,
            Padding = new Thickness(16, 0, 16, 16),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var groupHeaders = new List<(SettingGroup Group, FrameworkElement Section)>(groups.Length);
        foreach (var group in groups)
        {
            var section = new StackPanel
            {
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };

            var headerText = new StackPanel { Spacing = 1 };
            headerText.Children.Add(new TextBlock
            {
                Text = group.Title,
                FontFamily = new FontFamily(BiliCopilot.UI.Services.UiFontService.CurrentFamilyString),
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            });
            headerText.Children.Add(new TextBlock
            {
                Text = group.Description,
                FontFamily = new FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString()),
                FontSize = 11,
                Opacity = 0.65,
                TextWrapping = TextWrapping.Wrap,
            });
            section.Children.Add(headerText);

            var groupHost = new ReactorHostControl
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            groupHost.Mount(new SettingsGroupHostComponent(group, _viewModel));
            section.Children.Add(groupHost);

            groupHeaders.Add((group, section));
            contentStack.Children.Add(section);
        }

        var scrollViewer = new ScrollViewer
        {
            Content = contentStack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Enabled,
            HorizontalScrollMode = ScrollMode.Disabled,
        };

        var stickyTitle = new TextBlock
        {
            Text = groups[0].Title,
            FontFamily = new FontFamily(BiliCopilot.UI.Services.UiFontService.CurrentFamilyString),
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        };
        var stickyDesc = new TextBlock
        {
            Text = groups[0].Description,
            FontFamily = new FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString()),
            FontSize = 11,
            Opacity = 0.65,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var stickyStack = new StackPanel { Spacing = 1 };
        stickyStack.Children.Add(stickyTitle);
        stickyStack.Children.Add(stickyDesc);

        var stickyHeader = new Border
        {
            Child = stickyStack,
            Padding = new Thickness(16, 8, 16, 8),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = ResolveBrush("LayerOnMicaBaseAltFillColorDefaultBrush"),
            BorderBrush = ResolveBrush("DividerStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };

        void UpdateStickyHeader()
        {
            var offset = scrollViewer.VerticalOffset;
            if (offset <= 4 || groupHeaders.Count == 0)
            {
                stickyHeader.Visibility = Visibility.Collapsed;
                return;
            }

            SettingGroup activeGroup = groupHeaders[0].Group;
            foreach (var (group, section) in groupHeaders)
            {
                try
                {
                    var top = section.TransformToVisual(contentStack).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                    if (top <= offset + 4)
                    {
                        activeGroup = group;
                    }
                    else
                    {
                        break;
                    }
                }
                catch
                {
                    break;
                }
            }

            stickyTitle.Text = activeGroup.Title;
            stickyDesc.Text = activeGroup.Description;
            stickyHeader.Visibility = Visibility.Visible;
        }

        scrollViewer.ViewChanged += (_, _) => UpdateStickyHeader();
        scrollViewer.Loaded += (_, _) => UpdateStickyHeader();

        root.Children.Add(scrollViewer);
        root.Children.Add(stickyHeader);

        _stickyCategoryViews[category.Key] = root;
        return root;
    }

    private sealed class SettingsGroupHostComponent : ReactiveComponentBase
    {
        private readonly SettingGroup _group;
        private readonly SettingsPageViewModel _viewModel;

        public SettingsGroupHostComponent(SettingGroup group, SettingsPageViewModel viewModel)
        {
            _group = group;
            _viewModel = viewModel;
        }

        public override Element Render()
        {
            var (tick, setTick) = UseState(0);
            _ = UseColorScheme();
            var (bodyFamily, smallFamily, displayFamily) = UseUiFonts();
            var fontSet = UseMemo(
                () => new ReactorFontSet(bodyFamily, smallFamily, displayFamily),
                bodyFamily,
                smallFamily,
                displayFamily);
            UseEffect(
                () =>
                {
                    var revision = tick;
                    void OnVmChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
                        => setTick(System.Threading.Interlocked.Increment(ref revision));
                    _viewModel.PropertyChanged += OnVmChanged;
                    return () => _viewModel.PropertyChanged -= OnVmChanged;
                },
                Array.Empty<object>());

            var cards = new Element[_group.Leaves.Length];
            for (var i = 0; i < cards.Length; i++)
            {
                var leaf = _group.Leaves[i];
                cards[i] = leaf.Builder().WithKey(leaf.Key);
            }

            // 每个分组挂载在独立 ReactorHostControl 中，在此重新提供字体 Context 供组内卡片共享单一订阅.
            return VStack(8, cards).Provide(ReactorFontContext.UiFonts, fontSet);
        }
    }

    private static Element[] BuildCategoryItems(SettingCategory category)
    {
        var items = new Element[category.Leaves.Length];
        for (var i = 0; i < items.Length; i++)
        {
            var leaf = category.Leaves[i];
            items[i] = leaf.Builder().WithKey(leaf.Key);
        }

        return items;
    }

    private static Brush ResolveBrush(string name)
        => Application.Current.Resources.TryGetValue(name, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    /// <summary>子页：对应一个设置控件.</summary>
    private sealed record SettingLeaf(string Key, string Title, string Description, Func<Element> Builder);

    /// <summary>分类内的小分类：小粗字标题 + 说明 + 这一批设置项.</summary>
    private sealed record SettingGroup(string Key, string Title, string Description, SettingLeaf[] Leaves);

    /// <summary>分类：一组子页.</summary>
    private sealed record SettingCategory(
        string Key,
        string Title,
        FluentIcons.Common.Symbol Icon,
        SettingLeaf[] Leaves,
        SettingGroup[]? Groups = null)
    {
        /// <summary>该分类页里实际出现的设置项标题（首页副标题用）.</summary>
        public string[] Items { get; set; } = [];
    }

    /// <summary>侧栏条目（首页 CategoryIndex = -1）.</summary>
    private sealed record NavEntry(string Key, string Title, FluentIcons.Common.Symbol Icon, int CategoryIndex);

    /// <summary>单次渲染的侧栏行状态：Entry 决定 key，IsSelected 参与值比较，选中变化才重建该行.</summary>
    /// <param name="Entry">导航条目.</param>
    /// <param name="IsSelected">是否选中.</param>
    /// <param name="Fonts">共享字体集合（变更时触发侧栏行重建）.</param>
    /// <param name="SetQuery">UseState 的稳定 setter（跨渲染同一实例，不破坏值相等）.</param>
    /// <param name="SetSectionIndex">UseState 的稳定 setter.</param>
    private sealed record NavItemState(
        NavEntry Entry,
        bool IsSelected,
        ReactorFontSet Fonts,
        Action<string> SetQuery,
        Action<int> SetSectionIndex);

    /// <summary>单次渲染的首页卡片状态（SetSectionIndex 是稳定 setter）.</summary>
    /// <param name="Category">分类.</param>
    /// <param name="Index">分类索引.</param>
    /// <param name="Fonts">共享字体集合（变更时触发卡片重建）.</param>
    /// <param name="SetSectionIndex">打开该分类.</param>
    private sealed record OverviewCardState(SettingCategory Category, int Index, ReactorFontSet Fonts, Action<int> SetSectionIndex);
}

