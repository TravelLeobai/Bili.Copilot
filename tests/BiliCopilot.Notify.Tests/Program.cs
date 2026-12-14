// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Notifications;
using BiliCopilot.UI.Services.Sponsor;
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

// ───────────────────────────── 空降助手节点 ─────────────────────────────
Section("节点注册表：自定义地址归一化");

Check(SponsorServerRegistry.TryNormalizeServerAddress(null, out var nullUri, out _) && nullUri is null, "空地址合法且归一化为 null");
Check(SponsorServerRegistry.TryNormalizeServerAddress("   ", out _, out _), "空白地址也按空处理");
Check(SponsorServerRegistry.TryNormalizeServerAddress("https://Example.COM/api", out var normalizedCustom, out var customIsHttps)
    && normalizedCustom is not null
    && normalizedCustom.AbsoluteUri == "https://example.com/api/"
    && customIsHttps, "应补斜杠、转小写、保留路径");
Check(SponsorServerRegistry.TryNormalizeServerAddress("https://example.com:8443", out var portUri, out _) && portUri!.AbsoluteUri == "https://example.com:8443/", "非默认端口应保留");
Check(!SponsorServerRegistry.TryNormalizeServerAddress("ftp://example.com", out _, out _), "非 http(s) 协议应拒");
Check(!SponsorServerRegistry.TryNormalizeServerAddress("https://user:pw@example.com", out _, out _), "带账号信息应拒");
Check(!SponsorServerRegistry.TryNormalizeServerAddress("https://example.com/?a=1", out _, out _), "带查询串应拒");
Check(!SponsorServerRegistry.TryNormalizeServerAddress("https://example.com/#x", out _, out _), "带片段应拒");
Check(!SponsorServerRegistry.TryNormalizeServerAddress(new string('a', 300), out _, out _), "超长地址应拒");
Check(!SponsorServerRegistry.TryNormalizeServerAddress("not a url", out _, out _), "非绝对地址应拒");
Check(SponsorServerRegistry.TryNormalizeServerAddress("http://1.2.3.4:9876", out var httpUri, out var httpIsHttps) && !httpIsHttps && httpUri!.AbsoluteUri == "http://1.2.3.4:9876/", "HTTP 地址应合法但标记为非 HTTPS");

Section("节点注册表：候选顺序与冷却");

var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
var registry = new SponsorServerRegistry(clock);

var healthy = registry.GetReadCandidates(null, allowHttpMirrorFallback: false);
Check(healthy.Count == 3, "不开明文回退时只有 3 个 HTTPS 节点");
Check(healthy.All(p => p.Scheme == Uri.UriSchemeHttps), "候选里不能出现明文节点");
// v2 内置表：bsb.prts.cc(主) → bsb.mugendaimewtype.com(镜像) → bsb.wuyuan.dev(第三)。
Check(healthy[0].Authority == "bsb.prts.cc", "第一个应是 v2 主站 bsb.prts.cc");
Check(healthy[1].Authority == "bsb.mugendaimewtype.com", "第二个应是同后端镜像");
Check(healthy[2].Authority == "bsb.wuyuan.dev", "第三个应是独立第三候选");
Check(!healthy.Any(p => p.Authority.Contains("ajay.app", StringComparison.Ordinal)), "ajay.app 不再占默认候选位");
Check(!healthy.Any(p => p.Authority.Contains("bsbsb", StringComparison.Ordinal)), "v1 的 bsbsb 裸域不再进候选表");

var withHttp = registry.GetReadCandidates(null, allowHttpMirrorFallback: true);
// v2 内置表已删明文镜像：就算放行明文回退，候选里也不会多出 http 节点。
Check(withHttp.Count == 3 && withHttp.All(p => p.Scheme == Uri.UriSchemeHttps), "放开明文回退也不该有明文节点（v2 已删内置镜像）");

Check(SponsorServerRegistry.ComputeCooldown(1) == TimeSpan.FromMinutes(2), "第一次失败冷却 2 分钟");
Check(SponsorServerRegistry.ComputeCooldown(2) == TimeSpan.FromMinutes(4), "第二次失败冷却 4 分钟");
Check(SponsorServerRegistry.ComputeCooldown(3) == TimeSpan.FromMinutes(8), "第三次失败冷却 8 分钟");
Check(SponsorServerRegistry.ComputeCooldown(4) == TimeSpan.FromMinutes(16), "第四次失败冷却 16 分钟");
Check(SponsorServerRegistry.ComputeCooldown(5) == TimeSpan.FromMinutes(30), "第五次失败应按上限 30 分钟");
Check(SponsorServerRegistry.ComputeCooldown(50) == TimeSpan.FromMinutes(30), "次数再多也不超过上限");

