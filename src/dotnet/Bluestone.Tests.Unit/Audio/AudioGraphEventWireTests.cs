using System.Diagnostics;
using Bluestone.Audio;
using Bluestone.Audio.Devices;
using Bluestone.Audio.Plugins;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Tests.Unit.Plugins;

namespace Bluestone.Tests.Unit.Audio;

/// <summary>
/// ADR 0057 event wires (#212): a source's events reach their consumers in the same block at their own frames, through
/// one instance per node whatever reaches it, never across a loop, and what a wire started is released when it goes.
/// </summary>
public sealed class AudioGraphEventWireTests : IDisposable
{
    private const int Block = 128;
    private const int Rate = 48_000;
    private readonly TestDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void ASourcesEvents_ReachTheInstrument_InTheSameBlock_AtTheirFrames()
    {
        var source = new Probe("Source") { Emit = _ => [PluginEvent.NoteOn(17, 0, 60, 100), PluginEvent.NoteOff(90, 0, 60, 0)] };
        var instrument = new Probe("Instrument");
        var builder = new AudioGraphBuilder();
        var instrumentNode = builder.AddNode(new PluginNode(instrument, "Instrument", Block));
        var sourceNode = builder.AddNode(new PluginNode(source, "Source", Block));
        builder.ConnectToMaster(instrumentNode);
        builder.WireEvents(sourceNode, instrumentNode);
        var graph = builder.Build(Block, new MixerStripState());

        Render(graph, 0);

        var block = Assert.Single(instrument.Inputs);
        Assert.Equal([PluginEvent.NoteOn(17, 0, 60, 100), PluginEvent.NoteOff(90, 0, 60, 0)], block);
    }

    [Fact]
    public void AnEffectSharedByTwoInstruments_RunsOncePerBlock_AndFeedsBoth()
    {
        var source = new Probe("Source") { Emit = block => block == 0 ? [PluginEvent.NoteOn(5, 0, 60, 100)] : [] };
        var effect = new Probe("Effect", outputChannels: 0) { Shift = 7 };
        var a = new Probe("A");
        var b = new Probe("B");
        var builder = new AudioGraphBuilder();
        var nodes = new[] { source, effect, a, b }.Select(p => builder.AddNode(new PluginNode(p, p.Name, Block))).ToArray();
        builder.ConnectToMaster(nodes[2]);
        builder.ConnectToMaster(nodes[3]);
        builder.WireEvents(nodes[0], nodes[1]);
        builder.WireEvents(nodes[1], nodes[2]);
        builder.WireEvents(nodes[1], nodes[3]);
        var graph = builder.Build(Block, new MixerStripState());

        Render(graph, 0);
        Render(graph, Block);

        Assert.Equal(2, effect.Calls);
        Assert.Equal([PluginEvent.NoteOn(5, 0, 67, 100)], a.Inputs[0]);
        Assert.Equal([PluginEvent.NoteOn(5, 0, 67, 100)], b.Inputs[0]);
    }

    [Fact]
    public void TwoSourcesIntoOneEffect_AreMergedAtItsInput_NoneDropped()
    {
        var first = new Probe("Track 1") { Emit = block => block == 0 ? [PluginEvent.NoteOn(3, 0, 60, 100)] : [] };
        var second = new Probe("Track 2") { Emit = block => block == 0 ? [PluginEvent.NoteOn(40, 1, 64, 90)] : [] };
        var effect = new Probe("Effect", outputChannels: 0) { Shift = 0 };
        var instrument = new Probe("Instrument");
        var builder = new AudioGraphBuilder();
        var nodes = new[] { first, second, effect, instrument }.Select(p => builder.AddNode(new PluginNode(p, p.Name, Block))).ToArray();
        builder.ConnectToMaster(nodes[3]);
        builder.WireEvents(nodes[0], nodes[2]);
        builder.WireEvents(nodes[1], nodes[2]);
        builder.WireEvents(nodes[2], nodes[3]);
        var graph = builder.Build(Block, new MixerStripState());

        Render(graph, 0);

        Assert.Equal(1, effect.Calls);
        Assert.Equal([PluginEvent.NoteOn(3, 0, 60, 100), PluginEvent.NoteOn(40, 1, 64, 90)], effect.Inputs[0]);
        Assert.Equal([PluginEvent.NoteOn(3, 0, 60, 100), PluginEvent.NoteOn(40, 1, 64, 90)], instrument.Inputs[0]);
    }

