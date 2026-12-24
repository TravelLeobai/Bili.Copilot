// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Models.Constants;

/// <summary>
/// RIFE 模型档位（编号对应 styler00dollar/VapourSynth-RIFE-ncnn-Vulkan 的 plugin.cpp）.
/// </summary>
public enum FrameInterpolationModel
{
    /// <summary>
    /// 轻量 FP16：rife_lite_fp16.onnx（默认，兼顾速度与画质）.
    /// </summary>
    LiteFp16,

    /// <summary>
    /// 轻量 FP16 Flow/Mask 混合：rife_lite_fp16_flow.onnx（5 通道模型，较慢）.
    /// </summary>
    LiteFp16Flow,

    /// <summary>
    /// 轻量 FP32：rife_lite.onnx（旧轻量模型，体积更大、速度略慢）.
    /// </summary>
    LiteFp32,

    /// <summary>
    /// 标准 FP16：rife_fp16.onnx（画质更好，推理更重）.
    /// </summary>
    QualityFp16,

    /// <summary>
    /// 标准 FP32：rife.onnx（最高画质档，最慢）.
    /// </summary>
    QualityFp32,

    /// <summary>
    /// 旧设置兼容：Lite → LiteFp16.
    /// </summary>
    Lite,

    /// <summary>
    /// 旧设置兼容：Fast → LiteFp16.
    /// </summary>
    Fast,

    /// <summary>
    /// 旧设置兼容：Quality → QualityFp16.
    /// </summary>
    Quality,
}