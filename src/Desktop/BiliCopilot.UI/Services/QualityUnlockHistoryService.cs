// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BiliCopilot.UI.Toolkits;
using Microsoft.Windows.Storage;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 一条画质解锁历史记录（成功或失败均保存封面、标题、UP 主、BV 号与详情/原因）.
/// </summary>
internal sealed record QualityUnlockHistoryEntry(
    bool Success,
    bool IsPgc,
    string Bvid,
    string Title,
    string Author,
    string CoverUrl,
    int RequestedQuality,
    int UnlockedQuality,
    string Server,
    string FailureReason,
    string Diagnostic,
    string Url,
    long TimestampUnix);

/// <summary>
/// 画质解锁历史记录与相关日志导出服务（持久化在本地，供浮窗表格查看与导出排查）.
/// </summary>
internal static class QualityUnlockHistoryService
{
    public const string FilterSuccess = "成功";
    public const string FilterFailure = "失败";

    private const int MaxEntries = 300;
    private const int MaxMetaEntries = 512;
    private const string FileName = "quality-unlock-history.json";

    private static readonly Regex CookieRedactRegex = new(
        @"(SESSDATA|bili_jct|DedeUserID|buvid3|buvid4|refresh_token|access_key|cookie)\s*[=:]\s*[^;\s,""']+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Lock StateLock = new();
    private static readonly List<QualityUnlockHistoryEntry> Items = [];
    private static readonly Dictionary<string, (string Bvid, string Title, string Author, string CoverUrl)> MetaCache =
        new(StringComparer.OrdinalIgnoreCase);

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

    public static void RememberVideoMeta(string? key, string? bvid, string? title, string? author, string? coverUrl)
    {
        var normalizedKey = (key ?? string.Empty).Trim();
        var normalizedBvid = (bvid ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normalizedKey) && string.IsNullOrEmpty(normalizedBvid))
        {
            return;
        }

        lock (StateLock)
        {
            if (MetaCache.Count > MaxMetaEntries)
            {
                MetaCache.Clear();
            }

            if (!string.IsNullOrEmpty(normalizedKey))
            {
                MergeMetaLocked(normalizedKey, normalizedBvid, title, author, coverUrl);
            }

            if (!string.IsNullOrEmpty(normalizedBvid))
            {
                MergeMetaLocked(normalizedBvid, normalizedBvid, title, author, coverUrl);
            }
        }
    }

    private static void MergeMetaLocked(string key, string? bvid, string? title, string? author, string? coverUrl)
    {
        MetaCache.TryGetValue(key, out var existing);
        MetaCache[key] = (
            !string.IsNullOrWhiteSpace(bvid) ? bvid.Trim() : existing.Bvid ?? string.Empty,
            !string.IsNullOrWhiteSpace(title) ? title.Trim() : existing.Title ?? string.Empty,
            !string.IsNullOrWhiteSpace(author) ? author.Trim() : existing.Author ?? string.Empty,
            !string.IsNullOrWhiteSpace(coverUrl) ? coverUrl.Trim() : existing.CoverUrl ?? string.Empty);
    }

