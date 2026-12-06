using System.Diagnostics;
using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Audio.Plugins;

/// <summary>Takes a plugin node's output events, block by block (ADR 0056). Called on the audio thread: no allocation, locks, or logging.</summary>
public interface IPluginEventListener
{
    /// <summary>The events the source put out in the block of <paramref name="context"/>, at their sample offsets in it.</summary>
    void Receive(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events);

    /// <summary>
    /// The events and source failure generation, with the leading retired releases identified. Existing listeners need
    /// only implement <see cref="Receive(in AudioRenderContext, ReadOnlySpan{PluginEvent})"/>.
    /// </summary>
    void Receive(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events, long failureVersion, int retiredReleaseCount) =>
        Receive(context, events);
}

/// <summary>
/// Where a plugin node's output events go (ADR 0056): every listener (a route that starts at the junction after the
/// plugin) gets each block's events as the node renders it. Listeners are added and removed on control threads; the audio
/// thread reads the set without locking and allocates nothing. With <see cref="DelayBlocks"/> 1 the events of a block are
/// handed on at the next block instead, at the same offsets (the graph then compensates one block more).
/// </summary>
public sealed class PluginEventOutput
{
    private readonly Lock _gate = new();
    private readonly PluginEvent[] _held;
    private IPluginEventListener[] _listeners = [];
    private int _heldCount;
    private int _heldRetiredReleaseCount;
    private long _heldFailureVersion;
    private AudioRenderContext _heldContext;
    private int _delayBlocks;
    private readonly int[] _notes = new int[16 * 128];
    private readonly int[] _staleNotes = new int[16 * 128];
    private long _noteCount;
    private int _notesHeld;
    private long _publishedAt;
    private long _failureVersion;
    private int _available = 1;
    private int _clearNotesOnNextPublish;

    /// <summary>Whether the source delivered its latest block. Read without locking.</summary>
    public bool IsAvailable => Volatile.Read(ref _available) != 0;

    /// <summary>
    /// Changes when the source becomes unavailable, preserving failures that recover before a route observes them.
    /// </summary>
    public long FailureVersion => Volatile.Read(ref _failureVersion);

    /// <summary>Notes handed to listeners and not ended, counted per channel/key. Readable without locks.</summary>
    public bool NotesHeld => HasHeldNotes(Stopwatch.GetTimestamp());

    internal bool HasHeldNotes(long timestamp) =>
        Volatile.Read(ref _notesHeld) != 0 && Volatile.Read(ref _publishedAt) is var published && published != 0
        && Stopwatch.GetElapsedTime(published, timestamp) <= TimeSpan.FromMilliseconds(250);

    /// <param name="capacity">The most events one block holds.</param>
    public PluginEventOutput(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        _held = new PluginEvent[capacity];
    }

    /// <summary>Listeners now. Any thread.</summary>
    public int Count => Volatile.Read(ref _listeners).Length;

    /// <summary>0: events are handed on in the block they are put out; 1: at the next block. Any thread.</summary>
    public int DelayBlocks
    {
        get => Volatile.Read(ref _delayBlocks);
        set => Volatile.Write(ref _delayBlocks, Math.Clamp(value, 0, 1));
    }

