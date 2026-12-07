// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services.Notifications;

/// <summary>
/// 一条候选视频动态（已经摊平成发通知需要的最小字段集）.
/// </summary>
/// <param name="Id">动态 Id，去重唯一依据.</param>
/// <param name="Title">视频标题.</param>
/// <param name="Publisher">UP 主昵称.</param>
/// <param name="CoverUri">封面地址（可为空）.</param>
/// <param name="AvatarUri">头像地址（可为空）.</param>
/// <param name="PageType">跳转页类型（video / episode）.</param>
/// <param name="Arguments">跳转参数（序列化后的媒体标识）.</param>
internal readonly record struct VideoMomentCandidate(
    string Id,
    string Title,
    string Publisher,
    string? CoverUri,
    string? AvatarUri,
    string PageType,
    string Arguments);

/// <summary>
/// 一次「该推哪几条」的选择结果.
/// </summary>
/// <param name="ToNotify">本次要发的动态（最多 <see cref="NotificationPolicy.MaxNotificationsPerRun"/> 条）.</param>
/// <param name="NextSeenIds">写完基线之后的已读 Id 表.</param>
/// <param name="IsColdSeed">本次是否只是建立基线（冷启动，不发通知）.</param>
internal readonly record struct VideoMomentSelectionResult(
    IReadOnlyList<VideoMomentCandidate> ToNotify,
    IReadOnlyList<string> NextSeenIds,
    bool IsColdSeed);

/// <summary>
/// 一次后台/前台检查运行前的上下文.
/// </summary>
/// <param name="IsNotificationEnabled">总开关.</param>
/// <param name="IsVideoMomentNotificationEnabled">视频动态开关.</param>
/// <param name="IsBackgroundNotificationEnabled">「关闭应用后后台通知」开关.</param>
/// <param name="PauseOnBatterySaver">省电模式时是否暂停.</param>
/// <param name="IsForegroundRunning">主界面进程是否活着.</param>
/// <param name="IsSignedIn">是否登录（后台任务在凭据未迁移前不读凭据，恒为未知，见调用方）.</param>
/// <param name="IsEnergySaverOn">系统是否处于节能模式.</param>
/// <param name="IsBackgroundWorkCostHigh">系统是否提示后台工作开销高.</param>
internal readonly record struct BackgroundRunContext(
    bool IsNotificationEnabled,
    bool IsVideoMomentNotificationEnabled,
    bool IsBackgroundNotificationEnabled,
    bool PauseOnBatterySaver,
    bool IsForegroundRunning,
    bool IsSignedIn,
    bool IsEnergySaverOn,
    bool IsBackgroundWorkCostHigh);

/// <summary>
/// 是否该跑，以及不跑的原因（原因会原样写进日志，便于看「为什么没通知」）.
/// </summary>
/// <param name="ShouldRun">是否继续.</param>
/// <param name="Reason">原因标记.</param>
internal readonly record struct BackgroundRunDecision(bool ShouldRun, string Reason);

/// <summary>
/// 设置页要展示的「系统通知与后台权限」健康状态.
/// </summary>
internal enum NotificationSystemHealth
{
    /// <summary>应用内关掉了通知.</summary>
    DisabledByApp,

    /// <summary>只在前台轮询，后台任务关掉了.</summary>
    ForegroundOnly,

    /// <summary>Windows 禁用了本应用通知.</summary>
    DeniedBySystemNotifications,

    /// <summary>Windows 限制了本应用后台运行.</summary>
    DeniedBySystemBackground,

    /// <summary>省电模式导致后台检查暂停.</summary>
    PausedByBatterySaver,

    /// <summary>就绪，系统允许「始终」后台运行.</summary>
    ReadyAlwaysAllowed,

    /// <summary>就绪，由 Windows 电源策略调度.</summary>
    ReadySystemManaged,

    /// <summary>读不到系统状态.</summary>
    StatusUnknown,
}

