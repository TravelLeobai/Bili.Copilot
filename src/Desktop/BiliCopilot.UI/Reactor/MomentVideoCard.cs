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
/// 用 Reactor 重写的动态视频卡片.
/// 版式由 Reactor 排；头像按钮、封面、点赞/评论面板、更多按钮仍用现成的 XAML 控件.
/// </summary>
public sealed class MomentVideoCard : ReactiveComponentBase
{
    private readonly MomentItemViewModel _viewModel;
    private readonly bool _preserveCoverAspectRatio;
    private readonly MomentPrefetchBadgeHandle? _prefetchBadge;

    /// <summary>
    /// Initializes a new instance of the <see cref="MomentVideoCard"/> class.
    /// </summary>
    public MomentVideoCard(
        MomentItemViewModel viewModel,
        bool preserveCoverAspectRatio,
        MomentPrefetchBadgeHandle? prefetchBadge = null)
    {
        _viewModel = viewModel;
        _preserveCoverAspectRatio = preserveCoverAspectRatio;
        _prefetchBadge = prefetchBadge;
    }

    /// <inheritdoc/>
    public override Element Render()
    {
        var vm = _viewModel;
        var a11y = UseAccessibilityPreferences();
        var highContrast = a11y.HighContrast;

        // 下面这些 XamlHostElement 的头像/封面是在工厂里按「当前条目」建的，
        // 而 Reactor 复用宿主元素时不会再调工厂。列表把卡片回收给另一条动态时，
        // 就会把上一条的头像和封面留在卡片上（刷新后串图就是这个原因）。
        // TypeKey 参与 Reconciler 的匹配：带上条目身份后，换了条目就按「卸载 + 重新挂载」处理，
        // 工厂会重新跑一遍，图片也就跟着换成新的.
        var typeKeySuffix = vm.Data.Id ?? string.Empty;

        var userButton = new XamlHostElement(
            () =>
            {
                var button = new Button
                {
                    Command = vm.ShowUserSpaceCommand,
                    Content = new BasicCoverImage
                    {
                        Source = vm.Avatar,
                        Width = 36,
                        Height = 36,
                        CornerRadius = new CornerRadius(18),
                        DecodeWidth = 100,
                    },
                };
                button.Style = Application.Current.Resources.TryGetValue("AvatarButtonStyle", out var style) ? style as Style : null;
                return button;
            },
            _ => { })
            {
            TypeKey = "moment-video-avatar-" + typeKeySuffix,
        }
            .Size(36, 36)
            .VAlign(VerticalAlignment.Center);

        Element header = Grid(
            new[] { GridSize.Auto, GridSize.Star(), GridSize.Auto },
            new[] { GridSize.Auto },
            userButton.Grid(row: 0, column: 0),
            VStack(
                2,
                TextBlock(vm.Author ?? string.Empty).MaxLines(1),
                TextBlock(vm.Tip ?? string.Empty)
                    .FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString())
                    .FontSize(12)
                    .Foreground(Brush("TextFillColorTertiaryBrush"))
                    .MaxLines(1))
                .Grid(row: 0, column: 1)
                .Margin(12, 0, 0, 0)
                .VAlign(VerticalAlignment.Center),
            BuildDescriptionButton(vm).Grid(row: 0, column: 2));

        Element cover = new XamlHostElement(
            () =>
            {
                var panel = new VideoCoverPanel { PreserveAspectRatio = _preserveCoverAspectRatio };
                panel.Children.Add(new BasicCoverImage
                {
                    Source = vm.VideoCover,
                    DecodeWidth = 600,
                    CornerRadius = new CornerRadius(4),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                });
                panel.Children.Add(CreateDurationBadge(vm, highContrast));
                return panel;
            },
            _ => { })
            {
            TypeKey = "moment-video-cover-" + typeKeySuffix + (highContrast ? "-hc" : string.Empty),
        }
            .HAlign(HorizontalAlignment.Stretch)
            .VAlign(VerticalAlignment.Stretch);

