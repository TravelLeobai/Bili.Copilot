// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Input;
using Richasy.MpvKernel.Core.Enums;
using Richasy.WinUIKernel.Share.Base;
using Richasy.WinUIKernel.Share.Toolkits;
using System.ComponentModel;

namespace BiliCopilot.UI.Controls.Core;

public sealed partial class PlayerOverlay : PlayerControlBase
{
    private const int MediaTransportControlsHeight = 160;
    private const int HeaderBarHeight = 70;
    private readonly DispatcherQueueTimer _controlTimer;
    private readonly DispatcherQueueTimer _cursorTimer;
    private bool _isTouch;
    private bool _isInTransportControls;
    private bool _isInTitleBar;
    private Point _lastPointerPosition;
    private bool _isDraggingStatistics;
    private Point _statisticsDragStart;
    private Point _statisticsOffsetStart;

    /// <summary>挂载探针只报一次：重挂会再走一次 OnControlLoaded，不能把首帧数字刷掉.</summary>
    private bool _mountProbesReported;

    /// <summary>t161：跳过日志浮层当前挂的 ViewModel（换 ViewModel 才重挂 Reactor 组件）.</summary>
    private BiliCopilot.UI.ViewModels.Core.PlayerViewModel? _adSkipLogViewModel;

    /// <summary>t166：跳过提示按钮当前挂的 ViewModel.</summary>
    private BiliCopilot.UI.ViewModels.Core.PlayerViewModel? _skipPromptViewModel;

    public PlayerOverlay()
    {
        InitializeComponent();
        _controlTimer = DispatcherQueue.CreateTimer();
        _controlTimer.Interval = TimeSpan.FromMilliseconds(1500);
        _controlTimer.Tick += OnControlTimerTick;
        _cursorTimer = DispatcherQueue.CreateTimer();
        _cursorTimer.Interval = TimeSpan.FromMilliseconds(500);
        _cursorTimer.Tick += OnCursorTimerTick;
        SizeChanged += OnOverlaySizeChanged;
        LivePanelControl.SizeChanged += OnLivePanelSizeChanged;
        InteractivePanel.SubtitleSettingsRequested += OnSubtitleSettingsRequested;
    }


    /// <summary>
    /// 自适应触发切换直播面板排布：窄窗压底部，宽窗贴右侧.
    /// 这里只负责同步「宿主紧凑模式」与 mpv 画面让位，位置本身由 VisualState 的 Setter 管.
    /// </summary>
    private void OnLivePanelLayoutStateChanged(object sender, VisualStateChangedEventArgs e)
    {
        if (ViewModel is null)
        {
            return;
        }

        ApplyLivePanelGeometry(e.NewState?.Name == "NarrowLivePanel");
        ApplyLiveHeaderAlignment();
    }

    /// <summary>
    /// 窄窗：面板高度 = 窗口高 − 16:9 画面高，画面贴顶、面板无缝接在下面；
    /// 宽窗：面板恢复贴右竖排.
    /// </summary>
    private void ApplyLivePanelGeometry(bool narrow)
    {
        if (ViewModel is null)
        {
            return;
        }

        ViewModel.SetLivePanelNarrow(narrow, ActualWidth, ActualHeight);
        LivePanelControl.Height = narrow ? ViewModel.LivePanelBottomInset : double.NaN;
        LivePanelControl.SetCompact(narrow && ViewModel.IsLive);
        LivePanelControl.RefreshInset();
        ApplyLiveHeaderAlignment();
    }

    private void OnLivePanelSizeChanged(object sender, SizeChangedEventArgs e)
        => ApplyLiveHeaderAlignment();

