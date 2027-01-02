// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Diagnostics;
using BiliCopilot.UI.Services.Notifications;
using Microsoft.UI.Dispatching;
using AppInstance = Microsoft.Windows.AppLifecycle.AppInstance;
using WinRT;

namespace BiliCopilot.UI;

/// <summary>
/// 自定义入口点：把系统托管后台任务的 COM 激活挡在 WinUI XAML **之前**，
/// 并在同一个位置补上单实例重定向.
/// <para>
/// 同一个 exe 承担三种启动：
/// <list type="bullet">
/// <item><c>com:ExeServer Arguments="-RegisterForBGTaskServer"</c> → 系统来要后台任务：
/// 这时**一行 XAML 都不能碰**（起了 <c>Application.Start</c> 就得有消息泵和 DispatcherQueue，
/// 而这段进程只活几十秒、只跑一个 COM 类厂）；</item>
/// <item>用户点图标 / toast 激活，且已有实例在跑 → 重定向给主实例后立刻退出；</item>
/// <item>主实例 → 正常起 WinUI（走 <c>App</c>）。</item>
/// </list>
/// </para>
/// <para>
/// 单实例判断必须在这里做，不能只放 <c>App.OnLaunched</c>：WinUI 应用默认多实例，
/// 微软文档也要求「越早越好，在任何窗口创建之前」。只放 OnLaunched 时，第二个进程
/// 会先完成 XAML 初始化与依赖注入，再走 <c>Current.Exit()</c>，实测十几秒都退不干净
/// （2026-12-07 真机复现：连开两次有 2 个 <c>BiliCopilot.UI.exe</c> 并存）。
/// </para>
/// </summary>
public static class Program
{
    private const string InstanceKey = "Richasy.BiliCopilot";

    /// <summary>
    /// 进程入口.
    /// </summary>
    /// <param name="args">命令行参数（清单里的 <c>com:ExeServer Arguments</c> 会原样出现在这里）.</param>
    [STAThread]
    private static void Main(string[] args)
    {
        ComWrappersSupport.InitializeComWrappers();

        // t185：启动期预热（runtime#132352 的 workaround + 我们自己的静态类 cctor）.
        // 必须在 InitializeComWrappers 之后、Application.Start 之前.
        WarmUpRuntimeStatics();

        // 后台 COM 宿主优先级最高：它没有 UI，也不该去找主实例，更不能被重定向带走。
        if (args is not null
            && args.Any(a => string.Equals(a, BackgroundTaskComServer.ServerArgument, StringComparison.OrdinalIgnoreCase)))
        {
            BackgroundTaskComServer.Run(VideoMomentBackgroundTask.Clsid);
            return;
        }

        if (TryRedirectToPrimaryInstance())
        {
            return;
        }

        // t210：env 门控的 FirstChanceException 诊断（BILICOPILOT_DIAG_FCE=1 才订阅；未设时零影响）.
        FirstChanceExceptionDiagnostics.InstallIfEnabled();

        // WinAppSDK 2.7.1-experimental：XamlOptionalChanges 是进程级状态，XAML 初始化时自动锁定，
        // 因此必须在 Application.Start 之前、主线程上调用一次。后台 COM 宿主与重定向分支已提前 return，
        // 不会在没起 XAML 的进程里碰 XAML 状态.
        Services.WinAppSdkOptionalChanges.Apply();

        Microsoft.UI.Xaml.Application.Start(static p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
    }

    /// <summary>
    /// 启动期预热两件东西（t185）:
    /// <list type="number">
    /// <item>runtime#132352 的 workaround：NativeAOT 下 <c>FindReferenceTargetsCallback</c> 的 cctor
    /// 若在 GC callout（RestrictedCallouts）里懒触发会分配内存 → WinUI 3 随机冻结/死锁。
    /// 在 <c>InitializeComWrappers()</c> 之后、<c>Application.Start</c> 之前强制跑它的 cctor；
    /// 类型名随 runtime 版本可能变，拿不到就记一条日志跳过，不抛异常.</item>
    /// <item><see cref="Services.StartupStaticWarmup"/>（CdnAccelerator/QualityUnlockService 的
    /// HttpClient）：原来在 <c>[ModuleInitializer]</c> 里，runtime#107699——模块加载期起线程/计时器
    /// 会重入 InitializeRuntime 死锁——改成在这里显式调一次.</item>
    /// </list>
    /// </summary>
    private static void WarmUpRuntimeStatics()
    {
        try
        {
            var callbackType = Type.GetType("System.Runtime.InteropServices.FindReferenceTargetsCallback, System.Private.CoreLib");
            if (callbackType is null)
            {
                Serilog.Log.Warning("AOT 预热：找不到 System.Runtime.InteropServices.FindReferenceTargetsCallback（runtime 类型名变了？workaround 跳过）");
            }
            else
            {
                System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(callbackType.TypeHandle);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "AOT 预热：FindReferenceTargetsCallback 的 cctor 预热失败（忽略）");
        }

        try
        {
            Services.StartupStaticWarmup.Run();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "AOT 预热：StartupStaticWarmup.Run 失败（忽略）");
        }
    }

    /// <summary>
    /// 已有主实例就把本次激活重定向过去并结束本进程.
    /// </summary>
    /// <returns>true 表示已经重定向，调用方应直接退出.</returns>
    private static bool TryRedirectToPrimaryInstance()
    {
        try
        {
            var primary = AppInstance.FindOrRegisterForKey(InstanceKey);
            if (primary.IsCurrent)
            {
                return false;
            }

            var activatedArgs = AppInstance.GetCurrent().GetActivatedEventArgs();

            // RedirectActivationToAsync 必须在别的线程上跑：STA 线程同步等它会死锁
            // （重定向要等主实例的 DispatcherQueue 处理完激活）。
            using var redirectCompleted = new SemaphoreSlim(0, 1);
            _ = Task.Run(async () =>
            {
                try
                {
                    await primary.RedirectActivationToAsync(activatedArgs);
                }
                finally
                {
                    redirectCompleted.Release();
                }
            });

            // 上限 5 秒：重定向失败也不能把第二个进程挂在这里变成僵尸。
            _ = redirectCompleted.Wait(TimeSpan.FromSeconds(5));
            return true;
        }
        catch (Exception)
        {
            // 拿不到实例信息就按「本进程是主实例」继续启动，宁可多一个窗口也不要起不来。
            return false;
        }
    }
}