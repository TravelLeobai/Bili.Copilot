// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 原生（Rust）弹幕计算引擎互操作层。
/// <para>
/// 对应 Rust 模块 <c>src/Native/BiliCopilot.Native/src/danmaku.rs</c>，提供：
/// <list type="bullet">
/// <item>批量排序与 20,000ms 滑动窗口去重合并（<see cref="TryMergeAndSort"/>）；</item>
/// <item>弹幕时间密度分桶统计（<see cref="TryComputeDensityBuckets"/>）；</item>
/// <item>高级弹幕轨迹与透明度插值（<see cref="EvalAdvanced"/>）；</item>
/// <item>持久化弹幕会话引擎（过滤、轨道分配与防重叠碰撞、Seek 重建轨道、可见窗口二分查询）。</item>
/// </list>
/// </para>
/// <para>
/// 若原生 DLL 缺失、ABI 版本不符或设置了 <c>BILICOPILOT_DISABLE_NATIVE_ACCELERATION=1</c>，
/// <see cref="Available"/> 为 <see langword="false"/>，所有方法安全回退或无副作用返回。
/// </para>
/// </summary>
internal sealed partial class NativeDanmakuEngine : IDisposable
{
    internal const uint ExpectedAbiVersion = 1;
    internal const uint DuplicateMergeWindowMs = 20_000;

    internal const byte ModeUnknown = 0;
    internal const byte ModeRolling = 1;
    internal const byte ModeBottom = 4;
    internal const byte ModeTop = 5;
    internal const byte ModeReverseRolling = 6;
    internal const byte ModeAdvanced = 7;

    internal const byte InputFlagHasOutline = 1 << 0;
    internal const byte InputFlagIsRealtime = 1 << 1;
    internal const byte InputFlagAllowDensity = 1 << 2;
    internal const byte InputFlagNoMerge = 1 << 3;

    private const string LibraryName = "bilicopilot_native";
    private const string DisableEnvName = "BILICOPILOT_DISABLE_NATIVE_ACCELERATION";

    private static readonly bool IsAvailable = Probe();

    private nint _handle;

    private NativeDanmakuEngine(nint handle)
    {
        _handle = handle;
    }

    /// <summary>
    /// 析构兜底释放原生引擎句柄。
    /// </summary>
    ~NativeDanmakuEngine()
    {
        ReleaseHandle();
    }

    /// <summary>
    /// Gets 原生弹幕引擎是否可用。
    /// </summary>
    internal static bool Available => IsAvailable;

    /// <summary>
    /// Gets 当前实例是否持有有效的原生引擎句柄。
    /// </summary>
    internal bool IsNativeActive => Volatile.Read(ref _handle) != 0;

    /// <summary>
    /// Gets 当前引擎内已加载的弹幕条目数（原生不可用或已释放时返回 0）。
    /// </summary>
    internal int ItemCount
    {
        get
        {
            var handle = Volatile.Read(ref _handle);
            if (handle == 0)
            {
                return 0;
            }

            try
            {
                var count = NativeItemCount(handle);
                return count > 0 ? (int)Math.Min(count, int.MaxValue) : 0;
            }
            catch (Exception ex) when (IsNativeLoadException(ex))
            {
                return 0;
            }
        }
    }

    /// <summary>
    /// 创建一个持久化原生弹幕引擎实例；原生不可用时返回空句柄包装（所有实例方法安全空操作）。
    /// </summary>
    internal static NativeDanmakuEngine Create()
    {
        if (!IsAvailable)
        {
            return new NativeDanmakuEngine(0);
        }

        try
        {
            var handle = NativeCreate();
            return new NativeDanmakuEngine(handle);
        }
        catch (Exception ex) when (IsNativeLoadException(ex))
        {
            return new NativeDanmakuEngine(0);
        }
    }

    /// <summary>
    /// 将协议整数模式映射到紧凑字节模式常量。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte MapProtocolMode(int protocolMode)
        => protocolMode switch
        {
            1 => ModeRolling,
            4 => ModeBottom,
            5 => ModeTop,
            6 => ModeReverseRolling,
            7 => ModeAdvanced,
            _ => ModeUnknown,
        };

    /// <summary>
    /// 对弹幕文本计算零分配 64-bit FNV-1a + SplitMix64 哈希，供原生 20s 滑动窗口去重与关键词屏蔽使用。
    /// </summary>
    internal static ulong ComputeTextHash(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0xcbf2_9ce4_8422_2325UL;
        }

