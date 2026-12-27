// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using BiliCopilot.UI.Services;
using DevWinUI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 每日 AI 使用跟踪热力图卡片（基于 DevWinUI <see cref="GitHubActivityGrid"/>）.
/// 颜色跟随系统强调色，悬浮到任意日期格子时显示当天各功能的预估花费与调用次数.
/// </summary>
internal sealed class AiUsageActivityCard : ReactiveComponentBase
{
    private const int MinDisplayWeeks = 12;
    private const int MaxDisplayWeeks = 53;
    private const int DefaultDisplayDays = 182;
    private const double CellSizePx = 11d;
    private const double CellGapPx = 3d;
    private const double LabelColumnReservePx = 44d;

    private int _version;
    private int _displayDays = DefaultDisplayDays;
    private Action<int>? _setDisplayDays;
    private GitHubActivityGrid? _grid;
    private Dictionary<string, AiDailyUsageDay> _dayLookup = new(StringComparer.Ordinal);
    private bool _templateHooked;
    private Border? _builtInTip;
    private Popup? _tipPopup;
    private Border? _tipCard;
    private StackPanel? _tipContent;
    private bool _isDark;

    public override Element Render()
    {
        var (bodyFamily, smallFamily, _) = UseUiFonts();
        var colorScheme = UseColorScheme();
        var (version, setVersion) = UseState(0);
        var (displayDays, setDisplayDays) = UseState(DefaultDisplayDays);
        _ = version;
        _displayDays = displayDays;
        _setDisplayDays = setDisplayDays;

        UseEffect(() =>
        {
            var dispatcher = DispatcherQueue.GetForCurrentThread();
            void OnChanged(object? sender, EventArgs e)
            {
                if (dispatcher is null || dispatcher.HasThreadAccess)
                {
                    setVersion(++_version);
                    return;
                }

                dispatcher.TryEnqueue(() => setVersion(++_version));
            }

            AiDailyUsageStore.UsageChanged += OnChanged;
            AiBalanceService.BalanceChanged += OnChanged;
            return () =>
            {
                AiDailyUsageStore.UsageChanged -= OnChanged;
                AiBalanceService.BalanceChanged -= OnChanged;
            };
        }, []);

        var days = AiDailyUsageStore.GetRecentDays(displayDays);
        var currency = string.IsNullOrWhiteSpace(AiBalanceService.Currency) ? "CNY" : AiBalanceService.Currency;
        var todayTotal = days.Count > 0 ? days[^1].Total : 0m;
        var periodTotal = days.Sum(static d => d.Total);
        var isDark = colorScheme == ColorScheme.Dark;

        var summaryText = $"今日 {AiBalanceService.FormatMoney(currency, todayTotal)} · 近 {displayDays} 天 {AiBalanceService.FormatMoney(currency, periodTotal)}";

        return VStack(
            6,
            TextBlock(summaryText)
                .FontSize(12)
                .Opacity(0.72)
                .FontFamily(smallFamily)
                .HAlign(HorizontalAlignment.Right),
            new XamlHostElement(
                    () => CreateGrid(),
                    element => ApplyData((GitHubActivityGrid)element, days, isDark))
                .WithKey("ai-usage-activity-grid"));
    }