    [Fact]
    public void AWireThatWouldCloseALoopAcrossMedia_CarriesNothing_AndIsReported()
    {
        // The instrument's audio feeds the source (event → instrument → audio → source).
        var source = new Probe("Source") { Emit = _ => [PluginEvent.NoteOn(0, 0, 60, 100)] };
        var instrument = new Probe("Instrument");
        var realizer = new AudioGraphRealizer(Rate, Block, d => d.Key == SourceKey ? source : instrument);
        var description = new AudioGraphDescriptionBuilder();
        var s = description.AddNode(Plugin(SourceKey, "Source"));
        var i = description.AddNode(Plugin(InstrumentKey, "Instrument"));
        description.Connect(i, s);
        description.WireEvents(s, i);
        description.ConnectToMaster(s);

        var realized = realizer.Realize(description.Build(0, [SourceKey, InstrumentKey]));
        Render(realized.Graph, 0);

        Assert.Contains(realized.Problems, p => p.Contains("would close a loop", StringComparison.Ordinal));
        Assert.All(instrument.Inputs, block => Assert.Empty(block));
    }

    [Fact]
    public void AWireThatGoes_ReleasesWhatItStarted_AtTheInstrument_BeforeAnythingElse()
    {
        var source = new Probe("Source") { Emit = block => block == 0 ? [PluginEvent.NoteOn(9, 0, 60, 100), PluginEvent.ControlChange(9, 0, 64, 127)] : [] };
        var instrument = new Probe("Instrument");
        var realizer = new AudioGraphRealizer(Rate, Block, d => d.Key == SourceKey ? source : instrument);
        AudioGraphDescription Graph(bool wired)
        {
            var description = new AudioGraphDescriptionBuilder();
            var s = description.AddNode(Plugin(SourceKey, "Source"));
            var i = description.AddNode(Plugin(InstrumentKey, "Instrument"));
            description.ConnectToMaster(i);
            if (wired)
            {
                description.WireEvents(s, i);
            }

            return description.Build(0, [SourceKey, InstrumentKey]);
        }

        Render(realizer.Realize(Graph(wired: true)).Graph, 0);
        var unwired = realizer.Realize(Graph(wired: false)).Graph;
        Render(unwired, Block);
        Render(unwired, 2 * Block);

        Assert.Equal([PluginEvent.NoteOn(9, 0, 60, 100), PluginEvent.ControlChange(9, 0, 64, 127)], instrument.Inputs[0]);
        Assert.Equal([PluginEvent.ControlChange(0, 0, 64, 0), PluginEvent.NoteOff(0, 0, 60)], instrument.Inputs[1]);
        Assert.Empty(instrument.Inputs[2]);
    }

    [Fact]
    public void ATransferredWire_KeepsItsHeldNoteAndPedalForTheOriginalRelease()
    {
        var oldSource = new PluginNode(new Probe("Old source"), "Old source", Block);
        var newSource = new PluginNode(new Probe("New source"), "New source", Block);
        var instrument = new PluginNode(new Probe("Instrument"), "Instrument", Block);
        var oldWire = new EventWire(oldSource, instrument);
        var newWire = new EventWire(newSource, instrument);
        oldWire.Track(PluginEvent.ControlChange(0, 0, 64, 127));
        oldWire.Track(PluginEvent.NoteOn(0, 0, 64, 100));
        oldWire.Seal();

        oldWire.TransferHeldStateTo(newWire);

        Span<PluginEvent> releases = stackalloc PluginEvent[2];
        Assert.Equal(0, oldWire.Release(releases));
        newWire.Track(PluginEvent.ControlChange(0, 0, 64, 0));
        newWire.Track(PluginEvent.NoteOff(0, 0, 64, 64));
        Assert.Equal(0, newWire.Release(releases));
        Assert.True(oldWire.IsQuiet);
    }

