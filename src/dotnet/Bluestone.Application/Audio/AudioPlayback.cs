using System.Collections.Frozen;
using System.Collections.Immutable;
using Bluestone.Application.Sessions;
using Bluestone.Audio;
using Bluestone.Audio.Devices;
using Bluestone.Audio.Plugins;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Mixing;
using Bluestone.Domain.Sequencing;
using Bluestone.Midi.Timing;
using Bluestone.Plugins;

namespace Bluestone.Application.Audio;

/// <summary>
/// Runs the audio engine for the app (ADR 0032): opens the chosen output device, follows the MIDI playback engine's
/// transport so audio and MIDI play the same song position at the same moment, rebuilds the render graph after every
/// refresh of the playback controller, and keeps the transport aligned with the device's clock. While no device is
/// open nothing here touches MIDI playback.
/// </summary>
/// <remarks>
/// A lost device (unplugged, or its stream invalidated) is noticed within a check interval: the stream is closed,
/// the system default output is opened in its place when the lost device was a specific one, and the chosen device is
/// opened again as soon as it is listed again. With nothing to open, audio stays off and waits for the device. Each
/// time a device opens at a rate, plugin instances are asked to run at that rate. Start, Stop, the checks, and Dispose
/// are serialized; graph rebuilds run on the thread pool, one at a time.
/// </remarks>
public sealed class AudioPlayback : IAudioPlayback
{
    // As the engine process bounds its device callback (ADR 0044 step 7).
    private const double CallbackCollectShare = 0.6;

    /// <summary>How long the live queue stays after the last live note before the playback queue comes back.</summary>
    public static readonly TimeSpan LiveHold = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan DefaultCheckInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan AsioRetryInterval = TimeSpan.FromSeconds(5);

    private readonly PlaybackController _playback;
    private readonly ProjectSession _session;
    private readonly Func<DeviceId, PluginInstance?> _instances;
    private readonly int _maxBlockFrames;
    private readonly IAudioBackend _backend;
    private readonly Func<AudioFormat, Task>? _prepareFormat;
    private readonly TimeSpan _checkInterval;
    private readonly IMonotonicClock _clock;
    private readonly Lock _gate = new();
    private readonly Lock _control = new();
    private readonly EngineSlot _slot = new();
    private AudioEngine? _engine;
    private IAudioOutput? _output;
    private ProjectAudioGraph? _graph;
    private FrozenSet<Guid> _watched = FrozenSet<Guid>.Empty;
    private ImmutableDictionary<Guid, Guid> _noteSources = ImmutableDictionary<Guid, Guid>.Empty;
    private Timer? _check;
    private AudioSettings? _wanted;
    private string? _wantedName;
    private string? _waitingReason;
    private string _devicesTried = string.Empty;
    private bool _testTone;
    private long _mixerMeterSettings = PackMixerMeterSettings(MixerMeterSettings.Default);
    private int _mixerMeterSettingsUpdateQueued;
    private TimeSpan _liveSince;
    private TimeSpan _nextAsioRetry;

    /// <param name="playback">The MIDI playback controller whose transport the audio follows.</param>
    /// <param name="session">The project.</param>
    /// <param name="instances">The running plugin instance of a device, if any.</param>
    /// <param name="maxBlockFrames">
    /// The largest block the engine renders; within it, the block follows the device's callback (see
    /// <see cref="AudioBlockSize"/>).
    /// </param>
    /// <param name="backend">Where streams come from; the operating system's devices by default.</param>
    /// <param name="prepareFormat">
    /// Called with the device's rate and the engine's block whenever a device opens, to run plugin instances at them
    /// (they are silent at any other rate or with a smaller block); the graph is rebuilt when it completes.
    /// </param>
    /// <param name="checkInterval">How often the device is checked (and the transport aligned); infinite for tests that call <see cref="CheckDevice"/>.</param>
    /// <param name="clock">The monotonic clock used for retry deadlines; tests may provide a virtual clock.</param>
    public AudioPlayback(
        PlaybackController playback,
        ProjectSession session,
        Func<DeviceId, PluginInstance?> instances,
        int maxBlockFrames = AudioBlockSize.DefaultMaximum,
        IAudioBackend? backend = null,
        Func<AudioFormat, Task>? prepareFormat = null,
        TimeSpan? checkInterval = null,
        IMonotonicClock? clock = null)
    {
        _playback = playback ?? throw new ArgumentNullException(nameof(playback));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _instances = instances ?? throw new ArgumentNullException(nameof(instances));
        _maxBlockFrames = maxBlockFrames;
        _backend = backend ?? SystemAudioBackend.Instance;
        _prepareFormat = prepareFormat;
        _checkInterval = checkInterval ?? DefaultCheckInterval;
        _clock = clock ?? SystemMonotonicClock.Instance;
        _playback.Live.CoordinateJunctionUpdatesWithGraph();
        _playback.Refreshed += (_, _) => _ = Task.Run(Rebuild);
        _playback.Live.MonitoredInstrumentChanged += (_, _) =>
        {
            if (_wanted?.LowLatencyMonitoring == true)
            {
                _ = Task.Run(Rebuild);
            }
        };
        _playback.Live.SoftwareInput += (_, _) => OnLiveInput();
    }

