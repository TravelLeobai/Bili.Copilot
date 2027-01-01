// Copyright (c) Bili Copilot. All rights reserved.

using System.Diagnostics;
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
    // 解锁允许尝试时间：要覆盖 资料/nav 读取 + 登记 + 主站请求(14s 超时) + 备用回退(14s 超时) + 多档 ladder.
    // 原来是 8s，经常在 mxd 第一次超时之后就到期、把拿到的解锁结果整个丢掉；放宽到 30s 不阻塞失败路径以外的画面.
    private const int UnlockBudgetSeconds = 30;

    /// <summary>节点优选 + 地址验活（拿到解锁结果之后）单独一份预算，不和请求阶段共用.</summary>
    private const int UnlockProbeBudgetSeconds = 15;

    private MediaSnapshot _snapshot;
    private string? _stagedVideoUrl;
    private string? _stagedAudioUrl;
    private string _lastUnlockSummary = "未尝试";
    private string _lastUnlockDiagnostic = string.Empty;
    private string _lastUnlockServer = string.Empty;
    private VideoPart _part;
    private TaskCompletionSource<bool>? _initTask;
    private CancellationTokenSource? _initCts;
    private DashMediaInformation? _playbackInfo;
    private CancellationToken _mediaToken = CancellationToken.None;
    private int _mediaGeneration;
    private MpvMediaSource? _preResolvedSource;
    private int _preResolvedGeneration = -1;
    private double _lastDetailApiMs;
    private double _lastUnlockApiMs;
    private double _lastProbeMs;

    public void Initialize(MediaSnapshot snapshot, VideoPart part)
        => Initialize(snapshot, part, CancellationToken.None, 0);

    public void Initialize(MediaSnapshot snapshot, VideoPart part, CancellationToken mediaToken, int mediaGeneration)
    {
        // 换集 / 换源的第一站：先把上一路播放的代理登记与缓存租约放掉（归属键不同才释放；
        // 同一集换画质由 TryWrap 里的「同键旧登记清理」负责）。
        // 不释放的话，带租约的缓存条目不允许淘汰，连播多个视频后缓存写不进、内存顶在容量上限.
        MediaBufferProxyBridge.ReleasePreviousOwner(BuildProxyOwnerKey(snapshot, part));
        _snapshot = snapshot;
        _part = part;
        _playbackInfo = default;
        _mediaToken = mediaToken;
        _mediaGeneration = mediaGeneration;
        _preResolvedSource = null;
        SelectedRoutes = null;
        _preResolvedGeneration = -1;
        _initTask?.TrySetCanceled();
        _initTask = null;
        _initCts?.Cancel();
        _initCts?.Dispose();
        _initCts = null;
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
    /// 本次画质解锁实际使用的服务器（主服务器或备用服务器），给属性面板显示.
    /// </summary>
    internal string LastUnlockServer
    {
        get => _lastUnlockServer;
        private set => _lastUnlockServer = value;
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
    internal int ActualQuality => SelectedRoutes?.VideoQuality
        ?? (_unlockedQuality > 0 ? _unlockedQuality : (GetCurrentFormat()?.Quality ?? 0));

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

        if (availableFormats.Count == 0)
        {
            return null;
        }

        if (selectedFormat is null)
        {
            var maxQuality = availableFormats.Max(p => p.Data.Quality);
            selectedFormat = availableFormats.Find(p => p.Data.Quality == maxQuality);
        }

        return selectedFormat.Data;
    }

    public override IMpvMediaSourceResolver Clone() => throw new NotImplementedException();

    public override Task<MpvMediaSource> GetSourceAsync()
    {
        var generation = _mediaGeneration;
        if (_preResolvedSource is not null
            && _preResolvedGeneration == generation
            && !_mediaToken.IsCancellationRequested)
        {
            return Task.FromResult(_preResolvedSource);
        }

        return ResolveAsync(_mediaToken, forceNormal: false);
    }

    /// <summary>
    /// 带代次/生命周期的取源入口：预算到期只取消本次取源，迟到结果不会写回当前源.
    /// </summary>
    internal async Task<MpvMediaSource> ResolveAsync(CancellationToken cancellationToken, bool forceNormal = false)
    {
        var generation = _mediaGeneration;
        if (!forceNormal
            && _preResolvedSource is not null
            && _preResolvedGeneration == generation
            && !cancellationToken.IsCancellationRequested
            && !_mediaToken.IsCancellationRequested)
        {
            return _preResolvedSource;
        }

        ThrowIfStale(cancellationToken, generation);
        var source = await ResolveCoreAsync(cancellationToken, forceNormal, generation);
        if (generation == _mediaGeneration
            && !cancellationToken.IsCancellationRequested
            && !_mediaToken.IsCancellationRequested)
        {
            _preResolvedSource = source;
            _preResolvedGeneration = generation;
        }

        return source;
    }

    private async Task<MpvMediaSource> ResolveCoreAsync(CancellationToken cancellationToken, bool forceNormal, int generation)
    {
        var volume = BiliCopilot.UI.Services.Media.PlayerVolumeDefaults.Read();
        var speed = NormalizePlaybackRate(SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.PlayerSpeed, 1d));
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

        _lastDetailApiMs = 0;
        _lastUnlockApiMs = 0;
        _lastProbeMs = 0;
        var detailWatch = Stopwatch.StartNew();
        await LoadMediaInfoAsync(cancellationToken);
        _lastDetailApiMs = detailWatch.Elapsed.TotalMilliseconds;
        ThrowIfStale(cancellationToken, generation);

        // 续期成功后的一次"快速重载"：直接用新地址，不再重解析 playurl（见 TryStageRefreshedAddress 注释）.
        var routes = CdnAccelerator.StartPlayback(cookies);
        var pending = PendingSwitch;
        PendingSwitch = null;
        var (videoUrl, audioUrl) = pending is not null && !forceNormal && routes.CanReuse(pending)
            ? routes.Switch(pending)
            : TakeStagedUrls() is { } staged
            ? await routes.SelectAsync(staged.video, null, staged.audio, null, Recovery?.AudioQualityId, false, cancellationToken)
            : await GetPlayUrlsAsync(cancellationToken, forceNormal, generation, routes);
        ThrowIfStale(cancellationToken, generation);

        // t116 P1：「续期载体」挂在媒体源上，与代理开关无关。
        // 放在 GetPlayUrlsAsync 之后，确保 ActualQuality 反映真实生效的 qn（含解锁画质，避免误绑低档）。
        // 快照（qn / codecid / 清晰度签名）由 CreatePlaybackRecovery 从 _playbackInfo 里按同一套选段规则取，
        // 若当前实际画质不在常规 playurl 里（如第三方解锁的高画质），CreatePlaybackRecovery 会返回 null，绝不静默降档.
        if (routes.VideoQuality == 0)
        {
            routes.VideoQuality = _unlockedQuality > 0 ? _unlockedQuality : (GetCurrentFormat()?.Quality ?? 0);
        }

        Recovery = routes.Unlocked || routes.IsMuxed ? null : MediaBufferProxyBridge.CreatePlaybackRecovery(
            _playbackInfo,
            routes.VideoQuality,
            AppToolkit.GetPreferCodecId(),
            _snapshot.Video.Identifier.Title,
            RefreshPlaybackInfoAsync,
            routes.AudioId);

        // 媒体字节范围代理（设置里默认关闭）：把地址换成 127.0.0.1 上的 Range 代理，
        // 代理负责缓存 + 合并并发请求 + 只补缺失块。关着、或代理起不来时 TryWrap 原样返回，
        // 下面这段代码就等于不存在.
        if (!routes.IsMuxed && MediaBufferProxyBridge.IsEnabled && (!string.IsNullOrEmpty(videoUrl) || !string.IsNullOrEmpty(audioUrl)))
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
                quality: routes.VideoQuality,
                preferCodec: AppToolkit.GetPreferCodecId(),
                refetchPlaybackInfo: routes.Unlocked ? null : RefreshPlaybackInfoAsync,
                routes: routes);
            var wrapped = await MediaBufferProxyBridge.TryWrapAsync(proxyRequest, cookies, logger);
            ThrowIfStale(cancellationToken, generation);
            if (wrapped.Proxied)
            {
                videoUrl = wrapped.VideoUrl;
                audioUrl = wrapped.AudioUrl;
            }
        }

        if (routes.IsMuxed)
        {
            // 官方公开 MP4 已经过匿名验活，不能复用 DASH 的缓存、续期信息或登录凭据。
            headers.Remove("Cookie");
            options.EnableCookies = false;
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

        ThrowIfStale(cancellationToken, generation);
        SelectedRoutes = routes;
        LastResolveTiming = new ResolveSegmentTiming(_lastDetailApiMs, _lastUnlockApiMs, _lastProbeMs);
        return new MpvMediaSource(fileUrl, _snapshot.Video.Identifier.Id, _snapshot.Video.Identifier.Title, options);
    }

    private static double NormalizePlaybackRate(double value)
        => double.IsFinite(value) && value > 0 ? value : 1d;

    private void ThrowIfStale(CancellationToken cancellationToken, int generation)
    {
        if (generation != _mediaGeneration)
        {
            throw new OperationCanceledException("媒体代次已变化，丢弃迟到的取源结果.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        _mediaToken.ThrowIfCancellationRequested();
    }

    public async Task<List<PlayerFormatInformation>?> GetSourcesAsync()
    {
        await LoadMediaInfoAsync();

        // 取信息失败时 _playbackInfo 为 null（可读失败）；直接展开 null 会抛异常，这里按空列表返回.
        return _playbackInfo?.Formats?.ToList() ?? [];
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

    internal async Task LoadMediaInfoAsync(CancellationToken cancellationToken = default)
    {
        if (_snapshot is null || _part is null)
        {
            throw new InvalidOperationException("必须先初始化媒体信息.");
        }

        if (_playbackInfo is not null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        _mediaToken.ThrowIfCancellationRequested();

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

        while (true)
        {
            if (_playbackInfo is not null)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            _mediaToken.ThrowIfCancellationRequested();
            var generation = _mediaGeneration;

            if (_initTask is not null)
            {
                // 并发等待：只等共享初始化结束，不把共享任务的取消当成自己的取消.
                // 用**自己的** token 等待：自己预算到期才抛自己的取消；首调用方的预算 token 取消只会让
                // 共享任务 Canceled，这里按「与自己无关」重试（代次已变则丢弃）.
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks
                var shared = _initTask.Task;
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
                try
                {
                    await shared.WaitAsync(cancellationToken);
                    // 共享初始化成功或失败（_playbackInfo 仍为 null = 可读失败）都直接返回；
                    // 不再把首调用方/共享任务的异常抛给等待者.
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw;
                }
                catch (OperationCanceledException)
                {
                    if (generation != _mediaGeneration)
                    {
                        throw new OperationCanceledException("媒体代次已变化，丢弃迟到的播放信息.");
                    }

                    _mediaToken.ThrowIfCancellationRequested();
                    continue;
                }
            }

            // 覆盖前先取消并释放旧的（上一次失败/取消后残留的）初始化 token 源，避免浅层泄漏.
            if (_initCts is not null)
            {
                await _initCts.CancelAsync();
                _initCts.Dispose();
                _initCts = null;
            }

            var task = new TaskCompletionSource<bool>();
            _initTask = task;
            _initCts = CancellationTokenSource.CreateLinkedTokenSource(_mediaToken);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_initCts.Token, cancellationToken);
            try
            {
                var info = await playerService.GetVideoPlayDetailAsync(_snapshot.Video.Identifier, Convert.ToInt64(_part.Identifier.Id), linked.Token);
                if (generation != _mediaGeneration || linked.IsCancellationRequested)
                {
                    throw new OperationCanceledException("媒体代次已变化，丢弃迟到的播放信息.", linked.Token);
                }

                _playbackInfo = info;
            }
            catch (OperationCanceledException)
            {
                // 只清自己那一份共享任务/CTS 引用：可能已经被换代/新的初始化覆盖，不能把别人的清掉.
                if (ReferenceEquals(_initTask, task))
                {
                    _initTask = null;
                }

                task.TrySetCanceled();
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, $"获取 {_snapshot.Video.Identifier.Title} 播放信息失败");
                if (ReferenceEquals(_initTask, task))
                {
                    _initTask = null;
                }

                // 失败用 false 结束共享任务（不是异常）：并发等待者 await 得到 false 后直接返回可读失败，
                // 同时恢复 e523909 之前的「失败返回、不抛异常」语义，GetSourcesAsync 不会炸.
                task.TrySetResult(false);
                return;
            }

            if (ReferenceEquals(_initTask, task))
            {
                _initTask = null;
            }

            task.TrySetResult(true);
            return;
        }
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
        var routes = SelectedRoutes;
        var qn = ActualQuality;
        var video = routes?.IsMuxed == true ? null : videos.FirstOrDefault(p => p.Id == qn.ToString() && p.Codecs.Contains(AppToolkit.GetPreferCodecId()))
            ?? videos.FirstOrDefault(p => p.Id == qn.ToString());
        var audio = routes is null
            ? AudioTrackSelection.Pick(audios, p => p.Id, QualityUnlockService.AudioPreference)
            : audios.FirstOrDefault(p => p.Id == routes.AudioId);
        var external = routes?.ExternalAudio;
        var videoCodecs = _unlockedCodecs ?? video?.Codecs;
        var audioCodecs = external?.Codecs ?? audio?.Codecs;
        var videoType = video?.MimeType ?? "video/mp4";
        var audioType = external?.MimeType ?? audio?.MimeType ?? "audio/mp4";
        items.Add(new("Mime Type", routes?.IsMuxed == true ? "video/mp4（内嵌音轨）" : $"{videoType} [{videoCodecs ?? "未知"}] · {audioType} [{audioCodecs ?? "未知"}]"));
        items.Add(new("播放内核", "mpv"));
        items.Add(new("高画质解锁", LastUnlockSummary));
        items.Add(new(
            "解锁服务器",
            string.IsNullOrEmpty(LastUnlockServer)
                ? $"未使用（当前配置：{QualityUnlockService.Server}）"
                : LastUnlockServer));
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

        var bandwidth = external?.Bandwidth ?? audio?.Bandwidth ?? 0;
        if (bandwidth > 0)
        {
            items.Add(new("音频码率（标称）", $"{bandwidth / 1000} Kbps [{DescribeCodec(audioCodecs)}]"));
        }

        items.Add(new("分段", routes?.IsMuxed == true ? "完整 MP4" : $"视频 {videos.Count} 段 / 音频 {audios.Count} 段"));
        items.Add(new("视频宿主机", ReadHost(routes?.Video.Url ?? video?.BaseUrl)));
        items.Add(new("音频宿主机", routes?.IsMuxed == true ? "与视频共用" : ReadHost(routes?.Audio.Url ?? audio?.BaseUrl)));
        items.Add(new("音质", routes?.AudioDetail ?? AudioTrackSelection.Label(audio?.Id)));
        items.Add(new("画质", _unlockedQuality > 0 ? $"qn={_unlockedQuality}（第三方）" : qn > 0 ? $"qn={qn}" : "未知"));
        return items;
    }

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

    private async Task<(string? video, string? audio)> GetPlayUrlsAsync(CancellationToken cancellationToken, bool forceNormal, int generation, CdnPlayback routes)
    {
        ThrowIfStale(cancellationToken, generation);
        var videoSegments = _playbackInfo!.Videos;
        var audioSegments = _playbackInfo.Audios;
        var selectedFormat = GetCurrentFormat();
        if (selectedFormat is null)
        {
            throw new InvalidCastException("无法获取到有效的播放地址");
        }

        routes.VideoQuality = selectedFormat.Quality;
        var preferCodec = AppToolkit.GetPreferCodecId();
        var vSeg = videoSegments?.FirstOrDefault(p => p.Id == selectedFormat.Quality.ToString() && p.Codecs.Contains(preferCodec))
            ?? videoSegments?.FirstOrDefault(p => p.Id == selectedFormat.Quality.ToString());
        var audioChoices = AudioTrackSelection.Candidates(
            audioSegments?.Select(a => new AudioCandidate(a.Id, a.BaseUrl, a.BackupUrls)), routes.Preference);
        var aSeg = audioChoices.FirstOrDefault();

        const string userAgent = InternalHttpExtensions.VideoUserAgent;
        const string referer = InternalHttpExtensions.VideoReferer;

        // 解锁请求和常规源候选探测互不依赖：先并发启动常规源探测，避免等完解锁再串行测一遍 CDN.
        var normalProbeWatch = Stopwatch.StartNew();
        _lastUnlockApiMs = 0;
        _lastProbeMs = 0;
        var normalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var normalRoutes = routes.CreateProbeCopy();
        normalRoutes.VideoQuality = selectedFormat.Quality;

        async Task<(string? video, string? audio)> RunNormalProbeAsync()
        {
            try
            {
                return await normalRoutes.SelectAsync(
                    vSeg?.BaseUrl, vSeg?.BackupUrls, aSeg?.BaseUrl, aSeg?.BackupUrls, aSeg?.Id, false,
                    normalCts.Token, audioChoices.Skip(1));
            }
            finally
            {
                normalProbeWatch.Stop();
            }
        }

        var normalTask = RunNormalProbeAsync();
        var normalConsumed = false;

#pragma warning disable VSTHRD003 // 常规源探测并发启动，由本次取源显式接管/观察
        async Task ObserveNormalAsync()
        {
            try
            {
                await normalTask;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "常规源候选探测任务异常（结果未采用）");
            }
            finally
            {
                normalCts.Dispose();
            }
        }

        void CancelNormalProbe()
        {
            if (!normalTask.IsCompleted)
            {
                normalCts.Cancel();
            }

            _ = ObserveNormalAsync();
        }

        async Task<(string? video, string? audio)> TakeNormalAsync()
        {
            normalConsumed = true;
            try
            {
                var result = await normalTask;
                _lastProbeMs = normalProbeWatch.Elapsed.TotalMilliseconds;
                routes.ApplyFrom(normalRoutes);
                return result;
            }
            finally
            {
                normalCts.Dispose();
            }
        }
#pragma warning restore VSTHRD003

        try
        {

        // 启用了画质解锁且未走「只取普通源」重试时，先试可选的第三方解锁（默认因凭证隔离直接本地失败）.
        LastUnlockRequestedQuality = 0;
        LastUnlockedQuality = 0;
        LastUnlockDiagnostic = string.Empty;
        LastUnlockSummary = routes.UnlockEnabled ? "未尝试" : "否（设置里没开画质解锁）";
        LastUnlockServer = string.Empty;
        _unlockedQuality = 0;
        _unlockedWidth = 0;
        _unlockedHeight = 0;
        _unlockedBandwidth = 0;
        _unlockedCodecs = null;
        if (!forceNormal && routes.UnlockEnabled)
        {
            var cookie = cookiesResolver.GetCookieString();
            var csrf = ExtractCookie(cookie, "bili_jct");
            var account = this.Get<AccountViewModel>();
            var mid = account.MyProfile?.User?.Id ?? string.Empty;
            if (account.MyProfile?.User is { Name: { Length: > 0 } profileName } profileUser)
            {
                // 这里直接把已加载的账号资料交给解锁，保证首次起播不等待 nav 资料请求.
                QualityUnlockService.RememberAccountProfile(
                    mid,
                    cookie,
                    profileName,
                    profileUser.Avatar?.Uri?.ToString() ?? string.Empty,
                    account.MyProfile.IsVip == true,
                    account.MyProfile.Level ?? 2);
            }

            var ladder = routes.Plan.Requests(selectedFormat.Quality, pgc: false);
            LastUnlockRequestedQuality = ladder.Length > 0 ? ladder[0] : selectedFormat.Quality;
            LastUnlockedQuality = 0;
            var unlockRawId = _snapshot.Video.Identifier.Id ?? string.Empty;
            var unlockTitle = _snapshot.Video.Identifier.Title;
            var unlockAuthor = _snapshot.Video.Publisher?.User?.Name;
            var unlockCover = _snapshot.Video.Identifier.Cover?.Uri?.OriginalString;
            QualityUnlockHistoryService.RememberVideoMeta(unlockRawId, null, unlockTitle, unlockAuthor, unlockCover);
            var unlocked = QualityUnlockResult.Failed("尚未返回结果");

            // 单个 CTS 贯穿整条可选链：签名 / 注册（已移除）/ HTTP / 读正文 / 节点探测.
            // 与窗口生命周期 + 媒体代次联动：预算到期只放弃增强、继续普通源；关窗/换片取消则直接退出.
            using var unlockCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _mediaToken);
            unlockCts.CancelAfter(TimeSpan.FromSeconds(UnlockBudgetSeconds));
            var unlockToken = unlockCts.Token;
            var unlockBudgetExpired = false;
            var unlockApiWatch = Stopwatch.StartNew();
            try
            {
                unlocked = await routes.Plan.ResolveAsync(ladder, candidate =>
                {
                    logger.LogInformation("普通视频画质解锁请求 qn={Qn}", candidate);
                    return QualityUnlockService.GetPlayUrlsAsync(
                        _snapshot.Video.Identifier.Id, _part.Identifier.Id, candidate, cookie, csrf, mid, logger, routes.Plan);
                }, unlockToken);
                ThrowIfStale(cancellationToken, generation);

                if (!string.IsNullOrEmpty(unlocked.Server))
                {
                    LastUnlockServer = unlocked.Server;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_mediaToken.IsCancellationRequested)
            {
                unlockBudgetExpired = true;
                logger.LogWarning(
                    "画质解锁：{Budget}s 预算用完，改用普通播放地址（不阻塞起播）",
                    UnlockBudgetSeconds);
            }
            finally
            {
                _lastUnlockApiMs = unlockApiWatch.Elapsed.TotalMilliseconds;
            }

            // 请求已成功的话不要再把「预算到期」当失败：token 取消不应把已拿到的解锁结果丢掉.
            unlockBudgetExpired |= !unlocked.Success
                && unlockToken.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested
                && !_mediaToken.IsCancellationRequested;

            if (unlockBudgetExpired)
            {
                // 迟到结果一律丢弃：不覆盖当前源、不写回画质设置，继续走普通源.
                unlocked = QualityUnlockResult.Failed("解锁超时");
                LastUnlockSummary = "否（解锁超时，已改用常规地址）";
                LastUnlockDiagnostic = "budget-expired";
                logger.LogWarning("画质解锁：超出 {Budget}s 预算，改用普通播放地址（qn={Qn}）", UnlockBudgetSeconds, selectedFormat.Quality);
                QualityUnlockHistoryService.Record(
                    success: false,
                    isPgc: false,
                    unlockRawId,
                    unlockTitle,
                    unlockAuthor,
                    unlockCover,
                    LastUnlockRequestedQuality,
                    0,
                    LastUnlockServer,
                    $"解锁超时（超过 {UnlockBudgetSeconds}s 预算）",
                    "budget-expired");
            }

            if (unlocked.Success)
            {
                var unlockProbeWatch = Stopwatch.StartNew();
                try
                {

                    // 探测/验活单独一份预算：解锁结果已经拿到，不能再被上一步用剩的预算连带丢掉
                    // （mxd 请求+登记花掉 7 秒、输在节点探测那 1 秒时，解锁成功却整份被丢弃）.
                    using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _mediaToken);
                    probeCts.CancelAfter(TimeSpan.FromSeconds(UnlockProbeBudgetSeconds));
                    var probeToken = probeCts.Token;
                    logger.LogInformation("AOT-TRACE unlock-continuation resumed tid={Tid}", Environment.CurrentManagedThreadId);

                    // 先验服务返回的原地址，不让节点测速消耗解锁预算或改写签名。
                    var unlockedVideo = unlocked.Video;
                    var unlockedAudio = unlocked.Audio;

                    // 解锁地址验活：先按优先级并行验活「主地址 + 全部 backupUrl + 同档位其他编码流镜像」，
                    // 若仍不可用再对非节点绑定地址并行换镜像（TryRebindAsync），避免单个 PCDN/mcdn 死节点丢掉整次解锁.
                    var unlockUsable = true;
                    var audioFallbackToNormal = string.IsNullOrEmpty(unlockedAudio) && aSeg is not null;
                    var unlockedVideoAlternates = Array.Empty<string>();
                    var unlockedAudioAlternates = Array.Empty<string>();
                    if (unlockedVideo is not null)
                    {
                        var videoCandidates = new List<string>(1 + unlocked.VideoBackupUrls.Count) { unlockedVideo };
                        videoCandidates.AddRange(unlocked.VideoBackupUrls);

                        var reachableVideo = await PlayUrlOptimizer.PickFirstPlayableAsync(
                            videoCandidates, userAgent, referer, probeToken, cookie);
                        if (reachableVideo is not null)
                        {
                            if (!string.Equals(reachableVideo, unlockedVideo, StringComparison.OrdinalIgnoreCase))
                            {
                                logger.LogInformation("画质解锁视频改用备用候选可用：{FromHost} => {ToHost}", ReadHost(unlockedVideo), ReadHost(reachableVideo));
                            }

                            unlockedVideo = reachableVideo;
                            unlockedVideoAlternates = videoCandidates
                                .Where(u => !string.Equals(u, unlockedVideo, StringComparison.OrdinalIgnoreCase))
                                .ToArray();
                        }
                        else
                        {
                            string? rebound = null;
                            var rebindCandidate = videoCandidates.FirstOrDefault(static u => !Services.MediaCdnSignature.IsBoundToHost(u));
                            if (rebindCandidate is not null)
                            {
                                rebound = await PlayUrlOptimizer.TryRebindAsync(rebindCandidate, userAgent, referer, probeToken, cookie);
                            }

                            if (rebound is not null)
                            {
                                logger.LogInformation("画质解锁地址换节点后可用：{FromHost} => {ToHost}", ReadHost(rebindCandidate), ReadHost(rebound));
                                unlockedVideo = rebound;
                                unlockedVideoAlternates = videoCandidates
                                    .Append(rebound)
                                    .Where(u => !string.Equals(u, unlockedVideo, StringComparison.OrdinalIgnoreCase))
                                    .Distinct(StringComparer.OrdinalIgnoreCase)
                                    .ToArray();
                            }
                            else
                            {
                                logger.LogWarning("画质解锁地址验活失败（可能被劫持或该节点不可用），本次改用常规地址：{Host}（已试 {Count} 候选）", ReadHost(unlockedVideo), videoCandidates.Count);
                                LastUnlockSummary = "否（解锁地址不可用）";
                                LastUnlockDiagnostic = ReadHost(unlockedVideo);
                                unlockUsable = false;

                                // 立即驱逐已失效的解锁缓存，防止下次重试反复命中同一条死 PCDN/mcdn 地址.
                                QualityUnlockService.InvalidateUnlockCache(
                                    _snapshot.Video.Identifier.Id, _part.Identifier.Id, LastUnlockRequestedQuality, mid, routes.Plan);
                                QualityUnlockService.InvalidateUnlockCache(
                                    _snapshot.Video.Identifier.Id, _part.Identifier.Id, unlocked.Quality, mid, routes.Plan);

                                QualityUnlockHistoryService.Record(
                                    success: false,
                                    isPgc: false,
                                    unlockRawId,
                                    unlockTitle,
                                    unlockAuthor,
                                    unlockCover,
                                    LastUnlockRequestedQuality,
                                    unlocked.Quality,
                                    unlocked.Server ?? QualityUnlockService.Server,
                                    "解锁地址验活失败（节点不可用或被劫持）",
                                    ReadHost(unlockedVideo));
                            }
                        }
                    }

                    DashAudioTrack? selectedUnlockedAudioTrack = unlocked.AudioTrack.Url is not null ? unlocked.AudioTrack : null;
                    var selectedUnlockedAudioId = unlocked.AudioId;
                    if (unlockUsable && unlockedAudio is not null && aSeg is not null)
                    {
                        // 音轨优先级：解锁首选音轨主备 → 解锁首选音轨并行换镜像 → 解锁响应的其他音轨 → 常规非 PCDN 音轨.
                        // 画质解锁返回的地址始终高于其他一切 PCDN，绝不用未通过验活的常规 mcdn:8082 覆盖解锁音轨.
                        using var audioProbe = CancellationTokenSource.CreateLinkedTokenSource(probeToken);
                        audioProbe.CancelAfter(TimeSpan.FromSeconds(4));
                        try
                        {
                            IReadOnlyList<DashAudioTrackCandidate> audioTrackCandidates = unlocked.AudioCandidates.Count > 0
                                ? unlocked.AudioCandidates
                                : (DashAudioTrackCandidate[])[new DashAudioTrackCandidate(unlocked.AudioTrack, unlocked.AudioBackupUrls)];

                            string? reachableAudio = null;
                            foreach (var candidate in audioTrackCandidates)
                            {
                                if (string.IsNullOrEmpty(candidate.Track.Url))
                                {
                                    continue;
                                }

                                var urls = new List<string>(1 + candidate.BackupUrls.Count) { candidate.Track.Url };
                                urls.AddRange(candidate.BackupUrls);
                                reachableAudio = await PlayUrlOptimizer.PickFirstPlayableAsync(
                                    urls, userAgent, referer, audioProbe.Token, cookie);
                                if (reachableAudio is null)
                                {
                                    var rebindUrl = urls.FirstOrDefault(static u => !Services.MediaCdnSignature.IsBoundToHost(u));
                                    if (rebindUrl is not null)
                                    {
                                        reachableAudio = await PlayUrlOptimizer.TryRebindAsync(
                                            rebindUrl, userAgent, referer, audioProbe.Token, cookie);
                                        if (reachableAudio is not null)
                                        {
                                            logger.LogInformation("画质解锁音轨换节点后可用：{ToHost}（audioId={Id}）", ReadHost(reachableAudio), candidate.Track.Id);
                                        }
                                    }
                                }

                                if (reachableAudio is not null)
                                {
                                    selectedUnlockedAudioTrack = candidate.Track with { Url = reachableAudio };
                                    selectedUnlockedAudioId = candidate.Track.Id;
                                    unlockedAudioAlternates = urls
                                        .Where(u => !string.Equals(u, reachableAudio, StringComparison.OrdinalIgnoreCase))
                                        .ToArray();
                                    break;
                                }
                            }

                            if (reachableAudio is not null)
                            {
                                unlockedAudio = reachableAudio;
                                audioFallbackToNormal = false;
                            }
                            else
                            {
                                audioFallbackToNormal = true;
                            }
                        }
                        catch (OperationCanceledException) when (!probeToken.IsCancellationRequested)
                        {
                            audioFallbackToNormal = true;
                        }
                    }

                    if (unlockUsable)
                    {
                        if (audioFallbackToNormal)
                        {
                            var fallback = await routes.FindAudioAsync(audioChoices, probeToken);
                            var fallbackIsPcdn = fallback.Url is not null && UnlockDashSelection.RankMediaUrl(fallback.Url) >= 2;
                            if (fallback.Url is not null && (!fallbackIsPcdn || string.IsNullOrEmpty(unlocked.Audio)))
                            {
                                aSeg = fallback.Track ?? aSeg;
                                unlockedAudio = fallback.Url;
                            }
                            else if (!string.IsNullOrEmpty(unlocked.Audio))
                            {
                                // 画质解锁返回的地址高于其他一切 PCDN：常规音轨全挂或仅剩 PCDN 时保留解锁音轨，绝不覆盖成未验活的 mcdn:8082.
                                unlockedAudio = unlocked.Audio;
                                selectedUnlockedAudioTrack = unlocked.AudioTrack;
                                selectedUnlockedAudioId = unlocked.AudioId;
                                audioFallbackToNormal = false;
                                logger.LogWarning(
                                    "常规音轨未找到非 PCDN 可用节点（fallback={FallbackHost}），按「画质解锁高于其他 PCDN」策略保留解锁音轨：{UnlockHost}",
                                    ReadHost(fallback.Url),
                                    ReadHost(unlockedAudio));
                            }
                        }

                        ThrowIfStale(cancellationToken, generation);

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
                        routes.VideoQuality = actualQn;
                        _unlockedWidth = unlocked.Width;
                        _unlockedHeight = unlocked.Height;
                        _unlockedBandwidth = unlocked.Bandwidth;
                        _unlockedCodecs = unlocked.Codecs;
                        LastUnlockDiagnostic = string.Empty;
                        LastUnlockServer = unlocked.Server ?? QualityUnlockService.Server;
                        QualityUnlockHistoryService.Record(
                            success: true,
                            isPgc: false,
                            unlockRawId,
                            unlockTitle,
                            unlockAuthor,
                            unlockCover,
                            LastUnlockRequestedQuality,
                            actualQn,
                            LastUnlockServer,
                            null,
                            downgraded ? $"请求 {LastUnlockRequestedQuality} 实际 {actualQn}（片源/账号限制）" : null);
                        routes.ExternalAudio = audioFallbackToNormal ? null : selectedUnlockedAudioTrack;
                        unlockProbeWatch.Stop();
                        _lastProbeMs = unlockProbeWatch.Elapsed.TotalMilliseconds;
                        return routes.PreserveUnlock(
                            unlockedVideo,
                            unlockedAudio,
                            audioFallbackToNormal ? aSeg?.Id : selectedUnlockedAudioId,
                            audioFallbackToNormal,
                            unlockedVideoAlternates,
                            audioFallbackToNormal ? null : unlockedAudioAlternates);
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_mediaToken.IsCancellationRequested)
                {
                    // 节点探测超出探测预算：丢掉解锁结果，重置已写入的状态，继续普通源.
                    unlockBudgetExpired = true;
                    _unlockedQuality = 0;
                    _unlockedWidth = 0;
                    _unlockedHeight = 0;
                    _unlockedBandwidth = 0;
                    _unlockedCodecs = null;
                    LastUnlockedQuality = 0;
                    LastUnlockSummary = "否（解锁节点探测超时，已改用常规地址）";
                    LastUnlockDiagnostic = "budget-expired-probe";
                    logger.LogWarning("画质解锁：节点探测超出 {Budget}s 预算，改用普通播放地址", UnlockProbeBudgetSeconds);
                    QualityUnlockHistoryService.Record(
                        success: false,
                        isPgc: false,
                        unlockRawId,
                        unlockTitle,
                        unlockAuthor,
                        unlockCover,
                        LastUnlockRequestedQuality,
                        unlocked.Quality,
                        unlocked.Server ?? QualityUnlockService.Server,
                        $"节点探测超时（超过 {UnlockProbeBudgetSeconds}s 预算）",
                        "budget-expired-probe");
                }
            }

            if (!unlocked.Success && !unlockBudgetExpired)
            {
                LastUnlockSummary = $"否（{unlocked.Message}）";
                LastUnlockDiagnostic = unlocked.Diagnostic ?? string.Empty;
                logger.LogInformation("画质解锁不可用（{Message}），改用常规地址", unlocked.Message);
                QualityUnlockHistoryService.Record(
                    success: false,
                    isPgc: false,
                    unlockRawId,
                    unlockTitle,
                    unlockAuthor,
                    unlockCover,
                    LastUnlockRequestedQuality,
                    0,
                    unlocked.Server ?? QualityUnlockService.Server,
                    unlocked.Message,
                    unlocked.Diagnostic);
            }
        }

        ThrowIfStale(cancellationToken, generation);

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
                routes.Preference,
                logger).WaitAsync(cancellationToken);
            ThrowIfStale(cancellationToken, generation);

            if (proxied is { } source && !string.IsNullOrEmpty(source.Video))
            {
                routes.VideoQuality = source.Quality > 0 ? source.Quality : selectedFormat.Quality;
                routes.ExternalAudio = source.Audio.Url is null ? null : source.Audio;
                var proxyAudio = source.Audio.Url;
                var proxyAudioId = source.Audio.Id;
                if (proxyAudio is null)
                {
                    var fallback = await routes.FindAudioAsync(audioChoices, cancellationToken);
                    proxyAudio = fallback.Url ?? aSeg?.BaseUrl;
                    proxyAudioId = fallback.Track?.Id ?? aSeg?.Id;
                }

                var (proxiedVideo, proxiedAudio) = await routes.SelectAsync(
                    source.Video, null, proxyAudio, null, proxyAudioId, true, cancellationToken);

                ThrowIfStale(cancellationToken, generation);
                _lastProbeMs = normalProbeWatch.Elapsed.TotalMilliseconds;
                SettingsToolkit.WriteLocalSetting(SettingNames.LastSelectedVideoQuality, routes.VideoQuality);
                return (proxiedVideo, proxiedAudio);
            }
        }

        var (videoUrl, audioUrl) = await TakeNormalAsync();

        if (routes.NeedsOfficialFallback && vSeg is not null)
        {
            var mp4 = await CdnAccelerator.GetOfficialMp4Async(
                _snapshot.Video.Identifier.Id, _part.Identifier.Id, selectedFormat.Quality, cancellationToken);
            ThrowIfStale(cancellationToken, generation);
            if (mp4 is { } file)
            {
                // 应急取源不改变用户保存的画质，也不进入代理、解锁或普通 DASH 的缓存。
                return routes.UseOfficialMp4(file.Url, file.Quality, file.Sample);
            }
        }

        ThrowIfStale(cancellationToken, generation);
        SettingsToolkit.WriteLocalSetting(SettingNames.LastSelectedVideoQuality, selectedFormat.Quality);
        return (videoUrl, audioUrl);
        }
        finally
        {
            if (!normalConsumed)
            {
                CancelNormalProbe();
            }
        }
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




