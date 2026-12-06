using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Wire;
using Bluestone.Playback;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Signal.Live;
using PluginTransport = Bluestone.Plugins.Protocol.Exchange.TransportState;

namespace Bluestone.Application.Live;

/// <summary>
/// Runs one track's live route (ADR 0035): its stages as a <see cref="LiveChain"/> on the live clock, and the target.
/// A route to a plugin instrument runs on the audio thread, inside the instrument's <see cref="PluginNode"/>, one audio
/// block at a time (<see cref="ILiveEventSource"/>); any other route runs where <see cref="LiveInput"/> pumps it: on
/// the thread that posts input, and on the live thread for what happens later (arpeggiator steps, plugin effect
/// blocks). Either way exactly one thread processes it at a time. Input is queued lock-free; processing allocates
/// nothing. Every event the route puts out reaches the target; the route counts the notes and pedals it sounds there
/// (<see cref="LiveNoteLedger"/>), so <see cref="ILiveEventSource.Release"/> or <see cref="ReleaseNow"/> ends every one.
/// </summary>
/// <remarks>
/// <para>
/// A route from a run-time source (ADR 0056, <see cref="LiveRoutePlan.Source"/>) takes no posted input: it listens to the
/// source's node and plays what the plugin puts out, in playback and live alike. The source owns its note-offs: a stop or a
/// jump releases nothing here (the source's node releases the notes it was given, and the plugin ends what it made). The
/// route releases what it sounds only when the source stops handing it blocks (removed, or its node not rendered), when it
/// is detached, or when a release could not be delivered.
/// </para>
/// <para>
/// Into a plugin instrument, the graph renders the source first, so its events of a block are played in the same block at
/// their own frames (<see cref="LiveEvent.Frame"/>), system exclusive messages included. Elsewhere they pass through a
/// lock-free ring to where the route is pumped and are placed at the start of its next block: an external output loses
/// the frames, and system exclusive messages are not carried there (an external output cannot send them yet).
/// </para>
/// </remarks>
internal sealed class LiveRunner : ILiveEventSource
{
    private LiveRoutePlan _plan;
    private long _appliedJunctionVersion;

    private const int Capacity = 512;

    // Input waiting for a block; more is dropped (and counted), so a route whose node is not rendered cannot grow without bound.
    private const int MaxQueued = 4096;

    // A source that has handed the ring nothing for this long no longer renders: what the route sounds is released.
    private static readonly TimeSpan SilentSource = TimeSpan.FromMilliseconds(250);
    private readonly ConcurrentQueue<(LiveEvent Event, TimeSpan Timestamp)> _queue = new();
    private readonly LiveChain _chain;
    private ImmutableArray<LiveJunction> _appliedJunctions;
    private long _sourceFailureVersion;
    private readonly LiveEventBuffer _input = new(Capacity);
    private readonly LiveEventBuffer _output = new(Capacity);
    private readonly LiveEventBuffer _releases = new(Capacity);
    private readonly LiveNoteLedger _ledger = new();
    private readonly LiveSystemExclusiveStore _systemExclusive;
    private readonly Ppqn _ppqn;
    private readonly IMidiOutput? _external;
    private readonly IPlaybackTransport? _engine;
    private readonly LiveLatencyMeter? _latency;
    private readonly int _fixedFrames;
    private readonly int _sampleRate;
    private readonly SourceEventInbox? _inbox;
    private readonly LiveEventRing? _ring;
    private readonly SourceTap? _tap;
    private int _generation;
    private int _activeGeneration;
    private long _lastHeard;
    private bool _releaseOwed;
    private long _pumpedFrame;
    private double _tick;
    private TimeSpan _clock = TimeSpan.MinValue;
    private TimeSpan _nextBlock;
    private long _pumpedTo;
    private bool _released;
    private int _queued;
    private long _overflow;

