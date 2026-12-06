using Bluestone.Application.Audio;
using Bluestone.Application.Live;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Midi.Endpoints;
using Bluestone.Signal;
using Bluestone.Signal.Live;

namespace Bluestone.Tests.Unit.Application;

/// <summary>Live input fans out through the whole chain and along every connection (ADR 0037), as playback does.</summary>
public sealed class LiveRoutePlanTests
{
    private static readonly DeviceDefinition SynthA = Instrument("plugin:test.synth-a", "Synth A");
    private static readonly DeviceDefinition SynthB = Instrument("plugin:test.synth-b", "Synth B");
    private static readonly DeviceDefinition Sink = Instrument("plugin:test.sink", "Sink") with { EventThru = EventClass.None };
    private static readonly DeviceCatalog Catalog = DeviceCatalog.BuiltIn.With(SynthA).With(SynthB).With(Sink);
    private static readonly EndpointDescriptor Hardware = new(new EndpointId("loopback", "hw"), "Hardware", EndpointDirection.Output, EndpointTransport.Virtual, default);

    private static DeviceDefinition Instrument(string id, string name) => new()
    {
        Id = new DeviceDefinitionId(id),
        Name = name,
        Origin = DeviceOrigin.Plugin,
        Consumes = SignalKinds.Events,
        Produces = SignalKinds.Audio,
        Handles = EventClass.Notes,
    };

    private static DeviceInstance Of(DeviceDefinition definition) => DeviceInstance.Create(definition.ToReference());

    private static (Project Project, Track Track) TrackWith(params DeviceInstance[] devices)
    {
        var track = Track.Create("Keys");
        var project = Project.CreateNew() with { Sequence = Sequence.CreateEmpty(Bluestone.Domain.Time.Ppqn.Default).WithTrack(track) };
        return (project.WithChain(DeviceChain.Create(ChainOwner.ForTrack(track.Id)) with { Devices = [.. devices] }), track);
    }

    [Fact]
    public void ALayeredChain_PlaysEveryInstrument_WithTheNoteEffectsBeforeEach()
    {
        var a = Of(SynthA);
        var arp = BuiltInDevices.CreateArpeggiator();
        var b = Of(SynthB);
        var (project, track) = TrackWith(a, arp, b);

        var plans = LiveRoutePlan.FindAll(project, track.Id, Catalog, (_, _) => null);

        Assert.Equal([(a.Id, 0), (b.Id, 1)], plans.Select(p => (p.Instrument!.Value, p.Stages.Length)));
        Assert.All(plans, p => Assert.Equal(LiveTargetKind.Software, p.Target));
        Assert.Equal(a.Id, LiveRoutePlan.Find(project, track.Id, Catalog, (_, _) => null).Instrument);
    }

    [Fact]
    public void RuntimeJunctions_ArePlacedAfterTheirOwnStages_IncludingTransparentAudioEffectsAndBypasses()
    {
        var sourceDefinition = SynthA with { Produces = SignalKinds.Audio | SignalKinds.Events, EventThru = EventClass.None };
        var source = Of(sourceDefinition);
        var arp = BuiltInDevices.CreateArpeggiator();
        var synth = Of(SynthB);
        var audioEffect = new DeviceDefinition
        {
            Id = new DeviceDefinitionId("plugin:test.audio"),
            Name = "Audio effect",
            Consumes = SignalKinds.Audio,
            Produces = SignalKinds.Audio,
        };
        var effect = Of(audioEffect);
        var bypass = BuiltInDevices.CreateTranspose(12) with { IsBypassed = true };
        var (project, track) = TrackWith(source, arp, synth, effect, bypass);

        var plan = Assert.Single(LiveRoutePlan.FindFrom(project, source.Id, Catalog.With(sourceDefinition).With(audioEffect), (_, _) => null));

        Assert.Equal(
            [new LiveJunction(source.Id.Value, 0), new LiveJunction(arp.Id.Value, 1), new LiveJunction(synth.Id.Value, 1), new LiveJunction(effect.Id.Value, 1), new LiveJunction(bypass.Id.Value, 1)],
            plan.Junctions);
        Assert.DoesNotContain(plan.Junctions, j => j.Key == project.ChainOf(track.Id)!.Id.Value);
        var aliases = ProjectAudioGraph.TransparentNoteSources(project, Catalog.With(sourceDefinition).With(audioEffect));
        Assert.Equal(arp.Id.Value, aliases[synth.Id.Value]);
        Assert.Equal(arp.Id.Value, aliases[effect.Id.Value]);
        Assert.Equal(arp.Id.Value, aliases[bypass.Id.Value]);
        Assert.False(aliases.ContainsKey(source.Id.Value));
        Assert.False(aliases.ContainsKey(arp.Id.Value));
    }

