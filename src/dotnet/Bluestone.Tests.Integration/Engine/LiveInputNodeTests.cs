using System.Diagnostics;
using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Domain.Devices;
using Bluestone.Engine;
using Bluestone.Engine.Protocol;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Tests.Integration.Engine;

public sealed class LiveInputNodeTests
{
    private const int Block = 128;
    private const int Rate = 48_000;

    [Fact]
    public void Source_DeliversTrackEventsAndReleasesHeldNotesAfterOverflow_BeforeRecovering()
    {
        var source = Guid.NewGuid();
        var mailbox = new LiveIngressMailbox(source, capacity: 4, releaseReserve: 1);
        var node = new LiveInputNode(mailbox, new LiveMeter());
        var instrument = new RecordingProcessor("Recording instrument");
        var builder = new AudioGraphBuilder();
        var sourceNode = builder.AddNode(node);
        var instrumentNode = builder.AddNode(new PluginNode(instrument, "Instrument", Block));
        builder.ConnectToMaster(instrumentNode);
        builder.WireEvents(sourceNode, instrumentNode);
        var graph = builder.Build(Block, new MixerStripState());

        Assert.True(mailbox.TryWrite(0x90, 60, 100, TimeSpan.FromTicks(1)));
        Render(graph);
        Assert.Contains(PluginEvent.NoteOn(0, 0, 60, 100), Assert.Single(instrument.Inputs));

        Assert.True(mailbox.TryWrite(0x90, 61, 100, TimeSpan.FromTicks(2)));
        Assert.True(mailbox.TryWrite(0x90, 62, 100, TimeSpan.FromTicks(3)));
        Assert.True(mailbox.TryWrite(0x90, 63, 100, TimeSpan.FromTicks(4)));
        Assert.True(mailbox.TryWrite(0x80, 60, 0, TimeSpan.FromTicks(5)));
        Assert.True(mailbox.TryWrite(0x80, 61, 0, TimeSpan.FromTicks(6)));

        Render(graph);
        var releaseBlock = instrument.Inputs[^1];
        Assert.Contains(PluginEvent.NoteOff(0, 0, 60, 64), releaseBlock);
        Assert.DoesNotContain(releaseBlock, e => e.Kind == PluginEventKind.NoteOn);

        for (var i = 0; i < 4; i++)
        {
            Render(graph);
        }

        Assert.False(mailbox.ReleasePending);
        Assert.True(mailbox.TryWrite(0x90, 64, 100, TimeSpan.FromTicks(7)));
        Render(graph);
        Assert.Contains(PluginEvent.NoteOn(0, 0, 64, 100), instrument.Inputs[^1]);
    }

    [Fact]
    public void Source_CapturesTheExactModeledHeardFrameTimestamp()
    {
        var source = Guid.NewGuid();
        var mailbox = new LiveIngressMailbox(source);
        var meter = new LiveMeter();
        var node = new LiveInputNode(mailbox, meter) { AdditionalLatencyFrames = 96 };
        var instrument = new RecordingProcessor("Instrument");
        var builder = new AudioGraphBuilder();
        var sourceNode = builder.AddNode(node);
        var instrumentNode = builder.AddNode(new PluginNode(instrument, "Instrument", Block));
        builder.ConnectToMaster(instrumentNode);
        builder.WireEvents(sourceNode, instrumentNode);
        var graph = builder.Build(Block, new MixerStripState());
        var inputTime = TimeSpan.FromSeconds(5);
        var heardTimestamp = 20 * Stopwatch.Frequency;
        var modelCaptureId = 7;

        Assert.True(meter.ModelCapture.Begin(modelCaptureId));
        Assert.True(mailbox.TryWrite(0x90, 60, 100, inputTime));
        var output = new float[2 * Block];
        graph.Render(
            new AudioRenderContext(Block, Rate, true, 0, false, HeardTimestamp: heardTimestamp),
            StereoBuffer.Of(output, Block, Block));

        Assert.True(meter.ModelCapture.TryEnd(modelCaptureId, out var samples, out var overflow));
        Assert.Equal(0, overflow);
        Assert.Equal(
            new LiveModelSample(
                LiveModelCapture.ToStopwatchTicks(inputTime.Ticks),
                heardTimestamp + (96L * Stopwatch.Frequency / Rate)),
            Assert.Single(samples));
    }

