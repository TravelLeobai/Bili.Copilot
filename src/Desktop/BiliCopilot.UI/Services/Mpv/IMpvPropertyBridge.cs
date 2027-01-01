// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services.Mpv;

/// <summary>一段可以直接跳过去的已缓存区间（秒）.</summary>
/// <param name="Start">起点.</param>
/// <param name="End">终点.</param>
public readonly record struct MpvSeekableRangeSnapshot(double Start, double End);

/// <summary>
/// 直接读 <c>demuxer-cache-state</c> 节点字段的快照（与 <c>MpvClient.CacheStateChanged</c> 事件同源，t131）.
/// </summary>
/// <param name="ForwardBytes">前向缓存字节（fw-bytes）.</param>
/// <param name="FileCacheBytes">磁盘缓存字节（file-cache-bytes）.</param>
/// <param name="BofCached">是否已缓到流开头.</param>
/// <param name="EofCached">是否已缓到流结尾.</param>
/// <param name="SeekableRanges">可直接跳转的已缓存区间.</param>
public readonly record struct MpvNodeCacheState(
    long ForwardBytes,
    long FileCacheBytes,
    bool BofCached,
    bool EofCached,
    IReadOnlyList<MpvSeekableRangeSnapshot> SeekableRanges);

/// <summary>
/// mpv 属性桥：直接按属性名读写 mpv 属性.
/// <para>
/// 为什么需要它：内核的 <c>MpvClient</c> 只给了几个固定 setter
/// （demuxer-max-bytes / demuxer-readahead-secs / demuxer-max-back-bytes / cache-on-disk / cache-dir），
/// <c>cache-secs</c>、<c>demuxer-donate-buffer</c>、<c>demuxer-seekable-cache</c> 根本没有 setter，
/// 缓冲链路必须能下发它们，才能让设置页里的选项真的生效.
/// </para>
/// <para>
/// 约定：<b>所有方法都不抛异常</b>，失败返回 false 并给出原因，由调用方决定记日志还是降级.
/// 实现走 <c>MpvClient.Handle</c> + <c>MpvNative</c>，在 mpv 事件线程之外调用是安全的（mpv 属性接口本身线程安全）.
/// </para>
/// </summary>
public interface IMpvPropertyBridge
{
    /// <summary>
    /// 本绑定能不能直接读出 node 属性的字段.
    /// t131 起为 <c>true</c>：本地补上 <c>mpv_free_node_contents</c> 后，可以用 <c>MpvNative.GetProperty(Node)</c>
    /// 读 <c>demuxer-cache-state</c> 的字段（之前包没导出释放函数，读了会漏 mpv 堆上的节点树，所以标成 false）.
    /// </summary>
    bool CanReadNodeFields { get; }

    /// <summary>
    /// 设置一个属性（字符串形式，mpv 会按属性自身类型解析）.
    /// </summary>
    /// <param name="name">属性名.</param>
    /// <param name="value">属性值文本，例如 "300MiB"、"0"、"yes"、"no".</param>
    /// <param name="error">失败时 mpv 返回的错误名（例如 PropertyFormat、PropertyNotFound）；成功时为 null.</param>
    /// <returns>是否成功.</returns>
    bool TrySetString(string name, string value, out string? error);

    /// <summary>
    /// 按字符串读属性（通过 MPV_FORMAT_NODE 读取并释放节点；避免 GetPropertyString 的堆损坏路径）.
    /// </summary>
    /// <param name="name">属性名.</param>
    /// <param name="value">读到的值.</param>
    /// <returns>是否读到.</returns>
    bool TryGetString(string name, out string value);

    /// <summary>
    /// 按整数读属性（不会分配内存，安全）.
    /// </summary>
    /// <param name="name">属性名.</param>
    /// <param name="value">读到的值.</param>
    /// <returns>是否读到.</returns>
    bool TryGetInt64(string name, out long value);

    /// <summary>
    /// 按浮点读属性（不会分配内存，安全）.
    /// </summary>
    /// <param name="name">属性名.</param>
    /// <param name="value">读到的值.</param>
    /// <returns>是否读到.</returns>
    bool TryGetDouble(string name, out double value);

    /// <summary>
    /// 按布尔读属性.
    /// </summary>
    /// <param name="name">属性名.</param>
    /// <param name="value">读到的值.</param>
    /// <returns>是否读到.</returns>
    bool TryGetFlag(string name, out bool value);

    /// <summary>
    /// 探测一个 node 属性：能读到就返回 true，并给出条目数.
    /// 字段值用 <see cref="TryReadCacheNode"/> 读（见 <see cref="CanReadNodeFields"/>）.
    /// </summary>
    /// <param name="name">属性名.</param>
    /// <param name="entryCount">节点里的条目数.</param>
    /// <returns>是否读得到.</returns>
    bool TryProbeNode(string name, out int entryCount);

    /// <summary>
    /// 直接读 <c>demuxer-cache-state</c> 的节点字段（fw-bytes / file-cache-bytes / bof-cached / eof-cached /
    /// seekable-ranges）—— 与 <c>CacheStateChanged</c> 事件同源，但按需实时读，不依赖事件是否已经到过.
    /// </summary>
    /// <param name="state">读到的字段值.</param>
    /// <returns>是否读到.</returns>
    bool TryReadCacheNode(out MpvNodeCacheState state);
}
