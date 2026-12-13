// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 扫描到的 MP4 Box 元信息.
/// </summary>
/// <param name="Fourcc">4 字符盒类型（如 ftyp / moov / sidx / moof / mdat）.</param>
/// <param name="Offset">相对输入缓冲区起点的字节偏移.</param>
/// <param name="Size">盒总长度（含头部）.</param>
/// <param name="HeaderSize">盒头字节数（8 或 16）.</param>
public readonly record struct MediaMp4Box(string Fourcc, long Offset, long Size, int HeaderSize);

/// <summary>
/// 原生（Rust）媒体索引引擎的互操作层：MP4 Box 扫描、SIDX 持久化解析与查询、增量缓存区间索引.
/// <para>
/// 当原生 DLL 缺失、ABI 版本不符或环境变量 <c>BILICOPILOT_DISABLE_NATIVE_ACCELERATION=1</c> 时，
/// 所有入口均安全返回 false / null，由调用方透明回退到等价的托管 C# 实现.
/// </para>
/// </summary>
internal static partial class NativeMediaIndex
{
    private const string LibraryName = "bilicopilot_native";
    private const uint ExpectedAbiVersion = 1;
    private const string DisableEnvName = "BILICOPILOT_DISABLE_NATIVE_ACCELERATION";

    private const int ErrCapacity = -2;
    private const int ErrFormat = -5;
    private const int ErrNotFound = -6;

    private const uint Mp4ScanTopLevel = 0;
    private const uint Mp4ScanRecursive = 1;

    private static readonly bool IsAvailable = Probe();

    internal static bool Available => IsAvailable;

    internal static bool TryScanMp4Boxes(
        ReadOnlySpan<byte> data,
        bool recursive,
        out IReadOnlyList<MediaMp4Box> boxes)
    {
        boxes = Array.Empty<MediaMp4Box>();
        if (!IsAvailable)
        {
            return false;
        }

        if (data.IsEmpty)
        {
            return true;
        }

        var flags = recursive ? Mp4ScanRecursive : Mp4ScanTopLevel;
        var pool = ArrayPool<Mp4BoxNative>.Shared;
        var cap = 32;

        while (cap <= 65536)
        {
            var buffer = pool.Rent(cap);
            try
            {
                long written;
                unsafe
                {
                    fixed (byte* dataPtr = data)
                    fixed (Mp4BoxNative* outPtr = buffer)
                    {
                        written = NativeMp4ScanBoxes(dataPtr, (nuint)data.Length, flags, outPtr, (nuint)buffer.Length);
                    }
                }

                if (written == ErrCapacity)
                {
                    cap = buffer.Length * 2;
                    continue;
                }

                if (written < 0)
                {
                    return false;
                }

                var count = (int)Math.Min(written, buffer.Length);
                if (count == 0)
                {
                    boxes = Array.Empty<MediaMp4Box>();
                    return true;
                }

                var result = new MediaMp4Box[count];
                Span<byte> fourccBytes = stackalloc byte[4];
                for (var i = 0; i < count; i++)
                {
                    var item = buffer[i];
                    fourccBytes[0] = item.Fourcc0;
                    fourccBytes[1] = item.Fourcc1;
                    fourccBytes[2] = item.Fourcc2;
                    fourccBytes[3] = item.Fourcc3;
                    var fourcc = Encoding.ASCII.GetString(fourccBytes);
                    result[i] = new MediaMp4Box(
                        fourcc,
                        (long)Math.Min(item.Offset, long.MaxValue),
                        (long)Math.Min(item.Size, long.MaxValue),
                        (int)item.HeaderSize);
                }

                boxes = result;
                return true;
            }
            catch (Exception ex) when (IsNativeUnavailable(ex))
            {
                return false;
            }
            finally
            {
                pool.Return(buffer);
            }
        }

        return false;
    }

    internal static bool TryParseSidx(
        ReadOnlySpan<byte> data,
        out NativeSidxHandle? handle,
        out SidxMetadata metadata,
        out string? parseError)
    {
        handle = null;
        metadata = default;
        parseError = null;
        if (!IsAvailable)
        {
            return false;
        }

        if (data.IsEmpty)
        {
            parseError = "数据太短";
            return true;
        }

        try
        {
            nint rawPtr;
            int errorCode;
            unsafe
            {
                fixed (byte* dataPtr = data)
                {
                    rawPtr = NativeSidxParse(dataPtr, (nuint)data.Length, &errorCode);
                }
            }

            if (rawPtr == 0)
            {
                parseError = errorCode switch
                {
                    ErrNotFound => "没找到 sidx 盒",
                    ErrFormat => "SIDX 数据格式不合法",
                    _ => "SIDX 解析失败",
                };
                return errorCode is ErrNotFound or ErrFormat;
            }

            var sidxHandle = new NativeSidxHandle(rawPtr);
            SidxInfoNative info;
            unsafe
            {
                if (NativeSidxGetInfo(sidxHandle, &info) != 0)
                {
                    sidxHandle.Dispose();
                    return false;
                }
            }

            handle = sidxHandle;
            metadata = new SidxMetadata(
                (int)info.Version,
                (long)info.ReferenceId,
                (int)info.Timescale,
                (long)Math.Min(info.EarliestPresentationTime, long.MaxValue),
                (long)Math.Min(info.FirstOffset, long.MaxValue),
                (int)info.ReferenceCount,
                (int)info.NestedIndexCount,
                (long)Math.Min(info.TotalBytes, long.MaxValue),
                info.TotalDurationSeconds);
            return true;
        }
        catch (Exception ex) when (IsNativeUnavailable(ex))
        {
            return false;
        }
    }

