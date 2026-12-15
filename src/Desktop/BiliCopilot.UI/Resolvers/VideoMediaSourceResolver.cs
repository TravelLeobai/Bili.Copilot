// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using BiliCopilot.UI.Extensions;
using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Media;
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

internal sealed partial class VideoMediaSourceResolver(IPlayerService playerService, IBiliCookiesResolver cookiesResolver, ILogger<VideoMediaSourceResolver> logger) : MediaSourceResolverBase
{
    private MediaSnapshot _snapshot;
    private string? _stagedVideoUrl;
    private string? _stagedAudioUrl;
    private string _lastUnlockSummary = "未尝试";
    private string _lastUnlockDiagnostic = string.Empty;
    private VideoPart _part;
    private TaskCompletionSource<bool>? _initTask;
    private CancellationTokenSource? _initCts;
    private DashMediaInformation? _playbackInfo;

    public void Initialize(MediaSnapshot snapshot, VideoPart part)
    {
        // 换集 / 换源的第一站：先把上一路播放的代理登记与缓存租约放掉（归属键不同才释放；
        // 同一集换画质由 TryWrap 里的「同键旧登记清理」负责）。
        // 不释放的话，带租约的缓存条目不允许淘汰，连播多个视频后缓存写不进、内存顶在容量上限.
        MediaBufferProxyBridge.ReleasePreviousOwner(BuildProxyOwnerKey(snapshot, part));
        _snapshot = snapshot;
        _part = part;
        _playbackInfo = default;
        _initTask?.TrySetCanceled();
        _initCts?.Cancel();
    }

    /// <summary>
    /// 媒体代理的归属键：稳定形如 <c>player:{bvid}:{cid}:{instanceToken}</c>。
    /// 换集释放、播放器销毁释放都带上窗口/解析器实例标识，避免多窗口同播一个视频时互踢.
    /// </summary>
    internal override string? ProxyOwnerKey
        => _snapshot?.Video?.Identifier.Id is { Length: > 0 } && _part?.Identifier.Id is { Length: > 0 }
            ? BuildProxyOwnerKey(_snapshot, _part)
            : null;

    private string BuildProxyOwnerKey(MediaSnapshot snapshot, VideoPart? part)
        => $"player:{snapshot.Video?.Identifier.Id}:{part?.Identifier.Id}:{GetProxyInstanceToken()}";

    internal void ResetSnapshot(MediaSnapshot snapshot)
    {
        _snapshot = snapshot;
    }

    /// <summary>
    /// 这次播放有没有走第三方服务器解锁画质，给统计面板显示.
    /// </summary>
    internal string LastUnlockSummary
    {
        get => _lastUnlockSummary;
        private set => _lastUnlockSummary = value;
    }

    /// <summary>
    /// 本次解锁**请求**的档位（阶梯第一档），没尝试时为 0.
    /// </summary>
    internal int LastUnlockRequestedQuality { get; private set; }

    /// <summary>
    /// 本次解锁**实际拿到**的档位（降档判断用），没成功时为 0.
    /// </summary>
    internal int LastUnlockedQuality { get; private set; }

    /// <summary>
    /// 是否发生了「请求高、实际低」的降档（§5.3 要求用户可见，不许静默）.
    /// </summary>
    internal bool LastUnlockDowngraded
        => LastUnlockRequestedQuality > 0 && LastUnlockedQuality > 0 && LastUnlockedQuality < LastUnlockRequestedQuality;

    /// <summary>
    /// 解锁失败时的诊断信息（成功或没尝试时为空）.
    /// </summary>
    internal string LastUnlockDiagnostic
    {
        get => _lastUnlockDiagnostic;
        private set => _lastUnlockDiagnostic = value;
    }
    // 第三方服务器解锁回来的真实档位与轨参数：统计面板按这个显示，
    // 内核 dash 里非会员最高 80，直接读它会「解锁 116 / 画质 80」自相矛盾.
    private int _unlockedQuality;
    private int _unlockedWidth;
    private int _unlockedHeight;
    private long _unlockedBandwidth;
    private string? _unlockedCodecs;


