using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.VisualTree;
using Bluestone.Application.Editing;
using Bluestone.Application.Sessions;
using Bluestone.Desktop.Controls;
using Bluestone.Desktop.Theme;
using Bluestone.Desktop.Views;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;

namespace Bluestone.Tests.Ui;

/// <summary>
/// The device-centric workspace in the real window (ADR 0036): the Device View and Browser are there, a Browser item dropped on a
/// chain lands at the marked gap, views detach into their own windows, and the design tokens and code palette agree. Frames are
/// saved at laptop and desktop sizes for looking at.
/// </summary>
public sealed class DeviceViewTests
{
    private static ProjectSession TwoTracks()
    {
        var session = new ProjectSession();
        session.Execute(ProjectCommands.AddTrack(Track.Create("Lead", TrackRole.Instrument)));
        session.Execute(ProjectCommands.AddTrack(Track.Create("Pad", TrackRole.Instrument)));
        return session;
    }

    private static DeviceDefinition Definition(string name) => Signal.DeviceCatalog.BuiltIn.Definitions.Single(d => d.Name == name);

    private static async Task<AppUnderTest> OpenWithChainAsync(double width, double height)
    {
        var app = await AppUnderTest.OpenAsync(TwoTracks());
        app.Window.Width = width;
        app.Window.Height = height;
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();
        var view = app.ViewModel.DeviceView!;
        view.InsertAt(0, Definition("Transpose"));
        view.InsertAt(1, Definition("Event Filter"));
        view.InsertAt(2, Definition("Arpeggiator"));
        app.Settle();
        return app;
    }

    [Fact]
    public Task TheDeviceViewAndBrowser_AreInTheWorkspace_AndShowTheSelectedTracksChain() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.Settle();

        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        var chain = AppUnderTest.Within<ItemsControl>(deviceView, c => c.Name == "Chain");
        Assert.Equal(3, chain.ItemCount);
        Assert.True(app.Find<BrowserView>("DockedBrowser").IsEffectivelyVisible);
        var knob = deviceView.GetVisualDescendants().OfType<Knob>().First(k => k.IsEffectivelyVisible);
        Assert.Equal(Palette.Accent, knob.Accent);
        var switches = deviceView.GetVisualDescendants().OfType<TextKey>().Where(t => t.Classes.Contains("paramSwitch") && t.IsEffectivelyVisible).ToList();
        Assert.Equal(4, switches.Count);
        app.Click(switches[0]);
        Assert.Equal(0, app.ViewModel.DeviceView!.Devices[1].Parameters[0].Value);
        Assert.Equal("Lead", AppUnderTest.Within<TextBlock>(deviceView, t => t.Name == "HeadingText").Text);

