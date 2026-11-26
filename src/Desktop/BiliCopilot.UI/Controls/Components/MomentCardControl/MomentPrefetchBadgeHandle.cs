// Copyright (c) Bili Copilot. All rights reserved.

using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media;

namespace BiliCopilot.UI.Controls.Components;

/// <summary>
/// 卡片封面右上角那个「预取角标」的宿主。
/// <para>
/// 为什么要单独一个把手：封面是 Reactor 组件（<c>MomentVideoCard</c>）画的，
/// Reactor 只在条目变化时重建元素；而预取进度是每秒好几次的高频更新，
/// 走 Reactor 重渲染会抖。这里让工厂建好 XAML 元素后把引用留给调用方，
/// 之后用 <see cref="Apply"/> 直接改元素，不触发重渲染。
/// </para>
/// </summary>
public sealed class MomentPrefetchBadgeHandle
{
    private Border? _root;
    private TextBlock? _text;
    private ProgressRing? _ring;
    private AnimatedIcon? _checkIcon;
    private FontIcon? _crossIcon;

    private string _pendingText = string.Empty;
    private bool _pendingBusy;
    private bool _pendingVisible;
    private string _pendingIconKind = string.Empty;

    /// <summary>上一次真正刷到界面上的文字，用来判断要不要跑宽度动画.</summary>
    private string _appliedText = string.Empty;

    /// <summary>当前宽度动画，换新目标时先停掉旧的，避免叠加.</summary>
    private Storyboard? _widthStoryboard;

