// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Quic;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;

namespace BiliCopilot.UI.Services;

/// <summary>
/// HTTP/3 实验开关与统一策略.
/// 开启时使用 <see cref="HttpVersion.Version30"/> + <see cref="HttpVersionPolicy.RequestVersionOrLower"/>，
/// 无 QUIC/UDP 能力时自动回落到 HTTP/2 或 HTTP/1.1，不硬失败.
/// </summary>
internal static class Http3Experiment
{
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
    /// 本地实验开关（SettingNames.ExperimentalHttp3），默认关闭.
    /// </summary>
    public static bool IsEnabled
    {
        get
        {
            try
            {
                return SettingsToolkit.ReadLocalSetting(SettingNames.ExperimentalHttp3, false);
            }
            catch (Exception ex)
            {
                // 启动期静态构造可能早于 Kernel/Application 初始化；此处回退关闭，不能把异常抛出到类型初始化器.
                Serilog.Log.Debug(ex, "读取 HTTP/3 实验开关失败，按关闭处理");
                return false;
            }
        }
    }

    /// <summary>
    /// 本机是否支持 QUIC.
    /// </summary>
    public static bool IsSupported => Supported.Value;

    /// <summary>
    /// 启动期写一条明确日志，记录开关与回落原因.
    /// </summary>
    public static void WarmUp()
    {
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
    /// 给 HttpClient 设置默认版本策略；未开启或不支持时保持原样.
    /// </summary>
    public static void ApplyClientDefaults(HttpClient client)
    {
        if (IsEnabled && IsSupported)
        {
            client.DefaultRequestVersion = HttpVersion.Version30;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        }
    }

    /// <summary>
    /// 包装 handler：在请求级应用 HTTP/3 策略并记录实际协商版本.
    /// </summary>
    public static HttpMessageHandler WrapHandler(HttpMessageHandler inner)
        => new HttpVersionMetricsHandler(inner);

    private sealed class HttpVersionMetricsHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var want3 = IsEnabled && IsSupported;
            if (want3)
            {
                request.Version = HttpVersion.Version30;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            }

            try
            {
                var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                Http3Metrics.Record(request.RequestUri?.Host, response.Version, want3);
                return response;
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
/// HTTP 协商版本统计：按域名记录 3.0 / 2.0 / 1.1 命中与回退/失败次数.
/// </summary>
internal static class Http3Metrics
{
    private static readonly ConcurrentDictionary<string, HostCounters> Hosts = new(StringComparer.OrdinalIgnoreCase);
    private static long _requests;
    private static long _h3;
    private static long _h2;
    private static long _h1;
    private static long _other;
    private static long _fallbacks;
    private static long _failures;

    public static void Record(string? host, Version version, bool wanted3)
    {
        var key = string.IsNullOrEmpty(host) ? "-" : host;
        var counters = Hosts.GetOrAdd(key, static _ => new HostCounters());
        var major = version.Major;
        counters.Add(major);
        Interlocked.Increment(ref _requests);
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
            Interlocked.Increment(ref _fallbacks);
            if (counters.MarkFallbackLogged())
            {
                Serilog.Log.Information("HTTP/3 回退：{Host} 实际协商 {Version}", key, version);
            }
        }

        if (Interlocked.Read(ref _requests) % 50 == 0)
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

        Serilog.Log.Debug("HTTP 请求失败：{Host} want3={Want3}", host ?? "-", wanted3);
    }

    public static string GetSummary()
    {
        var h3 = Interlocked.Read(ref _h3);
        var h2 = Interlocked.Read(ref _h2);
        var h1 = Interlocked.Read(ref _h1);
        var other = Interlocked.Read(ref _other);
        var requests = Interlocked.Read(ref _requests);
        var fallbacks = Interlocked.Read(ref _fallbacks);
        var failures = Interlocked.Read(ref _failures);
        var topHosts = Hosts.OrderByDescending(p => p.Value.H3)
            .ThenByDescending(p => p.Value.Total)
            .Take(8)
            .Select(p => $"{p.Key}:h3={p.Value.H3},h2={p.Value.H2},h1={p.Value.H1}")
            .ToArray();
        return $"requests={requests} 3.0={h3} 2.0={h2} 1.1={h1} other={other} fallbacks={fallbacks} failures={failures} hosts=[{string.Join("; ", topHosts)}]";
    }

    public static void LogSummary()
        => Serilog.Log.Information("HTTP 版本统计：{Summary}", GetSummary());

    private sealed class HostCounters
    {
        private long _h3;
        private long _h2;
        private long _h1;
        private long _total;
        private int _h3Logged;
        private int _fallbackLogged;

        public long H3 => Interlocked.Read(ref _h3);
        public long H2 => Interlocked.Read(ref _h2);
        public long H1 => Interlocked.Read(ref _h1);
        public long Total => Interlocked.Read(ref _total);

        public void Add(int major)
        {
            Interlocked.Increment(ref _total);
            switch (major)
            {
                case 3: Interlocked.Increment(ref _h3); break;
                case 2: Interlocked.Increment(ref _h2); break;
                case 1: Interlocked.Increment(ref _h1); break;
            }
        }

        public bool MarkH3Logged() => Interlocked.Exchange(ref _h3Logged, 1) == 0;

        public bool MarkFallbackLogged() => Interlocked.Exchange(ref _fallbackLogged, 1) == 0;
    }
}

