using System.Collections.Immutable;
using Bluestone.Audio.Plugins;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Engine.Protocol;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Midi.Wire;
using Bluestone.Playback;
using Bluestone.Plugins;
using Bluestone.Signal;
using Bluestone.Signal.Live;

namespace Bluestone.Application.Live;

/// <summary>What live routes are built from.</summary>
internal sealed record LiveContext(
    Project Project,
    DeviceCatalog Devices,
    IReadOnlyDictionary<EndpointId, IMidiOutput> Outputs,
    Func<DeviceId, PluginInstance?> Plugins,
    IReadOnlyDictionary<DeviceId, PluginNode>? Nodes,
    IPlaybackTransport Engine,
    ILiveRemote? Remote = null)
{
    /// <summary>
    /// The live clock's resolution: the sequence's, multiplied as far as it goes up to 64 times, so a tick is finer than a
    /// sample at usual tempos and events keep their frame through plugin stages. Devices measure musical lengths in it.
    /// </summary>
    public Ppqn Ppqn
    {
        get
        {
            var ppqn = Project.Sequence.Ppqn.TicksPerQuarterNote;
            return new Ppqn(ppqn * Math.Clamp(Ppqn.MaxValue / ppqn, 1, 64));
        }
    }
}

/// <summary>
/// Live input (ADR 0035): notes played on a MIDI keyboard (thru and recording), the on-screen keyboard, and auditioned
/// notes go through every device on the track's live route as they are played: built-in devices in their real-time
/// form, plugin MIDI effects through their own running instance, and then to the instrument: MIDI out to an external
/// instrument, or into a plugin instrument, heard through the audio engine. Recording is not affected: it captures the
/// input before any device, as before.
/// </summary>
/// <remarks>
/// One <see cref="LiveRunner"/> per track that has been played (and the monitored track). Routes are worked out again
/// after every refresh; a route that changed (a device added, removed, bypassed, or edited, a connection, the target)
/// releases every note it sounds before the new one takes over, so nothing can hang. Routes to external instruments run
/// on the thread that posts the input (so thru stays immediate) and on the live thread every millisecond for what
/// happens later; routes to plugin instruments run on the audio thread. Methods are thread-safe.
/// </remarks>
public sealed class LiveInput : IDisposable
{
    /// <summary>The block a plugin MIDI effect gets when the live thread runs it (1.3 ms at 48 kHz).</summary>
    public const int EffectBlockFrames = 64;

    private const int DeferredGraphInputCapacity = 512;

    private readonly IPlaybackTransport _engine;
    private readonly IMonotonicClock _clock;
    private readonly ILiveRemote? _remote;
    private readonly Lock _gate = new();
    // Every way each track's live input is heard (LiveRoutePlan.FindAll), nearest first; never empty.
    private readonly Dictionary<TrackId, LiveRunner[]> _runners = [];
    // Every way each run-time source's output is heard (LiveRoutePlan.FindFrom, ADR 0056), in playback and live alike.
    private readonly Dictionary<DeviceId, LiveRunner[]> _sources = [];
    private (LiveNoteTelemetry Meter, ImmutableArray<LiveJunction> Junctions)[] _noteMeters = [];

    /// <summary>Actual route events at a junction, combined from independent single-writer meters. Any thread.</summary>
    public bool HasJunctionNotes(Guid key)
    {
        foreach (var (meter, junctions) in Volatile.Read(ref _noteMeters))
        {
            foreach (var junction in junctions)
            {
                if (junction.Key == key && meter.HasHeldNotesAtStage(junction.Stage))
                {
                    return true;
                }
            }
        }

        return false;
    }
    private readonly Dictionary<PluginNode, LiveSourceSet> _players = [];
    // Held keys change under _gate (then _heldGate, always in that order) and are read under _heldGate alone: the UI reads
    // them every frame and must never wait behind route processing.
    private readonly Dictionary<TrackId, HashSet<int>> _held = [];
    private readonly Lock _heldGate = new();
    private readonly AutoResetEvent _wake = new(false);
    private Project? _project;
    private DeviceCatalog _devices = DeviceCatalog.BuiltIn;
    private Func<ExternalInstrumentId, string?, EndpointDescriptor?> _endpoints = (_, _) => null;
    private IReadOnlyDictionary<EndpointId, IMidiOutput> _outputs = new Dictionary<EndpointId, IMidiOutput>();
    private Func<DeviceId, PluginInstance?> _plugins = _ => null;
    private IReadOnlyDictionary<DeviceId, PluginInstance> _instances = new Dictionary<DeviceId, PluginInstance>();
    private IReadOnlyDictionary<DeviceId, PluginNode>? _nodes;
    private Func<PluginNode, int> _delayToMaster = _ => 0;
    private TrackId? _monitored;
    private DeviceId? _monitoredInstrument;
    private ImmutableHashSet<DeviceId> _monitoredInstruments = [];
    private long _junctionSnapshotVersion;
    private LiveJunctionSnapshot? _acceptedGraph;
    private long _acceptedRemoteGraphId;
    private readonly Dictionary<long, (ImmutableArray<IMidiOutput> Outputs, ImmutableHashSet<TrackId> InputTracks, ImmutableArray<TrackId> Tracks)> _pendingGraphs = [];
    private readonly Dictionary<TrackId, List<(ChannelMessage Message, TimeSpan Timestamp)>> _deferredGraphInputs = [];
    private long _lastSoftwareInput;
    private Thread? _thread;
    private volatile bool _running;
    private bool _coordinateJunctionUpdates;