    /// <summary>Adds a listener (once). Any thread; it hears the next block on.</summary>
    public void Add(IPluginEventListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_gate)
        {
            if (Array.IndexOf(_listeners, listener) < 0)
            {
                Volatile.Write(ref _listeners, [.. _listeners, listener]);
            }
        }
    }

    /// <summary>Removes a listener. Any thread; a block being handed on may still reach it.</summary>
    public void Remove(IPluginEventListener listener)
    {
        lock (_gate)
        {
            if (Array.IndexOf(_listeners, listener) >= 0)
            {
                Volatile.Write(ref _listeners, [.. _listeners.Where(l => !ReferenceEquals(l, listener))]);
            }
        }
    }

    /// <summary>
    /// Hands a block's events to every listener. Audio thread. With a delay, the block held from before goes out first,
    /// with the context it was put out in; when the delay is switched off, what is still held goes out before this block's
    /// events, so nothing (a note-off above all) is lost on the switch.
    /// </summary>
    public void Publish(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events)
        => Publish(context, events, retiredReleaseCount: 0, retireGeneration: false, available: true);

    internal void Publish(
        in AudioRenderContext context,
        ReadOnlySpan<PluginEvent> events,
        int retiredReleaseCount,
        bool retireGeneration,
        bool available)
    {
        if (Interlocked.Exchange(ref _clearNotesOnNextPublish, 0) != 0)
        {
            Array.Clear(_notes);
            Array.Clear(_staleNotes);
            _noteCount = 0;
            Volatile.Write(ref _notesHeld, 0);

            // Pending note-ons belong to the old activation; releases still need to reach listeners.
            var kept = _heldRetiredReleaseCount;
            for (var i = kept; i < _heldCount; i++)
            {
                var e = _held[i];
                if (e.Kind != PluginEventKind.NoteOn || e.Data2 == 0)
                {
                    _held[kept++] = e;
                }
            }

            _heldCount = kept;
        }

        if (available)
        {
            Volatile.Write(ref _available, 1);
        }

        var failureVersion = FailureVersion;
        Volatile.Write(ref _publishedAt, Stopwatch.GetTimestamp());
        var listeners = Volatile.Read(ref _listeners);
        var delayed = Volatile.Read(ref _delayBlocks) != 0;
        if (delayed || _heldCount > 0)
        {
            var held = _held.AsSpan(0, _heldCount);
            var heldContext = _heldContext.Frames > 0 ? _heldContext : context;
            TrackNotes(held, _heldRetiredReleaseCount);
            foreach (var listener in listeners)
            {
                listener.Receive(heldContext, held, _heldFailureVersion, _heldRetiredReleaseCount);
            }

            _heldCount = 0;
            _heldRetiredReleaseCount = 0;
        }

        if (retireGeneration)
        {
            RetireGeneration();
        }

        if (!delayed)
        {
            TrackNotes(events, retiredReleaseCount);
            foreach (var listener in listeners)
            {
                listener.Receive(context, events, failureVersion, retiredReleaseCount);
            }

            return;
        }

        _heldCount = Math.Min(events.Length, _held.Length);
        _heldRetiredReleaseCount = Math.Min(retiredReleaseCount, _heldCount);
        _heldFailureVersion = failureVersion;
        _heldContext = context;
        events[.._heldCount].CopyTo(_held);
    }

    internal void ClearNotesOnNextPublish() => Interlocked.Exchange(ref _clearNotesOnNextPublish, 1);

    // Moves the notes sounding now into the failed generation's release debt, before the failure's releases go out, so
    // those releases (and any owed into later blocks) cannot end notes from a recovered generation.
    internal void RetireGeneration()
    {
        for (var slot = 0; slot < _notes.Length; slot++)
        {
            // PluginNode's release ledger owes at most byte.MaxValue releases per key; more debt would swallow new releases.
            _staleNotes[slot] = Math.Min(byte.MaxValue, _staleNotes[slot] + _notes[slot]);
            _notes[slot] = 0;
        }

        _noteCount = 0;
        Volatile.Write(ref _notesHeld, 0);
    }

    // The render thread declares failure independently of the bounded release ledger.
    internal void MarkUnavailable()
    {
        if (Interlocked.Exchange(ref _available, 0) != 0)
        {
            Interlocked.Increment(ref _failureVersion);
        }
    }

    private void TrackNotes(ReadOnlySpan<PluginEvent> events, int retiredReleaseCount)
    {
        var index = 0;
        foreach (var e in events)
        {
            var retiredRelease = index++ < retiredReleaseCount;
            if (e.Channel >= 16 || e.Data1 >= 128)
            {
                continue;
            }

            var slot = (e.Channel * 128) + e.Data1;
            if (e.Kind == PluginEventKind.NoteOn && e.Data2 > 0 && _notes[slot] < int.MaxValue)
            {
                _notes[slot]++;
                _noteCount++;
            }
            else if (e.Kind == PluginEventKind.NoteOff || e.Kind == PluginEventKind.NoteOn && e.Data2 == 0)
            {
                if (retiredRelease)
                {
                    if (_staleNotes[slot] > 0)
                    {
                        _staleNotes[slot]--;
                    }
                }
                else if (_notes[slot] > 0)
                {
                    _notes[slot]--;
                    _noteCount--;
                }
            }
            else if (e.Kind == PluginEventKind.ControlChange && e.Data1 is 120 or 123)
            {
                var start = e.Channel * 128;
                for (var key = start; key < start + 128; key++)
                {
                    _noteCount -= _notes[key];
                    _notes[key] = 0;
                    _staleNotes[key] = 0;
                }
            }
        }

        Volatile.Write(ref _notesHeld, _noteCount > 0 ? 1 : 0);
    }
}
