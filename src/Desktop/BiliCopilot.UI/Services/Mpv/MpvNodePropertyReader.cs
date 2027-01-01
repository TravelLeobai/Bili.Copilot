// Copyright (c) Bili Copilot. All rights reserved.

using System.Runtime.InteropServices;
using Richasy.MpvKernel;

namespace BiliCopilot.UI.Services.Mpv;

/// <summary>
/// 读 <c>mpv_node</c> 属性的本地封装（t131 候选：把「node 字段读不出来」这个受限点拿回来）.
/// <para>
/// 背景：Richasy.MpvKernel 0.0.2-preview2 的 <c>MpvNative</c> 有 <c>GetProperty(..., MpvFormat.Node, out MpvNode)</c>，
/// 但整个包没有导出 <c>mpv_free_node_contents</c> —— 而 mpv 要求用 <c>MPV_FORMAT_NODE</c> 读到的节点在读完必须
/// 调它释放（mpv/client.h 原文）。不调的话每次读 node 都会漏掉 mpv 堆上的那棵节点树（键名字符串、节点数组）.
/// 项目里此前因此把 <c>CanReadNodeFields</c> 标成 false、明细去等 <c>CacheStateChanged</c> 事件.
/// </para>
/// <para>
/// 这里只用一条自己的 <c>[LibraryImport]</c> 补上 <c>mpv_free_node_contents</c>；
/// 其余（<c>MpvNative.GetProperty</c>、<c>MpvNode</c> / <c>MpvNodeList</c> 的公开字段与 <c>ToDictionary</c>）
/// 沿用包的公开面 —— 不改 NuGet 包、不碰现有播放链路，只有显式调用它的地方才走这里.
/// </para>
/// </summary>
internal static partial class MpvNodePropertyReader
{
    private const string LibraryName = "mpv";

    /// <summary>
    /// 读一个 node 属性，返回其 map 字段（键 → 节点值）；读完立刻释放 mpv 分配的节点内容.
    /// </summary>
    /// <param name="handle">mpv 客户端句柄（来自 <c>MpvClient.Handle</c>）.</param>
    /// <param name="name">属性名.</param>
    /// <param name="fields">读取到的字段表；读不到/不是 map 时为 null.</param>
    /// <returns>是否读到.</returns>
    public static bool TryReadMap(MpvInteropHandle handle, string name, out Dictionary<string, MpvNode>? fields)
    {
        fields = null;
        if (!handle)
        {
            return false;
        }

        MpvNode node = default;
        try
        {
            if (MpvNative.GetProperty(handle, name, MpvFormat.Node, out node) != MpvError.Success)
            {
                return false;
            }

            if (node.Format != MpvFormat.NodeMap)
            {
                return false;
            }

            fields = MpvNodeList.ToDictionary(node.RemoteNodeListValue);
            return fields is not null;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (node.Format != MpvFormat.None)
            {
                FreeNodeContents(node);
            }
        }
    }

    /// <summary>
    /// 读一个字符串属性（MPV_FORMAT_NODE，读完释放节点内容）.
    /// </summary>
    /// <param name="handle">mpv 客户端句柄.</param>
    /// <param name="name">属性名.</param>
    /// <param name="value">读到的字符串.</param>
    /// <returns>是否读到.</returns>
    public static bool TryReadString(MpvInteropHandle handle, string name, out string? value)
    {
        value = null;
        if (!handle)
        {
            return false;
        }

        MpvNode node = default;
        try
        {
            if (MpvNative.GetProperty(handle, name, MpvFormat.Node, out node) != MpvError.Success
                || node.Format != MpvFormat.String)
            {
                return false;
            }

            value = node.StringValue;
            return value is not null;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (node.Format != MpvFormat.None)
            {
                FreeNodeContents(node);
            }
        }
    }

    /// <summary>
    /// 读 <c>demuxer-cache-state</c> 的字段（fw-bytes / file-cache-bytes / bof-cached / eof-cached / seekable-ranges）.
    /// 与 <c>MpvClient.CacheStateChanged</c> 事件同源数据，但按需实时读，不依赖事件是否已经到过.
    /// </summary>
    /// <param name="handle">mpv 客户端句柄.</param>
    /// <param name="state">读到的字段值.</param>
    /// <returns>是否读到.</returns>
    public static bool TryReadDemuxerCacheState(MpvInteropHandle handle, out MpvNodeCacheState state)
    {
        state = default;
        if (!TryReadMap(handle, MpvCachePropertyNames.DemuxerCacheState, out var fields) || fields is null)
        {
            return false;
        }

        var ranges = new List<MpvSeekableRangeSnapshot>();
        if (fields.TryGetValue("seekable-ranges", out var rangeNode)
            && rangeNode.Format == MpvFormat.NodeArray)
        {
            var entries = MpvNodeList.ToMpvNodeArray(rangeNode.RemoteNodeListValue);
            foreach (var entry in entries)
            {
                var pair = MpvNodeList.ToDictionary(entry.RemoteNodeListValue);
                if (pair is not null
                    && pair.TryGetValue("start", out var start)
                    && pair.TryGetValue("end", out var end))
                {
                    ranges.Add(new MpvSeekableRangeSnapshot(start.DoubleValue, end.DoubleValue));
                }
            }
        }

        state = new MpvNodeCacheState(
            fields.TryGetValue("fw-bytes", out var fw) ? fw.IntegerValue : 0L,
            fields.TryGetValue("file-cache-bytes", out var fileCache) ? fileCache.IntegerValue : 0L,
            fields.TryGetValue("bof-cached", out var bof) && bof.Flag != 0,
            fields.TryGetValue("eof-cached", out var eof) && eof.Flag != 0,
            ranges);
        return true;
    }

    /// <summary>
    /// 释放 <c>mpv_get_property(..., MPV_FORMAT_NODE)</c> 返回的节点内容.
    /// </summary>
    /// <param name="node">读到的节点（按值传入，内部复制一份再取地址，交给 mpv 释放其分配的内存）.</param>
    internal static unsafe void FreeNodeContents(MpvNode node)
    {
        // node 是形参（栈上的局部副本），直接取地址传给 mpv 释放它分配的那棵树.
        try
        {
            NativeFreeNodeContents(&node);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    [LibraryImport(LibraryName, EntryPoint = "mpv_free_node_contents")]
    private static unsafe partial void NativeFreeNodeContents(MpvNode* node);
}
