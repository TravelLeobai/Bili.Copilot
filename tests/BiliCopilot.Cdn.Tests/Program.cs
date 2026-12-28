// Copyright (c) Bili Copilot. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Media;

var checks = 0;
void Check(bool ok, string name)
{
    if (!ok)
    {
        throw new InvalidOperationException(name);
    }

    checks++;
}

const string a = "a.bilivideo.com";
const string b = "b.bilivideo.com";
const string sample = "https://original.bilivideo.com/track.m4s?token=private";
var policy = new CdnPolicy(CdnReplaceMode.All, true, a, [a, b, "invalid.example"], true, false);
var probes = 0;
Task<CdnSample?> Probe(string url, bool audio, CancellationToken token)
{
    probes++;
    var host = new Uri(url).Host;
    Check(host != "invalid.example", "untrusted candidate");
    return Task.FromResult<CdnSample?>(new(host == (audio ? b : a) ? 80 : 15, 30));
}

Task<CdnRoute> Pick(CdnPolicy rule, string url = sample, bool audio = false, bool proxy = false)
    => rule.SelectAsync(url, null, proxy, audio, Probe, () => Task.FromResult(url), default);

var video = await Pick(policy);
var sound = await Pick(policy, audio: true);
Check(video.Url == sample.Replace("original", "a"), "video winner, original query");
Check(sound.Url == sample.Replace("original", "b"), "independent audio winner");
Check(!video.ToString().Contains("private") && !video.Detail.Contains("private"), "redaction");
Check(video.Alternates.Contains(sound.Url), "backup");
Check((await Pick(policy with { Auto = false, Manual = b })).Url == sound.Url, "manual");
var before = probes;
foreach (var mode in new[] { CdnReplaceMode.None, CdnReplaceMode.ProxyOnly, CdnReplaceMode.PcdnOnly })
{
    Check((await Pick(policy with { Mode = mode })).Url == sample, "mode bypass");
}

foreach (var bound in new[] { sample + "&os=mcdn", sample.Replace("original", "x.mcdn"), sample.Replace("track", "v1/resource/track") })
{
    Check((await Pick(policy, bound)).Url == bound, "host-bound signature");
}

Check(probes == before, "bypassed tracks not probed");
Check((await Pick(policy with { Mode = CdnReplaceMode.ProxyOnly }, proxy: true)).Url == video.Url, "proxy-only");
var port = sample.Replace(".com/", ".com:8080/");
Check((await Pick(policy with { Mode = CdnReplaceMode.PcdnOnly }, port)).Url == video.Url, "port rewrite");
Check((await Pick(policy with { Mode = CdnReplaceMode.PcdnOnly, FilterPort = false }, port)).Url == port, "port opt out");
var external = sample.Replace("original.bilivideo.com", "proxy.example");
Check((await Pick(policy, external, proxy: true)).Url == external, "preserve third-party proxy path");
var akamai = sample.Replace("original.bilivideo.com", "stream.akamaized.net");
Check((await Pick(policy with { Mode = CdnReplaceMode.PcdnOnly, Akamai = false }, akamai)).Url == akamai, "akamai bypass");
Check((await Pick(policy with { Mode = CdnReplaceMode.PcdnOnly, Akamai = true }, akamai)).Url == video.Url, "akamai opt in");
using var cancelled = new CancellationTokenSource();
cancelled.Cancel();
try
{
    await policy.SelectAsync(sample, null, false, false, Probe, () => Task.FromResult(sample), cancelled.Token);
    throw new InvalidOperationException("stale request succeeded");
}
catch (OperationCanceledException)
{
    checks++;
}

var fail = await policy.SelectAsync(sample, null, false, false, (_, _, _) => Task.FromResult<CdnSample?>(null), () => Task.FromResult(sample), default);
Check(fail.Url == sample && fail.Alternates.Length == 0, "failed candidates");
using var fixture = JsonDocument.Parse("""
    {"result":{"video_info":{"dash":{"audio":[{"id":30280,"url":"aac"},{"id":30232,"url":"standard"}],
    "dolby":{"audio":[{"id":30250,"url":"dolby"}]},"flac":{"audio":{"id":30251,"url":"lossless"}}}}}}
    """);
foreach (var (index, expected) in new[] { (0,"lossless"), (1,"lossless"), (2,"dolby"), (3,"aac"), (4,"standard"), (5,"aac") })
{
    var track = AudioTrackSelection.PickDash(fixture.RootElement, index, t => t.GetProperty("url").GetString());
    Check(track.Url == expected, $"preference {index}");
}

