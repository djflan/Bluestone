using Bluestone.Audio.Plugins;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Routing;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Signal.Live;

namespace Bluestone.Tests.Unit.Signal;

/// <summary>
/// ADR 0056: the pieces a live route from a run-time source relies on to never leave a note hanging. Note-ons are
/// dropped before note-offs, a lost note-off asks for a release, a retired binding's events never play, the note
/// ledger counts overlapping notes and pedals, and channel mappings act as the connection says.
/// </summary>
public sealed class LiveRouteSafetyTests
{
    [Fact]
    public void ANearlyFullRing_DropsNoteOns_AndStillTakesNoteOffs()
    {
        var ring = new LiveEventRing(8);
        for (var i = 0; i < 7; i++)
        {
            Assert.True(ring.TryWrite(LiveEvent.NoteOn(0, 0, 60 + i, 100)));
        }

        Assert.False(ring.TryWrite(LiveEvent.NoteOn(0, 0, 70, 100)));
        Assert.True(ring.TryWrite(LiveEvent.NoteOff(0, 0, 60)));
        Assert.False(ring.TakeRelease());
        Assert.Equal(1, ring.Dropped);
    }

    [Fact]
    public void AFullRing_ThatDropsANoteOff_AsksForARelease_UntilItIsTaken()
    {
        var ring = new LiveEventRing(8);
        for (var i = 0; i < 7; i++)
        {
            ring.TryWrite(LiveEvent.NoteOn(0, 0, 60 + i, 100));
        }

        ring.TryWrite(LiveEvent.NoteOff(0, 0, 60));

        Assert.False(ring.TryWrite(LiveEvent.NoteOff(0, 0, 61)));
        Assert.True(ring.TakeRelease());
        Assert.False(ring.TakeRelease());
    }

    [Fact]
    public void TheRing_KeepsTheGenerationEachEventWasWrittenUnder()
    {
        var ring = new LiveEventRing(8);
        ring.TryWrite(LiveEvent.NoteOn(0, 0, 60, 100), generation: 1, sourceVersion: 4);
        ring.TryWrite(LiveEvent.NoteOn(0, 0, 62, 100), generation: 2, sourceVersion: 5);

        Assert.True(ring.TryRead(out var first, out var g1, out var v1));
        Assert.True(ring.TryRead(out var second, out var g2, out var v2));
        Assert.Equal((60, 1, 4L, 62, 2, 5L), (first.Data1, g1, v1, second.Data1, g2, v2));
    }

    [Fact]
    public void TheInbox_PreservesSourceVersionOrder_AndCarriesRetiredReleaseMarkers()
    {
        var inbox = new SourceEventInbox(8);
        inbox.Write(1, 4, [PluginEvent.NoteOn(0, 0, 60, 100)], retiredReleaseCount: 0);
        inbox.Write(1, 5, [PluginEvent.NoteOff(0, 0, 60), PluginEvent.NoteOn(1, 0, 62, 100)], retiredReleaseCount: 1);

        var kept = inbox.Take(1, out var received, out var lost).ToArray();

        Assert.True(received);
        Assert.False(lost);
        Assert.Equal(
            [(PluginEventKind.NoteOn, 60), (PluginEventKind.NoteOff, 60), (PluginEventKind.NoteOn, 62)],
            kept.Select(e => (e.Kind, (int)e.Data1)));
        Assert.False(inbox.IsRetiredRelease(0));
        Assert.True(inbox.IsRetiredRelease(1));
        Assert.False(inbox.IsRetiredRelease(2));
        Assert.Equal([4, 5, 5], Enumerable.Range(0, kept.Length).Select(inbox.SourceVersionAt));
    }

