using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Engine;
using Bluestone.Engine.Protocol;
using Bluestone.Midi.Timing;
using Bluestone.Playback;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Signal.Live;
using Bluestone.Tests.Unit.Playback;
using PluginTransport = Bluestone.Plugins.Protocol.Exchange.TransportState;

namespace Bluestone.Tests.Unit.Engine;

public sealed class EngineRouteSourceBindingTests
{
    [Fact]
    public void AudioHost_RejectsAGraphWithItsRouteStagesAndSwitchesOnSuccessfulLoad()
    {
        const int frames = 64;
        var track = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        using var audio = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: false, test: true, startThread: false);
        var target = new PluginNode(new TestProcessor(), "instrument", frames);
        var instruments = new Dictionary<Guid, (PluginNode, int)> { [targetId] = (target, 0) };
        audio.InstrumentsChanged = midi.UseInstruments;
        audio.CheckGraphRoutes = midi.CheckGraphRoutes;
        audio.PublishGraph = (id, _, specs, publish, problems) => midi.PublishGraph(id, instruments, specs, publish, problems);
        audio.Apply(new SetAudio(1, true, null, 48_000, frames, 0, frames, false));
        audio.RunPending();
        var graphPath = Path.GetTempFileName();
        var routesPath = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(graphPath, AudioGraphImage.ToArray(AudioGraphDescription.Empty));
            Submit(1, a, 5, frames);
            Assert.True(Finish().Applied);
            AssertNote(60, 5, a);

            Submit(2, b, 8, frames * 2);
            AssertNote(61, 5, a); // Queued, not accepted.
            Assert.False(midi.HasJunctionNotes(b, audioRunning: true));
            Assert.False(Finish().Applied);
            AssertNote(62, 5, a);
            Assert.False(midi.HasJunctionNotes(b, audioRunning: true));