    [Fact]
    public void Thru_ReleasesHeldNotesAndSustainOnTheirOriginalGraphTrack()
    {
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        var firstTrack = Guid.NewGuid();
        var nextTrack = Guid.NewGuid();
        var first = new RecordingProcessor("First");
        var next = new RecordingProcessor("Next");
        var builder = new AudioGraphBuilder();
        var firstSource = builder.AddNode(midi.LiveInputNode(firstTrack));
        var firstInstrument = builder.AddNode(new PluginNode(first, "First instrument", Block));
        var nextSource = builder.AddNode(midi.LiveInputNode(nextTrack));
        var nextInstrument = builder.AddNode(new PluginNode(next, "Next instrument", Block));
        builder.ConnectToMaster(firstInstrument);
        builder.ConnectToMaster(nextInstrument);
        builder.WireEvents(firstSource, firstInstrument);
        builder.WireEvents(nextSource, nextInstrument);
        var graph = builder.Build(Block, new MixerStripState());
        var input = new MidiEngine.InputEntry(1, null, "test", "Input");

        midi.Apply(new SetThru(firstTrack));
        midi.Receive(input, [0xB0, 64, 127], TimeSpan.FromTicks(1));
        midi.Receive(input, [0x90, 60, 100], TimeSpan.FromTicks(2));
        midi.Apply(new SetThru(nextTrack));
        midi.Receive(input, [0x80, 60, 0], TimeSpan.FromTicks(3));
        midi.Receive(input, [0xB0, 64, 0], TimeSpan.FromTicks(4));
        Render(graph);

        Assert.Equal(
            [
                PluginEvent.ControlChange(0, 0, 64, 127),
                PluginEvent.NoteOn(0, 0, 60, 100),
                PluginEvent.NoteOff(0, 0, 60, 0),
                PluginEvent.ControlChange(0, 0, 64, 0),
            ],
            Assert.Single(first.Inputs));
        Assert.Empty(Assert.Single(next.Inputs));
    }

    [Fact]
    public void GraphParameterChange_ReleasesHeldNoteAtItsOriginalTranspositionOnly()
    {
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        var track = Guid.NewGuid();
        var transpose = Guid.NewGuid();
        var instrumentKey = Guid.NewGuid();
        var instrument = new RecordingProcessor("Instrument");
        using var realizer = new AudioGraphRealizer(
            Rate,
            Block,
            described => described.Key == instrumentKey ? instrument : null,
            described => described.Kind switch
            {
                DescribedNodeKind.LiveInput => midi.LiveInputNode(described.Key),
                DescribedNodeKind.EventDevice => BuiltInEventNode.Create(described),
                _ => null,
            });
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false, trackRetirements: true);
        var driver = new OfflineAudioDriver(engine, serviceStreams: false);