    /// <summary>
    /// 实际生效的清晰度 qn：走过第三方解锁就用解锁回来的那档，
    /// 否则取当前格式的 qn。顶栏画质标签按它显示，避免"显示 1080P、实际 1080P60".
    /// </summary>
    internal int ActualQuality => _unlockedQuality > 0 ? _unlockedQuality : (GetCurrentFormat()?.Quality ?? 0);

    internal PlayerFormatInformation? GetCurrentFormat()
    {
        var preferFormatSetting = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.PreferQuality, PreferQualityType.Auto);
        var availableFormats = _playbackInfo.Formats.ToList().ConvertAll(p => new SourceItemViewModel(p, default));
        if (_snapshot.Video.Publisher?.User?.Id != this.Get<AccountViewModel>().MyProfile.User.Id)
        {
            availableFormats = [.. availableFormats.Where(p => p.IsEnabled)];
        }

        // 开了画质解锁就按「画质偏好」直接挑一档：
        //   自动最高 → 当前可用最高；
        //   1080P 60 帧 → 116，没有就退 112（高码率），再没有才退最高可用.
        if (QualityUnlockService.IsEnabled && availableFormats.Count > 0)
        {
            var targetQuality = QualityUnlockService.PickPreferredQuality(
                availableFormats.Select(p => p.Data.Quality));
            if (targetQuality > 0)
            {
                var preferred = availableFormats.FirstOrDefault(p => p.Data.Quality == targetQuality)
                    ?? availableFormats.OrderByDescending(p => p.Data.Quality).First();
                this.Get<ILogger<VideoMediaSourceResolver>>().LogDebug(
                    "画质解锁：按偏好选 qn={Quality}（偏好={Preference}）",
                    preferred.Data.Quality,
                    QualityUnlockService.Preference);
                return preferred.Data;
            }
        }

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
        var options = new MpvPlayOptions
        {
            WindowHandle = WindowHandle,
            InitialVolume = volume,
            InitialSpeed = speed,
            UserAgent = userAgent,
            HttpHeaders = headers,
            EnableCookies = true,
            MediaName = _snapshot.Video.Identifier.Title,
        };

        await LoadMediaInfoAsync();

        // 续期成功后的一次"快速重载"：直接用新地址，不再重解析 playurl（见 TryStageRefreshedAddress 注释）.
        var (videoUrl, audioUrl) = TakeStagedUrls() ?? await GetPlayUrlsAsync();

        // t116 P1：「续期载体」挂在媒体源上，与代理开关无关。
        // 放在 GetPlayUrlsAsync 之后，确保 ActualQuality 反映真实生效的 qn（含解锁画质，避免误绑低档）。
        // 快照（qn / codecid / 清晰度签名）由 CreatePlaybackRecovery 从 _playbackInfo 里按同一套选段规则取，
        // 若当前实际画质不在常规 playurl 里（如第三方解锁的高画质），CreatePlaybackRecovery 会返回 null，绝不静默降档.
        Recovery = MediaBufferProxyBridge.CreatePlaybackRecovery(
            _playbackInfo,
            ActualQuality,
            AppToolkit.GetPreferCodecId(),
            _snapshot.Video.Identifier.Title,
            RefreshPlaybackInfoAsync);

