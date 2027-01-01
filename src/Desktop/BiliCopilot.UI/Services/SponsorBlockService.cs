// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services.Sponsor;
using BiliCopilot.UI.Toolkits;
using Microsoft.Extensions.Logging;
using Richasy.WinUIKernel.Share.Toolkits;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BiliCopilot.UI.Services;

/// <summary>
/// SponsorBlock 兼容服务（小电视空降助手 / SponsorBlock 镜像）.
/// 实现方式参考 hanydd/BilibiliSponsorBlock：
/// 1. 先用哈希前缀接口 <c>/api/skipSegments/{sha256(bvid)[..4]}</c> 拉同前缀的所有视频再按 videoID 过滤；
/// 2. 老服务不支持前缀接口时退回 <c>/api/skipSegments?videoID=</c>；
/// 3. 按 category + actionType 过滤，并做会话内缓存（同一 bvid + cid 5 分钟内不重复请求）。
/// </summary>
/// <remarks>
/// 缓存键必须带 cid：上游按 bvid 查（B 站视频的时间点是整条的），
/// 但仓储侧的「片段表」是按分 P 消费的 —— 只用 bvid 做键时，从第 1 P 换到第 3 P
/// 会命中第 1 P 那次查询的结果，跳过点就落在错的地方。
/// <para>
/// 多节点（P2）：请求顺序、健康判定、冷却与动态清单都在
/// <see cref="SponsorServerRegistry"/> 里；这里只负责「按候选顺序试、把结果喂回健康状态」。
/// </para>
/// </remarks>
public static class SponsorBlockService
{
    /// <summary>
    /// 官方实例（只含 YouTube 视频，B 站视频这里查不到，作为兜底）.
    /// </summary>
    public static readonly string OfficialServer = SponsorServerRegistry.OfficialUrl.TrimEnd('/');

    /// <summary>
    /// 小电视空降助手镜像（B 站专用）.
    /// </summary>
    public const string MirrorServer = "https://bsbsb.top";

    /// <summary>
    /// 自建 SponsorBlock 兼容镜像（B 站数据，实测可用的兜底）.
    /// </summary>
    public const string FallbackServer = "http://103.236.70.57:9876";

    /// <summary>
    /// 读取请求的重试次数上限（首次之外最多再试 2 次）.
    /// <para>
    /// 为什么是 2：一次查询最多 3 个请求位（1 首发 + 2 重试），
    /// 在 8 秒超时下最坏 24 秒；再放宽就会拖住播放器的首帧取片段流程。
    /// </para>
    /// </summary>
    /// <summary>
    /// 单次并发查询的上游服务器数量上限（按测速延迟升序选取前 N 台并发请求、互相补充数据）.
    /// </summary>
    public const int MaxConcurrentReadServers = 4;

    /// <summary>
    /// 并发批全部无结果时，继续兜底尝试的下一批节点上限.
    /// </summary>
    public const int MaxFallbackReadServers = 3;

    private const string UserAgentString = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

    private static readonly HttpClient Client = CreateClient();
    private readonly record struct SegmentOptions(string Categories, double MinDuration, string? Server, bool AllowHttp);

    private static readonly ConcurrentDictionary<string, (long Timestamp, SegmentOptions Options, IReadOnlyList<SponsorSegment> Segments)> Cache = new();
    private static readonly ConcurrentDictionary<string, string> BvidCache = new();

    /// <summary>
    /// 全局节点注册表（进程内单例；清单缓存在 LocalState/SponsorBlock/ota-servers.json，
    /// 路径由 <c>SponsorServerRegistryBootstrap</c> 在模块初始化时注入）.
    /// </summary>
    public static SponsorServerRegistry Registry => SponsorServerRegistry.Shared;

    /// <summary>
    /// 默认服务器：官方主站（<c>bsbsb.top</c>）.
    /// </summary>
    public static string DefaultServer => MirrorServer;

