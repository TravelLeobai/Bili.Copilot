// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers.Binary;
using System.Text;
using BiliCopilot.UI.Services.Media;

namespace MediaCache.Tests;

/// <summary>
/// Rust 媒体索引引擎（MP4 Box 扫描 / SIDX 解析与映射 / 增量缓存区间索引）测试与差分对拍.
/// </summary>
internal static class MediaIndexTests
{
    public static void Register()
    {
        TestHost.Add("媒体索引：原生引擎可用（NativeMediaIndex & NativeRangeMath）", () =>
        {
            Assert.True(NativeRangeMath.Available, "NativeRangeMath.Available 应为 true（确认 DLL 已加载）");
            Assert.True(NativeMediaIndex.Available, "NativeMediaIndex.Available 应为 true（确认 media_index ABI 可用）");
        });

        TestHost.Add("媒体索引：MP4 Box 扫描（32-bit / 64-bit largesize / size=0 EOF / 容器递归）与托管对拍", () =>
        {
            var mp4 = BuildSampleMp4WithLargeAndEof();

            var topNative = MediaSegmentIndex.ScanMp4Boxes(mp4, recursive: false);
            var topManaged = MediaSegmentIndex.ScanMp4BoxesManaged(mp4, recursive: false);
            AssertBoxesEqual(topManaged, topNative, "顶层扫描");

            Assert.Equal(3, topNative.Count, "顶层应有 ftyp/moov/mdat 3 个盒");
            Assert.Equal("ftyp", topNative[0].Fourcc, "第 0 个盒");
            Assert.Equal(8, topNative[0].HeaderSize, "ftyp 头长");
            Assert.Equal("moov", topNative[1].Fourcc, "第 1 个盒");
            Assert.Equal(16, topNative[1].HeaderSize, "64-bit moov 头长应为 16");
            Assert.Equal("mdat", topNative[2].Fourcc, "第 2 个盒");
            Assert.Equal(mp4.Length - topNative[2].Offset, topNative[2].Size, "size=0 应延伸到 EOF");

            var recNative = MediaSegmentIndex.ScanMp4Boxes(mp4, recursive: true);
            var recManaged = MediaSegmentIndex.ScanMp4BoxesManaged(mp4, recursive: true);
            AssertBoxesEqual(recManaged, recNative, "递归扫描");
            Assert.Equal(5, recNative.Count, "递归应展开 ftyp/moov/trak/tkhd/mdat");
            Assert.Equal("trak", recNative[2].Fourcc, "子盒 trak");
            Assert.Equal("tkhd", recNative[3].Fourcc, "孙盒 tkhd");
        });

        TestHost.Add("媒体索引：SIDX v0/v1 原生解析 + 时间字节映射 + PrefetchWindow 与托管对拍", () =>
        {
            var mp4Sidx = BuildMp4WithSidxV0();
            using var native = MediaSegmentIndex.TryParse(mp4Sidx, out var err);
            Assert.NotNull(native, "原生 SIDX 解析应成功：" + err);
            Assert.True(native!.IsNativeBacked, "应走 Rust 原生 SIDX 句柄");

            using var managed = MediaSegmentIndex.TryParseManaged(mp4Sidx, out var mErr);
            Assert.NotNull(managed, "托管 SIDX 解析应成功：" + mErr);

            Assert.Equal(managed!.Version, native.Version, "Version");
            Assert.Equal(managed.ReferenceId, native.ReferenceId, "ReferenceId");
            Assert.Equal(managed.Timescale, native.Timescale, "Timescale");
            Assert.Equal(managed.FirstOffset, native.FirstOffset, "FirstOffset");
            Assert.Equal(managed.ReferenceCount, native.ReferenceCount, "ReferenceCount");
            Assert.Equal(managed.NestedIndexCount, native.NestedIndexCount, "NestedIndexCount");
            Assert.Equal(managed.TotalDurationSeconds, native.TotalDurationSeconds, "TotalDurationSeconds");
            Assert.Equal(managed.TotalMediaBytes, native.TotalMediaBytes, "TotalMediaBytes");

            foreach (var sec in new[] { -1.0, 0.0, 0.5, 1.0, 1.5, 2.0, 3.2, 99.0 })
            {
                Assert.Equal(
                    managed.GetByteLengthForSeconds(sec),
                    native.GetByteLengthForSeconds(sec),
                    $"GetByteLengthForSeconds({sec})");

                var mOk = managed.TryMapTime(sec, 1024, out var mStart, out var mLen);
                var nOk = native.TryMapTime(sec, 1024, out var nStart, out var nLen);
                Assert.Equal(mOk, nOk, $"TryMapTime({sec}) ok");
                Assert.Equal(mStart, nStart, $"TryMapTime({sec}) start");
                Assert.Equal(mLen, nLen, $"TryMapTime({sec}) len");

                var mWin = managed.GetPrefetchWindow(sec, 1.5, 1024);
                var nWin = native.GetPrefetchWindow(sec, 1.5, 1024);
                Assert.Equal(mWin.Start, nWin.Start, $"PrefetchWindow({sec}) start");
                Assert.Equal(mWin.Length, nWin.Length, $"PrefetchWindow({sec}) len");
            }

            // 验证 v1 64-bit 字段 + nested index
            var v1 = BuildSidxV1(90000, 1L << 34, 4096, [(1, 512, 90000), (0, 4096, 180000)]);
            using var nativeV1 = MediaSegmentIndex.TryParse(v1, out var v1Err);
            using var managedV1 = MediaSegmentIndex.TryParseManaged(v1, out _);
            Assert.NotNull(nativeV1, "SIDX v1 解析应成功：" + v1Err);
            Assert.True(nativeV1!.IsNativeBacked, "SIDX v1 应走 Rust 原生句柄");
            Assert.Equal(1, nativeV1.Version, "v1 版本");
            Assert.Equal(1L << 34, nativeV1.EarliestPresentationTime, "v1 64-bit EPT");
            Assert.Equal(4096L, nativeV1.FirstOffset, "v1 64-bit FirstOffset");
            Assert.Equal(1, nativeV1.NestedIndexCount, "v1 NestedIndexCount");
            Assert.Equal(managedV1!.GetPrefetchWindow(1.0, 2.0, 500), nativeV1.GetPrefetchWindow(1.0, 2.0, 500), "v1 预取窗口");
        });

        TestHost.Add("媒体索引：MediaRangeCache 增量区间索引（buffered_ahead / missing / prefetch_candidates / LRU 淘汰）", () =>
        {
            const int BlockSize = 1024;
            var cache = new MediaRangeCache(16 * BlockSize, BlockSize);
            var idA = MakeIdentity("range-idx-a");
            var lease = cache.AcquireLease(idA);
            lease.Length = (8 * BlockSize) + 500;
            Assert.True(lease.IsNativeIndexBacked, "缓存条目区间索引应由 Rust BiliRangeIndex 支撑");

            // 写入块 0, 1, 2（连续 3072 字节）与块 4（[4096, 5120)）以及尾块 8（500 字节）
            lease.TryWriteBlock(0, CreatePattern(BlockSize, 1));
            lease.TryWriteBlock(1, CreatePattern(BlockSize, 2));
            lease.TryWriteBlock(2, CreatePattern(BlockSize, 3));
            lease.TryWriteBlock(4, CreatePattern(BlockSize, 4));
            lease.TryWriteBlock(8, CreatePattern(500, 5));

            Assert.Equal(3072L, lease.GetBufferedAheadBytes(0), "offset=0 连续缓冲");
            Assert.Equal(2072L, lease.GetBufferedAheadBytes(1000), "offset=1000 连续缓冲");
            Assert.Equal(0L, lease.GetBufferedAheadBytes(3072), "offset=3072 恰好在空洞起点");
            Assert.Equal(0L, lease.GetBufferedAheadBytes(3500), "offset=3500 在空洞中");
            Assert.Equal(620L, lease.GetBufferedAheadBytes(4500), "offset=4500 剩余缓冲");
            Assert.Equal(500L, lease.GetBufferedAheadBytes(8 * BlockSize), "尾块缓冲");

            var snap = lease.GetSnapshotRanges();
            Assert.Equal(3, snap.Count, "快照合并段数");
            Assert.Equal(new MediaByteRange(0, 3072), snap[0], "快照第 0 段");
            Assert.Equal(new MediaByteRange(4096, 1024), snap[1], "快照第 1 段");
            Assert.Equal(new MediaByteRange(8192, 500), snap[2], "快照尾段");

            var window = new MediaByteRange(500, (8 * BlockSize) + 500 - 500);
            var missing = lease.GetMissingRanges(window);
            Assert.Equal(2, missing.Count, "缺失段数");
            Assert.Equal(new MediaByteRange(3072, 1024), missing[0], "第 1 个缺失洞");
            Assert.Equal(new MediaByteRange(5120, 3072), missing[1], "第 2 个缺失洞");

            // 不合并 gap 时：2 个候选区间；允许合并 <= 1024 字节间距时：合为 1 个候选区间
            var cand = lease.GetPrefetchCandidates(window, maxGapMerge: 0);
            Assert.Equal(2, cand.Count, "未合并 gap 候选段数");
            Assert.Equal(new MediaByteRange(3072, 1024), cand[0], "候选 0");
            Assert.Equal(new MediaByteRange(5120, 3072), cand[1], "候选 1");

            var mergedCand = lease.GetPrefetchCandidates(window, maxGapMerge: 1024);
            Assert.Equal(1, mergedCand.Count, "合并 <=1024 gap 后候选段数");
            Assert.Equal(new MediaByteRange(3072, 5120), mergedCand[0], "合并后候选范围");

            lease.Dispose();
            cache.Clear();
        });

        TestHost.Add("媒体索引：增量索引随机差分对拍（Native BiliRangeIndex vs Managed MediaByteRanges）", () =>
        {
            const int BlockSize = 1024;
            const int TotalBlocks = 32;
            var cache = new MediaRangeCache(64 * BlockSize, BlockSize);
            var lease = cache.AcquireLease(MakeIdentity("fuzz-idx"));
            lease.Length = TotalBlocks * BlockSize;

            var random = new Random(20261213);
            var inserted = new List<MediaByteRange>();
            var presentBlocks = new bool[TotalBlocks];

            for (var step = 0; step < 120; step++)
            {
                var blockIdx = random.Next(0, TotalBlocks);
                if (!presentBlocks[blockIdx])
                {
                    Assert.True(lease.TryWriteBlock(blockIdx, CreatePattern(BlockSize, step)), "写入块应成功");
                    presentBlocks[blockIdx] = true;
                    inserted.Add(new MediaByteRange((long)blockIdx * BlockSize, BlockSize));
                }

                var winStart = random.Next(0, TotalBlocks * BlockSize);
                var winLen = random.Next(1, (TotalBlocks * BlockSize) - winStart + 1);
                var window = new MediaByteRange(winStart, winLen);

                var expectedPresent = MediaByteRanges.Intersect(inserted, window);
                var actualPresent = lease.GetPresentRanges(window);
                AssertRangesEqual(expectedPresent, actualPresent, $"step {step} present");

                var expectedMissing = MediaByteRanges.SubtractManagedOnly(inserted, window);
                var actualMissing = lease.GetMissingRanges(window);
                AssertRangesEqual(expectedMissing, actualMissing, $"step {step} missing");
            }

            lease.Dispose();
            cache.Clear();
        });

        TestHost.Add("媒体索引：LRU 淘汰与 SetLength 重建后 RangeIndex 保持一致", () =>
        {
            const int BlockSize = 1024;
            var cache = new MediaRangeCache(2 * BlockSize, BlockSize);
            var idA = MakeIdentity("evict-a");
            var idB = MakeIdentity("evict-b");

            var leaseA = cache.AcquireLease(idA);
            leaseA.Length = 2 * BlockSize;
            Assert.True(leaseA.TryWriteBlock(0, CreatePattern(BlockSize, 1)), "A 写第 0 块");
            Assert.True(leaseA.TryWriteBlock(1, CreatePattern(BlockSize, 2)), "A 写第 1 块");
            Assert.Equal(2 * BlockSize, leaseA.GetBufferedAheadBytes(0), "A 连续缓冲 2 块");
            leaseA.Dispose();

            // 触发 LRU 淘汰 A
            var leaseB = cache.AcquireLease(idB);
            leaseB.Length = 2 * BlockSize;
            Assert.True(leaseB.TryWriteBlock(0, CreatePattern(BlockSize, 3)), "B 写入应淘汰 A");
            leaseB.Dispose();

            var leaseA2 = cache.AcquireLease(idA);
            Assert.Equal(0L, leaseA2.GetBufferedAheadBytes(0), "A 被淘汰后区间索引应清空");
            Assert.Equal(0, leaseA2.GetSnapshotRanges().Count, "A 快照应为空");

            // 先不设 Length 写入第 0 块，随后将 Length 设为小于一块，RebuildRangeIndexLocked 应剔除无效块
            Assert.True(leaseA2.TryWriteBlock(0, CreatePattern(BlockSize, 4)), "未知长度下写入第 0 块");
            Assert.Equal(BlockSize, leaseA2.GetBufferedAheadBytes(0), "设置 Length 前索引含块 0");
            leaseA2.Length = 500;
            Assert.Equal(0L, leaseA2.GetBufferedAheadBytes(0), "Length 收缩后不完整块应从区间索引移除");
            leaseA2.Dispose();
            cache.Clear();
        });
    }

