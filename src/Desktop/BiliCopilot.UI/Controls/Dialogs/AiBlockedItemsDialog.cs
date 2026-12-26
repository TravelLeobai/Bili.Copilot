// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using BiliCopilot.UI.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace BiliCopilot.UI.Controls.Dialogs;

/// <summary>
/// 浮窗表格：展示被 AI 或过滤规则屏蔽的视频、动态、文章与评论记录，并在右侧提供网页直达链接.
/// </summary>
internal sealed partial class AiBlockedItemsDialog : ContentDialog
{
    private const int MaxVisibleRows = 200;
    private static readonly string[] FilterKinds = ["全部", AiBlockedLogService.KindVideo, AiBlockedLogService.KindMoment, AiBlockedLogService.KindArticle, AiBlockedLogService.KindComment];

    private readonly StackPanel _rowsPanel;
    private readonly TextBlock _countText;
    private readonly TextBlock _emptyText;
    private readonly ScrollViewer _tableScroll;
    private readonly TextBox _searchBox;
    private readonly Dictionary<string, Button> _filterButtons = new(StringComparer.Ordinal);
    private string _activeKind = "全部";

    public AiBlockedItemsDialog(XamlRoot xamlRoot)
    {
        XamlRoot = xamlRoot;
        Title = "AI 屏蔽记录";
        CloseButtonText = "关闭";
        DefaultButton = ContentDialogButton.Close;

        // 放宽 ContentDialog 默认 548×756 的尺寸上限，使其呈现为宽幅浮窗表格.
        var dialogWidth = Math.Clamp(xamlRoot.Size.Width - 120d, 720d, 1080d);
        var dialogHeight = Math.Clamp(xamlRoot.Size.Height - 180d, 380d, 640d);
        Resources["ContentDialogMaxWidth"] = Math.Max(dialogWidth + 80d, 1160d);
        Resources["ContentDialogMaxHeight"] = Math.Max(dialogHeight + 160d, 800d);

        var root = new Grid
        {
            Width = dialogWidth,
            Height = dialogHeight,
            RowSpacing = 12,
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // 顶栏：分类筛选 + 搜索 + 刷新 + 清空
        var toolbar = new Grid { ColumnSpacing = 12 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var filterStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        foreach (var kind in FilterKinds)
        {
            var captured = kind;
            var btn = new Button
            {
                Content = kind,
                Padding = new Thickness(12, 4, 12, 4),
                CornerRadius = new CornerRadius(14),
            };
            btn.Click += (_, _) =>
            {
                _activeKind = captured;
                UpdateFilterStyles();
                RefreshRows();
            };
            _filterButtons[kind] = btn;
            filterStrip.Children.Add(btn);
        }

        Grid.SetColumn(filterStrip, 0);
        toolbar.Children.Add(filterStrip);

        _searchBox = new TextBox
        {
            PlaceholderText = "搜索标题 / 作者 / 原因",
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 180,
        };
        _searchBox.TextChanged += (_, _) => RefreshRows();
        Grid.SetColumn(_searchBox, 1);
        toolbar.Children.Add(_searchBox);

        var rightActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _countText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.72,
            FontSize = 12,
            Margin = new Thickness(0, 0, 4, 0),
        };
        var refreshBtn = new Button { Content = "刷新" };
        refreshBtn.Click += (_, _) => RefreshRows();
        var clearBtn = new Button { Content = "清空" };
        clearBtn.Click += (_, _) =>
        {
            AiBlockedLogService.Clear();
            RefreshRows();
        };
        rightActions.Children.Add(_countText);
        rightActions.Children.Add(refreshBtn);
        rightActions.Children.Add(clearBtn);
        Grid.SetColumn(rightActions, 2);
        toolbar.Children.Add(rightActions);

        Grid.SetRow(toolbar, 0);
        root.Children.Add(toolbar);

        // 表头
        var headerBorder = new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(6, 6, 0, 0),
            Background = GetBrush("SubtleFillColorSecondaryBrush"),
            BorderBrush = GetBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1, 1, 1, 1),
        };
        var headerGrid = CreateRowGrid();
        AddHeaderCell(headerGrid, 0, "类型");
        AddHeaderCell(headerGrid, 1, "标题 / 内容");
        AddHeaderCell(headerGrid, 2, "作者");
        AddHeaderCell(headerGrid, 3, "屏蔽原因");
        AddHeaderCell(headerGrid, 4, "时间");
        AddHeaderCell(headerGrid, 5, "链接", HorizontalAlignment.Right);
        headerBorder.Child = headerGrid;
        Grid.SetRow(headerBorder, 1);
        root.Children.Add(headerBorder);

