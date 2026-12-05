using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Tests.Unit.Audio;

/// <summary>ADR 0056: a plugin node hands the events its plugin puts out to its listeners in the same block, at their offsets.</summary>
public sealed class PluginNodeEventOutputTests
{
    private const int Block = 64;

    [Fact]
    public void OutputEvents_ReachListeners_InTheSameBlock_WithTheirOffsets()
    {
        var processor = new EmittingProcessor();
        var node = new PluginNode(processor, "Source", Block);
        var listener = new Recorder();
        node.EventOutput.Add(listener);

        processor.Next = [PluginEvent.NoteOn(17, 0, 72, 100)];
        Render(node, songFrame: 0);

        var (frame, e) = Assert.Single(listener.Events);
        Assert.Equal(0, frame);
        Assert.Equal(PluginEventKind.NoteOn, e.Kind);
        Assert.Equal(72, e.Data1);
        Assert.Equal(17, e.SampleOffset);
    }

    [Fact]
    public void ABlockThePluginDoesNotDeliver_PutsOutOnlyReleasesForTheNotesItSounded()
    {
        var processor = new EmittingProcessor();
        var node = new PluginNode(processor, "Source", Block);
        var listener = new Recorder();
        node.EventOutput.Add(listener);
        processor.Next = [PluginEvent.NoteOn(0, 0, 72, 100), PluginEvent.NoteOn(0, 1, 40, 100), PluginEvent.NoteOff(5, 1, 40)];
        Render(node, songFrame: 0);
        listener.Events.Clear();

        // The worker fails: whatever its output buffer holds is not handed on, only the release of the note it left on.
        processor.Fail = true;
        processor.Next = [PluginEvent.NoteOn(0, 0, 90, 100)];
        Render(node, songFrame: Block);
        var (_, released) = Assert.Single(listener.Events);
        Assert.Equal(PluginEventKind.NoteOff, released.Kind);
        Assert.Equal(72, released.Data1);

        listener.Events.Clear();
        Render(node, songFrame: 2 * Block);
        Assert.Empty(listener.Events);
    }

    [Fact]
    public void WithADelayOfOneBlock_EventsArriveAtTheNextBlock_AtTheSameOffsets()
    {
        var processor = new EmittingProcessor();
        var node = new PluginNode(processor, "Source", Block);
        node.EventOutput.DelayBlocks = 1;
        var listener = new Recorder();
        node.EventOutput.Add(listener);
        processor.Next = [PluginEvent.NoteOn(9, 0, 72, 100)];
        Render(node, songFrame: 0);
        Assert.Empty(listener.Events);

        Render(node, songFrame: Block);
        var (frame, e) = Assert.Single(listener.Events);
        Assert.Equal(Block, frame);
        Assert.Equal(9, e.SampleOffset);
    }

    [Fact]
    public void ARemovedListener_HearsNothingMore()
    {
        var processor = new EmittingProcessor();
        var node = new PluginNode(processor, "Source", Block);
        var listener = new Recorder();
        node.EventOutput.Add(listener);
        node.EventOutput.Remove(listener);
        processor.Next = [PluginEvent.NoteOn(0, 0, 72, 100)];
        Render(node, songFrame: 0);
        Assert.Empty(listener.Events);
        Assert.Equal(0, node.EventOutput.Count);
    }

    private static void Render(PluginNode node, long songFrame)
    {
        var input = new StereoBuffer(new float[Block], new float[Block]);
        var output = new StereoBuffer(new float[Block], new float[Block]);
        node.Render(new AudioRenderContext(Block, 48_000, true, songFrame, songFrame == 0), input, output);
    }

    private sealed class Recorder : IPluginEventListener
    {
        public List<(long Frame, PluginEvent Event)> Events { get; } = [];

        public void Receive(in AudioRenderContext context, ReadOnlySpan<PluginEvent> events)
        {
            foreach (var e in events)
            {
                Events.Add((context.SongFrame, e));
            }
        }
    }

    private sealed class EmittingProcessor : IPluginProcessor
    {
        public event EventHandler<NotificationKind>? Changed
        {
            add { }
            remove { }
        }

        public PluginEvent[] Next { get; set; } = [];

        public bool Fail { get; set; }

        public int MaxBlockFrames => Block;

        public int InputChannels => 0;

        public int OutputChannels => 2;

        public int SidechainChannels => 0;

        public int EventCapacity => 64;

        public int ReportedLatencyFrames => 0;

        public BlockOutcome ProcessBlock(int frames, ReadOnlySpan<float> input, Span<float> output, ReadOnlySpan<PluginEvent> inputEvents, Span<PluginEvent> outputEvents, in TransportState transport, ReadOnlySpan<float> sidechain = default)
        {
            output.Clear();
            Next.CopyTo(outputEvents);
            var count = Next.Length;
            Next = [];
            return Fail ? new BlockOutcome(ProcessOutcome.PluginError, 0, false) : new BlockOutcome(ProcessOutcome.Processed, count, false);
        }

        public bool QueueParameterChange(uint parameterId, double normalizedValue, int sampleOffset) => true;
    }
}
