// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using Microsoft.Extensions.Logging;
using Richasy.MpvKernel.Core;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 播放器视图模型：RIFE 与 VSR、分辨率变化时的滤镜链协调.
/// <para>
/// 2026-12-25 实测纠正：此前把 VSR 推到 RIFE 链尾的做法有三个硬伤：
/// 1) RIFE 先挂时若 VSR 还在链首，RIFE 按放大后的帧（x2 即 4 倍像素）建会话；把 VSR
///    remove + append 后输入尺寸从 2880x1620 突变成 1920x1080，vf_rife 不支持 reinit，
///    直接永久退回 passthrough，并逐帧打印同一条警告（一次播放刷出 1.9 万行）；
/// 2) RIFE 输出的是 BGRA/RGB0，VSR 只吃 NV12，排在 RIFE 后面每帧都 bypass；
/// 3) 1.5× 的旧脚本把 framestep=2 留在 RIFE 后面：RIFE passthrough 时它还把原帧再砍半，
///    画面只剩 0.5× 帧率，表现为整屏乱闪.
/// </para>
/// <para>
/// 因此 RIFE 运行期间先移除 VSR（RIF 拿到原生分辨率、按真实 scale 推理，性能才正常），
/// 关闭/回退 RIFE 后再恢复 VSR；同时监听 vf_rife 的输入尺寸变化（切画质等），
/// 按新尺寸重挂一次滤镜.
/// </para>
/// </summary>
public sealed partial class PlayerViewModel
{
    private bool _vsrSuppressedForRife;
    private int _rifeResizeRecoverAttempts;
    private int _rifeResizeRecoverQueued;
    private long _lastRifeResizeRecoverTick;

    /// <summary>
    /// RIFE 挂载前移除正在生效的 @NVvsr，并记下「这是为 RIFE 临时让路」.
    /// </summary>
    /// <param name="reason">调用来源.</param>
    private async Task SuppressVsrForRifeAsync(string reason)
    {
        _vsrSuppressedForRife = true;
        if (Client is null || (!_vsrFilterLive && _appliedVsrScale == VsrScale.None))
        {
            return;
        }

        var previous = _appliedVsrScale;
        var ok = await TryInvokeClientAsync(
            c => c.SetNvidiaVsrAsync(false),
            nameof(MpvClient.SetNvidiaVsrAsync));

        // 不管命令是否被吞，都把本地状态复位：下一次恢复走 ApplyVsrAsync 重新挂.
        _vsrFilterLive = false;
        _appliedVsrScale = VsrScale.None;
        logger.LogInformation(
            "滤镜顺序：{Reason} 前移除 @NVvsr（原 {Previous}，命令={Ok}）；RIFE 运行期间暂不挂 VSR（VSR 只吃 NV12，排在 RIFE 后会被 bypass）",
            reason,
            previous,
            ok);

        // 等 mpv 把滤镜链重建到下一帧，避免 RIFE 仍按 VSR 放大后的尺寸建会话.
        await Task.Delay(250);
    }

    /// <summary>
    /// RIFE 关闭/回退后恢复 VSR.
    /// </summary>
    /// <param name="reason">调用来源.</param>
    private async Task RestoreVsrAfterRifeAsync(string reason)
    {
        if (!_vsrSuppressedForRife)
        {
            return;
        }

        _vsrSuppressedForRife = false;
        if (FrameInterpolation == FrameInterpolationMode.Rife)
        {
            return;
        }

        if (VsrScale == VsrScale.None || !HasNvidiaGpu || _vsrSuspendedForSession)
        {
            return;
        }

        logger.LogInformation("滤镜顺序：{Reason} 后恢复 @NVvsr（{Scale}）", reason, VsrScale);
        await ApplyVsrAsync(VsrScale);
    }

    /// <summary>
    /// MpvLogWatcher 回调：vf_rife 报告输入尺寸变化（切画质/超分/分辨率变化）.
    /// 在 mpv 日志线程触发，只做去重和调度，真正重挂在 UI 线程执行.
    /// </summary>
    /// <param name="message">mpv 日志原文.</param>
    private void OnRifeResizeLog(string message)
    {
        if (FrameInterpolation != FrameInterpolationMode.Rife
            || Client is null
            || _mpvDeviceLost
            || _isDeviceRecovering
            || Player is not { IsPlaybackInitialized: true })
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _rifeResizeRecoverQueued, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastRifeResizeRecoverTick) < 2500
                || Volatile.Read(ref _rifeResizeRecoverAttempts) >= 3)
            {
                Interlocked.Exchange(ref _rifeResizeRecoverQueued, 0);
                return;
            }

            Interlocked.Exchange(ref _lastRifeResizeRecoverTick, now);
            if (!queue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => _ = RecoverRifeAfterResizeAsync()))
            {
                Interlocked.Exchange(ref _rifeResizeRecoverQueued, 0);
            }
        }
        catch
        {
            Interlocked.Exchange(ref _rifeResizeRecoverQueued, 0);
        }
    }

    private async Task RecoverRifeAfterResizeAsync()
    {
        try
        {
            if (FrameInterpolation != FrameInterpolationMode.Rife
                || Client is null
                || _mpvDeviceLost
                || _isDeviceRecovering
                || Player is not { IsPlaybackInitialized: true })
            {
                return;
            }

            var attempt = Interlocked.Increment(ref _rifeResizeRecoverAttempts);
            if (attempt > 3)
            {
                return;
            }

            logger.LogWarning(
                "帧插值：RIFE 输入分辨率变化（第 {Attempt}/3 次），按新分辨率重挂滤镜",
                attempt);
            FrameInterpolationService.Note("RIFE 输入尺寸变化，正在按新分辨率重挂");

            // 签名不变会被「参数未变」守卫直接跳过；清掉让它真正重下 Lua.
            _lastInterpolationSignature = null;
            await ApplyFrameInterpolationAsync(FrameInterpolationMode.Rife);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "帧插值：输入尺寸变化后重挂 RIFE 失败");
        }
        finally
        {
            Interlocked.Exchange(ref _rifeResizeRecoverQueued, 0);
        }
    }
}
