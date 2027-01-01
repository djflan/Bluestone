using System.Collections.Concurrent;
using System.Collections.Immutable;
using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Time;
using Bluestone.Engine.Protocol;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Midi.Wire;
using Bluestone.Playback;
using Bluestone.Plugins;
using Bluestone.Signal.Live;
using ExchangeOptions = Bluestone.Plugins.Protocol.Exchange.ExchangeOptions;

namespace Bluestone.Engine;

/// <summary>
/// MIDI in the engine process (ADR 0044, migration step 5): the playback engine and its thread, the outputs and inputs
/// Bluestone asks for, the live routes to external instruments, and thru from the engine's inputs. Bluestone's commands
/// arrive on the control thread (<see cref="Apply"/>); the sender thread reports back (<see cref="Report"/>).
/// </summary>
/// <remarks>
/// <para>
/// The playback thread, MIDI input callbacks, and the live thread allocate nothing in steady state: input is played on
/// its route under a short lock and copied into the <see cref="OutboundRing"/>, and so is MIDI for forwarded outputs.
/// </para>
/// <para>
/// An engine started after a crash (<c>--restarted</c>) sends All Notes Off on every output it opens, before anything
/// else is sent there: sustain off, All Notes Off, and All Sound Off on all 16 channels. Its transport starts stopped.
/// </para>
/// </remarks>
internal sealed class MidiEngine : IDisposable
{
    private static readonly TimeSpan PlayingStatusInterval = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan IdleStatusInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan TimingInterval = TimeSpan.FromMilliseconds(250);

    internal const int RouteRetireBudget = 16;
    private const int OutputReleaseBudgetPerReport = 64;
    private LinkedList<EngineRoute> _retirementInbox = [];
    private LinkedList<EngineRoute> _retirementBatch = [];
    private readonly LinkedList<EngineRoute> _waitingRetirements = [];
    private readonly Lock _routeReclaim = new();
    private readonly Dictionary<int, object> _routeRequests = [];
    private readonly bool _restarted;
    private readonly SystemMonotonicClock _clock = SystemMonotonicClock.Instance;
    private readonly PlaybackThread? _thread;
    private readonly ConcurrentDictionary<int, OutputEntry> _outputs = new();
    private readonly ConcurrentDictionary<int, OutputEntry> _closingOutputs = new();
    private readonly ConcurrentDictionary<OutputEntry, byte> _pendingOutputDisposals = new();
    private readonly ConcurrentDictionary<Guid, LiveIngressMailbox> _liveIngress = new();
    private readonly ConcurrentDictionary<Guid, LiveInputNode> _liveInputNodes = new();
    private int[] _slotHandles = [];
    private IMidiOutput?[]? _playbackOutputs;
    private readonly Dictionary<int, InputEntry> _inputs = [];
    private IMidiEndpointProvider? _provider;
    private bool _providerTried;

    // Live routes: the input callbacks, the live thread, and the control thread, under _routes.
    private readonly Lock _routes = new();
    private RouteTable _routeTable = new([], [], [], []);
    private IReadOnlyDictionary<Guid, (PluginNode Node, int DelayToMaster)> _instruments = new Dictionary<Guid, (PluginNode, int)>();
    private long _bindingVersion;
    private GraphRouting? _graphRouting;
    private readonly PluginRegistry _plugins;
    private readonly bool _ownsPlugins;
    private readonly Action<int>? _beforeRouteCommit;
    private readonly Action<int>? _beforeRouteRelease;
    private readonly LeaseTiming? _leaseTiming;
    private Guid _thruTrack;
    private bool _hasThru;
    private readonly Thread? _liveThread;
    private readonly AutoResetEvent _liveWake = new(false);
    private volatile bool _running = true;

    // Plans: the control thread loads, the sender thread retires and acknowledges, under _plans.
    private readonly Lock _plans = new();
    private readonly List<(MappedPlan Plan, long Superseded)> _retiring = [];
    private readonly List<(TempoMap Tempo, long Id)> _planTempos = [];
    private MappedPlan? _current;
    private long _loadsRequested;
    private long? _unacknowledged;
    private TempoMap _tempo = TempoMap.Constant(Ppqn.Default, Bluestone.Domain.Time.Tempo.Default);

    // Transport commands given and not yet applied by the playback thread: (sequence, CommandsQueued after it), under _plans.
    private readonly Queue<(long Sequence, long Queued)> _pendingSequences = new();
    private long _appliedSequence;

    // The sender thread's view of what it last reported.
    private TransportSnapshot _reported;
    private long _reportedSequence;
    private TimeSpan _reportedAt;
    private TimeSpan _timingAt;
    private long _timingDispatched = -1;
    private readonly long[] _histogram = new long[TimingStatistics.BucketBounds.Length + 1];
    private readonly long[] _fine = new long[TimingStatistics.FineBucketCount];

    /// <param name="restarted">Started after a crash: sweep every output when it opens.</param>
    /// <param name="startThreads">False to pump the playback engine and routes by hand (the allocation check).</param>
    /// <param name="plugins">The plugin instances the engine drives, shared with the audio graph (plugin MIDI effects on routes).</param>
    /// <param name="meter">Where live notes into plugin instruments are measured.</param>
    /// <param name="beforeRouteCommit">For deterministic tests: source and listener selections have been prepared but not published.</param>
    /// <param name="beforeRouteRelease">For deterministic tests: immediately before an old route is released.</param>
    /// <param name="leaseTiming">Optional control-side phase samples. Never called by receive or the live pump.</param>
    public MidiEngine(bool restarted, bool startThreads = true, PluginRegistry? plugins = null, LiveMeter? meter = null, Action<int>? beforeRouteCommit = null,
        Action<int>? beforeRouteRelease = null, LeaseTiming? leaseTiming = null)
    {
        _restarted = restarted;
        _ownsPlugins = plugins is null;
        _plugins = plugins ?? new PluginRegistry(restarted, leaseTiming: leaseTiming);
        _beforeRouteCommit = beforeRouteCommit;
        _beforeRouteRelease = beforeRouteRelease;
        _leaseTiming = leaseTiming;
        Meter = meter ?? new LiveMeter();
        Playback = new PlaybackEngine(_clock, _tempo);
        if (startThreads)
        {
            _thread = new PlaybackThread(Playback, EnginePlatform.ConfigurePlaybackThread, EnginePlatform.PlaybackPreciseSleep);
            _liveThread = new Thread(RunLive) { IsBackground = true, Name = "Bluestone engine live", Priority = ThreadPriority.AboveNormal };
            _liveThread.Start();
        }
    }

    public PlaybackEngine Playback { get; }

    /// <summary>Live notes into plugin instruments, measured where they are heard.</summary>
    public LiveMeter Meter { get; }

    public OutboundRing Outbound { get; } = new();

    /// <summary>The playback thread's fault, if it had one: a crash (ADR 0044).</summary>
    public Exception? Fault => _thread?.Fault;

