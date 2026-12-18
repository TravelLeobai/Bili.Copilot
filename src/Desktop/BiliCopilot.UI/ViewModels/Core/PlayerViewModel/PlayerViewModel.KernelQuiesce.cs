// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models;
using Microsoft.Extensions.Logging;
using Richasy.MpvKernel.Core;
using System.Runtime.InteropServices;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 播放器视图模型：内核调用的「在飞计数 + 静默闸门」与销毁句柄前的统一释放顺序.
/// <para>
/// 事实来自反编译 Richasy.MpvKernel.Core 0.0.2-preview2（t94，不是猜）：
/// <list type="bullet">
/// <item>内核每个 mpv 调用都是 <c>await Task.Run(() =&gt; MpvNative.SetOption(_handle, ...))</c>，
/// 闭包**在线程池上执行时才读 _handle**. 例：
/// <c>PlayAsync</c> 里的 <c>SetOption(_handle, "wid", ...)</c>、
/// <c>SetCurrentPositionAsync</c> 里的 <c>SetProperty(_handle, "time-pos", ...)</c>.</item>
/// <item><c>_handle</c> 是 <c>MpvInteropHandle</c>——一个包 <c>nint</c> 的 struct，**不是 SafeHandle**；
/// <c>MpvClient.DisposeAsync</c> 只做 <c>SetCommandString(_handle, "stop")</c> + <c>MpvNative.Destroy(_handle)</c>，
/// 既不作废 <c>_handle</c>、也不等在飞的闭包跑完.</item>
/// </list>
/// 于是「我们发出的调用还在线程池里排着」时一旦 <c>mpv_destroy</c>，那个闭包就会拿已释放的 mpv_handle
/// 去调 mpv_set_option / mpv_set_property —— 原生层 c0000005，托管侧拦不住（ClientGuard 的 try/catch
/// 只吞托管异常，吞不了 AV）. t81 真机两次崩溃就是这个形状：
/// <c>MpvNative.SetOption ← MpvClient.&lt;PlayAsync&gt;b__5</c>、
/// <c>MpvNative.SetProperty ← MpvClient.&lt;SetCurrentPositionAsync&gt;b__0</c>，
/// 而且换代汇总都是「拦下=0 吞异常=0」——调用是**进了守卫、跑到一半**的，不是被守卫跳过的.
/// </para>
/// <para>
/// 内核包改不了（NuGet 引用，任务约束也不许动内核 dll），应用层只有两步可做：
/// ① 关闸：换代代号让「之后」的调用一律短路（<see cref="BumpClientGeneration"/>，t15 的 ClientGuard）；
/// ② 排空：销毁句柄前等在飞的内核调用真的跑完，包括被 <c>WaitAsync</c> 放弃的初始化链（本文件）.
/// 这两步加「先 stop 再拆」构成 <see cref="ReleaseMpvAsync"/>；t89 的安全释放顺序（quit → 等 SHUTDOWN →
/// join 事件泵 → destroy）接在同一条链上，不另起一套.
/// </para>
/// </summary>
public sealed partial class PlayerViewModel
{
    /// <summary>
    /// 销毁句柄前等在飞内核调用的上限。闭包正常是毫秒级，只有被 mpv 内部锁挡住才会超时.
    /// </summary>
    private static readonly TimeSpan KernelCallDrainTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 等被放弃的初始化链跑完的上限。取比调用排空更短：这条链在「媒体地址打不开」时会挂到
    /// PlayAsync 自己失败（可长达 20 秒），关窗不该陪它等；等不到就走「这次不拆、延后拆」，
    /// 既不崩进程也不让窗口卡住.
    /// </summary>
    private static readonly TimeSpan KernelInitDrainTimeout = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// 延后拆除的兜底上限：等这么久内核还没静下来，就放弃这一轮的拆除（仍然不销毁句柄），避免留一个永远挂着的线程.
    /// </summary>
    private static readonly TimeSpan DeferredReleaseTimeout = TimeSpan.FromSeconds(60);

    private readonly Lock _kernelInFlightGate = new();

    /// <summary>已进入内核、还没返回的调用数（<c>TryInvokeClientAsync</c> 进出各记一次）.</summary>
    private int _kernelInFlight;

    /// <summary>在飞数归零时给等待者的信号；为空表示当前没有等待者.</summary>
    private TaskCompletionSource? _kernelIdle;

