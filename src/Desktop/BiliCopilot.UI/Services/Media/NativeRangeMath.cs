// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 原生（Rust）字节区间运算的互操作层。
/// <para>
/// 对应的 Rust 实现在 <c>src/Native/BiliCopilot.Native</c>，导出三个 C ABI 函数：
/// <c>bili_ranges_merge</c> / <c>bili_ranges_subtract</c> / <c>bili_native_abi_version</c>。
/// 跨边界只有 <see cref="RangeNative"/>（两个 i64）与调用方提供的数组，没有字符串、没有分配权转移。
/// </para>
/// <para>
/// <b>ABI 一致性</b>：Rust 侧长度参数是 <c>usize</c>、返回值是 <c>i64</c>、ABI 版本是 <c>u32</c>，
/// 这里必须一一对应成 <c>nuint</c> / <c>long</c> / <c>uint</c>。此前用 <c>int</c> 声明在 x64 上
/// 靠寄存器低位「碰巧能用」，但 arm64 与 x86 上都不是同一份 ABI —— 改这里时不要退回 <c>int</c>。
/// </para>
/// <para>
/// 可用性判断（任一不满足就退回 C# 实现，不影响功能）：
/// <list type="number">
/// <item>DLL 能加载；</item>
/// <item><c>bili_native_abi_version()</c> 等于 <see cref="ExpectedAbiVersion"/>；</item>
/// <item>环境变量 <c>BILICOPILOT_DISABLE_NATIVE_ACCELERATION</c> 不是 <c>1</c>。</item>
/// </list>
/// </para>
/// </summary>
internal static partial class NativeRangeMath
{
    private const string LibraryName = "bilicopilot_native";
    private const uint ExpectedAbiVersion = 1;

    private static int _fallbackLogged;

    /// <summary>
    /// 关闭原生加速的开关。诊断用：设成 1 就完全走 C# 路径。
    /// </summary>
    private const string DisableEnvName = "BILICOPILOT_DISABLE_NATIVE_ACCELERATION";

    private static readonly bool IsAvailable = Probe();

    /// <summary>
    /// Gets 原生层是否可用（DLL 缺失、ABI 不符或被环境变量关掉时为 false）.
    /// </summary>
    internal static bool Available => IsAvailable;

    /// <summary>
    /// 合并区间；原生不可用或调用失败时返回 false，由调用方走 C# 实现.
    /// </summary>
    /// <param name="input">输入区间（可乱序、可重叠）.</param>
    /// <param name="merged">合并结果（按起点升序）.</param>
    /// <returns>是否由原生层完成.</returns>
    internal static bool TryMerge(IReadOnlyList<MediaByteRange> input, out IReadOnlyList<MediaByteRange> merged)
    {
        merged = Array.Empty<MediaByteRange>();
        if (!IsAvailable || input.Count == 0)
        {
            return false;
        }

        // 调用方缓冲区：从共享池借，避免每次合并都新分配两个数组（本方法是媒体读路径上的高频调用）。
        var pool = ArrayPool<RangeNative>.Shared;
        var payload = pool.Rent(input.Count);
        var buffer = pool.Rent(input.Count);
        try
        {
            // 空区间在托底实现里会被丢掉，这里先过一遍：既少传数据，也让输出上界可算。
            // 用下标而不是 foreach：`foreach` 走 IReadOnlyList 的接口枚举器，每次调用要额外
            // 分配 32 B 的箱化枚举器（实测 568 B/次 → 改用下标后 536 B/次）。
            var count = 0;
            for (var i = 0; i < input.Count; i++)
            {
                var item = input[i];
                if (item.IsEmpty)
                {
                    continue;
                }

                payload[count++] = new RangeNative(item.Start, item.Length);
            }

            if (count == 0)
            {
                merged = Array.Empty<MediaByteRange>();
                return true;
            }

            // 合并结果最多等于输入条数（全都互不相接的极端情况）。
            var written = NativeMerge(payload, (nuint)count, buffer, (nuint)buffer.Length);
            if (written < 0)
            {
                return false;
            }

            merged = Materialize(buffer, (int)Math.Min(written, buffer.Length));
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // 运行期才发现 DLL 不匹配：继续走 C# 实现，不把异常抛给调用链。
            // 但必须留下一次性诊断 —— 否则「原生层静默失效」和「区间算法本身变慢」在日志里长得一模一样，
            // 这正是本仓库发过陈旧 DLL 的同类问题（文件在、行为是旧的、没人报错）。
            LogFallbackOnce("native-unavailable", ex);
            return false;
        }
        finally
        {
            pool.Return(payload);
            pool.Return(buffer);
        }
    }

