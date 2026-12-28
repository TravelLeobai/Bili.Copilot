// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Specialized;
using BiliCopilot.UI.Controls;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using BiliCopilot.UI.Extensions;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using static Microsoft.UI.Reactor.Factories;
using System.Collections.Frozen;
using BiliCopilot.UI.Controls.Components;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 播放器弹幕列表.
/// 卡片样式与评论卡片保持一致：头像 + 昵称 + 时间戳 + 内容 + 操作按钮.
/// </summary>
public sealed class DanmakuPanel : ReactiveComponentBase
{
    private static readonly FrozenSet<string> PanelProperties = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(VideoPlayerDanmakuSectionDetailViewModel.IsLoading),
        nameof(VideoPlayerDanmakuSectionDetailViewModel.IsEmpty),
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly VideoPlayerDanmakuSectionDetailViewModel _viewModel;
    private int _version;

    /// <summary>
    /// Initializes a new instance of the <see cref="DanmakuPanel"/> class.
    /// </summary>
    public DanmakuPanel(VideoPlayerDanmakuSectionDetailViewModel viewModel) => _viewModel = viewModel;

    /// <inheritdoc/>
    public override Element Render()
    {
        var viewModel = _viewModel;
        UsePropertySubscription(viewModel, PanelProperties);
        UseCollectionSubscription(viewModel.Items);
        UseUsersResolvedSubscription(viewModel);
        var (bodyFamily, smallFamily, _) = UseUiFonts();
        var (version, setVersion) = UseState(0);
        _ = version;

        void Refresh() => setVersion(++_version);

        var items = viewModel.Items;

        // 一次最多 400 条弹幕（VideoPlayerDanmakuSectionDetailViewModel.MaxItems）。
        // 原来是 foreach 全量铺卡：首屏就要建 400 个 Border + 头像 + 两个按钮，而且全都常驻，
        // 滚不滚都不回收。换成 VirtualList 后只建可视区那十几张，滚出去的会被回收.
        var list = VirtualList(
            items.Count,
            index =>
            {
                // VirtualList 的 item 数（渲染时的 items.Count）与这里闭包用的 items 是同一个集合；
                // 万一集合在 realize 前变短，旧索引会越界抛异常（XAML 里就是 stowed exception 0xc000027b）→ 给空元素.
                if (index < 0 || index >= items.Count)
                {
                    return Empty();
                }

                var item = items[index];
                var key = KeyOf(item);
                // 间距照搬原来那层 ScrollView(VStack(...).Padding(12,4,12,12)) + 卡片 Margin(0,0,0,8)：
                // VirtualList 自己就是滚动宿主，所以外层的 padding 摊到每张卡片上.
                // Memo 的缓存键带入用户解析结果与当前字体：昵称/头像/等级或字体变化时只重建受影响卡片，
                // 而 VirtualList 仍用稳定的 baseKey（danmaku-{Id}）复用容器.
                var memoKey = BuildCardMemoKey(key, item, bodyFamily, smallFamily);
                return Memo(memoKey, () => CreateCard(viewModel, item, Refresh, key, bodyFamily, smallFamily).Margin(12, 4, 12, 8));
            },
            index => index >= 0 && index < items.Count ? KeyOf(items[index]) : $"danmaku-out-{index}",
            estimatedItemHeight: 96,
            spacing: 0);

        Element status = viewModel.IsLoading
            ? LoadingView.Create()
            : viewModel.IsEmpty
                ? BiliCopilot.UI.Controls.EmptyStateThemeHelper.BuildReactorCard("这个视频还没有弹幕", "danmaku-empty", fontFamily: bodyFamily)
                : TextBlock(string.Empty).Height(0);
        // 状态层只负责加载/空态；空 TextBlock 若铺满 Grid 会挡住下面 VirtualList 的鼠标滚轮.
        status = status.IsHitTestVisible(false);

        return Grid(
            columns: new[] { GridSize.Star() },
            rows: new[] { GridSize.Star() },
            list.Grid(row: 0, column: 0),
            status.Grid(row: 0, column: 0));
    }

