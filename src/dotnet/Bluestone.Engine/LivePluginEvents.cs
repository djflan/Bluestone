using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Signal.Live;

namespace Bluestone.Engine;

/// <summary>Converts between the events plugins and the graph exchange and the events built-in live processors take.</summary>
internal static class LivePluginEvents
{
    /// <summary>The plugin form of a live event at a frame of its block; null for a system exclusive message that cannot be sent.</summary>
    public static PluginEvent? ToPlugin(in LiveEvent e, int offset) => e.Kind switch
    {
        LiveEventKind.NoteOn => PluginEvent.NoteOn(offset, e.Channel, e.Data1, e.Data2),
        LiveEventKind.NoteOff => PluginEvent.NoteOff(offset, e.Channel, e.Data1, e.Data2),
        LiveEventKind.PolyPressure => PluginEvent.PolyPressure(offset, e.Channel, e.Data1, e.Data2),
        LiveEventKind.ControlChange => PluginEvent.ControlChange(offset, e.Channel, e.Data1, e.Data2),
        LiveEventKind.ProgramChange => PluginEvent.ProgramChange(offset, e.Channel, e.Data1),
        LiveEventKind.ChannelPressure => PluginEvent.ChannelPressure(offset, e.Channel, e.Data1),
        LiveEventKind.SystemExclusive => PluginEvent.TryCreateSystemExclusive(offset, e.Payload.Span, out var message) ? message : null,
        _ => PluginEvent.PitchBend(offset, e.Channel, e.Data1 | (e.Data2 << 7)),
    };

    /// <summary>
    /// The live form of a plugin's event at the tick of its frame, keeping the frame (<see cref="LiveEvent.Frame"/>); a system
    /// exclusive message only with <paramref name="systemExclusive"/> to keep it in, else null.
    /// </summary>
    public static LiveEvent? FromPlugin(in PluginEvent e, in LiveBlock block, LiveSystemExclusiveStore? systemExclusive = null)
    {
        var tick = block.TickOf(e.SampleOffset);
        LiveEvent? live = e.Kind switch
        {
            PluginEventKind.NoteOn => LiveEvent.NoteOn(tick, e.Channel, e.Data1, e.Data2),
            PluginEventKind.NoteOff => LiveEvent.NoteOff(tick, e.Channel, e.Data1, e.Data2),
            PluginEventKind.PolyPressure => new LiveEvent(tick, LiveEventKind.PolyPressure, e.Channel, e.Data1, e.Data2),
            PluginEventKind.ControlChange => new LiveEvent(tick, LiveEventKind.ControlChange, e.Channel, e.Data1, e.Data2),
            PluginEventKind.ProgramChange => new LiveEvent(tick, LiveEventKind.ProgramChange, e.Channel, e.Data1, 0),
            PluginEventKind.ChannelPressure => new LiveEvent(tick, LiveEventKind.ChannelPressure, e.Channel, e.Data1, 0),
            PluginEventKind.PitchBend => new LiveEvent(tick, LiveEventKind.PitchBend, e.Channel, e.Data1, e.Data2),
            PluginEventKind.SystemExclusive when systemExclusive is not null && systemExclusive.TryAdd(tick, e.SystemExclusiveData, out var message) => message,
            _ => null,
        };
        return block.Frames > 0 && live is { } found ? found.AtFrame(e.SampleOffset) : live;
    }
}
