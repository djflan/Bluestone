using System.Diagnostics;
using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Engine.Protocol;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Wire;
using Bluestone.Playback;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Signal;
using Bluestone.Signal.Live;
using PluginTransport = Bluestone.Plugins.Protocol.Exchange.TransportState;

namespace Bluestone.Engine;

/// <summary>
/// One live route the engine runs (ADR 0035, 0044), as Bluestone's <c>LiveRunner</c> runs it: built-in live devices,
/// forced channels, and plugin MIDI effects, to an external instrument's output or into a plugin instrument of the audio
/// graph.
/// </summary>
/// <remarks>
/// <para>
/// To an output, input is played at once on the thread that receives it, and the live thread advances the route every
/// millisecond for what happens later (arpeggiator steps); with a plugin effect on the way it runs fixed blocks of
/// <see cref="EffectBlockFrames"/> instead, as the effect needs one block size throughout. The caller holds the engine's
/// route lock for those calls.
/// </para>
/// <para>
/// Into a plugin instrument (migration step 7) the route is the instrument node's <see cref="ILiveEventSource"/>: it
/// runs in the device callback, one audio block at a time. Input waits in a small fixed queue under its own lock (held
/// only to copy an event) and goes into the next block at its first frame; generated events (arpeggiator steps) land on
/// their own frame. Each note-on's latency, from its input timestamp to when it is heard (the plugins' latency and the
/// compensation on the way to the master included), goes to the <see cref="LiveMeter"/>.
/// </para>
/// <para>
/// A route from a plugin device (<see cref="Source"/>, ADR 0056) takes no input: it listens to that device's node in the
/// graph and plays exactly what it puts out. Into an instrument the events keep their sample offsets in the same block,
/// system exclusive messages included; to an output they go through a lock-free ring to the live thread, placed at the
/// start of its next pump (an output loses the offsets and is sent no system exclusive messages). The source owns its
/// note-offs: a stop or a jump releases nothing here. The route releases what it sounds (notes counted per key, and
/// sustain pedals) when it is rebound to another node or none, when the source stops handing it blocks, or when a
/// release could not be delivered; what a retired binding queued is never played.
/// </para>
/// <para>Processing allocates nothing.</para>
/// </remarks>
internal sealed class EngineRoute : ILiveEventSource
{
    /// <summary>The block a plugin MIDI effect gets when the live thread runs it (1.3 ms at 48 kHz), as in Bluestone.</summary>
    public const int EffectBlockFrames = 64;

    private const int Capacity = 512;
    private const int MaxQueued = 4096;

    // A source that has handed the ring nothing for this long no longer renders: what the route sounds is released.
    private static readonly TimeSpan SilentSource = TimeSpan.FromMilliseconds(250);
    private readonly LiveChain _chain;
    private readonly LiveEventBuffer _pending = new(Capacity);
    private readonly LiveEventBuffer _input = new(Capacity);
    private readonly LiveEventBuffer _output = new(Capacity);
    private readonly LiveEventBuffer _releases = new(Capacity);
    private readonly LiveNoteLedger _ledger = new();
    private readonly LiveSystemExclusiveStore _systemExclusive;
    private SetRoute _spec;
    private readonly Ppqn _ppqn;
    private readonly PlaybackEngine _engine;
    private readonly LiveMeter _meter;
    private readonly EnginePluginStage[] _plugins;
    private readonly int _fixedFrames;
    private readonly int _sampleRate;

    // Input waiting for the audio thread (a plugin instrument), under _inboxGate.
    private readonly Lock _inboxGate = new();
    private readonly (LiveEvent Event, long Timestamp)[] _inbox;
    private int _inboxStart;
    private int _inboxCount;
    private long _overflow;

    private double _tick;
    private TimeSpan _clock = TimeSpan.MinValue;
    private TimeSpan _nextBlock;
    private long _pumpedTo;
    private PluginNode? _node;
    private PluginNode? _sourceNode;
    private readonly SourceEventInbox? _received;
    private readonly LiveEventRing? _ring;
    private SourceTap? _tap;
    private int _generation;
    private int _activeGeneration;
    private long _lastHeard;
    private bool _releaseOwed;
    private long _pumpedFrame;
    private int _delayToMaster;
    private double _stoppedTempo = 120;
    private int _resetNotesAfterStreamClose;
    private int _observationsToClearGeneration = -1;
    private long _sourceFailureVersion;
    private readonly long _firstGraphId;