        // 「最近打开」原来也在右上角、同样 Margin(8)，和预取角标占同一格：预取角标后加进
        // 这个 Grid，z 更靠上，于是最近打开那张卡的「最近打开」被整个盖住。
        // 预取角标是需求钉死在右上角的，所以把「最近打开」挪到左上角（时长胶囊在左下角，不冲突）。
        Element badge;
        if (vm.IsOpenedBadgeVisible)
        {
            var openedFg = ResolveContrastBrush(
                highContrast,
                "SystemColorHighlightTextColorBrush",
                Brush("TextOnAccentFillColorPrimaryBrush"));
            var openedBg = ResolveContrastBrush(
                highContrast,
                "SystemColorHighlightColorBrush",
                Brush("AccentFillColorDefaultBrush"));
            var openedBorder = Border(
                TextBlock("最近打开")
                    .FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString())
                    .FontSize(11)
                    .Foreground(openedFg))
                .Background(openedBg)
                .CornerRadius(4)
                .Padding(7, 3, 7, 3)
                .Margin(8)
                .HAlign(HorizontalAlignment.Left)
                .VAlign(VerticalAlignment.Top);
            badge = highContrast
                ? openedBorder.WithBorder(ResolveContrastBrush(true, "SystemColorWindowTextColorBrush", openedFg), 1)
                : openedBorder;
        }
        else
        {
            badge = TextBlock(string.Empty);
        }

        // 预取角标：挂在封面右上角（独占这一角，不与「最近打开」重叠）.
        Element? prefetchBadge = _prefetchBadge is null
            ? null
            : new XamlHostElement(
                () => _prefetchBadge.Build(),
                _ => { })
            {
                TypeKey = "moment-video-prefetch-" + typeKeySuffix,
            }
                .HAlign(HorizontalAlignment.Right)
                .VAlign(VerticalAlignment.Top);

        var coverRow = prefetchBadge is null
            ? Grid(
                new[] { GridSize.Star() },
                new[] { GridSize.Star() },
                cover,
                badge)
            : Grid(
                new[] { GridSize.Star() },
                new[] { GridSize.Star() },
                cover,
                badge,
                prefetchBadge);

        Element footer = Grid(
            new[] { GridSize.Star(), GridSize.Auto },
            new[] { GridSize.Auto },
            new XamlHostElement(
                () => new MomentItemOperationPanel { ViewModel = vm },
                _ => { })
            {
                TypeKey = "moment-video-actions-" + typeKeySuffix,
            }
                .Grid(row: 0, column: 0),
            new XamlHostElement(() => CreateOpenButton(vm), _ => { })
            {
                TypeKey = "moment-video-open-" + typeKeySuffix,
            }
                .Grid(row: 0, column: 1));

        return Grid(
            new[] { GridSize.Star() },
            new[] { GridSize.Auto, _preserveCoverAspectRatio ? GridSize.Auto : GridSize.Star(), GridSize.Auto, GridSize.Auto },
            header.Margin(0, 0, 0, 12).Grid(row: 0),
            coverRow.Margin(0, 0, 0, 12).Grid(row: 1),
            TextBlock(vm.VideoTitle ?? string.Empty)
                .FontFamily(BiliCopilot.UI.Services.UiFontService.CurrentFamilyString)
                .FontSize(13)
                .MaxLines(1)
                .HAlign(HorizontalAlignment.Left)
                .Margin(0, 0, 0, 12)
                .Grid(row: 2),
            footer.Grid(row: 3))
            .Padding(12);
    }

    private static Brush Brush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    private static UIElement CreateDurationBadge(MomentItemViewModel vm, bool highContrast)
    {
        var fg = ResolveContrastBrush(
            highContrast,
            "SystemColorWindowTextColorBrush",
            new SolidColorBrush(Microsoft.UI.Colors.White));
        var bg = ResolveContrastBrush(
            highContrast,
            "SystemColorWindowColorBrush",
            new SolidColorBrush(Microsoft.UI.Colors.Black) { Opacity = 0.6 });

        return new Border
        {
            Background = bg,
            BorderBrush = highContrast ? fg : null,
            BorderThickness = highContrast ? new Thickness(1) : new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4, 2, 4, 2),
            Margin = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = new TextBlock
            {
                Text = vm.VideoDuration ?? string.Empty,
                FontSize = 11,
                Foreground = fg,
            },
        };
    }

    private static Element BuildDescriptionButton(MomentItemViewModel vm)
        => new XamlHostElement(
            () =>
            {
                var button = new Button
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Content = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.TextDescription, FontSize = 12 },
                    Visibility = string.IsNullOrEmpty(vm.Description?.Text) ? Visibility.Collapsed : Visibility.Visible,
                };
                Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(button, "展开全文");
                var flyout = new Flyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom };
                flyout.Content = new EmoteTextBlock { Text = vm.Description, MaxWidth = 400, MaxLines = 99 };
                button.Flyout = flyout;
                return button;
            },
            _ => { })
        {
            TypeKey = "moment-video-description-" + (vm.Data.Id ?? string.Empty),
        };


    private static Button CreateOpenButton(MomentItemViewModel vm)
    {
        var button = new Button
        {
            VerticalAlignment = VerticalAlignment.Center,
            Command = vm.OpenInBroswerCommand,
            Content = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Globe, FontSize = 14 },
        };
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(button, "在浏览器打开");
        return button;
    }
}
