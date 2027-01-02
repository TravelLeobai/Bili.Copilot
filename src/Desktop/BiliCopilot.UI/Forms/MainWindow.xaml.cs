// Copyright (c) Bili Copilot. All rights reserved.

using System.ComponentModel;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Reactor;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.View;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Richasy.WinUIKernel.Share.Base;
using Richasy.WinUIKernel.Share.Toolkits;
using Windows.Graphics;
using WinUIEx;

namespace BiliCopilot.UI.Forms;

/// <summary>
/// 主窗口.
/// </summary>
public sealed partial class MainWindow : WindowBase, ITipWindow
{
    private const int WindowMinWidth = 640;
    private const int WindowMinHeight = 480;
    private readonly MainShell _shell;
    private readonly ReactorHostControl _shellHost;
    private InputNonClientPointerSource? _nonClientInputSource;
    private RectInt32[] _lastTitleBarPassthroughRects = [];
    private double _lastTitleBarScale;
    private bool _titleBarPassthroughHooked;
    private bool _titleBarPassthroughUpdateQueued;
    private bool _isFirstActivated = true;
    private readonly bool _placementPersistenceActive;

    /// <summary>
    /// Initializes a new instance of the <see cref="MainWindow"/> class.
    /// </summary>
    public MainWindow()
    {
        Services.StartupTrace.Mark("MainWindow:ctor:begin");
        InitializeComponent();

        // WinAppSDK 2.7.1-experimental：PlacementId 必须在首次 Activate 之前设置；
        // WinUI 在关闭时存位置/尺寸/状态、首次 Activate 时恢复（需包身份）.
        _placementPersistenceActive = Services.WindowPlacementPersistence.TryApply(this, Services.WindowPlacementPersistence.MainWindowId);
        ExtendsContentIntoTitleBar = true;
        Title = ResourceToolkit.GetLocalizedString(StringNames.AppName);
        this.SetIcon("Assets/logo.ico");
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        MinWidth = WindowMinWidth;
        MinHeight = WindowMinHeight;
        this.Get<AppViewModel>().Windows.Add(this);

        var navigationViewModel = this.Get<NavigationViewModel>();
        var mainFrame = new BiliCopilot.UI.Controls.MainFrame();
        var overlayFrame = new BiliCopilot.UI.Controls.OverlayFrame();
        navigationViewModel.Initialize(null, mainFrame, overlayFrame);
        Services.StartupTrace.Mark("MainWindow:ctor:navigation-init-done");
        _shell = new MainShell(navigationViewModel, mainFrame, overlayFrame, this.Get<BiliCopilot.UI.ViewModels.Components.AccountViewModel>());
        _shellHost = new ReactorHostControl();
        RootGrid.Children.Insert(0, _shellHost);
        Services.StartupTrace.Mark("MainWindow:ctor:host-added");
        _shellHost.Mount(_shell);
        navigationViewModel.PropertyChanged += OnNavigationPropertyChanged;
        Services.StartupTrace.Mark("MainWindow:ctor:shell-mounted");
        _shellHost.Loaded += OnShellHostLoaded;

        // Reactor 宿主与窗口的生命周期：用来区分「Reactor 重新渲染」和「XAML 控件被重造」.
        Services.PlayerLifecycle.Log("attach", "ReactorHost(MainShell)", $"hwnd={AppWindow.Id.Value}");
        _shellHost.Unloaded += (_, __) => Services.PlayerLifecycle.Log("detach", "ReactorHost(MainShell)", "Unloaded", withStack: true);
        ApplyBackdropSetting(SettingsToolkit.ReadLocalSetting(SettingNames.EnableAcrylicBackdrop, true));
        Services.StartupTrace.Mark("MainWindow:ctor:selected-item:begin");
        SelectedItem();
        Services.StartupTrace.Mark("MainWindow:ctor:selected-item:exit");

        if (!_placementPersistenceActive)
        {
            // 手动回退路径：PlacementId 关闭/未打包时才在构造阶段恢复位置与最大化状态，
            // 避免与 WinUI 在首次 Activate 时恢复的 placement 双重覆盖.
            MoveAndResize();
        }
        else
        {
            UpdateMaxPageWidth(DisplayArea.GetFromPoint(GetSavedWindowPosition(), DisplayAreaFallback.Primary) ?? DisplayArea.Primary);
        }

        Activated += OnActivated;
        AppWindow.Closing += OnMainWindowClosing;
        Closed += OnClosed;
    }

