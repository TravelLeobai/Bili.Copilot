// Copyright (c) Bili Copilot. All rights reserved.

using System.Text.Json;
using BiliCopilot.UI.Services.Media;

namespace BiliCopilot.UI.Services;

/// <summary>以同一条可用视频轨的 URL、档位和编码填充播放结果。</summary>
internal static class UnlockDashSelection
{
    internal static QualityUnlockResult? Select(
        JsonElement root, IReadOnlyList<DashRepresentation>? native, UnlockPlaybackPlan plan,
        bool backup, string server)
    {
        DashRepresentation? Choose(IEnumerable<DashRepresentation> tracks)
            => tracks.Where(t => t.Kind == 0 && IsMediaUrl(t.BaseUrl, backup))
                .OrderByDescending(t => plan.Priority((int)t.Id))
                .ThenByDescending(t => t.Id)
                .FirstOrDefault();

        // 先从原始 JSON 选：每条流的 backupUrl 里通常有 bilivideo 官方镜像，
        // 而 NativeDashParser 只保留 baseUrl（常常是 mountaintoys / mcdn 这类
        // 节点绑定 PCDN 地址，本机不一定能直连）。原生数组只作为 JSON 解析不到时的兜底.
        var video = Choose(ReadVideos(root, backup));
        video ??= native is null ? null : Choose(native);
        if (video is null)
        {
            return null;
        }

        // 原生数组可能不含 flac.audio 和 dolby.audio，统一从原始响应选音轨。
        var audio = AudioTrackSelection.PickDash(root, plan.Audio, item => PickMediaUrl(item, backup));
        if (audio.Url is null && native is not null)
        {
            var fallback = native.Where(t => t.Kind == 1 && IsMediaUrl(t.BaseUrl, backup))
                .OrderByDescending(t => t.Bandwidth).FirstOrDefault();
            if (fallback is not null)
            {
                audio = new(fallback.BaseUrl, fallback.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    fallback.Bandwidth, fallback.Codecs, fallback.MimeType);
            }
        }

        return new QualityUnlockResult
        {
            Success = true,
            Video = video.BaseUrl,
            Quality = (int)Math.Clamp(video.Id, 0, int.MaxValue),
            Width = video.Width,
            Height = video.Height,
            Bandwidth = video.Bandwidth,
            Codecs = string.IsNullOrEmpty(video.Codecs) ? null : video.Codecs,
            AudioTrack = audio,
            Server = server,
        };
    }

    private static IEnumerable<DashRepresentation> ReadVideos(JsonElement root, bool backup)
    {
        var dash = AudioTrackSelection.FindDash(root);
        if (dash.ValueKind != JsonValueKind.Object || !dash.TryGetProperty("video", out var videos)
            || videos.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        static int Number(JsonElement item, string name)
            => item.TryGetProperty(name, out var node) && int.TryParse(node.ToString(), out var value) ? value : 0;

        foreach (var item in videos.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || PickMediaUrl(item, backup) is not { } url)
            {
                continue;
            }

            yield return new DashRepresentation
            {
                BaseUrl = url,
                Id = Number(item, "id"),
                Width = Number(item, "width"),
                Height = Number(item, "height"),
                Bandwidth = item.TryGetProperty("bandwidth", out var bw) && long.TryParse(bw.ToString(), out var rate) ? rate : 0,
                Codecs = item.TryGetProperty("codecs", out var cd) && cd.ValueKind == JsonValueKind.String ? cd.GetString() ?? "" : "",
            };
        }
    }

    private static bool IsMediaUrl(string? value, bool backup)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && (backup || uri.Scheme != Uri.UriSchemeHttp))
            || string.IsNullOrEmpty(uri.Host)
            || uri.UserInfo.Length > 0)
        {
            return false;
        }

        if (!backup)
        {
            return true;
        }

        // bilihelper 的返回和浏览器 playurl 一样，会带 B 站自己的 PCDN/mcdn 节点
        // （*.mountaintoys.cn / *.szbdyd.com / *.nexusedgeio.com 等），这些地址签名绑在节点上，
        // 不能换 host，但完全能直接播放；之前只允许 bilivideo.com/cn，把整份有效 dash 判成了
        // 「code=0 但没有 dash」.
        var host = uri.IdnHost;
        return host.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".bilivideo.cn", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".bilivideo.net", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".szbdyd.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".mountaintoys.cn", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".nexusedgeio.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".ahdohpiechei.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".akamaized.net", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 从 dash 的一个流条目里选 URL：baseUrl 可能是 PCDN/mcdn 节点，backupUrl 里往往带
    /// bilivideo 官方镜像。优先用 bilivideo 备份，避免本机解析不了 PCDN 域名时整条解锁被丢弃.
    /// </summary>
    private static string? PickMediaUrl(JsonElement item, bool backupServer)
    {
        var urls = new List<string>(4);
        foreach (var name in new[] { "baseUrl", "base_url" })
        {
            if (item.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
                && node.GetString() is { Length: > 0 } value)
            {
                urls.Add(value);
            }
        }

        foreach (var name in new[] { "backupUrl", "backup_url" })
        {
            if (item.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.Array)
            {
                foreach (var backup in node.EnumerateArray())
                {
                    if (backup.ValueKind == JsonValueKind.String && backup.GetString() is { Length: > 0 } value)
                    {
                        urls.Add(value);
                    }
                }
            }
        }

        urls.RemoveAll(url => !IsMediaUrl(url, backupServer));
        return urls.FirstOrDefault(static url => Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && (uri.IdnHost.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase)
                    || uri.IdnHost.EndsWith(".bilivideo.cn", StringComparison.OrdinalIgnoreCase)))
            ?? urls.FirstOrDefault();
    }
}
