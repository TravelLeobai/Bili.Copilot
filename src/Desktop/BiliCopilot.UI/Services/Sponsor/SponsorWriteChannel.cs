// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services.Sponsor;

/// <summary>
/// 一次写操作（提交片段 / 投票 / 上报已看）的结局.
/// </summary>
public enum SponsorWriteStatus
{
    /// <summary>没发出去（本地前置检查没过、被取消）.</summary>
    NotSent,

    /// <summary>服务器明确拒了（4xx）.</summary>
    Rejected,

    /// <summary>服务器明确接了（2xx）.</summary>
    Sent,

    /// <summary>发出去了但不知道结果（超时、连接中断、5xx/408/429）.</summary>
    OutcomeUnknown,
}

/// <summary>
/// 写操作结果.
/// </summary>
/// <param name="Status">结局.</param>
/// <param name="HttpStatus">HTTP 状态码（有的话）.</param>
/// <param name="Detail">说明标记.</param>
public readonly record struct SponsorWriteResult(SponsorWriteStatus Status, int? HttpStatus, string Detail);

/// <summary>
/// 空降助手的**写通道**：只发一次、只走 HTTPS、绝不自动重发.
/// <para>
/// 为什么单开一个类而不是复用读通道：读可以随便重试（幂等），写不行。
/// 提交片段、投票、上报已看这些操作在服务端是**非幂等**的 —— 超时重发一次，
/// 轻则被当成刷票、重则触发上游的防滥用限流，用户在服务端留下两条相反的记录.
/// 所以这里的约定是：一旦跨过"已发出"这条线，任何异常都只返回
/// <see cref="SponsorWriteStatus.OutcomeUnknown"/>，由调用方自己去查（或干脆下次再提交）.
/// </para>
/// <para>
/// 另外：目标地址由 <see cref="SponsorServerRegistry.GetWriteTarget"/> 决定，
/// 它保证**只有 HTTPS** —— 明文镜像永远拿不到写入，哪怕用户在设置里填了一个 http 地址.
/// </para>
/// </summary>
public static class SponsorWriteChannel
{
    /// <summary>
    /// 发一次写请求.
    /// </summary>
    /// <param name="http">HTTP 客户端（调用方负责 <c>UseCookies = false</c>）.</param>
    /// <param name="registry">节点注册表.</param>
    /// <param name="customServerAddress">自定义地址（可为空）.</param>
    /// <param name="relativePath">相对路径，例如 <c>api/skipSegments</c>.</param>
    /// <param name="body">请求体.</param>
    /// <param name="userAgent">UA.</param>
    /// <param name="timeout">超时（只影响这一次等待，不影响是否重发）.</param>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>结局.</returns>
    public static async Task<SponsorWriteResult> SendOnceAsync(
        HttpClient http,
        SponsorServerRegistry registry,
        string? customServerAddress,
        string relativePath,
        byte[]? body,
        string userAgent,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new SponsorWriteResult(SponsorWriteStatus.NotSent, null, "CancelledBeforeDispatch");
        }

        var target = registry.GetWriteTarget(customServerAddress);
        if (!string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            // GetWriteTarget 保证是 HTTPS；真走到这里说明有人改了它，这里必须挡住而不是"尽力而为".
            return new SponsorWriteResult(SponsorWriteStatus.NotSent, null, "InsecureWriteTarget");
        }

        using var request = SponsorRequestGuard.CreateWriteRequest(new Uri(target, relativePath), userAgent, body);
        if (!SponsorRequestGuard.IsCredentialClean(request, out var offending))
        {
            return new SponsorWriteResult(SponsorWriteStatus.NotSent, null, $"CredentialHeaderBlocked:{offending}");
        }

        var dispatched = false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            dispatched = true;
            using var response = await http.SendAsync(request, cts.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                return new SponsorWriteResult(SponsorWriteStatus.Sent, status, "Ok");
            }

            return status is 408 or 429 || status >= 500
                ? new SponsorWriteResult(SponsorWriteStatus.OutcomeUnknown, status, "ServerUncertain")
                : new SponsorWriteResult(SponsorWriteStatus.Rejected, status, "Rejected");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 注意区分：我们自己设的 timeout 触发 = 已发出但没等到结果；调用方取消 = 同样已发出.
            return new SponsorWriteResult(SponsorWriteStatus.OutcomeUnknown, null, dispatched ? "TimedOutAfterDispatch" : "CancelledBeforeDispatch");
        }
        catch (Exception)
        {
            return new SponsorWriteResult(SponsorWriteStatus.OutcomeUnknown, null, "TransportFailureAfterDispatch");
        }
    }
}