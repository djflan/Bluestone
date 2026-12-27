using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Signal;
using Bluestone.Signal.Live;

namespace Bluestone.Engine;

/// <summary>
/// An event-only node of the engine's graph (ADR 0057): one built-in live device, a connection's channel mapping, or a
/// silent stand-in for a plugin effect that cannot run. It is one instance whatever reaches it: the graph merges its
/// inputs before it runs, and its output feeds every wire after it. Time runs in ticks at the block's tempo, as the
/// live processors count it; events keep their frames. Processing allocates nothing.
/// </summary>
internal sealed class BuiltInEventNode : EventNode
{
    private const int Capacity = 512;
    private readonly LiveChain _chain;
    private readonly LiveEventBuffer _input = new(Capacity);
    private readonly LiveEventBuffer _output = new(Capacity);
    private readonly LiveSystemExclusiveStore _systemExclusive = new();
    private readonly Ppqn _ppqn;
    private double _tick;

    private BuiltInEventNode(string name, LiveChain chain, Ppqn ppqn)
        : base(name, Capacity)
    {
        _chain = chain;
        _ppqn = ppqn;
    }

    /// <summary>Events the node could not hold in a block.</summary>
    public long Dropped => _chain.Dropped + _input.Dropped + _output.Dropped + _systemExclusive.Dropped;

    /// <summary>The node <paramref name="described"/> describes, or null when the engine has no live processor for its device.</summary>
    public static BuiltInEventNode? Create(DescribedNode described)
    {
        ArgumentNullException.ThrowIfNull(described);
        if (described.Events is not { } events)
        {
            return null;
        }

        var ppqn = new Ppqn(events.Ppqn);
        (ILiveProcessor Processor, EventClass Handles) stage;
        if (!events.Map.IsDefaultOrEmpty)
        {
            stage = (new LiveMappingProcessor(events.Map.AsSpan()), LiveMappingProcessor.Handles);
        }
        else if (events.Handles != 0)
        {
            // A plugin effect that cannot run puts out nothing of what it handles (ADR 0056).
            stage = (LiveSilentProcessor.Instance, (EventClass)events.Handles & EventClass.Transmitted);
        }
        else
        {
            // The description comes from another process: a definition the catalog does not know runs nowhere.
            if (string.IsNullOrWhiteSpace(events.Definition) || events.Definition.Length > DeviceDefinitionId.MaxLength
                || DeviceCatalog.BuiltIn.Find(new DeviceDefinitionId(events.Definition)) is not { } definition
                || DeviceCatalog.BuiltIn.CreateLiveProcessor(definition.Id, ppqn) is not { } processor)
            {
                return null;
            }

            foreach (var parameter in definition.Parameters)
            {
                var stored = events.Parameters.FirstOrDefault(p => p.Id == parameter.Id.Value);
                processor.SetParameter(parameter.Id, events.Parameters.Any(p => p.Id == parameter.Id.Value) ? new ControlValue(stored.Value) : parameter.DefaultValue);
            }

            stage = (processor, definition.Handles);
        }

        return new BuiltInEventNode(described.Name, new LiveChain([stage], Capacity), ppqn);
    }

    protected override int Process(in AudioRenderContext context, ReadOnlySpan<PluginEvent> input, Span<PluginEvent> output)
    {
        _systemExclusive.BeginBlock();
        var tempo = context.Tempo > 0 ? context.Tempo : 120;
        var ticks = (double)context.Frames / context.SampleRate * (tempo / 60 * _ppqn.TicksPerQuarterNote);
        var origin = _tick;
        var start = (long)origin;
        _tick += ticks;
        var block = new LiveBlock(start, Math.Max(start, (long)_tick), context.Frames, origin, ticks > 0 ? context.Frames / ticks : 0);

        _input.Clear();
        foreach (ref readonly var e in input)
        {
            if (LivePluginEvents.FromPlugin(e, block, _systemExclusive) is { } live)
            {
                _input.Add(live);
            }
        }

        _output.Clear();
        _chain.Process(block, _input.Events, _output);
        var count = 0;
        foreach (ref readonly var e in _output.Events)
        {
            if (count < output.Length && LivePluginEvents.ToPlugin(e, block.OffsetOf(e)) is { } plugin)
            {
                output[count++] = plugin;
            }
        }

        return count;
    }
}