        // 媒体字节范围代理（设置里默认关闭）：把地址换成 127.0.0.1 上的 Range 代理，
        // 代理负责缓存 + 合并并发请求 + 只补缺失块。关着、或代理起不来时 TryWrap 原样返回，
        // 下面这段代码就等于不存在.
        if (MediaBufferProxyBridge.IsEnabled && (!string.IsNullOrEmpty(videoUrl) || !string.IsNullOrEmpty(audioUrl)))
        {
            // 只有音频的场合把音频当主地址包，省掉一套分支.
            var hasVideo = !string.IsNullOrEmpty(videoUrl);
            var primaryUrl = hasVideo ? videoUrl : audioUrl!;
            var secondaryUrl = hasVideo ? audioUrl : null;
            var proxyRequest = MediaBufferProxyBridge.CreateRequest(
                ownerKey: BuildProxyOwnerKey(_snapshot, _part),
                bvid: _snapshot.Video.Identifier.Id,
                cid: _part.Identifier.Id,
                displayName: _snapshot.Video.Identifier.Title,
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

        return new MpvMediaSource(fileUrl, _snapshot.Video.Identifier.Id, _snapshot.Video.Identifier.Title, options);
    }

    public async Task<List<PlayerFormatInformation>?> GetSourcesAsync()
    {
        await LoadMediaInfoAsync();
        return [.. _playbackInfo?.Formats];
    }

    /// <summary>
    /// 取出暂存的续期地址（用一次就清掉，避免下次换集还拿旧签名）.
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
    /// 续期用：按**当前分 P** 重取一次回放信息.
    /// <para>
    /// 这里只调正常 playurl（<c>GetVideoPlayDetailAsync</c>）：不走画质解锁、不做 CDN 优选、不写设置。
    /// 续期要求「同一条媒体表示」，由 <see cref="MediaAddressRefresher"/> 用登记时选中的 qn/codecid 过滤；
    /// 这里返回的是完整回放信息，挑选与拒绝都在那一层，避免两处各写一套.
    /// </para>
    /// </summary>
    /// <param name="ct">取消令牌（切换视频时由代理侧超时/取消兜住）.</param>
    /// <returns>回放信息；拿不到时为 null（续期按失败处置）.</returns>
    private Task<DashMediaInformation?> RefreshPlaybackInfoAsync(CancellationToken ct)
    {
        if (_snapshot?.Video is null || _part is null)
        {
            return Task.FromResult<DashMediaInformation?>(null);
        }

        return playerService.GetVideoPlayDetailAsync(
            _snapshot.Video.Identifier,
            Convert.ToInt64(_part.Identifier.Id, CultureInfo.InvariantCulture),
            ct);
    }

    internal async Task LoadMediaInfoAsync()
    {
        if (_snapshot is null || _part is null)
        {
            throw new InvalidOperationException("必须先初始化媒体信息.");
        }

        if (_playbackInfo is not null)
        {
            return;
        }

        // 预解析命中：动态页的预取已经在点击前把「分P cid + dash 信息」取回来了，
        // 这里直接用，省掉一次 playurl 往返（预取链与播放链共用同一份解析结果）。
        // 只复用 dash 信息，不改下面选画质 / 选地址 / 代理包装的任何逻辑.
        if (MediaPreResolutionCache.TryTake(_snapshot.Video.Identifier.Id, _part.Identifier.Id, out var preResolved)
            && preResolved?.Videos?.Count > 0)
        {
            _playbackInfo = preResolved;
            logger.LogInformation(
                "预解析命中：{Title}（分P {Cid}），跳过首次播放信息请求",
                _snapshot.Video.Identifier.Title,
                _part.Identifier.Id);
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
            _playbackInfo = await playerService.GetVideoPlayDetailAsync(_snapshot.Video.Identifier, Convert.ToInt64(_part.Identifier.Id), _initCts.Token);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, $"获取 {_snapshot.Video.Identifier.Title} 播放信息失败");
            _initTask.TrySetException(new InvalidOperationException("获取 Dash 播放信息失败."));
            return;
        }

        _initTask.TrySetResult(true);
    }

