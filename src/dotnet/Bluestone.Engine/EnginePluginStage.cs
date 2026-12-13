using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Signal.Live;

namespace Bluestone.Engine;

/// <summary>
/// A plugin MIDI effect on a live route in the engine (ADR 0035, 0044 step 7), as Bluestone's <c>PluginLiveStage</c> runs
/// it in its own process: each block goes to the device's instance through the exchange the engine drives
/// (<see cref="IPluginProcessor.ProcessBlock"/>), at depth 1, so its output comes in the same block. While the instance cannot deliver (its worker crashed, hung, or is restarting) the stage puts out
/// nothing (ADR 0056), as at plan time; whenever that changes either way, every note the stage had put out is released first,
/// so nothing it started can hang: sustain pedals and overlapping notes included, and releases that do not fit go out at
/// the next block. The only thread that processes the instance is the one running this stage.
/// </summary>
internal sealed class EnginePluginStage : ILiveProcessor
{
    private readonly IPluginProcessor _instance;
    private readonly PluginEvent[] _input;
    private readonly PluginEvent[] _output;
    private readonly float[] _audioIn;
    private readonly float[] _audioOut;
    private readonly bool[] _fed = new bool[LiveEvent.NoteSlots];
    private readonly LiveReleaseLedger _emitted = new();
    private readonly LiveSystemExclusiveStore? _systemExclusive;
    private object? _bindingIdentity;
    private bool _failing;
    private bool _retiring;
    private bool _releaseStarted;
    private bool _releaseComplete;
    private bool _releaseOwed;
    private int _releaseCount;
    private int _releaseFrames;
    private long _releaseSubmitted = -1;
    private TransportState _releaseTransport;
    private long _songFrame;

    /// <param name="instance">The device's instance.</param>
    /// <param name="systemExclusive">Where system exclusive messages the plugin puts out are kept for the route's block; without it they are dropped.</param>
    public EnginePluginStage(IPluginProcessor instance, LiveSystemExclusiveStore? systemExclusive = null)
    {
        _instance = instance ?? throw new ArgumentNullException(nameof(instance));
        _systemExclusive = systemExclusive;
        _input = new PluginEvent[instance.EventCapacity];
        _output = new PluginEvent[instance.EventCapacity];
        _audioIn = new float[instance.InputChannels * instance.MaxBlockFrames];
        _audioOut = new float[instance.OutputChannels * instance.MaxBlockFrames];
    }

    public IPluginProcessor Instance => _instance;

    /// <summary>Blocks the instance did not deliver (the stage put out nothing).</summary>
    public long FailedBlocks { get; private set; }

    public bool ReleasePending => Volatile.Read(ref _releaseStarted) && !Volatile.Read(ref _releaseComplete);

    public bool ReleaseComplete => Volatile.Read(ref _releaseStarted) && Volatile.Read(ref _releaseComplete);

