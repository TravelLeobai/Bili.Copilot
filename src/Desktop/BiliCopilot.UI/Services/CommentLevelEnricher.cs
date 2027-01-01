// Copyright (c) Bili Copilot. All rights reserved.

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 拉一页评论的发送者等级，供「屏蔽低等级用户」过滤用.
/// <para>
/// 为什么要自己请求：内核的 <c>CommentInformation.User</c> 是 <c>UserProfile</c>，
/// 里面只有 Id / Name / Avatar，<b>没有等级</b>（<c>level_info.current_level</c> 在解析时被丢掉），
/// 所以只靠内核模型无法按等级过滤。这里按页取一次原始 JSON，
/// 与 <see cref="CommentEmoteEnricher"/> 用的是同一个端点、同样的分页与排序参数，
/// 保证 rpid 能对上列表里的条目。
/// </para>
/// </summary>
internal static class CommentLevelEnricher
{
    private static readonly HttpClient Client = CreateClient();

    /// <summary>
    /// 取一页评论的 rpid → 等级映射.
    /// </summary>
    /// <param name="oid">评论对象 id（视频 aid）.</param>
    /// <param name="targetType">评论类型（1 视频 / 12 专栏 …）.</param>
    /// <param name="page">页码（从 1 开始）.</param>
    /// <param name="cookie">登录态.</param>
    /// <param name="logger">日志.</param>
    /// <param name="sort">排序（2 热门 / 0 时间），必须与列表一致，否则 rpid 对不上.</param>
    /// <returns>rpid → 等级；拿不到时返回空字典（调用方按「等级未知」处理，不过滤）.</returns>
    public static async Task<IReadOnlyDictionary<string, int>> FetchAsync(
        string oid,
        int targetType,
        int page,
        string cookie,
        ILogger? logger = null,
        int sort = 2)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(oid) || page <= 0)
        {
            return result;
        }

        var url = $"https://api.bilibili.com/x/v2/reply?type={targetType}&oid={oid}&sort={sort}&ps=20&pn={page}&nohot=1";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            request.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com");
            if (!string.IsNullOrWhiteSpace(cookie))
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }

            using var response = await Client.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogDebug("评论等级：第 {Page} 页请求失败，HTTP {Code}", page, (int)response.StatusCode);
                return result;
            }

            var jsonBytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);

            // 原生零拷贝路径：一次扫完 data.replies[]，直接从原始 UTF-8 字节取 rpid 与等级，不建 JsonDocument DOM。
            // 原生不可用或 JSON 非法时返回 false，落到下面的 System.Text.Json 托管实现。
            if (NativeJsonScanner.TryExtractCommentLevels(jsonBytes, result))
            {
                logger?.LogDebug("评论等级：第 {Page} 页拿到 {Count} 条等级（oid={Oid}）", page, result.Count, oid);
                return result;
            }

            using var document = JsonDocument.Parse(jsonBytes);
            if (!document.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("replies", out var replies)
                || replies.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var reply in replies.EnumerateArray())
            {
                if (!reply.TryGetProperty("rpid_str", out var rpidElement) || rpidElement.ValueKind != JsonValueKind.String)
                {
                    if (!reply.TryGetProperty("rpid", out var rpidNumber) || rpidNumber.ValueKind != JsonValueKind.Number)
                    {
                        continue;
                    }

                    rpidElement = rpidNumber;
                }

                var rpid = rpidElement.ValueKind == JsonValueKind.Number
                    ? rpidElement.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : rpidElement.GetString();

                if (string.IsNullOrEmpty(rpid)
                    || !reply.TryGetProperty("member", out var member)
                    || !member.TryGetProperty("level_info", out var levelInfo)
                    || !levelInfo.TryGetProperty("current_level", out var levelElement)
                    || levelElement.ValueKind != JsonValueKind.Number)
                {
                    continue;
                }

                result[rpid] = levelElement.GetInt32();
            }

            logger?.LogDebug("评论等级：第 {Page} 页拿到 {Count} 条等级（oid={Oid}）", page, result.Count, oid);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "评论等级：拉取第 {Page} 页失败，按等级未知处理", page);
        }

        return result;
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };

        var client = new HttpClient(Http3Experiment.WrapHandler(handler))
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        Http3Experiment.ApplyClientDefaults(client);
        return client;
    }
}
