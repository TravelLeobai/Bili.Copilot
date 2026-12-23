using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using Richasy.BiliKernel.Authenticator;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Http;
using Richasy.BiliKernel.Models;
using Richasy.BiliKernel.Models.Authorization;
using Richasy.BiliKernel.Models.Media;
using Richasy.BiliKernel.Services.Media;
using Richasy.BiliKernel.Services.Search;
using static Native;

var cookie = Environment.GetEnvironmentVariable("BILICOPILOT_AB_COOKIE") ?? "buvid3=1";
var keyword = "原神";
var bvid = "BV1pAyczKEz7";
var rounds = 7;

var http = new BiliHttpClient();
var clientField = typeof(BiliHttpClient).GetField("_client", BindingFlags.NonPublic | BindingFlags.Instance);
if (clientField is not null)
{
    var handler = new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        ConnectCallback = async (ctx, ct) =>
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(ctx.DnsEndPoint, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        },
    };
    clientField.SetValue(http, new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) });
}

var cookies = new StaticCookiesResolver(cookie);
var tokens = new StaticTokenResolver();
var auth = new BiliAuthenticator(cookies, tokens);
var search = new SearchService(http, auth);
var player = new PlayerService(http, auth, tokens);

// 预热 WBI key / 连接池，不计入采样.
await search.GetTotalHotSearchAsync(10);
await search.GetComprehensiveSearchResultAsync(keyword, 1);
await player.GetVideoPageDetailAsync(new MediaIdentifier(bvid, string.Empty, null));

var csHot = new List<double>();
var csSuggest = new List<double>();
var csSearch = new List<double>();
var csDetail = new List<double>();
var rsHot = new List<double>();
var rsSuggest = new List<double>();
var rsSearch = new List<double>();
var rsDetail = new List<double>();

for (var i = 0; i < rounds; i++)
{
    var sw = Stopwatch.StartNew();
    var csHotResult = await search.GetTotalHotSearchAsync(10);
    csHot.Add(sw.Elapsed.TotalMilliseconds);
    if (i == 0)
    {
        Console.WriteLine($"C# hot count={csHotResult.Count}");
    }

    try
    {
        sw.Restart();
        var csSuggestResult = await search.GetSearchSuggestsAsync(keyword);
        csSuggest.Add(sw.Elapsed.TotalMilliseconds);
        if (i == 0)
        {
            Console.WriteLine($"C# suggest count={csSuggestResult?.Count ?? -1}");
        }
    }
    catch
    {
        // 无 token 时 gRPC 联想词可能不可用；保留样本数说明.
    }

    sw.Restart();
    var csSearchResult = await search.GetComprehensiveSearchResultAsync(keyword, 1);
    csSearch.Add(sw.Elapsed.TotalMilliseconds);
    if (i == 0)
    {
        Console.WriteLine($"C# search count={csSearchResult.Videos.Count}");
    }

    sw.Restart();
    _ = await player.GetVideoPageDetailAsync(new MediaIdentifier(bvid, string.Empty, null));
    csDetail.Add(sw.Elapsed.TotalMilliseconds);

    var c = Marshal.StringToCoTaskMemUTF8(cookie);
    var k = Marshal.StringToCoTaskMemUTF8(keyword);
    var b = Marshal.StringToCoTaskMemUTF8(bvid);
    try
    {
        sw.Restart();
        var p = bilicopilot_kernel_hot_search(c, 10);
        sw.Stop();
        rsHot.Add(sw.Elapsed.TotalMilliseconds);
        bilicopilot_kernel_free(p);

        sw.Restart();
        p = bilicopilot_kernel_search_suggest(c, k);
        sw.Stop();
        rsSuggest.Add(sw.Elapsed.TotalMilliseconds);
        bilicopilot_kernel_free(p);

        sw.Restart();
        p = bilicopilot_kernel_search_video(c, k, 1, 0);
        sw.Stop();
        rsSearch.Add(sw.Elapsed.TotalMilliseconds);
        bilicopilot_kernel_free(p);

        sw.Restart();
        p = bilicopilot_kernel_video_info(c, b);
        sw.Stop();
        rsDetail.Add(sw.Elapsed.TotalMilliseconds);
        bilicopilot_kernel_free(p);
    }
    finally
    {
        Marshal.FreeCoTaskMem(c);
        Marshal.FreeCoTaskMem(k);
        Marshal.FreeCoTaskMem(b);
    }
}

Report("C# hot_search", csHot);
Report("Rust hot_search", rsHot);
Report("C# suggest", csSuggest);
Report("Rust suggest", rsSuggest);
Report("C# search(video)", csSearch);
Report("Rust search(video)", rsSearch);
Report("C# video_detail", csDetail);
Report("Rust video_info", rsDetail);

static void Report(string name, List<double> samples)
{
    var s = samples.OrderBy(x => x).ToList();
    var p50 = s[s.Count / 2];
    var p95 = s[Math.Min(s.Count - 1, (int)Math.Ceiling(s.Count * 0.95) - 1)];
    Console.WriteLine($"{name}: n={s.Count} p50={p50:F1}ms p95={p95:F1}ms min={s[0]:F1}ms max={s[^1]:F1}ms");
}

sealed class StaticCookiesResolver(string cookie) : IBiliCookiesResolver
{
    public string GetCookieString() => cookie;
    public IDictionary<string, string> GetCookies() => new Dictionary<string, string>();
    public void SaveCookies(IDictionary<string, string> cookies) { }
    public void RemoveCookies() { }
}

sealed class StaticTokenResolver : IBiliTokenResolver
{
    public BiliToken? GetToken() => null;
    public void SaveToken(BiliToken token) { }
    public void RemoveToken() { }
}

static partial class Native
{
    [DllImport("bilicopilot_native", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr bilicopilot_kernel_hot_search(IntPtr cookie, int limit);

    [DllImport("bilicopilot_native", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr bilicopilot_kernel_search_suggest(IntPtr cookie, IntPtr term);

    [DllImport("bilicopilot_native", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr bilicopilot_kernel_search_video(IntPtr cookie, IntPtr keyword, int page, int sort);

    [DllImport("bilicopilot_native", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr bilicopilot_kernel_video_info(IntPtr cookie, IntPtr bvid);

    [DllImport("bilicopilot_native", CallingConvention = CallingConvention.Cdecl)]
    public static extern void bilicopilot_kernel_free(IntPtr ptr);
}