    /// <summary>Applies one command from Bluestone. The control thread only.</summary>
    /// <returns>Problems to report: devices that could not be opened, say.</returns>
    public IReadOnlyList<EngineProblem> Apply(EngineMessage message)
    {
        var problems = new List<EngineProblem>();
        try
        {
            switch (message)
            {
                case OpenOutput open:
                    Open(open, problems);
                    break;
                case CloseOutput close:
                    CloseOutput(close.Handle);
                    break;
                case SetSlots slots:
                    SetSlots(slots);
                    break;
                case LoadPlan load:
                    Load(load);
                    break;
                case TransportPlay play:
                    Playback.Play(play.From < 0 ? null : new Tick(play.From), play.CountIn is { } c
                        ? new CountIn(TimeSpan.FromTicks(c.Duration), [.. c.Clicks.Select(k => new CountInClick(TimeSpan.FromTicks(k.Offset), k.Downbeat))])
                        : null);
                    Given(play.Sequence);
                    break;
                case TransportStop stop:
                    Playback.Stop();
                    Given(stop.Sequence);
                    break;
                case TransportSeek seek:
                    Playback.Seek(new Tick(seek.Position));
                    Given(seek.Sequence);
                    break;
                case SetLoop loop:
                    Playback.SetLoop(loop.Active ? new LoopRegion(new Tick(loop.Start), new Tick(loop.End)) : null);
                    break;
                case SetMetronome metronome:
                    Playback.SetMetronome(metronome.Click is { } k ? Click(k) : null, metronome.Enabled, metronome.AudioClick);
                    break;
                case Panic:
                    Playback.Panic();
                    foreach (var mailbox in _liveIngress.Values)
                    {
                        mailbox.Panic();
                    }

                    break;
                case Nudge nudge:
                    Playback.Nudge(TimeSpan.FromTicks(nudge.Amount));
                    break;
                case OutputSend send:
                    Send(send);
                    break;
                case SetRoute route:
                    SetRoute(route, problems);
                    break;
                case RemoveRoute remove:
                    RemoveRoute(remove.Route);
                    break;
                case RouteInput input:
                    if (LiveEvent.TryFromMidi(0, input.Status, input.Data1, input.Data2, out var e))
                    {
                        lock (_routes)
                        {
                            if (_routeTable.ById.TryGetValue(input.Route, out var target))
                            {
                                Play(target, e, TimeSpan.FromTicks(input.Timestamp));
                            }
                        }
                    }

                    break;
                case TrackInput input:
                    PostLive(input.Track, input.Status, input.Data1, input.Data2, TimeSpan.FromTicks(input.Timestamp));
                    break;
                case SetThru thru:
                    lock (_routes)
                    {
                        _hasThru = thru.Track is not null;
                        _thruTrack = thru.Track ?? Guid.Empty;
                    }

                    break;
                case SetInputs inputs:
                    SetInputs(inputs, problems);
                    break;
                default:
                    throw new EngineProtocolException($"{message.Type} is not a command for the engine.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or EndpointUnavailableException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            problems.Add(new EngineProblem(Handle(message), ex.Message));
        }

        return problems;
    }

    /// <summary>
    /// What to tell Bluestone now: MIDI for forwarded outputs and from inputs, the transport when it changed (and
    /// regularly while playing), timing figures now and then, and plans that are loaded. The sender thread only.
    /// </summary>
    public void Report(Action<EngineMessage> send)
    {
        ReclaimRoutes();
        Playback.DisposeDispatchedResources();
        while (Outbound.Drain() is { } batch)
        {
            send(batch);
        }

        foreach (var output in _pendingOutputDisposals.Keys)
        {
            var disposed = output.AdvanceDisposal(OutputReleaseBudgetPerReport, out var reportFailure);
            while (Outbound.Drain() is { } batch)
            {
                send(batch);
            }

            if (reportFailure)
            {
                send(new EngineProblem(output.Handle, "Forwarded MIDI releases remain pending after repeated bounded close attempts."));
            }

            if (disposed)
            {
                _pendingOutputDisposals.TryRemove(output, out _);
            }
        }

        foreach (var (handle, output) in _closingOutputs)
        {
            if (output.IsDisposed)
            {
                send(new OutputClosed(handle));
                _closingOutputs.TryRemove(handle, out _);
            }
        }

        // Which transport commands the playback thread has applied, read before the transport so the report reflects them.
        var commandsApplied = Playback.CommandsApplied;
        long sequence;
        lock (_plans)
        {
            while (_pendingSequences.TryPeek(out var pending) && pending.Queued <= commandsApplied)
            {
                _appliedSequence = Math.Max(_appliedSequence, pending.Sequence);
                _pendingSequences.Dequeue();
            }

            sequence = _appliedSequence;
        }

        var now = _clock.Now;
        var transport = Playback.ReadTransport();
        var playing = transport.State == TransportState.Playing;
        if (sequence != _reportedSequence || transport.Version != _reported.Version || transport.State != _reported.State || transport.Position != _reported.Position
            || transport.LoopWraps != _reported.LoopWraps || transport.CountInUntil != _reported.CountInUntil
            || now - _reportedAt >= (playing ? PlayingStatusInterval : IdleStatusInterval))
        {
            _reported = transport;
            _reportedSequence = sequence;
            _reportedAt = now;
            send(new TransportStatus(playing, transport.Position.Value, transport.LoopWraps, transport.CountInUntil.Ticks, Anchor(transport.Current), Anchor(transport.Previous), sequence));
        }

        if (now - _timingAt >= TimingInterval && Timing() is { } timing)
        {
            _timingAt = now;
            send(timing);
        }

        long? loaded = null;
        lock (_plans)
        {
            var applied = Playback.LoadsApplied;
            for (var i = _retiring.Count - 1; i >= 0; i--)
            {
                if (_retiring[i].Superseded <= applied)
                {
                    ((IDisposable)_retiring[i].Plan).Dispose();
                    _retiring.RemoveAt(i);
                }
            }

            if (_unacknowledged is { } id && applied >= _loadsRequested && _retiring.Count == 0)
            {
                loaded = id;
                _unacknowledged = null;
            }
        }

        if (loaded is { } done)
        {
            send(new PlanLoaded(done));
        }
    }

    /// <summary>Plays a message from one of the engine's inputs: thru on the thru track's route, and on to Bluestone. Allocation-free.</summary>
    internal void Receive(InputEntry input, ReadOnlySpan<byte> bytes, TimeSpan timestamp)
    {
        if (bytes.IsEmpty || bytes[0] >= 0xF8)
        {
            // Clock and active sensing are neither played nor recorded.
            return;
        }

        if (bytes.Length >= 2 && bytes[0] is >= 0x80 and < 0xF0
            && ChannelMessage.TryCreate(bytes[0], bytes[1], bytes.Length > 2 ? bytes[2] : (byte)0, out var message)
            && LiveEvent.TryFromMidi(0, message.Status, message.Data1, message.Data2, out var e))
        {
            lock (_routes)
            {
                Thru(input, message, e, timestamp);
            }
        }

        Outbound.TryWrite(MidiEventKind.Input, input.Handle, timestamp.Ticks, bytes);
    }

    /// <summary>Advances every route to now. The live thread every millisecond; the allocation check by hand.</summary>
    internal void PumpRoutes()
    {
        lock (_routes)
        {
            var now = _clock.Now;
            var tempo = Tempo();
            var stopped = StoppedTempo();
            foreach (var route in _routeTable.ById.Values)
            {
                route.StoppedTempo = stopped;
                route.Pump(now, tempo, _graphRouting?.Routes.GetValueOrDefault(route.Id)?.Generation);
            }
        }
    }

    /// <summary>
    /// The plugin instruments of the audio graph playing now, by device, with the frames from each one's output to the
    /// master; routes into them become their live sources (rendered in the device callback). Called by the audio thread
    /// whenever it realizes a graph or the device closes.
    /// </summary>
    internal void UseInstruments(IReadOnlyDictionary<Guid, (PluginNode Node, int DelayToMaster)> instruments)
    {
        lock (_routes)
        {
            Volatile.Write(ref _instruments, instruments);
            foreach (var route in _routeTable.ById.Values)
            {
                Bind(route);
            }

            Interlocked.Increment(ref _bindingVersion);
        }
    }

    // Audio control prepares against the route table and routing epoch without holding either publication gate.
    // Commit is a version check and pointer publication; nothing here traverses routes or renders a release.
    internal enum RoutingCommit { Published, Busy, Stale }

    internal Func<RoutingCommit> PrepareInstruments(AudioEngine? engine, AudioGraph? graph,
        IReadOnlyDictionary<Guid, (PluginNode Node, int DelayToMaster)> instruments, Action publish,
        IReadOnlyDictionary<Guid, PluginNode.Retirement>? releases = null,
        IReadOnlyDictionary<PluginNode, PluginNode.Retirement>? retiring = null, long graphId = -1,
        Func<bool>? isPreparedCurrent = null)
    {
        var basis = Volatile.Read(ref _routeTable);
        var version = Volatile.Read(ref _bindingVersion);
        var prior = Volatile.Read(ref _graphRouting);
        var next = GraphRouting.Prepare(engine, graph, instruments, basis, prior, version + 1, releases);
        if (retiring is not null)
        {
            foreach (var (node, job) in retiring)
            {
                job.SetDetachedTracker(prior?.Nodes.GetValueOrDefault(node)?.Tracker);
            }
        }
        return () =>
        {
            if (!_routes.TryEnter())
            {
                _leaseTiming.Count(LeasePhase.GraphCommitBusy, graphId);
                return RoutingCommit.Busy;
            }

            var start = _leaseTiming.Start();
            var outcome = RoutingCommit.Busy;
            try
            {
                if (!ReferenceEquals(basis, _routeTable) || version != _bindingVersion)
                {
                    return outcome = RoutingCommit.Stale;
                }

                if (isPreparedCurrent is not null && !isPreparedCurrent())
                {
                    return outcome = RoutingCommit.Stale;
                }

                PublishRouting(next);
                publish();
                return outcome = RoutingCommit.Published;
            }
            finally
            {
                _routes.Exit();
                if (outcome == RoutingCommit.Published)
                {
                    _leaseTiming.Record(LeasePhase.GraphCommit, start, graphId);
                }
                else if (outcome == RoutingCommit.Stale)
                {
                    _leaseTiming.Count(LeasePhase.GraphCommitStale, graphId);
                }
            }
        };
    }

    private void PublishRouting(GraphRouting next)
    {
        next.Graph?.SetRouting(next.Nodes);
        Volatile.Write(ref _instruments, next.Instruments);
        Volatile.Write(ref _graphRouting, next);
        Interlocked.Increment(ref _bindingVersion);
    }

    // Legacy observer used by the stand-in rigs. Production jobs signal their exact retired tracker directly.
    internal void InstrumentsRetired(IReadOnlyList<PluginNode> nodes)
    {
        if (Volatile.Read(ref _graphRouting) is not null)
        {
            return;
        }

        var active = Volatile.Read(ref _instruments).Values.Select(entry => entry.Node).ToHashSet();
        foreach (var node in nodes)
        {
            if (!active.Contains(node) && node.LiveSource is LiveSourceSet set)
            {
                set.CompleteLegacyDetach();
            }
        }
    }

    internal void ReclaimRoutes()
    {
        if (!_routeReclaim.TryEnter())
        {
            return;
        }

        try
        {
            if (!_running)
            {
                return;
            }

            // Producers append preallocated nodes under the publication gate. Take ownership with a
            // pointer swap; no route inspection, release, or allocation under that gate.
            if (_retirementBatch.Count == 0 && _routes.TryEnter())
            {
                try
                {
                    (_retirementBatch, _retirementInbox) = (_retirementInbox, _retirementBatch);
                }
                finally
                {
                    _routes.Exit();
                }
            }

            for (var i = 0; i < RouteRetireBudget && _retirementBatch.First is { } incoming; i++)
            {
                _retirementBatch.RemoveFirst();
                _waitingRetirements.AddLast(incoming);
            }

            var budget = Math.Min(RouteRetireBudget, _waitingRetirements.Count);
            for (var i = 0; i < budget; i++)
            {
                var node = _waitingRetirements.First!;
                _waitingRetirements.RemoveFirst();
                var route = node.Value;
                var poll = _leaseTiming.Start();
                if (!route.CanCompleteRetirement())
                {
                    _waitingRetirements.AddLast(node);
                    _leaseTiming.Record(LeasePhase.RouteReclaimPoll, poll, route.Id);
                    continue;
                }

                _leaseTiming.Record(LeasePhase.RouteReclaimPoll, poll, route.Id);
                _leaseTiming.Record(LeasePhase.RouteRetireResidence, route.RetiredAt, route.Id);
                _beforeRouteRelease?.Invoke(route.Id);
                var release = _leaseTiming.Start();
                route.CompleteRetirement();
                _leaseTiming.Record(LeasePhase.RouteRelease, release, route.Id);
                var reclaim = _leaseTiming.Start();
                var count = route.Leases.Count;
                route.DropLeases();
                _leaseTiming.Record(LeasePhase.RouteReclaim, reclaim, route.Id, count);
            }

            _plugins.Reclaim(RouteRetireBudget);
        }
        finally
        {
            _routeReclaim.Exit();
        }
    }

    /// <summary>
    /// Enqueues a channel message for <paramref name="track"/>'s prepared graph source as input received at
    /// <paramref name="timestamp"/> would be. Tests (<see cref="TestRender"/>). Allocation-free.
    /// </summary>
    internal bool PostLive(Guid track, byte status, byte data1, byte data2, TimeSpan timestamp)
    {
        if (!_liveIngress.TryGetValue(track, out var mailbox) || !mailbox.TryWrite(status, data1, data2, timestamp))
        {
            return false;
        }

        Meter.MarkInput(timestamp);
        return true;
    }

    internal LiveInputNode LiveInputNode(Guid track) =>
        _liveInputNodes.GetOrAdd(track, source =>
            new LiveInputNode(_liveIngress.GetOrAdd(source, static key => new LiveIngressMailbox(key)), Meter));

    internal void ConfigureLiveInputs(IReadOnlyDictionary<Guid, int> configured)
    {
        foreach (var (track, node) in _liveInputNodes)
        {
            if (configured.TryGetValue(track, out var latency))
            {
                node.AdditionalLatencyFrames = latency;
                node.Activate();
            }
            else
            {
                node.Retire();
            }
        }
    }

    /// <summary>An input the allocation check feeds by hand, as an input callback would.</summary>
    internal InputEntry AddTestInput(int handle, string provider, string name)
    {
        var entry = new InputEntry(handle, null, provider, name);
        _inputs[handle] = entry;
        return entry;
    }

    public void Dispose()
    {
        _running = false;
        _liveWake.Set();
        _liveThread?.Join();
        foreach (var input in _inputs.Values)
        {
            input.Input?.SetReceiver(null);
            input.Input?.Dispose();
        }

        _inputs.Clear();
        lock (_routes)
        {
            foreach (var route in _routeTable.ById.Values)
            {
                Retire(route);
            }

            _routeTable = new([], [], [], []);
        }

        lock (_routeReclaim)
        {
            foreach (var pending in new[] { _waitingRetirements, _retirementBatch, _retirementInbox })
            {
                foreach (var route in pending)
                {
                    if (route.CanCompleteRetirement())
                    {
                        route.CompleteRetirement();
                    }

                    route.DropLeases();
                }

                pending.Clear();
            }
        }

        if (_ownsPlugins)
        {
            _plugins.Dispose();
        }

        Playback.Stop();
        foreach (var output in _outputs.Values)
        {
            output.Close();
        }

        _outputs.Clear();
        foreach (var output in _closingOutputs.Values)
        {
            output.Close();
        }

        _closingOutputs.Clear();
        if (_thread is not null)
        {
            _thread.Dispose();
        }
        else
        {
            Playback.Pump();
        }

        Playback.DisposeDispatchedResources();
        foreach (var output in _pendingOutputDisposals.Keys)
        {
            output.ForceDispose();
        }

        _pendingOutputDisposals.Clear();
        lock (_plans)
        {
            foreach (var (plan, _) in _retiring)
            {
                ((IDisposable)plan).Dispose();
            }

            _retiring.Clear();
            if (_current is not null)
            {
                ((IDisposable)_current).Dispose();
                _current = null;
            }
        }

        _provider?.Dispose();
        Playback.Dispose();
        Outbound.Dispose();
        _liveWake.Dispose();
    }

    // A transport command was just queued: it counts as applied once the playback thread has applied everything queued so far.
    private void Given(long sequence)
    {
        lock (_plans)
        {
            _pendingSequences.Enqueue((sequence, Playback.CommandsQueued));
        }
    }

    private static int Handle(EngineMessage message) => message switch
    {
        OpenOutput open => open.Handle,
        CloseOutput close => close.Handle,
        OutputSend send => send.Handle,
        _ => -1,
    };

    private static MetronomeClick Click(MetronomeSpec spec) => new(spec.Slot)
    {
        Channel = MidiChannel.FromIndex(spec.Channel),
        AccentNote = new NoteNumber(spec.AccentNote),
        AccentVelocity = new Velocity(spec.AccentVelocity),
        BeatNote = new NoteNumber(spec.BeatNote),
        BeatVelocity = new Velocity(spec.BeatVelocity),
        Length = TimeSpan.FromTicks(spec.Length),
    };

    private static bool IsFeedback(InputEntry input, EngineRoute route) =>
        route.Output is { } output && output.Endpoint.Id.Provider == input.Provider && string.Equals(output.Endpoint.DisplayName, input.Name, StringComparison.Ordinal);

    // The plugin MIDI effect of a route: the registry's instance for the device, at depth 1 (it only ever plays live input).
    private PluginRegistry.Lease Effect(PluginStageSpec spec, PluginRegistry.Driver driver, List<EngineProblem> problems)
    {
        var shape = new ExchangeOptions(spec.MaxFrames, spec.InputChannels, spec.OutputChannels, spec.SlotCount, spec.EventCapacity, spec.ParameterCapacity);
        var plane = spec.ExchangePath is { } path && Path.IsPathRooted(path) ? new PluginDataPlane(path, spec.Generation, shape) : null;
        var link = new DescribedPluginLink(shape, spec.PipelineDepth, TimeSpan.FromTicks(spec.CollectWait), spec.BypassOnFailure, PipelineLatency.ReportedLatencyFrames(spec.LatencyFrames, spec.PipelineDepth, spec.MaxFrames), plane);
        var messages = new List<string>();
        var lease = _plugins.Acquire(spec.Device, driver, spec.Name, link, messages);
        problems.AddRange(messages.Select(m => new EngineProblem(-1, m)));
        return lease;
    }

    // Plays input on a route: at once to an output, at the next audio block into an instrument. Under _routes.
    private void Play(EngineRoute route, in LiveEvent e, TimeSpan timestamp)
    {
        route.Post(e, timestamp);
        if (route.Instrument is null)
        {
            route.Pump(_clock.Now, Tempo(), _graphRouting?.Routes.GetValueOrDefault(route.Id)?.Generation);
        }
        else
        {
            Meter.MarkInput(_clock.Now);
        }
    }

    // A route into an instrument plays through that instrument's node in the graph, when it has one; a route from a
    // plugin device listens to that device's node (ADR 0056). Under _routes.
    private void Bind(EngineRoute route)
    {
        if (route.Source is { } source)
        {
            route.BindSource(_instruments.TryGetValue(source, out var from) ? from.Node : null);
        }

        if (route.Instrument is { } instrument)
        {
            var found = _instruments.TryGetValue(instrument, out var entry);
            route.Bind(found ? entry.Node : null, found ? entry.DelayToMaster : 0);
        }
    }

    // Prevent new starts; the old executor releases the notes before control-side reclaim. Under _routes.
    private void Retire(EngineRoute route)
    {
        if (_graphRouting is not null)
        {
            route.BeginRetirement();
            QueueRetirement(route);
            return;
        }

        route.BeginRetirement();
        route.BindSource(null);
        route.Unbind();
        QueueRetirement(route);
    }

    private void QueueRetirement(EngineRoute route)
    {
        route.RetiredAt = _leaseTiming.Start();
        _retirementInbox.AddLast(route.Retirement);
    }

    private void Open(OpenOutput open, List<EngineProblem> problems)
    {
        if (_closingOutputs.ContainsKey(open.Handle))
        {
            problems.Add(new EngineProblem(open.Handle, "The output handle is still closing."));
            return;
        }

        OutputEntry? replaced;
        lock (_routes)
        {
            _outputs.TryRemove(open.Handle, out replaced);
            if (replaced is not null)
            {
                UpdatePlaybackSlots();
            }
        }

        replaced?.Close();

        var id = new EndpointId(open.Provider, open.Key);
        IMidiOutput output;
        if (open.Forwarded)
        {
            var capabilities = EndpointCapabilities.SystemExclusive | (open.Scheduled ? EndpointCapabilities.ScheduledDelivery : EndpointCapabilities.None);
            output = new ForwardingOutput(open.Handle, new EndpointDescriptor(id, open.Name, EndpointDirection.Output, EndpointTransport.Software, capabilities), Outbound);
        }
        else if (Provider() is { } provider && provider.Id == open.Provider)
        {
            output = provider.OpenOutputAsync(id).AsTask().GetAwaiter().GetResult();
        }
        else
        {
            problems.Add(new EngineProblem(open.Handle, $"The engine cannot open {open.Name}: no {open.Provider} provider."));
            return;
        }

        if (_restarted)
        {
            Sweep(output);
        }

        lock (_routes)
        {
            _outputs[open.Handle] = new OutputEntry(open.Handle, output, Playback, entry => _pendingOutputDisposals.TryAdd(entry, 0));
            UpdatePlaybackSlots();
        }
    }

    private void CloseOutput(int handle)
    {
        OutputEntry? closing;
        int[] routes;
        lock (_routes)
        {
            if (!_outputs.TryRemove(handle, out closing))
            {
                return;
            }

            closing.RequestClose();
            _closingOutputs[handle] = closing;
            routes = [.. _routeTable.ById.Values.Where(route => route.OutputHandle == handle).Select(route => route.Id)];
            UpdatePlaybackSlots();
        }

        try
        {
            foreach (var route in routes)
            {
                RemoveRoute(route);
            }
        }
        finally
        {
            closing.Close();
        }
    }

    private void SetSlots(SetSlots slots)
    {
        lock (_routes)
        {
            _slotHandles = [.. slots.Handles];
            UpdatePlaybackSlots();
        }
    }

    private void UpdatePlaybackSlots()
    {
        var outputs = _slotHandles.Select(h => h >= 0 && _outputs.TryGetValue(h, out var entry) ? entry.Output : null).ToArray();
        if (_playbackOutputs is { } current && current.Length == outputs.Length)
        {
            var unchanged = true;
            for (var i = 0; i < outputs.Length; i++)
            {
                if (!ReferenceEquals(current[i], outputs[i]))
                {
                    unchanged = false;
                    break;
                }
            }

            if (unchanged)
            {
                return;
            }
        }

        _playbackOutputs = outputs;
        Playback.SetOutputs(outputs);
    }

    // All Notes Off before anything else: hardware does not release notes when a port closes (ADR 0044).
    private static void Sweep(IMidiOutput output)
    {
        Span<byte> message = stackalloc byte[3];
        for (var channel = 0; channel < 16; channel++)
        {
            foreach (var controller in (ReadOnlySpan<byte>)[64, 123, 120])
            {
                message[0] = (byte)(0xB0 | channel);
                message[1] = controller;
                message[2] = 0;
                output.Send(message, MidiTimestamp.Immediate);
            }
        }
    }

    private void Load(LoadPlan load)
    {
        var mapped = MappedPlan.Open(load.PlanId, load.Path);
        lock (_plans)
        {
            _planTempos.Add((mapped.Plan.TempoMap, load.PlanId));
            if (_planTempos.Count > 8)
            {
                _planTempos.RemoveAt(0);
            }

            Volatile.Write(ref _tempo, mapped.Plan.TempoMap);
            Playback.Load(mapped.Plan);
            _loadsRequested++;
            if (_current is not null)
            {
                _retiring.Add((_current, _loadsRequested));
            }

            _current = mapped;
            _unacknowledged = load.PlanId;
        }
    }

    private void Send(OutputSend send)
    {
        if (!_outputs.TryGetValue(send.Handle, out var entry))
        {
            return;
        }

        var bytes = send.Bytes.Span;
        if (bytes.Length is 2 or 3 && bytes[0] is >= 0x80 and < 0xF0
            && ChannelMessage.TryCreate(bytes[0], bytes[1], bytes.Length > 2 ? bytes[2] : (byte)0, out var message))
        {
            Playback.SendNow(entry.Output, message);
        }
        else
        {
            entry.Output.Send(bytes, MidiTimestamp.Immediate);
        }
    }

    private void SetRoute(SetRoute spec, List<EngineProblem> problems)
    {
        if (spec.Source is not null && spec.Instrument is not null)
        {
            // A source's events into a plugin instrument are event wires of the audio graph (ADR 0057), never a route.
            problems.Add(new EngineProblem(-1, "A live route from a plugin's events into a plugin instrument is not supported; the audio graph carries them."));
            return;
        }

        IMidiOutput? output = null;
        OutputEntry.OutputLease? outputLease = null;
        var request = new object();
        lock (_routes)
        {
            if (spec.Instrument is null)
            {
                if (!_outputs.TryGetValue(spec.Output, out var entry))
                {
                    problems.Add(new EngineProblem(-1, "A live route's output is not open in the engine."));
                    return;
                }

                output = entry.Output;
                outputLease = entry.Acquire();
            }

            _routeRequests[spec.Route] = request;
        }

        var prepare = _leaseTiming.Start();
        var preparePhase = LeasePhase.RoutePrepare;
        var leases = new List<PluginRegistry.Lease>();
        var acquired = new HashSet<Guid>();
        var driver = new PluginRegistry.Driver(spec.Route, spec.Instrument);
        var committed = false;
        try
        {
            var route = EngineRoute.Create(spec, output, Playback, Meter, Acquire, out var unknown);
            route.Leases.AddRange(leases);
            route.OutputLease = outputLease;
            route.StoppedTempo = StoppedTempo();
            if (unknown is not null)
            {
                problems.Add(new EngineProblem(-1, $"The engine has no live processor for {unknown}; it passes events through."));
            }

            while (true)
            {
                var basis = Volatile.Read(ref _routeTable);
                var updated = basis.With(spec.Route, route, out var previous);
                var bindingVersion = Volatile.Read(ref _bindingVersion);
                var instruments = Volatile.Read(ref _instruments);
                var routing = Volatile.Read(ref _graphRouting);
                var nextRouting = routing?.With(updated, bindingVersion + 1);
                var binding = routing is null ? PrepareBinding(previous, route, instruments) : null;
                _leaseTiming.Record(preparePhase, prepare, spec.Route);
                _beforeRouteCommit?.Invoke(spec.Route);
                var busy = EnterRouteCommit();
                var start = _leaseTiming.Start();
                var stale = false;
                try
                {
                    if (!ReferenceEquals(_routeRequests.GetValueOrDefault(spec.Route), request))
                    {
                        return;
                    }

                    if (!ReferenceEquals(basis, _routeTable) || bindingVersion != _bindingVersion)
                    {
                        stale = true;
                        continue;
                    }

                    if (output is not null && !ReferenceEquals(_outputs.GetValueOrDefault(spec.Output)?.Output, output))
                    {
                        problems.Add(new EngineProblem(-1, "A live route's output changed while the route was being prepared."));
                        return;
                    }

                    route.Predecessor = previous?.Completion
                        ?? basis.RetiringById.GetValueOrDefault(spec.Route)
                        ?? (output is null ? null : basis.RetiringByOutput.GetValueOrDefault((route.Track, route.OutputHandle)));
                    CommitRouteBinding(previous, routing, nextRouting, binding);
                    if (previous is not null)
                    {
                        QueueRetirement(previous);
                    }
                    Volatile.Write(ref _routeTable, updated);
                    committed = true;
                    outputLease = null;
                    return;
                }
                finally
                {
                    _routes.Exit();
                    if (committed)
                    {
                        _leaseTiming.Record(LeasePhase.RouteCommit, start, spec.Route);
                    }

                    _leaseTiming.Count(LeasePhase.RouteCommitBusy, spec.Route, busy);
                    if (stale)
                    {
                        _leaseTiming.Count(LeasePhase.RouteCommitStale, spec.Route);
                        preparePhase = LeasePhase.RouteReprepare;
                        prepare = _leaseTiming.Start();
                    }
                }
            }
        }
        finally
        {
            lock (_routes)
            {
                if (ReferenceEquals(_routeRequests.GetValueOrDefault(spec.Route), request))
                {
                    _routeRequests.Remove(spec.Route);
                }
            }

            if (!committed)
            {
                foreach (var lease in leases)
                {
                    lease.Dispose();
                }

                outputLease?.Dispose();
            }
        }

        AttachedPluginInstance Acquire(PluginStageSpec effect)
        {
            if (!acquired.Add(effect.Device))
            {
                throw new InvalidOperationException($"{effect.Name}: a live route cannot drive the same plugin twice.");
            }

            var lease = Effect(effect, driver, problems);
            leases.Add(lease);
            return lease.Instance;
        }
    }

    private void RemoveRoute(int id)
    {
        var request = new object();
        lock (_routes)
        {
            _routeRequests[id] = request;
        }

        var preparePhase = LeasePhase.RoutePrepare;
        while (true)
        {
            var prepare = _leaseTiming.Start();
            var basis = Volatile.Read(ref _routeTable);
            var updated = basis.With(id, null, out var previous);
            var bindingVersion = Volatile.Read(ref _bindingVersion);
            var routing = Volatile.Read(ref _graphRouting);
            var nextRouting = routing?.With(updated, bindingVersion + 1);
            var binding = routing is null ? PrepareBinding(previous, null, Volatile.Read(ref _instruments)) : null;
            _leaseTiming.Record(preparePhase, prepare, id);
            var busy = EnterRouteCommit();
            var start = _leaseTiming.Start();
            var stale = false;
            var committed = false;
            try
            {
                if (!ReferenceEquals(_routeRequests.GetValueOrDefault(id), request))
                {
                    return;
                }

                if (!ReferenceEquals(basis, _routeTable) || bindingVersion != _bindingVersion)
                {
                    stale = true;
                    continue;
                }

                _routeRequests.Remove(id);
                if (previous is not null)
                {
                    CommitRouteBinding(previous, routing, nextRouting, binding);
                    QueueRetirement(previous);
                    Volatile.Write(ref _routeTable, updated);
                    committed = true;
                }

                return;
            }
            finally
            {
                _routes.Exit();
                if (committed)
                {
                    _leaseTiming.Record(LeasePhase.RouteCommit, start, id);
                }

                _leaseTiming.Count(LeasePhase.RouteCommitBusy, id, busy);
                if (stale)
                {
                    _leaseTiming.Count(LeasePhase.RouteCommitStale, id);
                    preparePhase = LeasePhase.RouteReprepare;
                }
            }
        }
    }

    private void CommitRouteBinding(EngineRoute? previous, GraphRouting? active, GraphRouting? next, Action? legacy)
    {
        if (next is null)
        {
            legacy!();
            Interlocked.Increment(ref _bindingVersion);
            return;
        }

        PublishRouting(next);
        if (previous is not null)
        {
            var target = active!.Routes[previous.Id].Target;
            var fence = target is not null && next.Nodes.TryGetValue(target, out var selection)
                ? new LiveSourceSet.Retirement(selection.Tracker, selection.Sources.Version)
                : default;
            var oldDestination = previous.Instrument is { } device ? active.Releases?.GetValueOrDefault(device) : null;
            previous.RetireGraphBinding(target, fence, active.Engine?.RetireReaders() ?? default, oldDestination);
        }
    }

    private sealed record GraphRouting(
        AudioEngine? Engine,
        AudioGraph? Graph,
        IReadOnlyDictionary<Guid, (PluginNode Node, int DelayToMaster)> Instruments,
        Dictionary<int, EngineRoute.GraphBinding> Routes,
        Dictionary<PluginNode, PluginNode.Routing> Nodes,
        IReadOnlyDictionary<Guid, PluginNode.Retirement>? Releases)
    {
        public GraphRouting With(RouteTable routes, long version) => Prepare(Engine, Graph, Instruments, routes, this, version, Releases);

        public static GraphRouting Prepare(AudioEngine? engine, AudioGraph? graph,
            IReadOnlyDictionary<Guid, (PluginNode Node, int DelayToMaster)> instruments, RouteTable routes, GraphRouting? prior, long version,
            IReadOnlyDictionary<Guid, PluginNode.Retirement>? releases)
        {
            var byRoute = new Dictionary<int, EngineRoute.GraphBinding>(routes.ById.Count);
            var sources = new Dictionary<PluginNode, List<EngineRoute.GraphBinding>>();
            var listeners = new Dictionary<PluginNode, List<IPluginEventListener>>();
            foreach (var route in routes.ById.Values)
            {
                var target = route.Instrument is { } instrument ? instruments.GetValueOrDefault(instrument) : default;
                var source = route.Source is { } from ? instruments.GetValueOrDefault(from).Node : null;
                var old = prior?.Routes.GetValueOrDefault(route.Id);
                var binding = route.PrepareGraphBinding(ReferenceEquals(old?.Route, route) ? old : null, target.Node, target.DelayToMaster, source);
                byRoute.Add(route.Id, binding);
                if (target.Node is { } node)
                {
                    if (!sources.TryGetValue(node, out var group))
                    {
                        sources.Add(node, group = []);
                    }

                    group.Add(binding);
                }

                if (source is not null)
                {
                    if (!listeners.TryGetValue(source, out var group))
                    {
                        listeners.Add(source, group = []);
                    }

                    group.Add(binding.Listener);
                }
            }

            var nodes = new Dictionary<PluginNode, PluginNode.Routing>(instruments.Count);
            foreach (var (node, _) in instruments.Values)
            {
                var tracker = prior?.Nodes.GetValueOrDefault(node)?.Tracker ?? new LiveSourceSet();
                var group = sources.GetValueOrDefault(node);
                var taps = listeners.GetValueOrDefault(node);
                ILiveEventSource[] identities = group is null ? [] : [.. group.Select(b => b.Route)];
                nodes.Add(node, new PluginNode.Routing(tracker,
                    new LiveSourceSet.Selection(group is null ? [] : [.. group], version, identities, [.. identities]),
                    new PluginEventOutput.Selection(taps is null ? [] : [.. taps], taps is null ? [] : [.. taps])));
            }

            return new(engine, graph, instruments, byRoute, nodes, releases);
        }
    }

    private static Action PrepareBinding(EngineRoute? previous, EngineRoute? next, IReadOnlyDictionary<Guid, (PluginNode Node, int DelayToMaster)> instruments)
    {
        var target = next?.Instrument is { } instrument ? instruments.GetValueOrDefault(instrument) : default;
        var source = next?.Source is { } from ? instruments.GetValueOrDefault(from).Node : null;
        return EngineRoute.PrepareReplacement(previous, next, target.Node, target.DelayToMaster, source);
    }

    // The control thread retries away from the commit. It never waits while holding the route gate.
    private int EnterRouteCommit()
    {
        var busy = 0;
        while (!_routes.TryEnter())
        {
            busy++;
            Thread.Yield();
        }

        return busy;
    }

    private sealed record RouteTable(Dictionary<int, EngineRoute> ById, Dictionary<Guid, EngineRoute[]> ByTrack,
        Dictionary<int, EngineRoute.ReleaseFence> RetiringById, Dictionary<(Guid Track, int OutputHandle), EngineRoute.ReleaseFence> RetiringByOutput)
    {
        public RouteTable With(int id, EngineRoute? next, out EngineRoute? previous)
        {
            previous = ById.GetValueOrDefault(id);
            if (next is null && previous is null)
            {
                return this;
            }

            Dictionary<int, EngineRoute> byId = new(ById);
            Dictionary<Guid, EngineRoute[]> byTrack = new(ByTrack);
            var retiringById = RetiringById.Where(p => !p.Value.IsComplete).ToDictionary();
            var retiringByOutput = RetiringByOutput.Where(p => !p.Value.IsComplete).ToDictionary();
            if (previous?.Output is not null)
            {
                retiringByOutput[(previous.Track, previous.OutputHandle)] = previous.Completion;
            }

            if (next is null)
            {
                byId.Remove(id);
                retiringById[id] = previous!.Completion;
            }
            else
            {
                byId[id] = next;
                retiringById.Remove(id);
                Index(next.Track);
            }

            if (previous is not null && next?.Track != previous.Track)
            {
                Index(previous.Track);
            }

            return new RouteTable(byId, byTrack, retiringById, retiringByOutput);

            void Index(Guid track)
            {
                EngineRoute[] routes = [.. byId.Values.Where(r => r.Track == track && r.Source is null).OrderBy(r => r.Id)];
                if (routes.Length == 0)
                {
                    byTrack.Remove(track);
                }
                else
                {
                    byTrack[track] = routes;
                }
            }
        }
    }

    private void SetInputs(SetInputs spec, List<EngineProblem> problems)
    {
        var wanted = spec.Inputs.ToDictionary(i => i.Handle);
        foreach (var handle in _inputs.Keys.Where(h => !wanted.ContainsKey(h)).ToList())
        {
            _inputs.Remove(handle, out var closing);
            closing!.Input?.SetReceiver(null);
            closing.Input?.Dispose();
            ReleaseHeld(closing);
        }

        foreach (var input in spec.Inputs.Where(i => !_inputs.ContainsKey(i.Handle)))
        {
            if (Provider() is not { } provider || provider.Id != input.Provider)
            {
                problems.Add(new EngineProblem(input.Handle, $"The engine cannot open {input.Name}: no {input.Provider} provider."));
                continue;
            }

            try
            {
                var opened = provider.OpenInputAsync(new EndpointId(input.Provider, input.Key)).AsTask().GetAwaiter().GetResult();
                var entry = new InputEntry(input.Handle, opened, input.Provider, input.Name);
                _inputs[input.Handle] = entry;
                opened.SetReceiver((bytes, timestamp) => Receive(entry, bytes, timestamp));
            }
            catch (EndpointUnavailableException ex)
            {
                problems.Add(new EngineProblem(input.Handle, ex.Message));
            }
        }
    }

    // Under _routes.
    private void Thru(InputEntry input, ChannelMessage message, in LiveEvent e, TimeSpan timestamp)
    {
        var slot = (message.Channel.Index << 7) | message.Data1;
        if (message.IsNoteOff)
        {
            // A release goes wherever its note went, even if the thru track changed in between.
            if (input.HeldLiveTrack[slot] is { } heldTrack)
            {
                input.HeldLiveTrack[slot] = null;
                PostLive(heldTrack, message.Status, message.Data1, message.Data2, timestamp);
            }

            if (input.Held[slot] is { } holding)
            {
                input.Held[slot] = null;
                foreach (var route in holding)
                {
                    if (!IsFeedback(input, route))
                    {
                        Play(route, e, timestamp);
                    }
                }
            }

            return;
        }

        if (!_hasThru)
        {
            return;
        }

        var track = _thruTrack;
        var channel = message.Channel.Index;
        var graphTrack = message.Kind == ChannelMessageKind.ControlChange && message.Data1 == 64 && message.Data2 < 64
            ? input.HeldLiveSustainTrack[channel] ?? track
            : track;
        var graphAccepted = PostLive(graphTrack, message.Status, message.Data1, message.Data2, timestamp);
        if (message.Kind == ChannelMessageKind.ControlChange && message.Data1 == 64)
        {
            input.HeldLiveSustainTrack[channel] = message.Data2 >= 64 && graphAccepted ? graphTrack : null;
        }

        var routes = _routeTable.ByTrack.GetValueOrDefault(track);
        if (routes is not null)
        {
            foreach (var route in routes)
            {
                // Software instruments are owned and processed by the audio graph, never by the legacy route pump.
                if (route.Instrument is null && !route.Released && !IsFeedback(input, route))
                {
                    Play(route, e, timestamp);
                }
            }
        }

        if (message.IsNoteOn)
        {
            input.HeldLiveTrack[slot] = graphAccepted ? track : null;
            input.Held[slot] = routes;
        }
    }

    private void ReleaseHeld(InputEntry input)
    {
        lock (_routes)
        {
            for (var slot = 0; slot < input.Held.Length; slot++)
            {
                if (input.HeldLiveTrack[slot] is { } track)
                {
                    input.HeldLiveTrack[slot] = null;
                    PostLive(track, (byte)(0x80 | (slot >> 7)), (byte)(slot & 127), 0, _clock.Now);
                }

                if (input.Held[slot] is { } routes)
                {
                    input.Held[slot] = null;
                    foreach (var route in routes)
                    {
                        // As for an ordinary release: a route the note was not played on (feedback) gets no note-off.
                        if (!IsFeedback(input, route))
                        {
                            Play(route, LiveEvent.NoteOff(0, slot >> 7, slot & 127), _clock.Now);
                        }
                    }
                }
            }

            for (var channel = 0; channel < input.HeldLiveSustainTrack.Length; channel++)
            {
                if (input.HeldLiveSustainTrack[channel] is { } sustainTrack)
                {
                    input.HeldLiveSustainTrack[channel] = null;
                    PostLive(sustainTrack, (byte)(0xB0 | channel), 64, 0, _clock.Now);
                }
            }
        }
    }

    private IMidiEndpointProvider? Provider()
    {
        if (!_providerTried)
        {
            _providerTried = true;
            _provider = EnginePlatform.CreateProvider(_clock);
        }

        return _provider;
    }

    // The transport's tempo now while it plays, else the tempo at the playhead.
    private double Tempo() =>
        Playback.TryGetSongTimeAt(_clock.Now, out var song)
            ? song.BeatsPerMinute
            : StoppedTempo();

    private double StoppedTempo() => Volatile.Read(ref _tempo).TempoAt(new Tick(Math.Max(0, Playback.Position.Value))).BeatsPerMinute;

    private AnchorSpec Anchor(in TransportAnchor anchor)
    {
        var plan = -1L;
        lock (_plans)
        {
            foreach (var (tempo, id) in _planTempos)
            {
                if (ReferenceEquals(tempo, anchor.Tempo))
                {
                    plan = id;
                }
            }
        }

        return new AnchorSpec(anchor.Playing, anchor.Time.Ticks, anchor.SongTime.Ticks, plan, anchor.LoopStart, anchor.LoopEnd);
    }

    private TimingStatus? Timing()
    {
        var figures = Playback.Statistics.Read(_histogram, _fine);
        if (figures.Dispatched == _timingDispatched)
        {
            return null;
        }

        _timingDispatched = figures.Dispatched;
        var fine = ImmutableArray.CreateBuilder<FineBucket>();
        for (var i = 0; i < _fine.Length; i++)
        {
            if (_fine[i] != 0)
            {
                fine.Add(new FineBucket(i, _fine[i]));
            }
        }

        return new TimingStatus(figures.Dispatched, figures.Late, figures.SkippedLateNotes, figures.Dropped, figures.NoteOverflow, figures.MaxLateness.Ticks, [.. _histogram], fine.ToImmutable());
    }

    private void RunLive()
    {
        while (_running)
        {
            _liveWake.WaitOne(1);
            PumpRoutes();
        }
    }

    private sealed class OutputEntry : IMidiOutput, IDisposable
    {
        private readonly object _gate = new();
        private readonly IMidiOutput _physicalOutput;
        private readonly PlaybackEngine _playback;
        private readonly Action<OutputEntry> _onDisposalReady;
        private int _leases;
        private bool _disposeQueued;
        private bool _disposeReady;
        private bool _releaseProblemReported;
        private int _releaseStalls;
        private int _closeState;

        public OutputEntry(int handle, IMidiOutput output, PlaybackEngine playback, Action<OutputEntry> onDisposalReady)
        {
            Handle = handle;
            _physicalOutput = output;
            _playback = playback;
            _onDisposalReady = onDisposalReady;
        }

        public int Handle { get; }

        public OutputEntry Output => this;

        public EndpointDescriptor Endpoint => _physicalOutput.Endpoint;

        public EndpointState State => _physicalOutput.State;

        public event EventHandler<EndpointStateChangedEventArgs>? StateChanged
        {
            add => _physicalOutput.StateChanged += value;
            remove => _physicalOutput.StateChanged -= value;
        }

        public bool IsDisposed => Volatile.Read(ref _closeState) == 2;

        public SendResult Send(ReadOnlySpan<byte> message, MidiTimestamp timestamp)
        {
            var state = Volatile.Read(ref _closeState);
            if (state == 2 || state == 1 && !IsTerminal(message))
            {
                return SendResult.Closed;
            }

            return _physicalOutput.Send(message, timestamp);
        }

        public OutputLease Acquire()
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _closeState) != 0)
                {
                    throw new InvalidOperationException("The MIDI output is closing.");
                }

                _leases++;
                return new OutputLease(this);
            }
        }

        public void RequestClose()
        {
            lock (_gate)
            {
                if (_closeState == 0)
                {
                    Volatile.Write(ref _closeState, 1);
                }
            }
        }

        public void Close()
        {
            RequestClose();
            QueueDisposalIfReady();
        }

        private void Release()
        {
            lock (_gate)
            {
                if (_leases > 0)
                {
                    _leases--;
                }
            }

            QueueDisposalIfReady();
        }

        private void QueueDisposalIfReady()
        {
            lock (_gate)
            {
                if (_closeState == 0 || _leases != 0 || _disposeQueued)
                {
                    return;
                }

                _disposeQueued = true;
            }

            _playback.DisposeAfterImmediateSends(this);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_closeState == 2 || _disposeReady)
                {
                    return;
                }

                _disposeReady = true;
            }

            _onDisposalReady(this);
        }

        public bool AdvanceDisposal(int releaseBudget, out bool reportFailure)
        {
            reportFailure = false;
            lock (_gate)
            {
                if (!_disposeReady || _closeState == 2)
                {
                    return _closeState == 2;
                }

                if (_physicalOutput is ForwardingOutput forwarded)
                {
                    var sent = forwarded.ReleaseOutstanding(releaseBudget, out var complete);
                    if (!complete)
                    {
                        if (sent == 0)
                        {
                            _releaseStalls++;
                            if (_releaseStalls >= 3 && !_releaseProblemReported)
                            {
                                _releaseProblemReported = true;
                                reportFailure = true;
                            }
                        }
                        else
                        {
                            _releaseStalls = 0;
                        }

                        return false;
                    }
                }

                _physicalOutput.Dispose();
                Volatile.Write(ref _closeState, 2);
                return true;
            }
        }

        public void ForceDispose()
        {
            lock (_gate)
            {
                if (_closeState == 2)
                {
                    return;
                }

                _physicalOutput.Dispose();
                Volatile.Write(ref _closeState, 2);
            }
        }

        private static bool IsTerminal(ReadOnlySpan<byte> message)
        {
            if (message.Length < 3 || message[0] is < 0x80 or >= 0xF0)
            {
                return false;
            }

            var command = message[0] & 0xF0;
            return command == 0x80
                || command == 0x90 && message[2] == 0
                || command == 0xB0 && (message[1] == 64 && message[2] < 64 || message[1] is 120 or 123);
        }

        public sealed class OutputLease(OutputEntry entry) : IDisposable
        {
            private OutputEntry? _entry = entry;

            public void Dispose() => Interlocked.Exchange(ref _entry, null)?.Release();
        }
    }

    /// <summary>An open input, and for each channel and note the route its held note went to.</summary>
    internal sealed class InputEntry(int handle, IMidiInput? input, string provider, string name)
    {
        public int Handle { get; } = handle;

        public IMidiInput? Input { get; } = input;

        public string Provider { get; } = provider;

        public string Name { get; } = name;

        /// <summary>For each held key, the routes its note went to: the release goes there too.</summary>
        public EngineRoute[]?[] Held { get; } = new EngineRoute[]?[LiveEvent.NoteSlots];

        /// <summary>The graph track each held note went to, independent of later thru-target changes.</summary>
        public Guid?[] HeldLiveTrack { get; } = new Guid?[LiveEvent.NoteSlots];

        /// <summary>The graph track each held sustain pedal went to, independent of later thru-target changes.</summary>
        public Guid?[] HeldLiveSustainTrack { get; } = new Guid?[16];
    }
}
