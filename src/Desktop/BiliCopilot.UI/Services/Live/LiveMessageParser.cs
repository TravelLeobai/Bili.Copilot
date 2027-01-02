// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace BiliCopilot.UI.Services.Live;

/// <summary>
/// 互动消息类型.
/// </summary>
public enum LiveInteractionKind
{
    /// <summary>普通弹幕.</summary>
    Danmaku,

    /// <summary>礼物.</summary>
    Gift,

    /// <summary>醒目留言.</summary>
    SuperChat,

    /// <summary>上舰.</summary>
    Guard,

    /// <summary>进场/关注等互动.</summary>
    Enter,

    /// <summary>系统提示.</summary>
    System,
}

/// <summary>
/// 直播间互动消息.
/// </summary>
public sealed class LiveInteractionItem
{
    public LiveInteractionKind Kind { get; set; }

    public string Command { get; set; } = string.Empty;

    public string UserName { get; set; } = string.Empty;

    public string Avatar { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;

    public int UserLevel { get; set; }

    public int MedalLevel { get; set; }

    public string MedalName { get; set; } = string.Empty;

    public string GiftName { get; set; } = string.Empty;

    public int GiftCount { get; set; }

    public int GiftPrice { get; set; }

    public string CoinType { get; set; } = string.Empty;

    public int GuardLevel { get; set; }

    public string BackgroundColor { get; set; } = string.Empty;

    /// <summary>
    /// 表情弹幕的图片地址（普通弹幕为空）.
    /// </summary>
    public string EmoteUrl { get; set; } = string.Empty;

    /// <summary>
    /// 直播头衔标识（形如 title-233-1，通过 bili-kernel TitleList 映射图标）.
    /// </summary>
    public string UserTitleId { get; set; } = string.Empty;

    /// <summary>
    /// 已解析的直播头衔图标地址.
    /// </summary>
    public string TitleIconUrl { get; set; } = string.Empty;

    /// <summary>
    /// 舰长船锚图标地址（勋章左侧）.
    /// </summary>
    public string MedalGuardIcon { get; set; } = string.Empty;

    /// <summary>
    /// 粉丝勋章渐变起点色（Hex）.
    /// </summary>
    public string MedalColorStart { get; set; } = string.Empty;

    /// <summary>
    /// 粉丝勋章渐变终点色（Hex）.
    /// </summary>
    public string MedalColorEnd { get; set; } = string.Empty;

    /// <summary>
    /// 粉丝勋章文字颜色（Hex）.
    /// </summary>
    public string MedalTextColor { get; set; } = string.Empty;

    /// <summary>
    /// 昵称颜色（装扮 Hex）.
    /// </summary>
    public string NameColor { get; set; } = string.Empty;

    /// <summary>
    /// 是否为房管.
    /// </summary>
    public bool IsAdmin { get; set; }

    /// <summary>
    /// 是否为进房历史弹幕补屏.
    /// </summary>
    public bool IsHistory { get; set; }

    public DateTimeOffset Time { get; set; } = DateTimeOffset.Now;

    /// <summary>
    /// 用于列表展示的主文本.
    /// </summary>
    public string DisplayText => Kind switch
    {
        LiveInteractionKind.Gift => $"{UserName} 投喂 {GiftName} × {GiftCount}",
        LiveInteractionKind.SuperChat => $"{UserName} 发送了 ¥{GiftPrice} 的醒目留言：{Text}",
        LiveInteractionKind.Guard => $"{UserName} 开通了 {GiftName} × {GiftCount}",
        LiveInteractionKind.Enter => Text,
        _ => Text,
    };
}

/// <summary>
/// 直播间消息解析.
/// </summary>
public static class LiveMessageParser
{
    /// <summary>
    /// 表情对象在 info[0] 里的候选下标（实测 12，个别版本 13/11/14）.
    /// 提取成静态字段，避免每条弹幕都分配一个新数组.
    /// </summary>
    private static readonly int[] EmoteIndexProbe = [12, 13, 11, 14];

    private const int PacketHeaderLength = 16;
    private const int OperationHeartbeatReply = 3;
    private const int OperationMessage = 5;
    private const int OperationAuthReply = 8;
    private const int MaxPacketNestDepth = 8;
    private const int MaxPooledDecompressBytes = 16 * 1024 * 1024;

    /// <summary>
    /// 批量解析原始直播数据包（优先走 Rust 原生引擎，Brotli 解压与不可用/溢出回退走池化 C# 实现）.
    /// </summary>
    public static bool TryParsePackets(
        ReadOnlySpan<byte> packetBytes,
        List<LiveInteractionItem> sink,
        out bool sawAuthReply)
        => TryParsePackets(packetBytes, sink, out sawAuthReply, out _);

