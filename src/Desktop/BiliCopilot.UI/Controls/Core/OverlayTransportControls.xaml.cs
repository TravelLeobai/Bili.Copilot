// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using Richasy.MpvKernel.Core.Enums;

namespace BiliCopilot.UI.Controls.Core;

public sealed partial class OverlayTransportControls : PlayerControlBase
{
    public static readonly DependencyProperty LeftElementProperty =
        DependencyProperty.Register(nameof(LeftElement), typeof(object), typeof(OverlayTransportControls), new PropertyMetadata(default));

    public static readonly DependencyProperty ProgressBarVisibleProperty =
        DependencyProperty.Register(nameof(ProgressBarVisible), typeof(bool), typeof(OverlayTransportControls), new PropertyMetadata(true));

    public static readonly DependencyProperty IsSkipButtonsVisibleProperty =
        DependencyProperty.Register(nameof(IsSkipButtonsVisible), typeof(bool), typeof(OverlayTransportControls), new PropertyMetadata(true));

    private readonly List<double> _speedChangeList = [];
    private readonly List<double> _progressChangeList = [];
    private readonly DispatcherTimer _speedChangeTimer;
    private readonly DispatcherTimer _progressChangeTimer;
    private bool _isFirstChangeVolume = true;

    public OverlayTransportControls()
    {
        InitializeComponent();
        _speedChangeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.5) };
        _progressChangeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.5) };
        _speedChangeTimer.Tick += OnSpeedChangeTick;
        _progressChangeTimer.Tick += OnProgressChangeTick;
    }

    public object LeftElement
    {
        get => (object)GetValue(LeftElementProperty);
        set => SetValue(LeftElementProperty, value);
    }

    public bool ProgressBarVisible
    {
        get => (bool)GetValue(ProgressBarVisibleProperty);
        set => SetValue(ProgressBarVisibleProperty, value);
    }

    public bool IsSkipButtonsVisible
    {
        get => (bool)GetValue(IsSkipButtonsVisibleProperty);
        set => SetValue(IsSkipButtonsVisibleProperty, value);
    }

    protected override void OnControlLoaded()
    {
        // 两个计时器在构造函数里挂 Tick、在 OnControlUnloaded 里摘掉；重挂会再调一次本方法，
        // 不在这里接回来，「调速提示 / 进度提示」就再也不会消失。先 -= 再 += 保证幂等.
        _speedChangeTimer.Tick -= OnSpeedChangeTick;
        _speedChangeTimer.Tick += OnSpeedChangeTick;
        _progressChangeTimer.Tick -= OnProgressChangeTick;
        _progressChangeTimer.Tick += OnProgressChangeTick;

        // 进度事件同理：挂在 OnViewModelChanged、摘在 Unloaded，重挂后要接回来.
        if (ViewModel is not null)
        {
            ViewModel.ProgressChanged -= OnViewModelProgressChanged;
            ViewModel.ProgressChanged += OnViewModelProgressChanged;
        }

        BalanceLeftRightWidth();
        ApplyUiFonts();
        BiliCopilot.UI.Services.UiFontService.FontChanged -= OnUiFontChanged;
        BiliCopilot.UI.Services.UiFontService.FontChanged += OnUiFontChanged;
    }

    private void OnUiFontChanged(object? sender, EventArgs e)
    {
        if (DispatcherQueue is { } dispatcher && !dispatcher.HasThreadAccess)
        {
            dispatcher.TryEnqueue(ApplyUiFonts);
            return;
        }

        ApplyUiFonts();
    }

    private void ApplyUiFonts()
    {
        var smallFont = new Microsoft.UI.Xaml.Media.FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString());
        if (PositionTimeBlock is not null)
        {
            PositionTimeBlock.FontFamily = smallFont;
        }

        if (PreviewPositionTimeBlock is not null)
        {
            PreviewPositionTimeBlock.FontFamily = smallFont;
        }

        if (ChangingTimeBlock is not null)
        {
            ChangingTimeBlock.FontFamily = smallFont;
        }

        if (DurationTimeBlock is not null)
        {
            DurationTimeBlock.FontFamily = smallFont;
        }
    }

    protected override void OnViewModelChanged(PlayerViewModel? oldValue, PlayerViewModel? newValue)
    {
        if (oldValue != null)
        {
            oldValue.ProgressChanged -= OnViewModelProgressChanged;
        }

        if (newValue != null)
        {
            newValue.ProgressChanged += OnViewModelProgressChanged;
        }
    }

    protected override void OnControlUnloaded()
    {
        _speedChangeTimer?.Stop();
        _progressChangeTimer?.Stop();

        if (_speedChangeTimer != null)
        {
            _speedChangeTimer.Tick -= OnSpeedChangeTick;
        }

        if (_progressChangeTimer != null)
        {
            _progressChangeTimer.Tick -= OnProgressChangeTick;
        }

        ViewModel.ProgressChanged -= OnViewModelProgressChanged;
        BiliCopilot.UI.Services.UiFontService.FontChanged -= OnUiFontChanged;
        SubtitleRepeater?.ItemsSource = null;
    }

