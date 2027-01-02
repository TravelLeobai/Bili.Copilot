// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls;
using BiliCopilot.UI.Controls.Components;
using BiliCopilot.UI.Controls.Player;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Reactor.Hooks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Richasy.BiliKernel.Models.Media;
using static Microsoft.UI.Reactor.Factories;
using System.Collections.Frozen;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 视频合集（分 P）面板.
/// 列表部分用 Reactor 重画，顶部的「仅显示序号」开关沿用原 XAML 控件.
/// </summary>
public sealed class VideoPartsPanel : ReactiveComponentBase
{
    private static readonly FrozenSet<string> PanelProperties = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(VideoPlayerPartSectionDetailViewModel.OnlyIndex),
        nameof(VideoPlayerPartSectionDetailViewModel.Parts),
        nameof(VideoPlayerPartSectionDetailViewModel.SelectedPart),
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly VideoPlayerPartSectionDetailViewModel _viewModel;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoPartsPanel"/> class.
    /// </summary>
    public VideoPartsPanel(VideoPlayerPartSectionDetailViewModel viewModel) => _viewModel = viewModel;

    /// <inheritdoc/>
    public override Element Render()
    {
        var viewModel = _viewModel;
        UsePropertySubscription(viewModel, PanelProperties);
        var colorScheme = UseColorScheme();
        var (bodyFamily, smallFamily, _) = UseUiFonts();

        var toggle = new XamlHostElement(
            () =>
            {
                // 事件只在工厂里挂一次（新建控件时）。原来挂在 updater 里：
                // 每次重渲染都给同一个 ToggleSwitch 再 += 一遍，用户点一下处理器跑 N 遍，
                // 设置也被写 N 次.
                var control = new ToggleSwitch
                {
                    OffContent = ResourceToolkit.GetLocalizedString(StringNames.OnlyIndex),
                    OnContent = ResourceToolkit.GetLocalizedString(StringNames.OnlyIndex),
                    FontFamily = new FontFamily(bodyFamily),
                    Margin = new Thickness(12, 8, 12, 0),
                    IsOn = viewModel.OnlyIndex,
                };
                control.Toggled += OnToggleToggled;
                return control;
            },
            element =>
            {
                var control = (ToggleSwitch)element;
                control.FontFamily = new FontFamily(bodyFamily);

                // 程序化赋值也会触发 Toggled；只有值真的不同才写，避免 UI→VM→UI 的抖振.
                if (control.IsOn != viewModel.OnlyIndex)
                {
                    control.IsOn = viewModel.OnlyIndex;
                }
            })
            .WithKey("parts-toggle");

        Element body = viewModel.OnlyIndex
            ? BuildIndexGrid(viewModel, colorScheme, bodyFamily)
            : BuildList(viewModel, colorScheme, bodyFamily, smallFamily);

        var layoutRows = new[] { GridSize.Auto, GridSize.Star() };
        return Grid([GridSize.Star()], layoutRows, toggle.Grid(row: 0), body.Grid(row: 1));
    }

