using Bluestone.Application.Engine;
using Bluestone.Application.Live;
using Bluestone.Application.Status;
using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Engine;
using Bluestone.Engine.Protocol;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Midi.Wire;
using Bluestone.Playback;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Signal;
using Bluestone.Signal.Live;
using Bluestone.Tests.Unit.Playback;
using Bluestone.Tests.Unit.Plugins;
using PluginTransport = Bluestone.Plugins.Protocol.Exchange.TransportState;

namespace Bluestone.Tests.Unit.Engine;

public sealed class EngineRouteSourceBindingTests
{
    [Fact]
    public void PublishingGraphRoutes_KeepsNewAudioPluginsAttachedAndReleasesRemovedPlugins()
    {
        const int frames = 64;
        const int rate = 48_000;
        using var directory = new TestDirectory();
        var shape = new ExchangeOptions(frames, 0, 2);
        var exchangePath = directory.File("plugin");
        using var worker = WorkerBlockExchange.Create(exchangePath, shape, 1);
        using var plugins = new PluginRegistry(restarted: false);
        using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: plugins);
        using var audio = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: false, test: true, startThread: false, plugins: plugins)
        {
            CheckGraphRoutes = midi.CheckGraphRoutes,
            PublishGraph = midi.PublishGraph,
        };
        audio.Apply(new SetAudio(1, true, null, rate, frames, 0, frames, false));
        audio.RunPending();

        var instrument = Guid.NewGuid();
        var node = new DescribedNode(DescribedNodeKind.Plugin, instrument, "Instrument")
        {
            Link = new DescribedPluginLink(shape, 1, TimeSpan.Zero, false, 0, new PluginDataPlane(exchangePath, 1, shape)),
        };
        var description = AudioGraphDescription.Empty with
        {
            Nodes = [node],
            Steps = [new DescribedStep(DescribedStepKind.AddNode, 0), new DescribedStep(DescribedStepKind.ConnectToMaster, 0)],
            Retained = [instrument],
        };
        var route = new SetRoute(1, Guid.NewGuid(), -1, 960, [], instrument) { GraphId = 1 };
        AttachedPluginInstance? instance = null;
        audio.PublishGraph = (id, realize, specs, publish, problems) => midi.PublishGraph(id, () =>
        {
            var instruments = realize();
            if (instruments.TryGetValue(instrument, out var entry))
            {
                instance = Assert.IsType<AttachedPluginInstance>(entry.Node.Processor);
                Assert.True(instance.IsAttached);
            }

            return instruments;
        }, specs, publish, problems);

        Submit(1, description, route);
        Assert.NotNull(instance);
        Assert.True(instance.IsAttached);
        Assert.True(midi.PostLive(route.Track, 0x90, 69, 127, TimeSpan.Zero));

        Submit(2, AudioGraphDescription.Empty);
        Assert.False(instance.IsAttached);
        Assert.False(midi.PostLive(route.Track, 0x90, 69, 127, TimeSpan.Zero));

        void Submit(long id, AudioGraphDescription graph, params SetRoute[] routes)
        {
            var graphPath = directory.File($"graph-{id}");
            var routesPath = directory.File($"routes-{id}");
            File.WriteAllBytes(graphPath, AudioGraphImage.ToArray(graph));
            using (var stream = File.Create(routesPath))
            {
                GraphRouteImage.Write(stream, routes);
            }

            audio.Apply(new LoadAudioGraph(id, graphPath, rate, frames) { RoutesPath = routesPath });
            audio.RunPending();
            var messages = new List<EngineMessage>();
            audio.Report(messages.Add);
            var loaded = Assert.Single(messages.OfType<AudioGraphLoaded>());
            Assert.True(loaded.Applied, string.Join("; ", loaded.Problems));
            Assert.Empty(loaded.Problems);
        }
    }

    [Fact]
    public void FailedGraphPublication_ReleasesCandidatePlugins()
    {
        const int frames = 64;
        const int rate = 48_000;
        using var directory = new TestDirectory();
        var shape = new ExchangeOptions(frames, 0, 2);
        var exchangePath = directory.File("plugin");
        using var worker = WorkerBlockExchange.Create(exchangePath, shape, 1);
        using var plugins = new PluginRegistry(restarted: false);
        var activeInstrument = Guid.NewGuid();
        var activeLink = new DescribedPluginLink(shape, 1, TimeSpan.Zero, false, 0, new PluginDataPlane(exchangePath, 1, shape));
        var activeInstance = plugins.Attach(activeInstrument, "Active instrument", activeLink, []);
        plugins.Use(graph: true, [activeInstrument]);
        plugins.Use(graph: false, [activeInstrument]);
        using var midi = new MidiEngine(restarted: false, startThreads: false, plugins: plugins);
        using var audio = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: false, test: true, startThread: false, plugins: plugins)
        {
            CheckGraphRoutes = midi.CheckGraphRoutes,
        };
        audio.Apply(new SetAudio(1, true, null, rate, frames, 0, frames, false));
        audio.RunPending();

        var instrument = Guid.NewGuid();
        var node = new DescribedNode(DescribedNodeKind.Plugin, instrument, "Instrument")
        {
            Link = new DescribedPluginLink(shape, 1, TimeSpan.Zero, false, 0, new PluginDataPlane(exchangePath, 1, shape)),
        };
        var description = AudioGraphDescription.Empty with
        {
            Nodes = [node],
            Steps = [new DescribedStep(DescribedStepKind.AddNode, 0), new DescribedStep(DescribedStepKind.ConnectToMaster, 0)],
            Retained = [instrument],
        };
        AttachedPluginInstance? instance = null;
        audio.PublishGraph = (_, realize, _, _, _) =>
        {
            var instruments = realize();
            instance = Assert.IsType<AttachedPluginInstance>(instruments[instrument].Node.Processor);
            Assert.True(instance.IsAttached);
            return false;
        };

        var graphPath = directory.File("graph");
        File.WriteAllBytes(graphPath, AudioGraphImage.ToArray(description));
        audio.Apply(new LoadAudioGraph(1, graphPath, rate, frames));
        audio.RunPending();

        Assert.NotNull(instance);
        Assert.False(instance.IsAttached);
        Assert.True(activeInstance.IsAttached);
    }

    [Fact]
    public void RoutePluginCandidatesSurviveGraphSweepsUntilOwnershipCommits()
    {
        const int frames = 64;
        using var directory = new TestDirectory();
        var shape = new ExchangeOptions(frames, 0, 2);
        var exchangePath = directory.File("plugin");
        using var worker = WorkerBlockExchange.Create(exchangePath, shape, 1);
        using var plugins = new PluginRegistry(restarted: false);
        var routePlugin = Guid.NewGuid();
        plugins.RetainRouteCandidates([routePlugin]);
        var link = new DescribedPluginLink(shape, 1, TimeSpan.Zero, false, 0, new PluginDataPlane(exchangePath, 1, shape));
        var instance = plugins.Attach(routePlugin, "Route effect", link, []);

        var graphPlugin = Guid.NewGuid();
        plugins.RetainGraphCandidates([graphPlugin]);
        plugins.Use(graph: true, [graphPlugin]);
        plugins.ReleaseGraphCandidates();
        Assert.True(instance.IsAttached);

        plugins.Use(graph: false, [routePlugin]);
        Assert.True(instance.IsAttached);
        plugins.Use(graph: false, []);
        Assert.False(instance.IsAttached);
    }

    [Fact]
    public void TestRender_ReportsAnUnroutableNoteInsteadOfReturningSilentSamples()
    {
        const int frames = 64;
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        using var audio = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: false, test: true, startThread: false)
        {
            PostLive = midi.PostLive,
            CanPostLive = midi.CanPostLive,
        };
        audio.Apply(new SetAudio(1, true, null, 48_000, frames, 0, frames, false));
        audio.RunPending();
        var track = Guid.NewGuid();
        var path = Path.GetTempFileName();
        try
        {
            audio.Apply(new TestRender(1, path, 2 * frames, frames, [new TestNote(track, frames, 0, 0x90, 69, 127)]));
            audio.RunPending();
            var messages = new List<EngineMessage>();
            audio.Report(messages.Add);
            var result = Assert.Single(messages.OfType<TestRendered>());
            Assert.Contains(track.ToString(), result.Problem, StringComparison.Ordinal);
            Assert.Equal(0L, new FileInfo(path).Length);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TestRender_RejectsAllInputsBeforePostingAnyNote()
    {
        const int frames = 64;
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        var routableTrack = Guid.NewGuid();
        var unroutableTrack = Guid.NewGuid();
        var postedTracks = new List<Guid>();
        using var audio = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: false, test: true, startThread: false)
        {
            CanPostLive = (track, _, _, _) => track == routableTrack,
            PostLive = (track, _, _, _, _) =>
            {
                postedTracks.Add(track);
                return true;
            },
        };
        audio.Apply(new SetAudio(1, true, null, 48_000, frames, 0, frames, false));
        audio.RunPending();
        var path = Path.GetTempFileName();
        try
        {
            audio.Apply(new TestRender(1, path, 2 * frames, frames / 2,
            [
                new TestNote(routableTrack, 0, 0, 0x90, 69, 127),
                new TestNote(unroutableTrack, frames / 2, 0, 0x90, 69, 127),
            ]));
            audio.RunPending();
            var messages = new List<EngineMessage>();
            audio.Report(messages.Add);
            var rejected = Assert.Single(messages.OfType<TestRendered>());
            Assert.Contains(unroutableTrack.ToString(), rejected.Problem, StringComparison.Ordinal);
            Assert.Empty(postedTracks);

            audio.Apply(new TestRender(2, path, frames, frames, [new TestNote(routableTrack, 0, 0, 0x90, 69, 127)]));
            audio.RunPending();
            messages.Clear();
            audio.Report(messages.Add);
            Assert.Null(Assert.Single(messages.OfType<TestRendered>()).Problem);
            Assert.Equal([routableTrack], postedTracks);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ClosingAnOutputDoesNotWaitForGraphRealization()
    {
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        Assert.Empty(midi.Apply(new OpenOutput(1, "loopback", "out", "Forwarded", Forwarded: true, Scheduled: false)));
        var route = new SetRoute(1, Guid.NewGuid(), 1, 960, []) { GraphId = 1 };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(5);
        var ct = TestContext.Current.CancellationToken;
        var problems = new List<EngineProblem>();
        var publishing = Task.Run(() => midi.PublishGraph(1, () =>
        {
            entered.SetResult();
            Assert.True(resume.Wait(timeout + timeout));
            return new Dictionary<Guid, (PluginNode, int)>();
        }, [route], () => { }, problems));

        try
        {
            await entered.Task.WaitAsync(timeout, ct);
            Assert.Empty(await Task.Run(() => midi.Apply(new CloseOutput(1)), ct).WaitAsync(timeout, ct));
            Assert.False(midi.CheckGraphRoutes([route], []));
            Assert.Empty(await Task.Run(() => midi.Apply(new OpenOutput(1, "loopback", "replacement", "Forwarded", Forwarded: true, Scheduled: false)), ct).WaitAsync(timeout, ct));
        }
        finally
        {
            resume.Set();
            Assert.True(await publishing.WaitAsync(timeout, ct));
        }

        Assert.Empty(problems);
        Assert.True(midi.PostLive(route.Track, 0x90, 60, 100, TimeSpan.Zero));
        midi.Playback.Pump();
        var batch = Assert.IsType<MidiBatch>(midi.Outbound.Drain());
        var output = Assert.Single(batch.Events);
        Assert.Equal(MidiEventKind.Output, output.Kind);
        Assert.Equal(1, output.Handle);
        Assert.Equal(new byte[] { 0x90, 60, 100 }, output.Bytes.ToArray());

        Assert.Empty(midi.Apply(new CloseOutput(1)));
        Assert.False(midi.PostLive(route.Track, 0x90, 61, 100, TimeSpan.Zero));
        Assert.Empty(midi.Apply(new OpenOutput(1, "loopback", "reopened", "Forwarded", Forwarded: true, Scheduled: false)));
        Assert.True(midi.PublishGraph(1, () => new Dictionary<Guid, (PluginNode, int)>(), [route], () => { }, problems));
        Assert.Empty(problems);
        Assert.True(midi.PostLive(route.Track, 0x90, 61, 100, TimeSpan.Zero));
        midi.Playback.Pump();
        var reopenedBatch = Assert.IsType<MidiBatch>(midi.Outbound.Drain());
        var reopenedOutput = Assert.Single(reopenedBatch.Events);
        Assert.Equal(MidiEventKind.Output, reopenedOutput.Kind);
        Assert.Equal(1, reopenedOutput.Handle);
        Assert.Equal(new byte[] { 0x90, 61, 100 }, reopenedOutput.Bytes.ToArray());
    }

    [Fact]
    public async Task ClosingAnOutputDuringGraphRealizationPublishesAudioWithoutAStaleRoute()
    {
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        Assert.Empty(midi.Apply(new OpenOutput(1, "loopback", "out", "Forwarded", Forwarded: true, Scheduled: false)));
        var route = new SetRoute(1, Guid.NewGuid(), 1, 960, []) { GraphId = 1 };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(5);
        var ct = TestContext.Current.CancellationToken;
        var problems = new List<EngineProblem>();
        var published = false;
        var publishing = Task.Run(() => midi.PublishGraph(1, () =>
        {
            entered.SetResult();
            Assert.True(resume.Wait(timeout + timeout));
            return new Dictionary<Guid, (PluginNode, int)>();
        }, [route], () => published = true, problems));

        try
        {
            await entered.Task.WaitAsync(timeout, ct);
            Assert.Empty(await Task.Run(() => midi.Apply(new CloseOutput(1)), ct).WaitAsync(timeout, ct));
        }
        finally
        {
            resume.Set();
        }

        Assert.True(await publishing.WaitAsync(timeout, ct));
        Assert.True(published);
        Assert.NotEmpty(problems);
        Assert.False(midi.PostLive(route.Track, 0x90, 60, 100, TimeSpan.Zero));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task APluginFreeTrack_IsReadyWithoutAnAdHocRouteCommand(bool nativeInput, bool firstGraph)
    {
        const int frames = 64;
        await using var supervisor = new EngineSupervisor(new EngineSupervisorOptions(), new ActivityLog());
        using var playback = new EnginePlayback(supervisor, new EnginePlaybackOptions());
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        using var live = new LiveInput(playback, new VirtualClock(TimeSpan.Zero), playback);
        var link = new RecordingLink();
        ((IEngineClient)playback).Connected(link, restarted: false);
        live.CoordinateJunctionUpdatesWithGraph();
        var definition = new DeviceDefinition
        {
            Id = new DeviceDefinitionId("plugin:test.synth"),
            Name = "Synth",
            Origin = DeviceOrigin.Plugin,
            Consumes = SignalKinds.Events,
            Produces = SignalKinds.Audio,
            Handles = EventClass.Notes,
        };
        var track = Track.Create("Not monitored");
        var synth = DeviceInstance.Create(definition.ToReference());
        var hardware = ExternalInstrument.Create("Hardware", new EndpointReference("test", "hw", "Hardware"));
        var hardwareEndpoint = new EndpointDescriptor(new EndpointId("test", "hw"), "Hardware", EndpointDirection.Output, EndpointTransport.Virtual, default);
        var chain = DeviceChain.Create(ChainOwner.ForTrack(track.Id)) with { Devices = [synth] };
        var project = Project.CreateNew();
        project = (project with
        {
            Sequence = project.Sequence.WithTrack(track),
            Instruments = [hardware],
            Connections = [SignalConnection.Create(SignalKind.Events, SignalNode.ChainInput(chain.Id), SignalNode.ExternalPart(hardware.Id))],
        }).WithChain(chain);
        live.Update(project, DeviceCatalog.BuiltIn.With(definition), (_, _) => hardwareEndpoint, new Dictionary<EndpointId, IMidiOutput>());
        var target = new PluginNode(new TestProcessor(), "Instrument", frames);
        var instruments = new Dictionary<Guid, (PluginNode, int)> { [synth.Id.Value] = (target, 0) };

        if (!firstGraph)
        {
            var accepted = live.CaptureJunctions(retainOutputs: true);
            live.ApplyJunctions(accepted, remoteGraphId: 1);
            live.FinishGraphSubmission(accepted.Version);
        }

        Assert.Null(live.RunnerOf(track.Id));
        var snapshot = live.CaptureJunctions(retainOutputs: true);
        using var image = new MemoryStream();
        playback.WriteGraphRoutes(image, snapshot, graphId: 2);
        image.Position = 0;
        var routes = GraphRouteImage.Read(image);
        Assert.Equal(track.Id.Value, Assert.Single(routes).Track);
        Assert.True(midi.PublishGraph(2, () => instruments, routes, () => { }, []));
        if (nativeInput)
        {
            live.Monitored = track.Id;
            Assert.Empty(midi.Apply(new SetThru(track.Id.Value)));
            midi.Receive(midi.AddTestInput(1, "test", "Input"), [0x90, 60, 100], TimeSpan.Zero);
        }
        else
        {
            var channel = MidiChannel.FromIndex(0);
            Assert.True(live.Post(track.Id, ChannelMessage.NoteOn(channel, new NoteNumber(60), new Velocity(100)), TimeSpan.Zero));
            if (firstGraph)
            {
                Assert.DoesNotContain(link.Sent, spec => spec is RouteInput);
                live.ApplyJunctions(snapshot, remoteGraphId: 2);
                live.FinishGraphSubmission(snapshot.Version);
            }

            Assert.Empty(midi.Apply(Assert.IsType<RouteInput>(link.Sent[^1])));
        }

        Assert.DoesNotContain(link.Sent, spec => spec is SetRoute);
        var events = new PluginEvent[frames];
        var count = target.LiveSource!.Render(new AudioRenderContext(frames, 48_000, false, 0, false) { RouteVersion = 2 }, events);
        Assert.Equal(PluginEvent.NoteOn(0, 0, 60, 100), Assert.Single(events.Take(count)));
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, false, true)]
    public async Task FirstAudition_WaitsForItsLateGraphRouteAndRespectsReleaseAndPanic(
        bool applied, bool releasedBeforeAcknowledgement, bool newerPendingGraph, bool panic)
    {
        const int frames = 64;
        await using var supervisor = new EngineSupervisor(new EngineSupervisorOptions(), new ActivityLog());
        using var playback = new EnginePlayback(supervisor, new EnginePlaybackOptions());
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        using var live = new LiveInput(playback, new VirtualClock(TimeSpan.Zero), playback);
        var link = new RecordingLink();
        ((IEngineClient)playback).Connected(link, restarted: false);
        live.CoordinateJunctionUpdatesWithGraph();
        var definition = new DeviceDefinition
        {
            Id = new DeviceDefinitionId("plugin:test.synth"),
            Name = "Synth",
            Origin = DeviceOrigin.Plugin,
            Consumes = SignalKinds.Events,
            Produces = SignalKinds.Audio,
            Handles = EventClass.Notes,
        };
        var track = Track.Create("Not monitored");
        var synth = DeviceInstance.Create(definition.ToReference());
        var effect = definition with
        {
            Id = new DeviceDefinitionId("plugin:test.effect"),
            Name = "MIDI effect",
            Produces = SignalKinds.Events,
        };
        var rack = DeviceChain.Create(ChainOwner.Rack, "Lazy plugin route") with
        {
            Devices = [DeviceInstance.Create(effect.ToReference()), DeviceInstance.Create(definition.ToReference())],
        };
        var project = Project.CreateNew();
        var chain = DeviceChain.Create(ChainOwner.ForTrack(track.Id)) with { Devices = [synth] };
        project = (project with
        {
            Sequence = project.Sequence.WithTrack(track),
            Connections = [SignalConnection.Create(SignalKind.Events, SignalNode.ChainInput(chain.Id), SignalNode.Rack(rack.Id))],
        }).WithChain(chain).WithChain(rack);
        live.Update(project, DeviceCatalog.BuiltIn.With(definition).With(effect), (_, _) => null, new Dictionary<EndpointId, IMidiOutput>());
        var target = new PluginNode(new TestProcessor(), "Instrument", frames);
        var instruments = new Dictionary<Guid, (PluginNode, int)> { [synth.Id.Value] = (target, 0) };
        var problems = new List<EngineProblem>();
        var a = live.CaptureJunctions();
        Assert.True(midi.PublishGraph(1, () => instruments, [], () => { }, problems));
        live.ApplyJunctions(a, remoteGraphId: 1);

        var b = live.CaptureJunctions(retainOutputs: true);
        Assert.Empty(b.Routes);
        var c = newerPendingGraph ? live.CaptureJunctions(retainOutputs: true) : null;
        var runningGraph = applied ? 2 : 1;
        if (applied)
        {
            Assert.True(midi.PublishGraph(2, () => instruments, [], () => { }, problems));
            if (c is not null)
            {
                Assert.True(midi.PublishGraph(3, () => instruments, [], () => { }, problems));
                runningGraph = 3;
            }
        }

        var channel = MidiChannel.FromIndex(0);
        var note = new NoteNumber(60);
        var on = ChannelMessage.NoteOn(channel, note, new Velocity(100));
        var off = ChannelMessage.NoteOff(channel, note, Velocity.DefaultRelease);
        Assert.True(live.Post(track.Id, on, TimeSpan.Zero));
        if (releasedBeforeAcknowledgement)
        {
            Assert.True(live.Post(track.Id, off, TimeSpan.Zero));
        }

        if (panic)
        {
            live.ReleaseAll();
        }

        Assert.DoesNotContain(link.Sent, message => message is SetRoute or RouteInput);
        if (applied)
        {
            live.ApplyJunctions(b, remoteGraphId: 2);
        }

        live.FinishGraphSubmission(b.Version);
        if (c is not null)
        {
            // B's acknowledgement arrived, but C can also have started running without this track.
            Assert.DoesNotContain(link.Sent, message => message is SetRoute or RouteInput);
            live.ApplyJunctions(c, remoteGraphId: 3);
            live.FinishGraphSubmission(c.Version);
        }

        var commands = link.Sent.Where(message => message is SetRoute or RouteInput).ToArray();
        Assert.Equal(runningGraph, Assert.IsType<SetRoute>(commands[0]).GraphId);
        foreach (var command in commands)
        {
            Assert.Empty(midi.Apply(command));
        }

        var context = new AudioRenderContext(frames, 48_000, false, 0, false) { RouteVersion = runningGraph };
        var events = new PluginEvent[frames];
        var count = target.LiveSource!.Render(context, events);
        if (panic || releasedBeforeAcknowledgement)
        {
            Assert.Equal(0, count);
            Assert.DoesNotContain(commands, message => message is RouteInput);
            return;
        }

        Assert.Single(events.Take(count), e => e.Kind == PluginEventKind.NoteOn && e.Data1 == 60);
        var input = project.ChainOf(track.Id)!.Id.Value;
        Assert.True(midi.HasJunctionNotes(input, audioRunning: true));
        Assert.True(live.Post(track.Id, off, TimeSpan.Zero));
        Assert.Empty(midi.Apply(Assert.IsType<RouteInput>(link.Sent[^1])));
        count = target.LiveSource.Render(context, events);
        Assert.Single(events.Take(count), e => e.Kind == PluginEventKind.NoteOff && e.Data1 == 60);
    }

    [Fact]
    public void AnOutputClosedAfterRoutePreflight_DoesNotReplaceTheAcceptedGraphMeters()
    {
        const int frames = 64;
        const int output = 1;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        using var audio = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: false, test: true, startThread: false)
        {
            PublishGraph = midi.PublishGraph,
        };
        var closedAfterPreflight = false;
        audio.CheckGraphRoutes = (specs, problems) =>
        {
            var ready = midi.CheckGraphRoutes(specs, problems);
            if (!specs.IsEmpty && !closedAfterPreflight)
            {
                Assert.True(ready);
                Assert.Empty(midi.Apply(new CloseOutput(output)));
                closedAfterPreflight = true;
            }

            return ready;
        };
        audio.Apply(new SetAudio(1, true, null, 48_000, frames, 0, frames, false));
        audio.Apply(new WatchJunctions([a, b]));
        audio.RunPending();
        var open = new OpenOutput(output, "loopback", "out", "Forwarded", Forwarded: true, Scheduled: false);
        Assert.Empty(midi.Apply(open));
        var graphPath = Path.GetTempFileName();
        var routesPath = Path.GetTempFileName();
        try
        {
            Assert.True(Submit(1, a, withRoute: false).Applied);
            Assert.True(Meter(a).AudioAvailable);
            Assert.False(Meter(b).AudioAvailable);

            var rejected = Submit(2, b, withRoute: true);
            Assert.True(closedAfterPreflight);
            Assert.False(rejected.Applied);
            Assert.Contains(rejected.Problems, p => p.Contains("output is not open", StringComparison.Ordinal));
            Assert.Equal(1, audio.Engine!.Graph.RouteVersion);
            Assert.True(Meter(a).AudioAvailable);
            Assert.False(Meter(b).AudioAvailable);

            Assert.Empty(midi.Apply(open));
            Assert.True(Submit(3, b, withRoute: true).Applied);
            Assert.False(Meter(a).AudioAvailable);
            Assert.True(Meter(b).AudioAvailable);
        }
        finally
        {
            File.Delete(graphPath);
            File.Delete(routesPath);
        }

        AudioGraphLoaded Submit(int graphId, Guid junction, bool withRoute)
        {
            var description = AudioGraphDescription.Empty with { MeterPoints = [new DescribedMeterPoint(junction, []) { IncludesMasterBus = true }] };
            File.WriteAllBytes(graphPath, AudioGraphImage.ToArray(description));
            using (var stream = File.Create(routesPath))
            {
                GraphRouteImage.Write(stream, withRoute
                    ? [new SetRoute(graphId, Guid.Empty, output, 960, [], Source: Guid.NewGuid()) { GraphId = graphId }]
                    : []);
            }

            audio.Apply(new LoadAudioGraph(graphId, graphPath, 48_000, frames) { RoutesPath = routesPath });
            audio.RunPending();
            var messages = new List<EngineMessage>();
            audio.Report(messages.Add);
            return Assert.Single(messages.OfType<AudioGraphLoaded>());
        }

        MeterSpec Meter(Guid junction) => Assert.Single(audio.Meters()!.Junctions, meter => meter.Key == junction).Levels;
    }

    [Fact]
    public void AudioHost_RejectsAGraphWithItsRouteStagesAndSwitchesOnSuccessfulLoad()
    {
        const int frames = 64;
        var track = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        using var audio = new AudioHost(midi.Playback, new TestAudioBackend(), restarted: false, test: true, startThread: false);
        var target = new PluginNode(new TestProcessor(), "instrument", frames);
        var instruments = new Dictionary<Guid, (PluginNode, int)> { [targetId] = (target, 0) };
        audio.InstrumentsChanged = midi.UseInstruments;
        audio.CheckGraphRoutes = midi.CheckGraphRoutes;
        audio.PublishGraph = (id, realize, specs, publish, problems) => midi.PublishGraph(id, () =>
        {
            realize();
            return instruments;
        }, specs, publish, problems);
        audio.Apply(new SetAudio(1, true, null, 48_000, frames, 0, frames, false));
        audio.RunPending();
        var graphPath = Path.GetTempFileName();
        var routesPath = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(graphPath, AudioGraphImage.ToArray(AudioGraphDescription.Empty));
            Submit(1, a, 5, frames);
            Assert.True(Finish().Applied);
            AssertNote(60, 5, a);

            Submit(2, b, 8, frames * 2);
            AssertNote(61, 5, a); // Queued, not accepted.
            Assert.False(midi.HasJunctionNotes(b, audioRunning: true));
            Assert.False(Finish().Applied);
            AssertNote(62, 5, a);
            Assert.False(midi.HasJunctionNotes(b, audioRunning: true));

            Submit(3, b, 8, frames);
            Assert.True(Finish().Applied);
            AssertNote(63, 8, b);
            Assert.False(midi.HasJunctionNotes(a, audioRunning: true));
        }
        finally
        {
            File.Delete(graphPath);
            File.Delete(routesPath);
        }

        void Submit(int id, Guid junction, int channel, int blockFrames)
        {
            using var stream = File.Create(routesPath);
            GraphRouteImage.Write(stream,
            [
                new SetRoute(id, track, -1, 960, [new RouteStageSpec(string.Empty, channel, [])], targetId)
                {
                    GraphId = id,
                    Junctions = [new RouteJunction(junction, 1)],
                },
            ]);
            audio.Apply(new LoadAudioGraph(id, graphPath, 48_000, blockFrames) { RoutesPath = routesPath });
        }

        AudioGraphLoaded Finish()
        {
            audio.RunPending();
            var messages = new List<EngineMessage>();
            audio.Report(messages.Add);
            return Assert.Single(messages.OfType<AudioGraphLoaded>());
        }

        void AssertNote(byte key, int channel, Guid junction)
        {
            Assert.Empty(midi.Apply(new RouteInput(0, 0, 0x90, key, 100) { GraphTrack = track }));
            var events = new PluginEvent[frames];
            var context = new AudioRenderContext(frames, 48_000, false, 0, false) { RouteVersion = audio.Engine!.Graph.RouteVersion };
            var count = target.LiveSource!.Render(context, events);
            Assert.Equal(PluginEvent.NoteOn(0, channel, key, 100), Assert.Single(events.Take(count), e => e.Kind == PluginEventKind.NoteOn));
            Assert.True(midi.HasJunctionNotes(junction, audioRunning: true));
        }
    }

    [Fact]
    public void ATerminalSourceRoute_CanReportWithoutOpeningAMidiOutput()
    {
        const int frames = 64;
        var sourceId = Guid.NewGuid();
        var junction = Guid.NewGuid();
        var stage = new RouteStageSpec(BuiltInDevices.Arpeggiator.Id.Value, -1, []);
        var spec = new SetRoute(1, Guid.Empty, -1, 960, [stage], Source: sourceId)
        {
            Junctions = [new RouteJunction(junction, 1)],
        };
        using var midi = new MidiEngine(restarted: false, startThreads: false);
        Assert.Empty(midi.Apply(spec));
        var source = new PluginNode(new TestProcessor(), "source", frames);
        midi.UseInstruments(new Dictionary<Guid, (PluginNode, int)> { [sourceId] = (source, 0) });

        source.EventOutput.Publish(new AudioRenderContext(frames, 48_000, false, 0, false), [PluginEvent.NoteOn(0, 0, 60, 100)]);
        midi.PumpRoutes();

        Assert.True(midi.HasJunctionNotes(junction, audioRunning: true));
        Assert.False(midi.HasJunctionNotes(junction, audioRunning: false));
    }

    [Fact]
    public async Task AnExternalSourceTimesOutWithItsArpeggiatorGateClosed_WithoutReleasingTheHeldKey()
    {
        const int frames = 64;
        const double tempo = 120;
        using var playback = new PlaybackFixture();
        var sourceJunction = Guid.NewGuid();
        var arpJunction = Guid.NewGuid();
        var arp = BuiltInDevices.CreateArpeggiator(rate: 2, gate: 0.25);
        var stage = new RouteStageSpec(arp.Definition.Id.Value, -1,
            [.. arp.Parameters.Select(p => new RouteParameter(p.Id.Value, p.Value.Value))]);
        var spec = new SetRoute(1, Guid.Empty, 1, 960, [stage], Source: Guid.NewGuid())
        {
            Junctions = [new RouteJunction(sourceJunction, 0), new RouteJunction(arpJunction, 1)],
        };
        var route = EngineRoute.Create(spec, playback.Outputs[0], playback.Engine, new LiveMeter(),
            _ => throw new InvalidOperationException(), out var unknown);
        Assert.Null(unknown);
        var source = new PluginNode(new TestProcessor(), "source", frames);
        var context = new AudioRenderContext(frames, 48_000, false, 0, false);
        route.BindSource(source);
        source.EventOutput.Publish(context, [PluginEvent.NoteOn(0, 0, 60, 100)]);
        route.Pump(PlaybackFixture.Start, tempo);
        source.EventOutput.Publish(context, []);
        route.Pump(PlaybackFixture.Start + TimeSpan.FromMilliseconds(40), tempo);
        Assert.True(route.Notes.HasHeldNotes(sourceJunction));
        Assert.False(route.Notes.HasHeldNotes(arpJunction));

        // The source watchdog uses the real monotonic clock; only its lower bound matters. Arpeggio time is virtual.
        await Task.Delay(TimeSpan.FromMilliseconds(275), TestContext.Current.CancellationToken);
        route.Pump(PlaybackFixture.Start + TimeSpan.FromMilliseconds(60), tempo);
        Assert.False(route.Notes.HasHeldNotes(sourceJunction));
        source.EventOutput.Publish(context, []);
        route.Pump(PlaybackFixture.Start + TimeSpan.FromMilliseconds(130), tempo);

        Assert.True(route.Notes.HasHeldNotes(arpJunction));
        playback.Engine.Pump();
        Assert.Equal(["903C64@0", "803C40@0", "903C64@0"], playback.Sent());
    }

    [Fact]
    public void RebindingToANewSourceNode_ClearsThePreviousFailureVersionWatermark()
    {
        const int frames = 64;
        var junction = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        var instrument = Guid.NewGuid();
        var spec = new SetRoute(1, Guid.NewGuid(), -1, 960, [], instrument, Source: sourceId)
        {
            Junctions = [new RouteJunction(junction, 0)],
        };
        using var playback = new PlaybackEngine(
            SystemMonotonicClock.Instance,
            TempoMap.Constant(new Ppqn(960), Tempo.Default));
        var route = EngineRoute.Create(spec, null, playback, new LiveMeter(), _ => throw new InvalidOperationException(), out var unknown);
        Assert.Null(unknown);

        var oldSource = new PluginNode(new TestProcessor { Fail = true }, "old source", frames);
        var context = new AudioRenderContext(frames, 48_000, false, 0, false);
        var input = new StereoBuffer(new float[frames], new float[frames]);
        var output = new StereoBuffer(new float[frames], new float[frames]);
        oldSource.Render(context, input, output);
        Assert.Equal(1, oldSource.EventOutput.FailureVersion);

        route.BindSource(oldSource);
        ProcessSourceEvents(route, oldSource, context, [PluginEvent.NoteOn(0, 0, 69, 100)], frames);
        Assert.True(route.Notes.HasHeldNotes(junction));
        ProcessSourceEvents(route, oldSource, context, [PluginEvent.NoteOff(0, 0, 69)], frames);
        Assert.False(route.Notes.HasHeldNotes(junction));

        var newSource = new PluginNode(new TestProcessor(), "new source", frames);
        route.BindSource(newSource);
        ProcessSourceEvents(route, newSource, context, [PluginEvent.NoteOn(0, 0, 69, 100)], frames);

        Assert.True(route.Notes.HasHeldNotes(junction));
        ProcessSourceEvents(route, newSource, context, [], frames);
        Assert.True(route.Notes.HasHeldNotes(junction));
    }

    [Fact]
    public void PluginStage_PreservesRetiredReleaseProvenanceAcrossRecoveredNotes()
    {
        const int frames = 64;
        var junction = Guid.NewGuid();
        var chain = new LiveChain(
            [(new EnginePluginStage(new EchoProcessor()), EventClass.Notes)],
            junctions: [new LiveJunction(junction, 1)]);
        var output = new LiveEventBuffer();

        chain.Process(new LiveBlock(0, 1, frames), [Versioned(LiveEvent.NoteOn(0, 0, 60, 100), 0)], output);
        Assert.True(chain.Notes.HasHeldNotes(junction));
        output.Clear();

        chain.Process(new LiveBlock(64, 65, frames), [Versioned(LiveEvent.NoteOn(64, 0, 60, 100), 1)], output);
        Assert.True(chain.Notes.HasHeldNotes(junction));
        output.Clear();

        chain.Process(
            new LiveBlock(128, 129, frames),
            [Versioned(LiveEvent.NoteOff(128, 0, 60), 1) with { IsRetiredRelease = true }],
            output);

        Assert.Contains(output.Events.ToArray(), e => e.IsNoteOff && e.IsRetiredRelease);
        Assert.True(chain.Notes.HasHeldNotes(junction));

        output.Clear();
        chain.Release(new LiveBlock(192, 193, frames), output);
        chain.ResetSourceVersions();
        output.Clear();
        chain.Process(new LiveBlock(256, 257, frames), [Versioned(LiveEvent.NoteOn(256, 0, 60, 100), 0)], output);

        Assert.True(chain.Notes.HasHeldNotes(junction));

        static LiveEvent Versioned(LiveEvent e, long version) => e with { SourceVersion = version, HasSourceVersion = true };
    }

    [Fact]
    public void PluginStage_ProvenanceTrackingDoesNotAllocateAfterWarmup()
    {
        const int frames = 64;
        var stage = new EnginePluginStage(new EchoProcessor());
        var firstGeneration = new[]
        {
            Versioned(LiveEvent.NoteOn(0, 0, 60, 100), 0),
            Versioned(LiveEvent.NoteOff(0, 0, 60), 0),
        };
        var nextGeneration = new[]
        {
            Versioned(LiveEvent.NoteOn(0, 0, 60, 100), 1),
            Versioned(LiveEvent.NoteOff(0, 0, 60), 1),
        };
        var output = new LiveEventBuffer();

        for (var block = 0; block < 8; block++)
        {
            output.Clear();
            stage.Process(new LiveBlock(block * frames, (block + 1) * frames, frames), firstGeneration, output);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var block = 0; block < 100; block++)
        {
            output.Clear();
            stage.Process(
                new LiveBlock(block * frames, (block + 1) * frames, frames),
                block % 2 == 0 ? firstGeneration : nextGeneration,
                output);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        static LiveEvent Versioned(LiveEvent e, long version) => e with { SourceVersion = version, HasSourceVersion = true };
    }

    private static void ProcessSourceEvents(EngineRoute route, PluginNode source, in AudioRenderContext context, PluginEvent[] events, int frames)
    {
        source.EventOutput.Publish(context, events);
        route.Render(context, new PluginEvent[frames]);
    }

    private sealed class EchoProcessor : IPluginProcessor
    {
        public event EventHandler<NotificationKind>? Changed
        {
            add { }
            remove { }
        }

        public int MaxBlockFrames => 64;

        public int InputChannels => 0;

        public int OutputChannels => 2;

        public int SidechainChannels => 0;

        public int EventCapacity => 64;

        public int ReportedLatencyFrames => 0;

        public BlockOutcome ProcessBlock(int frames, ReadOnlySpan<float> input, Span<float> output, ReadOnlySpan<PluginEvent> inputEvents, Span<PluginEvent> outputEvents, in PluginTransport transport, ReadOnlySpan<float> sidechain = default)
        {
            output.Clear();
            inputEvents.CopyTo(outputEvents);
            return new BlockOutcome(ProcessOutcome.Processed, inputEvents.Length, false);
        }

        public bool QueueParameterChange(uint parameterId, double normalizedValue, int sampleOffset) => true;
    }

    private sealed class RecordingLink : IEngineLink
    {
        public List<EngineMessage> Sent { get; } = [];

        public bool Send(EngineMessage message)
        {
            Sent.Add(message);
            return true;
        }
    }

    private sealed class TestProcessor : IPluginProcessor
    {
        public event EventHandler<NotificationKind>? Changed
        {
            add { }
            remove { }
        }

        public bool Fail { get; init; }

        public int MaxBlockFrames => 64;

        public int InputChannels => 0;

        public int OutputChannels => 2;

        public int SidechainChannels => 0;

        public int EventCapacity => 64;

        public int ReportedLatencyFrames => 0;

        public BlockOutcome ProcessBlock(int frames, ReadOnlySpan<float> input, Span<float> output, ReadOnlySpan<PluginEvent> inputEvents, Span<PluginEvent> outputEvents, in PluginTransport transport, ReadOnlySpan<float> sidechain = default)
        {
            output.Clear();
            return Fail
                ? new BlockOutcome(ProcessOutcome.PluginError, 0, false)
                : new BlockOutcome(ProcessOutcome.Processed, 0, false);
        }

        public bool QueueParameterChange(uint parameterId, double normalizedValue, int sampleOffset) => true;
    }
}