Check(AudioTrackSelection.Pick(new[] { "30280", "30251" }, s => s, 0) == "30251", "normal audio");
using var normal = JsonDocument.Parse("""
    {"data":{"dash":{"audio":[{"id":"30280","url":"aac"}],"dolby":{"audio":null},"flac":null}}}
    """);
Check(AudioTrackSelection.PickDash(normal.RootElement, 1, t => t.GetProperty("url").GetString()).Id == "30280", "missing lossless");
Check(AudioTrackSelection.PickDash(fixture.RootElement, 1, t => null).Url is null, "unusable unlock audio");
using var client = new HttpClient(new SampleHandler());
Check(await CdnPolicy.ProbeAsync(client, sample, "test", "https://example.org", false, default) is { Mbps: > 0 }, "valid range");
Check(await CdnPolicy.ProbeAsync(client, sample, "test", "https://example.org", true, default) is null, "truncated range");
var hd = new UnlockPlaybackPlan(1, true);
var max = new UnlockPlaybackPlan(1, false);
Check(max.Requests(80, false).SequenceEqual([120,112,80]), "auto UGC unchanged");
Check(max.Requests(127, false).SequenceEqual([127,112,80]), "auto UGC 8K unchanged");
Check(max.Requests(80, true).SequenceEqual([127]), "auto PGC unchanged");
Check(hd.Requests(80, true).SequenceEqual([116,112,80]), "PGC preferred qn independent of ordinary source");
Check(hd.Requests(0, true).SequenceEqual([116,112]), "no qn zero");
Check(hd.PickQuality([120,116,112,80]) == 116 && hd.PickQuality([120,112,80]) == 112, "choose official HD tracks");
Check(max.PickQuality([116,120,112]) == 120, "choose highest official track");
static QualityUnlockResult Response(int qn) => qn > 0
    ? new() { Success = true, Quality = qn, Video = "https://a.bilivideo.com/media" }
    : QualityUnlockResult.Failed("no address");

foreach (var pgc in new[] { true, false })
{
    foreach (var (first, second, expected, count) in new[] {
        (116,0,116,1), (112,0,112,1), (80,112,112,2), (80,0,80,2), (0,112,112,2), (0,0,80,3),
    })
    {
        var seen = new List<int>();
        var resolved = await hd.ResolveAsync(hd.Requests(80, pgc), qn =>
        {
            seen.Add(qn);
            return Task.FromResult(Response(qn == 116 ? first : qn == 112 ? second : 80));
        }, default);
        Check(resolved.Quality == expected && seen.SequenceEqual(new[] { 116,112,80 }.Take(count)), $"request order {pgc}/{first}/{second}");
    }
}

var onTimeout = await hd.ResolveAsync(hd.Requests(80, false),
    qn => qn == 116 ? Task.FromResult(Response(80)) : Task.FromCanceled<QualityUnlockResult>(new(true)), default);
Check(onTimeout.Quality == 80, "keep first working response on 112 timeout");
const string multi = """
    {"data":{"dash":{"video":[
    {"id":127,"baseUrl":""},
    {"id":120,"width":3840,"baseUrl":"https://a.bilivideo.com/4k"},
    {"id":112,"width":1920,"height":1080,"baseUrl":"https://a.bilivideo.com/high"},
    {"id":116,"width":1920,"height":1080,"bandwidth":7654321,"codecs":"hev1","baseUrl":"https://a.bilivideo.com/60"}],
    "audio":[{"id":30280,"baseUrl":"https://b.bilivideo.com/aac"}],
    "flac":{"audio":{"id":30251,"baseUrl":"https://b.bilivideo.com/flac"}}}}}
    """;
