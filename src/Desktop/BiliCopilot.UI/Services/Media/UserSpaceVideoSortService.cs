// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Text.Json;
using BiliCopilot.UI.Services.Live;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Models;
using Richasy.BiliKernel.Models.Appearance;
using Richasy.BiliKernel.Models.Media;
using Richasy.BiliKernel.Models.Moment;
using Richasy.BiliKernel.Models.User;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 用户空间「视频」页的按热度排序.
/// <para>
/// 时间排序沿用原来的 DynVideoPersonal gRPC feed；热度排序参考 biliuwp-lite 的
/// <c>/x/space/wbi/arc/search</c>，取 <c>order=click</c> 的 WBI 签名分页结果，
/// 再组装成当前用户空间视频卡片使用的 <see cref="MomentInformation"/>（内嵌 VideoInformation）.
/// </para>
/// </summary>
internal static class UserSpaceVideoSortService
{
    private const int PageSize = 30;

    private static readonly HttpClient HttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    /// <summary>
    /// 拉取一页按播放量排序的空间视频.
    /// </summary>
    /// <param name="mid">目标用户 mid.</param>
    /// <param name="pageIndex">从 0 开始的页码.</param>
    /// <param name="cookie">Cookie.</param>
    /// <param name="logger">日志.</param>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>视频列表、下一页页码（0 基）以及是否还有更多.</returns>
    public static async Task<(IReadOnlyList<MomentInformation> Moments, int NextPage, bool HasMore)> GetHotAsync(
        string mid,
        int pageIndex,
        string cookie,
        ILogger? logger,
        CancellationToken cancellationToken = default)
    {
        var safePage = Math.Max(0, pageIndex);
        var page = safePage + 1;
        var buvid3 = await BiliWbiSigner.GetBuvid3Async(cookie, logger).ConfigureAwait(false);
        var requestCookie = !string.IsNullOrEmpty(buvid3) && !cookie.Contains("buvid3=", StringComparison.OrdinalIgnoreCase)
            ? cookie + "; buvid3=" + buvid3
            : cookie;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var parameters = new Dictionary<string, string>
            {
                ["mid"] = mid,
                ["pn"] = page.ToString(CultureInfo.InvariantCulture),
                ["ps"] = PageSize.ToString(CultureInfo.InvariantCulture),
                ["order"] = "click",
                ["tid"] = "0",
                ["keyword"] = string.Empty,
            };
            var query = await BiliWbiSigner.SignAsync(parameters, requestCookie, logger).ConfigureAwait(false);
            var url = $"https://api.bilibili.com/x/space/wbi/arc/search?{query}";

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Cookie", requestCookie);
            request.Headers.TryAddWithoutValidation("Referer", $"https://space.bilibili.com/{mid}");
            request.Headers.TryAddWithoutValidation("Origin", "https://space.bilibili.com");
            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");

            try
            {
                using var response = await HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var (moments, count, code) = Parse(json, mid, logger);
                if (code is -352 or -412 or 412 && attempt == 0)
                {
                    logger?.LogWarning("空间视频热度排序被风控（code={Code}），重试一次", code);
                    await Task.Delay(450, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (code != 0)
                {
                    logger?.LogWarning("空间视频热度排序接口返回 {Code}", code);
                    return ([], safePage, false);
                }

                if (moments.Count > 0)
                {
                    await EnrichCommunityAsync(moments, requestCookie, logger, cancellationToken).ConfigureAwait(false);
                }

                var hasMore = moments.Count > 0 && page * PageSize < count;
                logger?.LogInformation(
                    "空间视频热度排序：mid={Mid} 第 {Page} 页 → {Count} 条（total={Total}，more={More}）",
                    mid,
                    page,
                    moments.Count,
                    count,
                    hasMore);
                return (moments, hasMore ? page : safePage, hasMore);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "空间视频热度排序请求失败（第 {Attempt} 次）", attempt + 1);
                if (attempt == 0)
                {
                    await Task.Delay(450, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return ([], safePage, false);
            }
        }

        return ([], safePage, false);
    }

    private static (List<MomentInformation> Moments, int Count, int Code) Parse(
        string json,
        string fallbackMid,
        ILogger? logger)
    {
        var moments = new List<MomentInformation>();
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("code", out var codeNode) || codeNode.GetInt32() != 0)
            {
                var code = codeNode.ValueKind == JsonValueKind.Number ? codeNode.GetInt32() : -1;
                var message = root.TryGetProperty("message", out var messageNode) ? messageNode.GetString() : string.Empty;
                logger?.LogWarning("空间视频热度排序解析失败：code={Code} message={Message}", code, message);
                return (moments, 0, code);
            }

            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                return (moments, 0, 0);
            }

            var count = 0;
            if (data.TryGetProperty("page", out var pageNode) && pageNode.ValueKind == JsonValueKind.Object
                && pageNode.TryGetProperty("count", out var countNode) && countNode.ValueKind == JsonValueKind.Number)
            {
                count = countNode.GetInt32();
            }

            if (!data.TryGetProperty("list", out var listNode) || listNode.ValueKind != JsonValueKind.Object
                || !listNode.TryGetProperty("vlist", out var vlist) || vlist.ValueKind != JsonValueKind.Array)
            {
                return (moments, count, 0);
            }

            foreach (var item in vlist.EnumerateArray())
            {
                var moment = Map(item, fallbackMid);
                if (moment is not null)
                {
                    moments.Add(moment);
                }
            }

            return (moments, count, 0);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "解析空间视频热度排序失败");
            return (moments, 0, -1);
        }
    }

    private static MomentInformation? Map(JsonElement item, string fallbackMid)
    {
        var aid = ReadLong(item, "aid") ?? 0;
        var bvid = ReadString(item, "bvid");
        var title = ReadString(item, "title");
        if (aid <= 0 && string.IsNullOrEmpty(bvid))
        {
            return null;
        }

        var cover = ReadString(item, "pic") ?? ReadString(item, "cover");
        var author = ReadString(item, "author") ?? string.Empty;
        var authorId = ReadString(item, "mid") ?? fallbackMid;
        var created = ReadLong(item, "created") ?? ReadLong(item, "pubdate") ?? 0;
        var duration = ParseDuration(ReadString(item, "length") ?? ReadString(item, "duration"));
        var play = ReadLong(item, "play") ?? ReadNestedLong(item, "stat", "view");
        var danmaku = ReadLong(item, "danmaku") ?? ReadLong(item, "video_review") ?? ReadNestedLong(item, "stat", "danmaku");
        var like = ReadLong(item, "like") ?? ReadNestedLong(item, "stat", "like");
        var favorite = ReadLong(item, "favorite") ?? ReadNestedLong(item, "stat", "favorite");
        var coin = ReadLong(item, "coin") ?? ReadNestedLong(item, "stat", "coin");
        var share = ReadLong(item, "share") ?? ReadNestedLong(item, "stat", "share");
        var comment = ReadLong(item, "comment") ?? ReadNestedLong(item, "stat", "reply");
        var publishTime = created > 0 ? DateTimeOffset.FromUnixTimeSeconds(created) : (DateTimeOffset?)null;

        var user = new UserProfile(authorId, author, null);
        var publisher = new PublisherProfile(user);
        var identifier = new MediaIdentifier(
            aid > 0 ? aid.ToString(CultureInfo.InvariantCulture) : bvid!,
            title,
            string.IsNullOrWhiteSpace(cover) ? null : new BiliImage(new Uri(NormalizeCover(cover))));
        var community = new VideoCommunityInformation(
            aid > 0 ? aid.ToString(CultureInfo.InvariantCulture) : bvid!,
            play,
            danmaku,
            like,
            favorite,
            coin,
            comment,
            share,
            null);
        var video = new VideoInformation(identifier, publisher, duration, bvid, publishTime, null, community);
        var id = aid > 0 ? aid.ToString(CultureInfo.InvariantCulture) : bvid!;
        return new MomentInformation(
            $"space-video-{id}",
            user,
            publishTime?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            new MomentCommunityInformation(id, like, comment, false),
            CommentTargetType.Video,
            id,
            MomentItemType.Video,
            video);
    }

    private static string NormalizeCover(string cover)
        => cover.StartsWith("//", StringComparison.Ordinal) ? "https:" + cover : cover;

    private static long? ParseDuration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
        {
            return seconds;
        }

        var total = 0L;
        foreach (var part in text.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                return null;
            }

            total = (total * 60) + value;
        }

        return total;
    }

    private static async Task EnrichCommunityAsync(
        List<MomentInformation> moments,
        string cookie,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var targets = moments
            .Select(moment => (Moment: moment, Video: moment.Data as VideoInformation))
            .Where(pair => pair.Video?.CommunityInformation is not null
                && (pair.Video.CommunityInformation.LikeCount is null || pair.Moment.CommunityInformation?.LikeCount is null))
            .ToList();
        if (targets.Count == 0)
        {
            return;
        }

        using var gate = new SemaphoreSlim(3, 3);
        var tasks = targets.Select(async pair =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var video = pair.Video!;
                var id = video.Identifier.Id;
                var query = long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                    ? $"aid={Uri.EscapeDataString(id)}"
                    : $"bvid={Uri.EscapeDataString(video.BvId ?? id)}";
                using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.bilibili.com/x/web-interface/view?{query}");
                if (!string.IsNullOrEmpty(cookie))
                {
                    request.Headers.TryAddWithoutValidation("Cookie", cookie);
                }

                request.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
                request.Headers.TryAddWithoutValidation(
                    "User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                using var response = await HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return;
                }

                var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var document = JsonDocument.Parse(json);
                if (!document.RootElement.TryGetProperty("data", out var data)
                    || !data.TryGetProperty("stat", out var stat))
                {
                    return;
                }

                var community = video.CommunityInformation;
                if (community is null)
                {
                    return;
                }

                community.PlayCount = ReadLong(stat, "view") ?? community.PlayCount;
                community.DanmakuCount = ReadLong(stat, "danmaku") ?? community.DanmakuCount;
                community.LikeCount = ReadLong(stat, "like") ?? community.LikeCount;
                community.FavoriteCount = ReadLong(stat, "favorite") ?? community.FavoriteCount;
                community.CoinCount = ReadLong(stat, "coin") ?? community.CoinCount;
                community.CommentCount = ReadLong(stat, "reply") ?? community.CommentCount;

                // MomentItemViewModel 读取的是 Moment.CommunityInformation.LikeCount，
                // 只写 Video.CommunityInformation 会导致卡片点赞量一直显示 0.
                if (pair.Moment.CommunityInformation is not null && community.LikeCount.HasValue)
                {
                    pair.Moment.CommunityInformation.LikeCount = (long)Math.Round(community.LikeCount.Value);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "补齐空间热度视频统计失败");
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static long? ReadNestedLong(JsonElement item, string parent, string name)
    {
        if (!item.TryGetProperty(parent, out var nested) || nested.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return ReadLong(nested, name);
    }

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
            JsonValueKind.String => long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null,
            _ => null,
        };
    }
}
