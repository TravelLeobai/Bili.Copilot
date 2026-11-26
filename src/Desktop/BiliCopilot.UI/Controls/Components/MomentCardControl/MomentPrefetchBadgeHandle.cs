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
/// 走 Reactor 重渲染会抖。这里让工厂建好一堆 XAML 元素后把引用留给调用方，
/// 之后用 <see cref="Apply"/> 直接改文字/可见性，不触发重渲染。
/// </para>
/// </summary>
public sealed class MomentPrefetchBadgeHandle
{
    private Border? _root;
    private TextBlock? _text;
    private ProgressRing? _ring;

    private string _pendingText = string.Empty;
    private bool _pendingBusy;
    private bool _pendingVisible;

    /// <summary>
    /// 建出角标元素（由 Reactor 的工厂调用一次）.
    /// </summary>
    /// <returns>角标根元素.</returns>
    public FrameworkElement Build()
    {
        _text = new TextBlock
        {
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (FindBrush("TextOnAccentFillColorPrimaryBrush") is { } textBrush)
        {
            _text.Foreground = textBrush;
        }

        _ring = new ProgressRing
        {
            Width = 10,
            Height = 10,
        };
        if (FindBrush("TextOnAccentFillColorPrimaryBrush") is { } ringBrush)
        {
            _ring.Foreground = ringBrush;
        }

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
        };
        row.Children.Add(_ring);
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
        if (FindBrush("AccentFillColorDefaultBrush") is { } accentBrush)
        {
            _root.Background = accentBrush;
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
    public void Apply(string text, bool busy, bool visible)
    {
        _pendingText = text ?? string.Empty;
        _pendingBusy = busy;
        _pendingVisible = visible;
        ApplyToElements();
    }

    private static Brush? FindBrush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) ? value as Brush : null;

    private void ApplyToElements()
    {
        if (_root is null || _text is null || _ring is null)
        {
            return;
        }

        _text.Text = _pendingText;
        _ring.IsActive = _pendingBusy;
        _ring.Visibility = _pendingBusy ? Visibility.Visible : Visibility.Collapsed;
        _root.Visibility = _pendingVisible && !string.IsNullOrEmpty(_pendingText)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }
}
