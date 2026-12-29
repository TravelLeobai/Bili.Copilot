// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.Storage;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 单日按功能拆分的 AI 预估消费记录.
/// </summary>
internal sealed class AiDailyUsageDay
{
    [JsonPropertyName("date")]
    public string Date { get; set; } = string.Empty;

    [JsonPropertyName("currency")]
    public string Currency { get; set; } = "CNY";

    [JsonPropertyName("total")]
    public decimal Total { get; set; }

    [JsonPropertyName("calls")]
    public int Calls { get; set; }

    [JsonPropertyName("features")]
    public Dictionary<string, AiFeatureUsageEntry> Features { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 单个功能在某一天内的预估消费与调用次数.
/// </summary>
internal sealed class AiFeatureUsageEntry
{
    [JsonPropertyName("cost")]
    public decimal Cost { get; set; }

    [JsonPropertyName("calls")]
    public int Calls { get; set; }
}

/// <summary>
/// 每日 AI 使用跟踪持久化存储（本地 LocalFolder\ai-daily-usage.json，保留最近 365 天）.
/// </summary>
internal static class AiDailyUsageStore
{
    private const int RetentionDays = 365;
    private const string FileName = "ai-daily-usage.json";

    private static readonly Lock SyncRoot = new();

    private static bool _loaded;
    private static Dictionary<string, AiDailyUsageDay> _days = new(StringComparer.Ordinal);

    /// <summary>当有新的每日使用记录写入时触发.</summary>
    public static event EventHandler? UsageChanged;

    /// <summary>当一次 AI 请求预估花费记账时触发（功能名、费用、币种）.</summary>
    public static event Action<string, decimal, string>? UsageRecorded;

    /// <summary>
    /// 记录一次 AI 请求的预估花费到当天对应功能账本中.
    /// </summary>
    public static void Record(string feature, decimal cost, string? currency)
    {
        if (cost <= 0m)
        {
            return;
        }

        var normalizedFeature = string.IsNullOrWhiteSpace(feature) ? "AI 对话" : feature.Trim();
        var normalizedCurrency = string.IsNullOrWhiteSpace(currency) ? "CNY" : currency.Trim().ToUpperInvariant();
        var key = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        try
        {
            EnsureLoaded();
            lock (SyncRoot)
            {
                if (!_days.TryGetValue(key, out var day))
                {
                    day = new AiDailyUsageDay
                    {
                        Date = key,
                        Currency = normalizedCurrency,
                    };
                    _days[key] = day;
                }

                day.Currency = normalizedCurrency;
                day.Total += cost;
                day.Calls++;

                if (!day.Features.TryGetValue(normalizedFeature, out var entry))
                {
                    entry = new AiFeatureUsageEntry();
                    day.Features[normalizedFeature] = entry;
                }

                entry.Cost += cost;
                entry.Calls++;

                PruneOldEntriesLocked();
                SaveLocked();
            }

            UsageChanged?.Invoke(null, EventArgs.Empty);
            UsageRecorded?.Invoke(normalizedFeature, cost, normalizedCurrency);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "记录每日 AI 使用数据失败");
        }
    }

    /// <summary>
    /// 获取最近 <paramref name="dayCount"/> 天（含今天）的按日统计快照.
    /// </summary>
    public static IReadOnlyList<AiDailyUsageDay> GetRecentDays(int dayCount = 182)
    {
        EnsureLoaded();
        var count = Math.Clamp(dayCount, 7, RetentionDays);
        var today = DateTime.Today;
        var result = new List<AiDailyUsageDay>(count);

        lock (SyncRoot)
        {
            for (var i = count - 1; i >= 0; i--)
            {
                var date = today.AddDays(-i);
                var key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (_days.TryGetValue(key, out var day))
                {
                    result.Add(CloneDay(day));
                }
                else
                {
                    result.Add(new AiDailyUsageDay
                    {
                        Date = key,
                        Currency = string.IsNullOrWhiteSpace(AiBalanceService.Currency) ? "CNY" : AiBalanceService.Currency,
                    });
                }
            }
        }

        return result;
    }

    /// <summary>
    /// 格式化某一天的悬浮提示文本（标题行 + 各功能花费明细）.
    /// </summary>
    public static (string Title, string Detail) FormatTooltip(AiDailyUsageDay day)
    {
        if (day.Total <= 0m || day.Features.Count == 0)
        {
            return ("无消费", day.Date);
        }

        var currency = string.IsNullOrWhiteSpace(day.Currency) ? "CNY" : day.Currency;
        var title = $"合计 {AiBalanceService.FormatMoney(currency, day.Total)}（{day.Calls} 次）";

        var lines = new List<string>(day.Features.Count + 1) { day.Date };
        foreach (var (feature, entry) in day.Features.OrderByDescending(static kv => kv.Value.Cost))
        {
            lines.Add($"{feature}：{AiBalanceService.FormatMoney(currency, entry.Cost)}（{entry.Calls} 次）");
        }

        return (title, string.Join('\n', lines));
    }

    /// <summary>
    /// 格式化某一天的单行摘要（供无障碍与原生 ToolTip 回退使用）.
    /// </summary>
    public static string FormatPlainTooltip(AiDailyUsageDay day)
    {
        var (title, detail) = FormatTooltip(day);
        return $"{title}\n{detail}";
    }

    private static AiDailyUsageDay CloneDay(AiDailyUsageDay source)
    {
        var clone = new AiDailyUsageDay
        {
            Date = source.Date,
            Currency = source.Currency,
            Total = source.Total,
            Calls = source.Calls,
            Features = new Dictionary<string, AiFeatureUsageEntry>(source.Features.Count, StringComparer.Ordinal),
        };
        foreach (var (k, v) in source.Features)
        {
            clone.Features[k] = new AiFeatureUsageEntry { Cost = v.Cost, Calls = v.Calls };
        }

        return clone;
    }

    private static void PruneOldEntriesLocked()
    {
        var cutoff = DateTime.Today.AddDays(-RetentionDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        List<string>? toRemove = null;
        foreach (var key in _days.Keys)
        {
            if (string.CompareOrdinal(key, cutoff) < 0)
            {
                toRemove ??= [];
                toRemove.Add(key);
            }
        }

        if (toRemove is not null)
        {
            foreach (var key in toRemove)
            {
                _days.Remove(key);
            }
        }
    }

    private static string GetStoragePath()
        => Path.Combine(ApplicationData.Current.LocalFolder.Path, FileName);

    private static void EnsureLoaded()
    {
        lock (SyncRoot)
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            try
            {
                var path = GetStoragePath();
                if (!File.Exists(path))
                {
                    return;
                }

                var json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return;
                }

                var parsed = JsonSerializer.Deserialize(json, AiDailyUsageJsonContext.Default.DictionaryStringAiDailyUsageDay);
                if (parsed is not null)
                {
                    _days = new Dictionary<string, AiDailyUsageDay>(parsed, StringComparer.Ordinal);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "读取每日 AI 使用记录失败，将从空记录开始");
            }
        }
    }

    private static void SaveLocked()
    {
        try
        {
            var path = GetStoragePath();
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(_days, AiDailyUsageJsonContext.Default.DictionaryStringAiDailyUsageDay);
            File.WriteAllText(path, json);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "保存每日 AI 使用记录失败");
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(Dictionary<string, AiDailyUsageDay>))]
[JsonSerializable(typeof(AiDailyUsageDay))]
[JsonSerializable(typeof(AiFeatureUsageEntry))]
internal sealed partial class AiDailyUsageJsonContext : JsonSerializerContext
{
}
