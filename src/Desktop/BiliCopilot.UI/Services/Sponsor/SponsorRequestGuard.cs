// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Frozen;
using System.Net.Http.Headers;

namespace BiliCopilot.UI.Services.Sponsor;

/// <summary>
/// 空降助手请求的**凭据隔离闸门**：所有发往第三方节点的请求都从这里造，且只带最小头.
/// <para>
/// 这条边界值得单独成文件：B 站凭据（<c>SESSDATA</c> / <c>bili_jct</c> / <c>access_key</c>）一旦被带进
/// 空降助手的请求，等于把账号交给了第三方镜像 —— 而"顺手给 HttpClient 配个 CookieContainer"
/// 或"复用内核那个 HttpClient"恰恰是最容易发生的事。所以这里：
/// <list type="bullet">
/// <item>新请求<b>不带</b> Cookie / Authorization / Referer；</item>
/// <item>发出去之前再扫一遍，发现凭据类头直接判为违规（调用方据此放弃这次请求）. </item>
/// </list>
/// </para>
/// </summary>
public static class SponsorRequestGuard
{
    /// <summary>
    /// 请求里允许出现的头（白名单）：其余一律视为「可能带凭据」.
    /// </summary>
    private static readonly FrozenSet<string> AllowedHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Accept",
        "User-Agent",
        "Accept-Encoding",
        "Content-Type",
        "Content-Length",
        "Cache-Control",
        "If-None-Match",
        "Host",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 造一个 GET 请求（只带 UA 与 Accept）.
    /// </summary>
    /// <param name="uri">目标地址.</param>
    /// <param name="userAgent">UA 串.</param>
    /// <returns>请求.</returns>
    public static HttpRequestMessage CreateReadRequest(Uri uri, string userAgent)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    /// <summary>
    /// 造一个写请求（POST，JSON 体）.
    /// </summary>
    /// <param name="uri">目标地址.</param>
    /// <param name="userAgent">UA 串.</param>
    /// <param name="body">请求体（可为空）.</param>
    /// <returns>请求.</returns>
    public static HttpRequestMessage CreateWriteRequest(Uri uri, string userAgent, byte[]? body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        return request;
    }

    /// <summary>
    /// 发出去之前自检：出现白名单之外的头就返回 <c>false</c>.
    /// </summary>
    /// <param name="request">请求.</param>
    /// <param name="offendingHeader">第一个违规头名（便于日志，不含值）.</param>
    /// <returns>是否干净.</returns>
    public static bool IsCredentialClean(HttpRequestMessage request, out string? offendingHeader)
    {
        offendingHeader = null;
        foreach (var header in request.Headers)
        {
            if (!AllowedHeaders.Contains(header.Key))
            {
                offendingHeader = header.Key;
                return false;
            }
        }

        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
            {
                if (!AllowedHeaders.Contains(header.Key))
                {
                    offendingHeader = header.Key;
                    return false;
                }
            }
        }

        return true;
    }
}