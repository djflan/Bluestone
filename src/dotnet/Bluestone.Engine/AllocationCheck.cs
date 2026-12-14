using System.Diagnostics;
using System.Runtime.CompilerServices;
using Bluestone.Audio;
using Bluestone.Audio.Clips;
using Bluestone.Audio.Devices;
using Bluestone.Audio.Files;
using Bluestone.Audio.Plugins;
using Bluestone.Domain.Devices;
using Bluestone.Engine.Protocol;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Engine;

/// <summary>
/// <c>--check-allocations</c>: plays notes from an input through thru on a live route (a transpose and a forced channel)
/// to a forwarded output while the transport plays, on one thread, as the engine's input callback, live thread, and
/// playback thread would, and checks that the thread allocates nothing once warmed up (ADR 0044's rule for real-time
/// threads). Then renders audio as the device callback does (step 6): a looping clip streamed from disk and a plugin
/// whose worker is not running, into a strip, following the playing transport, while another thread reads, realizes, and
/// swaps in a new graph; and checks that the rendering thread allocates nothing. Last (step 7), live notes go into a
/// plugin instrument at depth 1, from the input path into the device callback, through a block exchange that a stand-in
/// worker thread answers. Prints the bytes allocated by each; exits 0 when there were none, the notes came out
/// transposed, the clip was heard, and the live notes were heard and measured. Step 8 (ADR 0056): live notes go into a
/// stand-in plugin with an event output, whose audio reaches nothing, and its events go on through event wires and a
/// built-in event node into an instrument (ADR 0057) and through a run-time source route to a forwarded output; its worker
/// stalls now and then, so what it sounded is released. The route is bound before the graph that holds the source is
/// published, and the rendering and live threads allocate nothing.
/// The published-lease check separately exercises AudioHost's production binding path, with an old reader held across
/// commit, worker acknowledgement of retired input releases, and a new reader during registry reclaim.
/// </summary>
internal static partial class AllocationCheck
{
    private const int Rounds = 1000;
    private const int Rate = 48_000;
    private const int Block = 256;
    private const int Callbacks = 1500;

    public static int Run()
    {
        var args = Environment.GetCommandLineArgs();
        if (args.Contains("--lease-timing-output"))
        {
            return RunWithLeaseTiming();
        }

        var midi = RunMidi();
        var audio = RunAudio();
        var live = RunLive();
        var source = RunSource();
        var leases = RunPublishedLeases();
        return midi && audio && live && source && leases ? 0 : 1;
    }

    private static bool RunMidi()
    {
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        var track = Guid.NewGuid();
        Apply(midi, new OpenOutput(1, "test", "out", "Out", Forwarded: true, Scheduled: false));
        Apply(midi, new SetSlots([1]));
        Apply(midi, new SetRoute(1, track, 1, 960 * 34, [
            new RouteStageSpec(BuiltInDevices.Transpose.Id.Value, -1, [new RouteParameter(BuiltInDevices.TransposeSemitones.Value, BuiltInDevices.Transpose.Parameters[0].ToStored(12).Value)]),
            new RouteStageSpec(string.Empty, 3, []),
        ]));
        Apply(midi, new SetThru(track));
        Apply(midi, new TransportPlay(0, null, 1));
        var input = midi.AddTestInput(2, "test", "Keys");

        Play(midi, input, Rounds * 4);
        while (midi.Outbound.Drain() is not null)
        {
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        Play(midi, input, Rounds);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        var transposed = 0;
        var inputs = 0;
        while (midi.Outbound.Drain() is { } batch)
        {
            foreach (var e in batch.Events)
            {
                if (e.Kind == MidiEventKind.Output && e.Bytes.Span is [0x93, 72, 100])
                {
                    transposed++;
                }
                else if (e.Kind == MidiEventKind.Input)
                {
                    inputs++;
                }
            }
        }

        Console.WriteLine($"MIDI: allocated {allocated} bytes; {transposed} notes thru, {inputs} input messages forwarded");
        return allocated == 0 && transposed == Rounds && inputs == Rounds * 2;
    }

    private static bool RunAudio()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"bluestone-engine-check-{Environment.ProcessId}");
        Directory.CreateDirectory(folder);
        try
        {
            var tone = Path.Combine(folder, "tone.wav");
            using (var writer = new WaveFileWriter(tone, Rate, 2))
            {
                var samples = new float[Rate * 2 * 2];
                for (var i = 0; i < Rate * 2; i++)
                {
                    samples[2 * i] = samples[(2 * i) + 1] = (float)(0.25 * Math.Sin(2 * Math.PI * 440 * i / Rate));
                }

                writer.Write(samples);
            }

            using var midi = new MidiEngine(restarted: false, startThreads: false);
            Apply(midi, new TransportPlay(0, null, 1));
            midi.Playback.Pump();

            // Restarted, so the plugin's first block carries the sweep; started without its thread, so graphs are realized
            // where this check says.
            using var host = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: true, test: false, startThread: false);
            host.Apply(new SetAudio(1, true, null, Rate, Block, 0, Block, false));
            host.Apply(new WatchJunctions([JunctionInput, JunctionAfterSynth]));
            host.Apply(new LoadAudioGraph(1, Graph(folder, 1, tone, 0), Rate, Block));
            host.RunPending();
            var engine = host.Engine ?? throw new InvalidOperationException("The test device did not open.");

