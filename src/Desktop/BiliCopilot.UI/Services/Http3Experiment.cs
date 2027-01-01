// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;

namespace BiliCopilot.UI.Services;

/// <summary>
/// HTTP/3 探测单域名结果.
/// </summary>
internal sealed record Http3HostProbeResult(
    string Host,
    string NegotiatedVersion,
    bool AltSvcAdvertisesH3,
    int StatusCode,
    long ElapsedMs,
    string? Error);

/// <summary>
/// HTTP/3 诊断探测汇总.
/// </summary>
internal sealed record Http3ProbeResult(
    bool QuicSupported,
    bool ExperimentEnabled,
    IReadOnlyList<Http3HostProbeResult> Hosts,
    string MetricsSummary);

/// <summary>
/// HTTP/3 实验开关与统一策略.
/// 开启时使用 <see cref="HttpVersion.Version30"/> + <see cref="HttpVersionPolicy.RequestVersionOrLower"/>，
/// 无 QUIC/UDP 能力或站点未宣称 h3 时自动回落到 HTTP/2 或 HTTP/1.1，不硬失败.
/// </summary>
internal static class Http3Experiment
{
    private static readonly Lock RegistryLock = new();
    private static readonly List<WeakReference<HttpClient>> RegisteredClients = [];

    private static readonly Lazy<bool> Supported = new(() =>
    {
        try
        {
            return QuicConnection.IsSupported;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "检测 QUIC 支持失败");
            return false;
        }
    });

    /// <summary>
    /// 本地实验开关（SettingNames.ExperimentalHttp3），默认关闭；
    /// 运行期通过 <see cref="SetEnabled"/> 动态同步到全部已注册 <see cref="HttpClient"/>.
    /// </summary>
    public static bool IsEnabled
    {
        get
        {
            if (field is bool cached)
            {
                return cached;
            }

            try
            {
                var read = SettingsToolkit.ReadLocalSetting(SettingNames.ExperimentalHttp3, false);
                field = read;
                return read;
            }
            catch (Exception ex)
            {
                // 启动期静态构造可能早于 Kernel/Application 初始化；此处回退关闭，不缓存失败值以便初始化后重读.
                Serilog.Log.Debug(ex, "读取 HTTP/3 实验开关失败，按关闭处理");
                return false;
            }
        }

        private set;
    }

    /// <summary>
    /// 本机是否支持 QUIC.
    /// </summary>
    public static bool IsSupported => Supported.Value;

    /// <summary>
    /// C# 14 扩展成员：统一判断响应头是否宣称 Alt-Svc h3.
    /// </summary>
    extension(HttpResponseMessage response)
    {
        public string? AltSvcHeader
            => response.Headers.TryGetValues("Alt-Svc", out var values)
                ? string.Join(", ", values)
                : null;

        public bool AdvertisesHttp3
            => response.AltSvcHeader is { } alt
                && (alt.Contains("h3=", StringComparison.OrdinalIgnoreCase)
                    || alt.Contains("h3-29=", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 启动期写一条明确日志，记录开关与回落原因.
    /// </summary>
    public static void WarmUp()
    {
        // 启动时重新从设置读一次，避免静态构造早于 LocalSettings 就绪缓存了旧值.
        try
        {
            IsEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.ExperimentalHttp3, false);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "WarmUp 读取 HTTP/3 实验开关失败");
        }

        if (!IsEnabled)
        {
            return;
        }

        if (!IsSupported)
        {
            Serilog.Log.Information("HTTP/3 实验已开启，但本机 QUIC 不可用：自动回落到 HTTP/2/1.1");
            return;
        }

        Serilog.Log.Information("HTTP/3 实验已开启：QUIC 可用，请求使用 Version30 + RequestVersionOrLower");
    }

    /// <summary>
    /// 运行期切换 HTTP/3 实验开关：立即持久化、刷新全部已注册 <see cref="HttpClient"/> 默认版本并记录日志.
    /// </summary>
    public static void SetEnabled(bool enabled)
    {
        IsEnabled = enabled;
        try
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.ExperimentalHttp3, enabled);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "写入 HTTP/3 实验开关失败");
        }

        ApplyToAllRegisteredClients();

        if (enabled)
        {
            Http3Metrics.Reset();
            Serilog.Log.Information(
                "HTTP/3 实验开关：已开启（QUIC 支持={Supported}，不支持或未宣称 h3 时自动回落）",
                IsSupported);
        }
        else
        {
            Serilog.Log.Information("HTTP/3 实验开关：已关闭（统计快照：{Summary}）", Http3Metrics.GetSummary());
        }
    }

    /// <summary>
    /// 给 HttpClient 注册并应用当前默认版本策略；运行期切换开关时会自动同步更新.
    /// </summary>
    public static void ApplyClientDefaults(HttpClient client, Version? fallbackVersion = null)
    {
        RegisterClient(client);
        ApplyClientDefaultsCore(client, IsEnabled && IsSupported, fallbackVersion);
    }

    /// <summary>
    /// 包装 handler：在请求级应用 HTTP/3 策略并记录实际协商版本与 Alt-Svc h3 宣称情况.
    /// </summary>
    public static HttpMessageHandler WrapHandler(HttpMessageHandler inner, Version? fallbackVersion = null)
        => new HttpVersionMetricsHandler(inner, fallbackVersion);

    /// <summary>
    /// 主动探测本机 QUIC 连通性及代表性站点的 HTTP/3 / Alt-Svc 状态.
    /// </summary>
    public static async Task<Http3ProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        var targets = new[]
        {
            "https://cloudflare-quic.com/",
            "https://api.bilibili.com/x/web-interface/nav",
            "https://i0.hdslb.com/bfs/face/member/noface.jpg",
        };

        var results = new List<Http3HostProbeResult>(targets.Length);
        using var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(5),
        };

        foreach (var raw in targets)
        {
            var uri = new Uri(raw);
            var sw = Stopwatch.StartNew();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri)
                {
                    Version = IsSupported ? HttpVersion.Version30 : HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                };
                req.Headers.TryAddWithoutValidation("User-Agent", SharedHttp.BrowserUserAgent);

                // 先发一次常规请求检查 Alt-Svc 与协商版本；如果是支持 h3 的站点且首跳走了 h2，再发一次补测看是否升级到 h3.
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                var altH3 = resp.AdvertisesHttp3;
                var negotiated = resp.Version;
                var status = (int)resp.StatusCode;

                if (IsSupported && altH3 && negotiated.Major < 3)
                {
                    using var retryReq = new HttpRequestMessage(HttpMethod.Get, uri)
                    {
                        Version = HttpVersion.Version30,
                        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                    };
                    retryReq.Headers.TryAddWithoutValidation("User-Agent", SharedHttp.BrowserUserAgent);
                    using var retryResp = await client.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        .ConfigureAwait(false);
                    negotiated = retryResp.Version;
                    altH3 = altH3 || retryResp.AdvertisesHttp3;
                    status = (int)retryResp.StatusCode;
                }

                sw.Stop();
                results.Add(new Http3HostProbeResult(
                    uri.Host,
                    negotiated.ToString(2),
                    altH3,
                    status,
                    sw.ElapsedMilliseconds,
                    null));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                sw.Stop();
                results.Add(new Http3HostProbeResult(
                    uri.Host,
                    "-",
                    false,
                    0,
                    sw.ElapsedMilliseconds,
                    ex.Message));
            }
        }

        return new Http3ProbeResult(IsSupported, IsEnabled, results, Http3Metrics.GetSummary());
    }

    private static void RegisterClient(HttpClient client)
    {
        lock (RegistryLock)
        {
            for (var i = RegisteredClients.Count - 1; i >= 0; i--)
            {
                if (!RegisteredClients[i].TryGetTarget(out var existing))
                {
                    RegisteredClients.RemoveAt(i);
                    continue;
                }

                if (ReferenceEquals(existing, client))
                {
                    return;
                }
            }

            RegisteredClients.Add(new WeakReference<HttpClient>(client));
        }
    }

    private static void ApplyToAllRegisteredClients()
    {
        var want3 = IsEnabled && IsSupported;
        lock (RegistryLock)
        {
            for (var i = RegisteredClients.Count - 1; i >= 0; i--)
            {
                if (!RegisteredClients[i].TryGetTarget(out var client))
                {
                    RegisteredClients.RemoveAt(i);
                    continue;
                }

                ApplyClientDefaultsCore(client, want3, fallbackVersion: null);
            }
        }
    }

    private static void ApplyClientDefaultsCore(HttpClient client, bool want3, Version? fallbackVersion)
    {
        if (want3)
        {
            client.DefaultRequestVersion = HttpVersion.Version30;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        }
        else
        {
            client.DefaultRequestVersion = fallbackVersion ?? HttpVersion.Version11;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        }
    }

    private sealed class HttpVersionMetricsHandler(HttpMessageHandler inner, Version? fallbackVersion) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var want3 = IsEnabled && IsSupported;
            if (want3)
            {
                request.Version = HttpVersion.Version30;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            }
            else if (fallbackVersion is not null)
            {
                request.Version = fallbackVersion;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            }

            try
            {
                var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                Http3Metrics.Record(request.RequestUri?.Host, response.Version, want3, response.AdvertisesHttp3);
                return response;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 调用方主动取消（滚动/切页/关闭）不计入 HTTP/3 回退或失败.
                throw;
            }
            catch
            {
                Http3Metrics.RecordFailure(request.RequestUri?.Host, want3);
                throw;
            }
        }
    }
}

