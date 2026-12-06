using System.Collections.Immutable;
using Bluestone.Application.Plugins;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Midi.Endpoints;
using Bluestone.Signal;
using Bluestone.Signal.Live;

namespace Bluestone.Application.Live;

/// <summary>Where a live route ends.</summary>
public enum LiveTargetKind
{
    /// <summary>Nothing playable is reached; live notes are not heard.</summary>
    None,

    /// <summary>An external instrument's port: MIDI out.</summary>
    External,

    /// <summary>A plugin instrument in a chain: heard through the audio engine.</summary>
    Software,
}

/// <summary>
/// One step of a live route: a device to run (built-in or plugin MIDI effect), a connection's forced channel, or a
/// connection's channel mapping (channels it carries, remapped) when it does more than force one channel.
/// </summary>
public sealed record LiveRouteStage(DeviceInstance? Device, MidiChannel? Channel, ChannelMapping? Mapping = null)
{
    public static LiveRouteStage Run(DeviceInstance device) => new(device, null);

    public static LiveRouteStage Force(MidiChannel channel) => new(null, channel);

    public static LiveRouteStage Map(ChannelMapping mapping) => new(null, null, mapping);

    /// <summary>The stage a connection's mapping adds, or null when it carries every channel unchanged.</summary>
    public static LiveRouteStage? For(ChannelMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        return mapping.IsPreserving ? null
            : mapping.Only.IsEmpty && mapping.Force is { } forced ? Force(forced)
            : Map(mapping);
    }
}

/// <summary>
/// One way live input on a track is heard (ADR 0035, ADR 0037): the devices it passes through and where it ends. Live input
/// fans out like playback does (<see cref="FindAll"/>): through the whole chain, so every plugin instrument in it plays and
/// note effects after an instrument work on the notes it passes on, and along every event connection, from the chain's
/// output or from any point inside it, to other tracks and racks and to every usable external instrument port. On the
/// way, every device that is not bypassed and consumes events is a stage, in chain order (built-in devices and plugin MIDI
/// effects alike), and every connection's forced channel is a stage where the connection is. A built-in stage runs as a
/// copy per route; a plugin MIDI effect is one instance, so only the first route through it is played live.
/// </summary>
/// <remarks>
/// A route can also start at the junction after a run-time event source (ADR 0056, <see cref="FindFrom"/>): a plugin that
/// makes audio and events. Its <see cref="Source"/> is that device, its <see cref="Track"/> the default, and its input the
/// events the plugin puts out while it runs, in playback and live alike.
/// </remarks>
public sealed record LiveRoutePlan(TrackId Track, ImmutableArray<LiveRouteStage> Stages, LiveTargetKind Target, EndpointDescriptor? Endpoint, DeviceId? Instrument, DeviceId? Source = null)
{
    public ImmutableArray<LiveJunction> Junctions { get; init; } = [];

    internal bool UsesAudioGraph => Source is not null || Target == LiveTargetKind.Software;

    /// <summary>The same stages (devices with the same settings) from the same source to the same target.</summary>
    public bool IsSameAs(LiveRoutePlan? other) =>
        other is not null
        && Track == other.Track
        && Source == other.Source
        && Target == other.Target
        && Endpoint?.Id == other.Endpoint?.Id
        && Instrument == other.Instrument
        && Stages.SequenceEqual(other.Stages);

    /// <summary>The first of <see cref="FindAll"/>: the nearest target, or <see cref="LiveTargetKind.None"/>.</summary>
    public static LiveRoutePlan Find(Project project, TrackId track, DeviceCatalog devices, Func<ExternalInstrumentId, string?, EndpointDescriptor?> endpoints) =>
        FindAll(project, track, devices, endpoints)[0];

