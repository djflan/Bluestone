using System.Diagnostics;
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
    public void OutputTelemetry_CountsOverlaps_AndAllNotesOff_WithoutAnyListener()
    {
        var processor = new EmittingProcessor();
        var node = new PluginNode(processor, "Source", Block);
        processor.Next = [PluginEvent.NoteOn(0, 1, 60, 100), PluginEvent.NoteOn(1, 1, 60, 100)];
        Render(node, 0);
        Assert.True(node.NotesHeld);
        Assert.False(node.EventOutput.HasHeldNotes(Stopwatch.GetTimestamp() + Stopwatch.Frequency));
        processor.Next = [PluginEvent.NoteOff(0, 1, 60)];
        Render(node, Block);
        Assert.True(node.NotesHeld);
        processor.Next = [PluginEvent.ControlChange(0, 1, 123, 0)];
        Render(node, 2 * Block);
        Assert.False(node.NotesHeld);
    }

    [Fact]
    public void AChannelReset_DoesNotForgetSourceNotesNeededToReleaseADownstreamArpeggiator()
    {
        var processor = new EmittingProcessor();
        var node = new PluginNode(processor, "Source", Block);
        var listener = new Recorder();
        node.EventOutput.Add(listener);
        processor.Next = [PluginEvent.NoteOn(0, 0, 60, 100)];
        Render(node, 0);

        processor.Next = [PluginEvent.ControlChange(0, 0, 123, 0)];
        Render(node, Block);
        Assert.False(node.NotesHeld);
        listener.Events.Clear();

        processor.Fail = true;
        Render(node, 2 * Block);

        var released = Assert.Single(listener.Events);
        Assert.Equal((PluginEventKind.NoteOff, 60), (released.Event.Kind, (int)released.Event.Data1));
    }

    [Fact]
    public void OutputEvents_ReachListeners_InTheSameBlock_WithTheirOffsets()
    {
        var processor = new EmittingProcessor();
        var node = new PluginNode(processor, "Source", Block);
        var listener = new Recorder();
        node.EventOutput.Add(listener);

        processor.Next = [PluginEvent.NoteOn(17, 0, 72, 100)];
        Render(node, songFrame: 0);
        Assert.True(node.NotesHeld);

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
        Assert.False(node.NotesHeld);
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
        Assert.False(node.NotesHeld);

        Render(node, songFrame: Block);
        Assert.True(node.NotesHeld);
        var (frame, e) = Assert.Single(listener.Events);
        Assert.Equal(0, frame);
        Assert.Equal(9, e.SampleOffset);
    }

    [Fact]
    public void SwitchingTheDelayOff_HandsOnWhatIsHeld_WithTheBlockItWasPutOutIn_BeforeTheNewBlock()
    {
        var processor = new EmittingProcessor();
        var node = new PluginNode(processor, "Source", Block);
        node.EventOutput.DelayBlocks = 1;
        var listener = new Recorder();
        node.EventOutput.Add(listener);
        processor.Next = [PluginEvent.NoteOn(0, 0, 72, 100)];
        Render(node, songFrame: 0);
        processor.Next = [PluginEvent.NoteOff(9, 0, 72)];
        Render(node, songFrame: Block);
        listener.Events.Clear();

        // Switched off with the note-off held: it is handed on (with its own block's context, even across a seek), then the new block's events.
        node.EventOutput.DelayBlocks = 0;
        processor.Next = [PluginEvent.NoteOn(3, 0, 74, 100)];
        Render(node, songFrame: 40 * Block);

        Assert.Equal([(Block, PluginEventKind.NoteOff, 72), (40 * Block, PluginEventKind.NoteOn, 74)], listener.Events.Select(x => (x.Frame, x.Event.Kind, (int)x.Event.Data1)));
    }

    [Fact]
    public void AFailedBlock_ReleasesTheSustainPedal_AndEveryOverlappingNote()
    {
        var processor = new EmittingProcessor();
        var node = new PluginNode(processor, "Source", Block);
        var listener = new Recorder();
        node.EventOutput.Add(listener);
        processor.Next = [PluginEvent.ControlChange(0, 1, 64, 127), PluginEvent.NoteOn(0, 1, 60, 100), PluginEvent.NoteOn(2, 1, 60, 100)];
        Render(node, songFrame: 0);
        listener.Events.Clear();

        processor.Fail = true;
        Render(node, songFrame: Block);

        Assert.Equal([(PluginEventKind.ControlChange, 64, 0), (PluginEventKind.NoteOff, 60, 0), (PluginEventKind.NoteOff, 60, 0)], listener.Events.Select(x => (x.Event.Kind, (int)x.Event.Data1, (int)x.Event.Data2)));
    }

    [Fact]
    public void ReleasesThatDidNotFitAFailedBlock_GoOutAheadOfTheRecoveredBlock()
    {
        var processor = new EmittingProcessor();
        var node = new PluginNode(processor, "Source", Block);
        var listener = new Recorder();
        node.EventOutput.Add(listener);

        // 70 notes and a pedal sound: more releases than one block's 64 events hold.
        processor.Next = [PluginEvent.ControlChange(0, 0, 64, 127), .. Enumerable.Range(0, 60).Select(n => PluginEvent.NoteOn(0, 0, n, 100))];
        Render(node, songFrame: 0);
        processor.Next = [.. Enumerable.Range(0, 10).Select(n => PluginEvent.NoteOn(0, 1, n, 100))];
        Render(node, songFrame: Block);
        listener.Events.Clear();

        processor.Fail = true;
        Render(node, songFrame: 2 * Block);
        Assert.Equal(64, listener.Events.Count);
        listener.Events.Clear();

        // The plugin recovers: the 7 releases still owed go out first, then its own events.
        processor.Fail = false;
        processor.Next = [PluginEvent.NoteOn(0, 2, 50, 100)];
        Render(node, songFrame: 3 * Block);
        Assert.Equal(8, listener.Events.Count);
        Assert.All(listener.Events.Take(7), x => Assert.Equal(PluginEventKind.NoteOff, x.Event.Kind));
        Assert.Equal((PluginEventKind.NoteOn, 2, 50), (listener.Events[7].Event.Kind, (int)listener.Events[7].Event.Channel, (int)listener.Events[7].Event.Data1));

        // Everything sounding before the failure has been released exactly once; the new note is still sounding.
        listener.Events.Clear();
        processor.Fail = true;
        Render(node, songFrame: 4 * Block);
        var (_, last) = Assert.Single(listener.Events);
        Assert.Equal((PluginEventKind.NoteOff, 2, 50), (last.Kind, (int)last.Channel, (int)last.Data1));
    }

    [Fact]
    public void ReleasesFromAFailedGeneration_DoNotClearARecoveredSameKeyNote()
    {
        var processor = new EmittingProcessor();
        var node = new PluginNode(processor, "Source", Block);

        for (var block = 0; block < 10; block++)
        {
            processor.Next = Enumerable.Repeat(PluginEvent.NoteOn(0, 0, 60, 100), 60).ToArray();
            Render(node, block * Block);
        }

        Assert.True(node.NotesHeld);

        processor.Fail = true;
        Render(node, 10 * Block);
        Assert.False(node.NotesHeld);

        processor.Fail = false;
        processor.Next = [PluginEvent.NoteOn(0, 0, 60, 100)];
        Render(node, 11 * Block);
        Assert.True(node.NotesHeld);

        // The new note's genuine release goes out while the failed generation still has releases owed.
        processor.Next = [PluginEvent.NoteOff(0, 0, 60)];
        Render(node, 12 * Block);
        Assert.False(node.NotesHeld);
    }

    [Fact]
    public void AReleaseAfterTheFailedGenerationsLedgerDrains_EndsARecoveredSameKeyNote()
    {
        var processor = new EmittingProcessor();
        var node = new PluginNode(processor, "Source", Block);
        for (var block = 0; block < 5; block++)
        {
            processor.Next = Enumerable.Repeat(PluginEvent.NoteOn(0, 0, 60, 100), 60).ToArray();
            Render(node, block * Block);
        }

        processor.Fail = true;
        Render(node, 5 * Block);
        processor.Fail = false;

        // 300 notes were held, but the node owes at most 255 releases for one key; let them all go out.
        for (var block = 6; block < 12; block++)
        {
            Render(node, block * Block);
        }

        processor.Next = [PluginEvent.NoteOn(0, 0, 60, 100)];
        Render(node, 12 * Block);
        Assert.True(node.NotesHeld);
        processor.Next = [PluginEvent.NoteOff(0, 0, 60)];
        Render(node, 13 * Block);
        Assert.False(node.NotesHeld);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(123)]
    public void AChannelReset_DoesNotForgetNotesTheSourceMustRelease(byte reset)
    {
        var processor = new EmittingProcessor();
        var node = new PluginNode(processor, "Source", Block);
        var listener = new Recorder();
        node.EventOutput.Add(listener);
        for (var block = 0; block < 3; block++)
        {
            processor.Next = Enumerable.Repeat(PluginEvent.NoteOn(0, 0, 60, 100), 60).ToArray();
            Render(node, block * Block);
        }

        processor.Next = [PluginEvent.ControlChange(0, 0, reset, 0)];
        Render(node, 3 * Block);
        Assert.False(node.NotesHeld);
        listener.Events.Clear();

        processor.Fail = true;
        for (var block = 4; block < 8; block++)
        {
            Render(node, block * Block);
        }

        Assert.Equal(180, listener.Events.Count(e => e.Event.Kind == PluginEventKind.NoteOff && e.Event.Data1 == 60));
    }

    [Theory]
    [InlineData(120)]
    [InlineData(123)]
    public void AChannelNoteReset_DoesNotForgetSustainBeforeSourceFailure(byte reset)
    {
        var processor = new EmittingProcessor();
        var node = new PluginNode(processor, "Source", Block);
        var listener = new Recorder();
        node.EventOutput.Add(listener);
        processor.Next =
        [
            PluginEvent.ControlChange(0, 0, 64, 127),
            PluginEvent.ControlChange(0, 0, reset, 0),
        ];
        Render(node, 0);
        listener.Events.Clear();

        processor.Fail = true;
        Render(node, Block);

        var (_, releasedPedal) = Assert.Single(listener.Events);
        Assert.Equal((PluginEventKind.ControlChange, 64, 0),
            (releasedPedal.Kind, (int)releasedPedal.Data1, (int)releasedPedal.Data2));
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
