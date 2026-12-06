using System.Collections.Immutable;
using System.Diagnostics;
using Bluestone.Application.Audio;
using Bluestone.Application.Editing;
using Bluestone.Application.Engine;
using Bluestone.Application.Live;
using Bluestone.Application.Plugins;
using Bluestone.Application.Sessions;
using Bluestone.Application.Status;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Mixing;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Engine.Protocol;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Plugins.Protocol;
using Bluestone.Profiles;
using Bluestone.Signal;
using Bluestone.Tests.Integration.Plugins;
using static Bluestone.Tests.Integration.Plugins.PluginTestHost;

namespace Bluestone.Tests.Integration.Engine;

/// <summary>
/// Plugin event output in the engine process (ADR 0056, engine protocol 15): a key into [Test Echo (Level 0), Reference
/// Sine] rendered in the engine's device callback; the Sine plays only what Echo puts out, an octave up.
/// </summary>
[Collection(EngineProcessTests.Name)]
public sealed class EnginePluginEventOutputTests
{
    private const int Rate = 48_000;
    private const int Block = 256;
    private const int KeyFrame = 4 * Block;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task TheArpeggiatorAfterEcho_ReportsAGateGap_WhileEchoStillHoldsItsGeneratedNote()
    {
        await using var host = new PluginTestHost();
        var arp = BuiltInDevices.CreateArpeggiator(rate: 2);
        await using var rig = await Rig.StartAsync(host, between: arp);
        var synth = rig.Session.Project.ChainOf(rig.Lead)!.Devices[^1].Id.Value;
        await rig.Audio.RenderForTestAsync(rig.File(), 8 * Block, Block, Ct,
            [new TestNote(rig.Lead.Value, KeyFrame, 0, 0x90, 69, 127)]);
        await WaitForNotesAsync(rig, () => rig.Audio.JunctionMeterOf(rig.Echo.Id.Value)?.NotesHeld == true
                && rig.Audio.JunctionMeterOf(arp.Id.Value)?.NotesHeld == true
                && rig.Audio.JunctionMeterOf(synth)?.NotesHeld == true,
            "the arpeggiator's open gate at both downstream junctions");
        await WaitForNotesAsync(rig, () => rig.Audio.JunctionMeterOf(rig.Echo.Id.Value)?.NotesHeld == true
                && rig.Audio.JunctionMeterOf(arp.Id.Value) is { NotesHeld: false }
                && rig.Audio.JunctionMeterOf(synth) is { NotesHeld: false },
            "the arpeggiator's gap, not a copy of Echo's held source note");
        await WaitForNotesAsync(rig, () => rig.Audio.JunctionMeterOf(rig.Echo.Id.Value)?.NotesHeld == true
                && rig.Audio.JunctionMeterOf(arp.Id.Value)?.NotesHeld == true
                && rig.Audio.JunctionMeterOf(synth)?.NotesHeld == true,
            "the arpeggiator's next open gate while Echo still holds its generated source note");
    }

    [Fact]
    public async Task ATransparentTailWithNoPlayableEventDestination_ReportsItsSourcesNotes()
    {
        await using var host = new PluginTestHost();
        await using var rig = await Rig.StartAsync(host, transparentTailOnly: true);
        var tail = rig.Session.Project.ChainOf(rig.Lead)!.Devices[^1].Id.Value;
        await rig.Audio.RenderForTestAsync(rig.File(), 12 * Block, Block, Ct,
            [new TestNote(rig.Lead.Value, KeyFrame, 0, 0x90, 69, 127)]);
        await WaitForNotesAsync(rig, () => rig.Audio.JunctionMeterOf(tail)?.NotesHeld == true,
            "the transparent tail's source-owned notes, without a downstream live route");
        await rig.Audio.RenderForTestAsync(rig.File(), 12 * Block, Block, Ct,
            [new TestNote(rig.Lead.Value, 0, 0, 0x80, 69, 64)]);
        await WaitForNotesAsync(rig, () => rig.Audio.JunctionMeterOf(tail) is { NotesHeld: false },
            "the transparent tail's note release");
    }

