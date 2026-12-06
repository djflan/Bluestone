using Bluestone.Application.Live;
using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Midi.Endpoints;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Signal;
using Bluestone.Signal.Live;
using Bluestone.Tests.Unit.Playback;

namespace Bluestone.Tests.Unit.Application;

/// <summary>
/// ADR 0056: a live route from a run-time source into a plugin instrument, in process. What the source puts out reaches
/// the instrument in the same block at its own frames, every class and every note-off included; the source owns its
/// note-offs; and the route ends what it sounds whenever the source stops handing it blocks or the binding goes.
/// </summary>
public sealed class LiveSourceRouteTests
{
    private const int Block = 64;

    [Fact]
    public void ARejectedStageChange_LeavesTheAcceptedSourceRoutePlayingUntilTheReplacementApplies()
    {
        using var playback = new PlaybackFixture();
        using var live = new LiveInput(playback.Engine, playback.Clock);
        live.CoordinateJunctionUpdatesWithGraph();
        var generator = new DeviceDefinition
        {
            Id = new DeviceDefinitionId("plugin:test.generator"),
            Name = "Generator",
            Origin = DeviceOrigin.Plugin,
            Produces = SignalKinds.Audio | SignalKinds.Events,
        };
        var synth = new DeviceDefinition
        {
            Id = new DeviceDefinitionId("plugin:test.synth"),
            Name = "Synth",
            Origin = DeviceOrigin.Plugin,
            Consumes = SignalKinds.Events,
            Produces = SignalKinds.Audio,
            Handles = EventClass.Notes,
        };
        var catalog = DeviceCatalog.BuiltIn.With(generator).With(synth);
        var sourceDevice = DeviceInstance.Create(generator.ToReference());
        var instrument = DeviceInstance.Create(synth.ToReference());
        var a = BuiltInDevices.CreateTranspose(12);
        var b = BuiltInDevices.CreateTranspose(-12);
        var track = Track.Create("Generator");
        var chain = DeviceChain.Create(ChainOwner.ForTrack(track.Id));
        var project = Project.CreateNew();
        project = project with { Sequence = project.Sequence.WithTrack(track) };
        var emitter = new Emitter();
        var sink = new Sink(64);
        var source = new PluginNode(emitter, "Generator", Block);
        var target = new PluginNode(sink, "Instrument", Block);
        live.UseInstruments(new Dictionary<DeviceId, PluginNode> { [sourceDevice.Id] = source, [instrument.Id] = target });
        var outputs = new Dictionary<EndpointId, IMidiOutput>();

        live.Update(project.WithChain(chain with { Devices = [sourceDevice, a, instrument] }), catalog, (_, _) => null, outputs);
        var accepted = live.CaptureJunctions();
        live.ApplyJunctions(accepted);
        var graphVersion = accepted.Version;
        Assert.Equal(72, Assert.Single(Render(60, 0), e => e.Kind == PluginEventKind.NoteOn).Data1);
        Assert.True(live.HasJunctionNotes(a.Id.Value));

        live.Update(project.WithChain(chain with { Devices = [sourceDevice, b, instrument] }), catalog, (_, _) => null, outputs);
        _ = live.CaptureJunctions(); // Submitted, then rejected: the snapshot is never applied.
        Assert.Equal(73, Assert.Single(Render(61, 1), e => e.Kind == PluginEventKind.NoteOn).Data1);
        Assert.True(live.HasJunctionNotes(a.Id.Value));
        Assert.False(live.HasJunctionNotes(b.Id.Value));

        var replacement = live.CaptureJunctions();
        live.ApplyJunctions(replacement);
        // A callback already rendering A cannot feed the newly installed B route.
        Assert.DoesNotContain(Render(63, 2), e => e.Kind == PluginEventKind.NoteOn);
        graphVersion = replacement.Version;
        Assert.Equal(50, Assert.Single(Render(62, 3), e => e.Kind == PluginEventKind.NoteOn).Data1);
        Assert.False(live.HasJunctionNotes(a.Id.Value));
        Assert.True(live.HasJunctionNotes(b.Id.Value));

        List<PluginEvent> Render(int key, int block)
        {
            emitter.Next = [PluginEvent.NoteOn(0, 0, key, 100)];
            var context = Rig.Context(48_000, 120, false, block * Block, false) with { RouteVersion = graphVersion };
            source.Render(context, Rig.Silence(), Rig.Silence());
            target.Render(context, Rig.Silence(), Rig.Silence());
            return sink.Blocks[^1];
        }
    }

