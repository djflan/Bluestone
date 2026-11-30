using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Bluestone.Application.Audio;
using Bluestone.Application.Editing;
using Bluestone.Application.Sessions;
using Bluestone.Audio;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Presentation;
using Bluestone.Signal;
using Track = Bluestone.Domain.Sequencing.Track;

namespace Bluestone.Tests.Ui;

/// <summary>
/// The Connections section (the routing inspector) in the real window: connections are added and removed with the
/// mouse, both ends show them, and a connection that would feed back is refused with a message (decision 22 in docs/engineering-handoff.md).
/// </summary>
public sealed class ConnectionsTests
{
    private static void Expand(AppUnderTest app, Expander section)
    {
        if (!section.IsExpanded)
        {
            app.Click(section.GetVisualDescendants().OfType<ToggleButton>().First());
        }

        Assert.True(section.IsExpanded);
    }

    private static List<string?> Rows(Expander section) =>
        [.. section.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Text?.StartsWith("Events ", StringComparison.Ordinal) == true).Select(t => t.Text)];

    [Fact]
    public Task AConnection_MadeWithTheMouse_IsInTheProject_ShowsAtBothEnds_AndIsRemovedWithItsButton() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync(TrackInspectorTests.Tracks("Lead", "Bass"));
        var (lead, bass) = (app.Session.Project.Sequence.Tracks[0].Id, app.Session.Project.Sequence.Tracks[1].Id);
        TrackInspectorTests.SelectTrack(app, 0);
        var section = app.Find<Expander>("ConnectionsSection");
        Expand(app, section);

        app.Choose(AppUnderTest.ComboNamed(section, "Connection destination"), d => d is DestinationOption { Name: "Track: Bass" });
        app.Choose(AppUnderTest.ComboNamed(section, "Connection channel"), c => c is ChannelOption { Channel.Number: 2 });
        app.Click(AppUnderTest.Within<Button>(section, b => Equals(b.Content, "Connect")));

        var connection = Assert.Single(app.Session.Project.Connections);
        Assert.Equal(SignalKind.Events, connection.Kind);
        Assert.Equal(SignalNode.Track(lead), connection.Source);
        Assert.Equal(SignalNode.Track(bass), connection.Destination);
        Assert.Equal(MidiChannel.FromNumber(2), connection.Mapping.Force);
        Assert.Equal(["Events → track \"Bass\""], Rows(section));
        app.SaveFrame("connections");

        TrackInspectorTests.SelectTrack(app, 1);

        Assert.Equal(["Events ← track \"Lead\""], Rows(section));

        app.Click(AppUnderTest.Within<Button>(section, b => AutomationProperties.GetName(b) == "Disconnect"));

        Assert.Empty(app.Session.Project.Connections);
        Assert.Empty(Rows(section));

        app.Click(AppUnderTest.Within<Button>(app.Window, b => AutomationProperties.GetName(b) == "Undo"));

        Assert.Single(app.Session.Project.Connections);
        Assert.Equal(["Events ← track \"Lead\""], Rows(section));
    });

    [Fact]
    public Task AConnectionThatWouldFeedBack_IsRefused_AndTheMessageSaysWhy() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync(TrackInspectorTests.Tracks("Lead", "Bass"));
        TrackInspectorTests.SelectTrack(app, 0);
        var section = app.Find<Expander>("ConnectionsSection");
        Expand(app, section);
        app.Choose(AppUnderTest.ComboNamed(section, "Connection destination"), d => d is DestinationOption { Name: "Track: Bass" });
        app.Click(AppUnderTest.Within<Button>(section, b => Equals(b.Content, "Connect")));
        TrackInspectorTests.SelectTrack(app, 1);

        app.Choose(AppUnderTest.ComboNamed(section, "Connection destination"), d => d is DestinationOption { Name: "Track: Lead" });
        app.Click(AppUnderTest.Within<Button>(section, b => Equals(b.Content, "Connect")));

        Assert.Single(app.Session.Project.Connections);
        var message = app.ViewModel.Messages[^1];
        Assert.Equal(MessageSeverity.Warning, message.Severity);
        Assert.Contains("feedback", message.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(message.Text, app.Find<TextBlock>("LastMessage").Text);
        Assert.Equal("Track: Lead", app.ViewModel.Connections.Destination?.Name);
        app.SaveFrame("connection-refused");
    });

    [Fact]
    public Task ConnectingToAnAudioSourceInput_CreatesAnInternalAudioRoute() => HeadlessApp.RunAsync(async () =>
    {
        var definitions = DeviceCatalog.BuiltIn.Lookup;
        var session = new ProjectSession();
        var source = Track.Create("Source", TrackRole.Audio);
        var receiver = Track.Create("Receiver", TrackRole.Audio);
        session.Execute(TrackSetup.NewTrack(source, definitions));
        session.Execute(TrackSetup.NewTrack(receiver, definitions));
        var audioReceiver = DeviceInstance.Create(BuiltInDevices.AudioSource.ToReference());
        session.Execute(DeviceCommands.InsertDevice(receiver.Id, audioReceiver, BuiltInDevices.Find));

        await using var app = await AppUnderTest.OpenAsync(session);
        TrackInspectorTests.SelectTrack(app, 0);
        var section = app.Find<Expander>("ConnectionsSection");
        Expand(app, section);
        var input = SignalNode.DeviceInput(audioReceiver.Id, DeviceInputPort.Receive);

        app.Choose(AppUnderTest.ComboNamed(section, "Connection destination"), destination =>
            destination is DestinationOption { Node: var node } && node == input);
        app.Click(AppUnderTest.Within<Button>(section, button => Equals(button.Content, "Connect")));

        var connection = Assert.Single(app.Session.Project.Connections, candidate =>
            candidate.Source == SignalNode.Track(source.Id) && candidate.Destination == input);
        Assert.Equal(SignalKind.Audio, connection.Kind);
        Assert.Equal(AudioRoutePurpose.Internal, connection.AudioPurpose);
    });

    private static ProjectSession AudioTracks()
    {
        var definitions = DeviceCatalog.BuiltIn.Lookup;
        var session = new ProjectSession();
        session.Execute(TrackSetup.NewTrack(Track.Create("Lead", TrackRole.Audio), definitions));
        session.Execute(TrackSetup.NewTrack(Track.Create("Vox", TrackRole.Audio), definitions));
        // A note-only track with no audio strip (no instrument of its own).
        session.Execute(new ProjectCommand("Keys", p => p with { Sequence = p.Sequence.WithTrack(Track.Create("Keys", TrackRole.Instrument)) }));
        return session;
    }

    [Fact]
    public Task ATracksAudioInput_CanListenToAnotherTrack_AsAnInternalRouteThePlaybackGraphIncludes() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync(AudioTracks());
        var (lead, vox) = (app.Session.Project.Sequence.Tracks[0].Id, app.Session.Project.Sequence.Tracks[1].Id);
        TrackInspectorTests.SelectTrack(app, 0);
        var section = app.Find<Expander>("ConnectionsSection");
        Expand(app, section);

        // Only other tracks with an audio strip take audio in; the selected track and a note-only track do not.
        var audioInputs = app.ViewModel.Connections.Destinations.Where(d => d.Kind == SignalKind.Audio && d.Node.Kind == SignalNodeKind.Track).Select(d => d.Name);
        Assert.Equal(["Track: Vox · audio input"], audioInputs);
        Assert.Contains(app.ViewModel.Connections.Destinations, d => d is { Name: "Track: Vox", Kind: SignalKind.Events });

        // What an audio input receives from a track is the end of its chain, before its fader, and the source says so.
        Assert.Equal("Lead output (pre-fader into audio inputs)", app.ViewModel.Connections.Source?.Name);

        app.Choose(AppUnderTest.ComboNamed(section, "Connection destination"), d => d is DestinationOption { Name: "Track: Vox · audio input" });
        app.Click(AppUnderTest.Within<Button>(section, b => Equals(b.Content, "Connect")));

        var project = app.Session.Project;
        var connection = Assert.Single(project.Connections, c => c.Source == SignalNode.Track(lead) && c.Destination == SignalNode.Track(vox));
        Assert.Equal(SignalKind.Audio, connection.Kind);
        Assert.Equal(AudioRoutePurpose.Internal, connection.AudioPurpose);
        Assert.DoesNotContain(SignalRoutingValidator.Validate(project, DeviceCatalog.BuiltIn.Lookup), i => i.Severity == RoutingSeverity.Error);
        Assert.Contains(app.ViewModel.Connections.Outgoing, r => r.Text == "Audio (pre-fader) → track \"Vox\" input");

        // The playback graph feeds Lead's audio into Vox's input, ahead of Vox's devices and strip.
        using var graphs = new ProjectAudioGraph(48_000, 256, _ => null);
        var description = graphs.Describe(project, SignalGraph.Evaluate(project, DeviceCatalog.BuiltIn), DeviceCatalog.BuiltIn, Path.GetTempPath()).Description;
        var nodes = description.Nodes.ToList();
        var leadInput = nodes.FindIndex(n => n is { Kind: DescribedNodeKind.Gain, Name: "Lead" });
        var voxInput = nodes.FindIndex(n => n is { Kind: DescribedNodeKind.Gain, Name: "Vox" });
        Assert.Contains(description.Steps, s => s.Kind == DescribedStepKind.Connect && s.A == leadInput && s.B == voxInput);

        TrackInspectorTests.SelectTrack(app, 1);

        Assert.Contains(app.ViewModel.Connections.Incoming, r => r.Text == "Audio ← track \"Lead\" (pre-fader)");
    });

    [Fact]
    public Task AnAudioInputLoopBetweenTwoTracks_IsRefused_AndTheMessageSaysWhy() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync(AudioTracks());
        TrackInspectorTests.SelectTrack(app, 0);
        var section = app.Find<Expander>("ConnectionsSection");
        Expand(app, section);
        app.Choose(AppUnderTest.ComboNamed(section, "Connection destination"), d => d is DestinationOption { Name: "Track: Vox · audio input" });
        app.Click(AppUnderTest.Within<Button>(section, b => Equals(b.Content, "Connect")));
        var before = app.Session.Project.Connections;
        TrackInspectorTests.SelectTrack(app, 1);

        app.Choose(AppUnderTest.ComboNamed(section, "Connection destination"), d => d is DestinationOption { Name: "Track: Lead · audio input" });
        app.Click(AppUnderTest.Within<Button>(section, b => Equals(b.Content, "Connect")));

        Assert.Equal(before, app.Session.Project.Connections);
        var message = app.ViewModel.Messages[^1];
        Assert.Equal(MessageSeverity.Warning, message.Severity);
        Assert.Contains("feedback", message.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Track: Lead · audio input", app.ViewModel.Connections.Destination?.Name);
    });

    [Fact]
    public Task AnEventsOnlySource_IsNotOfferedAudioInputs() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync(AudioTracks());
        TrackInspectorTests.SelectTrack(app, 2);
        var section = app.Find<Expander>("ConnectionsSection");
        Expand(app, section);
        var connections = app.ViewModel.Connections;

        // Keys carries only events: it can send them to the other tracks, but no track's audio input is offered.
        Assert.Equal("Keys output", connections.Source?.Name);
        Assert.Contains(connections.Destinations, d => d is { Name: "Track: Vox", Kind: SignalKind.Events });
        Assert.DoesNotContain(connections.Destinations, d => d.Name.EndsWith("· audio input", StringComparison.Ordinal));
        Assert.DoesNotContain(connections.Destinations, d => d.Node == SignalNode.Master);

        // An audio track's output is offered them.
        TrackInspectorTests.SelectTrack(app, 0);
        Assert.Contains(connections.Destinations, d => d.Name == "Track: Vox · audio input");
        Assert.Contains(connections.Destinations, d => d.Node == SignalNode.Master);
    });
}
