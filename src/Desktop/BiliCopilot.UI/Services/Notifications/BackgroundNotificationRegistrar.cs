// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.Windows.AppNotifications;
using Serilog;
using Windows.ApplicationModel.Background;
using Windows.System.Power;
using WinAppSdkBackgroundTaskBuilder = Microsoft.Windows.ApplicationModel.Background.BackgroundTaskBuilder;

namespace BiliCopilot.UI.Services.Notifications;

/// <summary>
/// 系统侧的探测结果快照（给策略判定与设置页文案用）.
/// </summary>
/// <param name="NotificationSetting">系统通知开关状态.</param>
/// <param name="IsBackgroundAccessKnown">后台权限是否读得到.</param>
/// <param name="BackgroundAccess">后台权限状态.</param>
/// <param name="EnergySaverStatus">节能模式状态.</param>
/// <param name="IsTaskRegistered">我们的任务当前是否已注册.</param>
internal readonly record struct NotificationSystemStatusSnapshot(
    AppNotificationSetting NotificationSetting,
    bool IsBackgroundAccessKnown,
    BackgroundAccessStatus BackgroundAccess,
    EnergySaverStatus EnergySaverStatus,
    bool IsTaskRegistered);

/// <summary>
/// 系统托管后台任务的**注册器**：登记 / 注销 / 查询系统权限.
/// <para>
/// 只有前台进程会调它（后台进程没有设置页，也不需要改自己的注册）.
/// 所有会抛的 WinRT 调用都包了 try：应用在没包身份的场景（设计器、单元测试宿主）里
/// 打开设置页不该炸.
/// </para>
/// </summary>
internal static class BackgroundNotificationRegistrar
{
    /// <summary>
    /// 任务名：注销时按名字遍历 <see cref="BackgroundTaskRegistration.AllTasks"/> 找它.
    /// </summary>
    public const string TaskName = "BiliCopilot.VideoMomentBackgroundTask";

    private static readonly SemaphoreSlim SyncLock = new(1, 1);

