// Copyright (c) Bili Copilot. All rights reserved.

using System.Text;
using System.Text.Json;
using BiliCopilot.UI.Toolkits;
using Microsoft.Windows.Storage;
using Richasy.BiliKernel.Models.Media;

namespace BiliCopilot.UI.Services;

/// <summary>
/// UP 主综合亲和度服务：分析 UP 主视频平均时长，并以「平均完播比」替代累计小时数，
/// 综合观看的不同视频数量与视频发布后 1~2 天内的迅速点击频次，为 AI 推荐提供克制且公平的权重加成.
/// </summary>
internal static class AiUpAffinityService
{
    private const string FileName = "ai-up-affinity.json";
    private const int MaxUps = 300;
    private const int MaxVideoIdsPerUp = 200;
    private const int MaxFreshIdsPerUp = 100;
    private const double MaxGeneralBoost = 0.18d;
    private const double MaxSearchInterestBoost = 0.08d;
    private const double PromptMinScore = 0.18d;

    private static readonly Lock StateLock = new();
    private static readonly Dictionary<string, UpAffinityEntry> Entries = new(StringComparer.OrdinalIgnoreCase);
    private static bool _loaded;

    internal sealed record UpAffinitySnapshot(
        string Key,
        string Id,
        string Name,
        double AvgDurationSeconds,
        double AvgCompletionRatio,
        int DistinctVideos,
        int QuickClicks24h,
        int QuickClicks48h,
        double Score,
        double GeneralBoost);

    /// <summary>
    /// 记录一次视频观看会话的增量时长、视频时间轴增量与新鲜度点击（请传增量以避免重复累加）.
    /// </summary>
    public static void RecordWatch(
        VideoInformation? video,
        double watchedDeltaSeconds,
        double durationSeconds,
        DateTimeOffset? openedAt = null,
        double contentWatchedDeltaSeconds = -1d)
    {
        if (video?.Identifier is null || string.IsNullOrWhiteSpace(video.Identifier.Id))
        {
            return;
        }

        var upId = video.Publisher?.User?.Id?.Trim() ?? string.Empty;
        var upName = video.Publisher?.User?.Name?.Trim() ?? string.Empty;
        if (upId.Length == 0 && upName.Length == 0)
        {
            return;
        }

        RecordWatchCore(
            upId,
            upName,
            video.Identifier.Id.Trim(),
            watchedDeltaSeconds,
            durationSeconds,
            video.PublishTime,
            openedAt ?? DateTimeOffset.UtcNow,
            contentWatchedDeltaSeconds);
    }

