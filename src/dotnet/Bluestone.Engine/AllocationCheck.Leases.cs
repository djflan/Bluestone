using System.Diagnostics;
using Bluestone.Audio;
using Bluestone.Audio.Devices;
using Bluestone.Audio.Plugins;
using Bluestone.Engine.Protocol;
using Bluestone.Midi.Timing;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Engine;

internal static partial class AllocationCheck
{
    private static bool RunPublishedLeases()
    {
        // Warm the same graph binding, retirement, and acknowledgement branches, including the first contended
        // exchange, before counting. The long collect wait is for overlap evidence, not a timing configuration.
        RunLeaseOverlap();
        var (render, midiBytes) = RunLeaseOverlap();
        var renderBytes = render.Sum();
        Console.WriteLine($"published leases: allocated {renderBytes} render bytes, {midiBytes} MIDI bytes; " +
            "old reader held through graph commit, note/pedal release acknowledged, old mapping reclaimed with rendering and MIDI progress");
        Console.WriteLine($"  render bytes by phase: old reader {render[0]}, release submit {render[1]}, " +
            $"acknowledgement plus replacement {render[2]}, registry reclaim overlap {render[3]}");
        return renderBytes == 0 && midiBytes == 0;
    }

    private static (long[] Render, long Midi) RunLeaseOverlap()
    {
        const int frames = 128;
        var limit = TimeSpan.FromSeconds(5);
        var folder = Directory.CreateTempSubdirectory("bluestone-engine-leases-");
        try
        {
            var track = Guid.NewGuid();
            var device = Guid.NewGuid();
            var shape = new ExchangeOptions(frames, 0, 2, slotCount: 2);
            var oldPath = Path.Combine(folder.FullName, "old.bsx");
            var newPath = Path.Combine(folder.FullName, "new.bsx");
            using var oldWorker = WorkerBlockExchange.Create(oldPath, shape, 1);
            using var newWorker = WorkerBlockExchange.Create(newPath, shape, 1);
            Action? onReclaim = null;
            using var registry = new PluginRegistry(restarted: false, beforeReclaim: () => onReclaim?.Invoke());
            using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: registry);
            using var host = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: false, test: false, startThread: false, plugins: registry)
            {
                RouteOwner = midi,
                InstrumentsRetired = midi.InstrumentsRetired,
            };
            host.Apply(new SetAudio(1, true, null, Rate, frames, 0, frames, false));
            Load(1, Image(oldPath));
            var replacement = Image(newPath);
            var engine = host.Engine ?? throw new InvalidOperationException("The lease probe test device did not open.");
            engine.CollectBudgetShare = 0;
            var originalGraph = engine.Graph;
            var original = (AttachedPluginInstance)originalGraph.Nodes.OfType<PluginNode>().Single().Processor;
            Apply(midi, new SetThru(track));
            var input = midi.AddTestInput(1, "test", "Lease keys");
            using var start = new AutoResetEvent(false);
            using var ended = new AutoResetEvent(false);
            var renderBytes = new long[4];
            var midiBytes = 0L;
            var phase = -1;
            var inputCommand = 0;
            var finish = false;
            var render = new Thread(() =>
            {
                var buffer = new float[frames * 2];
                var frame = 0L;
                while (start.WaitOne() && !Volatile.Read(ref finish))
                {
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    if (inputCommand == 1)
                    {
                        midi.Receive(input, [0xb0, 64, 127], SystemMonotonicClock.Instance.Now);
                        midi.Receive(input, [0x90, 60, 100], SystemMonotonicClock.Instance.Now);
                    }
                    else if (inputCommand == 2)
                    {
                        midi.Receive(input, [0x90, 61, 100], SystemMonotonicClock.Instance.Now);
                    }
                    else if (inputCommand == 3)
                    {
                        midi.Receive(input, [0x90, 62, 100], SystemMonotonicClock.Instance.Now);
                    }

                    midi.PumpRoutes();
                    var midiAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
                    before = GC.GetAllocatedBytesForCurrentThread();
                    engine.Render(buffer, frames, 2, new AudioDeviceBlock(frame, Stopwatch.GetTimestamp(), TimeSpan.Zero, Rate, false));
                    var audioAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
                    if (phase >= 0)
                    {
                        midiBytes += midiAllocated;
                        renderBytes[phase] += audioAllocated;
                    }
                    frame += frames;
                    ended.Set();
                }
            })
            { IsBackground = true, Name = "Lease overlap probe renderer" };
            render.Start();

