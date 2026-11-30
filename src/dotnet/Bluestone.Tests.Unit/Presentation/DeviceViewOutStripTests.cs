using System.Diagnostics;
using Bluestone.Application.Editing;
using Bluestone.Application.Sessions;
using Bluestone.Audio;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Sequencing;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Presentation;
using Bluestone.Profiles;

namespace Bluestone.Tests.Unit.Presentation;

/// <summary>
/// The Device View's Out strip (ADR 0055): the Mixer's own strip, metered whenever the view is on screen whether or not the
/// Mixer has been opened, revealed in the Mixer from the view, and marking 0 dBFS as the Display settings say.
/// </summary>
public sealed class DeviceViewOutStripTests : IAsyncLifetime
{
    private readonly VirtualClock _clock = new(TimeSpan.FromSeconds(5));
    private readonly LoopbackMidiProvider _provider;
    private readonly EndpointDirectory _endpoints;
    private readonly ProjectSession _session = new();
    private readonly MainViewModel _vm;

    public DeviceViewOutStripTests()
    {
        _provider = new LoopbackMidiProvider(_clock);
        _endpoints = new EndpointDirectory([_provider]);
        var playback = new PlaybackController(_session, _endpoints, ProfileCatalog.Empty, _clock, startThread: false);
        _vm = new MainViewModel(_session, playback, _endpoints, new NoUi(), new ImmediateDispatcher());
    }

    public async ValueTask InitializeAsync()
    {
        await _vm.InitializeAsync();
        _session.Execute(ProjectCommands.AddTrack(Track.Create("Vocal", TrackRole.Audio)));
        await Settle();
        _vm.Select(_vm.Tracks[0]);
        await Settle();
        _vm.MixerConsole.MeterSource = _ => new MeterReading(0.5f, 0.5f, 0.25f, 0.25f);
    }

    public async ValueTask DisposeAsync()
    {
        await _vm.DisposeAsync();
        _endpoints.Dispose();
        _provider.Dispose();
    }

    private static Task Settle() => Task.Delay(20, TestContext.Current.CancellationToken);

    private DeviceViewViewModel First => _vm.Workspace.DeviceViews.First();

    [Fact]
    public void TheOutStripMeter_RunsWhileTheDeviceViewIsShown_EvenIfTheMixerWasNeverOpened()
    {
        var strip = First.OutStrip!;
        _vm.ShowDetail(LowerPane.PianoRoll);

        _vm.OnFrame();

        // Hidden behind the piano roll, the view does not meter its Out strip.
        Assert.False(strip.HasMeterReading);
        Assert.Equal("Unavailable", strip.MeterStatus);

        First.Host!.ShowCommand.Execute(null);
        Assert.Equal(LowerPane.Devices, _vm.LowerPane);
        Assert.False(_vm.MixerConsole.IsShown);

        _vm.OnFrame();

        Assert.True(strip.HasMeterReading);
        Assert.Equal(string.Empty, strip.MeterStatus);
    }

    [Fact]
    public async Task TheMasterOutStripMeter_RunsWhileTheMasterViewIsShown()
    {
        _session.Execute(new ProjectCommand("Add Master chain", project => project.WithChain(DeviceChain.Create(ChainOwner.Master))));
        await Settle();
        var view = _vm.Workspace.RevealMasterChain()!;
        await Settle();
        view.Host!.ShowCommand.Execute(null);
        var master = view.OutMasterStrip!;
        Assert.False(master.HasMeterReading);

        _vm.OnFrame();

        Assert.True(master.HasMeterReading);
    }

    [Fact]
    public void ShowInMixer_SelectsTheTracksStrip_ShowsTheMixer_AndAsksForTheStripToBeRevealed()
    {
        var strip = First.OutStrip!;
        _vm.ShowDetail(LowerPane.PianoRoll);
        MixerMeterStripViewModel? revealed = null;
        _vm.MixerConsole.RevealRequested += (_, s) => revealed = s;

        Assert.True(First.ShowInMixerCommand.CanExecute(null));
        First.ShowInMixerCommand.Execute(null);

        Assert.True(_vm.MixerConsole.IsShown);
        Assert.Equal(LowerPane.Mixer, _vm.LowerPane);
        Assert.True(strip.IsSelected);
        Assert.Same(strip, revealed);
    }