    [Fact]
    public void ASourceReboundToAnotherInstance_ReleasesTheOldWiresNotes_BeforeTheNewSourcesFirstNote()
    {
        var old = new Probe("Old source") { Emit = block => block == 0 ? [PluginEvent.NoteOn(4, 0, 60, 100)] : [] };
        var next = new Probe("New source") { Emit = _ => [PluginEvent.NoteOn(8, 0, 61, 100)] };
        var instrument = new Probe("Instrument");
        IPluginProcessor current = old;
        var realizer = new AudioGraphRealizer(Rate, Block, d => d.Key == SourceKey ? current : instrument);
        AudioGraphDescription Graph()
        {
            var description = new AudioGraphDescriptionBuilder();
            var s = description.AddNode(Plugin(SourceKey, "Source"));
            var i = description.AddNode(Plugin(InstrumentKey, "Instrument"));
            description.ConnectToMaster(i);
            description.WireEvents(s, i);
            return description.Build(0, [SourceKey, InstrumentKey]);
        }

        Render(realizer.Realize(Graph()).Graph, 0);
        current = next;
        Render(realizer.Realize(Graph()).Graph, Block);

        Assert.Equal([PluginEvent.NoteOff(0, 0, 60), PluginEvent.NoteOn(8, 0, 61, 100)], instrument.Inputs[1]);
    }

    [Fact]
    public void APluginThatCannotDrive_DefersWiredEvents_ThenDeliversThemInOrder()
    {
        var source = new Probe("Source")
        {
            Emit = block => block switch
            {
                0 => [PluginEvent.NoteOn(17, 0, 60, 100)],
                1 => [PluginEvent.NoteOff(90, 0, 60, 0)],
                _ => [],
            },
        };
        var instrument = new Probe("Instrument");
        var canDrive = false;
        var builder = new AudioGraphBuilder();
        var sourceIndex = builder.AddNode(new PluginNode(source, "Source", Block));
        var instrumentNode = new PluginNode(instrument, "Instrument", Block);
        var instrumentIndex = builder.AddNode(instrumentNode);
        builder.ConfigurePlugin(instrumentIndex, new PluginNode.BlockConfiguration(PluginSchedule.Empty, [], 0, null, () => canDrive));
        builder.ConnectToMaster(instrumentIndex);
        builder.WireEvents(sourceIndex, instrumentIndex);
        var graph = builder.Build(Block, new MixerStripState());

        Render(graph, 0);
        Render(graph, Block);
        canDrive = true;
        Render(graph, 2 * Block);

        Assert.Equal(
            [PluginEvent.NoteOn(0, 0, 60, 100), PluginEvent.NoteOff(0, 0, 60, 0)],
            Assert.Single(instrument.Inputs));
    }

