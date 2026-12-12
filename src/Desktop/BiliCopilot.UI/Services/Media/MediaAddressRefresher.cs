// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using Richasy.BiliKernel.Models.Media;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 上游地址续期：按「当前这一条媒体表示」重取一次 playurl，只交回**同一条表示**的地址.
/// <para>
/// 约束（t88 §5.3 / §5.4，也是本类唯一的正确性要求）：
/// <list type="bullet">
/// <item>
/// <b>身份全部在发起请求时快照</b>：qn、codecid、以及「视频段数 + 清晰度标识签名」由调用方在
/// <c>CreateRequest</c> 那一刻定死并传进来。续期时只读快照、<b>不再跑一遍选择逻辑</b> ——
/// 否则用户中途改了画质偏好，续期就会悄悄换档（§5.4 红线）.
/// </item>
/// <item>
/// 重取回来的 playurl 若段数或清晰度标识与快照不一致，整份信息不可信，按<b>续期失败</b>处理：
/// 返回 <c>null</c>，代理保留原地址；<b>不许</b>拿「取到的第一段」凑数.
/// </item>
/// <item>
/// 即便签名一致，也只接受 qn 与 codecid 都对得上的那一段；对不上同样是失败，
/// <b>绝不</b>退到别的画质或别的编码（静默降画质是红线）.
/// </item>
/// <item>
/// 只走正常 playurl：不走画质解锁（另一个服务、会改 qn）、不做 CDN 优选、不重排候选、不写任何 Setting.
/// </item>
/// </list>
/// </para>
/// <para>
/// 拿回来的地址还过一道代理侧的闸：<c>MediaUpstreamAddress.TryReplace</c> 要求「路径相同」
/// （<c>/upgcxcode/…/&lt;cid&gt;-1-&lt;qn&gt;.m4s</c>），路径不同直接拒绝 —— 本类挑段 + 代理校验路径是两道独立闸.
/// </para>
/// </summary>
internal static class MediaAddressRefresher
{
    /// <summary>故障注入开关名（仅 DEBUG 生效）.</summary>
    internal const string FaultInjectEnvName = "BILICOPILOT_FAULT_INJECT";

#if DEBUG
    private static int s_faultInjectCalls;
#endif

    /// <summary>
    /// 造「视频轨续期」回调.
    /// </summary>
    /// <param name="qualityId">发起请求那一刻选中那一段的 qn（dash 段的 <c>Id</c>）.</param>
    /// <param name="codecId">同一段的 codecid（可为 null：登记本身就没记到编码）.</param>
    /// <param name="qualitySignature">同一刻的视频段数 + 清晰度标识签名（见 <see cref="BuildQualitySignature"/>）.</param>
    /// <param name="refetch">重取回放信息的回调（由解析器提供，只调正常 playurl）.</param>
    /// <returns>续期回调；同一表示取不到时返回 null.</returns>
    internal static Func<CancellationToken, Task<string?>> Create(
        string qualityId,
        string? codecId,
        string qualitySignature,
        Func<CancellationToken, Task<DashMediaInformation?>> refetch)
    {
        ArgumentNullException.ThrowIfNull(refetch);
        refetch = PrepareRefetch(refetch);
        return async ct =>
        {
            var info = await refetch(ct).ConfigureAwait(false);

            // ① 先验「这还是不是同一份播放信息」：段数 / 清晰度标识一变，后面挑什么都不能信.
            if (!IsSameQualitySignature(info?.Videos?.Select(p => p.Id), qualitySignature))
            {
                return null;
            }

            // ② 再按快照里的 qn + codecid 精确挑段（不重跑选择逻辑）.
            return SelectVideoUrl(info, qualityId, codecId);
        };
    }

    /// <summary>
    /// 造「音频轨续期」回调（A/V 两条独立登记，音频失效不牵连视频）.
    /// </summary>
    /// <param name="qualityId">发起请求那一刻选中音频段的 id（通常是最大音质，如 30280）.</param>
    /// <param name="qualitySignature">同一刻的音频段 id 签名.</param>
    /// <param name="refetch">重取回放信息的回调.</param>
    /// <returns>续期回调；同一音频段取不到时返回 null.</returns>
    internal static Func<CancellationToken, Task<string?>> CreateForAudio(
        string? qualityId,
        string qualitySignature,
        Func<CancellationToken, Task<DashMediaInformation?>> refetch)
    {
        ArgumentNullException.ThrowIfNull(refetch);
        refetch = PrepareRefetch(refetch);
        return async ct =>
        {
            if (string.IsNullOrEmpty(qualityId))
            {
                return null;
            }

            var info = await refetch(ct).ConfigureAwait(false);
            if (!IsSameQualitySignature(info?.Audios?.Select(p => p.Id), qualitySignature))
            {
                return null;
            }

            return SelectAudioUrl(info, qualityId);
        };
    }

