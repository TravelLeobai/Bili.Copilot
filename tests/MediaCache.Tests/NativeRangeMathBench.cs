// Copyright (c) Bili Copilot. All rights reserved.

using System.Diagnostics;
using System.Globalization;
using BiliCopilot.UI.Services.Media;

namespace MediaCache.Tests;

/// <summary>
/// 原生区间运算的「可用性 + 差分 + 分配口径」自检。
/// <para>
/// 编译进来的是**生产源码本体**（<c>NativeRangeMath.cs</c> 由 csproj link），跑的 DLL 是
/// <c>src/Native/BiliCopilot.Native</c> 的 release 产物，所以这里量到的就是应用侧那张表。
/// 覆盖不到的部分写在 docs/perf/rust-range-wave2.md：包上下文（DLL 搜索路径由包决定）、
/// 真实媒体读路径的调用频率、以及 StartupTrace 的落盘形态。
/// </para>
/// </summary>
internal static class NativeRangeMathBench
{
    private const int Cases = 2000;
    private const int Iterations = 200;
    private const int AllocIterations = 2000;

    internal static void Register()
    {
        TestHost.Add("原生区间运算：可用性 / 差分自检 / 分配口径", Run);
    }

    private static void Run()
    {
        Console.WriteLine($"  [native] Available = {NativeRangeMath.Available}（DLL + ABI 版本 + 环境开关三项都过才为 true）");

        if (!NativeRangeMath.Available)
        {
            Console.WriteLine("  [native] SKIP 原生层不可用 —— 媒体读路径会走 C# 回退（功能不受影响，只是慢）");
            Console.WriteLine("  [native] 包内缺 bilicopilot_native.dll 时就是这个分支；应用里同样的判断在 NativeRangeMath.Probe()");
            // 回退路径仍然要正确，这里顺手验一下，别让 SKIP 掩盖真实故障。
            var managed = MediaByteRanges.MergeManagedOnly(new[]
            {
                new MediaByteRange(10, 10),
                new MediaByteRange(0, 10),
            });
            Assert.Equal(1, managed.Count, "托管回退合并段数");
            return;
        }

        // ---------- 1. 差分：和 C# 实现对拍 ----------
        var random = new Random(20261207);
        var mismatches = 0;
        string? firstMismatch = null;

        for (var i = 0; i < Cases; i++)
        {
            var covered = CreateRanges(random);
            var window = new MediaByteRange(random.Next(0, 5000), random.Next(0, 3000));

            var managedMerged = MediaByteRanges.MergeManagedOnly(covered);
            var mergeWentNative = NativeRangeMath.TryMerge(covered, out var nativeMerged);

            // TryMerge 对空输入按契约返回 false（由调用方直接用空结果），不算失败。
            if (covered.Length > 0 && !mergeWentNative)
            {
                mismatches++;
                firstMismatch ??= $"merge #{i}: TryMerge 对非空输入返回 false（count={covered.Length}）";
                continue;
            }

            if (mergeWentNative && !SequenceEqual(managedMerged, nativeMerged))
            {
                mismatches++;
                firstMismatch ??= $"merge #{i}: managed=[{Describe(managedMerged)}] native=[{Describe(nativeMerged)}]";
                continue;
            }

            var managedMissing = MediaByteRanges.SubtractManagedOnly(covered, window);
            if (!NativeRangeMath.TrySubtract(covered, window, out var nativeMissing) || !SequenceEqual(managedMissing, nativeMissing))
            {
                mismatches++;
                firstMismatch ??= $"subtract #{i}: managed=[{Describe(managedMissing)}] native=[{Describe(nativeMissing)}]";
            }
        }

        Console.WriteLine($"  [native] diff cases={Cases} mismatches={mismatches}");
        Console.WriteLine($"  [native] timing managed={TimeManaged(random):F2}ms native={TimeNative(random):F2}ms（{Iterations} 批；机器非静默时只看量级）");
        if (firstMismatch is not null)
        {
            Console.WriteLine($"  [native] first mismatch: {firstMismatch}");
        }

        Assert.Equal(0, mismatches, "原生与托管实现必须逐例一致");

        // ---------- 2. 分配口径 ----------
        // 32 段有序、互不相接：合并结果 32 段，求差结果 33 段（每段之间各留一个缝）。
        var input = new MediaByteRange[32];
        for (var i = 0; i < input.Length; i++)
        {
            input[i] = new MediaByteRange(i * 1000L, 500);
        }

        var diffWindow = new MediaByteRange(0, 32 * 1000);
        var mergeBytes = MeasureAllocations(() => NativeRangeMath.TryMerge(input, out _) ? 1 : 0);
        var subtractBytes = MeasureAllocations(() => NativeRangeMath.TrySubtract(input, diffWindow, out _) ? 1 : 0);
        var managedMergeBytes = MeasureAllocations(() => MediaByteRanges.MergeManagedOnly(input).Count);
        var managedSubtractBytes = MeasureAllocations(() => MediaByteRanges.SubtractManagedOnly(input, diffWindow).Count);

        Console.WriteLine($"  [native] 托管分配/次（GC.GetAllocatedBytesForCurrentThread，{AllocIterations} 次均值）：");
        Console.WriteLine($"  [native]   TryMerge(32 段)      = {mergeBytes,8:F1} B/次   结果数组 32*16+24 = 536 B（仅此一项）");
        Console.WriteLine($"  [native]   TrySubtract(32 段)  = {subtractBytes,8:F1} B/次   结果 32 段（31 缝 + 尾巴）= 536 B");
        Console.WriteLine($"  [native]   对照 MergeManagedOnly    = {managedMergeBytes,8:F1} B/次");
        Console.WriteLine($"  [native]   对照 SubtractManagedOnly = {managedSubtractBytes,8:F1} B/次");
        Console.WriteLine("  [native] 原生侧（Rust）单次调用分配：见 cargo run --release --example range_bench，wave2 起有序输入为 0 次");
    }

