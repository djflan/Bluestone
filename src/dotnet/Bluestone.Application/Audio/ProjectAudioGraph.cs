using System.Collections.Immutable;
using System.Security.Cryptography;
using Bluestone.Application.Live;
using Bluestone.Application.Plugins;
using Bluestone.Audio;
using Bluestone.Audio.Clips;
using Bluestone.Audio.Plugins;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Mixing;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Signal;
using Bluestone.Signal.Live;

namespace Bluestone.Application.Audio;

/// <summary>A render graph for a project, with what could not be included and each plugin node's latency.</summary>
/// <param name="Graph">The graph to publish to the engine; its <see cref="AudioGraph.LatencyFrames"/> is the longest path's latency, which the transport renders ahead by.</param>
/// <param name="Problems">Missing or unreadable audio files, and devices that make no sound here, in words.</param>
/// <param name="LatencyFrames">Each plugin device in the graph: frames its output lags (pipelining plus the plugin's own).</param>
public sealed record ProjectAudioGraphResult(AudioGraph Graph, ImmutableArray<string> Problems, ImmutableDictionary<DeviceId, int> LatencyFrames);

/// <summary>
/// Turns a project into a render graph (ADR 0032): audio clips, plugin instruments and effects in chain order, the
/// audio connections (ADR 0023) into track-owned strips, Group and Effect chains, and the Master chain and strip. It
/// keeps node and strip state between builds, so an edit while playing does not restart a
/// clip's stream, lose a plugin's note tracking, or reset a meter. Every path is delay-compensated (ADR 0035): the
/// compensation delay lines are kept between builds too, and a plugin that reports a new latency raises
/// <see cref="LatencyChanged"/> so the graph can be built again.
/// </summary>
/// <remarks>
/// Building has two halves (ADR 0044): describing the graph from the project (<see cref="Describe"/>, an
/// <see cref="AudioGraphDescription"/> of plain data, which the UI process can do) and realizing it
/// (<see cref="AudioGraphRealizer"/>, which owns the nodes, strip states, and delay lines, and will run in the engine
/// process). <see cref="Build"/> does both in this process.
/// </remarks>
/// <remarks>
/// A chain's audio starts with the owner's own audio (a track's audio clips, when the track plays by the mute and
/// solo rule, plus audio connected into the track or rack). Each device in order: a plugin audio effect processes
/// it; a plugin instrument adds its output; anything else (bypassed devices, MIDI effects, built-in event devices,
/// plugins that are not running) passes it on unchanged. A tap takes the audio after its device. Connections that
/// routing validation rejects are left out, and so are mixer outputs and sends that would close a loop. Every junction of a
/// chain the graph reaches gets a meter point (the chain's input by the chain's key, the point after a device by the
/// device's); a chain whose audio goes nowhere is not in the graph, so its junctions have no meter. Control
/// thread only (it opens files). It owns the clip nodes it opens: a node it replaces is closed at the next build (by
/// then the graph that replaced it is the one playing), and <see cref="Dispose"/> closes the rest.
/// </remarks>
public sealed class ProjectAudioGraph : IDisposable
{
    private readonly int _sampleRate;
    private readonly int _blockFrames;
    private readonly Func<DeviceId, PluginInstance?> _instances;
    private readonly bool _eventWires;
    private readonly AudioGraphRealizer _realizer;
    private readonly Lock _monitorGate = new();
    private ImmutableHashSet<DeviceId> _monitored = [];
    private ImmutableHashSet<DeviceId> _livePlayed = [];

    /// <param name="sampleRate">The engine's rate.</param>
    /// <param name="blockFrames">The engine's block size.</param>
    /// <param name="instances">The running plugin instance of a device, if any (the plugin bridge).</param>
    /// <param name="eventWires">
    /// Describe a run-time source's events into plugin instruments as event wires through graph nodes (ADR 0057), for the
    /// engine process. Otherwise (the in-process host) the graph only orders the source first, and live routes deliver.
    /// </param>
    public ProjectAudioGraph(int sampleRate, int blockFrames, Func<DeviceId, PluginInstance?> instances, bool eventWires = false)
    {
        _sampleRate = sampleRate;
        _blockFrames = blockFrames;
        _instances = instances ?? throw new ArgumentNullException(nameof(instances));
        _eventWires = eventWires;
        _realizer = new AudioGraphRealizer(sampleRate, blockFrames, described => instances(new DeviceId(described.Key)));
        _realizer.LatencyChanged += (_, _) => LatencyChanged?.Invoke(this, EventArgs.Empty);
    }

    public MixerStripState Master => _realizer.Master;

    /// <summary>A plugin in the graph reported a new latency (any thread); build the graph again to compensate for it.</summary>
    public event EventHandler? LatencyChanged;

    /// <summary>
    /// Plugin instruments played live with low-latency monitoring (ADR 0035): their output is not delayed for
    /// compensation. Takes effect at the next build. Any thread.
    /// </summary>
    public ImmutableHashSet<DeviceId> Monitored
    {
        get
        {
            lock (_monitorGate)
            {
                return _monitored;
            }
        }

        set
        {
            lock (_monitorGate)
            {
                _monitored = value ?? [];
            }
        }
    }

