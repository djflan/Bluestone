using Bluestone.Application.Audio;
using Bluestone.Application.Editing;
using Bluestone.Application.Sessions;
using Bluestone.Audio;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Sequencing;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Presentation;
using Bluestone.Profiles;
using Bluestone.Signal;

namespace Bluestone.Tests.Unit.Presentation;

/// <summary>
/// The Master chain in a Device View (ADR 0036, ADR 0055): opened from a Master insert, held whatever is selected, its Out
/// bound to the shared Master strip, kept current through chain edits, and remembered in the local workspace state.
/// </summary>
public sealed class MasterDeviceViewTests : IAsyncLifetime
{
    private readonly VirtualClock _clock = new(TimeSpan.FromSeconds(5));
    private readonly LoopbackMidiProvider _provider;
    private readonly EndpointDirectory _endpoints;
    private readonly ProjectSession _session = new();
    private readonly MainViewModel _vm;

    public MasterDeviceViewTests()
    {
        _provider = new LoopbackMidiProvider(_clock);
        _endpoints = new EndpointDirectory([_provider]);
        _vm = NewViewModel();
    }

    public async ValueTask InitializeAsync()
    {
        await _vm.InitializeAsync();
        _session.Execute(ProjectCommands.AddTrack(Track.Create("Vocal", TrackRole.Audio)));
        await Settle();
        _vm.Select(_vm.Tracks[0]);
        await Settle();
    }

    public async ValueTask DisposeAsync()
    {
        await _vm.DisposeAsync();
        _endpoints.Dispose();
        _provider.Dispose();
    }

    private static Task Settle() => Task.Delay(20, TestContext.Current.CancellationToken);

    private DeviceViewViewModel First => _vm.Workspace.DeviceViews.First();

    private static DeviceInstance Effect(string name) =>
        DeviceInstance.Create(new DeviceReference(new DeviceDefinitionId($"plugin:vst3:test/{name.Replace(' ', '-')}"), name));

    private async Task<DeviceChain> SeedMasterAsync(params string[] devices)
    {
        _session.Execute(new ProjectCommand("Add Master inserts", project =>
            project.WithChain(DeviceChain.Create(ChainOwner.Master) with { Devices = [.. devices.Select(Effect)] })));
        await Settle();
        return DeviceViewViewModel.MasterChainOf(_session.Project)!;
    }

    [Fact]
    public async Task OpeningAMasterInsert_ShowsTheMasterChainAtThatDevice_AndKeepsItWhenTheMasterIsSelected()
    {
        var chain = await SeedMasterAsync("Bus EQ", "Limiter");
        var master = _vm.MixerConsole.Master;

        master.Inserts[1].OpenCommand.Execute(null);
        await Settle();

        var view = _vm.Workspace.ActiveDeviceView!;
        Assert.Same(First, view);
        Assert.True(view.ShowsMaster);
        Assert.True(view.IsLocked);
        Assert.True(view.HasChain);
        Assert.Equal("Master", view.Heading);
        Assert.Equal(chain.Devices.Select(d => d.Id), view.Devices.Select(d => d.Id));
        Assert.Equal(chain.Devices[1].Id, view.SelectedDevice?.Id);
        Assert.Same(view.Devices[^1].Output, view.OutputJunction);
        Assert.Same(master, view.OutMasterStrip);
        Assert.Null(view.OutStrip);
        Assert.Equal("Project out", view.OutputText);
        Assert.Equal("Master", _vm.Workspace.DeviceViews.First().Host!.Title);

        // Opening the insert selected the Master, which clears the track selection; the view keeps the Master chain.
        Assert.True(_vm.Selection.IsMasterSelected);
        Assert.Empty(_vm.SelectedTracks);
        Assert.True(master.IsSelected);

        // Selecting a track again does not take the locked Master view away; going back to the track does.
        _vm.Select(_vm.Tracks[0]);
        await Settle();
        Assert.True(view.ShowsMaster);
        Assert.True(view.BackToTrackCommand.CanExecute(null));
        view.BackToTrackCommand.Execute(null);
        await Settle();
        Assert.False(view.ShowsMaster);
        Assert.Null(view.OutMasterStrip);
        Assert.Equal("Vocal", view.Heading);
        Assert.Same(_vm.MixerConsole.Tracks[0], view.OutStrip);
    }

