// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers;
using Microsoft.Extensions.Logging;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 包一层 ILogger 交给 MpvPlayer：日志照常往原 logger 写，同时把"画面输出挂了"这类
/// 关键消息挑出来回调出去。
/// 为什么不在 mpv 的事件里判断：mpv 设备丢失（DXGI_ERROR_DEVICE_RESET）在它的 API 里
/// 只体现为一条 error 级日志，事件通道收不到，所以只能从日志这一层捞.
/// </summary>
internal sealed class MpvLogWatcher(ILogger inner, Action<string> onSuspect, Action<string>? onRifeResize = null) : ILogger
{
    /// <summary>
    /// vf_rife 在输入分辨率变化时会永久退回 passthrough，并且每个输出帧都会重打一遍同一行警告
    /// （实测一次 19,066 行）. 这些行不再逐条写日志，只交给回调触发一次重挂，同时防日志刷屏.
    /// </summary>
    private static readonly SearchValues<string> RifeResizeValues = SearchValues.Create(
    [
        "RIFE: input size changed",
        "RIFE zc-out: input size changed",
        "RIFE zc-out: ring size mismatch",
    ],
    StringComparison.OrdinalIgnoreCase);

    private long _lastRifeResizeNotifyTick;

    private static readonly SearchValues<string> SuspectValues = SearchValues.Create(
    [
        "Device lost",
        "DEVICE_RESET",
        "Couldn't resize swapchain",
        "vulkan_swapchain",
        "Failed to create swapchain",

        // ── 「滤镜/输出链被 mpv 自动禁用」这一类（t10/t12 实测各命中过一条） ──
        // 1) 滤镜自身失败：filters/f_output_chain.c 里那条 MP_ERR
        //    "Disabling filter %s because it has failed."，运行链上摘掉，但 vf 属性仍留着；
        // 2) 缩放器/输出链失败（通常紧跟设备丢失）：
        //    gpu-next 侧 dispatching 失败后打 "Failed dispatching scaler.. disabling"；
        // 3) 同族的还有 "Disabling filter lavfi..."（着色器链失败）、
        //    "failed to configure the filter graph"（libavfilter 建图失败）、
        //    "Could not initialize video chain"（整条视频链起不来）——
        //    前两条与滤镜同义，第三条等价于 VoInitFailed，交给设备丢失/恢复分支即可，
        //    这里只保留 1) 2) 与 3) 里的 lavfi 文本，避免把恢复策略搞乱。
        "Disabling filter",
        "Failed dispatching scaler",
        "failed to configure the filter graph",

        // 解复用器读不出数据（字节源中途 404 / 读到半截）：mpv 侧表现为
        // "partial file" + "Invalid data found when processing input"，随后按致命错误收场。
        "Invalid data found when processing input",
        "partial file",

        // 打开媒体就失败（DNS 解析不到 / CDN 节点不可用 / 本地字节代理 502）：
        // 这一类**不会**触发 MpvError 回调，只以日志形式出现，必须在日志层接住，
        // 否则换节点重试的逻辑永远不会跑（实测 2026-12-01 upos-sz-mirrorhw 不可用时，
        // 播放器每次都是「Failed to open」然后直接收工）。
        "Failed to open",
        "Could not resolve hostname",

        // WASAPI 设备缓冲 underrun：只做诊断记录，不算设备丢失.
        "Audio device underrun detected",
        "Audio underrun",
    ],
    StringComparison.OrdinalIgnoreCase);

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
        => inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel)
        => inner.IsEnabled(logLevel);

    /// <summary>
    /// 最近一条 mpv 错误日志（形如 <c>error - Could not resolve hostname</c>）.
    /// 播放失败时错误页要显示「为什么失败」，这条是唯一能拿到的原始线索.
    /// </summary>
    public static string? LastErrorLine { get; private set; }

    /// <summary>
    /// 清掉上一条错误（换视频/重载时调用，避免把上一次的失败原因显示到这一条上）.
    /// </summary>
    public static void ResetLastError() => LastErrorLine = null;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        // mpv 内部这些 error 是以 Information 级别转出来的（日志里就是 [INF] [MPV] Log message: error - Device lost!），
        // 按 Warning 以上过滤会把它们全漏掉——之前就是因为这个，设备丢失一直没触发恢复.
        if (logLevel < LogLevel.Information)
        {
            inner.Log(logLevel, eventId, state, exception, formatter);
            return;
        }

        try
        {
            var text = formatter(state, exception);

            // RIFE 输入尺寸变化：原日志每个输出帧打一遍（曾一次刷出 1.9 万行）。
            // 这里只抽一条给回调触发重挂，不再写入 Serilog；否则重挂前的几百毫秒会把日志淹没.
            if (!string.IsNullOrEmpty(text) && text.AsSpan().ContainsAny(RifeResizeValues))
            {
                var now = Environment.TickCount64;
                if (onRifeResize is not null && now - _lastRifeResizeNotifyTick >= 500)
                {
                    _lastRifeResizeNotifyTick = now;
                    onRifeResize(text);
                }

                inner.Log(LogLevel.Debug, eventId, state, exception, formatter);
                return;
            }

            inner.Log(logLevel, eventId, state, exception, formatter);
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            // 记住最后一条 mpv 错误：播放失败时要把「为什么失败」写进错误页，
            // 否则用户只看到一句通用的「播放失败」，日志里的 Could not resolve hostname / HTTP 502
            // 这些真正的线索全被埋掉（2026-12-01 排查 CDN 坏节点就是这么绕远的）.
            if (text.Contains("error -", StringComparison.OrdinalIgnoreCase))
            {
                LastErrorLine = text.Trim();
            }

            // 补帧的运行动态也走这里收：RIFE 有没有挂上、有没有被判死，
            // 外部只能从 mpv 日志看出来（"Disabling filter bili-rife" / VapourSynth 异常）。
            FrameInterpolationService.NoteMpvLog(text);

            // SearchValues<string>（.NET 8+，.NET 11 下走 SIMD 多子串搜索）一次扫描替代 12 次 Contains：
            // mpv 每条日志都会走这里，旧写法对每条普通日志做 12 遍全文 OrdinalIgnoreCase 扫描。
            if (text.AsSpan().ContainsAny(SuspectValues))
            {
                onSuspect(text);
                return;
            }
        }
        catch
        {
            // 观察日志绝不能反过来影响播放.
        }
    }
}

