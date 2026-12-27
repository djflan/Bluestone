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

    /// <param name="name">For diagnostics.</param>
    /// <param name="capacity">The most events one block takes in and puts out.</param>
    protected EventNode(string name, int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        Name = name ?? throw new ArgumentNullException(nameof(name));
        _input = new PluginEvent[capacity];
        _output = new PluginEvent[capacity];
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

    internal int RenderEvents(in AudioRenderContext context, in AudioGraph.EventInputs inputs)
    {
        var count = inputs.Gather(_input);
        SortByOffset(_input.AsSpan(0, count));
        return Process(context, _input.AsSpan(0, count), _output);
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
