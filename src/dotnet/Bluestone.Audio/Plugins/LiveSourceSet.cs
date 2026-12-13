using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Audio.Plugins;

/// <summary>
/// Every live source playing one plugin instrument (ADR 0035): each track whose live route ends at the instrument, so
/// several tracks can play it at once. Sources are added and removed on control threads; the audio thread renders all
/// of them, in the order they were added, and releases what a removed source sounds at its next block. The audio
/// thread allocates nothing.
/// </summary>
public sealed class LiveSourceSet : ILiveEventSource
{
    private readonly Lock _gate = new();
    private Selection _selection = new([], 0);

    // Audio thread: the sources it rendered last.
    private Selection _active = new([], 0);
    private Selection? _pendingSelection;
    private int _releaseIndex;
    private long _observed;
    private bool _detached;

    /// <summary>Sources in the set. Any thread.</summary>
    public int Count => Volatile.Read(ref _selection).Sources.Length;

    /// <summary>Adds a source (once). Any thread; the audio thread renders it from its next block.</summary>
    public void Add(ILiveEventSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (_gate)
        {
            var selection = _selection;
            if (Array.IndexOf(selection.Sources, source) < 0)
            {
                Volatile.Write(ref _selection, new Selection([.. selection.Sources, source], selection.Version + 1));
            }
        }
    }

    /// <summary>Removes a source. Any thread; at its next block the audio thread asks it to release what it sounds.</summary>
    public void Remove(ILiveEventSource source) => RemoveAndTrack(source);

    /// <summary>A fence signaled after the executor has observed the removal and called the source's release, if active.</summary>
    public Retirement RemoveAndTrack(ILiveEventSource source)
    {
        lock (_gate)
        {
            var selection = _selection;
            if (Array.IndexOf(selection.Sources, source) >= 0)
            {
                selection = new Selection([.. selection.Sources.Where(s => !ReferenceEquals(s, source))], selection.Version + 1);
                Volatile.Write(ref _selection, selection);
            }

            return new Retirement(this, selection.Version);
        }
    }

    /// <summary>Prepares a replacement for a single control owner. Serialize all writes and invalidate stale edits before applying.</summary>
    public (Action Commit, Retirement Retirement) PrepareReplace(ILiveEventSource? remove, ILiveEventSource? add)
    {
        var old = Volatile.Read(ref _selection);
        var sources = old.Sources.Where(s => !ReferenceEquals(s, remove)).ToList();
        if (add is not null && !sources.Any(s => ReferenceEquals(s, add)))
        {
            sources.Add(add);
        }

        var next = new Selection([.. sources], old.Version + 1);
        return (() => Volatile.Write(ref _selection, next), new Retirement(this, next.Version));
    }

    public int Render(in AudioRenderContext context, Span<PluginEvent> events)
        => Render(Volatile.Read(ref _selection), context, events);

    internal int Render(Selection selection, in AudioRenderContext context, Span<PluginEvent> events)
    {
        var count = 0;
        if (_pendingSelection is null && !ReferenceEquals(selection, _active))
        {
            _pendingSelection = selection;
        }

        if (_pendingSelection is { } pending)
        {
            for (var i = _releaseIndex; i < _active.Sources.Length; i++)
            {
                var identity = (_active.Identities ?? _active.Sources)[i];
                var retained = pending.Membership?.Contains(identity) ?? Array.IndexOf(pending.Sources, identity) >= 0;
                if (retained)
                {
                    _releaseIndex = i + 1;
                    continue;
                }

                if (events.Length > 0 && count == events.Length)
                {
                    return count;
                }

                var source = _active.Sources[i];
                count += source.Release(events[count..]);
                if (source is IReleaseProgress { ReleasePending: true })
                {
                    _releaseIndex = i;
                    return RenderRetained(selection, context, events, count);
                }

                _releaseIndex = i + 1;
            }

            _active = pending;
            _pendingSelection = null;
            _releaseIndex = 0;
            Volatile.Write(ref _observed, pending.Version);
            if (!ReferenceEquals(pending, selection))
            {
                return count;
            }

        }

        foreach (var source in selection.Sources)
        {
            count += source.Render(context, events[count..]);
        }

        return count;
    }

    private int RenderRetained(Selection selection, in AudioRenderContext context, Span<PluginEvent> events, int count)
    {
        if (count == events.Length)
        {
            return count;
        }

        var activeIdentities = _active.Identities ?? _active.Sources;
        var currentIdentities = selection.Identities ?? selection.Sources;
        for (var i = 0; i < selection.Sources.Length && count < events.Length; i++)
        {
            var identity = currentIdentities[i];
            var retained = _active.Membership?.Contains(identity) ?? Array.IndexOf(activeIdentities, identity) >= 0;
            if (retained)
            {
                count += selection.Sources[i].Render(context, events[count..]);
            }
        }

        return count;
    }

    public int Release(Span<PluginEvent> events)
    {
        var selection = Volatile.Read(ref _selection);
        var count = 0;
        foreach (var source in _active.Sources)
        {
            count += source.Release(events[count..]);
        }

        _active = Empty;
        _pendingSelection = null;
        _releaseIndex = 0;
        Volatile.Write(ref _observed, selection.Version);
        return count;
    }

    // The node was removed from the graph. Advance at most one old binding per callback and leave its
    // ownership fence to the caller, which must also wait for delivery at the old destination.
    internal int DrainOne(ref int index, Span<PluginEvent> events, out bool done)
    {
        var sources = _active.Sources;
        var count = 0;
        if (index < sources.Length)
        {
            var source = sources[index];
            count = source.Release(events);
            if (source is not IReleaseProgress { ReleasePending: true })
            {
                index++;
            }
        }

        done = index >= sources.Length;
        if (done)
        {
            _active = Empty;
        }

        return count;
    }

    internal interface IReleaseProgress
    {
        bool ReleasePending { get; }
    }

    private static readonly Selection Empty = new([], 0);

    // The destination's last reader and release job have completed. This tracker is specific to one binding era.
    internal void CompleteDetach() => Volatile.Write(ref _detached, true);

    // The legacy adapter may reuse its set, so acknowledge only the selections that precede this notification.
    internal void CompleteLegacyDetach() => Volatile.Write(ref _observed, Volatile.Read(ref _selection).Version);

    internal sealed record Selection(ILiveEventSource[] Sources, long Version,
        ILiveEventSource[]? Identities = null, HashSet<ILiveEventSource>? Membership = null);

    public readonly struct Retirement
    {
        private readonly LiveSourceSet _set;
        private readonly long _version;

        internal Retirement(LiveSourceSet set, long version)
        {
            _set = set;
            _version = version;
        }

        public bool IsComplete => _set is null || Volatile.Read(ref _set._detached) || Volatile.Read(ref _set._observed) >= _version;
    }
}
