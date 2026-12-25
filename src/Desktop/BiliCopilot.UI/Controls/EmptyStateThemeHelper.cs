// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Controls;

/// <summary>
/// 统一缺省页 / 加载失败页的图标与卡片构建器：
/// 当用户在「搜索页背景」中选中了主题装扮包时，从该主题的 <c>tail_icon_*.png</c> 中挑选角色图替换默认 👀 emoji；
/// 未选择主题时统一显示 👀。
/// </summary>
internal static class EmptyStateThemeHelper
{
    /// <summary>默认缺省页 emoji（与图一动态缺省页对齐）.</summary>
    public const string DefaultEmoji = "\U0001F440";

    /// <summary>创建一个带主题图标回退的 XAML Image（每次出现都从当前主题随机抽取一张 tail_icon）.</summary>
    public static FrameworkElement CreateIconVisual(string? seed = null, double size = 56)
    {
        var iconPath = BackgroundLibrary.PickCurrentThemeTailIcon(null);
        if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath))
        {
            return new Image
            {
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform,
                Source = new BitmapImage(new Uri(iconPath)),
            };
        }

        return new TextBlock
        {
            Text = DefaultEmoji,
            FontSize = 36,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
        };
    }

    /// <summary>为 Reactor 页面构造统一的缺省/错误卡片.</summary>
    public static Element BuildReactorCard(string description, string? seed = null, Element? action = null)
    {
        var icon = new XamlHostElement(
                () => CreateIconVisual(seed, 64),
                _ => { })
            .HAlign(HorizontalAlignment.Center);

        var items = action is null
            ? new Element[]
            {
                icon,
                TextBlock(description)
                    .FontSize(13)
                    .Opacity(0.85)
                    .TextAlignment(TextAlignment.Center)
                    .TextWrapping(TextWrapping.Wrap),
            }
            : new Element[]
            {
                icon,
                TextBlock(description)
                    .FontSize(13)
                    .Opacity(0.85)
                    .TextAlignment(TextAlignment.Center)
                    .TextWrapping(TextWrapping.Wrap),
                action.HAlign(HorizontalAlignment.Center),
            };

        return Border(VStack(10, items).HAlign(HorizontalAlignment.Center))
            .Padding(24, 20, 24, 20)
            .CornerRadius(12)
            .Background(Application.Current.Resources.TryGetValue("CardBackgroundFillColorDefaultBrush", out var b) && b is Brush brush
                ? brush
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent))
            .WithBorder(Application.Current.Resources.TryGetValue("CardStrokeColorDefaultBrush", out var sb) && sb is Brush sbrush
                ? sbrush
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent), 1)
            .HAlign(HorizontalAlignment.Center)
            .VAlign(VerticalAlignment.Center);
    }

    /// <summary>
    /// 供全局 <c>EmptyHolder</c> 样式使用的附加属性：设为 true 时在加载后自动把默认 emoji 替换成当前主题的 <c>tail_icon_*.png</c>.
    /// </summary>
    public static readonly DependencyProperty UseThemeIconProperty =
        DependencyProperty.RegisterAttached(
            "UseThemeIcon",
            typeof(bool),
            typeof(EmptyStateThemeHelper),
            new PropertyMetadata(false, OnUseThemeIconChanged));

    public static bool GetUseThemeIcon(DependencyObject obj) => (bool)obj.GetValue(UseThemeIconProperty);

    public static void SetUseThemeIcon(DependencyObject obj, bool value) => obj.SetValue(UseThemeIconProperty, value);

    private static void OnUseThemeIconChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe || e.NewValue is not true)
        {
            return;
        }

        fe.Loaded -= OnEmptyHolderLoaded;
        fe.Loaded += OnEmptyHolderLoaded;
    }

    private static void OnEmptyHolderLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement holder)
        {
            return;
        }

        var iconPath = BackgroundLibrary.PickCurrentThemeTailIcon(null);
        if (string.IsNullOrEmpty(iconPath) || !File.Exists(iconPath))
        {
            return;
        }

        // 在 EmptyHolder 模板内找到显示 emoji 的 TextBlock（字号较大且文本为单个/少量符号），替换为当前主题角色图.
        var emojiBlock = FindEmojiTextBlock(holder);
        if (emojiBlock is null)
        {
            return;
        }

        if (emojiBlock.Parent is Panel panel)
        {
            var index = panel.Children.IndexOf(emojiBlock);
            if (index >= 0 && !panel.Children.OfType<Image>().Any(img => img.Tag as string == "ThemeTailIcon"))
            {
                emojiBlock.Visibility = Visibility.Collapsed;
                panel.Children.Insert(index, new Image
                {
                    Width = 64,
                    Height = 64,
                    Stretch = Stretch.Uniform,
                    Tag = "ThemeTailIcon",
                    Source = new BitmapImage(new Uri(iconPath)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                });
            }
        }
    }

    private static TextBlock? FindEmojiTextBlock(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock tb && tb.FontSize >= 28 && !string.IsNullOrWhiteSpace(tb.Text) && tb.Text.Length <= 4)
            {
                return tb;
            }

            var nested = FindEmojiTextBlock(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
