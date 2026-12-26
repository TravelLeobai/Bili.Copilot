// Copyright (c) Bili Copilot. All rights reserved.

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace BiliCopilot.UI.Services.Danmaku;

/// <summary>
/// 视频弹幕互动操作（点赞 / 取消点赞、添加账号端弹幕屏蔽规则）.
/// </summary>
internal static class DanmakuActionService
{
    private const string ThumbupUrl = "https://api.bilibili.com/x/v2/dm/thumbup/add";
    private const string AddFilterUrl = "https://api.bilibili.com/x/dm/filter/user/add";
    private const string Referer = "https://www.bilibili.com/";
    private const string Origin = "https://www.bilibili.com";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36";

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(12),
    };

    /// <summary>
    /// 对单条弹幕点赞或取消点赞（<c>x/v2/dm/thumbup/add</c>）.
    /// </summary>
    public static async Task<(bool Ok, string Message)> LikeDanmakuAsync(
        string cid,
        string dmid,
        bool like,
        string? cookie,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(cid) || string.IsNullOrWhiteSpace(dmid))
        {
            return (false, "缺少弹幕 ID，无法点赞");
        }

        if (string.IsNullOrWhiteSpace(cookie))
        {
            return (false, "请先登录 B 站账号");
        }

        var csrf = ExtractCookieValue(cookie, "bili_jct");
        if (string.IsNullOrWhiteSpace(csrf))
        {
            return (false, "登录态缺少 csrf（bili_jct），请重新登录");
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, ThumbupUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["oid"] = cid.Trim(),
                    ["dmid"] = dmid.Trim(),
                    ["op"] = like ? "1" : "2",
                    ["platform"] = "web_player",
                    ["csrf"] = csrf,
                }),
            };
            AttachHeaders(req, cookie);

            using var resp = await Client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                logger?.LogWarning("弹幕点赞请求失败：HTTP {Code} cid={Cid} dmid={DmId}", (int)resp.StatusCode, cid, dmid);
                return (false, $"请求失败：HTTP {(int)resp.StatusCode}");
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var code = doc.RootElement.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number
                ? codeEl.GetInt32()
                : -1;
            var msg = doc.RootElement.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String
                ? (msgEl.GetString() ?? string.Empty)
                : string.Empty;

            // 65006 = 已赞过；65004 = 取消赞时原本未赞过，均视作幂等成功.
            if (code == 0 || (like && code == 65006) || (!like && code == 65004))
            {
                logger?.LogInformation("弹幕{Op}成功：cid={Cid} dmid={DmId} code={Code}", like ? "点赞" : "取消点赞", cid, dmid, code);
                return (true, like ? "已点赞弹幕" : "已取消弹幕点赞");
            }

            var friendly = code switch
            {
                -101 => "请先登录 B 站账号",
                -111 => "登录校验失败，请重新登录",
                36106 => "该弹幕已被删除",
                36805 => "当前视频禁止点赞弹幕",
                _ => string.IsNullOrWhiteSpace(msg) ? $"操作失败（{code}）" : msg,
            };
            logger?.LogWarning("弹幕点赞接口返回错误：code={Code} msg={Msg} cid={Cid} dmid={DmId}", code, msg, cid, dmid);
            return (false, friendly);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "弹幕点赞异常 cid={Cid} dmid={DmId}", cid, dmid);
            return (false, "网络异常，请稍后重试");
        }
    }

    /// <summary>
    /// 将屏蔽规则同步添加到 B 站账号端（<c>x/dm/filter/user/add</c>）.
    /// </summary>
    public static async Task<(bool Ok, string Message)> AddCloudFilterRuleAsync(
        int type,
        string filter,
        string? cookie,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var trimmed = filter?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed) || string.IsNullOrWhiteSpace(cookie))
        {
            return (false, "未登录，仅在本地屏蔽");
        }

        var csrf = ExtractCookieValue(cookie, "bili_jct");
        if (string.IsNullOrWhiteSpace(csrf))
        {
            return (false, "缺少 csrf，仅在本地屏蔽");
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, AddFilterUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["type"] = type.ToString(),
                    ["filter"] = trimmed,
                    ["csrf"] = csrf,
                }),
            };
            AttachHeaders(req, cookie);

            using var resp = await Client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                logger?.LogWarning("同步弹幕屏蔽规则失败：HTTP {Code}", (int)resp.StatusCode);
                return (false, $"已本地屏蔽（云端 HTTP {(int)resp.StatusCode}）");
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var code = doc.RootElement.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number
                ? codeEl.GetInt32()
                : -1;
            if (code is 0 or 36004)
            {
                // 36004 = 规则已存在.
                logger?.LogInformation("弹幕屏蔽规则已同步至账号：type={Type} filter={Filter} code={Code}", type, trimmed, code);
                return (true, "已屏蔽并同步至账号");
            }

            var msg = doc.RootElement.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String
                ? (msgEl.GetString() ?? string.Empty)
                : string.Empty;
            logger?.LogWarning("同步弹幕屏蔽规则接口返回错误：code={Code} msg={Msg}", code, msg);
            return (false, string.IsNullOrWhiteSpace(msg) ? $"已本地屏蔽（云端错误 {code}）" : $"已本地屏蔽（{msg}）");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "同步弹幕屏蔽规则异常");
            return (false, "已本地屏蔽（云端同步失败）");
        }
    }

    private static void AttachHeaders(HttpRequestMessage req, string cookie)
    {
        req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.TryAddWithoutValidation("Referer", Referer);
        req.Headers.TryAddWithoutValidation("Origin", Origin);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
    }

    private static string ExtractCookieValue(string cookie, string name)
    {
        foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var idx = part.IndexOf('=');
            if (idx > 0 && part[..idx].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return part[(idx + 1)..];
            }
        }

        return string.Empty;
    }
}