    /// <summary>
    /// 生成统计信息浮层要显示的字段（点播视频）.
    /// 数据都来自 dash 段本身：MimeType / Codecs / 宽高 / 带宽 / 地址都能直接读到.
    /// </summary>
    internal IReadOnlyList<PlayerStatisticItem> BuildStatistics()
    {
        var items = new List<PlayerStatisticItem>();
        if (_playbackInfo is null)
        {
            items.Add(new("状态", "还没拿到播放信息"));
            return items;
        }

        var videos = _playbackInfo.Videos?.ToList() ?? [];
        var audios = _playbackInfo.Audios?.ToList() ?? [];
        var format = GetCurrentFormat();
        var video = videos.FirstOrDefault(p => format is not null && p.Id == format.Quality.ToString())
            ?? videos.OrderByDescending(p => SafeInt(p.Id)).FirstOrDefault();
        var audio = audios.OrderByDescending(p => SafeInt(p.Id)).FirstOrDefault();

        items.Add(new(
            "Mime Type",
            $"{video?.MimeType}; codecs=\"{video?.Codecs}\", {audio?.MimeType}; codecs=\"{audio?.Codecs}\""));
        items.Add(new("播放内核", "mpv"));
        items.Add(new("高画质解锁", LastUnlockSummary));
        if (!string.IsNullOrEmpty(LastUnlockDiagnostic))
        {
            items.Add(new("解锁失败原因", LastUnlockDiagnostic));
        }
        if (_unlockedQuality > 0)
        {
            // 解锁成功：展示第三方那份 dash 的真实参数（分辨率/码率/编码）.
            items.Add(new("分辨率", $"{_unlockedWidth} × {_unlockedHeight}"));
            items.Add(new("视频码率（标称）", $"{_unlockedBandwidth / 1000} Kbps [{DescribeCodec(_unlockedCodecs)}]"));
        }
        else if (video is not null)
        {
            items.Add(new("分辨率", $"{video.Width} × {video.Height}"));
            items.Add(new("视频码率（标称）", $"{video.Bandwidth / 1000} Kbps [{DescribeCodec(video.Codecs)}]"));
        }

        if (audio is not null)
        {
            items.Add(new("音频码率（标称）", $"{audio.Bandwidth / 1000} Kbps [{DescribeCodec(audio.Codecs)}]"));
        }

        items.Add(new("分段", $"视频 {videos.Count} 段 / 音频 {audios.Count} 段"));
        items.Add(new("视频宿主机", ReadHost(video?.BaseUrl)));
        items.Add(new("音频宿主机", ReadHost(audio?.BaseUrl)));
        items.Add(new("画质", _unlockedQuality > 0 ? $"qn={_unlockedQuality}（第三方）" : format is null ? "未知" : $"qn={format.Quality}"));
        return items;
    }

    private static int SafeInt(string? value)
        => int.TryParse(value, out var result) ? result : 0;

    private static string DescribeCodec(string? codecs)
    {
        if (string.IsNullOrEmpty(codecs))
        {
            return "未知";
        }

        var text = codecs.ToLowerInvariant();
        if (text.Contains("hev") || text.Contains("hvc") || text.Contains("h265"))
        {
            return "HEVC";
        }

        if (text.Contains("av01") || text.Contains("av1"))
        {
            return "AV1";
        }

        if (text.Contains("avc") || text.Contains("h264"))
        {
            return "AVC";
        }

        return text.Contains("mp4a") ? "AAC" : codecs;
    }

