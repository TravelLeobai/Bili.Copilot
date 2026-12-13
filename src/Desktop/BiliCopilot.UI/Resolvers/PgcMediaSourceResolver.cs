// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Extensions;
using BiliCopilot.UI.Models;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Media;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Bili.Media;
using Richasy.BiliKernel.Models.Media;
using Richasy.MpvKernel.Core.Models;
using Richasy.MpvKernel.Player;
using Richasy.MpvKernel.Player.Models;

namespace BiliCopilot.UI.Resolvers;

internal sealed partial class PgcMediaSourceResolver(IPlayerService playerService, IBiliCookiesResolver cookiesResolver, ILogger<PgcMediaSourceResolver> logger) : MediaSourceResolverBase
{
    private MediaSnapshot _snapshot;
    private string? _stagedVideoUrl;
    private string? _stagedAudioUrl;
    private EpisodeInformation _episode;
    private TaskCompletionSource<bool>? _initTask;
    private CancellationTokenSource? _initCts;
    private DashMediaInformation? _playbackInfo;
    private int _unlockedQuality;

    public void Initialize(MediaSnapshot snapshot, EpisodeInformation episode)
    {
        // 换集第一站：先释放上一路播放的代理登记与缓存租约（格式与 GetSourceAsync 的 ownerKey 一致）.
        MediaBufferProxyBridge.ReleasePreviousOwner(BuildProxyOwnerKey(snapshot, episode));
        _snapshot = snapshot;
        _episode = episode;
        _playbackInfo = default;
        _initTask?.TrySetCanceled();
        _initCts?.Cancel();
    }

    /// <summary>
    /// 媒体代理的归属键：稳定形如 <c>player:{seasonId 或 epId}:{cid}:{instanceToken}</c>。
    /// 番剧没有 bvid，用 seasonId / epId 当「视频 id」，并带上窗口/解析器实例标识实现多窗口隔离.
    /// </summary>
    internal override string? ProxyOwnerKey
        => _snapshot is not null && _episode is not null
            ? BuildProxyOwnerKey(_snapshot, _episode)
            : null;

    internal int ActualQuality => _unlockedQuality > 0 ? _unlockedQuality : (GetCurrentFormat()?.Quality ?? 0);

