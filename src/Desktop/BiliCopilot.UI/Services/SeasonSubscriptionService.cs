// Copyright (c) Bili Copilot. All rights reserved.

using Richasy.BiliKernel.Bili.Authorization;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 订阅合集服务.
/// 内核没有「订阅/取消订阅合集」的接口，这里直接照 biliuwp-lite 的做法打收藏接口：
/// 取消用 x/v3/fav/season/unfav，订阅用 x/v3/fav/season/fav，都要 csrf（bili_jct）.
/// </summary>
public sealed class SeasonSubscriptionService
{
    private const string LiveReferer = "https://www.bilibili.com/";
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    private readonly IBiliCookiesResolver _cookies;

    /// <summary>
    /// Initializes a new instance of the <see cref="SeasonSubscriptionService"/> class.
    /// </summary>
    /// <param name="cookies">Cookie 解析器.</param>
    public SeasonSubscriptionService(IBiliCookiesResolver cookies) => _cookies = cookies;

    /// <summary>
    /// 订阅或取消订阅一个合集.
    /// </summary>
    /// <param name="seasonId">合集 id.</param>
    /// <param name="subscribe">true 订阅，false 取消.</param>
    /// <returns>是否成功.</returns>
    public async Task<bool> SetSubscribedAsync(string seasonId, bool subscribe)
    {
        if (string.IsNullOrEmpty(seasonId))
        {
            return false;
        }

        var cookie = _cookies.GetCookieString();
        var csrf = ExtractCookie(cookie, "bili_jct");
        if (string.IsNullOrEmpty(csrf))
        {
            return false;
        }

        var url = subscribe
            ? "https://api.bilibili.com/x/v3/fav/season/fav"
            : "https://api.bilibili.com/x/v3/fav/season/unfav";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["season_id"] = seasonId,
                    ["csrf"] = csrf,
                    ["platform"] = "web",
                }),
            };
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
            request.Headers.TryAddWithoutValidation("Referer", LiveReferer);
            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");

            using var response = await Client.SendAsync(request).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var document = JsonDocument.Parse(text);
            return document.RootElement.TryGetProperty("code", out var code) && code.GetInt32() == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 合集摘要（标题、总播放、最后一集发布时间）.
    /// </summary>
    /// <param name="Id">合集 id.</param>
    /// <param name="Title">合集标题.</param>
    /// <param name="ViewCount">合集总播放.</param>
    /// <param name="EpisodeCount">合集内视频数.</param>
    /// <param name="LastPublishUnix">最后一集的发布时间（unix 秒），取不到为 0.</param>
    public sealed record SeasonBrief(string Id, string Title, long ViewCount, int EpisodeCount, long LastPublishUnix);

    /// <summary>
    /// 从视频详情里取合集摘要（标题/播放/更新时间），不是合集返回 null.
    /// </summary>
    /// <param name="videoId">BV 号或 avid.</param>
    /// <returns>合集摘要.</returns>
    public async Task<SeasonBrief?> GetSeasonInfoAsync(string videoId)
    {
        if (string.IsNullOrEmpty(videoId))
        {
            return null;
        }

        try
        {
            var query = long.TryParse(videoId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                ? $"aid={Uri.EscapeDataString(videoId)}"
                : $"bvid={Uri.EscapeDataString(videoId)}";
            using var document = await GetJsonAsync(
                $"https://api.bilibili.com/x/web-interface/view?{query}",
                $"https://www.bilibili.com/video/{videoId}").ConfigureAwait(false);
            if (document is null
                || !document.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("ugc_season", out var season))
            {
                return null;
            }

            var id = season.TryGetProperty("id", out var idValue) ? idValue.GetInt64().ToString(CultureInfo.InvariantCulture) : string.Empty;
            var title = season.TryGetProperty("title", out var titleValue) ? titleValue.GetString() ?? string.Empty : string.Empty;
            long views = 0;
            if (season.TryGetProperty("stat", out var stat) && stat.TryGetProperty("view", out var viewValue) && viewValue.ValueKind == JsonValueKind.Number)
            {
                views = viewValue.GetInt64();
            }

            var episodeCount = 0;
            long lastPublish = 0;
            if (season.TryGetProperty("sections", out var sections) && sections.ValueKind == JsonValueKind.Array)
            {
                foreach (var section in sections.EnumerateArray())
                {
                    if (!section.TryGetProperty("episodes", out var episodes) || episodes.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var episode in episodes.EnumerateArray())
                    {
                        episodeCount++;
                        if (episode.TryGetProperty("arc", out var arc)
                            && arc.TryGetProperty("pubdate", out var pubdate)
                            && pubdate.ValueKind == JsonValueKind.Number)
                        {
                            lastPublish = Math.Max(lastPublish, pubdate.GetInt64());
                        }
                    }
                }
            }

            return new SeasonBrief(id, title, views, episodeCount, lastPublish);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "订阅合集：取合集摘要失败（{VideoId}）", videoId);
            return null;
        }
    }

    /// <summary>
    /// 从视频详情里取它所属合集 id（不是合集就返回空）.
    /// </summary>
    /// <param name="bvid">视频 BV 号.</param>
    /// <returns>合集 id；取不到返回空串.</returns>
    public async Task<string> GetSeasonIdAsync(string bvid)
    {
        if (string.IsNullOrEmpty(bvid))
        {
            return string.Empty;
        }

        try
        {
            // 调用方给的不一定是 BV 号：播放器里存的常常是 avid（纯数字），
            // 传成 bvid 会直接查空，订阅按钮就永远不出现（2026-11-29 踩过）.
            var query = long.TryParse(bvid, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                ? $"aid={Uri.EscapeDataString(bvid)}"
                : $"bvid={Uri.EscapeDataString(bvid)}";
            using var document = await GetJsonAsync(
                $"https://api.bilibili.com/x/web-interface/view?{query}",
                $"https://www.bilibili.com/video/{bvid}").ConfigureAwait(false);
            if (document is null
                || !document.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("ugc_season", out var season)
                || !season.TryGetProperty("id", out var id))
            {
                return string.Empty;
            }

            return id.ValueKind == JsonValueKind.Number ? id.GetInt64().ToString(CultureInfo.InvariantCulture) : string.Empty;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "订阅合集：取合集 id 失败（{Bvid}）", bvid);
            return string.Empty;
        }
    }

    /// <summary>
    /// 查这个合集当前是否已订阅.
    /// </summary>
    /// <param name="seasonId">合集 id.</param>
    /// <returns>true 已订阅 / false 未订阅 / null 判断不了（未登录或接口报错）.</returns>
    public async Task<bool?> IsSubscribedAsync(string seasonId)
    {
        if (string.IsNullOrEmpty(seasonId))
        {
            return null;
        }

        try
        {
            var mid = await GetSelfMidAsync().ConfigureAwait(false);
            if (string.IsNullOrEmpty(mid))
            {
                Serilog.Log.Information("订阅合集：未登录，无法读取订阅状态");
                return null;
            }

            // 订阅的合集列表按分页给，一页 50 条足够覆盖绝大多数账号；翻到没有为止最多 3 页.
            for (var page = 1; page <= 3; page++)
            {
                var url = $"https://api.bilibili.com/x/space/fav/season/list?up_mid={mid}&page_num={page}&page_size=50";
                using var document = await GetJsonAsync(url, $"https://space.bilibili.com/{mid}/favlist").ConfigureAwait(false);
                if (document is null)
                {
                    return null;
                }

                var root = document.RootElement;
                var code = root.TryGetProperty("code", out var codeValue) ? codeValue.GetInt32() : -1;
                if (code != 0)
                {
                    // 打一次原始响应体（截断），否则只能看到 -400「请求错误」，没法判断缺什么参数.
                    var raw = root.GetRawText();
                    Serilog.Log.Information(
                        "订阅合集：读订阅列表返回 code={Code} msg={Message} url={Url} body={Body}",
                        code,
                        root.TryGetProperty("message", out var message) ? message.GetString() : string.Empty,
                        url,
                        raw.Length > 300 ? raw[..300] : raw);
                    return null;
                }

                if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                if (data.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in list.EnumerateArray())
                    {
                        var id = ReadId(item);
                        if (!string.IsNullOrEmpty(id) && id == seasonId)
                        {
                            return true;
                        }
                    }

                    if (list.GetArrayLength() < 50)
                    {
                        return false;
                    }
                }
                else
                {
                    return false;
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "订阅合集：读订阅状态失败");
            return null;
        }
    }

    private async Task<string> GetSelfMidAsync()
    {
        using var document = await GetJsonAsync("https://api.bilibili.com/x/web-interface/nav").ConfigureAwait(false);
        if (document is null
            || !document.RootElement.TryGetProperty("data", out var data)
            || !data.TryGetProperty("mid", out var mid)
            || mid.ValueKind != JsonValueKind.Number)
        {
            return string.Empty;
        }

        return mid.GetInt64().ToString(CultureInfo.InvariantCulture);
    }

    private static string ReadId(JsonElement item)
    {
        foreach (var key in new[] { "season_id", "id" })
        {
            if (item.TryGetProperty(key, out var value))
            {
                return value.ValueKind switch
                {
                    JsonValueKind.Number => value.GetInt64().ToString(CultureInfo.InvariantCulture),
                    JsonValueKind.String => value.GetString() ?? string.Empty,
                    _ => string.Empty,
                };
            }
        }

        return string.Empty;
    }

    private async Task<JsonDocument?> GetJsonAsync(string url, string? referer = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var cookie = _cookies.GetCookieString();
        if (!string.IsNullOrEmpty(cookie))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        request.Headers.TryAddWithoutValidation("Referer", referer ?? LiveReferer);
        request.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");

        using var response = await Client.SendAsync(request).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(text) ? null : JsonDocument.Parse(text);
    }

    private static string ExtractCookie(string cookie, string key)
    {
        foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var index = part.IndexOf('=');
            if (index > 0 && part[..index].Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return part[(index + 1)..];
            }
        }

        return string.Empty;
    }
}

