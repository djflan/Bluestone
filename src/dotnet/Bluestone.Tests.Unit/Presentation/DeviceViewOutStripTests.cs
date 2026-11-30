using Bluestone.Application.Editing;
using Bluestone.Application.Sessions;
using Bluestone.Audio;
using Bluestone.Domain.Devices;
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
