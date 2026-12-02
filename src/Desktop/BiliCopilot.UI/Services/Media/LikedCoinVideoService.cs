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
/// 所以直接打 B 站 web 接口：
/// <list type="bullet">
/// <item>点赞：<c>GET /x/space/like/video</c></item>
/// <item>投币：<c>GET /x/space/coin/video</c></item>
/// </list>
/// 两者都要 <c>vmid</c> + WBI 签名（wts / w_rid），签名复用直播侧那份 <see cref="BiliWbiSigner"/>。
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
            ["order"] = "pubdate",
        };

        var query = await BiliWbiSigner.SignAsync(parameters, cookie, logger).ConfigureAwait(false);
        var path = isCoin ? "/x/space/coin/video" : "/x/space/like/video";
        var url = $"https://api.bilibili.com{path}?{query}";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
            request.Headers.TryAddWithoutValidation("Referer", "https://space.bilibili.com/");
            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");

            using var response = await HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var (videos, total, hasMore) = Parse(json, isCoin, logger);
            logger?.LogInformation(
                "点赞/投币列表：{Kind} 第 {Page} 页 → {Count} 条（total={Total}，hasMore={More}）",
                isCoin ? "投币" : "点赞",
                page,
                videos.Count,
                total,
                hasMore);
            return (new VideoFavoriteFolderDetail(folder, videos, total), hasMore ? page : null);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "拉取 {Kind} 列表失败", isCoin ? "投币" : "点赞");
            return (new VideoFavoriteFolderDetail(folder, [], 0), null);
        }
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

    private static (List<VideoInformation> Videos, int Total, bool HasMore) Parse(string json, bool isCoin, ILogger? logger)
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
                return (videos, 0, false);
            }

            if (!root.TryGetProperty("data", out var data))
            {
                return (videos, 0, false);
            }

            var total = data.TryGetProperty("count", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0;
            if (!data.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return (videos, total, false);
            }

            foreach (var item in list.EnumerateArray())
            {
                var video = Map(item);
                if (video is not null)
                {
                    videos.Add(video);
                }
            }

            return (videos, total, videos.Count >= PageSize);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "解析 {Kind} 列表失败", isCoin ? "投币" : "点赞");
            return (videos, 0, false);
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
        var publish = ReadLong(item, "pubdate") ?? ReadLong(item, "ctime") ?? ReadLong(item, "pub_time");

        // 点赞列表带 author / author_mid；投币列表可能只带 mid 字段，取不到就用占位.
        var authorName = ReadString(item, "author") ?? ReadString(item, "uname");
        var authorId = ReadString(item, "author_mid") ?? ReadString(item, "mid") ?? "0";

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