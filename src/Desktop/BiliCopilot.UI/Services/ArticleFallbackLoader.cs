// Copyright (c) Bili Copilot. All rights reserved.

using System.Net;
using System.Text;
using System.Text.Json;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Models.Appearance;
using Richasy.BiliKernel.Models.Article;
using Richasy.BiliKernel.Models.User;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 专栏文章回退加载器.
/// 当 <c>Richasy.BiliKernel</c> 内置的 <c>ArticleAdapter.ToArticleDetail</c> 因 B 站 Opus/新专栏结构差异
/// 抛出 <see cref="NullReferenceException"/> 时，自动跟随跳转到 opus 页面并从 <c>window.__INITIAL_STATE__</c>
/// （花括号配对提取，不依赖脆弱正则）或 HTML 正文提取构建完整 <see cref="ArticleDetail"/>.
/// </summary>
internal static class ArticleFallbackLoader
{
    private const string UserAgent = SharedHttp.BrowserUserAgent;

    private static readonly HttpClient Client = SharedHttp.Default;

    /// <summary>
    /// 尝试拉取文章详情与正文 HTML.
    /// </summary>
    public static async Task<ArticleDetail?> TryLoadAsync(
        ArticleIdentifier identifier,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var id = identifier.Id?.Trim();
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        var isOpusId = id.StartsWith("opus", StringComparison.OrdinalIgnoreCase)
            || (id.Length >= 14 && id.All(char.IsDigit));
        var rawId = id.StartsWith("opus", StringComparison.OrdinalIgnoreCase)
            ? id[4..].TrimStart('/', ' ')
            : (id.StartsWith("cv", StringComparison.OrdinalIgnoreCase) ? id[2..].TrimStart('/', ' ') : id);
        if (string.IsNullOrEmpty(rawId))
        {
            return null;
        }

        var cookie = GetCookieHeader();
        var title = identifier.Title ?? string.Empty;
        var authorName = "未知作者";
        var authorId = "0";
        Uri? avatarUri = null;
        var viewCount = 0;
        var likeCount = 0;
        var replyCount = 0;
        var favoriteCount = 0;
        bool? isLiked = null;
        bool? isFavorited = null;
        var publishTime = DateTimeOffset.Now;
        string? htmlBody = null;

        // 1. 支持 cv 与 opus 双入口：长数字/opus 前缀直连 /opus/{id}，其余请求 /read/cv{id}/（B 站会自动 302 到新版 opus 页面）.
        var pageUrl = isOpusId
            ? $"https://www.bilibili.com/opus/{rawId}"
            : $"https://www.bilibili.com/read/cv{rawId}/";
        try
        {
            using var pageReq = CreateRequest(pageUrl, cookie);
            using var pageResp = await Client.SendAsync(pageReq, cancellationToken).ConfigureAwait(false);
            if (pageResp.IsSuccessStatusCode)
            {
                var pageHtml = await pageResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var stateJson = ExtractInitialStateJson(pageHtml);
                if (!string.IsNullOrEmpty(stateJson))
                {
                    ParseOpusInitialState(
                        stateJson,
                        ref title,
                        ref authorName,
                        ref authorId,
                        ref avatarUri,
                        ref viewCount,
                        ref likeCount,
                        ref replyCount,
                        ref favoriteCount,
                        ref isLiked,
                        ref isFavorited,
                        ref publishTime,
                        ref htmlBody);
                }

                if (string.IsNullOrWhiteSpace(htmlBody))
                {
                    htmlBody = ExtractArticleBodyFromDom(pageHtml);
                }

                logger?.LogInformation(
                    "文章回退加载：id={Id} opus={IsOpus} finalUrl={Url} hasState={HasState} liked={Liked} fav={Fav} bodyLen={Len}",
                    rawId,
                    isOpusId,
                    pageResp.RequestMessage?.RequestUri?.OriginalString,
                    !string.IsNullOrEmpty(stateJson),
                    isLiked,
                    isFavorited,
                    htmlBody?.Length ?? 0);
            }
            else
            {
                logger?.LogWarning("文章回退加载：页面 HTTP {Code} url={Url}", (int)pageResp.StatusCode, pageUrl);
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "文章回退加载：网页抓取失败 url={Url}", pageUrl);
        }

        // 2. 若仍缺作者/统计或正文，兜底尝试 x/article/view（可能返回 -352，失败静默忽略）.
        if (!isOpusId && (string.IsNullOrWhiteSpace(htmlBody) || string.Equals(authorName, "未知作者", StringComparison.Ordinal)))
        {
            try
            {
                using var viewReq = CreateRequest($"https://api.bilibili.com/x/article/view?id={rawId}", cookie);
                using var viewResp = await Client.SendAsync(viewReq, cancellationToken).ConfigureAwait(false);
                if (viewResp.IsSuccessStatusCode)
                {
                    var json = await viewResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                    {
                        if (string.IsNullOrWhiteSpace(title) && data.TryGetProperty("title", out var titleEl))
                        {
                            title = titleEl.GetString() ?? title;
                        }

                        if (data.TryGetProperty("publish_time", out var pubEl) && pubEl.ValueKind == JsonValueKind.Number && pubEl.GetInt64() > 0)
                        {
                            publishTime = DateTimeOffset.FromUnixTimeSeconds(pubEl.GetInt64()).ToLocalTime();
                        }

                        if (data.TryGetProperty("author", out var authorEl) && authorEl.ValueKind == JsonValueKind.Object)
                        {
                            if (authorEl.TryGetProperty("name", out var nEl))
                            {
                                authorName = nEl.GetString() ?? authorName;
                            }

                            if (authorEl.TryGetProperty("mid", out var mEl))
                            {
                                authorId = mEl.ValueKind == JsonValueKind.Number ? mEl.GetInt64().ToString() : (mEl.GetString() ?? authorId);
                            }

                            if (authorEl.TryGetProperty("face", out var fEl))
                            {
                                avatarUri = NormalizeUri(fEl.GetString());
                            }
                        }

                        if (data.TryGetProperty("stats", out var statsEl) && statsEl.ValueKind == JsonValueKind.Object)
                        {
                            viewCount = Math.Max(viewCount, ReadInt(statsEl, "view"));
                            likeCount = Math.Max(likeCount, ReadInt(statsEl, "like"));
                            replyCount = Math.Max(replyCount, ReadInt(statsEl, "reply"));
                            favoriteCount = Math.Max(favoriteCount, ReadInt(statsEl, "favorite"));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "文章回退加载：view 接口失败 cv={Id}", rawId);
            }
        }

        // 3. 若缺失点赞/收藏状态，补充请求 x/article/viewinfo（非 opus 或可解析 cv 时）.
        if (!isOpusId && (isLiked is null || isFavorited is null))
        {
            try
            {
                using var infoReq = CreateRequest($"https://api.bilibili.com/x/article/viewinfo?id={rawId}", cookie);
                using var infoResp = await Client.SendAsync(infoReq, cancellationToken).ConfigureAwait(false);
                if (infoResp.IsSuccessStatusCode)
                {
                    var json = await infoResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                    {
                        if (isLiked is null && data.TryGetProperty("like", out var likeEl) && likeEl.ValueKind == JsonValueKind.Number)
                        {
                            isLiked = likeEl.GetInt32() > 0;
                        }

                        if (isFavorited is null && data.TryGetProperty("favorite", out var favEl) && favEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            isFavorited = favEl.GetBoolean();
                        }

                        if (data.TryGetProperty("stats", out var statsEl) && statsEl.ValueKind == JsonValueKind.Object)
                        {
                            viewCount = Math.Max(viewCount, ReadInt(statsEl, "view"));
                            likeCount = Math.Max(likeCount, ReadInt(statsEl, "like"));
                            replyCount = Math.Max(replyCount, ReadInt(statsEl, "reply"));
                            favoriteCount = Math.Max(favoriteCount, ReadInt(statsEl, "favorite"));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "文章回退加载：viewinfo 接口失败 cv={Id}", rawId);
            }
        }

        if (string.IsNullOrWhiteSpace(htmlBody))
        {
            return null;
        }

        var cleanTitle = title.Replace(" - 哔哩哔哩", string.Empty, StringComparison.Ordinal).Trim();
        var updatedId = new ArticleIdentifier(identifier.Id, cleanTitle, identifier.Summary, identifier.Cover);
        var userProfile = new UserProfile(authorId, authorName, avatarUri is not null ? new BiliImage(avatarUri) : null);
        var userDetail = new UserDetailProfile(userProfile);
        var userCard = new UserCard(userDetail, new UserCommunityInformation(authorId));
        var community = new ArticleCommunityInformation(identifier.Id, viewCount, favoriteCount, likeCount, replyCount, 0, 0);
        return new ArticleDetail(updatedId, userCard, community, htmlBody, publishTime, [], isLiked, isFavorited);
    }

    private static void ParseOpusInitialState(
        string json,
        ref string title,
        ref string authorName,
        ref string authorId,
        ref Uri? avatarUri,
        ref int viewCount,
        ref int likeCount,
        ref int replyCount,
        ref int favoriteCount,
        ref bool? isLiked,
        ref bool? isFavorited,
        ref DateTimeOffset publishTime,
        ref string? htmlBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // 旧专栏 readInfo 分支.
            if (root.TryGetProperty("readInfo", out var readInfo) && readInfo.ValueKind == JsonValueKind.Object)
            {
                if (readInfo.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String)
                {
                    var raw = cEl.GetString();
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        htmlBody = raw;
                    }
                }

                if (readInfo.TryGetProperty("title", out var tEl) && !string.IsNullOrWhiteSpace(tEl.GetString()))
                {
                    title = tEl.GetString()!;
                }
            }

            if (!root.TryGetProperty("detail", out var detail) || detail.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (detail.TryGetProperty("basic", out var basic) && basic.ValueKind == JsonValueKind.Object)
            {
                if (basic.TryGetProperty("title", out var btEl) && !string.IsNullOrWhiteSpace(btEl.GetString()))
                {
                    title = btEl.GetString()!;
                }

                if (basic.TryGetProperty("uid", out var buEl) && buEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(buEl.GetString()))
                {
                    authorId = buEl.GetString()!;
                }
            }

            if (!detail.TryGetProperty("modules", out var modules) || modules.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var sb = new StringBuilder();
            foreach (var mod in modules.EnumerateArray())
            {
                var moduleType = mod.TryGetProperty("module_type", out var mtEl) ? mtEl.GetString() : null;
                switch (moduleType)
                {
                    case "MODULE_TYPE_TOP":
                        AppendTopAlbumPics(mod, sb);
                        break;

                    case "MODULE_TYPE_TITLE":
                        if (mod.TryGetProperty("module_title", out var mtObj)
                            && mtObj.TryGetProperty("text", out var txtEl)
                            && !string.IsNullOrWhiteSpace(txtEl.GetString()))
                        {
                            title = txtEl.GetString()!;
                        }
                        break;

                    case "MODULE_TYPE_AUTHOR":
                        if (mod.TryGetProperty("module_author", out var ma) && ma.ValueKind == JsonValueKind.Object)
                        {
                            if (ma.TryGetProperty("name", out var nEl) && !string.IsNullOrWhiteSpace(nEl.GetString()))
                            {
                                authorName = nEl.GetString()!;
                            }

                            if (ma.TryGetProperty("mid", out var mEl))
                            {
                                authorId = mEl.ValueKind == JsonValueKind.Number ? mEl.GetInt64().ToString() : (mEl.GetString() ?? authorId);
                            }

                            if (ma.TryGetProperty("face", out var fEl))
                            {
                                avatarUri = NormalizeUri(fEl.GetString()) ?? avatarUri;
                            }

                            if (ma.TryGetProperty("pub_ts", out var ptsEl) && ptsEl.ValueKind == JsonValueKind.Number && ptsEl.GetInt64() > 0)
                            {
                                publishTime = DateTimeOffset.FromUnixTimeSeconds(ptsEl.GetInt64()).ToLocalTime();
                            }
                        }
                        break;

                    case "MODULE_TYPE_STAT":
                        if (mod.TryGetProperty("module_stat", out var ms) && ms.ValueKind == JsonValueKind.Object)
                        {
                            likeCount = ReadStatCount(ms, "like", likeCount);
                            replyCount = ReadStatCount(ms, "comment", replyCount);
                            favoriteCount = ReadStatCount(ms, "favorite", favoriteCount);
                            isLiked ??= ReadStatStatus(ms, "like");
                            isFavorited ??= ReadStatStatus(ms, "favorite");
                        }
                        break;

                    case "MODULE_TYPE_CONTENT":
                        AppendContentParagraphs(mod, sb);
                        break;
                }
            }

            if (sb.Length > 0)
            {
                htmlBody = sb.ToString();
            }
        }
        catch
        {
            // 忽略 JSON 解析异常，交由 DOM 兜底.
        }
    }

    private static void AppendTopAlbumPics(JsonElement mod, StringBuilder sb)
    {
        if (!mod.TryGetProperty("module_top", out var top)
            || !top.TryGetProperty("display", out var display)
            || !display.TryGetProperty("album", out var album)
            || !album.TryGetProperty("pics", out var pics)
            || pics.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var pic in pics.EnumerateArray())
        {
            if (pic.TryGetProperty("url", out var urlEl))
            {
                var uri = NormalizeUri(urlEl.GetString());
                if (uri is not null)
                {
                    sb.Append($"<p><img src=\"{WebUtility.HtmlEncode(uri.OriginalString)}\" /></p>");
                }
            }
        }
    }

    private static void AppendContentParagraphs(JsonElement mod, StringBuilder sb)
    {
        if (!mod.TryGetProperty("module_content", out var mc)
            || !mc.TryGetProperty("paragraphs", out var paras)
            || paras.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var para in paras.EnumerateArray())
        {
            if (para.TryGetProperty("text", out var textObj)
                && textObj.TryGetProperty("nodes", out var nodes)
                && nodes.ValueKind == JsonValueKind.Array)
            {
                var paraHtml = new StringBuilder();
                foreach (var node in nodes.EnumerateArray())
                {
                    var nodeType = node.TryGetProperty("type", out var ntEl) ? ntEl.GetString() : null;
                    if (node.TryGetProperty("word", out var wordObj)
                        && wordObj.TryGetProperty("words", out var wordsEl))
                    {
                        var text = WebUtility.HtmlEncode(wordsEl.GetString() ?? string.Empty).Replace("\n", "<br/>", StringComparison.Ordinal);
                        var isBold = wordObj.TryGetProperty("style", out var styleObj)
                            && styleObj.TryGetProperty("bold", out var boldEl)
                            && boldEl.ValueKind == JsonValueKind.True;
                        paraHtml.Append(isBold ? $"<strong>{text}</strong>" : text);
                    }
                    else if (string.Equals(nodeType, "TEXT_NODE_TYPE_RICH", StringComparison.Ordinal)
                        && node.TryGetProperty("rich", out var richObj))
                    {
                        var label = WebUtility.HtmlEncode(richObj.TryGetProperty("text", out var rtEl) ? (rtEl.GetString() ?? string.Empty) : string.Empty);
                        var jump = richObj.TryGetProperty("jump_url", out var juEl) ? juEl.GetString() : null;
                        var jumpUri = NormalizeUri(jump);
                        if (jumpUri is not null && !string.IsNullOrEmpty(label))
                        {
                            paraHtml.Append($"<a href=\"{WebUtility.HtmlEncode(jumpUri.OriginalString)}\">{label}</a>");
                        }
                        else
                        {
                            paraHtml.Append(label);
                        }
                    }
                    else if (node.TryGetProperty("emoji", out var emojiObj)
                        && emojiObj.TryGetProperty("icon_url", out var iconEl))
                    {
                        var emojiUri = NormalizeUri(iconEl.GetString());
                        if (emojiUri is not null)
                        {
                            paraHtml.Append($"<img src=\"{WebUtility.HtmlEncode(emojiUri.OriginalString)}\" style=\"width:20px;height:20px;vertical-align:middle;\" />");
                        }
                    }
                }

                if (paraHtml.Length > 0)
                {
                    sb.Append("<p>").Append(paraHtml).Append("</p>");
                }
            }

            if (para.TryGetProperty("pic", out var picObj)
                && picObj.TryGetProperty("pics", out var pics)
                && pics.ValueKind == JsonValueKind.Array)
            {
                foreach (var pic in pics.EnumerateArray())
                {
                    if (pic.TryGetProperty("url", out var urlEl))
                    {
                        var uri = NormalizeUri(urlEl.GetString());
                        if (uri is not null)
                        {
                            sb.Append($"<p><img src=\"{WebUtility.HtmlEncode(uri.OriginalString)}\" /></p>");
                        }
                    }
                }
            }

            if (para.TryGetProperty("heading", out var headingObj)
                && headingObj.TryGetProperty("nodes", out var hNodes)
                && hNodes.ValueKind == JsonValueKind.Array)
            {
                var level = headingObj.TryGetProperty("level", out var lvlEl) && lvlEl.ValueKind == JsonValueKind.Number
                    ? Math.Clamp(lvlEl.GetInt32(), 1, 6)
                    : 3;
                sb.Append($"<h{level}>");
                foreach (var node in hNodes.EnumerateArray())
                {
                    if (node.TryGetProperty("word", out var wObj)
                        && wObj.TryGetProperty("words", out var wEl))
                    {
                        sb.Append(WebUtility.HtmlEncode(wEl.GetString() ?? string.Empty));
                    }
                }

                sb.Append($"</h{level}>");
            }

            if (para.TryGetProperty("para_type", out var ptEl) && ptEl.ValueKind == JsonValueKind.Number && ptEl.GetInt32() == 3)
            {
                sb.Append("<hr/>");
            }
        }
    }

    private static string? ExtractArticleBodyFromDom(string pageHtml)
    {
        if (string.IsNullOrWhiteSpace(pageHtml))
        {
            return null;
        }

        var doc = new HtmlDocument();
        doc.LoadHtml(pageHtml);

        var holder = doc.GetElementbyId("read-article-holder")
            ?? doc.DocumentNode.SelectSingleNode("//div[contains(@class,'opus-module-content')]")
            ?? doc.DocumentNode.SelectSingleNode("//div[contains(@class,'opus-read-content')]");
        return holder is not null && !string.IsNullOrWhiteSpace(holder.InnerHtml)
            ? holder.InnerHtml.Trim()
            : null;
    }

    /// <summary>
    /// 从 HTML 中用花括号配对（忽略字符串字面量内的括号与转义）精准截取 <c>window.__INITIAL_STATE__</c> JSON.
    /// </summary>
    private static string? ExtractInitialStateJson(string html)
    {
        const string marker = "__INITIAL_STATE__";
        var markerIdx = html.IndexOf(marker, StringComparison.Ordinal);
        if (markerIdx < 0)
        {
            return null;
        }

        var start = html.IndexOf('{', markerIdx);
        if (start < 0)
        {
            return null;
        }

        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < html.Length; i++)
        {
            var c = html[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (c == '"')
            {
                inString = true;
            }
            else if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return html.Substring(start, i - start + 1);
                }
            }
        }

        return null;
    }

    private static Uri? NormalizeUri(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var url = raw.Trim();
        if (url.StartsWith("//", StringComparison.Ordinal))
        {
            url = "https:" + url;
        }
        else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url[7..];
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null;
    }

    private static int ReadStatCount(JsonElement statsObj, string key, int fallback)
    {
        if (statsObj.TryGetProperty(key, out var item)
            && item.ValueKind == JsonValueKind.Object
            && item.TryGetProperty("count", out var countEl)
            && countEl.ValueKind == JsonValueKind.Number)
        {
            return countEl.GetInt32();
        }

        return fallback;
    }

    private static bool? ReadStatStatus(JsonElement statsObj, string key)
    {
        if (statsObj.TryGetProperty(key, out var item)
            && item.ValueKind == JsonValueKind.Object
            && item.TryGetProperty("status", out var statusEl)
            && statusEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return statusEl.GetBoolean();
        }

        return null;
    }

    private static HttpRequestMessage CreateRequest(string url, string? cookie)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        return req;
    }

    private static string? GetCookieHeader()
    {
        try
        {
            var resolver = GlobalDependencies.Kernel.Get<IBiliCookiesResolver>();
            return resolver?.GetCookieString();
        }
        catch
        {
            return null;
        }
    }

    private static int ReadInt(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number
            ? el.GetInt32()
            : 0;
}
