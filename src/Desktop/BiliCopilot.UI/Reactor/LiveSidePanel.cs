// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Frozen;
using System.Collections.Specialized;
using System.ComponentModel;
using BiliCopilot.UI.Controls;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Live;
using BiliCopilot.UI.ViewModels.Items;
using BiliCopilot.UI.Extensions;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Reactor.Hooks;
using Microsoft.UI.Reactor.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 直播侧栏面板.
/// 骨架与列表用 Reactor 重画，按钮、开关、输入框这些交互控件仍用 XAML 控件承载，
/// 保证手感和图标和外层一致.
/// </summary>
public sealed class LiveSidePanel : Microsoft.UI.Reactor.Core.Component
{
    private ElementRef<ScrollView>? _scrollRef;
    private int _lastLoggedRowCount = -1;
    private int _contextMenuOpenCount;

    // 粉丝团勋章与直播面板文本统一跟随全局自定义字体设置.
    private static string UiFontFamily => BiliCopilot.UI.Services.UiFontService.CurrentFamilyString;
    private static string SmallFontFamily => BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString();
    private static string MedalFontFamily => SmallFontFamily;

    private readonly record struct PantoneColorSet(
        Windows.UI.Color Bg,
        Windows.UI.Color Border,
        Windows.UI.Color Name,
        Windows.UI.Color Level);

    private readonly record struct PantoneMedalTier(
        int MaxLevel,
        PantoneColorSet Light,
        PantoneColorSet Dark);

    private static readonly Lazy<PantoneMedalTier[]> PantoneTiers = new(LoadPantoneTiers);
    private readonly PlayerViewModel _viewModel;
    private int _version;
    private SelectorBar? _tabBar;
    private bool _suppressTabChange;

    // 弹幕攒批用：间隔 250ms 刷一次，比"每条消息整页重建"省一个数量级.
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _versionTimer;
    private bool _versionBumpPending;

    // 会真正影响这个面板的属性（其余一律忽略，尤其是播放位置这类高频属性）.
    // 这份白名单是面板唯一的重渲染来源（Render 里已不再整树订阅），所以面板读到的每个
    // 「会变的标量属性」都必须在这里出现，否则那块 UI 就停在旧值.
    private static readonly FrozenSet<string> PanelProperties = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(PlayerViewModel.LiveTitle),
        nameof(PlayerViewModel.LiveUser),
        nameof(PlayerViewModel.LiveUserAvatarUrl),
        nameof(PlayerViewModel.LiveOnlineText),
        nameof(PlayerViewModel.LiveFansText),
        nameof(PlayerViewModel.LiveUptimeText),
        nameof(PlayerViewModel.LiveDanmakuInput),
        nameof(PlayerViewModel.LiveStatusText),
        nameof(PlayerViewModel.LiveQualityText),
        nameof(PlayerViewModel.LiveLineText),
        nameof(PlayerViewModel.LiveGoldText),
        nameof(PlayerViewModel.LiveSilverText),
        nameof(PlayerViewModel.LivePanelTab),
        nameof(PlayerViewModel.IsLiveUserFollowed),
        nameof(PlayerViewModel.LiveCookieText),
        nameof(PlayerViewModel.LiveRoomIdText),
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="LiveSidePanel"/> class.
    /// </summary>
    public LiveSidePanel(PlayerViewModel viewModel)
    {
        _viewModel = viewModel;


    }

    /// <inheritdoc/>
    public override Element Render()
    {
        // 这里原来写的是 UseObservableTree(_viewModel)：整树订阅 PlayerViewModel 的 PropertyChanged，
        // 于是 PositionText（每秒变）、IsControlsVisible（鼠标每次越区变）都会让整个直播面板
        // ——含弹幕行和输入框宿主——重跑一遍 Render。
        // 下面那个 PanelProperties 白名单本来就是为这个面板挑属性的，两者叠加等于白名单白写；
        // 现在只取实例、不订阅，重渲染一律由白名单里的 setVersion 触发.
        var vm = _viewModel;
        var (version, setVersion) = UseState(0);
        _ = version;

        // 滚动句柄用 UseElementRef：稳定实例跨渲染复用，配合 .Ref(...) 由 reconciler 在挂载/卸载时维护 Current，
        // 不再用 OnUnmountAdd + 字段手工置空（卸载后不留陈旧控件引用）.
        var scrollRef = this.UseElementRef<ScrollView>();
        _scrollRef = scrollRef;

        UseEffect(
            () =>
            {
                // 只对「会影响这个面板」的属性重建.
                // PlayerViewModel 上 PositionText 之类每帧都在变，跟着它整页重建会把
                // 输入框一起重建掉（打字被吞），也是滚动卡顿的主要来源.
                void OnProperty(object? sender, PropertyChangedEventArgs e)
                {
                    if (string.IsNullOrEmpty(e.PropertyName) || PanelProperties.Contains(e.PropertyName))
                    {
                        setVersion(++_version);
                    }
                }

                // 弹幕每秒好几条，逐条整页重建太重：攒一小段再刷一次.
                void OnInteractionChanged(object? sender, NotifyCollectionChangedEventArgs e)
                {
                    ScrollToLatest();
                    ScheduleVersionBump(setVersion);
                }

                void OnRankOrGuardChanged(object? sender, NotifyCollectionChangedEventArgs e)
                    => setVersion(++_version);

                vm.PropertyChanged += OnProperty;
                vm.LiveInteractions.CollectionChanged += OnInteractionChanged;
                vm.LiveRanks.CollectionChanged += OnRankOrGuardChanged;
                vm.LiveGuards.CollectionChanged += OnRankOrGuardChanged;
                return () =>
                {
                    vm.PropertyChanged -= OnProperty;
                    vm.LiveInteractions.CollectionChanged -= OnInteractionChanged;
                    vm.LiveRanks.CollectionChanged -= OnRankOrGuardChanged;
                    vm.LiveGuards.CollectionChanged -= OnRankOrGuardChanged;
                    _versionTimer?.Stop();
                    _versionTimer = null;
                };
            },
            Array.Empty<object>());

        UseEffect(
            () =>
            {
                // 新弹幕进来后滚到底，老弹幕自然往上顶.
                ScrollToLatest();
                return () => { };
            },
            Array.Empty<object>());

        // 主题切换时行的画刷要重解析：UseColorScheme 让组件跟随主题，BuildContent 里的 Memo key 带主题.
        var colorScheme = UseColorScheme();
        // 输入框句柄同样交给 reconciler 维护，不再用字段缓存 TextBox 实例.
        var inputRef = this.UseElementRef<TextBox>();
        var header = BuildHeader(vm);
        var tabs = BuildTabs(vm);
        var list = BuildContent(vm, scrollRef, colorScheme);
        var footer = BuildFooter(vm, inputRef);

        return Grid(
            new[] { GridSize.Star() },
            new[] { GridSize.Auto, GridSize.Auto, GridSize.Star(), GridSize.Auto },
            header.Grid(row: 0),
            tabs.Grid(row: 1),
            list.Grid(row: 2),
            footer.Grid(row: 3));
    }

