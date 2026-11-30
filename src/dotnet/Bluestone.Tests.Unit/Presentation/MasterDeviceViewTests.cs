using Bluestone.Application.Editing;
using Bluestone.Application.Sessions;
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
        Assert.Equal(Guid.Empty, view.Input.Key);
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
        var over = new Bluestone.Audio.MeterReading(1.1f, 1.1f, 0, 0);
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

    private MainViewModel NewViewModel()
    {
        var playback = new PlaybackController(_session, _endpoints, ProfileCatalog.Empty, _clock, startThread: false);
        return new MainViewModel(_session, playback, _endpoints, new NoUi(), new ImmediateDispatcher());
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