    /// <summary>
    /// 弹幕卡片的稳定 key.
    /// <para>
    /// 不带索引：屏蔽一条弹幕会把后面的索引整体前移，用索引做 key 会让整个窗口重挂。
    /// 用条目自带的进程内单调 ID：同一条弹幕在前后两次渲染里 key 不变，屏蔽/插入都不会牵连别人；
    /// 内容哈希会撞、也挡不住同用户同秒同内容的重复弹幕.
    /// </para>
    /// </summary>
    /// <param name="item">弹幕条目.</param>
    /// <returns>稳定 key.</returns>
    private static string KeyOf(DanmakuListItemViewModel item)
        => $"danmaku-{item.Id}";

    private static string BuildCardMemoKey(string baseKey, DanmakuListItemViewModel item, string bodyFamily, string smallFamily)
        => item.IsUserResolved
            ? $"{baseKey}|r|{item.UserName}|{item.Avatar?.OriginalString}|{item.Level}|{item.SenderTag}|{item.IsLiked}|{item.LikeCount}|{bodyFamily}|{smallFamily}"
            : $"{baseKey}|{item.IsLiked}|{item.LikeCount}|{bodyFamily}|{smallFamily}";

    private static Element CreateCard(
        VideoPlayerDanmakuSectionDetailViewModel viewModel,
        DanmakuListItemViewModel item,
        Action refresh,
        string key,
        string bodyFamily,
        string smallFamily)
    {
        var avatarUrl = item.Avatar?.ToString();
        Element avatar;
        if (string.IsNullOrEmpty(avatarUrl))
        {
            // 匿名/未解析出头像的弹幕：按发送者 id 用 DevWinUI 的 Gravatar 生成稳定且互不相同的头像.
            var gravatarId = !string.IsNullOrWhiteSpace(item.Uid) && item.Uid != "0"
                ? item.Uid
                : !string.IsNullOrWhiteSpace(item.DmId) ? item.DmId : item.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var gravatar = new XamlHostElement(
                () =>
                {
                    var control = new DevWinUI.Gravatar
                    {
                        Id = gravatarId,
                        Width = 36,
                        Height = 36,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        VerticalAlignment = VerticalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        VerticalContentAlignment = VerticalAlignment.Stretch,
                        CornerRadius = new CornerRadius(18),
                        IsTabStop = false,
                    };
                    AlignGravatarContent(control);
                    return control;
                },
                element =>
                {
                    var control = (DevWinUI.Gravatar)element;
                    control.Id = gravatarId;
                    AlignGravatarContent(control);
                })
                .Width(36)
                .Height(36)
                .AccessibilityHidden();
            avatar = Border(gravatar)
                .Size(36, 36)
                .CornerRadius(18)
                .Background(ResolveBrush("CardBackgroundFillColorSecondaryBrush"))
                .AccessibilityHidden();
        }
        else
        {
            // 有真实头像的也统一走 BasicCoverImage，加载期同样显示 Shimmer.
            var avatarUri = item.Avatar;
            var avatarHost = new XamlHostElement(
                () => new BasicCoverImage
                {
                    Width = 36,
                    Height = 36,
                    CornerRadius = new CornerRadius(18),
                    DecodeWidth = 72,
                    IsShimmerEnabled = true,
                    Source = avatarUri,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                },
                element => ((BasicCoverImage)element).Source = item.Avatar)
                .Size(36, 36)
                .AccessibilityHidden();
            avatar = Border(avatarHost)
                .Size(36, 36)
                .CornerRadius(18)
                .AccessibilityHidden();
        }

        var nameBlock = TextBlock(item.UserName)
            .FontFamily(bodyFamily)
            .FontSize(13)
            .SemiBold()
            .TextTrimming(TextTrimming.CharacterEllipsis)
            .MaxWidth(150)
            .VAlign(VerticalAlignment.Center);

        var senderTagBadge = !string.IsNullOrEmpty(item.SenderTag)
            ? Border(
                TextBlock(item.SenderTag)
                    .FontFamily(smallFamily)
                    .FontSize(9)
                    .Foreground(ResolveBrush("AccentTextFillColorPrimaryBrush")))
                .CornerRadius(3)
                .Padding(4, 0, 4, 0)
                .Margin(6, 0, 0, 0)
                .WithBorder(ResolveBrush("AccentFillColorDefaultBrush"), 1)
                .VAlign(VerticalAlignment.Center)
            : (Element)Empty();

        var levelBadge = item.Level > 0
            ? Border(
                TextBlock(item.LevelText)
                    .FontFamily(smallFamily)
                    .FontSize(9)
                    .Foreground(ResolveBrush("TextFillColorSecondaryBrush")))
                .CornerRadius(3)
                .Padding(4, 0, 4, 0)
                .Margin(6, 0, 0, 0)
                .WithBorder(ResolveBrush("CardStrokeColorDefaultBrush"), 1)
                .VAlign(VerticalAlignment.Center)
            : (Element)Empty();

        var timeButton = Button(
            TextBlock(item.TimeText).FontFamily(smallFamily).FontSize(11),
            () => viewModel.SeekCommand.Execute(item))
            .AutomationName($"跳转到 {item.TimeText}")
            .SubtleButton()
            .Padding(6, 2, 6, 2);

        var nameRow = Grid(
            columns: new[] { GridSize.Auto, GridSize.Auto, GridSize.Auto, GridSize.Star(), GridSize.Auto },
            rows: new[] { GridSize.Auto },
            nameBlock.Grid(row: 0, column: 0),
            senderTagBadge.Grid(row: 0, column: 1),
            levelBadge.Grid(row: 0, column: 2),
            TextBlock(string.Empty).Grid(row: 0, column: 3),
            timeButton.Grid(row: 0, column: 4));

        var content = TextBlock(item.Content)
            .FontFamily(bodyFamily)
            .FontSize(13)
            .TextWrapping(TextWrapping.Wrap)
            .Margin(0, 4, 0, 0);

        var likeButton = new XamlHostElement(
            () =>
            {
                var label = new TextBlock
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 12,
                };
                var icon = new FluentIcons.WinUI.SymbolIcon
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 12,
                    Symbol = FluentIcons.Common.Symbol.ThumbLike,
                };
                var panel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                };
                panel.Children.Add(icon);
                panel.Children.Add(label);

