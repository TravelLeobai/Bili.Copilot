// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Events;

namespace BiliCopilot.UI.Services.Mpv;

/// <summary>
/// Critical MPV event kinds that must never be silently dropped.
/// </summary>
public enum MpvCriticalEventKind
{
    /// <summary>Playback state transition (playing, paused, buffering, stopped).</summary>
    PlaybackStateChanged = 0,

    /// <summary>End-of-file notification.</summary>
    EndOfFile = 1,

    /// <summary>Seek initiated or completed.</summary>
    Seek = 2,

    /// <summary>Playback error or fatal engine failure.</summary>
    Error = 3,

    /// <summary>Explicit playback control command (load, reload, pause, stop).</summary>
    Control = 4,

    /// <summary>Interactive result or vote event requiring guaranteed delivery.</summary>
    VoteResult = 5,
}

/// <summary>
/// High-frequency lossy MPV telemetry event kinds safe to coalesce via <c>DropOldest</c>.
/// </summary>
public enum MpvTelemetryEventKind
{
    /// <summary>Playback position tick (~60Hz).</summary>
    Position = 0,

    /// <summary>Demuxer cache statistics tick.</summary>
    CacheState = 1,

    /// <summary>Media duration metadata update.</summary>
    Duration = 2,

    /// <summary>Volume or mute cosmetic mirror update.</summary>
    Volume = 3,
}

/// <summary>
/// Point-in-time immutable snapshot of player state captured when an MPV property event fires.
/// Keeps the pump free of WinRT/UI types while preventing rapid transitions (for example,
/// <c>Playing → Buffering → Paused</c>) from collapsing to the latest state at consume time.
/// </summary>
/// <param name="PlaybackStateCode">Integer value of <c>MpvPlayerState</c> at enqueue time.</param>
/// <param name="Position">Playback position in seconds at enqueue time.</param>
/// <param name="Duration">Media duration in seconds at enqueue time.</param>
/// <param name="PlaybackRate">Playback rate at enqueue time.</param>
/// <param name="Volume">Volume level at enqueue time.</param>
/// <param name="CacheSpeed">Cache speed in bytes/sec at enqueue time.</param>
/// <param name="IsPlaybackInitialized">Whether playback was initialized at enqueue time.</param>
/// <param name="IsFullScreen">Whether fullscreen mode was active at enqueue time.</param>
/// <param name="IsCompactOverlay">Whether compact overlay mode was active at enqueue time.</param>
/// <param name="Title">Media title at enqueue time.</param>
public readonly record struct MpvPlayerSnapshot(
    int PlaybackStateCode,
    double Position,
    double Duration,
    double PlaybackRate,
    double Volume,
    double CacheSpeed,
    bool IsPlaybackInitialized,
    bool IsFullScreen,
    bool IsCompactOverlay,
    string? Title);

/// <summary>
/// Critical MPV event payload routed through the never-drop lane.
/// </summary>
/// <param name="Kind">Critical event kind.</param>
/// <param name="Sequence">Producer-assigned monotonic sequence number for ordering verification.</param>
/// <param name="Generation">Player instance generation to discard stale surface callbacks safely.</param>
/// <param name="Detail">Optional human-readable detail or error message.</param>
/// <param name="Snapshot">Optional point-in-time player state captured when the event fired.</param>
public readonly record struct MpvCriticalEvent(
    MpvCriticalEventKind Kind,
    long Sequence,
    long Generation,
    string? Detail = null,
    MpvPlayerSnapshot? Snapshot = null);

/// <summary>
/// Lossy MPV telemetry tick routed through the bounded <c>DropOldest</c> lane.
/// </summary>
/// <param name="Kind">Telemetry event kind.</param>
/// <param name="Sequence">Producer-assigned monotonic sequence number.</param>
/// <param name="Generation">Player instance generation.</param>
/// <param name="Value">Numeric tick payload (for example, seconds or bytes).</param>
public readonly record struct MpvTelemetryEvent(
    MpvTelemetryEventKind Kind,
    long Sequence,
    long Generation,
    double Value);

/// <summary>
/// Combined dual-lane metrics snapshot for <see cref="MpvEventPump"/>.
/// </summary>
/// <param name="Critical">Critical lane metrics (Dropped is always 0).</param>
/// <param name="Telemetry">Lossy telemetry lane metrics (Dropped is exact).</param>
public readonly record struct MpvEventPumpMetrics(
    EventChannelMetrics Critical,
    EventChannelMetrics Telemetry);

/// <summary>
/// Dual-lane bounded event pump separating guaranteed-delivery MPV control/error/EOF/seek events
/// from high-frequency lossy telemetry ticks.
/// </summary>
/// <remarks>
/// Ready-to-wire integration target: <c>PlayerViewModel.Methods.cs</c> (<c>OnPlayerPropertyChanged</c>),
/// replacing unthrottled <c>async void</c> UI dispatches from the native mpv event thread.
/// </remarks>
public sealed class MpvEventPump
{
    private readonly CriticalEventChannel<MpvCriticalEvent> _critical;
    private readonly LossyEventChannel<MpvTelemetryEvent> _telemetry;

