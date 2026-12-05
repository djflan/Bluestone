using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.VisualTree;
using Bluestone.Application.Editing;
using Bluestone.Application.Plugins;
using Bluestone.Application.Sessions;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Midi.Endpoints;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Signal;
using ToggleButton = Avalonia.Controls.Primitives.ToggleButton;

namespace Bluestone.Tests.Ui;

/// <summary>
/// The inspector's Devices, Racks, and Mixer sections in the real window on Avalonia's headless platform: the views
/// load, their compiled bindings work, and mouse clicks and slider moves reach the project through the view models.
/// </summary>
public sealed class InspectorTests
{
    private static ProjectSession OneTrack()
    {
        var session = new ProjectSession();
        session.Execute(ProjectCommands.AddTrack(Track.FromEvents(TrackId.New(), "Lead", [new NoteEvent(Tick.Zero, new TickSpan(240), MidiChannel.FromNumber(1), new NoteNumber(60), new Velocity(100))])));
        return session;
    }

    private static string? Header(Expander section) =>
        section.Header is TextBlock text ? text.Text
        : section.Header is Control content ? content.GetLogicalDescendants().OfType<TextBlock>().FirstOrDefault()?.Text
        : section.Header?.ToString();

    [Fact]
    public Task TheWindow_Loads_WithTheInspectorsSections_AndRendersAFrame() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync(OneTrack());
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();

