// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Notifications;
using System.Net;

var checks = 0;
void Check(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }

    checks++;
}

void Section(string name) => Console.WriteLine($"-- {name}");

// ───────────────────────────── 通知策略 ─────────────────────────────
Section("通知策略：间隔归一化");

Check(NotificationPolicy.NormalizeIntervalMinutes(0) == 60, "0 应回默认 60");
Check(NotificationPolicy.NormalizeIntervalMinutes(-5) == 60, "负数应回默认 60");
Check(NotificationPolicy.NormalizeIntervalMinutes(45) == 60, "45 应吸附到 60");
Check(NotificationPolicy.NormalizeIntervalMinutes(10) == 30, "10 应吸附到 30（最近档位）");
Check(NotificationPolicy.NormalizeIntervalMinutes(200) == 240, "200 应吸附到 240");
Check(NotificationPolicy.NormalizeIntervalMinutes(39) == 30, "39 应吸附到 30");
Check(NotificationPolicy.NormalizeIntervalMinutes(9999) == 240, "超大值应吸附到 240");
Check(NotificationPolicy.NormalizeIntervalMinutes(1) >= NotificationPolicy.MinimumWindowsIntervalMinutes, "任何结果都不低于 Windows 最小间隔");

for (var index = 0; index < NotificationPolicy.AllowedIntervalMinutes.Length; index++)
{
    var minutes = NotificationPolicy.GetIntervalByIndex(index);
    Check(NotificationPolicy.GetIntervalIndex(minutes) == index, $"下标 {index} 往返应一致");
}

Check(NotificationPolicy.GetIntervalIndex(77) == 1, "非法分钟数应退回默认档位的下标 1");
Check(NotificationPolicy.GetIntervalByIndex(-1) == 60, "越界下标应回默认");
Check(NotificationPolicy.GetIntervalByIndex(99) == 60, "越界下标应回默认");

Section("通知策略：基线与去重");

Check(NotificationPolicy.ParseSeenMomentIds(null).Count == 0, "null 基线应为空");
Check(NotificationPolicy.ParseSeenMomentIds("  ").Count == 0, "空白基线应为空");
Check(NotificationPolicy.ParseSeenMomentIds("a,b,,a,c").SequenceEqual(new[] { "a", "b", "c" }), "应去重去空并保序");
Check(NotificationPolicy.FormatSeenMomentIds(null) == string.Empty, "空表应写成空串");
Check(NotificationPolicy.FormatSeenMomentIds([" a ", "a", "b"]) == "a,b", "写回时应 trim + 去重");

var many = Enumerable.Range(0, 50).Select(p => $"id{p}").ToList();
var formatted = NotificationPolicy.FormatSeenMomentIds(many);
Check(formatted.Split(',').Length == NotificationPolicy.MaxRetainedMomentIds, "基线写入应截断到 20 条");
Check(NotificationPolicy.ParseSeenMomentIds(string.Join(',', many)).Count == NotificationPolicy.MaxRetainedMomentIds, "基线解析也应截断到 20 条");

static VideoMomentCandidate Candidate(string id) => new(id, $"title-{id}", "up", null, null, "video", "{}");

Section("通知策略：冷启动与突发上限");

var cold = NotificationPolicy.SelectNotifications([Candidate("m1"), Candidate("m2")], []);
Check(cold.IsColdSeed, "基线为空时必须判为冷启动");
Check(cold.ToNotify.Count == 0, "冷启动不能发任何通知");
Check(cold.NextSeenIds.Count == 2, "冷启动要把本轮动态写进基线");

var warm = NotificationPolicy.SelectNotifications([Candidate("m1"), Candidate("m2")], ["m1"]);
Check(!warm.IsColdSeed, "有基线时不是冷启动");
Check(warm.ToNotify.Count == 1 && warm.ToNotify[0].Id == "m2", "只发基线里没有的那条");

var burst = NotificationPolicy.SelectNotifications(
    Enumerable.Range(0, 10).Select(p => Candidate($"n{p}")).ToList(),
    ["old"]);
Check(burst.ToNotify.Count == NotificationPolicy.MaxNotificationsPerRun, "一次最多发 3 条");
Check(burst.NextSeenIds.Contains("n9"), "基线应含本轮全部新动态");
Check(burst.NextSeenIds.Contains("old"), "基线应保留旧的已读项");

var duplicate = NotificationPolicy.SelectNotifications([Candidate("x"), Candidate("x")], ["old"]);
Check(duplicate.ToNotify.Count == 1, "同一批里重复 Id 只能发一次");

var noMoments = NotificationPolicy.SelectNotifications([], ["old"]);
Check(!noMoments.IsColdSeed && noMoments.ToNotify.Count == 0, "空结果不该被判成冷启动");
Check(noMoments.NextSeenIds.SequenceEqual(new[] { "old" }), "空结果应原样保留基线");