    private LiveRunner(LiveRoutePlan plan, LiveChain chain, Ppqn ppqn, IMidiOutput? external, IPlaybackTransport? engine, PluginNode? node, LiveLatencyMeter? latency, int fixedFrames, int sampleRate, PluginNode? source = null, LiveSystemExclusiveStore? systemExclusive = null)
    {
        _plan = plan;
        SourceNode = source;
        _sourceFailureVersion = source?.EventOutput.FailureVersion ?? 0;
        if (source is not null)
        {
            if (node is not null)
            {
                _inbox = new SourceEventInbox(Capacity);
            }
            else
            {
                _ring = new LiveEventRing(Capacity * 4);
            }

            _tap = new SourceTap(this, 0);
        }

        _systemExclusive = systemExclusive ?? new LiveSystemExclusiveStore();
        _chain = chain;
        _appliedJunctions = plan.Junctions;
        _ppqn = ppqn;
        _external = external;
        _engine = engine;
        Node = node;
        _latency = latency;
        _fixedFrames = fixedFrames;
        _sampleRate = sampleRate;
    }

    public LiveRoutePlan Plan => Volatile.Read(ref _plan);

    public LiveNoteTelemetry Notes => _chain.Notes;

    public long FirstGraphVersion { get; set; }

    internal void RefreshJunctions(LiveRoutePlan plan, bool applyObservations, long version)
    {
        if (!Plan.IsSameAs(plan))
        {
            throw new ArgumentException("Only a route with the same execution may refresh its observation points.", nameof(plan));
        }

        Volatile.Write(ref _plan, plan);
        if (applyObservations)
        {
            ApplyJunctions(plan.Junctions, version);
        }
    }

    internal bool ApplyJunctions(ImmutableArray<LiveJunction> junctions, long version)
    {
        if (version < _appliedJunctionVersion)
        {
            return false;
        }

        if (_appliedJunctions.SequenceEqual(junctions))
        {
            _appliedJunctionVersion = version;
            return false;
        }

        if (!IsRemote)
        {
            _chain.Notes.SetJunctions(junctions);
        }

        _appliedJunctions = junctions;
        _appliedJunctionVersion = version;
        return true;
    }

    /// <summary>The instrument's node when the route ends at a plugin instrument that the audio engine plays.</summary>
    public PluginNode? Node { get; }

    /// <summary>The run-time source's node, for a route from one (ADR 0056) while the audio engine plays it here.</summary>
    public PluginNode? SourceNode { get; }

    /// <summary>What listens to <see cref="SourceNode"/> for the route (add it to the node's event output), or null.</summary>
    public IPluginEventListener? SourceListener => _tap;

    /// <summary>Runs on the audio thread (a plugin instrument) rather than where input is posted.</summary>
    public bool IsAudioDriven => Node is not null;

    /// <summary>Whether the engine process runs this route (<see cref="ILiveRemote"/>); it is then only a placeholder here.</summary>
    public bool IsRemote { get; private init; }

    /// <summary>The engine's id for this route once it runs there, or -1.</summary>
    public int RemoteRoute { get; set; } = -1;

    /// <summary>The output a remote route plays to.</summary>
    public IMidiOutput? External => _external;

    /// <summary>Whether input posted now can be heard.</summary>
    public bool CanPlay => (IsRemote || Plan.Source is null || SourceNode is not null)
        && (Plan.Target == LiveTargetKind.External ? _external is not null : Plan.Target == LiveTargetKind.Software && (IsRemote || Node is not null));

    public EndpointDescriptor? ExternalEndpoint => _external?.Endpoint;

    /// <summary>Frames from the instrument's output until the master puts it out (see <see cref="AudioGraph.DelayToMasterOf"/>). Any thread.</summary>
    public int DelayToMasterFrames { get; set; }

    /// <summary>Tempo while the transport is stopped (the tempo at the playhead). Any thread.</summary>
    public double StoppedTempo { get; set; } = 120;

    /// <summary>Plugin MIDI effect stages on the route, for tests and status.</summary>
    public IReadOnlyList<PluginLiveStage> PluginStages { get; private init; } = [];

    /// <summary>Events lost because a block held more than the buffers' capacity.</summary>
    public long Dropped => _chain.Dropped + _input.Dropped + _output.Dropped + Interlocked.Read(ref _overflow) + (_ring?.Dropped ?? 0) + (_inbox?.Dropped ?? 0) + _systemExclusive.Dropped;

