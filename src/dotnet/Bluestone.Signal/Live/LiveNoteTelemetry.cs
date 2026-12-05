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
    private readonly LiveJunction[] _junctions;
    private readonly Counter[] _counters;
    private long _observedAt;

    public LiveNoteTelemetry(IEnumerable<LiveJunction> junctions)
    {
        ArgumentNullException.ThrowIfNull(junctions);
        _junctions = [.. junctions];
        _counters = [.. _junctions.Select(_ => new Counter())];
    }

    public bool HasHeldNotes(Guid key)
    {
        if (!IsCurrent(Stopwatch.GetTimestamp()))
        {
            return false;
        }

        for (var i = 0; i < _junctions.Length; i++)
        {
            if (_junctions[i].Key == key && _counters[i].Held)
            {
                return true;
            }
        }

        return false;
    }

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

    internal void Observe(int stage, ReadOnlySpan<LiveEvent> events)
    {
        if (stage == 0)
        {
            Volatile.Write(ref _observedAt, Stopwatch.GetTimestamp());
        }

        for (var i = 0; i < _junctions.Length; i++)
        {
            if (_junctions[i].Stage == stage)
            {
                _counters[i].Track(events);
            }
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

    // The same heartbeat as source routes: no processing for 250 ms means no current runtime publisher.
    internal bool IsCurrent(long timestamp) =>
        Volatile.Read(ref _observedAt) is var observed && observed != 0
        && Stopwatch.GetElapsedTime(observed, timestamp) <= TimeSpan.FromMilliseconds(250);

    private sealed class Counter
    {
        private readonly int[] _notes = new int[LiveEvent.NoteSlots];
        private long _count;
        private int _held;

        public bool Held => Volatile.Read(ref _held) != 0;

        public void Track(ReadOnlySpan<LiveEvent> events)
        {
            foreach (var e in events)
            {
                if (e.Channel >= 16 || e.Data1 >= 128)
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

        public void Clear()
        {
            Array.Clear(_notes);
            _count = 0;
            Volatile.Write(ref _held, 0);
        }
    }
}
