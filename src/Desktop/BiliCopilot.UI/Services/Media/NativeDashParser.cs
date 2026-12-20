// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 单条 DASH 表示（Representation）的托管视图，字段与 Rust 侧
/// <c>src/Native/BiliCopilot.Native/src/dash.rs</c> 的 <c>DashRepresentation</c> 一一对应.
/// </summary>
internal sealed class DashRepresentation
{
    public int Kind { get; init; }

    public uint Flags { get; init; }

    public long Id { get; init; }

    public long Bandwidth { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public uint SegmentBaseTimescale { get; init; }

    public uint SegmentTemplateTimescale { get; init; }

    public long SegmentTemplateDuration { get; init; }

    public long SegmentTemplateStartNumber { get; init; }

    public long SegmentTemplatePresentationTimeOffset { get; init; }

    public uint SegmentListTimescale { get; init; }

    public long SegmentListDuration { get; init; }

    public long PresentationTimeOffset { get; init; }

    public int SegmentListCount { get; init; }

    public string Codecs { get; init; } = string.Empty;

    public string MimeType { get; init; } = string.Empty;

    public string BaseUrl { get; init; } = string.Empty;

    public string BackupUrl { get; init; } = string.Empty;

    public string InitRange { get; init; } = string.Empty;

    public string IndexRange { get; init; } = string.Empty;

    public string TemplateInitialization { get; init; } = string.Empty;

    public string TemplateMedia { get; init; } = string.Empty;

    public string ListInitialization { get; init; } = string.Empty;

    public string ListMedia { get; init; } = string.Empty;
}

/// <summary>
/// 原生（Rust）DASH / playurl JSON 解析器的互操作层。
/// <para>
/// 导出 <c>bili_dash_parse</c> / <c>bili_dash_abi_version</c>：输入 UTF-8 JSON，
/// 输出 <c>DashRepresentationNative[]</c> + 单一 UTF-8 Arena（字符串池）。
/// 原生 DLL 缺失、ABI 版本不符、环境变量 <c>BILICOPILOT_DISABLE_NATIVE_ACCELERATION=1</c>
/// 或任一调用返回负错误码时一律返回 false，由调用方退回 System.Text.Json 实现.
/// </para>
/// </summary>
internal static partial class NativeDashParser
{
    private const string LibraryName = "bilicopilot_native";
    private const uint ExpectedAbiVersion = 1;
    private const string DisableEnvName = "BILICOPILOT_DISABLE_NATIVE_ACCELERATION";

    private const long ErrCapacity = -2;

    private static readonly bool IsAvailable = Probe();

    internal static bool Available => IsAvailable;

    /// <summary>
    /// 解析 playurl / DASH JSON。
    /// </summary>
    /// <param name="json">完整 JSON 文本.</param>
    /// <param name="representations">解析出的表示（视频在前、音频在后，保持原数组顺序）.</param>
    /// <returns>原生解析成功返回 true；不可用或解析失败返回 false（调用方回退托管实现）.</returns>
    internal static bool TryParse(string json, out IReadOnlyList<DashRepresentation> representations)
    {
        representations = Array.Empty<DashRepresentation>();
        if (!IsAvailable || string.IsNullOrEmpty(json))
        {
            return false;
        }

        var bytes = Encoding.UTF8.GetBytes(json);
        var outCap = 64;
        var arenaCap = Math.Max(bytes.Length * 2, 4096);

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var items = ArrayPool<DashRepresentationNative>.Shared.Rent(outCap);
            var arena = ArrayPool<byte>.Shared.Rent(arenaCap);
            try
            {
                long count;
                nuint arenaUsed;
                unsafe
                {
                    fixed (byte* pJson = bytes)
                    fixed (DashRepresentationNative* pItems = items)
                    fixed (byte* pArena = arena)
                    {
                        count = NativeDashParse(
                            pJson,
                            (nuint)bytes.Length,
                            pItems,
                            (nuint)items.Length,
                            pArena,
                            (nuint)arena.Length,
                            out arenaUsed);
                    }
                }

                if (count == ErrCapacity)
                {
                    outCap = (int)Math.Min((long)outCap * 2, 1 << 20);
                    arenaCap = (int)Math.Min((long)arenaCap * 2, 1 << 26);
                    ArrayPool<DashRepresentationNative>.Shared.Return(items);
                    ArrayPool<byte>.Shared.Return(arena);
                    items = null!;
                    arena = null!;
                    continue;
                }

                if (count < 0)
                {
                    return false;
                }

                var n = (int)Math.Min(count, items.Length);
                var used = (int)Math.Min(arenaUsed, (nuint)arena.Length);
                var arenaSpan = arena.AsSpan(0, used);
                var result = new DashRepresentation[n];
                for (var i = 0; i < n; i++)
                {
                    result[i] = ToManaged(items[i], arenaSpan);
                }

                representations = result;
                return true;
            }
            catch (Exception ex) when (IsNativeUnavailable(ex))
            {
                return false;
            }
            finally
            {
                if (items is not null)
                {
                    ArrayPool<DashRepresentationNative>.Shared.Return(items);
                }

                if (arena is not null)
                {
                    ArrayPool<byte>.Shared.Return(arena);
                }
            }
        }

