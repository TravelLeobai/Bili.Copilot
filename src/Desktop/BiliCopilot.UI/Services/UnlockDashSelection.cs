// Copyright (c) Bili Copilot. All rights reserved.

using System.Text.Json;
using BiliCopilot.UI.Services.Media;

namespace BiliCopilot.UI.Services;

/// <summary>以同一条可用视频轨的 URL、档位和编码填充播放结果，并保留所有合法备用地址供验活回落。</summary>
internal static class UnlockDashSelection
{
    internal static QualityUnlockResult? Select(
        JsonElement root, IReadOnlyList<DashRepresentation>? native, UnlockPlaybackPlan plan,
        bool backup, string server)
    {
        var jsonVideos = ReadVideoEntries(root, backup).ToList();
        var bestVideo = jsonVideos
            .OrderByDescending(v => plan.Priority((int)v.Track.Id))
            .ThenByDescending(v => v.Track.Id)
            .ThenBy(v => RankMediaUrl(v.Track.BaseUrl))
            .FirstOrDefault();

        DashRepresentation? video = bestVideo.Track;
        var videoBackups = new List<string>();
        if (video is not null)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { video.BaseUrl };
            foreach (var u in bestVideo.AllUrls)
            {
                if (seen.Add(u))
                {
                    videoBackups.Add(u);
                }
            }

            // 同档位（如 HEVC / AV1 / AVC）其他编码流的镜像也作为兜底候选，避免单一编码流节点挂掉就丢掉整个解锁画质.
            foreach (var alt in jsonVideos.Where(v => v.Track.Id == video.Id))
            {
                foreach (var u in alt.AllUrls)
                {
                    if (seen.Add(u))
                    {
                        videoBackups.Add(u);
                    }
                }
            }

            videoBackups.Sort((a, b) => RankMediaUrl(a).CompareTo(RankMediaUrl(b)));
        }

        // 原生数组只作为 JSON 解析不到时的兜底.
        if (video is null && native is not null)
        {
            var nativeVideos = native.Where(t => t.Kind == 0 && IsMediaUrl(t.BaseUrl, backup))
                .OrderByDescending(t => plan.Priority((int)t.Id))
                .ThenByDescending(t => t.Id)
                .ThenBy(t => RankMediaUrl(t.BaseUrl))
                .ToList();
            video = nativeVideos.FirstOrDefault();
            if (video is not null)
            {
                videoBackups = nativeVideos
                    .Where(t => t.Id == video.Id && !string.Equals(t.BaseUrl, video.BaseUrl, StringComparison.OrdinalIgnoreCase))
                    .Select(static t => t.BaseUrl)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        if (video is null)
        {
            return null;
        }

        // 原生数组可能不含 flac.audio 和 dolby.audio，统一从原始响应收集并按偏好排序全部音轨（每条保留全部 backupUrl）.
        var audioCandidates = CollectAllAudioCandidates(root, plan.Audio, backup);
        var audio = audioCandidates.Count > 0 ? audioCandidates[0].Track : default;
        var audioBackups = audioCandidates.Count > 0 ? audioCandidates[0].BackupUrls : [];

        if (audio.Url is null && native is not null)
        {
            var fallback = native.Where(t => t.Kind == 1 && IsMediaUrl(t.BaseUrl, backup))
                .OrderBy(t => RankMediaUrl(t.BaseUrl))
                .ThenByDescending(t => t.Bandwidth)
                .FirstOrDefault();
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
            VideoBackupUrls = videoBackups,
            Quality = (int)Math.Clamp(video.Id, 0, int.MaxValue),
            Width = video.Width,
            Height = video.Height,
            Bandwidth = video.Bandwidth,
            Codecs = string.IsNullOrEmpty(video.Codecs) ? null : video.Codecs,
            AudioTrack = audio,
            AudioBackupUrls = audioBackups,
            AudioCandidates = audioCandidates,
            Server = server,
        };
    }

    /// <summary>
    /// 播放地址优先级：0=官方镜像（upos-*-mirror*，支持换节点）→ 1=其他非 PCDN 官方域 → 2=节点绑定的 PCDN/mcdn.
    /// 此前直接判 EndsWith(".bilivideo.cn") 会把 *.mcdn.bilivideo.cn 错当成最高优先级官方镜像.
    /// </summary>
    internal static int RankMediaUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return 9;
        }