    /// <inheritdoc/>
    public async Task ShowTipAsync(string text, InfoType type = InfoType.Error)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => _ = ShowTipAsync(text, type));
            return;
        }

        if (!AppWindow.IsVisible)
        {
            // 隐藏窗口不弹提示：播放时提示应走 PlayerWindow 自己的浮层.
            return;
        }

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
            // 窗口隐藏/切换/关闭时 TipPopup 可能抛 RO_E_CLOSED(0x802b000a)；
            // 这是 async 命令回调，漏出去会直接把进程崩掉.
            Serilog.Log.Warning(ex, "主窗口提示显示失败：{Text}", text);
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
                Serilog.Log.Debug(ex, "主窗口清理提示失败");
            }
        }
    }

    /// <summary>
    /// 应用亚克力背景.
    /// </summary>
    /// <param name="enabled">是否启用.</param>
    public void ApplyBackdropSetting(bool enabled)
    {
        SystemBackdrop = enabled ? new DesktopAcrylicBackdrop() : null;

        // 亚克力没生效基本是三个原因：设置项被重置成 false、系统关了"透明效果"、
        // 或者窗口内容把背景整个盖住了。把判断结果记一笔，排查不用猜.
        var transparency = false;
        try
        {
            transparency = new Windows.UI.ViewManagement.UISettings().AdvancedEffectsEnabled;
        }
        catch
        {
        }

        Services.StartupTrace.Mark("MainWindow:backdrop", $"acrylic={enabled} transparency={transparency} backdrop={SystemBackdrop?.GetType().Name ?? "null"}");
    }

    private void SelectedItem()
    {
        var selected = this.Get<NavigationViewModel>().MenuItems.FirstOrDefault(p => p.IsSelected);
        selected?.NavigateCommand.Execute(default);
    }

    private void OnShellHostLoaded(object sender, RoutedEventArgs e)
    {
        var titleBar = _shell.TitleBarElement;
        if (titleBar is not null)
        {
            SetTitleBar(titleBar);
        }

        HookTitleBarPassthrough();
        RequestTitleBarPassthroughUpdate();

        var keyboardSource = InputKeyboardSource.GetForIsland(_shellHost.XamlRoot?.ContentIsland);
        if (keyboardSource is not null)
        {
            keyboardSource.KeyUp += OnWindowKeyUp;
        }

        // 首屏内容挂上来 = 启动成功。不能等 Window.Activated：
        // 从自动化/后台方式拉起时窗口可能一直不激活，那样永远等不到激活事件.
        BiliCopilot.UI.Services.StartupTrace.Mark("MainWindow:shell-loaded");

        // 内容挂上了就等于启动成功：立刻清启动守卫，别等 6 秒延迟——
        // 那 6 秒里被杀掉的话，守卫会误判启动失败，下一轮把 Settings 挪走、偏好全丢.
        BiliCopilot.UI.App.NotifyStartupReady();
        this.Get<Microsoft.UI.Dispatching.DispatcherQueue>().TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => BiliCopilot.UI.Services.StartupTrace.MarkReady());
    }

    private static PointInt32 GetSavedWindowPosition()
    {
        var left = SettingsToolkit.ReadLocalSetting(SettingNames.MainWindowPositionLeft, 0);
        var top = SettingsToolkit.ReadLocalSetting(SettingNames.MainWindowPositionTop, 0);
        return new PointInt32(left, top);
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            this.Get<AppViewModel>().ActivatedWindow = this;
        }

        if (!_isFirstActivated)
        {
            return;
        }

        BiliCopilot.UI.Services.StartupTrace.Mark("MainWindow:first-activated");

        // 亚克力在内容还没铺开时设上去会被后面的图层盖掉，首帧激活后再设一次.
        ApplyBackdropSetting(SettingsToolkit.ReadLocalSetting(SettingNames.EnableAcrylicBackdrop, true));
        if (_placementPersistenceActive)
        {
            // 构造阶段已按旧设置摆好兜底位置；带 PlacementId 时 WinUI 在本次 Activate 已经应用了
            // 上次关闭保存的 placement（含位置/尺寸/最大化状态），这里再 MoveAndResize/Maximize 会把恢复结果盖掉.
            Services.StartupTrace.Mark(
                "MainWindow:placement-id-restored",
                $"pos={AppWindow.Position.X},{AppWindow.Position.Y} size={AppWindow.Size.Width}x{AppWindow.Size.Height} presenter={AppWindow.Presenter.Kind}");
        }
        else
        {
            MoveAndResize();
        }

        LogAppVersion(this.Get<ILogger<App>>(), this.Get<IAppToolkit>().GetPackageVersion());
        var localTheme = SettingsToolkit.ReadLocalSetting(SettingNames.AppTheme, ElementTheme.Default);
        this.Get<AppViewModel>().ChangeThemeCommand.Execute(localTheme);
        AppWindow.Changed += OnWindowChanged;
        _isFirstActivated = false;

        // 再给一帧时间让首屏画出来，然后才认"启动成功"：Smoke Test 只认这个标记.
        this.Get<Microsoft.UI.Dispatching.DispatcherQueue>().TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => BiliCopilot.UI.Services.StartupTrace.MarkReady());
    }

    internal void UnregisterEventHandlers()
    {
        Activated -= OnActivated;
        AppWindow.Closing -= OnMainWindowClosing;
        Closed -= OnClosed;
        AppWindow.Changed -= OnWindowChanged;
        this.Get<NavigationViewModel>().PropertyChanged -= OnNavigationPropertyChanged;
        UnhookTitleBarPassthrough();
    }

    private void OnMainWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!args.Cancel && SettingsToolkit.ReadLocalSetting(SettingNames.HideWhenCloseWindow, false)
            && App.Current is App app && app.TryPrepareTray())
        {
            args.Cancel = true;
            this.Hide();
        }
    }

    private async void OnClosed(object sender, WindowEventArgs e)
    {
        var appVM = this.Get<AppViewModel>();
        var windows = appVM.Windows;
        var hasPlayer = appVM.Players.Count > 0;
        if (hasPlayer)
        {
            e.Handled = true;
            appVM.HideAllWindowsCommand.Execute(default);
            return;
        }

        appVM.IsClosed = true;
        this.Get<NavigationViewModel>().Back();
        foreach (var item in windows)
        {
            if (item is not MainWindow)
            {
                item.Close();
            }
        }

        foreach (var player in appVM.Players)
        {
            player.Close();
        }

        appVM.Windows.Remove(this);
        await this.Get<SettingsPageViewModel>().CheckSaveServicesAsync();
        Services.WinAppSdkVideoScalerService.ResetScalerInstance();
        UnregisterEventHandlers();
        SaveCurrentWindowStats();
        App.Current?.Exit();
        Environment.Exit(0);
    }

    private void OnWindowKeyUp(InputKeyboardSource sender, KeyEventArgs args)
    {
        _ = sender;
        _ = args;
    }

    private void UpdateMaxPageWidth(DisplayArea area)
    {
        var scaleFactor = HwndExtensions.GetDpiForWindow(this.GetWindowHandle()) / 96d;
        // 如果宽高比为 16 : 9，则计算出窗口实际宽度。
        double maxPageWidth;
        if (area.OuterBounds.Width * 9 == area.OuterBounds.Height * 16)
        {
            var maxWindowWidth = area.OuterBounds.Width / scaleFactor;
            maxPageWidth = maxWindowWidth - 74;
        }
        else
        {
            // 取当前高度的 16 : 9 比例宽度。
            var maxWindowWidth = area.OuterBounds.Height * 16 / 9 / scaleFactor;
            maxPageWidth = maxWindowWidth - 74;
        }

        App.Current.Resources["MaxPageWidth"] = maxPageWidth;
    }

    private RectInt32 GetRenderRect(DisplayArea area)
    {
        var workArea = area.WorkArea;
        var scaleFactor = HwndExtensions.GetDpiForWindow(this.GetWindowHandle()) / 96d;
        var previousWidth = SettingsToolkit.ReadLocalSetting(SettingNames.MainWindowWidth, 1280d);
        var previousHeight = SettingsToolkit.ReadLocalSetting(SettingNames.MainWindowHeight, 760d);
        var width = Convert.ToInt32(previousWidth * scaleFactor);
        var height = Convert.ToInt32(previousHeight * scaleFactor);

        UpdateMaxPageWidth(area);

        // Ensure the window is not larger than the work area.
        if (height > workArea.Height - 20)
        {
            height = workArea.Height - 20;
        }

        var lastPoint = GetSavedWindowPosition();
        var isZeroPoint = lastPoint.X == 0 && lastPoint.Y == 0;
        var isValidPosition = lastPoint.X >= workArea.X && lastPoint.Y >= workArea.Y && lastPoint.X + width <= workArea.X + workArea.Width && lastPoint.Y + height <= workArea.Y + workArea.Height;
        var left = isZeroPoint || !isValidPosition
            ? (workArea.Width - width) / 2d
            : lastPoint.X;
        var top = isZeroPoint || !isValidPosition
            ? (workArea.Height - height) / 2d
            : lastPoint.Y;
        return new RectInt32(Convert.ToInt32(left), Convert.ToInt32(top), width, height);
    }

    private void MoveAndResize()
    {
        var lastPoint = GetSavedWindowPosition();
        var displayArea = DisplayArea.GetFromPoint(lastPoint, DisplayAreaFallback.Primary)
            ?? DisplayArea.Primary;
        var rect = GetRenderRect(displayArea);
        AppWindow.MoveAndResize(rect);
        var isMaximized = SettingsToolkit.ReadLocalSetting(SettingNames.IsMainWindowMaximized, false);
        if (isMaximized)
        {
            (AppWindow.Presenter as OverlappedPresenter)?.Maximize();
        }
    }

    private void SaveCurrentWindowStats()
    {
        var left = AppWindow.Position.X;
        var top = AppWindow.Position.Y;
        var isMaximized = PInvoke.IsZoomed(new HWND(this.GetWindowHandle()));
        SettingsToolkit.WriteLocalSetting(SettingNames.IsMainWindowMaximized, (bool)isMaximized);

        if (!isMaximized)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.MainWindowPositionLeft, left);
            SettingsToolkit.WriteLocalSetting(SettingNames.MainWindowPositionTop, top);

            if (Height >= WindowMinHeight && Width >= WindowMinWidth)
            {
                SettingsToolkit.WriteLocalSetting(SettingNames.MainWindowHeight, Height);
                SettingsToolkit.WriteLocalSetting(SettingNames.MainWindowWidth, Width);
            }
        }
    }

    private void OnWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidSizeChange || args.DidPositionChange)
        {
            SaveCurrentWindowStats();
        }

        if (args.DidSizeChange)
        {
            RequestTitleBarPassthroughUpdate();
        }
    }

    private void OnNavigationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || string.Equals(e.PropertyName, nameof(NavigationViewModel.IsOverlayOpen), StringComparison.Ordinal))
        {
            RequestTitleBarPassthroughUpdate();
        }
    }

    private void HookTitleBarPassthrough()
    {
        if (_titleBarPassthroughHooked)
        {
            return;
        }

        try
        {
            _nonClientInputSource = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "获取 InputNonClientPointerSource 失败，标题栏交互区改用默认行为");
            return;
        }

        if (_nonClientInputSource is null)
        {
            return;
        }

        _titleBarPassthroughHooked = true;
        _shellHost.SizeChanged += OnShellHostSizeChanged;
        if (_shellHost.XamlRoot is { } root)
        {
            root.Changed += OnXamlRootChanged;
        }
    }

    private void UnhookTitleBarPassthrough()
    {
        if (!_titleBarPassthroughHooked)
        {
            return;
        }

        _shellHost.SizeChanged -= OnShellHostSizeChanged;
        if (_shellHost.XamlRoot is { } root)
        {
            root.Changed -= OnXamlRootChanged;
        }

        try
        {
            _nonClientInputSource?.ClearAllRegionRects();
        }
        catch
        {
        }

        _nonClientInputSource = null;
        _lastTitleBarPassthroughRects = [];
        _lastTitleBarScale = 0;
        _titleBarPassthroughHooked = false;
    }

    private void OnShellHostSizeChanged(object sender, SizeChangedEventArgs e)
        => RequestTitleBarPassthroughUpdate();

    private void OnXamlRootChanged(Microsoft.UI.Xaml.XamlRoot sender, XamlRootChangedEventArgs args)
        => RequestTitleBarPassthroughUpdate();

    private void RequestTitleBarPassthroughUpdate()
    {
        if (!_titleBarPassthroughHooked || _titleBarPassthroughUpdateQueued)
        {
            return;
        }

        _titleBarPassthroughUpdateQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _titleBarPassthroughUpdateQueued = false;
            UpdateTitleBarPassthroughRegions();
        });
    }

    private void UpdateTitleBarPassthroughRegions()
    {
        if (!_titleBarPassthroughHooked || _nonClientInputSource is null)
        {
            return;
        }

        var titleBar = _shell.TitleBarElement;
        var root = _shellHost.XamlRoot;
        if (titleBar is null || root is null)
        {
            return;
        }

        var scale = root.RasterizationScale;
        if (scale <= 0)
        {
            scale = 1;
        }

        var rects = new List<RectInt32>();
        try
        {
            var titleOrigin = titleBar.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
            foreach (var element in _shell.TitleBarInteractiveElements)
            {
                if (element.Visibility != Visibility.Visible
                    || element.ActualWidth <= 0
                    || element.ActualHeight <= 0)
                {
                    continue;
                }

                var bounds = element.TransformToVisual(null).TransformBounds(
                    new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
                var x = (bounds.X - titleOrigin.X) * scale;
                var y = (bounds.Y - titleOrigin.Y) * scale;
                var width = bounds.Width * scale;
                var height = bounds.Height * scale;
                if (width < 1 || height < 1)
                {
                    continue;
                }

                rects.Add(new RectInt32(
                    (int)Math.Round(x),
                    (int)Math.Round(y),
                    (int)Math.Round(width),
                    (int)Math.Round(height)));
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "计算标题栏 Passthrough 区域失败");
            return;
        }

        var nextRects = rects.ToArray();
        if (Math.Abs(scale - _lastTitleBarScale) < 0.001 && nextRects.SequenceEqual(_lastTitleBarPassthroughRects))
        {
            return;
        }

        try
        {
            _nonClientInputSource.SetRegionRects(NonClientRegionKind.Passthrough, nextRects);
            _lastTitleBarPassthroughRects = nextRects;
            _lastTitleBarScale = scale;
            Services.StartupTrace.Mark(
                "MainWindow:titlebar-passthrough",
                $"count={nextRects.Length} scale={scale:F2} rects={string.Join(";", nextRects.Select(r => $"{r.X},{r.Y},{r.Width},{r.Height}"))}");
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "设置标题栏 Passthrough 区域失败");
        }
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint((UIElement)sender);
        if (point.Properties.IsXButton1Pressed || point.Properties.IsXButton2Pressed)
        {
            e.Handled = true;
            if (this.Get<NavigationViewModel>().IsOverlayOpen)
            {
                this.Get<NavigationViewModel>().Back();
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "App version: {Version}")]
    private static partial void LogAppVersion(ILogger logger, string version);
}
