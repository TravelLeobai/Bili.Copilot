// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// DASH 段的 SIDX（Segment Index Box）解析结果：把「时间」换算成「字节」.
/// <para>
/// 为什么需要它：预取的目标是「前 N 秒」，而缓存与代理是按字节工作的。
/// 只有 SIDX 里的 <c>referenced_size / subsegment_duration</c> 能给出真实映射；
/// 只看标称码率估算会因为场景切换、码率自适应而偏出一大截
/// （偏小 → 前 N 秒没拉够；偏大 → 白拉一段没人看的数据）。
/// </para>
/// <para>
/// 当原生索引引擎可用时，解析与二分查找均在 Rust 侧执行并驻留持久化句柄；
/// 不可用时自动退回等价的托管 C# 实现。
/// </para>
/// </summary>
public sealed class MediaSegmentIndex : IDisposable
{
    private const int MaxMp4ScanDepth = 16;

    private readonly NativeMediaIndex.NativeSidxHandle? _nativeHandle;
    private readonly long[]? _sizes;
    private readonly double[]? _cumulativeSeconds;
    private readonly long[]? _cumulativeBytes;

    private MediaSegmentIndex(
        int version,
        long referenceId,
        int timescale,
        long earliestPresentationTime,
        long firstOffset,
        long[] sizes,
        long[] durations,
        int nestedIndexCount)
    {
        Version = version;
        ReferenceId = referenceId;
        Timescale = timescale;
        EarliestPresentationTime = earliestPresentationTime;
        FirstOffset = firstOffset;
        _sizes = sizes;
        NestedIndexCount = nestedIndexCount;
        ReferenceCount = sizes.Length;

        _cumulativeSeconds = new double[sizes.Length];
        _cumulativeBytes = new long[sizes.Length];

        // 秒数是浮点前缀和，加法顺序会影响最后几 bit，保留原标量顺序逐项累加。
        double seconds = 0;
        for (var i = 0; i < sizes.Length; i++)
        {
            seconds += durations[i] / (double)timescale;
            _cumulativeSeconds[i] = seconds;
        }

        // 字节数是整数前缀和：加法可结合，可以分块向量化；结果与逐项累加逐 bit 相同。
        BuildCumulativeBytes(sizes, _cumulativeBytes);

        TotalDurationSeconds = _cumulativeSeconds.Length == 0 ? 0 : _cumulativeSeconds[^1];
        TotalMediaBytes = _cumulativeBytes.Length == 0 ? 0 : _cumulativeBytes[^1];
    }

    /// <summary>
    /// 构造 <c>sizes</c> 的包含式前缀和（累计字节）。
    /// <para>
    /// AVX2 上用 <see cref="Vector256{T}"/> 一次加 4 个 <c>long</c>：先用 .NET 11 新增的
    /// <see cref="Vector256.ConcatUpperLower{T}(Vector256{T}, Vector256{T})"/> 把向量错开半宽（2 个 lane），
    /// 得到 <c>[a0, a1, a0+a2, a1+a3]</c>；再用 <c>Shuffle</c> 错开 1 个 lane 补齐间隔，
    /// 得到块内前缀和。每块加上前一块的进位 <c>carry</c> 后写回，块尾最大 lane 作为下一块进位。
    /// </para>
    /// <para>
    /// 与逐项 <c>sum += sizes[i]</c> 等价：<c>long</c> 加法可结合且无浮点舍入，只要不溢出（媒体分片字节数
    /// 远小于 <see cref="long.MaxValue"/>），两种顺序结果完全相同。机器不支持 256 位加速时退回标量路径。
    /// </para>
    /// </summary>
    /// <param name="sizes">每个子段的字节数.</param>
    /// <param name="cumulative">与 <paramref name="sizes"/> 等长的累计字节输出.</param>
    internal static void BuildCumulativeBytes(ReadOnlySpan<long> sizes, Span<long> cumulative)
    {
        if (cumulative.Length < sizes.Length)
        {
            throw new ArgumentException("输出区间长度不能小于输入长度.", nameof(cumulative));
        }

        var i = 0;
        long carry = 0;
        if (Vector256.IsHardwareAccelerated && sizes.Length >= Vector256<long>.Count)
        {
            var width = Vector256<long>.Count;
            var zero = Vector256<long>.Zero;
            var keepFirst = Vector256.Create(0L, -1L, -1L, -1L);
            for (; i <= sizes.Length - width; i += width)
            {
                var values = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(sizes.Slice(i, width)));

                // 错开 2 个 lane：[a0, a1, a2, a3] + [0, 0, a0, a1]
                var block = values + Vector256.ConcatUpperLower(zero, values);

                // 再错开 1 个 lane：[b0, b1, b2, b3] + [0, b0, b1, b2]
                var shifted = Vector256.Shuffle(block, Vector256.Create(0L, 0L, 1L, 2L)) & keepFirst;
                block += shifted;

                block += Vector256.Create(carry);
                block.CopyTo(cumulative.Slice(i, width));
                carry = block.GetElement(width - 1);
            }
        }