    /// <summary>
    /// 稳态每调用分配的托管字节数。先预热，避开第一次的 ArrayPool 填充与 JIT。
    /// </summary>
    private static double MeasureAllocations(Func<int> body)
    {
        var sum = 0;
        for (var i = 0; i < 200; i++)
        {
            sum += body();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < AllocIterations; i++)
        {
            sum += body();
        }

        var after = GC.GetAllocatedBytesForCurrentThread();
        GC.KeepAlive(sum);
        return (after - before) / (double)AllocIterations;
    }

    private static MediaByteRange[] CreateRanges(Random random)
    {
        var count = random.Next(0, 24);
        var list = new MediaByteRange[count];
        for (var i = 0; i < count; i++)
        {
            var start = random.Next(0, 6000);
            var length = random.Next(-2, 900);
            list[i] = new MediaByteRange(start, length);
        }

        return list;
    }

    private static double TimeManaged(Random random)
    {
        var batches = CreateBatches(random);
        var watch = Stopwatch.StartNew();
        foreach (var batch in batches)
        {
            _ = MediaByteRanges.MergeManagedOnly(batch);
            _ = MediaByteRanges.SubtractManagedOnly(batch, new MediaByteRange(0, 5000));
        }

        watch.Stop();
        return watch.Elapsed.TotalMilliseconds;
    }

    private static double TimeNative(Random random)
    {
        var batches = CreateBatches(random);
        var watch = Stopwatch.StartNew();
        foreach (var batch in batches)
        {
            _ = NativeRangeMath.TryMerge(batch, out _);
            _ = NativeRangeMath.TrySubtract(batch, new MediaByteRange(0, 5000), out _);
        }

        watch.Stop();
        return watch.Elapsed.TotalMilliseconds;
    }

    private static MediaByteRange[][] CreateBatches(Random random)
    {
        var batches = new MediaByteRange[Iterations][];
        for (var i = 0; i < Iterations; i++)
        {
            batches[i] = CreateRanges(random);
        }

        return batches;
    }

    private static bool SequenceEqual(IReadOnlyList<MediaByteRange> left, IReadOnlyList<MediaByteRange> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (left[i].Start != right[i].Start || left[i].Length != right[i].Length)
            {
                return false;
            }
        }

        return true;
    }

    private static string Describe(IReadOnlyList<MediaByteRange> ranges)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var item in ranges)
        {
            if (builder.Length > 0)
            {
                builder.Append(',');
            }

            builder.Append(item.IsEmpty
                ? "empty"
                : string.Create(CultureInfo.InvariantCulture, $"{item.Start}+{item.Length}"));
        }

        return builder.ToString();
    }
}