    private void OnToggleToggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch toggle)
        {
            _viewModel.OnlyIndex = toggle.IsOn;
            SettingsToolkit.WriteLocalSetting(SettingNames.IsVideoPlayerPartsOnlyIndex, toggle.IsOn);
        }
    }

    private static Element BuildList(VideoPlayerPartSectionDetailViewModel viewModel, object colorScheme, string bodyFamily, string smallFamily)
    {
        var rows = new List<Element>();
        foreach (var part in viewModel.Parts)
        {
            var isCurrent = viewModel.SelectedPart is not null
                && viewModel.SelectedPart.Identifier.Id == part.Identifier.Id;
            var partId = part.Identifier.Id;
            var coverUri = part.Identifier.Cover?.Uri;
            // 用「视频合集」卡片（封面 + 时长角标 + 标题）重画分集列表，选中的行高亮.
            rows.Add(Memo((partId, part.Index, part.Identifier.Title, part.Duration, coverUri, isCurrent, colorScheme, bodyFamily, smallFamily), () =>
            {
                var caption = TextBlock($"P{part.Index}")
                    .FontFamily(smallFamily)
                    .FontSize(11)
                    .Foreground(ResolveBrush("TextFillColorTertiaryBrush"))
                    .MaxLines(1);
                var title = TextBlock(part.Identifier.Title)
                    .FontFamily(bodyFamily)
                    .FontSize(14)
                    .MaxLines(2);
                var info = VStack(6, caption, title)
                    .Grid(column: 1)
                    .Padding(8, 8, 12, 8)
                    .VAlign(VerticalAlignment.Stretch);
                var cover = new XamlHostElement(
                    () => new BasicCoverImage
                    {
                        Source = coverUri,
                        DecodeWidth = 160,
                        CornerRadius = new CornerRadius(4),
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        VerticalAlignment = VerticalAlignment.Stretch,
                        Margin = new Thickness(6),
                    },
                    _ => { });
                var durationBadge = ((Element)Border(TextBlock(FormatDuration(TimeSpan.FromSeconds(part.Duration))).FontFamily(smallFamily).FontSize(11).Foreground(ResolveBrush("TextOnAccentFillColorPrimaryBrush")))
                        .Background(new SolidColorBrush(Microsoft.UI.Colors.Black) { Opacity = 0.6 })
                        .CornerRadius(4)
                        .Padding(4, 2, 4, 2)
                        .Margin(8)
                        .HAlign(HorizontalAlignment.Right)
                        .VAlign(VerticalAlignment.Bottom))
                    .Grid(row: 0, column: 0);
                var coverGrid = Grid(
                    new[] { GridSize.Star() },
                    new[] { GridSize.Star() },
                    cover.Grid(row: 0, column: 0),
                    durationBadge);
                var content = Grid(
                    new[] { GridSize.Px(120), GridSize.Star() },
                    new[] { GridSize.Star() },
                    coverGrid.Grid(row: 0, column: 0),
                    info.Grid(row: 0, column: 1));
                var element = (Element)Border(content)
                    .Background(ResolveBrush("CardBackgroundFillColorDefaultBrush"))
                    .WithBorder(
                        isCurrent
                            ? ResolveBrush("AccentFillColorDefaultBrush")
                            : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                        2)
                    .CornerRadius(4)
                    .Height(86)
                    .Margin(0, 0, 0, 8)
                    .WithKey("part-" + partId);
                element.OnMountAdd(el => AttachClick(el, () => viewModel.SelectPartCommand.Execute(part)));
                return element;
            }));
        }
        var stack = VStack(0, [.. rows]).Padding(12, 0, 12, 12);
        return ScrollView(stack)
            .Padding(0)
            .VerticalScrollMode(ScrollingScrollMode.Enabled);
    }

    private static Element BuildIndexGrid(VideoPlayerPartSectionDetailViewModel viewModel, object colorScheme, string bodyFamily)
    {
        // 序号模式下用小方块铺开，等价于 XAML 里的 UniformGridLayout.
        const int columns = 8;
        var cells = new List<Element>();
        var cellIndex = 0;
        foreach (var part in viewModel.Parts)
        {
            var isCurrent = viewModel.SelectedPart is not null
                && viewModel.SelectedPart.Identifier.Id == part.Identifier.Id;
            var partId = part.Identifier.Id;
            var row = cellIndex / columns;
            var column = cellIndex % columns;
            cellIndex++;

            // 与列表模式同理：选中变化只重建受影响的两格.
            // Grid 不会替子元素自动排流，必须显式指定 row/column，否则所有按钮都叠在 (0,0).
            cells.Add(Memo((partId, part.Index, row, column, isCurrent, colorScheme, bodyFamily), () =>
            {
                var text = TextBlock(part.Index.ToString())
                    .FontFamily(bodyFamily)
                    .FontSize(14)
                    .FontWeight(FontWeights.Bold)
                    .HAlign(HorizontalAlignment.Center)
                    .VAlign(VerticalAlignment.Center);

                var element = (Element)Border(text)
                    .Background(ResolveBrush("CardBackgroundFillColorDefaultBrush"))
                    .WithBorder(
                        isCurrent
                            ? ResolveBrush("AccentFillColorDefaultBrush")
                            : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                        2)
                    .CornerRadius(4)
                    .Height(40)
                    .Margin(0, 0, 8, 8)
                    .Grid(row: row, column: column)
                    .WithKey("idx-" + part.Index);
                element.OnMountAdd(el => AttachClick(el, () => viewModel.SelectPartCommand.Execute(part)));
                return element;
            }));
        }

        var rows = (int)Math.Ceiling(cells.Count / (double)columns);
        var gridColumns = new GridSize[columns];
        for (var c = 0; c < columns; c++)
        {
            gridColumns[c] = GridSize.Star();
        }

        var gridRows = new GridSize[Math.Max(1, rows)];
        for (var r = 0; r < gridRows.Length; r++)
        {
            gridRows[r] = GridSize.Auto;
        }

        var grid = Grid(gridColumns, gridRows, [.. cells]).Margin(12, 0, 4, 12);

        return ScrollView(grid)
            .Padding(0)
            .VerticalScrollMode(ScrollingScrollMode.Enabled);
    }
    private static void AttachClick(FrameworkElement element, Action action)
    {
        element.Tapped += (_, args) =>
        {
            args.Handled = true;
            action();
        };
    }

    private static string FormatDuration(TimeSpan duration)
        => duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}:{duration.Minutes:D2}:{duration.Seconds:D2}"
            : $"{duration.Minutes:D2}:{duration.Seconds:D2}";

    private static Brush ResolveBrush(string name)
    {
        if (Application.Current.Resources.TryGetValue(name, out var value) && value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }
}

