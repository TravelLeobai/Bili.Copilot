// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services.Live;
using BiliCopilot.UI.Services.Media;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Authorization;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 画质解锁（第三方解析服务器）.
/// 参考「网盘下载助手」油猴脚本的做法：不转发地址，而是把 playurl 请求整体交给
/// 第三方服务器（脚本里的 box.home）代取，由它用高等级账号返回 dash 地址。
/// 服务器地址每天从上游脚本 / assets/home.txt 同步一次，用户也可以手填.
/// </summary>
internal static class QualityUnlockService
{
    /// <summary>
    /// 默认服务器（脚本 v0.0.6 里的 box.home）.
    /// </summary>
    public const string DefaultServer = "http://mxd.indevs.in";

    /// <summary>
    /// 默认上游主页（脚本的 @homepage，assets/home.txt 也挂在这里）.
    /// </summary>
    public const string DefaultHomePage = "http://mxd.indevs.in/hd2a";

    /// <summary>
    /// 默认用户脚本地址（上游提供的最小化脚本）.
    /// </summary>
    public const string DefaultScriptUrl = "http://mxd.indevs.in/hd2a/assets/min.baidu.user.js";

    /// <summary>成功结果的缓存时长.</summary>
    private static readonly TimeSpan UnlockSuccessTtl = TimeSpan.FromSeconds(90);

    /// <summary>失败结果的缓存时长（负缓存：避免失败后立刻重试）。.</summary>
    private static readonly TimeSpan UnlockFailureTtl = TimeSpan.FromSeconds(8);

    /// <summary>同一 bvid+cid 每分钟允许打服务端的次数.</summary>
    private const int ServerBudgetPerMinute = 6;

    private static readonly ConcurrentDictionary<string, (QualityUnlockResult Result, long Ticks, TimeSpan Ttl)> UnlockCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Task<QualityUnlockResult>> UnlockInFlight = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, (int Count, long WindowTicks)> ServerBudget = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, (string Name, string Face, bool Vip, int Level, int Money, string Region, long Ticks)> ProfileCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Task<(string Name, string Face, bool Vip, int Level, int Money, string Region)>> ProfileInFlight = new(StringComparer.Ordinal);
    private static readonly TimeSpan ProfileCacheTtl = TimeSpan.FromMinutes(2);

    private const int DefaultDailyQuota = 100;
    private static readonly Lock QuotaLock = new();
    private static bool _quotaLoaded;
    private static int _quotaTotal = DefaultDailyQuota;
    private static int _quotaUsed;
    private static bool _quotaUnlimited;
    private static bool _quotaCoinResetAvailable;
    private static DateTimeOffset _quotaUpdatedAt = DateTimeOffset.MinValue;
    private static int _backupQuotaTotal = DefaultDailyQuota;
    private static int _backupQuotaUsed;
    private static bool _backupQuotaUnlimited;
    private static bool _backupQuotaAvailable;
    private static DateTimeOffset _backupQuotaUpdatedAt = DateTimeOffset.MinValue;

    /// <summary>画质解锁额度/使用量变化时触发（UI 订阅后刷新额度卡片）.</summary>
    public static event EventHandler? QuotaChanged;

    private static void EnsureQuotaLoaded()
    {
        if (_quotaLoaded)
        {
            return;
        }

        lock (QuotaLock)
        {
            if (_quotaLoaded)
            {
                return;
            }

            _quotaTotal = Math.Max(1, SettingsToolkit.ReadLocalSetting(SettingNames.QualityUnlockQuotaTotal, DefaultDailyQuota));
            _quotaUsed = Math.Max(0, SettingsToolkit.ReadLocalSetting(SettingNames.QualityUnlockQuotaUsed, 0));
            _quotaUnlimited = SettingsToolkit.ReadLocalSetting(SettingNames.QualityUnlockQuotaUnlimited, false);
            var updated = SettingsToolkit.ReadLocalSetting(SettingNames.QualityUnlockQuotaUpdated, 0L);
            _quotaUpdatedAt = updated > 0 ? DateTimeOffset.FromUnixTimeSeconds(updated).ToLocalTime() : DateTimeOffset.MinValue;
            _backupQuotaTotal = Math.Max(1, SettingsToolkit.ReadLocalSetting(SettingNames.QualityUnlockBackupQuotaTotal, DefaultDailyQuota));
            _backupQuotaUsed = Math.Max(0, SettingsToolkit.ReadLocalSetting(SettingNames.QualityUnlockBackupQuotaUsed, 0));
            _backupQuotaUnlimited = SettingsToolkit.ReadLocalSetting(SettingNames.QualityUnlockBackupQuotaUnlimited, false);
            var backupUpdated = SettingsToolkit.ReadLocalSetting(SettingNames.QualityUnlockBackupQuotaUpdated, 0L);
            _backupQuotaUpdatedAt = backupUpdated > 0 ? DateTimeOffset.FromUnixTimeSeconds(backupUpdated).ToLocalTime() : DateTimeOffset.MinValue;
            _backupQuotaAvailable = backupUpdated > 0;
            _quotaLoaded = true;
        }
    }

    public static int QuotaTotal
    {
        get
        {
            EnsureQuotaLoaded();
            return _quotaTotal;
        }
    }

    public static int QuotaUsed
    {
        get
        {
            EnsureQuotaLoaded();
            return _quotaUsed;
        }
    }

    public static bool QuotaUnlimited
    {
        get
        {
            EnsureQuotaLoaded();
            return _quotaUnlimited;
        }
    }

    public static bool QuotaCoinResetAvailable
    {
        get
        {
            EnsureQuotaLoaded();
            return _quotaCoinResetAvailable;
        }
    }

    public static DateTimeOffset QuotaUpdatedAt
    {
        get
        {
            EnsureQuotaLoaded();
            return _quotaUpdatedAt;
        }
    }

    public static int BackupQuotaTotal
    {
        get
        {
            EnsureQuotaLoaded();
            return _backupQuotaTotal;
        }
    }

    public static int BackupQuotaUsed
    {
        get
        {
            EnsureQuotaLoaded();
            return _backupQuotaUsed;
        }
    }

    public static bool BackupQuotaUnlimited
    {
        get
        {
            EnsureQuotaLoaded();
            return _backupQuotaUnlimited;
        }
    }

    public static bool BackupQuotaAvailable
    {
        get
        {
            EnsureQuotaLoaded();
            return _backupQuotaAvailable;
        }
    }

    public static DateTimeOffset BackupQuotaUpdatedAt
    {
        get
        {
            EnsureQuotaLoaded();
            return _backupQuotaUpdatedAt;
        }
    }

