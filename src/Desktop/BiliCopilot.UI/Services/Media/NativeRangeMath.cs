// Copyright (c) Bili Copilot. All rights reserved.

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
/// 可用性判断（任一不满足就退回 C# 实现，不影响功能）：
/// <list type="number">
/// <item>DLL 能加载；</item>
/// <item><c>bili_native_abi_version()</c> 等于 <see cref="ExpectedAbiVersion"/>；</item>
/// <item>环境变量 <c>BILICOPILOT_DISABLE_NATIVE_ACCELERATION</c> 不是 <c>1</c>。</item>
/// </list>
/// </para>
/// </summary>
internal static class NativeRangeMath
{
    private const string LibraryName = "bilicopilot_native";
    private const int ExpectedAbiVersion = 1;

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

        // 空区间在托底实现里会被丢掉，这里先过一遍：既少传数据，也让输出上界可算。
        var payload = new RangeNative[input.Count];
        var count = 0;
        foreach (var item in input)
        {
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

        if (count != payload.Length)
        {
            Array.Resize(ref payload, count);
        }

        // 合并结果最多等于输入条数（全都互不相接的极端情况）。
        var buffer = new RangeNative[count];
        try
        {
            var written = NativeMerge(payload, count, buffer, buffer.Length);
            if (written < 0)
            {
                return false;
            }

            merged = Materialize(buffer, written);
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // 运行期才发现 DLL 不匹配：继续走 C# 实现，不把异常抛给调用链。
            return false;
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

        var payload = new RangeNative[Math.Max(covered.Count, 1)];
        var count = 0;
        foreach (var item in covered)
        {
            if (item.IsEmpty)
            {
                continue;
            }

            if (count == payload.Length)
            {
                Array.Resize(ref payload, payload.Length * 2);
            }

            payload[count++] = new RangeNative(item.Start, item.Length);
        }

        if (count == 0)
        {
            // 什么都没覆盖：整段窗口都是缺的，不必进原生层。
            missing = new[] { window };
            return true;
        }

        var buffer = new RangeNative[count + 2];
        try
        {
            var written = NativeSubtract(
                payload,
                count,
                new RangeNative(window.Start, window.Length),
                buffer,
                buffer.Length);
            if (written < 0)
            {
                return false;
            }

            missing = Materialize(buffer, written);
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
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

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "bili_range_merge")]
    private static extern int NativeMerge(
        [In] RangeNative[] input,
        int inputLength,
        [Out] RangeNative[] output,
        int outputCapacity);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "bili_range_subtract")]
    private static extern int NativeSubtract(
        [In] RangeNative[] covered,
        int coveredLength,
        RangeNative window,
        [Out] RangeNative[] output,
        int outputCapacity);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "bili_native_abi_version")]
    private static extern int NativeAbiVersion();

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