using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics;
using Bluestone.Application.Audio;
using Bluestone.Application.Live;
using Bluestone.Application.Sessions;
using Bluestone.Audio;
using Bluestone.Audio.Devices;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Mixing;
using Bluestone.Domain.Sequencing;
using Bluestone.Engine.Protocol;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;

namespace Bluestone.Application.Engine;

public sealed record EngineAudioOptions
{
    /// <summary>Where audio graph images are written for the engine; null for a folder of its own in the temporary folder.</summary>
    public string? GraphDirectory { get; init; }

    /// <summary>The largest block the engine renders; within it, the block follows the device's callback (<see cref="AudioBlockSize"/>).</summary>
    public int MaxBlockFrames { get; init; } = AudioBlockSize.DefaultMaximum;
}

/// <summary>
/// Audio in the engine process (ADR 0044, migration step 6), as Bluestone sees it: a stand-in for the in-process
/// <see cref="AudioPlayback"/>. The device choice and settings go to the engine, which opens the device, renders in its
/// callback, follows its own playback transport, and reports the device's state, meters, and figures, mirrored here.
/// Bluestone still describes the graph (<see cref="ProjectAudioGraph.Describe"/>) for the stream's rate and block size,
/// with each plugin's block exchange, and hands it over as an <see cref="AudioGraphImage"/> file; it describes it again
/// after every refresh of the playback controller, every change of a plugin instance (a restarted worker has a new
/// exchange), and every new stream. After an engine restart the settings go again and the graph follows.
/// </summary>
public sealed class EngineAudio : IAudioPlayback, IEngineClient
{
    private readonly PlaybackController _playback;
    private readonly ProjectSession _session;
    private readonly Func<DeviceId, PluginInstance?> _instances;
    private readonly Func<AudioFormat, Task>? _prepareFormat;
    private readonly EngineAudioOptions _options;
    private readonly string _graphDirectory;
    private readonly Lock _gate = new();
    private readonly Lock _rebuild = new();
    private readonly List<(long Id, string Path)> _graphFiles = [];
    private readonly HashSet<PluginInstance> _watched = [];
    private readonly Dictionary<long, TaskCompletionSource<string?>> _renders = [];
    private readonly Dictionary<long, TaskCompletionSource<LiveModelCaptureStarted>> _modelCaptureStarts = [];
    private readonly Dictionary<long, TaskCompletionSource<LiveModelCaptureResult>> _modelCaptureResults = [];
    private IEngineLink? _link;
    private IEngineLink? _graphLink;
    private AudioSettings? _wanted;
    private ImmutableArray<Guid> _watchedJunctions = [];

    // The watched set, for reading meters without the lock: a reading is shown only for a junction still watched.
    private FrozenSet<Guid> _watchedJunctionSet = FrozenSet<Guid>.Empty;
    private long _answeredGraph; // the newest graph this engine (link) applied for the current stream; 0 for none yet
    private long _firstGraphOfStream; // graphs described before this id were for an earlier stream or engine
    private bool _testTone;
    private long _request;
    private long _deviceRequest;
    private AudioDeviceStatus? _status;
    private (int Rate, int Block) _described;
    private AudioFormat _preparedFormat;
    private ProjectAudioGraph? _describer;
    private long _nextGraph;
    private long _nextRender;
    private long _nextModelCapture;
    private long _activeModelCapture;
    private int _latencyFrames;
    private ImmutableArray<string> _describeProblems = [];
    private ImmutableArray<string> _engineProblems = [];
    private MixerMeterSettings _mixerMeterSettings = MixerMeterSettings.Default;
    private Meters _meters = Meters.None;

