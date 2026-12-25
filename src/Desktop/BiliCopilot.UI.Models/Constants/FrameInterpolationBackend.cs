// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Models.Constants;

/// <summary>
/// RIFE 原生推理后端.
/// </summary>
public enum FrameInterpolationBackend
{
    /// <summary>
    /// DirectML（默认，兼容 NVIDIA / AMD / Intel 显卡）.
    /// </summary>
    DirectMl,

    /// <summary>
    /// NVIDIA TensorRT-RTX（实验性选项）.
    /// 需要配套含 TensorRT-RTX EP 的原生 <c>vf_rife</c> 运行库；当前随包 <c>libmpv-2.dll</c> 仅编入 DirectML，
    /// 选择此项时会在日志与状态中明确提示并安全回退 DirectML.
    /// </summary>
    TensorRtRtx,
}
