// Copyright (c) Bili Copilot. All rights reserved.
// Ported from BiliFluent (https://github.com/Better-Native-APPs/BiliFluent, GPL-3.0, commit c8a0077).

using System.Collections.Concurrent;
using System.Text.Json;

namespace BiliCopilot.UI.Services.Favorites;

/// <summary>
/// 双层轻量临时缓存：内存字典 + Windows 系统可回收临时目录（TemporaryFolder）JSON 快照.
/// 该目录随时可能被 Windows 存储感知或磁盘清理回收，文件缺失或损坏时静默重建，绝不抛异常影响业务.
/// </summary>
public sealed class InvalidFavoriteTempCache
{
    /// <summary>
    /// 默认最大缓存条数上限.
    /// </summary>
    public const int DefaultMaxEntries = 2000;

    /// <summary>
    /// 在 TemporaryFolder 下使用的子目录名.
    /// </summary>
    public const string CacheFolderName = "InvalidFavoriteCache";

    /// <summary>
    /// 缓存元数据文件名.
    /// </summary>
    public const string CacheFileName = "metadata.json";

    private const int SchemaVersion = 1;

    private readonly string? _cacheDirectory;
    private readonly int _maxEntries;
    private readonly Func<DateTimeOffset> _utcNowProvider;
    private readonly ConcurrentDictionary<string, CacheEntry> _memory = new(StringComparer.Ordinal);
    private readonly object _ioLock = new();
    private bool _diskLoaded;
    private long _generation;

    /// <summary>
    /// Initializes a new instance of the <see cref="InvalidFavoriteTempCache"/> class.
    /// </summary>
    public InvalidFavoriteTempCache(
        string? cacheDirectory,
        int maxEntries = DefaultMaxEntries,
        Func<DateTimeOffset>? utcNowProvider = null)
    {
        _cacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory) ? null : cacheDirectory;
        _maxEntries = Math.Max(1, maxEntries);
        _utcNowProvider = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// 当前内存中的缓存条目数（仅用于诊断与自检）.
    /// </summary>
    public int Count
    {
        get
        {
            EnsureLoaded();
            return _memory.Count;
        }
    }

    /// <summary>
    /// 缓存文件完整路径（若未启用磁盘目录则为 <c>null</c>）.
    /// </summary>
    public string? CacheFilePath
        => _cacheDirectory is null ? null : Path.Combine(_cacheDirectory, CacheFileName);

    /// <summary>
    /// 尝试从双层缓存读取指定 AV 号的元数据，并刷新其最近访问时间.
    /// </summary>
    public bool TryGet(string aid, out InvalidFavoriteMetadata metadata)
    {
        metadata = null!;
        if (!InvalidFavoriteRestoreParser.TryNormalizePositiveAid(aid, out var normalizedAid))
        {
            return false;
        }

        EnsureLoaded();
        if (!_memory.TryGetValue(normalizedAid, out var entry))
        {
            return false;
        }

        var nowTicks = _utcNowProvider().UtcTicks;
        entry.LastAccessedUtcTicks = nowTicks;
        metadata = entry.Metadata;
        return true;
    }

    /// <summary>
    /// 写入或更新一批元数据，按容量上限执行 LRU 淘汰，并可选原子落盘到临时缓存目录.
    /// </summary>
    public void UpsertRange(IEnumerable<InvalidFavoriteMetadata> items, bool persistToDisk = true)
    {
        if (items is null)
        {
            return;
        }

        EnsureLoaded();

        long expectedGeneration;
        var changed = false;
        lock (_ioLock)
        {
            expectedGeneration = _generation;
            var baseTicks = _utcNowProvider().UtcTicks;
            var offset = 0;

            foreach (var raw in items)
            {
                if (raw is null || !raw.HasRestoredContent)
                {
                    continue;
                }

                if (!InvalidFavoriteRestoreParser.TryNormalizePositiveAid(raw.Aid, out var normalizedAid))
                {
                    continue;
                }

                var sanitized = SanitizeForCache(normalizedAid, raw);
                if (!sanitized.HasRestoredContent)
                {
                    continue;
                }

                var merged = _memory.TryGetValue(normalizedAid, out var existing)
                    ? MergeForCache(normalizedAid, sanitized, existing.Metadata)
                    : sanitized;

                _memory[normalizedAid] = new CacheEntry(merged, baseTicks + offset++);
                changed = true;
            }

            if (changed)
            {
                EnforceCapacityLocked();
            }

            if (changed && persistToDisk && expectedGeneration == _generation)
            {
                SaveSnapshotLocked();
            }
        }
    }

