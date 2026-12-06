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
    private readonly ConcurrentDictionary<Guid, MixerStripState> _strips = new();
    private readonly ConcurrentDictionary<Guid, AudioMeter> _junctions = new();
    private readonly Lock _watchGate = new();
    private readonly Lock _mixerMeterSettingsGate = new();
    private ImmutableHashSet<Guid> _watched = [];
    private MixerMeterSettings _mixerMeterSettings = MixerMeterSettings.Default;
    private readonly Dictionary<Guid, PluginNode> _plugins = [];
    private readonly Dictionary<Guid, GainNode> _gains = [];
    private readonly Dictionary<Guid, (ImmutableArray<AudioClipRegion> Regions, ClipPlayerNode Node, IReadOnlyList<string> Problems)> _clips = [];
    private readonly List<ClipPlayerNode> _retired = [];
    private readonly LatencyCompensation _compensation = new();
    private readonly HashSet<PluginNode> _eventSources = [];
    private readonly HashSet<PluginNode> _activePlugins = [];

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
    public MixerStripState? StripOf(Guid key) => _strips.GetValueOrDefault(key);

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
            foreach (var state in _strips.Values)
            {
                state.Meter.Settings = settings;
            }
        }
    }

    /// <summary>Every strip state kept, by its channel's key. Any thread (meters are read while graphs change).</summary>
    public IEnumerable<KeyValuePair<Guid, MixerStripState>> Strips => _strips;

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
    public AudioGraphRealization Realize(AudioGraphDescription description)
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
        foreach (var strip in description.Strips)
        {
            MixerStripState state;
            lock (_mixerMeterSettingsGate)
            {
                state = _strips.GetOrAdd(strip.Key, _ => new MixerStripState());
                state.Meter.Settings = _mixerMeterSettings;
            }

            state.Meter.Prepare(_sampleRate);
            builder.AddStrip(state, strip.Settings, strip.GainAutomation, strip.PanAutomation);
        }

        var described = new HashSet<Guid>(description.Strips.Select(s => s.Key));
        foreach (var gone in _strips.Keys.Where(key => !described.Contains(key)).ToList())
        {
            _strips.TryRemove(gone, out _);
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
                    var added = NodeFor(description.Nodes[step.A], problems, latency);
                    nodes[step.A] = added;
                    indices[step.A] = builder.AddNode(added);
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
        foreach (var gone in _gains.Keys.Where(key => !gains.Contains(key)).ToList())
        {
            _gains.Remove(gone);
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

        LetGo(description.Retained);
        foreach (var plugin in _plugins.Values)
        {
            plugin.EventOutput.DelayBlocks = DelayEventsOneBlock && eventSources.Contains(plugin) ? 1 : 0;
        }

        var activePlugins = nodes.OfType<PluginNode>().ToHashSet();
        foreach (var plugin in activePlugins)
        {
            if (!_activePlugins.Contains(plugin))
            {
                plugin.EventOutput.ClearNotesOnNextPublish();
            }
        }

        _activePlugins.Clear();
        _activePlugins.UnionWith(activePlugins);
        _eventSources.Clear();
        _eventSources.UnionWith(eventSources);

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

        foreach (var plugin in _plugins.Values)
        {
            plugin.LoopingSources = looping.TryGetValue(plugin, out var sources) ? [.. sources] : [];
        }

        PluginNodes = _plugins.ToImmutableDictionary();
        var graph = builder.Build(
            _blockFrames,
            Master,
            description.MasterGainDecibels,
            _compensation,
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
        _activePlugins.Clear();
        _eventSources.Clear();
        foreach (var plugin in _plugins.Values)
        {
            plugin.Processor.Changed -= OnPluginChanged;
        }

        _plugins.Clear();
    }

    private AudioNode NodeFor(DescribedNode described, ImmutableArray<string>.Builder problems, ImmutableDictionary<Guid, int>.Builder latency) =>
        described.Kind switch
        {
            DescribedNodeKind.Clips => ClipsFor(described, problems),
            DescribedNodeKind.Plugin => PluginFor(described, problems, latency),
            DescribedNodeKind.Gain => GainFor(described),
            _ => throw new ArgumentException($"Unknown node kind {described.Kind}.", nameof(described)),
        };

    private GainNode GainFor(DescribedNode described)
    {
        if (_gains.TryGetValue(described.Key, out var node))
        {
            node.Gain = described.Gain;
            return node;
        }

        return _gains[described.Key] = new GainNode(described.Name, described.Gain);
    }

    private ClipPlayerNode ClipsFor(DescribedNode described, ImmutableArray<string>.Builder problems)
    {
        var regions = described.Regions;

        // Only the gain or fades changed: the node keeps its streams. Anything else (or a node closed elsewhere) opens
        // the clips again.
        if (_clips.TryGetValue(described.Key, out var entry) && !entry.Node.IsClosed && entry.Regions.Length == regions.Length && entry.Regions.Zip(regions).All(p => p.First.SameStream(p.Second)))
        {
            if (!entry.Regions.SequenceEqual(regions))
            {
                entry.Node.UpdateEnvelopes(regions);
                _clips[described.Key] = entry with { Regions = regions };
            }
        }
        else
        {
            if (_clips.TryGetValue(described.Key, out var replaced))
            {
                _retired.Add(replaced.Node);
            }

            var node = ClipPlayerNode.Open(described.Name, regions, _sampleRate, _blockFrames, out var opened);
            entry = (regions, node, opened);
            _clips[described.Key] = entry;
        }

        foreach (var problem in entry.Problems)
        {
            problems.Add($"{described.Name}: {problem}");
        }

        return entry.Node;
    }

    private AudioNode PluginFor(DescribedNode described, ImmutableArray<string>.Builder problems, ImmutableDictionary<Guid, int>.Builder latency)
    {
        // The describing side only describes a plugin node for a running instance at this rate and block size; one
        // that stopped since plays silence until the graph is described again.
        if (_instances(described) is not { } instance)
        {
            problems.Add($"{described.Name} stopped before its audio could be connected, so it is silent.");
            return new SilentNode();
        }

        if (!_plugins.TryGetValue(described.Key, out var node) || !ReferenceEquals(node.Processor, instance))
        {
            if (_plugins.TryGetValue(described.Key, out var replaced))
            {
                replaced.Processor.Changed -= OnPluginChanged;
            }

            node = new PluginNode(instance, described.Name, _blockFrames);
            instance.Changed += OnPluginChanged;
            _plugins[described.Key] = node;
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

    private void LetGo(ImmutableHashSet<Guid> retained)
    {
        foreach (var gone in _plugins.Keys.Where(key => !retained.Contains(key)).ToList())
        {
            _plugins[gone].Processor.Changed -= OnPluginChanged;
            _plugins.Remove(gone);
        }

        foreach (var gone in _clips.Keys.Where(key => !retained.Contains(key)).ToList())
        {
            _retired.Add(_clips[gone].Node);
            _clips.Remove(gone);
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
