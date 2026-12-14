// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Models.Constants;

/// <summary>
/// 补帧倍数：在原帧之间插几帧.
/// </summary>
public enum FrameInterpolationFactor
{
    /// <summary>
    /// 插 0.5 倍：输出帧数 ×1.5（如 24fps → 36fps，30fps → 45fps）.
    /// </summary>
    X1_5,

    /// <summary>
    /// 插一倍：每两帧之间插 1 帧，输出帧数 ×2（30fps → 60fps）.
    /// </summary>
    X2,

    /// <summary>
    /// 插两倍：每两帧之间插 2 帧，输出帧数 ×3（30fps → 90fps）.
    /// </summary>
    X3,

    /// <summary>
    /// 插三倍：每两帧之间插 3 帧，输出帧数 ×4（30fps → 120fps）.
    /// </summary>
    X4,
}