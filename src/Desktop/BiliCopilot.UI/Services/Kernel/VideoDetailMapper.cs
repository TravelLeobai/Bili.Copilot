// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Richasy.BiliKernel.Models;
using Richasy.BiliKernel.Models.Appearance;
using Richasy.BiliKernel.Models.Base;
using Richasy.BiliKernel.Models.Media;
using Richasy.BiliKernel.Models.User;

namespace BiliCopilot.UI.Services.Kernel;

/// <summary>
/// 把 Rust BiliKernel（view/detail + archive/relation + player/wbi/v2）的 JSON
/// 映射成与原版 <c>PlayerClient.GetVideoPageDetailWithRestAsync</c> 等价的 <see cref="VideoPlayerView"/>.
/// 映射规则对照原版 <c>VideoPageResponse.ToVideoPlayerView</c> 及各类 ToVideoInformation / ToVideoPart /
/// ToVideoSeason / ToUserCommunityInformation / ToPlayerProgress / ToVideoOperationInformation.
/// </summary>
internal static class VideoDetailMapper
{
    private static readonly Regex HtmlTagRegex = new("<[^>]+>", RegexOptions.Compiled);

    public static VideoPlayerView Map(JsonElement composite, JsonElement? progress, JsonElement? operation)
    {
        var viewEl = composite.GetProperty("view");
        var cid = composite.TryGetProperty("cid", out var cidEl) && cidEl.ValueKind == JsonValueKind.Number ? cidEl.GetInt64() : GetLong(viewEl, "cid", 0);
        var info = MapVideoInformation(viewEl, cid, includeDetailExtensions: true);

        var ownerMid = GetLong(composite, "owner_mid", 0);
        if (ownerMid <= 0)
        {
            ownerMid = GetLong(viewEl, "publisher_mid", 0);
        }

        var ownerFollowing = composite.TryGetProperty("owner_following", out var ofEl) && ofEl.ValueKind == JsonValueKind.True;
        var ownerCommunity = new UserCommunityInformation(
            ownerMid.ToString(CultureInfo.InvariantCulture),
            relation: ownerFollowing ? UserRelationStatus.Following : UserRelationStatus.Unfollow);

        var parts = MapParts(viewEl);

        List<VideoSeason>? seasons = null;
        if (viewEl.TryGetProperty("ugc_season", out var seasonEl) && seasonEl.ValueKind == JsonValueKind.Object && seasonEl.TryGetProperty("sections", out var sectionsEl) && sectionsEl.ValueKind == JsonValueKind.Array)
        {
            seasons = [];
            foreach (var sec in sectionsEl.EnumerateArray())
            {
                var secId = GetLong(sec, "id", 0).ToString(CultureInfo.InvariantCulture);
                var secTitle = GetStr(sec, "title");
                var episodes = new List<VideoInformation>();
                if (sec.TryGetProperty("episodes", out var epsEl) && epsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ep in epsEl.EnumerateArray())
                    {
                        episodes.Add(MapEpisode(ep));
                    }
                }

                seasons.Add(new VideoSeason(secId, secTitle, episodes));
            }
        }

        List<VideoInformation>? recommends = null;
        if (composite.TryGetProperty("related", out var relEl) && relEl.ValueKind == JsonValueKind.Array)
        {
            recommends = [];
            foreach (var r in relEl.EnumerateArray())
            {
                recommends.Add(MapVideoInformation(r, GetLong(r, "cid", 0), includeDetailExtensions: false, isRelated: true));
            }
        }