    /// <summary>
    /// 当前配置的服务器（自定义地址优先；留空即自动）.
    /// </summary>
    public static string CurrentServer
    {
        get
        {
            var server = SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockServer, string.Empty);
            return SponsorServerRegistry.TryNormalizeServerAddress(server, out var normalized, out _) && normalized is not null
                ? normalized.AbsoluteUri.TrimEnd('/')
                : DefaultServer;
        }
    }

    /// <summary>
    /// 是否允许在 HTTPS 节点全部失联时，只读回退到官方明文镜像（默认关闭，写入永远不走明文）.
    /// </summary>
    public static bool AllowHttpMirrorFallback
        => SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockAllowHttpMirror, false);

    /// <summary>
    /// 依次尝试的服务器列表（仅供展示/日志；真正的顺序由注册表按健康与冷却算）.
    /// </summary>
    public static IReadOnlyList<string> Servers
        => new List<string>(
            Registry.GetReadCandidates(CurrentCustomServer, AllowHttpMirrorFallback).Select(p => p.AbsoluteUri.TrimEnd('/')));

    private static string? CurrentCustomServer
    {
        get
        {
            var raw = SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockServer, string.Empty);
            return string.IsNullOrWhiteSpace(raw) ? null : raw;
        }
    }

    /// <summary>
    /// 把 AID 解析成 BVID：SponsorBlock 用小电视的 BV 号做 videoID，
    /// 而客户端拿到的快照里只有 aid（114929466089407 这种）.
    /// </summary>
    /// <param name="id">aid 或已经拿到的 BV 号.</param>
    /// <param name="logger">日志.</param>
    /// <returns>BVID；失败为 <c>null</c>.</returns>
    public static async Task<string?> ResolveBvidAsync(string id, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var trimmed = id.Trim();
        if (trimmed.StartsWith("BV", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (BvidCache.TryGetValue(trimmed, out var cached))
        {
            return cached;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.bilibili.com/x/web-interface/view?aid={WebUtility.UrlEncode(trimmed)}");
            request.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
            using var response = await Client.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("aid 转 bvid 失败：HTTP {Status}", (int)response.StatusCode);
                return null;
            }

            var content = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.TryGetProperty("data", out var data) &&
                data.TryGetProperty("bvid", out var bvidNode))
            {
                var bvid = bvidNode.GetString();
                if (!string.IsNullOrWhiteSpace(bvid))
                {
                    BvidCache[trimmed] = bvid;
                    logger?.LogInformation("aid {Aid} -> bvid {Bvid}", trimmed, bvid);
                    return bvid;
                }
            }

            logger?.LogWarning("aid 转 bvid 返回里没有 bvid 字段");
            return null;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "aid 转 bvid 异常");
            return null;
        }
    }

    /// <summary>
    /// 清空会话缓存.
    /// </summary>
    public static void ClearCache()
    {
        Cache.Clear();
        BvidCache.Clear();
    }

    /// <summary>
    /// 取指定视频的跳过片段.
    /// </summary>
    /// <param name="videoId">视频 BVID.</param>
    /// <returns>片段表.</returns>
    public static Task<IReadOnlyList<SponsorSegment>> GetSegmentsAsync(string videoId)
        => GetSegmentsAsync(videoId, null, null);

    /// <summary>
    /// 取指定视频的跳过片段（带日志）.
    /// </summary>
    /// <param name="videoId">视频 BVID.</param>
    /// <param name="logger">日志.</param>
    /// <returns>片段表.</returns>
    public static Task<IReadOnlyList<SponsorSegment>> GetSegmentsAsync(string videoId, ILogger? logger)
        => GetSegmentsAsync(videoId, null, logger);

    /// <summary>
    /// 取指定视频的跳过片段（带分 P cid）.
    /// </summary>
    /// <param name="videoId">视频 BVID.</param>
    /// <param name="cid">分 P 的 cid；拿不到时传 null（此时缓存键退化为只有 bvid）.</param>
    /// <param name="logger">日志.</param>
    /// <returns>片段表.</returns>
    public static async Task<IReadOnlyList<SponsorSegment>> GetSegmentsAsync(string videoId, string? cid, ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return [];
        }

        // 缓存键带 cid：换 P 之后不能复用上一 P 的片段表（见类注释）.
        // 上游查询本身只认 bvid，所以带 cid 的代价是换 P 会多查一次 —— 换来的是跳对位置.
        var cacheKey = BuildCacheKey(videoId, cid);
        // 片段表已经过筛选。开关、最短时长或节点变化后，旧的空结果也必须失效。
        var options = ReadSegmentOptions();
        if (Cache.TryGetValue(cacheKey, out var cached) && cached.Options == options
            && TimeProvider.System.GetElapsedTime(cached.Timestamp) < TimeSpan.FromMinutes(5))
        {
            logger?.LogInformation("空降助手命中缓存：{VideoId}（cid={Cid}）{Count} 段", videoId, string.IsNullOrEmpty(cid) ? "?" : cid, cached.Segments.Count);
            return cached.Segments;
        }

        var categories = options.Categories;
        var actionTypes = BuildActionTypeArray();
        var prefix = ComputeHashPrefix(videoId);
        var candidates = Registry.GetReadCandidates(options.Server, options.AllowHttp);
        void Store(IReadOnlyList<SponsorSegment> segments)
        {
            if (options == ReadSegmentOptions())
            {
                Cache[cacheKey] = (TimeProvider.System.GetTimestamp(), options, segments);
            }
        }

        if (candidates.Count == 0)
        {
            Store([]);
            return [];
        }

        var primaryBatch = candidates.Take(MaxConcurrentReadServers).ToArray();
        var primaryResults = await QueryBatchConcurrentlyAsync(primaryBatch, prefix, videoId, categories, actionTypes, logger);
        var merged = SegmentPlanner.MergeServerSegments(primaryResults);
        var triedCount = primaryBatch.Length;

        if (merged.Count == 0 && candidates.Count > primaryBatch.Length)
        {
            var fallbackBatch = candidates.Skip(primaryBatch.Length).Take(MaxFallbackReadServers).ToArray();
            var fallbackResults = await QueryBatchConcurrentlyAsync(fallbackBatch, prefix, videoId, categories, actionTypes, logger);
            merged = SegmentPlanner.MergeServerSegments(fallbackResults);
            triedCount += fallbackBatch.Length;
        }

        if (merged.Count > 0)
        {
            Store(merged);
            return merged;
        }

        // 所有节点都通了但都没数据，或者全都不通：两种都缓存空结果，5 分钟内不再打网络.
        logger?.LogWarning("空降助手：所有候选节点都没拿到片段（{VideoId}，cid={Cid}，并发试了 {Count} 台）", videoId, string.IsNullOrEmpty(cid) ? "?" : cid, triedCount);
        Store([]);
        return [];
    }

    private static async Task<IReadOnlyList<SponsorSegment>?[]> QueryBatchConcurrentlyAsync(
        IReadOnlyList<Uri> servers,
        string prefix,
        string videoId,
        string categories,
        string actionTypes,
        ILogger? logger)
    {
        var tasks = servers.Select(server => QuerySingleServerAsync(server, prefix, videoId, categories, actionTypes, logger));
        return await Task.WhenAll(tasks);
    }

    private static async Task<IReadOnlyList<SponsorSegment>?> QuerySingleServerAsync(
        Uri server,
        string prefix,
        string videoId,
        string categories,
        string actionTypes,
        ILogger? logger)
    {
        // 1. 前缀接口（小电视空降助手的主路径）.
        var byPrefix = await TryQueryPrefixAsync(server, prefix, videoId, categories, actionTypes, logger);
        if (byPrefix is { Count: > 0 })
        {
            return byPrefix;
        }

        // 2. 前缀接口没记录时，再用 videoID 直查（有些镜像只实现了这一种）.
        var byVideoId = await TryQueryVideoAsync(server, videoId, categories, actionTypes, logger);
        return byVideoId is { Count: > 0 } ? byVideoId : byPrefix ?? byVideoId;
    }

    /// <summary>
    /// 计算缓存键：<c>bvid#cid</c>；cid 为空时只用 bvid.
    /// </summary>
    /// <param name="videoId">视频 BVID.</param>
    /// <param name="cid">分 P cid，可为 null.</param>
    /// <returns>缓存键.</returns>
    public static string BuildCacheKey(string videoId, string? cid)
        => string.IsNullOrWhiteSpace(cid)
            ? videoId ?? string.Empty
            : string.Concat(videoId ?? string.Empty, "#", cid);

    /// <summary>
    /// 计算 SponsorBlock 用的哈希前缀：sha256(bvid) 的十六进制前 4 位.
    /// </summary>
    /// <param name="videoId">BVID.</param>
    /// <returns>4 位十六进制前缀.</returns>
    public static string ComputeHashPrefix(string videoId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(videoId));
        var builder = new StringBuilder(64);
        foreach (var b in bytes)
        {
            _ = builder.Append(b.ToString("x2"));
        }

        return builder.ToString(0, 4);
    }

    /// <summary>
    /// 用户启用的类别集合（读设置；含固定启用的几个类别）.
    /// <para>
    /// 对外暴露是为了让合并/校验（<c>SegmentPlanner.Plan</c>）能把「用户关掉的类别」
    /// 从四路来源的并集里一起剔掉 —— 原来只有 SponsorBlock 那一路在解析时过滤，
    /// AI / 云端 / Bilijump 的路子绕过了这道闸.
    /// </para>
    /// </summary>
    /// <returns>类别集合（大小写不敏感）.</returns>
    public static IReadOnlySet<string> GetEnabledCategories() => GetEnabledCategorySet();

    /// <summary>
    /// 合并/校验阶段用的类别白名单：用户启用的类别 + 那些「没有独立类别开关」的来源类别.
    /// <para>
    /// 为什么不直接拿 <see cref="GetEnabledCategories"/> 去过滤四路来源的并集：
    /// 那张集合只描述 SponsorBlock 的类别词表（sponsor / intro / outro …），
    /// AI 与云端来源用的是 <c>ai</c> / <c>cloud</c>，它们由各自的总开关控制，
    /// 拿前者过滤会把这两路整批删掉.
    /// </para>
    /// </summary>
    /// <returns>白名单类别集合.</returns>
    public static IReadOnlySet<string> GetPlanCategoryAllowList()
    {
        var set = new HashSet<string>(GetEnabledCategorySet(), StringComparer.OrdinalIgnoreCase)
        {
            "ai",
            "cloud",
        };
        return set;
    }

    private static async Task<IReadOnlyList<SponsorSegment>?> TryQueryPrefixAsync(
        Uri server,
        string prefix,
        string videoId,
        string categories,
        string actionTypes,
        ILogger? logger)
    {
        var url = new Uri(server, $"api/skipSegments/{prefix}?categories={WebUtility.UrlEncode(categories)}&actionTypes={WebUtility.UrlEncode(actionTypes)}");
        var content = await TryGetAsync(url, logger, server, "prefix");
        if (content is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var entry in document.RootElement.EnumerateArray())
            {
                // 前缀接口返回的是「同前缀视频」列表，需要自己挑出当前 bvid.
                if (entry.ValueKind == JsonValueKind.Object &&
                    entry.TryGetProperty("videoID", out var idNode) &&
                    string.Equals(idNode.GetString(), videoId, StringComparison.OrdinalIgnoreCase))
                {
                    var segments = ParseSegments(entry, logger);
                    logger?.LogInformation("空降助手（{Server} 前缀接口）拿到 {Count} 段", server.Authority, segments.Count);
                    return segments;
                }
            }

            logger?.LogInformation("空降助手（{Server} 前缀接口）没有该视频的记录", server.Authority);
            return [];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<IReadOnlyList<SponsorSegment>?> TryQueryVideoAsync(
        Uri server,
        string videoId,
        string categories,
        string actionTypes,
        ILogger? logger)
    {
        var url = new Uri(server, $"api/skipSegments?videoID={WebUtility.UrlEncode(videoId)}&categories={WebUtility.UrlEncode(categories)}&actionTypes={WebUtility.UrlEncode(actionTypes)}");
        var content = await TryGetAsync(url, logger, server, "videoID");
        if (content is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            IReadOnlyList<SponsorSegment> segments;
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                // 查询接口直接返回片段数组，元素可能是 {segment,category,actionType} 或 {videoID,segments}.
                var list = new List<SponsorSegment>();
                foreach (var entry in document.RootElement.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (entry.TryGetProperty("segments", out _))
                    {
                        if (entry.TryGetProperty("videoID", out var idNode) &&
                            !string.Equals(idNode.GetString(), videoId, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        list.AddRange(ParseSegments(entry, logger));
                    }
                    else
                    {
                        var single = ParseSegment(entry);
                        if (single is not null)
                        {
                            list.Add(single);
                        }
                    }
                }

                segments = list;
            }
            else
            {
                segments = [];
            }

            logger?.LogInformation("空降助手（{Server} videoID 接口）拿到 {Count} 段", server.Authority, segments.Count);
            return segments;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 发一次只读请求，并把结果喂回节点健康状态.
    /// <para>
    /// 哪些结局算「这台坏了」：连接失败 / 超时 / 5xx / 408 / 429。
    /// 403、404 之类**不算**：那说明主机活着，只是这个路径不该走，换主机也没用.
    /// </para>
    /// </summary>
    private static async Task<string?> TryGetAsync(Uri url, ILogger? logger, Uri server, string mode)
    {
        try
        {
            Debug.WriteLine($"[SponsorBlock] {mode} {url}");
            using var request = SponsorRequestGuard.CreateReadRequest(url, UserAgentString);
            if (!SponsorRequestGuard.IsCredentialClean(request, out var offending))
            {
                // 这条不该发生（请求就是本文件造的），真发生说明有人往这里塞了头：拒绝发送.
                logger?.LogWarning("空降助手请求带了非白名单头 {Header}，已阻止发送", offending);
                return null;
            }

            var sw = Stopwatch.StartNew();
            using var response = await Client.SendAsync(request);
            sw.Stop();
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                Registry.MarkNodeSucceeded(server);
                Registry.RecordNodeLatency(server, sw.Elapsed.TotalMilliseconds);
                logger?.LogDebug("空降助手 {Server}（{Mode}）返回 404（{Ms:F0}ms）", server.Authority, mode, sw.Elapsed.TotalMilliseconds);
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                if (status is 408 or 429 || status >= 500)
                {
                    var cooldown = Registry.MarkNodeFailed(server);
                    logger?.LogInformation("空降助手 {Server}（{Mode}）返回 {Status}，冷却 {Minutes:F0} 分钟", server.Authority, mode, status, cooldown.TotalMinutes);
                }
                else
                {
                    // 主机活着：4xx 不是节点故障，别把好节点打进冷却.
                    Registry.MarkNodeSucceeded(server);
                    Registry.RecordNodeLatency(server, sw.Elapsed.TotalMilliseconds);
                    logger?.LogDebug("空降助手 {Server}（{Mode}）返回 {Status}", server.Authority, mode, status);
                }

                return null;
            }

            Registry.MarkNodeSucceeded(server);
            Registry.RecordNodeLatency(server, sw.Elapsed.TotalMilliseconds);
            return await response.Content.ReadAsStringAsync();
        }
        catch (Exception ex)
        {
            // 这一台不通（镜像掐连接、域名解析不了、TLS 握手失败）就换下一台，并记一次失败.
            var cooldown = Registry.MarkNodeFailed(server);
            logger?.LogDebug(ex, "空降助手 {Server}（{Mode}）请求失败，冷却 {Minutes:F0} 分钟", server.Authority, mode, cooldown.TotalMinutes);
            return null;
        }
    }

    private static IReadOnlyList<SponsorSegment> ParseSegments(JsonElement entry, ILogger? logger)
    {
        var minDuration = SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockMinDuration, 3d);
        var enabledCategories = GetEnabledCategorySet();
        var result = new List<SponsorSegment>();
        if (!entry.TryGetProperty("segments", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in array.EnumerateArray())
        {
            var segment = ParseSegment(item);
            if (segment is null)
            {
                continue;
            }

            if (segment.Duration < minDuration)
            {
                continue;
            }

            if (!enabledCategories.Contains(segment.Category))
            {
                continue;
            }

            result.Add(segment);
        }

        return result;
    }

    private static SponsorSegment? ParseSegment(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("segment", out var times) ||
            times.ValueKind != JsonValueKind.Array ||
            times.GetArrayLength() != 2)
        {
            return null;
        }

        var start = times[0].GetDouble();
        var end = times[1].GetDouble();
        if (end <= start)
        {
            return null;
        }

        var category = item.TryGetProperty("category", out var categoryNode) ? categoryNode.GetString() : "sponsor";
        var actionType = item.TryGetProperty("actionType", out var actionNode) ? actionNode.GetString() : "skip";
        return new SponsorSegment
        {
            Start = start,
            End = end,
            Category = string.IsNullOrWhiteSpace(category) ? "sponsor" : category,
            ActionType = string.IsNullOrWhiteSpace(actionType) ? "skip" : actionType,
            Source = "sponsorblock",
        };
    }

    private static HashSet<string> GetEnabledCategorySet()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "sponsor" };
        if (SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockIncludeSelfPromo, true))
        {
            set.Add("selfpromo");
        }

        if (SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockIncludeIntro, false))
        {
            set.Add("intro");
        }

        if (SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockIncludeOutro, false))
        {
            set.Add("outro");
        }

        set.Add("interaction");
        set.Add("preview");
        set.Add("music_offtopic");
        set.Add("filler");
        set.Add("poi_highlight");
        return set;
    }

    private static SegmentOptions ReadSegmentOptions()
        => new(BuildCategoryArray(), SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockMinDuration, 3d),
            CurrentCustomServer, AllowHttpMirrorFallback);

    private static string BuildCategoryArray() => ToJsonArray(GetEnabledCategorySet());

    /// <summary>
    /// 只跳过真正该跳的动作：skip / mute / full 都要（mute 由播放器按静音处理）.
    /// </summary>
    private static string BuildActionTypeArray() => ToJsonArray(new[] { "skip", "mute", "full" });

    private static string ToJsonArray(IEnumerable<string> values)
        => $"[{string.Join(",", values.Select(p => $"\"{p}\""))}]";

    private static HttpClient CreateClient()
    {
        // UseCookies = false 是硬要求：默认 handler 会带 CookieContainer，
        // 一旦复用内核那份 HttpClient，B 站 Cookie 就会被发到第三方节点.
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var client = new HttpClient(Http3Experiment.WrapHandler(handler)) { Timeout = TimeSpan.FromSeconds(8) };
        Http3Experiment.ApplyClientDefaults(client);
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgentString);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        return client;
    }
}