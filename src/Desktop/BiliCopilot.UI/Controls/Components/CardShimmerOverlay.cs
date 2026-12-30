// Copyright (c) Bili Copilot. All rights reserved.

using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace BiliCopilot.UI.Controls.Components;

/// <summary>
/// 卡片原地刷新 shimmer 骨架形态.
/// </summary>
public enum CardShimmerVariant
{
    /// <summary>竖向视频卡片：顶部封面 + 底部 116px 信息区（作者/两行标题/统计）.</summary>
    CoverAndText,

    /// <summary>横向条目卡片：左侧封面 + 右侧两行标题与头像作者（订阅合集侧栏）.</summary>
    HorizontalItem,

    /// <summary>综合动态卡片：头像 + 作者时间 + 正文两行 + 封面 + 操作栏.</summary>
    MomentCard,

    /// <summary>视频动态卡片：头像 + 作者时间 + 16:9 封面 + 标题 + 操作栏.</summary>
    VideoMomentCard,
}

/// <summary>
/// 面向视频/动态卡片的原地刷新 shimmer 叠加层：
/// 在旧卡片的封面与文本槽位上叠加随亮/暗主题自适应的高对比骨架与 GPU 对角扫光，
/// 请求返回后通过柔和淡出直接显露原位置的新卡片内容.
/// </summary>
public sealed class CardShimmerOverlay : Grid
{
    private const double FadeInMs = 170;
    private const double FadeOutMs = 260;
    private static readonly TimeSpan SweepDuration = TimeSpan.FromMilliseconds(1250);