    private Element BuildHeader(PlayerViewModel vm)
    {
        // 头像地址可能没回来，也可能是 //i0.hdslb.com/... 这种非绝对地址，
        // 直接塞给 Reactor 的 Image 会抛「不是有效的绝对 URI」，统一走兜底.
        var avatar = AvatarOrFallback(vm.LiveUserAvatarUrl, vm.LiveUser?.Name, 40, 16);

        var uiFont = UiFontFamily;
        var smallFont = SmallFontFamily;
        var nameBlock = VStack(
            2,
            TextBlock(vm.LiveUser?.Name ?? "未开播")
                .FontFamily(uiFont)
                .FontSize(14)
                .FontWeight(FontWeights.SemiBold),
            HStack(
                10,
                TextBlock($"在线 {vm.LiveOnlineText}").FontFamily(smallFont).FontSize(11).Opacity(0.7),
                TextBlock($"粉丝 {vm.LiveFansText}").FontFamily(smallFont).FontSize(11).Opacity(0.7),
                TextBlock($"已播 {vm.LiveUptimeText}").FontFamily(smallFont).FontSize(11).Opacity(0.7)));

        // 关注按钮复用视频页 UP 卡片那颗心（UpSectionControl 里的同款）：
        // 已关注是实心 + 着色（B 站粉），未关注是空心灰；放在 UP 信息同一行最右边.
        var followHost = new XamlHostElement(
            () =>
            {
                var icon = new FluentIcons.WinUI.SymbolIcon
                {
                    Symbol = FluentIcons.Common.Symbol.Heart,
                    FontSize = 14,
                    IconVariant = vm.IsLiveUserFollowed
                        ? FluentIcons.Common.IconVariant.Filled
                        : FluentIcons.Common.IconVariant.Regular,
                };
                ApplyFollowColor(icon, vm.IsLiveUserFollowed);
                var button = new Button
                {
                    Content = icon,
                    Padding = new Thickness(8),
                    IsEnabled = vm.LiveUser is not null,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(
                    button,
                    vm.IsLiveUserFollowed ? "已关注" : "关注");
                button.Click += (_, _) => vm.ToggleLiveFollowCommand.Execute(default);
                return button;
            },
            element =>
            {
                var button = (Button)element;
                if (button.Content is FluentIcons.WinUI.SymbolIcon icon)
                {
                    icon.IconVariant = vm.IsLiveUserFollowed
                        ? FluentIcons.Common.IconVariant.Filled
                        : FluentIcons.Common.IconVariant.Regular;
                    ApplyFollowColor(icon, vm.IsLiveUserFollowed);
                }

                button.IsEnabled = vm.LiveUser is not null;
                Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(
                    button,
                    vm.IsLiveUserFollowed ? "已关注" : "关注");
            })
            .WithKey("live-follow");

        // 一行：头像 | 名字与数据 | 关注（靠右）.
        // 原画 / 线路选择挪到播放页右上角顶栏，这里不再放.
        return Grid(
            new[] { GridSize.Auto, GridSize.Star(), GridSize.Auto },
            new[] { GridSize.Auto },
            avatar.Grid(row: 0, column: 0),
            nameBlock.Grid(row: 0, column: 1).Margin(10, 0, 8, 0),
            followHost.Grid(row: 0, column: 2).HAlign(HorizontalAlignment.Right))
            .Padding(12, 10, 12, 8);
    }

    /// <summary>
    /// 互动 / 榜单 / 大航海，用 SelectorBar，和动态页顶栏的「视频 / 综合」同一种样式.
    /// </summary>
    private Element BuildTabs(PlayerViewModel vm)
    {
        var selectorHost = new XamlHostElement(
            () => CreateTabSelector(vm),
            _ => SyncTabSelection(vm))
            .VAlign(VerticalAlignment.Center);

        // 刷新按钮已经挪到面板顶栏（和关闭按钮同一行），这里只留选项卡.
        return Grid(
            new[] { GridSize.Star() },
            new[] { GridSize.Auto },
            selectorHost.Grid(row: 0, column: 0))
            .Padding(12, 0, 12, 8);
    }
    private SelectorBar CreateTabSelector(PlayerViewModel vm)
    {
        if (_tabBar is not null)
        {
            return _tabBar;
        }

        var uiFont = new FontFamily(UiFontFamily);
        var bar = new SelectorBar
        {
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = uiFont,
        };
        foreach (var title in new[] { "互动", "榜单", "大航海" })
        {
            bar.Items.Add(new SelectorBarItem { Text = title, FontFamily = uiFont });
        }

        bar.SelectionChanged += (sender, _) =>
        {
            if (_suppressTabChange || sender is not SelectorBar selector)
            {
                return;
            }

            var index = selector.Items.IndexOf(selector.SelectedItem);
            if (index >= 0)
            {
                vm.SwitchLiveTabCommand.Execute(index);
            }
        };

        _tabBar = bar;
        return bar;
    }

    private void SyncTabSelection(PlayerViewModel vm)
    {
        if (_tabBar is null || !_tabBar.Items.Any())
        {
            return;
        }

        var target = _tabBar.Items[Math.Clamp(vm.LivePanelTab, 0, _tabBar.Items.Count - 1)];
        if (ReferenceEquals(_tabBar.SelectedItem, target))
        {
            return;
        }

        _suppressTabChange = true;
        _tabBar.SelectedItem = target;
        _suppressTabChange = false;
    }

    private void ScheduleVersionBump(Action<int> setVersion)
    {
        if (_versionBumpPending)
        {
            return;
        }

        _versionBumpPending = true;
        if (_versionTimer is null)
        {
            _versionTimer = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
            _versionTimer.Interval = TimeSpan.FromMilliseconds(250);
            _versionTimer.IsRepeating = false;
            _versionTimer.Tick += (_, _) =>
            {
                _versionBumpPending = false;
                setVersion(++_version);
            };
        }

        _versionTimer.Start();
    }

    /// <summary>
    /// 行构建器：三条选项卡的条目类型不同（榜单 / 大航海 / 互动），统一装箱成 object 后分派.
    /// </summary>
    private static Element BuildLiveCell(object item, int _, bool isDark) => item switch
    {
        LiveRankItemViewModel rank => BuildRankRow(rank),
        LiveGuardItemViewModel guard => BuildGuardRow(guard),
        LiveInteractionViewModel interaction => BuildInteractionRow(interaction, isDark),
        _ => TextBlock(string.Empty),
    };

    /// <summary>
    /// ItemsRepeater 的 key 投影（字符串）：沿用各行元素原来的业务 key，保证同一行跨渲染/回收是同一身份.
    /// </summary>
    private static string LiveItemKey(object item) => item switch
    {
        LiveRankItemViewModel rank => "live-rank-" + rank.Rank,
        LiveGuardItemViewModel guard => "live-guard-" + guard.UserName,
        LiveInteractionViewModel interaction => "live-msg-" + interaction.Id,
        _ => string.Empty,
    };

    private Element BuildContent(PlayerViewModel vm, ElementRef<ScrollView> scrollRef, object colorScheme)
    {
        var isDark = colorScheme is ColorScheme scheme && scheme == ColorScheme.Dark;
        var items = SnapshotLiveItems(vm);

        // ItemsRepeater 把行的大规模实例化交给 WinUI 虚拟化（只 realize 视口内行），
        // 外层 ScrollView 保持原来的滚动/到底行为不变；每行再包 Memo(key, factory)：
        // 容器回收时同一 key 直接复用上次构建的元素，跳过整行重建（VirtualList/LazyVStack 同款 keyed row cache）.
        // key 含主题：换主题时 key 全变，行按新主题重建.
        Element content = items.Length > 0
            ? Border(Microsoft.UI.Reactor.Factories.ItemsRepeater(
                    items,
                    LiveItemKey,
                    (item, index) => Memo((LiveItemKey(item), colorScheme), () => BuildLiveCell(item, index, isDark))))
                .Padding(12, 0, 12, 8)
            : BiliCopilot.UI.Controls.EmptyStateThemeHelper.BuildReactorCard(
                    vm.LivePanelTab switch
                    {
                        1 => "还没有榜单数据",
                        2 => "还没有大航海数据",
                        _ => "等一条弹幕…",
                    },
                    $"live-tab-{vm.LivePanelTab}")
                .Margin(12, 24, 12, 8);

        // 列表条数只在变化时记一条（全量打日志会淹掉文件）；行现在是按需 realize，不再有「整列重建毫秒」.
        if (items.Length != _lastLoggedRowCount)
        {
            _lastLoggedRowCount = items.Length;
            Serilog.Log.Information(
                "计时[{Group}] 直播弹幕列表：{Tab} 页 {Count} 条（ItemsRepeater 虚拟化）",
                App.DeferContextFlyoutEnabled ? "defer" : "baseline",
                vm.LivePanelTab,
                items.Length);
        }

        var list = ScrollView(content)
            .Padding(0)
            .VerticalScrollMode(ScrollingScrollMode.Enabled)
            .Ref(scrollRef)
            .OnMountAdd(element =>
            {
                // 首次挂载时 ref 可能还没写入，直接拿本次挂载的元素滚到底；之后的更新都走 ElementRef.Current.
                if (element is ScrollView scroll)
                {
                    ScrollToLatest(scroll);
                }
            });

        return list;
    }

    /// <summary>
    /// 把当前选项卡的条目快照成统一的 <c>object[]</c>。
    /// 数组本身每次渲染新建（几百字节），换来的是行元素按实例 key 跨渲染复用.
    /// </summary>
    private static object[] SnapshotLiveItems(PlayerViewModel vm)
    {
        switch (vm.LivePanelTab)
        {
            case 1:
            {
                var ranks = vm.LiveRanks;
                var items = new object[ranks.Count];
                for (var i = 0; i < items.Length; i++)
                {
                    items[i] = ranks[i];
                }

                return items;
            }

            case 2:
            {
                var guards = vm.LiveGuards;
                var items = new object[guards.Count];
                for (var i = 0; i < items.Length; i++)
                {
                    items[i] = guards[i];
                }

                return items;
            }

            default:
            {
                var interactions = vm.LiveInteractions;
                var items = new object[interactions.Count];
                for (var i = 0; i < items.Length; i++)
                {
                    items[i] = interactions[i];
                }

                return items;
            }
        }
    }

    /// <summary>
    /// 把互动列表滚到最底部（最新一条）.
    /// </summary>
    private void ScrollToLatest(ScrollView? scroll = null)
    {
        var target = scroll ?? _scrollRef?.Current;
        if (target is null)
        {
            return;
        }

        _ = target.DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => target.ScrollTo(0, target.ScrollableHeight));
    }