    [Fact]
    public async Task ShowInMixer_OnTheMasterView_SelectsTheMasterStrip()
    {
        _session.Execute(new ProjectCommand("Add Master chain", project => project.WithChain(DeviceChain.Create(ChainOwner.Master))));
        await Settle();
        var view = _vm.Workspace.RevealMasterChain()!;
        await Settle();
        _vm.Select(_vm.Tracks[0]);
        await Settle();
        MixerMeterStripViewModel? revealed = null;
        _vm.MixerConsole.RevealRequested += (_, s) => revealed = s;

        view.ShowInMixerCommand.Execute(null);

        Assert.True(_vm.MixerConsole.IsShown);
        Assert.True(_vm.Selection.IsMasterSelected);
        Assert.True(_vm.MixerConsole.Master.IsSelected);
        Assert.Same(_vm.MixerConsole.Master, revealed);
    }

    [Fact]
    public void TheZeroDbNotchSetting_ReachesTheConsoleAndEveryMixerStrip()
    {
        var changed = new List<string?>();
        _vm.MixerConsole.Tracks[0].PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.True(_vm.MixerConsole.ShowZeroDbNotch);
        Assert.True(_vm.MixerConsole.Master.ShowZeroDbNotch);

        _vm.Display.ShowZeroDbNotch = false;

        Assert.False(_vm.MixerConsole.ShowZeroDbNotch);
        Assert.False(_vm.MixerConsole.Master.ShowZeroDbNotch);
        Assert.False(_vm.MixerConsole.Tracks[0].ShowZeroDbNotch);
        Assert.Contains(nameof(MixerMeterStripViewModel.ShowZeroDbNotch), changed);

        // A strip added later starts with the current setting.
        _session.Execute(ProjectCommands.AddTrack(Track.Create("Bass", TrackRole.Audio)));
        Assert.All(_vm.MixerConsole.Tracks, row => Assert.False(row.ShowZeroDbNotch));
    }

    [Fact]
    public async Task ClearAllClips_ClearsEveryViewOfTheSameChain_AndTheSharedStrip_ButNotOtherChains()
    {
        var vocal = _vm.Tracks[0].Id;
        _session.Execute(DeviceCommands.InsertDevice(vocal, Effect("Comp"), _vm.Devices.Lookup));
        _session.Execute(ProjectCommands.AddTrack(Track.Create("Bass", TrackRole.Audio)));
        await Settle();
        var bass = _vm.Tracks[1].Id;
        _session.Execute(DeviceCommands.InsertDevice(bass, Effect("Amp"), _vm.Devices.Lookup));
        await Settle();

        var first = First;
        var second = _vm.Workspace.NewDeviceView().DeviceView!;
        second.LockToTrack(vocal);
        var other = _vm.Workspace.NewDeviceView().DeviceView!;
        other.LockToTrack(bass);
        await Settle();
        Assert.Equal("Vocal", first.Heading);
        Assert.Equal("Vocal", second.Heading);
        Assert.Equal("Bass", other.Heading);

        // Every lamp latches until cleared, in all three views and on the Vocal strip.
        _vm.MixerConsole.ClipHold = ClipIndicatorHold.UntilCleared;
        var now = Stopwatch.GetTimestamp();
        _vm.MixerConsole.MeterSource = _ => new MeterReading(2f, 2f, 1f, 1f) { LastOverTimestamp = now };
        var strip = first.OutStrip!;
        _vm.MixerConsole.RefreshMeter(strip, now);
        _vm.MixerConsole.RefreshMeter(other.OutStrip!, now);
        var views = new[] { first, second, other };
        foreach (var junction in views.SelectMany(v => v.Junctions))
        {
            junction.Levels.ClipHold = ClipIndicatorHold.UntilCleared;
            junction.Levels.Update(new MeterReading(2f, 2f, 1f, 1f) { LastOverTimestamp = now }, now);
        }

        Assert.Equal(2, second.Junctions.Count());
        Assert.All(views.SelectMany(v => v.Junctions), j => Assert.True(j.Levels.Clipped));
        Assert.True(strip.IsClipped);
        Assert.True(other.OutStrip!.IsClipped);

        first.ClearAllClipsCommand.Execute(null);

        Assert.All(first.Junctions.Concat(second.Junctions), j => Assert.False(j.Levels.Clipped));
        Assert.False(strip.IsClipped);
        Assert.All(other.Junctions, j => Assert.True(j.Levels.Clipped));
        Assert.True(other.OutStrip.IsClipped);
    }