        return false;
    }

    private static DashRepresentation ToManaged(
        DashRepresentationNative native,
        ReadOnlySpan<byte> arena)
        => new()
        {
            Kind = native.Kind,
            Flags = native.Flags,
            Id = native.Id,
            Bandwidth = native.Bandwidth,
            Width = native.Width,
            Height = native.Height,
            SegmentBaseTimescale = native.SegmentBaseTimescale,
            SegmentTemplateTimescale = native.SegmentTemplateTimescale,
            SegmentTemplateDuration = native.SegmentTemplateDuration,
            SegmentTemplateStartNumber = native.SegmentTemplateStartNumber,
            SegmentTemplatePresentationTimeOffset = native.SegmentTemplatePresentationTimeOffset,
            SegmentListTimescale = native.SegmentListTimescale,
            SegmentListDuration = native.SegmentListDuration,
            PresentationTimeOffset = native.PresentationTimeOffset,
            SegmentListCount = native.SegmentListCount,
            Codecs = ReadString(arena, native.Codecs),
            MimeType = ReadString(arena, native.MimeType),
            BaseUrl = ReadString(arena, native.BaseUrl),
            BackupUrl = ReadString(arena, native.BackupUrl),
            InitRange = ReadString(arena, native.InitRange),
            IndexRange = ReadString(arena, native.IndexRange),
            TemplateInitialization = ReadString(arena, native.TemplateInitialization),
            TemplateMedia = ReadString(arena, native.TemplateMedia),
            ListInitialization = ReadString(arena, native.ListInitialization),
            ListMedia = ReadString(arena, native.ListMedia),
        };

    private static string ReadString(ReadOnlySpan<byte> arena, DashStrNative slice)
    {
        if (slice.Length == 0)
        {
            return string.Empty;
        }

        var start = (long)slice.Offset;
        var end = start + slice.Length;
        if (start < 0 || end > arena.Length)
        {
            return string.Empty;
        }

        return Encoding.UTF8.GetString(arena[(int)start..(int)end]);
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
            return NativeDashAbiVersion() == ExpectedAbiVersion;
        }
        catch (Exception ex) when (IsNativeUnavailable(ex))
        {
            return false;
        }
    }

    private static bool IsNativeUnavailable(Exception ex)
        => ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    [LibraryImport(LibraryName, EntryPoint = "bili_dash_abi_version")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial uint NativeDashAbiVersion();

    [LibraryImport(LibraryName, EntryPoint = "bili_dash_parse")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static unsafe partial long NativeDashParse(
        byte* json,
        nuint jsonLength,
        DashRepresentationNative* output,
        nuint outputCapacity,
        byte* arena,
        nuint arenaCapacity,
        out nuint arenaUsed);

    [StructLayout(LayoutKind.Sequential)]
    internal struct DashStrNative
    {
        public uint Offset;

        public uint Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DashRepresentationNative
    {
        public int Kind;
        public uint Flags;
        public long Id;
        public long Bandwidth;
        public int Width;
        public int Height;
        public uint SegmentBaseTimescale;
        public uint SegmentTemplateTimescale;
        public long SegmentTemplateDuration;
        public long SegmentTemplateStartNumber;
        public long SegmentTemplatePresentationTimeOffset;
        public uint SegmentListTimescale;
        public long SegmentListDuration;
        public long PresentationTimeOffset;
        public int SegmentListCount;
        public DashStrNative Codecs;
        public DashStrNative MimeType;
        public DashStrNative BaseUrl;
        public DashStrNative BackupUrl;
        public DashStrNative InitRange;
        public DashStrNative IndexRange;
        public DashStrNative TemplateInitialization;
        public DashStrNative TemplateMedia;
        public DashStrNative ListInitialization;
        public DashStrNative ListMedia;
    }
}
