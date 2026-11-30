// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.ViewModels.Components;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 播放器侧栏「章节」面板.
/// <para>
/// 每张章节卡片：封面用该章节首帧截图（view_points 的 imgUrl），下面是标题与时间段；
/// 点整张卡片跳到该章节开头（进度条上的章节点是同一份数据）。
/// </para>
/// </summary>
public sealed class VideoChapterPanel : Component
{
    private readonly VideoPlayerChapterSectionDetailViewModel _viewModel;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoChapterPanel"/> class.
    /// </summary>
    /// <param name="viewModel">章节列表视图模型.</param>
    public VideoChapterPanel(VideoPlayerChapterSectionDetailViewModel viewModel) => _viewModel = viewModel;

    /// <inheritdoc/>
    public override Element Render()
    {
        var viewModel = UseObservableTree(_viewModel);
        var cards = new List<Element>(viewModel.Items.Count);

        foreach (var chapter in viewModel.Items)
        {
            var item = chapter;
            cards.Add(new XamlHostElement(
                () => BuildChapterCard(item, () => _viewModel.SeekCommand.Execute(item)),

                // 这里不能再挂 Click：BuildChapterCard 里已经挂过一次（本卡自己的 onClick），
                // 而 Reactor 每次重渲染都会再跑一遍这个回调，Click 又没有 -=，
                // 结果点一次卡片会 Seek 好几次（日志里一次点击蹦出多条「章节：跳到 …」）.
                // 需要一个「元素已存在」钩子的话只做幂等的属性同步，绝不注册事件.
                _ => { })
            {
                TypeKey = "chapter-" + item.Index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }
                .Margin(0, 0, 0, 8));
        }

        var list = ScrollView(VStack(0, [.. cards]).Padding(12, 0, 12, 12))
            .Padding(0)
            .VerticalScrollMode(ScrollingScrollMode.Enabled);

        return list;
    }

    private static Button BuildChapterCard(VideoChapter chapter, Action onClick)
    {
        var cover = new BasicCoverImage
        {
            Source = string.IsNullOrEmpty(chapter.ImageUrl) ? null : new Uri(chapter.ImageUrl),
            Height = 68,
            Width = 120,
            // 必须给解码宽度：BasicCoverImage 是按 DecodeWidth/DecodeHeight 建 CanvasImageSource 的，
            // 留 0 的话画布是 0×0，控件在但图永远是空的（2026-11-30 实测：章节卡片一片灰）.
            DecodeWidth = 240,
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        var title = new TextBlock
        {
            Text = chapter.Title,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        };

        var time = new TextBlock
        {
            Text = chapter.TimeRangeText + " · " + chapter.DurationText,
            FontSize = 12,
            Foreground = ResolveBrush("TextFillColorSecondaryBrush"),
        };

        var info = new StackPanel { Spacing = 4, Margin = new Thickness(10, 0, 0, 0) };
        info.Children.Add(title);
        info.Children.Add(time);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Microsoft.UI.Xaml.Controls.Grid.SetColumn(info, 1);
        grid.Children.Add(cover);
        grid.Children.Add(info);

        var button = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8),
            Background = ResolveBrush("CardBackgroundFillColorDefaultBrush"),
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    private static Brush ResolveBrush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
}
