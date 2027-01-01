// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Danmaku;
using Richasy.BiliKernel.Models.Danmaku;
using System.Net;

namespace BiliCopilot.UI.Services.Danmaku;

/// <summary>
/// 分段弹幕的「原始 protobuf → Rust 解码」路径.
/// <para>
/// BiliKernel 的 <c>GetSegmentDanmakusWithGrpcAsync</c> 在包内部直接完成了 protobuf 解析，
/// 拿不到原始字节；这里先请求公开的 <c>x/v2/dm/web/seg.so</c>（同一个
/// <c>DmSegMobileReply</c>），把解码交给 Rust 的 <c>bili_danmaku_pb_*</c>；
/// 任意一步失败都返回 <see langword="null"/>，由调用方回退到 BiliKernel 的原有路径.
/// </para>
/// <para>
/// 只读：只发 GET，不带 csrf.
/// </para>
/// </summary>
internal static class DanmakuSegmentNativeLoader
{
    private const string Referer = "https://www.bilibili.com/";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36";

    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(Http3Experiment.WrapHandler(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
        }))
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        Http3Experiment.ApplyClientDefaults(client);
        return client;
    }

    /// <summary>
    /// 尝试用原生解码器解析一个弹幕分段.
    /// </summary>
    /// <param name="aid">视频 aid.</param>
    /// <param name="cid">分 P 的 cid（接口里的 oid）.</param>
    /// <param name="segmentIndex">分段序号（从 1 开始）.</param>
    /// <param name="cookie">Cookie 字符串（可为空）.</param>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>成功返回列表（可能为空）；原生不可用 / 请求失败 / 解码失败返回 null.</returns>
    internal static async Task<IReadOnlyList<DanmakuInformation>?> TryGetAsync(
        string aid,
        string cid,
        int segmentIndex,
        string? cookie,
        CancellationToken cancellationToken)
    {
        if (!NativeDanmakuEngine.IsProtobufDecoderUsable
            || string.IsNullOrEmpty(aid)
            || string.IsNullOrEmpty(cid)
            || segmentIndex <= 0)
        {
            return null;
        }

        try
        {
            // 与 x/v2/dm/web/seg.so 的公开参数约定一致：oid = cid，pid = aid。
            var url = $"https://api.bilibili.com/x/v2/dm/web/seg.so?type=1&oid={Uri.EscapeDataString(cid)}&pid={Uri.EscapeDataString(aid)}&segment_index={segmentIndex}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(cookie))
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }

            request.Headers.TryAddWithoutValidation("Referer", Referer);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

            using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var payload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (payload.Length == 0)
            {
                // 空响应等价于本段没有弹幕，不必再回退重拉一次.
                return [];
            }

            // 匿名 / 风控时返回 JSON 错误体而不是 protobuf.
            if (payload[0] == (byte)'{')
            {
                return null;
            }

            return NativeDanmakuEngine.TryDecodeDanmakuProtobuf(payload, out var list)
                ? list
                : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // 网络 / 协议 / 解码任何失败都回退到 BiliKernel 的 gRPC 路径.
            return null;
        }
    }
}
