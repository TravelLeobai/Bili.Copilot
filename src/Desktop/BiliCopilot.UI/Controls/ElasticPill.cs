// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace BiliCopilot.UI.Controls;

/// <summary>
/// 菜单项左侧的选中指示条：出现/切换时做一次带回弹的弹性伸缩，类似系统菜单的 selected pill.
/// </summary>
public sealed class ElasticPill : Grid
{
    /// <summary>是否处于选中态.</summary>
    public static readonly DependencyProperty IsActiveProperty =
        DependencyProperty.Register(
            nameof(IsActive),
            typeof(bool),
            typeof(ElasticPill),
            new PropertyMetadata(false, OnIsActiveChanged));

    private readonly Border _pill;
    private readonly ScaleTransform _scaleTransform;
    private Storyboard? _storyboard;

    /// <summary>
    /// Initializes a new instance of the <see cref="ElasticPill"/> class.
    /// </summary>
    public ElasticPill()
    {
        Width = 4;
        Height = 18;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;

        _scaleTransform = new ScaleTransform
        {
            CenterX = 2,
            CenterY = 9,
            ScaleY = 0.15,
        };
        _pill = new Border
        {
            Width = 4,
            Height = 18,
            CornerRadius = new CornerRadius(2),
            Background = ResolveAccentBrush(),
            Opacity = 0,
            RenderTransform = _scaleTransform,
            RenderTransformOrigin = new Point(0.5, 0.5),
        };
        Children.Add(_pill);
        Loaded += (_, _) =>
        {
            ActualThemeChanged -= OnActualThemeChanged;
            ActualThemeChanged += OnActualThemeChanged;
            _pill.Background = ResolveAccentBrush();
            if (IsActive)
            {
                ApplyState(animate: true);
            }
        };
        Unloaded += (_, _) => ActualThemeChanged -= OnActualThemeChanged;
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
        => _pill.Background = ResolveAccentBrush();

    /// <summary>是否显示选中指示条.</summary>
    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    private static void OnIsActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((ElasticPill)d).ApplyState(animate: ((ElasticPill)d).IsLoaded);

    private static Brush ResolveAccentBrush()
    {
        if (Application.Current?.Resources is { } resources
            && resources.TryGetValue("AccentFillColorDefaultBrush", out var value)
            && value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Microsoft.UI.Colors.DodgerBlue);
    }

    private void ApplyState(bool animate)
    {
        _storyboard?.Stop();
        _storyboard = null;

        if (!animate)
        {
            _pill.Opacity = IsActive ? 1 : 0;
            _scaleTransform.ScaleY = IsActive ? 1 : 0.15;
            return;
        }

        var storyboard = new Storyboard();
        var opacity = new DoubleAnimation
        {
            To = IsActive ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(IsActive ? 160 : 90),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(opacity, _pill);
        Storyboard.SetTargetProperty(opacity, "Opacity");
        storyboard.Children.Add(opacity);

        var scaleY = new DoubleAnimation
        {
            From = IsActive ? 0.15 : _scaleTransform.ScaleY,
            To = IsActive ? 1 : 0.15,
            Duration = TimeSpan.FromMilliseconds(IsActive ? 420 : 110),
            EasingFunction = IsActive
                ? new ElasticEase { Oscillations = 2, Springiness = 5, EasingMode = EasingMode.EaseOut }
                : new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        Storyboard.SetTarget(scaleY, _scaleTransform);
        Storyboard.SetTargetProperty(scaleY, "ScaleY");
        storyboard.Children.Add(scaleY);

        _storyboard = storyboard;
        storyboard.Begin();
    }
}
