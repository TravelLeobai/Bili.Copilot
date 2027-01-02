// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Events;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 弹幕计算专属单生产者线程：独占持有 <see cref="NativeDanmakuEngine"/>（Rust 侧 <c>&amp;mut BiliDanmakuEngine</c>），
/// 在后台线程串行执行 <c>Clear</c> / <c>SetConfig</c> / <c>LoadBatch</c> / <c>RebuildTracks</c> / <c>Seek</c> / <c>PublishRenderFrame</c>，
/// 并通过无等待三缓冲把最新不可撕裂的完整渲染帧与布局快照交给 240Hz 渲染线程消费。
/// </summary>
internal sealed class DanmakuFrameProducer : IDisposable
{
    private const long NoPendingFrame = -1;
    private const uint SeekJumpThresholdMs = 2000;

    private readonly NativeDanmakuEngine _engine;
    private readonly CriticalEventChannel<ProducerCommand> _commands;
    private readonly AutoResetEvent _wake = new(initialState: false);
    private readonly CancellationTokenSource _stopCts = new();
    private readonly Thread _worker;

    private long _pendingFrameMs = NoPendingFrame;
    private long _lastPublishedPosMs;
    private int _itemCount;
    private int _disposed;
    private ulong _layoutEpochHint;

    private sealed class ProducerCommand
    {
        public required Action<NativeDanmakuEngine, DanmakuFrameProducer> Execute { get; init; }

        public ManualResetEventSlim? Completed { get; init; }
    }

    private DanmakuFrameProducer(NativeDanmakuEngine engine)
    {
        _engine = engine;
        _commands = EventChannelPolicies.CreateCritical<ProducerCommand>(
            capacity: 64,
            singleReader: true,
            singleWriter: false);
        _worker = new Thread(RunLoop)
        {
            IsBackground = true,
            Name = "BiliDanmakuProducer",
        };
        _worker.Start();
    }

    /// <summary>
    /// 若原生引擎可用且成功取走完整渲染帧三缓冲消费端，则启动独立跨线程生产流水线。
    /// 旧版 DLL 缺少渲染帧三缓冲导出时返回 <see langword="null"/>，调用方回退到原同步路径。
    /// </summary>
    internal static bool TryCreate(
        NativeDanmakuEngine engine,
        out DanmakuFrameProducer? producer,
        out NativeDanmakuEngine.DanmakuFrameReader? frameReader,
        out NativeDanmakuEngine.DanmakuLayoutReader? layoutReader)
    {
        producer = null;
        frameReader = null;
        layoutReader = null;

        if (!engine.IsNativeActive)
        {
            return false;
        }

        frameReader = engine.TakeFrameReader();
        if (frameReader is null)
        {
            return false;
        }

        layoutReader = engine.TakeLayoutReader();
        producer = new DanmakuFrameProducer(engine);
        return true;
    }

    /// <summary>Gets 最近一次已知的原生引擎弹幕条数（无锁原子读取）。</summary>
    internal int ItemCount => Volatile.Read(ref _itemCount);

    /// <summary>Gets 生产者是否处于活动状态。</summary>
    internal bool IsActive => Volatile.Read(ref _disposed) == 0 && _engine.IsNativeActive;

    /// <summary>Gets 生产者当前预期已发布的最新布局代次下界（供批次切换过滤旧帧）。</summary>
    internal ulong LayoutEpochHint => Volatile.Read(ref _layoutEpochHint);

