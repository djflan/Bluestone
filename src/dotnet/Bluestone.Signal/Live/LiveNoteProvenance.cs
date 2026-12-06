namespace Bluestone.Signal.Live;

/// <summary>Restores note-source versions across a plugin stage that cannot carry Bluestone's event metadata.</summary>
public sealed class LiveNoteProvenance
{
    private readonly int[] _current = new int[LiveEvent.NoteSlots];
    private readonly int[] _stale = new int[LiveEvent.NoteSlots];
    private readonly int[] _retiredInputReleases = new int[LiveEvent.NoteSlots];
    private readonly bool[] _retiredInputTouched = new bool[LiveEvent.NoteSlots];
    private readonly ushort[] _retiredInputSlots = new ushort[LiveEvent.NoteSlots];
    private int _retiredInputSlotCount;
    private long _version;
    private bool _hasVersion;

    /// <summary>Observes the source generation entering this stage. Processing thread only.</summary>
    public void ObserveInput(ReadOnlySpan<LiveEvent> events)
    {
        for (var index = 0; index < _retiredInputSlotCount; index++)
        {
            var slot = _retiredInputSlots[index];
            _retiredInputReleases[slot] = 0;
            _retiredInputTouched[slot] = false;
        }

        _retiredInputSlotCount = 0;
        foreach (var e in events)
        {
            if (e.IsNoteOn && e.Data2 > 0 && e.Channel < 16 && e.Data1 < 128)
            {
                _retiredInputReleases[e.NoteSlot] = 0;
            }

            if (e.IsRetiredRelease && (e.IsNoteOff || e.IsNoteOn && e.Data2 == 0) && e.Channel < 16 && e.Data1 < 128)
            {
                var slot = e.NoteSlot;
                if (!_retiredInputTouched[slot])
                {
                    _retiredInputSlots[_retiredInputSlotCount++] = (ushort)slot;
                    _retiredInputTouched[slot] = true;
                }

                if (_retiredInputReleases[slot] < int.MaxValue)
                {
                    _retiredInputReleases[slot]++;
                }
            }

            if (e.HasSourceVersion && (!_hasVersion || e.SourceVersion > _version))
            {
                RetireGeneration();
                _version = e.SourceVersion;
                _hasVersion = true;
            }
        }
    }

    /// <summary>Attaches the current source generation to a plugin output note event. Processing thread only.</summary>
    public LiveEvent Annotate(in LiveEvent e)
    {
        if (e.Kind == LiveEventKind.ControlChange && e.Data1 is 120 or 123 && e.Channel < 16)
        {
            var start = e.Channel * 128;
            Array.Clear(_current, start, 128);
            Array.Clear(_stale, start, 128);
            return e;
        }

        var isRelease = e.IsNoteOff || e.IsNoteOn && e.Data2 == 0;
        if (!_hasVersion || (!e.IsNoteOn && !e.IsNoteOff) || e.Channel >= 16 || e.Data1 >= 128)
        {
            return e;
        }

        var slot = e.NoteSlot;
        if (e.IsNoteOn && e.Data2 > 0)
        {
            if (_current[slot] < int.MaxValue)
            {
                _current[slot]++;
            }

            return e with { SourceVersion = _version, HasSourceVersion = true, IsRetiredRelease = false };
        }

        if (!isRelease)
        {
            return e;
        }

        if (e.IsRetiredRelease || _retiredInputReleases[slot] > 0)
        {
            if (_retiredInputReleases[slot] > 0)
            {
                _retiredInputReleases[slot]--;
            }

            if (_stale[slot] > 0)
            {
                _stale[slot]--;
            }

            return e with { SourceVersion = _version, HasSourceVersion = true, IsRetiredRelease = true };
        }

        if (_current[slot] > 0)
        {
            _current[slot]--;
            return e with { SourceVersion = _version, HasSourceVersion = true, IsRetiredRelease = false };
        }

        if (_stale[slot] > 0)
        {
            _stale[slot]--;
            return e with { SourceVersion = _version, HasSourceVersion = true, IsRetiredRelease = true };
        }

        return e with { SourceVersion = _version, HasSourceVersion = true, IsRetiredRelease = false };
    }

    /// <summary>Annotates events appended since <paramref name="start"/>. Processing thread only.</summary>
    public void AnnotateRange(LiveEventBuffer output, int start)
    {
        ArgumentNullException.ThrowIfNull(output);
        if ((uint)start > (uint)output.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(start));
        }

        for (var index = start; index < output.Count; index++)
        {
            output.Replace(index, Annotate(output[index]));
        }
    }

    /// <summary>Forgets all generations and note counts. Processing thread only.</summary>
    public void Reset()
    {
        Array.Clear(_current);
        Array.Clear(_stale);
        Array.Clear(_retiredInputReleases);
        Array.Clear(_retiredInputTouched);
        Array.Clear(_retiredInputSlots);
        _retiredInputSlotCount = 0;
        _version = 0;
        _hasVersion = false;
    }

    private void RetireGeneration()
    {
        for (var slot = 0; slot < _current.Length; slot++)
        {
            _stale[slot] = (int)Math.Min(int.MaxValue, (long)_stale[slot] + _current[slot]);
            _current[slot] = 0;
        }
    }
}
