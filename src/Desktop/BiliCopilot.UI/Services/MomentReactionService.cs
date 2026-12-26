// Copyright (c) Bili Copilot. All rights reserved.

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Authorization;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 动态点赞 / 转发名单条目.
/// </summary>
internal sealed record MomentReactionUser(
    string Mid,
    string Name,
    Uri? Avatar,
    string ActionText);

/// <summary>
/// 拉取 B 站动态的点赞用户列表与转发用户列表.
/// </summary>
internal static class MomentReactionService
{
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(12),
    };

    /// <summary>
    /// 获取某条动态的点赞列表与转发列表（单次 reaction 接口调用）.
    /// </summary>
    public static async Task<(List<MomentReactionUser> Likes, List<MomentReactionUser> Forwards)> GetReactionsAsync(
        string? momentId,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var likes = new List<MomentReactionUser>();
        var forwards = new List<MomentReactionUser>();
        if (string.IsNullOrWhiteSpace(momentId))
        {
            return (likes, forwards);
        }

        try
        {
            var url = $"https://api.bilibili.com/x/polymer/web-dynamic/v1/detail/reaction?id={Uri.EscapeDataString(momentId.Trim())}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Referer", $"https://t.bilibili.com/{momentId.Trim()}");
            var cookie = GetCookieHeader();
            if (!string.IsNullOrWhiteSpace(cookie))
            {
                req.Headers.TryAddWithoutValidation("Cookie", cookie);
            }

            using var resp = await Client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                logger?.LogWarning("获取动态互动列表失败：HTTP {Code} id={Id}", (int)resp.StatusCode, momentId);
                return (likes, forwards);
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array)
            {
                return (likes, forwards);
            }

            foreach (var item in items.EnumerateArray())
            {
                var action = item.TryGetProperty("action", out var actionEl) ? (actionEl.GetString() ?? string.Empty) : string.Empty;
                var desc = item.TryGetProperty("desc", out var descEl) ? descEl.GetString() : null;
                if (!item.TryGetProperty("user", out var userEl) || userEl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var mid = userEl.TryGetProperty("mid", out var midEl)
                    ? (midEl.ValueKind == JsonValueKind.Number ? midEl.GetInt64().ToString() : (midEl.GetString() ?? string.Empty))
                    : string.Empty;
                var name = userEl.TryGetProperty("name", out var nameEl) ? (nameEl.GetString() ?? "未知用户") : "未知用户";
                Uri? avatar = null;
                if (userEl.TryGetProperty("face", out var faceEl))
                {
                    var face = faceEl.GetString();
                    if (!string.IsNullOrWhiteSpace(face))
                    {
                        var normalized = face.StartsWith("//", StringComparison.Ordinal)
                            ? "https:" + face
                            : (face.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "https://" + face[7..] : face);
                        Uri.TryCreate(normalized, UriKind.Absolute, out avatar);
                    }
                }

                var isForward = action.Contains("转发", StringComparison.Ordinal);
                var entry = new MomentReactionUser(
                    mid,
                    name,
                    avatar,
                    !string.IsNullOrWhiteSpace(desc) ? desc! : (string.IsNullOrWhiteSpace(action) ? (isForward ? "转发了" : "赞了") : action));

                if (isForward)
                {
                    forwards.Add(entry);
                }
                else
                {
                    likes.Add(entry);
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "获取动态点赞/转发列表异常 id={Id}", momentId);
        }

        return (likes, forwards);
    }

    private static string? GetCookieHeader()
    {
        try
        {
            return GlobalDependencies.Kernel.Get<IBiliCookiesResolver>()?.GetCookieString();
        }
        catch
        {
            return null;
        }
    }
}