    public static void Record(
        bool success,
        bool isPgc,
        string? rawId,
        string? title,
        string? author,
        string? coverUrl,
        int requestedQuality,
        int unlockedQuality,
        string? server,
        string? failureReason,
        string? diagnostic,
        string? url = null)
    {
        var id = (rawId ?? string.Empty).Trim();
        var bvid = id;
        var resolvedTitle = (title ?? string.Empty).Trim();
        var resolvedAuthor = (author ?? string.Empty).Trim();
        var resolvedCover = (coverUrl ?? string.Empty).Trim();

        lock (StateLock)
        {
            if (!string.IsNullOrEmpty(id) && MetaCache.TryGetValue(id, out var meta))
            {
                if (!string.IsNullOrWhiteSpace(meta.Bvid))
                {
                    bvid = meta.Bvid;
                }

                if (string.IsNullOrEmpty(resolvedTitle))
                {
                    resolvedTitle = meta.Title;
                }

                if (string.IsNullOrEmpty(resolvedAuthor))
                {
                    resolvedAuthor = meta.Author;
                }

                if (string.IsNullOrEmpty(resolvedCover))
                {
                    resolvedCover = meta.CoverUrl;
                }
            }
        }

        if (!isPgc && !string.IsNullOrEmpty(bvid) && !bvid.StartsWith("BV", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(bvid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericAid)
            && numericAid > 0
            && Kernel.RustKernelBridge.TryGetCachedBvid(numericAid, out var cachedBvid))
        {
            bvid = cachedBvid;
        }

        if (string.IsNullOrEmpty(resolvedTitle))
        {
            resolvedTitle = string.IsNullOrEmpty(bvid) ? "(未知视频)" : bvid;
        }

        var resolvedUrl = (url ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(resolvedUrl))
        {
            resolvedUrl = isPgc && !string.IsNullOrEmpty(id)
                ? $"https://www.bilibili.com/bangumi/play/ep{id}"
                : AiBlockedLogService.BuildVideoUrl(bvid);
        }

        var entry = new QualityUnlockHistoryEntry(
            success,
            isPgc,
            bvid,
            resolvedTitle,
            resolvedAuthor,
            resolvedCover,
            requestedQuality,
            unlockedQuality,
            (server ?? string.Empty).Trim(),
            (failureReason ?? string.Empty).Trim(),
            (diagnostic ?? string.Empty).Trim(),
            resolvedUrl,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        EnsureLoaded();
        var shouldScheduleSave = false;
        lock (StateLock)
        {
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

    public static List<QualityUnlockHistoryEntry> GetAll(string? filter = null)
    {
        EnsureLoaded();
        lock (StateLock)
        {
            return filter switch
            {
                FilterSuccess => Items.Where(static p => p.Success).ToList(),
                FilterFailure => Items.Where(static p => !p.Success).ToList(),
                _ => [.. Items],
            };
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

    /// <summary>
    /// 用已拿到的视频元数据回填历史记录中缺失的 UP 主、BV 号、标题和封面.
    /// </summary>
    public static bool BackfillMissingMeta(string? aid, string? bvid, string? title, string? author, string? coverUrl)
    {
        var normAid = (aid ?? string.Empty).Trim();
        var normBvid = (bvid ?? string.Empty).Trim();
        var normTitle = (title ?? string.Empty).Trim();
        var normAuthor = (author ?? string.Empty).Trim();
        var normCover = (coverUrl ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normAid) && string.IsNullOrEmpty(normBvid))
        {
            return false;
        }

        RememberVideoMeta(normAid, normBvid, normTitle, normAuthor, normCover);

        EnsureLoaded();
        var updated = false;
        var shouldScheduleSave = false;
        lock (StateLock)
        {
            for (var i = 0; i < Items.Count; i++)
            {
                var cur = Items[i];
                if (cur.IsPgc)
                {
                    continue;
                }

                var matches = (!string.IsNullOrEmpty(normAid) && string.Equals(cur.Bvid, normAid, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(normBvid) && string.Equals(cur.Bvid, normBvid, StringComparison.OrdinalIgnoreCase));
                if (!matches)
                {
                    continue;
                }

                var nextBvid = !string.IsNullOrEmpty(normBvid) && normBvid.StartsWith("BV", StringComparison.OrdinalIgnoreCase)
                    ? normBvid
                    : cur.Bvid;
                var nextAuthor = string.IsNullOrWhiteSpace(cur.Author) && !string.IsNullOrEmpty(normAuthor)
                    ? normAuthor
                    : cur.Author;
                var nextCover = string.IsNullOrWhiteSpace(cur.CoverUrl) && !string.IsNullOrEmpty(normCover)
                    ? normCover
                    : cur.CoverUrl;
                var nextTitle = (string.IsNullOrWhiteSpace(cur.Title) || string.Equals(cur.Title, cur.Bvid, StringComparison.OrdinalIgnoreCase))
                    && !string.IsNullOrEmpty(normTitle)
                    ? normTitle
                    : cur.Title;
                var nextUrl = !string.Equals(nextBvid, cur.Bvid, StringComparison.OrdinalIgnoreCase)
                    ? AiBlockedLogService.BuildVideoUrl(nextBvid)
                    : cur.Url;

                if (!string.Equals(nextBvid, cur.Bvid, StringComparison.Ordinal)
                    || !string.Equals(nextAuthor, cur.Author, StringComparison.Ordinal)
                    || !string.Equals(nextCover, cur.CoverUrl, StringComparison.Ordinal)
                    || !string.Equals(nextTitle, cur.Title, StringComparison.Ordinal)
                    || !string.Equals(nextUrl, cur.Url, StringComparison.Ordinal))
                {
                    Items[i] = cur with
                    {
                        Bvid = nextBvid,
                        Author = nextAuthor,
                        CoverUrl = nextCover,
                        Title = nextTitle,
                        Url = nextUrl,
                    };
                    updated = true;
                }
            }

            if (updated && !_savePending)
            {
                _savePending = true;
                shouldScheduleSave = true;
            }
        }

        if (shouldScheduleSave)
        {
            ScheduleSave();
        }

        return updated;
    }

    /// <summary>
    /// 打开历史弹窗时异步补全缺失 UP 主或仍为纯数字 aid 的视频条目（去重，单批最多 20 个）.
    /// </summary>
    public static async Task<bool> BackfillMissingEntriesAsync(CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        List<string> missingIds;
        lock (StateLock)
        {
            missingIds = Items
                .Where(static p => !p.IsPgc
                    && !string.IsNullOrWhiteSpace(p.Bvid)
                    && (string.IsNullOrWhiteSpace(p.Author) || !p.Bvid.StartsWith("BV", StringComparison.OrdinalIgnoreCase)))
                .Select(static p => p.Bvid.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(20)
                .ToList();
        }

        if (missingIds.Count == 0)
        {
            return false;
        }

        var anyUpdated = false;
        foreach (var id in missingIds)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                var isBv = id.StartsWith("BV", StringComparison.OrdinalIgnoreCase);
                string? query;
                if (isBv)
                {
                    query = $"bvid={Uri.EscapeDataString(id)}";
                }
                else
                {
                    var digits = id.StartsWith("av", StringComparison.OrdinalIgnoreCase) ? id[2..] : id;
                    if (!long.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var aid) || aid <= 0)
                    {
                        continue;
                    }

                    query = $"aid={aid.ToString(CultureInfo.InvariantCulture)}";
                }

                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.bilibili.com/x/web-interface/view?{query}");
                req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
                req.Headers.TryAddWithoutValidation("User-Agent", SharedHttp.BrowserUserAgent);
                using var resp = await SharedHttp.Default.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }

                var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var realBv = ReadString(data, "bvid");
                var aidStr = data.TryGetProperty("aid", out var aidEl) && aidEl.TryGetInt64(out var parsedAid)
                    ? parsedAid.ToString(CultureInfo.InvariantCulture)
                    : (isBv ? string.Empty : id);
                var title = ReadString(data, "title");
                var pic = ReadString(data, "pic");
                var owner = data.TryGetProperty("owner", out var ownerEl) && ownerEl.ValueKind == JsonValueKind.Object
                    ? ReadString(ownerEl, "name")
                    : string.Empty;

                if (BackfillMissingMeta(aidStr, realBv, title, owner, pic))
                {
                    anyUpdated = true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Serilog.Log.Debug(ex, "回填画质解锁历史元数据失败：{Id}", id);
            }
        }

        return anyUpdated;
    }

    public static string FormatQuality(int qn) => qn switch
    {
        127 => "8K 超高清",
        126 => "杜比视界",
        125 => "HDR 真彩",
        120 => "4K 超清",
        116 => "1080P 60帧",
        112 => "1080P 高码率",
        80 => "1080P 高清",
        74 => "720P 60帧",
        64 => "720P 高清",
        32 => "480P 清晰",
        16 => "360P 流畅",
        > 0 => $"qn={qn}",
        _ => "未知",
    };

    /// <summary>
    /// 导出画质解锁历史记录及近期相关日志（自动对敏感字段脱敏）到桌面并尝试在资源管理器中选中.
    /// </summary>
    public static async Task<string?> ExportReportAsync()
    {
        try
        {
            var snapshot = GetAll();
            var sb = new StringBuilder(snapshot.Count * 180 + 4096);
            sb.AppendLine("=== Bili.Copilot 画质解锁历史与诊断日志 ===");
            sb.AppendLine($"导出时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"记录条数：{snapshot.Count}");
            sb.AppendLine();

            sb.AppendLine("--- 1. 解锁历史记录 ---");
            if (snapshot.Count == 0)
            {
                sb.AppendLine("(暂无记录)");
            }
            else
            {
                foreach (var item in snapshot)
                {
                    var time = item.TimestampUnix > 0
                        ? DateTimeOffset.FromUnixTimeSeconds(item.TimestampUnix).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                        : "-";
                    var status = item.Success ? "成功" : "失败";
                    var kind = item.IsPgc ? "番剧" : "视频";
                    sb.AppendLine($"[{time}] [{kind}·{status}] {item.Bvid} | {item.Title} | UP: {(string.IsNullOrEmpty(item.Author) ? "-" : item.Author)}");
                    sb.AppendLine($"  目标: {FormatQuality(item.RequestedQuality)} ({item.RequestedQuality}) | 实际: {(item.UnlockedQuality > 0 ? $"{FormatQuality(item.UnlockedQuality)} ({item.UnlockedQuality})" : "-")} | 服务器: {(string.IsNullOrEmpty(item.Server) ? "-" : item.Server)}");
                    if (!string.IsNullOrEmpty(item.FailureReason))
                    {
                        sb.AppendLine($"  原因: {Redact(item.FailureReason)}");
                    }

                    if (!string.IsNullOrEmpty(item.Diagnostic))
                    {
                        sb.AppendLine($"  诊断: {Redact(item.Diagnostic)}");
                    }

                    if (!string.IsNullOrEmpty(item.Url))
                    {
                        sb.AppendLine($"  链接: {item.Url}");
                    }
                }
            }

            sb.AppendLine();
            sb.AppendLine("--- 2. 近期相关运行日志（已脱敏） ---");
            var logLines = await Task.Run(CollectRecentUnlockLogLines).ConfigureAwait(false);
            if (logLines.Count == 0)
            {
                sb.AppendLine("(未在 Logger 目录找到画质解锁相关日志)");
            }
            else
            {
                foreach (var line in logLines)
                {
                    sb.AppendLine(line);
                }
            }

            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var outDir = string.IsNullOrWhiteSpace(desktop)
                ? ApplicationData.GetDefault().LocalFolder.Path
                : desktop;
            var filePath = Path.Combine(outDir, $"BiliCopilot-QualityUnlock-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            await File.WriteAllTextAsync(filePath, sb.ToString(), new UTF8Encoding(false)).ConfigureAwait(false);
            _ = AppToolkit.OpenAndSelectFileInExplorerAsync(filePath, false);
            return filePath;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "导出画质解锁日志失败");
            return null;
        }
    }

    private static List<string> CollectRecentUnlockLogLines()
    {
        var result = new List<string>();
        try
        {
            var loggerDir = Path.Combine(ApplicationData.GetDefault().LocalFolder.Path, "Logger");
            if (!Directory.Exists(loggerDir))
            {
                return result;
            }

            var files = new DirectoryInfo(loggerDir)
                .GetFiles("*.log")
                .OrderByDescending(static f => f.LastWriteTimeUtc)
                .Take(2)
                .ToList();

            foreach (var file in files)
            {
                try
                {
                    using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    string? line;
                    while ((line = reader.ReadLine()) is not null)
                    {
                        if (line.Contains("画质解锁", StringComparison.Ordinal)
                            || line.Contains("QualityUnlock", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("bzview", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("bilihelper", StringComparison.OrdinalIgnoreCase))
                        {
                            result.Add(Redact(line));
                            if (result.Count > 400)
                            {
                                result.RemoveAt(0);
                            }
                        }
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return result;
    }

    private static string Redact(string text)
        => string.IsNullOrEmpty(text) ? string.Empty : CookieRedactRegex.Replace(text, "$1=***");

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

                    Items.Add(new QualityUnlockHistoryEntry(
                        el.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True,
                        el.TryGetProperty("pgc", out var pgcEl) && pgcEl.ValueKind == JsonValueKind.True,
                        ReadString(el, "bv"),
                        ReadString(el, "t"),
                        ReadString(el, "a"),
                        ReadString(el, "cov"),
                        el.TryGetProperty("rq", out var rqEl) && rqEl.ValueKind == JsonValueKind.Number ? rqEl.GetInt32() : 0,
                        el.TryGetProperty("uq", out var uqEl) && uqEl.ValueKind == JsonValueKind.Number ? uqEl.GetInt32() : 0,
                        ReadString(el, "srv"),
                        ReadString(el, "err"),
                        ReadString(el, "diag"),
                        ReadString(el, "u"),
                        el.TryGetProperty("ts", out var tsEl) && tsEl.ValueKind == JsonValueKind.Number ? tsEl.GetInt64() : 0L));
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "读取画质解锁历史记录失败");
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
            List<QualityUnlockHistoryEntry> snapshot;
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
                    writer.WriteBoolean("ok", item.Success);
                    writer.WriteBoolean("pgc", item.IsPgc);
                    writer.WriteString("bv", item.Bvid);
                    writer.WriteString("t", item.Title);
                    writer.WriteString("a", item.Author);
                    writer.WriteString("cov", item.CoverUrl);
                    writer.WriteNumber("rq", item.RequestedQuality);
                    writer.WriteNumber("uq", item.UnlockedQuality);
                    writer.WriteString("srv", item.Server);
                    writer.WriteString("err", item.FailureReason);
                    writer.WriteString("diag", item.Diagnostic);
                    writer.WriteString("u", item.Url);
                    writer.WriteNumber("ts", item.TimestampUnix);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            File.WriteAllBytes(GetFilePath(), stream.ToArray());
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "写入画质解锁历史记录失败");
        }
    }

    private static string ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;
}
