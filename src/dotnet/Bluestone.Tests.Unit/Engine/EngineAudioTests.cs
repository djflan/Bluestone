using System.Collections.Immutable;
using Bluestone.Application.Audio;
using Bluestone.Application.Engine;
using Bluestone.Application.Live;
using Bluestone.Application.Sessions;
using Bluestone.Application.Status;
using Bluestone.Audio;
using Bluestone.Domain.Mixing;
using Bluestone.Engine.Protocol;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Presentation;
using Bluestone.Profiles;

namespace Bluestone.Tests.Unit.Engine;

/// <summary>
/// Bluestone's side of audio in the engine (ADR 0044, migration step 6): the settings go to every (re)connected engine,
/// the device's state, meters, and figures it reports are mirrored, graphs are described for the stream it opened, and
/// their files are deleted once the engine has moved past them.
/// </summary>
public sealed class EngineAudioTests : IAsyncDisposable
{
    private readonly string _graphs = Path.Combine(AppContext.BaseDirectory, "engine-graphs", Guid.NewGuid().ToString("N"));
    private readonly EngineSupervisor _supervisor = new(new EngineSupervisorOptions(), new ActivityLog());
    private readonly LoopbackMidiProvider _provider = new(new VirtualClock(TimeSpan.FromSeconds(1)));
    private readonly EndpointDirectory _endpoints;
    private readonly PlaybackController _playback;
    private readonly ProjectSession _session = new();
    private readonly EngineAudio _audio;

    public EngineAudioTests()
    {
        _endpoints = new EndpointDirectory([_provider]);
        _playback = new PlaybackController(_session, _endpoints, ProfileCatalog.Empty, new VirtualClock(TimeSpan.FromSeconds(1)), startThread: false);
        _audio = new EngineAudio(_supervisor, _playback, _session, _ => null, options: new EngineAudioOptions { GraphDirectory = _graphs });
    }

    private IEngineClient Client => _audio;

    [Fact]
    public void AudioStatus_ExposesNearestRankP999InternallyForAnyNonemptyWindow()
    {
        var link = new RecordingLink();
        Client.Connected(link, restarted: false);
        var status = new AudioStatus(default, [], default,
            new LiveLatencySpec(1500, 500, 1, 1000, 0) { P999 = 999, P999Samples = 3 });

        Client.Received(link, status);

        Assert.Equal((TimeSpan.FromTicks(999), 3), _audio.LiveLatencyP999);
        Assert.Equal(new LiveLatency(1500, TimeSpan.FromTicks(500), TimeSpan.FromTicks(1), TimeSpan.FromTicks(1000)), _audio.LiveLatency);

        Client.Received(link, status with { Live = status.Live with { P999Samples = 0 } });
        Assert.Equal(((TimeSpan?)null, 0), _audio.LiveLatencyP999);
    }

    [Fact]
    public void BeginLiveLatencyMeasurement_SendsWindowResetWithoutChangingPublicLiveLatency()
    {
        var link = new RecordingLink();
        Client.Connected(link, restarted: false);
        Client.Received(link, new AudioStatus(default, [], default, new LiveLatencySpec(2, 20, 10, 30, 0)
        {
            P999 = 30,
            P999Samples = 2,
        }));

        Assert.True(_audio.BeginLiveLatencyMeasurement());
        Assert.IsType<ResetLiveLatencyWindow>(Assert.Single(link.Sent));
        Assert.Equal(new LiveLatency(2, TimeSpan.FromTicks(20), TimeSpan.FromTicks(10), TimeSpan.FromTicks(30)), _audio.LiveLatency);
    }

    [Fact]
    public async Task LiveModelCapture_WaitsForAcknowledgedBoundaryAndReturnsTheExactBoundedResult()
    {
        var link = new RecordingLink();
        Client.Connected(link, restarted: false);
        var starting = _audio.BeginLiveModelCaptureAsync(TestContext.Current.CancellationToken);
        var begin = Assert.IsType<BeginLiveModelCapture>(Assert.Single(link.Sent));

        Client.Received(link, new LiveModelCaptureStarted(begin.Id, null));
        var id = await starting;
        Assert.Equal(begin.Id, id);

        var ending = _audio.EndLiveModelCaptureAsync(id, TestContext.Current.CancellationToken);
        var end = Assert.IsType<EndLiveModelCapture>(link.Sent[^1]);
        Assert.Equal(id, end.Id);
        var samples = ImmutableArray.Create(new LiveModelSample(101, 202), new LiveModelSample(303, 404));
        Client.Received(link, new LiveModelCaptureResult(id, samples, 5, null));

        var result = await ending;
        Assert.Equal(samples, result.Samples);
        Assert.Equal(5, result.Overflow);
    }