    private static string ReadHost(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "—";

    private async Task<(string? video, string? audio)> GetPlayUrlsAsync()
    {
        var videoSegments = _playbackInfo!.Videos;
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

        // 启用了画质解锁时，先让第三方服务器代取 playurl（可拿到高画质 dash 地址）.
        LastUnlockSummary = QualityUnlockService.IsEnabled ? "未尝试" : "否（设置里没开画质解锁）";
        _unlockedQuality = 0;
        _unlockedWidth = 0;
        _unlockedHeight = 0;
        _unlockedBandwidth = 0;
        _unlockedCodecs = null;
        if (QualityUnlockService.IsEnabled)
        {
            var cookie = cookiesResolver.GetCookieString();
            var csrf = ExtractCookie(cookie, "bili_jct");
            var mid = this.Get<AccountViewModel>().MyProfile?.User?.Id ?? string.Empty;
            // 档位要按「片源真实上限」来试：直接要 120(4K) 遇到只有 1080P 的片源，
            // 服务端上游会失败并回 {"code":2,"message":"fail"}（实测：1080P 片源要 4K 必挂）。
            // 所以从高到低逐个试，成功即停；每失败一次会消耗一次解析额度，最多试 3 档.
            // 按设置里的画质偏好决定要哪几档（自动最高 / 1080P60 优先 / 1080P 高码率优先）.
            var ladder = QualityUnlockService.GetQualityLadder(selectedFormat.Quality);
            // 记下「用户要的档位」（阶梯第一档）——解锁降档时必须让它可见（t111 问题 1，§5.3）.
            LastUnlockRequestedQuality = ladder.Length > 0 ? ladder[0] : selectedFormat.Quality;
            LastUnlockedQuality = 0;
            QualityUnlockResult unlocked = default;
            // 整条阶梯要有时间预算：mpv 初始化在等这个地址，超过 20 秒就会被判超时、
            // 整轮播放被放弃（现象就是点视频后白屏、连接中半天不动）。
            // 实测单次解锁请求 4~6 秒（含服务端取 playurl），三次阶梯轻松破 20 秒，
            // 所以给 8 秒预算，超了就直接用普通地址，画质解锁下次再说.
            var unlockBudget = TimeSpan.FromSeconds(8);
            var unlockStart = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var candidate in ladder.Distinct())
            {
                if (System.Diagnostics.Stopwatch.GetElapsedTime(unlockStart) > unlockBudget)
                {
                    logger.LogWarning(
                        "画质解锁：阶梯预算 {Budget}s 用完，改用普通播放地址（中断于 qn={Candidate}）",
                        unlockBudget.TotalSeconds,
                        candidate);
                    break;
                }

                unlocked = await QualityUnlockService.GetPlayUrlsAsync(
                    _snapshot.Video.Identifier.Id,
                    _part.Identifier.Id,
                    candidate,
                    cookie,
                    csrf,
                    mid,
                    logger);
                if (unlocked.Success)
                {
                    break;
                }
            }

            if (unlocked.Success)
            {
                logger.LogInformation("AOT-TRACE unlock-continuation resumed tid={Tid}", Environment.CurrentManagedThreadId);

                // 先按客户端既有规则优选，再把 cn-gdfs/upos 之类换到能连通的镜像，
                // 否则 mpv 会在「Failed to open ... Timeout was reached」上挂死.
                // 解锁分支原来直接返回，绕过了 PlayUrlOptimizer，导致「自动优选」在开着画质解锁时
                // 根本不生效。这里先按样本实测一轮候选节点，Rewrite 自然就会选到最快的那台.
                if (CdnAccelerator.IsEnabled && !string.IsNullOrEmpty(unlocked.Video))
                {
                    logger.LogInformation("AOT-TRACE before RankHostsAsync tid={Tid}", Environment.CurrentManagedThreadId);
                    await CdnAccelerator.RankHostsAsync(unlocked.Video!, logger);
                }

                var unlockedVideo = string.IsNullOrEmpty(unlocked.Video)
                    ? null
                    : QualityUnlockService.PreferMirrorHost(CdnAccelerator.Rewrite(unlocked.Video!, true));
                var unlockedAudio = string.IsNullOrEmpty(unlocked.Audio)
                    ? null
                    : QualityUnlockService.PreferMirrorHost(CdnAccelerator.Rewrite(unlocked.Audio!, true));

                // 解锁地址也要验活：这条分支绕过了 PlayUrlOptimizer，原来拿到什么就用什么。
                // 实测 2026-12-01：解锁返回的 upos-sz-mirrorhw 会 302 到第三方域 zz12.yirujs.com，
                // mpv 报 Could not resolve hostname、网页播放器报 no supported sources，用户侧就是「转两下报错」。
                // 验活失败就**不用这次解锁结果**，落到下面常规地址选择（那里会挑到能用的节点）.
                var unlockUsable = true;
                var audioFallbackToNormal = false;
                if (unlockedVideo is not null
                    && !await PlayUrlOptimizer.IsPlayableAsync(unlockedVideo, userAgent, referer))
                {
                    // 别急着放弃：换个 CDN 节点再试一次。upsig 只对 query 计算、不含主机名，
                    // 所以普通 upos 节点之间换 host 签名照样有效（mcdn 那类 bound 地址已在 TryRebindAsync 里排除）.
                    var rebound = await PlayUrlOptimizer.TryRebindAsync(unlockedVideo, userAgent, referer);
                    if (rebound is not null)
                    {
                        logger.LogInformation("画质解锁地址换节点后可用：{From} => {To}", unlockedVideo, rebound);
                        unlockedVideo = rebound;
                    }
                    else
                    {
                        logger.LogWarning("画质解锁地址验活失败（可能被劫持或该节点不可用），本次改用常规地址：{Host}", unlockedVideo);
                        LastUnlockSummary = "否（解锁地址不可用）";
                        LastUnlockDiagnostic = unlockedVideo;
                        unlockUsable = false;
                    }
                }

                // 音轨也要验：实测视频地址换好节点后，音频那条还挂在被劫持的 mirrorhw 上，
                // mpv 直接 Could not resolve hostname → 整场回落网页播放器.
                //
                // 但**音轨不可用不该连坐视频**：DASH 的视频轨和音频轨是两条独立流，
                // 视频拿到 4K、音轨退回常规地址（那里本来就有 30280）完全合法。
                // 2026-12-09 实测：解锁回的音频被 CdnAccelerator 换成 mcdn 的 bound 地址
                // （`*.mcdn.bilivideo.cn:8082`，签名与主机名绑定，TryRebindAsync 明确排除），
                // 验活必然失败；原来这里置 unlockUsable=false，于是连已经验活通过的 4K 视频一起丢掉，
                // 用户看到的就是「画质解锁没生效」。
                if (unlockUsable && unlockedAudio is not null
                    && !await PlayUrlOptimizer.IsPlayableAsync(unlockedAudio, userAgent, referer))
                {
                    var reboundAudio = await PlayUrlOptimizer.TryRebindAsync(unlockedAudio, userAgent, referer);
                    if (reboundAudio is not null)
                    {
                        logger.LogInformation("画质解锁音轨换节点后可用：{To}", reboundAudio);
                        unlockedAudio = reboundAudio;
                    }
                    else
                    {
                        logger.LogWarning(
                            "画质解锁音轨不可用，保留解锁视频、音轨退回常规地址：{Host}",
                            unlockedAudio);
                        // null 交给下游：它会用常规 playurl 里的音轨（mpv 侧是独立的 audio track）。
                        unlockedAudio = null;
                        audioFallbackToNormal = true;
                    }
                }

                if (unlockUsable)
                {
                if (audioFallbackToNormal && unlockedAudio is null && aSeg is not null)
                {
                    // 解锁视频 + 常规音轨：DASH 里视频轨与音频轨是两条独立流，
                    // mpv 会把它们当两条 track 用，混用合法。
                    unlockedAudio = await PlayUrlOptimizer.PickPlayableUrlAsync(
                        aSeg.BaseUrl, aSeg.BackupUrls, userAgent, referer, logger);
                }

                var actualQn = unlocked.Quality > 0 ? unlocked.Quality : selectedFormat.Quality;
                SettingsToolkit.WriteLocalSetting(SettingNames.LastSelectedVideoQuality, actualQn);
                LastUnlockedQuality = actualQn;

                // §5.3：不许静默降档。请求 120(4K) 却只拿到 112(1080P+) 时，摘要与日志都要写清楚
                // 「请求什么、实际什么、为什么」，并让顶栏画质文案带上这个差异（见 PlayerViewModel.UpdateActualQualityText）。
                var downgraded = LastUnlockRequestedQuality > 0 && actualQn < LastUnlockRequestedQuality;
                LastUnlockSummary = (downgraded, audioFallbackToNormal) switch
                {
                    (true, true) => $"是（第三方服务器；请求 qn={LastUnlockRequestedQuality} → 实际 qn={actualQn}，片源/账号限制；音轨走常规）",
                    (true, false) => $"是（第三方服务器；请求 qn={LastUnlockRequestedQuality} → 实际 qn={actualQn}，片源/账号限制）",
                    (false, true) => $"是（第三方服务器，qn={actualQn}，音轨走常规）",
                    _ => $"是（第三方服务器，qn={actualQn}）",
                };
                if (downgraded)
                {
                    logger.LogWarning(
                        "画质解锁降档（非静默）：请求 qn={Requested}，实际 qn={Actual}（片源上限或账号权限限制；候选列表未做任何删改）",
                        LastUnlockRequestedQuality,
                        actualQn);
                }

                _unlockedQuality = actualQn;
                _unlockedWidth = unlocked.Width;
                _unlockedHeight = unlocked.Height;
                _unlockedBandwidth = unlocked.Bandwidth;
                _unlockedCodecs = unlocked.Codecs;
                LastUnlockDiagnostic = string.Empty;
                return (unlockedVideo, unlockedAudio);
                }
            }

            LastUnlockSummary = $"否（{unlocked.Message}）";
            LastUnlockDiagnostic = unlocked.Diagnostic ?? string.Empty;
            logger.LogInformation("画质解锁不可用（{Message}），改用常规地址", unlocked.Message);
        }

        // 启用了播放代理时，先尝试从解析服务器拿地址（可解锁区域限制）.
        if (ProxiedPlayUrlService.IsEnabled)
        {
            var cookie = cookiesResolver.GetCookieString();
            var proxied = await ProxiedPlayUrlService.GetPlayUrlsAsync(
                _snapshot.Video.Identifier.Id,
                _part.Identifier.Id,
                selectedFormat.Quality,
                preferCodec,
                cookie,
                logger);

            if (!string.IsNullOrEmpty(proxied?.Video) || !string.IsNullOrEmpty(proxied?.Audio))
            {
                if (CdnAccelerator.IsEnabled && !string.IsNullOrEmpty(proxied.Value.Video))
                {
                    await CdnAccelerator.RankHostsAsync(proxied.Value.Video!, logger);
                }

                var proxiedVideo = proxied!.Value.Video is null
                    ? null
                    : CdnAccelerator.Rewrite(proxied.Value.Video, true);
                var proxiedAudio = proxied.Value.Audio is null
                    ? null
                    : CdnAccelerator.Rewrite(proxied.Value.Audio, true);

                SettingsToolkit.WriteLocalSetting(SettingNames.LastSelectedVideoQuality, selectedFormat.Quality);
                return (proxiedVideo, proxiedAudio);
            }
        }

        var videoUrl = vSeg is null
            ? null
            : await PlayUrlOptimizer.PickPlayableUrlAsync(vSeg.BaseUrl, vSeg.BackupUrls, userAgent, referer, logger);
        var audioUrl = aSeg is null
            ? null
            : await PlayUrlOptimizer.PickPlayableUrlAsync(aSeg.BaseUrl, aSeg.BackupUrls, userAgent, referer, logger);

        SettingsToolkit.WriteLocalSetting(SettingNames.LastSelectedVideoQuality, selectedFormat.Quality);
        return (videoUrl, audioUrl);
    }

    private static string ExtractCookie(string cookie, string name)
    {
        foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var index = part.IndexOf('=');
            if (index > 0 && part[..index].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return part[(index + 1)..];
            }
        }

        return string.Empty;
    }
}




