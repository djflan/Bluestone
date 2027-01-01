using System.Collections.Immutable;
using Bluestone.Audio.Clips;
using Bluestone.Audio.Plugins;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Audio;

/// <summary>What kind of node a <see cref="DescribedNode"/> is.</summary>
public enum DescribedNodeKind : byte
{
    /// <summary>A track's audio clips (<see cref="ClipPlayerNode"/>).</summary>
    Clips = 1,

    /// <summary>A running plugin instrument or effect (<see cref="PluginNode"/>).</summary>
    Plugin = 2,

    /// <summary>Its input at <see cref="DescribedNode.Gain"/> (<see cref="GainNode"/>): what an Audio Source brings in.</summary>
    Gain = 3,

    /// <summary>
    /// An event-only node the engine runs itself (<see cref="Plugins.EventNode"/>, ADR 0057): a built-in event device, a
    /// connection's channel mapping, or a silent stand-in for a plugin effect that cannot run (<see cref="DescribedNode.Events"/>).
    /// </summary>
    EventDevice = 4,

    /// <summary>A track's live MIDI input, which enters the graph through its prepared ingress mailbox.</summary>
    LiveInput = 5,
}

/// <summary>
/// A node by what it plays, not by the object that plays it: <see cref="Key"/> (a track's or a device's id) lets the
/// realizer keep the same node, with its streams, notes, and meters, from one graph to the next.
/// </summary>
/// <param name="Kind">Clips or a plugin.</param>
/// <param name="Key">The track (clips) or device (plugin) the node belongs to.</param>
/// <param name="Name">For messages: the track's or device's name.</param>
public sealed record DescribedNode(DescribedNodeKind Kind, Guid Key, string Name)
{
    /// <summary>The clips to play (<see cref="DescribedNodeKind.Clips"/>).</summary>
    public ImmutableArray<AudioClipRegion> Regions { get; init; } = [];

    /// <summary>What the plugin receives over the song (<see cref="DescribedNodeKind.Plugin"/>).</summary>
    public PluginSchedule Schedule { get; init; } = PluginSchedule.Empty;

    /// <summary>How another process reaches the plugin's instance (<see cref="DescribedNodeKind.Plugin"/>); null when not described.</summary>
    public DescribedPluginLink? Link { get; init; }

    /// <summary>The linear gain (<see cref="DescribedNodeKind.Gain"/>).</summary>
    public float Gain { get; init; } = 1;

    /// <summary>What an event-only node does (<see cref="DescribedNodeKind.EventDevice"/>); null otherwise.</summary>
    public DescribedEventDevice? Events { get; init; }
}

/// <summary>
/// An event-only node's processing (ADR 0057). With <see cref="Map"/> (16 entries, one per input channel: the output
/// channel, or -1 to drop it) the node is a connection's channel mapping, or with <see cref="Handles"/> a silent stand-in
/// that puts out nothing of the classes it handles. Otherwise it runs the built-in device <see cref="Definition"/> with
/// <see cref="Parameters"/>, at <see cref="Ppqn"/> ticks per quarter note.
/// </summary>
/// <param name="Definition">The built-in device's definition id, or empty for a mapping or a stand-in.</param>
/// <param name="Handles">Event classes (Domain's <c>EventClass</c> bits) a silent stand-in handles; 0 otherwise.</param>
/// <param name="Ppqn">Ticks per quarter note of the device's timing.</param>
public sealed record DescribedEventDevice(string Definition, int Handles, int Ppqn)
{
    /// <summary>The device's stored parameter values, by parameter id.</summary>
    public ImmutableArray<DescribedParameterValue> Parameters { get; init; } = [];

    /// <summary>A channel mapping: 16 output channels (or -1), or empty.</summary>
    public ImmutableArray<int> Map { get; init; } = [];

