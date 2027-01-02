// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Authorization;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 给"观看兴趣分析"取样本视频的字幕节选。
/// <para>
/// 顺序是：先要上传字幕，没有就用 B 站自动生成的 AI 字幕，两者都没有就跳过这个视频。
/// B 站把两者都放在 <c>x/player/v2</c> 的 <c>data.subtitle.subtitles</c> 里，
/// AI 字幕的地址落在 <c>aisubtitle.hdslb.com/bfs/ai_subtitle/...</c> 下，
/// 所以一次接口就能分辨，不用额外请求。
/// </para>
/// </summary>
internal static class SubtitleSampler
{
    /// <summary>
    /// 单个视频最多取多少字，塞进提示词时还要再裁.
    /// </summary>
    private const int SnippetLength = 320;

    private static readonly HttpClient Client = CreateClient();
    private static readonly SemaphoreSlim Slots = new(3);
    private static readonly ConcurrentDictionary<string, (DateTimeOffset Expires, string? Text)> Cache = new();

    // 搜索和推荐共用一个并发上限。缓存仅驻留内存，切换搜索词时中止旧请求。
    internal static async Task<IReadOnlyDictionary<string, string>> CollectScoringAsync(
        IEnumerable<string> videoIds, ILogger? logger, CancellationToken cancellationToken)
    {
        var result = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var cookie = GlobalDependencies.Kernel.GetRequiredService<IBiliCookiesResolver>().GetCookieString() ?? string.Empty;
            var options = new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = timeout.Token };
            await Parallel.ForEachAsync(videoIds.Distinct().Take(8), options, async (id, ct) =>
            {
                try
                {
                    if (!Cache.TryGetValue(id, out var entry) || entry.Expires <= DateTimeOffset.UtcNow)
                    {
                        await Slots.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            var text = await FetchAsync(id, cookie, logger, ct).ConfigureAwait(false);
                            entry = (DateTimeOffset.UtcNow.AddMinutes(text is null ? 2 : 15), text);
                            if (Cache.Count >= 256)
                            {
                                Cache.Clear();
                            }

                            Cache[id] = entry;
                        }
                        finally
                        {
                            Slots.Release();
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(entry.Text))
                    {
                        result[id] = entry.Text;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogDebug(ex, "评分字幕采样失败：{Id}", id);
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger?.LogDebug(ex, "评分字幕采样提前结束，保留已获取的节选");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var client = new HttpClient(Http3Experiment.WrapHandler(handler))
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
        Http3Experiment.ApplyClientDefaults(client);
        return client;
    }

    /// <summary>
    /// 抓若干视频的字幕节选。
    /// </summary>
    /// <param name="bvidList">视频 bvid（按兴趣样本顺序，最多取前几个）.</param>
    /// <param name="cookie">登录态（AI 字幕要它）.</param>
    /// <param name="logger">日志.</param>
    /// <param name="maxCount">最多抓几个视频，默认 3，抓太多会拖慢兴趣分析.</param>
    /// <returns>bvid → 字幕节选；没抓到的不在结果里.</returns>
    public static async Task<Dictionary<string, string>> CollectAsync(
        IEnumerable<string> bvidList,
        string cookie,
        ILogger? logger = null,
        int maxCount = 3)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ids = bvidList
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .ToList();
        if (ids.Count == 0)
        {
            return result;
        }

        foreach (var bvid in ids)
        {
            try
            {
                var snippet = await FetchAsync(bvid, cookie, logger).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(snippet))
                {
                    result[bvid] = snippet;
                }
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "抓字幕节选失败：{Bvid}", bvid);
            }
        }

        logger?.LogInformation(
            "兴趣分析：字幕采样 {Hit}/{Total} 命中（{Ids}）",
            result.Count,
            ids.Count,
            string.Join(',', result.Keys));

        return result;
    }