    internal static bool TryGetSidxBytesForSeconds(NativeSidxHandle handle, double seconds, out long bytes)
    {
        bytes = 0;
        if (!IsAvailable || handle.IsInvalid || handle.IsClosed)
        {
            return false;
        }

        try
        {
            var result = NativeSidxBytesForSeconds(handle, seconds);
            if (result < 0)
            {
                return false;
            }

            bytes = result;
            return true;
        }
        catch (Exception ex) when (IsNativeUnavailable(ex))
        {
            return false;
        }
    }

    internal static bool TryMapSidxTime(
        NativeSidxHandle handle,
        double seconds,
        long mediaDataStart,
        out long start,
        out long length,
        out bool matched)
    {
        start = 0;
        length = 0;
        matched = false;
        if (!IsAvailable || handle.IsInvalid || handle.IsClosed)
        {
            return false;
        }

        try
        {
            RangeNative range;
            int status;
            unsafe
            {
                status = NativeSidxMapTime(handle, seconds, mediaDataStart, &range);
            }

            if (status < 0)
            {
                return false;
            }

            matched = status > 0;
            if (matched)
            {
                start = range.Start;
                length = range.Length;
            }

            return true;
        }
        catch (Exception ex) when (IsNativeUnavailable(ex))
        {
            return false;
        }
    }

    internal static bool TryGetSidxPrefetchWindow(
        NativeSidxHandle handle,
        double currentTimeSeconds,
        double lookaheadSeconds,
        long mediaDataStart,
        out MediaByteRange window)
    {
        window = default;
        if (!IsAvailable || handle.IsInvalid || handle.IsClosed)
        {
            return false;
        }

        try
        {
            RangeNative range;
            int status;
            unsafe
            {
                status = NativeSidxPrefetchWindow(handle, currentTimeSeconds, lookaheadSeconds, mediaDataStart, &range);
            }

            if (status < 0)
            {
                return false;
            }

            window = status > 0 ? new MediaByteRange(range.Start, range.Length) : default;
            return true;
        }
        catch (Exception ex) when (IsNativeUnavailable(ex))
        {
            return false;
        }
    }

    internal static NativeRangeIndexHandle? CreateRangeIndex()
    {
        if (!IsAvailable)
        {
            return null;
        }

        try
        {
            var ptr = NativeRangeIndexCreate();
            return ptr == 0 ? null : new NativeRangeIndexHandle(ptr);
        }
        catch (Exception ex) when (IsNativeUnavailable(ex))
        {
            return null;
        }
    }

    internal static bool TryRangeIndexClear(NativeRangeIndexHandle handle)
    {
        if (!IsAvailable || handle.IsInvalid || handle.IsClosed)
        {
            return false;
        }

        try
        {
            return NativeRangeIndexClear(handle) >= 0;
        }
        catch (Exception ex) when (IsNativeUnavailable(ex))
        {
            return false;
        }
    }

    internal static bool TryRangeIndexInsert(NativeRangeIndexHandle handle, MediaByteRange range)
    {
        if (!IsAvailable || handle.IsInvalid || handle.IsClosed)
        {
            return false;
        }

        try
        {
            return NativeRangeIndexInsert(handle, new RangeNative(range.Start, range.Length)) >= 0;
        }
        catch (Exception ex) when (IsNativeUnavailable(ex))
        {
            return false;
        }
    }

    internal static bool TryRangeIndexRemove(NativeRangeIndexHandle handle, MediaByteRange range)
    {
        if (!IsAvailable || handle.IsInvalid || handle.IsClosed)
        {
            return false;
        }

        try
        {
            return NativeRangeIndexRemove(handle, new RangeNative(range.Start, range.Length)) >= 0;
        }
        catch (Exception ex) when (IsNativeUnavailable(ex))
        {
            return false;
        }
    }

