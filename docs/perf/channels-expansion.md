# `System.Threading.Channels` Expansion & Backpressure Policy Report

Date: 2027-01-01  
Branch: `master`  
Scope: `EventChannelPolicies`, `MpvEventPump`, 4 real production wirings, and `net11.0` stress verification.

## 1. Existing `System.Threading.Channels` Inventory (Pre-Change)

Recursive scan of all `*.cs` files under `src/`:

| File | Line | Capacity | FullMode | Drop Risk & Gap |
| --- | ---: | ---: | --- | --- |
| `src/Desktop/BiliCopilot.UI/ViewModels/Core/PlayerViewModel/PlayerViewModel.Live.cs` | 38 | 512 | `DropOldest` | Intentional drop for dense chat/gift items, **but** no dropped counter and default `AllowSynchronousContinuations = true` (could run continuation inline on WS thread). |

No other `Channel<T>`, `Channel.CreateBounded`, or `Channel.CreateUnbounded` usages existed anywhere in `src/`.

## 2. Five-Area Audit (Read-Only + Findings)

| Target Area | Current Mechanism | Finding & Backpressure Risk | Action Taken |
| --- | --- | --- | --- |
| **MPV high-frequency events** | `PlayerViewModel.Methods.cs:1381` (`async void OnPlayerPropertyChanged`) | Invoked directly from mpv event thread (~20–60 Hz `Position` + `CacheSpeed` ticks mixed with `PlaybackState` / `IsPlaybackInitialized` / `PlaybackRate` / `Duration`). No separation between lossy ticks and critical control events; no backpressure or drop accounting. | **Wired** via `MpvEventPump` (dual-lane: Critical `Wait` cap 256, Lossy `DropOldest` cap 64) + FIFO UI-thread dispatch. |
| **Danmaku background processing** | `DanmakuEmoteCatalog.cs:218` (`_ = Task.Run(() => DownloadAndDecodeAsync(url))`); `PlayerViewModel.Danmaku.cs:83,118` (bounded to segment count per video) | Emote image decoding spawned unbounded `Task.Run` per unique URL during dense emote bursts, risking ThreadPool/HTTP flooding. Segment fetch count is already finite (`ceil(duration / 6 min)`). | **Wired** `DanmakuEmoteCatalog.cs` to bounded `LossyEventChannel<string>` (cap 128, 4 workers, `onDropped` removes evicted URL from `InFlightDownloads`). |
| **AI batch analysis** | `AiAdAnalyzer.cs` (single HTTP request/video), `AiCommentFilterService.cs` (`MaxBatchSize = 15`, sequential loop), `AiVideoFilterService.cs` (`BatchSize = 5`, sequential loop) | Already sequentially batched per caller with `CancellationToken` and cache; no background fan-out queue or burst producer pressure. | **Roadmap** (no speculative rewrite). Add bounded `Critical` request queue only if multiple pages start firing concurrent AI requests against shared rate limits. |
| **Media prefetch scheduling** | `MediaPrefetchScheduler.cs:557` (`for (index += parallel) await Task.WhenAll(batch)`) | Wave-based batching causes head-of-line stalling: if 1 video in a batch of 2 stalls on DNS/HEAD/range fetch, the second worker waits idle instead of pulling the next priority candidate. | **Wired** via `EventChannelPolicies.CreateCritical<MediaPrefetchCandidate>` (cap = `wanted.Count`, `workerCount = min(parallel, wanted.Count)`). |
| **C# ↔ Rust batch task passing** | `RustKernelBridge.cs` (`LibraryImport` sync calls) & `src/Native/BiliCopilot.Native/src/*.rs` (`pub extern "C" fn`) | Native APIs are synchronous request/response or already slice-batched (`bili_danmaku_engine_load_batch`, `bili_danmaku_preprocess_batch`, `bili_live_parse_batch`). No cross-boundary persistent background queue exists. | **Roadmap**. Keep current sync slice-batch ABI; only introduce a managed `Channel` producer if background prefetch/danmaku work needs asynchronous native worker isolation. |

## 3. Critical vs Lossy Policy Matrix

Implemented in `src/Desktop/BiliCopilot.UI/Services/Events/EventChannelPolicies.cs` (zero WinRT dependency, `net11.0`-clean, `AllowSynchronousContinuations = false` on all channels so consumer continuations never hijack native/mpv/WS/UI producer threads):

