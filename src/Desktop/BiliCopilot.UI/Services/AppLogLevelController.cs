// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 应用日志级别控制器.
/// <para>
/// Serilog 的 <see cref="LoggerConfiguration"/> 一旦建好，级别就固定了；这里通过
/// <see cref="LoggingLevelSwitch"/> 把它挂成「可运行时改」的，设置里改一下立刻生效，
/// 不用重启、也不影响已经写下的日志行。
/// </para>
/// <para>
/// 默认级别保持 <see cref="AppLogLevel.Information"/> —— 与改造前
/// <c>LoggerConfiguration()</c> 的隐含默认一致，只是现在能被调高或调低。
/// </para>
/// </summary>
public static class AppLogLevelController
{
    /// <summary>
    /// 默认级别（不读设置时的兜底，与改造前行为一致）.
    /// </summary>
    public const AppLogLevel Default = AppLogLevel.Information;

    /// <summary>
    /// 挂在 Serilog 管道上的级别开关.
    /// <para>
    /// <c>AddSerilog</c> 里用 <c>MinimumLevel.ControlledBy</c> 把它接进管道；
    /// 之后 <see cref="Apply"/> 只改这个开关的 <see cref="LoggingLevelSwitch.MinimumLevel"/>，
    /// 不重建 logger，所以正在写的文件与已有的 sink 都不受影响.
    /// </para>
    /// </summary>
    public static LoggingLevelSwitch Switch { get; } = new(ToEventLevel(Default));

    /// <summary>
    /// 当前生效的应用日志级别.
    /// </summary>
    public static AppLogLevel Current { get; private set; } = Default;

    /// <summary>
    /// 应用一个日志级别（幂等；同一个级别重复设置只做一次写入）.
    /// </summary>
    /// <param name="level">目标级别.</param>
    public static void Apply(AppLogLevel level)
    {
        if (Current == level && Switch.MinimumLevel == ToEventLevel(level))
        {
            return;
        }

        Current = level;
        Switch.MinimumLevel = ToEventLevel(level);
    }

    /// <summary>
    /// 把应用级别映射成 Serilog 的事件级别.
    /// </summary>
    /// <param name="level">应用级别.</param>
    /// <returns>等价的 Serilog 级别.</returns>
    public static LogEventLevel ToEventLevel(AppLogLevel level)
        => level switch
        {
            AppLogLevel.Error => LogEventLevel.Error,
            AppLogLevel.Warning => LogEventLevel.Warning,
            AppLogLevel.Information => LogEventLevel.Information,
            AppLogLevel.Debug => LogEventLevel.Debug,
            AppLogLevel.Verbose => LogEventLevel.Verbose,
            _ => LogEventLevel.Information,
        };
}