    public static LiveRunner Create(LiveRoutePlan plan, LiveContext context, LiveLatencyMeter latency)
    {
        // A route the engine can run is not built here: it only stands for the engine's (ADR 0044).
        if (context.Remote is { } remote && plan.Target == LiveTargetKind.External && plan.Endpoint is { } target
            && context.Outputs.GetValueOrDefault(target.Id) is { } remoteOutput && remote.CanRun(plan, remoteOutput))
        {
            return new LiveRunner(plan, new LiveChain([], 1), context.Ppqn, remoteOutput, context.Engine, null, null, 0, 48_000) { IsRemote = true };
        }

        // The engine renders a plugin instrument's route in its callback and pumps a source-only observer.
        if (context.Remote is { } engine && plan.Target != LiveTargetKind.External && engine.CanRun(plan, null))
        {
            return new LiveRunner(plan, new LiveChain([], 1), context.Ppqn, null, context.Engine, null, null, 0, 48_000) { IsRemote = true };
        }

        var systemExclusive = new LiveSystemExclusiveStore();
        var stages = new List<(ILiveProcessor, EventClass)>();
        var plugins = new List<PluginLiveStage>();
        foreach (var stage in plan.Stages)
        {
            if (stage.Mapping is { } mapping)
            {
                stages.Add((new LiveMappingProcessor(mapping), LiveMappingProcessor.Handles));
            }
            else if (stage.Channel is { } channel)
            {
                stages.Add((new LiveChannelProcessor(channel), EventClass.Notes | EventClass.Controllers | EventClass.Programs));
            }
            else if (stage.Device is { } device)
            {
                var before = stages.Count;
                if (context.Devices.CreateLiveStage(device, context.Ppqn) is { } builtIn)
                {
                    stages.Add(builtIn);
                }
                else if (context.Devices.Find(device.Definition.Id) is { } definition)
                {
                    if (context.Plugins(device.Id) is { } instance)
                    {
                        // Its output is played in the same block, as the engine runs it (depth 1): no pipelining block late.
                        instance.RequestPipelineDepth(1);
                        var plugin = new PluginLiveStage(instance, systemExclusive);
                        plugins.Add(plugin);
                        stages.Add((plugin, definition.Handles));
                    }
                    else if (definition.Produces.HasFlag(SignalKinds.Events))
                    {
                        // Its output replaces its input (ADR 0056): with no instance to run, it puts out nothing.
                        stages.Add((LiveSilentProcessor.Instance, definition.Handles));
                    }
                }

                // A device that runs nowhere and passes events on passes them through unchanged, as at plan time.
                if (stages.Count == before)
                {
                    stages.Add((LiveSilentProcessor.Instance, EventClass.None));
                }
            }
        }

        IMidiOutput? external = null;
        PluginNode? node = null;
        if (plan.Target == LiveTargetKind.External && plan.Endpoint is { } endpoint)
        {
            external = context.Outputs.GetValueOrDefault(endpoint.Id);
        }
        else if (plan.Target == LiveTargetKind.Software && plan.Instrument is { } instrument)
        {
            node = context.Nodes?.GetValueOrDefault(instrument);
        }

        var source = plan.Source is { } from ? context.Nodes?.GetValueOrDefault(from) : null;

        // A route with plugin effects that the live thread runs needs fixed blocks at their rate (one block size throughout).
        var rate = plugins.Count > 0 ? (int)plugins[0].Instance.Request.SampleRate : 48_000;
        var fixedFrames = node is null && plugins.Count > 0 ? plugins.Min(p => Math.Min(LiveInput.EffectBlockFrames, p.Instance.Request.MaxBlockFrames)) : 0;
        return new LiveRunner(plan, new LiveChain(stages, Capacity, plan.Junctions), context.Ppqn, external, context.Engine, node, node is null || plan.Source is not null ? null : latency, fixedFrames, rate, source, systemExclusive)
        {
            PluginStages = plugins,
        };
    }

    /// <summary>Queues input; it is processed in the next block. Any thread.</summary>
    public void Enqueue(in LiveEvent e, TimeSpan timestamp)
    {
        if (Interlocked.Increment(ref _queued) > MaxQueued)
        {
            Interlocked.Decrement(ref _queued);
            Interlocked.Increment(ref _overflow);
            return;
        }

        _queue.Enqueue((e, timestamp));
    }

