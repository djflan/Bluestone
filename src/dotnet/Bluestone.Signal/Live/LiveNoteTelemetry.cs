using System.Diagnostics;

namespace Bluestone.Signal.Live;

/// <summary>A junction after <see cref="Stage"/> processors (0 is the route's input).</summary>
public readonly record struct LiveJunction(Guid Key, int Stage);

/// <summary>
/// Notes actually passing each junction of one route. The route's processing thread owns the fixed counters;
/// readers see only lock-free held flags. Independent routes never write the same counter.
/// </summary>
public sealed class LiveNoteTelemetry
{
    private LiveJunction[] _junctions;
    private readonly Counter[] _counters;
    private long _observedAt;

    internal LiveNoteTelemetry(int stageCount, IEnumerable<LiveJunction>? junctions)
    {
        _counters = new Counter[junctions is null ? 0 : stageCount + 1];
        for (var stage = 0; stage < _counters.Length; stage++)
        {
            _counters[stage] = new Counter();
        }

        _junctions = [];
        if (junctions is not null)
        {
            SetJunctions(junctions);
        }
    }

    public bool HasHeldNotes(Guid key)
    {
        if (!IsCurrent(Stopwatch.GetTimestamp()))
        {
            return false;
        }

        foreach (var junction in Volatile.Read(ref _junctions))
        {
            if (junction.Key == key && _counters[junction.Stage].Held)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Reads a stage from a caller's immutable junction snapshot rather than this meter's current mapping.</summary>
    public bool HasHeldNotesAtStage(int stage) =>
        (uint)stage < (uint)_counters.Length && IsCurrent(Stopwatch.GetTimestamp()) && _counters[stage].Held;

    /// <summary>Any held note, including a stage's input that its output dropped. Processing thread only.</summary>
    public bool Any
    {
        get
        {
            foreach (var counter in _counters)
            {
                if (counter.Held)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Replaces observation points without resetting the route's held-note counters. Control thread only.</summary>
    public void SetJunctions(IEnumerable<LiveJunction> junctions)
    {
        ArgumentNullException.ThrowIfNull(junctions);
        var next = junctions.ToArray();
        if (next.Any(junction => junction.Stage < 0 || junction.Stage >= _counters.Length))
        {
            throw new ArgumentOutOfRangeException(nameof(junctions), "A junction must refer to a stage this route processes.");
        }

        Volatile.Write(ref _junctions, next);
    }

    internal void Observe(int stage, ReadOnlySpan<LiveEvent> events)
    {
        if (stage == 0)
        {
            Volatile.Write(ref _observedAt, Stopwatch.GetTimestamp());
        }

        if ((uint)stage < (uint)_counters.Length)
        {
            _counters[stage].Track(events);
        }
    }

    /// <summary>Forgets every held note. The route's processing thread only, never a reader or control thread.</summary>
    public void Clear()
    {
        foreach (var counter in _counters)
        {
            counter.Clear();
        }
    }

    internal void ClearStage(int stage)
    {
        if ((uint)stage < (uint)_counters.Length)
        {
            _counters[stage].Clear();
        }
    }

    internal void ClearFrom(int stage)
    {
        for (var index = Math.Max(0, stage); index < _counters.Length; index++)
        {
            _counters[index].Clear();
        }
    }

    internal void ClearUnlessSourceVersion(long version)
    {
        foreach (var counter in _counters)
        {
            counter.ClearUnlessSourceVersion(version);
        }
    }

    // The same heartbeat as source routes: no processing for 250 ms means no current runtime publisher.
    internal bool IsCurrent(long timestamp) =>
        Volatile.Read(ref _observedAt) is var observed && observed != 0
        && Stopwatch.GetElapsedTime(observed, timestamp) <= TimeSpan.FromMilliseconds(250);

    private sealed class Counter
    {
        private readonly int[] _notes = new int[LiveEvent.NoteSlots];
        private long _count;
        private long _sourceVersion;
        private int _held;
        private bool _hasSourceVersion;

        public bool Held => Volatile.Read(ref _held) != 0;

        public void Track(ReadOnlySpan<LiveEvent> events)
        {
            foreach (var e in events)
            {
                if (e.Channel >= 16 || e.Data1 >= 128)
                {
                    continue;
                }

                var isNote = e.IsNoteOn || e.IsNoteOff;
                // Controllers can bypass a note stage and do not establish the provenance of its emitted notes.
                if (isNote && e.HasSourceVersion && _hasSourceVersion && e.SourceVersion < _sourceVersion)
                {
                    continue;
                }

                if (isNote && e.HasSourceVersion && (!_hasSourceVersion || e.SourceVersion > _sourceVersion))
                {
                    Array.Clear(_notes);
                    _count = 0;
                    _sourceVersion = e.SourceVersion;
                    _hasSourceVersion = true;
                }

                if (e.IsRetiredRelease && (e.IsNoteOff || e.Kind == LiveEventKind.NoteOn && e.Data2 == 0))
                {
                    continue;
                }

                if (e.IsNoteOn && e.Data2 > 0 && _notes[e.NoteSlot] < int.MaxValue)
                {
                    _notes[e.NoteSlot]++;
                    _count++;
                }
                else if ((e.IsNoteOff || e.IsNoteOn && e.Data2 == 0) && _notes[e.NoteSlot] > 0)
                {
                    _notes[e.NoteSlot]--;
                    _count--;
                }
                else if (e.Kind == LiveEventKind.ControlChange && e.Data1 is 120 or 123 && e.Channel < 16)
                {
                    var start = e.Channel * 128;
                    for (var slot = start; slot < start + 128; slot++)
                    {
                        _count -= _notes[slot];
                        _notes[slot] = 0;
                    }
                }
            }

            Volatile.Write(ref _held, _count > 0 ? 1 : 0);
        }

        public void ClearUnlessSourceVersion(long version)
        {
            if (!_hasSourceVersion || _sourceVersion != version)
            {
                Array.Clear(_notes);
                _count = 0;
                _sourceVersion = version;
                _hasSourceVersion = true;
                Volatile.Write(ref _held, 0);
            }
        }

        public void Clear()
        {
            Array.Clear(_notes);
            _count = 0;
            _sourceVersion = 0;
            _hasSourceVersion = false;
            Volatile.Write(ref _held, 0);
        }
    }
}
