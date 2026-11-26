// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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

        _root.Visibility = _pendingVisible && !string.IsNullOrEmpty(_pendingText)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }
}