    /// <summary>Same processing, so a realized node can be kept.</summary>
    public bool IsSameAs(DescribedEventDevice? other) =>
        other is not null && Definition == other.Definition && Handles == other.Handles && Ppqn == other.Ppqn
        && Parameters.SequenceEqual(other.Parameters) && Map.SequenceEqual(other.Map);
}

/// <summary>A device parameter's stored value.</summary>
public readonly record struct DescribedParameterValue(uint Id, uint Value);

/// <summary>
/// A plugin node's instance as the engine process reaches it (ADR 0044): the shape of its block exchange, the host's
/// pipeline settings, the latency Bluestone knows for it, and the exchange of the worker running it now (null while it is
/// not running: the output then follows the failure policy). A restarted worker has a new exchange; the engine attaches
/// to it when it realizes the next graph.
/// </summary>
public sealed record DescribedPluginLink(ExchangeOptions Shape, int PipelineDepth, TimeSpan CollectWait, bool BypassOnFailure, int LatencyFrames, PluginDataPlane? DataPlane);

/// <summary>A sample-timed automation value; points at a frame interpolate only when <see cref="Linear"/> is true.</summary>
public readonly record struct DescribedAutomationPoint(long Frame, double Value, bool Linear);

/// <summary>A mixer strip by its channel's id, with its fader, pan, mute, solo, and automation.</summary>
public sealed record DescribedStrip(Guid Key, MixerStripSettings Settings)
{
    public ImmutableArray<DescribedAutomationPoint> GainAutomation { get; init; } = [];

    public ImmutableArray<DescribedAutomationPoint> PanAutomation { get; init; } = [];
}

/// <summary>
/// A chain junction's meter (ADR 0037): the sum of the described nodes <see cref="Nodes"/> (indices into
/// <see cref="AudioGraphDescription.Nodes"/>), measured while the junction is watched. <see cref="Key"/> names the junction:
/// the device it follows, or the chain for its input.
/// </summary>
public sealed record DescribedMeterPoint(Guid Key, ImmutableArray<int> Nodes)
{
    /// <summary>
    /// Also measures the Master bus as it is summed, before the click and the Master fader: what an empty Master receives,
    /// with every path already compensated as the Master hears it.
    /// </summary>
    public bool IncludesMasterBus { get; init; }
}

/// <summary>One call made while describing a graph, replayed in order by the realizer (see <see cref="AudioGraphDescription"/>).</summary>
public readonly record struct DescribedStep(DescribedStepKind Kind, int A, int B = 0, double Level = 0, bool PreFader = false);

public enum DescribedStepKind : byte
{
    /// <summary>Node <c>A</c> (an index into <see cref="AudioGraphDescription.Nodes"/>) is added.</summary>
    AddNode = 1,

    /// <summary>Node <c>A</c> feeds node <c>B</c>.</summary>
    Connect = 2,

    /// <summary>Node <c>A</c> is monitored live (<see cref="AudioGraphBuilder.Monitor"/>).</summary>
    Monitor = 3,

    /// <summary>Node <c>A</c> feeds strip <c>B</c>.</summary>
    ConnectToStrip = 4,

    /// <summary>Node <c>A</c> feeds the master.</summary>
    ConnectToMaster = 5,

    /// <summary>Strip <c>A</c> goes to strip <c>B</c> instead of the master.</summary>
    RouteStrip = 6,

    /// <summary>Strip <c>A</c> sends to strip <c>B</c> at <c>Level</c> dB, before or after its fader.</summary>
    SendStrip = 7,

    /// <summary>Node <c>A</c> feeds node <c>B</c>'s sidechain (<see cref="AudioGraphBuilder.ConnectSidechain"/>).</summary>
    ConnectSidechain = 8,

    /// <summary>Strip <c>A</c> feeds node <c>B</c>'s input after its fader.</summary>
    RouteStripToNode = 9,

    /// <summary>Strip <c>A</c> sends to node <c>B</c>'s input at <c>Level</c> dB.</summary>
    SendStripToNode = 10,

    /// <summary>Strip <c>A</c> feeds the Master bus.</summary>
    RouteStripToMaster = 11,

