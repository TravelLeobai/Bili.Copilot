// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using BiliCopilot.UI.Controls.Core;
using BiliCopilot.UI.Forms;
using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Media;
using BiliCopilot.UI.Services.Sponsor;
using BiliCopilot.UI.Resolvers;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Richasy.WinUIKernel.Share.ViewModels;
using Richasy.BiliKernel.Models.Danmaku;
using Richasy.MpvKernel.Core;
using Richasy.MpvKernel.Core.Enums;
using Richasy.BiliKernel.Models.Media;
using WinUIEx;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 播放器视图模型.
/// </summary>
public sealed partial class PlayerViewModel(DispatcherQueue queue, ILogger<PlayerViewModel> logger) : ViewModelBase, IAsyncDisposable
{
    /// <summary>
    /// 这个视图模型的实例号：用来区分「换视频重建 mpv」和「整个播放器被换掉」.
    /// </summary>
    internal int LifecycleId { get; } = Services.PlayerLifecycle.NextId();

    /// <summary>
    /// 是否已经释放过：Dispose 有三条调用路径（整体释放、重建前释放、超时释放），
    /// 没有这道闸门时同一个 PlayerSurface 可能被释放两次.
    /// </summary>
    private bool _disposed;

    // 媒体代次：每次开始播放/重试/切清晰度都递增，与 _initCts 一起构成「这一次播放尝试」的边界。
    // 取源、内核初始化、迟到回调都按它判断是否还属于当前媒体，避免旧代次写回状态或 UI.
    private int _mediaGeneration;
    private long _mediaInitStartTimestamp;
    private long _mpvLoadStartTimestamp;
    private int _lastDiagnosticGeneration = -1;
    private int _firstFrameLoggedGeneration = -1;
    private int _firstPositionLoggedGeneration = -1;
    private TaskCompletionSource<bool>? _firstFrameWait;
    private int _sponsorLoadGeneration;
    private static readonly SemaphoreSlim SponsorSourceGate = new(2, 2);

    /// <summary>
    /// 当前这条初始化调用链里，已经因为「拆 surface 连带释放了共用 client」重建过几次 client.
    /// <para>
    /// 用「调用链深度」而不是持久标志：每次 InitializeCoreAsync 进来深度是 0，链上最多允许重建一次；
    /// 递归里 finally 会还原，所以既不会被外层抹掉，也不会无限递归。新开一次初始化自然是新的一条链。
    /// </para>
    /// </summary>
    private int _clientRebuildDepth;

    // 关闭窗口 / 换视频时先把在飞的初始化取消掉：否则它会在对象已经 teardown 之后
    // 继续做 await 后面的活（改属性、碰 mpv），这正是「关窗即崩」的来源.
    private CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource? _initCts;

    /// <inheritdoc/>
    /// <summary>
    /// 先摘 SMTC、再释放 MediaPlayer（t199，按 t196 调查）。
    /// <para>
    /// 原 DisposeAsync 先 <c>_nativeMp.Dispose()</c> 再 <c>_smtc.ButtonPressed -= …</c>，与 InitializeInternalAsync
    /// 的「先摘 SMTC 再 Dispose」相反 —— 在已释放的 MediaPlayer 上碰它拥有的 SystemMediaTransportControls，
    /// 会弹「应用程序试图释放不属于自己的资源」模态框。
    /// </para>
    /// </summary>
    /// <param name="reason">调用来源（dispose / reinit），写进生命周期日志.</param>
    private void DetachSmtcAndDisposeMediaPlayer(string reason)
    {
        var smtc = _smtc;
        _smtc = null;
        if (smtc is not null)
        {
            try
            {
                smtc.ButtonPressed -= OnSmtcButtonPressed;
                smtc.IsEnabled = false;
                Services.PlayerLifecycle.Log("smtc-detach", $"PlayerVM#{LifecycleId}", reason);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "摘 SMTC 失败（{Reason}）", reason);
            }
        }

        var mp = _nativeMp;
        _nativeMp = null;
        if (mp is not null)
        {
            try
            {
                mp.CommandManager.IsEnabled = false;
                mp.Dispose();
                Services.PlayerLifecycle.Log("native-mp-dispose", $"PlayerVM#{LifecycleId}", reason);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "释放 MediaPlayer 失败（{Reason}）", reason);
            }
        }
    }

    private bool _holdingBackgroundVsrSuspend;

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            Services.PlayerLifecycle.Log("dispose", $"PlayerVM#{LifecycleId}", "skipped (already disposed)");
            return;
        }

        FlushAiWatchFeedback("dispose");
        _disposed = true;
        StopMpvEventPump(cancelPending: true);
        if (_holdingBackgroundVsrSuspend)
        {
            _holdingBackgroundVsrSuspend = false;
            Services.BackgroundVsrPlayer.ReleaseVideoPlaybackGuard();
        }

        // 先把在飞的初始化/加载取消掉，再拆东西：反过来的话，那些 await 的续体
        // 会在 mpv 已经拆完之后继续跑，直接撞原生层（关窗即崩就是这么来的）.
        // 这条链在 UI 线程发起、要拆 XAML/窗口，续体不能跑到线程池上.
        await _lifetimeCts.CancelAsync();
        if (_initCts is not null)
        {
            await _initCts.CancelAsync();
        }
        var disposeWatch = Services.PlayerLifecycle.Begin($"PlayerVM#{LifecycleId}", "dispose");
        Services.PlayerLifecycle.Log("dispose", $"PlayerVM#{LifecycleId}", "begin", withStack: true);

        // 先关诊断会话：之后不再新开 dump（已经在写的那一个会写完，MiniDumpWriteDump 无法中断）.
#if DEBUG
        EndPlaybackDiagnosticsSession();
