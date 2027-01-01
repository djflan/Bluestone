using Bluestone.Plugins;
using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Audio.Plugins;

/// <summary>
/// A plugin instance (in its worker process) driven by the audio engine: every block it hands the instance the
/// node's input audio, the scheduled events and parameter changes that fall in the block, and the transport, through
/// <see cref="IPluginProcessor.ProcessBlock"/>: a <see cref="PluginInstance"/>, or in the engine process an
/// <see cref="AttachedPluginInstance"/> (ADR 0044). Plugins run every block, playing or not, so tails ring out. On a jump
/// (start, stop, seek, loop wrap) every note the node started is released first. When its schedule is replaced during
/// playback, the notes the new schedule still holds at the play position keep sounding and the others are released
/// (a note the new schedule starts before the play position is not started late).
/// The instance's failure policy decides the output when the worker cannot deliver: silence, never stale audio.
/// The output lags by <see cref="LatencyFrames"/> (pipelining plus the plugin's own latency); the graph compensates
/// (ADR 0035). Live input reaches the instrument through <see cref="LiveSource"/>, at the next block.
/// </summary>
public sealed class PluginNode : AudioNode
{
    // CanDrive: whether this graph may drive the instance yet (its exchange can still be another owner's, ADR 0057).
    internal sealed record BlockConfiguration(PluginSchedule Schedule, PluginNode[] LoopingSources, int Latency, Action? Activate, Func<bool>? CanDrive = null);
    internal sealed record Routing(LiveSourceSet Tracker, LiveSourceSet.Selection Sources, PluginEventOutput.Selection Listeners);

    private BlockConfiguration? _renderedConfiguration;

    private const int NoteSlots = 16 * 128;
    private const int Sustain = 64;
    private readonly IPluginProcessor _instance;
    private readonly float[] _input;
    private readonly float[] _sidechain;
    private readonly float[] _output;
    private readonly PluginEvent[] _events;
    private readonly PluginEvent[] _deferredEvents;
    private readonly PluginEvent[] _deferredScratch;
    private readonly PluginEvent[] _outputEvents;
    private readonly PluginEventOutput.Selection?[] _listenerHistory;
    private readonly long[] _listenerHistoryBlocks;
    private readonly bool[] _sounding = new bool[NoteSlots];
    private readonly byte[] _emitted = new byte[NoteSlots];
    private readonly bool[] _pedals = new bool[16];
    private readonly byte[] _owed = new byte[NoteSlots];
    private readonly bool[] _owedPedals = new bool[16];
    private readonly PluginEvent[] _published;
    private int _emittedCount;
    private int _owedCount;
    private int _deferredEventCount;
    private bool _deferredReleaseReset;
    private PluginSchedule _schedule = PluginSchedule.Empty;
    private PluginSchedule? _cursorSchedule;
    private ILiveEventSource? _liveSource;
    private PluginNode[] _loopingSources = [];
    private ILiveEventSource? _liveActive;
    private LiveSourceSet? _renderedTracker;
    private AudioGraph.EventWireInput[] _renderedWires = [];
    private EventWire[] _renderedRetiredWires = [];
    private readonly bool[] _scheduledPedals = new bool[16];
    private int _nextEvent;
    private int _nextParameter;
    private long _expectedFrame = long.MinValue;
    private long _blocks;
    private long _failedBlocks;
    private long _droppedEvents;

