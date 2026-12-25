using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Audio.Plugins;

/// <summary>Takes a plugin node's output events, block by block (ADR 0056). Called on the audio thread: no allocation, locks, or logging.</summary>
public interface IPluginEventListener
{
    /// <summary>The events the source put out in the block of <paramref name="context"/>, at their sample offsets in it.</summary>
    void Receive(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events);
}

/// <summary>
/// Where a plugin node's output events go outside the graph (ADR 0056): every listener (a route that starts at the
/// junction after the plugin) gets each block's events as the node renders it. Listeners are added and removed on control
/// threads; the audio thread reads the set without locking and allocates nothing. Inside the engine's graph, event wires
/// carry the events instead (ADR 0057).
/// </summary>
public sealed class PluginEventOutput
{
    internal sealed record Selection(IPluginEventListener[] Listeners, HashSet<IPluginEventListener> Membership);

    private readonly Lock _gate = new();
    private Selection _selection = new([], []);

    /// <param name="capacity">The most events one block holds.</param>
    public PluginEventOutput(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
    }

    /// <summary>Listeners now. Any thread.</summary>
    public int Count => Volatile.Read(ref _selection).Listeners.Length;

    internal Selection CurrentSelection => Volatile.Read(ref _selection);

    /// <summary>Adds a listener (once). Any thread; it hears the next block on.</summary>
    public void Add(IPluginEventListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_gate)
        {
            var current = _selection;
            if (Array.IndexOf(current.Listeners, listener) < 0)
            {
                Volatile.Write(ref _selection, Create([.. current.Listeners, listener]));
            }
        }
    }

    /// <summary>Removes a listener. Any thread; a block being handed on may still reach it.</summary>
    public void Remove(IPluginEventListener listener)
    {
        lock (_gate)
        {
            var current = _selection;
            if (Array.IndexOf(current.Listeners, listener) >= 0)
            {
                Volatile.Write(ref _selection, Create(current.Listeners.Where(l => !ReferenceEquals(l, listener)).ToArray()));
            }
        }
    }

    /// <summary>Prepares a replacement for a single control owner. Serialize all writes and invalidate stale edits before applying.</summary>
    public Action PrepareReplace(IPluginEventListener? remove, IPluginEventListener? add)
    {
        var listeners = Volatile.Read(ref _selection).Listeners.Where(l => !ReferenceEquals(l, remove)).ToList();
        if (add is not null && !listeners.Any(l => ReferenceEquals(l, add)))
        {
            listeners.Add(add);
        }

        var next = Create(listeners.ToArray());
        return () => Volatile.Write(ref _selection, next);
    }

    /// <summary>Hands a block's events to every listener. Audio thread.</summary>
    public void Publish(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events) => Publish(context, events, null);

    internal void Publish(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events, Selection? selection, Selection? currentSelection = null)
    {
        var listeners = (currentSelection ?? selection ?? Volatile.Read(ref _selection)).Listeners;
        foreach (var listener in listeners)
        {
            if (selection is null || selection.Membership.Contains(listener))
            {
                listener.Receive(context, events);
            }
        }
    }

    private static Selection Create(IPluginEventListener[] listeners) => new(listeners, [.. listeners]);
}
