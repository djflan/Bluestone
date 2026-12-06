using System.Diagnostics;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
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
    public void RetiredRelease_DoesNotClearANoteFromTheRecoveredSource()
    {
        var chain = new LiveChain([], junctions: [new(Output, 0)]);
        var output = new LiveEventBuffer();
        chain.Process(new LiveBlock(0, 1), [LiveEvent.NoteOn(0, 0, 60, 100)], output);

        chain.Process(new LiveBlock(1, 2), [LiveEvent.NoteOff(1, 0, 60) with { IsRetiredRelease = true }], output);

        Assert.True(chain.Notes.HasHeldNotes(Output));
        chain.Process(new LiveBlock(2, 3), [LiveEvent.NoteOff(2, 0, 60)], output);
        Assert.False(chain.Notes.HasHeldNotes(Output));
    }

    [Fact]
    public void PluginProvenance_DoesNotLetSaturatedRetiredDebtConsumeARecoveredRelease()
    {
        var provenance = new LiveNoteProvenance();
        provenance.ObserveInput([Versioned(LiveEvent.NoteOn(0, 0, 60, 100), 0)]);
        for (var index = 0; index < 600; index++)
        {
            provenance.Annotate(LiveEvent.NoteOn(0, 0, 60, 100));
        }

        provenance.ObserveInput([Versioned(LiveEvent.NoteOn(1, 0, 60, 100), 1)]);
        for (var index = 0; index < 255; index++)
        {
            provenance.Annotate(LiveEvent.NoteOff(1, 0, 60) with { IsRetiredRelease = true });
        }

        provenance.Annotate(LiveEvent.NoteOn(1, 0, 60, 100));
        provenance.ObserveInput([Versioned(LiveEvent.NoteOff(2, 0, 60), 1)]);

        var release = provenance.Annotate(LiveEvent.NoteOff(2, 0, 60));

        Assert.False(release.IsRetiredRelease);

        static LiveEvent Versioned(LiveEvent e, long version) => e with { SourceVersion = version, HasSourceVersion = true };
    }

    [Fact]
    public void PluginProvenance_RecognizesVelocityZeroNoteOnAsRetiredRelease()
    {
        var provenance = new LiveNoteProvenance();
        provenance.ObserveInput([Versioned(LiveEvent.NoteOn(0, 0, 60, 100), 0)]);
        provenance.Annotate(LiveEvent.NoteOn(0, 0, 60, 100));
        provenance.ObserveInput([Versioned(LiveEvent.NoteOn(1, 0, 60, 100), 1)]);

        var release = provenance.Annotate(new LiveEvent(1, LiveEventKind.NoteOn, 0, 60, 0));

        Assert.True(release.IsRetiredRelease);

        static LiveEvent Versioned(LiveEvent e, long version) => e with { SourceVersion = version, HasSourceVersion = true };
    }

    [Fact]
    public void PluginProvenance_PreservesExplicitRetiredInputRelease()
    {
        var provenance = new LiveNoteProvenance();
        provenance.ObserveInput([Versioned(LiveEvent.NoteOn(0, 0, 60, 100), 0)]);
        provenance.Annotate(LiveEvent.NoteOn(0, 0, 60, 100));
        provenance.ObserveInput([Versioned(LiveEvent.NoteOn(1, 0, 60, 100), 1)]);
        provenance.Annotate(LiveEvent.NoteOn(1, 0, 60, 100));
        provenance.ObserveInput([Versioned(LiveEvent.NoteOff(2, 0, 60) with { IsRetiredRelease = true }, 1)]);

        var release = provenance.Annotate(LiveEvent.NoteOff(2, 0, 60));

        Assert.True(release.IsRetiredRelease);

        static LiveEvent Versioned(LiveEvent e, long version) => e with { SourceVersion = version, HasSourceVersion = true };
    }

    [Fact]
    public void PluginProvenance_NewNoteInSameInputBlockClearsRetiredReleaseMarker()
    {
        var provenance = new LiveNoteProvenance();
        provenance.ObserveInput([Versioned(LiveEvent.NoteOn(0, 0, 60, 100), 0)]);
        provenance.Annotate(LiveEvent.NoteOn(0, 0, 60, 100));
        provenance.ObserveInput([
            Versioned(LiveEvent.NoteOff(1, 0, 60) with { IsRetiredRelease = true }, 0),
            Versioned(LiveEvent.NoteOn(1, 0, 60, 100), 1),
        ]);
        provenance.Annotate(LiveEvent.NoteOn(1, 0, 60, 100));

        var release = provenance.Annotate(LiveEvent.NoteOff(1, 0, 60));

        Assert.False(release.IsRetiredRelease);

        static LiveEvent Versioned(LiveEvent e, long version) => e with { SourceVersion = version, HasSourceVersion = true };
    }

    [Fact]
    public void RetiredReleaseForAnUnseenNote_StillEndsARecoveredSameKeyArpeggiatorInput()
    {
        var arpeggiator = new LiveArpeggiatorProcessor(new Ppqn(480));
        var output = new LiveEventBuffer();

        arpeggiator.Process(new LiveBlock(0, 1), [
            LiveEvent.NoteOn(0, 0, 60, 100) with { SourceVersion = 1, HasSourceVersion = true },
            LiveEvent.NoteOff(0, 0, 60) with { SourceVersion = 1, HasSourceVersion = true, IsRetiredRelease = true },
        ], output);

        Assert.Empty(output.Events.ToArray());
        Assert.Equal(0, arpeggiator.Sounding);
        arpeggiator.Process(new LiveBlock(1, 121), [], output);
        Assert.Empty(output.Events.ToArray());
    }

    [Fact]
    public void OlderQueuedEvents_AreDeliveredButCannotRepopulateRecoveredTelemetry()
    {
        var chain = new LiveChain([], junctions: [new(Output, 0)]);
        var output = new LiveEventBuffer();
        chain.Process(new LiveBlock(0, 1), [
            LiveEvent.NoteOn(0, 0, 60, 100) with { SourceVersion = 0, HasSourceVersion = true },
        ], output);
        Assert.True(chain.Notes.HasHeldNotes(Output));

        chain.ClearObservationsUnlessSourceVersion(1);
        output.Clear();
        LiveEvent[] recovered = [
            LiveEvent.NoteOn(1, 0, 60, 100) with { SourceVersion = 0, HasSourceVersion = true },
            LiveEvent.NoteOff(1, 0, 60) with { SourceVersion = 1, HasSourceVersion = true, IsRetiredRelease = true },
            LiveEvent.NoteOn(1, 0, 60, 100) with { SourceVersion = 1, HasSourceVersion = true },
        ];
        chain.Process(new LiveBlock(1, 2), recovered, output);

        Assert.Equal(recovered, output.Events.ToArray());
        Assert.True(chain.Notes.HasHeldNotes(Output));

        output.Clear();
        chain.Process(new LiveBlock(2, 3), [
            LiveEvent.NoteOff(2, 0, 60) with { SourceVersion = 1, HasSourceVersion = true },
        ], output);
        Assert.False(chain.Notes.HasHeldNotes(Output));
    }

    [Fact]
    public void ControllerFromANewerSourceVersion_DoesNotClearAnUnversionedPluginOutputNote()
    {
        var chain = new LiveChain([], junctions: [new(Output, 0)]);
        var output = new LiveEventBuffer();
        chain.Process(new LiveBlock(0, 1), [LiveEvent.NoteOn(0, 0, 60, 100)], output);

        chain.Process(new LiveBlock(1, 2), [
            new LiveEvent(1, LiveEventKind.ControlChange, 0, 1, 64) with { SourceVersion = 1, HasSourceVersion = true },
        ], output);

        Assert.True(chain.Notes.HasHeldNotes(Output));
    }

    [Fact]
    public void ResetBeforeProcessing_AllowsOpaquePluginOutputToRepopulateItsJunction()
    {
        var chain = new LiveChain(
            [(new MetadataDroppingStage(), EventClass.Notes)],
            junctions: [new(Input, 0), new(Output, 1)]);
        var output = new LiveEventBuffer();
        chain.Process(new LiveBlock(0, 1), [
            LiveEvent.NoteOn(0, 0, 60, 100) with { SourceVersion = 0, HasSourceVersion = true },
        ], output);
        Assert.True(chain.Notes.HasHeldNotes(Output));

        chain.ClearObservationsUnlessSourceVersion(1);
        chain.Process(new LiveBlock(1, 2), [
            LiveEvent.NoteOn(1, 0, 60, 100) with { SourceVersion = 0, HasSourceVersion = true },
            LiveEvent.NoteOff(1, 0, 60) with { SourceVersion = 1, HasSourceVersion = true, IsRetiredRelease = true },
            LiveEvent.NoteOn(1, 0, 60, 100) with { SourceVersion = 1, HasSourceVersion = true },
        ], output);
        Assert.True(chain.Notes.HasHeldNotes(Output));

        chain.Process(new LiveBlock(2, 3), [
            LiveEvent.NoteOff(2, 0, 60) with { SourceVersion = 1, HasSourceVersion = true },
        ], output);
        Assert.False(chain.Notes.HasHeldNotes(Output));
    }

    [Fact]
    public void ArpeggiatorGeneratedNotesKeepTheirSourceVersionAcrossRecovery()
    {
        var chain = new LiveChain(
            [(new LiveArpeggiatorProcessor(new Ppqn(480)), EventClass.Notes)],
            junctions: [new(Input, 0), new(Output, 1)]);
        var output = new LiveEventBuffer();

        chain.Process(new LiveBlock(0, 1), [
            LiveEvent.NoteOn(0, 0, 60, 100) with { SourceVersion = 0, HasSourceVersion = true },
        ], output);
        Assert.True(chain.Notes.HasHeldNotes(Output));

        output.Clear();
        chain.ClearObservationsUnlessSourceVersion(1);
        chain.Process(new LiveBlock(1, 2), [
            LiveEvent.NoteOff(1, 0, 60) with { SourceVersion = 1, HasSourceVersion = true, IsRetiredRelease = true },
            LiveEvent.NoteOn(1, 0, 60, 100) with { SourceVersion = 1, HasSourceVersion = true },
        ], output);
        Assert.False(chain.Notes.HasHeldNotes(Output));

        output.Clear();
        chain.Process(new LiveBlock(2, 121), [], output);
        Assert.Contains(output.Events.ToArray(), e => e.IsNoteOn && e.HasSourceVersion && e.SourceVersion == 1);
        Assert.True(chain.Notes.HasHeldNotes(Output));

        output.Clear();
        chain.Process(new LiveBlock(121, 122), [
            LiveEvent.NoteOff(121, 0, 60) with { SourceVersion = 1, HasSourceVersion = true },
        ], output);
        chain.Process(new LiveBlock(122, 181), [], output);
        Assert.Contains(output.Events.ToArray(), e => e.IsNoteOff && e.HasSourceVersion && e.SourceVersion == 1);
        Assert.False(chain.Notes.HasHeldNotes(Output));
    }

    [Fact]
    public void ArpeggiatorDuplicatePitch_UsesNewestVersionForTelemetryAndKeepsFirstChannel()
    {
        var chain = new LiveChain(
            [(new LiveArpeggiatorProcessor(new Ppqn(480)), EventClass.Notes)],
            junctions: [new(Input, 0), new(Output, 1)]);
        var output = new LiveEventBuffer();

        chain.Process(new LiveBlock(0, 1), [
            LiveEvent.NoteOn(0, 0, 60, 100) with { SourceVersion = 0, HasSourceVersion = true },
        ], output);
        chain.ClearObservationsUnlessSourceVersion(1);

        output.Clear();
        chain.Process(new LiveBlock(1, 2), [
            LiveEvent.NoteOn(1, 1, 60, 110) with { SourceVersion = 1, HasSourceVersion = true },
        ], output);
        chain.Process(new LiveBlock(2, 121), [], output);

        Assert.Contains(output.Events.ToArray(), e =>
            e.IsNoteOn && e.Channel == 0 && e.Data1 == 60 && e.HasSourceVersion && e.SourceVersion == 1);
        Assert.True(chain.Notes.HasHeldNotes(Output));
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
    public void FailedStage_ClearsOnlyItsOutputAndDownstreamCounters_ThenObservesFreshEvents()
    {
        var stage = new FailingStage();
        var downstream = new GateAfterFailure();
        var afterFailure = Guid.NewGuid();
        var afterDownstream = Guid.NewGuid();
        var chain = new LiveChain(
            [(stage, EventClass.Notes), (downstream, EventClass.Notes)],
            capacity: 1024,
            junctions: [new(Input, 0), new(afterFailure, 1), new(afterDownstream, 2)]);
        var output = new LiveEventBuffer(1024);
        var block = new LiveBlock(0, 1);
        LiveEvent[] held = [.. Enumerable.Repeat(LiveEvent.NoteOn(0, 0, 60, 100), 600)];

        chain.Process(block, held, output);
        Assert.True(chain.Notes.HasHeldNotes(Input));
        Assert.True(chain.Notes.HasHeldNotes(afterFailure));
        Assert.True(chain.Notes.HasHeldNotes(afterDownstream));

        stage.FailNext = true;
        output.Clear();
        chain.Process(new LiveBlock(1, 2), [], output);
        Assert.True(chain.Notes.HasHeldNotes(Input));
        Assert.False(chain.Notes.HasHeldNotes(afterFailure));
        Assert.True(chain.Notes.HasHeldNotes(afterDownstream));
        Assert.Equal(255, output.Events.ToArray().Count(e => e.IsNoteOff && e.Data1 == 60));
        Assert.Contains(output.Events.ToArray(), e => e.IsNoteOn && e.Data1 == 72);

        output.Clear();
        chain.Process(new LiveBlock(2, 3), [LiveEvent.NoteOn(2, 0, 62, 100)], output);
        Assert.True(chain.Notes.HasHeldNotes(afterFailure));
        Assert.True(chain.Notes.HasHeldNotes(afterDownstream));

        output.Clear();
        chain.Process(new LiveBlock(3, 4), [LiveEvent.NoteOff(3, 0, 62)], output);
        Assert.False(chain.Notes.HasHeldNotes(afterFailure));
        Assert.False(chain.Notes.HasHeldNotes(afterDownstream));
        Assert.True(chain.Notes.HasHeldNotes(Input));
    }

    [Fact]
    public void AFailedStageThatDoesNotHandleNotes_LeavesTheNotesPassingAroundItLit()
    {
        var stage = new FailingStage();
        var after = Guid.NewGuid();
        var chain = new LiveChain(
            [(stage, EventClass.Controllers)],
            capacity: 64,
            junctions: [new(Input, 0), new(after, 1)]);
        var output = new LiveEventBuffer(64);

        chain.Process(new LiveBlock(0, 1), [LiveEvent.NoteOn(0, 0, 60, 100)], output);
        Assert.True(chain.Notes.HasHeldNotes(after));

        stage.FailNext = true;
        output.Clear();
        chain.Process(new LiveBlock(1, 2), [], output);
        Assert.True(chain.Notes.HasHeldNotes(after));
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

    private sealed class FailingStage : ILiveProcessor, ILiveTelemetryReset
    {
        private int _held;
        private bool _reset;

        public bool FailNext { get; set; }

        public void SetParameter(ParameterId parameter, ControlValue value)
        {
        }

        public void Process(in LiveBlock block, ReadOnlySpan<LiveEvent> input, LiveEventBuffer output)
        {
            if (FailNext)
            {
                var releases = Math.Min(255, _held);
                for (var i = 0; i < releases; i++)
                {
                    output.Add(LiveEvent.NoteOff(block.StartTick, 0, 60));
                }

                _held = 0;
                _reset = true;
                FailNext = false;
                return;
            }

            foreach (var e in input)
            {
                output.Add(e);
                if (e.IsNoteOn)
                {
                    _held++;
                }
                else if (e.IsNoteOff && _held > 0)
                {
                    _held--;
                }
            }
        }

        public void Release(in LiveBlock block, LiveEventBuffer output)
        {
        }

        public bool TakeTelemetryReset()
        {
            var reset = _reset;
            _reset = false;
            return reset;
        }
    }

    private sealed class GateAfterFailure : ILiveProcessor
    {
        private bool _generated;

        public void SetParameter(ParameterId parameter, ControlValue value)
        {
        }

        public void Process(in LiveBlock block, ReadOnlySpan<LiveEvent> input, LiveEventBuffer output)
        {
            foreach (var e in input)
            {
                output.Add(e);
                if (e.IsNoteOff && !_generated)
                {
                    output.Add(LiveEvent.NoteOn(e.Tick, 0, 72, 100));
                    _generated = true;
                }
                else if (e.IsNoteOff && _generated && e.Data1 == 62)
                {
                    output.Add(LiveEvent.NoteOff(e.Tick, 0, 72));
                    _generated = false;
                }
            }
        }

        public void Release(in LiveBlock block, LiveEventBuffer output)
        {
        }
    }

    private sealed class MetadataDroppingStage : ILiveProcessor
    {
        public void SetParameter(ParameterId parameter, ControlValue value)
        {
        }

        public void Process(in LiveBlock block, ReadOnlySpan<LiveEvent> input, LiveEventBuffer output)
        {
            foreach (var e in input)
            {
                output.Add(e with { SourceVersion = 0, HasSourceVersion = false, IsRetiredRelease = false });
            }
        }

        public void Release(in LiveBlock block, LiveEventBuffer output)
        {
        }
    }
}