    internal static bool TryRangeIndexBufferedAhead(NativeRangeIndexHandle handle, long offset, out long bufferedBytes)
    {
        bufferedBytes = 0;
        if (!IsAvailable || handle.IsInvalid || handle.IsClosed)
        {
            return false;
        }

        try
        {
            var res = NativeRangeIndexBufferedAhead(handle, offset);
            if (res < 0)
            {
                return false;
            }

            bufferedBytes = res;
            return true;
        }
        catch (Exception ex) when (IsNativeUnavailable(ex))
        {
            return false;
        }
    }

    internal static bool TryRangeIndexSnapshot(NativeRangeIndexHandle handle, out IReadOnlyList<MediaByteRange> ranges)
        => TryReadRangeQuery(
            handle,
            static (h, buf, cap) => NativeRangeIndexSnapshot(h, buf, (nuint)cap),
            out ranges);

    internal static bool TryRangeIndexQueryPresent(NativeRangeIndexHandle handle, MediaByteRange window, out IReadOnlyList<MediaByteRange> ranges)
        => TryReadRangeQuery(
            handle,
            (h, buf, cap) => NativeRangeIndexQueryPresent(h, new RangeNative(window.Start, window.Length), buf, (nuint)cap),
            out ranges);

    internal static bool TryRangeIndexQueryMissing(NativeRangeIndexHandle handle, MediaByteRange window, out IReadOnlyList<MediaByteRange> ranges)
        => TryReadRangeQuery(
            handle,
            (h, buf, cap) => NativeRangeIndexQueryMissing(h, new RangeNative(window.Start, window.Length), buf, (nuint)cap),
            out ranges);

    internal static bool TryRangeIndexPrefetchCandidates(
        NativeRangeIndexHandle handle,
        MediaByteRange window,
        long blockSize,
        long totalLength,
        long maxGapMerge,
        out IReadOnlyList<MediaByteRange> ranges)
        => TryReadRangeQuery(
            handle,
            (h, buf, cap) => NativeRangeIndexPrefetchCandidates(
                h,
                new RangeNative(window.Start, window.Length),
                blockSize,
                totalLength,
                maxGapMerge,
                buf,
                (nuint)cap),
            out ranges);

    private static bool TryReadRangeQuery(
        NativeRangeIndexHandle handle,
        Func<NativeRangeIndexHandle, RangeNative[], int, long> invoke,
        out IReadOnlyList<MediaByteRange> ranges)
    {
        ranges = Array.Empty<MediaByteRange>();
        if (!IsAvailable || handle.IsInvalid || handle.IsClosed)
        {
            return false;
        }

        var pool = ArrayPool<RangeNative>.Shared;
        var cap = 32;
        while (cap <= 131072)
        {
            var buffer = pool.Rent(cap);
            try
            {
                var written = invoke(handle, buffer, buffer.Length);
                if (written == ErrCapacity)
                {
                    cap = buffer.Length * 2;
                    continue;
                }

                if (written < 0)
                {
                    return false;
                }

                var count = (int)Math.Min(written, buffer.Length);
                if (count == 0)
                {
                    ranges = Array.Empty<MediaByteRange>();
                    return true;
                }

                var result = new MediaByteRange[count];
                for (var i = 0; i < count; i++)
                {
                    result[i] = new MediaByteRange(buffer[i].Start, buffer[i].Length);
                }

                ranges = result;
                return true;
            }
            catch (Exception ex) when (IsNativeUnavailable(ex))
            {
                return false;
            }
            finally
            {
                pool.Return(buffer);
            }
        }

        return false;
    }

