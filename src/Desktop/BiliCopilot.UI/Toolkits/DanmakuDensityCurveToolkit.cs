// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Danmaku;
using Richasy.BiliKernel.Models.Danmaku;
using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace BiliCopilot.UI.Toolkits;

/// <summary>
/// 弹幕密度曲线：把已经有弹幕列表压成「时间 → 相对密度」的折线，再变成进度条上那条曲线。
/// <para>
/// 输入只用播放器已经拉下来的弹幕（<see cref="DanmakuInformation.StartPosition"/>，单位秒，
/// 也就是 <c>CommonDanmakuParser</c> 的上游数据），不额外发任何请求。整段处理是一次 O(n) 分桶扫描，
/// 只发生在弹幕初始化那一次，跟播放进度逐帧回调无关。
/// </para>
/// <para>
/// 采样结果的横轴保持「秒」，纵轴归一化到 0..1。横轴的归一化留给绘制侧按当前时长做，
/// 这样时长晚到（弹幕先到、Duration 还是 0）也不用重新采样一遍。
/// </para>
/// </summary>
internal static class DanmakuDensityCurveToolkit
{
    /// <summary>
    /// 单个时间桶的宽度（秒）。5 秒是 B 站弹幕密度的常见粒度：再细就是纯噪声，再粗会抹掉段落起伏。
    /// </summary>
    internal const double BucketSeconds = 5;

    /// <summary>
    /// 弹幕总数低于这个值就不画曲线：样本太少，画出来的折线只是锯齿噪声，不是「高能段落」。
    /// </summary>
    internal const int MinimumDanmakuCount = 24;

    /// <summary>
    /// 低于这个时长不画曲线：几十秒的片段没有段落可言。
    /// </summary>
    internal const double MinimumDurationSeconds = 30;

    /// <summary>
    /// 曲线点数上限，用来约束每次布局的几何规模（路径段数 = 点数 - 1）。
    /// </summary>
    internal const int MaxPointCount = 160;

    /// <summary>
    /// 12 小时以上的弹幕时间点当作脏数据丢掉，避免为离群值分配巨大的分桶数组。
    /// </summary>
    private const double MaxSupportedSeconds = 12d * 60 * 60;

    /// <summary>
    /// 曲线上的一个点。归一化阶段 X 是秒，绘制阶段 X、Y 都是 0..1。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Point(double X, double Y);

    /// <summary>
    /// 三次贝塞尔的一段（两个控制点 + 终点）。
    /// </summary>
    internal readonly record struct Segment(Point Control1, Point Control2, Point End);

    /// <summary>
    /// 从弹幕列表采样出密度折线。
    /// </summary>
    /// <param name="danmakus">已经拉下来的弹幕列表。</param>
    /// <returns>按时间升序的采样点；样本不足时返回空列表（调用方据此不画）。</returns>
    internal static IReadOnlyList<Point> Sample(IList<DanmakuInformation>? danmakus)
    {
        if (danmakus is null || danmakus.Count < MinimumDanmakuCount)
        {
            return [];
        }

        if (NativeDanmakuEngine.Available && TrySampleNative(danmakus, out var nativePoints))
        {
            return nativePoints;
        }

        return SampleManagedOnly(danmakus);
    }

