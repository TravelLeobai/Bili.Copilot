// Copyright (c) Bili Copilot. All rights reserved.

using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Input;

namespace BiliCopilot.UI.Extensions;

/// <summary>
/// 为承载 <see cref="AnimatedIcon"/> 的交互控件统一驱动 <c>Normal</c> / <c>PointerOver</c> / <c>Pressed</c> 状态切换.
/// </summary>
public static class AnimatedIconHelper
{
    private static readonly ConditionalWeakTable<UIElement, PointerStateTracker> Trackers = new();

    /// <summary>
    /// <c>TargetIcon</c> 附加属性：将宿主指针状态同步到指定的 <see cref="AnimatedIcon"/>.
    /// </summary>
    public static readonly DependencyProperty TargetIconProperty =
        DependencyProperty.RegisterAttached(
            "TargetIcon",
            typeof(AnimatedIcon),
            typeof(AnimatedIconHelper),
            new PropertyMetadata(null, OnTargetIconChanged));

    /// <summary>
    /// 获取附加的目标 <see cref="AnimatedIcon"/>.
    /// </summary>
    public static AnimatedIcon? GetTargetIcon(DependencyObject obj)
        => (AnimatedIcon?)obj.GetValue(TargetIconProperty);

    /// <summary>
    /// 设置附加的目标 <see cref="AnimatedIcon"/>.
    /// </summary>
    public static void SetTargetIcon(DependencyObject obj, AnimatedIcon? value)
        => obj.SetValue(TargetIconProperty, value);

    /// <summary>
    /// 在代码里把 <see cref="UIElement"/> 的指针状态绑定到目标 <see cref="AnimatedIcon"/>.
    /// </summary>
    public static void Attach(UIElement host, AnimatedIcon? icon)
    {
        if (Trackers.TryGetValue(host, out var existing))
        {
            existing.Detach();
            Trackers.Remove(host);
        }

        if (icon is null)
        {
            return;
        }

        var tracker = new PointerStateTracker(host, icon);
        Trackers.Add(host, tracker);
        tracker.Attach();
    }

    private static void OnTargetIconChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is UIElement host)
        {
            Attach(host, e.NewValue as AnimatedIcon);
        }
    }

    private sealed class PointerStateTracker
    {
        private readonly UIElement _host;
        private readonly AnimatedIcon _icon;
        private bool _isPointerOver;
        private bool _isPressed;

        public PointerStateTracker(UIElement host, AnimatedIcon icon)
        {
            _host = host;
            _icon = icon;
        }

        public void Attach()
        {
            AnimatedIcon.SetState(_icon, "Normal");
            _host.PointerEntered += OnPointerEntered;
            _host.PointerExited += OnPointerExited;
            _host.PointerPressed += OnPointerPressed;
            _host.PointerReleased += OnPointerReleased;
            _host.PointerCaptureLost += OnPointerCaptureLost;
            if (_host is FrameworkElement element)
            {
                element.Unloaded += OnUnloaded;
            }
        }

        public void Detach()
        {
            _host.PointerEntered -= OnPointerEntered;
            _host.PointerExited -= OnPointerExited;
            _host.PointerPressed -= OnPointerPressed;
            _host.PointerReleased -= OnPointerReleased;
            _host.PointerCaptureLost -= OnPointerCaptureLost;
            if (_host is FrameworkElement element)
            {
                element.Unloaded -= OnUnloaded;
            }
        }

        private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _isPointerOver = true;
            UpdateState();
        }

        private void OnPointerExited(object sender, PointerRoutedEventArgs e)
        {
            _isPointerOver = false;
            _isPressed = false;
            UpdateState();
        }

        private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            _isPressed = true;
            UpdateState();
        }

        private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            _isPressed = false;
            UpdateState();
        }

        private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            _isPointerOver = false;
            _isPressed = false;
            UpdateState();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _isPointerOver = false;
            _isPressed = false;
            UpdateState();
        }

        private void UpdateState()
        {
            var state = _isPressed
                ? "Pressed"
                : (_isPointerOver ? "PointerOver" : "Normal");
            AnimatedIcon.SetState(_icon, state);
        }
    }
}
