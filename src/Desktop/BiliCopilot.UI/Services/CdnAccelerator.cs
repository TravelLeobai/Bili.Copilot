// Copyright (c) Bili Copilot. All rights reserved.

using System.Diagnostics;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;

namespace BiliCopilot.UI.Services;

/// <summary>
/// CDN 加速器.
/// 逻辑参考 Bilibili Accelerator Lite 用户脚本：识别 PCDN/MCDN 链接，按模式替换主机，
/// 用候选池实测速度排名优选，卡顿或失败时轮换到下一个节点.
/// </summary>
internal static class CdnAccelerator
{

    /// <summary>
    /// 默认的媒体代理主机（脚本里的 proxyHost），把 MCDN 地址整体包一层代理.
    /// </summary>
    public const string MediaProxyHost = "proxy-tf-all-ws.bilivideo.com";

    /// <summary>
    /// 内置的公共解析服务器（可自行替换）.
    /// </summary>
    public static readonly IReadOnlyList<string> KnownProxyServers = new[]
    {
        "https://bili.nepnep.moe",
        "https://b.chuchai.vip",
        "https://api.example.com",
    };

    /// <summary>
    /// 当前使用的节点发生变化：自动优选换了节点、或用户手动切换.
    /// </summary>
    public static event EventHandler? HostChanged;

    private static readonly HttpClient HttpClient = CreateHttpClient();

    /// <summary>
    /// 是否启用 CDN 替换.
    /// </summary>
    public static bool IsEnabled
        => SettingsToolkit.ReadLocalSetting(SettingNames.ReplaceCdnEnabled, true);

    /// <summary>
    /// 给界面显示的当前节点（去掉了 .bilivideo.com 后缀）.
    /// </summary>
    public static string ActiveHostDisplay
    {
        get
        {
            if (!IsEnabled || Mode == CdnReplaceMode.None)
            {
                return string.Empty;
            }

            var host = CurrentHost;
            const string suffix = ".bilivideo.com";
            return host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                ? host[..^suffix.Length]
                : host;
        }
    }

