using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Engine;
using Bluestone.Engine.Protocol;
using Bluestone.Midi.Timing;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Tests.Integration.Plugins;

namespace Bluestone.Tests.Integration.Engine;

public sealed class PluginLeaseTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AConflictingGraphPolicy_DoesNotDetachTheActiveExchange()
    {
        await using var files = new PluginTestHost();
        using var registry = new PluginRegistry(restarted: false);
        var shape = new ExchangeOptions(64, 2, 2);
        var path = Path.Combine(files.Directory, "lease.bsx");
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        var device = Guid.NewGuid();
        var link = new DescribedPluginLink(shape, 1, TimeSpan.Zero, false, 0, new PluginDataPlane(path, 1, shape));
        using var route = registry.Acquire(device, new PluginRegistry.Driver(1, null), "Effect", link, []);
        Assert.True(route.Instance.IsAttached);

        using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: registry);
        using var host = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: false, test: true, startThread: false, plugins: registry);
        host.Apply(new SetAudio(1, true, null, 48_000, 64, 0, 64, false));
        host.RunPending();
        var engine = Assert.IsType<AudioEngine>(host.Engine);
        var previous = engine.Graph;
        var builder = new AudioGraphDescriptionBuilder();
        builder.ConnectToMaster(builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, device, "Effect")
        {
            Link = link with { BypassOnFailure = true },
        }));
        var image = Path.Combine(files.Directory, "conflict.bsgr");
        File.WriteAllBytes(image, AudioGraphImage.ToArray(builder.Build(0, [device])));
        host.Apply(new LoadAudioGraph(1, image, 48_000, 64));
        host.RunPending();

        var reports = new List<EngineMessage>();
        host.Report(reports.Add);
        var loaded = Assert.Single(reports.OfType<AudioGraphLoaded>());
        Assert.False(loaded.Applied);
        Assert.NotEmpty(loaded.Problems);
        Assert.Same(previous, engine.Graph);
        Assert.True(route.Instance.IsAttached);
    }

    [Fact]
    public async Task PreparationBlockedOnItsSecondMap_InputAndPumpProgress_AndRemoveSupersedesTheCandidate()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var files = new PluginTestHost();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var shape = new ExchangeOptions(64, 0, 0);
        var first = Path.Combine(files.Directory, "first.bsx");
        var second = Path.Combine(files.Directory, "second.bsx");
        using var firstWorker = WorkerBlockExchange.Create(first, shape, 1);
        using var secondWorker = WorkerBlockExchange.Create(second, shape, 1);
        using var registry = new PluginRegistry(restarted: false, beforeAttach: link =>
        {
            if (link.DataPlane!.Path == second)
            {
                entered.Set();
                Assert.True(resume.Wait(Limit, ct));
            }
        });
        using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: registry);
        var liveTrack = Guid.NewGuid();
        var pendingTrack = Guid.NewGuid();
        Assert.Empty(midi.Apply(new OpenOutput(1, "test", "output", "Output", Forwarded: true, Scheduled: false)));
        Assert.Empty(midi.Apply(new SetSlots([1])));
        Assert.Empty(midi.Apply(new SetRoute(1, liveTrack, 1, 960, [])));
        Assert.Empty(midi.Apply(new SetThru(liveTrack)));
        var input = midi.AddTestInput(1, "test", "Input");
        var one = Stage(first);
        var two = Stage(second);
        Assert.Empty(midi.Apply(new SetRoute(2, pendingTrack, 1, 960, [new RouteStageSpec(string.Empty, -1, [], one)])));
        var opening = Task.Run(() => midi.Apply(new SetRoute(2, pendingTrack, 1, 960,
            [new RouteStageSpec(string.Empty, -1, [], one), new RouteStageSpec(string.Empty, -1, [], two)])), ct);

        try
        {
            Assert.True(entered.Wait(Limit, ct));
            await Task.Run(() =>
            {
                midi.Receive(input, [0x90, 60, 100], SystemMonotonicClock.Instance.Now);
                midi.PumpRoutes();
                midi.Playback.Pump();
                Assert.Empty(midi.Apply(new Panic()));
                midi.Playback.Pump();
                midi.Receive(input, [0x90, 61, 100], SystemMonotonicClock.Instance.Now);
                midi.Playback.Pump();
                Assert.Empty(midi.Apply(new RemoveRoute(2)));
                midi.PumpRoutes();
                midi.ReclaimRoutes();
            }, ct).WaitAsync(Limit, ct);

            var batch = Assert.IsType<MidiBatch>(midi.Outbound.Drain());
            Assert.Contains(batch.Events, e => e.Kind == MidiEventKind.Output && e.Bytes.Span.SequenceEqual(new byte[] { 0x90, 60, 100 }));
            var outputs = batch.Events.Where(e => e.Kind == MidiEventKind.Output).Select(e => e.Bytes.ToArray()).ToArray();
            Assert.Equal(new byte[] { 0xB0, 64, 0 }, outputs[1]);
            Assert.Equal(new byte[] { 0xB0, 123, 0 }, outputs[2]);
            Assert.Equal(new byte[] { 0xB0, 120, 0 }, outputs[3]);
            Assert.Equal(new byte[] { 0x90, 61, 100 }, outputs[^1]);
            var link = new DescribedPluginLink(shape, 1, TimeSpan.Zero, false, 0, new PluginDataPlane(first, 1, shape));
            Assert.Throws<InvalidOperationException>(() => registry.Acquire(one.Device, default, "Graph", link, []));
        }
        finally
        {
            resume.Set();
            await opening.WaitAsync(Limit, ct);
        }

        Assert.False(midi.PostLive(pendingTrack, 0x90, 60, 100, SystemMonotonicClock.Instance.Now));
        midi.ReclaimRoutes();
        using var reclaimed = registry.Acquire(one.Device, default, "Graph",
            new DescribedPluginLink(shape, 1, TimeSpan.Zero, false, 0, new PluginDataPlane(first, 1, shape)), []);
        Assert.True(reclaimed.Instance.IsAttached);

        PluginStageSpec Stage(string path) => new(Guid.NewGuid(), "Effect", 48_000, shape.MaxFrames, shape.InputChannels,
            shape.OutputChannels, shape.SlotCount, shape.EventCapacity, shape.ParameterChangeCapacity, 1, 0, 0, path, 1, false);
    }

    [Fact]
    public async Task ABlockedRetiredGraphReader_PinsItsLeaseUntilTheBlockReturns()
    {
        var ct = TestContext.Current.CancellationToken;
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        await using var files = new PluginTestHost();
        using var registry = new PluginRegistry(restarted: false);
        var shape = new ExchangeOptions(64, 2, 2);
        var path = Path.Combine(files.Directory, "reader.bsx");
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        var link = new DescribedPluginLink(shape, 1, TimeSpan.Zero, false, 0, new PluginDataPlane(path, 1, shape));
        using var lease = registry.Acquire(Guid.NewGuid(), default, "Graph", link, []);
        using var engine = new AudioEngine(48_000, 64, streamFromDisk: false, trackRetirements: true);
        var builder = new AudioGraphBuilder();
        builder.ConnectToMaster(builder.AddNode(new BarrierNode(entered, resume, ct)));
        engine.Publish(builder.Build(64, new MixerStripState()));
        var driver = new OfflineAudioDriver(engine);
        var rendering = Task.Run(() => driver.Render(new float[128], 64), ct);
        AudioEngine.RenderFence fence;
        try
        {
            Assert.True(entered.Wait(Limit, ct));
            engine.Publish(AudioGraph.Silent(64));
            fence = engine.RetireReaders();
            Assert.False(fence.IsComplete);
            Assert.True(lease.Instance.IsAttached);
        }
        finally
        {
            resume.Set();
            await rendering.WaitAsync(Limit, ct);
        }

        Assert.True(fence.IsComplete);
        lease.Dispose();
        registry.Reclaim();
        Assert.False(lease.Instance.IsAttached);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewerGraphDuringPreparation_SupersedesTheOldCandidate(bool afterRealization)
    {
        var ct = TestContext.Current.CancellationToken;
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        await using var files = new PluginTestHost();
        var shape = new ExchangeOptions(64, 2, 2);
        var path = Path.Combine(files.Directory, "graph.bsx");
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        using var registry = new PluginRegistry(restarted: false, beforeAttach: _ =>
        {
            if (!afterRealization)
            {
                Pause();
            }
        });
        using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: registry);
        using var host = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: false, test: true, startThread: false, plugins: registry,
            beforeGraphCommit: load =>
            {
                if (afterRealization && load.GraphId == 1)
                {
                    Pause();
                }
            });
        host.Apply(new SetAudio(1, true, null, 48_000, 64, 0, 64, false));
        host.RunPending();
        var engine = Assert.IsType<AudioEngine>(host.Engine);
        var before = engine.Graph;
        var builder = new AudioGraphDescriptionBuilder();
        var device = Guid.NewGuid();
        builder.ConnectToMaster(builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, device, "Effect")
        {
            Link = new DescribedPluginLink(shape, 1, TimeSpan.Zero, false, 0, new PluginDataPlane(path, 1, shape)),
        }));
        var oldImage = Path.Combine(files.Directory, "old.bsgr");
        File.WriteAllBytes(oldImage, AudioGraphImage.ToArray(builder.Build(0, [device])));
        var newImage = Path.Combine(files.Directory, "new.bsgr");
        File.WriteAllBytes(newImage, AudioGraphImage.ToArray(AudioGraphDescription.Empty));
        host.Apply(new LoadAudioGraph(1, oldImage, 48_000, 64));
        var realization = Task.Run(host.RunPending, ct);
        try
        {
            Assert.True(entered.Wait(Limit, ct));
            Assert.Same(before, engine.Graph);
            host.Apply(new LoadAudioGraph(2, newImage, 48_000, 64));
        }
        finally
        {
            resume.Set();
            await realization.WaitAsync(Limit, ct);
        }

        var reports = new List<EngineMessage>();
        host.Report(reports.Add);
        Assert.Collection(reports.OfType<AudioGraphLoaded>(),
            load => { Assert.Equal(1, load.GraphId); Assert.False(load.Applied); },
            load => { Assert.Equal(2, load.GraphId); Assert.True(load.Applied); });

        void Pause()
        {
            entered.Set();
            Assert.True(resume.Wait(Limit, ct));
        }
    }

    [Fact]
    public async Task ABlockedReclaim_DoesNotHoldTheRegistryGate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var shape = new ExchangeOptions(64, 0, 0);
        var link = new DescribedPluginLink(shape, 1, TimeSpan.Zero, false, 0, null);
        using var registry = new PluginRegistry(restarted: false, beforeReclaim: () =>
        {
            entered.Set();
            Assert.True(resume.Wait(Limit, ct));
        });
        registry.Acquire(Guid.NewGuid(), default, "Retiring", link, []).Dispose();
        var reclaiming = Task.Run(registry.Reclaim, ct);
        try
        {
            Assert.True(entered.Wait(Limit, ct));
            using var next = await Task.Run(() => registry.Acquire(Guid.NewGuid(), default, "Unrelated", link, []), ct).WaitAsync(Limit, ct);
        }
        finally
        {
            resume.Set();
            await reclaiming.WaitAsync(Limit, ct);
        }
    }

    [Fact]
    public void LiveSourceRemoval_IsAcknowledgedAfterRelease_NotWhenUnbound()
    {
        var set = new LiveSourceSet();
        var source = new CountedSource();
        set.Add(source);
        set.Render(default, []);

        var fence = set.RemoveAndTrack(source);
        Assert.False(fence.IsComplete);
        Assert.Equal(0, source.Released);

        set.Render(default, []);
        Assert.True(fence.IsComplete);
        Assert.Equal(1, source.Released);
    }

    [Fact]
    public async Task PreparedRouteSelections_DoNotChangeThePublishedSourceOrListener_UntilValidated()
    {
        var ct = TestContext.Current.CancellationToken;
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var processor = new AttachedPluginInstance(new ExchangeOptions(64, 0, 0), 1, TimeSpan.Zero, false);
        var firstSource = new PluginNode(processor, "First source", 64);
        var nextSource = new PluginNode(processor, "Next source", 64);
        var firstTarget = new PluginNode(processor, "First target", 64);
        var nextTarget = new PluginNode(processor, "Next target", 64);
        var from = Guid.NewGuid();
        var to = Guid.NewGuid();
        var nextFrom = Guid.NewGuid();
        var nextTo = Guid.NewGuid();
        var attempts = 0;
        using var midi = new MidiEngine(restarted: false, startThreads: false, beforeRouteCommit: _ =>
        {
            if (Interlocked.Increment(ref attempts) == 2)
            {
                entered.Set();
                Assert.True(resume.Wait(Limit, ct));
            }
        });
        midi.UseInstruments(new Dictionary<Guid, (PluginNode, int)>
        {
            [from] = (firstSource, 0),
            [to] = (firstTarget, 0),
            [nextFrom] = (nextSource, 0),
            [nextTo] = (nextTarget, 0),
        });
        var route = new SetRoute(1, Guid.Empty, -1, 960, [], to, from);
        Assert.Empty(midi.Apply(route));
        var replacing = Task.Run(() => midi.Apply(route with { Instrument = nextTo, Source = nextFrom }), ct);
        try
        {
            Assert.True(entered.Wait(Limit, ct));
            Assert.Equal(1, firstSource.EventOutput.Count);
            Assert.Equal(1, Assert.IsType<LiveSourceSet>(firstTarget.LiveSource).Count);
            Assert.Equal(0, nextSource.EventOutput.Count);
            Assert.Null(nextTarget.LiveSource);
            Assert.Empty(midi.Apply(new RemoveRoute(1)));
        }
        finally
        {
            resume.Set();
            await replacing.WaitAsync(Limit, ct);
        }

        Assert.Equal(0, firstSource.EventOutput.Count);
        Assert.Equal(0, Assert.IsType<LiveSourceSet>(firstTarget.LiveSource).Count);
        Assert.Equal(0, nextSource.EventOutput.Count);
        Assert.Null(nextTarget.LiveSource);
    }

    [Fact]
    public async Task WholeGraphActivation_PinsOldBindingsAndReleasesBeforeFirstNewNote()
    {
        var ct = TestContext.Current.CancellationToken;
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        using var engine = new AudioEngine(48_000, 64, streamFromDisk: false, trackRetirements: true);
        var sourceId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var oldSource = new PluginNode(new EventProcessor(60), "Old source", 64);
        var newSource = new PluginNode(new EventProcessor(61), "New source", 64);
        var instrument = new EventProcessor();
        var target = new PluginNode(instrument, "Target", 64);
        var oldGraph = Graph(oldSource, new BarrierNode(entered, resume, ct));
        var newGraph = Graph(newSource);
        Assert.Empty(midi.Apply(new SetRoute(1, Guid.NewGuid(), -1, 960, [], targetId, sourceId)));
        Assert.Equal(MidiEngine.RoutingCommit.Published, Prepare(oldGraph, oldSource)());
        var driver = new OfflineAudioDriver(engine);
        var rendering = Task.Run(() => driver.Render(new float[128], 64), ct);
        try
        {
            Assert.True(entered.Wait(Limit, ct));
            var stale = Prepare(newGraph, newSource);
            Assert.Empty(midi.Apply(new SetRoute(2, Guid.NewGuid(), -1, 960, [], targetId)));
            Assert.Equal(MidiEngine.RoutingCommit.Stale, stale());
            Assert.Same(oldGraph, engine.Graph);
            Assert.Equal(MidiEngine.RoutingCommit.Published, Prepare(newGraph, newSource)());
        }
        finally
        {
            resume.Set();
            await rendering.WaitAsync(Limit, ct);
        }

        Assert.Collection(instrument.Blocks[0], e =>
        {
            Assert.Equal(PluginEventKind.NoteOn, e.Kind);
            Assert.Equal(60, e.Data1);
        });
        driver.Render(new float[128], 64);
        Assert.Collection(instrument.Blocks[1],
            e => AssertRelease(e, 60),
            e =>
            {
                Assert.Equal(PluginEventKind.NoteOn, e.Kind);
                Assert.Equal(61, e.Data1);
            });
        Assert.Empty(midi.Apply(new RemoveRoute(1)));
        driver.Render(new float[128], 64);
        Assert.Collection(instrument.Blocks[2], e => AssertRelease(e, 61));

        Func<MidiEngine.RoutingCommit> Prepare(AudioGraph graph, PluginNode source)
        {
            var instruments = new Dictionary<Guid, (PluginNode, int)> { [sourceId] = (source, 0), [targetId] = (target, 0) };
            engine.PreparePublication(graph);
            return midi.PrepareInstruments(engine, graph, instruments, () => engine.CommitPublication(graph));
        }

        AudioGraph Graph(PluginNode source, AudioNode? barrier = null)
        {
            var builder = new AudioGraphBuilder();
            var gate = barrier is null ? -1 : builder.AddNode(barrier);
            var from = builder.AddNode(source);
            var to = builder.AddNode(target);
            if (gate >= 0)
            {
                builder.Connect(gate, from);
            }

            builder.Connect(from, to);
            builder.ConnectToMaster(to);
            return builder.Build(64, new MixerStripState());
        }

        static void AssertRelease(PluginEvent e, int note)
        {
            Assert.Equal(PluginEventKind.NoteOff, e.Kind);
            Assert.Equal(note, e.Data1);
        }
    }

    [Fact]
    public void SoftwareRetirement_ReleasesHeldNotesAfterPanicAndBeforeReplacementStarts()
    {
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        var track = Guid.NewGuid();
        Assert.Empty(midi.Apply(new OpenOutput(1, "test", "output", "Output", Forwarded: true, Scheduled: false)));
        Assert.Empty(midi.Apply(new SetSlots([1])));
        var route = new SetRoute(1, track, 1, 960, []);
        Assert.Empty(midi.Apply(route));
        Assert.True(midi.PostLive(track, 0x90, 60, 100, SystemMonotonicClock.Instance.Now));
        midi.Playback.Pump();
        var sounded = Assert.IsType<MidiBatch>(midi.Outbound.Drain());
        Assert.Equal(new byte[] { 0x90, 60, 100 }, Assert.Single(sounded.Events).Bytes.ToArray());

        Assert.Empty(midi.Apply(new Panic()));
        Assert.Empty(midi.Apply(route));
        Assert.True(midi.PostLive(track, 0x90, 61, 100, SystemMonotonicClock.Instance.Now));
        midi.PumpRoutes();
        midi.Playback.Pump();

        var batch = Assert.IsType<MidiBatch>(midi.Outbound.Drain());
        var output = batch.Events.Where(e => e.Kind == MidiEventKind.Output).Select(e => e.Bytes.ToArray()).ToArray();
        Assert.Equal(new byte[] { 0xB0, 64, 0 }, output[0]);
        Assert.Equal(new byte[] { 0xB0, 123, 0 }, output[1]);
        Assert.Equal(new byte[] { 0xB0, 120, 0 }, output[2]);
        Assert.Equal(new byte[] { 0x80, 60, 64 }, output[^2]);
        Assert.Equal(new byte[] { 0x90, 61, 100 }, output[^1]);
    }

    [Fact]
    public void RetiringGraphSource_ReleasesItsExternalNotesBeforeTheNewSourceSounds()
    {
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        using var engine = new AudioEngine(48_000, 64, streamFromDisk: false, trackRetirements: true);
        var sourceId = Guid.NewGuid();
        Assert.Empty(midi.Apply(new OpenOutput(1, "test", "output", "Output", Forwarded: true, Scheduled: false)));
        Assert.Empty(midi.Apply(new SetRoute(1, Guid.NewGuid(), 1, 960, [], Source: sourceId)));
        var driver = new OfflineAudioDriver(engine);
        Publish(60);
        driver.Render(new float[128], 64);
        midi.PumpRoutes();
        midi.Playback.Pump();
        Assert.Equal(new byte[] { 0x90, 60, 100 }, Assert.Single(Assert.IsType<MidiBatch>(midi.Outbound.Drain()).Events).Bytes.ToArray());

        Publish(61);
        driver.Render(new float[128], 64);
        midi.PumpRoutes();
        midi.Playback.Pump();
        var changes = Assert.IsType<MidiBatch>(midi.Outbound.Drain()).Events;
        Assert.Collection(changes,
            e => Assert.Equal(new byte[] { 0x80, 60, 64 }, e.Bytes.ToArray()),
            e => Assert.Equal(new byte[] { 0x90, 61, 100 }, e.Bytes.ToArray()));

        void Publish(int note)
        {
            var source = new PluginNode(new EventProcessor(note), "Source", 64);
            var builder = new AudioGraphBuilder();
            builder.ConnectToMaster(builder.AddNode(source));
            var graph = builder.Build(64, new MixerStripState());
            engine.PreparePublication(graph);
            Assert.Equal(MidiEngine.RoutingCommit.Published,
                midi.PrepareInstruments(engine, graph, new Dictionary<Guid, (PluginNode, int)> { [sourceId] = (source, 0) },
                    () => engine.CommitPublication(graph))());
        }
    }

    private sealed class EventProcessor(int? note = null) : IPluginProcessor
    {
        public event EventHandler<NotificationKind>? Changed { add { } remove { } }
        public int MaxBlockFrames => 64;
        public int InputChannels => 0;
        public int OutputChannels => 2;
        public int SidechainChannels => 0;
        public int EventCapacity => 16;
        public int ReportedLatencyFrames => 0;
        public List<PluginEvent[]> Blocks { get; } = [];
        public bool QueueParameterChange(uint parameterId, double normalizedValue, int sampleOffset) => true;

        public BlockOutcome ProcessBlock(int frames, ReadOnlySpan<float> input, Span<float> output, ReadOnlySpan<PluginEvent> inputEvents,
            Span<PluginEvent> outputEvents, in TransportState transport, ReadOnlySpan<float> sidechain = default)
        {
            Blocks.Add(inputEvents.ToArray());
            output.Clear();
            if (note is { } key && Blocks.Count == 1)
            {
                outputEvents[0] = PluginEvent.NoteOn(0, 0, key, 100);
                return new BlockOutcome(ProcessOutcome.Processed, 1, false);
            }

            return new BlockOutcome(ProcessOutcome.Processed, 0, false);
        }
    }

    private sealed class BarrierNode(ManualResetEventSlim entered, ManualResetEventSlim resume, CancellationToken stop) : AudioNode
    {
        public override void Render(in AudioRenderContext context, StereoBuffer input, StereoBuffer output)
        {
            entered.Set();
            resume.Wait(Limit, stop);
        }
    }

    private sealed class CountedSource : ILiveEventSource
    {
        public int Released { get; private set; }

        public int Render(in AudioRenderContext context, Span<PluginEvent> events) => 0;

        public int Release(Span<PluginEvent> events)
        {
            Released++;
            return 0;
        }
    }
}
