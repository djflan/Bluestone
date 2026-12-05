using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.VisualTree;
using Bluestone.Application.Editing;
using Bluestone.Application.Plugins;
using Bluestone.Application.Sessions;
using Bluestone.Desktop.Controls;
using Bluestone.Desktop.Theme;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Presentation;

namespace Bluestone.Tests.Ui;

/// <summary>
/// Representative scenes of the whole workspace, rendered at narrow, laptop, normal, and wide window sizes and saved as frames
/// (<c>frames/showcase-*.png</c> in the test output) so a change to the design can be compared with what came before. Each scene
/// also checks the few things that must hold at every size.
/// </summary>
public sealed class WorkspaceShowcaseTests
{
    private const int Beat = 480;
    private static readonly string[] DeviceFooterLampNames = ["Pin plugin editor", "Computer keyboard MIDI", "Open plugin editor"];

    private static readonly PluginIdentity Sine = new("bluestone-reference", "bluestone.reference", "reference.sine", "Reference Sine", "Bluestone", PluginKind.Instrument, "1.0.0");

    private static readonly PluginIdentity Gain = new("bluestone-reference", "bluestone.reference", "reference.gain", "Reference Gain", "Bluestone", PluginKind.AudioEffect, "1.0.0");

    private static DeviceDefinition BuiltIn(string name) => Signal.DeviceCatalog.BuiltIn.Definitions.Single(d => d.Name == name);

    private static ProjectSession Song()
    {
        var session = new ProjectSession();
        NoteEvent Note(int beat, int note, int length = Beat) =>
            new(new Tick(beat * Beat), new TickSpan(length), MidiChannel.FromNumber(1), new NoteNumber((byte)note), new Velocity(100));
        session.Execute(ProjectCommands.AddTrack(Track.FromEvents(TrackId.New(), "Lead", [.. Enumerable.Range(0, 16).Select(i => Note(i, 60 + ((i * 5) % 12)))])));
        session.Execute(ProjectCommands.AddTrack(Track.FromEvents(TrackId.New(), "Bass", [.. Enumerable.Range(0, 8).Select(i => Note(i * 2, 36 + (i % 3 * 5), Beat * 2))])));
        session.Execute(TrackSetup.NewTrack(Track.Create("Pad", TrackRole.Hybrid), Signal.DeviceCatalog.BuiltIn.Lookup));
        return session;
    }

    /// <summary>Opens the song with Bass played by external hardware (the loopback port "Synth" on channel 2) and Lead selected.</summary>
    private static async Task<AppUnderTest> OpenSongAsync(Func<ProjectSession, PluginDeviceHost>? plugins = null, ComputerKeyboardViewModel? keyboard = null, IMonotonicClock? clock = null)
    {
        var app = await AppUnderTest.OpenAsync(Song(), plugins, keyboard: keyboard, clock: clock);
        var bass = app.Session.Project.Sequence.Tracks[1].Id;
        app.Session.Execute(ProjectCommands.SetTrackOutput(bass, new TrackOutput
        {
            Endpoint = new EndpointReference(LoopbackMidiProvider.ProviderId, app.Port.OutputId.Value, "Synth"),
            Channel = MidiChannel.FromNumber(2),
        }));
        app.Settle();
        return app;
    }

