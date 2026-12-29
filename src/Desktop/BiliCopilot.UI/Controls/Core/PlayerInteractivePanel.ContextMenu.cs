// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Danmaku;
using BiliCopilot.UI.Controls.Player;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Toolkits;
using DevWinUI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace BiliCopilot.UI.Controls.Core;

/// <summary>
/// 与视频播放页交互面板相关的部分类：自定义右键菜单（不用 MenuFlyout，才能放
/// DevWinUI 的 ThemedIcon 和左侧 ElasticPill 状态条）.
/// </summary>
public sealed partial class PlayerInteractivePanel
{
    private void OnFlyoutOpened(object sender, object e)
    {
        if (ViewModel is null)
        {
            return;
        }

        ViewModel.IsPopupVisible = true;
        BuildContextMenu();
    }

    private void OnFlyoutClosed(object sender, object e)
    {
        if (ViewModel is not null)
        {
            ViewModel.IsPopupVisible = false;
        }
    }

    private void OnMenuButtonClick(object sender, RoutedEventArgs e)
    {
        var btn = sender as FrameworkElement;
        if (btn is null)
        {
            return;
        }

        var point = btn.TransformToVisual(this).TransformPoint(new Point(0, 0));
        try
        {
            FlyoutBase.GetAttachedFlyout(this)?.ShowAt(this, new FlyoutShowOptions
            {
                Position = point,
                Placement = FlyoutPlacementMode.Right,
            });
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "播放器「更多」菜单弹出失败（已忽略）");
        }
    }

    /// <summary>从顶栏设置按钮弹出与右键同一份播放器菜单（复用同一份 client-disposed 守卫）.</summary>
    /// <param name="anchor">锚点元素（设置按钮）.</param>
    internal void ShowContextMenuAt(FrameworkElement anchor)
    {
        if (!CanShowContextMenu())
        {
            Serilog.Log.Information(
                "播放器设置菜单跳过：连接中={Connecting} 已初始化={Initialized} client已释放={Disposed}",
                ViewModel?.IsConnecting,
                ViewModel?.Player?.IsPlaybackInitialized,
                ViewModel?.Client?.IsDisposed);
            return;
        }

        try
        {
            FlyoutBase.GetAttachedFlyout(this)?.ShowAt(anchor);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "播放器设置菜单弹出失败（已忽略）");
        }
    }

    private async void ReloadFromMenu()
    {
        if (ViewModel is null)
        {
            return;
        }

        try
        {
            await ViewModel.ReloadAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "播放器右键菜单重载失败（已忽略）");
        }
    }

    private void BuildContextMenu()
    {
        var vm = ViewModel;
        if (vm is null)
        {
            return;
        }

        ContextMenuPanel.Children.Clear();
        Action close = () => ContextMenuFlyout.Hide();

        // 顶部单列一栏：只放一次点击就能完成的常用动作，参照 Windows 11 右键菜单顶部工具栏.
        AddQuickActionBar(vm, close);

        AddSubmenuRow("字幕设置", PlayerMenuIcons.Subtitles, BuildSubtitleSettingsFlyout, close);
        AddSubmenuRow("弹幕设置", PlayerMenuIcons.Chat, BuildDanmakuSettingsFlyout, close);
        AddSubmenuRow(
            "空降行为",
            PlayerMenuIcons.FastForward,
            (panel, closeMenu) => BuildAdSkipBehaviorMenu(panel, closeMenu),
            close,
            active: SettingsToolkit.ReadLocalSetting(SettingNames.EnableSponsorBlock, true),
            rightText: GetAdSkipBehaviorText());

        AddSeparator();

        var cdnEnabled = CdnAccelerator.IsEnabled && CdnAccelerator.Mode != CdnReplaceMode.None;
        AddSubmenuRow(
            "CDN 优选",
            PlayerMenuIcons.Globe,
            (panel, closeMenu) => BuildCdnMenu(panel, closeMenu),
            close,
            active: cdnEnabled,
            rightText: cdnEnabled ? "已开启" : "已关闭");

        AddSeparator();

        BuildAiSkipSubmenu();

        AddSeparator();

        AddActionRow(GetPanscanText(vm.UsingPanscan), PlayerMenuIcons.Crop, () => vm.TogglePanscanCommand.Execute(default), close);

        AddSeparator();

        BuildFrameInterpolationSubmenu();
        BuildShadersSubmenu();
        BuildNvidiaSubmenu();
    }

    private void AddQuickActionBar(BiliCopilot.UI.ViewModels.Core.PlayerViewModel vm, Action close)
    {
        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            Margin = new Thickness(0, 2, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        AddQuickAction(
            bar,
            text: "重载",
            iconData: PlayerMenuIcons.Reload,
            action: ReloadFromMenu,
            close);
        AddQuickAction(
            bar,
            text: ResourceToolkit.GetLocalizedString(StringNames.Screenshot),
            iconData: PlayerMenuIcons.Screenshot,
            action: () => vm.TakeScreenshotCommand.Execute(default),
            close);
        AddQuickAction(
            bar,
            text: ResourceToolkit.GetLocalizedString(StringNames.SendDanmaku),
            iconData: PlayerMenuIcons.Send,
            action: () => vm.SendDanmakuCommand.Execute(default),
            close);
        AddQuickAction(
            bar,
            text: "属性",
            iconData: PlayerMenuIcons.Info,
            action: () => vm.ToggleStatisticsCommand.Execute(default),
            close);

        ContextMenuPanel.Children.Add(bar);
        AddSeparator();
    }

    private void AddQuickAction(
        Panel host,
        string text,
        PlayerMenuIcon iconData,
        Action action,
        Action close,
        bool enabled = true)
    {
        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        stack.Children.Add(CreateThemedIcon(iconData, active: false, size: 18));
        stack.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 66,
        });

        var button = new Button
        {
            Content = stack,
            Style = (Style)Resources["PlayerContextMenuQuickActionStyle"],
            IsEnabled = enabled,
            Width = 66,
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text);
        button.Click += (_, _) =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "播放器右键菜单顶部动作失败：{Text}", text);
            }

            close();
        };
        host.Children.Add(button);
    }

    // ---- 菜单行构建 ---------------------------------------------------------

    private void AddEnumRadioRow<T>(StackPanel panel, string text, T value, T current, Action<T> apply, Action close)
        where T : struct, Enum
        => AddRadioRow(panel, text, EqualityComparer<T>.Default.Equals(current, value), () => apply(value), close);

    private void AddRadioRow(StackPanel panel, string text, bool active, Action apply, Action close)
        => AddActionRow(panel, text, null, () =>
        {
            apply();
        }, close, active: active, closeAfter: true);

    private void AddToggleRow(StackPanel panel, string text, bool active, Action apply, Action close, bool enabled = true)
        => AddActionRow(panel, text, null, apply, close, active: active, enabled: enabled, closeAfter: true);

    private void AddActionRow(
        string text,
        PlayerMenuIcon? iconData,
        Action? action,
        Action close,
        bool active = false,
        bool enabled = true,
        bool closeAfter = true,
        string? rightText = null)
        => AddActionRow(ContextMenuPanel, text, iconData, action, close, active, enabled, closeAfter, rightText);

    private void AddActionRow(
        StackPanel panel,
        string text,
        PlayerMenuIcon? iconData,
        Action? action,
        Action close,
        bool active = false,
        bool enabled = true,
        bool closeAfter = true,
        string? rightText = null)
    {
        var button = CreateRow(text, iconData, active, enabled, hasChevron: false, rightText, showPill: !ReferenceEquals(panel, ContextMenuPanel));
        if (action is not null)
        {
            button.Click += (_, _) =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "播放器右键菜单动作失败：{Text}", text);
                }

                if (closeAfter)
                {
                    close();
                }
            };
        }

        panel.Children.Add(button);
    }

    private void AddSubmenuRow(
        string text,
        PlayerMenuIcon? iconData,
        Action<StackPanel, Action> build,
        Action closeParent,
        bool active = false,
        string? rightText = null)
        => AddSubmenuRow(ContextMenuPanel, text, iconData, build, closeParent, active, rightText);

    private void AddSubmenuRow(
        StackPanel panel,
        string text,
        PlayerMenuIcon? iconData,
        Action<StackPanel, Action> build,
        Action closeParent,
        bool active = false,
        string? rightText = null)
    {
        var button = CreateRow(text, iconData, active, enabled: true, hasChevron: true, rightText, showPill: !ReferenceEquals(panel, ContextMenuPanel));
        Flyout? flyout = null;
        var subPanel = new StackPanel { MinWidth = 240, Spacing = 0 };
        void CloseAll()
        {
            flyout?.Hide();
            closeParent();
        }

        build(subPanel, CloseAll);
        flyout = CreateContentFlyout(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = subPanel,
        });
        button.Flyout = flyout;
        panel.Children.Add(button);
    }

    private void AddSubmenuRow(
        string text,
        PlayerMenuIcon? iconData,
        Func<Flyout> createFlyout,
        Action closeParent,
        bool active = false,
        string? rightText = null)
        => AddSubmenuRow(ContextMenuPanel, text, iconData, createFlyout, closeParent, active, rightText);

    private void AddSubmenuRow(
        StackPanel panel,
        string text,
        PlayerMenuIcon? iconData,
        Func<Flyout> createFlyout,
        Action closeParent,
        bool active = false,
        string? rightText = null)
    {
        // 字幕/弹幕设置等交互式控件面板需要保持父菜单开启，方便连续调节滑块与开关.
        var button = CreateRow(text, iconData, active, enabled: true, hasChevron: true, rightText, showPill: !ReferenceEquals(panel, ContextMenuPanel));
        button.Flyout = createFlyout();
        panel.Children.Add(button);
        _ = closeParent;
    }

    private void AddInfoRow(string text, PlayerMenuIcon? iconData = null)
    {
        var row = CreateInfoRow(text, iconData);
        ContextMenuPanel.Children.Add(row);
    }

    private static void AddInfoRow(StackPanel panel, string text, PlayerMenuIcon? iconData = null)
        => panel.Children.Add(CreateInfoRow(text, iconData));

    private static void AddSeparator(StackPanel panel)
    {
        panel.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(0, 4, 0, 4),
            Background = ResolveBrush("DividerStrokeColorDefaultBrush"),
        });
    }

    private void AddSeparator() => AddSeparator(ContextMenuPanel);

    private Button CreateRow(string text, PlayerMenuIcon? iconData, bool active, bool enabled, bool hasChevron, string? rightText, bool showPill)
    {
        var hasIcon = iconData is not null;
        var grid = new Grid
        {
            ColumnSpacing = hasIcon ? 8 : (showPill ? 6 : 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(showPill ? 4 : 0) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(hasIcon ? 20 : 0) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (showPill)
        {
            var pill = new ElasticPill { IsActive = active };
            Grid.SetColumn(pill, 0);
            grid.Children.Add(pill);
        }

        if (iconData is not null)
        {
            var icon = CreateThemedIcon(iconData, active);
            Grid.SetColumn(icon, 1);
            grid.Children.Add(icon);
        }

        var label = new TextBlock
        {
            Text = text,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
        };
        Grid.SetColumn(label, 2);
        grid.Children.Add(label);

        if (!string.IsNullOrEmpty(rightText))
        {
            var right = new TextBlock
            {
                Text = rightText,
                FontSize = 12,
                Foreground = ResolveBrush("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            Grid.SetColumn(right, 3);
            grid.Children.Add(right);
        }
        else if (hasChevron)
        {
            var chevron = CreateThemedIcon(PlayerMenuIcons.Chevron, active: false, size: 12);
            chevron.Opacity = 0.6;
            Grid.SetColumn(chevron, 3);
            grid.Children.Add(chevron);
        }

        var button = new Button
        {
            Content = grid,
            Style = (Style)Resources["PlayerContextMenuRowStyle"],
            IsEnabled = enabled,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text);
        return button;
    }

    private static Grid CreateInfoRow(string text, PlayerMenuIcon? iconData)
    {
        var hasIcon = iconData is not null;
        var grid = new Grid
        {
            MinHeight = 26,
            Padding = new Thickness(6, 2, 10, 2),
            ColumnSpacing = hasIcon ? 8 : 0,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(hasIcon ? 18 : 0) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (iconData is not null)
        {
            var icon = CreateThemedIcon(iconData, active: false, size: 14);
            icon.Opacity = 0.75;
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);
        }

        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = ResolveBrush("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        return grid;
    }

    private static FrameworkElement CreateThemedIcon(PlayerMenuIcon spec, bool active, double size = 16)
    {
        ThemedIcon icon;
        if (!string.IsNullOrEmpty(spec.StyleKey)
            && Application.Current?.Resources is { } resources
            && resources.TryGetValue(spec.StyleKey, out var value)
            && value is Style style)
        {
            icon = new ThemedIcon
            {
                Style = style,
                IconType = ThemedIconTypes.Layered,
                IconColorType = ThemedIconColorType.Normal,
                IsToggled = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
        }
        else
        {
            // 按语义分层（Alt 底色 / Base 主轮廓 / Accent 强调 / AccentContrast 反色高光），不再统一叠小圆点.
            var layers = new ThemedIconLayers();
            if (!string.IsNullOrEmpty(spec.Alt))
            {
                layers.Add(new ThemedIconLayer
                {
                    LayerSize = spec.Size,
                    LayerType = ThemedIconLayerType.Alt,
                    PathData = spec.Alt,
                });
            }

            if (!string.IsNullOrEmpty(spec.AccentContrast))
            {
                layers.Add(new ThemedIconLayer
                {
                    LayerSize = spec.Size,
                    LayerType = ThemedIconLayerType.AccentContrast,
                    PathData = spec.AccentContrast,
                });
            }

            if (!string.IsNullOrEmpty(spec.Base))
            {
                layers.Add(new ThemedIconLayer
                {
                    LayerSize = spec.Size,
                    LayerType = ThemedIconLayerType.Base,
                    PathData = spec.Base,
                });
            }

            if (!string.IsNullOrEmpty(spec.Accent))
            {
                layers.Add(new ThemedIconLayer
                {
                    LayerSize = spec.Size,
                    LayerType = ThemedIconLayerType.Accent,
                    PathData = spec.Accent,
                });
            }

            var outlineData = spec.Base ?? spec.Accent ?? string.Empty;
            icon = new ThemedIcon
            {
                OutlineIconData = outlineData,
                FilledIconData = outlineData,
                IconType = ThemedIconTypes.Layered,
                IconColorType = ThemedIconColorType.Normal,
                IsToggled = true,
                IconSize = spec.Size,
                Layers = layers,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
        }

        return new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Child = icon,
        };
    }

    private Flyout CreateContentFlyout(UIElement content)
    {
        var flyout = new Flyout
        {
            Content = content,
            Placement = FlyoutPlacementMode.Right,
            FlyoutPresenterStyle = (Style)Resources["PlayerContextMenuFlyoutStyle"],
            ShouldConstrainToRootBounds = false,
        };
        return flyout;
    }

    private static Brush ResolveBrush(string name)
    {
        if (Application.Current?.Resources is { } resources
            && resources.TryGetValue(name, out var value)
            && value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }
}
