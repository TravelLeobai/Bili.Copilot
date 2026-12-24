// Copyright (c) Bili Copilot. All rights reserved.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace BiliCopilot.UI.Controls.Components;

/// <summary>
/// 点赞按钮的 FontWeight 连续动画：按下时按 OpenType 数值插值到更粗的字重，
/// 松开/取消后平滑回到原字重。只操作原生 ToggleButton 和 TextBlock，不重写控件模板.
/// </summary>
internal static class LikeButtonWeightAnimator
{
    private const int PressedWeightBoost = 300;
    private const double PressDurationMs = 180;
    private const double ReleaseDurationMs = 260;

    private static readonly ConditionalWeakTable<FrameworkElement, State> States = new();

    /// <summary>
    /// 给点赞按钮和它显示数量的 TextBlock 挂上按压字重动画.
    /// </summary>
    public static void Attach(FrameworkElement button, TextBlock target)
    {
        if (button is null || target is null || States.TryGetValue(button, out _))
        {
            return;
        }

        var state = new State(button, target);
        States.Add(button, state);
        button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(state.OnPointerPressed), true);
        button.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(state.OnPointerReleased), true);
        button.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(state.OnPointerReleased), true);
        button.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(state.OnPointerReleased), true);
        button.Unloaded += state.OnUnloaded;
    }

    private sealed class State
    {
        private readonly TextBlock _target;
        private readonly DispatcherQueueTimer? _timer;
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private readonly int _baseWeight;
        private double _fromWeight;
        private double _toWeight;
        private double _durationMs;
        private bool _pressed;

        public State(FrameworkElement button, TextBlock target)
        {
            _target = target;
            _baseWeight = target.FontWeight.Weight > 0 ? target.FontWeight.Weight : 400;
            var queue = button.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
            if (queue is not null)
            {
                _timer = queue.CreateTimer();
                _timer.Interval = TimeSpan.FromMilliseconds(16);
                _timer.Tick += OnTimerTick;
            }
        }

        public void OnPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            _pressed = true;
            StartAnimation(Math.Min(900, _baseWeight + PressedWeightBoost), PressDurationMs);
        }

        public void OnPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_pressed)
            {
                return;
            }

            _pressed = false;
            StartAnimation(_baseWeight, ReleaseDurationMs);
        }

        public void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _pressed = false;
            _timer?.Stop();
            _watch.Stop();
            ApplyWeight(_baseWeight);
        }

        private void StartAnimation(double toWeight, double durationMs)
        {
            var current = _target.FontWeight.Weight;
            _fromWeight = current > 0 ? current : _baseWeight;
            _toWeight = toWeight;
            _durationMs = durationMs;
            _watch.Restart();
            ApplyWeight(_fromWeight);
            if (_timer is not null && !_timer.IsRunning)
            {
                _timer.Start();
            }
        }

        private void OnTimerTick(DispatcherQueueTimer sender, object args)
        {
            var progress = _durationMs <= 0 ? 1d : Math.Clamp(_watch.Elapsed.TotalMilliseconds / _durationMs, 0d, 1d);
            // smoothstep：两端速度为 0，短按不会突然跳一下.
            var eased = progress * progress * (3d - 2d * progress);
            ApplyWeight(_fromWeight + ((_toWeight - _fromWeight) * eased));
            if (progress >= 1d)
            {
                _timer?.Stop();
                _watch.Stop();
            }
        }

        private void ApplyWeight(double weight)
        {
            var rounded = (ushort)Math.Clamp(Math.Round(weight), 1d, 1000d);
            _target.FontWeight = new Windows.UI.Text.FontWeight { Weight = rounded };
        }
    }
}
