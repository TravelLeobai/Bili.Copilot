// Copyright (c) Bili Copilot. All rights reserved.

using System.IO.Enumeration;
using Richasy.WinUIKernel.Share;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 封面图片磁盘缓存的应用层清理器（上游 0eb4319 / 3fc3ef3 的上限/淘汰策略移植）.
/// <para>
/// 本仓的封面缓存写路径在 NuGet 的 <c>ImageExBase</c> 里（ImageExCache\&lt;子目录&gt;\&lt;md5&gt;），
/// 它只在「再次读到同一 key」时按创建时间过期删除，从不主动扫描：没人再读的旧文件会一直堆着，
/// 也没有总量上限。这里在应用层补一道后台清扫——单遍 <see cref="FileSystemEnumerable{TResult}"/>
/// 直接从目录枚举项读长度/时间戳（不逐文件 stat），先删过期、再按最后访问时间 LRU 淘汰到预算内，
/// 分批让出线程，删除前复核快照是否已被读/替换以保护正在用的文件.
/// </para>
/// </summary>
internal static class ImageCacheCleaner
{
    /// <summary>缓存总量预算（与上游 NativeCoverImageCache.CacheBudgetBytes 一致）。</summary>
    internal const long DefaultBudgetBytes = 512L * 1024 * 1024;

    private const int ScanBatchSize = 256;
    private const int EvictBatchSize = 64;
    private const int BatchYieldDelayMs = 5;

    private readonly record struct CacheFileEntry(string FullPath, long Length, DateTime LastAccessTimeUtc, DateTime CreationTimeUtc);

    /// <summary>
    /// 启动后在后台跑一次清扫。传入 LocalCacheFolder 路径（在 UI 线程取好，避免后台线程碰 WinRT 上下文）.
    /// </summary>
    internal static async Task RunStartupCleanupAsync(string localCacheFolderPath)
    {
        try
        {
            var path = Path.Combine(localCacheFolderPath, "ImageExCache");
            await Task.Run(() => CleanupAsync(path, DefaultBudgetBytes, WinUIKernelShareExtensions.ImageCacheTime)).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsAccessFailure(ex))
        {
            // 清理失败不影响启动：缓存目录可能正被占用/清空.
        }
    }

    /// <summary>
    /// 流式统计缓存目录总字节数：从枚举项直接读长度，不逐文件 new FileInfo，不物化整个文件数组.
    /// 供设置页「缓存大小」在后台线程调用（原来在 UI 线程上 GetFiles(AllDirectories).Sum(new FileInfo)）.
    /// </summary>
    internal static long GetTotalSizeBytes(string folderPath)
    {
        if (!Directory.Exists(folderPath))
        {
            return 0L;
        }

        long total = 0;
        try
        {
            var enumerable = new FileSystemEnumerable<long>(
                folderPath,
                static (ref FileSystemEntry entry) => entry.Length,
                CreateOptions())
            {
                ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory,
            };

            foreach (var length in enumerable)
            {
                total += length;
            }
        }
        catch (Exception ex) when (IsAccessFailure(ex))
        {
            // 扫描中途目录被清空/个别文件不可访问：用已累加的部分继续.
        }

        return total;
    }

    /// <summary>
    /// 单遍扫描 + 有界分批淘汰：先删超过 <paramref name="maxAge"/> 的过期文件，
    /// 仍超预算再按最后访问时间从旧到新淘汰活文件，直到总量落在 <paramref name="budgetBytes"/> 内.
    /// </summary>
    internal static async Task CleanupAsync(string folderPath, long budgetBytes, TimeSpan maxAge, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(folderPath))
        {
            return;
        }

        var now = DateTime.UtcNow;
        var liveFiles = new List<CacheFileEntry>();
        List<CacheFileEntry>? expiredFiles = null;
        long totalBytes = 0;
        var scanBatchCount = 0;

        try
        {
            var enumerable = new FileSystemEnumerable<CacheFileEntry>(
                folderPath,
                static (ref FileSystemEntry entry) => new CacheFileEntry(
                    entry.ToFullPath(),
                    entry.Length,
                    entry.LastAccessTimeUtc.UtcDateTime,
                    entry.CreationTimeUtc.UtcDateTime),
                CreateOptions())
            {
                ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory,
            };

            foreach (var entry in enumerable)
            {
                cancellationToken.ThrowIfCancellationRequested();
                totalBytes += entry.Length;
                if (now - entry.CreationTimeUtc > maxAge)
                {
                    (expiredFiles ??= new List<CacheFileEntry>()).Add(entry);
                }
                else
                {
                    liveFiles.Add(entry);
                }

                if (++scanBatchCount >= ScanBatchSize)
                {
                    scanBatchCount = 0;
                    await Task.Delay(BatchYieldDelayMs, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (IsAccessFailure(ex))
        {
            // 扫描中途目录被清空/个别文件不可访问：用已收集到的条目继续淘汰.
        }

        var evictBatchCount = 0;

        // 先删过期：别让新鲜的热封面为了给过期文件腾地方而被淘汰.
        if (expiredFiles is not null)
        {
            foreach (var file in expiredFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryEvict(file, ref totalBytes) && ++evictBatchCount >= EvictBatchSize)
                {
                    evictBatchCount = 0;
                    await Task.Delay(BatchYieldDelayMs, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        if (totalBytes <= budgetBytes)
        {
            return;
        }

        liveFiles.Sort(static (left, right) => left.LastAccessTimeUtc.CompareTo(right.LastAccessTimeUtc));
        foreach (var file in liveFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (totalBytes <= budgetBytes)
            {
                break;
            }

            if (TryEvict(file, ref totalBytes) && ++evictBatchCount >= EvictBatchSize)
            {
                evictBatchCount = 0;
                await Task.Delay(BatchYieldDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static EnumerationOptions CreateOptions()
        => new()
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = 0,
        };

    private static bool TryEvict(CacheFileEntry file, ref long totalBytes)
    {
        try
        {
            var current = new FileInfo(file.FullPath);
            if (!current.Exists)
            {
                totalBytes -= file.Length;
                return false;
            }

            // 扫描之后文件若被读过/替换过，快照就过期了：长度或时间戳对不上说明它正被使用，跳过.
            var currentLength = current.Length;
            totalBytes += currentLength - file.Length;
            if (current.LastAccessTimeUtc != file.LastAccessTimeUtc
                || current.CreationTimeUtc != file.CreationTimeUtc
                || currentLength != file.Length)
            {
                return false;
            }

            current.Delete();
            totalBytes -= currentLength;
            return true;
        }
        catch (Exception ex) when (IsAccessFailure(ex))
        {
            return false;
        }
    }

    private static bool IsAccessFailure(Exception ex)
        => ex is IOException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException;
}
