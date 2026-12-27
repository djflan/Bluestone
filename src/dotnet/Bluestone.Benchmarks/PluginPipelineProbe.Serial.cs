using System.Diagnostics;
using System.Globalization;
using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Benchmarks;

internal static partial class PluginPipelineProbe
{
    private const double CollectShare = 0.6;

    /// <summary>
    /// ADR 0056's serial source → instrument case on the engine's path (ADR 0057, #212): the reference transpose plugin, fed
    /// a note every 40 blocks, puts out events that an event wire of the graph hands to the reference sine instrument in the
    /// same block. Both run in real worker processes at depth 1, attached to their exchanges as the engine attaches them,
    /// and every collect in a block shares one bound of 60% of the period, as the engine's device callback sets it. A
    /// block either plugin does not deliver counts as a miss, and every scheduled event must reach the sine's input. The
    /// single-worker run is the control.
    /// </summary>
    private static void RunSerial(ProbeOptions options)
    {
        var frames = options.Int("--buffer", 128);
        var period = TimeSpan.FromSeconds((double)frames / SampleRate);
        var collectWait = TimeSpan.FromMicroseconds(options.Int("--collect-wait-us", (int)(period.TotalMicroseconds * CollectShare)));
        var settings = options.BaseSettings();
        settings["mode"] = "serial source → instrument (event wire, depth 1)";
        settings["buffer"] = frames.ToString(CultureInfo.InvariantCulture);
        settings["collect-wait"] = $"{collectWait.TotalMicroseconds:0} µs";
        settings["collect-budget"] = $"{CollectShare:0.0} of the period, shared";
        var report = new TimingReport("plugin-pipeline-serial", settings);
        report.Machine.WarnIfBusy();
        Console.WriteLine($"Plugin pipeline, serial: transpose → sine, depth 1, {frames} frames at {SampleRate} Hz ({period.TotalMilliseconds:0.00} ms), shared budget {CollectShare:P0}, {options.Seconds} s");

        var data = Path.Combine(Path.GetTempPath(), $"bluestone-plugin-probe-serial-{Environment.ProcessId}");
        var manager = new PluginHostManager(new PluginHostOptions { DataDirectory = data, PipelineDepth = 1, CollectWait = collectWait });
        try
        {
            var transposeId = new PluginIdentity("bluestone-reference", "bluestone.reference", "reference.transpose", "Reference Transpose", "Bluestone", PluginKind.MidiEffect, "1.0.0");
            var sineId = new PluginIdentity("bluestone-reference", "bluestone.reference", "reference.sine", "Reference Sine", "Bluestone", PluginKind.Instrument, "1.0.0");
            var transpose = manager.CreateInstanceAsync(new PluginInstanceRequest(transposeId, SampleRate, frames, 0, 0)).GetAwaiter().GetResult();
            var sine = manager.CreateInstanceAsync(new PluginInstanceRequest(sineId, SampleRate, frames, 0, 2)).GetAwaiter().GetResult();
            if (transpose.Status.State != PluginInstanceState.Running || sine.Status.State != PluginInstanceState.Running)
            {
                Console.WriteLine($"The plugins did not start: {transpose.Status}; {sine.Status}");
                return;
            }

            using var source = Attach(transpose, collectWait);
            using var instrument = Attach(sine, collectWait);
            var blocks = (int)(options.Seconds * SampleRate / frames);
            var scheduled = new List<ScheduledEvent>();
            for (var b = 0; b < blocks; b += 40)
            {
                scheduled.Add(new ScheduledEvent((long)b * frames, PluginEvent.NoteOn(0, 0, 60 + (b / 40 % 12), 100)));
                scheduled.Add(new ScheduledEvent((long)(b + 20) * frames, PluginEvent.NoteOff(0, 0, 60 + (b / 40 % 12))));
            }

            var sourceNode = new PluginNode(source, "Reference Transpose", frames) { Schedule = new PluginSchedule(scheduled, []) };
            var instrumentNode = new PluginNode(instrument, "Reference Sine", frames);
            var builder = new AudioGraphBuilder();
            var from = builder.AddNode(sourceNode);
            var to = builder.AddNode(instrumentNode);
            builder.ConnectToMaster(to);
            builder.WireEvents(from, to);
            var graph = builder.Build(frames, new MixerStripState());

            using var stop = new CancellationTokenSource();
            var threads = options.StartPressure(stop.Token);
            Thread.Sleep(threads.Count > 0 ? 1000 : 200);
            using var gc = new GcWatch();
            var durations = new double[blocks];
            var lateness = new double[blocks];
            var warmUp = (int)Math.Ceiling(0.1 * SampleRate / frames);
            var startupMisses = 0;
            var steadyMisses = 0;
            var delivered = 0L;
            var missed = new List<string>();
            var thread = new Thread(() =>
            {
                options.ThreadSetup()?.Invoke();
                var sleep = options.PreciseSleep();
                var output = new float[2 * frames];
                var next = Stopwatch.GetTimestamp();
                var step = (long)(period.TotalSeconds * Stopwatch.Frequency);
                var budget = (long)(CollectShare * step);
                for (var b = 0; b < blocks; b++)
                {
                    next += step;
                    while (Stopwatch.GetTimestamp() < next - (Stopwatch.Frequency / 2000))
                    {
                        if (sleep is not null)
                        {
                            sleep(TimeSpan.FromTicks((next - Stopwatch.GetTimestamp()) * TimeSpan.TicksPerSecond / Stopwatch.Frequency / 2));
                        }
                        else
                        {
                            Thread.Sleep(0);
                        }
                    }

                    while (Stopwatch.GetTimestamp() < next)
                    {
                        Thread.SpinWait(10);
                    }

                    var failedBefore = sourceNode.FailedBlocks + instrumentNode.FailedBlocks;
                    var started = Stopwatch.GetTimestamp();
                    lateness[b] = (started - next) * 1000.0 / Stopwatch.Frequency;
                    CollectBudget.Begin(started + budget);
                    try
                    {
                        graph.Render(new AudioRenderContext(frames, SampleRate, true, (long)b * frames, b == 0), StereoBuffer.Of(output, frames, frames));
                    }
                    finally
                    {
                        CollectBudget.End();
                    }

                    durations[b] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    // What reached the instrument through the wire, not what the source put out.
                    delivered += b >= warmUp ? instrumentNode.BlockInputEventCount : 0;
                    if (sourceNode.FailedBlocks + instrumentNode.FailedBlocks != failedBefore)
                    {
                        _ = b < warmUp ? startupMisses++ : steadyMisses++;
                        if (missed.Count < 20)
                        {
                            missed.Add($"{b} (started {lateness[b]:0.###} ms late, call {durations[b]:0.###} ms)");
                        }
                    }
                }
            })
            { IsBackground = true, Priority = ThreadPriority.Highest, Name = "probe audio" };
            thread.Start();
            thread.Join();
            gc.AddTo(report);
            stop.Cancel();
            foreach (var t in threads)
            {
                t.Join();
            }

            var expected = scheduled.Count(e => e.Frame >= (long)warmUp * frames && e.Frame < (long)blocks * frames);
            report.Add(new Metric("plugin.period", "ms", period.TotalMilliseconds));
            report.Add(new Metric("plugin.collect-budget", "ms", CollectShare * period.TotalMilliseconds));
            report.Add(new Metric("plugin.not-processed", "blocks", steadyMisses, Target: 0));
            report.Add(new Metric("plugin.startup-not-processed", "blocks", startupMisses));
            report.Add(new Metric("plugin.wire-events", "events", delivered));
            report.Add(new Metric("plugin.wire-events-lost", "events", expected - delivered, Target: 0));
            report.Add(new Metric("plugin.call", "ms", Distribution: Distribution.Of(durations[warmUp..]), Target: period.TotalMilliseconds));
            report.Add(new Metric("plugin.call-start-lateness", "ms", Distribution: Distribution.Of(lateness)));
            report.Add(new Metric("plugin.source-deadline-misses", "blocks", source.LiveDeadlineMisses));
            report.Add(new Metric("plugin.instrument-deadline-misses", "blocks", instrument.LiveDeadlineMisses));
            report.Notes.Add($"wire events: events the sine received from the transpose through the wire in the same block, after startup ({expected} scheduled).");
            if (missed.Count > 0)
            {
                report.Notes.Add("blocks not processed: " + string.Join("; ", missed));
            }

            options.Finish(report);
        }
        finally
        {
            manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    // As the engine reaches a plugin Bluestone supervises: its own driver on the worker's exchange, at depth 1.
    private static AttachedPluginInstance Attach(PluginInstance instance, TimeSpan collectWait)
    {
        var attached = new AttachedPluginInstance(instance.ExchangeShape, 1, collectWait, bypassOnFailure: false);
        attached.Attach(instance.DataPlane ?? throw new InvalidOperationException($"{instance.Request.Plugin.DisplayName} has no worker exchange."));
        return attached;
    }
}