            // Another thread reads, realizes, and swaps in the next graph while the callbacks run.
            using var swap = new ManualResetEventSlim();
            var swapper = new Thread(() =>
            {
                swap.Wait();
                host.Apply(new LoadAudioGraph(2, Graph(folder, 2, tone, -6), Rate, Block));
                host.RunPending();
            });
            swapper.Start();

            var buffer = new float[Block * 2];
            var frame = 0L;
            var heard = 0f;
            Render(Callbacks);
            var first = engine.Graph;
            var before = GC.GetAllocatedBytesForCurrentThread();
            Render(Callbacks / 2);
            swap.Set();
            Render(Callbacks / 2);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            swapper.Join();

            var swapped = !ReferenceEquals(engine.Graph, first) && engine.Graph.Nodes.OfType<ClipPlayerNode>().Any();
            Console.WriteLine($"audio: allocated {allocated} bytes in {Callbacks} callbacks; peak {heard:0.###}, faults {engine.Statistics.Faults}, graph swapped {swapped}");
            return allocated == 0 && heard > 0.05f && engine.Statistics.Faults == 0 && swapped;

            void Render(int callbacks)
            {
                for (var i = 0; i < callbacks; i++)
                {
                    midi.Playback.Pump();
                    buffer.AsSpan().Clear();
                    engine.Render(buffer, Block, 2, new AudioDeviceBlock(frame, Stopwatch.GetTimestamp(), TimeSpan.Zero, Rate, false));
                    frame += Block;
                    foreach (var sample in buffer)
                    {
                        heard = Math.Max(heard, Math.Abs(sample));
                    }

                    // About as often as a device asks, so the disk streamer keeps up.
                    Thread.Sleep(1);
                }
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static bool RunLive()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"bluestone-engine-check-live-{Environment.ProcessId}");
        Directory.CreateDirectory(folder);
        var shape = new ExchangeOptions(Block, 0, 2);
        var exchange = Path.Combine(folder, "synth.bsx");
        using var worker = WorkerBlockExchange.Create(exchange, shape, 1);
        using var stop = new CancellationTokenSource();
        var answering = new Thread(() => Answer(worker, stop.Token)) { IsBackground = true, Name = "Stand-in plugin worker" };
        answering.Start();
        try
        {
            var plugins = new PluginRegistry(restarted: false);
            var meter = new LiveMeter();
            using var midi = new MidiEngine(restarted: false, startThreads: false, plugins, meter);
            using var host = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: false, test: false, startThread: false, plugins, meter)
            {
                InstrumentsChanged = midi.UseInstruments,
            };
            var synth = new Guid(4, 0, 0, [0, 0, 0, 0, 0, 0, 0, 4]);
            var track = new Guid(5, 0, 0, [0, 0, 0, 0, 0, 0, 0, 5]);
            var builder = new AudioGraphDescriptionBuilder();
            var node = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, synth, "Synth")
            {
                Link = new DescribedPluginLink(shape, 1, TimeSpan.FromMilliseconds(2), false, 0, new PluginDataPlane(exchange, 1, shape)),
            });
            builder.ConnectToMaster(node);
            var graph = Path.Combine(folder, "graph.bsgr");
            File.WriteAllBytes(graph, AudioGraphImage.ToArray(builder.Build(0, [synth])));
            host.Apply(new SetAudio(1, true, null, Rate, Block, 0, Block, false));
            host.Apply(new LoadAudioGraph(1, graph, Rate, Block));
            host.RunPending();
            Apply(midi, new SetRoute(1, track, -1, 960 * 34, [], synth));
            var engine = host.Engine ?? throw new InvalidOperationException("The test device did not open.");

            var buffer = new float[Block * 2];
            var frame = 0L;
            var heard = 0;
            Render(Callbacks);
            var before = GC.GetAllocatedBytesForCurrentThread();
            Render(Callbacks);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            var live = meter.Read(plugins.DeadlineMisses);
            Console.WriteLine($"live: allocated {allocated} bytes in {Callbacks} callbacks; {heard} blocks heard, {live.Notes} notes measured, {live.DeadlineMisses} depth-1 deadlines missed");
            plugins.Dispose();
            return allocated == 0 && heard > 0 && live.Notes > 0;

            void Render(int callbacks)
            {
                for (var i = 0; i < callbacks; i++)
                {
                    // A key goes down every 40 callbacks and up 20 later, as from an input callback.
                    if (i % 40 is 0 or 20)
                    {
                        midi.PostLive(track, i % 40 == 0 ? (byte)0x90 : (byte)0x80, 60, 100, Midi.Timing.SystemMonotonicClock.Instance.Now);
                    }

                    buffer.AsSpan().Clear();
                    engine.Render(buffer, Block, 2, new AudioDeviceBlock(frame, Stopwatch.GetTimestamp(), TimeSpan.Zero, Rate, false));
                    frame += Block;
                    if (buffer[0] > 0.4f)
                    {
                        heard++;
                    }

                    Thread.Sleep(1);
                }
            }
        }
        finally
        {
            stop.Cancel();
            answering.Join();
            Directory.Delete(folder, recursive: true);
        }
    }

    private static bool RunSource()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"bluestone-engine-check-source-{Environment.ProcessId}");
        Directory.CreateDirectory(folder);
        var shape = new ExchangeOptions(Block, 0, 2);
        using var synthWorker = WorkerBlockExchange.Create(Path.Combine(folder, "synth.bsx"), shape, 1);
        using var sourceWorker = WorkerBlockExchange.Create(Path.Combine(folder, "source.bsx"), shape, 1);
        using var stop = new CancellationTokenSource();
        var stall = new StrongBox<bool>();
        var answering = new Thread(() => Answer(synthWorker, stop.Token)) { IsBackground = true, Name = "Stand-in instrument worker" };
        var echoing = new Thread(() => Echo(sourceWorker, stall, stop.Token)) { IsBackground = true, Name = "Stand-in source worker" };
        answering.Start();
        echoing.Start();
        try
        {
            var plugins = new PluginRegistry(restarted: false);
            var meter = new LiveMeter();
            using var midi = new MidiEngine(restarted: false, startThreads: false, plugins, meter);
            using var host = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: false, test: false, startThread: false, plugins, meter);
            var synth = new Guid(6, 0, 0, [0, 0, 0, 0, 0, 0, 0, 6]);
            var source = new Guid(7, 0, 0, [0, 0, 0, 0, 0, 0, 0, 7]);
            var keys = new Guid(8, 0, 0, [0, 0, 0, 0, 0, 0, 0, 8]);

            // The source's node is among the bound instruments though its audio goes nowhere, and binding comes first.
            var boundBeforePublish = true;
            var sourceBound = false;
            host.InstrumentsChanged = instruments =>
            {
                if (instruments.TryGetValue(source, out var entry))
                {
                    sourceBound = true;
                    boundBeforePublish &= host.Engine?.Graph.Nodes.Contains(entry.Node) != true;
                }

                midi.UseInstruments(instruments);
            };

            host.Apply(new SetAudio(1, true, null, Rate, Block, 0, Block, false));
            host.Apply(new LoadAudioGraph(1, SourceGraph(folder, 1, shape, synth, null), Rate, Block));
            host.RunPending();
            Apply(midi, new OpenOutput(1, "test", "out", "Out", Forwarded: true, Scheduled: false));
            Apply(midi, new SetSlots([1]));
            Apply(midi, new SetRoute(1, keys, -1, 960 * 34, [], source));
            Apply(midi, new SetRoute(3, Guid.NewGuid(), 1, 960 * 34, [], null, source));
            host.Apply(new LoadAudioGraph(2, SourceGraph(folder, 2, shape, synth, source), Rate, Block));
            host.RunPending();
            var engine = host.Engine ?? throw new InvalidOperationException("The test device did not open.");

            var buffer = new float[Block * 2];
            var frame = 0L;
            var heard = 0;
            var forwarded = 0;
            Render(Callbacks);
            Drain();
            forwarded = 0;
            var before = GC.GetAllocatedBytesForCurrentThread();
            Render(Callbacks);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Drain();
            plugins.Dispose();
            Console.WriteLine($"source: allocated {allocated} bytes in {Callbacks} callbacks; {heard} blocks heard, {forwarded} notes forwarded; source bound {sourceBound}, before publish {boundBeforePublish}");
            return allocated == 0 && heard > 0 && forwarded > 0 && sourceBound && boundBeforePublish;

            void Render(int callbacks)
            {
                for (var i = 0; i < callbacks; i++)
                {
                    if (i % 40 is 0 or 20)
                    {
                        midi.PostLive(keys, i % 40 == 0 ? (byte)0x90 : (byte)0x80, 60, 100, Midi.Timing.SystemMonotonicClock.Instance.Now);
                    }

                    // Now and then the source's worker misses its blocks with a key down: what it sounded is released.
                    Volatile.Write(ref stall.Value, i % 200 is >= 5 and < 10);
                    buffer.AsSpan().Clear();
                    engine.Render(buffer, Block, 2, new AudioDeviceBlock(frame, Stopwatch.GetTimestamp(), TimeSpan.Zero, Rate, false));
                    frame += Block;
                    heard += buffer[0] > 0.4f ? 1 : 0;
                    midi.PumpRoutes();
                    midi.Playback.Pump();
                    Thread.Sleep(1);
                }
            }

            // What went to the output, outside the measured callbacks as the MIDI step does.
            void Drain()
            {
                while (midi.Outbound.Drain() is { } batch)
                {
                    foreach (var e in batch.Events)
                    {
                        forwarded += e.Kind == MidiEventKind.Output && e.Bytes.Span is [0x90, 72, _] ? 1 : 0;
                    }
                }
            }
        }
        finally
        {
            stop.Cancel();
            answering.Join();
            echoing.Join();
            Directory.Delete(folder, recursive: true);
        }
    }

    // An instrument at depth 1 into the master, and (in the second graph) a plugin with an event output whose audio goes
    // nowhere and whose events reach the instrument through a built-in event node.
    private static string SourceGraph(string folder, int id, ExchangeOptions shape, Guid synth, Guid? source)
    {
        var builder = new AudioGraphDescriptionBuilder();
        var node = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, synth, "Synth")
        {
            Link = new DescribedPluginLink(shape, 1, TimeSpan.FromMilliseconds(2), false, 0, new PluginDataPlane(Path.Combine(folder, "synth.bsx"), 1, shape)),
        });
        builder.ConnectToMaster(node);
        List<Guid> keys = [synth];
        if (source is { } key)
        {
            var from = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, key, "Source")
            {
                Link = new DescribedPluginLink(shape, 1, TimeSpan.FromMilliseconds(2), false, 0, new PluginDataPlane(Path.Combine(folder, "source.bsx"), 1, shape)),
            });
            keys.Add(key);

            // Its events reach the instrument through event wires and a built-in event node, in the same block (ADR 0057).
            var transpose = builder.AddNode(new DescribedNode(DescribedNodeKind.EventDevice, new Guid(9, 0, 0, [0, 0, 0, 0, 0, 0, 0, 9]), "Transpose")
            {
                Events = new DescribedEventDevice(Domain.Devices.BuiltInDevices.Transpose.Id.Value, 0, 960 * 34),
            });
            builder.WireEvents(from, transpose);
            builder.WireEvents(transpose, node);
        }

        var path = Path.Combine(folder, $"graph-{id}.bsgr");
        File.WriteAllBytes(path, AudioGraphImage.ToArray(builder.Build(0, [.. keys])));
        return path;
    }

    // A worker with an event output: puts out each note it is given an octave up, and no audio; stalls while asked to.
    private static void Echo(WorkerBlockExchange exchange, StrongBox<bool> stall, CancellationToken stop)
    {
        var e = default(PluginEvent);
        while (!stop.IsCancellationRequested)
        {
            if (Volatile.Read(ref stall.Value) || !exchange.TryBeginBlock(out var block))
            {
                Thread.SpinWait(50);
                continue;
            }

            for (var i = 0; i < block.InputEventCount; i++)
            {
                if (block.TryReadInputEvent(i, ref e) && e.Kind is PluginEventKind.NoteOn or PluginEventKind.NoteOff)
                {
                    block.TryWriteOutputEvent(e.Kind == PluginEventKind.NoteOn
                        ? PluginEvent.NoteOn(e.SampleOffset, e.Channel, e.Data1 + 12, e.Data2)
                        : PluginEvent.NoteOff(e.SampleOffset, e.Channel, e.Data1 + 12, e.Data2));
                }
            }

            block.Output(0)[..block.Frames].Clear();
            block.Output(1)[..block.Frames].Clear();
            exchange.CompleteBlock(ref block, BlockStatus.Ok);
        }
    }

    // A worker that answers every block at once: 0.5 on both channels while a note it was given sounds.
    private static void Answer(WorkerBlockExchange exchange, CancellationToken stop)
    {
        var sounding = false;
        var e = default(PluginEvent);
        while (!stop.IsCancellationRequested)
        {
            if (!exchange.TryBeginBlock(out var block))
            {
                Thread.SpinWait(50);
                continue;
            }

            for (var i = 0; i < block.InputEventCount; i++)
            {
                if (block.TryReadInputEvent(i, ref e) && e.Kind is PluginEventKind.NoteOn or PluginEventKind.NoteOff)
                {
                    sounding = e.Kind == PluginEventKind.NoteOn && e.Data2 > 0;
                }
            }

            block.Output(0)[..block.Frames].Fill(sounding ? 0.5f : 0f);
            block.Output(1)[..block.Frames].Fill(sounding ? 0.5f : 0f);
            exchange.CompleteBlock(ref block, BlockStatus.Ok);
        }
    }

    private static readonly Guid JunctionInput = new(4, 0, 0, [0, 0, 0, 0, 0, 0, 0, 4]);
    private static readonly Guid JunctionAfterSynth = new(5, 0, 0, [0, 0, 0, 0, 0, 0, 0, 5]);

    // A strip fed by a looping clip and by a plugin instrument whose worker is not running (its failure policy plays),
    // with both of the chain's junctions metered.
    private static string Graph(string folder, int id, string tone, double gain)
    {
        var builder = new AudioGraphDescriptionBuilder();
        var strip = builder.AddStrip(new DescribedStrip(new Guid(1, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1]), new MixerStripSettings(gain)));
        var clips = builder.AddNode(new DescribedNode(DescribedNodeKind.Clips, new Guid(2, 0, 0, [0, 0, 0, 0, 0, 0, 0, 2]), "Tone")
        {
            Regions = [new AudioClipRegion(tone, 0, long.MaxValue / 4, 0) { LoopStartSeconds = 0, LoopLengthSeconds = 1 }],
        });
        var synth = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, new Guid(3, 0, 0, [0, 0, 0, 0, 0, 0, 0, 3]), "Synth")
        {
            Schedule = new PluginSchedule([new(0, PluginEvent.NoteOn(0, 0, 60, 100)), new(Rate / 2, PluginEvent.NoteOff(0, 0, 60, 64))], []),
            Link = new DescribedPluginLink(new ExchangeOptions(Block, 0, 2), 2, TimeSpan.FromMilliseconds(2), false, Block, null),
        });
        builder.ConnectToStrip(clips, strip);
        builder.ConnectToStrip(synth, strip);
        builder.AddMeterPoint(JunctionInput, [clips]);
        builder.AddMeterPoint(JunctionAfterSynth, [clips, synth]);
        var path = Path.Combine(folder, $"graph-{id}.bsgr");
        File.WriteAllBytes(path, AudioGraphImage.ToArray(builder.Build(0, [new Guid(2, 0, 0, [0, 0, 0, 0, 0, 0, 0, 2]), new Guid(3, 0, 0, [0, 0, 0, 0, 0, 0, 0, 3])])));
        return path;
    }

    private static void Apply(MidiEngine midi, EngineMessage message)
    {
        if (midi.Apply(message) is [var problem, ..])
        {
            throw new InvalidOperationException(problem.Message);
        }
    }

    private static void Play(MidiEngine midi, MidiEngine.InputEntry input, int rounds)
    {
        ReadOnlySpan<byte> on = [0x90, 60, 100];
        ReadOnlySpan<byte> off = [0x80, 60, 64];
        for (var i = 0; i < rounds; i++)
        {
            midi.Receive(input, on, Midi.Timing.SystemMonotonicClock.Instance.Now);
            midi.Playback.Pump();
            midi.PumpRoutes();
            midi.Receive(input, off, Midi.Timing.SystemMonotonicClock.Instance.Now);
            midi.Playback.Pump();
        }
    }
}