        AudioGraphDescription Description(int semitones)
        {
            var device = BuiltInDevices.WithTranspose(BuiltInDevices.CreateTranspose(0), semitones);
            var stored = device.ValueOf(BuiltInDevices.TransposeSemitones)!.Value.Value;
            var builder = new AudioGraphDescriptionBuilder();
            var source = builder.AddNode(new DescribedNode(DescribedNodeKind.LiveInput, track, "Live input"));
            var effect = builder.AddNode(new DescribedNode(DescribedNodeKind.EventDevice, transpose, "Transpose")
            {
                Events = new DescribedEventDevice(BuiltInDevices.Transpose.Id.Value, 0, 480)
                {
                    Parameters = [new DescribedParameterValue(BuiltInDevices.TransposeSemitones.Value, stored)],
                },
            });
            var output = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, instrumentKey, "Instrument"));
            builder.ConnectToMaster(output);
            builder.WireEvents(source, effect);
            builder.WireEvents(effect, output);
            return builder.Build(0, [track, transpose, instrumentKey]);
        }

        var initial = realizer.PrepareGraph(Description(0));
        engine.PreparePublication(initial.Realization.Graph);
        initial.Commit();
        engine.CommitPublication(initial.Realization.Graph);
        Assert.True(midi.PostLive(track, 0xB0, 64, 127, TimeSpan.FromTicks(1)));
        Assert.True(midi.PostLive(track, 0x90, 64, 100, TimeSpan.FromTicks(1)));
        driver.Render(Block, Block);
        Assert.Contains(PluginEvent.ControlChange(0, 0, 64, 127), instrument.Inputs[0]);
        Assert.Contains(PluginEvent.NoteOn(0, 0, 64, 100), instrument.Inputs[0]);

        var updated = realizer.PrepareGraph(Description(7));
        engine.PreparePublication(updated.Realization.Graph);
        updated.Commit();
        engine.CommitPublication(updated.Realization.Graph);
        updated.ArmStateHandoffs(engine.RetireReaders());
        Assert.True(midi.PostLive(track, 0x80, 64, 64, TimeSpan.FromTicks(2)));
        Assert.True(midi.PostLive(track, 0xB0, 64, 0, TimeSpan.FromTicks(2)));
        driver.Render(Block, Block);

        Assert.Equal(
            [PluginEvent.NoteOff(0, 0, 64, 64), PluginEvent.ControlChange(0, 0, 64, 0)],
            instrument.Inputs[1]);
    }

    [Fact]
    public void ASecondGraphPublicationWaitsForThePriorEventHandoffToDrain()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var registry = new PluginRegistry(restarted: false);
            using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: registry);
            using var host = new AudioHost(
                midi.Playback,
                new TestAudioBackend(),
                restarted: false,
                test: true,
                startThread: false,
                plugins: registry)
            {
                RouteOwner = midi,
            };
            var shape = new ExchangeOptions(Block, 0, 2, slotCount: 2);
            var exchangePath = Path.Combine(folder.FullName, "instrument.bsx");
            using var worker = WorkerBlockExchange.Create(exchangePath, shape, 1);
            var track = Guid.NewGuid();
            var transpose = Guid.NewGuid();
            var instrument = Guid.NewGuid();
            host.Apply(new SetAudio(1, true, null, Rate, Block, 0, Block, false));
            host.RunPending();
            var driver = new OfflineAudioDriver(Assert.IsType<AudioEngine>(host.Engine), serviceStreams: false);

            Load(1, 0);
            var reports = new List<EngineMessage>();
            host.Report(reports.Add);
            Assert.Contains(reports.OfType<AudioGraphLoaded>(), loaded => loaded.GraphId == 1 && loaded.Applied);
            Assert.True(midi.PostLive(track, 0x90, 60, 100, TimeSpan.FromTicks(1)));
            driver.Render(Block, Block);
            Assert.Contains(PluginEvent.NoteOn(0, 0, 60, 100), ReadInput(worker));

            Load(2, 7);
            Load(3, 12);
            Load(4, -5);
            reports.Clear();
            host.Report(reports.Add);
            Assert.Contains(reports.OfType<AudioGraphLoaded>(), loaded => loaded.GraphId == 3 && !loaded.Applied);
            Assert.DoesNotContain(reports.OfType<AudioGraphLoaded>(), loaded => loaded.GraphId == 4);

            Assert.True(midi.PostLive(track, 0x80, 60, 64, TimeSpan.FromTicks(2)));
            driver.Render(Block, Block);
            Assert.Contains(PluginEvent.NoteOff(0, 0, 60, 64), ReadInput(worker));

            host.RunPending();
            host.Report(reports.Add);
            Assert.Contains(reports.OfType<AudioGraphLoaded>(), loaded => loaded.GraphId == 4 && loaded.Applied);

            void Load(long id, int semitones)
            {
                var device = BuiltInDevices.WithTranspose(BuiltInDevices.CreateTranspose(0), semitones);
                var stored = device.ValueOf(BuiltInDevices.TransposeSemitones)!.Value.Value;
                var builder = new AudioGraphDescriptionBuilder();
                var source = builder.AddNode(new DescribedNode(DescribedNodeKind.LiveInput, track, "Live input"));
                var effect = builder.AddNode(new DescribedNode(DescribedNodeKind.EventDevice, transpose, "Transpose")
                {
                    Events = new DescribedEventDevice(BuiltInDevices.Transpose.Id.Value, 0, 480)
                    {
                        Parameters = [new DescribedParameterValue(BuiltInDevices.TransposeSemitones.Value, stored)],
                    },
                });
                var link = new DescribedPluginLink(shape, 2, TimeSpan.Zero, false, Block,
                    new PluginDataPlane(exchangePath, 1, shape));
                var output = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, instrument, "Instrument") { Link = link });
                builder.ConnectToMaster(output);
                builder.WireEvents(source, effect);
                builder.WireEvents(effect, output);
                var path = Path.Combine(folder.FullName, $"{id}.bsgr");
                File.WriteAllBytes(path, AudioGraphImage.ToArray(builder.Build(0, [instrument])));
                host.Apply(new LoadAudioGraph(id, path, Rate, Block));
                host.RunPending();
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }

        static PluginEvent[] ReadInput(WorkerBlockExchange worker)
        {
            Assert.True(worker.TryBeginBlock(out var block));
            var events = new PluginEvent[block.InputEventCount];
            for (var i = 0; i < events.Length; i++)
            {
                var e = default(PluginEvent);
                Assert.True(block.TryReadInputEvent(i, ref e));
                events[i] = e;
            }

            worker.CompleteBlock(ref block, BlockStatus.Ok);
            return events;
        }
    }

    [Fact]
    public void PostLive_EnqueuesWithoutAllocatingAfterTheSourceIsPrepared()
    {
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        var track = Guid.NewGuid();
        _ = midi.LiveInputNode(track);
        for (var i = 0; i < 8; i++)
        {
            Assert.True(midi.PostLive(track, 0x90, 60, 100, TimeSpan.FromTicks(i)));
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 512; i++)
        {
            if (!midi.PostLive(track, 0x90, 60, 100, TimeSpan.FromTicks(i)))
            {
                Assert.Fail("Prepared live ingress rejected a message before reaching its bounded normal-event limit.");
            }
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocated);
    }

    [Fact]
    public void Panic_ReleasesNotesHeldByGraphIngress()
    {
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        var track = Guid.NewGuid();
        var instrument = new RecordingProcessor("Instrument");
        var builder = new AudioGraphBuilder();
        var source = builder.AddNode(midi.LiveInputNode(track));
        var target = builder.AddNode(new PluginNode(instrument, "Instrument", Block));
        builder.ConnectToMaster(target);
        builder.WireEvents(source, target);
        var graph = builder.Build(Block, new MixerStripState());

        Assert.True(midi.PostLive(track, 0x90, 60, 100, TimeSpan.FromTicks(1)));
        Render(graph);
        midi.Apply(new Panic());
        Render(graph);

        Assert.Contains(PluginEvent.NoteOff(0, 0, 60, 64), instrument.Inputs[^1]);
    }

    private static void Render(AudioGraph graph)
    {
        var output = new float[2 * Block];
        graph.Render(new AudioRenderContext(Block, Rate, true, 0, false), StereoBuffer.Of(output, Block, Block));
    }

    private sealed class RecordingProcessor(string name) : IPluginProcessor
    {
        public event EventHandler<NotificationKind>? Changed
        {
            add { }
            remove { }
        }

        public string Name => name;

        public List<PluginEvent[]> Inputs => _inputs;

        private readonly List<PluginEvent[]> _inputs = [];

        public int MaxBlockFrames => Block;
        public int InputChannels => 0;
        public int OutputChannels => 2;
        public int SidechainChannels => 0;
        public int EventCapacity => 4096;
        public int ReportedLatencyFrames => 0;
        public bool QueueParameterChange(uint parameterId, double normalizedValue, int sampleOffset) => true;

        public BlockOutcome ProcessBlock(int frames, ReadOnlySpan<float> input, Span<float> output, ReadOnlySpan<PluginEvent> inputEvents,
            Span<PluginEvent> outputEvents, in TransportState transport, ReadOnlySpan<float> sidechain = default)
        {
            output.Clear();
            _inputs.Add(inputEvents.ToArray());
            return new BlockOutcome(ProcessOutcome.Processed, 0, false);
        }
    }
}
