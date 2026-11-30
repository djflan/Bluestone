using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Signal;
using Bluestone.Signal.Live;
using static Bluestone.Tests.Unit.Signal.SignalFixture;

namespace Bluestone.Tests.Unit.Signal;

/// <summary>The Note Source (ADR 0037): events from anywhere in the project, brought into a chain at its place.</summary>
public sealed class SourceDeviceTests
{
    private static DeviceInstance NoteSourceDevice(bool replace = false) =>
        DeviceInstance.Create(BuiltInDevices.NoteSource.ToReference()).WithParameter(BuiltInDevices.ReceiverReplace, replace ? ControlValue.Max : ControlValue.Min);

    private static SignalNode Inlet(DeviceInstance receiver) => SignalNode.DeviceInput(receiver.Id, DeviceInputPort.Receive);

    [Theory]
    [InlineData(false, new[] { 48, 60 })]
    [InlineData(true, new[] { 48 })]
    public void ANoteSource_MixesOrReplaces_TheChainsNotes_WithAnotherTracks(bool replace, int[] heard)
    {
        // Lead's chain receives Bass's notes; whatever follows the receiver (here, hardware) gets the result.
        var lead = TrackOf("Lead", Note(0, 60));
        var bass = TrackOf("Bass", Note(0, 48));
        var receiver = NoteSourceDevice(replace);
        var project = NewProject()
            .With(bass)
            .With(lead, receiver)
            .WithInstrument(out var mu2000)
            .Connect(SignalNode.Track(bass.Id), Inlet(receiver))
            .Connect(out var output, SignalNode.Track(lead.Id), SignalNode.ExternalPart(mu2000.Id));

        var result = project.Evaluate();

        Assert.Equal(heard, result.PartFor(output).Events.Notes().Select(n => (int)n.Note.Value).Order());
        Assert.DoesNotContain(result.Diagnostics, d => d.Code is SignalDiagnosticCode.InvalidConnection or SignalDiagnosticCode.Feedback);
    }

    [Fact]
    public void ANoteSource_CanTakeAnEarlierPointOfItsOwnChain_AndApplyTheConnectionsMapping()
    {
        // The dry note from the chain's input comes back in after the transposer, forced to channel 2.
        var keys = TrackOf("Keys", Note(0, 60));
        var transpose = BuiltInDevices.CreateTranspose(12);
        var receiver = NoteSourceDevice();
        var project = NewProject().With(keys, transpose, receiver).WithInstrument(out var mu2000);
        var chain = project.ChainOf(keys.Id)!;
        project = project
            .Connect(SignalNode.ChainInput(chain.Id), Inlet(receiver), ChannelMapping.ForceTo(MidiChannel.FromNumber(2)))
            .Connect(out var output, SignalNode.Track(keys.Id), SignalNode.ExternalPart(mu2000.Id));

        var notes = project.Evaluate().PartFor(output).Events.Notes().OrderBy(n => n.Note.Value).ToList();

        Assert.Equal([(60, 2), (72, 1)], notes.Select(n => ((int)n.Note.Value, n.Channel.Number)));
    }

    [Fact]
    public void ABypassedReceiver_BringsNothingIn()
    {
        var lead = TrackOf("Lead", Note(0, 60));
        var bass = TrackOf("Bass", Note(0, 48));
        var receiver = NoteSourceDevice(replace: true) with { IsBypassed = true };
        var project = NewProject().With(bass).With(lead, receiver).WithInstrument(out var mu2000)
            .Connect(SignalNode.Track(bass.Id), Inlet(receiver))
            .Connect(out var output, SignalNode.Track(lead.Id), SignalNode.ExternalPart(mu2000.Id));

        Assert.Equal([60], project.Evaluate().PartFor(output).Events.Notes().Select(n => (int)n.Note.Value));
    }

    [Fact]
    public void AfterAReceiver_EventsAndAudioMayBePresent_EvenOnAnEmptyChain()
    {
        var bus = TrackOf("Bus").WithRole(TrackRole.Effect);
        var audio = DeviceInstance.Create(BuiltInDevices.AudioSource.ToReference());
        var receiver = NoteSourceDevice(replace: true);
        var project = NewProject().With(bus, receiver, audio);

        var presence = SignalFlow.PresenceOf(project, SignalNode.Device(audio.Id), Catalog.Lookup);

        Assert.True(presence.Carries(SignalKind.Audio));
        Assert.NotEqual(EventClass.None, presence.Events & EventClass.Notes);
    }

