// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace BiliCopilot.UI.Controls.Core;

public sealed partial class PlayerInteractivePanel : PlayerControlBase
{
    private readonly DispatcherQueueTimer _tapTimer;
    private readonly DispatcherQueueTimer _holdTimer;
    private readonly DispatcherQueueTimer _tempControlTimer;
    private Point _startPoint;
    private InteractiveArea _interactiveArea;
    private double _totalDeltaX;
    private int _tapCount;
    private bool _isManipulating;
    private bool _isTouch;
    private bool _isLeftButton;
    private bool _isRightButton;
    private bool _isHolding;

    public PlayerInteractivePanel()
    {
        InitializeComponent();
        _tapTimer = DispatcherQueue.CreateTimer();
        _tapTimer.Interval = TimeSpan.FromMilliseconds(200);
        _tapTimer.Tick += OnTapTimerTick;
        _holdTimer = DispatcherQueue.CreateTimer();
        _holdTimer.Interval = TimeSpan.FromMilliseconds(500);
        _holdTimer.Tick += OnHoldTimerTick;
        _tempControlTimer = DispatcherQueue.CreateTimer();
        _tempControlTimer.Interval = TimeSpan.FromMilliseconds(500);
        _tempControlTimer.Tick += OnTempControlTimerTick;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
    }

