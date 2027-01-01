using System.Collections.Immutable;
using System.Diagnostics;
using Bluestone.Engine.Protocol;

namespace Bluestone.Engine;

/// <summary>Captures bounded, event-level live input and modeled-heard timestamps for measurement tools.</summary>
internal sealed class LiveModelCapture
{
    internal const int Capacity = EngineLimits.MaxLiveModelSamples;
    private const int Inactive = 0;
    private const int Recording = 1;
    private const int Stopping = 2;
    private static readonly long StopTimeoutTicks = Stopwatch.Frequency / 10;

    private readonly long[] _inputTimestamps = new long[Capacity];
    private readonly long[] _modeledHeardTimestamps = new long[Capacity];
    private int _state;
    private int _writers;
    private int _count;
    private long _generation;
    private long _overflow;
    private long _captureId;

    /// <summary>Starts a fresh capture window. The acknowledgement follows this reset boundary.</summary>
    internal bool Begin(long captureId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(captureId);
        while (true)
        {
            var state = Volatile.Read(ref _state);
            if (state == Stopping && Volatile.Read(ref _writers) == 0)
            {
                Interlocked.CompareExchange(ref _state, Inactive, Stopping);
                continue;
            }

            if (state != Inactive || Interlocked.CompareExchange(ref _state, Stopping, Inactive) != Inactive)
            {
                return false;
            }

            break;
        }

        _captureId = captureId;
        _count = 0;
        _overflow = 0;
        Interlocked.Increment(ref _generation);
        Volatile.Write(ref _state, Recording);
        return true;
    }

    /// <summary>
    /// Records one note-on without allocation, locking, logging, or waiting on the audio thread. Timestamps are
    /// Stopwatch ticks in the engine's shared monotonic clock.
    /// </summary>
    internal void Record(long inputTimestamp, long modeledHeardTimestamp)
    {
        var generation = Volatile.Read(ref _generation);
        if (Volatile.Read(ref _state) != Recording)
        {
            return;
        }

        Interlocked.Increment(ref _writers);
        try
        {
            if (Volatile.Read(ref _state) != Recording || Volatile.Read(ref _generation) != generation)
            {
                return;
            }

            var index = _count;
            if (index == Capacity)
            {
                Interlocked.Increment(ref _overflow);
                return;
            }

            _inputTimestamps[index] = inputTimestamp;
            _modeledHeardTimestamps[index] = modeledHeardTimestamp;
            Volatile.Write(ref _count, index + 1);
        }
        finally
        {
            Interlocked.Decrement(ref _writers);
        }
    }

    /// <summary>Stops capture and snapshots its bounded result off the audio thread.</summary>
    internal bool TryEnd(long captureId, out ImmutableArray<LiveModelSample> samples, out long overflow)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(captureId);
        if (Volatile.Read(ref _captureId) != captureId)
        {
            samples = [];
            overflow = 0;
            return false;
        }

        var state = Interlocked.CompareExchange(ref _state, Stopping, Recording);
        if (state is not (Recording or Stopping))
        {
            samples = [];
            overflow = 0;
            return false;
        }

        var deadline = Stopwatch.GetTimestamp() + StopTimeoutTicks;
        var spin = new SpinWait();
        while (Volatile.Read(ref _writers) != 0 && Stopwatch.GetTimestamp() < deadline)
        {
            spin.SpinOnce();
        }

        if (Volatile.Read(ref _writers) != 0)
        {
            samples = [];
            overflow = 0;
            return false;
        }

        var count = Volatile.Read(ref _count);
        var builder = ImmutableArray.CreateBuilder<LiveModelSample>(count);
        for (var i = 0; i < count; i++)
        {
            builder.Add(new LiveModelSample(_inputTimestamps[i], _modeledHeardTimestamps[i]));
        }

        samples = builder.MoveToImmutable();
        overflow = Interlocked.Read(ref _overflow);
        Volatile.Write(ref _state, Inactive);
        return true;
    }

    /// <summary>Converts the protocol's monotonic TimeSpan ticks to the same clock's Stopwatch ticks.</summary>
    internal static long ToStopwatchTicks(long timeSpanTicks) =>
        checked((long)(((Int128)timeSpanTicks * Stopwatch.Frequency) / TimeSpan.TicksPerSecond));
}