    /// <summary>
    /// 清空内存缓存并删除 TemporaryFolder 下的缓存目录.
    /// </summary>
    public void Clear()
    {
        lock (_ioLock)
        {
            _generation++;
            _memory.Clear();
            _diskLoaded = true;
            DeleteDiskDirectoryLocked();
        }
    }

    /// <summary>
    /// 计算临时缓存目录当前占用的磁盘字节数（目录不存在或异常时返回 0）.
    /// </summary>
    public long GetDiskSizeBytes()
    {
        if (string.IsNullOrWhiteSpace(_cacheDirectory))
        {
            return 0;
        }

        try
        {
            if (!Directory.Exists(_cacheDirectory))
            {
                return 0;
            }

            long total = 0;
            foreach (var file in Directory.EnumerateFiles(_cacheDirectory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch
                {
                    // Transient system cleanup may remove a file mid-enumeration; ignore cleanly.
                }
            }

            return total;
        }
        catch
        {
            return 0;
        }
    }

    private void EnsureLoaded()
    {
        if (_diskLoaded)
        {
            return;
        }

        lock (_ioLock)
        {
            if (_diskLoaded)
            {
                return;
            }

            _diskLoaded = true;
            LoadSnapshotLocked();
        }
    }

    private void LoadSnapshotLocked()
    {
        var path = CacheFilePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (!root.TryGetProperty("entries", out var entriesProp) || entriesProp.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var fallbackTicks = _utcNowProvider().UtcTicks;
            foreach (var item in entriesProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var aidRaw = ReadString(item, "aid");
                if (!InvalidFavoriteRestoreParser.TryNormalizePositiveAid(aidRaw, out var aid))
                {
                    continue;
                }

                var title = InvalidFavoriteRestoreParser.NormalizeTitle(ReadString(item, "title"));
                var coverUri = InvalidFavoriteRestoreParser.TryNormalizeCoverUri(ReadString(item, "cover"));
                var author = InvalidFavoriteRestoreParser.NormalizeAuthor(ReadString(item, "author"));
                var description = InvalidFavoriteRestoreParser.NormalizeDescription(ReadString(item, "description"));
                var bvid = ReadString(item, "bvid");
                var sourceInt = ReadInt32(item, "source", (int)InvalidFavoriteSource.TempCache);
                var source = Enum.IsDefined(typeof(InvalidFavoriteSource), sourceInt)
                    ? (InvalidFavoriteSource)sourceInt
                    : InvalidFavoriteSource.TempCache;
                if (source == InvalidFavoriteSource.None)
                {
                    source = InvalidFavoriteSource.TempCache;
                }

                var metadata = new InvalidFavoriteMetadata
                {
                    Aid = aid,
                    BvId = string.IsNullOrWhiteSpace(bvid) ? null : bvid.Trim(),
                    Title = title,
                    CoverUri = coverUri,
                    Author = author,
                    Description = description,
                    Source = source,
                    ArchiveUri = InvalidFavoriteRestoreParser.BuildArchiveUri(aid),
                };

                if (!metadata.HasRestoredContent)
                {
                    continue;
                }

                var updatedTicks = ReadInt64(item, "updatedUtcTicks", fallbackTicks);
                _memory[aid] = new CacheEntry(metadata, updatedTicks);
            }

            EnforceCapacityLocked();
        }
        catch
        {
            // Corrupted or mid-cleanup cache file: silently discard and rebuild cleanly on next write.
            _memory.Clear();
        }
    }

    private void EnforceCapacityLocked()
    {
        var excess = _memory.Count - _maxEntries;
        if (excess <= 0)
        {
            return;
        }

        var victims = _memory
            .OrderBy(pair => pair.Value.LastAccessedUtcTicks)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Take(excess)
            .Select(pair => pair.Key)
            .ToList();

        foreach (var key in victims)
        {
            _memory.TryRemove(key, out _);
        }
    }

    private void SaveSnapshotLocked()
    {
        if (string.IsNullOrWhiteSpace(_cacheDirectory) || string.IsNullOrWhiteSpace(CacheFilePath))
        {
            return;
        }

        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            tempPath = Path.Combine(_cacheDirectory, $"{CacheFileName}.{Guid.NewGuid():N}.tmp");

            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", SchemaVersion);
                writer.WriteStartArray("entries");

                foreach (var pair in _memory)
                {
                    var item = pair.Value.Metadata;
                    writer.WriteStartObject();
                    writer.WriteString("aid", item.Aid);
                    if (!string.IsNullOrWhiteSpace(item.BvId))
                    {
                        writer.WriteString("bvid", item.BvId);
                    }

                    if (!string.IsNullOrWhiteSpace(item.Title))
                    {
                        writer.WriteString("title", item.Title);
                    }

                    if (item.CoverUri is not null)
                    {
                        writer.WriteString("cover", item.CoverUri.AbsoluteUri);
                    }

                    if (!string.IsNullOrWhiteSpace(item.Author))
                    {
                        writer.WriteString("author", item.Author);
                    }

                    if (!string.IsNullOrWhiteSpace(item.Description))
                    {
                        writer.WriteString("description", item.Description);
                    }

                    writer.WriteNumber("source", (int)item.Source);
                    writer.WriteNumber("updatedUtcTicks", pair.Value.LastAccessedUtcTicks);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            File.Move(tempPath, CacheFilePath, overwrite: true);
            tempPath = null;
        }
        catch
        {
            // Disposable cache: ignore disk I/O errors silently.
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // Ignore cleanup failures.
                }
            }
        }
    }

    private void DeleteDiskDirectoryLocked()
    {
        if (string.IsNullOrWhiteSpace(_cacheDirectory))
        {
            return;
        }

        try
        {
            if (Directory.Exists(_cacheDirectory))
            {
                Directory.Delete(_cacheDirectory, recursive: true);
            }
        }
        catch
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(CacheFilePath) && File.Exists(CacheFilePath))
                {
                    File.Delete(CacheFilePath);
                }
            }
            catch
            {
                // Ignore transient file locks when clearing disposable cache.
            }
        }
    }

    private static InvalidFavoriteMetadata SanitizeForCache(string normalizedAid, InvalidFavoriteMetadata raw)
        => new()
        {
            Aid = normalizedAid,
            BvId = string.IsNullOrWhiteSpace(raw.BvId) ? null : raw.BvId.Trim(),
            Title = InvalidFavoriteRestoreParser.NormalizeTitle(raw.Title),
            CoverUri = raw.CoverUri is not null ? InvalidFavoriteRestoreParser.TryNormalizeCoverUri(raw.CoverUri.AbsoluteUri) : null,
            Author = InvalidFavoriteRestoreParser.NormalizeAuthor(raw.Author),
            Description = InvalidFavoriteRestoreParser.NormalizeDescription(raw.Description),
            Source = raw.Source == InvalidFavoriteSource.None ? InvalidFavoriteSource.TempCache : raw.Source,
            ArchiveUri = InvalidFavoriteRestoreParser.BuildArchiveUri(normalizedAid),
        };

    private static InvalidFavoriteMetadata MergeForCache(string normalizedAid, InvalidFavoriteMetadata incoming, InvalidFavoriteMetadata existing)
    {
        var title = incoming.Title ?? existing.Title;
        var cover = incoming.CoverUri ?? existing.CoverUri;
        var author = incoming.Author ?? existing.Author;
        var description = incoming.Description ?? existing.Description;
        var bvid = incoming.BvId ?? existing.BvId;
        var source = incoming.Title is not null || incoming.CoverUri is not null
            ? incoming.Source
            : existing.Source;

        return new InvalidFavoriteMetadata
        {
            Aid = normalizedAid,
            BvId = bvid,
            Title = title,
            CoverUri = cover,
            Author = author,
            Description = description,
            Source = source,
            ArchiveUri = InvalidFavoriteRestoreParser.BuildArchiveUri(normalizedAid),
        };
    }

    private static string? ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static int ReadInt32(JsonElement element, string name, int fallback)
        => element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var value)
            ? value
            : fallback;

    private static long ReadInt64(JsonElement element, string name, long fallback)
        => element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var value)
            ? value
            : fallback;

    private sealed class CacheEntry
    {
        public CacheEntry(InvalidFavoriteMetadata metadata, long lastAccessedUtcTicks)
        {
            Metadata = metadata;
            LastAccessedUtcTicks = lastAccessedUtcTicks;
        }

        public InvalidFavoriteMetadata Metadata { get; }

        public long LastAccessedUtcTicks { get; set; }
    }
}
