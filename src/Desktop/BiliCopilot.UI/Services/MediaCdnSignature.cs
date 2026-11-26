// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services;

/// <summary>
/// 判断一个 B 站播放地址的签名是不是「绑在具体节点上」的。
/// <para>
/// 背景（实测结论，不是猜的）：<c>upsig</c> 只对 query 参数签名、不含主机名，所以
/// <b>普通 upos 节点之间</b>互换 host 仍然 206；但 mcdn / P2P 节点的地址多一层
/// <c>/v1/resource/</c> 路径、签名参数是 <c>os=mcdn</c> + <c>mcdnid</c>，用的是另一套体系，
/// 把它换到 <c>upos-*.bilivideo.com</c> 上会 **100% 403**，且换 Cookie / Referer / Range 都救不回来。
/// </para>
/// <para>
/// 所以这类地址只能原样使用（原 host 通常是能通的），不能参与 CDN 主机替换。
/// </para>
/// </summary>
internal static class MediaCdnSignature
{
    private static readonly string[] NodeBoundHostSuffixes =
    [
        ".mcdn.bilivideo.cn",
        ".mcdn.bilivideo.com",
        ".mcdn.bilivideo.net",
        ".szbdyd.com",
        ".mountaintoys.cn",
        ".nexusedgeio.com",
        ".ahdohpiechei.com",
    ];

    /// <summary>
    /// 签名是否绑定到该节点（不能换 host）.
    /// </summary>
    /// <param name="url">播放地址.</param>
    /// <returns>true 表示不要替换主机名.</returns>
    public static bool IsBoundToHost(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host;
        foreach (var suffix in NodeBoundHostSuffixes)
        {
            if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // P2P 节点地址的标志性路径.
        if (uri.AbsolutePath.Contains("/v1/resource/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 签名参数里明说是 mcdn.
        var query = uri.Query;
        return query.Contains("os=mcdn", StringComparison.OrdinalIgnoreCase)
            || query.Contains("mcdnid=", StringComparison.OrdinalIgnoreCase);
    }
}
