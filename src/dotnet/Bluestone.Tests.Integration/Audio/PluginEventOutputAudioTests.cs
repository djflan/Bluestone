using System.Collections.Immutable;
using Bluestone.Application.Audio;
using Bluestone.Application.Editing;
using Bluestone.Application.Live;
using Bluestone.Application.Plugins;
using Bluestone.Application.Sessions;
using Bluestone.Audio;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Midi.Wire;
using Bluestone.Playback;
using Bluestone.Plugins.Protocol;
using Bluestone.Signal;
using Bluestone.Tests.Integration.Plugins;
using static Bluestone.Tests.Integration.Plugins.PluginTestHost;

namespace Bluestone.Tests.Integration.Audio;

/// <summary>
/// A plugin's event output drives the device after it while the project plays and live (ADR 0056), rendered through the
/// project audio graph with real workers: Bluestone's native Test Echo (an instrument that puts out each note it gets an
/// octave up; its own Level at 0 so it is silent) before the Reference Sine. Which pitch the Sine sounds, measured from
/// its zero crossings, shows whose events it played.
/// </summary>
[Collection(PluginProcessTests.Name)]
public sealed class PluginEventOutputAudioTests
{
    private const int Rate = 48_000;
    private const int Block = 256;
    private static readonly TimeSpan Origin = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("vst3")]
    [InlineData("clap")]
    public async Task InPlayback_TheSineAfterEcho_PlaysOnlyEchosOutput_AndNothingHangsAfterIt(string format)
    {
        await using var rig = await Rig.CreateAsync(format, Note(480));
        rig.Engine.Transport.Play(0);

        var left = rig.Render(1.5);

        Assert.True(Peak(left, 0.3, 0.48) < 0.001f, "nothing before the note");
        Assert.InRange(Peak(left, 0.6, 0.95), 0.2, 0.3);
        Assert.InRange(Frequency(left, 0.6, 0.95), 515, 531);
        Assert.True(Peak(left, 1.1, 1.5) < 0.001f, "the octave-up note ends with Echo's");
    }

    [Fact]
    public async Task EchosOutput_StartsTheSineInTheSameBlock_AsTheBypassedPathWould()
    {
        // Echo runs at depth 1 when it feeds an instrument (ADR 0056): its note reaches the Sine when the track's own note
        // would, not a block or more later.
        await using var through = await Rig.CreateAsync("clap", Note(480), bypassEcho: true);
        through.Engine.Transport.Play(0);
        var direct = Onset(through.Render(1.0));
        await using var rig = await Rig.CreateAsync("clap", Note(480));
        rig.Engine.Transport.Play(0);

        var echoed = Onset(rig.Render(1.0));

        Assert.True(direct > 0, "the bypassed path sounds");
        Assert.InRange(echoed - direct, -8, 8);
        Assert.Equal(1, rig.EchoInstance.CurrentPipelineDepth);
    }

    [Fact]
    public async Task ABypassedEcho_PassesTheTracksNotesThrough_ToTheSine()
    {
        await using var rig = await Rig.CreateAsync("clap", Note(480), bypassEcho: true);
        rig.Engine.Transport.Play(0);

        var left = rig.Render(1.5);

        Assert.InRange(Peak(left, 0.6, 0.95), 0.2, 0.3);
        Assert.InRange(Frequency(left, 0.6, 0.95), 257, 266);
        Assert.True(Peak(left, 1.1, 1.5) < 0.001f);
    }

    [Fact]
    public async Task ABuiltInNoteDeviceBetweenEchoAndTheSine_ProcessesEchosOutput()
    {
        var transpose = BuiltInDevices.CreateTranspose(5);
        await using var rig = await Rig.CreateAsync("clap", Note(480), between: transpose);
        rig.Engine.Transport.Play(0);

        var left = rig.Render(1.5);

        // 60 + 12 + 5 = 77: about 698 Hz.
        Assert.InRange(Frequency(left, 0.6, 0.95), 690, 706);
        Assert.True(Peak(left, 1.1, 1.5) < 0.001f);
    }

    [Fact]
    public async Task PlayedLive_EchosOutputReachesTheSine()
    {
        await using var rig = await Rig.CreateAsync("clap");
        var channel = MidiChannel.FromIndex(0);

        Assert.True(rig.Live.Post(rig.Track, ChannelMessage.NoteOn(channel, new NoteNumber(60), new Velocity(127)), rig.Clock.Now));
        var held = rig.Render(0.5);
        rig.Live.Post(rig.Track, ChannelMessage.NoteOff(channel, new NoteNumber(60), Velocity.DefaultRelease), rig.Clock.Now);
        var after = rig.Render(0.5);

        Assert.InRange(Peak(held, 0.2, 0.5), 0.2, 0.3);
        Assert.InRange(Frequency(held, 0.2, 0.5), 515, 531);
        Assert.True(Peak(after, 0.2, 0.5) < 0.001f);
    }

    [Fact]
    public async Task RuntimeNoteTelemetry_FollowsActualPlaybackAndLiveEvents_ThroughTransparentJunctions()
    {
        var transpose = BuiltInDevices.CreateTranspose(5);
        await using var rig = await Rig.CreateAsync("clap", Note(0, length: 960), between: transpose);
        var chain = rig.Session.Project.ChainOf(rig.Track)!;
        var keys = new[] { rig.Echo.Id.Value, transpose.Id.Value, chain.Devices[^1].Id.Value };
        rig.Engine.Transport.Play(0);
        rig.Render(0.2);
        Assert.All(keys, key => Assert.True(rig.Live.HasJunctionNotes(key)));

        rig.Render(1.0);
        Assert.All(keys, key => Assert.False(rig.Live.HasJunctionNotes(key)));
        rig.Engine.Transport.Stop();
        var channel = MidiChannel.FromIndex(0);
        rig.Live.Post(rig.Track, ChannelMessage.NoteOn(channel, new NoteNumber(60), new Velocity(100)), rig.Clock.Now);
        rig.Render(0.1);
        Assert.All(keys, key => Assert.True(rig.Live.HasJunctionNotes(key)));
        rig.Live.Post(rig.Track, ChannelMessage.NoteOff(channel, new NoteNumber(60), Velocity.DefaultRelease), rig.Clock.Now);
        rig.Render(0.1);
        Assert.All(keys, key => Assert.False(rig.Live.HasJunctionNotes(key)));

        rig.Live.Post(rig.Track, ChannelMessage.NoteOn(channel, new NoteNumber(60), new Velocity(100)), rig.Clock.Now);
        rig.Render(0.1);
        Assert.True(rig.Live.HasJunctionNotes(transpose.Id.Value));
        rig.SetEchoBypassed(true);
        Assert.False(rig.Live.HasJunctionNotes(transpose.Id.Value));
        rig.Render(0.1);
        Assert.False(rig.Live.HasJunctionNotes(transpose.Id.Value));
    }

    [Fact]
    public async Task BypassingEcho_WhileItsNoteSounds_LeavesNothingHanging()
    {
        await using var rig = await Rig.CreateAsync("clap", Note(480, length: 1920));
        rig.Engine.Transport.Play(0);
        var before = rig.Render(0.8);
        Assert.InRange(Frequency(before, 0.6, 0.8), 515, 531);

        rig.SetEchoBypassed(true);
        var after = rig.Render(0.5);

        // The octave-up note ends; the track's note began before the bypass, so the Sine does not start it midway.
        Assert.True(Peak(after, 0.1, 0.5) < 0.001f, "the note Echo put out is released");
    }

    [Fact]
    public async Task WhenEchosWorkerFails_TheSineFallsSilent_AndNothingHangs()
    {
        await using var rig = await Rig.CreateAsync("clap", Note(480, length: 1920));
        rig.Engine.Transport.Play(0);
        var before = rig.Render(0.8);
        Assert.InRange(Frequency(before, 0.6, 0.8), 515, 531);

        KillProcess(rig.EchoInstance.WorkerProcessId!.Value);
        await WaitForStateAsync(rig.EchoInstance, Bluestone.Plugins.PluginInstanceState.Unavailable);
        var after = rig.Render(0.5);

        Assert.True(Peak(after, 0.2, 0.5) < 0.001f, "the note Echo put out is released when it fails");
    }

    [Fact]
    public async Task EchoInARackReachedOnlyByEvents_StillDrivesTheSineItsOutputIsRoutedTo()
    {
        // ADR 0056: Keys' notes go by event connection into a rack holding Echo, whose audio goes nowhere; Echo's output
        // events go to Lead's Sine. The rack is never reached by audio, yet Echo must get a node so its route plays.
        await using var host = new PluginTestHost();
        var echoIdentity = (await NativePluginTests.ScanAsync(host, "clap"))["Test Echo"];
        var session = new ProjectSession();
        var keys = Domain.Sequencing.Track.FromEvents(TrackId.New(), "Keys", [Note(480)]);
        var lead = Domain.Sequencing.Track.Create("Lead").WithRole(TrackRole.Hybrid);
        var echo = DeviceInstance.Create(PluginDeviceHost.DefinitionOf(echoIdentity).ToReference()).WithParameter(new ParameterId(0), ControlValue.FromFraction(0));
        var sine = DeviceInstance.Create(PluginDeviceHost.DefinitionOf(Sine).ToReference());
        var rack = DeviceChain.Create(ChainOwner.Rack, "Echo rack") with { Devices = [echo] };
        var project = session.Project with
        {
            Sequence = new Sequence(TempoMap.Constant(new Ppqn(480), Tempo.Default), MeterMap.Constant(new Ppqn(480), TimeSignature.CommonTime), [keys, lead], []),
            Connections =
            [
                SignalConnection.Create(SignalKind.Audio, SignalNode.Track(lead.Id), SignalNode.Master),
                SignalConnection.Create(SignalKind.Events, SignalNode.Track(keys.Id), SignalNode.Rack(rack.Id)),
                SignalConnection.Create(SignalKind.Events, SignalNode.Device(echo.Id), SignalNode.Track(lead.Id)),
            ],
        };
        project = project.WithChain(rack).WithChain(DeviceChain.Create(ChainOwner.ForTrack(lead.Id)) with { Devices = [sine] });
        session.Execute(new ProjectCommand("Set up", _ => project));
        await using var bridge = new PluginDeviceHost(host.Manager, session, [Sine, echoIdentity], Rate, Block);
        bridge.SetAvailable([Sine, echoIdentity], new Dictionary<PluginIdentity, string> { [echoIdentity] = NativePluginTests.ModulePath("clap") }.ToImmutableDictionary());
        await bridge.SyncAsync(session.Project, Ct);
        host.Track(bridge.InstanceOf(echo.Id)!);
        host.Track(bridge.InstanceOf(sine.Id)!);
        var devices = bridge.Extend(DeviceCatalog.BuiltIn);
        using var graphs = new ProjectAudioGraph(Rate, Block, bridge.InstanceOf);

        var result = graphs.Build(session.Project, SignalGraph.Evaluate(session.Project, devices), devices, null);

        Assert.NotNull(graphs.PluginNodeOf(echo.Id));
        var clock = new VirtualClock(Origin);
        using var playback = new PlaybackEngine(clock, session.Project.Sequence.TempoMap);
        using var live = new LiveInput(playback, clock);
        live.UsePlugins(bridge.InstanceOf);
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        engine.Publish(result.Graph);
        live.Update(session.Project, devices, (_, _) => null, new Dictionary<EndpointId, IMidiOutput>());
        live.UseInstruments(graphs.PluginNodes, node => result.Graph.DelayToMasterOf(node) ?? 0);
        engine.Transport.Play(0);
        var left = new OfflineAudioDriver(engine).Render(Rate * 3 / 2, Block).Where((_, i) => i % 2 == 0).ToArray();
        Assert.InRange(Peak(left, 0.6, 0.95), 0.2, 0.3);
        Assert.InRange(Frequency(left, 0.6, 0.95), 515, 531);
        Assert.True(Peak(left, 1.1, 1.5) < 0.001f, "the octave-up note ends with Echo's");
    }

    private static NoteEvent Note(long tick, long length = 480) => new(new Tick(tick), new TickSpan(length), MidiChannel.FromIndex(0), new NoteNumber(60), new Velocity(127));

    // The first frame that sounds.
    private static int Onset(float[] samples) => Array.FindIndex(samples, s => Math.Abs(s) > 0.01f);

    private static float Peak(float[] samples, double from, double to) => Window(samples, from, to).Select(Math.Abs).DefaultIfEmpty(0).Max();

    // Rising zero crossings a second.
    private static double Frequency(float[] samples, double from, double to)
    {
        var window = Window(samples, from, to);
        var rising = 0;
        for (var i = 1; i < window.Length; i++)
        {
            if (window[i - 1] < 0 && window[i] >= 0)
            {
                rising++;
            }
        }

        return rising / ((double)window.Length / Rate);
    }

    private static float[] Window(float[] samples, double from, double to) => samples[(int)(from * Rate)..Math.Min(samples.Length, (int)(to * Rate))];

    /// <summary>Lead: [Test Echo (Level 0), optional device, Reference Sine] to the Master, with live input and the audio graph built as a refresh does.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private PluginTestHost _host = null!;
        private PluginDeviceHost _bridge = null!;
        private ProjectAudioGraph _graphs = null!;
        private OfflineAudioDriver _driver = null!;
        private PlaybackEngine _playback = null!;

        public ProjectSession Session { get; } = new();

        public VirtualClock Clock { get; } = new(Origin);

        public TrackId Track { get; private set; }

        public DeviceInstance Echo { get; private set; } = null!;

        public Bluestone.Plugins.PluginInstance EchoInstance => _bridge.InstanceOf(Echo.Id)!;

        public DeviceCatalog Devices { get; private set; } = DeviceCatalog.BuiltIn;

        public LiveInput Live { get; private set; } = null!;

        public AudioEngine Engine { get; private set; } = null!;

        public static async Task<Rig> CreateAsync(string format, NoteEvent? note = null, bool bypassEcho = false, DeviceInstance? between = null)
        {
            var rig = new Rig { _host = new PluginTestHost() };
            var echo = (await NativePluginTests.ScanAsync(rig._host, format))["Test Echo"];
            var track = Domain.Sequencing.Track.FromEvents(TrackId.New(), "Lead", note is null ? [] : [note]).WithRole(TrackRole.Hybrid);
            rig.Track = track.Id;
            rig.Echo = DeviceInstance.Create(PluginDeviceHost.DefinitionOf(echo).ToReference()).WithParameter(new ParameterId(0), ControlValue.FromFraction(0)) with { IsBypassed = bypassEcho };
            var sine = DeviceInstance.Create(PluginDeviceHost.DefinitionOf(Sine).ToReference());
            DeviceInstance[] chain = between is null ? [rig.Echo, sine] : [rig.Echo, between, sine];
            var project = rig.Session.Project with
            {
                Sequence = new Sequence(TempoMap.Constant(new Ppqn(480), Tempo.Default), MeterMap.Constant(new Ppqn(480), TimeSignature.CommonTime), [track], []),
                Connections = [SignalConnection.Create(SignalKind.Audio, SignalNode.Track(track.Id), SignalNode.Master)],
            };
            project = project.WithChain(DeviceChain.Create(ChainOwner.ForTrack(track.Id)) with { Devices = [.. chain] });
            rig.Session.Execute(new ProjectCommand("Set up", _ => project));
            rig._bridge = new PluginDeviceHost(rig._host.Manager, rig.Session, [Sine, echo], Rate, Block);
            rig._bridge.SetAvailable([Sine, echo], new Dictionary<PluginIdentity, string> { [echo] = NativePluginTests.ModulePath(format) }.ToImmutableDictionary());
            await rig._bridge.SyncAsync(rig.Session.Project, Ct);
            rig._host.Track(rig._bridge.InstanceOf(rig.Echo.Id)!);
            rig._host.Track(rig._bridge.InstanceOf(sine.Id)!);
            rig.Devices = rig._bridge.Extend(DeviceCatalog.BuiltIn);
            Assert.Equal(!bypassEcho, LiveRoutePlan.IsRunTimeSource(rig.Echo, rig.Devices));
            rig._playback = new PlaybackEngine(rig.Clock, project.Sequence.TempoMap);
            rig.Live = new LiveInput(rig._playback, rig.Clock);
            rig.Live.UsePlugins(rig._bridge.InstanceOf);
            rig.Engine = new AudioEngine(Rate, Block, streamFromDisk: false);
            rig._driver = new OfflineAudioDriver(rig.Engine, serviceStreams: false);
            rig._graphs = new ProjectAudioGraph(Rate, Block, rig._bridge.InstanceOf);
            rig.Update();
            return rig;
        }

        /// <summary>Renders <paramref name="seconds"/>; the left channel. The live clock follows.</summary>
        public float[] Render(double seconds)
        {
            var left = new List<float>();
            var blocks = (int)(seconds * Rate / Block);
            for (var i = 0; i < blocks; i++)
            {
                left.AddRange(_driver.Render(Block, Block).Where((_, j) => j % 2 == 0));
                Clock.Advance(TimeSpan.FromSeconds((double)Block / Rate));
                Live.Pump();
            }

            return [.. left];
        }

        public void SetEchoBypassed(bool bypassed)
        {
            var project = Session.Project;
            var chain = project.ChainOf(Track)!;
            Session.Execute(new ProjectCommand("Bypass", _ => project.WithChain(chain with { Devices = [.. chain.Devices.Select(d => d.Id == Echo.Id ? d with { IsBypassed = bypassed } : d)] })));
            Update();
        }

        /// <summary>Rebuilds the audio graph and the live routes from the project, as a refresh does.</summary>
        public void Update()
        {
            var project = Session.Project;
            var result = _graphs.Build(project, SignalGraph.Evaluate(project, Devices), Devices, null);
            Assert.Empty(result.Problems);
            Engine.Publish(result.Graph);
            Live.Update(project, Devices, (_, _) => null, new Dictionary<EndpointId, IMidiOutput>());
            Live.UseInstruments(_graphs.PluginNodes, node => result.Graph.DelayToMasterOf(node) ?? 0);
            Live.Monitored = Track;
        }

        public async ValueTask DisposeAsync()
        {
            Live.Dispose();
            Engine.Dispose();
            _graphs.Dispose();
            _playback.Dispose();
            await _bridge.DisposeAsync();
            await _host.DisposeAsync();
        }
    }
}
