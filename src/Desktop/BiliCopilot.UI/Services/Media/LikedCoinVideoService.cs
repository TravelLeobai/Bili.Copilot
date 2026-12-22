// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Text.Json;
using BiliCopilot.UI.Services.Live;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Models.Appearance;
using Richasy.BiliKernel.Models.Media;
using Richasy.BiliKernel.Models.User;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 「点赞过的视频」与「投币过的视频」列表.
/// <para>
/// BiliKernel 只封装了收藏夹（<c>/x/v3/fav/resource/list</c>），没有这两个列表，
/// 所以直接打 B 站接口：
/// <list type="bullet">
/// <item>点赞：APP <c>GET /x/v2/space/likearc</c>（web <c>/x/space/like/video</c> 仅兜底）</item>
/// <item>投币：APP <c>GET /x/v2/space/coinarc</c>（web <c>/x/space/coin/video</c> 仅兜底）</item>
/// </list>
/// APP 接口带 <c>count / item / has_next</c>，可以按 <c>pn</c> 翻页覆盖完整历史（web 接口只会返回最近 20 条）。
/// 返回结果按收藏夹的 DTO 组装，页面上的视频卡片因此能和收藏夹共用同一套模板。
/// </para>
/// </summary>
internal static class LikedCoinVideoService
{
    /// <summary>
    /// 点赞过的视频的合成收藏夹 Id.
    /// </summary>
    public const string LikedFolderId = "like";

    /// <summary>
    /// 投币过的视频的合成收藏夹 Id.
    /// </summary>
    public const string CoinFolderId = "coin";

    private const int PageSize = 20;

    private static readonly HttpClient HttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    /// <summary>
    /// 判断是不是这两个合成分区.
    /// </summary>
    /// <param name="folderId">收藏夹 Id.</param>
    /// <returns>是否合成分区.</returns>
    public static bool IsSyntheticFolder(string? folderId)
        => folderId is not null && (folderId == LikedFolderId || folderId == CoinFolderId);

    /// <summary>
    /// 造一个合成收藏夹（侧栏条目用）.
    /// </summary>
    /// <param name="folderId">合成 Id.</param>
    /// <returns>收藏夹对象.</returns>
    public static VideoFavoriteFolder CreateFolder(string folderId)
    {
        var title = folderId == CoinFolderId ? "投币过的视频" : "点赞过的视频";
        return new VideoFavoriteFolder(folderId, title, null, null, string.Empty, 0);
    }

    /// <summary>
    /// 拉一页列表.
    /// </summary>
    /// <param name="folderId">合成 Id（like / coin）.</param>
    /// <param name="pageNumber">从 0 开始的页码.</param>
    /// <param name="cookie">B 站 Cookie 字符串.</param>
    /// <param name="logger">日志.</param>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>收藏夹详情（可直接喂给页面）+ 是否还有下一页.</returns>
    public static async Task<(VideoFavoriteFolderDetail Detail, int? NextPageNumber)> GetAsync(
        string folderId,
        int pageNumber,
        string cookie,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var mid = ExtractUserId(cookie);
        var page = Math.Max(0, pageNumber) + 1;
        var isCoin = folderId == CoinFolderId;
        var folder = CreateFolder(folderId);

        if (string.IsNullOrEmpty(mid))
        {
            logger?.LogWarning("点赞/投币列表：Cookie 里没有 DedeUserID，无法请求");
            return (new VideoFavoriteFolderDetail(folder, [], 0), null);
        }

        var parameters = new Dictionary<string, string>
        {
            ["vmid"] = mid,
            ["pn"] = page.ToString(CultureInfo.InvariantCulture),
            ["ps"] = PageSize.ToString(CultureInfo.InvariantCulture),
        };

        // 社区实现里，web 接口 /x/space/like/video 与 /x/space/coin/video 的 pn/ps
        // 实际上只会返回最近 20 条，不能翻页；APP 的 likearc / coinarc 才带
        // count + item + has_next，可以一页页翻出完整历史（第三方客户端如 LiLite 也走这条）。
        var appPath = isCoin ? "/x/v2/space/coinarc" : "/x/v2/space/likearc";

        try
        {
            var (videos, total, hasNext, code) = await RequestAppAsync(appPath, parameters, cookie, isCoin, logger, cancellationToken)
                .ConfigureAwait(false);

            if (code == 0)
            {
                logger?.LogInformation(
                    "点赞/投币列表：{Kind} 第 {Page} 页 → {Count} 条（total={Total}，hasNext={HasNext}）",
                    isCoin ? "投币" : "点赞",
                    page,
                    videos.Count,
                    total,
                    hasNext);
                var next = hasNext && videos.Count > 0 ? page : (int?)null;
                return (new VideoFavoriteFolderDetail(folder, videos, total), next);
            }

            logger?.LogWarning(
                "{Kind} 列表 APP 接口返回 code={Code}，回退 web 接口（仅最近 20 条）",
                isCoin ? "投币" : "点赞",
                code);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "{Kind} 列表 APP 接口失败，回退 web 接口（仅最近 20 条）", isCoin ? "投币" : "点赞");
        }