#pragma warning disable CA1822
    private FluentIcons.Common.Symbol GetPlayPauseSymbol(MpvPlayerState state)
        => state == MpvPlayerState.Playing ? FluentIcons.Common.Symbol.Pause : FluentIcons.Common.Symbol.Play;

    private FluentIcons.Common.Symbol GetCompactOverlaySymbol(bool isCompactOverlay)
        => isCompactOverlay ? FluentIcons.Common.Symbol.ContractDownLeft : FluentIcons.Common.Symbol.ContractUpRight;

    private FluentIcons.Common.Symbol GetFullScreenSymbol(bool isFullScreen)
        => isFullScreen ? FluentIcons.Common.Symbol.FullScreenMinimize : FluentIcons.Common.Symbol.FullScreenMaximize;

    private bool IsPlayPauseEnabled(MpvPlayerState state)
        => state is MpvPlayerState.Playing or MpvPlayerState.Paused or MpvPlayerState.End;

    private string GetPlayPauseTip(bool isPlaying)
        => isPlaying ? ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.Pause) : ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.Play);

    private string GetMuteTip(bool isMute)
        => ResourceToolkit.GetLocalizedString(isMute ? Models.Constants.StringNames.Unmute : Models.Constants.StringNames.Mute);

    private string GetTimeText(double seconds)
        => TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss");

    private string GetSpeedText(double speed)
        => $"{ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.PlaybackRate)}: {Math.Round(speed, 2)}x";

    private string GetCompactOverlayTip(bool isCompactOverlay)
        => isCompactOverlay ? ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.ExitCompactOverlay) : ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.EnterCompactOverlay);

    private string GetFullScreenTip(bool isFullScreen)
        => isFullScreen ? ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.ExitFullScreen) : ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.EnterFullScreen);

    private void OnViewModelProgressChanged(object? sender, double e)
    {
        if (_progressChangeList.Count > 0)
        {
            return;
        }

        if (ProgressSlider.Maximum != ViewModel.Player.Duration)
        {
            ProgressSlider.Maximum = ViewModel.Player.Duration;
        }

        if (ProgressSlider.Value != e && !double.IsNaN(e) && !double.IsInfinity(e))
        {
            ProgressSlider.Value = e;
        }
    }

    private async void OnPlayPauseButtonClick(object sender, RoutedEventArgs e)
    {
        // t94：一律走 ViewModel 的守卫包装。控件层的 async void 回调（含下面的
        // DispatcherTimer 回声与点击）可能在播放器 ViewModel 已经 Dispose、mpv 句柄
        // 已经销毁之后才跑到这里 —— 直接摸 Client 就是给线程池闭包递一个悬空句柄
        // （t81 21:42 的 MpvNative.SetProperty ← SetCurrentPositionAsync 就是这么撞的）。
        if (ViewModel.Player.PlaybackState is MpvPlayerState.Playing)
        {
            await ViewModel.PauseClientAsync();
        }
        else if (ViewModel.Player.PlaybackState is MpvPlayerState.Paused)
        {
            await ViewModel.ResumeClientAsync();
        }
        else if (ViewModel.Player.PlaybackState is MpvPlayerState.End)
        {
            await ViewModel.ReplayClientAsync();
        }
    }

    private void OnProgressValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        var v = e.NewValue;

        // 这个事件会在控件刚造出来、ViewModel/Player 还没挂上的时候先来一次
        // （2026-11-24 04:06 真崩过：NullReferenceException 就是这一行的 ViewModel.Player）.
        if (ViewModel?.Player is not { } player)
        {
            return;
        }

        if (ProgressSlider.Maximum != player.Duration || !player.IsPlaybackInitialized)
        {
            return;
        }

        if (Math.Abs(v - player.Position) < 1.5)
        {
            return;
        }

        ChangingTimeBlock.Text = GetTimeText(v);
        ChangingTimeBlock.Visibility = Visibility.Visible;
        CommonPositionContainer.Visibility = Visibility.Collapsed;
        _progressChangeList.Add(v);
        _progressChangeTimer.Stop();
        _progressChangeTimer.Start();
    }

    private async void OnVolumeValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        var newValue = e.NewValue;
        if (ViewModel?.Client is null || ViewModel.Player?.IsPlaybackInitialized != true)
        {
            return;
        }

        if (_isFirstChangeVolume && (ViewModel.Player.Volume > 100 && newValue == 100))
        {
            await Task.Delay(400);
            ViewModel.Player.RaisePropertyChanged(nameof(ViewModel.Player.Volume));
            _isFirstChangeVolume = false;
            return;
        }

        if (Math.Abs(newValue - ViewModel.Player.Volume) < 1)
        {
            return;
        }

        await ViewModel.ChangeVolumeAsync(newValue);
    }

    private void OnSpeedValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        var newValue = e.NewValue;
        CheckSpeedButtonState();
        if (ViewModel?.Client is null || ViewModel.Player?.IsPlaybackInitialized != true)
        {
            return;
        }

        if (Math.Abs(newValue - ViewModel.Player.PlaybackRate) < 0.03)
        {
            return;
        }

        _speedChangeList.Add(newValue);
        _speedChangeTimer.Stop();
        _speedChangeTimer.Start();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 用窗口宽度决定显隐状态：面板打开后控件自身变窄，
        // 若按控件宽度算会掉进 Medium/Narrow，右半边按钮和进度条就被收掉了.
        var width = XamlRoot?.Size.Width ?? e.NewSize.Width;
        var miniWidth = ViewModel.IsDanmakuControlVisible ? 900 : 760;
        if (width < miniWidth)
        {
            VisualStateManager.GoToState(this, nameof(NarrowState), false);
        }
        else if (width < 1100)
        {
            VisualStateManager.GoToState(this, nameof(MediumState), false);
        }
        else if (width < 1280)
        {
            VisualStateManager.GoToState(this, nameof(BelowWideState), false);
        }
        else
        {
            VisualStateManager.GoToState(this, nameof(WideState), false);
        }

        BalanceLeftRightWidth();
    }

    private void BalanceLeftRightWidth()
    {
        var width = Math.Min(LeftHolderGrid.ActualWidth, RightPanel.ActualWidth);
        if (width == 0 && RightPanel.ActualWidth > 0)
        {
            width = RightPanel.ActualWidth;
        }

        if (width < 300 && LeftHolderGrid.ActualWidth > 300)
        {
            width = 300;
        }

        LeftPresenter.Width = width;
    }

    private async void OnSpeedChangeTick(object? sender, object e)
    {
        var lastSpeed = _speedChangeList.LastOrDefault();
        _speedChangeList.Clear();
        if (Math.Abs(lastSpeed - ViewModel.Player.PlaybackRate) > 0.1)
        {
            await ViewModel.SetSpeedClientAsync(lastSpeed);
            CheckSpeedButtonState();
        }

        _speedChangeList.Clear();
        _speedChangeTimer.Stop();
    }

    private async void OnProgressChangeTick(object? sender, object e)
    {
        var lastProgress = _progressChangeList.LastOrDefault();
        _progressChangeList.Clear();
        if (Math.Abs(lastProgress - ViewModel.Player.Position) >= 1.5)
        {
            if (ViewModel.IsNextTipShown)
            {
                ViewModel.HideNextTipCommand.Execute(default);
            }

            if (ViewModel.Player.PlaybackState is MpvPlayerState.End)
            {
                await ViewModel.ReplayClientAsync(lastProgress);
            }
            else
            {
                // 这一处是 t81 崩溃调用点之一（MpvNative.SetProperty ← SetCurrentPositionAsync）：
                // 拖动进度条的 0.5 秒去抖计时器比播放器窗口活得久，关窗后仍可能跑到这里。
                await ViewModel.SeekClientAsync(lastProgress);
            }
        }

        _progressChangeList.Clear();
        _progressChangeTimer.Stop();
        ChangingTimeBlock.Text = string.Empty;
        ChangingTimeBlock.Visibility = Visibility.Collapsed;
        CommonPositionContainer.Visibility = Visibility.Visible;
    }

    private void OnSubtitleFlyoutOpened(object sender, object e)
    {
        ViewModel.IsPopupVisible = true;
    }

    private void OnDisplayFlyoutClosed(object sender, object e)
    {
        ViewModel.IsPopupVisible = false;
        ViewModel.Danmaku.ResetStyle();
    }

    private void OnRightPanelSizeChanged(object sender, SizeChangedEventArgs e)
        => BalanceLeftRightWidth();

    private async void CheckSpeedButtonState()
    {
        if (ViewModel is null)
        {
            return;
        }

        await Task.Delay(300);
        var speed = ViewModel.Player?.PlaybackRate ?? 0;
        HalfSpeedButton.IsChecked = false;
        DefaultSpeedButton.IsChecked = false;
        OneTwoFiveSpeedButton.IsChecked = false;
        OneHalfSpeedButton.IsChecked = false;
        DoubleSpeedButton.IsChecked = false;
        TripleSpeedButton.IsChecked = false;
        if (Math.Abs(speed - 0.5) < 0.01)
        {
            HalfSpeedButton.IsChecked = true;
        }
        else if (Math.Abs(speed - 1) < 0.01)
        {
            DefaultSpeedButton.IsChecked = true;
        }
        else if (Math.Abs(speed - 1.25) < 0.01)
        {
            OneTwoFiveSpeedButton.IsChecked = true;
        }
        else if (Math.Abs(speed - 1.5) < 0.01)
        {
            OneHalfSpeedButton.IsChecked = true;
        }
        else if (Math.Abs(speed - 2) < 0.01)
        {
            DoubleSpeedButton.IsChecked = true;
        }
        else if (Math.Abs(speed - 3) < 0.01)
        {
            TripleSpeedButton.IsChecked = true;
        }
    }

    private async void OnQuickSpeedButtonClick(object sender, RoutedEventArgs e)
    {
        var speed = Convert.ToDouble((sender as FrameworkElement)?.Tag);
        _speedChangeList.Clear();
        _speedChangeTimer.Stop();
        if (Math.Abs(speed - ViewModel.Player.PlaybackRate) > 0.1)
        {
            await ViewModel.SetSpeedClientAsync(speed);
        }
        else
        {
            CheckSpeedButtonState();
        }
    }

    private void OnFlyoutClosed(object sender, object e)
    {
        ViewModel.IsPopupVisible = false;
    }

    private void OnDisplayFlyoutOpened(object sender, object e)
    {
        ViewModel.IsPopupVisible = true;
    }

    private void OnDanmakuOptionsButtonClick(object sender, RoutedEventArgs e)
    {
        ViewModel.IsDanmakuOptionsVisible = !ViewModel.IsDanmakuOptionsVisible;
    }

    private void OnDanmakuOptionsClosed(TeachingTip sender, TeachingTipClosedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (ViewModel.Window?.IsClosed != false)
            {
                return;
            }

            ViewModel.Danmaku.ResetStyle();
        });
    }
