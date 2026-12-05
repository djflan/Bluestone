using System.Numerics;

namespace Bluestone.Signal.Live;

/// <summary>
/// A fixed, lock-free single-producer single-consumer ring of live events: what a run-time source's output (ADR 0056)
/// hands from the audio thread to a route the live thread pumps. Neither side allocates, locks, or waits; when the ring is
/// full an event is dropped and counted. An entry can instead ask the consumer to release what the route sounds.
/// </summary>
public sealed class LiveEventRing
{
    private readonly (LiveEvent Event, bool Release)[] _entries;
    private readonly int _mask;
    private long _head;
    private long _tail;
    private long _dropped;

    /// <param name="capacity">Rounded up to a power of two.</param>
    public LiveEventRing(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        var size = (int)BitOperations.RoundUpToPowerOf2((uint)capacity);
        _entries = new (LiveEvent, bool)[size];
        _mask = size - 1;
    }

    /// <summary>Events dropped because the ring was full. Any thread.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Whether nothing is waiting. The consumer.</summary>
    public bool IsEmpty => Volatile.Read(ref _head) == _tail;

    /// <summary>Adds an event. The producer only.</summary>
    public bool TryWrite(in LiveEvent e) => Write((e, false));

    /// <summary>Asks the consumer to release everything the route sounds, in order with the events. The producer only.</summary>
    public bool TryWriteRelease() => Write((default, true));

    /// <summary>The next entry, if any. The consumer only.</summary>
    public bool TryRead(out LiveEvent e, out bool release)
    {
        var tail = _tail;
        if (Volatile.Read(ref _head) == tail)
        {
            e = default;
            release = false;
            return false;
        }

        (e, release) = _entries[tail & _mask];
        Volatile.Write(ref _tail, tail + 1);
        return true;
    }

    private bool Write((LiveEvent, bool) entry)
    {
        var head = _head;
        if (head - Volatile.Read(ref _tail) >= _entries.Length)
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }

        _entries[head & _mask] = entry;
        Volatile.Write(ref _head, head + 1);
        return true;
    }
}