    [Fact]
    public void AnUnsunkBareTrack_ReportsTheSourceNoteAndItsRelease()
    {
        using var playback = new PlaybackFixture();
        using var live = new LiveInput(playback.Engine, playback.Clock);
        var generator = new DeviceDefinition
        {
            Id = new DeviceDefinitionId("plugin:test.bare-track-source"),
            Name = "Generator",
            Origin = DeviceOrigin.Plugin,
            Consumes = SignalKinds.Events,
            Produces = SignalKinds.Audio | SignalKinds.Events,
            Handles = EventClass.Transmitted,
            EventThru = EventClass.None,
        };
        var sourceDevice = DeviceInstance.Create(generator.ToReference());
        var track = Track.Create("Generator");
        var receiver = Track.Create("Receiver");
        var chain = DeviceChain.Create(ChainOwner.ForTrack(track.Id)) with { Devices = [sourceDevice] };
        var project = Project.CreateNew();
        project = (project with
        {
            Sequence = project.Sequence.WithTrack(track).WithTrack(receiver),
            Connections = [SignalConnection.Create(SignalKind.Events, SignalNode.Device(sourceDevice.Id), SignalNode.Track(receiver.Id))],
        }).WithChain(chain);
        var emitter = new Emitter();
        var source = new PluginNode(emitter, "Generator", Block);
        live.UseInstruments(new Dictionary<DeviceId, PluginNode> { [sourceDevice.Id] = source });
        live.Update(project, DeviceCatalog.BuiltIn.With(generator), (_, _) => null, new Dictionary<EndpointId, IMidiOutput>());

        var input = Rig.Silence();
        var output = Rig.Silence();
        emitter.Next = [PluginEvent.NoteOn(0, 0, 60, 100)];
        RenderSource(source, 0, input, output);
        live.Pump();
        Assert.True(source.NotesHeld);
        Assert.True(live.HasJunctionNotes(receiver.Id.Value));

        emitter.Next = [PluginEvent.NoteOff(0, 0, 60)];
        RenderSource(source, 1, input, output);
        live.Pump();
        Assert.False(source.NotesHeld);
        Assert.False(live.HasJunctionNotes(receiver.Id.Value));
    }

    [Fact]
    public void TransformedTerminalTail_ReportsGateAndReleaseWithoutAnInstrument()
    {
        using var playback = new PlaybackFixture();
        using var live = new LiveInput(playback.Engine, playback.Clock);
        var generator = new DeviceDefinition
        {
            Id = new DeviceDefinitionId("plugin:test.terminal-generator"),
            Name = "Generator",
            Origin = DeviceOrigin.Plugin,
            Produces = SignalKinds.Audio | SignalKinds.Events,
        };
        var sourceDevice = DeviceInstance.Create(generator.ToReference());
        var arp = BuiltInDevices.CreateArpeggiator(rate: 2, gate: 0.25);
        var project = Project.CreateNew();
        var track = Track.Create("Generator");
        var chain = DeviceChain.Create(ChainOwner.ForTrack(track.Id)) with { Devices = [sourceDevice, arp] };
        project = (project with
        {
            Sequence = project.Sequence.WithTrack(track),
            Connections = [SignalConnection.Create(SignalKind.Audio, SignalNode.Track(track.Id), SignalNode.Master)],
        }).WithChain(chain);
        var catalog = DeviceCatalog.BuiltIn.With(generator);
        var plan = Assert.Single(LiveRoutePlan.FindFrom(project, sourceDevice.Id, catalog, (_, _) => null));
        Assert.Equal(LiveTargetKind.None, plan.Target);
        Assert.Null(plan.Instrument);
        Assert.Null(plan.Endpoint);
        var emitter = new Emitter();
        var source = new PluginNode(emitter, "Generator", Block);
        live.UseInstruments(new Dictionary<DeviceId, PluginNode> { [sourceDevice.Id] = source });
        live.Update(project, catalog, (_, _) => null, new Dictionary<EndpointId, IMidiOutput>());

        var input = Rig.Silence();
        var output = Rig.Silence();
        emitter.Next = [PluginEvent.NoteOn(0, 0, 60, 100)];
        RenderSource(source, 0, input, output);
        live.Pump();
        Assert.True(source.NotesHeld);
        Assert.False(live.HasJunctionNotes(chain.Id.Value));
        Assert.True(live.HasJunctionNotes(arp.Id.Value));

        playback.Clock.Advance(TimeSpan.FromMilliseconds(40));
        live.Pump();
        Assert.True(source.NotesHeld);
        Assert.False(live.HasJunctionNotes(arp.Id.Value));

        playback.Clock.Advance(TimeSpan.FromMilliseconds(90));
        live.Pump();
        Assert.True(live.HasJunctionNotes(arp.Id.Value));
        emitter.Next = [PluginEvent.NoteOff(0, 0, 60)];
        RenderSource(source, 1, input, output);
        playback.Clock.Advance(TimeSpan.FromMilliseconds(30));
        live.Pump();
        Assert.False(source.NotesHeld);
        Assert.False(live.HasJunctionNotes(arp.Id.Value));
    }

