// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls;
using BiliCopilot.UI.Controls.Components;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 视频卡片版式.
/// </summary>
public enum VideoCardLayout
{
    /// <summary>推荐流大卡片：封面在上，信息在下的 116 高面板.</summary>
    Recommend,

    /// <summary>横向卡片：左封面右信息，用于动态等窄列表.</summary>
    Moment,
}

/// <summary>
/// 用 Reactor 重写的视频卡片内容.
/// 封面沿用 XAML 的 BasicCoverImage（它负责解码宽度和占位），版式由 Reactor 排.
/// </summary>
public sealed class VideoCardBody : ReactiveComponentBase
{
    private readonly VideoItemViewModel _viewModel;
    private readonly VideoCardLayout _layout;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoCardBody"/> class.
    /// </summary>
    public VideoCardBody(VideoItemViewModel viewModel, VideoCardLayout layout)
    {
        _viewModel = viewModel;
        _layout = layout;
    }

    /// <inheritdoc/>
    public override Element Render()
    {
        // 排序完成后只改 ViewModel 的 AI 属性，卡片容器通常会被复用，所以这里细粒度订阅这两项.
        UsePropertySubscription(_viewModel, nameof(VideoItemViewModel.IsAiRecommended));
        UsePropertySubscription(_viewModel, nameof(VideoItemViewModel.AiRecommendationText));
        return _layout == VideoCardLayout.Moment ? RenderMoment() : RenderRecommend();
    }

    private static Brush Brush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    private static string FormatCount(double? value)
    {
        var count = value ?? 0;
        return count >= 10000 ? $"{count / 10000:F1}万" : count.ToString("F0");
    }

    /// <summary>
    /// 播放量文本：接口没给数据时是 -1，这种情况不显示，别把 -1 直接摆出来.
    /// </summary>
    private static string PlayCountText(double? value)
        => value is > 0 ? $"▶ {FormatCount(value)}" : string.Empty;

    private Element Cover(double radiusTopLeft, double radiusBottomRight = 0)
    {
        var radius = radiusBottomRight > 0
            ? new CornerRadius(radiusTopLeft, radiusTopLeft, radiusBottomRight, radiusBottomRight)
            : new CornerRadius(radiusTopLeft);

        var coverHost = new XamlHostElement(
            () => new BasicCoverImage
            {
                Source = _viewModel.Cover,
                DecodeWidth = 600,
                CornerRadius = radius,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            },
            element =>
            {
                if (element is BasicCoverImage image && !Equals(image.Source, _viewModel.Cover))
                {
                    image.Source = _viewModel.Cover;
                }
            })
            .HAlign(HorizontalAlignment.Stretch)
            .VAlign(VerticalAlignment.Stretch);

        if (!_viewModel.IsAiRecommended)
        {
            return coverHost;
        }

        // AI 兴趣推荐：参考 Apple Intelligence 的流光渐变边框，只盖在封面区域，不挡点击.
        var marquee = new XamlHostElement(
            () => new AiMarqueeBorder
            {
                IsActive = true,
                StrokeThickness = new Thickness(2),
                Radius = radius,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            },
            element =>
            {
                if (element is AiMarqueeBorder border)
                {
                    border.IsActive = _viewModel.IsAiRecommended;
                }
            })
            .HAlign(HorizontalAlignment.Stretch)
            .VAlign(VerticalAlignment.Stretch)
            .WithKey("video-card-ai-marquee");

        return Grid(
            new[] { GridSize.Star() },
            new[] { GridSize.Star() },
            coverHost,
            marquee);
    }

