// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services.Sponsor;

/// <summary>
/// 空降助手（SponsorBlock 风格）的一个节点.
/// </summary>
/// <param name="Id">节点标识（清单里给的名字，只用于日志与状态展示）.</param>
/// <param name="Address">基地址（一定以 <c>/</c> 结尾，拼路径时直接 <c>new Uri(base, path)</c>）.</param>
/// <param name="Kind">节点类型：primary / alias / official / mirror.</param>
public sealed record SponsorServerNode(string Id, Uri Address, string Kind)
{
    /// <summary>
    /// 是不是 HTTPS 节点（写入与 OTA 只认 HTTPS）.
    /// </summary>
    public bool IsHttps => string.Equals(Address.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 一份节点清单快照.
/// </summary>
/// <param name="Version">清单版本，越新越大（只接受严格递增的版本，防止回滚投毒）.</param>
/// <param name="Nodes">节点表.</param>
/// <param name="UpdatedUtc">应用时间.</param>
public sealed record SponsorServerSnapshot(int Version, IReadOnlyList<SponsorServerNode> Nodes, DateTimeOffset? UpdatedUtc = null);

/// <summary>
/// 一次 OTA 清单刷新的结果.
/// </summary>
/// <param name="Updated">是否真的换了新清单.</param>
/// <param name="ReachedSource">是否连上了任何清单来源.</param>
/// <param name="Version">当前生效版本.</param>
/// <param name="SourceKind">来源：official-ota / upstream-snapshot / none.</param>
/// <param name="Reason">Updated / UpToDate / Empty（连上了但没有动态清单，保留内置）/ RateLimited / Unreachable.</param>
public readonly record struct SponsorOtaRefreshResult(
    bool Updated,
    bool ReachedSource,
    int Version,
    string SourceKind,
    string Reason);

/// <summary>
/// 空降助手的**节点注册表**：官方静态节点 + 健康状态 + 指数退避冷却 + 动态清单（OTA）+ 自定义地址.
/// <para>
/// 为什么要有它（现状问题）：<c>SponsorBlockService</c> 原来把三个主机写死在 <c>Servers</c> 里、
/// 每台都给 8 秒超时、失败没有任何记忆 —— 一台挂了就每次播放都先卡满 8 秒再换下一台，
/// 而且换不来任何"这台已经坏了"的结论。这里把「谁健康、坏了要凉多久、清单怎么更新」集中到一处.
/// </para>
/// <para>
/// 冷却用**指数退避**（2 分钟起，每次再失败翻倍，封顶 30 分钟），不是固定值：
/// 固定 5 分钟的代价是坏节点每小时被撞 12 次；指数退避让"偶发抖动"很快恢复，
/// "真挂了"的节点在一小时内只被试 4~5 次，用户侧几乎感觉不到等待.
/// </para>
/// <para>
/// 本类刻意不碰 WinUI / WinRT 应用数据 API：缓存路径由调用方传入，时钟由 <see cref="TimeProvider"/> 注入，
/// 所以 <c>tests/BiliCopilot.Notify.Tests</c> 能直接编译本体做确定性断言.
/// </para>
/// </summary>
public sealed class SponsorServerRegistry
{
    /// <summary>
    /// 主站：官方 v2 节点 <c>bsb.prts.cc</c>（2026-12 实测 /api/status 200、skipSegments 200）.
    /// <para>
    /// v1 的 <c>bsbsb.top</c> 已经 DNS 失效、<c>bsbsb.cc</c> 无记录，一律不再进默认候选表，
    /// 只留 <see cref="LegacyBarePrimaryUrl"/> 当兼容常量（老缓存/老自定义地址里可能还写着它）.
    /// </para>
    /// </summary>
    public const string PrimaryUrl = "https://bsb.prts.cc/";

    /// <summary>
    /// 官方镜像：<c>bsb.mugendaimewtype.com</c>，与主站同一后端（实测 /api/status 200），主站不可达时的第一顺位.
    /// </summary>
    public const string MirrorUrl = "https://bsb.mugendaimewtype.com/";

    /// <summary>
    /// 第三候选：<c>bsb.wuyuan.dev</c>（独立部署，实测 /api/status 200）。前两台都挂时才轮到它.
    /// </summary>
    public const string ThirdCandidateUrl = "https://bsb.wuyuan.dev/";

    /// <summary>
    /// SponsorBlock 官方站：B 站视频本来就查不到，**不再占默认候选位**，只作为用户手选时的兜底.
    /// </summary>
    public const string OfficialUrl = "https://sponsor.ajay.app/";

    /// <summary>
    /// v1 时代的裸域名（DNS 已死）。只做兼容：不进候选表，保留常量方便识别老配置/老缓存里的主机名.
    /// </summary>
    public const string LegacyBarePrimaryUrl = "https://bsbsb.top/";

    /// <summary>
    /// v1 时代的别名域名（已无 DNS 记录）。同样只做兼容，不进候选表.
    /// </summary>
    public const string LegacyAliasUrl = "https://bsbsb.cc/";

    /// <summary>
    /// 上游仓库里的清单快照（CDN 直取），官方 OTA 不可用时的来源.
    /// <para>
    /// 2026-12 起上游已迁到 <c>BilibiliSponsorBlock/plugin</c>（hanydd 那个库已删）；
    /// 该快照当前是 <c>nodes: []</c>（上游暂时也没动态清单），所以它现在只用于「确认没有新清单」，
    /// 不能当成失败 —— 见 <c>TryParseOtaPayload</c> 的空清单分支.
    /// </para>
    /// </summary>
    public static readonly Uri UpstreamOtaFallbackUri =
        new("https://cdn.jsdelivr.net/gh/BilibiliSponsorBlock/plugin@master/ota/servers.json");

    /// <summary>
    /// 内置清单版本.
    /// <para>
    /// v2 = 节点表换成 prts.cc / mugendaimewtype.com / wuyuan.dev，去掉 ajay.app 与明文镜像。
    /// 必须比 v1 大：OTA 只接受严格递增的版本，内置版本不长上去，老的动态清单会一直压着新表.
    /// </para>
    /// </summary>
    public const int BuiltInVersion = 2;

    /// <summary>
    /// 自定义地址长度上限（防手滑粘进去一整段配置）.
    /// </summary>
    public const int MaxCustomAddressLength = 256;

    /// <summary>
    /// 清单里允许的最大节点数.
    /// </summary>
    public const int MaxOtaNodes = 16;

    /// <summary>
    /// 清单响应体上限（64 KiB）：清单本来只有几百字节，超过这个量级的一定不是清单.
    /// </summary>
    public const int MaxOtaPayloadBytes = 64 * 1024;

    /// <summary>
    /// 冷却起点.
    /// </summary>
    public static readonly TimeSpan CooldownBase = TimeSpan.FromMinutes(2);

    /// <summary>
    /// 冷却上限.
    /// </summary>
    public static readonly TimeSpan CooldownCap = TimeSpan.FromMinutes(30);

    /// <summary>
    /// OTA 自动检查的最小间隔（成功之后）.
    /// </summary>
    public static readonly TimeSpan AutoRefreshSuccessInterval = TimeSpan.FromHours(24);

    /// <summary>
    /// OTA 自动检查的最小间隔（失败之后）.
    /// </summary>
    public static readonly TimeSpan AutoRefreshFailureInterval = TimeSpan.FromHours(6);

    /// <summary>
    /// 手动「更新节点清单」的限流：15 秒内只认一次，避免连点打爆上游.
    /// </summary>
    public static readonly TimeSpan ManualRefreshMinInterval = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 内置节点（顺序即优先级；全部 HTTPS，明文镜像已删）.
    /// <para>
    /// 三台都是 v2 官方部署：主站 → 同后端镜像 → 独立第三候选。ajay.app 不在表里（B 站查不到，
    /// 只在用户手选官方站时才用）；v1 的两个裸域 DNS 已死，也不再占位.
    /// </para>
    /// </summary>
    public static SponsorServerNode[] BuiltInNodes { get; } =
    [
        new("prts-primary", new Uri(PrimaryUrl), "primary"),
        new("mugendaimewtype-mirror", new Uri(MirrorUrl), "mirror"),
        new("wuyuan-third", new Uri(ThirdCandidateUrl), "third"),
    ];

    private readonly TimeProvider _clock;
    private readonly string? _cachePath;
    private static string? _sharedCachePath;
    private readonly object _gate = new();
    private readonly Dictionary<string, NodeHealth> _health = new(StringComparer.OrdinalIgnoreCase);
    private SponsorServerSnapshot _snapshot;
    private DateTimeOffset _lastAutoAttemptUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastAutoSuccessUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastManualAttemptUtc = DateTimeOffset.MinValue;
    private int _autoRefreshRunning;

    /// <summary>
    /// Initializes a new instance of the <see cref="SponsorServerRegistry"/> class.
    /// </summary>
    /// <param name="clock">时钟（测试注入）.</param>
    /// <param name="cachePath">清单缓存文件路径；<c>null</c> 表示不落盘.</param>
    public SponsorServerRegistry(TimeProvider clock, string? cachePath = null)
    {
        _clock = clock ?? TimeProvider.System;
        _cachePath = cachePath;
        _snapshot = new SponsorServerSnapshot(BuiltInVersion, BuiltInNodes);
        TryLoadCachedSnapshot();
    }

    /// <summary>
    /// 当前生效的清单.
    /// </summary>
    public SponsorServerSnapshot CurrentSnapshot
    {
        get
        {
            lock (_gate)
            {
                return _snapshot;
            }
        }
    }

    /// <summary>
    /// 校验并归一化自定义服务器地址；空输入返回 <c>true</c> 且 <paramref name="normalized"/> 为 <c>null</c>（走官方自动）.
    /// </summary>
    /// <param name="raw">用户输入.</param>
    /// <param name="normalized">归一化结果（末尾一定带 <c>/</c>）.</param>
    /// <param name="isHttps">是否 HTTPS.</param>
    /// <returns>是否合法.</returns>
    public static bool TryNormalizeServerAddress(string? raw, out Uri? normalized, out bool isHttps)
    {
        normalized = null;
        isHttps = false;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxCustomAddressLength || trimmed.Any(char.IsControl))
        {
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 带账号信息 / 查询 / 片段的地址一律拒：那既可能是误粘，也可能是「把凭据塞进 URL」的形态.
        if (string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        var path = uri.AbsolutePath;
        path = string.IsNullOrEmpty(path) ? "/" : path.EndsWith('/') ? path : path + "/";

        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.ToLowerInvariant(),
            Host = uri.Host.ToLowerInvariant(),
            Path = path,
            Query = string.Empty,
            Fragment = string.Empty,
        };
        if (builder.Uri.IsDefaultPort)
        {
            builder.Port = -1;
        }

        normalized = builder.Uri;
        isHttps = string.Equals(normalized.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        return true;
    }

    /// <summary>
    /// 读接口（GET）的候选顺序：自定义地址独占；否则「健康 HTTPS → 冷却中 HTTPS → 健康 HTTP（仅放行时）→ 冷却 HTTP」.
    /// <para>
    /// v2 内置表里已经没有明文节点，所以 <paramref name="allowHttpMirrorFallback"/> 现在只是
    /// 「老动态清单里若还留着 http 节点，要不要兜底」的开关，默认路径上不产生任何候选.
    /// </para>
    /// </summary>
    /// <param name="customServerAddress">自定义地址（可为空）.</param>
    /// <param name="allowHttpMirrorFallback">是否允许只读回退到明文镜像（v2 已无内置明文节点）.</param>
    /// <returns>候选基地址.</returns>
    public IReadOnlyList<Uri> GetReadCandidates(string? customServerAddress, bool allowHttpMirrorFallback)
    {
        if (!string.IsNullOrWhiteSpace(customServerAddress))
        {
            if (TryNormalizeServerAddress(customServerAddress, out var custom, out _) && custom is not null)
            {
                return new List<Uri>(1) { custom };
            }

            return [];
        }

        var now = _clock.GetUtcNow();
        SponsorServerSnapshot snapshot;
        Dictionary<string, NodeHealth> health;
        lock (_gate)
        {
            snapshot = _snapshot;
            PruneExpiredLocked(now);
            health = new Dictionary<string, NodeHealth>(_health, StringComparer.OrdinalIgnoreCase);
        }

        var healthyHttps = new List<Uri>();
        var cooledHttps = new List<Uri>();
        var healthyHttp = new List<Uri>();
        var cooledHttp = new List<Uri>();

        foreach (var node in snapshot.Nodes)
        {
            var isCooled = health.TryGetValue(Key(node.Address), out var state) && state.CooldownUntil > now;
            if (node.IsHttps)
            {
                (isCooled ? cooledHttps : healthyHttps).Add(node.Address);
            }
            else if (allowHttpMirrorFallback)
            {
                (isCooled ? cooledHttp : healthyHttp).Add(node.Address);
            }
        }

        var ordered = new List<Uri>(healthyHttps.Count + cooledHttps.Count + healthyHttp.Count + cooledHttp.Count);
        ordered.AddRange(healthyHttps);
        ordered.AddRange(cooledHttps);
        ordered.AddRange(healthyHttp);
        ordered.AddRange(cooledHttp);
        return ordered;
    }

    /// <summary>
    /// 写接口（POST）的目标：只有 HTTPS.
    /// <para>
    /// 自定义地址是 HTTPS 就用它；用户坚持填 HTTP 时**不接受**，退回官方 HTTPS 节点 ——
    /// 投票/提交带贡献者标识，明文发出去等于把一个可关联到账号的标记交给链路上的每个人.
    /// </para>
    /// </summary>
    /// <param name="customServerAddress">自定义地址（可为空）.</param>
    /// <returns>写入目标基地址.</returns>
    public Uri GetWriteTarget(string? customServerAddress)
    {
        if (!string.IsNullOrWhiteSpace(customServerAddress)
            && TryNormalizeServerAddress(customServerAddress, out var custom, out var isHttps)
            && custom is not null
            && isHttps)
        {
            return custom;
        }

        var httpsCandidates = GetReadCandidates(customServerAddress: null, allowHttpMirrorFallback: false);
        return httpsCandidates.Count > 0 ? httpsCandidates[0] : new Uri(PrimaryUrl);
    }

    /// <summary>
    /// 这台节点通了：清掉它的失败计数（下一次再坏从 2 分钟重新开始）.
    /// </summary>
    /// <param name="baseUri">节点基地址.</param>
    public void MarkNodeSucceeded(Uri baseUri)
    {
        lock (_gate)
        {
            _ = _health.Remove(Key(baseUri));
        }
    }

    /// <summary>
    /// 这台节点失败了一次：失败次数 +1，按指数退避算出冷却截止时间.
    /// </summary>
    /// <param name="baseUri">节点基地址.</param>
    /// <returns>本次冷却时长（便于日志）.</returns>
    public TimeSpan MarkNodeFailed(Uri baseUri)
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            var key = Key(baseUri);
            var failures = _health.TryGetValue(key, out var existing) ? existing.Failures + 1 : 1;
            var cooldown = ComputeCooldown(failures);
            _health[key] = new NodeHealth(failures, now + cooldown);
            return cooldown;
        }
    }

    /// <summary>
    /// 某台节点当前是否在冷却中（状态展示/日志用）.
    /// </summary>
    /// <param name="baseUri">节点基地址.</param>
    /// <returns>剩余冷却时长；不在冷却为 <see cref="TimeSpan.Zero"/>.</returns>
    public TimeSpan GetCooldownRemaining(Uri baseUri)
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            return _health.TryGetValue(Key(baseUri), out var state) && state.CooldownUntil > now
                ? state.CooldownUntil - now
                : TimeSpan.Zero;
        }
    }

    /// <summary>
    /// 应用一份清单快照（要求版本严格递增，且至少有一个 HTTPS 节点）.
    /// </summary>
    /// <param name="candidate">候选快照.</param>
    /// <returns>是否被采纳.</returns>
    public bool TryApplySnapshot(SponsorServerSnapshot candidate)
    {
        if (candidate is null || candidate.Nodes.Count == 0 || !candidate.Nodes.Any(n => n.IsHttps))
        {
            return false;
        }

        lock (_gate)
        {
            if (candidate.Version <= _snapshot.Version)
            {
                return false;
            }

            _snapshot = candidate with { UpdatedUtc = candidate.UpdatedUtc ?? _clock.GetUtcNow() };
            // 换了清单就换了主机集合，旧的冷却记录没有意义，清掉.
            _health.Clear();
        }

        TryPersistCachedSnapshot();
        return true;
    }

    /// <summary>
    /// 解析清单：同时接受 <c>/api/ota</c> 的信封（<c>{"servers":{...}}</c>）与上游 <c>ota/servers.json</c> 的裸对象.
    /// </summary>
    /// <param name="utf8Bytes">响应体.</param>
    /// <param name="snapshot">解析结果.</param>
    /// <returns>是否解析成功.</returns>
    public static bool TryParseOtaPayload(byte[]? utf8Bytes, out SponsorServerSnapshot? snapshot)
    {
        snapshot = null;
        if (utf8Bytes is null || utf8Bytes.Length == 0 || utf8Bytes.Length > MaxOtaPayloadBytes)
        {
            return false;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(
                utf8Bytes,
                new System.Text.Json.JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return false;
            }

            var section = root.TryGetProperty("servers", out var wrapped)
                && wrapped.ValueKind == System.Text.Json.JsonValueKind.Object
                ? wrapped
                : root;

            var data = section.TryGetProperty("data", out var nested)
                && nested.ValueKind == System.Text.Json.JsonValueKind.Object
                ? nested
                : section;

            if (!data.TryGetProperty("version", out var versionProp)
                || versionProp.ValueKind != System.Text.Json.JsonValueKind.Number
                || !versionProp.TryGetInt32(out var version)
                || version < 1)
            {
                return false;
            }

            if (!data.TryGetProperty("nodes", out var nodesProp)
                || nodesProp.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return false;
            }

            var nodes = new List<SponsorServerNode>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var declared = nodesProp.GetArrayLength();
            foreach (var item in nodesProp.EnumerateArray())
            {
                // 节点超上限直接判整份清单不可信：宁可继续用内置的，也不收一份被塞满的.
                if (nodes.Count >= MaxOtaNodes || item.ValueKind != System.Text.Json.JsonValueKind.Object)
                {
                    return false;
                }

                var id = item.TryGetProperty("id", out var idProp) && idProp.ValueKind == System.Text.Json.JsonValueKind.String
                    ? idProp.GetString()?.Trim()
                    : null;
                var address = item.TryGetProperty("address", out var addrProp) && addrProp.ValueKind == System.Text.Json.JsonValueKind.String
                    ? addrProp.GetString()?.Trim()
                    : null;
                var kind = item.TryGetProperty("kind", out var kindProp) && kindProp.ValueKind == System.Text.Json.JsonValueKind.String
                    ? kindProp.GetString()?.Trim()
                    : "mirror";

                if (string.IsNullOrWhiteSpace(id)
                    || string.IsNullOrWhiteSpace(address)
                    || string.IsNullOrWhiteSpace(kind)
                    || !TryNormalizeServerAddress(address, out var uri, out _)
                    || uri is null)
                {
                    // 单条坏掉就跳过这一条；但至少要留下一个 HTTPS，见下面的总检查.
                    continue;
                }

                if (seen.Add(uri.AbsoluteUri))
                {
                    nodes.Add(new SponsorServerNode(id, uri, kind));
                }
            }

            // 空 nodes 不再是「无效清单」：2026-12 起上游的 ota/servers.json 就是 {"version":N,"nodes":[]}，
            // 意思是「暂时没有动态清单，继续用内置表」。判成 Invalid 会让 fallback 路径全线落空、
            // 日志里也分不清「拉不到」和「拉到了但没内容」——这两种要能分开.
            // 但「声明了节点、却一个都没解析出来」仍然整份拒掉：那是格式坏掉或投毒的形态，不是空清单.
            if (declared > 0 && nodes.Count == 0)
            {
                return false;
            }

            // 有节点却一个 HTTPS 都没有，同样整份拒掉.
            if (nodes.Count > 0 && !nodes.Any(n => n.IsHttps))
            {
                return false;
            }

            snapshot = new SponsorServerSnapshot(version, nodes);
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 现在该不该自动去拉清单（24 小时成功间隔 / 6 小时失败重试；全部 HTTPS 失联时立刻允许）.
    /// </summary>
    /// <param name="allHttpsFailed">上一轮是否所有 HTTPS 节点都失败.</param>
    /// <returns>是否该拉.</returns>
    public bool ShouldScheduleAutoRefresh(bool allHttpsFailed)
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            if (_lastAutoSuccessUtc != DateTimeOffset.MinValue
                && now - _lastAutoSuccessUtc < AutoRefreshSuccessInterval
                && !allHttpsFailed)
            {
                return false;
            }

            if (_lastAutoAttemptUtc != DateTimeOffset.MinValue
                && now - _lastAutoAttemptUtc < AutoRefreshFailureInterval)
            {
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// 后台排一次自动刷新（不阻塞调用方；同一时刻只会有一次在飞）.
    /// </summary>
    /// <param name="httpClient">HTTP 客户端.</param>
    /// <param name="allHttpsFailed">是否全部 HTTPS 节点失联.</param>
    public void TryScheduleAutoRefresh(HttpClient httpClient, bool allHttpsFailed)
    {
        if (!ShouldScheduleAutoRefresh(allHttpsFailed))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _autoRefreshRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                // 快照回退**总是允许**：官方 /api/ota 现在稳定 503（连得上但明确不可用），
                // 用 allHttpsFailed 当门槛等于永远不开这条分支（那要求「所有节点连不上」）。
                _ = await RefreshFromOtaAsync(httpClient, allowFallbackSnapshot: true, isManual: false, cts.Token);
            }
            catch
            {
                // 自动刷新是尽力而为：拉不到就继续用当前清单.
            }
            finally
            {
                _ = Interlocked.Exchange(ref _autoRefreshRunning, 0);
            }
        });
    }

    /// <summary>
    /// 真正去拉清单：先逐个 HTTPS 节点的 <c>/api/ota</c>，全挂且允许时退回上游仓库快照.
    /// </summary>
    /// <param name="httpClient">HTTP 客户端.</param>
    /// <param name="allowFallbackSnapshot">是否允许走 jsDelivr 上的上游快照.</param>
    /// <param name="isManual">是否用户手动触发（手动有 15 秒限流）.</param>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>刷新结果.</returns>
    public async Task<SponsorOtaRefreshResult> RefreshFromOtaAsync(
        HttpClient httpClient,
        bool allowFallbackSnapshot,
        bool isManual,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            if (isManual
                && _lastManualAttemptUtc != DateTimeOffset.MinValue
                && now - _lastManualAttemptUtc < ManualRefreshMinInterval)
            {
                return new SponsorOtaRefreshResult(false, false, _snapshot.Version, "none", "RateLimited");
            }

            if (isManual)
            {
                _lastManualAttemptUtc = now;
            }
            else
            {
                _lastAutoAttemptUtc = now;
            }
        }

        foreach (var node in GetReadCandidates(customServerAddress: null, allowHttpMirrorFallback: false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = await TryFetchOtaBytesAsync(httpClient, new Uri(node, "api/ota"), cancellationToken);
            if (bytes is not null && TryParseOtaPayload(bytes, out var parsed) && parsed is not null)
            {
                var updated = TryApplySnapshot(parsed);
                lock (_gate)
                {
                    _lastAutoSuccessUtc = _clock.GetUtcNow();
                }

                return new SponsorOtaRefreshResult(updated, true, CurrentSnapshot.Version, "official-ota", updated ? "Updated" : "UpToDate");
            }
        }

        // 走到这里说明所有节点的 /api/ota 都没给出可用清单 —— 默认就该退到上游快照。
        // 以前是「上一次全部 HTTPS 都失败」才允许，但官方 /api/ota 现在**稳定 503**（不是连不上，
        // 是服务端明确不可用），那个条件永远不成立，fallback 分支等于死代码.
        if (allowFallbackSnapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = await TryFetchOtaBytesAsync(httpClient, UpstreamOtaFallbackUri, cancellationToken);
            if (bytes is not null && TryParseOtaPayload(bytes, out var parsed) && parsed is not null)
            {
                if (parsed.Nodes.Count == 0)
                {
                    // 上游快照是空的（当前就是这个状态）：算「连上了、没有新清单」，保留内置表，
                    // 不判 Invalid、不当 Unreachable，并记一次成功以免每 6 小时无谓重试.
                    lock (_gate)
                    {
                        _lastAutoSuccessUtc = _clock.GetUtcNow();
                    }

                    return new SponsorOtaRefreshResult(false, true, CurrentSnapshot.Version, "upstream-snapshot", "Empty");
                }

                var updated = TryApplySnapshot(parsed);
                lock (_gate)
                {
                    _lastAutoSuccessUtc = _clock.GetUtcNow();
                }

                return new SponsorOtaRefreshResult(updated, true, CurrentSnapshot.Version, "upstream-snapshot", updated ? "Updated" : "UpToDate");
            }
        }

        return new SponsorOtaRefreshResult(false, false, CurrentSnapshot.Version, "none", "Unreachable");
    }

    /// <summary>
    /// 手动刷新共享清单（设置页按钮；用自己的短连接，不借用业务那台 HttpClient）.
    /// </summary>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>刷新结果.</returns>
    public static async Task<SponsorOtaRefreshResult> RefreshSharedManuallyAsync(CancellationToken cancellationToken)
    {
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            UseCookies = false,
            UseDefaultCredentials = false,
            Credentials = null,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "BiliCopilot/SpnReg");
        return await Shared.RefreshFromOtaAsync(http, allowFallbackSnapshot: true, isManual: true, cancellationToken);
    }

    /// <summary>
    /// 进程内共享的注册表（业务与设置页共用同一份健康状态）.
    /// <para>
    /// 用 <see cref="Lazy{T}"/> 而不是直接 new：缓存路径要在**程序集加载时**由 UI 侧的
    /// <c>SponsorServerRegistryBootstrap</c>（<c>[ModuleInitializer]</c>）注入进来，
    /// 而本文件要保持零 WinRT 依赖，才能在测试工程里直接编译.
    /// </para>
    /// </summary>
    public static SponsorServerRegistry Shared => SharedLazy.Value;

    private static readonly Lazy<SponsorServerRegistry> SharedLazy = new(() => new SponsorServerRegistry(TimeProvider.System, _sharedCachePath));

    /// <summary>
    /// 注入共享实例的清单缓存路径（UI 侧在模块初始化时调一次；传 <c>null</c> 表示不落盘）.
    /// </summary>
    /// <param name="cachePath">缓存文件路径.</param>
    public static void ConfigureSharedCachePath(string? cachePath) => _sharedCachePath = cachePath;

    /// <summary>
    /// 设置页那一行「服务器节点」摘要.
    /// </summary>
    /// <param name="customServerAddress">自定义地址.</param>
    /// <param name="allowHttpMirrorFallback">是否放行明文镜像.</param>
    /// <returns>摘要文本.</returns>
    public string FormatStatusSummary(string? customServerAddress, bool allowHttpMirrorFallback)
    {
        if (!string.IsNullOrWhiteSpace(customServerAddress)
            && TryNormalizeServerAddress(customServerAddress, out var custom, out var isHttps)
            && custom is not null)
        {
            var schemeNote = isHttps ? "HTTPS" : "明文 HTTP（写入仍走 HTTPS）";
            return $"自定义节点（{schemeNote}）：{custom.AbsoluteUri.TrimEnd('/')}";
        }

        var snapshot = CurrentSnapshot;
        var httpsHosts = snapshot.Nodes.Where(n => n.IsHttps).Select(n => n.Address.Authority).ToArray();
        var httpHosts = snapshot.Nodes.Where(n => !n.IsHttps).Select(n => n.Address.Authority).ToArray();
        var chain = httpsHosts.Length > 0 ? string.Join(" → ", httpsHosts) : "bsbsb.top";
        if (allowHttpMirrorFallback && httpHosts.Length > 0)
        {
            chain += " → " + string.Join(" / ", httpHosts) + "（仅只读兜底）";
        }

        // 冷却中的节点也标出来：用户看到「为什么老是走第三台」时能自己解释.
        var now = _clock.GetUtcNow();
        Dictionary<string, NodeHealth> health;
        lock (_gate)
        {
            health = new Dictionary<string, NodeHealth>(_health, StringComparer.OrdinalIgnoreCase);
        }

        var cooled = snapshot.Nodes
            .Where(n => health.TryGetValue(Key(n.Address), out var state) && state.CooldownUntil > now)
            .Select(n => n.Address.Authority)
            .ToArray();
        var cooledNote = cooled.Length > 0 ? $"；冷却中：{string.Join(" / ", cooled)}" : string.Empty;

        return $"自动（清单 v{snapshot.Version}：{chain}）{cooledNote}";
    }

    /// <summary>
    /// 指数退避：2 分钟 × 2^(失败次数-1)，封顶 30 分钟.
    /// </summary>
    /// <param name="failures">连续失败次数（≥1）.</param>
    /// <returns>冷却时长.</returns>
    public static TimeSpan ComputeCooldown(int failures)
    {
        if (failures <= 1)
        {
            return CooldownBase;
        }

        // 2^(n-1) 很快就能顶到上限，先按 8 次封顶算，避免溢出.
        var exponent = Math.Min(failures - 1, 8);
        var ticks = CooldownBase.Ticks * (1L << exponent);
        return ticks >= CooldownCap.Ticks ? CooldownCap : TimeSpan.FromTicks(ticks);
    }

    private static string Key(Uri baseUri) => baseUri.AbsoluteUri;

    private static async Task<byte[]?> TryFetchOtaBytesAsync(HttpClient http, Uri uri, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, token);
                if (read == 0)
                {
                    break;
                }

                // 边读边卡上限：不先 Content-Length 判断，恶意响应可以不给长度.
                if (buffer.Length + read > MaxOtaPayloadBytes)
                {
                    return null;
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), token);
            }

            return buffer.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        var expired = _health.Where(p => p.Value.CooldownUntil <= now).Select(p => p.Key).ToArray();
        foreach (var key in expired)
        {
            _ = _health.Remove(key);
        }
    }

    private void TryLoadCachedSnapshot()
    {
        if (string.IsNullOrWhiteSpace(_cachePath) || !File.Exists(_cachePath))
        {
            return;
        }

        try
        {
            var bytes = File.ReadAllBytes(_cachePath);
            if (TryParseOtaPayload(bytes, out var parsed) && parsed is not null && parsed.Version > _snapshot.Version)
            {
                _snapshot = parsed;
            }
        }
        catch
        {
            // 缓存坏了就继续用内置节点：这里绝不能抛.
        }
    }

    private void TryPersistCachedSnapshot()
    {
        if (string.IsNullOrWhiteSpace(_cachePath))
        {
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            SponsorServerSnapshot snapshot;
            lock (_gate)
            {
                snapshot = _snapshot;
            }

            using var stream = new MemoryStream();
            using (var writer = new System.Text.Json.Utf8JsonWriter(stream, new System.Text.Json.JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", snapshot.Version);
                writer.WriteStartArray("nodes");
                foreach (var node in snapshot.Nodes)
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", node.Id);
                    writer.WriteString("address", node.Address.AbsoluteUri.TrimEnd('/'));
                    writer.WriteString("kind", node.Kind);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            // 原子替换：直接写目标文件的话，写一半断电会留下半份 JSON，下次启动读它解析失败.
            var temp = _cachePath + ".tmp";
            File.WriteAllBytes(temp, stream.ToArray());
            File.Move(temp, _cachePath, overwrite: true);
        }
        catch
        {
            // 写不下就算了：内存里的清单仍然生效.
        }
    }

    private readonly record struct NodeHealth(int Failures, DateTimeOffset CooldownUntil);
}