    [Fact]
    public void AFullInbox_GivesUpANoteOnForANoteOff_AndReportsALostRelease_WhenItCannot()
    {
        var inbox = new SourceEventInbox(2);
        inbox.Write(1, [PluginEvent.NoteOn(0, 0, 60, 100), PluginEvent.NoteOn(1, 0, 61, 100), PluginEvent.NoteOff(2, 0, 50)]);

        var kept = inbox.Take(1, out var received, out var lost).ToArray();

        Assert.True(received);
        Assert.False(lost);
        Assert.Equal([(PluginEventKind.NoteOn, 60), (PluginEventKind.NoteOff, 50)], kept.Select(e => (e.Kind, (int)e.Data1)));

        inbox.Write(1, [PluginEvent.NoteOff(0, 0, 60), PluginEvent.NoteOff(0, 0, 61), PluginEvent.NoteOff(0, 0, 62)]);
        inbox.Take(1, out _, out lost);
        Assert.True(lost);
    }

    [Fact]
    public void AFullInbox_ReplacementReleaseKeepsItsOwnSourceMetadata()
    {
        var inbox = new SourceEventInbox(2);
        inbox.Write(1, 4, [PluginEvent.NoteOn(0, 0, 60, 100), PluginEvent.NoteOn(1, 0, 61, 100)], retiredReleaseCount: 0);
        inbox.Write(1, 5, [PluginEvent.NoteOff(2, 0, 60)], retiredReleaseCount: 1);

        var kept = inbox.Take(1, out var received, out var lost).ToArray();

        Assert.True(received);
        Assert.False(lost);
        Assert.Equal([(PluginEventKind.NoteOn, 60), (PluginEventKind.NoteOff, 60)],
            kept.Select(e => (e.Kind, (int)e.Data1)));
        Assert.Equal([4, 5], Enumerable.Range(0, kept.Length).Select(inbox.SourceVersionAt));
        Assert.False(inbox.IsRetiredRelease(0));
        Assert.True(inbox.IsRetiredRelease(1));
    }

    [Fact]
    public void InboxReceivedStatus_DoesNotDependOnTheSourceFailureVersion()
    {
        var inbox = new SourceEventInbox(2);
        inbox.Write(1, 4, [PluginEvent.NoteOn(0, 0, 60, 100)], retiredReleaseCount: 0);

        var kept = inbox.Take(1, out var received, out _).ToArray();

        Assert.True(received);
        Assert.Equal(60, kept[0].Data1);
        Assert.Equal(4, inbox.SourceVersionAt(0));
    }

    [Fact]
    public void AFullRing_ThatDropsTheSustainPedalComingUp_AsksForARelease()
    {
        var ring = new LiveEventRing(8);
        for (var i = 0; i < 8; i++)
        {
            ring.TryWrite(new LiveEvent(0, LiveEventKind.ControlChange, 0, 1, (byte)i));
        }

        Assert.False(ring.TryWrite(new LiveEvent(0, LiveEventKind.ControlChange, 0, 64, 0)));
        Assert.True(ring.TakeRelease());

        // A dropped pedal-down or other controller ends nothing.
        Assert.False(ring.TryWrite(new LiveEvent(0, LiveEventKind.ControlChange, 0, 64, 127)));
        Assert.False(ring.TakeRelease());
    }

    [Fact]
    public void AFullInbox_ThatCannotKeepTheSustainPedalComingUp_ReportsALostRelease()
    {
        var inbox = new SourceEventInbox(2);
        inbox.Write(1, [PluginEvent.NoteOff(0, 0, 60), PluginEvent.NoteOff(0, 0, 61), PluginEvent.ControlChange(1, 0, 64, 0)]);

        inbox.Take(1, out _, out var lost);

        Assert.True(lost);
    }