    [Fact]
    public async Task TheEmptyMastersInput_IsWatchedAndShowsLevels_ThenFollowsTheChainOnceItExists()
    {
        var watched = new List<HashSet<Guid>>();
        _vm.WatchJunctions = keys => watched.Add([.. keys]);
        _vm.JunctionLevelSource = key => key == ProjectAudioGraph.MasterInputJunctionOf(_session.Project.Id) ? new MeterReading(0.5f, 0.5f, 0.25f, 0.25f) : null;

        _vm.MixerConsole.Master.OpenChainCommand.Execute(null);
        await Settle();
        var view = First;
        Assert.True(view.ShowsMaster);
        Assert.Null(DeviceViewViewModel.MasterChainOf(_session.Project));
        Assert.Equal(ProjectAudioGraph.MasterInputJunctionOf(_session.Project.Id), view.Input.Key);
        Assert.Contains(ProjectAudioGraph.MasterInputJunctionOf(_session.Project.Id), watched[^1]);

        _vm.OnFrame();
        Assert.True(view.Input.Levels.IsActive);

        // Opening the view stored nothing; the first device creates the chain, whose input is then keyed by the chain.
        Assert.True(view.InsertAt(0, DeviceCatalog.BuiltIn.Definitions.Single(d => d.Name == "Audio Source")));
        await Settle();
        var chain = DeviceViewViewModel.MasterChainOf(_session.Project)!;
        Assert.Equal(chain.Id.Value, view.Input.Key);
        Assert.Contains(chain.Id.Value, watched[^1]);
    }

    [Fact]
    public async Task AnotherProject_WatchesItsOwnEmptyMasterInput_AndShowsNothingOfTheLastOnesSignal()
    {
        var watched = new List<HashSet<Guid>>();
        _vm.WatchJunctions = keys => watched.Add([.. keys]);
        var oldKey = ProjectAudioGraph.MasterInputJunctionOf(_session.Project.Id);

        // Only the old project's key still has a reading, as an engine's last status might.
        _vm.JunctionLevelSource = key => key == oldKey ? new MeterReading(0.9f, 0.9f, 0.5f, 0.5f) : null;
        _vm.MixerConsole.Master.OpenChainCommand.Execute(null);
        await Settle();
        _vm.OnFrame();
        Assert.True(First.Input.Levels.IsActive);

        _session.New();
        await Settle();
        _vm.MixerConsole.Master.OpenChainCommand.Execute(null);
        await Settle();
        var view = Assert.Single(_vm.Workspace.DeviceViews, v => v.ShowsMaster);
        var newKey = ProjectAudioGraph.MasterInputJunctionOf(_session.Project.Id);
        Assert.NotEqual(oldKey, newKey);
        Assert.Equal(newKey, view.Input.Key);
        Assert.Contains(newKey, watched[^1]);
        Assert.DoesNotContain(oldKey, watched[^1]);
        _vm.OnFrame();
        Assert.False(view.Input.Levels.IsActive);
    }

    [Fact]
    public async Task AnEmptyAudioTracksInput_IsWatchedByTheTrack_AndShowsLevels_WithoutStoringAChain()
    {
        var watched = new List<HashSet<Guid>>();
        _vm.WatchJunctions = keys => watched.Add([.. keys]);
        var track = _vm.Tracks[0].Id;
        _vm.JunctionLevelSource = key => key == track.Value ? new MeterReading(0.5f, 0.5f, 0.25f, 0.25f) : null;
        _vm.Select(_vm.Tracks[0]);
        await Settle();
        var view = First;
        Assert.Contains(track.Value, watched[^1]);
        Assert.Null(_session.Project.ChainOf(track));
        Assert.Empty(view.Devices);
        Assert.Equal(track.Value, view.Input.Key);
        Assert.Same(view.Input, view.OutputJunction);

        _vm.OnFrame();

        Assert.True(view.Input.Levels.IsActive);
        Assert.Null(_session.Project.ChainOf(track));
    }

    [Fact]
    public async Task RouteFromHere_IsUnavailableInTheMastersChain_AndAvailableInATracks()
    {
        var view = First;
        Assert.True(view.RouteFromJunctionCommand.CanExecute(view.Input));

        _vm.MixerConsole.Master.OpenChainCommand.Execute(null);
        await Settle();
        Assert.True(view.ShowsMaster);
        Assert.False(view.CanRouteFromJunction(view.Input));
        Assert.False(view.RouteFromJunctionCommand.CanExecute(view.Input));

        view.BackToTrackCommand.Execute(null);
        await Settle();
        Assert.True(view.RouteFromJunctionCommand.CanExecute(view.Input));
    }

