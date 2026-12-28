// Copyright (c) Bili Copilot. All rights reserved.

using System.Text.Json;

namespace BiliCopilot.UI.Services;

internal readonly record struct DashAudioTrack(string? Url, string? Id, long Bandwidth, string? Codecs, string? MimeType);

internal sealed record AudioCandidate(string Id, string? BaseUrl, IEnumerable<string>? BackupUrls);

internal static class AudioTrackSelection
{
    internal static readonly string[] Options = ["自动最高", "Hi-Res 无损优先", "杜比优先", "高码率 AAC", "标准 AAC", "低码率 AAC"];
    private static readonly int[] PreferredIds = [0, 30251, 30250, 30280, 30232, 30216];

    internal static int Normalize(int index) => index >= 0 && index < Options.Length ? index : 0;

    internal static string Label(string? id) => id switch
    {
        "30251" => "Hi-Res 无损",
        "30250" => "杜比",
        "30280" => "高码率 AAC",
        "30232" => "标准 AAC",
        "30216" => "低码率 AAC",
        null or "" => "未标明",
        _ => $"ID {id}",
    };

    private static int Rank(int id, int index)
    {
        if (index > 0 && PreferredIds[index] == id)
        {
            return 10;
        }

        return id switch
        {
            30251 => index >= 3 ? 1 : 6,
            30250 => index >= 3 ? 1 : 5,
            30280 => 4,
            30232 => 3,
            30216 => 2,
            _ => 0,
        };
    }

    internal static T? Pick<T>(IEnumerable<T>? tracks, Func<T, string> id, int preference)
        => tracks is null ? default : tracks.OrderByDescending(t =>
            Rank(int.TryParse(id(t), out var value) ? value : 0, Normalize(preference))).FirstOrDefault();

    internal static AudioCandidate[] Candidates(IEnumerable<AudioCandidate>? tracks, int preference)
        => (tracks ?? []).Where(t => !string.IsNullOrWhiteSpace(t.BaseUrl))
            .OrderByDescending(t => Rank(int.TryParse(t.Id, out var id) ? id : 0, Normalize(preference))).ToArray();

    internal static JsonElement FindDash(JsonElement root)
    {
        foreach (var key in new[] { "data", "result", "video_info", "dash" })
        {
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var nested)
                && nested.ValueKind == JsonValueKind.Object)
            {
                root = nested;
            }
        }

        return root;
    }

    internal static DashAudioTrack PickDash(JsonElement root, int preference, Func<JsonElement, string?> getUrl)
    {
        var dash = FindDash(root);
        var tracks = new List<(int Id, long Rate, string Url, JsonElement Entry)>();
        void Collect(JsonElement group, int defaultId)
        {
            if (group.ValueKind != JsonValueKind.Object || !group.TryGetProperty("audio", out var audio))
            {
                return;
            }

            if (audio.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in audio.EnumerateArray())
                {
                    Add(entry, defaultId);
                }
            }
            else
            {
                Add(audio, defaultId);
            }
        }

        void Add(JsonElement entry, int defaultId)
        {
            if (entry.ValueKind != JsonValueKind.Object || getUrl(entry) is not { Length: > 0 } url)
            {
                return;
            }

            var id = entry.TryGetProperty("id", out var raw) && int.TryParse(raw.ToString(), out var value) ? value : defaultId;
            var rate = entry.TryGetProperty("bandwidth", out var bw) && long.TryParse(bw.ToString(), out var b) ? b : 0;
            tracks.Add((id, rate, url, entry));
        }

        Collect(dash, 0);
        if (dash.ValueKind == JsonValueKind.Object)
        {
            if (dash.TryGetProperty("flac", out var flac))
            {
                Collect(flac, 30251);
            }

            if (dash.TryGetProperty("dolby", out var dolby))
            {
                Collect(dolby, 30250);
            }
        }

        var best = tracks.OrderByDescending(t => Rank(t.Id, Normalize(preference))).ThenByDescending(t => t.Rate).FirstOrDefault();
        if (best.Url is null)
        {
            return default;
        }

        string? Read(string name) => best.Entry.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;
        return new(best.Url, best.Id > 0 ? best.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
            best.Rate, Read("codecs"), Read("mimeType") ?? Read("mime_type"));
    }
}
