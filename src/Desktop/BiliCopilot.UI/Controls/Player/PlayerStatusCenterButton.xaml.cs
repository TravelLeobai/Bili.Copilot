// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Core;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace BiliCopilot.UI.Controls.Player;

/// <summary>
/// 播放界面右下角圆形 DevWinUI StatusCenter 按钮：
/// 平时背景/透明度与其它控制按钮一致；打开后圆形着色系统强调色、图标依据亮度自动切换深浅；
/// 弹窗仅展示当前视频内的广告跳过、AI 识别与筛选、画质解锁、CDN/PCDN、RIFE/VSR/HDR 步骤，支持清除与导出 .log.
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
        if (!_isOpen)
        {
            return;
        }

        if (DispatcherQueue is { } dispatcher && !dispatcher.HasThreadAccess)
        {
            dispatcher.TryEnqueue(RefreshContent);
            return;
        }

        RefreshContent();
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
                Padding = new Thickness(10, 3, 10, 3),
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
        var accent = ResolveAccentColor();
        var accentBrush = new SolidColorBrush(accent);
        var accentFg = new SolidColorBrush(GetContrastForeground(accent));
        var idleBg = GetBrush("SubtleFillColorSecondaryBrush");
        var idleFg = GetBrush("TextFillColorPrimaryBrush");

        foreach (var (cat, btn) in _filterButtons)
        {
            var active = string.Equals(cat, _activeCategory, StringComparison.Ordinal);
            btn.Background = active ? accentBrush : idleBg;
            btn.Foreground = active ? accentFg : idleFg;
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
        var accent = ResolveAccentColor();
        var fg = GetContrastForeground(accent);
        TriggerButton.Background = new SolidColorBrush(accent);
        TriggerButton.Foreground = new SolidColorBrush(fg);
        StatusIcon.Foreground = new SolidColorBrush(fg);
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
            var badgeColor = GetCategoryColor(item.Category, item.IsWarning, item.IsError);
            var rowStack = new StackPanel { Spacing = 3 };

            var metaRow = new Grid { ColumnSpacing = 8 };
            metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var badge = new Border
            {
                Padding = new Thickness(6, 1, 6, 1),
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(badgeColor),
                Child = new TextBlock
                {
                    Text = item.Category,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(GetContrastForeground(badgeColor)),
                },
            };
            var timeText = new TextBlock
            {
                Text = item.TimeText,
                FontSize = 10,
                Opacity = 0.6,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(badge, 0);
            Grid.SetColumn(timeText, 1);
            metaRow.Children.Add(badge);
            metaRow.Children.Add(timeText);
            rowStack.Children.Add(metaRow);

            rowStack.Children.Add(new TextBlock
            {
                Text = item.Message,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
            });

            if (item.HasDetail)
            {
                rowStack.Children.Add(new TextBlock
                {
                    Text = item.Detail,
                    FontSize = 11,
                    Opacity = 0.68,
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            var border = new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(8),
                Background = cardBg,
                BorderBrush = stroke,
                BorderThickness = new Thickness(1),
                Child = rowStack,
            };
            LogListPanel.Children.Add(border);
        }
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        ViewModel?.ClearSessionLogs();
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

    private static Color GetCategoryColor(string category, bool isWarning, bool isError)
    {
        if (isError)
        {
            return Color.FromArgb(255, 196, 43, 28);
        }

        if (isWarning)
        {
            return Color.FromArgb(255, 198, 105, 0);
        }

        return category switch
        {
            PlayerViewModel.SessionCategoryAdSkip => Color.FromArgb(255, 0, 150, 136),
            PlayerViewModel.SessionCategoryAi => Color.FromArgb(255, 135, 100, 184),
            PlayerViewModel.SessionCategoryQuality => Color.FromArgb(255, 16, 124, 65),
            PlayerViewModel.SessionCategoryCdn => Color.FromArgb(255, 0, 120, 212),
            PlayerViewModel.SessionCategoryFilter => Color.FromArgb(255, 202, 80, 16),
            _ => Color.FromArgb(255, 96, 96, 96),
        };
    }

    private static Color ResolveAccentColor()
    {
        if (Application.Current?.Resources is not null)
        {
            if (Application.Current.Resources.TryGetValue("SystemAccentColor", out var c) && c is Color color)
            {
                return color;
            }

            if (Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var b) && b is SolidColorBrush brush)
            {
                return brush.Color;
            }
        }

        return Color.FromArgb(255, 0, 120, 212);
    }

    private static Color GetContrastForeground(Color bg)
    {
        // WCAG 相对亮度判定，决定浅色/深色图标前景.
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