    [Fact]
    public async Task BackToTrack_RightAfterOpeningTheMaster_ReturnsToTheTrackSelectedBefore()
    {
        _session.Execute(ProjectCommands.AddTrack(Track.Create("Bass", TrackRole.Audio)));
        await Settle();
        _vm.Select(_vm.Tracks[1]);
        await Settle();
        var view = First;
        Assert.Equal("Bass", view.Heading);

        _vm.MixerConsole.Master.OpenChainCommand.Execute(null);
        await Settle();
        Assert.True(view.ShowsMaster);
        Assert.Empty(_vm.SelectedTracks);

        // Nothing was selected while the Master was shown, so going back returns to the track it came from.
        view.BackToTrackCommand.Execute(null);
        await Settle();
        Assert.False(view.ShowsMaster);
        Assert.False(view.IsLocked);
        Assert.Equal("Bass", view.Heading);
        Assert.Same(_vm.MixerConsole.Tracks[1], view.OutStrip);
        Assert.Same(_vm.Tracks[1], Assert.Single(_vm.SelectedTracks));
        Assert.False(_vm.Selection.IsMasterSelected);
    }

    [Fact]
    public async Task BackToTrack_AfterSelectingAnotherTrackInTheMaster_FollowsThatSelection()
    {
        _session.Execute(ProjectCommands.AddTrack(Track.Create("Bass", TrackRole.Audio)));
        await Settle();
        _vm.MixerConsole.Master.OpenChainCommand.Execute(null);
        await Settle();
        var view = First;
        Assert.True(view.ShowsMaster);

        _vm.Select(_vm.Tracks[1]);
        await Settle();
        view.BackToTrackCommand.Execute(null);
        await Settle();
        Assert.Equal("Bass", view.Heading);
        Assert.Same(_vm.Tracks[1], Assert.Single(_vm.SelectedTracks));
    }

    [Fact]
    public async Task BackToTrack_WhenTheTrackItCameFromWasDeleted_ShowsNothing()
    {
        _vm.MixerConsole.Master.OpenChainCommand.Execute(null);
        await Settle();
        var view = First;
        _session.Execute(ProjectCommands.RemoveTrack(_vm.Tracks[0].Id));
        await Settle();

        view.BackToTrackCommand.Execute(null);
        await Settle();
        Assert.False(view.ShowsMaster);
        Assert.False(view.HasChain);
        Assert.Empty(_vm.SelectedTracks);
    }

    [Fact]
    public async Task OpeningAMasterInsert_LeavesAViewLockedToATrackAlone()
    {
        var chain = await SeedMasterAsync("Limiter");
        var track = _vm.Tracks[0].Id;
        First.LockToTrack(track);
        await Settle();

        _vm.MixerConsole.Master.Inserts[0].OpenCommand.Execute(null);
        await Settle();

        Assert.Equal(2, _vm.Workspace.DeviceViews.Count());
        Assert.False(First.ShowsMaster);
        Assert.Equal("Vocal", First.Heading);
        var shown = Assert.Single(_vm.Workspace.DeviceViews, v => v.ShowsMaster);
        Assert.Same(shown, _vm.Workspace.ActiveDeviceView);
        Assert.Equal(chain.Devices[0].Id, shown.SelectedDevice?.Id);

        // Opening it again reuses the view already showing the Master.
        _vm.MixerConsole.Master.Inserts[0].OpenCommand.Execute(null);
        await Settle();
        Assert.Equal(2, _vm.Workspace.DeviceViews.Count());
    }

    [Fact]
    public async Task TheEmptyChainsBrowse_OffersAudioFxForTheMaster_AndInstrumentsForATrack_AimedAtItsOwnView()
    {
        var track = _vm.Tracks[0].Id;
        First.LockToTrack(track);
        await Settle();
        var trackView = First;
        Assert.Equal("Browse Instruments", trackView.EmptyBrowseLabel);

        _vm.MixerConsole.Master.OpenChainCommand.Execute(null);
        await Settle();
        var master = Assert.Single(_vm.Workspace.DeviceViews, v => v.ShowsMaster);
        Assert.NotSame(trackView, master);
        Assert.Equal("Browse Audio FX", master.EmptyBrowseLabel);

        // The track view's browse aims the Browser at the track, on instruments.
        trackView.BrowseEmptyChainCommand.Execute(null);
        Assert.Same(trackView, _vm.Workspace.ActiveDeviceView);
        Assert.Equal(BrowserCategory.Instruments, _vm.Browser.SelectedCategory.Category);

        // The empty Master's browse aims it back at the Master, on audio effects, without storing a chain.
        master.BrowseEmptyChainCommand.Execute(null);
        Assert.Same(master, _vm.Workspace.ActiveDeviceView);
        Assert.Equal(BrowserCategory.AudioEffects, _vm.Browser.SelectedCategory.Category);
        Assert.Contains("Master", _vm.Browser.TargetText, StringComparison.Ordinal);
        Assert.Null(DeviceViewViewModel.MasterChainOf(_session.Project));

        // The label follows the view when it stops showing the Master.
        var changed = new List<string?>();
        master.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        master.LockToTrack(track);
        await Settle();
        Assert.Contains(nameof(DeviceViewViewModel.EmptyBrowseLabel), changed);
        Assert.Equal("Browse Instruments", master.EmptyBrowseLabel);
    }

