// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using BiliCopilot.UI.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace BiliCopilot.UI.Controls.Dialogs;

/// <summary>
/// AI 用户画像浮窗：展示基于全部本地信号生成的用户画像总览、各维度判断与置信度、以及偏好修正记录.
/// </summary>
internal sealed partial class AiUserProfileDialog : ContentDialog
{
    private readonly Button _generateBtn;
    private readonly TextBlock _statusText;
    private readonly TextBlock _summaryText;
    private readonly StackPanel _traitsPanel;
    private readonly StackPanel _correctionsPanel;
    private readonly ScrollViewer _contentScroll;
    private readonly Button _traitsTabBtn;
    private readonly Button _correctionsTabBtn;
    private bool _showCorrections;
    private CancellationTokenSource? _generateCts;

    public AiUserProfileDialog(XamlRoot xamlRoot)
    {
        XamlRoot = xamlRoot;
        Title = "AI 用户画像与修正记录";
        CloseButtonText = "关闭";
        DefaultButton = ContentDialogButton.Close;

        var dialogWidth = Math.Clamp(xamlRoot.Size.Width - 120d, 740d, 1080d);
        var dialogHeight = Math.Clamp(xamlRoot.Size.Height - 260d, 380d, 580d);
        Resources["ContentDialogMaxWidth"] = Math.Max(dialogWidth + 80d, 1160d);
        Resources["ContentDialogMaxHeight"] = Math.Max(dialogHeight + 240d, 860d);

        var root = new Grid
        {
            Width = dialogWidth,
            Height = dialogHeight,
            RowSpacing = 12,
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // 顶部操作栏
        var toolbar = new Grid { ColumnSpacing = 10 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tabs = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _traitsTabBtn = new Button
        {
            Content = "画像判断与置信度",
            Padding = new Thickness(12, 4, 12, 4),
            CornerRadius = new CornerRadius(14),
        };
        _traitsTabBtn.Click += (_, _) =>
        {
            _showCorrections = false;
            UpdateTabState();
        };
        _correctionsTabBtn = new Button
        {
            Content = "修正记录",
            Padding = new Thickness(12, 4, 12, 4),
            CornerRadius = new CornerRadius(14),
        };
        _correctionsTabBtn.Click += (_, _) =>
        {
            _showCorrections = true;
            UpdateTabState();
        };
        tabs.Children.Add(_traitsTabBtn);
        tabs.Children.Add(_correctionsTabBtn);
        Grid.SetColumn(tabs, 0);
        toolbar.Children.Add(tabs);

        _statusText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            FontSize = 12,
            Opacity = 0.72,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 8, 0),
        };
        Grid.SetColumn(_statusText, 1);
        toolbar.Children.Add(_statusText);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _generateBtn = new Button
        {
            Content = "生成 / 更新画像",
            Background = GetBrush("AccentFillColorDefaultBrush"),
            Foreground = GetBrush("TextOnAccentFillColorPrimaryBrush"),
        };
        _generateBtn.Click += OnGenerateClick;
        var refreshBtn = new Button { Content = "刷新" };
        refreshBtn.Click += (_, _) => RenderSnapshot();
        var clearBtn = new Button { Content = "清空" };
        clearBtn.Click += (_, _) =>
        {
            AiUserProfileService.Clear();
            _statusText.Text = "已清空画像与修正记录";
            RenderSnapshot();
        };
        actions.Children.Add(_generateBtn);
        actions.Children.Add(refreshBtn);
        actions.Children.Add(clearBtn);
        Grid.SetColumn(actions, 2);
        toolbar.Children.Add(actions);

        Grid.SetRow(toolbar, 0);
        root.Children.Add(toolbar);

        // 总览卡片
        _summaryText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            LineHeight = 20,
        };
        var summaryCard = new Border
        {
            Padding = new Thickness(14, 12, 14, 12),
            CornerRadius = new CornerRadius(8),
            Background = GetBrush("SubtleFillColorSecondaryBrush"),
            BorderBrush = GetBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = _summaryText,
        };
        Grid.SetRow(summaryCard, 1);
        root.Children.Add(summaryCard);