    /// <summary>
    /// 建出角标元素（由 Reactor 的工厂调用一次）.
    /// </summary>
    /// <returns>角标根元素.</returns>
    public FrameworkElement Build()
    {
        var accentForeground = FindBrush("TextOnAccentFillColorPrimaryBrush");
        var accentBackground = FindBrush("AccentFillColorDefaultBrush");

        _text = new TextBlock
        {
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (accentForeground is not null)
        {
            _text.Foreground = accentForeground;
        }

        _ring = new ProgressRing
        {
            Width = 10,
            Height = 10,
        };
        if (accentForeground is not null)
        {
            _ring.Foreground = accentForeground;
        }

        // 完成/失败的小图标：优先用 WinUI 自带的可动画勾（AnimatedAcceptVisualSource），
        // 失败用一个静态叉（没有现成的动画叉可用）。
        _checkIcon = new AnimatedIcon
        {
            Width = 12,
            Height = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _checkIcon.Source = new Microsoft.UI.Xaml.Controls.AnimatedVisuals.AnimatedAcceptVisualSource();
        if (accentForeground is not null)
        {
            _checkIcon.Foreground = accentForeground;
        }

        _crossIcon = new FontIcon
        {
            FontSize = 10,
            Glyph = "\uE711",
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (accentForeground is not null)
        {
            _crossIcon.Foreground = accentForeground;
        }

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
        };
        row.Children.Add(_ring);
        row.Children.Add(_checkIcon);
        row.Children.Add(_crossIcon);
        row.Children.Add(_text);

        _root = new Border
        {
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Child = row,
        };
        if (accentBackground is not null)
        {
            _root.Background = accentBackground;
        }

        ApplyToElements();
        return _root;
    }

    /// <summary>
    /// 更新角标状态.
    /// </summary>
    /// <param name="text">文字.</param>
    /// <param name="busy">是否进行中（显示转圈）.</param>
    /// <param name="visible">是否显示.</param>
    /// <param name="iconKind">结尾图标：<c>check</c> / <c>cross</c> / 空.</param>
    public void Apply(string text, bool busy, bool visible, string? iconKind)
    {
        _pendingText = text ?? string.Empty;
        _pendingBusy = busy;
        _pendingVisible = visible;
        _pendingIconKind = iconKind ?? string.Empty;
        ApplyToElements();
    }

    private static Brush? FindBrush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) ? value as Brush : null;

    private void ApplyToElements()
    {
        if (_root is null || _text is null || _ring is null || _checkIcon is null || _crossIcon is null)
        {
            return;
        }

        _text.Text = _pendingText;
        _ring.IsActive = _pendingBusy;
        _ring.Visibility = _pendingBusy ? Visibility.Visible : Visibility.Collapsed;

        var showCheck = string.Equals(_pendingIconKind, "check", StringComparison.Ordinal);
        var showCross = string.Equals(_pendingIconKind, "cross", StringComparison.Ordinal);

        _crossIcon.Visibility = showCross ? Visibility.Visible : Visibility.Collapsed;

        // 动画勾：每次从「空状态」切到 Normal 才会重播，所以先清再置.
        if (showCheck && _checkIcon.Visibility != Visibility.Visible)
        {
            AnimatedIcon.SetState(_checkIcon, string.Empty);
            _checkIcon.Visibility = Visibility.Visible;
            AnimatedIcon.SetState(_checkIcon, "Normal");
        }
        else if (!showCheck)
        {
            AnimatedIcon.SetState(_checkIcon, string.Empty);
            _checkIcon.Visibility = Visibility.Collapsed;
        }

        var shouldShow = _pendingVisible && !string.IsNullOrEmpty(_pendingText);
        var wasVisible = _root.Visibility == Visibility.Visible;
        _root.Visibility = shouldShow ? Visibility.Visible : Visibility.Collapsed;

        if (!shouldShow)
        {
            _appliedText = string.Empty;
            return;
        }

        var textChanged = !string.Equals(_appliedText, _pendingText, StringComparison.Ordinal);
        _appliedText = _pendingText;

        if (!wasVisible)
        {
            PlayAppearAnimation();
            return;
        }

        if (textChanged)
        {
            // 文字换了（预取 12% → 预取 46% → 已预取），胶囊宽度跟着内容走，
            // 但用补间把它推过去，别让右边突然一跳.
            AnimateWidthToFitContent();
        }
    }

    /// <summary>
    /// 宽度随内容变化：先量出「自动宽」目标值，再从当前宽补间过去，结束后恢复自适应.
    /// </summary>
    private void AnimateWidthToFitContent()
    {
        if (_root is null)
        {
            return;
        }

        var current = _root.ActualWidth;
        if (current <= 0)
        {
            // 还没量到实际宽度，让它自然布局就行，不硬塞动画.
            _root.Width = double.NaN;
            return;
        }

        // 量目标宽度：临时放开约束，按内容算一次.
        _widthStoryboard?.Stop();
        _root.Width = double.NaN;
        _root.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var target = _root.DesiredSize.Width;
        if (target <= 0 || Math.Abs(target - current) < 1.5)
        {
            return;
        }

        _root.Width = current;

        var animation = new DoubleAnimation
        {
            From = current,
            To = target,
            Duration = new Duration(TimeSpan.FromMilliseconds(160)),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        Storyboard.SetTarget(animation, _root);
        Storyboard.SetTargetProperty(animation, "Width");

        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        storyboard.Completed += (_, _) =>
        {
            // 动画跑完交还给「自动宽」，否则以后文字再变会被固定宽度卡住.
            _root.Width = double.NaN;
        };

        _widthStoryboard = storyboard;
        storyboard.Begin();
    }

    /// <summary>
    /// 出现动画：淡入 + 弹一下（0.72 → 1.06 → 1）。
    /// 用合成层动画而不是 Storyboard，省得每次显示都动一棵可视化树节点.
    /// </summary>
    private void PlayAppearAnimation()
    {
        if (_root is null)
        {
            return;
        }

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(_root);
            var compositor = visual.Compositor;

            // 缩放中心取元素中心；首帧 ActualWidth 可能还是 0，那就等布局好再补.
            if (_root.ActualWidth > 0 && _root.ActualHeight > 0)
            {
                visual.CenterPoint = new Vector3((float)(_root.ActualWidth / 2), (float)(_root.ActualHeight / 2), 0f);
            }
            else
            {
                _root.SizeChanged += OnFirstSizeChanged;
            }

            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1f));

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, 1f, easing);
            fade.Duration = TimeSpan.FromMilliseconds(180);

            // 缩放：先弹到 1.06 再回收，比单纯 0.86→1 更有「出现」的感觉.
            var scale = compositor.CreateVector3KeyFrameAnimation();
            scale.InsertKeyFrame(0f, new Vector3(0.72f, 0.72f, 1f));
            scale.InsertKeyFrame(0.7f, new Vector3(1.06f, 1.06f, 1f), easing);
            scale.InsertKeyFrame(1f, Vector3.One);
            scale.Duration = TimeSpan.FromMilliseconds(220);

            visual.StartAnimation("Opacity", fade);
            visual.StartAnimation("Scale", scale);
        }
        catch (Exception)
        {
            // 动画失败不影响角标可用性.
            _root.Opacity = 1;
        }
    }

    private void OnFirstSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_root is null || _root.ActualWidth <= 0 || _root.ActualHeight <= 0)
        {
            return;
        }

        _root.SizeChanged -= OnFirstSizeChanged;
        var visual = ElementCompositionPreview.GetElementVisual(_root);
        visual.CenterPoint = new Vector3((float)(_root.ActualWidth / 2), (float)(_root.ActualHeight / 2), 0f);
    }
}