    /// <summary>「排空超时 → 故意没销毁句柄」的次数（可计数证据：真机复现时看它有没有涨）.</summary>
    private int _kernelDrainTimeouts;

    /// <summary>
    /// 内核闸门是否已经封上：封上之后**不再接受**新的内核调用.
    /// <para>
    /// 光靠「在飞数为 0 就销毁」还不够：等信号的那一刻可能刚好有新调用挤进来
    /// （守卫的 generation 检查与实际进内核之间有个可乘之窗）。所以顺序固定成
    /// 「先封闸（原子的加入口检查）→ 再等在飞归零」：封闸之后计数只会往下走，
    /// 数到 0 就一定是真的静了.
    /// </para>
    /// </summary>
    private bool _kernelSealed;

    /// <summary>
    /// 被 <c>WaitAsync</c> 放弃的初始化链.
    /// <para>
    /// <c>await Player.InitializeAsync().WaitAsync(20s, token)</c> 只取消**等待**，不取消**工作**：
    /// 超时/取消之后 <c>MpvPlayer.InitializeAsync</c> 还在跑，它内部接着
    /// <c>await Client.PlayAsync(...)</c>（同样是一串 <c>Task.Run(SetOption/SetCommandString)</c>）.
    /// 这时如果销毁了 client，那条链的下一个闭包就撞悬空句柄 —— t81 的
    /// <c>&lt;PlayAsync&gt;b__5</c> 崩溃就是这个来源. 所以释放前必须等它跑完.
    /// </para>
    /// </summary>
    private Task? _inFlightMpvInitTask;

    /// <summary>
    /// 记一次「进入内核」：在真正调用内核 API 之前记，配合 <see cref="ExitKernelCall"/> 让释放流程能等到它.
    /// </summary>
    /// <returns>false = 闸门已封（正在销毁句柄），调用方必须放弃这次内核调用.</returns>
    private bool TryEnterKernelCall()
    {
        lock (_kernelInFlightGate)
        {
            if (_kernelSealed)
            {
                return false;
            }

            _kernelInFlight++;
            return true;
        }
    }

    /// <summary>
    /// 记一次「离开内核」：内核的 task 完成（成功/失败/被取消）都算离开，在 finally 里记.
    /// </summary>
    private void ExitKernelCall()
    {
        TaskCompletionSource? signal = null;
        lock (_kernelInFlightGate)
        {
            _kernelInFlight--;
            if (_kernelInFlight <= 0)
            {
                _kernelInFlight = 0;
                signal = _kernelIdle;
                _kernelIdle = null;
            }
        }

        signal?.TrySetResult();
    }

    /// <summary>
    /// 取「当前在飞数」的快照（日志与判定用）.
    /// </summary>
    /// <returns>在飞的内核调用数.</returns>
    private int SnapshotKernelInFlight()
    {
        lock (_kernelInFlightGate)
        {
            return _kernelInFlight;
        }
    }