var primary = healthy[0];
Check(registry.MarkNodeFailed(primary) == TimeSpan.FromMinutes(2), "MarkNodeFailed 应返回本次冷却");
Check(registry.GetCooldownRemaining(primary) == TimeSpan.FromMinutes(2), "冷却剩余时间应可读");
var afterFail = registry.GetReadCandidates(null, allowHttpMirrorFallback: false);
Check(afterFail[0].Authority != "bsb.prts.cc", "失败的节点应被排到后面");
Check(afterFail.Count == 3, "失败的节点仍留在候选里（兜底用）");

// 冷却到期后应回到队首.
clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
Check(registry.GetCooldownRemaining(primary) == TimeSpan.Zero, "冷却到期后剩余应为 0");
Check(registry.GetReadCandidates(null, false)[0].Authority == "bsb.prts.cc", "冷却到期应回到队首");

// 连续失败要翻倍.
registry.MarkNodeFailed(primary);
clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
registry.MarkNodeFailed(primary);
Check(registry.GetCooldownRemaining(primary) > TimeSpan.FromMinutes(3), "连续第二次失败冷却应超过 4 分钟量级");

// 成功一次就清空失败计数.
registry.MarkNodeSucceeded(primary);
Check(registry.GetCooldownRemaining(primary) == TimeSpan.Zero, "成功后应清掉冷却");
Check(registry.GetReadCandidates(null, false)[0].Authority == "bsb.prts.cc", "成功后应回到队首");

Section("节点注册表：写入目标只认 HTTPS");

var writeDefault = registry.GetWriteTarget(null);
Check(writeDefault.Scheme == Uri.UriSchemeHttps, "默认写入目标必须是 HTTPS");

var writeCustomHttps = registry.GetWriteTarget("https://my.mirror.example");
Check(writeCustomHttps.AbsoluteUri == "https://my.mirror.example/", "自定义 HTTPS 应作为写入目标");

var writeCustomHttp = registry.GetWriteTarget("http://my.mirror.example");
Check(writeCustomHttp.Scheme == Uri.UriSchemeHttps, "自定义 HTTP 地址不能当写入目标，必须回落到 HTTPS 节点");

var writeGarbage = registry.GetWriteTarget("not a url");
Check(writeGarbage.Scheme == Uri.UriSchemeHttps, "非法自定义地址也要回落到 HTTPS 节点");

// 冷却里的 HTTPS 节点仍然是写入目标（写不能因为冷却就不发）。
var allHttpsCooldown = new SponsorServerRegistry(clock);
foreach (var node in SponsorServerRegistry.BuiltInNodes.Where(p => p.IsHttps))
{
    allHttpsCooldown.MarkNodeFailed(node.Address);
}

Check(allHttpsCooldown.GetWriteTarget(null).Scheme == Uri.UriSchemeHttps, "全部冷却时写入目标仍是 HTTPS");

Section("节点注册表：OTA 清单解析");

static byte[] Utf8(string text) => System.Text.Encoding.UTF8.GetBytes(text);

var validPayload = """
    {"servers":{"data":{"version":7,"nodes":[
      {"id":"a","address":"https://a.example","kind":"primary"},
      {"id":"b","address":"https://b.example/path","kind":"mirror"},
      {"id":"c","address":"http://c.example","kind":"mirror"}
    ]}}}
    """;
Check(SponsorServerRegistry.TryParseOtaPayload(Utf8(validPayload), out var parsedOta) && parsedOta is not null, "合法清单应解析成功");
Check(parsedOta!.Version == 7, "版本应解析正确");
Check(parsedOta.Nodes.Count == 3, "三个节点都应解析出来");

var barePayload = """{"version":3,"nodes":[{"id":"a","address":"https://a.example","kind":"primary"}]}""";
Check(SponsorServerRegistry.TryParseOtaPayload(Utf8(barePayload), out var bareOta) && bareOta!.Version == 3, "裸清单（上游 servers.json 形态）也应解析");

