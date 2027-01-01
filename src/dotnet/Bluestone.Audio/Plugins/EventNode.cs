using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Audio.Plugins;

/// <summary>
/// A node that only processes events (ADR 0057): a built-in event device, a connection's channel mapping, or a silent
/// stand-in for a plugin effect that cannot run. It makes no audio. Each block the graph gathers what its event wires
/// bring, in the same block, and the node puts out its result for the wires after it. Rendering allocates nothing.
/// </summary>
public abstract class EventNode : AudioNode
{
    private readonly PluginEvent[] _input;
    private readonly PluginEvent[] _output;
    private readonly PluginEvent[] _handoffEvents;
    private readonly PluginEvent[] _handoffScratchEvents;
    private readonly EventWire?[] _handoffWires;
    private readonly EventWire?[] _handoffScratchWires;
    private int _handoffEventCount;
    private EventNodeStateHandoff? _handoff;

    /// <param name="name">For diagnostics.</param>
    /// <param name="capacity">The most events one block takes in and puts out.</param>
    protected EventNode(string name, int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        Name = name ?? throw new ArgumentNullException(nameof(name));
        _input = new PluginEvent[capacity];
        _output = new PluginEvent[capacity];
        _handoffEvents = new PluginEvent[2 * capacity];
        _handoffScratchEvents = new PluginEvent[capacity];
        _handoffWires = new EventWire?[2 * capacity];
        _handoffScratchWires = new EventWire?[capacity];
    }

    public override string Name { get; }

    /// <summary>Makes no audio: the output stays silent.</summary>
    public sealed override void Render(in AudioRenderContext context, StereoBuffer input, StereoBuffer output)
    {
    }

    /// <summary>
    /// Processes one block's input (sorted by sample offset) into <paramref name="output"/>; returns how many events it put
    /// out. The executor's thread: no allocation, locks, logging, or throwing.
    /// </summary>
    protected abstract int Process(in AudioRenderContext context, ReadOnlySpan<PluginEvent> input, Span<PluginEvent> output);

    internal PluginEvent[] Output => _output;

    internal bool HandoffReady =>
        (_handoff is null || _handoff.IsComplete)
        && Volatile.Read(ref _handoffEventCount) == 0;

    internal void SetHandoff(EventNodeStateHandoff handoff) => _handoff = handoff;

    internal int RenderEvents(in AudioRenderContext context, in AudioGraph.EventInputs inputs)
    {
        var count = 0;
        if (_handoff is { } handoff && !handoff.TryTransfer())
        {
            var deferred = inputs.GatherForHandoff(_input, _handoffScratchWires);
            AppendHandoff(_input.AsSpan(0, deferred));
            return 0;
        }

        if (_handoffEventCount == 0)
        {
            count = inputs.Gather(_input);
        }
        else
        {
            count = inputs.GatherReleases(_input);
            var deferred = DrainHandoff(_input.AsSpan(count));
            for (var i = 0; i < deferred; i++)
            {
                _handoffScratchWires[i]?.Track(_input[count + i]);
            }

            count += deferred;
            if (_handoffEventCount > 0)
            {
                var appended = inputs.GatherForHandoff(_handoffScratchEvents, _handoffScratchWires);
                AppendHandoff(_handoffScratchEvents.AsSpan(0, appended));
            }
            else
            {
                count += inputs.GatherEvents(_input.AsSpan(count));
            }
        }

        SortByOffset(_input.AsSpan(0, count));
        return Process(context, _input.AsSpan(0, count), _output);
    }

    private void AppendHandoff(ReadOnlySpan<PluginEvent> events)
    {
        for (var i = 0; i < events.Length; i++)
        {
            var e = events[i];
            if (_handoffEventCount == _handoffEvents.Length)
            {
                var kept = 0;
                for (var j = 0; j < _handoffEventCount; j++)
                {
                    if (EventWire.EndsSomething(_handoffEvents[j]))
                    {
                        _handoffEvents[kept] = _handoffEvents[j];
                        _handoffWires[kept++] = _handoffWires[j];
                    }
                    else
                    {
                        _handoffWires[j]?.Drop();
                    }
                }

                Volatile.Write(ref _handoffEventCount, kept);
            }

            if (_handoffEventCount < _handoffEvents.Length)
            {
                _handoffEvents[_handoffEventCount] = e.WithSampleOffset(0);
                _handoffWires[_handoffEventCount] = _handoffScratchWires[i];
                Volatile.Write(ref _handoffEventCount, _handoffEventCount + 1);
            }
            else
            {
                _handoffScratchWires[i]?.LatchRelease();
            }
        }
    }

    private int DrainHandoff(Span<PluginEvent> into)
    {
        var count = Math.Min(_handoffEventCount, into.Length);
        _handoffEvents.AsSpan(0, count).CopyTo(into);
        _handoffWires.AsSpan(0, count).CopyTo(_handoffScratchWires);
        var remaining = _handoffEventCount - count;
        if (remaining > 0)
        {
            Array.Copy(_handoffEvents, count, _handoffEvents, 0, remaining);
            Array.Copy(_handoffWires, count, _handoffWires, 0, remaining);
        }

        Volatile.Write(ref _handoffEventCount, remaining);
        return count;
    }

    // A stable insertion sort: the gathered events are nearly in order and few.
    private static void SortByOffset(Span<PluginEvent> events)
    {
        for (var i = 1; i < events.Length; i++)
        {
            if (events[i].SampleOffset >= events[i - 1].SampleOffset)
            {
                continue;
            }

            var moving = events[i];
            var j = i - 1;
            while (j >= 0 && events[j].SampleOffset > moving.SampleOffset)
            {
                events[j + 1] = events[j];
                j--;
            }

            events[j + 1] = moving;
        }
    }

}

internal interface IEventNodeStateTransfer
{
    bool CanTransferStateTo(EventNode successor);

    void TransferStateTo(EventNode successor);
}

internal sealed class EventNodeStateHandoff(
    EventNode predecessor,
    EventNode successor,
    EventWire[] oldWires,
    EventWire[] newWires)
{
    private AudioEngine.RenderFence _readers;
    private int _published;
    private int _armed;
    private int _state;

    public bool IsComplete => Volatile.Read(ref _state) == 2;

    public bool IsDrained => IsComplete && successor.HandoffReady;

    public void Publish()
    {
        foreach (var wire in oldWires)
        {
            wire.MarkTransferPending();
        }

        Volatile.Write(ref _published, 1);
    }

    public void Arm(AudioEngine.RenderFence readers)
    {
        _readers = readers;
        Volatile.Write(ref _armed, 1);
    }

    public void Cancel()
    {
        if (Volatile.Read(ref _state) == 0 && Volatile.Read(ref _published) != 0)
        {
            foreach (var wire in oldWires)
            {
                wire.CancelTransfer();
            }
        }
    }

    public bool TryTransfer()
    {
        if (Volatile.Read(ref _state) == 2)
        {
            return true;
        }

        if (Volatile.Read(ref _armed) == 0 || !_readers.IsComplete
            || Interlocked.CompareExchange(ref _state, 1, 0) != 0)
        {
            return Volatile.Read(ref _state) == 2;
        }

        ((IEventNodeStateTransfer)predecessor).TransferStateTo(successor);
        for (var i = 0; i < oldWires.Length; i++)
        {
            oldWires[i].TransferHeldStateTo(newWires[i]);
        }

        Volatile.Write(ref _state, 2);
        return true;
    }
}