    private static byte[] BuildSampleMp4WithLargeAndEof()
    {
        using var ms = new MemoryStream();
        WriteBox(ms, "ftyp", Encoding.ASCII.GetBytes("isom\0\0\x02\0"));

        using var tkhdPayload = new MemoryStream();
        tkhdPayload.Write(new byte[12]);
        using var tkhdBox = new MemoryStream();
        WriteBox(tkhdBox, "tkhd", tkhdPayload.ToArray());

        using var trakBox = new MemoryStream();
        WriteBox(trakBox, "trak", tkhdBox.ToArray());
        var trakBytes = trakBox.ToArray();

        Span<byte> hdr = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(hdr[..4], 1);
        Encoding.ASCII.GetBytes("moov").CopyTo(hdr.Slice(4, 4));
        BinaryPrimitives.WriteUInt64BigEndian(hdr[8..16], (ulong)(16 + trakBytes.Length));
        ms.Write(hdr);
        ms.Write(trakBytes);

        // size == 0 box extending to EOF
        Span<byte> eofHdr = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(eofHdr[..4], 0);
        Encoding.ASCII.GetBytes("mdat").CopyTo(eofHdr.Slice(4, 4));
        ms.Write(eofHdr);
        ms.Write(new byte[20]);
        return ms.ToArray();
    }

