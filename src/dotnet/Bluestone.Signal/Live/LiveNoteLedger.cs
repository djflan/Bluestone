namespace Bluestone.Signal.Live;

/// <summary>
/// What a route has sounded at its target (ADR 0056): note-ons counted per key (two overlapping note-ons of one key need
/// two releases) and the sustain pedal per channel. Every event is still sent as it comes; this only knows what a release
/// must end. One real-time thread at a time; allocates nothing.
/// </summary>
public sealed class LiveNoteLedger
{
    private const int Sustain = 64;
    private readonly byte[] _notes = new byte[LiveEvent.NoteSlots];
    private readonly bool[] _pedals = new bool[16];
    private int _sounding;
    private int _pedalsDown;

    /// <summary>Whether a note sounds or a pedal is down.</summary>
    /// <summary>Whether a note-off ends a note counted here (its key has a note-on not yet ended).</summary>
    public bool Sounds(in LiveEvent e) => _notes[e.NoteSlot] > 0;

    public bool Any => _sounding > 0 || _pedalsDown > 0;

    /// <summary>Records an event sent to the target.</summary>
    public void Track(in LiveEvent e)
    {
        if (e.IsNoteOn)
        {
            if (_notes[e.NoteSlot] < byte.MaxValue)
            {
                _notes[e.NoteSlot]++;
                _sounding++;
            }
        }
        else if (e.IsNoteOff)
        {
            if (_notes[e.NoteSlot] > 0)
            {
                _notes[e.NoteSlot]--;
                _sounding--;
            }
        }
        else if (e.Kind == LiveEventKind.ControlChange && e.Data1 == Sustain && e.Channel < 16)
        {
            var down = e.Data2 >= 64;
            if (down != _pedals[e.Channel])
            {
                _pedals[e.Channel] = down;
                _pedalsDown += down ? 1 : -1;
            }
        }
    }

    /// <summary>
    /// Ends what sounds, at <paramref name="tick"/>: the pedals up, then a note-off for every note-on not yet ended, into
    /// <paramref name="output"/> while <paramref name="room"/> lasts. True when everything was released; what did not fit
    /// is still owed.
    /// </summary>
    public bool Release(long tick, LiveEventBuffer output, int room)
    {
        ArgumentNullException.ThrowIfNull(output);
        for (var channel = 0; channel < _pedals.Length && _pedalsDown > 0; channel++)
        {
            if (_pedals[channel])
            {
                if (room-- <= 0)
                {
                    return false;
                }

                _pedals[channel] = false;
                _pedalsDown--;
                output.Add(new LiveEvent(tick, LiveEventKind.ControlChange, (byte)channel, Sustain, 0));
            }
        }

        for (var slot = 0; slot < _notes.Length && _sounding > 0; slot++)
        {
            while (_notes[slot] > 0)
            {
                if (room-- <= 0)
                {
                    return false;
                }

                _notes[slot]--;
                _sounding--;
                output.Add(LiveEvent.NoteOff(tick, slot >> 7, slot & 127));
            }
        }

        return true;
    }

    /// <summary>Adds everything this ledger holds to <paramref name="target"/> and forgets it here.</summary>
    public void MoveTo(LiveNoteLedger target)
    {
        ArgumentNullException.ThrowIfNull(target);
        for (var channel = 0; channel < _pedals.Length && _pedalsDown > 0; channel++)
        {
            if (_pedals[channel])
            {
                _pedals[channel] = false;
                _pedalsDown--;
                if (!target._pedals[channel])
                {
                    target._pedals[channel] = true;
                    target._pedalsDown++;
                }
            }
        }

        for (var slot = 0; slot < _notes.Length && _sounding > 0; slot++)
        {
            var notes = _notes[slot];
            if (notes > 0)
            {
                _notes[slot] = 0;
                _sounding -= notes;
                var moved = Math.Min(byte.MaxValue, target._notes[slot] + notes);
                target._sounding += moved - target._notes[slot];
                target._notes[slot] = (byte)moved;
            }
        }
    }

    /// <summary>Forgets everything (the target was released some other way).</summary>
    public void Clear()
    {
        Array.Clear(_notes);
        Array.Clear(_pedals);
        _sounding = 0;
        _pedalsDown = 0;
    }

    /// <summary>
    /// Where to stop keeping note-ons so <paramref name="events"/> fits in <paramref name="room"/>: the note-ons at or after
    /// the returned index are the ones to drop (the latest first), so releases and controllers are kept before new notes.
    /// <paramref name="events"/>.Length when everything fits.
    /// </summary>
    public static int NoteOnCut(ReadOnlySpan<LiveEvent> events, int room)
    {
        var excess = events.Length - Math.Max(0, room);
        var cut = events.Length;
        for (var i = events.Length - 1; i >= 0 && excess > 0; i--)
        {
            if (events[i].IsNoteOn)
            {
                cut = i;
                excess--;
            }
        }

        return cut;
    }
}