    private Element BuildFooter(PlayerViewModel vm, ElementRef<TextBox> inputRef)
    {
        // 底栏：[礼][表情][输入 *][发送]；弹幕开关和过滤都挪到播放器底栏了，这里不再重复.
        return Grid(
            new[] { GridSize.Auto, GridSize.Auto, GridSize.Star(), GridSize.Auto },
            new[] { GridSize.Auto },
            BuildGiftButton(vm).Grid(row: 0, column: 0).Margin(0, 0, 6, 0),
            BuildEmoteButton(vm).Grid(row: 0, column: 1).Margin(0, 0, 6, 0),
            BuildInputBox(vm, inputRef).Grid(row: 0, column: 2).Margin(0, 0, 6, 0),
            BuildSendButton(vm, inputRef).Grid(row: 0, column: 3))
            .Padding(12, 8, 12, 12);
    }

    /// <summary>
    /// 弹幕过滤入口：等级和粉丝牌两个开关，开关状态直接写 ViewModel（会落本地设置）.
    /// </summary>
    private Element BuildGiftButton(PlayerViewModel vm)
        => new XamlHostElement(
            () =>
            {
                var button = new Button
                {
                    Width = 32,
                    Height = 32,
                    Padding = new Thickness(0),
                    Content = new FluentIcons.WinUI.SymbolIcon
                    {
                        Symbol = FluentIcons.Common.Symbol.Gift,
                        FontSize = 14,
                    },
                };
                Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(button, "我的礼物");
                button.Click += (_, _) => ShowGiftFlyout(button);
                return button;
            },
            _ => { })
            .WithKey("live-gift");

