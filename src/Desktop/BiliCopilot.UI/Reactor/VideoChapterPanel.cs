// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.ViewModels.Components;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Reactor.Hooks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 播放器侧栏「章节」面板.
/// <para>
/// 每张章节卡片：封面用该章节首帧截图（view_points 的 imgUrl），下面是标题与时间段；
/// 点整张卡片跳到该章节开头（进度条上的章节点是同一份数据）。
/// </para>
/// </summary>
public sealed class VideoChapterPanel : ReactiveComponentBase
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
        var viewModel = _viewModel;
        UseCollectionSubscription(viewModel.Items);
        var colorScheme = UseColorScheme();

        // 章节条目本身不可变（VideoChapter 是 record）：按 Index 做 key + 条目值比较，
        // 集合增删（追加载入的章节）时已存在的章节卡直接复用上次的 Element，不重建控件与图片.
        // 等价于原来逐项 Memo((item, colorScheme), ...)，但走 UseMemoCellsByKey 的 keyed-children
        // 复用路径（重排时按 key 保留底层控件），且不必每项再包一层 Memo.
        var cards = this.UseMemoCellsByKey(
            viewModel.Items,
            static chapter => chapter.Index,
            BuildChapterCell,
            colorScheme);

        var list = ScrollView(VStack(0, cards).Padding(12, 0, 12, 12))
            .Padding(0)
            .VerticalScrollMode(ScrollingScrollMode.Enabled);

        return list;
    }

    /// <summary>
    /// UseMemoCellsByKey 的单元格 builder（方法组，闭包只来自实例字段与条目本身）.
    /// 章节条目不可变，所以条目值相等 + Index 相同 = 元素可直接复用.
    /// </summary>
    private Element BuildChapterCell(VideoChapter item, int index)
    {
        _ = index;
        return new XamlHostElement(
            () => BuildChapterCard(item, () => _viewModel.SeekCommand.Execute(item)),

            // 这里不能再挂 Click：BuildChapterCard 里已经挂过一次（本卡自己的 onClick），
            // 而 Reactor 每次重渲染都会再跑一遍这个回调，Click 又没有 -=，
            // 结果点一次卡片会 Seek 好几次（日志里一次点击蹦出多条「章节：跳到 …」）.
            // 需要一个「元素已存在」钩子的话只做幂等的属性同步，绝不注册事件.
            _ => { })
        {
            TypeKey = "chapter-" + item.Index.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }
            .Margin(0, 0, 0, 8);
    }

    private static Button BuildChapterCard(VideoChapter chapter, Action onClick)
    {
        // 封面用普通 Image + BitmapImage：章节缩略图是 i0.hdslb.com/bfs/vchapter/ 下的直链，
        // 不需要服务端缩略参数；BasicCoverImage 那套（DecodeWidth/CanvasImageSource/磁盘缓存）
        // 在代码里 new 出来的实例上始终画不出东西（2026-11-30 实测两轮），这里直接绕开它.
        var httpsUrl = chapter.ImageUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            ? "https://" + chapter.ImageUrl[7..]
            : chapter.ImageUrl;

        var image = new Image
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };

        if (!string.IsNullOrEmpty(httpsUrl))
        {
            image.ImageOpened += (_, _) => Serilog.Log.Information("章节封面：已载入 {Url}", httpsUrl);
            image.ImageFailed += (_, e) => Serilog.Log.Warning("章节封面加载失败：{Url} —— {Reason}", httpsUrl, e.ErrorMessage);
            image.Source = new BitmapImage(new Uri(httpsUrl));
        }
        else
        {
            Serilog.Log.Information("章节封面：{Title} 没有 imgUrl", chapter.Title);
        }

        // 持续时间角标压在封面右下角.
        var durationBadge = new Border
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Black) { Opacity = 0.72 },
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(4, 1, 4, 2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 4, 4),
            Child = new TextBlock
            {
                Text = chapter.DurationText,
                FontSize = 11,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            },
        };

        var coverHost = new Grid
        {
            Width = 120,
            Height = 68,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = ResolveBrush("ControlFillColorDefaultBrush"),
        };
        coverHost.Children.Add(image);
        coverHost.Children.Add(durationBadge);

        var cover = new Border
        {
            CornerRadius = new CornerRadius(4),
            Child = coverHost,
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
            Text = chapter.TimeRangeText,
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