    private static bool Probe()
    {
        if (string.Equals(
                Environment.GetEnvironmentVariable(DisableEnvName),
                "1",
                StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            return NativeMediaIndexAbiVersion() == ExpectedAbiVersion;
        }
        catch (Exception ex) when (IsNativeUnavailable(ex))
        {
            return false;
        }
    }

    private static bool IsNativeUnavailable(Exception ex)
        => ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    [LibraryImport(LibraryName, EntryPoint = "bili_media_index_abi_version")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial uint NativeMediaIndexAbiVersion();

    [LibraryImport(LibraryName, EntryPoint = "bili_mp4_scan_boxes")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static unsafe partial long NativeMp4ScanBoxes(
        byte* data,
        nuint dataLength,
        uint flags,
        Mp4BoxNative* output,
        nuint outputCapacity);

    [LibraryImport(LibraryName, EntryPoint = "bili_sidx_parse")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static unsafe partial nint NativeSidxParse(byte* data, nuint dataLength, int* outError);

    [LibraryImport(LibraryName, EntryPoint = "bili_sidx_destroy")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial void NativeSidxDestroy(nint handle);

    [LibraryImport(LibraryName, EntryPoint = "bili_sidx_get_info")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static unsafe partial int NativeSidxGetInfo(NativeSidxHandle handle, SidxInfoNative* outInfo);

    [LibraryImport(LibraryName, EntryPoint = "bili_sidx_bytes_for_seconds")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial long NativeSidxBytesForSeconds(NativeSidxHandle handle, double seconds);

    [LibraryImport(LibraryName, EntryPoint = "bili_sidx_map_time")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static unsafe partial int NativeSidxMapTime(
        NativeSidxHandle handle,
        double seconds,
        long mediaDataStart,
        RangeNative* outRange);

    [LibraryImport(LibraryName, EntryPoint = "bili_sidx_prefetch_window")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static unsafe partial int NativeSidxPrefetchWindow(
        NativeSidxHandle handle,
        double currentTimeSeconds,
        double lookaheadSeconds,
        long mediaDataStart,
        RangeNative* outRange);

    [LibraryImport(LibraryName, EntryPoint = "bili_range_index_create")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint NativeRangeIndexCreate();

    [LibraryImport(LibraryName, EntryPoint = "bili_range_index_destroy")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial void NativeRangeIndexDestroy(nint handle);

    [LibraryImport(LibraryName, EntryPoint = "bili_range_index_clear")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int NativeRangeIndexClear(NativeRangeIndexHandle handle);

    [LibraryImport(LibraryName, EntryPoint = "bili_range_index_insert")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial long NativeRangeIndexInsert(NativeRangeIndexHandle handle, RangeNative range);

    [LibraryImport(LibraryName, EntryPoint = "bili_range_index_remove")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial long NativeRangeIndexRemove(NativeRangeIndexHandle handle, RangeNative range);

    [LibraryImport(LibraryName, EntryPoint = "bili_range_index_snapshot")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial long NativeRangeIndexSnapshot(
        NativeRangeIndexHandle handle,
        [Out] RangeNative[] output,
        nuint outputCapacity);

    [LibraryImport(LibraryName, EntryPoint = "bili_range_index_buffered_ahead")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial long NativeRangeIndexBufferedAhead(NativeRangeIndexHandle handle, long offset);

    [LibraryImport(LibraryName, EntryPoint = "bili_range_index_query_present")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial long NativeRangeIndexQueryPresent(
        NativeRangeIndexHandle handle,
        RangeNative window,
        [Out] RangeNative[] output,
        nuint outputCapacity);

    [LibraryImport(LibraryName, EntryPoint = "bili_range_index_query_missing")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial long NativeRangeIndexQueryMissing(
        NativeRangeIndexHandle handle,
        RangeNative window,
        [Out] RangeNative[] output,
        nuint outputCapacity);

    [LibraryImport(LibraryName, EntryPoint = "bili_range_index_prefetch_candidates")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial long NativeRangeIndexPrefetchCandidates(
        NativeRangeIndexHandle handle,
        RangeNative window,
        long blockSize,
        long totalLength,
        long maxGapMerge,
        [Out] RangeNative[] output,
        nuint outputCapacity);

    internal readonly record struct SidxMetadata(
        int Version,
        long ReferenceId,
        int Timescale,
        long EarliestPresentationTime,
        long FirstOffset,
        int ReferenceCount,
        int NestedIndexCount,
        long TotalBytes,
        double TotalDurationSeconds);

    internal sealed class NativeSidxHandle : SafeHandle
    {
        public NativeSidxHandle(nint ptr)
            : base(0, ownsHandle: true)
        {
            SetHandle(ptr);
        }

        public override bool IsInvalid => handle == 0;

        protected override bool ReleaseHandle()
        {
            NativeSidxDestroy(handle);
            return true;
        }
    }

    internal sealed class NativeRangeIndexHandle : SafeHandle
    {
        public NativeRangeIndexHandle(nint ptr)
            : base(0, ownsHandle: true)
        {
            SetHandle(ptr);
        }

        public override bool IsInvalid => handle == 0;

        protected override bool ReleaseHandle()
        {
            NativeRangeIndexDestroy(handle);
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RangeNative
    {
        public RangeNative(long start, long length)
        {
            Start = start;
            Length = length;
        }

        public long Start;

        public long Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mp4BoxNative
    {
        public byte Fourcc0;
        public byte Fourcc1;
        public byte Fourcc2;
        public byte Fourcc3;
        public uint HeaderSize;
        public ulong Offset;
        public ulong Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidxInfoNative
    {
        public uint Version;
        public uint Timescale;
        public uint ReferenceCount;
        public uint NestedIndexCount;
        public ulong ReferenceId;
        public ulong EarliestPresentationTime;
        public ulong FirstOffset;
        public ulong TotalBytes;
        public double TotalDurationSeconds;
    }
}