    [Fact]
    public void MissingDeviceDefinitions_DoNotBecomeNotePublishersForTransparentTails()
    {
        var missing = Of(SynthA);
        var bypass = BuiltInDevices.CreateTranspose(12) with { IsBypassed = true };
        var (project, track) = TrackWith(missing, bypass);
        var chain = project.ChainOf(track.Id)!;

        var aliases = ProjectAudioGraph.TransparentNoteSources(project, DeviceCatalog.BuiltIn);

        Assert.Equal(chain.Id.Value, aliases[bypass.Id.Value]);
    }

    [Fact]
    public void APluginNoteEffect_InFrontOfTwoInstruments_IsPlayedLiveOnTheFirstRouteOnly()
    {
        var arp = new DeviceDefinition
        {
            Id = new DeviceDefinitionId("plugin:test.arp"),
            Name = "Plugin Arp",
            Origin = DeviceOrigin.Plugin,
            Consumes = SignalKinds.Events,
            Produces = SignalKinds.Events,
            Handles = EventClass.Notes,
        };
        var effect = Of(arp);
        var a = Of(SynthA);
        var b = Of(SynthB);
        var (project, track) = TrackWith(effect, a, b);

        var plans = LiveRoutePlan.FindAll(project, track.Id, Catalog.With(arp), (_, _) => null);

        var only = Assert.Single(plans);
        Assert.Equal(a.Id, only.Instrument);
        Assert.Equal(effect.Id, Assert.Single(only.Stages).Device!.Id);
    }

    [Fact]
    public void AnInstrumentThatEndsTheNotePath_StopsTheRouteThere()
    {
        var (project, track) = TrackWith(Of(Sink), Of(SynthB));

        Assert.Single(LiveRoutePlan.FindAll(project, track.Id, Catalog, (_, _) => null));
    }

    [Fact]
    public void ATrackWithAnInstrumentAndAConnectionToHardware_PlaysBoth_AndAForcedChannelIsAStage()
    {
        var a = Of(SynthA);
        var (project, track) = TrackWith(a);
        var instrument = ExternalInstrument.Create("Hardware", new EndpointReference("loopback", "hw", "Hardware"));
        project = project with
        {
            Instruments = [instrument],
            Connections = [SignalConnection.Create(SignalKind.Events, SignalNode.Track(track.Id), SignalNode.ExternalPart(instrument.Id)) with { Mapping = ChannelMapping.ForceTo(MidiChannel.FromNumber(3)) }],
        };

        var plans = LiveRoutePlan.FindAll(project, track.Id, Catalog, (_, _) => Hardware);

        Assert.Equal([LiveTargetKind.Software, LiveTargetKind.External], plans.Select(p => p.Target));
        Assert.Equal(MidiChannel.FromNumber(3), Assert.Single(plans[1].Stages).Channel);
    }

    [Fact]
    public void NothingPlayable_IsOneSilentPlan()
    {
        var (project, track) = TrackWith(BuiltInDevices.CreateTranspose(3));

        var plan = Assert.Single(LiveRoutePlan.FindAll(project, track.Id, Catalog, (_, _) => null));

        Assert.Equal(LiveTargetKind.None, plan.Target);
    }