/// <summary>
/// 视频信息面板.
/// 外层滚动与间距用 Reactor，UP 主信息、数据、标签、简介、操作按钮沿用原有 XAML 控件.
/// </summary>
public sealed class VideoInfoPanel : ReactiveComponentBase
{
    private readonly VideoPlayerInfoSectionDetailViewModel _viewModel;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoInfoPanel"/> class.
    /// </summary>
    public VideoInfoPanel(VideoPlayerInfoSectionDetailViewModel viewModel) => _viewModel = viewModel;

    /// <inheritdoc/>
    public override Element Render()
    {
        // 这里只需要订阅界面字体变更；不订阅 _viewModel 整树，避免播放器无关属性变化触发重渲染.
        var (bodyFamily, smallFamily, displayFamily) = UseUiFonts();
        var descriptor = new XamlHostElement(
            () =>
            {
                var control = new VideoDescriptorControl { ViewModel = _viewModel.Page };
                control.Loaded += (_, _) => Services.UiFontService.ApplyFontRecursive(control);
                return control;
            },
            element =>
            {
                var control = (VideoDescriptorControl)element;
                control.ViewModel = _viewModel.Page;
                Services.UiFontService.ApplyFontRecursive(control, bodyFamily, smallFamily, displayFamily);
            })
            .WithKey("info-descriptor");

        var operation = new XamlHostElement(
            () =>
            {
                var control = new VideoOperationControl { ViewModel = _viewModel.Page };
                control.Loaded += (_, _) => Services.UiFontService.ApplyFontRecursive(control);
                return control;
            },
            element =>
            {
                var control = (VideoOperationControl)element;
                control.ViewModel = _viewModel.Page;
                Services.UiFontService.ApplyFontRecursive(control, bodyFamily, smallFamily, displayFamily);
            })
            .WithKey("info-operation");

        var body = VStack(20, descriptor, operation)
            .Margin(16, 12, 16, 12);

        return ScrollView(body)
            .Padding(0)
            .HorizontalScrollMode(ScrollingScrollMode.Disabled)
            .VerticalScrollMode(ScrollingScrollMode.Enabled);
    }
}

/// <summary>
/// 视频合集（UGC 合集）面板.
/// 合集下拉与视频卡片沿用原有 XAML 控件，滚动与列表结构由 Reactor 组装.
/// </summary>
public sealed class VideoSeasonPanel : ReactiveComponentBase
{
    private static readonly FrozenSet<string> PanelProperties = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(VideoPlayerSeasonSectionDetailViewModel.Seasons),
        nameof(VideoPlayerSeasonSectionDetailViewModel.SelectedSeason),
        nameof(VideoPlayerSeasonSectionDetailViewModel.VisibleItems),
        nameof(VideoPlayerSeasonSectionDetailViewModel.SeasonTitle),
        nameof(VideoPlayerSeasonSectionDetailViewModel.SeasonMetaText),
        nameof(VideoPlayerSeasonSectionDetailViewModel.SubscriptionButtonText),
        nameof(VideoPlayerSeasonSectionDetailViewModel.IsSubscribed),
        nameof(VideoPlayerSeasonSectionDetailViewModel.CanSubscribe),
        nameof(VideoPlayerSeasonSectionDetailViewModel.IsSubscriptionBusy),
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly VideoPlayerSeasonSectionDetailViewModel _viewModel;