    private void OnOverlaySizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ViewModel?.IsLivePanelNarrow == true)
        {
            ApplyLivePanelGeometry(true);
        }

        ApplyLiveHeaderAlignment();
    }

    public void ShowTip(string text, InfoType type = InfoType.Error)
    {
        try
        {
            DispatcherQueue.TryEnqueue(async () =>
            {
                TipPopup? popup = null;
                try
                {
                    popup = new TipPopup() { Text = text };
                    TipContainer.Visibility = Visibility.Visible;
                    TipContainer.Children.Add(popup);
                    await popup.ShowAsync(type);
                }
                catch (Exception ex)
                {
                    // TipPopup.ShowAsync 在播放器重挂/窗口切换期间可能抛 RO_E_CLOSED(0x802b000a)，
                    // 这里是 async void 队列回调，漏出去会直接成为未处理异常把进程带走.
                    Serilog.Log.Warning(ex, "播放器提示显示失败：{Text}", text);
                }
                finally
                {
                    try
                    {
                        if (popup is not null)
                        {
                            TipContainer.Children.Remove(popup);
                        }

                        if (TipContainer.Children.Count == 0)
                        {
                            TipContainer.Visibility = Visibility.Collapsed;
                        }
                    }
                    catch (Exception ex)
                    {
                        Serilog.Log.Debug(ex, "播放器清理提示失败");
                    }
                }
            });
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "播放器提示入队失败：{Text}", text);
        }
    }

    /// <summary>
    /// 直播时不显示 CDN 节点指示器.
    /// </summary>
    /// <param name="isLive">是否直播.</param>
    /// <returns>可见性.</returns>
    internal static Visibility GetCdnVisibility(bool isLive)
        => isLive ? Visibility.Collapsed : Visibility.Visible;

    internal static Visibility GetSkipPromptVisibility(bool isVisible)
        => isVisible ? Visibility.Visible : Visibility.Collapsed;

    internal static Visibility IsTopMostButtonVisible(bool isFullScreen, bool isAot)
        => (isFullScreen || isAot) ? Visibility.Collapsed : Visibility.Visible;

    protected override void OnControlLoaded()
    {
        // 性能探针：播放器覆盖层第一次挂到可视树上，正好对应"加载入口 → 控件可用"这一段.
        // 重挂会再调一次本方法，只报第一次，别把首帧数字刷掉.
        if (!_mountProbesReported)
        {
            _mountProbesReported = true;
            Services.PerfProbe.CompleteWidgetMountProbe();

            // 性能探针（三级）第二级终点 / 第三级起点：记 PERFWM3:layout，并起算首帧渲染.
            Services.PerfWidgetMountTrace.CompleteLoaded();
        }

        // 这四个处理器是在构造函数里挂的，OnControlUnloaded 里摘掉；重挂会再调一次本方法，
        // 不在这里补回来就再也回不来 —— 症状是「覆盖层不再自动隐藏、鼠标不再自动隐藏、
        // 窗口尺寸/直播面板尺寸变化不再跟随」。先 -= 再 += 保证幂等（首次加载时是空操作）.
        ReArmHandlers();
        ApplyHeaderFonts();
        BiliCopilot.UI.Services.UiFontService.FontChanged -= OnUiFontChanged;
        BiliCopilot.UI.Services.UiFontService.FontChanged += OnUiFontChanged;

        // Unload 时把字幕/画质源的 ItemsSource 置空了（断开 detached repeater 收集合变更的边），
        // 重挂回来必须手动接上；否则那个下拉永远是空的. 同样的处理见 SearchSideBody / PopularSideBody.
        if (SourceListView is not null && SourceListView.ItemsSource is null && ViewModel?.Sources is { Count: > 0 } sources)
        {
            SourceListView.ItemsSource = sources;
        }

        // ViewModel 是依赖属性：播放器窗口创建时 Loaded 可能先于 DP 赋值触发，
        // 这里以前直接 ViewModel.PropertyChanged -= …，于是稳定报
        //   NullReferenceException at PlayerOverlay.OnControlLoaded()
        // 并被全局未处理异常钩子吞掉 —— 后半段（Alignment/Warning/NextTip 的事件接回）全被跳过.
        // 上面两步（ReArmHandlers / ItemsSource 回填）不依赖 ViewModel，先跑完再判空.
        if (ViewModel is null)
        {
            return;
        }

        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        // 互动弹幕（commandDanmaku）图层跟着播放进度走；与滚动弹幕面板互不干扰.
        AttachCommandDanmaku(ViewModel);

        // t161：跳过日志浮层交给 Reactor 组件（AdSkipLogOverlay），宿主常驻（一次 Mount，不跟随播放重渲染）.
        EnsureAdSkipLogHost(ViewModel);

        // t166：跳过提示按钮（原 XAML Button）交给 Reactor 组件承载（按钮本体仍是原生 XAML Button，保真）
        EnsureSkipPromptHost(ViewModel);
        ApplyLiveHeaderAlignment();
        ViewModel.WarningOccurred -= OnWarningOccurred;
        ViewModel.WarningOccurred += OnWarningOccurred;
        ViewModel.RequestShowNextTip -= OnRequestShowNextTip;
        ViewModel.RequestShowNextTip += OnRequestShowNextTip;
        ViewModel.RequestHideNextTip -= OnRequestHideNextTip;
        ViewModel.RequestHideNextTip += OnRequestHideNextTip;
    }

    /// <summary>
    /// 跳过日志浮层（原 XAML ItemsControl）的 Reactor 宿主：只挂一次，ViewModel 换人不换宿主就先释放重建.
    /// </summary>
    /// <param name="viewModel">播放器视图模型.</param>
    private void EnsureAdSkipLogHost(BiliCopilot.UI.ViewModels.Core.PlayerViewModel viewModel)
    {
        if (ReferenceEquals(_adSkipLogViewModel, viewModel) && AdSkipLogHost.Content is not null)
        {
            return;
        }

        _adSkipLogViewModel = viewModel;
        AdSkipLogHost.Mount(new BiliCopilot.UI.Reactor.AdSkipLogOverlay(viewModel));
    }

    /// <summary>
    /// 跳过提示按钮的 Reactor 宿主：只挂一次（ViewModel 换人才重挂）.
    /// </summary>
    /// <param name="viewModel">播放器视图模型.</param>
    private void EnsureSkipPromptHost(BiliCopilot.UI.ViewModels.Core.PlayerViewModel viewModel)
    {
        if (ReferenceEquals(_skipPromptViewModel, viewModel) && SkipPromptHost.Content is not null)
        {
            return;
        }

        _skipPromptViewModel = viewModel;
        SkipPromptHost.Mount(new BiliCopilot.UI.Reactor.SkipPromptOverlay(viewModel));
    }

    /// <summary>
    /// 把构造函数里挂上、Unloaded 里摘掉的那几个处理器重新接回来（幂等）.
    /// </summary>
    private void ReArmHandlers()
    {
        _controlTimer.Tick -= OnControlTimerTick;
        _controlTimer.Tick += OnControlTimerTick;
        _cursorTimer.Tick -= OnCursorTimerTick;
        _cursorTimer.Tick += OnCursorTimerTick;
        SizeChanged -= OnOverlaySizeChanged;
        SizeChanged += OnOverlaySizeChanged;

        // LivePanelControl 在 XAML 里是直播面板的一部分：播放器窗口刚建、模板还没实例化时它可能是 null，
        // 直接挂 SizeChanged 会稳定报
        //   NullReferenceException at PlayerOverlay.OnControlLoaded()
        // （这条和 ViewModel 判空是两处独立的 NRE，2026-12-01 20:50 实测各命中一次）.
        if (LivePanelControl is not null)
        {
            LivePanelControl.SizeChanged -= OnLivePanelSizeChanged;
            LivePanelControl.SizeChanged += OnLivePanelSizeChanged;
        }
    }

    protected override void OnControlUnloaded()
    {
        // ViewModel 可能还没赋值（Loaded/Unloaded 都可能早于 DP 赋值），
        // 直接 ViewModel.PropertyChanged -= 会抛 NRE；计时器/尺寸这些不依赖 VM 的照常摘.
        if (ViewModel is { } vm)
        {
            vm.PropertyChanged -= OnViewModelPropertyChanged;
            vm.WarningOccurred -= OnWarningOccurred;
            vm.RequestShowNextTip -= OnRequestShowNextTip;
            vm.RequestHideNextTip -= OnRequestHideNextTip;
        }

        _controlTimer.Tick -= OnControlTimerTick;
        _controlTimer.Stop();
        _cursorTimer.Tick -= OnCursorTimerTick;
        _cursorTimer.Stop();
        BiliCopilot.UI.Services.UiFontService.FontChanged -= OnUiFontChanged;
        AttachCommandDanmaku(null);
        SourceListView?.ItemsSource = default;
        SizeChanged -= OnOverlaySizeChanged;
        LivePanelControl.SizeChanged -= OnLivePanelSizeChanged;
    }

    private void OnRequestHideNextTip(object? sender, EventArgs e)
        => NextTip?.Hide();

    private void OnRequestShowNextTip(object? sender, EventArgs e)
        => NextTip?.Show();

    private void OnWarningOccurred(object? sender, string e)
    {
        System.Diagnostics.Debug.WriteLine($"Warning: {e}");
        //var popup = new TipPopup() { Text = e };
        //RootGrid.Children.Add(popup);
        //await popup.ShowAsync(InfoType.Warning);
        //RootGrid.Children.Remove(popup);
    }

    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        var position = e.GetCurrentPoint(this).Position;
        if (position.Equals(_lastPointerPosition))
        {
            // If the pointer hasn't moved, do nothing.
            return;
        }

        _lastPointerPosition = position;
        ViewModel.Window?.ShowCursor();
        _isTouch = e.Pointer.PointerDeviceType is Microsoft.UI.Input.PointerDeviceType.Touch or Microsoft.UI.Input.PointerDeviceType.Pen;
        _cursorTimer.Stop();
        _controlTimer.Stop();
        TestRect.Visibility = Visibility.Visible;
        if (!_isTouch && !ViewModel.IsExtraPanelVisible)
        {
            _isInTitleBar = position.Y <= HeaderBarHeight && position.Y >= 0;
            var liveBottomInset = ViewModel?.IsLivePanelNarrow == true ? ViewModel.LivePanelBottomInset : 0d;
        _isInTransportControls = position.Y >= ActualHeight - liveBottomInset - MediaTransportControlsHeight;
            if (_isInTitleBar || _isInTransportControls)
            {
                // If the pointer is in the title bar or transport controls, show controls immediately.
                Services.PerfProbe.Count("TopBar.Hover.ShowRequests");
                _cursorTimer.Start();
                ViewModel.IsControlsVisible = true;
            }
            else
            {
                Services.PerfProbe.Count("TopBar.Hover.HideRequests");
                _controlTimer.Start();
                if (!ViewModel.IsEnd)
                {
                    ViewModel.IsControlsVisible = false;
                }
            }
        }
    }

    internal static Visibility GetLoadingVisibility(MpvPlayerState state, bool isLoading)
        => IsLoading(state, isLoading) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 直播时把标题栏右侧那组按钮往右顶到画面右缘：标题栏 Footer 有效区会被系统
    /// 最小化/最大化/关闭按钮占掉约 140px，用负右边距抵消；点播保持原样.
    /// </summary>
    private void OnOverlayLoaded(object sender, RoutedEventArgs e)
    {
        // 模板应用完才有 FooterContainer，这里再对齐一次.
        ApplyLiveHeaderAlignment();
    }

    private void ApplyLiveHeaderAlignment()
    {
        if (FooterContainer is null || ContentHost is null)
        {
            return;
        }

        var isLive = ViewModel?.IsLive == true;
        var narrow = ViewModel?.IsLivePanelNarrow == true;

        // 面板还没测量出来时用常量兜底（面板本身写死 360 宽 + 18 间距）.
        var panelWidth = LivePanelControl.EffectiveWidth;
        var panelHeight = LivePanelControl.ActualHeight > 1 ? LivePanelControl.ActualHeight : 0d;

        // 内层容器（进度条、控制栏、顶栏用它让位）：宽版让右，窄版让底.
        // 折叠后内容要铺满，只有「展开」才让位；折叠时给顶栏留 170 避开窗口按钮.
        var collapsed = LivePanelControl.IsCollapsed;
        ContentHost.Margin = !isLive
            ? new Thickness(0)
            : (narrow
                ? new Thickness(0, 0, 0, panelHeight)
                : (collapsed ? new Thickness(0) : new Thickness(0, 0, panelWidth, 0)));

        // 顶栏和底部控制栏都在 ContentHost 里，已经跟着上面那次让位缩进；
        // 这里只在「面板收起、内容铺满」时补一块，避开窗口的最小化/关闭按钮.
        // AppTitleBar 内部会为窗口按钮预留一段（实测约 210 物理像素/140 DIP），
        // 展开时面板已经占掉右边，这段预留是多余的：用负边距抵消掉，让按钮贴到面板左边缘.
        // 顶栏那层渐变必须铺满整行，不能跟着 ContentHost 缩，否则右侧会缺一块白.
        // 做法：把顶栏用负边距拉回整宽，按钮组再按让位宽度左移.
        var contentInset = isLive && !narrow && !collapsed ? panelWidth : 0d;
        HeaderBarHost.Margin = new Thickness(0, 0, -contentInset, 0);
        // AppTitleBar 内部给窗口按钮预留约 160：拿走一部分就正好贴到面板左边缘.
        FooterContainer.Margin = new Thickness(0, 0, Math.Max(0, contentInset - 160), 0);

        // 顶栏右侧按钮：窄版整排隐藏；宽版与底栏用同一个让位值（面板宽 + 间距），
        // 折叠时面板只剩一根展开条，改用 170 兜底，免得按钮贴到窗口的最小化/关闭上.
        FooterContainer.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;


    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewModel.IsLive) or nameof(ViewModel.LivePanelInset) or nameof(ViewModel.IsLivePanelNarrow))
        {
            ApplyLiveHeaderAlignment();
        }
        else if (e.PropertyName == nameof(ViewModel.IsControlsVisible))
        {
            if (!ViewModel.IsControlsVisible && !_controlTimer.IsRunning)
            {
                _controlTimer.Start();
            }
            else if (!_cursorTimer.IsRunning)
            {
                _cursorTimer.Start();
            }
        }
        else if (e.PropertyName == nameof(ViewModel.CurrentVolume))
        {
            var thumbHeight = VolumeContainer.ActualHeight * (ViewModel.CurrentVolume / ViewModel.MaxVolume);
            VolumeThumb?.Height = Math.Max(0, thumbHeight);
        }
    }

    private void OnControlTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (_isTouch)
        {
            return;
        }

        _controlTimer.Stop();
        TestRect.Visibility = Visibility.Collapsed;
        ViewModel.Window?.HideCursor();
    }

    private void OnCursorTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (!IsCursorInWindow() && !_isTouch)
        {
            ViewModel.IsControlsVisible = false;
            _cursorTimer.Stop();
        }
    }

    private void OnCloseButtonClick(object sender, RoutedEventArgs e)
        => ViewModel.Close();

    private void OnCloseTipButtonClick(object sender, RoutedEventArgs e)
        => ViewModel.ErrorMessage = default;

    private void OnBackRequested(object sender, EventArgs e)
        => ViewModel.BackCommand.Execute(default);

    private void OnSubtitleSettingItemClick(object sender, RoutedEventArgs e)
    {
        ViewModel.IsSubtitleSettingsVisible = false;
        ViewModel.IsSubtitleSettingsVisible = true;
    }

    // 顶栏设置按钮：弹出与右键同一份的完整播放器菜单（字幕设置 = 菜单第一项；其余项原本只在右键里）.
    private void OnHeaderSettingButtonClick(object sender, RoutedEventArgs e)
        => InteractivePanel.ShowContextMenuAt(HeaderSettingButton);

    private void OnSubtitleSettingsRequested(object? sender, EventArgs e)
        => OnSubtitleSettingItemClick(this, new RoutedEventArgs());

    private void OnSubtitlePositionChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (ViewModel.Player?.IsPlaybackInitialized != true || ViewModel.SubtitlePosition == e.NewValue)
        {
            return;
        }

        ViewModel.ChangeSubtitlePositionCommand.Execute(e.NewValue);
    }

    private void OnUiFontChanged(object? sender, EventArgs e)
    {
        if (DispatcherQueue is { } dispatcher && !dispatcher.HasThreadAccess)
        {
            dispatcher.TryEnqueue(ApplyHeaderFonts);
            return;
        }

        ApplyHeaderFonts();
    }

    private void ApplyHeaderFonts()
    {
        if (HeaderBar is not null)
        {
            BiliCopilot.UI.Services.UiFontService.ApplyFontRecursive(HeaderBar);
        }
    }

    private void OnHeaderBarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyHeaderFonts();
        if (e.NewSize.Width == 0)
        {
            return;
        }

        try
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (e.NewSize.Width < 700)
                {
                    VisualStateManager.GoToState(this, nameof(NarrowState), false);
                    HeaderBar.TitleMaxWidth = e.NewSize.Width > 200 ? e.NewSize.Width - 200 : 120;
                }
                else
                {
                    VisualStateManager.GoToState(this, nameof(DefaultState), false);
                    HeaderBar.TitleMaxWidth = e.NewSize.Width - 520;
                }
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error in OnHeaderBarSizeChanged: {ex.Message}");
        }
    }

    private bool IsCursorInWindow()
    {
        var isSuccess = PInvoke.GetCursorPos(out var point);
        if (!isSuccess)
        {
            return false;
        }

        var window = ViewModel.Window?.GetWindow();
        if (window?.IsVisible != true)
        {
            return false;
        }

        var handle = ViewModel.Window!.Handle;
        isSuccess = PInvoke.GetClientRect(new(handle), out var clientRect);
        if (!isSuccess)
        {
            return false;
        }

        var lt = new System.Drawing.Point(clientRect.X, clientRect.Y);
        isSuccess = PInvoke.ClientToScreen(new(handle), ref lt);
        if (!isSuccess)
        {
            return false;
        }

        var rb = new System.Drawing.Point(clientRect.X + clientRect.Width, clientRect.Y + clientRect.Height);
        isSuccess = PInvoke.ClientToScreen(new(handle), ref rb);
        if (!isSuccess)
        {
            return false;
        }

        return point.X >= lt.X && point.X <= rb.X && point.Y >= lt.Y && point.Y <= rb.Y;
    }

    private void OnSubtitleFontSizeChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (ViewModel?.Player == null || ViewModel.Player?.IsPlaybackInitialized != true || ViewModel.SubtitleFontSize == e.NewValue)
        {
            return;
        }

        ViewModel.ChangeSubtitleFontSizeCommand.Execute(e.NewValue);
    }

