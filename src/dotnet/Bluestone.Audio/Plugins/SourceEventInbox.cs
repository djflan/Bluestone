using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Audio.Plugins;

/// <summary>
/// What a run-time source (ADR 0056) put out in the block being rendered, held for a route into a plugin instrument until
/// that instrument renders the block (the graph renders the source first). Each block's events are written under the
/// binding generation the route listened with, and also retain their source-failure generation and retired-release state;
/// taking returns only those of the binding generation the route is on now,
/// so nothing a retired binding queued is played after the route moved on. When the block holds more than the capacity,
/// note-ons are dropped before anything else; when even a note-off or a sustain release cannot be kept, taking reports it so the
/// route releases what it sounds. Written and read on the audio thread only; allocates nothing.
/// </summary>
public sealed class SourceEventInbox
{
    private readonly PluginEvent[] _events;
    private readonly long[] _sourceVersions;
    private readonly bool[] _retiredReleases;
    private int _count;
    private int _generation;
    private bool _received;
    private long _receivedVersion;
    private bool _lostRelease;
    private long _dropped;

    public SourceEventInbox(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _events = new PluginEvent[capacity];
        _sourceVersions = new long[capacity];
        _retiredReleases = new bool[capacity];
    }

    /// <summary>Events dropped because a block held more than the capacity.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Adds a block's events, written under binding <paramref name="generation"/>. The audio thread.</summary>
    public void Write(int generation, ReadOnlySpan<PluginEvent> events)
        => Write(generation, sourceVersion: 0, events, retiredReleaseCount: 0);

    /// <summary>Adds events with their source-output version and retired-release prefix. The audio thread.</summary>
    public void Write(int generation, long sourceVersion, ReadOnlySpan<PluginEvent> events, int retiredReleaseCount)
    {
        if (generation != _generation)
        {
            _count = 0;
            _lostRelease = false;
            _generation = generation;
        }

        _received = true;
        _receivedVersion = sourceVersion;
        for (var index = 0; index < events.Length; index++)
        {
            var e = events[index];
            if (_count < _events.Length)
            {
                _events[_count] = e;
                _sourceVersions[_count] = sourceVersion;
                _retiredReleases[_count] = index < retiredReleaseCount;
                _count++;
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
        => Take(generation, sourceVersion: 0, out received, out lostRelease);

    /// <summary>
    /// Takes events in publication order and reports whether a block arrived in the current source-output version and
    /// whether a release was lost. Retired bindings are discarded. The audio thread.
    /// </summary>
    public ReadOnlySpan<PluginEvent> Take(int generation, long sourceVersion, out bool received, out bool lostRelease)
    {
        var count = generation == _generation ? _count : 0;
        received = _received && generation == _generation && _receivedVersion == sourceVersion;
        lostRelease = _lostRelease && generation == _generation;
        _count = 0;
        _received = false;
        _lostRelease = false;
        return _events.AsSpan(0, count);
    }

    /// <summary>Whether the event at <paramref name="index"/> is a release owed by an earlier source-output generation.</summary>
    public bool IsRetiredRelease(int index) => (uint)index < (uint)_events.Length && _retiredReleases[index];

    /// <summary>The source failure version written with the event at <paramref name="index"/>.</summary>
    public long SourceVersionAt(int index) => (uint)index < (uint)_events.Length ? _sourceVersions[index] : 0;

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
                _sourceVersions.AsSpan(i + 1, _count - i - 1).CopyTo(_sourceVersions.AsSpan(i));
                _retiredReleases.AsSpan(i + 1, _count - i - 1).CopyTo(_retiredReleases.AsSpan(i));
                _count--;
                return true;
            }
        }

        return false;
    }
}
