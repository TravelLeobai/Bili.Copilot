// Copyright (c) Bili Copilot. All rights reserved.

using DevWinUI;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Richasy.WinUIKernel.Share.Base;
using System.Windows.Input;

namespace BiliCopilot.UI.Controls.Player;

/// <summary>
/// 点赞按钮（普通点赞保持原生 ToggleButton；触发一键三连时播放 DevWinUI BubbleProgressButton 动效）.
/// </summary>
public sealed partial class LikeButton : LayoutUserControlBase
{
    private CancellationTokenSource? _bubbleCts;
    private bool _isPlayingTriple;

    /// <summary>
    /// <see cref="IsLiked"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty IsLikedProperty =
        DependencyProperty.Register(nameof(IsLiked), typeof(bool), typeof(LikeButton), new PropertyMetadata(default, OnIsLikedChanged));

    /// <summary>
    /// <see cref="Tip"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty TipProperty =
        DependencyProperty.Register(nameof(Tip), typeof(string), typeof(LikeButton), new PropertyMetadata(default));

    /// <summary>
    /// <see cref="Command"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty CommandProperty =
        DependencyProperty.Register(nameof(Command), typeof(ICommand), typeof(LikeButton), new PropertyMetadata(default));

    /// <summary>
    /// <see cref="TripleCommand"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty TripleCommandProperty =
        DependencyProperty.Register(nameof(TripleCommand), typeof(ICommand), typeof(LikeButton), new PropertyMetadata(default));

    /// <summary>
    /// Initializes a new instance of the <see cref="LikeButton"/> class.
    /// </summary>
    public LikeButton() => InitializeComponent();

    /// <summary>
    /// 是否已点赞.
    /// </summary>
    public bool IsLiked
    {
        get => (bool)GetValue(IsLikedProperty);
        set => SetValue(IsLikedProperty, value);
    }

    /// <summary>
    /// 提示文本.
    /// </summary>
    public string Tip
    {
        get => (string)GetValue(TipProperty);
        set => SetValue(TipProperty, value);
    }

    /// <summary>
    /// 命令.
    /// </summary>
    public ICommand Command
    {
        get => (ICommand)GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    /// <summary>
    /// 一键三连命令.
    /// </summary>
    public ICommand TripleCommand
    {
        get => (ICommand)GetValue(TripleCommandProperty);
        set => SetValue(TripleCommandProperty, value);
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        CancelBubbleEffect();
        base.OnControlUnloaded();
    }

    private static void OnIsLikedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LikeButton self && e.NewValue is false && !self._isPlayingTriple)
        {
            self.CancelBubbleEffect();
        }
    }

    private void OnLikeButtonClick(object sender, RoutedEventArgs e)
    {
        if (!IsLiked)
        {
            TripleTip.IsOpen = true;
        }
    }

    private async void OnTripleButtonClick(TeachingTip sender, object args)
    {
        TripleTip.IsOpen = false;
        await PlayTripleBubbleAsync();
    }

    private async Task PlayTripleBubbleAsync()
    {
        CancelBubbleEffect();
        var cts = new CancellationTokenSource();
        _bubbleCts = cts;
        _isPlayingTriple = true;

        try
        {
            Btn.Opacity = 0;
            TripleBubbleButton.Visibility = Visibility.Visible;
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
            }

            TripleBubbleButton.Value = 0;
            TripleBubbleButton.State = BubbleProgressState.InProgress;

            // 平滑推进圆环进度（0 -> 1，约 420ms），让进度动画完整走完一圈.
            const int steps = 14;
            for (var i = 1; i <= steps; i++)
            {
                var t = i / (double)steps;
                var eased = 1d - Math.Pow(1d - t, 3d);
                TripleBubbleButton.Value = eased;
                await Task.Delay(30, cts.Token);
            }

            TripleBubbleButton.Value = 1.0;

            // 直接切换完成态背景与图标前景，并直接驱动 BubbleView 气泡爆裂（避开默认 VisualState.Setter 绑定异常）.
            if (completedCircle is not null)
            {
                completedCircle.Opacity = 1;
            }

            if (rootBorder is not null)
            {
                rootBorder.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                rootBorder.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }

            if (contentControl is not null
                && Application.Current?.Resources.TryGetValue("TextOnAccentFillColorPrimaryBrush", out var onAccent) == true
                && onAccent is Brush onAccentBrush)
            {
                contentControl.Foreground = onAccentBrush;
            }

            if (bubbleView is not null)
            {
                bubbleView.IsBubbing = true;
            }

            // 略微留出气泡扩散与完成态展示时间.
            await Task.Delay(1200, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // 被卸载时直接收起.
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "一键三连气泡动画执行失败");
        }
        finally
        {
            if (ReferenceEquals(_bubbleCts, cts))
            {
                _bubbleCts = null;
                _isPlayingTriple = false;
                ResetBubbleVisuals();
            }

            cts.Dispose();
        }
    }

    private void CancelBubbleEffect()
    {
        var cts = _bubbleCts;
        _bubbleCts = null;
        _isPlayingTriple = false;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // Ignore cancellation race.
            }
        }

        ResetBubbleVisuals();
    }

    private void ResetBubbleVisuals()
    {
        if (TripleBubbleButton is not null)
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
                if (Application.Current?.Resources.TryGetValue("ControlFillColorDefaultBrush", out var bg) == true && bg is Brush bgBrush)
                {
                    rootBorder.Background = bgBrush;
                }

                if (Application.Current?.Resources.TryGetValue("CardStrokeColorDefaultBrush", out var bd) == true && bd is Brush bdBrush)
                {
                    rootBorder.BorderBrush = bdBrush;
                }
            }

            var contentControl = FindTemplateChild<ContentControl>(TripleBubbleButton, "ContentControl");
            if (contentControl is not null
                && Application.Current?.Resources.TryGetValue("TextFillColorPrimaryBrush", out var fg) == true
                && fg is Brush fgBrush)
            {
                contentControl.Foreground = fgBrush;
            }

            TripleBubbleButton.IsBubbing = false;
            TripleBubbleButton.State = BubbleProgressState.Idle;
            TripleBubbleButton.Value = 0;
            TripleBubbleButton.Visibility = Visibility.Collapsed;
        }

        if (Btn is not null)
        {
            Btn.Opacity = 1;
        }
    }

    private static T? FindTemplateChild<T>(DependencyObject root, string name)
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

            var nested = FindTemplateChild<T>(child, name);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