    /// <summary>Strip <c>A</c> has no ordinary output route.</summary>
    UnrouteStrip = 12,

    /// <summary>
    /// Node <c>A</c> renders before node <c>B</c> and its latency (plus <c>Level</c> frames) is compensated at <c>B</c>
    /// (<see cref="AudioGraphBuilder.ConnectEvents"/>): an order dependency only, for the in-process host, whose live
    /// routes deliver the events.
    /// </summary>
    ConnectEvents = 13,

    /// <summary>An event wire: node <c>A</c>'s output events reach node <c>B</c>'s input in the same block (<see cref="AudioGraphBuilder.WireEvents(int, int)"/>).</summary>
    WireEvents = 14,
}

/// <summary>
/// A render graph as plain data (ADR 0044): which nodes, strips, and connections, but none of the objects that render
/// them. The UI process describes the project's graph; the engine realizes it with <see cref="AudioGraphRealizer"/>,
/// which creates or reuses the nodes and strip states and builds the <see cref="AudioGraph"/>. The steps are the
/// builder calls in the order they were made, so the realized graph is exactly the one an
/// <see cref="AudioGraphBuilder"/> given the same calls would build.
/// </summary>
/// <param name="Nodes">Every node the steps add, by index.</param>
/// <param name="Strips">The mixer strips, in the order they are added.</param>
/// <param name="Steps">The calls, in order.</param>
/// <param name="MasterGainDecibels">The master fader.</param>
/// <param name="Retained">
/// Tracks and devices whose nodes are kept even when this graph does not play them (a muted track's clips stay open,
/// so unmuting does not reopen its files). Nodes of anything else are let go.
/// </param>
public sealed record AudioGraphDescription(
    ImmutableArray<DescribedNode> Nodes,
    ImmutableArray<DescribedStrip> Strips,
    ImmutableArray<DescribedStep> Steps,
    double MasterGainDecibels,
    ImmutableHashSet<Guid> Retained)
{
    public static AudioGraphDescription Empty { get; } = new([], [], [], 0, []);

    /// <summary>The Master strip's pan.</summary>
    public double MasterPan { get; init; }

    /// <summary>Whether the Master strip is muted.</summary>
    public bool MasterMuted { get; init; }

    /// <summary>The Master fader's sample-timed automation.</summary>
    public ImmutableArray<DescribedAutomationPoint> MasterGainAutomation { get; init; } = [];

    /// <summary>The Master pan's sample-timed automation.</summary>
    public ImmutableArray<DescribedAutomationPoint> MasterPanAutomation { get; init; } = [];

    /// <summary>The chain junctions that can be metered, at most one per key.</summary>
    public ImmutableArray<DescribedMeterPoint> MeterPoints { get; init; } = [];
}

/// <summary>
/// Records an <see cref="AudioGraphDescription"/> with the same calls as <see cref="AudioGraphBuilder"/>, checking the
/// same things (indices in range, no strip sending twice or to itself) at the same time, so a description that was
/// recorded realizes without errors.
/// </summary>
public sealed class AudioGraphDescriptionBuilder
{
    private readonly List<DescribedNode> _nodes = [];
    private readonly List<DescribedStrip> _strips = [];
    private readonly List<DescribedStep> _steps = [];
    private readonly HashSet<(int Strip, int Destination)> _sends = [];
    private readonly HashSet<(int Strip, int Node)> _nodeSends = [];
    private readonly HashSet<int> _stripOutputs = [];
    private readonly List<DescribedMeterPoint> _meterPoints = [];
    private readonly HashSet<Guid> _meterKeys = [];

