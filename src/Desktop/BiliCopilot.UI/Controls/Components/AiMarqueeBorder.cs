// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace BiliCopilot.UI.Controls.Components;

/// <summary>
/// 参考 Apple Intelligence 跑马灯的流光渐变边框：蓝紫粉橙循环，沿矩形边缘缓慢流动，并带一层柔和的内发光.
/// 直接继承 Grid，避免 UserControl 的 ContentControl 默认对齐把内容压成 0 尺寸而不显示.
/// </summary>
public sealed partial class AiMarqueeBorder : Grid
{
    /// <summary>
    /// 标识 <see cref="IsActive"/> 依赖属性.
    /// </summary>
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive),
        typeof(bool),
        typeof(AiMarqueeBorder),
        new PropertyMetadata(false, OnIsActiveChanged));

    /// <summary>
    /// 标识 <see cref="StrokeThickness"/> 依赖属性.
    /// </summary>
    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness),
        typeof(Thickness),
        typeof(AiMarqueeBorder),
        new PropertyMetadata(new Thickness(2d), OnStrokeThicknessChanged));

    /// <summary>
    /// 标识 <see cref="Radius"/> 依赖属性.
    /// </summary>
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.Register(
        nameof(Radius),
        typeof(CornerRadius),
        typeof(AiMarqueeBorder),
        new PropertyMetadata(new CornerRadius(4d), OnRadiusChanged));

    private static readonly Windows.UI.ViewManagement.UISettings SystemUiSettings = new();

    private static bool _systemAnimationsEnabled = SystemUiSettings.AnimationsEnabled;

    static AiMarqueeBorder()
        => SystemUiSettings.AnimationsEnabledChanged += (_, _) => _systemAnimationsEnabled = SystemUiSettings.AnimationsEnabled;

    private static readonly Color[] Palette =
    [
        Color.FromArgb(255, 94, 156, 255),   // Apple blue
        Color.FromArgb(255, 142, 124, 255),  // violet
        Color.FromArgb(255, 247, 122, 193),  // pink
        Color.FromArgb(255, 255, 159, 110),  // peach
        Color.FromArgb(255, 255, 214, 120),  // warm yellow
        Color.FromArgb(255, 124, 215, 255),  // cyan
    ];

    private static readonly (double Thickness, double Opacity)[] InnerGlowProfile =
    [
        (2d, 0.24d),
        (4d, 0.17d),
        (6d, 0.12d),
        (9d, 0.075d),
        (12d, 0.045d),
        (16d, 0.022d),
        (20d, 0.010d),
    ];

    private readonly LinearGradientBrush _strokeBrush;
    private readonly LinearGradientBrush _glowBrush;
    private readonly List<GradientStop> _strokeStops;
    private readonly List<GradientStop> _glowStops;
    private readonly Border _strokeBorder;
    private readonly Border[] _glowLayers;
    private DispatcherQueueTimer? _timer;
    private double _phase;

    /// <summary>
    /// Initializes a new instance of the <see cref="AiMarqueeBorder"/> class.
    /// </summary>
    public AiMarqueeBorder()
    {
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        _strokeStops = CreateStops();
        _glowStops = CreateStops();
        _strokeBrush = CreateBrush(_strokeStops);
        _glowBrush = CreateBrush(_glowStops);

        // 继续保留 Grid 自带的 BorderBrush 描边；下面的子 Border 是对 XamlHostElement /
        // 模板复用路径的兜底，两条路径都绘制同一条渐变描边，不会漏掉边框.
        BorderBrush = _strokeBrush;
        BorderThickness = StrokeThickness;
        CornerRadius = Radius;

        // 用多层同心半透明渐变描边模拟高斯内发光，避免创建额外 Win2D/Composition 离屏表面，
        // 同时消除单层 6px 实心边框产生的生硬彩虹硬条.
        _glowLayers = new Border[InnerGlowProfile.Length];
        for (var i = InnerGlowProfile.Length - 1; i >= 0; i--)
        {
            var (thickness, opacity) = InnerGlowProfile[i];
            var layer = new Border
            {
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderBrush = _glowBrush,
                BorderThickness = new Thickness(thickness),
                Opacity = opacity,
                CornerRadius = Radius,
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            _glowLayers[i] = layer;
            Children.Add(layer);
        }

        _strokeBorder = new Border
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderBrush = _strokeBrush,
            BorderThickness = StrokeThickness,
            CornerRadius = Radius,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };

        Children.Add(_strokeBorder);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        UpdateColors();
    }

    /// <summary>
    /// 获取或设置是否运行动画.
    /// </summary>
    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    /// <summary>
    /// 获取或设置边框粗细.
    /// </summary>
    public Thickness StrokeThickness
    {
        get => (Thickness)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    /// <summary>
    /// 获取或设置圆角.
    /// </summary>
    public CornerRadius Radius
    {
        get => (CornerRadius)GetValue(RadiusProperty);
        set => SetValue(RadiusProperty, value);
    }

    private static List<GradientStop> CreateStops()
        => Enumerable.Range(0, 9)
            .Select(index => new GradientStop { Offset = index / 8d })
            .ToList();

    private static LinearGradientBrush CreateBrush(List<GradientStop> stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5),
        };
        foreach (var stop in stops)
        {
            brush.GradientStops.Add(stop);
        }

        return brush;
    }

    private static void OnIsActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((AiMarqueeBorder)d).UpdateTimerState();

    private static void OnStrokeThicknessChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var border = (AiMarqueeBorder)d;
        border.BorderThickness = (Thickness)e.NewValue;
        border._strokeBorder.BorderThickness = (Thickness)e.NewValue;
    }

    private static void OnRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var border = (AiMarqueeBorder)d;
        var radius = (CornerRadius)e.NewValue;
        border.CornerRadius = radius;
        border._strokeBorder.CornerRadius = radius;
        foreach (var layer in border._glowLayers)
        {
            layer.CornerRadius = radius;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
        => UpdateTimerState();

    private void OnUnloaded(object sender, RoutedEventArgs e)
        => StopTimer();

    private void UpdateTimerState()
    {
        if (!IsLoaded || !IsActive || !_systemAnimationsEnabled)
        {
            StopTimer();
            return;
        }

        _timer ??= DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(33);
        _timer.Tick -= OnTimerTick;
        _timer.Tick += OnTimerTick;
        _timer.Start();
    }

    private void StopTimer()
    {
        if (_timer is not null)
        {
            _timer.Stop();
            _timer.Tick -= OnTimerTick;
        }
    }

    private void OnTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (!_systemAnimationsEnabled)
        {
            StopTimer();
            return;
        }

        _phase = (_phase + 0.006d) % 1d;
        UpdateColors();
    }

    private void UpdateColors()
    {
        // 让渐变方向绕中心缓慢旋转，颜色沿矩形四边流动，而不是整块一起闪.
        var angle = _phase * Math.PI * 2d;
        var dx = Math.Cos(angle) * 0.5d;
        var dy = Math.Sin(angle) * 0.5d;
        var start = new Point(0.5d - dx, 0.5d - dy);
        var end = new Point(0.5d + dx, 0.5d + dy);
        _glowBrush.StartPoint = start;
        _glowBrush.EndPoint = end;
        _strokeBrush.StartPoint = start;
        _strokeBrush.EndPoint = end;

        UpdateStops(_strokeStops, 0d);
        UpdateStops(_glowStops, 0.08d);
    }

    private void UpdateStops(List<GradientStop> stops, double offset)
    {
        for (var index = 0; index < stops.Count; index++)
        {
            var position = (_phase * 1.6d) + offset + (index / (double)(stops.Count - 1));
            stops[index].Color = SamplePalette(position);
        }
    }

    private static Color SamplePalette(double value)
    {
        var normalized = value - Math.Floor(value);
        var scaled = normalized * Palette.Length;
        var index = (int)Math.Floor(scaled) % Palette.Length;
        var next = (index + 1) % Palette.Length;
        var fraction = scaled - Math.Floor(scaled);
        var from = Palette[index];
        var to = Palette[next];
        return Color.FromArgb(
            255,
            (byte)Math.Round(from.R + ((to.R - from.R) * fraction)),
            (byte)Math.Round(from.G + ((to.G - from.G) * fraction)),
            (byte)Math.Round(from.B + ((to.B - from.B) * fraction)));
    }
}