Check(!SponsorServerRegistry.TryParseOtaPayload(null, out _), "null 应拒");
Check(!SponsorServerRegistry.TryParseOtaPayload([], out _), "空体应拒");
Check(!SponsorServerRegistry.TryParseOtaPayload(Utf8("not json"), out _), "非 JSON 应拒");
Check(!SponsorServerRegistry.TryParseOtaPayload(Utf8("[]"), out _), "数组根应拒");
Check(!SponsorServerRegistry.TryParseOtaPayload(Utf8("""{"version":0,"nodes":[]}"""), out _), "版本 0 应拒");
Check(SponsorServerRegistry.TryParseOtaPayload(Utf8("""{"version":1,"nodes":[]}"""), out var emptyOta) && emptyOta!.Nodes.Count == 0, "空 nodes 应解析成功（= 没有动态清单，保留内置），不判 Invalid");
Check(!SponsorServerRegistry.TryParseOtaPayload(Utf8("""{"version":1,"nodes":[{"id":"a","address":"http://a.example","kind":"mirror"}]}"""), out _), "没有 HTTPS 节点应拒");
Check(!SponsorServerRegistry.TryParseOtaPayload(Utf8("""{"version":1,"nodes":[{"id":"a","address":"not a url","kind":"mirror"}]}"""), out _), "地址非法的清单应拒");

var tooManyNodes = "{\"version\":2,\"nodes\":[" +
    string.Join(',', Enumerable.Range(0, SponsorServerRegistry.MaxOtaNodes + 1).Select(p => $"{{\"id\":\"n{p}\",\"address\":\"https://n{p}.example\",\"kind\":\"mirror\"}}")) +
    "]}";
Check(!SponsorServerRegistry.TryParseOtaPayload(Utf8(tooManyNodes), out _), "节点数超上限应整份拒掉");

var oversized = new byte[SponsorServerRegistry.MaxOtaPayloadBytes + 1];
Check(!SponsorServerRegistry.TryParseOtaPayload(oversized, out _), "超体积应拒");

Section("节点注册表：清单版本单调与状态摘要");

var snapRegistry = new SponsorServerRegistry(clock);
Check(!snapRegistry.TryApplySnapshot(new SponsorServerSnapshot(SponsorServerRegistry.BuiltInVersion, SponsorServerRegistry.BuiltInNodes)), "同版本不应被采纳（防回滚）");
Check(snapRegistry.TryApplySnapshot(parsedOta!), "更高版本应被采纳");
Check(snapRegistry.CurrentSnapshot.Version == 7, "采纳后版本应更新");
Check(snapRegistry.CurrentSnapshot.Nodes.Count == 3, "采纳后节点应替换");
Check(!snapRegistry.TryApplySnapshot(new SponsorServerSnapshot(3, SponsorServerRegistry.BuiltInNodes)), "旧版本应拒");
Check(!snapRegistry.TryApplySnapshot(new SponsorServerSnapshot(99, [new SponsorServerNode("only-http", new Uri("http://x.example/"), "mirror")])), "全是明文的清单应拒");

var summary = snapRegistry.FormatStatusSummary(null, false);
Check(summary.Contains("v7", StringComparison.Ordinal), "摘要应带清单版本");
Check(summary.Contains("a.example", StringComparison.Ordinal), "摘要应带节点主机");
Check(!summary.Contains("c.example", StringComparison.Ordinal), "不开明文回退时摘要不该列明文节点");
Check(snapRegistry.FormatStatusSummary(null, true).Contains("c.example", StringComparison.Ordinal), "开明文回退时摘要要列明文节点");
Check(snapRegistry.FormatStatusSummary("https://mine.example", false).Contains("mine.example", StringComparison.Ordinal), "自定义地址应出现在摘要里");

Section("节点注册表：自定义地址独占候选");

var isolatedRegistry = new SponsorServerRegistry(clock);
var customCandidates = isolatedRegistry.GetReadCandidates("https://mine.example", allowHttpMirrorFallback: true);
Check(customCandidates.Count == 1 && customCandidates[0].Authority == "mine.example", "自定义地址时只走这一台");

// ───────────────────────────── 凭据隔离 / 写通道 ─────────────────────────────
Section("凭据闸门");

using (var readRequest = SponsorRequestGuard.CreateReadRequest(new Uri("https://bsbsb.top/api/skipSegments?videoID=BV1"), "UA/1"))
{
    Check(SponsorRequestGuard.IsCredentialClean(readRequest, out _), "我们自己造的读请求必须是干净的");
    readRequest.Headers.TryAddWithoutValidation("Cookie", "SESSDATA=secret");
    Check(!SponsorRequestGuard.IsCredentialClean(readRequest, out var offending), "偷偷加 Cookie 必须被识别");
    Check(offending == "Cookie", "违规头名应回填");
}