            Submit(3, b, 8, frames);
            Assert.True(Finish().Applied);
            AssertNote(63, 8, b);
            Assert.False(midi.HasJunctionNotes(a, audioRunning: true));
        }
        finally
        {
            File.Delete(graphPath);
            File.Delete(routesPath);
        }

        void Submit(int id, Guid junction, int channel, int blockFrames)
        {
            using var stream = File.Create(routesPath);
            GraphRouteImage.Write(stream,
            [
                new SetRoute(id, track, -1, 960, [new RouteStageSpec(string.Empty, channel, [])], targetId)
                {
                    GraphId = id,
                    Junctions = [new RouteJunction(junction, 1)],
                },
            ]);
            audio.Apply(new LoadAudioGraph(id, graphPath, 48_000, blockFrames) { RoutesPath = routesPath });
        }

        AudioGraphLoaded Finish()
        {
            audio.RunPending();
            var messages = new List<EngineMessage>();
            audio.Report(messages.Add);
            return Assert.Single(messages.OfType<AudioGraphLoaded>());
        }

        void AssertNote(byte key, int channel, Guid junction)
        {
            Assert.Empty(midi.Apply(new RouteInput(0, 0, 0x90, key, 100) { GraphTrack = track }));
            var events = new PluginEvent[frames];
            var context = new AudioRenderContext(frames, 48_000, false, 0, false) { RouteVersion = audio.Engine!.Graph.RouteVersion };
            var count = target.LiveSource!.Render(context, events);
            Assert.Equal(PluginEvent.NoteOn(0, channel, key, 100), Assert.Single(events.Take(count), e => e.Kind == PluginEventKind.NoteOn));
            Assert.True(midi.HasJunctionNotes(junction, audioRunning: true));
        }
    }

    [Fact]
    public void ATerminalSourceRoute_CanReportWithoutOpeningAMidiOutput()
    {
        const int frames = 64;
        var sourceId = Guid.NewGuid();
        var junction = Guid.NewGuid();
        var stage = new RouteStageSpec(BuiltInDevices.Arpeggiator.Id.Value, -1, []);
        var spec = new SetRoute(1, Guid.Empty, -1, 960, [stage], Source: sourceId)
        {
            Junctions = [new RouteJunction(junction, 1)],
        };
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        Assert.Empty(midi.Apply(spec));
        var source = new PluginNode(new TestProcessor(), "source", frames);
        midi.UseInstruments(new Dictionary<Guid, (PluginNode, int)> { [sourceId] = (source, 0) });

        source.EventOutput.Publish(new AudioRenderContext(frames, 48_000, false, 0, false), [PluginEvent.NoteOn(0, 0, 60, 100)]);
        midi.PumpRoutes();

        Assert.True(midi.HasJunctionNotes(junction, audioRunning: true));
        Assert.False(midi.HasJunctionNotes(junction, audioRunning: false));
    }

    [Fact]
    public async Task AnExternalSourceTimesOutWithItsArpeggiatorGateClosed_WithoutReleasingTheHeldKey()
    {
        const int frames = 64;
        const double tempo = 120;
        using var playback = new PlaybackFixture();
        var sourceJunction = Guid.NewGuid();
        var arpJunction = Guid.NewGuid();
        var arp = BuiltInDevices.CreateArpeggiator(rate: 2, gate: 0.25);
        var stage = new RouteStageSpec(arp.Definition.Id.Value, -1,
            [.. arp.Parameters.Select(p => new RouteParameter(p.Id.Value, p.Value.Value))]);
        var spec = new SetRoute(1, Guid.Empty, 1, 960, [stage], Source: Guid.NewGuid())
        {
            Junctions = [new RouteJunction(sourceJunction, 0), new RouteJunction(arpJunction, 1)],
        };
        var route = EngineRoute.Create(spec, playback.Outputs[0], playback.Engine, new LiveMeter(),
            _ => throw new InvalidOperationException(), out var unknown);
        Assert.Null(unknown);
        var source = new PluginNode(new TestProcessor(), "source", frames);
        var context = new AudioRenderContext(frames, 48_000, false, 0, false);
        route.BindSource(source);
        source.EventOutput.Publish(context, [PluginEvent.NoteOn(0, 0, 60, 100)]);
        route.Pump(PlaybackFixture.Start, tempo);
        source.EventOutput.Publish(context, []);
        route.Pump(PlaybackFixture.Start + TimeSpan.FromMilliseconds(40), tempo);
        Assert.True(route.Notes.HasHeldNotes(sourceJunction));
        Assert.False(route.Notes.HasHeldNotes(arpJunction));

        // The source watchdog uses the real monotonic clock; only its lower bound matters. Arpeggio time is virtual.
        await Task.Delay(TimeSpan.FromMilliseconds(275), TestContext.Current.CancellationToken);
        route.Pump(PlaybackFixture.Start + TimeSpan.FromMilliseconds(60), tempo);
        Assert.False(route.Notes.HasHeldNotes(sourceJunction));
        source.EventOutput.Publish(context, []);
        route.Pump(PlaybackFixture.Start + TimeSpan.FromMilliseconds(130), tempo);

        Assert.True(route.Notes.HasHeldNotes(arpJunction));
        playback.Engine.Pump();
        Assert.Equal(["903C64@0", "803C40@0", "903C64@0"], playback.Sent());
    }

    [Fact]
    public void RebindingToANewSourceNode_ClearsThePreviousFailureVersionWatermark()
    {
        const int frames = 64;
        var junction = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        var instrument = Guid.NewGuid();
        var spec = new SetRoute(1, Guid.NewGuid(), -1, 960, [], instrument, Source: sourceId)
        {
            Junctions = [new RouteJunction(junction, 0)],
        };
        using var playback = new PlaybackEngine(
            SystemMonotonicClock.Instance,
            TempoMap.Constant(new Ppqn(960), Tempo.Default));
        var route = EngineRoute.Create(spec, null, playback, new LiveMeter(), _ => throw new InvalidOperationException(), out var unknown);
        Assert.Null(unknown);

        var oldSource = new PluginNode(new TestProcessor { Fail = true }, "old source", frames);
        var context = new AudioRenderContext(frames, 48_000, false, 0, false);
        var input = new StereoBuffer(new float[frames], new float[frames]);
        var output = new StereoBuffer(new float[frames], new float[frames]);
        oldSource.Render(context, input, output);
        Assert.Equal(1, oldSource.EventOutput.FailureVersion);

        route.BindSource(oldSource);
        ProcessSourceEvents(route, oldSource, context, [PluginEvent.NoteOn(0, 0, 69, 100)], frames);
        Assert.True(route.Notes.HasHeldNotes(junction));
        ProcessSourceEvents(route, oldSource, context, [PluginEvent.NoteOff(0, 0, 69)], frames);
        Assert.False(route.Notes.HasHeldNotes(junction));

        var newSource = new PluginNode(new TestProcessor(), "new source", frames);
        route.BindSource(newSource);
        ProcessSourceEvents(route, newSource, context, [PluginEvent.NoteOn(0, 0, 69, 100)], frames);

        Assert.True(route.Notes.HasHeldNotes(junction));
        ProcessSourceEvents(route, newSource, context, [], frames);
        Assert.True(route.Notes.HasHeldNotes(junction));
    }

    [Fact]
    public void PluginStage_PreservesRetiredReleaseProvenanceAcrossRecoveredNotes()
    {
        const int frames = 64;
        var junction = Guid.NewGuid();
        var chain = new LiveChain(
            [(new EnginePluginStage(new EchoProcessor()), EventClass.Notes)],
            junctions: [new LiveJunction(junction, 1)]);
        var output = new LiveEventBuffer();

        chain.Process(new LiveBlock(0, 1, frames), [Versioned(LiveEvent.NoteOn(0, 0, 60, 100), 0)], output);
        Assert.True(chain.Notes.HasHeldNotes(junction));
        output.Clear();

        chain.Process(new LiveBlock(64, 65, frames), [Versioned(LiveEvent.NoteOn(64, 0, 60, 100), 1)], output);
        Assert.True(chain.Notes.HasHeldNotes(junction));
        output.Clear();

        chain.Process(
            new LiveBlock(128, 129, frames),
            [Versioned(LiveEvent.NoteOff(128, 0, 60), 1) with { IsRetiredRelease = true }],
            output);

        Assert.Contains(output.Events.ToArray(), e => e.IsNoteOff && e.IsRetiredRelease);
        Assert.True(chain.Notes.HasHeldNotes(junction));

        output.Clear();
        chain.Release(new LiveBlock(192, 193, frames), output);
        chain.ResetSourceVersions();
        output.Clear();
        chain.Process(new LiveBlock(256, 257, frames), [Versioned(LiveEvent.NoteOn(256, 0, 60, 100), 0)], output);

        Assert.True(chain.Notes.HasHeldNotes(junction));

        static LiveEvent Versioned(LiveEvent e, long version) => e with { SourceVersion = version, HasSourceVersion = true };
    }

    [Fact]
    public void PluginStage_ProvenanceTrackingDoesNotAllocateAfterWarmup()
    {
        const int frames = 64;
        var stage = new EnginePluginStage(new EchoProcessor());
        var firstGeneration = new[]
        {
            Versioned(LiveEvent.NoteOn(0, 0, 60, 100), 0),
            Versioned(LiveEvent.NoteOff(0, 0, 60), 0),
        };
        var nextGeneration = new[]
        {
            Versioned(LiveEvent.NoteOn(0, 0, 60, 100), 1),
            Versioned(LiveEvent.NoteOff(0, 0, 60), 1),
        };
        var output = new LiveEventBuffer();

        for (var block = 0; block < 8; block++)
        {
            output.Clear();
            stage.Process(new LiveBlock(block * frames, (block + 1) * frames, frames), firstGeneration, output);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var block = 0; block < 100; block++)
        {
            output.Clear();
            stage.Process(
                new LiveBlock(block * frames, (block + 1) * frames, frames),
                block % 2 == 0 ? firstGeneration : nextGeneration,
                output);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        static LiveEvent Versioned(LiveEvent e, long version) => e with { SourceVersion = version, HasSourceVersion = true };
    }

    private static void ProcessSourceEvents(EngineRoute route, PluginNode source, in AudioRenderContext context, PluginEvent[] events, int frames)
    {
        source.EventOutput.Publish(context, events);
        route.Render(context, new PluginEvent[frames]);
    }

    private sealed class EchoProcessor : IPluginProcessor
    {
        public event EventHandler<NotificationKind>? Changed
        {
            add { }
            remove { }
        }

        public int MaxBlockFrames => 64;

        public int InputChannels => 0;

        public int OutputChannels => 2;

        public int SidechainChannels => 0;

        public int EventCapacity => 64;

        public int ReportedLatencyFrames => 0;

        public BlockOutcome ProcessBlock(int frames, ReadOnlySpan<float> input, Span<float> output, ReadOnlySpan<PluginEvent> inputEvents, Span<PluginEvent> outputEvents, in PluginTransport transport, ReadOnlySpan<float> sidechain = default)
        {
            output.Clear();
            inputEvents.CopyTo(outputEvents);
            return new BlockOutcome(ProcessOutcome.Processed, inputEvents.Length, false);
        }

        public bool QueueParameterChange(uint parameterId, double normalizedValue, int sampleOffset) => true;
    }

    private sealed class TestProcessor : IPluginProcessor
    {
        public event EventHandler<NotificationKind>? Changed
        {
            add { }
            remove { }
        }

        public bool Fail { get; init; }

        public int MaxBlockFrames => 64;

        public int InputChannels => 0;

        public int OutputChannels => 2;

        public int SidechainChannels => 0;

        public int EventCapacity => 64;

        public int ReportedLatencyFrames => 0;

        public BlockOutcome ProcessBlock(int frames, ReadOnlySpan<float> input, Span<float> output, ReadOnlySpan<PluginEvent> inputEvents, Span<PluginEvent> outputEvents, in PluginTransport transport, ReadOnlySpan<float> sidechain = default)
        {
            output.Clear();
            return Fail
                ? new BlockOutcome(ProcessOutcome.PluginError, 0, false)
                : new BlockOutcome(ProcessOutcome.Processed, 0, false);
        }

        public bool QueueParameterChange(uint parameterId, double normalizedValue, int sampleOffset) => true;
    }
}
