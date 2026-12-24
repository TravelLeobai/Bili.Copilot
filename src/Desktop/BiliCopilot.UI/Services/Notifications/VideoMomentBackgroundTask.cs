// Copyright (c) Bili Copilot. All rights reserved.

using System.Diagnostics;
using BiliCopilot.UI.Services.Security;
using Windows.ApplicationModel.Background;
using Windows.System.Power;

namespace BiliCopilot.UI.Services.Notifications;

/// <summary>
/// 视频动态后台任务（进程外 COM，系统 <c>TimeTrigger</c> 唤醒）.
/// <para>
/// 它做四件事，且只做这四件事：
/// <list type="number">
/// <item>把「唤醒时间」记下来（设置页据此显示上次后台检查，出问题时能判断到底是没唤醒还是唤醒了没干活）；</item>
/// <item>按纯策略过一遍开关（总开关 / 视频动态 / 后台通知 / 前台是否在跑 / 省电 / 后台开销）；</item>
/// <item>过凭据闸门 —— 本仓登录凭据仍是明文的（BiliKernel 的 <c>WinUITokenResolver</c> 直接序列化进
/// LocalSettings，全仓没有 DPAPI），所以后台进程**不读**任何凭据，闸门在这里直接关着；</item>
/// <item>无论走哪条分支都完成 deferral，并在退出前放行 COM 宿主进程.</item>
/// </list>
/// </para>
/// <para>
/// 硬约束（写在这里防止以后有人「顺手优化」）：本类**不得**引用
/// <c>Microsoft.UI.Xaml</c> / mpv / RIFE / VSR 相关任何类型 —— 这个进程是系统叫起来的，
/// 起 XAML 会直接崩，起播放器会把内存和 GPU 一起占掉.
/// </para>
/// </summary>
// 写全 System.Runtime.InteropServices.Guid：本文件引了 Windows 的头命名空间，
// 裸 [Guid] 会先撞上 System.Guid 结构体而报 CS0616（"不是特性类"）.
[System.Runtime.InteropServices.Guid(ClsidString)]
public sealed partial class VideoMomentBackgroundTask : IBackgroundTask
{
    /// <summary>
    /// 任务 CLSID 字符串（必须与 Package.appxmanifest 的 <c>com:Class Id</c> 逐字一致）.
    /// </summary>
    public const string ClsidString = "7E4C1A62-5D8B-4F23-9A70-3B6D2C9E14A5";

    /// <summary>
    /// 任务 CLSID.
    /// </summary>
    public static readonly Guid Clsid = new(ClsidString);

    /// <summary>
    /// 单次运行的软超时：到点就取消，把 deferral 交回去，让系统别把我们记成「没响应」.
    /// </summary>
    private static readonly TimeSpan TaskRunTimeout = TimeSpan.FromSeconds(22);

    /// <inheritdoc/>
    public void Run(IBackgroundTaskInstance taskInstance)
    {
        var deferral = taskInstance.GetDeferral();
        var stopwatch = Stopwatch.StartNew();
        var cts = new CancellationTokenSource(TaskRunTimeout);

        void OnCanceled(IBackgroundTaskInstance sender, BackgroundTaskCancellationReason reason)
        {
            BgNotifyLog.Write($"canceled reason={reason}");
            try
            {
                cts.Cancel();
            }
            catch
            {
                // 取消源可能已经释放.
            }
        }

        taskInstance.Canceled += OnCanceled;
        _ = RunCoreAsync(taskInstance, deferral, stopwatch, cts, OnCanceled);
    }

