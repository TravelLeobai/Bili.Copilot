// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 把上游地址「脱敏地」描述成一行特征，用来对比「能预取的」和「被 403 的」两批地址差在哪。
/// <para>
/// 只取 host、路径里的关键字、query 的键名，以及签名过期还剩多少秒；
/// <b>不记录 query 的值</b>（里面有签名，落到日志里等于把地址公开）。
/// </para>
/// </summary>
internal static class MediaUrlFingerprint
{
    private static readonly string[] InterestingKeys =
    [
        "os",
        "deadline",
        "upsig",
        "uparams",
        "e",
        "gen",
        "platform",
    ];

    /// <summary>
    /// 生成一行脱敏特征.
    /// </summary>
    /// <param name="url">上游地址.</param>
    /// <returns>例如 <c>host=upos-sz-mirrorhwo1.bilivideo.com flags=[upgcxcode,deadline] deadline=412s</c>.</returns>
    public static string Describe(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "url=unparsable";
        }

        var host = uri.Host;
        var path = uri.AbsolutePath;
        var query = uri.Query;
        var flags = new List<string>(8);

        if (host.Contains("mcdn", StringComparison.OrdinalIgnoreCase))
        {
            flags.Add("mcdn");
        }

        if (host.Contains("mountaintoys", StringComparison.OrdinalIgnoreCase))
        {
            flags.Add("mountaintoys");
        }

        if (host.Contains("akamaized", StringComparison.OrdinalIgnoreCase))
        {
            flags.Add("akamai");
        }

        if (host.Contains("szbdyd", StringComparison.OrdinalIgnoreCase))
        {
            flags.Add("szbdyd");
        }

        if (path.Contains("upgcxcode", StringComparison.OrdinalIgnoreCase))
        {
            flags.Add("upgcxcode");
        }

        foreach (var key in InterestingKeys)
        {
            if (HasQueryKey(query, key))
            {
                flags.Add(key);
            }
        }

        var deadline = TryGetDeadline(url, out var deadlineValue) ? deadlineValue : (long?)null;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ttlText = deadline is { } value
            ? string.Create(CultureInfo.InvariantCulture, $"{value - now}s")
            : "n/a";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"host={host} flags=[{(flags.Count == 0 ? "none" : string.Join(',', flags))}] deadline={ttlText}");
    }

    /// <summary>
    /// 读签名里的 deadline（Unix 秒）.
    /// <para>
    /// 单独暴露出来，是因为「地址还剩多久过期」除了写日志，还要参与地址续期判定：
    /// 只剩不到一分钟的签名，重试同一个地址没有意义，得先去换地址（§5.3/§5.4）.
    /// </para>
    /// </summary>
    /// <param name="url">上游地址.</param>
    /// <param name="deadlineUnixSeconds">deadline（Unix 秒）.</param>
    /// <returns>地址可解析且带 deadline 时为 true.</returns>
    public static bool TryGetDeadline(string url, out long deadlineUnixSeconds)
    {
        deadlineUnixSeconds = 0;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (ReadQueryNumber(uri.Query, "deadline") is not { } value)
        {
            return false;
        }

        deadlineUnixSeconds = value;
        return true;
    }

    private static bool HasQueryKey(string query, string key)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = part.IndexOf('=', StringComparison.Ordinal);
            var name = index > 0 ? part[..index] : part;
            if (name.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static long? ReadQueryNumber(string query, string key)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = part.IndexOf('=', StringComparison.Ordinal);
            if (index <= 0)
            {
                continue;
            }

            var name = part[..index];
            if (name.Equals(key, StringComparison.OrdinalIgnoreCase)
                && long.TryParse(part.AsSpan(index + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                return value;
            }
        }

        return null;
    }
}