    /// <returns>The node's index.</returns>
    public int AddNode(DescribedNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if ((node.Kind == DescribedNodeKind.EventDevice) != (node.Events is not null)
            || (node.Events is { Map.IsDefaultOrEmpty: false } events && (events.Map.Length != 16 || events.Map.Any(c => c is < -1 or > 15)))
            || node.Events is { Ppqn: <= 0 or > short.MaxValue }
            || (node.Events is { } device && (device.Definition.Length > 0 ? 1 : 0) + (device.Handles != 0 ? 1 : 0) + (device.Map.IsDefaultOrEmpty ? 0 : 1) != 1))
        {
            throw new ArgumentException("An event device node has a valid processing description, and only it does.", nameof(node));
        }

        _nodes.Add(node);
        _steps.Add(new(DescribedStepKind.AddNode, _nodes.Count - 1));
        return _nodes.Count - 1;
    }

    /// <summary>The key of the node at <paramref name="index"/>, which stays the same between descriptions of the same thing.</summary>
    public Guid KeyOf(int index) => _nodes[index].Key;

    public void Connect(int from, int to)
    {
        CheckNode(from);
        CheckNode(to);
        _steps.Add(new(DescribedStepKind.Connect, from, to));
    }

    public void ConnectSidechain(int from, int to)
    {
        CheckNode(from);
        CheckNode(to);
        _steps.Add(new(DescribedStepKind.ConnectSidechain, from, to));
    }

    /// <summary>
    /// Node <paramref name="from"/>'s output events reach node <paramref name="to"/> (ADR 0056), <paramref name="delayFrames"/>
    /// later (the latency of the plugin MIDI effects between them), kept in the step's <see cref="DescribedStep.Level"/>.
    /// </summary>
    public void ConnectEvents(int from, int to, int delayFrames = 0)
    {
        CheckNode(from);
        CheckNode(to);
        ArgumentOutOfRangeException.ThrowIfNegative(delayFrames);
        _steps.Add(new(DescribedStepKind.ConnectEvents, from, to, delayFrames));
    }

    /// <summary>An event wire from node <paramref name="from"/>'s event output to node <paramref name="to"/>'s event input (ADR 0057).</summary>
    public void WireEvents(int from, int to)
    {
        CheckNode(from);
        CheckNode(to);
        if (from == to || _nodes[to].Kind is not (DescribedNodeKind.Plugin or DescribedNodeKind.EventDevice))
        {
            throw new ArgumentException("An event wire goes from one node to another node that takes events.", nameof(to));
        }

        _steps.Add(new(DescribedStepKind.WireEvents, from, to));
    }

    public void Monitor(int node)
    {
        CheckNode(node);
        _steps.Add(new(DescribedStepKind.Monitor, node));
    }

    public void ConnectToMaster(int node)
    {
        CheckNode(node);
        _steps.Add(new(DescribedStepKind.ConnectToMaster, node));
    }

    /// <returns>The strip's index.</returns>
    public int AddStrip(DescribedStrip strip)
    {
        ArgumentNullException.ThrowIfNull(strip);
        _strips.Add(strip with
        {
            GainAutomation = ValidateAutomation(strip.GainAutomation, -120, 24, nameof(strip)),
            PanAutomation = ValidateAutomation(strip.PanAutomation, -1, 1, nameof(strip)),
        });
        return _strips.Count - 1;
    }

    public void ConnectToStrip(int node, int strip)
    {
        CheckNode(node);
        CheckStrip(strip);
        _steps.Add(new(DescribedStepKind.ConnectToStrip, node, strip));
    }

    public void RouteStrip(int strip, int destination)
    {
        CheckStrip(strip);
        CheckStrip(destination);
        CheckStripOutput(strip);
        _steps.Add(new(DescribedStepKind.RouteStrip, strip, destination));
    }

    public void RouteStripToNode(int strip, int node)
    {
        CheckStrip(strip);
        CheckNode(node);
        CheckStripOutput(strip);
        _steps.Add(new(DescribedStepKind.RouteStripToNode, strip, node));
    }

    public void RouteStripToMaster(int strip)
    {
        CheckStrip(strip);
        CheckStripOutput(strip);
        _steps.Add(new(DescribedStepKind.RouteStripToMaster, strip));
    }

