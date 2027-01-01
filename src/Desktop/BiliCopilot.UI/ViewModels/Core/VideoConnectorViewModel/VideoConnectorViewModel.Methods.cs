// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using Humanizer;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Models.Media;

namespace BiliCopilot.UI.ViewModels.Core;

public sealed partial class VideoConnectorViewModel
{
    private static readonly HttpClient RelationClient = CreateRelationClient();

    private static HttpClient CreateRelationClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
        };
        var client = new HttpClient(Services.Http3Experiment.WrapHandler(handler))
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
        Services.Http3Experiment.ApplyClientDefaults(client);
        return client;
    }

    private static readonly ConcurrentDictionary<string, long> FansCache = new(StringComparer.Ordinal);

    private async Task LoadUpFansAsync(string upId)
    {
        if (FansCache.TryGetValue(upId, out var cached))
        {
            if (_view?.Information.Publisher.User.Id == upId)
            {
                UpFansText = FormatFansText(cached);
            }

            return;
        }

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://api.bilibili.com/x/relation/stat?vmid={Uri.EscapeDataString(upId)}");
            request.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
            var cookie = this.Get<IBiliCookiesResolver>()?.GetCookieString();
            if (!string.IsNullOrEmpty(cookie))
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }

            using var response = await RelationClient.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (document.RootElement.TryGetProperty("data", out var data)
                && data.TryGetProperty("follower", out var follower)
                && follower.TryGetInt64(out var value)
                && value >= 0)
            {
                FansCache[upId] = value;
                if (_view?.Information.Publisher.User.Id == upId)
                {
                    UpFansText = FormatFansText(value);
                }
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "关注引导：获取 UP 主粉丝数失败（mid={UpId}）", upId);
        }
    }

    private static string FormatFansText(long fans)
        => $"粉丝 {fans.ToString("N0", CultureInfo.CurrentCulture)}";

    private void InitializeView(VideoPlayerView view)
    {
        if (view is null)
        {
            return;
        }

        _view = view;
        Cover = view.Information.Identifier.Cover.SourceUri;
        Title = view.Information.Identifier.Title;
        AvId = view.Information.Identifier.Id;
        BvId = view.Information.BvId;
        IsMyVideo = _view.Information.Publisher.User.Id == this.Get<IBiliTokenResolver>().GetToken().UserId.ToString();
        UpAvatar = view.Information.Publisher.User.Avatar.Uri;
        UpName = view.Information.Publisher.User.Name;
        Services.QualityUnlockHistoryService.BackfillMissingMeta(AvId, BvId, Title, UpName, Cover?.OriginalString);
        var upId = view.Information.Publisher.User.Id;
        UpFansText = string.IsNullOrEmpty(upId) ? string.Empty : "粉丝 …";
        if (!string.IsNullOrEmpty(upId))
        {
            _ = LoadUpFansAsync(upId);
        }
        var relativeTime = DateTimeOffset.Now - view.Information.PublishTime > TimeSpan.FromDays(90) ? view.Information.PublishTime!.Value.ToString("yyyy-MM-dd HH:mm:ss") : view.Information.PublishTime.Humanize(default, new System.Globalization.CultureInfo("zh-CN"));
        PublishRelativeTime = string.Format(ResourceToolkit.GetLocalizedString(StringNames.AuthorPublishTime), relativeTime);
        Description = view.Information.GetExtensionIfNotNull<string>(VideoExtensionDataId.Description);
        IsFollow = view.OwnerCommunity.Relation != Richasy.BiliKernel.Models.User.UserRelationStatus.Unfollow && view.OwnerCommunity.Relation != Richasy.BiliKernel.Models.User.UserRelationStatus.Unknown;
        IsInteractionVideo = view.IsInteractiveVideo;
        Tags = [.. view.Tags];
        InitializeCommunityInformation(view.Information.CommunityInformation);
        IsLiked = view.Operation.IsLiked;
        IsCoined = view.Operation.IsCoined;
        IsFavorited = view.Operation.IsFavorited;
        IsCoinAlsoLike = true;
    }

    private void InitializeCommunityInformation(VideoCommunityInformation info)
    {
        PlayCount = info.PlayCount ?? 0;
        DanmakuCount = info.DanmakuCount ?? 0;
        CommentCount = info.CommentCount ?? 0;
        LikeCount = info.LikeCount ?? 0;
        CoinCount = info.CoinCount ?? 0;
        FavoriteCount = info.FavoriteCount ?? 0;
    }

    /// <summary>
    /// 拉平台章节（view_points），供侧栏「章节」分区与进度条章节点使用.
    /// </summary>
    /// <returns>任务.</returns>
    private async Task LoadChaptersAsync()
    {
        _chapters.Clear();
        try
        {
            var service = this.Get<Services.VideoChapterService>();
            var mediaId = _view?.Information.Identifier.Id ?? _snapshot?.Video?.Identifier.Id ?? string.Empty;
            var cid = _part?.Identifier.Id ?? _snapshot?.PreferPart?.Identifier.Id ?? string.Empty;
            if (string.IsNullOrEmpty(mediaId) || string.IsNullOrEmpty(cid))
            {
                return;
            }

            var chapters = await service.GetChaptersAsync(mediaId, cid);
            _chapters.AddRange(chapters);
            Serilog.Log.Information("章节：平台章节 {Count} 条（{MediaId}/{Cid}）", chapters.Count, mediaId, cid);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "章节：加载失败");
        }
    }

    private readonly List<Services.VideoChapter> _chapters = [];

    private void InitializeSections()
    {
        if (Sections?.Count > 0)
        {
            return;
        }

        var sections = new List<IPlayerSectionDetailViewModel>
        {
            new VideoPlayerInfoSectionDetailViewModel(this),
        };

        // 有章节就把「章节」放进选区栏最前面；没有就不出现这个页签.
        if (_chapters.Count > 0)
        {
            ChapterSection = new VideoPlayerChapterSectionDetailViewModel(Parent.ChangePositionAsync);
            ChapterSection.Update(_chapters);
            sections.Insert(0, ChapterSection);
            Serilog.Log.Information("章节：侧栏页签已建（{Count} 章）", _chapters.Count);
        }

        if (_view.Seasons is not null)
        {
            // 订阅服务是按需 new 的（没注册进容器），拿不到就退化成一个不带订阅按钮的合集面板，
            // 绝不能因为「取服务失败」把整条视频信息加载搞挂（2026-11-29 踩过）.
            Services.SeasonSubscriptionService? subscriptionService = null;
            try
            {
                subscriptionService = this.Get<Services.SeasonSubscriptionService>();
            }
            catch (Exception ex)
            {
                Serilog.Log.Information(ex, "订阅合集：服务不可用，合集面板不带订阅按钮");
            }

            sections.Insert(0, new VideoPlayerSeasonSectionDetailViewModel(this, _view.Seasons, AvId, subscriptionService));
        }

        if (_view.Parts?.Count > 1)
        {
            sections.Add(new VideoPlayerPartSectionDetailViewModel(_view.Parts, _part.Identifier.Id, p =>
            {
                // 和上一集/下一集一样另起快照：不能就地改 _snapshot.PreferPart，
                // 否则 PlayerViewModel 会当成同一个视频复用旧 mpv，换 cid 后无法起播.
                Serilog.Log.Information("分P切换：{Title} cid={Cid}", p.Identifier.Title, p.Identifier.Id);
                Parent.InitializeCommand.Execute(CreateSnapshotForPart(p));
            }));
        }

        if (_snapshot.Playlist is not null)
        {
            sections.Insert(0, new VideoPlayerPlaylistSectionDetailViewModel(this, _snapshot.Playlist, AvId));
        }

        if (_part is not null && !string.IsNullOrEmpty(_part.Identifier.Id))
        {
            sections.Add(new VideoPlayerDanmakuSectionDetailViewModel(this, _view.Information.Identifier.Id, _part.Identifier.Id));
        }

        sections.Add(_comments);

        Sections = sections;
        SelectSection(Sections[0]);
        SectionInitialized?.Invoke(this, EventArgs.Empty);
    }

    private void ClearView()
    {
        _view = default;
        _part = default;
        Tags = default;
        UpAvatar = default;
        UpFansText = string.Empty;
        IsFollow = false;
        PlayCount = 0;
        DanmakuCount = 0;
        CommentCount = 0;
        LikeCount = 0;
        CoinCount = 0;
        FavoriteCount = 0;
        IsLiked = false;
        IsCoined = false;
        IsFavorited = false;
        IsCoinAlsoLike = true;
        AvId = default;
        BvId = default;
        FavoriteFolders = default;
        SelectedSection = default;
        Sections?.Clear();
    }

    private object? FindPrevVideo()
    {
        // 1. 先检查分P列表中是否有下一个视频.
        if (Sections.OfType<VideoPlayerPartSectionDetailViewModel>().FirstOrDefault() is VideoPlayerPartSectionDetailViewModel partSection)
        {
            var index = partSection.Parts.ToList().IndexOf(_part);
            if (index > 0)
            {
                return partSection.Parts[index - 1];
            }
        }

        // 2. 检查播放列表中是否有下一个视频.
        if (_snapshot.Playlist is not null)
        {
            var index = _snapshot.Playlist.Select(p => p.Video).ToList().IndexOf(_snapshot.Video);
            if (index > 0)
            {
                return _snapshot.Playlist[index - 1].Video;
            }

            if (SettingsToolkit.ReadLocalSetting(SettingNames.EndWithPlaylist, true))
            {
                return default;
            }
        }

        // 3. 检查合集中是否有上一个视频.
        if (Sections.OfType<VideoPlayerSeasonSectionDetailViewModel>().FirstOrDefault() is VideoPlayerSeasonSectionDetailViewModel seasonSection)
        {
            var selectedItem = seasonSection.Items.Find(p => p.IsSelected);
            var index = seasonSection.Items.ToList().IndexOf(selectedItem);
            if (index > 0)
            {
                return seasonSection.Items[index - 1].Data;
            }
        }

        return default;
    }

    private object? FindNextVideo()
    {
        // 1. 先检查分P列表中是否有下一个视频.
        if (Sections.OfType<VideoPlayerPartSectionDetailViewModel>().FirstOrDefault() is VideoPlayerPartSectionDetailViewModel partSection)
        {
            var index = partSection.Parts.ToList().IndexOf(_part);
            if (index < partSection.Parts.Count - 1)
            {
                return partSection.Parts[index + 1];
            }
        }

        // 2. 检查播放列表中是否有下一个视频.
        if (_snapshot.Playlist is not null)
        {
            var index = _snapshot.Playlist.ConvertAll(p => p.Video).IndexOf(_snapshot.Video);
            if (index < _snapshot.Playlist.Count - 1)
            {
                return _snapshot.Playlist[index + 1].Video;
            }

            if (SettingsToolkit.ReadLocalSetting(SettingNames.EndWithPlaylist, true))
            {
                return default;
            }
        }

        // 3. 检查合集中是否有下一个视频.
        if (Sections.OfType<VideoPlayerSeasonSectionDetailViewModel>().FirstOrDefault() is VideoPlayerSeasonSectionDetailViewModel seasonSection)
        {
            var selectedItem = seasonSection.Items.Find(p => p.IsSelected);
            var index = seasonSection.Items.ToList().IndexOf(selectedItem);
            if (index < seasonSection.Items.Count - 1)
            {
                return seasonSection.Items[index + 1].Data;
            }
        }

        // 4. 检查推荐视频中是否有下一个视频.
        var isAutoPlayRecommendVideo = SettingsToolkit.ReadLocalSetting(SettingNames.AutoPlayNextRecommendVideo, false);
        if (isAutoPlayRecommendVideo && Sections.OfType<VideoPlayerRecommendSectionDetailViewModel>().FirstOrDefault() is VideoPlayerRecommendSectionDetailViewModel recommendSection)
        {
            return recommendSection.Items[0].Data;
        }

        return default;
    }

    private string GetWebLink()
        => $"https://www.bilibili.com/video/av{_view.Information.Identifier.Id}";
}