    internal static string GetPanscanText(bool usingPanscan)
        => usingPanscan ? ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.CancelCutBlackArea) : ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.CutBlackArea);

    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        var distance = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (!AppToolkit.IsShiftPressed() && !AppToolkit.IsCtrlPressed() && !AppToolkit.IsAltPressed())
        {
            if (ViewModel?.Client is not null)
            {
                if (distance > 0)
                {
                    ViewModel.IncreaseVolumeCommand.Execute(default);
                }
                else if (distance < 0)
                {
                    ViewModel.DecreaseVolumeCommand.Execute(default);
                }
            }
        }
        else if (AppToolkit.IsOnlyCtrlPressed())
        {
            if (ViewModel?.Client is not null)
            {
                if (distance > 0)
                {
                    ViewModel.IncreaseSpeedCommand.Execute(default);
                }
                else if (distance < 0)
                {
                    ViewModel.DecreaseSpeedCommand.Execute(default);
                }
            }
        }
    }

    /// <inheritdoc/>
    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        CheckPointerType(e);
        _isLeftButton = e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
                        point.Properties.IsLeftButtonPressed;
        _isRightButton = e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
                         point.Properties.IsRightButtonPressed;
        _startPoint = point.Position;
        var width = ActualWidth;
        var sideWidth = Math.Max(80, width / 5d);

        if (point.Position.X > width - sideWidth)
        {
            _interactiveArea = InteractiveArea.Aside;
        }
        else
        {
            _interactiveArea = InteractiveArea.Main;
        }

        _isHolding = false;
        if (!_isRightButton)
        {
            _holdTimer.Start();
        }

        CapturePointer(e.Pointer);
        e.Handled = true;
    }

    protected override void OnControlLoaded()
        => _tempControlTimer.Start();

    protected override void OnControlUnloaded()
        => CleanupInteractionState();

    /// <inheritdoc/>
    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        if (PointerCaptures?.Any(p => p.PointerId == e.Pointer.PointerId) != true)
        {
            return;
        }

        CheckPointerType(e);
        var currentPoint = e.GetCurrentPoint(this);
        var deltaX = currentPoint.Position.X - _startPoint.X;
        var deltaY = currentPoint.Position.Y - _startPoint.Y;

        if (!_isManipulating && (Math.Abs(deltaX) > 5 || Math.Abs(deltaY) > 5))
        {
            _isManipulating = true;
            _tapTimer.Stop();
            _holdTimer.Stop();
            _tapCount = 0;
        }

        if (_isManipulating)
        {
            _totalDeltaX += deltaX;
            HandleManipulationUpdate(deltaX, deltaY);
            _startPoint = currentPoint.Position;
        }

        e.Handled = true;
    }

    /// <inheritdoc/>
    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        if (PointerCaptures?.Any(p => p.PointerId == e.Pointer.PointerId) != true)
        {
            return;
        }

        CheckPointerType(e);
        var currentPoint = e.GetCurrentPoint(this);
        var deltaX = currentPoint.Position.X - _startPoint.X;
        var deltaY = currentPoint.Position.Y - _startPoint.Y;

        _holdTimer.Stop();

        if (_isHolding)
        {
            ViewModel?.RestoreSpeedCommand?.Execute(default);
            _isHolding = false;
        }
        else if (!_isManipulating)
        {
            _tapCount++;
            if (_tapCount == 1)
            {
                _tapTimer.Start();
            }
        }
        else
        {
            HandleManipulationCompleted();
        }

        if (_isRightButton)
        {
            _isRightButton = false;

            // 右键菜单只在「播放器确实可用」时弹：
            // 设备丢失/换源重建期间 mpv client 可能已经作废，这时弹菜单会把交互继续往下带
            // （菜单项里有点播相关命令），而 mpv 侧此时仍在线程池里跑 PlayAsync，
            // 一旦句柄作废就是原生 c0000005（事件日志 1026）。宁可这次不弹.
            var canShowMenu = CanShowContextMenu();

            if (canShowMenu)
            {
                try
                {
                    var flyout = FlyoutBase.GetAttachedFlyout(this);
                    if (flyout is not null)
                    {
                        flyout.ShowAt(this, new FlyoutShowOptions
                        {
                            Position = e.GetCurrentPoint(this).Position,
                        });
                    }
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "播放器右键菜单弹出失败（已忽略，不影响播放）");
                }
            }
            else
            {
                Serilog.Log.Information(
                    "播放器右键菜单跳过：连接中={Connecting} 已初始化={Initialized} client已释放={Disposed}",
                    ViewModel?.IsConnecting,
                    ViewModel?.Player?.IsPlaybackInitialized,
                    ViewModel?.Client?.IsDisposed);
            }
        }

        ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    /// <summary>
    /// 播放器菜单能不能弹（右键与顶栏设置按钮共用同一份守卫）：
    /// 连接中 / 播放尚未初始化 / mpv client 已释放时都不弹，避免菜单项拿到作废 client 撞原生 c0000005.
    /// </summary>
    /// <returns>能否弹出.</returns>
    private bool CanShowContextMenu()
    {
        var vm = ViewModel;
        return vm is not null
            && !vm.IsConnecting
            && vm.Player?.IsPlaybackInitialized == true
            && (vm.Player?.IsWebEngine == true || vm.Client?.IsDisposed != true);
    }

    private void OnTempControlTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (ViewModel == null)
        {
            return;
        }

        var now = DateTimeOffset.Now;
        if (ViewModel.IsVolumeChanging && now - ViewModel.LastVolumeChangingTime > TimeSpan.FromSeconds(2))
        {
            ViewModel.IsVolumeChanging = false;
        }

        if (ViewModel.IsProgressChanging && now - ViewModel.LastProgressChangingTime > TimeSpan.FromSeconds(2))
        {
            ViewModel.IsProgressChanging = false;
        }

        if (ViewModel.IsSpeedChanging && now - ViewModel.LastSpeedChangingTime > TimeSpan.FromSeconds(2))
        {
            ViewModel.IsSpeedChanging = false;
        }
    }

    private void OnHoldTimerTick(object sender, object e)
    {
        _holdTimer.Stop();
        _isHolding = true;
        ViewModel.IsTouching = _isTouch;
        ViewModel?.TripleSpeedCommand?.Execute(default);
    }

    private async void OnTapTimerTick(object? sender, object? e)
    {
        _tapTimer.Stop();
        if (ViewModel.Client is null)
        {
            return;
        }

        if (_tapCount == 2)
        {
            if (_isTouch)
            {
                var state = ViewModel.Player.PlaybackState;
                if (state == Richasy.MpvKernel.Core.Enums.MpvPlayerState.Playing)
                {
                    await ViewModel.PauseClientAsync("面板双击暂停");
                }
                else if (state == Richasy.MpvKernel.Core.Enums.MpvPlayerState.Paused)
                {
                    await ViewModel.ResumeClientAsync("面板双击继续");
                }
            }
            else if (_isLeftButton)
            {
                ViewModel.ToggleFullScreenCommand.Execute(default);
            }
        }
        else if (_tapCount == 1 && !ViewModel.IsEnd && (!ViewModel.IsControlsVisible || (_startPoint.Y >= 50 && ActualHeight - _startPoint.Y >= 150)))
        {
            if (_isTouch)
            {
                ViewModel.IsControlsVisible = !ViewModel.IsControlsVisible;
                ViewModel.IsTouchControlsVisible = !ViewModel.IsTouchControlsVisible;
            }
            else if (_isLeftButton)
            {
                ViewModel.PlayPauseCommand.Execute(default);
            }
        }

        _tapCount = 0;
    }

    private async void HandleManipulationUpdate(double deltaX, double deltaY)
    {
        switch (_interactiveArea)
        {
            case InteractiveArea.Main:
                {
                    if (Math.Abs(deltaX) > 2 && Math.Abs(deltaX) > Math.Abs(deltaY))
                    {
                        if (ViewModel.Player.PlaybackState == Richasy.MpvKernel.Core.Enums.MpvPlayerState.Playing)
                        {
                            await ViewModel.PauseClientAsync();
                        }

                        var newPos = GetNewPosition();
                        if (newPos != null)
                        {
                            DispatcherQueue.TryEnqueue(() =>
                            {
                                ViewModel.IsPreviewProgressChanging = true;
                                ViewModel.IsControlsVisible = true;
                                ViewModel.PreviewPosition = newPos.Value;
                            });
                        }
                    }
                }

                break;
            case InteractiveArea.Aside:
                {
                    if (Math.Abs(deltaY) > 5 && Math.Abs(deltaY) > Math.Abs(deltaX))
                    {
                        var volumeChange = -deltaY / 10;
                        DispatcherQueue.TryEnqueue(async () =>
                        {
                            var currentVolume = ViewModel.Player.Volume;
                            var newVolume = Math.Max(0, Math.Min(ViewModel.MaxVolume, currentVolume + volumeChange));
                            ViewModel.LastVolumeChangingTime = DateTimeOffset.Now;
                            ViewModel.IsVolumeChanging = true;
                            await ViewModel.SetVolumeClientAsync(newVolume);
                        });
                    }
                }

                break;
            default:
                break;
        }
    }

    private async void HandleManipulationCompleted()
    {
        if (_interactiveArea == InteractiveArea.Main && Math.Abs(_totalDeltaX) > 10)
        {
            var newPos = GetNewPosition();
            if (newPos.HasValue)
            {
                // 拖动跳转走收口：client 换代时这条宁可不下发，也不要拿旧句柄去 set_property.
                await ViewModel.SeekClientAsync(newPos.Value, "面板拖动跳转");
                await ViewModel.ResumeClientAsync("面板拖动后继续");
            }
        }

        _startPoint = new(0, 0);
        _totalDeltaX = 0;
        _interactiveArea = InteractiveArea.None;
        _isManipulating = false;
    }

    private double? GetNewPosition()
    {
        var state = ViewModel.Player.PlaybackState;
        var isValidState = state is Richasy.MpvKernel.Core.Enums.MpvPlayerState.Playing or Richasy.MpvKernel.Core.Enums.MpvPlayerState.Paused;
        if (isValidState)
        {
            var duration = ViewModel.Player.Duration;
            var currentPosition = ViewModel.Player.Position;
            var newPosition = currentPosition + (_totalDeltaX / ActualWidth / 2 * duration);
            if (newPosition < 0)
            {
                newPosition = 0;
            }
            else if (newPosition > duration)
            {
                newPosition = duration - 0.1;
            }

            return newPosition;
        }

        return default;
    }

    /// <summary>
    /// 清理所有交互状态，防止状态残留
    /// </summary>
    private void CleanupInteractionState()
    {
        // 停止所有计时器
        _holdTimer.Stop();
        _tapTimer.Stop();

        // 如果正在倍速播放，恢复正常速度
        if (_isHolding)
        {
            ViewModel?.IsTouching = false;
            ViewModel?.RestoreSpeedCommand?.Execute(default);
            _isHolding = false;
        }

        // 如果正在预览进度，取消预览
        if (ViewModel is not null && ViewModel.IsPreviewProgressChanging)
        {
            ViewModel.IsPreviewProgressChanging = false;
        }

        // 重置所有状态变量
        _tapCount = 0;
        _isManipulating = false;
        _isLeftButton = false;
        _isRightButton = false;
        _isTouch = false;
        _totalDeltaX = 0;
        _startPoint = new(0, 0);
        _interactiveArea = InteractiveArea.None;
    }

    private void CheckPointerType(PointerRoutedEventArgs e)
        => _isTouch = e.Pointer.PointerDeviceType is Microsoft.UI.Input.PointerDeviceType.Touch or Microsoft.UI.Input.PointerDeviceType.Pen;

    /// <summary>
    /// Interactive area types.
    /// </summary>
    internal enum InteractiveArea
    {
        /// <summary>
        /// None.
        /// </summary>
        None,

        /// <summary>
        /// Main area.
        /// </summary>
        Main,

        /// <summary>
        /// Side area.
        /// </summary>
        Aside,
    }

    private void OnFlyoutOpened(object sender, object e)
    {
        if (ViewModel is null)
        {
            return;
        }

        ViewModel.IsPopupVisible = true;
        var enabled = Services.CdnAccelerator.IsEnabled;
        var activeHost = Services.CdnAccelerator.ActiveHostDisplay;
        CdnToggleItem.Text = enabled ? "CDN 优选（已开启）" : "CDN 优选（已关闭）";
        CdnHostItem.Text = enabled
            ? $"当前节点：{(string.IsNullOrWhiteSpace(activeHost) ? "默认" : activeHost)}"
            : "CDN 替换已关闭";
        RefreshAiSkipMenu();
        NvidiaRtxHdrToggleItem.IsChecked = SettingsToolkit.ReadLocalSetting(SettingNames.NvidiaRtxHdrEnabled, false);
        foreach (var item in Anime4KItem.Items.OfType<RadioMenuFlyoutItem>())
        {
            var tag = item.Tag.ToString();
            if (Enum.TryParse<Anime4KMode>(tag, out var mode))
            {
                item.IsChecked = ViewModel.Anime4KMode == mode;
            }
        }

        foreach (var item in ArtCNNItem.Items.OfType<RadioMenuFlyoutItem>())
        {
            var tag = item.Tag.ToString();
            if (Enum.TryParse<ArtCNNMode>(tag, out var mode))
            {
                item.IsChecked = ViewModel.ArtCNNMode == mode;
            }
        }

        foreach (var item in NNEDI3Item.Items.OfType<RadioMenuFlyoutItem>())
        {
            var tag = item.Tag.ToString();
            if (Enum.TryParse<Nnedi3Mode>(tag, out var mode))
            {
                item.IsChecked = ViewModel.Nnedi3Mode == mode;
            }
        }

        foreach (var item in RavuItem.Items.OfType<RadioMenuFlyoutItem>())
        {
            var tag = item.Tag.ToString();
            if (Enum.TryParse<RavuMode>(tag, out var mode))
            {
                item.IsChecked = ViewModel.RavuMode == mode;
            }
        }

        foreach (var item in NvidiaVsrItem.Items.OfType<RadioMenuFlyoutItem>())
        {
            var tag = item.Tag.ToString();
            if (Enum.TryParse<VsrScale>(tag, out var mode))
            {
                item.IsChecked = ViewModel.VsrScale == mode;
            }
        }

        foreach (var item in FrameInterpolationItem.Items.OfType<RadioMenuFlyoutItem>())
        {
            var tag = item.Tag.ToString();
            if (Enum.TryParse<FrameInterpolationMode>(tag, out var mode))
            {
                item.IsChecked = ViewModel.FrameInterpolation == mode;
            }
        }

        foreach (var item in FrameInterpolationPreScaleItem.Items.OfType<RadioMenuFlyoutItem>())
        {
            var tag = item.Tag.ToString();
            if (int.TryParse(tag, out var height))
            {
                item.IsChecked = ViewModel.FrameInterpolationPreScale == height;
            }
        }

        UpdateFrameInterpolationGpuLabels();
        foreach (var item in FrameInterpolationGpuItem.Items.OfType<RadioMenuFlyoutItem>())
        {
            var tag = item.Tag.ToString();
            if (int.TryParse(tag, out var gpu))
            {
                item.IsChecked = ViewModel.FrameInterpolationGpu == gpu;
            }
        }

        foreach (var item in FrameInterpolationModelItem.Items.OfType<RadioMenuFlyoutItem>())
        {
            var tag = item.Tag.ToString();
            if (Enum.TryParse<FrameInterpolationModel>(tag, out var model))
            {
                item.IsChecked = ViewModel.FrameInterpolationModel == model;
            }
        }

        ApplyFrameInterpolationLimits();
        foreach (var item in FrameInterpolationFactorItem.Items.OfType<RadioMenuFlyoutItem>())
        {
            var tag = item.Tag.ToString();
            if (Enum.TryParse<FrameInterpolationFactor>(tag, out var factor))
            {
                item.IsChecked = ViewModel.FrameInterpolationFactor == factor;
            }
        }
    }

    private void OnRowBarButtonClick(object sender, EventArgs e)
    {
        ContextMenu.Hide();
    }

    private void OnFlyoutClosed(object sender, object e)
    {
        if (ViewModel is not null)
        {
            ViewModel.IsPopupVisible = false;
        }
    }

    private void OnMenuButtonClick(object sender, RoutedEventArgs e)
    {
        var btn = sender as FrameworkElement;
        var point = btn!.TransformToVisual(this).TransformPoint(new Point(0, 0));
        try
        {
            FlyoutBase.GetAttachedFlyout(this)?.ShowAt(this, new FlyoutShowOptions
            {
                Position = point,
                Placement = FlyoutPlacementMode.Right,
            });
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "播放器「更多」菜单弹出失败（已忽略）");
        }
    }

    /// <summary>「字幕设置」菜单项被点击（由播放器顶栏的设置按钮打开同一份菜单）.</summary>
    internal event EventHandler? SubtitleSettingsRequested;

    /// <summary>从顶栏设置按钮弹出与右键同一份播放器菜单（复用同一份 client-disposed 守卫）.</summary>
    /// <param name="anchor">锚点元素（设置按钮）.</param>
    internal void ShowContextMenuAt(FrameworkElement anchor)
    {
        if (!CanShowContextMenu())
        {
            Serilog.Log.Information(
                "播放器设置菜单跳过：连接中={Connecting} 已初始化={Initialized} client已释放={Disposed}",
                ViewModel?.IsConnecting,
                ViewModel?.Player?.IsPlaybackInitialized,
                ViewModel?.Client?.IsDisposed);
            return;
        }

        try
        {
            FlyoutBase.GetAttachedFlyout(this)?.ShowAt(anchor);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "播放器设置菜单弹出失败（已忽略）");
        }
    }

    private void OnSubtitleSettingClick(object sender, RoutedEventArgs e)
        => SubtitleSettingsRequested?.Invoke(this, EventArgs.Empty);

    private void OnAnime4KItemClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)!.Tag.ToString();
        if (Enum.TryParse<Anime4KMode>(tag, out var mode))
        {
            ViewModel.ChangeAnime4KModeCommand.Execute(mode);
        }
    }

    private void OnArtCNNItemClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)!.Tag.ToString();
        if (Enum.TryParse<ArtCNNMode>(tag, out var mode))
        {
            ViewModel.ChangeArtCNNModeCommand.Execute(mode);
        }
    }

    private void OnFrameInterpolationPreScaleItemClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)!.Tag.ToString();
        if (int.TryParse(tag, out var height))
        {
            ViewModel.ChangeFrameInterpolationPreScaleCommand.Execute(height);
        }
    }

    private void OnFrameInterpolationGpuItemClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)!.Tag.ToString();
        if (int.TryParse(tag, out var gpu))
        {
            ViewModel.ChangeFrameInterpolationGpuCommand.Execute(gpu);
        }
    }

    private void OnFrameInterpolationModelItemClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)!.Tag.ToString();
        if (Enum.TryParse<FrameInterpolationModel>(tag, out var model))
        {
            ViewModel.ChangeFrameInterpolationModelCommand.Execute(model);
        }
    }

    private void OnFrameInterpolationFactorItemClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)!.Tag.ToString();
        if (Enum.TryParse<FrameInterpolationFactor>(tag, out var factor))
        {
            ViewModel.ChangeFrameInterpolationFactorCommand.Execute(factor);
        }
    }

    private void OnFrameInterpolationItemClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)!.Tag.ToString();
        if (Enum.TryParse<FrameInterpolationMode>(tag, out var mode))
        {
            ViewModel.ChangeFrameInterpolationModeCommand.Execute(mode);
        }
    }

    private void OnNvidiaVsrItemClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)!.Tag.ToString();
        if (Enum.TryParse<VsrScale>(tag, out var mode))
        {
            ViewModel.ChangeNvidiaVsrModeCommand.Execute(mode);
        }
    }

    private void OnNNEDI3ItemClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)!.Tag.ToString();
        if (Enum.TryParse<Nnedi3Mode>(tag, out var mode))
        {
            ViewModel.ChangeNnedi3ModeCommand.Execute(mode);
        }
    }

    private void OnRavuItemClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)!.Tag.ToString();
        if (Enum.TryParse<RavuMode>(tag, out var mode))
        {
            ViewModel.ChangeRavuModeCommand.Execute(mode);
        }
    }
    /// <summary>
    /// 重载当前视频.
    /// </summary>
    private async void OnReloadPlayerClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.ReloadAsync();
        }
    }

    private void OnCdnToggleClick(object sender, RoutedEventArgs e)
    {
        Services.CdnAccelerator.SetEnabled(!Services.CdnAccelerator.IsEnabled);
        var enabled = Services.CdnAccelerator.IsEnabled;
        CdnToggleItem.Text = enabled ? "CDN 优选（已开启）" : "CDN 优选（已关闭）";
    }

    private void RefreshAiSkipMenu()
    {
        var aiEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AiAdEnabled, false);
        var audioEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.AudioAdEnabled, false);
        var endpoint = SettingsToolkit.ReadLocalSetting(SettingNames.AiAdEndpoint, string.Empty);
        var key = SettingsToolkit.ReadLocalSetting(SettingNames.AiAdKey, string.Empty);
        var configured = !string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(key);

        AiAdToggleItem.IsChecked = aiEnabled;
        AiAudioAdToggleItem.IsChecked = audioEnabled;
        AiAudioAdToggleItem.IsEnabled = aiEnabled;
        AiAdSkipSubItem.Text = aiEnabled ? "AI 跳过（已开启）" : "AI 跳过（已关闭）";
        AiAdInfoItem.Text = !configured
            ? "还没配 AI 接口，去设置里填地址和密钥"
            : aiEnabled
                ? $"模型 {SettingsToolkit.ReadLocalSetting(SettingNames.AiAdModel, "未填")} · {(audioEnabled ? "含音频" : "仅字幕")}"
                : "AI 识别已关闭";
    }

    private void OnAiAdToggleClick(object sender, RoutedEventArgs e)
    {
        var enabled = AiAdToggleItem.IsChecked;
        SettingsToolkit.WriteLocalSetting(SettingNames.AiAdEnabled, enabled);
        ViewModel?.RecordSessionLog(
            ViewModels.Core.PlayerViewModel.SessionCategoryAi,
            enabled ? "已在右键菜单开启 AI 识别广告" : "已在右键菜单关闭 AI 识别广告");
        RefreshAiSkipMenu();
    }

    private void OnAiAudioAdToggleClick(object sender, RoutedEventArgs e)
    {
        var enabled = AiAudioAdToggleItem.IsChecked;
        SettingsToolkit.WriteLocalSetting(SettingNames.AudioAdEnabled, enabled);
        ViewModel?.RecordSessionLog(
            ViewModels.Core.PlayerViewModel.SessionCategoryAi,
            enabled ? "已开启无字幕时分析音频" : "已关闭无字幕时分析音频");
        RefreshAiSkipMenu();
    }

    private async void OnNvidiaRtxHdrToggleClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.ApplyRtxHdrAsync(NvidiaRtxHdrToggleItem.IsChecked);
        }
    }

    private async void OnCdnSwitchClick(object sender, RoutedEventArgs e)
    {
        if (Services.CdnAccelerator.GetRankedHosts().Count == 0)
        {
            await Services.CdnPoolService.SyncAsync();
        }

        Services.CdnAccelerator.RotateHost();
    }

    /// <summary>
    /// 按当前视频的源帧率调整补帧菜单：60 帧源直接不显示入口，
    /// 30 帧源只留 2×，24/25 帧源才给 3×.
    /// </summary>
    private void ApplyFrameInterpolationLimits()
    {
        var fps = Services.VideoFrameRateProbe.ReadSourceFps();
        var allowed = Services.FrameInterpolationLimits.GetAllowedFactors(fps);

        FrameInterpolationItem.Visibility = Services.FrameInterpolationLimits.ShouldHideMenu(fps)
            ? Visibility.Collapsed
            : Visibility.Visible;

        // 源帧率拿不到时（首帧前）按「只给 2×」处理，避免菜单闪一下全可见再收回去.
        FrameInterpolationX2Item.Visibility = allowed.Contains(FrameInterpolationFactor.X2) ? Visibility.Visible : Visibility.Collapsed;
        FrameInterpolationX3Item.Visibility = allowed.Contains(FrameInterpolationFactor.X3) ? Visibility.Visible : Visibility.Collapsed;
        FrameInterpolationX4Item.Visibility = Visibility.Collapsed;

        if (fps > 0)
        {
            FrameInterpolationX2Item.Text = $"插一倍（×2，{fps:0.##}→{fps * 2:0.#}）";
            FrameInterpolationX3Item.Text = $"插两倍（×3，{fps:0.##}→{fps * 3:0.#}）";
        }
    }

    private void UpdateFrameInterpolationGpuLabels()
    {
        try
        {
            var gpus = Toolkits.AppToolkit.GetGpuNames();
            if (gpus is null || gpus.Count == 0)
            {
                return;
            }

            foreach (var item in FrameInterpolationGpuItem.Items.OfType<RadioMenuFlyoutItem>())
            {
                if (int.TryParse(item.Tag?.ToString(), out var index))
                {
                    if (index >= 0 && index < gpus.Count)
                    {
                        item.Text = $"设备 {index}：{gpus[index]}";
                        item.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        item.Visibility = Visibility.Collapsed;
                    }
                }
            }
        }
        catch
        {
            // 枚举失败时保留默认文案，不阻塞菜单展开.
        }
    }
}