    private GitHubActivityGrid CreateGrid()
    {
        var grid = new GitHubActivityGrid
        {
            CellSize = CellSizePx,
            CellGap = CellGapPx,
            LessText = "少",
            MoreText = "多",
            UnitSingular = "厘",
            UnitPlural = "厘",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        grid.SizeChanged += (_, e) => UpdateResponsiveDayCount(e.NewSize.Width);
        grid.Loaded += (_, _) =>
        {
            UpdateResponsiveDayCount(grid.ActualWidth);
            HookTemplateParts(grid);
            RefreshCellTooltips(grid);
        };
        grid.PointerExited += (_, _) => HideTipPopup();
        grid.Unloaded += (_, _) => HideTipPopup();
        grid.LayoutUpdated += (_, _) =>
        {
            if (!_templateHooked)
            {
                HookTemplateParts(grid);
            }
        };

        _grid = grid;
        return grid;
    }

    private void UpdateResponsiveDayCount(double availableWidth)
    {
        if (availableWidth <= 0d || _setDisplayDays is null)
        {
            return;
        }

        var step = CellSizePx + CellGapPx;
        var weeks = (int)Math.Floor((availableWidth - LabelColumnReservePx) / step);
        weeks = Math.Clamp(weeks, MinDisplayWeeks, MaxDisplayWeeks);
        var targetDays = Math.Min(365, weeks * 7);
        if (targetDays != _displayDays)
        {
            _displayDays = targetDays;
            _setDisplayDays(targetDays);
        }
    }

    private void ApplyData(GitHubActivityGrid grid, IReadOnlyList<AiDailyUsageDay> days, bool isDark)
    {
        _isDark = isDark;
        _dayLookup = new Dictionary<string, AiDailyUsageDay>(days.Count, StringComparer.Ordinal);
        var activityDays = new List<ActivityDay>(days.Count);
        var maxCount = 0;

        foreach (var day in days)
        {
            _dayLookup[day.Date] = day;
            if (!DateTime.TryParseExact(day.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                continue;
            }

            // 以 0.001（厘）为整数单位，保证小额请求也能呈现清晰的强弱层级.
            var count = day.Total > 0m ? Math.Max(1, (int)Math.Round(day.Total * 1000m, MidpointRounding.AwayFromZero)) : 0;
            if (count > maxCount)
            {
                maxCount = count;
            }

            activityDays.Add(new ActivityDay
            {
                Date = date,
                Count = count,
            });
        }

        ApplyAccentPalette(grid, isDark);
        grid.MaxCount = Math.Max(maxCount, 4);
        grid.Days = activityDays;

        grid.DispatcherQueue?.TryEnqueue(() =>
        {
            HookTemplateParts(grid);
            RefreshCellTooltips(grid);
        });
    }

    private static void ApplyAccentPalette(GitHubActivityGrid grid, bool isDark)
    {
        var accent = ResolveAccentColor();
        if (isDark)
        {
            var baseColor = Color.FromArgb(255, 0x26, 0x2A, 0x30);
            grid.Level0Brush = new SolidColorBrush(baseColor);
            grid.Level1Brush = new SolidColorBrush(Blend(baseColor, accent, 0.30));
            grid.Level2Brush = new SolidColorBrush(Blend(baseColor, accent, 0.52));
            grid.Level3Brush = new SolidColorBrush(Blend(baseColor, accent, 0.76));
            grid.Level4Brush = new SolidColorBrush(Blend(accent, Microsoft.UI.Colors.White, 0.16));
            grid.TipBackground = new SolidColorBrush(Color.FromArgb(245, 0x1F, 0x24, 0x2D));
            grid.TipForeground = new SolidColorBrush(Microsoft.UI.Colors.White);
            grid.TipSecondaryForeground = new SolidColorBrush(Color.FromArgb(215, 255, 255, 255));
        }
        else
        {
            var baseColor = Color.FromArgb(255, 0xEE, 0xF0, 0xF2);
            grid.Level0Brush = new SolidColorBrush(baseColor);
            grid.Level1Brush = new SolidColorBrush(Blend(baseColor, accent, 0.28));
            grid.Level2Brush = new SolidColorBrush(Blend(baseColor, accent, 0.50));
            grid.Level3Brush = new SolidColorBrush(Blend(baseColor, accent, 0.74));
            grid.Level4Brush = new SolidColorBrush(Blend(accent, Microsoft.UI.Colors.Black, 0.12));
            grid.TipBackground = new SolidColorBrush(Color.FromArgb(245, 0x1F, 0x24, 0x2D));
            grid.TipForeground = new SolidColorBrush(Microsoft.UI.Colors.White);
            grid.TipSecondaryForeground = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255));
        }
    }

