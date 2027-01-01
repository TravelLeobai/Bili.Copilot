// Copyright (c) Bili Copilot. All rights reserved.

using Richasy.BiliKernel.Models.Appearance;
using Richasy.BiliKernel.Models.Media;
using System.Net;
using System.Text.Json;

namespace BiliCopilot.UI.Services.Notifications;

/// <summary>
/// 后台任务使用的视频动态抓取器：直接打 Web 动态接口，不依赖 DI / XAML / gRPC.
/// <para>
/// 后台 COM 宿主没有容器，BiliKernel 的 gRPC 动态服务既没法从 DI 取，
/// 也不适合在没有 XAML 的短生命周期进程里启动；这里直接请求
/// <c>x/polymer/web-dynamic/v1/feed/all?type=video</c>，把结果映射成发通知用的候选.
/// </para>
/// </summary>
internal static class VideoMomentWebFetcher
{
    private const string FeedUrl = "https://api.bilibili.com/x/polymer/web-dynamic/v1/feed/all?type=video&offset=&platform=web&timezone_offset=-480";
    private const string Referer = "https://t.bilibili.com/";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36";

    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
        };
        var client = new HttpClient(Http3Experiment.WrapHandler(handler))
        {
            Timeout = TimeSpan.FromSeconds(12),
        };
        Http3Experiment.ApplyClientDefaults(client);
        return client;
    }

    /// <summary>
    /// 拉一页视频动态并转换成通知候选.
    /// </summary>
    /// <param name="cookie">登录 Cookie.</param>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>候选列表.</returns>
    public static async Task<IReadOnlyList<VideoMomentCandidate>> FetchAsync(
        string cookie,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(cookie))
        {
            return [];
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, FeedUrl);
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.TryAddWithoutValidation("Referer", Referer);
        request.Headers.TryAddWithoutValidation("Origin", "https://t.bilibili.com");
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");

        using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return [];
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("code", out var code) || code.GetInt32() != 0
            || !root.TryGetProperty("data", out var data)
            || !data.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<VideoMomentCandidate>();
        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("id_str", out var idNode))
            {
                continue;
            }

            var id = idNode.GetString();
            if (string.IsNullOrWhiteSpace(id)
                || !item.TryGetProperty("modules", out var modules)
                || !modules.TryGetProperty("module_author", out var author)
                || !modules.TryGetProperty("module_dynamic", out var dynamic)
                || !dynamic.TryGetProperty("major", out var major)
                || !major.TryGetProperty("archive", out var archive))
            {
                continue;
            }

            var title = archive.TryGetProperty("title", out var titleNode) ? titleNode.GetString() ?? string.Empty : string.Empty;
            var cover = archive.TryGetProperty("cover", out var coverNode) ? NormalizeUrl(coverNode.GetString()) : null;
            var bvid = archive.TryGetProperty("bvid", out var bvidNode) ? bvidNode.GetString() : null;
            var aid = archive.TryGetProperty("aid", out var aidNode)
                ? aidNode.ValueKind == JsonValueKind.Number
                    ? aidNode.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : aidNode.GetString()
                : null;
            var mediaId = !string.IsNullOrWhiteSpace(aid) ? aid! : bvid ?? string.Empty;
            if (string.IsNullOrEmpty(mediaId))
            {
                continue;
            }

            var publisher = author.TryGetProperty("name", out var nameNode) ? nameNode.GetString() ?? string.Empty : string.Empty;
            var avatar = author.TryGetProperty("face", out var faceNode) ? NormalizeUrl(faceNode.GetString()) : null;
            BiliImage? image = null;
            if (!string.IsNullOrWhiteSpace(cover) && Uri.TryCreate(cover, UriKind.Absolute, out var coverUri))
            {
                image = new BiliImage(coverUri);
            }

            var arguments = JsonSerializer.Serialize(
                new MediaIdentifier(mediaId, title, image),
                GlobalSerializeContext.Default.MediaIdentifier);
            list.Add(new VideoMomentCandidate(id, title, publisher, cover, avatar, "video", arguments));
        }

        return list;
    }

    private static string? NormalizeUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.StartsWith("//", StringComparison.Ordinal)
            ? "https:" + value
            : value;
    }
}
