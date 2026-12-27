// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using BiliCopilot.UI.Services;
using DevWinUI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using XamlCanvas = Microsoft.UI.Xaml.Controls.Canvas;
using Windows.Foundation;
using Windows.UI;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 每日 AI 使用跟踪热力图卡片（基于 DevWinUI <see cref="GitHubActivityGrid"/>）.
/// 直接扩充原生 <c>PART_Tip</c> 显示当日合计与各功能花费明细，并按可视边界自动左翻/钳制避免右边界裁切.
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
    private Border? _tipBorder;
    private TextBlock? _tipCount;
    private TextBlock? _tipDate;
    private Canvas? _canvas;
    private ScrollViewer? _scrollViewer;
    private Button? _hoveredCell;
    private string? _hoveredDateKey;
    private bool _isClampingTip;

    public override Element Render()
    {
        var (_, smallFamily, _) = UseUiFonts();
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
            grid.TipSecondaryForeground = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255));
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
            grid.TipSecondaryForeground = new SolidColorBrush(Color.FromArgb(225, 255, 255, 255));
        }
    }

    private void HookTemplateParts(GitHubActivityGrid grid)
    {
        if (_templateHooked)
        {
            return;
        }

        _tipBorder = FindDescendantByName<Border>(grid, "PART_Tip");
        _tipCount = FindDescendantByName<TextBlock>(grid, "PART_TipCount");
        _tipDate = FindDescendantByName<TextBlock>(grid, "PART_TipDate");
        _canvas = FindDescendantByName<Canvas>(grid, "PART_Canvas");
        _scrollViewer = FindDescendantOfType<ScrollViewer>(grid);

        if (_tipBorder is not null && _tipCount is not null && _tipDate is not null)
        {
            _templateHooked = true;
            _tipBorder.MaxWidth = 280d;
            _tipBorder.Padding = new Thickness(11, 7, 11, 7);
            _tipBorder.CornerRadius = new CornerRadius(8);
            _tipBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(55, 255, 255, 255));
            _tipBorder.BorderThickness = new Thickness(1);
            _tipDate.TextWrapping = TextWrapping.Wrap;
            _tipDate.LineHeight = 15d;

            // 每当 DevWinUI 移动或显示 PART_Tip 时，立即回写各功能消费明细并按可视边界钳制位置.
            _tipBorder.RegisterPropertyChangedCallback(XamlCanvas.LeftProperty, OnTipLayoutChanged);
            _tipBorder.RegisterPropertyChangedCallback(XamlCanvas.TopProperty, OnTipLayoutChanged);
            _tipBorder.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, OnTipLayoutChanged);
            _tipBorder.RegisterPropertyChangedCallback(UIElement.OpacityProperty, OnTipLayoutChanged);
            _tipBorder.SizeChanged += (_, _) => ClampTipInsideBounds();
        }
    }

    private void OnTipLayoutChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (_isClampingTip)
        {
            return;
        }

        ApplyHoveredDayText();
        ClampTipInsideBounds();
    }

    private void RefreshCellTooltips(GitHubActivityGrid grid)
    {
        _canvas ??= FindDescendantByName<Canvas>(grid, "PART_Canvas");
        if (_canvas is null)
        {
            return;
        }

        foreach (var child in _canvas.Children)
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
            AutomationProperties.SetName(cell, AiDailyUsageStore.FormatPlainTooltip(day).Replace('\n', ' '));

            cell.PointerEntered -= OnCellPointerEntered;
            cell.PointerEntered += OnCellPointerEntered;
        }
    }

    private void OnCellPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Button { Tag: string dateKey } cell)
        {
            return;
        }

        _hoveredCell = cell;
        _hoveredDateKey = dateKey;
        if (_grid is not null && !_templateHooked)
        {
            HookTemplateParts(_grid);
        }

        ApplyHoveredDayText();
        ClampTipInsideBounds();

        // DevWinUI 内部的 PointerEntered 可能稍后覆盖 Text 与 Canvas.Left/Top，下一帧再纠正一次.
        _grid?.DispatcherQueue?.TryEnqueue(() =>
        {
            if (string.Equals(_hoveredDateKey, dateKey, StringComparison.Ordinal))
            {
                ApplyHoveredDayText();
                ClampTipInsideBounds();
            }
        });
    }

    private void ApplyHoveredDayText()
    {
        if (_tipCount is null || _tipDate is null || string.IsNullOrEmpty(_hoveredDateKey))
        {
            return;
        }

        if (!_dayLookup.TryGetValue(_hoveredDateKey, out var day))
        {
            return;
        }

        var (title, detail) = AiDailyUsageStore.FormatTooltip(day);
        if (!string.Equals(_tipCount.Text, title, StringComparison.Ordinal))
        {
            _tipCount.Text = title;
        }

        if (!string.Equals(_tipDate.Text, detail, StringComparison.Ordinal))
        {
            _tipDate.Text = detail;
        }
    }

    private void ClampTipInsideBounds()
    {
        if (_isClampingTip || _tipBorder is null || _canvas is null || _tipBorder.Visibility != Visibility.Visible)
        {
            return;
        }

        _isClampingTip = true;
        try
        {
            _tipBorder.Measure(new Size(280d, 320d));
            var tipW = Math.Max(_tipBorder.DesiredSize.Width, _tipBorder.ActualWidth);
            var tipH = Math.Max(_tipBorder.DesiredSize.Height, _tipBorder.ActualHeight);

            var canvasW = _canvas.ActualWidth > 0 ? _canvas.ActualWidth : _grid?.ActualWidth ?? 0d;
            var canvasH = _canvas.ActualHeight > 0 ? _canvas.ActualHeight : 108d;
            if (canvasW <= 0d || tipW <= 0d)
            {
                return;
            }

            // 以当前 ScrollViewer 可视右边界为准，避免滚动或靠右格子时被裁切.
            var visibleLeft = _scrollViewer is { ViewportWidth: > 0 } sv ? sv.HorizontalOffset : 0d;
            var visibleRight = _scrollViewer is { ViewportWidth: > 0 } sv2
                ? Math.Min(canvasW, sv2.HorizontalOffset + sv2.ViewportWidth)
                : canvasW;

            var preferredLeft = XamlCanvas.GetLeft(_tipBorder);
            var preferredTop = XamlCanvas.GetTop(_tipBorder);
            if (!double.IsFinite(preferredLeft))
            {
                preferredLeft = 0d;
            }

            if (!double.IsFinite(preferredTop))
            {
                preferredTop = 0d;
            }

            if (_hoveredCell is not null)
            {
                var cellLeft = XamlCanvas.GetLeft(_hoveredCell);
                var cellTop = XamlCanvas.GetTop(_hoveredCell);
                var cellW = _hoveredCell.ActualWidth > 0 ? _hoveredCell.ActualWidth : CellSizePx;
                var cellH = _hoveredCell.ActualHeight > 0 ? _hoveredCell.ActualHeight : CellSizePx;
                if (double.IsFinite(cellLeft))
                {
                    // 默认放在格子右侧；右侧放不下时明确翻转到格子左侧.
                    var candidateRight = cellLeft + cellW + 8d;
                    preferredLeft = candidateRight + tipW <= visibleRight - 4d
                        ? candidateRight
                        : cellLeft - tipW - 8d;
                }

                if (double.IsFinite(cellTop))
                {
                    preferredTop = cellTop + (cellH / 2d) - (tipH / 2d);
                }
            }

            var minLeft = visibleLeft + 2d;
            var maxLeft = Math.Max(minLeft, visibleRight - tipW - 4d);
            var clampedLeft = Math.Clamp(preferredLeft, minLeft, maxLeft);

            var maxTop = Math.Max(0d, canvasH - tipH - 2d);
            var clampedTop = Math.Clamp(preferredTop, 0d, maxTop);

            XamlCanvas.SetLeft(_tipBorder, Math.Round(clampedLeft));
            XamlCanvas.SetTop(_tipBorder, Math.Round(clampedTop));
        }
        finally
        {
            _isClampingTip = false;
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

    private static T? FindDescendantOfType<T>(DependencyObject root)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T target)
            {
                return target;
            }

            var nested = FindDescendantOfType<T>(child);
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
}