    /// <summary>
    /// Stops taking what the source hands on (ADR 0056): anything it queued is discarded, and the route releases what it
    /// sounds before it plays anything else. Control thread, when the route is retired.
    /// </summary>
    public void Detach() => Interlocked.Increment(ref _generation);

    /// <summary>Advances a route the audio engine does not run to <paramref name="now"/>, sending what it puts out. One thread at a time.</summary>
    public void Pump(TimeSpan now, double tempo)
    {
        if (IsAudioDriven || IsRemote || _released || Plan.Source is not null && SourceNode is null)
        {
            return;
        }

        if (_clock == TimeSpan.MinValue)
        {
            _clock = now;
            _nextBlock = now;
        }

        if (_fixedFrames == 0)
        {
            // Up to and including the tick that is due now, so a step falls exactly when it is due.
            _tick += Math.Max(0, (now - _clock).TotalSeconds) * TicksPerSecond(tempo);
            _clock = now;
            var end = Math.Max(_pumpedTo, (long)Math.Floor(_tick + 1e-6) + 1);
            var block = new LiveBlock(_pumpedTo, end);
            _pumpedTo = end;
            _systemExclusive.BeginBlock();
            Run(block, TransportAt(_engine, now, tempo, _sampleRate, _pumpedFrame));
            Send();
            return;
        }

        // Fixed blocks: each runs once its start has come; with input waiting, the next one runs at once (up to a block early).
        var period = TimeSpan.FromSeconds((double)_fixedFrames / _sampleRate);
        if (now - _nextBlock > TimeSpan.FromSeconds(1))
        {
            _nextBlock = now;
        }

        while (_nextBlock <= now || ((!_queue.IsEmpty || _ring?.IsEmpty == false) && _nextBlock <= now + period))
        {
            var transport = TransportAt(_engine, _nextBlock, tempo, _sampleRate, _pumpedFrame);
            var block = Advance(period.TotalSeconds * TicksPerSecond(tempo), _fixedFrames);
            _nextBlock += period;
            _systemExclusive.BeginBlock();
            Run(block, transport);
            _pumpedFrame += _fixedFrames;
            Send();
        }
    }

    /// <summary>
    /// The transport for plugin stages of a block pumped at <paramref name="time"/> (ADR 0056): while the song plays, its
    /// position then, so tempo-synced effects follow the song; stopped, <paramref name="freeFrame"/>, the route's own count.
    /// </summary>
    internal static PluginTransport TransportAt(IPlaybackTransport? engine, TimeSpan time, double tempo, int sampleRate, long freeFrame) =>
        engine is not null && engine.TryGetSongTimeAt(time, out var position)
            ? new PluginTransport((long)Math.Round(position.SongTime.TotalSeconds * sampleRate), tempo, true)
            : new PluginTransport(freeFrame, tempo, false);

    /// <summary>The room for the system exclusive messages of the route's block, for tests.</summary>
    internal LiveSystemExclusiveStore SystemExclusive => _systemExclusive;

    /// <summary>Ends every note the route sounds, sending the releases now. For routes the audio engine does not run.</summary>
    public void ReleaseNow()
    {
        if (IsAudioDriven || IsRemote || _released)
        {
            return;
        }

        _released = true;
        Detach();
        var start = _fixedFrames == 0 ? _pumpedTo : (long)_tick;
        ReleaseExternal(new LiveBlock(start, start, _fixedFrames));
    }

    // A run-time source's events of a block (ADR 0056), heard through the tap of binding `generation`. The audio thread,
    // before the target renders the block.
    private void Receive(long graphVersion, int generation, ReadOnlySpan<PluginEvent> events, long sourceVersion, int retiredReleaseCount)
    {
        if (graphVersion < FirstGraphVersion || generation != Volatile.Read(ref _generation))
        {
            return;
        }

        if (_inbox is { } inbox)
        {
            inbox.Write(generation, sourceVersion, events, retiredReleaseCount);
        }
        else if (_ring is { } ring)
        {
            Volatile.Write(ref _lastHeard, Stopwatch.GetTimestamp());
            for (var index = 0; index < events.Length; index++)
            {
                var e = events[index];
                // A system exclusive message does not go through the ring: an external output cannot send it.
                if (PluginLiveStage.FromPlugin(e, default) is { } live)
                {
                    ring.TryWrite(live with { IsRetiredRelease = index < retiredReleaseCount }, generation, sourceVersion);
                }
            }
        }
    }

