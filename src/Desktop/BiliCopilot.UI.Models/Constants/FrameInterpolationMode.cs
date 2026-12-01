// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Models.Constants;

/// <summary>
/// 帧插值（补帧）模式.
/// </summary>
public enum FrameInterpolationMode
{
    /// <summary>
    /// 关闭.
    /// </summary>
    Off,

    /// <summary>
    /// mpv 内置补帧：<c>video-sync=display-resample</c> + <c>interpolation=yes</c> + <c>tscale</c>.
    /// 不依赖任何外部组件，代价是画面在高动态镜头下会有形变（本质是按显示刷新率重采样，不是推理补帧）.
    /// </summary>
    Mpv,

    /// <summary>
    /// RIFE 神经网络补帧：走 VapourSynth 的 <c>core.rife</c>（vs-rife-ncnn-vulkan）滤镜.
    /// 需要本机装好 VapourSynth + rife 模型，否则会退回 <see cref="Mpv"/>.
    /// </summary>
    Rife,
}