    /// <summary>
    /// 把一组清晰度标识压成签名：去重、排序、逗号拼接（顺序无关，段数隐含在元素个数里）.
    /// </summary>
    /// <param name="ids">清晰度标识集合（dash 段的 <c>Id</c>）.</param>
    /// <returns>签名；空集合返回空串.</returns>
    internal static string BuildQualitySignature(IEnumerable<string>? ids)
    {
        if (ids is null)
        {
            return string.Empty;
        }

        var ordered = ids
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal);
        return string.Join(',', ordered);
    }

    /// <summary>
    /// 重取到的播放信息是否与快照「同一套清晰度」.
    /// </summary>
    /// <param name="ids">重取到的清晰度标识集合.</param>
    /// <param name="expectedSignature">发起请求时记下的签名.</param>
    /// <returns>一致为 true.</returns>
    internal static bool IsSameQualitySignature(IEnumerable<string>? ids, string expectedSignature)
        => string.Equals(BuildQualitySignature(ids), expectedSignature ?? string.Empty, StringComparison.Ordinal);

    /// <summary>
    /// 造「播放器层续期」回调（t116 P1）：一次重取，同时挑回视频轨与音频轨.
    /// <para>
    /// 与代理里那两个回调的区别只有一处：这里返回的是一次性结果（两条轨一起），
    /// 因为播放器层重载是整体的（mpv 只有一次 <c>PlayAsync</c>），分两次取地址只会多打一遍 CDN.
    /// 判定规则完全复用：视频必须过签名 + qn/codecid 两道闸；音频尽力而为（不一致就置 null，不拖累视频）.
    /// </para>
    /// </summary>
    /// <param name="videoQualityId">快照里的视频 qn.</param>
    /// <param name="videoCodecId">快照里的视频 codecid（可为 null）.</param>
    /// <param name="audioQualityId">快照里的音频段 id（可为 null = 没有音轨）.</param>
    /// <param name="videoSignature">快照的视频清晰度签名.</param>
    /// <param name="audioSignature">快照的音频段 id 签名.</param>
    /// <param name="refetch">只调正常 playurl 的重取回调.</param>
    /// <returns>续期回调：一次取回两条轨的地址；视频对不上时 <c>VideoUrl</c> 为 null.</returns>
    internal static Func<CancellationToken, Task<MediaRefreshResult>> CreatePlaybackRefresh(
        string videoQualityId,
        string? videoCodecId,
        string? audioQualityId,
        string videoSignature,
        string audioSignature,
        Func<CancellationToken, Task<DashMediaInformation?>> refetch)
    {
        ArgumentNullException.ThrowIfNull(refetch);
        refetch = PrepareRefetch(refetch);
        return async ct =>
        {
            DashMediaInformation? info;
            try
            {
                info = await refetch(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new MediaRefreshResult(null, null, videoQualityId, audioQualityId, ex.GetType().Name);
            }

            if (info is null)
            {
                return new MediaRefreshResult(null, null, videoQualityId, audioQualityId, "playurl-empty");
            }

            // 视频：签名 + 段内精挑，两道都过才认.
            if (!IsSameQualitySignature(info.Videos?.Select(p => p.Id), videoSignature))
            {
                return new MediaRefreshResult(null, null, videoQualityId, audioQualityId, "quality-signature-changed");
            }

            var videoUrl = SelectVideoUrl(info, videoQualityId, videoCodecId);
            if (string.IsNullOrEmpty(videoUrl))
            {
                return new MediaRefreshResult(null, null, videoQualityId, audioQualityId, "segment-missing");
            }

            // 音频：尽力而为 —— 签名对不上或找不回同一条，就当这一轨没续期（不连坐视频）.
            string? audioUrl = null;
            if (!string.IsNullOrEmpty(audioQualityId)
                && IsSameQualitySignature(info.Audios?.Select(p => p.Id), audioSignature))
            {
                audioUrl = SelectAudioUrl(info, audioQualityId);
            }

            return new MediaRefreshResult(videoUrl, audioUrl, videoQualityId, audioQualityId, null);
        };
    }

    /// <summary>
    /// 从重取到的回放信息里挑回**同一条视频表示**的地址.
    /// </summary>
    /// <param name="info">重取到的 dash 信息.</param>
    /// <param name="qualityId">快照里的 qn.</param>
    /// <param name="codecId">快照里的 codecid（null 表示登记时没记到编码，此时只按 qn 匹配）.</param>
    /// <returns>同一条表示的地址；找不到返回 null（调用方按续期失败处置）.</returns>
    internal static string? SelectVideoUrl(DashMediaInformation? info, string qualityId, string? codecId)
    {
        var videos = info?.Videos;
        if (videos is null || string.IsNullOrEmpty(qualityId))
        {
            return null;
        }

        foreach (var segment in videos)
        {
            if (!string.Equals(segment.Id, qualityId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(codecId)
                && !string.Equals(
                    segment.CodecId?.ToString(CultureInfo.InvariantCulture),
                    codecId,
                    StringComparison.Ordinal))
            {
                // 同 qn 但换了编码 = 换了媒体表示（4K 的 HEVC / AVC 是两条流）：不允许拿它顶替.
                continue;
            }

            if (!string.IsNullOrWhiteSpace(segment.BaseUrl))
            {
                return segment.BaseUrl;
            }
        }

        return null;
    }

    /// <summary>
    /// 从重取到的回放信息里挑回同一条音频段的地址.
    /// </summary>
    /// <param name="info">重取到的 dash 信息.</param>
    /// <param name="qualityId">快照里的音频段 id.</param>
    /// <returns>同一条音频的地址；找不到返回 null.</returns>
    internal static string? SelectAudioUrl(DashMediaInformation? info, string qualityId)
    {
        var audios = info?.Audios;
        if (audios is null || string.IsNullOrEmpty(qualityId))
        {
            return null;
        }

        foreach (var segment in audios)
        {
            if (!string.Equals(segment.Id, qualityId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(segment.BaseUrl))
            {
                return segment.BaseUrl;
            }
        }

        return null;
    }

    /// <summary>
    /// 故障注入开关（仅 DEBUG）：<c>BILICOPILOT_FAULT_INJECT=addr-404|addr-timeout</c>.
    /// <para>
    /// 语义（t116 P3）：**首次调用必败、第二次透传真地址**。这样一次播放里的第一次续期会失败、
    /// 第二次（重载后再失败）能成功，用一条日志就能走完「两级恢复」的两条分支。
    /// 不设变量时返回原委托，零行为差异；Release 构建里整段被 <c>#if DEBUG</c> 编译掉。
    /// </para>
    /// <para>
    /// 注意：环境变量要设**用户级**（<c>[Environment]::SetEnvironmentVariable(...,'User')</c>），
    /// 进程级设置传不进 AppX 激活出来的进程 —— 这条今晚验证过两次。
    /// </para>
    /// </summary>
    /// <param name="refetch">原重取回调.</param>
    /// <returns>可能被注入包裹的重取回调.</returns>
    private static Func<CancellationToken, Task<DashMediaInformation?>> PrepareRefetch(
        Func<CancellationToken, Task<DashMediaInformation?>> refetch)
    {
#if DEBUG
        var mode = Environment.GetEnvironmentVariable(FaultInjectEnvName);
        var inject404 = string.Equals(mode, "addr-404", StringComparison.OrdinalIgnoreCase);
        var injectTimeout = string.Equals(mode, "addr-timeout", StringComparison.OrdinalIgnoreCase);
        if (!inject404 && !injectTimeout)
        {
            return refetch;
        }

        return async ct =>
        {
            var call = Interlocked.Increment(ref s_faultInjectCalls);
            if (call == 1)
            {
                if (injectTimeout)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false);
                    throw new TimeoutException($"{FaultInjectEnvName}=addr-timeout（注入：首次必败）");
                }

                throw new HttpRequestException($"{FaultInjectEnvName}=addr-404（注入：首次必败）: 403 (Forbidden)");
            }

            return await refetch(ct).ConfigureAwait(false);
        };
#else
        return refetch;
#endif
    }
}