    private string BuildProxyOwnerKey(MediaSnapshot snapshot, EpisodeInformation? episode)
    {
        var ownerId = snapshot.Season?.Identifier.Id
            ?? episode?.Identifier.Id
            ?? snapshot.Episode?.Identifier.Id
            ?? string.Empty;
        var cid = episode?.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Cid) ?? 0;
        return $"player:{ownerId}:{cid.ToString(System.Globalization.CultureInfo.InvariantCulture)}:{GetProxyInstanceToken()}";
    }

    internal void ResetSnapshot(MediaSnapshot snapshot)
    {
        _snapshot = snapshot;
    }

    internal PlayerFormatInformation? GetCurrentFormat()
    {
        var preferFormatSetting = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.PreferQuality, PreferQualityType.Auto);
        if (_playbackInfo?.Formats is null)
        {
            // PlayURL 没给回放信息（大会员 / 购买 / 地区限制 / 接口失败）时不能在这里 NRE。
            // 返回 null，让调用方把「暂无可播地址」报给用户。
            // 实测证据：t53 真机点开番剧，栈 GetCurrentFormat:62 ← TryUnlockAsync:280 ← GetPlayUrlsAsync:233，
            // 之后 GetSourcesAsync:174 又抛 ArgumentNullException('source')。
            return null;
        }

        var availableFormats = _playbackInfo.Formats.ToList().ConvertAll(p => new SourceItemViewModel(p, default)).Where(p => p.IsEnabled).ToList();
        SourceItemViewModel? selectedFormat = default;
        if (_snapshot.PreferQuality > 0)
        {
            selectedFormat = availableFormats.Find(p => p.Data.Quality == _snapshot.PreferQuality);
        }

        if (selectedFormat == null)
        {
            if (preferFormatSetting == PreferQualityType.Auto)
            {
                var lastSelectedFormat = SettingsToolkit.ReadLocalSetting(SettingNames.LastSelectedVideoQuality, 0);
                selectedFormat = availableFormats.Find(p => p.Data.Quality == lastSelectedFormat);
            }
            else if (preferFormatSetting == PreferQualityType.UHD)
            {
                selectedFormat = availableFormats.Find(p => p.Data.Quality == 120);
            }
            else if (preferFormatSetting == PreferQualityType.HD)
            {
                var hdFormats = availableFormats.Where(p => p.Data.Quality == 116 || p.Data.Quality == 80).ToList();
                selectedFormat = hdFormats.OrderByDescending(p => p.Data.Quality).FirstOrDefault();
            }
        }

        if (selectedFormat is null)
        {
            var maxQuality = availableFormats.Max(p => p.Data.Quality);
            selectedFormat = availableFormats.Find(p => p.Data.Quality == maxQuality);
        }

        return selectedFormat.Data;
    }

    public override IMpvMediaSourceResolver Clone() => throw new NotImplementedException();

    public override async Task<MpvMediaSource> GetSourceAsync()
    {
        var volume = BiliCopilot.UI.Services.Media.PlayerVolumeDefaults.Read();
        var speed = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.PlayerSpeed, 1d);
        var cookies = cookiesResolver.GetCookieString();
        const string referer = InternalHttpExtensions.VideoReferer;
        const string userAgent = InternalHttpExtensions.VideoUserAgent;
        var headers = new Dictionary<string, string>
        {
            { "Cookie", cookies },
            { "Referer", referer },
        };

        var id = _snapshot.Episode?.Identifier.Id ?? _snapshot.Season?.Identifier.Id;
        var title = _snapshot.Episode?.Identifier.Title ?? _snapshot.Season?.Identifier.Title;
        var options = new MpvPlayOptions
        {
            WindowHandle = WindowHandle,
            InitialVolume = volume,
            InitialSpeed = speed,
            UserAgent = userAgent,
            HttpHeaders = headers,
            EnableCookies = true,
            MediaName = title,
        };

        await LoadMediaInfoAsync();

        var (videoUrl, audioUrl) = TakeStagedUrls() ?? await GetPlayUrlsAsync();

        // t116 P1：番剧同样把续期载体挂到媒体源上（不依赖代理开关），放在 GetPlayUrlsAsync 之后
        // 以拿到真实生效画质 ActualQuality；若为解锁高画质且常规 playurl 无同档段，则不构造降档续期.
        Recovery = MediaBufferProxyBridge.CreatePlaybackRecovery(
            _playbackInfo,
            ActualQuality,
            AppToolkit.GetPreferCodecId(),
            title ?? string.Empty,
            RefreshPlaybackInfoAsync);

        // 同点播：默认关闭的媒体字节范围代理，代理起不来就原样回退.
        if (MediaBufferProxyBridge.IsEnabled && (!string.IsNullOrEmpty(videoUrl) || !string.IsNullOrEmpty(audioUrl)))
        {
            var hasVideo = !string.IsNullOrEmpty(videoUrl);
            var primaryUrl = hasVideo ? videoUrl : audioUrl!;
            var secondaryUrl = hasVideo ? audioUrl : null;
            var cid = _episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Cid).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var ownerId = _snapshot.Season?.Identifier.Id ?? _episode.Identifier.Id;
            var proxyRequest = MediaBufferProxyBridge.CreateRequest(
                ownerKey: BuildProxyOwnerKey(_snapshot, _episode),
                bvid: ownerId,
                cid: cid,
                displayName: title ?? string.Empty,
                videoUrl: primaryUrl,
                audioUrl: secondaryUrl,
                playbackInfo: _playbackInfo,
                quality: ActualQuality,
                preferCodec: AppToolkit.GetPreferCodecId(),
                refetchPlaybackInfo: RefreshPlaybackInfoAsync);
            var wrapped = await MediaBufferProxyBridge.TryWrapAsync(proxyRequest, cookies, logger);
            if (wrapped.Proxied)
            {
                videoUrl = wrapped.VideoUrl;
                audioUrl = wrapped.AudioUrl;
            }
        }

        var fileUrl = string.Empty;
        if (!string.IsNullOrEmpty(videoUrl))
        {
            fileUrl = videoUrl;
            if (!string.IsNullOrEmpty(audioUrl))
            {
                options.AudioTracks ??= [];
                options.AudioTracks.Add(audioUrl);
            }
        }
        else if (!string.IsNullOrEmpty(audioUrl))
        {
            fileUrl = audioUrl;
        }

        return new MpvMediaSource(fileUrl, id, title, options);
    }

    public async Task<List<PlayerFormatInformation>?> GetSourcesAsync()
    {
        await LoadMediaInfoAsync();

        // 用 ?.ToList() 而不是集合表达式展开：_playbackInfo 为 null 时
        // `[.. _playbackInfo?.Formats]` 会把 null 传进 Enumerable.ToList 抛 ArgumentNullException('source')。
        return _playbackInfo?.Formats?.ToList() ?? [];
    }

    /// <summary>
    /// 取出暂存的续期地址（用一次就清掉）.
    /// </summary>
    private (string? video, string? audio)? TakeStagedUrls()
    {
        if (_stagedVideoUrl is null && _stagedAudioUrl is null)
        {
            return null;
        }

        var staged = (_stagedVideoUrl, _stagedAudioUrl);
        _stagedVideoUrl = null;
        _stagedAudioUrl = null;
        return staged;
    }

    /// <inheritdoc/>
    internal override bool TryStageRefreshedAddress(string? videoUrl, string? audioUrl)
    {
        if (string.IsNullOrEmpty(videoUrl) && string.IsNullOrEmpty(audioUrl))
        {
            return false;
        }

        _stagedVideoUrl = string.IsNullOrEmpty(videoUrl) ? null : videoUrl;
        _stagedAudioUrl = string.IsNullOrEmpty(audioUrl) ? null : audioUrl;
        return true;
    }

    /// <summary>
    /// 续期用：按**当前剧集**重取一次回放信息.
    /// <para>
    /// 只调正常 playurl（<c>GetPgcPlayDetailAsync</c>）：不走番剧画质解锁、不做 CDN 优选、不写设置。
    /// 「同一条媒体表示」的判定（qn/codecid/清晰度签名快照）统一在 <see cref="MediaAddressRefresher"/> 里，
    /// 这里只负责把信息重新拿一次.
    /// </para>
    /// </summary>
    /// <param name="ct">取消令牌（代理侧还有自己的超时，不额外传下去）. </param>
    /// <returns>回放信息；拿不到时为 null（续期按失败处置）.</returns>
    private Task<DashMediaInformation?> RefreshPlaybackInfoAsync(CancellationToken ct)
    {
        _ = ct;
        if (_episode is null)
        {
            return Task.FromResult<DashMediaInformation?>(null);
        }

        var cid = _episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Cid);
        var seasonType = _episode.GetExtensionIfNotNull<string>(EpisodeExtensionDataId.SeasonType);
        return playerService.GetPgcPlayDetailAsync(
            cid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _episode.Identifier.Id,
            seasonType);
    }

    internal async Task LoadMediaInfoAsync()
    {
        if (_snapshot is null || _episode is null)
        {
            throw new InvalidOperationException("必须先初始化媒体信息.");
        }

        if (_playbackInfo is not null)
        {
            return;
        }

        if (_initTask?.Task.IsCompleted == true)
        {
            return;
        }

        if (_initTask is not null)
        {
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks
            await _initTask.Task;
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
            return;
        }

        _initTask = new TaskCompletionSource<bool>();
        _initCts = new CancellationTokenSource();
        try
        {
            var cid = _episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Cid);
            var seasonType = _episode.GetExtensionIfNotNull<string>(EpisodeExtensionDataId.SeasonType);
            _playbackInfo = await playerService.GetPgcPlayDetailAsync(cid.ToString(), _episode.Identifier.Id, seasonType);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, $"获取 {_episode.Identifier.Title} 播放信息失败");
            _initTask.TrySetException(new InvalidOperationException("获取 Dash 播放信息失败."));
            return;
        }

        _initTask.TrySetResult(true);
    }

    private async Task<(string? video, string? audio)> GetPlayUrlsAsync()
    {
        _unlockedQuality = 0;

        // 开了画质解锁就先让解析服务器用 ogv/player/playview 代取一遍（bzview3 那条接口），
        // 失败再走原来的 getPgcPlayDetail 地址.
        if (QualityUnlockService.IsEnabled)
        {
            var unlocked = await TryUnlockAsync();
            if (unlocked is { } unlockedUrls)
            {
                return unlockedUrls;
            }
        }

        if (_playbackInfo?.Videos is null || _playbackInfo.Audios is null)
        {
            // 与 GetCurrentFormat 同一类问题：没有回放信息时给出可读错误，
            // 而不是让 `_playbackInfo!` 在这里炸 NullReferenceException（用户只看到「播放器错误」）。
            throw new InvalidCastException("该内容暂无可播地址（可能需要大会员/购买，或受地区限制）");
        }

        var videoSegments = _playbackInfo.Videos;
        var audioSegments = _playbackInfo.Audios;
        var selectedFormat = GetCurrentFormat();
        if (selectedFormat is null)
        {
            throw new InvalidCastException("无法获取到有效的播放地址");
        }

        var maxAudioQuality = audioSegments?.Max(p => Convert.ToInt32(p.Id));
        var preferCodec = AppToolkit.GetPreferCodecId();
        var vSeg = videoSegments?.FirstOrDefault(p => p.Id == selectedFormat.Quality.ToString() && p.Codecs.Contains(preferCodec))
            ?? videoSegments?.FirstOrDefault(p => p.Id == selectedFormat.Quality.ToString());
        var aSeg = audioSegments?.FirstOrDefault(p => p.Id == maxAudioQuality.ToString());

        const string userAgent = InternalHttpExtensions.VideoUserAgent;
        const string referer = InternalHttpExtensions.VideoReferer;

        var videoUrl = vSeg is null
            ? null
            : await PlayUrlOptimizer.PickPlayableUrlAsync(vSeg.BaseUrl, vSeg.BackupUrls, userAgent, referer, logger);
        var audioUrl = aSeg is null
            ? null
            : await PlayUrlOptimizer.PickPlayableUrlAsync(aSeg.BaseUrl, aSeg.BackupUrls, userAgent, referer, logger);

        SettingsToolkit.WriteLocalSetting(SettingNames.LastSelectedPgcQuality, selectedFormat.Quality);
        return (videoUrl, audioUrl);
    }

    /// <summary>
    /// 通过解析服务器拿番剧地址；不可用时返回 null，让调用方回退.
    /// </summary>
    private async Task<(string? video, string? audio)?> TryUnlockAsync()
    {
        try
        {
            var cookie = cookiesResolver.GetCookieString();
            if (string.IsNullOrEmpty(cookie))
            {
                return null;
            }

            var csrf = ExtractCookie(cookie, "bili_jct");
            var mid = this.Get<AccountViewModel>().MyProfile?.User?.Id ?? string.Empty;
            var cid = _episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Cid);
            var epId = _episode.Identifier.Id;
            var seasonId = _snapshot.Season?.Identifier.Id ?? string.Empty;

            var format = GetCurrentFormat();
            var targetQuality = QualityUnlockService.AutoMaxQuality
                ? Math.Max(format?.Quality ?? 0, 127)
                : format?.Quality ?? 0;

            var unlocked = await QualityUnlockService.GetPgcPlayUrlsAsync(
                epId,
                seasonId,
                cid.ToString(),
                targetQuality,
                cookie,
                csrf,
                mid,
                logger);

            if (!unlocked.Success)
            {
                logger.LogInformation("番剧画质解锁不可用（{Message}），改用常规地址", unlocked.Message);
                return null;
            }

            var video = string.IsNullOrEmpty(unlocked.Video) ? null : CdnAccelerator.Rewrite(unlocked.Video!, true);
            var audio = string.IsNullOrEmpty(unlocked.Audio) ? null : CdnAccelerator.Rewrite(unlocked.Audio!, true);
            if (video is null && audio is null)
            {
                return null;
            }

            if (unlocked.Quality > 0)
            {
                _unlockedQuality = unlocked.Quality;
                SettingsToolkit.WriteLocalSetting(SettingNames.LastSelectedPgcQuality, unlocked.Quality);
            }

            logger.LogInformation("番剧画质解锁成功：qn={Quality}", unlocked.Quality);
            return (video, audio);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "番剧画质解锁异常，回退常规地址");
            return null;
        }
    }

    private static string ExtractCookie(string cookie, string name)
    {
        foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = part.IndexOf('=', StringComparison.Ordinal);
            if (index <= 0)
            {
                continue;
            }

            if (part[..index].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return part[(index + 1)..].Trim();
            }
        }

        return string.Empty;
    }
}


