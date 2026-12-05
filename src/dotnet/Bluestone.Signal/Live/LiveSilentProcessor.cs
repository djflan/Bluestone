using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;

namespace Bluestone.Signal.Live;

/// <summary>
/// The live stage of a device whose output replaces its input (a plugin MIDI effect or event source, ADR 0056) while it
/// cannot run (no instance): it puts out nothing, so the events it handles go nowhere instead of past it. Only a bypassed
/// device passes events on, and a bypassed device is not a stage.
/// </summary>
public sealed class LiveSilentProcessor : ILiveProcessor
{
    public static LiveSilentProcessor Instance { get; } = new();

    public void SetParameter(ParameterId parameter, ControlValue value)
    {
    }

    public void Process(in LiveBlock block, ReadOnlySpan<LiveEvent> input, LiveEventBuffer output)
    {
    }

    public void Release(in LiveBlock block, LiveEventBuffer output)
    {
    }
}