/// <summary>
/// 计算健康状态需要的外部输入（全部由调用方探测后传进来，本类型不碰任何 Windows API）.
/// </summary>
/// <param name="IsNotificationEnabled">总开关.</param>
/// <param name="IsVideoMomentNotificationEnabled">视频动态开关.</param>
/// <param name="IsBackgroundNotificationEnabled">后台通知开关.</param>
/// <param name="PauseOnBatterySaver">省电模式暂停开关.</param>
/// <param name="IntervalMinutes">当前检查间隔（分钟）.</param>
/// <param name="IsWindowsNotificationsAllowed">系统通知是否放行.</param>
/// <param name="IsWindowsBackgroundKnown">系统后台权限是否读得到.</param>
/// <param name="IsWindowsBackgroundDenied">系统后台权限是否被拒.</param>
/// <param name="IsWindowsBackgroundAlwaysAllowed">系统后台权限是否「始终允许」.</param>
/// <param name="IsEnergySaverOn">系统是否节能模式.</param>
internal readonly record struct NotificationSystemPolicyInput(
    bool IsNotificationEnabled,
    bool IsVideoMomentNotificationEnabled,
    bool IsBackgroundNotificationEnabled,
    bool PauseOnBatterySaver,
    int IntervalMinutes,
    bool IsWindowsNotificationsAllowed,
    bool IsWindowsBackgroundKnown,
    bool IsWindowsBackgroundDenied,
    bool IsWindowsBackgroundAlwaysAllowed,
    bool IsEnergySaverOn);

/// <summary>
/// 视频动态通知的**纯策略**：间隔归一化、冷启动保护、突发上限、跨进程去重基线、系统权限判定.
/// <para>
/// 为什么单独抽成无依赖的静态类：这段逻辑同时被前台轮询、后台 COM 任务和设置页状态展示使用，
/// 一旦写进任何一端，另外两端就只能靠手点验证。这里不引用 WinUI / WinRT / BiliKernel，
/// 所以 <c>tests/BiliCopilot.Notify.Tests</c> 能直接编译本体跑断言.
/// </para>
/// </summary>
internal static class NotificationPolicy
{
    /// <summary>
    /// 默认检查间隔（分钟）.
    /// </summary>
    public const int DefaultIntervalMinutes = 60;

    /// <summary>
    /// Windows <c>TimeTrigger</c> 允许的最小间隔（分钟）：比它小的值系统直接拒.
    /// </summary>
    public const int MinimumWindowsIntervalMinutes = 15;

    /// <summary>
    /// 每次检查最多发几条：一次弹十几条通知比不弹更糟.
    /// </summary>
    public const int MaxNotificationsPerRun = 3;

    /// <summary>
    /// 去重基线保留的 Id 条数（与旧版「最近十个动态 Id」相比多留一倍，覆盖一次长间隔里的连发）.
    /// </summary>
    public const int MaxRetainedMomentIds = 20;

    /// <summary>
    /// 允许的间隔档位.
    /// </summary>
    public static readonly int[] AllowedIntervalMinutes = [30, 60, 120, 240];

    /// <summary>
    /// 把任意分钟数吸附到最近档位；&lt;= 0 一律回默认，且不低于 <see cref="MinimumWindowsIntervalMinutes"/>.
    /// </summary>
    /// <param name="minutes">原始分钟数.</param>
    /// <returns>档位内的分钟数.</returns>
    public static int NormalizeIntervalMinutes(int minutes)
    {
        if (minutes <= 0)
        {
            return DefaultIntervalMinutes;
        }

        var best = DefaultIntervalMinutes;
        var bestDistance = int.MaxValue;
        foreach (var allowed in AllowedIntervalMinutes)
        {
            var distance = Math.Abs(allowed - minutes);
            if (distance < bestDistance
                || (distance == bestDistance && allowed > best))
            {
                // 距离相同（如 45 分钟离 30 和 60 一样远）时选**更大**的间隔：
                // 后台唤醒是「打扰 + 耗电」的乘数，撞车时宁可少醒一次.
                bestDistance = distance;
                best = allowed;
            }
        }

        return Math.Max(MinimumWindowsIntervalMinutes, best);
    }

