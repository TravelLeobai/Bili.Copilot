// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Richasy.WinUIKernel.Share.Base;
using System.Windows.Input;

namespace BiliCopilot.UI.Controls.Player;

/// <summary>
/// 点赞按钮：短按点赞/弹出三连提示；长按蓄力时同步驱动点赞、投币、收藏三个按钮的圆形进度条，
/// 蓄满后松开立即触发三连并让三个按钮同时播放 Bubble 气泡爆裂动画.
/// </summary>
public sealed partial class LikeButton : LayoutUserControlBase
{
    private const int HoldTriggerDelayMs = 180;
    private const int ChargeDurationMs = 1100;
    private const int ChargeStepMs = 20;

    private CancellationTokenSource? _tripleCts;
    private bool _isHolding;
    private bool _isCharging;
    private bool _chargeReady;
    private bool _suppressNextClick;
    private bool _pointerHandlersHooked;
    private CoinButton? _activeCoinSibling;
    private FavoriteButton? _activeFavSibling;

    public static readonly DependencyProperty IsLikedProperty =
        DependencyProperty.Register(nameof(IsLiked), typeof(bool), typeof(LikeButton), new PropertyMetadata(default, OnIsLikedChanged));

    public static readonly DependencyProperty TipProperty =
        DependencyProperty.Register(nameof(Tip), typeof(string), typeof(LikeButton), new PropertyMetadata(default));

    public static readonly DependencyProperty CommandProperty =
        DependencyProperty.Register(nameof(Command), typeof(ICommand), typeof(LikeButton), new PropertyMetadata(default));

    public static readonly DependencyProperty TripleCommandProperty =
        DependencyProperty.Register(nameof(TripleCommand), typeof(ICommand), typeof(LikeButton), new PropertyMetadata(default));

    public LikeButton()
    {
        InitializeComponent();
        Loaded += (_, _) => EnsurePointerHandlers();
    }

    public bool IsLiked
    {
        get => (bool)GetValue(IsLikedProperty);
        set => SetValue(IsLikedProperty, value);
    }

    public string Tip
    {
        get => (string)GetValue(TipProperty);
        set => SetValue(TipProperty, value);
    }

