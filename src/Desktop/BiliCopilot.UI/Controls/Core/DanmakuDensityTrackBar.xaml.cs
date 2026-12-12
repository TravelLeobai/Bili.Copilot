// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BiliCopilot.UI.Controls.Core;

/// <summary>
/// 进度条上的弹幕密度曲线（高能进度条）。
/// <para>
/// 数据来自 <see cref="PlayerViewModel.DanmakuDensityCurve"/>：那是弹幕初始化时对已有弹幕列表做的
/// 一次 O(n) 分桶采样，跟播放进度逐帧回调无关。所以这里的热路径只有「收到一次位置回调 → 改一次
/// 裁剪矩形的宽度」，没有采样、没有格式化、没有新的网络请求。
/// </para>
/// <para>
/// 曲线贴在 4 像素进度轨道正上方：控件自身不参与命中测试，也不改 Slider 的任何属性，
/// 因此拖动、点击跳转（seek）仍由原来的 ProgressSlider 独占处理。
/// </para>
/// </summary>
public sealed partial class DanmakuDensityTrackBar : PlayerControlBase
{
    /// <summary>
    /// 曲线条带高度（逻辑像素）。
    /// </summary>
    private const double CurveHeight = 12;

    /// <summary>
    /// 宽度或裁剪位置变化小于这个像素值就不重画，省掉逐帧的几何重建。
    /// </summary>
    private const double PixelTolerance = 0.5;

    /// <summary>
    /// 进度轨道的高度（与 OverlayTransportControls 里 Slider 的 SliderTrackThemeHeight 一致）。
    /// </summary>
    private const double TrackHeight = 4;

    private IReadOnlyList<DanmakuDensityCurveToolkit.Point> _samples = [];
    private PlayerSurface? _surface;
    private double _geometryWidth = -1;
    private double _duration = -1;
    private double _position;

    public DanmakuDensityTrackBar()
    {
        InitializeComponent();
        SizeChanged += (_, _) => ApplyState();
    }

    protected override void OnControlLoaded()
    {
        // 重挂会再调一次本方法：先 -= 再 += 保证幂等，订阅不会叠加
        // （重挂一次多收一份逐帧回调是真会掉帧的）。
        Subscribe(ViewModel, ViewModel);
        ApplyState();
    }

    protected override void OnViewModelChanged(PlayerViewModel? oldValue, PlayerViewModel? newValue)
    {
        if (ReferenceEquals(oldValue, newValue))
        {
            return;
        }

        Subscribe(newValue, oldValue);
        ApplyState();
    }

    protected override void OnControlUnloaded()
    {
        Subscribe(null, ViewModel);
        _samples = [];
        _geometryWidth = -1;
        _duration = -1;
        CurveLayer.Visibility = Visibility.Collapsed;
    }

    private void Subscribe(PlayerViewModel? newValue, PlayerViewModel? oldValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnViewModelPropertyChanged;
            oldValue.ProgressChanged -= OnProgressChanged;
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnViewModelPropertyChanged;
            newValue.ProgressChanged += OnProgressChanged;
            _position = newValue.Player?.Position ?? 0;
        }