    private void HookTemplateParts(GitHubActivityGrid grid)
    {
        if (_templateHooked)
        {
            return;
        }

        _builtInTip = FindDescendantByName<Border>(grid, "PART_Tip");
        if (_builtInTip is not null)
        {
            _templateHooked = true;
            SuppressBuiltInTip(_builtInTip);
            _builtInTip.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (s, _) =>
            {
                if (s is Border b && b.Visibility != Visibility.Collapsed)
                {
                    b.Visibility = Visibility.Collapsed;
                }
            });
            _builtInTip.RegisterPropertyChangedCallback(UIElement.OpacityProperty, (s, _) =>
            {
                if (s is Border b && b.Opacity != 0d)
                {
                    b.Opacity = 0d;
                }
            });
        }
    }

    private static void SuppressBuiltInTip(Border tip)
    {
        tip.Visibility = Visibility.Collapsed;
        tip.Opacity = 0d;
        tip.IsHitTestVisible = false;
        tip.MaxWidth = 0d;
        tip.MaxHeight = 0d;
    }

    private void RefreshCellTooltips(GitHubActivityGrid grid)
    {
        var canvas = FindDescendantByName<Canvas>(grid, "PART_Canvas");
        if (canvas is null)
        {
            return;
        }

        foreach (var child in canvas.Children)
        {
            if (child is not Button cell)
            {
                continue;
            }

            var name = AutomationProperties.GetName(cell) ?? string.Empty;
            var dateKey = TryExtractDateKey(name) ?? (cell.Tag as string);
            if (string.IsNullOrEmpty(dateKey) || !_dayLookup.TryGetValue(dateKey, out var day))
            {
                continue;
            }

            cell.Tag = dateKey;
            ToolTipService.SetToolTip(cell, null);
            var plain = AiDailyUsageStore.FormatPlainTooltip(day).Replace('\n', ' ');
            AutomationProperties.SetName(cell, plain);

            cell.PointerEntered -= OnCellPointerEntered;
            cell.PointerEntered += OnCellPointerEntered;
            cell.PointerExited -= OnCellPointerExited;
            cell.PointerExited += OnCellPointerExited;
        }
    }

    private void OnCellPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Button { Tag: string dateKey } cell
            || !_dayLookup.TryGetValue(dateKey, out var day)
            || _grid?.XamlRoot is not XamlRoot xamlRoot)
        {
            return;
        }

        if (_builtInTip is not null)
        {
            SuppressBuiltInTip(_builtInTip);
        }

        ShowTipPopup(cell, day, xamlRoot);
    }

    private void OnCellPointerExited(object sender, PointerRoutedEventArgs e)
        => HideTipPopup();

    private void HideTipPopup()
    {
        if (_tipPopup is not null)
        {
            _tipPopup.IsOpen = false;
        }
    }

    private void ShowTipPopup(Button cell, AiDailyUsageDay day, XamlRoot xamlRoot)
    {
        if (_tipPopup is null || _tipCard is null || _tipContent is null)
        {
            _tipContent = new StackPanel { Spacing = 4 };
            _tipCard = new Border
            {
                Padding = new Thickness(12, 8, 12, 8),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false,
                MaxWidth = 300,
                Child = _tipContent,
            };
            _tipPopup = new Popup
            {
                IsLightDismissEnabled = false,
                IsHitTestVisible = false,
                ShouldConstrainToRootBounds = true,
                Child = _tipCard,
            };
        }

        _tipPopup.XamlRoot = xamlRoot;
        ApplyTipCardTheme(_tipCard, _isDark);
        PopulateTipContent(_tipContent, day, _isDark);

        _tipCard.Measure(new Size(300, 480));
        var tipSize = _tipCard.DesiredSize;
        var rootSize = xamlRoot.Size;
        const double edgeMargin = 10d;
        const double gap = 8d;

        var cellTopLeft = cell.TransformToVisual(null).TransformPoint(new Point(0, 0));
        var cellW = cell.ActualWidth > 0 ? cell.ActualWidth : CellSizePx;
        var cellH = cell.ActualHeight > 0 ? cell.ActualHeight : CellSizePx;

        // 水平默认与格子居中对齐；靠近右边界/左边界时自动钳制在窗口内，避免被裁切.
        var x = cellTopLeft.X + (cellW / 2d) - (tipSize.Width / 2d);
        if (x + tipSize.Width > rootSize.Width - edgeMargin)
        {
            x = rootSize.Width - tipSize.Width - edgeMargin;
        }

        if (x < edgeMargin)
        {
            x = edgeMargin;
        }

        // 垂直默认放在格子上方；上方空间不足时自动翻转到格子下方.
        var y = cellTopLeft.Y - tipSize.Height - gap;
        if (y < edgeMargin)
        {
            y = cellTopLeft.Y + cellH + gap;
        }

        if (y + tipSize.Height > rootSize.Height - edgeMargin)
        {
            y = Math.Max(edgeMargin, rootSize.Height - tipSize.Height - edgeMargin);
        }

        _tipPopup.HorizontalOffset = Math.Round(x);
        _tipPopup.VerticalOffset = Math.Round(y);
        _tipPopup.IsOpen = true;
    }

    private static void ApplyTipCardTheme(Border card, bool isDark)
    {
        if (isDark)
        {
            card.Background = new SolidColorBrush(Color.FromArgb(245, 0x1E, 0x22, 0x2B));
            card.BorderBrush = new SolidColorBrush(Color.FromArgb(55, 255, 255, 255));
        }
        else
        {
            card.Background = new SolidColorBrush(Color.FromArgb(250, 0x20, 0x24, 0x2C));
            card.BorderBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
        }
    }

    private static void PopulateTipContent(StackPanel container, AiDailyUsageDay day, bool isDark)
    {
        _ = isDark;
        container.Children.Clear();

        var primaryBrush = new SolidColorBrush(Microsoft.UI.Colors.White);
        var secondaryBrush = new SolidColorBrush(Color.FromArgb(215, 255, 255, 255));
        var mutedBrush = new SolidColorBrush(Color.FromArgb(165, 255, 255, 255));
        var dividerBrush = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255));

        if (day.Total <= 0m || day.Features.Count == 0)
        {
            container.Children.Add(new TextBlock
            {
                Text = "当日无消费",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = primaryBrush,
            });
            container.Children.Add(new TextBlock
            {
                Text = day.Date,
                FontSize = 11,
                Foreground = mutedBrush,
            });
            return;
        }

        var currency = string.IsNullOrWhiteSpace(day.Currency) ? "CNY" : day.Currency;

        var header = new Microsoft.UI.Xaml.Controls.Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var totalText = new TextBlock
        {
            Text = $"合计 {AiBalanceService.FormatMoney(currency, day.Total)}（{day.Calls} 次）",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = primaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var dateText = new TextBlock
        {
            Text = day.Date,
            FontSize = 11,
            Foreground = mutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Microsoft.UI.Xaml.Controls.Grid.SetColumn(totalText, 0);
        Microsoft.UI.Xaml.Controls.Grid.SetColumn(dateText, 1);
        header.Children.Add(totalText);
        header.Children.Add(dateText);
        container.Children.Add(header);

        container.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(0, 2, 0, 2),
            Background = dividerBrush,
        });

        foreach (var (feature, entry) in day.Features.OrderByDescending(static kv => kv.Value.Cost))
        {
            var row = new Microsoft.UI.Xaml.Controls.Grid { ColumnSpacing = 16 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameText = new TextBlock
            {
                Text = feature,
                FontSize = 11.5,
                Foreground = secondaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var valueText = new TextBlock
            {
                Text = $"{AiBalanceService.FormatMoney(currency, entry.Cost)} · {entry.Calls} 次",
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                Foreground = primaryBrush,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Microsoft.UI.Xaml.Controls.Grid.SetColumn(nameText, 0);
            Microsoft.UI.Xaml.Controls.Grid.SetColumn(valueText, 1);
            row.Children.Add(nameText);
            row.Children.Add(valueText);
            container.Children.Add(row);
        }
    }

    private static string? TryExtractDateKey(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length < 10)
        {
            return null;
        }

        for (var i = 0; i <= text.Length - 10; i++)
        {
            if (char.IsDigit(text[i])
                && char.IsDigit(text[i + 1])
                && char.IsDigit(text[i + 2])
                && char.IsDigit(text[i + 3])
                && text[i + 4] == '-'
                && char.IsDigit(text[i + 5])
                && char.IsDigit(text[i + 6])
                && text[i + 7] == '-'
                && char.IsDigit(text[i + 8])
                && char.IsDigit(text[i + 9]))
            {
                return text.Substring(i, 10);
            }
        }

        return null;
    }

    private static T? FindDescendantByName<T>(DependencyObject root, string name)
        where T : FrameworkElement
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T target && string.Equals(target.Name, name, StringComparison.Ordinal))
            {
                return target;
            }

            var nested = FindDescendantByName<T>(child, name);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private static Color ResolveAccentColor()
    {
        if (Application.Current.Resources.TryGetValue("SystemAccentColor", out var c) && c is Color color)
        {
            return color;
        }

        if (Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var b) && b is SolidColorBrush brush)
        {
            return brush.Color;
        }

        return Color.FromArgb(255, 0, 120, 212);
    }

    private static Color Blend(Color from, Color to, double t)
    {
        t = Math.Clamp(t, 0d, 1d);
        return Color.FromArgb(
            255,
            (byte)Math.Round(from.R + (to.R - from.R) * t),
            (byte)Math.Round(from.G + (to.G - from.G) * t),
            (byte)Math.Round(from.B + (to.B - from.B) * t));
    }

    private static Brush ResolveBrush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
}