        for (; i < sizes.Length; i++)
        {
            carry += sizes[i];
            cumulative[i] = carry;
        }
    }

    private MediaSegmentIndex(NativeMediaIndex.NativeSidxHandle nativeHandle, NativeMediaIndex.SidxMetadata metadata)
    {
        _nativeHandle = nativeHandle;
        Version = metadata.Version;
        ReferenceId = metadata.ReferenceId;
        Timescale = metadata.Timescale;
        EarliestPresentationTime = metadata.EarliestPresentationTime;
        FirstOffset = metadata.FirstOffset;
        ReferenceCount = metadata.ReferenceCount;
        NestedIndexCount = metadata.NestedIndexCount;
        TotalDurationSeconds = metadata.TotalDurationSeconds;
        TotalMediaBytes = metadata.TotalBytes;
    }

    /// <summary>
    /// SIDX 版本（0 或 1）.
    /// </summary>
    public int Version { get; }

    /// <summary>
    /// reference_ID.
    /// </summary>
    public long ReferenceId { get; }

    /// <summary>
    /// timescale（每秒多少个时间单位）.
    /// </summary>
    public int Timescale { get; }

    /// <summary>
    /// earliest_presentation_time.
    /// </summary>
    public long EarliestPresentationTime { get; }

    /// <summary>
    /// first_offset：SIDX 盒结尾到第一个子段起始的距离.
    /// </summary>
    public long FirstOffset { get; }

    /// <summary>
    /// 引用段数量.
    /// </summary>
    public int ReferenceCount { get; }

    /// <summary>
    /// 引用到「另一个 SIDX」的条数（分层索引；B 站 dash 里通常为 0，
    /// 非 0 时时间→字节的线性映射只能算近似）.
    /// </summary>
    public int NestedIndexCount { get; }

    /// <summary>
    /// 整段可用时长（秒）.
    /// </summary>
    public double TotalDurationSeconds { get; }

    /// <summary>
    /// 全部子段的累计字节总数.
    /// </summary>
    public long TotalMediaBytes { get; }

    /// <summary>
    /// 当前实例是否由 Rust 原生索引引擎支撑（用于自检与诊断）.
    /// </summary>
    internal bool IsNativeBacked => _nativeHandle is { IsInvalid: false, IsClosed: false };

    /// <summary>
    /// 覆盖 <paramref name="seconds"/> 秒所需的字节数（向上取整到整段）.
    /// </summary>
    /// <param name="seconds">目标秒数.</param>
    /// <returns>字节数；秒数 &lt;= 0 时返回 0.</returns>
    public long GetByteLengthForSeconds(double seconds)
    {
        if (_nativeHandle is { IsInvalid: false, IsClosed: false } handle
            && NativeMediaIndex.TryGetSidxBytesForSeconds(handle, seconds, out var nativeBytes))
        {
            return nativeBytes;
        }

        if (_cumulativeSeconds is null || _cumulativeBytes is null || _cumulativeSeconds.Length == 0 || double.IsNaN(seconds) || seconds <= 0)
        {
            return 0;
        }

        if (seconds >= TotalDurationSeconds)
        {
            return _cumulativeBytes[^1];
        }

        var index = Array.BinarySearch(_cumulativeSeconds, seconds);
        if (index >= 0)
        {
            // 正好落在段边界上：这一段的字节也算进去（含边界更安全）.
            return _cumulativeBytes[index];
        }

        var insertion = ~index;
        return insertion >= _cumulativeBytes.Length
            ? _cumulativeBytes[^1]
            : _cumulativeBytes[insertion];
    }

    /// <summary>
    /// 把时间点映射到「某个子段」的字节区间.
    /// 偏移量以媒体数据起点（即 <c>indexEnd + FirstOffset</c>）为 0 计算.
    /// </summary>
    /// <param name="seconds">相对媒体起点的秒数.</param>
    /// <param name="mediaDataStart">媒体数据在文件里的绝对起点.</param>
    /// <param name="start">子段绝对起点.</param>
    /// <param name="length">子段字节数.</param>
    /// <returns>是否命中（时间超出总时长时返回最后一个子段）.</returns>
    public bool TryMapTime(double seconds, long mediaDataStart, out long start, out long length)
    {
        if (_nativeHandle is { IsInvalid: false, IsClosed: false } handle
            && NativeMediaIndex.TryMapSidxTime(handle, seconds, mediaDataStart, out start, out length, out var matched))
        {
            return matched;
        }

        start = 0;
        length = 0;
        if (_sizes is null || _cumulativeSeconds is null || _cumulativeBytes is null || _sizes.Length == 0)
        {
            return false;
        }

        if (double.IsNaN(seconds) || seconds < 0)
        {
            seconds = 0;
        }

        var index = Array.BinarySearch(_cumulativeSeconds, seconds);
        if (index < 0)
        {
            index = ~index;
        }

        index = Math.Clamp(index, 0, _sizes.Length - 1);
        var offset = index == 0 ? 0 : _cumulativeBytes[index - 1];
        start = mediaDataStart + offset;
        length = _sizes[index];
        return true;
    }

    /// <summary>
    /// 计算时间窗 <c>[currentTimeSeconds, currentTimeSeconds + lookaheadSeconds]</c> 覆盖的子段字节区间.
    /// </summary>
    /// <param name="currentTimeSeconds">当前播放时间（秒）.</param>
    /// <param name="lookaheadSeconds">向前预取时长（秒）.</param>
    /// <param name="mediaDataStart">媒体数据在文件里的绝对起点.</param>
    /// <returns>覆盖该时间窗的子段合并字节区间；无可用数据时返回空区间.</returns>
    public MediaByteRange GetPrefetchWindow(double currentTimeSeconds, double lookaheadSeconds, long mediaDataStart)
    {
        if (_nativeHandle is { IsInvalid: false, IsClosed: false } handle
            && NativeMediaIndex.TryGetSidxPrefetchWindow(handle, currentTimeSeconds, lookaheadSeconds, mediaDataStart, out var nativeWindow))
        {
            return nativeWindow;
        }

        if (_sizes is null || _cumulativeSeconds is null || _cumulativeBytes is null || _sizes.Length == 0
            || double.IsNaN(currentTimeSeconds) || double.IsNaN(lookaheadSeconds) || double.IsInfinity(lookaheadSeconds) || lookaheadSeconds <= 0)
        {
            return default;
        }

        var startT = Math.Max(0, currentTimeSeconds);
        if (startT >= TotalDurationSeconds)
        {
            return default;
        }

        var endT = startT + lookaheadSeconds;
        var startIdx = UpperBound(_cumulativeSeconds, startT);
        startIdx = Math.Clamp(startIdx, 0, _sizes.Length - 1);
        var endIdx = LowerBound(_cumulativeSeconds, endT);
        endIdx = Math.Clamp(endIdx, startIdx, _sizes.Length - 1);

        var byteStart = startIdx == 0 ? 0L : _cumulativeBytes[startIdx - 1];
        var byteEnd = _cumulativeBytes[endIdx];
        var len = byteEnd - byteStart;
        return len > 0 ? new MediaByteRange(mediaDataStart + byteStart, len) : default;
    }

    /// <summary>
    /// 扫描 MP4 字节流里的 Box（支持 32 位长度、64 位 largesize、size=0 到 EOF）.
    /// </summary>
    /// <param name="data">原始 MP4 字节.</param>
    /// <param name="recursive">是否递归进入常见容器盒（moov/trak/mdia/minf/stbl/moof/traf 等）.</param>
    /// <returns>扫描到的 Box 列表.</returns>
    public static IReadOnlyList<MediaMp4Box> ScanMp4Boxes(ReadOnlySpan<byte> data, bool recursive = false)
        => NativeMediaIndex.TryScanMp4Boxes(data, recursive, out var boxes)
            ? boxes
            : ScanMp4BoxesManaged(data, recursive);

    /// <summary>
    /// 解析一段 SIDX 字节（通常是 dash 的 IndexRange 内容）.
    /// </summary>
    /// <param name="data">原始字节.</param>
    /// <param name="error">失败原因（成功时为 null）.</param>
    /// <returns>解析结果；失败返回 null.</returns>
    public static MediaSegmentIndex? TryParse(ReadOnlySpan<byte> data, out string? error)
    {
        if (NativeMediaIndex.TryParseSidx(data, out var nativeHandle, out var metadata, out var nativeError))
        {
            if (nativeHandle is not null)
            {
                error = null;
                return new MediaSegmentIndex(nativeHandle, metadata);
            }

            error = nativeError ?? "SIDX 解析失败";
            return null;
        }

        return TryParseManaged(data, out error);
    }

    /// <summary>
    /// 托管 C# 侧的 SIDX 解析实现（原生不可用或自检对拍时使用）.
    /// </summary>
    /// <param name="data">原始字节.</param>
    /// <param name="error">失败原因.</param>
    /// <returns>解析结果；失败返回 null.</returns>
    internal static MediaSegmentIndex? TryParseManaged(ReadOnlySpan<byte> data, out string? error)
    {
        error = null;
        if (data.Length < 16)
        {
            error = "数据太短";
            return null;
        }

        if (!TryFindSidxBox(data, out var boxStart, out var boxSize, out var headerSize))
        {
            error = "没找到 sidx 盒";
            return null;
        }

        if (boxSize < (ulong)headerSize + 12 || (ulong)boxStart + boxSize > (ulong)data.Length)
        {
            error = string.Create(CultureInfo.InvariantCulture, $"盒长度不合法：{boxSize}");
            return null;
        }

        var box = data.Slice(boxStart, (int)boxSize);
        var pos = headerSize;
        var version = box[pos];
        if (version > 1)
        {
            error = string.Create(CultureInfo.InvariantCulture, $"不支持的 SIDX 版本：{version}");
            return null;
        }

        pos += 4; // version + flags

        if (pos + 8 > box.Length)
        {
            error = "头部被截断";
            return null;
        }

        var referenceId = BinaryPrimitives.ReadUInt32BigEndian(box.Slice(pos, 4));
        pos += 4;
        var timescale = BinaryPrimitives.ReadInt32BigEndian(box.Slice(pos, 4));
        pos += 4;
        if (timescale <= 0)
        {
            error = "timescale 非法";
            return null;
        }

        long earliest;
        long firstOffset;
        if (version == 0)
        {
            if (pos + 8 > box.Length)
            {
                error = "version 0 头部被截断";
                return null;
            }

            earliest = BinaryPrimitives.ReadUInt32BigEndian(box.Slice(pos, 4));
            pos += 4;
            firstOffset = BinaryPrimitives.ReadUInt32BigEndian(box.Slice(pos, 4));
            pos += 4;
        }
        else
        {
            if (pos + 16 > box.Length)
            {
                error = "version 1 头部被截断";
                return null;
            }

            earliest = (long)BinaryPrimitives.ReadUInt64BigEndian(box.Slice(pos, 8));
            pos += 8;
            firstOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(box.Slice(pos, 8));
            pos += 8;
        }

        pos += 2; // reserved
        if (pos + 2 > box.Length)
        {
            error = "reference_count 被截断";
            return null;
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(box.Slice(pos, 2));
        pos += 2;
        if (count == 0)
        {
            error = "reference_count 为 0";
            return null;
        }

        if (pos + (count * 12) > box.Length)
        {
            error = string.Create(CultureInfo.InvariantCulture, $"引用表被截断：count={count}");
            return null;
        }

        var sizes = new long[count];
        var durations = new long[count];
        var nested = 0;
        for (var i = 0; i < count; i++)
        {
            var word = BinaryPrimitives.ReadUInt32BigEndian(box.Slice(pos, 4));
            pos += 4;
            var referenceType = (word >> 31) & 0x1;
            var referencedSize = word & 0x7FFFFFFF;
            var duration = BinaryPrimitives.ReadUInt32BigEndian(box.Slice(pos, 4));
            pos += 4;
            pos += 4; // starts_with_SAP + SAP 类型 + SAP 时间
            if (referenceType == 1)
            {
                nested++;
            }

            sizes[i] = referencedSize;
            durations[i] = duration;
        }

        return new MediaSegmentIndex(version, referenceId, timescale, earliest, firstOffset, sizes, durations, nested);
    }

    /// <summary>
    /// 托管 C# 侧的 MP4 Box 扫描实现.
    /// </summary>
    /// <param name="data">原始字节.</param>
    /// <param name="recursive">是否递归容器盒.</param>
    /// <returns>Box 列表.</returns>
    internal static IReadOnlyList<MediaMp4Box> ScanMp4BoxesManaged(ReadOnlySpan<byte> data, bool recursive = false)
    {
        if (data.Length < 8)
        {
            return Array.Empty<MediaMp4Box>();
        }

        var list = new List<MediaMp4Box>();
        ScanMp4BoxesSlice(data, 0, recursive, 0, list);
        return list;
    }

    /// <summary>
    /// 解析 dash 里的 <c>Initialization</c> / <c>IndexRange</c> 字段（形如 <c>0-1100</c>）.
    /// </summary>
    /// <param name="text">字段原文.</param>
    /// <param name="range">解析出的字节范围（闭区间换算成半开区间）.</param>
    /// <returns>是否解析成功.</returns>
    public static bool TryParseDashRange(string? text, out MediaByteRange range)
    {
        range = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var span = text.AsSpan().Trim();
        var dash = span.IndexOf('-');
        if (dash <= 0)
        {
            return false;
        }

        if (!long.TryParse(span[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out var start))
        {
            return false;
        }

        if (!long.TryParse(span[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var endInclusive))
        {
            return false;
        }

        if (start < 0 || endInclusive < start)
        {
            return false;
        }

        range = new MediaByteRange(start, endInclusive - start + 1);
        return true;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _nativeHandle?.Dispose();
    }

    /// <inheritdoc/>
    public override string ToString()
        => string.Create(
            CultureInfo.InvariantCulture,
            $"sidx(v{Version}) refs={ReferenceCount} duration={TotalDurationSeconds:F1}s bytes={TotalMediaBytes} offset={FirstOffset} nested={NestedIndexCount}");

    private static void ScanMp4BoxesSlice(
        ReadOnlySpan<byte> data,
        long baseOffset,
        bool recursive,
        int depth,
        List<MediaMp4Box> output)
    {
        if (depth > MaxMp4ScanDepth)
        {
            return;
        }

        var pos = 0;
        while (pos + 8 <= data.Length)
        {
            if (!TryParseBoxHeader(data, pos, out var headerSize, out var fourcc, out var boxSize))
            {
                break;
            }

            output.Add(new MediaMp4Box(
                Encoding.ASCII.GetString(fourcc),
                baseOffset + pos,
                (long)Math.Min(boxSize, long.MaxValue),
                headerSize));

            var remaining = (ulong)(data.Length - pos);
            var bounded = (int)Math.Min(boxSize, remaining);
            if (recursive && IsContainerBox(fourcc))
            {
                var payloadStart = pos + headerSize;
                var payloadEnd = pos + bounded;
                if (payloadStart < payloadEnd)
                {
                    ScanMp4BoxesSlice(
                        data[payloadStart..payloadEnd],
                        baseOffset + payloadStart,
                        recursive: true,
                        depth + 1,
                        output);
                }
            }

            var isEofBox = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4)) == 0;
            if (isEofBox || boxSize > remaining)
            {
                break;
            }

            pos += (int)boxSize;
        }
    }

    private static bool TryParseBoxHeader(
        ReadOnlySpan<byte> data,
        int pos,
        out int headerSize,
        out ReadOnlySpan<byte> fourcc,
        out ulong boxSize)
    {
        headerSize = 0;
        fourcc = default;
        boxSize = 0;
        if (pos + 8 > data.Length)
        {
            return false;
        }

        var rawSize = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
        fourcc = data.Slice(pos + 4, 4);
        switch (rawSize)
        {
            case 0:
                headerSize = 8;
                boxSize = (ulong)(data.Length - pos);
                return true;
            case 1:
                if (pos + 16 > data.Length)
                {
                    return false;
                }

                var large = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + 8, 8));
                if (large < 16)
                {
                    return false;
                }

                headerSize = 16;
                boxSize = large;
                return true;
            case < 8:
                return false;
            default:
                headerSize = 8;
                boxSize = rawSize;
                return true;
        }
    }

    private static bool IsContainerBox(ReadOnlySpan<byte> fourcc)
        => fourcc.SequenceEqual("moov"u8)
            || fourcc.SequenceEqual("trak"u8)
            || fourcc.SequenceEqual("mdia"u8)
            || fourcc.SequenceEqual("minf"u8)
            || fourcc.SequenceEqual("stbl"u8)
            || fourcc.SequenceEqual("mvex"u8)
            || fourcc.SequenceEqual("moof"u8)
            || fourcc.SequenceEqual("traf"u8)
            || fourcc.SequenceEqual("edts"u8)
            || fourcc.SequenceEqual("dinf"u8)
            || fourcc.SequenceEqual("udta"u8)
            || fourcc.SequenceEqual("sinf"u8)
            || fourcc.SequenceEqual("schi"u8);

    private static bool TryFindSidxBox(
        ReadOnlySpan<byte> data,
        out int boxStart,
        out ulong boxSize,
        out int headerSize)
    {
        var pos = 0;
        while (pos + 8 <= data.Length)
        {
            if (!TryParseBoxHeader(data, pos, out headerSize, out var fourcc, out boxSize))
            {
                break;
            }

            var remaining = (ulong)(data.Length - pos);
            if (fourcc.SequenceEqual("sidx"u8))
            {
                boxStart = pos;
                return boxSize <= remaining;
            }

            var isEofBox = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4)) == 0;
            if (isEofBox || boxSize > remaining)
            {
                break;
            }

            pos += (int)boxSize;
        }

        for (var i = 4; i + 4 <= data.Length; i++)
        {
            if (data.Slice(i, 4).SequenceEqual("sidx"u8))
            {
                var start = i - 4;
                if (TryParseBoxHeader(data, start, out headerSize, out _, out boxSize))
                {
                    var remaining = (ulong)(data.Length - start);
                    if (boxSize >= (ulong)headerSize + 12 && boxSize <= remaining)
                    {
                        boxStart = start;
                        return true;
                    }
                }
            }
        }

        boxStart = 0;
        boxSize = 0;
        headerSize = 0;
        return false;
    }

    private static int LowerBound(double[] values, double target)
    {
        int lo = 0, hi = values.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (values[mid] < target)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private static int UpperBound(double[] values, double target)
    {
        int lo = 0, hi = values.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (values[mid] <= target)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }
}
