// Copyright (c) Bili Copilot. All rights reserved.

using System.Net;
using System.Net.Sockets;
using System.Text;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;

internal static class LocalCdnProbe
{
    // 所有 HTTP 连接只到本机，使用独立的真实 TCP 流测两个节点、两条轨。
    internal static async Task VerifyAsync(Action<bool, string> check)
    {
        const string videoHost = "video.bilivideo.com";
        const string audioHost = "audio.bilivideo.com";
        const string video = $"http://{videoHost}/v";
        const string audio = $"http://{audioHost}/a";
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var http = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            UseProxy = false,
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(listener.LocalEndpoint, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        });

        var peers = Enumerable.Range(0, 4).Select(_ => ServeAsync(listener, stop.Token)).ToArray();
        var policy = new CdnPolicy(CdnReplaceMode.All, true, videoHost, [videoHost, audioHost], true, false);
        var playback = new CdnPlayback(policy, false, new(3, true),
            (url, isAudio, token) => CdnPolicy.ProbeAsync(http, url, "cdn-test", "https://example.org/", isAudio, token),
            (_, _, _) => throw new InvalidOperationException("unexpected fallback"));
        var selected = await playback.SelectAsync(
            video, [$"http://{audioHost}/v"], audio, [$"http://{videoHost}/a"], "30280", false, stop.Token);

        var samples = await Task.WhenAll(peers);
        check(samples.Count(n => n == 131072) == 2 && samples.Count(n => n == 65536) == 2, "real HTTP byte ranges");
        check(selected == (video, audio), "independent winners after network reads");
        check(playback.Video.Alternates.Single() == $"http://{audioHost}/v"
            && playback.Audio.Alternates.Single() == $"http://{videoHost}/a", "independent alternate URLs");
        check(playback.Video.Detail.Contains("2/2") && playback.Audio.Detail.Contains("2/2"), "both successful samples logged");
        Console.WriteLine($"Loopback: {playback.Video.Summary} / {playback.Audio.Summary}");
    }

    private static async Task<int> ServeAsync(TcpListener listener, CancellationToken token)
    {
        using var connection = await listener.AcceptTcpClientAsync(token);
        await using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var first = await reader.ReadLineAsync(token);
        var video = first == "GET /v HTTP/1.1";
        if (!video && first != "GET /a HTTP/1.1")
        {
            throw new InvalidDataException("unexpected request line");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
        {
            var pair = line.Split(':', 2);
            headers.Add(pair[0], pair[1].Trim());
        }

        var size = video ? 131072 : 65536;
        if (headers["Range"] != $"bytes=0-{size - 1}" || headers["User-Agent"] != "cdn-test"
            || headers["Referer"] != "https://example.org/" || headers.ContainsKey("Cookie"))
        {
            throw new InvalidDataException("incorrect media request headers");
        }

        var isVideoHost = headers["Host"] == "video.bilivideo.com";
        if (video != isVideoHost)
        {
            await Task.Delay(300, token);
        }

        var response = $"HTTP/1.1 206 Partial Content\r\nContent-Type: {(video ? "video" : "audio")}/mp4\r\n"
            + $"Content-Length: {size}\r\nContent-Range: bytes 0-{size - 1}/999999\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token);
        await stream.WriteAsync(new byte[size], token);
        return size;
    }
}