| Lane | API | FullMode | Drop Policy | Metrics (exact, `Interlocked`) | Intended Workloads |
| --- | --- | --- | --- | --- | --- |
| **Critical** | `EventChannelPolicies.CreateCritical<T>` / `CriticalEventChannel<T>` | `BoundedChannelFullMode.Wait` | **Never silently drops.** `WriteAsync` awaits space (zero-alloc `TryWrite` fast path); `TryWriteStrict` returns `false` explicitly. | `Enqueued`, `Dropped` (always 0), `BackpressureWaits` | Playback control, `PlaybackState`, `Error`, `EOF`, `Seek`, `VoteResult`, `Duration`, `PlaybackRate`, planned prefetch candidates |
| **Lossy** | `EventChannelPolicies.CreateLossy<T>` / `LossyEventChannel<T>` | `BoundedChannelFullMode.DropOldest` | Bounds memory strictly to `capacity`, evicting oldest item via `Channel.CreateBounded(options, itemDropped)` callback. | `Enqueued`, `Dropped` (100% exact via `itemDropped` callback), `BackpressureWaits` (always 0) | High-frequency `Position` / `CacheSpeed` ticks, dense live danmaku/gift items, cosmetic emote downloads |

## 4. Production Wirings Added

1. **`src/Desktop/BiliCopilot.UI/Services/Events/EventChannelPolicies.cs`** (new)  
   Reusable zero-WinRT helper defining `EventLaneKind`, `EventChannelMetrics`, `CriticalEventChannel<T>`, `LossyEventChannel<T>`, and `EventChannelPolicies`.
2. **`src/Desktop/BiliCopilot.UI/Services/Mpv/MpvEventPump.cs`** (new)  
   Dual-lane pump separating `MpvCriticalEvent` (`Wait`, cap 256) from `MpvTelemetryEvent` (`DropOldest`, cap 64) with strict critical-first draining and single-reader-safe `WaitToReadAsync` slot reuse (never issues overlapping `WaitToReadAsync` calls on `SingleReader = true` channels).
3. **`src/Desktop/BiliCopilot.UI/Services/Media/MediaPrefetchScheduler.cs`** (modified)  
   Replaced wave-based `for (index += parallel) Task.WhenAll(batch)` with a bounded `CriticalEventChannel<MediaPrefetchCandidate>` drained by `workerCount = Math.Min(parallel, wanted.Count)` workers. Eliminates head-of-line wave stalling while guaranteeing 0 dropped planned candidates in priority order.
4. **`src/Desktop/BiliCopilot.UI/ViewModels/Core/PlayerViewModel/PlayerViewModel.Methods.cs`** (modified)  
   Wired `MpvEventPump` into `OnPlayerPropertyChanged`:
   - `Position` and `CacheSpeed` → Lossy `DropOldest` lane (cap 64, cached `PropertyChangedEventArgs` to avoid per-tick allocations).
   - `PlaybackState`, `IsPlaybackInitialized`, `PlaybackRate`, `Duration`, `Volume`, `IsFullScreen`, `IsCompactOverlay`, `Title`, and any other property → Critical `Wait` lane (cap 256, never dropped).
   - Consumer dispatches onto the UI `DispatcherQueue` in strict FIFO order and releases the pump after the synchronous portion up to the first `await` so slow I/O (e.g., `VerifyChaptersAsync`) cannot stall subsequent `PlaybackState`/`Position` events.
   - Lifecycle: retired and logged on `InitializeInternalAsync` (media switch) and `HandleWindowDestroyingAsync` (window close).
5. **`src/Desktop/BiliCopilot.UI/Services/Danmaku/DanmakuEmoteCatalog.cs`** (modified)  
   Replaced unbounded `_ = Task.Run(() => DownloadAndDecodeAsync(url))` with a bounded `LossyEventChannel<string>` (cap 128, 4 workers). The `onDropped` callback removes evicted URLs from `InFlightDownloads` so they retry cleanly if seen again.
6. **`src/Desktop/BiliCopilot.UI/ViewModels/Core/PlayerViewModel/PlayerViewModel.Live.cs`** (modified)  
   Upgraded raw `Channel.CreateBounded<LiveInteractionItem>(512)` to `EventChannelPolicies.CreateLossy<LiveInteractionItem>(512, singleReader: true, singleWriter: true)`, gaining `AllowSynchronousContinuations = false` and exact dropped-count logging on `StopLiveDanmakuPump()`.

## 5. Standalone Stress Test Results (`net11.0`)