    /// <summary>
    /// Initializes a new instance of the <see cref="MpvEventPump"/> class.
    /// </summary>
    /// <param name="criticalCapacity">Bounded capacity for critical events (Wait policy; never drops).</param>
    /// <param name="telemetryCapacity">Bounded capacity for telemetry ticks (DropOldest policy).</param>
    /// <param name="singleWriter">Whether a single producer thread writes into both lanes.</param>
    /// <param name="onCriticalBackpressure">Optional callback invoked when the critical lane applies backpressure.</param>
    /// <param name="onTelemetryDropped">Optional callback invoked when a telemetry tick is evicted.</param>
    public MpvEventPump(
        int criticalCapacity = 256,
        int telemetryCapacity = 64,
        bool singleWriter = false,
        Action<long>? onCriticalBackpressure = null,
        Action<MpvTelemetryEvent>? onTelemetryDropped = null)
    {
        _critical = EventChannelPolicies.CreateCritical<MpvCriticalEvent>(
            criticalCapacity,
            singleReader: true,
            singleWriter: singleWriter,
            onBackpressure: onCriticalBackpressure);
        _telemetry = EventChannelPolicies.CreateLossy<MpvTelemetryEvent>(
            telemetryCapacity,
            singleReader: true,
            singleWriter: singleWriter,
            onDropped: onTelemetryDropped);
    }

    /// <summary>
    /// Enqueues a critical event without ever silently dropping it.
    /// </summary>
    /// <param name="evt">Critical event.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task completing once accepted into the critical lane.</returns>
    public ValueTask EnqueueCriticalAsync(MpvCriticalEvent evt, CancellationToken cancellationToken = default)
        => _critical.WriteAsync(evt, cancellationToken);

    /// <summary>
    /// Attempts to enqueue a critical event without blocking; returns <see langword="false"/> if full or closed.
    /// </summary>
    /// <param name="evt">Critical event.</param>
    /// <returns><see langword="true"/> if accepted; otherwise <see langword="false"/>.</returns>
    public bool TryEnqueueCriticalStrict(MpvCriticalEvent evt)
        => _critical.TryWriteStrict(evt);

    /// <summary>
    /// Enqueues a high-frequency telemetry tick without blocking; oldest tick is evicted when full.
    /// </summary>
    /// <param name="evt">Telemetry tick.</param>
    /// <returns><see langword="true"/> if accepted; <see langword="false"/> if completed.</returns>
    public bool TryEnqueueTelemetry(MpvTelemetryEvent evt)
        => _telemetry.TryWrite(evt);

    /// <summary>
    /// Completes both lanes so the consumer drains all trailing critical events and exits cleanly.
    /// </summary>
    /// <param name="error">Optional terminal error.</param>
    public void Complete(Exception? error = null)
    {
        _critical.Complete(error);
        _telemetry.Complete(error);
    }

    /// <summary>
    /// Captures exact point-in-time counters for both lanes.
    /// </summary>
    /// <returns>Dual-lane metrics snapshot.</returns>
    public MpvEventPumpMetrics Snapshot() => new(_critical.Snapshot(), _telemetry.Snapshot());

    /// <summary>
    /// Drains both lanes with strict priority for critical events until both writers complete
    /// and all queued critical events have been delivered.
    /// </summary>
    /// <param name="onCritical">Handler invoked in FIFO order for every critical event.</param>
    /// <param name="onTelemetry">Handler invoked for surviving telemetry ticks.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the drain loop.</returns>
    public async Task DrainAsync(
        Func<MpvCriticalEvent, ValueTask> onCritical,
        Func<MpvTelemetryEvent, ValueTask> onTelemetry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onCritical);
        ArgumentNullException.ThrowIfNull(onTelemetry);

        var criticalReader = _critical.Reader;
        var telemetryReader = _telemetry.Reader;
        Task<bool>? pendingCriticalWait = null;
        Task<bool>? pendingTelemetryWait = null;

        while (true)
        {
            // Always drain all ready critical events first so control/error/EOF never starve.
            while (criticalReader.TryRead(out var critical))
            {
                await onCritical(critical).ConfigureAwait(false);
            }

            if (telemetryReader.TryRead(out var telemetry))
            {
                await onTelemetry(telemetry).ConfigureAwait(false);
                continue;
            }

            // Reap any already-completed wait tasks so we never issue overlapping WaitToReadAsync calls
            // on SingleReader channels.
            if (pendingCriticalWait is { IsCompleted: true })
            {
                _ = await pendingCriticalWait.ConfigureAwait(false);
                pendingCriticalWait = null;
            }

            if (pendingTelemetryWait is { IsCompleted: true })
            {
                _ = await pendingTelemetryWait.ConfigureAwait(false);
                pendingTelemetryWait = null;
            }

            var criticalDone = criticalReader.Completion.IsCompleted;
            var telemetryDone = telemetryReader.Completion.IsCompleted;
            if (criticalDone && telemetryDone)
            {
                break;
            }

            if (!criticalDone && pendingCriticalWait is null)
            {
                pendingCriticalWait = criticalReader.WaitToReadAsync(cancellationToken).AsTask();
            }

            if (!telemetryDone && pendingTelemetryWait is null)
            {
                pendingTelemetryWait = telemetryReader.WaitToReadAsync(cancellationToken).AsTask();
            }

            if (pendingCriticalWait is not null && pendingTelemetryWait is not null)
            {
                var finished = await Task.WhenAny(pendingCriticalWait, pendingTelemetryWait).ConfigureAwait(false);
                if (ReferenceEquals(finished, pendingCriticalWait))
                {
                    _ = await pendingCriticalWait.ConfigureAwait(false);
                    pendingCriticalWait = null;
                }
                else
                {
                    _ = await pendingTelemetryWait.ConfigureAwait(false);
                    pendingTelemetryWait = null;
                }
            }
            else if (pendingCriticalWait is not null)
            {
                _ = await pendingCriticalWait.ConfigureAwait(false);
                pendingCriticalWait = null;
            }
            else if (pendingTelemetryWait is not null)
            {
                _ = await pendingTelemetryWait.ConfigureAwait(false);
                pendingTelemetryWait = null;
            }
        }
    }
}
