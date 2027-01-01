// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Concurrent;
using System.Net;
using BiliCopilot.UI.Services.Events;
using Microsoft.Graphics.Canvas;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace BiliCopilot.UI.Services.Danmaku;

/// <summary>
/// 弹幕文本切分后的片段（普通文本 或 表情图片占位）.
/// </summary>
internal readonly record struct DanmakuSegment(bool IsEmote, string Text, string Url, int Size);

/// <summary>
/// 已在后台线程解码完成的表情像素缓冲（BGRA8 预乘）.
/// </summary>
internal readonly record struct DecodedEmoteImage(byte[] Pixels, int Width, int Height);

/// <summary>
/// 统一管理弹幕中的 B 站标准表情、装扮表情与直播间专属表情.
/// <para>
/// 查找与切分完全在内存中完成（零阻塞）；表情图片在后台线程下载并用 <see cref="BitmapDecoder"/> 解码为 BGRA8 像素，
/// Win2D 渲染线程只需调用同步的 <c>CanvasBitmap.CreateFromBytes</c>，避免在 Draw 回调中阻塞等待 WinRT 异步操作.
/// </para>
/// </summary>
internal static class DanmakuEmoteCatalog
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
            Timeout = TimeSpan.FromSeconds(10),
        };
        Http3Experiment.ApplyClientDefaults(client);
        return client;
    }

    private static readonly ConcurrentDictionary<string, (string Url, int Size)> DynamicEmotes = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DecodedEmoteImage> DecodedCache = new(StringComparer.Ordinal);
    private const int MaxConcurrentDownloads = 4;
    private const int DownloadQueueCapacity = 128;

    private static readonly ConcurrentDictionary<string, byte> InFlightDownloads = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> FailedCooldown = new(StringComparer.Ordinal);
    private static readonly LossyEventChannel<string> DownloadQueue = EventChannelPolicies.CreateLossy<string>(
        capacity: DownloadQueueCapacity,
        singleReader: false,
        singleWriter: false,
        onDropped: static droppedUrl => InFlightDownloads.TryRemove(droppedUrl, out _));
    private static int _downloadWorkersStarted;
    private static int _loggedFirstMatch;
    private static int _loggedFirstDecode;

    /// <summary>图片下载并解码完成时触发，供画布失效相关纹理并在下一帧重绘.</summary>
    public static event EventHandler<string>? ImageReady;

    /// <summary>快速判断文本是否可能包含 `[表情名]` 占位符.</summary>
    public static bool MightContainToken(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length < 3)
        {
            return false;
        }

        var open = text.IndexOf('[');
        return open >= 0 && text.IndexOf(']', open + 2) > open;
    }

    /// <summary>注册直播间或消息自带的表情映射.</summary>
    public static void Register(string? token, string? url, int size = 1)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var normalizedUrl = NormalizeUrl(url);
        DynamicEmotes[token] = (normalizedUrl, size <= 0 ? 1 : size);
    }

    /// <summary>批量注册某个直播间的专属表情包.</summary>
    public static void RegisterRoomEmotes(IEnumerable<LiveEmotePackage> packages)
    {
        foreach (var pkg in packages)
        {
            foreach (var emote in pkg.Emotes)
            {
                Register(emote.Token, emote.Url, 1);
            }
        }
    }

    /// <summary>按占位文本查找表情 URL（优先直播/动态，其次账号表情面板缓存）.</summary>
    public static bool TryResolve(string token, out string url, out int size)
        => TryResolveSpan(token.AsSpan(), out url, out size);

    private static bool TryResolveSpan(ReadOnlySpan<char> token, out string url, out int size)
    {
        // 弹幕里每个 [xxx] / 整句 token 都先走 span 查表（动态优先，再兜底标准/账号表情缓存），未命中不再分配子串.
        var lookup = DynamicEmotes.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(token, out var dyn))
        {
            url = dyn.Url;
            size = dyn.Size;
            return true;
        }

        var standard = BiliEmoteService.TryGet(token);
        if (standard is not null && !string.IsNullOrWhiteSpace(standard.Url))
        {
            url = NormalizeUrl(standard.Url);
            size = Math.Max(1, standard.Size);
            return true;
        }

        url = string.Empty;
        size = 1;
        return false;
    }

    /// <summary>将弹幕文本切分为「文本 / 已识别表情」序列；没有命中任何已知表情时返回 false.</summary>
    public static bool TrySplit(string? text, out List<DanmakuSegment> segments)
    {
        segments = [];
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        // 直播间 dm_type=1 表情弹幕通常不带方括号（如 "喝奶茶" / "sakuna5"），优先做精确整句命中.
        if (TryResolveSpan(text.AsSpan(), out var exactUrl, out var exactSize))
        {
            segments.Add(new DanmakuSegment(true, text, exactUrl, exactSize));
            LogFirstMatch(text, exactUrl);
            return true;
        }

        if (!MightContainToken(text))
        {
            return false;
        }

        var s = text;
        var pos = 0;
        var hasEmote = false;
        while (pos < s.Length)
        {
            var open = s.IndexOf('[', pos);
            if (open < 0)
            {
                break;
            }

            var close = s.IndexOf(']', open + 1);
            if (close < 0)
            {
                break;
            }

            var tokenSpan = s.AsSpan(open, close - open + 1);
            if (TryResolveSpan(tokenSpan, out var url, out var size))
            {
                var token = tokenSpan.ToString();
                if (open > pos)
                {
                    segments.Add(new DanmakuSegment(false, s[pos..open], string.Empty, 1));
                }

                segments.Add(new DanmakuSegment(true, token, url, size));
                LogFirstMatch(token, url);
                hasEmote = true;
                pos = close + 1;
            }
            else
            {
                // 当前 `[` 不是已知表情，推进到下一个字符继续匹配.
                if (open + 1 > pos)
                {
                    segments.Add(new DanmakuSegment(false, s[pos..(open + 1)], string.Empty, 1));
                }

                pos = open + 1;
            }
        }

        if (!hasEmote)
        {
            segments.Clear();
            return false;
        }

        if (pos < s.Length)
        {
            segments.Add(new DanmakuSegment(false, s[pos..], string.Empty, 1));
        }

        return true;
    }

    /// <summary>获取已解码的表情像素缓冲；未就绪时在后台启动下载与解码并返回 false.</summary>
    public static bool TryGetOrFetchDecodedImage(string url, out DecodedEmoteImage image)
    {
        url = NormalizeUrl(url);
        if (DecodedCache.TryGetValue(url, out image))
        {
            return true;
        }

        var now = Environment.TickCount64;
        if (FailedCooldown.TryGetValue(url, out var retryAt) && now < retryAt)
        {
            image = default;
            return false;
        }

        if (InFlightDownloads.TryAdd(url, 1))
        {
            EnsureDownloadWorkersStarted();
            if (!DownloadQueue.TryWrite(url))
            {
                InFlightDownloads.TryRemove(url, out _);
            }
        }

        image = default;
        return false;
    }

    private static void EnsureDownloadWorkersStarted()
    {
        if (Interlocked.CompareExchange(ref _downloadWorkersStarted, 1, 0) != 0)
        {
            return;
        }

        for (var i = 0; i < MaxConcurrentDownloads; i++)
        {
            _ = Task.Run(RunDownloadWorkerAsync);
        }
    }

    private static async Task RunDownloadWorkerAsync()
    {
        await foreach (var url in DownloadQueue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            await DownloadAndDecodeAsync(url).ConfigureAwait(false);
        }
    }

    private static async Task DownloadAndDecodeAsync(string url)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            request.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
            using var response = await Client.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                FailedCooldown[url] = Environment.TickCount64 + 60_000;
                Serilog.Log.Warning("DANMAKU-EMOTE | 下载失败 HTTP {Code} url={Url}", (int)response.StatusCode, url);
                return;
            }

            var data = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (data.Length == 0 || data.Length > 2 * 1024 * 1024)
            {
                FailedCooldown[url] = Environment.TickCount64 + 60_000;
                return;
            }

            var decoded = await DecodeToBgra8Async(data).ConfigureAwait(false);
            if (decoded is null)
            {
                FailedCooldown[url] = Environment.TickCount64 + 60_000;
                Serilog.Log.Warning("DANMAKU-EMOTE | 解码失败 bytes={Length} url={Url}", data.Length, url);
                return;
            }

            DecodedCache[url] = decoded.Value;
            if (Interlocked.CompareExchange(ref _loggedFirstDecode, 1, 0) == 0)
            {
                Serilog.Log.Information("DANMAKU-EMOTE | 首个表情解码成功 {W}x{H} url={Url}", decoded.Value.Width, decoded.Value.Height, url);
            }

            ImageReady?.Invoke(null, url);
        }
        catch (Exception ex)
        {
            FailedCooldown[url] = Environment.TickCount64 + 60_000;
            Serilog.Log.Warning(ex, "DANMAKU-EMOTE | 下载/解码异常 url={Url}", url);
        }
        finally
        {
            InFlightDownloads.TryRemove(url, out _);
        }
    }

    private static async Task<DecodedEmoteImage?> DecodeToBgra8Async(byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync().AsTask().ConfigureAwait(false);
            writer.DetachStream();
        }

        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask().ConfigureAwait(false);
        var width = decoder.PixelWidth;
        var height = decoder.PixelHeight;
        if (width == 0 || height == 0 || width > 1024 || height > 1024)
        {
            return null;
        }

        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
        var pixels = pixelData.DetachPixelData();
        return pixels.Length >= width * height * 4
            ? new DecodedEmoteImage(pixels, (int)width, (int)height)
            : null;
    }

    /// <summary>同步从预解码 BGRA8 像素创建 Win2D <see cref="CanvasBitmap"/>（零异步等待、无死锁风险）.</summary>
    public static CanvasBitmap? CreateBitmap(ICanvasResourceCreator creator, DecodedEmoteImage image)
    {
        try
        {
            return CanvasBitmap.CreateFromBytes(
                creator,
                image.Pixels,
                image.Width,
                image.Height,
                DirectXPixelFormat.B8G8R8A8UIntNormalized);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "DANMAKU-EMOTE | CreateFromBytes 失败 {W}x{H}", image.Width, image.Height);
            return null;
        }
    }

    private static void LogFirstMatch(string token, string url)
    {
        if (Interlocked.CompareExchange(ref _loggedFirstMatch, 1, 0) == 0)
        {
            Serilog.Log.Information("DANMAKU-EMOTE | 首个表情命中 token={Token} url={Url}", token, url);
        }
    }

    private static string NormalizeUrl(string url)
        => url.StartsWith("//", StringComparison.Ordinal)
            ? "https:" + url
            : url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                ? "https://" + url["http://".Length..]
                : url;
}