    private static PluginHostManager Plugins()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "plugin-data", Guid.NewGuid().ToString("N"));
        return new PluginHostManager(new PluginHostOptions { DataDirectory = directory, RequestTimeout = TimeSpan.FromSeconds(15) });
    }

    [Fact]
    public Task TheTransport_IsConsolidatedInTheTopBar() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync();
        var topBar = app.Find<Border>("TopBar");
        var transport = app.Find<Border>("TransportBar");

        Assert.Contains(topBar, transport.GetVisualAncestors());
    });

    [Fact]
    public Task DeviceFooterLamps_KeepTheHitPlateOutsideTheGlyphFade() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync(Song());
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        var view = app.ViewModel.DeviceView!;
        view.InsertAt(0, BuiltIn("Arpeggiator"));
        app.Settle();

        var deviceView = app.Window.GetVisualDescendants().OfType<Bluestone.Desktop.Views.DeviceViewControl>()
            .Single(control => ReferenceEquals(control.DataContext, view));
        foreach (var name in DeviceFooterLampNames)
        {
            var button = deviceView.GetVisualDescendants().OfType<Button>()
                .Single(control => control.Classes.Contains("tiny") && AutomationProperties.GetName(control) == name);
            button.IsVisible = true;
            button.IsEnabled = true;
            app.Settle();
            var lamp = Assert.Single(button.GetVisualDescendants().OfType<LedFade>());
            Assert.IsType<PathIcon>(Assert.Single(lamp.Children));

            var plate = Assert.Single(button.GetVisualDescendants().OfType<Border>(), border => border.Classes.Contains("hitPlate"));
            Assert.Contains(lamp, plate.GetVisualDescendants());
            void AssertPlateTransparent() =>
                Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(plate.Background).Color);

            AssertPlateTransparent();
            var at = app.InWindow(button, new Point(button.Bounds.Width / 2, button.Bounds.Height / 2));
            app.Window.MouseMove(at);
            app.Settle();
            AssertPlateTransparent();
            app.Window.MouseDown(at, MouseButton.Left);
            app.Settle();
            AssertPlateTransparent();
            app.Window.MouseUp(at, MouseButton.Left);
            app.Settle();
            AssertPlateTransparent();
            if (button is Avalonia.Controls.Primitives.ToggleButton toggle)
            {
                toggle.IsChecked = true;
                app.Settle();
                AssertPlateTransparent();
            }
        }
    });

    [Theory]
    [InlineData(1040, 720)]
    [InlineData(1440, 900)]
    public Task TheTopBar_CentersTheTransportWithoutClippingUtilityControls(double width, double height) => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync();
        app.Window.Width = width;
        app.Window.Height = height;
        app.Settle();

        var topBar = app.Find<Border>("TopBar");
        var transport = app.Find<Border>("TransportBar");
        var settings = app.Find<Avalonia.Controls.Primitives.ToggleButton>("SettingsButton");
        var panic = AppUnderTest.Within<Button>(topBar, button => AutomationProperties.GetName(button) == "Panic, silence all outputs");
        var topBarRect = new Rect(app.InWindow(topBar, default), topBar.Bounds.Size);
        var transportRect = new Rect(app.InWindow(transport, default), transport.Bounds.Size);
        var settingsRect = new Rect(app.InWindow(settings, default), settings.Bounds.Size);
        var panicRect = new Rect(app.InWindow(panic, default), panic.Bounds.Size);

        Assert.InRange(Math.Abs(transportRect.Center.X - topBarRect.Center.X), 0, 16);
        Assert.True(settingsRect.Right <= topBarRect.Right, $"Settings is clipped by the top bar: {settingsRect} vs {topBarRect}");
        Assert.True(panicRect.Right <= topBarRect.Right, $"Panic is clipped by the top bar: {panicRect} vs {topBarRect}");
        Assert.True(transportRect.Right <= settingsRect.Left, $"Transport overlaps settings: {transportRect} vs {settingsRect}");
    });

    [Theory]
    [InlineData(1040, 4)]
    [InlineData(1040, 16)]
    [InlineData(1440, 4)]
    [InlineData(1440, 16)]
    public Task EveryTransportLampAndReadout_IsInsideTheFrame_AndKeepsTheApprovedArrangement(double width, int beats) => HeadlessApp.RunAsync(async () =>
    {
        var keyboard = new ComputerKeyboardViewModel(new ComputerKeyboardProvider(SystemMonotonicClock.Instance)) { Octave = -2 };
        await using var app = await OpenSongAsync(keyboard: keyboard);
        app.Window.Width = width;
        app.ViewModel.CommitMeter($"{beats}/16");
        app.ViewModel.OnFrame();
        app.Settle();

        var frame = app.Find<Border>("TransportBar");
        var frameRect = InWindow(frame).Deflate(frame.BorderThickness);
        var buttons = frame.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
        foreach (var control in frame.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible && c.Bounds.Width > 0 && c.Bounds.Height > 0))
        {
            var rect = InWindow(control);
            Assert.True(frameRect.Inflate(0.5).Contains(rect), $"{control.Name ?? control.GetType().Name} overflows transport frame: {rect} vs {frameRect}");
        }

        var counter = InWindow(app.Find<Border>("TransportCounter"));
        var tempo = InWindow(app.Find<TextBlock>("TempoDisplay"));
        var meter = InWindow(app.Find<TextBlock>("MeterDisplay"));
        var loop = InWindow(app.Find<Border>("LoopChip"));
        var metronome = InWindow(AppUnderTest.Within<Button>(frame, b => AutomationProperties.GetName(b) == "Metronome"));
        var pre = InWindow(app.Find<Button>("CountInButton"));
        var keys = InWindow(app.Find<StackPanel>("KeysGroup"));
        var midi = InWindow(app.Find<Control>("InputActivity"));

        Assert.True(tempo.Center.Y < meter.Center.Y, "Tempo must be stacked above the time signature, as in the approved design.");
        Assert.InRange(Math.Abs(tempo.Left - meter.Left), 0, 1);
        Assert.True(counter.Right <= tempo.Left + 1);
        Assert.True(tempo.Right <= loop.Left + 1);
        Assert.True(loop.Right <= metronome.Left + 1);
        Assert.True(metronome.Right <= pre.Left + 1);
        Assert.True(pre.Right <= keys.Left + 1);
        Assert.True(keys.Right <= midi.Left + 1, "The status-only MIDI lamp belongs after the keyboard chip, not before it.");
        Assert.All(buttons, button =>
        {
            Assert.True(button.Bounds.Width >= 24 && button.Bounds.Height >= 24, $"{button.Name} target is {button.Bounds.Size}.");
        });

        Rect InWindow(Control control) => new Rect(control.Bounds.Size)
            .TransformToAABB(control.TransformToVisual(app.Window) ?? throw new InvalidOperationException("Transport control is detached."));
    });

    [Theory]
    [InlineData(1100, 720)]
    [InlineData(1280, 800)]
    [InlineData(1440, 900)]
    [InlineData(1920, 1080)]
    public Task TheWorkspace_HeadersShareTheSameHeightAndBaseline(double width, double height) => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenSongAsync();
        app.Window.Width = width;
        app.Window.Height = height;
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.Settle();

        var trackHeader = app.Find<Border>("TrackViewHeader");
        var inspectorHeader = AppUnderTest.Within<Border>(app.Find<Panel>("InspectorDock"), b => b.Classes.Contains("dockHeader"));
        var browserHeader = AppUnderTest.Within<Border>(app.Find<Panel>("BrowserDock"), b => b.Classes.Contains("dockHeader"));
        var trackHeaderOrigin = app.InWindow(trackHeader, new Point(0, 0));
        var inspectorHeaderOrigin = app.InWindow(inspectorHeader, new Point(0, 0));
        var browserHeaderOrigin = app.InWindow(browserHeader, new Point(0, 0));

        Assert.Equal((double)Avalonia.Application.Current!.FindResource("Height.Header")!, trackHeader.Bounds.Height);
        Assert.Equal(trackHeader.Bounds.Height, inspectorHeader.Bounds.Height);
        Assert.Equal(trackHeader.Bounds.Height, browserHeader.Bounds.Height);
        Assert.Equal(trackHeaderOrigin.Y, inspectorHeaderOrigin.Y);
        Assert.Equal(trackHeaderOrigin.Y, browserHeaderOrigin.Y);

        // Inspector, Tracks, and Browser each end in a 1 px rule, at the same y, so the three read as one continuous line.
        var headers = new[] { inspectorHeader, trackHeader, browserHeader };
        var ruleBottoms = headers.Select(h => app.InWindow(h, new Point(0, h.Bounds.Height)).Y).ToArray();
        Assert.All(headers, h => Assert.Equal(1, h.BorderThickness.Bottom));
        Assert.All(headers, h => Assert.Same(Avalonia.Application.Current!.FindResource("Line.Divider"), h.BorderBrush));
        Assert.All(ruleBottoms, y => Assert.InRange(Math.Abs(y - ruleBottoms[0]), 0, 0.5));

        // And it is drawn: the rule's row is one colour across the three, and not the colour of the headers above it.
        var ruleY = ruleBottoms[0] - 0.5;
        var rule = headers.Select(h => PixelAt(app.Window, new Point(app.InWindow(h, new Point(h.Bounds.Width / 2, 0)).X, ruleY))).ToArray();
        var above = PixelAt(app.Window, new Point(app.InWindow(inspectorHeader, new Point(inspectorHeader.Bounds.Width / 2, 0)).X, ruleY - 2));
        Assert.All(rule, pixel => Assert.Equal(rule[0], pixel));
        Assert.NotEqual(above, rule[0]);
        Assert.True(File.Exists(app.SaveFrame($"showcase-headers-{(int)width}")));
    });

    [Fact]
    public Task ResizingTheTransport_KeepsFocusedTempoAndMeterBoxes_FocusedAndTheirText() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenSongAsync();
        app.Window.Width = 1920;
        app.Window.Height = 900;
        app.ViewModel.Workspace.Inspector.ShowCommand.Execute(null);
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.Settle();
        var row = app.Find<StackPanel>("TransportControls");
        var rowChildren = row.Children.ToList();

        var editor = app.Find<Button>("TempoMeterButton");
        Assert.True(editor.Focus(NavigationMethod.Tab));
        app.Press(Key.Enter);
        var tempo = app.Find<TextBox>("TempoBox");
        var meter = app.Find<TextBox>("MeterBox");
        await AppUnderTest.WaitUntilAsync(() =>
        {
            app.Settle();
            return tempo.IsFocused;
        }, "tempo editor keyboard focus");
        static void AssertFocusRing(TextBox box)
        {
            var borders = box.GetVisualDescendants().OfType<Border>().Where(b => b.Name == "PART_BorderElement").ToList();
            Assert.NotEmpty(borders);
            Assert.Contains(borders, border => border.BorderThickness == new Thickness(2));
        }
        void AssertTempoMeterTargets()
        {
            Assert.True(tempo.Bounds.Width >= 24 && tempo.Bounds.Height >= 24, $"Tempo target is {tempo.Bounds.Size}.");
            Assert.True(meter.Bounds.Width >= 24 && meter.Bounds.Height >= 24, $"Meter target is {meter.Bounds.Size}.");
            var tempoRect = new Rect(app.InWindow(tempo, default), tempo.Bounds.Size);
            var meterRect = new Rect(app.InWindow(meter, default), meter.Bounds.Size);
            Assert.False(tempoRect.Intersects(meterRect), $"Tempo/Meter should not overlap: {tempoRect} vs {meterRect}");
        }

        AssertTempoMeterTargets();
        app.Settle();
        Assert.Contains(":focus-visible", tempo.Classes);
        AssertFocusRing(tempo);
        app.Press(Key.Tab);
        app.Settle();
        Assert.True(meter.IsFocused);
        Assert.Contains(":focus-visible", meter.Classes);
        AssertFocusRing(meter);
        app.Click(tempo);
        Assert.True(tempo.IsFocused);
        tempo.SelectAll();
        app.Type("97");
        app.Window.Width = 1040;
        app.Settle();
        Assert.Equal(rowChildren, row.Children.ToList());
        AssertTempoMeterTargets();
        Assert.True(tempo.IsFocused, "resizing the transport should not detach the Tempo box being typed in");
        Assert.Equal("97", tempo.Text);
        app.SaveFrame("transport-tempo-editor-compact");

        app.Click(meter);
        Assert.True(meter.IsFocused, $"Meter click lost focus after resizing; focused={app.Window.FocusManager?.GetFocusedElement()}, meter bounds={meter.Bounds}, root={TopLevel.GetTopLevel(meter)}.");
        meter.SelectAll();
        app.Type("7/8");
        Assert.Equal("4/4", app.ViewModel.MeterText);
        app.Window.Width = 1920;
        app.Settle();
        Assert.Equal(rowChildren, row.Children.ToList());
        AssertTempoMeterTargets();
        Assert.True(meter.IsFocused, "resizing the transport should keep the focused meter field");
        Assert.Equal("7/8", meter.Text);
        Assert.Equal("4/4", app.ViewModel.MeterText);
        app.Press(Key.Escape);
        Assert.Equal("4/4", app.ViewModel.MeterText);
        Assert.Equal(new TimeSignature(4, 4), app.Session.Project.Sequence.MeterMap.SignatureAt(new Tick(0)));
        Assert.True(editor.IsFocused);
        Assert.Null(TopLevel.GetTopLevel(meter));

        await app.OpenTempoEditorAsync();
        app.Click(meter);
        Assert.True(meter.IsFocused);
        meter.SelectAll();
        app.Type("7/8");
        Assert.Equal("7/8", meter.Text);
        app.Press(Key.Enter);
        Assert.Equal(new TimeSignature(7, 8), app.Session.Project.Sequence.MeterMap.SignatureAt(new Tick(0)));
        app.ViewModel.OnFrame();
        app.Settle();
        Assert.Equal("7/8", app.ViewModel.MeterText);
        Assert.Equal("7/8", app.Find<TextBlock>("MeterDisplay").Text);
        Assert.True(editor.IsFocused);
    });

    [Fact]
    public Task TheComputerKeyboard_RemainsBoundInTheTransportRowWhenResizing() => HeadlessApp.RunAsync(async () =>
    {
        var keyboard = new ComputerKeyboardViewModel(new ComputerKeyboardProvider(SystemMonotonicClock.Instance));
        await using var app = await OpenSongAsync(keyboard: keyboard);
        app.Window.Width = 1920;
        app.Window.Height = 900;
        app.ViewModel.Workspace.Inspector.ShowCommand.Execute(null);
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.Settle();

        var keysGroup = app.Find<StackPanel>("KeysGroup");
        var toggle = AppUnderTest.Within<Avalonia.Controls.Primitives.ToggleButton>(keysGroup, button => AutomationProperties.GetName(button) == "Computer keyboard MIDI");
        var readout = app.Find<StackPanel>("KeysReadout");
        var row = app.Find<StackPanel>("TransportControls");
        var rowChildren = row.Children.ToList();
        Assert.Same(keyboard, keysGroup.DataContext);
        Assert.True(keysGroup.IsEffectivelyVisible);

        void PressPhysical(Key key, PhysicalKey physicalKey)
        {
            app.Window.KeyPress(key, RawInputModifiers.None, physicalKey, null);
            app.Window.KeyRelease(key, RawInputModifiers.None, physicalKey, null);
            app.Settle();
        }

        void AssertReadout()
        {
            var wasEnabled = keyboard.IsEnabled;
            app.RightClick(toggle);
            Assert.True(readout.IsEffectivelyVisible, "Right-clicking the keyboard lamp opens its settings.");
            Assert.Equal(wasEnabled, keyboard.IsEnabled);
            Assert.Equal("Computer keyboard octave and velocity", AutomationProperties.GetName(readout));
            app.Press(Key.Escape);
            app.Settle();
        }

        app.Click(toggle);
        Assert.True(keyboard.IsEnabled);
        PressPhysical(Key.X, PhysicalKey.X);
        PressPhysical(Key.V, PhysicalKey.V);
        Assert.Equal(4, keyboard.Octave);
        Assert.Equal(110, keyboard.Velocity);
        AssertReadout();

        app.Window.Width = 1040;
        app.Settle();
        await app.SettleTransitionsAsync();
        Assert.Equal(rowChildren, row.Children.ToList());
        Assert.Same(keyboard, keysGroup.DataContext);
        Assert.True(keyboard.IsEnabled);
        PressPhysical(Key.X, PhysicalKey.X);
        PressPhysical(Key.V, PhysicalKey.V);
        Assert.Equal(5, keyboard.Octave);
        Assert.Equal(120, keyboard.Velocity);
        AssertReadout();

        app.Window.Width = 1920;
        app.Settle();
        await app.SettleTransitionsAsync();
        Assert.Equal(rowChildren, row.Children.ToList());
        Assert.Same(keyboard, keysGroup.DataContext);
        AssertReadout();
    });

    [Theory]
    [InlineData(1100)]
    [InlineData(1440)]
    public Task CountInLamp_ClickAndEnterToggleBothWays(double width) => HeadlessApp.RunAsync(async () =>
    {
        var clock = new VirtualClock(TimeSpan.FromSeconds(5));
        await using var app = await OpenSongAsync(clock: clock);
        app.Window.Width = width;
        app.Window.Height = 900;
        app.Settle();
        var lamp = app.Find<Avalonia.Controls.Primitives.ToggleButton>("CountInButton");
        var face = lamp.GetVisualDescendants().OfType<LedFade>().Single();
        var position = app.Find<TextBlock>("PositionDisplay");
        var normalColor = Assert.IsAssignableFrom<ISolidColorBrush>(position.Foreground).Color;
        Assert.Equal("Position in bars, beats, and ticks", AutomationProperties.GetName(position));
        Assert.False(app.ViewModel.IsCountInEnabled);
        for (var i = 0; i < 4; i++)
        {
            var enabled = i % 2 == 0;
            app.Click(lamp);
            Assert.Equal(enabled, app.ViewModel.IsCountInEnabled);
            Assert.Equal(enabled, lamp.IsChecked);
            Assert.Equal(enabled, face.IsLit);
        }

        Assert.True(lamp.Focus(NavigationMethod.Tab));
        for (var i = 0; i < 2; i++)
        {
            var enabled = i == 0;
            app.Press(Key.Enter);
            Assert.Equal(enabled, app.ViewModel.IsCountInEnabled);
            Assert.Equal(enabled, lamp.IsChecked);
            Assert.Equal(enabled, face.IsLit);
        }

        app.Click(lamp);
        app.RightClick(lamp);
        var checkbox = app.Find<CheckBox>("CountToDownbeatCheck");
        app.Click(checkbox);
        Assert.True(app.ViewModel.CountToDownbeat);
        Assert.True(checkbox.Focus(NavigationMethod.Tab));
        app.Press(Key.Space);
        Assert.False(app.ViewModel.CountToDownbeat);
        app.Press(Key.Space);
        Assert.True(app.ViewModel.CountToDownbeat);
        var bars = app.Find<ListBox>("CountInBarsList");
        app.Click(Assert.IsAssignableFrom<Control>(bars.ContainerFromIndex(1)));
        Assert.Equal(2, app.ViewModel.CountInBars);
        Assert.True(app.ViewModel.IsCountInEnabled);

        await app.ViewModel.RecordCommand.ExecuteAsync(null);
        app.Playback.Engine.Pump();
        app.ViewModel.OnFrame();
        app.Settle();
        Assert.True(face.IsEffectivelyVisible);
        Assert.True(face.IsLit);
        Assert.Equal("2.1.000", position.Text);
        Assert.Equal("Count-in in bars, beats, and ticks", AutomationProperties.GetName(position));
        var red = (Avalonia.Media.Color)Avalonia.Application.Current!.FindResource("Transport.RecordForegroundColor")!;
        Assert.Equal(red, Assert.IsAssignableFrom<ISolidColorBrush>(position.Foreground).Color);
        Assert.Equal(red, Assert.IsAssignableFrom<ISolidColorBrush>(((PathIcon)face.Children[1]).Foreground).Color);
        app.SaveFrame($"transport-count-in-{width}");

        app.Click(lamp);
        Assert.False(app.ViewModel.IsCountInEnabled);
        Assert.False(lamp.IsChecked);
        await app.ViewModel.PlayPauseCommand.ExecuteAsync(null);
        app.Playback.Engine.Pump();
        app.ViewModel.OnFrame();
        app.Settle();
        Assert.True(face.IsEffectivelyVisible);
        Assert.False(face.IsLit);
        Assert.Equal("1.1.000", position.Text);
        Assert.Equal(normalColor, Assert.IsAssignableFrom<ISolidColorBrush>(position.Foreground).Color);
        Assert.Equal("Position in bars, beats, and ticks", AutomationProperties.GetName(position));
    });

    [Theory]
    [InlineData(1100)]
    [InlineData(1440)]
    public Task CountInPopover_ShowsTheWholeDownbeatOption(double width) => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenSongAsync();
        app.Window.Width = width;
        app.Window.Height = 900;
        app.Settle();
        app.RightClick(app.Find<Avalonia.Controls.Primitives.ToggleButton>("CountInButton"));
        var checkbox = app.Find<CheckBox>("CountToDownbeatCheck");
        await AppUnderTest.WaitUntilAsync(() =>
        {
            app.Settle();
            return checkbox.IsEffectivelyVisible && TopLevel.GetTopLevel(checkbox) is not null;
        }, "count-in popover to appear");

        var popup = TopLevel.GetTopLevel(checkbox)!;
        app.SaveFrame($"count-in-popover-{width}", popup);
        var label = checkbox.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Count to downbeat");
        var unbounded = new TextBlock
        {
            Text = label.Text,
            FontFamily = label.FontFamily,
            FontSize = label.FontSize,
            FontWeight = label.FontWeight,
        };
        unbounded.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.True(label.Bounds.Width + 0.5 >= unbounded.DesiredSize.Width,
            $"The count-to-downbeat label is clipped: {label.Bounds.Width} of {unbounded.DesiredSize.Width} DIP.");
        var origin = checkbox.TranslatePoint(default, popup)!.Value;
        Assert.True(new Rect(popup.Bounds.Size).Inflate(0.5).Contains(new Rect(origin, checkbox.Bounds.Size)),
            "The count-to-downbeat option must fit inside the popover.");
    });

    [Fact]
    public Task CountInPopover_KeyboardNavigationAndConfirmationStayWithThePicker() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenSongAsync();
        var countIn = app.Find<Avalonia.Controls.Primitives.ToggleButton>("CountInButton");
        var list = app.Find<ListBox>("CountInBarsList");
        var selectedTrack = app.ViewModel.SelectedTrack;
        Assert.True(countIn.Focus(NavigationMethod.Tab));

        async Task OpenPicker()
        {
            app.Press(Key.F10, RawInputModifiers.Shift);
            await AppUnderTest.WaitUntilAsync(() =>
            {
                app.Settle();
                var selectedItem = list.ContainerFromIndex(Math.Max(0, list.SelectedIndex));
                return list.IsEffectivelyVisible && TopLevel.GetTopLevel(list) is not null && selectedItem?.IsFocused == true;
            }, "count-in picker to open from the keyboard");
        }

        await OpenPicker();
        app.Press(Key.Down);
        Assert.Equal(5, app.ViewModel.CountInBars);
        Assert.Same(selectedTrack, app.ViewModel.SelectedTrack);
        Assert.False(app.ViewModel.IsPlaying);
        Assert.False(app.ViewModel.IsRecording);

        app.Press(Key.Enter);
        await app.SettleTransitionsAsync();
        Assert.Null(TopLevel.GetTopLevel(list));
        Assert.True(countIn.IsFocused);
        Assert.Equal(5, app.ViewModel.CountInBars);

        await OpenPicker();
        app.Press(Key.Up);
        Assert.Equal(1, app.ViewModel.CountInBars);
        app.Press(Key.Right);
        Assert.Equal(2, app.ViewModel.CountInBars);
        app.Press(Key.Space);
        await app.SettleTransitionsAsync();
        Assert.Null(TopLevel.GetTopLevel(list));
        Assert.True(countIn.IsFocused);
        Assert.Equal(2, app.ViewModel.CountInBars);
        Assert.Same(selectedTrack, app.ViewModel.SelectedTrack);
        Assert.False(app.ViewModel.IsPlaying);

        await OpenPicker();
        var countdown = app.Find<CheckBox>("CountToDownbeatCheck");
        Assert.True(countdown.Focus(NavigationMethod.Tab));
        app.Press(Key.Space);
        Assert.True(app.ViewModel.CountToDownbeat);
        Assert.NotNull(TopLevel.GetTopLevel(countdown));
        Assert.False(app.ViewModel.IsPlaying);
        app.Press(Key.Space);
        Assert.False(app.ViewModel.CountToDownbeat);
        app.Press(Key.Escape);
    });

    [Fact]
    public Task ComputerKeyboardPopover_EnterAndSpaceActivateFocusedSteppers() => HeadlessApp.RunAsync(async () =>
    {
        var keyboard = new ComputerKeyboardViewModel(new ComputerKeyboardProvider(SystemMonotonicClock.Instance));
        await using var app = await OpenSongAsync(keyboard: keyboard);
        var lamp = app.Find<Avalonia.Controls.Primitives.ToggleButton>("ComputerKeyboardButton");
        var octaveDown = AppUnderTest.Within<Button>(app.Find<StackPanel>("KeysReadout"), button => AutomationProperties.GetName(button) == "Octave down");
        var velocityDown = AppUnderTest.Within<Button>(app.Find<StackPanel>("KeysReadout"), button => AutomationProperties.GetName(button) == "Velocity down");
        var selectedTrack = app.ViewModel.SelectedTrack;
        Assert.True(lamp.Focus(NavigationMethod.Tab));
        app.Press(Key.F10, RawInputModifiers.Shift);
        await AppUnderTest.WaitUntilAsync(() =>
        {
            app.Settle();
            return octaveDown.IsEffectivelyVisible && TopLevel.GetTopLevel(octaveDown) is not null && octaveDown.IsFocused;
        }, "computer-keyboard popover and octave stepper to open");

        app.Press(Key.Enter);
        Assert.Equal(2, keyboard.Octave);
        Assert.False(app.ViewModel.IsPlaying);
        Assert.Same(selectedTrack, app.ViewModel.SelectedTrack);

        velocityDown.Focus(NavigationMethod.Tab);
        Assert.True(velocityDown.IsFocused);
        app.Press(Key.Space);
        Assert.Equal(90, keyboard.Velocity);
        Assert.False(app.ViewModel.IsPlaying);
        Assert.Same(selectedTrack, app.ViewModel.SelectedTrack);
    });

    [Fact]
    public Task LoopRangeEditing_OpensFromTheLoopLampsContextKey_AndReturnsFocusToTheLamp() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenSongAsync();
        app.Window.Width = 1440;
        app.Window.Height = 900;
        app.ViewModel.Workspace.Inspector.ShowCommand.Execute(null);
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.Settle();

        var bar = 4L * app.Session.Project.Sequence.Ppqn.TicksPerQuarterNote;
        app.Session.Execute(LoopCommands.LoopRegion(new TickRange(new Tick(bar), new Tick(3 * bar))));
        app.Settle();
        var loopRange = app.Find<Avalonia.Controls.Primitives.ToggleButton>("LoopButton");
        var wasOn = app.ViewModel.Loop.IsEnabled;
        Assert.True(loopRange.Focus(NavigationMethod.Tab));
        Assert.Contains(":focus-visible", loopRange.Classes);
        app.Press(Key.F10, RawInputModifiers.Shift);
        Assert.Equal(wasOn, app.ViewModel.Loop.IsEnabled);
        TextBox? TryFind(string name) => app.Window.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(t => t.Name == name && t.IsEffectivelyVisible && TopLevel.GetTopLevel(t) is not null);
        await AppUnderTest.WaitUntilAsync(() =>
        {
            app.Settle();
            return TryFind("LoopStartBox") is not null && TryFind("LoopLengthBox") is not null;
        }, "loop range flyout fields from keyboard");
        TextBox Start() => TryFind("LoopStartBox") ?? throw new InvalidOperationException("LoopStartBox should be visible in the flyout.");
        TextBox Length() => TryFind("LoopLengthBox") ?? throw new InvalidOperationException("LoopLengthBox should be visible in the flyout.");
        var start = Start();
        var length = Length();
        app.Click(start);
        Assert.True(start.IsFocused);
        start.Text = "5.1.000";
        app.Click(length);
        Assert.True(length.IsFocused);
        Assert.Equal(new TickRange(new Tick(4 * bar), new Tick(6 * bar)), app.Session.Project.Loop.Range);
        length.Text = "1.2.000";
        app.Press(Key.Escape);
        app.Settle();
        Assert.True(loopRange.IsFocused);

        app.RightClick(app.Find<TextBlock>("LoopRangeText"));
        await app.SettleTransitionsAsync();
        Assert.Equal(wasOn, app.ViewModel.Loop.IsEnabled);
        start = Start();
        app.Click(start);
        Assert.Equal(bar * 2, app.Session.Project.Loop.Range!.Length.Value);
        length = Length();
        app.Click(length);
        length.Text = "1.2.000";
        app.Press(Key.Enter);
        Assert.Equal(bar * 3 / 2, app.Session.Project.Loop.Range!.Length.Value);
        Assert.True(loopRange.IsFocused);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TheTransport_StaysOneRowAndWithoutOverlap_At1040_WithSidePanesOpenOrClosed(bool panesOpen) => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenSongAsync(keyboard: new ComputerKeyboardViewModel(new ComputerKeyboardProvider(SystemMonotonicClock.Instance)));
        app.Window.Width = 1040;
        app.Window.Height = 640;
        if (panesOpen)
        {
            app.ViewModel.Workspace.Inspector.ShowCommand.Execute(null);
            app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        }
        else
        {
            app.ViewModel.Workspace.Inspector.CollapseCommand.Execute(null);
            app.ViewModel.Workspace.Browser.CollapseCommand.Execute(null);
        }

        app.Settle();
        var transport = app.Find<Border>("TransportBar");
        var row = app.Find<StackPanel>("TransportControls");
        var topBar = app.Find<Border>("TopBar");
        Assert.Contains(topBar, transport.GetVisualAncestors());
        Assert.Equal(Avalonia.Layout.Orientation.Horizontal, row.Orientation);
        Assert.InRange(row.Bounds.Height, 1, transport.Bounds.Height);

        var controls = row.Children.OfType<Control>().Where(c => c.IsEffectivelyVisible).ToList();
        Assert.NotEmpty(controls);
        var rowRect = new Rect(app.InWindow(row, default), row.Bounds.Size);
        var transportRect = new Rect(app.InWindow(transport, default), transport.Bounds.Size);
        Assert.True(rowRect.Left >= transportRect.Left - 0.5 && rowRect.Right <= transportRect.Right + 0.5, $"row not contained horizontally by transport: {rowRect} vs {transportRect}");
        Assert.True(rowRect.Top >= transportRect.Top - 0.5 && rowRect.Bottom <= transportRect.Bottom + 0.5, $"row not contained by transport: {rowRect} vs {transportRect}");
        Assert.All(controls, control =>
        {
            var rect = new Rect(app.InWindow(control, default), control.Bounds.Size);
            Assert.True(rect.Left >= rowRect.Left - 0.5 && rect.Right <= rowRect.Right + 0.5, $"{control.Name ?? control.GetType().Name} left row bounds: {rect} vs {rowRect}");
            Assert.True(rect.Top >= rowRect.Top - 0.5 && rect.Bottom <= rowRect.Bottom + 0.5, $"{control.Name ?? control.GetType().Name} top/bottom left row bounds: {rect} vs {rowRect}");
        });

        for (var i = 1; i < controls.Count; i++)
        {
            var previous = new Rect(app.InWindow(controls[i - 1], default), controls[i - 1].Bounds.Size);
            var current = new Rect(app.InWindow(controls[i], default), controls[i].Bounds.Size);
            Assert.True(current.Left >= previous.Right - 0.5, $"overlap at index {i - 1} ({controls[i - 1].Name}) and {i} ({controls[i].Name}): {previous} / {current}");
        }
    });

    [Fact]
    public Task TopBar_ActionsAndTransportDoNotOverlapBelowMinimumWidth() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenSongAsync();
        app.Window.MinWidth = 0;
        app.Window.Width = 800;
        app.Window.Height = 640;
        app.Settle();

        var topBar = app.Find<Border>("TopBar");
        var topBarOrigin = app.InWindow(topBar, default);
        var buttons = topBar.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible).ToArray();
        var bounds = buttons.Select(button => new Rect(app.InWindow(button, default), button.Bounds.Size)).ToArray();
        Assert.All(buttons, button => Assert.True(button.Bounds.Width >= 22, $"{button.Name ?? button.GetType().Name} has no usable hit target."));
        Assert.All(bounds, rect => Assert.True(
            rect.Left >= topBarOrigin.X - 0.5 && rect.Right <= topBarOrigin.X + topBar.Bounds.Width + 0.5,
            $"A top-bar button is clipped: {rect}, top bar {topBar.Bounds}."));
        for (var i = 0; i < bounds.Length; i++)
        {
            for (var j = i + 1; j < bounds.Length; j++)
            {
                Assert.False(bounds[i].Intersects(bounds[j]), $"Top-bar buttons overlap: {buttons[i].Name} {bounds[i]} and {buttons[j].Name} {bounds[j]}.");
            }
        }
    });

    [Theory]
    [InlineData(1040, 4, 110)]
    [InlineData(1040, 9, 128)]
    [InlineData(1040, 13, 150)]
    [InlineData(1040, 16, 150)]
    [InlineData(1440, 4, 170)]
    [InlineData(1440, 9, 188)]
    [InlineData(1440, 13, 188)]
    [InlineData(1440, 16, 188)]
    public Task TransportCounter_UsesApprovedAdaptiveWidths_AndBeatSegmentsStretchThrough16(double width, int beats, double expectedCounterWidth) => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenSongAsync();
        app.Window.Width = width;
        app.Window.Height = 900;
        app.ViewModel.CommitMeter($"{beats}/16");
        app.ViewModel.SeekTo(0);
        app.ViewModel.OnFrame();
        app.Settle();

        var counter = app.Find<Border>("TransportCounter");
        Assert.Equal(expectedCounterWidth, counter.Bounds.Width, 0.5);

        var segments = app.Find<ItemsControl>("BeatSegments")
            .GetVisualDescendants()
            .OfType<LedBar>()
            .ToList();
        var expectedSegments = Math.Min(16, beats);
        Assert.Equal(expectedSegments, segments.Count);
        Assert.True(segments.Count > 0);
        var widths = segments.Select(s => s.Bounds.Width).ToList();
        Assert.All(widths, segmentWidth => Assert.InRange(segmentWidth, 1, counter.Bounds.Width));
        Assert.InRange(widths.Max() - widths.Min(), 0, 1.0);
    });

    [Theory]
    [InlineData(1040)]
    [InlineData(1440)]
    public Task TransportStressValues_StayVisibleAndNonOverlapping_AtCompactAndNormalWidths(double width) => HeadlessApp.RunAsync(async () =>
    {
        var keyboard = new ComputerKeyboardViewModel(new ComputerKeyboardProvider(SystemMonotonicClock.Instance));
        var clock = new VirtualClock(TimeSpan.FromSeconds(5));
        await using var app = await OpenSongAsync(keyboard: keyboard, clock: clock);
        app.Window.Width = width;
        app.Window.Height = width < 1280 ? 640 : 900;
        app.ViewModel.Workspace.Inspector.ShowCommand.Execute(null);
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.Settle();

        var counter = app.Find<Border>("TransportCounter");
        var position = app.Find<TextBlock>("PositionDisplay");
        var time = app.Find<TextBlock>("TimeDisplay");
        var tempo = app.Find<TextBlock>("TempoDisplay");
        var meter = app.Find<TextBlock>("MeterDisplay");
        var loopRange = app.Find<TextBlock>("LoopRangeText");
        var loopChip = app.Find<Border>("LoopChip");
        var keysReadout = app.Find<StackPanel>("KeysReadout");
        var keyboardButton = app.Find<Avalonia.Controls.Primitives.ToggleButton>("ComputerKeyboardButton");
        var countInText = app.Find<TextBlock>("CountInText");
        var timeFitBox = app.Find<Viewbox>("TimeFitBox");
        var positionFitBox = position.GetVisualAncestors().OfType<Viewbox>().First();

        void AssertReadoutFits(TextBlock readout, string expected, double minimumFontSize)
        {
            Assert.Equal(expected, readout.Text);
            var fit = readout.GetVisualAncestors().OfType<Viewbox>().First();
            var textRect = new Rect(readout.Bounds.Size).TransformToAABB(readout.TransformToVisual(app.Window)!.Value);
            var fitRect = new Rect(app.InWindow(fit, default), fit.Bounds.Size);
            Assert.True(fitRect.Inflate(0.5).Contains(textRect), $"'{expected}' leaves its fitted readout: {textRect} vs {fitRect}");
            Assert.True(textRect.Height >= 8, $"'{expected}' shrank below a readable height: {textRect}");
            var transform = readout.TransformToVisual(app.Window)!.Value;
            var renderedFontSize = readout.FontSize * Math.Sqrt((transform.M11 * transform.M11) + (transform.M12 * transform.M12));
            Assert.True(renderedFontSize >= minimumFontSize - 0.1, $"'{expected}' renders at {renderedFontSize:F2} DIP; minimum is {minimumFontSize}.");
        }

        var rows = new (string Position, string Time, string Tempo, string Meter, string Loop)[]
        {
            ("5.3.240", "0:09.480", "120.0", "4/4", "5-9"),
            ("248.2.120", "9:52.480", "174.0", "4/4", "241-249"),
            ("72.11.455", "3:14.062", "92.5", "15/16", "65-73"),
            ("999.12.959", "125:43.250", "300.0", "12/8", "993-1001"),
            ("1024.3.480", "34:08.000", "120.0", "4/4", "1017-1025"),
            ("132.16.880", "4:51.770", "140.0", "16/16", "129-137"),
            ("998.7.000", "125:41.500", "300.0", "12/8", "993-1001"),
        };

        var counterWidth = counter.Bounds.Width;
        // Only the counter (by meter band) and the loop range (sized to its text) may change the bar's width.
        var barWidth = app.Find<Border>("TransportBar").Bounds.Width - loopChip.Bounds.Width;
        var index = 0;
        keyboard.IsEnabled = true;
        app.ViewModel.Loop.ToggleCommand.Execute(null);
        foreach (var row in rows)
        {
            app.ViewModel.CommitMeter(row.Meter);
            app.ViewModel.CommitTempo(row.Tempo);
            keyboard.Octave = index is 1 or 3 or 6 ? -2 : index == 2 ? 8 : 3;
            app.ViewModel.IsCountInEnabled = index == rows.Length - 1;
            if (app.ViewModel.IsCountInEnabled)
            {
                app.ViewModel.CountInBars = 2;
                await app.ViewModel.RecordCommand.ExecuteAsync(null);
            }
            else
            {
                app.ViewModel.PlayPauseCommand.Execute(null);
            }

            await AppUnderTest.WaitUntilAsync(() =>
            {
                app.Playback.Engine.Pump();
                app.Settle();
                return index == rows.Length - 1 ? app.ViewModel.IsCountingIn : app.ViewModel.IsPlaying;
            }, "transport stress state to start");
            Assert.Equal(index == rows.Length - 1, app.ViewModel.IsCountingIn);
            app.ViewModel.OnFrame();
            position.Text = row.Position;
            time.Text = row.Time;
            loopRange.Text = row.Loop;
            app.Settle();

            if (app.ViewModel.IsCountingIn)
            {
                var red = (Avalonia.Media.Color)Avalonia.Application.Current!.FindResource("Transport.RecordForegroundColor")!;
                Assert.Contains("countingIn", app.Find<Border>("TransportBar").Classes);
                Assert.Equal(red, Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(position.Foreground).Color);
                Assert.Equal(red, Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(countInText.Foreground).Color);
            }

            var counterRect = new Rect(app.InWindow(counter, default), counter.Bounds.Size);
            var positionRect = new Rect(app.InWindow(positionFitBox, default), positionFitBox.Bounds.Size);
            var timeRect = new Rect(app.InWindow(timeFitBox, default), timeFitBox.Bounds.Size);
            Assert.True(positionRect.Left >= counterRect.Left - 0.5 && positionRect.Right <= counterRect.Right + 0.5, $"position box outside counter: {positionRect} vs {counterRect}");
            // Compact layout may hide elapsed time in favour of tooltip; normal keeps it visible in-row.
            if (timeFitBox.IsEffectivelyVisible)
            {
                Assert.True(timeRect.Left >= counterRect.Left - 0.5 && timeRect.Right <= counterRect.Right + 0.5, $"time box outside counter: {timeRect} vs {counterRect}");
                Assert.True(timeRect.Left >= positionRect.Right - 0.5, $"position/time overlap: {positionRect} / {timeRect}");
                Assert.True(timeRect.Left - positionRect.Right <= 10, $"elapsed time must follow the position, as in the reference: {positionRect} / {timeRect}");
            }

            var preButton = app.Find<Avalonia.Controls.Primitives.ToggleButton>("CountInButton");
            var preLamp = preButton.GetVisualDescendants().OfType<PathIcon>().Single(icon => icon.Classes.Contains("lit"));
            var preRed = (Avalonia.Media.Color)Avalonia.Application.Current!.FindResource("Transport.RecordForegroundColor")!;
            if (app.ViewModel.IsCountingIn)
            {
                Assert.Equal(preRed, Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(preLamp.Foreground).Color);
            }

            Assert.True(loopChip.Bounds.Width > 0);
            Assert.True(tempo.Bounds.Width > 0 && meter.Bounds.Width > 0);
            AssertReadoutFits(tempo, row.Tempo, 13);
            AssertReadoutFits(meter, row.Meter, 10);
            AssertReadoutFits(position, row.Position, 13.5);
            AssertReadoutFits(loopRange, row.Loop, 8.5);
            var counterInset = (Thickness)Avalonia.Application.Current!.FindResource("Inset.TransportCounter")!;
            var renderedPosition = new Rect(position.Bounds.Size).TransformToAABB(position.TransformToVisual(app.Window)!.Value);
            Assert.Equal(counterRect.Left + counterInset.Left, renderedPosition.Left, 0.5);
            if (timeFitBox.IsEffectivelyVisible)
            {
                AssertReadoutFits(time, row.Time, 9.5);
            }

            Assert.Equal(barWidth - counterWidth, app.Find<Border>("TransportBar").Bounds.Width - loopChip.Bounds.Width - counter.Bounds.Width, 0.5);
            app.SaveFrame($"transport-reference-{(int)width}-{index++}");
            app.ViewModel.PlayPauseCommand.Execute(null);
            await AppUnderTest.WaitUntilAsync(() =>
            {
                app.Playback.Engine.Pump();
                app.Settle();
                return !app.ViewModel.IsTransportRolling;
            }, "transport stress state to stop");
        }

        // Explicit edge values from acceptance notes.
        time.Text = "999:59.999";
        loopRange.Text = "1000-1008";
        position.Text = "1024.3.480";
        app.Settle();
        Assert.True(time.Bounds.Width > 0);
        Assert.Equal("1000-1008", loopRange.Text);
        Assert.StartsWith("1024.", position.Text, StringComparison.Ordinal);
        AssertReadoutFits(loopRange, "1000-1008", 8.5);
        AssertReadoutFits(position, "1024.3.480", 13.5);
        if (timeFitBox.IsEffectivelyVisible)
        {
            AssertReadoutFits(time, "999:59.999", 9.5);
        }


        // Count-in indicator remains in the counter area and keyboard readout remains reachable.
        app.ViewModel.IsCountInEnabled = true;
        app.Settle();
        var countInLamp = app.Find<Avalonia.Controls.Primitives.ToggleButton>("CountInButton").GetVisualDescendants().OfType<PathIcon>().Single(icon => icon.Classes.Contains("lit"));
        var recordRed = (Avalonia.Media.Color)Avalonia.Application.Current!.FindResource("Transport.RecordForegroundColor")!;
        Assert.NotEqual(recordRed, Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(countInLamp.Foreground).Color);
        await app.ViewModel.RecordCommand.ExecuteAsync(null);
        app.Playback.Engine.Pump();
        app.ViewModel.OnFrame();
        app.Settle();
        Assert.True(app.ViewModel.IsCountingIn);
        Assert.Equal(width >= 1280, countInText.IsEffectivelyVisible);
        Assert.False(timeFitBox.IsEffectivelyVisible);

        Assert.Equal("Computer keyboard MIDI", AutomationProperties.GetName(keyboardButton));
        app.RightClick(keyboardButton);
        Assert.True(keysReadout.IsEffectivelyVisible);
        Assert.Equal("Computer keyboard octave and velocity", AutomationProperties.GetName(keysReadout));
    });

    [Theory]
    [InlineData(1100, 720, "compact")]
    [InlineData(1440, 900, "normal")]
    public Task TheSidePanes_LeaveNoRail_OpenOrHidden_AndTheirHeadersCarryTheirIcons(double width, double height, string size) => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenSongAsync();
        app.Window.Width = width;
        app.Window.Height = height;
        app.ViewModel.Workspace.Inspector.ShowCommand.Execute(null);
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.Settle();
        await app.SettleTransitionsAsync();

        // No border rails at all: no strip, no reserved column.
        var grid = app.Find<Grid>("WorkspaceGrid");
        Assert.DoesNotContain(app.Window.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("rail"));
        Assert.DoesNotContain(app.Window.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("railItem"));

        // Open: the panes reach the window's edges, and each header leads with its own icon before its title.
        var inspector = app.Find<Panel>("InspectorDock");
        var browser = app.Find<Panel>("BrowserDock");
        Assert.Equal(0, app.InWindow(inspector, default).X, 0.5);
        Assert.Equal(grid.Bounds.Width, app.InWindow(browser, new Point(browser.Bounds.Width, 0)).X, 0.5);
        foreach (var (dock, title) in new[] { (inspector, "Inspector"), (browser, "Browser") })
        {
            var glyph = AppUnderTest.Within<PathIcon>(dock, i => i.Classes.Contains("dockGlyph"));
            var text = AppUnderTest.Within<TextBlock>(dock, t => t.Classes.Contains("dockTitle") && t.Text == title);
            Assert.True(glyph.IsEffectivelyVisible);
            Assert.Equal((double)Avalonia.Application.Current!.FindResource("Icon.SizeSmall")!, glyph.Bounds.Width);
            Assert.True(app.InWindow(glyph, new Point(glyph.Bounds.Width, 0)).X < app.InWindow(text, default).X, $"{title}'s icon should lead its title");
        }

        Assert.True(File.Exists(app.SaveFrame($"rails-gone-{size}-open")));

        // The side panes' toggles live at the status bar's ends, under their panes, not in the top bar.
        var statusBar = app.Find<Border>("StatusBar");
        var inspectorToggle = app.Find<Avalonia.Controls.Primitives.ToggleButton>("InspectorButton");
        var browserToggle = app.Find<Avalonia.Controls.Primitives.ToggleButton>("BrowserButton");
        Assert.Contains(statusBar, inspectorToggle.GetVisualAncestors());
        Assert.Contains(statusBar, browserToggle.GetVisualAncestors());
        Assert.DoesNotContain(inspectorToggle.GetVisualAncestors(), a => a.Name == "WorkspaceTools");
        Assert.DoesNotContain(browserToggle.GetVisualAncestors(), a => a.Name == "WorkspaceTools");
        var inspectorAt = new Rect(app.InWindow(inspectorToggle, default), inspectorToggle.Bounds.Size);
        var browserAt = new Rect(app.InWindow(browserToggle, default), browserToggle.Bounds.Size);
        Assert.True(inspectorAt.Right <= inspector.Bounds.Width, $"The Inspector toggle ({inspectorAt}) should sit under the Inspector.");
        Assert.True(browserAt.Left >= app.InWindow(browser, default).X, $"The Browser toggle ({browserAt}) should sit under the Browser.");
        Assert.True(inspectorAt.Width >= 24 && inspectorAt.Height >= 24 && browserAt.Width >= 24 && browserAt.Height >= 24, $"Toggle targets: {inspectorAt.Size}, {browserAt.Size}.");

        // Hidden from the control bar: nothing is left at either edge; the arranger runs the full width.
        app.Click(app.Find<Avalonia.Controls.Primitives.ToggleButton>("InspectorButton"));
        app.Click(app.Find<Avalonia.Controls.Primitives.ToggleButton>("BrowserButton"));
        app.Settle();
        Assert.False(app.ViewModel.IsInspectorVisible);
        Assert.False(app.ViewModel.Workspace.Browser.IsDocked);
        Assert.Equal(0, grid.ColumnDefinitions[0].ActualWidth);
        Assert.Equal(0, grid.ColumnDefinitions[4].ActualWidth);
        var tracks = app.Find<Border>("TrackViewHeader");
        Assert.Equal(0, app.InWindow(tracks, default).X, 0.5);
        Assert.Equal(grid.Bounds.Width, grid.ColumnDefinitions[2].ActualWidth, 0.5);
        // The toggles stay put while their panes are hidden.
        Assert.Equal(inspectorAt.X, app.InWindow(inspectorToggle, default).X, 0.5);
        Assert.Equal(inspectorAt.Y, app.InWindow(inspectorToggle, default).Y, 0.5);
        Assert.Equal(browserAt.X, app.InWindow(browserToggle, default).X, 0.5);
        Assert.Equal(browserAt.Y, app.InWindow(browserToggle, default).Y, 0.5);
        Assert.True(File.Exists(app.SaveFrame($"rails-gone-{size}-hidden")));

        // And they come back from the same toggles, and the inspector from the View menu too.
        app.Click(app.Find<Avalonia.Controls.Primitives.ToggleButton>("BrowserButton"));
        Assert.True(app.ViewModel.Workspace.Browser.IsDocked);
        var view = NativeMenu.GetMenu(app.Window)!.Items.OfType<NativeMenuItem>().Single(i => i.Header?.Replace("_", "") == "View").Menu!.Items.OfType<NativeMenuItem>();
        view.Single(i => i.Header?.StartsWith("Inspector", StringComparison.Ordinal) == true).Command!.Execute(null);
        app.Settle();
        Assert.True(app.ViewModel.IsInspectorVisible);
        Assert.True(inspector.IsEffectivelyVisible);
        Assert.True(browser.IsEffectivelyVisible);
    });

    [Theory]
    [InlineData(1100, 720, "narrow")]
    [InlineData(1280, 800, "laptop")]
    [InlineData(1440, 900, "normal")]
    [InlineData(1920, 1080, "wide")]
    public Task TheWorkspace_WithAPopulatedChain(double width, double height, string size) => HeadlessApp.RunAsync(async () =>
    {
        await using var plugins = Plugins();
        await using var app = await OpenSongAsync(s => new PluginDeviceHost(plugins, s, [Sine, Gain]));
        app.Window.Width = width;
        app.Window.Height = height;
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.Settle();
        var view = app.ViewModel.DeviceView!;
        view.InsertAt(0, BuiltIn("Arpeggiator"));
        view.InsertAt(1, PluginDeviceHost.DefinitionOf(Sine));
        view.InsertAt(2, BuiltIn("Transpose"));
        app.Settle();
        await AppUnderTest.WaitUntilAsync(() => view.Devices.Count == 3 && view.Devices[1].Parameters.Count > 0, "the chain and the plugin's parameters");
        await AppUnderTest.WaitUntilAsync(() => app.ViewModel.Tracks[0].StatusLine == Sine.DisplayName, "the track to name its instrument");
        view.SelectedDevice = view.Devices[1];
        await app.SettleTransitionsAsync();

        Assert.True(File.Exists(app.SaveFrame($"showcase-{size}-chain")));
        Assert.True(app.Find<ContentControl>("DockedDeviceView").IsEffectivelyVisible);
    });

    [Theory]
    [InlineData(1280, 800, "laptop")]
    [InlineData(1440, 900, "normal")]
    public Task TheDeviceView_ShowsTheSignalAtEveryJunction(double width, double height, string size) => HeadlessApp.RunAsync(async () =>
    {
        await using var plugins = Plugins();
        await using var app = await OpenSongAsync(s => new PluginDeviceHost(plugins, s, [Sine, Gain]));
        app.Window.Width = width;
        app.Window.Height = height;
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();
        var view = app.ViewModel.DeviceView!;
        view.InsertAt(0, BuiltIn("Arpeggiator"));
        view.InsertAt(1, PluginDeviceHost.DefinitionOf(Sine));
        view.InsertAt(2, PluginDeviceHost.DefinitionOf(Gain));
        app.Settle();
        await AppUnderTest.WaitUntilAsync(() => view.Devices.Count == 3 && view.Devices[1].Parameters.Count > 0, "the chain and the plugin's parameters");
        await app.SettleTransitionsAsync();

        // Idle: seams are quiet hairlines; only the lamp where notes can be is outlined.
        app.ViewModel.OnFrame();
        await app.SettleTransitionsAsync();
        Assert.True(File.Exists(app.SaveFrame($"showcase-{size}-junctions-idle")));
        Assert.True(File.Exists(SaveDeviceView(app, $"showcase-{size}-junctions-idle-closeup")));

        // Runtime junction telemetry lights the arpeggiator's output, not the track-wide held-key flag.
        var levels = new Dictionary<Guid, Bluestone.Audio.MeterReading>
        {
            [view.Devices[0].Output.Key] = new(0, 0, 0, 0) { NotesHeld = true },
            [view.Devices[1].Output.Key] = new(0.62f, 0.55f, 0.32f, 0.28f) { NotesHeld = true },
            [view.Devices[2].Output.Key] = new(0.93f, 0.88f, 0.5f, 0.46f) { NotesHeld = true },
        };
        app.ViewModel.JunctionLevelSource = key => levels.TryGetValue(key, out var reading) ? reading : null;
        var lead = app.ViewModel.Tracks[0].Id;
        app.Playback.Live.Post(lead, Midi.Wire.ChannelMessage.NoteOn(MidiChannel.FromIndex(0), new NoteNumber(60), new Velocity(100)), TimeSpan.Zero);
        app.ViewModel.OnFrame();
        app.ViewModel.OnFrame();
        await app.SettleTransitionsAsync();

        Assert.True(view.Input.NotesHeld);
        Assert.True(view.Devices[2].Output.Levels.IsActive);
        Assert.True(File.Exists(app.SaveFrame($"showcase-{size}-junctions-playing")));
        Assert.True(File.Exists(SaveDeviceView(app, $"showcase-{size}-junctions-playing-closeup")));

        // At the LED glow's full strength the MIDI LEDs' bloom still fades out inside their seams.
        var (glowOn, glowStrength) = (Glow.IsOn, Glow.Strength);
        Glow.Use(true, 2);
        await app.SettleTransitionsAsync();
        Assert.True(File.Exists(app.SaveFrame($"showcase-{size}-junctions-glow2")));
        Glow.Use(glowOn, glowStrength);
        await app.SettleTransitionsAsync();

        // An over lights the top of the level while it lasts; it does not stay lit as the mixer's clip light does. This is
        // a seam between two devices (the synth into the effect), so the clip lamp sits in the narrow ladder.
        var seams = app.Find<ContentControl>("DockedDeviceView").GetVisualDescendants().OfType<Desktop.Controls.ChainJunction>().ToList();
        var seam = seams.Single(s => s.Signal == view.Devices[1].Output);
        levels[view.Devices[1].Output.Key] = new(1.1f, 0.9f, 0.6f, 0.5f) { LastOverTimestamp = System.Diagnostics.Stopwatch.GetTimestamp() };
        app.ViewModel.OnFrame();
        Assert.Contains("clipping", seam.Describe(), StringComparison.Ordinal);
        levels[view.Devices[1].Output.Key] = new(0.5f, 0.5f, 0.3f, 0.3f);
        app.ViewModel.OnFrame();
        Assert.True(view.Devices[1].Output.Levels.Clipped);
        Assert.DoesNotContain("clipping", seam.Describe(), StringComparison.Ordinal);

        // The latched clip lamp is said, with how to clear it from the keyboard.
        Assert.Contains("clip latched", seam.Describe(), StringComparison.Ordinal);
        Assert.True(seam.Ladder.IsClipped);
        Assert.True(File.Exists(app.SaveFrame($"showcase-{size}-junctions-clip")));

        // Hovered with notes held, the + floats over the ladder's lower end and the lit MIDI LED stays at the foot.
        var notes = seams.Single(s => s.Signal == view.Devices[1].Arriving);
        Assert.True(notes.Signal!.NotesHeld);
        app.Window.MouseMove(app.InWindow(notes, notes.Targets.Plus.Center));
        app.Settle();
        Assert.True(notes.ShowsPlus);
        Assert.Equal(notes.LampCentre, notes.DrawnLamp);
        Assert.True(notes.LampGlow > 0.99);
        Assert.True(File.Exists(app.SaveFrame($"showcase-{size}-junctions-hover")));
    });

    [Theory]
    [InlineData(1280, 800, "compact")]
    [InlineData(1440, 900, "normal")]
    public Task TheDeviceView_ShowsIndependentJunctionNotes(double width, double height, string size) => HeadlessApp.RunAsync(async () =>
    {
        await using var plugins = Plugins();
        await using var app = await OpenSongAsync(s => new PluginDeviceHost(plugins, s, [Sine, Gain]));
        app.Window.Width = width;
        app.Window.Height = height;
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();
        var view = app.ViewModel.DeviceView!;
        view.InsertAt(0, PluginDeviceHost.DefinitionOf(Sine));
        view.InsertAt(1, BuiltIn("Arpeggiator"));
        view.InsertAt(2, PluginDeviceHost.DefinitionOf(Gain));
        app.Settle();
        await AppUnderTest.WaitUntilAsync(() => view.Devices.Count == 3 && view.Devices[0].Parameters.Count > 0, "the fixture chain and the plugin's parameters");
        await app.SettleTransitionsAsync();

        // Reference Sine occupies the source position only. All note flags below are injected UI fixtures:
        // this is neither its actual MIDI output nor a third-party generator. Audio levels stay fixed.
        var levels = new Dictionary<Guid, Bluestone.Audio.MeterReading>();
        app.ViewModel.JunctionLevelSource = key => levels.TryGetValue(key, out var reading) ? reading : null;
        foreach (var state in new[]
        {
            (Name: "input-only", Input: true, Source: false, Processor: false),
            (Name: "source-held-gate-closed", Input: false, Source: true, Processor: false),
            (Name: "source-held-gate-open", Input: false, Source: true, Processor: true),
        })
        {
            levels[view.Input.Key] = new(0, 0, 0, 0) { NotesHeld = state.Input };
            levels[view.Devices[0].Output.Key] = new(0.62f, 0.55f, 0.32f, 0.28f) { NotesHeld = state.Source };
            levels[view.Devices[1].Output.Key] = new(0.62f, 0.55f, 0.32f, 0.28f) { NotesHeld = state.Processor };
            levels[view.Devices[2].Output.Key] = new(0.93f, 0.88f, 0.5f, 0.46f) { NotesHeld = state.Processor };
            app.ViewModel.OnFrame();
            app.ViewModel.OnFrame();
            await app.SettleTransitionsAsync();

            Assert.Equal(state.Input, view.Input.NotesHeld);
            Assert.Equal(state.Source, view.Devices[0].Output.NotesHeld);
            Assert.Equal(state.Processor, view.Devices[1].Output.NotesHeld);
            Assert.Equal(state.Processor, view.Devices[2].Output.NotesHeld);
            Assert.True(view.Devices[0].Output.Levels.IsActive);
            Assert.True(view.Devices[2].Output.Levels.IsActive);
            Assert.True(File.Exists(app.SaveFrame($"junction-note-{size}-{state.Name}")));
            Assert.True(File.Exists(SaveDeviceView(app, $"junction-note-{size}-{state.Name}-closeup")));
        }
    });

    /// <summary>
    /// The README's screenshot (docs/images/bluestone-workspace.png): the workspace mid-performance, a Device View chain with
    /// notes held and audio flowing, so every junction shows its signal, and one point routed on to another track. Only
    /// built-in devices and Bluestone's reference plugins appear (TRADEMARKS.md: no third-party artwork).
    /// </summary>
    [Fact]
    public Task TheReadmeScreenshot_ShowsAChainWithItsSignalAtEveryJunction() => HeadlessApp.RunAsync(async () =>
    {
        await using var plugins = Plugins();
        await using var app = await OpenSongAsync(s => new PluginDeviceHost(plugins, s, [Sine, Gain]));
        app.Window.Width = 1440;
        app.Window.Height = 900;
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();
        var view = app.ViewModel.DeviceView!;
        view.InsertAt(0, BuiltIn("Arpeggiator"));
        view.InsertAt(1, BuiltIn("Transpose"));
        view.InsertAt(2, PluginDeviceHost.DefinitionOf(Sine));
        view.InsertAt(3, PluginDeviceHost.DefinitionOf(Gain));
        app.Settle();
        await AppUnderTest.WaitUntilAsync(() => view.Devices.Count == 4 && view.Devices[2].Parameters.Count > 0 && view.Devices[3].Parameters.Count > 0, "the chain and the plugins' parameters");
        await AppUnderTest.WaitUntilAsync(() => app.ViewModel.Tracks[0].StatusLine == Sine.DisplayName, "the track to name its instrument");

        // The arpeggiated line also plays the Pad: the point after the Arpeggiator is routed on, and shows it.
        app.Session.Execute(RoutingCommands.Connect(SignalConnection.Create(SignalKind.Events, SignalNode.Device(view.Devices[0].Id), SignalNode.Track(app.ViewModel.Tracks[2].Id)), app.Playback.Devices.Lookup));
        app.ViewModel.Workspace.Browser.CollapseCommand.Execute(null);
        app.Settle();
        Assert.True(view.Devices[0].Output.IsRouted);

        // Playing: notes held light the MIDI LEDs; the synth sounds and the gain after it lifts it towards the top.
        var levels = new Dictionary<Guid, Bluestone.Audio.MeterReading>
        {
            [view.Devices[2].Output.Key] = new(0.42f, 0.36f, 0.22f, 0.19f),
            [view.Devices[3].Output.Key] = new(0.79f, 0.7f, 0.43f, 0.38f),
        };
        app.ViewModel.JunctionLevelSource = key => levels.TryGetValue(key, out var reading) ? reading : null;
        app.Playback.Live.Post(app.ViewModel.Tracks[0].Id, Midi.Wire.ChannelMessage.NoteOn(MidiChannel.FromIndex(0), new NoteNumber(60), new Velocity(100)), TimeSpan.Zero);
        view.SelectedDevice = view.Devices[2];
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        for (var frame = 0; frame < 20; frame++)
        {
            app.ViewModel.OnFrame();
            await Task.Delay(20);
            app.Settle();
        }

        await app.SettleTransitionsAsync();
        Assert.True(view.Input.NotesHeld);
        Assert.True(view.Devices[3].Output.Levels.IsActive);
        Assert.True(File.Exists(app.SaveFrame("readme-workspace")));
    });

    /// <summary>
    /// The real workspace seeded like the approved R6 chain mockup (frames/approved/production-chain*.png), at 1440 × 900 and
    /// at 2x: a playing four-device chain with notes held, one card selected, a loop set. Explicit: run it when reviewing the look.
    /// </summary>
    [Fact(Explicit = true)]
    public Task RenderTheApprovedWorkspace() => HeadlessApp.RunAsync(async () =>
    {
        await using var plugins = Plugins();
        await using var app = await OpenSongAsync(s => new PluginDeviceHost(plugins, s, [Sine, Gain]));
        app.Window.Width = 1440;
        app.Window.Height = 900;
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();
        var view = app.ViewModel.DeviceView!;
        view.InsertAt(0, BuiltIn("Arpeggiator"));
        view.InsertAt(1, BuiltIn("Transpose"));
        view.InsertAt(2, PluginDeviceHost.DefinitionOf(Sine));
        view.InsertAt(3, PluginDeviceHost.DefinitionOf(Gain));
        app.Settle();
        await AppUnderTest.WaitUntilAsync(() => view.Devices.Count == 4 && view.Devices[2].Parameters.Count > 0 && view.Devices[3].Parameters.Count > 0, "the chain and the plugins' parameters");
        app.ViewModel.Workspace.Browser.CollapseCommand.Execute(null);
        app.ViewModel.Workspace.Inspector.CollapseCommand.Execute(null);
        app.ViewModel.Loop.CommitStart("2.1.1");
        app.ViewModel.Loop.CommitLength("2.0.0");
        if (!app.ViewModel.Loop.IsEnabled)
        {
            app.ViewModel.Loop.ToggleCommand.Execute(null);
        }

        var levels = new Dictionary<Guid, Bluestone.Audio.MeterReading>
        {
            [view.Devices[2].Output.Key] = new(0.62f, 0.55f, 0.36f, 0.31f),
            [view.Devices[3].Output.Key] = new(0.84f, 0.78f, 0.5f, 0.45f),
        };
        app.ViewModel.JunctionLevelSource = key => levels.TryGetValue(key, out var reading) ? reading : null;
        app.Playback.Live.Post(app.ViewModel.Tracks[0].Id, Midi.Wire.ChannelMessage.NoteOn(MidiChannel.FromIndex(0), new NoteNumber(60), new Velocity(100)), TimeSpan.Zero);
        view.SelectedDevice = view.Devices[2];
        for (var frame = 0; frame < 20; frame++)
        {
            app.ViewModel.OnFrame();
            await Task.Delay(20);
            app.Settle();
        }

        await app.SettleTransitionsAsync();
        var destination = Path.Combine(AppContext.BaseDirectory, "frames", "approved");
        Directory.CreateDirectory(destination);
        File.Copy(app.SaveFrame("workspace-approved"), Path.Combine(destination, "production-chain.png"), overwrite: true);
        var root = (Control)app.Window.Content!;
        app.Window.Content = null;
        app.Window.Content = new LayoutTransformControl { LayoutTransform = new Avalonia.Media.ScaleTransform(2, 2), Child = root };
        app.Window.Width = 2880;
        app.Window.Height = 1800;
        app.Settle();
        await app.SettleTransitionsAsync();
        File.Copy(app.SaveFrame("workspace-approved@2x"), Path.Combine(destination, "production-chain@2x.png"), overwrite: true);
    });

    /// <summary>
    /// A receiver says where it takes its signal from and whether it mixes or replaces, its pill opens the source picker,
    /// and an effect whose sidechain is keyed shows the SC chip in its key's colour.
    /// </summary>
    [Fact]
    public Task TheDeviceInputs_ShowWhereReceiversAndSidechainsTakeTheirSignal() => HeadlessApp.RunAsync(async () =>
    {
        await using var plugins = Plugins();
        await using var app = await OpenSongAsync(s => new PluginDeviceHost(plugins, s, [Sine, Gain]));
        app.Window.Width = 1440;
        app.Window.Height = 900;
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();
        var view = app.ViewModel.DeviceView!;
        view.InsertAt(0, PluginDeviceHost.DefinitionOf(Sine));
        view.InsertAt(1, PluginDeviceHost.DefinitionOf(Gain));
        view.InsertAt(2, BuiltIn("Audio Source"));
        view.InsertAt(3, BuiltIn("Note Source"));
        app.Settle();
        await AppUnderTest.WaitUntilAsync(() => view.Devices.Count == 4 && view.Devices[0].Parameters.Count > 0, "the chain and the plugin's parameters");
        var deviceView = app.Find<ContentControl>("DockedDeviceView");

        // The effect's sidechain is not shown until it can be used: reference plugins have no aux bus.
        Assert.Null(view.Devices[1].Sidechain);
        var chip = deviceView.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("scChip")).ToList();
        Assert.All(chip, c => Assert.False(c.IsEffectivelyVisible));

        // Keyed through the routing (as a project made where it has one would be), the chip shows, in the key's colour.
        app.Session.Execute(RoutingCommands.Connect(SignalConnection.Create(SignalKind.Audio, SignalNode.Track(app.ViewModel.Tracks[2].Id), SignalNode.DeviceInput(view.Devices[1].Id, DeviceInputPort.Sidechain)) with { AudioPurpose = AudioRoutePurpose.Internal }, app.Playback.Devices.Lookup));
        app.Settle();
        Assert.Equal("Pad · Output", view.Devices[1].Sidechain!.SourceText);
        var keyed = deviceView.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("scChip") && b.IsEffectivelyVisible);
        Assert.Contains("keyed", keyed.Classes);

        // The Audio Source takes the Pad's output; the Note Source has no source yet, and invites one.
        var audio = view.Devices[2].Receiver!;
        audio.Picker.Open();
        audio.Picker.ChooseCommand.Execute(audio.Picker.Rows.First(r => r.Owner == "Pad" && r.Name == "Output"));
        app.Settle();
        Assert.Equal("Pad · Output", view.Devices[2].Receiver!.SourceText);
        Assert.Equal("0 dB", view.Devices[2].VisibleParameters.Single().ValueText);
        Assert.False(view.Devices[3].Receiver!.HasSource);
        await app.SettleTransitionsAsync();
        Assert.True(File.Exists(SaveDeviceView(app, "device-inputs")));

        // Clicking the empty pill opens the picker.
        var pills = deviceView.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("sourcePill") && b.IsEffectivelyVisible).ToList();
        Assert.Equal(2, pills.Count);
        app.Click(pills[1]);
        await app.SettleTransitionsAsync();
        var picker = app.Window.GetVisualDescendants().OfType<Desktop.Views.SourcePickerView>().FirstOrDefault()
            ?? Avalonia.Controls.Primitives.OverlayLayer.GetOverlayLayer(app.Window)?.GetVisualDescendants().OfType<Desktop.Views.SourcePickerView>().FirstOrDefault();
        Assert.NotNull(picker);
        // Its own chain before it (never itself or later), and the other tracks.
        var rows = view.Devices[3].Receiver!.Picker.Rows;
        Assert.Contains(rows, r => r.Owner == "Lead" && r.Name == "Input");
        Assert.DoesNotContain(rows, r => r.Owner == "Lead" && r.Name is "After Note Source" or "Output");
        Assert.Contains(rows, r => r.Owner == "Bass" && r.Name == "Output");
        Assert.True(File.Exists(app.SaveFrame("device-inputs-picker")));
    });

    /// <summary>
    /// The Out strip (ADR 0055): a track's chain ends in its channel strip, shared with the Mixer, playing and then clipped
    /// (its lamp's tooltip and menu), and cleared; Master's chain ends in the Master strip; a MIDI track keeps the Out card.
    /// </summary>
    [Theory]
    [InlineData(1100, 720, "compact")]
    [InlineData(1440, 900, "normal")]
    public Task TheOutStrip_EndsEachAudioChain_AndClearsEveryClipInIt(double width, double height, string size) => HeadlessApp.RunAsync(async () =>
    {
        await using var plugins = Plugins();
        await using var app = await OpenSongAsync(s => new PluginDeviceHost(plugins, s, [Sine, Gain]));
        app.Window.Width = width;
        app.Window.Height = height;
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();
        var view = app.ViewModel.DeviceView!;
        view.InsertAt(0, BuiltIn("Arpeggiator"));
        view.InsertAt(1, PluginDeviceHost.DefinitionOf(Sine));
        view.InsertAt(2, PluginDeviceHost.DefinitionOf(Gain));
        app.Settle();
        await AppUnderTest.WaitUntilAsync(() => view.Devices.Count == 3 && view.Devices[1].Parameters.Count > 0, "the chain and the plugin's parameters");
        await AppUnderTest.WaitUntilAsync(() => view.OutStrip is not null, "the track's Out strip");
        view.SelectedDevice = view.Devices[2];
        await app.SettleTransitionsAsync();
        var deviceView = app.Find<ContentControl>("DockedDeviceView");
        var stripCard = AppUnderTest.Within<Border>(deviceView, b => b.Name == "OutStripCard");
        Assert.True(stripCard.IsEffectivelyVisible);

        // Playing: the seams carry the chain's own level and the strip its channel's, after the fader.
        var levels = new Dictionary<Guid, Bluestone.Audio.MeterReading>
        {
            [view.Devices[1].Output.Key] = new(0.62f, 0.55f, 0.32f, 0.28f),
            [view.Devices[2].Output.Key] = new(0.71f, 0.66f, 0.4f, 0.36f),
        };
        app.ViewModel.JunctionLevelSource = key => levels.TryGetValue(key, out var reading) ? reading : null;
        var strip = new Bluestone.Audio.MeterReading(0.5f, 0.46f, 0.3f, 0.27f);
        app.ViewModel.MixerConsole.MeterSource = _ => strip;
        var timestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        app.ViewModel.MixerConsole.RefreshMeters(timestamp);
        app.ViewModel.MixerConsole.RefreshMeters(timestamp + 1);
        app.ViewModel.OnFrame();
        app.ViewModel.OnFrame();
        stripCard.BringIntoView();
        await app.SettleTransitionsAsync();
        Assert.True(File.Exists(app.SaveFrame($"out-strip-{size}-playing")));

        // Clipped: an over on the channel lights the strip's lamp; one on the synth lights its seam.
        strip = new Bluestone.Audio.MeterReading(1.1f, 0.9f, 0.6f, 0.5f) { LastOverTimestamp = timestamp + 2 };
        levels[view.Devices[1].Output.Key] = new(1.2f, 1.0f, 0.6f, 0.5f) { LastOverTimestamp = System.Diagnostics.Stopwatch.GetTimestamp() };
        app.ViewModel.MixerConsole.RefreshMeters(timestamp + 2);
        app.ViewModel.OnFrame();
        strip = new Bluestone.Audio.MeterReading(0.5f, 0.46f, 0.3f, 0.27f);
        levels[view.Devices[1].Output.Key] = new(0.62f, 0.55f, 0.32f, 0.28f);
        app.ViewModel.MixerConsole.RefreshMeters(timestamp + 3);
        app.ViewModel.OnFrame();
        await app.SettleTransitionsAsync();
        Assert.True(view.OutStrip!.IsClipped);
        Assert.True(view.Devices[1].Output.Levels.Clipped);
        var lamp = deviceView.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("outClip") && b.IsEffectivelyVisible);
        Assert.StartsWith("Clipped · peak +", ToolTip.GetTip(lamp) as string, StringComparison.Ordinal);
        stripCard.BringIntoView();
        await app.SettleTransitionsAsync();
        Assert.True(File.Exists(app.SaveFrame($"out-strip-{size}-clipped")));
        var lampCenter = app.InWindow(lamp, new Point(lamp.Bounds.Width / 2, lamp.Bounds.Height / 2));
        ToolTip.SetShowDelay(lamp, 0);
        app.Window.MouseMove(lampCenter);
        await app.SettleTransitionsAsync();
        Assert.True(File.Exists(app.SaveFrame($"out-strip-{size}-clipped-tooltip")));
        ToolTip.SetIsOpen(lamp, false);
        app.Window.MouseDown(lampCenter, MouseButton.Right);
        app.Window.MouseUp(lampCenter, MouseButton.Right);
        await app.SettleTransitionsAsync();
        Assert.True(lamp.ContextMenu!.IsOpen);
        Assert.True(File.Exists(app.SaveFrame($"out-strip-{size}-clip-menu")));
        var clearAll = lamp.ContextMenu.Items.OfType<MenuItem>().Single(i => i.Classes.Contains("clearAllClips"));
        Assert.Same(view.ClearAllClipsCommand, clearAll.Command);
        lamp.ContextMenu.Close();

        // Alt-click on the strip's lamp clears every clip in the chain: the seam's too.
        app.Window.MouseDown(app.InWindow(lamp, new Point(lamp.Bounds.Width / 2, lamp.Bounds.Height / 2)), MouseButton.Left, RawInputModifiers.Alt);
        app.Window.MouseUp(app.InWindow(lamp, new Point(lamp.Bounds.Width / 2, lamp.Bounds.Height / 2)), MouseButton.Left, RawInputModifiers.Alt);
        app.Settle();
        Assert.False(view.OutStrip.IsClipped);
        Assert.False(view.Devices[1].Output.Levels.Clipped);
        await app.SettleTransitionsAsync();
        Assert.True(File.Exists(app.SaveFrame($"out-strip-{size}-cleared")));

        // A MIDI track has no channel strip: its chain keeps the meter-only Out card.
        app.ViewModel.Select(app.ViewModel.Tracks[1]);
        await app.SettleTransitionsAsync();
        Assert.Null(app.ViewModel.DeviceView!.OutStrip);
        Assert.True(AppUnderTest.Within<Border>(deviceView, b => b.Name == "OutMeterCard").IsEffectivelyVisible);
        Assert.True(File.Exists(app.SaveFrame($"out-strip-{size}-midi-fallback")));

        // Master's own chain ends in the Master strip, its footer the project's output, with no picker.
        app.Session.Execute(new ProjectCommand("Add a Master insert", p => p.WithChain(DeviceChain.Create(ChainOwner.Master) with
        {
            Devices = [DeviceInstance.Create(PluginDeviceHost.DefinitionOf(Gain).ToReference())],
        })));
        await AppUnderTest.WaitUntilAsync(() => app.ViewModel.MixerConsole.Master.Inserts.Count > 0, "the Master insert");
        app.ViewModel.MixerConsole.Master.Inserts[0].OpenCommand.Execute(null);
        await AppUnderTest.WaitUntilAsync(() => app.ViewModel.DeviceView?.OutMasterStrip is not null, "the Master chain's Out strip");
        app.ViewModel.MixerConsole.RefreshMeters(timestamp + 4);
        app.ViewModel.MixerConsole.RefreshMeters(timestamp + 5);
        app.ViewModel.OnFrame();
        await app.SettleTransitionsAsync();
        Assert.Contains(deviceView.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "→ Project out");
        Assert.True(File.Exists(app.SaveFrame($"out-strip-{size}-master")));
    });

    /// <summary>
    /// The way into an empty Master chain: the Mixer's Master well offers its next row (as a track strip does). It opens the
    /// Master chain in the Device View, whose seam before the Master strip meters its input (and says why it cannot start a
    /// connection), and a first device dropped there creates the chain.
    /// </summary>
    [Theory]
    [InlineData(1100, 720, "compact")]
    [InlineData(1440, 900, "normal")]
    public Task AnEmptyMasterChain_OpensFromTheMixer_AndTakesItsFirstDevice(double width, double height, string size) => HeadlessApp.RunAsync(async () =>
    {
        await using var plugins = Plugins();
        await using var app = await OpenSongAsync(s => new PluginDeviceHost(plugins, s, [Sine, Gain]));
        app.Window.Width = width;
        app.Window.Height = height;
        Assert.Empty(app.ViewModel.MixerConsole.Master.Inserts);

        // Each step waits for what it needs on screen, not for a fixed time: a busy runner lays out and renders later.
        Bluestone.Desktop.Views.MixerConsoleView? VisibleMixer() =>
            app.Window.GetVisualDescendants().OfType<Bluestone.Desktop.Views.MixerConsoleView>().FirstOrDefault(m => m.IsEffectivelyVisible);
        Button? AddToMaster() => VisibleMixer()?.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => AutomationProperties.GetName(b) == "Add a device to Master" && b.IsEffectivelyVisible && b.Bounds.Height > 0);
        Bluestone.Desktop.Views.DeviceViewControl? MasterView() => app.Window.GetVisualDescendants().OfType<Bluestone.Desktop.Views.DeviceViewControl>()
            .FirstOrDefault(c => c.IsEffectivelyVisible && c.DataContext is DeviceViewViewModel { ShowsMaster: true } && c.Bounds.Width > 0);
        ChainJunction? Trail() => MasterView()?.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "TrailLink")?
            .GetVisualDescendants().OfType<ChainJunction>().SingleOrDefault();

        // The Master well's next row: the same + a track strip offers, at both sizes.
        app.ViewModel.Workspace.Mixer.ShowCommand.Execute(null);
        await AppUnderTest.WaitUntilAsync(() => { app.Settle(); return AddToMaster() is not null; }, "the Master well's + row");
        await app.SettleTransitionsAsync();
        var add = AddToMaster()!;
        Assert.Equal("No devices on Master · open its chain in the Device View to add a device", ToolTip.GetTip(add));
        Assert.True(File.Exists(app.SaveFrame($"master-empty-well-{size}")));
        app.Click(add);

        await AppUnderTest.WaitUntilAsync(() => { app.Settle(); return app.ViewModel.DeviceView is { ShowsMaster: true } && Trail() is not null; }, "the Master chain in the Device View");
        await app.SettleTransitionsAsync();
        var view = app.ViewModel.DeviceView!;
        var deviceView = MasterView()!;
        Assert.Same(view, deviceView.DataContext);
        Assert.True(view.IsEmpty);
        Assert.NotNull(view.OutMasterStrip);
        // The empty Master's browse button opens the Browser on audio effects, aimed at the Master chain.
        var browse = AppUnderTest.Within<Button>(deviceView, b => b.Name == "BrowseEmptyChainButton");
        Assert.True(browse.IsEffectivelyVisible);
        Assert.Equal("Browse Audio FX", browse.Content);
        Assert.Equal("Browse Audio FX", AutomationProperties.GetName(browse));
        app.Click(browse);
        await AppUnderTest.WaitUntilAsync(
            () => { app.Settle(); return app.ViewModel.Workspace.Browser.IsDocked && app.ViewModel.Browser.SelectedCategory.Category == BrowserCategory.AudioEffects; },
            "the Browser on Audio FX");
        Assert.Same(view, app.ViewModel.Workspace.ActiveDeviceView);
        Assert.True(app.ViewModel.Browser.HasTarget);
        Assert.Equal("Into Master, as its first device", app.ViewModel.Browser.TargetText);
        Assert.True(File.Exists(app.SaveFrame($"master-empty-browse-{size}")));

        // Empty, the seam before the Master strip is the chain's input, metered; it cannot start a connection, and says why.
        await AppUnderTest.WaitUntilAsync(() => { app.Settle(); return Trail()?.Signal == view.Input; }, "the seam before Master on the chain's input");
        var trail = Trail()!;
        var seam = app.InWindow(trail, new Point(trail.Bounds.Width / 2, trail.Bounds.Height / 2));
        app.Window.MouseDown(seam, MouseButton.Right);
        app.Window.MouseUp(seam, MouseButton.Right);
        await AppUnderTest.WaitUntilAsync(() => { app.Settle(); return trail.ContextMenu!.IsOpen; }, "the seam's menu");
        var route = trail.ContextMenu!.Items.OfType<MenuItem>().Single(m => m.Header as string == "Route from Here…");
        Assert.False(route.IsEnabled);
        Assert.Equal(ChainJunction.MasterRouteReason, ToolTip.GetTip(route));
        Assert.True(ToolTip.GetShowOnDisabled(route));
        trail.ContextMenu.Close();
        ToolTip.SetIsOpen(trail, false);
        app.Window.MouseMove(app.InWindow(deviceView, new Point(deviceView.Bounds.Width - 8, deviceView.Bounds.Height - 8)));
        var levels = new Dictionary<Guid, Bluestone.Audio.MeterReading> { [view.Input.Key] = new(0.55f, 0.5f, 0.3f, 0.27f) };
        app.ViewModel.JunctionLevelSource = key => levels.TryGetValue(key, out var reading) ? reading : null;
        app.ViewModel.MixerConsole.MeterSource = _ => new Bluestone.Audio.MeterReading(0.5f, 0.46f, 0.3f, 0.27f);
        var timestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        app.ViewModel.MixerConsole.RefreshMeters(timestamp);
        app.ViewModel.MixerConsole.RefreshMeters(timestamp + 1);
        app.ViewModel.OnFrame();
        app.ViewModel.OnFrame();
        await app.SettleTransitionsAsync();
        Assert.True(File.Exists(app.SaveFrame($"master-empty-chain-{size}")));

        // A first device dropped into the empty chain creates it.
        var slot = AppUnderTest.Within<Panel>(deviceView, p => p.Name == "EmptySlot");
        await AppUnderTest.WaitUntilAsync(() => { app.Settle(); return slot.IsEffectivelyVisible && slot.Bounds.Width > 0; }, "the empty chain's slot");
        var point = app.InWindow(slot, new Point(slot.Bounds.Width / 2, slot.Bounds.Height / 2));
        var transfer = Bluestone.Desktop.Views.ChainDrag.Insert(PluginDeviceHost.DefinitionOf(Gain)).ToTransfer();
        app.Window.DragDrop(point, Avalonia.Input.Raw.RawDragEventType.DragEnter, transfer, DragDropEffects.Copy | DragDropEffects.Move, RawInputModifiers.None);
        app.Window.DragDrop(point, Avalonia.Input.Raw.RawDragEventType.Drop, transfer, DragDropEffects.Copy | DragDropEffects.Move, RawInputModifiers.None);
        await AppUnderTest.WaitUntilAsync(() => { app.Settle(); return app.ViewModel.MixerConsole.Master.Inserts.Count == 1; }, "the Master's first insert");
        await AppUnderTest.WaitUntilAsync(
            () => { app.Settle(); return app.ViewModel.DeviceView is { ShowsMaster: true, Devices.Count: 1 } shown && Trail()?.Signal == shown.Devices[^1].Output; },
            "the seam before Master on the new device's output");
        await app.SettleTransitionsAsync();
        Assert.True(File.Exists(app.SaveFrame($"master-first-device-{size}")));

        // Back in the Mixer, the Master well lists it, its name the way back into the Device View.
        var insert = Assert.Single(app.ViewModel.MixerConsole.Master.Inserts);
        app.ViewModel.Workspace.Mixer.ShowCommand.Execute(null);
        await AppUnderTest.WaitUntilAsync(
            () => { app.Settle(); return VisibleMixer()?.GetLogicalDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == $"Show {insert.Name} in the Device View") == true; },
            "the Master insert's row in the Mixer");
        await app.SettleTransitionsAsync();
        Assert.True(File.Exists(app.SaveFrame($"master-first-device-mixer-{size}")));
    });

    // The docked Device View alone, at twice the size, for looking at the seams closely.
    private static string SaveDeviceView(AppUnderTest app, string name)
    {
        var control = app.Find<ContentControl>("DockedDeviceView");
        var size = new PixelSize((int)(control.Bounds.Width * 2), (int)(control.Bounds.Height * 2));
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(size, new Vector(192, 192));
        bitmap.Render(control);
        var directory = Path.Combine(AppContext.BaseDirectory, "frames");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{name}.png");
        bitmap.Save(path, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        return path;
    }

    [Theory]
    [InlineData(1280, 800, "laptop")]
    [InlineData(1440, 900, "normal")]
    public Task TheWorkspace_AfterAddingANewTrack(double width, double height, string size) => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenSongAsync();
        app.Window.Width = width;
        app.Window.Height = height;
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.ViewModel.AddTrackCommand.Execute(null);
        await app.SettleTransitionsAsync();

        Assert.True(File.Exists(app.SaveFrame($"showcase-{size}-new-track")));
    });

    [Fact]
    public Task TheWorkspace_WithSeveralTracksSelected() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenSongAsync();
        app.Window.Width = 1440;
        app.Window.Height = 900;
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.ViewModel.SelectAdjacent(1, extend: true);
        await app.SettleTransitionsAsync();

        Assert.True(File.Exists(app.SaveFrame("showcase-normal-multiple")));
    });

    private static uint PixelAt(Window window, Point point)
    {
        window.UpdateLayout();
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");
        var scale = frame.Size.Width / window.Bounds.Width;
        var pixels = new byte[4];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            frame.CopyPixels(new PixelRect((int)(point.X * scale), (int)(point.Y * scale), 1, 1), handle.AddrOfPinnedObject(), pixels.Length, 4);
        }
        finally
        {
            handle.Free();
        }

        return BitConverter.ToUInt32(pixels);
    }
}
