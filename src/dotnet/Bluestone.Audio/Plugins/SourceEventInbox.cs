using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Audio.Plugins;

/// <summary>
/// What a run-time source (ADR 0056) put out in the block being rendered, held for a route into a plugin instrument until
/// that instrument renders the block (the graph renders the source first). Each block's events are written under the
/// binding generation the route listened with; <see cref="Take"/> gives only those of the generation the route is on now,
/// so nothing a retired binding queued is played after the route moved on. When the block holds more than the capacity,
/// note-ons are dropped before anything else; when even a note-off or a sustain release cannot be kept, <see cref="Take"/> reports it so the
/// route releases what it sounds. Written and read on the audio thread only; allocates nothing.
/// </summary>
public sealed class SourceEventInbox
{
    private readonly PluginEvent[] _events;
    private int _count;
    private int _generation;
    private bool _received;
    private bool _lostRelease;
    private long _dropped;

    public SourceEventInbox(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _events = new PluginEvent[capacity];
    }

    /// <summary>Events dropped because a block held more than the capacity.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Adds a block's events, written under binding <paramref name="generation"/>. The audio thread.</summary>
    public void Write(int generation, ReadOnlySpan<PluginEvent> events)
    {
        if (generation != _generation)
        {
            _count = 0;
            _lostRelease = false;
            _generation = generation;
        }

        _received = true;
        foreach (var e in events)
        {
            if (_count < _events.Length)
            {
                _events[_count++] = e;
                continue;
            }

            Interlocked.Increment(ref _dropped);
            if (e.Kind != PluginEventKind.NoteOn && RemoveLastNoteOn())
            {
                _events[_count++] = e;
            }
            else if (EndsSomething(e))
            {
                _lostRelease = true;
            }
        }
    }

    /// <summary>
    /// The events written under <paramref name="generation"/> since the last call (nothing from another generation), whether
    /// the source handed on a block at all, and whether a note-off or sustain release was lost. Empties the inbox. The audio thread.
    /// </summary>
    public ReadOnlySpan<PluginEvent> Take(int generation, out bool received, out bool lostRelease)
    {
        var pending = Peek(generation, out received, out lostRelease);
        _count = 0;
        _received = false;
        _lostRelease = false;
        return pending;
    }

    /// <summary>Inspects pending events without consuming them. The audio thread.</summary>
    public ReadOnlySpan<PluginEvent> Peek(int generation, out bool received, out bool lostRelease)
    {
        var count = generation == _generation ? _count : 0;
        received = _received && generation == _generation;
        lostRelease = _lostRelease && generation == _generation;
        return _events.AsSpan(0, count);
    }

    /// <summary>Acknowledges the observed overflow release without consuming queued events. The audio thread.</summary>
    public void AcknowledgeLostRelease(int generation)
    {
        if (generation == _generation)
        {
            _lostRelease = false;
        }
    }

    // A note-off, or the sustain pedal coming up: losing either leaves something sounding.
    private static bool EndsSomething(in PluginEvent e) =>
        e.Kind == PluginEventKind.NoteOff || (e.Kind == PluginEventKind.ControlChange && e.Data1 == 64 && e.Data2 < 64);

    private bool RemoveLastNoteOn()
    {
        for (var i = _count - 1; i >= 0; i--)
        {
            if (_events[i].Kind == PluginEventKind.NoteOn)
            {
                _events.AsSpan(i + 1, _count - i - 1).CopyTo(_events.AsSpan(i));
                _count--;
                return true;
            }
        }

        return false;
    }
}
