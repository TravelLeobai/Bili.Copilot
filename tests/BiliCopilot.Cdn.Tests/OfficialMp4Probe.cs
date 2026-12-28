// Copyright (c) Bili Copilot. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using BiliCopilot.UI.Services;

internal sealed class OfficialMp4Probe : HttpMessageHandler
{
    private const string Fixture = """
        {"code":0,"data":{"format":"mp4720","quality":64,"timelength":120000,"is_preview":false,
           "durl":[{"url":"https://untrusted.example.com/movie.mp4","length":120000,
            "backup_url":["https://node.bilivideo.com/movie.mp4?token=private"]}]}}
        """;
    private string _response = Fixture;
    private int _samples;
    private string? _apiQuery;

    internal static async Task VerifyAsync(Action<bool, string> check)
    {
        var handler = new OfficialMp4Probe();
        using var client = new HttpClient(handler);
        Task<(string Url, int Quality, CdnSample Sample)?> Pick(string id = "BV1234567890", string cid = "123", CancellationToken token = default)
            => OfficialMp4Fallback.TryGetAsync(client, id, cid, 80, "BiliCopilot-Test", "https://www.bilibili.com/", token);

        check(await Pick("av1&x=2") is null && await Pick(cid: "1?x") is null && handler._apiQuery is null, "no injected id or cid");
        var result = await Pick();
        check(result is { Quality: 64 } && CdnRoute.Host(result.Value.Url) == "node.bilivideo.com" && handler._samples == 1, "probe trusted backup");
        check(handler._apiQuery is "?bvid=BV1234567890&cid=123&qn=80&fnval=4048&fnver=0&fourk=1&platform=html5", "BVID request and quality");
        check(await Pick("av222") is not null && handler._apiQuery!.StartsWith("?avid=222&"), "AV request");
        var count = handler._samples;
        foreach (var invalid in new[]
        {
            "{}",
            "broken-json",
            Fixture.Replace("\"code\":0", "\"code\":-1"),
            Fixture.Replace("false", "true"),
            Fixture.Replace("false", "1"),
            Fixture.Replace("\"length\":120000", "\"length\":12000"),
            Fixture.Replace("mp4720", "dash"),
            Fixture.Replace("\"durl\":[", "\"durl\":[{},"),
            Fixture.Replace("https://node", "http://node"),
            Fixture.Replace("node.bilivideo.com", "evil.bilivideo.com.example.org"),
            Fixture.Replace("node.bilivideo.com", "guest@node.bilivideo.com"),
        })
        {
            handler._response = invalid;
            check(await Pick() is null && handler._samples == count, "reject unsuitable MP4 before probe");
        }

        try
        {
            await Pick(token: new CancellationToken(true));
            check(false, "propagate cancellation");
        }
        catch (OperationCanceledException)
        {
            check(true, "propagate cancellation");
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var uri = request.RequestUri!;
        if (request.Headers.Contains("Cookie") || request.Headers.Authorization is not null)
        {
            throw new Exception("unexpected credentials");
        }

        if (uri.Host == "api.bilibili.com")
        {
            _apiQuery = uri.Query;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_response) });
        }

        if (uri.Host != "node.bilivideo.com" || request.Headers.Range?.Ranges.Single().To != 131071)
        {
            throw new Exception("unexpected media host or range");
        }
        _samples++;
        var content = new ByteArrayContent(new byte[131072]);
        content.Headers.ContentRange = new ContentRangeHeaderValue(0, 131071, 1999999);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
    }
}