    internal void CoordinateJunctionUpdatesWithGraph()
    {
        lock (_gate)
        {
            if (!_coordinateJunctionUpdates)
            {
                _coordinateJunctionUpdates = true;
                Reconcile([], Context(), graph: true);
                PublishNoteMeters();
            }
        }
    }

    internal LiveJunctionSnapshot CaptureJunctions(bool retainOutputs = false)
    {
        lock (_gate)
        {
            var version = ++_junctionSnapshotVersion;
            var context = Context();
            var tracks = KnownTracks();
            var routes = context is null ? [] : Plans(context, _coordinateJunctionUpdates ? true : null);
            if (retainOutputs && _remote is { } remote && context is not null)
            {
                // Inactive tracks can be ready for their first audition without claiming shared plugin effects.
                // These routes only enter the engine graph; their independent MIDI routes remain lazy.
                var known = tracks.ToHashSet();
                var candidates = context.Project.Chains.Where(c => c.Owner.Kind == ChainOwnerKind.Track).Select(c => c.Owner.Track)
                    .Concat(context.Project.Connections.Where(c => c.Kind == SignalKind.Events && c.Source.Kind == SignalNodeKind.Track)
                        .Select(c => c.Source.AsTrack())).ToHashSet();
                var readyRoutes = routes.ToBuilder();
                var readyTracks = tracks.ToBuilder();
                foreach (var track in context.Project.Sequence.Tracks)
                {
                    if (known.Contains(track.Id) || !candidates.Contains(track.Id))
                    {
                        continue;
                    }

                    var additional = TrackPlans(context, track.Id, true, []);
                    if (!additional.IsEmpty && additional.All(p => p.Stages.Length <= EngineLimits.MaxRouteStages
                        && !p.PluginStages.Any() && remote.CanRun(p, null)))
                    {
                        readyRoutes.AddRange(additional);
                        readyTracks.Add(track.Id);
                    }
                }

                routes = readyRoutes.ToImmutable();
                tracks = readyTracks.ToImmutable();
            }

            if (retainOutputs && (context is not null || _remote is not null))
            {
                var outputs = context is null ? [] : routes.Where(r => r.UsesAudioGraph && r.Endpoint is not null)
                    .Select(r => context.Outputs.GetValueOrDefault(r.Endpoint!.Id)).OfType<IMidiOutput>().Distinct().ToImmutableArray();
                ImmutableHashSet<TrackId> inputTracks = [.. routes.Where(r => r.Source is null && r.Instrument is not null).Select(r => r.Track)];
                if (_remote is not null || !outputs.IsEmpty || !inputTracks.IsEmpty)
                {
                    _pendingGraphs.Add(version, (outputs, inputTracks, tracks));
                }
            }

            return new LiveJunctionSnapshot(version, context, routes, tracks, _monitored);
        }
    }

