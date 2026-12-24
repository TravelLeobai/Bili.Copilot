// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;

namespace BiliCopilot.UI.Services.Notifications;

/// <summary>
/// 通知相关设置的**跨进程**读写入口.
/// <para>
/// 为什么不用 <c>SettingsToolkit</c>（LocalSettings/"v1" 容器）：
/// <list type="bullet">
/// <item>后台任务在**另一个进程**里跑，那里没有 DI 容器，<c>SettingsToolkit</c> 一拍就抛
/// （它走 <c>GlobalDependencies.Kernel</c>）；</item>
/// <item>更早的版本把通知基线写在 LocalSettings 里，包设置容器一旦出问题会连累登录令牌
/// （见 <see cref="AppStateStore"/> 的类注释），所以这类高频小状态本来就该待在文件里.</item>
/// </list>
/// 于是：新开关与基线统一落 <see cref="AppStateStore"/>（LocalState/app-state.json），
/// 前台与后台都能直接读，且不需要任何 WinRT 应用数据 API.
/// </para>
/// <para>
/// 基线键沿用旧版的 <c>LastTenMomentIds</c>，所以升级上来的用户第一次打开后台通知时
/// 不会因为「没有基线」而被当成冷启动重新刷一遍（旧版早有基线）.
/// </para>
/// </summary>
internal static class NotificationLocalSettings
{
    private const string EnabledKey = "BgNotify.Enabled";
    private const string IntervalKey = "BgNotify.IntervalMinutes";
    private const string PauseOnBatterySaverKey = "BgNotify.PauseOnBatterySaver";
    private const string RegisteredIntervalKey = "BgNotify.RegisteredIntervalMinutes";
    private const string LastWakeKey = "BgNotify.LastWakeUtc";

    private static string SeenIdsKey => SettingNames.LastTenMomentIds.ToString();

    /// <summary>
    /// 「关闭应用后后台通知」是否开启.
    /// <para>默认开启：系统只在用户打开通知总开关与视频动态提醒后才会调度后台任务；
    /// 用户仍可在设置页单独关闭.</para>
    /// </summary>
    public static bool ReadIsBackgroundNotificationEnabled()
    {
        AppStateStore.Reload();
        return AppStateStore.GetBool(EnabledKey, true);
    }

    /// <summary>
    /// 写「关闭应用后后台通知」开关.
    /// </summary>
    /// <param name="value">是否开启.</param>
    public static void WriteIsBackgroundNotificationEnabled(bool value)
    {
        AppStateStore.Reload();
        AppStateStore.Set(EnabledKey, value);
    }

    /// <summary>
    /// 检查间隔（分钟），已经吸附到允许档位.
    /// </summary>
    public static int ReadIntervalMinutes()
    {
        AppStateStore.Reload();
        return NotificationPolicy.NormalizeIntervalMinutes(
            AppStateStore.GetInt(IntervalKey, NotificationPolicy.DefaultIntervalMinutes));
    }

    /// <summary>
    /// 写检查间隔（分钟）.
    /// </summary>
    /// <param name="minutes">分钟数，会被归一化.</param>
    public static void WriteIntervalMinutes(int minutes)
    {
        AppStateStore.Reload();
        AppStateStore.Set(IntervalKey, NotificationPolicy.NormalizeIntervalMinutes(minutes));
    }

    /// <summary>
    /// 省电模式时是否暂停后台检查（默认开启：宁可少一条通知，也不跟系统电源策略对着干）.
    /// </summary>
    public static bool ReadPauseOnBatterySaver()
    {
        AppStateStore.Reload();
        return AppStateStore.GetBool(PauseOnBatterySaverKey, true);
    }

    /// <summary>
    /// 写「省电模式时暂停」.
    /// </summary>
    /// <param name="value">是否暂停.</param>
    public static void WritePauseOnBatterySaver(bool value)
    {
        AppStateStore.Reload();
        AppStateStore.Set(PauseOnBatterySaverKey, value);
    }

    /// <summary>
    /// 读已读动态 Id 基线.
    /// </summary>
    /// <returns>已读 Id 表.</returns>
    public static IReadOnlyList<string> ReadSeenMomentIds()
    {
        AppStateStore.Reload();
        return NotificationPolicy.ParseSeenMomentIds(AppStateStore.GetString(SeenIdsKey));
    }

    /// <summary>
    /// 写已读动态 Id 基线（调用方需持有通知检查锁）.
    /// </summary>
    /// <param name="ids">Id 表.</param>
    public static void WriteSeenMomentIds(IReadOnlyList<string> ids)
    {
        AppStateStore.Reload();
        AppStateStore.Set(SeenIdsKey, NotificationPolicy.FormatSeenMomentIds(ids));
    }

    /// <summary>
    /// 已经注册到系统的任务间隔（0 表示没注册）；用来判断「设置改了要不要重注册」.
    /// </summary>
    public static int ReadRegisteredIntervalMinutes()
    {
        AppStateStore.Reload();
        return AppStateStore.GetInt(RegisteredIntervalKey);
    }

    /// <summary>
    /// 记录已注册的任务间隔.
    /// </summary>
    /// <param name="minutes">分钟数；0 表示已注销.</param>
    public static void WriteRegisteredIntervalMinutes(int minutes)
    {
        AppStateStore.Reload();
        AppStateStore.Set(RegisteredIntervalKey, minutes);
    }

    /// <summary>
    /// 最近一次后台任务唤醒时间（UTC，ISO-8601）；没有记录时返回 <c>null</c>.
    /// </summary>
    public static DateTimeOffset? ReadLastBackgroundWakeUtc()
    {
        AppStateStore.Reload();
        var raw = AppStateStore.GetString(LastWakeKey);
        return DateTimeOffset.TryParse(raw, out var value) ? value : null;
    }

    /// <summary>
    /// 记录一次后台任务唤醒（后台进程唯一允许写的状态，不含任何账号信息）.
    /// </summary>
    /// <param name="when">唤醒时间.</param>
    public static void WriteLastBackgroundWakeUtc(DateTimeOffset when)
    {
        AppStateStore.Reload();
        AppStateStore.Set(LastWakeKey, when.ToString("O"));
    }
}