    [Fact]
    public async Task ClearAllClips_OnAnEmptyMasterView_ClearsTheOtherMasterView()
    {
        _vm.MixerConsole.Master.OpenChainCommand.Execute(null);
        var second = _vm.Workspace.NewDeviceView().DeviceView!;
        second.LockToMaster();
        await Settle();
        var first = First;
        Assert.True(first.ShowsMaster);
        Assert.True(second.ShowsMaster);
        foreach (var junction in new[] { first.Input, second.Input })
        {
            junction.Levels.ClipHold = ClipIndicatorHold.UntilCleared;
            var now = Stopwatch.GetTimestamp();
            junction.Levels.Update(new MeterReading(2f, 2f, 1f, 1f) { LastOverTimestamp = now }, now);
        }

        second.ClearAllClipsCommand.Execute(null);

        Assert.False(first.Input.Levels.Clipped);
        Assert.False(second.Input.Levels.Clipped);
    }

    [Fact]
    public async Task TheOutStripsClip_IsForgotten_WhenTheFinalDeviceIsReplacedOrRemoved_ButNotOnOtherEdits()
    {
        var vocal = _vm.Tracks[0].Id;
        var early = Effect("EQ");
        var final = Effect("Fuzz");
        _session.Execute(DeviceCommands.InsertDevice(vocal, early, _vm.Devices.Lookup));
        _session.Execute(DeviceCommands.InsertDevice(vocal, final, _vm.Devices.Lookup));
        await Settle();
        var strip = First.OutStrip!;
        Assert.Same(_vm.MixerConsole.Tracks[0], strip);
        _vm.MixerConsole.ClipHold = ClipIndicatorHold.UntilCleared;
        void Clip()
        {
            var at = Stopwatch.GetTimestamp();
            _vm.MixerConsole.MeterSource = _ => new MeterReading(2f, 2f, 1f, 1f) { LastOverTimestamp = at };
            _vm.MixerConsole.RefreshMeter(strip, at);
            _vm.MixerConsole.MeterSource = _ => new MeterReading(0.5f, 0.5f, 0.25f, 0.25f);
            _vm.MixerConsole.RefreshMeter(strip, at + 1);
            Assert.True(strip.IsClipped);
        }

        Clip();

        // Edits that leave the final device as it was keep the lamp: a parameter, a name, a device earlier in the chain.
        _session.Execute(DeviceCommands.SetParameter(final.Id, new ParameterId(1), ControlValue.Max));
        _session.Execute(DeviceCommands.RenameDevice(final.Id, "Dirt"));
        _session.Execute(DeviceCommands.SetBypassed(early.Id, true, _vm.Devices.Lookup));
        _session.Execute(DeviceCommands.RemoveDevice(early.Id, _vm.Devices.Lookup));
        await Settle();
        Assert.True(strip.IsClipped);

        // Replacing the final device clears it.
        var replacement = Effect("Clean");
        _session.Execute(DeviceCommands.ReplaceDevice(final.Id, replacement, _vm.Devices.Lookup));
        await Settle();
        Assert.False(strip.IsClipped);

        // So does bypassing it.
        Clip();
        _session.Execute(DeviceCommands.SetBypassed(replacement.Id, true, _vm.Devices.Lookup));
        await Settle();
        Assert.False(strip.IsClipped);

        // And removing it.
        Clip();
        _session.Execute(DeviceCommands.RemoveDevice(replacement.Id, _vm.Devices.Lookup));
        await Settle();
        Assert.False(strip.IsClipped);
        Assert.Empty(First.Devices);
    }

    [Fact]
    public async Task TheMasterOutStripsClip_IsForgotten_WhenItsFinalDeviceIsRemoved()
    {
        var master = _vm.MixerConsole.Master;
        var limiter = Effect("Limiter");
        _session.Execute(new ProjectCommand("Add Master chain", project =>
            project.WithChain(DeviceChain.Create(ChainOwner.Master) with { Devices = [limiter] })));
        await Settle();
        _vm.MixerConsole.ClipHold = ClipIndicatorHold.UntilCleared;
        var now = Stopwatch.GetTimestamp();
        _vm.MixerConsole.MeterSource = _ => new MeterReading(2f, 2f, 1f, 1f) { LastOverTimestamp = now };
        _vm.MixerConsole.RefreshMeter(master, now);
        Assert.True(master.IsClipped);

        _session.Execute(DeviceCommands.RemoveDevice(limiter.Id, _vm.Devices.Lookup));
        await Settle();

        Assert.False(master.IsClipped);
    }

    private static DeviceInstance Effect(string name) =>
        DeviceInstance.Create(new DeviceReference(new DeviceDefinitionId($"plugin:vst3:test/{name}"), name));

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
