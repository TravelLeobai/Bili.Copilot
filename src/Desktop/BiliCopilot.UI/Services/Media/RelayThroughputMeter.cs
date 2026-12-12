// Copyright (c) Bili Copilot. All rights reserved.

using System.Diagnostics;
using System.Globalization;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 一条登记上的传输样本（一个采样窗口的结论）.
/// </summary>
/// <param name="Bytes">窗口内从上游拉到的字节数（不含本地缓存命中）.</param>
/// <param name="WallMilliseconds">窗口墙钟时间.</param>
/// <param name="UpstreamWaitMilliseconds">其中花在「等上游出块」上的时间.</param>
/// <param name="WriteBlockedMilliseconds">其中花在「往播放器 socket 写」上的时间.</param>
/// <param name="CachedBytes">窗口内本地缓存命中直接给出的字节数.</param>
/// <param name="Segments">窗口内切出的段数.</param>
/// <param name="Stalls">窗口内「写阻塞超过阈值」的段数（下游背压或播放器不读）.</param>
public readonly record struct RelayThroughputSnapshot(
    long Bytes,
    double WallMilliseconds,
    double UpstreamWaitMilliseconds,
    double WriteBlockedMilliseconds,
    long CachedBytes,
    int Segments,
    int Stalls)
{
    /// <summary>
    /// 上游真实吞吐（字节/秒）：只用「从上游真取到字节」算，本地缓存与下游背压都不计入.
    /// </summary>
    public double UpstreamBytesPerSecond => WallMilliseconds <= 0d
        ? 0d
        : Bytes * 1000d / WallMilliseconds;

    /// <summary>
    /// 等上游占墙钟的比例.
    /// </summary>
    public double UpstreamWaitRatio => WallMilliseconds <= 0d
        ? 0d
        : Math.Clamp(UpstreamWaitMilliseconds / WallMilliseconds, 0d, 1d);

    /// <summary>
    /// 是否判定为「受限的是上游网络」：等上游超过墙钟一半，且窗口内确实有上游流量.
    /// <para>
    /// 判据刻意排除两种情况：下游背压（写阻塞长、但等上游不长）与纯缓存读取
    /// （窗口内没有上游字节）。这两类都不是 CDN 的问题，不该触发换节点.
    /// </para>
    /// </summary>
    public bool IsNetworkLimited => Bytes > 0 && UpstreamWaitRatio >= RelayThroughputMeter.NetworkLimitedRatio;

    /// <inheritdoc/>
    public override string ToString()
        => string.Create(
            CultureInfo.InvariantCulture,
            $"up={Bytes / 1024d:F1}KiB wall={WallMilliseconds:F0}ms waitUp={UpstreamWaitMilliseconds:F0}ms write={WriteBlockedMilliseconds:F0}ms cached={CachedBytes / 1024}KiB segs={Segments} stalls={Stalls} rate={UpstreamBytesPerSecond / 1024d:F0}KiB/s netLimited={IsNetworkLimited}");
}

/// <summary>
/// 上游吞吐采样器（背压切分法）.
/// <para>
/// 只做观测，不改任何行为：播放器不读的时候写会阻塞，那时「等上游」并不长——把这两种慢分开，
/// 才谈得上「判 CDN 还是判播放器」。切段规则照上游 RelayThroughputMeter：一次写阻塞超过
/// <see cref="StallThreshold"/> 就记一次 stall 并切段；写恢复正常后重新积累.
/// </para>
/// <para>
/// 一条登记一个实例（<see cref="MediaProxyRegistration.Throughput"/>），不跨登记聚合：
/// 视频与音频是两条独立登记，混在一起算就永远分不清是哪一条在慢.
/// </para>
/// </summary>
public sealed class RelayThroughputMeter
{
    /// <summary>
    /// 等上游占墙钟超过这个比例就判「受限的是上游网络」.
    /// </summary>
    public const double NetworkLimitedRatio = 0.5d;

    /// <summary>
    /// 写阻塞超过这个时长就切段（判为下游背压/播放器不读）.
    /// </summary>
    public static readonly TimeSpan StallThreshold = TimeSpan.FromMilliseconds(25);

    /// <summary>
    /// 写恢复到这个时长以内视为「续上读取」，不必因为上一次 stall 就另起一段.
    /// </summary>
    public static readonly TimeSpan ResumeThreshold = TimeSpan.FromMilliseconds(2);

    /// <summary>
    /// 一个采样窗口的最大跨度：超过就结算并清零，保证快照反映「最近」而不是「全程平均」.
    /// </summary>
    public static readonly TimeSpan WindowSpan = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();

    private long _windowBytes;
    private double _windowWallMs;
    private double _windowUpstreamWaitMs;
    private double _windowWriteMs;
    private long _windowCachedBytes;
    private int _windowSegments;
    private int _windowStalls;
    private long _windowStartedTicks;

