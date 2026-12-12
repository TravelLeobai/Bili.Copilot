// Copyright (c) Bili Copilot. All rights reserved.

using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Richasy.MpvKernel.Core;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 播放器视图模型：mpv client 调用的统一收口（防「client 已释放，线程池里还在下发 mpv 调用」）。
/// <para>
/// 背景（2026-11-30 实测，事件日志 1026）：MpvKernel 内部把 mpv 调用丢到线程池里 fire-and-forget，
/// 一旦 client 被释放（拆 surface / 回落网页 / 关窗），排队的 <c>SetOption/SetProperty</c> 就会撞上
/// 已释放的原生 <c>mpv_handle</c>，原生层 c0000005 直接把进程带走。栈形如：
/// <code>
/// MpvNative.SetOption ← MpvClient.SetSubtitlePositionAsync/PlayAsync/PauseAsync
///   ← ExecutionContext.RunFromThreadPoolDispatchLoop ← ThreadPoolWorkQueue.Dispatch
/// </code>
/// NuGet 包改不了，只能在调用侧兜：每个 client 配一个 generation + 一个 token，
/// 释放/重建时先把 token 取消、generation 递增，之后进来的调用一律短路；调用返回时再查一次，
/// 避免旧 client 的结果被当成新 client 的状态.
/// </para>
/// </summary>
public sealed partial class PlayerViewModel
{
    /// <summary>
    /// 当前 mpv client 的代号。每次新建/释放 client 都递增，用来让「旧的」调用自动短路.
    /// </summary>
    private int _clientGeneration;

    /// <summary>
    /// 当前 client 的生命周期 token. 释放 client 时只 Cancel、不 Dispose：
    /// 内核里仍可能有 fire-and-forget 任务在读这个 token，Dispose 会让它们拿到 ObjectDisposedException.
    /// </summary>
    private CancellationTokenSource _clientLifetime = new();

    /// <summary>被短路掉的调用计数（累计，不按代清零；换代汇总里读它）.</summary>
    private int _clientInvokeSkipped;

    /// <summary>被吞掉的异常计数（累计）：撞空句柄 / COM / 其它原生怪错误.</summary>
    private int _clientInvokeSwallowed;

    /// <summary>节流门槛：第 1、10 次必打，之后每 100 次一条 Information.</summary>
    /// <param name="count">当前累计次数.</param>
    /// <returns>是否该打 Information.</returns>
    private static bool ShouldLogMilestone(int count)
        => count == 1 || count == 10 || (count % 100) == 0;

    /// <summary>
    /// 记一次「守卫拦下」：里程碑打 Information（可计数证据），其余降为 Debug 不刷屏.
    /// </summary>
    /// <param name="what">调用名.</param>
    /// <param name="reason">原因：disposed / stale-generation / null.</param>
    private void CountSkipped(string what, string reason)
    {
        var count = Interlocked.Increment(ref _clientInvokeSkipped);
        if (ShouldLogMilestone(count))
        {
            logger.LogInformation(
                "mpv 调用已被守卫拦下：累计 {Count} 次（本次 {What}，原因={Reason}）",
                count,
                what,
                reason);
        }
        else
        {
            logger.LogDebug(
                "跳过 mpv 调用 {What}：client 不可用或已换代（原因={Reason}，累计 {Count}，gen={Generation}）",
                what,
                reason,
                count,
                _clientGeneration);
        }
    }