    private EngineRoute(SetRoute spec, IMidiOutput? output, LiveChain chain, Ppqn ppqn, PlaybackEngine engine, LiveMeter meter, EnginePluginStage[] plugins, int fixedFrames, int sampleRate, LiveSystemExclusiveStore systemExclusive)
    {
        _systemExclusive = systemExclusive;
        _spec = spec;
        _firstGraphId = spec.GraphId;
        Id = spec.Route;
        Track = spec.Track;
        Instrument = spec.Instrument;
        Source = spec.Source;
        Output = output;
        PluginDevices = [.. spec.Stages.Where(s => s.Plugin is not null).Select(s => s.Plugin!.Device)];
        _chain = chain;
        _ppqn = ppqn;
        _engine = engine;
        _meter = meter;
        _plugins = plugins;
        _fixedFrames = fixedFrames;
        _sampleRate = sampleRate;
        _inbox = Instrument is null || Source is not null ? [] : new (LiveEvent, long)[MaxQueued];
        if (Source is not null)
        {
            if (Instrument is not null)
            {
                _received = new SourceEventInbox(Capacity);
            }
            else
            {
                _ring = new LiveEventRing(Capacity * 4);
            }
        }
    }

    public int Id { get; }

    public SetRoute Spec => _spec;

    public Guid Track { get; }

    public LiveNoteTelemetry Notes => _chain.Notes;

    public bool CanRefreshJunctions(SetRoute spec, IMidiOutput? output)
    {
        var current = _spec;
        return current.Route == spec.Route
            && current.Track == spec.Track
            && current.Output == spec.Output
            && current.Ppqn == spec.Ppqn
            && current.Instrument == spec.Instrument
            && current.Source == spec.Source
            && ReferenceEquals(Output, output)
            && current.Stages.Length == spec.Stages.Length
            && current.Stages.Zip(spec.Stages).All(pair => SameStage(pair.First, pair.Second));
    }

    public void RefreshJunctions(SetRoute spec)
    {
        var junctions = spec.Junctions.IsDefault ? [] : spec.Junctions;
        _chain.Notes.SetJunctions([.. junctions.Select(junction => new LiveJunction(junction.Key, junction.Stage))]);
        _spec = spec;
    }

    /// <summary>The plugin device whose output the route starts from (ADR 0056), or null for a route from the track's input.</summary>
    public Guid? Source { get; }

    /// <summary>The plugin instrument the route plays (rendered in the device callback), or null for an output.</summary>
    public Guid? Instrument { get; }

    /// <summary>The output the route plays to, or null for a plugin instrument.</summary>
    public IMidiOutput? Output { get; }

    /// <summary>The plugin MIDI effects on the route, by device.</summary>
    public IReadOnlyList<Guid> PluginDevices { get; }

    public bool Released { get; private set; }

    /// <summary>The instrument node the route is the live source of now, if any. Under the route lock.</summary>
    public PluginNode? Node => _node;

    /// <summary>Events lost because a block or the queue was full.</summary>
    public long Dropped => _chain.Dropped + _input.Dropped + _output.Dropped + Interlocked.Read(ref _overflow) + (_ring?.Dropped ?? 0) + (_received?.Dropped ?? 0) + _systemExclusive.Dropped;

    /// <summary>The tempo while the transport is stopped (the tempo at the playhead). Any thread.</summary>
    public double StoppedTempo
    {
        get => Volatile.Read(ref _stoppedTempo);
        set => Volatile.Write(ref _stoppedTempo, value);
    }