    [Fact]
    public void TheLiveReceiver_StopsTheTracksOwnNotesInReplace_ButNeverLeavesOneHanging()
    {
        var processor = new LiveNoteSourceProcessor();
        var output = new LiveEventBuffer(16);
        var block = new LiveBlock(0, 0);
        processor.Process(block, [LiveEvent.NoteOn(0, 0, 60, 100)], output);
        processor.SetParameter(BuiltInDevices.ReceiverReplace, ControlValue.Max);
        processor.Process(block, [LiveEvent.NoteOn(0, 0, 62, 100), LiveEvent.NoteOff(0, 0, 60)], output);

        Assert.Equal([(true, 60), (false, 60)], output.Events.ToArray().Select(e => (e.IsNoteOn, e.NoteSlot & 127)));
    }

    [Fact]
    public void TheLiveReceiver_LetsThePedalUpThrough_ForAPedalDownItPassed_EvenInReplace()
    {
        static LiveEvent Pedal(int controller, int value, int channel = 0) => new(0, LiveEventKind.ControlChange, (byte)channel, (byte)controller, (byte)value);
        var processor = new LiveNoteSourceProcessor();
        var output = new LiveEventBuffer(16);
        var block = new LiveBlock(0, 0);

        // Sustain down passes; with Replace on, a new pedal-down stops but the release of the first gets through.
        processor.Process(block, [Pedal(64, 127)], output);
        processor.SetParameter(BuiltInDevices.ReceiverReplace, ControlValue.Max);
        processor.Process(block, [Pedal(64, 0), Pedal(64, 127), Pedal(64, 0)], output);
        Assert.Equal([(64, 127), (64, 0)], output.Events.ToArray().Select(e => ((int)e.Data1, (int)e.Data2)));

        // A pedal still down when the route goes away is released with the notes.
        output.Clear();
        processor.SetParameter(BuiltInDevices.ReceiverReplace, ControlValue.Min);
        processor.Process(block, [Pedal(66, 127, channel: 3)], output);
        output.Clear();
        processor.Release(block, output);
        Assert.Equal([(3, 66, 0)], output.Events.ToArray().Select(e => ((int)e.Channel, (int)e.Data1, (int)e.Data2)));
    }

    [Fact]
    public void ThePlaybackReceiver_LetsThePedalUpThrough_ForAPedalDownItPassed_WhenAutomationTurnsReplaceOn()
    {
        static SignalEvent Pedal(int tick, int value) => new(new ControllerEvent(new Tick(tick), MidiChannel.FromIndex(0), new ControllerNumber(64), ControlValue.FromSevenBit(value)), 0, tick);
        var processor = new Bluestone.Signal.BuiltIn.NoteSourceProcessor();
        var output = new SignalBuffer();
        processor.Process(new SignalBlock(Tick.Zero, new Tick(10)), [Pedal(0, 127)], output);
        processor.SetParameter(BuiltInDevices.ReceiverReplace, ControlValue.Max);
        processor.Process(new SignalBlock(new Tick(10), new Tick(40)), [Pedal(10, 0), Pedal(20, 127), Pedal(30, 0)], output);

        Assert.Equal([127, 0], output.Events.ToArray().Select(e => ((ControllerEvent)e.Event).Value.ToSevenBit()));
    }

    [Fact]
    public void ResetAllControllers_GetsThroughReplace_ForAChannelWithAPedalItLetDown()
    {
        var live = new LiveNoteSourceProcessor();
        var liveOut = new LiveEventBuffer(16);
        var block = new LiveBlock(0, 0);
        live.Process(block, [new LiveEvent(0, LiveEventKind.ControlChange, 0, 64, 127)], liveOut);
        live.SetParameter(BuiltInDevices.ReceiverReplace, ControlValue.Max);
        live.Process(block, [new LiveEvent(0, LiveEventKind.ControlChange, 0, 121, 0), new LiveEvent(0, LiveEventKind.ControlChange, 1, 121, 0)], liveOut);
        Assert.Equal([(0, 64), (0, 121)], liveOut.Events.ToArray().Select(e => ((int)e.Channel, (int)e.Data1)));
        liveOut.Clear();
        live.Release(block, liveOut);
        Assert.Equal(0, liveOut.Count);

        static SignalEvent Controller(int tick, int controller, int value) => new(new ControllerEvent(new Tick(tick), MidiChannel.FromIndex(0), new ControllerNumber(controller), ControlValue.FromSevenBit(value)), 0, tick);
        var playback = new Bluestone.Signal.BuiltIn.NoteSourceProcessor();
        var output = new SignalBuffer();
        playback.Process(new SignalBlock(Tick.Zero, new Tick(10)), [Controller(0, 66, 127)], output);
        playback.SetParameter(BuiltInDevices.ReceiverReplace, ControlValue.Max);
        playback.Process(new SignalBlock(new Tick(10), new Tick(40)), [Controller(10, 121, 0), Controller(20, 66, 0)], output);
        Assert.Equal([66, 121], output.Events.ToArray().Select(e => (int)((ControllerEvent)e.Event).Controller.Value));
    }

