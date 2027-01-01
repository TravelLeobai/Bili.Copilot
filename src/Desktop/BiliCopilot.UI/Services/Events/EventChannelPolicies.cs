// Copyright (c) Bili Copilot. All rights reserved.

using System.Threading.Channels;

namespace BiliCopilot.UI.Services.Events;

/// <summary>
/// Backpressure lane policy for bounded <see cref="Channel{T}"/> pipelines.
/// </summary>
public enum EventLaneKind
{
    /// <summary>
    /// Critical events (playback control, errors, EOF, seek, vote results).
    /// Uses <see cref="BoundedChannelFullMode.Wait"/> and never silently drops items.
    /// </summary>
    Critical = 0,

    /// <summary>
    /// High-frequency telemetry or cosmetic ticks (position, cache stats, dense chat).
    /// Uses <see cref="BoundedChannelFullMode.DropOldest"/> with exact eviction counters.
    /// </summary>
    Lossy = 1,
}

/// <summary>
/// Immutable point-in-time counter snapshot for a policy-managed channel.
/// </summary>
/// <param name="Kind">Channel backpressure policy.</param>
/// <param name="Capacity">Configured bounded capacity.</param>
/// <param name="Enqueued">Total items accepted into the channel.</param>
/// <param name="Dropped">Exact count of items evicted by <see cref="BoundedChannelFullMode.DropOldest"/>.</param>
/// <param name="BackpressureWaits">Number of times a critical writer had to wait because the channel was full.</param>
public readonly record struct EventChannelMetrics(
    EventLaneKind Kind,
    int Capacity,
    long Enqueued,
    long Dropped,
    long BackpressureWaits);

/// <summary>
/// Bounded channel for critical events that must never be silently dropped.
/// </summary>
/// <typeparam name="T">Item type.</typeparam>
public sealed class CriticalEventChannel<T>
{
    private readonly Channel<T> _channel;
    private readonly int _capacity;
    private readonly Action<long>? _onBackpressure;
    private long _enqueued;
    private long _backpressureWaits;

    internal CriticalEventChannel(
        int capacity,
        bool singleReader,
        bool singleWriter,
        Action<long>? onBackpressure)
    {
        _capacity = capacity;
        _onBackpressure = onBackpressure;
        _channel = Channel.CreateBounded<T>(
            EventChannelPolicies.CreateBoundedOptions(
                capacity,
                BoundedChannelFullMode.Wait,
                singleReader,
                singleWriter));
    }

    /// <summary>
    /// Gets the underlying channel reader.
    /// </summary>
    public ChannelReader<T> Reader => _channel.Reader;

    /// <summary>
    /// Gets the configured bounded capacity.
    /// </summary>
    public int Capacity => _capacity;

    /// <summary>
    /// Writes an item, awaiting buffer space when full so critical events are never dropped.
    /// </summary>
    /// <param name="item">Item to enqueue.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes once the item is accepted into the channel.</returns>
    public ValueTask WriteAsync(T item, CancellationToken cancellationToken = default)
    {
        if (_channel.Writer.TryWrite(item))
        {
            Interlocked.Increment(ref _enqueued);
            return ValueTask.CompletedTask;
        }

        return WriteSlowAsync(item, cancellationToken);
    }

    /// <summary>
    /// Attempts a non-blocking write without ever dropping an existing item.
    /// Returns <see langword="false"/> when full or completed so the caller must decide how to handle it.
    /// </summary>
    /// <param name="item">Item to enqueue.</param>
    /// <returns><see langword="true"/> if accepted; otherwise <see langword="false"/>.</returns>
    public bool TryWriteStrict(T item)
    {
        if (!_channel.Writer.TryWrite(item))
        {
            return false;
        }

        Interlocked.Increment(ref _enqueued);
        return true;
    }

    /// <summary>
    /// Marks the writer side as completed so readers drain all queued items and exit cleanly.
    /// </summary>
    /// <param name="error">Optional terminal error.</param>
    public void Complete(Exception? error = null) => _channel.Writer.TryComplete(error);

    /// <summary>
    /// Captures a point-in-time snapshot of channel counters.
    /// </summary>
    /// <returns>Current channel metrics.</returns>
    public EventChannelMetrics Snapshot() => new(
        EventLaneKind.Critical,
        _capacity,
        Volatile.Read(ref _enqueued),
        0,
        Volatile.Read(ref _backpressureWaits));

    private async ValueTask WriteSlowAsync(T item, CancellationToken cancellationToken)
    {
        var waits = Interlocked.Increment(ref _backpressureWaits);
        _onBackpressure?.Invoke(waits);
        await _channel.Writer.WriteAsync(item, cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _enqueued);
    }
}

/// <summary>
/// Bounded channel for high-frequency telemetry or cosmetic events that evict the oldest item when full.
/// </summary>
/// <typeparam name="T">Item type.</typeparam>
public sealed class LossyEventChannel<T>
{
    private readonly Channel<T> _channel;
    private readonly int _capacity;
    private readonly Action<T>? _onDropped;
    private long _enqueued;
    private long _dropped;

