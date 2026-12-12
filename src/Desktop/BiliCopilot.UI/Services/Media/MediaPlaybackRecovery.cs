// Copyright (c) Bili Copilot. All rights reserved.

using Richasy.BiliKernel.Models.Media;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 一次「按当前媒体表示重取地址」的结果（t116 P1）.
/// <para>
/// 旧 qn / 新 qn 都来自**发起播放时定死的快照**：挑段要求 <c>Id == 快照 qn</c> 且 <c>CodecId == 快照 codecid</c>，
/// 所以两值必然相等 —— 判据日志的意义是**可自证没有降档**，不是"可能变了".
/// </para>
/// </summary>
/// <param name="VideoUrl">新的视频地址；null = 这一轨没续期成功.</param>
/// <param name="AudioUrl">新的音频地址；null = 这一轨没续期成功（或本来就没有音轨）.</param>
/// <param name="VideoQualityId">**发起播放时定死的 qn 快照**（不是命中段 id；本类型不回传命中段 id）.</param>
    /// <remarks>诊断日志里的「旧qn / 新qn」在成功分支上取的是同一个快照，**必然相等，不能用来证明没降档**。防降档由两道闸保证：IsSameQualitySignature（段数/清晰度标识与快照不一致即整份作废）与 SelectVideoUrl（只接受 qn + codecid 都对得上的段）；真正能证伪降档的是失败分支的 quality-signature-changed / segment-missing。</remarks>
/// <param name="AudioQualityId">实际匹配到的音频段 id（等于快照值）.</param>
/// <param name="Failure">失败原因（成功时为 null）.</param>
internal readonly record struct MediaRefreshResult(
    string? VideoUrl,
    string? AudioUrl,
    string VideoQualityId,
    string? AudioQualityId,
    string? Failure)
{
    /// <summary>是否至少拿到一条可用地址.</summary>
    public bool HasAny => !string.IsNullOrEmpty(VideoUrl) || !string.IsNullOrEmpty(AudioUrl);
}

/// <summary>
/// 媒体源自带的「续期载体」（t116 P1）.
/// <para>
/// 为什么要有它：续期回调原先只挂在**媒体字节代理**（`MediaBufferProxyBridge` + `MediaAddressRefresher`）上，
/// 而那条链路被 <c>PrefetchProxyEnabled</c>（默认 false）整体挡着 ⇒ 默认配置下一次续期都不会发生。
/// 这里把同一套「按快照 qn + codecid 精挑」的续期能力挂到**媒体源本身**，播放器层直接用，与代理开关无关。
/// </para>
/// <para>
/// 三道「不降档」的闸照旧保留，一层没拆：
/// <list type="number">
/// <item><see cref="MediaAddressRefresher.IsSameQualitySignature"/>：段数/清晰度标识与快照不一致 → 整份作废；</item>
/// <item><see cref="MediaAddressRefresher.SelectVideoUrl"/>：只接受 qn + codecid 都对得上的那一段；</item>
/// <item>代理打开时，<c>MediaUpstreamAddress.TryReplace</c> 还要求路径相同（本类不参与代理内部路径）。</item>
/// </list>
/// </para>
/// </summary>
internal sealed class MediaPlaybackRecovery
{
    /// <summary>发起播放时的视频 qn 快照.</summary>
    public string VideoQualityId { get; init; } = string.Empty;

    /// <summary>发起播放时的视频 codecid 快照（可为 null）.</summary>
    public string? VideoCodecId { get; init; }

    /// <summary>发起播放时的音频段 id 快照（可为 null = 没有音轨）.</summary>
    public string? AudioQualityId { get; init; }

    /// <summary>显示名（日志用，形如「标题 · qn=80」）.</summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>
    /// 续期回调：一次调用只重取一次 playurl，同时挑回视频/音频两条轨.
    /// <para>
    /// 只重取一次而不是「视频一次、音频一次」，是因为两者共用同一份 playurl 响应；
    /// 分两次等于打两遍 CDN，且两次之间还可能拿到不同的签名批次.
    /// </para>
    /// </summary>
    public Func<CancellationToken, Task<MediaRefreshResult>>? Refresh { get; init; }
}