    [Fact]
    public void APluginBehindAReleaseBarrier_DefersWiredEvents_UntilTheBarrierCompletes()
    {
        var source = new Probe("Source")
        {
            Emit = block => block switch
            {
                0 => [PluginEvent.NoteOn(17, 0, 60, 100)],
                1 => [PluginEvent.NoteOff(90, 0, 60, 0)],
                _ => [],
            },
        };
        var instrument = new Probe("Instrument");
        var builder = new AudioGraphBuilder();
        var sourceIndex = builder.AddNode(new PluginNode(source, "Source", Block));
        var instrumentNode = new PluginNode(instrument, "Instrument", Block);
        var instrumentIndex = builder.AddNode(instrumentNode);
        builder.ConnectToMaster(instrumentIndex);
        builder.WireEvents(sourceIndex, instrumentIndex);
        var graph = builder.Build(Block, new MixerStripState());
        var barrier = new PluginNode.Retirement(instrumentNode, Block, null);
        graph.PrepareReleaseBarriers(new Dictionary<PluginNode, PluginNode.Retirement> { [instrumentNode] = barrier });

        Render(graph, 0);
        Render(graph, Block);
        barrier.Advance();
        Render(graph, 2 * Block);

        Assert.Equal(
            [PluginEvent.NoteOn(0, 0, 60, 100), PluginEvent.NoteOff(0, 0, 60, 0)],
            Assert.Single(instrument.Inputs));
    }

    [Fact]
    public void AFullDeferredEventBuffer_DropsNewStartsAndReleasesHeldNotesAfterRecovery()
    {
        var source = new Probe("Source")
        {
            Capacity = 4,
            Emit = block => block switch
            {
                0 => [PluginEvent.NoteOn(0, 0, 60, 100), PluginEvent.NoteOn(0, 0, 61, 100)],
                1 => [PluginEvent.NoteOn(0, 0, 62, 100), PluginEvent.NoteOn(0, 0, 63, 100)],
                2 => [PluginEvent.NoteOn(0, 0, 64, 100), PluginEvent.NoteOn(0, 0, 65, 100)],
                _ => [],
            },
        };
        var instrument = new Probe("Instrument") { Capacity = 2 };
        var canDrive = false;
        var builder = new AudioGraphBuilder();
        var sourceIndex = builder.AddNode(new PluginNode(source, "Source", Block));
        var instrumentIndex = builder.AddNode(new PluginNode(instrument, "Instrument", Block));
        builder.ConfigurePlugin(instrumentIndex, new PluginNode.BlockConfiguration(PluginSchedule.Empty, [], 0, null, () => canDrive));
        builder.ConnectToMaster(instrumentIndex);
        builder.WireEvents(sourceIndex, instrumentIndex);
        var graph = builder.Build(Block, new MixerStripState());

        Render(graph, 0);
        Render(graph, Block);
        Render(graph, 2 * Block);
        canDrive = true;
        Render(graph, 3 * Block);
        Render(graph, 4 * Block);

        Assert.Equal(
            [PluginEvent.NoteOff(0, 0, 60), PluginEvent.NoteOff(0, 0, 61)],
            instrument.Inputs[0]);
        Assert.Equal(
            [PluginEvent.NoteOff(0, 0, 62), PluginEvent.NoteOff(0, 0, 63)],
            instrument.Inputs[1]);
    }

    [Fact]
    public void AWireRetiredWhileAnOlderGraphStillRenders_IsReleasedEvenAfterAnotherPublication()
    {
        // The old graph delivers a note on the wire after two newer graphs without it were prepared.
        var source = new Probe("Source") { Emit = block => block == 1 ? [PluginEvent.NoteOn(2, 0, 60, 100)] : [] };
        var instrument = new Probe("Instrument");
        var realizer = new AudioGraphRealizer(Rate, Block, d => d.Key == SourceKey ? source : instrument);
        AudioGraphDescription Graph(bool wired)
        {
            var description = new AudioGraphDescriptionBuilder();
            var s = description.AddNode(Plugin(SourceKey, "Source"));
            var i = description.AddNode(Plugin(InstrumentKey, "Instrument"));
            description.ConnectToMaster(i);
            if (wired)
            {
                description.WireEvents(s, i);
            }

            return description.Build(0, [SourceKey, InstrumentKey]);
        }

        var old = realizer.Realize(Graph(wired: true)).Graph;
        Render(old, 0);
        realizer.Realize(Graph(wired: false));
        var latest = realizer.Realize(Graph(wired: false)).Graph;
        Render(old, Block);
        Render(latest, 2 * Block);

        Assert.Equal([PluginEvent.NoteOn(2, 0, 60, 100)], instrument.Inputs[1]);
        Assert.Equal([PluginEvent.NoteOff(0, 0, 60)], instrument.Inputs[2]);
    }

