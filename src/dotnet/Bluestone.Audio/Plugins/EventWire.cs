using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Audio.Plugins;

/// <summary>
/// One event wire's delivery state at its consumer (ADR 0057): the notes and sustain pedals the wire has started at the
/// consumer and not yet ended, counted per key. A wire is identified by its two node objects, so it lives as long as
/// both do, across graph publications. When the wire goes (removed, rebound to another node object, or refused for
/// closing a loop), or a release could not be delivered, the consumer releases what the wire still holds before
/// anything else it is given. Written only by the executor that renders the consumer; allocation-free.
/// </summary>
public sealed class EventWire
{
    private const int NoteSlots = 16 * 128;
    private const int Sustain = 64;
    private readonly byte[] _notes = new byte[NoteSlots];
    private readonly bool[] _pedals = new bool[16];
    private int _held;
    private int _releaseOwed;
    private int _sealed;
    private int _transferPending;
    private long _dropped;

    /// <param name="source">The node whose output events the wire carries.</param>
    /// <param name="consumer">The node whose input the wire feeds.</param>
    public EventWire(AudioNode source, AudioNode consumer)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        Consumer = consumer ?? throw new ArgumentNullException(nameof(consumer));
    }

    public AudioNode Source { get; }

    public AudioNode Consumer { get; }

    /// <summary>Events the wire could not deliver (the consumer's input was full, or a release was owed). Any thread.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>
    /// Whether the wire holds nothing at its consumer, owes no release, and can hold nothing again: a graph that no
    /// longer carries it has rendered its consumer, so no older graph still rendering can deliver on it. Any thread.
    /// </summary>
    public bool IsQuiet => Volatile.Read(ref _sealed) != 0 && Volatile.Read(ref _held) == 0 && Volatile.Read(ref _releaseOwed) == 0;

    /// <summary>A graph that retired the wire renders its consumer: nothing delivers on it after this. Executor thread.</summary>
    internal void Seal() => Volatile.Write(ref _sealed, 1);

    /// <summary>Whether a prepared successor graph will take this wire's state after its readers have retired.</summary>
    internal bool TransferPending => Volatile.Read(ref _transferPending) != 0;

    internal void MarkTransferPending() => Volatile.Write(ref _transferPending, 1);

    internal void CancelTransfer() => Volatile.Write(ref _transferPending, 0);

    /// <summary>Moves held state to the successor wire after the predecessor's render fence completes.</summary>
    internal void TransferHeldStateTo(EventWire successor)
    {
        _notes.CopyTo(successor._notes, 0);
        _pedals.CopyTo(successor._pedals, 0);
        Volatile.Write(ref successor._held, Volatile.Read(ref _held));
        Volatile.Write(ref successor._releaseOwed,
            Volatile.Read(ref _releaseOwed) | Volatile.Read(ref successor._releaseOwed));
        Array.Clear(_notes);
        Array.Clear(_pedals);
        Volatile.Write(ref _held, 0);
        Volatile.Write(ref _releaseOwed, 0);
        Volatile.Write(ref _sealed, 1);
        Volatile.Write(ref _transferPending, 0);
    }

    /// <summary>Whether a release is owed: the wire delivers nothing new until it has released what it holds.</summary>
    internal bool ReleaseOwed => _releaseOwed != 0;

    /// <summary>Counts an event delivered to the consumer.</summary>
    internal void Track(in PluginEvent e)
    {
        if (e.Channel >= 16)
        {
            return;
        }

        if (e.Kind is PluginEventKind.NoteOn or PluginEventKind.NoteOff && e.Data1 < 128)
        {
            var slot = PluginSchedule.SlotOf(e);
            if (PluginSchedule.IsNoteOn(e))
            {
                if (_notes[slot] < byte.MaxValue)
                {
                    _notes[slot]++;
                    Volatile.Write(ref _held, _held + 1);
                }
            }
            else if (_notes[slot] > 0)
            {
                _notes[slot]--;
                Volatile.Write(ref _held, _held - 1);
            }
        }
        else if (e.Kind == PluginEventKind.ControlChange && e.Data1 == Sustain)
        {
            var down = e.Data2 >= 64;
            if (down != _pedals[e.Channel])
            {
                _pedals[e.Channel] = down;
                Volatile.Write(ref _held, _held + (down ? 1 : -1));
            }
        }
    }

    /// <summary>A note-off or pedal-up could not be delivered: release everything the wire holds before it delivers again.</summary>
    internal void LatchRelease() => Volatile.Write(ref _releaseOwed, 1);

    internal void Drop() => Interlocked.Increment(ref _dropped);

    /// <summary>
    /// Writes, at offset 0, sustain-up for each pedal the wire holds down and a note-off for each note it started and has
    /// not ended, as far as <paramref name="into"/> holds them; returns how many. What does not fit stays owed.
    /// </summary>
    internal int Release(Span<PluginEvent> into)
    {
        var count = 0;
        for (var channel = 0; channel < _pedals.Length && _held > 0 && count < into.Length; channel++)
        {
            if (_pedals[channel])
            {
                _pedals[channel] = false;
                Volatile.Write(ref _held, _held - 1);
                into[count++] = PluginEvent.ControlChange(0, channel, Sustain, 0);
            }
        }

        for (var slot = 0; slot < NoteSlots && _held > 0 && count < into.Length; slot++)
        {
            while (_notes[slot] > 0 && count < into.Length)
            {
                _notes[slot]--;
                Volatile.Write(ref _held, _held - 1);
                into[count++] = PluginEvent.NoteOff(0, slot >> 7, slot & 127);
            }
        }

        if (_held == 0)
        {
            Volatile.Write(ref _releaseOwed, 0);
        }
        else
        {
            Volatile.Write(ref _releaseOwed, 1);
        }

        return count;
    }

    /// <summary>A note-off, or the sustain pedal coming up: losing either leaves something sounding.</summary>
    internal static bool EndsSomething(in PluginEvent e) =>
        e.Kind == PluginEventKind.NoteOff
        || (e.Kind == PluginEventKind.NoteOn && e.Data2 == 0)
        || (e.Kind == PluginEventKind.ControlChange && e.Data1 == Sustain && e.Data2 < 64);
}