            try
            {
                // Warm the actual render thread too; allocating a thread-local runtime resource is not a
                // steady-state block allocation. Never warm up by publishing or releasing inside the counter.
                for (var i = 0; i < 16; i++)
                {
                    Begin(0, -1);
                    AwaitBlock(oldWorker, out var warm);
                    Complete(oldWorker, ref warm);
                    End();
                }

                Begin(1, 0);
                AwaitBlock(oldWorker, out var playing);
                Check(playing.InputEventCount == 2 && Has(playing, 0, PluginEventKind.ControlChange, 64, 127)
                    && Has(playing, 1, PluginEventKind.NoteOn, 60, 100), "published binding did not render the input");
                var readers = engine.RetireReaders();
                // This block is collecting from the old mapping; don't release the worker until publication and
                // the host's first attempt at reclaim have both returned.
                Load(2, replacement);
                Check(!ReferenceEquals(engine.Graph, originalGraph) && !readers.IsComplete && original.IsAttached,
                    "the old reader did not overlap the successful commit or lost its lease");
                Complete(oldWorker, ref playing);
                End();
                Check(readers.IsComplete, "the old reader did not retire");

                Begin(2, 1);
                End();
                AwaitBlock(oldWorker, out var releases);
                Check(releases.InputEventCount == 2 && Has(releases, 0, PluginEventKind.ControlChange, 64, 0)
                    && Has(releases, 1, PluginEventKind.NoteOff, 60, null), "the old worker did not receive pedal and note release");
                Check(!newWorker.TryBeginBlock(out _) && original.IsAttached, "replacement started before release acknowledgement");
                Complete(oldWorker, ref releases);
                Begin(0, 2);
                AwaitBlock(newWorker, out var fresh);
                Check(fresh.InputEventCount == 1 && Has(fresh, 0, PluginEventKind.NoteOn, 61, 100),
                    "the replacement binding did not play its held start after acknowledgement");
                Complete(newWorker, ref fresh);
                End();

                var observedReclaim = false;
                onReclaim = () =>
                {
                    Check(original.IsAttached, "reclaim hook ran after the old mapping was detached");
                    Begin(3, 3);
                    AwaitBlock(newWorker, out var current);
                    Check(current.InputEventCount == 1 && Has(current, 0, PluginEventKind.NoteOn, 62, 100),
                        "the active binding did not render input while registry reclaim was in flight");
                    Complete(newWorker, ref current);
                    End();
                    observedReclaim = true;
                };
                Load(3, replacement);
                onReclaim = null;
                Check(observedReclaim && !original.IsAttached && engine.Statistics.Faults == 0,
                    "the old mapping was not reclaimed or a render fault occurred");
                return (renderBytes, midiBytes);
            }
            finally
            {
                onReclaim = null;
                Volatile.Write(ref finish, true);
                start.Set();
                // The worker collect above has a one-second ceiling; the other wait is now signalled.
                render.Join();
            }

            void Begin(int command, int step)
            {
                inputCommand = command;
                phase = step;
                start.Set();
            }

            void End() => Check(ended.WaitOne(limit), "a render did not finish");

            void AwaitBlock(WorkerBlockExchange worker, out WorkerBlock block)
            {
                var began = Stopwatch.GetTimestamp();
                while (!worker.TryBeginBlock(out block))
                {
                    Check(Stopwatch.GetElapsedTime(began) < limit, "worker did not receive an expected block");
                    Thread.Yield();
                }
            }

            string Image(string exchange)
            {
                var builder = new AudioGraphDescriptionBuilder();
                var source = builder.AddNode(new DescribedNode(DescribedNodeKind.LiveInput, track, "Lease input"));
                var instrument = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, device, "Lease probe")
                {
                    Link = new DescribedPluginLink(shape, 1, TimeSpan.FromSeconds(1), false, 0, new PluginDataPlane(exchange, 1, shape)),
                });
                builder.ConnectToMaster(instrument);
                builder.WireEvents(source, instrument);
                var image = exchange + ".bsgr";
                File.WriteAllBytes(image, AudioGraphImage.ToArray(builder.Build(0, [device])));
                return image;
            }

            void Load(int id, string image)
            {
                host.Apply(new LoadAudioGraph(id, image, Rate, frames));
                host.RunPending();
                var applied = false;
                host.Report(message => applied |= message is AudioGraphLoaded { Applied: true } graph && graph.GraphId == id);
                Check(applied, "the production host did not publish its graph");
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static bool Has(WorkerBlock block, int index, PluginEventKind kind, int data1, int? data2)
    {
        var e = default(PluginEvent);
        return block.TryReadInputEvent(index, ref e) && e.Kind == kind && e.Data1 == data1 && (data2 is null || e.Data2 == data2);
    }

    private static void Complete(WorkerBlockExchange worker, ref WorkerBlock block)
    {
        block.Output(0)[..block.Frames].Clear();
        block.Output(1)[..block.Frames].Clear();
        worker.CompleteBlock(ref block, BlockStatus.Ok);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Lease allocation probe: {message}.");
        }
    }
}
