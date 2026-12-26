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
/// 动态互动列表分页结果.
/// </summary>
internal sealed record MomentReactionsResult(
    List<MomentReactionUser> Likes,
    List<MomentReactionUser> Forwards,
    string? ReactionOffset,
    bool ReactionHasMore,
    string? ForwardOffset,
    bool ForwardHasMore);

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
    /// 获取某条动态的点赞列表与转发列表（并行调用 reaction + forward 接口，支持分页 offset）.
    /// </summary>
    public static async Task<MomentReactionsResult> GetReactionsAsync(
        string? momentId,
        string? reactionOffset = null,
        string? forwardOffset = null,
        bool fetchReaction = true,
        bool fetchForward = true,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var likes = new List<MomentReactionUser>();
        var forwards = new List<MomentReactionUser>();
        if (string.IsNullOrWhiteSpace(momentId))
        {
            return new MomentReactionsResult(likes, forwards, null, false, null, false);
        }

        var id = momentId.Trim();
        var cookie = GetCookieHeader();
        var hasSessData = !string.IsNullOrWhiteSpace(cookie) && cookie.Contains("SESSDATA=", StringComparison.OrdinalIgnoreCase);

        var reactionTask = fetchReaction
            ? FetchReactionPageAsync(id, reactionOffset, cookie, hasSessData, logger, cancellationToken)
            : Task.FromResult<(List<MomentReactionUser> Likes, List<MomentReactionUser> Forwards, string? Offset, bool HasMore)>(([], [], reactionOffset, false));
        var forwardTask = fetchForward
            ? FetchForwardPageAsync(id, forwardOffset, cookie, hasSessData, logger, cancellationToken)
            : Task.FromResult<(List<MomentReactionUser> Forwards, string? Offset, bool HasMore)>(([], forwardOffset, false));

        await Task.WhenAll(reactionTask, forwardTask).ConfigureAwait(false);

        var reaction = await reactionTask.ConfigureAwait(false);
        var forward = await forwardTask.ConfigureAwait(false);

        likes.AddRange(reaction.Likes);

        // 合并 forward 专用接口与 reaction 中带转发标识的条目，按 mid + 文案去重.
        var seenForwards = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in forward.Forwards.Concat(reaction.Forwards))
        {
            var key = $"{entry.Mid}|{entry.ActionText}";
            if (seenForwards.Add(key))
            {
                forwards.Add(entry);
            }
        }

        logger?.LogInformation(
            "动态互动列表加载完成：id={Id} hasSessData={HasSess} likes={Likes} forwards={Forwards} likeMore={LikeMore} forwardMore={ForwardMore}",
            id,
            hasSessData,
            likes.Count,
            forwards.Count,
            reaction.HasMore,
            forward.HasMore);

        return new MomentReactionsResult(
            likes,
            forwards,
            reaction.Offset,
            reaction.HasMore,
            forward.Offset,
            forward.HasMore);
    }

    private static async Task<(List<MomentReactionUser> Likes, List<MomentReactionUser> Forwards, string? Offset, bool HasMore)> FetchReactionPageAsync(
        string id,
        string? offset,
        string? cookie,
        bool hasSessData,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var likes = new List<MomentReactionUser>();
        var forwards = new List<MomentReactionUser>();
        try
        {
            var url = $"https://api.bilibili.com/x/polymer/web-dynamic/v1/detail/reaction?id={Uri.EscapeDataString(id)}";
            if (!string.IsNullOrWhiteSpace(offset))
            {
                url += $"&offset={Uri.EscapeDataString(offset)}";
            }

            using var doc = await SendGetJsonAsync(url, id, cookie, hasSessData, "reaction", logger, cancellationToken).ConfigureAwait(false);
            if (doc is null || !TryGetDataObject(doc.RootElement, "reaction", id, logger, out var data))
            {
                return (likes, forwards, null, false);
            }

            var nextOffset = ReadStringOrNumber(data, "offset");
            var hasMore = ReadBool(data, "has_more") && !string.IsNullOrWhiteSpace(nextOffset);

            if (!data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return (likes, forwards, nextOffset, false);
            }

            foreach (var item in items.EnumerateArray())
            {
                if (!TryExtractUser(item, out var mid, out var name, out var avatar))
                {
                    continue;
                }

                var action = ReadString(item, "action") ?? string.Empty;
                var desc = ReadDescText(item);
                var isForward = action.Contains("转发", StringComparison.Ordinal);
                var text = !string.IsNullOrWhiteSpace(desc)
                    ? desc!
                    : (string.IsNullOrWhiteSpace(action) ? (isForward ? "转发了" : "赞了") : action);

                var entry = new MomentReactionUser(mid, name, avatar, text);
                if (isForward)
                {
                    forwards.Add(entry);
                }
                else
                {
                    likes.Add(entry);
                }
            }

            return (likes, forwards, nextOffset, hasMore);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "获取动态 reaction 列表异常 id={Id}", id);
            return (likes, forwards, null, false);
        }
    }

    private static async Task<(List<MomentReactionUser> Forwards, string? Offset, bool HasMore)> FetchForwardPageAsync(
        string id,
        string? offset,
        string? cookie,
        bool hasSessData,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var forwards = new List<MomentReactionUser>();
        try
        {
            var url = $"https://api.bilibili.com/x/polymer/web-dynamic/v1/detail/forward?id={Uri.EscapeDataString(id)}&timezone_offset=-480";
            if (!string.IsNullOrWhiteSpace(offset))
            {
                url += $"&offset={Uri.EscapeDataString(offset)}";
            }

            using var doc = await SendGetJsonAsync(url, id, cookie, hasSessData, "forward", logger, cancellationToken).ConfigureAwait(false);
            if (doc is null || !TryGetDataObject(doc.RootElement, "forward", id, logger, out var data))
            {
                return (forwards, null, false);
            }

            var nextOffset = ReadStringOrNumber(data, "offset");
            var hasMore = ReadBool(data, "has_more") && !string.IsNullOrWhiteSpace(nextOffset);

            if (!data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return (forwards, nextOffset, false);
            }

            foreach (var item in items.EnumerateArray())
            {
                if (!TryExtractUser(item, out var mid, out var name, out var avatar))
                {
                    continue;
                }

                var desc = ReadDescText(item);
                if (string.IsNullOrWhiteSpace(desc)
                    && item.TryGetProperty("modules", out var modules)
                    && modules.ValueKind == JsonValueKind.Object
                    && modules.TryGetProperty("module_dynamic", out var modDyn)
                    && modDyn.ValueKind == JsonValueKind.Object)
                {
                    desc = ReadDescText(modDyn);
                }

                var pubTime = ReadString(item, "pub_time");
                var text = !string.IsNullOrWhiteSpace(desc)
                    ? desc!
                    : (!string.IsNullOrWhiteSpace(pubTime) ? $"转发于 {pubTime}" : "转发了");

                forwards.Add(new MomentReactionUser(mid, name, avatar, text));
            }

            return (forwards, nextOffset, hasMore);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "获取动态 forward 列表异常 id={Id}", id);
            return (forwards, null, false);
        }
    }

    private static async Task<JsonDocument?> SendGetJsonAsync(
        string url,
        string id,
        string? cookie,
        bool hasSessData,
        string endpointName,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Referer", $"https://t.bilibili.com/{id}");
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        using var resp = await Client.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            logger?.LogWarning("获取动态 {Endpoint} 失败：HTTP {Code} id={Id} hasSessData={HasSess}", endpointName, (int)resp.StatusCode, id, hasSessData);
            return null;
        }

        var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonDocument.Parse(json);
    }

    private static bool TryGetDataObject(JsonElement root, string endpointName, string id, ILogger? logger, out JsonElement data)
    {
        var code = root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number
            ? codeEl.GetInt32()
            : -1;
        if (code != 0)
        {
            var msg = ReadString(root, "message") ?? string.Empty;
            logger?.LogWarning("动态 {Endpoint} 返回错误：code={Code} msg={Msg} id={Id}", endpointName, code, msg, id);
            data = default;
            return false;
        }

        if (!root.TryGetProperty("data", out data) || data.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return true;
    }

    private static bool TryExtractUser(JsonElement item, out string mid, out string name, out Uri? avatar)
    {
        JsonElement userEl = item;

        // B 站 detail/reaction 返回扁平字段（mid/name/face 直接在 item 上），
        // 而 detail/forward 等接口则可能嵌套在 item.user 或 item.modules.module_author 中.
        if (item.TryGetProperty("user", out var nestedUser) && nestedUser.ValueKind == JsonValueKind.Object)
        {
            userEl = nestedUser;
        }
        else if (item.TryGetProperty("modules", out var modules)
            && modules.ValueKind == JsonValueKind.Object
            && modules.TryGetProperty("module_author", out var author)
            && author.ValueKind == JsonValueKind.Object)
        {
            userEl = author;
        }

        mid = ReadStringOrNumber(userEl, "mid") ?? string.Empty;
        name = ReadString(userEl, "name") ?? ReadString(userEl, "uname") ?? string.Empty;
        avatar = NormalizeAvatarUri(ReadString(userEl, "face") ?? ReadString(userEl, "avatar"));

        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(mid))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            name = $"UID {mid}";
        }

        return true;
    }

    private static string? ReadDescText(JsonElement container)
    {
        if (!container.TryGetProperty("desc", out var descEl))
        {
            return null;
        }

        return descEl.ValueKind switch
        {
            JsonValueKind.String => descEl.GetString(),
            JsonValueKind.Object => ReadString(descEl, "text"),
            _ => null,
        };
    }

    private static string? ReadString(JsonElement obj, string property)
    {
        if (obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String)
        {
            return el.GetString();
        }

        return null;
    }

    private static string? ReadStringOrNumber(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var el))
        {
            return null;
        }

        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.TryGetInt64(out var l) ? l.ToString() : el.GetRawText(),
            _ => null,
        };
    }

    private static bool ReadBool(JsonElement obj, string property)
        => obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.True;

    private static Uri? NormalizeAvatarUri(string? face)
    {
        if (string.IsNullOrWhiteSpace(face))
        {
            return null;
        }

        var normalized = face.StartsWith("//", StringComparison.Ordinal)
            ? "https:" + face
            : (face.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "https://" + face[7..] : face);
        return Uri.TryCreate(normalized, UriKind.Absolute, out var avatar) ? avatar : null;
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