    [Fact]
    public void AChannelWideRelease_GetsThroughReplace_ForAChannelWithNotesOrAPedalItLetThrough()
    {
        var live = new LiveNoteSourceProcessor();
        var liveOut = new LiveEventBuffer(16);
        var block = new LiveBlock(0, 0);
        live.Process(block, [LiveEvent.NoteOn(0, 0, 60, 100)], liveOut);
        live.SetParameter(BuiltInDevices.ReceiverReplace, ControlValue.Max);
        live.Process(block, [new LiveEvent(0, LiveEventKind.ControlChange, 0, 123, 0), new LiveEvent(0, LiveEventKind.ControlChange, 1, 123, 0)], liveOut);
        Assert.Equal([(0, 0x90 >> 4), (0, 0xB0 >> 4)], liveOut.Events.ToArray().Select(e => ((int)e.Channel, e.Status >> 4)));
        liveOut.Clear();
        live.Release(block, liveOut);
        Assert.Equal(0, liveOut.Count);

        static SignalEvent Controller(int tick, int controller, int value) => new(new ControllerEvent(new Tick(tick), MidiChannel.FromIndex(0), new ControllerNumber(controller), ControlValue.FromSevenBit(value)), 0, tick);
        var playback = new Bluestone.Signal.BuiltIn.NoteSourceProcessor();
        var output = new SignalBuffer();
        playback.Process(new SignalBlock(Tick.Zero, new Tick(10)), [Controller(0, 64, 127)], output);
        playback.SetParameter(BuiltInDevices.ReceiverReplace, ControlValue.Max);
        playback.Process(new SignalBlock(new Tick(10), new Tick(40)), [Controller(10, 120, 0), Controller(20, 64, 0)], output);
        Assert.Equal([64, 120, 64], output.Events.ToArray().Select(e => (int)((ControllerEvent)e.Event).Controller.Value));
    }

    [Fact]
    public void ReceivedEventsFromSeveralConnections_AreMergedInOrder_WithTheDevicesOwnFirstOnEqualKeys()
    {
        static SignalEvent At(int tick, int origin) => new(new ControllerEvent(new Tick(tick), MidiChannel.FromIndex(0), new ControllerNumber(1), ControlValue.Min), origin, tick);
        SignalEvent[] runs = [At(0, 1), At(20, 1), At(40, 1), At(10, 2), At(30, 2), At(5, 3)];
        var output = new SignalBuffer();

        SignalOrder.MergeRuns(runs, output, new SignalBuffer());

        Assert.Equal([0, 5, 10, 20, 30, 40], output.Events.ToArray().Select(e => (int)e.Event.Position.Value));
        Assert.True(SignalOrder.IsOrdered(output.Events));
    }

    [Fact]
    public void TheLiveReceiver_KeepsANotesRelease_WhenARepeatOfItIsBlocked()
    {
        var processor = new LiveNoteSourceProcessor();
        var output = new LiveEventBuffer(16);
        var block = new LiveBlock(0, 0);
        processor.Process(block, [LiveEvent.NoteOn(0, 0, 60, 100)], output);
        processor.SetParameter(BuiltInDevices.ReceiverReplace, ControlValue.Max);
        processor.Process(block, [LiveEvent.NoteOn(0, 0, 60, 90), LiveEvent.NoteOff(0, 0, 60)], output);

        Assert.Equal([(true, 60), (false, 60)], output.Events.ToArray().Select(e => (e.IsNoteOn, e.NoteSlot & 127)));
    }

    [Fact]
    public void AConnectionsMapping_IsAppliedOnce_ToWhatAReceiverTakesFromAnotherTrack()
    {
        // 1 → 2 and 2 → 3: a channel-1 note arrives on channel 2, not remapped again to 3.
        var lead = TrackOf("Lead", Note(0, 60));
        var bass = TrackOf("Bass", Note(0, 48));
        var receiver = NoteSourceDevice(replace: true);
        var mapping = new ChannelMapping { Remap = [new ChannelRemap(MidiChannel.FromNumber(1), MidiChannel.FromNumber(2)), new ChannelRemap(MidiChannel.FromNumber(2), MidiChannel.FromNumber(3))] };
        var project = NewProject()
            .With(bass)
            .With(lead, receiver)
            .WithInstrument(out var mu2000)
            .Connect(SignalNode.Track(bass.Id), Inlet(receiver), mapping)
            .Connect(out var output, SignalNode.Track(lead.Id), SignalNode.ExternalPart(mu2000.Id));

        var note = Assert.Single(project.Evaluate().PartFor(output).Events.Notes());

        Assert.Equal((48, 2), ((int)note.Note.Value, note.Channel.Number));
    }
}
