// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Richasy.BiliKernel.Models.Danmaku;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 原生弹幕 protobuf 解码（对应 Rust <c>danmaku_pb.rs</c> 的 <c>bili_danmaku_pb_count</c> /
/// <c>bili_danmaku_pb_decode</c>）.
/// <para>
/// 输入是分段弹幕接口返回的 <c>DmSegMobileReply</c> 原始字节；两遍调用：先查条数与字符串
/// 缓冲大小，再写出定长 <see cref="DanmakuPbElem"/> 数组与 UTF-8 blob，最后映射成
/// <see cref="DanmakuInformation"/>，交回现有的解析 / Rust 排轨链路.
/// </para>
/// </summary>
internal sealed partial class NativeDanmakuEngine
{
    private static int _protobufNativeUsable = 1;

    /// <summary>
    /// Gets 原生 protobuf 解码器是否可用（DLL 可用且已确认存在新导出）.
    /// </summary>
    internal static bool IsProtobufDecoderUsable
        => IsAvailable && Volatile.Read(ref _protobufNativeUsable) != 0;

    /// <summary>
    /// 用 Rust 解码 <c>DmSegMobileReply</c> 并映射为 <see cref="DanmakuInformation"/> 列表.
    /// 失败（原生不可用 / 负载畸形 / 容量异常 / 旧 DLL 没有该导出）返回 <see langword="false"/>，
    /// 调用方应回退到原有 BiliKernel 路径.
    /// </summary>
    /// <param name="payload">DmSegMobileReply 原始字节.</param>
    /// <param name="result">解码结果；空消息得到空列表.</param>
    /// <returns>是否解码成功.</returns>
    internal static unsafe bool TryDecodeDanmakuProtobuf(
        ReadOnlySpan<byte> payload,
        out List<DanmakuInformation> result)
    {
        result = [];
        if (Volatile.Read(ref _protobufNativeUsable) == 0 || !IsAvailable)
        {
            return false;
        }

        // 空消息（0 字节）在 protobuf 里是合法的空 DmSegMobileReply。
        if (payload.IsEmpty)
        {
            return true;
        }

        try
        {
            fixed (byte* pPayload = payload)
            {
                nuint textBytes = 0;
                var count = NativePbCount(pPayload, (nuint)payload.Length, &textBytes);
                if (count < 0)
                {
                    return false;
                }

                if (count == 0)
                {
                    return true;
                }

                if (count > int.MaxValue || textBytes > int.MaxValue)
                {
                    return false;
                }

                var elems = new DanmakuPbElem[(int)count];
                var blob = textBytes > 0 ? new byte[(int)textBytes] : [];
                fixed (DanmakuPbElem* pElems = elems)
                fixed (byte* pBlob = blob)
                {
                    var decoded = NativePbDecode(
                        pPayload,
                        (nuint)payload.Length,
                        pElems,
                        (nuint)elems.Length,
                        textBytes > 0 ? pBlob : null,
                        textBytes);
                    if (decoded != count)
                    {
                        return false;
                    }
                }

                var list = new List<DanmakuInformation>((int)count);
                for (var i = 0; i < elems.Length; i++)
                {
                    ref readonly var e = ref elems[i];
                    var content = ReadUtf8(blob, e.ContentOff, e.ContentLen);
                    var idStr = ReadUtf8(blob, e.IdStrOff, e.IdStrLen);
                    var id = idStr.Length > 0
                        ? idStr
                        : e.Id.ToString(CultureInfo.InvariantCulture);

                    // DanmakuInformation.StartPosition 的单位是秒（原解析路径用 StartPosition * 1000 得毫秒）.
                    list.Add(new DanmakuInformation(
                        id,
                        content,
                        e.Mode,
                        e.Progress / 1000d,
                        e.Color,
                        e.FontSize));
                }

                result = list;
                return true;
            }
        }
        catch (Exception ex) when (IsNativeLoadException(ex))
        {
            // 旧 DLL 没有这个导出：本进程内不再尝试，直接走托管回退。
            Volatile.Write(ref _protobufNativeUsable, 0);
            return false;
        }
        catch (Exception)
        {
            // 解码失败不是致命：返回 false 让调用方回退到 BiliKernel 路径.
            return false;
        }
    }

    private static string ReadUtf8(byte[] blob, uint offset, uint length)
    {
        if (length == 0)
        {
            return string.Empty;
        }

        // Rust 侧已校验偏移；这里再防一次脏结构导致的越界。
        if (offset > (uint)blob.Length || length > (uint)blob.Length - offset)
        {
            return string.Empty;
        }

        return Encoding.UTF8.GetString(blob, (int)offset, (int)length);
    }

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_pb_count")]
    private static unsafe partial long NativePbCount(byte* input, nuint length, nuint* outTextBytes);

    [LibraryImport(LibraryName, EntryPoint = "bili_danmaku_pb_decode")]
    private static unsafe partial long NativePbDecode(
        byte* input,
        nuint length,
        DanmakuPbElem* elems,
        nuint elemsCap,
        byte* blob,
        nuint blobCap);
}

/// <summary>
/// 原生解码输出条目，与 Rust 侧 <c>DanmakuPbElem</c> 逐字段对应（80 字节，8 字节对齐）.
/// 字符串用 blob 内字节偏移表示.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DanmakuPbElem
{
    public long Id;
    public long Ctime;
    public int Progress;
    public int Mode;
    public int FontSize;
    public uint Color;
    public int Weight;
    public int Pool;
    public int Attr;
    public uint ContentOff;
    public uint ContentLen;
    public uint MidHashOff;
    public uint MidHashLen;
    public uint IdStrOff;
    public uint IdStrLen;
    public uint ActionOff;
    public uint ActionLen;
    private uint _pad;
}
