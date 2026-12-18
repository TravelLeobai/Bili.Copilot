// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Specialized;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using BiliCopilot.UI.Extensions;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using static Microsoft.UI.Reactor.Factories;
using System.Collections.Frozen;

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
                // Memo(key, factory)：容器回收时同一 key 返回上次构建的元素，跳过整张卡片重建；
                // 修饰符必须落在 factory 返回的元素上，不能挂在 Memo 外层（否则缓存失效）.
                return Memo(key, () => CreateCard(viewModel, item, Refresh, key).Margin(12, 4, 12, 8));
            },
            index => index >= 0 && index < items.Count ? KeyOf(items[index]) : $"danmaku-out-{index}",
            estimatedItemHeight: 96,
            spacing: 0);

        Element status = viewModel.IsLoading
            ? TextBlock("正在加载弹幕…").FontSize(12).Opacity(0.6).Margin(0, 8, 0, 0).HAlign(HorizontalAlignment.Center)
            : viewModel.IsEmpty
                ? TextBlock("这个视频还没有弹幕").FontSize(13).Opacity(0.6).Margin(0, 24, 0, 0).HAlign(HorizontalAlignment.Center)
                : TextBlock(string.Empty);

        return Grid(
            columns: new[] { GridSize.Star() },
            rows: new[] { GridSize.Auto, GridSize.Star() },
            status.Grid(row: 0, column: 0),
            list.Grid(row: 1, column: 0));
    }

    /// <summary>
    /// 弹幕卡片的稳定 key.
    /// <para>
    /// 不带索引：屏蔽一条弹幕会把后面的索引整体前移，用索引做 key 会让整个窗口重挂。
    /// 用「用户 + 时间点 + 内容哈希」：同一用户在同一秒发的不同弹幕不会被判成同一条，
    /// 而同一条弹幕在前后两次渲染里 key 不变，屏蔽/插入都不会牵连别人.
    /// </para>
    /// </summary>
    /// <param name="item">弹幕条目.</param>
    /// <returns>稳定 key.</returns>
    private static string KeyOf(DanmakuListItemViewModel item)
        => $"danmaku-{item.Uid}-{item.PositionSeconds:0.###}-{item.Content.GetHashCode()}";

    private static Element CreateCard(
        VideoPlayerDanmakuSectionDetailViewModel viewModel,
        DanmakuListItemViewModel item,
        Action refresh,
        string key)
    {
        Element avatar = string.IsNullOrEmpty(item.Avatar?.ToString())
            ? Border(
                TextBlock("弹")
                    .FontSize(12)
                    .HAlign(HorizontalAlignment.Center)
                    .VAlign(VerticalAlignment.Center))
                .Size(36, 36)
                .CornerRadius(18)
                .Background(ResolveBrush("CardBackgroundFillColorSecondaryBrush"))
                .AccessibilityHidden()
            : Border(
                Image(item.Avatar.ToString())
                    .Set(image => image.Source = SmallImageCache.Get(item.Avatar.ToString(), 36) ?? image.Source)
                    .Size(36, 36)
                    .AccessibilityHidden())
                .CornerRadius(18);

        var nameBlock = TextBlock(item.UserName)
            .FontSize(13)
            .SemiBold()
            .TextTrimming(TextTrimming.CharacterEllipsis)
            .MaxWidth(150)
            .VAlign(VerticalAlignment.Center);

        var levelBadge = item.Level > 0
            ? Border(
                TextBlock(item.LevelText)
                    .FontSize(9)
                    .Foreground(ResolveBrush("TextFillColorSecondaryBrush")))
                .CornerRadius(3)
                .Padding(4, 0, 4, 0)
                .Margin(6, 0, 0, 0)
                .WithBorder(ResolveBrush("CardStrokeColorDefaultBrush"), 1)
                .VAlign(VerticalAlignment.Center)
            : (Element)TextBlock(string.Empty);

        var timeButton = Button(
            TextBlock(item.TimeText).FontSize(11),
            () => viewModel.SeekCommand.Execute(item))
            .AutomationName($"跳转到 {item.TimeText}")
            .SubtleButton()
            .Padding(6, 2, 6, 2);

        var nameRow = Grid(
            columns: new[] { GridSize.Auto, GridSize.Auto, GridSize.Star(), GridSize.Auto },
            rows: new[] { GridSize.Auto },
            nameBlock.Grid(row: 0, column: 0),
            levelBadge.Grid(row: 0, column: 1),
            TextBlock(string.Empty).Grid(row: 0, column: 2),
            timeButton.Grid(row: 0, column: 3));

        var content = TextBlock(item.Content)
            .FontSize(13)
            .TextWrapping(TextWrapping.Wrap)
            .Margin(0, 4, 0, 0);

        var blockButton = Button(
            TextBlock("屏蔽").FontSize(11),
            () =>
            {
                viewModel.BlockCommand.Execute(item);
                refresh();
            })
            .AutomationName("屏蔽")
            .SubtleButton()
            .Padding(8, 4, 8, 4);

        var actionRow = Grid(
            columns: new[] { GridSize.Star(), GridSize.Auto },
            rows: new[] { GridSize.Auto },
            TextBlock(string.Empty).Grid(row: 0, column: 0),
            blockButton.Grid(row: 0, column: 1))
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
                return () => viewModel.UsersResolved -= OnUsersResolved;
            },
            viewModel);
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