/// <summary>
/// HTTP 协商版本统计：按域名记录 3.0 / 2.0 / 1.1 命中、Alt-Svc h3 宣称与真实回退/失败次数.
/// </summary>
internal static class Http3Metrics
{
    private static readonly ConcurrentDictionary<string, HostCounters> Hosts = new(StringComparer.OrdinalIgnoreCase);
    private static long _requests;
    private static long _h3;
    private static long _h2;
    private static long _h1;
    private static long _other;
    private static long _altSvcH3;
    private static long _fallbacks;
    private static long _failures;

    public static void Reset()
    {
        Hosts.Clear();
        Interlocked.Exchange(ref _requests, 0);
        Interlocked.Exchange(ref _h3, 0);
        Interlocked.Exchange(ref _h2, 0);
        Interlocked.Exchange(ref _h1, 0);
        Interlocked.Exchange(ref _other, 0);
        Interlocked.Exchange(ref _altSvcH3, 0);
        Interlocked.Exchange(ref _fallbacks, 0);
        Interlocked.Exchange(ref _failures, 0);
    }

    public static void Record(string? host, Version version, bool wanted3, bool advertisesH3)
    {
        var key = host.OrFallback("-");
        var counters = Hosts.GetOrAdd(key, static _ => new HostCounters());
        var major = version.Major;
        counters.Add(major, advertisesH3);
        var total = Interlocked.Increment(ref _requests);
        if (advertisesH3)
        {
            Interlocked.Increment(ref _altSvcH3);
        }

        switch (major)
        {
            case 3:
                Interlocked.Increment(ref _h3);
                if (counters.MarkH3Logged())
                {
                    Serilog.Log.Information("HTTP/3 命中：{Host} 协商为 {Version}", key, version);
                }

                break;
            case 2:
                Interlocked.Increment(ref _h2);
                break;
            case 1:
                Interlocked.Increment(ref _h1);
                break;
            default:
                Interlocked.Increment(ref _other);
                break;
        }

        if (wanted3 && major < 3)
        {
            if (advertisesH3)
            {
                Interlocked.Increment(ref _fallbacks);
                if (counters.MarkFallbackLogged())
                {
                    Serilog.Log.Information("HTTP/3 回退（已宣称 Alt-Svc h3）：{Host} 实际协商 {Version}", key, version);
                }
            }
            else if (counters.MarkNoAltSvcLogged())
            {
                Serilog.Log.Debug("HTTP/3 未宣称：{Host} 未返回 Alt-Svc h3，实际协商 {Version}", key, version);
            }
        }

        // 仅在实验开启或确实出现过 h3/回退记录时才定期写汇总，避免关闭开关后持续刷屏.
        if (total % 50 == 0 && (Http3Experiment.IsEnabled || Interlocked.Read(ref _h3) > 0 || Interlocked.Read(ref _fallbacks) > 0))
        {
            LogSummary();
        }
    }