    /// <summary>
    /// The route described by <paramref name="spec"/>. Built-in devices the engine has no live processor for are left
    /// out (they pass events through, as a device that runs nowhere does in Bluestone) and named in
    /// <paramref name="unknown"/>; a plugin effect gets its instance from <paramref name="plugin"/>.
    /// </summary>
    public static EngineRoute Create(SetRoute spec, IMidiOutput? output, PlaybackEngine engine, LiveMeter meter, Func<PluginStageSpec, IPluginProcessor> plugin, out string? unknown)
    {
        ArgumentNullException.ThrowIfNull(spec);
        unknown = null;
        var ppqn = new Ppqn(spec.Ppqn);
        var stages = new List<(ILiveProcessor, EventClass)>();
        var plugins = new List<EnginePluginStage>();
        var rate = 48_000;
        var systemExclusive = new LiveSystemExclusiveStore();
        foreach (var stage in spec.Stages)
        {
            if (!stage.Map.IsDefaultOrEmpty)
            {
                // With classes, a stand-in for a plugin effect that cannot run: nothing it handles passes it (ADR 0056).
                stages.Add(stage.Handles != 0
                    ? (LiveSilentProcessor.Instance, (EventClass)stage.Handles & EventClass.Transmitted)
                    : (new LiveMappingProcessor(stage.Map.AsSpan()), LiveMappingProcessor.Handles));
                continue;
            }

            if (stage.Channel >= 0)
            {
                stages.Add((new LiveChannelProcessor(Domain.Midi.MidiChannel.FromIndex(stage.Channel)), EventClass.Notes | EventClass.Controllers | EventClass.Programs));
                continue;
            }

            if (stage.Plugin is { } effect)
            {
                // The classes the plugin's device definition handles (ADR 0056); the others go around it.
                var pluginStage = new EnginePluginStage(plugin(effect), systemExclusive);
                if (plugins.Count == 0)
                {
                    rate = effect.SampleRate;
                }

                plugins.Add(pluginStage);
                stages.Add((pluginStage, stage.Handles == 0 ? EventClass.Transmitted : (EventClass)stage.Handles & EventClass.Transmitted));
                continue;
            }

            var id = new DeviceDefinitionId(stage.Device);
            if (DeviceCatalog.BuiltIn.Find(id) is not { } definition || DeviceCatalog.BuiltIn.CreateLiveProcessor(id, ppqn) is not { } processor)
            {
                unknown = stage.Device;
                stages.Add((LiveSilentProcessor.Instance, EventClass.None));
                continue;
            }

            foreach (var parameter in definition.Parameters)
            {
                var value = Find(stage, parameter.Id.Value);
                processor.SetParameter(parameter.Id, value is { } stored ? new Domain.Midi.ControlValue(stored) : parameter.DefaultValue);
            }

            stages.Add((processor, definition.Handles));
        }

        var fixedFrames = spec.Instrument is null && plugins.Count > 0 ? plugins.Min(p => Math.Min(EffectBlockFrames, p.Instance.MaxBlockFrames)) : 0;
        return new EngineRoute(spec, output, new LiveChain(stages, Capacity, spec.Junctions.Select(j => new LiveJunction(j.Key, j.Stage))), ppqn, engine, meter, [.. plugins], fixedFrames, rate, systemExclusive);
    }

    private static bool SameStage(RouteStageSpec first, RouteStageSpec second) =>
        first.Device == second.Device
        && first.Channel == second.Channel
        && first.Parameters.AsSpan().SequenceEqual(second.Parameters.AsSpan())
        && first.Plugin == second.Plugin
        && first.Handles == second.Handles
        && first.Map.AsSpan().SequenceEqual(second.Map.AsSpan());

    /// <summary>
    /// Makes the route the live source of <paramref name="node"/> (or of nothing), with the frames from the node's output
    /// to the master for the latency meter. Under the route lock; <paramref name="sets"/> holds each node's sources.
    /// </summary>
    public void Bind(PluginNode? node, int delayToMaster, Dictionary<PluginNode, LiveSourceSet> sets)
    {
        Volatile.Write(ref _delayToMaster, delayToMaster);
        if (ReferenceEquals(node, _node))
        {
            return;
        }

        Unbind(sets);
        _node = node;
        if (node is not null)
        {
            if (!sets.TryGetValue(node, out var set))
            {
                sets[node] = set = new LiveSourceSet();
            }

            set.Add(this);
            node.LiveSource = set;
        }
    }

    /// <summary>
    /// Listens to the source's node (<paramref name="node"/>, or nothing while the graph has none). Under the route lock.
    /// Anything the old binding queued is discarded, and the route releases what it sounds before it plays the new one's.
    /// </summary>
    public void BindSource(PluginNode? node)
    {
        if (ReferenceEquals(node, Volatile.Read(ref _sourceNode)))
        {
            return;
        }

        if (_tap is { } old)
        {
            Volatile.Read(ref _sourceNode)?.EventOutput.Remove(old);
        }

        var generation = Interlocked.Increment(ref _generation);
        Volatile.Write(ref _observationsToClearGeneration, generation);
        Volatile.Write(ref _sourceNode, node);
        Volatile.Write(ref _sourceFailureVersion, node?.EventOutput.FailureVersion ?? 0);
        _tap = node is null ? null : new SourceTap(this, generation);
        if (_tap is { } tap)
        {
            node!.EventOutput.Add(tap);
        }
    }