        return ComputeTextHash(text.AsSpan());
    }

    /// <summary>
    /// 对字符切片计算零分配 64-bit 哈希。
    /// </summary>
    internal static ulong ComputeTextHash(ReadOnlySpan<char> text)
    {
        var hash = 0xcbf2_9ce4_8422_2325UL;
        for (var i = 0; i < text.Length; i++)
        {
            hash ^= text[i];
            hash *= 0x0000_0100_0000_01b3UL;
        }

        // Avalanche mixing，降低短文本碰撞率。
        hash ^= hash >> 30;
        hash *= 0xbf58_476d_1ce4_e5b9UL;
        hash ^= hash >> 27;
        hash *= 0x94d0_49bb_1331_11ebUL;
        hash ^= hash >> 31;
        return hash;
    }

    /// <summary>
    /// 无状态批量排序 + 20,000ms 滑动窗口去重合并。
    /// </summary>
    internal static unsafe bool TryMergeAndSort(
        ReadOnlySpan<DanmakuNativeInput> input,
        bool mergeDuplicates,
        Span<DanmakuBatchResult> output,
        out int written)
    {
        written = 0;
        if (!IsAvailable || input.Length == 0 || output.Length < input.Length)
        {
            return false;
        }

        try
        {
            fixed (DanmakuNativeInput* pIn = input)
            fixed (DanmakuBatchResult* pOut = output)
            {
                var result = NativeMergeDuplicatesSorted(
                    pIn,
                    (nuint)input.Length,
                    mergeDuplicates ? (byte)1 : (byte)0,
                    pOut,
                    (nuint)output.Length);
                if (result < 0)
                {
                    return false;
                }

                written = (int)Math.Min(result, output.Length);
                return true;
            }
        }
        catch (Exception ex) when (IsNativeLoadException(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// 计算弹幕密度分桶（输入毫秒数组，输出各桶计数与有效桶数）。
    /// </summary>
    internal static unsafe bool TryComputeDensityBuckets(
        ReadOnlySpan<uint> startMs,
        uint bucketMs,
        uint maxSupportedMs,
        Span<uint> bucketsOut,
        out int activeBucketCount,
        out int totalValid)
    {
        activeBucketCount = 0;
        totalValid = 0;
        if (!IsAvailable || startMs.Length == 0 || bucketMs == 0 || bucketsOut.Length == 0)
        {
            return false;
        }

        try
        {
            uint total = 0;
            fixed (uint* pIn = startMs)
            fixed (uint* pOut = bucketsOut)
            {
                var buckets = NativeComputeDensityCurve(
                    pIn,
                    (nuint)startMs.Length,
                    bucketMs,
                    maxSupportedMs,
                    pOut,
                    (nuint)bucketsOut.Length,
                    &total);
                if (buckets < 0)
                {
                    return false;
                }

                activeBucketCount = (int)Math.Min(buckets, bucketsOut.Length);
                totalValid = (int)Math.Min(total, int.MaxValue);
                return true;
            }
        }
        catch (Exception ex) when (IsNativeLoadException(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// 计算高级弹幕在指定经过时间下的位置与透明度；原生不可用时自动走托管等价实现。
    /// </summary>
    internal static unsafe AdvancedDanmakuState EvalAdvanced(in AdvancedDanmakuParams parameters, double elapsedMs)
    {
        if (IsAvailable)
        {
            try
            {
                AdvancedDanmakuState state = default;
                fixed (AdvancedDanmakuParams* pParams = &parameters)
                {
                    if (NativeEvalAdvanced(pParams, elapsedMs, &state) == 0)
                    {
                        return state;
                    }
                }
            }
            catch (Exception ex) when (IsNativeLoadException(ex))
            {
                // Fall back to managed below.
            }
        }

        return EvalAdvancedManaged(in parameters, elapsedMs);
    }

    /// <summary>
    /// 托管等价实现（供原生不可用回退或差分测试对拍）。
    /// </summary>
    internal static AdvancedDanmakuState EvalAdvancedManaged(in AdvancedDanmakuParams parameters, double elapsedMs)
    {
        if (!double.IsFinite(elapsedMs) || elapsedMs < 0d || parameters.DurationMs == 0)
        {
            return new AdvancedDanmakuState(parameters.StartX, parameters.StartY, 0f, 0);
        }

        if (elapsedMs >= parameters.DurationMs)
        {
            return new AdvancedDanmakuState(parameters.EndX, parameters.EndY, 0f, 0);
        }

        var transDelay = (double)parameters.TransDelayMs;
        var tPos = elapsedMs <= transDelay
            ? 0d
            : parameters.TransDurationMs == 0
                ? 1d
                : Math.Clamp((elapsedMs - transDelay) / parameters.TransDurationMs, 0d, 1d);

        var alphaDelay = (double)parameters.AlphaDelayMs;
        var tAlpha = elapsedMs <= alphaDelay
            ? 0d
            : parameters.AlphaDurationMs == 0
                ? 1d
                : Math.Clamp((elapsedMs - alphaDelay) / parameters.AlphaDurationMs, 0d, 1d);

        var x = parameters.StartX + ((parameters.EndX - parameters.StartX) * (float)tPos);
        var y = parameters.StartY + ((parameters.EndY - parameters.StartY) * (float)tPos);
        var alpha = Math.Clamp(parameters.StartAlpha + ((parameters.EndAlpha - parameters.StartAlpha) * (float)tAlpha), 0f, 1f);
        return new AdvancedDanmakuState(x, y, alpha, 1);
    }

    /// <summary>
    /// 清空原生引擎内部状态。
    /// </summary>
    internal void Clear()
    {
        var handle = Volatile.Read(ref _handle);
        if (handle == 0)
        {
            return;
        }

        try
        {
            _ = NativeClear(handle);
        }
        catch (Exception ex) when (IsNativeLoadException(ex))
        {
        }
    }

    /// <summary>
    /// 将批量弹幕装载进持久化引擎（排序、可选 20s 去重、过滤与轨道初始化）。
    /// </summary>
    internal unsafe int LoadBatch(ReadOnlySpan<DanmakuNativeInput> items, bool mergeDuplicates)
    {
        var handle = Volatile.Read(ref _handle);
        if (handle == 0)
        {
            return -1;
        }

        try
        {
            if (items.IsEmpty)
            {
                return (int)NativeLoadBatch(handle, null, 0, mergeDuplicates ? (byte)1 : (byte)0);
            }

            fixed (DanmakuNativeInput* pItems = items)
            {
                return (int)NativeLoadBatch(handle, pItems, (nuint)items.Length, mergeDuplicates ? (byte)1 : (byte)0);
            }
        }
        catch (Exception ex) when (IsNativeLoadException(ex))
        {
            return -1;
        }
    }

    /// <summary>
    /// 更新持久化引擎的画布尺寸、速度、区域比例、启用模式、屏蔽关键词哈希与屏蔽颜色。
    /// </summary>
    internal unsafe bool SetConfig(
        in DanmakuEngineConfig config,
        ReadOnlySpan<ulong> blockedKeywordHashes = default,
        ReadOnlySpan<uint> blockedColors = default)
    {
        var handle = Volatile.Read(ref _handle);
        if (handle == 0)
        {
            return false;
        }

        try
        {
            fixed (DanmakuEngineConfig* pConfig = &config)
            fixed (ulong* pKw = blockedKeywordHashes)
            fixed (uint* pColors = blockedColors)
            {
                return NativeSetConfig(
                    handle,
                    pConfig,
                    blockedKeywordHashes.IsEmpty ? null : pKw,
                    (nuint)blockedKeywordHashes.Length,
                    blockedColors.IsEmpty ? null : pColors,
                    (nuint)blockedColors.Length) == 0;
            }
        }
        catch (Exception ex) when (IsNativeLoadException(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// 为已装载的索引条目绑定高级弹幕轨迹参数。
    /// </summary>
    internal unsafe bool SetAdvancedParams(ReadOnlySpan<uint> itemIndices, ReadOnlySpan<AdvancedDanmakuParams> parameters)
    {
        var handle = Volatile.Read(ref _handle);
        if (handle == 0 || itemIndices.Length != parameters.Length)
        {
            return false;
        }

        if (itemIndices.IsEmpty)
        {
            return true;
        }

        try
        {
            fixed (uint* pIdx = itemIndices)
            fixed (AdvancedDanmakuParams* pParams = parameters)
            {
                return NativeSetAdvancedParams(handle, pIdx, pParams, (nuint)itemIndices.Length) == 0;
            }
        }
        catch (Exception ex) when (IsNativeLoadException(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// 从指定时间点重建弹幕轨道并返回分配成功的条目数。
    /// </summary>
    internal int RebuildTracks(uint seekMs)
    {
        var handle = Volatile.Read(ref _handle);
        if (handle == 0)
        {
            return -1;
        }

        try
        {
            return (int)NativeRebuildTracks(handle, seekMs);
        }
        catch (Exception ex) when (IsNativeLoadException(ex))
        {
            return -1;
        }
    }

    /// <summary>
    /// Seek 到指定时间戳并重建后续轨道。
    /// </summary>
    internal int Seek(uint seekMs)
        => RebuildTracks(seekMs);

    /// <summary>
    /// 读取已加载到引擎中的去重排序结果条目。
    /// </summary>
    internal unsafe bool TryGetItems(Span<DanmakuBatchResult> output, out int count)
    {
        count = 0;
        var handle = Volatile.Read(ref _handle);
        if (handle == 0)
        {
            return false;
        }

        try
        {
            fixed (DanmakuBatchResult* pOut = output)
            {
                var result = NativeGetItems(handle, output.IsEmpty ? null : pOut, (nuint)output.Length);
                if (result < 0)
                {
                    return false;
                }

                count = (int)Math.Min(result, output.Length);
                return true;
            }
        }
        catch (Exception ex) when (IsNativeLoadException(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// 查询当前时间点可见窗口并输出平铺渲染指令（零分配路径）。
    /// </summary>
    internal unsafe bool TryQueryVisible(uint currentMs, Span<DanmakuRenderCommand> output, out int count)
    {
        count = 0;
        var handle = Volatile.Read(ref _handle);
        if (handle == 0)
        {
            return false;
        }

        try
        {
            fixed (DanmakuRenderCommand* pOut = output)
            {
                var result = NativeQueryVisible(handle, currentMs, output.IsEmpty ? null : pOut, (nuint)output.Length);
                if (result < 0)
                {
                    return false;
                }

                count = (int)Math.Min(result, output.Length);
                return true;
            }
        }
        catch (Exception ex) when (IsNativeLoadException(ex))
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        ReleaseHandle();
        GC.SuppressFinalize(this);
    }

    private void ReleaseHandle()
    {
        var handle = Interlocked.Exchange(ref _handle, 0);
        if (handle == 0)
        {
            return;
        }

        try
        {
            NativeDestroy(handle);
        }
        catch (Exception ex) when (IsNativeLoadException(ex))
        {
        }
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
            return NativeGlobalAbiVersion() == ExpectedAbiVersion
                && NativeDanmakuAbiVersion() == ExpectedAbiVersion;
        }
        catch (Exception ex) when (IsNativeLoadException(ex))
        {
            return false;
        }
    }

    private static bool IsNativeLoadException(Exception ex)
        => ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    [LibraryImport(LibraryName, EntryPoint = "bili_native_abi_version")]
    private static partial uint NativeGlobalAbiVersion();

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_abi_version")]
    private static partial uint NativeDanmakuAbiVersion();

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_create")]
    private static partial nint NativeCreate();

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_destroy")]
    private static partial void NativeDestroy(nint engine);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_clear")]
    private static partial long NativeClear(nint engine);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_item_count")]
    private static partial long NativeItemCount(nint engine);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_load_batch")]
    private static unsafe partial long NativeLoadBatch(
        nint engine,
        DanmakuNativeInput* items,
        nuint len,
        byte mergeDuplicates);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_set_config")]
    private static unsafe partial long NativeSetConfig(
        nint engine,
        DanmakuEngineConfig* config,
        ulong* keywordHashes,
        nuint keywordLen,
        uint* blockedColors,
        nuint blockedColorLen);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_set_advanced_params")]
    private static unsafe partial long NativeSetAdvancedParams(
        nint engine,
        uint* itemIndices,
        AdvancedDanmakuParams* parameters,
        nuint len);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_rebuild_tracks")]
    private static partial long NativeRebuildTracks(nint engine, uint seekMs);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_query_visible")]
    private static unsafe partial long NativeQueryVisible(
        nint engine,
        uint currentMs,
        DanmakuRenderCommand* output,
        nuint outputCap);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_get_items")]
    private static unsafe partial long NativeGetItems(
        nint engine,
        DanmakuBatchResult* output,
        nuint outputCap);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_merge_duplicates_sorted")]
    private static unsafe partial long NativeMergeDuplicatesSorted(
        DanmakuNativeInput* items,
        nuint len,
        byte mergeDuplicates,
        DanmakuBatchResult* output,
        nuint outputCap);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_compute_density_curve")]
    private static unsafe partial long NativeComputeDensityCurve(
        uint* startMs,
        nuint len,
        uint bucketMs,
        uint maxSupportedMs,
        uint* bucketsOut,
        nuint bucketsCap,
        uint* totalValidOut);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_eval_advanced")]
    private static unsafe partial long NativeEvalAdvanced(
        AdvancedDanmakuParams* parameters,
        double elapsedMs,
        AdvancedDanmakuState* outState);
}

/// <summary>
/// 跨边界弹幕输入结构，与 Rust 侧 <c>DanmakuNativeInput</c> 逐字段对应（48 字节）。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DanmakuNativeInput
{
    public ulong Id;
    public ulong TextHash;
    public uint SourceIndex;
    public uint StartMs;
    public uint DurationMs;
    public uint Color;
    public float FontSize;
    public float MeasuredWidth;
    public float MeasuredHeight;
    public byte Mode;
    public byte Flags;
    private byte _pad0;
    private byte _pad1;
}

/// <summary>
/// 批量去重排序输出条目，与 Rust 侧 <c>DanmakuBatchResult</c> 一致（16 字节）。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DanmakuBatchResult
{
    public uint SourceIndex;
    public uint StartMs;
    public uint DuplicateCount;
    public byte Mode;
    private byte _pad0;
    private byte _pad1;
    private byte _pad2;
}

/// <summary>
/// 原生弹幕引擎配置，与 Rust 侧 <c>DanmakuEngineConfig</c> 一致（48 字节）。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DanmakuEngineConfig
{
    public float ViewportWidth;
    public float ViewportHeight;
    public float RollingAreaRatio;
    public float RollingSpeed;
    public float FontSizeScale;
    public float TextOpacity;
    public float LaneHeight;
    public uint RollingDurationMs;
    public uint StaticDurationMs;
    public int RollingDensity;
    public byte EnableRolling;
    public byte EnableTop;
    public byte EnableBottom;
    public byte EnableReverse;
    public byte EnableAdvanced;
    public byte FilterColorful;
    private byte _pad0;
    private byte _pad1;

    internal static DanmakuEngineConfig CreateDefault() => new()
    {
        ViewportWidth = 1920f,
        ViewportHeight = 1080f,
        RollingAreaRatio = 1.0f,
        RollingSpeed = 6.0f,
        FontSizeScale = 1.0f,
        TextOpacity = 0.8f,
        LaneHeight = 0f,
        RollingDurationMs = 8000,
        StaticDurationMs = 4000,
        RollingDensity = -1,
        EnableRolling = 1,
        EnableTop = 1,
        EnableBottom = 1,
        EnableReverse = 1,
        EnableAdvanced = 1,
        FilterColorful = 0,
    };
}

/// <summary>
/// 可见窗口渲染指令，与 Rust 侧 <c>DanmakuRenderCommand</c> 一致（32 字节）。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DanmakuRenderCommand
{
    public uint SourceIndex;
    public int TrackIndex;
    public float X;
    public float Y;
    public float Alpha;
    public float Width;
    public float Height;
    public byte Mode;
    public byte Visible;
    private byte _pad0;
    private byte _pad1;
}

/// <summary>
/// 高级弹幕轨迹与透明度插值输入参数，与 Rust 侧 <c>AdvancedDanmakuParams</c> 一致（64 字节）。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct AdvancedDanmakuParams
{
    public ulong DurationMs;
    public ulong TransDurationMs;
    public ulong TransDelayMs;
    public ulong AlphaDurationMs;
    public ulong AlphaDelayMs;
    public float StartX;
    public float StartY;
    public float EndX;
    public float EndY;
    public float StartAlpha;
    public float EndAlpha;
}

/// <summary>
/// 高级弹幕插值输出状态，与 Rust 侧 <c>AdvancedDanmakuState</c> 一致（16 字节）。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct AdvancedDanmakuState
{
    public float X;
    public float Y;
    public float Alpha;
    public byte Visible;
    private byte _pad0;
    private byte _pad1;
    private byte _pad2;

    public AdvancedDanmakuState(float x, float y, float alpha, byte visible)
    {
        X = x;
        Y = y;
        Alpha = alpha;
        Visible = visible;
        _pad0 = 0;
        _pad1 = 0;
        _pad2 = 0;
    }
}