    [Fact]
    public void TheSameInstrumentReachedTwice_IsPlayedOnce()
    {
        var a = Of(SynthA);
        var keys = Track.Create("Keys");
        var rack = DeviceChain.Create(ChainOwner.Rack, "Shared") with { Devices = [a] };
        var project = Project.CreateNew() with { Sequence = Sequence.CreateEmpty(Bluestone.Domain.Time.Ppqn.Default).WithTrack(keys) };
        var transpose = BuiltInDevices.CreateTranspose(12);
        project = project.WithChain(DeviceChain.Create(ChainOwner.ForTrack(keys.Id)) with { Devices = [transpose] }).WithChain(rack) with
        {
            Connections =
            [
                SignalConnection.Create(SignalKind.Events, SignalNode.Track(keys.Id), SignalNode.Rack(rack.Id)),
                SignalConnection.Create(SignalKind.Events, SignalNode.Device(transpose.Id), SignalNode.Rack(rack.Id)),
            ],
        };

        Assert.Single(LiveRoutePlan.FindAll(project, keys.Id, Catalog, (_, _) => null));
    }

    [Fact]
    public void ReconvergingRoutes_KeepObservationsFromBothArms()
    {
        var track = Track.Create("Keys");
        var left = DeviceChain.Create(ChainOwner.Rack, "Left");
        var right = DeviceChain.Create(ChainOwner.Rack, "Right");
        var shared = DeviceChain.Create(ChainOwner.Rack, "Shared") with { Devices = [Of(SynthB)] };
        var project = Project.CreateNew() with { Sequence = Sequence.CreateEmpty(Bluestone.Domain.Time.Ppqn.Default).WithTrack(track) };
        project = project
            .WithChain(DeviceChain.Create(ChainOwner.ForTrack(track.Id)))
            .WithChain(left)
            .WithChain(right)
            .WithChain(shared) with
        {
            Connections =
            [
                SignalConnection.Create(SignalKind.Events, SignalNode.Track(track.Id), SignalNode.Rack(left.Id)),
                SignalConnection.Create(SignalKind.Events, SignalNode.Track(track.Id), SignalNode.Rack(right.Id)),
                SignalConnection.Create(SignalKind.Events, SignalNode.Rack(left.Id), SignalNode.Rack(shared.Id)),
                SignalConnection.Create(SignalKind.Events, SignalNode.Rack(right.Id), SignalNode.Rack(shared.Id)),
            ],
        };

        var plan = Assert.Single(LiveRoutePlan.FindAll(project, track.Id, Catalog, (_, _) => null));

        Assert.Contains(new LiveJunction(left.Id.Value, 0), plan.Junctions);
        Assert.Contains(new LiveJunction(right.Id.Value, 0), plan.Junctions);
        Assert.Contains(new LiveJunction(shared.Id.Value, 0), plan.Junctions);
    }

    [Fact]
    public void LayeredDiamonds_KeepLiveRouteExpansionBounded()
    {
        const int layers = 14;
        var track = Track.Create("Keys");
        var project = Project.CreateNew() with { Sequence = Sequence.CreateEmpty(Bluestone.Domain.Time.Ppqn.Default).WithTrack(track) };
        project = project.WithChain(DeviceChain.Create(ChainOwner.ForTrack(track.Id)));
        var sources = new[] { SignalNode.Track(track.Id) };
        for (var layer = 0; layer < layers; layer++)
        {
            var left = DeviceChain.Create(ChainOwner.Rack, $"Left {layer}") with { Devices = [BuiltInDevices.CreateTranspose(layer + 1)] };
            var right = DeviceChain.Create(ChainOwner.Rack, $"Right {layer}") with { Devices = [BuiltInDevices.CreateTranspose(-(layer + 1))] };
            project = project.WithChain(left).WithChain(right);
            var connections = new List<SignalConnection>();
            foreach (var source in sources)
            {
                connections.Add(SignalConnection.Create(SignalKind.Events, source, SignalNode.Rack(left.Id)));
                connections.Add(SignalConnection.Create(SignalKind.Events, source, SignalNode.Rack(right.Id)));
            }

            project = project with { Connections = [.. project.Connections, .. connections] };
            sources = [SignalNode.Rack(left.Id), SignalNode.Rack(right.Id)];
        }

        var instrument = ExternalInstrument.Create("Hardware", new EndpointReference("loopback", "hw", "Hardware"));
        project = project with
        {
            Instruments = [instrument],
            Connections =
            [
                .. project.Connections,
                .. sources.Select(source => SignalConnection.Create(SignalKind.Events, source, SignalNode.ExternalPart(instrument.Id))),
            ],
        };

        var plans = LiveRoutePlan.FindAll(project, track.Id, Catalog, (_, _) => Hardware);

        Assert.Equal(2, plans.Length);
    }

