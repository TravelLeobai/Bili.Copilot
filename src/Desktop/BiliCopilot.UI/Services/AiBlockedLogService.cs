// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Windows.Storage;
using Richasy.BiliKernel.Models;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 一条被 AI 或过滤规则屏蔽的内容记录.
/// </summary>
internal sealed record AiBlockedItem(
    string Kind,
    string Id,
    string Title,
    string Author,
    string Reason,
    double Confidence,
    string Url,
    long BlockedAtUnix);

/// <summary>
/// 被 AI / 过滤规则屏蔽的视频、动态、文章与评论记录（持久化在本地，供设置页浮窗表格查看）.
/// </summary>
internal static class AiBlockedLogService
{
    public const string KindVideo = "视频";
    public const string KindVideoRecommend = "视频推荐";
    public const string KindMoment = "动态";
    public const string KindArticle = "文章";
    public const string KindComment = "评论";
    public const string KindSubtitleAd = "字幕广告";

    private const int MaxEntries = 500;
    private const int MaxTitleLength = 200;
    private const int MaxReasonLength = 80;
    private const string FileName = "ai-blocked-log.json";

    private static readonly Lock StateLock = new();
    private static readonly List<AiBlockedItem> Items = [];
    private static bool _loaded;
    private static bool _savePending;

    public static int Count
    {
        get
        {
            EnsureLoaded();
            lock (StateLock)
            {
                return Items.Count;
            }
        }
    }

    public static void Record(
        string kind,
        string? id,
        string? title,
        string? author,
        string? reason,
        double confidence,
        string? url)
    {
        var normalizedId = (id ?? string.Empty).Trim();
        var normalizedTitle = (title ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normalizedId) && string.IsNullOrEmpty(normalizedTitle))
        {
            return;
        }

        if (normalizedTitle.Length > MaxTitleLength)
        {
            normalizedTitle = normalizedTitle[..MaxTitleLength] + "…";
        }

        var normalizedReason = (reason ?? string.Empty).Trim();
        if (normalizedReason.Length > MaxReasonLength)
        {
            normalizedReason = normalizedReason[..MaxReasonLength] + "…";
        }

