// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Concurrent;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 封面/图片地址的失败闸门：同一地址失败过就不再让上层反复重设，避免
/// 「加载失败 → 重设 Source → 再失败」的无限重试风暴。
/// <para>
/// 为什么需要它：重试逻辑本身在 NuGet 的 <c>Richasy.WinUIKernel.Share</c> 里
/// （<c>ImageExBase.LoadImageInternalAsync</c>，本仓改不到），而它**每次 Source 赋值都会重新拉一遍**。
/// 真机实测（2026-12-13）某个 <c>…@300w.webp</c> 的地址每 0.3–0.4 秒失败一次，CPU/带宽全被打满，
/// 连性能测量（t81 的 WS/句柄趋势）都被污染。应用层唯一的止血点就是：别再赋、并把它清掉。
/// </para>
/// <para>
/// 口径：同一地址 60 秒内不再尝试；累计失败 3 次后进入 10 分钟冷却（进程内有效，不落盘）。
/// 成功加载会清零，所以网络恢复后不需要重启应用。
/// </para>
/// </summary>
internal static class ImageFailureGuard
{
    /// <summary>失败后多久内不再尝试同一地址.</summary>
    private static readonly TimeSpan RetryCooldown = TimeSpan.FromSeconds(60);

    /// <summary>连续失败到这个次数后进入长冷却.</summary>
    private const int MaxAttempts = 3;

    /// <summary>超过尝试次数后的长冷却.</summary>
    private static readonly TimeSpan GiveUpCooldown = TimeSpan.FromMinutes(10);

    private sealed class Entry
    {
        public int Attempts;
        public long LastFailureTicks;
        public TimeSpan Cooldown = RetryCooldown;
    }

    private static readonly ConcurrentDictionary<string, Entry> Failed = new(StringComparer.Ordinal);

    /// <summary>
    /// 这个地址现在还要不要尝试.
    /// </summary>
    /// <param name="url">图片地址（可空）.</param>
    /// <returns>true 表示近期失败过、应当跳过.</returns>
    internal static bool ShouldSkip(string? url)
    {
        if (string.IsNullOrEmpty(url) || !Failed.TryGetValue(url, out var entry))
        {
            return false;
        }

        if (System.Diagnostics.Stopwatch.GetElapsedTime(entry.LastFailureTicks) >= entry.Cooldown)
        {
            // 冷却结束：放行一次（失败会重新计时，成功会 Remove）.
            _ = Failed.TryRemove(url, out _);
            return false;
        }

        return true;
    }

    /// <summary>
    /// 记一次失败，并在达到次数上限时升级冷却时间.
    /// </summary>
    /// <param name="url">图片地址.</param>
    /// <returns>这次失败后应该「彻底放弃该地址」时为 true（调用方据此清空 Source）.</returns>
    internal static bool NoteFailure(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return false;
        }

        var entry = Failed.GetOrAdd(url, _ => new Entry());
        var attempts = Interlocked.Increment(ref entry.Attempts);
        entry.LastFailureTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        if (attempts >= MaxAttempts)
        {
            entry.Cooldown = GiveUpCooldown;
            return true;
        }

        entry.Cooldown = RetryCooldown;
        return false;
    }

    /// <summary>
    /// 加载成功：清掉这个地址的失败记录.
    /// </summary>
    /// <param name="url">图片地址.</param>
    internal static void NoteSuccess(string? url)
    {
        if (!string.IsNullOrEmpty(url))
        {
            _ = Failed.TryRemove(url, out _);
        }
    }

    /// <summary>
    /// 日志用的脱敏描述：只给 host + path 尾段，不带 query（封面地址可能带签名）.
    /// </summary>
    /// <param name="url">图片地址.</param>
    /// <returns>形如 <c>i0.hdslb.com/…/8f3a.webp</c>.</returns>
    internal static string Describe(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return "(null)";
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url.Length <= 48 ? url : url[^48..];
        }

        var path = uri.AbsolutePath;
        var tail = path.Length > 24 ? "…" + path[^24..] : path;
        return uri.Host + tail;
    }
}