    private Element DurationBadge(VerticalAlignment vertical, HorizontalAlignment horizontal)
        => string.IsNullOrWhiteSpace(_viewModel.Duration)
            ? TextBlock(string.Empty)
            : Border(TextBlock(_viewModel.Duration).FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString()).FontSize(11).Foreground(Brush("TextOnAccentFillColorPrimaryBrush")))
                .Background(new SolidColorBrush(Microsoft.UI.Colors.Black) { Opacity = 0.6 })
                .CornerRadius(4)
                .Padding(4, 2, 4, 2)
                .Margin(8)
                .HAlign(horizontal)
                .VAlign(vertical);

    private Element RenderRecommend()
    {
        var header = string.IsNullOrWhiteSpace(_viewModel.CollectionTitle)
            ? TextBlock(_viewModel.Author ?? string.Empty)
                .FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString())
                .FontSize(12)
                .Foreground(Brush("TextFillColorTertiaryBrush"))
                .MaxLines(1)
            : TextBlock(_viewModel.CollectionTitle)
                .FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString())
                .FontSize(12)
                .Foreground(Brush("AccentTextFillColorPrimaryBrush"))
                .MaxLines(1);

        var infoChildren = new List<Element>
        {
            header,
            TextBlock(_viewModel.Title ?? string.Empty)
                .FontFamily(BiliCopilot.UI.Services.UiFontService.CurrentFamilyString)
                .FontSize(14)
                .MaxLines(2),
        };
        if (!string.IsNullOrWhiteSpace(_viewModel.AiRecommendationText))
        {
            infoChildren.Add(
                TextBlock(_viewModel.AiRecommendationText)
                    .FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString())
                    .FontSize(11)
                    .MaxLines(2)
                    .TextWrapping(TextWrapping.Wrap)
                    .Foreground(Brush("AccentTextFillColorPrimaryBrush")));
        }

        infoChildren.Add(
            HStack(
                8,
                TextBlock(string.IsNullOrWhiteSpace(_viewModel.TagName) ? string.Empty : $"#{_viewModel.TagName}")
                    .FontSize(12)
                    .Foreground(Brush("TextFillColorTertiaryBrush"))
                    .MaxLines(1),
                TextBlock(PlayCountText(_viewModel.PlayCount))
                    .FontSize(12)
                    .Foreground(Brush("TextFillColorTertiaryBrush"))));

        var info = VStack(8, infoChildren.ToArray())
            .Padding(16, 12, 16, 12)
            .HAlign(HorizontalAlignment.Stretch);

        var reason = string.IsNullOrWhiteSpace(_viewModel.RecommendReason)
            ? (Element)TextBlock(string.Empty)
            : Border(TextBlock(_viewModel.RecommendReason).FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString()).FontSize(11).Foreground(Brush("TextOnAccentFillColorPrimaryBrush")))
                .Background(Brush("AccentFillColorTertiaryBrush"))
                .CornerRadius(4)
                .Padding(4, 2, 4, 2)
                .Margin(8)
                .HAlign(HorizontalAlignment.Left)
                .VAlign(VerticalAlignment.Bottom);

        return Grid(
            new[] { GridSize.Star() },
            new[] { GridSize.Star(), GridSize.Auto },
            Grid(
                new[] { GridSize.Star() },
                new[] { GridSize.Star() },
                Cover(4, 0),
                reason,
                DurationBadge(VerticalAlignment.Bottom, HorizontalAlignment.Right))
                .Grid(row: 0),
            info.Grid(row: 1));
    }

    private Element RenderMoment()
    {
        var info = VStack(
            6,
            TextBlock(_viewModel.Title ?? string.Empty)
                .FontFamily(BiliCopilot.UI.Services.UiFontService.CurrentFamilyString)
                .FontSize(14)
                .SemiBold()
                .MaxLines(2),
            HStack(
                12,
                TextBlock(PlayCountText(_viewModel.PlayCount))
                    .FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString())
                    .FontSize(11)
                    .Foreground(Brush("TextFillColorTertiaryBrush")),
                TextBlock(_viewModel.Author ?? string.Empty)
                    .FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString())
                    .FontSize(11)
                    .Foreground(Brush("TextFillColorTertiaryBrush"))
                    .MaxLines(1)))
            .Grid(column: 1)
            .Padding(16, 8, 12, 8)
            .VAlign(VerticalAlignment.Top);

        return Grid(
            new[] { GridSize.Px(180), GridSize.Star() },
            new[] { GridSize.Star() },
            Grid(
                new[] { GridSize.Star() },
                new[] { GridSize.Star() },
                Cover(4),
                DurationBadge(VerticalAlignment.Bottom, HorizontalAlignment.Right))
                .Grid(row: 0, column: 0),
            info.Grid(row: 0, column: 1))
            .Height(120)
            .Padding(4)
            .Background(Brush("CardBackgroundFillColorDefaultBrush"))
            .CornerRadius(4);
    }
}