#endif

        Danmaku.ClearAll();
        UnhookSessionLogs();
        ClearSessionLogs();
        DetachSmtcAndDisposeMediaPlayer("dispose");

        if (_rightKeyLongPressTimer != null)
        {
            _rightKeyLongPressTimer.Tick -= OnRightKeyLongPressTimerTick;
            _rightKeyLongPressTimer.Stop();
            _rightKeyLongPressTimer = null;
        }

        if (_tripleTimer != null)
        {
            _tripleTimer.Tick -= OnTripleTimerTick;
            _tripleTimer.Stop();
            _tripleTimer = null;
        }


        if (Connector != null)
        {
            Connector.PlaylistInitialized -= OnConnectorPlaylistInitialized;
            Connector.NewMediaRequest -= OnConnectorNewMediaRequest;
            Connector.RequestOpenExtraPanel -= OnRequestOpenExtraPanel;
            Connector.PropertiesUpdated -= OnConnectorPropertiesUpdated;
        }

        // 顺序很重要（t94 定下的释放契约，t89 的安全释放接在同一条链上）：
        //   ① 先让 mpv 停下——t29 观察到的原始安全前提：不要在 core 还忙着 loadfile/解码时 destroy；
        //   ② 关闸 + 排空——守卫（ClientGuard）只挡「之后」进来的调用，挡不住**已经在线程池里跑**的闭包，
        //      而内核从不作废 _handle（MpvClient._handle 是裸指针 struct，DisposeAsync 只 mpv_destroy），
        //      所以 mpv_destroy 之前必须等在飞的内核调用返回，见 PlayerViewModel.KernelQuiesce.cs；
        //   ③ 再拆 surface（它内部就是 mpv_destroy）→ 兜底拆 client。
        // 反过来做（先 client 后 surface）surface 释放时会碰一个已经拆掉的 client，表现是关窗卡住或直接崩.
        //
        // 有界等待：stop 卡住也不能拦住关窗，超时就照原流程往下拆.
        if (Client?.IsDisposed == false && Player is not null)
        {
            try
            {
                Services.PlayerLifecycle.Log("step", $"PlayerVM#{LifecycleId}", "dispose-stop-begin");
                await TryInvokeClientAsync(c => c.StopAsync(), nameof(MpvClient.StopAsync)).WaitAsync(TimeSpan.FromSeconds(2));
                Services.PlayerLifecycle.Log("step", $"PlayerVM#{LifecycleId}", "dispose-stop-end");
            }
            catch (Exception ex)
            {
                // 超时 / 已换代 / client 已释放都只是「没停成」，继续拆.
                Services.PlayerLifecycle.Log("dispose", $"PlayerVM#{LifecycleId}", $"stop before dispose skipped: {ex.GetType().Name}");
            }
        }

        if (!await ReleaseMpvAsync("VM Dispose"))
        {
            // 排空超时：这次故意不销毁句柄（延后拆除已经挂好），继续做与 mpv 无关的收尾.
            Services.PlayerLifecycle.Log("dispose", $"PlayerVM#{LifecycleId}", "mpv handle kept alive (drain timeout)");
        }

        // 隔离中的超时实例不能挂到进程结束：VM 销毁时有界收口；等待是异步的（不阻塞 UI 线程），
        // 超时则交给后台回收循环继续重试，句柄在确认内核静止前不会被销毁.
        await ReclaimIsolatedMpvOnDisposeAsync("VM Dispose");

        if (Window?.IsDisposed == false)
        {
            Window.SizeChanged -= OnWindowSizeChanged;
            Window.GetWindow().Destroying -= OnWindowDestroying;
            await Window.DisposeAsync();
        }

        _initCts?.Dispose();
        _initCts = null;
        _lifetimeCts.Dispose();

        // client 生命周期 token：先取消再释放。这里已经是播放器销毁的最后一步，
        // 不会再有人拿它去注册；dispose 只是让 CA2213 满意并确认没有悬挂的取消回调.
        try
        {
            await _clientLifetime.CancelAsync();
            _clientLifetime.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        // 播放器结束 = 这一路的守卫工作到此为止：把「拦下 / 吞异常」的累计数打出来，
        // 和换代汇总一起构成崩溃链路的可计数证据（真机复现时数这两条就够）.
        LogClientGuardSummary("VM Dispose");

        // 播放器销毁 = 这一路播放结束：把代理登记和它的缓存租约一起放掉。
        // 不释放的话，条目会一直被租约钉住（有租约的条目不允许淘汰），连播多个视频后
        // 缓存写不进去、内存顶在容量上限.
        ReleaseMediaProxyRegistration();

        this.Get<AppViewModel>().Players.Remove(this);
        Services.PlayerLifecycle.End($"PlayerVM#{LifecycleId}", "dispose", disposeWatch);
    }

    /// <summary>
    /// 释放当前播放对应的媒体代理登记：优先按当前解析器的唯一归属键释放（含窗口/解析器实例标识），
    /// 避免多窗口同时播放同一视频时误伤另一路.
    /// </summary>
    private void ReleaseMediaProxyRegistration()
    {
        if (_sourceResolver?.ProxyOwnerKey is { Length: > 0 } ownerKey)
        {
            MediaBufferProxyBridge.ReleaseOwner(ownerKey);
            return;
        }

        if (_snapshot is null)
        {
            return;
        }

        // 兜底：当解析器尚未建好或未暴露归属键时，仅在具备窗口句柄与 cid 时精准释放本窗口这一路，
        // 绝不按跨窗口共享的 player:{mediaId}: 前缀整片误杀.
        var handle = Window?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        string mediaId;
        string cid;
        switch (Connector)
        {
            case VideoConnectorViewModel videoConnector:
                mediaId = _snapshot.Video?.Identifier.Id ?? string.Empty;
                cid = videoConnector._part?.Identifier.Id ?? string.Empty;
                break;
            case PgcConnectorViewModel pgcConnector:
                mediaId = _snapshot.Season?.Identifier.Id
                    ?? pgcConnector._episode?.Identifier.Id
                    ?? _snapshot.Episode?.Identifier.Id
                    ?? string.Empty;
                cid = pgcConnector._episode is null
                    ? string.Empty
                    : pgcConnector._episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Cid).ToString(CultureInfo.InvariantCulture);
                break;
            default:
                mediaId = _snapshot.Video?.Identifier.Id
                    ?? _snapshot.Season?.Identifier.Id
                    ?? _snapshot.Episode?.Identifier.Id
                    ?? string.Empty;
                cid = _snapshot.PreferPart?.Identifier.Id ?? string.Empty;
                break;
        }

        if (string.IsNullOrEmpty(mediaId) || string.IsNullOrEmpty(cid))
        {
            return;
        }

        var windowToken = string.Create(CultureInfo.InvariantCulture, $"w{handle.ToInt64()}");
        MediaBufferProxyBridge.ReleaseOwner($"player:{mediaId}:{cid}:{windowToken}");
    }

    [RelayCommand]
    internal async Task InitializeAsync(MediaSnapshot snapshot)
    {
        // 每次开始播放都重新给 mpv 一次机会：_forceWebFallback 一旦置位（回落成功）
        // 就再也没有复位点，不重置的话这个播放器窗口里后续每个视频都会一直用网页引擎，
        // 表现是"换视频后没有 mpv 的画质/着色器/超分".
        _forceWebFallback = false;
        _mpvInitFailed = false;

        // 换视频/重载时清掉上一条 mpv 错误，避免把上一次的失败原因显示到这一条的错误页上.
        Services.MpvLogWatcher.ResetLastError();

        // 每次开始播放都允许重新走一次「打开失败 → 换节点重载」，但**只在换视频时**复位：
        // 重载用的是同一份快照，如果这里无条件复位，就会变成「失败 → 重载 → 复位 → 再失败 → 再重载」的无限循环
        // （实测 2026-12-01 18:34：一直重载、始终打不开，永远走不到回落）.
        if (!ReferenceEquals(_lastCdnResetSnapshot, snapshot))
        {
            _pendingCdnSwitch = null;
            _lastCdnResetSnapshot = snapshot;
            _isCdnRotated = false;
            _isOpenRecoveryRunning = false;
        }

        // 性能探针：播放器创建时启动 UI 线程排队延迟采样（探针关闭时空操作，重复调用无副作用）.
        // 挂在播放器初始化而不是某个控件上，控件的加载/卸载不会把采样停掉.
        Services.PerfProbe.StartUiLagProbe(queue);

        // 性能探针：本轮加载的计时起点（顺带作废上一轮还没收尾的样本，保证一次加载只有一个 Total）.
        var loadToken = Services.PerfProbe.BeginLoadProbe();

        // 性能探针（三级）：同一段的内部拆分 widget-ctor / layout / first-frame，只写日志.
        Services.PerfWidgetMountTrace.Begin();

        // 上一轮初始化如果还在飞，先取消：不然两个初始化会同时往 Player 上写状态.
        var (attemptToken, mediaGeneration) = BeginMediaAttempt();

        // 复用条件：只要现有 mpv 实例还能用就复用，换视频（合集/播放列表的下一个）也一样.
        var previousId = GetSnapshotMediaId(_snapshot);
        var currentId = GetSnapshotMediaId(snapshot);

        // 实测同一个 client 上 dispose 旧实例再 new，新实例 InitializeAsync 会挂满 20 秒
        // 甚至直接崩，所以一律走复用，靠 UpdateResolvers + 重新 load 换片源.
        var sameVideo = IsSameVideo(_snapshot, snapshot);
        var isSameMedia = !string.IsNullOrEmpty(previousId) && previousId == currentId;

        // 换视频（合集/播放列表的下一个）也走复用：mpv 支持换文件，重建实例必挂.
        var reuse = CanReusePlayer();

        Services.PlayerLifecycle.Log(
            "init",
            $"PlayerVM#{LifecycleId}",
            $"snapshot={currentId} prev={previousId} same={isSameMedia} sameVideo={sameVideo} reuse={reuse} hasPlayer={Player is not null} web={UseWebEngine}",
            withStack: true);
        // 初始化会创建播放器控件、改绑定属性，必须在 UI 线程上继续.
        try
        {
            await InitializeCoreAsync(snapshot, reusePlayer: reuse, attemptToken, loadToken, mediaGeneration);
        }
        finally
        {
            // 性能探针：这轮加载收尾（正常完成、超时、取消都记一笔；探针关闭时为空操作）.
            Services.PerfProbe.CompleteLoadProbe(loadToken);
        }
    }
    /// <summary>
    /// 从结束页切到另一个视频：复用现有 mpv 实例，只换解析器再重新加载媒体.
    /// 重建实例正是白屏卡死的根源；重播按钮稳，也是因为它全程没碰播放器实例.
    /// </summary>
    /// <param name="snapshot">新视频快照.</param>
    /// <returns>任务.</returns>
    internal async Task InitializeWithReuseAsync(MediaSnapshot snapshot)
    {
        var (attemptToken, mediaGeneration) = BeginMediaAttempt();
        await InitializeCoreAsync(snapshot, reusePlayer: true, attemptToken, 0, mediaGeneration);
    }

    /// <summary>
    /// 复用 mpv 重载媒体前先摘掉 RIFE / VSR / 着色器：旧滤镜链跨 loadfile/分辨率变化现场保留
    /// 容易触发 DXGI_ERROR_DEVICE_RESET（VSR 挂在链上时尤其明显）；载入完成后会按新视频重新应用
    /// 记住的着色器与超分. 同时作废旧 Lua 世代，避免上一次 ApplyAsync 还在等回执时并发挂链.
    /// </summary>
    private async Task DetachRifeBeforeReloadAsync(string reason)
    {
        if (Client is null)
        {
            return;
        }

        var hasRife = FrameInterpolation == FrameInterpolationMode.Rife || _lastInterpolationSignature is not null;
        var hasVsr = _vsrFilterLive || _appliedVsrScale != VsrScale.None;
        var hasShaders = GetCombinedShaders().Length > 0;
        _lastInterpolationSignature = null;
        if (!hasRife && !hasVsr && !hasShaders)
        {
            return;
        }

        try
        {
            if (hasRife)
            {
                // 作废还在等回执的旧 ApplyFrameInterpolationAsync，避免它把状态写回 Off/覆盖新结果.
                Interlocked.Increment(ref _frameInterpolationApplyVersion);
                logger.LogInformation("{Reason}：先摘除 RIFE 滤镜，载入完成后再按新源重挂", reason);
                await Services.FrameInterpolationService.DetachAsync(Client, logger);
            }

            if (hasVsr)
            {
                var previous = _appliedVsrScale;
                await TryInvokeClientAsync(c => c.SetNvidiaVsrAsync(false), nameof(MpvClient.SetNvidiaVsrAsync));
                _vsrFilterLive = false;
                _appliedVsrScale = VsrScale.None;
                _vsrMountedTick = 0;
                _vsrSuppressedForRife = false;
                logger.LogInformation("{Reason}：先摘除 @NVvsr（原 {Previous}），载入完成后按新视频重挂", reason, previous);
            }

            if (hasShaders)
            {
                await TryInvokeClientAsync(c => c.SetShadersAsync([]), nameof(MpvClient.SetShadersAsync));
                logger.LogInformation("{Reason}：先清空着色器链，载入完成后按新视频重挂", reason);
            }

            // 给 vf remove 留执行时间，别让 loadfile 和摘滤镜抢在同一帧.
            await Task.Delay(250);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Reason}：摘除播放增强滤镜失败，继续重载", reason);
        }
    }

    private (CancellationToken Token, int Generation) BeginMediaAttempt()
    {
        if (_initCts is not null)
        {
            _initCts.Cancel();
            _initCts.Dispose();
        }

        _initCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        var generation = ++_mediaGeneration;
        _mediaInitStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        _mpvLoadStartTimestamp = 0;
        _firstFrameLoggedGeneration = -1;
        _firstPositionLoggedGeneration = -1;
        _pendingRifeFirstFrame = false;
        _pendingEnhancementsFirstFrame = false;
        _vsrRemountAttempts = 0;
        // 新一次播放尝试开始：叫醒上一轮还在等首帧的旁路任务，让它按代次直接退出.
        Volatile.Read(ref _firstFrameWait)?.TrySetResult(false);
        _isSponsorLoading = false;
        _sponsorLoadGeneration = generation;
        return (_initCts.Token, generation);
    }

    /// <summary>
    /// 等首帧就绪或最多 <paramref name="timeoutMs"/> 毫秒；用于把空降查询这类旁路网络
    /// 排在起播关键路径之后，超时也放行，避免永远等不到首帧时功能被饿死.
    /// </summary>
    private async Task<bool> WaitForFirstFrameWindowAsync(int generation, int timeoutMs)
    {
        if (generation != _mediaGeneration || _disposed)
        {
            return false;
        }

        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = Interlocked.Exchange(ref _firstFrameWait, waiter);
        previous?.TrySetResult(false);
        try
        {
            await Task.WhenAny(waiter.Task, Task.Delay(timeoutMs)).ConfigureAwait(true);
        }
        finally
        {
            Interlocked.CompareExchange(ref _firstFrameWait, null, waiter);
        }

        return generation == _mediaGeneration
            && !_disposed
            && !(_initCts?.IsCancellationRequested ?? true);
    }

    private static async Task<T> RunSponsorSourceAsync<T>(Func<Task<T>> query, CancellationToken token)
    {
        await SponsorSourceGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            return await query().ConfigureAwait(false);
        }
        finally
        {
            SponsorSourceGate.Release();
        }
    }

    private bool IsStaleMediaAttempt(int mediaGeneration, CancellationToken cancellationToken = default)
        => _disposed
            || mediaGeneration != _mediaGeneration
            || cancellationToken.IsCancellationRequested
            || _lifetimeCts.IsCancellationRequested
            || (_initCts?.IsCancellationRequested ?? true);

    private static readonly TimeSpan ResolveBudget = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan NormalResolveBudget = TimeSpan.FromSeconds(6);

    /// <summary>
    /// 取源阶段（与内核打开分开计时）：普通源优先、可选增强失败/超预算自动回落；
    /// 取源失败只重试普通源（forceNormal），不创建/污染 mpv 会话.
    /// </summary>
    private async Task<bool> EnsureSourceResolvedAsync(MediaSourceResolverBase resolver, CancellationToken cancellationToken, int mediaGeneration)
    {
        var owner = $"PlayerVM#{LifecycleId}";

        async Task<(bool Ok, Exception? Error)> TryResolveAsync(bool forceNormal, TimeSpan budget)
        {
            var mode = forceNormal ? "normal-only" : "default";
            var taskKey = $"resolve-{mediaGeneration}-{mode}";
            BeginSessionTask(taskKey, SessionCategoryQuality, forceNormal ? "正在重试常规播放源..." : "正在解析播放地址与画质解锁...");
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptCts.CancelAfter(budget);
            var watch = Services.PlayerLifecycle.Begin(owner, "resolve");
            try
            {
                if (resolver is VideoMediaSourceResolver videoResolver)
                {
                    await videoResolver.ResolveAsync(attemptCts.Token, forceNormal);
                }
                else if (resolver is PgcMediaSourceResolver pgcResolver)
                {
                    await pgcResolver.ResolveAsync(attemptCts.Token, forceNormal);
                }
                else
                {
                    await resolver.GetSourceAsync();
                }

                Services.PlayerLifecycle.End(owner, "resolve", watch, $"gen={mediaGeneration} mode={mode} outcome=ok");
                CompleteSessionTask(taskKey, SessionCategoryQuality, "播放地址解析完成", forceNormal ? "常规播放源" : "含画质解锁检查");
                if (!IsStaleMediaAttempt(mediaGeneration, cancellationToken))
                {
                    LogQualityUnlockStep(resolver);
                    LogCdnSelection(resolver.SelectedRoutes);
                }
                return (true, null);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Services.PlayerLifecycle.End(owner, "resolve", watch, $"gen={mediaGeneration} mode={mode} outcome=timeout");
                CompleteSessionTask(taskKey, SessionCategoryQuality, "播放地址解析超时", mode, isWarning: true);
                return (false, null);
            }
            catch (OperationCanceledException)
            {
                Services.PlayerLifecycle.End(owner, "resolve", watch, $"gen={mediaGeneration} mode={mode} outcome=cancelled");
                CompleteSessionTask(taskKey, SessionCategoryQuality, "播放地址解析已取消", mode, isWarning: true);
                throw;
            }
            catch (Exception ex)
            {
                Services.PlayerLifecycle.End(owner, "resolve", watch, $"gen={mediaGeneration} mode={mode} outcome=error kind={ex.GetType().Name}");
                CompleteSessionTask(taskKey, SessionCategoryQuality, "播放地址解析失败", ex.Message, isError: true);
                return (false, ex);
            }
        }

        try
        {
            var first = await TryResolveAsync(forceNormal: false, ResolveBudget);
            if (first.Ok)
            {
                return true;
            }

            if (IsStaleMediaAttempt(mediaGeneration, cancellationToken))
            {
                return false;
            }

            logger.LogWarning(
                "取源失败或超时（{Kind}），只重试普通源（不污染 mpv 会话）",
                first.Error?.GetType().Name ?? "timeout");
            Services.PlayerLifecycle.Log("resolve-retry", owner, $"gen={mediaGeneration} mode=normal-only");

            var second = await TryResolveAsync(forceNormal: true, NormalResolveBudget);
            if (second.Ok)
            {
                return true;
            }

            if (IsStaleMediaAttempt(mediaGeneration, cancellationToken))
            {
                return false;
            }

            ErrorMessage = second.Error is null || first.Error is null
                ? "获取播放地址超时（普通源也未返回），本次未启动播放；可以重试或换一个视频"
                : "获取播放地址失败，本次未启动播放；可以重试普通源播放";
            Services.PlayerLifecycle.Log("resolve-failed", owner, $"gen={mediaGeneration} kind={second.Error?.GetType().Name ?? "timeout"}");
            return false;
        }
        catch (OperationCanceledException)
        {
            // 关窗/换片：直接退出，不写错误提示、不碰播放器.
            Services.PlayerLifecycle.Log("resolve-cancelled", owner, $"gen={mediaGeneration}");
            return false;
        }
    }

    /// <summary>
    /// 已经有可用 mpv 实例时，切视频一律复用，不重建.
    /// 播放列表 / 合集 / 分 P / 结束页推荐全走这条判断：重建实例会白屏卡死.
    /// </summary>
    /// <returns>能否复用.</returns>
    /// <summary>
    /// 两个快照是不是同一个视频（同 BV / 同剧集），忽略分P.
    /// 分P 换集靠这个判定走复用，避免在同一个 mpv client 上重建实例.
    /// </summary>
    /// <param name="previous">上一个快照.</param>
    /// <param name="current">新快照.</param>
    /// <returns>是否同一个视频.</returns>
    private static bool IsSameVideo(MediaSnapshot? previous, MediaSnapshot? current)
    {
        if (previous is null || current is null)
        {
            return false;
        }

        var previousId = previous.Video?.Identifier.Id
            ?? previous.Live?.Identifier.Id
            ?? previous.Episode?.Identifier.Id;
        var currentId = current.Video?.Identifier.Id
            ?? current.Live?.Identifier.Id
            ?? current.Episode?.Identifier.Id;
        return !string.IsNullOrEmpty(previousId) && previousId == currentId;
    }

    private static string GetSnapshotMediaId(MediaSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return string.Empty;
        }

        // 分P 必须算进身份：同一个 BV 换一集是不同片源（cid 变了），
        // 只比 BV 号会被判成"同一个视频"而去复用 mpv，换源时 vo 重新 init 失败 —— 白屏卡死.
        var id = snapshot.Video?.Identifier.Id
            ?? snapshot.Live?.Identifier.Id
            ?? snapshot.Episode?.Identifier.Id
            ?? string.Empty;
        var part = snapshot.PreferPart?.Identifier.Id;
        return string.IsNullOrEmpty(part) ? id : $"{id}#{part}";
    }

    private bool CanReusePlayer()
        => !UseWebEngine
        && !_forceWebFallback
        && !_mpvInitFailed
        && Player is { IsWebEngine: false, Mpv: not null };

    /// <summary>
    /// 是否是同一代次内的 client 连带销毁后的递归重建（<see cref="_clientRebuildDepth"/> &gt; 0），且 resolver
    /// 已经是本代次初始化用的那个实例. 此时跳过 resolver.Initialize：它会把已解析的 _playbackInfo /
    /// _preResolvedSource 清掉，让同一代次平白多一次取源网络往返（与预取源缓存设计相悖）.
    /// 不同代次（换视频/换集）或换了 resolver 实例时照旧重建.
    /// </summary>
    private bool IsSameGenerationResolverRebuild(MediaSourceResolverBase resolver, int mediaGeneration)
        => _clientRebuildDepth > 0
        && mediaGeneration == _mediaGeneration
        && ReferenceEquals(_sourceResolver, resolver);

    private async Task InitializeCoreAsync(MediaSnapshot snapshot, bool reusePlayer, CancellationToken cancellationToken = default, int loadToken = 0, int mediaGeneration = 0)
    {
        // 换到另一条媒体前，先把上一条的实际观看完成度交给 AI 反馈服务；同媒体重载不重复提交.
        if (_snapshot is not null
            && !string.Equals(GetSnapshotMediaId(_snapshot), GetSnapshotMediaId(snapshot), StringComparison.OrdinalIgnoreCase))
        {
            FlushAiWatchFeedback("switch");
        }

        // 同媒体超时后不再永久 fast-fail：上一次超时的实例已被隔离，重试会新建代次 + 独立 client.
        IsLive = snapshot.Type == BiliMediaType.Live;
        _snapshot = snapshot;

        // 新的一次媒体加载：把「读不出数据已自动重载过」的额度还回去，
        // 否则第一次触发之后就再也不会自救了.
        _mediaReadRecovered = false;
        _lastMediaReadFailureTick = 0;
        _mediaRefreshRecoveryCount = 0;
        _errorEscRetried = false;

        // 换视频 = 新的会话：超分的设备丢失计数与「本场挂起」一并复位，
        // 用户在下一个视频里还能用超分（同视频内累计 ≥2 次才挂起，见 OnMpvSuspectLog）.
        if (_vsrDeviceLostCount > 0 || _vsrSuspendedForSession)
        {
            logger.LogInformation(
                "换视频：重置超分设备丢失计数（上一场累计 {Count} 次，挂起={Suspended}）",
                _vsrDeviceLostCount,
                _vsrSuspendedForSession);
        }

        _vsrDeviceLostCount = 0;
        _vsrSuspendedForSession = false;

        if (!_holdingBackgroundVsrSuspend)
        {
            _holdingBackgroundVsrSuspend = true;
            Services.BackgroundVsrPlayer.AcquireVideoPlaybackGuard();
        }

        // 诊断会话跟着播放会话走：新 id、旧监视器停掉（Debug 下才有监视器）.
        BeginPlaybackDiagnosticsSession();
        HookCdnStatus();
        HookSessionLogs();
        if (_clientRebuildDepth == 0)
        {
            ClearSessionLogs();
            IsRtxHdrEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.NvidiaRtxHdrEnabled, false);
        }

        ResetEndScreen();
        _sponsorSegments = Array.Empty<SponsorSegment>();
        _lastSponsorSkipPosition = -1;
        _lastSponsorCheckPosition = -1;
        _lastSponsorSkipTime = DateTime.MinValue;

        // 换集收尾：上一集停在 mute 段时，音量已经被压到 0，_sponsorMute 里还留着
        // 「已静音 + 原音量」。如果只清片段表不清它，下一集就带着这个标记进来 ——
        // MuteForSponsoredSegment 看到标记直接 return，音量再也不会被压、也不会被恢复，
        // 整集都是哑的（这是实测能复现的换集缺陷，2026-11 修）。
        // 这里先把原音量还给上一集的播放器，再把状态复位。
        if (_sponsorMute.ResetForNewMedia() is { } muteRestoreVolume)
        {
            logger.LogInformation("换集：上一集停在静音片段，先把音量恢复为 {Volume}", muteRestoreVolume);
            _ = ApplyVolumeAsync(muteRestoreVolume);
        }

        // 这里是每个视频的开始：自检开关在这里刷一次，播放位置回调里只读字段.
        // （本地文件开关的读取全走缓存路径，不再每次回调碰 WinRT，见 CheckSponsorBlock）
        RefreshAdSkipTestFlags();

        // 注意：空降检查不能在这里启动——那时 _sourceResolver 还是 null，
        // 音频识别会直接以"没有播放源"跳过（AI 声音跳过永远跑不起来）。
        // 挪到下面解析器创建完之后再启动.
        _watchTracker = new PlaybackWatchTracker();
        _watchOpenedAt = DateTimeOffset.UtcNow;
        _upAffinityRecordedSeconds = 0;
        _upAffinityRecordedContentSeconds = 0;
        _watchRecorded = false;
        ErrorMessage = default;
        CacheSpeedText = default;
        ShowPlayerWindow();
        IsConnecting = true;
        StartConnectWatchdog();
        IsSourceSelectable = false;
        IsDanmakuEnabled = false;
        IsDanmakuLoading = false;
        IsStatsOverlayShown = false;
        IsEnd = false;
        _isTlsFailed = false;
        _prevPosition = 0;
        IsSubtitleEmpty = true;
        _isDanmakuInitialized = false;
        IsNextTipShownInThisMedia = false;
        Danmaku.ClearAll();
        Chapters.Clear();
        IsChapterVisible = SettingsToolkit.ReadLocalSetting(SettingNames.IsChapterVisible, true);
        UseIntegrationOperation = SettingsToolkit.ReadLocalSetting(SettingNames.HideMainWindowOnPlay, true)
            && SettingsToolkit.ReadLocalSetting(SettingNames.UseIntegrationWhenSinglePlayWindow, true);
        BackwardTip = string.Format(ResourceToolkit.GetLocalizedString(StringNames.BackwardTemplate), SettingsToolkit.ReadLocalSetting(SettingNames.StepBackwardSecond, 10d));
        ForwardTip = string.Format(ResourceToolkit.GetLocalizedString(StringNames.ForwardTemplate), SettingsToolkit.ReadLocalSetting(SettingNames.StepForwardSecond, 30d));
        RequestHideNextTip?.Invoke(this, EventArgs.Empty);

        // 性能探针（三级）：同步 UI 段的边界，用来把 layout 拆成「同步活」与「await 之后」两半.
        Services.PerfWidgetMountTrace.MarkFirstAwait();

        // 性能探针：同步段到此为止——下面是第一个真的可能让出线程的 await（暂停/停止，或 mpv client 创建）.
        // 这段覆盖窗口显示、播放器覆盖层构建与绑定属性重置，是纯 UI 线程上的活.
        Services.PerfProbe.RecordLoadSnapshot(loadToken);

        if (Client != null)
        {
            Services.PlayerLifecycle.Log("step", $"PlayerVM#{LifecycleId}", "pause");
            await TryInvokeClientAsync(c => c.PauseAsync(), nameof(MpvClient.PauseAsync));
            Services.PlayerLifecycle.Log("step", $"PlayerVM#{LifecycleId}", "stop");
            await TryInvokeClientAsync(c => c.StopAsync(), nameof(MpvClient.StopAsync));
        }

        try
        {
            // 性能探针（三级）：检查点，进 PERFWM3:layout 的 detail 时间线.
            Services.PerfWidgetMountTrace.Mark("initialize-internal-start");
            await InitializeInternalAsync();
        }
        catch (Exception ex)
        {
            // mpv 初始化失败（缺 dll、驱动异常、隔离实例数达上限等）时记账，等解析器就绪后改走网页播放器.
            logger.LogWarning(ex, "mpv 初始化失败，本次播放回落到网页播放器");
            _mpvInitFailed = true;
        }

        if (IsStaleMediaAttempt(mediaGeneration, cancellationToken) || Window is null || Window.IsClosed)
        {
            return;
        }

        if (Connector != null)
        {
            System.Diagnostics.Debug.WriteLine($"Player initialized with connector: {Connector.GetType().Name}");
            await Connector.InitializeAsync(_snapshot, default);
            logger.LogInformation("初始化：连接器就绪");
            if (IsStaleMediaAttempt(mediaGeneration, cancellationToken) || Window is null || Window.IsClosed)
            {
                return;
            }
        }

        Title = Connector switch
        {
            VideoConnectorViewModel videoVM => videoVM.Title,
            PgcConnectorViewModel pgcVM => pgcVM.Title,
            _ => _snapshot.Live?.Identifier.Title ?? string.Empty
        };

        // TODO: 创建源处理器
        var previousOwnerKey = _sourceResolver?.ProxyOwnerKey;
        var windowHandle = Window?.Handle ?? IntPtr.Zero;
        switch (_snapshot.Type)
        {
            case BiliMediaType.Video:
                {
                    var resolver = this.Get<VideoMediaSourceResolver>();
                    var connector = Connector as VideoConnectorViewModel;
                    resolver.WindowHandle = windowHandle;
                    if (!IsSameGenerationResolverRebuild(resolver, mediaGeneration))
                    {
                        resolver.Initialize(_snapshot, connector._part, cancellationToken, mediaGeneration);
                    }

                    _sourceResolver = resolver;
                }
                break;
            case BiliMediaType.Pgc:
                {
                    var resolver = this.Get<PgcMediaSourceResolver>();
                    var connector = Connector as PgcConnectorViewModel;
                    resolver.WindowHandle = windowHandle;
                    if (!IsSameGenerationResolverRebuild(resolver, mediaGeneration))
                    {
                        resolver.Initialize(_snapshot, connector._episode, cancellationToken, mediaGeneration);
                    }

                    _sourceResolver = resolver;
                }
                break;
            case BiliMediaType.Live:
                {
                    var resolver = this.Get<LiveMediaSourceResolver>();
                    resolver.WindowHandle = windowHandle;
                    resolver.Initialize(_snapshot.Live!);
                    _sourceResolver = resolver;
                    _ = ConnectLiveAsync(default);
                }

                break;
            default:
                break;
        }

        var nextOwnerKey = _sourceResolver?.ProxyOwnerKey;
        if (!string.IsNullOrEmpty(previousOwnerKey)
            && !string.Equals(previousOwnerKey, nextOwnerKey, StringComparison.Ordinal))
        {
            MediaBufferProxyBridge.ReleaseOwner(previousOwnerKey);
        }

        // 先把取源与内核打开分开：有可用源再创建/加载 mpv；取源失败只重试普通源，
        // 不污染 mpv 会话（也不把普通源失败伪装成内核打开超时）.
        if (_sourceResolver is VideoMediaSourceResolver or PgcMediaSourceResolver)
        {
            if (_pendingCdnSwitch is { } pending)
            {
                _pendingCdnSwitch = null;
                if (pending.Owner == nextOwnerKey && !string.IsNullOrEmpty(nextOwnerKey))
                {
                    _sourceResolver.PendingSwitch = pending.Routes;
                }
            }

            var resolveOk = await EnsureSourceResolvedAsync(_sourceResolver!, cancellationToken, mediaGeneration);
            if (!resolveOk)
            {
                if (!IsStaleMediaAttempt(mediaGeneration, cancellationToken))
                {
                    StopConnectWatchdog();
                    IsConnecting = false;
                }

                return;
            }
        }

        if (IsStaleMediaAttempt(mediaGeneration, cancellationToken) || Window is null || Window.IsClosed)
        {
            return;
        }

        // 解析器就绪后再跑空降检查：音频识别要用它取音轨地址.
        if (snapshot.Type == BiliMediaType.Video)
        {
            _ = LoadSponsorBlockAsync(snapshot);
        }

        if (_historyResolver != null && Player != null)
        {
            try
            {
                // 上一条的历史保存是"锦上添花"，不能让它把新视频的初始化卡住.
                await _historyResolver.SaveHistoryAsync(Player.Position, Player.Duration, Richasy.MpvKernel.Core.Enums.MpvPlayerState.End, true)
                    .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "保存上一条播放历史失败或超时，继续初始化");
            }
        }

        // 历史保存期间可能已经换视频/换集（旧 attempt 被取消）：恢复后不能再碰
        // _historyResolver / _sourceResolver / Player / Sources，否则会覆盖新代次状态.
        if (IsStaleMediaAttempt(mediaGeneration, cancellationToken))
        {
            return;
        }

        // TODO: 创建历史记录处理器
        switch (_snapshot.Type)
        {
            case BiliMediaType.Video:
                {
                    var resolver = this.Get<VideoMediaHistoryResolver>();
                    var connector = Connector as VideoConnectorViewModel;
                    resolver.Initialize(connector._view, connector._part, _snapshot);
                    _historyResolver = resolver;
                }
                break;
            case BiliMediaType.Pgc:
                {
                    var resolver = this.Get<PgcMediaHistoryResolver>();
                    var connector = Connector as PgcConnectorViewModel;
                    resolver.Initialize(connector._view, connector._episode, _snapshot);
                    _historyResolver = resolver;
                }
                break;
            case BiliMediaType.Live:
                break;
            default:
                break;
        }

        if (Window.IsClosed)
        {
            return;
        }

        if (UseWebEngine || _forceWebFallback || _mpvInitFailed)
        {
            _forceWebFallback |= _mpvInitFailed;
            await InitializeWebEngineAsync();
            logger.LogInformation("本次播放使用网页播放器（Shaka）");
        }
        else if (reusePlayer && !_mpvDeviceLost && Player is { IsWebEngine: false, Mpv: not null })
        {
            // 收尾时换视频（结束页点推荐）走这条路：不重建 mpv，只把解析器换成新视频的，
            // 后面再让现有播放器重新加载媒体。重建实例就是白屏卡死的根源，重播按钮能稳
            // 也是因为它全程没碰播放器实例.
            // 注：一旦 _mpvDeviceLost=true（如 887a0005 / AVHWFramesContext 失败），旧 D3D11 设备与硬解上下文已坏，
            // 复用 surface 只调 SetVideoOutputAsync(GpuNext) 无法重建 AVHWDeviceContext，下一集仍会 h264: no frame!；
            // 因此设备丢失时改为走下方 else 分支：先排空（QuiesceKernelAsync）再拆 surface 并重建全新 MpvClient。
            await DetachRifeBeforeReloadAsync("复用现有 mpv 重载");
            logger.LogInformation("初始化：复用现有 mpv（不重建实例）");
            Services.PlayerLifecycle.Log("reuse", $"PlayerVM#{LifecycleId}", $"mpv stays, surface regenerated? no, id={Player?.GetHashCode():X}");
            Player.Mpv.UpdateResolvers(_sourceResolver, _historyResolver);
        }
        else
        {
            if (reusePlayer && _mpvDeviceLost)
            {
                logger.LogWarning("初始化：检测到设备丢失（_mpvDeviceLost=true），放弃复用旧 surface，改为排空重建 mpv client（避免 887a0005 / AVHWFramesContext 死循环）");
            }
            // 注意：设备丢失那条路已经改走「复用 surface」（见上面的分支），不会落到这里。
            // 能走到这里的是真正的重建（换清晰度/换源/首次创建）：此时拆 surface 会连带销毁共用 client，
            // 所以下面拆完必须检查 IsDisposed 并重建 client，不能直接拿 Client! 建新 surface.

            // 重载时必须先把上一个播放器放掉：MpvPlayer 共用同一个 mpv client，
            // 旧实例留着会和新实例抢同一路视频输出.
            // 同窗口换视频时旧实例的 vo/ao 还挂在窗口和音频设备上，新实例一初始化就
            // VoInitFailed（显示异常 → 回落网页 → 最后变成没声音），所以先停干净、
            // 放掉实例，再等 mpv 真正释放输出，才建新实例.
            if (Player is not null)
            {
                Player.PropertyChanged -= OnPlayerPropertyChanged;
                if (Client is not null)
                {
                    Services.PlayerLifecycle.Log("step", $"PlayerVM#{LifecycleId}", "pause");
                    await TryInvokeClientAsync(c => c.PauseAsync(), nameof(MpvClient.PauseAsync));
                    Services.PlayerLifecycle.Log("step", $"PlayerVM#{LifecycleId}", "stop");
                    await TryInvokeClientAsync(c => c.StopAsync(), nameof(MpvClient.StopAsync));
                }
                Services.PlayerLifecycle.Log("detach", $"PlayerVM#{LifecycleId}", "dispose old surface", withStack: true);

                // t94 释放契约（与 VM Dispose 同一条链，见 PlayerViewModel.KernelQuiesce.cs）：
                // 拆 surface 就是 mpv_destroy，之前必须先关闸 + 等在飞的内核调用返回，
                // 否则正在跑的闭包会拿被销毁的 mpv_handle 去 SetOption（原生 c0000005）.
                BumpClientGeneration("拆旧 surface 重建");
                if (!await QuiesceKernelAsync("拆旧 surface 重建"))
                {
                    // 排空超时还硬拆就是拿进程赌：这次放弃重建，把现有 surface 保回去继续用，
                    // 让用户重开播放窗口来恢复（比崩进程可接受，也不会出现「两个 surface 抢一个 client」）.
                    logger.LogError("拆旧 surface 前排空超时：放弃本次重组，沿用现有 mpv 实例");
                    Player.PropertyChanged += OnPlayerPropertyChanged;
                    ErrorMessage = "播放器重组超时，已保留当前实例；画面异常请重开播放窗口";
                    IsConnecting = false;
                    return;
                }

                Services.PlayerLifecycle.Log("step", $"PlayerVM#{LifecycleId}", "surface-dispose-begin");
                await Player.DisposeAsync();
                Services.PlayerLifecycle.Log("step", $"PlayerVM#{LifecycleId}", "surface-dispose-end");
                Player = null;

                // 这里不要再调 Client.StopAsync()：surface 一旦 Dispose，client 已经没有 vo，
                // 再 stop 会一直挂着不返回（实测：dispose:end 之后就再没有 create-player:start，
                // 界面停在白屏，点播放键直接崩）.

                await Task.Delay(800, cancellationToken);

                // 取证：拆完 surface 之后 client 还活不活。事件日志 1026 的崩溃栈是
                // MpvNative.SetOption ← MpvClient.PlayAsync（线程池里 fire-and-forget），
                // 也就是「拿一个已经作废的 mpv_handle 去 set_option」在原生层 c0000005；
                // 这条日志就是用来判定「拆 surface 会不会顺手把共享 client 也释放掉」的.
                logger.LogInformation(
                    "拆旧 surface 完成：Client.IsDisposed={Disposed}（false 才允许复用这个 client 建新 surface）",
                    Client?.IsDisposed);
            }

            if (Client is null || Client.IsDisposed)
            {
                // 共享 client 已经作废：这时再用 Client! 建 Player，InitializeAsync 会在线程池里
                // 调 mpv_set_option（事件日志 1026 的栈），拿失效句柄直接 c0000005 把进程带走。
                // 所以先把这一代的排队调用作废，再决定怎么办.
                BumpClientGeneration("拆 surface 后发现 client 已释放");

                // 认识一下这条链：surface Dispose → MpvPlayer.DisposeAsync → libmpv mpv_destroy →
                // 「最后一个强引用」被摘掉 → core 销毁 → Client.IsDisposed=true。也就是说
                // 「拆表面」和「杀 client」在现内核里是同一件事，不可能只杀表面留住 client。
                // 既然如此就别再回落网页（用户的 mpv 画质/超分/弹幕渲染全丢），重建一次 client 继续.
                if (_clientRebuildDepth == 0)
                {
                    _clientRebuildDepth++;
                    Client = null;
                    logger.LogWarning("拆 surface 连带销毁了共用 mpv client：重建 client 后继续本次初始化（不回落网页播放器）");
                    Services.PlayerLifecycle.Log("rebuild", $"PlayerVM#{LifecycleId}", "client died with surface → recreate");

                    try
                    {
                        // 递归一次：InitializeCoreAsync 开头的 `Client?.IsDisposed != false` 分支会重新
                        // CreateAsync 一个 client。深度计数保证这条链上只重来一次，不会来回拆建.
                        await InitializeCoreAsync(snapshot, reusePlayer: false, cancellationToken, loadToken, mediaGeneration);
                    }
                    finally
                    {
                        _clientRebuildDepth--;
                    }

                    return;
                }

                logger.LogError("mpv client 重建后仍然不可用，本轮改用网页播放器（避免撞空句柄崩进程）");
                _mpvInitFailed = true;
                ErrorMessage = "mpv 播放器句柄已释放，已切换到网页播放器；如画面异常请重开播放窗口";
                if (!await TryFallbackToWebEngineAsync())
                {
                    return;
                }

                return;
            }

            logger.LogInformation("初始化：创建播放器");
            var createWatch = Services.PlayerLifecycle.Begin($"PlayerVM#{LifecycleId}", "create-player");
            Services.PerfWidgetMountTrace.Mark("surface-ctor-start");
            Player = new PlayerSurface(new Richasy.MpvKernel.Player.MpvPlayer(
                Client!,
                _sourceResolver,
                _historyResolver,
                logger: new MpvLogWatcher(logger, OnMpvSuspectLog, OnRifeResizeLog)));
            Player.PropertyChanged += OnPlayerPropertyChanged;
            Player.Mpv!.UpdateResolvers(_sourceResolver, _historyResolver);
            Services.PerfWidgetMountTrace.Mark("surface-ctor-end");

            // 性能探针：只量下面这一次 await（mpv 实例初始化），前面的拆旧实例不算在内.
            var mpvInitWatch = Services.PerfProbe.BeginLoadSegment();
            // 性能探针（三级）：mpv 初始化那次 await 的起止，用来把 layout 段里的等待与布局分开.
            Services.PerfWidgetMountTrace.MarkMpvAwaitStart();
            var loadfileWatch = Services.PlayerLifecycle.Begin($"PlayerVM#{LifecycleId}", "loadfile");
            var loadfileOutcome = "error";
            Task? mpvInitTask = null;
            try
            {
                // mpv 建实例偶尔会卡死（同一窗口里连着换视频时实测过，45 秒都不返回，
                // 界面就一直白屏+连接中）。给个上限，超时就走隔离+重试路径，别让用户干等.
                // 此时取源已经在 ResolveAsync 阶段完成（GetSourceAsync 直接返回缓存源），
                // 这里量到的是内核 loadfile/PlayAsync 打开媒体的时间.
                //
                // t94：WaitAsync 只取消**等待**、不取消**工作**。超时/取消之后这条 InitializeAsync
                // 还在线程池上继续跑（它内部接着 await Client.PlayAsync → 一串 Task.Run(SetOption)），
                // 而释放流程会把 client 连句柄一起 mpv_destroy —— 那条链的下一格闭包就撞悬空句柄
                // （t81 21:37 的 MpvNative.SetOption ← MpvClient.<PlayAsync>b__5 正是它）。
                // 所以先把原始 task 记下来，释放前等它跑完（见 PlayerViewModel.KernelQuiesce.cs）.
                _mpvLoadStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                mpvInitTask = Player.InitializeAsync();
                TrackMpvInitTask(mpvInitTask);
                await mpvInitTask.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
                logger.LogInformation("初始化：播放器就绪（gen={Gen}）", mediaGeneration);
                loadfileOutcome = "ok";

                // t107：视频一起来，mpv 自己建的 class=mpv 子窗口就压在 XAML 岛上面，鼠标全落在 mpv 上，
                // 面板的左键播放/暂停、双击全屏、右键菜单、滚轮、拖拽都收不到。这里把那个子窗口
                // 设成点击穿透（WS_EX_TRANSPARENT），交回 XAML 面板处理。
                // mpv 的子窗口是它拿到 wid 之后自己建的，偶尔比 PlayAsync 返回晚一点点，所以带有界重试。
                EnsureMpvClickThrough();

                // 常驻帧率探针：补帧菜单要靠源帧率决定给不给 3×、要不要整个隐藏.
                if (Client is not null)
                {
                    await Services.VideoFrameRateProbe.EnsureLoadedAsync(Client, logger).ConfigureAwait(true);
                }
                Services.PlayerLifecycle.End($"PlayerVM#{LifecycleId}", "create-player", createWatch, $"mpv={Player?.GetHashCode():X} gen={mediaGeneration}");
            }
            catch (TimeoutException)
            {
                // 「20 秒超时」的真实含义：PlayerSurface.InitializeAsync 里是
                // `_cachedSource = await GetSourceAsync()` 之后 `await Client.PlayAsync(url, options)` ——
                // 取源已经提前完成，这里超时的是真正内核打开媒体的那一层（loadfile/PlayAsync）.
                // 不投毒、不永久 fast-fail：把忙碌中的旧 surface + client 隔离，等它静止后回收；
                // 用户重试用新代次 + 独立 client，同媒体可以恢复.
                Services.PerfProbe.Count(Services.PerfProbe.LoadMpvInitTimeoutCounterName);
                loadfileOutcome = "timeout";

                var timedOutSurface = Player;
                var timedOutClient = Client;
                var timedOutTask = mpvInitTask ?? Volatile.Read(ref _inFlightMpvInitTask);
                logger.LogWarning(
                    "内核打开媒体超时（20 秒，gen={Gen}）：隔离旧 mpv 实例并等待其静止后回收；同媒体可重试（新代次 + 独立 client）",
                    mediaGeneration);
                Services.PlayerLifecycle.Log(
                    "create-player:timeout",
                    $"PlayerVM#{LifecycleId}",
                    $"isolated gen={mediaGeneration} mpv={(timedOutSurface is null ? "null" : "yes")} client={(timedOutClient is null ? "null" : "yes")}");

                // 先摘订阅再隔离：被放弃的 surface 仍会以 ~60Hz 抛 Position/PlaybackState，
                // 不摘掉的话旧事件会写当前代次的 UI；旧 client 的事件同理.
                if (timedOutSurface is not null)
                {
                    timedOutSurface.PropertyChanged -= OnPlayerPropertyChanged;
                }

                if (timedOutClient is not null)
                {
                    timedOutClient.ErrorOccurred -= OnClientErrorOccurred;
                    timedOutClient.CacheStateChanged -= OnClientCacheStateChanged;
                }

                // 隔离前先停旧 client：超时的内核可能晚些才把 loadfile 跑完，不先停的话
                // 旧实例被隔离后还会继续解码/出声。跟正常释放一样先 Pause 再 Stop，
                // 每次最多等 2 秒；超时也不阻塞隔离与后续重试.
                if (timedOutClient is { IsDisposed: false })
                {
                    try
                    {
                        Services.PlayerLifecycle.Log("step", $"PlayerVM#{LifecycleId}", "isolate-pause-begin");
                        await TryInvokeDetachedClientAsync(timedOutClient, c => c.PauseAsync(), nameof(MpvClient.PauseAsync)).WaitAsync(TimeSpan.FromSeconds(2));
                    }
                    catch (Exception ex)
                    {
                        Services.PlayerLifecycle.Log("isolate", $"PlayerVM#{LifecycleId}", $"pause before isolate skipped: {ex.GetType().Name}");
                    }

                    try
                    {
                        Services.PlayerLifecycle.Log("step", $"PlayerVM#{LifecycleId}", "isolate-stop-begin");
                        await TryInvokeDetachedClientAsync(timedOutClient, c => c.StopAsync(), nameof(MpvClient.StopAsync)).WaitAsync(TimeSpan.FromSeconds(2));
                    }
                    catch (Exception ex)
                    {
                        Services.PlayerLifecycle.Log("isolate", $"PlayerVM#{LifecycleId}", $"stop before isolate skipped: {ex.GetType().Name}");
                    }
                }

                Player = null;
                Client = null;
                _cacheBridge = null;
                _cacheStateReader.Reset();

                // 换代：旧 client 的在飞/排队调用立即失效；下一次重试会新建独立 client.
                BumpClientGeneration("内核打开超时：隔离旧实例");
                QuarantineTimedOutMpv(timedOutSurface, timedOutClient, timedOutTask, $"create-player:timeout gen={mediaGeneration}");

                if (!IsStaleMediaAttempt(mediaGeneration, cancellationToken))
                {
                    IsConnecting = false;
                    ErrorMessage = "播放内核打开媒体超时（取源已完成），旧实例已隔离；可以重试这个视频（会新建播放器实例）或使用网页播放器";
                }

                return;
            }
            catch (OperationCanceledException)
            {
                // 窗口关了 / 已经开始下一个视频：这是正常取消，不是失败，
                // 不能回落网页播放器，也不该写错误提示.
                loadfileOutcome = "cancelled";
                logger.LogInformation("初始化被取消（窗口关闭或换了新视频，gen={Gen}）", mediaGeneration);
                Services.PlayerLifecycle.Log("create-player:cancelled", $"PlayerVM#{LifecycleId}", $"lifetime token cancelled gen={mediaGeneration}");
                return;
            }
            catch (Exception ex)
            {
                loadfileOutcome = "error";
                if (IsStaleMediaAttempt(mediaGeneration, cancellationToken))
                {
                    return;
                }

                logger.LogWarning(ex, "mpv 播放器初始化失败，尝试回落到网页播放器");
                if (!await TryFallbackToWebEngineAsync())
                {
                    ErrorMessage = "mpv 播放内核打开失败：" + ex.Message;
                    return;
                }
            }
            finally
            {
                Services.PlayerLifecycle.End($"PlayerVM#{LifecycleId}", "loadfile", loadfileWatch, $"gen={mediaGeneration} outcome={loadfileOutcome}");

                // 性能探针（三级）：mpv await 收尾（正常/超时/取消都到这儿）.
                Services.PerfWidgetMountTrace.MarkMpvAwaitEnd();

                // 性能探针：超时/取消也算这次 await 的耗时，照记（探针关闭时为空操作）.
                Services.PerfProbe.EndLoadSegment(Services.PerfProbe.LoadMpvInitProbeName, mpvInitWatch);
            }
        }

        if (Window.IsClosed)
        {
            return;
        }

        logger.LogInformation("初始化：重置呈现模式");
        await ResetPlayerPresenterModeAsync();
        if (Window.IsClosed)
        {
            return;
        }

        CheckFullScreen();
        CheckCompactOverlay();
        ProgressChanged?.Invoke(this, 0);
        try
        {
            logger.LogInformation("重载诊断：开始解析播放源");
            await LoadSourcesAsync();
            logger.LogInformation("重载诊断：播放源解析完成，开始加载字幕");
            await LoadSubtitlesAsync();
            logger.LogInformation("重载诊断：字幕加载完成");
            if (Window.IsClosed)
            {
                return;
            }

            if (reusePlayer && Player is { IsWebEngine: false })
            {
                // 复用路径：解析器已经指向新视频，让现有播放器按新源重新加载即可.
                // 走守卫而不是 Player.ReplayAsync()：它内部是 Client.PlayAsync（一串线程池闭包），
                // 关窗/回落时句柄一旦被销毁，闭包就撞悬空句柄（t94）。
                logger.LogInformation("初始化：复用播放器重新加载媒体");
                await ReplayClientAsync("复用播放器重新加载");
            }

            if (UseWebEngine)
            {
                await LoadWebMediaAsync();
            }
            // 媒体加载完之后强制重放一次记住的着色器与超分：
            // 「记住」原来只在 mpv 客户端初始化时生效，换视频走不到那段，表现为开关没作用.
            await ReapplyRememberedEnhancementsAsync();

        }
        catch (Exception ex)
        {
            // 必须兜住：以前没有 try/finally，任何异常都会让 IsConnecting 永远为 true，
            // 界面就卡在"连接中，请稍候"——重播走重载链路时实测就是这样卡死的.
            logger.LogError(ex, "加载播放源或字幕失败");
            ErrorMessage = ex.Message;
        }
        finally
        {
            StopConnectWatchdog();
            logger.LogInformation("重载诊断：播放初始化收尾，关闭连接中状态");
            IsConnecting = false;
        }
    }

    /// <summary>
    /// 初始化看门狗：45 秒还没收尾就把"连接中"关掉，免得界面永远卡住.
    /// 正常初始化结束时由 StopConnectWatchdog 取消.
    /// </summary>
    private void StartConnectWatchdog()
    {
        StopConnectWatchdog();
        var timer = queue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(45);
        timer.IsRepeating = false;
        timer.Tick += OnConnectWatchdogTick;
        _connectWatchdog = timer;
        timer.Start();
    }

    private void StopConnectWatchdog()
    {
        if (_connectWatchdog is null)
        {
            return;
        }

        _connectWatchdog.Tick -= OnConnectWatchdogTick;
        _connectWatchdog.Stop();
        _connectWatchdog = null;
    }

    /// <summary>
    /// mpv 报了"设备丢失 / swapchain 建不出来"这类消息：画面会直接变黑或白，
    /// 但音频还在跑，用户只能重开。这里自动重建一次播放器，还不行就退到网页播放器.
    /// <para>
    /// 同一个钩子还兜另外两类消息，因为它们的处理方式完全不同，必须分流，不能一并当设备丢失：
    /// <list type="bullet">
    /// <item><c>Disabling filter NVvsr because it has failed</c>：滤镜被 mpv 判死，画面还在，只是超分没了；</item>
    /// <item><c>Invalid data found when processing input</c> / <c>partial file</c>：字节源读不出数据，
    /// 常见于片尾重播在同一份（已失效的）源上 seek 回 0。</item>
    /// </list>
    /// </para>
    /// </summary>
    /// <param name="message">触发恢复的 mpv 日志原文.</param>
    private void OnMpvSuspectLog(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return;
        }

        // ① 滤镜/输出链被 mpv 自动禁用：mpv 已经把它从运行链上摘掉，但 vf 属性里还留着，
        //    所以必须由这里把「已生效」的状态清掉，否则后面的守卫会一直跳过重挂。
        //    实测两种文本：
        //      - "Disabling filter NVvsr because it has failed."（滤镜自身失败）
        //      - "Failed dispatching scaler.. disabling"（缩放器/输出链失败，通常跟着设备丢失）
        //    两者的共同点都是「NVvsr 已经不在干活了」，所以都清状态；区别只在日志与「要不要重挂」。
        if (message.Contains("Disabling filter", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Failed dispatching scaler", StringComparison.OrdinalIgnoreCase)
            || message.Contains("failed to configure the filter graph", StringComparison.OrdinalIgnoreCase))
        {
            var isScalerPath = message.Contains("Failed dispatching scaler", StringComparison.OrdinalIgnoreCase);
            var isGraphPath = message.Contains("failed to configure the filter graph", StringComparison.OrdinalIgnoreCase);

            // "Disabling filter" 后面跟的不一定是我们的滤镜（着色器链是 lavfi.*），按名字过滤.
            if (message.Contains("NVvsr", StringComparison.OrdinalIgnoreCase)
                || isScalerPath
                || (isGraphPath && VsrScale != VsrScale.None))
            {
                var kind = isScalerPath ? "输出链缩放失败" : isGraphPath ? "滤镜图建不起来" : "滤镜被判死";
                queue.TryEnqueue(() => _ = HandleVsrFilterDisabledAsync(kind, message));
            }
            else
            {
                logger.LogWarning("mpv 禁用了别的滤镜（不是 NVvsr，超分状态不动）：{Message}", message);
            }

            return;
        }

        // ② 打开媒体就失败：mpv 只把这条打进日志（Failed to open / Could not resolve hostname），
//    不会走 MpvError 回调。这里接住，交给「换 CDN 节点重载」那条路径，否则播放器会直接收工.
        if (IsMediaOpenFailure(message))
        {
            queue.TryEnqueue(() => _ = HandleMediaOpenFailureAsync(message));
            return;
        }

        // ③a 音频设备 underrun：只记录一次播放诊断，不触发设备恢复/重建（避免把 WASAPI 缓冲问题当显卡异常）.
        if (message.Contains("Audio device underrun detected", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Audio underrun", StringComparison.OrdinalIgnoreCase))
        {
            queue.TryEnqueue(() => LogPlaybackDiagnostics("audio-underrun", message));
            return;
        }

        // ③ 字节源读不出数据：一条消息往往连打十几遍，这里做节流，一次播放只自动重载一次.
        if (message.Contains("Invalid data found when processing input", StringComparison.OrdinalIgnoreCase)
            || message.Contains("partial file", StringComparison.OrdinalIgnoreCase))
        {
            queue.TryEnqueue(() => _ = HandleMediaReadFailureAsync(message));
            return;
        }

        if (_isDeviceRecovering)
        {
            return;
        }

        _isDeviceRecovering = true;
        _mpvDeviceLost = true;
        LogPlaybackDiagnostics("device-lost", message);

        // 会话级计数：超分开着时每丢一次设备就 +1；累计到阈值就把本场超分挂起，
        // 不再让「重建 surface → 重挂 NVvsr → 再丢」滚成 ~6 秒一圈的循环（log-2026-12-01 09:14）。
        if (VsrScale != VsrScale.None)
        {
            _vsrDeviceLostCount++;
            if (!_vsrSuspendedForSession && _vsrDeviceLostCount >= VsrDeviceLostSuspendThreshold)
            {
                _vsrSuspendedForSession = true;
                logger.LogWarning(
                    "本场已因设备丢失暂停超分（累计 {Count} 次，阈值 {Threshold}），本场不再挂 NVvsr，重开视频即可恢复",
                    _vsrDeviceLostCount,
                    VsrDeviceLostSuspendThreshold);
            }
            else
            {
                logger.LogWarning(
                    "超分开着，本场设备丢失累计 {Count}/{Threshold} 次；达到阈值将暂停本场超分",
                    _vsrDeviceLostCount,
                    VsrDeviceLostSuspendThreshold);
            }
        }

        queue.TryEnqueue(() => _ = RecoverFromDeviceLostAsync(message));
    }

    /// <summary>
    /// 超分滤镜被 mpv 停用，或输出链把它踢掉。两种文本分开记，语义不同：
    /// <list type="bullet">
    /// <item><c>Disabling filter NVvsr because it has failed</c>：滤镜本身失败（首挂喂不进帧，或运行中设备掉了）；</item>
    /// <item><c>Failed dispatching scaler.. disabling</c>：缩放器/输出链 dispatching 失败，几乎总跟着设备丢失。</item>
    /// </list>
    /// 两种都要清 <c>_vsrFilterLive</c>/<c>_appliedVsrScale</c>；但「缩放失败/设备已丢」这种情况下重挂没有意义，
    /// 直接并入设备丢失分支，等恢复链路重建后再应用.
    /// 另外按「挂上后多久被停用」区分首挂失败（&lt;5s）与运行中被判死，日志写清是哪一种；
    /// 只重挂一次，再死就记「超分重挂失败」并停手，不做死循环.
    /// </summary>
    /// <param name="kind">命中的是哪一条 mpv 文本（滤镜判死 / 输出链缩放失败 / 滤镜图建不起来）.</param>
    /// <param name="message">mpv 日志原文.</param>
    private async Task HandleVsrFilterDisabledAsync(string kind, string message)
    {
        if (!_vsrFilterLive && _appliedVsrScale == VsrScale.None)
        {
            // 已经处理过一轮（同一条消息在短时间内会重复出现），别重复重挂.
            return;
        }

        var elapsedMs = _vsrMountedTick > 0 ? Environment.TickCount64 - _vsrMountedTick : -1;
        var isFirstMountFailure = elapsedMs >= 0 && elapsedMs < VsrFirstMountWindowMs;
        var isOutputChainFailure = !string.Equals(kind, "滤镜被判死", StringComparison.Ordinal);
        logger.LogWarning(
            "超分滤镜被停用（命中：{Kind}｜{Phase}）：挂上后 {Elapsed}ms，applied={Applied} live={Live}，mpv 原文：{Message}",
            kind,
            isFirstMountFailure ? "首挂失败" : "运行中被判死",
            elapsedMs,
            _appliedVsrScale,
            _vsrFilterLive,
            message);

        _vsrFilterLive = false;
        _appliedVsrScale = VsrScale.None;

        // 缩放器/输出链失败，或设备已经丢了（同一批日志里紧跟着 swapchain/887a0005）：
        // 这时候重挂毫无意义，挂上去也喂不进帧，还会在设备重建窗口里再制造一次 vf 增删.
        if (isOutputChainFailure || _mpvDeviceLost || _isDeviceRecovering)
        {
            logger.LogWarning(
                "超分滤镜：{Reason}，本场不再重挂（由设备恢复链路在重建后重新应用）",
                isOutputChainFailure ? "输出链/缩放器失败" : "设备已丢");
            return;
        }

        if (VsrScale == VsrScale.None)
        {
            // 用户已经关了超分，只是滞后收到消息：清完状态即可.
            logger.LogInformation("超分滤镜：用户已关闭超分，只清状态不重挂");
            return;
        }

        if (_vsrRemountAttempts >= 1)
        {
            logger.LogWarning("超分重挂失败：{Scale} 再次被判死，本场停止尝试（避免 vf 反复增删把输出链拖垮）", VsrScale);
            return;
        }

        _vsrRemountAttempts++;
        logger.LogInformation("超分滤镜：清状态后重挂一次（第 {Attempt} 次）{Scale}", _vsrRemountAttempts, VsrScale);
        await ApplyVsrAsync(VsrScale);
    }

    /// <summary>
    /// 字节源读不出数据：mpv 侧 <c>partial file</c> / <c>Invalid data found</c>，随后按致命错误收场。
    /// 典型触发是片尾重播——在已经播到底、上游/代理登记可能已失效的同一个 URL 上 seek 回 0，
    /// 解复用器重新读头部时读到半截。
    /// <para>
    /// t116 P1 起改成**两级恢复**：
    /// <list type="number">
    /// <item><b>先续期</b>：用媒体源自带的 <see cref="Services.Media.MediaPlaybackRecovery"/> 重取同一媒体表示的新地址
    /// （qn / 编码 / 清晰度签名都是发起播放时的快照，续期只换签名不换档），拿到就暂存给解析器、
    /// 然后整体重载回原位置；</item>
    /// <item><b>续期不可用或失败</b>：才走原来的全量 <see cref="ReloadAtAsync"/>（重解析 + 重建播放器）。</item>
    /// </list>
    /// 成功续期后 <see cref="_mediaReadRecovered"/> 复位，第二次故障还能自救；
    /// 但总量受 <see cref="MediaRefreshRecoveryLimit"/> 约束，不会无限打转。
    /// </para>
    /// <para>
    /// 边界（说清楚，不假装做到）：mpv 侧只有一次整体 <c>PlayAsync</c>，没有独立音频通道，
    /// 所以「只续期坏的那条轨」之后仍然是**整体 reload**；做不到「只换音频、视频流不断」。
    /// </para>
    /// </summary>
    /// <param name="message">mpv 日志原文.</param>
    private async Task HandleMediaReadFailureAsync(string message)
    {
        LogPlaybackDiagnostics("media-read-failure", message);
        var now = Environment.TickCount64;
        if (_mediaReadRecovered || now - _lastMediaReadFailureTick < MediaReadFailureThrottleMs)
        {
            return;
        }

        _lastMediaReadFailureTick = now;
        _mediaReadRecovered = true;

        // 片尾重播是最常见的触发点：位置停在时长上，直接按原位置重载会重新落到同一个坑，
        // 所以「已经到片尾」时一律回到 0.
        var position = Player?.Position ?? 0;
        var atEnd = Player is { Duration: > 1 } && position >= Player.Duration - 1;
        var target = atEnd ? 0 : Math.Max(0, position - 2);
        logger.LogWarning(
            "媒体读取失败（解复用器读到半截/坏数据）：{Message}；字节代理={Proxy}，位置 {Position:F1}s（{Where}）",
            message,
            Services.Media.MediaBufferProxyBridge.IsEnabled ? "开" : "关",
            position,
            atEnd ? "片尾" : "播放中");

        // ── 第一级：续期（与代理开关无关，载体在媒体源上）──
        if (await TryRefreshMediaAddressAsync(position, target))
        {
            return;
        }

        // ── 第二级：全量重解析 + 重建播放器（改动前就有的行为）──
        _mediaReadRecovered = true;
        logger.LogWarning("媒体地址续期不可用或失败，退到全量重载：从 {Target:F1}s 重新加载", target);
        try
        {
            await ReloadAtAsync(target);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "媒体读取失败后重载失败");
        }
    }

    /// <summary>
    /// 第一级恢复：按当前媒体表示续期一次，成功则用新地址整体重载回原位置.
    /// </summary>
    /// <param name="position">故障时的播放位置（日志用）.</param>
    /// <param name="target">重载后要跳回的位置.</param>
    /// <returns>true = 已续期并重载，调用方不必再走全量重载.</returns>
    private async Task<bool> TryRefreshMediaAddressAsync(double position, double target)
    {
        var recovery = _sourceResolver?.Recovery;
        if (recovery?.Refresh is null)
        {
            // 没有续期能力（例如直播源、或解析器没建载体）：如实走旧路径，不打假日志.
            return false;
        }

        if (_mediaRefreshRecoveryCount >= MediaRefreshRecoveryLimit)
        {
            logger.LogWarning(
                "媒体地址续期已达本场上限（{Count}/{Limit}），不再尝试，退到全量重载",
                _mediaRefreshRecoveryCount,
                MediaRefreshRecoveryLimit);
            return false;
        }

        _mediaRefreshRecoveryCount++;
        var oldQn = recovery.VideoQualityId;
        Services.Media.MediaRefreshResult result;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            result = await recovery.Refresh(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // F4：这里只可能是本方法自己的 8 秒看门狗（外部没传取消令牌）或上游请求被取消。
            // 单独一支接住，避免被下面的 catch (Exception) 记成一次异常失败（换集/关窗时这是常态）.
            result = new Services.Media.MediaRefreshResult(
                null,
                null,
                oldQn,
                recovery.AudioQualityId,
                "cancelled");
            // cancelled（换集/关窗）不计入恢复次数上限，否则三次换集就把 MediaRefreshRecoveryLimit 耗尽，
            // 真正需要续期时反而不给做了。
            _mediaRefreshRecoveryCount--;
        }
        catch (Exception ex)
        {
            result = new Services.Media.MediaRefreshResult(
                null,
                null,
                oldQn,
                recovery.AudioQualityId,
                ex.GetType().Name);
        }

        var staged = result.HasAny && _sourceResolver is not null
            && _sourceResolver.TryStageRefreshedAddress(result.VideoUrl, result.AudioUrl);

        // 判据日志（P3）：旧/新 qn 都取发起播放时的快照，二者必然相等 —— **它不能用来证明没降档**；
        // 真正的证据是下一行的 结果=ok/fail 与 原因=（quality-signature-changed / segment-missing / stage-rejected）。
        logger.LogInformation(
            "媒体地址续期：原因=read-failure 旧qn={OldQn} 新qn={NewQn} 位置={Position:F1}s 结果={Result}{Extra}",
            oldQn,
            result.VideoQualityId,
            position,
            staged ? "ok" : "fail",
            staged
                ? $"，音频={result.AudioQualityId ?? "-"}，重载回 {target:F1}s"
                : $"，原因={result.Failure ?? "stage-rejected"}");

        if (!staged)
        {
            return false;
        }

        // 续期成功：把一次性闸还回去，让第二次故障还能自救（总量受 MediaRefreshRecoveryLimit 约束）.
        _mediaReadRecovered = false;
        try
        {
            await ReloadAtAsync(target);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "媒体地址续期成功但重载失败");
            return false;
        }
    }

    private async Task RecoverFromDeviceLostAsync(string message)
    {
        try
        {
            _deviceRecoverAttempts++;
            logger.LogWarning("检测到画面输出异常（第 {Count} 次）：{Message}", _deviceRecoverAttempts, message);

            if (_deviceRecoverAttempts == 1)
            {
                ShowPlayerTip("画面输出异常，正在重建播放器…", true);
                var position = Player?.Position ?? 0;
                await ReloadAtAsync(position);
                return;
            }

            // 重建过一次还是丢设备，说明这台机器的 mpv 输出已经不能用了，直接换网页播放器.
            ShowPlayerTip("画面仍未恢复，已切换到网页播放器", true);
            if (!await TryFallbackToWebEngineAsync(Player?.Position ?? 0))
            {
                ShowPlayerTip("播放器输出异常，请重开播放窗口", true);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "重建播放器失败");
            ShowPlayerTip("播放器输出异常，请重开播放窗口", true);
        }
        finally
        {
            _isDeviceRecovering = false;
        }
    }

    /// <summary>
    /// 放掉那个卡住的 mpv 播放器（不给它无限期拖住初始化线程）.
    /// </summary>
    /// <param name="player">卡住的播放器实例.</param>
    private async Task DisposeStuckPlayerAsync(PlayerSurface? player)
    {
        if (player is null)
        {
            return;
        }

        try
        {
            player.PropertyChanged -= OnPlayerPropertyChanged;
            await player.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "释放卡住的播放器失败，忽略");
        }
    }

    /// <summary>
    /// 让 mpv 画面子窗口不参与命中测试（t107），鼠标消息交回 XAML 播放器面板。
    /// <para>
    /// 幂等：内部先读 exStyle，已经带了 <c>WS_EX_TRANSPARENT</c> 就直接返回。按 <see cref="ClickThroughRetryDelaysMs"/>
    /// 逐级重试，因为 mpv 的子窗口由它自己创建、可能比 PlayAsync 返回晚，client 换代还会换新窗口；
    /// 重试用尽仍找不到窗口就静默结束（网页播放器、mpv 建不起来都属于这种正常情况）。
    /// </para>
    /// <para>
    /// 代价：mpv 从此收不到鼠标事件，自带绑定（左键 cycle-pause / 右键菜单 / 滚轮音量）全部失效，
    /// 交互由 <c>PlayerInteractivePanel</c> 接管（左键 PlayPauseCommand、双击全屏、右键菜单、拖拽进度）。
    /// </para>
    /// </summary>
    private void EnsureMpvClickThrough() => EnsureMpvClickThrough(0);

    /// <summary>
    /// 穿透设置的重试节奏（毫秒）。从「初始化就绪」起累计约 8.8 秒：
    /// 覆盖 mpv 晚建窗口、以及播放真正开始后 video-reconfig 换窗口两种情况。
    /// </summary>
    private static readonly int[] ClickThroughRetryDelaysMs = [300, 1000, 2500, 5000];

    private void EnsureMpvClickThrough(int stage)
    {
        var handle = Window?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        if (Services.MpvSurfaceService.EnsureClickThrough(handle))
        {
            return;
        }

        if (stage >= ClickThroughRetryDelaysMs.Length)
        {
            // 走到这里说明 8.8 秒内一直没找到可设的 mpv 子窗口：网页播放器/建不起来属正常，
            // 但如果是 mpv 真在放却设不上，MpvSurfaceService 那边已经留了逐窗口的失败日志.
            logger.LogDebug("mpv 点击穿透重试用尽（未找到可设置的 mpv 子窗口）");
            return;
        }

        _ = RetryEnsureMpvClickThroughAsync(stage);
    }

    private async Task RetryEnsureMpvClickThroughAsync(int stage)
    {
        try
        {
            await Task.Delay(ClickThroughRetryDelaysMs[stage]);
        }
        catch (Exception)
        {
            return;
        }

        queue.TryEnqueue(DispatcherQueuePriority.Low, () => EnsureMpvClickThrough(stage + 1));
    }

    private void OnConnectWatchdogTick(DispatcherQueueTimer sender, object args)
    {
        sender.Tick -= OnConnectWatchdogTick;
        _connectWatchdog = null;
        if (!IsConnecting)
        {
            return;
        }

        logger.LogWarning("初始化超过 45 秒仍未收尾，强制关闭连接中状态");
        IsConnecting = false;
    }

    public void UpdateTheme(ElementTheme theme)
        => Window?.SetTheme(theme);

    /// <summary>
    /// 关闭播放器.
    /// </summary>
    public void Close()
    {
        StopLive();
        Window?.Close();
    }

    private void ShowPlayerWindow()
    {
        // 性能探针（三级）：检查点，只进 PERFWM3:layout 的 detail 时间线.
        Services.PerfWidgetMountTrace.Mark("show-window-start");

        if (Window?.IsDisposed != false)
        {
            Window = new PlayerWindow();
            Window.SetActiveAction(isActive => queue.TryEnqueue(DispatcherQueuePriority.Low, () => IsWindowDeactivated = !isActive));
            Window.GetWindow().Destroying += OnWindowDestroying;
            Window.SizeChanged += OnWindowSizeChanged;
            var pointerSource = InputPointerSource.GetForIsland(Window.XamlRoot?.ContentIsland);
            pointerSource.PointerReleased += OnWindowPointerReleased;
            var keyboardSource = InputKeyboardSource.GetForIsland(Window.XamlRoot?.ContentIsland);
            keyboardSource.KeyDown += OnWindowKeyDown;
            keyboardSource.KeyUp += OnWindowKeyUp;
        }

        Services.PerfWidgetMountTrace.Mark("player-window-ready");

        var hideMainWindowOnPlay = SettingsToolkit.ReadLocalSetting(SettingNames.HideMainWindowOnPlay, true);

        if (!Window.GetWindow().IsVisible)
        {
            Window!.Show(Player == null && !hideMainWindowOnPlay);
        }

        Services.PerfWidgetMountTrace.Mark("window-shown");

        var isFirstLoad = !_uiElementSetted;
        if (!_uiElementSetted)
        {
            // 性能探针（三级）第一级：播放器覆盖层控件实例化（XAML InitializeComponent）.
            Services.PerfWidgetMountTrace.MarkCtorStart();
            var overlay = new PlayerOverlay { ViewModel = this };
            Services.PerfWidgetMountTrace.MarkCtorEnd("control=PlayerOverlay host=DesktopWindowXamlSource");

            // 性能探针（三级）第二级起点：Reactor 播放器壳（PlayerShell）挂进窗口可视树，
            // 壳内用 XamlHostElement 托管同一个 PlayerOverlay 实例；不重建播放器实例.
            Services.PerfWidgetMountTrace.MarkMount();
            var shell = new BiliCopilot.UI.Reactor.PlayerShell(this, overlay);
            Window!.SetShell(shell, overlay);
            Services.PerfWidgetMountTrace.Mark("set-ui-element-done");
            _uiElementSetted = true;

            var currentTheme = SettingsToolkit.ReadLocalSetting(SettingNames.AppTheme, ElementTheme.Default);
            Window.SetTheme(currentTheme);
        }

        if (hideMainWindowOnPlay && isFirstLoad)
        {
            var mainWnd = this.Get<Core.AppViewModel>().Windows.First(p => p is MainWindow);
            if (mainWnd.AppWindow.IsVisible)
            {
                var scaleFactor = HwndExtensions.GetDpiForWindow(mainWnd.GetWindowHandle()) / 96d;
                var windowLeft = SettingsToolkit.ReadLocalSetting(SettingNames.MainWindowPositionLeft, 0);
                var windowTop = SettingsToolkit.ReadLocalSetting(SettingNames.MainWindowPositionTop, 0);
                var windowWidth = SettingsToolkit.ReadLocalSetting(SettingNames.MainWindowWidth, 1120d);
                var windowHeight = SettingsToolkit.ReadLocalSetting(SettingNames.MainWindowHeight, 740d);
                Window.GetWindow().MoveAndResize(new Windows.Graphics.RectInt32(windowLeft, windowTop, Convert.ToInt32(windowWidth * scaleFactor), Convert.ToInt32(windowHeight * scaleFactor)));
                if (SettingsToolkit.ReadLocalSetting(SettingNames.IsMainWindowMaximized, false))
                {
                    (Window.GetWindow().Presenter as OverlappedPresenter)?.Maximize();
                }

                mainWnd.Hide();
            }
        }

        if (isFirstLoad)
        {
            var defaultPresenter = SettingsToolkit.ReadPlayerDisplayMode();
            if (defaultPresenter == PlayerDisplayMode.FullScreen)
            {
                Window.EnterFullScreen();
            }
            else if (defaultPresenter == PlayerDisplayMode.CompactOverlay)
            {
                Window.EnterCompactOverlay();
            }
        }

        IsVerticalScreen = Window!.GetWindow().Presenter.Kind is Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen or Microsoft.UI.Windowing.AppWindowPresenterKind.CompactOverlay
            ? Window.GetWindow().Size.Height > Window.GetWindow().Size.Width
            : Window.GetWindow().Size.Height >= Window.GetWindow().Size.Width;
        CheckBlackBackgroundVisible();
        Services.PerfWidgetMountTrace.Mark("show-window-end");
    }

    private async Task SelectSourceAsync(SourceItemViewModel source)
    {
        if (source is null)
        {
            return;
        }

        var previous = Sources.FirstOrDefault(p => p.IsSelected);
        foreach (var item in Sources)
        {
            item.IsSelected = item.Equals(source);
        }

        var selected = Sources.FirstOrDefault(s => s.IsSelected);
        SelectedSource = selected;
        UpdateActualQualityText();

        // 原实现只是 Player.ReplayAsync(Player.Position)：那是把"已经加载的旧媒体"原地重播一遍，
        // 解析器没有重跑、新清晰度的地址根本没取，所以切了等于没切；再加上重播后视频输出没接回去，
        // 就成了"画面静止、只有声音".
        // 现在和结束页切视频走同一条路：复用现有 mpv（不 dispose 再 new，重建正是白屏卡死/闪退的根源），
        // 换掉解析器的清晰度后让播放器按新源重新加载，再跳回原位置.
        if (selected is null || _sourceResolver is not VideoMediaSourceResolver videoResolver)
        {
            return;
        }

        _continuePosition = Player?.Position;
        _snapshot.PreferQuality = selected.Data.Quality;
        // 换清晰度 = 输入分辨率变化；清掉补帧签名，载入后的 Reapply 会按新尺寸重挂 RIFE，
        // 避免 vf_rife 因「input size changed」永久退回 passthrough.
        _lastInterpolationSignature = null;
        videoResolver.ResetSnapshot(_snapshot);

        try
        {
            await InitializeWithReuseAsync(_snapshot);

            // InitializeCoreAsync 内部把异常兜住了，失败只会写 ErrorMessage，所以这里看它.
            if (!string.IsNullOrEmpty(ErrorMessage))
            {
                throw new InvalidOperationException(ErrorMessage);
            }

            var target = _continuePosition ?? 0;
            if (Player is { IsWebEngine: false } && target > 0.5)
            {
                var duration = Player.Duration;
                if (duration > 1)
                {
                    target = Math.Min(target, duration - 1);
                }

                await ApplySeekAsync(target);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "切换清晰度失败：{Quality}", selected.Data.Quality);
            ShowPlayerTip($"切换到 {selected.Data.Quality} 失败，已退回原来的清晰度", true);

            // 回滚选择状态，别让界面显示成"已经切过去了".
            if (previous is not null)
            {
                foreach (var item in Sources)
                {
                    item.IsSelected = item.Equals(previous);
                }

                SelectedSource = previous;
                _snapshot.PreferQuality = previous.Data.Quality;
                videoResolver.ResetSnapshot(_snapshot);
            }
        }
    }

    /// <summary>
    /// 按「真正生效的 qn」刷新顶栏画质文案.
    /// 走过第三方解锁时 qn 可能比内核格式列表里最高一档还高（列表里没有这一项），
    /// 所以匹配不到就直接显示 qn=xxx，而不是退回列表里的旧项.
    /// </summary>
    private void UpdateActualQualityText()
    {
        var qn = _sourceResolver switch
        {
            VideoMediaSourceResolver video => video.ActualQuality,
            PgcMediaSourceResolver pgc => pgc.ActualQuality,
            _ => 0,
        };

        if (qn <= 0)
        {
            ActualQualityText = Sources.FirstOrDefault(p => p.IsSelected)?.Name ?? "自动";
            return;
        }

        var match = Sources.FirstOrDefault(p => p.Data.Quality == qn);
        var text = match?.Name ?? QualityUnlockHistoryService.FormatQuality(qn);

        // §5.3：解锁降档不许静默。请求 120 只拿到 112 时，顶栏除了显示实际档位，
        // 还要把「请求了什么但没给」写出来，用户才知道不是自己在菜单里选错了。
        if (_sourceResolver is VideoMediaSourceResolver { LastUnlockDowngraded: true } downgraded)
        {
            text = $"{text}（请求 qn={downgraded.LastUnlockRequestedQuality} 未给，片源/账号限制）";
        }

        ActualQualityText = text;
    }

    private void CheckBottomProgressBarVisible()
        => IsBottomProgressBarVisible = !IsLive
            && !IsControlsVisible
            && SettingsToolkit.ReadLocalSetting(SettingNames.IsBottomProgressBarVisible, true);

    partial void OnIsControlsVisibleChanged(bool value)
    {
        if (Services.PerfProbe.IsEnabled)
        {
            Services.PerfProbe.Count("TopBar.IsControlsVisible.Set");
            Services.PerfProbe.Measure(
                "TopBar.SetCaptionButtonVisibility",
                () => Window?.SetCaptionButtonVisibility(value));
        }
        else
        {
            Window?.SetCaptionButtonVisibility(value);
        }
    }

    partial void OnIsControlsVisibleChanged(bool oldValue, bool newValue)
    {
        if (Services.PerfProbe.IsEnabled)
        {
            Services.PerfProbe.Measure(
                "TopBar.BottomProgressBar",
                CheckBottomProgressBarVisible);
            Services.PerfProbe.FlushIfDue();
        }
        else
        {
            CheckBottomProgressBarVisible();
        }

        // 窗口 z-order 只在真正变化时同步：每次顶栏显隐都 SetWindowPos 会和 mpv
        // 子窗口的合成互相打扰，这是顶栏路径上唯一跨到非客户区的窗口操作.
        var topMost = Window?.IsTopMost() ?? false;
        if (_lastTopMostSynced != topMost)
        {
            _lastTopMostSynced = topMost;
            if (Services.PerfProbe.IsEnabled)
            {
                Services.PerfProbe.Measure("TopBar.IsTopMost.Sync", () => IsTopMost = topMost);
            }
            else
            {
                IsTopMost = topMost;
            }
        }
    }

    partial void OnIsSubtitleEnabledChanged(bool value)
    {
        ToggleSubtitleEnabledCommand.Execute(value);
    }

    private async Task LoadSponsorBlockAsync(MediaSnapshot snapshot)
    {
        if (!SettingsToolkit.ReadLocalSetting(SettingNames.EnableSponsorBlock, true))
        {
            return;
        }

        var rawId = snapshot.Type == BiliMediaType.Video ? snapshot.Video?.Identifier.Id : null;
        if (string.IsNullOrEmpty(rawId) || _isSponsorLoading)
        {
            return;
        }

        var loadGeneration = _mediaGeneration;
        if (!await WaitForFirstFrameWindowAsync(loadGeneration, 2500).ConfigureAwait(true))
        {
            return;
        }

        // 首帧窗口已过（或已超时）再开始换 BV / 多源查询，避免和起播抢线程池与带宽.
        if (_isSponsorLoading)
        {
            return;
        }

        // 快照里给的是 aid（114929466089407），SponsorBlock 要的是 BV 号，先换一下.
        var videoId = await SponsorBlockService.ResolveBvidAsync(rawId, logger);
        if (string.IsNullOrEmpty(videoId) || loadGeneration != _mediaGeneration)
        {
            logger.LogWarning("拿不到 BV 号或已切走，空降助手跳过本次查询");
            return;
        }

        _sponsorLoadGeneration = loadGeneration;
        _isSponsorLoading = true;
        var sponsorToken = _initCts?.Token ?? _lifetimeCts.Token;
        try
        {
            // 检查过程写进左下角药丸：先报下在查哪个视频、几路来源.
            var sourceNames = new List<string> { "SponsorBlock" };
            if (AdCloudService.IsEnabled)
            {
                sourceNames.Add("云端库");
            }

            if (BiliJumpService.IsEnabled)
            {
                sourceNames.Add("Bilijump");
            }

            if (AiAdAnalyzer.IsEnabled)
            {
                sourceNames.Add("AI");
            }

            PushAdSkipLog($"空降：检查 {videoId}（{string.Join(" + ", sourceNames)}）", TimeSpan.FromSeconds(12));
            var adCheckKey = $"ad-check-{loadGeneration}";
            BeginSessionTask(adCheckKey, SessionCategoryAdSkip, $"正在检查广告片段（{videoId}）", string.Join(" + ", sourceNames));
            string? aiTaskKey = null;
            if (AiAdAnalyzer.IsEnabled)
            {
                aiTaskKey = $"ai-ad-{loadGeneration}";
                BeginSessionTask(aiTaskKey, SessionCategoryAi, "正在使用 AI 识别广告片段", AiAdAnalyzer.CurrentSubtitleModel);
            }
            logger.LogInformation(
                "空降助手设置：开关={Enabled} 手动={Manual} 最短={Min:F0}s 服务器={Server} AI={Ai} 音频={Audio} 云端={Cloud}",
                SettingsToolkit.ReadLocalSetting(SettingNames.EnableSponsorBlock, true),
                SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockManualMode, false),
                SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockMinDuration, 3d),
                SponsorBlockService.CurrentServer,
                AiAdAnalyzer.IsEnabled,
                AiAdAnalyzer.IsAudioEnabled,
                AdCloudService.IsEnabled);

            // 三路快查并行走 SponsorSourceGate；AI 识别独立并发运行（不占快查槽位、不阻塞跳过点生效），
            // 谁先回来先并入 _sponsorSegments，切视频时由 sponsorToken 立即取消旧 AI 请求.
            var currentCid = ResolveCurrentCid(snapshot);
            var segments = new List<SponsorSegment>();
            var sponsorTask = RunSponsorSourceAsync(() => SponsorBlockService.GetSegmentsAsync(videoId, currentCid, logger), sponsorToken);
            var cloudTask = AdCloudService.IsEnabled
                ? RunSponsorSourceAsync(() => AdCloudService.GetSegmentsAsync(videoId, logger), sponsorToken)
                : Task.FromResult<IReadOnlyList<SponsorSegment>>([]);
            var bilijumpTask = BiliJumpService.IsEnabled
                ? RunSponsorSourceAsync(() => QueryBiliJumpAsync(videoId, currentCid), sponsorToken)
                : Task.FromResult<IReadOnlyList<SponsorSegment>>([]);
            var aiTask = AiAdAnalyzer.IsEnabled
                ? AnalyzeAdsWithAiAsync(videoId, snapshot, sponsorToken)
                : Task.FromResult<IReadOnlyList<SponsorSegment>>([]);

            await Task.WhenAll(sponsorTask, cloudTask, bilijumpTask);
            if (loadGeneration != _mediaGeneration)
            {
                return;
            }

            var sponsorSegments = await sponsorTask;
            segments.AddRange(sponsorSegments);
            logger.LogInformation("片段来源 sponsorblock：{Count} 段（视频 {VideoId}，服务器 {Server}）", sponsorSegments.Count, videoId, SponsorBlockService.CurrentServer);
            PushAdSkipLog($"来源 SponsorBlock（{SponsorBlockService.CurrentServer}）：{sponsorSegments.Count} 段", TimeSpan.FromSeconds(10));
            foreach (var item in sponsorSegments)
            {
                logger.LogInformation("  片段 {Start:F1}-{End:F1}s {Category}({Action})", item.Start, item.End, item.CategoryName, item.ActionType);
            }

            if (AdCloudService.IsEnabled)
            {
                var cloudSegments = await cloudTask;
                segments.AddRange(cloudSegments);
                logger.LogInformation("片段来源 云端广告库：{Count} 段", cloudSegments.Count);
                PushAdSkipLog($"来源 云端广告库：{cloudSegments.Count} 段", TimeSpan.FromSeconds(10));
            }
            else
            {
                logger.LogInformation("云端广告库未启用，跳过该来源");
                PushAdSkipLog("来源 云端广告库：未启用，跳过", TimeSpan.FromSeconds(10));
            }

            if (BiliJumpService.IsEnabled)
            {
                var bilijumpSegments = await bilijumpTask;
                segments.AddRange(bilijumpSegments);
                logger.LogInformation("片段来源 Bilijump 云端库：{Count} 段", bilijumpSegments.Count);
                PushAdSkipLog($"来源 Bilijump 云端库：{bilijumpSegments.Count} 段", TimeSpan.FromSeconds(10));
                foreach (var item in bilijumpSegments)
                {
                    logger.LogInformation("  Bilijump {Start:F1}-{End:F1}s 广告主={Note}", item.Start, item.End, string.IsNullOrEmpty(item.Note) ? "未标注" : item.Note);
                }
            }
            else
            {
                logger.LogInformation("Bilijump 云端库未启用，跳过该来源");
                PushAdSkipLog("来源 Bilijump：未启用，跳过", TimeSpan.FromSeconds(10));
            }

            // 自检开关按视频刷新一次，播放位置回调里只读字段（见 CheckSponsorBlock 的说明）.
            RefreshAdSkipTestFlags();
            var testRanges = ReadSegmentRangeTest();

            // 快查来源先落表生效，不等慢速 AI 返回.
            var mediaDuration = Player?.Duration ?? 0;
            _sponsorSegments = testRanges.Count > 0
                ? SegmentPlanner.Plan(testRanges, mediaDuration)
                : SegmentPlanner.Plan(segments, mediaDuration, enabledCategories: SponsorBlockService.GetPlanCategoryAllowList());
            logger.LogInformation("快查跳过片段已生效：{Count} 段", _sponsorSegments.Count);
            CompleteSessionTask(adCheckKey, SessionCategoryAdSkip, $"快查广告检查完成：命中 {_sponsorSegments.Count} 段", $"SponsorBlock：{sponsorSegments.Count} 段");

            if (AiAdAnalyzer.IsEnabled)
            {
                var aiSegments = await aiTask;
                if (loadGeneration != _mediaGeneration)
                {
                    if (aiTaskKey is not null)
                    {
                        CompleteSessionTask(aiTaskKey, SessionCategoryAi, "AI 识别已取消（已切视频）", isWarning: true);
                    }

                    return;
                }

                segments.AddRange(aiSegments);
                logger.LogInformation("片段来源 AI 识别：{Count} 段（音频分析 {Audio}）", aiSegments.Count, AiAdAnalyzer.IsAudioEnabled ? "开" : "关");
                if (aiTaskKey is not null)
                {
                    CompleteSessionTask(
                        aiTaskKey,
                        SessionCategoryAi,
                        $"AI 识别完成：发现 {aiSegments.Count} 段广告",
                        $"模型 {AiAdAnalyzer.CurrentSubtitleModel} · 音频{(AiAdAnalyzer.IsAudioEnabled ? "开" : "关")}");
                }

                PushAdSkipLog($"来源 AI 识别：{aiSegments.Count} 段（模型 {AiAdAnalyzer.CurrentSubtitleModel}）", TimeSpan.FromSeconds(10));
                if (aiSegments.Count > 0 && testRanges.Count == 0)
                {
                    mediaDuration = Player?.Duration ?? 0;
                    _sponsorSegments = SegmentPlanner.Plan(segments, mediaDuration, enabledCategories: SponsorBlockService.GetPlanCategoryAllowList());
                }
            }
            else
            {
                logger.LogInformation("AI 识别未启用，跳过该来源");
                PushAdSkipLog("来源 AI 识别：未启用，跳过", TimeSpan.FromSeconds(10));
            }

            logger.LogInformation("跳过片段检查完成：{Count} 段", _sponsorSegments.Count);
            PushAdSkipLog($"检查完成：共 {_sponsorSegments.Count} 段", TimeSpan.FromSeconds(8));
            if (_sponsorSegments.Count > 0)
            {
                logger.LogInformation("共找到 {Count} 段可跳过片段（来源：{Sources}）", _sponsorSegments.Count,
                    string.Join("/", _sponsorSegments.Select(p => p.Source).Distinct()));
                var stamps = string.Join("、", _sponsorSegments.Take(3).Select(p => $"{FormatSkipStamp(p.Start)}–{FormatSkipStamp(p.End)}"));
                var more = _sponsorSegments.Count > 3 ? $"…共 {_sponsorSegments.Count} 段" : string.Empty;
                PushAdSkipLog($"监测到广告片段 {stamps}{more}");
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "获取跳过片段失败");
            _sponsorSegments = Array.Empty<SponsorSegment>();
        }
        finally
        {
            if (_sponsorLoadGeneration == loadGeneration)
            {
                _isSponsorLoading = false;
            }
        }
    }

    /// <summary>
    /// 当前分 P 的 cid：优先问连接器（它持有「正在播的那个分 P」），
    /// 其次看快照里的偏好分 P；都没有就返回空串，交给上游按第 1 P 兜底.
    /// </summary>
    private string ResolveCurrentCid(MediaSnapshot snapshot)
    {
        if (Connector is VideoConnectorViewModel videoConnector
            && !string.IsNullOrEmpty(videoConnector._part?.Identifier.Id))
        {
            return videoConnector._part!.Identifier.Id;
        }

        return snapshot.PreferPart?.Identifier.Id ?? string.Empty;
    }

    /// <summary>
    /// 查 Bilijump 云端广告库（按 cid），并行参与上面的多源合并.
    /// <para>
    /// cid 跟着当前分 P 走：这个库是按 cid 存数据的，拿第 1 P 的 cid 去查第 3 P
    /// 会命中别人的时间点（这就是「换 P 后跳过点错位」的来源）.
    /// </para>
    /// </summary>
    /// <param name="videoId">视频 BV 号.</param>
    /// <param name="currentCid">当前分 P 的 cid；为空时退回按 bvid 解析.</param>
    private async Task<IReadOnlyList<SponsorSegment>> QueryBiliJumpAsync(string videoId, string currentCid)
    {
        var cid = !string.IsNullOrEmpty(currentCid)
            ? currentCid
            : await BiliJumpService.ResolveCidAsync(videoId, 1, logger);
        if (string.IsNullOrEmpty(cid))
        {
            logger.LogInformation("Bilijump：拿不到 cid，跳过");
            return [];
        }

        var result = await BiliJumpService.GetSegmentsAsync(cid, logger);
        logger.LogInformation("Bilijump：cid={Cid} 命中 {Count} 段", cid, result.Count);
        return result;
    }

    /// <summary>
    /// 更新药丸提示文字：剩余时间 + 来源 + 广告主.
    /// </summary>
    private void UpdateSkipPromptCountdown(SponsorSegment segment, double position)
    {
        var remaining = Math.Max(0, (int)Math.Ceiling(segment.End - position));
        var source = DescribeSegmentSource(segment.Source);
        var text = string.IsNullOrEmpty(segment.Note)
            ? $"跳过广告片段 · 剩 {remaining}s · {source}"
            : $"跳过广告 · {segment.Note} · 剩 {remaining}s · {source}";
        if (!string.Equals(SkipPromptText, text, StringComparison.Ordinal))
        {
            SkipPromptText = text;
        }
    }

    private static string DescribeSegmentSource(string? source)
        => (source ?? string.Empty).ToLowerInvariant() switch
        {
            "sponsorblock" => "空降助手",
            "cloud" => "云端库",
            "bilijump" => "Bilijump 库",
            "ai" => "AI 识别",
            "test" => "自检",
            _ => "未知来源",
        };

    private async Task<IReadOnlyList<SponsorSegment>> AnalyzeAdsWithAiAsync(string videoId, MediaSnapshot snapshot, CancellationToken cancellationToken)
    {
        var stageLife = TimeSpan.FromSeconds(12);

        // 自检：LocalState 下放 adskip-ai-test.txt，内容当作字幕直接喂给 AI，用来验证识别流程.
        var subtitleText = ReadAiTestSubtitle() ?? await GetSubtitleTextAsync(snapshot, cancellationToken);
        if (cancellationToken.IsCancellationRequested)
        {
            return Array.Empty<SponsorSegment>();
        }

        var videoInfo = (Connector as VideoConnectorViewModel)?._view?.Information;
        var videoTitle = videoInfo?.Identifier.Title ?? snapshot.Video?.Identifier.Title ?? videoId;
        var videoAuthor = videoInfo?.Publisher?.User?.Name ?? snapshot.Video?.Publisher?.User?.Name ?? string.Empty;
        var videoUrl = Services.AiBlockedLogService.BuildVideoUrl(videoId);

        if (!string.IsNullOrWhiteSpace(subtitleText))
        {
            // 对齐 bilijump-ai：带上视频标题，帮助模型区分测评视频与植入广告.
            if (!string.IsNullOrWhiteSpace(videoTitle) && !string.Equals(videoTitle, videoId, StringComparison.Ordinal) && !subtitleText.StartsWith("标题:", StringComparison.Ordinal))
            {
                subtitleText = $"标题: {videoTitle}\n\n内容:\n\n{subtitleText}";
            }

            logger.LogInformation("字幕识别素材：{Length} 字（含标题上下文）", subtitleText.Length);
            PushAdSkipLog(
                $"字幕素材：{subtitleText.Length} 字 → {AiAdAnalyzer.CurrentSubtitleModel}",
                stageLife);
            var result = await AiAdAnalyzer.AnalyzeSubtitleAsync(
                subtitleText,
                logger,
                text => PushAdSkipLog(text, stageLife),
                cancellationToken);
            logger.LogInformation("AI 字幕识别结果：{Count} 段", result.Count);
            if (result.Count > 0)
            {
                var summary = string.Join("、", result.Take(4).Select(p => $"{FormatSkipStamp(p.Start)}–{FormatSkipStamp(p.End)}"));
                var more = result.Count > 4 ? $"…共 {result.Count} 段" : string.Empty;
                Services.AiBlockedLogService.Record(
                    Services.AiBlockedLogService.KindSubtitleAd,
                    videoId,
                    videoTitle,
                    videoAuthor,
                    $"跳过 {result.Count} 段：{summary}{more}（{AiAdAnalyzer.CurrentSubtitleModel}）",
                    1d,
                    videoUrl);
                return result;
            }

            Services.AiBlockedLogService.Record(
                Services.AiBlockedLogService.KindSubtitleAd,
                videoId,
                videoTitle,
                videoAuthor,
                $"未发现广告（字幕 {subtitleText.Length} 字 · {AiAdAnalyzer.CurrentSubtitleModel}）",
                1d,
                videoUrl);
        }
        else
        {
            logger.LogInformation("没有可用字幕，准备走音频识别");
            PushAdSkipLog("字幕素材：没有字幕，改走音频识别", stageLife);
            Services.AiBlockedLogService.Record(
                Services.AiBlockedLogService.KindSubtitleAd,
                videoId,
                videoTitle,
                videoAuthor,
                "无可用字幕，尝试改走音频识别",
                1d,
                videoUrl);
        }

        if (cancellationToken.IsCancellationRequested || !AiAdAnalyzer.IsAudioEnabled || _sourceResolver is null)
        {
            logger.LogInformation("音频识别未启用或没有播放源，跳过");
            PushAdSkipLog("音频识别：未启用或没有播放源，跳过", TimeSpan.FromSeconds(10));
            return Array.Empty<SponsorSegment>();
        }

        if (!AiAdAnalyzer.HasDashScopeKey)
        {
            logger.LogInformation("未配置阿里云 DashScope Key，音频识别跳过（无字幕时 AI 跳过不可用）");
            PushAdSkipLog("音频识别：没配 DashScope Key，跳过", TimeSpan.FromSeconds(10));
            return Array.Empty<SponsorSegment>();
        }

        try
        {
            var source = await _sourceResolver.GetSourceAsync();
            var audioUrl = source?.Options?.AudioTracks?.FirstOrDefault();
            if (string.IsNullOrEmpty(audioUrl))
            {
                logger.LogInformation("没有音轨地址，音频识别跳过");
                PushAdSkipLog("音频识别：拿不到音轨地址，跳过", TimeSpan.FromSeconds(10));
                return Array.Empty<SponsorSegment>();
            }

            var cookie = this.Get<Richasy.BiliKernel.Bili.Authorization.IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;
            PushAdSkipLog($"音频识别：{AiAdAnalyzer.CurrentAudioModel} 转写 → 大模型", TimeSpan.FromSeconds(12));
            var audioResult = await AiAdAnalyzer.AnalyzeAudioAsync(
                audioUrl,
                cookie,
                logger,
                text => PushAdSkipLog(text, TimeSpan.FromSeconds(12)),
                cancellationToken);
            if (audioResult.Count > 0)
            {
                var summary = string.Join("、", audioResult.Take(4).Select(p => $"{FormatSkipStamp(p.Start)}–{FormatSkipStamp(p.End)}"));
                var more = audioResult.Count > 4 ? $"…共 {audioResult.Count} 段" : string.Empty;
                Services.AiBlockedLogService.Record(
                    Services.AiBlockedLogService.KindSubtitleAd,
                    videoId,
                    videoTitle,
                    videoAuthor,
                    $"音频识别跳过 {audioResult.Count} 段：{summary}{more}（{AiAdAnalyzer.CurrentAudioModel}）",
                    1d,
                    videoUrl);
            }

            return audioResult;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "音频广告识别失败");
            PushAdSkipLog($"音频识别失败：{ex.Message}", TimeSpan.FromSeconds(10));
            Services.AiBlockedLogService.Record(
                Services.AiBlockedLogService.KindSubtitleAd,
                videoId,
                videoTitle,
                videoAuthor,
                $"音频识别失败：{ex.Message}",
                1d,
                videoUrl);
            return Array.Empty<SponsorSegment>();
        }
    }

    private static bool IsChineseLanguageName(string? name)
        => !string.IsNullOrWhiteSpace(name)
            && (name.Contains("中文", StringComparison.OrdinalIgnoreCase)
                || name.Contains("zh", StringComparison.OrdinalIgnoreCase)
                || name.Contains("国语", StringComparison.OrdinalIgnoreCase)
                || name.Contains("普通话", StringComparison.OrdinalIgnoreCase));

    private async Task<string?> GetSubtitleTextAsync(MediaSnapshot snapshot, CancellationToken cancellationToken)
    {
        try
        {
            if (Connector is not VideoConnectorViewModel videoVM)
            {
                return null;
            }

            var aid = videoVM._view.Information.Identifier.Id;
            var cid = videoVM._part.Identifier.Id;
            var service = this.Get<Richasy.BiliKernel.Bili.Media.ISubtitleService>();
            var metas = await service.GetSubtitleMetasAsync(aid, cid, cancellationToken);
            if (metas is null || metas.Count == 0)
            {
                logger.LogInformation("BiliKernel 没有字幕元数据，改走 player/wbi/v2 接口");
                return await GetSubtitleTextFromApiAsync(aid, cid, cancellationToken);
            }

            // 优先中文（先人工后 AI），避免同时有中文 AI 字幕和外语人工字幕时误选外语.
            var meta = metas.FirstOrDefault(p => !p.IsAI && IsChineseLanguageName(p.LanguageName))
                ?? metas.FirstOrDefault(p => p.IsAI && IsChineseLanguageName(p.LanguageName))
                ?? metas.FirstOrDefault(p => !p.IsAI)
                ?? metas[0];
            var url = meta.Url?.ToString();
            if (string.IsNullOrEmpty(url))
            {
                logger.LogInformation("字幕元数据没有地址，改走 player/wbi/v2 接口");
                return await GetSubtitleTextFromApiAsync(aid, cid, cancellationToken);
            }

            if (url.StartsWith("//", StringComparison.Ordinal))
            {
                url = "https:" + url;
            }

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
            var content = await client.GetStringAsync(url, cancellationToken);
            using var document = System.Text.Json.JsonDocument.Parse(content);
            if (!document.RootElement.TryGetProperty("body", out var body) || body.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                logger.LogWarning("字幕文件缺少 body 数组，改走 player/wbi/v2 接口：{Url}", url);
                return await GetSubtitleTextFromApiAsync(aid, cid, cancellationToken);
            }

            var builder = new System.Text.StringBuilder();
            foreach (var item in body.EnumerateArray())
            {
                var from = item.TryGetProperty("from", out var fromNode) ? fromNode.GetDouble() : 0;
                var to = item.TryGetProperty("to", out var toNode) ? toNode.GetDouble() : 0;
                var text = item.TryGetProperty("content", out var textNode) ? textNode.GetString() : null;
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                builder.AppendLine($"{from:F2} --> {to:F2}");
                builder.AppendLine(text);
            }

            return builder.Length > 0 ? builder.ToString() : await GetSubtitleTextFromApiAsync(aid, cid, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "主通道获取字幕文本失败，尝试备用字幕接口");
            if (Connector is VideoConnectorViewModel fallbackVm)
            {
                return await GetSubtitleTextFromApiAsync(fallbackVm._view.Information.Identifier.Id, fallbackVm._part.Identifier.Id, cancellationToken);
            }

            return null;
        }
    }

    /// <summary>
    /// 备用字幕通道：先尝试 player/wbi/v2（对齐 bilijump-ai），失败或为空再回退 player/v2.
    /// </summary>
    private async Task<string?> GetSubtitleTextFromApiAsync(string aid, string cid, CancellationToken cancellationToken)
    {
        try
        {
            var cookie = this.Get<Richasy.BiliKernel.Bili.Authorization.IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
            if (!string.IsNullOrEmpty(cookie))
            {
                client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", cookie);
            }

            var endpoints = new[]
            {
                $"https://api.bilibili.com/x/player/wbi/v2?aid={aid}&cid={cid}",
                $"https://api.bilibili.com/x/player/v2?aid={aid}&cid={cid}",
            };

            foreach (var endpoint in endpoints)
            {
                try
                {
                    var metaJson = await client.GetStringAsync(endpoint, cancellationToken);
                    using var metaDocument = System.Text.Json.JsonDocument.Parse(metaJson);
                    if (!metaDocument.RootElement.TryGetProperty("data", out var data) ||
                        !data.TryGetProperty("subtitle", out var subtitle) ||
                        !subtitle.TryGetProperty("subtitles", out var subtitles) ||
                        subtitles.ValueKind != System.Text.Json.JsonValueKind.Array)
                    {
                        continue;
                    }

                    var candidates = new List<(string Url, bool IsChinese, bool IsAi, double Weight)>();
                    foreach (var item in subtitles.EnumerateArray())
                    {
                        var url = item.TryGetProperty("subtitle_url", out var urlNode) ? urlNode.GetString() : null;
                        if (string.IsNullOrWhiteSpace(url))
                        {
                            continue;
                        }

                        if (url.StartsWith("//", StringComparison.Ordinal))
                        {
                            url = "https:" + url;
                        }

                        var lanDoc = item.TryGetProperty("lan_doc", out var lanDocNode) ? lanDocNode.GetString() : null;
                        var lan = item.TryGetProperty("lan", out var lanNode) ? lanNode.GetString() : null;
                        var isChinese = IsChineseLanguageName(lanDoc) || IsChineseLanguageName(lan);
                        var isAi = url.Contains("ai_subtitle", StringComparison.OrdinalIgnoreCase);
                        var weight = item.TryGetProperty("weight", out var weightNode) && weightNode.TryGetDouble(out var w) ? w : 0;
                        candidates.Add((Url: url, IsChinese: isChinese, IsAi: isAi, Weight: weight));
                    }

                    if (candidates.Count == 0)
                    {
                        continue;
                    }

                    var ordered = candidates
                        .OrderByDescending(p => p.IsChinese)
                        .ThenBy(p => p.IsAi)
                        .ThenByDescending(p => p.Weight)
                        .Select(p => (p.Url, p.Weight))
                        .ToList();

                    var content = await FetchSubtitleBodyAsync(client, ordered);
                    if (content is not null)
                    {
                        return content;
                    }

                    logger.LogInformation("字幕接口 {Endpoint} 有 {Count} 条字幕地址，但都没取到内容", endpoint, candidates.Count);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "备用字幕接口请求失败：{Endpoint}", endpoint);
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "备用字幕接口失败");
            return null;
        }
    }

    private async Task<string?> FetchSubtitleBodyAsync(HttpClient client, IReadOnlyList<(string Url, double Weight)> candidates)
    {
        foreach (var candidate in candidates.OrderByDescending(p => p.Weight))
        {
            try
            {
                var json = await client.GetStringAsync(candidate.Url);
                using var document = System.Text.Json.JsonDocument.Parse(json);
                if (!document.RootElement.TryGetProperty("body", out var body) || body.ValueKind != System.Text.Json.JsonValueKind.Array)
                {
                    continue;
                }

                var builder = new System.Text.StringBuilder();
                foreach (var item in body.EnumerateArray())
                {
                    var from = item.TryGetProperty("from", out var fromNode) ? fromNode.GetDouble() : 0;
                    var to = item.TryGetProperty("to", out var toNode) ? toNode.GetDouble() : 0;
                    var text = item.TryGetProperty("content", out var textNode) ? textNode.GetString() : null;
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        continue;
                    }

                    builder.AppendLine($"{from:F2} --> {to:F2}");
                    builder.AppendLine(text);
                }

                if (builder.Length > 0)
                {
                    return builder.ToString();
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "下载字幕失败：{Url}", candidate.Url);
            }
        }

        return null;
    }

    /// <summary>
    /// 自检开关：LocalState 下放一个 adskip-test.txt，就把整段视频当成广告片段，用来验证跳过链路.
    /// </summary>
    private static bool IsWholeVideoAdTestEnabled()
        => TestFlagFileExists("adskip-test.txt");

    /// <summary>
    /// 自检开关：LocalState 下放 adskip-manual.txt，就强制走手动模式（只弹提示不自动跳），
    /// 用来验证药丸提示与点击跳转.
    /// </summary>
    private static bool IsManualAdSkipTestEnabled()
        => TestFlagFileExists("adskip-manual.txt");

    /// <summary>
    /// 投放测试开关用的文件是否存在于应用数据目录。
    /// <para>
    /// 路径只解析一次并缓存：<c>ApplicationData.LocalFolder</c> 是 WinRT 调用，
    /// 包处于「正在注册/服务被占」的状态时会卡住（2026-11-24 18:12 实测整窗未响应，
    /// UI 线程停在 <c>ApplicationData.get_LocalFolder()</c> 里，mpv 还在正常播）。
    /// 这个函数原来在每次播放位置变化时都被调用，等于一秒几十次 WinRT 往返。
    /// </para>
    /// </summary>
    /// <param name="fileName">数据目录下的文件名.</param>
    /// <returns>文件存在则为 true；路径解析失败一律 false.</returns>
    private static bool TestFlagFileExists(string fileName)
    {
        var root = _localFolderPath.Value;
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        try
        {
            return System.IO.File.Exists(System.IO.Path.Combine(root, fileName));
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolveLocalFolderPath()
    {
        try
        {
            return Windows.Storage.ApplicationData.Current.LocalFolder.Path;
        }
        catch
        {
            try
            {
                return Microsoft.Windows.Storage.ApplicationData.GetDefault().LocalFolder.Path;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// 重新读一遍三个自检开关（整段广告 / 手动 / 强制自动）。每换一个视频调一次，不放在播放位置回调里.
    /// </summary>
    private void RefreshAdSkipTestFlags()
    {
        _wholeVideoAdTest = TestFlagFileExists("adskip-test.txt");
        _manualAdSkipTest = TestFlagFileExists("adskip-manual.txt");
        _forceAutoSkipTest = TestFlagFileExists("adskip-auto.txt");
    }

    /// <summary>
    /// 自检：把 adskip-ai-test.txt 的内容当作字幕，验证 AI 识别链路.
    /// </summary>
    private string? ReadAiTestSubtitle()
    {
        try
        {
            var path = System.IO.Path.Combine(
                Microsoft.Windows.Storage.ApplicationData.GetDefault().LocalFolder.Path,
                "adskip-ai-test.txt");
            if (!System.IO.File.Exists(path))
            {
                return null;
            }

            var text = System.IO.File.ReadAllText(path);
            logger.LogInformation("AI 自检字幕已加载：{Length} 字", text.Length);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    private void CheckSponsorBlock()
    {
        if (Player is null || Player.Duration <= 0)
        {
            HideSkipPrompt();
            return;
        }

        // 位置回调一秒来几十次，位置没动够就不重复算：这一段原来每次都要读
        // 三个自检文件 + 一条本地设置（全是 WinRT），是这次整窗卡死的源头.
        var checkPosition = Player.Position;
        if (Math.Abs(checkPosition - _lastSponsorCheckPosition) < 0.25)
        {
            return;
        }

        _lastSponsorCheckPosition = checkPosition;

        // 直播没有「广告片段」这回事，跳过提示只对点播生效.
        if (IsLive)
        {
            HideSkipPrompt();
            return;
        }

        // 整段当广告的自检模式：只看播放位置，不看片段表.
        if (_wholeVideoAdTest)
        {
            if (Player.Position < Player.Duration - 3)
            {
                var testSegment = new SponsorSegment
                {
                    Start = 0,
                    End = Player.Duration - 1,
                    Category = "test",
                    Source = "test",
                };
                ShowSkipPrompt(testSegment);
                UpdateSkipPromptCountdown(testSegment, Player.Position);
            }
            else
            {
                HideSkipPrompt();
            }

            return;
        }

        if (_sponsorSegments.Count == 0)
        {
            HideSkipPrompt();
            return;
        }

        var position = Player.Position;
        var current = _sponsorSegments.FirstOrDefault(p => position >= p.Start && position < p.End - 0.3);
        if (current is null)
        {
            RestoreSponsoredMute();
            HideSkipPrompt();
            return;
        }

        // 手动/自动模式只在真的进到片段里时才读一次设置：这条也是 WinRT 调用，不值得每秒读.
        var manual = (SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockManualMode, false) || _manualAdSkipTest) && !_forceAutoSkipTest;

        if (!manual)
        {
            logger.LogDebug("进入待跳过区间：{Category} {Start:F1}-{End:F1}s，当前 {Position:F1}s，时长 {Duration:F1}s", current.CategoryName, current.Start, current.End, position, Player.Duration);
        }

        // mute 类片段：不跳，只在区间内把音量压掉（SponsorBlock 的 actionType=mute）.
        if (string.Equals(current.ActionType, "mute", StringComparison.OrdinalIgnoreCase))
        {
            MuteForSponsoredSegment();
            HideSkipPrompt();
            PushAdSkipLog($"静音段 {FormatSkipStamp(current.Start)}→{FormatSkipStamp(current.End)}，已压低音量");
            return;
        }

        RestoreSponsoredMute();

        if (manual)
        {
            // 手动模式：只弹提示，等用户点跳过.
            ShowSkipPrompt(current);
            UpdateSkipPromptCountdown(current, position);
            return;
        }

        // 目标夹到片尾前 0.3 秒：有些片段的结束时间正好是视频时长，直接拿去跳会被拒.
        var target = Math.Min(current.End, Math.Max(0, Player.Duration - 0.3));

        // 同一个目标 3 秒内只尝试一次：跳转没生效（例如缓冲中）时允许重试，
        // 否则一旦第一次 seek 被吞掉，这段就永远跳不过去.
        var isSameTarget = Math.Abs(_lastSponsorSkipPosition - target) <= 0.5;
        if (isSameTarget && DateTime.Now - _lastSponsorSkipTime < TimeSpan.FromSeconds(3))
        {
            return;
        }

        _lastSponsorSkipPosition = target;
        _lastSponsorSkipTime = DateTime.Now;
        HideSkipPrompt();
        var skipMethod = current.Source switch
        {
            "ai" => "AI 识别",
            "cloud" => "云端广告库",
            "test" => "自检",
            _ => "空降助手",
        };
        PushAdSkipLog($"自动跳过（{skipMethod}）{FormatSkipStamp(current.Start)}→{FormatSkipStamp(current.End)}（{current.Duration:F0}s）");
        logger.LogInformation(
            "自动跳过{Category}：{Start:F1}s -> {End:F1}s（目标 {Target:F1}s，跳过 {Duration:F1}s）",
            current.CategoryName,
            current.Start,
            current.End,
            target,
            current.Duration);
        _ = ChangePositionAsync(target);

        // 跳完要回看一次：seek 失败（或者引擎压根不支持）时，界面上的表现只是「一直卡在广告里」，
        // 日志里却只留下一句「已跳转到」，查起来毫无抓手。这里隔半秒确认位置真的动了，没动就记一条警告.
        _ = VerifySponsorSkipAsync(target, current);
    }

    private async Task VerifySponsorSkipAsync(double target, SponsorSegment segment)
    {
        try
        {
            await Task.Delay(500);
            if (Player is null)
            {
                return;
            }

            var position = Player.Position;
            var moved = position >= segment.End - 1 || Math.Abs(position - target) <= 3;
            if (!moved)
            {
                logger.LogWarning(
                    "自动跳过未生效：目标 {Target:F1}s，半秒后位置仍是 {Position:F1}s（引擎 {Engine}，片段 {Start:F1}-{End:F1}s）",
                    target,
                    position,
                    UseWebEngine ? "web" : "mpv",
                    segment.Start,
                    segment.End);
                PushAdSkipLog($"跳过没生效（当前 {FormatSkipStamp(position)}），正在重试");
                return;
            }

            logger.LogInformation("自动跳过已生效：{Target:F1}s（当前 {Position:F1}s）", target, position);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "跳过校验出错");
        }
    }

    private void MuteForSponsoredSegment()
    {
        // 状态的进出全交给 SponsorMuteState：它记得「这次是不是真的从有声变静音」，
        // 重复 tick 不会覆盖原音量，换集复位也不会漏（见 InitializeCoreAsync 的收尾）.
        if (!_sponsorMute.Mute(Player?.Volume ?? SponsorMuteState.DefaultVolume))
        {
            return;
        }

        logger.LogInformation("片段要求静音：音量 {Volume} -> 0", _sponsorMute.BackupVolume);
        _ = ApplyVolumeAsync(0);
    }

    private void RestoreSponsoredMute()
    {
        if (!_sponsorMute.TryRestore(out var volume))
        {
            return;
        }

        logger.LogInformation("静音片段结束，恢复音量 {Volume}", volume);
        _ = ApplyVolumeAsync(volume);
    }

    private void ShowSkipPrompt(SponsorSegment segment)
    {
        SkipPromptSegment = segment;
        IsSkipPromptVisible = true;
    }

    /// <summary>
    /// 弹幕时间戳给出的跳转候选（出现时间 → 目标时间）.
    /// </summary>
    private readonly List<(double Appear, double Target)> _jumpCandidates = [];

    /// <summary>
    /// 已经提示过的候选（按出现时间记）.
    /// </summary>
    private readonly HashSet<double> _jumpConsumed = [];

    /// <summary>
    /// 「弹幕跳伞」开关的进视频快照：位置回调里不再每 tick 读一次本地设置.
    /// </summary>
    /// <remarks>
    /// <see cref="SettingsToolkit.ReadLocalSetting{T}"/> 是「服务定位器 + WinRT 本地设置容器」
    /// （Toolkits/SettingsToolkit.cs:22 → GlobalDependencies.Kernel.GetRequiredService），中间没有缓存层。
    /// 位置回调每秒 20~60 次（NET11_HOTSPOTS.md P0-1 的实测口径），旧实现在这里就是每 tick 跨一次容器边界，
    /// 和已经修掉的 PlayNextWithoutTip / AutoPlayNext 是同一类问题（修法见 Methods.cs 的 RefreshTickPathCache）。
    /// 这个开关只有 <see cref="CheckDanmakuJump"/> 用，提示窗口本身也只有 6 秒，所以每个视频读一次就够；
    /// 改了设置从下一部视频（或重载弹幕）生效.
    /// </remarks>
    private bool _isDanmakuJumpEnabled = true;
    private bool _isDanmakuJumpAutoSkip;
    private double _danmakuJumpMinDeltaSeconds = 3d;
    private double _danmakuJumpPromptDurationSeconds = 12d;

    private bool _isJumpPrompt;

    /// <summary>
    /// 上次同步给窗口的置顶状态：窗口 z-order 只在真正变化时才动，
    /// 否则每次顶栏显隐都去 SetWindowPos 一次，和 mpv 子窗口的合成互相打扰.
    /// </summary>
    private bool? _lastTopMostSynced;
    private double _jumpShownAt = double.NaN;
    private double _jumpTargetSeconds = double.NaN;

    private void HideSkipPrompt()
    {
        // 跳伞提示由 CheckDanmakuJump 自己决定什么时候收，广告片段这边不要顺手关掉它.
        if (_isJumpPrompt)
        {
            return;
        }

        if (IsSkipPromptVisible)
        {
            IsSkipPromptVisible = false;
        }

        SkipPromptSegment = default;
        SkipPromptText = "跳过广告片段";
    }

    /// <summary>
    /// 收起跳伞提示（只有它自己用）.
    /// </summary>
    private void HideJumpPrompt()
    {
        _isJumpPrompt = false;
        _jumpShownAt = double.NaN;
        _jumpTargetSeconds = double.NaN;
        if (IsSkipPromptVisible)
        {
            IsSkipPromptVisible = false;
        }

        SkipPromptText = "跳过广告片段";
    }

    /// <summary>
    /// 从弹幕里挑出「跳伞/跳至/时间戳」候选，只留目标在视频范围内、且目标比出现时间靠后的.
    /// </summary>
    /// <param name="danmakus">这一集的全部弹幕.</param>
    private void BuildJumpCandidates(IEnumerable<DanmakuInformation> danmakus)
    {
        _jumpCandidates.Clear();
        _jumpConsumed.Clear();
        // 开关快照：每个视频（以及每次重载弹幕）读一次，位置回调里就不再碰本地设置.
        _isDanmakuJumpEnabled = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuJumpEnabled, true);
        _isDanmakuJumpAutoSkip = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuJumpAutoSkip, false);
        var allowBare = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuJumpAllowBareTimestamp, true);
        _danmakuJumpMinDeltaSeconds = Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuJumpMinDeltaSeconds, 3d), 1d, 300d);
        _danmakuJumpPromptDurationSeconds = Math.Clamp(SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuJumpPromptDurationSeconds, 12d), 3d, 30d);

        if (!_isDanmakuJumpEnabled || danmakus is null)
        {
            return;
        }

        var duration = Player?.Duration ?? 0;
        foreach (var item in danmakus)
        {
            if (!Services.DanmakuJumpDetector.TryParse(item.Content, allowBare, out var target))
            {
                continue;
            }

            if (target <= item.StartPosition + _danmakuJumpMinDeltaSeconds)
            {
                continue;
            }

            if (duration > 0 && target > duration)
            {
                continue;
            }

            _jumpCandidates.Add((item.StartPosition, target));
        }

        // 自检钩子：LocalState/danmaku-jump-test.txt 每行「出现秒,目标秒」，用来在没有跳伞弹幕的视频上验证提示.
        AppendJumpTestCandidates();

        _jumpCandidates.Sort((a, b) => a.Appear.CompareTo(b.Appear));
        if (_jumpCandidates.Count > 0)
        {
            logger.LogInformation("弹幕跳伞候选：{Count} 条", _jumpCandidates.Count);
        }
    }

    /// <summary>
    /// 自检：LocalState/danmaku-jump-test.txt 里每行「出现秒,目标秒」追加成跳转候选.
    /// </summary>
    private void AppendJumpTestCandidates()
    {
        try
        {
            var path = System.IO.Path.Combine(
                Microsoft.Windows.Storage.ApplicationData.GetDefault().LocalFolder.Path,
                "danmaku-jump-test.txt");
            if (!System.IO.File.Exists(path))
            {
                return;
            }

            foreach (var line in System.IO.File.ReadAllLines(path))
            {
                var parts = line.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2
                    || !double.TryParse(parts[0], out var appear)
                    || !double.TryParse(parts[1], out var target)
                    || target <= appear)
                {
                    continue;
                }

                _jumpCandidates.Add((appear, target));
            }

            logger.LogInformation("跳伞自检候选加载：{Count} 条", _jumpCandidates.Count);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "跳伞自检候选读取失败");
        }
    }

    /// <summary>
    /// 播放位置每变一次就看看有没有刚到点的跳伞弹幕.
    /// </summary>
    private void CheckDanmakuJump()
    {
        if (Player is null || Player.Duration <= 0 || IsLive)
        {
            if (_isJumpPrompt)
            {
                HideJumpPrompt();
            }

            return;
        }

        // 两个条件都是纯字段读取：开关来自进视频时的快照，候选数来自 BuildJumpCandidates.
        // 原来这里先调 SettingsToolkit.ReadLocalSetting（服务定位器 + WinRT），所以「没有跳伞弹幕的视频」
        // 也要每个 tick 付一次跨容器边界的代价.
        if (!_isDanmakuJumpEnabled || _jumpCandidates.Count == 0)
        {
            if (_isJumpPrompt)
            {
                HideJumpPrompt();
            }

            return;
        }

        var position = Player.Position;

        // 已经在提示中：够时间没点、或者已经跳过去了，就收起.
        if (_isJumpPrompt)
        {
            if (position > _jumpShownAt + _danmakuJumpPromptDurationSeconds || Math.Abs(position - _jumpTargetSeconds) < 1.5)
            {
                HideJumpPrompt();
            }

            return;
        }

        // 广告片段的提示优先，别抢它的位置.
        if (IsSkipPromptVisible)
        {
            return;
        }

        foreach (var (appear, target) in _jumpCandidates)
        {
            if (position < appear || position > appear + 6)
            {
                continue;
            }

            if (_jumpConsumed.Contains(appear) || target <= position + _danmakuJumpMinDeltaSeconds)
            {
                continue;
            }

            _jumpConsumed.Add(appear);
            if (_isDanmakuJumpAutoSkip)
            {
                PushAdSkipLog($"自动按弹幕跳伞跳到 {FormatSkipStamp(target)}");
                logger.LogInformation("弹幕跳伞自动跳过：出现 {Appear:F0}s，目标 {Target:F0}s", appear, target);
                _ = ChangePositionAsync(target);
                return;
            }

            _isJumpPrompt = true;
            _jumpShownAt = appear;
            _jumpTargetSeconds = target;
            SkipPromptSegment = default;
            SkipPromptText = $"跳至 {FormatSkipStamp(target)}";
            IsSkipPromptVisible = true;
            logger.LogInformation("弹幕跳伞提示：出现 {Appear:F0}s，目标 {Target:F0}s", appear, target);
            return;
        }
    }

    /// <summary>
    /// 手动模式下跳过当前提示的片段.
    /// </summary>
    [RelayCommand]
    private async Task SkipPromptSegmentAsync()
    {
        if (SkipPromptSegment is null && _isJumpPrompt && !double.IsNaN(_jumpTargetSeconds))
        {
            var jumpTarget = _jumpTargetSeconds;
            HideJumpPrompt();
            PushAdSkipLog($"按弹幕跳伞跳到 {FormatSkipStamp(jumpTarget)}");
            logger.LogInformation("按弹幕跳伞跳到 {Target:F1}s", jumpTarget);
            await ChangePositionAsync(jumpTarget);
            return;
        }

        if (SkipPromptSegment is null)
        {
            return;
        }

        var segment = SkipPromptSegment;
        var end = segment.End;
        _lastSponsorSkipPosition = end;
        HideSkipPrompt();
        PushAdSkipLog($"手动跳过 {FormatSkipStamp(segment.Start)}→{FormatSkipStamp(segment.End)}（{segment.Duration:F0}s）");
        logger.LogInformation(
            "手动跳过{Category}：{Start:F1}s -> {End:F1}s（跳过 {Duration:F1}s）",
            segment.CategoryName,
            segment.Start,
            segment.End,
            segment.Duration);
        await ChangePositionAsync(end);
    }
    /// <summary>
    /// 自检：LocalState/adskip-range.txt 每行写成 "开始,结束"（秒），直接当片段表用，
    /// 用来复现「片段结束时间正好等于视频时长」这类边界情况.
    /// </summary>
    private List<SponsorSegment> ReadSegmentRangeTest()
    {
        var result = new List<SponsorSegment>();
        try
        {
            var path = System.IO.Path.Combine(
                Microsoft.Windows.Storage.ApplicationData.GetDefault().LocalFolder.Path,
                "adskip-range.txt");
            if (!System.IO.File.Exists(path))
            {
                return result;
            }

            foreach (var line in System.IO.File.ReadAllLines(path))
            {
                var parts = line.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2 ||
                    !double.TryParse(parts[0], out var start) ||
                    !double.TryParse(parts[1], out var end) ||
                    end <= start)
                {
                    continue;
                }

                result.Add(new SponsorSegment
                {
                    Start = start,
                    End = end,
                    Category = "sponsor",
                    Source = "test",
                });
            }

            logger.LogInformation("区间自检：载入 {Count} 段（{Ranges}）", result.Count, string.Join(" / ", result.Select(p => $"{p.Start:F0}-{p.End:F0}")));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "读取区间自检文件失败");
        }

        return result;
    }
    /// <summary>
    /// 自检：LocalState/adskip-auto.txt 存在时强制走自动跳过（覆盖设置里的手动模式）.
    /// </summary>
    private static bool IsForceAutoSkipTestEnabled()
        => TestFlagFileExists("adskip-auto.txt");
}


























