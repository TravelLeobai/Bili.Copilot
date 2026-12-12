// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Models.Constants;

/// <summary>
/// 应用日志级别（Serilog 侧，可在运行时切换）.
/// <para>
/// 与 <c>MpvLogLevel</c> 区分：那个只影响播放器内核日志，这个是本进程 Serilog 管道的最低级别。
/// 默认仍是 <see cref="Information"/>，与改造前行为一致；调高只影响新写入的日志，不回填历史文件。
/// </para>
/// </summary>
public enum AppLogLevel
{
    /// <summary>
    /// 只记录错误.
    /// </summary>
    Error,

    /// <summary>
    /// 记录警告及以上.
    /// </summary>
    Warning,

    /// <summary>
    /// 记录信息及以上（默认）.
    /// </summary>
    Information,

    /// <summary>
    /// 记录调试及以上.
    /// </summary>
    Debug,

    /// <summary>
    /// 记录全部（含 Verbose）.
    /// </summary>
    Verbose,
}