    /// <summary>
    /// 开关 CDN 替换.
    /// </summary>
    /// <param name="value">是否启用.</param>
    public static void SetEnabled(bool value)
    {
        if (value && Mode == CdnReplaceMode.None)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.CdnReplaceMode, CdnReplaceMode.PcdnOnly);
        }

        SettingsToolkit.WriteLocalSetting(SettingNames.ReplaceCdnEnabled, value);
        CdnStatusBus.Report(value
            ? $"CDN 优选已开启，当前节点 {(string.IsNullOrWhiteSpace(ActiveHostDisplay) ? "默认" : ActiveHostDisplay)}"
            : "CDN 优选已关闭，走官方默认线路");
        RaiseHostChanged();
    }

    /// <summary>
    /// 通知界面刷新节点显示.
    /// </summary>
    public static void RaiseHostChanged()
        => HostChanged?.Invoke(null, EventArgs.Empty);

    /// <summary>
    /// 当前替换模式.
    /// </summary>
    public static CdnReplaceMode Mode
        => SettingsToolkit.ReadLocalSetting(SettingNames.CdnReplaceMode, CdnReplaceMode.PcdnOnly);

    /// <summary>
    /// 是否自动优选节点.
    /// </summary>
    public static bool AutoSelect
        => SettingsToolkit.ReadLocalSetting(SettingNames.CdnAutoSelect, true);

    /// <summary>
    /// 卡顿时自动切线.
    /// </summary>
    public static bool StallRecovery
        => SettingsToolkit.ReadLocalSetting(SettingNames.CdnStallSwitch, true);

    public static string ManualHost
    {
        get
        {
            var host = SettingsToolkit.ReadLocalSetting(SettingNames.PlayerCdnServer, string.Empty);
            return !string.IsNullOrWhiteSpace(host) && CdnPolicy.ValidHost(host)
                ? host.ToLowerInvariant() : PlayUrlOptimizer.DefaultCdnHost;
        }
    }

    public static string CurrentHost => AutoSelect ? "自动（按轨测速）" : ManualHost;

    internal static CdnPlayback StartPlayback(string? cookie = null)
        => new(ReadPolicy(), QualityUnlockService.IsEnabled,
            new(QualityUnlockService.AudioPreference, QualityUnlockService.Preference == UnlockQualityPreference.FullHd60),
            (url, audio, token) => CdnPolicy.ProbeAsync(HttpClient, url,
                Extensions.InternalHttpExtensions.VideoUserAgent, Extensions.InternalHttpExtensions.VideoReferer,
                audio, token, cookie),
            (url, backups, token) => PlayUrlOptimizer.CheckSuppliedAsync(
                url, backups, Extensions.InternalHttpExtensions.VideoUserAgent, Extensions.InternalHttpExtensions.VideoReferer,
                token, cookie: cookie));

    internal static Task<(string Url, int Quality, CdnSample Sample)?> GetOfficialMp4Async(
        string videoId, string cid, int quality, CancellationToken token)
        => OfficialMp4Fallback.TryGetAsync(HttpClient, videoId, cid, quality,
            Extensions.InternalHttpExtensions.VideoUserAgent, Extensions.InternalHttpExtensions.VideoReferer, token);

    private static CdnPolicy ReadPolicy()
    {
        var candidates = CdnPoolService.GetCandidates(60);
        var pool = GetRankedHosts().Where(h => candidates.Contains(h, StringComparer.OrdinalIgnoreCase))
            .Concat(candidates.Take(4)).Concat(candidates.Skip(4).Shuffle())
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();
        return new CdnPolicy(IsEnabled ? Mode : CdnReplaceMode.None, AutoSelect, ManualHost, pool,
            SettingsToolkit.ReadLocalSetting(SettingNames.CdnFilterPort, true),
            SettingsToolkit.ReadLocalSetting(SettingNames.CdnRewriteAkamai, false));
    }

    // 上次排名只影响候选顺序，不能当成本次音视频测速结果。
    public static IReadOnlyList<string> GetRankedHosts()
        => SettingsToolkit.ReadLocalSetting(SettingNames.CdnRankingCache, string.Empty)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(CdnPolicy.ValidHost).ToArray();

    public static string RotateHost()
    {
        var pool = GetRankedHosts().Concat(CdnPoolService.GetCandidates(60))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var next = pool[(pool.IndexOf(ManualHost) + 1) % pool.Count];
        SettingsToolkit.WriteLocalSetting(SettingNames.PlayerCdnServer, next);
        SettingsToolkit.WriteLocalSetting(SettingNames.CdnAutoSelect, false);
        RaiseHostChanged();
        return next;
    }

    /// <summary>
    /// 直接连 443，粗略衡量节点可达性与延迟.
    /// </summary>
    /// <param name="host">CDN 主机.</param>
    /// <returns>毫秒；失败 -1.</returns>
    public static async Task<int> ProbeTcpLatencyAsync(string host)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await client.ConnectAsync(host, 443, timeout.Token).ConfigureAwait(false);
            stopwatch.Stop();
            return client.Connected ? (int)stopwatch.ElapsedMilliseconds : -1;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "CDN 节点 TCP 测速失败：{Host}", host);
            return -1;
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var client = new HttpClient(Http3Experiment.WrapHandler(handler));
        Http3Experiment.ApplyClientDefaults(client);
        return client;
    }
}

/// <summary>
/// 启动期预热：把 <see cref="CdnAccelerator"/> 与 <see cref="QualityUnlockService"/> 的
/// 静态构造（建 HttpClient）先跑掉，cctor 不在 ASTA 续体上懒触发。
/// <para>
/// t185 起由 <see cref="Program"/> 在 <c>InitializeComWrappers()</c> 之后、<c>Application.Start</c>
/// 之前显式调用一次（原来是 <c>[ModuleInitializer]</c>；runtime#107699：模块加载期起线程/计时器
/// 会重入 InitializeRuntime 死锁，所以移到启动期显式调用）.
/// </para>
/// </summary>
internal static class StartupStaticWarmup
{
    internal static void Run()
    {
        _ = CdnAccelerator.KnownProxyServers;
        QualityUnlockService.WarmUp();
        Http3Experiment.WarmUp();
    }
}