    /// <summary>
    /// Plugin instruments being played live, described for a depth-1 exchange (ADR 0043 decision 6): the engine process
    /// submits and collects their blocks in the same callback, so they add no pipeline block, and their latency in the
    /// description, and so the compensation, follows. Only the engine reads it; in this process instances keep their
    /// depth. Takes effect at the next description. Any thread.
    /// </summary>
    public ImmutableHashSet<DeviceId> LivePlayed
    {
        get
        {
            lock (_monitorGate)
            {
                return _livePlayed;
            }
        }

        set
        {
            lock (_monitorGate)
            {
                _livePlayed = value ?? [];
            }
        }
    }

    /// <summary>The meter and gain state of a mixer channel, once a graph has included it. Any thread (meters are read from the UI).</summary>
    public MixerStripState? StripOf(MixerChannelId channel) => _realizer.StripOf(channel.Value);

    /// <summary>The meter and gain state of a track-owned strip, once a graph has included it.</summary>
    public MixerStripState? TrackStripOf(TrackId track) => _realizer.StripOf(track.Value);

    /// <summary>Applies mixer meter settings to the Master and current/future strips. Control thread only.</summary>
    public void SetMixerMeterSettings(MixerMeterSettings settings) => _realizer.SetMixerMeterSettings(settings);

    // Names the empty Master's input junction, mixed with the project's ID so no two projects share its meter.
    private static readonly Guid MasterInputJunction = new("4d617374-6572-496e-7075-740000000000");

    /// <summary>
    /// The junction key of <paramref name="project"/>'s Master input while the Master has no stored chain (no devices were
    /// ever added): what the Master receives, before its fader. Scoped to the project, so a meter (and its held peak or
    /// clip) never carries into another project. Once the chain exists, its input is keyed by the chain's ID like any other.
    /// </summary>
    public static Guid MasterInputJunctionOf(ProjectId project) => Builder.SyntheticKey(project.Value, MasterInputJunction, 4);

    /// <summary>A chain junction's meter (a chain's ID for its input, a device's for the point after it), once a graph has it. Any thread.</summary>
    public AudioMeter? JunctionMeterOf(Guid junction) => _realizer.JunctionMeterOf(junction);

    /// <summary>The junctions to measure, replacing the previous set (see <see cref="AudioGraphRealizer.Watch"/>). Any thread.</summary>
    public void WatchJunctions(IEnumerable<Guid> junctions) => _realizer.Watch(junctions);

    /// <summary>The node playing a plugin device, once a graph has included it. Control thread.</summary>
    public PluginNode? PluginNodeOf(DeviceId device) => _realizer.PluginNodes.GetValueOrDefault(device.Value);

    /// <summary>Every plugin node of the last graph built, by device. Any thread.</summary>
    public ImmutableDictionary<DeviceId, PluginNode> PluginNodes { get; private set; } = ImmutableDictionary<DeviceId, PluginNode>.Empty;

    /// <param name="project">The project.</param>
    /// <param name="signal">Its evaluated signal graph (software-instrument and parameter feeds).</param>
    /// <param name="devices">The device catalog (for what each device consumes and produces).</param>
    /// <param name="projectDirectory">Where relative audio file locations start; null resolves them against the working directory.</param>
    public ProjectAudioGraphResult Build(Project project, SignalGraphResult signal, DeviceCatalog devices, string? projectDirectory)
    {
        var (description, problems) = Describe(project, signal, devices, projectDirectory);
        var realized = _realizer.Realize(description);
        PluginNodes = _realizer.PluginNodes.ToImmutableDictionary(p => new DeviceId(p.Key), p => p.Value);
        return new ProjectAudioGraphResult(
            realized.Graph,
            [.. problems.Concat(realized.Problems).Distinct()],
            realized.LatencyFrames.ToImmutableDictionary(p => new DeviceId(p.Key), p => p.Value));
    }

