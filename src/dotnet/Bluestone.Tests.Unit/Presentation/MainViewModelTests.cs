using Bluestone.Application.Editing;
using Bluestone.Application.Engine;
using Bluestone.Application.Sessions;
using Bluestone.Application.Status;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Engine.Protocol;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Files;
using Bluestone.Midi.Timing;
using Bluestone.Midi.Wire;
using Bluestone.Playback;
using Bluestone.Presentation;
using Bluestone.Profiles;

namespace Bluestone.Tests.Unit.Presentation;

public sealed class MainViewModelTests : IAsyncLifetime
{
    private readonly string _directory = Directory.CreateTempSubdirectory("bluestone-vm-").FullName;
    private readonly VirtualClock _clock = new(TimeSpan.FromSeconds(5));
    private readonly FakeUi _ui = new();
    private readonly LoopbackMidiProvider _provider;
    private readonly EndpointDirectory _directoryOfEndpoints;
    private readonly ProjectSession _session = new();
    private readonly MainViewModel _vm;
    private readonly LoopbackPort _synth;
    private readonly PlaybackController _playback;

    public MainViewModelTests()
    {
        _provider = new LoopbackMidiProvider(_clock);
        _synth = _provider.CreatePort("Synth", "synth");
        _directoryOfEndpoints = new EndpointDirectory([_provider]);
        var catalog = ProfileCatalog.Empty.Add("gm", ProfileLoader.Load("""
            { "format": "bluestone-device-profile", "schemaVersion": 1, "id": "test.gm", "version": "1", "name": "Test GM",
              "notices": ["Not affiliated."],
              "provenance": { "sources": ["t"], "contributors": ["t"], "license": "MIT", "redistributionConfirmed": true, "verification": "unverified" },
              "banks": [ { "id": "main", "name": "Main", "msb": 0, "lsb": 0, "programs": [ { "number": 1, "name": "Piano" } ] } ],
              "sysex": [ { "id": "reset", "name": "Reset", "effect": "reset", "bytes": "F0 7E 7F 09 01 F7" } ],
              "parameterMap": [ { "id": "cutoff", "name": "Filter Cutoff", "kind": "nrpn", "msb": 1, "lsb": 32 } ],
              "initialization": [ { "sysex": "reset" } ] }
            """u8)).Add("transpose", ProfileLoader.Load("""
            { "format": "bluestone-device-profile", "schemaVersion": 1, "id": "bluestone.midi.transpose", "version": "1", "name": "Shares an ID",
              "provenance": { "sources": ["t"], "contributors": ["t"], "license": "MIT", "redistributionConfirmed": true, "verification": "unverified" },
              "banks": [] }
            """u8));
        var playback = new PlaybackController(_session, _directoryOfEndpoints, catalog, _clock, startThread: false);
        _playback = playback;
        _vm = new MainViewModel(_session, playback, _directoryOfEndpoints, _ui, new ImmediateDispatcher());
    }

    public async ValueTask InitializeAsync() => await _vm.InitializeAsync();