    /// <summary>
    /// 拿一个「在飞数归零」时会完成的 task；当前已经归零就返回 null.
    /// </summary>
    /// <returns>等待句柄或 null.</returns>
    private Task? GetKernelIdleTaskLocked()
        => _kernelInFlight > 0
            ? (_kernelIdle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task
            : null;

    /// <summary>
    /// 封上闸门：之后不再接受新的内核调用（在飞的那些还要等它们返回）.
    /// </summary>
    private void SealKernelGate()
    {
        lock (_kernelInFlightGate)
        {
            _kernelSealed = true;
        }
    }

    /// <summary>
    /// 打开闸门：新的一代 client 建起来时调（见 <c>BumpClientGeneration</c>）.
    /// <para>
    /// 必须成对：重建路径会「关闸 → 拆旧 surface → 新建 client」，新 client 起来后
    /// 若闸门还封着，之后每一个 mpv 调用都会被 released 短路，播放器就是死的.
    /// </para>
    /// </summary>
    private void OpenKernelGate()
    {
        lock (_kernelInFlightGate)
        {
            _kernelSealed = false;
        }
    }

    /// <summary>
    /// 等所有已进入内核的调用返回；超时返回 false（调用方据此决定「拆」还是「这次别拆」）.
    /// 调用前必须先 <see cref="SealKernelGate"/>，否则「数到 0」可能被新调用插队推翻.
    /// </summary>
    /// <param name="timeout">等待上限.</param>
    /// <returns>是否已经排空.</returns>
    private async Task<bool> DrainKernelCallsAsync(TimeSpan timeout)
    {
        Task? wait;
        lock (_kernelInFlightGate)
        {
            if (_kernelInFlight == 0)
            {
                return true;
            }

            wait = GetKernelIdleTaskLocked();
        }

        logger.LogInformation(
            "释放前等待在飞的内核调用：还有 {Count} 个（上限 {Timeout} 秒）",
            SnapshotKernelInFlight(),
            timeout.TotalSeconds);
        try
        {
            await wait!.WaitAsync(timeout).ConfigureAwait(true);
        }
        catch (TimeoutException)
        {
            return false;
        }

        // 闸门已封：计数只会往下走，这里只做一次最终确认（防御性，正常就是 0）.
        return SnapshotKernelInFlight() == 0;
    }

    /// <summary>
    /// 登记「这一轮还在跑的 mpv 初始化链」，供释放时等待.
    /// </summary>
    /// <param name="task"><c>Player.InitializeAsync()</c> 返回的那个 task（不是 WaitAsync 包装出来的）.</param>
    private void TrackMpvInitTask(Task task)
    {
        _inFlightMpvInitTask = task;

        // 跑完就摘掉，并且把异常标记为已观察：这条链可能是被放弃的（没人 await），
        // 不观察的话 GC 时会走 UnobservedTaskException 那条路，日志里多一条没用的告警.
        _ = task.ContinueWith(
            completed =>
            {
                _ = completed.Exception;
                if (ReferenceEquals(Volatile.Read(ref _inFlightMpvInitTask), task))
                {
                    Volatile.Write(ref _inFlightMpvInitTask, null);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// 等被放弃的初始化链跑完；没有在飞的链或已跑完立即返回 true.
    /// </summary>
    /// <param name="timeout">等待上限.</param>
    /// <returns>是否已经跑完.</returns>
    private async Task<bool> WaitInFlightMpvInitAsync(TimeSpan timeout)
    {
        var task = Volatile.Read(ref _inFlightMpvInitTask);
        if (task is null || task.IsCompleted)
        {
            return true;
        }

        logger.LogInformation("释放前等待被放弃的 mpv 初始化链跑完（上限 {Timeout} 秒）", timeout.TotalSeconds);
        try
        {
            await task.WaitAsync(timeout).ConfigureAwait(true);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (Exception ex)
        {
            // 这条链本来就可能是失败的（媒体地址打不开）：异常不算「没排空」.
            logger.LogDebug(ex, "被放弃的 mpv 初始化链以异常收尾（不影响释放判定）");
            return true;
        }
    }

    /// <summary>
    /// 销毁句柄前的静默闸门：等在飞的内核调用 + 被放弃的初始化链都排空.
    /// </summary>
    /// <param name="reason">释放原因（日志用）.</param>
    /// <returns>是否静下来了.</returns>
    private async Task<bool> QuiesceKernelAsync(string reason)
    {
        SealKernelGate();
        var callsDrained = await DrainKernelCallsAsync(KernelCallDrainTimeout);
        var initDrained = await WaitInFlightMpvInitAsync(KernelInitDrainTimeout);
        if (callsDrained && initDrained)
        {
            return true;
        }

        var count = Interlocked.Increment(ref _kernelDrainTimeouts);
        logger.LogError(
            "mpv 释放排空超时（{Reason}）：在飞调用排空={Calls} 初始化链排空={Init} 在飞数={InFlight}；本次**不销毁** mpv 句柄，改为等内核静下来再拆（累计第 {Count} 次）",
            reason,
            callsDrained,
            initDrained,
            SnapshotKernelInFlight(),
            count);
        Services.PlayerLifecycle.Log(
            "release-timeout",
            $"PlayerVM#{LifecycleId}",
            $"reason={reason} calls={callsDrained} init={initDrained} inflight={SnapshotKernelInFlight()} total={count}");
        return false;
    }

    /// <summary>
    /// 内核句柄的统一释放顺序（t94 契约，t89 的安全释放接在这里）：
    /// 关闸（换代）→ 排空在飞调用与被放弃的初始化链 → 拆 surface（它内部 <c>mpv_destroy</c>）→ 兜底拆 client.
    /// <para>
    /// 调用方负责在此之前先把 mpv 停下（<c>StopAsync</c>），本方法不重复 stop：
    /// 「先让它停、再拆」是 t29 观察到的原始安全前提，不能因为加了排空就省掉.
    /// </para>
    /// </summary>
    /// <param name="reason">释放原因（日志用）.</param>
    /// <returns>true = 句柄已经拆掉；false = 排空超时，这次故意没拆（句柄留给延后拆除）.</returns>
    private async Task<bool> ReleaseMpvAsync(string reason)
    {
        // ① 关闸：代号一换，之后进来的调用全部短路（含控件层那些 async void 计时器回声）。
        BumpClientGeneration($"释放 mpv（{reason}）");

        // ② 排空：这是 t81 两次 AV 的真正缺口 —— 守卫只挡「之后」的调用，挡不住「已经在跑」的闭包。
        if (!await QuiesceKernelAsync(reason))
        {
            // 排不空就别拆：拆了就是把进程带走。代价是泄漏一个有界 mpv 实例（播放已经 stop 过），
            // 换掉一次进程级 AV；同时挂一个延后拆除，等内核真的静下来再把资源收回来.
            DeferMpvRelease(reason);
            return false;
        }

        // ③ 拆 surface：MpvPlayer.DisposeAsync 会先停掉自己的计时器，再 mpv_destroy（= 杀共用 client）.
        if (Player is not null)
        {
            Player.PropertyChanged -= OnPlayerPropertyChanged;
            Services.PlayerLifecycle.Log("step", $"PlayerVM#{LifecycleId}", "release-surface-begin");
            try
            {
                await Player.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Services.PlayerLifecycle.Log("step", $"PlayerVM#{LifecycleId}", "release-surface-end");
            }
            catch (Exception ex)
            {
                Services.PlayerLifecycle.Log("release", $"PlayerVM#{LifecycleId}", $"surface dispose failed: {ex.GetType().Name}");
            }
        }

        // ④ 兜底拆 client：surface 拆过之后 Client.IsDisposed 通常已经是 true，这里只是给
        //    「没有 surface / surface 建了一半」的情形收尾（句柄跟 client 一起作废）.
        if (Client?.IsDisposed == false)
        {
            Client.ErrorOccurred -= OnClientErrorOccurred;
            Client.CacheStateChanged -= OnClientCacheStateChanged;
            _cacheBridge = null;
            _cacheStateReader.Reset();
            try
            {
                await Client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                Services.PlayerLifecycle.Log("release", $"PlayerVM#{LifecycleId}", $"client dispose failed: {ex.GetType().Name}");
            }
        }

        return true;
    }

    /// <summary>
    /// 排空超时后的延后拆除：等内核静下来再走同一套释放（不再开闸，仍按 <see cref="ReleaseMpvAsync"/> 的次序）.
    /// <para>
    /// 只在这条极罕见的路上出现；触发条件已经在 <see cref="QuiesceKernelAsync"/> 里记了 Error 与计数.
    /// </para>
    /// </summary>
    /// <param name="reason">释放原因（日志用）.</param>
    private void DeferMpvRelease(string reason)
    {
        var surface = Player;
        var client = Client;
        logger.LogWarning("mpv 句柄改为延后拆除（{Reason}）：surface={HasSurface} client={HasClient}", reason, surface is not null, client is not null);

        _ = Task.Run(async () =>
        {
            try
            {
                Task? idle;
                lock (_kernelInFlightGate)
                {
                    idle = GetKernelIdleTaskLocked();
                }

                if (idle is not null)
                {
                    await idle.WaitAsync(DeferredReleaseTimeout).ConfigureAwait(false);
                }

                var init = Volatile.Read(ref _inFlightMpvInitTask);
                if (init is not null && !init.IsCompleted)
                {
                    await init.WaitAsync(DeferredReleaseTimeout).ConfigureAwait(false);
                }

                // 拆 surface / client 会碰 WinRT 与属性通知：尽量回到 UI 线程做.
                if (!queue.TryEnqueue(() => _ = DisposeDetachedMpvAsync(surface, client, reason)))
                {
                    await DisposeDetachedMpvAsync(surface, client, reason).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // 延后拆除是尽力而为：内核始终没静下来就放弃这一轮（仍然不销毁句柄，也不崩进程）.
                logger.LogWarning(ex, "延后拆除 mpv 未能完成（{Reason}）：句柄保持存活，避免在闭包还在跑时 mpv_destroy", reason);
            }
        });
    }

    /// <summary>
    /// 延后拆除的实际动作：只碰传进来的 surface / client，不读可变字段，避免和已经收尾的 VM 抢状态.
    /// </summary>
    /// <param name="surface">当时持有的 surface.</param>
    /// <param name="client">当时持有的 client.</param>
    /// <param name="reason">释放原因（日志用）.</param>
    /// <returns>任务.</returns>
    private async Task DisposeDetachedMpvAsync(PlayerSurface? surface, MpvClient? client, string reason)
    {
        try
        {
            if (surface is not null)
            {
                await surface.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }

            if (client?.IsDisposed == false)
            {
                await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }

            logger.LogInformation("延后拆除 mpv 完成（{Reason}）", reason);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "延后拆除 mpv 失败（{Reason}）：放弃这次回收", reason);
        }
    }

    /// <summary>
    /// 给控件层用的收口包装：变速.
    /// </summary>
    /// <param name="speed">目标倍速.</param>
    /// <param name="what">调用名（日志用）.</param>
    /// <returns>是否真的执行.</returns>
    internal Task SetSpeedClientAsync(double speed, string what = "面板变速")
        => TryInvokeClientAsync(c => c.SetSpeedAsync(NormalizePlaybackRate(speed)), what);

    /// <summary>
    /// 给控件层用的收口包装：音量.
    /// </summary>
    /// <param name="volume">目标音量.</param>
    /// <param name="what">调用名（日志用）.</param>
    /// <returns>是否真的执行.</returns>
    internal Task SetVolumeClientAsync(double volume, string what = "面板音量")
        => TryInvokeClientAsync(c => c.SetVolumeAsync(volume), what);

    /// <summary>
    /// 给控件层用的收口包装：重播（<c>Player.ReplayAsync</c> 内部会走 <c>Client.PlayAsync</c>，
    /// 同样是一串线程池闭包，必须和 client 调用走同一道闸）.
    /// </summary>
    /// <param name="what">调用名（日志用）.</param>
    /// <returns>是否真的执行.</returns>
    internal Task ReplayClientAsync(string what = "面板重播")
        => TryInvokeClientAsync(_ => Player is { } player ? player.ReplayAsync() : Task.CompletedTask, what);

    /// <summary>
    /// 给控件层用的收口包装：从指定位置重播.
    /// </summary>
    /// <param name="position">起始秒数.</param>
    /// <param name="what">调用名（日志用）.</param>
    /// <returns>是否真的执行.</returns>
    internal Task ReplayClientAsync(double position, string what = "面板重播")
        => TryInvokeClientAsync(_ => Player is { } player ? player.ReplayAsync(position) : Task.CompletedTask, what);

    /// <summary>
    /// 对「已经不属于当前代次」的旧 client 发调用（隔离前的 Pause/Stop）：
    /// 不走 <see cref="Client"/> 字段（并发的新 attempt 可能已经换了 Client），
    /// 但照常计入内核在飞数，保证隔离回收不会在这些闭包还在跑时销毁句柄.
    /// </summary>
    /// <param name="client">要操作的旧 client.</param>
    /// <param name="action">实际调用.</param>
    /// <param name="what">调用名（日志用）.</param>
    /// <returns>调用是否真的执行完.</returns>
    private async Task<bool> TryInvokeDetachedClientAsync(MpvClient client, Func<MpvClient, Task> action, string what)
    {
        if (client.IsDisposed)
        {
            return false;
        }

        if (!TryEnterKernelCall())
        {
            CountSkipped(what, "released");
            return false;
        }

        try
        {
            await action(client).ConfigureAwait(true);
            return true;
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
            CountSwallowed(what, ex.GetType().Name, ex);
            return false;
        }
        finally
        {
            ExitKernelCall();
        }
    }

    /// <summary>
    /// 最多同时保留的隔离 mpv 实例数：超时实例在静止前不销毁，达到上限时新播放改用独立网页播放器.
    /// </summary>
    private const int MaxIsolatedMpvInstances = 2;

    /// <summary>
    /// 隔离实例首次等待静止的上限：到时仍未静止就保持隔离（不销毁），计入上限；
    /// 之后缩短单次等待并循环重试，不再直接放弃回收.
    /// </summary>
    private static readonly TimeSpan IsolatedMpvWaitTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 隔离实例超时后重试静止的单次等待上限.
    /// </summary>
    private static readonly TimeSpan IsolatedMpvRetryTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 隔离实例重试的间隔：超时后等这么久再试，避免永久挂着一个不回收的实例.
    /// </summary>
    private static readonly TimeSpan IsolatedMpvRetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// VM 销毁时等待隔离实例收口的上限：超时后交给后台回收循环继续重试，不在销毁路径上无限等.
    /// </summary>
    private static readonly TimeSpan IsolatedMpvDisposeWaitTimeout = TimeSpan.FromSeconds(2);

    private readonly Lock _isolatedMpvGate = new();
    private readonly List<IsolatedMpvInstance> _isolatedMpv = [];

    private sealed class IsolatedMpvInstance(PlayerSurface? surface, MpvClient? client, Task? initTask, string reason)
    {
        public PlayerSurface? Surface { get; } = surface;

        public MpvClient? Client { get; } = client;

        public Task? InitTask { get; } = initTask;

        public string Reason { get; } = reason;

        /// <summary>后台回收循环（隔离时启动；超时后循环自己重试，不换新 task）.</summary>
        public Task? ReclaimTask { get; set; }
    }

    /// <summary>
    /// 是否还能安全新建 mpv 实例（隔离中的实例数未达上限）.
    /// </summary>
    private bool CanCreateNewMpvClient()
    {
        lock (_isolatedMpvGate)
        {
            return _isolatedMpv.Count < MaxIsolatedMpvInstances;
        }
    }

    /// <summary>
    /// 隔离内核打开超时的旧实例：不立即 Dispose（可能正有在飞闭包用这个 handle），
    /// 等它的初始化链静止后再回收；数量受限，超过上限时后续播放改走独立网页播放器.
    /// </summary>
    private void QuarantineTimedOutMpv(PlayerSurface? surface, MpvClient? client, Task? initTask, string reason)
    {
        if (surface is null && client is null)
        {
            return;
        }

        var item = new IsolatedMpvInstance(surface, client, initTask, reason);
        lock (_isolatedMpvGate)
        {
            _isolatedMpv.Add(item);
            item.ReclaimTask = Task.Run(() => ReclaimIsolatedMpvAsync(item));
        }

        logger.LogWarning(
            "隔离超时的 mpv 实例（{Reason}）：当前隔离数={Count}/{Max}",
            reason,
            IsolatedMpvCount(),
            MaxIsolatedMpvInstances);
        Services.PlayerLifecycle.Log("mpv-isolate", $"PlayerVM#{LifecycleId}", $"{reason} isolated={IsolatedMpvCount()}");
    }

    private int IsolatedMpvCount()
    {
        lock (_isolatedMpvGate)
        {
            return _isolatedMpv.Count;
        }
    }

    /// <summary>
    /// 等隔离实例的初始化链与在飞内核调用静止后，回到 UI 线程拆掉它的 surface/client.
    /// 首次等待超时不放弃：缩短单次等待并循环重试，直到静止后回收（VM 销毁后也在后台继续）.
    /// </summary>
    private async Task ReclaimIsolatedMpvAsync(IsolatedMpvInstance item)
    {
        var waitTimeout = IsolatedMpvWaitTimeout;
        try
        {
            while (true)
            {
                if (await WaitIsolatedMpvQuietAsync(item, waitTimeout).ConfigureAwait(false))
                {
                    await DisposeIsolatedMpvOnUiAsync(item).ConfigureAwait(false);
                    return;
                }

                waitTimeout = IsolatedMpvRetryTimeout;
                logger.LogWarning(
                    "隔离的 mpv 实例未在等待上限内静止：{Delay} 秒后重试回收（{Reason}）",
                    IsolatedMpvRetryDelay.TotalSeconds,
                    item.Reason);
                await Task.Delay(IsolatedMpvRetryDelay).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "回收隔离 mpv 实例失败（{Reason}）：保持隔离", item.Reason);
        }
    }

    /// <summary>
    /// 等隔离实例的初始化链与在飞内核调用静止；在给定上限内没静下来返回 false（调用方稍后重试）.
    /// </summary>
    /// <param name="item">隔离实例.</param>
    /// <param name="timeout">本次等待上限.</param>
    /// <returns>是否已经静止.</returns>
    private async Task<bool> WaitIsolatedMpvQuietAsync(IsolatedMpvInstance item, TimeSpan timeout)
    {
        if (item.InitTask is { IsCompleted: false } initTask)
        {
            try
            {
                await initTask.WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                logger.LogWarning("隔离的 mpv 实例在 {Timeout} 秒内初始化链仍未静止（{Reason}）", timeout.TotalSeconds, item.Reason);
                return false;
            }
            catch (Exception ex)
            {
                // 初始化链以异常/取消收尾也算已经静止.
                logger.LogDebug("隔离 mpv 初始化链以异常收尾（{Kind}），视为已静止", ex.GetType().Name);
            }
        }

        // 再等在飞内核调用归零（只等当前快照；新代次的调用由它自己的释放流程负责）.
        Task? idle;
        lock (_kernelInFlightGate)
        {
            idle = GetKernelIdleTaskLocked();
        }

        if (idle is not null)
        {
            try
            {
                await idle.WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                logger.LogWarning("隔离的 mpv 实例在 {Timeout} 秒内还有在飞内核调用未返回（{Reason}）", timeout.TotalSeconds, item.Reason);
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 把回收动作排到 UI 线程执行，并等它真正结束（失败时退回线程池直接拆）.
    /// </summary>
    /// <param name="item">隔离实例.</param>
    /// <returns>任务.</returns>
    private async Task DisposeIsolatedMpvOnUiAsync(IsolatedMpvInstance item)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (queue.TryEnqueue(async () =>
        {
            try
            {
                await DisposeIsolatedMpvAsync(item);
            }
            finally
            {
                done.TrySetResult();
            }
        }))
        {
            await done.Task.ConfigureAwait(false);
            return;
        }

        await DisposeIsolatedMpvAsync(item).ConfigureAwait(false);
    }

    /// <summary>
    /// VM 销毁时的有界收口：等待后台回收循环完成（最多 <see cref="IsolatedMpvDisposeWaitTimeout"/>），
    /// 超时不在销毁路径上继续等，交给循环在后台重试（不阻塞 UI 线程）.
    /// </summary>
    /// <param name="reason">销毁原因（日志用）.</param>
    private async Task ReclaimIsolatedMpvOnDisposeAsync(string reason)
    {
        List<IsolatedMpvInstance> pending;
        lock (_isolatedMpvGate)
        {
            pending = [.. _isolatedMpv];
        }

        if (pending.Count == 0)
        {
            return;
        }

        logger.LogInformation(
            "VM 销毁：等待隔离 mpv 实例收口（{Count} 个，上限 {Timeout} 秒，{Reason}）",
            pending.Count,
            IsolatedMpvDisposeWaitTimeout.TotalSeconds,
            reason);
        Services.PlayerLifecycle.Log("mpv-isolate", $"PlayerVM#{LifecycleId}", $"dispose reclaim begin count={pending.Count}");

        try
        {
            var waits = pending.Select(p => p.ReclaimTask ?? Task.CompletedTask).ToArray();
            await Task.WhenAll(waits).WaitAsync(IsolatedMpvDisposeWaitTimeout).ConfigureAwait(true);
            logger.LogInformation("VM 销毁：隔离 mpv 实例已收口（剩余 {Count}）", IsolatedMpvCount());
        }
        catch (TimeoutException)
        {
            logger.LogWarning(
                "VM 销毁：隔离 mpv 实例在 {Timeout} 秒内未收口（剩余 {Count}）：后台回收循环继续重试",
                IsolatedMpvDisposeWaitTimeout.TotalSeconds,
                IsolatedMpvCount());
            Services.PlayerLifecycle.Log("mpv-isolate", $"PlayerVM#{LifecycleId}", $"dispose reclaim timeout remaining={IsolatedMpvCount()}");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "VM 销毁：等待隔离 mpv 实例收口失败，交给后台回收循环继续重试");
        }
    }

    private async Task DisposeIsolatedMpvAsync(IsolatedMpvInstance item)
    {
        try
        {
            // 复用既有安全拆除顺序（surface → client，各自带 5 秒上限），不另起一套.
            await DisposeDetachedMpvAsync(item.Surface, item.Client, item.Reason).ConfigureAwait(true);

            lock (_isolatedMpvGate)
            {
                _isolatedMpv.Remove(item);
            }

            logger.LogInformation(
                "隔离的 mpv 实例已静止并回收（{Reason}）：剩余隔离数={Count}",
                item.Reason,
                IsolatedMpvCount());
            Services.PlayerLifecycle.Log("mpv-isolate", $"PlayerVM#{LifecycleId}", $"reclaimed {item.Reason} remaining={IsolatedMpvCount()}");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "回收隔离 mpv 实例失败（{Reason}）：保持隔离不销毁", item.Reason);
        }
    }
}