    public void UnrouteStrip(int strip)
    {
        CheckStrip(strip);
        CheckStripOutput(strip);
        _steps.Add(new(DescribedStepKind.UnrouteStrip, strip));
    }

    public void SendStrip(int strip, int destination, double levelDecibels, bool preFader)
    {
        CheckStrip(strip);
        CheckStrip(destination);
        if (strip == destination || !_sends.Add((strip, destination)))
        {
            throw new ArgumentException("A strip sends at most once to another strip, and never to itself.", nameof(destination));
        }

        _steps.Add(new(DescribedStepKind.SendStrip, strip, destination, levelDecibels, preFader));
    }

    public void SendStripToNode(int strip, int node, double levelDecibels, bool preFader)
    {
        CheckStrip(strip);
        CheckNode(node);
        if (!_nodeSends.Add((strip, node)))
        {
            throw new ArgumentException("A strip sends at most once to a node input.", nameof(node));
        }

        _steps.Add(new(DescribedStepKind.SendStripToNode, strip, node, levelDecibels, preFader));
    }

    /// <summary>A junction's meter over the sum of <paramref name="nodes"/> (see <see cref="DescribedMeterPoint"/>).</summary>
    public void AddMeterPoint(Guid key, IEnumerable<int> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ImmutableArray<int> members = [.. nodes.Distinct()];
        foreach (var node in members)
        {
            CheckNode(node);
        }

        if (!_meterKeys.Add(key))
        {
            throw new ArgumentException($"Meter point {key} is described twice.", nameof(key));
        }

        _meterPoints.Add(new DescribedMeterPoint(key, members));
    }

    /// <summary>A junction's meter over the Master bus before its fader (see <see cref="DescribedMeterPoint.IncludesMasterBus"/>).</summary>
    public void AddMasterBusMeterPoint(Guid key)
    {
        if (!_meterKeys.Add(key))
        {
            throw new ArgumentException($"Meter point {key} is described twice.", nameof(key));
        }

        _meterPoints.Add(new DescribedMeterPoint(key, []) { IncludesMasterBus = true });
    }

    public AudioGraphDescription Build(
        double masterGainDecibels,
        IEnumerable<Guid> retained,
        double masterPan = 0,
        bool masterMuted = false,
        ImmutableArray<DescribedAutomationPoint> masterGainAutomation = default,
        ImmutableArray<DescribedAutomationPoint> masterPanAutomation = default) =>
        new([.. _nodes], [.. _strips], [.. _steps], masterGainDecibels, [.. retained])
        {
            MasterPan = masterPan,
            MasterMuted = masterMuted,
            MasterGainAutomation = ValidateAutomation(masterGainAutomation, -120, 24, nameof(masterGainAutomation)),
            MasterPanAutomation = ValidateAutomation(masterPanAutomation, -1, 1, nameof(masterPanAutomation)),
            MeterPoints = [.. _meterPoints],
        };

    private static ImmutableArray<DescribedAutomationPoint> ValidateAutomation(
        ImmutableArray<DescribedAutomationPoint> points,
        double minimum,
        double maximum,
        string parameter)
    {
        if (points.IsDefaultOrEmpty)
        {
            return [];
        }

        var previousFrame = -1L;
        foreach (var point in points)
        {
            if (point.Frame < 0 || point.Frame <= previousFrame || !double.IsFinite(point.Value) || point.Value < minimum || point.Value > maximum)
            {
                throw new ArgumentException("Automation points must have ordered nonnegative frames and in-range finite values.", parameter);
            }

            previousFrame = point.Frame;
        }

        return points;
    }

    private void CheckStripOutput(int strip)
    {
        if (!_stripOutputs.Add(strip))
        {
            throw new ArgumentException("A strip has at most one ordinary output.", nameof(strip));
        }
    }

    private void CheckNode(int node) => ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)node, (uint)_nodes.Count, nameof(node));

    private void CheckStrip(int strip) => ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)strip, (uint)_strips.Count, nameof(strip));
}