    /// <param name="instance">The instance; its block size must hold the engine's blocks.</param>
    /// <param name="name">For diagnostics.</param>
    /// <param name="engineBlockFrames">The engine's block size.</param>
    public PluginNode(IPluginProcessor instance, string name, int engineBlockFrames)
    {
        _instance = instance ?? throw new ArgumentNullException(nameof(instance));
        Name = name ?? throw new ArgumentNullException(nameof(name));
        if (engineBlockFrames > instance.MaxBlockFrames)
        {
            throw new ArgumentException($"The plugin takes at most {instance.MaxBlockFrames} frames per block; the engine renders {engineBlockFrames}.", nameof(engineBlockFrames));
        }

        _input = new float[instance.InputChannels * instance.MaxBlockFrames];
        _sidechain = new float[instance.SidechainChannels * instance.MaxBlockFrames];
        _output = new float[instance.OutputChannels * instance.MaxBlockFrames];
        _events = new PluginEvent[instance.EventCapacity];
        _deferredEvents = new PluginEvent[2 * instance.EventCapacity];
        _deferredScratch = new PluginEvent[instance.EventCapacity];
        _outputEvents = new PluginEvent[instance.EventCapacity];
        var historyLength = instance is AttachedPluginInstance attached ? Math.Max(1, attached.Shape.SlotCount) : 1;
        _listenerHistory = new PluginEventOutput.Selection?[historyLength];
        _listenerHistoryBlocks = new long[historyLength];
        Array.Fill(_listenerHistoryBlocks, -1);

        // Owed releases (at most a block's capacity) go out ahead of a recovered block's own events.
        _published = new PluginEvent[2 * instance.EventCapacity];
        EventOutput = new PluginEventOutput(_published.Length);
    }

    public override string Name { get; }

    /// <summary>What processes the node's blocks.</summary>
    public IPluginProcessor Processor => _instance;

    /// <summary>The instance, when it is supervised in this process.</summary>
    /// <exception cref="InvalidOperationException">The node drives an instance supervised elsewhere.</exception>
    public PluginInstance Instance => _instance as PluginInstance ?? throw new InvalidOperationException("This node drives an instance supervised by another process.");

    /// <summary>Pipelining plus the plugin's own latency, in frames.</summary>
    public override int LatencyFrames => _instance.ReportedLatencyFrames;

