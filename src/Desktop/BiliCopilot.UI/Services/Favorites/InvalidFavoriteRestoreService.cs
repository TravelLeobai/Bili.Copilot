// Copyright (c) Bili Copilot. All rights reserved.
// Ported from BiliFluent (GPL-3.0) with Bili.Copilot adaptations.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Authenticator;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Http;
using Richasy.BiliKernel.Models.Media;
using System.Globalization;

namespace BiliCopilot.UI.Services.Favorites;

/// <summary>
/// 收藏夹失效视频元数据还原服务实现.
/// </summary>
public sealed class InvalidFavoriteRestoreService : IInvalidFavoriteRestoreService, IDisposable
{
    /// <summary>
    /// 失效收藏视频自动还原设置的默认值（默认开启）.
    /// </summary>
    public const bool DefaultRestoreEnabled = true;

    private const string VideoFavoriteAppResourcesEndpoint = "https://api.bilibili.com/x/v3/fav/folder/resources";
    private const int BiliPlusBatchLimit = 15;
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan BiliPlusRateLimitBackoff = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan JijidownThrottleDelay = TimeSpan.FromMilliseconds(200);
    private const string ThirdPartyUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly BiliHttpClient _biliHttpClient;
    private readonly BiliAuthenticator _authenticator;
    private readonly IAuthenticationService _authenticationService;
    private readonly ILogger<InvalidFavoriteRestoreService> _logger;
    private readonly InvalidFavoriteTempCache _cache;
    private readonly HttpClient _thirdPartyHttpClient;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="InvalidFavoriteRestoreService"/> class.
    /// </summary>
    public InvalidFavoriteRestoreService(
        BiliHttpClient biliHttpClient,
        BiliAuthenticator authenticator,
        IAuthenticationService authenticationService,
        ILogger<InvalidFavoriteRestoreService> logger)
    {
        _biliHttpClient = biliHttpClient;
        _authenticator = authenticator;
        _authenticationService = authenticationService;
        _logger = logger;
        _cache = new InvalidFavoriteTempCache(ResolveTempCacheDirectory(), InvalidFavoriteTempCache.DefaultMaxEntries);

        var handler = new HttpClientHandler
        {
            UseCookies = false,
            UseDefaultCredentials = false,
            AllowAutoRedirect = false,
        };
        _thirdPartyHttpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = HttpTimeout,
        };
        _thirdPartyHttpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ThirdPartyUserAgent);
        _thirdPartyHttpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, InvalidFavoriteMetadata>> RestoreBatchAsync(
        VideoFavoriteFolder? folder,
        int pageNumber,
        IReadOnlyList<VideoInformation> invalidItems,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, InvalidFavoriteMetadata>(StringComparer.Ordinal);
        if (invalidItems is null || invalidItems.Count == 0)
        {
            return results;
        }

        // 1. 按正整数 aid 去重整理请求项
        var orderedItems = new List<(string Aid, VideoInformation Video)>();
        var seenAids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in invalidItems)
        {
            if (item is null || !InvalidFavoriteRestoreParser.TryNormalizePositiveAid(item.Identifier.Id, out var aid))
            {
                continue;
            }

            if (seenAids.Add(aid))
            {
                orderedItems.Add((aid, item));
            }
        }

        if (orderedItems.Count == 0)
        {
            return results;
        }

        var cachedCount = 0;
        var cacheFallbacks = new Dictionary<string, InvalidFavoriteMetadata>(StringComparer.Ordinal);
        var needNetwork = new List<(string Aid, VideoInformation Video)>();

        foreach (var entry in orderedItems)
        {
            if (!forceRefresh && _cache.TryGet(entry.Aid, out var cached))
            {
                var intro = entry.Video.GetExtensionIfNotNull<string?>(VideoExtensionDataId.Description);
                var mergedCached = InvalidFavoriteRestoreParser.Merge(
                    entry.Aid,
                    entry.Video.BvId,
                    intro,
                    tempCache: cached);
                if (mergedCached.HasTitleAndCover)
                {
                    results[entry.Aid] = mergedCached;
                    cachedCount++;
                    continue;
                }

                cacheFallbacks[entry.Aid] = cached;
            }

            needNetwork.Add(entry);
        }

        // 2. 官方 App 端兜底接口（静默降级，不阻断；合成分区跳过）
        var officialCandidates = new Dictionary<string, InvalidFavoriteMetadata>(StringComparer.Ordinal);
        if (needNetwork.Count > 0
            && folder is not null
            && pageNumber > 0
            && InvalidFavoriteRestoreParser.TryNormalizePositiveAid(folder.Id, out _))
        {
            var hints = await TryGetInvalidFavoriteHintsAsync(folder, pageNumber, cancellationToken)
                .ConfigureAwait(false);
            foreach (var (aid, _) in needNetwork)
            {
                if (hints.TryGetValue(aid, out var hint) && hint.HasRestoredContent)
                {
                    officialCandidates[aid] = hint;
                }
            }
        }

        // 3. 仍缺标题或有效封面的项批量查 BiliPlus（每批最多 15 个 aid，遇 -503 退避 2 秒最多重试 1 次）
        var biliPlusCandidates = new Dictionary<string, InvalidFavoriteMetadata>(StringComparer.Ordinal);
        var needBiliPlus = needNetwork
            .Where(entry => !HasTitleAndCover(officialCandidates.GetValueOrDefault(entry.Aid)))
            .Select(entry => entry.Aid)
            .ToList();

        if (needBiliPlus.Count > 0)
        {
            for (var i = 0; i < needBiliPlus.Count; i += BiliPlusBatchLimit)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batchCount = Math.Min(BiliPlusBatchLimit, needBiliPlus.Count - i);
                var batchAids = needBiliPlus.GetRange(i, batchCount);
                var batchMap = await QueryBiliPlusBatchAsync(batchAids, cancellationToken).ConfigureAwait(false);
                foreach (var pair in batchMap)
                {
                    biliPlusCandidates[pair.Key] = pair.Value;
                }
            }

            // 单条手动查找且批量接口未补齐时，补查一次 BiliPlus 单条接口
            if (forceRefresh && needBiliPlus.Count == 1)
            {
                var singleAid = needBiliPlus[0];
                if (!HasTitleAndCover(biliPlusCandidates.GetValueOrDefault(singleAid)))
                {
                    var single = await QueryBiliPlusSingleAsync(singleAid, cancellationToken).ConfigureAwait(false);
                    if (single is not null)
                    {
                        biliPlusCandidates[singleAid] = single;
                    }
                }
            }
        }

        // 4. 仍缺标题或有效封面的项温和串行查 Jijidown（间隔约 200ms）
        var jijidownCandidates = new Dictionary<string, InvalidFavoriteMetadata>(StringComparer.Ordinal);
        var needJijidown = needNetwork
            .Where(entry =>
                !HasTitleAndCover(officialCandidates.GetValueOrDefault(entry.Aid))
                && !HasTitleAndCover(biliPlusCandidates.GetValueOrDefault(entry.Aid)))
            .Select(entry => entry.Aid)
            .ToList();

        for (var i = 0; i < needJijidown.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (i > 0)
            {
                await Task.Delay(JijidownThrottleDelay, cancellationToken).ConfigureAwait(false);
            }

            var aid = needJijidown[i];
            var parsed = await QueryJijidownAsync(aid, cancellationToken).ConfigureAwait(false);
            if (parsed is not null)
            {
                jijidownCandidates[aid] = parsed;
            }
        }

        // 5. 合并结果并更新双层缓存
        var toCache = new List<InvalidFavoriteMetadata>();
        var restoredCount = 0;
        var officialCount = 0;
        var biliPlusCount = 0;
        var jijidownCount = 0;
        var failedCount = 0;

        foreach (var (aid, video) in needNetwork)
        {
            var intro = video.GetExtensionIfNotNull<string?>(VideoExtensionDataId.Description);
            var merged = InvalidFavoriteRestoreParser.Merge(
                aid,
                video.BvId,
                intro,
                official: officialCandidates.GetValueOrDefault(aid),
                biliPlus: biliPlusCandidates.GetValueOrDefault(aid),
                jijidown: jijidownCandidates.GetValueOrDefault(aid),
                tempCache: cacheFallbacks.GetValueOrDefault(aid));

            results[aid] = merged;

            if (merged.HasRestoredContent)
            {
                restoredCount++;
                switch (merged.Source)
                {
                    case InvalidFavoriteSource.Official:
                        officialCount++;
                        break;
                    case InvalidFavoriteSource.BiliPlus:
                        biliPlusCount++;
                        break;
                    case InvalidFavoriteSource.Jijidown:
                        jijidownCount++;
                        break;
                }

                toCache.Add(merged);
            }
            else
            {
                failedCount++;
            }
        }

        if (toCache.Count > 0)
        {
            var persistToDisk = IsRestoreFeatureEnabled();
            _cache.UpsertRange(toCache, persistToDisk: persistToDisk);
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "FavRestore | batch invalid={Invalid} cached={Cached} restored={Restored} official={Official} biliplus={BiliPlus} jijidown={Jijidown} failed={Failed}",
                orderedItems.Count,
                cachedCount,
                restoredCount,
                officialCount,
                biliPlusCount,
                jijidownCount,
                failedCount);
        }

        return results;
    }

    /// <inheritdoc/>
    public async Task<InvalidFavoriteMetadata?> RestoreSingleAsync(
        VideoFavoriteFolder? folder,
        int pageNumber,
        VideoInformation invalidItem,
        bool forceRefresh = true,
        CancellationToken cancellationToken = default)
    {
        if (invalidItem is null)
        {
            return null;
        }

        var map = await RestoreBatchAsync(folder, pageNumber, new[] { invalidItem }, forceRefresh, cancellationToken).ConfigureAwait(false);
        return InvalidFavoriteRestoreParser.TryNormalizePositiveAid(invalidItem.Identifier.Id, out var aid)
            && map.TryGetValue(aid, out var metadata)
            ? metadata
            : null;
    }

    /// <inheritdoc/>
    public void RecordValidFavorites(IEnumerable<VideoInformation> validItems)
    {
        if (validItems is null || !IsRestoreFeatureEnabled())
        {
            return;
        }

        var snapshot = new List<InvalidFavoriteMetadata>();
        foreach (var item in validItems)
        {
            if (item is null)
            {
                continue;
            }

            var hasFlag = item.GetExtensionIfNotNull<bool>(InvalidFavoriteExtensionKeys.IsInvalidFavorite);
            var rawCover = item.Identifier.Cover?.SourceUri?.AbsoluteUri ?? item.Identifier.Cover?.Uri?.AbsoluteUri;
            if (InvalidFavoriteRestoreParser.IsInvalidFavorite(item.Identifier.Title, rawCover, hasFlag))
            {
                continue;
            }

            if (!InvalidFavoriteRestoreParser.TryNormalizePositiveAid(item.Identifier.Id, out var aid))
            {
                continue;
            }

            var title = InvalidFavoriteRestoreParser.NormalizeTitle(item.Identifier.Title);
            var cover = InvalidFavoriteRestoreParser.TryNormalizeCoverUri(rawCover);
            if (title is null && cover is null)
            {
                continue;
            }

            var author = InvalidFavoriteRestoreParser.NormalizeAuthor(item.Publisher?.User?.Name);
            var description = InvalidFavoriteRestoreParser.NormalizeDescription(item.GetExtensionIfNotNull<string?>(VideoExtensionDataId.Description));

            snapshot.Add(new InvalidFavoriteMetadata
            {
                Aid = aid,
                BvId = item.BvId,
                Title = title,
                CoverUri = cover,
                Author = author,
                Description = description,
                Source = InvalidFavoriteSource.TempCache,
                ArchiveUri = InvalidFavoriteRestoreParser.BuildArchiveUri(aid),
            });
        }

        if (snapshot.Count == 0)
        {
            return;
        }

        _ = Task.Run(() => _cache.UpsertRange(snapshot, persistToDisk: true));
    }

    /// <inheritdoc/>
    public void ClearCache()
    {
        _cache.Clear();
        _logger.LogInformation("FavRestore | cache cleared");
    }

    /// <inheritdoc/>
    public long GetTempCacheSizeBytes()
        => _cache.GetDiskSizeBytes();

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _thirdPartyHttpClient.Dispose();
    }

    private async Task<IReadOnlyDictionary<string, InvalidFavoriteMetadata>> TryGetInvalidFavoriteHintsAsync(
        VideoFavoriteFolder folder,
        int pageNumber,
        CancellationToken cancellationToken)
    {
        var empty = new Dictionary<string, InvalidFavoriteMetadata>(StringComparer.Ordinal);
        if (folder is null || string.IsNullOrWhiteSpace(folder.Id))
        {
            return empty;
        }

        try
        {
            await _authenticationService.EnsureTokenAsync(cancellationToken).ConfigureAwait(false);
            var parameters = new Dictionary<string, string>
            {
                { "media_id", folder.Id },
                { "ps", "20" },
                { "pn", Math.Max(1, pageNumber).ToString(CultureInfo.InvariantCulture) },
            };

            using var request = BiliHttpClient.CreateRequest(HttpMethod.Get, new Uri(VideoFavoriteAppResourcesEndpoint));
            _authenticator.AuthorizeRestRequest(request, parameters);
            using var response = await _biliHttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(content))
            {
                return empty;
            }

            return InvalidFavoriteRestoreParser.ParseAppFavoriteHints(content);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return empty;
        }
    }

    private async Task<IReadOnlyDictionary<string, InvalidFavoriteMetadata>> QueryBiliPlusBatchAsync(
        IReadOnlyList<string> aids,
        CancellationToken cancellationToken)
    {
        var url = $"https://www.biliplus.com/api/aidinfo?aid={string.Join(",", aids)}";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var body = await TryGetThirdPartyStringAsync(url, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body))
            {
                return new Dictionary<string, InvalidFavoriteMetadata>(StringComparer.Ordinal);
            }

            var parsed = InvalidFavoriteRestoreParser.ParseBiliPlusBatch(body);
            if (parsed.IsRateLimited && attempt == 0)
            {
                await Task.Delay(BiliPlusRateLimitBackoff, cancellationToken).ConfigureAwait(false);
                continue;
            }

            return parsed.Items;
        }

        return new Dictionary<string, InvalidFavoriteMetadata>(StringComparer.Ordinal);
    }

    private async Task<InvalidFavoriteMetadata?> QueryBiliPlusSingleAsync(
        string aid,
        CancellationToken cancellationToken)
    {
        var url = $"https://www.biliplus.com/api/view?id={aid}";
        var body = await TryGetThirdPartyStringAsync(url, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(body)
            ? null
            : InvalidFavoriteRestoreParser.ParseBiliPlusSingle(body, aid);
    }

    private async Task<InvalidFavoriteMetadata?> QueryJijidownAsync(
        string aid,
        CancellationToken cancellationToken)
    {
        var url = $"https://www.jijidown.com/api/v1/video/get_info?id={aid}";
        var body = await TryGetThirdPartyStringAsync(url, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(body)
            ? null
            : InvalidFavoriteRestoreParser.ParseJijidown(body, aid);
    }

    private async Task<string?> TryGetThirdPartyStringAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await _thirdPartyHttpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static bool HasTitleAndCover(InvalidFavoriteMetadata? metadata)
        => metadata is not null && metadata.HasTitleAndCover;

    private static bool IsRestoreFeatureEnabled()
    {
        try
        {
            return SettingsToolkit.ReadLocalSetting(SettingNames.RestoreInvalidFavoriteVideos, DefaultRestoreEnabled);
        }
        catch
        {
            return DefaultRestoreEnabled;
        }
    }

    private static string? ResolveTempCacheDirectory()
    {
        try
        {
            var tempRoot = Microsoft.Windows.Storage.ApplicationData.GetDefault().TemporaryFolder.Path;
            return string.IsNullOrWhiteSpace(tempRoot)
                ? null
                : Path.Combine(tempRoot, InvalidFavoriteTempCache.CacheFolderName);
        }
        catch
        {
            return null;
        }
    }
}
