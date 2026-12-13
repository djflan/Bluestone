using System.Runtime.CompilerServices;
using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Time;
using Bluestone.Engine;
using Bluestone.Engine.Protocol;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Signal;
using Bluestone.Signal.Live;
using Bluestone.Tests.Integration.Plugins;

namespace Bluestone.Tests.Integration.Engine;

public sealed class PluginLeaseTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public void OutputChanges_ReleaseOnlyChangedSlots_AndUnchangedMapsPreserveAllPlaybackState()
    {
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        Assert.Empty(midi.Apply(new OpenOutput(1, "test", "one", "One", Forwarded: true, Scheduled: false)));
        Assert.Empty(midi.Apply(new OpenOutput(2, "test", "two", "Two", Forwarded: true, Scheduled: false)));
        Assert.Empty(midi.Apply(new SetSlots([1, 2])));
        midi.Playback.Pump();
        Drain();

        var channel = MidiChannel.FromIndex(0);
        var firstTrack = CreateHeldTrack("First", 60);
        var secondTrack = CreateHeldTrack("Second", 62);
        var sequence = new Bluestone.Domain.Sequencing.Sequence(TempoMap.Constant(new Ppqn(960), Tempo.Default),
            MeterMap.Constant(new Ppqn(960), TimeSignature.CommonTime), [firstTrack, secondTrack], []);
        var firstPart = new Bluestone.Playback.PlanPart(0, [.. firstTrack.ArrangedEvents.Select((e, i) => new SignalEvent(e, 0, i))]);
        var secondPart = new Bluestone.Playback.PlanPart(1, [.. secondTrack.ArrangedEvents.Select((e, i) => new SignalEvent(e, 1, i))]);
        var plan = Bluestone.Playback.PlaybackPlanCompiler.Compile(sequence, [firstPart, secondPart]);
        midi.Playback.Load(plan);
        midi.Playback.Pump();
        Drain();
        midi.Playback.Play(Tick.Zero);
        midi.Playback.Pump();
        var started = Drain();
        Assert.Contains(started, e => e.Handle == 1 && e.Bytes.Span.SequenceEqual(new byte[] { 0xB0, 64, 127 }));
        Assert.Contains(started, e => e.Handle == 1 && e.Bytes.Span.SequenceEqual(new byte[] { 0x90, 60, 127 }));
        Assert.Contains(started, e => e.Handle == 2 && e.Bytes.Span.SequenceEqual(new byte[] { 0xB0, 64, 127 }));
        Assert.Contains(started, e => e.Handle == 2 && e.Bytes.Span.SequenceEqual(new byte[] { 0x90, 62, 127 }));

        Assert.Empty(midi.Apply(new OpenOutput(3, "test", "unused", "Unused", Forwarded: true, Scheduled: false)));
        midi.Playback.Pump();
        Assert.Empty(Drain());
        Assert.Empty(midi.Apply(new OpenOutput(4, "test", "also-unused", "Also unused", Forwarded: true, Scheduled: false)));
        midi.Playback.Pump();
        Assert.Empty(Drain());
        Assert.Empty(midi.Apply(new SetSlots([1, 2])));
        midi.Playback.Pump();
        Assert.Empty(Drain());
        Assert.Empty(midi.Apply(new CloseOutput(4)));
        midi.Playback.Pump();
        Assert.Empty(Drain());

        midi.Playback.Stop();
        midi.Playback.Pump();
        var stopped = Drain();
        Assert.Contains(stopped, e => e.Handle == 1 && e.Bytes.Span.SequenceEqual(new byte[] { 0xB0, 64, 0 }));
        Assert.Contains(stopped, e => e.Handle == 1 && e.Bytes.Span.SequenceEqual(new byte[] { 0x80, 60, 64 }));
        Assert.Contains(stopped, e => e.Handle == 2 && e.Bytes.Span.SequenceEqual(new byte[] { 0xB0, 64, 0 }));
        Assert.Contains(stopped, e => e.Handle == 2 && e.Bytes.Span.SequenceEqual(new byte[] { 0x80, 62, 64 }));

        midi.Playback.Play(Tick.Zero);
        midi.Playback.Pump();
        Drain();
        Assert.Empty(midi.Apply(new SetSlots([3, 2])));
        midi.Playback.Pump();
        var changed = Drain();
        Assert.Contains(changed, e => e.Handle == 1 && e.Bytes.Span.SequenceEqual(new byte[] { 0xB0, 64, 0 }));
        Assert.Contains(changed, e => e.Handle == 1 && e.Bytes.Span.SequenceEqual(new byte[] { 0x80, 60, 64 }));
        Assert.DoesNotContain(changed, e => e.Handle == 2 && e.Bytes.Span.SequenceEqual(new byte[] { 0xB0, 64, 0 }));
        Assert.DoesNotContain(changed, e => e.Handle == 2 && e.Bytes.Span.SequenceEqual(new byte[] { 0x80, 62, 64 }));

        midi.Playback.Stop();
        midi.Playback.Pump();
        var finalStop = Drain();
        Assert.Contains(finalStop, e => e.Handle == 2 && e.Bytes.Span.SequenceEqual(new byte[] { 0xB0, 64, 0 }));
        Assert.Contains(finalStop, e => e.Handle == 2 && e.Bytes.Span.SequenceEqual(new byte[] { 0x80, 62, 64 }));

        MidiEvent[] Drain()
        {
            var events = new List<MidiEvent>();
            while (midi.Outbound.Drain() is { } batch)
            {
                events.AddRange(batch.Events);
            }

            return [.. events];
        }

        Bluestone.Domain.Sequencing.Track CreateHeldTrack(string name, int note) =>
            Bluestone.Domain.Sequencing.Track.FromEvents(Bluestone.Domain.Sequencing.TrackId.New(), name, [
                new Bluestone.Domain.Sequencing.ControllerEvent(Tick.Zero, channel, ControllerNumber.SustainPedal, ControlValue.FromSevenBit(127)),
                new Bluestone.Domain.Sequencing.NoteEvent(Tick.Zero, new TickSpan(96_000), channel, new NoteNumber(note), Velocity.Max),
            ]);
    }

    [Fact]
    public void ForwardedStarts_ReserveSpaceForPedalUpAndNoteOffWhenTheRingIsOtherwiseFull()
    {
        using var ring = new OutboundRing(17 + EngineLimits.MaxMidiMessageBytes);
        var endpoint = new EndpointDescriptor(new EndpointId("test", "local"), "Local", EndpointDirection.Output, EndpointTransport.Software, EndpointCapabilities.None);
        using var output = new ForwardingOutput(3, endpoint, ring);

        Assert.Equal(SendResult.Sent, output.Send([0xB0, 64, 127], MidiTimestamp.Immediate));
        Assert.Equal(SendResult.Sent, output.Send([0x90, 60, 100], MidiTimestamp.Immediate));
        Assert.Equal(SendResult.QueueFull, output.Send(new byte[EngineLimits.MaxMidiMessageBytes], MidiTimestamp.Immediate));
        Assert.Equal(SendResult.Sent, output.Send([0xB0, 64, 0], MidiTimestamp.Immediate));
        Assert.Equal(SendResult.Sent, output.Send([0x80, 60, 0], MidiTimestamp.Immediate));

        var events = new List<MidiEvent>();
        while (ring.Drain() is { } batch)
        {
            events.AddRange(batch.Events);
        }

        Assert.Equal(["B0407F", "903C64", "B04000", "803C00"], events.Select(e => Convert.ToHexString(e.Bytes.Span)));
        Assert.Equal(1, ring.Dropped);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(123)]
    public void ChannelAllNotesOff_ConsumesOnlyNoteReservationsAndPreservesSustain(int controller)
    {
        using var ring = new OutboundRing(17 + EngineLimits.MaxMidiMessageBytes);
        var endpoint = new EndpointDescriptor(new EndpointId("test", "reset"), "Reset", EndpointDirection.Output, EndpointTransport.Software, EndpointCapabilities.None);
        using var output = new ForwardingOutput(4, endpoint, ring);
        var large = new byte[EngineLimits.MaxMidiMessageBytes];

        Assert.Equal(SendResult.Sent, output.Send([0xB0, 64, 127], MidiTimestamp.Immediate));
        Assert.Equal(SendResult.Sent, output.Send([0x90, 60, 100], MidiTimestamp.Immediate));
        Assert.Equal(SendResult.QueueFull, output.Send(large, MidiTimestamp.Immediate));
        Assert.Equal(SendResult.Sent, output.Send([0xB0, (byte)controller, 0], MidiTimestamp.Immediate));
        Drain();
        Assert.Equal(SendResult.QueueFull, output.Send(large, MidiTimestamp.Immediate));

        Assert.Equal(SendResult.Sent, output.Send([0xB0, 64, 0], MidiTimestamp.Immediate));
        Drain();
        Assert.Equal(SendResult.Sent, output.Send(large, MidiTimestamp.Immediate));

        void Drain()
        {
            while (ring.Drain() is not null)
            {
            }
        }
    }

    [Fact]
    public void AStalledRelease_IsRetriedAfterTheRingDrains_WithoutForgettingTheHeldNote()
    {
        using var ring = new OutboundRing(17 + EngineLimits.MaxMidiMessageBytes);
        var endpoint = new EndpointDescriptor(new EndpointId("test", "retry"), "Retry", EndpointDirection.Output, EndpointTransport.Software, EndpointCapabilities.None);
        using var output = new ForwardingOutput(5, endpoint, ring);
        Assert.Equal(SendResult.Sent, output.Send([0x90, 60, 100], MidiTimestamp.Immediate));

        // Model a previously mis-accounted terminal message: the start is still tracked, but its token has been consumed.
        Assert.True(ring.TryWrite(MidiEventKind.Output, 5, 0, [0xB0, 123, 0], 0, 17 + 3));
        while (ring.TryWrite(MidiEventKind.Output, 6, 0, [0xF8, 0xF8, 0xF8]))
        {
        }

        Assert.Equal(0, output.ReleaseOutstanding(1, out var complete));
        Assert.False(complete);
        Drain();
        Assert.Equal(1, output.ReleaseOutstanding(1, out complete));
        Assert.True(complete);
        Assert.Contains(Assert.IsType<MidiBatch>(ring.Drain()).Events, e => e.Bytes.Span.SequenceEqual(new byte[] { 0x80, 60, 0 }));

        void Drain()
        {
            while (ring.Drain() is not null)
            {
            }
        }
    }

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetiringRoute_KeepsItsEffectLeaseUntilReleaseIsAcknowledgedOrTheWorkerFails(bool workerFails)
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new ScratchFolder();
        using var registry = new PluginRegistry(restarted: false);
        using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: registry);
        var shape = new ExchangeOptions(64, 0, 0, slotCount: 4, eventCapacity: 8, parameterChangeCapacity: 0);
        var path = Path.Combine(folder.Path, "retiring-effect.bsx");
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        var link = new DescribedPluginLink(shape, 1, TimeSpan.FromMilliseconds(100), false, 0, new PluginDataPlane(path, 1, shape));
        var device = Guid.NewGuid();
        var lease = registry.Acquire(device, new PluginRegistry.Driver(1, null), "Effect", link, []);
        var instance = lease.Instance;
        var effect = new PluginStageSpec(device, "Effect", 48_000, 64, 0, 0, shape.SlotCount, shape.EventCapacity,
            shape.ParameterChangeCapacity, 1, link.CollectWait.Ticks, 0, path, 1, false);
        var route = EngineRoute.Create(new SetRoute(1, Guid.NewGuid(), 0, 960,
            [new RouteStageSpec("Effect", -1, [], effect)]), null, midi.Playback, midi.Meter, _ => instance, out _);
        route.Leases.Add(lease);
        route.Post(LiveEvent.NoteOn(0, 0, 60, 100), TimeSpan.Zero);

        using var pumped = new ManualResetEventSlim();
        Exception? pumpFailure = null;
        var pumping = new Thread(() =>
        {
            try
            {
                route.Pump(TimeSpan.Zero, 120);
            }
            catch (Exception ex)
            {
                pumpFailure = ex;
            }
            finally
            {
                pumped.Set();
            }
        });
        pumping.Start();
        Assert.True(TryBegin(worker, out var first));
        Assert.Equal(0, first.BlockIndex);
        Assert.True(pumped.Wait(Limit, ct));
        pumping.Join();
        if (pumpFailure is not null)
        {
            throw new InvalidOperationException("The route failed while processing its input.", pumpFailure);
        }

        worker.CompleteBlock(ref first, BlockStatus.Ok);
        route.BeginRetirement();

        Assert.False(route.CanCompleteRetirement());
        Assert.False(route.Completion.IsComplete);
        Assert.True(instance.IsAttached);
        Assert.True(TryBegin(worker, out var release));
        Assert.Equal(1, release.BlockIndex);
        Assert.Equal(1, release.InputEventCount);
        var e = default(PluginEvent);
        Assert.True(release.TryReadInputEvent(0, ref e));
        Assert.Equal((PluginEventKind.NoteOff, 60), (e.Kind, (int)e.Data1));
        Assert.False(route.CanCompleteRetirement());
        Assert.False(route.Completion.IsComplete);

        worker.CompleteBlock(ref release, workerFails ? BlockStatus.PluginError : BlockStatus.Ok);
        Assert.True(route.CanCompleteRetirement());
        route.CompleteRetirement();
        route.DropLeases();
        registry.Reclaim();

        Assert.True(route.Completion.IsComplete);
        Assert.False(instance.IsAttached);

        static bool TryBegin(WorkerBlockExchange exchange, out WorkerBlock block)
        {
            for (var attempt = 0; attempt < 100_000; attempt++)
            {
                if (exchange.TryBeginBlock(out block))
                {
                    return true;
                }

                Thread.Yield();
            }

            block = default;
            return false;
        }
    }

    [Fact]
    public void RetiringEffectRoute_ReleasesSustainEvenWhenItsNotesHaveEnded()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new ScratchFolder();
        using var registry = new PluginRegistry(restarted: false);
        using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: registry);
        var shape = new ExchangeOptions(64, 0, 0, slotCount: 4, eventCapacity: 8, parameterChangeCapacity: 0);
        var path = Path.Combine(folder.Path, "retiring-sustain.bsx");
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        var link = new DescribedPluginLink(shape, 1, TimeSpan.FromMilliseconds(100), false, 0,
            new PluginDataPlane(path, 1, shape));
        var device = Guid.NewGuid();
        var lease = registry.Acquire(device, new PluginRegistry.Driver(1, null), "Effect", link, []);
        var effect = new PluginStageSpec(device, "Effect", 48_000, 64, 0, 0, shape.SlotCount, shape.EventCapacity,
            shape.ParameterChangeCapacity, 1, link.CollectWait.Ticks, 0, path, 1, false);
        var route = EngineRoute.Create(new SetRoute(1, Guid.NewGuid(), -1, 960,
            [new RouteStageSpec("Effect", -1, [], effect)]), null, midi.Playback, midi.Meter, _ => lease.Instance, out _);
        route.Leases.Add(lease);
        Assert.True(LiveEvent.TryFromMidi(0, 0xB0, 64, 127, out var pedalDown));
        Assert.True(LiveEvent.TryFromMidi(0, 0x90, 60, 100, out var noteOn));
        Assert.True(LiveEvent.TryFromMidi(0, 0x80, 60, 0, out var noteOff));
        route.Post(pedalDown, TimeSpan.Zero);
        route.Post(noteOn, TimeSpan.Zero);
        route.Post(noteOff, TimeSpan.Zero);

        using var pumped = new ManualResetEventSlim();
        Exception? pumpFailure = null;
        var pumping = new Thread(() =>
        {
            try
            {
                route.Pump(TimeSpan.Zero, 120);
            }
            catch (Exception ex)
            {
                pumpFailure = ex;
            }
            finally
            {
                pumped.Set();
            }
        });
        pumping.Start();
        Assert.True(TryBegin(worker, out var original));
        Assert.Equal(3, original.InputEventCount);
        worker.CompleteBlock(ref original, BlockStatus.Ok);
        Assert.True(pumped.Wait(Limit, ct));
        pumping.Join();
        if (pumpFailure is not null)
        {
            throw new InvalidOperationException("The route failed while processing its input.", pumpFailure);
        }

        route.BeginRetirement();
        Assert.False(route.CanCompleteRetirement());
        Assert.True(TryBegin(worker, out var release));
        Assert.Equal(1, release.InputEventCount);
        var released = default(PluginEvent);
        Assert.True(release.TryReadInputEvent(0, ref released));
        Assert.Equal((PluginEventKind.ControlChange, 64, 0), (released.Kind, (int)released.Data1, (int)released.Data2));
        Assert.False(route.CanCompleteRetirement());
        worker.CompleteBlock(ref release, BlockStatus.Ok);
        Assert.True(route.CanCompleteRetirement());
        route.CompleteRetirement();
        route.DropLeases();
        registry.Reclaim();

        static bool TryBegin(WorkerBlockExchange exchange, out WorkerBlock block)
        {
            for (var attempt = 0; attempt < 100_000; attempt++)
            {
                if (exchange.TryBeginBlock(out block))
                {
                    return true;
                }

                Thread.Yield();
            }

            block = default;
            return false;
        }
    }

    [Fact]
    public void SuccessorRoute_WaitsForThePriorOwnerReleaseThenProcessesInput()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new ScratchFolder();
        using var registry = new PluginRegistry(restarted: false);
        using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: registry);
        var shape = new ExchangeOptions(64, 0, 0, slotCount: 4, eventCapacity: 8, parameterChangeCapacity: 0);
        var path = Path.Combine(folder.Path, "handoff-effect.bsx");
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        var link = new DescribedPluginLink(shape, 1, TimeSpan.FromMilliseconds(100), false, 0, new PluginDataPlane(path, 1, shape));
        var device = Guid.NewGuid();
        var effect = new PluginStageSpec(device, "Effect", 48_000, 64, 0, 0, shape.SlotCount, shape.EventCapacity,
            shape.ParameterChangeCapacity, 1, link.CollectWait.Ticks, 0, path, 1, false);
        var firstLease = registry.Acquire(device, new PluginRegistry.Driver(1, null), "Effect", link, []);
        var instance = firstLease.Instance;
        var firstRoute = EngineRoute.Create(new SetRoute(1, Guid.NewGuid(), 0, 960,
            [new RouteStageSpec("Effect", -1, [], effect)]), null, midi.Playback, midi.Meter, _ => instance, out _);
        firstRoute.Leases.Add(firstLease);
        firstRoute.Post(LiveEvent.NoteOn(0, 0, 60, 100), TimeSpan.Zero);

        using var firstDone = new ManualResetEventSlim();
        var firstPump = new Thread(() =>
        {
            firstRoute.Pump(TimeSpan.Zero, 120);
            firstDone.Set();
        });
        firstPump.Start();
        Assert.True(TryBegin(worker, out var first));
        Assert.Equal(0, first.BlockIndex);
        Assert.True(firstDone.Wait(Limit, ct));
        firstPump.Join();
        worker.CompleteBlock(ref first, BlockStatus.Ok);
        firstRoute.BeginRetirement();
        Assert.False(firstRoute.CanCompleteRetirement());

        var superseded = registry.Acquire(device, new PluginRegistry.Driver(2, null), "Effect", link, []);
        var nextLease = registry.Acquire(device, new PluginRegistry.Driver(3, null), "Effect", link, []);
        superseded.Dispose();
        Assert.Same(instance, nextLease.Instance);
        Assert.False(nextLease.CanActivate);
        var nextRoute = EngineRoute.Create(new SetRoute(3, Guid.NewGuid(), 0, 960,
            [new RouteStageSpec("Effect", -1, [], effect)]), null, midi.Playback, midi.Meter, _ => instance, out _);
        nextRoute.Leases.Add(nextLease);
        nextRoute.Post(LiveEvent.NoteOn(0, 0, 62, 100), TimeSpan.Zero);
        nextRoute.Pump(TimeSpan.Zero, 120);
        Assert.False(nextLease.CanActivate);

        Assert.True(TryBegin(worker, out var release));
        Assert.Equal(1, release.BlockIndex);
        var released = default(PluginEvent);
        Assert.True(release.TryReadInputEvent(0, ref released));
        Assert.Equal((PluginEventKind.NoteOff, 60), (released.Kind, (int)released.Data1));
        Assert.False(firstRoute.CanCompleteRetirement());
        worker.CompleteBlock(ref release, BlockStatus.Ok);
        Assert.True(firstRoute.CanCompleteRetirement());
        firstRoute.CompleteRetirement();
        firstRoute.DropLeases();
        Assert.True(nextLease.CanActivate);

        using var nextDone = new ManualResetEventSlim();
        var nextPump = new Thread(() =>
        {
            nextRoute.Pump(TimeSpan.Zero, 120);
            nextDone.Set();
        });
        nextPump.Start();
        Assert.True(TryBegin(worker, out var successor));
        Assert.Equal(2, successor.BlockIndex);
        Assert.Equal(1, successor.InputEventCount);
        var started = default(PluginEvent);
        Assert.True(successor.TryReadInputEvent(0, ref started));
        Assert.Equal((PluginEventKind.NoteOn, 62), (started.Kind, (int)started.Data1));
        Assert.True(nextDone.Wait(Limit, ct));
        nextPump.Join();
        worker.CompleteBlock(ref successor, BlockStatus.Ok);

        static bool TryBegin(WorkerBlockExchange exchange, out WorkerBlock block)
        {
            for (var attempt = 0; attempt < 100_000; attempt++)
            {
                if (exchange.TryBeginBlock(out block))
                {
                    return true;
                }

                Thread.Yield();
            }

            block = default;
            return false;
        }
    }

    [Fact]
    public void PreparingAReplacementEffect_DoesNotDropTheActiveStagesReplyOrParameters()
    {
        using var folder = new ScratchFolder();
        var shape = new ExchangeOptions(64, 0, 0, slotCount: 4, eventCapacity: 8, parameterChangeCapacity: 1);
        var path = Path.Combine(folder.Path, "unpublished-effect.bsx");
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        using var instance = new AttachedPluginInstance(shape, 2, TimeSpan.Zero, bypassOnFailure: false);
        instance.Attach(new PluginDataPlane(path, 1, shape));
        var active = new EnginePluginStage(instance);
        var events = new LiveEventBuffer(8);

        active.Process(new LiveBlock(0, 64, 64), [LiveEvent.NoteOn(0, 0, 60, 100)], events);
        Assert.True(worker.TryBeginBlock(out var first));
        Assert.True(first.TryWriteOutputEvent(PluginEvent.NoteOn(0, 0, 60, 100)));
        worker.CompleteBlock(ref first, BlockStatus.Ok);

        active.Process(new LiveBlock(64, 128, 64), [LiveEvent.NoteOff(64, 0, 60)], events);
        Assert.True(Assert.Single(events.Events.ToArray()).IsNoteOn);
        Assert.True(worker.TryBeginBlock(out var second));
        Assert.True(second.TryWriteOutputEvent(PluginEvent.NoteOff(0, 0, 60)));
        worker.CompleteBlock(ref second, BlockStatus.Ok);
        Assert.True(instance.QueueParameterChange(1, 0.5, 0));

        _ = new EnginePluginStage(instance);

        events.Clear();
        active.Process(new LiveBlock(128, 192, 64), [], events);
        Assert.True(Assert.Single(events.Events.ToArray()).IsNoteOff);
        Assert.True(worker.TryBeginBlock(out var third));
        Assert.Equal(1, third.ParameterChangeCount);
        worker.CompleteBlock(ref third, BlockStatus.Ok);
    }

    [Fact]
    public void ReusedMidiEffect_PrimesItsNewBindingAfterDepthFallback()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new ScratchFolder();
        var shape = new ExchangeOptions(64, 0, 0, slotCount: 4, eventCapacity: 4, parameterChangeCapacity: 0);
        var path = Path.Combine(folder.Path, "effect.bsx");
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        using var instance = new AttachedPluginInstance(shape, 1, TimeSpan.FromMilliseconds(50), bypassOnFailure: false);
        instance.Attach(new PluginDataPlane(path, 1, shape));
        var oldBinding = new EnginePluginStage(instance);
        var events = new LiveEventBuffer(16);
        var note = new[] { LiveEvent.NoteOn(0, 0, 60, 100) };

        for (var i = 0; i < 3; i++)
        {
            var block = new LiveBlock(i * 64, (i + 1) * 64, 64);
            RunAndComplete(oldBinding, block, i == 0 ? note : [], i);
        }

        Assert.True(instance.FellBack);
        Assert.Equal(2, instance.PipelineDepth);

        var delayed = new LiveBlock(192, 256, 64);
        RunAndComplete(oldBinding, delayed, [], 3, PluginEvent.NoteOn(0, 0, 60, 100));

        var next = new EnginePluginStage(instance);
        events.Clear();
        next.Process(new LiveBlock(256, 320, 64), [], events);

        Assert.Empty(events.Events.ToArray());

        void RunAndComplete(EnginePluginStage stage, LiveBlock block, LiveEvent[] input, int blockIndex, PluginEvent? result = null)
        {
            using var completed = new ManualResetEventSlim();
            Exception? failure = null;
            var processing = new Thread(() =>
            {
                try
                {
                    stage.Process(block, input, events);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    completed.Set();
                }
            });
            processing.Start();
            Assert.True(TryBegin(worker, out var pending), "The host did not submit the expected block.");
            Assert.Equal(blockIndex, pending.BlockIndex);
            Assert.True(completed.Wait(Limit, ct), "The plugin call did not meet its bounded collect deadline.");
            processing.Join();
            if (failure is not null)
            {
                throw new InvalidOperationException("The stage failed while processing a test block.", failure);
            }

            if (result is { } e)
            {
                Assert.True(pending.TryWriteOutputEvent(e));
            }

            worker.CompleteBlock(ref pending, BlockStatus.Ok);
        }

        static bool TryBegin(WorkerBlockExchange exchange, out WorkerBlock block)
        {
            for (var attempt = 0; attempt < 100_000; attempt++)
            {
                if (exchange.TryBeginBlock(out block))
                {
                    return true;
                }

                Thread.Yield();
            }

            block = default;
            return false;
        }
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
        var samples = new List<LeaseSample>();
        using var midi = new MidiEngine(restarted: false, startThreads: false, leaseTiming: new LeaseTiming(samples.Add));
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

        var rejected = Assert.Single(samples, s => s.Phase == LeasePhase.GraphCommitStale);
        Assert.Equal((0L, 0L, 1), (rejected.Start, rejected.End, rejected.Count));
        Assert.Equal(2, samples.Count(s => s.Phase == LeasePhase.GraphCommit));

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SoftwareRetirement_ReleasesHeldNotesAfterPanicAndBeforeReplacementStarts(bool removeFirst)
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
        if (removeFirst)
        {
            Assert.Empty(midi.Apply(new RemoveRoute(route.Route)));
        }

        Assert.Empty(midi.Apply(route));
        Assert.True(midi.PostLive(track, 0x90, 61, 100, SystemMonotonicClock.Instance.Now));
        midi.PumpRoutes();
        midi.Playback.Pump();

        var panic = Assert.IsType<MidiBatch>(midi.Outbound.Drain());
        var output = panic.Events.Where(e => e.Kind == MidiEventKind.Output && e.Bytes.Span[0] == 0xB0).Select(e => e.Bytes.ToArray()).ToArray();
        Assert.All(panic.Events, e => Assert.Equal(0xB0, e.Bytes.Span[0] & 0xF0));
        Assert.Collection(output,
            bytes => Assert.Equal(new byte[] { 0xB0, 64, 0 }, bytes),
            bytes => Assert.Equal(new byte[] { 0xB0, 123, 0 }, bytes),
            bytes => Assert.Equal(new byte[] { 0xB0, 120, 0 }, bytes));

        midi.ReclaimRoutes();
        midi.PumpRoutes();
        midi.Playback.Pump();
        var batch = Assert.IsType<MidiBatch>(midi.Outbound.Drain());
        Assert.Collection(batch.Events,
            e => Assert.Equal(new byte[] { 0x80, 60, 64 }, e.Bytes.ToArray()),
            e => Assert.Equal(new byte[] { 0x90, 61, 100 }, e.Bytes.ToArray()));
    }

    [Fact]
    public async Task StalledRouteRelease_DoesNotBlockReceiveOrActivePump()
    {
        var ct = TestContext.Current.CancellationToken;
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var midi = new MidiEngine(restarted: false, startThreads: false, beforeRouteRelease: _ =>
        {
            entered.Set();
            Assert.True(resume.Wait(Limit, ct));
        });
        var active = Guid.NewGuid();
        Assert.Empty(midi.Apply(new OpenOutput(1, "test", "output", "Output", Forwarded: true, Scheduled: false)));
        Assert.Empty(midi.Apply(new SetRoute(1, Guid.NewGuid(), 1, 960, [])));
        Assert.Empty(midi.Apply(new SetRoute(2, active, 1, 960, [])));
        Assert.Empty(midi.Apply(new SetThru(active)));
        Assert.Empty(midi.Apply(new RemoveRoute(1)));
        var input = midi.AddTestInput(1, "test", "Input");
        var reclaim = Task.Run(() =>
        {
            midi.PumpRoutes();
            midi.ReclaimRoutes();
        }, ct);
        Task? progress = null;
        try
        {
            Assert.True(entered.Wait(Limit, ct));
            progress = Task.Run(() =>
            {
                midi.Receive(input, [0x90, 67, 100], SystemMonotonicClock.Instance.Now);
                midi.PumpRoutes();
                midi.Playback.Pump();
            }, ct);
            await progress.WaitAsync(TimeSpan.FromSeconds(2), ct);
            var batch = Assert.IsType<MidiBatch>(midi.Outbound.Drain());
            Assert.Contains(batch.Events, e => e.Kind == MidiEventKind.Output && e.Bytes.Span.SequenceEqual(new byte[] { 0x90, 67, 100 }));
        }
        finally
        {
            resume.Set();
            await reclaim.WaitAsync(Limit, ct);
            if (progress is not null)
            {
                await progress.WaitAsync(Limit, ct);
            }
        }
    }

    [Fact]
    public void ARouteRetirementBacklog_IsDrainedInBoundedPasses()
    {
        const int routes = 40;
        var releases = new List<int>();
        using var midi = new MidiEngine(restarted: false, startThreads: false, beforeRouteRelease: releases.Add);
        Assert.Empty(midi.Apply(new OpenOutput(1, "test", "output", "Output", Forwarded: true, Scheduled: false)));
        for (var i = 0; i < routes; i++)
        {
            Assert.Empty(midi.Apply(new SetRoute(i, Guid.NewGuid(), 1, 960, [])));
            Assert.Empty(midi.Apply(new RemoveRoute(i)));
        }

        midi.PumpRoutes();
        midi.ReclaimRoutes();
        Assert.Equal(16, releases.Count);
        for (var i = 0; i < routes; i++)
        {
            midi.ReclaimRoutes();
        }

        Assert.Equal(Enumerable.Range(0, routes), releases);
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

    [Fact]
    public void ExternalSourceRoute_ResumesItsEffectAfterAReboundSourceReleaseIsAcknowledged()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new ScratchFolder();
        using var registry = new PluginRegistry(restarted: false);
        using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: registry);
        var shape = new ExchangeOptions(64, 0, 0, slotCount: 4, eventCapacity: 8, parameterChangeCapacity: 0);
        var path = Path.Combine(folder.Path, "rebound-external-effect.bsx");
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        var link = new DescribedPluginLink(shape, 1, TimeSpan.FromMilliseconds(100), false, 0, new PluginDataPlane(path, 1, shape));
        var device = Guid.NewGuid();
        var lease = registry.Acquire(device, new PluginRegistry.Driver(1, null), "Effect", link, []);
        var effect = new PluginStageSpec(device, "Effect", 48_000, 64, 0, 0, shape.SlotCount, shape.EventCapacity,
            shape.ParameterChangeCapacity, 1, link.CollectWait.Ticks, 0, path, 1, false);
        var route = EngineRoute.Create(new SetRoute(1, Guid.NewGuid(), 0, 960,
            [new RouteStageSpec("Effect", -1, [], effect)], Source: Guid.NewGuid()), null, midi.Playback, midi.Meter, _ => lease.Instance, out _);
        route.Leases.Add(lease);
        var context = new AudioRenderContext(64, 48_000, true, 0, true);
        var period = TimeSpan.FromSeconds(64.0 / 48_000);
        var seen = new List<(PluginEventKind Kind, int Note)>();

        route.BindSource(new PluginNode(new EventProcessor(), "Source A", 64));
        route.SourceListener!.Receive(context, [PluginEvent.NoteOn(0, 0, 60, 100)]);
        PumpAndServe(TimeSpan.Zero);
        Assert.Contains((PluginEventKind.NoteOn, 60), seen);

        // A new source binding releases what the effect was fed; the worker acknowledges that release.
        route.BindSource(new PluginNode(new EventProcessor(), "Source B", 64));
        PumpAndServe(period);
        Assert.Contains((PluginEventKind.NoteOff, 60), seen);

        route.SourceListener!.Receive(context, [PluginEvent.NoteOn(0, 0, 61, 100)]);
        PumpAndServe(period * 2);
        PumpAndServe(period * 3);
        Assert.Contains((PluginEventKind.NoteOn, 61), seen);
        Assert.True(seen.IndexOf((PluginEventKind.NoteOff, 60)) < seen.IndexOf((PluginEventKind.NoteOn, 61)));

        route.BeginRetirement();
        route.DropLeases();

        void PumpAndServe(TimeSpan now)
        {
            using var pumped = new ManualResetEventSlim();
            Exception? pumpFailure = null;
            var pumping = new Thread(() =>
            {
                try
                {
                    route.Pump(now, 120);
                }
                catch (Exception ex)
                {
                    pumpFailure = ex;
                }
                finally
                {
                    pumped.Set();
                }
            });
            pumping.Start();
            var deadline = System.Diagnostics.Stopwatch.GetTimestamp() + (System.Diagnostics.Stopwatch.Frequency * (long)Limit.TotalSeconds);
            while (!pumped.IsSet && System.Diagnostics.Stopwatch.GetTimestamp() < deadline)
            {
                ServeOne();
                Thread.Yield();
            }

            Assert.True(pumped.Wait(Limit, ct));
            pumping.Join();
            while (ServeOne())
            {
            }

            if (pumpFailure is not null)
            {
                throw new InvalidOperationException("The route failed while processing its input.", pumpFailure);
            }
        }

        bool ServeOne()
        {
            if (!worker.TryBeginBlock(out var block))
            {
                return false;
            }

            var e = default(PluginEvent);
            for (var i = 0; i < block.InputEventCount; i++)
            {
                if (block.TryReadInputEvent(i, ref e))
                {
                    seen.Add((e.Kind, (int)e.Data1));
                }
            }

            worker.CompleteBlock(ref block, BlockStatus.Ok);
            return true;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReopenRestoresAcceptedGraphAfterRejection_AndPendingValidLoadCanStillWin(bool pending)
    {
        using var folder = new ScratchFolder();
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        using var host = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: false, test: true, startThread: false);
        var audio = new SetAudio(1, true, null, 48_000, 64, 0, 64, false);
        var first = Image(1, 0.25f);
        host.Apply(audio);
        host.Apply(first);
        host.RunPending();
        Assert.Single(Assert.IsType<AudioEngine>(host.Engine).Graph.Nodes);
        host.Apply(new LoadAudioGraph(2, Path.Combine(folder.Path, "unreadable.bsgr"), 48_000, 64));
        host.RunPending();
        var reports = new List<EngineMessage>();
        host.Report(reports.Add);
        Assert.Contains(reports.OfType<AudioGraphLoaded>(), result => result.GraphId == 2 && !result.Applied);

        host.Apply(audio with { Enabled = false });
        host.Apply(audio);
        if (pending)
        {
            host.Apply(Image(3, 0.5f));
        }

        host.RunPending();
        var gain = Assert.IsType<GainNode>(Assert.Single(Assert.IsType<AudioEngine>(host.Engine).Graph.Nodes));
        // The gain is graph-local and applied by its first render.
        new OfflineAudioDriver(host.Engine!).Render(new float[128], 64);
        Assert.Equal(pending ? 0.5f : 0.25f, gain.Gain);

        LoadAudioGraph Image(long id, float gain)
        {
            var builder = new AudioGraphDescriptionBuilder();
            var key = Guid.NewGuid();
            builder.ConnectToMaster(builder.AddNode(new DescribedNode(DescribedNodeKind.Gain, key, "Gain") { Gain = gain }));
            var path = Path.Combine(folder.Path, $"{id}.bsgr");
            File.WriteAllBytes(path, AudioGraphImage.ToArray(builder.Build(0, [key])));
            return new LoadAudioGraph(id, path, 48_000, 64);
        }
    }

    [Fact]
    public async Task ReaddedBindingOnTheSameMappedProcessor_DoesNotDeliverAnOldDepthTwoReply()
    {
        var ct = TestContext.Current.CancellationToken;
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var folder = new ScratchFolder();
        using var registry = new PluginRegistry(restarted: false);
        using var engine = new AudioEngine(48_000, 64, streamFromDisk: false, trackRetirements: true);
        var path = Path.Combine(folder.Path, "binding.bsx");
        var shape = new ExchangeOptions(64, 0, 2, slotCount: 2);
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        var link = new DescribedPluginLink(shape, 2, TimeSpan.Zero, false, 64, new PluginDataPlane(path, 1, shape));
        var id = Guid.NewGuid();
        using var oldReader = registry.Acquire(id, default, "Source", link, []);
        var old = new PluginNode(oldReader.Instance, "Old binding", 64);
        var listener = new NoteListener();
        old.EventOutput.Add(listener);
        var driver = new OfflineAudioDriver(engine);
        Publish(old, new BarrierNode(entered, resume, ct));
        var rendering = Task.Run(Render, ct);
        PluginRegistry.Lease? readded = null;
        try
        {
            Assert.True(entered.Wait(Limit, ct));
            Assert.True(worker.TryBeginBlock(out var held));
            Assert.Equal(0, held.BlockIndex);

            engine.Publish(new AudioGraphBuilder().Build(64, new MixerStripState()));
            Assert.False(engine.RetireReaders().IsComplete);
            readded = registry.Acquire(id, default, "Source", link, []);
            Assert.Same(oldReader.Instance, readded.Instance);
            Publish(old);
            Assert.True(held.TryWriteOutputEvent(PluginEvent.NoteOn(0, 0, 60, 100)));
            worker.CompleteBlock(ref held, BlockStatus.Ok);
        }
        finally
        {
            resume.Set();
            await rendering.WaitAsync(Limit, ct);
        }

        using (readded)
        {
            Render();
            Assert.Empty(listener.Notes);

            Assert.True(worker.TryBeginBlock(out var fresh));
            Assert.True(fresh.TryWriteOutputEvent(PluginEvent.NoteOn(0, 0, 61, 100)));
            worker.CompleteBlock(ref fresh, BlockStatus.Ok);
            Render();
            Assert.Equal([61], listener.Notes);
        }

        void Render() => driver.Render(new float[128], 64);

        void Publish(PluginNode source, AudioNode? tail = null)
        {
            var builder = new AudioGraphBuilder();
            var index = builder.AddNode(source);
            if (tail is not null)
            {
                var end = builder.AddNode(tail);
                builder.Connect(index, end);
                index = end;
            }

            builder.ConnectToMaster(index);
            engine.Publish(builder.Build(64, new MixerStripState()));
        }
    }

    [Fact]
    public void PublishingARetainedNode_PreservesItsDepthTwoReplyBinding()
    {
        using var folder = new ScratchFolder();
        using var registry = new PluginRegistry(restarted: false);
        var shape = new ExchangeOptions(64, 0, 2, slotCount: 2, parameterChangeCapacity: 2);
        var path = Path.Combine(folder.Path, "retained-binding.bsx");
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        using var lease = registry.Acquire(Guid.NewGuid(), default, "Source",
            new DescribedPluginLink(shape, 2, TimeSpan.Zero, false, 0, new PluginDataPlane(path, 1, shape)), []);
        using var engine = new AudioEngine(48_000, 64, streamFromDisk: false);
        var listener = new NoteListener();
        var node = new PluginNode(lease.Instance, "Retained source", 64);
        node.EventOutput.Add(listener);
        var driver = new OfflineAudioDriver(engine);
        engine.Publish(Graph(node));

        driver.Render(new float[128], 64);
        Assert.True(worker.TryBeginBlock(out var pending));
        Assert.Equal(0, pending.BlockIndex);
        Assert.True(pending.TryWriteOutputEvent(PluginEvent.NoteOn(0, 0, 60, 100)));
        worker.CompleteBlock(ref pending, BlockStatus.Ok);

        Assert.True(lease.Instance.QueueParameterChange(7, 0.75, 3));
        engine.Publish(Graph(node));
        driver.Render(new float[128], 64);
        Assert.True(worker.TryBeginBlock(out var next));
        Assert.Equal(1, next.BlockIndex);
        Assert.True(next.TryReadParameterChange(0, out var change));
        Assert.Equal(new ParameterChange(7, 3, 0.75), change);
        worker.CompleteBlock(ref next, BlockStatus.Ok);

        Assert.Equal([60], listener.Notes);

        static AudioGraph Graph(PluginNode source)
        {
            var builder = new AudioGraphBuilder();
            builder.ConnectToMaster(builder.AddNode(source));
            return builder.Build(64, new MixerStripState());
        }
    }

    [Fact]
    public void WorkerReplies_ReachOnlyListenersSharedWithTheCurrentRoute()
    {
        using var folder = new ScratchFolder();
        using var registry = new PluginRegistry(restarted: false);
        var shape = new ExchangeOptions(64, 0, 2, slotCount: 2);
        var path = Path.Combine(folder.Path, "listener-era.bsx");
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        using var lease = registry.Acquire(Guid.NewGuid(), default, "Source",
            new DescribedPluginLink(shape, 2, TimeSpan.Zero, false, 0, new PluginDataPlane(path, 1, shape)), []);
        var old = new NoteListener();
        var retained = new NoteListener();
        var added = new NoteListener();
        var node = new PluginNode(lease.Instance, "Source", 64);
        node.EventOutput.Add(old);
        node.EventOutput.Add(retained);

        Render(node, 0);
        Assert.True(worker.TryBeginBlock(out var pending));
        Assert.Equal(0, pending.BlockIndex);
        Assert.True(pending.TryWriteOutputEvent(PluginEvent.NoteOn(0, 0, 61, 100)));
        worker.CompleteBlock(ref pending, BlockStatus.Ok);

        node.EventOutput.Remove(old);
        node.EventOutput.Add(added);
        Render(node, 64);

        Assert.Empty(old.Notes);
        Assert.Equal([61], retained.Notes);
        Assert.Empty(added.Notes);

        Assert.True(worker.TryBeginBlock(out var ending));
        Assert.Equal(1, ending.BlockIndex);
        Assert.True(ending.TryWriteOutputEvent(PluginEvent.NoteOff(0, 0, 61)));
        worker.CompleteBlock(ref ending, BlockStatus.Ok);
        Render(node, 128);

        Assert.Empty(old.Events);
        Assert.Equal([(PluginEventKind.NoteOn, 61), (PluginEventKind.NoteOff, 61)], retained.Events);
        Assert.Equal([(PluginEventKind.NoteOff, 61)], added.Events);

        static void Render(PluginNode node, long frame)
        {
            var input = new StereoBuffer(new float[64], new float[64]);
            var output = new StereoBuffer(new float[64], new float[64]);
            node.Render(new AudioRenderContext(64, 48_000, true, frame, frame == 0), input, output);
        }
    }

    [Fact]
    public void RetiringAGraphBinding_WaitsForEffectReleaseBeforeTheRetainedRouteResumes()
    {
        using var folder = new ScratchFolder();
        using var registry = new PluginRegistry(restarted: false);
        using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: registry);
        var shape = new ExchangeOptions(64, 0, 2, slotCount: 2, eventCapacity: 8, parameterChangeCapacity: 0);
        var path = Path.Combine(folder.Path, "binding-retirement.bsx");
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        var link = new DescribedPluginLink(shape, 2, TimeSpan.Zero, false, 0, new PluginDataPlane(path, 1, shape));
        var device = Guid.NewGuid();
        using var lease = registry.Acquire(device, new PluginRegistry.Driver(1, Guid.NewGuid()), "Effect", link, []);
        var effect = new PluginStageSpec(device, "Effect", 48_000, 64, 0, 0, shape.SlotCount, shape.EventCapacity,
            shape.ParameterChangeCapacity, 2, link.CollectWait.Ticks, 0, path, 1, false);
        var instrument = Guid.NewGuid();
        var route = EngineRoute.Create(new SetRoute(1, Guid.NewGuid(), -1, 960,
            [new RouteStageSpec("Effect", -1, [], effect)], Instrument: instrument), null, midi.Playback, midi.Meter, _ => lease.Instance, out _);
        route.Leases.Add(lease);
        var firstTarget = new PluginNode(new EventProcessor(), "Instrument", 64);
        var first = route.PrepareGraphBinding(null, firstTarget, 0, null);
        var input = new PluginEvent[16];
        var context = new AudioRenderContext(64, 48_000, true, 0, true);

        route.Post(LiveEvent.NoteOn(0, 0, 60, 100), TimeSpan.Zero);
        Assert.Equal(0, first.Render(context, input));
        Assert.True(worker.TryBeginBlock(out var original));
        Assert.Equal((0, PluginEventKind.NoteOn, 60), (original.BlockIndex, ReadEvent(original).Kind, (int)ReadEvent(original).Data1));
        worker.CompleteBlock(ref original, BlockStatus.Ok);

        Assert.Equal(0, first.Render(context with { SongFrame = 64, Jumped = false }, input));
        Assert.True(worker.TryBeginBlock(out var next));
        worker.CompleteBlock(ref next, BlockStatus.Ok);

        first.Release(input);
        Assert.True(first.ReleasePending);
        var successor = route.PrepareGraphBinding(first, new PluginNode(new EventProcessor(), "Instrument", 64), 0, null);
        route.Post(LiveEvent.NoteOn(0, 0, 62, 100), TimeSpan.Zero);
        Assert.Equal(0, successor.Render(context with { SongFrame = 128, Jumped = false }, input));

        Assert.True(worker.TryBeginBlock(out var release));
        Assert.Equal(1, release.InputEventCount);
        Assert.Equal((PluginEventKind.NoteOff, 60), (ReadEvent(release).Kind, (int)ReadEvent(release).Data1));
        worker.CompleteBlock(ref release, BlockStatus.Ok);
        Assert.False(worker.TryBeginBlock(out _));

        successor.Render(context with { SongFrame = 192, Jumped = false }, input);
        Assert.True(worker.TryBeginBlock(out var resumed));
        Assert.Contains(ReadEvents(resumed), e => e.Kind == PluginEventKind.NoteOn && e.Data1 == 62);
        worker.CompleteBlock(ref resumed, BlockStatus.Ok);

        static PluginEvent ReadEvent(WorkerBlock block)
        {
            var e = default(PluginEvent);
            Assert.True(block.TryReadInputEvent(0, ref e));
            return e;
        }

        static PluginEvent[] ReadEvents(WorkerBlock block)
        {
            var events = new PluginEvent[block.InputEventCount];
            for (var i = 0; i < events.Length; i++)
            {
                Assert.True(block.TryReadInputEvent(i, ref events[i]));
            }

            return events;
        }
    }

    [Fact]
    public void ResumingAnEffectRoute_WithNoFedNotes_PrimesASeparateCollectionEpoch()
    {
        using var folder = new ScratchFolder();
        using var registry = new PluginRegistry(restarted: false);
        using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: registry);
        var shape = new ExchangeOptions(64, 0, 2, slotCount: 2, eventCapacity: 8, parameterChangeCapacity: 0);
        var path = Path.Combine(folder.Path, "zero-release-epoch.bsx");
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        var link = new DescribedPluginLink(shape, 2, TimeSpan.Zero, false, 0, new PluginDataPlane(path, 1, shape));
        var device = Guid.NewGuid();
        var instrument = Guid.NewGuid();
        var oldSourceId = Guid.NewGuid();
        var newSourceId = Guid.NewGuid();
        using var lease = registry.Acquire(device, new PluginRegistry.Driver(1, instrument), "Effect", link, []);
        var effect = new PluginStageSpec(device, "Effect", 48_000, 64, 0, 0, shape.SlotCount, shape.EventCapacity,
            shape.ParameterChangeCapacity, 2, link.CollectWait.Ticks, 0, path, 1, false);
        var route = EngineRoute.Create(new SetRoute(1, Guid.NewGuid(), -1, 960,
            [new RouteStageSpec("Effect", -1, [], effect)], Instrument: instrument, Source: oldSourceId),
            null, midi.Playback, midi.Meter, _ => lease.Instance, out _);
        var target = new PluginNode(new EventProcessor(), "Instrument", 64);
        var first = route.PrepareGraphBinding(null, target, 0, new PluginNode(new EventProcessor(), "Old source", 64));
        var events = new PluginEvent[8];
        var context = new AudioRenderContext(64, 48_000, true, 0, true);

        first.Listener.Receive(context, []);
        first.Render(context, events);
        Assert.True(worker.TryBeginBlock(out var pending));
        Assert.Equal(0, pending.InputEventCount);
        Assert.True(pending.TryWriteOutputEvent(PluginEvent.NoteOn(0, 0, 65, 100)));
        worker.CompleteBlock(ref pending, BlockStatus.Ok);

        var successor = route.PrepareGraphBinding(first, target, 0, new PluginNode(new EventProcessor(), "New source", 64));
        successor.Listener.Receive(context with { SongFrame = 64, Jumped = false }, [PluginEvent.NoteOn(0, 0, 67, 100)]);
        first.Release(events);
        Assert.False(first.ReleasePending);
        Assert.Equal(0, successor.Render(context with { SongFrame = 64, Jumped = false }, events));
        Assert.DoesNotContain(events, e => e.Kind == PluginEventKind.NoteOn && e.Data1 == 65);

        Assert.True(worker.TryBeginBlock(out var fresh));
        var firstInput = default(PluginEvent);
        Assert.True(fresh.TryReadInputEvent(0, ref firstInput));
        Assert.Equal((PluginEventKind.NoteOn, 67), (firstInput.Kind, (int)firstInput.Data1));
        worker.CompleteBlock(ref fresh, BlockStatus.Ok);
    }

    [Fact]
    public void ReboundSourceEvents_WaitInTheInboxUntilEffectReleaseIsAcknowledged()
    {
        using var folder = new ScratchFolder();
        using var registry = new PluginRegistry(restarted: false);
        using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: registry);
        var shape = new ExchangeOptions(64, 0, 2, slotCount: 2, eventCapacity: 8, parameterChangeCapacity: 0);
        var path = Path.Combine(folder.Path, "rebound-input.bsx");
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        var link = new DescribedPluginLink(shape, 2, TimeSpan.Zero, false, 0, new PluginDataPlane(path, 1, shape));
        var device = Guid.NewGuid();
        var instrument = Guid.NewGuid();
        using var lease = registry.Acquire(device, new PluginRegistry.Driver(1, instrument), "Effect", link, []);
        var effect = new PluginStageSpec(device, "Effect", 48_000, 64, 0, 0, shape.SlotCount, shape.EventCapacity,
            shape.ParameterChangeCapacity, 2, link.CollectWait.Ticks, 0, path, 1, false);
        var route = EngineRoute.Create(new SetRoute(1, Guid.NewGuid(), -1, 960,
            [new RouteStageSpec("Effect", -1, [], effect)], Instrument: instrument, Source: Guid.NewGuid()),
            null, midi.Playback, midi.Meter, _ => lease.Instance, out _);
        var target = new PluginNode(new EventProcessor(), "Instrument", 64);
        var first = route.PrepareGraphBinding(null, target, 0, new PluginNode(new EventProcessor(), "Old source", 64));
        var successor = route.PrepareGraphBinding(first, target, 0, new PluginNode(new EventProcessor(), "New source", 64));
        var events = new PluginEvent[8];
        var context = new AudioRenderContext(64, 48_000, true, 0, true);

        first.Listener.Receive(context, [PluginEvent.NoteOn(0, 0, 60, 100)]);
        first.Render(context, events);
        Assert.True(worker.TryBeginBlock(out var original));
        Assert.Equal((PluginEventKind.NoteOn, 60), (ReadEvent(original).Kind, (int)ReadEvent(original).Data1));
        worker.CompleteBlock(ref original, BlockStatus.Ok);

        successor.Listener.Receive(context with { SongFrame = 64, Jumped = false }, [PluginEvent.NoteOn(0, 0, 62, 100)]);
        successor.Render(context with { SongFrame = 64, Jumped = false }, events);
        Assert.True(first.ReleasePending);

        Assert.True(worker.TryBeginBlock(out var release));
        Assert.Equal((PluginEventKind.NoteOff, 60), (ReadEvent(release).Kind, (int)ReadEvent(release).Data1));
        worker.CompleteBlock(ref release, BlockStatus.Ok);

        successor.Render(context with { SongFrame = 128, Jumped = false }, events);
        Assert.True(worker.TryBeginBlock(out var resumed));
        Assert.Equal((PluginEventKind.NoteOn, 62), (ReadEvent(resumed).Kind, (int)ReadEvent(resumed).Data1));
        worker.CompleteBlock(ref resumed, BlockStatus.Ok);

        static PluginEvent ReadEvent(WorkerBlock block)
        {
            var e = default(PluginEvent);
            Assert.True(block.TryReadInputEvent(0, ref e));
            return e;
        }
    }

    [Fact]
    public void DelayOnlyGraphBindingChange_KeepsTheRoutesNotesAndPedalHeld()
    {
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        var route = EngineRoute.Create(new SetRoute(1, Guid.NewGuid(), -1, 960, [], Instrument: Guid.NewGuid()),
            null, midi.Playback, midi.Meter, _ => new EventProcessor(), out _);
        var target = new PluginNode(new EventProcessor(), "Instrument", 64);
        var first = route.PrepareGraphBinding(null, target, 0, null);
        var events = new PluginEvent[8];
        var context = new AudioRenderContext(64, 48_000, true, 0, true);

        Assert.True(LiveEvent.TryFromMidi(0, 0xB0, 64, 127, out var sustain));
        route.Post(sustain, TimeSpan.Zero);
        route.Post(LiveEvent.NoteOn(0, 0, 60, 100), TimeSpan.Zero);
        Assert.Equal(2, first.Render(context, events));

        var delayed = route.PrepareGraphBinding(first, target, 64, null);
        Assert.Equal(0, delayed.Render(context with { SongFrame = 64, Jumped = false }, events));

        route.Post(LiveEvent.NoteOff(0, 0, 60), TimeSpan.Zero);
        Assert.Equal(1, delayed.Render(context with { SongFrame = 128, Jumped = false }, events));
        Assert.Equal((PluginEventKind.NoteOff, 60), (events[0].Kind, (int)events[0].Data1));
    }

    [Fact]
    public void CommitRejectsGraphPreparedAgainstAStalePredecessor()
    {
        using var engine = new AudioEngine(48_000, 64, streamFromDisk: false);
        var node = new PluginNode(new EventProcessor(), "Retained", 64);
        var builder = new AudioGraphBuilder();
        builder.ConnectToMaster(builder.AddNode(node));
        var initial = builder.Build(64, new MixerStripState());
        engine.Publish(initial);

        var candidateBuilder = new AudioGraphBuilder();
        candidateBuilder.ConnectToMaster(candidateBuilder.AddNode(node));
        var candidate = candidateBuilder.Build(64, new MixerStripState());
        engine.PreparePublication(candidate);
        engine.Publish(AudioGraph.Silent(64));

        Assert.Throws<InvalidOperationException>(() => engine.CommitPublication(candidate));
    }

    [Fact]
    public void PublishedGraphs_DoNotKeepTheirPredecessorsAlive()
    {
        using var engine = new AudioEngine(48_000, 64, streamFromDisk: false);
        var predecessor = ReplaceGraph(engine);
        engine.Publish(AudioGraph.Silent(64));

        GC.Collect();

        Assert.False(predecessor.TryGetTarget(out _));
        GC.KeepAlive(engine);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference<AudioGraph> ReplaceGraph(AudioEngine engine)
        {
            var old = new WeakReference<AudioGraph>(engine.Graph);
            engine.Publish(AudioGraph.Silent(64));
            return old;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplacingDestination_WaitsForReleaseAcknowledgmentOrAnExplicitWorkerFailure(bool workerDied)
    {
        using var folder = new ScratchFolder();
        var samples = new List<LeaseSample>();
        var timing = new LeaseTiming(samples.Add);
        using var registry = new PluginRegistry(restarted: false, leaseTiming: timing);
        using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: registry, leaseTiming: timing);
        using var host = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: false, test: true, startThread: false,
            plugins: registry, leaseTiming: timing)
        {
            RouteOwner = midi,
        };
        var shape = new ExchangeOptions(64, 0, 2, slotCount: 2);
        var firstPath = Path.Combine(folder.Path, "first.bsx");
        var nextPath = Path.Combine(folder.Path, "next.bsx");
        using var first = WorkerBlockExchange.Create(firstPath, shape, 1);
        using var next = WorkerBlockExchange.Create(nextPath, shape, 1);
        var track = Guid.NewGuid();
        var device = Guid.NewGuid();
        Assert.Empty(midi.Apply(new SetRoute(1, track, -1, 960, [], device)));
        host.Apply(new SetAudio(1, true, null, 48_000, 64, 0, 64, false));
        Load(1, firstPath);
        var engine = Assert.IsType<AudioEngine>(host.Engine);
        var oldProcessor = Assert.IsType<AttachedPluginInstance>(Assert.IsType<PluginNode>(Assert.Single(engine.Graph.Nodes)).Processor);
        var driver = new OfflineAudioDriver(engine);
        Assert.True(midi.PostLive(track, 0xB0, 64, 127, SystemMonotonicClock.Instance.Now));
        Assert.True(midi.PostLive(track, 0x90, 60, 100, SystemMonotonicClock.Instance.Now));
        Render();
        Assert.True(first.TryBeginBlock(out var sounded));
        Assert.Equal(2, sounded.InputEventCount);
        first.CompleteBlock(ref sounded, BlockStatus.Ok);

        // There is no render between route removal and destination replacement. The old selection's release
        // watermark would never advance on its own; its retirement job must acknowledge this exact tracker.
        Assert.Empty(midi.Apply(new SetRoute(2, Guid.NewGuid(), -1, 960, [], device)));
        Assert.Empty(midi.Apply(new RemoveRoute(2)));
        Load(2, nextPath);
        Assert.True(midi.PostLive(track, 0x90, 61, 100, SystemMonotonicClock.Instance.Now));
        Render();
        Assert.True(first.TryBeginBlock(out var release));
        var e = default(PluginEvent);
        Assert.Equal(2, release.InputEventCount);
        Assert.True(release.TryReadInputEvent(0, ref e));
        Assert.Equal((PluginEventKind.ControlChange, 64, 0), (e.Kind, (int)e.Data1, (int)e.Data2));
        Assert.True(release.TryReadInputEvent(1, ref e));
        Assert.Equal((PluginEventKind.NoteOff, 60), (e.Kind, (int)e.Data1));
        Render();
        Assert.False(next.TryBeginBlock(out _));
        Assert.True(oldProcessor.IsAttached);
        midi.ReclaimRoutes();
        Assert.DoesNotContain(samples, s => s.Phase == LeasePhase.RouteReclaim);
        Assert.DoesNotContain(samples, s => s.Phase is LeasePhase.GraphReclaim or LeasePhase.MappedDetach);
        Assert.Throws<InvalidOperationException>(() => registry.Acquire(device, new PluginRegistry.Driver(2, null), "Conflicting", Link(firstPath), []));

        if (workerDied)
        {
            // This is the supervisor's fault signal, not another exchange driver.
            using var supervisor = HostBlockExchange.Open(firstPath, 1, shape);
            supervisor.MarkFaulted();
        }
        else
        {
            first.CompleteBlock(ref release, BlockStatus.Ok);
        }
        Render();
        Assert.True(next.TryBeginBlock(out var replacement));
        Assert.True(replacement.TryReadInputEvent(0, ref e));
        Assert.Equal((PluginEventKind.NoteOn, 61), (e.Kind, (int)e.Data1));
        next.CompleteBlock(ref replacement, BlockStatus.Ok);
        Load(3, nextPath);
        Assert.False(oldProcessor.IsAttached);
        midi.ReclaimRoutes();
        Assert.Single(samples, s => s.Phase == LeasePhase.RouteReclaim && s.Key == 2 && s.Count == 0);
        var prepare = Assert.Single(samples, s => s.Phase == LeasePhase.GraphPrepare && s.Key == 2);
        var commit = Assert.Single(samples, s => s.Phase == LeasePhase.GraphCommit && s.Key == 2);
        var residence = Assert.Single(samples, s => s.Phase == LeasePhase.GraphRetireResidence && s.Key == 1);
        var reclaim = Assert.Single(samples, s => s.Phase == LeasePhase.GraphReclaim && s.Key == 1);
        var detach = Assert.Single(samples, s => s.Phase == LeasePhase.MappedDetach);
        Assert.True(0 < prepare.Start && prepare.End <= commit.Start && commit.End <= residence.Start);
        Assert.True(residence.End <= reclaim.Start && reclaim.End <= detach.Start && detach.Start <= detach.End);
        Assert.Equal(1, reclaim.Count);
        Assert.Single(samples, s => s.Phase == LeasePhase.RoutePrepare && s.Key == 1);
        Assert.Single(samples, s => s.Phase == LeasePhase.RouteCommit && s.Key == 1);
        var reports = new List<EngineMessage>();
        host.Report(reports.Add);
        Assert.Equal(workerDied, reports.OfType<EngineProblem>().Any(p => p.Message.Contains("could not acknowledge", StringComparison.Ordinal)));
        using var reclaimed = registry.Acquire(device, new PluginRegistry.Driver(2, null), "Reclaimed", Link(firstPath), []);
        Assert.True(reclaimed.Instance.IsAttached);

        void Render() => driver.Render(new float[128], 64);

        DescribedPluginLink Link(string file) => new(shape, 2, TimeSpan.Zero, false, 64, new PluginDataPlane(file, 1, shape));

        void Load(long id, string file)
        {
            var builder = new AudioGraphDescriptionBuilder();
            builder.ConnectToMaster(builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, device, "Instrument") { Link = Link(file) }));
            var path = Path.Combine(folder.Path, $"{id}.bsgr");
            File.WriteAllBytes(path, AudioGraphImage.ToArray(builder.Build(0, [device])));
            host.Apply(new LoadAudioGraph(id, path, 48_000, 64));
            host.RunPending();
        }
    }

    [Fact]
    public void FreshRouteId_WaitsForThePriorRouteOnTheSameTrackAndOutput()
    {
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        var track = Guid.NewGuid();
        Assert.Empty(midi.Apply(new OpenOutput(1, "test", "output", "Output", Forwarded: true, Scheduled: false)));
        Assert.Empty(midi.Apply(new SetRoute(1, track, 1, 960, [])));
        Assert.True(midi.PostLive(track, 0x90, 60, 100, SystemMonotonicClock.Instance.Now));
        midi.PumpRoutes();
        midi.Playback.Pump();
        Assert.Contains(Assert.IsType<MidiBatch>(midi.Outbound.Drain()).Events,
            e => e.Bytes.Span.SequenceEqual(new byte[] { 0x90, 60, 100 }));

        Assert.Empty(midi.Apply(new RemoveRoute(1)));
        Assert.Empty(midi.Apply(new SetRoute(2, track, 1, 960, [])));
        Assert.True(midi.PostLive(track, 0x90, 62, 100, SystemMonotonicClock.Instance.Now));
        midi.PumpRoutes();
        midi.Playback.Pump();
        Assert.Null(midi.Outbound.Drain());

        midi.ReclaimRoutes();
        midi.PumpRoutes();
        midi.Playback.Pump();
        var events = Assert.IsType<MidiBatch>(midi.Outbound.Drain()).Events;
        Assert.Collection(events,
            e => Assert.Equal(new byte[] { 0x80, 60, 64 }, e.Bytes.ToArray()),
            e => Assert.Equal(new byte[] { 0x90, 62, 100 }, e.Bytes.ToArray()));
    }

    [Fact]
    public void ClosingOutput_RetiresTheActiveRouteAndBlocksLaterStartsBeforeDispatchingItsRelease()
    {
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        var track = Guid.NewGuid();
        Assert.Empty(midi.Apply(new OpenOutput(1, "test", "output", "Output", Forwarded: true, Scheduled: false)));
        Assert.Empty(midi.Apply(new SetRoute(1, track, 1, 960, [])));
        Assert.True(midi.PostLive(track, 0x90, 60, 100, SystemMonotonicClock.Instance.Now));
        midi.PumpRoutes();
        midi.Playback.Pump();
        Assert.Contains(Assert.IsType<MidiBatch>(midi.Outbound.Drain()).Events,
            e => e.Bytes.Span.SequenceEqual(new byte[] { 0x90, 60, 100 }));

        Assert.Empty(midi.Apply(new CloseOutput(1)));
        Assert.False(midi.PostLive(track, 0x90, 61, 100, SystemMonotonicClock.Instance.Now));
        midi.ReclaimRoutes();
        midi.Playback.Pump();

        var release = Assert.Single(Assert.IsType<MidiBatch>(midi.Outbound.Drain()).Events);
        Assert.Equal(new byte[] { 0x80, 60, 64 }, release.Bytes.ToArray());
    }

    private sealed class NoteListener : IPluginEventListener
    {
        public List<int> Notes { get; } = [];

        public List<(PluginEventKind Kind, int Note)> Events { get; } = [];

        public void Receive(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events)
        {
            foreach (var e in events)
            {
                Events.Add((e.Kind, e.Data1));
                if (e.Kind == PluginEventKind.NoteOn)
                {
                    Notes.Add(e.Data1);
                }
            }
        }
    }

    private sealed class ScratchFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory().FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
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
