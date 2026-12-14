using Bluestone.Audio;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;

namespace Bluestone.Engine;

/// <summary>
/// One driver per mapped exchange. Candidates, published owners and retiring readers each pin their instance. Leases
/// that may drive an exchange queue for it in the order they were acquired: a route's lease, or the graph's (every graph
/// lease for a node shares the graph's turn). A plugin MIDI effect can pass between a track's live route and the graph
/// (ADR 0057 P2b-1) this way; the next owner drives only once the leases ahead of it are gone, after their releases.
/// </summary>
internal sealed class PluginRegistry(bool restarted, Action<DescribedPluginLink>? beforeAttach = null, Action? beforeReclaim = null,
    LeaseTiming? leaseTiming = null) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _exchanges = new(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly List<Entry> _entries = [];
    private readonly Queue<Entry> _retired = [];
    private long _retiredMisses;

    // The graph uses the default owner; a route's id and instrument identify its release/execution order.
    internal readonly record struct Driver(int? Route, Guid? Instrument);

    public Lease Acquire(Guid device, Driver driver, string name, DescribedPluginLink link, ICollection<string> problems)
    {
        var plane = link.DataPlane;
        var path = plane is null ? null : Path.GetFullPath(plane.Path);
        Entry entry;
        while (true)
        {
            Task? disposing;
            lock (_gate)
            {
                if (path is null || !_exchanges.TryGetValue(path, out var current))
                {
                    entry = new Entry(device, driver, name, link, path);
                    if (path is not null)
                    {
                        _exchanges.Add(path, entry);
                    }

                    break;
                }

                if (current.Disposing)
                {
                    disposing = current.Disposed.Task;
                }
                else
                {
                    if (current.Device != device || current.Link.DataPlane!.Generation != plane!.Generation
                        || current.Link.Shape != link.Shape || current.Link.CollectWait != link.CollectWait || current.Link.BypassOnFailure != link.BypassOnFailure)
                    {
                        throw new InvalidOperationException($"{name}: its plugin exchange is still owned by an incompatible binding.");
                    }

                    if (current.Instance is null)
                    {
                        throw new InvalidOperationException($"{name}: its plugin exchange is being prepared.");
                    }

                    current.References++;
                    return CreateLease(current, link, driver);
                }
            }

            disposing.GetAwaiter().GetResult();
        }

        AttachedPluginInstance? instance = null;
        try
        {
            instance = new AttachedPluginInstance(link.Shape, Math.Clamp(link.PipelineDepth, 1, link.Shape.SlotCount), link.CollectWait, link.BypassOnFailure)
            {
                PluginLatencyFrames = IntrinsicLatency(link),
            };
            if (restarted)
            {
                instance.SweepBeforeNextBlock();
            }

            try
            {
                if (plane is not null)
                {
                    beforeAttach?.Invoke(link);
                    instance.Attach(plane with { Path = path! });
                }
            }
            catch (Exception ex) when (ex is ProtocolException or IOException or UnauthorizedAccessException)
            {
                problems.Add($"{name}: the engine could not reach its plugin ({ex.Message}).");
                // This lease owns a missing processor, not the file. A later candidate can retry the attach.
                lock (_gate)
                {
                    _exchanges.Remove(path!);
                    entry.Path = null;
                }
            }

            Lease lease;
            lock (_gate)
            {
                entry.Instance = instance;
                _entries.Add(entry);
                lease = CreateLease(entry, link, driver);
            }

            return lease;
        }
        catch
        {
            instance?.Dispose();
            lock (_gate)
            {
                if (entry.Path is { } reserved)
                {
                    _exchanges.Remove(reserved);
                }
            }

            throw;
        }
    }

    /// <summary>Disposes retired mappings off the executors, retaining the reservation until disposal completes.</summary>
    public void Reclaim() => Reclaim(int.MaxValue);

    public void Reclaim(int budget)
    {
        for (var i = 0; i < budget; i++)
        {
            Entry entry;
            lock (_gate)
            {
                if (!_retired.TryDequeue(out entry!))
                {
                    return;
                }

                entry.Queued = false;
                if (entry.References > 0)
                {
                    continue;
                }

                entry.Disposing = true;
            }

            beforeReclaim?.Invoke();
            var detach = entry.Path is null ? 0 : leaseTiming.Start();
            entry.Instance!.Dispose();
            var detached = detach == 0 ? 0 : leaseTiming.Start();
            lock (_gate)
            {
                if (entry.Path is { } path)
                {
                    _exchanges.Remove(path);
                }

                _retiredMisses += entry.Instance.LiveDeadlineMisses;
                _entries.Remove(entry);
            }

            entry.Disposed.SetResult();
            leaseTiming.Record(LeasePhase.MappedDetach, detach, detached, entry.Driver.Route ?? -1, 1);
        }
    }

    public List<string> TakeFallbacks()
    {
        var names = new List<string>();
        lock (_gate)
        {
            foreach (var entry in _entries)
            {
                var fallbacks = entry.Instance!.Fallbacks;
                if (fallbacks != entry.FallbacksSeen)
                {
                    entry.FallbacksSeen = fallbacks;
                    names.Add(entry.Name);
                }
            }
        }

        return names;
    }

    public long DeadlineMisses
    {
        get
        {
            lock (_gate)
            {
                var misses = _retiredMisses;
                foreach (var entry in _entries)
                {
                    misses += entry.Instance!.LiveDeadlineMisses;
                }

                return misses;
            }
        }
    }

    // Shutdown only, after publishers and executors have stopped.
    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var entry in _entries)
            {
                if (entry.References > 0)
                {
                    entry.References = 0;
                    Enqueue(entry);
                }
            }
        }

        Reclaim();
    }

    private void Release(Entry entry, Lease lease)
    {
        lock (_gate)
        {
            if (lease.RouteNode is { } routeNode)
            {
                var wasOwner = ReferenceEquals(entry.RouteOwner, lease);
                entry.RouteHandoffs.Remove(routeNode);
                lease.RouteNode = null;
                if (wasOwner || entry.RouteOwner is null)
                {
                    Volatile.Write(ref entry.RouteOwner, entry.RouteHandoffs.First?.Value);
                }
            }

            if (entry.References > 0 && --entry.References == 0)
            {
                Enqueue(entry);
            }
        }
    }

    private Lease Retain(Entry entry, DescribedPluginLink link)
    {
        lock (_gate)
        {
            entry.References++;
        }

        return new Lease(this, entry, link);
    }

    private Lease CreateLease(Entry entry, DescribedPluginLink link, Driver driver)
    {
        // A graph lease shares the turn of the graph lease directly ahead of it; any other lease takes a turn of its own.
        var graph = driver.Route is null;
        var turn = graph && entry.RouteHandoffs.Last?.Value is { IsGraph: true } ahead ? ahead.Turn : new object();
        var lease = new Lease(this, entry, link, routeOwner: true, graph: graph, turn: turn);
        lease.RouteNode = entry.RouteHandoffs.AddLast(lease);
        if (entry.RouteOwner is null)
        {
            Volatile.Write(ref entry.RouteOwner, lease);
        }

        return lease;
    }

    private void Enqueue(Entry entry)
    {
        if (!entry.Queued)
        {
            entry.Queued = true;
            _retired.Enqueue(entry);
        }
    }

    private static int IntrinsicLatency(DescribedPluginLink link) =>
        Math.Max(0, link.LatencyFrames - ((link.PipelineDepth - 1) * link.Shape.MaxFrames));

    internal sealed class Entry(Guid device, Driver driver, string name, DescribedPluginLink link, string? path)
    {
        public Guid Device { get; } = device;
        public Driver Driver { get; } = driver;
        public string Name { get; } = name;
        public DescribedPluginLink Link { get; } = link;
        public string? Path { get; set; } = path;
        public AttachedPluginInstance? Instance { get; set; }
        public int References { get; set; } = 1;
        public int FallbacksSeen { get; set; }
        public bool Queued { get; set; }
        public bool Disposing { get; set; }
        public LinkedList<Lease> RouteHandoffs { get; } = [];
        public Lease? RouteOwner;
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class Lease : IDisposable
    {
        private readonly Entry _entry;
        private readonly DescribedPluginLink _link;
        private readonly bool _routeOwner;
        private readonly bool _graph;
        private PluginRegistry? _registry;

        internal LinkedListNode<Lease>? RouteNode { get; set; }

        public Lease(PluginRegistry registry, Entry entry, DescribedPluginLink link, bool routeOwner = false, bool graph = false, object? turn = null)
        {
            _registry = registry;
            _entry = entry;
            _link = link;
            _routeOwner = routeOwner;
            _graph = graph;
            Turn = turn ?? this;
        }

        internal bool IsGraph => _graph;

        // Leases with one turn are contiguous in the queue, so a turn, once reached, lasts until its last lease goes.
        internal object Turn { get; }

        public AttachedPluginInstance Instance => _entry.Instance!;

        /// <summary>
        /// Whether this lease may drive the exchange now: its turn has come (the first lease in the queue has its turn). A
        /// lease that never drives (one the graph only keeps) is not queued. Any thread; allocation-free.
        /// </summary>
        public bool CanActivate => !_routeOwner || ReferenceEquals(Volatile.Read(ref _entry.RouteOwner)?.Turn, Turn);

        public int PreparedLatency
        {
            get
            {
                var depth = _link.PipelineDepth == 1 && Instance.FellBack ? Instance.PipelineDepth : Math.Clamp(_link.PipelineDepth, 1, _link.Shape.SlotCount);
                return PipelineLatency.ReportedLatencyFrames(IntrinsicLatency(_link), depth, _link.Shape.MaxFrames);
            }
        }

        // The current graph keeps its lease throughout preparation; control-side only.
        public Lease Retain() => (_registry ?? throw new ObjectDisposedException(nameof(Lease))).Retain(_entry, _link);

        public void Activate()
        {
            Instance.PluginLatencyFrames = IntrinsicLatency(_link);
            Instance.RequestPipelineDepth(_link.PipelineDepth);
        }

        public void Dispose()
        {
            var registry = Interlocked.Exchange(ref _registry, null);
            if (registry is null)
            {
                return;
            }

            registry.Release(_entry, this);
        }
    }
}