#pragma warning restore CA1822
    /// <summary>
    /// 直播进度条：0~1 的比例，1 表示最新.
    /// </summary>
    private async void OnLiveProgressValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!ViewModel.IsLive)
        {
            return;
        }

        var ratio = e.NewValue;
        if (Math.Abs(ratio - ViewModel.LiveEdgeRatio) < 0.002)
        {
            return;
        }

        await ViewModel.SeekLiveRatioAsync(ratio);
    }
    /// <summary>
    /// 落后直播时红点更亮，实时时淡一点.
    /// </summary>
    internal static double GetLiveDotOpacity(bool isBehind) => isBehind ? 1d : 0.45d;
    /// <summary>
    /// 视频播放用的那组弹幕控件（弹 + 弹幕显示设置）：
    /// 直播有自己的那颗"弹"，这里必须收起来，否则宽窗口下底栏会出现两颗"弹".
    /// </summary>
    /// <param name="danmakuVisible">VM 判断的可见性.</param>
    /// <param name="isLive">是否直播.</param>
    /// <returns>可见性.</returns>
    public static Visibility GetVodDanmakuVisibility(bool danmakuVisible, bool isLive)
        => danmakuVisible && !isLive ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 只在直播时显示（视频播放界面不受影响）.
    /// </summary>
    /// <param name="isLive">是否直播.</param>
    /// <returns>可见性.</returns>
    public static Visibility GetLiveOnly(bool isLive)
        => isLive ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 直播时需要隐藏的控件（倍速对直播没意义）.
    /// </summary>
    /// <param name="isLive">是否直播.</param>
    /// <returns>可见性.</returns>
    public static Visibility GetLiveHidden(bool isLive)
        => isLive ? Visibility.Collapsed : Visibility.Visible;
}



