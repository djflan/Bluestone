using System.Numerics;

namespace Bluestone.Signal.Live;

/// <summary>
/// A fixed, lock-free single-producer single-consumer ring of live events: what a run-time source's output (ADR 0056)
/// hands from the audio thread to a route the live thread pumps. Neither side allocates, locks, or waits. Each entry
/// carries the binding generation it was written under, so the consumer can discard what a retired binding queued.
/// </summary>
/// <remarks>
/// A release is never lost: when the ring is full, note-ons are dropped first (an eighth of the ring is kept for other
/// events), and when even an event that ends something (a note-off) cannot be written, a sticky release request is set
/// instead, which the consumer takes with <see cref="TakeRelease"/> and answers by releasing everything it sounds.
/// </remarks>
public sealed class LiveEventRing
{
    private readonly (LiveEvent Event, int Generation)[] _entries;
    private readonly int _mask;
    private readonly int _noteOnRoom;
    private long _head;
    private long _tail;
    private long _dropped;
    private int _release;

    /// <param name="capacity">Rounded up to a power of two.</param>
    public LiveEventRing(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        var size = (int)BitOperations.RoundUpToPowerOf2((uint)capacity);
        _entries = new (LiveEvent, int)[size];
        _mask = size - 1;
        _noteOnRoom = size - Math.Max(1, size / 8);
    }

    /// <summary>Events dropped because the ring was full. Any thread.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Whether nothing is waiting. The consumer.</summary>
    public bool IsEmpty => Volatile.Read(ref _head) == _tail && Volatile.Read(ref _release) == 0;

    /// <summary>
    /// Adds an event written under binding <paramref name="generation"/>. The producer only. False when it was dropped: a
    /// note-on once the ring is nearly full, anything else once it is full (a dropped note-off asks for a release).
    /// </summary>
    public bool TryWrite(in LiveEvent e, int generation = 0)
    {
        var head = _head;
        var used = head - Volatile.Read(ref _tail);
        if (used >= (e.IsNoteOn ? _noteOnRoom : _entries.Length))
        {
            Interlocked.Increment(ref _dropped);
            if (e.IsNoteOff)
            {
                RequestRelease();
            }

            return false;
        }

        _entries[head & _mask] = (e, generation);
        Volatile.Write(ref _head, head + 1);
        return true;
    }

    /// <summary>Asks the consumer to release everything the route sounds. Any thread; it stays set until taken.</summary>
    public void RequestRelease() => Volatile.Write(ref _release, 1);

    /// <summary>Whether a release was asked for since the last call (and clears it). The consumer only.</summary>
    public bool TakeRelease() => Interlocked.Exchange(ref _release, 0) != 0;

    /// <summary>The next event and the generation it was written under, if any. The consumer only.</summary>
    public bool TryRead(out LiveEvent e, out int generation)
    {
        var tail = _tail;
        if (Volatile.Read(ref _head) == tail)
        {
            e = default;
            generation = 0;
            return false;
        }

        (e, generation) = _entries[tail & _mask];
        Volatile.Write(ref _tail, tail + 1);
        return true;
    }
}