    /// <param name="supervisor">The engine's supervisor; this attaches to it.</param>
    /// <param name="playback">The MIDI playback controller: its refreshes, routing, and devices.</param>
    /// <param name="session">The project.</param>
    /// <param name="instances">The running plugin instance of a device, if any.</param>
    /// <param name="prepareFormat">Called with the stream's rate and the engine's block whenever either changes, to run plugin instances at them; the graph is described again when it completes.</param>
    /// <param name="options">Where graph files go, and the block size.</param>
    public EngineAudio(EngineSupervisor supervisor, PlaybackController playback, ProjectSession session, Func<DeviceId, PluginInstance?> instances, Func<AudioFormat, Task>? prepareFormat = null, EngineAudioOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        _playback = playback ?? throw new ArgumentNullException(nameof(playback));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _instances = instances ?? throw new ArgumentNullException(nameof(instances));
        _prepareFormat = prepareFormat;
        _options = options ?? new EngineAudioOptions();
        _graphDirectory = _options.GraphDirectory ?? Path.Combine(Path.GetTempPath(), $"bluestone-engine-{Environment.ProcessId}");
        _playback.Refreshed += (_, _) => _ = Task.Run(Rebuild);
        // The monitored instrument is played live: the engine plays it at depth 1 (and compensates for that).
        _playback.Live.MonitoredInstrumentChanged += (_, _) => _ = Task.Run(Rebuild);
        supervisor.Attach(this);
    }