    /// <summary>
    /// 抓取指定观看区间对应的带时间轴字幕：优先上传字幕，没有时使用 B 站 AI 字幕.
    /// 返回“开头/点击进入后”和“退出前”两段，供中途退出原因分析使用.
    /// </summary>
    public static async Task<string?> CollectSegmentAsync(
        string bvid,
        double startSeconds,
        double exitSeconds,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        try
        {
            var cookie = GlobalDependencies.Kernel.GetRequiredService<IBiliCookiesResolver>().GetCookieString() ?? string.Empty;
            var (raw, isAi) = await FetchRawTrackAsync(bvid, cookie, logger, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(raw))
            {
                logger?.LogDebug("中途退出分析：{Bvid} 没有可用字幕（上传/AI 字幕都没有），跳过", bvid);
                return null;
            }

            using var document = JsonDocument.Parse(raw);
            if (!document.RootElement.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var lines = new List<(double From, double To, string Text)>();
            foreach (var item in body.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("content", out var contentNode)
                    || contentNode.GetString() is not { Length: > 0 } text)
                {
                    continue;
                }

                var from = item.TryGetProperty("from", out var fromNode) && fromNode.TryGetDouble(out var fromValue) ? fromValue : -1d;
                var to = item.TryGetProperty("to", out var toNode) && toNode.TryGetDouble(out var toValue) ? toValue : -1d;
                lines.Add((from, to, text.Trim()));
            }

            if (lines.Count == 0)
            {
                return null;
            }

            var sourceLabel = isAi ? "B站 AI 字幕" : "上传字幕";
            if (lines.All(static line => line.From < 0d))
            {
                var flat = FlattenBody(raw);
                return string.IsNullOrWhiteSpace(flat) ? null : $"字幕来源：{sourceLabel}\n{flat}";
            }

            var start = Math.Max(0d, Math.Min(startSeconds, exitSeconds));
            var exit = Math.Max(start, Math.Max(startSeconds, exitSeconds));
            if (exit <= 0d)
            {
                exit = lines[^1].To > 0d ? lines[^1].To : lines[^1].From;
            }

            // 开头最多看 75 秒（什么让用户点进来），退出前最多看 90 秒（什么让用户退出）.
            var clickEnd = Math.Min(exit, start + 75d);
            var exitStart = Math.Max(start, exit - 90d);
            var clickText = CollectTimedRange(lines, start, clickEnd, 600);
            var exitText = CollectTimedRange(lines, exitStart, exit + 5d, 700);

            var builder = new StringBuilder();
            builder.Append("字幕来源：").Append(sourceLabel);
            if (clickText.Length > 0)
            {
                builder.Append("\n【开头/点击进入后】").Append(clickText);
            }

            if (exitText.Length > 0)
            {
                builder.Append("\n【退出前】").Append(exitText);
            }

            if (clickText.Length == 0 && exitText.Length == 0)
            {
                var flat = FlattenBody(raw);
                if (!string.IsNullOrWhiteSpace(flat))
                {
                    builder.Append('\n').Append(flat);
                }
            }

            return builder.Length > 0 ? builder.ToString() : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "中途退出字幕采样失败：{Bvid}", bvid);
            return null;
        }
    }

    private static string CollectTimedRange(
        IReadOnlyList<(double From, double To, string Text)> lines,
        double from,
        double to,
        int maxChars)
    {
        var builder = new StringBuilder();
        foreach (var line in lines)
        {
            if (line.To >= 0d && line.To < from)
            {
                continue;
            }

            if (line.From > to + 2d)
            {
                break;
            }

            if (line.From >= 0d && (line.From > to + 2d || (line.To >= 0d && line.To < from)))
            {
                continue;
            }

            if (builder.Length + line.Text.Length + 1 > maxChars)
            {
                var remain = maxChars - builder.Length;
                if (remain > 0)
                {
                    builder.Append(line.Text.AsSpan(0, Math.Min(remain, line.Text.Length))).Append(' ');
                }

                break;
            }

            builder.Append(line.Text).Append(' ');
        }

        return builder.ToString().Trim();
    }

    /// <summary>
    /// 抓一个视频的字幕节选：上传字幕优先，其次 AI 字幕，都没有返回 null.
    /// </summary>
    /// <param name="bvid">视频 bvid.</param>
    /// <param name="cookie">登录态.</param>
    /// <param name="logger">日志.</param>
    /// <param name="ct">取消.</param>
    /// <returns>字幕正文节选；没有字幕返回 null.</returns>
    private static async Task<string?> FetchAsync(string bvid, string cookie, ILogger? logger, CancellationToken ct = default)
    {
        var (raw, isAi) = await FetchRawTrackAsync(bvid, cookie, logger, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var body = FlattenBody(raw);
        if (!string.IsNullOrWhiteSpace(body))
        {
            logger?.LogDebug(
                "兴趣分析：{Bvid} 用{Kind}字幕，取 {Length} 字",
                bvid,
                isAi ? "AI " : "上传",
                body.Length);
            return body;
        }

        return null;
    }

    private static async Task<(string? Json, bool IsAi)> FetchRawTrackAsync(
        string bvid,
        string cookie,
        ILogger? logger,
        CancellationToken ct)
    {
        var query = bvid.StartsWith("BV", StringComparison.OrdinalIgnoreCase)
            ? $"bvid={Uri.EscapeDataString(bvid)}"
            : long.TryParse(bvid, out var aid) && aid > 0 ? $"aid={aid}" : null;
        if (query is null)
        {
            return (null, false);
        }

        var cid = await ResolveCidAsync(query, cookie, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(cid))
        {
            return (null, false);
        }

        var url = $"https://api.bilibili.com/x/player/v2?{query}&cid={cid}";
        var json = await GetAsync(url, cookie, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json))
        {
            return (null, false);
        }

        var candidates = new List<(string Url, bool IsAi, double Weight)>();
        using (var document = JsonDocument.Parse(json))
        {
            if (!document.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("subtitle", out var subtitle)
                || !subtitle.TryGetProperty("subtitles", out var subtitles)
                || subtitles.ValueKind != JsonValueKind.Array)
            {
                return (null, false);
            }

            foreach (var item in subtitles.EnumerateArray())
            {
                var subUrl = item.TryGetProperty("subtitle_url", out var urlNode) ? urlNode.GetString() : null;
                if (string.IsNullOrWhiteSpace(subUrl))
                {
                    continue;
                }

                if (subUrl.StartsWith("//", StringComparison.Ordinal))
                {
                    subUrl = "https:" + subUrl;
                }

                var isAi = subUrl.Contains("ai_subtitle", StringComparison.OrdinalIgnoreCase)
                    || (item.TryGetProperty("lan", out var lan) && lan.GetString()?.StartsWith("ai-", StringComparison.OrdinalIgnoreCase) == true)
                    || (item.TryGetProperty("ai_status", out var status) && status.ValueKind == JsonValueKind.Number && status.GetInt32() > 0);
                var weight = item.TryGetProperty("weight", out var weightNode) && weightNode.TryGetDouble(out var w) ? w : 0;
                candidates.Add((subUrl, isAi, weight));
            }
        }

        if (candidates.Count == 0)
        {
            logger?.LogDebug("兴趣分析：{Bvid} 没有字幕（上传和 AI 都没有），跳过", bvid);
            return (null, false);
        }

        // 上传字幕优先；都只有 AI 字幕时也能用，那本来就是 B 站给生成的那份.
        foreach (var candidate in candidates.OrderBy(p => p.IsAi).ThenByDescending(p => p.Weight))
        {
            string? raw;
            try
            {
                raw = await FetchRawBodyAsync(candidate.Url, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException)
            {
                logger?.LogDebug(ex, "字幕轨道不可用，尝试下一条");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(raw))
            {
                return (raw, candidate.IsAi);
            }
        }

        return (null, false);
    }

    /// <summary>
    /// 把 bvid 换成 cid（player/v2 要 cid）.
    /// </summary>
    /// <param name="query">aid 或 bvid.</param>
    /// <param name="cookie">登录态.</param>
    /// <param name="ct">取消.</param>
    /// <returns>cid；拿不到返回 null.</returns>
    private static async Task<string?> ResolveCidAsync(string query, string cookie, CancellationToken ct)
    {
        var json = await GetAsync($"https://api.bilibili.com/x/web-interface/view?{query}", cookie, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("data", out var data))
            {
                return null;
            }

            if (data.TryGetProperty("cid", out var cidNode))
            {
                return cidNode.ValueKind == JsonValueKind.Number
                    ? cidNode.GetInt64().ToString()
                    : cidNode.GetString();
            }

            if (data.TryGetProperty("pages", out var pages)
                && pages.ValueKind == JsonValueKind.Array
                && pages.GetArrayLength() > 0
                && pages[0].TryGetProperty("cid", out var firstCid))
            {
                return firstCid.GetInt64().ToString();
            }
        }
        catch
        {
            // 解析失败按没取到处理.
        }

        return null;
    }

    /// <summary>
    /// 下载字幕原始 JSON.
    /// </summary>
    private static async Task<string?> FetchRawBodyAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !(uri.Host.EndsWith(".hdslb.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var json = await GetAsync(url, string.Empty, ct).ConfigureAwait(false);
        return string.IsNullOrEmpty(json) ? null : json;
    }

    /// <summary>
    /// 把字幕 JSON 压成一段纯文本（丢掉时间轴）.
    /// </summary>
    private static string? FlattenBody(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        // 分散采样，避免片头问候或广告占满上下文。
        var count = body.GetArrayLength();
        var builder = new StringBuilder();
        int[] starts = count < 24 ? [0] : [0, count / 2, count * 4 / 5];
        for (var i = 0; i < starts.Length; i++)
        {
            var end = i + 1 < starts.Length ? starts[i + 1] : count;
            var limit = (i + 1) * SnippetLength / starts.Length;
            for (var j = starts[i]; j < end && builder.Length < limit; j++)
            {
                if (body[j].TryGetProperty("content", out var node) && node.GetString() is { Length: > 0 } text)
                {
                    var take = Math.Min(text.Length, limit - builder.Length);
                    builder.Append(text.AsSpan(0, char.IsHighSurrogate(text[take - 1]) ? take - 1 : take)).Append(' ');
                }
            }
        }

        return builder.Length > 0 ? builder.ToString().Trim() : null;
    }

    private static async Task<string?> GetAsync(string url, string cookie, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        request.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
        if (!string.IsNullOrEmpty(cookie))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        using var response = await Client.SendAsync(request, ct).ConfigureAwait(false);
        return response.IsSuccessStatusCode
            ? await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)
            : null;
    }
}