using (var writeRequest = SponsorRequestGuard.CreateWriteRequest(new Uri("https://bsbsb.top/api/vote"), "UA/1", Utf8("{}")))
{
    Check(SponsorRequestGuard.IsCredentialClean(writeRequest, out _), "我们自己造的写请求必须是干净的");
    Check(writeRequest.Headers.Authorization is null, "写请求不能带 Authorization");
}

Section("写通道：单发、不重试、HTTPS 强制");

var writeRegistry = new SponsorServerRegistry(clock);
var okHandler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
var okResult = await SponsorWriteChannel.SendOnceAsync(
    new HttpClient(okHandler), writeRegistry, null, "api/skipSegments", Utf8("{}"), "UA/1", TimeSpan.FromSeconds(5), CancellationToken.None);
Check(okResult.Status == SponsorWriteStatus.Sent, "200 应判 Sent");
Check(okHandler.Calls == 1, "200 只应发一次");

var serverErrorHandler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
var serverErrorResult = await SponsorWriteChannel.SendOnceAsync(
    new HttpClient(serverErrorHandler), writeRegistry, null, "api/skipSegments", Utf8("{}"), "UA/1", TimeSpan.FromSeconds(5), CancellationToken.None);
Check(serverErrorResult.Status == SponsorWriteStatus.OutcomeUnknown, "500 应判 OutcomeUnknown（不能当失败去重发）");
Check(serverErrorHandler.Calls == 1, "500 也不能重发");

var rateLimitedHandler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
var rateLimitedResult = await SponsorWriteChannel.SendOnceAsync(
    new HttpClient(rateLimitedHandler), writeRegistry, null, "api/skipSegments", Utf8("{}"), "UA/1", TimeSpan.FromSeconds(5), CancellationToken.None);
Check(rateLimitedResult.Status == SponsorWriteStatus.OutcomeUnknown, "429 应判 OutcomeUnknown");
Check(rateLimitedHandler.Calls == 1, "429 也不能重发");

var rejectedHandler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest));
var rejectedResult = await SponsorWriteChannel.SendOnceAsync(
    new HttpClient(rejectedHandler), writeRegistry, null, "api/skipSegments", Utf8("{}"), "UA/1", TimeSpan.FromSeconds(5), CancellationToken.None);
Check(rejectedResult.Status == SponsorWriteStatus.Rejected, "400 应判 Rejected");
Check(rejectedHandler.Calls == 1, "400 只应发一次");

var timeoutHandler = new SlowHandler();
var timeoutResult = await SponsorWriteChannel.SendOnceAsync(
    new HttpClient(timeoutHandler), writeRegistry, null, "api/skipSegments", Utf8("{}"), "UA/1", TimeSpan.FromMilliseconds(60), CancellationToken.None);
Check(timeoutResult.Status == SponsorWriteStatus.OutcomeUnknown, "超时应判 OutcomeUnknown");
Check(timeoutResult.Detail == "TimedOutAfterDispatch", "超时的原因标记应说明已发出");
Check(timeoutHandler.Calls == 1, "超时后绝不能自动重发");

var cancelled = new CancellationTokenSource();
await cancelled.CancelAsync();
var cancelledResult = await SponsorWriteChannel.SendOnceAsync(
    new HttpClient(okHandler), writeRegistry, null, "api/skipSegments", Utf8("{}"), "UA/1", TimeSpan.FromSeconds(5), cancelled.Token);
Check(cancelledResult.Status == SponsorWriteStatus.NotSent, "已取消应判 NotSent");

// 自定义 HTTP 地址：写入仍然必须落到 HTTPS 节点。
var captureHandler = new CapturingHandler();
_ = await SponsorWriteChannel.SendOnceAsync(
    new HttpClient(captureHandler), writeRegistry, "http://plain.example", "api/vote", Utf8("{}"), "UA/1", TimeSpan.FromSeconds(5), CancellationToken.None);
Check(captureHandler.LastRequestUri is not null, "应真的发出一次");
Check(captureHandler.LastRequestUri!.Scheme == Uri.UriSchemeHttps, "自定义 HTTP 地址不能让写入走明文");
Check(captureHandler.LastRequestUri.Host != "plain.example", "写入不该发到用户的明文主机");

