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
    internal const uint ExpectedDanmakuAbiVersion = 2;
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

    private readonly EngineHandle _handle;

    private NativeDanmakuEngine(nint handle)
    {
        _handle = new EngineHandle(handle);
    }

    /// <summary>
    /// Gets 原生弹幕引擎是否可用。
    /// </summary>
    internal static bool Available => IsAvailable;

    private static int _jumpTimeNativeUsable = 1;
    private static int _layoutReaderNativeUsable = 1;
    private static int _frameReaderNativeUsable = 1;

    /// <summary>
    /// 原生解析「跳转时间」弹幕文本（t151：把 <c>DanmakuJumpDetector</c> 的三条正则下沉到 Rust）.
    /// 命中返回 true 并写 <paramref name="seconds"/>；原生不可用 / 旧 DLL 无该导出 / 未命中都返回 false，
    /// 由托管正则回退（命中差异以正则为准）.
    /// </summary>
    /// <param name="text">弹幕文本.</param>
    /// <param name="allowBare">是否允许裸 mm:ss.</param>
    /// <param name="seconds">目标秒数.</param>
    /// <returns>原生是否命中.</returns>
    internal static unsafe bool TryParseJumpTime(string text, bool allowBare, out double seconds)
    {
        seconds = 0;
        if (Volatile.Read(ref _jumpTimeNativeUsable) == 0 || !IsAvailable || string.IsNullOrEmpty(text))
        {
            return false;
        }

        var max = System.Text.Encoding.UTF8.GetMaxByteCount(text.Length);
        Span<byte> buffer = max <= 256 ? stackalloc byte[256] : new byte[max];
        var written = System.Text.Encoding.UTF8.GetBytes(text, buffer);
        fixed (byte* pointer = buffer)
        {
            double value;
            long result;
            try
            {
                result = NativeParseJumpTime(pointer, (nuint)written, allowBare ? (byte)1 : (byte)0, &value);
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
            {
                // 旧 DLL 没有这个导出：本进程内不再尝试，全部走托管正则.
                Volatile.Write(ref _jumpTimeNativeUsable, 0);
                return false;
            }

            if (result == 1)
            {
                seconds = value;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 从原生引擎取走唯一的三缓冲布局快照消费端（底层通过 <c>Arc</c> 与引擎生命周期解耦，释放顺序无关）。
    /// 旧版 DLL 未导出该符号、句柄无效或已被取走时返回 <see langword="null"/>。
    /// </summary>
    internal DanmakuLayoutReader? TakeLayoutReader()
    {
        if (Volatile.Read(ref _layoutReaderNativeUsable) == 0 || !IsNativeActive)
        {
            return null;
        }

        try
        {
            var raw = NativeTakeLayoutReader(_handle);
            return raw == IntPtr.Zero ? null : new DanmakuLayoutReader(raw);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            // 旧 DLL 没有该增量导出：进程内关闭不再尝试，保持向后兼容.
            Volatile.Write(ref _layoutReaderNativeUsable, 0);
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    /// 三缓冲布局快照的独立单消费者句柄（与 <see cref="NativeDanmakuEngine"/> 生命周期解耦，可跨线程安全轮询与释放）。
    /// </summary>
    internal sealed class DanmakuLayoutReader : IDisposable
    {
        private readonly LayoutReaderHandle _readerHandle;

        internal DanmakuLayoutReader(nint handle)
        {
            _readerHandle = new LayoutReaderHandle(handle);
        }

        /// <summary>
        /// 无锁尝试读取最新不可撕裂布局快照；仅在有新快照发布时返回 <see langword="true"/>。
        /// </summary>
        /// <param name="snapshot">输出布局快照。</param>
        /// <returns>是否读取到新发布的快照。</returns>
        internal unsafe bool TryRead(out DanmakuLayoutSnapshot snapshot)
        {
            snapshot = default;
            if (_readerHandle.IsInvalid || _readerHandle.IsClosed)
            {
                return false;
            }

            try
            {
                fixed (DanmakuLayoutSnapshot* ptr = &snapshot)
                {
                    return NativeLayoutReaderTryRead(_readerHandle, ptr) == 1;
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
            _readerHandle.Dispose();
            GC.SuppressFinalize(this);
        }
    }

    private sealed class LayoutReaderHandle : SafeHandle
    {
        public LayoutReaderHandle(nint handle)
            : base(IntPtr.Zero, ownsHandle: true)
        {
            SetHandle(handle);
        }

        public override bool IsInvalid => handle == IntPtr.Zero;

        protected override bool ReleaseHandle()
        {
            try
            {
                NativeLayoutReaderDestroy(handle);
            }
            catch (Exception ex) when (IsNativeLoadException(ex))
            {
            }

            return true;
        }
    }

    /// <summary>
    /// 在 Rust 独占槽位中生成 <paramref name="currentMs"/> 的完整渲染帧并原子发布到三缓冲邮箱。
    /// 三个槽位各自复用内部 <c>Vec</c> 容量，稳态零堆分配。
    /// </summary>
    internal int PublishRenderFrame(uint currentMs)
    {
        if (Volatile.Read(ref _frameReaderNativeUsable) == 0 || !IsNativeActive)
        {
            return -1;
        }

        try
        {
            return (int)NativePublishRenderFrame(_handle, currentMs);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            Volatile.Write(ref _frameReaderNativeUsable, 0);
            return -1;
        }
        catch (ObjectDisposedException)
        {
            return -1;
        }
    }

    /// <summary>
    /// 从原生引擎取走唯一的完整渲染帧三缓冲消费端（底层通过 <c>Arc</c> 与引擎生命周期解耦，释放顺序无关）。
    /// 旧版 DLL 未导出该符号、句柄无效或已被取走时返回 <see langword="null"/>。
    /// </summary>
    internal DanmakuFrameReader? TakeFrameReader()
    {
        if (Volatile.Read(ref _frameReaderNativeUsable) == 0 || !IsNativeActive)
        {
            return null;
        }

        try
        {
            var raw = NativeTakeFrameReader(_handle);
            return raw == IntPtr.Zero ? null : new DanmakuFrameReader(raw);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            Volatile.Write(ref _frameReaderNativeUsable, 0);
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    /// 三缓冲完整渲染帧的独立单消费者句柄（承载每帧 <see cref="DanmakuRenderCommand"/> 列表，与引擎生命周期解耦）。
    /// </summary>
    internal sealed class DanmakuFrameReader : IDisposable
    {
        private readonly FrameReaderHandle _readerHandle;

        internal DanmakuFrameReader(nint handle)
        {
            _readerHandle = new FrameReaderHandle(handle);
        }

        /// <summary>
        /// 无锁获取最新完整渲染帧。返回 <c>1</c> 表示成功获取新帧，返回 <c>0</c> 表示暂无新帧，
        /// 返回 <see cref="QueryErrorCapacity"/> 表示新帧已持有且 <paramref name="meta"/>.VisibleCount 为所需容量（调用方扩容后应调用 <see cref="CopyCurrent"/>）。
        /// </summary>
        internal unsafe int TryAcquire(out DanmakuFrameMeta meta, Span<DanmakuRenderCommand> output)
        {
            meta = default;
            if (_readerHandle.IsInvalid || _readerHandle.IsClosed)
            {
                return -1;
            }

            try
            {
                fixed (DanmakuFrameMeta* metaPtr = &meta)
                fixed (DanmakuRenderCommand* cmdPtr = output)
                {
                    return NativeFrameReaderTryAcquire(_readerHandle, metaPtr, cmdPtr, (nuint)output.Length);
                }
            }
            catch (Exception ex) when (IsNativeLoadException(ex))
            {
                return -1;
            }
        }

        /// <summary>
        /// 将当前已持有槽位中的完整渲染帧重新拷入更大的缓冲（用于 <see cref="QueryErrorCapacity"/> 扩容重试，不丢帧）。
        /// </summary>
        internal unsafe int CopyCurrent(out DanmakuFrameMeta meta, Span<DanmakuRenderCommand> output)
        {
            meta = default;
            if (_readerHandle.IsInvalid || _readerHandle.IsClosed)
            {
                return -1;
            }

            try
            {
                fixed (DanmakuFrameMeta* metaPtr = &meta)
                fixed (DanmakuRenderCommand* cmdPtr = output)
                {
                    return NativeFrameReaderCopyCurrent(_readerHandle, metaPtr, cmdPtr, (nuint)output.Length);
                }
            }
            catch (Exception ex) when (IsNativeLoadException(ex))
            {
                return -1;
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            _readerHandle.Dispose();
            GC.SuppressFinalize(this);
        }
    }

    private sealed class FrameReaderHandle : SafeHandle
    {
        public FrameReaderHandle(nint handle)
            : base(IntPtr.Zero, ownsHandle: true)
        {
            SetHandle(handle);
        }

        public override bool IsInvalid => handle == IntPtr.Zero;

        protected override bool ReleaseHandle()
        {
            try
            {
                NativeFrameReaderDestroy(handle);
            }
            catch (Exception ex) when (IsNativeLoadException(ex))
            {
            }

            return true;
        }
    }

    /// <summary>
    /// Gets 当前实例是否持有有效的原生引擎句柄。
    /// </summary>
    internal bool IsNativeActive => !_handle.IsInvalid && !_handle.IsClosed;

    /// <summary>
    /// 原生引擎句柄（t126）：生命周期交给 <see cref="SafeHandle"/> ——
    /// 终结器 / <see cref="Dispose"/> 只释放一次（原来是 Interlocked + 终结器），
    /// 每次 P/Invoke 期间运行时自动 DangerousAddRef/Release：别的线程 Dispose 掉引擎时，
    /// 正在执行的那次调用用完了才真正释放，不会出现「调用中途引擎被 destroy」的 use-after-free.
    /// </summary>
    private sealed class EngineHandle : SafeHandle
    {
        public EngineHandle(nint handle)
            : base(IntPtr.Zero, ownsHandle: true)
        {
            SetHandle(handle);
        }

        public override bool IsInvalid => handle == IntPtr.Zero;

        protected override bool ReleaseHandle()
        {
            try
            {
                NativeDestroy(handle);
            }
            catch (Exception ex) when (IsNativeLoadException(ex))
            {
            }

            return true;
        }
    }

    /// <summary>
    /// Gets 当前引擎内已加载的弹幕条目数（原生不可用或已释放时返回 0）。
    /// </summary>
    internal int ItemCount
    {
        get
        {
            if (_handle.IsInvalid || _handle.IsClosed)
            {
                return 0;
            }

            try
            {
                var count = NativeItemCount(_handle);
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

    private static int _mergeSimilarExUsable = 1;

    /// <summary>
    /// pakku 风格近文本合并（2-gram 余弦 + 时间窗；输入须按 StartMs 升序）。
    /// <paramref name="texts"/> 与输入等长，返回的 <c>source_index</c> 是输入下标。
    /// <paramref name="sameType"/> 为 true 时启用「2333/666/fff/hhh 纯重复视为同类」归一化。
    /// </summary>
    internal static unsafe bool TryMergeSimilarAndSort(
        ReadOnlySpan<DanmakuNativeInput> input,
        IReadOnlyList<string> texts,
        uint windowMs,
        float threshold,
        bool sameType,
        Span<DanmakuBatchResult> output,
        out int written)
        => TryMergeSimilarAndSort(input, texts, windowMs, threshold, sameType, output, Span<uint>.Empty, out written, out _);

    /// <summary>
    /// pakku 风格近文本合并扩展版：可选输出 <paramref name="groupOut"/>（每个输入归入的保留下标），
    /// 若原生 DLL 不含 <c>bili_danmaku_merge_similar_sorted_ex</c> 则自动回退基础导出（<paramref name="hasGroups"/> = false）。
    /// </summary>
    internal static unsafe bool TryMergeSimilarAndSort(
        ReadOnlySpan<DanmakuNativeInput> input,
        IReadOnlyList<string> texts,
        uint windowMs,
        float threshold,
        bool sameType,
        Span<DanmakuBatchResult> output,
        Span<uint> groupOut,
        out int written,
        out bool hasGroups)
    {
        written = 0;
        hasGroups = false;
        if (!IsAvailable || input.Length == 0 || texts.Count != input.Length || output.Length < input.Length)
        {
            return false;
        }

        var wantGroups = groupOut.Length >= input.Length && Volatile.Read(ref _mergeSimilarExUsable) != 0;
        var offsets = System.Buffers.ArrayPool<uint>.Shared.Rent(input.Length + 1);
        var total = 0;
        for (var i = 0; i < texts.Count; i++)
        {
            offsets[i] = (uint)total;
            total += System.Text.Encoding.UTF8.GetByteCount(texts[i] ?? string.Empty);
        }

        offsets[texts.Count] = (uint)total;
        var blob = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Max(1, total));
        var pos = 0;
        for (var i = 0; i < texts.Count; i++)
        {
            pos += System.Text.Encoding.UTF8.GetBytes(texts[i] ?? string.Empty, blob.AsSpan(pos));
        }

        try
        {
            fixed (DanmakuNativeInput* pIn = input)
            fixed (uint* pOff = offsets)
            fixed (byte* pText = blob)
            fixed (DanmakuBatchResult* pOut = output)
            {
                long result;
                if (wantGroups)
                {
                    fixed (uint* pGroups = groupOut)
                    {
                        try
                        {
                            result = NativeMergeSimilarSortedEx(
                                pIn,
                                (nuint)input.Length,
                                pText,
                                pOff,
                                windowMs,
                                threshold,
                                sameType ? (byte)1 : (byte)0,
                                pOut,
                                (nuint)output.Length,
                                pGroups);
                            hasGroups = result >= 0;
                        }
                        catch (EntryPointNotFoundException)
                        {
                            Volatile.Write(ref _mergeSimilarExUsable, 0);
                            result = NativeMergeSimilarSorted(
                                pIn,
                                (nuint)input.Length,
                                pText,
                                pOff,
                                windowMs,
                                threshold,
                                sameType ? (byte)1 : (byte)0,
                                pOut,
                                (nuint)output.Length);
                        }
                    }
                }
                else
                {
                    result = NativeMergeSimilarSorted(
                        pIn,
                        (nuint)input.Length,
                        pText,
                        pOff,
                        windowMs,
                        threshold,
                        sameType ? (byte)1 : (byte)0,
                        pOut,
                        (nuint)output.Length);
                }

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
        finally
        {
            System.Buffers.ArrayPool<uint>.Shared.Return(offsets);
            System.Buffers.ArrayPool<byte>.Shared.Return(blob);
        }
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
    internal static unsafe AdvancedDanmakuState EvalAdvanced(AdvancedDanmakuParams parameters, double elapsedMs)
    {
        if (IsAvailable)
        {
            try
            {
                AdvancedDanmakuState state = default;
                if (NativeEvalAdvanced(&parameters, elapsedMs, &state) == 0)
                {
                    return state;
                }
            }
            catch (Exception ex) when (IsNativeLoadException(ex))
            {
                // Fall back to managed below.
            }
        }

        return EvalAdvancedManaged(parameters, elapsedMs);
    }

    /// <summary>
    /// 托管等价实现（供原生不可用回退或差分测试对拍）。
    /// </summary>
    internal static AdvancedDanmakuState EvalAdvancedManaged(AdvancedDanmakuParams parameters, double elapsedMs)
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
        if (_handle.IsInvalid || _handle.IsClosed)
        {
            return;
        }

        try
        {
            _ = NativeClear(_handle);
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
        if (_handle.IsInvalid || _handle.IsClosed)
        {
            return -1;
        }

        try
        {
            if (items.IsEmpty)
            {
                return (int)NativeLoadBatch(_handle, null, 0, mergeDuplicates ? (byte)1 : (byte)0);
            }

            fixed (DanmakuNativeInput* pItems = items)
            {
                return (int)NativeLoadBatch(_handle, pItems, (nuint)items.Length, mergeDuplicates ? (byte)1 : (byte)0);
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
        DanmakuEngineConfig config,
        ReadOnlySpan<ulong> blockedKeywordHashes = default,
        ReadOnlySpan<uint> blockedColors = default)
    {
        if (_handle.IsInvalid || _handle.IsClosed)
        {
            return false;
        }

        try
        {
            fixed (ulong* pKw = blockedKeywordHashes)
            fixed (uint* pColors = blockedColors)
            {
                return NativeSetConfig(
                    _handle,
                    &config,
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
        if (_handle.IsInvalid || _handle.IsClosed || itemIndices.Length != parameters.Length)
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
                return NativeSetAdvancedParams(_handle, pIdx, pParams, (nuint)itemIndices.Length) == 0;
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
        if (_handle.IsInvalid || _handle.IsClosed)
        {
            return -1;
        }

        try
        {
            return (int)NativeRebuildTracks(_handle, seekMs);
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
        if (_handle.IsInvalid || _handle.IsClosed)
        {
            return false;
        }

        try
        {
            fixed (DanmakuBatchResult* pOut = output)
            {
                var result = NativeGetItems(_handle, output.IsEmpty ? null : pOut, (nuint)output.Length);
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

    /// <summary>Rust 侧返回码：输出缓冲容量不够（调用方应扩容后重查，而不是当空结果用）.</summary>
    internal const long QueryErrorCapacity = -2;

    /// <summary>
    /// 查询当前时间点可见窗口并输出平铺渲染指令（零分配路径），返回 Rust 原始返回码（0 成功，负值失败）.
    /// </summary>
    internal unsafe long QueryVisible(uint currentMs, Span<DanmakuRenderCommand> output, out int count)
    {
        count = 0;
        if (_handle.IsInvalid || _handle.IsClosed)
        {
            return -1;
        }

        try
        {
            fixed (DanmakuRenderCommand* pOut = output)
            {
                var result = NativeQueryVisible(_handle, currentMs, output.IsEmpty ? null : pOut, (nuint)output.Length);
                if (result < 0)
                {
                    return result;
                }

                count = (int)Math.Min(result, output.Length);
                return 0;
            }
        }
        catch (Exception ex) when (IsNativeLoadException(ex))
        {
            return -1;
        }
    }

    /// <summary>
    /// 查询当前时间点可见窗口并输出平铺渲染指令（零分配路径）。
    /// </summary>
    internal bool TryQueryVisible(uint currentMs, Span<DanmakuRenderCommand> output, out int count)
        => QueryVisible(currentMs, output, out count) == 0;

    /// <inheritdoc/>
    public void Dispose()
    {
        // 实际释放发生在 EngineHandle.ReleaseHandle（SafeHandle 自己的终结器兜底）：
        // 还有别的线程正在某次 P/Invoke 里用这个句柄时，运行时等那次调用结束才会走到 ReleaseHandle.
        _handle.Dispose();
        GC.SuppressFinalize(this);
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
                && NativeDanmakuAbiVersion() == ExpectedDanmakuAbiVersion;
        }
        catch (Exception ex) when (IsNativeLoadException(ex))
        {
            return false;
        }
    }

    private static bool IsNativeLoadException(Exception ex)
        => ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or ObjectDisposedException;

    [LibraryImport(LibraryName, EntryPoint = "bili_native_abi_version")]
    private static partial uint NativeGlobalAbiVersion();

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_parse_jump_time")]
    private static unsafe partial long NativeParseJumpTime(byte* text, nuint length, byte allowBare, double* outSeconds);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_abi_version")]
    private static partial uint NativeDanmakuAbiVersion();

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_create")]
    private static partial nint NativeCreate();

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_destroy")]
    private static partial void NativeDestroy(nint engine);

    // t126：以下引擎函数第一个参数直接用 EngineHandle（SafeHandle）——
    // LibraryImport 生成的封送会在调用期间 DangerousAddRef / Release，与 Dispose 并发时安全.
    // 只有 destroy 本身仍拿裸指针（它从 ReleaseHandle 里调，那时句柄正在关闭，不能再 AddRef）.
    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_clear")]
    private static partial long NativeClear(EngineHandle engine);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_item_count")]
    private static partial long NativeItemCount(EngineHandle engine);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_load_batch")]
    private static unsafe partial long NativeLoadBatch(
        EngineHandle engine,
        DanmakuNativeInput* items,
        nuint len,
        byte mergeDuplicates);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_set_config")]
    private static unsafe partial long NativeSetConfig(
        EngineHandle engine,
        DanmakuEngineConfig* config,
        ulong* keywordHashes,
        nuint keywordLen,
        uint* blockedColors,
        nuint blockedColorLen);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_set_advanced_params")]
    private static unsafe partial long NativeSetAdvancedParams(
        EngineHandle engine,
        uint* itemIndices,
        AdvancedDanmakuParams* parameters,
        nuint len);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_rebuild_tracks")]
    private static partial long NativeRebuildTracks(EngineHandle engine, uint seekMs);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_query_visible")]
    private static unsafe partial long NativeQueryVisible(
        EngineHandle engine,
        uint currentMs,
        DanmakuRenderCommand* output,
        nuint outputCap);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_get_items")]
    private static unsafe partial long NativeGetItems(
        EngineHandle engine,
        DanmakuBatchResult* output,
        nuint outputCap);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_take_layout_reader")]
    private static partial nint NativeTakeLayoutReader(EngineHandle engine);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_layout_reader_try_read")]
    private static unsafe partial int NativeLayoutReaderTryRead(
        LayoutReaderHandle reader,
        DanmakuLayoutSnapshot* outSnapshot);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_layout_reader_destroy")]
    private static partial void NativeLayoutReaderDestroy(nint reader);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_publish_render_frame")]
    private static partial long NativePublishRenderFrame(EngineHandle engine, uint currentMs);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_engine_take_frame_reader")]
    private static partial nint NativeTakeFrameReader(EngineHandle engine);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_frame_reader_try_acquire")]
    private static unsafe partial int NativeFrameReaderTryAcquire(
        FrameReaderHandle reader,
        DanmakuFrameMeta* outMeta,
        DanmakuRenderCommand* outCmds,
        nuint outCap);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_frame_reader_copy_current")]
    private static unsafe partial int NativeFrameReaderCopyCurrent(
        FrameReaderHandle reader,
        DanmakuFrameMeta* outMeta,
        DanmakuRenderCommand* outCmds,
        nuint outCap);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_frame_reader_destroy")]
    private static partial void NativeFrameReaderDestroy(nint reader);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_merge_similar_sorted")]
    private static unsafe partial long NativeMergeSimilarSorted(
        DanmakuNativeInput* items,
        nuint len,
        byte* texts,
        uint* textOffsets,
        uint windowMs,
        float threshold,
        byte sameType,
        DanmakuBatchResult* output,
        nuint outputCap);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_merge_similar_sorted_ex")]
    private static unsafe partial long NativeMergeSimilarSortedEx(
        DanmakuNativeInput* items,
        nuint len,
        byte* texts,
        uint* textOffsets,
        uint windowMs,
        float threshold,
        byte sameType,
        DanmakuBatchResult* output,
        nuint outputCap,
        uint* groupOut);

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
    public byte TopToBottom;
    public byte TopToRolling;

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
        StaticDurationMs = 3000,
        RollingDensity = -1,
        EnableRolling = 1,
        EnableTop = 1,
        EnableBottom = 1,
        EnableReverse = 1,
        EnableAdvanced = 1,
        FilterColorful = 0,
        TopToBottom = 1,
        TopToRolling = 1,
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
/// 不可撕裂的弹幕完整渲染帧头，与 Rust 侧 <c>DanmakuFrameMetaC</c> 对齐（24 字节）。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DanmakuFrameMeta
{
    public ulong FrameSeq;
    public ulong LayoutEpoch;
    public uint PlayMs;
    public uint VisibleCount;
}

/// <summary>
/// 不可撕裂的弹幕布局快照（三缓冲消费端读取结果），与 Rust 侧 <c>DanmakuLayoutSnapshotC</c> 对齐（40 字节）。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DanmakuLayoutSnapshot
{
    public ulong Epoch;
    public uint SeekMs;
    public uint AssignedCount;
    public uint MaxDurationMs;
    public float ActiveLaneHeight;
    public float ViewportWidth;
    public float ViewportHeight;
    public float TextOpacity;
    private uint _pad;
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