    /// <summary>
    /// The graph for <paramref name="project"/> as plain data, and what it leaves out in words: the half of
    /// <see cref="Build"/> that needs only the project and the running plugin instances (ADR 0044).
    /// </summary>
    public (AudioGraphDescription Description, ImmutableArray<string> Problems) Describe(Project project, SignalGraphResult signal, DeviceCatalog devices, string? projectDirectory)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(devices);
        return new Builder(this, project, signal, devices, projectDirectory).Run();
    }

    /// <summary>Closes the files of every clip node this object opened. Call once no engine renders its graphs.</summary>
    public void Dispose() => _realizer.Dispose();

    /// <summary>The song frame of a tick, at <paramref name="sampleRate"/>.</summary>
    public static long FrameAt(TempoMap tempo, Tick position, int sampleRate)
    {
        ArgumentNullException.ThrowIfNull(tempo);
        return (long)Math.Round(SecondsAt(tempo, position) * sampleRate);
    }

    /// <summary>A plugin device's events and automation as a schedule in song frames: notes become note-on and note-off pairs.</summary>
    public static PluginSchedule Schedule(ImmutableArray<SignalEvent> events, ImmutableArray<Domain.Sequencing.ParameterChange> parameters, TempoMap tempo, int sampleRate)
    {
        ArgumentNullException.ThrowIfNull(tempo);
        var scheduled = new List<(long Frame, int Rank, int Order, PluginEvent Event)>(events.Length * 2);
        for (var i = 0; i < events.Length; i++)
        {
            var e = events[i].Event;
            var frame = FrameAt(tempo, e.Position, sampleRate);
            switch (e)
            {
                case NoteEvent n:
                    scheduled.Add((frame, 1, i, PluginEvent.NoteOn(0, n.Channel.Index, n.Note.Value, n.Velocity.Value)));
                    scheduled.Add((Math.Max(frame + 1, FrameAt(tempo, n.EndPosition, sampleRate)), 0, i, PluginEvent.NoteOff(0, n.Channel.Index, n.Note.Value, n.ReleaseVelocity.Value)));
                    break;
                case NoteOffEvent n:
                    scheduled.Add((frame, 0, i, PluginEvent.NoteOff(0, n.Channel.Index, n.Note.Value, n.ReleaseVelocity.Value)));
                    break;
                case PolyPressureEvent p:
                    scheduled.Add((frame, 1, i, PluginEvent.PolyPressure(0, p.Channel.Index, p.Note.Value, p.Pressure.ToSevenBit())));
                    break;
                case ControllerEvent c:
                    scheduled.Add((frame, 1, i, PluginEvent.ControlChange(0, c.Channel.Index, c.Controller.Value, c.Value.ToSevenBit())));
                    break;
                case ChannelPressureEvent c:
                    scheduled.Add((frame, 1, i, PluginEvent.ChannelPressure(0, c.Channel.Index, c.Pressure.ToSevenBit())));
                    break;
                case PitchBendEvent b:
                    scheduled.Add((frame, 1, i, PluginEvent.PitchBend(0, b.Channel.Index, b.Value.ToFourteenBit())));
                    break;
                case ProgramEvent { Selection: { BankMsb: null, BankLsb: null } } program:
                    scheduled.Add((frame, 1, i, PluginEvent.ProgramChange(0, program.Channel.Index, program.Selection.Program.Value)));
                    break;
                case SysExEvent s when PluginEvent.TryCreateSystemExclusive(0, s.Message.Bytes.Span, out var sysEx):
                    scheduled.Add((frame, 1, i, sysEx));
                    break;
            }
        }

        // Note-offs before note-ons at one frame; otherwise canonical order.
        var ordered = scheduled.OrderBy(s => s.Frame).ThenBy(s => s.Rank).ThenBy(s => s.Order).Select(s => new ScheduledEvent(s.Frame, s.Event));
        var changes = parameters.Select(p => new ScheduledParameterChange(FrameAt(tempo, p.Position, sampleRate), p.Parameter.Value, p.Value.ToFraction()));
        return new PluginSchedule(ordered, changes);
    }

    // Song time in seconds; before tick 0 at the first tempo.
    private static double SecondsAt(TempoMap tempo, Tick position) => SecondsAt(tempo, position.Value);

    // A clip's origin can be before tick 0 (a trimmed clip moved to the start).
    private static double SecondsAt(TempoMap tempo, long position) => tempo.SignedTimeAt(position).TotalSeconds;

    private sealed class Builder(ProjectAudioGraph owner, Project project, SignalGraphResult signal, DeviceCatalog devices, string? directory)
    {
        private readonly AudioGraphDescriptionBuilder _builder = new();
        private readonly ImmutableArray<string>.Builder _problems = ImmutableArray.CreateBuilder<string>();
        private readonly Dictionary<DeviceChainId, List<int>[]> _chains = [];
        private readonly Dictionary<TrackId, List<int>> _starts = [];
        private readonly HashSet<SignalNode> _visiting = [];
        private readonly ImmutableHashSet<DeviceId> _monitored = owner.Monitored;
        private readonly ImmutableHashSet<DeviceId> _livePlayed = owner.LivePlayed;
        private readonly Dictionary<TrackId, int> _stripIndex = [];
        private readonly Dictionary<DeviceId, int> _pluginNodes = [];
        private readonly Dictionary<Guid, int> _eventNodes = [];
        private readonly HashSet<(int From, int To)> _wired = [];
        private int? _masterInput;
        private ImmutableArray<SignalConnection> _audio = [];

        public (AudioGraphDescription Description, ImmutableArray<string> Problems) Run()
        {
            var validation = SignalRoutingValidator.Errors(SignalRoutingValidator.Validate(project, devices.Lookup)).ToArray();
            _problems.AddRange(validation.Select(i => i.Message));
            var rejected = validation.SelectMany(i => i.Connections).ToHashSet();
            _audio = [.. project.Connections.Where(c => c.Kind == SignalKind.Audio && !rejected.Contains(c.Id))];
            AddStrips();

            foreach (var track in project.Sequence.Tracks.Where(t => _stripIndex.ContainsKey(t.Id)))
            {
                foreach (var node in Output(SignalNode.Track(track.Id)))
                {
                    _builder.ConnectToStrip(node, _stripIndex[track.Id]);
                }

                // A track with no stored chain (no devices yet) is its input alone: metered by the track's key, as the Device
                // View keys it, so the seam before Out shows what reaches the strip. Its stored chain meters the same node.
                if (project.ChainOf(track.Id) is null)
                {
                    _builder.AddMeterPoint(track.Id.Value, Start(track.Id));
                }
            }

            // Internal connections are materialized at their junctions by Inputs/Sources; they never sum directly
            // into Master, which must receive the ordinary post-strip Output path.
            foreach (var connection in _audio)
            {
                if (connection.AudioPurpose == AudioRoutePurpose.Output && connection.Source.Kind == SignalNodeKind.Track
                    && _stripIndex.TryGetValue(connection.Source.AsTrack(), out var sourceStrip))
                {
                    if (connection.Destination.Kind == SignalNodeKind.Master)
                    {
                        if (MasterChain() is { } masterInput)
                        {
                            _builder.RouteStripToNode(sourceStrip, masterInput);
                        }
                        else
                        {
                            _builder.RouteStripToMaster(sourceStrip);
                        }
                    }
                    else if (connection.Destination.Kind == SignalNodeKind.Track
                        && TrackInput(connection.Destination.AsTrack()) is { } destinationInput)
                    {
                        _builder.RouteStripToNode(sourceStrip, destinationInput);
                    }
                }
                else if (connection.AudioPurpose == AudioRoutePurpose.Send && connection.Source.Kind == SignalNodeKind.Track
                    && connection.Destination.Kind == SignalNodeKind.Track
                    && _stripIndex.TryGetValue(connection.Source.AsTrack(), out var sendingStrip)
                    && TrackInput(connection.Destination.AsTrack()) is { } effectInput)
                {
                    _builder.SendStripToNode(sendingStrip, effectInput, connection.SendLevelDecibels, connection.SendPreFader);
                }
            }

            var routed = _audio.Where(c => c.AudioPurpose == AudioRoutePurpose.Output && c.Source.Kind == SignalNodeKind.Track)
                .Select(c => c.Source.AsTrack()).ToHashSet();
            foreach (var track in project.Sequence.Tracks.Where(t => _stripIndex.ContainsKey(t.Id) && !routed.Contains(t.Id)))
            {
                _builder.UnrouteStrip(_stripIndex[track.Id]);
            }

            if (project.Chains.FirstOrDefault(c => c.Owner.Kind == ChainOwnerKind.Master) is { } masterChain)
            {
                foreach (var node in Fold(masterChain)[^1])
                {
                    _builder.ConnectToMaster(node);
                }
            }
            else
            {
                // With no stored chain, strips go straight to the Master bus, so latency compensation is as it always was (a
                // summing node there would take on a monitored path's exemption). The bus itself is metered, before the
                // Master fader, so an empty Master Device View shows what arrives.
                _builder.AddMasterBusMeterPoint(MasterInputJunctionOf(project.Id));
            }

            if (owner._eventWires)
            {
                WireEventSources();
            }
            else
            {
                ConnectEventSources();
            }

            // Nodes of every device and track in the project are kept, even those this graph does not play.
            var retained = project.Chains.SelectMany(c => c.Devices).Select(d => d.Id.Value).Concat(project.Sequence.Tracks.Select(t => t.Id.Value));
            return (_builder.Build(
                project.MasterStrip.GainDecibels,
                retained,
                project.MasterStrip.Pan,
                project.MasterStrip.IsMuted,
                Automation(project.MasterAutomation, AutomationParameter.MasterGain),
                Automation(project.MasterAutomation, AutomationParameter.MasterPan)),
                _problems.Distinct().ToImmutableArray());
        }

        private void AddStrips()
        {
            foreach (var track in project.Sequence.Tracks.Where(t => t.AudioStrip is not null))
            {
                var settings = track.AudioStrip!;
                _stripIndex[track.Id] = _builder.AddStrip(new DescribedStrip(track.Id.Value,
                    new MixerStripSettings(settings.GainDecibels, settings.Pan, settings.IsMuted, settings.IsSoloed))
                {
                    GainAutomation = Automation(track.Automation, AutomationParameter.AudioStripGain),
                    PanAutomation = Automation(track.Automation, AutomationParameter.AudioStripPan),
                });
            }
        }

        private ImmutableArray<DescribedAutomationPoint> Automation(ImmutableArray<AutomationLane> lanes, AutomationParameter parameter)
        {
            var lane = lanes.FirstOrDefault(candidate => candidate.Target.Parameter == parameter);
            if (lane is null)
            {
                return [];
            }

            var points = lane.Points.Select(point =>
            {
                var normalized = point.Value.ToFraction();
                var value = parameter is AutomationParameter.AudioStripGain or AutomationParameter.MasterGain
                    ? AudioStrip.MinGainDecibels + (normalized * (AudioStrip.MaxGainDecibels - AudioStrip.MinGainDecibels))
                    : (normalized * 2) - 1;
                return new DescribedAutomationPoint(FrameAt(project.Sequence.TempoMap, point.Position, owner._sampleRate), value, point.Curve == AutomationCurve.Linear);
            });
            return [.. points.GroupBy(point => point.Frame).Select(group => group.Last())];
        }

        // The audio nodes a source's output is the sum of.
        private List<int> Output(SignalNode source)
        {
            if (!_visiting.Add(source))
            {
                return [];
            }

            try
            {
                switch (source.Kind)
                {
                    case SignalNodeKind.Track:
                        var track = source.AsTrack();
                        return project.ChainOf(track) is { } chain ? Fold(chain)[^1] : Start(track);
                    case SignalNodeKind.Rack:
                        return project.FindChain(source.AsRack()) is { } rack ? Fold(rack)[^1] : [];
                    case SignalNodeKind.Device when project.FindDevice(source.AsDevice()) is var (owningChain, device):
                        return Fold(owningChain)[owningChain.Devices.IndexOf(device) + 1];
                    case SignalNodeKind.ChainInput when project.FindChain(source.AsChain()) is { } inputOf:
                        return Fold(inputOf)[0];
                    default:
                        return [];
                }
            }
            finally
            {
                _visiting.Remove(source);
            }
        }

        // The audio before the chain's first device ([0]) and after each device ([i + 1]).
        private List<int>[] Fold(DeviceChain chain)
        {
            if (_chains.TryGetValue(chain.Id, out var done))
            {
                return done;
            }

            var points = new List<int>[chain.Devices.Length + 1];
            var audio = chain.Owner.Kind switch
            {
                ChainOwnerKind.Track => Start(chain.Owner.Track),
                ChainOwnerKind.Master => MasterInput(chain),
                _ => Inputs(SignalNode.Rack(chain.Id)),
            };
            points[0] = audio;
            for (var i = 0; i < chain.Devices.Length; i++)
            {
                var device = chain.Devices[i];
                var definition = device.IsBypassed ? null : devices.Find(device.Definition.Id);
                if (definition?.Id == BuiltInDevices.AudioSource.Id)
                {
                    audio = Receive(chain, points, i, device, audio);
                }
                else if (definition is not null && definition.Produces.HasFlag(SignalKinds.Audio))
                {
                    if (NodeOf(device) is { } plugin)
                    {
                        var node = _builder.AddNode(plugin);
                        _pluginNodes[device.Id] = node;
                        if (_monitored.Contains(device.Id))
                        {
                            _builder.Monitor(node);
                        }

                        foreach (var source in Sources(chain, points, i, SignalNode.DeviceInput(device.Id, DeviceInputPort.Sidechain)))
                        {
                            _builder.ConnectSidechain(source, node);
                        }

                        if (definition.Consumes.HasFlag(SignalKinds.Audio))
                        {
                            foreach (var source in audio)
                            {
                                _builder.Connect(source, node);
                            }

                            audio = [node];
                        }
                        else
                        {
                            audio = [.. audio, node];
                        }
                    }
                    else if (!device.Definition.Id.Value.StartsWith(PluginDeviceHost.DefinitionPrefix, StringComparison.Ordinal))
                    {
                        _problems.Add($"{definition.Name} has no sound of its own; only plugin instruments and effects process audio.");
                    }
                }

                points[i + 1] = audio;
            }

            // Every junction can be metered (ADR 0037): the chain's input by the chain, the rest by the device before it.
            _builder.AddMeterPoint(chain.Id.Value, points[0]);
            for (var i = 0; i < chain.Devices.Length; i++)
            {
                _builder.AddMeterPoint(chain.Devices[i].Id.Value, points[i + 1]);
            }

            _chains[chain.Id] = points;
            return points;
        }

        // An Audio Source at chain index `at` (ADR 0037): what its input receives, at its gain, mixed with the chain's audio
        // or replacing it. A source earlier in the same chain is that junction's audio; validation keeps it earlier.
        private List<int> Receive(DeviceChain chain, List<int>[] points, int at, DeviceInstance device, List<int> audio)
        {
            // One gain node per connection and source node, never one summing them, at every gain (0 dB too, so taking a
            // node the chain already has, or one two connections both reach, is still a path of its own): a monitored
            // source (a live-played instrument) passes undelayed through its own node, and every other source keeps its
            // delay compensation through its own. A node's key follows its connection and source, so removing one source
            // leaves the others' nodes and delay lines as they were.
            var input = SignalNode.DeviceInput(device.Id, DeviceInputPort.Receive);
            var level = (float)Math.Pow(10, BuiltInDevices.ReceiverGainOf(device) / 20);
            var received = new List<int>();
            foreach (var connection in _audio.Where(c => c.AudioPurpose == AudioRoutePurpose.Internal && c.Destination == input))
            {
                foreach (var source in SourcesOf(chain, points, at, connection).Distinct())
                {
                    var node = _builder.AddNode(new DescribedNode(DescribedNodeKind.Gain, GainKey(GainKey(device.Id.Value, connection.Id.Value), _builder.KeyOf(source)), device.DisplayName) { Gain = level });
                    _builder.Connect(source, node);
                    received.Add(node);
                }
            }

            return BuiltInDevices.ReplacesOf(device) ? received : [.. audio, .. received];
        }

        // The audio nodes connected into a device input at chain index `at`, each once (a sidechain sums them).
        private List<int> Sources(DeviceChain chain, List<int>[] points, int at, SignalNode input) =>
            [.. _audio.Where(c => c.AudioPurpose == AudioRoutePurpose.Internal && c.Destination == input).SelectMany(c => SourcesOf(chain, points, at, c)).Distinct()];

        // The audio nodes one connection into a device input at chain index `at` brings: a source earlier in the same chain
        // is that junction's audio (validation keeps it earlier); any other is its owner's output, or the point after its device.
        private List<int> SourcesOf(DeviceChain chain, List<int>[] points, int at, SignalConnection connection) =>
            SignalFlow.JunctionOf(project, connection.Source) is var (source, junction) && source.Id == chain.Id
                ? junction <= at ? points[junction] : []
                : Output(connection.Source);

        // A stable key for a receiver's gain node on one source: the receiver's and the source node's keys combined, so the
        // node keeps its state between builds whatever other sources come and go.
        private static Guid GainKey(Guid device, Guid source)
        {
            Span<byte> a = stackalloc byte[16];
            Span<byte> b = stackalloc byte[16];
            device.TryWriteBytes(a);
            source.TryWriteBytes(b);
            for (var i = 0; i < 16; i++)
            {
                a[i] ^= b[(i + 7) % 16];
            }

            return new Guid(a);
        }

        // A track's own audio: its clips, when it plays, and audio connected into it.
        private List<int> Start(TrackId id)
        {
            if (_starts.TryGetValue(id, out var cached))
            {
                return cached;
            }

            var track = project.Sequence.FindTrack(id);
            var input = _builder.AddNode(new DescribedNode(DescribedNodeKind.Gain, SyntheticKey(project.Id.Value, id.Value, 2), track?.Name ?? "Track input") { Gain = 1 });
            var nodes = new List<int> { input };
            _starts[id] = nodes;
            foreach (var source in Inputs(SignalNode.Track(id)))
            {
                _builder.Connect(source, input);
            }

            if (track is not null && Plays(track) && ClipsOf(track) is { } clips)
            {
                _builder.Connect(_builder.AddNode(clips), input);
            }

            return nodes;
        }

        private List<int> Inputs(SignalNode destination) =>
            [.. _audio.Where(c => c.AudioPurpose == AudioRoutePurpose.Internal && c.Destination == destination).SelectMany(c => Output(c.Source)).Distinct()];

        private int? TrackInput(TrackId id) =>
            project.Sequence.FindTrack(id)?.AudioStrip is null ? null : Start(id)[0];

        private int? MasterChain()
        {
            var chain = project.Chains.FirstOrDefault(c => c.Owner.Kind == ChainOwnerKind.Master);
            return chain is null ? null : MasterInput(chain)[0];
        }

        private List<int> MasterInput(DeviceChain chain)
        {
            if (_masterInput is { } cached)
            {
                return [cached];
            }

            var input = _builder.AddNode(new DescribedNode(DescribedNodeKind.Gain, SyntheticKey(project.Id.Value, chain.Id.Value, 3), "Master input") { Gain = 1 });
            _masterInput = input;
            return [input];
        }

        internal static Guid SyntheticKey(Guid project, Guid owner, byte purpose)
        {
            Span<byte> input = stackalloc byte[33];
            Span<byte> hash = stackalloc byte[32];
            project.TryWriteBytes(input);
            owner.TryWriteBytes(input[16..]);
            input[32] = purpose;
            SHA256.HashData(input, hash);
            return new Guid(hash[..16]);
        }

        // The plan's rule, groups included (ADR 0030): mute and solo apply to a track's own content.
        private bool Plays(Track track) => GroupTracks.Plays(project.Sequence, track);

        private DescribedNode? ClipsOf(Track track)
        {
            var tempo = project.Sequence.TempoMap;
            var rate = owner._sampleRate;
            ImmutableArray<AudioClipRegion> regions = [.. track.Clips.OfType<AudioClip>().Select(clip =>
            {
                var start = SecondsAt(tempo, clip.Start);
                var startFrame = (long)Math.Round(start * rate);
                var endFrame = (long)Math.Round(SecondsAt(tempo, clip.End) * rate);
                var (fadeIn, fadeOut) = clip.EffectiveFades;
                var origin = SecondsAt(tempo, clip.Origin);
                // A loop is a fixed stretch of the file, measured where the clip's content starts (no time-stretching).
                var loop = clip.Loop is { IsEnabled: true } l ? (Start: SecondsAt(tempo, clip.Origin + l.Start.Value) - origin, Length: SecondsAt(tempo, clip.Origin + l.End.Value) - SecondsAt(tempo, clip.Origin + l.Start.Value)) : default((double Start, double Length)?);
                return new AudioClipRegion(Resolve(clip.Source.Location), startFrame, endFrame, start - origin)
                {
                    LoopStartSeconds = loop?.Start,
                    LoopLengthSeconds = loop?.Length,
                    Envelope = new AudioClipEnvelope(
                        PanLaw.DecibelsToGain(clip.GainDecibels),
                        fadeIn.Value == 0 ? 0 : (long)Math.Round(SecondsAt(tempo, clip.Start + fadeIn) * rate) - startFrame,
                        fadeOut.Value == 0 ? 0 : endFrame - (long)Math.Round(SecondsAt(tempo, new Tick(clip.End.Value - fadeOut.Value)) * rate),
                        clip.FadeShape == FadeShape.EqualPower),
                };
            })];
            if (regions.IsEmpty)
            {
                return null;
            }

            return new DescribedNode(DescribedNodeKind.Clips, track.Id.Value, track.Name) { Regions = regions };
        }

        private string Resolve(string location) =>
            Path.IsPathRooted(location) || directory is null ? location : Path.GetFullPath(Path.Combine(directory, location));

        // A run-time source's output reaches the plugin instruments its routes play (ADR 0056): the graph renders the source
        // first, in the same block, and counts its latency on the way to the master.
        private void ConnectEventSources()
        {
            // A source in a chain no audio path reached (a rack fed only by events) still plays its routes: its chain gets
            // its nodes here, and so does any chain (and source) that folding brings in.
            foreach (var chain in project.Chains.Where(c => !_chains.ContainsKey(c.Id)
                && c.Devices.Any(d => LiveRoutePlan.IsRunTimeSource(d, devices) && FeedsAnInstrument(d.Id))))
            {
                Fold(chain);
            }

            foreach (var (device, source) in _pluginNodes)
            {
                foreach (var plan in LiveRoutePlan.FindFrom(project, device, devices, (_, _) => null, _problems))
                {
                    if (plan.Target == LiveTargetKind.Software && plan.Instrument is { } instrument && _pluginNodes.TryGetValue(instrument, out var target))
                    {
                        // The plugin MIDI effects on the way (run at depth 1) add their own latency.
                        var delay = plan.PluginStages.Sum(stage => owner._instances(stage) is { } effect ? effect.PluginLatencyFrames : 0);
                        _builder.ConnectEvents(source, target, delay);
                    }
                }
            }
        }

        // A run-time source's output reaches the plugin instruments it plays through event wires (ADR 0057), in the same
        // block: every way from the source to an instrument becomes wires through nodes for what it passes. A plugin MIDI
        // effect, a built-in live device and a connection's channel mapping are each one node, whatever reaches them: ways
        // that share one fan out from it, and several sources reaching one merge at its input. Built-in devices the engine
        // has no live processor for pass events through, as at plan time.
        private void WireEventSources()
        {
            foreach (var chain in project.Chains.Where(c => !_chains.ContainsKey(c.Id)
                && c.Devices.Any(d => LiveRoutePlan.IsRunTimeSource(d, devices) && FeedsAnInstrument(d.Id))))
            {
                Fold(chain);
            }

            var ppqn = LiveContext.PpqnOf(project).TicksPerQuarterNote;
            WireTrackInputs(ppqn);
            foreach (var (device, source) in _pluginNodes.ToList())
            {
                foreach (var plan in LiveRoutePlan.FindAllFrom(project, device, devices, (_, _) => null))
                {
                    if (plan.Target != LiveTargetKind.Software || plan.Instrument is not { } instrument || !_pluginNodes.TryGetValue(instrument, out var target))
                    {
                        continue;
                    }

                    var from = source;
                    foreach (var stage in plan.Stages)
                    {
                        if (StageNode(stage, from, ppqn) is { } node)
                        {
                            Wire(from, node);
                            from = node;
                        }
                    }

                    Wire(from, target);
                }
            }
        }

        private void WireTrackInputs(int ppqn)
        {
            foreach (var track in project.Sequence.Tracks)
            {
                int? source = null;
                foreach (var plan in LiveRoutePlan.FindAll(project, track.Id, devices, (_, _) => null))
                {
                    if (plan.Target != LiveTargetKind.Software || plan.Instrument is not { } instrument
                        || !_pluginNodes.TryGetValue(instrument, out var target))
                    {
                        continue;
                    }

                    source ??= _builder.AddNode(new DescribedNode(DescribedNodeKind.LiveInput, track.Id.Value, $"{track.Name} live input"));
                    var from = source.Value;
                    foreach (var stage in plan.Stages)
                    {
                        if (StageNode(stage, from, ppqn) is { } node)
                        {
                            Wire(from, node);
                            from = node;
                        }
                    }

                    Wire(from, target);
                }
            }
        }

        private void Wire(int from, int to)
        {
            if (_wired.Add((from, to)))
            {
                _builder.WireEvents(from, to);
            }
        }

        // The node a way's stage runs in, after node `from`; null for a device that passes events through.
        private int? StageNode(LiveRouteStage stage, int from, int ppqn)
        {
            if (stage.Device is not { } device)
            {
                // A connection's forced channel or mapping, applied to what comes from `from`.
                int[] table = stage.Mapping is { } mapping ? LiveMappingProcessor.Table(mapping) : [.. Enumerable.Repeat(stage.Channel!.Value.Index, 16)];
                var key = MapKey(_builder.KeyOf(from), table);
                return EventNode(key, () => new DescribedNode(DescribedNodeKind.EventDevice, key, "Channel mapping")
                {
                    Events = new DescribedEventDevice(string.Empty, 0, ppqn) { Map = [.. table] },
                });
            }

            var definition = devices.Find(device.Definition.Id);
            if (DeviceCatalog.BuiltIn.HasLiveProcessor(device.Definition.Id))
            {
                return EventNode(device.Id.Value, () => new DescribedNode(DescribedNodeKind.EventDevice, device.Id.Value, device.DisplayName)
                {
                    Events = new DescribedEventDevice(device.Definition.Id.Value, 0, ppqn)
                    {
                        Parameters = [.. (DeviceCatalog.BuiltIn.Find(device.Definition.Id)?.Parameters ?? [])
                            .Select(p => new DescribedParameterValue(p.Id.Value, (device.ValueOf(p.Id) ?? p.DefaultValue).Value))],
                    },
                });
            }

            if (!device.Definition.Id.Value.StartsWith(PluginDeviceHost.DefinitionPrefix, StringComparison.Ordinal) || definition is null)
            {
                return null;
            }

            // A plugin MIDI effect: its one instance, at depth 1 so its output is played in the same block. One that
            // cannot run puts out nothing of what it handles (ADR 0056).
            if (_eventNodes.TryGetValue(device.Id.Value, out var existing))
            {
                return existing;
            }

            if (NodeOf(device, sameBlock: true) is { } plugin)
            {
                return _eventNodes[device.Id.Value] = _builder.AddNode(plugin);
            }

            var handles = definition.Handles == EventClass.None ? EventClass.Transmitted : definition.Handles;
            return EventNode(device.Id.Value, () => new DescribedNode(DescribedNodeKind.EventDevice, device.Id.Value, device.DisplayName)
            {
                Events = new DescribedEventDevice(string.Empty, (int)handles, ppqn),
            });
        }

        private int EventNode(Guid key, Func<DescribedNode> create) =>
            _eventNodes.TryGetValue(key, out var index) ? index : _eventNodes[key] = _builder.AddNode(create());

        // A mapping node's key: the node it maps and its table, so the same mapping of the same output is one node.
        private static Guid MapKey(Guid from, int[] table)
        {
            Span<byte> input = stackalloc byte[16 + (16 * sizeof(int))];
            from.TryWriteBytes(input);
            for (var i = 0; i < table.Length; i++)
            {
                BitConverter.TryWriteBytes(input[(16 + (i * sizeof(int)))..], table[i]);
            }

            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(input, hash);
            return new Guid(hash[..16]);
        }

        // Whether a run-time source's output is played by a plugin instrument (ADR 0056): only then is it run at depth 1.
        private bool FeedsAnInstrument(DeviceId device) =>
            (owner._eventWires ? LiveRoutePlan.FindAllFrom(project, device, devices, (_, _) => null) : LiveRoutePlan.FindFrom(project, device, devices, (_, _) => null)).Any(p => p.Target == LiveTargetKind.Software && p.Instrument is { } i && owner._instances(i) is not null);

        private DescribedNode? NodeOf(DeviceInstance device, bool sameBlock = false)
        {
            if (owner._instances(device.Id) is not { } instance)
            {
                return null;
            }

            var name = device.Definition.DisplayName ?? device.Definition.Id.Value;
            if ((int)instance.Request.SampleRate != owner._sampleRate)
            {
                _problems.Add($"{name} runs at {instance.Request.SampleRate} Hz and the audio device at {owner._sampleRate} Hz, so it is silent.");
                return null;
            }

            if (instance.Request.MaxBlockFrames < owner._blockFrames)
            {
                _problems.Add($"{name} takes at most {instance.Request.MaxBlockFrames} frames per block and the engine renders {owner._blockFrames}, so it is silent.");
                return null;
            }

            var feed = signal.SoftwareInstruments.FirstOrDefault(f => f.Device == device.Id);
            var parameters = signal.Parameters.FirstOrDefault(f => f.Device == device.Id);
            var schedule = Schedule(feed?.Events ?? [], parameters?.Changes ?? [], project.Sequence.TempoMap, owner._sampleRate);
            var request = instance.Request;
            // Played live, or a run-time source whose output is played in the same block (ADR 0056): no pipelining.
            var depth = sameBlock || _livePlayed.Contains(device.Id) || FeedsAnInstrument(device.Id) ? 1 : instance.PipelineDepth;
            var link = new DescribedPluginLink(
                instance.ExchangeShape,
                depth,
                instance.CollectWait,
                request.FailurePolicy == FailurePolicy.BypassInput,
                PipelineLatency.ReportedLatencyFrames(instance.PluginLatencyFrames, depth, request.MaxBlockFrames),
                instance.DataPlane);
            return new DescribedNode(DescribedNodeKind.Plugin, device.Id.Value, name) { Schedule = schedule, Link = link };
        }
    }
}
