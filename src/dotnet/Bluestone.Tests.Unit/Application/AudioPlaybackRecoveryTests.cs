using System.Reflection;
using Bluestone.Application.Audio;
using Bluestone.Application.Editing;
using Bluestone.Application.Plugins;
using Bluestone.Application.Sessions;
using Bluestone.Audio;
using Bluestone.Audio.Devices;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Sequencing;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Plugins.Protocol;
using Bluestone.Profiles;
using Bluestone.Signal;
using Bluestone.Signal.Live;

namespace Bluestone.Tests.Unit.Application;

/// <summary>
/// Losing and getting back audio devices, with a fake backend at the C# boundary (a real device cannot be unplugged in a
/// test): the engine falls back to the default output, waits when nothing can be opened, returns to the chosen device,
/// asks plugins for each device's rate, and closes every stream it opened.
/// </summary>
public sealed class AudioPlaybackRecoveryTests : IAsyncDisposable
{
    private readonly EndpointDirectory _endpoints = new([]);
    private readonly ProjectSession _session;
    private readonly PlaybackController _playback;
    private readonly FakeBackend _backend = new();
    private readonly List<AudioFormat> _prepared = [];
    private readonly AudioPlayback _audio;
    private readonly VirtualClock _clock = new();

    public AudioPlaybackRecoveryTests()
    {
        _session = new ProjectSession();
        _playback = new PlaybackController(_session, _endpoints, ProfileCatalog.Empty, _clock, startThread: false);
        _audio = new AudioPlayback(_playback, _session, _ => null, backend: _backend, prepareFormat: Prepare, checkInterval: Timeout.InfiniteTimeSpan, clock: _clock);
    }