    public int Render(in AudioRenderContext context, Span<PluginEvent> events)
    {
        if (context.RouteVersion < FirstGraphVersion)
        {
            return 0;
        }

        _systemExclusive.BeginBlock();
        var tempo = context.Playing ? context.Tempo : StoppedTempo;
        foreach (var stage in PluginStages)
        {
            stage.Transport = new PluginTransport(context.SongFrame, tempo, context.Playing);
        }

        if (_inbox is { } inbox)
        {
            return RenderFromSource(context, inbox, tempo, events);
        }

        var block = Advance((double)context.Frames / context.SampleRate * TicksPerSecond(tempo), context.Frames);
        if (_latency is { } meter && context.HeardTimestamp != 0 && Node is { } node)
        {
            // What follows the block's start: the effects' and the instrument's latency, and its way to the master.
            var heard = Stopwatch.GetElapsedTime(0, context.HeardTimestamp);
            var effects = 0;
            foreach (var stage in PluginStages)
            {
                effects += stage.Instance.ReportedLatencyFrames;
            }

            var after = TimeSpan.FromSeconds((double)(effects + node.LatencyFrames + DelayToMasterFrames) / context.SampleRate);
            Run(block, null, heard + after, meter);
        }
        else
        {
            Run(block, null);
        }

        return Emit(block, events, 0);
    }

    // A route from a run-time source: a release it owes first, then what the source put out this block, at its frames.
    private int RenderFromSource(in AudioRenderContext context, SourceEventInbox inbox, double tempo, Span<PluginEvent> events)
    {
        var sourceFailureChanged = ObserveSourceFailure();
        var generation = Volatile.Read(ref _generation);
        var received = inbox.Take(generation, out var heard, out var lostRelease);
        if (SourceNode is { } source && Node is { } target && target.Loops(source))
        {
            // A route that would close a loop is refused (ADR 0056): nothing it queued is played.
            received = default;
            heard = false;
        }

        if (generation != _activeGeneration || !heard || lostRelease)
        {
            // Rebound or detached (what the old binding queued was not taken), not handed a block, or a release was lost.
            _activeGeneration = generation;
            _releaseOwed |= _ledger.Any || lostRelease;
            if (!_releaseOwed && _chain.Notes.Any)
            {
                _chain.ClearObservationsFromStage(0);
            }
        }

        var count = _releaseOwed ? Release(events) : 0;
        var block = Advance((double)context.Frames / context.SampleRate * TicksPerSecond(tempo), context.Frames);
        _input.Clear();
        for (var index = 0; index < received.Length; index++)
        {
            var e = received[index];
            if (PluginLiveStage.FromPlugin(e, block, _systemExclusive) is { } live)
            {
                _input.Add(live with
                {
                    IsRetiredRelease = inbox.IsRetiredRelease(index),
                    SourceVersion = inbox.SourceVersionAt(index),
                    HasSourceVersion = true,
                });
            }
        }

        sourceFailureChanged |= ObserveSourceFailure();
        if (sourceFailureChanged)
        {
            _chain.ClearObservationsUnlessSourceVersion(_sourceFailureVersion);
        }

        _output.Clear();
        _chain.Process(block, _input.Events, _output);

        return Emit(block, events, count);
    }

    // What the chain put out this block into the instrument, after `count` events already there. When it does not fit,
    // note-ons go first; a note-off that still does not fit leaves a release owed.
    private int Emit(in LiveBlock block, Span<PluginEvent> events, int count)
    {
        var output = _output.Events;
        var cut = LiveNoteLedger.NoteOnCut(output, events.Length - count);
        for (var i = 0; i < output.Length; i++)
        {
            var e = output[i];
            if (Stray(e))
            {
                continue;
            }

            if ((e.IsNoteOn && i >= cut) || count == events.Length)
            {
                Interlocked.Increment(ref _overflow);
                _releaseOwed |= e.IsNoteOff;
                continue;
            }

            if (PluginLiveStage.ToPlugin(e, block.OffsetOf(e)) is { } plugin)
            {
                _ledger.Track(e);
                events[count++] = plugin;
            }
        }

        return count;
    }

