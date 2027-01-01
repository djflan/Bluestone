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
internal sealed class BuiltInEventNode : EventNode, IEventNodeStateTransfer
{
    private const int Capacity = 512;
    private LiveChain _chain;
    private readonly DescribedEventDevice _description;
    private readonly LiveEventBuffer _input = new(Capacity);
    private readonly LiveEventBuffer _associatedInput = new(Capacity);
    private readonly LiveEventBuffer _output = new(Capacity);
    private readonly LiveSystemExclusiveStore _systemExclusive = new();
    private readonly Ppqn _ppqn;
    private readonly int[] _heldNotes = new int[LiveEvent.NoteSlots];
    private readonly bool[] _heldSustain = new bool[16];
    private double _tick;

    private BuiltInEventNode(string name, LiveChain chain, Ppqn ppqn, DescribedEventDevice description)
        : base(name, Capacity)
    {
        _chain = chain;
        _ppqn = ppqn;
        _description = description;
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

        return new BuiltInEventNode(described.Name, new LiveChain([stage], Capacity), ppqn, events);
    }

    bool IEventNodeStateTransfer.CanTransferStateTo(EventNode successor) =>
        successor is BuiltInEventNode next
        && _description.Definition == next._description.Definition
        && _description.Handles == next._description.Handles
        && _description.Ppqn == next._description.Ppqn
        && _description.Map.SequenceEqual(next._description.Map);

    void IEventNodeStateTransfer.TransferStateTo(EventNode successor)
    {
        var next = (BuiltInEventNode)successor;
        _heldNotes.CopyTo(next._heldNotes, 0);
        _heldSustain.CopyTo(next._heldSustain, 0);
        next._tick = _tick;
        next._chain = _chain;
        if (string.IsNullOrWhiteSpace(next._description.Definition)
            || DeviceCatalog.BuiltIn.Find(new DeviceDefinitionId(next._description.Definition)) is not { } definition)
        {
            return;
        }

        foreach (var parameter in definition.Parameters)
        {
            var stored = next._description.Parameters.FirstOrDefault(p => p.Id == parameter.Id.Value);
            var value = next._description.Parameters.Any(p => p.Id == parameter.Id.Value)
                ? new ControlValue(stored.Value)
                : parameter.DefaultValue;
            next._chain[0].SetParameter(parameter.Id, value);
        }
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

        _associatedInput.Clear();
        foreach (var e in _input.Events)
        {
            if (e.IsNoteOn)
            {
                if (_heldNotes[e.NoteSlot] < int.MaxValue)
                {
                    _heldNotes[e.NoteSlot]++;
                }

                _associatedInput.Add(e);
            }
            else if (e.IsNoteOff)
            {
                if (_heldNotes[e.NoteSlot] == 0)
                {
                    continue;
                }

                _heldNotes[e.NoteSlot]--;
                _associatedInput.Add(e);
            }
            else if (e.Kind == LiveEventKind.ControlChange && e.Data1 == 64)
            {
                if (e.Data2 >= 64)
                {
                    _heldSustain[e.Channel] = true;
                    _associatedInput.Add(e);
                }
                else if (_heldSustain[e.Channel])
                {
                    _heldSustain[e.Channel] = false;
                    _associatedInput.Add(e);
                }
            }
            else
            {
                _associatedInput.Add(e);
            }
        }

        _output.Clear();
        _chain.Process(block, _associatedInput.Events, _output);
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