    internal static void RecordWatchCore(
        string upId,
        string upName,
        string videoId,
        double watchedDeltaSeconds,
        double durationSeconds,
        DateTimeOffset? publishedAt,
        DateTimeOffset openedAt,
        double contentWatchedDeltaSeconds = -1d)
    {
        if (string.IsNullOrWhiteSpace(videoId) || (string.IsNullOrWhiteSpace(upId) && string.IsNullOrWhiteSpace(upName)))
        {
            return;
        }

        var delta = double.IsFinite(watchedDeltaSeconds) ? watchedDeltaSeconds : 0d;
        var sessionCap = Math.Max(durationSeconds > 0 ? durationSeconds * 1.5d : 0d, 3600d);
        delta = Math.Clamp(delta, 0d, sessionCap);

        var contentDelta = contentWatchedDeltaSeconds >= 0d && double.IsFinite(contentWatchedDeltaSeconds)
            ? contentWatchedDeltaSeconds
            : delta;
        contentDelta = Math.Clamp(contentDelta, 0d, sessionCap);

        var key = BuildKey(upId, upName);
        var nowUnix = openedAt.ToUnixTimeSeconds();
        var isFresh24h = false;
        var isFresh48h = false;
        if (publishedAt is { } pub)
        {
            var age = openedAt - pub;
            if (age >= TimeSpan.Zero && age <= TimeSpan.FromHours(24))
            {
                isFresh24h = true;
            }
            else if (age > TimeSpan.FromHours(24) && age <= TimeSpan.FromHours(48))
            {
                isFresh48h = true;
            }
        }

        var changed = false;
        double currentScore = 0d;
        double avgDur = 0d;
        double avgRatio = 0d;
        var qualifiesAsWatchedVideo = delta >= 15d || (durationSeconds > 0 && contentDelta >= Math.Min(20d, durationSeconds * 0.25d));
        if (delta <= 0 && contentDelta <= 0 && !isFresh24h && !isFresh48h)
        {
            return;
        }

        EnsureLoaded();
        lock (StateLock)
        {
            if (!Entries.TryGetValue(key, out var entry))
            {
                entry = new UpAffinityEntry
                {
                    Key = key,
                    Id = upId,
                    Name = upName,
                    LastUpdatedUnix = nowUnix,
                };
                Entries[key] = entry;
            }
            else
            {
                if (upId.Length > 0 && entry.Id.Length == 0)
                {
                    entry.Id = upId;
                }

                if (upName.Length > 0)
                {
                    entry.Name = upName;
                }
            }

            if (delta > 0)
            {
                entry.TotalWatchedSeconds += delta;
                changed = true;
            }

            if (durationSeconds > 0 && (contentDelta > 0 || qualifiesAsWatchedVideo))
            {
                var stat = entry.VideoStats.FirstOrDefault(s => string.Equals(s.Id, videoId, StringComparison.OrdinalIgnoreCase));
                if (stat is null)
                {
                    stat = new UpVideoStat { Id = videoId, DurationSeconds = durationSeconds, ContentWatchedSeconds = contentDelta };
                    entry.VideoStats.Insert(0, stat);
                    if (entry.VideoStats.Count > MaxVideoIdsPerUp)
                    {
                        entry.VideoStats.RemoveRange(MaxVideoIdsPerUp, entry.VideoStats.Count - MaxVideoIdsPerUp);
                    }
                }
                else
                {
                    stat.DurationSeconds = durationSeconds;
                    stat.ContentWatchedSeconds = Math.Min(durationSeconds, stat.ContentWatchedSeconds + contentDelta);
                    entry.VideoStats.Remove(stat);
                    entry.VideoStats.Insert(0, stat);
                }

                changed = true;
            }

            if (qualifiesAsWatchedVideo && AddDistinct(entry.WatchedVideoIds, videoId, MaxVideoIdsPerUp))
            {
                changed = true;
            }

            if (isFresh24h && AddDistinct(entry.Quick24hVideoIds, videoId, MaxFreshIdsPerUp))
            {
                entry.Quick48hVideoIds.RemoveAll(id => string.Equals(id, videoId, StringComparison.OrdinalIgnoreCase));
                changed = true;
            }
            else if (isFresh48h
                && !entry.Quick24hVideoIds.Any(id => string.Equals(id, videoId, StringComparison.OrdinalIgnoreCase))
                && AddDistinct(entry.Quick48hVideoIds, videoId, MaxFreshIdsPerUp))
            {
                changed = true;
            }

            if (changed)
            {
                entry.LastUpdatedUnix = nowUnix;
                (avgDur, avgRatio) = ComputeAverages(entry);
                currentScore = ComputeScore(entry);
                PruneLocked();
                SaveLocked();
            }
        }

        if (changed)
        {
            Serilog.Log.Information(
                "UP 亲和度已更新：up={Up} video={Video} avgDur={AvgDur:F0}s avgRatio={AvgRatio:P0} fresh24={F24} fresh48={F48} score={Score:F2}",
                string.IsNullOrEmpty(upName) ? upId : upName,
                videoId,
                avgDur,
                avgRatio,
                isFresh24h,
                isFresh48h,
                currentScore);
        }
    }

    /// <summary>
    /// 获取某个 UP 主的综合亲和度分值（0~1）：平均完播比（35%）+ 观看视频数（35%）+ 1~2 天内速点频次（30%），
    /// 并对单一维度（仅看一个视频且无速点）做衰减保护.
    /// </summary>
    public static double GetAffinityScore(string? upId, string? upName)
    {
        EnsureLoaded();
        lock (StateLock)
        {
            var entry = FindLocked(upId, upName);
            return entry is null ? 0d : ComputeScore(entry);
        }
    }