    /// <summary>The source's node the route listens to now, if any. Under the route lock.</summary>
    public PluginNode? SourceNode => Volatile.Read(ref _sourceNode);

    /// <summary>What listens to <see cref="SourceNode"/> for the route now, if anything. Under the route lock.</summary>
    public IPluginEventListener? SourceListener => _tap;

    // The source's events of a block (ADR 0056), heard through the tap of binding `generation`. The device callback, before
    // any instrument after it renders the block.
    private void Receive(long graphId, int generation, ReadOnlySpan<PluginEvent> events, long sourceVersion, int retiredReleaseCount)
    {
        if (graphId < _firstGraphId || Released || generation != Volatile.Read(ref _generation))
        {
            return;
        }

        if (_received is { } inbox)
        {
            inbox.Write(generation, sourceVersion, events, retiredReleaseCount);
        }
        else if (_ring is { } ring)
        {
            Volatile.Write(ref _lastHeard, Stopwatch.GetTimestamp());
            for (var index = 0; index < events.Length; index++)
            {
                var e = events[index];
                // A system exclusive message does not go through the ring: an output is not sent one.
                if (EnginePluginStage.FromPlugin(e, default) is { } live)
                {
                    ring.TryWrite(live with { IsRetiredRelease = index < retiredReleaseCount }, generation, sourceVersion);
                }
            }
        }
    }

    /// <summary>Leaves the node's live sources; the audio thread releases what the route sounds at its next block. Under the route lock.</summary>
    public void Unbind(Dictionary<PluginNode, LiveSourceSet> sets)
    {
        if (_node is not { } node)
        {
            return;
        }

        if (sets.TryGetValue(node, out var set))
        {
            set.Remove(this);
            if (set.Count == 0)
            {
                sets.Remove(node);
                if (ReferenceEquals(node.LiveSource, set))
                {
                    node.LiveSource = null;
                }
            }
        }

        _node = null;
    }

    /// <summary>
    /// Queues input received at <paramref name="timestamp"/>. To an output it plays at the next <see cref="Pump"/>; into
    /// an instrument, at the next audio block. Allocation-free.
    /// </summary>
    public void Post(in LiveEvent e, TimeSpan timestamp)
    {
        if (Released || Source is not null)
        {
            return;
        }

        if (Instrument is null)
        {
            _pending.Add(e);
            return;
        }

        lock (_inboxGate)
        {
            if (_inboxCount == _inbox.Length)
            {
                Interlocked.Increment(ref _overflow);
                return;
            }

            _inbox[(_inboxStart + _inboxCount) % _inbox.Length] = (e, timestamp.Ticks);
            _inboxCount++;
        }
    }

    /// <summary>Advances a route to an output to <paramref name="now"/> at <paramref name="tempo"/> beats per minute, sending what it puts out.</summary>
    public void Pump(TimeSpan now, double tempo)
    {
        if (Released || Instrument is not null)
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
            SetTransport(now, tempo);
            RunPending(block);
            Send();
            return;
        }

        // Fixed blocks: each runs once its start has come; with input waiting, the next one runs at once (up to a block early).
        var period = TimeSpan.FromSeconds((double)_fixedFrames / _sampleRate);
        if (now - _nextBlock > TimeSpan.FromSeconds(1))
        {
            _nextBlock = now;
        }