var blankIds = NotificationPolicy.SelectNotifications([Candidate(""), Candidate(" ") ], ["old"]);
Check(blankIds.ToNotify.Count == 0, "空 Id 不能进通知队列");

Section("通知策略：是否该跑");

static BackgroundRunContext Context(
    bool master = true,
    bool video = true,
    bool background = true,
    bool pauseOnBatterySaver = true,
    bool foreground = false,
    bool signedIn = true,
    bool energySaver = false,
    bool workCostHigh = false)
    => new(master, video, background, pauseOnBatterySaver, foreground, signedIn, energySaver, workCostHigh);

Check(NotificationPolicy.EvaluateBackgroundRun(Context()).ShouldRun, "全部满足时应跑");
Check(NotificationPolicy.EvaluateBackgroundRun(Context()).Reason == "ok", "满足时原因应为 ok");
Check(NotificationPolicy.EvaluateBackgroundRun(Context(master: false)).Reason == "master-disabled", "总开关关掉应跳过");
Check(NotificationPolicy.EvaluateBackgroundRun(Context(video: false)).Reason == "video-disabled", "视频动态关掉应跳过");
Check(NotificationPolicy.EvaluateBackgroundRun(Context(background: false)).Reason == "background-disabled", "后台通知关掉应跳过");
Check(NotificationPolicy.EvaluateBackgroundRun(Context(foreground: true)).Reason == "foreground-running", "前台在跑时后台应跳过");
Check(NotificationPolicy.EvaluateBackgroundRun(Context(signedIn: false)).Reason == "signed-out", "未登录应跳过");
Check(NotificationPolicy.EvaluateBackgroundRun(Context(energySaver: true)).Reason == "battery-saver", "省电模式应跳过");
Check(NotificationPolicy.EvaluateBackgroundRun(Context(workCostHigh: true)).Reason == "high-work-cost", "后台开销高应跳过");
Check(NotificationPolicy.EvaluateBackgroundRun(Context(pauseOnBatterySaver: false, energySaver: true)).ShouldRun, "关掉省电暂停后省电模式也应跑");
Check(NotificationPolicy.EvaluateBackgroundRun(Context(pauseOnBatterySaver: false, workCostHigh: true)).ShouldRun, "关掉省电暂停后高开销也应跑");
Check(!NotificationPolicy.EvaluateBackgroundRun(Context(master: false, video: false)).ShouldRun, "多个开关同时关也只返回一个原因");

Section("通知策略：系统健康状态");

static NotificationSystemPolicyInput Health(
    bool master = true,
    bool video = true,
    bool background = true,
    bool pauseOnBatterySaver = true,
    bool notificationsAllowed = true,
    bool backgroundKnown = true,
    bool backgroundDenied = false,
    bool alwaysAllowed = false,
    bool energySaver = false)
    => new(master, video, background, pauseOnBatterySaver, 60, notificationsAllowed, backgroundKnown, backgroundDenied, alwaysAllowed, energySaver);

Check(NotificationPolicy.EvaluateSystemHealth(Health(master: false)) == NotificationSystemHealth.DisabledByApp, "总开关关掉应为 DisabledByApp");
Check(NotificationPolicy.EvaluateSystemHealth(Health(notificationsAllowed: false)) == NotificationSystemHealth.DeniedBySystemNotifications, "系统通知被禁应为 DeniedBySystemNotifications");
Check(NotificationPolicy.EvaluateSystemHealth(Health(background: false)) == NotificationSystemHealth.ForegroundOnly, "后台关掉应为 ForegroundOnly");
Check(NotificationPolicy.EvaluateSystemHealth(Health(backgroundKnown: false)) == NotificationSystemHealth.StatusUnknown, "读不到后台权限应为 StatusUnknown");
Check(NotificationPolicy.EvaluateSystemHealth(Health(backgroundDenied: true)) == NotificationSystemHealth.DeniedBySystemBackground, "后台权限被拒应为 DeniedBySystemBackground");
Check(NotificationPolicy.EvaluateSystemHealth(Health(energySaver: true)) == NotificationSystemHealth.PausedByBatterySaver, "省电模式应为 PausedByBatterySaver");
Check(NotificationPolicy.EvaluateSystemHealth(Health(pauseOnBatterySaver: false, energySaver: true)) != NotificationSystemHealth.PausedByBatterySaver, "关掉省电暂停后不该是 PausedByBatterySaver");
Check(NotificationPolicy.EvaluateSystemHealth(Health(alwaysAllowed: true)) == NotificationSystemHealth.ReadyAlwaysAllowed, "始终允许应为 ReadyAlwaysAllowed");
Check(NotificationPolicy.EvaluateSystemHealth(Health()) == NotificationSystemHealth.ReadySystemManaged, "默认应为 ReadySystemManaged");

Console.WriteLine();
Console.WriteLine($"全部通过：{checks} 项断言");