    public event EventHandler? Changed;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _link is not null && _status is { State: AudioDeviceState.Running or AudioDeviceState.Fallback };
            }
        }
    }

    public string? Problem
    {
        get
        {
            lock (_gate)
            {
                return _wanted is not null && _link is null ? "The engine is not running; audio starts when it is." : _status?.Problem;
            }
        }
    }

    public bool IsOnFallback
    {
        get
        {
            lock (_gate)
            {
                return _link is not null && _status?.State == AudioDeviceState.Fallback;
            }
        }
    }

    /// <summary>The settings went to the engine, which has not said yet what it opened.</summary>
    public bool IsStarting
    {
        get
        {
            lock (_gate)
            {
                return _wanted is not null && _link is not null && (_status is null || _status.Request < _deviceRequest);
            }
        }
    }

    public bool IsWaitingForDevice => _wanted is not null && !IsRunning && !IsStarting;

    // Under _gate: only a graph described from now on (for the new stream or engine) makes audio ready again.
    private void ForgetAnsweredGraphs()
    {
        _answeredGraph = 0;
        _firstGraphOfStream = Interlocked.Read(ref _nextGraph) + 1;
    }

    /// <summary>
    /// True once audio can follow the transport, false after <paramref name="timeout"/>: audio is off; or the engine has
    /// opened the device and applied the newest graph described for that stream; or it found no device to open (MIDI plays without
    /// audio, and the Audio window says why). Waited for before Play and Record so playback never starts ahead of it.
    /// </summary>
    public async Task<bool> WhenReadyAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            lock (_gate)
            {
                var deviceKnown = _link is not null && _status is not null && _status.Request >= _deviceRequest;
                var running = deviceKnown && _status!.State is AudioDeviceState.Running or AudioDeviceState.Fallback;
                if (_wanted is null
                    || (running && _answeredGraph > 0 && _answeredGraph >= Interlocked.Read(ref _nextGraph))
                    || (deviceKnown && !running))
                {
                    return true;
                }
            }

            if (Stopwatch.GetTimestamp() >= deadline)
            {
                return false;
            }

            await Task.Delay(5, cancellationToken).ConfigureAwait(false);
        }
    }

    public ImmutableArray<string> GraphProblems
    {
        get
        {
            lock (_gate)
            {
                return [.. _describeProblems.Concat(_engineProblems).Distinct()];
            }
        }
    }

    public bool TestTone
    {
        get => _testTone;
        set
        {
            lock (_gate)
            {
                _testTone = value;
                if (_wanted is { } wanted)
                {
                    _link?.Send(SetAudio(wanted));
                }
            }
        }
    }

    public bool RendersInEngine => true;

    public AudioStreamInfo? Stream
    {
        get
        {
            lock (_gate)
            {
                return _link is not null && _status is { State: AudioDeviceState.Running or AudioDeviceState.Fallback } status
                    ? new AudioStreamInfo(status.SampleRate, status.Channels, status.BlockFrames, status.QueuedFrames, status.RenderThreadPolicy, _latencyFrames)
                    {
                        DeviceBufferFrames = status.DeviceBufferFrames,
                    }
                    : null;
            }
        }
    }

    public AudioTelemetry? Telemetry => IsRunning && Volatile.Read(ref _meters) is { Counters: { } counters } meters
        ? new AudioTelemetry(counters.Callbacks, counters.Xruns, counters.Discontinuities, counters.LateRenders, counters.QueueUnderrunFrames, counters.RenderFaults, TimeSpan.FromTicks(counters.RenderMax), TimeSpan.FromTicks(counters.OutputLatency), counters.PluginFailedBlocks, meters.Live.DeadlineMisses)
        {
            CallbackThreadPolicy = (AudioCallbackThreadPolicy)counters.CallbackThreadPolicy,
        }
        : null;

    /// <summary>Live notes into plugin instruments, measured in the engine where they are heard (ADR 0044 step 7).</summary>
    public LiveLatency LiveLatency => Volatile.Read(ref _meters).Live is { Notes: > 0 } live
        ? new LiveLatency(live.Notes, TimeSpan.FromTicks(live.Average), TimeSpan.FromTicks(live.Min), TimeSpan.FromTicks(live.Max))
        : new LiveLatency(0, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);

    /// <summary>The bounded engine-side nearest-rank p99.9 sample window, for measurement tools; null means no samples.</summary>
    internal (TimeSpan? P999, int Samples) LiveLatencyP999
    {
        get
        {
            var live = Volatile.Read(ref _meters).Live;
            return (live.P999Samples == 0 ? null : TimeSpan.FromTicks(live.P999), live.P999Samples);
        }
    }

    /// <summary>Begins a new p99.9 sample window without resetting cumulative latency figures.</summary>
    internal bool BeginLiveLatencyMeasurement()
    {
        lock (_gate)
        {
            return _link?.Send(new ResetLiveLatencyWindow()) == true;
        }
    }

    /// <summary>Starts a bounded event-level live input/model capture after the engine acknowledges its reset boundary.</summary>
    internal async Task<long> BeginLiveModelCaptureAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource<LiveModelCaptureStarted> done;
        IEngineLink link;
        long id;
        lock (_gate)
        {
            if (_activeModelCapture != 0)
            {
                throw new InvalidOperationException("A live model capture is already active.");
            }

            link = _link ?? throw new InvalidOperationException("No engine is running.");
            id = ++_nextModelCapture;
            _activeModelCapture = id;
            done = new TaskCompletionSource<LiveModelCaptureStarted>(TaskCreationOptions.RunContinuationsAsynchronously);
            _modelCaptureStarts.Add(id, done);
            if (!link.Send(new BeginLiveModelCapture(id)))
            {
                _modelCaptureStarts.Remove(id);
                _activeModelCapture = 0;
                throw new InvalidOperationException("The engine did not accept a live model capture request.");
            }
        }

        LiveModelCaptureStarted started;
        try
        {
            started = await done.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            AbandonLiveModelCapture(link, id);
            throw;
        }

        if (started.Problem is not null)
        {
            throw new InvalidOperationException(started.Problem);
        }

        lock (_gate)
        {
            if (!ReferenceEquals(link, _link) || _activeModelCapture != id)
            {
                throw new InvalidOperationException("The engine stopped during live model capture setup.");
            }
        }

        return id;
    }

    /// <summary>Stops a capture and returns its bounded event-level timestamp pairs and overflow count.</summary>
    internal async Task<LiveModelCaptureResult> EndLiveModelCaptureAsync(long id, CancellationToken cancellationToken)
    {
        TaskCompletionSource<LiveModelCaptureResult> done;
        lock (_gate)
        {
            if (id <= 0 || _activeModelCapture != id)
            {
                throw new InvalidOperationException("No matching live model capture is active.");
            }

            var link = _link ?? throw new InvalidOperationException("The engine stopped during live model capture.");
            done = new TaskCompletionSource<LiveModelCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _modelCaptureResults.Add(id, done);
            if (!link.Send(new EndLiveModelCapture(id)))
            {
                _modelCaptureResults.Remove(id);
                _activeModelCapture = 0;
                throw new InvalidOperationException("The engine did not accept the live model capture end request.");
            }
        }

        var result = await done.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (result.Problem is not null)
        {
            throw new InvalidOperationException(result.Problem);
        }

        return result;
    }

    private void AbandonLiveModelCapture(IEngineLink link, long id)
    {
        lock (_gate)
        {
            _modelCaptureStarts.Remove(id);
            if (!ReferenceEquals(link, _link) || _activeModelCapture != id)
            {
                return;
            }

            if (!link.Send(new EndLiveModelCapture(id)))
            {
                _activeModelCapture = 0;
            }
        }
    }

    public bool IsLiveQueue => IsRunning && Volatile.Read(ref _meters).Counters is { LiveQueue: true };

    /// <summary>Whether an engine is connected now.</summary>
    public bool IsConnected
    {
        get
        {
            lock (_gate)
            {
                return _link is not null;
            }
        }
    }

    /// <summary>
    /// Asks the engine to open the device with <paramref name="settings"/> (rendering ahead by
    /// <see cref="AudioSettings.EngineQueuedFrames"/>) and returns at once, without waiting for the engine:
    /// <see cref="IsStarting"/> until it reports the stream it opened (raising <see cref="Changed"/>), and the graph is
    /// described then. With no engine running yet the settings wait for one.
    /// </summary>
    /// <returns>Whether a device is open now (normally not yet).</returns>
    public bool Start(AudioSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            _wanted = settings;
            var message = SetAudio(settings);
            _deviceRequest = message.Request;
            _link?.Send(message);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return IsRunning;
    }

    public void Stop()
    {
        lock (_gate)
        {
            _wanted = null;
            var message = new SetAudio(++_request, false, null, 0, 0, 0, _options.MaxBlockFrames, false);
            _deviceRequest = message.Request;
            _link?.Send(message);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public MeterReading? MeterOf(MixerChannelId? channel)
    {
        if (!IsRunning)
        {
            return null;
        }

        var meters = Volatile.Read(ref _meters);
        if (channel is not { } id)
        {
            return meters.Master;
        }

        return meters.Strips.TryGetValue(id.Value, out var reading) ? reading : null;
    }

    public MixerMeterReading? MixerMeterOf(TrackId? track)
    {
        if (!IsRunning)
        {
            return null;
        }

        var meters = Volatile.Read(ref _meters);
        if (meters.Counters is null)
        {
            return null;
        }

        if (track is not { } id)
        {
            return meters.MixerMaster;
        }

        return meters.MixerStrips.TryGetValue(id.Value, out var reading) ? reading : null;
    }

    public void SetMixerMeterSettings(MixerMeterSettings settings)
    {
        settings.Validate();
        lock (_gate)
        {
            _mixerMeterSettings = settings;
            _link?.Send(new SetMixerMeterSettings((byte)settings.Mode, settings.VuReferenceDbfs));
        }
    }

    public MeterReading? JunctionMeterOf(Guid junction) =>
        IsRunning && Volatile.Read(ref _watchedJunctionSet).Contains(junction) && Volatile.Read(ref _meters).Junctions.TryGetValue(junction, out var reading) ? reading : null;

    /// <summary>Sends the set to the engine (at most <see cref="EngineLimits.MaxWatchedJunctions"/>), and again to an engine that restarts.</summary>
    public void WatchJunctions(IReadOnlyCollection<Guid> junctions)
    {
        ArgumentNullException.ThrowIfNull(junctions);
        lock (_gate)
        {
            _watchedJunctions = [.. junctions.Distinct().Take(EngineLimits.MaxWatchedJunctions)];
            Volatile.Write(ref _watchedJunctionSet, _watchedJunctions.ToFrozenSet());
            _link?.Send(new WatchJunctions(_watchedJunctions));
        }
    }

    /// <summary>
    /// Describes the graph for the current project and routing at the open stream's rate and block size, writes it as an
    /// image file, and tells the engine to play it. Does nothing until the engine reports an open stream. Any thread.
    /// </summary>
    public void Rebuild()
    {
        lock (_rebuild)
        {
            IEngineLink link;
            int rate, block;
            lock (_gate)
            {
                if (_link is not { } connected || _status is not { State: AudioDeviceState.Running or AudioDeviceState.Fallback, SampleRate: > 0, BlockFrames: > 0 } status)
                {
                    return;
                }

                (link, rate, block) = (connected, status.SampleRate, status.BlockFrames);
            }

            if (_describer is null || _described != (rate, block))
            {
                _describer?.Dispose();
                _describer = new ProjectAudioGraph(rate, block, _instances, eventWires: true);
                _described = (rate, block);
            }

            AudioGraphDescription description;
            ImmutableArray<string> problems;
            if (_playback.Routing is not { } routing)
            {
                (description, problems) = (AudioGraphDescription.Empty, []);
            }
            else
            {
                var directory = _session.FilePath is { } file ? Path.GetDirectoryName(Path.GetFullPath(file)) : null;
                var live = _playback.Live.MonitoredInstruments;
                _describer.Monitored = _wanted?.LowLatencyMonitoring == true ? live : [];
                _describer.LivePlayed = live;
                (description, problems) = _describer.Describe(_session.Project, routing.Graph, _playback.Devices, directory);
            }

            Watch(description);
            Directory.CreateDirectory(_graphDirectory);
            var id = Interlocked.Increment(ref _nextGraph);
            var path = Path.Combine(_graphDirectory, $"graph-{id}.bsgr");
            File.WriteAllBytes(path, AudioGraphImage.ToArray(description));
            bool changed;
            lock (_gate)
            {
                _graphFiles.Add((id, path));
                changed = !problems.SequenceEqual(_describeProblems);
                _describeProblems = problems;
                _graphLink = link;
                link.Send(new LoadAudioGraph(id, path, rate, block));
            }

            if (changed)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>Deletes the graph files.</summary>
    public void Dispose()
    {
        List<TaskCompletionSource<LiveModelCaptureStarted>> starts;
        List<TaskCompletionSource<LiveModelCaptureResult>> results;
        lock (_gate)
        {
            _wanted = null;
            _activeModelCapture = 0;
            starts = [.. _modelCaptureStarts.Values];
            results = [.. _modelCaptureResults.Values];
            _modelCaptureStarts.Clear();
            _modelCaptureResults.Clear();
            foreach (var (_, path) in _graphFiles)
            {
                TryDelete(path);
            }

            _graphFiles.Clear();
        }

        foreach (var start in starts)
        {
            start.TrySetException(new ObjectDisposedException(nameof(EngineAudio)));
        }

        foreach (var result in results)
        {
            result.TrySetException(new ObjectDisposedException(nameof(EngineAudio)));
        }

        lock (_rebuild)
        {
            Watch(AudioGraphDescription.Empty);
            _describer?.Dispose();
            _describer = null;
        }
    }

    /// <summary>
    /// Tests only, with an engine started for tests: the engine renders <paramref name="frames"/> of the current graph from
    /// the song's start through its device callback's render path; returns the interleaved stereo samples.
    /// </summary>
    internal async Task<float[]> RenderForTestAsync(string path, int frames, int callbackFrames, CancellationToken cancellationToken, ImmutableArray<TestNote> notes = default)
    {
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            var id = ++_nextRender;
            _renders[id] = done;
            if (_link?.Send(new TestRender(id, path, frames, callbackFrames, notes.IsDefault ? [] : notes)) != true)
            {
                throw new InvalidOperationException("No engine is running.");
            }
        }

        if (await done.Task.WaitAsync(cancellationToken).ConfigureAwait(false) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes).ToArray();
    }

    /// <summary>Tests only: the graph the engine plays now, by id (0 before any).</summary>
    internal long PlayingGraph { get; private set; }

    /// <summary>Tests only: the last graph described, by id (0 before any).</summary>
    internal long DescribedGraph => Interlocked.Read(ref _nextGraph);

    void IEngineClient.Connected(IEngineLink link, bool restarted)
    {
        lock (_gate)
        {
            _link = link;
            _status = null;
            _graphLink = null;
            ForgetAnsweredGraphs();
            Volatile.Write(ref _meters, Meters.None);
            if (_mixerMeterSettings != MixerMeterSettings.Default)
            {
                link.Send(new SetMixerMeterSettings((byte)_mixerMeterSettings.Mode, _mixerMeterSettings.VuReferenceDbfs));
            }

            if (!_watchedJunctions.IsEmpty)
            {
                link.Send(new WatchJunctions(_watchedJunctions));
            }

            if (_wanted is { } wanted)
            {
                // The graph follows once the engine reports the stream it opened.
                var message = SetAudio(wanted);
                _deviceRequest = message.Request;
                link.Send(message);
            }
        }
    }

    void IEngineClient.Received(IEngineLink link, EngineMessage message)
    {
        switch (message)
        {
            case AudioDeviceStatus status:
                OnStatus(link, status);
                break;
            case AudioGraphLoaded loaded:
                OnGraphLoaded(link, loaded);
                break;
            case AudioStatus status:
                lock (_gate)
                {
                    if (!ReferenceEquals(link, _link))
                    {
                        return;
                    }
                }

                var strips = new Dictionary<Guid, MeterReading>(status.Strips.Length);
                var mixerStrips = new Dictionary<Guid, MixerMeterReading>(status.Strips.Length);
                foreach (var strip in status.Strips)
                {
                    strips[strip.Key] = Reading(strip.Levels);
                    mixerStrips[strip.Key] = MixerReading(strip.Levels);
                }

                var junctions = new Dictionary<Guid, MeterReading>(status.Junctions.Length);
                foreach (var junction in status.Junctions)
                {
                    junctions[junction.Key] = Reading(junction.Levels);
                }

                Volatile.Write(ref _meters, new Meters(
                    Reading(status.Master),
                    strips,
                    status.Counters,
                    status.Live,
                    MixerReading(status.Master),
                    mixerStrips)
                {
                    Junctions = junctions,
                });
                break;
            case TestRendered rendered:
                TaskCompletionSource<string?>? done;
                lock (_gate)
                {
                    _renders.Remove(rendered.Id, out done);
                }

                done?.TrySetResult(rendered.Problem);
                break;
            case LiveModelCaptureStarted started:
                TaskCompletionSource<LiveModelCaptureStarted>? start;
                lock (_gate)
                {
                    if (!ReferenceEquals(link, _link))
                    {
                        return;
                    }

                    _modelCaptureStarts.Remove(started.Id, out start);
                    if (started.Problem is not null && _activeModelCapture == started.Id)
                    {
                        _activeModelCapture = 0;
                    }
                }

                start?.TrySetResult(started);
                break;
            case LiveModelCaptureResult result:
                TaskCompletionSource<LiveModelCaptureResult>? capture;
                lock (_gate)
                {
                    if (!ReferenceEquals(link, _link))
                    {
                        return;
                    }

                    _modelCaptureResults.Remove(result.Id, out capture);
                    if (_activeModelCapture == result.Id)
                    {
                        _activeModelCapture = 0;
                    }
                }

                capture?.TrySetResult(result);
                break;
        }
    }

    void IEngineClient.Disconnected(IEngineLink link)
    {
        List<TaskCompletionSource<string?>> renders;
        List<TaskCompletionSource<LiveModelCaptureStarted>> starts;
        List<TaskCompletionSource<LiveModelCaptureResult>> results;
        lock (_gate)
        {
            if (!ReferenceEquals(link, _link))
            {
                return;
            }

            _link = null;
            _status = null;
            _graphLink = null;
            ForgetAnsweredGraphs();
            Volatile.Write(ref _meters, Meters.None);
            renders = [.. _renders.Values];
            _renders.Clear();
            starts = [.. _modelCaptureStarts.Values];
            _modelCaptureStarts.Clear();
            results = [.. _modelCaptureResults.Values];
            _modelCaptureResults.Clear();
            _activeModelCapture = 0;
        }

        foreach (var render in renders)
        {
            render.TrySetResult("The engine stopped.");
        }

        foreach (var start in starts)
        {
            start.TrySetException(new InvalidOperationException("The engine stopped during live model capture."));
        }

        foreach (var result in results)
        {
            result.TrySetException(new InvalidOperationException("The engine stopped during live model capture."));
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnStatus(IEngineLink link, AudioDeviceStatus status)
    {
        bool describe;
        AudioFormat? prepare = null;
        lock (_gate)
        {
            if (!ReferenceEquals(link, _link) || status.Request < _deviceRequest)
            {
                return;
            }

            var previous = _status;
            _status = status;

            var open = status.State is AudioDeviceState.Running or AudioDeviceState.Fallback;
            describe = open && (!ReferenceEquals(_graphLink, link) || previous is null || previous.SampleRate != status.SampleRate || previous.BlockFrames != status.BlockFrames
                || previous.State is not (AudioDeviceState.Running or AudioDeviceState.Fallback));
            var format = new AudioFormat(status.SampleRate, status.BlockFrames);
            if (open && format != _preparedFormat && _prepareFormat is not null)
            {
                _preparedFormat = format;
                prepare = format;
            }

            if (describe || prepare is not null)
            {
                // A graph is about to be described for this stream; until the engine applies it, audio is not ready.
                ForgetAnsweredGraphs();
            }
        }

        if (prepare is { } wanted)
        {
            _ = PrepareAsync(wanted);
        }
        else if (describe)
        {
            _ = Task.Run(Rebuild);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnGraphLoaded(IEngineLink link, AudioGraphLoaded loaded)
    {
        List<string> stale;
        bool changed = false;
        lock (_gate)
        {
            stale = [.. _graphFiles.Where(g => g.Id < loaded.GraphId).Select(g => g.Path)];
            _graphFiles.RemoveAll(g => g.Id < loaded.GraphId);
            if (ReferenceEquals(link, _link) && !loaded.Applied && !loaded.Problems.IsEmpty)
            {
                // The engine could not load it (and keeps playing the previous graph): say why.
                changed = !loaded.Problems.SequenceEqual(_engineProblems);
                _engineProblems = loaded.Problems;
            }

            if (ReferenceEquals(link, _link) && loaded.Applied && loaded.GraphId >= _firstGraphOfStream)
            {
                _answeredGraph = Math.Max(_answeredGraph, loaded.GraphId);
                PlayingGraph = loaded.GraphId;
                _latencyFrames = loaded.LatencyFrames;
                changed = !loaded.Problems.SequenceEqual(_engineProblems);
                _engineProblems = loaded.Problems;
            }
        }

        foreach (var path in stale)
        {
            TryDelete(path);
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task PrepareAsync(AudioFormat format)
    {
        try
        {
            await _prepareFormat!(format).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Plugins that cannot follow the rate stay silent and say so in the graph's problems.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            System.Diagnostics.Trace.TraceWarning($"Plugins could not be restarted at {format.SampleRate} Hz and {format.BlockFrames}-frame blocks: {ex.Message}");
        }

        Rebuild();
    }

    // Under _gate.
    private SetAudio SetAudio(AudioSettings settings) =>
        new(++_request, true, settings.DeviceId, settings.SampleRate, settings.BufferFrames, settings.EngineQueuedFrames, _options.MaxBlockFrames, _testTone, settings.EngineLiveQueuedFrames, settings.Host);

    // A plugin in the graph that restarts (a new exchange) or reports a new latency is described again. Under _rebuild.
    private void Watch(AudioGraphDescription description)
    {
        var current = description.Nodes
            .Where(n => n.Kind == DescribedNodeKind.Plugin)
            .Select(n => _instances(new DeviceId(n.Key)))
            .OfType<PluginInstance>()
            .ToHashSet();
        foreach (var gone in _watched.Where(i => !current.Contains(i)).ToList())
        {
            gone.StatusChanged -= OnInstanceStatus;
            gone.Changed -= OnInstanceChanged;
            _watched.Remove(gone);
        }

        foreach (var added in current.Where(_watched.Add))
        {
            added.StatusChanged += OnInstanceStatus;
            added.Changed += OnInstanceChanged;
        }
    }

    private void OnInstanceStatus(object? sender, PluginStatusChangedEventArgs e) => _ = Task.Run(Rebuild);

    private void OnInstanceChanged(object? sender, NotificationKind kind)
    {
        if (kind == NotificationKind.LatencyChanged)
        {
            _ = Task.Run(Rebuild);
        }
    }

    private static MeterReading Reading(in MeterSpec meter) =>
        new(meter.PeakLeft, meter.PeakRight, meter.RmsLeft, meter.RmsRight) { LastOverTimestamp = meter.LastOverTimestamp };

    private static MixerMeterReading MixerReading(in MeterSpec meter) =>
        new(
            Reading(meter),
            (MixerMeterMode)meter.DisplayMode,
            meter.LeftValue,
            meter.RightValue,
            meter.IsReady);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder goes when Bluestone closes.
        }
    }

    /// <summary>The meters and figures the engine last reported.</summary>
    private sealed record Meters(
        MeterReading Master,
        Dictionary<Guid, MeterReading> Strips,
        AudioCounters? Counters,
        LiveLatencySpec Live,
        MixerMeterReading MixerMaster,
        Dictionary<Guid, MixerMeterReading> MixerStrips)
    {
        public static Meters None { get; } = new(default, [], null, default, default, []);

        public Dictionary<Guid, MeterReading> Junctions { get; init; } = [];
    }
}