    [Fact]
    public async Task MasterChainEdits_RefreshTheView_AndLeaveNoStaleDevices()
    {
        _vm.Workspace.RevealMasterChain();
        await Settle();
        var view = First;
        Assert.True(view.ShowsMaster);
        Assert.Empty(view.Devices);
        Assert.Same(view.Input, view.OutputJunction);
        Assert.Null(DeviceViewViewModel.MasterChainOf(_session.Project));

        // The first device creates the Master chain in the same step.
        var receiver = DeviceCatalog.BuiltIn.Definitions.Single(d => d.Name == "Audio Source");
        Assert.True(view.InsertAt(0, receiver));
        await Settle();
        var chain = DeviceViewViewModel.MasterChainOf(_session.Project)!;
        Assert.Equal(chain.Devices[0].Id, Assert.Single(view.Devices).Id);
        Assert.Equal(chain.Id.Value, view.Input.Key);

        _session.Execute(DeviceCommands.InsertDevice(chain.Id, Effect("Limiter"), _vm.Devices.Lookup));
        await Settle();
        Assert.Equal(["Audio Source", "Limiter"], view.Devices.Select(d => d.Name));
        Assert.Equal(["Audio Source", "Limiter"], _vm.MixerConsole.Master.Inserts.Select(i => i.Name));

        view.SelectedDevice = view.Devices[1];
        Assert.True(view.MoveToGap(view.Devices[1].Id, 0));
        await Settle();
        Assert.Equal(["Limiter", "Audio Source"], view.Devices.Select(d => d.Name));
        Assert.Equal("Limiter", view.SelectedDevice?.Name);

        view.Remove(view.Devices[0]);
        await Settle();
        Assert.Equal("Audio Source", Assert.Single(view.Devices).Name);
        Assert.Null(view.SelectedDevice);
        Assert.Same(view.Devices[0].Output, view.OutputJunction);

        _vm.UndoCommand.Execute(null);
        _vm.UndoCommand.Execute(null);
        _vm.UndoCommand.Execute(null);
        _vm.UndoCommand.Execute(null);
        await Settle();
        Assert.Null(DeviceViewViewModel.MasterChainOf(_session.Project));
        Assert.Empty(view.Devices);
        Assert.True(view.ShowsMaster);
        Assert.Same(view.Input, view.OutputJunction);
        Assert.Equal(ProjectAudioGraph.MasterInputJunctionOf(_session.Project.Id), view.Input.Key);
    }

    [Fact]
    public async Task ClearAllClips_OnTheMasterView_ResetsItsSeamsAndTheMasterStrip()
    {
        await SeedMasterAsync("Limiter");
        var view = _vm.Workspace.RevealMasterChain()!;
        await Settle();
        var master = _vm.MixerConsole.Master;
        Assert.Same(master, view.OutMasterStrip);
        Assert.True(view.ClearAllClipsCommand.CanExecute(null));

        var timestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        var over = new Bluestone.Audio.MeterReading(1.1f, 1.1f, 0, 0) { LastOverTimestamp = timestamp };
        _vm.MixerConsole.MeterSource = _ => over;
        _vm.MixerConsole.RefreshMeters(timestamp);
        view.Input.Levels.Update(over, timestamp);
        view.Devices[0].Output.Levels.Update(over, timestamp);
        Assert.True(master.IsClipped);
        Assert.True(view.Input.Levels.Clipped);
        Assert.True(view.Devices[0].Output.Levels.Clipped);

        view.ClearAllClipsCommand.Execute(null);

        Assert.False(master.IsClipped);
        Assert.False(master.Meter.Clipped);
        Assert.False(view.Input.Levels.Clipped);
        Assert.False(view.Devices[0].Output.Levels.Clipped);
    }