    public int Release(Span<PluginEvent> events)
    {
        var block = new LiveBlock((long)_tick, (long)_tick, Node?.Processor.MaxBlockFrames ?? 0);
        _output.Clear();
        _chain.Release(block, _output);
        var count = 0;
        foreach (var e in _output.Events)
        {
            if (count < events.Length && PluginLiveStage.ToPlugin(e, 0) is { } plugin)
            {
                _ledger.Track(e);
                events[count++] = plugin;
            }
        }

        _releases.Clear();
        _releaseOwed = !_ledger.Release(block.StartTick, _releases, events.Length - count);
        foreach (var e in _releases.Events)
        {
            events[count++] = PluginLiveStage.ToPlugin(e, 0)!.Value;
        }

        return count;
    }

    // Played input (a key up after its note was released on a rebuild) sends no note-off for a note the route does not
    // sound. A source's events all go on (ADR 0056): it owns its note-offs, overlapping notes on one key included.
    private bool Stray(in LiveEvent e) => Plan.Source is null && e.IsNoteOff && !_ledger.Sounds(e);

    private double TicksPerSecond(double tempo) => tempo / 60 * _ppqn.TicksPerQuarterNote;

    private LiveBlock Advance(double ticks, int frames)
    {
        var origin = _tick;
        var start = (long)origin;
        _tick += ticks;
        return new LiveBlock(start, Math.Max(start, (long)_tick), frames, origin, ticks > 0 ? frames / ticks : 0);
    }

    // Drains the queue into this block (input is placed at its start: it is played now) and runs the chain.
    private void Run(in LiveBlock block, PluginTransport? transport, TimeSpan heard = default, LiveLatencyMeter? meter = null)
    {
        _input.Clear();
        var sourceFailureChanged = ObserveSourceFailure();
        if (transport is { } now)
        {
            foreach (var stage in PluginStages)
            {
                stage.Transport = now;
            }
        }

        if (_ring is { } ring)
        {
            // A source's output, placed at the block's start; what a retired binding queued is discarded, and the route
            // releases what it sounds before playing the new binding's events.
            var generation = Volatile.Read(ref _generation);
            if (generation != _activeGeneration)
            {
                _activeGeneration = generation;
                ReleaseExternal(block);
            }

            while (_input.Count < _input.Capacity && ring.TryRead(out var e, out var written, out var writtenSourceVersion))
            {
                if (written == generation)
                {
                    _input.Add(e.At(block.StartTick) with { SourceVersion = writtenSourceVersion, HasSourceVersion = true });
                }
            }

            if ((_ledger.Any || _chain.Notes.Any) && Stopwatch.GetElapsedTime(Volatile.Read(ref _lastHeard)) > SilentSource)
            {
                if (_ledger.Any)
                {
                    ReleaseExternal(block);
                }
                else
                {
                    _chain.ClearObservationsFromStage(0);
                }
            }
        }

        while (_input.Count < _input.Capacity && _queue.TryDequeue(out var queued))
        {
            Interlocked.Decrement(ref _queued);
            _input.Add(queued.Event.At(block.StartTick));
            if (meter is not null && queued.Event.IsNoteOn)
            {
                meter.Record(heard - queued.Timestamp);
            }
        }

        sourceFailureChanged |= ObserveSourceFailure();
        if (sourceFailureChanged)
        {
            _chain.ClearObservationsUnlessSourceVersion(_sourceFailureVersion);
        }

        _output.Clear();
        _chain.Process(block, _input.Events, _output);
    }

    // A version survives a failure and recovery between route pumps.
    private bool ObserveSourceFailure()
    {
        if (SourceNode is not { } source)
        {
            return false;
        }

        var version = source.EventOutput.FailureVersion;
        if (version != Volatile.Read(ref _sourceFailureVersion))
        {
            Volatile.Write(ref _sourceFailureVersion, version);
            return true;
        }

        return false;
    }