    [Fact]
    public async Task GeneratedOutput_IsReportedAtEachJunction_WhileTransportIsStopped_AndClearsOnRelease()
    {
        await using var host = new PluginTestHost();
        await using var rig = await Rig.StartAsync(host);
        var chain = rig.Session.Project.ChainOf(rig.Lead)!;
        var keys = new[] { chain.Id.Value, rig.Echo.Id.Value, chain.Devices[^1].Id.Value };
        rig.Audio.WatchJunctions(keys);

        // No arrangement notes and no playing transport: the engine renders Echo's actual octave-up event output.
        await rig.Audio.RenderForTestAsync(rig.File(), 12 * Block, Block, Ct,
            [new TestNote(rig.Lead.Value, KeyFrame, 0, 0x90, 69, 127)]);
        await WaitForNotesAsync(rig, () => keys.All(key => rig.Audio.JunctionMeterOf(key)?.NotesHeld == true),
            "input, Echo output and downstream note telemetry from the engine");

        await rig.Audio.RenderForTestAsync(rig.File(), 12 * Block, Block, Ct,
            [new TestNote(rig.Lead.Value, 0, 0, 0x80, 69, 64)]);
        await WaitForNotesAsync(rig, () => keys.All(key => rig.Audio.JunctionMeterOf(key) is { NotesHeld: false }),
            "every junction's release from the engine");

        await rig.Audio.RenderForTestAsync(rig.File(), 12 * Block, Block, Ct, [new TestNote(rig.Lead.Value, KeyFrame, 0, 0x90, 69, 127)]);
        await WaitForNotesAsync(rig, () => keys.All(key => rig.Audio.JunctionMeterOf(key)?.NotesHeld == true),
            "the new note before the audio stream closes");
        rig.Audio.Stop();
        var offMeter = await rig.ClosedAudioMeter.WaitAsync(Patience, Ct);
        Assert.Empty(offMeter.Junctions);
        Assert.All(keys, key => Assert.Null(rig.Audio.JunctionMeterOf(key)));
    }

    [Fact]
    public async Task AKeyIntoEcho_IsHeardFromTheSineAfterIt_AnOctaveUp_AndReleased()
    {
        await using var host = new PluginTestHost();
        await using var rig = await Rig.StartAsync(host);

        var left = await rig.Audio.RenderForTestAsync(rig.File(), 24 * Block, Block, Ct,
            [new TestNote(rig.Lead.Value, KeyFrame, 0, 0x90, 69, 127), new TestNote(rig.Lead.Value, KeyFrame + (12 * Block), 0, 0x80, 69, 64)]);
        var mono = left.Where((_, i) => i % 2 == 0).ToArray();

        // A5 (880 Hz), not A4: about 28 upward zero crossings in 6 blocks (32 ms) while the key is down.
        var crossings = 0;
        for (var i = KeyFrame + (4 * Block); i < KeyFrame + (10 * Block); i++)
        {
            crossings += mono[i - 1] < 0 && mono[i] >= 0 ? 1 : 0;
        }

        Assert.InRange(crossings, 26, 30);

        // Released with Echo's note-off: silent well after it.
        Assert.True(mono[(KeyFrame + (18 * Block))..].All(s => Math.Abs(s) < 0.001f), "the octave-up note ends with Echo's");
    }

    [Fact]
    public async Task WhenEchosWorkerFailsInTheEngine_TheSineFallsSilent_AndNothingHangs()
    {
        await using var host = new PluginTestHost();
        await using var rig = await Rig.StartAsync(host);
        var held = Mono(await rig.Audio.RenderForTestAsync(rig.File(), 12 * Block, Block, Ct, [new TestNote(rig.Lead.Value, KeyFrame, 0, 0x90, 69, 127)]));
        Assert.True(Peak(held, 10 * Block, 12 * Block) > 0.05f, "the octave-up note sounds while the key is down");
        await WaitForNotesAsync(rig, () => rig.Audio.JunctionMeterOf(rig.Echo.Id.Value)?.NotesHeld == true,
            "Echo's held output before failure");

        var echo = rig.Devices.InstanceOf(rig.Echo.Id)!;
        KillProcess(echo.WorkerProcessId!.Value);
        await WaitForStateAsync(echo, Bluestone.Plugins.PluginInstanceState.Unavailable);
        var after = Mono(await rig.Audio.RenderForTestAsync(rig.File(), 12 * Block, Block, Ct));

        // The key is still down, but Echo is gone: what it sounded is released, and its input does not pass in its place.
        Assert.True(Peak(after, 4 * Block, 12 * Block) < 0.001f, "the note Echo put out is released when it fails");
        await WaitForNotesAsync(rig, () => rig.Audio.JunctionMeterOf(rig.Echo.Id.Value) is { NotesHeld: false },
            "Echo's output telemetry to clear after failure");
    }

