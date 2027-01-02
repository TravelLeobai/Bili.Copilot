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
                        var pos = e.GetCurrentPoint(this).Position;
                        _lastMenuAnchor = this;
                        _lastMenuPosition = pos;
                        flyout.ShowAt(this, new FlyoutShowOptions
                        {
                            Position = pos,
                            // 鼠标右键：菜单左上角贴着指针右下展开；窗口边缘由 Flyout 的边界约束自动翻转/夹回.
                            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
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
}
