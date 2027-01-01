using System.Collections.Concurrent;
using System.Collections.Immutable;
using Bluestone.Audio.Clips;
using Bluestone.Audio.Plugins;
using Bluestone.Plugins;
using NotificationKind = Bluestone.Plugins.Protocol.NotificationKind;

namespace Bluestone.Audio;

/// <summary>A realized graph: the graph to publish, what could not be played, and each plugin node's latency by key.</summary>
/// <param name="Graph">The graph; its <see cref="AudioGraph.LatencyFrames"/> is the longest path's latency.</param>
/// <param name="Problems">Unreadable audio files and plugins that could not play, in words.</param>
/// <param name="LatencyFrames">Each plugin node in the graph, by device key: frames its output lags.</param>
public sealed record AudioGraphRealization(AudioGraph Graph, ImmutableArray<string> Problems, ImmutableDictionary<Guid, int> LatencyFrames);

/// <summary>
/// Turns <see cref="AudioGraphDescription"/>s into render graphs (ADR 0044), keeping state between them: a clip node
/// whose files did not change keeps its streams (only gain and fades are updated), a plugin node keeps its note
/// tracking, a strip keeps its meter and gain, and the compensation delay lines keep their audio. This is the half of
/// building a graph that needs the objects that render: in the engine process it runs there; in a single process,
/// beside the describing half.
/// </summary>
/// <remarks>
/// Control thread only (it opens files). It owns the clip nodes it opens: a node it replaces or lets go is closed at the
/// next realization (by then the graph that replaced it is the one playing), and <see cref="Dispose"/> closes the rest.
/// </remarks>
public sealed class AudioGraphRealizer : IDisposable
{
    private readonly int _sampleRate;
    private readonly int _blockFrames;
    private readonly Func<DescribedNode, IPluginProcessor?> _instances;
    private readonly Func<DescribedNode, EventNode?>? _eventNodes;
    private Dictionary<Guid, (DescribedEventDevice Description, EventNode Node)> _events = [];
    private readonly List<EventNodeStateHandoff> _stateHandoffs = [];
    private Dictionary<Guid, EventNode> _liveInputs = [];
    private WireBook _wires = WireBook.Empty;
    private ConcurrentDictionary<Guid, MixerStripState> _strips = new();
    private readonly ConcurrentDictionary<Guid, AudioMeter> _junctions = new();
    private readonly Lock _watchGate = new();
    private readonly Lock _mixerMeterSettingsGate = new();
    private ImmutableHashSet<Guid> _watched = [];
    private MixerMeterSettings _mixerMeterSettings = MixerMeterSettings.Default;
    private Dictionary<Guid, PluginNode> _plugins = [];
    private Dictionary<Guid, PluginSchedule> _schedules = [];
    private Dictionary<Guid, GainNode> _gains = [];
    private Dictionary<Guid, ClipEntry> _clips = [];
    private readonly List<ClipPlayerNode> _retired = [];
    private LatencyCompensation _compensation = new();

    /// <param name="sampleRate">The engine's rate.</param>
    /// <param name="blockFrames">The engine's block size.</param>
    /// <param name="instances">
    /// What plays a described plugin node, if anything: the running instance of its device in a single process, or in the
    /// engine an <see cref="AttachedPluginInstance"/> attached to the exchange the description names. The same object for
    /// the same instance from one graph to the next, so the node keeps its note tracking.
    /// </param>
    /// <param name="eventNodes">
    /// What runs a described event-only node (<see cref="DescribedNodeKind.EventDevice"/>, ADR 0057), or null where the
    /// host runs none (such a node then passes nothing on).
    /// </param>
    public AudioGraphRealizer(int sampleRate, int blockFrames, Func<DescribedNode, IPluginProcessor?> instances, Func<DescribedNode, EventNode?>? eventNodes = null)
    {
        _sampleRate = sampleRate;
        _blockFrames = blockFrames;
        _instances = instances ?? throw new ArgumentNullException(nameof(instances));
        _eventNodes = eventNodes;
        Master = new MixerStripState();
        Master.Meter.Prepare(sampleRate);
    }

    public MixerStripState Master { get; }

