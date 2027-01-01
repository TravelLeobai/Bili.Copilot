// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BiliCopilot.UI.Services.Danmaku;

/// <summary>单条 SVG path 指令（绝对坐标）.</summary>
internal enum MaskPathOp : byte
{
    MoveTo,
    LineTo,
    CubicTo,
    QuadraticTo,
    Close,
}

/// <summary>紧凑的 SVG 路径指令.</summary>
internal readonly record struct MaskPathCommand(
    MaskPathOp Op,
    Vector2 P0,
    Vector2 P1 = default,
    Vector2 P2 = default);

/// <summary>单帧防挡蒙版（人物轮廓矢量路径集合）.</summary>
internal sealed class MaskFrame
{
    public required uint TimeMs { get; init; }

    public required float ViewBoxWidth { get; init; }

    public required float ViewBoxHeight { get; init; }

    public required MaskPathCommand[][] Paths { get; init; }
}

/// <summary>
/// B 站官方智能防挡弹幕（<c>.webmask</c>）加载与二进制/SVG 解析器.
/// <para>
/// 协议结构：<c>MASK</c>(4B) + version(4B BE) + check(4B BE) + segmentCount(4B BE)
/// → 索引区 <c>segmentCount × (timeMs: i64 BE, offset: i64 BE)</c>
/// → 数据段（每段 Gzip 压缩，解压后跳过 16B 头，主体为连续 SVG 文本）.
/// </para>
/// </summary>
internal sealed partial class DanmakuWebMaskService
{
    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
        };
        var client = new HttpClient(Http3Experiment.WrapHandler(handler))
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        Http3Experiment.ApplyClientDefaults(client);
        return client;
    }

    private static readonly Lock Gate = new();
    private static List<MaskFrame> _frames = [];
    private static string _loadedKey = string.Empty;

    [GeneratedRegex(@"viewBox\s*=\s*""[^""]*?([\d.]+)\s+([\d.]+)\s*""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ViewBoxRegex();

    [GeneratedRegex(@"<path[^>]*\bd\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PathDRegex();

    [GeneratedRegex(@"[MmLlHhVvCcSsQqTtZz]|[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?", RegexOptions.CultureInvariant)]
    private static partial Regex SvgTokenRegex();

    /// <summary>当前是否已加载有效蒙版帧.</summary>
    public static bool HasFrames
    {
        get
        {
            lock (Gate)
            {
                return _frames.Count > 0;
            }
        }
    }

    /// <summary>清空当前视频的防挡蒙版.</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            _frames = [];
            _loadedKey = string.Empty;
        }
    }

    /// <summary>按播放时间戳二分查找最近的防挡蒙版帧.</summary>
    public static bool TryGetFrame(uint posMs, out MaskFrame? frame)
    {
        lock (Gate)
        {
            var frames = _frames;
            if (frames.Count == 0)
            {
                frame = null;
                return false;
            }

            var lo = 0;
            var hi = frames.Count - 1;
            var best = 0;
            while (lo <= hi)
            {
                var mid = lo + ((hi - lo) / 2);
                if (frames[mid].TimeMs <= posMs)
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            frame = frames[best];
            return true;
        }
    }

    /// <summary>尝试为指定视频（aid/cid）拉取并解析官方 `.webmask`；无蒙版或失败时静默降级.</summary>
    public static async Task<bool> LoadForVideoAsync(string? aid, string? cid, string? cookie, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(aid) || string.IsNullOrWhiteSpace(cid))
        {
            Clear();
            return false;
        }

        var key = $"{aid}:{cid}";
        lock (Gate)
        {
            if (string.Equals(_loadedKey, key, StringComparison.Ordinal) && _frames.Count > 0)
            {
                return true;
            }
        }

        try
        {
            var maskUrl = await FetchMaskUrlAsync(aid, cid, cookie, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(maskUrl))
            {
                Clear();
                return false;
            }

            var bytes = await DownloadBytesAsync(maskUrl, cookie, cancellationToken).ConfigureAwait(false);
            if (bytes is null || bytes.Length < 16)
            {
                Clear();
                return false;
            }

            var parsed = ParseWebMask(bytes);
            lock (Gate)
            {
                _frames = parsed;
                _loadedKey = key;
            }

            Serilog.Log.Information("DANMAKU | webmask 已加载：{Frames} 帧（aid={Aid} cid={Cid}）", parsed.Count, aid, cid);
            return parsed.Count > 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "DANMAKU | webmask 加载失败，已降级为普通弹幕");
            Clear();
            return false;
        }
    }

    private static async Task<string?> FetchMaskUrlAsync(string aid, string cid, string? cookie, CancellationToken ct)
    {
        var api = $"https://api.bilibili.com/x/player/v2?aid={Uri.EscapeDataString(aid)}&cid={Uri.EscapeDataString(cid)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, api);
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
        request.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        using var response = await Client.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (data.TryGetProperty("dm_mask", out var dmMask)
            && dmMask.ValueKind == JsonValueKind.Object
            && dmMask.TryGetProperty("mask_url", out var urlNode))
        {
            var url = urlNode.GetString();
            if (!string.IsNullOrWhiteSpace(url))
            {
                return url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url;
            }
        }

        return null;
    }

    private static async Task<byte[]?> DownloadBytesAsync(string url, string? cookie, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
        request.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        using var response = await Client.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    /// <summary>解析 B 站 `.webmask` 二进制内容（供单元测试直接调用）.</summary>
    internal static List<MaskFrame> ParseWebMask(ReadOnlySpan<byte> data)
    {
        var result = new List<MaskFrame>();
        if (data.Length < 16
            || data[0] != (byte)'M'
            || data[1] != (byte)'A'
            || data[2] != (byte)'S'
            || data[3] != (byte)'K')
        {
            return result;
        }

        var segmentCount = BinaryPrimitives.ReadInt32BigEndian(data.Slice(12, 4));
        if (segmentCount <= 0 || segmentCount > 10000)
        {
            return result;
        }

        var indexEnd = 16 + (segmentCount * 16);
        if (data.Length < indexEnd)
        {
            return result;
        }

        var segments = new (long TimeMs, long Offset)[segmentCount];
        for (var i = 0; i < segmentCount; i++)
        {
            var entryOffset = 16 + (i * 16);
            var timeMs = BinaryPrimitives.ReadInt64BigEndian(data.Slice(entryOffset, 8));
            var offset = BinaryPrimitives.ReadInt64BigEndian(data.Slice(entryOffset + 8, 8));
            segments[i] = (timeMs, offset);
        }

        for (var i = 0; i < segmentCount; i++)
        {
            var start = (int)segments[i].Offset;
            var end = i + 1 < segmentCount ? (int)segments[i + 1].Offset : data.Length;
            if (start < indexEnd || end <= start || end > data.Length)
            {
                continue;
            }

            var block = data[start..end];
            var decompressed = TryGunzip(block);
            if (decompressed is null || decompressed.Length <= 16)
            {
                continue;
            }

            var svgBatch = Encoding.UTF8.GetString(decompressed, 16, decompressed.Length - 16);
            var baseTimeMs = (uint)Math.Max(0, segments[i].TimeMs);
            AppendSvgFrames(svgBatch, baseTimeMs, result);
        }

        result.Sort(static (a, b) => a.TimeMs.CompareTo(b.TimeMs));
        return result;
    }

    private static byte[]? TryGunzip(ReadOnlySpan<byte> compressed)
    {
        try
        {
            using var input = new MemoryStream(compressed.ToArray(), writable: false);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gzip.CopyTo(output);
            return output.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static void AppendSvgFrames(string svgBatch, uint segmentStartMs, List<MaskFrame> output)
    {
        var search = 0;
        var frameIdx = 0;
        while (search < svgBatch.Length)
        {
            var open = svgBatch.IndexOf("<svg", search, StringComparison.OrdinalIgnoreCase);
            if (open < 0)
            {
                break;
            }

            var close = svgBatch.IndexOf("</svg>", open, StringComparison.OrdinalIgnoreCase);
            if (close < 0)
            {
                break;
            }

            var svg = svgBatch.Substring(open, close - open + 6);
            search = close + 6;

            var vbWidth = 1920f;
            var vbHeight = 1080f;
            var vbMatch = ViewBoxRegex().Match(svg);
            if (vbMatch.Success
                && float.TryParse(vbMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
                && float.TryParse(vbMatch.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var h)
                && w > 0 && h > 0)
            {
                vbWidth = w;
                vbHeight = h;
            }

            var paths = new List<MaskPathCommand[]>();
            foreach (Match m in PathDRegex().Matches(svg))
            {
                var cmds = ParseSvgPath(m.Groups[1].Value);
                if (cmds.Length > 0)
                {
                    paths.Add(cmds);
                }
            }

            if (paths.Count > 0)
            {
                // 若分段内含多帧，按约 33ms/帧递增（实际时间点由二分查找对齐）.
                output.Add(new MaskFrame
                {
                    TimeMs = segmentStartMs + (uint)(frameIdx * 33),
                    ViewBoxWidth = vbWidth,
                    ViewBoxHeight = vbHeight,
                    Paths = [.. paths],
                });
            }

            frameIdx++;
        }
    }

    private static MaskPathCommand[] ParseSvgPath(string d)
    {
        var matches = SvgTokenRegex().Matches(d);
        if (matches.Count == 0)
        {
            return [];
        }

        var cmds = new List<MaskPathCommand>(matches.Count / 2);
        var i = 0;
        var cmd = '\0';
        var cur = Vector2.Zero;
        var start = Vector2.Zero;
        var lastCtrl = Vector2.Zero;
        var lastOp = MaskPathOp.MoveTo;

        bool TryNextFloat(out float value)
        {
            value = 0;
            if (i >= matches.Count)
            {
                return false;
            }

            var t = matches[i].Value;
            if (t.Length == 1 && char.IsAsciiLetter(t[0]))
            {
                return false;
            }

            i++;
            return float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        while (i < matches.Count)
        {
            var token = matches[i].Value;
            if (token.Length == 1 && char.IsAsciiLetter(token[0]))
            {
                cmd = token[0];
                i++;
            }

            switch (cmd)
            {
                case 'M':
                case 'm':
                    if (!TryNextFloat(out var mx) || !TryNextFloat(out var my)) break;
                    cur = cmd == 'm' ? cur + new Vector2(mx, my) : new Vector2(mx, my);
                    start = cur;
                    cmds.Add(new MaskPathCommand(MaskPathOp.MoveTo, cur));
                    lastOp = MaskPathOp.MoveTo;
                    cmd = cmd == 'm' ? 'l' : 'L';
                    break;

                case 'L':
                case 'l':
                    if (!TryNextFloat(out var lx) || !TryNextFloat(out var ly)) break;
                    cur = cmd == 'l' ? cur + new Vector2(lx, ly) : new Vector2(lx, ly);
                    cmds.Add(new MaskPathCommand(MaskPathOp.LineTo, cur));
                    lastOp = MaskPathOp.LineTo;
                    break;

                case 'H':
                case 'h':
                    if (!TryNextFloat(out var hx)) break;
                    cur = new Vector2(cmd == 'h' ? cur.X + hx : hx, cur.Y);
                    cmds.Add(new MaskPathCommand(MaskPathOp.LineTo, cur));
                    lastOp = MaskPathOp.LineTo;
                    break;

                case 'V':
                case 'v':
                    if (!TryNextFloat(out var vy)) break;
                    cur = new Vector2(cur.X, cmd == 'v' ? cur.Y + vy : vy);
                    cmds.Add(new MaskPathCommand(MaskPathOp.LineTo, cur));
                    lastOp = MaskPathOp.LineTo;
                    break;

                case 'C':
                case 'c':
                    if (!TryNextFloat(out var c1x) || !TryNextFloat(out var c1y)
                        || !TryNextFloat(out var c2x) || !TryNextFloat(out var c2y)
                        || !TryNextFloat(out var cx) || !TryNextFloat(out var cy)) break;
                    var b = cmd == 'c' ? cur : Vector2.Zero;
                    var p1 = b + new Vector2(c1x, c1y);
                    var p2 = b + new Vector2(c2x, c2y);
                    cur = b + new Vector2(cx, cy);
                    cmds.Add(new MaskPathCommand(MaskPathOp.CubicTo, p1, p2, cur));
                    lastCtrl = p2;
                    lastOp = MaskPathOp.CubicTo;
                    break;

                case 'S':
                case 's':
                    if (!TryNextFloat(out var s2x) || !TryNextFloat(out var s2y)
                        || !TryNextFloat(out var sx) || !TryNextFloat(out var sy)) break;
                    var sb = cmd == 's' ? cur : Vector2.Zero;
                    var sp1 = lastOp == MaskPathOp.CubicTo ? (2f * cur) - lastCtrl : cur;
                    var sp2 = sb + new Vector2(s2x, s2y);
                    cur = sb + new Vector2(sx, sy);
                    cmds.Add(new MaskPathCommand(MaskPathOp.CubicTo, sp1, sp2, cur));
                    lastCtrl = sp2;
                    lastOp = MaskPathOp.CubicTo;
                    break;

                case 'Q':
                case 'q':
                    if (!TryNextFloat(out var q1x) || !TryNextFloat(out var q1y)
                        || !TryNextFloat(out var qx) || !TryNextFloat(out var qy)) break;
                    var qb = cmd == 'q' ? cur : Vector2.Zero;
                    var qp1 = qb + new Vector2(q1x, q1y);
                    cur = qb + new Vector2(qx, qy);
                    cmds.Add(new MaskPathCommand(MaskPathOp.QuadraticTo, qp1, cur));
                    lastCtrl = qp1;
                    lastOp = MaskPathOp.QuadraticTo;
                    break;

                case 'T':
                case 't':
                    if (!TryNextFloat(out var tx) || !TryNextFloat(out var ty)) break;
                    var tb = cmd == 't' ? cur : Vector2.Zero;
                    var tp1 = lastOp == MaskPathOp.QuadraticTo ? (2f * cur) - lastCtrl : cur;
                    cur = tb + new Vector2(tx, ty);
                    cmds.Add(new MaskPathCommand(MaskPathOp.QuadraticTo, tp1, cur));
                    lastCtrl = tp1;
                    lastOp = MaskPathOp.QuadraticTo;
                    break;

                case 'Z':
                case 'z':
                    cmds.Add(new MaskPathCommand(MaskPathOp.Close, start));
                    cur = start;
                    lastOp = MaskPathOp.Close;
                    cmd = '\0';
                    break;

                default:
                    i++;
                    break;
            }
        }

        return [.. cmds];
    }
}
