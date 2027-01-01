// Copyright (c) Bili Copilot. All rights reserved.

using System.Net;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using Microsoft.Extensions.Logging;
using Richasy.WinUIKernel.Share.Toolkits;

namespace BiliCopilot.UI.Toolkits;

/// <summary>
/// 播放地址优化器.
/// 参考 BiliLite 的做法：优先选择非 PCDN 的镜像地址，其次做可达性校验，最后用固定 CDN 镜像替换主机名兜底.
/// </summary>
internal static class PlayUrlOptimizer
{
    /// <summary>
    /// 默认 CDN 镜像（实测 cos/ali 稳定性明显优于易被 302 劫持的 mirrorhw）.
    /// </summary>
    public const string DefaultCdnHost = "upos-sz-mirrorcos.bilivideo.com";

    private static readonly string[] FallbackCdnHosts =
    [
        "upos-sz-mirrorcos.bilivideo.com",
        "upos-sz-mirrorali.bilivideo.com",
        "upos-sz-mirrorhwo1.bilivideo.com",
        "upos-sz-mirrorhw.bilivideo.com",
    ];

    private static readonly HttpClient HttpClient = CreateHttpClient();

    /// <summary>
    /// 在若干候选地址中挑一个可用的播放地址.
    /// </summary>
    public static async Task<string> PickPlayableUrlAsync(
        string? baseUrl,
        IEnumerable<string>? backupUrls,
        string userAgent,
        string referer,
        ILogger? logger = null,
        string? cookie = null)
        => (await CheckSuppliedAsync(baseUrl, backupUrls, userAgent, referer, CancellationToken.None, logger, cookie)).Url;

