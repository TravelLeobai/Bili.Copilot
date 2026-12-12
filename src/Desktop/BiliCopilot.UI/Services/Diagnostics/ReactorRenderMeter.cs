// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using Microsoft.Extensions.Logging;

namespace BiliCopilot.UI.Services.Diagnostics;

/// <summary>
/// Reactor 渲染计量（t104）：把包里已有的诊断面（<c>Microsoft-UI-Reactor</c> EventSource）接到应用日志，
/// 每秒聚合一行 <c>REACTOR | renders=… elements=… top=…</c>.
/// <para>
/// 为什么不自己写计数器：Reactor 每次组件渲染都会走
/// <c>RootRenderDiagnostics.TraceRendered → ComponentRenderControls.TraceRootRendered →
/// ReactorEventSource.Log.ComponentRendered</c>（event id 40，Verbose，keywords = Render|RenderDetail = 16386），
/// reconcile 收尾另有 event id 2（diffed / skipped / created / modified）。这些都是**包内已有的诊断面**，
/// 应用侧挂一个进程内 <see cref="EventListener"/> 就能拿到，不必改包、也不必在每个组件里插桩.
/// </para>
/// <para>
/// 开销：没有监听者时 <c>ComponentRenderTrace.IsEnabled</c> 只是 EventSource 的 enabled-field 读一次
/// （包内注释原话：disabled cost is one call that reads a bool and returns）。所以本类**只在
/// <c>BILICOPILOT_REACTOR_METER=1</c>（或 DEBUG 构建）时才被构造**；Release 未开开关时连
/// <see cref="EventListener"/> 都不存在，框架那条判断短路，进程内零计数成本。
/// 聚合只做 <see cref="Interlocked"/> 计数与 <see cref="ConcurrentDictionary{TKey,TValue}"/> 取值，
/// 字符串只在每秒 flush 时拼一次 —— 插桩自身开销实测见 docs/perf/reactor-render-budget.md.
/// </para>
/// </summary>
internal sealed class ReactorRenderMeter : EventListener
{
    /// <summary>开关环境变量：1 开启（DEBUG 构建默认也开）.</summary>
    internal const string EnvName = "BILICOPILOT_REACTOR_METER";

    /// <summary>Reactor 组件渲染事件（<c>ReactorEventSource.ComponentRendered</c>）.</summary>
    private const int RenderedEventId = 40;

    /// <summary>Reactor reconcile 收尾事件（带 created / modified 元素数）.</summary>
    private const int ReconcileStopEventId = 2;

    /// <summary>Render | RenderDetail.</summary>
    private const long RenderKeywords = 16386L;

    /// <summary>Reconcile.</summary>
    private const long ReconcileKeyword = 1L;

    private const string EventSourceName = "Microsoft-UI-Reactor";

    private static readonly string[] CreatedPayloadNames = ["uiElementsCreated", "elementsCreated", "created"];
    private static readonly string[] ModifiedPayloadNames = ["uiElementsModified", "elementsModified", "modified"];

    private readonly ILogger _logger;

    /// <summary>按 componentName 累计：renders 与 elapsedMicroseconds 都走 Interlocked，flush 时清零.</summary>
    private readonly ConcurrentDictionary<string, RenderCounter> _counters = new(StringComparer.Ordinal);

    private int _elementsCreated;
    private int _elementsModified;
    private Timer? _timer;
    private bool _enabled;

    private ReactorRenderMeter(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// 按开关装配计量器：<c>BILICOPILOT_REACTOR_METER=1</c>，或 DEBUG 构建且未被显式关掉.
    /// </summary>
    /// <param name="logger">应用日志.</param>
    /// <returns>计量器；未开启时返回 null（Release 常态）.</returns>
    internal static ReactorRenderMeter? RunIfRequested(ILogger logger)
    {
        var flag = Environment.GetEnvironmentVariable(EnvName);
        var enabled = string.Equals(flag, "1", StringComparison.Ordinal)
            || string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase);
#if DEBUG
        // DEBUG 构建默认开；显式设 0/false 可关掉，便于「开/关」对照测插桩自身开销.
        if (string.Equals(flag, "0", StringComparison.Ordinal) || string.Equals(flag, "false", StringComparison.OrdinalIgnoreCase))
        {
            enabled = false;
        }
        else if (string.IsNullOrEmpty(flag))
        {
            enabled = true;
        }
#endif
        if (!enabled)
        {
            return null;
        }

        try
        {
            var meter = new ReactorRenderMeter(logger) { _enabled = true };
            meter._timer = new Timer(
                static state => ((ReactorRenderMeter)state!).Flush(),
                meter,
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(1));
            logger.LogInformation("Reactor 渲染计量已启用（{Env}=1）：每秒一行 REACTOR | renders=… elements=… top=…", EnvName);
            return meter;
        }
        catch (Exception ex)
        {
            // 计量失败绝不能影响渲染主链路.
            logger.LogWarning(ex, "Reactor 渲染计量启用失败（忽略，继续运行）");
            return null;
        }
    }

