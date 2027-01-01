// Copyright (c) Bili Copilot. All rights reserved.

using System.Diagnostics;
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
    // 与点播一致：放宽到 30s，覆盖 mxd 14s 超时 + 备用回退 + 多档尝试，避免解锁结果被预算截断丢弃.
    private const int UnlockBudgetSeconds = 30;

    private MediaSnapshot _snapshot;
    private string? _stagedVideoUrl;
    private string? _stagedAudioUrl;
    private EpisodeInformation _episode;
    private TaskCompletionSource<bool>? _initTask;
    private CancellationTokenSource? _initCts;
    private DashMediaInformation? _playbackInfo;
    private string? _unavailableMessage;
    private int _unlockedQuality;
    internal int LastUnlockRequestedQuality { get; private set; }
    private CancellationToken _mediaToken = CancellationToken.None;
    private int _mediaGeneration;
    private MpvMediaSource? _preResolvedSource;
    private int _preResolvedGeneration = -1;
    private double _lastDetailApiMs;
    private double _lastUnlockApiMs;
    private double _lastProbeMs;

    public void Initialize(MediaSnapshot snapshot, EpisodeInformation episode)
        => Initialize(snapshot, episode, CancellationToken.None, 0);

    public void Initialize(MediaSnapshot snapshot, EpisodeInformation episode, CancellationToken mediaToken, int mediaGeneration)
    {
        // 换集第一站：先释放上一路播放的代理登记与缓存租约（格式与 GetSourceAsync 的 ownerKey 一致）.
        MediaBufferProxyBridge.ReleasePreviousOwner(BuildProxyOwnerKey(snapshot, episode));
        _snapshot = snapshot;
        _episode = episode;
        _playbackInfo = default;
        _unavailableMessage = null;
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
    /// 媒体代理的归属键：稳定形如 <c>player:{seasonId 或 epId}:{cid}:{instanceToken}</c>。
    /// 番剧没有 bvid，用 seasonId / epId 当「视频 id」，并带上窗口/解析器实例标识实现多窗口隔离.
    /// </summary>
    internal override string? ProxyOwnerKey
        => _snapshot is not null && _episode is not null
            ? BuildProxyOwnerKey(_snapshot, _episode)
            : null;

    internal int ActualQuality => SelectedRoutes?.VideoQuality
        ?? (_unlockedQuality > 0 ? _unlockedQuality : (GetCurrentFormat()?.Quality ?? 0));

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
        if (availableFormats.Count == 0)
        {
            return null;
        }

        if (QualityUnlockService.IsEnabled && QualityUnlockService.Preference == UnlockQualityPreference.FullHd60)
        {
            var qn = QualityUnlockService.PickPreferredQuality(availableFormats.Select(p => p.Data.Quality));
            return availableFormats.First(p => p.Data.Quality == qn).Data;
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

        _lastDetailApiMs = 0;
        _lastUnlockApiMs = 0;
        _lastProbeMs = 0;
        var detailWatch = Stopwatch.StartNew();
        await LoadMediaInfoAsync(cancellationToken);
        _lastDetailApiMs = detailWatch.Elapsed.TotalMilliseconds;
        ThrowIfStale(cancellationToken, generation);

        var routes = CdnAccelerator.StartPlayback(cookies);
        var pending = PendingSwitch;
        PendingSwitch = null;
        var (videoUrl, audioUrl) = pending is not null && !forceNormal && routes.CanReuse(pending)
            ? routes.Switch(pending)
            : TakeStagedUrls() is { } staged
            ? await routes.SelectAsync(staged.video, null, staged.audio, null, Recovery?.AudioQualityId, false, cancellationToken)
            : await GetPlayUrlsAsync(cancellationToken, forceNormal, generation, routes);
        ThrowIfStale(cancellationToken, generation);

        // t116 P1：番剧同样把续期载体挂到媒体源上（不依赖代理开关），放在 GetPlayUrlsAsync 之后
        // 以拿到真实生效画质 ActualQuality；若为解锁高画质且常规 playurl 无同档段，则不构造降档续期.
        if (routes.VideoQuality == 0)
        {
            routes.VideoQuality = _unlockedQuality > 0 ? _unlockedQuality : (GetCurrentFormat()?.Quality ?? 0);
        }

        Recovery = routes.Unlocked ? null : MediaBufferProxyBridge.CreatePlaybackRecovery(
            _playbackInfo,
            routes.VideoQuality,
            AppToolkit.GetPreferCodecId(),
            title ?? string.Empty,
            RefreshPlaybackInfoAsync,
            routes.AudioId);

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
        return new MpvMediaSource(fileUrl, id, title, options);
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

    internal async Task LoadMediaInfoAsync(CancellationToken cancellationToken = default)
    {
        if (_snapshot is null || _episode is null)
        {
            throw new InvalidOperationException("必须先初始化媒体信息.");
        }

        if (_playbackInfo is not null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        _mediaToken.ThrowIfCancellationRequested();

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
                var cid = _episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Cid);
                var seasonType = _episode.GetExtensionIfNotNull<string>(EpisodeExtensionDataId.SeasonType);
                var info = await playerService.GetPgcPlayDetailAsync(cid.ToString(), _episode.Identifier.Id, seasonType).WaitAsync(linked.Token);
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
            catch (PgcPlaybackUnavailableException ex)
            {
                _unavailableMessage = ex.Reason switch
                {
                    PgcPlaybackUnavailableReason.LoginRequired => "该番剧需要登录后观看",
                    PgcPlaybackUnavailableReason.NotEntitled => "该番剧需要大会员或购买后观看",
                    PgcPlaybackUnavailableReason.RegionRestricted => "该番剧受地区版权限制，当前地区无法播放",
                    PgcPlaybackUnavailableReason.ContentUnavailable => "该番剧内容暂不可用",
                    _ => ex.Message,
                };
                logger.LogWarning(ex, "番剧播放不可用：{Title} reason={Reason} code={Code}", _episode.Identifier.Title, ex.Reason, ex.Code);
                if (ReferenceEquals(_initTask, task))
                {
                    _initTask = null;
                }

                task.TrySetResult(false);
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, $"获取 {_episode.Identifier.Title} 播放信息失败");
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

    private async Task<(string? video, string? audio)> GetPlayUrlsAsync(CancellationToken cancellationToken, bool forceNormal, int generation, CdnPlayback routes)
    {
        ThrowIfStale(cancellationToken, generation);
        _unlockedQuality = 0;
        LastUnlockRequestedQuality = 0;

        // 与点播一致：解锁请求和常规源候选探测并发启动，避免等完解锁再串行测 CDN.
        var hasDash = _playbackInfo?.Videos is not null && _playbackInfo.Audios is not null;
        var selectedFormat = hasDash ? GetCurrentFormat() : null;
        var preferCodec = AppToolkit.GetPreferCodecId();
        var videoSegments = _playbackInfo?.Videos;
        var audioSegments = _playbackInfo?.Audios;
        var vSeg = selectedFormat is null
            ? null
            : videoSegments?.FirstOrDefault(p => p.Id == selectedFormat.Quality.ToString() && p.Codecs.Contains(preferCodec))
                ?? videoSegments?.FirstOrDefault(p => p.Id == selectedFormat.Quality.ToString());
        var audioChoices = selectedFormat is null
            ? Array.Empty<AudioCandidate>()
            : AudioTrackSelection.Candidates(
                audioSegments?.Select(a => new AudioCandidate(a.Id, a.BaseUrl, a.BackupUrls)), routes.Preference);
        var aSeg = audioChoices.FirstOrDefault();

        var normalRoutes = routes.CreateProbeCopy();
        var normalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var normalProbeWatch = new System.Diagnostics.Stopwatch();
        normalProbeWatch.Start();
        var normalConsumed = false;

        async Task<(string? video, string? audio)> RunNormalProbeAsync()
        {
            try
            {
                if (!hasDash || selectedFormat is null)
                {
                    return (null, null);
                }

                normalRoutes.VideoQuality = selectedFormat.Quality;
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
                logger.LogDebug(ex, "番剧常规源候选探测任务异常（结果未采用）");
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
            // 开了画质解锁且未走「只取普通源」重试时，先让解析服务器代取一遍；
            // 失败/超时/预算到期再走原来的 getPgcPlayDetail 地址.
            if (!forceNormal && routes.UnlockEnabled)
            {
                var unlocked = await TryUnlockAsync(cancellationToken, generation, routes);
                if (unlocked is { } unlockedUrls)
                {
                    return unlockedUrls;
                }
            }

            ThrowIfStale(cancellationToken, generation);

            if (!hasDash)
            {
                // 新版 bili-kernel 会将试看响应显式标为 IsPreview 并带上 PreviewUrls；
                // 解锁关闭或失败时直接回退播放试看流，避免误报「暂无可播地址」。
                if (_playbackInfo?.IsPreview == true && _playbackInfo.PreviewUrls?.FirstOrDefault(u => !string.IsNullOrEmpty(u)) is { } previewUrl)
                {
                    logger.LogWarning("番剧仅返回试看地址（play_check={PlayCheck}），回退播放试看流", _playbackInfo.PlayCheck ?? "-");
                    routes.VideoQuality = GetCurrentFormat()?.Quality ?? 0;
                    return (previewUrl, null);
                }

                // 与 GetCurrentFormat 同一类问题：没有回放信息时给出可读错误，
                // 而不是让 _playbackInfo! 在这里炸 NullReferenceException（用户只看到「播放器错误」）。
                throw new InvalidCastException(_unavailableMessage ?? "该内容暂无可播地址（可能需要大会员/购买，或受地区限制）");
            }

            if (selectedFormat is null)
            {
                throw new InvalidCastException("无法获取到有效的播放地址");
            }

            routes.VideoQuality = selectedFormat.Quality;
            var (videoUrl, audioUrl) = await TakeNormalAsync();

            ThrowIfStale(cancellationToken, generation);
            SettingsToolkit.WriteLocalSetting(SettingNames.LastSelectedPgcQuality, selectedFormat.Quality);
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

    /// <summary>
    /// 通过解析服务器拿番剧地址；不可用/超预算时返回 null，让调用方回退.
    /// </summary>
    private async Task<(string? video, string? audio)?> TryUnlockAsync(CancellationToken cancellationToken, int generation, CdnPlayback routes)
    {
        using var unlockCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _mediaToken);
        unlockCts.CancelAfter(TimeSpan.FromSeconds(UnlockBudgetSeconds));
        var unlockToken = unlockCts.Token;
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
            var ladder = routes.Plan.Requests(format?.Quality ?? 0, pgc: true);
            var targetQuality = ladder[0];
            LastUnlockRequestedQuality = targetQuality;
            var unlockApiWatch = Stopwatch.StartNew();
            var unlocked = await routes.Plan.ResolveAsync(ladder, candidate =>
                QualityUnlockService.GetPgcPlayUrlsAsync(
                    epId, seasonId, cid.ToString(), candidate, cookie, csrf, mid, logger, routes.Plan), unlockToken);
            _lastUnlockApiMs = unlockApiWatch.Elapsed.TotalMilliseconds;
            var unlockProbeWatch = Stopwatch.StartNew();
            ThrowIfStale(cancellationToken, generation);

            var pgcTitle = string.IsNullOrWhiteSpace(_snapshot.Season?.Identifier.Title)
                ? _episode.Identifier.Title
                : $"{_snapshot.Season!.Identifier.Title} - {_episode.Identifier.Title}";
            var pgcCover = _episode.Identifier.Cover?.Uri?.OriginalString ?? _snapshot.Season?.Identifier.Cover?.Uri?.OriginalString;
            var pgcUrl = $"https://www.bilibili.com/bangumi/play/ep{epId}";

            if (!unlocked.Success)
            {
                logger.LogInformation("番剧画质解锁不可用（{Message}），改用常规地址", unlocked.Message);
                QualityUnlockHistoryService.Record(
                    success: false,
                    isPgc: true,
                    epId,
                    pgcTitle,
                    "番剧/影视",
                    pgcCover,
                    targetQuality,
                    0,
                    unlocked.Server ?? QualityUnlockService.Server,
                    unlocked.Message,
                    unlocked.Diagnostic,
                    pgcUrl);
                return null;
            }

            // 迟到结果不得写回当前源/画质设置.
            ThrowIfStale(cancellationToken, generation);

            var video = string.IsNullOrEmpty(unlocked.Video) ? null : unlocked.Video;
            var audio = string.IsNullOrEmpty(unlocked.Audio) ? null : unlocked.Audio;
            if (video is null && audio is null)
            {
                QualityUnlockHistoryService.Record(
                    success: false,
                    isPgc: true,
                    epId,
                    pgcTitle,
                    "番剧/影视",
                    pgcCover,
                    targetQuality,
                    unlocked.Quality,
                    unlocked.Server ?? QualityUnlockService.Server,
                    "服务器未返回可用音视频地址",
                    unlocked.Diagnostic,
                    pgcUrl);
                return null;
            }

            // 番剧视频轨也走主备并发验活 + 并行换镜像兜底，避免单个 PCDN 死节点直接废掉解锁结果.
            var unlockedVideoAlternates = Array.Empty<string>();
            var unlockedAudioAlternates = Array.Empty<string>();
            if (video is not null)
            {
                var videoCandidates = new List<string>(1 + unlocked.VideoBackupUrls.Count) { video };
                videoCandidates.AddRange(unlocked.VideoBackupUrls);
                var reachableVideo = await PlayUrlOptimizer.PickFirstPlayableAsync(
                    videoCandidates, InternalHttpExtensions.VideoUserAgent, InternalHttpExtensions.VideoReferer, unlockToken, cookie);
                if (reachableVideo is null)
                {
                    var rebindCandidate = videoCandidates.FirstOrDefault(static u => !MediaCdnSignature.IsBoundToHost(u));
                    if (rebindCandidate is not null)
                    {
                        reachableVideo = await PlayUrlOptimizer.TryRebindAsync(
                            rebindCandidate, InternalHttpExtensions.VideoUserAgent, InternalHttpExtensions.VideoReferer, unlockToken, cookie);
                    }
                }

                if (reachableVideo is null)
                {
                    QualityUnlockHistoryService.Record(
                        success: false,
                        isPgc: true,
                        epId,
                        pgcTitle,
                        "番剧/影视",
                        pgcCover,
                        targetQuality,
                        unlocked.Quality,
                        unlocked.Server ?? QualityUnlockService.Server,
                        "解锁地址验活失败（节点不可用或被劫持）",
                        CdnRoute.Host(video),
                        pgcUrl);
                    return null;
                }

                video = reachableVideo;
                unlockedVideoAlternates = videoCandidates
                    .Append(reachableVideo)
                    .Where(u => !string.Equals(u, video, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }

            var audioChoices = AudioTrackSelection.Candidates(
                _playbackInfo?.Audios?.Select(a => new AudioCandidate(a.Id, a.BaseUrl, a.BackupUrls)), routes.Preference);
            var fallbackAudio = default(AudioCandidate);
            DashAudioTrack? selectedUnlockedAudioTrack = unlocked.AudioTrack.Url is not null ? unlocked.AudioTrack : null;
            var selectedUnlockedAudioId = unlocked.AudioId;
            IReadOnlyList<DashAudioTrackCandidate> audioTrackCandidates = unlocked.AudioCandidates.Count > 0
                ? unlocked.AudioCandidates
                : (audio is not null ? (DashAudioTrackCandidate[])[new DashAudioTrackCandidate(unlocked.AudioTrack, unlocked.AudioBackupUrls)] : (DashAudioTrackCandidate[])[]);

            // 无论常规 playurl 是否带有 Audios（试看响应为空），都必须对解锁音轨候选做验活与并行换镜像，
            // 避免把未验活的首条死链/PCDN 直接交给 mpv。
            if (audioTrackCandidates.Count > 0 || audioChoices.Length > 0)
            {
                string? reachableAudio = null;
                if (audioTrackCandidates.Count > 0)
                {
                    using var audioProbe = CancellationTokenSource.CreateLinkedTokenSource(unlockToken);
                    audioProbe.CancelAfter(TimeSpan.FromSeconds(4));
                    try
                    {
                        foreach (var candidate in audioTrackCandidates)
                        {
                            if (string.IsNullOrEmpty(candidate.Track.Url))
                            {
                                continue;
                            }

                            var urls = new List<string>(1 + candidate.BackupUrls.Count) { candidate.Track.Url };
                            urls.AddRange(candidate.BackupUrls);
                            reachableAudio = await PlayUrlOptimizer.PickFirstPlayableAsync(
                                urls, InternalHttpExtensions.VideoUserAgent, InternalHttpExtensions.VideoReferer, audioProbe.Token, cookie);
                            if (reachableAudio is null)
                            {
                                var audioRebind = urls.FirstOrDefault(static u => !MediaCdnSignature.IsBoundToHost(u));
                                if (audioRebind is not null)
                                {
                                    reachableAudio = await PlayUrlOptimizer.TryRebindAsync(
                                        audioRebind, InternalHttpExtensions.VideoUserAgent, InternalHttpExtensions.VideoReferer, audioProbe.Token, cookie);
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
                    }
                    catch (OperationCanceledException) when (!unlockToken.IsCancellationRequested)
                    {
                    }
                }

                if (reachableAudio is not null)
                {
                    audio = reachableAudio;
                }
                else if (audioChoices.Length > 0)
                {
                    var fallback = await routes.FindAudioAsync(audioChoices, unlockToken);
                    var fallbackIsPcdn = fallback.Url is not null && UnlockDashSelection.RankMediaUrl(fallback.Url) >= 2;
                    if (fallback.Url is not null && (!fallbackIsPcdn || string.IsNullOrEmpty(unlocked.Audio)))
                    {
                        fallbackAudio = fallback.Track ?? audioChoices[0];
                        audio = fallback.Url;
                    }
                    else if (!string.IsNullOrEmpty(unlocked.Audio))
                    {
                        // 画质解锁返回的地址高于其他一切 PCDN.
                        audio = unlocked.Audio;
                        selectedUnlockedAudioTrack = unlocked.AudioTrack;
                        selectedUnlockedAudioId = unlocked.AudioId;
                    }
                }
            }

            ThrowIfStale(cancellationToken, generation);
            if (unlocked.Quality > 0)
            {
                _unlockedQuality = unlocked.Quality;
                SettingsToolkit.WriteLocalSetting(SettingNames.LastSelectedPgcQuality, unlocked.Quality);
            }

            QualityUnlockHistoryService.Record(
                success: true,
                isPgc: true,
                epId,
                pgcTitle,
                "番剧/影视",
                pgcCover,
                targetQuality,
                unlocked.Quality > 0 ? unlocked.Quality : targetQuality,
                unlocked.Server ?? QualityUnlockService.Server,
                null,
                null,
                pgcUrl);
            logger.LogInformation("番剧画质解锁成功：qn={Quality}", unlocked.Quality);
            routes.ExternalAudio = fallbackAudio is null ? selectedUnlockedAudioTrack : null;
            _lastProbeMs = unlockProbeWatch.Elapsed.TotalMilliseconds;
            return routes.PreserveUnlock(
                video,
                audio,
                fallbackAudio?.Id ?? selectedUnlockedAudioId,
                fallbackAudio is not null,
                unlockedVideoAlternates,
                fallbackAudio is null ? unlockedAudioAlternates : null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_mediaToken.IsCancellationRequested)
        {
            logger.LogWarning("番剧画质解锁：{Budget}s 预算用完，改用常规地址", UnlockBudgetSeconds);
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("番剧画质解锁异常（{Kind}），回退常规地址", ex.GetType().Name);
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