    internal bool StateHandoffsReady
    {
        get
        {
            for (var i = _stateHandoffs.Count - 1; i >= 0; i--)
            {
                if (_stateHandoffs[i].IsDrained)
                {
                    _stateHandoffs.RemoveAt(i);
                }
                else
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>A plugin in the graph reported a new latency (any thread); realize the graph again to compensate for it.</summary>
    public event EventHandler? LatencyChanged;

    /// <summary>The meter and gain state of a strip, once a graph has included it. Any thread.</summary>
    public MixerStripState? StripOf(Guid key) => Volatile.Read(ref _strips).GetValueOrDefault(key);

    /// <summary>
    /// Applies mixer meter settings to the Master and every current strip. The settings are retained for future strips.
    /// Control thread only; no rendering thread takes this lock.
    /// </summary>
    public void SetMixerMeterSettings(MixerMeterSettings settings)
    {
        settings.Validate();
        lock (_mixerMeterSettingsGate)
        {
            _mixerMeterSettings = settings;
            Master.Meter.Settings = settings;
            foreach (var state in Volatile.Read(ref _strips).Values)
            {
                state.Meter.Settings = settings;
            }
        }
    }

    /// <summary>Every strip state kept, by its channel's key. Any thread (meters are read while graphs change).</summary>
    public IEnumerable<KeyValuePair<Guid, MixerStripState>> Strips => Volatile.Read(ref _strips);

    /// <summary>A chain junction's meter (by its <see cref="DescribedMeterPoint.Key"/>), once a graph has described it. Any thread.</summary>
    public AudioMeter? JunctionMeterOf(Guid key) => _junctions.GetValueOrDefault(key);

    /// <summary>The meters of the watched junctions in the last graph realized, by key. Any thread.</summary>
    public IEnumerable<KeyValuePair<Guid, AudioMeter>> WatchedJunctions => _junctions.Where(j => j.Value.IsWatched);

    /// <summary>
    /// The junctions to measure (a Device View's chain), replacing the previous set; every other junction costs nothing.
    /// Takes effect at once, and holds for junctions that later graphs add. Any thread.
    /// </summary>
    public void Watch(IEnumerable<Guid> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        lock (_watchGate)
        {
            _watched = [.. keys];
            foreach (var (key, meter) in _junctions)
            {
                meter.IsWatched = _watched.Contains(key);
            }
        }
    }

    /// <summary>Every plugin node kept, by device key. Any thread.</summary>
    public ImmutableDictionary<Guid, PluginNode> PluginNodes { get; private set; } = ImmutableDictionary<Guid, PluginNode>.Empty;

    /// <summary>Builds the graph <paramref name="description"/> describes, reusing what it can. Control thread.</summary>
    public AudioGraphRealization Realize(AudioGraphDescription description) => Realize(description, null);

    /// <summary>Prepares a graph without writing settings into retained render nodes.</summary>
    public PreparedGraph PrepareGraph(AudioGraphDescription description, Func<DescribedNode, (int Latency, Action? Activate, Func<bool>? CanDrive)>? configure = null)
    {
        var basis = _plugins;
        var prepared = new Preparation(new(basis), new(_schedules), new(_gains), new(_clips), new(_strips), _compensation.Fork(), configure)
        {
            Events = new(_events),
            LiveInputs = new(_liveInputs),
            Wires = _wires,
        };
        AudioGraphRealization realization;
        try
        {
            realization = Realize(description, prepared);
        }
        catch
        {
            DisposeOpened();
            throw;
        }

        var nodes = prepared.Nodes.ToImmutableDictionary();
        return new PreparedGraph(realization, nodes, prepared.Retired, () =>
        {
            if (!ReferenceEquals(basis, _plugins))
            {
                throw new InvalidOperationException("The graph catalog was superseded.");
            }

            foreach (var handoff in prepared.Handoffs)
            {
                handoff.Publish();
            }

            _ = StateHandoffsReady;
            _stateHandoffs.AddRange(prepared.Handoffs);
            _plugins = prepared.Nodes;
            _schedules = prepared.Schedules;
            _gains = prepared.Gains;
            _clips = prepared.Clips;
            Volatile.Write(ref _strips, prepared.Strips);
            _compensation = prepared.Compensation;
            _events = prepared.Events;
            _liveInputs = prepared.LiveInputs;
            _wires = prepared.Wires;
            PluginNodes = nodes;
        }, () =>
        {
            foreach (var handoff in prepared.Handoffs)
            {
                handoff.Cancel();
            }

            DisposeOpened();
        })
        {
            ArmStateHandoffs = readers =>
            {
                foreach (var handoff in prepared.Handoffs)
                {
                    handoff.Arm(readers);
                }
            },
        };

        void DisposeOpened()
        {
            foreach (var node in prepared.Opened)
            {
                node.Dispose();
            }
        }
    }

    public sealed record PreparedGraph(
        AudioGraphRealization Realization,
        ImmutableDictionary<Guid, PluginNode> PluginNodes,
        IReadOnlyList<ClipPlayerNode> RetiredClips,
        Action Commit,
        Action Abort)
    {
        internal Action<AudioEngine.RenderFence> ArmStateHandoffs { get; init; } = static _ => { };
    }

    private sealed record ClipEntry(ImmutableArray<AudioClipRegion> Regions, ClipPlayerNode Node, IReadOnlyList<string> Problems);

    private sealed record Preparation(
        Dictionary<Guid, PluginNode> Nodes,
        Dictionary<Guid, PluginSchedule> Schedules,
        Dictionary<Guid, GainNode> Gains,
        Dictionary<Guid, ClipEntry> Clips,
        ConcurrentDictionary<Guid, MixerStripState> Strips,
        LatencyCompensation Compensation,
        Func<DescribedNode, (int Latency, Action? Activate, Func<bool>? CanDrive)>? Configure)
    {
        public List<ClipPlayerNode> Opened { get; } = [];
        public List<ClipPlayerNode> Retired { get; } = [];
        public List<EventNodeStateHandoff> Handoffs { get; } = [];
        public Dictionary<Guid, (DescribedEventDevice Description, EventNode Node)> Events { get; init; } = [];
        public Dictionary<Guid, EventNode> LiveInputs { get; init; } = [];
        public WireBook Wires { get; set; } = WireBook.Empty;
    }

    // The event wires of the last graph (by their two node objects) and the wires that went but may still hold notes at
    // their consumer. Immutable: a preparation makes a new book that its commit publishes.
    private sealed record WireBook(Dictionary<(AudioNode From, AudioNode To), EventWire> Active, EventWire[] Retired)
    {
        public static WireBook Empty { get; } = new(new(), []);
    }

    private AudioGraphRealization Realize(AudioGraphDescription description, Preparation? preparation)
    {
        ArgumentNullException.ThrowIfNull(description);
        foreach (var node in _retired)
        {
            node.Dispose();
        }

        _retired.Clear();
        var problems = ImmutableArray.CreateBuilder<string>();
        var latency = ImmutableDictionary.CreateBuilder<Guid, int>();
        var builder = new AudioGraphBuilder();
        var strips = preparation?.Strips ?? _strips;
        foreach (var strip in description.Strips)
        {
            MixerStripState state;
            lock (_mixerMeterSettingsGate)
            {
                state = strips.GetOrAdd(strip.Key, _ => new MixerStripState());
                state.Meter.Settings = _mixerMeterSettings;
            }

            state.Meter.Prepare(_sampleRate);
            builder.AddStrip(state, strip.Settings, strip.GainAutomation, strip.PanAutomation);
        }

        var described = new HashSet<Guid>(description.Strips.Select(s => s.Key));
        foreach (var gone in strips.Keys.Where(key => !described.Contains(key)).ToList())
        {
            strips.TryRemove(gone, out _);
        }

        // Builder node indices are the description's AddNode steps in order; nodes[i] is the description's node i.
        var indices = new int[description.Nodes.Length];
        var nodes = new AudioNode[description.Nodes.Length];
        var byIndex = new Dictionary<int, AudioNode>();
        var wired = new List<(int From, int To)>();
        foreach (var step in description.Steps)
        {
            switch (step.Kind)
            {
                case DescribedStepKind.AddNode:
                    var added = NodeFor(description.Nodes[step.A], problems, latency, preparation);
                    nodes[step.A] = added;
                    indices[step.A] = builder.AddNode(added);
                    if (preparation is not null && added is GainNode)
                    {
                        builder.ConfigureGain(indices[step.A], description.Nodes[step.A].Gain);
                    }
                    else if (preparation is not null && added is ClipPlayerNode clip)
                    {
                        builder.ConfigureClip(indices[step.A], clip.PrepareEnvelopes(description.Nodes[step.A].Regions));
                    }

                    byIndex[indices[step.A]] = added;
                    break;
                case DescribedStepKind.Connect:
                    builder.Connect(indices[step.A], indices[step.B]);
                    break;
                case DescribedStepKind.ConnectSidechain:
                    builder.ConnectSidechain(indices[step.A], indices[step.B]);
                    break;
                case DescribedStepKind.ConnectEvents:
                    builder.ConnectEvents(indices[step.A], indices[step.B], (int)step.Level);
                    break;
                case DescribedStepKind.WireEvents:
                    // A consumer that stopped before it could be realized takes nothing.
                    if (nodes[step.B] is PluginNode or EventNode)
                    {
                        wired.Add((step.A, step.B));
                    }

                    break;
                case DescribedStepKind.Monitor:
                    builder.Monitor(indices[step.A]);
                    break;
                case DescribedStepKind.ConnectToStrip:
                    builder.ConnectToStrip(indices[step.A], step.B);
                    break;
                case DescribedStepKind.ConnectToMaster:
                    builder.ConnectToMaster(indices[step.A]);
                    break;
                case DescribedStepKind.RouteStrip:
                    builder.RouteStrip(step.A, step.B);
                    break;
                case DescribedStepKind.RouteStripToNode:
                    builder.RouteStripToNode(step.A, step.B);
                    break;
                case DescribedStepKind.RouteStripToMaster:
                    builder.RouteStripToMaster(step.A);
                    break;
                case DescribedStepKind.UnrouteStrip:
                    builder.UnrouteStrip(step.A);
                    break;
                case DescribedStepKind.SendStrip:
                    builder.SendStrip(step.A, step.B, step.Level, step.PreFader);
                    break;
                case DescribedStepKind.SendStripToNode:
                    builder.SendStripToNode(step.A, step.B, step.Level, step.PreFader);
                    break;
                default:
                    throw new ArgumentException($"Unknown step {step.Kind}.", nameof(description));
            }
        }

        WireEvents(builder, nodes, indices, wired, problems, preparation);

        var gains = description.Nodes.Where(n => n.Kind == DescribedNodeKind.Gain).Select(n => n.Key).ToHashSet();
        var gainNodes = preparation?.Gains ?? _gains;
        foreach (var gone in gainNodes.Keys.Where(key => !gains.Contains(key)).ToList())
        {
            gainNodes.Remove(gone);
        }

        lock (_watchGate)
        {
            var points = description.MeterPoints.IsDefault ? [] : description.MeterPoints;
            foreach (var point in points)
            {
                var meter = _junctions.GetOrAdd(point.Key, _ => new AudioMeter());
                meter.IsWatched = _watched.Contains(point.Key);
                builder.AddMeterPoint(meter, point.Nodes.Select(n => indices[n]), point.IncludesMasterBus);
            }

            var kept = points.Select(p => p.Key).ToHashSet();
            foreach (var gone in _junctions.Keys.Where(key => !kept.Contains(key)).ToList())
            {
                _junctions.TryRemove(gone, out _);
            }
        }

        LetGo(description.Retained, preparation);
        var events = preparation?.Events ?? _events;
        var describedEvents = description.Nodes.Where(n => n.Kind == DescribedNodeKind.EventDevice).Select(n => n.Key).ToHashSet();
        foreach (var gone in events.Keys.Where(key => !describedEvents.Contains(key)).ToList())
        {
            events.Remove(gone);
        }

        var liveInputs = preparation?.LiveInputs ?? _liveInputs;
        var describedLiveInputs = description.Nodes.Where(n => n.Kind == DescribedNodeKind.LiveInput).Select(n => n.Key).ToHashSet();
        foreach (var gone in liveInputs.Keys.Where(key => !describedLiveInputs.Contains(key)).ToList())
        {
            liveInputs.Remove(gone);
        }

        // An in-process source route that would close a loop is refused (ADR 0056): its events would arrive a block late.
        var looping = new Dictionary<PluginNode, List<PluginNode>>();
        foreach (var (from, to) in builder.LoopingEventEdges())
        {
            if (byIndex.GetValueOrDefault(from) is PluginNode source && byIndex.GetValueOrDefault(to) is PluginNode target)
            {
                if (!looping.TryGetValue(target, out var sources))
                {
                    looping[target] = sources = [];
                }

                sources.Add(source);
                problems.Add($"{source.Name}'s events cannot reach {target.Name}: {target.Name}'s audio already reaches {source.Name}, so the route would close a loop. Nothing is sent on it.");
            }
        }

        if (preparation is null)
        {
            foreach (var plugin in _plugins.Values)
            {
                plugin.LoopingSources = looping.TryGetValue(plugin, out var sources) ? [.. sources] : [];
            }

            PluginNodes = _plugins.ToImmutableDictionary();
        }
        else
        {
            for (var i = 0; i < nodes.Length; i++)
            {
                if (nodes[i] is PluginNode plugin)
                {
                    var describedNode = description.Nodes[i];
                    var (frames, activate, canDrive) = preparation.Configure?.Invoke(describedNode) ?? (plugin.LatencyFrames, null, null);
                    latency[describedNode.Key] = frames;
                    builder.ConfigurePlugin(indices[i], new PluginNode.BlockConfiguration(
                        preparation.Schedules[describedNode.Key],
                        looping.TryGetValue(plugin, out var sources) ? [.. sources] : [],
                        frames,
                        activate,
                        canDrive));
                }
            }
        }

        var graph = builder.Build(
            _blockFrames,
            Master,
            description.MasterGainDecibels,
            preparation?.Compensation ?? _compensation,
            description.MasterPan,
            description.MasterMuted,
            description.MasterGainAutomation,
            description.MasterPanAutomation);
        return new AudioGraphRealization(graph, problems.Distinct().ToImmutableArray(), latency.ToImmutable());
    }

    /// <summary>Closes the files of every clip node this object opened. Call once no engine renders its graphs.</summary>
    public void Dispose()
    {
        foreach (var node in _retired.Concat(_clips.Values.Select(c => c.Node)))
        {
            node.Dispose();
        }

        _retired.Clear();
        _clips.Clear();
        foreach (var plugin in _plugins.Values)
        {
            plugin.Processor.Changed -= OnPluginChanged;
        }

        _plugins.Clear();
    }

    private AudioNode NodeFor(DescribedNode described, ImmutableArray<string>.Builder problems, ImmutableDictionary<Guid, int>.Builder latency, Preparation? preparation) =>
        described.Kind switch
        {
            DescribedNodeKind.Clips => ClipsFor(described, problems, preparation),
            DescribedNodeKind.Plugin => PluginFor(described, problems, latency, preparation),
            DescribedNodeKind.Gain => GainFor(described, preparation),
            DescribedNodeKind.EventDevice => EventNodeFor(described, problems, preparation),
            DescribedNodeKind.LiveInput => LiveInputFor(described, problems, preparation),
            _ => throw new ArgumentException($"Unknown node kind {described.Kind}.", nameof(described)),
        };

    private EventNode LiveInputFor(DescribedNode described, ImmutableArray<string>.Builder problems, Preparation? preparation)
    {
        var liveInputs = preparation?.LiveInputs ?? _liveInputs;
        if (liveInputs.TryGetValue(described.Key, out var kept))
        {
            return kept;
        }

        if (_eventNodes?.Invoke(described) is not { } node)
        {
            problems.Add($"{described.Name} cannot run here, so nothing passes it.");
            node = new SilentEventNode(described.Name);
        }

        liveInputs[described.Key] = node;
        return node;
    }

    // The event wires of this graph (ADR 0057). A wire keeps its delivery state while both its node objects stay; a wire
    // that went, or that would close a loop, is handed to its consumer to release what it still holds, for as long as it
    // holds anything. A wire whose consumer left the graph is released by that consumer's own retirement.
    private void WireEvents(AudioGraphBuilder builder, AudioNode[] nodes, int[] indices, List<(int From, int To)> wired,
        ImmutableArray<string>.Builder problems, Preparation? preparation)
    {
        var book = preparation?.Wires ?? _wires;
        var active = new Dictionary<(AudioNode From, AudioNode To), EventWire>();
        foreach (var (from, to) in wired)
        {
            var key = (nodes[from], nodes[to]);
            if (!active.ContainsKey(key))
            {
                var wire = book.Active.GetValueOrDefault(key) ?? new EventWire(nodes[from], nodes[to]);
                active.Add(key, wire);
                builder.WireEvents(indices[from], indices[to], wire);
            }
        }

        foreach (var (from, to) in builder.LoopingEventWires())
        {
            var source = nodes[Array.IndexOf(indices, from)];
            var consumer = nodes[Array.IndexOf(indices, to)];
            active.Remove((source, consumer));
            problems.Add($"{source.Name}'s events cannot reach {consumer.Name}: {consumer.Name}'s output already reaches {source.Name}, so the wire would close a loop. Nothing is sent on it.");
        }

        var present = new Dictionary<AudioNode, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < nodes.Length; i++)
        {
            present.TryAdd(nodes[i], indices[i]);
        }

        var retired = new List<EventWire>();
        foreach (var wire in book.Active.Values.Where(w => !active.ContainsValue(w)).Concat(book.Retired.Where(w => !w.IsQuiet)))
        {
            if (present.ContainsKey(wire.Consumer) && !retired.Contains(wire))
            {
                retired.Add(wire);
            }
        }

        foreach (var group in retired.GroupBy(w => w.Consumer))
        {
            builder.RetireWires(present[group.Key], [.. group]);
        }

        var next = new WireBook(active, [.. retired]);
        if (preparation is not null)
        {
            PrepareEventHandoffs(preparation, book, active);
        }

        if (preparation is null)
        {
            _wires = next;
        }
        else
        {
            preparation.Wires = next;
        }
    }

    private void PrepareEventHandoffs(Preparation preparation, WireBook previous,
        Dictionary<(AudioNode From, AudioNode To), EventWire> current)
    {
        foreach (var (key, old) in _events)
        {
            if (!preparation.Events.TryGetValue(key, out var next)
                || ReferenceEquals(old.Node, next.Node)
                || old.Node is not IEventNodeStateTransfer transfer
                || !transfer.CanTransferStateTo(next.Node))
            {
                continue;
            }

            var oldWires = new List<EventWire>();
            var newWires = new List<EventWire>();
            foreach (var oldWire in previous.Active.Values)
            {
                var from = ReferenceEquals(oldWire.Source, old.Node) ? next.Node : oldWire.Source;
                var to = ReferenceEquals(oldWire.Consumer, old.Node) ? next.Node : oldWire.Consumer;
                if ((ReferenceEquals(oldWire.Source, old.Node) || ReferenceEquals(oldWire.Consumer, old.Node))
                    && current.TryGetValue((from, to), out var newWire))
                {
                    oldWires.Add(oldWire);
                    newWires.Add(newWire);
                }
            }

            if (oldWires.Count == 0)
            {
                continue;
            }

            var handoff = new EventNodeStateHandoff(old.Node, next.Node, [.. oldWires], [.. newWires]);
            next.Node.SetHandoff(handoff);
            preparation.Handoffs.Add(handoff);
        }
    }

    private EventNode EventNodeFor(DescribedNode described, ImmutableArray<string>.Builder problems, Preparation? preparation)
    {
        var events = preparation?.Events ?? _events;
        var description = described.Events!;
        if (events.TryGetValue(described.Key, out var kept) && kept.Description.IsSameAs(description))
        {
            return kept.Node;
        }

        if (_eventNodes?.Invoke(described) is not { } node)
        {
            problems.Add($"{described.Name} cannot run here, so nothing passes it.");
            node = new SilentEventNode(described.Name);
        }

        events[described.Key] = (description, node);
        return node;
    }

    private GainNode GainFor(DescribedNode described, Preparation? preparation)
    {
        var gains = preparation?.Gains ?? _gains;
        if (gains.TryGetValue(described.Key, out var node))
        {
            if (preparation is null)
            {
                node.Gain = described.Gain;
            }

            return node;
        }

        return gains[described.Key] = new GainNode(described.Name, described.Gain);
    }

    private ClipPlayerNode ClipsFor(DescribedNode described, ImmutableArray<string>.Builder problems, Preparation? preparation)
    {
        var regions = described.Regions;

        // Only the gain or fades changed: the node keeps its streams. Anything else (or a node closed elsewhere) opens
        // the clips again.
        var clips = preparation?.Clips ?? _clips;
        if (clips.TryGetValue(described.Key, out var entry) && !entry.Node.IsClosed &&
            entry.Regions.Length == regions.Length && entry.Regions.Zip(regions).All(p => p.First.SameStream(p.Second)))
        {
            if (!entry.Regions.SequenceEqual(regions))
            {
                if (preparation is null)
                {
                    entry.Node.UpdateEnvelopes(regions);
                }

                clips[described.Key] = entry with { Regions = regions };
            }
        }
        else
        {
            if (clips.TryGetValue(described.Key, out var replaced))
            {
                (preparation?.Retired ?? _retired).Add(replaced.Node);
            }

            var node = ClipPlayerNode.Open(described.Name, regions, _sampleRate, _blockFrames, out var opened);
            preparation?.Opened.Add(node);
            entry = new ClipEntry(regions, node, opened);
            clips[described.Key] = entry;
        }

        foreach (var problem in entry.Problems)
        {
            problems.Add($"{described.Name}: {problem}");
        }

        return entry.Node;
    }

    private AudioNode PluginFor(DescribedNode described, ImmutableArray<string>.Builder problems, ImmutableDictionary<Guid, int>.Builder latency, Preparation? preparation)
    {
        // The describing side only describes a plugin node for a running instance at this rate and block size; one
        // that stopped since plays silence until the graph is described again.
        if (_instances(described) is not { } instance)
        {
            problems.Add($"{described.Name} stopped before its audio could be connected, so it is silent.");
            return new SilentNode();
        }

        var plugins = preparation?.Nodes ?? _plugins;
        if (!plugins.TryGetValue(described.Key, out var node) || !ReferenceEquals(node.Processor, instance))
        {
            if (preparation is null && plugins.TryGetValue(described.Key, out var replaced))
            {
                replaced.Processor.Changed -= OnPluginChanged;
            }

            node = new PluginNode(instance, described.Name, _blockFrames);
            if (preparation is null)
            {
                instance.Changed += OnPluginChanged;
            }

            plugins[described.Key] = node;
        }

        if (preparation is not null)
        {
            if (!preparation.Schedules.TryGetValue(described.Key, out var schedule) || !described.Schedule.HasSameContent(schedule))
            {
                preparation.Schedules[described.Key] = described.Schedule;
            }

            return node;
        }

        // The depth the description asks for (1 where its output is played in the same block, ADR 0056), before its latency.
        if (instance is PluginInstance hosted && described.Link is { } link)
        {
            hosted.RequestPipelineDepth(link.PipelineDepth);
        }

        // An unchanged schedule keeps its instance: replacing it would make the node look for notes to release.
        if (!described.Schedule.HasSameContent(node.Schedule))
        {
            node.Schedule = described.Schedule;
        }

        latency[described.Key] = node.LatencyFrames;
        return node;
    }

    private void LetGo(ImmutableHashSet<Guid> retained, Preparation? preparation)
    {
        var plugins = preparation?.Nodes ?? _plugins;
        foreach (var gone in plugins.Keys.Where(key => !retained.Contains(key)).ToList())
        {
            if (preparation is null)
            {
                plugins[gone].Processor.Changed -= OnPluginChanged;
            }
            else
            {
                preparation.Schedules.Remove(gone);
            }

            plugins.Remove(gone);
        }

        var clips = preparation?.Clips ?? _clips;
        foreach (var gone in clips.Keys.Where(key => !retained.Contains(key)).ToList())
        {
            (preparation?.Retired ?? _retired).Add(clips[gone].Node);
            clips.Remove(gone);
        }
    }

    private void OnPluginChanged(object? sender, NotificationKind kind)
    {
        if (kind == NotificationKind.LatencyChanged)
        {
            LatencyChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Stands in for an event-only node this host cannot run: it passes nothing on.</summary>
    private sealed class SilentEventNode(string name) : EventNode(name, 1)
    {
        protected override int Process(in AudioRenderContext context, ReadOnlySpan<Bluestone.Plugins.Protocol.Exchange.PluginEvent> input,
            Span<Bluestone.Plugins.Protocol.Exchange.PluginEvent> output) => 0;
    }

    /// <summary>Stands in for a plugin that stopped between describing and realizing the graph.</summary>
    private sealed class SilentNode : AudioNode
    {
        public override void Render(in AudioRenderContext context, StereoBuffer input, StereoBuffer output)
        {
        }
    }
}
