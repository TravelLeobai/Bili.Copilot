// Copyright (c) Bili Copilot. All rights reserved.

using System.Net;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 共享 HTTP 客户端与请求头常量，避免各个服务重复创建 <see cref="HttpClient"/> / <see cref="SocketsHttpHandler"/> 与不一致的 UA 版本.
/// </summary>
internal static class SharedHttp
{
    /// <summary>
    /// 统一的桌面端浏览器 User-Agent.
    /// </summary>
    public const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    /// <summary>
    /// 通用短超时客户端（15s，适用于 B 站接口、图片、动态与文章回退请求）.
    /// </summary>
    public static HttpClient Default { get; } = CreateClient(TimeSpan.FromSeconds(15));

    /// <summary>
    /// 常规 AI 请求客户端（25s，适用于评论/推荐过滤与余额/模型校验）.
    /// </summary>
    public static HttpClient Ai { get; } = CreateClient(TimeSpan.FromSeconds(25));

    /// <summary>
    /// 长超时 AI 请求客户端（60s，适用于兴趣分析、字幕分析等较慢模型请求）.
    /// </summary>
    public static HttpClient AiLong { get; } = CreateClient(TimeSpan.FromSeconds(60));

    /// <summary>
    /// 创建带连接池生命周期管理与自动解压的标准 <see cref="SocketsHttpHandler"/>.
    /// </summary>
    public static SocketsHttpHandler CreateHandler(bool allowAutoRedirect = true)
        => new()
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = allowAutoRedirect,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };

    /// <summary>
    /// 创建指定超时的共享配置 <see cref="HttpClient"/>.
    /// </summary>
    public static HttpClient CreateClient(TimeSpan timeout, bool allowAutoRedirect = true)
    {
        var client = new HttpClient(Http3Experiment.WrapHandler(CreateHandler(allowAutoRedirect)))
        {
            Timeout = timeout,
        };
        Http3Experiment.ApplyClientDefaults(client);
        return client;
    }
}