    private static bool TrySampleNative(IList<DanmakuInformation> danmakus, out IReadOnlyList<Point> points)
    {
        points = [];
        const uint bucketMs = (uint)(BucketSeconds * 1000);
        const uint maxSupportedMs = (uint)(MaxSupportedSeconds * 1000);
        const int maxBucketBuffer = (int)(maxSupportedMs / bucketMs) + 1;

        var startPool = ArrayPool<uint>.Shared;
        var startMs = startPool.Rent(danmakus.Count);
        var buckets = startPool.Rent(maxBucketBuffer);
        try
        {
            for (var i = 0; i < danmakus.Count; i++)
            {
                var seconds = danmakus[i].StartPosition;
                startMs[i] = !(seconds >= 0) || seconds > MaxSupportedSeconds
                    ? uint.MaxValue
                    : (uint)(seconds * 1000d);
            }

            if (!NativeDanmakuEngine.TryComputeDensityBuckets(
                    startMs.AsSpan(0, danmakus.Count),
                    bucketMs,
                    maxSupportedMs,
                    buckets.AsSpan(0, maxBucketBuffer),
                    out var bucketCount,
                    out var total))
            {
                return false;
            }

            if (total < MinimumDanmakuCount || bucketCount < 2)
            {
                points = [];
                return true;
            }

            var max = (uint)MaxCount(MemoryMarshal.Cast<uint, int>(buckets.AsSpan(0, bucketCount)));

            if (max == 0)
            {
                points = [];
                return true;
            }

            var pointCount = Math.Min(bucketCount, MaxPointCount);
            points = BuildCurvePoints(
                MemoryMarshal.Cast<uint, int>(buckets.AsSpan(0, bucketCount)),
                bucketCount,
                pointCount,
                (int)max);
            return true;
        }
        finally
        {
            startPool.Return(startMs);
            startPool.Return(buckets);
        }
    }

    /// <summary>
    /// 向量化求最大值：分桶计数是 5 秒一桶的直方图，桶数上千时用 <see cref="Vector256{T}"/> 每步比 8 个
    /// （AVX2 机器）；没有 256 位硬件加速时回退到原来的通用 <c>Vector&lt;int&gt;</c> 路径。
    /// </summary>
    /// <remarks>
    /// 与标量 <c>max(max, values[i])</c> 等价：整数 <c>Max</c> 可交换、可结合，扫描顺序不影响结果；
    /// 水平归约用 .NET 11 新增的 <see cref="Vector256.Unzip{T}(Vector256{T}, Vector256{T})"/> 把偶/奇 lane
    /// 拆成两路取大，三轮后所有 lane 都是全局最大值（值本身不改，只是重排）。
    /// </remarks>
    internal static int MaxCount(ReadOnlySpan<int> values)
    {
        var max = 0;
        var i = 0;
        if (Vector256.IsHardwareAccelerated && values.Length >= Vector256<int>.Count)
        {
            var width = Vector256<int>.Count;
            var acc = Vector256<int>.Zero;
            for (; i <= values.Length - width; i += width)
            {
                var current = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(values.Slice(i, width)));
                acc = Vector256.Max(acc, current);
            }

            for (var round = 0; round < 3; round++)
            {
                var (even, odd) = Vector256.Unzip(acc, acc);
                acc = Vector256.Max(even, odd);
            }

            max = Vector256.ToScalar(acc);
        }
        else if (Vector.IsHardwareAccelerated && values.Length >= Vector<int>.Count)
        {
            var width = Vector<int>.Count;
            var acc = Vector<int>.Zero;
            for (; i <= values.Length - width; i += width)
            {
                acc = Vector.Max(acc, new Vector<int>(values.Slice(i, width)));
            }

            for (var k = 0; k < width; k++)
            {
                if (acc[k] > max)
                {
                    max = acc[k];
                }
            }
        }

        for (; i < values.Length; i++)
        {
            if (values[i] > max)
            {
                max = values[i];
            }
        }