    [Fact]
    public async Task AViewShowingTheMaster_IsRememberedInTheWorkspaceState()
    {
        await SeedMasterAsync("Limiter");
        _vm.Workspace.RevealMasterChain();
        await Settle();

        var json = WorkspaceStore.Serialize(_vm.CaptureLayout());
        var state = WorkspaceStore.Deserialize(json)!;
        var device = state.Views.Single(v => v.Id == First.Id).Device!;
        Assert.True(device.LockedMaster);
        Assert.Null(device.LockedTrack);
        Assert.Null(device.LockedRack);
        Assert.False(state.AsDefaults().Views.Single(v => v.Id == First.Id).Device!.LockedMaster);

        await using var restored = NewViewModel();
        await restored.InitializeAsync();
        restored.ApplyLayout(state);
        await Settle();

        var view = restored.Workspace.DeviceViews.First();
        Assert.True(view.ShowsMaster);
        Assert.True(view.IsLocked);
        Assert.Equal("Master", view.Heading);
        Assert.Same(restored.MixerConsole.Master, view.OutMasterStrip);
        Assert.Equal("Limiter", Assert.Single(view.Devices).Name);
    }

    [Fact]
    public async Task StateSavedBeforeTheMasterCouldBeShown_StillLoads_AndFollowsTheSelection()
    {
        const string Legacy = """
            { "version": 2, "views": [{ "id": "device-view-1", "kind": "DeviceView", "placement": "Docked",
              "device": { "lockedTrack": null, "lockedRack": null, "collapsed": [], "scrollOffset": 12 } }] }
            """;
        var state = WorkspaceStore.Deserialize(Legacy)!;
        Assert.False(state.Views[0].Device!.LockedMaster);

        _vm.ApplyLayout(state);
        await Settle();

        Assert.False(First.ShowsMaster);
        Assert.False(First.IsLocked);
        Assert.Equal("Vocal", First.Heading);
        Assert.Equal(12, First.ScrollOffset);
    }

    [Fact]
    public async Task TheMasterStripsOpenChain_OnAFreshEmptyProject_ShowsTheEmptyMasterChain_WhereTheFirstDeviceGoes()
    {
        var session = new ProjectSession();
        await using var vm = NewViewModel(session);
        await vm.InitializeAsync();
        await Settle();
        Assert.Empty(session.Project.Sequence.Tracks);
        Assert.Null(DeviceViewViewModel.MasterChainOf(session.Project));
        var master = vm.MixerConsole.Master;
        Assert.Empty(master.Inserts);

        Assert.True(master.OpenChainCommand.CanExecute(null));
        master.OpenChainCommand.Execute(null);
        await Settle();

        var view = vm.Workspace.ActiveDeviceView!;
        Assert.True(view.ShowsMaster);
        Assert.True(view.HasChain);
        Assert.Empty(view.Devices);
        Assert.Same(master, view.OutMasterStrip);
        Assert.Equal(LowerPane.Devices, vm.LowerPane);
        Assert.True(vm.Selection.IsMasterSelected);
        Assert.True(master.IsSelected);

        var definition = DeviceCatalog.BuiltIn.Definitions.Single(d => d.Name == "Audio Source");
        Assert.True(view.InsertAt(0, definition));
        await Settle();

        var chain = DeviceViewViewModel.MasterChainOf(session.Project)!;
        Assert.Equal(chain.Devices[0].Id, Assert.Single(view.Devices).Id);
        Assert.Equal("Audio Source", Assert.Single(master.Inserts).Name);
    }

    private MainViewModel NewViewModel() => NewViewModel(_session);

    private MainViewModel NewViewModel(ProjectSession session)
    {
        var playback = new PlaybackController(session, _endpoints, ProfileCatalog.Empty, _clock, startThread: false);
        return new MainViewModel(session, playback, _endpoints, new NoUi(), new ImmediateDispatcher());
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;

        public void Post(Action action) => action();
    }

    private sealed class NoUi : IUserInteraction
    {
        public Task<string?> PickOpenFileAsync(string title, IReadOnlyList<FileFilter> filters) => Task.FromResult<string?>(null);

        public Task<string?> PickSaveFileAsync(string title, string suggestedName, FileFilter filter) => Task.FromResult<string?>(null);

        public Task<bool> ConfirmAsync(string title, string message, string confirmLabel, bool destructive) => Task.FromResult(true);

        public Task<UnsavedChangesChoice> AskToSaveChangesAsync(string projectName) => Task.FromResult(UnsavedChangesChoice.Discard);
    }
}
