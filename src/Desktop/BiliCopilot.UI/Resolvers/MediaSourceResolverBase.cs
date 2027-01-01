// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Media;
using Richasy.MpvKernel.Player;
using Richasy.MpvKernel.Player.Models;

namespace BiliCopilot.UI.Resolvers;

internal readonly record struct ResolveSegmentTiming(double DetailApiMs, double UnlockApiMs, double ProbeMs);

internal abstract class MediaSourceResolverBase : IMpvMediaSourceResolver
{
    private static long s_nextInstanceId;

    internal long InstanceId { get; } = Interlocked.Increment(ref s_nextInstanceId);

    internal CdnPlayback? PendingSwitch { get; set; }
    internal CdnPlayback? SelectedRoutes { get; private protected set; }

    /// <summary>上一次取源的分段耗时（detail-api / unlock-api / probe，毫秒）.</summary>
    internal ResolveSegmentTiming LastResolveTiming { get; private protected set; }

    public IntPtr WindowHandle { get; set; }

    /// <summary>
    /// 本媒体源使用的代理归属键（含窗口/解析器实例标识，用于多窗口隔离释放）.
    /// </summary>
    internal virtual string? ProxyOwnerKey => null;

    protected string GetProxyInstanceToken()
        => WindowHandle != IntPtr.Zero
            ? string.Create(CultureInfo.InvariantCulture, $"w{WindowHandle.ToInt64()}")
            : string.Create(CultureInfo.InvariantCulture, $"r{InstanceId}");

    /// <summary>
    /// 本媒体源自带的续期载体（t116 P1）：播放器层读失败时先按它续期，再考虑全量重载.
    /// <para>
    /// 默认 null = 没有续期能力（行为与改动前完全一致）。点播/番剧解析器在
    /// <c>GetSourceAsync</c> 里用 <see cref="MediaBufferProxyBridge.CreatePlaybackRecovery"/> 建好它，
    /// **与代理开关 <c>PrefetchProxyEnabled</c> 无关** —— 这正是本次要解决的入口问题.
    /// </para>
    /// </summary>
    internal MediaPlaybackRecovery? Recovery { get; set; }

    public abstract Task<MpvMediaSource> GetSourceAsync();

    public abstract IMpvMediaSourceResolver Clone();

    /// <summary>
    /// 把续期拿到的新地址暂存起来：下一次 <see cref="GetSourceAsync"/> 直接用它，**不再重解析 playurl**
    /// （重解析会重排 CDN 候选、还可能触发画质解锁，等于把"续期"变成"换档"）。
    /// </summary>
    /// <param name="videoUrl">新的视频地址（null = 沿用原地址）.</param>
    /// <param name="audioUrl">新的音频地址（null = 沿用原地址）.</param>
    /// <returns>是否接受（默认不支持 = false，调用方按续期失败处置）.</returns>
    internal virtual bool TryStageRefreshedAddress(string? videoUrl, string? audioUrl) => false;
}