    [Fact]
    public void ASourceBlockMissWhileTheArpeggiatorGateIsClosed_DoesNotReleaseItsHeldKey()
    {
        var rig = new Rig(stage: BuiltInDevices.CreateArpeggiator(rate: 2, gate: 0.25));
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 60, 100)];
        Assert.Contains(rig.Play(sampleRate: 3_200), e => e.Kind == PluginEventKind.NoteOn);
        rig.Emitter.Next = [];
        Assert.Contains(rig.Play(sampleRate: 3_200), e => e.Kind == PluginEventKind.NoteOff);
        Assert.True(rig.Runner.Notes.HasHeldNotes(rig.SourceId.Value));
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));

        Assert.Empty(rig.Play(sampleRate: 3_200, renderSource: false));
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.SourceId.Value));
        Assert.Empty(rig.Play(sampleRate: 3_200));
        Assert.Empty(rig.Play(sampleRate: 3_200));
        Assert.Empty(rig.Play(sampleRate: 3_200));
        Assert.Contains(rig.Play(sampleRate: 3_200), e => e.Kind == PluginEventKind.NoteOn);
        Assert.True(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
    }

    [Fact]
    public void AutonomousOutput_LightsSourceAndDownstream_WithoutLightingTrackInput()
    {
        var rig = new Rig();
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 60, 100)];
        rig.Play(playing: false);
        Assert.True(rig.Source.NotesHeld);
        Assert.True(rig.Runner.Notes.HasHeldNotes(rig.SourceId.Value));
        Assert.True(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.Input));

        rig.Emitter.Next = [PluginEvent.NoteOff(0, 0, 60)];
        rig.Play(playing: false);
        Assert.False(rig.Source.NotesHeld);
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.SourceId.Value));
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
    }

    [Fact]
    public void ASourceThatStopsRendering_ClearsItsStageInput_EvenWhenTheStageDroppedEveryNote()
    {
        var rig = new Rig(stage: BuiltInDevices.CreateEventFilter(Bluestone.Domain.Sequencing.EventClass.Notes));
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 60, 100)];
        rig.Play();
        Assert.True(rig.Runner.Notes.HasHeldNotes(rig.SourceId.Value));
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
        rig.Play(renderSource: false);
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.SourceId.Value));
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
    }

    [Fact]
    public void SourceFailure_ClearsTelemetry_EvenWhenItsReleaseLedgerSaturated()
    {
        var rig = new Rig();
        for (var block = 0; block < 10; block++)
        {
            rig.Emitter.Next = [.. Enumerable.Repeat(PluginEvent.NoteOn(0, 0, 60, 100), 60)];
            rig.Play();
        }

        Assert.True(rig.Source.NotesHeld);
        Assert.True(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
        rig.Emitter.Fail = true;
        for (var block = 0; block < 5; block++)
        {
            rig.Play();
        }

        Assert.False(rig.Source.NotesHeld);
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));

        rig.Emitter.Fail = false;
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 62, 100)];
        rig.Play();
        Assert.True(rig.Source.NotesHeld);
        Assert.True(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
        rig.Emitter.Next = [PluginEvent.NoteOff(0, 0, 62)];
        rig.Play();
        Assert.False(rig.Source.NotesHeld);
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
    }

    [Fact]
    public void SourceFailure_ClearsAStagesSaturatedOutput_AndShowsNotesAfterRecovery()
    {
        var rig = new Rig(stage: BuiltInDevices.CreateTranspose(7));
        for (var block = 0; block < 10; block++)
        {
            rig.Emitter.Next = [.. Enumerable.Repeat(PluginEvent.NoteOn(0, 0, 60, 100), 60)];
            rig.Play();
        }

        Assert.True(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
        rig.Emitter.Fail = true;
        for (var block = 0; block < 5; block++)
        {
            rig.Play();
        }

        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.SourceId.Value));
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));

        rig.Emitter.Fail = false;
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 62, 100)];
        rig.Play();
        Assert.True(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
        rig.Emitter.Next = [PluginEvent.NoteOff(0, 0, 62)];
        rig.Play();
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
    }

    [Fact]
    public void RetiredReleases_DoNotClearARecoveredSameKeyNoteAtTheTargetJunction()
    {
        var rig = new Rig();
        for (var block = 0; block < 5; block++)
        {
            rig.Emitter.Next = [.. Enumerable.Repeat(PluginEvent.NoteOn(0, 0, 60, 100), 60)];
            rig.Play();
        }

        Assert.True(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));

        rig.Emitter.Fail = true;
        rig.Play();
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));

        rig.Emitter.Fail = false;
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 60, 100)];
        rig.Play();
        Assert.True(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));

        rig.Emitter.Next = [];
        rig.Play();
        Assert.True(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));

        rig.Emitter.Next = [PluginEvent.NoteOff(0, 0, 60)];
        rig.Play();
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
    }

    [Fact]
    public void ARecoveredSourceFailure_IsRememberedUntilTheExternalRoutePumps()
    {
        using var playback = new PlaybackFixture();
        var output = playback.Outputs[0];
        var sourceId = DeviceId.New();
        var emitter = new Emitter();
        var source = new PluginNode(emitter, "Source", Block);
        var context = new LiveContext(
            Project.CreateNew(),
            DeviceCatalog.BuiltIn,
            new Dictionary<EndpointId, IMidiOutput> { [output.Endpoint.Id] = output },
            _ => null,
            new Dictionary<DeviceId, PluginNode> { [sourceId] = source },
            playback.Engine);
        var plan = new LiveRoutePlan(default, [], LiveTargetKind.External, output.Endpoint, null, sourceId)
        {
            Junctions = [new LiveJunction(sourceId.Value, 0)],
        };
        var runner = LiveRunner.Create(plan, context, new LiveLatencyMeter());
        source.EventOutput.Add(runner.SourceListener!);
        var input = Rig.Silence();
        var rendered = Rig.Silence();

        for (var block = 0; block < 10; block++)
        {
            emitter.Next = [.. Enumerable.Repeat(PluginEvent.NoteOn(0, 0, 60, 100), 60)];
            RenderSource(source, block, input, rendered);
        }

        runner.Pump(TimeSpan.FromSeconds(1), 120);
        runner.Pump(TimeSpan.FromSeconds(1.01), 120);
        Assert.True(runner.Notes.HasHeldNotes(sourceId.Value));

        emitter.Fail = true;
        RenderSource(source, 10, input, rendered);
        emitter.Fail = false;
        for (var block = 11; block < 15; block++)
        {
            emitter.Next = [];
            RenderSource(source, block, input, rendered);
        }

        Assert.True(source.EventOutput.IsAvailable);
        runner.Pump(TimeSpan.FromSeconds(2), 120);

        Assert.False(runner.Notes.HasHeldNotes(sourceId.Value));
    }

    [Fact]
    public void ADelayedHealthyBlock_IsNotReleasedBeforeItIsProcessedAfterSourceFailure()
    {
        var rig = new Rig();
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 60, 100)];
        rig.Play();

        rig.Source.EventOutput.DelayBlocks = 1;
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 60, 100)];
        rig.Play();

        rig.Emitter.Fail = true;
        var delayed = rig.Play();
        Assert.Equal([PluginEventKind.NoteOn], delayed.Select(e => e.Kind));

        var releases = rig.Play();
        Assert.Equal(2, releases.Count(e => e.Kind == PluginEventKind.NoteOff && e.Data1 == 60));
    }

    [Fact]
    public void ARecoveredSourceFailure_PreservesQueuedMidi_AndTracksTheFreshNoteOnly()
    {
        using var playback = new PlaybackFixture();
        var output = playback.Outputs[0];
        var sourceId = DeviceId.New();
        var emitter = new Emitter();
        var source = new PluginNode(emitter, "Source", Block);
        var context = new LiveContext(
            Project.CreateNew(),
            DeviceCatalog.BuiltIn,
            new Dictionary<EndpointId, IMidiOutput> { [output.Endpoint.Id] = output },
            _ => null,
            new Dictionary<DeviceId, PluginNode> { [sourceId] = source },
            playback.Engine);
        var plan = new LiveRoutePlan(default, [], LiveTargetKind.External, output.Endpoint, null, sourceId)
        {
            Junctions = [new LiveJunction(sourceId.Value, 0)],
        };
        var runner = LiveRunner.Create(plan, context, new LiveLatencyMeter());
        source.EventOutput.Add(runner.SourceListener!);
        var input = Rig.Silence();
        var rendered = Rig.Silence();

        for (var block = 0; block < 4; block++)
        {
            emitter.Next = [.. Enumerable.Repeat(PluginEvent.NoteOn(0, 0, 60, 100), 64)];
            RenderSource(source, block, input, rendered);
        }

        runner.Pump(TimeSpan.FromSeconds(1), 120);
        runner.Pump(TimeSpan.FromSeconds(1.01), 120);
        playback.PumpAt(0);
        Assert.True(runner.Notes.HasHeldNotes(sourceId.Value));
        var sentBeforeRecovery = playback.Sent().Count;

        for (var block = 4; block < 8; block++)
        {
            emitter.Next = [.. Enumerable.Repeat(PluginEvent.NoteOn(0, 0, 60, 100), 64)];
            RenderSource(source, block, input, rendered);
        }

        emitter.Fail = true;
        RenderSource(source, 8, input, rendered);
        emitter.Fail = false;
        for (var block = 9; block < 12; block++)
        {
            emitter.Next = [];
            RenderSource(source, block, input, rendered);
        }

        emitter.Next = [PluginEvent.NoteOn(0, 0, 62, 100)];
        RenderSource(source, 12, input, rendered);
        runner.Pump(TimeSpan.FromSeconds(2), 120);
        playback.PumpAt(1);

        var delivered = playback.Sent()
            .Skip(sentBeforeRecovery)
            .Select(message => message[..message.IndexOf('@')])
            .ToArray();
        Assert.Equal(
            Enumerable.Repeat("903C64", 256)
                .Concat(Enumerable.Repeat("803C00", 255))
                .Append("903E64"),
            delivered);
        Assert.True(runner.Notes.HasHeldNotes(sourceId.Value));

        emitter.Next = [PluginEvent.NoteOff(0, 0, 62)];
        RenderSource(source, 13, input, rendered);
        runner.Pump(TimeSpan.FromSeconds(2.01), 120);
        playback.PumpAt(1.01);

        Assert.False(runner.Notes.HasHeldNotes(sourceId.Value));
    }

    private static void RenderSource(PluginNode source, int block, StereoBuffer input, StereoBuffer output) =>
        source.Render(new AudioRenderContext(Block, 48_000, false, block * Block, block == 0), input, output);

    [Fact]
    public void SampleOffsets_ArriveUnchanged_AtSlowTempo_AndAHighRate()
    {
        var rig = new Rig();
        rig.Emitter.Next = [PluginEvent.NoteOn(1, 0, 60, 100), PluginEvent.NoteOn(2, 0, 62, 100), PluginEvent.NoteOn(17, 0, 64, 100)];

        var heard = rig.Play(sampleRate: 96_000, tempo: 60);

        Assert.Equal([1, 2, 17], heard.Select(e => e.SampleOffset));
    }

    [Fact]
    public void OverlappingAndStandaloneNoteOffs_AllReachTheInstrument()
    {
        var rig = new Rig();
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 60, 100), PluginEvent.NoteOn(4, 0, 60, 100)];
        rig.Play();
        Assert.True(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
        rig.Emitter.Next = [PluginEvent.NoteOff(1, 0, 60), PluginEvent.NoteOff(2, 0, 60), PluginEvent.NoteOff(3, 0, 61)];

        var heard = rig.Play();

        Assert.Equal([(60, 1), (60, 2), (61, 3)], heard.Select(e => ((int)e.Data1, e.SampleOffset)));
        Assert.All(heard, e => Assert.Equal(PluginEventKind.NoteOff, e.Kind));
    }

    [Fact]
    public void EveryClass_ReachesTheInstrument_SystemExclusiveIncluded()
    {
        var rig = new Rig();
        Assert.True(PluginEvent.TryCreateSystemExclusive(9, [0xF0, 0x7D, 0x01, 0xF7], out var sysEx));
        rig.Emitter.Next = [PluginEvent.ControlChange(1, 0, 7, 99), PluginEvent.ProgramChange(2, 0, 5), PluginEvent.PitchBend(3, 0, 9000), PluginEvent.ChannelPressure(4, 0, 30), PluginEvent.PolyPressure(5, 0, 60, 20), sysEx];

        var heard = rig.Play();

        Assert.Equal(
            [PluginEventKind.ControlChange, PluginEventKind.ProgramChange, PluginEventKind.PitchBend, PluginEventKind.ChannelPressure, PluginEventKind.PolyPressure, PluginEventKind.SystemExclusive],
            heard.Select(e => e.Kind));
        Assert.Equal([0xF0, 0x7D, 0x01, 0xF7], heard[^1].SystemExclusiveData.ToArray());
        Assert.Equal(9, heard[^1].SampleOffset);
    }

    [Fact]
    public void AKeyHeldAcrossAStop_KeepsSounding_UntilTheSourceEndsIt()
    {
        var rig = new Rig();
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 60, 100)];
        rig.Play(songFrame: 0);

        // The transport stops (and later jumps); the source still renders, and puts out nothing: nothing is released.
        Assert.Empty(rig.Play(playing: false, songFrame: Block));
        Assert.Empty(rig.Play(playing: false, songFrame: 10 * Block, jumped: true));
        Assert.True(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));

        rig.Emitter.Next = [PluginEvent.NoteOff(3, 0, 60)];
        var off = Assert.Single(rig.Play(playing: false, songFrame: 10 * Block));
        Assert.Equal((PluginEventKind.NoteOff, 60, 3), (off.Kind, (int)off.Data1, off.SampleOffset));
    }

    [Fact]
    public void ASourceThatStopsRendering_HasWhatTheRouteSoundsReleased()
    {
        var rig = new Rig();
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 60, 100), PluginEvent.NoteOn(0, 0, 60, 100), PluginEvent.ControlChange(1, 0, 64, 127)];
        rig.Play();

        var released = rig.Play(renderSource: false);

        Assert.Equal([(PluginEventKind.ControlChange, 64), (PluginEventKind.NoteOff, 60), (PluginEventKind.NoteOff, 60)], released.Select(e => (e.Kind, (int)e.Data1)));
        Assert.Empty(rig.Play(renderSource: false));
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
    }

    [Fact]
    public void ADetachedRoute_NeverPlaysWhatTheSourceQueued_AndReleasesWhatItSounds()
    {
        var rig = new Rig();
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 60, 100)];
        rig.Play();

        // The source has handed the route its block (a note-on) when the route is retired, before the instrument renders.
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 72, 100)];
        var context = Rig.Context(48_000, 120, true, Block, false);
        rig.Source.Render(context, Rig.Silence(), Rig.Silence());
        rig.Runner.Detach();
        rig.Target.Render(context, Rig.Silence(), Rig.Silence());

        var off = Assert.Single(rig.Sink.Blocks[^1]);
        Assert.Equal((PluginEventKind.NoteOff, 60), (off.Kind, (int)off.Data1));
        Assert.Empty(rig.Play());
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
    }

    [Fact]
    public void ASustainedSourceThatFails_HasItsPedalAndNotesReleased()
    {
        var rig = new Rig();
        rig.Emitter.Next = [PluginEvent.ControlChange(0, 2, 64, 127), PluginEvent.NoteOn(1, 2, 60, 100)];
        rig.Play();

        rig.Emitter.Fail = true;
        var released = rig.Play();

        Assert.Equal([(PluginEventKind.ControlChange, 64, 0), (PluginEventKind.NoteOff, 60, 0)], released.Select(e => (e.Kind, (int)e.Data1, (int)e.Data2)));
        Assert.All(released, e => Assert.Equal(2, e.Channel));
        Assert.False(rig.Source.NotesHeld);
        Assert.False(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));

        rig.Emitter.Fail = false;
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 2, 62, 100)];
        rig.Play();
        Assert.True(rig.Source.NotesHeld);
        Assert.True(rig.Runner.Notes.HasHeldNotes(rig.TargetId.Value));
    }

    [Fact]
    public void AFullInstrumentBlock_DropsNoteOnsBeforeNoteOffs()
    {
        var rig = new Rig(targetCapacity: 4);
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 60, 100)];
        rig.Play();

        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 61, 100), PluginEvent.NoteOn(0, 0, 62, 100), PluginEvent.NoteOn(0, 0, 63, 100), PluginEvent.NoteOn(0, 0, 64, 100), PluginEvent.NoteOff(5, 0, 60)];
        var heard = rig.Play();

        Assert.Equal(4, heard.Count);
        Assert.Contains(heard, e => e.Kind == PluginEventKind.NoteOff && e.Data1 == 60);
        Assert.True(rig.Runner.Dropped > 0);
    }

    [Fact]
    public void ARouteThatWouldCloseALoop_SendsNothing_AndReleasesWhatItSounded()
    {
        var rig = new Rig();
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 60, 100)];
        rig.Play();

        // The graph found the instrument's audio reaches the source: the route is refused, never delivered a block late.
        rig.Target.LoopingSources = [rig.Source];
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 64, 100)];
        var heard = rig.Play();

        var off = Assert.Single(heard);
        Assert.Equal((PluginEventKind.NoteOff, 60), (off.Kind, (int)off.Data1));
        rig.Emitter.Next = [PluginEvent.NoteOn(0, 0, 65, 100)];
        Assert.Empty(rig.Play());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void APluginEffectThatPutsOutEvents_WithNoInstanceToRun_PutsOutNothing_OthersPassThrough(bool producesEvents, bool heard)
    {
        // ADR 0056: its output replaces its input, so while it cannot run nothing of what it handles goes on (fail-silent).
        var effect = new DeviceDefinition
        {
            Id = new DeviceDefinitionId("plugin:test.arp"),
            Name = "Arp",
            Origin = DeviceOrigin.Plugin,
            Consumes = producesEvents ? SignalKinds.Events : SignalKinds.Audio,
            Produces = producesEvents ? SignalKinds.Events : SignalKinds.Audio,
            Handles = producesEvents ? Bluestone.Domain.Sequencing.EventClass.Transmitted : Bluestone.Domain.Sequencing.EventClass.None,
        };
        var device = DeviceInstance.Create(effect.ToReference());
        var targetId = DeviceId.New();
        var sink = new Sink(64);
        var target = new PluginNode(sink, "Target", Block);
        var context = new LiveContext(Project.CreateNew(), DeviceCatalog.BuiltIn.With(effect), new Dictionary<EndpointId, IMidiOutput>(), _ => null, new Dictionary<DeviceId, PluginNode> { [targetId] = target }, null!);
        var runner = LiveRunner.Create(new LiveRoutePlan(default, [LiveRouteStage.Run(device)], LiveTargetKind.Software, null, targetId), context, new LiveLatencyMeter());
        target.LiveSource = runner;

        runner.Enqueue(Bluestone.Signal.Live.LiveEvent.NoteOn(0, 0, 60, 100), TimeSpan.Zero);
        target.Render(Rig.Context(48_000, 120, false, 0, false), Rig.Silence(), Rig.Silence());

        Assert.Equal(heard, sink.Blocks[^1].Any(e => e.Kind == PluginEventKind.NoteOn && e.Data1 == 60));
    }

    private sealed class Rig
    {
        public Rig(int targetCapacity = 64, DeviceInstance? stage = null)
        {
            var sourceId = SourceId;
            var targetId = TargetId;
            Source = new PluginNode(Emitter, "Source", Block);
            Sink = new Sink(targetCapacity);
            Target = new PluginNode(Sink, "Target", Block);
            var nodes = new Dictionary<DeviceId, PluginNode> { [sourceId] = Source, [targetId] = Target };
            var context = new LiveContext(Project.CreateNew(), DeviceCatalog.BuiltIn, new Dictionary<EndpointId, IMidiOutput>(), _ => null, nodes, null!);
            Runner = LiveRunner.Create(new LiveRoutePlan(default, stage is null ? [] : [LiveRouteStage.Run(stage)], LiveTargetKind.Software, null, targetId, sourceId)
            {
                Junctions = [new LiveJunction(sourceId.Value, 0), new LiveJunction(targetId.Value, stage is null ? 0 : 1)],
            }, context, new LiveLatencyMeter());
            Source.EventOutput.Add(Runner.SourceListener!);
            Target.LiveSource = Runner;
        }

        public Emitter Emitter { get; } = new();

        public DeviceId SourceId { get; } = DeviceId.New();

        public DeviceId TargetId { get; } = DeviceId.New();

        public Guid Input { get; } = Guid.NewGuid();

        public Sink Sink { get; }

        public PluginNode Source { get; }

        public PluginNode Target { get; }

        public LiveRunner Runner { get; }

        public static AudioRenderContext Context(int sampleRate, double tempo, bool playing, long songFrame, bool jumped) =>
            new(Block, sampleRate, playing, songFrame, jumped, tempo);

        public static StereoBuffer Silence() => new(new float[Block], new float[Block]);

        // One block: the source first (when it renders), then the instrument; what the instrument was given.
        public List<PluginEvent> Play(int sampleRate = 48_000, double tempo = 120, bool playing = true, long songFrame = -1, bool jumped = false, bool renderSource = true)
        {
            var frame = songFrame >= 0 ? songFrame : Sink.Blocks.Count * Block;
            var context = Context(sampleRate, tempo, playing, frame, jumped);
            if (renderSource)
            {
                Source.Render(context, Silence(), Silence());
            }

            Target.Render(context, Silence(), Silence());
            return Sink.Blocks[^1];
        }
    }

    private sealed class Emitter : IPluginProcessor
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

    private sealed class Sink(int capacity) : IPluginProcessor
    {
        public event EventHandler<NotificationKind>? Changed
        {
            add { }
            remove { }
        }

        public List<List<PluginEvent>> Blocks { get; } = [];

        public int MaxBlockFrames => Block;

        public int InputChannels => 0;

        public int OutputChannels => 2;

        public int SidechainChannels => 0;

        public int EventCapacity => capacity;

        public int ReportedLatencyFrames => 0;

        public BlockOutcome ProcessBlock(int frames, ReadOnlySpan<float> input, Span<float> output, ReadOnlySpan<PluginEvent> inputEvents, Span<PluginEvent> outputEvents, in TransportState transport, ReadOnlySpan<float> sidechain = default)
        {
            output.Clear();
            Blocks.Add([.. inputEvents.ToArray()]);
            return new BlockOutcome(ProcessOutcome.Processed, 0, false);
        }

        public bool QueueParameterChange(uint parameterId, double normalizedValue, int sampleOffset) => true;
    }
}