using var mixed = JsonDocument.Parse(multi);
var nativeAvailable = NativeDashParser.TryParse(multi, out var parsed);
Console.WriteLine($"Native parser {nativeAvailable}, {parsed.Count} tracks.");
if (args.Contains("--require-native"))
{
    Check(nativeAvailable && parsed.Any(x => x.Id == 116), "native library available");
}
var nativeTracks = nativeAvailable ? parsed : new DashRepresentation[]
{
    new() { Id = 127 },
    new() { Id = 120, BaseUrl = "https://a.bilivideo.com/4k", Width = 3840 },
    new() { Id = 112, BaseUrl = "https://a.bilivideo.com/high", Width = 1920 },
    new() { Id = 116, BaseUrl = "https://a.bilivideo.com/60", Width = 1920, Bandwidth = 7654321, Codecs = "hev1" },
};
foreach (var tracks in new IReadOnlyList<DashRepresentation>?[] { null, nativeTracks })
{
    var selected = UnlockDashSelection.Select(mixed.RootElement, tracks, hd, false, "test");
    Check(selected is { Quality: 116, Width: 1920, Bandwidth: 7654321, Codecs: "hev1", Video: "https://a.bilivideo.com/60" }, "116 exact URL and metadata");
    Check(selected is { AudioId: "30251", Audio: "https://b.bilivideo.com/flac" }, "independent lossless audio");
    Check(UnlockDashSelection.Select(mixed.RootElement, tracks, max, false, "test") is { Quality: 120, Width: 3840 }, "highest with usable URL");
    using var no60 = JsonDocument.Parse(multi.Replace("https://a.bilivideo.com/60", ""));
    Check(UnlockDashSelection.Select(no60.RootElement, tracks?.Where(t => t.Id != 116).ToArray(), hd, false, "test")
        is { Quality: 112, Video: "https://a.bilivideo.com/high" }, "112 preferred over 4K when 116 missing");
}
using var pgcFixture = JsonDocument.Parse("""
    {"data":{"result":{"video_info":{"dash":{"video":[{"id":"116","base_url":"https://invalid.example/t",
    "backup_url":["https://a.bilivideo.com/alternative"]}],"dolby":{"audio":[{"id":30250,"base_url":"https://b.bilivideo.com/dolby"}]}}}}}}
    """);
Check(UnlockDashSelection.Select(pgcFixture.RootElement, null, hd, true, "test")
    is { Quality: 116, Video: "https://a.bilivideo.com/alternative", AudioId: "30250" }, "nested PGC backup");
var mcdn = "https://x.mcdn.bilivideo.cn/v1/resource/bound?mcdnid=bound";
var signedRoute = await (policy with { Mode = CdnReplaceMode.PcdnOnly }).SelectAsync(
    mcdn, [sample, mcdn], false, false, Probe, () => Task.FromResult(mcdn), default);
Check(signedRoute.Url == video.Url && signedRoute.Detail.Contains("独立备用"), "PCDN uses separate backup");
Check(!signedRoute.Alternates.Any(u => u.Contains("mcdnid")) && !signedRoute.Detail.Contains("private"), "never copy PCDN query");
var unchanged = await policy.SelectAsync(mcdn, [mcdn], false, false, Probe, () => Task.FromResult(mcdn), default);
Check(unchanged.Url == mcdn && unchanged.Alternates.Length == 0, "no unsigned mirror");
var exactBackup = "https://a.bilivideo.com/real?key=redacted";
Check((await policy.SelectAsync(sample, [exactBackup], false, false, Probe, () => Task.FromResult(sample), default))
    .Url == exactBackup, "prefer independent supplied URLs for same host");

CdnPlayback Play(CdnPolicy config, bool enabled = true)
    => new(config, enabled, hd, Probe, (url, _, _) => Task.FromResult((url ?? "", true)));
var protectedPlayback = Play(policy);
var priorCount = probes;
var original = protectedPlayback.PreserveUnlock(sample, mcdn, "30251");
Check(original == (sample, mcdn) && !protectedPlayback.CanSwitch && protectedPlayback.Unlocked, "unlock always wins");
Check(protectedPlayback.Video.Summary.Contains("画质解锁优先") && protectedPlayback.AudioDetail.Contains("无损"), "unlock status");
Check(probes == priorCount && !Play(policy).CanReuse(protectedPlayback), "unlock skip probes and switches");
var fallbackPlayback = Play(policy);
fallbackPlayback.PreserveUnlock(sample, sample, "30280", true);
Check(fallbackPlayback.Audio.Summary.Contains("回退") && fallbackPlayback.AudioDetail.EndsWith("高码率 AAC"), "unlock audio fallback status");