                var btn = new ToggleButton
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Content = panel,
                    Tag = (icon, label, (DanmakuListItemViewModel?)null),
                };
                LikeButtonWeightAnimator.Attach(btn, label);
                btn.Click += (_, _) =>
                {
                    if (btn.Tag is ValueTuple<FluentIcons.WinUI.SymbolIcon, TextBlock, DanmakuListItemViewModel?> state
                        && state.Item3 is { } target)
                    {
                        viewModel.ToggleLikeCommand.Execute(target);
                        refresh();
                    }
                };
                return btn;
            },
            element =>
            {
                var btn = (ToggleButton)element;
                if (btn.Tag is ValueTuple<FluentIcons.WinUI.SymbolIcon, TextBlock, DanmakuListItemViewModel?> state)
                {
                    btn.Tag = (state.Item1, state.Item2, item);
                    btn.IsChecked = item.IsLiked;
                    btn.IsEnabled = !string.IsNullOrWhiteSpace(item.DmId);
                    state.Item1.IconVariant = item.IsLiked
                        ? FluentIcons.Common.IconVariant.Filled
                        : FluentIcons.Common.IconVariant.Regular;
                    state.Item2.Text = item.LikeCount > 0
                        ? item.LikeCount.ToString()
                        : (item.IsLiked ? "已赞" : "点赞");
                    if (!string.IsNullOrEmpty(smallFamily))
                    {
                        state.Item2.FontFamily = new FontFamily(smallFamily);
                    }
                }
            })
            .Height(32)
            .AutomationName("点赞");

        var blockButton = new XamlHostElement(
            () =>
            {
                var label = new TextBlock
                {
                    Text = "屏蔽",
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 12,
                };
                var icon = new FluentIcons.WinUI.SymbolIcon
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 12,
                    Symbol = FluentIcons.Common.Symbol.Prohibited,
                };
                var panel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                };
                panel.Children.Add(icon);
                panel.Children.Add(label);

                var btn = new Microsoft.UI.Xaml.Controls.Button
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Content = panel,
                    Tag = (label, (DanmakuListItemViewModel?)null),
                };
                LikeButtonWeightAnimator.Attach(btn, label);
                btn.Click += (_, _) =>
                {
                    if (btn.Tag is ValueTuple<TextBlock, DanmakuListItemViewModel?> state
                        && state.Item2 is { } target)
                    {
                        viewModel.BlockCommand.Execute(target);
                        refresh();
                    }
                };
                return btn;
            },
            element =>
            {
                var btn = (Microsoft.UI.Xaml.Controls.Button)element;
                if (btn.Tag is ValueTuple<TextBlock, DanmakuListItemViewModel?> state)
                {
                    btn.Tag = (state.Item1, item);
                    if (!string.IsNullOrEmpty(smallFamily))
                    {
                        state.Item1.FontFamily = new FontFamily(smallFamily);
                    }
                }
            })
            .Height(32)
            .AutomationName("屏蔽");

        var actionRow = Grid(
            columns: new[] { GridSize.Auto, GridSize.Star(), GridSize.Auto },
            rows: new[] { GridSize.Auto },
            likeButton.Grid(row: 0, column: 0).VAlign(VerticalAlignment.Center),
            TextBlock(string.Empty).Grid(row: 0, column: 1),
            blockButton.Grid(row: 0, column: 2).VAlign(VerticalAlignment.Center))
            .Margin(0, 6, 0, 0);
        var body = Grid(
            columns: new[] { GridSize.Star() },
            rows: new[] { GridSize.Auto, GridSize.Auto, GridSize.Auto },
            nameRow.Grid(row: 0, column: 0),
            content.Grid(row: 1, column: 0),
            actionRow.Grid(row: 2, column: 0));

        return Border(
            Grid(
                columns: new[] { GridSize.Auto, GridSize.Star() },
                rows: new[] { GridSize.Auto },
                avatar.Grid(row: 0, column: 0).VAlign(VerticalAlignment.Top).Margin(0, 0, 10, 0),
                body.Grid(row: 0, column: 1)))
            .Background(ResolveBrush("CardBackgroundFillColorDefaultBrush"))
            .CornerRadius(4)
            .Padding(12)
            .Margin(0, 0, 0, 8)
            .WithKey(key);
    }

    private void UseUsersResolvedSubscription(VideoPlayerDanmakuSectionDetailViewModel viewModel)
    {
        var (version, setVersion) = UseState(0);
        _ = version;
        UseEffect(
            () =>
            {
                void OnUsersResolved(object? sender, EventArgs e) => BumpSubscriptionVersion(setVersion);
                viewModel.UsersResolved += OnUsersResolved;
                viewModel.ItemStateChanged += OnUsersResolved;
                return () =>
                {
                    viewModel.UsersResolved -= OnUsersResolved;
                    viewModel.ItemStateChanged -= OnUsersResolved;
                };
            },
            viewModel);
    }

    private static void AlignGravatarContent(DevWinUI.Gravatar control)
    {
        if (control.Content is FrameworkElement content)
        {
            content.HorizontalAlignment = HorizontalAlignment.Stretch;
            content.VerticalAlignment = VerticalAlignment.Stretch;
        }
    }

    private static Brush ResolveBrush(string name)
    {
        if (Application.Current.Resources.TryGetValue(name, out var value) && value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }
}
