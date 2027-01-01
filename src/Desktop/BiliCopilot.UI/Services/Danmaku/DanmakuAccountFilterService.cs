// Copyright (c) Bili Copilot. All rights reserved.

using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using Windows.Storage;

namespace BiliCopilot.UI.Services.Danmaku;

/// <summary>
/// 从 B 站账号同步官方弹幕屏蔽规则（<c>x/dm/filter/user</c>）并在本地过滤弹幕.
/// <para>
/// 规则列表持久化在 <c>LocalFolder/danmaku-account-filters.json</c>（避免触发
/// <c>ApplicationData.LocalSettings</c> 单个值 8 KB 上限导致崩溃）.
/// 支持规则类型：<c>0</c> = 关键词（不区分大小写子串）、<c>1</c> = 正则表达式、<c>2</c> = 发送者 UID 哈希（仅记录数量，因当前 BiliKernel 弹幕模型未暴露 midHash）.
/// </para>
/// </summary>
internal static class DanmakuAccountFilterService
{
    private const string FilterListUrl = "https://api.bilibili.com/x/dm/filter/user";
    private const string Referer = "https://www.bilibili.com/";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36";

    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
        };
        var client = new HttpClient(Http3Experiment.WrapHandler(handler))
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        Http3Experiment.ApplyClientDefaults(client);
        return client;
    }

    private static readonly Lock Gate = new();
    private static bool _cacheLoaded;
    private static string[] _keywords = [];
    private static Regex[] _regexes = [];
    private static int _userHashCount;

    private static string RulesFilePath
        => Path.Combine(ApplicationData.Current.LocalFolder.Path, "danmaku-account-filters.json");

    /// <summary>单条账号屏蔽规则.</summary>
    internal sealed class RuleEntry
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("type")]
        public int Type { get; set; }

        [JsonPropertyName("filter")]
        public string Filter { get; set; } = string.Empty;
    }

    /// <summary>本地存储是否启用了账号屏蔽规则.</summary>
    public static bool IsEnabled
        => SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuAccountFilterEnabled, true);

    /// <summary>当前是否有生效中的本地关键词或正则规则.</summary>
    public static bool HasActiveRules
    {
        get
        {
            if (!IsEnabled)
            {
                return false;
            }

            EnsureCacheLoaded();
            return _keywords.Length > 0 || _regexes.Length > 0;
        }
    }

    /// <summary>返回当前已同步规则的摘要文本（用于设置页展示）.</summary>
    public static string GetStatusSummary()
    {
        EnsureCacheLoaded();
        var total = _keywords.Length + _regexes.Length + _userHashCount;
        var syncTime = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuAccountFilterSyncTime, string.Empty);
        if (total == 0)
        {
            return string.IsNullOrEmpty(syncTime)
                ? "尚未同步账号屏蔽规则"
                : $"已同步（0 条规则） · {syncTime}";
        }

        var hashNote = _userHashCount > 0 ? $"（含 {_userHashCount} 条用户哈希，当前弹幕模型暂不支持按哈希屏蔽）" : string.Empty;
        var timeNote = string.IsNullOrEmpty(syncTime) ? string.Empty : $" · 上次同步 {syncTime}";
        return $"共 {total} 条：关键词 {_keywords.Length} 条 / 正则 {_regexes.Length} 条{hashNote}{timeNote}";
    }

    /// <summary>判断一条弹幕文本是否命中账号同步的屏蔽规则.</summary>
    public static bool ShouldBlock(string? content)
    {
        if (!IsEnabled || string.IsNullOrEmpty(content))
        {
            return false;
        }

        EnsureCacheLoaded();
        var keywords = _keywords;
        for (var i = 0; i < keywords.Length; i++)
        {
            if (content.Contains(keywords[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var regexes = _regexes;
        for (var i = 0; i < regexes.Length; i++)
        {
            try
            {
                if (regexes[i].IsMatch(content))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
            }
        }

        return false;
    }

    /// <summary>当设置项变化时强制重新加载缓存.</summary>
    public static void InvalidateCache()
    {
        lock (Gate)
        {
            _cacheLoaded = false;
        }
    }

    /// <summary>清空本地已同步的账号屏蔽规则.</summary>
    public static void ClearLocalRules()
    {
        try
        {
            if (File.Exists(RulesFilePath))
            {
                File.Delete(RulesFilePath);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "删除本地弹幕屏蔽规则文件失败");
        }

        SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuAccountFilterRulesJson, string.Empty);
        SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuAccountFilterSyncTime, string.Empty);
        lock (Gate)
        {
            _keywords = [];
            _regexes = [];
            _userHashCount = 0;
            _cacheLoaded = true;
        }
    }

    /// <summary>读取当前本地保存的全部屏蔽规则（供设置页查看与编辑）.</summary>
    public static List<RuleEntry> GetRules()
    {
        try
        {
            var path = RulesFilePath;
            string json;
            if (File.Exists(path))
            {
                json = File.ReadAllText(path);
            }
            else
            {
                // 兼容早期存在 LocalSettings 里的少量规则.
                json = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuAccountFilterRulesJson, string.Empty) ?? string.Empty;
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }

            return JsonSerializer.Deserialize(json, DanmakuAccountFilterJsonContext.Default.ListRuleEntry) ?? [];
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "读取本地账号弹幕屏蔽规则失败");
            return [];
        }
    }

    /// <summary>在本地新增一条屏蔽规则（type: 0=关键词, 1=正则, 2=用户哈希）.</summary>
    public static bool AddLocalRule(int type, string filter)
    {
        var trimmed = filter?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed) || type is < 0 or > 2)
        {
            return false;
        }

        var rules = GetRules();
        if (rules.Any(r => r.Type == type && string.Equals(r.Filter, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        rules.Add(new RuleEntry
        {
            Id = -DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Type = type,
            Filter = trimmed,
        });
        SaveRules(rules);
        return true;
    }

    /// <summary>删除指定下标的本地屏蔽规则.</summary>
    public static bool RemoveLocalRule(int index)
    {
        var rules = GetRules();
        if ((uint)index >= (uint)rules.Count)
        {
            return false;
        }

        rules.RemoveAt(index);
        SaveRules(rules);
        return true;
    }

    private static void SaveRules(List<RuleEntry> entries)
    {
        try
        {
            var path = RulesFilePath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var savedJson = JsonSerializer.Serialize(entries, DanmakuAccountFilterJsonContext.Default.ListRuleEntry);
            File.WriteAllText(path, savedJson);
            // 清空旧 LocalSettings 槽位，避免超过 8KB 上限报错.
            SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuAccountFilterRulesJson, string.Empty);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "保存本地弹幕屏蔽规则文件失败");
        }

        var (kw, rx, hashCount) = RebuildMatchers(entries);
        lock (Gate)
        {
            _keywords = kw;
            _regexes = rx;
            _userHashCount = hashCount;
            _cacheLoaded = true;
        }
    }

    /// <summary>
    /// 从 B 站账号拉取弹幕屏蔽规则并保存到本地文件.
    /// 只读 GET 请求，不会修改账号端规则.
    /// </summary>
    public static async Task<(bool Ok, int KeywordCount, int RegexCount, int UserHashCount, string Message)> SyncAsync(
        string? cookie,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(cookie))
        {
            return (false, 0, 0, 0, "未检测到登录态，请先登录 B 站账号");
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, FilterListUrl);
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
            request.Headers.TryAddWithoutValidation("Referer", Referer);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

            using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return (false, 0, 0, 0, $"请求失败：HTTP {(int)response.StatusCode}");
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var code = root.TryGetProperty("code", out var codeElem) ? codeElem.GetInt32() : -1;
            if (code != 0)
            {
                var msg = root.TryGetProperty("message", out var msgElem) ? msgElem.GetString() : "未知错误";
                return (false, 0, 0, 0, $"接口返回错误（code={code}）：{msg}");
            }

            var entries = new List<RuleEntry>();
            if (root.TryGetProperty("data", out var dataElem)
                && dataElem.ValueKind == JsonValueKind.Object
                && dataElem.TryGetProperty("rule", out var ruleElem)
                && ruleElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in ruleElem.EnumerateArray())
                {
                    var filter = item.TryGetProperty("filter", out var fElem) ? fElem.GetString() ?? string.Empty : string.Empty;
                    if (string.IsNullOrWhiteSpace(filter))
                    {
                        continue;
                    }

                    entries.Add(new RuleEntry
                    {
                        Id = item.TryGetProperty("id", out var idElem) && idElem.TryGetInt64(out var idVal) ? idVal : 0,
                        Type = item.TryGetProperty("type", out var tElem) && tElem.TryGetInt32(out var tVal) ? tVal : -1,
                        Filter = filter,
                    });
                }
            }

            SaveRules(entries);
            var syncTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            SettingsToolkit.WriteLocalSetting(SettingNames.DanmakuAccountFilterSyncTime, syncTime);

            lock (Gate)
            {
                return (true, _keywords.Length, _regexes.Length, _userHashCount, GetStatusSummary());
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "同步账号弹幕屏蔽规则失败");
            return (false, 0, 0, 0, $"同步失败：{ex.Message}");
        }
    }

    private static void EnsureCacheLoaded()
    {
        lock (Gate)
        {
            if (_cacheLoaded)
            {
                return;
            }

            var entries = GetRules();
            (_keywords, _regexes, _userHashCount) = RebuildMatchers(entries);
            _cacheLoaded = true;
        }
    }

    private static (string[] Keywords, Regex[] Regexes, int UserHashCount) RebuildMatchers(List<RuleEntry> entries)
    {
        var keywords = new List<string>();
        var regexes = new List<Regex>();
        var userHashCount = 0;

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (string.IsNullOrWhiteSpace(entry.Filter))
            {
                continue;
            }

            switch (entry.Type)
            {
                case 0:
                    keywords.Add(entry.Filter);
                    break;
                case 1:
                    try
                    {
                        regexes.Add(new Regex(
                            entry.Filter,
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
                            TimeSpan.FromMilliseconds(50)));
                    }
                    catch (ArgumentException)
                    {
                    }

                    break;
                case 2:
                    userHashCount++;
                    break;
            }
        }

        return ([.. keywords], [.. regexes], userHashCount);
    }
}

[JsonSerializable(typeof(List<DanmakuAccountFilterService.RuleEntry>))]
internal sealed partial class DanmakuAccountFilterJsonContext : JsonSerializerContext
{
}
