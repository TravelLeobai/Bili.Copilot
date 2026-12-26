// Copyright (c) Bili Copilot. All rights reserved.

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Models.Appearance;
using Richasy.BiliKernel.Models.Article;
using Richasy.BiliKernel.Models.Base;
using Richasy.BiliKernel.Models.Media;
using Richasy.BiliKernel.Models.User;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 专栏文章回退加载器.
/// 当 <c>Richasy.BiliKernel</c> 内置的 <c>ArticleAdapter.ToArticleDetail</c> 因 B 站 Opus/新专栏结构差异
/// 抛出 <see cref="NullReferenceException"/> 时，改用官方 view API + 网页正文提取构建完整 <see cref="ArticleDetail"/>.
/// </summary>
internal static partial class ArticleFallbackLoader
{
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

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

        var cookie = GetCookieHeader();
        var title = identifier.Title ?? string.Empty;
        var authorName = "未知作者";
        var authorId = "0";
        Uri? avatarUri = null;
        var viewCount = 0;
        var likeCount = 0;
        var replyCount = 0;
        var favoriteCount = 0;
        var publishTime = DateTimeOffset.Now;

        // 1. 拉取基础元信息.
        try
        {
            using var viewReq = CreateRequest($"https://api.bilibili.com/x/article/view?id={id}", cookie);
            using var viewResp = await Client.SendAsync(viewReq, cancellationToken).ConfigureAwait(false);
            if (viewResp.IsSuccessStatusCode)
            {
                var json = await viewResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                {
                    if (data.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String)
                    {
                        title = titleEl.GetString() ?? title;
                    }

                    if (data.TryGetProperty("publish_time", out var pubEl) && pubEl.ValueKind == JsonValueKind.Number)
                    {
                        var ts = pubEl.GetInt64();
                        if (ts > 0)
                        {
                            publishTime = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime();
                        }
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
                            var face = fEl.GetString();
                            if (!string.IsNullOrWhiteSpace(face))
                            {
                                avatarUri = new Uri(face.StartsWith("//", StringComparison.Ordinal) ? "https:" + face : face);
                            }
                        }
                    }

                    if (data.TryGetProperty("stats", out var statsEl) && statsEl.ValueKind == JsonValueKind.Object)
                    {
                        viewCount = ReadInt(statsEl, "view");
                        likeCount = ReadInt(statsEl, "like");
                        replyCount = ReadInt(statsEl, "reply");
                        favoriteCount = ReadInt(statsEl, "favorite");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "文章回退加载：view 接口失败 id={Id}", id);
        }

        // 2. 拉取专栏网页 HTML 并提取正文.
        string? htmlBody = null;
        try
        {
            using var pageReq = CreateRequest($"https://www.bilibili.com/read/cv{id}/", cookie);
            using var pageResp = await Client.SendAsync(pageReq, cancellationToken).ConfigureAwait(false);
            if (pageResp.IsSuccessStatusCode)
            {
                var pageHtml = await pageResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                htmlBody = ExtractArticleBodyHtml(pageHtml);
            }
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "文章回退加载：网页正文抓取失败 id={Id}", id);
        }

        if (string.IsNullOrWhiteSpace(htmlBody))
        {
            return null;
        }

        var updatedId = new ArticleIdentifier(id, title, identifier.Summary, identifier.Cover);
        var userProfile = new UserProfile(authorId, authorName, avatarUri is not null ? new BiliImage(avatarUri) : null);
        var userDetail = new UserDetailProfile(userProfile);
        var userCard = new UserCard(userDetail, new UserCommunityInformation(authorId));
        var community = new ArticleCommunityInformation(id, viewCount, favoriteCount, likeCount, replyCount, 0, 0);
        return new ArticleDetail(updatedId, userCard, community, htmlBody, publishTime, [], false, false);
    }

    private static string? ExtractArticleBodyHtml(string pageHtml)
    {
        if (string.IsNullOrWhiteSpace(pageHtml))
        {
            return null;
        }

        var doc = new HtmlDocument();
        doc.LoadHtml(pageHtml);

        // 传统专栏节点.
        var holder = doc.GetElementbyId("read-article-holder");
        if (holder is not null && !string.IsNullOrWhiteSpace(holder.InnerHtml))
        {
            return holder.InnerHtml.Trim();
        }

        // 新版 Opus 专栏节点.
        var opusNode = doc.DocumentNode.SelectSingleNode("//div[contains(@class,'opus-module-content')]")
            ?? doc.DocumentNode.SelectSingleNode("//div[contains(@class,'opus-read-content')]");
        if (opusNode is not null && !string.IsNullOrWhiteSpace(opusNode.InnerHtml))
        {
            return opusNode.InnerHtml.Trim();
        }

        // 回退解析 __INITIAL_STATE__.
        var match = InitialStateRegex().Match(pageHtml);
        if (match.Success)
        {
            try
            {
                using var stateDoc = JsonDocument.Parse(match.Groups[1].Value);
                if (stateDoc.RootElement.TryGetProperty("readInfo", out var readInfo)
                    && readInfo.TryGetProperty("content", out var contentEl)
                    && contentEl.ValueKind == JsonValueKind.String)
                {
                    var content = contentEl.GetString();
                    if (!string.IsNullOrWhiteSpace(content))
                    {
                        return content;
                    }
                }

                if (stateDoc.RootElement.TryGetProperty("detail", out var detail)
                    && detail.TryGetProperty("modules", out var modules)
                    && modules.ValueKind == JsonValueKind.Array)
                {
                    var sb = new StringBuilder();
                    foreach (var mod in modules.EnumerateArray())
                    {
                        if (!mod.TryGetProperty("module_content", out var mc)
                            || !mc.TryGetProperty("paragraphs", out var paras)
                            || paras.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        foreach (var para in paras.EnumerateArray())
                        {
                            if (para.TryGetProperty("text", out var textObj)
                                && textObj.TryGetProperty("nodes", out var nodes)
                                && nodes.ValueKind == JsonValueKind.Array)
                            {
                                sb.Append("<p>");
                                foreach (var node in nodes.EnumerateArray())
                                {
                                    if (node.TryGetProperty("word", out var wordObj)
                                        && wordObj.TryGetProperty("words", out var wordsEl))
                                    {
                                        sb.Append(WebUtility.HtmlEncode(wordsEl.GetString() ?? string.Empty));
                                    }
                                }
                                sb.Append("</p>");
                            }

                            if (para.TryGetProperty("pic", out var picObj)
                                && picObj.TryGetProperty("pics", out var pics)
                                && pics.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var pic in pics.EnumerateArray())
                                {
                                    if (pic.TryGetProperty("url", out var urlEl))
                                    {
                                        var url = urlEl.GetString();
                                        if (!string.IsNullOrWhiteSpace(url))
                                        {
                                            if (url.StartsWith("//", StringComparison.Ordinal))
                                            {
                                                url = "https:" + url;
                                            }
                                            sb.Append($"<p><img src=\"{WebUtility.HtmlEncode(url)}\" /></p>");
                                        }
                                    }
                                }
                            }
                        }
                    }

                    if (sb.Length > 0)
                    {
                        return sb.ToString();
                    }
                }
            }
            catch
            {
                // 忽略 JSON 解析失败.
            }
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

    [GeneratedRegex(@"window\.__INITIAL_STATE__\s*=\s*(\{.*?\});\s*\(function", RegexOptions.Singleline)]
    private static partial Regex InitialStateRegex();
}