    /// <summary>Measured latency of live notes played into plugin instruments, input timestamp to heard (ADR 0035).</summary>
    public Live.LiveLatency LiveLatency => _playback.Live.Latency.Read();

    /// <summary>Whether the smaller live queue is in use because live input is playing a plugin instrument.</summary>
    public bool IsLiveQueue { get; private set; }

    /// <summary>Raised (on any thread) when the device opens or closes, fails, or the graph's problems change.</summary>
    public event EventHandler? Changed;

    public bool IsRunning => _output is not null;

    /// <summary>Why the device could not be opened, why it stopped, or that another device stands in for it; null when fine.</summary>
    public string? Problem { get; private set; }

    /// <summary>The chosen device is gone and the system default output plays instead until it returns.</summary>
    public bool IsOnFallback { get; private set; }

    /// <summary>Audio was started but no device can be opened now; it opens again when the chosen device returns.</summary>
    public bool IsWaitingForDevice => _wanted is not null && _output is null;

    /// <summary>What the last graph could not play (missing files, silent devices).</summary>
    public ImmutableArray<string> GraphProblems { get; private set; } = [];

    public AudioEngine? Engine => _engine;

    public bool RendersInEngine => false;

    public bool IsStarting => false;

    public AudioStreamInfo? Stream =>
        _output is { } output && _engine is { } engine
            ? new AudioStreamInfo(output.SampleRate, output.Channels, engine.BlockFrames, output.QueuedFrames, output.RenderThreadPolicy, engine.Graph.LatencyFrames)
            {
                DeviceBufferFrames = output.Status.DeviceBufferFrames,
            }
            : null;

    public AudioTelemetry? Telemetry
    {
        get
        {
            if (_output is not { } output || _engine is not { } engine)
            {
                return null;
            }

            try
            {
                var status = output.Status;
                var failed = _graph?.PluginNodes.Values.Sum(n => n.FailedBlocks) ?? 0;
                return new AudioTelemetry(status.Callbacks, status.Xruns, status.Discontinuities, status.LateRenders, status.QueueUnderrunFrames, engine.Statistics.Faults, status.RenderMax, status.OutputLatency, failed)
                {
                    CallbackThreadPolicy = status.CallbackThreadPolicy,
                };
            }
            catch (Exception ex) when (ex is AudioDeviceException or ObjectDisposedException)
            {
                return null;
            }
        }
    }

    public IAudioOutput? Output => _output;

    /// <summary>Meter and strip state, for a mixer view.</summary>
    public ProjectAudioGraph? Graph => _graph;

    /// <summary>A 440 Hz sine at −18 dBFS on both channels, after the master.</summary>
    public bool TestTone
    {
        get => _testTone;
        set
        {
            _testTone = value;
            if (_engine is { } engine)
            {
                engine.TestTone = value ? new ToneNode(440, 0.125) : null;
            }
        }
    }