    private Element BuildInputBox(PlayerViewModel vm, ElementRef<TextBox> inputRef)
        => new XamlHostElement(
            () =>
            {
                var box = new TextBox
                {
                    PlaceholderText = "发个弹幕…",
                    MinWidth = 0,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    FontFamily = new FontFamily(UiFontFamily),
                };

                // 右键菜单计时：记录右键按下到 ContextRequested 的间隔，
                // 量的是「第一次打开右键菜单」要不要现建 flyout.
                // TextBox 自己会吃掉 PointerPressed，必须用 handledEventsToo 才收得到.
                var contextWatch = new System.Diagnostics.Stopwatch();
                box.AddHandler(
                    UIElement.PointerPressedEvent,
                    new Microsoft.UI.Xaml.Input.PointerEventHandler((_, args) =>
                    {
                        if (args.GetCurrentPoint(box).Properties.IsRightButtonPressed)
                        {
                            contextWatch.Restart();
                        }
                    }),
                    true);
                box.ContextRequested += (_, _) =>
                {
                    if (!contextWatch.IsRunning)
                    {
                        return;
                    }

                    contextWatch.Stop();
                    Serilog.Log.Information(
                        "计时[{Group}] 右键菜单打开（直播输入框 #{Seq}）：{Elapsed:F2} ms",
                        App.DeferContextFlyoutEnabled ? "defer" : "baseline",
                        ++_contextMenuOpenCount,
                        contextWatch.Elapsed.TotalMilliseconds);
                };

                // 输入过程中不往 ViewModel 回写：回写会触发重渲染，重建/重置输入框导致吞字.
                box.KeyDown += (s, args) =>
                {
                    if (args.Key == Windows.System.VirtualKey.Enter)
                    {
                        args.Handled = true;
                        SendLiveInput(vm, inputRef);
                    }
                };

                return box;
            },
            element =>
            {
                var box = (TextBox)element;

                // 只在没聚焦时同步外部值（例如发送成功后清空）.
                if (box.FocusState == FocusState.Unfocused
                    && box.Text != (vm.LiveDanmakuInput ?? string.Empty))
                {
                    box.Text = vm.LiveDanmakuInput ?? string.Empty;
                }
            })
            .HAlign(HorizontalAlignment.Stretch)
            .Ref(inputRef)
            .WithKey("live-input");

    private void SendLiveInput(PlayerViewModel vm, ElementRef<TextBox> inputRef)
    {
        var box = inputRef.Current;
        if (box is null)
        {
            return;
        }

        var text = box.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        vm.LiveDanmakuInput = text;
        vm.SendLiveDanmakuCommand.Execute(default);

        // 发送后本地先清空，不等 ViewModel 回调（重渲染期间光标会乱）.
        box.Text = string.Empty;
    }

    private Element BuildSendButton(PlayerViewModel vm, ElementRef<TextBox> inputRef)
        => new XamlHostElement(
            () =>
            {
                var button = new Button
                {
                    Content = "发送",
                    Padding = new Thickness(12, 4, 12, 4),
                    Height = 32,
                    FontFamily = new FontFamily(UiFontFamily),
                };
                // 点按钮时输入框还没回写 ViewModel，这里直接从框里取文本，跟回车走同一条路.
                button.Click += (_, _) => SendLiveInput(vm, inputRef);
                return button;
            },
            _ => { })
            .WithKey("live-send");

    /// <summary>
    /// 一条互动消息.
    /// 进场/系统提示压缩成一行小字，其余按评论卡片的样子排版：头像 + 名字/勋章 + 正文.
    /// </summary>
    internal static Element BuildInteractionRow(LiveInteractionViewModel item)
        => BuildInteractionRow(
            item,
            Application.Current?.RequestedTheme == ApplicationTheme.Dark);

    internal static Element BuildInteractionRow(LiveInteractionViewModel item, bool isDark)
    {
        if (item.Kind is LiveInteractionKind.Enter or LiveInteractionKind.System)
        {
            var line = item.Kind == LiveInteractionKind.System
                ? item.Text
                : !string.IsNullOrWhiteSpace(item.Text) && item.Text.Contains("进入")
                    ? item.Text
                    : $"{item.UserName} 进入直播间";

            return TextBlock(line)
                .FontFamily(SmallFontFamily)
                .FontSize(11)
                .Opacity(0.5)
                .TextWrapping(TextWrapping.Wrap)
                .Margin(2, 1, 2, 3)
                .WithKey("live-line-" + item.Id);
        }

        var uiFont = UiFontFamily;
        var smallFont = SmallFontFamily;
        var isGift = item.Kind == LiveInteractionKind.Gift;
        var body = isGift
            ? $"送出 {item.GiftName} ×{item.GiftCount}（{item.GiftPrice} 金瓜子）"
            : item.Text;
        var nameColor = isGift || item.IsSuperChat
            ? "SystemFillColorAttentionBrush"
            : "TextFillColorPrimaryBrush";

        var headerChildren = new List<Element>(5);
        if (item.IsAdmin)
        {
            headerChildren.Add(
                Border(
                    TextBlock("房管")
                        .FontFamily(smallFont)
                        .FontSize(9)
                        .Foreground(ResolveBrush("SystemFillColorCriticalBrush")))
                    .Background(ResolveBrush("SystemFillColorCriticalBackgroundBrush"))
                    .CornerRadius(3)
                    .Padding(3, 0, 3, 0)
                    .Margin(0, 0, 4, 0)
                    .VAlign(VerticalAlignment.Center));
        }

        if (item.HasTitleIcon && item.TitleIconUri is { } titleUri)
        {
            headerChildren.Add(
                new XamlHostElement(
                    () => new Image
                    {
                        Height = 14,
                        Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
                        Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(titleUri),
                    },
                    _ => { })
                    .Margin(0, 0, 4, 0)
                    .VAlign(VerticalAlignment.Center));
        }

        headerChildren.Add(
            TextBlock(item.UserName)
                .FontFamily(uiFont)
                .FontSize(12)
                .FontWeight(FontWeights.SemiBold)
                .Foreground(item.HasCustomNameColor ? item.NameForeground : ResolveBrush(nameColor))
                .VAlign(VerticalAlignment.Center));

        if (item.HasMedal)
        {
            headerChildren.Add(BuildMedalBadge(item, isDark));
        }

        if (item.IsHistory)
        {
            headerChildren.Add(
                Border(
                    TextBlock("历史")
                        .FontFamily(smallFont)
                        .FontSize(9)
                        .Opacity(0.65))
                    .Background(ResolveBrush("ControlFillColorSecondaryBrush"))
                    .CornerRadius(3)
                    .Padding(3, 0, 3, 0)
                    .Margin(4, 0, 0, 0)
                    .VAlign(VerticalAlignment.Center));
        }

        var header = HStack(0, headerChildren.ToArray());

        var avatar = AvatarOrFallback(item.Avatar, item.UserName, 24, 11);

        // 表情弹幕：正文位置直接画表情图，和文字一样靠左，别被拉伸居中.
        Element bodyElement = item.HasEmote && NormalizeEmoteUrl(item.EmoteUrl) is { } emoteUri
            ? new XamlHostElement(
                () => new Image
                {
                    Width = 64,
                    Height = 64,
                    Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(emoteUri)),
                },
                _ => { })
                .HAlign(HorizontalAlignment.Left)
                .Margin(8, 2, 0, 0)
                .Grid(row: 1, column: 1)
            : (!isGift
                && Services.Danmaku.DanmakuEmoteCatalog.TrySplit(body, out var segments)
                && segments.Count > 0)
                ? BuildMixedBodyElement(body, segments, uiFont)
                    .Margin(8, 2, 0, 0)
                    .Grid(row: 1, column: 1)
                : TextBlock(body)
                    .FontFamily(uiFont)
                    .FontSize(12)
                    .TextWrapping(TextWrapping.Wrap)
                    .Margin(8, 2, 0, 0)
                    .Grid(row: 1, column: 1);