        // 表头分隔说明
        var sectionHint = new TextBlock
        {
            Text = "信号来源：兴趣分析日志 · 手动感兴趣/不感兴趣反馈 · 实际观看完成度 · 常看 UP 主亲和度（平均时长 + 平均完播比 + 视频数 + 1~2天速点）",
            FontSize = 11,
            Opacity = 0.62,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetRow(sectionHint, 2);
        root.Children.Add(sectionHint);

        // 内容区
        _traitsPanel = new StackPanel { Spacing = 8 };
        _correctionsPanel = new StackPanel { Spacing = 0, Visibility = Visibility.Collapsed };
        var bodyHost = new Grid { Padding = new Thickness(0, 0, 8, 0) };
        bodyHost.Children.Add(_traitsPanel);
        bodyHost.Children.Add(_correctionsPanel);

        _contentScroll = new ScrollViewer
        {
            Content = bodyHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var bodyFrame = new Border
        {
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(8),
            Background = GetBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = GetBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = _contentScroll,
        };
        Grid.SetRow(bodyFrame, 3);
        root.Children.Add(bodyFrame);

        Content = root;
        Closed += (_, _) =>
        {
            _generateCts?.Cancel();
            _generateCts?.Dispose();
            _generateCts = null;
        };

        UpdateTabState();
        RenderSnapshot();
    }

    private async void OnGenerateClick(object sender, RoutedEventArgs e)
    {
        _generateCts?.Cancel();
        _generateCts?.Dispose();
        _generateCts = new CancellationTokenSource();
        var ct = _generateCts.Token;

        _generateBtn.IsEnabled = false;
        _generateBtn.Content = "分析中…";
        _statusText.Text = "正在汇总本地信号并生成画像…";
        try
        {
            var (_, message, _) = await AiUserProfileService.GenerateAsync(ct);
            _statusText.Text = message;
            RenderSnapshot();
        }
        finally
        {
            _generateBtn.Content = "生成 / 更新画像";
            _generateBtn.IsEnabled = true;
        }
    }

    private void UpdateTabState()
    {
        var accentBg = GetBrush("AccentFillColorDefaultBrush");
        var accentFg = GetBrush("TextOnAccentFillColorPrimaryBrush");
        var subtleBg = GetBrush("SubtleFillColorTransparentBrush");
        var defaultFg = GetBrush("TextFillColorPrimaryBrush");

        _traitsTabBtn.Background = _showCorrections ? subtleBg : accentBg;
        _traitsTabBtn.Foreground = _showCorrections ? defaultFg : accentFg;
        _correctionsTabBtn.Background = _showCorrections ? accentBg : subtleBg;
        _correctionsTabBtn.Foreground = _showCorrections ? accentFg : defaultFg;

        _traitsPanel.Visibility = _showCorrections ? Visibility.Collapsed : Visibility.Visible;
        _correctionsPanel.Visibility = _showCorrections ? Visibility.Visible : Visibility.Collapsed;
        _contentScroll.ChangeView(null, 0, null, true);
    }

    private void RenderSnapshot()
    {
        var snap = AiUserProfileService.GetSnapshot();
        if (snap.GeneratedAtUnix > 0)
        {
            var dt = DateTimeOffset.FromUnixTimeSeconds(snap.GeneratedAtUnix).ToLocalTime();
            if (string.IsNullOrWhiteSpace(_statusText.Text) || _statusText.Text.StartsWith("上次更新", StringComparison.Ordinal))
            {
                _statusText.Text = $"上次更新：{dt:yyyy-MM-dd HH:mm}（{snap.Model}）";
            }
        }
        else if (string.IsNullOrWhiteSpace(_statusText.Text))
        {
            _statusText.Text = "尚未生成画像";
        }

        _summaryText.Text = string.IsNullOrWhiteSpace(snap.Summary)
            ? "尚未生成 AI 用户画像。点击右上角「生成 / 更新画像」，AI 将根据你的兴趣日志、手动/完播反馈与常看 UP 主综合亲和度给出各维度判断及置信度。"
            : snap.Summary;

        // 渲染画像判断
        _traitsPanel.Children.Clear();
        if (snap.Traits.Count == 0)
        {
            _traitsPanel.Children.Add(new TextBlock
            {
                Text = "暂无画像判断条目。点击「生成 / 更新画像」即可分析。",
                Opacity = 0.62,
                FontSize = 13,
                Margin = new Thickness(8, 24, 8, 24),
                HorizontalAlignment = HorizontalAlignment.Center,
            });
        }
        else
        {
            var cardBorderBrush = GetBrush("DividerStrokeColorDefaultBrush");
            var cardBg = GetBrush("SubtleFillColorTertiaryBrush");
            foreach (var trait in snap.Traits)
            {
                var confPct = Math.Round(trait.Confidence * 100d);
                var confColor = GetConfidenceColor(trait.Confidence);

                var grid = new Grid { ColumnSpacing = 12, RowSpacing = 6 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(116) });
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var dimBadge = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8, 3, 8, 3),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Background = GetBrush("AccentFillColorTertiaryBrush"),
                    Child = new TextBlock
                    {
                        Text = trait.Dimension,
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = GetBrush("TextOnAccentFillColorPrimaryBrush"),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    },
                };
                Grid.SetRowSpan(dimBadge, 2);
                grid.Children.Add(dimBadge);

                var judgmentText = new TextBlock
                {
                    Text = trait.Judgment,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                };
                Grid.SetColumn(judgmentText, 1);
                Grid.SetRow(judgmentText, 0);
                grid.Children.Add(judgmentText);

                var evidenceText = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(trait.Evidence) ? "依据：综合当前本地兴趣信号" : $"依据：{trait.Evidence}",
                    FontSize = 12,
                    Opacity = 0.72,
                    TextWrapping = TextWrapping.Wrap,
                };
                Grid.SetColumn(evidenceText, 1);
                Grid.SetRow(evidenceText, 1);
                grid.Children.Add(evidenceText);

