using Bluestone.Audio;
using Bluestone.Engine;
using Bluestone.Engine.Protocol;
using Bluestone.Midi.Timing;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Tests.Integration.Engine;

/// <summary>
/// #225 on the graph path (P2b-1 #212): a plugin node that leaves the graph releases what it sounds through its worker,
/// and a worker that does not complete those releases reaches a bounded, reported failure instead of holding its
/// successor back forever. The failed exchange is marked faulted, so nothing plays on it again.
/// </summary>
public sealed class GraphRetirementTests
{
    private const int Frames = 64;
    private const int Rate = 48_000;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReleaseTheWorkerNeverCompletesOrFails_EndsInABoundedReportedFailure_AndTheSuccessorPlays(bool pluginError)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var registry = new PluginRegistry(restarted: false);
            using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: registry);
            using var host = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: false, test: true, startThread: false, plugins: registry)
            {
                RouteOwner = midi,
            };
            var shape = new ExchangeOptions(Frames, 0, 2, slotCount: 2);
            var firstPath = Path.Combine(folder.FullName, "first.bsx");
            var nextPath = Path.Combine(folder.FullName, "next.bsx");
            using var first = WorkerBlockExchange.Create(firstPath, shape, 1);
            using var next = WorkerBlockExchange.Create(nextPath, shape, 1);
            var track = Guid.NewGuid();
            var device = Guid.NewGuid();
            host.Apply(new SetAudio(1, true, null, Rate, Frames, 0, Frames, false));
            Load(1, firstPath);
            var engine = Assert.IsType<AudioEngine>(host.Engine);
            var driver = new OfflineAudioDriver(engine);
            Post(track, 0x90, 60, 100);
            Render();
            Assert.True(first.TryBeginBlock(out var sounded));
            first.CompleteBlock(ref sounded, BlockStatus.Ok);

            // The instrument moves to another worker: the old node must release note 60 first.
            Load(2, nextPath);
            Render();
            Assert.True(first.TryBeginBlock(out var release));
            if (pluginError)
            {
                first.CompleteBlock(ref release, BlockStatus.PluginError);
            }

            // Stalled: the worker never completes the release block, though nothing tells the engine it died. The bound is
            // wall-clock time, however often the job is advanced.
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            while (!first.IsStopped)
            {
                Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(started) < AudioHost.ReleaseTimeout * 6,
                    "The successor was still held back long after the release bound.");
                Render();
                Thread.Sleep(5);
            }

            var waited = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            Post(track, 0x90, 61, 100);
            Render();
            WorkerBlock replacement;
            while (!next.TryBeginBlock(out replacement))
            {
                Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(started) < AudioHost.ReleaseTimeout * 6,
                    "The successor was still held back after release completed.");
                Render();
                Thread.Sleep(5);
            }

            AssertNote(replacement, 61);
            next.CompleteBlock(ref replacement, BlockStatus.Ok);
            Assert.True(first.IsStopped, "The failed exchange is marked faulted, so nothing plays on it again.");
            Assert.True(pluginError ? waited < AudioHost.ReleaseTimeout : waited >= AudioHost.ReleaseTimeout * 0.9,
                $"The successor played after {waited.TotalMilliseconds:0} ms; a failed release ends at once and a stalled one at the bound.");

            Load(3, nextPath);
            var reports = new List<EngineMessage>();
            host.Report(reports.Add);
            Assert.Contains(reports.OfType<EngineProblem>(), p => p.Message.Contains("did not complete its note releases", StringComparison.Ordinal));

            void Render() => driver.Render(new float[2 * Frames], Frames);

            void Post(Guid source, byte status, byte note, byte velocity) =>
                midi.Apply(new TrackInput(source, SystemMonotonicClock.Instance.Now.Ticks, status, note, velocity));

            void Load(long id, string file)
            {
                var builder = new AudioGraphDescriptionBuilder();
                var link = new DescribedPluginLink(shape, 2, TimeSpan.Zero, false, Frames, new PluginDataPlane(file, 1, shape));
                var source = builder.AddNode(new DescribedNode(DescribedNodeKind.LiveInput, track, "Input"));
                var instrument = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, device, "Instrument") { Link = link });
                builder.ConnectToMaster(instrument);
                builder.WireEvents(source, instrument);
                var path = Path.Combine(folder.FullName, $"{id}.bsgr");
                File.WriteAllBytes(path, AudioGraphImage.ToArray(builder.Build(0, [device])));
                host.Apply(new LoadAudioGraph(id, path, Rate, Frames));
                host.RunPending();
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }

        static void AssertNote(WorkerBlock block, int note)
        {
            var e = default(PluginEvent);
            Assert.True(block.TryReadInputEvent(block.InputEventCount - 1, ref e));
            Assert.Equal((PluginEventKind.NoteOn, note), (e.Kind, (int)e.Data1));
        }
    }
}
