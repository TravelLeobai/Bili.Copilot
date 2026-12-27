// Copyright (c) Bili Copilot. All rights reserved.

using DevWinUI;
using FluentIcons.Common;
using Symbol = FluentIcons.Common.Symbol;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace BiliCopilot.UI.Controls.Player;

/// <summary>
/// 三连圆形蓄力进度环 + Bubble 气泡爆裂覆盖层（复用于点赞、投币、收藏三个按钮）.
/// </summary>
public sealed partial class TripleBubbleOverlay : UserControl
{
    public static readonly DependencyProperty IconSymbolProperty =
        DependencyProperty.Register(
            nameof(IconSymbol),
            typeof(Symbol),
            typeof(TripleBubbleOverlay),
            new PropertyMetadata(Symbol.ThumbLike, OnIconSymbolChanged));

    public TripleBubbleOverlay()
    {
        InitializeComponent();
        Loaded += (_, _) => OverlayIcon.Symbol = IconSymbol;
    }

    public Symbol IconSymbol
    {
        get => (Symbol)GetValue(IconSymbolProperty);
        set => SetValue(IconSymbolProperty, value);
    }

    private static void OnIconSymbolChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TripleBubbleOverlay self && e.NewValue is Symbol symbol)
        {
            self.OverlayIcon.Symbol = symbol;
        }
    }

    /// <summary>
    /// 进入蓄力态：显示圆环并归零进度，准备随长按同步增长.
    /// </summary>
    internal void BeginCharge(UIElement? hostButton)
    {
        if (hostButton is not null)
        {
            hostButton.Opacity = 0;
        }

        Visibility = Visibility.Visible;
        TripleBubbleButton.ApplyTemplate();

        var bubbleView = FindTemplateChild<BubbleView>(TripleBubbleButton, "BubbleView");
        var completedCircle = FindTemplateChild<Ellipse>(TripleBubbleButton, "CompletedCircle");
        var rootBorder = FindTemplateChild<Border>(TripleBubbleButton, "RootBorder");
        var contentControl = FindTemplateChild<ContentControl>(TripleBubbleButton, "ContentControl");

        if (bubbleView is not null)
        {
            bubbleView.IsBubbing = false;
        }

        if (completedCircle is not null)
        {
            completedCircle.Opacity = 0;
        }

        if (rootBorder is not null)
        {
            rootBorder.Opacity = 1;
            if (GetBrush("ControlFillColorDefaultBrush") is Brush bg)
            {
                rootBorder.Background = bg;
            }

            if (GetBrush("CardStrokeColorDefaultBrush") is Brush stroke)
            {
                rootBorder.BorderBrush = stroke;
            }
        }

        contentControl?.ClearValue(Control.ForegroundProperty);
        TripleBubbleButton.Value = 0;
        TripleBubbleButton.State = BubbleProgressState.InProgress;
    }

    /// <summary>
    /// 更新圆形进度条蓄力值（0..1）.
    /// </summary>
    internal void SetChargeProgress(double progress)
        => TripleBubbleButton.Value = Math.Clamp(progress, 0d, 1d);

    /// <summary>
    /// 蓄力已满（尚未松手）：把进度环定在满圈并轻微着色提示松开触发三连.
    /// </summary>
    internal void MarkChargeReady()
    {
        TripleBubbleButton.Value = 1d;
        var completedCircle = FindTemplateChild<Ellipse>(TripleBubbleButton, "CompletedCircle");
        if (completedCircle is not null)
        {
            completedCircle.Opacity = 0.35;
        }
    }

    /// <summary>
    /// 触发 Bubble 气泡爆裂与完成态高亮，持续一段时间后自动复位.
    /// </summary>
    internal async Task PlayBubbleBurstAsync(UIElement? hostButton, CancellationToken ct)
    {
        try
        {
            if (hostButton is not null)
            {
                hostButton.Opacity = 0;
            }

            Visibility = Visibility.Visible;
            TripleBubbleButton.ApplyTemplate();

            var bubbleView = FindTemplateChild<BubbleView>(TripleBubbleButton, "BubbleView");
            var completedCircle = FindTemplateChild<Ellipse>(TripleBubbleButton, "CompletedCircle");
            var rootBorder = FindTemplateChild<Border>(TripleBubbleButton, "RootBorder");
            var contentControl = FindTemplateChild<ContentControl>(TripleBubbleButton, "ContentControl");

            TripleBubbleButton.Value = 1d;
            if (completedCircle is not null)
            {
                completedCircle.Opacity = 1d;
            }

            if (rootBorder is not null)
            {
                rootBorder.Background = new SolidColorBrush(Colors.Transparent);
                rootBorder.BorderBrush = new SolidColorBrush(Colors.Transparent);
            }

            if (contentControl is not null && GetBrush("TextOnAccentFillColorPrimaryBrush") is Brush onAccent)
            {
                contentControl.Foreground = onAccent;
            }

            if (bubbleView is not null)
            {
                bubbleView.IsBubbing = false;
                bubbleView.IsBubbing = true;
            }

            await Task.Delay(1200, ct);
        }
        catch (OperationCanceledException)
        {
            // 取消时直接复位.
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "三连气泡爆裂动画执行失败");
        }
        finally
        {
            ResetVisuals(hostButton);
        }
    }

    /// <summary>
    /// 取消蓄力或复位视觉态，恢复原生按钮显示.
    /// </summary>
    internal void ResetVisuals(UIElement? hostButton)
    {
        var bubbleView = FindTemplateChild<BubbleView>(TripleBubbleButton, "BubbleView");
        if (bubbleView is not null)
        {
            bubbleView.IsBubbing = false;
        }

        var completedCircle = FindTemplateChild<Ellipse>(TripleBubbleButton, "CompletedCircle");
        if (completedCircle is not null)
        {
            completedCircle.Opacity = 0;
        }

        var rootBorder = FindTemplateChild<Border>(TripleBubbleButton, "RootBorder");
        if (rootBorder is not null)
        {
            if (GetBrush("ControlFillColorDefaultBrush") is Brush bg)
            {
                rootBorder.Background = bg;
            }

            if (GetBrush("CardStrokeColorDefaultBrush") is Brush stroke)
            {
                rootBorder.BorderBrush = stroke;
            }
        }

        var contentControl = FindTemplateChild<ContentControl>(TripleBubbleButton, "ContentControl");
        contentControl?.ClearValue(Control.ForegroundProperty);

        TripleBubbleButton.Value = 0;
        TripleBubbleButton.State = BubbleProgressState.Idle;
        Visibility = Visibility.Collapsed;

        if (hostButton is not null)
        {
            hostButton.Opacity = 1;
        }
    }

    private static Brush? GetBrush(string key)
        => Application.Current?.Resources.TryGetValue(key, out var val) == true && val is Brush brush
            ? brush
            : null;

    private static T? FindTemplateChild<T>(DependencyObject root, string name)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T target && target is FrameworkElement fe && string.Equals(fe.Name, name, StringComparison.Ordinal))
            {
                return target;
            }

            var nested = FindTemplateChild<T>(child, name);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
