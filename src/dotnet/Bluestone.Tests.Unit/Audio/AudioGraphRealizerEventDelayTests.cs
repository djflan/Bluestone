using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Tests.Unit.Audio;

/// <summary>
/// The realizer's switch for a run-time source's events (ADR 0056, <see cref="AudioGraphRealizer.DelayEventsOneBlock"/>):
/// off, the source's events reach the plugin after it in the same block; on, one block later, held by the source's event
/// output and compensated, so the source's audio is delayed one block more on its way to the master.
/// </summary>
public sealed class AudioGraphRealizerEventDelayTests
{
    private const int Rate = 48_000;
    private const int Block = 128;

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void DelayingEventsOneBlock_HoldsTheSourcesEvents_AndCompensatesForTheBlock(bool delay, int delayBlocks)
    {
        var sourceKey = Guid.NewGuid();
        var instrumentKey = Guid.NewGuid();
        var builder = new AudioGraphDescriptionBuilder();
        var source = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, sourceKey, "Chords"));
        var instrument = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, instrumentKey, "Synth"));
        builder.ConnectEvents(source, instrument);
        builder.ConnectToMaster(source);
        builder.ConnectToMaster(instrument);
        var description = builder.Build(0, [sourceKey, instrumentKey]);
        using var realizer = new AudioGraphRealizer(Rate, Block, _ => new SilentProcessor()) { DelayEventsOneBlock = delay };

        var realized = realizer.Realize(description);

        var sourceNode = realizer.PluginNodes[sourceKey];
        var instrumentNode = realizer.PluginNodes[instrumentKey];
        Assert.Empty(realized.Problems);
        Assert.Equal(delayBlocks, sourceNode.EventOutput.DelayBlocks);
        Assert.Equal(0, instrumentNode.EventOutput.DelayBlocks);
        Assert.Equal(delayBlocks * Block, realized.Graph.LatencyFrames);
        Assert.Equal(delayBlocks * Block, realized.Graph.DelayToMasterOf(sourceNode));
        Assert.Equal(0, realized.Graph.DelayToMasterOf(instrumentNode));
    }

    [Fact]
    public void SwitchingTheDelayOff_ReleasesTheSourceAtTheNextRealization()
    {
        var sourceKey = Guid.NewGuid();
        var instrumentKey = Guid.NewGuid();
        var builder = new AudioGraphDescriptionBuilder();
        var source = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, sourceKey, "Chords"));
        var instrument = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, instrumentKey, "Synth"));
        builder.ConnectEvents(source, instrument);
        builder.ConnectToMaster(instrument);
        var description = builder.Build(0, [sourceKey, instrumentKey]);
        using var realizer = new AudioGraphRealizer(Rate, Block, _ => new SilentProcessor()) { DelayEventsOneBlock = true };
        realizer.Realize(description);

        realizer.DelayEventsOneBlock = false;
        var realized = realizer.Realize(description);

        Assert.Equal(0, realizer.PluginNodes[sourceKey].EventOutput.DelayBlocks);
        Assert.Equal(0, realized.Graph.LatencyFrames);
    }

    [Fact]
    public void ReactivatingAnEventSource_ClearsNotesHeldBeforeItWasDisconnected()
    {
        var sourceKey = Guid.NewGuid();
        var instrumentKey = Guid.NewGuid();
        AudioGraphDescription Description(bool connected)
        {
            var builder = new AudioGraphDescriptionBuilder();
            var instrument = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, instrumentKey, "Synth"));
            if (connected)
            {
                var source = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, sourceKey, "Chords"));
                builder.ConnectEvents(source, instrument);
                builder.ConnectToMaster(source);
            }

            builder.ConnectToMaster(instrument);
            return builder.Build(0, [sourceKey, instrumentKey]);
        }

        var processor = new SilentProcessor();
        using var realizer = new AudioGraphRealizer(Rate, Block, _ => processor) { DelayEventsOneBlock = true };
        var active = Description(connected: true);
        realizer.Realize(active);
        var sourceNode = realizer.PluginNodes[sourceKey];
        var listener = new RecordingListener();
        sourceNode.EventOutput.Add(listener);
        var context = new AudioRenderContext(Block, Rate, false, 0, false);
        sourceNode.EventOutput.Publish(context, [PluginEvent.NoteOn(0, 0, 69, 100)]);
        sourceNode.EventOutput.Publish(context, [PluginEvent.NoteOff(0, 0, 69), PluginEvent.NoteOn(0, 0, 70, 100)]);
        Assert.True(sourceNode.EventOutput.NotesHeld);

        realizer.Realize(Description(connected: false));
        realizer.Realize(active);
        sourceNode.EventOutput.Publish(context, []);

        Assert.False(sourceNode.EventOutput.NotesHeld);
        Assert.Contains(listener.Events, e => e.Kind == PluginEventKind.NoteOff && e.Data1 == 69);
        Assert.DoesNotContain(listener.Events, e => e.Kind == PluginEventKind.NoteOn && e.Data1 == 70);
    }

    [Fact]
    public void ReactivatingAPluginWithoutSoftwareEventEdges_ClearsItsOldHeldNotes()
    {
        var sourceKey = Guid.NewGuid();
        AudioGraphDescription Description(bool active)
        {
            var builder = new AudioGraphDescriptionBuilder();
            if (active)
            {
                var source = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, sourceKey, "Generator"));
                builder.ConnectToMaster(source);
            }

            return builder.Build(0, [sourceKey]);
        }

        var processor = new SilentProcessor();
        using var realizer = new AudioGraphRealizer(Rate, Block, _ => processor);
        realizer.Realize(Description(active: true));
        var sourceNode = realizer.PluginNodes[sourceKey];
        var context = new AudioRenderContext(Block, Rate, false, 0, false);
        sourceNode.EventOutput.Publish(context, [PluginEvent.NoteOn(0, 0, 69, 100)]);
        Assert.True(sourceNode.EventOutput.NotesHeld);

        realizer.Realize(Description(active: false));
        realizer.Realize(Description(active: true));
        sourceNode.EventOutput.Publish(context, []);

        Assert.False(sourceNode.EventOutput.NotesHeld);
    }

    private sealed class SilentProcessor : IPluginProcessor
    {
        public event EventHandler<NotificationKind>? Changed
        {
            add
            {
            }

            remove
            {
            }
        }

        public int MaxBlockFrames => Block;

        public int InputChannels => 0;

        public int OutputChannels => 2;

        public int SidechainChannels => 0;

        public int EventCapacity => 16;

        public int ReportedLatencyFrames => 0;

        public BlockOutcome ProcessBlock(int frames, ReadOnlySpan<float> input, Span<float> output, ReadOnlySpan<PluginEvent> inputEvents, Span<PluginEvent> outputEvents, in TransportState transport, ReadOnlySpan<float> sidechain = default)
        {
            output.Clear();
            return new BlockOutcome(ProcessOutcome.Processed, 0, false);
        }

        public bool QueueParameterChange(uint parameterId, double normalizedValue, int sampleOffset) => true;
    }

    private sealed class RecordingListener : IPluginEventListener
    {
        public List<PluginEvent> Events { get; } = [];

        public void Receive(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events) => Events.AddRange(events.ToArray());
    }
}