        app.ViewModel.Select(app.ViewModel.Tracks[1]);
        app.Settle();
        Assert.Equal("Pad", AppUnderTest.Within<TextBlock>(deviceView, t => t.Name == "HeadingText").Text);
        Assert.Equal(0, chain.ItemCount);
        app.SaveFrame("device-view-empty-chain");
    });

    [Fact]
    public Task AnEmptyChain_IsOneCompositionBetweenItsBoundaries_ThatSayWhereTheSignalComesFromAndGoes() => HeadlessApp.RunAsync(async () =>
    {
        var session = new ProjectSession();
        var group = Track.Create("Bus", TrackRole.Group);
        session.Execute(TrackSetup.NewTrack(group, Signal.DeviceCatalog.BuiltIn.Lookup));
        await using var app = await AppUnderTest.OpenAsync(session);
        app.Window.Width = 1440;
        app.Window.Height = 900;
        app.ViewModel.Workspace.Browser.CollapseCommand.Execute(null);
        app.ViewModel.AddTrackCommand.Execute(null);
        app.Settle();
        var track = app.ViewModel.Tracks.Single(t => t.Id != group.Id);
        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        var slot = AppUnderTest.Within<Panel>(deviceView, p => p.Name == "EmptySlot");
        var input = AppUnderTest.Within<TextBlock>(deviceView, t => t.Name == "InputText");
        var output = AppUnderTest.Within<TextBlock>(deviceView, t => t.Name == "OutputText");

        Assert.True(slot.IsEffectivelyVisible);
        Assert.Equal("Track", input.Text);
        Assert.Equal("Master", output.Text);
        var inNode = input.TranslatePoint(default, deviceView)!.Value;
        var slotAt = slot.TranslatePoint(default, deviceView)!.Value;
        // An audio track's chain ends in its channel's Out strip, which says where the channel goes in its footer.
        var outCard = AppUnderTest.Within<Border>(deviceView, b => b.Name == "OutStripCard");
        Assert.True(outCard.IsEffectivelyVisible);
        Assert.False(AppUnderTest.Within<Border>(deviceView, b => b.Name == "OutMeterCard").IsVisible);
        Assert.Contains(outCard.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "→ Master");
        var outNode = outCard.TranslatePoint(default, deviceView)!.Value;
        Assert.True(inNode.X < slotAt.X && slotAt.X + slot.Bounds.Width < outNode.X, "IN, the empty slot, and OUT read left to right.");

        app.Session.Execute(GroupCommands.SetGroup(track.Id, group.Id, Signal.DeviceCatalog.BuiltIn.Lookup));
        app.Settle();

        var browse = AppUnderTest.Within<Button>(deviceView, b => b.Name == "BrowseEmptyChainButton");
        Assert.Equal("Browse Instruments", browse.Content);
        Assert.Equal("Browse Instruments", AutomationProperties.GetName(browse));
        app.Click(browse);
        Assert.True(app.ViewModel.Workspace.Browser.IsDocked);
        Assert.Equal(Presentation.BrowserCategory.Instruments, app.ViewModel.Browser.SelectedCategory.Category);

        Assert.Equal(SignalNode.Track(group.Id), app.ViewModel.Selection.Track.AudioDestinationChoices.Single(o => o.Destination == SignalNode.Track(group.Id) && !o.IsMixed).Destination);
        Assert.Equal("Bus", output.Text);
        Assert.DoesNotContain("unrouted", output.Classes);

        // A device dragged over the empty chain lights the slot, and lands as the first device.
        var over = slot.TranslatePoint(new Point(slot.Bounds.Width / 2, slot.Bounds.Height / 2), app.Window)!.Value;
        var transfer = ChainDrag.Insert(Definition("Arpeggiator")).ToTransfer();
        app.Window.DragDrop(over, RawDragEventType.DragEnter, transfer, DragDropEffects.Copy | DragDropEffects.Move, RawInputModifiers.None);
        app.Settle();
        Assert.Contains("dropTarget", slot.Classes);
        Assert.False(AppUnderTest.Within<Control>(deviceView, c => c.Name == "InsertionMarker").IsVisible);
        app.SaveFrame("device-view-empty-drop");
        app.Window.DragDrop(over, RawDragEventType.Drop, transfer, DragDropEffects.Copy | DragDropEffects.Move, RawInputModifiers.None);
        app.Settle();

        Assert.Equal(["Arpeggiator"], app.Session.Project.ChainOf(track.Id)!.Devices.Select(d => d.DisplayName));
        Assert.DoesNotContain("dropTarget", slot.Classes);
        Assert.False(slot.IsEffectivelyVisible);
        app.SaveFrame("device-view-unrouted");
    });

    [Fact]
    public Task TheOutStrips_ShowInMixer_ScrollsItsStripIntoSight_AndEveryMeterFollowsTheZeroDbNotchSetting() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync(new ProjectSession());
        app.Window.Width = 1100;
        app.Window.Height = 720;
        for (var i = 0; i < 14; i++)
        {
            app.ViewModel.AddTrackCommand.Execute(null);
        }

        app.Settle();
        var last = app.ViewModel.Tracks[^1];
        app.ViewModel.Select(last);
        app.Settle();
        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        var outCard = AppUnderTest.Within<Border>(deviceView, b => b.Name == "OutStripCard");
        var outMeter = outCard.GetVisualDescendants().OfType<LedLadderMeter>().Single();
        Assert.True(outMeter.ShowZeroDbNotch);

        // ↗ is the view model's command: it shows the Mixer and the strip scrolls into sight there, the last of many.
        app.Click(outCard.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Show in Mixer"));
        app.Settle();
        await app.SettleTransitionsAsync();
        var mixer = AppUnderTest.Within<MixerConsoleView>(app.Window, _ => true);
        var strips = mixer.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == "TrackStrips");
        var scroller = strips.FindAncestorOfType<ScrollViewer>()!;
        var strip = strips.ContainerFromItem(app.ViewModel.MixerConsole.Tracks.Single(t => t.Id == last.Id))!;
        var at = strip.TranslatePoint(default, scroller)!.Value;
        Assert.True(scroller.Offset.X > 0, "The Mixer scrolled.");
        Assert.True(at.X >= 0 && at.X + strip.Bounds.Width <= scroller.Viewport.Width + 0.5, $"The strip is in sight (at {at.X}, viewport {scroller.Viewport.Width}).");

        // The setting reaches every meter: the Mixer's strips (Master too) as well as the Out strip's.
        var mixerMeters = mixer.GetVisualDescendants().OfType<LedLadderMeter>().ToList();
        Assert.NotEmpty(mixerMeters);
        Assert.All(mixerMeters, m => Assert.True(m.ShowZeroDbNotch));
        app.ViewModel.Display.ShowZeroDbNotch = false;
        app.Settle();
        Assert.All(mixer.GetVisualDescendants().OfType<LedLadderMeter>(), m => Assert.False(m.ShowZeroDbNotch));
        Assert.False(outMeter.ShowZeroDbNotch);
        app.ViewModel.Display.ShowZeroDbNotch = true;
        app.Settle();
        Assert.True(outMeter.ShowZeroDbNotch);
    });

    [Fact]
    public Task TheSeamBeforeOut_MetersTheChainsOutput_EvenWhenTheChainIsEmpty() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync(new ProjectSession());
        app.ViewModel.AddTrackCommand.Execute(null);
        app.Settle();
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();
        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        var view = app.ViewModel.DeviceView!;
        await AppUnderTest.WaitUntilAsync(() => view.OutStrip is not null, "the track's Out strip");
        ChainJunction Trail() => AppUnderTest.Within<Border>(deviceView, b => b.Name == "TrailLink").GetVisualDescendants().OfType<ChainJunction>().Single();

        // Empty, the chain's input is its output: the seam before the Out strip meters it, takes focus, and clears its clip.
        Assert.True(view.IsEmpty);
        var trail = Trail();
        Assert.True(trail.IsEffectivelyVisible);
        Assert.Same(view.Input, trail.Signal);
        Assert.True(trail.Focusable);
        view.Input.Levels.Update(new Bluestone.Audio.MeterReading(1.2f, 1.1f, 0.6f, 0.5f) { LastOverTimestamp = System.Diagnostics.Stopwatch.GetTimestamp() }, System.Diagnostics.Stopwatch.GetTimestamp());
        app.Settle();
        Assert.True(trail.Ladder.IsClipped);
        Assert.True(trail.Focus(NavigationMethod.Tab));
        app.Press(Key.Delete);
        Assert.False(view.Input.Levels.Clipped);
        Assert.Single(app.ViewModel.Tracks);

        // With a device, it is that device's output.
        view.InsertAt(0, Definition("Transpose"));
        app.Settle();
        Assert.Same(view.Devices[^1].Output, Trail().Signal);
        Assert.Same(view.OutputJunction, Trail().Signal);
    });

    [Fact]
    public Task TheOutStripsFocusedClipLamp_KeepsTheKeysItsMenuShows_OnATrackAndOnMaster() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync(new ProjectSession());
        app.ViewModel.AddTrackCommand.Execute(null);
        app.Settle();
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();
        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        var reading = new Bluestone.Audio.MeterReading(0.4f, 0.4f, 0.2f, 0.2f);
        app.ViewModel.MixerConsole.MeterSource = _ => reading;
        var timestamp = System.Diagnostics.Stopwatch.GetTimestamp();

        // An over on the channel, and one at the chain's input seam, then quiet again: both lamps stay lit.
        void Clip()
        {
            reading = new Bluestone.Audio.MeterReading(1.2f, 1.1f, 0.6f, 0.5f) { LastOverTimestamp = System.Diagnostics.Stopwatch.GetTimestamp() };
            app.ViewModel.MixerConsole.RefreshMeters(++timestamp);
            app.ViewModel.DeviceView!.Input.Levels.Update(reading, timestamp);
            reading = new Bluestone.Audio.MeterReading(0.4f, 0.4f, 0.2f, 0.2f);
            app.ViewModel.MixerConsole.RefreshMeters(++timestamp);
            app.ViewModel.OnFrame();
            app.Settle();
        }

        Button FocusedLamp()
        {
            var lamp = deviceView.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("outClip") && b.IsEffectivelyVisible);
            var menu = lamp.ContextMenu!.Items.OfType<MenuItem>().ToList();
            Assert.Equal(new KeyGesture(Key.Delete), menu.Single(i => i.Header as string == "Clear Clip").InputGesture);
            Assert.Equal(ClipLamp.ClearAllGesture, menu.Single(i => i.Classes.Contains("clearAllClips")).InputGesture);
            Assert.True(lamp.Focus(NavigationMethod.Tab));
            return lamp;
        }

        // A track: Delete clears its own lamp and leaves the seam's; Alt+Delete clears every lamp in the chain.
        var view = app.ViewModel.DeviceView!;
        await AppUnderTest.WaitUntilAsync(() => view.OutStrip is not null, "the track's Out strip");
        Clip();
        Assert.True(view.OutStrip!.IsClipped);
        Assert.True(view.Input.Levels.Clipped);
        FocusedLamp();
        app.Press(Key.Delete);
        Assert.False(view.OutStrip.IsClipped);
        Assert.True(view.Input.Levels.Clipped);
        Assert.Single(app.ViewModel.Tracks); // the window's Delete (delete the selection) does not take it
        Clip();
        FocusedLamp();
        app.Press(Key.Delete, RawInputModifiers.Alt);
        Assert.False(view.OutStrip.IsClipped);
        Assert.False(view.Input.Levels.Clipped);

        // Master's chain ends in the Master strip, whose lamp keeps the same keys (Backspace, the Mac's delete, alike).
        app.ViewModel.MixerConsole.Master.OpenChainCommand.Execute(null);
        await AppUnderTest.WaitUntilAsync(() => app.ViewModel.DeviceView?.OutMasterStrip is not null, "the Master chain's Out strip");
        view = app.ViewModel.DeviceView!;
        Clip();
        Assert.True(view.OutMasterStrip!.IsClipped);
        Assert.True(view.Input.Levels.Clipped);
        FocusedLamp();
        app.Press(Key.Back);
        Assert.False(view.OutMasterStrip.IsClipped);
        Assert.True(view.Input.Levels.Clipped);
        Clip();
        FocusedLamp();
        app.Press(Key.Back, RawInputModifiers.Alt);
        Assert.False(view.OutMasterStrip.IsClipped);
        Assert.False(view.Input.Levels.Clipped);
    });

    [Fact]
    public Task AKnob_NudgesASteppedParameterOneStep_AndAContinuousOneFinely() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);
        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        var vm = app.ViewModel.DeviceView!;
        Knob KnobFor(int device, ParameterId id) => deviceView.GetVisualDescendants().OfType<Knob>().Single(k => k.DataContext == vm.Devices[device].Parameters.Single(p => p.Id == id));
        double ValueOf(int device, ParameterId id) => vm.Devices[device].Parameters.Single(p => p.Id == id).Value;

        // Arpeggiator Rate: 0 to 3 in three steps, default 2. The arrow keys and the wheel move one position, with or without Shift.
        var rate = KnobFor(2, BuiltInDevices.ArpeggiatorRate);
        rate.Focus();
        app.Press(Key.Left);
        app.Settle();
        Assert.Equal(1, ValueOf(2, BuiltInDevices.ArpeggiatorRate));
        app.Press(Key.Right, RawInputModifiers.Shift);
        app.Settle();
        Assert.Equal(2, ValueOf(2, BuiltInDevices.ArpeggiatorRate));
        app.Window.MouseWheel(app.InWindow(rate, new Point(rate.Bounds.Width / 2, rate.Bounds.Height / 2)), new Vector(0, 1));
        app.Settle();
        Assert.Equal(3, ValueOf(2, BuiltInDevices.ArpeggiatorRate));

        // Dragging stores a step too: 70 px down is 1.3 positions of Rate's range, so 3 is stored as 2, not 1.69.
        var middle = new Point(rate.Bounds.Width / 2, rate.Bounds.Height / 2);
        app.Drag(rate, middle, middle + new Vector(0, 70));
        var arpeggiator = app.ViewModel.Project.Chains.SelectMany(c => c.Devices).Single(d => d.Id == vm.Devices[2].Id);
        Assert.Equal(BuiltInDevices.Arpeggiator.Parameters[0].ToStored(2), arpeggiator.ValueOf(BuiltInDevices.ArpeggiatorRate));

        // Transpose: one semitone per press, not two.
        var semitones = KnobFor(0, BuiltInDevices.TransposeSemitones);
        semitones.Focus();
        app.Press(Key.Right);
        app.Settle();
        Assert.Equal(1, ValueOf(0, BuiltInDevices.TransposeSemitones));

        // Arpeggiator Gate is continuous: 2% of its range, or 0.2% with Shift.
        var gate = KnobFor(2, BuiltInDevices.ArpeggiatorGate);
        Assert.Equal(0, gate.Step);
        var before = ValueOf(2, BuiltInDevices.ArpeggiatorGate);
        gate.Focus();
        app.Press(Key.Right, RawInputModifiers.Shift);
        app.Settle();
        Assert.InRange(ValueOf(2, BuiltInDevices.ArpeggiatorGate) - before, 0.0005, 0.005);
    });

    [Fact]
    public Task TheBrowsersInsertButton_DoesWhatReturnDoes_EvenWithNoDeviceViewShowingAChain() => HeadlessApp.RunAsync(async () =>
    {
        var session = TwoTracks();
        session.Execute(DeviceCommands.AddRack(DeviceChain.Create(ChainOwner.Rack, "Rack 1")));
        await using var app = await AppUnderTest.OpenAsync(session);
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.ViewModel.DeviceView!.Host!.CollapseCommand.Execute(null);
        app.Settle();
        var browser = app.ViewModel.Browser;
        Assert.False(browser.HasTarget);

        // A rack opens in a Device View: it needs no chain to insert into.
        browser.SelectedItem = browser.Items.Single(i => i.Kind == Presentation.BrowserItemKind.Rack);
        app.Settle();
        var insert = AppUnderTest.Within<Button>(app.Find<BrowserView>("DockedBrowser"), b => b.Name == "ActionButton");
        Assert.True(insert.IsEffectivelyEnabled);
        app.Click(insert);
        app.Settle();

        Assert.Equal("Rack: Rack 1", AppUnderTest.Within<TextBlock>(app.Find<ContentControl>("DockedDeviceView"), t => t.Name == "HeadingText").Text);
    });

    [Fact]
    public Task ABrowserItemDroppedOnTheChain_IsInsertedAtTheGapUnderThePointer() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);
        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        var chain = AppUnderTest.Within<ItemsControl>(deviceView, c => c.Name == "Chain");
        var first = (Control)chain.ContainerFromIndex(0)!;
        var second = (Control)chain.ContainerFromIndex(1)!;

        // Between the first and second panels: right of the first's centre, left of the second's.
        var left = first.TranslatePoint(new Point(first.Bounds.Width * 0.9, 60), app.Window)!.Value;
        var right = second.TranslatePoint(new Point(second.Bounds.Width * 0.1, 60), app.Window)!.Value;
        var point = new Point((left.X + right.X) / 2, left.Y);
        var transfer = ChainDrag.Insert(Definition("Transpose")).ToTransfer();

        app.Window.DragDrop(point, RawDragEventType.DragEnter, transfer, DragDropEffects.Copy | DragDropEffects.Move, RawInputModifiers.None);
        app.Settle();
        Assert.True(AppUnderTest.Within<Control>(deviceView, c => c.Name == "InsertionMarker").IsVisible);
        app.SaveFrame("device-view-insertion-marker");

        app.Window.DragDrop(point, RawDragEventType.Drop, transfer, DragDropEffects.Copy | DragDropEffects.Move, RawInputModifiers.None);
        app.Settle();

        var chainState = app.Session.Project.ChainOf(app.ViewModel.Tracks[0].Id)!;
        Assert.Equal(["Transpose", "Transpose", "Event Filter", "Arpeggiator"], chainState.Devices.Select(d => d.DisplayName));
        Assert.Equal(1, app.ViewModel.DeviceView!.SelectedDevice!.Index);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheInsertionMarker_MatchesTheMeasuredPanelHeightAndTop(bool move) => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 1200);
        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        var chainArea = AppUnderTest.Within<Panel>(deviceView, p => p.Name == "ChainArea");
        var chain = AppUnderTest.Within<ItemsControl>(deviceView, c => c.Name == "Chain");
        var first = (Control)chain.ContainerFromIndex(0)!;
        var second = (Control)chain.ContainerFromIndex(1)!;
        var panel = AppUnderTest.Within<Border>(first, b => b.Classes.Contains("devicePanel"));
        var marker = AppUnderTest.Within<Border>(deviceView, b => b.Name == "InsertionMarker");
        var left = first.TranslatePoint(new Point(first.Bounds.Width * 0.9, panel.Bounds.Height / 2), app.Window)!.Value;
        var right = second.TranslatePoint(new Point(second.Bounds.Width * 0.1, panel.Bounds.Height / 2), app.Window)!.Value;
        var point = new Point((left.X + right.X) / 2, left.Y);
        var vm = app.ViewModel.DeviceView!;
        var transfer = (move ? ChainDrag.Move(vm.Devices[2].Id, vm) : ChainDrag.Insert(Definition("Transpose"))).ToTransfer();

        app.Window.DragDrop(point, RawDragEventType.DragEnter, transfer, DragDropEffects.Copy | DragDropEffects.Move, RawInputModifiers.None);
        app.Settle();

        Assert.True(marker.IsVisible);
        var panelTop = panel.TranslatePoint(default, chainArea)!.Value.Y;
        var markerTop = marker.TranslatePoint(default, chainArea)!.Value.Y;
        Assert.InRange(Math.Abs(panel.Bounds.Height - marker.Bounds.Height), 0, 0.5);
        Assert.InRange(Math.Abs(panelTop - markerTop), 0, 0.5);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheReplacementFeedback_MatchesItsMeasuredPanel(bool collapsed) => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 1200);
        var view = app.ViewModel.DeviceView!;
        if (collapsed)
        {
            view.Devices[0].IsCollapsed = true;
            app.Settle();
        }

        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        var chainArea = AppUnderTest.Within<Panel>(deviceView, p => p.Name == "ChainArea");
        var chain = AppUnderTest.Within<ItemsControl>(deviceView, c => c.Name == "Chain");
        var first = (Control)chain.ContainerFromIndex(0)!;
        var panel = AppUnderTest.Within<Border>(first, b => b.Classes.Contains("devicePanel"));
        var overlay = AppUnderTest.Within<Border>(deviceView, b => b.Name == "ReplaceOverlay");
        var transfer = ChainDrag.Insert(Definition("Arpeggiator")).ToTransfer();
        var point = panel.TranslatePoint(new Point(panel.Bounds.Width / 2, panel.Bounds.Height / 2), app.Window)!.Value;

        app.Window.DragDrop(point, RawDragEventType.DragEnter, transfer, DragDropEffects.Copy | DragDropEffects.Move, RawInputModifiers.None);
        app.Settle();

        Assert.True(overlay.IsVisible);
        var panelOrigin = panel.TranslatePoint(default, chainArea)!.Value;
        var overlayOrigin = overlay.TranslatePoint(default, chainArea)!.Value;
        Assert.InRange(Math.Abs(panelOrigin.X - overlayOrigin.X), 0, 0.5);
        Assert.InRange(Math.Abs(panelOrigin.Y - overlayOrigin.Y), 0, 0.5);
        Assert.InRange(Math.Abs(panel.Bounds.Width - overlay.Bounds.Width), 0, 0.5);
        Assert.InRange(Math.Abs(panel.Bounds.Height - overlay.Bounds.Height), 0, 0.5);
        if (collapsed)
        {
            Assert.InRange(Math.Abs(30 - panel.Bounds.Width), 0, 0.5);
        }
    });

    [Fact]
    public Task ADeviceCard_DoesNotStretchWhenItsViewWindowHeightGrows() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);
        var view = app.ViewModel.Workspace.DetailDeviceView!;
        view.DetachCommand.Execute(null);
        app.Settle();
        var window = Assert.Single(app.Window.OwnedWindows.OfType<ViewWindow>());
        var deviceView = window.GetVisualDescendants().OfType<DeviceViewControl>().Single();
        var chainArea = AppUnderTest.Within<Panel>(deviceView, p => p.Name == "ChainArea");
        var chain = AppUnderTest.Within<ItemsControl>(deviceView, c => c.Name == "Chain");
        var first = (Control)chain.ContainerFromIndex(0)!;
        var panel = AppUnderTest.Within<Border>(first, b => b.Classes.Contains("devicePanel"));
        var initialWindowHeight = window.Bounds.Height;
        var initialAvailableHeight = chainArea.Bounds.Height;
        var initialCardHeight = panel.Bounds.Height;

        window.Height = initialWindowHeight + 300;
        app.Settle();

        Assert.True(window.Bounds.Height > initialWindowHeight);
        Assert.True(chainArea.Bounds.Height > initialAvailableHeight, "The chain has more vertical space after the window grows.");
        Assert.InRange(Math.Abs(panel.Bounds.Height - initialCardHeight), 0, 0.5);
    });

    [Fact]
    public Task DropFeedback_ClearsOnLeaveAndOnAnInvalidMove() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);
        var view = app.ViewModel.DeviceView!;
        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        var marker = AppUnderTest.Within<Border>(deviceView, b => b.Name == "InsertionMarker");
        var overlay = AppUnderTest.Within<Border>(deviceView, b => b.Name == "ReplaceOverlay");
        var chain = AppUnderTest.Within<ItemsControl>(deviceView, c => c.Name == "Chain");
        var first = (Control)chain.ContainerFromIndex(0)!;
        var replacePoint = first.TranslatePoint(new Point(first.Bounds.Width / 2, first.Bounds.Height / 2), app.Window)!.Value;
        var insertPoint = first.TranslatePoint(new Point(first.Bounds.Width * 0.9, first.Bounds.Height / 2), app.Window)!.Value;
        var insert = ChainDrag.Insert(Definition("Transpose")).ToTransfer();

        app.Window.DragDrop(replacePoint, RawDragEventType.DragEnter, insert, DragDropEffects.Copy | DragDropEffects.Move, RawInputModifiers.None);
        app.Settle();
        Assert.True(overlay.IsVisible);

        app.Window.DragDrop(replacePoint, RawDragEventType.DragLeave, insert, DragDropEffects.Copy | DragDropEffects.Move, RawInputModifiers.None);
        app.Settle();
        Assert.False(marker.IsVisible);
        Assert.False(overlay.IsVisible);

        app.Window.DragDrop(insertPoint, RawDragEventType.DragOver, insert, DragDropEffects.Copy | DragDropEffects.Move, RawInputModifiers.None);
        app.Settle();
        Assert.True(marker.IsVisible);

        var invalidMove = ChainDrag.Move(new DeviceId(Guid.NewGuid()), view).ToTransfer();
        app.Window.DragDrop(insertPoint, RawDragEventType.DragOver, invalidMove, DragDropEffects.Move, RawInputModifiers.None);
        app.Settle();
        Assert.False(marker.IsVisible);
        Assert.False(overlay.IsVisible);
    });

    [Fact]
    public Task FitDeviceViewMenuItem_IsDetachedOnly_AndFitsInsideItsWorkAreaWithoutDisablingChainScroll() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);

        var dockedMenu = AppUnderTest.Within<Button>(app.Find<ContentControl>("DockedDeviceView"), b => b.Name == "ViewMenuButton");
        dockedMenu.Flyout!.ShowAt(dockedMenu);
        app.Settle();
        var dockedItem = ((MenuFlyout)dockedMenu.Flyout).Items.OfType<MenuItem>().Single(i => i.Name == "FitDeviceViewMenuItem");
        Assert.Equal("Fit window to device chain", dockedItem.Header);
        Assert.False(dockedItem.IsVisible);
        dockedMenu.Flyout.Hide();

        var view = app.ViewModel.Workspace.NewDeviceView();
        var deviceView = view.DeviceView!;
        for (var index = deviceView.Devices.Count; index < 14; index++)
        {
            deviceView.InsertAt(index, Definition("Transpose"));
        }

        view.DetachCommand.Execute(null);
        app.Settle();
        var window = Assert.Single(app.Window.OwnedWindows.OfType<ViewWindow>());
        var detachedControl = window.GetVisualDescendants().OfType<DeviceViewControl>().Single();
        var detachedMenu = AppUnderTest.Within<Button>(detachedControl, b => b.Name == "ViewMenuButton");
        detachedMenu.Flyout!.ShowAt(detachedMenu);
        app.Settle();
        var fitItem = ((MenuFlyout)detachedMenu.Flyout).Items.OfType<MenuItem>().Single(i => i.Name == "FitDeviceViewMenuItem");
        Assert.True(fitItem.IsVisible);
        Assert.Equal("Fit window to device chain", fitItem.Header);

        app.Click(fitItem);
        app.Settle();

        var screen = window.Screens?.ScreenFromWindow(window);
        Assert.NotNull(screen);
        var workArea = screen.WorkingArea;
        var desktopUnitsPerDip = OperatingSystem.IsMacOS() ? 1 : screen.Scaling;
        var width = window.Bounds.Width * desktopUnitsPerDip;
        var height = window.Bounds.Height * desktopUnitsPerDip;
        Assert.True(window.Position.X >= workArea.X);
        Assert.True(window.Position.Y >= workArea.Y);
        Assert.True(window.Position.X + width <= workArea.Right);
        Assert.True(window.Position.Y + height <= workArea.Bottom);
        Assert.True(window.Bounds.Width <= workArea.Width * 0.9 / desktopUnitsPerDip);
        Assert.True(window.Bounds.Height <= workArea.Height * 0.5 / desktopUnitsPerDip);
        var scroller = AppUnderTest.Within<ScrollViewer>(detachedControl, c => c.Name == "ChainScroller");
        Assert.True(scroller.Extent.Width > scroller.Viewport.Width, "A long chain remains horizontally scrollable after fitting the window.");
        Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, scroller.HorizontalScrollBarVisibility);
    });

    [Fact]
    public Task FitDeviceChain_ShrinksAWideWindowToAShortChain() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);
        var view = app.ViewModel.Workspace.NewDeviceView();
        view.DetachCommand.Execute(null);
        app.Settle();
        var window = Assert.Single(app.Window.OwnedWindows.OfType<ViewWindow>());
        var detachedControl = window.GetVisualDescendants().OfType<DeviceViewControl>().Single();
        window.Width = 1300;
        app.Settle();
        Assert.True(detachedControl.TryGetFitContentSize(out var content));

        window.FitDeviceChain(detachedControl);
        app.Settle();

        Assert.True(content.Width < 1300, $"A three-device chain measures narrower than the window ({content.Width}).");
        Assert.InRange(window.Bounds.Width, window.MinWidth, content.Width + 0.5);
    });

    [Fact]
    public void FitGeometry_ConvertsDipsToScaledDesktopUnits()
    {
        var workArea = new PixelRect(100, 50, 2880, 1800);

        Assert.True(ViewWindow.TryCalculateFitGeometry(
            new Size(2000, 1200),
            workArea,
            new PixelPoint(4000, 4000),
            1.5,
            new Size(200, 200),
            out var size,
            out var position));

        Assert.Equal(new Size(1728, 600), size);
        Assert.Equal(new PixelPoint(388, 950), position);
        Assert.True(size.Width * 1.5 <= workArea.Width * 0.9);
        Assert.True(size.Height * 1.5 <= workArea.Height * 0.5);
        Assert.True(position.X + size.Width * 1.5 <= workArea.Right);
        Assert.True(position.Y + size.Height * 1.5 <= workArea.Bottom);
    }

    [Fact]
    public void FitGeometry_DeclinesWhenScreenCapIsBelowWindowMinimum()
    {
        Assert.False(ViewWindow.TryCalculateFitGeometry(
            new Size(400, 500),
            new PixelRect(0, 0, 1600, 720),
            new PixelPoint(0, 0),
            2,
            new Size(200, 200),
            out var size,
            out var position));

        Assert.Equal(default, size);
        Assert.Equal(default, position);
    }

    [Fact]
    public Task ADeviceDraggedAlongTheChain_MovesToTheGap() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);
        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        var chain = AppUnderTest.Within<ItemsControl>(deviceView, c => c.Name == "Chain");
        var last = (Control)chain.ContainerFromIndex(2)!;
        var vm = app.ViewModel.DeviceView!;
        var transfer = ChainDrag.Move(vm.Devices[0].Id, vm).ToTransfer();
        var point = last.TranslatePoint(new Point(last.Bounds.Width * 0.9, 60), app.Window)!.Value;

        app.Window.DragDrop(point, RawDragEventType.DragEnter, transfer, DragDropEffects.Move, RawInputModifiers.None);
        app.Window.DragDrop(point, RawDragEventType.Drop, transfer, DragDropEffects.Move, RawInputModifiers.None);
        app.Settle();

        Assert.Equal(["Event Filter", "Arpeggiator", "Transpose"], vm.Devices.Select(d => d.Name));
    });

    [Fact]
    public Task CollapsingADeviceInOneView_LeavesItExpandedInAnother_AndADetachedViewGetsItsOwnWindow() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);
        var first = app.ViewModel.DeviceView!;
        var second = app.ViewModel.Workspace.NewDeviceView();
        second.DeviceView!.IsLocked = true;
        second.DetachCommand.Execute(null);
        app.Settle();

        var window = Assert.Single(app.Window.OwnedWindows.OfType<ViewWindow>());
        Assert.True(window.IsVisible);
        first.Devices[1].IsCollapsed = true;
        app.Settle();

        Assert.False(second.DeviceView.Devices[1].IsCollapsed);
        Assert.Equal(first.Devices.Select(d => d.Id), second.DeviceView.Devices.Select(d => d.Id));
        window.Width = 900;
        window.Height = 340;
        app.SaveFrame("device-view-detached", window);
        app.SaveFrame("device-view-collapsed-in-main");

        window.Close();
        app.Settle();
        Assert.True(second.IsDocked);
    });

    [Fact]
    public Task TheNewDeviceViewMenuItem_WorksInADetachedWindow() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);
        var view = app.ViewModel.Workspace.NewDeviceView();
        view.DetachCommand.Execute(null);
        app.Settle();
        var window = Assert.Single(app.Window.OwnedWindows.OfType<ViewWindow>());
        var count = app.ViewModel.Workspace.DeviceViews.Count();

        var menuButton = AppUnderTest.Within<Button>(window.GetVisualDescendants().OfType<DeviceViewControl>().Single(), b => b.Name == "ViewMenuButton");
        menuButton.Flyout!.ShowAt(menuButton);
        app.Settle();
        var item = ((MenuFlyout)menuButton.Flyout).Items.OfType<MenuItem>().Single(i => (string?)i.Header == "New Device View");

        Assert.NotNull(item.Command);
        item.Command.Execute(null);
        app.Settle();
        Assert.Equal(count + 1, app.ViewModel.Workspace.DeviceViews.Count());
        menuButton.Flyout.Hide();
    });

    [Fact]
    public Task AMissingDevice_ShowsOnlyItsUnavailableNotice_NotTheNoControlsOne() => HeadlessApp.RunAsync(async () =>
    {
        var session = TwoTracks();
        var track = session.Project.Sequence.Tracks[0].Id;
        session.Execute(DeviceCommands.InsertDevice(track, DeviceInstance.Create(Definition("Transpose").ToReference()), Signal.DeviceCatalog.BuiltIn.Lookup, 0));
        var chain = session.Project.ChainOf(track)!;
        var missing = DeviceInstance.Create(new DeviceReference(new DeviceDefinitionId("vst3:00000000000000000000000000000000"), "Vintage Synth"));
        session.Execute(new ProjectCommand("Add a missing plugin", p => p.WithChain(chain with { Devices = chain.Devices.Add(missing) })));
        await using var app = await AppUnderTest.OpenAsync(session);
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();

        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        var chainControl = AppUnderTest.Within<ItemsControl>(deviceView, c => c.Name == "Chain");
        var panel = (Control)chainControl.ContainerFromIndex(1)!;
        var notices = panel.GetVisualDescendants().OfType<StackPanel>().Where(p => p.Classes.Contains("deviceNotice")).ToList();

        Assert.True(app.ViewModel.DeviceView!.Devices[1].NeedsAttention);
        Assert.Empty(app.ViewModel.DeviceView.Devices[1].Parameters);
        Assert.False(notices.Single(n => n.Name == "NoControlsNotice").IsVisible);
        Assert.True(notices.Single(n => n.Classes.Contains("unavailable")).IsVisible);
    });

    [Fact]
    public Task DetachingAndDockingAViewRepeatedly_LeavesNoClosedWindowSubscribedToIt() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);
        var view = app.ViewModel.Workspace.NewDeviceView();
        app.Settle();
        var handlers = typeof(CommunityToolkit.Mvvm.ComponentModel.ObservableObject)
            .GetField(nameof(view.PropertyChanged), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        int Subscribers() => (handlers.GetValue(view) as Delegate)?.GetInvocationList().Length ?? 0;
        var docked = Subscribers();

        for (var i = 0; i < 3; i++)
        {
            view.DetachCommand.Execute(null);
            app.Settle();
            Assert.Single(app.Window.OwnedWindows.OfType<ViewWindow>());
            view.DockCommand.Execute(null);
            app.Settle();
            Assert.Empty(app.Window.OwnedWindows.OfType<ViewWindow>());
        }

        Assert.Equal(docked, Subscribers());
    });

    [Fact]
    public Task ShorteningTheWindow_ClampsTheDetailRow_AndGrowingItBackRestoresTheSavedExtent() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 1400);
        var mainArea = app.Find<Grid>("MainArea");
        var detailRow = mainArea.RowDefinitions[3];
        app.ViewModel.Workspace.DetailExtent = 1000;
        app.Settle();
        Assert.Equal(1000, detailRow.Height.Value);

        app.Window.Height = 800;
        app.Settle();

        // The arranger and the rows above the detail region keep their 200 pixels.
        Assert.True(detailRow.Height.Value <= mainArea.Bounds.Height - 200, $"The detail row is {detailRow.Height.Value} high in a {mainArea.Bounds.Height} main area.");
        Assert.Equal(mainArea.Bounds.Height - 200, detailRow.ActualHeight, 0.5);
        Assert.Equal(1000, app.ViewModel.Workspace.DetailExtent);

        app.Window.Height = 1400;
        app.Settle();
        Assert.Equal(1000, detailRow.Height.Value);
    });

    [Theory]
    [InlineData(1280, 800, "laptop")]
    [InlineData(1920, 1080, "desktop")]
    public Task TheWorkspace_RendersAtCommonWindowSizes(double width, double height, string name) => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(width, height);
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.ViewModel.DeviceView!.SelectedDevice = app.ViewModel.DeviceView.Devices[1];
        app.Settle();

        var path = app.SaveFrame($"workspace-{name}");
        Assert.True(File.Exists(path));
        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        Assert.True(deviceView.Bounds.Height >= 200, $"The Device View is {deviceView.Bounds.Height} high.");
        AssertPanelsFit(deviceView);

        app.ViewModel.Workspace.Browser.CollapseCommand.Execute(null);
        app.ViewModel.Workspace.Inspector.CollapseCommand.Execute(null);
        app.Settle();
        app.SaveFrame($"workspace-{name}-tools-collapsed");
        Assert.False(app.ViewModel.Workspace.Browser.IsDocked);
        Assert.Equal(0, app.Find<Grid>("WorkspaceGrid").ColumnDefinitions[4].ActualWidth);
    });

    /// <summary>Every device panel is wholly inside the Device View's viewport, and every control is wholly inside its panel.</summary>
    private static void AssertPanelsFit(Control deviceView)
    {
        var scroller = AppUnderTest.Within<ScrollViewer>(deviceView, c => c.Name == "ChainScroller");
        var panels = deviceView.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("devicePanel") && b.IsEffectivelyVisible).ToList();
        Assert.NotEmpty(panels);
        foreach (var panel in panels)
        {
            var box = panel.TranslatePoint(default, scroller)!.Value;
            Assert.True(box.Y >= 0 && box.Y + panel.Bounds.Height <= scroller.Viewport.Height + 0.5, $"A panel is cut off: top {box.Y}, height {panel.Bounds.Height}, viewport {scroller.Viewport.Height}.");
            foreach (var control in panel.GetVisualDescendants().OfType<Control>().Where(c => c is Knob or Avalonia.Controls.Primitives.ToggleButton or Button && c.IsEffectivelyVisible))
            {
                var at = control.TranslatePoint(default, panel)!.Value;
                Assert.True(
                    at.X >= 0 && at.Y >= 0 && at.X + control.Bounds.Width <= panel.Bounds.Width + 0.5 && at.Y + control.Bounds.Height <= panel.Bounds.Height + 0.5,
                    $"{control.GetType().Name} {Avalonia.Automation.AutomationProperties.GetName(control)} at {at} ({control.Bounds.Size}) overflows its {panel.Bounds.Size} panel.");
            }
        }
    }

    [Fact]
    public Task ASeamsPlus_AimsTheBrowserAtItsGap_AndItsRoutedMark_OpensTheConnections() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);
        var view = app.ViewModel.DeviceView!;
        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        var seam = deviceView.GetVisualDescendants().OfType<ChainJunction>().Single(s => s.Signal == view.Devices[1].Arriving);
        Assert.False(seam.ShowsPlus);

        // Hovering shows the +, clear of the indicators; clicking it aims the Browser here without selecting a device.
        var (plus, _) = seam.Targets;
        app.Window.MouseMove(app.InWindow(seam, plus.Center));
        app.Settle();
        Assert.True(seam.ShowsPlus);
        var selected = view.SelectedDevice;
        app.ClickAt(seam, plus.Center);
        Assert.Equal(1, view.InsertionGap);
        Assert.True(view.Devices[0].Output.IsInsertionPoint);
        Assert.Same(selected, view.SelectedDevice);
        Assert.True(app.Find<BrowserView>("DockedBrowser").IsEffectivelyVisible);
        app.SaveFrame("device-view-seam-insert");
        view.Insert(Definition("Transpose"));
        app.Settle();
        Assert.Equal(["Transpose", "Transpose", "Event Filter", "Arpeggiator"], view.Devices.Select(d => d.Definition!.Name));

        // A junction a connection takes signal from shows the routed mark; it opens the connections from there.
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();
        view.RouteFromJunctionCommand.Execute(view.Devices[0].Output);
        app.ViewModel.Connections.Destination = app.ViewModel.Connections.Destinations.Single(d => d.Name == "Track: Pad");
        app.ViewModel.Connections.ConnectCommand.Execute(null);
        app.Settle();
        seam = deviceView.GetVisualDescendants().OfType<ChainJunction>().Single(s => s.Signal == view.Devices[0].Output);
        Assert.True(view.Devices[0].Output.IsRouted);
        app.ViewModel.Connections.Source = app.ViewModel.Connections.Sources[^1];
        var (_, routed) = seam.Targets;
        Assert.False(routed.Intersects(seam.Targets.Plus));
        app.Window.MouseMove(app.InWindow(seam, routed.Center));
        app.ClickAt(seam, routed.Center);
        Assert.Equal("After Transpose", app.ViewModel.Connections.Source!.Name);
        Assert.Contains("also sent to", seam.Describe(), StringComparison.Ordinal);
        app.SaveFrame("device-view-seam-routed");
    });

    [Fact]
    public Task ClearingAHostedClip_DoesNotSelectTheDeviceAfterTheSeam() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);
        var view = app.ViewModel.DeviceView!;
        view.SelectedDevice = view.Devices[0];
        var selected = view.SelectedDevice;
        var seam = app.Find<ContentControl>("DockedDeviceView").GetVisualDescendants().OfType<ChainJunction>()
            .Single(s => s.Signal == view.Devices[1].Arriving);
        SetInternal(seam.Signal!, nameof(Bluestone.Presentation.JunctionSignal.CanCarryAudio), true);
        seam.Signal!.Levels.Update(new Bluestone.Audio.MeterReading(1.2f, 1.1f, 0.6f, 0.5f) { LastOverTimestamp = System.Diagnostics.Stopwatch.GetTimestamp() }, System.Diagnostics.Stopwatch.GetTimestamp());
        app.Settle();
        Assert.True(seam.Ladder.IsClipped);

        app.Click(seam.Ladder);

        Assert.False(seam.Signal!.Levels.Clipped);
        Assert.Same(selected, view.SelectedDevice);
    });

    [Fact]
    public Task AFocusedJunction_DrawsAFocusRing_AndDeleteClearsItsLatchedClip() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);
        var view = app.ViewModel.DeviceView!;
        var seam = app.Find<ContentControl>("DockedDeviceView").GetVisualDescendants().OfType<ChainJunction>()
            .Single(s => s.Signal == view.Devices[1].Arriving);
        SetInternal(seam.Signal!, nameof(Bluestone.Presentation.JunctionSignal.CanCarryAudio), true);
        seam.Signal!.Levels.Update(new Bluestone.Audio.MeterReading(1.2f, 1.1f, 0.6f, 0.5f) { LastOverTimestamp = System.Diagnostics.Stopwatch.GetTimestamp() }, System.Diagnostics.Stopwatch.GetTimestamp());
        app.Settle();
        Assert.Equal(0, FocusPixels(app, seam));
        Assert.Contains("clip latched", seam.Describe(), StringComparison.Ordinal);

        // Keyboard focus draws a solid ring round the junction; Delete then clears the latched clip.
        seam.Focus(NavigationMethod.Tab);
        app.Settle();
        Assert.True(FocusPixels(app, seam) > 20, "A keyboard-focused junction shows a focus ring.");
        var selected = view.SelectedDevice;
        app.Press(Key.Delete);
        app.Settle();
        Assert.False(seam.Signal!.Levels.Clipped);
        Assert.DoesNotContain("clip latched", seam.Describe(), StringComparison.Ordinal);
        Assert.Same(selected, view.SelectedDevice);

        // Pressing elsewhere in the view (a device's name, which takes no focus) takes focus off the junction,
        // so Delete goes back to the window's own path instead of being held by the junction.
        app.Click(seam.Ladder);
        Assert.Same(seam, app.Window.FocusManager?.GetFocusedElement());
        var name = app.Find<ContentControl>("DockedDeviceView").GetVisualDescendants().OfType<TextBlock>()
            .First(t => t.Classes.Contains("deviceName") && t.IsEffectivelyVisible);
        app.Click(name);
        Assert.NotSame(seam, app.Window.FocusManager?.GetFocusedElement());
        var tracks = app.ViewModel.Tracks.Count;
        app.Press(Key.Delete);
        Assert.Equal(tracks - 1, app.ViewModel.Tracks.Count);
    });

    /// <summary>Counts pixels near the focus colour in the top three pixel rows of <paramref name="control"/>, in a fresh frame.</summary>
    private static int FocusPixels(AppUnderTest app, Control control)
    {
        app.Window.UpdateLayout();
        using var frame = app.Window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");
        var origin = control.TranslatePoint(default, app.Window)!.Value;
        var scale = frame.PixelSize.Width / app.Window.Bounds.Width;
        var x0 = (int)(origin.X * scale);
        var y0 = (int)(origin.Y * scale);
        var width = (int)(control.Bounds.Width * scale);
        var stride = frame.PixelSize.Width * 4;
        var rows = new byte[stride * 3];
        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(rows.Length);
        try
        {
            frame.CopyPixels(new PixelRect(0, y0, frame.PixelSize.Width, 3), buffer, rows.Length, stride);
            System.Runtime.InteropServices.Marshal.Copy(buffer, rows, 0, rows.Length);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
        }

        var focus = Palette.Focus;
        var count = 0;
        for (var y = 0; y < 3; y++)
        {
            for (var x = x0; x < x0 + width; x++)
            {
                // RGBA or BGRA; the ring is anti-aliased, so a loose match: strong blue and green, little red.
                var i = (y * stride) + (x * 4);
                var (blue, red) = (Math.Max(rows[i], rows[i + 2]), Math.Min(rows[i], rows[i + 2]));
                if (blue > focus.B * 0.6 && rows[i + 1] > focus.G * 0.6 && red < focus.R * 1.4)
                {
                    count++;
                }
            }
        }

        return count;
    }

    [Fact]
    public Task JunctionAndOutMeters_ShowWhatSettingsDisplaySays_AverageWithThePeakHeld_OrThePeakAlone() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);
        var view = app.ViewModel.DeviceView!;
        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        var seam = deviceView.GetVisualDescendants().OfType<ChainJunction>().Single(s => s.Signal == view.Devices[1].Arriving);
        var outLadder = deviceView.GetVisualDescendants().OfType<ChainOutMeter>().Single().GetVisualDescendants().OfType<LedLadderMeter>().Single();
        foreach (var signal in new[] { seam.Signal!, view.LastJunction! })
        {
            SetInternal(signal, nameof(Bluestone.Presentation.JunctionSignal.CanCarryAudio), true);

            // Peak −6 dB, average −20 dB.
            signal.Levels.Update(new Bluestone.Audio.MeterReading(0.5f, 0.5f, 0.1f, 0.1f), System.Diagnostics.Stopwatch.GetTimestamp());
        }

        app.Settle();
        Assert.Equal(Bluestone.Presentation.JunctionLevelStyle.Peak, new ChainJunction().LevelStyle);
        Assert.Equal(Bluestone.Presentation.JunctionLevelStyle.Peak, new ChainOutMeter().LevelStyle);
        Assert.Equal(Bluestone.Presentation.JunctionLevelStyle.Peak, view.Display.LevelStyle);
        foreach (var ladder in new[] { seam.Ladder, outLadder })
        {
            Assert.Equal(-6, ladder.Shown.Left, 1);
            Assert.True(double.IsNaN(ladder.Shown.LeftHold), "Peak alone has no held cell.");
        }

        // A saved or explicitly chosen RMS + held preference still works.
        view.Display.LevelStyle = Bluestone.Presentation.JunctionLevelStyle.RmsAndPeak;
        app.Settle();
        foreach (var ladder in new[] { seam.Ladder, outLadder })
        {
            Assert.Equal(-20, ladder.Shown.Left, 1);
            Assert.Equal(-6, ladder.Shown.LeftHold, 1);
        }
    });

    private static void SetInternal(object target, string property, object value) =>
        (target.GetType().GetProperty(property) ?? throw new InvalidOperationException($"{target.GetType().Name}.{property} was not found.")).SetValue(target, value);

    [Fact]
    public Task ASeam_IsAButtonToScreenReaders_NamedForItsPlace_AndInvokingItAimsTheBrowserThere() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenWithChainAsync(1440, 900);
        var view = app.ViewModel.DeviceView!;
        var seam = app.Find<ContentControl>("DockedDeviceView").GetVisualDescendants().OfType<ChainJunction>().Single(s => s.Signal == view.Devices[0].Output);

        var peer = Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(seam);

        Assert.Equal(Avalonia.Automation.Peers.AutomationControlType.Button, peer.GetAutomationControlType());
        Assert.Equal("After Transpose", peer.GetName());
        Assert.Contains("After Transpose", peer.GetHelpText(), StringComparison.Ordinal);
        Assert.IsAssignableFrom<Avalonia.Automation.Provider.IInvokeProvider>(peer).Invoke();
        app.Settle();
        Assert.Equal(1, view.InsertionGap);
        Assert.True(seam.Focusable);

        // An empty MIDI chain's trailing wire, before the meter-only Out card, is only drawing: not a tab stop, and not in the
        // automation tree (its input seam and the card show that signal). Before a channel strip it meters; see TheSeamBeforeOut_*.
        app.ViewModel.Select(app.ViewModel.Tracks[1]);
        app.Settle();
        var trail = app.Find<ContentControl>("DockedDeviceView").GetVisualDescendants().OfType<Border>().Single(b => b.Name == "TrailLink").GetVisualDescendants().OfType<ChainJunction>().Single();
        Assert.Null(trail.Signal);
        Assert.False(trail.Focusable);
        Assert.False(Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(trail).IsControlElement());
    });

    [Fact]
    public Task TheCodePalette_MatchesTheDesignTokens() => HeadlessApp.RunAsync(() =>
    {
        // Under the shipped theme every color the code palette reads is the one Tokens.axaml writes, for every field
        // (ThemeApplierTests keeps the list complete and proves a theme reaches each one).
        var tokens = (ResourceDictionary)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(new Uri("avares://Bluestone.Desktop/Theme/Tokens.axaml"));
        Color Token(string key) => Assert.IsType<Color>(tokens[key]);
        Assert.All(ThemeApplierTests.PaletteTokens, p => Assert.Equal(Token(p.Token), (Color)typeof(Palette).GetField(p.Field)!.GetValue(null)!));
        Assert.Equal(ThemeApplierTests.TrackTokens.Select(Token), Palette.Tracks);
        Assert.Equal(Token("Junction.LampColor"), Palette.JunctionLamp);
        return Task.CompletedTask;
    });
}