                var confStack = new StackPanel
                {
                    Spacing = 4,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                confStack.Children.Add(new TextBlock
                {
                    Text = $"置信度 {confPct:0}%",
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(confColor),
                    HorizontalAlignment = HorizontalAlignment.Right,
                });
                confStack.Children.Add(new ProgressBar
                {
                    Minimum = 0,
                    Maximum = 100,
                    Value = confPct,
                    Foreground = new SolidColorBrush(confColor),
                    Height = 6,
                });
                Grid.SetColumn(confStack, 2);
                Grid.SetRowSpan(confStack, 2);
                grid.Children.Add(confStack);

                _traitsPanel.Children.Add(new Border
                {
                    Padding = new Thickness(12, 10, 12, 10),
                    CornerRadius = new CornerRadius(6),
                    Background = cardBg,
                    BorderBrush = cardBorderBrush,
                    BorderThickness = new Thickness(1),
                    Child = grid,
                });
            }
        }

        // 渲染修正记录
        _correctionsPanel.Children.Clear();
        if (snap.Corrections.Count == 0)
        {
            _correctionsPanel.Children.Add(new TextBlock
            {
                Text = "暂无修正记录\n每次手动标记感兴趣/不感兴趣、观看完播率反馈、洗白/删除单条记录或重新生成画像时，都会在这里留痕。",
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.62,
                FontSize = 13,
                LineHeight = 22,
                Margin = new Thickness(12, 24, 12, 24),
                HorizontalAlignment = HorizontalAlignment.Center,
            });
        }
        else
        {
            var divider = GetBrush("DividerStrokeColorDefaultBrush");
            for (var i = 0; i < snap.Corrections.Count; i++)
            {
                var c = snap.Corrections[i];
                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(116) });

                var srcBadge = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 2, 6, 2),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = new SolidColorBrush(GetSourceColor(c.Source)),
                    Child = new TextBlock
                    {
                        Text = c.Source,
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
                    },
                };
                Grid.SetColumn(srcBadge, 0);
                row.Children.Add(srcBadge);

                var msg = new TextBlock
                {
                    Text = c.Summary,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(msg, 1);
                row.Children.Add(msg);

                var conf = new TextBlock
                {
                    Text = c.Confidence > 0d ? $"{c.Confidence * 100d:0}%" : "—",
                    FontSize = 12,
                    Opacity = 0.78,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(conf, 2);
                row.Children.Add(conf);

                var dtText = c.TimestampUnix > 0
                    ? DateTimeOffset.FromUnixTimeSeconds(c.TimestampUnix).ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
                    : "—";
                var timeTb = new TextBlock
                {
                    Text = dtText,
                    FontSize = 12,
                    Opacity = 0.65,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(timeTb, 3);
                row.Children.Add(timeTb);

                _correctionsPanel.Children.Add(new Border
                {
                    Padding = new Thickness(6, 10, 6, 10),
                    BorderBrush = divider,
                    BorderThickness = new Thickness(0, 0, 0, i == snap.Corrections.Count - 1 ? 0 : 1),
                    Child = row,
                });
            }
        }
    }

    private static Color GetConfidenceColor(double confidence)
    {
        if (confidence >= 0.75d)
        {
            return Color.FromArgb(255, 16, 124, 65);
        }

        if (confidence >= 0.45d)
        {
            return Color.FromArgb(255, 198, 105, 0);
        }

        return Color.FromArgb(255, 138, 138, 138);
    }

    private static Color GetSourceColor(string source) => source switch
    {
        "手动反馈" => Color.FromArgb(255, 0, 120, 212),
        "完播率反馈" => Color.FromArgb(255, 0, 150, 136),
        "洗白删除" => Color.FromArgb(255, 16, 124, 65),
        "画像更新" => Color.FromArgb(255, 135, 100, 184),
        "清空反馈" => Color.FromArgb(255, 196, 43, 28),
        _ => Color.FromArgb(255, 96, 96, 96),
    };

    private static Brush? GetBrush(string key)
        => Application.Current?.Resources is not null && Application.Current.Resources.TryGetValue(key, out var val) && val is Brush brush
            ? brush
            : null;
}
