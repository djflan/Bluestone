using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;

namespace Bluestone.Signal.Live;

/// <summary>
/// A connection's channel mapping on a live route (<see cref="ChannelMapping"/>, as <see cref="SignalGraph.Map"/> applies it
/// at plan time): channel events on a channel the connection does not carry are dropped, and the rest are readdressed. Not
/// a device; it stands where the connection is, between the chains a live route crosses.
/// </summary>
public sealed class LiveMappingProcessor : ILiveProcessor
{
    /// <summary>The classes a mapping stage sees; others (events without a channel) go around it.</summary>
    public const EventClass Handles = EventClass.Notes | EventClass.Controllers | EventClass.Programs;

    private readonly sbyte[] _map = new sbyte[16];

    /// <summary>A stage from a table: for each channel, the channel it goes to (0–15) or -1 where it is dropped.</summary>
    public LiveMappingProcessor(ReadOnlySpan<int> map)
    {
        if (map.Length != _map.Length)
        {
            throw new ArgumentException("A channel map has 16 entries.", nameof(map));
        }

        for (var c = 0; c < _map.Length; c++)
        {
            _map[c] = map[c] is >= -1 and <= 15 ? (sbyte)map[c] : throw new ArgumentOutOfRangeException(nameof(map));
        }
    }

    public LiveMappingProcessor(ChannelMapping mapping)
        : this(Table(mapping))
    {
    }

    /// <summary>A mapping as a table: for each channel, the channel it goes to, or -1 where it is dropped.</summary>
    public static int[] Table(ChannelMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        var table = new int[16];
        for (var c = 0; c < table.Length; c++)
        {
            table[c] = mapping.TryMap(MidiChannel.FromIndex(c), out var to) ? to.Index : -1;
        }

        return table;
    }

    public void SetParameter(ParameterId parameter, ControlValue value)
    {
    }

    public void Process(in LiveBlock block, ReadOnlySpan<LiveEvent> input, LiveEventBuffer output)
    {
        ArgumentNullException.ThrowIfNull(output);
        foreach (var e in input)
        {
            if (e.Channel >= _map.Length)
            {
                output.Add(e);
            }
            else if (_map[e.Channel] >= 0)
            {
                output.Add(e with { Channel = (byte)_map[e.Channel] });
            }
        }
    }

    public void Release(in LiveBlock block, LiveEventBuffer output)
    {
    }
}
