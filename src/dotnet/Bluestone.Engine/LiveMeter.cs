using Bluestone.Engine.Protocol;

namespace Bluestone.Engine;

/// <summary>
/// Live input's latency in the engine (ADR 0035): from a note's input timestamp until its first frame is heard, measured
/// on the audio thread as it is played into a plugin instrument, and when input last went to one (for the live queue).
/// Lock-free.
/// </summary>
internal sealed class LiveMeter
{
    internal const int PercentileCapacity = 8192;
    private readonly long[] _sampleTicks = new long[PercentileCapacity];
    private readonly long[] _sampleVersions = new long[PercentileCapacity];
    private readonly long[] _sortScratch = new long[PercentileCapacity];
    private readonly Lock _readGate = new();
    private long _count;
    private long _sumTicks;
    private long _minTicks = long.MaxValue;
    private long _maxTicks;
    private long _lastInput;
    private long _sampleSequence;
    private long _percentileStartSequence;

    internal LiveModelCapture ModelCapture { get; } = new();

    /// <summary>When input last went to a plugin instrument, in clock ticks (0 for never).</summary>
    public long LastInput => Interlocked.Read(ref _lastInput);

    public void MarkInput(TimeSpan now) => Interlocked.Exchange(ref _lastInput, Math.Max(1, now.Ticks));

    /// <summary>A note-on measured on the audio thread.</summary>
    public void Record(TimeSpan latency)
    {
        var ticks = latency.Ticks;
        var sequence = Interlocked.Increment(ref _sampleSequence);
        var index = (int)((sequence - 1) % PercentileCapacity);
        var version = sequence << 1;
        Volatile.Write(ref _sampleVersions[index], version | 1);
        Volatile.Write(ref _sampleTicks[index], ticks);
        Volatile.Write(ref _sampleVersions[index], version);
        Interlocked.Increment(ref _count);
        Interlocked.Add(ref _sumTicks, ticks);
        long seen;
        while (ticks < (seen = Interlocked.Read(ref _minTicks)) && Interlocked.CompareExchange(ref _minTicks, ticks, seen) != seen)
        {
        }

        while (ticks > (seen = Interlocked.Read(ref _maxTicks)) && Interlocked.CompareExchange(ref _maxTicks, ticks, seen) != seen)
        {
        }
    }

    internal void RecordModel(long inputTimestamp, long modeledHeardTimestamp) =>
        ModelCapture.Record(inputTimestamp, modeledHeardTimestamp);

    public LiveLatencySpec Read(long deadlineMisses)
    {
        var count = Interlocked.Read(ref _count);
        lock (_readGate)
        {
            var end = Interlocked.Read(ref _sampleSequence);
            var start = Interlocked.Read(ref _percentileStartSequence);
            var expected = (int)Math.Min(Math.Max(0, end - start), PercentileCapacity);
            var first = end - expected + 1;
            var samples = 0;
            for (var sequence = first; sequence <= end; sequence++)
            {
                var index = (int)((sequence - 1) % PercentileCapacity);
                var version = sequence << 1;
                var before = Volatile.Read(ref _sampleVersions[index]);
                if (before != version)
                {
                    continue;
                }

                var ticks = Volatile.Read(ref _sampleTicks[index]);
                if (Volatile.Read(ref _sampleVersions[index]) == before)
                {
                    _sortScratch[samples++] = ticks;
                }
            }

            Array.Sort(_sortScratch, 0, samples);
            var percentile = samples == 0 ? 0 : _sortScratch[(int)(((long)samples * 999 + 999) / 1000) - 1];
            var result = count == 0
                ? new LiveLatencySpec(0, 0, 0, 0, deadlineMisses)
                : new LiveLatencySpec(count, Interlocked.Read(ref _sumTicks) / count, Interlocked.Read(ref _minTicks),
                    Interlocked.Read(ref _maxTicks), deadlineMisses);
            return result with { P999 = percentile, P999Samples = samples };
        }
    }

    /// <summary>Starts a fresh percentile sample window without changing cumulative live-latency statistics.</summary>
    public void ResetPercentileWindow() => Interlocked.Exchange(ref _percentileStartSequence, Interlocked.Read(ref _sampleSequence));
}
