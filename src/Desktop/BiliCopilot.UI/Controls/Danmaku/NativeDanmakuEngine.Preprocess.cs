// Copyright (c) Bili Copilot. All rights reserved.

using System.Runtime.InteropServices;

namespace BiliCopilot.UI.Controls.Danmaku;

internal sealed partial class NativeDanmakuEngine
{
    /// <summary>
    /// 无状态批量预处理（对应 Rust <c>bili_danmaku_preprocess_batch</c>）：一次调用完成
    /// 排序、可选 20s 去重、模式/屏蔽词/屏蔽颜色过滤、同屏密度上限、有效时长/宽度与轨道分配.
    /// <para>
    /// 输出条目按 <c>start_ms</c> 升序，包含去重后的全部条目（含被过滤的）；
    /// <see cref="DanmakuPreprocessResult.FilterFlags"/> 为 0 且
    /// <see cref="DanmakuPreprocessResult.TrackIndex"/> &gt;= 0 的才是可显示条目.
    /// </para>
    /// </summary>
    /// <returns>原生是否调用成功（输出容量不足等返回 false）.</returns>
    internal static unsafe bool TryPreprocessBatch(
        ReadOnlySpan<DanmakuNativeInput> items,
        DanmakuEngineConfig config,
        ReadOnlySpan<ulong> blockedKeywordHashes,
        ReadOnlySpan<uint> blockedColors,
        bool mergeDuplicates,
        uint seekMs,
        Span<DanmakuPreprocessResult> output,
        out int written)
    {
        written = 0;
        if (!IsAvailable)
        {
            return false;
        }

        try
        {
            DanmakuEngineConfig* pConfig = &config;
            fixed (DanmakuNativeInput* pItems = items)
            fixed (ulong* pKeywords = blockedKeywordHashes)
            fixed (uint* pColors = blockedColors)
            fixed (DanmakuPreprocessResult* pOut = output)
            {
                var result = NativePreprocessBatch(
                    items.IsEmpty ? null : pItems,
                    (nuint)items.Length,
                    pConfig,
                    blockedKeywordHashes.IsEmpty ? null : pKeywords,
                    (nuint)blockedKeywordHashes.Length,
                    blockedColors.IsEmpty ? null : pColors,
                    (nuint)blockedColors.Length,
                    mergeDuplicates ? (byte)1 : (byte)0,
                    seekMs,
                    output.IsEmpty ? null : pOut,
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

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_preprocess_batch")]
    private static unsafe partial long NativePreprocessBatch(
        DanmakuNativeInput* items,
        nuint length,
        DanmakuEngineConfig* config,
        ulong* keywordHashes,
        nuint keywordLength,
        uint* blockedColors,
        nuint blockedColorLength,
        byte mergeDuplicates,
        uint seekMs,
        DanmakuPreprocessResult* output,
        nuint outputCap);
}

/// <summary>
/// 无状态批量预处理输出条目，与 Rust 侧 <c>DanmakuPreprocessResult</c> 一致（32 字节）.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DanmakuPreprocessResult
{
    public uint SourceIndex;
    public uint StartMs;
    public uint DuplicateCount;
    public uint EffectiveDurationMs;
    public float EffectiveWidth;
    public float EffectiveHeight;
    public int TrackIndex;
    public byte Mode;
    public byte FilterFlags;
    private byte _pad0;
    private byte _pad1;
}
