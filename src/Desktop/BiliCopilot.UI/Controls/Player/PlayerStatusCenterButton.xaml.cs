// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Core;
using DevWinUI;
using FluentIcons.Common;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using SymbolIcon = FluentIcons.WinUI.SymbolIcon;
using Symbol = FluentIcons.Common.Symbol;

namespace BiliCopilot.UI.Controls.Player;

/// <summary>
/// 播放界面右下角圆形 DevWinUI StatusCenter 按钮：
/// - 常态背景/透明度与其它控制按钮一致，图标使用 DevWinUI 原生 StatusCenter 图标；
/// - 有任务进行中时呈现 DevWinUI 同款外圈旋转 ProgressRing + 中心 InfoBadge 计数动画；
/// - 展开后圆底与前景着色与右下角「弹」按钮（ToggleButtonBackgroundChecked / ForegroundChecked）完全一致；
/// - 弹窗卡片完全模仿 DevWinUI StatusCenterItem 布局（左圆状态徽章 + 标题/进度条/详情 + 右侧展开/关闭按钮）。
/// </summary>
public sealed partial class PlayerStatusCenterButton : UserControl
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(PlayerViewModel),
            typeof(PlayerStatusCenterButton),
            new PropertyMetadata(default, OnViewModelChanged));

    private static readonly string[] Categories =
    [
        "全部",
        PlayerViewModel.SessionCategoryAdSkip,
        PlayerViewModel.SessionCategoryAi,
        PlayerViewModel.SessionCategoryQuality,
        PlayerViewModel.SessionCategoryCdn,
        PlayerViewModel.SessionCategoryFilter,
    ];

    private readonly Dictionary<string, Button> _filterButtons = new(StringComparer.Ordinal);
    private string _activeCategory = "全部";
    private bool _isOpen;
    private PlayerViewModel? _hookedVm;

    public PlayerStatusCenterButton()
    {
        InitializeComponent();
        BuildFilterButtons();
        Loaded += (_, _) => HookViewModel(ViewModel);
        Unloaded += (_, _) => UnhookViewModel();
    }

    public PlayerViewModel? ViewModel
    {
        get => (PlayerViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PlayerStatusCenterButton control)
        {
            control.HookViewModel(e.NewValue as PlayerViewModel);
        }
    }

    private void HookViewModel(PlayerViewModel? vm)
    {
        if (ReferenceEquals(_hookedVm, vm))
        {
            return;
        }

        UnhookViewModel();
        _hookedVm = vm;
        if (_hookedVm is not null)
        {
            _hookedVm.SessionLogsChanged += OnSessionLogsChanged;
        }

        UpdateButtonStatusAnimation();
        RefreshContent();
    }

    private void UnhookViewModel()
    {
        if (_hookedVm is not null)
        {
            _hookedVm.SessionLogsChanged -= OnSessionLogsChanged;
            _hookedVm = null;
        }
    }

    private void OnSessionLogsChanged(object? sender, EventArgs e)
    {
        void Apply()
        {
            UpdateButtonStatusAnimation();
            if (_isOpen)
            {
                RefreshContent();
            }
        }

        if (DispatcherQueue is { } dispatcher && !dispatcher.HasThreadAccess)
        {
            dispatcher.TryEnqueue(Apply);
            return;
        }

        Apply();
    }

    private void UpdateButtonStatusAnimation()
    {
        var activeCount = _hookedVm?.ActiveSessionTaskCount ?? 0;
        var hasActive = activeCount > 0;

        StatusIcon.Visibility = hasActive ? Visibility.Collapsed : Visibility.Visible;
        ActiveProgressRing.Visibility = hasActive ? Visibility.Visible : Visibility.Collapsed;
        ActiveProgressRing.IsActive = hasActive;
        ActiveCountBadge.Visibility = hasActive ? Visibility.Visible : Visibility.Collapsed;
        ActiveCountBadge.Value = activeCount;
    }

    private void BuildFilterButtons()
    {
        FilterPanel.Children.Clear();
        _filterButtons.Clear();

        foreach (var cat in Categories)
        {
            var captured = cat;
            var btn = new Button
            {
                Content = cat,
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11,
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(0),
            };
            btn.Click += (_, _) =>
            {
                _activeCategory = captured;
                UpdateFilterStyles();
                RefreshContent();
            };
            _filterButtons[cat] = btn;
            FilterPanel.Children.Add(btn);
        }

        UpdateFilterStyles();
    }

    private void UpdateFilterStyles()
    {
        var activeBg = GetBrush("ToggleButtonBackgroundChecked") ?? GetBrush("AccentFillColorDefaultBrush");
        var activeFg = GetBrush("ToggleButtonForegroundChecked");
        if (activeFg is null && activeBg is SolidColorBrush sb)
        {
            activeFg = new SolidColorBrush(GetContrastForeground(sb.Color));
        }

        var idleBg = GetBrush("SubtleFillColorSecondaryBrush");
        var idleFg = GetBrush("TextFillColorPrimaryBrush");

        foreach (var (cat, btn) in _filterButtons)
        {
            var active = string.Equals(cat, _activeCategory, StringComparison.Ordinal);
            btn.Background = active ? activeBg : idleBg;
            btn.Foreground = active ? activeFg : idleFg;
        }
    }

    private void OnFlyoutOpened(object sender, object e)
    {
        _isOpen = true;
        if (ViewModel is not null)
        {
            ViewModel.IsPopupVisible = true;
        }

        ApplyOpenVisualState();
        UpdateFilterStyles();
        UpdateButtonStatusAnimation();
        RefreshContent();
    }

    private void OnFlyoutClosed(object sender, object e)
    {
        _isOpen = false;
        if (ViewModel is not null)
        {
            ViewModel.IsPopupVisible = false;
        }

        ApplyIdleVisualState();
    }

    private void ApplyOpenVisualState()
    {
        // 与右下角「弹」按钮（TogglePlayerIconButtonStyle Checked 态）使用完全一致的画刷与前景色.
        var bg = GetBrush("ToggleButtonBackgroundChecked") ?? GetBrush("AccentFillColorDefaultBrush");
        if (bg is not null)
        {
            TriggerButton.Background = bg;
        }

        var fg = GetBrush("ToggleButtonForegroundChecked");
        if (fg is null && bg is SolidColorBrush sb)
        {
            fg = new SolidColorBrush(GetContrastForeground(sb.Color));
        }

        if (fg is not null)
        {
            TriggerButton.Foreground = fg;
            StatusIcon.Foreground = fg;
        }
    }

    private void ApplyIdleVisualState()
    {
        if (GetBrush("BasicPlayerButtonBackground") is Brush bg)
        {
            TriggerButton.Background = bg;
        }

        if (GetBrush("BasicPlayerButtonForeground") is Brush fg)
        {
            TriggerButton.Foreground = fg;
            StatusIcon.Foreground = fg;
        }
        else
        {
            TriggerButton.ClearValue(Control.ForegroundProperty);
            StatusIcon.ClearValue(IconElement.ForegroundProperty);
        }
    }

    private void RefreshContent()
    {
        var vm = ViewModel;
        AiSpendText.Text = vm is null ? "AI ¥0.0000" : $"AI {vm.SessionAiSpendText}";
        LogListPanel.Children.Clear();

        if (vm is null || vm.SessionLogs.Count == 0)
        {
            LogScroll.Visibility = Visibility.Collapsed;
            EmptyStateText.Visibility = Visibility.Visible;
            ClearButton.IsEnabled = false;
            return;
        }

        ClearButton.IsEnabled = true;
        var filtered = string.Equals(_activeCategory, "全部", StringComparison.Ordinal)
            ? vm.SessionLogs.ToList()
            : vm.SessionLogs.Where(item => string.Equals(item.Category, _activeCategory, StringComparison.Ordinal)).ToList();

        if (filtered.Count == 0)
        {
            LogScroll.Visibility = Visibility.Collapsed;
            EmptyStateText.Visibility = Visibility.Visible;
            return;
        }

        EmptyStateText.Visibility = Visibility.Collapsed;
        LogScroll.Visibility = Visibility.Visible;

        var cardBg = GetBrush("CardBackgroundFillColorDefaultBrush");
        var stroke = GetBrush("CardStrokeColorDefaultBrush");

        foreach (var item in filtered)
        {
            LogListPanel.Children.Add(BuildStatusCenterItemCard(item, cardBg, stroke));
        }
    }

    private Border BuildStatusCenterItemCard(PlayerSessionLogItem item, Brush? cardBg, Brush? stroke)
    {
        var (iconBg, iconFg, symbol) = ResolveStatusVisual(item);

        // 严格模仿 DevWinUI StatusCenterItem 卡片布局：
        // [左侧圆形状态图标 36×36] | [标题 + 可选进度条 + 详情/时间] | [右侧展开/关闭按钮]
        var rootGrid = new Grid { ColumnSpacing = 12 };
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 左侧圆形状态图标（进行中带旋转小圆环）
        FrameworkElement badgeInner;
        if (item.IsInProgress)
        {
            badgeInner = new ProgressRing
            {
                Width = 18,
                Height = 18,
                IsActive = true,
                IsIndeterminate = true,
                Foreground = new SolidColorBrush(iconFg),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        else
        {
            badgeInner = new SymbolIcon
            {
                Symbol = symbol,
                FontSize = 15,
                Foreground = new SolidColorBrush(iconFg),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        var iconCircle = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(18),
            Background = new SolidColorBrush(iconBg),
            VerticalAlignment = VerticalAlignment.Top,
            Child = badgeInner,
        };
        Grid.SetColumn(iconCircle, 0);
        rootGrid.Children.Add(iconCircle);

        // 中部标题 + 进度条 + 详情/时间
        var contentStack = new StackPanel
        {
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        contentStack.Children.Add(new TextBlock
        {
            Text = $"{item.Category} · {item.Message}",
            FontSize = 13,
            FontWeight = FontWeights.Normal,
            TextWrapping = TextWrapping.Wrap,
        });

        TextBlock? detailBlock = null;
        if (item.IsInProgress)
        {
            contentStack.Children.Add(new ProgressBar
            {
                IsIndeterminate = true,
                Height = 3,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            });
            detailBlock = new TextBlock
            {
                Text = item.HasDetail ? $"{item.TimeText} · {item.Detail}" : $"{item.TimeText} · 处理中…",
                FontSize = 11.5,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
            };
            contentStack.Children.Add(detailBlock);
        }
        else if (item.HasDetail)
        {
            detailBlock = new TextBlock
            {
                Text = $"{item.TimeText} · {item.Detail}",
                FontSize = 11.5,
                Opacity = 0.68,
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Visible,
            };
            contentStack.Children.Add(detailBlock);
        }
        else
        {
            contentStack.Children.Add(new TextBlock
            {
                Text = item.TimeText,
                FontSize = 11,
                Opacity = 0.56,
            });
        }

        Grid.SetColumn(contentStack, 1);
        rootGrid.Children.Add(contentStack);

        // 右侧操作区（有详情时给折叠箭头，已完成项给 × 关闭按钮）
        var rightStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        if (detailBlock is not null && !item.IsInProgress)
        {
            var chevronIcon = new SymbolIcon
            {
                Symbol = Symbol.ChevronUp,
                FontSize = 12,
                Opacity = 0.72,
            };
            var toggleBtn = new Button
            {
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = chevronIcon,
            };
            ToolTipService.SetToolTip(toggleBtn, "展开/收起详情");
            toggleBtn.Click += (_, _) =>
            {
                var expanded = detailBlock.Visibility == Visibility.Visible;
                detailBlock.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
                chevronIcon.Symbol = expanded ? Symbol.ChevronDown : Symbol.ChevronUp;
            };
            rightStack.Children.Add(toggleBtn);
        }

        var dismissBtn = new Button
        {
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = new SymbolIcon
            {
                Symbol = Symbol.Dismiss,
                FontSize = 11,
                Opacity = 0.72,
            },
        };
        ToolTipService.SetToolTip(dismissBtn, "移除此条记录");
        var captured = item;
        dismissBtn.Click += (_, _) => ViewModel?.RemoveSessionLog(captured);
        rightStack.Children.Add(dismissBtn);

        Grid.SetColumn(rightStack, 2);
        rootGrid.Children.Add(rightStack);

        return new Border
        {
            Padding = new Thickness(12, 10, 10, 10),
            CornerRadius = new CornerRadius(8),
            Background = cardBg,
            BorderBrush = stroke,
            BorderThickness = new Thickness(1),
            Child = rootGrid,
        };
    }

    private static (Color Bg, Color Fg, Symbol Icon) ResolveStatusVisual(PlayerSessionLogItem item)
    {
        if (item.IsInProgress)
        {
            return (Color.FromArgb(46, 56, 152, 236), Color.FromArgb(255, 88, 178, 255), Symbol.ArrowSync);
        }

        if (item.IsError)
        {
            return (Color.FromArgb(46, 226, 70, 62), Color.FromArgb(255, 255, 112, 106), Symbol.ErrorCircle);
        }

        if (item.IsWarning)
        {
            return (Color.FromArgb(46, 232, 166, 36), Color.FromArgb(255, 252, 198, 72), Symbol.Warning);
        }

        return (Color.FromArgb(44, 58, 178, 92), Color.FromArgb(255, 108, 214, 134), Symbol.Checkmark);
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        ViewModel?.ClearSessionLogs();
        UpdateButtonStatusAnimation();
        RefreshContent();
    }

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null)
        {
            return;
        }

        ExportButton.IsEnabled = false;
        ExportButton.Content = "导出中…";
        try
        {
            var path = await ViewModel.ExportSessionLogsAsync();
            SubtitleText.Text = string.IsNullOrEmpty(path) ? "导出失败，请查看日志" : "已导出 .log 到桌面";
        }
        finally
        {
            ExportButton.Content = "导出";
            ExportButton.IsEnabled = true;
        }
    }

    private static Color GetContrastForeground(Color bg)
    {
        var lum = (0.2126 * bg.R + 0.7152 * bg.G + 0.0722 * bg.B) / 255d;
        return lum > 0.56 ? Colors.Black : Colors.White;
    }

    private static Brush? GetBrush(string key)
        => Application.Current?.Resources is not null
            && Application.Current.Resources.TryGetValue(key, out var val)
            && val is Brush brush
                ? brush
                : null;
}
