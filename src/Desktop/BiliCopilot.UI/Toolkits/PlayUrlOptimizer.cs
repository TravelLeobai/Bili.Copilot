// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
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
    /// 默认 CDN 镜像.
    /// </summary>
    public const string DefaultCdnHost = "upos-sz-mirrorhwo1.bilivideo.com";

    private static readonly string[] FallbackCdnHosts =
    [
        DefaultCdnHost,
        "upos-sz-mirrorcos.bilivideo.com",
        "upos-sz-mirrorali.bilivideo.com",
        "upos-sz-mirrorhw.bilivideo.com",
    ];

    private static readonly ConcurrentDictionary<string, bool> HostProbeCache = new();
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
        bool accelerate = true)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return baseUrl ?? string.Empty;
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

        // 直播地址不参与替换：直播走自己的 CDN，换成点播节点会直接没画面.

        if (accelerate && CdnAccelerator.IsEnabled)
        {
            try
            {
                await CdnAccelerator.RankHostsAsync(baseUrl, logger);
                var accelerated = allUrls
                    .Select(p => CdnAccelerator.Rewrite(p))
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .ToList();
                foreach (var url in accelerated)
                {
                    if (!allUrls.Contains(url))
                    {
                        allUrls.Insert(0, url);
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "CDN 加速处理失败，使用原始地址");
            }
        }

        var mirrorUrls = allUrls.Where(p => !AppToolkit.IsP2PUrl(p)).Distinct().ToList();
        var pcdnUrls = allUrls.Where(AppToolkit.IsP2PUrl).Distinct().ToList();

        // 1. 先用非 PCDN 的原始地址，逐个验活.
        foreach (var url in mirrorUrls)
        {
            if (await IsReachableAsync(url, userAgent, referer))
            {
                logger?.LogInformation("播放地址可用，直接使用：{Host}", GetHost(url));
                return url;
            }
        }

        // 2. 主机名替换成固定 CDN 镜像后验活.
        foreach (var host in GetCdnHosts())
        {
            foreach (var url in allUrls)
            {
                // 节点签名地址（mcdn / os=mcdn / v1/resource）换 host 必 403，直接跳过.
                if (MediaCdnSignature.IsBoundToHost(url))
                {
                    continue;
                }

                var replaced = ReplaceHost(url, host);
                if (replaced is null)
                {
                    continue;
                }

                // 换节点这条路必须实测：不能吃「这个 host 之前不通」的否定缓存，
            // 被劫持的往往是解析结果、过一阵就换回来了.
            if (await IsReachableAsync(replaced, userAgent, referer, useCache: false))
                {
                    logger?.LogInformation("播放地址已替换 CDN 主机：{From} => {To}", GetHost(url), host);
                    return replaced;
                }
            }
        }

        // 3. 兜底：优先非 PCDN 地址，其次原始地址.
        var fallback = mirrorUrls.FirstOrDefault() ?? pcdnUrls.FirstOrDefault() ?? baseUrl;
        logger?.LogWarning("未能验证播放地址可用性，回退到 {Host}", GetHost(fallback));
        return fallback;
    }

    /// <summary>
    /// 给出「同一媒体实体的备用地址」候选：只换 host，路径与签名原样保留.
    /// <para>
    /// 为什么只换 host 就敢用：B 站 upos 镜像之间同一份对象的路径相同、签名通用
    /// （换成 mcdn 那类与主机名绑定的地址必然 403，这里按 <see cref="MediaCdnSignature.IsBoundToHost"/>
    /// 排除）。代理里换地址只接受「路径相同」的候选，所以这些候选一定是同一份字节；
    /// 且这里<b>不做任何验活</b> —— 恢复路径上不允许用探测拖住播放（§5.4），
    /// 由代理真正发 Range 请求，成了就用，不成再换下一个.
    /// </para>
    /// </summary>
    /// <param name="url">当前地址.</param>
    /// <returns>备用地址列表（不含当前 host，不含绑主机签名的地址）；无法生成时为空表.</returns>
    public static IReadOnlyList<string> GetSameEntityAlternates(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || MediaCdnSignature.IsBoundToHost(url))
        {
            return [];
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return [];
        }

        var result = new List<string>(4);
        foreach (var host in GetCdnHosts())
        {
            if (string.Equals(host, uri.Host, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var replaced = ReplaceHost(url, host);
            if (!string.IsNullOrEmpty(replaced) && !result.Contains(replaced))
            {
                result.Add(replaced);
            }
        }

        return result;
    }

    private static bool IsOfficialCdnHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Host.Contains("bilivideo.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Contains("akamaized.net", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> GetCdnHosts()
    {
        var customHost = SettingsToolkit.ReadLocalSetting(SettingNames.PlayerCdnServer, DefaultCdnHost);
        var hosts = new List<string>();
        if (!string.IsNullOrWhiteSpace(customHost))
        {
            hosts.Add(customHost);
        }

        hosts.AddRange(FallbackCdnHosts);
        return hosts.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string GetHost(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;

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
    /// <returns>是否可用.</returns>
    public static Task<bool> IsPlayableAsync(string url, string userAgent, string referer)
        => IsReachableAsync(url, userAgent, referer);

    /// <summary>
    /// 换节点再验一次：第三方解锁（画质解锁）给回来的地址常常挂在被劫持的那台 CDN 上
    /// （upos-sz-mirrorhw 会 302 到第三方域），但路径里的签名对同一批镜像节点是通用的，
    /// 把 host 换掉往往就能播。
    /// </summary>
    /// <param name="url">原始地址.</param>
    /// <param name="userAgent">UA.</param>
    /// <param name="referer">Referer.</param>
    /// <returns>可用的替换地址；换了一圈都不行则 null.</returns>
    public static async Task<string?> TryRebindAsync(string url, string userAgent, string referer)
    {
        if (MediaCdnSignature.IsBoundToHost(url))
        {
            // 签名跟 host 绑死（mcdn / os=mcdn / v1/resource），换 host 必 403.
            return null;
        }

        foreach (var host in GetCdnHosts())
        {
            var replaced = ReplaceHost(url, host);
            if (replaced is null)
            {
                continue;
            }

            // 换节点这条路必须实测：不能吃「这个 host 之前不通」的否定缓存，
            // 被劫持的往往是解析结果、过一阵就换回来了.
            if (await IsReachableAsync(replaced, userAgent, referer, useCache: false))
            {
                return replaced;
            }
        }

        return null;
    }

    private static readonly ConcurrentDictionary<string, bool> HostIpv6Cache = new();

    private static async Task<bool> HasIpv6RecordAsync(string host)
    {
        if (HostIpv6Cache.TryGetValue(host, out var known))
        {
            return known;
        }

        var result = false;
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
            result = addresses.Any(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6);
        }
        catch (Exception)
        {
            // 解析失败不作为「有 IPv6」的结论，交给后面的探活去判.
            result = false;
        }

        HostIpv6Cache[host] = result;
        return result;
    }

    private static async Task<bool> IsReachableAsync(string url, string userAgent, string referer, bool useCache = true)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        // 只缓存「这个 host 不通」的否定结论；通了必须逐个 URL 实测。
        // 否则同一 host 上一条合法地址会把「换过 host 的合成地址」也连带判成可达，
        // 合成地址随后在代理里 403（mcdn 签名换 upos 主机就是这个下场）.
        if (useCache && HostProbeCache.TryGetValue(uri.Host, out var cached) && !cached)
        {
            return false;
        }

        // 本机 IPv6 出口不通（见 IpV4Connector / App.xaml.cs 的 DisableIPv6）：.NET 探测强制走 IPv4 会
        // 判成「可用」，但 mpv/libcurl 会先试 AAAA，直接 SSL connect error（curl 35）且不回退 IPv4，
        // 结果播放地址「验活通过、播放失败」。所以有 AAAA 记录的主机在这里直接判死，让上层换到纯 IPv4 镜像.
        if (await HasIpv6RecordAsync(uri.Host).ConfigureAwait(false))
        {
            if (useCache)
            {
                HostProbeCache[uri.Host] = false;
            }

            return false;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            request.Headers.TryAddWithoutValidation("Referer", referer);
            request.Headers.Range = new RangeHeaderValue(0, 9);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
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
                var trusted = target is not null && IsTrustedCdnHost(target.Host);
                if (!trusted)
                {
                    HostProbeCache[uri.Host] = false;
                }

                return trusted;
            }

            var success = response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.PartialContent;
            if (!success)
            {
                HostProbeCache[uri.Host] = false;
            }

            return success;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,

            // 不自动跟随跳转：验活要看第一跳是谁。
            // 实测 2026-12-01：upos-sz-mirrorhw.bilivideo.com 对 m4s 请求回 302，
            // Location 指到 zz12.yirujs.com（不是 B 站域名，而且自己也在 302 循环）——
            // 跟随跳转后判定成「可达」，于是播放器拿到一个第三方劫持地址：
            // mpv 报 Could not resolve hostname、Chromium 报 The element has no supported sources。
            AllowAutoRedirect = false,
        };

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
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

        string[] suffixes = ["bilivideo.com", "bilivideo.cn", "bilibili.com", "hdslb.com", "szbdyd.com"];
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