    /// <summary>
    /// 记一次「守卫吞掉异常」（撞空句柄 / COM / 原生怪错误）：同样按里程碑打一条，其余降 Debug.
    /// 这类计数是「崩溃链路真的被拦住了」的直接证据，比逐条 warning 刷屏更有用.
    /// </summary>
    /// <param name="what">调用名.</param>
    /// <param name="kind">异常类别.</param>
    /// <param name="ex">异常（里程碑那条会带上它）.</param>
    private void CountSwallowed(string what, string kind, Exception ex)
    {
        var count = Interlocked.Increment(ref _clientInvokeSwallowed);
        if (ShouldLogMilestone(count))
        {
            logger.LogWarning(
                ex,
                "mpv 调用已被守卫吞掉异常：累计 {Count} 次（本次 {What}，类别={Kind}）",
                count,
                what,
                kind);
        }
        else
        {
            logger.LogDebug(ex, "mpv 调用 {What} 异常已吞掉（类别={Kind}，累计 {Count}）", what, kind, count);
        }
    }

    /// <summary>
    /// 换代 / 释放时打一条汇总，作为「这一代到底拦了多少」的可观测证据.
    /// </summary>
    /// <param name="reason">汇总原因（换代 / VM Dispose）.</param>
    internal void LogClientGuardSummary(string reason)
        => logger.LogInformation(
            "mpv client 换代汇总：gen={Generation} 拦下={Skipped} 吞异常={Swallowed}（{Reason}）",
            _clientGeneration,
            _clientInvokeSkipped,
            _clientInvokeSwallowed,
            reason);

    /// <summary>
    /// 给控件层用的收口包装（面板上的双击暂停、拖动跳转后恢复）。
    /// 控件层直接 <c>ViewModel.Client.PauseAsync()</c> 会绕过一切检查，client 换代后就撞空句柄.
    /// </summary>
    /// <param name="what">调用名（日志用）.</param>
    /// <returns>是否真的执行.</returns>
    internal Task PauseClientAsync(string what = "面板暂停")
        => TryInvokeClientAsync(c => c.PauseAsync(), what);

    /// <summary>
    /// 给控件层用的收口包装：继续播放.
    /// </summary>
    /// <param name="what">调用名（日志用）.</param>
    /// <returns>是否真的执行.</returns>
    internal Task ResumeClientAsync(string what = "面板继续播放")
        => TryInvokeClientAsync(c => c.ResumeAsync(), what);

    /// <summary>
    /// 给控件层用的收口包装：跳转（拖动手势）.
    /// </summary>
    /// <param name="position">目标秒数.</param>
    /// <param name="what">调用名（日志用）.</param>
    /// <returns>是否真的执行.</returns>
    internal Task SeekClientAsync(double position, string what = "面板跳转")
        => TryInvokeClientAsync(c => c.SetCurrentPositionAsync(position), what);

    /// <summary>
    /// 这个 client 还能不能用（判据：非空、未释放、代号没变）.
    /// </summary>
    /// <param name="generation">调用开始时取到的代号.</param>
    /// <returns>能用为 true.</returns>
    private bool IsClientUsable(int generation)
        => Client is { IsDisposed: false } && generation == _clientGeneration;