Project: `ChannelsStress.csproj` (links real `EventChannelPolicies.cs` and `MpvEventPump.cs`, compiled with `TreatWarningsAsErrors=true`, `AnalysisMode=AllEnabledByDefault`, `EnforceCodeStyleInBuild=true`, `GenerateDocumentationFile=true` — **0 warnings, 0 errors**).

Command: `dotnet run --project ChannelsStress.csproj -c Release`

```text
=== Channels Expansion Stress Test (.NET 11) ===
Runtime: 11.0.0
[A] Standalone Burst (327 ms, lossy 50k TryWrite alloc=6,808 B):
    Lossy:    enqueued=50000, received=160, dropped=49840, callback=49840, maxBuffered=64/64, exact=True
    Critical: enqueued=5000, received=5000, dropped=0, backpressureWaits=94, ordered=True, exact=True
[B] MpvEventPump Dual-Lane (346 ms):
    Critical:  enqueued=2500, received=2500, dropped=0, waits=46, ordered=True, trailingEOF=EndOfFile
    Telemetry: enqueued=50000, received=128, dropped=49872, sumMatch=True, critBeforeLastTel=2500
[C] Cancellation exit clean: True
[D] Multi-Producer Critical (4x2500): enqueued=10000, received=10000, dropped=0, waits=562, ok=True
[E] Prefetch Non-Wave Drain (2 workers, 24 items, 100 ms): w0=12, w1=12, dropped=0, ok=True
RESULT: ALL TESTS PASSED
```

Key verified invariants:
- **0** critical events dropped across all 17,500 critical items (single- and 4-producer concurrent bursts).
- **100% exact** FIFO order preserved on critical lanes, including trailing `EndOfFile` events right before `Complete()`.
- **100% exact** lossy drop accounting (`received + dropped == enqueued == 50,000`; `callback == dropped`).
- **6,808 B** total allocation for 50,000 `lossy.TryWrite(i)` calls (~0.14 B/event).
- **Bounded memory**: max buffered items observed `64/64`.
- Clean cancellation exit with no hung reader.

## 6. Trade-Offs & Observations Found During Audit

- **Skipped `DanmakuBackgroundPipeline.cs`**: Not needed yet because segment loading is already bounded per video and `DanmakuEmoteCatalog.cs` (the actual unbounded `Task.Run` site) is now directly fixed without touching `VideoDanmakuPanel.xaml.cs`.
- **Pre-existing dead branch noted (NOT modified)**: `PlayerViewModel.Methods.cs:1706` has a duplicate `else if (e.PropertyName == nameof(Player.PlaybackState))` after line 1581, making lines 1706–1733 unreachable. Left untouched to stay surgical; parent may fix separately if desired.
- **Direct `DisposeAsync()` note**: `PlayerViewModel.Methods.cs` calls `StopMpvEventPump(cancelPending: true)` from `HandleWindowDestroyingAsync()` and `InitializeInternalAsync()`. If a caller ever invokes `PlayerViewModel.DisposeAsync()` directly bypassing window destruction, `_disposed` guards prevent callbacks from running, and wiring `StopMpvEventPump(cancelPending: true)` inside `PlayerViewModel.cs:DisposeAsync` can be done in a follow-up if needed.
- **No `dotnet build Bili.Copilot.sln` run here**: Parent should verify the full solution build, strict analysis warnings, and a live player/live-room/emote-danmaku/prefetch smoke test.

## 7. Integration Roadmap (Next Steps)

1. **AI Batch Queue (`AiCommentFilterService` / `AiVideoFilterService`)**: If multi-page scrolling or simultaneous comment + video filtering hits provider rate limits, place a shared bounded `CriticalEventChannel` (cap 64, 1–2 workers) behind a rate limiter with cancellation-aware stale-page skipping.
2. **Danmaku Segment Loading (`PlayerViewModel.Danmaku.cs`)**: For very long videos (>2 hours = >20 segments), optionally replace unbounded `Task.WhenAll(tasks)` with a bounded `CriticalEventChannel<int>` (cap = `segmentCount`, 3–4 workers) to smooth HTTP/3 burst load.
3. **C# ↔ Rust Async Batch Queue**: If native preprocessing or protobuf decoding grows to continuous background streams, introduce a managed `Channel` batching micro-windows before calling existing slice-batch exports (`bili_danmaku_preprocess_batch`, `bili_live_parse_batch`).
