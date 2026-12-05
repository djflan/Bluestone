namespace Bluestone.Signal.Live;

/// <summary>
/// What a live stage that can fail (a plugin MIDI effect, ADR 0056) has put out and not ended, and the releases it still
/// owes: notes counted per key and sustain pedals per channel (<see cref="LiveNoteLedger"/>). Releasing moves everything
/// sounding into what is owed and puts out as much of it as the output buffer has room for; the rest stays owed and goes
/// out first at the next block, whether the stage runs or fails then, so nothing it started can hang and nothing it starts
/// after recovering is cut. One real-time thread at a time; allocates nothing.
/// </summary>
public sealed class LiveReleaseLedger
{
    private readonly LiveNoteLedger _sounding = new();
    private readonly LiveNoteLedger _owed = new();

    /// <summary>Whether releases are still owed.</summary>
    public bool Owes => _owed.Any;

    /// <summary>Records an event the stage put out.</summary>
    public void Track(in LiveEvent e) => _sounding.Track(e);

    /// <summary>Releases everything the stage put out and has not ended, at <paramref name="tick"/>, as room allows.</summary>
    public void ReleaseAll(long tick, LiveEventBuffer output)
    {
        _sounding.MoveTo(_owed);
        ReleaseOwed(tick, output);
    }

    /// <summary>Puts out the releases still owed, at <paramref name="tick"/>, as room allows.</summary>
    public void ReleaseOwed(long tick, LiveEventBuffer output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (_owed.Any)
        {
            _owed.Release(tick, output, output.Capacity - output.Count);
        }
    }
}