    [Fact]
    public void AReleaseLedger_ReleasesThePedalAndEveryOverlappingNote_AndKeepsWhatDidNotFitOwed()
    {
        var ledger = new LiveReleaseLedger();
        ledger.Track(new LiveEvent(0, LiveEventKind.ControlChange, 0, 64, 127));
        ledger.Track(LiveEvent.NoteOn(0, 0, 60, 100));
        ledger.Track(LiveEvent.NoteOn(0, 0, 60, 100));
        ledger.Track(LiveEvent.NoteOn(0, 0, 62, 100));

        // The stage fails with room for two events: the pedal and one release go out, two are owed.
        var failed = new LiveEventBuffer(2);
        ledger.ReleaseAll(5, failed);
        Assert.Equal([(LiveEventKind.ControlChange, 64, 0), (LiveEventKind.NoteOff, 60, 64)], failed.Events.ToArray().Select(e => (e.Kind, (int)e.Data1, (int)e.Data2)));
        Assert.True(ledger.Owes);

        // It recovers and sounds a new note: the owed releases go out first, and only the new note is left to end.
        ledger.Track(LiveEvent.NoteOn(6, 0, 70, 100));
        var recovered = new LiveEventBuffer();
        ledger.ReleaseOwed(6, recovered);
        Assert.Equal([60, 62], recovered.Events.ToArray().Select(e => (int)e.Data1));
        Assert.All(recovered.Events.ToArray(), e => Assert.True(e.IsNoteOff));
        Assert.False(ledger.Owes);

        var later = new LiveEventBuffer();
        ledger.ReleaseAll(7, later);
        var last = Assert.Single(later.Events.ToArray());
        Assert.Equal((LiveEventKind.NoteOff, 70), (last.Kind, (int)last.Data1));
    }

    [Fact]
    public void TheInbox_NeverHandsOnAnotherGenerationsEvents()
    {
        var inbox = new SourceEventInbox(8);
        inbox.Write(1, [PluginEvent.NoteOn(0, 0, 60, 100)]);

        Assert.True(inbox.Take(2, out var received, out _).IsEmpty);
        Assert.False(received);
    }

    [Fact]
    public void TheLedger_CountsOverlappingNotes_AndReleasesThePedalFirst()
    {
        var ledger = new LiveNoteLedger();
        ledger.Track(LiveEvent.NoteOn(0, 3, 60, 100));
        ledger.Track(LiveEvent.NoteOn(0, 3, 60, 100));
        ledger.Track(new LiveEvent(0, LiveEventKind.ControlChange, 3, 64, 127));
        ledger.Track(LiveEvent.NoteOff(0, 3, 60));
        var output = new LiveEventBuffer();

        Assert.True(ledger.Release(0, output, output.Capacity));

        Assert.Equal(
            [(LiveEventKind.ControlChange, 64, 0), (LiveEventKind.NoteOff, 60, 64)],
            output.Events.ToArray().Select(e => (e.Kind, (int)e.Data1, (int)e.Data2)));
        Assert.False(ledger.Any);
    }

    [Fact]
    public void AMappingStage_KeepsOnlyTheAllowedChannels_AndRemapsThem()
    {
        var mapping = new ChannelMapping
        {
            Only = [MidiChannel.FromIndex(0), MidiChannel.FromIndex(1)],
            Remap = [new ChannelRemap(MidiChannel.FromIndex(1), MidiChannel.FromIndex(9))],
        };
        var stage = new LiveMappingProcessor(mapping);
        var output = new LiveEventBuffer();

        stage.Process(default, [LiveEvent.NoteOn(0, 0, 60, 100), LiveEvent.NoteOn(0, 1, 61, 100), LiveEvent.NoteOn(0, 2, 62, 100)], output);

        Assert.Equal([(0, 60), (9, 61)], output.Events.ToArray().Select(e => ((int)e.Channel, (int)e.Data1)));
    }

    [Fact]
    public void AForcingStage_ReaddressesEveryChannel()
    {
        var stage = new LiveMappingProcessor(ChannelMapping.ForceTo(MidiChannel.FromIndex(4)));
        var output = new LiveEventBuffer();

        stage.Process(default, [LiveEvent.NoteOn(0, 0, 60, 100), LiveEvent.NoteOn(0, 11, 61, 100)], output);

        Assert.All(output.Events.ToArray(), e => Assert.Equal(4, e.Channel));
        Assert.Equal(2, output.Count);
    }
}
