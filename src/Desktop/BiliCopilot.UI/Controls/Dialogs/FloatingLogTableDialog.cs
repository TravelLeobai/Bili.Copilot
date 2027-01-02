// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using DevWinUI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;
using PagerControl = DevWinUI.PagerControl;
using PagerControlButtonVisibility = DevWinUI.PagerControlButtonVisibility;
using PagerControlDisplayMode = DevWinUI.PagerControlDisplayMode;

namespace BiliCopilot.UI.Controls.Dialogs;

/// <summary>
/// 日志表格行的右侧操作按钮（如兴趣反馈里的「洗白」/「删除」），点击后弹出二次确认浮层.
/// </summary>
internal sealed record FloatingLogRowAction(
    string Label,
    Color BackgroundColor,
    string ConfirmTitle,
    string ConfirmMessage,
    string ConfirmButtonText,
    Action OnConfirmed,
    Symbol Icon = Symbol.Delete);

/// <summary>
/// 浮窗日志表格的一行通用展示数据（供 AI 屏蔽记录 / 字幕广告日志、画质解锁历史日志、兴趣反馈日志共用）.
/// </summary>
internal sealed record FloatingLogTableRow(
    string BadgeText,
    Color BadgeColor,
    string Title,
    string? Subtitle,
    string? CoverUrl,
    string Author,
    string Detail,
    string? DetailTooltip,
    long TimestampUnix,
    string Url,
    string SearchBlob,
    FloatingLogRowAction? RowAction = null);

/// <summary>
/// <see cref="FloatingLogTableDialog"/> 配置项.
/// </summary>
internal sealed record FloatingLogTableOptions(
    string Title,
    IReadOnlyList<string> FilterKinds,
    string ContentHeader,
    string AuthorHeader,
    string DetailHeader,
    string SearchPlaceholder,
    string EmptyText,
    Func<string, List<FloatingLogTableRow>> LoadRows,
    Action ClearRows,
    Func<Task<string?>>? ExportAsync = null,
    Func<Task<bool>>? BackfillAsync = null,
    bool ShowActionColumn = false);

/// <summary>
/// 通用宽幅浮窗日志表格弹窗：分类筛选胶囊 + 搜索 + 刷新 + 清空 + 可选导出 + ComboBox 分页器 + 可选封面缩略图 + 右侧网页链接.
/// </summary>
internal sealed partial class FloatingLogTableDialog : ContentDialog
{
    private const int PageSize = 20;

    private readonly FloatingLogTableOptions _options;
    private readonly StackPanel _rowsPanel;
    private readonly TextBlock _countText;
    private readonly TextBlock _emptyText;
    private readonly TextBlock _pageRangeText;
    private readonly Grid _footerBar;
    private readonly PagerControl _pager;
    private readonly ScrollViewer _tableScroll;
    private readonly Microsoft.UI.Xaml.Controls.TextBox _searchBox;
    private readonly Button? _exportBtn;
    private readonly Grid _confirmOverlay;
    private readonly TextBlock _confirmTitleText;
    private readonly TextBlock _confirmMessageText;
    private readonly Button _confirmAcceptBtn;
    private readonly Button _confirmCancelBtn;
    private Action? _pendingConfirmAction;
    private readonly Dictionary<string, Button> _filterButtons = new(StringComparer.Ordinal);
    private string _activeKind;
    private List<FloatingLogTableRow> _filteredItems = [];
    private int _currentPageIndex;
    private bool _suppressPageEvent;

    public FloatingLogTableDialog(XamlRoot xamlRoot, FloatingLogTableOptions options)
    {
        _options = options;
        _activeKind = options.FilterKinds.Count > 0 ? options.FilterKinds[0] : "全部";

        XamlRoot = xamlRoot;
        Title = options.Title;
        CloseButtonText = "关闭";
        DefaultButton = ContentDialogButton.Close;

        var dialogWidth = Math.Clamp(xamlRoot.Size.Width - 120d, 740d, 1120d);
        var dialogHeight = Math.Clamp(xamlRoot.Size.Height - 280d, 340d, 540d);
        Resources["ContentDialogMaxWidth"] = Math.Max(dialogWidth + 80d, 1200d);
        Resources["ContentDialogMaxHeight"] = Math.Max(dialogHeight + 260d, 860d);

        var root = new Grid
        {
            Width = dialogWidth,
            Height = dialogHeight,
            RowSpacing = 10,
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 顶栏：分类筛选 + 搜索 + 统计/导出/刷新/清空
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
        foreach (var kind in options.FilterKinds)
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
                _currentPageIndex = 0;
                UpdateFilterStyles();
                RefreshRows();
            };
            _filterButtons[kind] = btn;
            filterStrip.Children.Add(btn);
        }

        Grid.SetColumn(filterStrip, 0);
        toolbar.Children.Add(filterStrip);