    /// <inheritdoc/>
    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (!_enabled || !string.Equals(eventSource.Name, EventSourceName, StringComparison.Ordinal))
        {
            return;
        }

        // Verbose 才拿得到 event 40；keywords 同时开 Reconcile，用来取「元素改动数」。
        EnableEvents(eventSource, EventLevel.Verbose, (EventKeywords)(RenderKeywords | ReconcileKeyword));
    }

    /// <inheritdoc/>
    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (!_enabled)
        {
            return;
        }

        if (e.EventId == RenderedEventId)
        {
            NoteRendered(e);
        }
        else if (e.EventId == ReconcileStopEventId)
        {
            Interlocked.Add(ref _elementsCreated, ReadIntPayload(e, CreatedPayloadNames));
            Interlocked.Add(ref _elementsModified, ReadIntPayload(e, ModifiedPayloadNames));
        }
    }

    private void NoteRendered(EventWrittenEventArgs e)
    {
        // 负载：(componentName, componentId, reason, elapsedMicroseconds)
        var name = "?";
        if (e.Payload is { Count: > 0 } payload && payload[0] is string text && text.Length > 0)
        {
            name = text;
        }

        var counter = _counters.GetOrAdd(name, static _ => new RenderCounter());
        Interlocked.Increment(ref counter.Renders);
        if (e.Payload is { Count: > 3 } && e.Payload[3] is long elapsedUs)
        {
            Interlocked.Add(ref counter.ElapsedMicroseconds, elapsedUs);
        }
    }

    private static int ReadIntPayload(EventWrittenEventArgs e, string[] wanted)
    {
        if (e.Payload is null || e.PayloadNames is null)
        {
            return 0;
        }

        foreach (var candidate in wanted)
        {
            for (var i = 0; i < e.PayloadNames.Count && i < e.Payload.Count; i++)
            {
                if (!string.Equals(e.PayloadNames[i], candidate, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return e.Payload[i] switch
                {
                    int value => value,
                    long longValue => (int)longValue,
                    _ => 0,
                };
            }
        }

        return 0;
    }

    /// <summary>
    /// 每秒把上一窗口的计数打成一行并清零. 字符串只在这里拼（渲染路径上一个都不拼）.
    /// </summary>
    private void Flush()
    {
        try
        {
            var total = 0;
            List<(string Name, int Renders, long ElapsedUs)> snapshot = [];
            foreach (var pair in _counters)
            {
                var renders = Interlocked.Exchange(ref pair.Value.Renders, 0);
                var elapsedUs = Interlocked.Exchange(ref pair.Value.ElapsedMicroseconds, 0);
                if (renders <= 0 && elapsedUs == 0)
                {
                    continue;
                }

                total += renders;
                snapshot.Add((pair.Key, renders, elapsedUs));
            }

            var created = Interlocked.Exchange(ref _elementsCreated, 0);
            var modified = Interlocked.Exchange(ref _elementsModified, 0);

            // 这一秒没有任何渲染：不打空行，避免把日志冲淡.
            if (total == 0 && created == 0 && modified == 0)
            {
                return;
            }

            var top = string.Join(',', snapshot
                .OrderByDescending(p => p.Renders)
                .ThenBy(p => p.Name, StringComparer.Ordinal)
                .Take(5)
                .Select(p => $"{p.Name}:{p.Renders}"));

            // 行格式固定（验收脚本按这个 grep）：REACTOR | renders=<n> elements=<n> top=<A:12,B:8>
            _logger.LogInformation(
                "REACTOR | renders={Renders} elements={Elements} top={Top}",
                total,
                created + modified,
                top);

            // 明细（累计耗时）走 Trace：默认不落盘，需要时把级别调下来就能看，且不污染上面那行的格式.
            _logger.LogTrace(
                "REACTOR detail | elapsedMs={ElapsedMs:F1} created={Created} modified={Modified} components={Components}",
                snapshot.Sum(p => p.ElapsedUs) / 1000d,
                created,
                modified,
                snapshot.Count);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Reactor 渲染计量 flush 失败（忽略）");
        }
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        _enabled = false;
        _timer?.Dispose();
        _timer = null;
        base.Dispose();
    }

    private sealed class RenderCounter
    {
        public int Renders;
        public long ElapsedMicroseconds;
    }
}
