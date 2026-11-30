using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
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
    private static async Task<AppUnderTest> OpenSongAsync(Func<ProjectSession, PluginDeviceHost>? plugins = null, ComputerKeyboardViewModel? keyboard = null)
    {
        var app = await AppUnderTest.OpenAsync(Song(), plugins, keyboard: keyboard);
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

    private static readonly string[] TransportKeys = ["Loop start", "Loop length", "Stop", "Play", "Record", "Loop", "Tempo", "Time signature", "Metronome", "Pre (count-in)", "Computer keyboard"];
    private static readonly string[] TransportEssentials = ["Stop", "Play", "Record", "Loop", "Tempo"];

    [Theory]
    [InlineData(1040, 640, "minimum", "both")]
    [InlineData(1040, 640, "minimum", "inspector")]
    [InlineData(1040, 640, "minimum", "browser")]
    [InlineData(1040, 640, "minimum", "none")]
    [InlineData(1100, 720, "compact", "both")]
    [InlineData(1100, 720, "compact", "none")]
    [InlineData(1440, 900, "normal", "both")]
    [InlineData(1440, 900, "normal", "none")]
    public Task TheTransport_IsOneRowCenterFooter_AndTheFixedSidePanesRunDownToTheStatusLine(double width, double height, string size, string panes) => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenSongAsync();
        app.Window.Width = width;
        app.Window.Height = height;

        // Widths saved by older layouts are ignored: both docked panes are the same fixed width.
        app.ViewModel.Workspace.LeftExtent = 400;
        app.ViewModel.Workspace.RightExtent = 320;
        var workspace = app.ViewModel.Workspace;
        (panes is "both" or "inspector" ? workspace.Inspector.ShowCommand : workspace.Inspector.CollapseCommand).Execute(null);
        (panes is "both" or "browser" ? workspace.Browser.ShowCommand : workspace.Browser.CollapseCommand).Execute(null);

        // The app under test has no computer keyboard; give the transport one, as the app does. Above the XAML binding, which
        // re-reads the (absent) view-model keyboard whenever the group moves between the row and More.
        var readout = app.Find<Border>("KeysReadout");
        var keyboard = new ComputerKeyboardViewModel(new ComputerKeyboardProvider(SystemMonotonicClock.Instance));
        app.Find<StackPanel>("KeysGroup").SetValue(StyledElement.DataContextProperty, keyboard, Avalonia.Data.BindingPriority.Animation);
        app.Settle();
        await app.SettleTransitionsAsync();
        app.Settle();
        Assert.True(File.Exists(app.SaveFrame($"transport-footer-{size}-{panes}")));

        Rect InWindow(Control c) => new(app.InWindow(c, default), c.Bounds.Size);
        var bar = app.Find<Border>("TransportBar");
        var row = app.Find<StackPanel>("TransportControls");
        var overflow = app.Find<StackPanel>("TransportOverflow");
        var transport = InWindow(bar);
        var status = InWindow(app.Find<Border>("StatusBar"));
        var grid = InWindow(app.Find<Grid>("WorkspaceGrid"));
        var paneWidth = (double)Avalonia.Application.Current!.FindResource("Width.SidePane")!;
        var inspector = app.Find<Panel>("InspectorDock");
        var browser = app.Find<Panel>("BrowserDock");
        Assert.Equal(panes is "both" or "inspector", inspector.IsEffectivelyVisible);
        Assert.Equal(panes is "both" or "browser", browser.IsEffectivelyVisible);
        foreach (var dock in new[] { inspector, browser }.Where(d => d.IsEffectivelyVisible))
        {
            Assert.Equal(paneWidth, dock.Bounds.Width, 0.5);
            Assert.Equal(status.Top, InWindow(dock).Bottom, 0.5);
            Assert.Empty(dock.GetVisualDescendants().OfType<ResizeHandle>());
        }

        // The transport is the center's footer, on the status line, exactly one bar high.
        Assert.Equal(status.Top, transport.Bottom, 0.5);
        Assert.Equal(inspector.IsEffectivelyVisible ? InWindow(inspector).Right : grid.Left, transport.Left, 0.5);
        Assert.Equal(browser.IsEffectivelyVisible ? InWindow(browser).Left : grid.Right, transport.Right, 0.5);
        var rowHeight = (double)Avalonia.Application.Current!.FindResource("Height.TransportBar")!;
        Assert.Equal(rowHeight, transport.Height, 0.5);

        // Every control is either in the one row or in More; position, the transport keys and tempo are always in the row.
        List<(string? Name, Rect At, bool Field)> Shown() => bar.GetVisualDescendants().OfType<Control>()
            .Where(c => c is Button or Avalonia.Controls.Primitives.ToggleButton or TextBox && c.IsEffectivelyVisible)
            .Select(c => (Name: AutomationProperties.GetName(c), At: InWindow(c), Field: c is TextBox))
            .ToList();
        var shown = Shown();
        var more = overflow.GetLogicalDescendants().OfType<Control>().Select(AutomationProperties.GetName).ToList();
        foreach (var name in TransportKeys)
        {
            Assert.True(shown.Any(k => k.Name == name) ^ more.Contains(name), $"{name} should be in the row or in More, once. Row: {string.Join(", ", shown.Select(k => k.Name))}; More: {string.Join(", ", more)}; overflow: {string.Join(", ", overflow.Children.Select(c => c.Name))}.");
        }

        foreach (var name in TransportEssentials)
        {
            Assert.Contains(shown, k => k.Name == name);
        }

        Assert.Contains(row.GetVisualDescendants().OfType<TextBlock>(), t => t.Classes.Contains("position") && t.IsEffectivelyVisible);
        Assert.Equal(more.Count > 0, app.Find<Button>("TransportMore").IsEffectivelyVisible);
        if (size == "normal" && panes == "none")
        {
            Assert.Empty(overflow.Children);
        }

        AssertFits(shown);

        // Turning the computer keyboard on or off never moves the row.
        var children = row.Children.ToList();
        keyboard.IsEnabled = true;
        app.Settle();
        await app.SettleTransitionsAsync();
        app.Settle();
        Assert.Equal(transport, InWindow(bar));
        Assert.Equal(children, row.Children.ToList());
        AssertFits(Shown());
        if (row.GetLogicalDescendants().Contains(readout))
        {
            Assert.True(readout.IsHitTestVisible);
            var r = InWindow(readout);
            Assert.True(r.Left >= transport.Left - 0.5 && r.Right <= transport.Right + 0.5 && r.Top >= transport.Top - 0.5 && r.Bottom <= transport.Bottom + 0.5);
            Assert.All(Shown(), k => Assert.True(k.At.Intersect(r).Width < 0.5, $"{k.Name} overlaps the keyboard readout."));
        }

        keyboard.IsEnabled = false;
        app.Settle();
        await app.SettleTransitionsAsync();
        Assert.Equal(transport, InWindow(bar));
        Assert.Equal(children, row.Children.ToList());

        void AssertFits(List<(string? Name, Rect At, bool Field)> controls)
        {
            foreach (var (name, at, field) in controls)
            {
                Assert.True(at.Left >= transport.Left - 0.5 && at.Right <= transport.Right + 0.5 && at.Top >= transport.Top - 0.5 && at.Bottom <= transport.Bottom + 0.5,
                    $"{name} ({at}) should fit inside the transport ({transport}).");
                Assert.True(field || (at.Height >= 24 && at.Width >= 24), $"{name} is {at.Size}.");
                foreach (var (other, otherAt, _) in controls)
                {
                    Assert.True(other == name || at.Intersect(otherAt).Width < 0.5, $"{name} ({at}) overlaps {other} ({otherAt}).");
                }
            }
        }
    });

    [Fact]
    public Task TheTransportMoreFlyout_OpensByKeyboard_EditsTheLoop_AndClosesOnEscape() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenSongAsync();
        app.Window.Width = 1040;
        app.Window.Height = 640;
        app.ViewModel.Workspace.Inspector.ShowCommand.Execute(null);
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.Settle();
        var bar = 4L * app.Session.Project.Sequence.Ppqn.TicksPerQuarterNote;
        app.Session.Execute(LoopCommands.LoopRegion(new TickRange(new Tick(bar), new Tick(3 * bar))));
        app.Settle();

        var more = app.Find<Button>("TransportMore");
        Assert.True(more.IsEffectivelyVisible);
        var start = app.Find<TextBox>("LoopStartBox");
        Assert.Contains(start, app.Find<StackPanel>("TransportOverflow").GetLogicalDescendants());

        more.Focus(NavigationMethod.Tab);
        app.Press(Key.Enter);
        app.Settle();
        Assert.True(more.Flyout!.IsOpen);
        Assert.True(start.IsEffectivelyVisible);
        Assert.Equal("2.1.000", start.Text);
        Assert.True(File.Exists(app.SaveFrame("transport-footer-minimum-more")));

        // Opened from the keyboard, More hands focus to its first field; Tab moves on to the next, committing the start.
        Assert.True(start.IsFocused, "More opened by Return should put focus on the loop start");
        start.SelectAll();
        app.Type("5.1.000");
        app.Press(Key.Tab);
        app.Settle();
        var length = app.Find<TextBox>("LoopLengthBox");
        Assert.True(length.IsFocused, "Tab should move from the loop start to the loop length inside More");
        Assert.Equal(new TickRange(new Tick(4 * bar), new Tick(6 * bar)), app.Session.Project.Loop.Range);

        app.Press(Key.Escape);
        app.Settle();
        if (more.Flyout!.IsOpen)
        {
            // The first Escape leaves the field; the next closes More.
            app.Press(Key.Escape);
            app.Settle();
        }

        Assert.False(more.Flyout!.IsOpen);
        Assert.True(more.IsFocused, "closing More from the keyboard should hand focus back to More");
    });

    [Fact]
    public Task TheTransport_RemainsReachable_WhenTheWindowIsConstrainedTo800Dip() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenSongAsync();
        var configuredMinWidth = app.Window.MinWidth;
        app.Window.MinWidth = 0;
        app.Window.MinHeight = 0;
        app.Window.Width = 800;
        app.Window.Height = 640;
        app.ViewModel.Workspace.Inspector.ShowCommand.Execute(null);
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        var keyboard = new ComputerKeyboardViewModel(new ComputerKeyboardProvider(SystemMonotonicClock.Instance));
        app.Find<StackPanel>("KeysGroup").SetValue(StyledElement.DataContextProperty, keyboard, Avalonia.Data.BindingPriority.Animation);
        app.Settle();
        await app.SettleTransitionsAsync();

        var bar = app.Find<Border>("TransportBar");
        var footer = app.Find<Grid>("TransportFooter");
        var inspector = app.Find<Panel>("InspectorDock");
        var browser = app.Find<Panel>("BrowserDock");
        var controls = app.Find<StackPanel>("TransportControls");
        Assert.False(inspector.IsEffectivelyVisible && browser.IsEffectivelyVisible,
            $"At 800 DIP, collapse side panes rather than obscuring transport controls. Window={app.Window.Bounds.Width}; min={configuredMinWidth}; footer={footer.Bounds.Width}; panes={inspector.IsEffectivelyVisible}/{browser.IsEffectivelyVisible}.");

        Rect InWindow(Control control) => new(app.InWindow(control, default), control.Bounds.Size);
        var footerBounds = InWindow(footer);
        var shown = bar.GetVisualDescendants().OfType<Control>()
            .Where(control => control is Button or Avalonia.Controls.Primitives.ToggleButton or TextBox && control.IsEffectivelyVisible)
            .Select(control => (Name: AutomationProperties.GetName(control), Bounds: InWindow(control), Field: control is TextBox))
            .ToList();
        var more = app.Find<StackPanel>("TransportOverflow").GetLogicalDescendants().OfType<Control>()
            .Select(AutomationProperties.GetName).ToList();
        foreach (var name in TransportKeys)
        {
            Assert.True(shown.Any(control => control.Name == name) ^ more.Contains(name),
                $"{name} should remain reachable in the row or More. Row: {string.Join(", ", shown.Select(control => control.Name))}; More: {string.Join(", ", more)}.");
        }

        foreach (var name in TransportEssentials)
        {
            Assert.Contains(shown, control => control.Name == name);
        }

        Assert.Contains(controls.GetVisualDescendants().OfType<TextBlock>(), text => text.Classes.Contains("position") && text.IsEffectivelyVisible);
        foreach (var (name, bounds, field) in shown)
        {
            Assert.True(bounds.Left >= footerBounds.Left - 0.5 && bounds.Right <= footerBounds.Right + 0.5,
                $"{name} at {bounds} must remain within the 800-DIP transport footer {footerBounds}.");
            Assert.True(field || (bounds.Width >= 24 && bounds.Height >= 24), $"{name} is {bounds.Size}.");
        }

        Assert.True(controls.Bounds.Height > 0);
    });

    [Fact]
    public Task ResizingTheTransport_KeepsAFocusedTempoBox_FocusedAndItsText() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await OpenSongAsync();
        app.Window.Width = 1920;
        app.Window.Height = 900;
        app.ViewModel.Workspace.Inspector.ShowCommand.Execute(null);
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.Settle();
        var overflow = app.Find<StackPanel>("TransportOverflow");
        var before = overflow.Children.Count;

        var tempo = app.Find<TextBox>("TempoBox");
        app.Click(tempo);
        Assert.True(tempo.IsFocused);
        tempo.SelectAll();
        app.Type("97");

        app.Window.Width = 1040;
        app.Settle();
        Assert.NotEqual(before, overflow.Children.Count);
        Assert.True(tempo.IsFocused, "a resize that moves other controls into More should not detach the Tempo box being typed in");
        Assert.Equal("97", tempo.Text);
    });

    [Fact]
    public Task TheComputerKeyboard_RemainsBoundWhenMovingIntoAndOutOfMore() => HeadlessApp.RunAsync(async () =>
    {
        var keyboard = new ComputerKeyboardViewModel(new ComputerKeyboardProvider(SystemMonotonicClock.Instance));
        await using var app = await OpenSongAsync(keyboard: keyboard);
        app.Window.Width = 1920;
        app.Window.Height = 900;
        app.ViewModel.Workspace.Inspector.ShowCommand.Execute(null);
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.Settle();

        var keysGroup = app.Find<StackPanel>("KeysGroup");
        var toggle = AppUnderTest.Within<Avalonia.Controls.Primitives.ToggleButton>(keysGroup, button => AutomationProperties.GetName(button) == "Computer keyboard");
        var readout = app.Find<Border>("KeysReadout");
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
            Assert.Contains(readout.GetVisualDescendants().OfType<TextBlock>(), text => text.Classes.Contains("keysValue") && text.Text == keyboard.OctaveText);
            Assert.Contains(readout.GetVisualDescendants().OfType<TextBlock>(), text => text.Classes.Contains("keysValue") && text.Text == keyboard.VelocityText);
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
        Assert.Contains(keysGroup, app.Find<StackPanel>("TransportOverflow").Children);
        var more = app.Find<Button>("TransportMore");
        Assert.True(more.IsEffectivelyVisible);
        app.Click(more);
        Assert.True(more.Flyout!.IsOpen);
        Assert.Same(keyboard, keysGroup.DataContext);

        app.Click(toggle);
        Assert.False(keyboard.IsEnabled);
        app.Click(toggle);
        Assert.True(keyboard.IsEnabled);
        app.Click(more);
        Assert.False(more.Flyout!.IsOpen);
        PressPhysical(Key.X, PhysicalKey.X);
        PressPhysical(Key.V, PhysicalKey.V);
        Assert.Equal(5, keyboard.Octave);
        Assert.Equal(120, keyboard.Velocity);
        app.Click(more);
        Assert.True(more.Flyout!.IsOpen);
        AssertReadout();

        app.Window.Width = 1920;
        app.Settle();
        await app.SettleTransitionsAsync();
        Assert.Contains(keysGroup, app.Find<StackPanel>("TransportControls").Children);
        Assert.Same(keyboard, keysGroup.DataContext);
        AssertReadout();
    });

    [Fact]
    public Task TheLoopFields_StayUsable_BetweenOpenPanes_At1440() => HeadlessApp.RunAsync(async () =>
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
        var start = app.Find<TextBox>("LoopStartBox");
        var length = app.Find<TextBox>("LoopLengthBox");
        Assert.True(start.IsEffectivelyVisible);
        Assert.True(length.IsEffectivelyVisible);

        // Typed into from the pointer, as a musician would, between the open panes.
        app.Click(start);
        Assert.True(start.IsFocused);
        start.Text = "5.1.000";
        app.Click(length);
        Assert.True(length.IsFocused);
        Assert.Equal(new TickRange(new Tick(4 * bar), new Tick(6 * bar)), app.Session.Project.Loop.Range);
        length.Text = "1.2.000";
        app.Click(start);
        Assert.Equal(bar * 3 / 2, app.Session.Project.Loop.Range!.Length.Value);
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

        // Playing: notes held on the track light every lamp they reach; the synth and the effect after it have levels.
        var levels = new Dictionary<Guid, Bluestone.Audio.MeterReading>
        {
            [view.Devices[1].Output.Key] = new(0.62f, 0.55f, 0.32f, 0.28f),
            [view.Devices[2].Output.Key] = new(0.93f, 0.88f, 0.5f, 0.46f),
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