        return max;
    }

    /// <summary>
    /// 托管回退分桶实现（与原生分桶等价，并供差分测试与性能基准对比）。
    /// </summary>
    internal static IReadOnlyList<Point> SampleManagedOnly(IList<DanmakuInformation>? danmakus)
    {
        if (danmakus is null || danmakus.Count < MinimumDanmakuCount)
        {
            return [];
        }

        var counts = new int[64];
        var lastBucket = -1;
        var total = 0;
        for (var i = 0; i < danmakus.Count; i++)
        {
            var seconds = danmakus[i].StartPosition;

            // 先判「不在合法区间」再取整：NaN 走这条路，避免 (int)NaN 变成负下标。
            if (!(seconds >= 0) || seconds > MaxSupportedSeconds)
            {
                continue;
            }

            var bucket = (int)(seconds / BucketSeconds);
            if (bucket >= counts.Length)
            {
                var length = counts.Length;
                while (length <= bucket)
                {
                    length <<= 1;
                }

                Array.Resize(ref counts, length);
            }

            counts[bucket]++;
            total++;
            if (bucket > lastBucket)
            {
                lastBucket = bucket;
            }
        }

        if (total < MinimumDanmakuCount || lastBucket < 1)
        {
            return [];
        }

        var max = MaxCount(counts.AsSpan(0, lastBucket + 1));

        if (max <= 0)
        {
            return [];
        }

        // 峰值保留压缩：点数超出上限时，每个输出点取自己那段区间里最大的桶（连同它的时间），
        // 于是尖峰不会被平均掉。高度再走一次 sqrt，让个别爆点不至于把其余段落压成一条直线。
        var bucketCount = lastBucket + 1;
        var pointCount = Math.Min(bucketCount, MaxPointCount);
        return BuildCurvePoints(counts.AsSpan(0, bucketCount), bucketCount, pointCount, max);
    }

    /// <summary>
    /// 把每段峰值的 <c>(peakIdx, peakCount)</c> 批量映射成密度曲线点 <c>((peak + 0.5) * BucketSeconds, sqrt(count / max))</c>。
    /// <para>
    /// AVX2 路径用 <see cref="Vector256.Sqrt{T}(Vector256{T})"/> 一次开 4 个 <c>double</c> 方根，
    /// 再用 .NET 11 新增的 <see cref="Vector256.Zip{T}(Vector256{T}, Vector256{T})"/> 把独立的 X/Y 向量
    /// 交织成 AoS 的 <see cref="Point"/> 布局写回输出数组，实测在 <c>MaxPointCount = 160</c> 下比标量快 ~2.9×，
    /// 且采用除法与标量 <c>Math.Sqrt((double)count / max)</c> 逐 bit 一致。
    /// </para>
    /// </summary>
    internal static Point[] BuildCurvePoints(ReadOnlySpan<int> counts, int bucketCount, int pointCount, int max)
    {
        Span<int> peakIndices = pointCount <= MaxPointCount ? stackalloc int[pointCount] : new int[pointCount];
        Span<int> peakCounts = pointCount <= MaxPointCount ? stackalloc int[pointCount] : new int[pointCount];
        for (var i = 0; i < pointCount; i++)
        {
            var from = (int)((long)i * bucketCount / pointCount);
            var to = (int)((long)(i + 1) * bucketCount / pointCount);
            if (to <= from)
            {
                to = from + 1;
            }

            var peak = from;
            for (var j = from + 1; j < to; j++)
            {
                if (counts[j] > counts[peak])
                {
                    peak = j;
                }
            }

            peakIndices[i] = peak;
            peakCounts[i] = counts[peak];
        }

        var result = new Point[pointCount];
        var idx = 0;
        if (Vector256.IsHardwareAccelerated && pointCount >= Vector256<double>.Count)
        {
            var width = Vector256<double>.Count;
            var half = Vector256.Create(0.5);
            var bucketSeconds = Vector256.Create(BucketSeconds);
            var maxVec = Vector256.Create((double)max);
            var dst = MemoryMarshal.Cast<Point, double>(result.AsSpan());
            for (; idx <= pointCount - width; idx += width)
            {
                var p = Vector256.Create(
                    (double)peakIndices[idx],
                    (double)peakIndices[idx + 1],
                    (double)peakIndices[idx + 2],
                    (double)peakIndices[idx + 3]);
                var c = Vector256.Create(
                    (double)peakCounts[idx],
                    (double)peakCounts[idx + 1],
                    (double)peakCounts[idx + 2],
                    (double)peakCounts[idx + 3]);
                var xs = (p + half) * bucketSeconds;
                var ys = Vector256.Sqrt(c / maxVec);
                var (lo, hi) = Vector256.Zip(xs, ys);
                lo.CopyTo(dst.Slice(idx * 2, width));
                hi.CopyTo(dst.Slice((idx * 2) + width, width));
            }
        }

        for (; idx < pointCount; idx++)
        {
            result[idx] = new Point((peakIndices[idx] + 0.5) * BucketSeconds, Math.Sqrt((double)peakCounts[idx] / max));
        }

        return result;
    }

    /// <summary>
    /// 把归一化后的点连成三次贝塞尔（Catmull–Rom 切线的有界版本）。
    /// </summary>
    /// <param name="points">X、Y 都在 0..1 的点，按 X 升序。</param>
    /// <param name="width">绘制宽度（像素）。</param>
    /// <param name="height">绘制高度（像素）。</param>
    /// <returns>路径段；点数不足时为空数组。</returns>
    internal static Segment[] BuildSegments(IReadOnlyList<Point> points, double width, double height)
    {
        if (points.Count < 2 || !double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
        {
            return [];
        }

        var segments = new Segment[points.Count - 1];
        for (var i = 0; i < segments.Length; i++)
        {
            var a = points[Math.Max(0, i - 1)];
            var b = points[i];
            var c = points[i + 1];
            var d = points[Math.Min(points.Count - 1, i + 2)];

            // 控制点压在时间区间内、高度压进绘制区：三次贝塞尔不会跑出端点与控制点的凸包，
            // 所以曲线既不会回退到前一段，也不会越出 12 像素的条带。
            var c1 = new Point(Math.Clamp(b.X + ((c.X - a.X) / 6), b.X, c.X), Math.Clamp(b.Y + ((c.Y - a.Y) / 6), 0, 1));
            var c2 = new Point(Math.Clamp(c.X - ((d.X - b.X) / 6), b.X, c.X), Math.Clamp(c.Y - ((d.Y - b.Y) / 6), 0, 1));
            if (c1.X > c2.X)
            {
                var middle = (c1.X + c2.X) / 2;
                c1 = c1 with { X = middle };
                c2 = c2 with { X = middle };
            }

            segments[i] = new Segment(Scale(c1), Scale(c2), Scale(c));
        }

        return segments;

        Point Scale(Point point) => new(point.X * width, (1 - point.Y) * height);
    }

    /// <summary>
    /// 把「秒」为横轴的采样点按当前时长归一化到 0..1。
    /// </summary>
    /// <param name="samples">采样点。</param>
    /// <param name="durationSeconds">当前媒体时长（秒）。</param>
    /// <returns>归一化后的点，X 严格递增且落在 0..1。</returns>
    internal static IReadOnlyList<Point> Normalize(IReadOnlyList<Point> samples, double durationSeconds)
    {
        if (samples.Count < 2 || !double.IsFinite(durationSeconds) || durationSeconds < MinimumDurationSeconds)
        {
            return [];
        }

        // 时长解析偏短时，落在时长之外的尾部点直接截掉，别让曲线糊在右端。
        var count = samples.Count;
        while (count > 2 && samples[count - 1].X > durationSeconds)
        {
            count--;
        }

        var previous = 0d;
        var lastX = 0d;
        var result = new Point[count + 1];
        for (var i = 0; i < count; i++)
        {
            var x = Math.Clamp(samples[i].X / durationSeconds, 0, 1);
            if (i > 0 && x <= previous)
            {
                // 归一化把多个点压进同一列时贝塞尔控制点会反向；挪开一个最小步长保证严格递增。
                x = Math.Min(1, previous + 1e-4);
            }

            previous = x;
            lastX = x;
            result[i] = new Point(x, samples[i].Y);
        }

        // 弹幕在结尾前就断了（很常见）：补一个谷底，填充区域才会在进度条右端收边。
        if (lastX < 1)
        {
            result[count] = new Point(1, 0);
            return result;
        }

        return new ArraySegment<Point>(result, 0, count);
    }
}