    [Fact]
    public async Task SetMixerMeterSettings_DoesNotWaitForRebuild_AndAppliesLatestToCurrentAndFutureGraphs()
    {
        _backend.Devices.Add(Device("built-in", "Speakers", 48_000, isDefault: true));
        Assert.True(_audio.Start(new AudioSettings(true)));

        var gate = (Lock)typeof(AudioPlayback).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_audio)!;
        using var rebuildEntered = new ManualResetEventSlim();
        using var finishRebuild = new ManualResetEventSlim();
        var rebuild = Task.Factory.StartNew(() =>
            {
                lock (gate)
                {
                    rebuildEntered.Set();
                    finishRebuild.Wait(TestContext.Current.CancellationToken);
                }
            },
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        var returnedWhileRebuildHeldTheGate = false;
        var first = new MixerMeterSettings(MixerMeterMode.Vu, -20);
        var latest = new MixerMeterSettings(MixerMeterMode.K14, -24);
        try
        {
            Assert.True(rebuildEntered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            var updates = Task.Factory.StartNew(
                () =>
                {
                    _audio.SetMixerMeterSettings(first);
                    _audio.SetMixerMeterSettings(latest);
                },
                TestContext.Current.CancellationToken,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            returnedWhileRebuildHeldTheGate =
                await Task.WhenAny(updates, Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken)) == updates;
            finishRebuild.Set();
            await rebuild.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await updates.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            finishRebuild.Set();
        }

        Assert.True(returnedWhileRebuildHeldTheGate, "Meter-setting calls must return while a rebuild holds the playback gate.");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (_audio.Graph?.Master.Meter.Settings != latest && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.Equal(latest, _audio.Graph!.Master.Meter.Settings);

        _audio.Stop();
        Assert.True(_audio.Start(new AudioSettings(true)));
        Assert.Equal(latest, _audio.Graph!.Master.Meter.Settings);
    }

    [Fact]
    public async Task Rebuild_UsesOneProjectSnapshotForTheGraphAndTransparentNoteSources()
    {
        var track = Track.Create("Keys");
        var identity = new PluginIdentity("clap", "test", "snapshot-instrument", "Instrument", "Test", PluginKind.Instrument, "1");
        var definition = PluginDeviceHost.DefinitionOf(identity);
        var stageDefinition = new DeviceDefinition
        {
            Id = new DeviceDefinitionId("plugin:test.snapshot-effect"),
            Name = "Snapshot effect",
            Origin = DeviceOrigin.Plugin,
            Consumes = SignalKinds.Events,
            Produces = SignalKinds.Events,
            Handles = EventClass.Notes,
        };
        var devices = DeviceCatalog.BuiltIn.With(definition).With(stageDefinition);
        _playback.UseDevices(devices);
        _session.Execute(ProjectCommands.AddTrack(track));
        var instrument = DeviceInstance.Create(definition.ToReference());
        var stage = DeviceInstance.Create(stageDefinition.ToReference());
        var bypass = BuiltInDevices.CreateTranspose(12) with { IsBypassed = true };
        _session.Execute(DeviceCommands.InsertDevice(track.Id, stage, devices.Lookup));
        _session.Execute(DeviceCommands.InsertDevice(track.Id, bypass, devices.Lookup));
        _session.Execute(DeviceCommands.InsertDevice(track.Id, instrument, devices.Lookup));
        await _playback.RefreshAsync(TestContext.Current.CancellationToken);
        _playback.SetThruTrack(track.Id);
        var prepared = _playback.CaptureAudioGraphSnapshot();
        var preparedProject = prepared.Routing!.Project;
        Assert.Same(_session.Project, preparedProject);
        Assert.Same(devices, prepared.Routing.Devices);
        var expectedJunctions = Assert.Single(prepared.Junctions.Routes).Junctions;
        Assert.Contains(new LiveJunction(preparedProject.ChainOf(track.Id)!.Id.Value, 0), expectedJunctions);
        Assert.Contains(new LiveJunction(stage.Id.Value, 1), expectedJunctions);
        Assert.Contains(new LiveJunction(bypass.Id.Value, 1), expectedJunctions);
        var expectedNoteSources = ProjectAudioGraph.TransparentNoteSources(_session.Project, devices);
        Assert.Contains(bypass.Id.Value, expectedNoteSources.Keys);
        Assert.DoesNotContain(stage.Id.Value, expectedNoteSources.Keys);

        // A graph rebuild must pair the prepared signal graph with the project and catalog it was prepared from.
        _playback.UseDevices(DeviceCatalog.BuiltIn);
        _session.New();
        _backend.Devices.Add(Device("built-in", "Speakers", 48_000, isDefault: true));
        var changedProjectDuringBuild = false;
        using var audio = new AudioPlayback(
            _playback,
            _session,
            _ =>
            {
                if (!changedProjectDuringBuild)
                {
                    changedProjectDuringBuild = true;
                    _session.New();
                }

                return null;
            },
            backend: _backend,
            checkInterval: Timeout.InfiniteTimeSpan,
            clock: _clock);

        Assert.True(audio.Start(new AudioSettings(true)));
        Assert.True(changedProjectDuringBuild);
        var retained = _playback.CaptureAudioGraphSnapshot();
        Assert.Same(prepared.Routing, retained.Routing);
        Assert.True(retained.Junctions.Version > prepared.Junctions.Version);
        Assert.Equal(expectedJunctions, Assert.Single(retained.Junctions.Routes).Junctions);
        var noteSources = (System.Collections.Immutable.ImmutableDictionary<Guid, Guid>)typeof(AudioPlayback)
            .GetField("_noteSources", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(audio)!;

        Assert.Empty(ProjectAudioGraph.TransparentNoteSources(_session.Project, devices));
        Assert.Equal(expectedNoteSources, noteSources);
        Assert.DoesNotContain(stage.Id.Value, noteSources.Keys);
    }

    public async ValueTask DisposeAsync()
    {
        _audio.Dispose();
        await _playback.DisposeAsync();
        _endpoints.Dispose();
        Assert.All(_backend.Opened, o => Assert.Equal(1, o.Disposals));
    }

    private Task Prepare(AudioFormat format)
    {
        _prepared.Add(format);
        return Task.CompletedTask;
    }

    private static AudioDeviceInfo Device(string id, string name, int rate, bool isDefault = false) =>
        new(id, name, "Test", isDefault, rate, 2, [rate], [2], 64, 4096);

    [Fact]
    public void ALostDevice_FallsBackToTheDefault_AndAudioReturnsToItWhenItIsBack()
    {
        var usb = Device("usb", "USB interface", 44_100);
        _backend.Devices.AddRange([Device("built-in", "Speakers", 48_000, isDefault: true), usb]);
        Assert.True(_audio.Start(new AudioSettings(true, "usb")));
        Assert.Equal((44_100, false), (_audio.Engine!.SampleRate, _audio.IsOnFallback));

        _backend.Devices.Remove(usb);
        _backend.Opened[0].Failed = true;
        _audio.CheckDevice();

        Assert.Equal(1, _backend.Opened[0].Disposals);
        Assert.Equal("built-in", _backend.Opened[1].Device);
        Assert.True(_audio.IsRunning);
        Assert.True(_audio.IsOnFallback);
        Assert.Equal(48_000, _audio.Engine!.SampleRate);
        Assert.StartsWith("USB interface is not available", _audio.Problem, StringComparison.Ordinal);

        // Still gone: nothing changes.
        _audio.CheckDevice();
        Assert.Equal(2, _backend.Opened.Count);

        _backend.Devices.Add(usb);
        _audio.CheckDevice();

        Assert.Equal(1, _backend.Opened[1].Disposals);
        Assert.Equal("usb", _backend.Opened[2].Device);
        Assert.False(_audio.IsOnFallback);
        Assert.Null(_audio.Problem);
        Assert.Equal(44_100, _audio.Engine!.SampleRate);
        Assert.Equal([44_100, 48_000, 44_100], _prepared.Select(f => f.SampleRate));

        // The engine renders one block per device callback, and plugins are prepared for it.
        Assert.Equal(960, _audio.Engine!.BlockFrames);
        Assert.All(_prepared, f => Assert.Equal(960, f.BlockFrames));
    }

    [Fact]
    public void WithNothingToOpen_AudioWaits_AndStartsWhenADeviceAppears()
    {
        Assert.False(_audio.Start(new AudioSettings(true)));
        Assert.True(_audio.IsWaitingForDevice);
        Assert.Contains("starts by itself", _audio.Problem, StringComparison.Ordinal);
        var attempts = _backend.Attempts;

        _audio.CheckDevice();
        Assert.Equal(attempts, _backend.Attempts);

        _backend.Devices.Add(Device("built-in", "Speakers", 48_000, isDefault: true));
        _audio.CheckDevice();

        Assert.True(_audio.IsRunning);
        Assert.False(_audio.IsWaitingForDevice);
        Assert.Null(_audio.Problem);
    }

    [Fact]
    public void ASIOOpenFailure_FallsBackToWASAPI()
    {
        _backend.Devices.Add(new AudioDeviceInfo("speakers", "Speakers", "WASAPI", true, 48_000, 2, [48_000], [2], 64, 4096));

        Assert.True(_audio.Start(new AudioSettings(true) { Host = "ASIO" }));

        Assert.Equal("ASIO", _backend.Requests[0].Host);
        Assert.Equal("WASAPI", _backend.Requests[^1].Host);
        Assert.True(_audio.IsOnFallback);
        Assert.Contains("Playing through WASAPI", _audio.Problem, StringComparison.Ordinal);

        var attempts = _backend.Attempts;
        _audio.CheckDevice();
        Assert.Equal(attempts, _backend.Attempts);
    }

    [Fact]
    public void ASIOWithoutADevice_UsesTheBoundedRetryInterval()
    {
        Assert.False(_audio.Start(new AudioSettings(true) { Host = "ASIO" }));
        var lists = _backend.ListCalls;
        var attempts = _backend.Attempts;

        _audio.CheckDevice();

        Assert.Equal(lists, _backend.ListCalls);
        Assert.Equal(attempts, _backend.Attempts);
        _clock.Advance(TimeSpan.FromSeconds(5));
        _audio.CheckDevice();
        Assert.Equal(lists + 2, _backend.ListCalls);
        Assert.Equal(attempts, _backend.Attempts);
        _audio.CheckDevice();
        Assert.Equal(lists + 2, _backend.ListCalls);

        _backend.Devices.Add(new AudioDeviceInfo("asio-device", "Interface", "ASIO", false, 48_000, 2, [48_000], [2], 1024, 1024));
        _clock.Advance(TimeSpan.FromSeconds(5));
        _audio.CheckDevice();

        Assert.True(_audio.IsRunning);
        Assert.Equal("ASIO", _backend.Requests[^1].Host);
    }

    [Fact]
    public void ASIOWaiting_OpensWASAPIWhenItAppears()
    {
        Assert.False(_audio.Start(new AudioSettings(true) { Host = "ASIO" }));
        var attempts = _backend.Attempts;

        _clock.Advance(TimeSpan.FromSeconds(5));
        _backend.Devices.Add(new AudioDeviceInfo("speakers", "Speakers", "WASAPI", true, 48_000, 2, [48_000], [2], 64, 4096));
        _audio.CheckDevice();

        Assert.True(_audio.IsRunning);
        Assert.True(_audio.IsOnFallback);
        Assert.Equal("WASAPI", _backend.Requests[^1].Host);
        Assert.True(_backend.Attempts > attempts);
    }

    [Fact]
    public void ASIOFallback_DoesNotReopenWASAPIUntilTheASIODeviceReturns()
    {
        _backend.Devices.Add(new AudioDeviceInfo("speakers", "Speakers", "WASAPI", true, 48_000, 2, [48_000], [2], 64, 4096));
        Assert.True(_audio.Start(new AudioSettings(true) { Host = "ASIO" }));
        var attempts = _backend.Attempts;

        _audio.CheckDevice();

        Assert.Equal(attempts, _backend.Attempts);
        Assert.True(_audio.IsOnFallback);
        _backend.Devices.Add(new AudioDeviceInfo("asio-device", "Interface", "ASIO", false, 48_000, 2, [48_000], [2], 1024, 1024));
        _audio.CheckDevice();

        Assert.Equal(attempts, _backend.Attempts);
        _clock.Advance(TimeSpan.FromSeconds(5));
        _audio.CheckDevice();
        Assert.Equal("ASIO", _backend.Requests[^1].Host);
        Assert.False(_audio.IsOnFallback);
        var requests = _backend.Requests.Count;
        var opens = _backend.Attempts;
        _clock.Advance(TimeSpan.FromSeconds(10));
        _audio.CheckDevice();

        Assert.Equal(requests, _backend.Requests.Count);
        Assert.Equal(opens, _backend.Attempts);
    }

    [Fact]
    public void ASIODefaultDevice_ReturnsFromWASAPIFallbackWhenTheDriverAppears()
    {
        var asio = new AudioDeviceInfo("asio", "Interface", "ASIO", true, 48_000, 2, [48_000], [2], 1024, 1024);
        _backend.Devices.Add(new AudioDeviceInfo("speakers", "Speakers", "WASAPI", true, 48_000, 2, [48_000], [2], 64, 4096));
        Assert.True(_audio.Start(new AudioSettings(true) { Host = "ASIO" }));
        Assert.True(_audio.IsOnFallback);

        _backend.Devices.Add(asio);
        _clock.Advance(TimeSpan.FromSeconds(5));
        _audio.CheckDevice();

        Assert.False(_audio.IsOnFallback);
        Assert.Equal("asio", _backend.Opened[^1].Device);
        Assert.Equal("ASIO", _backend.Requests[^1].Host);
        var requests = _backend.Requests.Count;
        _clock.Advance(TimeSpan.FromSeconds(10));
        _audio.CheckDevice();
        Assert.Equal(requests, _backend.Requests.Count);
    }

    [Fact]
    public void MissingASIODevice_UsesTheASIODefaultAndWaitsBeforeRetrying()
    {
        _backend.Devices.Add(new AudioDeviceInfo("speakers", "Speakers", "WASAPI", true, 48_000, 2, [48_000], [2], 64, 4096));

        Assert.True(_audio.Start(new AudioSettings(true, "missing-asio-device") { Host = "ASIO" }));

        Assert.True(_audio.IsOnFallback);
        Assert.Equal("WASAPI", _backend.Requests[^1].Host);
        Assert.Null(_backend.Requests[^1].DeviceId);
        Assert.Contains("Playing through WASAPI", _audio.Problem, StringComparison.Ordinal);
        var attempts = _backend.Attempts;

        _audio.CheckDevice();
        Assert.Equal(attempts, _backend.Attempts);
    }

    [Fact]
    public void FailedASIORetryAndWASAPIStarts_WaitWithoutReportingFallbackPlayback()
    {
        _backend.Devices.Add(new AudioDeviceInfo("speakers", "Speakers", "WASAPI", true, 48_000, 2, [48_000], [2], 64, 4096));
        Assert.True(_audio.Start(new AudioSettings(true, "asio-device") { Host = "ASIO" }));
        Assert.True(_audio.IsOnFallback);

        _backend.Devices.Add(new AudioDeviceInfo("asio-device", "Interface", "ASIO", true, 48_000, 2, [48_000], [2], 1024, 1024));
        _backend.StartFailHost = "*";
        _clock.Advance(TimeSpan.FromSeconds(5));
        _audio.CheckDevice();

        Assert.False(_audio.IsRunning);
        Assert.False(_audio.IsOnFallback);
        Assert.True(_audio.IsWaitingForDevice);
    }

    [Fact]
    public void ASIOStartFailure_RestoresTheWASAPIFallback()
    {
        _backend.Devices.Add(new AudioDeviceInfo("speakers", "Speakers", "WASAPI", true, 48_000, 2, [48_000], [2], 64, 4096));
        Assert.True(_audio.Start(new AudioSettings(true, "asio-device") { Host = "ASIO" }));
        Assert.True(_audio.IsOnFallback);

        _backend.Devices.Add(new AudioDeviceInfo("asio-device", "Interface", "ASIO", true, 48_000, 2, [48_000], [2], 1024, 1024));
        _backend.StartFailHost = "ASIO";
        _clock.Advance(TimeSpan.FromSeconds(5));
        _audio.CheckDevice();

        Assert.True(_audio.IsRunning);
        Assert.True(_audio.IsOnFallback);
        Assert.Equal("WASAPI", _backend.Requests[^1].Host);
    }

    [Fact]
    public void LosingTheOnlyDevice_StopsCleanly_AndWaits()
    {
        var speakers = Device("built-in", "Speakers", 48_000, isDefault: true);
        _backend.Devices.Add(speakers);
        _audio.Start(new AudioSettings(true));

        _backend.Devices.Clear();
        _backend.Opened[0].Failed = true;
        _audio.CheckDevice();

        Assert.False(_audio.IsRunning);
        Assert.Null(_audio.Engine);
        Assert.True(_audio.IsWaitingForDevice);
        Assert.StartsWith("The system default output stopped", _audio.Problem, StringComparison.Ordinal);

        _backend.Devices.Add(speakers);
        _audio.CheckDevice();
        Assert.True(_audio.IsRunning);
    }

    [Fact]
    public void Stop_WhileWaiting_StopsWaiting()
    {
        _audio.Start(new AudioSettings(true));

        _audio.Stop();
        _backend.Devices.Add(Device("built-in", "Speakers", 48_000, isDefault: true));
        _audio.CheckDevice();

        Assert.False(_audio.IsRunning);
        Assert.False(_audio.IsWaitingForDevice);
        Assert.Empty(_backend.Opened);
    }

    [Fact]
    public void ChoosingAnotherDevice_WhileOnTheFallback_OpensIt()
    {
        _backend.Devices.AddRange([Device("built-in", "Speakers", 48_000, isDefault: true), Device("headset", "Headset", 32_000)]);
        _audio.Start(new AudioSettings(true, "gone"));
        Assert.True(_audio.IsOnFallback);

        Assert.True(_audio.Start(new AudioSettings(true, "headset")));

        Assert.False(_audio.IsOnFallback);
        Assert.Equal("headset", _backend.Opened[^1].Device);
        Assert.Equal(32_000, _audio.Engine!.SampleRate);
    }

    [Fact]
    public void LiveInput_ShrinksTheQueue_UntilItHasBeenQuietForTheHoldTime()
    {
        _backend.Devices.Add(Device("built-in", "Speakers", 48_000, isDefault: true));
        _audio.Start(new AudioSettings(true, QueuedFrames: 1024, LiveQueuedFrames: 256));
        var output = _backend.Opened[^1];
        Assert.Equal(1024, output.QueuedFrames);

        _audio.OnLiveInput();
        Assert.Equal(256, output.QueuedFrames);
        Assert.True(_audio.IsLiveQueue);

        _clock.Advance(AudioPlayback.LiveHold / 2);
        _audio.OnLiveInput();
        _clock.Advance(AudioPlayback.LiveHold / 2);
        _audio.CheckLiveQueue();
        Assert.Equal(256, output.QueuedFrames);

        _clock.Advance(AudioPlayback.LiveHold);
        _audio.CheckLiveQueue();
        Assert.Equal(1024, output.QueuedFrames);
        Assert.False(_audio.IsLiveQueue);
    }

    [Theory]
    [InlineData(0, 1024)]
    [InlineData(2048, 1024)]
    public void ALiveQueueThatIsOffOrNotSmaller_LeavesThePlaybackQueue(int live, int expected)
    {
        _backend.Devices.Add(Device("built-in", "Speakers", 48_000, isDefault: true));
        _audio.Start(new AudioSettings(true, QueuedFrames: 1024, LiveQueuedFrames: live));

        _audio.OnLiveInput();

        Assert.Equal(expected, _backend.Opened[^1].QueuedFrames);
        Assert.False(_audio.IsLiveQueue);
    }

    internal sealed class FakeBackend : IAudioBackend
    {
        public List<AudioDeviceInfo> Devices { get; } = [];

        public List<FakeOutput> Opened { get; } = [];

        public List<AudioStreamRequest> Requests { get; } = [];

        public int Attempts { get; private set; }

        public int ListCalls { get; private set; }

        public string? StartFailHost { get; set; }

        public IReadOnlyList<AudioDeviceInfo> ListDevices()
        {
            ListCalls++;
            return [.. Devices];
        }

        public IAudioOutput Open(IAudioRenderer renderer, AudioStreamRequest request)
        {
            Attempts++;
            Requests.Add(request);
            var hostDevices = Devices.Where(d => request.Host is null || d.Host == request.Host).ToArray();
            var device = request.DeviceId is null
                ? hostDevices.FirstOrDefault(d => d.IsDefault) ?? hostDevices.FirstOrDefault()
                : hostDevices.FirstOrDefault(d => d.Id == request.DeviceId);
            if (device is null)
            {
                throw new AudioDeviceException("The device is not connected.");
            }

            var output = new FakeOutput(device.Id, device.DefaultSampleRate)
            {
                QueuedFrames = request.QueuedFrames,
                StartFails = StartFailHost is not null && (StartFailHost == "*" || StartFailHost == request.Host),
            };
            Opened.Add(output);
            return output;
        }
    }

    internal sealed class FakeOutput(string device, int rate) : IAudioOutput
    {
        public string Device => device;

        public bool Failed { get; set; }

        public int Disposals { get; private set; }

        public bool StartFails { get; set; }

        public long Discontinuities { get; set; }

        public AudioCallbackThreadPolicy CallbackThreadPolicy { get; set; }

        public int SampleRate => rate;

        public int Channels => 2;

        public int QueuedFrames { get; set; }

        public void SetQueuedFrames(int frames) => QueuedFrames = frames;

        public string? RenderThreadPolicy => null;

        public AudioStreamStatus Status => Disposals > 0
            ? throw new ObjectDisposedException(nameof(FakeOutput))
            : new AudioStreamStatus(Failed ? AudioStreamState.Failed : AudioStreamState.Running, rate, 2, 256, 256, 256, 256, 0, 0, 0, Discontinuities, 0, TimeSpan.Zero, Failed ? AudioStreamError.DeviceNotAvailable : AudioStreamError.None, 0, TimeSpan.Zero, TimeSpan.Zero, 0, 0, 0, 0)
            {
                DeviceBufferFrames = 960,
                CallbackThreadPolicy = CallbackThreadPolicy,
            };

        public void Start()
        {
            if (StartFails)
            {
                throw new AudioDeviceException("The device refused to start.");
            }
        }

        public void Dispose() => Disposals++;
    }
}