    public static void RecordFailure(string? host, bool wanted3)
    {
        Interlocked.Increment(ref _failures);
        if (wanted3)
        {
            Interlocked.Increment(ref _fallbacks);
        }

        Serilog.Log.Debug("HTTP 请求失败：{Host} want3={Want3}", host.OrFallback("-"), wanted3);
    }

    public static string GetSummary()
    {
        var h3 = Interlocked.Read(ref _h3);
        var h2 = Interlocked.Read(ref _h2);
        var h1 = Interlocked.Read(ref _h1);
        var other = Interlocked.Read(ref _other);
        var altSvcH3 = Interlocked.Read(ref _altSvcH3);
        var requests = Interlocked.Read(ref _requests);
        var fallbacks = Interlocked.Read(ref _fallbacks);
        var failures = Interlocked.Read(ref _failures);
        var topHosts = Hosts.OrderByDescending(p => p.Value.H3)
            .ThenByDescending(p => p.Value.AltSvcH3)
            .ThenByDescending(p => p.Value.Total)
            .Take(6)
            .Select(p => $"{p.Key}:h3={p.Value.H3},h2={p.Value.H2},h1={p.Value.H1}{(p.Value.AltSvcH3 > 0 ? ",alt=h3" : string.Empty)}")
            .ToArray();
        return $"req={requests} 3.0={h3} 2.0={h2} 1.1={h1} altH3={altSvcH3} fallback={fallbacks} fail={failures}{(other > 0 ? $" other={other}" : string.Empty)} hosts=[{string.Join("; ", topHosts)}]";
    }

