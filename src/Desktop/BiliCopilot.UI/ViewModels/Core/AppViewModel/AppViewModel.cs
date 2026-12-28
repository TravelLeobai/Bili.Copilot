// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Extensions;
using BiliCopilot.UI.Forms;
using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.WinUIKernel.Share.Base;
using Richasy.WinUIKernel.Share.Toolkits;
using Richasy.WinUIKernel.Share.ViewModels;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Storage;
using Windows.System;
using Windows.Win32.UI.WindowsAndMessaging;
using WinUIEx;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 应用视图模型.
/// </summary>
public sealed partial class AppViewModel : ViewModelBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AppViewModel"/> class.
    /// </summary>
    public AppViewModel(
        ILogger<AppViewModel> logger,
        IBiliTokenResolver tokenResolver)
    {
        _logger = logger;
        _tokenResolver = tokenResolver;
    }

    public bool IsMainWindowVisible()
    {
        var mainWindow = Windows.OfType<MainWindow>().FirstOrDefault();
        if (mainWindow is null)
        {
            return false;
        }

        return mainWindow.Visible && PInvoke.IsIconic(new(mainWindow.GetWindowHandle())) == false && mainWindow.AppWindow.IsVisible;
    }

    [RelayCommand]
    private static void Restart()
    {
        Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().UnregisterKey();
        Microsoft.Windows.AppLifecycle.AppInstance.Restart(default);
    }

    [RelayCommand]
    private async Task InitializeExternalAsync()
    {
        var architecture = RuntimeInformation.ProcessArchitecture;
        var identifier = architecture == Architecture.Arm64 ? "arm64" : "x64";
        var bbdownFile = await StorageFile.GetFileFromApplicationUriAsync(new Uri($"ms-appx:///Assets/BBDown/{identifier}/BBDown.exe")).AsTask();
        BBDownPath = bbdownFile.Path;

        var ffmpegFile = await StorageFile.GetFileFromApplicationUriAsync(new Uri($"ms-appx:///Assets/ffmpeg/{identifier}/ffmpeg.exe")).AsTask();
        FFmpegPath = ffmpegFile.Path;

        _ = await this.Get<IFontToolkit>().GetFontsAsync();
    }

    /// <summary>
    /// 应用亚克力背景设置到所有主窗口.
    /// </summary>
    /// <param name="enabled">是否启用亚克力.</param>
    public void ApplyBackdrop(bool enabled)
    {
        foreach (var window in Windows.OfType<MainWindow>())
        {
            window.ApplyBackdropSetting(enabled);
        }
    }

    [RelayCommand]
    private void HideAllWindows()
    {
        foreach (var wnd in Windows)
        {
            wnd.Hide();
        }
    }

    [RelayCommand]
    private async Task LaunchAsync()
    {
        // 默认动作：启动时把访问令牌状态记一笔（打码），需要 App 鉴权的功能直接取这里.
        Services.BiliAccessTokenService.LogTokenState(_tokenResolver);

        PreloadEmotePanel();
        StartVisorService();

        // 清除所有之前的badges.
        //BadgeNotificationManager.Current.ClearBadge();
        if (_tokenResolver.GetToken() is not null)
        {
            IsInitialLoading = true;
            new MainWindow().Activate();
            InitializeExternalCommand.Execute(default);
        }
        else
        {
            new StartupWindow().Activate();
        }
    }

    [RelayCommand]
    private void ChangeTheme(ElementTheme theme)
    {
        foreach (var window in Windows)
        {
            (window.Content as FrameworkElement).RequestedTheme = theme;
        }

        foreach (var player in Players)
        {
            player.UpdateTheme(theme);
        }
    }

    /// <summary>
    /// 显示提示.
    /// </summary>
    /// <returns><see cref="Task"/>.</returns>
    [RelayCommand]
    private async Task ShowTipAsync((string, InfoType) data)
    {
        try
        {
            // 播放时主窗口会被隐藏：提示必须走播放器自己的浮层，
            // 否则会在隐藏窗口上创建 TipPopup 并触发 RO_E_CLOSED(0x802b000a) 闪退.
            var playerWindow = Players
                .Select(p => p.Window)
                .LastOrDefault(w => w is { IsClosed: false } && w.GetWindow().IsVisible);
            if (playerWindow is not null)
            {
                playerWindow.ShowTip(data.Item1, data.Item2);
                return;
            }

            if (ActivatedWindow is ITipWindow { } tipWindow)
            {
                await tipWindow.ShowTipAsync(data.Item1, data.Item2);
                return;
            }

            var firstWindow = Windows.OfType<ITipWindow>().FirstOrDefault(w => w is WindowBase wb && wb.AppWindow.IsVisible)
                ?? Windows.OfType<ITipWindow>().FirstOrDefault();
            if (firstWindow is not null)
            {
                await firstWindow.ShowTipAsync(data.Item1, data.Item2);
            }
        }
        catch (Exception ex)
        {
            // 提示失败不能连带把发评论/关注这类操作变成崩溃.
            Serilog.Log.Warning(ex, "显示提示失败：{Text}", data.Item1);
        }
    }

    [RelayCommand]
    private async Task OpenPlayerAsync(MediaSnapshot snapshot)
    {
        // 预取诊断：点击这一刻缓存里已经有多少字节。纯记录，失败也不影响播放.
        try
        {
            if (snapshot?.Video is { } clickedVideo)
            {
                this.Get<Services.Media.MediaPrefetchScheduler>().NotifyPlaybackStarting(clickedVideo.Identifier.Id);
            }
        }
        catch (Exception ex)
        {
            // 预取诊断只是记录，任何异常都不该影响播放.
            Serilog.Log.Debug(ex, "预取诊断记录失败，忽略");
        }

        var playerVM = this.Get<PlayerViewModel>();
        this.Get<AppViewModel>().Players.Add(playerVM);
        await playerVM.InitializeAsync(snapshot);
    }

    [RelayCommand]
    private void CheckUpate()
    {
        var localVersion = SettingsToolkit.ReadLocalSetting(SettingNames.AppVersion, string.Empty);
        var currentVersion = this.Get<IAppToolkit>().GetPackageVersion();
        if (localVersion != currentVersion)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.AppVersion, currentVersion);
            IsUpdateShown = true;
        }
    }

    [RelayCommand]
    private void HideUpdate()
        => IsUpdateShown = false;

    [RelayCommand]
    private async Task ShowUpdateAsync()
    {
        var packVersion = this.Get<IAppToolkit>().GetPackageVersion();
        var url = $"https://github.com/Richasy/Bili.Copilot/releases/tag/v{packVersion}";
        await Launcher.LaunchUriAsync(new Uri(url));
        HideUpdate();
    }

    [RelayCommand]
    private async Task CheckGpuIsAmdAsync()
    {
        try
        {
            await Task.Run(() =>
            {
                // Initialize the process with required settings
                var processStartInfo = new ProcessStartInfo
                {
                    FileName = "wmic",
                    Arguments = "path win32_videocontroller get name",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };

                using (var process = new Process { StartInfo = processStartInfo })
                {
                    process.Start();
                    var output = process.StandardOutput.ReadToEnd();
                    process.WaitForExit();

                    // Process the output to check for AMD GPU
                    var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                    foreach (var line in lines)
                    {
                        if (line.Contains("amd", StringComparison.CurrentCultureIgnoreCase))
                        {
                            IsAmdGpu = true;
                            break;
                        }
                    }
                }

                // Write local setting
                IsAmdGpu ??= false;
                SettingsToolkit.WriteLocalSetting(SettingNames.IsGpuChecked, true);
            });

            if (IsAmdGpu == true)
            {
                this.Get<Microsoft.UI.Dispatching.DispatcherQueue>().TryEnqueue(async () =>
                {
                    var dialog = new ContentDialog
                    {
                        Title = ResourceToolkit.GetLocalizedString(StringNames.Tip),
                        Content = ResourceToolkit.GetLocalizedString(StringNames.AmdGpuWarning),
                        XamlRoot = ActivatedWindow.Content.XamlRoot,
                        CloseButtonText = ResourceToolkit.GetLocalizedString(StringNames.Confirm),
                        DefaultButton = ContentDialogButton.Close,
                    };

                    await dialog.ShowAsync();
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "检查GPU类型时失败");
        }
    }

    private void StartVisorService()
    {
        try
        {
            // 构建服务路径
            var architecture = RuntimeInformation.ProcessArchitecture;
            var identifier = architecture == Architecture.Arm64 ? "arm64" : "x64";
            var servicePath = Path.Combine(Package.Current.InstalledPath, "Assets", "visor", identifier, "BiliCopilot.Visor.exe");

            if (!File.Exists(servicePath))
            {
                LogVisorNotFound(this.Get<ILogger<AppViewModel>>(), servicePath);
                return;
            }

            // 检查是否已经运行
            var existingProcess = Process.GetProcessesByName("BiliCopilot.Visor");
            if (existingProcess.Length > 0)
            {
                this.Get<ILogger<AppViewModel>>().LogInformation("BiliCopilot.Visor is already running.");
                // 已经运行，尝试初始化
                _ = InitializeVisorAsync();
                return;
            }

            // 启动服务（无参数启动，等待管道初始化）
            var startInfo = new ProcessStartInfo
            {
                FileName = servicePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            var p = Process.Start(startInfo);
            this.Get<ILogger<AppViewModel>>().LogInformation("BiliCopilot.Visor started successfully.");

            // 等待一小段时间让管道服务器启动
            _ = Task.Run(async () =>
            {
                await Task.Delay(500);
                await InitializeVisorAsync();
            });
        }
        catch (Exception ex)
        {
            this.Get<ILogger<AppViewModel>>().LogError(ex, "Failed to start BiliCopilot.Visor.");
        }
    }

    private async Task InitializeVisorAsync()
    {
        try
        {
            // 获取当前滚动速度
            var originalWheelLines = GetCurrentWheelLines();
            if (originalWheelLines == null)
            {
                this.Get<ILogger<AppViewModel>>().LogWarning("Failed to get current wheel lines.");
                return;
            }

            // 检查是否启用滚动加速
            var scrollAccelerate = SettingsToolkit.ReadLocalSetting(SettingNames.ScrollAccelerate, true);

            // 发送初始化命令
            var response = await VisorClient.InitializeAsync(originalWheelLines.Value, 12, scrollAccelerate);
            if (response?.Success == true)
            {
                this.Get<ILogger<AppViewModel>>().LogInformation("Visor initialized successfully.");
            }
            else
            {
                LogVisorInitFailed(this.Get<ILogger<AppViewModel>>(), response?.Message);
            }
        }
        catch (Exception ex)
        {
            this.Get<ILogger<AppViewModel>>().LogError(ex, "Failed to initialize Visor.");
        }
    }

    /// <summary>
    /// 更新 Visor 滚动加速设置
    /// </summary>
    public async Task UpdateVisorScrollAccelerateAsync(bool enabled)
    {
        try
        {
            var response = enabled
                ? await VisorClient.EnableScrollAccelerateAsync()
                : await VisorClient.DisableScrollAccelerateAsync();

            if (response?.Success == true)
            {
                LogVisorScrollAccelerate(this.Get<ILogger<AppViewModel>>(), enabled ? "enabled" : "disabled");
            }
            else
            {
                LogVisorScrollAccelerateFailed(this.Get<ILogger<AppViewModel>>(), response?.Message);
            }
        }
        catch (Exception ex)
        {
            this.Get<ILogger<AppViewModel>>().LogError(ex, "Failed to update Visor scroll accelerate.");
        }
    }

    private int? GetCurrentWheelLines()
    {
        try
        {
            unsafe
            {
                uint lines = 0;
                var ok = PInvoke.SystemParametersInfo(
                    SYSTEM_PARAMETERS_INFO_ACTION.SPI_GETWHEELSCROLLLINES,
                    0u,
                    &lines,
                    0);

                if (ok)
                {
#pragma warning disable CA1508 // 避免死条件代码
                    return lines == 12 ? 3 : (int)lines;
#pragma warning restore CA1508 // 避免死条件代码
                }

                this.Get<ILogger<AppViewModel>>().LogWarning("Get wheel lines via SPI failed, fallback to registry.");
            }
        }
        catch (Exception ex)
        {
            this.Get<ILogger<AppViewModel>>().LogError(ex, "Get wheel lines via SPI exception.");
        }

        try
        {
            using var reg = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", false);
            var value = reg?.GetValue("WheelScrollLines")?.ToString();
            if (uint.TryParse(value, out var regLines))
            {
                return regLines == 12 ? 3 : (int)regLines;
            }
        }
        catch (Exception ex)
        {
            this.Get<ILogger<AppViewModel>>().LogError(ex, "Read wheel lines from registry failed.");
        }

        return null;
    }

    partial void OnIsInitialLoadingChanged(bool value)
    {
        if (!value)
        {
            this.Get<NotificationViewModel>().TryStartCommand.Execute(default);
        }
    }
    /// <summary>
    /// 启动时预拉表情面板：评论正文里的装扮表情依赖它，不预拉第一屏会显示成占位文本.
    /// </summary>
    private void PreloadEmotePanel()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (BiliCopilot.UI.Services.BiliEmoteService.IsReady)
                {
                    return;
                }

                var cookie = this.Get<Richasy.BiliKernel.Bili.Authorization.IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;
                await BiliCopilot.UI.Services.BiliEmoteService
                    .EnsureLoadedAsync(cookie, this.Get<Microsoft.Extensions.Logging.ILogger<AppViewModel>>())
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "预拉表情面板失败");
            }
        });
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "BiliCopilot.Visor not found at: {ServicePath}")]
    private static partial void LogVisorNotFound(ILogger logger, string servicePath);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to initialize Visor: {Message}")]
    private static partial void LogVisorInitFailed(ILogger logger, string? message);

    [LoggerMessage(Level = LogLevel.Information, Message = "Visor scroll accelerate {State}.")]
    private static partial void LogVisorScrollAccelerate(ILogger logger, string state);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to update Visor scroll accelerate: {Message}")]
    private static partial void LogVisorScrollAccelerateFailed(ILogger logger, string? message);
}
