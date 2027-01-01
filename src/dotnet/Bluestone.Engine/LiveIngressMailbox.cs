using Bluestone.Signal.Live;

namespace Bluestone.Engine;

/// <summary>A preallocated bounded MPSC mailbox for one track's graph live-input source.</summary>
internal sealed class LiveIngressMailbox
{
    internal const int DefaultCapacity = 2048;
    private const int ProducerAttempts = 8;
    private readonly Slot[] _slots;
    private readonly int _mask;
    private readonly int _normalLimit;
    private long _write;
    private long _read;
    private long _state;
    private int _normalReservations;
    private int _active = 1;

    internal LiveIngressMailbox(Guid source, int capacity = DefaultCapacity, int releaseReserve = 128)
    {
        if (capacity < 2 || (capacity & (capacity - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be a power of two.");
        }

        if (releaseReserve < 1 || releaseReserve >= capacity)
        {
            throw new ArgumentOutOfRangeException(nameof(releaseReserve));
        }

        Source = source;
        _slots = new Slot[capacity];
        _mask = capacity - 1;
        _normalLimit = capacity - releaseReserve;
        for (var i = 0; i < _slots.Length; i++)
        {
            _slots[i].Sequence = i;
        }
    }

    internal Guid Source { get; }

    internal long State => Volatile.Read(ref _state);

    internal bool ReleasePending => (State & 1) != 0;

    internal bool IsEmpty => Volatile.Read(ref _read) == Volatile.Read(ref _write);

    /// <summary>Enqueues a validated channel event without allocation, locks, or waiting.</summary>
    internal bool TryWrite(byte status, byte data1, byte data2, TimeSpan timestamp)
    {
        if (Volatile.Read(ref _active) == 0)
        {
            return false;
        }

        if (!LiveEvent.TryFromMidi(0, status, data1, data2, out var live))
        {
            return false;
        }

        var release = IsRelease(status, data1, data2, live);
        var state = State;
        if ((state & 1) != 0)
        {
            return release;
        }

        var reservedNormal = false;
        if (!release)
        {
            if (!TryReserveNormal())
            {
                return false;
            }

            reservedNormal = true;
        }

        if (Volatile.Read(ref _active) == 0)
        {
            if (reservedNormal)
            {
                Interlocked.Decrement(ref _normalReservations);
            }

            return false;
        }

        for (var attempt = 0; attempt < ProducerAttempts; attempt++)
        {
            var position = Volatile.Read(ref _write);
            ref var slot = ref _slots[(int)(position & _mask)];
            var difference = Volatile.Read(ref slot.Sequence) - position;
            if (difference == 0)
            {
                if (Interlocked.CompareExchange(ref _write, position + 1, position) == position)
                {
                    slot.Event = new LiveIngressEvent(Source, timestamp.Ticks, position + 1, state, status, data1, data2, release);
                    Volatile.Write(ref slot.Sequence, position + 1);
                    return true;
                }
            }
            else if (difference < 0)
            {
                break;
            }
        }

        if (reservedNormal)
        {
            Interlocked.Decrement(ref _normalReservations);
        }

        if (release)
        {
            LatchReleaseAll();
            return true;
        }

        return false;
    }

    /// <summary>The graph's single consumer; returns immediately when the next reserved slot is not ready.</summary>
    internal bool TryRead(out LiveIngressEvent liveEvent)
    {
        var position = Volatile.Read(ref _read);
        ref var slot = ref _slots[(int)(position & _mask)];
        if (Volatile.Read(ref slot.Sequence) != position + 1)
        {
            liveEvent = default;
            return false;
        }

        liveEvent = slot.Event;
        Volatile.Write(ref slot.Sequence, position + _slots.Length);
        Volatile.Write(ref _read, position + 1);
        if (!liveEvent.IsRelease)
        {
            Interlocked.Decrement(ref _normalReservations);
        }

        return true;
    }

    internal void CompleteRelease()
    {
        var state = State;
        if ((state & 1) != 0)
        {
            Interlocked.CompareExchange(ref _state, state & ~1L, state);
        }
    }

    internal void Activate() => Volatile.Write(ref _active, 1);

    internal void Retire()
    {
        Volatile.Write(ref _active, 0);
        Interlocked.Add(ref _state, 2);
    }

    internal void Panic() => LatchReleaseAll();

    private bool TryReserveNormal()
    {
        for (var attempt = 0; attempt < ProducerAttempts; attempt++)
        {
            var reserved = Volatile.Read(ref _normalReservations);
            if (reserved >= _normalLimit)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _normalReservations, reserved + 1, reserved) == reserved)
            {
                return true;
            }
        }

        return false;
    }

    private void LatchReleaseAll()
    {
        Interlocked.Add(ref _state, 2);
        Interlocked.Or(ref _state, 1);
    }

    private static bool IsRelease(byte status, byte data1, byte data2, in LiveEvent live) =>
        live.IsNoteOff || (status & 0xF0) == 0xB0 && ((data1 == 64 && data2 < 64) || data1 is 120 or 123);

    private struct Slot
    {
        public long Sequence;
        public LiveIngressEvent Event;
    }
}

internal readonly record struct LiveIngressEvent(
    Guid Source,
    long Timestamp,
    long Sequence,
    long State,
    byte Status,
    byte Data1,
    byte Data2,
    bool IsRelease);