    [Fact]
    public void RepeatedOwnerCycleWithAnotherConnectionSet_DoesNotKeepExpandingRoutes()
    {
        var track = Track.Create("Track A");
        var transpose = BuiltInDevices.CreateTranspose(12);
        var rack = DeviceChain.Create(ChainOwner.Rack, "Rack B");
        var project = Project.CreateNew() with { Sequence = Sequence.CreateEmpty(Bluestone.Domain.Time.Ppqn.Default).WithTrack(track) };
        project = project.WithChain(DeviceChain.Create(ChainOwner.ForTrack(track.Id)) with { Devices = [transpose] }).WithChain(rack) with
        {
            Connections =
            [
                SignalConnection.Create(SignalKind.Events, SignalNode.Track(track.Id), SignalNode.Rack(rack.Id)),
                SignalConnection.Create(SignalKind.Events, SignalNode.Rack(rack.Id), SignalNode.Track(track.Id)),
                SignalConnection.Create(SignalKind.Events, SignalNode.Device(transpose.Id), SignalNode.Rack(rack.Id)),
                SignalConnection.Create(SignalKind.Events, SignalNode.ChainInput(rack.Id), SignalNode.Track(track.Id))
                    with { Mapping = ChannelMapping.ForceTo(MidiChannel.FromNumber(2)) },
            ],
        };
        var cycleConnections = SignalRoutingValidator.Errors(SignalRoutingValidator.Validate(project, Catalog.Lookup))
            .SelectMany(issue => issue.Connections)
            .ToHashSet();

        Assert.Contains(project.Connections[0].Id, cycleConnections);
        Assert.Contains(project.Connections[1].Id, cycleConnections);
        Assert.DoesNotContain(project.Connections[2].Id, cycleConnections);
        Assert.DoesNotContain(project.Connections[3].Id, cycleConnections);
        Assert.Single(LiveRoutePlan.FindAll(project, track.Id, Catalog, (_, _) => null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APluginThatMakesAudioAndEvents_IsPlayed_NeverRunAsAStage_AndEndsTheRoute(bool audioEffect)
    {
        var definition = new DeviceDefinition
        {
            Id = new DeviceDefinitionId("plugin:test.chords"),
            Name = "Chords",
            Origin = DeviceOrigin.Plugin,
            Consumes = audioEffect ? SignalKinds.Audio | SignalKinds.Events : SignalKinds.Events,
            Produces = SignalKinds.Audio | SignalKinds.Events,
            Handles = EventClass.Transmitted,
            EventThru = EventClass.None,
        };
        var source = Of(definition);
        var b = Of(SynthB);
        var (project, track) = TrackWith(source, b);
        var instrument = ExternalInstrument.Create("Hardware", new EndpointReference("loopback", "hw", "Hardware"));
        project = project with
        {
            Instruments = [instrument],
            Connections = [SignalConnection.Create(SignalKind.Events, SignalNode.Device(source.Id), SignalNode.ExternalPart(instrument.Id))],
        };

        var plans = LiveRoutePlan.FindAll(project, track.Id, Catalog.With(definition), (_, _) => Hardware);

        var only = Assert.Single(plans);
        Assert.Equal(LiveTargetKind.Software, only.Target);
        Assert.Equal(source.Id, only.Instrument);
        Assert.Empty(only.Stages);
    }

    [Fact]
    public void ABypassedPluginNoteEffect_IsNotAStage()
    {
        var arp = new DeviceDefinition
        {
            Id = new DeviceDefinitionId("plugin:test.arp"),
            Name = "Plugin Arp",
            Origin = DeviceOrigin.Plugin,
            Consumes = SignalKinds.Events,
            Produces = SignalKinds.Events,
            Handles = EventClass.Transmitted,
            EventThru = EventClass.None,
        };
        var a = Of(SynthA);
        var (project, track) = TrackWith(Of(arp) with { IsBypassed = true }, a);

        var only = Assert.Single(LiveRoutePlan.FindAll(project, track.Id, Catalog.With(arp), (_, _) => null));

        Assert.Equal(a.Id, only.Instrument);
        Assert.Empty(only.Stages);
    }

    private static readonly DeviceDefinition Chords = new()
    {
        Id = new DeviceDefinitionId("plugin:test.chords"),
        Name = "Chords",
        Origin = DeviceOrigin.Plugin,
        Consumes = SignalKinds.Events,
        Produces = SignalKinds.Audio | SignalKinds.Events,
        Handles = EventClass.Transmitted,
        EventThru = EventClass.None,
    };

    [Fact]
    public void FromARunTimeSource_OwnerCycleDoesNotExposeAnUpstreamTap()
    {
        var source = Of(Chords);
        var (project, track) = TrackWith(source);
        var chain = project.Chains[0];
        var rack = DeviceChain.Create(ChainOwner.Rack, "Rack B");
        var hardware = ExternalInstrument.Create("Hardware", new EndpointReference("loopback", "hw", "Hardware"));
        project = project.WithChain(rack) with
        {
            Instruments = [hardware],
            Connections =
            [
                SignalConnection.Create(SignalKind.Events, SignalNode.Track(track.Id), SignalNode.Rack(rack.Id)),
                SignalConnection.Create(SignalKind.Events, SignalNode.Rack(rack.Id), SignalNode.Track(track.Id)),
                SignalConnection.Create(SignalKind.Events, SignalNode.Device(source.Id), SignalNode.Rack(rack.Id)),
                SignalConnection.Create(SignalKind.Events, SignalNode.ChainInput(rack.Id), SignalNode.Track(track.Id)),
                SignalConnection.Create(SignalKind.Events, SignalNode.ChainInput(chain.Id), SignalNode.ExternalPart(hardware.Id)),
            ],
        };
        var catalog = Catalog.With(Chords);
        var rejected = SignalRoutingValidator.Errors(SignalRoutingValidator.Validate(project, catalog.Lookup))
            .SelectMany(issue => issue.Connections)
            .ToHashSet();

        Assert.Contains(project.Connections[0].Id, rejected);
        Assert.Contains(project.Connections[1].Id, rejected);
        Assert.DoesNotContain(project.Connections[2].Id, rejected);
        Assert.DoesNotContain(project.Connections[3].Id, rejected);
        Assert.DoesNotContain(LiveRoutePlan.FindFrom(project, source.Id, catalog, (_, _) => Hardware),
            plan => plan.Target == LiveTargetKind.External);
    }

    [Fact]
    public void FromARunTimeSource_RoutesStartAfterIt_ThroughBuiltIns_ToTheNextInstrument_AndAlongConnections()
    {
        // ADR 0056: [Synth A, Chords, Transpose, Synth B]; Chords' output, not the track's input, reaches Transpose and Synth B.
        var a = Of(SynthA);
        var source = Of(Chords);
        var transpose = Of(BuiltInDevices.Transpose);
        var b = Of(SynthB);
        var (project, _) = TrackWith(a, source, transpose, b);
        var instrument = ExternalInstrument.Create("Hardware", new EndpointReference("loopback", "hw", "Hardware"));
        project = project with
        {
            Instruments = [instrument],
            Connections = [SignalConnection.Create(SignalKind.Events, SignalNode.Device(transpose.Id), SignalNode.ExternalPart(instrument.Id))],
        };

        var plans = LiveRoutePlan.FindFrom(project, source.Id, Catalog.With(Chords), (_, _) => Hardware);

        Assert.Equal(2, plans.Length);
        Assert.All(plans, p => Assert.Equal(source.Id, p.Source));
        Assert.All(plans, p => Assert.Equal(default, p.Track));
        Assert.Equal(LiveTargetKind.Software, plans[0].Target);
        Assert.Equal(b.Id, plans[0].Instrument);
        Assert.Equal([transpose.Id], plans[0].Stages.Select(s => s.Device!.Id));
        Assert.Equal(LiveTargetKind.External, plans[1].Target);
        Assert.Equal([transpose.Id], plans[1].Stages.Select(s => s.Device!.Id));
    }

    [Fact]
    public void FromARunTimeSource_ThroughATrackWithoutAChain_ObservesTheBareTrackInput()
    {
        var sourceTrack = Track.Create("Source");
        var bareTrack = Track.Create("Bare track");
        var source = Of(Chords);
        var instrument = ExternalInstrument.Create("Hardware", new EndpointReference("loopback", "hw", "Hardware"));
        var sequence = Sequence.CreateEmpty(Bluestone.Domain.Time.Ppqn.Default)
            .WithTrack(sourceTrack)
            .WithTrack(bareTrack);
        var project = Project.CreateNew() with { Sequence = sequence, Instruments = [instrument] };
        project = project.WithChain(DeviceChain.Create(ChainOwner.ForTrack(sourceTrack.Id)) with { Devices = [source] }) with
        {
            Connections =
            [
                SignalConnection.Create(SignalKind.Events, SignalNode.Device(source.Id), SignalNode.Track(bareTrack.Id)),
                SignalConnection.Create(SignalKind.Events, SignalNode.Track(bareTrack.Id), SignalNode.ExternalPart(instrument.Id)),
            ],
        };

        var plan = Assert.Single(LiveRoutePlan.FindFrom(project, source.Id, Catalog.With(Chords), (_, _) => Hardware));

        Assert.Contains(new LiveJunction(bareTrack.Id.Value, plan.Junctions[^1].Stage), plan.Junctions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATransparentSendToABareTrack_ObservesItWithoutAnOnwardDestination(bool followedByUnsunkPlugin)
    {
        var source = Of(Chords);
        var (project, _) = TrackWith(source);
        var receiver = Track.Create("Receiver");
        project = project with
        {
            Sequence = project.Sequence.WithTrack(receiver),
            Connections = [SignalConnection.Create(SignalKind.Events, SignalNode.Device(source.Id), SignalNode.Track(receiver.Id))],
        };

        var catalog = Catalog.With(Chords);
        if (followedByUnsunkPlugin)
        {
            var effect = new DeviceDefinition
            {
                Id = new DeviceDefinitionId("plugin:test.unsunk"),
                Name = "Unsunk effect",
                Origin = DeviceOrigin.Plugin,
                Consumes = SignalKinds.Events,
                Produces = SignalKinds.Events,
                Handles = EventClass.Notes,
            };
            var rack = DeviceChain.Create(ChainOwner.Rack, "Unsunk") with { Devices = [Of(effect)] };
            project = project.WithChain(rack) with
            {
                Connections = project.Connections.Add(SignalConnection.Create(SignalKind.Events, SignalNode.Track(receiver.Id), SignalNode.Rack(rack.Id))),
            };
            catalog = catalog.With(effect);
        }

        var plan = Assert.Single(LiveRoutePlan.FindFrom(project, source.Id, catalog, (_, _) => null));

        Assert.Equal(LiveTargetKind.None, plan.Target);
        Assert.Empty(plan.Stages);
        Assert.Equal([new LiveJunction(source.Id.Value, 0), new LiveJunction(receiver.Id.Value, 0)], plan.Junctions);
    }

    [Fact]
    public void FromADeviceThatIsNotARunTimeSource_ThereAreNoRoutes()
    {
        var source = Of(Chords);
        var b = Of(SynthB);
        var (project, _) = TrackWith(Of(SynthA), source, b);
        var bypassed = project.WithChain(project.Chains[0] with { Devices = [project.Chains[0].Devices[0], source with { IsBypassed = true }, b] });

        Assert.Empty(LiveRoutePlan.FindFrom(project, project.Chains[0].Devices[0].Id, Catalog.With(Chords), (_, _) => null));
        Assert.Empty(LiveRoutePlan.FindFrom(bypassed, source.Id, Catalog.With(Chords), (_, _) => null));
        Assert.Single(LiveRoutePlan.FindFrom(project, source.Id, Catalog.With(Chords), (_, _) => null));
    }
    [Fact]
    public void ARunTimeSourcesConnection_IsMappedAsItSays_AndARejectedConnectionIsNotFollowed()
    {
        var source = Of(Chords);
        var (project, _) = TrackWith(Of(SynthA), source);
        var kept = ExternalInstrument.Create("Kept", new EndpointReference("loopback", "hw", "Hardware"));
        var refused = ExternalInstrument.Create("Refused", new EndpointReference("loopback", "hw", "Hardware"));
        var mapping = new ChannelMapping { Only = [MidiChannel.FromNumber(1), MidiChannel.FromNumber(2)], Remap = [new ChannelRemap(MidiChannel.FromNumber(2), MidiChannel.FromNumber(10))] };
        var invalid = new ChannelMapping { Force = MidiChannel.FromNumber(4), Remap = [new ChannelRemap(MidiChannel.FromNumber(2), MidiChannel.FromNumber(10))] };
        project = project with
        {
            Instruments = [kept, refused],
            Connections =
            [
                SignalConnection.Create(SignalKind.Events, SignalNode.Device(source.Id), SignalNode.ExternalPart(kept.Id)) with { Mapping = mapping },
                SignalConnection.Create(SignalKind.Events, SignalNode.Device(source.Id), SignalNode.ExternalPart(refused.Id)) with { Mapping = invalid },
            ],
        };

        var plan = Assert.Single(LiveRoutePlan.FindFrom(project, source.Id, Catalog.With(Chords), (_, _) => Hardware));

        Assert.Equal(LiveTargetKind.External, plan.Target);
        Assert.Equal(mapping, Assert.Single(plan.Stages).Mapping);
    }

    [Fact]
    public void ARouteLeftOutBecauseItsPluginEffectRunsForAnother_IsReported()
    {
        var arp = new DeviceDefinition
        {
            Id = new DeviceDefinitionId("plugin:test.arp"),
            Name = "Arp",
            Origin = DeviceOrigin.Plugin,
            Consumes = SignalKinds.Events,
            Produces = SignalKinds.Events,
            Handles = EventClass.Notes,
            EventThru = EventClass.None,
        };
        var source = Of(Chords);
        var effect = Of(arp);
        var (project, _) = TrackWith(source, effect, Of(SynthA));
        var rack = DeviceChain.Create(ChainOwner.Rack, "Other") with { Devices = [Of(SynthB)] };
        project = project.WithChain(rack) with
        {
            Connections = [SignalConnection.Create(SignalKind.Events, SignalNode.Device(effect.Id), SignalNode.Rack(rack.Id))],
        };
        var problems = new List<string>();

        var plans = LiveRoutePlan.FindFrom(project, source.Id, Catalog.With(Chords).With(arp), (_, _) => null, problems);

        var plan = Assert.Single(plans);
        Assert.Equal(SynthA.Id, project.FindDevice(plan.Instrument!.Value)!.Value.Device.Definition.Id);
        var problem = Assert.Single(problems);
        Assert.Contains("Synth B", problem, StringComparison.Ordinal);
        Assert.Contains("Arp", problem, StringComparison.Ordinal);
    }
}
