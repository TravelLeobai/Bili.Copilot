// Copyright (c) Bili Copilot. All rights reserved.

using System.Text.Json;

namespace BiliCopilot.UI.Services;

/// <summary>普通视频的 DASH 地址全部验活失败时，尝试官方提供的完整、带音频的 MP4。</summary>
internal static class OfficialMp4Fallback
{
    internal static async Task<(string Url, int Quality, CdnSample Sample)?> TryGetAsync(
        HttpClient client, string videoId, string cid, int quality, string userAgent, string referer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        static bool IsNumber(string s) => s.Length is > 0 and <= 20 && s.All(char.IsAsciiDigit);
        if (quality <= 0 || string.IsNullOrEmpty(videoId) || string.IsNullOrEmpty(cid) || !IsNumber(cid))
        {
            return null;
        }

        var av = videoId.StartsWith("av", StringComparison.OrdinalIgnoreCase) ? videoId[2..] : videoId;
        var key = IsNumber(av) ? $"avid={av}"
            : videoId.Length == 12 && videoId.StartsWith("BV", StringComparison.OrdinalIgnoreCase)
                && videoId.All(char.IsAsciiLetterOrDigit) ? $"bvid={videoId}" : null;
        if (key is null)
        {
            return null;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            // 与测速共用禁用 Cookie 和自动重定向的客户端。无需经过解锁服务器。
            var uri = $"https://api.bilibili.com/x/player/playurl?{key}&cid={cid}&qn={quality}&fnval=4048&fnver=0&fourk=1&platform=html5";
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            request.Headers.TryAddWithoutValidation("Referer", referer);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await response.Content.LoadIntoBufferAsync(512 * 1024, budget.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(budget.Token).ConfigureAwait(false));
            var root = doc.RootElement;
            if (root.GetProperty("code").GetInt32() != 0 || !root.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object
                || data.GetProperty("format").GetString()?.StartsWith("mp4", StringComparison.OrdinalIgnoreCase) != true
                || (data.TryGetProperty("is_preview", out var preview) && preview.ToString() is "1" or "True")
                || !data.TryGetProperty("durl", out var files) || files.ValueKind != JsonValueKind.Array
                || files.GetArrayLength() != 1 || !data.GetProperty("quality").TryGetInt32(out var actual) || actual <= 0)
            {
                return null;
            }

            // 不把多段文件的第一段当作完整视频，也不接受试听/试看片段。
            var file = files[0];
            if (data.TryGetProperty("timelength", out var total) && file.TryGetProperty("length", out var length)
                && length.GetInt64() + 1000 < total.GetInt64())
            {
                return null;
            }

            var urls = new List<string?> { file.GetProperty("url").GetString() };
            if ((file.TryGetProperty("backup_url", out var backups) || file.TryGetProperty("backupUrl", out backups))
                && backups.ValueKind == JsonValueKind.Array)
            {
                urls.AddRange(backups.EnumerateArray().Select(i => i.GetString()));
            }

            foreach (var url in urls.Distinct().Take(4))
            {
                if (Uri.TryCreate(url, UriKind.Absolute, out var media) && media.Scheme == "https"
                    && media.IsDefaultPort && media.UserInfo.Length == 0 && CdnPolicy.ValidHost(media.IdnHost)
                    && await CdnPolicy.ProbeAsync(client, url!, userAgent, referer, false, budget.Token).ConfigureAwait(false) is { } sample)
                {
                    return (url!, actual, sample);
                }
                budget.Token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // 超时保留原地址，交由播放内核和已有重试机制处理。
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
            or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // 接口不可用、字段缺失或格式变化，不影响原有播放路径。
        }
        token.ThrowIfCancellationRequested();
        return null;
    }
}
