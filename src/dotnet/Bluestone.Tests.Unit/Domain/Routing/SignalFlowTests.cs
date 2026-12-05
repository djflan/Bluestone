using Bluestone.Domain.Devices;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;

namespace Bluestone.Tests.Unit.Domain.Routing;

/// <summary>What may be present after a device (ADR 0037, ADR 0056).</summary>
public sealed class SignalFlowTests
{
    private static readonly DeviceDefinition EventSynth = new()
    {
        Id = new DeviceDefinitionId("plugin:test.event-synth"),
        Name = "Chord Synth",
        Origin = DeviceOrigin.Plugin,
        Consumes = SignalKinds.Events,
        Produces = SignalKinds.Audio | SignalKinds.Events,
        Handles = EventClass.Transmitted,
        EventThru = EventClass.None,
    };

    private static readonly DeviceDefinition EventAudioEffect = EventSynth with
    {
        Id = new DeviceDefinitionId("plugin:test.event-fx"),
        Name = "Trigger",
        Consumes = SignalKinds.Audio | SignalKinds.Events,
    };

    private static DeviceDefinition? Lookup(DeviceDefinitionId id) =>
        id == EventSynth.Id ? EventSynth : id == EventAudioEffect.Id ? EventAudioEffect : TestDevices.Lookup(id);

    [Fact]
    public void AfterAnAudioEffectThatPutsOutEvents_EveryTransmittedClassMayBePresent_EvenFromAudioAlone()
    {
        var presence = new SignalPresence(EventClass.None, Audio: true);

        var after = presence.Through(TestDevices.Instance(EventAudioEffect), Lookup);

        Assert.Equal(EventClass.Transmitted, after.Events);
        Assert.True(after.Audio);
        Assert.True(after.Carries(SignalKind.Events));
    }

    [Fact]
    public void AfterAnInstrumentThatPutsOutEvents_ItsOwnClassesAndAudioMayBePresent()
    {
        var presence = new SignalPresence(EventClass.Notes, Audio: false);

        var after = presence.Through(TestDevices.Instance(EventSynth), Lookup);

        Assert.Equal(EventClass.Transmitted, after.Events);
        Assert.True(after.Audio);
    }

    [Fact]
    public void AfterAPluginThatPutsOutEvents_OnlyTheClassesItCanPutOutArePresent_NotWhatItWasGiven()
    {
        var notesOnly = EventSynth with { Id = new DeviceDefinitionId("plugin:test.notes-only"), Handles = EventClass.Notes };
        var presence = new SignalPresence(EventClass.Controllers | EventClass.SystemExclusive, Audio: false);

        var after = presence.Through(TestDevices.Instance(notesOnly), id => id == notesOnly.Id ? notesOnly : Lookup(id));

        Assert.Equal(EventClass.Notes, after.Events);
    }

    [Fact]
    public void ABypassedEventSource_ChangesNothing()
    {
        var presence = new SignalPresence(EventClass.None, Audio: true);

        var after = presence.Through(TestDevices.Instance(EventAudioEffect) with { IsBypassed = true }, Lookup);

        Assert.Equal(presence, after);
    }

    [Fact]
    public void AnInstrumentWithoutAnEventOutput_StillPassesItsNotesOn()
    {
        var presence = new SignalPresence(EventClass.Notes | EventClass.SystemExclusive, Audio: false);

        var after = presence.Through(TestDevices.Instance(TestDevices.Synth), Lookup);

        Assert.Equal(EventClass.Notes | EventClass.SystemExclusive, after.Events);
        Assert.True(after.Audio);
    }
}
