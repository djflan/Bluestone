using Bluestone.Application.Audio;
using Bluestone.Application.Editing;
using Bluestone.Application.Live;
using Bluestone.Application.Sessions;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Profiles;
using Bluestone.Signal;

namespace Bluestone.Tests.Unit.Application;

/// <summary>
/// Live input through the devices on a track's live route to an external instrument (ADR 0035), on a virtual clock.
/// New projects are 960 PPQN at 120 BPM: a beat is 500 ms, an arpeggiator sixteenth 125 ms.
/// </summary>
public sealed class LiveInputTests : IAsyncDisposable
{
    private static readonly TimeSpan Origin = TimeSpan.FromSeconds(10);

    private readonly VirtualClock _clock = new(Origin);
    private readonly LoopbackMidiProvider _provider;
    private readonly EndpointDirectory _directory;
    private readonly ProjectSession _session = new();
    private readonly PlaybackController _controller;
    private readonly LoopbackPort _keys;
    private readonly LoopbackPort _synth;

    public LiveInputTests()
    {
        _provider = new LoopbackMidiProvider(_clock);
        _keys = _provider.CreatePort("Keys", "keys");
        _synth = _provider.CreatePort("Synth", "synth");
        _directory = new EndpointDirectory([_provider]);
        _controller = new PlaybackController(_session, _directory, ProfileCatalog.Empty, _clock, startThread: false);
        _controller.SelectInputs([_keys.InputId]);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DeviceDefinitionLookup Definitions => DeviceCatalog.BuiltIn.Lookup;

    public async ValueTask DisposeAsync()
    {
        await _controller.DisposeAsync();
        _directory.Dispose();
        _provider.Dispose();
    }

    [Fact]
    public async Task Thru_ThroughAnArpeggiator_StepsAtTheTempo_WhileTheKeyIsHeld()
    {
        var track = await TrackWith(BuiltInDevices.CreateArpeggiator(rate: 2));
        _controller.SetThruTrack(track);

        var ons = new List<double>();
        Play(60);
        Record(ons, 0);
        for (var ms = 1; ms <= 500; ms++)
        {
            if (ms == 500)
            {
                Release(60);
            }

            Advance(1);
            Record(ons, ms);
        }

        Advance(200);

        // Sixteenths at 120 BPM: 0, 125, 250, 375 ms; the release at 500 ms ends the phrase.
        Assert.Equal([0.0, 125, 250, 375], ons);
        Assert.Equal(4, Count(0x80, 60));
    }

    [Fact]
    public async Task JunctionTelemetry_FollowsTheArpeggiatorGate_AndDiscardsRetiredRoutes()
    {
        var arp = BuiltInDevices.CreateArpeggiator(rate: 2);
        var track = await TrackWith(arp);
        var input = _session.Project.ChainOf(track)!.Id.Value;
        _controller.SetThruTrack(track);
        Play(60);
        Assert.True(_controller.Live.HasJunctionNotes(input));
        Assert.True(_controller.Live.HasJunctionNotes(arp.Id.Value));
        Advance(70);
        Assert.True(_controller.Live.HasJunctionNotes(input));
        Assert.False(_controller.Live.HasJunctionNotes(arp.Id.Value));
        Advance(60);
        Assert.True(_controller.Live.HasJunctionNotes(arp.Id.Value));

        _controller.Live.ReleaseAll();
        Assert.False(_controller.Live.HasJunctionNotes(input));
        Assert.False(_controller.Live.HasJunctionNotes(arp.Id.Value));
    }

    [Fact]
    public async Task JunctionObservationsFollowAcceptedGraphsAcrossPendingAndRejectedRefreshes()
    {
        var arp = BuiltInDevices.CreateArpeggiator(rate: 2);
        var track = await TrackWith(arp);
        var bypass = BuiltInDevices.CreateTranspose(12) with { IsBypassed = true };
        _controller.Live.CoordinateJunctionUpdatesWithGraph();
        _controller.SetThruTrack(track);
        Play(60);

        Assert.True(_controller.Live.HasJunctionNotes(arp.Id.Value));

        _session.Execute(DeviceCommands.InsertDevice(track, bypass, Definitions));
        await _controller.RefreshAsync(Ct);
        var acceptedGraph = _controller.Live.CaptureJunctions();

        // The refresh updates route plans before the corresponding audio graph is accepted.
        Assert.True(_controller.Live.HasJunctionNotes(arp.Id.Value));
        Assert.False(_controller.Live.HasJunctionNotes(bypass.Id.Value));

        _session.Execute(DeviceCommands.RemoveDevice(bypass.Id, Definitions));
        await _controller.RefreshAsync(Ct);
        var rejectedGraph = _controller.Live.CaptureJunctions();

        // Graph A is accepted after refresh B changed the reused runner again. If B is rejected, A must still
        // control the observations instead of being discarded because the runner already has B's plan.
        _controller.Live.ApplyJunctions(acceptedGraph);
        Assert.True(_controller.Live.HasJunctionNotes(arp.Id.Value));
        Assert.True(_controller.Live.HasJunctionNotes(bypass.Id.Value));

        // B is accepted, so the late A snapshot cannot put its removed junction back.
        _controller.Live.ApplyJunctions(rejectedGraph);
        _controller.Live.ApplyJunctions(acceptedGraph);

        Assert.True(_controller.Live.HasJunctionNotes(arp.Id.Value));
        Assert.False(_controller.Live.HasJunctionNotes(bypass.Id.Value));
    }

    [Fact]
    public async Task LocalRouteNotesRemainAvailableWhenAudioIsOff_WithoutAnActiveAudioMeter()
    {
        var bypass = BuiltInDevices.CreateTranspose(12) with { IsBypassed = true };
        var track = await TrackWith(bypass);
        _controller.SetThruTrack(track);
        using var audio = new AudioPlayback(_controller, _session, _ => null, checkInterval: Timeout.InfiniteTimeSpan, clock: _clock);
        audio.WatchJunctions([bypass.Id.Value]);
        Assert.Null(audio.JunctionMeterOf(bypass.Id.Value));

        Play(60);
        var reading = audio.JunctionMeterOf(bypass.Id.Value);

        Assert.True(reading?.NotesHeld);
        Assert.False(reading?.AudioAvailable);
        var signal = new Bluestone.Presentation.JunctionSignal { CanCarryAudio = true, CanCarryNotes = true };
        signal.Update(reading!.Value.NotesHeld, reading, System.Diagnostics.Stopwatch.GetTimestamp());
        Assert.True(signal.NotesHeld);
        Assert.False(signal.Levels.IsActive);
    }

    [Fact]
    public async Task TheArpeggiator_FollowsTheTempoAtThePlayhead()
    {
        _session.Execute(ProjectCommands.SetTempo(Tick.Zero, Tempo.FromBeatsPerMinute(60)));
        var track = await TrackWith(BuiltInDevices.CreateArpeggiator(rate: 2));
        _controller.SetThruTrack(track);

        var ons = new List<double>();
        Play(60);
        Record(ons, 0);
        for (var ms = 1; ms <= 600; ms++)
        {
            Advance(1);
            Record(ons, ms);
        }

        Assert.Equal([0.0, 250, 500], ons);
    }

    [Fact]
    public async Task Thru_ThroughAnEventFilterAndTranspose_PlaysWhatTheDevicesMakeOfIt()
    {
        var track = await TrackWith(BuiltInDevices.CreateEventFilter(EventClass.Controllers), BuiltInDevices.CreateTranspose(-12));
        _controller.SetThruTrack(track);

        Play(60);
        _keys.Inject([0xB0, 1, 64]);
        Release(60);
        _controller.Engine.Pump();

        Assert.Equal(["90307F", "803040"], _synth.Sent.Select(m => Convert.ToHexString(m.Bytes)));
    }

    [Fact]
    public async Task BypassingADevice_WhileAKeyIsHeld_ReleasesItsNote_AndTheLaterKeyUpSendsNothingStray()
    {
        var transpose = BuiltInDevices.CreateTranspose(12);
        var track = await TrackWith(transpose);
        _controller.SetThruTrack(track);
        Play(60);
        _controller.Engine.Pump();

        _session.Execute(DeviceCommands.SetBypassed(transpose.Id, true, Definitions));
        await _controller.RefreshAsync(Ct);
        _controller.Engine.Pump();
        Release(60);
        _controller.Engine.Pump();

        Assert.Equal(["90487F", "804840"], _synth.Sent.Select(m => Convert.ToHexString(m.Bytes)));
    }

    [Fact]
    public async Task RemovingAnArpeggiator_WhileItPlays_ReleasesTheNoteItIsSounding()
    {
        var arpeggiator = BuiltInDevices.CreateArpeggiator(rate: 0, gate: 1);
        var track = await TrackWith(arpeggiator);
        _controller.SetThruTrack(track);
        Play(64);
        Advance(10);
        Assert.Equal(1, Count(0x90, 64));

        _session.Execute(DeviceCommands.RemoveDevice(arpeggiator.Id, Definitions));
        await _controller.RefreshAsync(Ct);
        _controller.Engine.Pump();

        Assert.Equal(1, Count(0x80, 64));
        Release(64);
        Advance(1000);
        Assert.Equal(1, Count(0x80, 64));
    }

    [Fact]
    public async Task ChangingTheThruTrack_KeepsAReleaseGoingWhereItsNoteWent()
    {
        var other = _provider.CreatePort("Other", "other");
        var first = await TrackWith(BuiltInDevices.CreateTranspose(5));
        var second = AddTrack(other);
        await _controller.RefreshAsync(Ct);
        _controller.SetThruTrack(first);
        Play(60);
        _controller.SetThruTrack(second);
        Release(60);
        _controller.Engine.Pump();

        Assert.Equal(["90417F", "804140"], _synth.Sent.Select(m => Convert.ToHexString(m.Bytes)));
        Assert.Empty(other.Sent);
    }

    [Fact]
    public async Task Panic_ReleasesLiveNotes()
    {
        var track = await TrackWith(BuiltInDevices.CreateTranspose(2));
        _controller.SetThruTrack(track);
        Play(60);
        _controller.Engine.Pump();

        _controller.Panic();
        _controller.Engine.Pump();

        Assert.Contains(_synth.Sent, m => m.Bytes is [0x80, 62, _]);
    }

    [Fact]
    public async Task Audition_PlaysThroughTheArpeggiator()
    {
        var track = await TrackWith(BuiltInDevices.CreateArpeggiator(rate: 2, octaves: 2));
        _controller.Audition(track, new NoteNumber(60), new Velocity(90));
        for (var ms = 0; ms < 300; ms++)
        {
            Advance(1);
        }

        _controller.EndAudition();
        Advance(100);

        Assert.Equal([60, 72, 60], _synth.Sent.Where(m => m.Bytes[0] == 0x90).Select(m => (int)m.Bytes[1]));
        Assert.Equal(Count(0x90, 60) + Count(0x90, 72), Count(0x80, 60) + Count(0x80, 72));
    }

    [Fact]
    public async Task Recording_TakesTheInputBeforeTheDevices()
    {
        var track = await TrackWith(BuiltInDevices.CreateArpeggiator(rate: 2), BuiltInDevices.CreateTranspose(12));
        _controller.SetThruTrack(track);
        await _controller.RecordAsync(track, new RecordOptions(CountInBars: 0), Ct);
        _controller.Engine.Pump();
        Advance(500);
        Play(60);
        Advance(500);
        Release(60);
        Advance(100);
        _controller.Stop();

        // The arpeggiator played four transposed sixteenths live; the take holds the one key that was played.
        Assert.Equal(4, Count(0x90, 72));
        var note = Assert.IsType<NoteEvent>(Assert.Single(_session.Project.Sequence.FindTrack(track)!.ArrangedEvents));
        Assert.Equal((960L, 960L, 60), (note.Position.Value, note.Duration.Value, (int)note.Note.Value));
    }

    [Fact]
    public async Task TheLiveRoute_ReachesTheNearestInstrument_WithTheDevicesOnTheWay()
    {
        var track = await TrackWith(BuiltInDevices.CreateArpeggiator());

        var plan = _controller.Live.PlanOf(track)!;

        Assert.Equal(LiveTargetKind.External, plan.Target);
        Assert.Equal("Synth", plan.Endpoint!.DisplayName);
        Assert.Equal(BuiltInDevices.Arpeggiator.Id, Assert.Single(plan.Stages).Device!.Definition.Id);
    }

    [Fact]
    public async Task HeldNotes_AreCountedPerTrack_UntilReleasedOrPanic()
    {
        var track = await TrackWith(BuiltInDevices.CreateTranspose(12));
        _controller.SetThruTrack(track);
        Assert.False(_controller.Live.HasHeldNotes(track));

        Play(60);
        Play(64);
        Assert.True(_controller.Live.HasHeldNotes(track));
        Release(60);
        Assert.True(_controller.Live.HasHeldNotes(track));
        Play(64, velocity: 0);
        Assert.False(_controller.Live.HasHeldNotes(track));

        Play(67);
        _controller.Live.ReleaseAll();
        Assert.False(_controller.Live.HasHeldNotes(track));
        Assert.False(_controller.Live.HasHeldNotes(TrackId.New()));

        // All Notes Off and All Sound Off release the channel's keys, not another channel's.
        _keys.Inject([0x90, 60, 100]);
        _keys.Inject([0x91, 62, 100]);
        _keys.Inject([0xB0, 123, 0]);
        Assert.True(_controller.Live.HasHeldNotes(track));
        _keys.Inject([0xB1, 120, 0]);
        Assert.False(_controller.Live.HasHeldNotes(track));
    }

    [Fact]
    public async Task AllNotesOff_AfterTheThruTrackChanged_ReleasesTheKeysOnTheTrackTheyWentTo()
    {
        var first = await TrackWith(BuiltInDevices.CreateTranspose(12));
        var second = await TrackWith(BuiltInDevices.CreateTranspose(7));
        _controller.SetThruTrack(first);
        Play(60);
        Assert.True(_controller.Live.HasHeldNotes(first));

        _controller.SetThruTrack(second);
        _keys.Inject([0xB0, 123, 0]);

        Assert.False(_controller.Live.HasHeldNotes(first));
        Assert.False(_controller.Live.HasHeldNotes(second));
    }

    [Fact]
    public async Task AKeysNoteOff_StillReachesItsTrack_AfterAnAllNotesOffThatADeviceFilteredOut()
    {
        var filter = BuiltInDevices.CreateEventFilter(EventClass.Controllers);
        var track = await TrackWith(filter);
        _controller.SetThruTrack(track);
        Play(60);
        _controller.Engine.Pump();
        Assert.Equal(1, Count(0x90, 60));

        _keys.Inject([0xB0, 123, 0]);
        Release(60);
        _controller.Engine.Pump();

        Assert.Equal(1, Count(0x80, 60));
    }

    [Fact]
    public async Task AKeyOnATrackThatCannotPlay_IsHeldUntilItsRelease_FromAKeyboardOrTheScreen()
    {
        // A track with no output: nothing can play its notes.
        var track = Track.Create("Unrouted", TrackRole.Instrument);
        _session.Execute(ProjectCommands.AddTrack(track));
        await _controller.RefreshAsync(Ct);
        _controller.SetThruTrack(track.Id);

        Play(60);
        Assert.True(_controller.Live.HasHeldNotes(track.Id));
        Release(60);
        Assert.False(_controller.Live.HasHeldNotes(track.Id));

        _controller.Audition(track.Id, new NoteNumber(62), new Velocity(100));
        Assert.True(_controller.Live.HasHeldNotes(track.Id));
        _controller.EndAudition();
        Assert.False(_controller.Live.HasHeldNotes(track.Id));
    }

    [Fact]
    public async Task EditingOneLiveRoute_LeavesAnUnchangedRouteOfTheTrackHoldingItsNote()
    {
        // The chain's input goes straight to Bass; the track's output (after the transposer) to Synth.
        var bass = _provider.CreatePort("Bass", "bass");
        var transpose = BuiltInDevices.CreateTranspose(12);
        var track = await TrackWith(transpose);
        var instrument = ExternalInstrument.Create("Bass", new EndpointReference(LoopbackMidiProvider.ProviderId, bass.OutputId.Value, "Bass"));
        _session.Execute(RoutingCommands.AddInstrument(instrument));
        _session.Execute(RoutingCommands.Connect(SignalConnection.Create(SignalKind.Events, SignalNode.ChainInput(_session.Project.ChainOf(track)!.Id), SignalNode.ExternalPart(instrument.Id)), Definitions));
        await _controller.RefreshAsync(Ct);
        _controller.SetThruTrack(track);
        Play(60);
        Advance(1);
        Assert.Single(bass.Sent, m => m.Bytes[0] == 0x90 && m.Bytes[1] == 60);

        // Changing the transposer replaces the Synth route; the Bass route is the same, and its note keeps sounding.
        _session.Execute(DeviceCommands.SetParameter(transpose.Id, BuiltInDevices.TransposeSemitones, BuiltInDevices.Transpose.Parameters[0].ToStored(7)));
        await _controller.RefreshAsync(Ct);
        Advance(1);

        Assert.DoesNotContain(bass.Sent, m => m.Bytes[0] == 0x80 || (m.Bytes[0] == 0x90 && m.Bytes[2] == 0));
        Assert.Equal(1, Count(0x80, 72));
        Release(60);
        Advance(1);
        Assert.Single(bass.Sent, m => m.Bytes[0] == 0x80 && m.Bytes[1] == 60);
    }

    [Fact]
    public async Task LiveInput_ReachesEveryOutputTheTrackIsConnectedTo_AsPlaybackDoes()
    {
        // The track's own output (Synth) and a second connection, from after its transposer, to Bass.
        var bass = _provider.CreatePort("Bass", "bass");
        var transpose = BuiltInDevices.CreateTranspose(12);
        var track = await TrackWith(transpose);
        var instrument = ExternalInstrument.Create("Bass", new EndpointReference(LoopbackMidiProvider.ProviderId, bass.OutputId.Value, "Bass"));
        _session.Execute(RoutingCommands.AddInstrument(instrument));
        _session.Execute(RoutingCommands.Connect(SignalConnection.Create(SignalKind.Events, SignalNode.Device(transpose.Id), SignalNode.ExternalPart(instrument.Id)), Definitions));
        await _controller.RefreshAsync(Ct);
        _controller.SetThruTrack(track);

        Play(60);
        Advance(1);

        Assert.Equal(2, _controller.Live.PlansOf(track).Length);
        Assert.Equal(1, Count(0x90, 72));
        Assert.Single(bass.Sent, m => m.Bytes[0] == 0x90 && m.Bytes[1] == 72);
    }

    [Fact]
    public async Task EquivalentExternalRoutes_DeliverOnce_AndKeepBothJunctionsObservable()
    {
        var bypass = BuiltInDevices.CreateTranspose(12) with { IsBypassed = true };
        var track = await TrackWith(bypass);
        var bass = _provider.CreatePort("Bass", "bass");
        var instrument = ExternalInstrument.Create("Bass", new EndpointReference(LoopbackMidiProvider.ProviderId, bass.OutputId.Value, "Bass"));
        _session.Execute(RoutingCommands.AddInstrument(instrument));
        var chain = _session.Project.ChainOf(track)!;
        foreach (var source in new[] { SignalNode.ChainInput(chain.Id), SignalNode.Device(bypass.Id) })
        {
            _session.Execute(RoutingCommands.Connect(
                SignalConnection.Create(SignalKind.Events, source, SignalNode.ExternalPart(instrument.Id)),
                Definitions));
        }

        await _controller.RefreshAsync(Ct);
        _controller.SetThruTrack(track);
        Play(60);
        Advance(1);

        Assert.Single(bass.Sent, message => message.Bytes[0] == 0x90 && message.Bytes[1] == 60);
        Assert.True(_controller.Live.HasJunctionNotes(chain.Id.Value));
        Assert.True(_controller.Live.HasJunctionNotes(bypass.Id.Value));

        Release(60);
        Advance(1);

        Assert.Single(bass.Sent, message => message.Bytes[0] == 0x80 && message.Bytes[1] == 60);
        Assert.False(_controller.Live.HasJunctionNotes(chain.Id.Value));
        Assert.False(_controller.Live.HasJunctionNotes(bypass.Id.Value));
    }

    [Fact]
    public async Task AddingATransparentJunction_KeepsTheRunnerAndHeldNotes_AndWatchesTheNewPoint()
    {
        var firstBypass = BuiltInDevices.CreateTranspose(12) with { IsBypassed = true };
        var track = await TrackWith(firstBypass);
        var bass = _provider.CreatePort("Bass", "bass");
        var instrument = ExternalInstrument.Create("Bass", new EndpointReference(LoopbackMidiProvider.ProviderId, bass.OutputId.Value, "Bass"));
        _session.Execute(RoutingCommands.AddInstrument(instrument));
        _session.Execute(RoutingCommands.Connect(
            SignalConnection.Create(SignalKind.Events, SignalNode.Track(track), SignalNode.ExternalPart(instrument.Id)),
            Definitions));
        await _controller.RefreshAsync(Ct);
        _controller.SetThruTrack(track);
        Play(60);
        Advance(1);
        Assert.True(_controller.Live.HasJunctionNotes(firstBypass.Id.Value));

        var secondBypass = BuiltInDevices.CreateTranspose(7) with { IsBypassed = true };
        _session.Execute(DeviceCommands.InsertDevice(track, secondBypass, Definitions, 1));
        await _controller.RefreshAsync(Ct);
        Advance(1);

        Assert.DoesNotContain(bass.Sent, message => message.Bytes[0] == 0x80 && message.Bytes[1] == 60);
        Assert.True(_controller.Live.HasJunctionNotes(firstBypass.Id.Value));
        Assert.True(_controller.Live.HasJunctionNotes(secondBypass.Id.Value));

        Release(60);
        Advance(1);

        Assert.Single(bass.Sent, message => message.Bytes[0] == 0x80 && message.Bytes[1] == 60);
        Assert.False(_controller.Live.HasJunctionNotes(firstBypass.Id.Value));
        Assert.False(_controller.Live.HasJunctionNotes(secondBypass.Id.Value));
    }

    private async Task<TrackId> TrackWith(params DeviceInstance[] devices)
    {
        var track = AddTrack(_synth);
        foreach (var device in devices)
        {
            _session.Execute(DeviceCommands.InsertDevice(track, device, Definitions));
        }

        await _controller.RefreshAsync(Ct);
        return track;
    }

    private TrackId AddTrack(LoopbackPort output)
    {
        var track = Track.FromEvents(TrackId.New(), output.Name, []);
        _session.Execute(ProjectCommands.AddTrack(track));
        _session.Execute(ProjectCommands.SetTrackOutput(track.Id, new TrackOutput { Endpoint = new EndpointReference(LoopbackMidiProvider.ProviderId, output.OutputId.Value, output.Name) }));
        return track.Id;
    }

    // Moves the clock, runs the live routes, and sends what they put out.
    private void Advance(double milliseconds)
    {
        _clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
        _controller.Live.Pump();
        _controller.Engine.Pump();
    }

    private void Record(List<double> ons, double at)
    {
        _controller.Engine.Pump();
        while (ons.Count < _synth.Sent.Count(m => m.Bytes[0] == 0x90))
        {
            ons.Add(at);
        }
    }

    private int Count(byte status, int note) => _synth.Sent.Count(m => m.Bytes[0] == status && m.Bytes[1] == note);

    private void Play(int note, int velocity = 127) => _keys.Inject([0x90, (byte)note, (byte)velocity]);

    private void Release(int note) => _keys.Inject([0x80, (byte)note, 0x40]);
}