#pragma warning disable CA1822
    private string GetTimeText(double seconds)
        => TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss");

    private string GetVolumeText(double volume)
        => Math.Round(volume).ToString();

    private string GetSpeedText(double speed)
        => $"{Math.Round(speed, 2)}x";
#pragma warning restore CA1822

    private void OnSubtitleFontChanged(object sender, SelectionChangedEventArgs e)
    {
        var item = e.AddedItems.FirstOrDefault() as SystemFont;
        if (ViewModel?.Player == null || ViewModel.Player?.IsPlaybackInitialized != true || item == null || ViewModel.SubtitleFontFamily == item.LocalName)
        {
            return;
        }

        ViewModel.ChangeSubtitleFontFamilyCommand.Execute(item.LocalName);
    }

    private void OnSubtitleDelayChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        var v = args.NewValue;
        if (v == ViewModel.SubtitleDelaySeconds)
        {
            return;
        }

        ViewModel.SetSubtitleDelaySecondsCommand.Execute(v);
    }

    internal static bool IsPaused(MpvPlayerState state)
    {
        return state is MpvPlayerState.Paused;
    }

    internal static bool IsLoading(MpvPlayerState state, bool isLoading)
    {
        return (state is MpvPlayerState.Seeking or MpvPlayerState.Buffering) || isLoading;
    }

    internal static Visibility IsVolumeIndicatorVisible(bool isControlVisible, bool isVolumeChanging)
    {
        return !isControlVisible && isVolumeChanging ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static Visibility IsBottomProgressShouldDisplay(bool isAot, bool isFullScreen, bool isLoading, MpvPlayerState state)
    {
        if ((isAot || isFullScreen) && !IsLoading(state, isLoading))
        {
            return Visibility.Collapsed;
        }

        return Visibility.Visible;
    }

    private void OnSourceItemClick(object sender, RoutedEventArgs e)
    {
        var selectedSource = (sender as FrameworkElement)?.DataContext as SourceItemViewModel;
        selectedSource?.ActiveCommand.Execute(default);
        SourceFlyout?.Hide();
    }

    private void OnSubtitleFontComboLoaded(object sender, RoutedEventArgs e)
    {
        var font = ViewModel.SubtitleFontFamily;
        var source = ViewModel.Fonts.FirstOrDefault(p => p.LocalName == font);
        if (source != null)
        {
            SubtitleFontComboBox.SelectedItem = source;
        }
    }

    /// <summary>
    /// 打开顶栏的直播线路菜单：每次打开都按当前流列表重建，切换后文案会跟着变.
    /// </summary>
    /// <param name="sender">菜单.</param>
    /// <param name="e">事件参数.</param>
    private void OnLiveStreamFlyoutOpening(object sender, object e)
    {
        if (LiveStreamMenuPanel is null || ViewModel is null)
        {
            return;
        }

        LiveStreamMenuPanel.Children.Clear();
        var selected = ViewModel.SelectedLiveStream;
        var accentBrush = Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var accentObj) && accentObj is Microsoft.UI.Xaml.Media.Brush ab
            ? ab
            : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.DodgerBlue);
        var transparentBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);

        foreach (var option in ViewModel.LiveStreamOptions)
        {
            var isSelected = selected is not null
                && option.Quality == selected.Quality
                && option.LineIndex == selected.LineIndex;

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var pill = new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(1.5),
                Background = accentBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed,
            };
            Grid.SetColumn(pill, 0);
            row.Children.Add(pill);

            var label = new TextBlock
            {
                Text = option.DisplayText,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = isSelected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);

            var itemButton = new Button
            {
                Content = row,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 6, 12, 6),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                Background = transparentBrush,
            };
            var captured = option;
            itemButton.Click += (_, _) =>
            {
                ViewModel.SwitchLiveStreamCommand.Execute(captured);
                LiveStreamFlyout.Hide();
            };
            LiveStreamMenuPanel.Children.Add(itemButton);
        }

        if (LiveStreamMenuPanel.Children.Count == 0)
        {
            LiveStreamMenuPanel.Children.Add(new TextBlock
            {
                Text = "还没有可用线路",
                Opacity = 0.6,
                Margin = new Thickness(8, 6, 8, 6),
            });
        }
    }

    /// <summary>
    /// 直播专用的"原画 / 线路"选择器：只在直播时出现在顶栏右侧.
    /// </summary>
    /// <param name="isLive">是否直播.</param>
    /// <returns>可见性.</returns>
    public static Visibility GetLiveSelectorVisibility(bool isLive)
        => isLive ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 顶栏右侧那排按钮（画质 / CDN / 空降 / 置顶 / 设置）的可见性：
    /// 播放结束页会占满整屏，这排留着既没用又碍事，只在播放中显示.
    /// </summary>
    /// <param name="isEnded">是否播放结束.</param>
    /// <returns>可见性.</returns>
    public static Visibility GetFooterVisibility(bool isEnded)
        => isEnded ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// 控制栏可见性：播放结束时收起（结束页自己带一根不可拖动的进度条）.
    /// </summary>
    /// <param name="controlsVisible">控制栏是否应当可见.</param>
    /// <param name="isEnded">是否播放结束.</param>
    /// <returns>可见性.</returns>
    public static Visibility GetTransportVisibility(bool controlsVisible, bool isEnded)
        => controlsVisible && !isEnded ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 结束页可见性：直播不显示（直播没有"播完"）.
    /// </summary>
    /// <param name="isEnded">是否播放结束.</param>
    /// <param name="isLive">是否直播.</param>
    /// <returns>可见性.</returns>
    public static Visibility GetEndPanelVisibility(bool isEnded, bool isLive)
        => isEnded && !isLive ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 直播弹幕浮层可见性.
    /// </summary>
    /// <param name="isLive">是否直播.</param>
    /// <param name="isVisible">用户是否打开弹幕.</param>
    /// <returns>可见性.</returns>
    public static Visibility GetLiveDanmakuVisibility(bool isLive, bool isVisible)
        => isLive && isVisible ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>
    /// 空降 / AI 跳过按钮可见性：直播不需要跳广告.
    /// </summary>
    /// <param name="isLive">是否直播.</param>
    /// <returns>可见性.</returns>
    public static Visibility GetAdSkipVisibility(bool isLive)
        => isLive ? Visibility.Collapsed : Visibility.Visible;

    private void OnCloseStatisticsClick(object sender, RoutedEventArgs e)
        => ViewModel?.CloseStatisticsCommand.Execute(default);

    private void OnStatisticsHeaderPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isDraggingStatistics = true;
        _statisticsDragStart = e.GetCurrentPoint(StatisticsCard).Position;
        _statisticsOffsetStart = new Point(StatisticsTransform.X, StatisticsTransform.Y);
        StatisticsHeader.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnStatisticsHeaderPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingStatistics)
        {
            return;
        }

        var current = e.GetCurrentPoint(StatisticsCard).Position;
        var targetX = _statisticsOffsetStart.X + (current.X - _statisticsDragStart.X);
        var targetY = _statisticsOffsetStart.Y + (current.Y - _statisticsDragStart.Y);

        // 限制在播放器可视范围内，别拖出画面找不回来.
        var maxX = Math.Max(0, ActualWidth - StatisticsCard.ActualWidth - 48);
        var maxY = Math.Max(0, ActualHeight - StatisticsCard.ActualHeight - 48);
        StatisticsTransform.X = Math.Clamp(targetX, 0, maxX);
        StatisticsTransform.Y = Math.Clamp(targetY, 0, maxY);
        e.Handled = true;
    }

    private void OnStatisticsHeaderPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingStatistics)
        {
            return;
        }

        _isDraggingStatistics = false;
        StatisticsHeader.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }
}