    [Fact]
    public async Task BypassingEchoInTheEngine_WhileItsNoteSounds_LeavesNothingHanging_AndThenPassesKeysThrough()
    {
        await using var host = new PluginTestHost();
        await using var rig = await Rig.StartAsync(host);
        var held = Mono(await rig.Audio.RenderForTestAsync(rig.File(), 12 * Block, Block, Ct, [new TestNote(rig.Lead.Value, KeyFrame, 0, 0x90, 69, 127)]));
        Assert.True(Peak(held, 10 * Block, 12 * Block) > 0.05f, "the octave-up note sounds while the key is down");

        await WaitForNotesAsync(rig, () => rig.Audio.JunctionMeterOf(rig.Echo.Id.Value)?.NotesHeld == true,
            "Echo's held output before bypass");
        await rig.SetEchoBypassedAsync(true);
        var after = Mono(await rig.Audio.RenderForTestAsync(rig.File(), 12 * Block, Block, Ct));
        Assert.True(Peak(after, 4 * Block, 12 * Block) < 0.001f, "the note Echo put out is released when it is bypassed");
        await WaitForNotesAsync(rig, () => rig.Audio.JunctionMeterOf(rig.Echo.Id.Value) is { NotesHeld: false },
            "the retired source's telemetry to clear after bypass");

        // Bypassed, Echo passes the key on as it is: A4 (440 Hz), about 14 upward zero crossings in 32 ms.
        var through = Mono(await rig.Audio.RenderForTestAsync(rig.File(), 16 * Block, Block, Ct, [new TestNote(rig.Lead.Value, KeyFrame, 0, 0x90, 69, 127)]));
        Assert.InRange(Crossings(through, KeyFrame + (4 * Block), KeyFrame + (10 * Block)), 12, 16);
    }

    // The test backend has no callback. Keep publishers rendering while waiting for the separate status reporter,
    // rather than requiring a busy CI runner to report within the source's 250 ms heartbeat.
    private static async Task WaitForNotesAsync(Rig rig, Func<bool> condition, string description)
    {
        var start = Stopwatch.GetTimestamp();
        while (!condition() && Stopwatch.GetElapsedTime(start) < Patience)
        {
            await rig.Audio.RenderForTestAsync(rig.File(), 2 * Block, Block, Ct);
            await Task.Delay(10, Ct);
        }

        Assert.True(condition(), $"Timed out waiting for {description}.");
    }

    private static float[] Mono(float[] interleaved) => [.. interleaved.Where((_, i) => i % 2 == 0)];

    private static float Peak(float[] mono, int from, int to) => mono[from..to].Select(Math.Abs).Max();

