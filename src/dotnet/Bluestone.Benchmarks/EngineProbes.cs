using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Bluestone.Application.Audio;
using Bluestone.Application.Editing;
using Bluestone.Application.Engine;
using Bluestone.Application.Live;
using Bluestone.Application.Plugins;
using Bluestone.Application.Sessions;
using Bluestone.Application.Status;
using Bluestone.Audio.Devices;
using Bluestone.Audio.Files;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Mixing;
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
using Bluestone.Plugins.Protocol;
using Bluestone.Profiles;
using Bluestone.Signal;

namespace Bluestone.Benchmarks;

/// <summary>
/// ADR 0043's measurements through the real engine process (ADR 0044 step 8): this process plays Bluestone's role. It
/// starts <c>Bluestone.Engine</c> with <see cref="EngineSupervisor"/> as the app does, sends it plans, graphs, and
/// input through the same clients (<see cref="EnginePlayback"/>, <see cref="EngineAudio"/>), and makes the requested
/// pressure here, where the app's allocations would be. Every run also reports the engine's own collections and pauses
/// from its heartbeats.
/// </summary>
/// <remarks>
/// <para>
/// Run (seconds right after the probe's name): <c>dotnet run -c Release --project src/dotnet/Bluestone.Benchmarks --
/// --jitter|--audio|--live|--audio-loopback [seconds] --engine [--engine-path PATH] [--pressure none|app|edit|churn|full]
/// [--buffer 128|0] [--device NAME] [--repeat N] [--report DIR]</c>.
/// </para>
/// <para>
/// The engine is the NativeAOT build at <c>--engine-path</c>, else at <c>src/dotnet/artifacts/engine-aot/Bluestone.Engine</c>
/// (publish it with <c>dotnet publish src/dotnet/Bluestone.Engine -c Release -r osx-arm64 -o src/dotnet/artifacts/engine-aot</c>),
/// else the JIT build copied beside the probes, which is not the shipping configuration and is reported as such.
/// </para>
/// </remarks>
internal static class EngineProbes
{
    private const int SampleRate = 48_000;

    // The Core MIDI destination the sink publishes (MidiLoopbackProbe.SinkName), and the source the key process publishes
    // (MidiKeys.SourceName); named here because those types are macOS-only.
    private const string SinkName = "Bluestone Timing Sink";
    private const string MidiKeysSource = "Bluestone Probe Keys";
    private static readonly PluginIdentity Sine = new("bluestone-reference", "bluestone.reference", "reference.sine", "Reference Sine", "Bluestone", PluginKind.Instrument, "1.0.0");

    /// <summary>MIDI playback in the engine: a dense plan to an output the engine opens itself.</summary>
    public static void Jitter(ProbeOptions options)
    {
        var (path, build) = ResolveEngine(options);
        var settings = Settings(options, path, build);
        var report = new TimingReport("engine-midi-dispatch", settings);
        report.Machine.WarnIfBusy();
        Console.WriteLine($"Engine MIDI dispatch ({build}): {options.Seconds} s; pressure {settings["pressure"]}");
        var (sequence, plan) = JitterProbe.Prepare();

        using var rig = Rig.Create(path, testAudio: false);
        rig.Start();
        using var sink = Sink.Open(report);
        var output = OpenOutput(rig, sink, report);
        rig.Playback.SetOutputs([output]);
        rig.Playback.Load(plan);
        report.Settings["output"] = sink.Endpoint is null ? "forwarded to the probe (no Core MIDI)" : $"Core MIDI destination '{SinkName}', opened by the engine (scheduled delivery)";
        report.Notes.Add("Lateness is the engine's playback thread handing each message to the output later than due (for a scheduled output such as Core MIDI, later than its send-ahead time), from the engine's own timing figures.");
        Thread.Sleep(500);

        using var stop = new CancellationTokenSource();
        var threads = options.StartPressure(stop.Token);
        Thread.Sleep(threads.Count > 0 ? 1000 : 200);
        using var gc = new EngineGcWatch(rig.Supervisor);
        rig.Playback.Play(Tick.Zero);

        // The window starts once the engine plays (it maps and reads the plan first).
        var waited = Stopwatch.StartNew();
        while (rig.Playback.State != TransportState.Playing && waited.Elapsed < TimeSpan.FromSeconds(30))
        {
            Thread.Sleep(10);
        }

        Thread.Sleep(TimeSpan.FromSeconds(options.Seconds));
        rig.Playback.Stop();
        gc.Stop();
        Thread.Sleep(600); // the engine's last timing figures
        StopPressure(stop, threads);
        foreach (var engineProblem in rig.Playback.TakeProblems())
        {
            report.Notes.Add($"The engine reported: {engineProblem}");
        }

        if (rig.Playback.State != TransportState.Stopped && waited.Elapsed >= TimeSpan.FromSeconds(30))
        {
            report.Notes.Add("The engine did not report playing within 30 s.");
        }

        var stats = rig.Playback.SnapshotStatistics();

        // Every message the plan holds for the time played must have gone out: a run that played nothing is not a pass.
        var expected = AtLeast(sequence, TimeSpan.FromSeconds(options.Seconds) - TimeSpan.FromMilliseconds(500));
        report.Add(new Metric("midi.engine.expected", "messages", expected));
        report.Add(new Metric("midi.engine.missing", "messages", Math.Max(0, expected - stats.Dispatched), Target: 0));
        report.Add(new Metric("midi.engine.problems", "problems", report.Notes.Count(n => n.StartsWith("The engine reported", StringComparison.Ordinal)), Target: 0));
        report.Add(new Metric("midi.engine.lateness", "ms",
            Distribution: Distribution.OfHistogram(stats.FineHistogram, TimingStatistics.FineBucketWidth.TotalMilliseconds, stats.MaxLateness.TotalMilliseconds),
            Target: Targets.MidiLatenessMs));
        report.Add(new Metric("midi.engine.late-over-2ms", "messages", stats.Late));
        report.Add(new Metric("midi.engine.dropped", "messages", stats.Dropped + stats.SkippedLateNotes, Target: 0));
        report.Add(new Metric("midi.engine.rate", "messages/s", stats.Dispatched / (double)options.Seconds));
        gc.AddTo(report);
        options.Finish(report);
    }

    // The engine opens the sink's destination itself; Core MIDI may not list it in the engine yet, so it is opened again
    // until the engine has it (or reports why not).
    private static IMidiOutput OpenOutput(Rig rig, Sink sink, TimingReport report)
    {
        if (sink.Endpoint is not { } endpoint)
        {
            return rig.Playback.Forward(new CountingOutput(EndpointCapabilities.None));
        }

        var problems = new List<string>();
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var output = rig.Playback.OpenOutput(endpoint);
            Thread.Sleep(250);
            problems.AddRange(rig.Playback.TakeProblems());
            if (output.State == EndpointState.Open)
            {
                if (attempt > 0)
                {
                    report.Notes.Add($"The engine opened the destination at attempt {attempt + 1}.");
                }

                return output;
            }

            output.Dispose();
        }

        foreach (var problem in problems.Distinct())
        {
            report.Notes.Add($"The engine reported: {problem}");
        }