    /// <summary>
    /// 求窗口内的缺失区间；原生不可用或调用失败时返回 false.
    /// </summary>
    /// <param name="covered">已覆盖区间.</param>
    /// <param name="window">目标窗口.</param>
    /// <param name="missing">缺失区间.</param>
    /// <returns>是否由原生层完成.</returns>
    internal static bool TrySubtract(
        IReadOnlyList<MediaByteRange> covered,
        MediaByteRange window,
        out IReadOnlyList<MediaByteRange> missing)
    {
        missing = Array.Empty<MediaByteRange>();
        if (!IsAvailable)
        {
            return false;
        }

        if (window.IsEmpty)
        {
            return true;
        }

        var pool = ArrayPool<RangeNative>.Shared;
        var payload = pool.Rent(Math.Max(covered.Count, 1));
        // 求差最多把每个覆盖区间切成两段，再加窗口本身，上界是 count + 2。
        var buffer = pool.Rent(covered.Count + 2);
        try
        {
            var count = 0;
            for (var i = 0; i < covered.Count; i++)
            {
                var item = covered[i];
                if (item.IsEmpty)
                {
                    continue;
                }

                if (count == payload.Length)
                {
                    // Rent 回来的长度已 >= covered.Count，正常走不到；留着防御，不抛。
                    break;
                }

                payload[count++] = new RangeNative(item.Start, item.Length);
            }

            if (count == 0)
            {
                // 什么都没覆盖：整段窗口都是缺的，不必进原生层。
                missing = new[] { window };
                return true;
            }

            var written = NativeSubtract(
                payload,
                (nuint)count,
                new RangeNative(window.Start, window.Length),
                buffer,
                (nuint)buffer.Length);
            if (written < 0)
            {
                return false;
            }

            missing = Materialize(buffer, (int)Math.Min(written, buffer.Length));
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
        finally
        {
            pool.Return(payload);
            pool.Return(buffer);
        }
    }

    /// <summary>原生层不可用的诊断只记一次，避免每次区间调用都刷日志.</summary>
    /// <param name="reason">原因码.</param>
    /// <param name="error">触发异常（可为 null）.</param>
    private static void LogFallbackOnce(string reason, Exception? error)
    {
        if (Interlocked.Exchange(ref _fallbackLogged, 1) == 1)
        {
            return;
        }

        Serilog.Log.Warning(
            "原生区间加速不可用，已回退 C# 实现：原因={Reason} 异常={ErrorType} 消息={Message}（后续同类失败不再重复记录）",
            reason,
            error?.GetType().Name ?? "-",
            error?.Message ?? "-");
    }

    private static IReadOnlyList<MediaByteRange> Materialize(RangeNative[] buffer, int written)
    {
        if (written == 0)
        {
            return Array.Empty<MediaByteRange>();
        }

        var result = new MediaByteRange[written];
        for (var i = 0; i < written; i++)
        {
            result[i] = new MediaByteRange(buffer[i].Start, buffer[i].Length);
        }

        return result;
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
            return NativeAbiVersion() == ExpectedAbiVersion;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    // LibraryImport（源生成）而不是 DllImport：签名的 ABI 转换在编译期生成，类型不匹配时不再依赖运行期碰运气。
    [LibraryImport(LibraryName, EntryPoint = "bili_range_merge")]
    private static partial long NativeMerge(
        [In] RangeNative[] input,
        nuint inputLength,
        [Out] RangeNative[] output,
        nuint outputCapacity);

    [LibraryImport(LibraryName, EntryPoint = "bili_range_subtract")]
    private static partial long NativeSubtract(
        [In] RangeNative[] covered,
        nuint coveredLength,
        RangeNative window,
        [Out] RangeNative[] output,
        nuint outputCapacity);

    [LibraryImport(LibraryName, EntryPoint = "bili_native_abi_version")]
    private static partial uint NativeAbiVersion();

    /// <summary>
    /// 跨边界结构，与 Rust 侧 <c>BRange</c> 逐字段一致（i64 + i64，16 字节，8 字节对齐）。
    /// </summary>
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

        public override string ToString()
            => string.Create(CultureInfo.InvariantCulture, $"[{Start},{Start + Length})");
    }
}
