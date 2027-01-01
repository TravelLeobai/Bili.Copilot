// Copyright (c) Bili Copilot. All rights reserved.

using System.Net;

namespace BiliCopilot.UI.Extensions;

internal static class InternalHttpExtensions
{
    /// <summary>
    /// 视频用户代理.
    /// </summary>
    public const string VideoUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/116.0.0.0 Safari/537.36 Edg/116.0.1938.69";

    /// <summary>
    /// 直播用户代理.
    /// </summary>
    public const string LiveUserAgent = "Mozilla/5.0 BiliDroid/1.12.0 (bbcallen@gmail.com)";

    /// <summary>
    /// 视频来源.
    /// </summary>
    public const string VideoReferer = "https://www.bilibili.com";

    /// <summary>
    /// 直播来源.
    /// </summary>
    public const string LiveReferer = "https://live.bilibili.com";

    public static readonly HttpClient ImageClient = GetImageClient();

    /// <summary>
    /// 获取图片下载客户端.
    /// </summary>
    /// <returns></returns>
    private static HttpClient GetImageClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            PreAuthenticate = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            UseCookies = false, // Emby API does not use cookies for authentication
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, _, _, _) => true, // Bypass SSL validation for self-signed certificates (not recommended for production)
            },
        };

        HttpMessageHandler pipeline = BiliCopilot.UI.Services.Http3Experiment.WrapHandler(handler, HttpVersion.Version20);
        if (BiliCopilot.UI.Services.ImageDiagnostics.IsEnabled)
        {
            pipeline = new BiliCopilot.UI.Services.ImageDiagnostics.TimingHandler(pipeline);
        }

        var client = new HttpClient(pipeline);
        BiliCopilot.UI.Services.Http3Experiment.ApplyClientDefaults(client, HttpVersion.Version20);
        client.DefaultRequestHeaders.Add("User-Agent", VideoUserAgent);
        return client;
    }
}
