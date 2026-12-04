using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Bluestone.Application.Editing;
using Bluestone.Application.Plugins;
using Bluestone.Application.Sessions;
using Bluestone.Desktop.Views;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Presentation;
using Bluestone.Profiles;

namespace Bluestone.Tests.Ui;

/// <summary>
/// The DAW-first path in the real window: a new track is ready for an instrument, the inspector's "Add an instrument…" opens the
/// Browser on instruments aimed at that track, the inserted plugin is heard at the master and named in the track header and the
/// inspector, and external MIDI stays one deliberate step away, opening by itself for a track that uses hardware.
/// </summary>
public sealed class DawFirstTrackTests
{
    private static readonly PluginIdentity Sine = new("bluestone-reference", "bluestone.reference", "reference.sine", "Reference Sine", "Bluestone", PluginKind.Instrument, "1.0.0");

    private static PluginHostManager Plugins()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "plugin-data", Guid.NewGuid().ToString("N"));
        return new PluginHostManager(new PluginHostOptions { DataDirectory = directory, RequestTimeout = TimeSpan.FromSeconds(15) });
    }

    [Fact]
    public Task ANewTrack_TakesAnInstrumentFromTheInspector_AndIsHeardAtTheMaster_WithNoRoutingOrRoleToChoose() => HeadlessApp.RunAsync(async () =>
    {
        await using var plugins = Plugins();
        await using var app = await AppUnderTest.OpenAsync(plugins: s => new PluginDeviceHost(plugins, s, [Sine]));
        app.Window.Width = 1440;
        app.Window.Height = 900;
        app.ViewModel.Workspace.Browser.CollapseCommand.Execute(null);
        app.Settle();

        app.ViewModel.AddTrackCommand.Execute(null);
        app.Settle();

        var track = app.Session.Project.Sequence.Tracks.Single();
        Assert.Equal(TrackRole.Hybrid, track.Role);
        Assert.Equal("No instrument", app.ViewModel.Tracks[0].StatusLine);
        Assert.Empty(app.ViewModel.Selection.Problems);
        Assert.False(app.Find<ItemsControl>("ProblemList").IsEffectivelyVisible);
        Assert.False(app.ViewModel.Selection.ShowsRole);
        var hardware = app.Find<Expander>("HardwareSection");
        Assert.False(hardware.IsExpanded);
        Assert.Equal("Off", app.Find<TextBlock>("HardwareSummary").Text);

        app.Click(app.Find<Button>("AddInstrumentButton"));

        Assert.True(app.ViewModel.Workspace.Browser.IsDocked);
        Assert.Equal(BrowserCategory.Instruments, app.ViewModel.Browser.SelectedCategory.Category);
        var sine = Assert.Single(app.ViewModel.Browser.Items);
        Assert.True(sine.IsRecommended);
        Assert.Equal(track.Name, app.ViewModel.DeviceView?.Heading);
        Assert.Equal($"Into {track.Name}, as its first device", app.ViewModel.Browser.TargetText);

        Assert.True(app.ViewModel.Browser.InsertIntoActive(sine));
        app.Settle();
        await AppUnderTest.WaitUntilAsync(() => app.ViewModel.Tracks[0].StatusLine == Sine.DisplayName, "the track header to name its instrument");

        var audio = Assert.Single(app.Session.Project.Connections);
        Assert.Equal((SignalKind.Audio, SignalNode.Track(track.Id), SignalNode.Master), (audio.Kind, audio.Source, audio.Destination));
        Assert.True(app.ViewModel.Tracks[0].IsReady);
        Assert.Equal(Sine.DisplayName, app.ViewModel.Selection.Track.InstrumentText);
        Assert.True(app.Find<Button>("InstrumentButton").IsEffectivelyVisible);
        Assert.Equal("1 device", app.ViewModel.Selection.Track.Sound.DevicesText);
        Assert.Equal("Master", app.ViewModel.Selection.Track.AudioDestination?.Name);
        app.SaveFrame("daw-first-instrument-added");

        // One undo removes the device; the track keeps the audio path it was created with.
        app.ViewModel.UndoCommand.Execute(null);
        app.Settle();
        Assert.Empty(app.Session.Project.ChainOf(track.Id)?.Devices ?? []);
        Assert.Single(app.Session.Project.Connections);
    });

    [Fact]
    public Task GroupMembership_SetsTheInspectorsAudioDestination_AndUndoRestoresMaster() => HeadlessApp.RunAsync(async () =>
    {
        var session = new ProjectSession();
        var group = Track.Create("Bus", TrackRole.Group);
        session.Execute(TrackSetup.NewTrack(group, Signal.DeviceCatalog.BuiltIn.Lookup));
        await using var app = await AppUnderTest.OpenAsync(session);
        app.ViewModel.AddTrackCommand.Execute(null);
        app.Settle();
        var track = app.Session.Project.Sequence.Tracks.Single(t => t.Id != group.Id).Id;

        app.Session.Execute(GroupCommands.SetGroup(track, group.Id, Signal.DeviceCatalog.BuiltIn.Lookup));
        app.Settle();

        Assert.Equal(SignalNode.Track(group.Id), app.Session.Project.Connections.Single(c => c.Kind == SignalKind.Audio && c.Source == SignalNode.Track(track)).Destination);
        Assert.Equal("Bus", app.ViewModel.Tracks.Single(t => t.Id == track).Sound.AudioDestination);

        app.ViewModel.UndoCommand.Execute(null);
        app.Settle();
        Assert.Equal(SignalNode.Master, app.Session.Project.Connections.Single(c => c.Kind == SignalKind.Audio && c.Source == SignalNode.Track(track)).Destination);
    });

    [Fact]
    public Task ExternalMidi_OpensByItselfForATrackThatUsesHardware_AndKeepsTheMusiciansChoiceUntilTheSelectionChanges() => HeadlessApp.RunAsync(async () =>
    {
        var session = new ProjectSession();
        var notes = new[] { new NoteEvent(Tick.Zero, new TickSpan(240), MidiChannel.FromNumber(1), new NoteNumber(60), new Velocity(100)) };
        session.Execute(ProjectCommands.AddTrack(Track.FromEvents(TrackId.New(), "Hardware", notes)));
        session.Execute(ProjectCommands.AddTrack(Track.Create("Plugin", TrackRole.Hybrid)));
        await using var app = await AppUnderTest.OpenAsync(session);
        var section = app.Find<Expander>("HardwareSection");
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();
        Assert.False(section.IsExpanded);
        app.Click(section.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First(t => t.Name == "ExpanderHeader"));
        Assert.True(section.IsExpanded);
        app.Choose(AppUnderTest.ComboNamed(section, "MIDI output"), o => o is OutputOption { Name: "Synth" });

        app.ViewModel.Select(app.ViewModel.Tracks[1]);
        app.Settle();
        Assert.False(section.IsExpanded);
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();
        Assert.True(section.IsExpanded);
        Assert.Equal("Synth", app.Find<TextBlock>("HardwareSummary").Text);
        Assert.Equal("Synth", app.ViewModel.Tracks[0].StatusLine);

        // Closed by hand, it stays closed while the same track is selected, even as the project changes.
        section.IsExpanded = false;
        app.Settle();
        var hardware = app.Session.Project.Sequence.Tracks[0].Id;
        var output = TrackOutputs.Read(app.Session.Project, hardware);
        app.Session.Execute(ProjectCommands.SetTrackOutput(hardware, output with { Channel = MidiChannel.FromNumber(2) }));
        app.Settle();
        Assert.False(section.IsExpanded);
    });

    [Fact]
    public Task AHardwareProfile_IsNotOfferedAsADevice_AndIsUsedOnTheSelectedTrack() => HeadlessApp.RunAsync(async () =>
    {
        var profiles = ProfileCatalog.Empty.Add("gm", ProfileLoader.Load("""
            { "format": "bluestone-device-profile", "schemaVersion": 1, "id": "test.gm", "version": "1", "name": "Test GM", "manufacturer": "Test",
              "provenance": { "sources": ["t"], "contributors": ["t"], "license": "MIT", "redistributionConfirmed": true, "verification": "unverified" },
              "banks": [ { "id": "main", "name": "Main", "msb": 0, "lsb": 0, "programs": [ { "number": 1, "name": "Piano" } ] } ] }
            """u8));
        await using var app = await AppUnderTest.OpenAsync(profiles: profiles);
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.ViewModel.AddTrackCommand.Execute(null);
        app.Settle();
        var browser = app.ViewModel.Browser;

        Assert.DoesNotContain(browser.Items, i => i.Kind == BrowserItemKind.HardwareProfile);
        browser.ShowCategory(BrowserCategory.Hardware);
        var profile = Assert.Single(browser.Items);
        browser.SelectedItem = profile;
        app.Settle();
        var action = app.Find<Button>("ActionButton");
        Assert.Equal("Use on Track", AutomationProperties.GetName(action));
        Assert.Contains(action.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Use on Track");
        Assert.Equal("Sets Track 1's MIDI profile", browser.TargetText);

        app.Click(app.Find<Button>("ActionButton"));

        Assert.Equal("test.gm", app.Session.Project.Instruments.Single().Profile?.ProfileId);
        Assert.True(app.Find<Expander>("HardwareSection").IsExpanded);
        Assert.Equal("Test GM", app.ViewModel.Selection.Profile?.Name);
    });

    [Fact]
    public Task TheBrowsersAction_IsAvailableOnlyWhereItsFooterNamesAPlace() => HeadlessApp.RunAsync(async () =>
    {
        var profiles = ProfileCatalog.Empty.Add("gm", ProfileLoader.Load("""
            { "format": "bluestone-device-profile", "schemaVersion": 1, "id": "test.gm", "version": "1", "name": "Test GM",
              "provenance": { "sources": ["t"], "contributors": ["t"], "license": "MIT", "redistributionConfirmed": true, "verification": "unverified" },
              "banks": [] }
            """u8));
        await using var app = await AppUnderTest.OpenAsync(profiles: profiles);
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.Settle();
        var browser = app.ViewModel.Browser;
        var action = app.Find<Button>("ActionButton");

        // A device can create the first track; a hardware profile still needs an existing track.
        browser.SelectedItem = browser.Items.First(i => i.Kind == BrowserItemKind.Device);
        app.Settle();
        Assert.True(action.IsEffectivelyEnabled);
        Assert.Equal("Creates a new track with it", browser.TargetText);
        browser.ShowCategory(BrowserCategory.Hardware);
        browser.SelectedItem = browser.Items.Single();
        app.Settle();
        Assert.False(action.IsEffectivelyEnabled);
        Assert.Equal("Select a track to use this profile", browser.TargetText);

        app.ViewModel.AddTrackCommand.Execute(null);
        app.Settle();
        Assert.True(action.IsEffectivelyEnabled);
        browser.ShowCategory(BrowserCategory.All);
        browser.SelectedItem = browser.Items.First(i => i.Kind == BrowserItemKind.Device);
        app.Settle();
        Assert.True(action.IsEffectivelyEnabled);
    });

    [Fact]
    public Task EnterOnAFocusedBrowserResult_CreatesTheFirstTrackInsteadOfRenaming()
        => HeadlessApp.RunAsync(async () =>
        {
            await using var app = await AppUnderTest.OpenAsync();
            Assert.Empty(app.ViewModel.Tracks);
            app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
            app.ViewModel.Browser.ShowCategory(BrowserCategory.All);
            app.Settle();

            var browser = app.Find<BrowserView>("DockedBrowser");
            var list = AppUnderTest.Within<ListBox>(browser, control => control.Name == "ItemList");
            var item = app.ViewModel.Browser.Items.First(i => i.Definition is not null);
            app.ViewModel.Browser.SelectedItem = item;
            app.Settle();
            var row = list.ContainerFromItem(item) as ListBoxItem ?? throw new InvalidOperationException("The selected Browser result is not realized.");
            row.Focus();
            Assert.True(browser.IsKeyboardFocusWithin);
            Assert.True(app.Find<Panel>("BrowserDock").IsKeyboardFocusWithin);

            app.Press(Key.Enter);

            var track = Assert.Single(app.ViewModel.Tracks);
            Assert.Equal(item.Name, track.Name);
            Assert.Equal(item.Definition!.Id, Assert.Single(app.Session.Project.ChainOf(track.Id)!.Devices).Definition.Id);
        });

    [Fact]
    public Task DetachedViews_AreBroughtForwardWhereTheyAre_NotDockedAgainOrDuplicated() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync();
        app.ViewModel.AddTrackCommand.Execute(null);
        var workspace = app.ViewModel.Workspace;
        workspace.Browser.DetachCommand.Execute(null);
        var deviceView = workspace.Views.Single(v => v.DeviceView is not null);
        deviceView.DetachCommand.Execute(null);
        app.Settle();
        var windows = app.Window.OwnedWindows.OfType<ViewWindow>().ToList();
        Assert.Equal(2, windows.Count);
        var fronted = new List<WorkspaceView>();
        workspace.FrontRequested += (_, view) => fronted.Add(view);

        app.Click(app.Find<Button>("AddInstrumentButton"));

        Assert.True(workspace.Browser.IsDetached);
        Assert.True(deviceView.IsDetached);
        Assert.Single(workspace.DeviceViews);
        Assert.Equal(windows, app.Window.OwnedWindows.OfType<ViewWindow>());
        Assert.Equal([deviceView, workspace.Browser], fronted);
        Assert.Equal(BrowserCategory.Instruments, app.ViewModel.Browser.SelectedCategory.Category);

        app.Click(app.Find<Button>("DevicesButton"));
        Assert.Single(workspace.DeviceViews);
        Assert.True(deviceView.IsDetached);
        Assert.Equal(deviceView, fronted[^1]);
        foreach (var window in windows)
        {
            window.Close();
        }
    });

    [Fact]
    public Task AnInstrumentWhoseWorkerCrashes_MarksItsTrackRow_AndRestartingClearsIt() => HeadlessApp.RunAsync(async () =>
    {
        await using var plugins = Plugins();
        PluginDeviceHost? bridge = null;
        await using var app = await AppUnderTest.OpenAsync(plugins: s => bridge = new PluginDeviceHost(plugins, s, [Sine]));
        app.ViewModel.AddTrackCommand.Execute(null);
        app.Settle();
        Assert.True(app.ViewModel.DeviceView!.InsertAt(0, PluginDeviceHost.DefinitionOf(Sine)));
        app.Settle();
        var panel = app.ViewModel.DeviceView.Devices.Single();
        await AppUnderTest.WaitUntilAsync(() => panel.Status == "Running", "the plugin to run");
        var row = app.ViewModel.Tracks[0];
        Assert.Equal(Sine.DisplayName, row.StatusLine);

        using (var worker = System.Diagnostics.Process.GetProcessById(bridge!.InstanceOf(panel.Id)!.WorkerProcessId!.Value))
        {
            worker.Kill();
        }

        await AppUnderTest.WaitUntilAsync(() => row.StatusLine == $"{Sine.DisplayName} · Unavailable", "the track row to show the crash");
        Assert.True(row.NeedsAttention);

        await panel.RestartCommand.ExecuteAsync(null);
        await AppUnderTest.WaitUntilAsync(() => row.StatusLine == Sine.DisplayName, "the track row to recover");
        Assert.True(row.IsReady);
    });
}
