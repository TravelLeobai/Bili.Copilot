// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

namespace BiliCopilot.UI.Services.Live;

/// <summary>
/// 原生（Rust）直播数据处理引擎互操作层。
/// <para>
/// 对应的 Rust 实现在 <c>src/Native/BiliCopilot.Native/src/live.rs</c>，导出：
/// <c>bili_live_parse_batch</c> / <c>bili_live_parse_json</c> / <c>bili_live_abi_version</c>。
/// 一次跨边界调用即可完成多帧切分、Zlib/Deflate 解压、UTF-8 JSON 扫描与字段提取，
/// 全部字符串写入调用方提供的单一 UTF-8 Arena，无中间托管字符串或流分配。
/// </para>
/// </summary>
internal static partial class NativeLiveParser
{
    internal const long ErrNull = -1;
    internal const long ErrCapacity = -2;
    internal const long ErrPanic = -3;
    internal const long ErrDecompress = -4;
    internal const long ErrUnsupportedProto = -5;

    internal const int KindAuthReply = -1;
    internal const int KindHeartbeatReply = -2;
    internal const int KindDanmaku = 0;
    internal const int KindGift = 1;
    internal const int KindSuperChat = 2;
    internal const int KindGuard = 3;
    internal const int KindEnter = 4;
    internal const int KindSystem = 5;

    private const string LibraryName = "bilicopilot_native";
    private const uint ExpectedCoreAbiVersion = 1;

    /// <summary>
    /// 直播引擎 ABI 版本：v2 起 <see cref="LiveParsedMessageNative"/> 末尾多了 <c>Popularity</c>（op=3 心跳回复）。
    /// </summary>
    private const uint ExpectedLiveAbiVersion = 2;
    private const string DisableEnvName = "BILICOPILOT_DISABLE_NATIVE_ACCELERATION";

    private static readonly bool IsAvailable = Probe();

    /// <summary>
    /// Gets 原生直播引擎是否可用.
    /// </summary>
    internal static bool Available => IsAvailable;

    /// <summary>
    /// 批量解析原始数据包（不含 protover=3 Brotli 外壳，Brotli 需先由托管侧池化解压）.
    /// </summary>
    internal static bool TryParseBatch(
        ReadOnlySpan<byte> packetBytes,
        List<LiveInteractionItem> sink,
        out bool sawAuthReply,
        out int popularity,
        out long errorCode,
        bool includeSystem = false)
    {
        sawAuthReply = false;
        popularity = 0;
        errorCode = 0;

        if (!IsAvailable)
        {
            return false;
        }

        if (packetBytes.IsEmpty)
        {
            return true;
        }

        var msgPool = ArrayPool<LiveParsedMessageNative>.Shared;
        var arenaPool = ArrayPool<byte>.Shared;

        var msgCap = Math.Clamp(packetBytes.Length / 64, 64, 4096);
        var arenaCap = Math.Clamp(packetBytes.Length * 4, 16 * 1024, 1024 * 1024);

        var msgs = msgPool.Rent(msgCap);
        var arena = arenaPool.Rent(arenaCap);

        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                long written;
                nuint arenaUsed;
                unsafe
                {
                    fixed (byte* pInput = packetBytes)
                    fixed (LiveParsedMessageNative* pMsgs = msgs)
                    fixed (byte* pArena = arena)
                    {
                        written = NativeParseBatch(
                            pInput,
                            (nuint)packetBytes.Length,
                            pMsgs,
                            (nuint)msgs.Length,
                            pArena,
                            (nuint)arena.Length,
                            out arenaUsed);
                    }
                }

                if (written == ErrCapacity && attempt < 2)
                {
                    var nextMsgLen = Math.Min(msgs.Length * 2, 16384);
                    var nextArenaLen = Math.Min(arena.Length * 2, 4 * 1024 * 1024);
                    msgPool.Return(msgs);
                    arenaPool.Return(arena);
                    msgs = msgPool.Rent(nextMsgLen);
                    arena = arenaPool.Rent(nextArenaLen);
                    continue;
                }

                if (written < 0)
                {
                    errorCode = written;
                    return false;
                }

                var count = (int)Math.Min(written, msgs.Length);
                var arenaSpan = arena.AsSpan(0, (int)Math.Min(arenaUsed, (nuint)arena.Length));
                for (var i = 0; i < count; i++)
                {
                    ref readonly var m = ref msgs[i];
                    if (m.Op == 8 || m.Kind == KindAuthReply)
                    {
                        sawAuthReply = true;
                        continue;
                    }

                    if (m.Op == 3 || m.Kind == KindHeartbeatReply)
                    {
                        popularity = m.Popularity;
                        continue;
                    }

                    if (!includeSystem && m.Kind == KindSystem)
                    {
                        continue;
                    }

                    if (m.Kind is >= KindDanmaku and <= KindSystem)
                    {
                        sink.Add(Materialize(m, arenaSpan));
                    }
                }

                return true;
            }