    public async ValueTask DisposeAsync()
    {
        await _vm.DisposeAsync();
        _directoryOfEndpoints.Dispose();
        _provider.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private async Task<string> WriteDemoMidiAsync()
    {
        var track = Track.FromEvents(TrackId.New(), "Piano", [new NoteEvent(Tick.Zero, new TickSpan(480), MidiChannel.FromIndex(0), NoteNumber.MiddleC, Velocity.Max)]);
        var path = Path.Combine(_directory, "demo.mid");
        await File.WriteAllBytesAsync(path, SmfWriter.Write(SmfExporter.Export(Sequence.CreateEmpty(new Ppqn(480)).WithTrack(track)).File), TestContext.Current.CancellationToken);
        return path;
    }

    private async Task<TrackViewModel> ImportAsync()
    {
        _ui.NextOpenPath = await WriteDemoMidiAsync();
        await _vm.ImportMidiCommand.ExecuteAsync(null);
        await Settle();
        return Assert.Single(_vm.Tracks);
    }

    private static Task Settle() => Task.Delay(20, TestContext.Current.CancellationToken);

    private void PumpFor(TimeSpan duration)
    {
        var elapsed = TimeSpan.Zero;
        while (elapsed < duration)
        {
            var step = duration - elapsed;
            if (step > TimeSpan.FromMilliseconds(10))
            {
                step = TimeSpan.FromMilliseconds(10);
            }

            _clock.Advance(step);
            _playback.Engine.Pump();
            elapsed += step;
        }
    }

    [Fact]
    public async Task ImportMidi_ShowsTracksAsOfflineUntilRouted()
    {
        var track = await ImportAsync();

        Assert.Equal("demo", _vm.ProjectName);
        Assert.Equal("Piano", track.Name);
        Assert.True(track.IsOffline);
        Assert.Equal("Offline", track.HealthText);
        Assert.Contains(_vm.Messages, m => m.Text.Contains("Choose an output", StringComparison.Ordinal));
        Assert.Same(track, _vm.SelectedTrack);
    }

    [Fact]
    public async Task ChoosingAnOutput_RoutesTheTrackAndIsUndoable()
    {
        var track = await ImportAsync();

        _vm.Selection.Output = _vm.Selection.OutputChoices.Single(o => o.Name == "Synth");
        await Settle();

        Assert.True(track.IsReady);
        Assert.Equal("No profile → Synth", track.RouteText);
        _vm.UndoCommand.Execute(null);
        await Settle();
        Assert.True(_vm.Tracks.Single().IsOffline);
    }

    [Fact]
    public async Task DisconnectedOutput_StaysVisibleAsAPlaceholder()
    {
        var track = await ImportAsync();
        _vm.Selection.Output = _vm.Selection.OutputChoices.Single(o => o.Name == "Synth");
        await Settle();

        _provider.RemovePort("synth");
        await Settle();

        var current = _vm.Tracks.Single();
        Assert.True(current.IsOffline);
        Assert.False(current.Output.IsAvailable);
        Assert.Equal("Synth", current.Output.Name);
        Assert.Equal("Disconnected", current.Output.Detail);
        Assert.Same(_vm.Selection.Output, _vm.Selection.OutputChoices.Last());
        Assert.Equal("Disconnected", _vm.Selection.Output!.Detail);
    }

    [Fact]
    public async Task ChoosingAProfile_OffersItsVoicesAndNotices()
    {
        var track = await ImportAsync();

        var selection = _vm.Selection;
        Assert.False(selection.CanEditVoice);
        selection.Profile = selection.ProfileChoices.Single(p => p.Name == "Test GM");
        await Settle();
        selection.VoiceBank = selection.Banks.Single(b => b.Name == "Main");
        await Settle();

        Assert.True(selection.CanEditVoice);
        Assert.Equal(["Not affiliated."], selection.ProfileNotices);
        Assert.Equal(128, selection.Programs.Count);
        Assert.Equal("1 · Piano", selection.Programs[0].Name);
        Assert.Equal("Program 2", selection.Programs[1].Name);
        Assert.Equal(new ProgramNumber(0), selection.VoiceProgram!.Program);
        Assert.Equal("main", track.Route!.Voice!.BankId);
    }

    [Fact]
    public async Task InstrumentParameters_FromTheProfile_CanBeAutomatedByName()
    {
        var track = await ImportAsync();
        Assert.False(track.HasHardwareParameters);

        _vm.Selection.Output = _vm.Selection.OutputChoices.Single(o => o.Name == "Synth");
        await Settle();
        _vm.Selection.Profile = _vm.Selection.ProfileChoices.Single(p => p.Name == "Test GM");
        await Settle();
        var current = _vm.Tracks.Single();
        var option = Assert.Single(current.HardwareParameters);
        option.Add.Execute(option);
        await Settle();

        Assert.Equal("Filter Cutoff", option.Name);
        Assert.Equal(("A", 1, "cutoff"), (option.Target.Port, option.Target.Channel.Number, option.Target.InstrumentParameter));
        var lane = Assert.Single(_vm.Tracks.Single().Lanes);
        Assert.Equal("Filter Cutoff · ch 1", lane.Name);
        Assert.Equal(option.Target, lane.Target);
        Assert.True(_vm.Tracks.Single().IsAutomationExpanded);
        _vm.UndoCommand.Execute(null);
        await Settle();
        Assert.Empty(_vm.Tracks.Single().Lanes);
    }

    [Fact]
    public async Task MuteAndRename_GoThroughUndoableCommands()
    {
        var track = await ImportAsync();

        track.IsMuted = true;
        track.Name = "Grand";
        await Settle();

        Assert.True(_session.Project.Sequence.Tracks.Single().IsMuted);
        Assert.Equal("Grand", _session.Project.Sequence.Tracks.Single().Name);
        _vm.UndoCommand.Execute(null);
        await Settle();
        Assert.Equal("Piano", _vm.Tracks.Single().Name);
    }

    [Fact]
    public async Task InitializeInstrument_AsksBeforeResetting()
    {
        var track = await ImportAsync();
        _vm.Selection.Output = _vm.Selection.OutputChoices.Single(o => o.Name == "Synth");
        await Settle();
        _vm.Selection.Profile = _vm.Selection.ProfileChoices.Single(p => p.Name == "Test GM");
        await Settle();

        _ui.ConfirmAnswer = false;
        await _vm.InitializeInstrumentCommand.ExecuteAsync(null);
        Assert.Empty(_synth.Sent);
        Assert.Contains("Reset", _ui.LastConfirmTitle, StringComparison.Ordinal);

        _ui.ConfirmAnswer = true;
        await _vm.InitializeInstrumentCommand.ExecuteAsync(null);
        Assert.Single(_synth.Sent);
    }

    [Fact]
    public async Task ToggleLoop_LoopsFourBars_ThenTurnsOffKeepingTheRange()
    {
        await ImportAsync();

        _vm.Loop.ToggleCommand.Execute(null);
        await Settle();
        Assert.True(_vm.Loop.IsEnabled);
        Assert.Equal(new Tick(4 * 4 * 480), _session.Project.Loop.Active!.End);

        _vm.Loop.ToggleCommand.Execute(null);
        await Settle();
        Assert.False(_vm.Loop.IsEnabled);
        Assert.Null(_session.Project.Loop.Active);
        Assert.Equal(new Tick(4 * 4 * 480), _session.Project.Loop.Range!.End);
        Assert.True(_vm.Loop.HasRange);
    }

    [Fact]
    public async Task DeletingATrackWithEvents_RequiresConfirmation()
    {
        await ImportAsync();

        _ui.ConfirmAnswer = false;
        await _vm.DeleteTracksCommand.ExecuteAsync(null);
        Assert.Single(_vm.Tracks);

        _ui.ConfirmAnswer = true;
        await _vm.DeleteTracksCommand.ExecuteAsync(null);
        await Settle();
        Assert.Empty(_vm.Tracks);
    }

    [Fact]
    public async Task DeletingAnEmptyEffectWithIncomingSend_RequiresConfirmation()
    {
        await ImportAsync();
        var source = Track.Create("Send Source", TrackRole.Audio);
        var effect = Track.Create("Empty Effect", TrackRole.Effect);
        var send = SignalConnection.Create(
            Bluestone.Domain.Devices.SignalKind.Audio,
            SignalNode.Track(source.Id),
            SignalNode.Track(effect.Id)) with
        {
            AudioPurpose = AudioRoutePurpose.Send,
        };
        _session.Execute(new Bluestone.Application.Editing.ProjectCommand("Add effect send", project => project with
        {
            Sequence = project.Sequence.WithTrack(source).WithTrack(effect),
            Connections = project.Connections.Add(send),
        }));
        await Settle();
        _vm.Select(_vm.Tracks.Single(track => track.Id == effect.Id));

        _ui.ConfirmAnswer = false;
        await _vm.DeleteTracksCommand.ExecuteAsync(null);

        Assert.Contains("1 incoming send", _ui.LastConfirmMessage, StringComparison.Ordinal);
        Assert.Contains("remove their incoming sends", _ui.LastConfirmMessage, StringComparison.Ordinal);
        Assert.NotNull(_session.Project.Sequence.FindTrack(effect.Id));
        Assert.Contains(send, _session.Project.Connections);

        _ui.ConfirmAnswer = true;
        await _vm.DeleteTracksCommand.ExecuteAsync(null);
        await Settle();

        Assert.Null(_session.Project.Sequence.FindTrack(effect.Id));
        Assert.DoesNotContain(_session.Project.Connections, connection => connection.Id == send.Id);
    }

    [Fact]
    public async Task UnsavedChanges_CancelKeepsTheProject()
    {
        await ImportAsync();
        _ui.SaveChoice = UnsavedChangesChoice.Cancel;

        await _vm.NewProjectCommand.ExecuteAsync(null);

        Assert.Single(_vm.Tracks);
        Assert.False(await _vm.ConfirmCloseAsync());

        _ui.SaveChoice = UnsavedChangesChoice.Discard;
        await _vm.NewProjectCommand.ExecuteAsync(null);
        await Settle();
        Assert.Empty(_vm.Tracks);
    }

    [Fact]
    public async Task SaveAs_WritesTheProjectAndClearsDirty()
    {
        await ImportAsync();
        _ui.NextSavePath = Path.Combine(_directory, "song.bluestone");

        await _vm.SaveCommand.ExecuteAsync(null);
        await Settle();

        Assert.True(File.Exists(_ui.NextSavePath));
        Assert.False(_vm.IsDirty);
        Assert.Equal("demo · Bluestone", _vm.WindowTitle);
    }

    [Fact]
    public async Task OnFrame_FormatsThePlayhead()
    {
        await ImportAsync();
        _vm.SeekTo(480 * 5);
        _vm.Selection.Output = _vm.Selection.OutputChoices.Single(o => o.Name == "Synth");
        var firstBeat = _vm.TransportBeatSegments[0];
        var secondBeat = _vm.TransportBeatSegments[1];
        var firstBeatChanged = false;
        var secondBeatChanged = false;
        firstBeat.PropertyChanged += (_, e) => firstBeatChanged |= e.PropertyName == nameof(TransportBeatSegment.IsCurrent);
        firstBeat.PropertyChanged += (_, e) => firstBeatChanged |= e.PropertyName == nameof(TransportBeatSegment.IsPast);
        secondBeat.PropertyChanged += (_, e) => secondBeatChanged |= e.PropertyName == nameof(TransportBeatSegment.IsCurrent);

        _vm.OnFrame();

        Assert.Equal("2.2.000", _vm.PositionText);
        Assert.Equal("0:02.500", _vm.TimeText);
        Assert.Equal("120.0", _vm.TempoText);
        Assert.Equal("4/4", _vm.MeterText);
        Assert.Equal(4, _vm.TransportBeatCount);
        Assert.Equal(2, _vm.TransportCurrentBeat);
        Assert.False(firstBeat.IsCurrent);
        Assert.True(firstBeat.IsPast);
        Assert.True(secondBeat.IsCurrent);
        Assert.False(secondBeat.IsPast);
        Assert.True(firstBeatChanged);
        Assert.True(secondBeatChanged);
    }

    [Fact]
    public async Task OnFrame_WhenTransportStateDoesNotChange_DoesNotNotifyDerivedTransportProperties()
    {
        await ImportAsync();
        var changed = new HashSet<string>();
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.IsTransportRolling) or nameof(MainViewModel.IsRecordLampLit) or nameof(MainViewModel.PlayButtonText))
            {
                changed.Add(e.PropertyName);
            }
        };

        _vm.OnFrame();

        Assert.Empty(changed);
    }

    [Fact]
    public async Task Recording_DefaultsToNoCountInOrMetronome()
    {
        await ImportAsync();

        Assert.False(_vm.IsCountInEnabled);
        Assert.False(_vm.IsMetronomeEnabled);
        Assert.Equal(MetronomeMode.Off, _playback.Metronome.Mode);

        await _vm.RecordCommand.ExecuteAsync(null);
        _playback.Engine.Pump();
        _vm.OnFrame();

        Assert.True(_vm.IsRecording);
        Assert.False(_vm.IsCountingIn);
        Assert.False(((IAudioMetronome)_playback.Engine).TryGetAudioClick(
            _clock.Now,
            _clock.Now + TimeSpan.FromSeconds(1),
            out _));
    }

    [Fact]
    public async Task OnFrame_CountInAndStop_UpdateDerivedTransportState()
    {
        await ImportAsync();
        _vm.IsCountInEnabled = true;
        _vm.CountInBars = 1;
        var changed = new HashSet<string>();
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.IsTransportRolling) or nameof(MainViewModel.IsRecordLampLit) or nameof(MainViewModel.PlayButtonText))
            {
                changed.Add(e.PropertyName);
            }
        };

        await _vm.RecordCommand.ExecuteAsync(null);
        _playback.Engine.Pump();
        _vm.OnFrame();

        Assert.True(_vm.IsCountingIn);
        Assert.True(_vm.IsTransportRolling);
        Assert.True(_vm.IsRecordLampLit);
        Assert.Equal("Stop", _vm.PlayButtonText);
        Assert.Equal(
            [nameof(MainViewModel.IsRecordLampLit), nameof(MainViewModel.IsTransportRolling), nameof(MainViewModel.PlayButtonText)],
            changed.OrderBy(name => name));

        changed.Clear();
        PumpFor(TimeSpan.FromMilliseconds(2500));
        _vm.OnFrame();
        Assert.True(_vm.IsRecording);
        Assert.False(_vm.IsCountingIn);
        Assert.Equal("1.2.000", _vm.PositionText);

        _playback.Stop();
        _playback.Engine.Pump();
        _vm.OnFrame();

        Assert.False(_vm.IsTransportRolling);
        Assert.False(_vm.IsRecordLampLit);
        Assert.Equal("Play", _vm.PlayButtonText);
        Assert.Equal(
            [nameof(MainViewModel.IsRecordLampLit), nameof(MainViewModel.IsTransportRolling), nameof(MainViewModel.PlayButtonText)],
            changed.OrderBy(name => name));
    }

    [Fact]
    public async Task OnFrame_FirstCountInDisplay_UsesTheAppliedStartAfterAFrameDelay()
    {
        await ImportAsync();
        _vm.IsCountInEnabled = true;
        _vm.CountInBars = 1;

        await _vm.RecordCommand.ExecuteAsync(null);
        _playback.Engine.Pump();
        _clock.Advance(TimeSpan.FromMilliseconds(750));
        _playback.Engine.Pump();
        _vm.OnFrame();

        Assert.True(_vm.IsCountingIn);
        Assert.Equal("1.2.240", _vm.PositionText);
        Assert.Equal(0, _vm.PlayheadTick);
    }

    [Fact]
    public async Task RecordAfterEngineReadiness_UsesTempoAndMeterAvailableAfterTheWait()
    {
        using var endpoints = new EndpointDirectory([]);
        var session = new ProjectSession();
        session.Execute(ProjectCommands.AddTrack(Track.Create("Keys", TrackRole.Instrument)));
        var supervisor = new EngineSupervisor(new EngineSupervisorOptions(), new ActivityLog());
        var planDirectory = Path.Combine(Path.GetTempPath(), $"bluestone-count-in-{Guid.NewGuid():N}");
        var engine = new EnginePlayback(supervisor, new EnginePlaybackOptions { PlanDirectory = planDirectory });
        var playback = new PlaybackController(session, endpoints, ProfileCatalog.Empty, engine, startLiveThread: false);
        var vm = new MainViewModel(session, playback, endpoints, new FakeUi(), new ImmediateDispatcher());

        try
        {
            await vm.InitializeAsync();
            vm.Select(Assert.Single(vm.Tracks));
            vm.IsCountInEnabled = true;
            vm.CountInBars = 2;
            vm.CountToDownbeat = true;

            var record = vm.RecordCommand.ExecuteAsync(null);
            Assert.False(record.IsCompleted);

            vm.CommitTempo("60");
            vm.CommitMeter("3/8");
            Assert.Equal(60, session.Project.Sequence.TempoMap.TempoAt(Tick.Zero).BeatsPerMinute);
            Assert.Equal(new TimeSignature(3, 8), session.Project.Sequence.MeterMap.SignatureAt(Tick.Zero));

            var link = new RecordingEngineLink();
            ((IEngineClient)engine).Connected(link, restarted: false);
            await record;

            var play = Assert.Single(link.Sent.OfType<TransportPlay>());
            Assert.NotNull(play.CountIn);
            Assert.Equal(TimeSpan.FromSeconds(3).Ticks, play.CountIn.Duration);
            Assert.Equal(6, play.CountIn.Clicks.Length);

            var countInUntil = engine.Clock.Now + TimeSpan.FromSeconds(1.9);
            ((IEngineClient)engine).Received(link, new TransportStatus(
                true,
                0,
                0,
                countInUntil.Ticks,
                default,
                default,
                play.Sequence));
            vm.OnFrame();

            Assert.True(vm.IsCountingIn);
            Assert.Equal(3, vm.TransportBeatCount);
            Assert.StartsWith("2.", vm.PositionText);
        }
        finally
        {
            await vm.DisposeAsync();
            engine.Dispose();
            await supervisor.DisposeAsync();
            if (Directory.Exists(planDirectory))
            {
                Directory.Delete(planDirectory, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnFrame_CountInAdvancesDisplayedBeatsAndPulsesWithoutMovingThePlayhead(bool countToDownbeat)
    {
        await ImportAsync();
        _vm.IsCountInEnabled = true;
        _vm.CountInBars = 2;
        _vm.CountToDownbeat = countToDownbeat;
        _vm.SeekTo((480 * 5) + 120);
        _playback.Engine.Pump();
        _vm.OnFrame();
        var playhead = _vm.PlayheadTick;
        Assert.Equal("2.2.120", _vm.PositionText);

        await _vm.RecordCommand.ExecuteAsync(null);
        _playback.Engine.Pump();
        _vm.OnFrame();

        Assert.True(_vm.IsCountingIn);
        Assert.Equal(1, _vm.TransportCurrentBeat);
        Assert.Equal(countToDownbeat ? "2.1.000" : "1.1.000", _vm.PositionText);
        var previousPulse = _vm.TransportBeatSegments[0].Pulse;

        _vm.CountInBars = 16;
        _clock.Advance(TimeSpan.FromMilliseconds(250));
        _vm.OnFrame();
        Assert.Equal(countToDownbeat ? "2.1.240" : "1.1.240", _vm.PositionText);
        Assert.Equal(playhead, _vm.PlayheadTick);

        var beatIndex = 0;
        foreach (var beat in new[] { 2, 3, 4, 1, 2 })
        {
            _clock.Advance(TimeSpan.FromMilliseconds(beatIndex == 0 ? 250 : 500));
            _vm.OnFrame();

            Assert.True(_vm.IsCountingIn);
            Assert.Equal(beat, _vm.TransportCurrentBeat);
            var barIndex = ++beatIndex / 4;
            Assert.Equal($"{(countToDownbeat ? 2 - barIndex : barIndex + 1)}.{beat}.000", _vm.PositionText);
            Assert.True(_vm.TransportBeatSegments[beat - 1].IsCurrent);
            Assert.True(_vm.TransportBeatSegments[beat - 1].Pulse > previousPulse);
            Assert.Equal(playhead, _vm.PlayheadTick);
            previousPulse = _vm.TransportBeatSegments[beat - 1].Pulse;
        }

        await _vm.PlayPauseCommand.ExecuteAsync(null);
        _playback.Engine.Pump();
        _vm.OnFrame();
        Assert.False(_vm.IsCountingIn);
        Assert.Equal("2.2.120", _vm.PositionText);
    }

    [Fact]
    public async Task OnFrame_CountInKeepsItsStartGridAndRestartsItsDisplayPhase()
    {
        await ImportAsync();
        _vm.IsCountInEnabled = true;
        _vm.CountInBars = 2;
        _vm.CountToDownbeat = true;
        await _vm.RecordCommand.ExecuteAsync(null);
        _playback.Engine.Pump();
        _vm.OnFrame();

        _clock.Advance(TimeSpan.FromMilliseconds(500));
        _vm.OnFrame();
        Assert.Equal(2, _vm.TransportCurrentBeat);
        Assert.Equal("2.2.000", _vm.PositionText);

        _vm.CommitTempo("60");
        _vm.CommitMeter("3/8");
        _vm.OnFrame();
        Assert.True(_vm.IsCountingIn);
        Assert.Equal(4, _vm.TransportBeatCount);
        Assert.Equal(2, _vm.TransportCurrentBeat);
        Assert.Equal(4, _vm.TransportBeatSegments.Count);

        _clock.Advance(TimeSpan.FromMilliseconds(1000));
        _vm.OnFrame();
        Assert.Equal(4, _vm.TransportCurrentBeat);
        Assert.Equal("2.4.000", _vm.PositionText);
        Assert.True(_vm.TransportBeatSegments[3].IsCurrent);

        await _vm.PlayPauseCommand.ExecuteAsync(null);
        _playback.Engine.Pump();
        _clock.Advance(TimeSpan.FromMilliseconds(250));
        _vm.CountInBars = 3;
        await _vm.RecordCommand.ExecuteAsync(null);
        _playback.Engine.Pump();
        _vm.OnFrame();

        Assert.True(_vm.IsCountingIn);
        Assert.Equal(3, _vm.TransportBeatCount);
        Assert.Equal(1, _vm.TransportCurrentBeat);
        Assert.Equal("3.1.000", _vm.PositionText);

        _clock.Advance(TimeSpan.FromMilliseconds(250));
        _vm.OnFrame();
        Assert.Equal("3.1.120", _vm.PositionText);
    }

    [Theory]
    [InlineData(50, false)]
    [InlineData(60, true)]
    public async Task OnFrame_ShortLoopWrapsBetweenFrames_RetriggerTheBeatPulse(int elapsedMilliseconds, bool positionAdvances)
    {
        await ImportAsync();
        _vm.Display.BeatLamps = BeatLampStyle.Flash;
        _vm.Loop.SetRange(new TickRange(Tick.Zero, new Tick(24)), enable: true);
        await _vm.PlayPauseCommand.ExecuteAsync(null);
        _playback.Engine.Pump();
        _vm.OnFrame();

        var beat = _vm.TransportBeatSegments[0];
        var initialPulse = beat.Pulse;
        PumpFor(TimeSpan.FromMilliseconds(10));
        _vm.OnFrame();
        Assert.True(_vm.IsTransportRolling);
        Assert.Equal(0, _playback.Engine.LoopWraps);
        Assert.Equal(initialPulse, beat.Pulse);
        var previousPosition = _playback.Engine.Position.Value;

        PumpFor(TimeSpan.FromMilliseconds(elapsedMilliseconds));
        Assert.True(_playback.Engine.LoopWraps >= 2);
        Assert.True(_playback.Engine.Position.Value >= previousPosition);
        Assert.Equal(positionAdvances, _playback.Engine.Position.Value > previousPosition);
        _vm.OnFrame();

        Assert.True(beat.IsCurrent);
        Assert.True(beat.Pulse > initialPulse);
        var nextPulse = beat.Pulse;
        _vm.OnFrame();
        Assert.Equal(nextPulse, beat.Pulse);
    }

    [Fact]
    public async Task OnFrame_ReportsBeatWithinTheActiveMeter()
    {
        await ImportAsync();
        _vm.CommitMeter("3/4");
        _vm.SeekTo(480 * 2);
        var originalFirstBeat = _vm.TransportBeatSegments[0];
        var collectionChanged = false;
        ((System.Collections.Specialized.INotifyCollectionChanged)_vm.TransportBeatSegments).CollectionChanged += (_, _) => collectionChanged = true;

        _vm.OnFrame();

        Assert.Equal("1.3.000", _vm.PositionText);
        Assert.Equal(3, _vm.TransportBeatCount);
        Assert.Equal(3, _vm.TransportCurrentBeat);
        Assert.Equal([1, 2, 3], _vm.TransportBeatSegments.Select(segment => segment.BeatNumber));
        Assert.Equal([false, false, true], _vm.TransportBeatSegments.Select(segment => segment.IsCurrent));
        Assert.Equal([true, true, false], _vm.TransportBeatSegments.Select(segment => segment.IsPast));
        Assert.NotSame(originalFirstBeat, _vm.TransportBeatSegments[0]);
        Assert.True(collectionChanged);
    }

    [Fact]
    public async Task OnFrame_WithWideMeter_KeepsBeatCountAndCapsDisplaySegments()
    {
        await ImportAsync();
        _vm.CommitMeter("32/16");
        _vm.SeekTo(120 * 15L);

        _vm.OnFrame();

        Assert.Equal(32, _vm.TransportBeatCount);
        Assert.Equal(16, _vm.TransportCurrentBeat);
        Assert.Equal(16, _vm.TransportBeatSegments.Count);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16], _vm.TransportBeatSegments.Select(segment => segment.BeatNumber));
        Assert.Equal([true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, false], _vm.TransportBeatSegments.Select(segment => segment.IsPast));
        Assert.Equal([false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, true], _vm.TransportBeatSegments.Select(segment => segment.IsCurrent));

        _vm.SeekTo(120 * 19L);
        _vm.OnFrame();

        Assert.Equal(20, _vm.TransportCurrentBeat);
        Assert.Equal(16, _vm.TransportBeatSegments.Count);
        Assert.All(_vm.TransportBeatSegments, segment => Assert.True(segment.IsPast));
        Assert.All(_vm.TransportBeatSegments, segment => Assert.False(segment.IsCurrent));
    }

    [Fact]
    public async Task LoopRangeText_ShowsFourDigitBars()
    {
        await ImportAsync();
        var meter = _session.Project.Sequence.MeterMap;
        Assert.True(meter.TryGetTick(new BarBeatTick(1000, 1, 0), out var start));
        Assert.True(meter.TryGetTick(new BarBeatTick(1008, 1, 0), out var end));

        _vm.Loop.SetRange(new TickRange(start, end), enable: true);
        await Settle();

        Assert.Equal("1000-1008", _vm.Loop.RangeText);
        Assert.Equal(new TickRange(start, end), _session.Project.Loop.Range);

        _vm.UndoCommand.Execute(null);
        await Settle();
        Assert.Null(_session.Project.Loop.Range);
        Assert.Equal(ArrangerLoopViewModel.NoRange, _vm.Loop.RangeText);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(16, 16)]
    [InlineData(17, 16)]
    public async Task CountInBars_StayBetweenOneAndSixteen(int requested, int expected)
    {
        await ImportAsync();
        _vm.CountInBars = requested;
        Assert.Equal(expected, _vm.CountInBars);
        Assert.Equal(Enumerable.Range(1, 16), _vm.CountInBarChoices);
    }

    [Fact]
    public void NotesAt_LightsTheNotesSoundingAtTheTick()
    {
        static NoteEvent Note(long start, long length, int pitch) =>
            new(new Tick(start), new TickSpan(length), MidiChannel.FromIndex(0), new NoteNumber(pitch), Velocity.Max);
        var track = Track.FromEvents(TrackId.New(), "Piano", [Note(0, 960, 36), Note(0, 480, 60), Note(480, 480, 64), Note(960, 480, 127)]);

        Assert.Equal((UInt128.One << 36) | (UInt128.One << 60), MainViewModel.NotesAt(track, 0));
        Assert.Equal((UInt128.One << 36) | (UInt128.One << 64), MainViewModel.NotesAt(track, 480));
        Assert.Equal(UInt128.One << 127, MainViewModel.NotesAt(track, 960));
        Assert.Equal(UInt128.Zero, MainViewModel.NotesAt(track, 1440));
    }

    private async Task<List<TrackViewModel>> ThreeTracksAsync()
    {
        await ImportAsync();
        _vm.AddTrackCommand.Execute(null);
        _vm.AddTrackCommand.Execute(null);
        await Settle();
        return [.. _vm.Tracks];
    }

    [Fact]
    public async Task MultiSelection_ShowsMixedValuesAndAppliesChangesToAllInOneUndo()
    {
        var tracks = await ThreeTracksAsync();
        _vm.Select(tracks[0]);
        _vm.Selection.Output = _vm.Selection.OutputChoices.Single(o => o.Name == "Synth");
        await Settle();

        _vm.SelectAllTracksCommand.Execute(null);
        Assert.Equal("3 tracks", _vm.Selection.Title);
        Assert.True(_vm.Selection.Output!.IsMixed);

        _vm.Selection.Output = _vm.Selection.OutputChoices.Single(o => o.Name == "Synth");
        _vm.Selection.Channel = _vm.Selection.ChannelChoices.Single(c => c.Channel?.Number == 5);
        _vm.Selection.Transpose = 7;
        await Settle();

        Assert.All(_vm.Tracks, t => Assert.True(t.IsReady));
        Assert.All(_session.Project.Sequence.Tracks.Select(t => TrackOutputs.Read(_session.Project, t.Id)), r => Assert.Equal((5, 7), (r.Channel!.Value.Number, r.Transpose)));
        Assert.Equal("Transpose (3 Tracks)", _session.History.UndoLabel);

        _vm.UndoCommand.Execute(null);
        await Settle();
        Assert.Equal(0, _vm.Selection.Transpose);
        Assert.Equal(5, _vm.Selection.Channel!.Channel!.Value.Number);
    }

    [Fact]
    public async Task MultiSelection_WithDifferentProfiles_DisablesVoice()
    {
        var tracks = await ThreeTracksAsync();
        _vm.Select(tracks[0]);
        _vm.Selection.Profile = _vm.Selection.ProfileChoices.Single(p => p.Name == "Test GM");
        await Settle();

        _vm.SelectAllTracksCommand.Execute(null);

        Assert.True(_vm.Selection.Profile!.IsMixed);
        Assert.False(_vm.Selection.CanEditVoice);
        Assert.Contains("same installed profile", _vm.Selection.VoiceHint, StringComparison.Ordinal);
        Assert.False(_vm.Selection.CanInitialize);
    }

    [Fact]
    public async Task ToggleMuteAndSolo_ActOnTheSelection()
    {
        var tracks = await ThreeTracksAsync();
        _vm.Select(tracks[0]);
        _vm.SelectedTracks.Add(tracks[1]);

        _vm.ToggleMuteCommand.Execute(null);
        await Settle();
        Assert.Equal([true, true, false], _vm.Tracks.Select(t => t.IsMuted));

        _vm.ToggleMuteCommand.Execute(null);
        _vm.ToggleSoloCommand.Execute(null);
        await Settle();
        Assert.All(_vm.Tracks, t => Assert.False(t.IsMuted));
        Assert.Equal([true, true, false], _vm.Tracks.Select(t => t.IsSoloed));
    }

    [Fact]
    public async Task DeleteAndDuplicate_ActOnTheSelection()
    {
        var tracks = await ThreeTracksAsync();
        _vm.Select(tracks[1]);
        _vm.SelectedTracks.Add(tracks[2]);

        _vm.DuplicateTracksCommand.Execute(null);
        await Settle();
        Assert.Equal(["Piano", "Track 2", "Track 2 copy", "Track 3", "Track 3 copy"], _vm.Tracks.Select(t => t.Name));

        _vm.Select(_vm.Tracks[0]);
        _vm.SelectedTracks.Add(_vm.Tracks[1]);
        await _vm.DeleteTracksCommand.ExecuteAsync(null);
        await Settle();
        Assert.Equal(["Track 2 copy", "Track 3", "Track 3 copy"], _vm.Tracks.Select(t => t.Name));
        Assert.Contains("2 tracks", _ui.LastConfirmMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SelectAdjacent_MovesOrExtendsTheSelection()
    {
        var tracks = await ThreeTracksAsync();
        _vm.Select(tracks[0]);

        _vm.SelectAdjacent(1, extend: false);
        Assert.Equal([tracks[1]], _vm.SelectedTracks);
        _vm.SelectAdjacent(1, extend: true);
        Assert.Equal([tracks[1], tracks[2]], _vm.SelectedTracks);
        _vm.SelectAdjacent(5, extend: false);
        Assert.Equal([tracks[2]], _vm.SelectedTracks);
    }

    [Fact]
    public async Task BarNavigation_MovesByWholeBars()
    {
        await ImportAsync();
        _vm.SeekTo(1920 + 100);

        _vm.PreviousBarCommand.Execute(null);
        Assert.Equal(1920, _vm.PlayheadTick);
        _vm.PreviousBarCommand.Execute(null);
        Assert.Equal(0, _vm.PlayheadTick);
        _vm.NextBarCommand.Execute(null);
        _vm.NextBarCommand.Execute(null);
        Assert.Equal(3840, _vm.PlayheadTick);
        // The end of the song is the end of its last clip, on the bar line after the last note.
        _vm.GoToEndCommand.Execute(null);
        Assert.Equal(1920, _vm.PlayheadTick);
    }

    [Theory]
    [InlineData("song.bluestone", true)]
    [InlineData("SONG.MID", true)]
    [InlineData("tune.midi", true)]
    [InlineData("notes.txt", false)]
    [InlineData("noextension", false)]
    public void CanOpenFile_AcceptsProjectsAndMidiFiles(string path, bool expected) =>
        Assert.Equal(expected, MainViewModel.CanOpenFile(path));

    [Fact]
    public async Task DroppedMidiFile_IsImported()
    {
        await _vm.OpenFileAsync(await WriteDemoMidiAsync());
        await Settle();

        Assert.Equal("Piano", Assert.Single(_vm.Tracks).Name);
    }

    [Fact]
    public async Task DroppedProject_IsOpenedAfterAskingAboutUnsavedChanges()
    {
        await ImportAsync();
        var path = Path.Combine(_directory, "dropped.bluestone");
        await new ProjectSession().SaveAsync(path, TestContext.Current.CancellationToken);

        _ui.SaveChoice = UnsavedChangesChoice.Cancel;
        await _vm.OpenFileAsync(path);
        Assert.Single(_vm.Tracks);

        _ui.SaveChoice = UnsavedChangesChoice.Discard;
        await _vm.OpenFileAsync(path);
        await Settle();
        Assert.Empty(_vm.Tracks);
        Assert.Equal("Untitled", _vm.ProjectName);
    }

    [Fact]
    public async Task DroppedUnsupportedFile_IsExplained()
    {
        await _vm.OpenFileAsync(Path.Combine(_directory, "readme.txt"));

        Assert.Contains(_vm.Messages, m => m.Severity == MessageSeverity.Warning && m.Text.Contains("not a Bluestone project or MIDI file", StringComparison.Ordinal));
    }

    [Fact]
    public void Zoom_StepsAndStaysInRange()
    {
        _vm.ZoomInCommand.Execute(null);
        Assert.Equal(50, _vm.Zoom, precision: 6);
        _vm.ZoomOutCommand.Execute(null);
        Assert.Equal(40, _vm.Zoom, precision: 6);

        _vm.ZoomBy(1000);
        Assert.Equal(MainViewModel.MaxZoom, _vm.Zoom);
        _vm.Zoom = 0;
        Assert.Equal(MainViewModel.MinZoom, _vm.Zoom);
    }

    [Fact]
    public async Task Errors_AreReportedAsMessagesNotThrown()
    {
        var bad = Path.Combine(_directory, "broken.mid");
        await File.WriteAllTextAsync(bad, "not midi", TestContext.Current.CancellationToken);
        _ui.NextOpenPath = bad;

        await _vm.ImportMidiCommand.ExecuteAsync(null);

        Assert.Contains(_vm.Messages, m => m.Severity == MessageSeverity.Error && m.Source == "Import");
    }

    [Fact]
    public async Task StatusLine_ShowsTheNewestActivity_ThenTheLatestMessage()
    {
        _vm.AddMessage(MessageSeverity.Info, "Test", "Earlier message.");
        Assert.Equal(("Earlier message.", false), (_vm.StatusText, _vm.IsWorking));

        var scan = _vm.Activities.Begin("Plugins", "Scanning plugins…");
        var open = _vm.Activities.Begin("Open", "Opening song.bluestone…");
        await Settle();
        Assert.Equal(("Opening song.bluestone… (and 1 more)", true), (_vm.StatusText, _vm.IsWorking));

        open.Complete();
        await Settle();
        Assert.Equal("Scanning plugins…", _vm.StatusText);

        scan.Fail("A scanner process crashed.");
        await Settle();
        Assert.False(_vm.IsWorking);
        Assert.Equal("Scanning plugins failed: A scanner process crashed.", _vm.StatusText);
        Assert.Equal(MessageSeverity.Error, _vm.Messages[^1].Severity);
        Assert.Contains(_vm.Messages, m => m.Source == "Open" && m.Text.StartsWith("Opening song.bluestone finished (", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StatusLine_ShowsProgress_WhenTheActivityKnowsIt()
    {
        var activity = _vm.Activities.Begin("Export", "Exporting…");
        await Task.Delay(ActivityLog.ReportInterval + TimeSpan.FromMilliseconds(20), TestContext.Current.CancellationToken);

        activity.Report("Exporting…", 0.4);
        await Settle();

        Assert.Equal("Exporting… (40%)", _vm.StatusText);
        activity.Complete();
    }

    [Fact]
    public async Task SaveImportAndFailures_AreRecordedAsActivities()
    {
        await ImportAsync();
        _ui.NextSavePath = Path.Combine(_directory, "song.bluestone");
        await _vm.SaveCommand.ExecuteAsync(null);

        var bad = Path.Combine(_directory, "broken.mid");
        await File.WriteAllTextAsync(bad, "not midi", TestContext.Current.CancellationToken);
        _ui.NextOpenPath = bad;
        await _vm.ImportMidiCommand.ExecuteAsync(null);
        await Settle();

        Assert.Contains(_vm.Messages, m => m.Source == "Import" && m.Text.StartsWith("Imported demo.mid with 1 tracks", StringComparison.Ordinal));
        Assert.Contains(_vm.Messages, m => m.Source == "Save" && m.Text.StartsWith("Saving song.bluestone finished (", StringComparison.Ordinal));
        var failed = Assert.Single(_vm.Messages, m => m.Severity == MessageSeverity.Error);
        Assert.StartsWith("Importing broken.mid failed: ", failed.Text, StringComparison.Ordinal);
        Assert.Empty(_vm.Activities.Running);
        Assert.False(_vm.IsWorking);
    }

    [Fact]
    public void BrowserSelection_DoesNotJumpToADeviceThatSharesAProfilesId()
    {
        var browser = _vm.Browser;
        browser.ShowCategory(BrowserCategory.Hardware);
        browser.SelectedItem = browser.Items.Single(i => i.Name == "Shares an ID");

        browser.ShowCategory(BrowserCategory.All);

        Assert.Contains(browser.Items, i => i.Kind == BrowserItemKind.Device && i.Key == "bluestone.midi.transpose");
        Assert.Null(browser.SelectedItem);
    }

    [Fact]
    public void Browser_KeepsItsItems_WhenAnEditChangesNothingItShows()
    {
        var browser = _vm.Browser;
        var selected = browser.SelectedItem = browser.Items.First(i => i.Kind == BrowserItemKind.Device);
        var before = browser.Items.ToList();
        var changes = 0;
        browser.Items.CollectionChanged += (_, _) => changes++;

        _session.Execute(new ProjectCommand("Rename Project", p => p with { Name = "Renamed" }));

        Assert.Equal("Renamed", _vm.ProjectName);
        Assert.Equal(0, changes);
        Assert.Equal(before.Count, browser.Items.Count);
        Assert.All(before.Zip(browser.Items), pair => Assert.Same(pair.First, pair.Second));
        Assert.Same(selected, browser.SelectedItem);
    }

    [Fact]
    public void Browser_ReplacesAnItem_WhoseRackChanged_AndKeepsItSelected()
    {
        var browser = _vm.Browser;
        var rack = DeviceChain.Create(ChainOwner.Rack, "Shared");
        _session.Execute(DeviceCommands.AddRack(rack));
        browser.ShowCategory(BrowserCategory.Racks);
        var item = browser.SelectedItem = Assert.Single(browser.Items);

        _session.Execute(DeviceCommands.RenameChain(rack.Id, "Drums Bus"));

        var renamed = Assert.Single(browser.Items);
        Assert.NotSame(item, renamed);
        Assert.Equal(("Drums Bus", rack.Id.Value.ToString()), (renamed.Name, renamed.Key));
        Assert.Same(renamed, browser.SelectedItem);
    }

    /// <summary>Inserts a device into the active Device View, as Return in the Browser does.</summary>
    private void AddDevice(string name) =>
        Assert.True(_vm.Browser.InsertIntoActive(_vm.Browser.Items.Single(i => i.Name == name)));

    private async Task<(TrackViewModel First, TrackViewModel Second)> TwoTracksAsync()
    {
        var first = await ImportAsync();
        _session.Execute(Bluestone.Application.Editing.ProjectCommands.AddTrack(Track.FromEvents(TrackId.New(), "Strings", [new NoteEvent(Tick.Zero, new TickSpan(480), MidiChannel.FromIndex(1), NoteNumber.MiddleC, Velocity.Max)])));
        await Settle();
        _vm.Select(first);
        await Settle();
        return (first, _vm.Tracks[1]);
    }

    [Fact]
    public async Task TheDeviceView_AddsReordersBypassesAndEditsDevices_ThroughTheProject()
    {
        var track = await ImportAsync();
        var strip = _vm.DeviceView!;
        Assert.True(strip.HasChain);
        Assert.True(strip.IsEmpty);

        AddDevice("Transpose");
        AddDevice("Arpeggiator");
        await Settle();

        Assert.Equal(["Transpose", "Arpeggiator"], strip.Devices.Select(d => d.Name));
        var transpose = strip.Devices[0];
        transpose.Parameters.Single(p => p.Name == "Semitones").Value = 12;
        strip.Devices[1].MoveLeftCommand.Execute(null);
        await Settle();

        Assert.Equal(["Arpeggiator", "Transpose"], strip.Devices.Select(d => d.Name));
        Assert.Equal(12, TrackOutputs.Read(_session.Project, track.Id).Transpose);
        Assert.Equal(12m, _vm.Selection.Transpose);

        strip.Devices[0].IsBypassed = true;
        await Settle();
        Assert.True(_session.Project.ChainOf(track.Id)!.Devices[0].IsBypassed);
        Assert.Equal("Bypassed", strip.Devices[0].Status);

        strip.Devices[0].RemoveCommand.Execute(null);
        await Settle();
        Assert.Equal(["Transpose"], strip.Devices.Select(d => d.Name));
        _vm.UndoCommand.Execute(null);
        await Settle();
        Assert.Equal(2, strip.Devices.Count);
    }

    [Fact]
    public async Task RouteOutput_OpensTheRoutingInspector_AndTheJunctionAfterTheDeviceShowsWhereItSends()
    {
        var (first, second) = await TwoTracksAsync();
        var strip = _vm.DeviceView!;
        AddDevice("Arpeggiator");
        await Settle();
        var shown = false;
        _vm.Connections.ShowRequested += (_, _) => shown = true;

        strip.Devices[0].ShowRoutingCommand.Execute(null);
        _vm.Connections.Destination = _vm.Connections.Destinations.Single(d => d.Name == "Track: Strings");
        _vm.Connections.ConnectCommand.Execute(null);
        await Settle();

        Assert.True(shown);
        Assert.Equal("After Arpeggiator", _vm.Connections.Source!.Name);
        Assert.Equal("track \"Strings\"", strip.Devices[0].Output.Routes);
        Assert.True(strip.Devices[0].Output.IsRouted);
        Assert.False(strip.Input.IsRouted);
        Assert.Contains("After Arpeggiator", Assert.Single(_vm.Connections.Outgoing).Text, StringComparison.Ordinal);
        Assert.Equal(first.Id, _session.Project.ChainOf(first.Id)!.Owner.Track);
        Assert.Equal(SignalNode.Track(second.Id), Assert.Single(_session.Project.Connections, c => c.Source.Kind == SignalNodeKind.Device).Destination);
    }

    [Fact]
    public async Task AJunctionsInsert_AimsTheBrowserAtItsGap_UntilADeviceIsInsertedOrSelected()
    {
        await TwoTracksAsync();
        var strip = _vm.DeviceView!;
        AddDevice("Arpeggiator");
        AddDevice("Transpose");
        await Settle();
        Assert.Equal(["Arpeggiator", "Transpose"], strip.Devices.Select(d => d.Name));

        // The + before the first device: the Browser says so, the gap is marked, and the next insert lands there.
        strip.InsertAtJunctionCommand.Execute(strip.Input);
        Assert.Equal(0, strip.InsertionGap);
        Assert.True(strip.Input.IsInsertionPoint);
        Assert.Equal("Into Piano, before Arpeggiator", _vm.Browser.TargetText);
        AddDevice("Event Filter");
        await Settle();
        Assert.Equal(["Event Filter", "Arpeggiator", "Transpose"], strip.Devices.Select(d => d.Name));
        Assert.Null(strip.InsertionGap);
        Assert.False(strip.Input.IsInsertionPoint);

        // Between two devices; then selecting a device goes back to inserting after the selection.
        strip.InsertAtJunctionCommand.Execute(strip.Devices[1].Output);
        Assert.Equal(2, strip.InsertionGap);
        Assert.Equal("Into Piano, after Arpeggiator", _vm.Browser.TargetText);
        strip.InsertAtJunctionCommand.Execute(strip.Devices[1].Output);
        Assert.Null(strip.InsertionGap);
        strip.InsertAtJunctionCommand.Execute(strip.Devices[1].Output);
        Assert.True(strip.Devices[1].Output.IsInsertionPoint);
        strip.Devices[0].SelectCommand.Execute(null);
        Assert.Null(strip.InsertionGap);
        Assert.False(strip.Devices[1].Output.IsInsertionPoint);
        Assert.Equal("Into Piano, after Event Filter", _vm.Browser.TargetText);

        // Choosing a device any other way (here, directly, as the inspector's instrument link does) also lets it go.
        strip.InsertAtJunctionCommand.Execute(strip.Input);
        Assert.Equal(0, strip.InsertionGap);
        strip.SelectedDevice = strip.Devices[2];
        Assert.Null(strip.InsertionGap);

        // The chosen gap follows its junction through edits made elsewhere, and is let go when its junction goes.
        strip.InsertAtJunctionCommand.Execute(strip.Devices[1].Output);
        var piano = _vm.Tracks[0].Id;
        var lookup = Bluestone.Signal.DeviceCatalog.BuiltIn.Lookup;
        _session.Execute(Bluestone.Application.Editing.DeviceCommands.InsertDevice(piano, Bluestone.Domain.Devices.DeviceInstance.Create(Bluestone.Domain.Devices.BuiltInDevices.Transpose.ToReference()), lookup, 0));
        await Settle();
        Assert.Equal(3, strip.InsertionGap);
        Assert.True(strip.Devices[2].Output.IsInsertionPoint);
        Assert.Equal("Into Piano, after Arpeggiator", _vm.Browser.TargetText);
        _session.Execute(Bluestone.Application.Editing.DeviceCommands.RemoveDevice(strip.Devices[2].Id, lookup));
        await Settle();
        Assert.Null(strip.InsertionGap);
        Assert.DoesNotContain(strip.Junctions, j => j.IsInsertionPoint);
    }

    [Fact]
    public async Task AReceiversPicker_OffersOnlyPointsThatCanFeedIt_AndChoosingOneIsOneUndoStep()
    {
        await TwoTracksAsync();
        var strip = _vm.DeviceView!;
        AddDevice("Arpeggiator");
        AddDevice("Note Source");
        await Settle();
        var panel = strip.Devices[1];
        Assert.True(panel.IsReceiver);
        Assert.Null(panel.Sidechain);
        Assert.Empty(panel.VisibleParameters);
        var receiver = panel.Receiver!;
        Assert.False(receiver.HasSource);
        Assert.Equal("Choose a source", receiver.SourceText);

        // Its own chain only before it (later points would feed back), and other tracks' points that carry notes.
        receiver.Picker.Open();
        Assert.Equal(["Piano", "Piano · Input", "Piano · After Arpeggiator", "Strings", "Strings · Output"], receiver.Picker.Rows.Select(r => r.ToString()));
        receiver.Picker.Query = "arp";
        Assert.Equal(["Piano", "Piano · After Arpeggiator"], receiver.Picker.Rows.Select(r => r.ToString()));
        receiver.Picker.Query = "zzz";
        Assert.True(receiver.Picker.IsEmpty);
        receiver.Picker.Query = "strings";
        var closed = false;
        receiver.Picker.Chosen += (_, _) => closed = true;
        receiver.Picker.ChooseFirstCommand.Execute(null);
        await Settle();

        receiver = strip.Devices[1].Receiver!;
        Assert.True(closed);
        Assert.True(receiver.HasSource);
        Assert.Equal("Strings · Output", receiver.SourceText);
        Assert.True(receiver.Picker.CanClear);
        Assert.Single(_session.Project.Connections);

        // Choosing again replaces the source; one undo brings the first back.
        receiver.Picker.Open();
        receiver.Picker.ChooseCommand.Execute(receiver.Picker.Rows.Single(r => r.Name == "Input"));
        await Settle();
        Assert.Equal("Piano · Input", strip.Devices[1].Receiver!.SourceText);
        Assert.Single(_session.Project.Connections);
        _vm.UndoCommand.Execute(null);
        await Settle();
        Assert.Equal("Strings · Output", strip.Devices[1].Receiver!.SourceText);

        // Mix | Replace is the receiver's Replace parameter.
        Assert.True(strip.Devices[1].Mixes);
        strip.Devices[1].Replaces = true;
        await Settle();
        Assert.True(Bluestone.Domain.Devices.BuiltInDevices.ReplacesOf(_session.Project.FindDevice(strip.Devices[1].Id)!.Value.Device));
        Assert.False(strip.Devices[1].Mixes);

        strip.Devices[1].Receiver!.ClearCommand.Execute(null);
        await Settle();
        Assert.False(strip.Devices[1].Receiver!.HasSource);
        Assert.Empty(_session.Project.Connections);
    }

    [Fact]
    public async Task RouteFromAJunction_InAViewLockedToAnotherTrack_StartsTheConnectionThere()
    {
        var (first, second) = await TwoTracksAsync();
        var strip = _vm.DeviceView!;
        AddDevice("Arpeggiator");
        await Settle();
        strip.LockToTrack(first.Id);
        _vm.Select(second);
        await Settle();
        Assert.Equal("Piano", strip.Heading);

        strip.RouteFromJunctionCommand.Execute(strip.Input);
        await Settle();

        Assert.Equal("Piano input (before devices)", _vm.Connections.Source!.Name);
        Assert.Equal(first.Id, Assert.Single(_vm.SelectedTracks).Id);
    }

    [Fact]
    public async Task ATrackWithNoDevicesYet_HasOneWorkingJunction_AndShowsNothingLeftFromTheTrackBefore()
    {
        var (first, second) = await TwoTracksAsync();
        var strip = _vm.DeviceView!;
        AddDevice("Arpeggiator");
        await Settle();
        _playback.Live.Post(first.Id, ChannelMessage.NoteOn(MidiChannel.FromIndex(0), NoteNumber.MiddleC, Velocity.Max), _clock.Now);
        _vm.OnFrame();
        Assert.True(strip.Input.NotesHeld);

        _vm.Select(second);
        await Settle();
        Assert.Null(_session.Project.ChainOf(second.Id));
        Assert.False(strip.Input.NotesHeld);
        Assert.Same(strip.Input, Assert.Single(strip.Junctions));

        // Its + aims the Browser at the start; its route starts at the track's output (the input, with no devices).
        strip.InsertAtJunctionCommand.Execute(strip.Input);
        Assert.Equal(0, strip.InsertionGap);
        Assert.Equal("Into Strings, as its first device", _vm.Browser.TargetText);
        AddDevice("Transpose");
        await Settle();
        Assert.Equal("Transpose", Assert.Single(strip.Devices).Name);
        _playback.Live.Post(first.Id, ChannelMessage.NoteOff(MidiChannel.FromIndex(0), NoteNumber.MiddleC, Velocity.DefaultRelease), _clock.Now);
    }

    [Fact]
    public async Task TheLastJunction_IsRoutedWhenADeviceInputTakesTheChainsOutput_ButNotForAnOrdinaryOutput()
    {
        var (first, second) = await TwoTracksAsync();
        var strip = _vm.DeviceView!;
        AddDevice("Arpeggiator");
        await Settle();
        Assert.False(strip.LastJunction!.IsRouted);

        // Strings gets a Note Source fed from Piano's output.
        _vm.Select(second);
        await Settle();
        AddDevice("Note Source");
        await Settle();
        var receiver = _vm.DeviceView!.Devices[0].Receiver!;
        receiver.Picker.Open();
        receiver.Picker.ChooseCommand.Execute(receiver.Picker.Rows.Single(r => r.Owner == "Piano" && r.Name == "Output"));
        await Settle();

        _vm.Select(first);
        await Settle();
        Assert.True(strip.LastJunction!.IsRouted);
        Assert.Contains("Note Source", strip.LastJunction.Routes, StringComparison.Ordinal);
        Assert.False(strip.Input.IsRouted);
    }

    [Fact]
    public async Task AReceiverFedBySeveralConnections_SaysSo_AndNamesThemAll()
    {
        await TwoTracksAsync();
        var strip = _vm.DeviceView!;
        AddDevice("Arpeggiator");
        AddDevice("Note Source");
        await Settle();
        var receiver = strip.Devices[1].Receiver!;
        receiver.Picker.Open();
        receiver.Picker.ChooseCommand.Execute(receiver.Picker.Rows.Single(r => r.Owner == "Strings" && r.Name == "Output"));
        await Settle();

        // A second connection into it, as the Connections inspector can make.
        var inlet = SignalNode.DeviceInput(strip.Devices[1].Id, Bluestone.Domain.Devices.DeviceInputPort.Receive);
        _session.Execute(Bluestone.Application.Editing.RoutingCommands.Connect(SignalConnection.Create(Bluestone.Domain.Devices.SignalKind.Events, SignalNode.ChainInput(_session.Project.ChainOf(_vm.Tracks[0].Id)!.Id), inlet), Bluestone.Signal.DeviceCatalog.BuiltIn.Lookup));
        await Settle();

        receiver = strip.Devices[1].Receiver!;
        Assert.Equal("2 sources", receiver.SourceText);
        Assert.Contains("Strings, output", receiver.SourceDetail, StringComparison.Ordinal);
        Assert.Contains("Piano, input", receiver.SourceDetail, StringComparison.Ordinal);
    }

    [Fact]
    public void AJunctionShownForAnotherPoint_StartsItsLevelFromNothing()
    {
        var junction = new JunctionSignal { Key = Guid.NewGuid(), CanCarryAudio = true };
        junction.Update(false, new Bluestone.Audio.MeterReading(0.9f, 0.9f, 0.5f, 0.5f), System.Diagnostics.Stopwatch.GetTimestamp());
        Assert.True(junction.Levels.HoldLeft > MeterLevels.FloorDecibels);

        junction.Key = Guid.NewGuid();

        Assert.Equal(MeterLevels.FloorDecibels, junction.Levels.HoldLeft);
        Assert.Equal(MeterLevels.FloorDecibels, junction.Levels.PeakLeft);
        Assert.False(junction.Levels.IsActive);
    }

    [Fact]
    public void ANoteOnlyJunctionReading_LightsTheNoteLampWithoutActivatingItsAudioMeter()
    {
        var junction = new JunctionSignal { CanCarryNotes = true, CanCarryAudio = true };
        junction.Update(true, new Bluestone.Audio.MeterReading(0, 0, 0, 0) { AudioAvailable = false, NotesHeld = true }, System.Diagnostics.Stopwatch.GetTimestamp());

        Assert.True(junction.NotesHeld);
        Assert.False(junction.Levels.IsActive);
        Assert.Equal(MeterLevels.FloorDecibels, junction.Levels.PeakLeft);
    }

    [Fact]
    public async Task ReorderingTwoReceivers_GivesEachPanelAPickerForItsOwnDevice()
    {
        await TwoTracksAsync();
        var strip = _vm.DeviceView!;
        AddDevice("Note Source");
        AddDevice("Note Source");
        await Settle();
        var firstId = strip.Devices[0].Id;
        var firstInput = strip.Devices[0].Receiver!;

        strip.Devices[0].MoveRightCommand.Execute(null);
        await Settle();

        Assert.Equal(firstId, strip.Devices[1].Id);
        Assert.NotSame(firstInput, strip.Devices[0].Receiver);
        Assert.Equal(strip.Devices[0].Id, strip.Devices[0].Receiver!.Device);
        Assert.Equal(strip.Devices[1].Id, strip.Devices[1].Receiver!.Device);
    }

    [Fact]
    public async Task RouteFromAJunction_OpensTheInspectorWithThatPointAsTheSource()
    {
        await TwoTracksAsync();
        var strip = _vm.DeviceView!;
        AddDevice("Arpeggiator");
        await Settle();
        var shown = 0;
        _vm.Connections.ShowRequested += (_, _) => shown++;

        strip.RouteFromJunctionCommand.Execute(strip.Input);
        Assert.Equal("Piano input (before devices)", _vm.Connections.Source!.Name);
        _vm.Connections.Destination = _vm.Connections.Destinations.Single(d => d.Name == "Track: Strings");
        _vm.Connections.ConnectCommand.Execute(null);
        await Settle();
        Assert.True(strip.Input.IsRouted);
        Assert.False(strip.Devices[0].Output.IsRouted);

        strip.RouteFromJunctionCommand.Execute(strip.Devices[0].Output);
        Assert.Equal("After Arpeggiator", _vm.Connections.Source!.Name);
        Assert.Equal(2, shown);
    }

    [Fact]
    public async Task TheRoutingInspector_OffersEveryJunction_InSignalOrder_WithTheOutputByDefault()
    {
        var (first, _) = await TwoTracksAsync();
        AddDevice("Arpeggiator");
        await Settle();

        Assert.Equal(["Piano input (before devices)", "After Arpeggiator", "Piano output"], _vm.Connections.Sources.Select(s => s.Name));
        Assert.Equal("Piano output", _vm.Connections.Source!.Name);

        _vm.Connections.Source = _vm.Connections.Sources[0];
        _vm.Connections.Destination = _vm.Connections.Destinations.Single(d => d.Name == "Track: Strings");
        _vm.Connections.ConnectCommand.Execute(null);
        await Settle();

        var chain = _session.Project.ChainOf(first.Id)!;
        Assert.Equal(SignalNode.ChainInput(chain.Id), Assert.Single(_session.Project.Connections, c => c.Destination.Kind == SignalNodeKind.Track).Source);
        Assert.StartsWith("Input: ", Assert.Single(_vm.Connections.Outgoing).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDeviceViewsJunctions_AreWatched_AndKeepInputKeysSeparateFromRuntimeOutputNotes()
    {
        var watched = new List<IReadOnlyCollection<Guid>>();
        _vm.WatchJunctions = keys => watched.Add([.. keys]);
        var levels = new Dictionary<Guid, Bluestone.Audio.MeterReading>();
        _vm.JunctionLevelSource = key => levels.TryGetValue(key, out var reading) ? reading : null;
        var (first, _) = await TwoTracksAsync();
        AddDevice("Transpose");
        await Settle();
        var view = _vm.DeviceView!;
        var chain = _session.Project.ChainOf(first.Id)!;
        var output = view.Devices[0].Output;

        // The view's chain input and the point after its one device are watched, and nothing else.
        Assert.Equal(new HashSet<Guid> { chain.Id.Value, chain.Devices[0].Id.Value }, watched[^1].ToHashSet());
        Assert.Equal(chain.Id.Value, view.Input.Key);
        Assert.True(view.Input.CanCarryNotes);
        Assert.False(output.CanCarryAudio);
        Assert.Same(output, view.OutputJunction);
        Assert.Null(view.OutStrip);

        _vm.MixerConsole.ClipHold = ClipIndicatorHold.OneSecond;
        _vm.OnFrame();
        Assert.Equal(ClipIndicatorHold.OneSecond, view.Input.Levels.ClipHold);
        Assert.Equal(ClipIndicatorHold.OneSecond, output.Levels.ClipHold);

        // An instrument track carries no audio here: its level stays at the floor even if the engine had one.
        levels[output.Key] = new Bluestone.Audio.MeterReading(0.5f, 0.5f, 0.25f, 0.25f);
        _playback.Live.Post(first.Id, ChannelMessage.NoteOn(MidiChannel.FromIndex(0), NoteNumber.MiddleC, Velocity.Max), _clock.Now);
        _vm.OnFrame();
        Assert.True(view.Input.NotesHeld);
        Assert.False(output.NotesHeld);
        Assert.False(output.Levels.IsActive);

        _playback.Live.Post(first.Id, ChannelMessage.NoteOff(MidiChannel.FromIndex(0), NoteNumber.MiddleC, Velocity.DefaultRelease), _clock.Now);
        _vm.OnFrame();
        Assert.False(view.Input.NotesHeld);
        Assert.False(output.NotesHeld);

        // A generator holds its output without any track key. Audio is still independently clamped.
        levels[output.Key] = levels[output.Key] with { NotesHeld = true };
        _vm.OnFrame();
        Assert.False(view.Input.NotesHeld);
        Assert.True(output.NotesHeld);
        Assert.False(output.Levels.IsActive);
        levels[output.Key] = levels[output.Key] with { NotesHeld = false };
        _vm.OnFrame();
        Assert.False(output.NotesHeld);

        var timestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        var over = new Bluestone.Audio.MeterReading(1.1f, 1.1f, 0, 0) { LastOverTimestamp = timestamp };
        view.Input.Levels.Update(over, timestamp);
        output.Levels.Update(over, timestamp);
        Assert.True(view.Input.Levels.Clipped);
        Assert.True(output.Levels.Clipped);

        view.ClearAllClipsCommand.Execute(null);

        Assert.False(view.Input.Levels.Clipped);
        Assert.False(output.Levels.Clipped);
    }

    [Fact]
    public async Task AudioTrackDeviceView_UsesTheSharedPostFaderStrip_AndClearAllClipsResetsIt()
    {
        var track = Track.Create("Audio", TrackRole.Audio);
        _session.Execute(ProjectCommands.AddTrack(track));
        await Settle();
        _vm.Select(_vm.Tracks.Single(row => row.Id == track.Id));
        await Settle();

        var view = _vm.DeviceView!;
        var strip = Assert.Single(_vm.MixerConsole.Tracks);
        Assert.Same(strip, view.OutStrip);
        Assert.Same(view.Input, view.OutputJunction);
        Assert.True(view.ClearAllClipsCommand.CanExecute(null));

        var timestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        _vm.MixerConsole.MeterSource = _ => new Bluestone.Audio.MeterReading(1.1f, 1.1f, 0, 0) { LastOverTimestamp = timestamp };
        _vm.MixerConsole.RefreshMeters(timestamp);
        view.Input.Levels.Update(new Bluestone.Audio.MeterReading(1.1f, 1.1f, 0, 0) { LastOverTimestamp = timestamp }, timestamp);
        Assert.True(strip.IsClipped);

        view.ClearAllClipsCommand.Execute(null);

        Assert.False(strip.IsClipped);
        Assert.False(strip.Meter.Clipped);
        Assert.False(view.Input.Levels.Clipped);
    }

    [Fact]
    public async Task TheRoutingInspector_RefusesFeedback_WithAMessage()
    {
        var (first, second) = await TwoTracksAsync();
        _vm.Connections.Destination = _vm.Connections.Destinations.Single(d => d.Name == "Track: Strings");
        _vm.Connections.ConnectCommand.Execute(null);
        await Settle();
        _vm.Select(second);
        await Settle();
        Assert.Contains("Piano", Assert.Single(_vm.Connections.Incoming).Text, StringComparison.Ordinal);

        _vm.Connections.Destination = _vm.Connections.Destinations.Single(d => d.Name == "Track: Piano");
        _vm.Connections.ConnectCommand.Execute(null);
        await Settle();

        Assert.Single(_session.Project.Connections, c => c.Destination.Kind == SignalNodeKind.Track);
        Assert.Contains(_vm.Messages, m => m.Text.Contains("feed back", StringComparison.Ordinal));
        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public async Task ChangingTheRole_IsAppliedOrExplained()
    {
        var track = await ImportAsync();
        Assert.Equal(TrackRole.Instrument, _vm.Selection.Role);

        _vm.Selection.Role = TrackRole.Audio;
        await Settle();
        Assert.Equal(TrackRole.Instrument, _session.Project.Sequence.FindTrack(track.Id)!.Role);
        Assert.Contains(_vm.Messages, m => m.Text.Contains("holds note clips", StringComparison.Ordinal));

        _vm.Selection.Role = TrackRole.Hybrid;
        await Settle();
        Assert.Equal(TrackRole.Hybrid, _session.Project.Sequence.FindTrack(track.Id)!.Role);
    }

    [Fact]
    public async Task AChainPreset_SavedFromOneTrack_LoadsAsNewDevicesOnAnother()
    {
        var (first, second) = await TwoTracksAsync();
        var strip = _vm.DeviceView!;
        AddDevice("Arpeggiator");
        await Settle();
        _ui.NextSavePath = Path.Combine(_directory, "Arp.bluestone-chain");
        await strip.SavePresetCommand.ExecuteAsync(null);

        _vm.Select(second);
        await Settle();
        _ui.NextOpenPath = _ui.NextSavePath;
        await strip.LoadPresetCommand.ExecuteAsync(null);
        await Settle();

        var original = Assert.Single(_session.Project.ChainOf(first.Id)!.Devices);
        var loaded = Assert.Single(_session.Project.ChainOf(second.Id)!.Devices);
        Assert.Equal(original.Definition, loaded.Definition);
        Assert.NotEqual(original.Id, loaded.Id);
        Assert.Contains(_vm.Messages, m => m.Text.Contains("as \"Arp\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARack_IsCreatedEditedInTheDeviceView_FedByATrack_AndRemoved()
    {
        var track = await ImportAsync();

        _vm.Racks.NewRackCommand.Execute(null);
        await Settle();
        var rack = Assert.Single(_session.Project.Chains, c => c.Owner.Kind == Bluestone.Domain.Devices.ChainOwnerKind.Rack);
        Assert.True(_vm.DeviceView!.IsEditingRack);
        Assert.True(_vm.DeviceView.IsLocked);
        Assert.Null(_vm.DeviceView.OutStrip);
        Assert.Equal("Rack: Rack 1", _vm.DeviceView.Heading);
        Assert.Equal("Rack 1 output", _vm.Connections.Sources[0].Name);

        AddDevice("Transpose");
        await Settle();
        Assert.Single(_session.Project.FindChain(rack.Id)!.Devices);
        Assert.Null(_session.Project.ChainOf(track.Id));

        _vm.DeviceView.BackToTrackCommand.Execute(null);
        await Settle();
        _vm.Connections.Destination = _vm.Connections.Destinations.Single(d => d.Name == "Rack: Rack 1");
        _vm.Connections.ConnectCommand.Execute(null);
        await Settle();
        Assert.Equal("1 device · 1 input", Assert.Single(_vm.Racks.Racks).Detail);

        _vm.Racks.Racks[0].Name = "XG";
        await Settle();
        Assert.Equal("XG", _session.Project.FindChain(rack.Id)!.Name);

        _vm.Racks.Racks[0].RemoveCommand.Execute(null);
        await Settle();
        Assert.Empty(_vm.Racks.Racks);
        Assert.DoesNotContain(_session.Project.Connections, c => c.Destination.Kind == SignalNodeKind.Rack);
    }

    [Fact]
    public async Task ImportedMidiTrackHasNoAudioStrip_AndMixerOpensAsAWorkspaceView()
    {
        var track = await ImportAsync();
        var row = Assert.Single(_vm.MixerConsole.Tracks);

        Assert.Equal(track.Id, row.Id);
        Assert.False(row.HasAudioStrip);
        Assert.Null(_vm.DeviceView!.OutStrip);
        Assert.False(row.CanChooseOutput);
        Assert.NotNull(_vm.MixerConsole.Master);

        _vm.Workspace.Mixer.ShowCommand.Execute(null);
        await Settle();

        Assert.True(_vm.Workspace.Mixer.IsDocked);
        Assert.Equal(LowerPane.Mixer, _vm.LowerPane);
        Assert.Same(_vm.MixerConsole, _vm.Workspace.Mixer.MixerConsole);
    }

    [Fact]
    public async Task DraggingAParameterSlider_IsOneUndoStep()
    {
        await ImportAsync();
        AddDevice("Transpose");
        await Settle();
        var semitones = _vm.DeviceView!.Devices[0].Parameters.Single();

        foreach (var value in new[] { 1, 2, 3, 4, 5 })
        {
            semitones.Value = value;
        }

        await Settle();
        Assert.Equal(5, semitones.Value);
        _vm.UndoCommand.Execute(null);
        await Settle();
        Assert.Equal(0, _vm.DeviceView!.Devices[0].Parameters.Single().Value);
        Assert.Equal("Add Device", _session.History.UndoLabel);
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;

        public void Post(Action action) => action();
    }

    private sealed class FakeUi : IUserInteraction
    {
        public string? NextOpenPath { get; set; }

        public string? NextSavePath { get; set; }

        public bool ConfirmAnswer { get; set; } = true;

        public string? LastConfirmTitle { get; private set; }

        public string LastConfirmMessage { get; private set; } = string.Empty;

        public UnsavedChangesChoice SaveChoice { get; set; } = UnsavedChangesChoice.Discard;

        public Task<string?> PickOpenFileAsync(string title, IReadOnlyList<FileFilter> filters) => Task.FromResult(NextOpenPath);

        public Task<string?> PickSaveFileAsync(string title, string suggestedName, FileFilter filter) => Task.FromResult(NextSavePath);

        public Task<bool> ConfirmAsync(string title, string message, string confirmLabel, bool destructive)
        {
            LastConfirmTitle = title;
            LastConfirmMessage = message;
            return Task.FromResult(ConfirmAnswer);
        }

        public Task<UnsavedChangesChoice> AskToSaveChangesAsync(string projectName) => Task.FromResult(SaveChoice);
    }

    private sealed class RecordingEngineLink : IEngineLink
    {
        public List<EngineMessage> Sent { get; } = [];

        public bool Send(EngineMessage message)
        {
            Sent.Add(message);
            return true;
        }
    }
}
