// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using BiliCopilot.UI.Extensions;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Models.Media;
using Richasy.WinUIKernel.Share.Toolkits;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 解析器要交给代理的一条媒体请求：原播放地址 + 用于构造逻辑身份的 dash 段信息.
/// </summary>
internal sealed class MediaProxySourceRequest
{
    /// <summary>
    /// 归属键：同一键的登记会被一起释放（换集 / 换视频时用）.
    /// </summary>
    public string OwnerKey { get; init; } = string.Empty;

    /// <summary>
    /// 视频 BV 号（番剧用 epId / seasonId）.
    /// </summary>
    public string Bvid { get; init; } = string.Empty;

    /// <summary>
    /// 分 P 的 cid.
    /// </summary>
    public string Cid { get; init; } = string.Empty;

    /// <summary>
    /// 画质 / 音轨 id.
    /// </summary>
    public string QualityId { get; init; } = string.Empty;

    /// <summary>
    /// 编码 id.
    /// </summary>
    public string? CodecId { get; init; }

    /// <summary>
    /// 视频 MimeType.
    /// </summary>
    public string MimeType { get; init; } = "video/mp4";

    /// <summary>
    /// 视频标称带宽.
    /// </summary>
    public long Bandwidth { get; init; }

    /// <summary>
    /// dash 段 Initialization.
    /// </summary>
    public string? Initialization { get; init; }

    /// <summary>
    /// dash 段 IndexRange.
    /// </summary>
    public string? IndexRange { get; init; }

    /// <summary>
    /// 视频播放地址（原地址，带签名）.
    /// </summary>
    public string VideoUrl { get; init; } = string.Empty;

    /// <summary>
    /// 音频播放地址，可为 null.
    /// </summary>
    public string? AudioUrl { get; init; }

    /// <summary>
    /// 音频轨 id.
    /// </summary>
    public string? AudioQualityId { get; init; }

    /// <summary>
    /// 音频 MimeType.
    /// </summary>
    public string? AudioMimeType { get; init; }

    /// <summary>
    /// 音频编码 id.
    /// </summary>
    public string? AudioCodecId { get; init; }

    /// <summary>
    /// 音频标称带宽.
    /// </summary>
    public long AudioBandwidth { get; init; }

    /// <summary>
    /// 日志用显示名（不要放 URL）.
    /// </summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>
    /// 视频轨续期回调：签名临近过期时的正解（t88 缺口补齐）.
    /// <para>
    /// 由 <see cref="MediaBufferProxyBridge.CreateRequest"/> 按**登记时选中的那一段**的 qn/codecid 造好，
    /// 解析器只提供「怎么重取回放信息」。取不到同一条媒体表示时返回 null，代理按续期失败处置.
    /// </para>
    /// </summary>
    public Func<CancellationToken, Task<string?>>? VideoRefreshAddress { get; init; }

    /// <summary>
    /// 音频轨续期回调（A/V 各自登记、各自续期，音频失效不牵连视频）.
    /// </summary>
    public Func<CancellationToken, Task<string?>>? AudioRefreshAddress { get; init; }

    /// <summary>
    /// 视频段自带的备用播放地址（同实体）.
    /// </summary>
    public IReadOnlyList<string> VideoBackupUrls { get; init; } = [];

    /// <summary>
    /// 音频段自带的备用播放地址（同实体）.
    /// </summary>
    public IReadOnlyList<string> AudioBackupUrls { get; init; } = [];
}

/// <summary>
/// 包装结果：<see cref="Proxied"/> 为 false 时两个地址就是传进来的原地址.
/// </summary>
/// <param name="VideoUrl">视频地址（代理地址或原地址）.</param>
/// <param name="AudioUrl">音频地址（代理地址或原地址）.</param>
/// <param name="Proxied">是否走了代理.</param>
internal readonly record struct MediaProxyWrappedSource(string VideoUrl, string? AudioUrl, bool Proxied);

/// <summary>
/// 媒体字节范围代理的应用侧门面：读设置、起停代理、把 ILogger 接进来、给解析器一步完成的包装.
/// <para>
/// 用途（D / E 接力时按这个用）：
/// <list type="number">
/// <item>解析器拿到 videoUrl / audioUrl 之后，调 <see cref="TryWrap"/>，把返回的两个地址交给 mpv；</item>
/// <item>换集 / 换视频时会自动释放上一场播放的登记（按 <see cref="MediaProxySourceRequest.OwnerKey"/>）；</item>
/// <item>设置里 <c>PrefetchProxyEnabled</c> 关着、或代理起不来时，<see cref="TryWrap"/> 原样返回，调用方无需分支.</item>
/// </list>
/// </para>
/// </summary>
internal static partial class MediaBufferProxyBridge
{
    /// <summary>
    /// 环境变量开关（没 UI 时用来试跑；值为 1/true/yes/on 视为开启）.
    /// </summary>
    public const string EnvironmentSwitch = "BILICOPILOT_MEDIA_PROXY";