    /// <summary>
    /// 批量解析原始直播数据包，并带回 op=3 心跳回复里的最新直播间人气值（没有则为 0）.
    /// </summary>
    public static bool TryParsePackets(
        ReadOnlySpan<byte> packetBytes,
        List<LiveInteractionItem> sink,
        out bool sawAuthReply,
        out int popularity)
    {
        sawAuthReply = false;
        popularity = 0;
        if (packetBytes.IsEmpty)
        {
            return true;
        }

        var usedNative = false;
        var offset = 0;
        while (offset + PacketHeaderLength <= packetBytes.Length)
        {
            var packetLength = ReadInt32BigEndian(packetBytes, offset);
            var headerLength = ReadUInt16BigEndian(packetBytes, offset + 4);
            var protoVersion = ReadUInt16BigEndian(packetBytes, offset + 6);
            var operation = ReadInt32BigEndian(packetBytes, offset + 8);
            if (packetLength < PacketHeaderLength
                || headerLength < PacketHeaderLength
                || headerLength > packetLength
                || offset + packetLength > packetBytes.Length)
            {
                break;
            }

            if (operation == OperationMessage && protoVersion == 3)
            {
                var body = packetBytes.Slice(offset + headerLength, packetLength - headerLength);
                offset += packetLength;

                if (TryDecompressBrotliPooled(body, out var rented, out var written))
                {
                    try
                    {
                        if (TryParsePackets(rented.AsSpan(0, written), sink, out var innerAuth, out var innerPopularity))
                        {
                            usedNative = true;
                        }

                        sawAuthReply |= innerAuth;
                        if (innerPopularity > 0)
                        {
                            popularity = innerPopularity;
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }

                continue;
            }

            // 当前帧起若余下全非 Brotli，可直接把整段交由 Rust 一次性批处理（帧切分 + Zlib 解压 + JSON 提取）。
            var remaining = packetBytes[offset..];
            if (!ContainsTopLevelBrotli(remaining))
            {
                if (NativeLiveParser.TryParseBatch(remaining, sink, out var batchAuth, out var batchPopularity, out _, includeSystem: true))
                {
                    sawAuthReply |= batchAuth;
                    if (batchPopularity > 0)
                    {
                        popularity = batchPopularity;
                    }

                    return true;
                }

                ParsePacketsManaged(remaining, sink, out var managedAuth, out var managedPopularity);
                sawAuthReply |= managedAuth;
                if (managedPopularity > 0)
                {
                    popularity = managedPopularity;
                }

                return usedNative;
            }

            // 当前帧非 Brotli 但后面还有 Brotli：只把当前单帧送进原生层，再继续迭代。
            var singleFrame = packetBytes.Slice(offset, packetLength);
            if (NativeLiveParser.TryParseBatch(singleFrame, sink, out var frameAuth, out var framePopularity, out _, includeSystem: true))
            {
                usedNative = true;
                sawAuthReply |= frameAuth;
                if (framePopularity > 0)
                {
                    popularity = framePopularity;
                }
            }
            else
            {
                ParsePacketsManaged(singleFrame, sink, out var managedFrameAuth, out var managedFramePopularity);
                sawAuthReply |= managedFrameAuth;
                if (managedFramePopularity > 0)
                {
                    popularity = managedFramePopularity;
                }
            }

            offset += packetLength;
        }

        return usedNative;
    }

    /// <summary>
    /// 直接从 UTF-8 JSON 字节解析单条互动消息（优先原生引擎，回退零 DOM 的 <see cref="Utf8JsonReader"/>）.
    /// </summary>
    public static LiveInteractionItem? ParseUtf8(ReadOnlySpan<byte> utf8Json)
    {
        if (NativeLiveParser.TryParseSingleJson(utf8Json, out var item))
        {
            return item;
        }

        return ParseUtf8Managed(utf8Json);
    }

    /// <summary>
    /// 迭代式（栈驱动、零 MemoryStream）C# 批解析实现，用于原生层不可用时的安全回退与对拍基准.
    /// </summary>
    internal static void ParsePacketsManaged(
        ReadOnlySpan<byte> packetBytes,
        List<LiveInteractionItem> sink,
        out bool sawAuthReply)
        => ParsePacketsManaged(packetBytes, sink, out sawAuthReply, out _);

    internal static void ParsePacketsManaged(
        ReadOnlySpan<byte> packetBytes,
        List<LiveInteractionItem> sink,
        out bool sawAuthReply,
        out int popularity)
    {
        sawAuthReply = false;
        popularity = 0;
        if (packetBytes.IsEmpty)
        {
            return;
        }

        var stack = new Stack<(byte[]? OwnedBuffer, int Offset, int End, int Depth)>(4);
        stack.Push((null, 0, packetBytes.Length, 0));

        try
        {
            while (stack.Count > 0)
            {
                var (ownedBuffer, offset, end, depth) = stack.Pop();
                try
                {
                    var span = ownedBuffer is null ? packetBytes : ownedBuffer.AsSpan();
                    var returnedOwnershipToStack = false;

                    while (offset + PacketHeaderLength <= end)
                    {
                        var packetLength = ReadInt32BigEndian(span, offset);
                        var headerLength = ReadUInt16BigEndian(span, offset + 4);
                        var protoVersion = ReadUInt16BigEndian(span, offset + 6);
                        var operation = ReadInt32BigEndian(span, offset + 8);
                        if (packetLength < PacketHeaderLength
                            || headerLength < PacketHeaderLength
                            || headerLength > packetLength
                            || offset + packetLength > end)
                        {
                            break;
                        }

                        var body = span.Slice(offset + headerLength, packetLength - headerLength);
                        var nextOffset = offset + packetLength;

                        if (operation == OperationAuthReply)
                        {
                            sawAuthReply = true;
                            offset = nextOffset;
                            continue;
                        }

                        if (operation == OperationHeartbeatReply)
                        {
                            if (body.Length >= 4)
                            {
                                popularity = ReadInt32BigEndian(body, 0);
                            }

                            offset = nextOffset;
                            continue;
                        }

                        if (operation != OperationMessage)
                        {
                            offset = nextOffset;
                            continue;
                        }

                        if (protoVersion is 2 or 3)
                        {
                            if (depth >= MaxPacketNestDepth)
                            {
                                offset = nextOffset;
                                continue;
                            }

                            byte[]? childBuf;
                            int childLen;
                            var ok = protoVersion == 3
                                ? TryDecompressBrotliPooled(body, out childBuf, out childLen)
                                : TryDecompressZlibPooled(body, out childBuf, out childLen);

                            if (ok && childBuf is not null && childLen > 0)
                            {
                                if (nextOffset + PacketHeaderLength <= end)
                                {
                                    stack.Push((ownedBuffer, nextOffset, end, depth));
                                    returnedOwnershipToStack = true;
                                }

                                stack.Push((childBuf, 0, childLen, depth + 1));
                                break;
                            }

                            if (childBuf is not null)
                            {
                                ArrayPool<byte>.Shared.Return(childBuf);
                            }

                            offset = nextOffset;
                            continue;
                        }

                        try
                        {
                            var parsed = ParseUtf8Managed(body);
                            if (parsed is not null)
                            {
                                sink.Add(parsed);
                            }
                        }
                        catch (JsonException)
                        {
                        }

                        offset = nextOffset;
                    }

                    if (returnedOwnershipToStack)
                    {
                        ownedBuffer = null;
                    }
                }
                finally
                {
                    if (ownedBuffer is not null)
                    {
                        ArrayPool<byte>.Shared.Return(ownedBuffer);
                    }
                }
            }
        }
        finally
        {
            while (stack.Count > 0)
            {
                var (leftover, _, _, _) = stack.Pop();
                if (leftover is not null)
                {
                    ArrayPool<byte>.Shared.Return(leftover);
                }
            }
        }
    }

    internal static bool TryDecompressBrotliPooled(ReadOnlySpan<byte> source, out byte[] rentedBuffer, out int totalWritten)
    {
        rentedBuffer = Array.Empty<byte>();
        totalWritten = 0;
        if (source.IsEmpty)
        {
            return false;
        }

        var pool = ArrayPool<byte>.Shared;
        var cap = Math.Clamp(source.Length * 4, 4096, 1024 * 1024);
        var buf = pool.Rent(cap);

        try
        {
            using var decoder = new BrotliDecoder();
            var inputOffset = 0;
            while (true)
            {
                var status = decoder.Decompress(
                    source[inputOffset..],
                    buf.AsSpan(totalWritten),
                    out var bytesConsumed,
                    out var bytesWritten);
                inputOffset += bytesConsumed;
                totalWritten += bytesWritten;

                if (status == OperationStatus.Done)
                {
                    rentedBuffer = buf;
                    return totalWritten > 0;
                }

                if (status == OperationStatus.DestinationTooSmall)
                {
                    if (buf.Length >= MaxPooledDecompressBytes)
                    {
                        pool.Return(buf);
                        totalWritten = 0;
                        return false;
                    }

                    var nextCap = Math.Min(buf.Length * 2, MaxPooledDecompressBytes);
                    var nextBuf = pool.Rent(nextCap);
                    buf.AsSpan(0, totalWritten).CopyTo(nextBuf);
                    pool.Return(buf);
                    buf = nextBuf;
                    continue;
                }

                pool.Return(buf);
                totalWritten = 0;
                return false;
            }
        }
        catch
        {
            pool.Return(buf);
            totalWritten = 0;
            return false;
        }
    }

    internal static bool TryDecompressZlibPooled(ReadOnlySpan<byte> source, out byte[] rentedBuffer, out int totalWritten)
    {
        rentedBuffer = Array.Empty<byte>();
        totalWritten = 0;
        if (source.IsEmpty)
        {
            return false;
        }

        var pool = ArrayPool<byte>.Shared;
        var cap = Math.Clamp(source.Length * 4, 4096, 1024 * 1024);
        var buf = pool.Rent(cap);

        try
        {
            unsafe
            {
                fixed (byte* pSrc = source)
                {
                    using var input = new UnmanagedMemoryStream(pSrc, source.Length);
                    using var zlib = new ZLibStream(input, CompressionMode.Decompress, leaveOpen: true);
                    while (true)
                    {
                        if (totalWritten == buf.Length)
                        {
                            if (buf.Length >= MaxPooledDecompressBytes)
                            {
                                pool.Return(buf);
                                totalWritten = 0;
                                return false;
                            }

                            var nextCap = Math.Min(buf.Length * 2, MaxPooledDecompressBytes);
                            var nextBuf = pool.Rent(nextCap);
                            buf.AsSpan(0, totalWritten).CopyTo(nextBuf);
                            pool.Return(buf);
                            buf = nextBuf;
                        }

                        var read = zlib.Read(buf, totalWritten, buf.Length - totalWritten);
                        if (read <= 0)
                        {
                            break;
                        }

                        totalWritten += read;
                    }
                }
            }

            if (totalWritten == 0)
            {
                pool.Return(buf);
                return false;
            }

            rentedBuffer = buf;
            return true;
        }
        catch
        {
            pool.Return(buf);
            totalWritten = 0;
            return false;
        }
    }

    internal static LiveInteractionItem? ParseUtf8Managed(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.IsEmpty)
        {
            return null;
        }

        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return null;
        }

        string? command = null;
        var infoOffset = -1;
        var dataOffset = -1;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("cmd"u8))
            {
                if (!reader.Read())
                {
                    return null;
                }

                if (reader.TokenType == JsonTokenType.String)
                {
                    command = reader.GetString();
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("info"u8))
            {
                if (!reader.Read())
                {
                    return null;
                }

                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    infoOffset = (int)reader.TokenStartIndex;
                }

                reader.Skip();
            }
            else if (reader.ValueTextEquals("data"u8))
            {
                if (!reader.Read())
                {
                    return null;
                }

                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    dataOffset = (int)reader.TokenStartIndex;
                }

