// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Components;
using BiliCopilot.UI.Controls.Player;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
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
                    Margin = new Thickness(12, 8, 12, 0),
                    IsOn = viewModel.OnlyIndex,
                };
                control.Toggled += OnToggleToggled;
                return control;
            },
            element =>
            {
                var control = (ToggleSwitch)element;

                // 程序化赋值也会触发 Toggled；只有值真的不同才写，避免 UI→VM→UI 的抖振.
                if (control.IsOn != viewModel.OnlyIndex)
                {
                    control.IsOn = viewModel.OnlyIndex;
                }
            })
            .WithKey("parts-toggle");

        Element body = viewModel.OnlyIndex
            ? BuildIndexGrid(viewModel, colorScheme)
            : BuildList(viewModel, colorScheme);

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

    private static Element BuildList(VideoPlayerPartSectionDetailViewModel viewModel, object colorScheme)
    {
        var rows = new List<Element>();
        foreach (var part in viewModel.Parts)
        {
            var isCurrent = viewModel.SelectedPart is not null
                && viewModel.SelectedPart.Identifier.Id == part.Identifier.Id;
            var partId = part.Identifier.Id;

            // Memo(key, factory)：选中分集时只有「旧选中 + 新选中」两行的 key 变化，
            // 其余行同 key 直接跳过 factory 与子树 diff（原来每次点分集都会把全部分集行重建一遍）.
            // key 里带上标题/时长/序号：同一部视频刷新后内容变了 key 也会变，不会留旧行.
            rows.Add(Memo((partId, part.Index, part.Identifier.Title, part.Duration, isCurrent, colorScheme), () =>
            {
                var title = TextBlock(part.Identifier.Title)
                    .FontSize(13)
                    .VAlign(VerticalAlignment.Center);

                var duration = TextBlock(FormatDuration(TimeSpan.FromSeconds(part.Duration)))
                    .FontSize(11)
                    .Opacity(0.6)
                    .VAlign(VerticalAlignment.Center)
                    .Grid(column: 1);

                var content = Grid(
                    columns: new[] { GridSize.Star(), GridSize.Auto },
                    rows: new[] { GridSize.Auto },
                    title.Grid(column: 0),
                    duration);

                var element = (Element)Border(content)
                    .Background(ResolveBrush(isCurrent ? "AccentFillColorDefaultBrush" : "CardBackgroundFillColorDefaultBrush"))
                    .CornerRadius(4)
                    .Padding(12, 8, 12, 8)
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

    private static Element BuildIndexGrid(VideoPlayerPartSectionDetailViewModel viewModel, object colorScheme)
    {
        // 序号模式下用小方块铺开，等价于 XAML 里的 UniformGridLayout.
        const int columns = 8;
        var cells = new List<Element>();
        foreach (var part in viewModel.Parts)
        {
            var isCurrent = viewModel.SelectedPart is not null
                && viewModel.SelectedPart.Identifier.Id == part.Identifier.Id;
            var partId = part.Identifier.Id;

            // 与列表模式同理：选中变化只重建受影响的两格.
            cells.Add(Memo((partId, part.Index, isCurrent, colorScheme), () =>
            {
                var text = TextBlock(part.Index.ToString())
                    .FontSize(14)
                    .FontWeight(FontWeights.Bold)
                    .HAlign(HorizontalAlignment.Center)
                    .VAlign(VerticalAlignment.Center);

                var element = (Element)Border(text)
                    .Background(ResolveBrush(isCurrent ? "AccentFillColorDefaultBrush" : "CardBackgroundFillColorDefaultBrush"))
                    .CornerRadius(4)
                    .Height(40)
                    .Margin(0, 0, 8, 8)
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
public sealed class VideoInfoPanel : Component
{
    private readonly VideoPlayerInfoSectionDetailViewModel _viewModel;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoInfoPanel"/> class.
    /// </summary>
    public VideoInfoPanel(VideoPlayerInfoSectionDetailViewModel viewModel) => _viewModel = viewModel;

    /// <inheritdoc/>
    public override Element Render()
    {
        // 这里原来整树订阅了 _viewModel（VideoPlayerInfoSectionDetailViewModel），
        // 而它的 Page 是 VideoConnectorViewModel —— tree 订阅会顺着对象图把整页都订上，
        // 结果是「播放器任意一页的属性变化」都让这个面板重渲染。
        // 本面板 Render 里只读 _viewModel.Page（一个实例引用，用于传给两个 XAML 控件），
        // 没有任何会变的标量；控件内部自己绑 VM。所以这里不需要任何订阅.
        var descriptor = new XamlHostElement(
            () => new VideoDescriptorControl { ViewModel = _viewModel.Page },
            element => ((VideoDescriptorControl)element).ViewModel = _viewModel.Page)
            .WithKey("info-descriptor");

        var operation = new XamlHostElement(
            () => new VideoOperationControl { ViewModel = _viewModel.Page },
            element => ((VideoOperationControl)element).ViewModel = _viewModel.Page)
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

    /// <summary>上次触发补载时的滚动偏移，用来保证"用户真的又滚了一段"才继续补.</summary>
    private double _lastTriggerOffset = -1d;

    /// <summary>已经挂过事件的那个 ScrollView.</summary>
    private ScrollView? _scrollView;

    /// <summary>
    /// 分组下拉框：程序化设置 SelectedItem 期间置位，用来压住 SelectionChanged。
    /// 不加这层，updater 里赋值会同步触发一次 SelectionChanged，进而在 Render 期间执行命令.
    /// </summary>
    private bool _suppressSeasonChange;

    /// <summary>条目当前铺在哪个 ComboBox 实例上。宿主换实例（重建/重挂）后必须重铺，否则新框是空的.</summary>
    private ComboBox? _comboBox;

    /// <summary>上次铺进下拉框的 Seasons 快照。逐项按引用比对，原地 Add/Insert/Remove 也要重铺.</summary>
    private VideoSeason[]? _comboSeasons;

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
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            },
            element =>
            {
                var button = (Button)element;
                button.Content = viewModel.SubscriptionButtonText;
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
                .FontWeight(Microsoft.UI.Text.FontWeights.SemiBold)
                .MaxLines(1),
            TextBlock(viewModel.SeasonMetaText)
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

        var cards = new List<Element>();
        foreach (var item in viewModel.VisibleItems)
        {
            var itemViewModel = item;

            // 合集分页每补 6 张就重渲染一次：按条目实例做 key，已铺过的卡片直接复用元素，
            // 新一批只构建新增的那 6 张，不会每次把全部可见卡片重建（XAML 宿主 + 样式解析）.
            var card = Memo((itemViewModel, colorScheme), () => new XamlHostElement(
                    () => BuildCard(itemViewModel, "PlayerSeasonVideoCardStyle"),
                    element =>
                    {
                        var control = (VideoCardControl)element;
                        control.Style = ResolveStyle("PlayerSeasonVideoCardStyle");
                        control.ViewModel = itemViewModel;
                    })
                .Margin(0, 0, 0, 8)
                .WithKey("season-card-" + itemViewModel.Data.Identifier.Id));
            cards.Add(card);
        }

        // 底部哨兵：挂到外层 ScrollView 的 ViewChanged 上，只有用户滚到底才补 6 张.
        // 不能用 EffectiveViewportChanged：列表刚渲染、内容还没撑开时它会连触发，
        // 会在打开面板的瞬间把整组合集都补完.
        cards.Add(new XamlHostElement(
            () => new Border { Height = 1, Opacity = 0 },
            element =>
            {
                if (_scrollView is not null)
                {
                    return;
                }

                var border = (Border)element;
                var scroll = FindAncestor<ScrollView>(border);
                if (scroll is null)
                {
                    return;
                }

                _scrollView = scroll;
                _lastTriggerOffset = -1d;
                scroll.ViewChanged += OnSeasonViewChanged;
            })
            .WithKey("season-sentinel"));

        var list = ScrollView(VStack(0, [.. cards]).Padding(12, 0, 12, 12))
            .Padding(0)
            .VerticalScrollMode(ScrollingScrollMode.Enabled);

        return Grid(
            [GridSize.Star()],
            new[] { GridSize.Auto, GridSize.Star() },
            header.Grid(row: 0),
            list.Grid(row: 1));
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

    private void OnSubscribeClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.ToggleSubscriptionCommand.CanExecute(null))
        {
            _viewModel.ToggleSubscriptionCommand.Execute(null);
        }
    }

    /// <summary>
    /// 滚到底（离尾部 8px 以内）并且比上次触发又往下滚了，就再要 6 张.
    /// </summary>
    private void OnSeasonViewChanged(ScrollView sender, object args)
    {
        var remaining = sender.ExtentHeight - sender.ViewportHeight - sender.VerticalOffset;
        if (remaining > 8)
        {
            return;
        }

        if (Math.Abs(sender.VerticalOffset - _lastTriggerOffset) < 24)
        {
            return;
        }

        _lastTriggerOffset = sender.VerticalOffset;
        _viewModel.LoadNextBatch();
    }

    /// <summary>
    /// 往上找指定类型的祖先元素.
    /// </summary>
    private static T? FindAncestor<T>(DependencyObject? element)
        where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T target)
            {
                return target;
            }

            element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element);
        }

        return null;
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

    private static VideoCardControl BuildCard(VideoItemViewModel item, string styleKey)
        => new() { Style = ResolveStyle(styleKey), ViewModel = item };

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

        var cards = new List<Element>();
        foreach (var item in viewModel.Items)
        {
            var itemViewModel = item;

            // 列表刷新/追加时按条目实例复用卡片元素：没变的条目不再重建 XAML 宿主.
            var card = Memo((itemViewModel, colorScheme), () => new XamlHostElement(
                    () => new VideoCardControl { Style = ResolveStyle("PlayerPlaylistVideoCardStyle"), ViewModel = itemViewModel },
                    element =>
                    {
                        var control = (VideoCardControl)element;
                        control.Style = ResolveStyle("PlayerPlaylistVideoCardStyle");
                        control.ViewModel = itemViewModel;
                    })
                .Margin(0, 0, 0, 8)
                .WithKey("playlist-card-" + itemViewModel.Data.Identifier.Id));
            cards.Add(card);
        }

        return ScrollView(VStack(0, [.. cards]).Padding(12))
            .Padding(0)
            .VerticalScrollMode(ScrollingScrollMode.Enabled);
    }

    private static Style ResolveStyle(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Style style ? style : null!;
}

