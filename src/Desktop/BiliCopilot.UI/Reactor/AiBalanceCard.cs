// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// AI 提供商余额卡片（布局对齐画质解锁额度卡片）.
/// 从当前配置的 AI 服务商上游查询剩余余额，左侧展示累计预估消费，
/// 进度条随本地 AI 请求消耗向左退并逐渐变红；刷新发现余额变大时回满并播放右侧碰撞动画。
/// </summary>
internal sealed class AiBalanceCard : ReactiveComponentBase
{
    /// <summary>与画质解锁额度卡片余额用满时完全一致的红色 (#D13438).</summary>
    private static readonly Color FullSpendRed = Color.FromArgb(255, 209, 52, 56);

    /// <summary>回满碰撞右侧边界时短暂切换的渐变色：上 #27aeaa 下 #218da4.</summary>
    private static readonly Color CollisionTopColor = Color.FromArgb(255, 0x27, 0xAE, 0xAA);
    private static readonly Color CollisionBottomColor = Color.FromArgb(255, 0x21, 0x8D, 0xA4);

    private int _version;

    public override Element Render()
    {
        var (bodyFamily, smallFamily, displayFamily) = UseUiFonts();
        var fontSet = UseMemo(
            () => new ReactorFontSet(bodyFamily, smallFamily, displayFamily),
            bodyFamily,
            smallFamily,
            displayFamily);
        var (version, setVersion) = UseState(0);
        _ = version;
        UseEffect(() =>
        {
            var dispatcher = DispatcherQueue.GetForCurrentThread();
            void OnBalanceChanged(object? sender, EventArgs e)
            {
                if (dispatcher is null || dispatcher.HasThreadAccess)
                {
                    setVersion(++_version);
                    return;
                }

                dispatcher.TryEnqueue(() => setVersion(++_version));
            }

            AiBalanceService.BalanceChanged += OnBalanceChanged;
            if (!AiBalanceService.HasQueried)
            {
                _ = AiBalanceService.RefreshAsync();
            }

            return () => AiBalanceService.BalanceChanged -= OnBalanceChanged;
        }, []);

        return Grid(
                columns: [GridSize.Auto, GridSize.Star()],
                rows: [GridSize.Auto, GridSize.Auto],
                new XamlHostElement(
                        () => new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Wallet },
                        _ => { })
                    .Grid(row: 0, column: 0)
                    .VAlign(VerticalAlignment.Center)
                    .Margin(0, 0, 16, 0),
                Grid(
                        columns: [GridSize.Star(), GridSize.Auto],
                        rows: [GridSize.Auto],
                        TextBlock("AI 提供商余额")
                            .FontSize(14)
                            .SemiBold()
                            .FontFamily(bodyFamily)
                            .Grid(row: 0, column: 0),
                        BuildRefreshButton().Grid(row: 0, column: 1))
                    .Grid(row: 0, column: 1)
                    .VAlign(VerticalAlignment.Center),
                Grid(
                        columns: [GridSize.Star(1), GridSize.Px(1), GridSize.Star(1)],
                        rows: [GridSize.Auto],
                        BuildBody(smallFamily, displayFamily, bodyFamily)
                            .Grid(row: 0, column: 0)
                            .Margin(0, 0, 16, 0)
                            .VAlign(VerticalAlignment.Center),
                        Rectangle()
                            .Fill(ResolveBrush("DividerStrokeColorDefaultBrush"))
                            .Grid(row: 0, column: 1)
                            .Margin(0, 2, 0, 2),
                        Component<AiUsageActivityCard>()
                            .Grid(row: 0, column: 2)
                            .Margin(16, 0, 0, 0)
                            .VAlign(VerticalAlignment.Center))
                    .Grid(row: 1, column: 1)
                    .Margin(0, 8, 0, 0))
            .Padding(16, 12, 16, 12)
            .CornerRadius(6)
            .Background(ResolveBrush("CardBackgroundFillColorDefaultBrush"))
            .AutomationName("AI 提供商余额与每日使用跟踪")
            .Provide(ReactorFontContext.UiFonts, fontSet);
    }

    private static Element BuildBody(string smallFamily, string displayFamily, string bodyFamily)
    {
        if (AiBalanceService.IsRefreshing && !AiBalanceService.HasQueried)
        {
            return VStack(
                4,
                TextBlock("正在查询…").FontSize(13).SemiBold().Opacity(0.72).FontFamily(smallFamily),
                TextBlock("连接上游接口").FontSize(18).SemiBold().Opacity(0.7).FontFamily(displayFamily));
        }

        if (!AiBalanceService.IsAvailable)
        {
            return VStack(
                4,
                TextBlock(AiBalanceService.ProviderLabel).FontSize(13).SemiBold().Opacity(0.72).FontFamily(smallFamily),
                TextBlock("暂无余额数据").FontSize(20).SemiBold().Opacity(0.7).FontFamily(displayFamily),
                TextBlock(AiBalanceService.StatusMessage).FontSize(12).Opacity(0.6).TextWrapping(TextWrapping.Wrap).FontFamily(bodyFamily));
        }

        var currency = AiBalanceService.Currency;
        var remaining = AiBalanceService.Remaining;
        var total = AiBalanceService.Total;
        var estimatedSpend = AiBalanceService.EstimatedSpend;
        var baseline = Math.Max(AiBalanceService.BaselineBalance, Math.Max(remaining, total));
        var spendRatio = baseline > 0m
            ? Math.Clamp((double)(estimatedSpend / baseline), 0d, 1d)
            : 0d;
        var fillRatio = baseline > 0m
            ? Math.Clamp(1d - spendRatio, 0d, 1d)
            : (remaining > 0m ? 1d : 0d);
        var forceRed = total > 0m && remaining <= total * 0.1m;
        // 消费超过 25% 开始向 #D13438 过渡，达到 70%（或余额不足 10%）完全变红.
        var redBlend = forceRed
            ? 1d
            : Math.Clamp((spendRatio - 0.25d) / 0.45d, 0d, 1d);
        var updatedText = AiBalanceService.UpdatedAt == DateTimeOffset.MinValue
            ? "尚未同步"
            : $"更新于 {AiBalanceService.UpdatedAt:HH:mm:ss}";

        var leftText = $"预估消费 {AiBalanceService.FormatMoney(currency, estimatedSpend)}";
        var rightText = AiBalanceService.HasBreakdown
            ? $"充值 {AiBalanceService.FormatMoney(currency, AiBalanceService.ToppedUp)}"
            : $"总额 {AiBalanceService.FormatMoney(currency, total)}";

        var refillSeq = AiBalanceService.RefillAnimationSequence;

        return VStack(
            4,
            TextBlock(AiBalanceService.ProviderLabel).FontSize(13).SemiBold().Opacity(0.72).FontFamily(smallFamily),
            TextBlock($"剩余 {AiBalanceService.FormatMoney(currency, remaining)}").FontSize(22).SemiBold().FontFamily(displayFamily),
            BuildBar(fillRatio, redBlend, total > 0m || baseline > 0m, refillSeq),
            Grid(
                columns: [GridSize.Star(), GridSize.Auto],
                rows: [GridSize.Auto],
                TextBlock(leftText).FontSize(12).Opacity(0.72).FontFamily(bodyFamily).Grid(row: 0, column: 0),
                TextBlock(rightText).FontSize(12).Opacity(0.72).FontFamily(bodyFamily).Grid(row: 0, column: 1)),
            TextBlock(updatedText).FontSize(11).Opacity(0.52).FontFamily(smallFamily));
    }

    private static Element BuildBar(double fillRatio, double redBlend, bool visible, int refillSeq)
    {
        return new XamlHostElement(
                () => new AnimatedBalanceBar(),
                element =>
                {
                    var bar = (AnimatedBalanceBar)element;
                    bar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                    bar.Update(fillRatio, redBlend, refillSeq);
                })
            .WithKey("ai-balance-bar");
    }

    private static Element BuildRefreshButton()
    {
        var icon = new XamlHostElement(
            () =>
            {
                var accent = ResolveAccentBrush();
                return new FluentIcons.WinUI.SymbolIcon
                {
                    Symbol = FluentIcons.Common.Symbol.ArrowSync,
                    FontSize = 16,
                    Foreground = accent,
                };
            },
            _ => { });

        return Button(icon, () => _ = AiBalanceService.RefreshAsync())
            .SubtleButton()
            .Padding(8, 4, 8, 4)
            .MinWidth(0)
            .MinHeight(0)
            .AutomationName("刷新 AI 提供商余额");
    }

    private static Brush ResolveBrush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    private static Brush ResolveAccentBrush()
        => Application.Current.Resources.TryGetValue("AccentTextFillColorPrimaryBrush", out var value)
            && value is Brush brush
            ? brush
            : new SolidColorBrush(Color.FromArgb(255, 180, 76, 70));

    private static Brush ResolveBarTrackBrush()
    {
        if (Application.Current.Resources.TryGetValue("ControlFillColorSecondaryBrush", out var value)
            && value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Color.FromArgb(255, 226, 228, 232));
    }

    private static SolidColorBrush ResolveFillBrush(double redBlend)
    {
        var accent = ResolveAccentColor();
        if (redBlend <= 0.001d)
        {
            return new SolidColorBrush(accent);
        }

        if (redBlend >= 0.999d)
        {
            return new SolidColorBrush(FullSpendRed);
        }

        return new SolidColorBrush(Color.FromArgb(
            255,
            (byte)Math.Round(accent.R + (FullSpendRed.R - accent.R) * redBlend),
            (byte)Math.Round(accent.G + (FullSpendRed.G - accent.G) * redBlend),
            (byte)Math.Round(accent.B + (FullSpendRed.B - accent.B) * redBlend)));
    }

    private static Color ResolveAccentColor()
    {
        if (Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var fill)
            && fill is SolidColorBrush fillBrush)
        {
            return fillBrush.Color;
        }

        if (Application.Current.Resources.TryGetValue("AccentTextFillColorPrimaryBrush", out var text)
            && text is SolidColorBrush textBrush)
        {
            return textBrush.Color;
        }

        return Color.FromArgb(255, 0, 120, 212);
    }

    private static LinearGradientBrush CreateCollisionGradientBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1),
        };
        brush.GradientStops.Add(new GradientStop { Color = CollisionTopColor, Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = CollisionBottomColor, Offset = 1 });
        return brush;
    }

    /// <summary>
    /// 承载 AI 余额进度条的轻量 XAML 控件：
    /// 支持随消费向左缩短与渐变红、以及刷新回满时向右碰撞边界并短暂切换 #27aeaa→#218da4 渐变色。
    /// </summary>
    private sealed class AnimatedBalanceBar : Grid
    {
        private readonly Border _fill;
        private readonly TranslateTransform _trackTransform;
        private readonly ScaleTransform _fillScale;
        private double _targetRatio = 1d;
        private double _redBlend;
        private int _lastRefillSeq = -1;
        private bool _isColliding;
        private DispatcherQueueTimer? _flashTimer;
        private DispatcherQueueTimer? _restoreTimer;

        public AnimatedBalanceBar()
        {
            Height = 16;
            _trackTransform = new TranslateTransform();
            RenderTransform = _trackTransform;

            _fillScale = new ScaleTransform { ScaleX = 1d };
            _fill = new Border
            {
                Height = 16,
                HorizontalAlignment = HorizontalAlignment.Left,
                CornerRadius = new CornerRadius(4),
                Background = ResolveFillBrush(0d),
                RenderTransform = _fillScale,
                RenderTransformOrigin = new Point(0, 0.5),
            };

            Children.Add(new Border
            {
                Height = 16,
                CornerRadius = new CornerRadius(4),
                Background = ResolveBarTrackBrush(),
                Child = _fill,
            });
            SizeChanged += (_, _) => ApplyFillWidth();
            Unloaded += (_, _) => StopTimers();
        }

        public void Update(double fillRatio, double redBlend, int refillSeq)
        {
            _targetRatio = Math.Clamp(fillRatio, 0d, 1d);
            _redBlend = Math.Clamp(redBlend, 0d, 1d);

            if (_lastRefillSeq < 0)
            {
                _lastRefillSeq = refillSeq;
            }
            else if (refillSeq != _lastRefillSeq)
            {
                _lastRefillSeq = refillSeq;
                PlayRefillCollisionAnimation();
                return;
            }

            if (!_isColliding)
            {
                _fill.Background = ResolveFillBrush(_redBlend);
                ApplyFillWidth();
            }
        }

        private void ApplyFillWidth()
        {
            if (ActualWidth <= 0)
            {
                return;
            }

            _fill.Width = _targetRatio <= 0.001d ? 0 : Math.Max(4, ActualWidth * _targetRatio);
        }

        private void PlayRefillCollisionAnimation()
        {
            StopTimers();
            _isColliding = true;

            var startWidth = _fill.ActualWidth > 0 ? _fill.ActualWidth : _fill.Width;
            if (double.IsNaN(startWidth) || startWidth < 0)
            {
                startWidth = 0;
            }

            var fullWidth = ActualWidth > 0 ? ActualWidth : startWidth;
            _fill.Width = fullWidth;
            var startScale = fullWidth > 0 ? Math.Clamp(startWidth / fullWidth, 0.02d, 1d) : 0.02d;
            _fillScale.ScaleX = startScale;

            var sb = new Storyboard();

            // 1) 色带快速向右冲到满格（并在触碰右侧边界时产生轻微过冲回弹）
            var scaleAnim = new DoubleAnimationUsingKeyFrames();
            scaleAnim.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180)),
                Value = 1.0,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            });
            scaleAnim.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260)),
                Value = 0.965,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
            scaleAnim.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(420)),
                Value = 1.0,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
            Storyboard.SetTarget(scaleAnim, _fillScale);
            Storyboard.SetTargetProperty(scaleAnim, "ScaleX");
            sb.Children.Add(scaleAnim);

            // 2) 外框在碰撞瞬间轻微右移回弹，强化“撞击右侧边界”的物理感
            var bumpAnim = new DoubleAnimationUsingKeyFrames();
            bumpAnim.KeyFrames.Add(new LinearDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(175)),
                Value = 0,
            });
            bumpAnim.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(215)),
                Value = 5,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
            bumpAnim.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(310)),
                Value = -2,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            });
            bumpAnim.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(430)),
                Value = 0,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
            Storyboard.SetTarget(bumpAnim, _trackTransform);
            Storyboard.SetTargetProperty(bumpAnim, "X");
            sb.Children.Add(bumpAnim);

            sb.Begin();

            // 3) 碰撞瞬间把色带短暂换为上 #27aeaa 下 #218da4 的垂直渐变，随后恢复系统强调色
            var dq = DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
            if (dq is null)
            {
                _isColliding = false;
                _fillScale.ScaleX = 1d;
                _fill.Background = ResolveFillBrush(_redBlend);
                ApplyFillWidth();
                return;
            }

            _flashTimer = dq.CreateTimer();
            _flashTimer.IsRepeating = false;
            _flashTimer.Interval = TimeSpan.FromMilliseconds(175);
            _flashTimer.Tick += (_, _) =>
            {
                _fill.Background = CreateCollisionGradientBrush();
                _restoreTimer = dq.CreateTimer();
                _restoreTimer.IsRepeating = false;
                _restoreTimer.Interval = TimeSpan.FromMilliseconds(320);
                _restoreTimer.Tick += (_, _) =>
                {
                    _isColliding = false;
                    _fillScale.ScaleX = 1d;
                    _fill.Background = ResolveFillBrush(_redBlend);
                    ApplyFillWidth();
                };
                _restoreTimer.Start();
            };
            _flashTimer.Start();
        }

        private void StopTimers()
        {
            _flashTimer?.Stop();
            _flashTimer = null;
            _restoreTimer?.Stop();
            _restoreTimer = null;
        }
    }
}
