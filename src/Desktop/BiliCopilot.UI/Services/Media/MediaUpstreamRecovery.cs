// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 一次上游取块失败的分类.
/// <para>
/// 分类决定处置：签名/节点拒绝可以换地址，短时超时可以原地退避重试，
/// 而 404 这类「地址真错了」不该拿同一份签名反复打（§5.4 禁止无证据的反复探测）.
/// </para>
/// </summary>
public enum MediaUpstreamFailureKind
{
    /// <summary>没失败.</summary>
    None,

    /// <summary>上游明确拒绝：403 / 412 / 429（签名过期、节点限流都可能）.</summary>
    Retryable,

    /// <summary>短时故障：超时、连接被拒、读中断.</summary>
    Transient,

    /// <summary>确定性错误：404 / 410、上游忽略 Range 又不在文件开头 —— 重试没有意义.</summary>
    Permanent,
}

/// <summary>
/// 恢复动作.
/// </summary>
public enum MediaUpstreamRecoveryAction
{
    /// <summary>同一地址退避后重试.</summary>
    RetrySameAddress,

    /// <summary>换成同一媒体实体的备用地址（换节点），缓存不丢.</summary>
    RotateAddress,

    /// <summary>让上层刷新签名（续期），拿到新地址后再试.</summary>
    RefreshAddress,

    /// <summary>放弃：把失败如实交回上层，不伪造数据.</summary>
    GiveUp,
}

/// <summary>
/// 恢复上限（照 t62 的口径 4/2/1：总尝试 4 次、换地址 2 次、续期 1 次）.
/// </summary>
public sealed class MediaUpstreamRecoveryOptions
{
    /// <summary>
    /// 单块最多尝试次数（含首发）.
    /// </summary>
    public int MaxAttempts { get; set; } = 4;

    /// <summary>
    /// 最多换几次地址（同实体备用节点）.
    /// </summary>
    public int MaxAddressRotations { get; set; } = 2;

    /// <summary>
    /// 最多续期几次.
    /// </summary>
    public int MaxRefreshes { get; set; } = 1;

    /// <summary>
    /// 签名剩余寿命低于这个值就优先续期而不是原地重试.
    /// </summary>
    public TimeSpan ExpiryRefreshMargin { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 原地重试的退避基数（第 n 次失败等待 base * 2^(n-1)）.
    /// </summary>
    public TimeSpan RetryBackoff { get; set; } = TimeSpan.FromMilliseconds(200);
}

/// <summary>
/// 一块数据的上游恢复状态机（纯逻辑，不碰网络，便于单测）.
/// <para>
/// 设计原则（§5.3 / §5.4 / §5.8）：
/// <list type="bullet">
/// <item>签名快过期时<b>不许</b>原地重试同一个地址 —— 重试一个已经过期的 URL 只会再拿一次 403；</item>
/// <item>换地址只换到同一实体（同路径）的备用节点，绝不改画质/音轨，也不改内容身份；</item>
/// <item>短时故障先原地退避，连续失败才考虑换节点；总次数有上限，不会无限循环；</item>
/// <item>确定性错误直接放弃，把失败如实交回上层.</item>
/// </list>
/// </para>
/// </summary>
public sealed class MediaUpstreamRecoveryState(MediaUpstreamRecoveryOptions options)
{
    private readonly MediaUpstreamRecoveryOptions _options = options ?? throw new ArgumentNullException(nameof(options));

    /// <summary>
    /// 已经尝试过几次（含首发）.
    /// </summary>
    public int Attempts { get; private set; }

    /// <summary>
    /// 已经换过几次地址.
    /// </summary>
    public int Rotations { get; private set; }

    /// <summary>
    /// 已经续期过几次.
    /// </summary>
    public int Refreshes { get; private set; }

    /// <summary>
    /// 最后一次失败的分类（诊断用）.
    /// </summary>
    public MediaUpstreamFailureKind LastFailure { get; private set; }

    /// <summary>
    /// 发一次请求之前登记尝试次数.
    /// </summary>
    public void NoteAttempt() => Attempts++;

    /// <summary>
    /// 失败之后决定下一步做什么.
    /// </summary>
    /// <param name="kind">失败分类.</param>
    /// <param name="address">当前地址（用来判签名是否临近过期）.</param>
    /// <param name="hasAlternate">是否有同一实体的备用地址可换.</param>
    /// <param name="canRefresh">上层是否提供了续期回调.</param>
    /// <returns>下一步动作.</returns>
    public MediaUpstreamRecoveryAction NoteFailure(
        MediaUpstreamFailureKind kind,
        MediaUpstreamAddress address,
        bool hasAlternate,
        bool canRefresh)
    {
        LastFailure = kind;
        if (kind == MediaUpstreamFailureKind.None)
        {
            return MediaUpstreamRecoveryAction.GiveUp;
        }

        if (kind == MediaUpstreamFailureKind.Permanent)
        {
            return MediaUpstreamRecoveryAction.GiveUp;
        }

        if (Attempts >= _options.MaxAttempts)
        {
            return MediaUpstreamRecoveryAction.GiveUp;
        }

        var nearExpiry = address.IsNearExpiry(_options.ExpiryRefreshMargin);

        if (kind == MediaUpstreamFailureKind.Retryable)
        {
            if (nearExpiry)
            {
                // 签名快没了：先续期；没有续期能力就换节点（不同节点可能不校验同一份截止时间）；
                // 两样都没有就到此为止 —— 绝不原地重试一个已过期的 URL.
                if (canRefresh && Refreshes < _options.MaxRefreshes)
                {
                    Refreshes++;
                    return MediaUpstreamRecoveryAction.RefreshAddress;
                }

                if (hasAlternate && Rotations < _options.MaxAddressRotations)
                {
                    Rotations++;
                    return MediaUpstreamRecoveryAction.RotateAddress;
                }

                return MediaUpstreamRecoveryAction.GiveUp;
            }

            // 签名看着还新鲜却 403：更像节点级拒绝，换节点比原地重试更有意义；
            // 节点都换完仍 403（或没有备用节点）时，若上层能续期则续期一次拿新签名.
            if (hasAlternate && Rotations < _options.MaxAddressRotations)
            {
                Rotations++;
                return MediaUpstreamRecoveryAction.RotateAddress;
            }

            if (canRefresh && Refreshes < _options.MaxRefreshes)
            {
                Refreshes++;
                return MediaUpstreamRecoveryAction.RefreshAddress;
            }

            return MediaUpstreamRecoveryAction.RetrySameAddress;
        }

        // 短时故障：先退避重试；连输两次再考虑换节点（单次抖动不必惊动 CDN 切换）.
        if (Attempts >= 2 && hasAlternate && Rotations < _options.MaxAddressRotations)
        {
            Rotations++;
            return MediaUpstreamRecoveryAction.RotateAddress;
        }

        return MediaUpstreamRecoveryAction.RetrySameAddress;
    }

    /// <summary>
    /// 下一次尝试前的退避.
    /// </summary>
    /// <returns>等待时长（首次为 0）.</returns>
    public TimeSpan NextDelay()
    {
        if (Attempts <= 0)
        {
            return TimeSpan.Zero;
        }

        var factor = 1 << Math.Min(Attempts - 1, 4);
        return _options.RetryBackoff * factor;
    }

    /// <summary>
    /// 日志摘要.
    /// </summary>
    /// <returns>形如 <c>attempts=2 rot=1 refresh=0 last=Retryable</c>.</returns>
    public override string ToString()
        => string.Create(
            CultureInfo.InvariantCulture,
            $"attempts={Attempts} rot={Rotations} refresh={Refreshes} last={LastFailure}");
}