        _searchBox = new Microsoft.UI.Xaml.Controls.TextBox
        {
            PlaceholderText = options.SearchPlaceholder,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 160,
        };
        _searchBox.TextChanged += (_, _) =>
        {
            _currentPageIndex = 0;
            RefreshRows();
        };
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
        rightActions.Children.Add(_countText);

        if (options.ExportAsync is not null)
        {
            _exportBtn = new Button { Content = "导出日志" };
            _exportBtn.Click += async (_, _) =>
            {
                _exportBtn.IsEnabled = false;
                _exportBtn.Content = "导出中…";
                try
                {
                    var path = await options.ExportAsync();
                    _countText.Text = string.IsNullOrEmpty(path) ? "导出失败" : "已导出到桌面";
                }
                finally
                {
                    _exportBtn.Content = "导出日志";
                    _exportBtn.IsEnabled = true;
                }
            };
            rightActions.Children.Add(_exportBtn);
        }

        var refreshBtn = new Button { Content = "刷新" };
        refreshBtn.Click += (_, _) => RefreshRows();
        var clearBtn = new Button { Content = "清空" };
        clearBtn.Click += (_, _) =>
        {
            options.ClearRows();
            _currentPageIndex = 0;
            RefreshRows();
        };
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
            BorderThickness = new Thickness(1),
        };
        var headerGrid = CreateRowGrid(options.ShowActionColumn);
        AddHeaderCell(headerGrid, 0, "类型");
        AddHeaderCell(headerGrid, 1, options.ContentHeader);
        AddHeaderCell(headerGrid, 2, options.AuthorHeader);
        AddHeaderCell(headerGrid, 3, options.DetailHeader);
        AddHeaderCell(headerGrid, 4, "时间");
        AddHeaderCell(headerGrid, 5, "链接", HorizontalAlignment.Right);
        if (options.ShowActionColumn)
        {
            AddHeaderCell(headerGrid, 6, "操作", HorizontalAlignment.Right);
        }
        headerBorder.Child = headerGrid;
        Grid.SetRow(headerBorder, 1);
        root.Children.Add(headerBorder);

        // 表体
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
            Text = options.EmptyText,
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

        // 底部页脚：范围提示 + ComboBox 模式 PagerControl（预留固定最小高度，避免被 ContentDialog 底边裁切）
        _footerBar = new Grid
        {
            MinHeight = 40,
            Margin = new Thickness(2, 2, 2, 4),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _footerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _footerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _pageRangeText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            Opacity = 0.72,
        };
        Grid.SetColumn(_pageRangeText, 0);
        _footerBar.Children.Add(_pageRangeText);

        _pager = new PagerControl
        {
            DisplayMode = PagerControlDisplayMode.ComboBox,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            MinHeight = 32,
            FirstButtonVisibility = PagerControlButtonVisibility.Visible,
            PreviousButtonVisibility = PagerControlButtonVisibility.Visible,
            NextButtonVisibility = PagerControlButtonVisibility.Visible,
            LastButtonVisibility = PagerControlButtonVisibility.Visible,
            PrefixText = "第",
            SuffixText = "页 / 共",
        };
        _pager.SelectedIndexChanged += (_, args) =>
        {
            if (_suppressPageEvent)
            {
                return;
            }

            if (args.NewPageIndex >= 0 && args.NewPageIndex != _currentPageIndex)
            {
                _currentPageIndex = args.NewPageIndex;
                RenderCurrentPage();
                _tableScroll.ChangeView(null, 0, null, true);
            }
        };
        Grid.SetColumn(_pager, 1);
        _footerBar.Children.Add(_pager);

        Grid.SetRow(_footerBar, 3);
        root.Children.Add(_footerBar);

        // 内嵌二次确认浮层（WinUI 3 不允许在已打开的 ContentDialog 上再 ShowAsync 第二个 ContentDialog）
        _confirmTitleText = new TextBlock
        {
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        _confirmMessageText = new TextBlock
        {
            FontSize = 13,
            Opacity = 0.85,
            LineHeight = 20,
            TextWrapping = TextWrapping.Wrap,
        };
        _confirmCancelBtn = new Button
        {
            Content = "取消",
            MinWidth = 88,
        };
        _confirmCancelBtn.Click += (_, _) => ResolveConfirm(false);
        _confirmAcceptBtn = new Button
        {
            Content = "确认",
            MinWidth = 96,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
        };
        _confirmAcceptBtn.Click += (_, _) => ResolveConfirm(true);

        var confirmButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
        };
        confirmButtons.Children.Add(_confirmCancelBtn);
        confirmButtons.Children.Add(_confirmAcceptBtn);

        var confirmCard = new Border
        {
            Width = 420,
            MaxWidth = Math.Max(320, dialogWidth - 48),
            Padding = new Thickness(24),
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = CreateOpaqueRowBrush(alternate: false),
            BorderBrush = GetBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 10,
                Children = { _confirmTitleText, _confirmMessageText, confirmButtons },
            },
        };
        var confirmBackdrop = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)),
        };
        confirmBackdrop.Tapped += (_, _) => ResolveConfirm(false);

        _confirmOverlay = new Grid
        {
            Visibility = Visibility.Collapsed,
            Children = { confirmBackdrop, confirmCard },
        };
        Grid.SetRowSpan(_confirmOverlay, 4);
        root.Children.Add(_confirmOverlay);

        Content = root;
        UpdateFilterStyles();
        RefreshRows();

        if (options.BackfillAsync is not null)
        {
            Opened += async (_, _) =>
            {
                try
                {
                    var changed = await options.BackfillAsync();
                    if (changed && DispatcherQueue is not null)
                    {
                        DispatcherQueue.TryEnqueue(RefreshRows);
                    }
                }
                catch
                {
                }
            };
        }
    }

    private static Grid CreateRowGrid(bool showActionColumn)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.4, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(showActionColumn ? 72 : 84) });
        if (showActionColumn)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
        }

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
        var items = _options.LoadRows(_activeKind);
        var keyword = (_searchBox.Text ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(keyword))
        {
            items = items.Where(item => item.SearchBlob.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        _filteredItems = items;
        _countText.Text = $"共 {items.Count} 条";

        var pageCount = Math.Max(1, (int)Math.Ceiling(items.Count / (double)PageSize));
        _currentPageIndex = Math.Clamp(_currentPageIndex, 0, pageCount - 1);

        _suppressPageEvent = true;
        try
        {
            _pager.NumberOfPages = pageCount;
            _pager.SelectedPageIndex = _currentPageIndex;
        }
        finally
        {
            _suppressPageEvent = false;
        }

        RenderCurrentPage();
    }

    private void RenderCurrentPage()
    {
        _rowsPanel.Children.Clear();
        var items = _filteredItems;
        if (items.Count == 0)
        {
            _tableScroll.Visibility = Visibility.Collapsed;
            _emptyText.Visibility = Visibility.Visible;
            _footerBar.Visibility = Visibility.Collapsed;
            return;
        }

        _emptyText.Visibility = Visibility.Collapsed;
        _tableScroll.Visibility = Visibility.Visible;
        _footerBar.Visibility = Visibility.Visible;

        var start = _currentPageIndex * PageSize;
        var end = Math.Min(items.Count, start + PageSize);
        var count = end - start;
        var pageCount = Math.Max(1, (int)Math.Ceiling(items.Count / (double)PageSize));
        _pageRangeText.Text = $"显示第 {start + 1}–{end} 条，共 {items.Count} 条 · 第 {_currentPageIndex + 1}/{pageCount} 页";

        var dividerBrush = GetBrush("DividerStrokeColorDefaultBrush");
        var altBrush = GetBrush("SubtleFillColorTertiaryBrush");
        var opaqueEvenBrush = CreateOpaqueRowBrush(alternate: false);
        var opaqueOddBrush = CreateOpaqueRowBrush(alternate: true);

        for (var idx = 0; idx < count; idx++)
        {
            var item = items[start + idx];
            var i = idx;
            var rowGrid = CreateRowGrid(_options.ShowActionColumn);

            // 类型/状态徽章
            var badge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(item.BadgeColor),
                Child = new TextBlock
                {
                    Text = item.BadgeText,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
                },
            };
            Grid.SetColumn(badge, 0);
            rowGrid.Children.Add(badge);

            // 标题 / 内容（可选封面缩略图 + 副标题 BV 号）
            var textStack = new StackPanel
            {
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
            };
            textStack.Children.Add(new TextBlock
            {
                Text = item.Title,
                MaxLines = 2,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontSize = 13,
            });
            if (!string.IsNullOrWhiteSpace(item.Subtitle))
            {
                textStack.Children.Add(new TextBlock
                {
                    Text = item.Subtitle,
                    MaxLines = 1,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    FontSize = 11,
                    Opacity = 0.62,
                });
            }

            FrameworkElement contentCell;
            if (!string.IsNullOrWhiteSpace(item.CoverUrl)
                && Uri.TryCreate(item.CoverUrl, UriKind.Absolute, out var coverUri)
                && (coverUri.Scheme == Uri.UriSchemeHttp || coverUri.Scheme == Uri.UriSchemeHttps))
            {
                var contentGrid = new Grid { ColumnSpacing = 10 };
                contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
                contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var coverFrame = new Border
                {
                    Width = 64,
                    Height = 36,
                    CornerRadius = new CornerRadius(4),
                    Background = GetBrush("SubtleFillColorSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new Image
                    {
                        Source = new BitmapImage(coverUri) { DecodePixelWidth = 128 },
                        Stretch = Stretch.UniformToFill,
                    },
                };
                Grid.SetColumn(coverFrame, 0);
                Grid.SetColumn(textStack, 1);
                contentGrid.Children.Add(coverFrame);
                contentGrid.Children.Add(textStack);
                contentCell = contentGrid;
            }
            else
            {
                contentCell = textStack;
            }

            ToolTipService.SetToolTip(
                contentCell,
                string.IsNullOrWhiteSpace(item.Subtitle) ? item.Title : $"{item.Title}\n{item.Subtitle}");
            Grid.SetColumn(contentCell, 1);
            rowGrid.Children.Add(contentCell);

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

            // 详情 / 原因
            var detailText = new TextBlock
            {
                Text = item.Detail,
                MaxLines = 2,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                Opacity = 0.85,
            };
            ToolTipService.SetToolTip(detailText, string.IsNullOrWhiteSpace(item.DetailTooltip) ? item.Detail : item.DetailTooltip);
            Grid.SetColumn(detailText, 3);
            rowGrid.Children.Add(detailText);

            // 时间
            var timeStr = "—";
            var fullTime = string.Empty;
            if (item.TimestampUnix > 0)
            {
                var dt = DateTimeOffset.FromUnixTimeSeconds(item.TimestampUnix).ToLocalTime();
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

            if (_options.ShowActionColumn && item.RowAction is { } rowAction)
            {
                var solidBg = new SolidColorBrush(Color.FromArgb(255, rowAction.BackgroundColor.R, rowAction.BackgroundColor.G, rowAction.BackgroundColor.B));
                var solidFg = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
                var actionBtn = new Button
                {
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 4,
                        Children =
                        {
                            new Viewbox
                            {
                                Width = 12,
                                Height = 12,
                                VerticalAlignment = VerticalAlignment.Center,
                                Child = new SymbolIcon(rowAction.Icon) { Foreground = solidFg },
                            },
                            new TextBlock { Text = rowAction.Label, FontSize = 12, Foreground = solidFg, VerticalAlignment = VerticalAlignment.Center },
                        },
                    },
                    Background = solidBg,
                    Foreground = solidFg,
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 4, 10, 4),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                actionBtn.Click += (_, _) => ShowConfirm(
                    rowAction.ConfirmTitle,
                    rowAction.ConfirmMessage,
                    rowAction.ConfirmButtonText,
                    rowAction.BackgroundColor,
                    () =>
                    {
                        rowAction.OnConfirmed();
                        RefreshRows();
                    });
                Grid.SetColumn(actionBtn, 6);
                rowGrid.Children.Add(actionBtn);
            }

            var rowBorder = new Border
            {
                Padding = new Thickness(12, 10, 12, 10),
                BorderBrush = dividerBrush,
                BorderThickness = new Thickness(0, 0, 0, i == count - 1 ? 0 : 1),
                Background = _options.ShowActionColumn
                    ? (i % 2 == 1 ? opaqueOddBrush : opaqueEvenBrush)
                    : (i % 2 == 1 ? altBrush : null),
                Child = rowGrid,
            };
            _rowsPanel.Children.Add(rowBorder);
        }
    }

    private void ShowConfirm(string title, string message, string confirmText, Color confirmColor, Action onConfirmed)
    {
        _confirmTitleText.Text = title;
        _confirmMessageText.Text = message;
        _confirmAcceptBtn.Content = confirmText;
        _confirmAcceptBtn.Background = new SolidColorBrush(Color.FromArgb(255, confirmColor.R, confirmColor.G, confirmColor.B));
        _pendingConfirmAction = onConfirmed;
        _confirmOverlay.Visibility = Visibility.Visible;
    }

    private void ResolveConfirm(bool accepted)
    {
        _confirmOverlay.Visibility = Visibility.Collapsed;
        var pending = _pendingConfirmAction;
        _pendingConfirmAction = null;
        if (accepted)
        {
            pending?.Invoke();
        }
    }

    private SolidColorBrush CreateOpaqueRowBrush(bool alternate)
    {
        var isDark = ActualTheme == ElementTheme.Dark
            || (ActualTheme == ElementTheme.Default && Application.Current?.RequestedTheme == ApplicationTheme.Dark);
        if (isDark)
        {
            return new SolidColorBrush(alternate
                ? Color.FromArgb(255, 42, 42, 42)
                : Color.FromArgb(255, 34, 34, 34));
        }

        return new SolidColorBrush(alternate
            ? Color.FromArgb(255, 245, 245, 245)
            : Color.FromArgb(255, 255, 255, 255));
    }

    private static Brush? GetBrush(string key)
    {
        if (Application.Current?.Resources is not null && Application.Current.Resources.TryGetValue(key, out var val) && val is Brush brush)
        {
            return brush;
        }

        return null;
    }
}
