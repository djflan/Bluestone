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
    public AudioGraphRealizer(int sampleRate, int blockFrames, Func<DescribedNode, IPluginProcessor?> instances)
    {
        _sampleRate = sampleRate;
        _blockFrames = blockFrames;
        _instances = instances ?? throw new ArgumentNullException(nameof(instances));
        Master = new MixerStripState();
        Master.Meter.Prepare(sampleRate);
    }

    public MixerStripState Master { get; }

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

    /// <summary>
    /// How a plugin's output events reach a plugin node after it (ADR 0056): false (the default), in the same block, the
    /// source rendering first; true, one block later, compensated. Takes effect at the next realization. Control thread.
    /// </summary>
    public bool DelayEventsOneBlock { get; set; }

    /// <summary>Every plugin node kept, by device key. Any thread.</summary>
    public ImmutableDictionary<Guid, PluginNode> PluginNodes { get; private set; } = ImmutableDictionary<Guid, PluginNode>.Empty;

    /// <summary>Builds the graph <paramref name="description"/> describes, reusing what it can. Control thread.</summary>
    public AudioGraphRealization Realize(AudioGraphDescription description) => Realize(description, null);

    /// <summary>Prepares a graph without writing settings into retained render nodes.</summary>
    public PreparedGraph PrepareGraph(AudioGraphDescription description, Func<DescribedNode, (int Latency, Action? Activate)>? configure = null)
    {
        var basis = _plugins;
        var prepared = new Preparation(new(basis), new(_schedules), new(_gains), new(_clips), new(_strips), _compensation.Fork(), configure);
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

            _plugins = prepared.Nodes;
            _schedules = prepared.Schedules;
            _gains = prepared.Gains;
            _clips = prepared.Clips;
            Volatile.Write(ref _strips, prepared.Strips);
            _compensation = prepared.Compensation;
            PluginNodes = nodes;
        }, DisposeOpened);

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
        Action Abort);

    private sealed record ClipEntry(ImmutableArray<AudioClipRegion> Regions, ClipPlayerNode Node, IReadOnlyList<string> Problems);

    private sealed record Preparation(
        Dictionary<Guid, PluginNode> Nodes,
        Dictionary<Guid, PluginSchedule> Schedules,
        Dictionary<Guid, GainNode> Gains,
        Dictionary<Guid, ClipEntry> Clips,
        ConcurrentDictionary<Guid, MixerStripState> Strips,
        LatencyCompensation Compensation,
        Func<DescribedNode, (int Latency, Action? Activate)>? Configure)
    {
        public List<ClipPlayerNode> Opened { get; } = [];
        public List<ClipPlayerNode> Retired { get; } = [];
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
        var eventSources = new HashSet<PluginNode>();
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
                    builder.ConnectEvents(indices[step.A], indices[step.B], (int)step.Level + (DelayEventsOneBlock ? _blockFrames : 0));
                    if (nodes[step.A] is PluginNode source)
                    {
                        eventSources.Add(source);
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
        if (preparation is null)
        {
            foreach (var plugin in _plugins.Values)
            {
                plugin.EventOutput.DelayBlocks = DelayEventsOneBlock && eventSources.Contains(plugin) ? 1 : 0;
            }
        }

        // A source route that would close a loop is refused (ADR 0056): its events would arrive a block late.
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
                    var (frames, activate) = preparation.Configure?.Invoke(describedNode) ?? (plugin.LatencyFrames, null);
                    latency[describedNode.Key] = frames;
                    builder.ConfigurePlugin(indices[i], new PluginNode.BlockConfiguration(
                        preparation.Schedules[describedNode.Key],
                        looping.TryGetValue(plugin, out var sources) ? [.. sources] : [],
                        DelayEventsOneBlock && eventSources.Contains(plugin) ? 1 : 0,
                        frames,
                        activate));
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
            _ => throw new ArgumentException($"Unknown node kind {described.Kind}.", nameof(described)),
        };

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

    /// <summary>Stands in for a plugin that stopped between describing and realizing the graph.</summary>
    private sealed class SilentNode : AudioNode
    {
        public override void Render(in AudioRenderContext context, StereoBuffer input, StereoBuffer output)
        {
        }
    }
}