    /// <summary>
    /// 分钟数对应的下拉框下标.
    /// </summary>
    /// <param name="minutes">分钟数.</param>
    /// <returns>下标（默认档位为 1）.</returns>
    public static int GetIntervalIndex(int minutes)
    {
        var index = Array.IndexOf(AllowedIntervalMinutes, NormalizeIntervalMinutes(minutes));
        return index >= 0 ? index : 1;
    }

    /// <summary>
    /// 下拉框下标对应的分钟数.
    /// </summary>
    /// <param name="index">下标.</param>
    /// <returns>分钟数.</returns>
    public static int GetIntervalByIndex(int index)
        => index >= 0 && index < AllowedIntervalMinutes.Length
            ? AllowedIntervalMinutes[index]
            : DefaultIntervalMinutes;

    /// <summary>
    /// 解析持久化的已读 Id 表（逗号分隔，去重、去空、截断到上限）.
    /// </summary>
    /// <param name="raw">原始字符串.</param>
    /// <returns>已读 Id 列表.</returns>
    public static IReadOnlyList<string> ParseSeenMomentIds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (seen.Add(part))
            {
                result.Add(part);
                if (result.Count >= MaxRetainedMomentIds)
                {
                    break;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// 把已读 Id 表写成逗号分隔字符串（同样去重、截断）.
    /// </summary>
    /// <param name="ids">Id 列表.</param>
    /// <returns>持久化字符串.</returns>
    public static string FormatSeenMomentIds(IReadOnlyList<string>? ids)
    {
        if (ids is null || ids.Count == 0)
        {
            return string.Empty;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var retained = new List<string>(Math.Min(ids.Count, MaxRetainedMomentIds));
        foreach (var id in ids)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            var trimmed = id.Trim();
            if (seen.Add(trimmed))
            {
                retained.Add(trimmed);
                if (retained.Count >= MaxRetainedMomentIds)
                {
                    break;
                }
            }
        }

        return string.Join(',', retained);
    }

    /// <summary>
    /// 选出本次该发的动态，并给出新的基线.
    /// <para>
    /// 三条硬规则：
    /// <list type="number">
    /// <item>基线为空 = 首次启用（或刚切换账号）：只建基线、一条都不发，避免把历史动态当成「新」刷屏.</item>
    /// <item>已在基线里的不再发；同一批里重复 Id 只发一次.</item>
    /// <item>一批最多 <see cref="MaxNotificationsPerRun"/> 条，多的留到下一轮（它们不在新基线里，所以不会被吞掉）.</item>
    /// </list>
    /// </para>
    /// </summary>
    /// <param name="latest">本轮拉到的动态（按时间倒序）.</param>
    /// <param name="seenIds">上一轮的基线.</param>
    /// <returns>选择结果.</returns>
    public static VideoMomentSelectionResult SelectNotifications(
        IReadOnlyList<VideoMomentCandidate>? latest,
        IReadOnlyList<string>? seenIds)
    {
        var existing = seenIds ?? [];
        if (latest is null || latest.Count == 0)
        {
            return new VideoMomentSelectionResult([], existing, false);
        }

        if (existing.Count == 0)
        {
            // 冷启动：只记基线，不发通知.
            return new VideoMomentSelectionResult([], MergeSeenIds(latest, existing), true);
        }

        var seenSet = new HashSet<string>(existing, StringComparer.Ordinal);
        var toNotify = new List<VideoMomentCandidate>(MaxNotificationsPerRun);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var nextSeen = MergeSeenIds(latest, existing);

        foreach (var item in latest)
        {
            if (string.IsNullOrWhiteSpace(item.Id))
            {
                continue;
            }

            if (seenSet.Contains(item.Id) || !emitted.Add(item.Id))
            {
                continue;
            }

            toNotify.Add(item);
            if (toNotify.Count >= MaxNotificationsPerRun)
            {
                break;
            }
        }

        return new VideoMomentSelectionResult(toNotify, nextSeen, false);
    }

    /// <summary>
    /// 后台/前台一次检查是否该继续跑.
    /// </summary>
    /// <param name="context">运行上下文.</param>
    /// <returns>决策与原因.</returns>
    public static BackgroundRunDecision EvaluateBackgroundRun(BackgroundRunContext context)
    {
        if (!context.IsNotificationEnabled)
        {
            return new BackgroundRunDecision(false, "master-disabled");
        }

        if (!context.IsVideoMomentNotificationEnabled)
        {
            return new BackgroundRunDecision(false, "video-disabled");
        }

        if (!context.IsBackgroundNotificationEnabled)
        {
            return new BackgroundRunDecision(false, "background-disabled");
        }

        if (context.IsForegroundRunning)
        {
            // 主界面在跑的时候它自己会轮询；后台再查一次只会重复请求、重复弹窗.
            return new BackgroundRunDecision(false, "foreground-running");
        }

        if (!context.IsSignedIn)
        {
            return new BackgroundRunDecision(false, "signed-out");
        }

        if (context.PauseOnBatterySaver && context.IsEnergySaverOn)
        {
            return new BackgroundRunDecision(false, "battery-saver");
        }

        if (context.PauseOnBatterySaver && context.IsBackgroundWorkCostHigh)
        {
            return new BackgroundRunDecision(false, "high-work-cost");
        }

        return new BackgroundRunDecision(true, "ok");
    }

    /// <summary>
    /// 设置页展示用的健康状态（含「系统没放行时该点哪个开关」的区分）.
    /// </summary>
    /// <param name="input">探测到的系统状态.</param>
    /// <returns>健康状态.</returns>
    public static NotificationSystemHealth EvaluateSystemHealth(NotificationSystemPolicyInput input)
    {
        if (!input.IsNotificationEnabled || !input.IsVideoMomentNotificationEnabled)
        {
            return NotificationSystemHealth.DisabledByApp;
        }

        if (!input.IsWindowsNotificationsAllowed)
        {
            return NotificationSystemHealth.DeniedBySystemNotifications;
        }

        if (!input.IsBackgroundNotificationEnabled)
        {
            return NotificationSystemHealth.ForegroundOnly;
        }

        if (!input.IsWindowsBackgroundKnown)
        {
            return NotificationSystemHealth.StatusUnknown;
        }

        if (input.IsWindowsBackgroundDenied)
        {
            return NotificationSystemHealth.DeniedBySystemBackground;
        }

        if (input.PauseOnBatterySaver && input.IsEnergySaverOn)
        {
            return NotificationSystemHealth.PausedByBatterySaver;
        }

        return input.IsWindowsBackgroundAlwaysAllowed
            ? NotificationSystemHealth.ReadyAlwaysAllowed
            : NotificationSystemHealth.ReadySystemManaged;
    }

    private static IReadOnlyList<string> MergeSeenIds(
        IReadOnlyList<VideoMomentCandidate> latest,
        IReadOnlyList<string> existing)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<string>(MaxRetainedMomentIds);

        foreach (var item in latest)
        {
            if (string.IsNullOrWhiteSpace(item.Id))
            {
                continue;
            }

            if (seen.Add(item.Id))
            {
                merged.Add(item.Id);
                if (merged.Count >= MaxRetainedMomentIds)
                {
                    return merged;
                }
            }
        }

        foreach (var id in existing)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            if (seen.Add(id))
            {
                merged.Add(id);
                if (merged.Count >= MaxRetainedMomentIds)
                {
                    return merged;
                }
            }
        }

        return merged;
    }
}