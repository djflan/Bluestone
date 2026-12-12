using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Audio.Plugins;

/// <summary>Takes a plugin node's output events, block by block (ADR 0056). Called on the audio thread: no allocation, locks, or logging.</summary>
public interface IPluginEventListener
{
    /// <summary>The events the source put out in the block of <paramref name="context"/>, at their sample offsets in it.</summary>
    void Receive(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events);
}

/// <summary>
/// Where a plugin node's output events go (ADR 0056): every listener (a route that starts at the junction after the
/// plugin) gets each block's events as the node renders it. Listeners are added and removed on control threads; the audio
/// thread reads the set without locking and allocates nothing. With <see cref="DelayBlocks"/> 1 the events of a block are
/// handed on at the next block instead, at the same offsets (the graph then compensates one block more).
/// </summary>
public sealed class PluginEventOutput
{
    internal sealed record Selection(IPluginEventListener[] Listeners, HashSet<IPluginEventListener> Membership);

    private Selection? _heldSelection;
    private readonly Lock _gate = new();
    private readonly PluginEvent[] _held;
    private IPluginEventListener[] _listeners = [];
    private int _heldCount;
    private AudioRenderContext _heldContext;
    private int _delayBlocks;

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

    /// <summary>Prepares a replacement for a single control owner. Serialize all writes and invalidate stale edits before applying.</summary>
    public Action PrepareReplace(IPluginEventListener? remove, IPluginEventListener? add)
    {
        var listeners = Volatile.Read(ref _listeners).Where(l => !ReferenceEquals(l, remove)).ToList();
        if (add is not null && !listeners.Any(l => ReferenceEquals(l, add)))
        {
            listeners.Add(add);
        }

        var next = listeners.ToArray();
        return () => Volatile.Write(ref _listeners, next);
    }

    /// <summary>
    /// Hands a block's events to every listener. Audio thread. With a delay, the block held from before goes out first,
    /// with the context it was put out in; when the delay is switched off, what is still held goes out before this block's
    /// events, so nothing (a note-off above all) is lost on the switch.
    /// </summary>
    public void Publish(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events) =>
        Publish(context, events, Volatile.Read(ref _delayBlocks));

    internal void Publish(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events, int delayBlocks, Selection? selection = null)
    {
        var listeners = selection?.Listeners ?? Volatile.Read(ref _listeners);
        var delayed = delayBlocks != 0;
        if (delayed || _heldCount > 0)
        {
            var held = _held.AsSpan(0, _heldCount);
            var heldContext = _heldContext.Frames > 0 ? _heldContext : context;
            foreach (var listener in listeners)
            {
                // A delayed block may cross a graph publication, but it may not start notes on a new binding.
                listener.Receive(heldContext, _heldSelection is null || _heldSelection.Membership.Contains(listener) ? held : []);
            }

            _heldCount = 0;
            _heldSelection = null;
        }

        if (!delayed)
        {
            foreach (var listener in listeners)
            {
                listener.Receive(context, events);
            }

            return;
        }

        _heldCount = Math.Min(events.Length, _held.Length);
        _heldContext = context;
        _heldSelection = selection;
        events[.._heldCount].CopyTo(_held);
    }
}