        SubscribeSurface(newValue?.Player);
    }

    private void SubscribeSurface(PlayerSurface? surface)
    {
        if (ReferenceEquals(surface, _surface))
        {
            return;
        }

        if (_surface is not null)
        {
            _surface.PropertyChanged -= OnSurfacePropertyChanged;
        }

        _surface = surface;
        if (surface is not null)
        {
            surface.PropertyChanged += OnSurfacePropertyChanged;
            _duration = surface.Duration;
            _geometryWidth = -1;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.Player))
        {
            SubscribeSurface(ViewModel?.Player);
            ApplyState();
            return;
        }

        if (e.PropertyName == nameof(PlayerViewModel.DanmakuDensityCurve))
        {
            ApplyState();
        }
    }

    private void OnSurfacePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(PlayerSurface.Duration) or nameof(PlayerSurface.IsLoading)))
        {
            return;
        }

        // 时长晚到（弹幕先于时长）也走这里：只重算归一化，不重新采样。
        ApplyState();
    }

    private void OnProgressChanged(object? sender, double position)
    {
        // 每次位置回调都会进来（约 20~60 次/秒）：曲线不显示时立刻退出，显示时最多改一次裁剪矩形。
        if (CurveLayer.Visibility != Visibility.Visible)
        {
            return;
        }

        _position = position;
        UpdatePlayedClip();
    }

    private void ApplyState()
    {
        var viewModel = ViewModel;
        var samples = viewModel?.DanmakuDensityCurve ?? [];
        if (!ReferenceEquals(samples, _samples))
        {
            _samples = samples;
            _geometryWidth = -1;
        }

        var duration = _surface?.Duration ?? 0;
        var usable = _samples.Count > 1
            && duration >= DanmakuDensityCurveToolkit.MinimumDurationSeconds
            && ActualWidth > CurveHeight
            && ActualHeight > CurveHeight + (TrackHeight / 2);
        if (!usable)
        {
            CurveLayer.Visibility = Visibility.Collapsed;
            return;
        }

        if (Math.Abs(duration - _duration) >= PixelTolerance || _duration < 0)
        {
            _duration = duration;
            _geometryWidth = -1;
        }

        CurveLayer.Visibility = Visibility.Visible;
        LayoutCurve();
    }

    private void LayoutCurve()
    {
        var width = ActualWidth;
        if (_geometryWidth > 0 && Math.Abs(width - _geometryWidth) < PixelTolerance)
        {
            UpdatePlayedClip();
            return;
        }

        CurveLayer.Width = width;
        PlayedLayer.Width = width;

        // 进度轨道在整行里垂直居中（滑块模板上下留白相等），所以轨道顶边就是「行高一半 - 半条轨道」。
        // 曲线底边贴在这条顶边上，正好占满轨道上方那块本来空着的留白。
        var top = (ActualHeight / 2) - (TrackHeight / 2) - CurveHeight;
        IReadOnlyList<DanmakuDensityCurveToolkit.Point> points = [];
        if (top > 0)
        {
            points = DanmakuDensityCurveToolkit.Normalize(_samples, _duration);
        }

        if (points.Count < 2)
        {
            // 还没量出行高（或时长没到）就先不画；下次尺寸/时长变化时重来。
            _geometryWidth = -1;
            CurveLayer.Visibility = Visibility.Collapsed;
            return;
        }

        _geometryWidth = width;
        CurveLayer.Margin = new Thickness(0, top, 0, 0);

        // 每个 Path 必须拿自己的一份 Geometry：WinUI 不允许同一个 Geometry 实例挂在两个
        // Path 上（第二次 set_Data 抛 ArgumentException 0x80070057，而且是 UI 线程未捕获 →
        // 进程直接崩；2026-12-13 00:44 在有弹幕的视频上实测崩过一次）。
        RestArea.Data = BuildGeometry(points, width, fill: true);
        PlayedArea.Data = BuildGeometry(points, width, fill: true);
        RestRidge.Data = BuildGeometry(points, width, fill: false);
        PlayedRidge.Data = BuildGeometry(points, width, fill: false);
        UpdatePlayedClip(force: true);
    }

    private void UpdatePlayedClip(bool force = false)
    {
        if (_geometryWidth <= 0 || _duration <= 0)
        {
            return;
        }

        var ratio = Math.Clamp(_position / _duration, 0, 1);
        var width = _geometryWidth * ratio;
        if (force || Math.Abs(width - PlayedClip.Rect.Width) >= PixelTolerance)
        {
            PlayedClip.Rect = new Rect(0, 0, width, CurveHeight);
        }
    }

    private static PathGeometry BuildGeometry(IReadOnlyList<DanmakuDensityCurveToolkit.Point> points, double width, bool fill)
    {
        // 上下各留 0.5 像素，1 像素描边才不会顶出 12 像素的条带。
        const double inset = 0.5;
        var height = CurveHeight - (2 * inset);
        var figure = new PathFigure
        {
            StartPoint = new Point(0, inset + ((1 - points[0].Y) * height)),
            IsClosed = fill,
            IsFilled = fill,
        };

        foreach (var segment in DanmakuDensityCurveToolkit.BuildSegments(points, width, height))
        {
            figure.Segments.Add(new BezierSegment
            {
                Point1 = new Point(segment.Control1.X, segment.Control1.Y + inset),
                Point2 = new Point(segment.Control2.X, segment.Control2.Y + inset),
                Point3 = new Point(segment.End.X, segment.End.Y + inset),
            });
        }

        if (fill)
        {
            figure.Segments.Add(new LineSegment { Point = new Point(width, CurveHeight) });
            figure.Segments.Add(new LineSegment { Point = new Point(0, CurveHeight) });
        }

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }
}
