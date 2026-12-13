// Copyright (c) Bili Copilot. All rights reserved.
// Ported from BiliFluent (GPL-3.0) with Bili.Copilot adaptations.

using System.Globalization;
using System.Text.Json;

namespace BiliCopilot.UI.Services.Favorites;

/// <summary>
/// 失效收藏视频元数据的纯静态解析、清洗、合并与格式化逻辑（零 WinRT/UI 依赖）.
/// </summary>
public static class InvalidFavoriteRestoreParser
{
    private static readonly string[] PlaceholderTitleTokens =
    [
        "已失效视频",
        "视频去哪了呢",
        "该视频或许已经被删除了",
        "稿件不可见",
        "视频已失效",
    ];

    private static readonly string[] PlaceholderCoverTokens =
    [
        "transparent.gif",
        "noface",
        "be27fd62c99036dce67efface486fb0a81ffed06",
    ];

    /// <summary>
    /// 判断标题是否为失效占位标题.
    /// </summary>
    public static bool IsPlaceholderTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return true;
        }

        var trimmed = title.Trim();
        if (string.Equals(trimmed, "已失效", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var token in PlaceholderTitleTokens)
        {
            if (trimmed.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 判断封面地址是否指向失效占位图.
    /// </summary>
    public static bool IsPlaceholderCoverUri(string? rawCover)
    {
        if (string.IsNullOrWhiteSpace(rawCover))
        {
            return false;
        }

        var candidate = rawCover.Trim();
        foreach (var token in PlaceholderCoverTokens)
        {
            if (candidate.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 综合判断一条收藏记录是否为已失效视频（兼容扩展标记与占位标题/封面启发式判断）.
    /// </summary>
    public static bool IsInvalidFavorite(string? title, string? coverUri, bool hasInvalidExtensionFlag = false)
        => hasInvalidExtensionFlag || IsPlaceholderTitle(title) || IsPlaceholderCoverUri(coverUri);

    /// <summary>
    /// 规范化标题，若为占位标题则返回 <c>null</c>.
    /// </summary>
    public static string? NormalizeTitle(string? title)
        => IsPlaceholderTitle(title) ? null : title!.Trim();

    /// <summary>
    /// 规范化作者名称.
    /// </summary>
    public static string? NormalizeAuthor(string? author)
    {
        if (string.IsNullOrWhiteSpace(author))
        {
            return null;
        }

        var trimmed = author.Trim();
        return string.Equals(trimmed, "-", StringComparison.Ordinal) ? null : trimmed;
    }

    /// <summary>
    /// 规范化简介文本，过滤占位说明.
    /// </summary>
    public static string? NormalizeDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        var trimmed = description.Trim();
        if (string.Equals(trimmed, "-", StringComparison.Ordinal)
            || trimmed.Contains("该视频或许已经被删除了", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return trimmed;
    }

    /// <summary>
    /// 校验并规范化封面地址：拒绝非 http/https 协议与失效占位封面，并将 hdslb/biliplus 的 http 升级为 https.
    /// </summary>
    public static Uri? TryNormalizeCoverUri(string? rawCover)
    {
        if (string.IsNullOrWhiteSpace(rawCover))
        {
            return null;
        }

        var candidate = rawCover.Trim();
        if (candidate.StartsWith("//", StringComparison.Ordinal))
        {
            candidate = "https:" + candidate;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (IsPlaceholderCoverUri(uri.AbsoluteUri))
        {
            return null;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && ShouldUpgradeToHttps(uri.Host))
        {
            var builder = new UriBuilder(uri)
            {
                Scheme = Uri.UriSchemeHttps,
                Port = uri.IsDefaultPort ? -1 : uri.Port,
            };
            return builder.Uri;
        }

        return uri;
    }

    /// <summary>
    /// 生成 BiliPlus 归档查看地址（仅在 aid 为正整数时有效）.
    /// </summary>
    public static Uri? BuildArchiveUri(string? aid)
    {
        if (!TryNormalizePositiveAid(aid, out var normalizedAid))
        {
            return null;
        }

        return new Uri($"https://www.biliplus.com/video/av{normalizedAid}/");
    }

    /// <summary>
    /// 规范化正整数 AV 号.
    /// </summary>
    public static bool TryNormalizePositiveAid(string? aid, out string normalizedAid)
    {
        normalizedAid = string.Empty;
        if (string.IsNullOrWhiteSpace(aid))
        {
            return false;
        }

        var trimmed = aid.Trim();
        if (trimmed.StartsWith("av", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[2..];
        }

        if (!long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric) || numeric <= 0)
        {
            return false;
        }

        normalizedAid = numeric.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>
    /// 解析官方 App 端收藏夹接口 <c>/x/v3/fav/folder/resources</c> 响应中的原始提示元数据.
    /// </summary>
    public static IReadOnlyDictionary<string, InvalidFavoriteMetadata> ParseAppFavoriteHints(string json)
    {
        var result = new Dictionary<string, InvalidFavoriteMetadata>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            if (ReadInt32(root, "code", defaultValue: -1) != 0)
            {
                return result;
            }

            if (!root.TryGetProperty("data", out var dataProp) || dataProp.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            if (!dataProp.TryGetProperty("medias", out var listProp) || listProp.ValueKind != JsonValueKind.Array)
            {
                if (!dataProp.TryGetProperty("list", out listProp) || listProp.ValueKind != JsonValueKind.Array)
                {
                    return result;
                }
            }

            foreach (var item in listProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var aidRaw = ReadIdString(item, "id") ?? ReadIdString(item, "aid");
                if (!TryNormalizePositiveAid(aidRaw, out var aid))
                {
                    continue;
                }

                var title = NormalizeTitle(ReadString(item, "title"));
                var coverUri = TryNormalizeCoverUri(ReadString(item, "cover") ?? ReadString(item, "pic"));
                var description = NormalizeDescription(ReadString(item, "intro") ?? ReadString(item, "desc"));
                var bvid = NormalizeBvId(ReadString(item, "bvid"));

                string? author = null;
                if (item.TryGetProperty("upper", out var upperProp) && upperProp.ValueKind == JsonValueKind.Object)
                {
                    author = NormalizeAuthor(ReadString(upperProp, "name"));
                }

                var metadata = new InvalidFavoriteMetadata
                {
                    Aid = aid,
                    BvId = bvid,
                    Title = title,
                    CoverUri = coverUri,
                    Author = author,
                    Description = description,
                    Source = InvalidFavoriteSource.Official,
                    ArchiveUri = BuildArchiveUri(aid),
                };

                if (metadata.HasRestoredContent || !string.IsNullOrWhiteSpace(bvid))
                {
                    result[aid] = metadata;
                }
            }
        }
        catch (JsonException)
        {
            // Silently ignore malformed responses from the optional fallback endpoint.
        }

        return result;
    }

    /// <summary>
    /// 解析 BiliPlus 批量接口 <c>/api/aidinfo?aid=a,b,c</c> 响应.
    /// </summary>
    public static BiliPlusBatchParseResult ParseBiliPlusBatch(string json)
    {
        var items = new Dictionary<string, InvalidFavoriteMetadata>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new BiliPlusBatchParseResult(items, isRateLimited: false, code: -1);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new BiliPlusBatchParseResult(items, isRateLimited: false, code: -1);
            }

            var code = ReadInt32(root, "code", defaultValue: -1);
            if (code == -503)
            {
                return new BiliPlusBatchParseResult(items, isRateLimited: true, code: code);
            }

            if (code != 0)
            {
                return new BiliPlusBatchParseResult(items, isRateLimited: false, code: code);
            }

            if (!root.TryGetProperty("data", out var dataProp) || dataProp.ValueKind != JsonValueKind.Object)
            {
                return new BiliPlusBatchParseResult(items, isRateLimited: false, code: code);
            }

            foreach (var prop in dataProp.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var aidRaw = ReadIdString(prop.Value, "aid") ?? prop.Name;
                if (!TryNormalizePositiveAid(aidRaw, out var aid))
                {
                    continue;
                }

                var entry = ParseBiliPlusEntry(prop.Value, aid);
                if (entry is not null && entry.HasRestoredContent)
                {
                    items[aid] = entry;
                }
            }

            return new BiliPlusBatchParseResult(items, isRateLimited: false, code: 0);
        }
        catch (JsonException)
        {
            return new BiliPlusBatchParseResult(items, isRateLimited: false, code: -1);
        }
    }

    /// <summary>
    /// 解析 BiliPlus 单条接口 <c>/api/view?id=&lt;aid&gt;</c> 响应.
    /// </summary>
    public static InvalidFavoriteMetadata? ParseBiliPlusSingle(string json, string? fallbackAid = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("code", out var codeProp)
                && codeProp.ValueKind == JsonValueKind.Number
                && codeProp.TryGetInt32(out var code)
                && code != 0)
            {
                return null;
            }

            var target = root;
            if (root.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object)
            {
                target = dataProp;
            }

            var aidRaw = ReadIdString(target, "aid") ?? ReadIdString(target, "id") ?? fallbackAid;
            if (!TryNormalizePositiveAid(aidRaw, out var aid))
            {
                return null;
            }

            var parsed = ParseBiliPlusEntry(target, aid);
            return parsed is not null && parsed.HasRestoredContent ? parsed : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 解析 Jijidown 接口 <c>/api/v1/video/get_info?id=&lt;aid&gt;</c> 响应.
    /// </summary>
    public static InvalidFavoriteMetadata? ParseJijidown(string json, string? fallbackAid = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("code", out var codeProp)
                && codeProp.ValueKind == JsonValueKind.Number
                && codeProp.TryGetInt32(out var code)
                && code != 0)
            {
                return null;
            }

            var target = root;
            if (root.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object)
            {
                target = dataProp;
            }

            var aidRaw = ReadIdString(target, "id") ?? ReadIdString(target, "aid") ?? fallbackAid;
            if (!TryNormalizePositiveAid(aidRaw, out var aid))
            {
                return null;
            }

            var title = NormalizeTitle(ReadString(target, "title"));
            var coverUri = TryNormalizeCoverUri(ReadString(target, "img") ?? ReadString(target, "pic") ?? ReadString(target, "cover"));
            var description = NormalizeDescription(ReadString(target, "desc") ?? ReadString(target, "description"));
            var author = NormalizeAuthor(ReadJijidownAuthor(target));
            var bvid = NormalizeBvId(ReadString(target, "bvid"));

            var metadata = new InvalidFavoriteMetadata
            {
                Aid = aid,
                BvId = bvid,
                Title = title,
                CoverUri = coverUri,
                Author = author,
                Description = description,
                Source = InvalidFavoriteSource.Jijidown,
                ArchiveUri = BuildArchiveUri(aid),
            };

            return metadata.HasRestoredContent ? metadata : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 合并多源候选元数据：以收藏夹原始 intro/bvid/aid 为底，按 Official → BiliPlus → Jijidown → TempCache 顺序补齐缺失字段.
    /// </summary>
    public static InvalidFavoriteMetadata Merge(
        string aid,
        string? bvid,
        string? originalIntro,
        InvalidFavoriteMetadata? official = null,
        InvalidFavoriteMetadata? biliPlus = null,
        InvalidFavoriteMetadata? jijidown = null,
        InvalidFavoriteMetadata? tempCache = null)
    {
        var normalizedAid = TryNormalizePositiveAid(aid, out var parsedAid) ? parsedAid : aid?.Trim() ?? string.Empty;
        var mergedBvId = NormalizeBvId(bvid);
        string? mergedTitle = null;
        Uri? mergedCover = null;
        string? mergedAuthor = null;
        var mergedDescription = NormalizeDescription(originalIntro);
        var primarySource = InvalidFavoriteSource.None;
        var fallbackSource = InvalidFavoriteSource.None;

        ReadOnlySpan<InvalidFavoriteMetadata?> ordered = [official, biliPlus, jijidown, tempCache];
        foreach (var candidate in ordered)
        {
            if (candidate is null)
            {
                continue;
            }

            var candidateTitle = NormalizeTitle(candidate.Title);
            var candidateCover = candidate.CoverUri is not null
                ? TryNormalizeCoverUri(candidate.CoverUri.AbsoluteUri)
                : null;
            var candidateAuthor = NormalizeAuthor(candidate.Author);
            var candidateDescription = NormalizeDescription(candidate.Description);
            var candidateBvId = NormalizeBvId(candidate.BvId);

            var contributedPrimary = false;
            var contributedAny = false;

            if (mergedTitle is null && candidateTitle is not null)
            {
                mergedTitle = candidateTitle;
                contributedPrimary = true;
                contributedAny = true;
            }

            if (mergedCover is null && candidateCover is not null)
            {
                mergedCover = candidateCover;
                contributedPrimary = true;
                contributedAny = true;
            }

            if (mergedAuthor is null && candidateAuthor is not null)
            {
                mergedAuthor = candidateAuthor;
                contributedAny = true;
            }

            if (mergedDescription is null && candidateDescription is not null)
            {
                mergedDescription = candidateDescription;
                contributedAny = true;
            }

            if (mergedBvId is null && candidateBvId is not null)
            {
                mergedBvId = candidateBvId;
                contributedAny = true;
            }

            if (contributedPrimary && primarySource == InvalidFavoriteSource.None && candidate.Source != InvalidFavoriteSource.None)
            {
                primarySource = candidate.Source;
            }
            else if (contributedAny && fallbackSource == InvalidFavoriteSource.None && candidate.Source != InvalidFavoriteSource.None)
            {
                fallbackSource = candidate.Source;
            }
        }

        return new InvalidFavoriteMetadata
        {
            Aid = normalizedAid,
            BvId = mergedBvId,
            Title = mergedTitle,
            CoverUri = mergedCover,
            Author = mergedAuthor,
            Description = mergedDescription,
            Source = primarySource != InvalidFavoriteSource.None ? primarySource : fallbackSource,
            ArchiveUri = BuildArchiveUri(normalizedAid),
        };
    }

    /// <summary>
    /// 格式化供剪贴板复制的完整视频信息文本.
    /// </summary>
    public static string FormatClipboardInfo(
        InvalidFavoriteMetadata metadata,
        string? fallbackTitle = null,
        string? fallbackAuthor = null)
    {
        var sb = new System.Text.StringBuilder();
        var title = !string.IsNullOrWhiteSpace(metadata.Title)
            ? metadata.Title.Trim()
            : (!string.IsNullOrWhiteSpace(fallbackTitle) ? fallbackTitle.Trim() : "已失效视频");
        sb.Append("标题：").AppendLine(title);

        var author = !string.IsNullOrWhiteSpace(metadata.Author)
            ? metadata.Author.Trim()
            : (!string.IsNullOrWhiteSpace(fallbackAuthor) ? fallbackAuthor.Trim() : null);
        if (!string.IsNullOrWhiteSpace(author))
        {
            sb.Append("UP主：").AppendLine(author);
        }

        if (TryNormalizePositiveAid(metadata.Aid, out var aid))
        {
            sb.Append("AV号：av").AppendLine(aid);
        }

        if (!string.IsNullOrWhiteSpace(metadata.BvId))
        {
            sb.Append("BV号：").AppendLine(metadata.BvId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(metadata.Description))
        {
            sb.Append("简介：").AppendLine(metadata.Description.Trim());
        }

        var archiveUri = metadata.ArchiveUri ?? BuildArchiveUri(metadata.Aid);
        if (archiveUri is not null)
        {
            sb.Append("归档链接：").AppendLine(archiveUri.AbsoluteUri);
        }

        return sb.ToString().TrimEnd();
    }

    private static InvalidFavoriteMetadata ParseBiliPlusEntry(JsonElement entry, string aid)
    {
        var title = NormalizeTitle(ReadString(entry, "title"));
        var coverUri = TryNormalizeCoverUri(ReadString(entry, "pic") ?? ReadString(entry, "cover"));
        var description = NormalizeDescription(ReadString(entry, "description") ?? ReadString(entry, "desc"));
        var author = NormalizeAuthor(ReadBiliPlusAuthor(entry));
        var bvid = NormalizeBvId(ReadString(entry, "bvid"));

        return new InvalidFavoriteMetadata
        {
            Aid = aid,
            BvId = bvid,
            Title = title,
            CoverUri = coverUri,
            Author = author,
            Description = description,
            Source = InvalidFavoriteSource.BiliPlus,
            ArchiveUri = BuildArchiveUri(aid),
        };
    }

    private static string? ReadBiliPlusAuthor(JsonElement entry)
    {
        var direct = ReadString(entry, "author");
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        if (entry.TryGetProperty("owner", out var ownerProp) && ownerProp.ValueKind == JsonValueKind.Object)
        {
            return ReadString(ownerProp, "name");
        }

        return null;
    }

    private static string? ReadJijidownAuthor(JsonElement entry)
    {
        if (entry.TryGetProperty("up", out var upProp))
        {
            if (upProp.ValueKind == JsonValueKind.String)
            {
                return upProp.GetString();
            }

            if (upProp.ValueKind == JsonValueKind.Object)
            {
                return ReadString(upProp, "name") ?? ReadString(upProp, "author");
            }
        }

        return ReadString(entry, "author");
    }

    private static bool ShouldUpgradeToHttps(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        return host.Equals("hdslb.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".hdslb.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("biliplus.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".biliplus.com", StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeBvId(string? bvid)
    {
        if (string.IsNullOrWhiteSpace(bvid))
        {
            return null;
        }

        var trimmed = bvid.Trim();
        return trimmed.StartsWith("BV", StringComparison.OrdinalIgnoreCase) ? trimmed : null;
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }

    private static string? ReadIdString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var numeric) && numeric > 0)
        {
            return numeric.ToString(CultureInfo.InvariantCulture);
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString()?.Trim();
        }

        return null;
    }

    private static int ReadInt32(JsonElement element, string propertyName, int defaultValue)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
        {
            return defaultValue;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val))
        {
            return val;
        }

        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return defaultValue;
    }
}
