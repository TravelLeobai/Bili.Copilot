// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Models.Constants;

/// <summary>
/// RIFE 模型档位（编号对应 styler00dollar/VapourSynth-RIFE-ncnn-Vulkan 的 plugin.cpp）.
/// </summary>
public enum FrameInterpolationModel
{
    /// <summary>
    /// 轻量：v4.25-lite（编号 70）。显存占用最小，画质略软.
    /// </summary>
    Lite,

    /// <summary>
    /// 快速：v4.4-fast（编号 19）。模型更小、推理更快.
    /// </summary>
    Fast,

    /// <summary>
    /// 高质量：v4.24-ensemble（编号 68）。两路推理取平均，最慢.
    /// </summary>
    Quality,
}