// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services;

/// <summary>只属于当前解析请求的两轨结果，避免预取、并发窗口和上一次播放互相覆盖。</summary>
internal sealed class CdnPlayback(
    CdnPolicy policy,
    bool unlockEnabled,
    UnlockPlaybackPlan plan,
    Func<string, bool, CancellationToken, Task<CdnSample?>> probe,
    Func<string?, IEnumerable<string>?, CancellationToken, Task<(string Url, bool Reachable)>> fallback)
{
    internal CdnPolicy Policy { get; } = policy;
    internal bool UnlockEnabled { get; } = unlockEnabled;
    internal UnlockPlaybackPlan Plan { get; } = plan;
    internal int VideoQuality { get; set; }
    internal int Preference => Plan.Audio;
    internal CdnRoute Video { get; private set; } = CdnRoute.Direct(null, "");
    internal CdnRoute Audio { get; private set; } = CdnRoute.Direct(null, "");
    internal string? AudioId { get; private set; }
    internal DashAudioTrack? ExternalAudio { get; set; }
    internal bool Unlocked { get; private set; }
    internal bool FromProxy { get; private set; }
    internal bool VideoUnavailable { get; private set; }
    internal bool AudioUnavailable { get; private set; }
    internal bool IsMuxed { get; private set; }
    internal bool NeedsOfficialFallback => !Unlocked && !FromProxy && !IsMuxed && (VideoUnavailable || AudioUnavailable);
    internal string AudioDetail => $"音质偏好：{AudioTrackSelection.Options[Preference]} · 实际音轨："
        + (IsMuxed ? "MP4 内嵌音轨" : string.IsNullOrEmpty(Audio.Url) ? "无独立音轨" : AudioTrackSelection.Label(AudioId));

    internal (string?, string?) PreserveUnlock(
        string? video, string? audio, string? audioId, bool fallbackAudio = false,
        IEnumerable<string>? videoAlternates = null, IEnumerable<string>? audioAlternates = null)
    {
        Unlocked = true;
        AudioId = audioId;
        const string videoReason = "画质解锁优先，跳过替换";
        var videoAlt = CleanAlternates(videoAlternates, video);
        var audioAlt = CleanAlternates(audioAlternates, audio);
        Video = new CdnRoute(
            video,
            string.IsNullOrEmpty(video) ? "无独立轨道" : $"{videoReason} · {CdnRoute.Host(video)}",
            "画质解锁返回的地址（保留备用候选，打开失败可换线）",
            videoAlt);
        Audio = new CdnRoute(
            audio,
            string.IsNullOrEmpty(audio)
                ? (fallbackAudio ? "解锁音轨不可用，回退常规音轨 · 无独立轨道" : "无独立轨道")
                : $"{(fallbackAudio ? "解锁音轨不可用，回退常规音轨" : videoReason)} · {CdnRoute.Host(audio)}",
            "画质解锁返回的地址（保留备用候选，打开失败可换线）",
            audioAlt);
        return (video, audio);
    }

    private static string[] CleanAlternates(IEnumerable<string>? alternates, string? selected)
        => (alternates ?? [])
            .Where(url => !string.IsNullOrWhiteSpace(url)
                && !string.Equals(url, selected, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    internal (string?, string?) UseOfficialMp4(string url, int actual, CdnSample sample)
    {
        var failed = VideoUnavailable ? (AudioUnavailable ? "音视频轨" : "视频轨") : "音频轨";
        var reason = $"DASH {failed}验活失败，改用官方 MP4 · 请求 qn={VideoQuality} → 实际 qn={actual}";
        Video = new(url, $"官方 MP4 · qn={actual} · {CdnRoute.Host(url)} · {sample.Mbps:F2} Mbps · {sample.FirstByteMs} ms",
            $"{reason}\n原视频轨：{Video.Summary}\n{Video.Detail}", []);
        Audio = new(null, "官方 MP4 内嵌音频", $"{reason}\n原音频轨：{Audio.Summary}\n{Audio.Detail}", []);
        VideoQuality = actual;
        AudioId = null;
        ExternalAudio = null;
        IsMuxed = true;
        return (url, null);
    }

    internal bool CanSwitch => !IsMuxed && (Video.Alternates.Length > 0 || Audio.Alternates.Length > 0);

    internal CdnPlayback CreateProbeCopy()
        => new(Policy, UnlockEnabled, Plan, probe, fallback);

    internal void ApplyFrom(CdnPlayback source)
    {
        Video = source.Video;
        Audio = source.Audio;
        AudioId = source.AudioId;
        ExternalAudio = source.ExternalAudio;
        Unlocked = source.Unlocked;
        FromProxy = source.FromProxy;
        VideoUnavailable = source.VideoUnavailable;
        AudioUnavailable = source.AudioUnavailable;
        IsMuxed = source.IsMuxed;
        VideoQuality = source.VideoQuality;
    }

    internal bool CanReuse(CdnPlayback previous)
        => previous.CanSwitch && UnlockEnabled == previous.UnlockEnabled
            && (previous.Unlocked || (Plan == previous.Plan
                && Policy.Mode == previous.Policy.Mode && Policy.Auto == previous.Policy.Auto
                && (Policy.Auto || Policy.Manual == previous.Policy.Manual)
                && Policy.FilterPort == previous.Policy.FilterPort && Policy.Akamai == previous.Policy.Akamai));

    internal (string?, string?) Switch(CdnPlayback previous)
    {
        static CdnRoute Next(CdnRoute route)
        {
            if (route.Alternates.Length == 0)
            {
                return route;
            }

            var next = route.Alternates[0];
            return new CdnRoute(next, $"切换至 {CdnRoute.Host(next)}", route.Detail,
                route.Alternates.Skip(1).Append(route.Url!).ToArray());
        }

        ExternalAudio = previous.ExternalAudio;
        VideoQuality = previous.VideoQuality;
        Unlocked = previous.Unlocked;
        Video = Next(previous.Video);
        Audio = Next(previous.Audio);
        AudioId = previous.AudioId;
        FromProxy = previous.FromProxy;
        return (Video.Url, Audio.Url);
    }

    // 同档主备地址全部不可达时，按用户偏好从其余档位中寻找真实可用的音轨。
    // 不重取视频，也不把节点绑定的音频签名复制到另一台主机。
    internal async Task<(AudioCandidate? Track, string? Url)> FindAudioAsync(
        IEnumerable<AudioCandidate> candidates, CancellationToken token)
    {
        var results = await Task.WhenAll(candidates.Take(5).Select(async track =>
        {
            var result = await fallback(track.BaseUrl, track.BackupUrls, token);
            return (Track: track, result.Url, result.Reachable);
        }));
        token.ThrowIfCancellationRequested();
        var best = results.FirstOrDefault(r => r.Reachable);
        return (best.Track, best.Url);
    }

    internal async Task<(string?, string?)> SelectAsync(
        string? video, IEnumerable<string>? videoBackups, string? audio, IEnumerable<string>? audioBackups,
        string? audioId, bool proxy, CancellationToken token, IEnumerable<AudioCandidate>? otherAudio = null)
    {
        AudioId = audioId;
        FromProxy = proxy;
        VideoUnavailable = !proxy && string.IsNullOrWhiteSpace(video);
        AudioUnavailable = false;
        async Task<string> DirectAsync(string? url, IEnumerable<string>? backups, bool isAudio)
        {
            if (proxy)
            {
                return url ?? string.Empty;
            }

            var result = await fallback(url, backups, token);
            if (isAudio)
            {
                AudioUnavailable = !result.Reachable;
            }
            else
            {
                VideoUnavailable = !result.Reachable;
            }

            return result.Url;
        }

        Task<CdnRoute> Pick(string? url, IEnumerable<string>? backups, bool isAudio)
            => Policy.SelectAsync(url, backups, proxy, isAudio, probe, () => DirectAsync(url, backups, isAudio), token);

        async Task<CdnRoute> PickAudioAsync()
        {
            var first = await Pick(audio, audioBackups, true);
            if (!AudioUnavailable || otherAudio is null)
            {
                return first;
            }

            var replacement = await FindAudioAsync(otherAudio, token);
            if (replacement.Track is not { } track || replacement.Url is null)
            {
                return first with { Detail = first.Detail + "\n未找到通过验活的音轨，保留原始地址" };
            }

            AudioUnavailable = false;
            AudioId = track.Id;
            var selected = await Policy.SelectAsync(track.BaseUrl, track.BackupUrls, false, true, probe,
                () => Task.FromResult(replacement.Url), token);
            return selected with
            {
                Summary = $"回退至{AudioTrackSelection.Label(track.Id)} · {selected.Summary}",
                Detail = $"{AudioTrackSelection.Label(audioId)}主备地址均不可达，保留视频轨\n{selected.Detail}",
            };
        }

        var tracks = await Task.WhenAll(Pick(video, videoBackups, false), PickAudioAsync());
        token.ThrowIfCancellationRequested();
        Video = tracks[0];
        Audio = tracks[1];
        return (Video.Url, Audio.Url);
    }
}