    // Sends what the chain put out to the output; a release the ring could not deliver is honored after it.
    private void Send()
    {
        if (_external is not null)
        {
            foreach (var e in _output.Events)
            {
                if (!Stray(e))
                {
                    _ledger.Track(e);
                    SendExternal(e);
                }
            }
        }

        if (_ring is { } ring && ring.TakeRelease())
        {
            var tick = (long)_tick;
            ReleaseExternal(new LiveBlock(tick, tick, _fixedFrames));
        }
    }

    // Ends everything the route sounds at an output: the chain's releases, then every note and pedal still counted.
    private void ReleaseExternal(in LiveBlock block)
    {
        _output.Clear();
        _chain.Release(block, _output);
        if (_external is null)
        {
            return;
        }

        foreach (var e in _output.Events)
        {
            _ledger.Track(e);
            SendExternal(e);
        }

        _releases.Clear();
        while (!_ledger.Release(block.StartTick, _releases, _releases.Capacity))
        {
            Flush();
        }

        Flush();
    }

    private void Flush()
    {
        foreach (var e in _releases.Events)
        {
            SendExternal(e);
        }

        _releases.Clear();
    }

    private void SendExternal(in LiveEvent e)
    {
        if (_external is { } output && _engine is { } engine && ChannelMessage.TryCreate(e.Status, e.Data1, e.Kind is LiveEventKind.ProgramChange or LiveEventKind.ChannelPressure ? (byte)0 : e.Data2, out var message))
        {
            engine.SendNow(output, message);
        }
    }

    // The route's ear on its source's node for one binding generation.
    private sealed class SourceTap(LiveRunner route, int generation) : IPluginEventListener
    {
        public void Receive(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events) =>
            route.Receive(context.RouteVersion, generation, events, route.SourceNode?.EventOutput.FailureVersion ?? 0, 0);

        public void Receive(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events, long failureVersion, int retiredReleaseCount) =>
            route.Receive(context.RouteVersion, generation, events, failureVersion, retiredReleaseCount);
    }
}

/// <summary>Live input's latency from the input's timestamp to when its first frame is heard, measured as it is played.</summary>
public sealed class LiveLatencyMeter
{
    private long _count;
    private long _sumTicks;
    private long _minTicks = long.MaxValue;
    private long _maxTicks;

    /// <summary>A note-on measured on the audio thread. Lock-free.</summary>
    internal void Record(TimeSpan latency)
    {
        var ticks = latency.Ticks;
        Interlocked.Increment(ref _count);
        Interlocked.Add(ref _sumTicks, ticks);
        long seen;
        while (ticks < (seen = Interlocked.Read(ref _minTicks)) && Interlocked.CompareExchange(ref _minTicks, ticks, seen) != seen)
        {
        }

        while (ticks > (seen = Interlocked.Read(ref _maxTicks)) && Interlocked.CompareExchange(ref _maxTicks, ticks, seen) != seen)
        {
        }
    }

    /// <summary>Note-ons measured, and their average, shortest, and longest latency.</summary>
    public LiveLatency Read()
    {
        var count = Interlocked.Read(ref _count);
        return count == 0
            ? new LiveLatency(0, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero)
            : new LiveLatency(count, TimeSpan.FromTicks(Interlocked.Read(ref _sumTicks) / count), TimeSpan.FromTicks(Interlocked.Read(ref _minTicks)), TimeSpan.FromTicks(Interlocked.Read(ref _maxTicks)));
    }

    public void Reset()
    {
        Interlocked.Exchange(ref _count, 0);
        Interlocked.Exchange(ref _sumTicks, 0);
        Interlocked.Exchange(ref _minTicks, long.MaxValue);
        Interlocked.Exchange(ref _maxTicks, 0);
    }
}

/// <summary>Measured live-input latency: from a note's input timestamp until it is heard (device-reported output latency included).</summary>
public readonly record struct LiveLatency(long Count, TimeSpan Average, TimeSpan Min, TimeSpan Max);
