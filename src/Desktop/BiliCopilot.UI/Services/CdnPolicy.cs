// Copyright (c) Bili Copilot. All rights reserved.

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using BiliCopilot.UI.Models.Constants;

namespace BiliCopilot.UI.Services;

/// <summary>一次取源中一条轨的选择。仅将脱敏后的摘要和详情交给状态中心。</summary>
internal sealed record CdnRoute(string? Url, string Summary, string Detail, string[] Alternates)
{
    internal static string Host(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.IdnHost : "无";

    internal static CdnRoute Direct(string? url, string reason)
        => new(url, string.IsNullOrEmpty(url) ? "无独立轨道" : $"{reason} · {Host(url)}", "未执行 CDN 替换测速", []);

    public override string ToString() => Summary;
}

internal readonly record struct CdnSample(double Mbps, int FirstByteMs);

internal sealed record CdnPolicy(CdnReplaceMode Mode, bool Auto, string Manual, IReadOnlyList<string> Hosts, bool FilterPort, bool Akamai)
{
    internal static bool ValidHost(string host)
        => Uri.CheckHostName(host) == UriHostNameType.Dns && host.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase);

    internal async Task<CdnRoute> SelectAsync(
        string? original, IEnumerable<string>? backups, bool proxy, bool audio,
        Func<string, bool, CancellationToken, Task<CdnSample?>> probe,
        Func<Task<string>> fallback, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(original, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)
        {
            return CdnRoute.Direct(original, "无可测速地址");
        }

        var bypass = Mode switch
        {
            CdnReplaceMode.None => "未启用替换",
            CdnReplaceMode.ProxyOnly when !proxy => "仅代理模式，常规源",
            CdnReplaceMode.PcdnOnly when !IsSlow(uri) => "未命中 PCDN 规则",
            _ => null,
        };
        if (bypass is not null)
        {
            return CdnRoute.Direct(await fallback(), bypass);
        }

        // 不把非媒体代理的路径或授权参数发给公共镜像。
        if (proxy && !ValidHost(uri.IdnHost) && !uri.IdnHost.EndsWith(".bilivideo.cn", StringComparison.OrdinalIgnoreCase)
            && !uri.IdnHost.EndsWith(".bilivideo.net", StringComparison.OrdinalIgnoreCase))
        {
            return CdnRoute.Direct(original, "保留代理专用地址");
        }

        // PCDN 的签名不可跨节点复用。若 DASH 另给了独立签名的普通备用地址，
        // 用它自己的完整路径和查询参数取样，不把 PCDN 的参数拼到镜像地址上。
        var bound = MediaCdnSignature.IsBoundToHost(original);
        var urls = (backups ?? []).Prepend(original)
            .Where(url => Uri.TryCreate(url, UriKind.Absolute, out var source)
                && source.Scheme is "http" or "https" && source.UserInfo.Length == 0
                && ValidHost(source.IdnHost) && !IsSlow(source))
            .ToArray();
        var template = uri;
        if (bound)
        {
            if (urls.Length == 0)
            {
                return CdnRoute.Direct(await fallback(), "节点签名保护，无独立镜像");
            }

            template = new Uri(urls[0]);
        }

        var candidates = (Auto ? Hosts : new[] { Manual })
            .Where(ValidHost)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(host => urls.FirstOrDefault(url => CdnRoute.Host(url).Equals(host, StringComparison.OrdinalIgnoreCase))
                ?? new UriBuilder(template) { Scheme = "https", Port = -1, Host = host }.Uri.AbsoluteUri)
            .ToList();
        if (Auto)
        {
            foreach (var url in urls)
            {
                if (!candidates.Any(u => CdnRoute.Host(u) == CdnRoute.Host(url)))
                {
                    candidates.Add(url);
                }
            }
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        var samples = await Task.WhenAll(candidates.Select(async url =>
            (Url: url, Sample: await probe(url, audio, budget.Token).ConfigureAwait(false))));
        token.ThrowIfCancellationRequested();
        var ranked = samples.Where(x => x.Sample is { Mbps: > 0 })
            .OrderByDescending(x => x.Sample!.Value.Mbps)
            .ThenBy(x => x.Sample!.Value.FirstByteMs).ToList();
        var mode = Auto ? "自动优选" : "手动节点";
        var detail = $"原节点 {uri.IdnHost} · 可用 {ranked.Count}/{samples.Length}";
        if (bound)
        {
            detail += " · 保留节点签名，使用独立备用地址测速";
        }

        if (ranked.Count == 0)
        {
            var direct = await fallback();
            return new(direct, $"{mode}测速失败，回退 · {CdnRoute.Host(direct)}",
                detail + "\n未通过：" + string.Join("、", candidates.Select(CdnRoute.Host)), []);
        }

        var best = ranked[0];
        var speed = best.Sample!.Value;
        detail += "\n" + string.Join("\n", ranked.Select(x =>
            $"{CdnRoute.Host(x.Url)} · {x.Sample!.Value.Mbps:F2} Mbps · 首字节 {x.Sample.Value.FirstByteMs} ms"));
        var failed = samples.Where(x => x.Sample is null).Select(x => CdnRoute.Host(x.Url)).ToArray();
        if (failed.Length > 0)
        {
            detail += "\n未通过：" + string.Join("、", failed);
        }

        var alternates = ranked.Skip(1).Select(x => x.Url).ToArray();
        if (!Auto && best.Url != original && !IsSlow(uri))
        {
            alternates = [original];
        }
        return new(best.Url, $"{mode} · {CdnRoute.Host(best.Url)} · {speed.Mbps:F2} Mbps · {speed.FirstByteMs} ms", detail, alternates);
    }

    private bool IsSlow(Uri uri)
        => IPAddress.TryParse(uri.Host, out _)
        || MediaCdnSignature.IsBoundToHost(uri.AbsoluteUri)
        || (FilterPort && uri.Port is not (80 or 443))
        || uri.IdnHost == "upos-sz-mirror14b.bilivideo.com"
        || (Akamai && uri.IdnHost.EndsWith(".akamaized.net", StringComparison.OrdinalIgnoreCase));

    internal static async Task<CdnSample?> ProbeAsync(HttpClient client, string url, string userAgent, string referer, bool audio, CancellationToken token, string? cookie = null)
    {
        var size = audio ? 64 * 1024 : 128 * 1024;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        request.Headers.TryAddWithoutValidation("Referer", referer);
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        request.Headers.Range = new RangeHeaderValue(0, size - 1);
        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            var headers = response.Content.Headers;
            var type = headers.ContentType?.MediaType;
            if (response.StatusCode != HttpStatusCode.PartialContent || headers.ContentRange?.From != 0
                || headers.ContentRange.To != Math.Min(size, headers.ContentRange.Length ?? size) - 1
                || type?.StartsWith("text/", StringComparison.OrdinalIgnoreCase) == true
                || type?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var buffer = new byte[16384];
            var total = 0;
            var first = 0;
            while (total < size)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, size - total)), token).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                if (total == 0)
                {
                    first = (int)watch.ElapsedMilliseconds;
                }

                total += n;
            }

            return total >= Math.Min(size, headers.ContentRange.Length ?? size) && total > 0
                ? new CdnSample(total * 8 / 1_000_000d / Math.Max(watch.Elapsed.TotalSeconds, 0.001), first)
                : null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            return null;
        }
    }
}