    private RelayThroughputSnapshot _last = new(0, 0d, 0d, 0d, 0, 0, 0);
    private bool _lastReportedNetworkLimited;
    private int _blocksSinceReport;

    /// <summary>
    /// 每这么多块允许核一次结论（只观测；落在采样器内部，视频/音频各自计数，互不干扰）.
    /// </summary>
    public const int ReportInterval = 16;

    /// <summary>
    /// 是否到了「可以核一次结论」的时机（每 <see cref="ReportInterval"/> 块放行一次）.
    /// </summary>
    /// <returns>该核就 true.</returns>
    public bool TryBeginReport()
        => Interlocked.Increment(ref _blocksSinceReport) % ReportInterval == 0;

    /// <summary>
    /// 记一块的传输情况（上游取块或本地缓存命中）.
    /// </summary>
    /// <param name="bytes">这一块真正写给播放器的字节数.</param>
    /// <param name="fromCache">是否本地缓存命中（命中时 <paramref name="upstreamWait"/> 不计入等上游）.</param>
    /// <param name="upstreamWait">等这一块出块的时间（含同一块 flight 的排队）.</param>
    /// <param name="writeDuration">把这一块写进播放器 socket 的时间.</param>
    /// <returns>这次写是否构成一次 stall（写阻塞超过阈值）.</returns>
    public bool RecordBlock(int bytes, bool fromCache, TimeSpan upstreamWait, TimeSpan writeDuration)
    {
        if (bytes <= 0)
        {
            return false;
        }

        var stalled = writeDuration >= StallThreshold;
        lock (_gate)
        {
            // 先把过期的旧窗口结算掉，再记这一块：否则这一块会被记到「快要结算的旧窗口」里，
            // 快照反映的就成了上一段时间的平均值.
            RotateIfDue();
            EnsureWindowStarted();
            var wait = fromCache ? TimeSpan.Zero : upstreamWait;
            _windowWallMs += wait.TotalMilliseconds + writeDuration.TotalMilliseconds;
            _windowWriteMs += writeDuration.TotalMilliseconds;
            if (fromCache)
            {
                _windowCachedBytes += bytes;
            }
            else
            {
                _windowBytes += bytes;
                _windowUpstreamWaitMs += upstreamWait.TotalMilliseconds;
            }

            _windowSegments++;
            if (stalled)
            {
                _windowStalls++;
            }
        }

        return stalled;
    }

    /// <summary>
    /// 取当前窗口快照（窗口超时则先结算；窗口还开着时给「活窗口」的即时结论）.
    /// </summary>
    /// <returns>窗口快照.</returns>
    public RelayThroughputSnapshot Snapshot()
    {
        lock (_gate)
        {
            RotateIfDue();

            // 窗口还开着：把当前窗口的计数直接投影成快照，但**不清零** ——
            // 观测不该因为别人读了一次快照就把样本分段.
            return _windowSegments > 0 ? BuildSnapshot() : _last;
        }
    }

    /// <summary>
    /// 是否刚刚从「不受限」翻成「上游受限」：用于只记一次日志，不刷屏.
    /// </summary>
    /// <param name="snapshot">最新快照.</param>
    /// <returns>本次是否是新出现的上游受限.</returns>
    public bool NoteNetworkLimitedTransition(RelayThroughputSnapshot snapshot)
    {
        var limited = snapshot.IsNetworkLimited;
        lock (_gate)
        {
            if (limited == _lastReportedNetworkLimited)
            {
                return false;
            }

            _lastReportedNetworkLimited = limited;
            return limited;
        }
    }

    /// <summary>
    /// 结算窗口（调用方负责持锁）：把当前窗口收成 <see cref="_last"/> 并清零.
    /// 窗口内没有任何样本时保留上一次的结论，避免「刚结算完快照变全 0」.
    /// </summary>
    private void Settle()
    {
        if (_windowSegments == 0)
        {
            _windowStartedTicks = 0;
            return;
        }

        _last = BuildSnapshot();

        _windowBytes = 0;
        _windowWallMs = 0d;
        _windowUpstreamWaitMs = 0d;
        _windowWriteMs = 0d;
        _windowCachedBytes = 0;
        _windowSegments = 0;
        _windowStalls = 0;
        _windowStartedTicks = 0;
    }

    private RelayThroughputSnapshot BuildSnapshot()
        => new(
            _windowBytes,
            _windowWallMs,
            _windowUpstreamWaitMs,
            _windowWriteMs,
            _windowCachedBytes,
            _windowSegments,
            _windowStalls);

    private void EnsureWindowStarted()
    {
        if (_windowStartedTicks == 0)
        {
            _windowStartedTicks = Stopwatch.GetTimestamp();
        }
    }

    private void RotateIfDue()
    {
        if (_windowStartedTicks != 0 && Stopwatch.GetElapsedTime(_windowStartedTicks) >= WindowSpan)
        {
            Settle();
        }
    }
}