        var entry = new AiBlockedItem(
            string.IsNullOrWhiteSpace(kind) ? KindVideo : kind,
            normalizedId,
            string.IsNullOrEmpty(normalizedTitle) ? "(无标题)" : normalizedTitle,
            (author ?? string.Empty).Trim(),
            string.IsNullOrEmpty(normalizedReason) ? "规则/AI 屏蔽" : normalizedReason,
            Math.Clamp(double.IsFinite(confidence) ? confidence : 1d, 0d, 1d),
            (url ?? string.Empty).Trim(),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        EnsureLoaded();
        var shouldScheduleSave = false;
        lock (StateLock)
        {
            // 按 (Kind, Id) 去重并置顶，避免同一条内容反复出现刷屏.
            if (!string.IsNullOrEmpty(entry.Id))
            {
                var existingIndex = Items.FindIndex(p =>
                    string.Equals(p.Kind, entry.Kind, StringComparison.Ordinal)
                    && string.Equals(p.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
                if (existingIndex >= 0)
                {
                    var existing = Items[existingIndex];
                    // 保留已有的较完整标题/作者/链接（防止后续仅凭缓存命中时覆盖丢信息）.
                    entry = entry with
                    {
                        Title = entry.Title == "(无标题)" ? existing.Title : entry.Title,
                        Author = string.IsNullOrEmpty(entry.Author) ? existing.Author : entry.Author,
                        Url = string.IsNullOrEmpty(entry.Url) ? existing.Url : entry.Url,
                    };
                    Items.RemoveAt(existingIndex);
                }
            }

            Items.Insert(0, entry);
            if (Items.Count > MaxEntries)
            {
                Items.RemoveRange(MaxEntries, Items.Count - MaxEntries);
            }

            if (!_savePending)
            {
                _savePending = true;
                shouldScheduleSave = true;
            }
        }

        if (shouldScheduleSave)
        {
            ScheduleSave();
        }
    }

    public static List<AiBlockedItem> GetAll(string? kindFilter = null)
    {
        EnsureLoaded();
        lock (StateLock)
        {
            if (string.IsNullOrWhiteSpace(kindFilter) || string.Equals(kindFilter, "全部", StringComparison.Ordinal))
            {
                return [.. Items];
            }

            return Items.Where(p => string.Equals(p.Kind, kindFilter, StringComparison.Ordinal)).ToList();
        }
    }

    public static void Clear()
    {
        lock (StateLock)
        {
            Items.Clear();
            _loaded = true;
            _savePending = false;
        }

        TrySaveNow();
    }

    public static string BuildVideoUrl(string? id)
    {
        var raw = (id ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        if (raw.StartsWith("cv", StringComparison.OrdinalIgnoreCase))
        {
            return BuildArticleUrl(raw);
        }

        if (raw.StartsWith("BV", StringComparison.OrdinalIgnoreCase))
        {
            return $"https://www.bilibili.com/video/{raw}";
        }

        if (raw.StartsWith("av", StringComparison.OrdinalIgnoreCase))
        {
            return $"https://www.bilibili.com/video/{raw}";
        }

        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
            ? $"https://www.bilibili.com/video/av{raw}"
            : string.Empty;
    }

    public static string BuildArticleUrl(string? id)
    {
        var raw = (id ?? string.Empty).Trim();
        if (raw.StartsWith("cv", StringComparison.OrdinalIgnoreCase))
        {
            raw = raw[2..];
        }

        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
            ? $"https://www.bilibili.com/read/cv{raw}"
            : string.Empty;
    }

    public static string BuildMomentUrl(string? id)
    {
        var raw = (id ?? string.Empty).Trim();
        return string.IsNullOrEmpty(raw) ? string.Empty : $"https://t.bilibili.com/{raw}";
    }

    public static string BuildCommentUrl(CommentTargetType targetType, string? sourceId, string? rpid, string? overrideBaseUrl = null)
    {
        var baseUrl = (overrideBaseUrl ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(baseUrl))
        {
            var raw = (sourceId ?? string.Empty).Trim();
            baseUrl = targetType switch
            {
                CommentTargetType.Video => BuildVideoUrl(raw),
                CommentTargetType.Article => BuildArticleUrl(raw),
                CommentTargetType.Moment => BuildMomentUrl(raw),
                CommentTargetType.Album => string.IsNullOrEmpty(raw) ? string.Empty : $"https://h.bilibili.com/{raw}",
                CommentTargetType.Music => string.IsNullOrEmpty(raw) ? string.Empty : $"https://www.bilibili.com/audio/au{raw}",
                CommentTargetType.Course => string.IsNullOrEmpty(raw) ? string.Empty : $"https://www.bilibili.com/cheese/play/ep{raw}",
                _ => string.Empty,
            };
        }

        if (string.IsNullOrEmpty(baseUrl))
        {
            return string.Empty;
        }

        var cleanRpid = (rpid ?? string.Empty).Trim();
        return string.IsNullOrEmpty(cleanRpid) ? baseUrl : $"{baseUrl}#reply{cleanRpid}";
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

                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var kind = ReadString(el, "k");
                    var id = ReadString(el, "i");
                    var title = ReadString(el, "t");
                    var author = ReadString(el, "a");
                    var reason = ReadString(el, "r");
                    var conf = el.TryGetProperty("c", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDouble() : 1d;
                    var url = ReadString(el, "u");
                    var ts = el.TryGetProperty("ts", out var tsEl) && tsEl.ValueKind == JsonValueKind.Number ? tsEl.GetInt64() : 0L;
                    Items.Add(new AiBlockedItem(kind, id, title, author, reason, conf, url, ts));
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "读取 AI 屏蔽记录失败");
            }
        }
    }

    private static void ScheduleSave()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(600).ConfigureAwait(false);
            lock (StateLock)
            {
                _savePending = false;
            }

            TrySaveNow();
        });
    }

    private static void TrySaveNow()
    {
        try
        {
            List<AiBlockedItem> snapshot;
            lock (StateLock)
            {
                snapshot = [.. Items];
            }

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartArray();
                foreach (var item in snapshot)
                {
                    writer.WriteStartObject();
                    writer.WriteString("k", item.Kind);
                    writer.WriteString("i", item.Id);
                    writer.WriteString("t", item.Title);
                    writer.WriteString("a", item.Author);
                    writer.WriteString("r", item.Reason);
                    writer.WriteNumber("c", Math.Round(item.Confidence, 3));
                    writer.WriteString("u", item.Url);
                    writer.WriteNumber("ts", item.BlockedAtUnix);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            var path = GetFilePath();
            File.WriteAllBytes(path, stream.ToArray());
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "写入 AI 屏蔽记录失败");
        }
    }

    private static string ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;
}