    public bool HasFedNotes
    {
        get
        {
            foreach (var fed in _fed)
            {
                if (fed)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// The transport the next block is played at, set by the route before it runs (ADR 0056): the song position, tempo, and
    /// whether the transport plays. While the route does not know it, the live clock's own position at 120 BPM, stopped.
    /// </summary>
    public TransportState? Transport { get; set; }

    public void SetParameter(ParameterId parameter, ControlValue value)
    {
    }

    public void BeginRetirement() => Volatile.Write(ref _retiring, true);

    public void BeginBinding(object bindingIdentity)
    {
        if (ReferenceEquals(_bindingIdentity, bindingIdentity))
        {
            return;
        }

        _bindingIdentity = bindingIdentity;
        if (_instance is AttachedPluginInstance attached)
        {
            attached.BeginBinding(bindingIdentity);
        }
    }

    public void ResumeAfterRetirement()
    {
        _releaseCount = 0;
        _releaseOwed = false;
        _releaseSubmitted = -1;
        Volatile.Write(ref _releaseComplete, false);
        Volatile.Write(ref _releaseStarted, false);
        Volatile.Write(ref _retiring, false);
    }

    public void Process(in LiveBlock block, ReadOnlySpan<LiveEvent> input, LiveEventBuffer output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (Volatile.Read(ref _releaseStarted))
        {
            if (!Volatile.Read(ref _releaseComplete) || Volatile.Read(ref _retiring))
            {
                return;
            }

            ResumeAfterRetirement();
        }

        var frames = block.Frames;

        // Releases a failure could not fit in its block go out before anything else.
        _emitted.ReleaseOwed(block.StartTick, output);
        if (frames < 1 || frames > _instance.MaxBlockFrames)
        {
            // Not a block the plugin can run: it puts out nothing (its output replaces its input, ADR 0056).
            Fail(block, output);
            return;
        }

        if (_bindingIdentity is null)
        {
            BeginBinding(this);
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

        var outcome = _instance.ProcessBlock(
            frames,
            _audioIn.AsSpan(0, _instance.InputChannels * frames),
            _audioOut.AsSpan(0, _instance.OutputChannels * frames),
            _input.AsSpan(0, count),
            _output,
            TransportNow());
        _songFrame += frames;
        var delivered = outcome.Outcome is ProcessOutcome.Processed or ProcessOutcome.Priming;
        if (delivered == _failing)
        {
            ReleaseEmitted(block.StartTick, output);
            _failing = !delivered;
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
                _emitted.Track(e);
                output.Add(e);
            }
        }
    }

    /// <summary>
    /// Releases what the stage put out, and tells the plugin that the keys it was given are up (in one more block,
    /// whose output is dropped), so its own state does not keep a note held.
    /// </summary>
    public void Release(in LiveBlock block, LiveEventBuffer output)
        => Release(block, [], output);

    public void Release(in LiveBlock block, ReadOnlySpan<LiveEvent> input, LiveEventBuffer output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!Volatile.Read(ref _retiring))
        {
            Process(block, input, output);
            ReleaseEmitted(block.StartTick, output);
            ReleaseFedNotes(block);
            return;
        }

        if (!Volatile.Read(ref _releaseStarted))
        {
            Volatile.Write(ref _releaseStarted, true);
            ReleaseEmitted(block.StartTick, output);
            _releaseFrames = Math.Clamp(block.Frames, 1, _instance.MaxBlockFrames);
            _releaseTransport = TransportNow();
            _releaseCount = 0;
            foreach (var e in input)
            {
                if (_releaseCount < _input.Length && ToPlugin(e, block.OffsetOf(e)) is { } plugin)
                {
                    _input[_releaseCount++] = plugin;
                    Track(_fed, e);
                }
            }

            AddFedReleases();
            _audioIn.AsSpan(0, _instance.InputChannels * _releaseFrames).Clear();
            if (_releaseCount == 0 && !_releaseOwed)
            {
                Volatile.Write(ref _releaseComplete, true);
                return;
            }
        }

        AdvanceRetirementRelease();
    }

    public bool AdvanceRetirementRelease()
    {
        if (!Volatile.Read(ref _releaseStarted) || Volatile.Read(ref _releaseComplete))
        {
            return true;
        }

        if (_instance is not AttachedPluginInstance attached)
        {
            CompleteRetirementRelease();
            return true;
        }

        if (_releaseSubmitted >= 0)
        {
            var polled = attached.AdvanceRelease(_releaseFrames, _audioIn.AsSpan(0, _instance.InputChannels * _releaseFrames),
                _input.AsSpan(0, _releaseCount), _audioOut, _releaseTransport, ref _releaseSubmitted);
            if (polled == AttachedPluginInstance.ReleaseStatus.Pending)
            {
                return false;
            }

            if (polled == AttachedPluginInstance.ReleaseStatus.Unavailable)
            {
                CompleteRetirementRelease();
                return true;
            }

            _releaseSubmitted = -1;
            _releaseCount = 0;
            if (!_releaseOwed)
            {
                Volatile.Write(ref _releaseComplete, true);
                return true;
            }

            return false;
        }

        if (_releaseCount == 0 && _releaseOwed)
        {
            AddFedReleases();
            if (_releaseCount == 0 && !_releaseOwed)
            {
                Volatile.Write(ref _releaseComplete, true);
                return true;
            }
        }

        if (_releaseCount == 0)
        {
            Volatile.Write(ref _releaseComplete, true);
            return true;
        }

        var submitted = attached.AdvanceRelease(_releaseFrames, _audioIn.AsSpan(0, _instance.InputChannels * _releaseFrames),
            _input.AsSpan(0, _releaseCount), _audioOut, _releaseTransport, ref _releaseSubmitted);
        if (submitted == AttachedPluginInstance.ReleaseStatus.Unavailable)
        {
            CompleteRetirementRelease();
            return true;
        }

        return false;
    }

    private void ReleaseFedNotes(in LiveBlock block)
    {
        var count = 0;
        for (var slot = 0; slot < _fed.Length && count < _input.Length; slot++)
        {
            if (_fed[slot])
            {
                _fed[slot] = false;
                _input[count++] = PluginEvent.NoteOff(0, slot >> 7, slot & 127);
            }
        }

        var frames = Math.Clamp(block.Frames, 1, _instance.MaxBlockFrames);
        if (count > 0 && !_failing)
        {
            _instance.ProcessBlock(frames, _audioIn.AsSpan(0, _instance.InputChannels * frames),
                _audioOut.AsSpan(0, _instance.OutputChannels * frames), _input.AsSpan(0, count), _output, TransportNow());
            _songFrame += frames;
        }
    }

    private void AddFedReleases()
    {
        for (var slot = 0; slot < _fed.Length && _releaseCount < _input.Length; slot++)
        {
            if (_fed[slot])
            {
                _fed[slot] = false;
                _input[_releaseCount++] = PluginEvent.NoteOff(0, slot >> 7, slot & 127);
            }
        }

        _releaseOwed = AnyFedNotes();
    }

    private bool AnyFedNotes()
    {
        foreach (var fed in _fed)
        {
            if (fed)
            {
                return true;
            }
        }

        return false;
    }

    private void CompleteRetirementRelease()
    {
        Array.Clear(_fed);
        _releaseOwed = false;
        _releaseCount = 0;
        _releaseSubmitted = -1;
        Volatile.Write(ref _releaseComplete, true);
    }

    // Sustain pedals up and a release for every note-on not yet ended (counted per key); what does not fit stays owed.
    private void ReleaseEmitted(long tick, LiveEventBuffer output) => _emitted.ReleaseAll(tick, output);

    // A block the plugin cannot run: it is told nothing and puts out only the releases of what it had put out.
    private void Fail(in LiveBlock block, LiveEventBuffer output)
    {
        FailedBlocks++;
        if (!_failing)
        {
            ReleaseEmitted(block.StartTick, output);
            _failing = true;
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
