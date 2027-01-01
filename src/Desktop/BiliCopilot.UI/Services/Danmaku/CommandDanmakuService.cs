// Copyright (c) Bili Copilot. All rights reserved.

using Richasy.BiliKernel.Bili.Authorization;
using System.Net;

namespace BiliCopilot.UI.Services.Danmaku;

/// <summary>
/// 拉取互动弹幕（commandDanmaku）.
/// <para>
/// 数据源是 <c>x/v2/dm/web/view</c>：返回 protobuf 的 <c>DmViewReply</c>，互动弹幕在它的
/// <c>commandDms</c>（字段 9）里，与普通滚动弹幕用的 <c>DmSegMobileReply.elems</c> 是两条不同的接口.
/// 本仓内核包没有这一路（也没有 <c>DmViewReply</c> 生成类型），所以这里照 <c>SeasonSubscriptionService</c>
/// 的做法自己发一次带 Cookie 的 GET.
/// </para>
/// <para>
/// 只读：只 GET，不带 csrf，不发任何写请求（投票/评分提交一律不做，见提交说明的边界）.
/// 拿不到就返回空列表 —— 渲染层拿到空列表就什么都不显示.
/// </para>
/// </summary>
public sealed class CommandDanmakuService
{
    private const string Referer = "https://www.bilibili.com/";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36";

    /// <summary>同一分 P 的结果缓存时长：互动弹幕在一场播放里不会变，换 P 才需要重拉.</summary>
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);

    /// <summary>最多记几个分 P 的缓存（一部视频的分 P 数通常远小于这个）.</summary>
    private const int CacheCapacity = 8;

    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
        };
        var client = new HttpClient(Http3Experiment.WrapHandler(handler))
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        Http3Experiment.ApplyClientDefaults(client);
        return client;
    }

    private readonly IBiliCookiesResolver _cookies;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, (long LoadedAt, IReadOnlyList<CommandDanmakuItem> Items)> _cache = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="CommandDanmakuService"/> class.
    /// </summary>
    /// <param name="cookies">Cookie 解析器（读接口用；匿名也能请求，但登录态下数据更全）.</param>
    /// <param name="timeProvider">用于计算缓存存活时间的单调时钟。</param>
    public CommandDanmakuService(IBiliCookiesResolver cookies, TimeProvider? timeProvider = null)
    {
        _cookies = cookies;
        _clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// 取某个分 P 的互动弹幕；失败返回空列表（不抛）.
    /// </summary>
    /// <param name="aid">视频 oid（UGC 为 aid）.</param>
    /// <param name="cid">分 P 的 cid.</param>
    /// <param name="cancellationToken">取消令牌.</param>
    public async Task<IReadOnlyList<CommandDanmakuItem>> GetAsync(string aid, string cid, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(aid) || string.IsNullOrEmpty(cid))
        {
            return [];
        }

        var key = $"{aid}:{cid}";
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var cached) && _clock.GetElapsedTime(cached.LoadedAt) < CacheLifetime)
            {
                return cached.Items;
            }
        }

        var items = await FetchAsync(aid, cid, cancellationToken).ConfigureAwait(false);
        if (items.Count > 0)
        {
            lock (_gate)
            {
                if (_cache.Count >= CacheCapacity && !_cache.ContainsKey(key))
                {
                    _cache.Clear();
                }

                _cache[key] = (_clock.GetTimestamp(), items);
            }
        }

        return items;
    }

    private async Task<IReadOnlyList<CommandDanmakuItem>> FetchAsync(string aid, string cid, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                // 参数顺序以实测为准（verify-e 三步闭环）：这一族接口是 oid=**cid**、pid=**aid**，不是反过来。
            // oid={aid}&pid={cid} 会稳定返回 404（实测）；oid={cid}&pid={aid} 返回 200 + 真实 protobuf。
            // 写反的后果是整条互动弹幕功能永远不生效（只有一行 404 日志，卡片永不出现），且看起来像"样本没有互动弹幕"。
            $"https://api.bilibili.com/x/v2/dm/web/view?type=1&oid={Uri.EscapeDataString(cid)}&pid={Uri.EscapeDataString(aid)}");
            var cookie = _cookies.GetCookieString();
            if (!string.IsNullOrEmpty(cookie))
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }

            request.Headers.TryAddWithoutValidation("Referer", Referer);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

            using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Serilog.Log.Information("互动弹幕：{Status}（aid={Aid} cid={Cid}），不显示卡片", (int)response.StatusCode, aid, cid);
                return [];
            }

            var payload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (payload.Length == 0)
            {
                Serilog.Log.Information("互动弹幕：空响应（aid={Aid} cid={Cid}），按没有互动弹幕处理", aid, cid);
                return [];
            }

            // 匿名/接口不通时返回的是 JSON 错误体，不是 protobuf：先认出来，别把错误 JSON 当二进制解.
            if (payload.Length > 2 && payload[0] == (byte)'{')
            {
                var text = System.Text.Encoding.UTF8.GetString(payload, 0, Math.Min(payload.Length, 120));
                Serilog.Log.Information("互动弹幕：接口返回 JSON 而非 protobuf（aid={Aid} cid={Cid}）：{Text}", aid, cid, text);
                return [];
            }

            var items = CommandDanmakuParser.ParseDmView(payload);
            Serilog.Log.Information("互动弹幕：aid={Aid} cid={Cid} 解析出 {Count} 条", aid, cid, items.Count);
            return items;
        }
        catch (OperationCanceledException)
        {
            return [];
        }
        catch (Exception ex)
        {
            Serilog.Log.Information(ex, "互动弹幕：取数失败（aid={Aid} cid={Cid}），按没有互动弹幕处理", aid, cid);
            return [];
        }
    }
}