        throw new InvalidOperationException($"The engine could not open '{SinkName}': {string.Join("; ", problems.Distinct())}");
    }

    // Messages the sequence's notes send before `elapsed` has played: each note's on, and its off when it ends by then.
    private static long AtLeast(Sequence sequence, TimeSpan elapsed)
    {
        var until = sequence.TempoMap.TickAt(elapsed).Value;
        var count = 0L;
        foreach (var track in sequence.Tracks)
        {
            foreach (var note in track.ArrangedEvents.OfType<NoteEvent>())
            {
                count += (note.Position.Value < until ? 1 : 0) + (note.EndPosition.Value < until ? 1 : 0);
            }
        }

        return count;
    }

    /// <summary>The engine's audio device in direct mode with a realistic graph, while the transport plays.</summary>
    public static void Audio(ProbeOptions options)
    {
        if (!AudioDevices.IsAvailable(out var problem))
        {
            Console.WriteLine(problem);
            return;
        }

        var buffer = options.Int("--buffer", 128);
        var (deviceId, device) = options.OutputDevice();
        var (path, build) = ResolveEngine(options);
        var settings = Settings(options, path, build);
        settings["device"] = device;
        settings["buffer"] = Requested(buffer);
        settings["mode"] = "direct";
        settings["graph"] = "4 looping clips into channels on a bus, the reference sine through a real worker playing notes";
        var churn = options.Args.Contains("--lease-churn");
        var restart = options.Args.Contains("--restart-worker");
        var measurePhases = options.Args.Contains("--lease-phases");
        if (measurePhases && !churn)
        {
            throw new ArgumentException("--lease-phases requires --lease-churn.");
        }

        using var leaseTiming = measurePhases ? new LeaseTimingProbe(path, options.ReportDestination) : null;
        var routeChurn = measurePhases ? new LeaseTimingProbe.RouteChurn() : null;
        if (measurePhases)
        {
            settings["lease-phases"] = "fixed-capacity capture of engine control phases; export after shutdown";
            settings["lease-route"] = "private mapped reference MIDI effect; absent instrument target; no route DSP";
        }

        if (churn || restart)
        {
            settings["plugin-depth-requested"] = "1 (monitored)";
            settings["lease-churn"] = churn ? "app graph rebuild after each completed publication, every 250 ms or slower" : "off";
            settings["restart-worker"] = restart ? "outside the steady timing window, transport still playing" : "off";
        }
        var report = new TimingReport("engine-audio", settings);
        report.Machine.WarnIfBusy();
        Console.WriteLine($"Engine audio ({build}): {device}, {Requested(buffer)} frames requested at {SampleRate} Hz, direct; pressure {settings["pressure"]}; {options.Seconds} s");

        using var rig = Rig.Create(leaseTiming?.Launcher ?? path, testAudio: false);
        using var project = AudioProject.Create(rig, clips: 4, notes: true);
        if (routeChurn is not null)
        {
            rig.Supervisor.Attach(routeChurn);
        }

        rig.Start();
        project.Open(deviceId, buffer, report, options.OutputHost());
        if ((churn || restart) && !project.Monitor())
        {
            throw new InvalidOperationException("The monitored depth-1 graph did not become ready.");
        }

        project.Session.Execute(LoopCommands.SetRange(new TickRange(Tick.Zero, new Tick(480 * 2 * 8)), enable: true));
        project.Controller.RefreshAsync().GetAwaiter().GetResult();
        project.Controller.PlayAsync(Tick.Zero).GetAwaiter().GetResult();
        Thread.Sleep(1000);
        var initialStream = project.Audio.Stream ?? throw new InvalidOperationException("The engine did not report its audio stream.");
        if (routeChurn is not null)
        {
            if (initialStream.SampleRate != SampleRate || initialStream.DeviceBufferFrames != 128 || initialStream.BlockFrames != 128)
            {
                throw new InvalidOperationException("Lease timing requires actual 48 kHz, 128 device frames and 128 engine frames.");
            }

            project.OpenRouteChurn(routeChurn, initialStream.SampleRate, initialStream.BlockFrames);
            for (var i = 0; i < 6; i++)
            {
                routeChurn.Cycle(add: i % 2 == 0);
                project.Republish();
                Thread.Sleep(250);
            }
        }

        using var stop = new CancellationTokenSource();
        var threads = options.StartPressure(stop.Token);
        Thread.Sleep(threads.Count > 0 ? 1000 : 200);
        var before = project.Telemetry();
        using var gc = new EngineGcWatch(rig.Supervisor);
        var peak = 0f;
        var began = Stopwatch.GetTimestamp();
        var until = began + (options.Seconds * Stopwatch.Frequency);
        if (leaseTiming is not null)
        {
            leaseTiming.Begin = began;
            leaseTiming.End = until;
        }

        var nextEdit = began;
        var graphAcks = new List<double>();
        while (Stopwatch.GetTimestamp() < until)
        {
            if (churn && Stopwatch.GetTimestamp() >= nextEdit)
            {
                var started = Stopwatch.GetTimestamp();
                routeChurn?.Cycle(add: graphAcks.Count % 2 == 0);
                project.Republish();
                graphAcks.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                nextEdit = Stopwatch.GetTimestamp() + (Stopwatch.Frequency / 4);
            }

            Thread.Sleep(100);
            peak = Math.Max(peak, project.Audio.MeterOf(null)?.PeakLeft ?? 0);
        }

        gc.Stop();
        Thread.Sleep(100);
        var after = project.Telemetry();
        StopPressure(stop, threads);

        if (!project.Audio.IsRunning || project.Audio.IsOnFallback || project.Audio.Stream != initialStream)
        {
            throw new InvalidOperationException("The audio device or stream changed during the measurement.");
        }

        if (restart)
        {
            if (leaseTiming is not null)
            {
                leaseTiming.RecoveryBegin = Stopwatch.GetTimestamp();
            }

            var recovery = project.CrashAndRestartWorker();
            report.Add(new Metric("audio.worker-restart", "ms", recovery.TotalMilliseconds));
            report.Notes.Add("Worker restart includes process death detection, app restart and acceptance of a graph with the new worker; not a render-latency measurement.");
            if (leaseTiming is not null)
            {
                Thread.Sleep(1000); // Allow the post-restart graph's old reader/release to retire before shutdown.
                leaseTiming.RecoveryEnd = Stopwatch.GetTimestamp();
            }
        }

        project.Controller.Stop();

        var (period, expected) = DevicePeriod(initialStream, options.Seconds);
        report.Add(new Metric("audio.device-rate", "Hz", initialStream.SampleRate));
        report.Add(new Metric("audio.device-buffer", "frames", initialStream.DeviceBufferFrames));
        report.Add(new Metric("audio.engine-block", "frames", initialStream.BlockFrames));
        report.Add(new Metric("audio.period", "ms", period));
        report.Add(new Metric("audio.output-latency", "ms", after.OutputLatency.TotalMilliseconds));
        report.Add(new Metric("audio.render-max", "ms", after.RenderMax.TotalMilliseconds, Target: period));
        report.Add(new Metric("audio.master-peak", "dBFS", Bluestone.Audio.MeterReading.ToDecibels(peak)));
        report.Add(new Metric("audio.callbacks-missing-estimate", "callbacks", expected is { } e ? Math.Max(0, e - (after.Callbacks - before.Callbacks)) : null));
        if (period is null)
        {
            report.Notes.Add("The device did not report its callback size, so render time and missing callbacks have no target.");
        }
        report.Notes.Add("The callback-count difference is an estimate from asynchronous engine status snapshots, not a pass/fail target.");

        report.Add(new Metric("audio.late-callbacks", "callbacks", after.LateRenders - before.LateRenders, Target: 0));
        report.Add(new Metric("audio.xruns", "xruns", after.Xruns - before.Xruns, Target: 0));
        report.Add(new Metric("audio.gaps", "callbacks", after.Discontinuities - before.Discontinuities, Target: 0));
        report.Add(new Metric("audio.queue-underrun", "frames", after.QueueUnderrunFrames - before.QueueUnderrunFrames, Target: 0));
        report.Add(new Metric("audio.render-faults", "blocks", after.RenderFaults - before.RenderFaults, Target: 0));
        report.Add(new Metric("audio.plugin-failed-blocks", "blocks", after.PluginFailedBlocks - before.PluginFailedBlocks, Target: 0));
        if (churn || restart)
        {
            report.Add(new Metric("audio.depth1-misses", "blocks", after.LiveDeadlineMisses - before.LiveDeadlineMisses, Target: 0));
        }

        if (churn)
        {
            report.Add(new Metric("audio.graph-publications", "graphs", graphAcks.Count));
            report.Add(new Metric("audio.app-graph-to-ack", "ms", Distribution: Distribution.Of(graphAcks)));
            report.Notes.Add("Graph acknowledgement includes the app rebuild, image I/O, IPC, engine work and acknowledgement observation; it is not prepare, commit or reclaim time.");
        }

        report.Notes.Add("render-max is the longest render since the stream opened (the native layer keeps one maximum), so it includes the first callbacks.");
        gc.AddTo(report);
        if (leaseTiming is not null)
        {
            rig.Stop();
            leaseTiming.AddTo(report, routeChurn: routeChurn is not null, restart);
        }

        options.Finish(report);
    }

    /// <summary>Keys played into the monitored reference sine (depth 1), as the computer keyboard would, measured by the engine's meter.</summary>
    public static void Live(ProbeOptions options)
    {
        if (!AudioDevices.IsAvailable(out var problem))
        {
            throw new ArgumentException(problem);
        }

        var buffer = options.Int("--buffer", 128);
        var (deviceId, device) = options.OutputDevice();
        var (path, build) = ResolveEngine(options);
        var settings = Settings(options, path, build);
        settings["device"] = device;
        settings["buffer"] = Requested(buffer);
        settings["queue"] = "0 (direct)";
        var keyInput = LiveInput(options);
        settings["input"] = keyInput == "midi"
            ? $"MIDI from another process through a {(OperatingSystem.IsWindows() ? "WinMM" : "Core MIDI")} input the engine opens"
            : "forwarded from this process (as the computer keyboard)";
        var report = new TimingReport("engine-live-latency", settings);
        report.Machine.WarnIfBusy();
        Console.WriteLine($"Engine live latency ({build}): {device}, {Requested(buffer)} frames requested, direct, the monitored reference sine at depth 1; pressure {settings["pressure"]}; {options.Seconds} s");

        using var rig = Rig.Create(path, testAudio: false);
        using var keys = KeySource.Create(keyInput);
        using var project = AudioProject.Create(rig, clips: 0, notes: false, keys.Providers);
        rig.Start();
        project.Open(deviceId, buffer, report, options.OutputHost());
        if (!project.Monitor())
        {
            throw new ArgumentException("The reference sine is not played at depth 1, or the keys do not reach it.");
        }

        if (project.Audio.IsOnFallback || project.Audio.Stream is not { DeviceBufferFrames: > 0, QueuedFrames: 0 } initialStream)
        {
            throw new ArgumentException("The requested device is on fallback or its direct callback buffer is unknown.");
        }

        project.Evidence.Arm(initialStream);
        if (!keys.Connect(project))
        {
            throw new ArgumentException("The keys do not reach the reference sine.");
        }

        using var stop = new CancellationTokenSource();
        var threads = options.StartPressure(stop.Token);
        Thread.Sleep(threads.Count > 0 ? 1000 : 200);
        LiveLatency startLive;
        LiveLatency live;
        (TimeSpan? P999, int Samples) liveP999;
        AudioTelemetry before;
        AudioTelemetry telemetry;
        List<long> played;
        double elapsed;
        using var gc = new EngineGcWatch(rig.Supervisor);
        try
        {
            BeginLiveLatencyMeasurement(project.Audio, () => keys.Play(project, 1));
            startLive = project.Audio.LiveLatency;
            before = project.Audio.Telemetry ?? throw new ArgumentException("The engine did not report audio counters.");
            var started = Stopwatch.GetTimestamp();
            project.Evidence.BeginMeasurement();
            played = keys.Play(project, options.Seconds);
            gc.Stop();
            Thread.Sleep(500);
            live = project.Audio.LiveLatency;
            liveP999 = project.Audio.LiveLatencyP999;
            telemetry = project.Audio.Telemetry ?? throw new ArgumentException("The engine stopped reporting audio counters.");
            elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
        }
        finally
        {
            StopPressure(stop, threads);
        }

        var (valid, statuses, peak, reason, audioProblems) = project.Evidence.Snapshot();
        if (!project.Audio.IsRunning || project.Audio.IsOnFallback || project.Audio.Stream != initialStream
            || !project.Audio.GraphProblems.IsEmpty || !project.PluginRunning() || !valid || statuses == 0)
        {
            throw new ArgumentException($"The requested device or depth-1 reference sine did not remain active during the measurement: {reason ?? "stream, graph, plugin, or status unavailable"}.");
        }

        if (played.Count == 0 || live.Count <= startLive.Count || telemetry.Callbacks <= before.Callbacks || peak <= 0)
        {
            throw new ArgumentException("The run did not observe keys, plugin output, and device callbacks.");
        }

        if (startLive.Count > 0)
        {
            report.Notes.Add($"The engine's meter also holds {startLive.Count} warm-up keys (sent to check the input reaches the instrument); its shortest and longest include them.");
        }

        var stream = project.Audio.Stream;
        var actualBuffer = stream?.DeviceBufferFrames ?? 0;
        var sampleRate = stream?.SampleRate ?? SampleRate;
        var periodFrames = actualBuffer > 0 ? actualBuffer : buffer;
        var period = (double)periodFrames / sampleRate * 1000;
        var outputLatency = telemetry.OutputLatency.TotalMilliseconds;
        var liveP999Metrics = LiveP999Metrics(liveP999, outputLatency, period, actualBuffer);
        report.Settings["device-state"] = "no fallback reported during monitoring";
        report.Add(new Metric("audio.device-rate", "Hz", sampleRate));
        report.Add(new Metric("audio.device-buffer", "frames", actualBuffer));
        report.Add(new Metric("audio.buffer-requested", "frames", buffer));
        report.Add(new Metric("audio.callbacks", "callbacks", telemetry.Callbacks - before.Callbacks));
        report.Add(new Metric("audio.callbacks-missing-estimate", "callbacks", Math.Max(0, (long)(elapsed * sampleRate / actualBuffer) - (telemetry.Callbacks - before.Callbacks))));
        report.Add(new Metric("audio.late-callbacks", "callbacks", telemetry.LateRenders - before.LateRenders, Target: 0));
        report.Add(new Metric("audio.gaps", "callbacks", telemetry.Discontinuities - before.Discontinuities, Target: 0));
        report.Add(new Metric("audio.render-faults", "blocks", telemetry.RenderFaults - before.RenderFaults, Target: 0));
        report.Add(new Metric("audio.render-max", "ms", telemetry.RenderMax.TotalMilliseconds));
        report.Add(new Metric("audio.plugin-failed-blocks", "blocks", telemetry.PluginFailedBlocks - before.PluginFailedBlocks, Target: 0));
        report.Add(new Metric("live.audio-problems", "problems", audioProblems, Target: 0));
        report.Add(new Metric("audio.master-peak", "dBFS", Bluestone.Audio.MeterReading.ToDecibels(peak)));
        report.Add(new Metric("audio.period", "ms", period));
        report.Add(new Metric("audio.output-latency", "ms", outputLatency));
        report.Add(new Metric("live.played", "notes", played.Count));
        report.Add(new Metric("live.measured", "notes", live.Count - startLive.Count));
        // The average of this run's keys alone; the shortest and longest are the meter's (warm-up keys included).
        var measured = Math.Max(1, live.Count - startLive.Count);
        var average = ((live.Average.TotalMilliseconds * live.Count) - (startLive.Average.TotalMilliseconds * startLive.Count)) / measured;
        report.Add(new Metric("live.total.average", "ms", average));
        report.Add(new Metric("live.total.min", "ms", live.Min.TotalMilliseconds));
        report.Add(new Metric("live.total.max", "ms", live.Max.TotalMilliseconds));
        report.Add(new Metric("live.added.average", "ms", average - outputLatency - period));
        report.Add(new Metric("live.added.max", "ms", live.Max.TotalMilliseconds - outputLatency - period, Target: actualBuffer > 0 ? Targets.LiveAddedMs : null));
        report.Add(liveP999Metrics.Total);
        report.Add(liveP999Metrics.Added);
        report.Add(liveP999Metrics.Samples);
        report.Add(new Metric("live.depth1-misses", "blocks", telemetry.LiveDeadlineMisses - before.LiveDeadlineMisses, Target: 0));
        report.Add(new Metric("audio.xruns", "xruns", telemetry.Xruns - before.Xruns, Target: 0));
        report.Notes.Add("Callback counters cover the keys and 500 ms delivery tail; snapshots arrive asynchronously, so the missing-callback estimate is not an exact count or a target verdict. render-max is since stream open, including warm-up. Master peak is from engine status messages during the measurement; the reference sine is the only audio source.");
        report.Notes.Add($"Live p99.9 uses the engine's nearest-rank percentile window after warm-up reset; total and added use the same {liveP999.Samples} samples.");
        if (audioProblems > 0)
        {
            report.Notes.Add($"The engine reported an audio problem: {reason}");
        }
        report.Notes.Add(keyInput == "midi" && OperatingSystem.IsWindows()
            ? "On Windows, the live meter starts at WinMM's input-driver timestamp and excludes the sender-to-input hop; it measures input callback to heard time."
            : keyInput == "midi"
                ? "The engine's meter keeps the count, average, shortest, and longest latency from the Core MIDI input timestamp to when its block is heard."
            : "The engine's meter keeps the count, average, shortest, and longest latency, from the key's timestamp (taken here) to when its block is heard: the forwarded path from this process, and any pause here, is included.");
        report.Notes.Add(AddedNote);
        gc.AddTo(report);
        options.Finish(report);
    }

    internal static (Metric Total, Metric Added, Metric Samples) LiveP999Metrics(
        (TimeSpan? P999, int Samples) measurement, double outputLatencyMs, double periodMs, int actualBuffer)
    {
        if (measurement.Samples <= 0 || measurement.P999 is not { } p999)
        {
            throw new ArgumentException("The engine did not report any live p99.9 samples.", nameof(measurement));
        }

        var total = p999.TotalMilliseconds;
        return (
            new Metric("live.total.p999", "ms", total),
            new Metric("live.added.p999", "ms", total - outputLatencyMs - periodMs, Target: actualBuffer > 0 ? Targets.LiveAddedMs : null),
            new Metric("live.p999.samples", "samples", measurement.Samples));
    }

    private static void BeginLiveLatencyMeasurement(EngineAudio audio, Action warmUp)
    {
        _ = WarmLiveP999Samples(
            () => audio.LiveLatencyP999,
            warmUp,
            TimeSpan.FromSeconds(5));
        if (!audio.BeginLiveLatencyMeasurement())
        {
            throw new ArgumentException("The engine did not accept the live p99.9 measurement reset.");
        }

        var deadline = Stopwatch.GetTimestamp() + (5L * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            var current = audio.LiveLatencyP999;
            if (current.Samples == 0 && current.P999 is null)
            {
                return;
            }

            Thread.Sleep(10);
        }

        throw new ArgumentException("The engine did not report the live p99.9 warm-up reset before measurement.");
    }

    internal static (TimeSpan? P999, int Samples) WarmLiveP999Samples(
        Func<(TimeSpan? P999, int Samples)> readSamples,
        Action warmUp,
        TimeSpan timeout)
    {
        var warmup = readSamples();
        if (warmup.Samples <= 0 || warmup.P999 is null)
        {
            warmUp();
            var warmupDeadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
            while (Stopwatch.GetTimestamp() < warmupDeadline)
            {
                warmup = readSamples();
                if (warmup.Samples > 0 && warmup.P999 is not null)
                {
                    break;
                }

                Thread.Sleep(10);
            }

            if (warmup.Samples <= 0 || warmup.P999 is null)
            {
                throw new ArgumentException("The engine did not report live p99.9 samples after key warm-up.");
            }
        }
        return warmup;
    }

    /// <summary>Keys into the monitored reference sine, heard through a looped-back device (BlackHole) and captured here.</summary>
    public static void Loopback(ProbeOptions options)
    {
        if (!AudioDevices.IsAvailable(out var problem))
        {
            Console.WriteLine(problem);
            return;
        }

        var buffer = options.Int("--buffer", 128);
        var host = options.OutputHost();
        var wanted = ProbeOptions.Option(options.Args, "--device") ?? (host is null ? "BlackHole 2ch" : null);
        var outputs = AudioDevices.List().Where(d => host is null || d.Host.Equals(host, StringComparison.OrdinalIgnoreCase)).ToArray();
        var inputs = AudioDevices.ListInputs().Where(d => host is null || d.Host.Equals(host, StringComparison.OrdinalIgnoreCase)).ToArray();
        var output = wanted is null
            ? outputs.FirstOrDefault(d => d.IsDefault) ?? outputs.FirstOrDefault()
            : outputs.FirstOrDefault(d => d.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        var inputName = ProbeOptions.Option(options.Args, "--input-device") ?? output?.Name ?? string.Empty;
        var input = inputs.FirstOrDefault(d => d.Name.Equals(inputName, StringComparison.OrdinalIgnoreCase));
        if (output is null || input is null)
        {
            Console.WriteLine($"Skipped: the loopback needs an output and an input called '{wanted}' (BlackHole 2ch, say); found outputs {string.Join(", ", outputs.Select(d => d.Name))}.");
            return;
        }

        var (path, build) = ResolveEngine(options);
        var settings = Settings(options, path, build);
        settings["device"] = output.Name;
        settings["input-device"] = input.Name;
        settings["buffer"] = Requested(buffer);
        settings["queue"] = "0 (direct)";
        var keyInput = LiveInput(options);
        var report = new TimingReport("engine-audio-loopback", settings);
        report.Machine.WarnIfBusy();
        Console.WriteLine($"Engine audio loopback ({build}): out {output.Name}, in {input.Name}; {Requested(buffer)} frames requested, direct; pressure {settings["pressure"]}; {options.Seconds} s");

        using var rig = Rig.Create(path, testAudio: false);
        using var keys = KeySource.Create(keyInput);
        using var project = AudioProject.Create(rig, clips: 0, notes: false, keys.Providers);
        rig.Start();
        project.Open(output.Id, buffer, report, host);
        if (!project.Monitor() || !keys.Connect(project))
        {
            throw new ArgumentException("The reference sine is not played at depth 1, or the keys do not reach it.");
        }

        var onsets = new BoundedOnsets(EngineLimits.MaxLiveModelSamples);
        using var capture = AudioInput.Open(
            onsets.Capture,
            input.Id,
            SampleRate,
            buffer,
            host: host);
        capture.Start();
        Thread.Sleep(300);

        using var stop = new CancellationTokenSource();
        var threads = options.StartPressure(stop.Token);
        Thread.Sleep(threads.Count > 0 ? 1000 : 200);
        using var gc = new EngineGcWatch(rig.Supervisor);
        using var beginTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var stopsBeforeCapture = rig.Supervisor.Stops.Length;
        long captureId;
        try
        {
            captureId = project.Audio.BeginLiveModelCaptureAsync(beginTimeout.Token).GetAwaiter().GetResult();
        }
        catch (InvalidOperationException ex) when (rig.Supervisor.Stops is var stops && stops.Length > stopsBeforeCapture)
        {
            var engineStop = stops[^1];
            throw new InvalidOperationException(
                $"{ex.Message} Engine stop: {engineStop.Reason}: {engineStop.Detail} (pid {engineStop.ProcessId?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}).",
                ex);
        }

        var played = keys.Play(project, options.Seconds);
        gc.Stop();
        Thread.Sleep(300);
        capture.Stop();
        StopPressure(stop, threads);
        using var endTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var modelCapture = project.Audio.EndLiveModelCaptureAsync(captureId, endTimeout.Token).GetAwaiter().GetResult();

        var captured = onsets.Snapshot();
        var pairing = PairLoopbackOnsets(modelCapture.Samples, captured.Timestamps, Stopwatch.Frequency / 20);
        var errors = pairing.Matches.Select(match => Ms(match.CapturedTimestamp - match.ModeledHeardTimestamp)).ToArray();
        var totals = pairing.Matches.Select(match => Ms(match.CapturedTimestamp - match.InputTimestamp)).ToArray();
        var modelError = LoopbackModelErrorMetric(errors);
        var signedModelError = Distribution.Of(errors);

        var telemetry = project.Telemetry();
        var stream = project.Audio.Stream;
        var actualBuffer = stream?.DeviceBufferFrames ?? 0;
        var sampleRate = stream?.SampleRate ?? SampleRate;
        var periodFrames = actualBuffer > 0 ? actualBuffer : buffer;
        var period = (double)periodFrames / sampleRate * 1000;
        var outputLatency = telemetry.OutputLatency.TotalMilliseconds;
        var inputStatus = capture.Status;
        var inputLatency = inputStatus.InputLatency.TotalMilliseconds;
        report.Add(new Metric("audio.period", "ms", period));
        report.Add(new Metric("audio.device-buffer", "frames", actualBuffer));
        report.Add(new Metric("audio.output-latency", "ms", outputLatency));
        report.Add(new Metric("audio.input-latency", "ms", inputLatency));
        report.Add(new Metric("audio.input-overruns", "overruns", inputStatus.Overruns, Target: 0));
        report.Add(new Metric("audio.input-oversized-blocks", "blocks", inputStatus.OversizedBlocks, Target: 0));
        report.Add(new Metric("loopback.keys", "keys", played.Count));
        report.Add(new Metric("loopback.model-events", "events", modelCapture.Samples.Length));
        report.Add(new Metric("loopback.model-record-overflow", "events", modelCapture.Overflow, Target: 0));
        report.Add(new Metric("loopback.capture-onset-overflow", "onsets", captured.Overflow, Target: 0));
        report.Add(new Metric("loopback.unmatched-modeled", "events", pairing.UnmatchedModeled, Target: 0));
        report.Add(new Metric("loopback.unmatched-captured", "onsets", pairing.UnmatchedCaptured, Target: 0));
        report.Add(modelError);
        report.Add(new Metric("loopback.total", "ms", Distribution: Distribution.Of(totals)));
        report.Add(new Metric("loopback.added", "ms", Distribution: Distribution.Of(totals.Select(t => t - outputLatency - period)), Target: actualBuffer > 0 ? Targets.LiveAddedMs : null));
        if (errors.Length > 0)
        {
            report.Add(new Metric("loopback.model-error-spread", "ms", errors.Max() - errors.Min(), Target: 0.5));
            report.Add(new Metric("loopback.model-error-offset", "ms", Math.Abs(signedModelError.P50), Target: 0.5));
        }

        report.Notes.Add(AddedNote);
        report.Notes.Add("model-error is the absolute difference between the captured onset timestamp and the exact modeled-heard Stopwatch timestamp recorded at the live input node; it does not subtract input latency again. The capture timestamp has already removed the input's reported latency. Each onset and model event is paired at most once within 50 ms. total is captured onset time less the input timestamp recorded with the same model event.");
        gc.AddTo(report);
        options.Finish(report);
    }

    internal static LoopbackPairing PairLoopbackOnsets(
        ImmutableArray<LiveModelSample> modeled,
        IReadOnlyList<long> capturedTimestamps,
        long toleranceTicks)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(toleranceTicks);
        var models = (modeled.IsDefault ? [] : modeled).OrderBy(sample => sample.ModeledHeardTimestamp).ToArray();
        var captured = capturedTimestamps.Order().ToArray();
        var matches = ImmutableArray.CreateBuilder<LoopbackMatch>(Math.Min(models.Length, captured.Length));
        var unmatchedCaptured = 0;
        var next = 0;
        foreach (var model in models)
        {
            var lower = model.ModeledHeardTimestamp - toleranceTicks;
            var upper = model.ModeledHeardTimestamp + toleranceTicks;
            while (next < captured.Length && captured[next] < lower)
            {
                unmatchedCaptured++;
                next++;
            }

            if (next == captured.Length || captured[next] >= upper)
            {
                continue;
            }

            var selected = next;
            var bestDistance = Distance(captured[selected], model.ModeledHeardTimestamp);
            for (var candidate = next + 1; candidate < captured.Length && captured[candidate] < upper; candidate++)
            {
                var distance = Distance(captured[candidate], model.ModeledHeardTimestamp);
                if (distance < bestDistance)
                {
                    selected = candidate;
                    bestDistance = distance;
                }
            }

            unmatchedCaptured += selected - next;
            matches.Add(new LoopbackMatch(model.InputTimestamp, model.ModeledHeardTimestamp, captured[selected]));
            next = selected + 1;
        }

        unmatchedCaptured += captured.Length - next;
        var matched = matches.Count;
        return new LoopbackPairing(matches.ToImmutable(), models.Length - matched, unmatchedCaptured);

        static long Distance(long left, long right) => left >= right ? left - right : right - left;
    }

    internal static Metric LoopbackModelErrorMetric(IEnumerable<double> signedErrors) =>
        new("loopback.model-error", "ms", Distribution: Distribution.Of(signedErrors.Select(Math.Abs)), Target: 0.5) { RequiresSamples = true };

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    internal readonly record struct LoopbackMatch(long InputTimestamp, long ModeledHeardTimestamp, long CapturedTimestamp);

    internal readonly record struct LoopbackPairing(ImmutableArray<LoopbackMatch> Matches, int UnmatchedModeled, int UnmatchedCaptured);

    internal sealed class BoundedOnsets(int capacity)
    {
        private const float OnsetThreshold = 0.02f;
        private const float QuietThreshold = 0.005f;
        private readonly long[] _timestamps = new long[capacity];
        private int _count;
        private long _overflow;
        private bool _above;
        private int _quietFrames;

        internal long Overflow => Interlocked.Read(ref _overflow);

        internal void Capture(ReadOnlySpan<float> samples, int frames, int channels, in AudioCaptureBlock block)
        {
            for (var i = 0; i < frames; i++)
            {
                var amplitude = Math.Abs(samples[i * channels]);
                if (!_above && amplitude >= OnsetThreshold)
                {
                    var index = _count;
                    if (index < _timestamps.Length)
                    {
                        _timestamps[index] = block.CapturedTimestamp + (i * Stopwatch.Frequency / block.SampleRate);
                        Volatile.Write(ref _count, index + 1);
                    }
                    else
                    {
                        Interlocked.Increment(ref _overflow);
                    }

                    _above = true;
                    _quietFrames = 0;
                }
                else if (_above)
                {
                    _quietFrames = amplitude < QuietThreshold ? _quietFrames + 1 : 0;
                    if (_quietFrames >= block.SampleRate / 200)
                    {
                        _above = false;
                        _quietFrames = 0;
                    }
                }
            }
        }

        internal (long[] Timestamps, long Overflow) Snapshot()
        {
            var count = Volatile.Read(ref _count);
            var timestamps = new long[count];
            Array.Copy(_timestamps, timestamps, count);
            return (timestamps, Overflow);
        }
    }

    // What the added figures mean, for every live report.
    private const string AddedNote =
        "added = key-to-heard less the device's reported output latency and one buffer period (ADR 0043's definition). A key arrives at a random moment and waits for the next callback, between none and a whole period, half on average, so a key that adds nothing comes out between minus one period and zero, about minus half a period on average (-1.3 ms at 128 frames at 48 kHz). The target judges the largest: what Bluestone adds beyond the device and the buffer.";

    // --live-input: MIDI from another process through a Core MIDI source (default on macOS), or forwarded from this one.
    private static string LiveInput(ProbeOptions options)
    {
        var input = ProbeOptions.Option(options.Args, "--live-input") ?? (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() ? "midi" : "forwarded");
        return input switch
        {
            "midi" when OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() => "midi",
            "midi" => throw new ArgumentException("--live-input midi needs Core MIDI or WinMM; use --live-input forwarded."),
            "forwarded" => "forwarded",
            _ => throw new ArgumentException("--live-input is midi or forwarded."),
        };
    }

    // An executable may be NativeAOT or a JIT app host; the engine's own JIT count settles it once it reports (a run that
    // ends before then keeps this label).
    private const string Unconfirmed = "unconfirmed";

    /// <summary>
    /// The period a device run is judged against: the callback size the device actually negotiated, not the size
    /// requested (a WASAPI shared-mode device can give 480 frames for any request). Null when the device did not say,
    /// so no render or missing-callback target applies.
    /// </summary>
    internal static (double? PeriodMs, long? ExpectedCallbacks) DevicePeriod(AudioStreamInfo stream, double seconds) =>
        stream.DeviceBufferFrames > 0 && stream.SampleRate > 0
            ? ((double)stream.DeviceBufferFrames / stream.SampleRate * 1000, (long)(seconds * stream.SampleRate / stream.DeviceBufferFrames))
            : (null, null);

    internal static string Requested(int buffer) => buffer == AudioSettings.Automatic ? "automatic" : buffer.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The engine to measure: <c>--engine-path</c>, else the NativeAOT build in <c>src/dotnet/artifacts/engine-aot</c>,
    /// else the JIT build beside the probes (with a printed note).
    /// </summary>
    internal static (string Path, string Build) ResolveEngine(ProbeOptions options)
    {
        var name = OperatingSystem.IsWindows() ? "Bluestone.Engine.exe" : "Bluestone.Engine";
        if (ProbeOptions.Option(options.Args, "--engine-path") is { } given)
        {
            var full = Path.GetFullPath(given);
            if (Directory.Exists(full))
            {
                full = Path.Combine(full, name);
            }

            return File.Exists(full)
                ? (full, full.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? "JIT" : Unconfirmed)
                : throw new ArgumentException($"--engine-path: there is no engine at {full}.");
        }

        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var published = Path.Combine(directory.FullName, "src", "dotnet", "artifacts", "engine-aot", name);
            if (File.Exists(published))
            {
                return (published, Unconfirmed);
            }
        }

        var beside = Path.Combine(AppContext.BaseDirectory, name);
        Console.WriteLine("NOTE: no NativeAOT engine found (--engine-path, or src/dotnet/artifacts/engine-aot); measuring the JIT build beside the probes, which is not the shipping configuration.");
        return (beside, "JIT");
    }

    private static Dictionary<string, string> Settings(ProbeOptions options, string path, string build)
    {
        if (options.Isolate)
        {
            throw new ArgumentException("--isolate does not apply with --engine: the engine is the separate process.");
        }

        var settings = options.BaseSettings();
        settings["isolation"] = "engine process";
        settings["engine"] = build;
        settings["engine-path"] = path;
        settings["pressure"] = $"{options.Pressure} (in the probe, as Bluestone)";
        return settings;
    }

    private static void StopPressure(CancellationTokenSource stop, List<Thread> threads)
    {
        stop.Cancel();
        foreach (var thread in threads)
        {
            thread.Join();
        }
    }

    // Keys on the monitored track at random moments 100–250 ms apart, each released after 40 ms; their timestamps.
    private static List<long> Keys(AudioProject project, int seconds)
    {
        var random = new Random(8);
        var times = new List<long>();
        var channel = MidiChannel.FromIndex(0);
        var until = Stopwatch.GetTimestamp() + (seconds * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < until)
        {
            var note = new NoteNumber(60 + random.Next(12));
            var now = Stopwatch.GetTimestamp();
            project.Controller.Live.Post(project.Synth, ChannelMessage.NoteOn(channel, note, new Velocity(127)), Stopwatch.GetElapsedTime(0, now));
            times.Add(now);
            Thread.Sleep(40);
            project.Controller.Live.Post(project.Synth, ChannelMessage.NoteOff(channel, note, Velocity.DefaultRelease), SystemMonotonicClock.Instance.Now);
            Thread.Sleep(60 + random.Next(150));
        }

        return times;
    }

    /// <summary>
    /// Where the keys of the live probes come from: forwarded from this process (the computer keyboard's path), or a
    /// child process's virtual Core MIDI source that the engine opens as an input (a MIDI keyboard's path).
    /// </summary>
    private sealed class KeySource : IDisposable
    {
        private readonly Process? _process;
        private readonly IMidiEndpointProvider? _provider;
        private EndpointDescriptor? _source;

        private KeySource(Process? process, IMidiEndpointProvider? provider)
        {
            _process = process;
            _provider = provider;
        }

        /// <summary>Endpoint provider the project lists for the source.</summary>
        public IMidiEndpointProvider[] Providers => _provider is null ? [] : [_provider];

        public static KeySource Create(string input)
        {
            if (input != "midi" || (!OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows()))
            {
                return new KeySource(null, null);
            }

            var process = ProbeOptions.StartSelf(["--midi-keys"], redirect: true);
            if (process.StandardOutput.ReadLine() != "ready")
            {
                throw new InvalidOperationException("The MIDI key process did not start.");
            }

            IMidiEndpointProvider provider = OperatingSystem.IsMacOS()
                ? new Platform.CoreMidi.CoreMidiProvider(SystemMonotonicClock.Instance, "Bluestone engine probe keys")
                : new Platform.Windows.WinMmProvider(SystemMonotonicClock.Instance);
            return new KeySource(process, provider);
        }

        /// <summary>Makes the engine open the source and play it on the thru track; checks that keys are heard.</summary>
        public bool Connect(AudioProject project)
        {
            if (_provider is null)
            {
                return true;
            }

            var sourceName = OperatingSystem.IsWindows() ? WinMmMidiKeys.SourceName : MidiKeysSource;
            for (var attempt = 0; attempt < 50 && _source is null; attempt++)
            {
                _source = _provider.GetEndpoints().FirstOrDefault(e => e.DisplayName == sourceName && e.Direction == EndpointDirection.Input);
                Thread.Sleep(_source is null ? 100 : 0);
            }

            if (_source is not { } source)
            {
                Console.WriteLine($"MIDI input '{sourceName}' did not appear.");
                return false;
            }

            project.Controller.SelectInputs([source.Id]);
            for (var attempt = 0; attempt < 5; attempt++)
            {
                project.Controller.RefreshAsync().GetAwaiter().GetResult();
                var before = project.Audio.LiveLatency.Count;
                Play(project, 1);
                Thread.Sleep(300);
                if (project.Audio.LiveLatency.Count > before)
                {
                    return true;
                }
            }

            Console.WriteLine("Keys from the MIDI input did not reach the instrument in the engine.");
            return false;
        }

        /// <summary>Plays keys for <paramref name="seconds"/>; returns when each went down, on the Stopwatch clock.</summary>
        public List<long> Play(AudioProject project, int seconds)
        {
            if (_process is not { } process)
            {
                return Keys(project, seconds);
            }

            process.StandardInput.WriteLine(string.Create(CultureInfo.InvariantCulture, $"play {seconds}"));
            process.StandardInput.Flush();
            var times = new List<long>();
            while (process.StandardOutput.ReadLine() is { } line && line != "done")
            {
                if (line.StartsWith("key ", StringComparison.Ordinal))
                {
                    times.Add(long.Parse(line[4..], CultureInfo.InvariantCulture));
                }
            }

            return times;
        }

        public void Dispose()
        {
            if (_process is { } process)
            {
                process.StandardInput.WriteLine("stop");
                process.StandardInput.Flush();
                process.WaitForExit(5000);
                process.Dispose();
            }

            _provider?.Dispose();
        }
    }

    /// <summary>The engine and Bluestone's MIDI client, as the app composes them with BLUESTONE_ENGINE=1.</summary>
    internal sealed class Rig : IDisposable
    {
        private readonly List<string> _temporaryDirectories = [];
        private bool _stopped;

        private Rig(string path, bool testAudio)
        {
            Supervisor = new EngineSupervisor(new EngineSupervisorOptions { EnginePath = path, AllowTestCommands = testAudio, TestAudio = testAudio }, new ActivityLog());
            Playback = new EnginePlayback(Supervisor, new EnginePlaybackOptions { IsEngineEndpoint = e => e.Id.Provider is "coremidi" or "winmm" or "alsa" });
        }

        public EngineSupervisor Supervisor { get; }

        public EnginePlayback Playback { get; }

        /// <summary>The clients, attached; the engine starts with <see cref="Start"/>, after every client is attached.</summary>
        public static Rig Create(string path, bool testAudio) => new(path, testAudio);

        public void Start()
        {
            Supervisor.StartAsync().GetAwaiter().GetResult();
            if (Supervisor.State != EngineState.Ready)
            {
                throw new InvalidOperationException($"The engine did not start: {string.Join("; ", Supervisor.Stops.Select(s => s.Detail))}");
            }
        }

        public void OwnTemporaryDirectory(string path) => _temporaryDirectories.Add(path);

        public void Stop()
        {
            if (!_stopped)
            {
                _stopped = true;
                Supervisor.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }

        public void Dispose()
        {
            Stop();
            Playback.Dispose();
            foreach (var directory in _temporaryDirectories)
            {
                try
                {
                    Directory.Delete(directory, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Could not remove engine probe directory '{directory}': {ex.Message}");
                }
            }
        }
    }

    /// <summary>A virtual Core MIDI destination in a child process for the engine to play to (macOS), or none.</summary>
    private sealed class Sink : IDisposable
    {
        private readonly Process? _process;
        private readonly IDisposable? _provider;

        private Sink(Process? process, IDisposable? provider, EndpointDescriptor? endpoint)
        {
            _process = process;
            _provider = provider;
            Endpoint = endpoint;
        }

        public EndpointDescriptor? Endpoint { get; }

        public static Sink Open(TimingReport report)
        {
            if (!OperatingSystem.IsMacOS())
            {
                report.Notes.Add("No Core MIDI here: the engine plays to an output forwarded to the probe.");
                return new Sink(null, null, null);
            }

            var file = Path.Combine(Path.GetFullPath(ProbeOptions.DefaultReportDirectory), $"engine-midi-sink-{Environment.ProcessId}.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var process = ProbeOptions.StartSelf(["--midi-sink", file], redirect: true);
            if (process.StandardOutput.ReadLine() != "ready")
            {
                throw new InvalidOperationException("The MIDI sink process did not start.");
            }

            var provider = new Platform.CoreMidi.CoreMidiProvider(SystemMonotonicClock.Instance, "Bluestone engine probe");
            for (var attempt = 0; attempt < 50; attempt++)
            {
                if (provider.GetEndpoints().FirstOrDefault(e => e.DisplayName == SinkName && e.Direction == EndpointDirection.Output) is { } found)
                {
                    return new Sink(process, provider, found);
                }

                Thread.Sleep(100);
            }

            throw new InvalidOperationException($"Core MIDI endpoint '{SinkName}' did not appear.");
        }

        public void Dispose()
        {
            if (_process is { } process)
            {
                process.StandardInput.WriteLine("stop");
                process.StandardInput.Flush();
                process.WaitForExit(5000);
                if (process.StartInfo.ArgumentList is [.., var file] && File.Exists(file))
                {
                    File.Delete(file);
                }

                process.Dispose();
            }

            _provider?.Dispose();
        }
    }

    /// <summary>
    /// A project played through the engine: clips on channels that go through a bus, and a track playing the reference
    /// sine in a real worker; the playback controller, plugin bridge, and audio client as the app composes them.
    /// </summary>
    internal sealed class AudioProject : IDisposable
    {
        private readonly PluginHostManager _plugins;
        private readonly EndpointDirectory _endpoints;
        private readonly string _files;

        private AudioProject(Rig rig, string files, IMidiEndpointProvider[] providers)
        {
            _files = files;
            _plugins = new PluginHostManager(new PluginHostOptions { DataDirectory = Path.Combine(files, "plugins") });
            _endpoints = new EndpointDirectory(providers);
            Controller = new PlaybackController(Session, _endpoints, ProfileCatalog.Empty, rig.Playback);
            Devices = new PluginDeviceHost(_plugins, Session, [Sine], SampleRate, 256);
            Controller.UseDevices(Devices.Extend(DeviceCatalog.BuiltIn));
            Controller.Live.UsePlugins(Devices.InstanceOf);
            Audio = new EngineAudio(rig.Supervisor, Controller, Session, Devices.InstanceOf, format => Devices.SetFormatAsync(format.SampleRate, format.BlockFrames), new EngineAudioOptions { GraphDirectory = Path.Combine(files, "graphs") });
            rig.Supervisor.Attach(Evidence);
            Rig = rig;
        }

        public Rig Rig { get; }

        public ProjectSession Session { get; } = new();

        public PlaybackController Controller { get; }

        public PluginDeviceHost Devices { get; }

        public EngineAudio Audio { get; }

        public LiveEvidence Evidence { get; } = new();

        public TrackId Synth { get; private set; }

        public static AudioProject Create(Rig rig, int clips, bool notes, params IMidiEndpointProvider[] providers)
        {
            // Unique per run in case cleanup after an earlier failed run left files behind.
            var files = Path.Combine(Path.GetFullPath(ProbeOptions.DefaultReportDirectory), $"engine-probe-{Environment.ProcessId}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(files);
            rig.OwnTemporaryDirectory(files);
            var project = new AudioProject(rig, files, providers);
            project.Build(clips, notes);
            return project;
        }

        // Engine status messages are delivered off the audio thread. Latch invalid device state and retain audio problems.
        public sealed class LiveEvidence : IEngineClient
        {
            private readonly Lock _gate = new();
            private bool _armed;
            private bool _valid = true;
            private int _statuses;
            private int _audioProblems;
            private float _peak;
            private AudioStreamInfo? _stream;
            private string? _reason;

            public void Arm(AudioStreamInfo stream)
            {
                lock (_gate)
                {
                    _stream = stream;
                    _valid = true;
                    _statuses = 0;
                    _audioProblems = 0;
                    _peak = 0;
                    _reason = null;
                    _armed = true;
                }
            }

            public void BeginMeasurement()
            {
                lock (_gate)
                {
                    _peak = 0;
                    _statuses = 0;
                }
            }

            public (bool Valid, int Statuses, float Peak, string? Reason, int AudioProblems) Snapshot()
            {
                lock (_gate)
                {
                    return (_valid, _statuses, _peak, _reason, _audioProblems);
                }
            }

            public void Connected(IEngineLink link, bool restarted)
            {
                if (restarted)
                {
                    lock (_gate)
                    {
                        if (_armed)
                        {
                            _valid = false;
                            _reason ??= "engine restarted";
                        }
                    }
                }
            }

            public void Received(IEngineLink link, EngineMessage message)
            {
                lock (_gate)
                {
                    if (!_armed)
                    {
                        return;
                    }

                    switch (message)
                    {
                        case AudioStatus status:
                            _statuses++;
                            if (status.Counters.LatencyFrames != 0 || status.Counters.QueuedFrames != 0)
                            {
                                _valid = false;
                                _reason ??= $"graph latency {status.Counters.LatencyFrames} frames, queue {status.Counters.QueuedFrames} frames";
                            }

                            _peak = Math.Max(_peak, Math.Max(status.Master.PeakLeft, status.Master.PeakRight));
                            break;
                        case AudioDeviceStatus device:
                            if (device.State != AudioDeviceState.Running
                                || device.SampleRate != _stream!.SampleRate
                                || device.DeviceBufferFrames != _stream.DeviceBufferFrames
                                || device.BlockFrames != _stream.BlockFrames
                                || device.QueuedFrames != 0)
                            {
                                _valid = false;
                                _reason ??= $"device state {device.State}, rate {device.SampleRate}, buffer {device.DeviceBufferFrames}, block {device.BlockFrames}, queue {device.QueuedFrames}";
                            }

                            break;
                        case EngineProblem { Area: EngineProblemArea.Audio } problem:
                            _audioProblems++;
                            _reason ??= problem.Message;
                            break;
                    }
                }
            }

            public void Disconnected(IEngineLink link)
            {
                lock (_gate)
                {
                    if (_armed)
                    {
                        _valid = false;
                        _reason ??= "engine disconnected";
                    }
                }
            }
        }

        /// <summary>Opens the device in the engine, in direct mode, and waits for the graph to play; throws when it did not, so the run fails instead of passing untested.</summary>
        public void Open(string? deviceId, int buffer, TimingReport report, string? host)
        {
            Devices.SyncAsync(Session.Project).GetAwaiter().GetResult();
            Controller.RefreshAsync().GetAwaiter().GetResult();
            Audio.Start(new AudioSettings(true, deviceId, SampleRate, buffer) { EngineQueuedFrames = 0, Host = host });
            if (!Wait(() => Audio.IsRunning, TimeSpan.FromSeconds(10)))
            {
                throw new ArgumentException($"The engine did not open the device: {Audio.Problem}");
            }

            if (Audio.IsOnFallback)
            {
                throw new ArgumentException($"The requested device fell back: {Audio.Problem}");
            }

            // Plugins follow the stream's rate; the graph is described for it once they run.
            if (!Wait(() => Devices.InstanceOf(Session.Project.ChainOf(Synth)!.Devices[0].Id) is { Status.State: PluginInstanceState.Running } instance
                    && (int)instance.Request.SampleRate == Audio.Stream?.SampleRate, TimeSpan.FromSeconds(20)))
            {
                throw new ArgumentException("The reference sine did not start at the device's rate.");
            }

            Audio.Rebuild();
            if (!Wait(() => Audio.PlayingGraph >= Audio.DescribedGraph && Audio.GraphProblems.IsEmpty, TimeSpan.FromSeconds(10)))
            {
                throw new ArgumentException($"The engine did not play the graph: {string.Join("; ", Audio.GraphProblems)}");
            }

            report.Settings["device-rate"] = Audio.Stream!.SampleRate.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Makes the synth track the thru track: the engine plays its instrument at depth 1. Whether it did.</summary>
        public bool Monitor()
        {
            Controller.SetThruTrack(Synth);
            Audio.Rebuild();
            return Wait(() => Audio.PlayingGraph >= Audio.DescribedGraph && Audio.GraphProblems.IsEmpty && Audio.Stream?.LatencyFrames == 0, TimeSpan.FromSeconds(10));
        }

        public bool PluginRunning() => Devices.InstanceOf(Session.Project.ChainOf(Synth)!.Devices[0].Id) is { Status.State: PluginInstanceState.Running };

        public void OpenRouteChurn(LeaseTimingProbe.RouteChurn route, int rate, int frames) => route.Open(_plugins, rate, frames);

        public void Republish()
        {
            var old = Audio.PlayingGraph;
            Audio.Rebuild();
            if (!Wait(() => Audio.PlayingGraph > old && Audio.PlayingGraph >= Audio.DescribedGraph && Audio.GraphProblems.IsEmpty, TimeSpan.FromSeconds(10)))
            {
                throw new InvalidOperationException("No accepted replacement graph was reported.");
            }
        }

        public TimeSpan CrashAndRestartWorker()
        {
            var device = Session.Project.ChainOf(Synth)!.Devices[0].Id;
            var instance = Devices.InstanceOf(device) ?? throw new InvalidOperationException("The probe does not own a synth instance.");
            var pid = instance.WorkerProcessId ?? throw new InvalidOperationException("The probe synth has no worker.");
            using var worker = Process.GetProcessById(pid);
            var began = Stopwatch.GetTimestamp();
            worker.Kill();
            if (!Wait(() => instance.Status.State == PluginInstanceState.Unavailable, TimeSpan.FromSeconds(10)))
            {
                throw new InvalidOperationException("The probe did not observe its worker crash.");
            }

            if (!Devices.RestartAsync(device).WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult()
                || !PluginRunning() || instance.WorkerProcessId is not { } newPid || newPid == pid)
            {
                throw new InvalidOperationException("The probe worker did not come back in a new process.");
            }

            Republish();
            return Stopwatch.GetElapsedTime(began);
        }

        public AudioTelemetry Telemetry() => Wait(() => Audio.Telemetry is not null, TimeSpan.FromSeconds(5)) ? Audio.Telemetry!.Value : default;

        public void Dispose()
        {
            Audio.Dispose();
            Controller.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Devices.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _plugins.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _endpoints.Dispose();
        }

        private static bool Wait(Func<bool> condition, TimeSpan timeout)
        {
            var until = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
            while (!condition())
            {
                if (Stopwatch.GetTimestamp() > until)
                {
                    return false;
                }

                Thread.Sleep(20);
            }

            return true;
        }

        private void Build(int clips, bool notes)
        {
            var (project, synth) = BuildProject(Session.Project, _files, clips, notes);
            Synth = synth;
            Session.Execute(new ProjectCommand("Probe project", _ => project));
        }

        internal static (Project Project, TrackId Synth) BuildProject(Project original, string files, int clips, bool notes)
        {
            var ppqn = new Ppqn(480);
            var tracks = new List<Track>();
            var connections = new List<SignalConnection>();
            var bus = Track.Create("Bus", TrackRole.Group).WithAudioStrip(new AudioStrip { GainDecibels = -6 });
            // Clips play quietly; a live-only project stays loud enough for the loopback to find each key's onset.
            tracks.Add(bus);
            connections.Add(SignalConnection.Create(SignalKind.Audio, SignalNode.Track(bus.Id), SignalNode.Master));
            for (var i = 0; i < clips; i++)
            {
                var file = Path.Combine(files, $"clip-{i}.wav");
                using (var writer = new WaveFileWriter(file, SampleRate, 2))
                {
                    var samples = new float[SampleRate * 2 * 2];
                    for (var f = 0; f < SampleRate * 2; f++)
                    {
                        samples[2 * f] = samples[(2 * f) + 1] = (float)(0.2 * Math.Sin(2 * Math.PI * 220 * (i + 1) * f / SampleRate));
                    }

                    writer.Write(samples);
                }

                var clip = new AudioClip(ClipId.New(), Tick.Zero, new TickSpan(480 * 2 * 8), TickSpan.Zero, new AudioSource(file, SampleRate * 2, SampleRate, 2))
                {
                    Loop = new ClipLoop(Tick.Zero, new TickSpan(480 * 4)),
                };
                var track = Track.Create($"Clip {i + 1}", TrackRole.Audio).WithClip(clip).WithGroup(bus.Id)
                    .WithAudioStrip(new AudioStrip { Pan = (i % 3) - 1 });
                tracks.Add(track);
                connections.Add(SignalConnection.Create(SignalKind.Audio, SignalNode.Track(track.Id), SignalNode.Track(bus.Id)));
            }

            // 120 BPM, 960 ticks a second: an eighth note every quarter second while the loop plays.
            var events = notes
                ? Enumerable.Range(0, 32).Select(n => (TrackEvent)new NoteEvent(new Tick(n * 240), new TickSpan(200), MidiChannel.FromIndex(0), new NoteNumber(57 + (n % 12)), new Velocity(100))).ToArray()
                : [];
            var synth = Track.FromEvents(TrackId.New(), "Synth", events).WithAudioStrip(AudioStrip.Default).WithGroup(bus.Id);
            tracks.Add(synth);
            connections.Add(SignalConnection.Create(SignalKind.Audio, SignalNode.Track(synth.Id), SignalNode.Track(bus.Id)));
            var project = original with
            {
                Sequence = new Sequence(TempoMap.Constant(ppqn, Tempo.Default), MeterMap.Constant(ppqn, TimeSignature.CommonTime), [.. tracks], []),
                MasterStrip = new AudioStrip { GainDecibels = clips > 0 ? -24 : 0 },
                Connections = [.. connections],
            };
            project = project.WithChain(DeviceChain.Create(ChainOwner.ForTrack(synth.Id)) with { Devices = [DeviceInstance.Create(PluginDeviceHost.DefinitionOf(Sine).ToReference())] });
            return (project, synth.Id);
        }
    }

    /// <summary>The engine's collections, pauses, and allocations over a measurement, from its heartbeats.</summary>
    private sealed class EngineGcWatch : IDisposable
    {
        private readonly EngineSupervisor _supervisor;

        // This process, which plays Bluestone's role: a pause here delays what it forwards to the engine.
        private readonly GcWatch _probe = new();
        private readonly Lock _gate = new();
        private readonly List<double> _pauses = [];
        private readonly long _started = Stopwatch.GetTimestamp();
        private EngineTelemetry? _first;
        private EngineTelemetry? _last;
        private bool _stopped;

        public EngineGcWatch(EngineSupervisor supervisor)
        {
            _supervisor = supervisor;
            _first = supervisor.Telemetry;
            supervisor.TelemetryReceived += OnTelemetry;
        }

        public void Stop()
        {
            lock (_gate)
            {
                _stopped = true;
            }
        }

        public void AddTo(TimingReport report)
        {
            EngineTelemetry first, last;
            List<double> pauses;
            lock (_gate)
            {
                first = _first ?? default;
                last = _last ?? first;
                pauses = [.. _pauses];
            }

            var elapsed = Math.Max(1e-3, Stopwatch.GetElapsedTime(_started).TotalSeconds);
            report.Add(new Metric("engine.gc.collections", "collections", last.Collections - first.Collections));
            report.Add(new Metric("engine.gc.pause-total", "ms", (last.PauseTotal - first.PauseTotal).TotalMilliseconds));
            report.Add(new Metric("engine.gc.pause", "ms", Distribution: Distribution.Of(pauses), Target: 1.0));
            report.Add(new Metric("engine.allocated", "KB/s", (last.AllocatedBytes - first.AllocatedBytes) / 1024.0 / elapsed));
            report.Add(new Metric("engine.working-set", "MB", last.WorkingSetBytes / 1048576.0));
            report.Add(new Metric("engine.jit-methods", "methods", last.JitCompiledMethods));
            report.Notes.Add("engine.gc.pause has one entry per heartbeat (every 250 ms) that saw a collection: the latest collection's pause; pause-total counts every collection. "
                + "engine.allocated is mostly the engine's sender thread (status, meters, and MIDI messages for Bluestone; ADR 0044), not its real-time threads.");
            // What the engine reports is the truth: a NativeAOT engine compiles nothing at run time, a JIT one always does.
            if (_last is not null)
            {
                report.Settings["engine"] = last.JitCompiledMethods == 0 ? "NativeAOT" : "JIT";
            }

            if (last.JitCompiledMethods > 0)
            {
                report.Notes.Add($"The engine compiled {last.JitCompiledMethods} methods at run time: it is not the NativeAOT build.");
            }

            _probe.AddTo(report, "probe");
            report.Notes.Add("probe.gc.* are this process's collections and pauses (it plays Bluestone, and makes the --pressure load): a pause here delays what it forwards to the engine (computer-keyboard keys, commands), not what the engine does on its own.");
        }

        public void Dispose()
        {
            _supervisor.TelemetryReceived -= OnTelemetry;
            _probe.Dispose();
        }

        private void OnTelemetry(object? sender, EngineTelemetry telemetry)
        {
            lock (_gate)
            {
                if (_stopped)
                {
                    return;
                }

                _first ??= telemetry;
                _last = telemetry;
                if (telemetry.LastPause > TimeSpan.Zero)
                {
                    _pauses.Add(telemetry.LastPause.TotalMilliseconds);
                }
            }
        }
    }
}