    /// <summary>
    /// <see cref="IsActive"/> 依赖属性.
    /// </summary>
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive),
        typeof(bool),
        typeof(CardShimmerOverlay),
        new PropertyMetadata(false, OnIsActiveChanged));

    /// <summary>
    /// <see cref="Variant"/> 依赖属性.
    /// </summary>
    public static readonly DependencyProperty VariantProperty = DependencyProperty.Register(
        nameof(Variant),
        typeof(CardShimmerVariant),
        typeof(CardShimmerOverlay),
        new PropertyMetadata(CardShimmerVariant.CoverAndText, OnVariantChanged));

    private readonly Border _coverVeil;
    private readonly Border _bodyVeil;
    private readonly Border _sweepHost;
    private readonly List<SkeletonSlot> _slots = [];
    private Compositor? _compositor;
    private ShapeVisual? _shapeVisual;
    private CompositionLinearGradientBrush? _shimmerBrush;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _hideTimer;
    private bool _sweepRunning;

    /// <summary>
    /// Initializes a new instance of the <see cref="CardShimmerOverlay"/> class.
    /// </summary>
    public CardShimmerOverlay()
    {
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        Opacity = 0;
        Visibility = Visibility.Collapsed;

        _coverVeil = new Border { IsHitTestVisible = false };
        _bodyVeil = new Border { IsHitTestVisible = false };
        _sweepHost = new Border
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };

        Children.Add(_coverVeil);
        Children.Add(_bodyVeil);
        Children.Add(_sweepHost);

        ApplyVeilLayout();
        ApplyThemePalette();

        SizeChanged += OnOverlaySizeChanged;
        Loaded += OnOverlayLoaded;
        Unloaded += OnOverlayUnloaded;
        ActualThemeChanged += OnActualThemeChanged;
    }

    /// <summary>
    /// 是否激活刷新 shimmer.
    /// </summary>
    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    /// <summary>
    /// 骨架槽位版式.
    /// </summary>
    public CardShimmerVariant Variant
    {
        get => (CardShimmerVariant)GetValue(VariantProperty);
        set => SetValue(VariantProperty, value);
    }

    private static void OnIsActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CardShimmerOverlay overlay)
        {
            overlay.TransitionActive((bool)e.NewValue);
        }
    }

    private static void OnVariantChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CardShimmerOverlay overlay)
        {
            overlay.ApplyVeilLayout();
            overlay.RebuildGeometry();
        }
    }

    private void OnOverlayLoaded(object sender, RoutedEventArgs e)
    {
        ApplyThemePalette();
        if (IsActive)
        {
            EnsureVisualReady();
            StartSweep();
            Visibility = Visibility.Visible;
            Opacity = 1;
        }
    }

    private void OnOverlayUnloaded(object sender, RoutedEventArgs e)
    {
        _hideTimer?.Stop();
        _hideTimer = null;
        StopSweep();
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        ApplyThemePalette();
    }

    private void OnOverlaySizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateVeilBounds(e.NewSize.Width, e.NewSize.Height);
        if (Visibility == Visibility.Visible)
        {
            EnsureVisualReady();
            RebuildGeometry();
        }
    }

    private void TransitionActive(bool active)
    {
        _hideTimer?.Stop();
        _hideTimer = null;

        if (active)
        {
            Visibility = Visibility.Visible;
            Opacity = 1;
            ApplyVeilLayout();
            ApplyThemePalette();
            UpdateVeilBounds(ActualWidth, ActualHeight);
            EnsureVisualReady();
            RebuildGeometry();
            StartSweep();
            StartVisualOpacityAnimation(1f, FadeInMs, collapseWhenDone: false);
        }
        else
        {
            if (Visibility != Visibility.Visible)
            {
                return;
            }

            StartVisualOpacityAnimation(0f, FadeOutMs, collapseWhenDone: true);
        }
    }

    /// <summary>
    /// 用 Composition 直接驱动覆盖层整体的 Opacity，不依赖 Storyboard 的名字域/模板解析；
    /// 淡出结束后由 DispatcherQueueTimer 兜底折叠，避免任何情况下 shimmer 永久停留.
    /// </summary>
    private void StartVisualOpacityAnimation(float to, double milliseconds, bool collapseWhenDone)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(this);
            var compositor = visual.Compositor;
            visual.StopAnimation("Opacity");
            var from = collapseWhenDone ? 1f : 0f;
            visual.Opacity = from;
            var animation = compositor.CreateScalarKeyFrameAnimation();
            animation.Duration = TimeSpan.FromMilliseconds(milliseconds);
            animation.InsertKeyFrame(0f, from);
            animation.InsertKeyFrame(1f, to, compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0.0f, 1f)));
            visual.StartAnimation("Opacity", animation);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "CardShimmer 透明度动画失败，使用直接显隐");
            if (collapseWhenDone)
            {
                Visibility = Visibility.Collapsed;
                StopSweep();
                return;
            }
        }

        if (!collapseWhenDone)
        {
            return;
        }

        var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        if (queue is null)
        {
            if (!IsActive)
            {
                Visibility = Visibility.Collapsed;
                StopSweep();
            }
            return;
        }

        _hideTimer = queue.CreateTimer();
        _hideTimer.Interval = TimeSpan.FromMilliseconds(milliseconds + 40);
        _hideTimer.IsRepeating = false;
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer?.Stop();
            _hideTimer = null;
            if (!IsActive)
            {
                Visibility = Visibility.Collapsed;
                StopSweep();
                try
                {
                    var v = ElementCompositionPreview.GetElementVisual(this);
                    v.StopAnimation("Opacity");
                    v.Opacity = 1f;
                }
                catch
                {
                }
            }
        };
        _hideTimer.Start();
    }

    private void ApplyVeilLayout()
    {
        switch (Variant)
        {
            case CardShimmerVariant.CoverAndText:
                _coverVeil.CornerRadius = new CornerRadius(4, 4, 0, 0);
                _bodyVeil.CornerRadius = new CornerRadius(0, 0, 4, 4);
                _coverVeil.VerticalAlignment = VerticalAlignment.Top;
                _coverVeil.HorizontalAlignment = HorizontalAlignment.Stretch;
                _bodyVeil.VerticalAlignment = VerticalAlignment.Bottom;
                _bodyVeil.HorizontalAlignment = HorizontalAlignment.Stretch;
                _coverVeil.Visibility = Visibility.Visible;
                _bodyVeil.Visibility = Visibility.Visible;
                break;

            case CardShimmerVariant.HorizontalItem:
                _coverVeil.CornerRadius = new CornerRadius(4);
                _bodyVeil.CornerRadius = new CornerRadius(4);
                _coverVeil.VerticalAlignment = VerticalAlignment.Stretch;
                _coverVeil.HorizontalAlignment = HorizontalAlignment.Stretch;
                _bodyVeil.VerticalAlignment = VerticalAlignment.Stretch;
                _bodyVeil.HorizontalAlignment = HorizontalAlignment.Stretch;
                _coverVeil.Visibility = Visibility.Collapsed;
                _bodyVeil.Visibility = Visibility.Visible;
                break;

            default:
                _coverVeil.CornerRadius = new CornerRadius(4);
                _bodyVeil.CornerRadius = new CornerRadius(4);
                _coverVeil.VerticalAlignment = VerticalAlignment.Stretch;
                _coverVeil.HorizontalAlignment = HorizontalAlignment.Stretch;
                _bodyVeil.VerticalAlignment = VerticalAlignment.Stretch;
                _bodyVeil.HorizontalAlignment = HorizontalAlignment.Stretch;
                _coverVeil.Visibility = Visibility.Collapsed;
                _bodyVeil.Visibility = Visibility.Visible;
                break;
        }

        UpdateVeilBounds(ActualWidth, ActualHeight);
    }

    private void UpdateVeilBounds(double width, double height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        if (Variant == CardShimmerVariant.CoverAndText)
        {
            var infoHeight = Math.Clamp(116d, 0, height * 0.55);
            _coverVeil.Height = Math.Max(0, height - infoHeight);
            _bodyVeil.Height = infoHeight;
        }
        else
        {
            _bodyVeil.Height = double.NaN;
            _coverVeil.Height = double.NaN;
        }
    }

    private void ApplyThemePalette()
    {
        var isDark = ActualTheme == ElementTheme.Dark;
        if (Variant == CardShimmerVariant.CoverAndText)
        {
            // 封面保留一层极淡原图轮廓感（半透柔雾底），文本区采用接近卡片底色的不透明遮罩，避免新旧文字重影.
            _coverVeil.Background = new SolidColorBrush(isDark
                ? Color.FromArgb(0xFF, 0x1E, 0x1E, 0x24)
                : Color.FromArgb(0xFF, 0xF0, 0xF0, 0xF5));
            _bodyVeil.Background = new SolidColorBrush(isDark
                ? Color.FromArgb(0xFF, 0x26, 0x26, 0x2C)
                : Color.FromArgb(0xFF, 0xF8, 0xF8, 0xFB));
        }
        else
        {
            _bodyVeil.Background = new SolidColorBrush(isDark
                ? Color.FromArgb(0xFF, 0x24, 0x24, 0x2A)
                : Color.FromArgb(0xFF, 0xF6, 0xF6, 0xFA));
        }

        UpdateGradientStops(isDark);
    }

    private void EnsureVisualReady()
    {
        if (_shapeVisual is not null && _shimmerBrush is not null && _compositor is not null)
        {
            return;
        }

        var hostVisual = ElementCompositionPreview.GetElementVisual(_sweepHost);
        _compositor = hostVisual.Compositor;

        _shimmerBrush = _compositor.CreateLinearGradientBrush();
        _shimmerBrush.MappingMode = CompositionMappingMode.Relative;
        _shimmerBrush.StartPoint = new Vector2(-1.4f, 0f);
        _shimmerBrush.EndPoint = new Vector2(-0.1f, 0.35f);
        UpdateGradientStops(ActualTheme == ElementTheme.Dark);

        _shapeVisual = _compositor.CreateShapeVisual();
        ElementCompositionPreview.SetElementChildVisual(_sweepHost, _shapeVisual);
    }

    private void UpdateGradientStops(bool isDark)
    {
        if (_shimmerBrush is null || _compositor is null)
        {
            return;
        }

        _shimmerBrush.ColorStops.Clear();

        // 显著高于 Share.Base.Shimmer（仅 ~5% alpha）的清晰骨架底色与高光扫光带，确保在亮/暗封面和文本上都一目了然.
        Color baseColor;
        Color midColor;
        Color shineColor;
        if (isDark)
        {
            baseColor = Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF);
            midColor = Color.FromArgb(0x46, 0xFF, 0xFF, 0xFF);
            shineColor = Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF);
        }
        else
        {
            baseColor = Color.FromArgb(0x1E, 0x18, 0x18, 0x20);
            midColor = Color.FromArgb(0x0D, 0x18, 0x18, 0x20);
            shineColor = Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF);
        }

        _shimmerBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.0f, baseColor));
        _shimmerBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.32f, baseColor));
        _shimmerBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.46f, midColor));
        _shimmerBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.50f, shineColor));
        _shimmerBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.54f, midColor));
        _shimmerBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.68f, baseColor));
        _shimmerBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.0f, baseColor));
    }

    private void RebuildGeometry()
    {
        if (_shapeVisual is null || _shimmerBrush is null || _compositor is null)
        {
            return;
        }

        var w = (float)ActualWidth;
        var h = (float)ActualHeight;
        if (w < 8 || h < 8)
        {
            return;
        }

        _shapeVisual.Size = new Vector2(w, h);
        _shapeVisual.Shapes.Clear();
        _slots.Clear();

        switch (Variant)
        {
            case CardShimmerVariant.CoverAndText:
                BuildCoverAndTextSlots(w, h);
                break;
            case CardShimmerVariant.HorizontalItem:
                BuildHorizontalItemSlots(w, h);
                break;
            case CardShimmerVariant.VideoMomentCard:
                BuildVideoMomentSlots(w, h);
                break;
            case CardShimmerVariant.MomentCard:
                BuildMomentCardSlots(w, h);
                break;
        }

        foreach (var slot in _slots)
        {
            var geom = _compositor.CreateRoundedRectangleGeometry();
            geom.Size = new Vector2(slot.Width, slot.Height);
            geom.CornerRadius = new Vector2(slot.Radius, slot.Radius);

            var shape = _compositor.CreateSpriteShape(geom);
            shape.Offset = new Vector2(slot.X, slot.Y);
            shape.FillBrush = _shimmerBrush;
            _shapeVisual.Shapes.Add(shape);
        }
    }

    private void BuildCoverAndTextSlots(float w, float h)
    {
        var infoH = Math.Clamp(116f, 0f, h * 0.55f);
        var coverH = Math.Max(0f, h - infoH);
        if (coverH > 8f)
        {
            // 封面主块：让扫光直接斜划整个封面区域.
            AddSlot(0f, 0f, w, coverH, 4f);
        }

        var px = 16f;
        var innerW = Math.Max(16f, w - (px * 2f));
        var y = coverH + 14f;

        // 作者/合集胶囊
        AddSlot(px, y, innerW * 0.40f, 11f, 5.5f);
        y += 22f;

        // 标题两行
        AddSlot(px, y, innerW * 0.92f, 14f, 6f);
        y += 22f;
        AddSlot(px, y, innerW * 0.66f, 14f, 6f);
        y += 26f;

        // 播放量 / 标签底行
        if (y + 11f <= h - 6f)
        {
            AddSlot(px, y, innerW * 0.34f, 10f, 5f);
        }
    }

    private void BuildHorizontalItemSlots(float w, float h)
    {
        var pad = 6f;
        var coverW = Math.Min(84f, w * 0.36f);
        var coverH = Math.Max(12f, h - (pad * 2f));
        AddSlot(pad, pad, coverW, coverH, 4f);

        var textX = coverW + 20f;
        var textW = Math.Max(20f, w - textX - 12f);
        var midY = h * 0.5f;

        AddSlot(textX, Math.Max(10f, midY - 22f), textW * 0.86f, 12f, 6f);
        AddSlot(textX, Math.Max(26f, midY - 4f), textW * 0.58f, 12f, 6f);

        var authorY = Math.Min(h - 24f, midY + 14f);
        if (authorY > 36f)
        {
            AddSlot(textX, authorY, 18f, 18f, 9f);
            AddSlot(textX + 24f, authorY + 4f, Math.Max(12f, textW * 0.42f), 10f, 5f);
        }
    }

    private void BuildVideoMomentSlots(float w, float h)
    {
        var px = 12f;
        var innerW = Math.Max(24f, w - (px * 2f));
        var y = 12f;

        // 头像 + 作者 + 时间
        AddSlot(px, y, 36f, 36f, 18f);
        AddSlot(px + 48f, y + 4f, innerW * 0.34f, 12f, 6f);
        AddSlot(px + 48f, y + 22f, innerW * 0.22f, 10f, 5f);
        y += 48f;

        // 封面槽位
        var footerH = 66f;
        var coverH = Math.Max(40f, h - y - footerH);
        AddSlot(px, y, innerW, coverH, 4f);
        y += coverH + 12f;

        // 标题行
        if (y + 14f < h)
        {
            AddSlot(px, y, innerW * 0.82f, 13f, 6f);
            y += 26f;
        }

        // 底部三枚操作按钮槽位
        if (y + 16f <= h - 4f)
        {
            AddSlot(px, y, 52f, 14f, 7f);
            AddSlot(px + 66f, y, 52f, 14f, 7f);
            AddSlot(px + 132f, y, 52f, 14f, 7f);
        }
    }

    private void BuildMomentCardSlots(float w, float h)
    {
        var px = 12f;
        var innerW = Math.Max(24f, w - (px * 2f));
        var y = 12f;

        // 头像 + 作者 + 时间
        AddSlot(px, y, 36f, 36f, 18f);
        AddSlot(px + 48f, y + 4f, innerW * 0.32f, 12f, 6f);
        AddSlot(px + 48f, y + 22f, innerW * 0.20f, 10f, 5f);
        y += 48f;

        // 正文两行
        AddSlot(px, y, innerW * 0.92f, 12f, 6f);
        y += 20f;
        AddSlot(px, y, innerW * 0.64f, 12f, 6f);
        y += 24f;

        // 可选图片/内容区
        var footerH = 38f;
        var mediaH = h - y - footerH;
        if (mediaH >= 48f)
        {
            AddSlot(px, y, innerW, mediaH, 4f);
            y += mediaH + 12f;
        }

        // 底部操作栏
        if (y + 16f <= h - 4f)
        {
            AddSlot(px, y, 52f, 14f, 7f);
            AddSlot(px + 66f, y, 52f, 14f, 7f);
            AddSlot(px + 132f, y, 52f, 14f, 7f);
        }
    }

    private void AddSlot(float x, float y, float width, float height, float radius)
    {
        if (width <= 1f || height <= 1f)
        {
            return;
        }

        _slots.Add(new SkeletonSlot(x, y, width, height, Math.Min(radius, Math.Min(width, height) * 0.5f)));
    }

    private void StartSweep()
    {
        if (_sweepRunning || _shimmerBrush is null || _compositor is null)
        {
            return;
        }

        var ease = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(0.2f, 1f));

        var startAnim = _compositor.CreateVector2KeyFrameAnimation();
        startAnim.Duration = SweepDuration;
        startAnim.IterationBehavior = AnimationIterationBehavior.Forever;
        startAnim.InsertKeyFrame(0f, new Vector2(-1.4f, -0.1f));
        startAnim.InsertKeyFrame(1f, new Vector2(1.1f, 0.25f), ease);

        var endAnim = _compositor.CreateVector2KeyFrameAnimation();
        endAnim.Duration = SweepDuration;
        endAnim.IterationBehavior = AnimationIterationBehavior.Forever;
        endAnim.InsertKeyFrame(0f, new Vector2(-0.1f, 0.25f));
        endAnim.InsertKeyFrame(1f, new Vector2(2.4f, 0.6f), ease);

        _shimmerBrush.StartAnimation(nameof(CompositionLinearGradientBrush.StartPoint), startAnim);
        _shimmerBrush.StartAnimation(nameof(CompositionLinearGradientBrush.EndPoint), endAnim);
        _sweepRunning = true;
    }

    private void StopSweep()
    {
        if (!_sweepRunning || _shimmerBrush is null)
        {
            return;
        }

        _shimmerBrush.StopAnimation(nameof(CompositionLinearGradientBrush.StartPoint));
        _shimmerBrush.StopAnimation(nameof(CompositionLinearGradientBrush.EndPoint));
        _sweepRunning = false;
    }

    private readonly record struct SkeletonSlot(float X, float Y, float Width, float Height, float Radius);
}