        Assert.Equal("Racks", Header(app.Find<Expander>("RacksSection")));
        Assert.DoesNotContain(app.Window.GetLogicalDescendants().OfType<Expander>(), section => Header(section) == "Mixer");
        Assert.Contains(app.Window.GetLogicalDescendants().OfType<ToggleButton>(), button =>
            button.IsEffectivelyVisible && AutomationProperties.GetName(button) == "Mixer");
        Assert.True(File.Exists(app.SaveFrame("inspector")));
    });

    [Fact]
    public Task TheInspector_StaysOpen_WhenAWideWindowOpens() => HeadlessApp.RunAsync(async () =>
    {
        // The window's first layout pass sees no width yet; that must not count as a window too narrow for its side panes.
        await using var app = await AppUnderTest.OpenAsync(OneTrack());

        Assert.Equal(1440, app.Window.Bounds.Width);
        Assert.True(app.ViewModel.IsInspectorVisible, "The inspector should be open when a 1440-wide window opens.");
        Assert.True(app.Find<Control>("InspectorDock").IsEffectivelyVisible);
    });

    [Fact]
    public Task TheInspectorsExplanatoryLines_Show_AndFitTheSidePane() => HeadlessApp.RunAsync(async () =>
    {
        var notes = new[] { new NoteEvent(Tick.Zero, new TickSpan(240), MidiChannel.FromNumber(1), new NoteNumber(60), new Velocity(100)) };
        var hardware = Track.FromEvents(TrackId.New(), "Hardware Polysynth With A Long Name", notes);
        var audio = Track.Create("Lead Vocal Double", TrackRole.Audio);
        var effect = Track.Create("Plate Reverb", TrackRole.Effect);
        var session = new ProjectSession();
        session.Execute(new ProjectCommand("Set up tracks", project => project with
        {
            Sequence = new Sequence(project.Sequence.TempoMap, project.Sequence.MeterMap, [hardware, audio, effect], project.Sequence.Markers),
            Connections =
            [
                SignalConnection.Create(SignalKind.Audio, SignalNode.Track(audio.Id), SignalNode.Master),
                SignalConnection.Create(SignalKind.Audio, SignalNode.Track(effect.Id), SignalNode.Master),
                SignalConnection.Create(SignalKind.Audio, SignalNode.Track(audio.Id), SignalNode.Track(effect.Id)) with { AudioPurpose = AudioRoutePurpose.Send },
            ],
        }));
        await using var app = await AppUnderTest.OpenAsync(session);
        app.Window.Width = 1440;
        app.Window.Height = 900;
        app.ViewModel.Workspace.Inspector.ShowCommand.Execute(null);
        app.Settle();
        var inspector = app.Find<Control>("InspectorDock");
        Assert.InRange(inspector.Bounds.Width, 239.5, 240.5);

        // The sends summary under the track's sound.
        app.ViewModel.Select(app.ViewModel.Tracks[1]);
        app.Settle();
        AssertShownAndInside(text => text.Text?.Contains("send", StringComparison.Ordinal) == true && text.Text.StartsWith('+'));
        Assert.True(File.Exists(app.SaveFrame("inspector-240-sends")));

        // The voice hint of a hardware track, with External MIDI open.
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();
        var hardwareSection = app.Find<Expander>("HardwareSection");
        hardwareSection.IsExpanded = true;
        app.Settle();
        app.Choose(AppUnderTest.ComboNamed(hardwareSection, "MIDI output"), o => o is Bluestone.Presentation.OutputOption { Name: "Synth" });
        AssertShownAndInside(text => !string.IsNullOrEmpty(text.Text) && text.Text == app.ViewModel.Selection.VoiceHint);
        Assert.True(File.Exists(app.SaveFrame("inspector-240-voice-hint")));

        void AssertShownAndInside(Func<TextBlock, bool> match)
        {
            var text = inspector.GetVisualDescendants().OfType<TextBlock>().First(match);
            Assert.True(text.IsEffectivelyVisible, $"'{text.Text}' should show in the inspector");
            var at = new Rect(app.InWindow(text, new Point(0, 0)), text.Bounds.Size);
            var pane = new Rect(app.InWindow(inspector, new Point(0, 0)), inspector.Bounds.Size);
            Assert.True(at.Left >= pane.Left && at.Right <= pane.Right + 0.5, $"'{text.Text}' ({at}) should fit the inspector ({pane})");
            Assert.True(text.DesiredSize.Width - text.Margin.Left - text.Margin.Right <= text.Bounds.Width + 0.5, $"'{text.Text}' should not be clipped ({text.DesiredSize} in {text.Bounds.Size})");
        }
    });

    [Fact]
    public Task RecordingSection_MakesTheClickRoutingReadableAndAccessible() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync();
        var section = app.Find<Expander>("RecordingSection");
        section.IsExpanded = true;
        await app.SettleTransitionsAsync();
        var routing = AppUnderTest.Within<TextBlock>(section, text => text.Text == "Audio click routed through Master");
        var pane = routing.GetVisualAncestors().OfType<Border>().First(border => border.Classes.Contains("pane"));
        var foreground = Assert.IsAssignableFrom<ISolidColorBrush>(routing.Foreground).Color;
        var background = Assert.IsAssignableFrom<ISolidColorBrush>(pane.Background).Color;

        Assert.Equal(routing.Text, ControlAutomationPeer.CreatePeerForElement(routing).GetName());
        var contrast = (Luminance(foreground) + 0.05) / (Luminance(background) + 0.05);
        Assert.True(contrast >= 4.5, $"Routing text contrast is {contrast:0.00}:1.");
        app.SaveFrame("inspector-recording-audio-click");
    });

    private static double Luminance(Color color)
    {
        static double Linear(byte component)
        {
            var value = component / 255.0;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Linear(color.R)) + (0.7152 * Linear(color.G)) + (0.0722 * Linear(color.B));
    }

    [Fact]
    public Task NewRack_LocksTheDeviceViewToTheRack_AndBackToTheTrack_ByMouse() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync(OneTrack());
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        var racks = app.Find<Expander>("RacksSection");
        racks.IsExpanded = true;
        app.Settle();

        app.Click(AppUnderTest.Within<Button>(racks, b => Equals(b.Content, "New rack")));
        app.Settle();

        var view = app.Find<Control>("DockedDeviceView");
        var heading = AppUnderTest.Within<TextBlock>(view, t => t.Name == "HeadingText");
        Assert.Equal("Rack: Rack 1", heading.Text);
        var back = AppUnderTest.Within<Button>(view, b => b.Content is string text && text.Contains("Back to the selected track", StringComparison.Ordinal));
        Assert.True(back.IsEffectivelyVisible);
        Assert.Single(app.Session.Project.Chains, c => c.Owner.Kind == ChainOwnerKind.Rack);
        app.SaveFrame("rack-in-devices");

        app.Click(back);
        app.Settle();

        Assert.Equal("Lead", heading.Text);
        Assert.False(back.IsEffectivelyVisible);
    });

    [Fact]
    public Task APluginMidiEffect_ShapesThePlan_AndTheAppRecompilesWhenItsWorkerDiesAndIsRestarted() => HeadlessApp.RunAsync(async () =>
    {
        var transpose = new PluginIdentity("bluestone-reference", "bluestone.reference", "reference.transpose", "Reference Transpose", "Bluestone", PluginKind.MidiEffect, "1.0.0");
        var directory = Path.Combine(AppContext.BaseDirectory, "plugin-data", Guid.NewGuid().ToString("N"));
        await using var manager = new PluginHostManager(new PluginHostOptions { DataDirectory = directory, RequestTimeout = TimeSpan.FromSeconds(15) });
        var session = OneTrack();
        PluginDeviceHost? bridge = null;
        await using var app = await AppUnderTest.OpenAsync(session, s => bridge = new PluginDeviceHost(manager, s, [transpose]));
        var lead = session.Project.Sequence.Tracks[0];
        var device = DeviceInstance.Create(PluginDeviceHost.DefinitionOf(transpose).ToReference()).WithParameter(new ParameterId(0), ControlValue.FromFraction((7 + 24) / 48.0));
        var synth = ExternalInstrument.Create("Synth", new EndpointReference(LoopbackMidiProvider.ProviderId, app.Port.OutputId.Value, "Synth"));
        session.Execute(new ProjectCommand("Route through the plugin", p => (p with
        {
            Instruments = [synth],
            Connections = [SignalConnection.Create(SignalKind.Events, SignalNode.Track(lead.Id), SignalNode.ExternalPart(synth.Id, synth.Ports[0].Id))],
        }).WithChain(DeviceChain.Create(ChainOwner.ForTrack(lead.Id)) with { Devices = [device] })));

        int? Played() => app.Playback.Routing?.Graph.ExternalParts.SingleOrDefault()?.Events.Select(e => e.Event).OfType<NoteEvent>().SingleOrDefault()?.Note.Value;
        await AppUnderTest.WaitUntilAsync(() => Played() == 67, "the plan to hold the transposed note");

        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();
        var strip = app.ViewModel.DeviceView!.Devices.Single();
        await AppUnderTest.WaitUntilAsync(() => strip.Status == "Running", "the plugin to run");
        using (var worker = System.Diagnostics.Process.GetProcessById(bridge!.InstanceOf(device.Id)!.WorkerProcessId!.Value))
        {
            worker.Kill();
        }

        // A failed event source goes silent rather than passing its input on (ADR 0056).
        await AppUnderTest.WaitUntilAsync(() => Played() is null, "the plan to go silent while the effect is down");
        Assert.Contains(app.Playback.Routing!.Graph.Diagnostics, d => d.Device == device.Id && d.Code == SignalDiagnosticCode.NotProcessedHere);
        Assert.Equal("Crashed", strip.Status);

        await strip.RestartCommand.ExecuteAsync(null);
        await AppUnderTest.WaitUntilAsync(() => Played() == 67, "the plan to hold the transposed note again");
    });
}