    internal static async Task<(string Url, bool Reachable)> CheckSuppliedAsync(
        string? baseUrl, IEnumerable<string>? backupUrls, string userAgent, string referer,
        CancellationToken token, ILogger? logger = null, string? cookie = null)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return (string.Empty, false);
        }

        var allUrls = new List<string> { baseUrl };
        if (backupUrls is not null)
        {
            allUrls.AddRange(backupUrls.Where(p => !string.IsNullOrWhiteSpace(p)));
        }

        // 「不使用 P2P 节点」（PlayWithoutP2P）：
        // 照 BiliLite 的 HandleUrl 做法 —— 主地址的 host 不是官方 CDN（bilivideo.com / akamaized.net）
        // 就认为它是 PCDN 节点，先拿 backup 里第一个官方主机的地址顶上来；
        // 开关打开时再把 PCDN 地址整个剔掉，连兜底也不再回退到它.
        if (SettingsToolkit.ReadLocalSetting(SettingNames.PlayWithoutP2P, false))
        {
            var officialUrls = allUrls.Where(IsOfficialCdnHost).Distinct().ToList();
            if (officialUrls.Count > 0)
            {
                baseUrl = IsOfficialCdnHost(baseUrl) ? baseUrl : officialUrls[0];
                allUrls = officialUrls;
            }
            else
            {
                var nonP2PUrls = allUrls.Where(p => !AppToolkit.IsP2PUrl(p)).Distinct().ToList();
                if (nonP2PUrls.Count > 0)
                {
                    baseUrl = nonP2PUrls.Contains(baseUrl) ? baseUrl : nonP2PUrls[0];
                    allUrls = nonP2PUrls;
                }
            }
        }

        // 同一音质的主备地址按「官方 upos 镜像 → 其他官方域 → 节点绑定 PCDN」排序并分别验活.
        // 避免 mcdn.bilivideo.cn:8082 排在前面占掉探测窗口导致回退到死 PCDN（无声/打不开外挂音频）.
        var candidates = allUrls.Where(url => Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0)
            .Distinct()
            .OrderBy(UnlockDashSelection.RankMediaUrl)
            .Take(6)
            .ToArray();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromMilliseconds(2600));
        var checks = candidates.Select(url => IsReachableAsync(url, userAgent, referer, cts.Token, cookie)).ToArray();
        for (var i = 0; i < checks.Length; i++)
        {
            if (await checks[i])
            {
                token.ThrowIfCancellationRequested();
                await cts.CancelAsync();
                logger?.LogInformation("播放地址可用，直接使用：{Host}", GetHost(candidates[i]));
                return (candidates[i], true);
            }
        }

        // 直连主备全部失败时，对首个非节点绑定地址尝试并行换镜像，尽量避免退回死 PCDN.
        var rebindTarget = candidates.FirstOrDefault(static u => !MediaCdnSignature.IsBoundToHost(u));
        if (rebindTarget is not null)
        {
            var rebound = await TryRebindAsync(rebindTarget, userAgent, referer, token, cookie);
            if (rebound is not null)
            {
                logger?.LogInformation("播放地址换镜像后可用：{FromHost} => {ToHost}", GetHost(rebindTarget), GetHost(rebound));
                return (rebound, true);
            }
        }

        token.ThrowIfCancellationRequested();
        var fallback = candidates.FirstOrDefault() ?? baseUrl;
        logger?.LogWarning("未能验证播放地址可用性，回退到 {Host}", GetHost(fallback));
        return (fallback, false);
    }

    private static bool IsOfficialCdnHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Host.Contains("bilivideo.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Contains("akamaized.net", StringComparison.OrdinalIgnoreCase)
            // mountaintoys 是 B 站 PCDN 节点域，用户明确要求允许在播放中使用，不要被 P2P 过滤掉.
            || uri.Host.EndsWith(".mountaintoys.cn", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetHost(string url) => CdnRoute.Host(url);

    private static string? ReplaceHost(string url, string host)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        var builder = new UriBuilder(uri)
        {
            Host = host,
            Port = -1,
        };

        return builder.Uri.AbsoluteUri;
    }

    /// <summary>
    /// 单个地址验活（供「画质解锁地址」这类不走优选流程的分支使用）.
    /// <para>
    /// 判据与 <see cref="PickPlayableUrlAsync"/> 一致：只有 200/206，或跳到 B 站自家域名才算可用。
    /// 画质解锁拿到的地址如果被劫持到第三方域（实测 2026-12-01 那种 302 到 zz12.yirujs.com），
    /// 这里会判死，调用方应退回常规地址.
    /// </para>
    /// </summary>
    /// <param name="url">待验地址.</param>
    /// <param name="userAgent">UA.</param>
    /// <param name="referer">Referer.</param>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <param name="cookie">与播放器一致的 Cookie（为空则不带）.</param>
    /// <returns>是否可用.</returns>
    public static Task<bool> IsPlayableAsync(
        string url,
        string userAgent,
        string referer,
        CancellationToken cancellationToken = default,
        string? cookie = null)
        => IsReachableAsync(url, userAgent, referer, cancellationToken, cookie);

    /// <summary>
    /// 按「非 PCDN 官方节点 → PCDN 节点」分层并发探测，同层内用 <see cref="Task.WhenAny(IEnumerable{Task})"/> 返回首个可达地址并立即取消其余在飞请求，
    /// 避免单个慢节点（黑洞）阻塞其它已响应的健康节点，同时保持官方镜像高于 PCDN 的优先级.
    /// </summary>
    internal static async Task<string?> PickFirstPlayableAsync(
        IReadOnlyList<string> candidates,
        string userAgent,
        string referer,
        CancellationToken cancellationToken = default,
        string? cookie = null)
    {
        var list = candidates
            .Where(static u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToArray();
        if (list.Length == 0)
        {
            return null;
        }

        if (list.Length == 1)
        {
            return await IsReachableAsync(list[0], userAgent, referer, cancellationToken, cookie) ? list[0] : null;
        }

        // 分层竞速：先并发官方非 PCDN 节点（rank 0/1），全挂再并发 PCDN 节点（rank >= 2），
        // 避免 PCDN 抢先 20ms 挤掉健康的官方镜像，也避免死掉的 list[0] 卡死整条链路.
        var official = list.Where(static u => UnlockDashSelection.RankMediaUrl(u) < 2).ToArray();
        if (official.Length > 0)
        {
            var hit = await RaceFirstPlayableAsync(official, userAgent, referer, cancellationToken, cookie);
            if (hit is not null)
            {
                return hit;
            }
        }

        var pcdn = list.Where(static u => UnlockDashSelection.RankMediaUrl(u) >= 2).ToArray();
        if (pcdn.Length > 0)
        {
            return await RaceFirstPlayableAsync(pcdn, userAgent, referer, cancellationToken, cookie);
        }

        return null;
    }

    private static async Task<string?> RaceFirstPlayableAsync(
        string[] list,
        string userAgent,
        string referer,
        CancellationToken cancellationToken,
        string? cookie = null)
    {
        if (list.Length == 1)
        {
            return await IsReachableAsync(list[0], userAgent, referer, cancellationToken, cookie) ? list[0] : null;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = list
            .Select(async url => (Url: url, Ok: await IsReachableAsync(url, userAgent, referer, cts.Token, cookie)))
            .ToList();

        try
        {
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending);
                pending.Remove(finished);
                var (url, ok) = await finished;
                if (ok)
                {
                    await cts.CancelAsync();
                    return url;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }

        return null;
    }

    /// <summary>
    /// 并行换节点再验一次：实测串行探测 4 个镜像在死节点上会耗掉 8~16 秒；
    /// 并行探测拿到首个可用节点立即取消其余请求，通常 0.3~1.2 秒完成.
    /// </summary>
    public static async Task<string?> TryRebindAsync(
        string url,
        string userAgent,
        string referer,
        CancellationToken cancellationToken = default,
        string? cookie = null)
    {
        if (MediaCdnSignature.IsBoundToHost(url) || !CdnPolicy.ValidHost(CdnRoute.Host(url)))
        {
            // 签名跟 host 绑死（mcdn / os=mcdn / v1/resource），换 host 必 403.
            return null;
        }

        var replacements = FallbackCdnHosts
            .Select(host => ReplaceHost(url, host))
            .Where(r => r is not null && !string.Equals(r, url, StringComparison.OrdinalIgnoreCase))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (replacements.Length == 0)
        {
            return null;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = replacements
            .Select(async candidate => (Url: candidate, Ok: await IsReachableAsync(candidate, userAgent, referer, cts.Token, cookie)))
            .ToList();

        while (pending.Count > 0)
        {
            var finished = await Task.WhenAny(pending);
            pending.Remove(finished);
            var (candidate, ok) = await finished;
            if (ok)
            {
                await cts.CancelAsync();
                return candidate;
            }
        }

        return null;
    }

    private static async Task<bool> IsReachableAsync(string url, string userAgent, string referer, CancellationToken token = default, string? cookie = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            request.Headers.TryAddWithoutValidation("Referer", referer);
            if (!string.IsNullOrWhiteSpace(cookie))
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }

            // 不再发 Range: bytes=0-9：mpv 实际请求的是普通 GET（带 Cookie、无 Range）。
            // 假可用案例里探测拿 206、mpv 拿 403，就是探测请求形状和真实播放请求不一致造成的。
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(2800));
            using var response = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

            // 跳转必须看清楚跳到哪儿：B 站 CDN 会把请求 302 到另一台自己的节点（正常），
            // 但也会被劫持到第三方域（zz12.yirujs.com 就是实测遇到的那种，自己在 302 循环）。
            // 只有落在 B 站域里的跳转才算可用，否则这个地址交给播放器一定失败.
            if (response.StatusCode is HttpStatusCode.MovedPermanently
                or HttpStatusCode.Found
                or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect
                or HttpStatusCode.PermanentRedirect)
            {
                var location = response.Headers.Location;
                var target = location is null
                    ? null
                    : location.IsAbsoluteUri ? location : new Uri(uri, location);
                return target is not null && IsTrustedCdnHost(target.Host);
            }

            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            return string.IsNullOrEmpty(mediaType)
                || (!mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                    && !mediaType.Contains("json", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),

            // 不自动跟随跳转：验活要看第一跳是谁。
            // 实测 2026-12-01：upos-sz-mirrorhw.bilivideo.com 对 m4s 请求回 302，
            // Location 指到 zz12.yirujs.com（不是 B 站域名，而且自己也在 302 循环）——
            // 跟随跳转后判定成「可达」，于是播放器拿到一个第三方劫持地址：
            // mpv 报 Could not resolve hostname、Chromium 报 The element has no supported sources。
            AllowAutoRedirect = false,
        };

        var client = new HttpClient(Services.Http3Experiment.WrapHandler(handler))
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
        Services.Http3Experiment.ApplyClientDefaults(client);
        return client;
    }

    /// <summary>
    /// 判断跳转目标是不是 B 站自家的 CDN 域（第三方域名一律视为被劫持）.
    /// </summary>
    /// <param name="host">跳转目标主机.</param>
    /// <returns>是否可信.</returns>
    private static bool IsTrustedCdnHost(string host)
    {
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        string[] suffixes = ["bilivideo.com", "bilivideo.cn", "bilibili.com", "hdslb.com", "szbdyd.com", "mountaintoys.cn"];
        foreach (var suffix in suffixes)
        {
            if (host.Equals(suffix, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