        // 老 web 接口只给「最近的一批」，仅作为 APP 接口不可用时的兜底；
        // 永远不返回下一页，否则加载更多会把同一批数据再追加一遍。
        var webPath = isCoin ? "/x/space/coin/video" : "/x/space/like/video";
        try
        {
            var (videos, total, code) = await RequestAsync(webPath, parameters, cookie, isCoin, logger, cancellationToken)
                .ConfigureAwait(false);

            if (code is -352 or -412 or 412)
            {
                logger?.LogWarning("{Kind} 列表被风控（code={Code}），改用 WBI 签名重试", isCoin ? "投币" : "点赞", code);
                var signed = await BiliWbiSigner.SignAsync(parameters, cookie, logger).ConfigureAwait(false);
                var signedQuery = ParseQuery(signed);
                (videos, total, code) = await RequestAsync(webPath, signedQuery, cookie, isCoin, logger, cancellationToken)
                    .ConfigureAwait(false);
            }

            logger?.LogInformation(
                "点赞/投币列表：{Kind} 第 {Page} 页 → {Count} 条（total={Total}，web 兜底）",
                isCoin ? "投币" : "点赞",
                page,
                videos.Count,
                total);

            return (new VideoFavoriteFolderDetail(folder, videos, total), null);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "拉取 {Kind} 列表失败", isCoin ? "投币" : "点赞");
            return (new VideoFavoriteFolderDetail(folder, [], 0), null);
        }
    }

    private static async Task<(List<VideoInformation> Videos, int Total, int Code)> RequestAsync(
        string path,
        IDictionary<string, string> parameters,
        string cookie,
        bool isCoin,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var query = string.Join(
            '&',
            parameters.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
        var url = $"https://api.bilibili.com{path}?{query}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.TryAddWithoutValidation("Referer", "https://space.bilibili.com/");
        request.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");

        using var response = await HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return Parse(json, isCoin, logger);
    }

    private static async Task<(List<VideoInformation> Videos, int Total, bool HasNext, int Code)> RequestAppAsync(
        string path,
        IDictionary<string, string> parameters,
        string cookie,
        bool isCoin,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var query = string.Join(
            '&',
            parameters.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
        var url = $"https://app.bilibili.com{path}?{query}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.TryAddWithoutValidation("Referer", "https://space.bilibili.com/");
        request.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 BiliDroid/7.70.0 (bbcallen@gmail.com) os/android");

        using var response = await HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseApp(json, parameters, isCoin, logger);
    }

    private static (List<VideoInformation> Videos, int Total, bool HasNext, int Code) ParseApp(
        string json,
        IDictionary<string, string> parameters,
        bool isCoin,
        ILogger? logger)
    {
        var videos = new List<VideoInformation>();
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("code", out var code) || code.GetInt32() != 0)
            {
                var value = code.GetInt32();
                var message = root.TryGetProperty("message", out var m) ? m.GetString() : "unknown";
                logger?.LogWarning("{Kind} APP 接口返回 {Code}：{Message}", isCoin ? "投币" : "点赞", value, message);
                return (videos, 0, false, value);
            }

            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                return (videos, 0, false, 0);
            }

            if (!data.TryGetProperty("item", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return (videos, 0, false, 0);
            }

            var total = data.TryGetProperty("count", out var count) && count.ValueKind == JsonValueKind.Number
                ? count.GetInt32()
                : list.GetArrayLength();
            var page = parameters.TryGetValue("pn", out var pageText) && int.TryParse(pageText, out var parsedPage) ? parsedPage : 1;
            var hasNext = data.TryGetProperty("has_next", out var nextNode) && nextNode.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? nextNode.GetBoolean()
                : page * PageSize < total;

            foreach (var item in list.EnumerateArray())
            {
                var video = MapApp(item, logger, isCoin);
                if (video is not null)
                {
                    videos.Add(video);
                }
            }

            return (videos, total, hasNext, 0);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "解析 {Kind} APP 列表失败", isCoin ? "投币" : "点赞");
            return (videos, 0, false, -1);
        }
    }

    private static VideoInformation? MapApp(JsonElement item, ILogger? logger, bool isCoin)
    {
        // APP 的 likearc/coinarc 列表项：param 是 aid，bvid/标题/封面/作者/时长齐全；
        // 番剧/课程等非 UGC 视频没有可用的 aid，跳过，避免放进视频收藏后点开失败.
        if (item.TryGetProperty("is_pgc", out var pgc) && pgc.ValueKind == JsonValueKind.True)
        {
            return null;
        }

        var aid = ReadLong(item, "aid") ?? ReadLong(item, "param") ?? 0;
        var bvid = ReadString(item, "bvid");
        var title = ReadString(item, "title");
        if (aid <= 0 && string.IsNullOrEmpty(bvid))
        {
            return null;
        }

        var cover = ReadString(item, "cover") ?? ReadString(item, "pic");
        var duration = ReadLong(item, "duration");
        var publish = ReadLong(item, "ctime") ?? ReadLong(item, "pubdate") ?? ReadLong(item, "publish_time");
        var authorName = ReadString(item, "author") ?? ReadString(item, "uname") ?? string.Empty;
        var authorId = ReadString(item, "mid") ?? ReadString(item, "author_mid") ?? "0";

        var identifier = new MediaIdentifier(
            aid > 0 ? aid.ToString(CultureInfo.InvariantCulture) : bvid!,
            title,
            string.IsNullOrWhiteSpace(cover) ? null : new BiliImage(new Uri(NormalizeCover(cover))));
        var publisher = new PublisherProfile(new UserProfile(authorId, authorName, null));
        var publishTime = publish is { } seconds && seconds > 0
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : (DateTimeOffset?)null;
        return new VideoInformation(identifier, publisher, duration, bvid, publishTime);
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>();
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = pair.IndexOf('=', StringComparison.Ordinal);
            if (index <= 0)
            {
                continue;
            }

            result[Uri.UnescapeDataString(pair[..index])] = Uri.UnescapeDataString(pair[(index + 1)..]);
        }

        return result;
    }

    /// <summary>
    /// 从 Cookie 里取当前用户 mid（DedeUserID）.
    /// </summary>
    /// <param name="cookie">Cookie 字符串.</param>
    /// <returns>mid；取不到返回空.</returns>
    public static string ExtractUserId(string cookie)
    {
        if (string.IsNullOrWhiteSpace(cookie))
        {
            return string.Empty;
        }

        foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var index = part.IndexOf('=', StringComparison.Ordinal);
            if (index <= 0)
            {
                continue;
            }

            if (part[..index].Equals("DedeUserID", StringComparison.OrdinalIgnoreCase))
            {
                return part[(index + 1)..];
            }
        }

        return string.Empty;
    }

    private static (List<VideoInformation> Videos, int Total, int Code) Parse(string json, bool isCoin, ILogger? logger)
    {
        var videos = new List<VideoInformation>();
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("code", out var code) || code.GetInt32() != 0)
            {
                var message = root.TryGetProperty("message", out var m) ? m.GetString() : "unknown";
                logger?.LogWarning("{Kind} 接口返回 {Code}：{Message}", isCoin ? "投币" : "点赞", code.GetInt32(), message);
                return (videos, 0, code.GetInt32());
            }

            if (!root.TryGetProperty("data", out var data))
            {
                return (videos, 0, 0);
            }

            // 两个接口的 data 形状不一样：
            //   点赞  data = { count, list: [...] }（外层是对象，带 total）
            //   投币  data = [ {...}, ... ]      （data 本身就是数组）
            // 直接用 data.TryGetProperty 会抛 InvalidOperationException（实测 11:07 那次）。
            JsonElement list;
            var total = 0;
            if (data.ValueKind == JsonValueKind.Array)
            {
                list = data;
                total = data.GetArrayLength();
            }
            else if (data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("list", out var array)
                && array.ValueKind == JsonValueKind.Array)
            {
                list = array;
                if (data.TryGetProperty("count", out var count) && count.ValueKind == JsonValueKind.Number)
                {
                    total = count.GetInt32();
                }
            }
            else
            {
                return (videos, 0, 0);
            }

            foreach (var item in list.EnumerateArray())
            {
                var video = Map(item);
                if (video is not null)
                {
                    videos.Add(video);
                }
            }

            return (videos, total, 0);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "解析 {Kind} 列表失败", isCoin ? "投币" : "点赞");
            return (videos, 0, -1);
        }
    }

    private static VideoInformation? Map(JsonElement item)
    {
        var aid = ReadLong(item, "aid") ?? ReadLong(item, "id") ?? 0;
        var bvid = ReadString(item, "bvid");
        var title = ReadString(item, "title") ?? ReadString(item, "name");
        if (aid <= 0 && string.IsNullOrEmpty(bvid) && string.IsNullOrEmpty(title))
        {
            return null;
        }

        var cover = ReadString(item, "pic") ?? ReadString(item, "cover") ?? ReadString(item, "cover_url");
        var duration = ReadLong(item, "duration");

        // 时间字段两边不一样：点赞列表是 pubdate（稿件发布时间），投币列表是 time（投币时间）。
        // 这两个字段名来自 RSSHub 的 bilibili/like.ts 与 coin.ts，实测可用.
        var publish = ReadLong(item, "pubdate") ?? ReadLong(item, "time") ?? ReadLong(item, "ctime");

        // 作者是嵌套对象 owner{ mid, name, face }，不是扁平字段.
        var authorName = ReadString(item, "author") ?? ReadString(item, "uname");
        var authorId = ReadString(item, "author_mid") ?? "0";
        if (item.TryGetProperty("owner", out var owner) && owner.ValueKind == JsonValueKind.Object)
        {
            authorName ??= ReadString(owner, "name");
            authorId = ReadString(owner, "mid") ?? authorId;
        }

        var identifier = new MediaIdentifier(
            aid > 0 ? aid.ToString(CultureInfo.InvariantCulture) : bvid ?? Guid.NewGuid().ToString("N"),
            title,
            string.IsNullOrWhiteSpace(cover) ? null : new BiliImage(new Uri(NormalizeCover(cover))));

        var publisher = new PublisherProfile(new UserProfile(authorId, authorName, null));
        var publishTime = publish is { } seconds && seconds > 0
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : (DateTimeOffset?)null;

        return new VideoInformation(identifier, publisher, duration, bvid, publishTime);
    }

    /// <summary>
    /// B 站封面常以 <c>//i0.hdslb.com/...</c> 形式返回，补上协议头.
    /// </summary>
    private static string NormalizeCover(string cover)
        => cover.StartsWith("//", StringComparison.Ordinal) ? "https:" + cover : cover;

    private static string? ReadString(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            _ => null,
        };
    }

    private static long? ReadLong(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt64(out var number) ? number : null,
            JsonValueKind.String => long.TryParse(value.GetString(), out var parsed) ? parsed : null,
            _ => null,
        };
    }
}