    [Fact]
    public async Task LiveModelCapture_RejectsOverlapAndRecoversAfterAnEngineProblem()
    {
        var link = new RecordingLink();
        Client.Connected(link, restarted: false);
        var starting = _audio.BeginLiveModelCaptureAsync(TestContext.Current.CancellationToken);
        var begin = Assert.IsType<BeginLiveModelCapture>(Assert.Single(link.Sent));
        Client.Received(link, new LiveModelCaptureStarted(begin.Id, null));
        var id = await starting;

        await Assert.ThrowsAsync<InvalidOperationException>(() => _audio.BeginLiveModelCaptureAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _audio.EndLiveModelCaptureAsync(id + 1, TestContext.Current.CancellationToken));

        var ending = _audio.EndLiveModelCaptureAsync(id, TestContext.Current.CancellationToken);
        Client.Received(link, new LiveModelCaptureResult(id, [], 0, "capture stopped"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ending);

        var retry = _audio.BeginLiveModelCaptureAsync(TestContext.Current.CancellationToken);
        var retryMessage = Assert.IsType<BeginLiveModelCapture>(link.Sent[^1]);
        Client.Received(link, new LiveModelCaptureStarted(retryMessage.Id, null));
        Assert.Equal(retryMessage.Id, await retry);
    }

    [Fact]
    public async Task LiveModelCapture_FailsPendingRequestsWhenTheEngineDisconnects()
    {
        var link = new RecordingLink();
        Client.Connected(link, restarted: false);
        var starting = _audio.BeginLiveModelCaptureAsync(TestContext.Current.CancellationToken);

        Client.Disconnected(link);

        await Assert.ThrowsAsync<InvalidOperationException>(() => starting);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _audio.BeginLiveModelCaptureAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task LiveModelCapture_CancellationQueuesCleanupBeforeTheNextWindow()
    {
        var link = new RecordingLink();
        Client.Connected(link, restarted: false);
        using var cancellation = new CancellationTokenSource();
        var starting = _audio.BeginLiveModelCaptureAsync(cancellation.Token);
        var begin = Assert.IsType<BeginLiveModelCapture>(Assert.Single(link.Sent));

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting);
        var end = Assert.IsType<EndLiveModelCapture>(link.Sent[^1]);
        Assert.Equal(begin.Id, end.Id);
        Client.Received(link, new LiveModelCaptureStarted(begin.Id, null));
        Client.Received(link, new LiveModelCaptureResult(begin.Id, [], 0, null));

        var retry = _audio.BeginLiveModelCaptureAsync(TestContext.Current.CancellationToken);
        var retryMessage = Assert.IsType<BeginLiveModelCapture>(link.Sent[^1]);
        Client.Received(link, new LiveModelCaptureStarted(retryMessage.Id, null));
        Assert.Equal(retryMessage.Id, await retry);
    }

    public async ValueTask DisposeAsync()
    {
        _audio.Dispose();
        await _playback.DisposeAsync();
        await _supervisor.DisposeAsync();
        _endpoints.Dispose();
        _provider.Dispose();
        if (Directory.Exists(_graphs))
        {
            Directory.Delete(_graphs, recursive: true);
        }
    }

    [Fact]
    public void Start_SendsTheSettings_WithTheEnginesOwnRenderAheadQueue_AndMirrorsTheDeviceTheEngineOpened()
    {
        var link = new RecordingLink();
        Client.Connected(link, restarted: false);

        Assert.False(_audio.Start(new AudioSettings(true, "studio", 48_000, 128, QueuedFrames: 1024) { EngineQueuedFrames = 0, Host = "ASIO" }));
        var sent = Assert.IsType<SetAudio>(Assert.Single(link.Sent));
        Assert.Equal(new SetAudio(sent.Request, true, "studio", 48_000, 128, 0, AudioBlockSize.DefaultMaximum, false, Host: "ASIO"), sent);
        Assert.True(_audio.IsStarting);
        Assert.False(_audio.IsWaitingForDevice);
        Assert.True(_audio.RendersInEngine);

        Client.Received(link, new AudioDeviceStatus(sent.Request, AudioDeviceState.Running, null, 48_000, 2, 128, 0, null, DeviceBufferFrames: 128));

        Assert.False(_audio.IsStarting);
        Assert.True(_audio.IsRunning);
        Assert.False(_audio.IsWaitingForDevice);
        Assert.Equal(new AudioStreamInfo(48_000, 2, 128, 0, null, 0) { DeviceBufferFrames = 128 }, _audio.Stream);
        Assert.Null(_audio.Problem);

        _audio.TestTone = true;
        Assert.True(Assert.IsType<SetAudio>(link.Sent[^1]).TestTone);

        _audio.Stop();
        Assert.False(Assert.IsType<SetAudio>(link.Sent[^1]).Enabled);
        Assert.False(_audio.IsWaitingForDevice);
    }

    [Fact]
    public void Start_ReturnsAtOnce_WhenTheEngineNeverAnswers_AndReportsStartingUntilItDoes()
    {
        var link = new RecordingLink();
        Client.Connected(link, restarted: false);
        var changes = 0;
        _audio.Changed += (_, _) => changes++;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var started = _audio.Start(new AudioSettings(true));
        watch.Stop();

        Assert.False(started);
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(250), $"Start took {watch.Elapsed.TotalMilliseconds:0} ms.");
        Assert.True(_audio.IsStarting);
        Assert.False(_audio.IsRunning);
        Assert.False(_audio.IsWaitingForDevice);
        Assert.Equal(1, changes);
        Assert.Empty(link.Sent.OfType<LoadAudioGraph>());

        // An answer to an earlier request does not end the start.
        Client.Received(link, new AudioDeviceStatus(0, AudioDeviceState.Off, null, 0, 0, 0, 0, null));
        Assert.True(_audio.IsStarting);
        Assert.Equal(1, changes);

        Client.Received(link, new AudioDeviceStatus(link.Sent.OfType<SetAudio>().Last().Request, AudioDeviceState.Waiting, "No device.", 0, 0, 0, 0, null));
        Assert.False(_audio.IsStarting);
        Assert.True(_audio.IsWaitingForDevice);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void AudioSettings_CanCancelAnEngineStartBeforeItAnswers()
    {
        var link = new RecordingLink();
        Client.Connected(link, restarted: false);
        var store = new AudioSettingsStore(Path.Combine(_graphs, "audio-settings.json"));
        var settings = new AudioViewModel(_audio, store, new ImmediateDispatcher(), () => []);
        settings.StartIfEnabled();

        Assert.True(_audio.IsStarting);
        Assert.True(settings.CanStopAudio);
        var start = Assert.IsType<SetAudio>(link.Sent[^1]);
        settings.StopCommand.Execute(null);

        var stop = Assert.IsType<SetAudio>(link.Sent[^1]);
        Assert.False(stop.Enabled);
        Assert.False(settings.CanStopAudio);
        Assert.False(store.Load().Enabled);
        Client.Received(link, new AudioDeviceStatus(start.Request, AudioDeviceState.Running, null, 48_000, 2, 256, 0, null));
        Assert.False(_audio.IsRunning);
        Assert.False(settings.CanStopAudio);
        Assert.Equal("Audio is off.", settings.Status);
        Client.Received(link, new AudioDeviceStatus(stop.Request, AudioDeviceState.Off, null, 0, 0, 0, 0, null));
        Assert.False(settings.CanStopAudio);
        Client.Disconnected(link);
        var restarted = new RecordingLink();
        Client.Connected(restarted, restarted: true);
        Assert.Empty(restarted.Sent.OfType<SetAudio>());
    }

    [Fact]
    public void AFallbackOrAWait_IsReportedAsTheEngineSaysIt()
    {
        var link = new RecordingLink();
        Client.Connected(link, restarted: false);
        _audio.Start(new AudioSettings(true, "studio"));

        Client.Received(link, new AudioDeviceStatus(1, AudioDeviceState.Fallback, "Studio is not available.", 44_100, 2, 256, 0, null));
        Assert.True(_audio.IsRunning);
        Assert.True(_audio.IsOnFallback);
        Assert.Equal("Studio is not available.", _audio.Problem);

        Client.Received(link, new AudioDeviceStatus(1, AudioDeviceState.Waiting, "No device.", 0, 0, 0, 0, null));
        Assert.False(_audio.IsRunning);
        Assert.True(_audio.IsWaitingForDevice);
        Assert.Null(_audio.Stream);
    }

    [Fact]
    public void Meters_AndFigures_AreReadFromTheEnginesLastReport()
    {
        var link = new RecordingLink();
        var channel = MixerChannelId.New();
        Client.Connected(link, restarted: false);
        _audio.Start(new AudioSettings(true));
        Assert.Null(_audio.MeterOf(null));

        Client.Received(link, new AudioDeviceStatus(1, AudioDeviceState.Running, null, 48_000, 2, 256, 0, null));
        Client.Received(link, new AudioStatus(new MeterSpec(0.5f, 0.25f, 0.1f, 0.05f), [new StripMeter(channel.Value, new MeterSpec(1, 0, 0.5f, 0))], new AudioCounters(100, 2, 0, 1, 0, 0, 5000, 70_000, 3, 512)));

        Assert.Equal(0.5f, _audio.MeterOf(null)!.Value.PeakLeft);
        Assert.Equal(1f, _audio.MeterOf(channel)!.Value.PeakLeft);
        Assert.Null(_audio.MeterOf(MixerChannelId.New()));
        var telemetry = _audio.Telemetry!.Value;
        Assert.Equal((100L, 2L, 3L), (telemetry.Callbacks, telemetry.Xruns, telemetry.PluginFailedBlocks));
        Assert.Equal(TimeSpan.FromTicks(70_000), telemetry.OutputLatency);

        // Reports from an engine that has gone are ignored, and meters go with it.
        Client.Disconnected(link);
        Client.Received(link, new AudioStatus(new MeterSpec(0.9f, 0, 0, 0), [], default));
        Assert.Null(_audio.MeterOf(null));
        Assert.False(_audio.IsRunning);
    }

    [Fact]
    public async Task AGraph_IsDescribedForTheOpenStream_AndItsFileIsDeletedOnceANewerOneIsLoaded()
    {
        var link = new RecordingLink();
        Client.Connected(link, restarted: false);
        _audio.Start(new AudioSettings(true));

        // Nothing is described before the engine says which stream is open.
        _audio.Rebuild();
        Assert.Empty(link.Sent.OfType<LoadAudioGraph>());

        Client.Received(link, new AudioDeviceStatus(1, AudioDeviceState.Running, null, 44_100, 2, 128, 0, null));
        await WaitUntilAsync(() => link.Sent.OfType<LoadAudioGraph>().Any());
        var first = link.Sent.OfType<LoadAudioGraph>().Single();
        Assert.Equal((44_100, 128), (first.SampleRate, first.BlockFrames));
        Assert.True(File.Exists(first.Path));

        _audio.Rebuild();
        var second = link.Sent.OfType<LoadAudioGraph>().Last();
        Assert.True(second.GraphId > first.GraphId);
        Client.Received(link, new AudioGraphLoaded(second.GraphId, true, 256, ["Vocal: tone.wav could not be opened."]));

        Assert.False(File.Exists(first.Path));
        Assert.True(File.Exists(second.Path));
        Assert.Equal(256, _audio.Stream!.LatencyFrames);
        Assert.Contains("Vocal: tone.wav could not be opened.", _audio.GraphProblems);
    }

    [Fact]
    public void EachMetersLastOver_IsReadFromTheEnginesReport()
    {
        var link = new RecordingLink();
        var channel = MixerChannelId.New();
        var junction = Guid.NewGuid();
        Client.Connected(link, restarted: false);
        _audio.WatchJunctions([junction]);
        _audio.Start(new AudioSettings(true));
        Client.Received(link, new AudioDeviceStatus(1, AudioDeviceState.Running, null, 48_000, 2, 256, 0, null));
        Client.Received(link, new AudioStatus(new MeterSpec(1.5f, 0, 0, 0) { LastOverTimestamp = 11 }, [new StripMeter(channel.Value, new MeterSpec(1.5f, 0, 0, 0) { LastOverTimestamp = 22 })], default)
        {
            Junctions = [new StripMeter(junction, new MeterSpec(1.5f, 0, 0, 0) { LastOverTimestamp = 33 })],
        });

        Assert.Equal(11, _audio.MeterOf(null)!.Value.LastOverTimestamp);
        Assert.Equal(11, _audio.MixerMeterOf(null)!.Value.PeakRms.LastOverTimestamp);
        Assert.Equal(22, _audio.MeterOf(channel)!.Value.LastOverTimestamp);
        Assert.Equal(33, _audio.JunctionMeterOf(junction)!.Value.LastOverTimestamp);
    }

    [Fact]
    public void WatchedJunctions_AreSent_ResentToARestartedEngine_AndTheirMetersRead()
    {
        var first = new RecordingLink();
        var junction = Guid.NewGuid();
        Client.Connected(first, restarted: false);
        _audio.WatchJunctions([junction, junction]);
        Assert.Equal([junction], Assert.IsType<WatchJunctions>(Assert.Single(first.Sent)).Keys);

        _audio.Start(new AudioSettings(true));
        Client.Received(first, new AudioDeviceStatus(1, AudioDeviceState.Running, null, 48_000, 2, 256, 0, null));
        Client.Received(first, new AudioStatus(default, [], default) { Junctions = [new StripMeter(junction, new MeterSpec(0.5f, 0.25f, 0, 0))] });
        Assert.Equal(0.5f, _audio.JunctionMeterOf(junction)!.Value.PeakLeft);
        Assert.Null(_audio.JunctionMeterOf(Guid.NewGuid()));

        // Unwatched, its last reading is not shown, even before (or if) a newer status arrives; watched again, it is.
        _audio.WatchJunctions([]);
        Assert.Null(_audio.JunctionMeterOf(junction));
        Client.Received(first, new AudioStatus(default, [], default) { Junctions = [new StripMeter(junction, new MeterSpec(0.5f, 0.25f, 0, 0))] });
        Assert.Null(_audio.JunctionMeterOf(junction));
        _audio.WatchJunctions([junction]);
        Assert.Equal(0.5f, _audio.JunctionMeterOf(junction)!.Value.PeakLeft);

        Client.Disconnected(first);
        Assert.Null(_audio.JunctionMeterOf(junction));
        var second = new RecordingLink();
        Client.Connected(second, restarted: true);
        Assert.Equal([junction], Assert.IsType<WatchJunctions>(second.Sent[0]).Keys);
    }

    [Fact]
    public async Task ARestartedEngine_IsSentTheSettingsAgain_AndTheGraphFollowsTheStreamItOpens()
    {
        var first = new RecordingLink();
        Client.Connected(first, restarted: false);
        _audio.Start(new AudioSettings(true, "studio"));
        Client.Received(first, new AudioDeviceStatus(1, AudioDeviceState.Running, null, 48_000, 2, 256, 0, null));
        await WaitUntilAsync(() => first.Sent.OfType<LoadAudioGraph>().Any());

        Client.Disconnected(first);
        Assert.False(_audio.IsRunning);
        Assert.True(_audio.IsWaitingForDevice);
        Assert.NotNull(_audio.Problem);

        var second = new RecordingLink();
        Client.Connected(second, restarted: true);
        var resent = Assert.IsType<SetAudio>(Assert.Single(second.Sent));
        Assert.Equal("studio", resent.DeviceId);
        Client.Received(second, new AudioDeviceStatus(resent.Request, AudioDeviceState.Running, null, 48_000, 2, 256, 0, null));
        await WaitUntilAsync(() => second.Sent.OfType<LoadAudioGraph>().Any());
        Assert.True(_audio.IsRunning);
    }

    [Fact]
    public async Task ItIsReady_WhenAudioIsOff_OrTheDeviceIsOpenAndTheEngineAppliedItsGraph_OrNoDeviceCanOpen()
    {
        var ct = TestContext.Current.CancellationToken;
        var shortWait = TimeSpan.FromMilliseconds(30);
        Assert.True(await _audio.WhenReadyAsync(shortWait, ct));

        var first = new RecordingLink();
        Client.Connected(first, restarted: false);
        _audio.Start(new AudioSettings(true));
        Assert.False(await _audio.WhenReadyAsync(shortWait, ct));

        // The device is open, but the graph for it has not been answered: playback would start ahead of the audio.
        Client.Received(first, new AudioDeviceStatus(1, AudioDeviceState.Running, null, 48_000, 2, 128, 0, null));
        await WaitUntilAsync(() => first.Sent.OfType<LoadAudioGraph>().Any());
        Assert.False(await _audio.WhenReadyAsync(shortWait, ct));
        Client.Received(first, new AudioGraphLoaded(first.Sent.OfType<LoadAudioGraph>().Last().GraphId, true, 0, []));
        Assert.True(await _audio.WhenReadyAsync(shortWait, ct));

        // A restarted engine: not ready until it has opened the device and answered a graph of its own.
        Client.Disconnected(first);
        var second = new RecordingLink();
        Client.Connected(second, restarted: true);
        Assert.False(await _audio.WhenReadyAsync(shortWait, ct));
        var resent = second.Sent.OfType<SetAudio>().Single();
        Client.Received(second, new AudioDeviceStatus(resent.Request, AudioDeviceState.Running, null, 48_000, 2, 128, 0, null));
        Assert.False(await _audio.WhenReadyAsync(shortWait, ct));
        await WaitUntilAsync(() => second.Sent.OfType<LoadAudioGraph>().Any());

        // A graph the engine could not load does not count, and the Audio window says why.
        Client.Received(second, new AudioGraphLoaded(second.Sent.OfType<LoadAudioGraph>().Last().GraphId, false, 0, ["The engine could not read the audio graph."]));
        Assert.False(await _audio.WhenReadyAsync(shortWait, ct));
        Assert.Contains("The engine could not read the audio graph.", _audio.GraphProblems);
        _audio.Rebuild();
        Client.Received(second, new AudioGraphLoaded(second.Sent.OfType<LoadAudioGraph>().Last().GraphId, true, 0, []));
        Assert.True(await _audio.WhenReadyAsync(shortWait, ct));

        // Another stream on the same engine (a new buffer size): the graph built for the old one does not count.
        var stale = second.Sent.OfType<LoadAudioGraph>().Last().GraphId;
        Client.Received(second, new AudioDeviceStatus(resent.Request, AudioDeviceState.Running, null, 48_000, 2, 256, 0, null));
        Client.Received(second, new AudioGraphLoaded(stale, true, 0, []));
        Assert.False(await _audio.WhenReadyAsync(shortWait, ct));
        await WaitUntilAsync(() => second.Sent.OfType<LoadAudioGraph>().Last().GraphId > stale);
        Client.Received(second, new AudioGraphLoaded(second.Sent.OfType<LoadAudioGraph>().Last().GraphId, true, 0, []));
        Assert.True(await _audio.WhenReadyAsync(shortWait, ct));

        // No device can open: MIDI plays without audio rather than waiting for it.
        _audio.Start(new AudioSettings(true, "gone"));
        var again = second.Sent.OfType<SetAudio>().Last();
        Client.Received(second, new AudioDeviceStatus(again.Request, AudioDeviceState.Waiting, "No device.", 0, 0, 0, 0, null));
        Assert.True(await _audio.WhenReadyAsync(shortWait, ct));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;

        public void Post(Action action) => action();
    }

    private sealed class RecordingLink : IEngineLink
    {
        private readonly Lock _gate = new();
        private readonly List<EngineMessage> _sent = [];

        public List<EngineMessage> Sent
        {
            get
            {
                lock (_gate)
                {
                    return [.. _sent];
                }
            }
        }

        public bool Send(EngineMessage message)
        {
            lock (_gate)
            {
                _sent.Add(message);
            }

            return true;
        }
    }
}