        // 表体容器
        var bodyFrame = new Border
        {
            CornerRadius = new CornerRadius(0, 0, 6, 6),
            Background = GetBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = GetBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1, 0, 1, 1),
        };
        var bodyHost = new Grid();
        _rowsPanel = new StackPanel();
        _tableScroll = new ScrollViewer
        {
            Content = _rowsPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        _emptyText = new TextBlock
        {
            Text = "暂无被 AI 或过滤规则屏蔽的内容\n开启 AI 推荐过滤或评论过滤后，命中的视频、文章、动态与评论会自动记录在这里。",
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.65,
            LineHeight = 22,
            Margin = new Thickness(24),
        };
        bodyHost.Children.Add(_tableScroll);
        bodyHost.Children.Add(_emptyText);
        bodyFrame.Child = bodyHost;
        Grid.SetRow(bodyFrame, 2);
        root.Children.Add(bodyFrame);

        Content = root;
        UpdateFilterStyles();
        RefreshRows();
    }

    private static Grid CreateRowGrid()
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.4, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(148) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
        return grid;
    }

    private static void AddHeaderCell(Grid grid, int column, string text, HorizontalAlignment alignment = HorizontalAlignment.Left)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            Opacity = 0.78,
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(tb, column);
        grid.Children.Add(tb);
    }

    private void UpdateFilterStyles()
    {
        var accentBrush = GetBrush("AccentFillColorDefaultBrush");
        var accentTextBrush = GetBrush("TextOnAccentFillColorPrimaryBrush");
        var subtleBrush = GetBrush("SubtleFillColorTransparentBrush");
        var defaultTextBrush = GetBrush("TextFillColorPrimaryBrush");

        foreach (var (kind, btn) in _filterButtons)
        {
            var active = string.Equals(kind, _activeKind, StringComparison.Ordinal);
            btn.Background = active ? accentBrush : subtleBrush;
            btn.Foreground = active ? accentTextBrush : defaultTextBrush;
        }
    }

    private void RefreshRows()
    {
        _rowsPanel.Children.Clear();
        var items = AiBlockedLogService.GetAll(_activeKind);
        var keyword = (_searchBox.Text ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(keyword))
        {
            items = items.Where(item =>
                item.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || item.Author.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || item.Reason.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || item.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        _countText.Text = items.Count > MaxVisibleRows
            ? $"共 {items.Count} 条（显示最新 {MaxVisibleRows}）"
            : $"共 {items.Count} 条";

        if (items.Count == 0)
        {
            _tableScroll.Visibility = Visibility.Collapsed;
            _emptyText.Visibility = Visibility.Visible;
            return;
        }

        _emptyText.Visibility = Visibility.Collapsed;
        _tableScroll.Visibility = Visibility.Visible;

        var count = Math.Min(items.Count, MaxVisibleRows);
        var dividerBrush = GetBrush("DividerStrokeColorDefaultBrush");
        var altBrush = GetBrush("SubtleFillColorTertiaryBrush");

        for (var i = 0; i < count; i++)
        {
            var item = items[i];
            var rowGrid = CreateRowGrid();

            // 类型徽章
            var badge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Background = GetKindBadgeBackground(item.Kind),
                Child = new TextBlock
                {
                    Text = item.Kind,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
                },
            };
            Grid.SetColumn(badge, 0);
            rowGrid.Children.Add(badge);

            // 标题 / 内容
            var titleText = new TextBlock
            {
                Text = item.Title,
                MaxLines = 2,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 13,
            };
            ToolTipService.SetToolTip(titleText, string.IsNullOrEmpty(item.Id) ? item.Title : $"{item.Title}\nID: {item.Id}");
            Grid.SetColumn(titleText, 1);
            rowGrid.Children.Add(titleText);

            // 作者
            var authorText = new TextBlock
            {
                Text = string.IsNullOrEmpty(item.Author) ? "—" : item.Author,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                Opacity = 0.8,
            };
            if (!string.IsNullOrEmpty(item.Author))
            {
                ToolTipService.SetToolTip(authorText, item.Author);
            }

            Grid.SetColumn(authorText, 2);
            rowGrid.Children.Add(authorText);

            // 原因
            var reasonDisplay = item.Confidence > 0d && item.Confidence < 0.999d
                ? $"{item.Reason} ({item.Confidence * 100d:0}%)"
                : item.Reason;
            var reasonText = new TextBlock
            {
                Text = reasonDisplay,
                MaxLines = 2,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                Opacity = 0.85,
            };
            ToolTipService.SetToolTip(reasonText, reasonDisplay);
            Grid.SetColumn(reasonText, 3);
            rowGrid.Children.Add(reasonText);

            // 时间
            var timeStr = "—";
            var fullTime = string.Empty;
            if (item.BlockedAtUnix > 0)
            {
                var dt = DateTimeOffset.FromUnixTimeSeconds(item.BlockedAtUnix).ToLocalTime();
                timeStr = dt.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
                fullTime = dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            }

            var timeText = new TextBlock
            {
                Text = timeStr,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                Opacity = 0.68,
            };
            if (!string.IsNullOrEmpty(fullTime))
            {
                ToolTipService.SetToolTip(timeText, fullTime);
            }

            Grid.SetColumn(timeText, 4);
            rowGrid.Children.Add(timeText);

            // 右侧链接
            if (Uri.TryCreate(item.Url, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                var link = new HyperlinkButton
                {
                    Content = "打开网页",
                    NavigateUri = uri,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Padding = new Thickness(6, 2, 6, 2),
                    FontSize = 12,
                };
                ToolTipService.SetToolTip(link, item.Url);
                Grid.SetColumn(link, 5);
                rowGrid.Children.Add(link);
            }
            else
            {
                var noneText = new TextBlock
                {
                    Text = "无链接",
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 12,
                    Opacity = 0.45,
                };
                Grid.SetColumn(noneText, 5);
                rowGrid.Children.Add(noneText);
            }

            var rowBorder = new Border
            {
                Padding = new Thickness(12, 10, 12, 10),
                BorderBrush = dividerBrush,
                BorderThickness = new Thickness(0, 0, 0, i == count - 1 ? 0 : 1),
                Background = i % 2 == 1 ? altBrush : null,
                Child = rowGrid,
            };
            _rowsPanel.Children.Add(rowBorder);
        }
    }

    private static Brush GetKindBadgeBackground(string kind) => kind switch
    {
        AiBlockedLogService.KindVideo => new SolidColorBrush(Color.FromArgb(255, 0, 120, 212)),
        AiBlockedLogService.KindMoment => new SolidColorBrush(Color.FromArgb(255, 16, 137, 118)),
        AiBlockedLogService.KindArticle => new SolidColorBrush(Color.FromArgb(255, 198, 105, 0)),
        AiBlockedLogService.KindComment => new SolidColorBrush(Color.FromArgb(255, 135, 100, 184)),
        _ => new SolidColorBrush(Color.FromArgb(255, 96, 96, 96)),
    };

    private static Brush? GetBrush(string key)
    {
        if (Application.Current?.Resources is not null && Application.Current.Resources.TryGetValue(key, out var val) && val is Brush brush)
        {
            return brush;
        }

        return null;
    }
}
