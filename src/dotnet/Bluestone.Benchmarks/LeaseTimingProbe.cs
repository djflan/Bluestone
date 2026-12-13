using System.Diagnostics;
using System.Globalization;
using Bluestone.Application.Engine;
using Bluestone.Engine.Protocol;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;

namespace Bluestone.Benchmarks;

/// <summary>Starts the instrumented NativeAOT probe entry point without changing the app launch protocol.</summary>
internal sealed class LeaseTimingProbe : IDisposable
{
    private static readonly string[] GraphPhases = ["GraphPrepare", "GraphPrepareRejected", "GraphReprepare", "GraphCommit",
        "GraphCommitBusy", "GraphCommitStale", "GraphReclaimPoll", "GraphReclaim", "GraphRetireResidence", "MappedDetach"];
    private static readonly string[] RoutePhases = ["RoutePrepare", "RouteReprepare", "RouteCommit", "RouteCommitBusy",
        "RouteCommitStale", "RouteReclaimPoll", "RouteRelease", "RouteReclaim", "RouteRetireResidence", "MappedDetach"];
    private readonly DirectoryInfo _launcher;
    private readonly string _capture;

    public LeaseTimingProbe(string engine, string destination)
    {
        if (!OperatingSystem.IsMacOS() || engine.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("--lease-phases needs a macOS engine executable (--engine-path).");
        }

        var reports = Path.GetFullPath(destination);
        if (reports.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            reports = Path.GetDirectoryName(reports)!;
        }

        Directory.CreateDirectory(reports);
        _capture = Path.Combine(reports, $"lease-phases-{Guid.NewGuid():N}.tsv");
        _launcher = Directory.CreateTempSubdirectory("bluestone-lease-launch-");
        Launcher = Path.Combine(_launcher.FullName, "engine-lease-probe");
        File.WriteAllText(Launcher, $"#!/bin/sh\nexec {Quote(engine)} --check-allocations --lease-timing-output {Quote(_capture)} \"$@\"\n");
        File.SetUnixFileMode(Launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public string Launcher { get; }
    public long Begin { get; set; }
    public long End { get; set; }
    public long RecoveryBegin { get; set; }
    public long RecoveryEnd { get; set; }

    public void AddTo(TimingReport report, bool routeChurn, bool restart)
    {
        using var rows = File.ReadLines(_capture).GetEnumerator();
        if (!rows.MoveNext() || rows.Current.Split('\t') is not ["bluestone-lease-v1", var hz, var expected, var dropped]
            || Parse(hz) != Stopwatch.Frequency)
        {
            throw new InvalidDataException("Invalid lease capture header or incompatible Stopwatch clock.");
        }

        var phases = new Dictionary<(string Window, string Driver, string Phase), PhaseSamples>();
        var windows = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["warm"] = 0,
            ["steady"] = 0,
            ["recovery"] = 0,
            ["outside"] = 0,
        };
        var excludedZeroReclaim = 0;
        var read = 0;
        while (rows.MoveNext())
        {
            if (rows.Current.Split('\t') is not [var phase, var key, var start, var end, var count, var observed])
            {
                throw new InvalidDataException("Invalid lease capture row.");
            }

            read++;
            var first = Parse(start);
            var last = Parse(end);
            var at = Parse(observed);
            var work = Parse(count);
            if (first < 0 || last < first || at <= 0 || work < 0 || (last != 0 && last != at))
            {
                throw new InvalidDataException("Invalid lease sample time or work count.");
            }

            // A residence or phase crossing the left boundary does not get counted as steady work.
            var left = first == 0 ? at : first;
            var window = at < Begin ? "warm"
                : left >= Begin && at < End ? "steady"
                : RecoveryBegin != 0 && left >= RecoveryBegin && at < RecoveryEnd ? "recovery"
                : "outside";
            windows[window]++;
            var driver = phase.StartsWith("Graph", StringComparison.Ordinal) || (phase == "MappedDetach" && Parse(key) < 0)
                ? "graph" : "route";
            if (!(driver == "graph" ? GraphPhases : RoutePhases).Contains(phase))
            {
                throw new InvalidDataException($"Unknown lease sample phase {phase}.");
            }

            if (phase is "GraphReclaim" or "RouteReclaim" && work == 0)
            {
                excludedZeroReclaim++;
                continue;
            }

            var phaseKey = (window, driver, phase);
            if (!phases.TryGetValue(phaseKey, out var samples))
            {
                samples = new PhaseSamples();
                phases.Add(phaseKey, samples);
            }

            samples.Work += work;
            if (last != 0)
            {
                samples.Elapsed.Add(Stopwatch.GetElapsedTime(first, last).TotalMilliseconds);
            }
        }

        if (read != Parse(expected))
        {
            throw new InvalidDataException($"Incomplete lease capture: expected {expected}, read {read}.");
        }

        report.Add(new Metric("lease.capture.overflow", "records", Parse(dropped), Target: 0));
        report.Add(new Metric("lease.capture.zero-count-reclaims-excluded", "records", excludedZeroReclaim));
        foreach (var (window, count) in windows)
        {
            report.Add(new Metric($"lease.capture.{window}", "records", count));
        }

        foreach (var window in restart ? new[] { "steady", "recovery" } : ["steady"])
        {
            foreach (var driver in new[] { "graph", "route" })
            {
                foreach (var phase in driver == "graph" ? GraphPhases : RoutePhases)
                {
                    var samples = phases.GetValueOrDefault((window, driver, phase));
                    var name = $"lease.{window}.{driver}.{phase}";
                    if (phase.EndsWith("Busy", StringComparison.Ordinal) || phase.EndsWith("Stale", StringComparison.Ordinal))
                    {
                        report.Add(new Metric(name, "attempts", samples?.Work ?? 0));
                    }
                    else
                    {
                        report.Add(new Metric(name, "ms", Distribution: samples is { Elapsed.Count: > 0 } ? Distribution.Of(samples.Elapsed) : null));
                        report.Add(new Metric($"{name}.samples", "records", samples?.Elapsed.Count ?? 0));
                        if (phase.EndsWith("Reclaim", StringComparison.Ordinal) || phase == "MappedDetach")
                        {
                            report.Add(new Metric($"{name}.work", "leases", samples?.Work ?? 0));
                        }
                    }
                }
            }
        }

        var missing = Required("steady", "graph", "GraphPrepare", "GraphCommit", "GraphReclaim");
        if (routeChurn)
        {
            missing += Required("steady", "route", "RoutePrepare", "RouteCommit", "RouteReclaim", "MappedDetach");
        }

        if (restart)
        {
            missing += Required("recovery", "graph", "MappedDetach");
        }

        report.Add(new Metric("lease.required-phases-missing", "phases", missing, Target: 0));
        report.Notes.Add($"Raw control-thread capture: {_capture}. Warm, shutdown and boundary-crossing records are excluded from steady distributions; recovery is separate.");
        report.Notes.Add("Reclaim includes Count > 0 (dropped leases), not poll time, waiting residence or a physical detach. MappedDetach alone counts mapped disposals; key -1 is graph-owned.");

        int Required(string window, string driver, params string[] names) =>
            names.Count(phase => !phases.ContainsKey((window, driver, phase)));
    }

    public void Dispose() => _launcher.Delete(recursive: true);

    private static string Quote(string word) => "'" + word.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private static long Parse(string value) => long.Parse(value, CultureInfo.InvariantCulture);

    private sealed class PhaseSamples
    {
        public List<double> Elapsed { get; } = [];
        public long Work;
    }

    /// <summary>A private, inaudible route to an absent target, to churn a real mapped MIDI-effect lease.</summary>
    internal sealed class RouteChurn : IEngineClient
    {
        private const int RouteId = 1_500_000;
        private static readonly PluginIdentity Transpose = new("bluestone-reference", "bluestone.reference",
            "reference.transpose", "Reference Transpose", "Bluestone", PluginKind.MidiEffect, "1.0.0");
        private IEngineLink? _link;
        private SetRoute? _route;

        public void Connected(IEngineLink link, bool restarted) => Volatile.Write(ref _link, link);
        public void Disconnected(IEngineLink link) => Interlocked.CompareExchange(ref _link, null, link);
        public void Received(IEngineLink link, EngineMessage message) { }

        public void Open(PluginHostManager manager, int sampleRate, int frames)
        {
            var instance = manager.CreateInstanceAsync(new PluginInstanceRequest(Transpose, sampleRate, frames, 0, 0))
                .WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            var plane = instance.DataPlane ?? throw new InvalidOperationException("The private route effect did not attach.");
            var shape = plane.Options;
            var stage = new PluginStageSpec(Guid.NewGuid(), Transpose.DisplayName, sampleRate, shape.MaxFrames, shape.InputChannels,
                shape.OutputChannels, shape.SlotCount, shape.EventCapacity, shape.ParameterChangeCapacity,
                1, 0, 0, plane.Path, plane.Generation, false);
            _route = new SetRoute(RouteId, Guid.NewGuid(), -1, 960, [new RouteStageSpec(string.Empty, -1, [], stage)], Guid.NewGuid());
        }

        public void Cycle(bool add)
        {
            var link = Volatile.Read(ref _link) ?? throw new InvalidOperationException("Lease route lost the engine link.");
            if (!link.Send(add ? _route! : new RemoveRoute(RouteId)))
            {
                throw new InvalidOperationException("The engine did not accept the route probe command.");
            }
        }
    }
}