        List<BiliTag>? tags = null;
        if (composite.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
        {
            tags = [];
            foreach (var t in tagsEl.EnumerateArray())
            {
                var id = t.TryGetProperty("tag_id", out var idEl) && idEl.ValueKind == JsonValueKind.Number
                    ? idEl.GetInt64().ToString(CultureInfo.InvariantCulture)
                    : GetStr(t, "tag_id");
                var name = GetStr(t, "tag_name");
                tags.Add(new BiliTag(id, name));
            }
        }

        var isSteinGate = composite.TryGetProperty("is_stein_gate", out var sgEl) && sgEl.ValueKind == JsonValueKind.True;
        var aspectRatio = ResolveAspectRatio(viewEl);

        PlayerProgress? playerProgress = null;
        if (progress is { } pr && pr.ValueKind == JsonValueKind.Object)
        {
            var statusText = GetStr(pr, "status");
            var status = statusText switch
            {
                "finished" => PlayerProgressStatus.Finish,
                "in_progress" => PlayerProgressStatus.Playing,
                _ => PlayerProgressStatus.NotStarted,
            };
            var progressValue = status == PlayerProgressStatus.Playing ? GetLong(pr, "progress_ms", 0) : 0;
            var progressCid = GetLong(pr, "cid", 0).ToString(CultureInfo.InvariantCulture);
            playerProgress = new PlayerProgress(progressValue, status, progressCid);
        }

        VideoOperationInformation? operationInfo = null;
        if (operation is { } op && op.ValueKind == JsonValueKind.Object)
        {
            var aid = GetLong(viewEl, "aid", 0).ToString(CultureInfo.InvariantCulture);
            operationInfo = new VideoOperationInformation(
                aid,
                op.TryGetProperty("liked", out var l) && l.ValueKind == JsonValueKind.True,
                op.TryGetProperty("coined", out var c) && c.ValueKind == JsonValueKind.True,
                op.TryGetProperty("favorited", out var f) && f.ValueKind == JsonValueKind.True,
                op.TryGetProperty("followed", out var fo) && (fo.ValueKind == JsonValueKind.True || fo.ValueKind == JsonValueKind.False) ? fo.GetBoolean() : null);
        }

        return new VideoPlayerView(
            info,
            ownerCommunity,
            parts,
            seasons,
            recommends,
            tags,
            playerProgress,
            null,
            operationInfo,
            aspectRatio,
            isSteinGate);
    }

    public static List<VideoPart>? MapParts(JsonElement viewEl)
    {
        List<VideoPart>? parts = null;
        if (viewEl.TryGetProperty("pages", out var pagesEl) && pagesEl.ValueKind == JsonValueKind.Array)
        {
            // 旧视频 pages[] 没有 first_frame，回退到主封面，避免分集卡片出现空白封面.
            var fallbackCover = ToImage(GetStr(viewEl, "cover"));
            parts = [];
            foreach (var p in pagesEl.EnumerateArray())
            {
                var pageCid = GetLong(p, "cid", 0);
                var partTitle = GetStr(p, "part");
                var pageIndex = (int)GetLong(p, "page", 0);
                var pageDuration = (int)GetLong(p, "duration", 0);
                var partCover = ToImage(GetStr(p, "first_frame")) ?? fallbackCover;
                parts.Add(new VideoPart(new MediaIdentifier(pageCid.ToString(CultureInfo.InvariantCulture), partTitle, partCover), pageIndex, pageDuration));
            }
        }

        return parts;
    }