    /// <summary>
    /// 让系统里的注册与当前设置对齐（幂等）.
    /// <para>
    /// 触发条件：设置页改动、账号切换、启动时的一次性对齐。
    /// 判据是「开关状态 + 已注册间隔」：间隔没变且任务还在就原样保留，
    /// 免得每次改个无关设置都先注销再注册，把系统的任务统计打乱.
    /// </para>
    /// </summary>
    /// <param name="isSignedIn">当前是否登录（未登录必须注销：没有账号就没有「关注的动态」）.</param>
    /// <returns>系统后台权限状态.</returns>
    public static async Task<BackgroundAccessStatus> SyncRegistrationAsync(bool isSignedIn)
    {
        await SyncLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var masterEnabled = ReadBoolSetting("IsNotificationEnabled");
            var videoEnabled = ReadBoolSetting("IsVideoMomentNotificationEnabled");
            var bgEnabled = NotificationLocalSettings.ReadIsBackgroundNotificationEnabled();
            var intervalMinutes = NotificationLocalSettings.ReadIntervalMinutes();
            Log.Information(
                "BgNotify | sync start signedIn={SignedIn} master={Master} video={Video} background={Background} interval={Interval}",
                isSignedIn,
                masterEnabled,
                videoEnabled,
                bgEnabled,
                intervalMinutes);

            if (!isSignedIn || !masterEnabled || !videoEnabled || !bgEnabled)
            {
                var reason = !isSignedIn
                    ? "signed-out"
                    : !masterEnabled
                        ? "master-disabled"
                        : !videoEnabled
                            ? "video-disabled"
                            : "background-disabled";
                UnregisterCore(reason);
                return QueryAccessStatusSafe();
            }

            var access = BackgroundAccessStatus.Unspecified;
            try
            {
                access = await BackgroundExecutionManager.RequestAccessAsync();
            }
            catch (Exception ex)
            {
                Log.Warning("BgNotify | request-access failed ({ErrorType})", ex.GetType().Name);
                return BackgroundAccessStatus.Unspecified;
            }

            Log.Information("BgNotify | request-access result={Access}", access);
            if (access is BackgroundAccessStatus.DeniedByUser or BackgroundAccessStatus.DeniedBySystemPolicy)
            {
                // Windows 可能返回 DeniedByUser 但仍允许注册全信任 COM 后台任务；
                // 继续尝试注册，真正被策略拦截时 Register 会抛错并记录 HRESULT.
                Log.Warning("BgNotify | access denied by system, trying full-trust registration anyway");
            }

            var existing = FindExistingTask();
            if (existing is not null && NotificationLocalSettings.ReadRegisteredIntervalMinutes() == intervalMinutes)
            {
                Log.Information("BgNotify | kept interval={Interval} access={Access}", intervalMinutes, access);
                return access;
            }

            if (existing is not null)
            {
                existing.Unregister(cancelTask: false);
            }

            var builder = new WinAppSdkBackgroundTaskBuilder
            {
                Name = TaskName,
            };
            builder.SetTaskEntryPointClsid(VideoMomentBackgroundTask.Clsid);
            builder.SetTrigger(new TimeTrigger((uint)intervalMinutes, oneShot: false));
            builder.AddCondition(new SystemCondition(SystemConditionType.InternetAvailable));
            _ = builder.Register();

            NotificationLocalSettings.WriteRegisteredIntervalMinutes(intervalMinutes);
            Log.Information("BgNotify | registered interval={Interval} access={Access}", intervalMinutes, access);
            return access;
        }
        catch (Exception ex)
        {
            Log.Warning("BgNotify | register failed ({ErrorType}) hr=0x{HR:X8} msg={Message}", ex.GetType().Name, ex.HResult, ex.Message);
            return QueryAccessStatusSafe();
        }
        finally
        {
            _ = SyncLock.Release();
        }
    }

    /// <summary>
    /// 注销系统里的任务（登出、关开关、账号切换都走这里）.
    /// </summary>
    /// <param name="reason">原因，写日志.</param>
    public static void Unregister(string reason)
    {
        if (!SyncLock.Wait(TimeSpan.FromSeconds(5)))
        {
            Log.Warning("BgNotify | unregister skipped (lock busy) reason={Reason}", reason);
            return;
        }

        try
        {
            UnregisterCore(reason);
        }
        finally
        {
            _ = SyncLock.Release();
        }
    }

    /// <summary>
    /// 查系统通知/后台权限状态（设置页展示用；纯读取，不改注册）.
    /// </summary>
    /// <returns>状态快照.</returns>
    public static NotificationSystemStatusSnapshot QuerySystemStatus()
    {
        var notificationSetting = AppNotificationSetting.Enabled;
        try
        {
            notificationSetting = AppNotificationManager.Default.Setting;
        }
        catch
        {
            notificationSetting = AppNotificationSetting.Enabled;
        }

        var accessKnown = false;
        var access = BackgroundAccessStatus.Unspecified;
        try
        {
            access = BackgroundExecutionManager.GetAccessStatus();
            accessKnown = true;
        }
        catch
        {
            accessKnown = false;
        }

        var energySaver = EnergySaverStatus.Off;
        try
        {
            energySaver = PowerManager.EnergySaverStatus;
        }
        catch
        {
            energySaver = EnergySaverStatus.Off;
        }

        return new NotificationSystemStatusSnapshot(
            notificationSetting,
            accessKnown,
            access,
            energySaver,
            FindExistingTask() is not null);
    }

    private static bool ReadBoolSetting(string key)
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

            // 与 SettingsPageViewModel / SettingsToolkit 的默认值保持一致：总开关与视频动态提醒默认开启.
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void UnregisterCore(string reason)
    {
        var removed = false;
        try
        {
            foreach (var entry in BackgroundTaskRegistration.AllTasks)
            {
                if (string.Equals(entry.Value.Name, TaskName, StringComparison.Ordinal))
                {
                    entry.Value.Unregister(cancelTask: false);
                    removed = true;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning("BgNotify | unregister failed ({ErrorType})", ex.GetType().Name);
        }

        // 间隔也清掉：下次注册必须重新走一遍，不能因为「记录说已注册」就跳过.
        NotificationLocalSettings.WriteRegisteredIntervalMinutes(0);
        if (removed)
        {
            Log.Information("BgNotify | unregistered reason={Reason}", reason);
        }
    }

    private static IBackgroundTaskRegistration? FindExistingTask()
    {
        try
        {
            foreach (var entry in BackgroundTaskRegistration.AllTasks)
            {
                if (string.Equals(entry.Value.Name, TaskName, StringComparison.Ordinal))
                {
                    return entry.Value;
                }
            }
        }
        catch
        {
            // 没包身份时 AllTasks 会抛；当作没注册.
        }

        return null;
    }

    private static BackgroundAccessStatus QueryAccessStatusSafe()
    {
        try
        {
            return BackgroundExecutionManager.GetAccessStatus();
        }
        catch
        {
            return BackgroundAccessStatus.Unspecified;
        }
    }
}