    private static int Crossings(float[] mono, int from, int to)
    {
        var crossings = 0;
        for (var i = from; i < to; i++)
        {
            crossings += mono[i - 1] < 0 && mono[i] >= 0 ? 1 : 0;
        }

        return crossings;
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly string _files;
        private readonly LoopbackMidiProvider _provider = new(SystemMonotonicClock.Instance);
        private readonly EndpointDirectory _endpoints;
        private readonly EnginePlayback _playback;
        private readonly AudioOffObserver _audioOff = new();
        private long _renders;

        private Rig(PluginTestHost host, PluginIdentity echo, bool transparentTailOnly, DeviceInstance? between)
        {
            _files = Path.Combine(host.Directory, "engine-event-output");
            Directory.CreateDirectory(_files);
            var lead = Track.FromEvents(TrackId.New(), "Lead", []).WithAudioStrip(AudioStrip.Default);
            Lead = lead.Id;
            Echo = DeviceInstance.Create(PluginDeviceHost.DefinitionOf(echo).ToReference()).WithParameter(new ParameterId(0), ControlValue.FromFraction(0));
            var sine = DeviceInstance.Create(PluginDeviceHost.DefinitionOf(Sine).ToReference());
            var project = Session.Project with
            {
                Sequence = new Sequence(TempoMap.Constant(new Ppqn(480), Tempo.Default), MeterMap.Constant(new Ppqn(480), TimeSignature.CommonTime), [lead], []),
                Connections = [SignalConnection.Create(SignalKind.Audio, SignalNode.Track(lead.Id), SignalNode.Master)],
            };
            var tail = transparentTailOnly ? BuiltInDevices.CreateTranspose(12) with { IsBypassed = true } : sine;
            project = project.WithChain(DeviceChain.Create(ChainOwner.ForTrack(lead.Id)) with { Devices = between is null ? [Echo, tail] : [Echo, between, tail] });
            Session.Execute(new ProjectCommand("Set up", _ => project));
            _endpoints = new EndpointDirectory([_provider]);
            Supervisor = new EngineSupervisor(new EngineSupervisorOptions { AllowTestCommands = true, TestAudio = true }, new ActivityLog());
            _playback = new EnginePlayback(Supervisor, new EnginePlaybackOptions { PlanDirectory = Path.Combine(_files, "plans") });
            Controller = new PlaybackController(Session, _endpoints, ProfileCatalog.Empty, _playback);
            Devices = new PluginDeviceHost(host.Manager, Session, [echo, Sine], Rate, Block);
            Controller.Live.UsePlugins(Devices.InstanceOf);
            Audio = new EngineAudio(Supervisor, Controller, Session, Devices.InstanceOf, options: new EngineAudioOptions { GraphDirectory = Path.Combine(_files, "graphs"), MaxBlockFrames = Block });
            Supervisor.Attach(_audioOff);
        }

        public ProjectSession Session { get; } = new();

        public EngineSupervisor Supervisor { get; }

        public PlaybackController Controller { get; }

        public EngineAudio Audio { get; }

        public Task<AudioStatus> ClosedAudioMeter => _audioOff.ClosedMeter.Task;

        public PluginDeviceHost Devices { get; }

        public TrackId Lead { get; }

        public DeviceInstance Echo { get; }

        public static async Task<Rig> StartAsync(PluginTestHost host, bool transparentTailOnly = false, DeviceInstance? between = null)
        {
            var echo = (await NativePluginTests.ScanAsync(host, "clap"))["Test Echo"];
            var rig = new Rig(host, echo, transparentTailOnly, between);
            rig.Devices.SetAvailable([Sine, echo], new Dictionary<PluginIdentity, string> { [echo] = NativePluginTests.ModulePath("clap") }.ToImmutableDictionary());
            await rig.Devices.SyncAsync(rig.Session.Project, Ct);
            foreach (var device in rig.Session.Project.ChainOf(rig.Lead)!.Devices)
            {
                if (rig.Devices.InstanceOf(device.Id) is { } instance)
                {
                    host.Track(instance);
                }
            }

            // Echo's event output is known once its instance runs.
            var devices = rig.Devices.Extend(DeviceCatalog.BuiltIn);
            Assert.True(LiveRoutePlan.IsRunTimeSource(rig.Echo, devices));
            rig.Controller.UseDevices(devices);
            await rig.Controller.RefreshAsync(Ct);
            await rig.Supervisor.StartAsync();
            Assert.Equal(EngineState.Ready, rig.Supervisor.State);
            rig.Audio.Start(new AudioSettings(true, null, Rate, Block));
            await WaitUntilAsync(() => rig.Audio.IsRunning, Patience, "the engine to open the audio device");
            rig.Audio.Rebuild();
            var described = rig.Audio.DescribedGraph;
            await WaitUntilAsync(() => rig.Audio.PlayingGraph >= described, Patience, $"the engine to play graph {described}");
            Assert.Empty(rig.Audio.GraphProblems);
            rig.Audio.WatchJunctions([.. rig.Session.Project.ChainOf(rig.Lead)!.Devices.Select(d => d.Id.Value)]);
            rig.Controller.Live.Prepare(rig.Lead);
            Assert.True(rig.Controller.Live.RunnerOf(rig.Lead)!.IsRemote);
            return rig;
        }

        public async Task SetEchoBypassedAsync(bool bypassed)
        {
            var project = Session.Project;
            var chain = project.ChainOf(Lead)!;
            Session.Execute(new ProjectCommand("Bypass", _ => project.WithChain(chain with { Devices = [.. chain.Devices.Select(d => d.Id == Echo.Id ? d with { IsBypassed = bypassed } : d)] })));
            await Controller.RefreshAsync(Ct);
            Audio.Rebuild();
            var described = Audio.DescribedGraph;
            await WaitUntilAsync(() => Audio.PlayingGraph >= described, Patience, $"the engine to play graph {described}");
            Controller.Live.Prepare(Lead);
        }

        public string File() => Path.Combine(_files, $"render-{Interlocked.Increment(ref _renders)}.f32");

        public async ValueTask DisposeAsync()
        {
            Audio.Dispose();
            await Controller.DisposeAsync();
            await Supervisor.DisposeAsync();
            _playback.Dispose();
            await Devices.DisposeAsync();
            _endpoints.Dispose();
            _provider.Dispose();
        }
    }

    private sealed class AudioOffObserver : IEngineClient
    {
        private bool _wasOpen;
        private bool _nowOff;

        public TaskCompletionSource<AudioStatus> ClosedMeter { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Connected(IEngineLink link, bool restarted) { }

        public void Received(IEngineLink link, EngineMessage message)
        {
            if (message is AudioDeviceStatus status)
            {
                _wasOpen |= status.State is AudioDeviceState.Running or AudioDeviceState.Fallback;
                _nowOff = _wasOpen && status.State == AudioDeviceState.Off;
            }
            else if (_nowOff && message is AudioStatus meters)
            {
                ClosedMeter.TrySetResult(meters);
            }
        }

        public void Disconnected(IEngineLink link) { }
    }
}