        while (_nextBlock <= now || ((_pending.Count > 0 || _ring?.IsEmpty == false) && _nextBlock <= now + period))
        {
            SetTransport(_nextBlock, tempo);
            var block = Advance(period.TotalSeconds * TicksPerSecond(tempo), _fixedFrames);
            _nextBlock += period;
            RunPending(block);
            _pumpedFrame += _fixedFrames;
            Send();
        }
    }

    /// <summary>Ends every note a route to an output sounds, now; the route plays nothing after this. A route into an instrument is released by the audio thread instead.</summary>
    public void ReleaseNow()
    {
        if (Released)
        {
            return;
        }

        Released = true;
        if (Instrument is not null)
        {
            return;
        }

        var start = _fixedFrames == 0 ? _pumpedTo : (long)_tick;
        ReleaseExternal(new LiveBlock(start, start, _fixedFrames));
    }

    // Ends every note a route to an output sounds, at the block's start: the chain's releases, then every note and pedal still counted.
    private void ReleaseExternal(in LiveBlock block)
    {
        _output.Clear();
        _chain.Release(block, _output);
        Send();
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

    /// <summary>The live events for this audio block, into the instrument. The device callback.</summary>
    public int Render(in AudioRenderContext context, Span<PluginEvent> events)
    {
        if (context.RouteVersion < _firstGraphId)
        {
            return 0;
        }

        _systemExclusive.BeginBlock();
        var tempo = context.Playing ? context.Tempo : StoppedTempo;
        foreach (var stage in _plugins)
        {
            stage.Transport = new PluginTransport(context.SongFrame, tempo, context.Playing);
        }

        if (_received is { } received)
        {
            return RenderFromSource(context, received, tempo, events);
        }

        if (Interlocked.Exchange(ref _resetNotesAfterStreamClose, 0) != 0)
        {
            _chain.ClearObservationsFromStage(0);
        }

        var block = Advance((double)context.Frames / context.SampleRate * TicksPerSecond(tempo), context.Frames);
        var heard = TimeSpan.Zero;
        if (context.HeardTimestamp != 0 && _node is { } node)
        {
            // What follows the block's start: the effects' and the instrument's latency, and its way to the master.
            var after = node.LatencyFrames + Volatile.Read(ref _delayToMaster);
            foreach (var stage in _plugins)
            {
                after += stage.Instance.ReportedLatencyFrames;
            }

            heard = Stopwatch.GetElapsedTime(0, context.HeardTimestamp) + TimeSpan.FromSeconds((double)after / context.SampleRate);
        }

        _input.Clear();
        lock (_inboxGate)
        {
            while (_inboxCount > 0 && _input.Count < _input.Capacity)
            {
                var (e, timestamp) = _inbox[_inboxStart];
                _inboxStart = (_inboxStart + 1) % _inbox.Length;
                _inboxCount--;
                _input.Add(e.At(block.StartTick));
                if (heard != TimeSpan.Zero && e.IsNoteOn)
                {
                    _meter.Record(heard - TimeSpan.FromTicks(timestamp));
                }
            }
        }

        _output.Clear();
        _chain.Process(block, _input.Events, _output);
        return Emit(block, events, 0);
    }

    /// <summary>Invalidates notes from a closed audio stream on the next processing block.</summary>
    public void AudioStreamClosed()
    {
        if (Instrument is not null && Source is null)
        {
            Interlocked.Exchange(ref _resetNotesAfterStreamClose, 1);
        }
    }

    // A route from a source: a release it owes first, then what the source put out this block, at its frames.
    private int RenderFromSource(in AudioRenderContext context, SourceEventInbox inbox, double tempo, Span<PluginEvent> events)
    {
        var sourceFailureChanged = ObserveSourceFailure();
        var generation = Volatile.Read(ref _generation);
        var received = inbox.Take(generation, out var heard, out var lostRelease);
        if (Volatile.Read(ref _sourceNode) is { } source && Node is { } target && target.Loops(source))
        {
            // A route that would close a loop is refused (ADR 0056): nothing it queued is played.
            received = default;
            heard = false;
        }

        if (generation != _activeGeneration || !heard || lostRelease)
        {
            // Rebound or unbound (what the old binding queued was not taken), not handed a block, or a release was lost.
            _activeGeneration = generation;
            _releaseOwed |= _ledger.Any || lostRelease;
            if (!_releaseOwed && _chain.Notes.Any)
            {
                _chain.ClearObservationsFromStage(0);
            }
        }

        var count = _releaseOwed ? Release(events) : 0;
        ClearObservationsForBinding(generation);
        var block = Advance((double)context.Frames / context.SampleRate * TicksPerSecond(tempo), context.Frames);
        _input.Clear();
        for (var index = 0; index < received.Length; index++)
        {
            var e = received[index];
            if (EnginePluginStage.FromPlugin(e, block, _systemExclusive) is { } live)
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

            if (EnginePluginStage.ToPlugin(e, block.OffsetOf(e)) is { } plugin)
            {
                _ledger.Track(e);
                events[count++] = plugin;
            }
        }

        return count;
    }

    /// <summary>Ends every note and pedal the route sounds in the instrument. The device callback.</summary>
    public int Release(Span<PluginEvent> events)
    {
        var block = new LiveBlock((long)_tick, (long)_tick, _node?.Processor.MaxBlockFrames ?? 0);
        _output.Clear();
        _chain.Release(block, _output);
        var count = 0;
        foreach (var e in _output.Events)
        {
            if (count < events.Length && EnginePluginStage.ToPlugin(e, 0) is { } plugin)
            {
                _ledger.Track(e);
                events[count++] = plugin;
            }
        }

        _releases.Clear();
        _releaseOwed = !_ledger.Release(block.StartTick, _releases, events.Length - count);
        foreach (var e in _releases.Events)
        {
            events[count++] = EnginePluginStage.ToPlugin(e, 0)!.Value;
        }

        return count;
    }

    private static uint? Find(RouteStageSpec stage, uint id)
    {
        foreach (var parameter in stage.Parameters)
        {
            if (parameter.Id == id)
            {
                return parameter.Value;
            }
        }

        return null;
    }

    // Played input (a key up after its note was released on a rebuild) sends no note-off for a note the route does not
    // sound. A source's events all go on (ADR 0056): it owns its note-offs, overlapping notes on one key included.
    private bool Stray(in LiveEvent e) => Source is null && e.IsNoteOff && !_ledger.Sounds(e);

    private double TicksPerSecond(double tempo) => tempo / 60 * _ppqn.TicksPerQuarterNote;

    private LiveBlock Advance(double ticks, int frames)
    {
        var origin = _tick;
        var start = (long)origin;
        _tick += ticks;
        return new LiveBlock(start, Math.Max(start, (long)_tick), frames, origin, ticks > 0 ? frames / ticks : 0);
    }

    // The plugin stages' transport for a block pumped at `time` (ADR 0056): the song's position while it plays, so
    // tempo-synced effects follow the song; stopped, the route's own count of frames.
    private void SetTransport(TimeSpan time, double tempo)
    {
        var transport = _engine.TryGetSongTimeAt(time, out var position)
            ? new PluginTransport((long)Math.Round(position.SongTime.TotalSeconds * _sampleRate), tempo, true)
            : new PluginTransport(_pumpedFrame, tempo, false);
        foreach (var stage in _plugins)
        {
            stage.Transport = transport;
        }
    }

    // Input waiting for a route to an output goes into this block, at its start, and the chain runs.
    private void RunPending(in LiveBlock block)
    {
        // A pumped block frees the system exclusive messages of the block before, as Render does.
        _systemExclusive.BeginBlock();
        _input.Clear();
        var sourceFailureChanged = ObserveSourceFailure();
        if (_ring is { } ring)
        {
            // A source's output, placed at the block's start; what a retired binding queued is discarded, and the route
            // releases what it sounds before it plays the new binding's events.
            var generation = Volatile.Read(ref _generation);
            if (generation != _activeGeneration)
            {
                _activeGeneration = generation;
                ReleaseExternal(block);
            }

            ClearObservationsForBinding(generation);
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

        foreach (var e in _pending.Events)
        {
            _input.Add(e.At(block.StartTick));
        }

        _pending.Clear();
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
        if (_sourceNode is not { } source)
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

    private void ClearObservationsForBinding(int generation)
    {
        // A block that raced a rebind must not consume the reset for the next binding.
        if (Interlocked.CompareExchange(ref _observationsToClearGeneration, -1, generation) == generation)
        {
            _chain.ClearObservationsFromStage(0);
            _chain.ResetSourceVersions();
        }
    }

    // Sends what the chain put out to the output; a release the ring could not deliver is honored after it.
    private void Send()
    {
        if (Output is not null)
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
            _output.Clear();
            ReleaseExternal(new LiveBlock(tick, tick, _fixedFrames));
        }
    }

    private void SendExternal(in LiveEvent e)
    {
        if (Output is { } output && ChannelMessage.TryCreate(e.Status, e.Data1, e.Kind is LiveEventKind.ProgramChange or LiveEventKind.ChannelPressure ? (byte)0 : e.Data2, out var message))
        {
            _engine.SendNow(output, message);
        }
    }

    // The route's ear on its source's node for one binding generation.
    private sealed class SourceTap(EngineRoute route, int generation) : IPluginEventListener
    {
        public void Receive(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events) =>
            route.Receive(context.RouteVersion, generation, events, route.SourceNode?.EventOutput.FailureVersion ?? 0, 0);

        public void Receive(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events, long failureVersion, int retiredReleaseCount) =>
            route.Receive(context.RouteVersion, generation, events, failureVersion, retiredReleaseCount);
    }
}