    internal LossyEventChannel(
        int capacity,
        bool singleReader,
        bool singleWriter,
        Action<T>? onDropped)
    {
        _capacity = capacity;
        _onDropped = onDropped;
        _channel = Channel.CreateBounded<T>(
            EventChannelPolicies.CreateBoundedOptions(
                capacity,
                BoundedChannelFullMode.DropOldest,
                singleReader,
                singleWriter),
            OnItemDropped);
    }

    /// <summary>
    /// Gets the underlying channel reader.
    /// </summary>
    public ChannelReader<T> Reader => _channel.Reader;

    /// <summary>
    /// Gets the configured bounded capacity.
    /// </summary>
    public int Capacity => _capacity;

    /// <summary>
    /// Enqueues an item without blocking. When full, the oldest item is evicted and counted exactly.
    /// </summary>
    /// <param name="item">Item to enqueue.</param>
    /// <returns><see langword="true"/> if accepted; <see langword="false"/> if the channel is already completed.</returns>
    public bool TryWrite(T item)
    {
        if (!_channel.Writer.TryWrite(item))
        {
            return false;
        }

        Interlocked.Increment(ref _enqueued);
        return true;
    }

    /// <summary>
    /// Marks the writer side as completed so readers drain remaining items and exit cleanly.
    /// </summary>
    /// <param name="error">Optional terminal error.</param>
    public void Complete(Exception? error = null) => _channel.Writer.TryComplete(error);

    /// <summary>
    /// Captures a point-in-time snapshot of channel counters.
    /// </summary>
    /// <returns>Current channel metrics.</returns>
    public EventChannelMetrics Snapshot() => new(
        EventLaneKind.Lossy,
        _capacity,
        Volatile.Read(ref _enqueued),
        Volatile.Read(ref _dropped),
        0);

    private void OnItemDropped(T item)
    {
        Interlocked.Increment(ref _dropped);
        _onDropped?.Invoke(item);
    }
}

/// <summary>
/// Factory methods for creating policy-enforced bounded channels with safe producer isolation.
/// </summary>
public static class EventChannelPolicies
{
    /// <summary>
    /// Creates <see cref="BoundedChannelOptions"/> with <see cref="ChannelOptions.AllowSynchronousContinuations"/>
    /// disabled so consumer work never hijacks native, WebSocket, or UI producer threads.
    /// </summary>
    /// <param name="capacity">Positive bounded capacity.</param>
    /// <param name="fullMode">Channel full behavior.</param>
    /// <param name="singleReader">Whether only one reader consumes the channel.</param>
    /// <param name="singleWriter">Whether only one writer produces into the channel.</param>
    /// <returns>Configured bounded channel options.</returns>
    public static BoundedChannelOptions CreateBoundedOptions(
        int capacity,
        BoundedChannelFullMode fullMode,
        bool singleReader = true,
        bool singleWriter = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        return new BoundedChannelOptions(capacity)
        {
            FullMode = fullMode,
            SingleReader = singleReader,
            SingleWriter = singleWriter,
            AllowSynchronousContinuations = false,
        };
    }

    /// <summary>
    /// Creates a bounded critical event channel (<see cref="BoundedChannelFullMode.Wait"/>, zero silent drops).
    /// </summary>
    /// <typeparam name="T">Item type.</typeparam>
    /// <param name="capacity">Positive bounded capacity.</param>
    /// <param name="singleReader">Whether only one reader consumes the channel.</param>
    /// <param name="singleWriter">Whether only one writer produces into the channel.</param>
    /// <param name="onBackpressure">Optional callback invoked when a writer must wait for space.</param>
    /// <returns>A new <see cref="CriticalEventChannel{T}"/>.</returns>
    public static CriticalEventChannel<T> CreateCritical<T>(
        int capacity,
        bool singleReader = true,
        bool singleWriter = false,
        Action<long>? onBackpressure = null)
        => new(capacity, singleReader, singleWriter, onBackpressure);

    /// <summary>
    /// Creates a bounded lossy event channel (<see cref="BoundedChannelFullMode.DropOldest"/>, exact drop counter).
    /// </summary>
    /// <typeparam name="T">Item type.</typeparam>
    /// <param name="capacity">Positive bounded capacity.</param>
    /// <param name="singleReader">Whether only one reader consumes the channel.</param>
    /// <param name="singleWriter">Whether only one writer produces into the channel.</param>
    /// <param name="onDropped">Optional callback invoked synchronously for each evicted item.</param>
    /// <returns>A new <see cref="LossyEventChannel{T}"/>.</returns>
    public static LossyEventChannel<T> CreateLossy<T>(
        int capacity,
        bool singleReader = true,
        bool singleWriter = false,
        Action<T>? onDropped = null)
        => new(capacity, singleReader, singleWriter, onDropped);
}