    /// <summary>
    /// Opens the device and starts the engine. When a specific device cannot be opened, the system default output
    /// plays instead (<see cref="IsOnFallback"/>) until it can; when nothing can be opened, <see cref="Problem"/> says
    /// why and audio starts by itself once the device appears. Returns whether a device is open.
    /// </summary>
    public bool Start(AudioSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_control)
        {
            Close();
            _wanted = settings;
            _wantedName = null;
            _waitingReason = null;
            IsOnFallback = false;
            _nextAsioRetry = TimeSpan.Zero;
            _check ??= new Timer(_ => Tick(), null, _checkInterval, _checkInterval);
            return Recover(null);
        }
    }

    /// <summary>Closes the device and stops waiting for it. MIDI playback carries on alone.</summary>
    public void Stop()
    {
        lock (_control)
        {
            _wanted = null;
            _waitingReason = null;
            _check?.Dispose();
            _check = null;
            Close();
            Problem = null;
            IsOnFallback = false;
            _nextAsioRetry = TimeSpan.Zero;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Notices a lost device and replaces it, or opens the chosen device again once it is back. Runs on a timer; tests
    /// call it directly.
    /// </summary>
    public void CheckDevice()
    {
        lock (_control)
        {
            if (_wanted is not { } wanted)
            {
                return;
            }

            if (_output is { } output && Failed(output))
            {
                var lost = IsOnFallback ? "The system default output" : Name(wanted.DeviceId);
                Close();
                IsOnFallback = false;
                Recover($"{lost} stopped (it may have been disconnected).");
                return;
            }

            // Waiting: try again only when the devices present have changed. On the stand-in: once the chosen one is back.
            if (wanted.Host == "ASIO" && (_output is null || IsOnFallback) && _clock.Now >= _nextAsioRetry)
            {
                if (WantedDeviceListed(wanted))
                {
                    Recover(null);
                }
                else
                {
                    _nextAsioRetry = _clock.Now + AsioRetryInterval;
                    if (_output is null && DeviceList() != _devicesTried)
                    {
                        Recover(null);
                    }
                }

                return;
            }

            if ((_output is null && wanted.Host != "ASIO" && DeviceList() != _devicesTried)
                || (IsOnFallback && wanted.Host != "ASIO" && wanted.DeviceId is not null && Listed(wanted.DeviceId)))
            {
                Recover(null);
            }
        }
    }

    public MeterReading? MeterOf(MixerChannelId? channel) =>
        IsRunning && _graph is { } graph
            ? (channel is { } id ? graph.StripOf(id)?.Meter.Read() : graph.Master.Meter.Read())
            : null;

    public MixerMeterReading? MixerMeterOf(TrackId? track) =>
        IsRunning && _graph is { } graph
            ? (track is { } id ? graph.TrackStripOf(id)?.Meter.ReadLevel() : graph.Master.Meter.ReadLevel())
            : null;

    public void SetMixerMeterSettings(MixerMeterSettings settings)
    {
        settings.Validate();
        Volatile.Write(ref _mixerMeterSettings, PackMixerMeterSettings(settings));
        if (Interlocked.Exchange(ref _mixerMeterSettingsUpdateQueued, 1) == 0)
        {
            _ = Task.Run(ApplyMixerMeterSettings);
        }
    }

    private void ApplyMixerMeterSettings()
    {
        while (true)
        {
            var packed = Volatile.Read(ref _mixerMeterSettings);
            var settings = UnpackMixerMeterSettings(packed);
            lock (_gate)
            {
                _graph?.SetMixerMeterSettings(settings);
            }

            Interlocked.Exchange(ref _mixerMeterSettingsUpdateQueued, 0);
            if (Volatile.Read(ref _mixerMeterSettings) == packed ||
                Interlocked.CompareExchange(ref _mixerMeterSettingsUpdateQueued, 1, 0) != 0)
            {
                return;
            }
        }
    }

    private static long PackMixerMeterSettings(MixerMeterSettings settings) =>
        ((long)(byte)settings.Mode << 32) | (uint)(settings.VuReferenceDbfs + 36);

    private static MixerMeterSettings UnpackMixerMeterSettings(long packed) =>
        new((MixerMeterMode)(byte)(packed >> 32), (int)(packed & 0xFF) - 36);

    public MeterReading? JunctionMeterOf(Guid junction)
    {
        if (!Volatile.Read(ref _watched).Contains(junction))
        {
            return null;
        }

        var graph = IsRunning ? _graph : null;
        var source = graph is null ? junction : Volatile.Read(ref _noteSources).GetValueOrDefault(junction, junction);
        var notesHeld = _playback.Live.HasJunctionNotes(junction)
            || _playback.Live.HasJunctionNotes(source)
            || graph?.PluginNodes.GetValueOrDefault(new DeviceId(source))?.NotesHeld == true;
        if (graph?.JunctionMeterOf(junction) is not { } meter)
        {
            return notesHeld ? new MeterReading(0, 0, 0, 0) { AudioAvailable = false, NotesHeld = true } : null;
        }

        return meter.Read() with { NotesHeld = notesHeld };
    }

    public void WatchJunctions(IReadOnlyCollection<Guid> junctions)
    {
        ArgumentNullException.ThrowIfNull(junctions);
        lock (_gate)
        {
            Volatile.Write(ref _watched, junctions.ToFrozenSet());
            _graph?.WatchJunctions(_watched);
        }
    }

    /// <summary>Builds a graph for the current project and routing and swaps it in. Any thread.</summary>
    public void Rebuild()
    {
        lock (_gate)
        {
            if (_engine is not { } engine || _graph is not { } graph)
            {
                var offline = _playback.CaptureAudioGraphSnapshot();
                _playback.Live.ApplyJunctions(offline.Junctions);
                return;
            }

            var snapshot = _playback.CaptureAudioGraphSnapshot(retainOutputs: true);
            try
            {
                if (snapshot.Routing is not { } routing)
                {
                    _playback.Live.PublishGraph(snapshot.Junctions, ImmutableDictionary<DeviceId, PluginNode>.Empty, _ => 0, () =>
                    {
                        engine.Publish(AudioGraph.Silent(engine.BlockFrames));
                        Volatile.Write(ref _noteSources, ImmutableDictionary<Guid, Guid>.Empty);
                    });
                    return;
                }

                var directory = _session.FilePath is { } path ? Path.GetDirectoryName(Path.GetFullPath(path)) : null;
                graph.Monitored = _wanted?.LowLatencyMonitoring == true ? snapshot.Junctions.MonitoredInstruments : [];
                var result = graph.Build(routing.Project, routing.Graph, routing.Devices, directory);
                result.Graph.RouteVersion = snapshot.Junctions.Version;
                var noteSources = ProjectAudioGraph.TransparentNoteSources(routing.Project, routing.Devices);
                // Live routes bind to the new graph's nodes before it renders, so its first block already plays them.
                _playback.Live.PublishGraph(snapshot.Junctions, graph.PluginNodes, node => result.Graph.DelayToMasterOf(node) ?? 0, () =>
                {
                    engine.Publish(result.Graph);
                    Volatile.Write(ref _noteSources, noteSources);
                });
                var changed = !result.Problems.SequenceEqual(GraphProblems);
                GraphProblems = result.Problems;
                if (changed)
                {
                    Changed?.Invoke(this, EventArgs.Empty);
                }
            }
            finally
            {
                _playback.Live.FinishGraphSubmission(snapshot.Junctions.Version);
                _playback.CloseUnusedGraphOutputs();
            }
        }
    }

    public void Dispose() => Stop();

    // Opens the chosen device, or the default in its place, or nothing (and waits). Under _control.
    private bool Recover(string? lost)
    {
        var wanted = _wanted!;
        _devicesTried = DeviceList();
        if (TryOpen(wanted, wanted.DeviceId, out var problem))
        {
            _wantedName = wanted.DeviceId is null ? null : Name(wanted.DeviceId);
            _waitingReason = null;
            Problem = null;
            IsOnFallback = false;
            _nextAsioRetry = TimeSpan.Zero;
        }
        else if (wanted.Host == "ASIO" && _output is not null && IsOnFallback)
        {
            _nextAsioRetry = _clock.Now + AsioRetryInterval;
            _waitingReason = null;
            var unavailable = wanted.DeviceId is null ? "ASIO" : Name(wanted.DeviceId);
            Problem = $"{unavailable} is not available ({problem}). Continuing on the fallback output until it returns.";
            IsOnFallback = true;
        }
        else if (wanted.Host == "ASIO" && TryOpen(wanted with { Host = "WASAPI" }, null, out _))
        {
            _nextAsioRetry = _clock.Now + AsioRetryInterval;
            _waitingReason = null;
            var unavailable = wanted.DeviceId is null ? "ASIO" : Name(wanted.DeviceId);
            Problem = $"{unavailable} is not available ({problem}). Playing through WASAPI until it returns.";
            IsOnFallback = true;
        }
        else if (wanted.Host != "ASIO" && wanted.DeviceId is not null && (IsOnFallback && _output is not null || TryOpen(wanted, null, out _)))
        {
            if (wanted.Host == "ASIO")
            {
                _nextAsioRetry = _clock.Now + AsioRetryInterval;
            }

            _waitingReason = null;
            var fallback = wanted.Host == "ASIO" ? "the ASIO default output" : "the system default output";
            Problem = $"{Name(wanted.DeviceId)} is not available ({problem}). Playing through {fallback} until it returns.";
            IsOnFallback = true;
        }
        else if (_output is null)
        {
            if (wanted.Host == "ASIO")
            {
                _nextAsioRetry = _clock.Now + AsioRetryInterval;
            }

            _waitingReason = lost ?? _waitingReason ?? problem;
            Problem = $"{_waitingReason} Audio starts by itself when the device is available, or choose another device.";
            IsOnFallback = false;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return _output is not null;
    }

    private bool TryOpen(AudioSettings settings, string? deviceId, out string? problem)
    {
        problem = null;
        if (deviceId is not null && _output is not null && !Listed(deviceId))
        {
            problem = "it is not connected";
            return false;
        }

        IAudioOutput output;
        var request = new AudioStreamRequest(deviceId, settings.SampleRate, settings.BufferFrames, QueuedFrames: settings.QueuedFrames, Host: settings.Host);
        try
        {
            output = Open(request);
        }
        catch (AudioDeviceException ex)
        {
            problem = ex.Message;
            return false;
        }

        // The stand-in (if any) closes only once the chosen device is open.
        Close();
        var rate = output.SampleRate;
        var block = AudioBlockSize.For(output.Status.DeviceBufferFrames, settings.BufferFrames, _maxBlockFrames);
        var engine = new AudioEngine(rate, block, audioClick: new PlaybackAudioClickSource(_playback.Transport))
        {
            TestTone = _testTone ? new ToneNode(440, 0.125) : null,
            CollectBudgetShare = CollectShareFor(output.QueuedFrames),
        };
        var device = Math.Max(Math.Max(settings.BufferFrames, output.Status.MaxBufferFrames), block);
        engine.Transport.Follow(new PlaybackTimeline(_playback.Transport), toleranceFrames: Math.Max(rate / 100, 2 * (device + block)));
        lock (_gate)
        {
            _engine = engine;
            _graph = new ProjectAudioGraph(rate, block, _instances);
            _graph.SetMixerMeterSettings(UnpackMixerMeterSettings(Volatile.Read(ref _mixerMeterSettings)));
            _graph.LatencyChanged += (_, _) => _ = Task.Run(Rebuild);
            _graph.WatchJunctions(_watched);
        }

        Rebuild();
        _slot.Engine = engine;
        try
        {
            output.Start();
        }
        catch (AudioDeviceException ex)
        {
            output.Dispose();
            Close();
            problem = ex.Message;
            return false;
        }

        _output = output;
        if (_prepareFormat is { } prepare)
        {
            _ = PrepareAsync(prepare, new AudioFormat(rate, block));
        }

        return true;
    }

    // The device may not offer the rate; its own rate is better than no sound.
    private IAudioOutput Open(AudioStreamRequest request)
    {
        try
        {
            return _backend.Open(_slot, request);
        }
        catch (AudioDeviceException) when (request.SampleRate != 0)
        {
            return _backend.Open(_slot, request with { SampleRate = 0 });
        }
    }

    private async Task PrepareAsync(Func<AudioFormat, Task> prepare, AudioFormat format)
    {
        try
        {
            await prepare(format).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Plugins that cannot follow the rate stay silent and say so in the graph's problems.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            System.Diagnostics.Trace.TraceWarning($"Plugins could not be restarted at {format.SampleRate} Hz and {format.BlockFrames}-frame blocks: {ex.Message}");
        }

        Rebuild();
    }

    // Closes the stream and the engine, keeping what was asked for. Under _control.
    private void Close()
    {
        _output?.Dispose();
        _output = null;
        IsLiveQueue = false;
        _slot.Engine = null;
        _playback.Live.UseInstruments(null);
        lock (_gate)
        {
            _engine?.Dispose();
            _engine = null;
            _graph?.Dispose();
            _graph = null;
        }
    }

    /// <summary>Goes back to the playback queue once live input has been quiet for <see cref="LiveHold"/>. Runs on the timer; tests call it.</summary>
    public void CheckLiveQueue()
    {
        lock (_control)
        {
            var last = _playback.Live.LastSoftwareInput > _liveSince ? _playback.Live.LastSoftwareInput : _liveSince;
            if (IsLiveQueue && _output is { } output && _wanted is { } wanted && _playback.Transport.Clock.Now - last >= LiveHold)
            {
                output.SetQueuedFrames(wanted.QueuedFrames);
                IsLiveQueue = false;
            }
        }
    }

    // Live input reached a plugin instrument: render closer to the device until it has been quiet for a while.
    internal void OnLiveInput()
    {
        _liveSince = _playback.Transport.Clock.Now;
        if (IsLiveQueue || _wanted is not { LiveQueuedFrames: > 0 } wanted || _output is not { QueuedFrames: > 0 } output || wanted.LiveQueuedFrames >= wanted.QueuedFrames)
        {
            return;
        }

        output.SetQueuedFrames(wanted.LiveQueuedFrames);
        IsLiveQueue = true;
    }

    private void Tick()
    {
        Align();
        CheckDevice();
        CheckLiveQueue();

        // A plugin restarted or changed its latency without telling us: compensate for what it reports now.
        if (_engine?.Graph.IsLatencyStale == true)
        {
            Rebuild();
        }
    }

    // Moves the MIDI transport towards the audio by half the measured difference.
    private void Align()
    {
        if (_engine is not { } engine || _output is null)
        {
            return;
        }

        var (average, callbacks) = engine.Transport.TakeDrift();
        if (callbacks >= 10 && Math.Abs(average) >= 1)
        {
            _playback.Transport.Nudge(TimeSpan.FromSeconds(average / 2 / engine.SampleRate));
        }
    }

    /// <summary>
    /// The share of a block that plugin collects may wait for in all (<see cref="AudioEngine.CollectBudgetShare"/>): rendering
    /// in the device callback (no queue), the engine process's, so serial depth-1 plugins (a run-time source and the
    /// instrument it plays, ADR 0056) cannot hold the callback past it; with a render-ahead queue none, the queue absorbs
    /// the waits (ADR 0049).
    /// </summary>
    internal static double CollectShareFor(int queuedFrames) => queuedFrames == 0 ? CallbackCollectShare : 0;

    private static bool Failed(IAudioOutput output)
    {
        try
        {
            return output.Status.State == AudioStreamState.Failed;
        }
        catch (Exception ex) when (ex is AudioDeviceException or ObjectDisposedException)
        {
            return true;
        }
    }

    private bool Listed(string? deviceId)
    {
        var devices = _backend.ListDevices();
        return deviceId is null ? devices.Count > 0 : devices.Any(d => d.Id == deviceId);
    }

    private bool WantedDeviceListed(AudioSettings settings)
    {
        var devices = _backend.ListDevices();
        if (settings.Host is { } host)
        {
            devices = devices.Where(d => d.Host.Equals(host, StringComparison.OrdinalIgnoreCase)).ToArray();
        }

        return settings.DeviceId is null ? devices.Count > 0 : devices.Any(d => d.Id == settings.DeviceId);
    }

    private string Name(string? deviceId) =>
        deviceId is null
            ? "The system default output"
            : _backend.ListDevices().FirstOrDefault(d => d.Id == deviceId)?.Name ?? _wantedName ?? $"The audio device \"{deviceId}\"";

    private string DeviceList() => string.Join("\n", _backend.ListDevices().Select(d => d.Id));

    // The renderer the device holds; the engine behind it is set once the device's rate is known.
    private sealed class EngineSlot : IAudioRenderer
    {
        private AudioEngine? _engine;

        public AudioEngine? Engine
        {
            get => Volatile.Read(ref _engine);
            set => Volatile.Write(ref _engine, value);
        }

        public void Render(Span<float> interleaved, int frames, int channels, in AudioDeviceBlock block)
        {
            if (Volatile.Read(ref _engine) is { } engine)
            {
                engine.Render(interleaved, frames, channels, block);
            }
        }
    }
}