    public static void LogSummary()
        => Serilog.Log.Information("HTTP 版本统计：{Summary}", GetSummary());

    private sealed class HostCounters
    {
        private long _h3;
        private long _h2;
        private long _h1;
        private long _altSvcH3;
        private long _total;
        private int _h3Logged;
        private int _fallbackLogged;
        private int _noAltSvcLogged;

        public long H3 => Interlocked.Read(ref _h3);
        public long H2 => Interlocked.Read(ref _h2);
        public long H1 => Interlocked.Read(ref _h1);
        public long AltSvcH3 => Interlocked.Read(ref _altSvcH3);
        public long Total => Interlocked.Read(ref _total);

        public void Add(int major, bool advertisesH3)
        {
            Interlocked.Increment(ref _total);
            if (advertisesH3)
            {
                Interlocked.Increment(ref _altSvcH3);
            }

            switch (major)
            {
                case 3: Interlocked.Increment(ref _h3); break;
                case 2: Interlocked.Increment(ref _h2); break;
                case 1: Interlocked.Increment(ref _h1); break;
            }
        }

        public bool MarkH3Logged() => Interlocked.Exchange(ref _h3Logged, 1) == 0;

        public bool MarkFallbackLogged() => Interlocked.Exchange(ref _fallbackLogged, 1) == 0;

        public bool MarkNoAltSvcLogged() => Interlocked.Exchange(ref _noAltSvcLogged, 1) == 0;
    }
}