    [Fact]
    public void WhenTheInstrumentsInputIsFull_NewNotesAreShedFirst_AndALostReleaseReleasesEverythingTheWireHolds()
    {
        // The instrument takes 4 events a block.
        var source = new Probe("Source")
        {
            Emit = block => block switch
            {
                0 => [PluginEvent.NoteOn(0, 0, 60, 100), PluginEvent.NoteOn(0, 0, 61, 100)],
                1 => [PluginEvent.NoteOn(1, 0, 62, 100), PluginEvent.NoteOn(2, 0, 63, 100), PluginEvent.NoteOn(3, 0, 64, 100), PluginEvent.NoteOn(3, 0, 65, 100), PluginEvent.NoteOff(4, 0, 60, 0)],
                2 => [PluginEvent.NoteOff(1, 0, 65, 0), PluginEvent.NoteOff(1, 0, 61, 0), PluginEvent.NoteOff(1, 0, 62, 0), PluginEvent.NoteOff(1, 0, 63, 0), PluginEvent.NoteOff(1, 0, 64, 0)],
                _ => [],
            },
            Capacity = 8,
        };
        var instrument = new Probe("Instrument") { Capacity = 4 };
        var builder = new AudioGraphBuilder();
        var s = builder.AddNode(new PluginNode(source, "Source", Block));
        var i = builder.AddNode(new PluginNode(instrument, "Instrument", Block));
        builder.ConnectToMaster(i);
        builder.WireEvents(s, i);
        var graph = builder.Build(Block, new MixerStripState());

        for (var block = 0; block < 4; block++)
        {
            Render(graph, block * Block);
        }

        // Block 1: a new note is shed so the release keeps its place, and what is delivered stays in order.
        Assert.Equal([PluginEvent.NoteOn(1, 0, 62, 100), PluginEvent.NoteOn(2, 0, 63, 100), PluginEvent.NoteOn(3, 0, 64, 100), PluginEvent.NoteOff(4, 0, 60, 0)], instrument.Inputs[1]);
        // Block 2: five releases do not fit four places (65 never started there); the lost one is released next block.
        Assert.Equal([PluginEvent.NoteOff(1, 0, 65, 0), PluginEvent.NoteOff(1, 0, 61, 0), PluginEvent.NoteOff(1, 0, 62, 0), PluginEvent.NoteOff(1, 0, 63, 0)], instrument.Inputs[2]);
        Assert.Equal([PluginEvent.NoteOff(0, 0, 64)], instrument.Inputs[3]);
    }