        var content = Grid(
            new[] { GridSize.Auto, GridSize.Star() },
            new[] { GridSize.Auto, GridSize.Auto },
            avatar
                .VAlign(VerticalAlignment.Top)
                .Grid(row: 0, rowSpan: 2, column: 0),
            header.Grid(row: 0, column: 1).Margin(8, 0, 0, 0),
            bodyElement);

        return Border(content)
            .Background(ResolveBrush("CardBackgroundFillColorDefaultBrush"))
            .CornerRadius(8)
            .Padding(8, 5, 8, 5)
            .Margin(0, 0, 0, 4)
            .WithKey("live-msg-" + item.Id);
    }

    /// <summary>
    /// 粉丝团勋章：名称用官方等级段配色，等级数字同色相但更亮、更淡.
    /// </summary>
    /// <summary>
    /// 图文混排正文：使用 RichTextBlock 渲染普通文本与行内 [表情] 图片.
    /// </summary>
    private static Element BuildMixedBodyElement(string rawBody, List<Services.Danmaku.DanmakuSegment> segments, string fontFamily)
        => new XamlHostElement(
            () =>
            {
                var rtb = new RichTextBlock
                {
                    FontFamily = new FontFamily(fontFamily),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = false,
                };
                var paragraph = new Microsoft.UI.Xaml.Documents.Paragraph();
                for (var i = 0; i < segments.Count; i++)
                {
                    var seg = segments[i];
                    if (seg.IsEmote && NormalizeEmoteUrl(seg.Url) is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri))
                    {
                        var size = seg.Size >= 2 ? 26d : 18d;
                        var image = new Image
                        {
                            Width = size,
                            Height = size,
                            Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
                            VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(1, 0, 1, -3),
                            Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(uri),
                        };
                        ToolTipService.SetToolTip(image, seg.Text);
                        paragraph.Inlines.Add(new Microsoft.UI.Xaml.Documents.InlineUIContainer { Child = image });
                    }
                    else if (!string.IsNullOrEmpty(seg.Text))
                    {
                        paragraph.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = seg.Text });
                    }
                }

                if (paragraph.Inlines.Count == 0)
                {
                    paragraph.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = rawBody });
                }

                rtb.Blocks.Add(paragraph);
                return rtb;
            },
            _ => { });

    /// <summary>
    /// 粉丝团勋章：统一采用潘通（Pantone）2019–2025 年度色衍生配色，自动跟随亮/暗色模式保持高对比度.
    /// </summary>
    private static Element BuildMedalBadge(LiveInteractionViewModel item, bool isDark)
    {
        var (bg, border, nameColor, levelColor) = ResolvePantoneMedalColors(item.MedalLevel, isDark);

        var children = new List<Element>(3);
        if (item.HasMedalGuardIcon && item.MedalGuardIconUri is { } guardUri)
        {
            children.Add(
                new XamlHostElement(
                    () => new Image
                    {
                        Height = 11,
                        Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
                        Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(guardUri),
                    },
                    _ => { })
                    .VAlign(VerticalAlignment.Center));
        }

        children.Add(
            TextBlock(item.MedalName)
                .FontSize(9)
                .Foreground(new SolidColorBrush(nameColor))
                .FontFamily(MedalFontFamily));

        if (item.MedalLevel > 0)
        {
            children.Add(
                TextBlock(item.MedalLevel.ToString())
                    .FontSize(9)
                    .SemiBold()
                    .Foreground(new SolidColorBrush(levelColor))
                    .FontFamily(MedalFontFamily));
        }

        return Border(HStack(3, children.ToArray()))
            .Background(new SolidColorBrush(bg))
            .WithBorder(new SolidColorBrush(border), 1)
            .CornerRadius(4)
            .Padding(4, 0, 4, 0)
            .Margin(6, 0, 0, 0)
            .VAlign(VerticalAlignment.Center);
    }

    /// <summary>
    /// 潘通年度色分档配色：优先读取 <c>Assets/pantone-colors.json</c>（由 <c>tools/update-pantone-colors.ps1</c> 每年自动抓取），
    /// 缺失或解析失败时回退至内置默认表，确保亮/暗双模式均保持高对比度.
    /// </summary>
    private static (Windows.UI.Color Bg, Windows.UI.Color Border, Windows.UI.Color Name, Windows.UI.Color Level) ResolvePantoneMedalColors(int level, bool isDark)
    {
        var tiers = PantoneTiers.Value;
        for (var i = 0; i < tiers.Length; i++)
        {
            if (level <= tiers[i].MaxLevel)
            {
                var set = isDark ? tiers[i].Dark : tiers[i].Light;
                return (set.Bg, set.Border, set.Name, set.Level);
            }
        }

        var last = isDark ? tiers[^1].Dark : tiers[^1].Light;
        return (last.Bg, last.Border, last.Name, last.Level);
    }

    private static PantoneMedalTier[] LoadPantoneTiers()
    {
        try
        {
            var baseDir = AppContext.BaseDirectory;
            try
            {
                baseDir = Windows.ApplicationModel.Package.Current.InstalledPath;
            }
            catch
            {
            }

            var path = Path.Combine(baseDir, "Assets", "pantone-colors.json");
            if (File.Exists(path))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("tiers", out var tiersEl)
                    && tiersEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    var list = new List<PantoneMedalTier>(8);
                    foreach (var el in tiersEl.EnumerateArray())
                    {
                        var maxLevel = el.TryGetProperty("maxLevel", out var ml) && ml.TryGetInt32(out var v) ? v : 999;
                        if (TryReadColorSet(el, "light", out var light) && TryReadColorSet(el, "dark", out var dark))
                        {
                            list.Add(new PantoneMedalTier(maxLevel, light, dark));
                        }
                    }

                    if (list.Count > 0)
                    {
                        return list.ToArray();
                    }
                }
            }
        }
        catch
        {
            // 回退至内置潘通配色表.
        }

        return
        [
            new(4,   new(Hex(0xECECED), Hex(0xB8BABD), Hex(0x4F5255), Hex(0x2F3133)), new(Hex(0x333538), Hex(0x63676B), Hex(0xCFD2D5), Hex(0xE8EAEC))),
            new(8,   new(Hex(0xE4ECF4), Hex(0x7DA1C4), Hex(0x0F4C81), Hex(0x083157)), new(Hex(0x162C42), Hex(0x4D7BA6), Hex(0x9BC0E6), Hex(0xD0E4F7))),
            new(12,  new(Hex(0xECECF6), Hex(0x9E9FCE), Hex(0x4B4C8F), Hex(0x33346B)), new(Hex(0x28294A), Hex(0x6F70B5), Hex(0xB8B9EB), Hex(0xDFDFFB))),
            new(16,  new(Hex(0xF3ECE9), Hex(0xC7A899), Hex(0x734F3F), Hex(0x523629)), new(Hex(0x3B2C25), Hex(0x96705E), Hex(0xD9B6A6), Hex(0xF0DCD3))),
            new(20,  new(Hex(0xFFF0E7), Hex(0xEAB290), Hex(0x9C4F28), Hex(0x703416)), new(Hex(0x422A1E), Hex(0xB57857), Hex(0xFFCAA9), Hex(0xFFE5D4))),
            new(24,  new(Hex(0xFBE8EC), Hex(0xDC8A9D), Hex(0x9E1C3B), Hex(0x730F28)), new(Hex(0x451823), Hex(0xB54B65), Hex(0xF299AF), Hex(0xFCD0DB))),
            new(28,  new(Hex(0xFFECEA), Hex(0xF0A098), Hex(0xB03A2E), Hex(0x7D2219)), new(Hex(0x47221E), Hex(0xBD6159), Hex(0xFFACA4), Hex(0xFFD6D2))),
            new(999, new(Hex(0xFCF7DC), Hex(0xD9C046), Hex(0x786200), Hex(0x4F3F00)), new(Hex(0x3D3612), Hex(0xAD982B), Hex(0xF7E56F), Hex(0xFFF3A8))),
        ];
    }

    private static bool TryReadColorSet(System.Text.Json.JsonElement parent, string name, out PantoneColorSet set)
    {
        set = default;
        if (!parent.TryGetProperty(name, out var obj) || obj.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return false;
        }

        if (TryParseHexColor(obj, "bg", out var bg)
            && TryParseHexColor(obj, "border", out var border)
            && TryParseHexColor(obj, "name", out var fgName)
            && TryParseHexColor(obj, "level", out var fgLevel))
        {
            set = new PantoneColorSet(bg, border, fgName, fgLevel);
            return true;
        }

        return false;
    }

    private static bool TryParseHexColor(System.Text.Json.JsonElement obj, string prop, out Windows.UI.Color color)
    {
        color = default;
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            return false;
        }

        var raw = el.GetString()?.Trim().TrimStart('#');
        if (raw is not { Length: 6 } || !uint.TryParse(raw, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var rgb))
        {
            return false;
        }

        color = Hex(rgb);
        return true;
    }

    private static Windows.UI.Color Hex(uint rgb)
        => Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static Element BuildRankRow(LiveRankItemViewModel rank)
        => Border(
            Grid(
                new[] { GridSize.Auto, GridSize.Star(), GridSize.Auto },
                new[] { GridSize.Auto },
                TextBlock(rank.RankText)
                    .FontSize(12)
                    .FontWeight(FontWeights.Bold)
                    .Width(24)
                    .VAlign(VerticalAlignment.Center)
                    .Grid(row: 0, column: 0),
                TextBlock(rank.UserName)
                    .FontSize(12)
                    .VAlign(VerticalAlignment.Center)
                    .Grid(row: 0, column: 1),
                TextBlock(rank.ScoreText)
                    .FontSize(11)
                    .Opacity(0.6)
                    .VAlign(VerticalAlignment.Center)
                    .Grid(row: 0, column: 2)))
            .Background(ResolveBrush("CardBackgroundFillColorDefaultBrush"))
            .CornerRadius(6)
            .Padding(8, 6, 8, 6)
            .Margin(0, 0, 0, 6)
            .WithKey("live-rank-" + rank.Rank);

    private static Element BuildGuardRow(LiveGuardItemViewModel guard)
        => Border(
            Grid(
                new[] { GridSize.Auto, GridSize.Star() },
                new[] { GridSize.Auto },
                TextBlock(guard.GuardText)
                    .FontSize(11)
                    .Opacity(0.7)
                    .Width(44)
                    .VAlign(VerticalAlignment.Center)
                    .Grid(row: 0, column: 0),
                TextBlock(guard.UserName)
                    .FontSize(12)
                    .VAlign(VerticalAlignment.Center)
                    .Grid(row: 0, column: 1)))
            .Background(ResolveBrush("CardBackgroundFillColorDefaultBrush"))
            .CornerRadius(6)
            .Padding(8, 6, 8, 6)
            .Margin(0, 0, 0, 6)
            .WithKey("live-guard-" + guard.UserName);

    private void ShowGiftFlyout(Button anchor)
    {
        var panel = new StackPanel { MinWidth = 220, Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = "我的礼物", FontSize = 12, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = _viewModel.LiveWalletText, FontSize = 11, Opacity = 0.7 });

        foreach (var gift in _viewModel.LiveGiftBag)
        {
            var row = new Microsoft.UI.Xaml.Controls.Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new Microsoft.UI.Xaml.GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = new TextBlock { Text = gift.GiftName, FontSize = 12 };
            var count = new TextBlock { Text = "×" + gift.Number, FontSize = 12, Opacity = 0.7 };
            Microsoft.UI.Xaml.Controls.Grid.SetColumn(count, 1);
            row.Children.Add(name);
            row.Children.Add(count);
            panel.Children.Add(row);
        }

        if (_viewModel.LiveGiftBag.Count == 0)
        {
            panel.Children.Add(new TextBlock { Text = "礼物袋是空的", FontSize = 11, Opacity = 0.6 });
        }

        var flyout = new Flyout { Content = panel };
        flyout.ShowAt(anchor);
    }

    /// <summary>
    /// 把地址整理成可直接用的绝对地址；不可用的返回 null.
    /// </summary>
    /// <param name="url">原始地址.</param>
    /// <returns>绝对 http(s) 地址或 null.</returns>
    private static string? NormalizeImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var value = url.Trim();
        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            value = "https:" + value;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? value
            : null;
    }

    /// <summary>
    /// 头像：地址可用就画图，否则用首字占位.
    /// </summary>
    /// <param name="url">头像地址.</param>
    /// <param name="name">用户名.</param>
    /// <param name="size">边长.</param>
    /// <param name="fontSize">首字号.</param>
    /// <returns>元素.</returns>
    private static Element AvatarOrFallback(string? url, string? name, double size, double fontSize)
    {
        var normalized = NormalizeImageUrl(url);
        if (normalized is not null && Uri.TryCreate(normalized, UriKind.Absolute, out var avatarUri))
        {
            var image = new XamlHostElement(
                () => new ShimmerAvatar
                {
                    Width = size,
                    Height = size,
                    CornerRadius = new CornerRadius(size / 2),
                    DecodeWidth = Math.Max(64, size * 2),
                    IsShimmerEnabled = true,
                    Source = avatarUri,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                },
                element =>
                {
                    var control = (ShimmerAvatar)element;
                    control.Width = size;
                    control.Height = size;
                    control.CornerRadius = new CornerRadius(size / 2);
                    control.Source = avatarUri;
                })
                .Size(size, size)
                .AccessibilityHidden();
            return Border(image)
                .Size(size, size)
                .CornerRadius(size / 2)
                .Background(ResolveBrush("ControlFillColorSecondaryBrush"))
                .AccessibilityHidden();
        }

        var text = string.IsNullOrWhiteSpace(name) ? "?" : name[..1];
        return Border(
            TextBlock(text)
                .FontSize(fontSize)
                .HAlign(HorizontalAlignment.Center)
                .VAlign(VerticalAlignment.Center))
            .Size(size, size)
            .CornerRadius(size / 2)
            .Background(ResolveBrush("ControlFillColorSecondaryBrush"));
    }
    /// <summary>
    /// 已关注的心形上色（B 站粉），未关注保持默认前景色.
    /// </summary>
    private static void ApplyFollowColor(FluentIcons.WinUI.SymbolIcon icon, bool followed)
    {
        icon.Foreground = followed
            ? new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0xFB, 0x72, 0x99))
            : ResolveBrush("TextFillColorSecondaryBrush");
    }

    private static Brush ResolveBrush(string name)
    {
        if (Application.Current.Resources.TryGetValue(name, out var value) && value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }
    private Element BuildEmoteButton(PlayerViewModel vm)
        => new XamlHostElement(
            () =>
            {
                var button = new Button
                {
                    Width = 32,
                    Height = 32,
                    Padding = new Thickness(0),
                    Content = new FluentIcons.WinUI.SymbolIcon
                    {
                        Symbol = FluentIcons.Common.Symbol.Emoji,
                        FontSize = 14,
                    },
                };

                Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(button, "表情");
                var flyout = new Flyout { Placement = FlyoutPlacementMode.Top };
                flyout.Opening += async (_, _) => await FillEmoteFlyoutAsync(vm, flyout);
                button.Flyout = flyout;
                return button;
            },
            _ => { })
            .WithKey("live-emote");

    private async Task FillEmoteFlyoutAsync(PlayerViewModel vm, Flyout flyout)
    {
        if (flyout.Content is Grid)
        {
            return;
        }

        var root = new global::Microsoft.UI.Xaml.Controls.Grid
        {
            MinWidth = 392,
            MaxWidth = 460,
            Height = 320,
            ColumnSpacing = 6,
        };

        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new Microsoft.UI.Xaml.GridLength(52) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new Microsoft.UI.Xaml.GridLength(1) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new Microsoft.UI.Xaml.GridLength(1, GridUnitType.Star) });

        var categoryPanel = new StackPanel { Spacing = 4 };
        var categoryScroll = new ScrollViewer
        {
            Content = categoryPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        root.Children.Add(categoryScroll);

        var divider = new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            Width = 1,
            VerticalAlignment = VerticalAlignment.Stretch,
            Fill = ResolveBrush("DividerStrokeColorDefaultBrush"),
        };
        global::Microsoft.UI.Xaml.Controls.Grid.SetColumn(divider, 1);
        root.Children.Add(divider);

        var emoteHost = new global::Microsoft.UI.Xaml.Controls.Grid();
        global::Microsoft.UI.Xaml.Controls.Grid.SetColumn(emoteHost, 2);
        root.Children.Add(emoteHost);

        flyout.Content = root;

        var loading = new TextBlock { Text = "加载表情中…", Opacity = 0.6, FontSize = 12, Margin = new Thickness(8, 8, 0, 0) };
        emoteHost.Children.Add(loading);

        List<EmoteCategory> categories;
        try
        {
            categories = await BuildEmoteCategoriesAsync(vm).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "加载直播表情面板失败");
            emoteHost.Children.Clear();
            emoteHost.Children.Add(new TextBlock { Text = "表情加载失败", Opacity = 0.6, FontSize = 12, Margin = new Thickness(8, 8, 0, 0) });
            return;
        }

        emoteHost.Children.Clear();

        if (categories.Count == 0)
        {
            emoteHost.Children.Add(new TextBlock { Text = "没有可用表情（可能需要登录）", Opacity = 0.6, FontSize = 12, Margin = new Thickness(8, 8, 0, 0) });
            return;
        }

        var pages = new List<FrameworkElement>();
        foreach (var category in categories)
        {
            var page = BuildEmoteGrid(category, vm, flyout);
            page.Visibility = Visibility.Collapsed;
            pages.Add(page);
            emoteHost.Children.Add(page);
        }

        void RenderEmotes(int index)
        {
            for (var i = 0; i < pages.Count; i++)
            {
                pages[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
            }

            for (var i = 0; i < categoryPanel.Children.Count; i++)
            {
                if (categoryPanel.Children[i] is Button tab)
                {
                    tab.Background = i == index
                        ? ResolveBrush("AccentFillColorSecondaryBrush")
                        : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
                }
            }
        }

        for (var i = 0; i < categories.Count; i++)
        {
            var index = i;
            var tab = BuildEmoteCategoryTab(categories[index]);
            tab.Click += (_, _) => RenderEmotes(index);
            categoryPanel.Children.Add(tab);
        }

        RenderEmotes(0);
    }

    private async Task<List<EmoteCategory>> BuildEmoteCategoriesAsync(PlayerViewModel vm)
    {
        var categories = new List<EmoteCategory>();

        var mine = LiveEmoteStore.Mine.ToList();
        if (mine.Count > 0)
        {
            categories.Add(new EmoteCategory("我的表情", mine));
        }

        var recent = LiveEmoteStore.Recent.ToList();
        if (recent.Count > 0)
        {
            categories.Add(new EmoteCategory("最近使用", recent));
        }

        // 直播间自己带的表情（emoticon_unique），点了直接发出去.
        if (vm.LiveEmotes.Count > 0)
        {
            categories.Add(new EmoteCategory("直播间", vm.LiveEmotes.Select(StoredEmote.FromLive).ToList()));
        }

        var roomEmotes = await BiliCopilot.UI.Services.LiveEmoteService.GetRoomEmotesAsync(
            vm.LiveRoomIdText,
            vm.LiveCookieText).ConfigureAwait(true);
        foreach (var package in roomEmotes)
        {
            var items = package.Emotes
                .Select(p => StoredEmote.FromToken(p.Token, p.Url, p.Description))
                .ToList();
            if (items.Count > 0)
            {
                categories.Add(new EmoteCategory(package.Name, items));
            }
        }

        var commentEmotes = BiliCopilot.UI.Services.BiliEmoteService.GetAll();
        if (commentEmotes.Count > 0)
        {
            categories.Add(new EmoteCategory(
                "常用表情",
                commentEmotes.Select(p => StoredEmote.FromToken(p.Token, p.Url)).ToList()));
        }

        return categories;
    }

    private Button BuildEmoteCategoryTab(EmoteCategory category)
    {
        var first = category.Emotes.FirstOrDefault();
        var url = NormalizeEmoteUrl(first?.Url);

        FrameworkElement content;
        if (url is not null)
        {
            content = new Image
            {
                Width = 28,
                Height = 28,
                Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(url)),
            };
        }
        else
        {
            content = new TextBlock
            {
                Text = category.Name.Length > 2 ? category.Name[..2] : category.Name,
                FontSize = 10,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
        }

        var tab = new Button
        {
            Width = 44,
            Height = 44,
            Padding = new Thickness(0),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = content,
        };

        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(tab, category.Name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tab, category.Name);
        return tab;
    }

    private FrameworkElement BuildEmoteGrid(EmoteCategory category, PlayerViewModel vm, Flyout flyout)
    {
        // 每行固定 7 个，手动排：ItemsRepeater + UniformGridLayout 在 Flyout 里宽度约束不住，
        // 列宽会被压成不均匀的窄条，表情图变形.
        const int perRow = 7;

        var wrap = new StackPanel { Spacing = 2 };
        var items = category.Emotes;
        for (var i = 0; i < items.Count; i += perRow)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            foreach (var emote in items.Skip(i).Take(perRow))
            {
                row.Children.Add(BuildEmoteTile(emote, vm, flyout));
            }

            wrap.Children.Add(row);
        }

        return new ScrollViewer
        {
            Content = wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }
    private Button BuildEmoteTile(StoredEmote emote, PlayerViewModel vm, Flyout flyout)
    {
        var url = NormalizeEmoteUrl(emote.Url);
        FrameworkElement content;
        if (url is not null)
        {
            content = new Image
            {
                Width = 28,
                Height = 28,
                Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(url)),
            };
        }
        else
        {
            content = new TextBlock
            {
                Text = emote.Text,
                FontSize = 12,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
        }

        var tile = new Button
        {
            Width = 44,
            Height = 44,
            Padding = new Thickness(0),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = content,
        };

        var tooltip = emote.IsLocked ? $"{emote.Text}（未解锁）" : emote.Text;
        var onlyForComment = string.IsNullOrEmpty(emote.Unique);
        if (onlyForComment)
        {
            // 没有 emoticon_unique 的表情只能用于评论区：直播间接口认不出来，发出去也会失败.
            tile.Opacity = 0.6;
            tooltip += "（直播间发不出去）";
        }

        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(tile, tooltip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tile, emote.Text);

        // 右键收藏/取消收藏，做成自己的表情.
        var menu = new MenuFlyout();
        var mineItem = new MenuFlyoutItem
        {
            Text = LiveEmoteStore.IsMine(emote.Key) ? "从我的表情移除" : "加入我的表情",
        };
        mineItem.Click += (_, _) =>
        {
            if (LiveEmoteStore.IsMine(emote.Key))
            {
                LiveEmoteStore.RemoveMine(emote.Key);
            }
            else
            {
                LiveEmoteStore.AddMine(emote);
            }

            flyout.Hide();
        };
        menu.Items.Add(mineItem);
        tile.ContextFlyout = menu;

        tile.Click += (_, _) =>
        {
            LiveEmoteStore.AddRecent(emote);
            if (!string.IsNullOrEmpty(emote.Unique))
            {
                var live = vm.LiveEmotes.FirstOrDefault(p => string.Equals(p.Unique, emote.Unique, StringComparison.Ordinal))
                    ?? new LiveEmoteItem
                    {
                        Unique = emote.Unique,
                        Text = emote.Text,
                        Url = emote.Url,
                        IsLocked = emote.IsLocked,
                    };

                vm.SendLiveEmoteCommand.Execute(live);
            }
            else
            {
                // 没有 emoticon_unique 的表情发不进直播间（直播接口只认这个字段），
                // 以前是把表情文字塞进输入框，结果用户按发送必然失败、框里还多一串 [xx]。
                // 现在直接弹提示，不动输入框.
                vm.ShowPlayerTip($"「{emote.Text}」只能在评论区使用，直播间发不出去");
            }

            flyout.Hide();
        };

        return tile;
    }

    private sealed record EmoteCategory(string Name, List<StoredEmote> Emotes);

    private static string? NormalizeEmoteUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var value = url.Trim();
        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            value = "https:" + value;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? value
            : null;
    }
}











