using System.Diagnostics;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Signal.Live;

namespace Bluestone.Tests.Unit.Signal;

public sealed class LiveNoteTelemetryTests
{
    private static readonly Guid Input = Guid.NewGuid();
    private static readonly Guid Output = Guid.NewGuid();

    [Fact]
    public void ReplacingInputWithSilence_DoesNotCopyHeldKeysDownstream()
    {
        var chain = new LiveChain([(LiveSilentProcessor.Instance, EventClass.Notes)], junctions: [new(Input, 0), new(Output, 1)]);
        var output = new LiveEventBuffer();
        chain.Process(new LiveBlock(0, 1), [LiveEvent.NoteOn(0, 0, 60, 100)], output);
        Assert.True(chain.Notes.HasHeldNotes(Input));
        Assert.False(chain.Notes.HasHeldNotes(Output));
        Assert.False(chain.Notes.IsCurrent(Stopwatch.GetTimestamp() + Stopwatch.Frequency));
        Assert.True(chain.Notes.Any);
        chain.Release(new LiveBlock(1, 2), output);
        Assert.False(chain.Notes.HasHeldNotes(Input));
    }

    [Fact]
    public void OverlappingNotes_NeedEveryOff_AndResetClearsTheChannel()
    {
        var chain = new LiveChain([], junctions: [new(Output, 0)]);
        var output = new LiveEventBuffer();
        chain.Process(new LiveBlock(0, 1), [LiveEvent.NoteOn(0, 0, 60, 100), LiveEvent.NoteOn(0, 0, 60, 100)], output);
        chain.Process(new LiveBlock(1, 2), [LiveEvent.NoteOff(1, 0, 60)], output);
        Assert.True(chain.Notes.HasHeldNotes(Output));
        chain.Process(new LiveBlock(2, 3), [LiveEvent.NoteOff(2, 0, 60)], output);
        Assert.False(chain.Notes.HasHeldNotes(Output));
        chain.Process(new LiveBlock(3, 4), [LiveEvent.NoteOn(3, 0, 60, 100)], output);
        chain.Process(new LiveBlock(4, 5), [new LiveEvent(4, LiveEventKind.ControlChange, 0, 123, 0)], output);
        Assert.False(chain.Notes.HasHeldNotes(Output));
    }

    [Fact]
    public void RefreshingObservationPoints_PreservesHeldNotesForExistingAndNewJunctions()
    {
        var chain = new LiveChain([(LiveSilentProcessor.Instance, EventClass.None)], junctions: [new(Input, 0)]);
        var output = new LiveEventBuffer();
        chain.Process(new LiveBlock(0, 1), [LiveEvent.NoteOn(0, 0, 60, 100)], output);

        chain.Notes.SetJunctions([new(Input, 0), new(Output, 1)]);

        Assert.True(chain.Notes.HasHeldNotes(Input));
        Assert.True(chain.Notes.HasHeldNotes(Output));
        chain.Process(new LiveBlock(1, 2), [LiveEvent.NoteOff(1, 0, 60)], output);
        Assert.False(chain.Notes.HasHeldNotes(Input));
        Assert.False(chain.Notes.HasHeldNotes(Output));
    }

    [Fact]
    public void Arpeggiator_GateEndsOutput_WhileItsSourceNoteRemainsHeld()
    {
        var chain = new LiveChain([(new LiveArpeggiatorProcessor(new Ppqn(480)), EventClass.Notes)], junctions: [new(Input, 0), new(Output, 1)]);
        var output = new LiveEventBuffer();
        chain.Process(new LiveBlock(0, 30), [LiveEvent.NoteOn(0, 0, 60, 100)], output);
        Assert.True(chain.Notes.HasHeldNotes(Input));
        Assert.True(chain.Notes.HasHeldNotes(Output));
        output.Clear();
        chain.Process(new LiveBlock(30, 100), [], output);
        Assert.True(chain.Notes.HasHeldNotes(Input));
        Assert.False(chain.Notes.HasHeldNotes(Output));
        chain.Release(new LiveBlock(100, 101), output);
        Assert.False(chain.Notes.HasHeldNotes(Input));
        Assert.False(chain.Notes.HasHeldNotes(Output));
    }

    [Fact]
    public void ObservingAndReleasingJunctions_InSteadyState_AllocatesNothing()
    {
        var chain = new LiveChain([], junctions: [new(Input, 0), new(Output, 0)]);
        var output = new LiveEventBuffer();
        LiveEvent[] input = [LiveEvent.NoteOn(0, 0, 60, 100)];
        void Step()
        {
            output.Clear();
            chain.Process(new LiveBlock(0, 1), input, output);
            chain.Release(new LiveBlock(1, 2), output);
        }

        Assert.Equal(0, Allocations.InSteadyState(Step, 100));
    }
}
