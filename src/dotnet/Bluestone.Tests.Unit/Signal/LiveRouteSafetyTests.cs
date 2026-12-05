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
        ring.TryWrite(LiveEvent.NoteOn(0, 0, 60, 100), generation: 1);
        ring.TryWrite(LiveEvent.NoteOn(0, 0, 62, 100), generation: 2);

        Assert.True(ring.TryRead(out var first, out var g1));
        Assert.True(ring.TryRead(out var second, out var g2));
        Assert.Equal((60, 1, 62, 2), (first.Data1, g1, second.Data1, g2));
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