                reader.Skip();
            }
            else
            {
                if (!reader.Read())
                {
                    return null;
                }

                reader.Skip();
            }
        }

        if (string.IsNullOrEmpty(command))
        {
            return null;
        }

        var head = command.AsSpan();
        var colon = head.IndexOf(':');
        if (colon >= 0)
        {
            head = head[..colon];
        }

        if (head.SequenceEqual("DANMU_MSG"))
        {
            return infoOffset >= 0 ? ParseDanmakuReader(utf8Json[infoOffset..]) : null;
        }

        if (head.SequenceEqual("SEND_GIFT"))
        {
            return dataOffset >= 0 ? ParseGiftReader(utf8Json[dataOffset..]) : null;
        }

        if (head.SequenceEqual("SUPER_CHAT_MESSAGE") || head.SequenceEqual("SUPER_CHAT_MESSAGE_JPN"))
        {
            return dataOffset >= 0 ? ParseSuperChatReader(utf8Json[dataOffset..]) : null;
        }

        if (head.SequenceEqual("GUARD_BUY"))
        {
            return dataOffset >= 0 ? ParseGuardReader(utf8Json[dataOffset..]) : null;
        }

        if (head.SequenceEqual("INTERACT_WORD") || head.SequenceEqual("INTERACT_WORD_V2"))
        {
            return dataOffset >= 0 ? ParseInteractReader(utf8Json[dataOffset..]) : null;
        }

        if (head.SequenceEqual("LIVE"))
        {
            return new LiveInteractionItem { Kind = LiveInteractionKind.System, Command = "LIVE" };
        }

        if (head.SequenceEqual("PREPARING"))
        {
            return new LiveInteractionItem { Kind = LiveInteractionKind.System, Command = "PREPARING" };
        }

        if (head.SequenceEqual("ROOM_CHANGE"))
        {
            var title = dataOffset >= 0 ? ReadDataScalarReader(utf8Json[dataOffset..], "title"u8) : string.Empty;
            return new LiveInteractionItem { Kind = LiveInteractionKind.System, Command = "ROOM_CHANGE", Text = title };
        }

        if (head.SequenceEqual("ROOM_REAL_TIME_MESSAGE_UPDATE"))
        {
            var fans = dataOffset >= 0 ? ReadDataScalarReader(utf8Json[dataOffset..], "fans"u8) : string.Empty;
            return new LiveInteractionItem { Kind = LiveInteractionKind.System, Command = "ROOM_REAL_TIME_MESSAGE_UPDATE", Text = fans };
        }

        return null;
    }

    private static string ReadDataScalarReader(ReadOnlySpan<byte> dataObjectJson, ReadOnlySpan<byte> propertyName)
    {
        var reader = new Utf8JsonReader(dataObjectJson, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return string.Empty;
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            var match = reader.ValueTextEquals(propertyName);
            if (!reader.Read())
            {
                return string.Empty;
            }

            if (match)
            {
                return reader.TokenType switch
                {
                    JsonTokenType.String => reader.GetString() ?? string.Empty,
                    JsonTokenType.Number => System.Text.Encoding.UTF8.GetString(reader.ValueSpan),
                    JsonTokenType.True => "true",
                    JsonTokenType.False => "false",
                    _ => string.Empty,
                };
            }

            reader.Skip();
        }

        return string.Empty;
    }

    private static bool ContainsTopLevelBrotli(ReadOnlySpan<byte> data)
    {
        var offset = 0;
        while (offset + PacketHeaderLength <= data.Length)
        {
            var packetLength = ReadInt32BigEndian(data, offset);
            var headerLength = ReadUInt16BigEndian(data, offset + 4);
            var protoVersion = ReadUInt16BigEndian(data, offset + 6);
            var operation = ReadInt32BigEndian(data, offset + 8);
            if (packetLength < PacketHeaderLength
                || headerLength < PacketHeaderLength
                || headerLength > packetLength
                || offset + packetLength > data.Length)
            {
                break;
            }

            if (operation == OperationMessage && protoVersion == 3)
            {
                return true;
            }

            offset += packetLength;
        }

        return false;
    }

    private static int ReadInt32BigEndian(ReadOnlySpan<byte> data, int offset)
        => (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];

    private static int ReadUInt16BigEndian(ReadOnlySpan<byte> data, int offset)
        => (data[offset] << 8) | data[offset + 1];

    /// <summary>
    /// 解析一条消息；不认识的命令返回 null.
    /// </summary>
    public static LiveInteractionItem? Parse(string command, JsonElement root)
    {
        // 直播命令常带后缀（DANMU_MSG:4:0:2:2:2:0），只比较冒号前那段。
        // 原来用 Split(':')[0]，每条消息要分配一个 string[] 加一个子串；
        // 改成分发前先切一个只读视图，两个分配都省掉。
        var head = command.AsSpan();
        var colon = head.IndexOf(':');
        if (colon >= 0)
        {
            head = head[..colon];
        }

        if (head.SequenceEqual("DANMU_MSG"))
        {
            return ParseDanmaku(root);
        }

        if (head.SequenceEqual("SEND_GIFT"))
        {
            return ParseGift(root);
        }

        if (head.SequenceEqual("SUPER_CHAT_MESSAGE") || head.SequenceEqual("SUPER_CHAT_MESSAGE_JPN"))
        {
            return ParseSuperChat(root);
        }

        if (head.SequenceEqual("GUARD_BUY"))
        {
            return ParseGuard(root);
        }

        if (head.SequenceEqual("INTERACT_WORD") || head.SequenceEqual("INTERACT_WORD_V2"))
        {
            return ParseInteract(root);
        }

        if (head.SequenceEqual("LIVE"))
        {
            return new LiveInteractionItem { Kind = LiveInteractionKind.System, Command = "LIVE" };
        }

        if (head.SequenceEqual("PREPARING"))
        {
            return new LiveInteractionItem { Kind = LiveInteractionKind.System, Command = "PREPARING" };
        }

        if (head.SequenceEqual("ROOM_CHANGE"))
        {
            var title = ReadDataScalar(root, "title");
            return new LiveInteractionItem { Kind = LiveInteractionKind.System, Command = "ROOM_CHANGE", Text = title };
        }

        if (head.SequenceEqual("ROOM_REAL_TIME_MESSAGE_UPDATE"))
        {
            var fans = ReadDataScalar(root, "fans");
            return new LiveInteractionItem { Kind = LiveInteractionKind.System, Command = "ROOM_REAL_TIME_MESSAGE_UPDATE", Text = fans };
        }

        return null;
    }

    private static string ReadDataScalar(JsonElement root, string name)
    {
        if (!root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty(name, out var val))
        {
            return string.Empty;
        }

        return val.ValueKind switch
        {
            JsonValueKind.String => val.GetString() ?? string.Empty,
            JsonValueKind.Number => val.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => string.Empty,
        };
    }

    private static LiveInteractionItem? ParseDanmaku(JsonElement root)
    {
        if (!root.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Array || info.GetArrayLength() < 3)
        {
            return null;
        }

        var item = new LiveInteractionItem
        {
            Kind = LiveInteractionKind.Danmaku,
            Command = "DANMU_MSG",
            Text = info[1].GetString() ?? string.Empty,
        };

        if (info[2].ValueKind == JsonValueKind.Array && info[2].GetArrayLength() > 1)
        {
            item.UserName = info[2][1].GetString() ?? string.Empty;
        }

        // info[0] 是用户信息数组，头像和表情都要从它上面读；提成局部变量，
        // 少几次「从数组头重走一遍元数据」的定位（每条弹幕都走这条路）.
        var userInfo = info[0];

        // info[0][15] 是用户信息对象，弹幕列表的头像就靠它（uinfo.base.face，老协议在 uinfo.face）.
        if (userInfo.ValueKind == JsonValueKind.Array
            && userInfo.GetArrayLength() > 15
            && userInfo[15].ValueKind == JsonValueKind.Object
            && userInfo[15].TryGetProperty("user", out var danmakuUser))
        {
            if (danmakuUser.TryGetProperty("base", out var danmakuBase))
            {
                item.Avatar = ReadString(danmakuBase, "face");
            }

            if (string.IsNullOrEmpty(item.Avatar))
            {
                item.Avatar = ReadString(danmakuUser, "face");
            }
        }

        // info[3] = 粉丝勋章 [等级, 名称, 主播名, roomid, 颜色...]
        if (info.GetArrayLength() > 3 && info[3].ValueKind == JsonValueKind.Array && info[3].GetArrayLength() > 1)
        {
            item.MedalLevel = info[3][0].ValueKind == JsonValueKind.Number ? info[3][0].GetInt32() : 0;
            item.MedalName = info[3][1].ValueKind == JsonValueKind.String ? info[3][1].GetString() ?? string.Empty : string.Empty;
        }

        // 表情弹幕：实测表情对象挂在 info[0][12]（个别版本在 13），
        // 里面有 emoticon_unique 和 url，列表按这个 url 画图.
        if (userInfo.ValueKind == JsonValueKind.Array)
        {
            foreach (var index in EmoteIndexProbe)
            {
                if (userInfo.GetArrayLength() <= index || userInfo[index].ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var emoteNode = userInfo[index];
                var unique = ReadString(emoteNode, "emoticon_unique");
                if (string.IsNullOrEmpty(unique))
                {
                    continue;
                }

                var emoteUrl = ReadString(emoteNode, "url");
                if (string.IsNullOrEmpty(emoteUrl))
                {
                    continue;
                }

                // 接口给的是 http，WinUI 加载会被拦，统一换成 https.
                item.EmoteUrl = NormalizeEmoteUrl(emoteUrl);
                break;
            }

            // 混排表情（普通文字 + [doge] / 装扮表情 / 直播间表情）在 info[0][15].extra JSON 的 emots 字段里。
            if (userInfo.GetArrayLength() > 15 && userInfo[15].ValueKind == JsonValueKind.Object)
            {
                var extraJson = ReadString(userInfo[15], "extra");
                if (!string.IsNullOrEmpty(extraJson))
                {
                    RegisterExtraEmots(extraJson);
                }
            }
        }

        // info[4] = 用户等级 [等级, ...]
        if (info.GetArrayLength() > 4 && info[4].ValueKind == JsonValueKind.Array && info[4].GetArrayLength() > 0 && info[4][0].ValueKind == JsonValueKind.Number)
        {
            item.UserLevel = info[4][0].GetInt32();
        }

        return item;
    }

    private static LiveInteractionItem? ParseGift(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data))
        {
            return null;
        }

        var item = new LiveInteractionItem
        {
            Kind = LiveInteractionKind.Gift,
            Command = "SEND_GIFT",
            UserName = ReadString(data, "uname"),
            GiftName = ReadString(data, "giftName"),
            GiftCount = ReadInt(data, "num"),
            GiftPrice = ReadInt(data, "price"),
            CoinType = ReadString(data, "coin_type"),
            Avatar = ReadString(data, "face"),
        };

        if (data.TryGetProperty("medal_info", out var medal))
        {
            item.MedalLevel = ReadInt(medal, "medal_level");
            item.MedalName = ReadString(medal, "medal_name");
        }

        return item;
    }

    private static LiveInteractionItem? ParseSuperChat(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data))
        {
            return null;
        }

        var item = new LiveInteractionItem
        {
            Kind = LiveInteractionKind.SuperChat,
            Command = "SUPER_CHAT_MESSAGE",
            Text = ReadString(data, "message"),
            GiftPrice = ReadInt(data, "price"),
            BackgroundColor = ReadString(data, "background_color"),
        };

        if (data.TryGetProperty("user_info", out var user))
        {
            item.UserName = ReadString(user, "uname");
            item.Avatar = ReadString(user, "face");
        }

        if (data.TryGetProperty("medal_info", out var medal))
        {
            item.MedalLevel = ReadInt(medal, "medal_level");
            item.MedalName = ReadString(medal, "medal_name");
        }

        return item;
    }

    private static LiveInteractionItem? ParseGuard(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data))
        {
            return null;
        }

        return new LiveInteractionItem
        {
            Kind = LiveInteractionKind.Guard,
            Command = "GUARD_BUY",
            UserName = ReadString(data, "uname"),
            GiftName = ReadString(data, "gift_name"),
            GiftCount = ReadInt(data, "num"),
            GiftPrice = ReadInt(data, "price"),
            GuardLevel = ReadInt(data, "guard_level"),
        };
    }

    private static LiveInteractionItem? ParseInteract(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data))
        {
            return null;
        }

        var item = new LiveInteractionItem
        {
            Kind = LiveInteractionKind.Enter,
            Command = "INTERACT_WORD",
        };

        if (data.TryGetProperty("uinfo", out var uinfo) && uinfo.TryGetProperty("base", out var baseInfo))
        {
            item.UserName = ReadString(baseInfo, "name");
            item.Avatar = ReadString(baseInfo, "face");
        }

        // V2 把用户信息塞进 pb（protobuf base64），JSON 里没有名字.
        if (string.IsNullOrEmpty(item.UserName)
            && data.TryGetProperty("pb", out var pbNode)
            && pbNode.ValueKind == JsonValueKind.String)
        {
            ApplyInteractProtobuf(pbNode.GetString() ?? string.Empty, item);
        }

        if (string.IsNullOrEmpty(item.UserName))
        {
            item.UserName = ReadString(data, "uname");
        }

        var msgType = ReadInt(data, "msg_type");
        item.Text = FormatInteractText(item.UserName, msgType);

        return item;
    }

    private static string NormalizeEmoteUrl(string emoteUrl)
        => emoteUrl.StartsWith("//", StringComparison.Ordinal)
            ? "https:" + emoteUrl
            : emoteUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                ? "https://" + emoteUrl["http://".Length..]
                : emoteUrl;

    /// <summary>
    /// 从 DANMU_MSG 的 info[0][15].extra JSON 中提取 emots 字典，注册混排表情（B站/装扮/直播间专属）到统一表情目录。
    /// </summary>
    private static void RegisterExtraEmots(string extraJson)
    {
        if (!extraJson.Contains("\"emots\"", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(extraJson);
            if (!doc.RootElement.TryGetProperty("emots", out var emots) || emots.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var prop in emots.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var url = ReadString(prop.Value, "url");
                if (string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                var width = prop.Value.TryGetProperty("width", out var wNode) && wNode.ValueKind == JsonValueKind.Number
                    ? wNode.GetInt32()
                    : 20;
                var size = width >= 36 ? 2 : 1;
                BiliCopilot.UI.Services.Danmaku.DanmakuEmoteCatalog.Register(prop.Name, NormalizeEmoteUrl(url), size);
            }
        }
        catch
        {
            // extra 结构异常时忽略，不影响主弹幕文本解析。
        }
    }

    private static void ApplyInteractProtobuf(string pbBase64, LiveInteractionItem item)
    {
        foreach (var text in LiveProtobufHelper.ExtractStrings(pbBase64))
        {
            if (text.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(item.Avatar))
                {
                    item.Avatar = text;
                }

                continue;
            }

            if (string.IsNullOrEmpty(item.UserName) && !text.Contains('/') && text.Length <= 40)
            {
                item.UserName = text;
            }
        }
    }

    private static string FormatInteractText(string userName, int msgType)
        => msgType switch
        {
            1 => $"{userName} 进入了直播间",
            2 => $"{userName} 关注了主播",
            3 => $"{userName} 分享了直播间",
            4 => $"{userName} 特别关注了主播",
            5 => $"{userName} 和主播互粉了",
            _ => $"{userName} 进入了直播间",
        };

    private static LiveInteractionItem? ParseDanmakuReader(ReadOnlySpan<byte> infoSlice)
    {
        var reader = new Utf8JsonReader(infoSlice);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
        {
            return null;
        }

        var item = new LiveInteractionItem
        {
            Kind = LiveInteractionKind.Danmaku,
            Command = "DANMU_MSG",
        };

        var idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            switch (idx)
            {
                case 0:
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        ReadDanmakuUserInfoReader(ref reader, item);
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;
                case 1:
                    item.Text = reader.TokenType == JsonTokenType.String ? reader.GetString() ?? string.Empty : string.Empty;
                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    {
                        reader.Skip();
                    }

                    break;
                case 2:
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        var subIdx = 0;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (subIdx == 1 && reader.TokenType == JsonTokenType.String)
                            {
                                item.UserName = reader.GetString() ?? string.Empty;
                            }
                            else
                            {
                                reader.Skip();
                            }

                            subIdx++;
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;
                case 3:
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        var subIdx = 0;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (subIdx == 0 && reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var lvl))
                            {
                                item.MedalLevel = lvl;
                            }
                            else if (subIdx == 1 && reader.TokenType == JsonTokenType.String)
                            {
                                item.MedalName = reader.GetString() ?? string.Empty;
                            }
                            else
                            {
                                reader.Skip();
                            }

                            subIdx++;
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;
                case 4:
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        var subIdx = 0;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (subIdx == 0 && reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var ulvl))
                            {
                                item.UserLevel = ulvl;
                            }
                            else
                            {
                                reader.Skip();
                            }

                            subIdx++;
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;
                default:
                    reader.Skip();
                    break;
            }

            idx++;
        }

        return idx < 3 ? null : item;
    }

    private static void ReadDanmakuUserInfoReader(ref Utf8JsonReader reader, LiveInteractionItem item)
    {
        string? emote11 = null;
        string? emote12 = null;
        string? emote13 = null;
        string? emote14 = null;

        var idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (idx is >= 11 and <= 14 && reader.TokenType == JsonTokenType.StartObject)
            {
                var url = ReadEmoteObjectUrl(ref reader);
                switch (idx)
                {
                    case 11:
                        emote11 = url;
                        break;
                    case 12:
                        emote12 = url;
                        break;
                    case 13:
                        emote13 = url;
                        break;
                    case 14:
                        emote14 = url;
                        break;
                }
            }
            else if (idx == 15 && reader.TokenType == JsonTokenType.StartObject)
            {
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName)
                    {
                        continue;
                    }

                    if (reader.ValueTextEquals("user"u8))
                    {
                        if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                        {
                            ReadDanmakuUserFace(ref reader, item);
                        }
                        else
                        {
                            reader.Skip();
                        }
                    }
                    else if (reader.ValueTextEquals("extra"u8))
                    {
                        if (reader.Read() && reader.TokenType == JsonTokenType.String)
                        {
                            var extraJson = reader.GetString();
                            if (!string.IsNullOrEmpty(extraJson))
                            {
                                RegisterExtraEmots(extraJson);
                            }
                        }
                        else
                        {
                            reader.Skip();
                        }
                    }
                    else
                    {
                        reader.Read();
                        reader.Skip();
                    }
                }
            }
            else
            {
                reader.Skip();
            }

            idx++;
        }

        var chosen = emote12 ?? emote13 ?? emote11 ?? emote14;
        if (!string.IsNullOrEmpty(chosen))
        {
            item.EmoteUrl = NormalizeEmoteUrl(chosen);
        }
    }

    private static string? ReadEmoteObjectUrl(ref Utf8JsonReader reader)
    {
        var hasUnique = false;
        string? url = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("emoticon_unique"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.String)
                {
                    hasUnique = !string.IsNullOrEmpty(reader.GetString());
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("url"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.String)
                {
                    var u = reader.GetString();
                    if (!string.IsNullOrEmpty(u))
                    {
                        url = u;
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        return hasUnique ? url : null;
    }

    private static void ReadDanmakuUserFace(ref Utf8JsonReader reader, LiveInteractionItem item)
    {
        var baseFace = string.Empty;
        var directFace = string.Empty;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("base"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName)
                        {
                            continue;
                        }

                        if (reader.ValueTextEquals("face"u8))
                        {
                            baseFace = ReadReaderString(ref reader);
                        }
                        else
                        {
                            reader.Read();
                            reader.Skip();
                        }
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("face"u8))
            {
                directFace = ReadReaderString(ref reader);
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        item.Avatar = !string.IsNullOrEmpty(baseFace) ? baseFace : directFace;
    }

    private static LiveInteractionItem? ParseGiftReader(ReadOnlySpan<byte> dataSlice)
    {
        var reader = new Utf8JsonReader(dataSlice);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return null;
        }

        var item = new LiveInteractionItem
        {
            Kind = LiveInteractionKind.Gift,
            Command = "SEND_GIFT",
        };

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("uname"u8))
            {
                item.UserName = ReadReaderString(ref reader);
            }
            else if (reader.ValueTextEquals("giftName"u8))
            {
                item.GiftName = ReadReaderString(ref reader);
            }
            else if (reader.ValueTextEquals("num"u8))
            {
                item.GiftCount = ReadReaderInt(ref reader);
            }
            else if (reader.ValueTextEquals("price"u8))
            {
                item.GiftPrice = ReadReaderInt(ref reader);
            }
            else if (reader.ValueTextEquals("coin_type"u8))
            {
                item.CoinType = ReadReaderString(ref reader);
            }
            else if (reader.ValueTextEquals("face"u8))
            {
                item.Avatar = ReadReaderString(ref reader);
            }
            else if (reader.ValueTextEquals("medal_info"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                {
                    ReadMedalInfoReader(ref reader, item);
                }
                else
                {
                    reader.Skip();
                }
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        return item;
    }

    private static LiveInteractionItem? ParseSuperChatReader(ReadOnlySpan<byte> dataSlice)
    {
        var reader = new Utf8JsonReader(dataSlice);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return null;
        }

        var item = new LiveInteractionItem
        {
            Kind = LiveInteractionKind.SuperChat,
            Command = "SUPER_CHAT_MESSAGE",
        };

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("message"u8))
            {
                item.Text = ReadReaderString(ref reader);
            }
            else if (reader.ValueTextEquals("price"u8))
            {
                item.GiftPrice = ReadReaderInt(ref reader);
            }
            else if (reader.ValueTextEquals("background_color"u8))
            {
                item.BackgroundColor = ReadReaderString(ref reader);
            }
            else if (reader.ValueTextEquals("user_info"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName)
                        {
                            continue;
                        }

                        if (reader.ValueTextEquals("uname"u8))
                        {
                            item.UserName = ReadReaderString(ref reader);
                        }
                        else if (reader.ValueTextEquals("face"u8))
                        {
                            item.Avatar = ReadReaderString(ref reader);
                        }
                        else
                        {
                            reader.Read();
                            reader.Skip();
                        }
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("medal_info"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                {
                    ReadMedalInfoReader(ref reader, item);
                }
                else
                {
                    reader.Skip();
                }
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        return item;
    }

    private static LiveInteractionItem? ParseGuardReader(ReadOnlySpan<byte> dataSlice)
    {
        var reader = new Utf8JsonReader(dataSlice);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return null;
        }

        var item = new LiveInteractionItem
        {
            Kind = LiveInteractionKind.Guard,
            Command = "GUARD_BUY",
        };

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("uname"u8))
            {
                item.UserName = ReadReaderString(ref reader);
            }
            else if (reader.ValueTextEquals("gift_name"u8))
            {
                item.GiftName = ReadReaderString(ref reader);
            }
            else if (reader.ValueTextEquals("num"u8))
            {
                item.GiftCount = ReadReaderInt(ref reader);
            }
            else if (reader.ValueTextEquals("price"u8))
            {
                item.GiftPrice = ReadReaderInt(ref reader);
            }
            else if (reader.ValueTextEquals("guard_level"u8))
            {
                item.GuardLevel = ReadReaderInt(ref reader);
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        return item;
    }

    private static LiveInteractionItem? ParseInteractReader(ReadOnlySpan<byte> dataSlice)
    {
        var reader = new Utf8JsonReader(dataSlice);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return null;
        }

        var item = new LiveInteractionItem
        {
            Kind = LiveInteractionKind.Enter,
            Command = "INTERACT_WORD",
        };
        var pb = string.Empty;
        var unameFallback = string.Empty;
        var msgType = 0;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("uinfo"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName)
                        {
                            continue;
                        }

                        if (reader.ValueTextEquals("base"u8))
                        {
                            if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                            {
                                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                                {
                                    if (reader.TokenType != JsonTokenType.PropertyName)
                                    {
                                        continue;
                                    }

                                    if (reader.ValueTextEquals("name"u8))
                                    {
                                        item.UserName = ReadReaderString(ref reader);
                                    }
                                    else if (reader.ValueTextEquals("face"u8))
                                    {
                                        item.Avatar = ReadReaderString(ref reader);
                                    }
                                    else
                                    {
                                        reader.Read();
                                        reader.Skip();
                                    }
                                }
                            }
                            else
                            {
                                reader.Skip();
                            }
                        }
                        else
                        {
                            reader.Read();
                            reader.Skip();
                        }
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("pb"u8))
            {
                pb = ReadReaderString(ref reader);
            }
            else if (reader.ValueTextEquals("uname"u8))
            {
                unameFallback = ReadReaderString(ref reader);
            }
            else if (reader.ValueTextEquals("msg_type"u8))
            {
                msgType = ReadReaderInt(ref reader);
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        if (string.IsNullOrEmpty(item.UserName) && !string.IsNullOrEmpty(pb))
        {
            ApplyInteractProtobuf(pb, item);
        }

        if (string.IsNullOrEmpty(item.UserName))
        {
            item.UserName = unameFallback;
        }

        item.Text = FormatInteractText(item.UserName, msgType);
        return item;
    }

    private static void ReadMedalInfoReader(ref Utf8JsonReader reader, LiveInteractionItem item)
    {
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("medal_level"u8))
            {
                item.MedalLevel = ReadReaderInt(ref reader);
            }
            else if (reader.ValueTextEquals("medal_name"u8))
            {
                item.MedalName = ReadReaderString(ref reader);
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }
    }

    private static string ReadReaderString(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return string.Empty;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString() ?? string.Empty;
        }

        reader.Skip();
        return string.Empty;
    }

    private static int ReadReaderInt(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return 0;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var value))
        {
            return value;
        }

        reader.Skip();
        return 0;
    }

    private static string ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() ?? string.Empty : string.Empty;

    private static int ReadInt(JsonElement element, string name)
        => element.TryGetProperty(name, out var node) && node.TryGetInt32(out var value) ? value : 0;
}