    /// <summary>The events and parameter changes to play. Any thread; takes effect at the next block.</summary>
    public PluginSchedule Schedule
    {
        get => Volatile.Read(ref _schedule);
        set => Volatile.Write(ref _schedule, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>
    /// Where live input for this instrument comes from (ADR 0035), or null. Any thread; the audio thread picks it up at
    /// the next block, after asking the source it replaces to release what it sounds.
    /// </summary>
    public ILiveEventSource? LiveSource
    {
        get => Volatile.Read(ref _liveSource);
        set => Volatile.Write(ref _liveSource, value);
    }

    /// <summary>
    /// Where the plugin's output events go, block by block (ADR 0056), to listeners outside the graph. When the plugin does
    /// not deliver a block it puts out nothing but releases for the notes it had put out and not ended.
    /// </summary>
    public PluginEventOutput EventOutput { get; }

    // The events the last rendered block put out, for the graph's event wires (executor thread).
    internal PluginEvent[] BlockEvents { get; private set; } = [];

    internal int BlockEventCount { get; private set; }

    // Events the last rendered block gave the plugin (probes and tests).
    internal int BlockInputEventCount { get; private set; }

    /// <summary>Buffers this block's event-wire input while the instance cannot be driven.</summary>
    internal void DeferEvents(in AudioGraph.EventInputs wired)
    {
        BlockEventCount = 0;
        BlockInputEventCount = 0;
        _renderedWires = wired.Wires;
        _renderedRetiredWires = wired.Retired;

        if (!_deferredReleaseReset && _deferredEvents.Length - _deferredEventCount < _deferredScratch.Length)
        {
            var kept = 0;
            for (var i = 0; i < _deferredEventCount; i++)
            {
                var deferred = _deferredEvents[i];
                if (EventWire.EndsSomething(deferred))
                {
                    _deferredEvents[kept++] = deferred;
                }
                else
                {
                    Interlocked.Increment(ref _droppedEvents);
                }
            }

            _deferredEventCount = kept;
            _deferredReleaseReset = true;
            wired.LatchReleases();
        }

        if (_deferredEvents.Length - _deferredEventCount < _deferredScratch.Length)
        {
            return;
        }

        if (_deferredReleaseReset)
        {
            var count = wired.GatherReleases(_deferredScratch);
            AppendDeferred(_deferredScratch.AsSpan(0, count));
            if (wired.HasOwedReleases)
            {
                return;
            }

            _deferredReleaseReset = false;
            count += wired.GatherEvents(_deferredScratch.AsSpan(count));
            AppendDeferred(_deferredScratch.AsSpan(0, count));
            return;
        }

        var gathered = wired.Gather(_deferredScratch);
        AppendDeferred(_deferredScratch.AsSpan(0, gathered));
    }

    /// <summary>
    /// Sources whose events must not reach this instrument: their route would close a loop in the graph (its audio reaches
    /// them), so they cannot render first (ADR 0056). Set by the graph's realizer before the graph plays; any thread.
    /// </summary>
    public PluginNode[] LoopingSources
    {
        get => Volatile.Read(ref _loopingSources);
        set => Volatile.Write(ref _loopingSources, value ?? []);
    }

    /// <summary>Whether <paramref name="source"/> is one of <see cref="LoopingSources"/>. Allocation-free.</summary>
    public bool Loops(PluginNode source)
    {
        var sources = Volatile.Read(ref _renderedConfiguration)?.LoopingSources ?? Volatile.Read(ref _loopingSources);
        for (var i = 0; i < sources.Length; i++)
        {
            if (ReferenceEquals(sources[i], source))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Blocks processed.</summary>
    public long Blocks => Interlocked.Read(ref _blocks);

    /// <summary>Blocks the plugin did not deliver (late, failed, unavailable): their output followed the failure policy.</summary>
    public long FailedBlocks => Interlocked.Read(ref _failedBlocks);

    /// <summary>Events that did not fit in a block's event capacity.</summary>
    public long DroppedEvents => Interlocked.Read(ref _droppedEvents);

    public override void Render(in AudioRenderContext context, StereoBuffer input, StereoBuffer output) =>
        Render(context, input, default, output);

    /// <summary>Plays the block; a connected <paramref name="sidechain"/> goes to the plugin's sidechain (ADR 0037).</summary>
    public override void Render(in AudioRenderContext context, StereoBuffer input, StereoBuffer sidechain, StereoBuffer output) =>
        Render(context, input, sidechain, output, null);

    internal bool HasRendered(BlockConfiguration configuration) => ReferenceEquals(Volatile.Read(ref _renderedConfiguration), configuration);

    internal void Render(in AudioRenderContext context, StereoBuffer input, StereoBuffer sidechain, StereoBuffer output, BlockConfiguration? configuration,
        Routing? routing = null, object? binding = null, in AudioGraph.EventInputs wired = default)
    {
        if (configuration?.CanDrive is { } canDrive && !canDrive())
        {
            // The exchange's previous owner has not let go yet: silence audio and defer graph events without waiting.
            DeferEvents(wired);
            output.Clear();
            return;
        }

        if (_instance is AttachedPluginInstance attached)
        {
            attached.BeginBinding(binding ?? this);
        }

        if (!ReferenceEquals(_renderedConfiguration, configuration))
        {
            configuration?.Activate?.Invoke();
            Volatile.Write(ref _renderedConfiguration, configuration);
        }

        var frames = context.Frames;

        // What the event wires into the node owe goes first (ADR 0057), so an old release cannot end a new start.
        _renderedWires = wired.Wires;
        _renderedRetiredWires = wired.Retired;
        var count = DrainDeferred(_events);
        var gatheredIntoDeferred = false;
        if (_deferredEventCount > 0)
        {
            DeferEvents(wired);
            gatheredIntoDeferred = true;
        }
        else if (_deferredReleaseReset)
        {
            count += wired.GatherReleases(_events.AsSpan(count));
            if (!wired.HasOwedReleases)
            {
                _deferredReleaseReset = false;
            }
        }
        else
        {
            count += wired.GatherReleases(_events.AsSpan(count));
        }

        var schedule = configuration?.Schedule ?? Volatile.Read(ref _schedule);
        if (context.Jumped || context.SongFrame != _expectedFrame)
        {
            count = Relocate(schedule, context.SongFrame, 0, count);
        }
        else if (!ReferenceEquals(schedule, _cursorSchedule))
        {
            count = Replace(schedule, context.SongFrame, count);
        }

        if (context.Playing)
        {
            count = Collect(schedule, context.SongFrame, context.FirstLength, 0, count);
            if (context.Wraps)
            {
                count = Relocate(schedule, context.WrapFrame, context.WrapOffset, count);
                count = Collect(schedule, context.WrapFrame, frames - context.WrapOffset, context.WrapOffset, count);
            }
        }

        if (_instance is AttachedPluginInstance)
        {
            foreach (ref readonly var e in _events.AsSpan(0, count))
            {
                if (e.Kind == PluginEventKind.ControlChange && e.Data1 == Sustain)
                {
                    _scheduledPedals[e.Channel] = e.Data2 >= 64;
                }
            }
        }

        _renderedTracker = routing?.Tracker;
        count = routing is null ? CollectLive(context, count) : count + routing.Tracker.Render(routing.Sources, context, _events.AsSpan(count));

        // What the event wires into the node bring (ADR 0057), in this block at their own frames.
        if (!gatheredIntoDeferred && !_deferredReleaseReset)
        {
            count += wired.GatherEvents(_events.AsSpan(count));
        }

        var end = context.EndFrame;
        _expectedFrame = context.Playing ? end : context.SongFrame;
        var inputChannels = _instance.InputChannels;
        var outputChannels = _instance.OutputChannels;
        var inputAudio = _input.AsSpan(0, inputChannels * frames);
        Deinterleave(input, inputAudio, inputChannels, frames);
        var outputAudio = _output.AsSpan(0, outputChannels * frames);
        var sidechainChannels = _instance.SidechainChannels;
        var sidechainAudio = sidechainChannels > 0 && sidechain.Left.Length == frames ? _sidechain.AsSpan(0, sidechainChannels * frames) : default;
        if (!sidechainAudio.IsEmpty)
        {
            Deinterleave(sidechain, sidechainAudio, sidechainChannels, frames);
        }

        BlockInputEventCount = count;
        var listeners = routing?.Listeners ?? EventOutput.CurrentSelection;
        var outputListeners = listeners;
        BlockOutcome outcome;
        if (_instance is AttachedPluginInstance attachedInstance)
        {
            outcome = attachedInstance.ProcessBlockTracked(frames, inputAudio, outputAudio, _events.AsSpan(0, count), _outputEvents,
                new TransportState(context.SongFrame, context.Tempo, context.Playing), sidechainAudio, out var submittedBlock, out var collectedBlock);
            var slot = (int)(submittedBlock % _listenerHistory.Length);
            _listenerHistoryBlocks[slot] = submittedBlock;
            _listenerHistory[slot] = listeners;
            if (collectedBlock >= 0)
            {
                var collectedSlot = (int)(collectedBlock % _listenerHistory.Length);
                if (_listenerHistoryBlocks[collectedSlot] == collectedBlock)
                {
                    outputListeners = _listenerHistory[collectedSlot] ?? listeners;
                }
            }
        }
        else
        {
            outcome = _instance.ProcessBlock(frames, inputAudio, outputAudio, _events.AsSpan(0, count), _outputEvents,
                new TransportState(context.SongFrame, context.Tempo, context.Playing), sidechainAudio);
        }

        Interlocked.Increment(ref _blocks);
        var delivered = outcome.Outcome is ProcessOutcome.Processed or ProcessOutcome.Priming && !outcome.Bypassed;
        if (outcome.Outcome is not (ProcessOutcome.Processed or ProcessOutcome.Priming))
        {
            Interlocked.Increment(ref _failedBlocks);
        }

        PublishEvents(context, delivered, outcome.OutputEventCount, outputListeners, listeners);

        if (outputChannels >= 2)
        {
            outputAudio[..frames].CopyTo(output.Left);
            outputAudio.Slice(frames, frames).CopyTo(output.Right);
        }
        else if (outputChannels == 1)
        {
            outputAudio[..frames].CopyTo(output.Left);
            outputAudio[..frames].CopyTo(output.Right);
        }
    }

    /// <summary>
    /// Releases what a node that left the graph still sounds in its instance, one release block at a time on the
    /// executor, never waiting for the worker. A worker that leaves a release block pending for
    /// <paramref name="timeoutTicks"/> (<see cref="System.Diagnostics.Stopwatch"/> ticks of wall-clock time, however often
    /// the job is advanced; stalled, though its control channel may still answer) fails the job:
    /// the exchange is marked faulted, so no successor plays on an instance that may still hold the notes, and the
    /// failure is reported (#225). Bluestone cannot promise a physical release from a plugin that does not process.
    /// </summary>
    internal sealed class Retirement(PluginNode destination, int frames, Retirement? prerequisite, long timeoutTicks = long.MaxValue)
    {
        private PluginNode? _node = destination;
        private long _pendingSince;
        private Retirement? _prerequisite = prerequisite;
        private int _source;
        private int _count;
        private bool _last;
        private long _submitted = -1;
        private int _completed;
        private LiveSourceSet? _detachedTracker;

        public bool IsComplete => Volatile.Read(ref _completed) != 0;
        public string Name { get; } = destination.Name;
        public bool Failed { get; private set; }

        // Control-side preparation; this job is not yet visible to the executor.
        public void SetDetachedTracker(LiveSourceSet? tracker) => _detachedTracker = tracker;

        // Same driver as Render, but only releases: no starts, schedule, listener delivery, or wait on the worker.
        public void Advance()
        {
            if (_node is not { } node || _prerequisite is { IsComplete: false })
            {
                return;
            }

            _prerequisite = null;
            if (node._instance is not AttachedPluginInstance instance || node._events.Length == 0)
            {
                Complete();
                return;
            }

            var input = node._input.AsSpan(0, instance.InputChannels * frames);
            if (_count == 0 && !_last)
            {
                if (node._renderedTracker is { } tracker)
                {
                    _count = tracker.DrainOne(ref _source, node._events, out var drained);
                    if (drained)
                    {
                        node._renderedTracker = null;
                    }
                }

                if (node._renderedTracker is null && _count < node._events.Length)
                {
                    // What the node's event wires still hold there (ADR 0057).
                    foreach (var wire in node._renderedRetiredWires)
                    {
                        _count += wire.Release(node._events.AsSpan(_count));
                    }

                    foreach (var wired in node._renderedWires)
                    {
                        _count += wired.Wire.Release(node._events.AsSpan(_count));
                    }

                    for (var channel = 0; channel < node._scheduledPedals.Length && _count < node._events.Length; channel++)
                    {
                        if (node._scheduledPedals[channel])
                        {
                            node._scheduledPedals[channel] = false;
                            node._events[_count++] = PluginEvent.ControlChange(0, channel, Sustain, 0);
                        }
                    }

                    _count = node.ReleaseSounding(_count, 0);
                    // A full buffer can leave further releases. Confirm on the next step after its acknowledgement.
                    _last = _count < node._events.Length;
                }

                input.Clear();
            }

            if (_count > 0)
            {
                var status = instance.AdvanceRelease(frames, input, node._events.AsSpan(0, _count), node._output,
                    new TransportState(Math.Max(0, node._expectedFrame), 120, false), ref _submitted);
                if (status == AttachedPluginInstance.ReleaseStatus.Pending)
                {
                    var now = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (_pendingSince == 0)
                    {
                        _pendingSince = now;
                    }

                    if (now - _pendingSince < timeoutTicks)
                    {
                        return;
                    }

                    instance.AbandonRelease();
                    status = AttachedPluginInstance.ReleaseStatus.Unavailable;
                }

                _pendingSince = 0;

                if (status == AttachedPluginInstance.ReleaseStatus.Unavailable)
                {
                    Failed = true;
                    _last = true;
                }

                _count = 0;
            }

            if (_last)
            {
                Complete();
            }
        }

        private void Complete()
        {
            _detachedTracker?.CompleteDetach();
            _detachedTracker = null;
            _node = null;
            Volatile.Write(ref _completed, 1);
        }
    }

    // Live events after the scheduled ones; a replaced source releases its notes first.
    private int CollectLive(in AudioRenderContext context, int count)
    {
        var source = Volatile.Read(ref _liveSource);
        var free = _events.AsSpan(count);
        if (!ReferenceEquals(source, _liveActive))
        {
            if (_liveActive is { } replaced)
            {
                var released = replaced.Release(free);
                count += released;
                free = free[released..];
            }

            _liveActive = source;
        }

        return source is null ? count : count + source.Render(context, free);
    }

    // Releases what sounds (at the given offset) and moves the cursors to a song frame.
    private int Relocate(PluginSchedule schedule, long songFrame, int offset, int count)
    {
        count = ReleaseSounding(count, offset);
        _cursorSchedule = schedule;
        _nextEvent = schedule.FirstEventAt(songFrame);
        _nextParameter = schedule.FirstParameterAt(songFrame);
        return count;
    }

    private int DrainDeferred(Span<PluginEvent> into)
    {
        var count = Math.Min(_deferredEventCount, into.Length);
        _deferredEvents.AsSpan(0, count).CopyTo(into);
        _deferredEventCount -= count;
        if (_deferredEventCount > 0)
        {
            Array.Copy(_deferredEvents, count, _deferredEvents, 0, _deferredEventCount);
        }

        return count;
    }

    private void AppendDeferred(ReadOnlySpan<PluginEvent> events)
    {
        foreach (ref readonly var e in events)
        {
            _deferredEvents[_deferredEventCount++] = e.WithSampleOffset(0);
        }
    }

    // Takes a new schedule at a continuous song position: notes it still holds there keep sounding (their note-offs come
    // from it), the others are released.
    private int Replace(PluginSchedule schedule, long songFrame, int count)
    {
        for (var slot = 0; slot < NoteSlots && count < _events.Length; slot++)
        {
            if (_sounding[slot] && !schedule.Sounds(slot, songFrame))
            {
                _sounding[slot] = false;
                _events[count++] = PluginEvent.NoteOff(0, slot >> 7, slot & 127);
            }
        }

        _cursorSchedule = schedule;
        _nextEvent = schedule.FirstEventAt(songFrame);
        _nextParameter = schedule.FirstParameterAt(songFrame);
        return count;
    }

    // Events and parameter changes in song frames [songFrame, songFrame + frames), placed from block offset `offset`.
    private int Collect(PluginSchedule schedule, long songFrame, int frames, int offset, int count)
    {
        var end = songFrame + frames;
        var events = schedule.Events;
        while (_nextEvent < events.Length && events[_nextEvent].Frame < end)
        {
            var scheduled = events[_nextEvent++];
            if (scheduled.Frame < songFrame)
            {
                continue;
            }

            if (count < _events.Length)
            {
                var e = scheduled.Event.WithSampleOffset(offset + (int)(scheduled.Frame - songFrame));
                Track(e);
                _events[count++] = e;
            }
            else
            {
                Interlocked.Increment(ref _droppedEvents);
            }
        }

        var parameters = schedule.Parameters;
        while (_nextParameter < parameters.Length && parameters[_nextParameter].Frame < end)
        {
            var change = parameters[_nextParameter++];
            if (change.Frame >= songFrame)
            {
                _instance.QueueParameterChange(change.Parameter, change.Value, offset + (int)(change.Frame - songFrame));
            }
        }

        return count;
    }

    private static void Deinterleave(StereoBuffer input, Span<float> planar, int channels, int frames)
    {
        if (channels == 0)
        {
            return;
        }

        if (channels == 1)
        {
            for (var i = 0; i < frames; i++)
            {
                planar[i] = 0.5f * (input.Left[i] + input.Right[i]);
            }

            return;
        }

        planar.Clear();
        input.Left.CopyTo(planar);
        input.Right.CopyTo(planar[frames..]);
    }

    // Note-offs at offset 0 for every note this node started and has not ended.
    private int ReleaseSounding(int count, int offset)
    {
        for (var slot = 0; slot < NoteSlots && count < _events.Length; slot++)
        {
            if (_sounding[slot])
            {
                _sounding[slot] = false;
                _events[count++] = PluginEvent.NoteOff(offset, slot >> 7, slot & 127);
            }
        }

        return count;
    }

    // Keeps the notes the plugin put out and has not ended (counted per key), and the sustain pedals it holds down.
    private int Emit(int count)
    {
        count = Math.Clamp(count, 0, _outputEvents.Length);
        for (var i = 0; i < count; i++)
        {
            var e = _outputEvents[i];
            if (e.Channel >= 16 || e.Data1 >= 128)
            {
                continue;
            }

            if (e.Kind is PluginEventKind.NoteOn or PluginEventKind.NoteOff)
            {
                var slot = PluginSchedule.SlotOf(e);
                if (PluginSchedule.IsNoteOn(e))
                {
                    if (_emitted[slot] < byte.MaxValue)
                    {
                        _emitted[slot]++;
                        _emittedCount++;
                    }
                }
                else if (_emitted[slot] > 0)
                {
                    _emitted[slot]--;
                    _emittedCount--;
                }
            }
            else if (e.Kind == PluginEventKind.ControlChange && e.Data1 == Sustain)
            {
                _pedals[e.Channel] = e.Data2 >= 64;
            }
        }

        return count;
    }

    // A block the plugin did not deliver puts out, at its start, sustain pedals up and a release for every note the plugin
    // put out and has not ended. Those releases are owed until they go out: what does not fit in one block goes out ahead
    // of the next block's events, delivered or not, so nothing stays sounding when the plugin recovers.
    private void PublishEvents(in AudioRenderContext context, bool delivered, int outputCount,
        PluginEventOutput.Selection? listeners, PluginEventOutput.Selection currentListeners)
    {
        if (!delivered)
        {
            OweEmitted();
        }

        var released = _owedCount > 0 ? ReleaseOwed(_published.AsSpan(0, _outputEvents.Length)) : 0;
        if (!delivered)
        {
            Publish(context, _published, released, listeners, currentListeners);
            return;
        }

        var emitted = Emit(outputCount);
        if (released == 0)
        {
            Publish(context, _outputEvents, emitted, listeners, currentListeners);
            return;
        }

        _outputEvents.AsSpan(0, emitted).CopyTo(_published.AsSpan(released));
        Publish(context, _published, released + emitted, listeners, currentListeners);
    }

    private void Publish(in AudioRenderContext context, PluginEvent[] events, int count, PluginEventOutput.Selection? listeners,
        PluginEventOutput.Selection currentListeners)
    {
        BlockEvents = events;
        BlockEventCount = count;
        EventOutput.Publish(context, events.AsSpan(0, count), listeners, currentListeners);
    }

    // Moves what the plugin sounds into what is owed a release.
    private void OweEmitted()
    {
        for (var channel = 0; channel < _pedals.Length; channel++)
        {
            if (_pedals[channel])
            {
                _pedals[channel] = false;
                _owedPedals[channel] = true;
                _owedCount++;
            }
        }

        for (var slot = 0; _emittedCount > 0 && slot < NoteSlots; slot++)
        {
            var notes = _emitted[slot];
            if (notes > 0)
            {
                _emitted[slot] = 0;
                _emittedCount -= notes;
                var owed = Math.Min(byte.MaxValue, _owed[slot] + notes);
                _owedCount += owed - _owed[slot];
                _owed[slot] = (byte)owed;
            }
        }
    }

    // Owed releases at offset 0, pedals first, while they fit.
    private int ReleaseOwed(Span<PluginEvent> target)
    {
        var count = 0;
        for (var channel = 0; channel < _owedPedals.Length && count < target.Length; channel++)
        {
            if (_owedPedals[channel])
            {
                _owedPedals[channel] = false;
                _owedCount--;
                target[count++] = PluginEvent.ControlChange(0, channel, Sustain, 0);
            }
        }

        for (var slot = 0; _owedCount > 0 && slot < NoteSlots && count < target.Length; slot++)
        {
            while (_owed[slot] > 0 && count < target.Length)
            {
                _owed[slot]--;
                _owedCount--;
                target[count++] = PluginEvent.NoteOff(0, slot >> 7, slot & 127);
            }
        }

        return count;
    }

    private void Track(in PluginEvent e)
    {
        if (e.Kind is PluginEventKind.NoteOn or PluginEventKind.NoteOff)
        {
            _sounding[PluginSchedule.SlotOf(e)] = PluginSchedule.IsNoteOn(e);
        }
    }
}