    /// <summary>
    /// 解析解锁服务器 /api/bzusta 的额度字段。
    /// MXD 返回 today（今日已用次数，满 100 提示上限），bilihelper 返回 remainingParses/unlimited；
    /// 两种格式都归一成「总额度 / 已用额度」.
    /// </summary>
    internal static void ApplyQuotaResponse(string text, bool backup = false)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.TryGetProperty("code", out var codeNode)
                && codeNode.TryGetInt32(out var code) && code != 0)
            {
                return;
            }

            var data = root.TryGetProperty("data", out var dataNode) && dataNode.ValueKind == JsonValueKind.Object
                ? dataNode
                : root;
            var unlimited = data.TryGetProperty("unlimited", out var unlimitedNode)
                && unlimitedNode.ValueKind == JsonValueKind.True;
            var remaining = ReadQuotaInt(data, "remainingParses", "remaining_parses", "remaining");
            var today = ReadQuotaInt(data, "today", "used", "usedCount", "used_count");
            var total = ReadQuotaInt(data, "total", "limit", "dailyLimit", "daily_limit", "quota", "max");
            var coin = ReadQuotaInt(data, "coin") == 1;

            int nextTotal;
            int nextUsed;
            if (unlimited)
            {
                nextTotal = 0;
                nextUsed = 0;
            }
            else if (remaining.HasValue)
            {
                nextTotal = Math.Max(1, total ?? DefaultDailyQuota);
                nextUsed = Math.Clamp(nextTotal - remaining.Value, 0, nextTotal);
            }
            else if (today.HasValue)
            {
                nextTotal = Math.Max(today.Value, total ?? DefaultDailyQuota);
                nextUsed = Math.Max(0, today.Value);
            }
            else
            {
                return;
            }

            lock (QuotaLock)
            {
                if (backup)
                {
                    _backupQuotaTotal = nextTotal;
                    _backupQuotaUsed = nextUsed;
                    _backupQuotaUnlimited = unlimited;
                    _backupQuotaAvailable = true;
                    _backupQuotaUpdatedAt = DateTimeOffset.Now;
                }
                else
                {
                    _quotaTotal = nextTotal;
                    _quotaUsed = nextUsed;
                    _quotaUnlimited = unlimited;
                    _quotaCoinResetAvailable = coin;
                    _quotaUpdatedAt = DateTimeOffset.Now;
                }

                _quotaLoaded = true;
            }

            if (backup)
            {
                SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockBackupQuotaTotal, nextTotal);
                SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockBackupQuotaUsed, nextUsed);
                SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockBackupQuotaUnlimited, unlimited);
                SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockBackupQuotaUpdated, DateTimeOffset.Now.ToUnixTimeSeconds());
            }
            else
            {
                SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockQuotaTotal, nextTotal);
                SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockQuotaUsed, nextUsed);
                SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockQuotaUnlimited, unlimited);
                SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockQuotaUpdated, DateTimeOffset.Now.ToUnixTimeSeconds());
            }

            QuotaChanged?.Invoke(null, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "画质解锁额度解析失败");
        }
    }

    private static int? ReadQuotaInt(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    /// <summary>主动查询主服务器与 bilihelper 备用源的额度（设置页刷新按钮 / 打开设置页时调用）.</summary>
    public static async Task<bool> RefreshQuotaAsync(ILogger? logger = null)
    {
        try
        {
            var cookie = GlobalDependencies.Kernel.GetRequiredService<IBiliCookiesResolver>().GetCookieString();
            if (string.IsNullOrWhiteSpace(cookie))
            {
                return false;
            }

            var account = GlobalDependencies.Kernel.GetRequiredService<AccountViewModel>();
            var mid = account.MyProfile?.User?.Id ?? string.Empty;
            var csrf = ExtractCookieValue(cookie, "bili_jct");
            var cookieForServer = await PrepareCookieForServerAsync(cookie, logger).ConfigureAwait(false);
            var uiPair = await BuildUiPairAsync(cookieForServer, csrf, mid, logger).ConfigureAwait(false);
            var primary = QueryQuotaAsync(uiPair.Ui, Server, backup: false, logger);
            var backup = QueryQuotaAsync(uiPair.RichUi, BackupServer, backup: true, logger);
            var results = await Task.WhenAll(primary, backup).ConfigureAwait(false);
            return results[0] || results[1];
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "画质解锁额度查询失败");
            return false;
        }
    }

    private static async Task<bool> QueryQuotaAsync(string ui, string server, bool backup, ILogger? logger)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(14));
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{server}/api/bzusta")
            {
                Content = new StringContent($"{{\"ui\":{ui}}}", System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("Origin", server);
            request.Headers.TryAddWithoutValidation("Referer", $"{server}/hd2a/");
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            var client = backup ? BackupClient : Client;
            logger?.LogInformation("画质解锁额度请求：源={Source} url={Url}", backup ? "bilihelper" : "primary", request.RequestUri);
            using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            logger?.LogInformation(
                "画质解锁额度响应：源={Source} HTTP={Status} body={Body}",
                backup ? "bilihelper" : "primary",
                (int)response.StatusCode,
                Shorten(text, 500));
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            ApplyQuotaResponse(text, backup);
            return true;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "画质解锁额度查询失败：源={Source}", backup ? "bilihelper" : "primary");
            return false;
        }
    }

    private static bool TryTakeServerBudget(string bvid, string cid, ILogger? logger)
    {
        var key = string.Concat(bvid, "|", cid);
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var window = ServerBudget.AddOrUpdate(
            key,
            _ => (1, now),
            (_, old) => System.Diagnostics.Stopwatch.GetElapsedTime(old.WindowTicks) >= TimeSpan.FromMinutes(1)
                ? (1, now)
                : (old.Count + 1, old.WindowTicks));

        if (window.Count > ServerBudgetPerMinute)
        {
            logger?.LogWarning(
                "画质解锁：同一视频一分钟内已请求 {Count} 次，超过本地上限 {Limit}，本次不再打服务端（保护当日额度）",
                window.Count,
                ServerBudgetPerMinute);
            return false;
        }

        return true;
    }

    internal static void ClearUnlockCache()
    {
        UnlockCache.Clear();
        UnlockInFlight.Clear();
        ServerBudget.Clear();
        ProfileCache.Clear();
        ProfileInFlight.Clear();
    }

    /// <summary>
    /// 启动期预热（<see cref="StartupStaticWarmup"/> 调用）：读一个 static readonly 字段，确保
    /// 静态构造（HttpClient）已经在启动期跑完，不留在 ASTA 续体里懒触发.
    /// </summary>
    internal static void WarmUp() => _ = UnlockSuccessTtl;

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        // 解析服务器要拿 cookie 自己去 B 站取 playurl，实测一次 12~21 秒，
        // 原来给 12 秒会卡在半路（表现为 TaskCanceledException / Timeout of 12 seconds）.
        Timeout = TimeSpan.FromSeconds(60),
    };

    /// <summary>
    /// 是否启用画质解锁.
    /// </summary>
    public static bool IsEnabled
        => SettingsToolkit.ReadLocalSetting(SettingNames.QualityUnlockEnabled, true);

    /// <summary>
    /// 画质偏好：决定解锁时向解析服务要哪一档、以及进视频默认选哪档.
    /// 存进去的值可能是旧版本写下的（比如已删掉的「1080P 高码率优先」），
    /// 这里统一收敛到两个合法值上.
    /// </summary>
    public static UnlockQualityPreference Preference
    {
        get
        {
            var value = SettingsToolkit.ReadLocalSetting<UnlockQualityPreference>(
                SettingNames.UnlockQualityPreference,
                UnlockQualityPreference.AutoHighest);
            return Enum.IsDefined(value) ? value : UnlockQualityPreference.AutoHighest;
        }
    }

    /// <summary>
    /// 是否每次进入视频自动选最高画质（等价于偏好 = AutoHighest）.
    /// </summary>
    public static bool AutoMaxQuality => Preference == UnlockQualityPreference.AutoHighest;

    /// <summary>
    /// 按偏好给出要试的 qn 阶梯（从高到低）.
    /// </summary>
    /// <param name="currentQuality">内核当前给的档位，作为兜底.</param>
    /// <returns>候选 qn 序列.</returns>
    public static int[] GetQualityLadder(int currentQuality)
        => Preference switch
        {
            // 1080P 60 帧优先：没有 60 帧就退 1080P 高码率，最后才退当前档位.
            UnlockQualityPreference.FullHd60 => [116, 112, currentQuality],
            _ => [Math.Max(currentQuality, 120), 112, 80],
        };

    /// <summary>
    /// 按偏好挑一档「进视频后默认选这个」的 qn；返回 0 表示不干预.
    /// </summary>
    /// <param name="available">当前片源可选的 qn 集合.</param>
    /// <returns>要选的 qn，0 表示交给后续逻辑.</returns>
    public static int PickPreferredQuality(IEnumerable<int> available)
    {
        var list = available?.ToList() ?? [];
        if (list.Count == 0)
        {
            return 0;
        }

        if (Preference == UnlockQualityPreference.FullHd60)
        {
            // 60 帧 → 高码率 → 最高可用.
            if (list.Contains(116))
            {
                return 116;
            }

            if (list.Contains(112))
            {
                return 112;
            }

            return list.Max();
        }

        return list.Max();
    }



    /// <summary>
    /// 当前使用的解析服务器.
    /// </summary>
    public static string Server
    {
        get
        {
            var value = SettingsToolkit.ReadLocalSetting(SettingNames.QualityUnlockServer, DefaultServer);
            return string.IsNullOrWhiteSpace(value) ? DefaultServer : value.TrimEnd('/');
        }
    }

    /// <summary>
    /// 当前上游主页.
    /// </summary>
    public static string HomePage
    {
        get
        {
            var value = SettingsToolkit.ReadLocalSetting(SettingNames.QualityUnlockHomePage, DefaultHomePage);
            if (string.IsNullOrWhiteSpace(value))
            {
                return DefaultHomePage;
            }

            // hd2a.page.gd 已经不作数了，老配置里存着它就自动迁到新主页，
            // 否则每次同步都先卡在死域名上.
            var trimmed = value.TrimEnd('/');
            if (trimmed.Equals("https://hd2a.page.gd", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("http://hd2a.page.gd", StringComparison.OrdinalIgnoreCase))
            {
                return DefaultHomePage;
            }

            // 不要自作聪明把 http 升级成 https：mxd.indevs.in 只有 http 能用，
            // 走 https 会卡在 TLS 握手直到超时，整条解锁链路被判失败、回退常规地址.
            return trimmed;
        }
    }

    /// <summary>
    /// 上次同步时间.
    /// </summary>
    public static DateTimeOffset LastSync
        => DateTimeOffset.FromUnixTimeSeconds(SettingsToolkit.ReadLocalSetting(SettingNames.QualityUnlockLastSync, 0L)).ToLocalTime();

    /// <summary>
    /// 是否需要同步（距上次超过 24 小时）.
    /// </summary>
    public static bool NeedSync => DateTimeOffset.Now - LastSync > TimeSpan.FromHours(24);

    /// <summary>
    /// 从上游同步服务器地址.
    /// 依次尝试：<c>{homepage}/assets/home.txt</c>（脚本自己用的重定向文件）→ 上游用户脚本里解析 <c>home:</c> 字段.
    /// </summary>
    /// <param name="logger">日志.</param>
    public static async Task<QualityUnlockSyncResult> SyncAsync(ILogger? logger = null)
    {
        var result = new QualityUnlockSyncResult();
        var homePage = HomePage;

        // 1) 脚本启动时会读这个文件，返回 {"home":"http://..."} 表示服务器搬到了哪.
        // 老配置里存的可能还是已经作废的 hd2a.page.gd，所以这里多准备几个候选地址：
        // 当前主页 → 解析服务器下的新路径 → 解析服务器根目录.
        foreach (var homeTxt in new[]
                 {
                     $"{homePage}/assets/home.txt",
                     $"{Server}/hd2a/assets/home.txt",
                     $"{Server}/assets/home.txt",
                 })
        {
            if (!string.IsNullOrEmpty(result.Server))
            {
                break;
            }

            try
            {
                using var request = CreateRequest(homeTxt);
                using var response = await Client.SendAsync(request).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                var text = (await response.Content.ReadAsStringAsync().ConfigureAwait(false)).Trim();
                if (!text.StartsWith('{'))
                {
                    continue;
                }

                using var document = JsonDocument.Parse(text);
                if (document.RootElement.TryGetProperty("home", out var home)
                    && home.GetString() is { Length: > 0 } server)
                {
                    result.Server = server;
                    result.Source = homeTxt;
                }
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "读取 home.txt 失败：{Url}", homeTxt);
            }
        }

        // 2) 抓上游用户脚本，解析 box.home 字段.
        if (string.IsNullOrEmpty(result.Server))
        {
            try
            {
                // 脚本地址也跟着换过位置：先试 {Server}/hd2a/assets/…，再试旧路径.
                var script = await TryFetchScriptAsync($"{Server}/hd2a/assets/min.baidu.user.js").ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(script))
                {
                    script = await TryFetchScriptAsync(DefaultScriptUrl).ConfigureAwait(false);
                }

                if (string.IsNullOrWhiteSpace(script))
                {
                    script = await TryFetchScriptAsync($"{homePage}/assets/tampermonkey.user.js").ConfigureAwait(false);
                }

                if (!string.IsNullOrWhiteSpace(script))
                {
                    var match = Regex.Match(script, @"home\s*:\s*[""'](https?://[^""']+)[""']");
                    if (match.Success)
                    {
                        result.Server = match.Groups[1].Value;
                        result.Source = "用户脚本 home 字段";
                    }

                    var pageMatch = Regex.Match(script, @"@homepage\s+(https?://\S+)");
                    if (pageMatch.Success && !string.Equals(pageMatch.Groups[1].Value, homePage, StringComparison.OrdinalIgnoreCase))
                    {
                        SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockHomePage, pageMatch.Groups[1].Value);
                        result.HomePage = pageMatch.Groups[1].Value;
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "解析上游脚本失败");
            }
        }

        SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockLastSync, DateTimeOffset.Now.ToUnixTimeSeconds());

        if (!string.IsNullOrEmpty(result.Server))
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.QualityUnlockServer, result.Server);
            logger?.LogInformation("画质解锁服务器已同步为 {Server}（来源：{Source}）", result.Server, result.Source);
        }
        else
        {
            logger?.LogWarning("画质解锁服务器同步失败，继续使用 {Server}", Server);
        }

        return result;
    }

    /// <summary>
    /// 通过解锁服务器取播放地址.
    /// 请求体与脚本一致：<c>{ ui, url }</c>，url 为原本的 playurl 请求.
    /// </summary>
    /// <param name="bvid">视频 bvid.</param>
    /// <param name="cid">分 P cid.</param>
    /// <param name="qn">请求画质.</param>
    /// <param name="cookie">本机 cookie.</param>
    /// <param name="csrf">bili_jct.</param>
    /// <param name="mid">当前用户 mid.</param>
    /// <param name="logger">日志.</param>
    public static Task<QualityUnlockResult> GetPlayUrlsAsync(
        string bvid,
        string cid,
        int qn,
        string cookie,
        string csrf,
        string mid,
        ILogger? logger = null)
        => GetPlayUrlsCachedAsync(bvid, cid, qn, cookie, csrf, mid, logger);

    /// <summary>
    /// 在途去重 + 短 TTL 结果缓存 + 每片源额度保护（t111 问题 2）.
    /// <para>
    /// 真机实测：一分钟内同一部视频打了 19 次解锁请求、6 次失败，而**每次尝试都烧服务端额度**
    /// （服务端 today 计数 62→63）。原因有三层：播放器重建会重跑 <c>GetSourceAsync</c>、
    /// 同时可能有并发 resolve、失败后立刻重试。这里一次挡住全部三种：
    /// </para>
    /// <list type="number">
    /// <item>同一 <c>bvid+cid+qn</c> 正在请求中就复用同一条 Task（并发不叠加）；</item>
    /// <item>成功结果缓存 90 秒、失败结果缓存 8 秒（负结果也要缓存，否则失败立刻重试就是烧额度）；</item>
    /// <item>同一 <c>bvid+cid</c> 每 60 秒最多打 6 次服务端，超了直接回本地失败，**不碰服务端**。</item>
    /// </list>
    /// </summary>
    private static Task<QualityUnlockResult> GetPlayUrlsCachedAsync(
        string bvid,
        string cid,
        int qn,
        string cookie,
        string csrf,
        string mid,
        ILogger? logger)
    {
        var key = string.Concat(bvid, "|", cid, "|", qn.ToString(CultureInfo.InvariantCulture), "|", mid);
        if (UnlockCache.TryGetValue(key, out var cached)
            && System.Diagnostics.Stopwatch.GetElapsedTime(cached.Ticks) < cached.Ttl)
        {
            logger?.LogDebug("画质解锁命中短缓存（{Key}，结果={Success}）", key, cached.Result.Success);
            return Task.FromResult(cached.Result);
        }

        // 同一 key 正在请求中就直接复用那条 Task（并发不叠加）。工厂理论上可能被并发调用两次，
        // 多出来的那条由「每分钟 6 次」的额度保护兜住，代价有界。
        return UnlockInFlight.GetOrAdd(key, _ => RunUnlockAsync(key, bvid, cid, qn, cookie, csrf, mid, logger));
    }

    private static async Task<QualityUnlockResult> RunUnlockAsync(
        string key,
        string bvid,
        string cid,
        int qn,
        string cookie,
        string csrf,
        string mid,
        ILogger? logger)
    {
        try
        {
            // 额度保护：同一 bvid+cid 一分钟最多 6 次服务端请求.
            if (!TryTakeServerBudget(bvid, cid, logger))
            {
                return QualityUnlockResult.Failed(
                    "本地额度保护（同一视频一分钟内已请求多次，稍后再试）",
                    "t111: unlock rate limit");
            }

            var result = await GetPlayUrlsCoreAsync(bvid, cid, qn, cookie, csrf, mid, logger).ConfigureAwait(false);
            var ttl = result.Success ? UnlockSuccessTtl : UnlockFailureTtl;
            UnlockCache[key] = (result, System.Diagnostics.Stopwatch.GetTimestamp(), ttl);
            return result;
        }
        finally
        {
            _ = UnlockInFlight.TryRemove(key, out _);
        }
    }

    private static async Task<QualityUnlockResult> GetPlayUrlsCoreAsync(
        string bvid,
        string cid,
        int qn,
        string cookie,
        string csrf,
        string mid,
        ILogger? logger)
    {
        // 解锁服务器是拿这个 URL 自己去 B 站取 playurl 的，
        // 所以必须和浏览器发出的一样带 wbi 签名（wts + w_rid）；裸 URL 会被 B 站判风险，
        // 服务端取不到东西就回 {"code":2,"message":"fail"}——这就是「自动最高画质不起效」的直接原因.
        // 解析服务的接口说明里 url.query 是 { avid, bvid, cid, fn }，浏览器那条请求本来也带着
        // avid 和 fn，缺了容易被它判成"不是浏览器的请求"，所以先查 aid 再一起签名。
        // 参数集必须和浏览器播放器发出的那条一模一样（抓包实录：qz 112 那次请求的形态）：
        // avid,bvid,cid,qn,fnver,fnval,fourk,from_client=BROWSER,is_main_page=true
        // 少一个或多一个都会被服务端判成「不是浏览器请求」，回 {"code":2,"message":"fail"}。
        // 调用方传进来的可能是 avid（纯数字或 av123），而 playurl 需要真正的 BV 号——
        // 之前直接把 avid 塞进 bvid 参数，服务端上游必然 fail（实测日志里 bvid=117585433659167）.
        // 一次 view 请求同时拿 bvid 与 aid：之前按 aid 进来时先 view?aid 再 view?bvid，
        // 同一份数据串行请求两次，首帧关键路径白等 1~2 秒.
        var (resolvedBvid, resolvedAid) = await ResolveVideoIdsAsync(bvid, cookie, logger).ConfigureAwait(false);
        bvid = resolvedBvid;
        var aid = resolvedAid;
        // 实测：带我们自己签的 w_rid 的 URL 会被服务端上游判成 fail；
        // 去掉 wts/w_rid 的裸 URL（参数不变）返回 code=0 —— 服务端自己补签名.
        // 按需求：signature 一起发。参数集是浏览器抓包那条（qb 112 的形态），
        // 只在这几个字段上签，避免多余参数把 w_rid 算错.
        var playQuery = await BiliWbiSigner.SignAsync(
            new Dictionary<string, string>
            {
                ["avid"] = aid > 0 ? aid.ToString(CultureInfo.InvariantCulture) : "0",
                ["bvid"] = bvid,
                ["cid"] = cid,
                ["qn"] = qn.ToString(CultureInfo.InvariantCulture),
                ["fnver"] = "0",
                ["fnval"] = "4048",
                ["fourk"] = "1",
                ["from_client"] = "BROWSER",
                ["is_main_page"] = "true",
            },
            cookie,
            logger).ConfigureAwait(false);
        var playUrl = $"https://api.bilibili.com/x/player/wbi/playurl?{playQuery}";

        // 登录态一律转发：解锁服务器要靠它拿到大会员画质.
        // buvid3 缺失时 B 站会对 playurl 走风控，服务端替我们取就失败（表现为 code=2 fail），
        // 所以先看看本地有没有，没有就要一个再一起转发.
        var cookieForServer = await PrepareCookieForServerAsync(cookie, logger).ConfigureAwait(false);

        // 服务端要的 ui 结构是照脚本来的：ua/mid/vip/level/money/cookie/csrf/name/face.
        // 少了 name、face 会被判成 invalid（实测返回 {"code":2,"message":"invalid"}）.
        var (ui, richUi) = await BuildUiPairAsync(cookieForServer, csrf, mid, logger).ConfigureAwait(false);
        var body = $"{{\"ui\":{ui},\"url\":\"{Escape(playUrl)}\"}}";

        // 只记字段名，不记值：日志有可能被贴出去，凭证不能跟着走.
        logger?.LogInformation(
            "画质解锁转发的 cookie 字段：{Keys}",
            string.Join(
                ",",
                cookieForServer.Split(';', StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => p.Split('=')[0].Trim())
                    .Where(p => p.Length > 0)));

        // 失败时面板要能说清卡在哪，先把这次请求的"环境快照"备好.
        // vip / level 在 BuildUiAsync 里读，这里只记请求侧能看到的.
        var context = $"服务器={Server} qn={qn} avid={(aid > 0 ? aid.ToString(CultureInfo.InvariantCulture) : "未知")} "
            + $"wbi签名={(playQuery.Contains("w_rid=", StringComparison.Ordinal) ? "有" : "无")} "
            + $"buvid3={(cookieForServer.Contains("buvid3=", StringComparison.Ordinal) ? "有" : "无")} "
            + $"mid={mid}";

        // 把请求体落一份（cookie 打码）：出问题时要能和命令行成功的请求逐字段比.
        return await SendToServerAsync("api/bzview2", ui, body, playUrl, context, logger, richUi).ConfigureAwait(false);
    }

    /// <summary>
    /// 番剧 / 影视走另一条接口：<c>api/bzview3</c>，body 里的 url 换成 ogv 的 playview.
    /// 解析服务的说明里这条要求 <c>url.query = { ep_id, season_id, cid, qn }</c>，少一个都可能判非法.
    /// </summary>
    /// <param name="epId">剧集 ep_id.</param>
    /// <param name="seasonId">番剧 season_id，可为空.</param>
    /// <param name="cid">分 P cid.</param>
    /// <param name="qn">请求画质.</param>
    /// <param name="cookie">本机 cookie.</param>
    /// <param name="csrf">bili_jct.</param>
    /// <param name="mid">当前用户 mid.</param>
    /// <param name="logger">日志.</param>
    public static async Task<QualityUnlockResult> GetPgcPlayUrlsAsync(
        string epId,
        string seasonId,
        string cid,
        int qn,
        string cookie,
        string csrf,
        string mid,
        ILogger? logger = null)
    {
        var cookieForServer = await PrepareCookieForServerAsync(cookie, logger).ConfigureAwait(false);
        var (ui, richUi) = await BuildUiPairAsync(cookieForServer, csrf, mid, logger).ConfigureAwait(false);

        var query = new List<string>
        {
            $"ep_id={Uri.EscapeDataString(epId ?? string.Empty)}",
            $"season_id={Uri.EscapeDataString(seasonId ?? string.Empty)}",
            $"cid={Uri.EscapeDataString(cid ?? string.Empty)}",
            $"qn={qn.ToString(CultureInfo.InvariantCulture)}",
        };
        var targetUrl = $"https://api.bilibili.com/ogv/player/playview?{string.Join("&", query)}";
        var body = $"{{\"ui\":{ui},\"url\":\"{Escape(targetUrl)}\"}}";
        var context = $"服务器={Server} ep={epId} season={seasonId} cid={cid} qn={qn}";

        logger?.LogInformation("画质解锁（番剧）请求：{Context}", context);
        return await SendToServerAsync("api/bzview3", ui, body, targetUrl, context, logger, richUi).ConfigureAwait(false);
    }

    /// <summary>
    /// 补齐转发给服务器的 cookie：buvid3/buvid4 与 _uuid/b_nut 是 B 站的风控字段，
    /// 客户端本地只有很少几个字段，缺了服务端替我们取 playurl 就会被判风控.
    /// </summary>
    private static async Task<string> PrepareCookieForServerAsync(string cookie, ILogger? logger)
    {
        var cookieForServer = cookie;
        try
        {
            // 按需求补 buvid3：B 站对 playurl 会看这个字段，缺了容易走风控.
            // 已有 buvid3 时不打 fingerprint/spi：之前为了顺便拿 buvid4 每次都多等约 1 秒.
            if (string.IsNullOrEmpty(ExtractCookieValue(cookieForServer, "buvid3")))
            {
                var (buvid3, _) = await BiliWbiSigner.GetBuvidPairAsync(cookie, logger).ConfigureAwait(false);
                cookieForServer = AppendCookieValue(cookieForServer, "buvid3", buvid3);
            }
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "补 buvid3 失败，按原 cookie 转发");
        }

        return cookieForServer;
    }
    private static async Task<(string Ui, string RichUi)> BuildUiPairAsync(
        string cookieForServer,
        string csrf,
        string mid,
        ILogger? logger)
    {
        // 同一次解锁里的两份 ui 共用一次 nav，避免之前串行两次账号资料请求.
        var profile = await ReadAccountProfileAsync(cookieForServer, mid, logger).ConfigureAwait(false);
        logger?.LogInformation(
            "画质解锁 ui 字段：mid={Mid} name={Name} face={HasFace} vip={Vip} level={Level}",
            mid,
            string.IsNullOrEmpty(profile.Name) ? "空" : profile.Name,
            string.IsNullOrEmpty(profile.Face) ? "无" : "有",
            profile.Vip,
            profile.Level);
        return (BuildUiFromProfile(profile, cookieForServer, csrf, mid, rich: false),
            BuildUiFromProfile(profile, cookieForServer, csrf, mid, rich: true));
    }

    private static string BuildUiFromProfile(
        (string Name, string Face, bool Vip, int Level, int Money, string Region) profile,
        string cookieForServer,
        string csrf,
        string mid,
        bool rich)
    {
        var (name, face, vip, level, money, region) = profile;
        var sessdata = ExtractCookieValue(cookieForServer, "SESSDATA");
        var biliJct = ExtractCookieValue(cookieForServer, "bili_jct");
        var buvid3Value = ExtractCookieValue(cookieForServer, "buvid3");
        var dedeUserId = ExtractCookieValue(cookieForServer, "DedeUserID");

        if (!rich)
        {
            // 主站（mxd）的 ui 维持原样，不要动这一段的字段与顺序.
            return $"{{\"ua\":\"{Escape(UserAgent)}\",\"mid\":\"{Escape(mid)}\","
                + $"\"vip\":{(vip ? 1 : 0)},\"level\":{level},\"money\":0,"
                + $"\"cookie\":\"{Escape(cookieForServer)}\",\"csrf\":\"{Escape(csrf)}\","
                + $"\"name\":\"{Escape(name)}\",\"face\":\"{Escape(face)}\","
                + $"\"sessdata\":\"{Escape(sessdata)}\",\"bili_jct\":\"{Escape(biliJct)}\","
                + $"\"buvid3\":\"{Escape(buvid3Value)}\",\"dedeuserid\":\"{Escape(dedeUserId)}\"}}";
        }

        // bilihelper 用户脚本的 ui 结构：ua/mid/vip/level/money/cookie/csrf/region/name/face.
        return $"{{\"ua\":\"{Escape(UserAgent)}\",\"mid\":\"{Escape(mid)}\","
            + $"\"vip\":{(vip ? 1 : 0)},\"level\":{level},\"money\":{money},"
            + $"\"region\":\"{Escape(region)}\","
            + $"\"cookie\":\"{Escape(cookieForServer)}\",\"csrf\":\"{Escape(csrf)}\","
            + $"\"name\":\"{Escape(name)}\",\"face\":\"{Escape(face)}\"}}";
    }

    /// <summary>
    /// 查视频的 aid：解析服务的 url.query 里要求 avid，浏览器的 playurl 请求也同时带 avid 与 bvid.
    /// 拿不到就返回 0，调用方按 0 处理.
    /// </summary>
    /// <summary>
    /// 把「可能是 avid 的标识」统一成 BV 号；已经是 BV 号就原样返回.
    /// </summary>
    /// <summary>
    /// 一次 /x/web-interface/view 同时解析 BV 号与 aid；输入可以是 BV、av123 或纯数字 aid.
    /// </summary>
    private static async Task<(string Bvid, long Aid)> ResolveVideoIdsAsync(string input, string cookie, ILogger? logger)
    {
        var value = input ?? string.Empty;
        var isBvid = value.StartsWith("BV", StringComparison.OrdinalIgnoreCase);
        var aid = 0L;
        if (!isBvid)
        {
            var digits = value.StartsWith("av", StringComparison.OrdinalIgnoreCase) ? value[2..] : value;
            _ = long.TryParse(digits, out aid);
        }

        if (!isBvid && aid > 0
            && BiliCopilot.UI.Services.Kernel.RustKernelBridge.TryGetCachedBvid(aid, out var cachedBvid))
        {
            QualityUnlockHistoryService.RememberVideoMeta(input, cachedBvid, null, null, null);
            logger?.LogInformation("画质解锁：avid={Aid} 使用详情缓存 bvid={Bvid}", aid, cachedBvid);
            return (cachedBvid, aid);
        }

        var query = isBvid
            ? $"bvid={Uri.EscapeDataString(value)}"
            : (aid > 0 ? $"aid={aid.ToString(CultureInfo.InvariantCulture)}" : null);
        if (query is null)
        {
            return (value, aid);
        }

        try
        {
            using var request = CreateRequest($"https://api.bilibili.com/x/web-interface/view?{query}");
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var response = await Client.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return (value, aid);
            }

            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                var realBvid = data.TryGetProperty("bvid", out var bvidNode) ? bvidNode.GetString() : null;
                if (!string.IsNullOrEmpty(realBvid))
                {
                    if (!isBvid)
                    {
                        logger?.LogInformation("画质解锁：avid={Aid} 归一化成 {Bvid}", aid, realBvid);
                    }

                    value = realBvid;
                }

                if (data.TryGetProperty("aid", out var aidNode) && aidNode.TryGetInt64(out var apiAid))
                {
                    aid = apiAid;
                }

                var viewTitle = data.TryGetProperty("title", out var titleNode) ? titleNode.GetString() : null;
                var viewPic = data.TryGetProperty("pic", out var picNode) ? picNode.GetString() : null;
                var viewOwner = data.TryGetProperty("owner", out var ownerNode)
                    && ownerNode.ValueKind == JsonValueKind.Object
                    && ownerNode.TryGetProperty("name", out var ownerNameNode)
                    ? ownerNameNode.GetString()
                    : null;
                QualityUnlockHistoryService.RememberVideoMeta(
                    input,
                    value,
                    viewTitle,
                    viewOwner,
                    viewPic);
                if (aid > 0)
                {
                    QualityUnlockHistoryService.RememberVideoMeta(
                        aid.ToString(CultureInfo.InvariantCulture),
                        value,
                        viewTitle,
                        viewOwner,
                        viewPic);
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "画质解锁：解析视频 bvid/aid 失败");
        }

        return (value, aid);
    }

    private static async Task<string> NormalizeBvidAsync(string bvid, string cookie, ILogger? logger)
    {
        if (!string.IsNullOrEmpty(bvid) && bvid.StartsWith("BV", StringComparison.OrdinalIgnoreCase))
        {
            return bvid;
        }

        var digits = bvid ?? string.Empty;
        if (digits.StartsWith("av", StringComparison.OrdinalIgnoreCase))
        {
            digits = digits[2..];
        }

        if (!long.TryParse(digits, out var aidValue) || aidValue <= 0)
        {
            return bvid;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.bilibili.com/x/web-interface/view?aid={aidValue}");
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
            using var response = await Client.SendAsync(request).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var real = ParseBvid(text);
            if (!string.IsNullOrEmpty(real))
            {
                logger?.LogInformation("画质解锁：avid={Aid} 归一化成 {Bvid}", aidValue, real);
                return real;
            }
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "avid 转 bvid 失败");
        }

        return bvid;
    }

    /// <summary>
    /// 把解析服务返回的地址换到能连通的镜像主机上。
    /// 抓包实测：cn-gdfs-cc-* 这类节点在本机连不通（mpv 直接 Timeout was reached），
    /// 而 upos-sz-mirror* 秒开；签名参数对 host 不敏感，换 host 不影响校验.
    /// </summary>
    internal static string PreferMirrorHost(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return url ?? string.Empty;
        }

        try
        {
            var uri = new Uri(url);
            if (!uri.Host.EndsWith("bilivideo.com", StringComparison.OrdinalIgnoreCase))
            {
                return url;
            }

            if (uri.Host.StartsWith("upos-sz-mirror", StringComparison.OrdinalIgnoreCase)
                || uri.Host.StartsWith("upos-hz-mirror", StringComparison.OrdinalIgnoreCase))
            {
                return url;
            }

            var builder = new UriBuilder(uri) { Host = "upos-sz-mirrorhw.bilivideo.com" };
            return builder.Uri.ToString();
        }
        catch
        {
            return url;
        }
    }
    private static string ParseBvid(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("data", out var data)
                && data.TryGetProperty("bvid", out var node))
            {
                return node.GetString() ?? string.Empty;
            }
        }
        catch
        {
        }

        return string.Empty;
    }
    private static async Task<long> GetAidAsync(string bvid, string cookie, ILogger? logger)
    {
        if (string.IsNullOrEmpty(bvid))
        {
            return 0;
        }

        if (!bvid.StartsWith("BV", StringComparison.OrdinalIgnoreCase))
        {
            return long.TryParse(bvid, out var direct) ? direct : 0;
        }

        try
        {
            using var request = CreateRequest($"https://api.bilibili.com/x/web-interface/view?bvid={Uri.EscapeDataString(bvid)}");
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var response = await Client.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return 0;
            }

            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.TryGetProperty("data", out var data)
                && data.TryGetProperty("aid", out var aidNode))
            {
                return aidNode.GetInt64();
            }
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "画质解锁：查询 avid 失败");
        }

        return 0;
    }

    /// <summary>
    /// 把请求发给解析服务器并解析返回（bzview2 与 bzview3 共用）.
    /// </summary>
    private const string BackupServer = "https://bilihelper.cv";
    private static readonly HttpClient BackupClient = new(new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
    });

    private static bool IsMediaUrl(string? value, bool backup)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && (backup || uri.Scheme != Uri.UriSchemeHttp))
            || string.IsNullOrEmpty(uri.Host)
            || uri.UserInfo.Length > 0)
        {
            return false;
        }

        if (!backup)
        {
            return true;
        }

        // bilihelper 的返回和浏览器 playurl 一样，会带 B 站自己的 PCDN/mcdn 节点
        // （*.mountaintoys.cn / *.szbdyd.com / *.nexusedgeio.com 等），这些地址签名绑在节点上，
        // 不能换 host，但完全能直接播放；之前只允许 bilivideo.com/cn，把整份有效 dash 判成了
        // 「code=0 但没有 dash」.
        var host = uri.IdnHost;
        return host.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".bilivideo.cn", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".bilivideo.net", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".szbdyd.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".mountaintoys.cn", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".nexusedgeio.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".ahdohpiechei.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".akamaized.net", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<QualityUnlockResult> SendToServerAsync(
        string apiPath, string ui, string body, string target, string context, ILogger? logger, string? richUi = null)
    {
        var primary = Server;
        if (!Uri.TryCreate(primary, UriKind.Absolute, out var endpoint)
            || !endpoint.IdnHost.Equals("bilihelper.cv", StringComparison.OrdinalIgnoreCase))
        {
            var isMxd = endpoint?.IdnHost.Equals("mxd.indevs.in", StringComparison.OrdinalIgnoreCase) == true;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(isMxd ? 14 : 60));
            var first = await SendOnceAsync(Client, primary, apiPath, ui, body, context, logger, timeout.Token, backup: false).ConfigureAwait(false);
            if (first.Success || !isMxd)
            {
                return first;
            }

        logger?.LogInformation("MXD 未返回视频地址，尝试备用服务 bilihelper.cv");
        }

        // 默认把发给 MXD 的同一份个人数据（ui 与请求体）发给备用服务（设置可关）；
        // 关掉后退回匿名请求：ui 为空、请求体只留 url，不复用主站请求体/凭据.
        var sharePersonal = SettingsToolkit.ReadLocalSetting(SettingNames.QualityUnlockShareToBackup, true);
        var backupUi = sharePersonal ? richUi ?? ui : null;
        var backupBody = sharePersonal
            ? BuildBackupRequestBody(richUi ?? ui, target)
            : $"{{\"ui\":{{}},\"url\":\"{Escape(target)}\"}}";
        using var fallbackTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(sharePersonal ? 14 : 3));
        return await SendOnceAsync(BackupClient, BackupServer, apiPath, backupUi, backupBody,
            BackupServer, logger, fallbackTimeout.Token, backup: true).ConfigureAwait(false);
    }

    /// <summary>
    /// bilihelper 服务器（bilihelper.user.js）的请求体：{ ui, url, body, iic }.
    /// 脚本里的 body 是被拦截的 playurl 请求体（GET 时为空），iic 是原响应是否含
    /// 「区域限制/AgeLimit」面板；我们把 url 直接交给服务端取，所以 body 为空、iic 为 false.
    /// </summary>
    private static string BuildBackupRequestBody(string ui, string target)
        => $"{{\"ui\":{ui},\"url\":\"{Escape(target)}\",\"body\":\"\",\"iic\":false}}";

    private static async Task<QualityUnlockResult> SendOnceAsync(
        HttpClient client, string server, string apiPath, string? ui, string body,
        string context, ILogger? logger, CancellationToken token, bool backup = false)
    {
        try
        {
            // 注册只在普通视频那条链路上做过，番剧接口不带这一步.
            // 登记失败不影响解锁，服务端会自己取；不要把它挡在起播关键路径上.
            if (!backup && ui is not null && apiPath.Equals("api/bzview2", StringComparison.Ordinal))
            {
                _ = RegisterAsync(ui, logger, server, token);
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{server}/{apiPath}")
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("Origin", server);

            // 脚本是在 hd2a 页面上发的请求，Referer 也照抄，免得服务端校验来源时判非法.
            request.Headers.TryAddWithoutValidation("Referer", $"{server}/hd2a/");
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

            using var response = await client.SendAsync(request, token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("画质解锁请求失败：HTTP {Status}", (int)response.StatusCode);
                return QualityUnlockResult.Failed(
                    $"HTTP {(int)response.StatusCode}",
                    $"{context} · 卡在=服务器响应 · 返回={Shorten(text, 120)}",
                    server);
            }

            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.TryGetProperty("code", out var codeNode) && codeNode.TryGetInt32(out var code) && code != 0)
            {
                var message = root.TryGetProperty("message", out var msg) ? msg.GetString() ?? string.Empty : string.Empty;
                if (code == 9)
                {
                    // 脚本里 code 9 是「次数已达上限」，提示投币重置额度.
                    message = "解锁次数已达上限，给任意视频投币可以重置额度";
                }

                logger?.LogWarning("画质解锁被拒绝：code={Code} message={Message}", code, message);
                return QualityUnlockResult.Failed(
                    message,
                    $"{context} · 卡在=服务端替我们取 playurl · code={code} · 服务器返回={Shorten(text, 120)}",
                    server);
            }

            var (video, audio, quality, width, height, bandwidth, codecs) = ParseDash(text, root);
            if (!IsMediaUrl(video, backup) || (!string.IsNullOrEmpty(audio) && !IsMediaUrl(audio, backup)))
            {
                logger?.LogWarning(
                    "画质解锁返回里没有 dash 地址：server={Server} HTTP={Status} body={Body}",
                    server,
                    (int)response.StatusCode,
                    Shorten(text, 1200));
                return QualityUnlockResult.Failed(
                    "返回数据里没有可用地址",
                    $"{context} · 卡在=解析返回（code=0 但没有 dash）",
                    server);
            }

            logger?.LogInformation(
                "画质解锁成功：qn={Quality} video={VideoHost} audio={AudioHost}",
                quality,
                Uri.TryCreate(video, UriKind.Absolute, out var videoUri) ? videoUri.Host : "?",
                Uri.TryCreate(audio, UriKind.Absolute, out var audioUri) ? audioUri.Host : "?");
            return new QualityUnlockResult
            {
                Success = true,
                Video = video,
                Audio = audio,
                Quality = quality,
                Width = width,
                Height = height,
                Bandwidth = bandwidth,
                Codecs = codecs,
                Server = server,
            };
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "画质解锁请求异常");
            return QualityUnlockResult.Failed(
                ex.Message,
                $"{context} · 卡在=请求服务器（{ex.GetType().Name}）",
                server);
        }
    }

    /// <summary>
    /// 读一份当前账号的资料：解锁服务器的 ui 需要昵称、头像、会员状态和等级.
    /// 拿不到就退回空串，让服务端自己去判断.
    /// </summary>
    private static async Task<(string Name, string Face, bool Vip, int Level, int Money, string Region)> ReadAccountProfileAsync(
        string cookie,
        string mid,
        ILogger? logger)
    {
        var key = string.IsNullOrWhiteSpace(mid) ? cookie : mid;
        if (ProfileCache.TryGetValue(key, out var cached)
            && System.Diagnostics.Stopwatch.GetElapsedTime(cached.Ticks) < ProfileCacheTtl)
        {
            return (cached.Name, cached.Face, cached.Vip, cached.Level, cached.Money, cached.Region);
        }

        // 详情加载与解锁可能同时触发资料预取：同一 key 只发一次 nav.
        var profileTask = ProfileInFlight.GetOrAdd(key, _ => LoadProfileCoreAsync(key, cookie, mid, logger));
        if (TryGetAppAccountProfile(out var fastProfile))
        {
            // 账号页已经把 uid/昵称/头像/等级/VIP 拉回来了：先用它，不挡解锁；
            // nav 仍在后台补齐 money/region，后续请求或备用服务器再用完整值.
            _ = profileTask;
            return fastProfile;
        }

        return await profileTask.ConfigureAwait(false);
    }

    private static bool TryGetAppAccountProfile(
        out (string Name, string Face, bool Vip, int Level, int Money, string Region) profile)
    {
        try
        {
            var account = GlobalDependencies.Kernel.GetRequiredService<AccountViewModel>();
            var detail = account.MyProfile;
            if (detail?.User is { Name: { Length: > 0 } name } user)
            {
                profile = (name, user.Avatar?.Uri?.ToString() ?? string.Empty, detail.IsVip == true, detail.Level ?? 2, 0, string.Empty);
                return true;
            }
        }
        catch
        {
            // 未登录 / DI 尚未就绪时走 nav 慢路径.
        }

        profile = default;
        return false;
    }

    private static async Task<(string Name, string Face, bool Vip, int Level, int Money, string Region)> LoadProfileCoreAsync(
        string key,
        string cookie,
        string mid,
        ILogger? logger)
    {
        try
        {
            var profile = await ReadAccountProfileUncachedAsync(cookie, mid, logger).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(profile.Name) || !string.IsNullOrEmpty(profile.Face))
            {
                ProfileCache[key] = (profile.Name, profile.Face, profile.Vip, profile.Level, profile.Money, profile.Region, System.Diagnostics.Stopwatch.GetTimestamp());
            }

            return profile;
        }
        finally
        {
            _ = ProfileInFlight.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// 把账号页已加载好的基础资料写入缓存，供解锁立即构造 ui；nav 完整资料仍可后台补齐.
    /// </summary>
    internal static void RememberAccountProfile(string mid, string cookie, string name, string face, bool vip, int level)
    {
        var key = string.IsNullOrWhiteSpace(mid) ? cookie : mid;
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrEmpty(name))
        {
            return;
        }

        ProfileCache[key] = (name, face, vip, level, 0, string.Empty, System.Diagnostics.Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// 起播前可提前调用：与视频详情请求并行拉取 nav 资料，结果进 2 分钟缓存；
    /// 后续解锁直接命中，不增加额外线程或定时器.
    /// </summary>
    internal static Task PrefetchProfileAsync(string cookie, string mid, ILogger? logger)
    {
        if (string.IsNullOrEmpty(cookie) && string.IsNullOrEmpty(mid))
        {
            return Task.CompletedTask;
        }

        return ReadAccountProfileAsync(cookie, mid, logger);
    }

    private static async Task<(string Name, string Face, bool Vip, int Level, int Money, string Region)> ReadAccountProfileUncachedAsync(
        string cookie,
        string mid,
        ILogger? logger)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.bilibili.com/x/web-interface/nav");
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com");
            if (!string.IsNullOrWhiteSpace(cookie))
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }

            using var response = await Client.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return (string.Empty, string.Empty, false, 2, 0, string.Empty);
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                return (string.Empty, string.Empty, false, 2, 0, string.Empty);
            }

            var name = data.TryGetProperty("uname", out var uname) ? uname.GetString() ?? string.Empty : string.Empty;
            var face = data.TryGetProperty("face", out var faceNode) ? faceNode.GetString() ?? string.Empty : string.Empty;
            var vip = data.TryGetProperty("vipStatus", out var vipNode) && vipNode.TryGetInt32(out var vipStatus) && vipStatus != 0;
            // bilihelper 用户脚本的 ui.money / ui.region 取自 nav 的 money（硬币数）与 ip_region；缺了服务端可能判非法.
            var money = 0;
            if (data.TryGetProperty("money", out var moneyNode) && moneyNode.TryGetInt32(out var moneyValue) && moneyValue >= 0)
            {
                money = moneyValue;
            }

            var region = data.TryGetProperty("ip_region", out var regionNode) ? regionNode.GetString() ?? string.Empty : string.Empty;
            var level = 2;
            if (data.TryGetProperty("level_info", out var levelInfo)
                && levelInfo.ValueKind == JsonValueKind.Object
                && levelInfo.TryGetProperty("current_level", out var currentLevel)
                && currentLevel.TryGetInt32(out var currentLevelValue))
            {
                level = currentLevelValue;
            }

            return (name, face, vip, level, money, region);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "读取账号资料失败，按游客身份继续");
            return (string.Empty, string.Empty, false, 2, 0, string.Empty);
        }
    }

    /// <summary>
    /// 向解锁服务器登记一次身份（脚本初始化时也会调 /api/bzusta）.
    /// 失败不影响后续请求，服务端会自己去取.
    /// </summary>
    private static async Task RegisterAsync(string ui, ILogger? logger, string server, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{server}/api/bzusta")
            {
                Content = new StringContent($"{{\"ui\":{ui}}}", System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("Origin", server);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            logger?.LogInformation("画质解锁服务器登记：HTTP {Status} {Body}", (int)response.StatusCode, text.Length > 200 ? text[..200] : text);
            if (response.IsSuccessStatusCode)
            {
                ApplyQuotaResponse(text);
            }
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "画质解锁服务器登记失败，继续尝试直接解锁");
        }
    }

    /// <summary>
    /// 解析画质解锁返回的 playurl JSON：优先走原生（Rust）解析器，失败透明退回托管实现.
    /// </summary>
    private static (string? Video, string? Audio, int Quality, int Width, int Height, long Bandwidth, string? Codecs) ParseDash(string jsonText, JsonElement root)
    {
        if (NativeDashParser.TryParse(jsonText, out var representations))
        {
            return SelectDash(representations);
        }

        return ParseDash(root);
    }

    /// <summary>
    /// 从原生解析结果里按原 ParseDash 的规则选轨：
    /// 视频按 id 降序取第一条有地址的（quality 取视频 id 最大值），音频按 bandwidth 降序取第一条有地址的.
    /// </summary>
    private static (string? Video, string? Audio, int Quality, int Width, int Height, long Bandwidth, string? Codecs) SelectDash(IReadOnlyList<DashRepresentation> representations)
    {
        var videos = representations.Where(static p => p.Kind == 0).ToList();
        var quality = 0;
        if (videos.Count > 0)
        {
            quality = (int)Math.Clamp(videos.Max(static p => p.Id), int.MinValue, int.MaxValue);
        }

        string? video = null;
        var width = 0;
        var height = 0;
        var bandwidth = 0L;
        string? codecs = null;
        foreach (var item in videos.OrderByDescending(static p => p.Id))
        {
            if (string.IsNullOrEmpty(item.BaseUrl))
            {
                continue;
            }

            video = item.BaseUrl;
            width = item.Width;
            height = item.Height;
            bandwidth = item.Bandwidth;
            codecs = string.IsNullOrEmpty(item.Codecs) ? null : item.Codecs;
            break;
        }

        string? audio = representations
            .Where(static p => p.Kind == 1)
            .OrderByDescending(static p => p.Bandwidth)
            .Select(static p => p.BaseUrl)
            .FirstOrDefault(static p => !string.IsNullOrEmpty(p));

        return (video, audio, quality, width, height, bandwidth, codecs);
    }

    /// <summary>
    /// 从 dash 的一个流条目里选 URL：baseUrl 可能是 PCDN/mcdn 节点，backupUrl 里往往带
    /// bilivideo 官方镜像。优先用 bilivideo 备份，避免本机解析不了 PCDN 域名时整条解锁被丢弃.
    /// </summary>
    private static string? PickMediaUrl(JsonElement item)
    {
        var urls = new List<string>(4);
        foreach (var name in new[] { "baseUrl", "base_url" })
        {
            if (item.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
                && node.GetString() is { Length: > 0 } value)
            {
                urls.Add(value);
            }
        }

        foreach (var name in new[] { "backupUrl", "backup_url" })
        {
            if (item.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.Array)
            {
                foreach (var backup in node.EnumerateArray())
                {
                    if (backup.ValueKind == JsonValueKind.String && backup.GetString() is { Length: > 0 } value)
                    {
                        urls.Add(value);
                    }
                }
            }
        }

        return urls.FirstOrDefault(static url => Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && (uri.IdnHost.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase)
                    || uri.IdnHost.EndsWith(".bilivideo.cn", StringComparison.OrdinalIgnoreCase)))
            ?? urls.FirstOrDefault();
    }

    private static (string? Video, string? Audio, int Quality, int Width, int Height, long Bandwidth, string? Codecs) ParseDash(JsonElement root)
    {
        // 服务器直接把 playurl 的 JSON 返回回来，结构同 B 站：data.dash.video[] / data.dash.audio[].
        // 番剧那条（ogv/player/playview）不是这个形状，dash 可能埋在 data.result 或
        // data.result.video_info 下面，所以逐层往下找，找到哪层用哪层.
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            root = data;
        }

        if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object)
        {
            root = result;
        }

        if (root.TryGetProperty("video_info", out var videoInfo) && videoInfo.ValueKind == JsonValueKind.Object)
        {
            root = videoInfo;
        }

        if (!root.TryGetProperty("dash", out var dash) || dash.ValueKind != JsonValueKind.Object)
        {
            return (null, null, 0, 0, 0, 0, null);
        }

        var quality = dash.TryGetProperty("video", out var videos) && videos.ValueKind == JsonValueKind.Array
            ? videos.EnumerateArray().Select(p => p.TryGetProperty("id", out var id) ? id.GetInt32() : 0).DefaultIfEmpty(0).Max()
            : 0;

        string? video = null;
        var width = 0;
        var height = 0;
        var bandwidth = 0L;
        string? codecs = null;
        if (dash.TryGetProperty("video", out var videoArray) && videoArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in videoArray.EnumerateArray()
                .OrderByDescending(p => p.TryGetProperty("id", out var vid) ? vid.GetInt32() : 0))
            {
                var url = PickMediaUrl(item);
                if (string.IsNullOrEmpty(url))
                {
                    continue;
                }

                video = url;
                width = item.TryGetProperty("width", out var w) ? w.GetInt32() : 0;
                height = item.TryGetProperty("height", out var h) ? h.GetInt32() : 0;
                bandwidth = item.TryGetProperty("bandwidth", out var bw) ? bw.GetInt64() : 0;
                codecs = item.TryGetProperty("codecs", out var cd) ? cd.GetString() : null;
                break;
            }
        }

        string? audio = null;
        if (dash.TryGetProperty("audio", out var audioArray) && audioArray.ValueKind == JsonValueKind.Array)
        {
            audio = audioArray.EnumerateArray()
                .OrderByDescending(p => p.TryGetProperty("bandwidth", out var bw) ? bw.GetInt64() : 0)
                .Select(PickMediaUrl)
                .FirstOrDefault(p => !string.IsNullOrEmpty(p));
        }

        return (video, audio, quality, width, height, bandwidth, codecs);
    }

    /// <summary>
    /// 取一个脚本地址的内容，失败返回空串.
    /// </summary>
    /// <param name="url">脚本地址.</param>
    /// <returns>脚本文本.</returns>
    private static async Task<string> TryFetchScriptAsync(string url)
    {
        try
        {
            using var request = CreateRequest(url);
            using var response = await Client.SendAsync(request).ConfigureAwait(false);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadAsStringAsync().ConfigureAwait(false)
                : string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static HttpRequestMessage CreateRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Referer", HomePage);
        return request;
    }

    private static string Escape(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    /// <summary>
    /// 有就跳过，没有才追加一个 cookie 字段.
    /// </summary>
    private static string AppendCookieValue(string cookie, string name, string? value)
    {
        if (string.IsNullOrEmpty(value)
            || cookie.Contains($"{name}=", StringComparison.OrdinalIgnoreCase))
        {
            return cookie;
        }

        return string.IsNullOrEmpty(cookie)
            ? $"{name}={value}"
            : $"{cookie.TrimEnd(';')}; {name}={value}";
    }

    /// <summary>
    /// 从整串 cookie 里取某一个字段的值，取不到就返回空串.
    /// </summary>
    private static string ExtractCookieValue(string? cookie, string name)
    {
        if (string.IsNullOrEmpty(cookie))
        {
            return string.Empty;
        }

        foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length == 2 && pair[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return pair[1].Trim();
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// 截断服务器返回体，诊断信息里只留一小段.
    /// </summary>
    private static string Shorten(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "空";
        }

        var text = value.Replace("\r", " ").Replace("\n", " ").Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";
}

/// <summary>
/// 画质解锁结果.
/// </summary>
internal sealed class QualityUnlockResult
{
    public bool Success { get; init; }

    public string? Video { get; init; }

    public string? Audio { get; init; }

    public int Quality { get; init; }

    /// <summary>
    /// 解锁回来的视频轨实际宽高、码率与编码：统计面板要按这条显示，
    /// 不能再用内核 dash（非会员只有 80 档）的数值.
    /// </summary>
    public int Width { get; init; }

    public int Height { get; init; }

    public long Bandwidth { get; init; }

    public string? Codecs { get; init; }

    public string? Message { get; init; }

    /// <summary>
    /// 诊断用的详细信息：走的哪个服务器、签名和风控标记有没有、卡在哪一步.
    /// </summary>
    public string? Diagnostic { get; init; }

    /// <summary>
    /// 本次请求实际使用的解锁服务器（主服务器或 bilihelper 备用服务器）.
    /// </summary>
    public string? Server { get; init; }

    public static QualityUnlockResult Failed(string message, string? diagnostic = null, string? server = null)
        => new() { Success = false, Message = message, Diagnostic = diagnostic, Server = server };
}

/// <summary>
/// 服务器同步结果.
/// </summary>
internal sealed class QualityUnlockSyncResult
{
    public string? Server { get; set; }

    public string? HomePage { get; set; }

    public string? Source { get; set; }

    public bool Success => !string.IsNullOrEmpty(Server);
}













