// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Concurrent;
using System.Net;
using Microsoft.Graphics.Canvas;
using Windows.Storage.Streams;

namespace BiliCopilot.UI.Services.Danmaku;

/// <summary>
/// 弹幕文本切分后的片段（普通文本 或 表情图片占位）.
/// </summary>
internal readonly record struct DanmakuSegment(bool IsEmote, string Text, string Url, int Size);

/// <summary>
/// 统一管理弹幕中的 B 站标准表情、装扮表情与直播间专属表情.
/// <para>
/// 查找与切分完全在内存中完成（零阻塞）；表情图片按 URL 异步下载为字节数组缓存，
/// Win2D 渲染线程就绪后按需创建 <see cref="CanvasBitmap"/>.
/// </para>
/// </summary>
internal static class DanmakuEmoteCatalog
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    private static readonly ConcurrentDictionary<string, (string Url, int Size)> DynamicEmotes = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte[]> ImageBytesCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> InFlightDownloads = new(StringComparer.Ordinal);

    /// <summary>图片下载完成时触发，供画布失效相关纹理并在下一帧重绘.</summary>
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
    {
        if (DynamicEmotes.TryGetValue(token, out var dyn))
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
        if (!MightContainToken(text))
        {
            return false;
        }

        var s = text!;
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

            var token = s.Substring(open, close - open + 1);
            if (TryResolve(token, out var url, out var size))
            {
                if (open > pos)
                {
                    segments.Add(new DanmakuSegment(false, s[pos..open], string.Empty, 1));
                }

                segments.Add(new DanmakuSegment(true, token, url, size));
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

    /// <summary>获取已下载的表情图片字节；未下载时在后台启动下载并返回 false.</summary>
    public static bool TryGetOrFetchImageBytes(string url, out byte[] bytes)
    {
        url = NormalizeUrl(url);
        if (ImageBytesCache.TryGetValue(url, out bytes!))
        {
            return true;
        }

        if (InFlightDownloads.TryAdd(url, 1))
        {
            _ = Task.Run(() => DownloadImageAsync(url));
        }

        bytes = [];
        return false;
    }

    private static async Task DownloadImageAsync(string url)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            request.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
            using var response = await Client.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            var data = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (data.Length == 0 || data.Length > 2 * 1024 * 1024)
            {
                return;
            }

            ImageBytesCache[url] = data;
            ImageReady?.Invoke(null, url);
        }
        catch
        {
            // 网络波动忽略，弹幕保留 [表情名] 文本兜底.
        }
        finally
        {
            InFlightDownloads.TryRemove(url, out _);
        }
    }

    /// <summary>将字节数组同步解码为 Win2D <see cref="CanvasBitmap"/>（只在已缓存字节上调用，不会访问网络）.</summary>
    public static CanvasBitmap? CreateBitmap(ICanvasResourceCreator creator, byte[] bytes)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(bytes);
                writer.StoreAsync().GetResults();
                writer.DetachStream();
            }

            stream.Seek(0);
            return CanvasBitmap.LoadAsync(creator, stream).GetResults();
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeUrl(string url)
        => url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url;
}
