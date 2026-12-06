using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Signal.Live;

namespace Bluestone.Application.Live;

/// <summary>
/// A plugin MIDI effect on a live route (ADR 0035): each block goes to the device's own running instance through its
/// data plane (<see cref="PluginInstance.ProcessBlock"/>), not to the plan-time render. Live routes request depth 1, so
/// output comes back in the same block. While the instance cannot deliver (its worker crashed, hung, or is restarting) the
/// stage puts out nothing (ADR 0056), as at plan time; whenever that changes either way, every note the stage had put out
/// is released first, so nothing it started can hang: sustain pedals and overlapping notes included, and releases that do
/// not fit go out at the next block. The only thread that processes the instance is the one running this stage.
/// </summary>
internal sealed class PluginLiveStage : ILiveProcessor, ILiveTelemetryReset, ILiveSourceVersionReset
{
    private readonly PluginInstance _instance;
    private readonly PluginEvent[] _input;
    private readonly PluginEvent[] _output;
    private readonly float[] _audioIn;
    private readonly float[] _audioOut;
    private readonly bool[] _fed = new bool[LiveEvent.NoteSlots];
    private readonly LiveReleaseLedger _emitted = new();
    private readonly LiveNoteProvenance _provenance = new();
    private readonly LiveSystemExclusiveStore? _systemExclusive;
    private bool _failing;
    private bool _telemetryReset;
    private long _songFrame;

    /// <param name="instance">The device's instance.</param>
    /// <param name="systemExclusive">Where system exclusive messages the plugin puts out are kept for the route's block; without it they are dropped.</param>
    public PluginLiveStage(PluginInstance instance, LiveSystemExclusiveStore? systemExclusive = null)
    {
        _instance = instance ?? throw new ArgumentNullException(nameof(instance));
        _systemExclusive = systemExclusive;
        var request = instance.Request;
        _input = new PluginEvent[request.EventCapacity];
        _output = new PluginEvent[request.EventCapacity];
        _audioIn = new float[request.InputChannels * request.MaxBlockFrames];
        _audioOut = new float[request.OutputChannels * request.MaxBlockFrames];
    }

    public PluginInstance Instance => _instance;

    /// <summary>Blocks the instance did not deliver (the stage put out nothing).</summary>
    public long FailedBlocks { get; private set; }

    /// <summary>
    /// The transport the next block is played at, set by the route before it runs (ADR 0056): the song position, tempo, and
    /// whether the transport plays. While the route does not know it, the live clock's own position at 120 BPM, stopped.
    /// </summary>
    public TransportState? Transport { get; set; }

    public void SetParameter(ParameterId parameter, ControlValue value)
    {
    }

    public bool TakeTelemetryReset()
    {
        var reset = _telemetryReset;
        _telemetryReset = false;
        return reset;
    }

    public void ResetSourceVersion() => _provenance.Reset();

    public void Process(in LiveBlock block, ReadOnlySpan<LiveEvent> input, LiveEventBuffer output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var frames = block.Frames;

        // Releases a failure could not fit in its block go out before anything else.
        _provenance.ObserveInput(input);
        var owedStart = output.Count;
        _emitted.ReleaseOwed(block.StartTick, output);
        _provenance.AnnotateRange(output, owedStart);
        if (frames < 1 || frames > _instance.Request.MaxBlockFrames)
        {
            // Not a block the plugin can run: it puts out nothing (its output replaces its input, ADR 0056).
            Fail(block, output);
            return;
        }

        var count = 0;
        foreach (var e in input)
        {
            if (count < _input.Length)
            {
                if (ToPlugin(e, block.OffsetOf(e)) is { } plugin)
                {
                    _input[count++] = plugin;
                    Track(_fed, e);
                }
            }
        }

        var request = _instance.Request;
        var outcome = _instance.ProcessBlock(
            frames,
            _audioIn.AsSpan(0, request.InputChannels * frames),
            _audioOut.AsSpan(0, request.OutputChannels * frames),
            _input.AsSpan(0, count),
            _output,
            TransportNow());
        _songFrame += frames;
        var delivered = outcome.Outcome is ProcessOutcome.Processed or ProcessOutcome.Priming;
        if (delivered == _failing)
        {
            ReleaseEmitted(block.StartTick, output);
            _failing = !delivered;
            _telemetryReset |= _failing;
        }

        if (!delivered)
        {
            FailedBlocks++;
            return;
        }

        for (var i = 0; i < outcome.OutputEventCount && i < _output.Length; i++)
        {
            if (FromPlugin(_output[i], block, _systemExclusive) is { } e)
            {
                var annotated = _provenance.Annotate(e);
                _emitted.Track(annotated);
                output.Add(annotated);
            }
        }
    }

    /// <summary>
    /// Releases what the stage put out, and tells the plugin that the keys it was given are up (in one more block,
    /// whose output is dropped), so its own state does not keep a note held.
    /// </summary>
    public void Release(in LiveBlock block, LiveEventBuffer output)
    {
        ArgumentNullException.ThrowIfNull(output);
        ReleaseEmitted(block.StartTick, output);
        var count = 0;
        for (var slot = 0; slot < _fed.Length && count < _input.Length; slot++)
        {
            if (_fed[slot])
            {
                _fed[slot] = false;
                _input[count++] = PluginEvent.NoteOff(0, slot >> 7, slot & 127);
            }
        }

        var frames = Math.Clamp(block.Frames, 1, _instance.Request.MaxBlockFrames);
        if (count > 0 && !_failing)
        {
            var request = _instance.Request;
            _instance.ProcessBlock(frames, _audioIn.AsSpan(0, request.InputChannels * frames), _audioOut.AsSpan(0, request.OutputChannels * frames), _input.AsSpan(0, count), _output, TransportNow());
            _songFrame += frames;
        }
    }

    // Sustain pedals up and a release for every note-on not yet ended (counted per key); what does not fit stays owed.
    private void ReleaseEmitted(long tick, LiveEventBuffer output)
    {
        var start = output.Count;
        _emitted.ReleaseAll(tick, output);
        _provenance.AnnotateRange(output, start);
    }

    // A block the plugin cannot run: it is told nothing and puts out only the releases of what it had put out.
    private void Fail(in LiveBlock block, LiveEventBuffer output)
    {
        FailedBlocks++;
        if (!_failing)
        {
            ReleaseEmitted(block.StartTick, output);
            _failing = true;
            _telemetryReset = true;
        }
    }

    private TransportState TransportNow() => Transport ?? new TransportState(_songFrame, 120, false);

    private static void Track(bool[] notes, in LiveEvent e)
    {
        if (e.IsNoteOn)
        {
            notes[e.NoteSlot] = true;
        }
        else if (e.IsNoteOff)
        {
            notes[e.NoteSlot] = false;
        }
    }

    /// <summary>The plugin form of a live event at a frame of its block; null for a system exclusive message that cannot be sent.</summary>
    internal static PluginEvent? ToPlugin(in LiveEvent e, int offset) => e.Kind switch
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
    internal static LiveEvent? FromPlugin(in PluginEvent e, in LiveBlock block, LiveSystemExclusiveStore? systemExclusive = null)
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