    [Theory]
    [InlineData(64)]
    [InlineData(128)]
    public void ASourceThroughAnEffectIntoAnInstrument_WhoseWorkersStall_WaitNoLongerThanTheSharedBudgetInAll(int frames)
    {
        // The engine's serial same-block chain (ADR 0057): three depth-1 collects share one 60%-of-period bound.
        const double share = 0.6;
        var shape = new ExchangeOptions(frames, 0, 2);
        var effectShape = new ExchangeOptions(frames, 0, 0);
        var workers = new List<WorkerBlockExchange>();
        var instances = new List<AttachedPluginInstance>();
        var builder = new AudioGraphBuilder();
        var nodes = new int[3];
        try
        {
            for (var n = 0; n < nodes.Length; n++)
            {
                var path = _directory.File($"serial-{frames}-{n}");
                var options = n == 1 ? effectShape : shape;
                workers.Add(WorkerBlockExchange.Create(path, options, 1));
                var instance = new AttachedPluginInstance(options, 1, TimeSpan.FromMilliseconds(2), bypassOnFailure: false);
                instance.Attach(new PluginDataPlane(path, 1, options));
                instances.Add(instance);
                nodes[n] = builder.AddNode(new PluginNode(instance, $"Plugin {n}", frames));
            }

            builder.ConnectToMaster(nodes[2]);
            builder.WireEvents(nodes[0], nodes[1]);
            builder.WireEvents(nodes[1], nodes[2]);
            using var engine = new AudioEngine(Rate, frames, streamFromDisk: false) { CollectBudgetShare = share };
            engine.Publish(builder.Build(frames, new MixerStripState()));
            var buffer = new float[2 * frames];
            var budget = TimeSpan.FromSeconds(share * frames / Rate);
            var waits = new List<TimeSpan>();
            for (var callback = 0; callback < 20; callback++)
            {
                var started = Stopwatch.GetTimestamp();
                engine.Render(buffer, frames, 2, new AudioDeviceBlock(callback * frames, started, TimeSpan.Zero, Rate, false));
                waits.Add(Stopwatch.GetElapsedTime(started));
            }

            // Unbounded, every callback would wait 3 × 2 ms.
            var shortest = waits.Min();
            Assert.True(shortest <= budget + TimeSpan.FromMilliseconds(0.25), $"Shortest callback {shortest.TotalMilliseconds:0.000} ms; budget {budget.TotalMilliseconds:0.000} ms.");
        }
        finally
        {
            instances.ForEach(i => i.Dispose());
            workers.ForEach(w => w.Dispose());
        }
    }

    private static readonly Guid SourceKey = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid InstrumentKey = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    private static DescribedNode Plugin(Guid key, string name) => new(DescribedNodeKind.Plugin, key, name);

    private static void Render(AudioGraph graph, long songFrame)
    {
        var output = new float[2 * Block];
        graph.Render(new AudioRenderContext(Block, Rate, true, songFrame, songFrame == 0), StereoBuffer.Of(output, Block, Block));
    }

    /// <summary>A plugin that records what each block brings and puts out what <see cref="Emit"/> says (or its input, transformed).</summary>
    private sealed class Probe(string name, int outputChannels = 2) : IPluginProcessor
    {
        private int _block;

        public event EventHandler<NotificationKind>? Changed
        {
            add { }
            remove { }
        }

        public string Name => name;

        public Func<int, PluginEvent[]>? Emit { get; init; }

        public int Capacity { get; init; } = 64;

        public List<PluginEvent[]> Inputs { get; } = [];

        public int Calls => Inputs.Count;

        public int MaxBlockFrames => Block;

        public int InputChannels => 0;

        public int OutputChannels => outputChannels;

        public int SidechainChannels => 0;

        public int EventCapacity => Capacity;

        public int ReportedLatencyFrames => 0;

        public BlockOutcome ProcessBlock(int frames, ReadOnlySpan<float> input, Span<float> output, ReadOnlySpan<PluginEvent> inputEvents,
            Span<PluginEvent> outputEvents, in TransportState transport, ReadOnlySpan<float> sidechain = default)
        {
            output.Clear();
            Inputs.Add(inputEvents.ToArray());
            // A source puts out what Emit says; an effect what it was given, transposed by Shift.
            var emitted = Shift is { } shift
                ? [.. inputEvents.ToArray().Select(e => e.Kind == PluginEventKind.NoteOn ? PluginEvent.NoteOn(e.SampleOffset, e.Channel, e.Data1 + shift, e.Data2) : e)]
                : Emit?.Invoke(_block) ?? [];

            _block++;
            emitted.CopyTo(outputEvents);
            return new BlockOutcome(ProcessOutcome.Processed, emitted.Length, false);
        }

        public int? Shift { get; init; }

        public bool QueueParameterChange(uint parameterId, double normalizedValue, int sampleOffset) => true;
    }
}