var twoTracks = Play(policy, false);
twoTracks.VideoQuality = 116;
var pickedUrls = await twoTracks.SelectAsync(sample, null, sample, null, "30280", false, default);
Check(pickedUrls == (video.Url, sound.Url) && twoTracks.CanSwitch, "both routes reach final source");
Check(!Play(policy).CanReuse(twoTracks), "new unlock preference takes priority over pending switch");
Check(!Play(policy with { Auto = false }, false).CanReuse(twoTracks), "new manual node takes priority");
var rotated = Play(policy, false);
Check(rotated.CanReuse(twoTracks), "unchanged settings");
var nextUrls = rotated.Switch(twoTracks);
Check(nextUrls.Item1 != pickedUrls.Item1 && nextUrls.Item2 != pickedUrls.Item2, "rotate both tracks");
Check(rotated.VideoQuality == 116 && rotated.AudioId == "30280", "rotation preserves quality");
Check(!rotated.Video.Detail.Contains("?") && !rotated.Audio.Detail.Contains("?"), "status never logs query");
// 实机故障：两档 AAC 全部只有 DNS 不可达的绑节点地址，最低档另有一条可用的官方备份。
var choices = AudioTrackSelection.Candidates([
    new("30216", mcdn, [sample]),
    new("30280", mcdn, [mcdn]),
    new("30232", mcdn, [mcdn]),
], 0);
Check(choices.Select(t => t.Id).SequenceEqual(["30280","30232","30216"]), "audio priority before reachability");
foreach (var mode in new[] { CdnReplaceMode.All, CdnReplaceMode.PcdnOnly, CdnReplaceMode.None })
{
    var checkedUrls = 0;
    var recovery = new CdnPlayback(policy with { Mode = mode }, false, max, Probe, (url, backups, _) =>
    {
        checkedUrls++;
        var ok = (backups ?? []).Prepend(url).FirstOrDefault(u => u == sample);
        return Task.FromResult((ok ?? url ?? "", ok is not null));
    });
    var result = await recovery.SelectAsync(sample, null, mcdn, [mcdn], "30280", false, default, choices.Skip(1));
    Check(result.Item1 == (mode == CdnReplaceMode.All ? video.Url : sample), "do not reload working video");
    Check(result.Item2 == (mode == CdnReplaceMode.None ? sample : sound.Url), "use valid unsigned audio backup");
    Check(recovery.AudioId == "30216" && recovery.Audio.Summary.Contains("回退至低码率 AAC")
        && recovery.Audio.Detail.Contains("高码率 AAC主备地址均不可达"), "show actual fallback quality");
    Check(!recovery.NeedsOfficialFallback, "other AAC renditions take precedence over official MP4");
    Check(checkedUrls >= 3, "checked other renditions after failure");
    var direct = await recovery.FindAudioAsync(choices, default);
    Check(direct.Track?.Id == "30216" && direct.Url == sample, "direct fallback for missing unlock audio");
}

var available = new CdnPlayback(policy, false, hd, Probe, (url, _, _) => Task.FromResult((url ?? "", true)));
await available.SelectAsync(sample, null, mcdn, [mcdn], "30280", false, default, choices.Skip(1));
Check(available.Audio.Url == mcdn && available.AudioId == "30280", "reachable bound track never downgraded");
var noAudio = new CdnPlayback(policy, false, hd, Probe, (url, _, _) => Task.FromResult((url ?? "", false)));
await noAudio.SelectAsync(sample, null, mcdn, [mcdn], "30280", false, default, choices.Skip(1));
Check(noAudio.Audio.Url == mcdn && noAudio.AudioId == "30280" && noAudio.Audio.Detail.Contains("未找到通过验活"), "all unreachable preserve original");
Check(!protectedPlayback.NeedsOfficialFallback && !fallbackPlayback.NeedsOfficialFallback, "never override unlocked video");
Check(!available.NeedsOfficialFallback && noAudio.NeedsOfficialFallback && !noAudio.VideoUnavailable, "only exhausted audio triggers fallback");
var allOffline = new CdnPlayback(policy, false, max, Probe, (url, _, _) => Task.FromResult((url ?? "", false))) { VideoQuality = 80 };
await allOffline.SelectAsync(mcdn, null, mcdn, null, "30280", false, default, choices.Skip(1));
Check(allOffline.VideoUnavailable && allOffline.AudioUnavailable && allOffline.NeedsOfficialFallback, "both DASH tracks lost");
var muxed = allOffline.UseOfficialMp4(sample, 64, new(18.6, 98));
Check(muxed == (sample, (string?)null) && allOffline.IsMuxed && !allOffline.CanSwitch && !allOffline.NeedsOfficialFallback, "no second audio or rotation for mp4");
Check(allOffline.VideoQuality == 64 && allOffline.AudioId is null && allOffline.AudioDetail.Contains("内嵌")
    && allOffline.Video.Detail.Contains("qn=80 → 实际 qn=64") && !allOffline.Video.Summary.Contains("private"), "report actual MP4 quality");
await OfficialMp4Probe.VerifyAsync(Check);
await LocalCdnProbe.VerifyAsync(Check);
Console.WriteLine($"Passed {checks} checks.");

sealed class SampleHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var end = request.Headers.Range!.Ranges.Single().To!.Value;
        var content = new ByteArrayContent(new byte[end == 131071 ? 131072 : 2]);
        content.Headers.ContentRange = new ContentRangeHeaderValue(0, end, 500000);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
    }
}