        var host = uri.IdnHost;
        if (MediaCdnSignature.IsBoundToHost(url)
            || host.Contains(".mcdn.", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".mountaintoys.cn", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".szbdyd.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".nexusedgeio.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".ahdohpiechei.com", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (host.StartsWith("upos-", StringComparison.OrdinalIgnoreCase)
            && host.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (host.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".bilivideo.cn", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".bilivideo.net", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".akamaized.net", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 2;
    }

    private static IEnumerable<(DashRepresentation Track, List<string> AllUrls)> ReadVideoEntries(JsonElement root, bool backup)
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
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var urls = CollectRankedUrls(item, backup);
            if (urls.Count == 0)
            {
                continue;
            }

            yield return (new DashRepresentation
            {
                BaseUrl = urls[0],
                Id = Number(item, "id"),
                Width = Number(item, "width"),
                Height = Number(item, "height"),
                Bandwidth = item.TryGetProperty("bandwidth", out var bw) && long.TryParse(bw.ToString(), out var rate) ? rate : 0,
                Codecs = item.TryGetProperty("codecs", out var cd) && cd.ValueKind == JsonValueKind.String ? cd.GetString() ?? "" : "",
            }, urls);
        }
    }

    private static List<DashAudioTrackCandidate> CollectAllAudioCandidates(JsonElement root, int preference, bool backup)
    {
        var dash = AudioTrackSelection.FindDash(root);
        if (dash.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var raw = new List<(int Id, long Rate, DashAudioTrack Track, List<string> Backups, int BestRank)>();

        void ScanGroup(JsonElement group, int defaultId)
        {
            if (group.ValueKind != JsonValueKind.Object || !group.TryGetProperty("audio", out var audio))
            {
                return;
            }

            if (audio.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in audio.EnumerateArray())
                {
                    ScanEntry(entry, defaultId);
                }
            }
            else
            {
                ScanEntry(audio, defaultId);
            }
        }

        void ScanEntry(JsonElement entry, int defaultId)
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var urls = CollectRankedUrls(entry, backup);
            if (urls.Count == 0)
            {
                return;
            }

            var id = entry.TryGetProperty("id", out var rawId) && int.TryParse(rawId.ToString(), out var value) ? value : defaultId;
            var rate = entry.TryGetProperty("bandwidth", out var bw) && long.TryParse(bw.ToString(), out var b) ? b : 0;
            var codecs = entry.TryGetProperty("codecs", out var cd) && cd.ValueKind == JsonValueKind.String ? cd.GetString() : null;
            var mime = entry.TryGetProperty("mimeType", out var mt) && mt.ValueKind == JsonValueKind.String
                ? mt.GetString()
                : (entry.TryGetProperty("mime_type", out var mt2) && mt2.ValueKind == JsonValueKind.String ? mt2.GetString() : null);
            var idStr = id > 0 ? id.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            var track = new DashAudioTrack(urls[0], idStr, rate, codecs, mime);
            raw.Add((id, rate, track, urls.Count > 1 ? urls.GetRange(1, urls.Count - 1) : [], RankMediaUrl(urls[0])));
        }

        ScanGroup(dash, 0);
        if (dash.TryGetProperty("flac", out var flac))
        {
            ScanGroup(flac, 30251);
        }

        if (dash.TryGetProperty("dolby", out var dolby))
        {
            ScanGroup(dolby, 30250);
        }

        // 先按用户音质偏好与码率排，同时同一偏好层级内非 PCDN 官方节点优先，保证首选音轨最稳定.
        var pref = AudioTrackSelection.Normalize(preference);
        static int AudioRank(int id, int prefIndex)
        {
            if (prefIndex > 0)
            {
                var target = prefIndex switch { 1 => 30251, 2 => 30250, 3 => 30280, 4 => 30232, 5 => 30216, _ => 0 };
                if (id == target)
                {
                    return 10;
                }
            }

            return id switch
            {
                30251 => prefIndex >= 3 ? 1 : 6,
                30250 => prefIndex >= 3 ? 1 : 5,
                30280 => 4,
                30232 => 3,
                30216 => 2,
                _ => 0,
            };
        }

        return raw
            .OrderByDescending(x => AudioRank(x.Id, pref))
            .ThenBy(x => x.BestRank)
            .ThenByDescending(x => x.Rate)
            .Select(static x => new DashAudioTrackCandidate(x.Track, x.Backups))
            .ToList();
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
    /// 从 dash 的一个流条目里收集所有合法 URL 并按官方镜像 → 普通官方域 → PCDN 排序，保留全部备用地址.
    /// </summary>
    private static List<string> CollectRankedUrls(JsonElement item, bool backupServer)
    {
        var urls = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "baseUrl", "base_url" })
        {
            if (item.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
                && node.GetString() is { Length: > 0 } value
                && IsMediaUrl(value, backupServer)
                && seen.Add(value))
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
                    if (backup.ValueKind == JsonValueKind.String
                        && backup.GetString() is { Length: > 0 } value
                        && IsMediaUrl(value, backupServer)
                        && seen.Add(value))
                    {
                        urls.Add(value);
                    }
                }
            }
        }

        urls.Sort((a, b) => RankMediaUrl(a).CompareTo(RankMediaUrl(b)));
        return urls;
    }
}