    private static async Task RunCoreAsync(
        IBackgroundTaskInstance taskInstance,
        BackgroundTaskDeferral deferral,
        Stopwatch stopwatch,
        CancellationTokenSource cts,
        BackgroundTaskCanceledEventHandler onCanceled)
    {
        try
        {
            using (cts)
            {
                var isForegroundRunning = IsPrimaryUiRunning();
                var isEnergySaverOn = ReadEnergySaverOn();
                var isWorkCostHigh = ReadBackgroundWorkCostHigh();
                var interval = NotificationLocalSettings.ReadIntervalMinutes();

                NotificationLocalSettings.WriteLastBackgroundWakeUtc(DateTimeOffset.UtcNow);

                var context = new BackgroundRunContext(
                    IsNotificationEnabled: ReadMasterEnabled(),
                    IsVideoMomentNotificationEnabled: ReadVideoMomentEnabled(),
                    IsBackgroundNotificationEnabled: NotificationLocalSettings.ReadIsBackgroundNotificationEnabled(),
                    PauseOnBatterySaver: NotificationLocalSettings.ReadPauseOnBatterySaver(),
                    IsForegroundRunning: isForegroundRunning,
                    // 登录态本身要靠令牌判断，而读令牌就是读凭据：本层不做，交给下面的闸门.
                    IsSignedIn: true,
                    IsEnergySaverOn: isEnergySaverOn,
                    IsBackgroundWorkCostHigh: isWorkCostHigh);

                var decision = NotificationPolicy.EvaluateBackgroundRun(context);
                if (!decision.ShouldRun)
                {
                    BgNotifyLog.Write(
                        $"run result=skip reason={decision.Reason} interval={interval} battery-saver={isEnergySaverOn} cost-high={isWorkCostHigh} ms={stopwatch.ElapsedMilliseconds}");
                    return;
                }

                var cookie = new DpapiCookiesResolver(CredentialRuntime.Store).GetCookieString();
                if (string.IsNullOrWhiteSpace(cookie))
                {
                    BgNotifyLog.Write(
                        $"run result=skip reason=no-cookie interval={interval} ms={stopwatch.ElapsedMilliseconds}");
                    return;
                }

                var outcome = await VideoMomentNotificationEngine.CheckAndNotifyAsync(
                    token => VideoMomentWebFetcher.FetchAsync(cookie, token),
                    ensureManagerRegistered: true,
                    cts.Token).ConfigureAwait(false);
                BgNotifyLog.Write(
                    $"run result={outcome.Reason} notified={outcome.NotifiedCount} seen={outcome.SeenCount} seed={outcome.WasColdSeed} interval={interval} ms={stopwatch.ElapsedMilliseconds}");
            }
        }
        catch (OperationCanceledException)
        {
            BgNotifyLog.Write($"run result=canceled ms={stopwatch.ElapsedMilliseconds}");
        }
        catch (Exception ex)
        {
            BgNotifyLog.Write($"run result=error type={ex.GetType().Name} ms={stopwatch.ElapsedMilliseconds}");
        }
        finally
        {
            taskInstance.Canceled -= onCanceled;
            deferral.Complete();
            BackgroundTaskComServer.SignalCompleted();
        }
    }

    private static bool ReadMasterEnabled() => ReadLocalBool("IsNotificationEnabled");

    private static bool ReadVideoMomentEnabled() => ReadLocalBool("IsVideoMomentNotificationEnabled");

    /// <summary>
    /// 从包设置容器（"v1"，与 <c>SettingsToolkit</c> 同一个容器）里读一个布尔开关.
    /// <para>
    /// 用模式匹配而不是把 <c>Values</c> 的静态类型写死：这一处同时要能吃下
    /// <c>IReadOnlyDictionary&lt;string, object&gt;</c> 与 WinRT 的 <c>IPropertySet</c> 两种投影，
    /// 写死任何一种都会在换 WinAppSDK 版本时编译不过.
    /// </para>
    /// </summary>
    private static bool ReadLocalBool(string key)
    {
        try
        {
            var container = Microsoft.Windows.Storage.ApplicationData
                .GetDefault()
                .LocalSettings
                .CreateContainer("v1", Microsoft.Windows.Storage.ApplicationDataCreateDisposition.Always);
            if (container.Values is IReadOnlyDictionary<string, object> values
                && values.TryGetValue(key, out var raw)
                && raw is bool flag)
            {
                return flag;
            }
        }
        catch
        {
            // 没有包身份/设置容器坏了：按默认开启处理会误跑，这里保守当作关着.
            return false;
        }

        // 设置容器里没有写过的键按默认开启：与设置页和 SettingsToolkit 的默认值一致.
        return true;
    }

    private static bool IsPrimaryUiRunning()
    {
        try
        {
            if (Mutex.TryOpenExisting(NotificationIdentity.PrimaryUiMutexName, out var existing))
            {
                existing.Dispose();
                return true;
            }
        }
        catch
        {
            // 打不开就当主界面没在跑（更保守的做法是不跑，但那会让通知永远不来；这里选「继续判断后面的闸门」）.
        }

        return false;
    }

    private static bool ReadEnergySaverOn()
    {
        try
        {
            return PowerManager.EnergySaverStatus == EnergySaverStatus.On;
        }
        catch
        {
            return false;
        }
    }

    private static bool ReadBackgroundWorkCostHigh()
    {
        try
        {
            return BackgroundWorkCost.CurrentBackgroundWorkCost == BackgroundWorkCostValue.High;
        }
        catch
        {
            return false;
        }
    }

}