    /// <summary>
    /// 换代：取消旧 token、递增代号、换一个新的 token 源。释放 client、重建 client 都要调.
    /// </summary>
    /// <param name="reason">换代原因（写日志用）.</param>
    /// <returns>新的代号.</returns>
    private int BumpClientGeneration(string reason)
    {
        // 换代 = 这一代结束了：先把它的拦截/吞异常计数汇总出来（可观测证据），再换新代号.
        LogClientGuardSummary($"换代前汇总：{reason}");

        var old = _clientLifetime;
        var generation = Interlocked.Increment(ref _clientGeneration);

        // 先取消再换新：排队的调用看到 token 已取消 / 代号已变就会自己在调用侧短路.
        try
        {
            old.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _clientLifetime = new CancellationTokenSource();

        // 新的一代 = 新的闸门：把「已封」状态打开。释放流程会「换代（开闸）→ 封闸 → 排空 → 拆」，
        // 重建流程则是「换代（开闸）→ 封闸 → 拆旧 surface → 新建 client（再换代 = 再开闸）」，
        // 不开闸的话新 client 建起来之后每个调用都会被 released 短路.
        OpenKernelGate();
        logger.LogInformation("mpv client 换代：gen={Generation}（{Reason}），旧 token 已取消", generation, reason);
        return generation;
    }

    /// <summary>
    /// 统一调用收口：进调用前查 client，回来后再查一次代号；异常一律吞掉并记日志.
    /// </summary>
    /// <param name="action">实际要做的 mpv 调用.</param>
    /// <param name="what">调用名（日志用，例如 "SetSubtitlePositionAsync"）.</param>
    /// <returns>调用是否真的执行完（被短路 / 抛异常都是 false）.</returns>
    private async Task<bool> TryInvokeClientAsync(Func<MpvClient, Task> action, string what)
    {
        var generation = _clientGeneration;
        var client = Client;
        if (client is null || client.IsDisposed || generation != _clientGeneration)
        {
            CountSkipped(what, client is null ? "null" : client.IsDisposed ? "disposed" : "stale-generation");
            return false;
        }

        // 记进「在飞计数」：守卫只能挡住**之后**进来的调用，挡不住**已经在跑**的那个闭包
        // （t81：拦下=0 吞异常=0 却仍然 AV）。释放流程要靠这个计数等在飞的调用真的返回再销毁句柄.
        // 闸门已封（正在销毁句柄）时这里直接放弃：报 released 而不是 stale-generation，
        // 因为这是「释放流程已经走到销毁」而不是「换了一代」.
        if (!TryEnterKernelCall())
        {
            CountSkipped(what, "released");
            return false;
        }

        try
        {
            await action(client).ConfigureAwait(true);
        }
        catch (ObjectDisposedException ex)
        {
            CountSwallowed(what, "ObjectDisposed（撞上已释放的 client）", ex);
            return false;
        }
        catch (COMException ex)
        {
            CountSwallowed(what, "COMException", ex);
            return false;
        }
        catch (OperationCanceledException)
        {
            logger.LogDebug("mpv 调用 {What} 被取消", what);
            return false;
        }
        catch (Exception ex)
        {
            // 原生层其它怪错误（含 SEH 转成的托管异常）也不能让它冒到线程池顶部把进程带走.
            CountSwallowed(what, ex.GetType().Name, ex);
            return false;
        }
        finally
        {
            ExitKernelCall();
        }

        if (generation != _clientGeneration)
        {
            // 调用期间 client 换过代：这次的结果已经没有意义，调用方不该拿它继续更新状态.
            logger.LogInformation("mpv 调用 {What} 返回时 client 已换代（gen {Old} → {New}），结果作废", what, generation, _clientGeneration);
            return false;
        }

        return true;
    }

    /// <summary>
    /// 带返回值的版本：拿 <c>GetChaptersAsync</c> 这类查询用.
    /// </summary>
    /// <typeparam name="T">返回值类型.</typeparam>
    /// <param name="action">实际调用.</param>
    /// <param name="what">调用名（日志用）.</param>
    /// <returns>结果；被短路或失败返回 default.</returns>
    private async Task<T?> TryInvokeClientAsync<T>(Func<MpvClient, Task<T>> action, string what)
    {
        var generation = _clientGeneration;
        var client = Client;
        if (client is null || client.IsDisposed || generation != _clientGeneration)
        {
            CountSkipped(what, client is null ? "null" : client.IsDisposed ? "disposed" : "stale-generation");
            return default;
        }

        if (!TryEnterKernelCall())
        {
            CountSkipped(what, "released");
            return default;
        }

        try
        {
            var result = await action(client).ConfigureAwait(true);
            return generation == _clientGeneration ? result : default;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or COMException or OperationCanceledException)
        {
            CountSwallowed(what, ex.GetType().Name, ex);
            return default;
        }
        catch (Exception ex)
        {
            CountSwallowed(what, ex.GetType().Name, ex);
            return default;
        }
        finally
        {
            ExitKernelCall();
        }
    }
}
