// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 地址身份：播放地址这一次签发的坐标（host + 路径 + 签名到期时间 + 第几次轮换）.
/// <para>
/// 为什么要跟 <see cref="MediaStreamIdentity"/> 分开：内容身份回答「这是不是同一份媒体」，
/// 决定缓存 key，必须对 host / 签名不敏感；地址身份回答「这一次是从哪个节点、什么时候过期」，
/// 决定何时该续期、什么时候可以换备用节点。两者混在一起，就会出现「换个 CDN 就当新内容」
/// 或者「换了签名还以为字节一样」这类错误。
/// </para>
/// <para>
/// 换地址的安全边界：只允许换到<b>路径相同</b>的地址（同一份对象在不同镜像上的坐标），
/// 因为路径就是内容身份里的指纹；路径不同一律拒绝，宁可报失败也不拼字节。
/// </para>
/// </summary>
public sealed class MediaUpstreamAddress
{
    private string _url;
    private long _generation;

    /// <summary>
    /// Initializes a new instance of the <see cref="MediaUpstreamAddress"/> class.
    /// </summary>
    /// <param name="url">播放地址（带签名，只在本进程内使用）.</param>
    public MediaUpstreamAddress(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        _url = url;
        Host = ReadHost(url);
        Path = ReadPath(url);
        SignedDeadlineUnixSeconds = MediaUrlFingerprint.TryGetDeadline(url, out var deadline) ? deadline : null;
    }

    /// <summary>
    /// 当前地址（已经过签名的完整 URL，绝不出现在日志里）.
    /// </summary>
    public string Url => Volatile.Read(ref _url);

    /// <summary>
    /// 当前节点主机名.
    /// </summary>
    public string Host { get; private set; }

    /// <summary>
    /// 当前地址的路径（= 内容身份里的指纹，换节点时必须一致）.
    /// </summary>
    public string Path { get; private set; }

    /// <summary>
    /// 签名里的 deadline（Unix 秒）；地址不带 deadline 时为 null.
    /// </summary>
    public long? SignedDeadlineUnixSeconds { get; private set; }

    /// <summary>
    /// 第几次轮换：0 = 解析器给的原地址，每成功换一次 +1。用于日志与「一轮只续期一次」的上限.
    /// </summary>
    public long Generation => Volatile.Read(ref _generation);

    /// <summary>
    /// 签名还剩多久过期（按当前 UTC 时间算）；不带 deadline 时为 null.
    /// </summary>
    public TimeSpan? RemainingLifetime => RemainingLifetimeAt(DateTimeOffset.UtcNow);

    /// <summary>
    /// 签名还剩多久过期（可注入当前时间，便于测试）.
    /// </summary>
    /// <param name="now">当前时间.</param>
    /// <returns>剩余寿命；不带 deadline 时为 null.</returns>
    public TimeSpan? RemainingLifetimeAt(DateTimeOffset now)
        => SignedDeadlineUnixSeconds is { } deadline
            ? TimeSpan.FromSeconds(deadline - now.ToUnixTimeSeconds())
            : null;

    /// <summary>
    /// 签名是否即将过期（剩余寿命不足 <paramref name="margin"/>）.
    /// <para>
    /// 不带 deadline 的地址返回 false：没有到期证据，就不该凭空判它过期（§5.4 只按证据处置）.
    /// </para>
    /// </summary>
    /// <param name="margin">余量阈值.</param>
    /// <param name="now">当前时间.</param>
    /// <returns>是否即将过期.</returns>
    public bool IsNearExpiry(TimeSpan margin, DateTimeOffset? now = null)
        => RemainingLifetimeAt(now ?? DateTimeOffset.UtcNow) is { } left && left <= margin;

    /// <summary>
    /// 判断另一个地址是不是「同一份媒体实体的另一个坐标」：只比路径，不比 host / 签名.
    /// </summary>
    /// <param name="other">另一个地址.</param>
    /// <returns>是否同实体.</returns>
    public bool IsSameEntityAs(MediaUpstreamAddress? other)
        => other is not null
            && !string.IsNullOrEmpty(Path)
            && string.Equals(Path, other.Path, StringComparison.Ordinal);

    /// <summary>
    /// 原地换地址（换节点 / 续期后刷新地址）.
    /// <para>
    /// 只在「同一路径」时接受：路径不同意味着可能不是同一份字节，拼接会毁掉缓存正确性，
    /// 这里直接拒绝并返回 false，让调用方按失败处置（断流让播放器重试 / 显示网络恢复状态）.
    /// </para>
    /// </summary>
    /// <param name="url">新地址.</param>
    /// <returns>是否接受.</returns>
    public bool TryReplace(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var path = ReadPath(url);
        if (string.IsNullOrEmpty(path) || !string.Equals(path, Path, StringComparison.Ordinal))
        {
            return false;
        }

        _url = url;
        Host = ReadHost(url);
        SignedDeadlineUnixSeconds = MediaUrlFingerprint.TryGetDeadline(url, out var deadline) ? deadline : null;
        _ = Interlocked.Increment(ref _generation);
        return true;
    }

    /// <summary>
    /// 日志用：host + 剩余寿命，绝不含签名.
    /// </summary>
    /// <returns>形如 <c>upos-sz-mirrorcos.bilivideo.com ttl=412s gen=1</c>.</returns>
    public string ToDiagnosticString()
    {
        var ttl = RemainingLifetime is { } left
            ? left.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture) + "s"
            : "n/a";
        return string.Create(CultureInfo.InvariantCulture, $"host={Host} ttl={ttl} gen={Generation}");
    }

    /// <inheritdoc/>
    public override string ToString() => ToDiagnosticString();

    private static string ReadHost(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;

    private static string ReadPath(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : string.Empty;
}
