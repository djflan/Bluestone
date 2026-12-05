using Bluestone.Application.Plugins;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Sequencing;
using Bluestone.Plugins.Protocol;

namespace Bluestone.Tests.Unit.Plugins;

/// <summary>What a plugin's device definition offers to routing (ADR 0037, ADR 0056).</summary>
public sealed class PluginDefinitionTests
{
    private static PluginIdentity Plugin(PluginKind kind) => new("vst3", "m", "p", "P", "V", kind, "1");

    [Theory]
    [InlineData(PluginKind.AudioEffect, true)]
    [InlineData(PluginKind.Instrument, true)]
    [InlineData(PluginKind.MidiEffect, false)]
    public void AudioEffectsAndInstruments_HaveASidechainInput(PluginKind kind, bool sidechain)
    {
        var definition = PluginDeviceHost.DefinitionOf(Plugin(kind));

        var input = definition.FindInput(DeviceInputPort.Sidechain);

        Assert.Equal(sidechain, input is { Kind: SignalKind.Audio });
        Assert.Null(definition.FindInput(DeviceInputPort.Receive));
    }

    [Theory]
    [InlineData(PluginKind.MidiEffect, false, SignalKinds.Events, SignalKinds.Events, DeviceCategory.MidiEffect)]
    [InlineData(PluginKind.MidiEffect, true, SignalKinds.Events, SignalKinds.Events, DeviceCategory.MidiEffect)]
    [InlineData(PluginKind.Instrument, true, SignalKinds.Events, SignalKinds.Audio | SignalKinds.Events, DeviceCategory.Instrument)]
    [InlineData(PluginKind.AudioEffect, true, SignalKinds.Audio | SignalKinds.Events, SignalKinds.Audio | SignalKinds.Events, DeviceCategory.AudioEffect)]
    public void APluginThatPutsOutEvents_ReplacesEveryTransmittedClass_AndKeepsItsCategory(PluginKind kind, bool producesEvents, SignalKinds consumes, SignalKinds produces, DeviceCategory category)
    {
        var definition = PluginDeviceHost.DefinitionOf(Plugin(kind), producesEvents: producesEvents);

        Assert.Equal(consumes, definition.Consumes);
        Assert.Equal(produces, definition.Produces);
        Assert.Equal(EventClass.Transmitted, definition.Handles);
        Assert.Equal(EventClass.None, definition.PassesThrough);
        Assert.Equal(category, definition.Category);
    }

    [Fact]
    public void AnInstrumentWithoutAnEventOutput_KeepsPassingItsNotesOn()
    {
        var definition = PluginDeviceHost.DefinitionOf(Plugin(PluginKind.Instrument), producesEvents: false);

        Assert.Equal(SignalKinds.Audio, definition.Produces);
        Assert.Equal(EventClass.Notes | EventClass.Controllers | EventClass.Programs, definition.PassesThrough);
    }

    [Fact]
    public void AnAudioEffectWithoutAnEventOutput_HandlesNoEvents()
    {
        var definition = PluginDeviceHost.DefinitionOf(Plugin(PluginKind.AudioEffect), producesEvents: false);

        Assert.Equal(SignalKinds.Audio, definition.Consumes);
        Assert.Equal(EventClass.None, definition.Handles);
    }
}
