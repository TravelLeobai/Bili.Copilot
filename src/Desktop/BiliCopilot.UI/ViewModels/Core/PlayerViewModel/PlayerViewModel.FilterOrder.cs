// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using Microsoft.Extensions.Logging;
using Richasy.MpvKernel.Core;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 播放器视图模型：VSR 与 RIFE 的滤镜链顺序约束.
/// <para>
/// 事实（反编译 Richasy.MpvKernel.Core 0.0.2-preview2 的 <c>MpvClient.SetNvidiaVsrAsync</c>）：
/// 它先发 <c>vf remove @NVvsr</c>、再发 <c>vf append @NVvsr:d3d11vpp=format=nv12:scale=N:scaling-mode=nvidia</c>。
/// <c>vf append</c> 是追加到链尾，所以在 mpv 里一条滤镜「谁后挂谁在链尾」。
/// RIFE 那侧同样是 remove + add（追加），两条路径各自独立、互相不知道对方。
/// </para>
/// <para>
/// 正确顺序必须是 <b>RIFE 在前、VSR 在后</b>：RIFE 的推理耗时跟输入像素数成正比，
/// 一旦 VSR 排在它前面，RIFE 拿到的是放大后的帧（x2 就是 4 倍像素），推理耗时暴涨、
/// 跟不上源帧率就开始丢帧——用户看到的是「同时开超分，补帧变得很卡甚至像没开」。
/// VSR 在链尾则只处理 RIFE 输出，代价恒定。
/// </para>
/// <para>
/// 因此只要 RIFE 被挂上/重挂（换片、改档位、改模型、改 GPU、重连），就要把正在生效的 VSR
/// 重新推到链尾。做法是复用内核现成的 <c>SetNvidiaVsrAsync</c>（它天然带 remove + append），
/// 不新写一套 vf 命令，也不动内核 dll。
/// </para>
/// </summary>
public sealed partial class PlayerViewModel
{
    /// <summary>
    /// 把正在生效的 <c>@NVvsr</c> 重新推到滤镜链尾，保持「RIFE → VSR」.
    /// </summary>
    /// <param name="reason">调用来源，仅用于日志.</param>
    private async Task PushVsrBehindRifeAsync(string reason)
    {
        // 没挂 VSR / client 已换代：什么都不用做（client 为空时由 TryInvokeClientAsync 自己短路）.
        if (Client is null || !_vsrFilterLive || _appliedVsrScale == VsrScale.None)
        {
            return;
        }

        var scaleNumber = _appliedVsrScale switch
        {
            VsrScale.x1_5 => 1.5,
            VsrScale.x2_0 => 2.0,
            VsrScale.x3_0 => 3.0,
            VsrScale.x4_0 => 4.0,
            _ => 1.0,
        };

        // 内核这条命令是 remove + append：append 会把 @NVvsr 挪回链尾，正好落在 RIFE 后面.
        var ok = await TryInvokeClientAsync(
            c => c.SetNvidiaVsrAsync(true, scaleNumber),
            nameof(MpvClient.SetNvidiaVsrAsync));

        if (ok)
        {
            _vsrFilterLive = true;
            _vsrMountedTick = Environment.TickCount64;
            logger.LogInformation(
                "滤镜顺序：{Reason} 之后已把 @NVvsr 推回链尾（{Scale}），保持 RIFE → VSR",
                reason,
                _appliedVsrScale);
            return;
        }

        // 推不回去就别假装还挂着：否则下一次载入会按「已在生效」跳过重放，用户开了超分却看不到效果.
        _vsrFilterLive = false;
        _appliedVsrScale = VsrScale.None;
        logger.LogWarning("滤镜顺序：{Reason} 之后重推 @NVvsr 失败（client 已释放或调用失败），超分状态复位", reason);
    }
}