    private static VideoInformation MapVideoInformation(JsonElement el, long cid, bool includeDetailExtensions, bool isRelated = false)
    {
        var aid = GetLong(el, "aid", 0).ToString(CultureInfo.InvariantCulture);
        var title = GetStr(el, "title");
        var bvid = GetStr(el, "bvid");
        var cover = GetStr(el, "cover");
        var description = GetStr(el, "description");
        var duration = GetLong(el, "duration", 0);
        var publishTime = GetLong(el, "publish_time", 0);
        var publisherMid = GetLong(el, "publisher_mid", 0).ToString(CultureInfo.InvariantCulture);
        var publisherName = GetStr(el, "publisher_name");
        var publisherAvatar = GetStr(el, "publisher_avatar");

        BiliImage? coverImage = ToImage(cover);
        BiliImage? avatarImage = ToImage(publisherAvatar);
        var publisher = new PublisherProfile
        {
            User = new UserProfile(publisherMid, publisherName, avatarImage),
            Role = "Publisher",
        };

        VideoCommunityInformation? community = null;
        if (el.TryGetProperty("community", out var comm) && comm.ValueKind == JsonValueKind.Object)
        {
            community = new VideoCommunityInformation(
                aid,
                GetDouble(comm, "play"),
                GetDouble(comm, "danmaku"),
                GetDouble(comm, "like"),
                GetDouble(comm, "favorite"),
                GetDouble(comm, "coin"),
                GetDouble(comm, "reply"),
                GetDouble(comm, "share"),
                null);
        }

        var publish = publishTime > 0 ? DateTimeOffset.FromUnixTimeSeconds(publishTime).ToLocalTime() : (DateTimeOffset?)null;
        var info = new VideoInformation(
            new MediaIdentifier(aid, title, coverImage),
            publisher,
            duration,
            bvid,
            publish,
            null,
            community);

        if (includeDetailExtensions)
        {
            info.AddExtensionIfNotNull(VideoExtensionDataId.Description, description);
            info.AddExtensionIfNotNull("MediaType", MediaType.Video);
            info.AddExtensionIfNotNull(VideoExtensionDataId.Cid, cid);
        }
        else if (isRelated)
        {
            // 对齐原版 VideoPageRelated.ToVideoInformation：MediaType / Description / Cid / TagId / TagName.
            info.AddExtensionIfNotNull("MediaType", MediaType.Video);
            info.AddExtensionIfNotNull(VideoExtensionDataId.Description, description);
            info.AddExtensionIfNotNull(VideoExtensionDataId.Cid, GetLong(el, "cid", 0));
            info.AddExtensionIfNotNull(VideoExtensionDataId.TagId, (int)GetLong(el, "tid", 0));
            info.AddExtensionIfNotNull(VideoExtensionDataId.TagName, GetStr(el, "tname"));
        }

        return info;
    }

    private static VideoInformation MapEpisode(JsonElement ep)
    {
        var aid = GetLong(ep, "aid", 0);
        var aidText = aid.ToString(CultureInfo.InvariantCulture);
        var cid = GetLong(ep, "cid", 0);
        var title = HtmlTagRegex.Replace(GetStr(ep, "title"), string.Empty);
        var duration = GetLong(ep, "duration", 0);
        var pic = GetStr(ep, "pic");
        var description = GetStr(ep, "description");
        var publishTime = GetLong(ep, "publish_time", 0);

        double? play = null, like = null, danmaku = null, favorite = null, coin = null, reply = null, share = null;
        if (ep.TryGetProperty("community", out var comm) && comm.ValueKind == JsonValueKind.Object)
        {
            play = GetDouble(comm, "play");
            like = GetDouble(comm, "like");
            danmaku = GetDouble(comm, "danmaku");
            favorite = GetDouble(comm, "favorite");
            coin = GetDouble(comm, "coin");
            reply = GetDouble(comm, "reply");
            share = GetDouble(comm, "share");
        }

        var community = new VideoCommunityInformation(aidText, play, danmaku, like, favorite, coin, reply, share, null);
        var publish = publishTime > 0 ? DateTimeOffset.FromUnixTimeSeconds(publishTime).ToLocalTime() : (DateTimeOffset?)null;
        var info = new VideoInformation(
            new MediaIdentifier(aidText, title, ToImage(pic)),
            null!,
            duration,
            null,
            publish,
            null,
            community);
        info.AddExtensionIfNotNull(VideoExtensionDataId.Cid, cid);
        info.AddExtensionIfNotNull("MediaType", MediaType.Video);
        info.AddExtensionIfNotNull(VideoExtensionDataId.Description, description);
        return info;
    }

    private static MediaAspectRatio ResolveAspectRatio(JsonElement viewEl)
    {
        if (viewEl.TryGetProperty("dimension", out var dim) && dim.ValueKind == JsonValueKind.Object)
        {
            var w = (int)GetLong(dim, "width", 0);
            var h = (int)GetLong(dim, "height", 0);
            if (w > 0 && h > 0)
            {
                return new MediaAspectRatio(w, h);
            }
        }

        return default;
    }

    private static BiliImage? ToImage(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (url.StartsWith("//", StringComparison.Ordinal))
        {
            url = "https:" + url;
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? new BiliImage(uri) : null;
    }

    private static string GetStr(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static long GetLong(JsonElement el, string name, long fallback)
    {
        if (!el.TryGetProperty(name, out var v))
        {
            return fallback;
        }

        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
        {
            return n;
        }

        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return fallback;
    }

    private static double? GetDouble(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}
