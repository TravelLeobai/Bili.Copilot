// Copyright (c) Bili Copilot. All rights reserved.

using Richasy.BiliKernel.Bili.Authorization;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 视频内章节（UP 主/官方划好的分段）.
/// <para>
/// 数据来源：<c>x/player/v2</c>（或带 wbi 的 <c>x/player/wbi/v2</c>）里的
/// <c>data.view_points[]</c>，只取 <c>type == 2</c> 的那些——那是进度条上会分段的章节；
/// <c>imgUrl</c> 就是该章节首帧截图（<c>bfs/vchapter/&lt;cid&gt;_&lt;起始秒&gt;.jpg</c>）。
/// </para>
/// </summary>
public sealed class VideoChapterService
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(12),
    };

    private readonly IBiliCookiesResolver _cookies;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoChapterService"/> class.
    /// </summary>
    /// <param name="cookies">Cookie 解析器.</param>
    public VideoChapterService(IBiliCookiesResolver cookies) => _cookies = cookies;

    /// <summary>
    /// 取一个视频的章节列表.
    /// </summary>
    /// <param name="videoId">avid 或 bvid.</param>
    /// <param name="cid">分 P 的 cid.</param>
    /// <returns>章节列表；没有章节返回空.</returns>
    public async Task<IReadOnlyList<VideoChapter>> GetChaptersAsync(string videoId, string cid)
    {
        if (string.IsNullOrEmpty(videoId) || string.IsNullOrEmpty(cid))
        {
            return [];
        }

        var idQuery = long.TryParse(videoId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
            ? $"aid={Uri.EscapeDataString(videoId)}"
            : $"bvid={Uri.EscapeDataString(videoId)}";

        var url = $"https://api.bilibili.com/x/player/v2?{idQuery}&cid={Uri.EscapeDataString(cid)}";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            var cookie = _cookies.GetCookieString();
            if (!string.IsNullOrEmpty(cookie))
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }

            request.Headers.TryAddWithoutValidation("Referer", $"https://www.bilibili.com/video/{videoId}");
            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");

            using var response = await Client.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (!root.TryGetProperty("code", out var code) || code.GetInt32() != 0)
            {
                Serilog.Log.Information(
                    "章节：接口返回 code={Code}（{VideoId}/{Cid}）",
                    root.TryGetProperty("code", out var c) ? c.GetInt32() : -1,
                    videoId,
                    cid);
                return [];
            }

            if (!root.TryGetProperty("data", out var data)
                || !data.TryGetProperty("view_points", out var points)
                || points.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var chapters = new List<VideoChapter>();
            var index = 0;
            foreach (var point in points.EnumerateArray())
            {
                // 只有 type=2 是「进度条分段」；其它类型是弹幕/看点互动，不参与章节.
                if (point.TryGetProperty("type", out var type) && type.GetInt32() != 2)
                {
                    continue;
                }

                if (!point.TryGetProperty("from", out var from) || !point.TryGetProperty("to", out var to))
                {
                    continue;
                }

                var title = point.TryGetProperty("content", out var content) ? content.GetString() ?? string.Empty : string.Empty;
                var image = point.TryGetProperty("imgUrl", out var img) ? img.GetString() ?? string.Empty : string.Empty;
                if (image.StartsWith("//", StringComparison.Ordinal))
                {
                    image = "https:" + image;
                }

                chapters.Add(new VideoChapter(index, title, from.GetDouble(), to.GetDouble(), image));
                index++;
            }

            return chapters;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "章节：获取失败（{VideoId}/{Cid}）", videoId, cid);
            return [];
        }
    }
}

/// <summary>
/// 一个视频章节.
/// </summary>
/// <param name="Index">序号（从 0 开始）.</param>
/// <param name="Title">章节标题.</param>
/// <param name="From">起始秒.</param>
/// <param name="To">结束秒.</param>
/// <param name="ImageUrl">该章节首帧截图.</param>
public sealed record VideoChapter(int Index, string Title, double From, double To, string ImageUrl)
{
    /// <summary>
    /// 时间段文案：「00:38 – 02:37」.
    /// </summary>
    public string TimeRangeText
    {
        get
        {
            var from = TimeSpan.FromSeconds(Math.Max(0, From));
            var to = TimeSpan.FromSeconds(Math.Max(0, To));
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{(int)from.TotalMinutes:00}:{from.Seconds:00} – {(int)to.TotalMinutes:00}:{to.Seconds:00}");
        }
    }

    /// <summary>
    /// 时长文案：「1:59」.
    /// </summary>
    public string DurationText
    {
        get
        {
            var span = TimeSpan.FromSeconds(Math.Max(0, To - From));
            return string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalMinutes}:{span.Seconds:00}");
        }
    }
}