    internal void ApplyJunctions(LiveJunctionSnapshot snapshot, long remoteGraphId = 0)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            AcceptGraph(snapshot, remoteGraphId);
            PublishNoteMeters();
        }
    }

    internal void PublishGraph(LiveJunctionSnapshot snapshot, IReadOnlyDictionary<DeviceId, PluginNode> nodes, Func<PluginNode, int> delayToMaster, Action publish)
    {
        lock (_gate)
        {
            _nodes = nodes;
            _delayToMaster = delayToMaster;
            AcceptGraph(snapshot, remoteGraphId: 0);
            publish();
            PublishNoteMeters();
        }
    }

    private void AcceptGraph(LiveJunctionSnapshot snapshot, long remoteGraphId)
    {
        if (_coordinateJunctionUpdates && (_acceptedGraph is null || _acceptedGraph.Version < snapshot.Version))
        {
            var knownTracks = KnownTracks();
            var newTracks = knownTracks.Where(t => !snapshot.Tracks.Contains(t)).ToArray();
            _acceptedGraph = snapshot;
            _acceptedRemoteGraphId = remoteGraphId;
            var independentClaims = ActiveRunners.Where(r => !r.Plan.UsesAudioGraph).SelectMany(r => r.Plan.PluginStages).ToHashSet();
            Reconcile([.. snapshot.Routes.Where(p => (p.Source is not null || knownTracks.Contains(p.Track))
                && !p.PluginStages.Any(independentClaims.Contains))],
                snapshot.Context, graph: true, graphInstalled: _remote is not null);

            // A track may have been auditioned for the first time while the graph was loading.
            if (snapshot.Context is { } context)
            {
                foreach (var track in newTracks)
                {
                    var claimed = ActiveRunners.SelectMany(r => r.Plan.PluginStages).ToHashSet();
                    var additional = TrackPlans(context, track, true, claimed);
                    if (!additional.IsEmpty)
                    {
                        Replace(track, [.. additional.Select(p => Create(p, context)),
                            .. (_runners.GetValueOrDefault(track) ?? []).Where(r => r.Plan.Target != LiveTargetKind.None)]);
                    }
                }
            }

            if (Context() is { } latest)
            {
                // A MIDI-only route that wanted a shared plugin can claim it as soon as the accepted graph lets it go.
                Reconcile(Plans(latest, false), latest, graph: false);
            }
        }
    }

    internal void FinishGraphSubmission(long version, bool through = true)
    {
        lock (_gate)
        {
            if (!through)
            {
                _pendingGraphs.Remove(version);
            }
            else
            {
                foreach (var older in _pendingGraphs.Keys.Where(v => v <= version).ToList())
                {
                    _pendingGraphs.Remove(older);
                }
            }

            foreach (var (track, input) in _deferredGraphInputs.ToArray())
            {
                if (PendingGraphOmits(track))
                {
                    continue;
                }

                _deferredGraphInputs.Remove(track);
                if (_acceptedRemoteGraphId <= 0 || _runners.GetValueOrDefault(track) is not { } runners)
                {
                    continue;
                }

                var managed = runners.Where(r => IsManagedRemotely(r) && r.CanPlay).ToArray();
                if (managed.Length == 0)
                {
                    continue;
                }

                if (!_acceptedGraph!.Tracks.Contains(track))
                {
                    foreach (var runner in managed)
                    {
                        Attach(runner);
                    }
                }

                foreach (var (message, timestamp) in input)
                {
                    _remote!.PostGraph(track, message, timestamp);
                }
            }
        }
    }

    private bool PendingGraphOmits(TrackId track) =>
        _pendingGraphs.Any(g => g.Key > (_acceptedGraph?.Version ?? 0) && !g.Value.Tracks.Contains(track));

    private IEnumerable<LiveRunner> ActiveRunners => _runners.Values.Concat(_sources.Values).SelectMany(r => r);

    private void PublishNoteMeters() =>
        Volatile.Write(ref _noteMeters, [.. ActiveRunners.Where(r => !r.IsRemote).Select(r => (r.Notes, r.Plan.Junctions))]);

    internal bool HoldsGraphOutput(IMidiOutput output)
    {
        lock (_gate)
        {
            return ActiveRunners.Any(r => r.Plan.UsesAudioGraph && ReferenceEquals(r.External, output))
                || _pendingGraphs.Values.Any(g => g.Outputs.Any(o => ReferenceEquals(o, output)));
        }
    }

    private LiveRoutingContext? Context()
    {
        if (_project is not { } project)
        {
            return null;
        }

        return new LiveRoutingContext(project, _devices, _endpoints, _outputs, _instances);
    }

    public LiveInput(IPlaybackTransport engine, IMonotonicClock clock)
        : this(engine, clock, null)
    {
    }

    /// <param name="engine">The transport, and where thru to external instruments is sent.</param>
    /// <param name="clock">The live clock.</param>
    /// <param name="remote">The engine process, which runs routes to external instruments with built-in devices (ADR 0044).</param>
    internal LiveInput(IPlaybackTransport engine, IMonotonicClock clock, ILiveRemote? remote)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _remote = remote;
    }

    /// <summary>Input-to-heard latency of notes played into plugin instruments, measured on the audio thread.</summary>
    public LiveLatencyMeter Latency { get; } = new();

    /// <summary>Raised (on the posting thread) whenever input goes to a plugin instrument: live monitoring is active.</summary>
    /// <summary>
    /// Routes from run-time sources left out at the last rebuild, and why (ADR 0056): one plugin effect runs for one route
    /// only. Any thread.
    /// </summary>
    public ImmutableArray<string> RouteProblems { get; private set; } = [];

    public event EventHandler? SoftwareInput;

    /// <summary>Raised when the plugin instrument the monitored track plays changes.</summary>
    public event EventHandler? MonitoredInstrumentChanged;

    /// <summary>When input last went to a plugin instrument, on the live clock; <see cref="TimeSpan.MinValue"/> if never.</summary>
    public TimeSpan LastSoftwareInput => Volatile.Read(ref _lastSoftwareInput) is var ticks && ticks == 0 ? TimeSpan.MinValue : TimeSpan.FromTicks(ticks);

    /// <summary>
    /// The track whose route is kept ready (the thru or recording track). Its plugin instrument, if any, is the one
    /// low-latency monitoring applies to.
    /// </summary>
    public TrackId? Monitored
    {
        get => _monitored;
        set
        {
            lock (_gate)
            {
                _monitored = value;
                if (value is { } track)
                {
                    RunnersFor(track);
                }
            }

            UpdateMonitoredInstrument();
        }
    }

    /// <summary>The nearest plugin instrument the monitored track plays live, if any.</summary>
    public DeviceId? MonitoredInstrument => _monitoredInstrument;

    /// <summary>Every plugin instrument the monitored track plays live (ADR 0037: a layered chain plays them all).</summary>
    public ImmutableHashSet<DeviceId> MonitoredInstruments => Volatile.Read(ref _monitoredInstruments);

    /// <summary>Plugin instances, for plugin MIDI effects on live routes (the plugin bridge).</summary>
    public void UsePlugins(Func<DeviceId, PluginInstance?> plugins)
    {
        lock (_gate)
        {
            _plugins = plugins ?? throw new ArgumentNullException(nameof(plugins));
            RebuildLocked();
        }
    }

    /// <summary>
    /// The nodes the audio engine plays plugin instruments with, and the frames from each one's output until the master
    /// puts it out (<see cref="Bluestone.Audio.AudioGraph.DelayToMasterOf"/>, for the latency meter), or null while no audio
    /// device is open (routes to plugin instruments are then silent).
    /// </summary>
    public void UseInstruments(IReadOnlyDictionary<DeviceId, PluginNode>? nodes, Func<PluginNode, int>? delayToMaster = null)
    {
        lock (_gate)
        {
            _nodes = nodes;
            _delayToMaster = delayToMaster ?? (_ => 0);
            if (_coordinateJunctionUpdates && _acceptedGraph is { } graph)
            {
                Reconcile(graph.Routes, graph.Context, graph: true);
            }
            else
            {
                RebuildLocked();
            }

            PublishNoteMeters();
        }
    }

    /// <summary>Works out every route again after a refresh. <paramref name="outputs"/> are the MIDI outputs open now.</summary>
    public void Update(Project project, DeviceCatalog devices, Func<ExternalInstrumentId, string?, EndpointDescriptor?> endpoints, IReadOnlyDictionary<EndpointId, IMidiOutput> outputs)
    {
        lock (_gate)
        {
            _project = project ?? throw new ArgumentNullException(nameof(project));
            _devices = devices ?? throw new ArgumentNullException(nameof(devices));
            _endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
            _outputs = outputs ?? throw new ArgumentNullException(nameof(outputs));
            RebuildLocked();
        }

        UpdateMonitoredInstrument();
    }

    /// <summary>The nearest way live input on <paramref name="track"/> is heard now (the first of <see cref="PlansOf"/>).</summary>
    public LiveRoutePlan? PlanOf(TrackId track)
    {
        lock (_gate)
        {
            return RunnersFor(track) is [var first, ..] ? first.Plan : null;
        }
    }

    /// <summary>Every way live input on <paramref name="track"/> is heard now, nearest first.</summary>
    public ImmutableArray<LiveRoutePlan> PlansOf(TrackId track)
    {
        lock (_gate)
        {
            return [.. (RunnersFor(track) ?? []).Select(r => r.Plan)];
        }
    }

    /// <summary>
    /// Plays <paramref name="message"/> on <paramref name="track"/>'s live route. <paramref name="source"/> is the input it
    /// came from: input is never sent back out to where it came from (an IAC bus used both ways would loop forever).
    /// </summary>
    /// <returns>Whether the route can play it (it reaches an instrument that is available now).</returns>
    public bool Post(TrackId track, ChannelMessage message, TimeSpan timestamp, EndpointDescriptor? source = null)
    {
        if (!LiveEvent.TryFromMidi(0, message.Status, message.Data1, message.Data2, out var e))
        {
            return false;
        }

        var software = false;
        var played = false;
        lock (_gate)
        {
            // Held keys count what arrives, whether or not the route can play it (callers always send the release). They
            // change under _gate, in order with panic and the routes; the UI reads them under _heldGate alone.
            Release(track, message);
            Press(track, message);
            var runners = RunnersFor(track) ?? [];
            var graphInputAccepted = true;
            if (_coordinateJunctionUpdates && _remote is not null && (source is null || !_remote.IsEngineInput(source))
                && HasRemoteGraphInput(track, runners))
            {
                var awaitingFirstGraph = _acceptedRemoteGraphId == 0;
                if (awaitingFirstGraph)
                {
                    _deferredGraphInputs.TryAdd(track, []);
                }

                // The accepting engine may already be running its next graph before its acknowledgement arrives.
                if (!_deferredGraphInputs.TryGetValue(track, out var deferred))
                {
                    _remote.PostGraph(track, message, timestamp);
                }
                else if (message.IsNoteOff && deferred.FindIndex(input => input.Message.IsNoteOn
                    && input.Message.Channel == message.Channel && input.Message.Data1 == message.Data1) is var matching && matching >= 0)
                {
                    // A completed audition never sounded. Don't replay the press and release in one render block.
                    deferred.RemoveAt(matching);
                }
                else if (deferred.Count < DeferredGraphInputCapacity)
                {
                    deferred.Add((message, timestamp));
                }
                else
                {
                    // Nothing buffered has sounded. Drop the batch rather than losing just a release.
                    deferred.Clear();
                    graphInputAccepted = false;
                }

                played = awaitingFirstGraph && graphInputAccepted;
            }

            foreach (var runner in runners)
            {
                if (!runner.CanPlay || (source is not null && runner.ExternalEndpoint is { } endpoint && IsFeedback(source, endpoint)))
                {
                    continue;
                }

                played |= graphInputAccepted || !IsManagedRemotely(runner);
                if (runner.IsRemote)
                {
                    // The engine already played input from its own inputs on its thru routes; the rest is sent there.
                    if ((!_coordinateJunctionUpdates || !runner.Plan.UsesAudioGraph)
                        && runner.RemoteRoute >= 0 && !(source is not null && _remote!.IsEngineInput(source)))
                    {
                        _remote!.Post(runner.RemoteRoute, message, timestamp);
                    }

                    continue;
                }

                runner.Enqueue(e, timestamp);
                if (runner.IsAudioDriven)
                {
                    software = true;
                }
                else
                {
                    runner.Pump(_clock.Now, Tempo());
                }
            }
        }

        if (!played)
        {
            return false;
        }

        if (software)
        {
            Volatile.Write(ref _lastSoftwareInput, Math.Max(1, _clock.Now.Ticks));
            SoftwareInput?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _wake.Set();
        }

        return true;
    }

    private bool HasRemoteGraphInput(TrackId track, LiveRunner[] runners)
    {
        if (_acceptedRemoteGraphId > 0)
        {
            foreach (var runner in runners)
            {
                if (runner.IsRemote && runner.Plan.UsesAudioGraph)
                {
                    return true;
                }
            }
        }

        foreach (var pending in _pendingGraphs.Values)
        {
            if (pending.InputTracks.Contains(track))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Advances the routes the audio engine does not run to now. The live thread calls this every millisecond; tests call it.</summary>
    public void Pump()
    {
        lock (_gate)
        {
            var now = _clock.Now;
            var tempo = Tempo();
            var stopped = StoppedTempo();
            foreach (var runners in _runners.Values.Concat(_sources.Values))
            {
                foreach (var runner in runners)
                {
                    runner.StoppedTempo = stopped;
                    runner.Pump(now, tempo);
                }
            }
        }
    }

    /// <summary>
    /// Whether live notes are held on <paramref name="track"/> now (keys pressed and not released), for the note lamps of
    /// its chain (ADR 0037). Counts what arrives, whether or not the route could play it; All Notes Off and All Sound Off
    /// release a channel's keys. Any thread.
    /// </summary>
    public bool HasHeldNotes(TrackId track)
    {
        lock (_heldGate)
        {
            return _held.TryGetValue(track, out var keys) && keys.Count > 0;
        }
    }

    /// <summary>Ends every live note now (panic): routes start again from nothing.</summary>
    public void ReleaseAll()
    {
        lock (_gate)
        {
            lock (_heldGate)
            {
                _held.Clear();
            }

            foreach (var input in _deferredGraphInputs.Values)
            {
                input.Clear();
            }

            foreach (var track in _runners.Keys.ToList())
            {
                Replace(track, [.. _runners[track].Select(r => IsManagedRemotely(r) ? r : Create(r.Plan))]);
            }

            foreach (var (source, runners) in _sources.ToList())
            {
                var next = runners.Select(r => IsManagedRemotely(r) ? r : Create(r.Plan)).ToArray();
                foreach (var runner in runners.Where(r => !next.Contains(r)))
                {
                    Retire(runner);
                }

                foreach (var runner in next.Where(r => !runners.Contains(r)))
                {
                    Attach(runner);
                }

                _sources[source] = next;
            }

            PublishNoteMeters();
        }
    }

    // A key is channel × 128 + note. Under _gate; takes _heldGate.
    private void Press(TrackId track, ChannelMessage message)
    {
        if ((message.Status & 0xF0) != 0x90 || message.Data2 == 0)
        {
            return;
        }

        lock (_heldGate)
        {
            if (!_held.TryGetValue(track, out var keys))
            {
                _held[track] = keys = [];
            }

            keys.Add(((message.Status & 0x0F) * 128) + message.Data1);
        }
    }

    // A note-off, a note-on with velocity 0, or All Sound Off / All Notes Off (CC 120 / 123) for its channel. Under _gate; takes _heldGate.
    private void Release(TrackId track, ChannelMessage message)
    {
        lock (_heldGate)
        {
            ReleaseHeld(track, message);
        }
    }

    private void ReleaseHeld(TrackId track, ChannelMessage message)
    {
        if (!_held.TryGetValue(track, out var keys))
        {
            return;
        }

        var kind = message.Status & 0xF0;
        var channel = message.Status & 0x0F;
        if (kind == 0x80 || (kind == 0x90 && message.Data2 == 0))
        {
            keys.Remove((channel * 128) + message.Data1);
        }
        else if (kind == 0xB0 && message.Data1 is 120 or 123)
        {
            keys.RemoveWhere(key => key / 128 == channel);
        }
    }

    /// <summary>Starts the live thread, which pumps routes to external instruments every millisecond.</summary>
    public void Start()
    {
        if (_thread is not null)
        {
            return;
        }

        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "Bluestone live input", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Releases every live note and stops the live thread.</summary>
    public void Dispose()
    {
        _running = false;
        _wake.Set();
        _thread?.Join();
        _thread = null;
        lock (_gate)
        {
            foreach (var runner in _runners.Values.Concat(_sources.Values).SelectMany(r => r))
            {
                Retire(runner);
            }

            _runners.Clear();
            _sources.Clear();
            _pendingGraphs.Clear();
            _deferredGraphInputs.Clear();
            PublishNoteMeters();
        }

        _wake.Dispose();
    }

    /// <summary>Makes sure <paramref name="track"/>'s route is ready, so thru in the engine can play on it.</summary>
    internal void Prepare(TrackId track)
    {
        lock (_gate)
        {
            RunnersFor(track);
        }
    }

    /// <summary>The nearest way's runner (tests).</summary>
    internal LiveRunner? RunnerOf(TrackId track)
    {
        lock (_gate)
        {
            return _runners.GetValueOrDefault(track) is [var first, ..] ? first : null;
        }
    }

    private static bool IsFeedback(EndpointDescriptor input, EndpointDescriptor output) =>
        input.Id.Provider == output.Id.Provider && string.Equals(input.DisplayName, output.DisplayName, StringComparison.Ordinal);

    private void Run()
    {
        while (_running)
        {
            _wake.WaitOne(1);
            Pump();
        }
    }

    // The runners for a track, made when first needed. Under _gate.
    private LiveRunner[]? RunnersFor(TrackId track)
    {
        if (_runners.TryGetValue(track, out var runners))
        {
            return runners;
        }

        var current = Context();
        var accepted = _coordinateJunctionUpdates ? _acceptedGraph?.Context : current;
        if (current?.Project.Sequence.FindTrack(track) is null && accepted?.Project.Sequence.FindTrack(track) is null)
        {
            return null;
        }

        var claimed = ActiveRunners.SelectMany(r => r.Plan.PluginStages).ToHashSet();
        var independent = current is null ? [] : TrackPlans(current, track, _coordinateJunctionUpdates ? false : null, claimed);
        claimed.UnionWith(independent.SelectMany(p => p.PluginStages));
        var graph = !_coordinateJunctionUpdates || accepted is null ? [] : TrackPlans(accepted, track, true, claimed);
        runners = [.. graph.Select(p => Create(p, accepted)), .. independent.Select(p => Create(p, current))];
        if (runners.Length == 0)
        {
            runners = [Create(new LiveRoutePlan(track, [], LiveTargetKind.None, null, null))];
        }
        foreach (var runner in runners)
        {
            var installed = _acceptedRemoteGraphId > 0 && runner.Plan.UsesAudioGraph
                && _acceptedGraph?.Routes.Any(r => r.IsSameAs(runner.Plan)) == true;
            if (installed && IsManagedRemotely(runner) && PendingGraphOmits(track))
            {
                _deferredGraphInputs.TryAdd(track, []);
            }

            Attach(runner, graphInstalled: installed);
        }

        _runners[track] = runners;
        PublishNoteMeters();
        return runners;
    }

    private static ImmutableArray<LiveRoutePlan> TrackPlans(LiveRoutingContext context, TrackId track, bool? graph, HashSet<DeviceId> claimed)
    {
        return context.Project.Sequence.FindTrack(track) is null ? [] :
            [.. LiveRoutePlan.FindAll(context.Project, track, context.Devices, context.Endpoints)
                .Where(p => Selected(p, graph) && !p.PluginStages.Any(claimed.Contains))];
    }

    private static bool Selected(LiveRoutePlan plan, bool? graph) => graph is null || plan.UsesAudioGraph == graph;

    private LiveRunner Create(LiveRoutePlan plan, LiveRoutingContext? context = null)
    {
        context ??= (plan.UsesAudioGraph ? _acceptedGraph?.Context : null) ?? Context()!;
        var runner = LiveRunner.Create(plan, new LiveContext(context.Project, context.Devices, context.Outputs,
            id => context.Instances.GetValueOrDefault(id), _nodes, _engine, _remote), Latency);
        runner.StoppedTempo = StoppedTempo();
        return runner;
    }

    // Under _gate. Plugin instances are looked up here, on a control thread, never where input is posted.
    private void RebuildLocked()
    {
        if (_project is not { } project)
        {
            return;
        }

        var instances = new Dictionary<DeviceId, PluginInstance>();
        foreach (var device in project.Chains.SelectMany(c => c.Devices))
        {
            if (_plugins(device.Id) is { } instance)
            {
                instances[device.Id] = instance;
            }
        }

        _instances = instances;

        var context = Context()!;
        bool? graph = _coordinateJunctionUpdates ? false : null;
        Reconcile(Plans(context, graph), context, graph);
        PublishNoteMeters();
    }

    // Resolve the graph-owned routes without constructing processors or changing the accepted runners.
    private ImmutableArray<LiveRoutePlan> Plans(LiveRoutingContext context, bool? graph)
    {
        var project = context.Project;
        var claimed = ActiveRunners.Where(r => !Selected(r.Plan, graph)).SelectMany(r => r.Plan.PluginStages).ToHashSet();
        var problems = new List<string>();
        var plans = ImmutableArray.CreateBuilder<LiveRoutePlan>();
        if (graph != false)
        {
            foreach (var source in project.Chains.SelectMany(c => c.Devices).Where(d => LiveRoutePlan.IsRunTimeSource(d, context.Devices)))
            {
                foreach (var plan in LiveRoutePlan.FindFrom(project, source.Id, context.Devices, context.Endpoints, problems))
                {
                    var shared = plan.PluginStages.Where(claimed.Contains).ToList();
                    if (shared.Count > 0)
                    {
                        problems.Add(LiveRoutePlan.Unshared(project, plan, shared[0]));
                    }
                    else
                    {
                        plans.Add(plan);
                        claimed.UnionWith(plan.PluginStages);
                    }
                }
            }

            RouteProblems = [.. problems.Distinct()];
        }

        foreach (var track in KnownTracks())
        {
            var tracks = TrackPlans(context, track, graph, claimed);
            plans.AddRange(tracks);
            claimed.UnionWith(tracks.SelectMany(p => p.PluginStages));
        }

        return plans.ToImmutable();
    }

    private ImmutableArray<TrackId> KnownTracks() =>
        [.. _runners.Keys.Concat(_monitored is { } monitored ? [monitored] : []).Distinct()];

    private void Reconcile(ImmutableArray<LiveRoutePlan> plans, LiveRoutingContext? context, bool? graph, bool graphInstalled = false)
    {
        var sources = plans.Where(p => p.Source is not null).ToLookup(p => p.Source!.Value);
        var tracks = plans.Where(p => p.Source is null).ToLookup(p => p.Track);
        var nextSources = _sources.Keys.Concat(sources.Select(g => g.Key)).Distinct()
            .ToDictionary(key => key, key => Next(_sources.GetValueOrDefault(key) ?? [], sources[key]));
        var nextTracks = _runners.Keys.Concat(tracks.Select(g => g.Key)).Distinct()
            .ToDictionary(key => key, key => Next(_runners.GetValueOrDefault(key) ?? [], tracks[key]));

        // Retire across all routes before attaching any replacement: a plugin effect has just one driver.
        var before = ActiveRunners.ToHashSet();
        var after = nextSources.Values.Concat(nextTracks.Values).SelectMany(r => r).ToHashSet();
        foreach (var runner in before.Where(r => !after.Contains(r)))
        {
            Retire(runner);
        }

        foreach (var runner in after.Where(r => !before.Contains(r)))
        {
            Attach(runner, graphInstalled);
        }

        _sources.Clear();
        foreach (var (source, next) in nextSources)
        {
            if (next.Length > 0)
            {
                _sources[source] = next;
            }
        }

        _runners.Clear();
        foreach (var (track, next) in nextTracks)
        {
            if (next.Length > 0)
            {
                _runners[track] = next;
            }
            else if (_project?.Sequence.FindTrack(track) is not null)
            {
                _runners[track] = [Create(new LiveRoutePlan(track, [], LiveTargetKind.None, null, null))];
            }
        }

        LiveRunner[] Next(LiveRunner[] current, IEnumerable<LiveRoutePlan> wanted)
        {
            var next = current.Where(r => !Selected(r.Plan, graph)).Concat(Reuse(current, [.. wanted.Select(p => Create(p, context))])).ToArray();
            return graph is not null && next.Any(r => r.Plan.Source is null && r.Plan.Target != LiveTargetKind.None)
                ? [.. next.Where(r => r.Plan.Target != LiveTargetKind.None).OrderByDescending(r => r.Plan.UsesAudioGraph)] : next;
        }
    }

    private LiveRunner[] Reuse(LiveRunner[] current, LiveRunner[] fresh)
    {
        var next = new LiveRunner[fresh.Length];
        for (var i = 0; i < fresh.Length; i++)
        {
            var candidate = fresh[i];
            var existing = current.FirstOrDefault(r => r.Plan.IsSameAs(candidate.Plan) && SameBinding(r, candidate));
            if (existing is null)
            {
                next[i] = candidate;
                continue;
            }

            var junctionsChanged = !existing.Plan.Junctions.SequenceEqual(candidate.Plan.Junctions);
            if (junctionsChanged)
            {
                existing.RefreshJunctions(candidate.Plan, applyObservations: true, ++_junctionSnapshotVersion);
                if (existing.IsRemote && existing.RemoteRoute >= 0 && !IsManagedRemotely(existing))
                {
                    _remote!.UpdateJunctions(existing.RemoteRoute, candidate.Plan.Junctions);
                }
            }

            if (existing.Node is { } node)
            {
                existing.DelayToMasterFrames = _delayToMaster(node);
            }

            next[i] = existing;
        }

        return next;
    }

    private static bool SameBinding(LiveRunner a, LiveRunner b) =>
        ReferenceEquals(a.Node, b.Node)
        && ReferenceEquals(a.SourceNode, b.SourceNode)
        && a.IsRemote == b.IsRemote
        && (!a.IsRemote || ReferenceEquals(a.External, b.External))
        && a.ExternalEndpoint?.Id == b.ExternalEndpoint?.Id
        && a.CanPlay == b.CanPlay
        && a.PluginStages.Select(s => s.Instance).SequenceEqual(b.PluginStages.Select(s => s.Instance));

    // Old routes go before new ones come, so two generations of a route never play, pump, or drive a plugin effect at once.
    // Runners in both are kept as they are. The engine keeps a retired route's plugin effects loaded a moment, so its last
    // releases still reach them (MidiEngine.Retire).
    private void Replace(TrackId track, LiveRunner[] next)
    {
        var old = _runners.GetValueOrDefault(track) ?? [];
        foreach (var runner in old.Where(r => !next.Contains(r)))
        {
            Retire(runner);
        }

        foreach (var runner in next.Where(r => !old.Contains(r)))
        {
            Attach(runner);
        }

        _runners[track] = next;
    }

    // Every runner that plays a node is in the node's live source set, so several tracks can play one instrument.
    private bool IsManagedRemotely(LiveRunner runner) => _coordinateJunctionUpdates && runner.IsRemote && runner.Plan.UsesAudioGraph;

    private void Attach(LiveRunner runner, bool graphInstalled = false)
    {
        if (runner.Plan.UsesAudioGraph && _acceptedGraph is { } graph)
        {
            runner.FirstGraphVersion = graph.Version;
        }

        var managed = IsManagedRemotely(runner);
        if (runner.IsRemote && runner.RemoteRoute < 0 && (!managed || !graphInstalled && _acceptedRemoteGraphId > 0))
        {
            // A newly auditioned track may be absent from a graph already running in the engine. Wait for
            // acknowledgement rather than sending a stale binding followed by input that would have no destination.
            if (managed && PendingGraphOmits(runner.Plan.Track))
            {
                _deferredGraphInputs.TryAdd(runner.Plan.Track, []);
                return;
            }

            var graphId = managed ? _acceptedRemoteGraphId : 0;
            var context = (graphId > 0 ? _acceptedGraph?.Context : null) ?? Context()!;
            runner.RemoteRoute = _remote!.Add(runner.Plan, runner.External,
                new LiveContext(context.Project, context.Devices, context.Outputs, _ => null, null, _engine).Ppqn,
                context.Instances.GetValueOrDefault, device => context.Devices.Find(device.Definition.Id)?.Handles ?? EventClass.Transmitted, graphId);
        }

        if (runner.Node is { } node)
        {
            runner.DelayToMasterFrames = _delayToMaster(node);
            if (!_players.TryGetValue(node, out var players))
            {
                _players[node] = players = new LiveSourceSet();
            }

            players.Add(runner);
            node.LiveSource = players;
        }

        // A route from a run-time source listens once it plays (ADR 0056).
        if (!runner.IsRemote && runner.SourceNode is { } source && runner.SourceListener is { } listener)
        {
            source.EventOutput.Add(listener);
        }
    }

    // The audio thread releases what a node's runner sounds when it leaves the set; others release here and now.
    private void Retire(LiveRunner runner)
    {
        // What the source queued for it is never played; the release that follows ends what it sounds.
        if (runner.SourceListener is { } listener)
        {
            runner.SourceNode?.EventOutput.Remove(listener);
        }

        runner.Detach();
        if (runner.Node is { } node)
        {
            if (_players.TryGetValue(node, out var players))
            {
                players.Remove(runner);
                if (players.Count == 0)
                {
                    _players.Remove(node);
                    if (ReferenceEquals(node.LiveSource, players))
                    {
                        node.LiveSource = null;
                    }
                }
            }
        }
        else if (runner.IsRemote)
        {
            if (runner.RemoteRoute >= 0)
            {
                _remote!.Remove(runner.RemoteRoute);
                runner.RemoteRoute = -1;
            }
        }
        else
        {
            runner.ReleaseNow();
        }
    }

    private void UpdateMonitoredInstrument()
    {
        ImmutableHashSet<DeviceId> instruments;
        DeviceId? instrument;
        lock (_gate)
        {
            var software = _monitored is { } track && Context() is { } context && _coordinateJunctionUpdates
                ? TrackPlans(context, track, true, []).Where(p => p.Instrument is not null).Select(p => p.Instrument!.Value).ToList()
                : _monitored is { } active && _runners.TryGetValue(active, out var runners)
                ? runners.Select(r => r.Plan).Where(p => p.Target == LiveTargetKind.Software).Select(p => p.Instrument!.Value).ToList()
                : [];
            instrument = software.Count > 0 ? software[0] : null;
            instruments = [.. software];
        }

        if (instrument != _monitoredInstrument || !instruments.SetEquals(_monitoredInstruments))
        {
            _monitoredInstrument = instrument;
            Volatile.Write(ref _monitoredInstruments, instruments);
            MonitoredInstrumentChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    // The transport's tempo now while it plays, else the tempo at the playhead.
    private double Tempo() => _engine.TryGetSongTimeAt(_clock.Now, out var song) ? song.BeatsPerMinute : StoppedTempo();

    private double StoppedTempo() =>
        _project?.Sequence.TempoMap is { } tempo ? tempo.TempoAt(new Tick(Math.Max(0, _engine.Position.Value))).BeatsPerMinute : 120;
}

internal sealed record LiveJunctionSnapshot(
    long Version,
    LiveRoutingContext? Context,
    ImmutableArray<LiveRoutePlan> Routes,
    ImmutableArray<TrackId> Tracks,
    TrackId? Monitored)
{
    public ImmutableHashSet<DeviceId> MonitoredInstruments =>
        [.. Routes.Where(r => r.Track == Monitored && r.Instrument is not null).Select(r => r.Instrument!.Value)];
}

internal sealed record LiveRoutingContext(Project Project, DeviceCatalog Devices,
    Func<ExternalInstrumentId, string?, EndpointDescriptor?> Endpoints, IReadOnlyDictionary<EndpointId, IMidiOutput> Outputs,
    IReadOnlyDictionary<DeviceId, PluginInstance> Instances);