    /// <summary>
    /// 由 240Hz 渲染线程无锁投递目标播放时间戳：若生产线程正忙于重建轨道，
    /// 中间过时时间戳会自动合并为最新一帧（零分配、零锁、零队列积压）。
    /// </summary>
    internal void RequestFrame(uint posMs)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Volatile.Write(ref _pendingFrameMs, posMs);
        _wake.Set();
    }

    /// <summary>投递清空命令（关键通道，绝不丢弃）。</summary>
    internal void EnqueueClear()
    {
        EnqueueCritical((eng, self) =>
        {
            eng.Clear();
            Volatile.Write(ref self._itemCount, 0);
            Volatile.Write(ref self._lastPublishedPosMs, 0);
            _ = Interlocked.Increment(ref self._layoutEpochHint);
            _ = eng.PublishRenderFrame(0);
        });
    }

    /// <summary>投递配置更新并按需重建轨道（关键通道，绝不丢弃）。</summary>
    internal void EnqueueSetConfig(DanmakuEngineConfig config, uint currentPosMs)
    {
        EnqueueCritical((eng, self) =>
        {
            eng.SetConfig(config);
            if (eng.ItemCount > 0)
            {
                _ = eng.RebuildTracks(currentPosMs);
                _ = Interlocked.Increment(ref self._layoutEpochHint);
            }

            _ = eng.PublishRenderFrame(currentPosMs);
        });
    }

    /// <summary>
    /// 投递批次加载、高级参数注入、轨道重建与首帧发布。
    /// 调用方在返回时可确保本次批次对应的最低布局代次已推进，旧批次帧不会错配新 <c>_nativeItems</c>。
    /// </summary>
    /// <returns>本批次重建完成后的最低预期布局代次。</returns>
    internal ulong EnqueueLoadBatchAndWait(
        DanmakuNativeInput[] inputs,
        int inputCount,
        uint[]? advIndices,
        AdvancedDanmakuParams[]? advParams,
        uint seekMs)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return LayoutEpochHint;
        }

        using var done = new ManualResetEventSlim(initialState: false);
        ulong resultingEpoch = LayoutEpochHint;
        var accepted = _commands.TryWriteStrict(new ProducerCommand
        {
            Completed = done,
            Execute = (eng, self) =>
            {
                _ = eng.LoadBatch(inputs.AsSpan(0, inputCount), mergeDuplicates: false);
                if (advIndices is { Length: > 0 } && advParams is { Length: > 0 })
                {
                    _ = eng.SetAdvancedParams(advIndices, advParams);
                }

                _ = eng.RebuildTracks(seekMs);
                Volatile.Write(ref self._itemCount, eng.ItemCount);
                Volatile.Write(ref self._lastPublishedPosMs, seekMs);
                resultingEpoch = Interlocked.Increment(ref self._layoutEpochHint);
                _ = eng.PublishRenderFrame(seekMs);
            },
        });

        try
        {
            if (!accepted)
            {
                EnqueueAndWaitSlow(
                    (eng, self) =>
                    {
                        _ = eng.LoadBatch(inputs.AsSpan(0, inputCount), mergeDuplicates: false);
                        if (advIndices is { Length: > 0 } && advParams is { Length: > 0 })
                        {
                            _ = eng.SetAdvancedParams(advIndices, advParams);
                        }

                        _ = eng.RebuildTracks(seekMs);
                        Volatile.Write(ref self._itemCount, eng.ItemCount);
                        Volatile.Write(ref self._lastPublishedPosMs, seekMs);
                        resultingEpoch = Interlocked.Increment(ref self._layoutEpochHint);
                        _ = eng.PublishRenderFrame(seekMs);
                    },
                    done);
            }
            else
            {
                _wake.Set();
                done.Wait(_stopCts.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        return resultingEpoch;
    }

    private void EnqueueCritical(Action<NativeDanmakuEngine, DanmakuFrameProducer> execute)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var cmd = new ProducerCommand { Execute = execute };
        if (_commands.TryWriteStrict(cmd))
        {
            _wake.Set();
            return;
        }

        // 极端背压下阻塞投递，绝不丢弃 Clear / SetConfig 等关键命令.
        try
        {
            _commands.WriteAsync(cmd, _stopCts.Token).AsTask().GetAwaiter().GetResult();
            _wake.Set();
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void EnqueueAndWaitSlow(Action<NativeDanmakuEngine, DanmakuFrameProducer> execute, ManualResetEventSlim done)
    {
        _commands.WriteAsync(new ProducerCommand { Execute = execute, Completed = done }, _stopCts.Token)
            .AsTask()
            .GetAwaiter()
            .GetResult();
        _wake.Set();
        done.Wait(_stopCts.Token);
    }

    private void RunLoop()
    {
        var reader = _commands.Reader;
        var token = _stopCts.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                var didWork = false;

                // 优先排空所有关键命令（Clear / SetConfig / LoadBatch），保证后续帧基于最新状态生成.
                while (reader.TryRead(out var cmd))
                {
                    didWork = true;
                    try
                    {
                        cmd.Execute(_engine, this);
                    }
                    catch (Exception ex)
                    {
                        Serilog.Log.Warning(ex, "DANMAKU | producer-command-error");
                    }
                    finally
                    {
                        cmd.Completed?.Set();
                    }
                }

                // 合并读取最新请求的播放时间戳，生成完整渲染帧并原子发布到三缓冲.
                var rawPos = Interlocked.Exchange(ref _pendingFrameMs, NoPendingFrame);
                if (rawPos >= 0)
                {
                    didWork = true;
                    var posMs = (uint)rawPos;
                    try
                    {
                        if (Volatile.Read(ref _itemCount) > 0)
                        {
                            var lastPos = (uint)Volatile.Read(ref _lastPublishedPosMs);
                            if (posMs < lastPos || posMs - lastPos > SeekJumpThresholdMs)
                            {
                                _ = _engine.Seek(posMs);
                                _ = Interlocked.Increment(ref _layoutEpochHint);
                            }

                            Volatile.Write(ref _lastPublishedPosMs, posMs);
                            _ = _engine.PublishRenderFrame(posMs);
                        }
                    }
                    catch (Exception ex)
                    {
                        Serilog.Log.Warning(ex, "DANMAKU | producer-frame-error posMs={PosMs}", posMs);
                    }
                }

                if (!didWork)
                {
                    _wake.WaitOne(20);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            // 释放任何等待中的命令防止销毁时死锁.
            while (reader.TryRead(out var leftover))
            {
                leftover.Completed?.Set();
            }

            // 在唯一的拥有者线程释放引擎，杜绝跨线程与 Rust &mut 冲突；
            // 渲染线程持有的 FrameReader/LayoutReader 由 Arc 独立保活，释放顺序无关.
            _engine.Dispose();
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _commands.Complete();
        try
        {
            _stopCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _wake.Set();
        if (Thread.CurrentThread != _worker && _worker.IsAlive)
        {
            _worker.Join(TimeSpan.FromSeconds(2));
        }

        _stopCts.Dispose();
        _wake.Dispose();
    }
}
