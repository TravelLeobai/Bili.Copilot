// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Forms;
using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services.Media;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using H.NotifyIcon;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Richasy.BiliKernel.Models.Appearance;
using Richasy.BiliKernel.Models.Media;
using Richasy.BiliKernel.Models.User;
using Serilog;
using System.Text.Json;

namespace BiliCopilot.UI;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    private const string Id = "Richasy.BiliCopilot";
    private readonly DispatcherQueue _dispatcherQueue;
    private AppNotificationManager _notificationManager;
    private Mutex? _primaryUiMutex;

    /// <summary>
    /// Initializes the singleton application object.  This is the first line of authored code
    /// executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
        // 崩溃取证：未处理异常先落盘再让进程死，否则只能去事件查看器里看到一行 combase 码.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogFatal("AppDomain.UnhandledException", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogFatal("TaskScheduler.UnobservedTaskException", e.Exception);
            e.SetObserved();
        };
        UnhandledException += (_, e) => LogFatal("Application.UnhandledException", e.Exception);

        // 实验开关：把 ContextFlyout 的初始化推迟到第一次真正打开时。
        // WinUI 认的是 AppContext 开关，名字就是 DeferContextFlyoutInit。
        // 打包应用从 shell 启动时拿不到父进程环境变量，所以除了环境变量
        // 还认一个标记文件，方便同一份二进制做开/关对比.
        DeferContextFlyoutEnabled = string.Equals(
            Environment.GetEnvironmentVariable("BILI_DEFER_CONTEXT_FLYOUT"),
            "1",
            StringComparison.Ordinal);
        if (!DeferContextFlyoutEnabled)
        {
            // App 构造阶段 ApplicationData.Current 可能还没就绪（会抛异常），
            // 所以直接用包族名拼路径，不依赖 WinRT 应用数据 API.
            foreach (var candidate in GetDeferFlagCandidates())
            {
                try
                {
                    if (System.IO.File.Exists(candidate))
                    {
                        DeferContextFlyoutEnabled = true;
                        break;
                    }
                }
                catch
                {
                    // 单个候选路径读不了就跳过.
                }
            }
        }

        AppContext.SetSwitch("DeferContextFlyoutInit", DeferContextFlyoutEnabled);

        // 实验开关：控件默认样式的查找/应用优化（WinUI 内置开关，名字就是 DefaultStyleOptimizations）.
        // 和 DeferContextFlyoutInit 一样必须在 InitializeComponent 之前设置才生效.
        // 实验开关：DefaultStyleOptimizations 在本机 WinAppSDK 2.6.5 上会在启动恢复页面时崩（combase E_POINTER），先关掉.
        AppContext.SetSwitch("DefaultStyleOptimizations", false);

        InitializeComponent();
        Serilog.Log.Information("实验：DeferContextFlyoutInit={Enabled}", DeferContextFlyoutEnabled);
        Serilog.Log.Information("实验：DefaultStyleOptimizations=True");
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        UnhandledException += OnUnhandledException;
        _notificationManager = AppNotificationManager.Default;
        _notificationManager.NotificationInvoked += OnAppNotificationInvoked;
        _notificationManager.Register();
    }

    /// <summary>
    /// 是否启用了 DeferContextFlyoutInit（埋点用来区分分组）.
    /// </summary>
    public static bool DeferContextFlyoutEnabled { get; private set; }

    /// <summary>
    /// 实验标记文件的候选路径：打包 LocalState 和运行目录都试一遍.
    /// App 构造阶段 ApplicationData.Current 可能还没就绪，所以这里不走 WinRT 应用数据 API.
    /// </summary>
    private static string[] GetDeferFlagCandidates()
    {
        var list = new List<string>();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        try
        {
            var family = Windows.ApplicationModel.Package.Current.Id.FamilyName;
            list.Add(System.IO.Path.Combine(localAppData, "Packages", family, "LocalState", "defer-context-flyout.flag"));
        }
        catch
        {
            // 没包身份就算了.
        }

        list.Add(System.IO.Path.Combine(localAppData, "Packages", "Richasy.BiliCopilot.Dev_g7ew4fxhv1f46", "LocalState", "defer-context-flyout.flag"));
        list.Add(System.IO.Path.Combine(AppContext.BaseDirectory, "defer-context-flyout.flag"));
        return [.. list];
    }

    /// <summary>
    /// 应用动态页面的视频排布预设.
    /// </summary>
    /// <param name="preset">预设索引.</param>
    public static void ApplyMomentVideoLayoutPreset(int preset)
    {
        double[] itemWidths = [260d, 320d, 400d, 500d, 640d];
        var safePreset = Math.Clamp(preset, 0, itemWidths.Length - 1);

        // 别用 Resources[...] 直接取值：键不存在时 ResourceDictionary 会抛，
        // 而这个调用在 OnLaunched 里，一抛就是"启动即崩"。改成 TryGetValue + 兜住异常.
        try
        {
            if (Current.Resources.TryGetValue("MomentLayout", out var value) && value is UniformGridLayout layout)
            {
                var itemWidth = itemWidths[safePreset];
                layout.MinItemWidth = itemWidth;
                layout.MinItemHeight = itemWidth;
            }
        }
        catch (Exception ex)
        {
            Services.StartupTrace.Fail("ApplyMomentVideoLayoutPreset", ex);
        }
    }

    /// <summary>
    /// 日志文件夹.
    /// </summary>
    public static string LoggerFolder { get; private set; }

    private TaskbarIcon TrayIcon { get; set; }

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        Services.StartupTrace.Mark("OnLaunched:enter", $"version={Services.StartupTrace.Version} sha={Services.StartupTrace.GitSha}");

        try
        {
            var instance = Microsoft.Windows.AppLifecycle.AppInstance.FindOrRegisterForKey(Id);
            if (instance.IsCurrent)
            {
                // 主界面存活标记：后台任务靠它判断「前台是不是已经在轮询了」，是就跳过（不重复发通知）.
                // 用命名 Mutex 而不是「写个时间戳进设置」：进程崩掉时 Mutex 会被系统自动放弃，
                // 时间戳会一直停在过去，后台从此判定「前台还在」.
                _primaryUiMutex = new Mutex(initiallyOwned: true, name: Services.Notifications.NotificationIdentity.PrimaryUiMutexName);
                var rootFolder = Microsoft.Windows.Storage.ApplicationData.GetDefault().LocalFolder;
                var fullPath = $"{rootFolder.Path}\\Logger";
                LoggerFolder = fullPath;
                if (!Directory.Exists(fullPath))
                {
                    _ = Directory.CreateDirectory(fullPath);
                }

                Services.StartupTrace.Mark("OnLaunched:appdata-ready", rootFolder.Path);
                instance.Activated += OnInstanceActivated;
                // 后台解码：内核默认就是开的，这里恢复默认，解码不再压 UI 线程.
                Richasy.WinUIKernel.Share.Base.ImageExBase.EnableBackgroundDecoding = true;

                // 启动自愈：settings.dat 一旦被写坏，应用会每次启动都在同一个位置崩，
                // 外面只能靠卸载重装救。这里记一个"正在启动"的标记：
                // 连续两次启动都没走到成功，就把 Settings 挪走、用全新设置继续启动.
                EnsureHealthySettings(rootFolder.Path);
                ScheduleStartupMark(rootFolder.Path);
                Services.StartupTrace.Mark("OnLaunched:settings-checked");
                BiliCopilot.UI.Services.ImageDiagnostics.Initialize();
                Services.StartupTrace.Mark("OnLaunched:image-diag-ready");
                GlobalDependencies.Initialize();
                Services.StartupTrace.Mark("OnLaunched:dependencies-ready");

                // 界面字体：拉丁/中文分别取用户设置（默认 Segoe UI Variable + 系统 YaHei UI）.
                Services.UiFontService.ApplyFromSettings();
                ProbeEnhancementSettings();
                Services.StartupTrace.Mark("OnLaunched:enhancement-settings-read");
                _ = SyncQualityUnlockIfNeededAsync();
                _ = SyncCdnPoolIfNeededAsync();

                // 封面磁盘缓存上限/淘汰（上游 0eb4319/3fc3ef3）：ImageExBase 的写缓存路径在 NuGet 里改不了，
                // 它只在再次读到同一 key 时按创建时间过期删，没人再读的旧文件会一直堆着、也没有总量上限。
                // 这里启动后在后台低优先级扫一遍 ImageExCache，按 512MiB 预算 + 内核缓存时长做 LRU 淘汰.
                _ = Services.ImageCacheCleaner.RunStartupCleanupAsync(
                    Microsoft.Windows.Storage.ApplicationData.GetDefault().LocalCacheFolder.Path);
                ApplyMomentVideoLayoutPreset(SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.MomentVideoLayoutPreset, 0));
                Services.Media.NativeRangeMathSelfTest.RunIfRequested();
                VectorApiSelfTest.RunIfRequested();

                // Reactor 渲染计量（t104）：默认只在 DEBUG 或 BILICOPILOT_REACTOR_METER=1 时装配，
                // Release 未开开关时连 EventListener 都不建（包里那条 IsEnabled 判断短路，零计数成本）.
                // 拿到实例只为持有它（EventListener 由 EventSource 自己强引用），不参与后续逻辑.
                _ = Services.Diagnostics.ReactorRenderMeter.RunIfRequested(
                    GlobalDependencies.Kernel.GetRequiredService<ILogger<App>>());

                // 凭据存储层自检（DPAPI 往返 / 迁移幂等 / 篡改容错 / 注销清理），默认关闭.
                Services.Security.CredentialStoreSelfTest.RunIfRequested(
                    line => Services.StartupTrace.Mark("credential-selftest", line));
                Services.StartupTrace.Mark("OnLaunched:launch-command");
                GlobalDependencies.Kernel.GetRequiredService<AppViewModel>().LaunchCommand.Execute(default);
                Services.StartupTrace.Mark("OnLaunched:launch-command-returned");
                TryOpenBvFromEnvironment();
            }
            else
            {
                Services.StartupTrace.Mark("OnLaunched:redirect-to-primary");
                var activatedArgs = instance.GetActivatedEventArgs();
                // 被重定向后必须**硬退出**：Current.Exit() 在没有窗口时不起作用
                // （microsoft/microsoft-ui-xaml#5931），进程会一直挂着，形成「活着但零可见窗口」的僵尸，
                // 之后每次启动都被它接走激活，用户看到的就是「没有主壳」。官方单实例样例统一改用 Kill。
                _ = instance.RedirectActivationToAsync(activatedArgs).AsTask()
                    .ContinueWith(_ => System.Diagnostics.Process.GetCurrentProcess().Kill());
            }
        }
        catch (Exception ex)
        {
            Services.StartupTrace.Fail("OnLaunched:exception", ex);
            throw;
        }
    }

    /// <summary>
    /// 诊断/自动化入口：启动时若环境变量 <c>BILICOPILOT_OPEN_BV</c> 指定了 BV 号，直接进播放器.
    /// </summary>
    /// <remarks>
    /// 为什么需要它：本机合成鼠标点击**打不进播放器右键 flyout**（点「属性」与点「发送弹幕」同样无反应），
    /// 滚轮与 PGDN 也**驱动不了列表滚动**，导致所有「必须打开指定视频」的验收都做不了。
    /// 环境变量在 AppX 激活时只有**用户级**能传进去（进程级无效，已实测三次），所以这里只读环境变量。
    /// 只在设置了该变量时才动作，正常启动零行为差异。
    /// </remarks>
    private void TryOpenBvFromEnvironment()
    {
        var liveRoom = Environment.GetEnvironmentVariable("BILICOPILOT_OPEN_LIVE");
        if (!string.IsNullOrWhiteSpace(liveRoom))
        {
            Serilog.Log.Information("CLI 激活：BILICOPILOT_OPEN_LIVE={Room}，直接进直播间", liveRoom);
            var liveIdentifier = new MediaIdentifier(liveRoom.Trim(), "直播间", default);
            _dispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    this.Get<AppViewModel>().OpenPlayerCommand.Execute(
                        new MediaSnapshot(new LiveInformation(liveIdentifier, default!)));
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "CLI 激活直播间失败");
                }
            });
            return;
        }

        var bv = Environment.GetEnvironmentVariable("BILICOPILOT_OPEN_BV");
        if (string.IsNullOrWhiteSpace(bv))
        {
            return;
        }

        Serilog.Log.Information("CLI 激活：BILICOPILOT_OPEN_BV={Bv}，直接进播放器", bv);
        var identifier = new MediaIdentifier(bv.Trim(), bv.Trim(), default);
        _dispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                this.Get<AppViewModel>().OpenPlayerCommand.Execute(
                    new MediaSnapshot(new VideoInformation(identifier, default)));

                // 自动化验收：BILICOPILOT_OPEN_STATS=1 时，等播放器起来后自动打开「属性」浮层。
                // 用途：本机合成鼠标点不进播放器右键 flyout，属性面板的可见性无法靠点击验证。
                if (Environment.GetEnvironmentVariable("BILICOPILOT_OPEN_STATS") == "1")
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(7000);
                        _dispatcherQueue.TryEnqueue(() =>
                        {
                            try
                            {
                                var app = this.Get<AppViewModel>();
                                var player = app.Players.LastOrDefault();
                                player?.ToggleStatisticsCommand.Execute(default);
                                Serilog.Log.Information("诊断：已自动切换属性浮层（player={Found}）", player is not null);
                            }
                            catch (Exception ex)
                            {
                                Serilog.Log.Warning("诊断：自动打开属性浮层失败 {Message}", ex.Message);
                            }
                        });
                    });
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning("CLI 激活失败：{Type} {Message}", ex.GetType().Name, ex.Message);
            }
        });
    }
    private static MainWindow? GetMainWindow()
        => GlobalDependencies.Kernel.GetRequiredService<AppViewModel>().Windows.Find(p => p is MainWindow) as MainWindow;

    /// <summary>
    /// 把致命异常写到日志目录，方便下次崩溃时定位（事件查看器里只有 combase 的错误码）.
    /// </summary>
    /// <param name="source">来源标记.</param>
    /// <param name="exception">异常.</param>
    private static void LogFatal(string source, Exception? exception)
    {
        try
        {
            var folder = string.IsNullOrEmpty(LoggerFolder)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BiliCopilot.Crash")
                : LoggerFolder;
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, $"crash-{DateTime.Now:yyyy-MM-dd}.txt");
            var text = $"{DateTime.Now:O} [{source}]{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(file, text);
        }
        catch
        {
            // 记不下来就算了，别在崩溃路径上再抛一次.
        }
    }

    /// <summary>
    /// 启动自愈：连续两次没走到"成功启动"就把 Settings 挪走。
    /// 坏掉的 settings.dat 会让应用每次启动都崩在 MainShell 构造里（combase 0x80004003）。
    /// </summary>
    /// <param name="localFolder">LocalState 目录.</param>
    private static void EnsureHealthySettings(string localFolder)
    {
        try
        {
            var guard = Path.Combine(localFolder, "startup-guard.txt");
            var attempts = File.Exists(guard) && int.TryParse(File.ReadAllText(guard).Trim(), out var value) ? value : 0;
            attempts++;
            if (attempts >= 2)
            {
                var packagesRoot = Directory.GetParent(localFolder)?.FullName;
                var settingsDir = packagesRoot is null ? null : Path.Combine(packagesRoot, "Settings");
                if (settingsDir is not null && Directory.Exists(settingsDir))
                {
                    var broken = Path.Combine(packagesRoot!, $"Settings-broken-{DateTime.Now:HHmmss}");
                    try
                    {
                        Directory.Move(settingsDir, broken);
                    }
                    catch
                    {
                        // 挪不动就算了，下一轮再试.
                    }
                }

                attempts = 1;
            }

            File.WriteAllText(guard, attempts.ToString());
        }
        catch
        {
            // 自愈本身失败不影响启动.
        }
    }

    /// <summary>
    /// 启动成功（窗口激活后调用）：清掉启动标记.
    /// </summary>
    /// <summary>
    /// 记下 LocalState 路径，供"启动成功"通知复用.
    /// </summary>
    private static string _localFolder = string.Empty;

    /// <summary>
    /// 窗口内容挂载成功时调用：立刻清掉启动标记.
    /// 不等那 6 秒延迟——开发时脚本经常在 6 秒内把进程杀掉，守卫会误以为启动失败，
    /// 下一轮就把 Settings 挪走，表现就是偏好（比如亚克力背景）被重置.
    /// </summary>
    internal static void NotifyStartupReady()
    {
        if (!string.IsNullOrEmpty(_localFolder))
        {
            MarkStartupSucceeded(_localFolder);
        }
    }

    private static void MarkStartupSucceeded(string localFolder)
    {
        try
        {
            var guard = Path.Combine(localFolder, "startup-guard.txt");
            if (File.Exists(guard))
            {
                File.Delete(guard);
            }
        }
        catch
        {
            // 忽略.
        }
    }

    private void OnInstanceActivated(object? sender, AppActivationArguments e)
    {
        // 本回调不在 UI 线程（官方指南：This event is NOT on the UI thread），必须 marshal 回 UI 线程
        // 才能碰窗口；这里也**不能**依赖 GetMainWindow()?.Activate()：
        //  · 主壳被 HideMainWindowOnPlay / HideAllWindows 藏起来时，Activate() 作用在不可见窗口上，
        //    用户看到的就是「只有播放器窗口」；
        //  · 主壳被集成模式 Close 掉时 Find 返回 null，整句变成空操作，同样什么都不会出现。
        // 两种都要兜：有壳就先恢复可见再激活，没壳就按启动路径重建一个。
        _dispatcherQueue.TryEnqueue(() =>
        {
            var viewModel = GlobalDependencies.Kernel.GetRequiredService<AppViewModel>();
            if (viewModel.Windows.Find(p => p is MainWindow) is MainWindow main)
            {
                if (!main.AppWindow.IsVisible)
                {
                    main.Show();
                }

                main.Activate();
                return;
            }

            viewModel.LaunchCommand.Execute(default);
        });
    }

    /// <summary>
    /// 窗口起来之后再清启动标记：只有真的跑到这儿才算"启动成功".
    /// </summary>
    /// <param name="localFolder">LocalState 目录.</param>
    private void ScheduleStartupMark(string localFolder)
    {
        _localFolder = localFolder;
        _dispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => _ = System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(6)).ContinueWith(_ => MarkStartupSucceeded(localFolder)));
    }

    private bool _exitRequested;

    internal bool TryPrepareTray()
    {
        if (_exitRequested)
        {
            return false;
        }

        if (TrayIcon is not null)
        {
            return true;
        }

        try
        {
            var show = (XamlUICommand)Resources["ShowHideWindowCommand"];
            var quit = (XamlUICommand)Resources["QuitCommand"];
            var icon = (TaskbarIcon)Resources["TrayIcon"];
            icon.ForceCreate();
            show.ExecuteRequested += OnShowHideWindowCommandExecuteRequested;
            quit.ExecuteRequested += OnQuitCommandExecuteRequested;
            TrayIcon = icon;
            return true;
        }
        catch (Exception ex)
        {
            Log.Logger.ForContext<App>().Warning(ex, "托盘创建失败，按正常关闭流程处理");
            return false;
        }
    }

    private void ExitApp()
    {
        _exitRequested = true;
        TrayIcon?.Dispose();
        TrayIcon = null;
        _notificationManager?.Unregister();
        _notificationManager = null;

        // 放掉「主界面存活」标记：不放的话后台任务会一直以为前台还在跑，通知就永远不来了.
        _primaryUiMutex?.Dispose();
        _primaryUiMutex = null;

        // 应用退出：停掉媒体代理（释放全部登记与缓存租约、断开在飞下载、等后台循环退出）.
        // 不做这一步的话，进程退出阶段还挂着回环监听和缓存租约，只能靠 ProcessExit 兜底.
        MediaBufferProxyBridge.Shutdown();
        Exit();
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        this.Get<ILogger<App>>().LogError(e.Exception, "Unhandled exception occurred.");
        e.Handled = true;

        // 一旦出现布局循环检测异常，就删除上次选中的功能页，然后重启应用.
        if (e.Message.Contains("Layout cycle detected"))
        {
            SettingsToolkit.DeleteLocalSetting(Models.Constants.SettingNames.LastSelectedFeaturePage);
            this.Get<AppViewModel>().RestartCommand.Execute(default);
        }
    }

    private void OnAppNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        if (args.Arguments.TryGetValue("page", out var type))
        {
            var argsStr = args.Arguments.TryGetValue("args", out var a) ? a : string.Empty;
            if (string.IsNullOrEmpty(argsStr))
            {
                return;
            }

            // 开播提醒带的是 "房间号|主播uid|主播名|头像|标题"，直接开播放器进直播间.
            if (type == "live")
            {
                var parts = argsStr.Split('|', 5);
                if (parts.Length < 1 || !long.TryParse(parts[0], out var roomId) || roomId <= 0)
                {
                    return;
                }

                _dispatcherQueue.TryEnqueue(() =>
                {
                    var title = parts.Length > 4 ? parts[4] : string.Empty;
                    var identifier = new MediaIdentifier(roomId.ToString(), title, default);

                    // 带上主播信息，直播面板的头像/昵称/粉丝数才有东西显示.
                    UserProfile? user = null;
                    if (parts.Length > 3 && Uri.TryCreate(parts[3], UriKind.Absolute, out var faceUri))
                    {
                        var userId = parts.Length > 1 ? parts[1] : string.Empty;
                        var userName = parts.Length > 2 ? parts[2] : string.Empty;
                        user = new UserProfile(userId, userName, new BiliImage(faceUri));
                    }

                    var live = new LiveInformation(identifier, user ?? default!);
                    this.Get<AppViewModel>().OpenPlayerCommand.Execute(new MediaSnapshot(live));
                });
                return;
            }

            _dispatcherQueue.TryEnqueue(() =>
            {
                var identifier = JsonSerializer.Deserialize(argsStr, GlobalSerializeContext.Default.MediaIdentifier);
                if (type == "video")
                {
                    this.Get<AppViewModel>().OpenPlayerCommand.Execute(new MediaSnapshot(new VideoInformation(identifier, default)));
                }
                else if (type == "episode")
                {
                    this.Get<AppViewModel>().OpenPlayerCommand.Execute(new MediaSnapshot(default, new EpisodeInformation(identifier)));
                }
            });
        }
    }

    private void OnQuitCommandExecuteRequested(XamlUICommand sender, ExecuteRequestedEventArgs args)
        => ExitApp();

    private void OnShowHideWindowCommandExecuteRequested(XamlUICommand sender, ExecuteRequestedEventArgs args)
    {
        if (GetMainWindow() is { } main)
        {
            main.Show();
            main.Activate();
        }
    }

    /// <summary>
    /// 启动时回读着色器/超分记忆，便于排查「退出重进后设置丢失」；同时支持一次性预置（诊断用）.
    /// </summary>
    private static void ProbeEnhancementSettings()
    {
        try
        {
            var seedDir = AppContext.BaseDirectory;
            try
            {
                seedDir = Package.Current.InstalledPath;
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "非打包环境，回落执行目录");
            }

            var seedFile = Path.Combine(seedDir, "enhancement_seed.txt");
            if (File.Exists(seedFile))
            {
                var seed = File.ReadAllText(seedFile).Trim();
                if (!string.IsNullOrEmpty(seed))
                {
                    SettingsToolkit.WriteLocalSetting(SettingNames.Anime4KMode, seed);
                }

                File.Delete(seedFile);
            }

            ApplyEnhancementEnvOverrides();

            var anime4k = SettingsToolkit.ReadLocalSetting(SettingNames.Anime4KMode, string.Empty);
            var artcnn = SettingsToolkit.ReadLocalSetting(SettingNames.ArtCNNMode, string.Empty);
            var nnedi3 = SettingsToolkit.ReadLocalSetting(SettingNames.Nnedi3Mode, string.Empty);
            var ravu = SettingsToolkit.ReadLocalSetting(SettingNames.RavuMode, string.Empty);
            var vsr = SettingsToolkit.ReadLocalSetting(SettingNames.NvidiaVsrScale, string.Empty);
            var remember = SettingsToolkit.ReadLocalSetting(SettingNames.RememberPlaybackEnhancements, true);
            Serilog.Log.Information(
                "启动读取播放增强记忆：记住={Remember} Anime4K={Anime4K} ArtCNN={ArtCNN} NNEDI3={Nnedi3} RAVU={Ravu} VSR={Vsr}",
                remember,
                anime4k,
                artcnn,
                nnedi3,
                ravu,
                vsr);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "读取播放增强记忆失败");
        }
    }

    /// <summary>
    /// 诊断/自动化入口：菜单点不进去时用环境变量直接预置 RIFE/VSR 场景的播放增强设置（t124 用）.
    /// 未设变量时零行为差异.
    /// <para>
    /// <c>BILICOPILOT_ENHANCE_VSR</c> = <c>x1_5 | x2_0 | x3_0 | x4_0 | none</c>（写 NvidiaVsrScale）;
    /// <c>BILICOPILOT_ENHANCE_RIFE</c> = <c>rife | mpv | off</c>（写 FrameInterpolation）;
    /// <c>BILICOPILOT_ENHANCE_RIFE_FACTOR</c> = <c>X1_5 | X2 | X3 | X4</c>（可选，写 FrameInterpolationFactor）.
    /// </para>
    /// <para>
    /// 变量值先过 <see cref="Enum.TryParse{TEnum}(string, bool, out TEnum)"/> 校验（大小写不敏感），
    /// 值不合法只记一行警告、不覆盖已有设置；写进去的值走的是既有「记住播放增强 → 载入后恢复」链路.
    /// </para>
    /// </summary>
    private static void ApplyEnhancementEnvOverrides()
    {
        var vsrRaw = Environment.GetEnvironmentVariable("BILICOPILOT_ENHANCE_VSR");
        var rifeRaw = Environment.GetEnvironmentVariable("BILICOPILOT_ENHANCE_RIFE");
        var factorRaw = Environment.GetEnvironmentVariable("BILICOPILOT_ENHANCE_RIFE_FACTOR");
        var preScaleRaw = Environment.GetEnvironmentVariable("BILICOPILOT_ENHANCE_RIFE_PRESCALE");
        if (string.IsNullOrWhiteSpace(vsrRaw) && string.IsNullOrWhiteSpace(rifeRaw) && string.IsNullOrWhiteSpace(factorRaw) && string.IsNullOrWhiteSpace(preScaleRaw))
        {
            return;
        }

        if (!SettingsToolkit.ReadLocalSetting(SettingNames.RememberPlaybackEnhancements, true))
        {
            //「记住播放增强」关着时，恢复流程先把各项清成 None 再返回：要跑增强场景必须先把记忆打开.
            SettingsToolkit.WriteLocalSetting(SettingNames.RememberPlaybackEnhancements, true);
            Serilog.Log.Information("增强环境变量覆盖：已打开「记住播放增强」（原本关闭，恢复流程会直接跳过）");
        }

        if (!string.IsNullOrWhiteSpace(vsrRaw))
        {
            if (Enum.TryParse<VsrScale>(vsrRaw.Trim(), ignoreCase: true, out var vsr))
            {
                SettingsToolkit.WriteLocalSetting(SettingNames.NvidiaVsrScale, vsr.ToString());
            }
            else
            {
                Serilog.Log.Warning(
                    "增强环境变量覆盖：BILICOPILOT_ENHANCE_VSR={Value} 不是合法档位（x1_5/x2_0/x3_0/x4_0/none），忽略",
                    vsrRaw);
            }
        }

        if (!string.IsNullOrWhiteSpace(rifeRaw))
        {
            if (Enum.TryParse<FrameInterpolationMode>(rifeRaw.Trim(), ignoreCase: true, out var mode))
            {
                SettingsToolkit.WriteLocalSetting(SettingNames.FrameInterpolation, mode.ToString());
            }
            else
            {
                Serilog.Log.Warning(
                    "增强环境变量覆盖：BILICOPILOT_ENHANCE_RIFE={Value} 不是合法模式（rife/mpv/off），忽略",
                    rifeRaw);
            }
        }

        if (!string.IsNullOrWhiteSpace(factorRaw))
        {
            if (Enum.TryParse<FrameInterpolationFactor>(factorRaw.Trim(), ignoreCase: true, out var factor))
            {
                SettingsToolkit.WriteLocalSetting(SettingNames.FrameInterpolationFactor, factor.ToString());
            }
            else
            {
                Serilog.Log.Warning(
                    "增强环境变量覆盖：BILICOPILOT_ENHANCE_RIFE_FACTOR={Value} 不是合法倍数（X1_5/X2/X3/X4），忽略",
                    factorRaw);
            }
        }

        if (!string.IsNullOrWhiteSpace(preScaleRaw))
        {
            // RIFE 预处理高度：0=原始分辨率（4K 源就是 3840x2160、scale=1.000，推理 3.5s 量级），
            // 720/540=先缩再补帧（lua 里 scale = TARGET_H / 源高）. 菜单里能选但自动化点不进去
            // （UIA 整树枚举会崩，t106），所以给 t124/t134 的协同测试补这个环境变量入口.
            if (int.TryParse(preScaleRaw.Trim(), out var height) && height is 0 or 540 or 720)
            {
                SettingsToolkit.WriteLocalSetting(
                    SettingNames.FrameInterpolationPreScale,
                    height.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Serilog.Log.Information(
                    "增强环境变量覆盖：FrameInterpolationPreScale={Height}（0=原始分辨率；4K 源要压到 720 推理必须设这里，否则 scale=1.000）",
                    height);
            }
            else
            {
                Serilog.Log.Warning(
                    "增强环境变量覆盖：BILICOPILOT_ENHANCE_RIFE_PRESCALE={Value} 不是合法值（0/540/720），忽略",
                    preScaleRaw);
            }
        }
    }

    /// <summary>
    /// 每天从上游同步一次画质解锁服务器（关闭功能或未到时间则跳过）.
    /// </summary>
    private static async Task SyncQualityUnlockIfNeededAsync()
    {
        try
        {
            if (!Services.QualityUnlockService.IsEnabled || !Services.QualityUnlockService.NeedSync)
            {
                return;
            }

            var logger = GlobalDependencies.Kernel.GetRequiredService<Microsoft.Extensions.Logging.ILogger<App>>();
            await Services.QualityUnlockService.SyncAsync(logger);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "画质解锁服务器同步失败");
        }
    }

    /// <summary>
    /// 每天刷新一次 CDN 节点池（关闭 CDN 替换或未到时间则跳过）.
    /// </summary>
    private static async Task SyncCdnPoolIfNeededAsync()
    {
        try
        {
            if (!Services.CdnAccelerator.IsEnabled || !Services.CdnPoolService.NeedSync)
            {
                return;
            }

            var logger = GlobalDependencies.Kernel.GetRequiredService<Microsoft.Extensions.Logging.ILogger<App>>();
            await Services.CdnPoolService.SyncAsync(logger);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "CDN 节点池同步失败");
        }
    }
}