    /// <summary>
    /// Every way live input on <paramref name="track"/> is heard, nearest first (breadth-first along connections, chain
    /// order within a chain); one <see cref="LiveTargetKind.None"/> plan when nothing playable is reached. A plugin
    /// instrument is played once, by the first way that reaches it.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="track">The track played live.</param>
    /// <param name="devices">The device catalog (what each device consumes and produces).</param>
    /// <param name="endpoints">The endpoint an external instrument's port reaches now, or null when it is not usable.</param>
    public static ImmutableArray<LiveRoutePlan> FindAll(Project project, TrackId track, DeviceCatalog devices, Func<ExternalInstrumentId, string?, EndpointDescriptor?> endpoints)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(endpoints);
        var plans = Walk(project, track, null, SignalNode.Track(track), 0, devices, endpoints);
        return plans.Count > 0 ? [.. OnePerPluginStage(project, plans, null)] : [new LiveRoutePlan(track, [], LiveTargetKind.None, null, null)];
    }

    /// <summary>
    /// Every way the events a run-time source (ADR 0056: a plugin that makes audio and events) puts out are heard, nearest
    /// first: from the junction after it, through the rest of its chain and along every event connection from there on,
    /// as <see cref="FindAll"/> finds them from a track's input. Empty when the device is not a run-time source (missing,
    /// bypassed, or without an event output). Transformed tails and receiving junctions can report notes without a playable target.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="source">The run-time source.</param>
    /// <param name="devices">The device catalog.</param>
    /// <param name="endpoints">Resolves an external instrument's port.</param>
    /// <param name="problems">Where a route left out because another route already runs one of its plugin effects is reported.</param>
    public static ImmutableArray<LiveRoutePlan> FindFrom(Project project, DeviceId source, DeviceCatalog devices, Func<ExternalInstrumentId, string?, EndpointDescriptor?> endpoints, ICollection<string>? problems = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(endpoints);
        if (project.FindDevice(source) is not var (chain, device) || !IsRunTimeSource(device, devices))
        {
            return [];
        }

        SignalNode? owner = chain.Owner.Kind switch
        {
            ChainOwnerKind.Track => SignalNode.Track(chain.Owner.Track),
            ChainOwnerKind.Rack => SignalNode.Rack(chain.Id),
            _ => null,
        };
        return owner is { } start ? [.. OnePerPluginStage(project, Walk(project, default, source, start, chain.IndexOf(device.Id) + 1, devices, endpoints), problems)] : [];
    }

    /// <summary>Whether a device is a run-time event source (ADR 0056): not bypassed, and it makes audio and events.</summary>
    public static bool IsRunTimeSource(DeviceInstance device, DeviceCatalog devices)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(devices);
        return !device.IsBypassed && devices.Find(device.Definition.Id) is { ProducesAudioAndEvents: true };
    }

    // Breadth-first from junction `startJunction` of `start`'s chain (0: its input), along event connections.
    private static List<LiveRoutePlan> Walk(Project project, TrackId track, DeviceId? source, SignalNode start, int startJunction, DeviceCatalog devices, Func<ExternalInstrumentId, string?, EndpointDescriptor?> endpoints)
    {
        var plans = new List<LiveRoutePlan>();
        var tails = new List<RoutePath>();
        var played = new HashSet<DeviceId>();
        var queue = new Queue<(SignalNode Node, RoutePath Path, int From)>();
        var paths = new Dictionary<SignalNode, RoutePath>
        {
            [start] = new RoutePath([], []),
        };

        // Only connections routing validation accepts, as the signal graph follows them (SignalGraph).
        var rejected = SignalRoutingValidator.Errors(SignalRoutingValidator.Validate(project, devices.Lookup))
            .SelectMany(issue => issue.Connections)
            .ToHashSet();
        queue.Enqueue((start, paths[start], startJunction));
        while (queue.Count > 0)
        {
            var (node, path, first) = queue.Dequeue();
            var chain = node.Kind == SignalNodeKind.Track ? project.ChainOf(node.AsTrack()) : project.FindChain(node.AsRack());

            // The stages in front of each junction of the chain: [0] its input, [i + 1] after device i. Null once notes have
            // ended, and before the junction the walk starts at.
            var devicesInChain = chain?.Devices ?? [];
            var at = new RoutePath?[devicesInChain.Length + 1];
            first = Math.Min(first, devicesInChain.Length);
            if (chain is not null)
            {
                path = path.At(first == 0 ? chain.Id.Value : devicesInChain[first - 1].Id.Value);
            }
            else if (node.Kind == SignalNodeKind.Track)
            {
                path = path.At(node.AsTrack().Value);
            }

            at[first] = path;
            RoutePath? current = path;
            for (var i = first; i < devicesInChain.Length; i++)
            {
                var device = devicesInChain[i];
                if (current is { } before && !device.IsBypassed && devices.Find(device.Definition.Id) is { } definition
                    && definition.Consumes.HasFlag(SignalKinds.Events) && definition.Handles != EventClass.None)
                {
                    if (definition.Produces.HasFlag(SignalKinds.Events) && !definition.ProducesAudioAndEvents)
                    {
                        current = before.Add(LiveRouteStage.Run(device));
                    }
                    else
                    {
                        // An instrument plays the notes; only a plugin instrument makes sound. It passes them on unless its
                        // definition ends the note path (ADR 0037). A plugin that makes audio and events is played the
                        // same way and is never a stage, which would drive its one instance twice; its own output
                        // reaches what follows it only while it runs (ADR 0056), so the route ends there.
                        if (definition.Produces.HasFlag(SignalKinds.Audio) && device.Definition.Id.Value.StartsWith(PluginDeviceHost.DefinitionPrefix, StringComparison.Ordinal))
                        {
                            var observed = before;
                            if (!definition.ProducesAudioAndEvents && (definition.PassesThrough & EventClass.Notes) != EventClass.None)
                            {
                                observed = observed.At(device.Id.Value);
                                // Audio-only devices and bypasses after this instrument transparently carry its events.
                                for (var tail = i + 1; tail < devicesInChain.Length; tail++)
                                {
                                    var nextDevice = devicesInChain[tail];
                                    if (!nextDevice.IsBypassed && devices.Find(nextDevice.Definition.Id) is { } nextDefinition
                                        && nextDefinition.Consumes.HasFlag(SignalKinds.Events) && nextDefinition.Handles != EventClass.None)
                                    {
                                        break;
                                    }

                                    observed = observed.At(nextDevice.Id.Value);
                                }
                            }

                            var plan = new LiveRoutePlan(track, before.Stages, LiveTargetKind.Software, null, device.Id, source) { Junctions = observed.Junctions };
                            if (played.Add(device.Id))
                            {
                                AddOrMerge(plans, plan);
                            }
                            else
                            {
                                MergeObservations(plans, plan);
                            }
                        }

                        if (definition.ProducesAudioAndEvents || (definition.PassesThrough & EventClass.Notes) == EventClass.None)
                        {
                            current = null;
                        }
                    }
                }

                current = current?.At(device.Id.Value);
                at[i + 1] = current;
            }

            if (source is not null && at.LastOrDefault(p => p is not null) is { } terminal
                && (node != start || !terminal.Stages.IsEmpty))
            {
                tails.Add(terminal);
            }

            foreach (var connection in project.Connections.Where(c => c.Kind == SignalKind.Events && !rejected.Contains(c.Id)))
            {
                var from = connection.Source == node ? at[^1]
                    : chain is not null && connection.Source.Kind == SignalNodeKind.ChainInput && connection.Source.AsChain() == chain.Id ? at[0]
                    : chain is not null && connection.Source.Kind == SignalNodeKind.Device && chain.IndexOf(connection.Source.AsDevice()) is var index and >= 0 ? at[index + 1]
                    : null;
                if (from is not { } prefix)
                {
                    continue;
                }

                var next = LiveRouteStage.For(connection.Mapping) is { } mapping ? prefix.Add(mapping) : prefix;
                var destination = connection.Destination;
                if (destination.Kind == SignalNodeKind.ExternalInstrument)
                {
                    if (endpoints(destination.AsInstrument(), destination.Port) is { } endpoint)
                    {
                        var plan = new LiveRoutePlan(track, next.Stages, LiveTargetKind.External, endpoint, null, source) { Junctions = next.Junctions };
                        AddOrMerge(plans, plan);
                    }
                }
                else if (destination.Kind is SignalNodeKind.Track or SignalNodeKind.Rack)
                {
                    Enqueue(destination, next);
                }
            }
        }

        // Prefer observing on a route that already executes this prefix. A standalone tail must not claim a
        // plugin instance that a playable route (including one prepared later) could need.
        foreach (var tail in tails.OrderByDescending(t => t.Stages.Length))
        {
            var index = plans.FindIndex(p => p.Stages.AsSpan().StartsWith(tail.Stages.AsSpan()));
            var plan = new LiveRoutePlan(track, tail.Stages, LiveTargetKind.None, null, null, source) { Junctions = tail.Junctions };
            if (index >= 0)
            {
                MergeObservations(plans, index, plan);
            }
            else if (tail.Stages.All(s => s.Device is not { } device || devices.HasLiveProcessor(device.Definition.Id)))
            {
                plans.Add(plan);
            }
        }

        return plans;

        void Enqueue(SignalNode destination, RoutePath next)
        {
            // A run-time source starts inside its owner, never at its upstream input.
            if (startJunction > 0 && destination == start)
            {
                return;
            }

            if (!paths.TryGetValue(destination, out var known))
            {
                paths[destination] = next;
                queue.Enqueue((destination, next, 0));
                return;
            }

            if (!known.Stages.SequenceEqual(next.Stages))
            {
                return;
            }

            var merged = known;
            foreach (var junction in next.Junctions)
            {
                if (!merged.Junctions.Contains(junction))
                {
                    merged = merged with { Junctions = merged.Junctions.Add(junction) };
                }
            }

            if (merged.Junctions.Length != known.Junctions.Length)
            {
                paths[destination] = merged;
                queue.Enqueue((destination, merged, 0));
            }
        }
    }

    private static void AddOrMerge(List<LiveRoutePlan> plans, LiveRoutePlan plan)
    {
        var index = plans.FindIndex(existing => existing.IsSameAs(plan));
        if (index < 0)
        {
            plans.Add(plan);
        }
        else
        {
            MergeObservations(plans, index, plan);
        }
    }

    private static void MergeObservations(List<LiveRoutePlan> plans, LiveRoutePlan plan)
    {
        var index = plans.FindIndex(existing => existing.IsSameAs(plan));
        if (index >= 0)
        {
            MergeObservations(plans, index, plan);
        }
    }

    private static void MergeObservations(List<LiveRoutePlan> plans, int index, LiveRoutePlan plan)
    {
        var existing = plans[index];
        var junctions = existing.Junctions;
        foreach (var junction in plan.Junctions)
        {
            if (!junctions.Contains(junction))
            {
                junctions = junctions.Add(junction);
            }
        }

        plans[index] = existing with { Junctions = junctions };
    }

    private sealed record RoutePath(ImmutableArray<LiveRouteStage> Stages, ImmutableArray<LiveJunction> Junctions)
    {
        public RoutePath Add(LiveRouteStage stage) => this with { Stages = Stages.Add(stage) };

        public RoutePath At(Guid key) => this with { Junctions = Junctions.Add(new LiveJunction(key, Stages.Length)) };
    }

    /// <summary>Why <paramref name="plan"/> is not played: <paramref name="effect"/>, a plugin effect on it, already runs for another route.</summary>
    internal static string Unshared(Project project, LiveRoutePlan plan, DeviceId effect)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(plan);
        string Name(DeviceId id) => project.FindDevice(id) is var (_, d) ? d.DisplayName : "a device";
        var target = plan.Instrument is { } instrument ? Name(instrument) : plan.Endpoint?.DisplayName ?? "its destination";
        var from = plan.Source is { } source ? Name(source) + "'s events" : "Live input";
        return $"{from} do not reach {target}: {Name(effect)} already runs for another route, and one plugin effect runs for one route only.";
    }

    /// <summary>The plugin MIDI effects the route runs: each is one running instance, which only one route may drive.</summary>
    internal IEnumerable<DeviceId> PluginStages => Stages
        .Where(s => s.Device is { } d && d.Definition.Id.Value.StartsWith(PluginDeviceHost.DefinitionPrefix, StringComparison.Ordinal))
        .Select(s => s.Device!.Id);

    // A plugin MIDI effect is one running instance: only the first route through it runs it live. Later routes that would
    // share it are left out (a built-in effect is copied per route instead, so it never limits fan-out).
    // A route left out is reported (fan-out through one plugin effect is not supported yet, ADR 0056).
    private static IEnumerable<LiveRoutePlan> OnePerPluginStage(Project project, IEnumerable<LiveRoutePlan> plans, ICollection<string>? problems)
    {
        var claimed = new HashSet<DeviceId>();
        foreach (var plan in plans)
        {
            var plugins = plan.PluginStages.ToList();
            var shared = plugins.Where(claimed.Contains).ToList();
            if (shared.Count > 0)
            {
                problems?.Add(Unshared(project, plan, shared[0]));
                continue;
            }

            claimed.UnionWith(plugins);
            yield return plan;
        }
    }
}