// 10. server_list (schemaVersion 4) 解析、测速排序与延迟容灾。
var serverListJson = """
{
  "schemaVersion": 4,
  "updatedAt": "2026-12-12",
  "servers": [
    { "owner": "A", "url": "https://fast.example", "role": "mirror", "mode": "read-write" },
    { "owner": "B", "url": "https://slow.example/", "role": "primary", "mode": "read-only" },
    { "owner": "C", "url": "https://writeonly.example", "role": "mirror", "mode": "write-only" },
    { "owner": "D", "url": "http://insecure.example", "role": "mirror", "mode": "read-write" }
  ]
}
""";
Check(SponsorServerRegistry.TryParseServerListPayload(Utf8(serverListJson), out var serverListSnap) && serverListSnap is not null, "server_list schemaVersion 4 应解析成功");
Check(serverListSnap!.Version == 20261212, "updatedAt 应转换为单调递增版本号");
Check(serverListSnap.Nodes.Count == 2, "应过滤 write-only 与非 HTTPS 节点");

var latencyRegistry = new SponsorServerRegistry(clock);
Check(latencyRegistry.TryApplySnapshot(serverListSnap), "server_list 快照应能被采纳");
latencyRegistry.RecordNodeLatency(new Uri("https://slow.example/"), 240);
latencyRegistry.RecordNodeLatency(new Uri("https://fast.example/"), 28);
var ranked = latencyRegistry.GetReadCandidates(null, allowHttpMirrorFallback: false);
Check(ranked.Count == 2 && ranked[0].Host == "fast.example" && ranked[1].Host == "slow.example", "候选列表应按实测延迟升序排列");
latencyRegistry.MarkNodeFailed(new Uri("https://fast.example/"));
var afterLatencyFail = latencyRegistry.GetReadCandidates(null, allowHttpMirrorFallback: false);
Check(afterLatencyFail[0].Host == "slow.example", "最快节点失败进入冷却后应按延迟顺延回退到次快节点");

// 11. 多服务器片段互补合并。
var serverAResponse = new List<SponsorSegment>
{
    new() { Start = 10, End = 25, Category = "sponsor", Source = "空降助手" },
};
var serverBResponse = new List<SponsorSegment>
{
    new() { Start = 10, End = 25.5, Category = "sponsor", Source = "空降助手" },
    new() { Start = 120, End = 145, Category = "outro", Source = "空降助手" },
};
var mergedSegments = SegmentPlanner.MergeServerSegments([serverAResponse, serverBResponse]);
Check(mergedSegments.Count == 2, "多服务器返回应互补合并并去重重叠段");
Check(Math.Abs(mergedSegments[0].End - 25.5) < 0.01 && Math.Abs(mergedSegments[1].Start - 120) < 0.01, "合并结果应保留补充段与更完整区间");

// 12. 弹幕时间戳识别：前缀模式 vs 纯时间戳模式。
Check(DanmakuJumpDetector.TryParse("跳伞 12:34", allowBareTimestamp: false, out var prefixedSec) && Math.Abs(prefixedSec - 754) < 0.01, "关闭纯时间戳时仍应识别带前缀跳转");
Check(!DanmakuJumpDetector.TryParse("12:34", allowBareTimestamp: false, out _), "关闭纯时间戳时应忽略裸 mm:ss");
Check(DanmakuJumpDetector.TryParse("12:34", allowBareTimestamp: true, out var bareSec) && Math.Abs(bareSec - 754) < 0.01, "开启纯时间戳时应识别裸 mm:ss");

Console.WriteLine();
Console.WriteLine($"全部通过：{checks} 项断言");

/// <summary>
/// 可控时钟.
/// </summary>
internal sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan delta) => _now += delta;
}

/// <summary>
/// 按脚本返回响应，并统计调用次数.
/// </summary>
internal sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
{
    public int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(responder(request));
    }
}

/// <summary>
/// 一直拖到被取消的处理器：用来验证「超时不重发」.
/// </summary>
internal sealed class SlowHandler : HttpMessageHandler
{
    public int Calls { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }
}

/// <summary>
/// 记录目标地址的处理器.
/// </summary>
internal sealed class CapturingHandler : HttpMessageHandler
{
    public Uri? LastRequestUri { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LastRequestUri = request.RequestUri;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
}