    private static readonly Lock Gate = new();

    /// <summary>
    /// 「另一路还在播」的判定窗口：换集 / 换源时按归属键清理上一路，但最近这么久内还被读过的登记保留.
    /// <para>
    /// 归属键 <c>player:{bvid}:{cid}</c> 里没有窗口身份，而应用允许多个播放窗口同开同一个视频；
    /// 无条件按归属键释放会把另一个正在播放的窗口的登记一起摘掉（t29 故障3：切窗口后那一路 404）。
    /// 正常播放时 mpv 对代理的读取是秒级连续的，取 45 秒足够把「在播的那一路」与「刚被换掉的旧路由」分开；
    /// 真正没人用的旧登记由代理自己的 Janitor（RegistrationIdleTimeout，默认 3 分钟）回收，租约不会漏。
    /// </para>
    /// </summary>
    private static readonly TimeSpan LiveRouteGrace = TimeSpan.FromSeconds(45);
    private static MediaProxy? _state;

    /// <summary>
    /// 是否启用媒体代理：设置项 <c>PrefetchProxyEnabled</c>（默认 false）或环境变量.
    /// </summary>
    public static bool IsEnabled
    {
        get
        {
            var flag = Environment.GetEnvironmentVariable(EnvironmentSwitch);
            if (!string.IsNullOrEmpty(flag)
                && (flag.Equals("1", StringComparison.Ordinal)
                    || flag.Equals("true", StringComparison.OrdinalIgnoreCase)
                    || flag.Equals("yes", StringComparison.OrdinalIgnoreCase)
                    || flag.Equals("on", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            try
            {
                return SettingsToolkit.ReadLocalSetting(SettingNames.PrefetchProxyEnabled, false);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 已启动的代理实例；未启用或启动失败时为 null.
    /// </summary>
    public static MediaBufferProxy? Shared
    {
        get
        {
            lock (Gate)
            {
                return _state?.Proxy;
            }
        }
    }

    /// <summary>
    /// 从 dash 信息里挑出与当前画质对应的段，拼一条代理请求.
    /// 解析器只需要调这一个方法，不用自己去找 segment.
    /// </summary>
    /// <param name="ownerKey">归属键（换集 / 换视频时按它批量释放）.</param>
    /// <param name="bvid">视频 BV 号（番剧用 epId / seasonId）.</param>
    /// <param name="cid">分 P cid.</param>
    /// <param name="displayName">日志显示名.</param>
    /// <param name="videoUrl">视频原地址.</param>
    /// <param name="audioUrl">音频原地址，可为 null.</param>
    /// <param name="playbackInfo">dash 信息，可为 null（拿不到时用保守默认值）.</param>
    /// <param name="quality">当前画质 qn.</param>
    /// <param name="preferCodec">偏好编码 id（AppToolkit.GetPreferCodecId）.</param>
    /// <param name="refetchPlaybackInfo">
    /// 续期用的「重取回放信息」回调（t88）：解析器传一个**只调正常 playurl** 的 lambda，桥接层用它
    /// 加上本次选中的 qn/codecid 造出续期回调。传 null = 本次没有续期能力（退化成换节点 / 如实失败）.
    /// </param>
    /// <returns>代理请求.</returns>
    public static MediaProxySourceRequest CreateRequest(
        string ownerKey,
        string bvid,
        string cid,
        string displayName,
        string videoUrl,
        string? audioUrl,
        DashMediaInformation? playbackInfo,
        int quality,
        string preferCodec,
        Func<CancellationToken, Task<DashMediaInformation?>>? refetchPlaybackInfo = null)
    {
        var qualityText = quality.ToString(CultureInfo.InvariantCulture);
        var videos = playbackInfo?.Videos?.ToList() ?? [];
        var audios = playbackInfo?.Audios?.ToList() ?? [];
        var videoSegment = SelectVideoSegment(videos, qualityText, preferCodec, p => p.Id, p => p.Codecs);
        var audioSegment = SelectAudioSegment(audios, p => p.Id);

        // 续期身份只从「上面选中的那一段」来，且**在发起请求这一刻快照**：qn / codecid /
        // 「段数 + 清晰度标识签名」全部定死。续期时只读快照，不再跑一遍选择逻辑 ——
        // 否则用户中途改了画质偏好，续期就会悄悄换档（§5.4 红线）。
        // 拿不到同一条媒体表示就返回 null，由代理按「续期失败」处置并保留原地址.
        var videoQualitySignature = MediaAddressRefresher.BuildQualitySignature(videos.Select(p => p.Id));
        var audioQualitySignature = MediaAddressRefresher.BuildQualitySignature(audios.Select(p => p.Id));
        var videoRefresh = refetchPlaybackInfo is not null && videoSegment is not null
            ? MediaAddressRefresher.Create(
                videoSegment.Id,
                videoSegment.CodecId?.ToString(CultureInfo.InvariantCulture),
                videoQualitySignature,
                refetchPlaybackInfo)
            : null;
        var audioRefresh = refetchPlaybackInfo is not null
            ? MediaAddressRefresher.CreateForAudio(audioSegment?.Id, audioQualitySignature, refetchPlaybackInfo)
            : null;

        return new MediaProxySourceRequest
        {
            OwnerKey = ownerKey,
            Bvid = bvid,
            Cid = cid,
            QualityId = qualityText,
            CodecId = videoSegment?.CodecId?.ToString(CultureInfo.InvariantCulture),
            MimeType = string.IsNullOrEmpty(videoSegment?.MimeType) ? "video/mp4" : videoSegment.MimeType,
            Bandwidth = videoSegment?.Bandwidth ?? 0,
            Initialization = videoSegment?.Initialization,
            IndexRange = videoSegment?.IndexRange,
            VideoUrl = videoUrl,
            AudioUrl = audioUrl,
            AudioQualityId = audioSegment?.Id,
            AudioMimeType = string.IsNullOrEmpty(audioSegment?.MimeType) ? "audio/mp4" : audioSegment.MimeType,
            AudioCodecId = audioSegment?.CodecId?.ToString(CultureInfo.InvariantCulture),
            AudioBandwidth = audioSegment?.Bandwidth ?? 0,
            DisplayName = displayName,
            VideoRefreshAddress = videoRefresh,
            AudioRefreshAddress = audioRefresh,
            VideoBackupUrls = FilterSameEntityUrls(videoUrl, videoSegment?.BackupUrls),
            AudioBackupUrls = FilterSameEntityUrls(audioUrl, audioSegment?.BackupUrls),
        };
    }

    /// <summary>
    /// 造「媒体源自带」的续期载体（t116 P1）：**不依赖** <see cref="IsEnabled"/>（代理开关）.
    /// <para>
    /// 与 <see cref="CreateRequest"/> 共用同一套选段逻辑（<see cref="SelectVideoSegment"/>/<see cref="SelectAudioSegment"/>），
    /// 所以快照里的 qn / codecid / 清晰度签名和代理那条链完全同源 —— 不会出现"代理按 A 段续期、播放器按 B 段续期"。
    /// 没有重取回调、或根本没有视频段时返回 null（调用方按"没有续期能力"处置，行为与改动前一致）。
    /// </para>
    /// </summary>
    /// <param name="playbackInfo">播放信息（承载 qn / codecid / 段列表）.</param>
    /// <param name="quality">当前画质 qn.</param>
    /// <param name="preferCodec">偏好编码.</param>
    /// <param name="displayName">日志显示名.</param>
    /// <param name="refetchPlaybackInfo">只调正常 playurl 的重取回调.</param>
    /// <returns>续期载体；不可用时为 null.</returns>
    internal static MediaPlaybackRecovery? CreatePlaybackRecovery(
        DashMediaInformation? playbackInfo,
        int quality,
        string preferCodec,
        string displayName,
        Func<CancellationToken, Task<DashMediaInformation?>>? refetchPlaybackInfo)
    {
        if (refetchPlaybackInfo is null)
        {
            return null;
        }

        var qualityText = quality.ToString(CultureInfo.InvariantCulture);
        var videos = playbackInfo?.Videos?.ToList() ?? [];
        var audios = playbackInfo?.Audios?.ToList() ?? [];
        var videoSegment = SelectVideoSegment(videos, qualityText, preferCodec, p => p.Id, p => p.Codecs);
        if (videoSegment is null)
        {
            return null;
        }

        var audioSegment = SelectAudioSegment(audios, p => p.Id);
        var codecId = videoSegment.CodecId?.ToString(CultureInfo.InvariantCulture);
        var videoSignature = MediaAddressRefresher.BuildQualitySignature(videos.Select(p => p.Id));
        var audioSignature = MediaAddressRefresher.BuildQualitySignature(audios.Select(p => p.Id));

        return new MediaPlaybackRecovery
        {
            VideoQualityId = videoSegment.Id,
            VideoCodecId = codecId,
            AudioQualityId = audioSegment?.Id,
            DisplayName = displayName,
            Refresh = MediaAddressRefresher.CreatePlaybackRefresh(
                videoSegment.Id,
                codecId,
                audioSegment?.Id,
                videoSignature,
                audioSignature,
                refetchPlaybackInfo),
        };
    }

    /// <summary>
    /// 选视频段：指定了 qn 时只接受相同 qn（先匹配偏好编码，再回退同 qn 首段），
    /// 绝不静默降档到低画质；仅在未指定 qn（0/空）时取首段。
    /// </summary>
    private static T? SelectVideoSegment<T>(
        IReadOnlyList<T> videos,
        string qualityText,
        string preferCodec,
        Func<T, string> idOf,
        Func<T, string?> codecsOf)
    {
        if (!string.IsNullOrEmpty(qualityText) && !string.Equals(qualityText, "0", StringComparison.Ordinal))
        {
            return videos.FirstOrDefault(p => idOf(p) == qualityText && (codecsOf(p)?.Contains(preferCodec, StringComparison.Ordinal) ?? false))
                ?? videos.FirstOrDefault(p => idOf(p) == qualityText);
        }

        return videos.FirstOrDefault();
    }

    private static IReadOnlyList<string> FilterSameEntityUrls(string? primaryUrl, IEnumerable<string>? candidates)
    {
        if (string.IsNullOrWhiteSpace(primaryUrl) || candidates is null)
        {
            return [];
        }

        var primary = new MediaUpstreamAddress(primaryUrl);
        var result = new List<string>();
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate) || string.Equals(candidate, primaryUrl, StringComparison.Ordinal))
            {
                continue;
            }

            if (new MediaUpstreamAddress(candidate).IsSameEntityAs(primary)
                && !result.Contains(candidate, StringComparer.Ordinal))
            {
                result.Add(candidate);
            }
        }

        return result;
    }

    private static IReadOnlyList<string> MergeBackupUrls(string primaryUrl, IReadOnlyList<string> segmentBackups)
    {
        var alternates = PlayUrlOptimizer.GetSameEntityAlternates(primaryUrl);
        if (segmentBackups.Count == 0)
        {
            return alternates;
        }

        if (alternates.Count == 0)
        {
            return segmentBackups;
        }

        var merged = new List<string>(segmentBackups.Count + alternates.Count);
        foreach (var url in segmentBackups)
        {
            if (!string.IsNullOrWhiteSpace(url) && !merged.Contains(url, StringComparer.Ordinal))
            {
                merged.Add(url);
            }
        }

        foreach (var url in alternates)
        {
            if (!string.IsNullOrWhiteSpace(url) && !merged.Contains(url, StringComparer.Ordinal))
            {
                merged.Add(url);
            }
        }

        return merged;
    }

    /// <summary>
    /// 选音频段：取音质最高的那一条（与 <see cref="CreateRequest"/> 同一规则）.
    /// </summary>
    private static T? SelectAudioSegment<T>(IReadOnlyList<T> audios, Func<T, string> idOf)
        => audios.Count == 0
            ? default
            : audios.OrderByDescending(p => ParseSegmentId(idOf(p))).First();

    private static int ParseSegmentId(string? value)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

    /// <summary>
    /// 判断地址是不是本代理给的（避免重复包装）.
    /// </summary>
    /// <param name="url">播放地址.</param>
    /// <returns>是否代理地址.</returns>
    public static bool IsProxyUrl(string? url) => MediaBufferProxy.IsProxyUrl(url);

    /// <summary>
    /// 确保代理已启动（幂等）.
    /// </summary>
    /// <param name="logger">日志.</param>
    /// <returns>代理实例；启动失败返回 null.</returns>
    public static MediaBufferProxy? EnsureStarted(ILogger? logger)
    {
        lock (Gate)
        {
            if (_state?.Proxy is { IsRunning: true } running)
            {
                return running;
            }

            try
            {
                var proxy = _state?.Proxy ?? new MediaBufferProxy();
                proxy.Log = (level, message) => LogFromProxy(logger, level, message);
                proxy.Start();
                _state ??= new MediaProxy();
                _state.Proxy = proxy;
                _state.StartFailureLogged = false;
                logger?.LogInformation("媒体字节范围代理已启动，端口 {Port}", proxy.Port);
                return proxy;
            }
            catch (Exception ex)
            {
                if (_state is null || !_state.StartFailureLogged)
                {
                    logger?.LogWarning(ex, "媒体字节范围代理启动失败（端口/权限），回退原播放地址");
                    if (_state is not null)
                    {
                        _state.StartFailureLogged = true;
                    }
                }

                return null;
            }
        }
    }

    /// <summary>
    /// 把一对音视频地址包成代理地址；任何一步失败都原样返回（保证播放不受影响）.
    /// </summary>
    /// <param name="request">媒体请求.</param>
    /// <param name="cookie">B 站 Cookie（上游鉴权要用，只在本进程内传递）.</param>
    /// <param name="logger">日志.</param>
    /// <returns>包装结果.</returns>
    public static MediaProxyWrappedSource TryWrap(MediaProxySourceRequest request, string? cookie, ILogger? logger)
        // 同步兼容入口：解析器的两个调用点已改成 await TryWrapAsync，这里只为不破坏其它潜在调用方.
        => TryWrapAsync(request, cookie, logger).ConfigureAwait(false).GetAwaiter().GetResult();

    /// <summary>
    /// 接管媒体地址（异步版）：登记后先探一次上游，探不通就回退直连.
    /// <para>
    /// 加这一步的原因：代理接管只代表「本地登记成功」，不代表上游连得上。上游连不上时
    /// mpv 会收到 502 直接放弃（<c>Failed to open http://127.0.0.1:port/m/...</c>），
    /// 用户看到的就是「点开视频转两下报错」。探测失败回退直连，至少让播放能起来.
    /// </para>
    /// </summary>
    /// <param name="request">媒体请求.</param>
    /// <param name="cookie">B 站 Cookie.</param>
    /// <param name="logger">日志.</param>
    /// <returns>包装结果（探测失败时为直连地址）.</returns>
    public static async Task<MediaProxyWrappedSource> TryWrapAsync(MediaProxySourceRequest request, string? cookie, ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(request);
        var original = new MediaProxyWrappedSource(request.VideoUrl, request.AudioUrl, false);
        if (!IsEnabled || string.IsNullOrEmpty(request.VideoUrl) || MediaBufferProxy.IsProxyUrl(request.VideoUrl))
        {
            return original;
        }

        var proxy = EnsureStarted(logger);
        if (proxy is null)
        {
            return original;
        }

        try
        {
            var videoIdentity = MediaStreamIdentity.Create(
                request.Bvid,
                request.Cid,
                request.QualityId,
                request.CodecId,
                request.MimeType,
                request.Bandwidth,
                request.Initialization,
                request.IndexRange,
                request.VideoUrl);

            MediaProxyRegistration? videoRegistration = proxy.Register(new MediaStreamSourceDescriptor(request.VideoUrl, videoIdentity)
            {
                Cookie = cookie,
                Referer = InternalHttpExtensions.VideoReferer,
                UserAgent = InternalHttpExtensions.VideoUserAgent,
                DisplayName = request.DisplayName,
                OwnerKey = request.OwnerKey,

                // 同一媒体实体的备用地址（服务端 backupUrls + 只换 host 的镜像节点）：代理在 403/超时后
                // 原地换节点恢复，不用 loadfile、不重挂 RIFE/VSR、缓存也还在（§5.6）.
                BackupUrls = MergeBackupUrls(request.VideoUrl, request.VideoBackupUrls),

                // 续期（t88 缺口）：签名临近过期时先按「同一条媒体表示」重取地址，
                // 而不是拿已过期的 URL 原地重试、也不是先换节点. 校验在代理侧：
                // 只有路径相同的地址才会被接受，所以这里拿不回别的画质.
                RefreshAddressAsync = request.VideoRefreshAddress,
            });

            string? audioProxyUrl = null;
            MediaProxyRegistration? audioRegistration = null;
            if (!string.IsNullOrEmpty(request.AudioUrl) && !MediaBufferProxy.IsProxyUrl(request.AudioUrl))
            {
                try
                {
                    var audioIdentity = MediaStreamIdentity.Create(
                        request.Bvid,
                        request.Cid,
                        request.AudioQualityId ?? (request.QualityId + "-audio"),
                        request.AudioCodecId,
                        request.AudioMimeType ?? "audio/mp4",
                        request.AudioBandwidth,
                        null,
                        null,
                        request.AudioUrl);
                    audioRegistration = proxy.Register(new MediaStreamSourceDescriptor(request.AudioUrl, audioIdentity)
                    {
                        Cookie = cookie,
                        Referer = InternalHttpExtensions.VideoReferer,
                        UserAgent = InternalHttpExtensions.VideoUserAgent,
                        DisplayName = request.DisplayName + " · 音频",
                        OwnerKey = request.OwnerKey,

                        // 音频走自己那条登记的备用地址：音频故障只恢复音频，
                        // 不碰视频登记、不降视频画质（§5.5）.
                        BackupUrls = MergeBackupUrls(request.AudioUrl, request.AudioBackupUrls),

                        // 音频也各自续期：音频轨会随同一份签名一起失效，A/V 两条登记互不牵连.
                        RefreshAddressAsync = request.AudioRefreshAddress,
                    });
                    audioProxyUrl = audioRegistration.ProxyUrl;
                }
                catch (Exception ex)
                {
                    // 音频没接管成功不算致命：视频照用代理，音频退回原地址.
                    logger?.LogWarning(ex, "音频轨接管代理失败，音频回退原地址");
                }
            }

            // 登记成功 ≠ 上游连得上。这里按**轨道各自**探一次（§5.5 A/V 独立）：
            // 探不通只是这一路回退直连，不牵连另一路；两路都探不通才整条回退。
            // 探测本身在代理内部有超时，失败不保留结论，下次换集还会重试接管.
            if (!await proxy.CanServeUpstreamAsync(videoRegistration).ConfigureAwait(false))
            {
                // 视频探不通：只摘视频这一条登记（并发的视频登记释放不该动音频的租约）。
                try
                {
                    videoRegistration.Dispose();
                }
                catch (Exception ex)
                {
                    logger?.LogDebug(ex, "媒体代理回退视频登记时清理出错（可忽略）");
                }

                videoRegistration = null;
            }

            if (audioRegistration is not null && !await proxy.CanServeUpstreamAsync(audioRegistration).ConfigureAwait(false))
            {
                try
                {
                    audioRegistration.Dispose();
                }
                catch (Exception ex)
                {
                    logger?.LogDebug(ex, "媒体代理回退音频登记时清理出错（可忽略）");
                }

                audioRegistration = null;
                audioProxyUrl = null;
            }

            if (videoRegistration is null && audioRegistration is null)
            {
                logger?.LogWarning(
                    "媒体代理：两路上游探测都未通过（{Name}），本次回退直连播放地址，避免 mpv 收到 502",
                    request.DisplayName);
                return original;
            }

            if (videoRegistration is null)
            {
                // 视频故障不牵连音频：音频照旧走代理（缓存与音轨不变），只是视频这条回退直连.
                logger?.LogWarning(
                    "媒体代理：视频上游探测未通过（{Name}），仅视频回退直连；音频仍在代理上（不因视频故障动音频状态）",
                    request.DisplayName);
            }
            else if (audioRegistration is null && !string.IsNullOrEmpty(request.AudioUrl))
            {
                // 音频故障不牵连视频：视频照旧走代理、画质与缓存都不动，只是音频这条回退直连.
                logger?.LogWarning(
                    "媒体代理：音频上游探测未通过（{Name}），仅音频回退直连；视频仍在代理上（保持原画质与缓存）",
                    request.DisplayName);
            }

            var ownerSlot = TryExtractOwnerSlot(request.OwnerKey) ?? request.Bvid;
            string? previousOwner = null;
            lock (Gate)
            {
                _state?.ActiveOwnerKeyByBvid.TryGetValue(ownerSlot, out previousOwner);
            }

            if (!string.IsNullOrEmpty(previousOwner) && !string.Equals(previousOwner, request.OwnerKey, StringComparison.Ordinal))
            {
                // 同一窗口/实例在同一视频内换了分 P / 换源：上一路的登记与它的缓存租约在这里释放.
                // ownerSlot 已包含实例标识（{bvid}:{instanceToken}），多窗口同播一个视频时互不干扰；
                // 对遗留 3 段式键仍保留 LiveRouteGrace 兜底.
                if (proxy.HasRecentAccess(previousOwner, LiveRouteGrace))
                {
                    logger?.LogInformation(
                        "媒体代理：同路上一条（{Previous}）最近仍在读，保留在播登记；本次接管记在 {Owner}",
                        previousOwner,
                        request.OwnerKey);
                }

                var released = proxy.ReleaseAllOwnedBy(previousOwner, null, LiveRouteGrace);
                if (released > 0)
                {
                    logger?.LogInformation("媒体代理释放同一路的上一条登记：{Owner}（{Count} 条）", previousOwner, released);
                }
            }
            else
            {
                // 同一归属键重复包装（换画质 / 换播放地址）：旧的那几条已经没有播放器在用，
                // 只留这次刚登记的两条，避免同一集攒下多份租约。
                var keep = new List<string>(2);
                if (videoRegistration is not null)
                {
                    keep.Add(videoRegistration.Id);
                }

                if (audioRegistration is not null)
                {
                    keep.Add(audioRegistration.Id);
                }

                proxy.ReleaseAllOwnedBy(request.OwnerKey, keep, LiveRouteGrace);
            }

            if (_state is not null)
            {
                lock (Gate)
                {
                    _state.ActiveOwnerKeyByBvid[ownerSlot] = request.OwnerKey;
                }
            }

            logger?.LogInformation(
                "媒体代理已接管播放地址：{Name}（qn={Quality}，端口 {Port}）",
                request.DisplayName,
                request.QualityId,
                proxy.Port);

            // 两路各自可能是「代理地址」或「直连地址」：谁探通了谁走代理，互不牵连.
            return new MediaProxyWrappedSource(
                videoRegistration?.ProxyUrl ?? request.VideoUrl,
                audioProxyUrl ?? request.AudioUrl,
                true);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "媒体代理登记失败，回退原播放地址");
            return original;
        }
    }

    /// <summary>
    /// 换集 / 换源时调用：如果上一路播放的归属键和 <paramref name="nextOwnerKey"/> 不同，
    /// 就释放上一路的全部登记（连带缓存租约）。
    /// <para>
    /// 解析器是 transient 的（每次初始化都是新实例），所以「上一路的归属键」由本桥接层持有，
    /// 解析器只负责在 Initialize 里报一次「这一路是谁」。
    /// </para>
    /// </summary>
    /// <param name="nextOwnerKey">这一路的归属键，形如 <c>player:{bvid}:{cid}:{instanceToken}</c>.</param>
    public static void ReleasePreviousOwner(string nextOwnerKey)
    {
        if (string.IsNullOrEmpty(nextOwnerKey))
        {
            return;
        }

        // 归属键形如 player:{bvid}:{cid}:{instanceToken}；按 {bvid}:{instanceToken} 槽位取
        // 「本窗口这一路」的上一条，确保多窗口同播同一个 bvid:cid 时互不干扰.
        var ownerSlot = TryExtractOwnerSlot(nextOwnerKey);
        string? previous;
        lock (Gate)
        {
            if (ownerSlot is null || _state is null)
            {
                previous = null;
            }
            else
            {
                _state.ActiveOwnerKeyByBvid.TryGetValue(ownerSlot, out previous);
            }
        }

        if (string.IsNullOrEmpty(previous) || string.Equals(previous, nextOwnerKey, StringComparison.Ordinal))
        {
            return;
        }

        var proxy = Shared;
        if (proxy is null)
        {
            return;
        }

        var released = proxy.ReleaseAllOwnedBy(previous, null, LiveRouteGrace);
        if (released == 0)
        {
            return;
        }

        lock (Gate)
        {
            if (_state is not null && ownerSlot is not null
                && _state.ActiveOwnerKeyByBvid.TryGetValue(ownerSlot, out var active)
                && string.Equals(active, previous, StringComparison.Ordinal))
            {
                _state.ActiveOwnerKeyByBvid.Remove(ownerSlot);
            }
        }
    }

    /// <summary>
    /// 从归属键里取 bvid：<c>player:BV1xx:12345</c> 或 <c>player:BV1xx:12345:w123</c> → <c>BV1xx</c>.
    /// </summary>
    /// <param name="ownerKey">归属键.</param>
    /// <returns>bvid；格式不对时返回 null.</returns>
    internal static string? TryExtractBvid(string ownerKey)
    {
        var parts = ownerKey.Split(':');
        return parts.Length >= 2 && !string.IsNullOrEmpty(parts[1]) ? parts[1] : null;
    }

    /// <summary>
    /// 从归属键里提取多窗口隔离槽位：含实例标识时返回 <c>{bvid}:{instanceToken}</c>，
    /// 兼容旧 3 段式键时退回 <c>{bvid}</c>.
    /// </summary>
    internal static string? TryExtractOwnerSlot(string ownerKey)
    {
        var parts = ownerKey.Split(':');
        if (parts.Length < 2 || string.IsNullOrEmpty(parts[1]))
        {
            return null;
        }

        return parts.Length >= 4 && !string.IsNullOrEmpty(parts[3])
            ? string.Concat(parts[1], ":", parts[3])
            : parts[1];
    }

    /// <summary>
    /// 释放一个归属键下的全部登记（换集 / 换源 / 播放器销毁时用）.
    /// </summary>
    /// <param name="ownerKey">归属键.</param>
    public static void ReleaseOwner(string ownerKey)
    {
        var proxy = Shared;
        if (proxy is null || string.IsNullOrEmpty(ownerKey))
        {
            return;
        }

        proxy.ReleaseAllOwnedBy(ownerKey);
        lock (Gate)
        {
            if (_state is not null && TryExtractOwnerSlot(ownerKey) is { } ownerSlot
                && _state.ActiveOwnerKeyByBvid.TryGetValue(ownerSlot, out var active)
                && string.Equals(active, ownerKey, StringComparison.Ordinal))
            {
                _state.ActiveOwnerKeyByBvid.Remove(ownerSlot);
            }
        }
    }

    /// <summary>
    /// 释放归属键以某个前缀开头的全部登记（拿不到 cid 时按 bvid 前缀整片释放）.
    /// </summary>
    /// <param name="prefix">归属键前缀，例如 <c>player:BV1xx:</c>.</param>
    public static void ReleaseOwnerPrefix(string prefix)
    {
        var proxy = Shared;
        if (proxy is null || string.IsNullOrEmpty(prefix))
        {
            return;
        }

        proxy.ReleaseAllOwnedByPrefix(prefix);
        lock (Gate)
        {
            if (_state is null)
            {
                return;
            }

            // 前缀是 player:{bvid}: 这种形状：把匹配到的 bvid 条目全部清掉，别留悬空指针.
            var stale = _state.ActiveOwnerKeyByBvid
                .Where(p => p.Value.StartsWith(prefix, StringComparison.Ordinal))
                .Select(p => p.Key)
                .ToList();
            foreach (var bvid in stale)
            {
                _state.ActiveOwnerKeyByBvid.Remove(bvid);
            }
        }
    }

    /// <summary>
    /// 取统计（诊断面板 / 日志用）.
    /// </summary>
    /// <returns>统计；代理没起来时返回 null.</returns>
    public static MediaProxyStatistics? GetStatistics() => Shared?.GetStatistics();

    /// <summary>
    /// 停止代理并释放监听（应用退出时调；重复调用安全）.
    /// </summary>
    public static void Shutdown()
    {
        lock (Gate)
        {
            var proxy = _state?.Proxy;
            _state = null;
            proxy?.Dispose();
        }
    }

    private static void LogFromProxy(ILogger? logger, MediaProxyLogLevel level, string message)
    {
        if (logger is null)
        {
            return;
        }

        // 源生成日志：IsEnabled 判断在生成方法里先做，级别关着时既不做 "媒体代理：" 拼接，
        // 也不分配 LoggerExtensions 的 params object?[]（旧写法两者都要付）.
        LogProxyMessage(logger, level switch
        {
            MediaProxyLogLevel.Warning => LogLevel.Warning,
            MediaProxyLogLevel.Error => LogLevel.Error,
            MediaProxyLogLevel.Information => LogLevel.Information,
            _ => LogLevel.Debug,
        }, message);
    }

    [LoggerMessage(Message = "媒体代理：{Message}")]
    private static partial void LogProxyMessage(ILogger logger, LogLevel level, string message);

    /// <summary>
    /// 桥接层的可变状态（放在一个对象里，锁住 <see cref="Gate"/> 访问）.
    /// </summary>
    private sealed class MediaProxy
    {
        public MediaBufferProxy? Proxy { get; set; }

        /// <summary>
        /// 按 bvid 记录「这一路当前的归属键」。
        /// <para>
        /// 这里刻意不做成全局单值：应用允许多个播放窗口同时存在（<c>AppViewModel.Players</c> 是列表），
        /// 全局单值会让第二个窗口初始化时把第一个窗口的登记整批释放掉，第一路后续 Range 请求直接 404。
        /// 按 bvid 分开之后，只有「同一视频换了分 P / 画质」才会释放上一路，不同视频互不影响。
        /// </para>
        /// </summary>
        public Dictionary<string, string> ActiveOwnerKeyByBvid { get; } = new(StringComparer.Ordinal);

        public bool StartFailureLogged { get; set; }
    }
}
