// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.Extensions.Logging;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 包一层 ILogger 交给 MpvPlayer：日志照常往原 logger 写，同时把"画面输出挂了"这类
/// 关键消息挑出来回调出去。
/// 为什么不在 mpv 的事件里判断：mpv 设备丢失（DXGI_ERROR_DEVICE_RESET）在它的 API 里
/// 只体现为一条 error 级日志，事件通道收不到，所以只能从日志这一层捞.
/// </summary>
internal sealed class MpvLogWatcher(ILogger inner, Action<string> onSuspect) : ILogger
{
    private static readonly string[] SuspectKeywords =
    [
        "Device lost",
        "DEVICE_RESET",
        "Couldn't resize swapchain",
        "vulkan_swapchain",
        "Failed to create swapchain",

        // mpv 把某个滤镜判死时会打这一行（filters/f_output_chain.c 里那条 MP_ERR）；
        // 注意 vf 属性本身**不会**反映这件事——滤镜还挂在链上，所以只能从日志捞。
        "Disabling filter",

        // 解复用器读不出数据（字节源中途 404 / 读到半截）：mpv 侧表现为
        // "partial file" + "Invalid data found when processing input"，随后按致命错误收场。
        "Invalid data found when processing input",
        "partial file",
    ];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
        => inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel)
        => inner.IsEnabled(logLevel);

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        inner.Log(logLevel, eventId, state, exception, formatter);

        // mpv 内部这些 error 是以 Information 级别转出来的（日志里就是 [INF] [MPV] Log message: error - Device lost!），
        // 按 Warning 以上过滤会把它们全漏掉——之前就是因为这个，设备丢失一直没触发恢复.
        if (logLevel < LogLevel.Information)
        {
            return;
        }

        try
        {
            var text = formatter(state, exception);
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            foreach (var keyword in SuspectKeywords)
            {
                if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    onSuspect(text);
                    return;
                }
            }
        }
        catch
        {
            // 观察日志绝不能反过来影响播放.
        }
    }
}

