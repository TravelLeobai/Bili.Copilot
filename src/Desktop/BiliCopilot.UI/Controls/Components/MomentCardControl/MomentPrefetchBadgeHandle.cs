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
    /// <summary>Accept 源的「未勾选」状态名。原来的 <c>"Normal"</c> 在这个源里根本不存在.</summary>
    private const string IconStateOff = "NormalOff";

    /// <summary>Accept 源的「已勾选」状态名.</summary>
    private const string IconStateOn = "NormalOn";

    /// <summary>
    /// 勾选动画的视觉源。全进程一份：<c>AnimatedIcon.Source</c> 是引用比较的，
    /// 每张卡都 new 一个会在过渡中途重建合成视觉（看起来像动画被掐断），也白占内存.
    /// </summary>
    private static readonly Microsoft.UI.Xaml.Controls.AnimatedVisuals.AnimatedAcceptVisualSource CheckVisualSource = new();

    /// <summary>
    /// 勾选动画的降级图标（老系统不放 Lottie 时用它）。
    /// 也做成 static：<c>IconSource</c> 是依赖对象但可以跨多个 <c>AnimatedIcon</c> 共享
    /// （XAML 里本来就常用资源字典共享 IconSource），没必要每张卡各建一个.
    /// </summary>
    private static readonly SymbolIconSource CheckFallbackIconSource = new() { Symbol = Symbol.Accept };

    private Grid? _root;
    private TextBlock? _text;
    private Richasy.WinUIKernel.Share.Base.LoadingWidget? _loading;
    private Viewbox? _loadingHost;
    private Border? _result;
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

        _loading = new Richasy.WinUIKernel.Share.Base.LoadingWidget { Margin = new Thickness(0) };
        _loadingHost = new Viewbox { Height = 24, Child = _loading };

        // 完成/失败的小图标：优先用 WinUI 自带的可动画勾（AnimatedAcceptVisualSource），
        // 失败用一个静态叉（没有现成的动画叉可用）。
        _checkIcon = new AnimatedIcon
        {
            Width = 12,
            Height = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _checkIcon.Source = CheckVisualSource;
        _checkIcon.FallbackIconSource = CheckFallbackIconSource;

        // 起始帧停在不勾的那一帧：第一次 NormalOff→NormalOn 才有起点，
        // 关掉系统动画时也只静态显示「未勾选」，不会先闪一下勾.
        AnimatedIcon.SetState(_checkIcon, IconStateOff);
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
        row.Children.Add(_checkIcon);
        row.Children.Add(_crossIcon);
        row.Children.Add(_text);

        _result = new Border
        {
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(8, 3, 8, 3),
            Background = accentBackground,
            Child = row,
        };

        _root = new Grid
        {
            Margin = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };
        _root.Children.Add(_loadingHost);
        _root.Children.Add(_result);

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
        if (_root is null || _text is null || _loading is null || _loadingHost is null || _result is null || _checkIcon is null || _crossIcon is null)
        {
            return;
        }

        _text.Text = _pendingText;
        _loading.Text = _pendingText;
        _loadingHost.Visibility = _pendingBusy ? Visibility.Visible : Visibility.Collapsed;
        _result.Visibility = _pendingBusy ? Visibility.Collapsed : Visibility.Visible;

        var showCheck = string.Equals(_pendingIconKind, "check", StringComparison.Ordinal);
        var showCross = string.Equals(_pendingIconKind, "cross", StringComparison.Ordinal);

        _crossIcon.Visibility = showCross ? Visibility.Visible : Visibility.Collapsed;

        // 动画勾：从「未勾选」帧切到「已勾选」帧，AnimatedIcon 才会播 NormalOffToNormalOn 那一段.
        // 注意 Accept 源没有 "Normal" 这个 marker —— 写不存在的状态名时它什么都不做，
        // 表现就是「勾是直接出现的、根本没动」（这就是修之前的样子）.
        // 关掉系统动画时它会停在过渡的终点帧，也就是正确的「已勾选」静态图.
        if (showCheck && _checkIcon.Visibility != Visibility.Visible)
        {
            AnimatedIcon.SetState(_checkIcon, IconStateOff);
            _checkIcon.Visibility = Visibility.Visible;
            AnimatedIcon.SetState(_checkIcon, IconStateOn);
        }
        else if (!showCheck)
        {
            AnimatedIcon.SetState(_checkIcon, IconStateOff);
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