    public ICommand Command
    {
        get => (ICommand)GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    public ICommand TripleCommand
    {
        get => (ICommand)GetValue(TripleCommandProperty);
        set => SetValue(TripleCommandProperty, value);
    }

    protected override void OnControlUnloaded()
    {
        CancelAllTripleEffects();
        base.OnControlUnloaded();
    }

    private void EnsurePointerHandlers()
    {
        if (_pointerHandlersHooked)
        {
            return;
        }

        _pointerHandlersHooked = true;
        // ToggleButton 内部会标记 PointerPressed/Released 为 Handled，必须使用 handledEventsToo: true 才能稳定捕获长按蓄力.
        Btn.AddHandler(PointerPressedEvent, new PointerEventHandler(OnBtnPointerPressed), true);
        Btn.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnBtnPointerReleased), true);
        Btn.AddHandler(PointerCanceledEvent, new PointerEventHandler(OnBtnPointerCanceled), true);
        Btn.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnBtnPointerCaptureLost), true);
    }

    private static void OnIsLikedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LikeButton self && e.NewValue is false && !self._isCharging)
        {
            self.CancelAllTripleEffects();
        }
    }

    private void OnLikeButtonClick(object sender, RoutedEventArgs e)
    {
        if (_suppressNextClick)
        {
            _suppressNextClick = false;
            Btn.IsChecked = IsLiked;
            return;
        }

        Command?.Execute(null);
        if (!IsLiked)
        {
            TripleTip.IsOpen = true;
        }
    }

    private async void OnTripleButtonClick(TeachingTip sender, object args)
    {
        TripleTip.IsOpen = false;
        await PlaySweepThenBurstAllAsync();
    }

    private async void OnBtnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(Btn).Properties.IsLeftButtonPressed
            && e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse)
        {
            return;
        }

        CancelAllTripleEffects();
        _isHolding = true;
        _isCharging = false;
        _chargeReady = false;
        _suppressNextClick = false;

        var cts = new CancellationTokenSource();
        _tripleCts = cts;

        try
        {
            await Task.Delay(HoldTriggerDelayMs, cts.Token);
            if (!_isHolding || cts.IsCancellationRequested)
            {
                return;
            }

            TripleTip.IsOpen = false;
            _isCharging = true;
            _suppressNextClick = true;

            var (coin, fav) = FindSiblingButtons();
            _activeCoinSibling = coin;
            _activeFavSibling = fav;

            TripleOverlay.BeginCharge(Btn);
            coin?.BeginTripleCharge();
            fav?.BeginTripleCharge();

            var steps = Math.Max(1, ChargeDurationMs / ChargeStepMs);
            for (var i = 1; i <= steps; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                var t = i / (double)steps;
                // 前慢后快略带阻尼的蓄力曲线，三个圆环同步推进.
                var eased = t * t * (3d - (2d * t));
                TripleOverlay.SetChargeProgress(eased);
                coin?.SetTripleChargeProgress(eased);
                fav?.SetTripleChargeProgress(eased);
                await Task.Delay(ChargeStepMs, cts.Token);
            }

            cts.Token.ThrowIfCancellationRequested();
            _chargeReady = true;
            TripleOverlay.MarkChargeReady();
            coin?.MarkTripleChargeReady();
            fav?.MarkTripleChargeReady();
        }
        catch (OperationCanceledException)
        {
            // 短按松开或取消时直接安静退出.
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "长按蓄力三连动画失败");
            CancelAllTripleEffects();
        }
    }

    private async void OnBtnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isHolding)
        {
            return;
        }

        _isHolding = false;
        var wasCharging = _isCharging;
        var ready = _chargeReady;
        var coin = _activeCoinSibling;
        var fav = _activeFavSibling;

        if (!wasCharging)
        {
            // 短按：取消蓄力等待任务，让普通 Click 逻辑正常执行.
            CancelPendingCtsOnly();
            return;
        }

        if (!ready)
        {
            // 未蓄满提前松手：取消三个圆环的蓄力动画，也不触发点赞或三连.
            CancelAllTripleEffects();
            return;
        }

        // 已蓄满松手：先触发一键三连命令，再让三个按钮同时爆发 bubble 气泡动画.
        _isCharging = false;
        _chargeReady = false;
        CancelPendingCtsOnly();

        var burstCts = new CancellationTokenSource();
        _tripleCts = burstCts;

        try
        {
            TripleCommand?.Execute(null);
            await PlayBurstOnAllAsync(coin, fav, burstCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_tripleCts, burstCts))
            {
                _tripleCts = null;
                _activeCoinSibling = null;
                _activeFavSibling = null;
            }

            burstCts.Dispose();
        }
    }

    private void OnBtnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_isHolding || _isCharging || _chargeReady)
        {
            CancelAllTripleEffects();
        }
    }

    private async void OnBtnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_isHolding)
        {
            return;
        }

        if (!_chargeReady)
        {
            CancelAllTripleEffects();
            return;
        }

        // WinUI 3 ToggleButton 在松开鼠标左键时会先触发 PointerCaptureLost 再触发 PointerReleased，
        // 若立刻 CancelAllTripleEffects 会导致蓄满松手永远无法触发三连与气泡爆裂；
        // 这里延迟一小段窗口等待 PointerReleased 接管，仅在真正失焦（如 Alt+Tab）未松手时复位。
        await Task.Delay(120);
        if (_isHolding && _chargeReady)
        {
            CancelAllTripleEffects();
        }
    }

    private async Task PlaySweepThenBurstAllAsync()
    {
        CancelAllTripleEffects();
        var cts = new CancellationTokenSource();
        _tripleCts = cts;
        _isCharging = true;

        var (coin, fav) = FindSiblingButtons();
        _activeCoinSibling = coin;
        _activeFavSibling = fav;

        try
        {
            TripleOverlay.BeginCharge(Btn);
            coin?.BeginTripleCharge();
            fav?.BeginTripleCharge();

            const int steps = 16;
            for (var i = 1; i <= steps; i++)
            {
                var t = i / (double)steps;
                var eased = 1d - Math.Pow(1d - t, 3d);
                TripleOverlay.SetChargeProgress(eased);
                coin?.SetTripleChargeProgress(eased);
                fav?.SetTripleChargeProgress(eased);
                await Task.Delay(26, cts.Token);
            }

            _isCharging = false;
            await PlayBurstOnAllAsync(coin, fav, cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "一键三连同步气泡动画执行失败");
        }
        finally
        {
            if (ReferenceEquals(_tripleCts, cts))
            {
                _tripleCts = null;
                _isCharging = false;
                _activeCoinSibling = null;
                _activeFavSibling = null;
                TripleOverlay.ResetVisuals(Btn);
                coin?.CancelTripleCharge();
                fav?.CancelTripleCharge();
            }

            cts.Dispose();
        }
    }

    private Task PlayBurstOnAllAsync(CoinButton? coin, FavoriteButton? fav, CancellationToken ct)
    {
        var tasks = new List<Task>(3)
        {
            TripleOverlay.PlayBubbleBurstAsync(Btn, ct),
        };
        if (coin is not null)
        {
            tasks.Add(coin.PlayTripleBubbleAsync(ct));
        }

        if (fav is not null)
        {
            tasks.Add(fav.PlayTripleBubbleAsync(ct));
        }

        return Task.WhenAll(tasks);
    }

    private (CoinButton? Coin, FavoriteButton? Favorite) FindSiblingButtons()
    {
        var parent = VisualTreeHelper.GetParent(this);
        if (parent is not FrameworkElement)
        {
            return (null, null);
        }

        CoinButton? coin = null;
        FavoriteButton? fav = null;
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is CoinButton c)
            {
                coin = c;
            }
            else if (child is FavoriteButton f)
            {
                fav = f;
            }
        }

        return (coin, fav);
    }

    private void CancelPendingCtsOnly()
    {
        var cts = _tripleCts;
        _tripleCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
            }
        }
    }

    private void CancelAllTripleEffects()
    {
        _isHolding = false;
        _isCharging = false;
        _chargeReady = false;
        CancelPendingCtsOnly();

        TripleOverlay?.ResetVisuals(Btn);
        _activeCoinSibling?.CancelTripleCharge();
        _activeFavSibling?.CancelTripleCharge();
        _activeCoinSibling = null;
        _activeFavSibling = null;
    }
}
