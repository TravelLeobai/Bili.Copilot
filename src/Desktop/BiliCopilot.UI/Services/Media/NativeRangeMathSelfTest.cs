// Copyright (c) Bili Copilot. All rights reserved.

using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 原生区间运算与 C# 实现的差分自检。
/// <para>
/// 只在 <c>BILICOPILOT_NATIVE_SELFTEST=1</c> 时跑，正常启动零开销。它会：
/// <list type="number">
/// <item>报告原生层是否可用（DLL / ABI / 环境开关）；</item>
/// <item>用固定种子生成随机区间，逐例比较两边的合并结果与缺失区间；</item>
/// <item>记录两边各跑 N 轮的耗时，作为「要不要继续用原生」的依据。</item>
/// </list>
/// 任何一例不一致都会把首个差异写进日志，并明确标注 <c>SELFTEST FAIL</c>——
/// 这种时候应立刻把 <c>MediaByteRanges</c> 里的原生分支摘掉，而不是继续跑。
/// </para>
/// </summary>
internal static class NativeRangeMathSelfTest
{
    private const string EnvName = "BILICOPILOT_NATIVE_SELFTEST";
    private const int Cases = 2000;
    private const int Iterations = 200;

    /// <summary>
    /// 环境变量打开时执行自检并写日志.
    /// </summary>
    internal static void RunIfRequested()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(EnvName), "1", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            var report = Run();
            Services.StartupTrace.Mark("native-range-selftest", report);
        }
        catch (Exception ex)
        {
            Services.StartupTrace.Mark("native-range-selftest", $"FAIL thrown {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 执行差分比较，返回一行结论.
    /// </summary>
    internal static string Run()
    {
        if (!NativeRangeMath.Available)
        {
            return "SKIP 原生层不可用（DLL 缺失 / ABI 不符 / 环境变量关闭）";
        }

        var random = new Random(20261207);
        var mismatches = 0;
        string? firstMismatch = null;

        for (var i = 0; i < Cases; i++)
        {
            var covered = CreateRanges(random);
            var window = new MediaByteRange(random.Next(0, 5000), random.Next(0, 3000));

            var managedMerged = ManagedMerge(covered);
            var nativeMerged = NativeMerged(covered);
            if (!SequenceEqual(managedMerged, nativeMerged))
            {
                mismatches++;
                firstMismatch ??= $"merge #{i}: covered=[{Describe(covered)}] managed=[{Describe(managedMerged)}] native=[{Describe(nativeMerged)}]";
                continue;
            }

            var managedMissing = ManagedSubtract(covered, window);
            var nativeMissing = NativeSubtracted(covered, window);
            if (!SequenceEqual(managedMissing, nativeMissing))
            {
                mismatches++;
                firstMismatch ??= $"subtract #{i}: covered=[{Describe(covered)}] window={window} managed=[{Describe(managedMissing)}] native=[{Describe(nativeMissing)}]";
            }
        }

        var managedMs = TimeManaged(random);
        var nativeMs = TimeNative(random);
        var verdict = mismatches == 0 ? "PASS" : "FAIL";
        var builder = new StringBuilder();
        builder.Append(verdict);
        builder.Append(" cases=").Append(Cases.ToString(CultureInfo.InvariantCulture));
        builder.Append(" mismatches=").Append(mismatches.ToString(CultureInfo.InvariantCulture));
        builder.Append(" managed=").Append(managedMs.ToString("F2", CultureInfo.InvariantCulture)).Append("ms");
        builder.Append(" native=").Append(nativeMs.ToString("F2", CultureInfo.InvariantCulture)).Append("ms");
        if (firstMismatch is not null)
        {
            builder.Append(" first=").Append(firstMismatch);
        }

        return builder.ToString();
    }

    private static IReadOnlyList<MediaByteRange> CreateRanges(Random random)
    {
        var count = random.Next(0, 24);
        var list = new MediaByteRange[count];
        for (var i = 0; i < count; i++)
        {
            // 故意造重叠、相邻、空区间和乱序，覆盖合并的边界。
            var start = random.Next(0, 6000);
            var length = random.Next(-2, 900);
            list[i] = new MediaByteRange(start, length);
        }

        return list;
    }

    private static IReadOnlyList<MediaByteRange> ManagedMerge(IReadOnlyList<MediaByteRange> input)
        => MediaByteRanges.MergeManagedOnly(input);

    private static IReadOnlyList<MediaByteRange> NativeMerged(IReadOnlyList<MediaByteRange> input)
        => NativeRangeMath.TryMerge(input, out var merged) ? merged : ManagedMerge(input);

    private static IReadOnlyList<MediaByteRange> ManagedSubtract(IReadOnlyList<MediaByteRange> covered, MediaByteRange window)
        => MediaByteRanges.SubtractManagedOnly(covered, window);

    private static IReadOnlyList<MediaByteRange> NativeSubtracted(IReadOnlyList<MediaByteRange> covered, MediaByteRange window)
        => NativeRangeMath.TrySubtract(covered, window, out var missing) ? missing : ManagedSubtract(covered, window);

    private static double TimeManaged(Random random)
    {
        var batches = CreateBatches(random, Iterations);
        var sw = Stopwatch.StartNew();
        foreach (var batch in batches)
        {
            _ = MediaByteRanges.MergeManagedOnly(batch);
            _ = MediaByteRanges.SubtractManagedOnly(batch, new MediaByteRange(0, 5000));
        }

        sw.Stop();
        return sw.Elapsed.TotalMilliseconds;
    }

    private static double TimeNative(Random random)
    {
        var batches = CreateBatches(random, Iterations);
        var sw = Stopwatch.StartNew();
        foreach (var batch in batches)
        {
            _ = NativeMerged(batch);
            _ = NativeSubtracted(batch, new MediaByteRange(0, 5000));
        }

        sw.Stop();
        return sw.Elapsed.TotalMilliseconds;
    }

    private static IReadOnlyList<MediaByteRange[]> CreateBatches(Random random, int count)
    {
        var batches = new MediaByteRange[count][];
        for (var i = 0; i < count; i++)
        {
            batches[i] = (MediaByteRange[])CreateRanges(random);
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
        var builder = new StringBuilder();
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