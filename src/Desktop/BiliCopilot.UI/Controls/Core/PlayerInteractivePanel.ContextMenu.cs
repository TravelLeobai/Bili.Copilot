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
/// 与视频播放页交互面板相关的部分类：基于 DevWinUI <see cref="MenuFlyoutAttach"/>（SecondaryMenu）
/// 重构的播放器右键菜单，保留 Layered <see cref="ThemedIcon"/>、顶部快捷栏、右侧状态文本与 <see cref="ElasticPill"/> 状态条.
/// </summary>
public sealed partial class PlayerInteractivePanel
{
    private readonly MenuFlyoutSecondaryItems _secondaryMenu = new();
    private bool _secondaryMenuAttached;
    private FrameworkElement? _lastMenuAnchor;
    private Point? _lastMenuPosition;

    private void OnFlyoutOpened(object sender, object e)
    {
        if (ViewModel is null)
        {
            return;
        }

        ViewModel.IsPopupVisible = true;
        EnsureSecondaryMenuAttached();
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
        _lastMenuAnchor = this;
        _lastMenuPosition = point;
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

        _lastMenuAnchor = anchor;
        _lastMenuPosition = null;
        try
        {
            FlyoutBase.GetAttachedFlyout(this)?.ShowAt(anchor);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "播放器设置菜单弹出失败（已忽略）");
        }
    }

    private void EnsureSecondaryMenuAttached()
    {
        if (_secondaryMenuAttached)
        {
            return;
        }

        _secondaryMenuAttached = true;
        PopulateSecondaryMenu();
        MenuFlyoutAttach.SetSecondaryMenuPlacement(ContextMenuFlyout, MenuFlyoutSecondaryMenuPlacement.Top);
        MenuFlyoutAttach.SetAutoCloseByClickOnSecondaryMenuItems(ContextMenuFlyout, true);
        MenuFlyoutAttach.SetSecondaryMenu(ContextMenuFlyout, _secondaryMenu);

        // MenuFlyoutAttach.OnSecondaryMenuChanged 会覆盖 MenuFlyoutPresenterStyle 为内置样式；
        // 这里立即切回基于 MenuFlyoutWithSecondaryMenuPresenterStyle 派生的亚克力样式（保留相同模板部件）.
        ContextMenuFlyout.MenuFlyoutPresenterStyle = (Style)Resources["PlayerContextMenuPresenterStyle"];
    }

    private void PopulateSecondaryMenu()
    {
        _secondaryMenu.Items.Clear();

        AddQuickAction(
            text: "重载",
            iconData: PlayerMenuIcons.Reload,
            action: ReloadFromMenu);
        AddQuickAction(
            text: ResourceToolkit.GetLocalizedString(StringNames.Screenshot),
            iconData: PlayerMenuIcons.Screenshot,
            action: () => ViewModel?.TakeScreenshotCommand.Execute(default));
        AddQuickAction(
            text: ResourceToolkit.GetLocalizedString(StringNames.SendDanmaku),
            iconData: PlayerMenuIcons.Send,
            action: () => ViewModel?.SendDanmakuCommand.Execute(default));
        AddQuickAction(
            text: "属性",
            iconData: PlayerMenuIcons.Info,
            action: () => ViewModel?.ToggleStatisticsCommand.Execute(default));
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

        ContextMenuFlyout.Items.Clear();

        // 顶部快捷操作栏由 DevWinUI SecondaryMenu 渲染，且模板自带分隔线，这里直接追加主菜单项.
        AddInteractiveFlyoutRow("字幕设置", PlayerMenuIcons.Subtitles, BuildSubtitleSettingsFlyout);
        AddInteractiveFlyoutRow("弹幕设置", PlayerMenuIcons.Chat, BuildDanmakuSettingsFlyout);
        AddSubmenuRow(
            "空降行为",
            PlayerMenuIcons.FastForward,
            BuildAdSkipBehaviorMenu,
            active: SettingsToolkit.ReadLocalSetting(SettingNames.EnableSponsorBlock, true),
            rightText: GetAdSkipBehaviorText());

        AddSeparator();

        var cdnEnabled = CdnAccelerator.IsEnabled && CdnAccelerator.Mode != CdnReplaceMode.None;
        AddSubmenuRow(
            "CDN 优选",
            PlayerMenuIcons.Globe,
            BuildCdnMenu,
            active: cdnEnabled,
            rightText: cdnEnabled ? "已开启" : "已关闭");

        AddSeparator();

        BuildAiSkipSubmenu();

        AddSeparator();

        AddActionRow(GetPanscanText(vm.UsingPanscan), PlayerMenuIcons.Crop, () => vm.TogglePanscanCommand.Execute(default));

        AddSeparator();

        BuildFrameInterpolationSubmenu();
        BuildShadersSubmenu();
        BuildNvidiaSubmenu();
    }

    private void AddQuickAction(
        string text,
        PlayerMenuIcon iconData,
        Action action,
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
        };
        _secondaryMenu.Items.Add(button);
    }

    // ---- 菜单行构建（MenuFlyoutItem / MenuFlyoutSubItem + SecondaryMenu） ----

    private void AddEnumRadioRow<T>(IList<MenuFlyoutItemBase> items, string text, T value, T current, Action<T> apply)
        where T : struct, Enum
        => AddRadioRow(items, text, EqualityComparer<T>.Default.Equals(current, value), () => apply(value));

    private void AddRadioRow(IList<MenuFlyoutItemBase> items, string text, bool active, Action apply)
        => AddActionRow(items, text, null, apply, active: active);

    private void AddToggleRow(IList<MenuFlyoutItemBase> items, string text, bool active, Action apply, bool enabled = true)
        => AddActionRow(items, text, null, apply, active: active, enabled: enabled);

    private void AddActionRow(
        string text,
        PlayerMenuIcon? iconData,
        Action? action,
        bool active = false,
        bool enabled = true,
        string? rightText = null)
        => AddActionRow(ContextMenuFlyout.Items, text, iconData, action, active, enabled, rightText);

    private void AddActionRow(
        IList<MenuFlyoutItemBase> items,
        string text,
        PlayerMenuIcon? iconData,
        Action? action,
        bool active = false,
        bool enabled = true,
        string? rightText = null)
    {
        var showPill = !ReferenceEquals(items, ContextMenuFlyout.Items);
        var item = new MenuFlyoutItem
        {
            Text = text,
            IsEnabled = enabled,
            Style = (Style)Resources["PlayerContextMenuFlyoutItemStyle"],
            Tag = CreateRowContent(text, iconData, active, hasChevron: false, rightText, showPill),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, text);

        if (action is not null)
        {
            item.Click += (_, _) =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "播放器右键菜单动作失败：{Text}", text);
                }
            };
        }

        items.Add(item);
    }

    private void AddInteractiveFlyoutRow(
        string text,
        PlayerMenuIcon iconData,
        Func<Flyout> createFlyout,
        bool active = false,
        string? rightText = null)
    {
        // 字幕/弹幕设置面板包含滑块与开关：点选后收起右键菜单并在同位置弹出独立 Flyout，方便连续调节.
        var item = new MenuFlyoutItem
        {
            Text = text,
            Style = (Style)Resources["PlayerContextMenuFlyoutItemStyle"],
            Tag = CreateRowContent(text, iconData, active, hasChevron: true, rightText, showPill: false),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, text);
        item.Click += (_, _) =>
        {
            var anchor = _lastMenuAnchor ?? this;
            var pos = _lastMenuPosition;
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    var flyout = createFlyout();
                    if (pos.HasValue)
                    {
                        flyout.ShowAt(anchor, new FlyoutShowOptions
                        {
                            Position = pos.Value,
                            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
                        });
                    }
                    else
                    {
                        flyout.ShowAt(anchor);
                    }
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "播放器右键菜单交互面板打开失败：{Text}", text);
                }
            });
        };
        ContextMenuFlyout.Items.Add(item);
    }

    private void AddSubmenuRow(
        string text,
        PlayerMenuIcon? iconData,
        Action<IList<MenuFlyoutItemBase>> build,
        bool active = false,
        string? rightText = null)
        => AddSubmenuRow(ContextMenuFlyout.Items, text, iconData, build, active, rightText);

    private void AddSubmenuRow(
        IList<MenuFlyoutItemBase> items,
        string text,
        PlayerMenuIcon? iconData,
        Action<IList<MenuFlyoutItemBase>> build,
        bool active = false,
        string? rightText = null)
    {
        var showPill = !ReferenceEquals(items, ContextMenuFlyout.Items);
        var subItem = new MenuFlyoutSubItem
        {
            Text = text,
            Style = (Style)Resources["PlayerContextMenuSubItemStyle"],
            Tag = CreateRowContent(text, iconData, active, hasChevron: true, rightText, showPill),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(subItem, text);
        build(subItem.Items);
        items.Add(subItem);
    }

    private void AddInfoRow(IList<MenuFlyoutItemBase> items, string text, PlayerMenuIcon? iconData = null)
    {
        var item = new MenuFlyoutItem
        {
            Text = text,
            Style = (Style)Resources["PlayerContextMenuInfoItemStyle"],
            Tag = CreateInfoRow(text, iconData),
        };
        items.Add(item);
    }

    private static void AddSeparator(IList<MenuFlyoutItemBase> items)
        => items.Add(new MenuFlyoutSeparator());

    private void AddSeparator() => AddSeparator(ContextMenuFlyout.Items);

    private static Grid CreateRowContent(string text, PlayerMenuIcon? iconData, bool active, bool hasChevron, string? rightText, bool showPill)
    {
        var hasIcon = iconData is not null;
        var grid = new Grid
        {
            ColumnSpacing = hasIcon ? 8 : (showPill ? 6 : 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = showPill ? 220 : 250,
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

        return grid;
    }

    private static Grid CreateInfoRow(string text, PlayerMenuIcon? iconData)
    {
        var hasIcon = iconData is not null;
        var grid = new Grid
        {
            MinHeight = 26,
            Margin = new Thickness(10, 0, 0, 0),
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
        _ = active;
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
