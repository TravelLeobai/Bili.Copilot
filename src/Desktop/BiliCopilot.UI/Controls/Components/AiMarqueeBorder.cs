// Copyright (c) Bili Copilot. All rights reserved.

using System.Numerics;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Hosting;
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

    private readonly LinearGradientBrush _strokeBrush;
    private readonly List<GradientStop> _strokeStops;
    private readonly List<CompositionObject> _glowResources = [];
    private CompositionLinearGradientBrush? _gradient;
    private CompositionRoundedRectangleGeometry? _outline;
    private CompositionVisualSurface? _surface;
    private SpriteVisual? _glow;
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
        _strokeBrush = CreateBrush(_strokeStops);

        // Grid 自身支持 BorderBrush / BorderThickness / CornerRadius，直接用面板边框，
        // 不依赖空 Border 子元素是否被拉伸，保证在任何卡片尺寸下都能看到描边。
        BorderBrush = _strokeBrush;
        BorderThickness = StrokeThickness;
        CornerRadius = Radius;

        SizeChanged += (_, _) => ResizeGlow();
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
    }

    private static void OnRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var border = (AiMarqueeBorder)d;
        var radius = (CornerRadius)e.NewValue;
        border.CornerRadius = radius;
        border.ResizeGlow();
    }

    private T Keep<T>(T resource)
        where T : CompositionObject
    {
        _glowResources.Add(resource);
        return resource;
    }

    private void CreateGlow()
    {
        try
        {
            var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
            // 只模糊静态轮廓的透明度。流光作为独立色层，不采样封面，也不模糊外描边。
            _outline = Keep(compositor.CreateRoundedRectangleGeometry());
            var shape = Keep(compositor.CreateSpriteShape(_outline));
            shape.StrokeBrush = Keep(compositor.CreateColorBrush(Microsoft.UI.Colors.White));
            shape.StrokeThickness = 14f;
            var source = Keep(compositor.CreateShapeVisual());
            source.Shapes.Add(shape);
            _surface = Keep(compositor.CreateVisualSurface());
            _surface.SourceVisual = source;
            using var blur = new GaussianBlurEffect
            {
                BlurAmount = 5f,
                Source = new CompositionEffectSourceParameter("outline"),
            };
            using var factory = compositor.CreateEffectFactory(blur);
            var mask = Keep(factory.CreateBrush());
            mask.SetSourceParameter("outline", Keep(compositor.CreateSurfaceBrush(_surface)));
            _gradient = Keep(compositor.CreateLinearGradientBrush());
            foreach (var stop in _strokeStops)
            {
                _gradient.ColorStops.Add(Keep(compositor.CreateColorGradientStop((float)stop.Offset, stop.Color)));
            }

            var brush = Keep(compositor.CreateMaskBrush());
            brush.Source = _gradient;
            brush.Mask = mask;
            _glow = Keep(compositor.CreateSpriteVisual());
            _glow.Brush = brush;
            _glow.Opacity = 0.68f;
            ResizeGlow();
            UpdateColors();
            ElementCompositionPreview.SetElementChildVisual(this, _glow);
        }
        catch (Exception ex)
        {
            // 不支持效果的设备保留原有渐变描边。
            ReleaseGlow();
            Serilog.Log.Debug(ex, "AI marquee glow unavailable");
        }
    }

    private void ResizeGlow()
    {
        if (_surface is null || _outline is null || _glow is null || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var size = new Vector2((float)ActualWidth, (float)ActualHeight);
        _surface.SourceVisual.Size = size;
        _surface.SourceSize = size;
        _outline.Size = size;
        _outline.CornerRadius = new Vector2((float)Radius.TopLeft);
        _glow.Size = size;
    }

    private void ReleaseGlow()
    {
        if (_glow is not null)
        {
            ElementCompositionPreview.SetElementChildVisual(this, null);
        }

        _gradient = null;
        _surface = null;
        _outline = null;
        _glow = null;
        for (var i = _glowResources.Count - 1; i >= 0; i--)
        {
            _glowResources[i].Dispose();
        }

        _glowResources.Clear();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
        => UpdateTimerState();

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopTimer();
        ReleaseGlow();
    }

    private void UpdateTimerState()
    {
        if (!IsLoaded || !IsActive)
        {
            StopTimer();
            ReleaseGlow();
            return;
        }

        if (_glow is null)
        {
            CreateGlow();
        }

        if (!_systemAnimationsEnabled)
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
        _strokeBrush.StartPoint = start;
        _strokeBrush.EndPoint = end;
        if (_gradient is not null)
        {
            _gradient.StartPoint = new Vector2((float)start.X, (float)start.Y);
            _gradient.EndPoint = new Vector2((float)end.X, (float)end.Y);
        }

        for (var index = 0; index < _strokeStops.Count; index++)
        {
            var position = (_phase * 1.6d) + (index / (double)(_strokeStops.Count - 1));
            _strokeStops[index].Color = SamplePalette(position);
            if (_gradient is not null)
            {
                _gradient.ColorStops[index].Color = SamplePalette(position + 0.08d);
            }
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