            errorCode = ErrCapacity;
            return false;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            errorCode = ErrNull;
            return false;
        }
        finally
        {
            msgPool.Return(msgs);
            arenaPool.Return(arena);
        }
    }

    /// <summary>
    /// 零托管对象分配的原生批量解析直通入口（供压测或自定义消费方直接读取结构化切片）.
    /// </summary>
    internal static long TryParseBatchRaw(
        ReadOnlySpan<byte> packetBytes,
        Span<LiveParsedMessageNative> outMessages,
        Span<byte> outArena,
        out int arenaUsed)
    {
        arenaUsed = 0;
        if (!IsAvailable)
        {
            return ErrNull;
        }

        if (packetBytes.IsEmpty)
        {
            return 0;
        }

        try
        {
            unsafe
            {
                fixed (byte* pInput = packetBytes)
                fixed (LiveParsedMessageNative* pMsgs = outMessages)
                fixed (byte* pArena = outArena)
                {
                    var written = NativeParseBatch(
                        pInput,
                        (nuint)packetBytes.Length,
                        pMsgs,
                        (nuint)outMessages.Length,
                        pArena,
                        (nuint)outArena.Length,
                        out var used);
                    arenaUsed = (int)Math.Min(used, (nuint)outArena.Length);
                    return written;
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return ErrNull;
        }
    }

    /// <summary>
    /// 使用原生引擎解析单条 UTF-8 JSON 消息体.
    /// </summary>
    internal static bool TryParseSingleJson(ReadOnlySpan<byte> utf8Json, out LiveInteractionItem? item)
    {
        item = null;
        if (!IsAvailable || utf8Json.IsEmpty)
        {
            return false;
        }

        var arenaPool = ArrayPool<byte>.Shared;
        var arena = arenaPool.Rent(Math.Clamp(utf8Json.Length * 2, 2048, 256 * 1024));
        try
        {
            LiveParsedMessageNative msg = default;
            long rc;
            nuint used;
            unsafe
            {
                fixed (byte* pJson = utf8Json)
                fixed (byte* pArena = arena)
                {
                    rc = NativeParseJson(
                        pJson,
                        (nuint)utf8Json.Length,
                        &msg,
                        pArena,
                        (nuint)arena.Length,
                        out used);
                }
            }

            if (rc < 0)
            {
                return false;
            }

            if (rc == 0 || msg.Kind is < KindDanmaku or > KindSystem)
            {
                item = null;
                return true;
            }

            item = Materialize(msg, arena.AsSpan(0, (int)Math.Min(used, (nuint)arena.Length)));
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
        finally
        {
            arenaPool.Return(arena);
        }
    }

    private static LiveInteractionItem Materialize(LiveParsedMessageNative m, ReadOnlySpan<byte> arena)
    {
        var kind = (LiveInteractionKind)m.Kind;
        var command = kind switch
        {
            LiveInteractionKind.Danmaku => "DANMU_MSG",
            LiveInteractionKind.Gift => "SEND_GIFT",
            LiveInteractionKind.SuperChat => "SUPER_CHAT_MESSAGE",
            LiveInteractionKind.Guard => "GUARD_BUY",
            LiveInteractionKind.Enter => "INTERACT_WORD",
            _ => SliceToString(arena, m.Command),
        };

        return new LiveInteractionItem
        {
            Kind = kind,
            Command = command,
            UserName = SliceToString(arena, m.UserName),
            Avatar = SliceToString(arena, m.Avatar),
            Text = SliceToString(arena, m.Text),
            UserLevel = m.UserLevel,
            MedalLevel = m.MedalLevel,
            MedalName = SliceToString(arena, m.MedalName),
            GiftName = SliceToString(arena, m.GiftName),
            GiftCount = m.GiftCount,
            GiftPrice = m.GiftPrice,
            CoinType = MaterializeCoinType(arena, m.CoinType),
            GuardLevel = m.GuardLevel,
            BackgroundColor = SliceToString(arena, m.BgColor),
            EmoteUrl = SliceToString(arena, m.EmoteUrl),
        };
    }

    private static string MaterializeCoinType(ReadOnlySpan<byte> arena, LiveStrSlice slice)
    {
        if (slice.Length == 0)
        {
            return string.Empty;
        }

        var bytes = arena.Slice((int)slice.Offset, (int)slice.Length);
        if (bytes.SequenceEqual("gold"u8))
        {
            return "gold";
        }

        if (bytes.SequenceEqual("silver"u8))
        {
            return "silver";
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private static string SliceToString(ReadOnlySpan<byte> arena, LiveStrSlice slice)
        => slice.Length == 0 ? string.Empty : Encoding.UTF8.GetString(arena.Slice((int)slice.Offset, (int)slice.Length));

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
            return NativeAbiVersion() == ExpectedCoreAbiVersion && NativeLiveAbiVersion() == ExpectedLiveAbiVersion;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    [LibraryImport(LibraryName, EntryPoint = "bili_native_abi_version")]
    private static partial uint NativeAbiVersion();

    [LibraryImport(LibraryName, EntryPoint = "bili_live_abi_version")]
    private static partial uint NativeLiveAbiVersion();

    [LibraryImport(LibraryName, EntryPoint = "bili_live_parse_batch")]
    private static unsafe partial long NativeParseBatch(
        byte* input,
        nuint inputLength,
        LiveParsedMessageNative* outMsgs,
        nuint outMsgsCapacity,
        byte* outArena,
        nuint outArenaCapacity,
        out nuint outArenaUsed);

    [LibraryImport(LibraryName, EntryPoint = "bili_live_parse_json")]
    private static unsafe partial long NativeParseJson(
        byte* json,
        nuint jsonLength,
        LiveParsedMessageNative* outMsg,
        byte* outArena,
        nuint outArenaCapacity,
        out nuint outArenaUsed);

    [StructLayout(LayoutKind.Sequential)]
    internal struct LiveStrSlice
    {
        public uint Offset;
        public uint Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LiveParsedMessageNative
    {
        public int Kind;
        public int Op;
        public int UserLevel;
        public int MedalLevel;
        public int GiftCount;
        public int GiftPrice;
        public int GuardLevel;
        public int MsgType;
        public LiveStrSlice Command;
        public LiveStrSlice UserName;
        public LiveStrSlice Avatar;
        public LiveStrSlice Text;
        public LiveStrSlice MedalName;
        public LiveStrSlice GiftName;
        public LiveStrSlice CoinType;
        public LiveStrSlice BgColor;
        public LiveStrSlice EmoteUrl;
        public int Popularity;
    }
}
