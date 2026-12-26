// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using BiliCopilot.UI.Services;
using DevWinUI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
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
    private TextBlock? _tipCount;
    private TextBlock? _tipDate;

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

        return Grid(
                columns: [GridSize.Auto, GridSize.Star()],
                rows: [GridSize.Auto, GridSize.Auto],
                new XamlHostElement(
                        () => new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.DataHistogram },
                        _ => { })
                    .Grid(row: 0, column: 0)
                    .VAlign(VerticalAlignment.Center)
                    .Margin(0, 0, 16, 0),
                Grid(
                        columns: [GridSize.Star(), GridSize.Auto],
                        rows: [GridSize.Auto],
                        TextBlock("每日 AI 使用跟踪")
                            .FontSize(14)
                            .SemiBold()
                            .FontFamily(bodyFamily)
                            .Grid(row: 0, column: 0),
                        TextBlock(summaryText)
                            .FontSize(12)
                            .Opacity(0.72)
                            .FontFamily(smallFamily)
                            .VAlign(VerticalAlignment.Center)
                            .Grid(row: 0, column: 1))
                    .Grid(row: 0, column: 1)
                    .VAlign(VerticalAlignment.Center),
                new XamlHostElement(
                        () => CreateGrid(),
                        element => ApplyData((GitHubActivityGrid)element, days, isDark))
                    .WithKey("ai-usage-activity-grid")
                    .Grid(row: 1, column: 1)
                    .Margin(0, 10, 0, 0))
            .Padding(16, 12, 16, 12)
            .CornerRadius(6)
            .Background(ResolveBrush("CardBackgroundFillColorDefaultBrush"))
            .AutomationName("每日 AI 使用跟踪");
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

        _tipCount = FindDescendantByName<TextBlock>(grid, "PART_TipCount");
        _tipDate = FindDescendantByName<TextBlock>(grid, "PART_TipDate");
        if (_tipCount is not null && _tipDate is not null)
        {
            _templateHooked = true;
            _tipDate.TextWrapping = TextWrapping.Wrap;
        }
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

            var name = Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(cell) ?? string.Empty;
            var dateKey = TryExtractDateKey(name) ?? (cell.Tag as string);
            if (string.IsNullOrEmpty(dateKey) || !_dayLookup.TryGetValue(dateKey, out var day))
            {
                continue;
            }

            cell.Tag = dateKey;
            var plain = AiDailyUsageStore.FormatPlainTooltip(day);
            ToolTipService.SetToolTip(cell, plain);

            cell.PointerEntered -= OnCellPointerEntered;
            cell.PointerEntered += OnCellPointerEntered;
        }
    }

    private void OnCellPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Button { Tag: string dateKey }
            || !_dayLookup.TryGetValue(dateKey, out var day))
        {
            return;
        }

        if (_tipCount is null || _tipDate is null)
        {
            if (_grid is not null)
            {
                HookTemplateParts(_grid);
            }
        }

        if (_tipCount is null || _tipDate is null)
        {
            return;
        }

        var (title, detail) = AiDailyUsageStore.FormatTooltip(day);
        _tipCount.Text = title;
        _tipDate.Text = detail;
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