    /// <summary>
    /// 分组下拉框：程序化设置 SelectedItem 期间置位，用来压住 SelectionChanged。
    /// 不加这层，updater 里赋值会同步触发一次 SelectionChanged，进而在 Render 期间执行命令.
    /// </summary>
    private bool _suppressSeasonChange;

    /// <summary>条目当前铺在哪个 ComboBox 实例上。宿主换实例（重建/重挂）后必须重铺，否则新框是空的.</summary>
    private ComboBox? _comboBox;

    /// <summary>上次铺进下拉框的 Seasons 快照。逐项按引用比对，原地 Add/Insert/Remove 也要重铺.</summary>
    private VideoSeason[]? _comboSeasons;

    private object? _lastSeasonDepKey;
    private object[] _seasonEffectDeps = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoSeasonPanel"/> class.
    /// </summary>
    public VideoSeasonPanel(VideoPlayerSeasonSectionDetailViewModel viewModel) => _viewModel = viewModel;

    /// <inheritdoc/>
    public override Element Render()
    {
        var viewModel = _viewModel;
        UsePropertySubscription(viewModel, PanelProperties);
        var colorScheme = UseColorScheme();
        var (bodyFamily, smallFamily, displayFamily) = UseUiFonts();

        var selectedSeason = viewModel.SelectedSeason;
        var (readySeason, setReadySeason) = UseState<VideoSeason?>(null);
        var isLoading = selectedSeason is not null && !ReferenceEquals(readySeason, selectedSeason);

        object seasonDepKey = selectedSeason ?? (object)string.Empty;
        if (!ReferenceEquals(_lastSeasonDepKey, seasonDepKey))
        {
            _lastSeasonDepKey = seasonDepKey;
            _seasonEffectDeps = [seasonDepKey];
        }

        // 先让加载动画完成首帧绘制，再在下一拍挂载 VirtualList（且仅 realize 视口内 ~8-15 张卡），
        // 彻底避免 600+ 集大合集在切换瞬间同步实例化全部 VideoCardControl 导致窗口未响应.
        UseEffect(
            () =>
            {
                if (selectedSeason is null)
                {
                    return () => { };
                }

                var cancelled = false;
                var dispatcher = DispatcherQueue.GetForCurrentThread();
                if (dispatcher is null)
                {
                    setReadySeason(selectedSeason);
                    return () => { };
                }

                dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    if (!cancelled)
                    {
                        setReadySeason(selectedSeason);
                    }
                });

                return () => cancelled = true;
            },
            _seasonEffectDeps);

        // 只有一个分组（绝大多数合集都只有「正片」）时就不摆下拉框，省得占位还误导.
        var showCombo = viewModel.Seasons.Count > 1;
        var comboBox = new XamlHostElement(
            () =>
            {
                var created = BuildSeasonComboBox(viewModel.Seasons, viewModel.SelectedSeason);
                created.Visibility = showCombo ? Visibility.Visible : Visibility.Collapsed;

                // 事件只在工厂里挂一次（每建一个 ComboBox 挂一条），updater 里不再挂.
                created.SelectionChanged += OnSeasonSelectionChanged;
                return created;
            },
            element =>
            {
                var box = (ComboBox)element;
                box.Visibility = showCombo ? Visibility.Visible : Visibility.Collapsed;

                // 条目重铺的条件有两条：
                // 1) 铺的框换了 —— 宿主重建/重挂会给出新的 ComboBox，只按 Seasons 引用判断的话，
                //    新框会一直是空的（旧框的条目跟着旧框一起没了，缓存却还认为"已经铺过了"）；
                // 2) Seasons 的内容变了 —— 包括原地 Add/Insert/Remove（引用不变），
                //    原先只比引用，原地追加的分组永远进不了下拉框。
                if (!ReferenceEquals(_comboBox, box) || !IsSameSeasons(viewModel.Seasons))
                {
                    _comboBox = box;
                    _comboSeasons = [.. viewModel.Seasons];
                    _suppressSeasonChange = true;
                    try
                    {
                        box.Items.Clear();
                        foreach (var season in viewModel.Seasons)
                        {
                            box.Items.Add(CreateSeasonItem(season));
                        }
                    }
                    finally
                    {
                        _suppressSeasonChange = false;
                    }
                }

                var target = box.Items
                    .OfType<ComboBoxItem>()
                    .FirstOrDefault(p => ReferenceEquals(p.Tag, viewModel.SelectedSeason))
                    ?? box.Items.FirstOrDefault();

                if (!ReferenceEquals(box.SelectedItem, target))
                {
                    _suppressSeasonChange = true;
                    try
                    {
                        box.SelectedItem = target;
                    }
                    finally
                    {
                        _suppressSeasonChange = false;
                    }
                }
            })
            .Margin(12, 8, 0, 0)
            .VAlign(VerticalAlignment.Center)
            .WithKey("season-combo");

        // 订阅按钮：只有当前视频属于可订阅合集时才出现，状态跟着 IsSubscribed 走.
        // 已订阅时套 AccentButtonStyle（系统强调色底 + 高对比文字），和「可点的新操作」区分开.
        var subscribeButton = new XamlHostElement(
            () => new Button
            {
                Content = viewModel.SubscriptionButtonText,
                FontFamily = new FontFamily(bodyFamily),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            },
            element =>
            {
                var button = (Button)element;
                button.Content = viewModel.SubscriptionButtonText;
                button.FontFamily = new FontFamily(bodyFamily);
                button.Visibility = viewModel.CanSubscribe ? Visibility.Visible : Visibility.Collapsed;
                button.IsEnabled = !viewModel.IsSubscriptionBusy;
                button.Style = viewModel.IsSubscribed
                    ? ResolveStyle("AccentButtonStyle")
                    : ResolveStyle("DefaultButtonStyle");
                button.Click -= OnSubscribeClick;
                button.Click += OnSubscribeClick;
            })
            .Margin(8, 8, 12, 0)
            .VAlign(VerticalAlignment.Center)
            .WithKey("season-subscribe");

        // 顶栏：左上是合集标题（粗）+ 集数/播放/更新时间（细），右侧订阅按钮；
        // 有多个分组时，分组下拉框放到标题下面一行（不挤在标题左边）.
        Element titleBlock = VStack(
            2,
            TextBlock(viewModel.SeasonTitle)
                .FontFamily(bodyFamily)
                .FontWeight(Microsoft.UI.Text.FontWeights.SemiBold)
                .MaxLines(1),
            TextBlock(viewModel.SeasonMetaText)
                .FontFamily(smallFamily)
                .FontSize(12)
                .Foreground(SecondaryTextBrush())
                .MaxLines(1))
            // 面板最左侧贴着边框，标题贴边会比下面卡片更靠左（用户反馈）——单独右移一点点.
            .Margin(12, 0, 0, 0);

        Element headerInner = Grid(
            new[] { GridSize.Star(), GridSize.Auto },
            new[] { GridSize.Auto },
            titleBlock.Grid(row: 0, column: 0).VAlign(VerticalAlignment.Center),
            subscribeButton.Grid(row: 0, column: 1));

        // 顶栏左右与卡片列对齐（都留 12），底边多留一点，别让标题贴着第一张卡（用户反馈：文字与卡片挨太近）.
        Element header = (viewModel.HasMultipleSections
            ? VStack(8, headerInner, comboBox)
            : VStack(0, headerInner))
            .Padding(12, 12, 12, 14);

        var items = viewModel.VisibleItems;
        var cardStyle = ResolveStyle("PlayerSeasonVideoCardStyle");
        var fontKey = (bodyFamily, smallFamily, displayFamily);

        // 用 VirtualList 做真虚拟化：大合集（如 600+ 集）只构建视口内可见的十几张 VideoCardControl，
        // 滚出屏幕自动回收，避免原来的 VStack 全量铺卡卡死 UI 线程（elements=1265）.
        // PlayerSeasonVideoCardStyle 固定高 86 + 底部间距 8 = 94.
        Element body;
        if (isLoading || items.Count == 0)
        {
            body = BuildSeasonLoadingView(bodyFamily, isLoading ? "正在加载合集…" : "暂无合集视频", isLoading);
        }
        else
        {
            body = VirtualList(
                items.Count,
                index =>
                {
                    if (index < 0 || index >= items.Count)
                    {
                        return Empty();
                    }

                    var itemViewModel = items[index];
                    var key = "season-card-" + itemViewModel.Data.Identifier.Id;
                    var bottomMargin = index == items.Count - 1 ? 12 : 8;
                    return Memo((itemViewModel, colorScheme, bodyFamily, smallFamily, displayFamily, bottomMargin), () => new XamlHostElement(
                            () =>
                            {
                                var control = new VideoCardControl { Style = cardStyle, ViewModel = itemViewModel, Tag = fontKey };
                                control.Loaded += (_, _) => Services.UiFontService.ApplyFontRecursive(control, bodyFamily, smallFamily, displayFamily);
                                return control;
                            },
                            element =>
                            {
                                var control = (VideoCardControl)element;
                                if (!ReferenceEquals(control.Style, cardStyle))
                                {
                                    control.Style = cardStyle;
                                }

                                if (!ReferenceEquals(control.ViewModel, itemViewModel))
                                {
                                    control.ViewModel = itemViewModel;
                                }

                                if (!Equals(control.Tag, fontKey))
                                {
                                    control.Tag = fontKey;
                                    Services.UiFontService.ApplyFontRecursive(control, bodyFamily, smallFamily, displayFamily);
                                }
                            })
                        .Margin(12, 0, 12, bottomMargin)
                        .WithKey(key));
                },
                index => index >= 0 && index < items.Count ? "season-card-" + items[index].Data.Identifier.Id : $"season-out-{index}",
                estimatedItemHeight: 94,
                spacing: 0);
        }

        return Grid(
            [GridSize.Star()],
            new[] { GridSize.Auto, GridSize.Star() },
            header.Grid(row: 0),
            body.Grid(row: 1));
    }

    private static Brush SecondaryTextBrush()
        => Application.Current.Resources.TryGetValue("TextFillColorSecondaryBrush", out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    /// <summary>
    /// 判断当前 Seasons 是否与上次铺进下拉框的那份一致。
    /// 逐项按引用比（合集对象是不可变的，一次解析出来就不再变），这样原地 Add/Insert/Remove 也能被发现.
    /// </summary>
    private bool IsSameSeasons(IReadOnlyList<VideoSeason> seasons)
    {
        if (_comboSeasons is null || _comboSeasons.Length != seasons.Count)
        {
            return false;
        }

        for (var i = 0; i < _comboSeasons.Length; i++)
        {
            if (!ReferenceEquals(_comboSeasons[i], seasons[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static Element BuildSeasonLoadingView(string fontFamily, string text, bool showSpinner)
    {
        if (!showSpinner)
        {
            return TextBlock(text)
                .FontFamily(fontFamily)
                .FontSize(13)
                .Foreground(SecondaryTextBrush())
                .HAlign(HorizontalAlignment.Center)
                .VAlign(VerticalAlignment.Center)
                .IsHitTestVisible(false);
        }

        var ring = new XamlHostElement(
                () => new ProgressRing
                {
                    Width = 28,
                    Height = 28,
                    IsActive = true,
                },
                element =>
                {
                    if (element is ProgressRing progressRing && !progressRing.IsActive)
                    {
                        progressRing.IsActive = true;
                    }
                })
            .HAlign(HorizontalAlignment.Center)
            .WithKey("season-loading-ring");

        return VStack(
                10,
                ring,
                TextBlock(text)
                    .FontFamily(fontFamily)
                    .FontSize(13)
                    .Foreground(SecondaryTextBrush())
                    .HAlign(HorizontalAlignment.Center))
            .HAlign(HorizontalAlignment.Center)
            .VAlign(VerticalAlignment.Center)
            .IsHitTestVisible(false);
    }

    private void OnSubscribeClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.ToggleSubscriptionCommand.CanExecute(null))
        {
            _viewModel.ToggleSubscriptionCommand.Execute(null);
        }
    }

    /// <summary>
    /// 分组下拉框的选中变化：只在用户真的换了分组时执行命令。
    /// 程序化赋值（updater 里回填 SelectedItem）会被 <see cref="_suppressSeasonChange"/> 压住，
    /// 避免在 Render 期间同步执行命令、也避免同一次刷新里重复触发.
    /// </summary>
    private void OnSeasonSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSeasonChange)
        {
            return;
        }

        if (sender is ComboBox { SelectedItem: ComboBoxItem { Tag: VideoSeason season } }
            && !ReferenceEquals(season, _viewModel.SelectedSeason))
        {
            _viewModel.ChangeSeasonCommand.Execute(season);
        }
    }

    private static ComboBox BuildSeasonComboBox(IEnumerable<VideoSeason> seasons, VideoSeason? selected)
    {
        // DisplayMemberPath 走传统 Binding，POCO 没有 ICustomProperty 会显示成空白，
        // 所以每项包一个 ComboBoxItem，文字直接写 Content，选中项靠 Tag 回查.
        var box = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var season in seasons)
        {
            box.Items.Add(CreateSeasonItem(season));
        }

        box.SelectedItem = box.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(p => ReferenceEquals(p.Tag, selected))
            ?? box.Items.FirstOrDefault();
        return box;
    }

    private static ComboBoxItem CreateSeasonItem(VideoSeason season)
        => new() { Content = season.Title, Tag = season };

    private static Style ResolveStyle(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Style style ? style : null!;
}

/// <summary>
/// 播放列表（合订集）面板.
/// 卡片沿用原有 XAML 控件，列表结构由 Reactor 组装.
/// </summary>
public sealed class VideoPlaylistPanel : ReactiveComponentBase
{
    private readonly VideoPlayerPlaylistSectionDetailViewModel _viewModel;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoPlaylistPanel"/> class.
    /// </summary>
    public VideoPlaylistPanel(VideoPlayerPlaylistSectionDetailViewModel viewModel) => _viewModel = viewModel;

    /// <inheritdoc/>
    public override Element Render()
    {
        var viewModel = _viewModel;
        UsePropertySubscription(viewModel, nameof(VideoPlayerPlaylistSectionDetailViewModel.Items));
        var colorScheme = UseColorScheme();
        var (bodyFamily, smallFamily, displayFamily) = UseUiFonts();
        var items = viewModel.Items;
        var cardStyle = ResolveStyle("PlayerPlaylistVideoCardStyle");
        var fontKey = (bodyFamily, smallFamily, displayFamily);

        // 与 VideoSeasonPanel 同步改为 VirtualList 真虚拟化，避免大播放列表一次性构建全部 VideoCardControl 卡死 UI 线程.
        // PlayerPlaylistVideoCardStyle 固定高 98 + 底部间距 8 = 106.
        return VirtualList(
            items.Count,
            index =>
            {
                if (index < 0 || index >= items.Count)
                {
                    return Empty();
                }

                var itemViewModel = items[index];
                var key = "playlist-card-" + itemViewModel.Data.Identifier.Id;
                var topMargin = index == 0 ? 12 : 0;
                var bottomMargin = index == items.Count - 1 ? 12 : 8;
                return Memo((itemViewModel, colorScheme, bodyFamily, smallFamily, displayFamily, topMargin, bottomMargin), () => new XamlHostElement(
                        () =>
                        {
                            var control = new VideoCardControl { Style = cardStyle, ViewModel = itemViewModel, Tag = fontKey };
                            control.Loaded += (_, _) => Services.UiFontService.ApplyFontRecursive(control, bodyFamily, smallFamily, displayFamily);
                            return control;
                        },
                        element =>
                        {
                            var control = (VideoCardControl)element;
                            if (!ReferenceEquals(control.Style, cardStyle))
                            {
                                control.Style = cardStyle;
                            }

                            if (!ReferenceEquals(control.ViewModel, itemViewModel))
                            {
                                control.ViewModel = itemViewModel;
                            }

                            if (!Equals(control.Tag, fontKey))
                            {
                                control.Tag = fontKey;
                                Services.UiFontService.ApplyFontRecursive(control, bodyFamily, smallFamily, displayFamily);
                            }
                        })
                    .Margin(12, topMargin, 12, bottomMargin)
                    .WithKey(key));
            },
            index => index >= 0 && index < items.Count ? "playlist-card-" + items[index].Data.Identifier.Id : $"playlist-out-{index}",
            estimatedItemHeight: 106,
            spacing: 0);
    }

    private static Style ResolveStyle(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Style style ? style : null!;
}

