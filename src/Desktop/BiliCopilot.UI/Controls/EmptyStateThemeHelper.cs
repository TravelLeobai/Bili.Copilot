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
public sealed class EmptyStateThemeHelper
{
    private EmptyStateThemeHelper()
    {
    }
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
    public static Element BuildReactorCard(string description, string? seed = null, Element? action = null, string? fontFamily = null)
    {
        var icon = new XamlHostElement(
                () => CreateIconVisual(seed, 64),
                _ => { })
            .HAlign(HorizontalAlignment.Center);

        var text = TextBlock(description)
            .FontSize(13)
            .Opacity(0.85)
            .TextAlignment(TextAlignment.Center)
            .TextWrapping(TextWrapping.Wrap);

        if (!string.IsNullOrEmpty(fontFamily))
        {
            text = text.FontFamily(fontFamily);
        }

        var items = action is null
            ? new Element[] { icon, text }
            : new Element[] { icon, text, action.HAlign(HorizontalAlignment.Center) };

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

    private static readonly Dictionary<FrameworkElement, long> VisibilityTokens = new();
    private static readonly Dictionary<FrameworkElement, EventHandler<object>> PendingLayoutHandlers = new();

    private static void OnUseThemeIconChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        try
        {
            if (d is not FrameworkElement fe || e.NewValue is not true)
            {
                return;
            }

            fe.Loaded -= OnEmptyHolderLoaded;
            fe.Loaded += OnEmptyHolderLoaded;
            fe.Unloaded -= OnEmptyHolderUnloaded;
            fe.Unloaded += OnEmptyHolderUnloaded;

            if (!VisibilityTokens.ContainsKey(fe))
            {
                var token = fe.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (sender, _) =>
                {
                    if (sender is FrameworkElement target && target.Visibility == Visibility.Visible)
                    {
                        target.DispatcherQueue?.TryEnqueue(() => ApplyToEmptyHolder(target));
                    }
                });
                VisibilityTokens[fe] = token;
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "挂接 EmptyStateThemeHelper.UseThemeIcon 失败");
        }
    }

    private static void OnEmptyHolderUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe)
        {
            return;
        }

        if (VisibilityTokens.Remove(fe, out var token))
        {
            fe.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, token);
        }

        DetachPendingLayout(fe);
    }

    private static void DetachPendingLayout(FrameworkElement fe)
    {
        if (PendingLayoutHandlers.Remove(fe, out var handler))
        {
            fe.LayoutUpdated -= handler;
        }
    }

    private static void OnEmptyHolderLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement holder)
        {
            ApplyToEmptyHolder(holder);
        }
    }

    /// <summary>
    /// 统一替换 EmptyHolder 的图标为当前主题随机 tail_icon_*.png（无主题时回退 👀），
    /// 并套用圆角卡片外观，与动态/搜索等缺省页保持一致。
    /// 若视觉树尚未 materialize（emojiBlock 为 null），则挂一次 LayoutUpdated 在首次布局完成时自动重试。
    /// </summary>
    private static void ApplyToEmptyHolder(FrameworkElement holder)
    {
        try
        {
            var emojiBlock = FindEmojiTextBlock(holder);
            if (emojiBlock is null)
            {
                if (!PendingLayoutHandlers.ContainsKey(holder))
                {
                    EventHandler<object>? handler = null;
                    handler = (_, _) =>
                    {
                        if (holder.Visibility != Visibility.Visible)
                        {
                            return;
                        }

                        var readyBlock = FindEmojiTextBlock(holder);
                        if (readyBlock is not null)
                        {
                            DetachPendingLayout(holder);
                            ApplyToEmptyHolder(holder);
                        }
                    };
                    PendingLayoutHandlers[holder] = handler;
                    holder.LayoutUpdated += handler;
                }

                ApplyCardStyle(holder);
                return;
            }

            DetachPendingLayout(holder);

            var currentId = BackgroundLibrary.CurrentId;
            var iconPath = BackgroundLibrary.PickCurrentThemeTailIcon(null);
            var hasThemeIcon = !string.IsNullOrEmpty(iconPath) && File.Exists(iconPath);

            var parent = emojiBlock.Parent ?? VisualTreeHelper.GetParent(emojiBlock);
            Serilog.Log.Information(
                "EmptyStateThemeHelper: id={CurrentId} icon={Icon} emojiFound=true emojiParent={Parent} emojiSize={Size}",
                currentId,
                hasThemeIcon ? Path.GetFileName(iconPath) : "(none)",
                parent?.GetType().Name ?? "(none)",
                emojiBlock.FontSize);

            if (emojiBlock is not null)
            {
                if (hasThemeIcon)
                {
                    var bitmap = new BitmapImage(new Uri(iconPath!));
                    if (parent is Panel panel)
                    {
                        var existing = panel.Children.OfType<Image>().FirstOrDefault(img => img.Tag as string == "ThemeTailIcon");
                        emojiBlock.Visibility = Visibility.Collapsed;
                        if (existing is not null)
                        {
                            existing.Source = bitmap;
                            existing.Visibility = Visibility.Visible;
                        }
                        else
                        {
                            var index = panel.Children.IndexOf(emojiBlock);
                            panel.Children.Insert(Math.Max(0, index), new Image
                            {
                                Width = 64,
                                Height = 64,
                                Stretch = Stretch.Uniform,
                                Tag = "ThemeTailIcon",
                                Source = bitmap,
                                HorizontalAlignment = HorizontalAlignment.Center,
                            });
                        }
                    }
                    else if (parent is Border border)
                    {
                        border.Child = new Image
                        {
                            Width = 64,
                            Height = 64,
                            Stretch = Stretch.Uniform,
                            Tag = "ThemeTailIcon",
                            Source = bitmap,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                        };
                    }
                    else if (parent is ContentPresenter presenter)
                    {
                        presenter.Content = new Image
                        {
                            Width = 64,
                            Height = 64,
                            Stretch = Stretch.Uniform,
                            Tag = "ThemeTailIcon",
                            Source = bitmap,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                        };
                    }
                    else if (parent is FontIcon fontIcon
                        && VisualTreeHelper.GetParent(fontIcon) is Panel iconHost)
                    {
                        // WinAppSDK 2.7.1 开启 IconNoGridOptimization 后，FontIcon 内部不再包装多余 Grid，
                        // emojiBlock 的直接视觉父级就是 FontIcon 本身；把主题图插到 FontIcon 所在容器的同一位置并隐藏 FontIcon.
                        fontIcon.Visibility = Visibility.Collapsed;
                        emojiBlock.Visibility = Visibility.Collapsed;
                        var existing = iconHost.Children.OfType<Image>().FirstOrDefault(img => img.Tag as string == "ThemeTailIcon");
                        if (existing is not null)
                        {
                            existing.Source = bitmap;
                            existing.Visibility = Visibility.Visible;
                        }
                        else
                        {
                            var img = new Image
                            {
                                Width = 64,
                                Height = 64,
                                Stretch = Stretch.Uniform,
                                Tag = "ThemeTailIcon",
                                Source = bitmap,
                                HorizontalAlignment = HorizontalAlignment.Center,
                                VerticalAlignment = VerticalAlignment.Center,
                            };
                            Microsoft.UI.Xaml.Controls.Grid.SetRow(img, Microsoft.UI.Xaml.Controls.Grid.GetRow(fontIcon));
                            Microsoft.UI.Xaml.Controls.Grid.SetColumn(img, Microsoft.UI.Xaml.Controls.Grid.GetColumn(fontIcon));
                            var index = iconHost.Children.IndexOf(fontIcon);
                            iconHost.Children.Insert(Math.Max(0, index), img);
                        }
                    }
                    else
                    {
                        // 兜底：当 EmptyHolder 模板结构变更导致直接父级既非 Panel/Border 也非 FontIcon 时，
                        // 向上查找最近的 Panel 放入主题图并记录父级类型便于排查.
                        Serilog.Log.Warning("EmptyStateThemeHelper: 未识别的父容器类型 {ParentType}，尝试向上查找 Panel/Border", parent?.GetType().FullName ?? "(null)");
                        DependencyObject? cursor = parent;
                        while (cursor is not null)
                        {
                            if (cursor is Panel ancestorPanel)
                            {
                                emojiBlock.Visibility = Visibility.Collapsed;
                                var existing = ancestorPanel.Children.OfType<Image>().FirstOrDefault(img => img.Tag as string == "ThemeTailIcon");
                                if (existing is not null)
                                {
                                    existing.Source = bitmap;
                                    existing.Visibility = Visibility.Visible;
                                }
                                else
                                {
                                    ancestorPanel.Children.Insert(0, new Image
                                    {
                                        Width = 64,
                                        Height = 64,
                                        Stretch = Stretch.Uniform,
                                        Tag = "ThemeTailIcon",
                                        Source = bitmap,
                                        HorizontalAlignment = HorizontalAlignment.Center,
                                    });
                                }

                                break;
                            }

                            cursor = VisualTreeHelper.GetParent(cursor);
                        }
                    }
                }
                else
                {
                    // 未选择主题时统一显示 👀，避免各页面出现不同 emoji（如 🤪）。
                    emojiBlock.Text = DefaultEmoji;
                    emojiBlock.Visibility = Visibility.Visible;
                    if (parent is FontIcon fontIcon)
                    {
                        fontIcon.Visibility = Visibility.Visible;
                        if (VisualTreeHelper.GetParent(fontIcon) is Panel iconHost)
                        {
                            var existing = iconHost.Children.OfType<Image>().FirstOrDefault(img => img.Tag as string == "ThemeTailIcon");
                            if (existing is not null)
                            {
                                existing.Visibility = Visibility.Collapsed;
                            }
                        }
                    }
                    else if (parent is Panel panel)
                    {
                        var existing = panel.Children.OfType<Image>().FirstOrDefault(img => img.Tag as string == "ThemeTailIcon");
                        if (existing is not null)
                        {
                            existing.Visibility = Visibility.Collapsed;
                        }
                    }
                }
            }

            ApplyCardStyle(holder);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "应用 EmptyStateThemeHelper 失败");
        }
    }

    private static void ApplyCardStyle(FrameworkElement holder)
    {
        if (holder is not UserControl uc || uc.Content is null || uc.Content is Border { Tag: "EmptyStateCard" })
        {
            return;
        }

        var inner = uc.Content;
        uc.Content = new Border
        {
            Tag = "EmptyStateCard",
            Child = inner,
            Padding = new Thickness(24, 20, 24, 20),
            CornerRadius = new CornerRadius(12),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = Application.Current.Resources.TryGetValue("CardBackgroundFillColorDefaultBrush", out var b) && b is Brush brush
                ? brush
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderBrush = Application.Current.Resources.TryGetValue("CardStrokeColorDefaultBrush", out var sb) && sb is Brush sbrush
                ? sbrush
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(1),
        };
    }

    private static TextBlock? FindEmojiTextBlock(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock tb
                && !string.IsNullOrWhiteSpace(tb.Text)
                && tb.Text.Length <= 4
                && tb.FontSize >= 20)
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