    private static byte[] BuildMp4WithSidxV0()
    {
        using var ms = new MemoryStream();
        WriteBox(ms, "ftyp", Encoding.ASCII.GetBytes("isom"));
        WriteBox(ms, "moov", new byte[16]);
        ms.Write(PrefetchTests.BuildSidx(out _));
        return ms.ToArray();
    }

    private static byte[] BuildSidxV1(uint timescale, long earliest, long firstOffset, (byte Type, uint Size, uint Dur)[] entries)
    {
        var boxSize = 8 + 4 + 4 + 4 + 8 + 8 + 2 + 2 + (entries.Length * 12);
        var buf = new byte[boxSize];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), (uint)boxSize);
        Encoding.ASCII.GetBytes("sidx").CopyTo(buf, 4);
        var pos = 8;
        buf[pos] = 1; // version 1
        pos += 4;
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(pos, 4), 7);
        pos += 4;
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(pos, 4), timescale);
        pos += 4;
        BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(pos, 8), (ulong)earliest);
        pos += 8;
        BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(pos, 8), (ulong)firstOffset);
        pos += 8;
        pos += 2; // reserved
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos, 2), (ushort)entries.Length);
        pos += 2;
        foreach (var (type, size, dur) in entries)
        {
            var word = ((uint)type << 31) | (size & 0x7FFFFFFFu);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(pos, 4), word);
            pos += 4;
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(pos, 4), dur);
            pos += 4;
            pos += 4;
        }

        return buf;
    }

    private static void WriteBox(Stream stream, string fourcc, byte[] payload)
    {
        Span<byte> hdr = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(hdr[..4], (uint)(8 + payload.Length));
        Encoding.ASCII.GetBytes(fourcc).CopyTo(hdr.Slice(4, 4));
        stream.Write(hdr);
        stream.Write(payload);
    }

    private static void AssertBoxesEqual(IReadOnlyList<MediaMp4Box> expected, IReadOnlyList<MediaMp4Box> actual, string label)
    {
        Assert.Equal(expected.Count, actual.Count, $"{label} 数量");
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i], actual[i], $"{label}[{i}]");
        }
    }

    private static void AssertRangesEqual(IReadOnlyList<MediaByteRange> expected, IReadOnlyList<MediaByteRange> actual, string label)
    {
        Assert.Equal(expected.Count, actual.Count, $"{label} 段数");
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i], actual[i], $"{label}[{i}]");
        }
    }

    private static MediaStreamIdentity MakeIdentity(string tag)
        => MediaStreamIdentity.Create(
            "BV1idx",
            "3001",
            tag,
            "7",
            "video/mp4",
            2_000_000,
            null,
            null,
            $"https://upos-sz-mirrorcos.bilivideo.com/upgcxcode/idx/{tag}.m4s");

    private static byte[] CreatePattern(int len, int seed)
    {
        var data = new byte[len];
        for (var i = 0; i < len; i++)
        {
            data[i] = (byte)((i * 17) + seed);
        }

        return data;
    }
}