    /// <summary>
    /// 获取常规推荐流（热门 / 相关推荐 / 播完推荐）的小幅权重加成（0~0.18）.
    /// </summary>
    public static double GetGeneralBoost(string? upId, string? upName)
    {
        var score = GetAffinityScore(upId, upName);
        return score <= 0d ? 0d : Math.Round(score * MaxGeneralBoost, 4);
    }

    /// <summary>
    /// 获取搜索结果页兴趣辅分的小幅权重加成（0~0.08），仅作用于 25% 兴趣辅项，绝不越过关键词主权重.
    /// </summary>
    public static double GetSearchInterestBoost(string? upId, string? upName)
    {
        var score = GetAffinityScore(upId, upName);
        return score <= 0d ? 0d : Math.Round(score * MaxSearchInterestBoost, 4);
    }

    /// <summary>
    /// 输出给 AI 排序提示词的常看 UP 主综合摘要（展示平均视频时长、平均完播比、不同视频数与 1~2 天速点频次）.
    /// </summary>
    public static string BuildPromptSummary(int maxCount = 8)
    {
        EnsureLoaded();
        List<UpAffinitySnapshot> top;
        lock (StateLock)
        {
            top = Entries.Values
                .Select(ToSnapshot)
                .Where(static s => s.Score >= PromptMinScore)
                .OrderByDescending(static s => s.Score)
                .ThenByDescending(static s => s.AvgCompletionRatio)
                .ThenByDescending(static s => s.DistinctVideos)
                .Take(Math.Clamp(maxCount, 1, 20))
                .ToList();
        }

        if (top.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine("常看 UP 主综合亲和度（综合视频平均时长、平均完播比、不同视频数与发布后 1~2 天内速点频次，仅适当加权）：");
        foreach (var item in top)
        {
            var label = string.IsNullOrEmpty(item.Name) ? item.Id : item.Name;
            sb.Append("- ").Append(label)
                .Append("（平均时长 ").Append(FormatDuration(item.AvgDurationSeconds))
                .Append(" · 平均完播 ").Append(Math.Round(item.AvgCompletionRatio * 100d).ToString("F0")).Append("% · ")
                .Append(item.DistinctVideos).Append(" 个视频 · 24h内速点 ")
                .Append(item.QuickClicks24h).Append(" 次 / 48h内 ")
                .Append(item.QuickClicks48h).Append(" 次 · 综合亲和 ")
                .Append(item.Score.ToString("F2")).AppendLine("）");
        }

        return sb.ToString().TrimEnd();
    }

    public static void Clear()
    {
        EnsureLoaded();
        lock (StateLock)
        {
            Entries.Clear();
            SaveLocked();
        }
    }

    internal static (double AvgDurationSeconds, double AvgCompletionRatio) ComputeAverages(UpAffinityEntry entry)
    {
        var valid = entry.VideoStats.Where(static s => s.DurationSeconds > 0d).ToList();
        if (valid.Count == 0)
        {
            return (0d, 0d);
        }

        var avgDur = valid.Average(static s => s.DurationSeconds);
        var avgRatio = valid.Average(static s => Math.Clamp(s.ContentWatchedSeconds / s.DurationSeconds, 0d, 1d));
        return (avgDur, Math.Clamp(avgRatio, 0d, 1d));
    }

    internal static double ComputeScore(UpAffinityEntry entry)
    {
        var (_, avgCompletionRatio) = ComputeAverages(entry);
        var videoCount = Math.Max(entry.WatchedVideoIds.Count, entry.VideoStats.Count);
        var quick24 = entry.Quick24hVideoIds.Count;
        var quick48 = entry.Quick48hVideoIds.Count;
        if (avgCompletionRatio <= 0d && videoCount == 0 && quick24 == 0 && quick48 == 0)
        {
            return 0d;
        }

        var completionScore = Math.Clamp(avgCompletionRatio, 0d, 1d);
        var countScore = Math.Min(1d, Math.Log(1d + videoCount) / Math.Log(1d + 15d));
        var freshEvents = quick24 + (quick48 * 0.65d);
        var freshScore = Math.Min(1d, Math.Log(1d + freshEvents) / Math.Log(1d + 8d));

        // 以「平均完播比」替代原始小时数作为核心权重之一，消除短视频/长视频时长偏差.
        var raw = (0.35d * completionScore) + (0.35d * countScore) + (0.30d * freshScore);

        if (videoCount <= 1 && quick24 == 0 && quick48 == 0)
        {
            raw *= 0.35d;
        }
        else if (videoCount < 2 || (quick24 + quick48) == 0)
        {
            raw *= 0.70d;
        }

        return Math.Clamp(raw, 0d, 1d);
    }

    private static string FormatDuration(double seconds)
    {
        if (seconds <= 0d)
        {
            return "未知";
        }

        if (seconds < 60d)
        {
            return $"{seconds:F0} 秒";
        }

        if (seconds < 3600d)
        {
            return $"{seconds / 60d:F1} 分钟";
        }

        return $"{seconds / 3600d:F1} 小时";
    }

    private static UpAffinitySnapshot ToSnapshot(UpAffinityEntry entry)
    {
        var (avgDur, avgRatio) = ComputeAverages(entry);
        var score = ComputeScore(entry);
        return new UpAffinitySnapshot(
            entry.Key,
            entry.Id,
            entry.Name,
            avgDur,
            avgRatio,
            Math.Max(entry.WatchedVideoIds.Count, entry.VideoStats.Count),
            entry.Quick24hVideoIds.Count,
            entry.Quick48hVideoIds.Count,
            score,
            Math.Round(score * MaxGeneralBoost, 4));
    }

    private static UpAffinityEntry? FindLocked(string? upId, string? upName)
    {
        var id = upId?.Trim() ?? string.Empty;
        var name = upName?.Trim() ?? string.Empty;
        if (id.Length > 0 && Entries.TryGetValue(id, out var byId))
        {
            return byId;
        }

        if (name.Length > 0)
        {
            if (Entries.TryGetValue("name:" + name, out var byNameKey))
            {
                return byNameKey;
            }

            return Entries.Values.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    private static string BuildKey(string upId, string upName)
        => upId.Length > 0 ? upId : "name:" + upName;

    private static bool AddDistinct(List<string> list, string value, int max)
    {
        if (list.Any(existing => string.Equals(existing, value, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        list.Insert(0, value);
        if (list.Count > max)
        {
            list.RemoveRange(max, list.Count - max);
        }

        return true;
    }

    private static void PruneLocked()
    {
        if (Entries.Count <= MaxUps)
        {
            return;
        }

        var drop = Entries.Values
            .OrderBy(static e => ComputeScore(e))
            .ThenBy(static e => e.LastUpdatedUnix)
            .Take(Entries.Count - MaxUps)
            .Select(static e => e.Key)
            .ToList();
        foreach (var key in drop)
        {
            Entries.Remove(key);
        }
    }

    private static string GetFilePath()
        => Path.Combine(ApplicationData.GetDefault().LocalFolder.Path, FileName);

    private static void EnsureLoaded()
    {
        lock (StateLock)
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            try
            {
                var path = GetFilePath();
                if (!File.Exists(path))
                {
                    return;
                }

                var json = File.ReadAllText(path, Encoding.UTF8);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    return;
                }

                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var id = ReadString(item, "id");
                    var name = ReadString(item, "name");
                    var key = ReadString(item, "key");
                    if (string.IsNullOrEmpty(key))
                    {
                        key = BuildKey(id, name);
                    }

                    if (string.IsNullOrEmpty(key) || Entries.ContainsKey(key))
                    {
                        continue;
                    }

                    var entry = new UpAffinityEntry
                    {
                        Key = key,
                        Id = id,
                        Name = name,
                        TotalWatchedSeconds = item.TryGetProperty("sec", out var sec) && sec.ValueKind == JsonValueKind.Number
                            ? Math.Max(0d, sec.GetDouble())
                            : 0d,
                        LastUpdatedUnix = item.TryGetProperty("ts", out var ts) && ts.ValueKind == JsonValueKind.Number
                            ? ts.GetInt64()
                            : 0L,
                    };
                    ReadStringList(item, "vids", entry.WatchedVideoIds, MaxVideoIdsPerUp);
                    ReadStringList(item, "f24", entry.Quick24hVideoIds, MaxFreshIdsPerUp);
                    ReadStringList(item, "f48", entry.Quick48hVideoIds, MaxFreshIdsPerUp);
                    if (item.TryGetProperty("stats", out var statsArr) && statsArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var s in statsArr.EnumerateArray())
                        {
                            if (s.ValueKind != JsonValueKind.Object || entry.VideoStats.Count >= MaxVideoIdsPerUp)
                            {
                                continue;
                            }

                            var vid = ReadString(s, "id");
                            var dur = s.TryGetProperty("d", out var dNode) && dNode.ValueKind == JsonValueKind.Number ? Math.Max(0d, dNode.GetDouble()) : 0d;
                            var wat = s.TryGetProperty("w", out var wNode) && wNode.ValueKind == JsonValueKind.Number ? Math.Max(0d, wNode.GetDouble()) : 0d;
                            if (!string.IsNullOrEmpty(vid) && dur > 0d)
                            {
                                entry.VideoStats.Add(new UpVideoStat { Id = vid, DurationSeconds = dur, ContentWatchedSeconds = wat });
                            }
                        }
                    }

                    Entries[key] = entry;
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "读取 UP 亲和度数据失败");
            }
        }
    }

    private static void SaveLocked()
    {
        try
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartArray();
                foreach (var entry in Entries.Values)
                {
                    writer.WriteStartObject();
                    writer.WriteString("key", entry.Key);
                    writer.WriteString("id", entry.Id);
                    writer.WriteString("name", entry.Name);
                    writer.WriteNumber("sec", Math.Round(entry.TotalWatchedSeconds, 1));
                    writer.WriteNumber("ts", entry.LastUpdatedUnix);
                    WriteStringList(writer, "vids", entry.WatchedVideoIds);
                    WriteStringList(writer, "f24", entry.Quick24hVideoIds);
                    WriteStringList(writer, "f48", entry.Quick48hVideoIds);
                    writer.WriteStartArray("stats");
                    foreach (var stat in entry.VideoStats)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("id", stat.Id);
                        writer.WriteNumber("d", Math.Round(stat.DurationSeconds, 1));
                        writer.WriteNumber("w", Math.Round(stat.ContentWatchedSeconds, 1));
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            AtomicFile.WriteAllText(GetFilePath(), Encoding.UTF8.GetString(stream.ToArray()));
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "写入 UP 亲和度数据失败");
        }
    }

    private static string ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString() ?? string.Empty
            : string.Empty;

    private static void ReadStringList(JsonElement obj, string name, List<string> target, int max)
    {
        if (!obj.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s && target.Count < max)
            {
                target.Add(s);
            }
        }
    }

    private static void WriteStringList(Utf8JsonWriter writer, string name, List<string> values)
    {
        writer.WriteStartArray(name);
        foreach (var value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    internal sealed class UpVideoStat
    {
        public string Id { get; set; } = string.Empty;
        public double DurationSeconds { get; set; }
        public double ContentWatchedSeconds { get; set; }
    }

    internal sealed class UpAffinityEntry
    {
        public string Key { get; set; } = string.Empty;
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public double TotalWatchedSeconds { get; set; }
        public List<string> WatchedVideoIds { get; } = [];
        public List<string> Quick24hVideoIds { get; } = [];
        public List<string> Quick48hVideoIds { get; } = [];
        public List<UpVideoStat> VideoStats { get; } = [];
        public long LastUpdatedUnix { get; set; }
    }
}
