// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 原生（Rust）零拷贝 JSON 扫描引擎互操作层。
/// <para>
/// 对应 Rust 实现在 <c>src/Native/BiliCopilot.Native/src/json_fast.rs</c>，导出
/// <c>bili_json_abi_version</c> / <c>bili_json_tokenize</c> / <c>bili_json_extract_comment_levels</c>：
/// token 只记录输入内的字节区间，评论页一次扫描直接给出 <c>rpid -> current_level</c>，
/// 不建 <c>JsonDocument</c> DOM。原生层不可用或返回非法 JSON 时调用方退回 System.Text.Json。
/// </para>
/// </summary>
internal static partial class NativeJsonScanner
{
    private const string LibraryName = "bilicopilot_native";
    private const uint ExpectedAbiVersion = 1;
    private const string DisableEnvName = "BILICOPILOT_DISABLE_NATIVE_ACCELERATION";

    private const long ErrNull = -1;
    private const long ErrCapacity = -2;
    private const long ErrPanic = -3;
    private const long ErrFormat = -4;

    private static readonly bool IsAvailable = Probe();

    internal static bool Available => IsAvailable;

    /// <summary>
    /// 从评论接口原始 JSON 里提取顶层 <c>data.replies[]</c> 的 rpid → 等级映射.
    /// 返回值：true 表示原生解析成功（<paramref name="sink"/> 已写入或为空）；
    /// false 表示原生不可用 / JSON 非法 / 容量异常，调用方应回退托管解析.
    /// </summary>
    internal static bool TryExtractCommentLevels(ReadOnlySpan<byte> utf8Json, Dictionary<string, int> sink)
    {
        if (!IsAvailable || utf8Json.IsEmpty)
        {
            return false;
        }

        var entryPool = ArrayPool<JsonCommentLevelNative>.Shared;
        var arenaPool = ArrayPool<byte>.Shared;
        var entryCap = Math.Clamp(utf8Json.Length / 256, 16, 256);
        var arenaCap = Math.Clamp(utf8Json.Length, 1024, 64 * 1024);
        var entries = entryPool.Rent(entryCap);
        var arena = arenaPool.Rent(arenaCap);

        try
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                long written;
                nuint arenaUsed;
                unsafe
                {
                    fixed (byte* pInput = utf8Json)
                    fixed (JsonCommentLevelNative* pEntries = entries)
                    fixed (byte* pArena = arena)
                    {
                        written = NativeExtractCommentLevels(
                            pInput,
                            (nuint)utf8Json.Length,
                            pEntries,
                            (nuint)entries.Length,
                            pArena,
                            (nuint)arena.Length,
                            out arenaUsed);
                    }
                }

                if (written == ErrCapacity && attempt < 3)
                {
                    entryPool.Return(entries);
                    arenaPool.Return(arena);
                    entries = entryPool.Rent(Math.Min(entries.Length * 2, 16384));
                    arena = arenaPool.Rent(Math.Min(arena.Length * 2, 1024 * 1024));
                    continue;
                }

                if (written < 0)
                {
                    return false;
                }

                var count = (int)Math.Min(written, entries.Length);
                var used = (int)Math.Min(arenaUsed, (nuint)arena.Length);
                var arenaSpan = arena.AsSpan(0, used);
                for (var i = 0; i < count; i++)
                {
                    ref readonly var e = ref entries[i];
                    var start = (int)e.Rpid.Offset;
                    var length = (int)e.Rpid.Length;
                    if (length <= 0 || start < 0 || start + length > arenaSpan.Length)
                    {
                        continue;
                    }

                    var rpid = Encoding.UTF8.GetString(arenaSpan.Slice(start, length));
                    sink[rpid] = e.Level;
                }

                return true;
            }

            return false;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
        finally
        {
            entryPool.Return(entries);
            arenaPool.Return(arena);
        }
    }

    /// <summary>
    /// 只计数不写出的零拷贝 JSON token 扫描（验证 JSON 是否合法，同时得到 token 总数）.
    /// 返回 token 数；-1 表示原生不可用，其它负数见 Rust 侧错误码.
    /// </summary>
    internal static long CountTokens(ReadOnlySpan<byte> utf8Json)
    {
        if (!IsAvailable || utf8Json.IsEmpty)
        {
            return ErrNull;
        }

        try
        {
            unsafe
            {
                fixed (byte* pInput = utf8Json)
                {
                    return NativeTokenize(pInput, (nuint)utf8Json.Length, null, 0);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return ErrNull;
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
            return NativeJsonAbiVersion() == ExpectedAbiVersion;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    [LibraryImport(LibraryName, EntryPoint = "bili_json_abi_version")]
    private static partial uint NativeJsonAbiVersion();

    [LibraryImport(LibraryName, EntryPoint = "bili_json_tokenize")]
    private static unsafe partial long NativeTokenize(
        byte* input,
        nuint inputLength,
        JsonTokenNative* outTokens,
        nuint outTokensCapacity);

    [LibraryImport(LibraryName, EntryPoint = "bili_json_extract_comment_levels")]
    private static unsafe partial long NativeExtractCommentLevels(
        byte* input,
        nuint inputLength,
        JsonCommentLevelNative* outEntries,
        nuint outEntriesCapacity,
        byte* outArena,
        nuint outArenaCapacity,
        out nuint outArenaUsed);

    [StructLayout(LayoutKind.Sequential)]
    internal struct JsonStrNative
    {
        public uint Offset;
        public uint Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JsonTokenNative
    {
        public uint Kind;
        public uint Flags;
        public ulong Offset;
        public ulong Length;
        public uint Depth;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JsonCommentLevelNative
    {
        public JsonStrNative Rpid;
        public int Level;
        public int Reserved;
    }
}
