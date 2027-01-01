using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Bluestone.Audio;
using Bluestone.Audio.Clips;
using Bluestone.Audio.Devices;
using Bluestone.Audio.Plugins;
using Bluestone.Engine.Protocol;
using Bluestone.Playback;
using Bluestone.Plugins;

namespace Bluestone.Engine;

/// <summary>
/// Audio in the engine process (ADR 0044, migration step 6): the output device Bluestone chooses, the audio engine that
/// renders in its callback while following the playback engine's transport, the graphs Bluestone describes (read and
/// realized here, off the real-time thread), the clip streams and the disk streamer, and the data plane of every plugin
/// in the graph, attached to the block exchanges of workers that Bluestone supervises.
/// </summary>
/// <remarks>
/// <para>
/// Three threads use it. The control thread queues Bluestone's commands (<see cref="Apply"/>). The audio thread carries
/// them out in order (opens the device, reads and realizes graphs, renders for tests), reads the meters about 30 times a
/// second, and every second checks the device (a lost device is replaced by the system default output, or waited for,
/// as in Bluestone) and moves the playback transport towards the audio clock. The sender thread reports what the audio
/// thread left for it (<see cref="Report"/>). Neither the control thread nor the sender waits for the audio thread, and
/// the device callback takes no lock: it reads the engine it renders, and the engine its graph, through single
/// references.
/// </para>
/// <para>
/// A graph is realized for the open stream's rate and block size only; Bluestone describes it for those, which it learns
/// from <see cref="AudioDeviceStatus"/>. Every graph is acknowledged, played or not, so its file can be deleted. An engine
/// started after a crash sends sustain off, All Notes Off, and All Sound Off to each plugin before its first block.
/// </para>
/// </remarks>
internal sealed class AudioHost : IDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MeterInterval = TimeSpan.FromMilliseconds(33);
    private const long AsioRetryIntervalMilliseconds = 5000;

    /// <summary>How long the live queue stays after the last live note before the playback queue comes back (ADR 0035).</summary>
    private static readonly TimeSpan LiveHold = TimeSpan.FromSeconds(10);
    private const int MaxProblemLength = 400;

    /// <summary>The plugin-pipeline probe's render-thread collect budget share (ADR 0043).</summary>
    internal const double CollectShare = 0.6;

    private readonly PlaybackEngine _playback;
    private readonly IAudioBackend _backend;
    private readonly bool _test;
    private readonly EngineTimeline _timeline;
    private readonly RendererSlot _slot = new();
    private readonly Lock _gate = new();
    private readonly PluginRegistry _plugins;
    private readonly bool _ownsPlugins;
    private readonly LiveMeter _meter;
    private readonly EngineAudioClickSource _audioClick;
    private readonly List<string> _attachProblems = [];
    private readonly Action<LoadAudioGraph>? _beforeGraphCommit;
    private readonly LeaseTiming? _leaseTiming;
    private Dictionary<Guid, PluginRegistry.Lease> _graphLeases = [];
    private Dictionary<Guid, (PluginNode Node, int Delay)> _graphInstruments = [];
    private readonly AudioEngine.PluginReleaseQueue _pluginReleases = new();
    private Dictionary<Guid, PluginNode.Retirement> _pendingPluginReleases = [];
    private Dictionary<Guid, PluginRegistry.Lease>? _preparingLeases;
    private readonly Queue<RetiredGraph> _retiredGraphs = [];
    private readonly Lock _queues = new();
    private readonly Queue<EngineMessage> _work = new();
    private readonly Queue<EngineMessage> _outbox = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread? _thread;
    private volatile bool _running = true;

    // Under _gate.
    private SetAudio? _wanted;
    private MixerMeterSettings _mixerMeterSettings = MixerMeterSettings.Default;
    private IAudioOutput? _output;
    private AudioEngine? _engine;
    private AudioGraphRealizer? _realizer;
    private readonly Lock _watchGate = new();
    private Guid[] _watched = [];
    private (LoadAudioGraph Load, AudioGraphDescription Description)? _lastGraph;
    private (LoadAudioGraph Load, AudioGraphDescription Description)? _deferredGraph;
    private (LoadAudioGraph Load, AudioGraphDescription Description, GraphRequest Request)? _handoffDeferredGraph;
    private string? _problem;
    private string? _waitingReason;
    private string? _wantedName;
    private bool _onFallback;
    private long _nextAsioRetryMilliseconds;
    private string _devicesTried = string.Empty;
    private bool _statusChanged;
    private string? _reportedProblem;
    private bool _liveQueue;

    // Under _queues.
    private long _newestGraph = -1;
    private AudioStatus? _meters;

    /// <param name="playback">The playback engine whose transport the audio follows.</param>
    /// <param name="backend">Where streams come from.</param>
    /// <param name="restarted">Started after a crash: sweep every plugin before its first block.</param>
    /// <param name="test">The backend is a test's stand-in that never calls back: graphs render only on <see cref="TestRender"/>.</param>
    /// <param name="startThread">False to work through <see cref="RunPending"/> by hand (tests and the allocation check).</param>
    /// <param name="plugins">The plugin instances the engine drives, shared with live routes.</param>
    /// <param name="meter">Live notes into plugin instruments, measured by the routes; reported with the meters.</param>
    /// <param name="beforeGraphCommit">For deterministic tests: preparation finished, validation and publication have not run.</param>
    /// <param name="leaseTiming">Optional control-side phase samples. Never called by the audio callback.</param>
    public AudioHost(PlaybackEngine playback, IAudioBackend backend, bool restarted, bool test, bool startThread = true, PluginRegistry? plugins = null,
        LiveMeter? meter = null, Action<LoadAudioGraph>? beforeGraphCommit = null, LeaseTiming? leaseTiming = null)
    {
        _ownsPlugins = plugins is null;
        _plugins = plugins ?? new PluginRegistry(restarted, leaseTiming: leaseTiming);
        _beforeGraphCommit = beforeGraphCommit;
        _leaseTiming = leaseTiming;
        _meter = meter ?? new LiveMeter();
        _playback = playback;
        _audioClick = new EngineAudioClickSource(playback);
        _backend = backend;
        _test = test;
        _timeline = new EngineTimeline(playback);
        if (startThread)
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "Bluestone engine audio" };
            _thread.Start();
        }
    }

    /// <summary>
    /// Raised on the audio thread, under its lock, with the plugin instruments of every graph it plays (by device, with
    /// the frames from each one's output to the master), and with none when the device closes: live routes into them
    /// become their live sources.
    /// </summary>
    public Action<IReadOnlyDictionary<Guid, (PluginNode Node, int DelayToMaster)>>? InstrumentsChanged { get; set; }

    internal MidiEngine? RouteOwner { get; init; }

    public Action<IReadOnlyList<PluginNode>>? InstrumentsRetired { get; set; }

    /// <summary>For tests: posts a channel message on a track's live route, as input received at the given time.</summary>
    public Func<Guid, byte, byte, byte, TimeSpan, bool>? PostLive { get; set; }

    /// <summary>The engine rendering now, if a device is open.</summary>
    internal AudioEngine? Engine => Volatile.Read(ref _engine);

    /// <summary>Whether <paramref name="message"/> is an audio command.</summary>
    public static bool Handles(EngineMessage message) => message is SetAudio or SetMixerMeterSettings or LoadAudioGraph or TestRender or WatchJunctions or ResetLiveLatencyWindow or BeginLiveModelCapture or EndLiveModelCapture;

    /// <summary>
    /// Queues one command from Bluestone for the audio thread, in order: the control thread never waits for a device to
    /// open or a graph to be realized. The control thread only.
    /// </summary>
    public void Apply(EngineMessage message)
    {
        // Watching changes flags the audio thread reads; it never waits behind a device that is opening.
        if (message is WatchJunctions watch)
        {
            // Under the gate a realizer being created either sees the new set or is already published to receive it.
            lock (_watchGate)
            {
                _watched = watch.Keys.IsDefault ? [] : [.. watch.Keys];
                Volatile.Read(ref _realizer)?.Watch(_watched);
            }

            return;
        }

        lock (_queues)
        {
            if (message is LoadAudioGraph load)
            {
                _newestGraph = Math.Max(_newestGraph, load.GraphId);
            }

            _work.Enqueue(message);
        }

        _wake.Set();
    }

    /// <summary>The device's state when it changed, graphs read, test renders done, and the latest meters. The sender thread only; it never waits for the audio thread.</summary>
    public void Report(Action<EngineMessage> send)
    {
        List<EngineMessage>? messages = null;
        lock (_queues)
        {
            while (_outbox.TryDequeue(out var message))
            {
                (messages ??= []).Add(message);
            }

            if (_meters is { } meters)
            {
                (messages ??= []).Add(meters);
                _meters = null;
            }
        }

        messages?.ForEach(send);
    }

    /// <summary>Does the audio thread's queued work now, on the calling thread. For hosts started without the thread.</summary>
    internal void RunPending()
    {
        while (TakeWork() is { } work)
        {
            Do(work);
        }

        lock (_gate)
        {
            ResumeHandoffDeferredGraph();
        }
    }

    public void Dispose()
    {
        _running = false;
        _wake.Set();
        _thread?.Join();
        lock (_gate)
        {
            Close();
            ReclaimGraphs(abandoning: true);
        }

        if (_ownsPlugins)
        {
            _plugins.Dispose();
        }

        _wake.Dispose();
    }

    private void Run()
    {
        var checkedAt = Stopwatch.GetTimestamp();
        var meteredAt = checkedAt;
        while (_running)
        {
            _wake.WaitOne(Volatile.Read(ref _engine) is null ? CheckInterval : MeterInterval);
            RunPending();
            if (Stopwatch.GetElapsedTime(meteredAt) >= MeterInterval)
            {
                meteredAt = Stopwatch.GetTimestamp();
                lock (_gate)
                {
                    FollowLiveInput();
                    if (_engine is null)
                    {
                        _pluginReleases.Advance();
                    }

                    ReclaimGraphs();
                    if (Meters() is { } meters)
                    {
                        lock (_queues)
                        {
                            _meters = meters;
                        }
                    }
                }
            }

            if (Stopwatch.GetElapsedTime(checkedAt) >= CheckInterval)
            {
                checkedAt = Stopwatch.GetTimestamp();
                lock (_gate)
                {
                    Align();
                    CheckDevice();
                    FallBack();
                    PostStatus();
                }
            }
        }
    }

    private EngineMessage? TakeWork()
    {
        lock (_queues)
        {
            return _work.TryDequeue(out var work) ? work : null;
        }
    }

    private void Do(EngineMessage work)
    {
        switch (work)
        {
            case SetAudio audio:
                lock (_gate)
                {
                    Configure(audio);
                    PostStatus();
                }

                break;
            case SetMixerMeterSettings settings:
                lock (_gate)
                {
                    var configured = new MixerMeterSettings((MixerMeterMode)settings.Mode, settings.VuReferenceDbfs);
                    configured.Validate();
                    _mixerMeterSettings = configured;
                    _realizer?.SetMixerMeterSettings(configured);
                }

                break;
            case ResetLiveLatencyWindow:
                RouteOwner?.Meter.ResetPercentileWindow();
                break;
            case BeginLiveModelCapture begin:
                {
                    var started = RouteOwner?.Meter.ModelCapture.Begin(begin.Id) == true;
                    Post(new LiveModelCaptureStarted(begin.Id, started ? null : "A live model capture is already active or unavailable."));
                    break;
                }
            case EndLiveModelCapture end:
                {
                    var capture = RouteOwner?.Meter.ModelCapture;
                    if (capture is not null && capture.TryEnd(end.Id, out var samples, out var overflow))
                    {
                        Post(new LiveModelCaptureResult(end.Id, samples, overflow, null));
                    }
                    else
                    {
                        Post(new LiveModelCaptureResult(end.Id, [], 0, "No matching live model capture is active."));
                    }

                    break;
                }
            case LoadAudioGraph load:
                Load(load);
                break;
            case TestRender render:
                lock (_gate)
                {
                    Post(new TestRendered(render.Id, TestRenderNow(render)));
                }

                break;
        }
    }

    private void Post(EngineMessage message)
    {
        lock (_queues)
        {
            _outbox.Enqueue(message);
        }
    }

    // The device's state, if it changed, and a new device problem as an engine problem. Under _gate.
    private void PostStatus()
    {
        if (!_statusChanged)
        {
            return;
        }

        _statusChanged = false;
        var status = Status();
        Post(status);
        if (status.Problem is { } problem && problem != _reportedProblem)
        {
            Post(new EngineProblem(-1, problem, EngineProblemArea.Audio));
        }

        _reportedProblem = status.Problem;
    }

    // Under _gate.
    private void Configure(SetAudio audio)
    {
        var previous = _wanted;
        _wanted = audio;
        _statusChanged = true;
        if (!audio.Enabled)
        {
            Close();
            _problem = null;
            _waitingReason = null;
            _onFallback = false;
            _nextAsioRetryMilliseconds = 0;
            return;
        }

        if (previous is { Enabled: true } && previous.DeviceId == audio.DeviceId && previous.SampleRate == audio.SampleRate && previous.BufferFrames == audio.BufferFrames
            && previous.QueuedFrames == audio.QueuedFrames && previous.MaxBlockFrames == audio.MaxBlockFrames && previous.Host == audio.Host)
        {
            if (_engine is { } engine)
            {
                engine.TestTone = audio.TestTone ? new ToneNode(440, 0.125) : null;
            }

            return;
        }

        Close();
        _wantedName = null;
        _waitingReason = null;
        _onFallback = false;
        _nextAsioRetryMilliseconds = 0;
        Recover(null);
    }

    // Opens the chosen device, or the default in its place, or nothing (and waits). Under _gate.
    private void Recover(string? lost)
    {
        var wanted = _wanted!;
        _devicesTried = DeviceList();
        _statusChanged = true;
        if (TryOpen(wanted, wanted.DeviceId, out var problem))
        {
            _wantedName = wanted.DeviceId is null ? null : Name(wanted.DeviceId);
            _waitingReason = null;
            _problem = null;
            _onFallback = false;
            _nextAsioRetryMilliseconds = 0;
        }
        else if (wanted.Host == "ASIO" && _output is not null && _onFallback)
        {
            _nextAsioRetryMilliseconds = Environment.TickCount64 + AsioRetryIntervalMilliseconds;
            _waitingReason = null;
            var unavailable = wanted.DeviceId is null ? "ASIO" : Name(wanted.DeviceId);
            _problem = $"{unavailable} is not available ({problem}). Continuing on the fallback output until it returns.";
            _onFallback = true;
        }
        else if (wanted.Host == "ASIO" && TryOpen(wanted with { Host = "WASAPI" }, null, out _))
        {
            _nextAsioRetryMilliseconds = Environment.TickCount64 + AsioRetryIntervalMilliseconds;
            _waitingReason = null;
            var unavailable = wanted.DeviceId is null ? "ASIO" : Name(wanted.DeviceId);
            _problem = $"{unavailable} is not available ({problem}). Playing through WASAPI until it returns.";
            _onFallback = true;
        }
        else if (wanted.Host != "ASIO" && wanted.DeviceId is not null && (_onFallback && _output is not null || TryOpen(wanted, null, out _)))
        {
            if (wanted.Host == "ASIO")
            {
                _nextAsioRetryMilliseconds = Environment.TickCount64 + AsioRetryIntervalMilliseconds;
            }

            _waitingReason = null;
            var fallback = wanted.Host == "ASIO" ? "the ASIO default output" : "the system default output";
            _problem = $"{Name(wanted.DeviceId)} is not available ({problem}). Playing through {fallback} until it returns.";
            _onFallback = true;
        }
        else if (_output is null)
        {
            if (wanted.Host == "ASIO")
            {
                _nextAsioRetryMilliseconds = Environment.TickCount64 + AsioRetryIntervalMilliseconds;
            }

            _waitingReason = lost ?? _waitingReason ?? problem;
            _problem = $"{_waitingReason} Audio starts by itself when the device is available, or choose another device.";
            _onFallback = false;
        }
    }

    // Under _gate.
    private bool TryOpen(SetAudio wanted, string? deviceId, out string? problem)
    {
        problem = null;
        if (deviceId is not null && _output is not null && !Listed(deviceId))
        {
            problem = "it is not connected";
            return false;
        }

        IAudioOutput output;
        var request = new AudioStreamRequest(deviceId, wanted.SampleRate, wanted.BufferFrames, QueuedFrames: wanted.QueuedFrames, Host: wanted.Host);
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
        var block = AudioBlockSize.For(output.Status.DeviceBufferFrames, wanted.BufferFrames, wanted.MaxBlockFrames);
        var engine = new AudioEngine(rate, block, streamFromDisk: !_test, audioClick: _audioClick, trackRetirements: true)
        {
            TestTone = wanted.TestTone ? new ToneNode(440, 0.125) : null,
            CollectBudgetShare = CollectShare,
            PluginReleases = _pluginReleases,
        };
        var device = Math.Max(Math.Max(wanted.BufferFrames, output.Status.MaxBufferFrames), block);
        engine.Transport.Follow(_timeline, ToleranceFrames(rate, device, block));
        var realizer = new AudioGraphRealizer(rate, block, ProcessorFor, EventNodeFor);
        realizer.SetMixerMeterSettings(_mixerMeterSettings);
        lock (_watchGate)
        {
            realizer.Watch(_watched);
            Volatile.Write(ref _realizer, realizer);
        }
        _liveQueue = false;
        Volatile.Write(ref _engine, engine);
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

        // The graph Bluestone described last plays again if it was described for this stream.
        if (_lastGraph is { } last)
        {
            Realize(last.Load, last.Description, GraphRequest.Replay);
        }

        if (_deferredGraph is { } deferred && deferred.Load.SampleRate == rate && deferred.Load.BlockFrames == block)
        {
            _deferredGraph = null;
            Realize(deferred.Load, deferred.Description, GraphRequest.Deferred);
        }

        return true;
    }

    private static int ToleranceFrames(int rate, int deviceFrames, int blockFrames) => Math.Max(rate / 100, 2 * (deviceFrames + blockFrames));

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

    // Closes the stream and the engine, keeping what was asked for. Under _gate.
    private void Close()
    {
        _output?.Dispose();
        _output = null;
        _slot.Engine = null;
        var engine = Interlocked.Exchange(ref _engine, null);
        engine?.Dispose();
        var old = Interlocked.Exchange(ref _realizer, null);
        old?.Dispose();
        var empty = new Dictionary<Guid, (PluginNode, int)>();
        var release = PrepareReleases(empty, engine?.BlockFrames ?? 0);
        if (RouteOwner is { } midi)
        {
            var clear = midi.PrepareInstruments(null, null, empty, static () => { }, release.Pending, release.Jobs);
            while (clear() is { } result && result != MidiEngine.RoutingCommit.Published)
            {
                if (result == MidiEngine.RoutingCommit.Stale)
                {
                    clear = midi.PrepareInstruments(null, null, empty, static () => { }, release.Pending, release.Jobs);
                }

                Thread.Yield();
            }
        }

        InstrumentsChanged?.Invoke(empty);
        QueueReleases(release, default, []);
        _graphLeases = [];
        _graphInstruments = [];
        ReclaimGraphs();
        _statusChanged = true;
    }

    // Notices a lost device and replaces it, or opens the chosen device again once it is back. Under _gate.
    private void CheckDevice()
    {
        if (_wanted is not { Enabled: true } wanted)
        {
            return;
        }

        if (_output is { } output && Failed(output))
        {
            var lost = _onFallback ? "The system default output" : Name(wanted.DeviceId);
            Close();
            _onFallback = false;
            Recover($"{lost} stopped (it may have been disconnected).");
            return;
        }

        if (wanted.Host == "ASIO" && (_output is null || _onFallback) && Environment.TickCount64 >= _nextAsioRetryMilliseconds)
        {
            if (WantedDeviceListed(wanted))
            {
                Recover(null);
            }
            else
            {
                _nextAsioRetryMilliseconds = Environment.TickCount64 + AsioRetryIntervalMilliseconds;
                if (_output is null && DeviceList() != _devicesTried)
                {
                    Recover(null);
                }
            }

            return;
        }

        if ((_output is null && wanted.Host != "ASIO" && DeviceList() != _devicesTried)
            || (_onFallback && wanted.Host != "ASIO" && wanted.DeviceId is not null && Listed(wanted.DeviceId)))
        {
            Recover(null);
        }
    }

    // Moves the playback transport towards the audio by half the measured difference (ADR 0032). Under _gate.
    private void Align()
    {
        if (_engine is not { } engine || _output is null)
        {
            return;
        }

        var (average, callbacks) = engine.Transport.TakeDrift();
        if (callbacks >= 10 && Math.Abs(average) >= 1)
        {
            _playback.Nudge(TimeSpan.FromSeconds(average / 2 / engine.SampleRate));
        }
    }

    private void Load(LoadAudioGraph load)
    {
        AudioGraphDescription? description = null;
        string? unreadable = null;
        lock (_queues)
        {
            if (load.GraphId < _newestGraph)
            {
                // A newer graph is on its way: this one is skipped, but its file can go.
                _outbox.Enqueue(new AudioGraphLoaded(load.GraphId, false, 0, []));
                return;
            }
        }

        try
        {
            description = AudioGraphImage.Read(File.ReadAllBytes(load.Path));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            unreadable = $"The engine could not read the audio graph: {ex.Message}";
        }

        lock (_gate)
        {
            if (description is null)
            {
                Post(new AudioGraphLoaded(load.GraphId, false, 0, [Shorten(unreadable!)]));
                return;
            }

            Realize(load, description, GraphRequest.External);
        }
    }

    private enum GraphRequest { External, Deferred, Replay }

    // Under _gate. Replay restores the accepted graph; it does not compete in the external request sequence.
    private void Realize(LoadAudioGraph load, AudioGraphDescription description, GraphRequest request)
    {
        var acknowledge = request == GraphRequest.External;
        if (_engine is not { } engine || _realizer is not { } realizer || engine.SampleRate != load.SampleRate || engine.BlockFrames != load.BlockFrames)
        {
            if (acknowledge)
            {
                lock (_queues)
                {
                    if (load.GraphId >= _newestGraph)
                    {
                        _deferredGraph = (load, description);
                    }
                }
                Post(new AudioGraphLoaded(load.GraphId, false, 0, []));
            }

            return;
        }

        if (!realizer.StateHandoffsReady)
        {
            DeferForStateHandoff(load, description, request);
            return;
        }

        var prepare = _leaseTiming.Start();
        _attachProblems.Clear();
        var candidate = new Dictionary<Guid, PluginRegistry.Lease>();
        var commands = new Dictionary<Guid, DescribedPluginLink>();
        try
        {
            foreach (var node in description.Nodes)
            {
                if (node.Link is not { } link || node.Kind != DescribedNodeKind.Plugin)
                {
                    continue;
                }

                if (link.Shape.MaxFrames < engine.BlockFrames || !commands.TryAdd(node.Key, link))
                {
                    throw new InvalidOperationException($"{node.Name}: the graph describes a duplicate device or incompatible block size.");
                }

                candidate.Add(node.Key, _plugins.Acquire(node.Key, default, node.Name, link, _attachProblems));
            }

            foreach (var (key, lease) in _graphLeases)
            {
                if (description.Retained.Contains(key) && !candidate.ContainsKey(key))
                {
                    candidate.Add(key, lease.Retain());
                }
            }
        }
        catch (InvalidOperationException ex)
        {
            _leaseTiming.Record(LeasePhase.GraphPrepareRejected, prepare, load.GraphId);
            Drop(candidate);
            if (acknowledge)
            {
                Post(new AudioGraphLoaded(load.GraphId, false, 0, [Shorten(ex.Message)]));
            }

            return;
        }

        lock (_queues)
        {
            if (request != GraphRequest.Replay && load.GraphId < _newestGraph)
            {
                if (acknowledge)
                {
                    _outbox.Enqueue(new AudioGraphLoaded(load.GraphId, false, 0, []));
                }
            }
            else
            {
                _preparingLeases = candidate;
            }
        }

        if (_preparingLeases is null)
        {
            _leaseTiming.Record(LeasePhase.GraphPrepareRejected, prepare, load.GraphId);
            Drop(candidate);
            return;
        }

        AudioGraphRealizer.PreparedGraph prepared;
        try
        {
            prepared = realizer.PrepareGraph(description, node =>
            {
                var lease = candidate[node.Key];
                return (lease.PreparedLatency, lease.Activate, () => lease.CanActivate);
            });
        }
        catch
        {
            _leaseTiming.Record(LeasePhase.GraphPrepareRejected, prepare, load.GraphId);
            Drop(candidate);
            throw;
        }
        finally
        {
            _preparingLeases = null;
        }

        var realized = prepared.Realization;
        // Routes bind to the new graph's nodes before it renders, so its first block already plays them (and listens to
        // its sources). Every plugin node takes part, whether or not its audio reaches the master: a run-time source's
        // events may go on while its own audio goes nowhere (ADR 0056).
        var instruments = new Dictionary<Guid, (PluginNode, int)>();
        foreach (var key in commands.Keys)
        {
            if (prepared.PluginNodes.TryGetValue(key, out var node))
            {
                instruments[key] = (node, realized.Graph.DelayToMasterOf(node) ?? 0);
            }
        }

        var release = PrepareReleases(instruments, engine.BlockFrames);
        realized.Graph.PrepareReleaseBarriers(instruments.Where(p => release.Pending.ContainsKey(p.Key))
            .ToDictionary(p => p.Value.Item1, p => release.Pending[p.Key]));
        engine.PreparePublication(realized.Graph);
        var committed = false;
        AudioEngine.RenderFence readers = default;
        var install = RouteOwner?.PrepareInstruments(engine, realized.Graph, instruments, Publish, release.Pending, release.Jobs, load.GraphId,
            () => engine.IsPreparedPublicationCurrent(realized.Graph));
        _leaseTiming.Record(LeasePhase.GraphPrepare, prepare, load.GraphId);
        _beforeGraphCommit?.Invoke(load);
        while (true)
        {
            MidiEngine.RoutingCommit result;
            lock (_queues)
            {
                if (request != GraphRequest.Replay && load.GraphId < _newestGraph)
                {
                    if (acknowledge)
                    {
                        _outbox.Enqueue(new AudioGraphLoaded(load.GraphId, false, 0, []));
                    }

                    break;
                }

                if (install is null)
                {
                    InstrumentsChanged?.Invoke(instruments);
                    Publish();
                    break;
                }

                result = install();
                if (result == MidiEngine.RoutingCommit.Published)
                {
                    break;
                }
            }

            if (result == MidiEngine.RoutingCommit.Stale)
            {
                var reprepare = _leaseTiming.Start();
                engine.PreparePublication(realized.Graph);
                install = RouteOwner!.PrepareInstruments(engine, realized.Graph, instruments, Publish, release.Pending, release.Jobs, load.GraphId,
                    () => engine.IsPreparedPublicationCurrent(realized.Graph));
                _leaseTiming.Record(LeasePhase.GraphReprepare, reprepare, load.GraphId);
            }

            Thread.Yield();
        }

        if (!committed)
        {
            prepared.Abort();
            Drop(candidate);
            return;
        }

        RouteOwner?.ConfigureLiveInputs(LiveInputLatencies(description, prepared, realized));
        engine.WakeDiskReader();
        QueueReleases(release, readers, prepared.RetiredClips);
        _graphInstruments = instruments;
        _graphLeases = candidate;
        _lastGraph = (load, description);
        ReclaimGraphs();
        if (acknowledge)
        {
            var problems = realized.Problems.Concat(_attachProblems).Distinct().Take(EngineLimits.MaxGraphProblems).Select(Shorten);
            Post(new AudioGraphLoaded(load.GraphId, true, realized.Graph.LatencyFrames, [.. problems]));
        }

        void Publish()
        {
            prepared.Commit();
            engine.CommitPublication(realized.Graph);
            readers = engine.RetireReaders();
            prepared.ArmStateHandoffs(readers);
            committed = true;
        }
    }

    private void DeferForStateHandoff(LoadAudioGraph load, AudioGraphDescription description, GraphRequest request)
    {
        if (_handoffDeferredGraph is { } current)
        {
            if (current.Request == GraphRequest.External && request != GraphRequest.External)
            {
                return;
            }

            if (request == GraphRequest.Replay && current.Request != GraphRequest.Replay)
            {
                return;
            }

            if (current.Request == GraphRequest.External && request == GraphRequest.External)
            {
                if (load.GraphId < current.Load.GraphId)
                {
                    Post(new AudioGraphLoaded(load.GraphId, false, 0, []));
                    return;
                }

                Post(new AudioGraphLoaded(current.Load.GraphId, false, 0, []));
            }
        }

        _handoffDeferredGraph = (load, description, request);
    }

    private void ResumeHandoffDeferredGraph()
    {
        if (_handoffDeferredGraph is not { } deferred
            || _realizer is not { StateHandoffsReady: true })
        {
            return;
        }

        _handoffDeferredGraph = null;
        Realize(deferred.Load, deferred.Description, deferred.Request);
    }

    // The realizer's plugin bridge: the registry's instance for the device, attached to the exchange the description
    // names, at the depth it asks for (1 for an instrument played live), kept while its shape stays the same so the node
    // keeps its note tracking. Under _gate.
    private AttachedPluginInstance? ProcessorFor(DescribedNode described) =>
        _preparingLeases?.GetValueOrDefault(described.Key)?.Instance;

    private sealed record ReleasePlan(Dictionary<Guid, PluginNode.Retirement> Pending, Dictionary<PluginNode, PluginNode.Retirement> Jobs);

    // A retired node's release block that a worker leaves pending this long fails, boundedly (#225).
    internal static readonly TimeSpan ReleaseTimeout = TimeSpan.FromMilliseconds(500);

    private ReleasePlan PrepareReleases(IReadOnlyDictionary<Guid, (PluginNode Node, int Delay)> instruments, int frames)
    {
        var bound = (long)(ReleaseTimeout.TotalSeconds * Stopwatch.Frequency);
        var pending = _pendingPluginReleases.Where(p => !p.Value.IsComplete).ToDictionary();
        var jobs = new Dictionary<PluginNode, PluginNode.Retirement>();
        foreach (var (key, entry) in _graphInstruments)
        {
            if (!ReferenceEquals(entry.Node, instruments.GetValueOrDefault(key).Node))
            {
                var job = new PluginNode.Retirement(entry.Node, frames, pending.GetValueOrDefault(key), bound);
                pending[key] = job;
                jobs.Add(entry.Node, job);
            }
        }

        return new(pending, jobs);
    }

    private void QueueReleases(ReleasePlan release, AudioEngine.RenderFence readers, IReadOnlyList<ClipPlayerNode> clips)
    {
        _pendingPluginReleases = release.Pending;
        if (_graphLeases.Count == 0 && release.Jobs.Count == 0 && clips.Count == 0)
        {
            return;
        }

        _retiredGraphs.Enqueue(new RetiredGraph(readers, _graphLeases, clips, release.Jobs, _lastGraph?.Load.GraphId ?? -1, _leaseTiming.Start()));
        foreach (var job in release.Jobs.Values)
        {
            _pluginReleases.Add(job, readers);
        }
    }

    private void ReclaimGraphs(bool abandoning = false)
    {
        const int budget = 16;
        var count = abandoning ? _retiredGraphs.Count : Math.Min(_retiredGraphs.Count, budget);
        for (var i = 0; i < count; i++)
        {
            var retired = _retiredGraphs.Dequeue();
            var poll = _leaseTiming.Start();
            var ready = retired.Fence.IsComplete && retired.Releases.Values.All(static job => job.IsComplete);
            _leaseTiming.Record(LeasePhase.GraphReclaimPoll, poll, retired.GraphId);
            if (!abandoning && !ready)
            {
                _retiredGraphs.Enqueue(retired);
                continue;
            }

            if (ready)
            {
                _leaseTiming.Record(LeasePhase.GraphRetireResidence, retired.QueuedAt, retired.GraphId);
            }

            foreach (var job in retired.Releases.Values)
            {
                if (job.Failed)
                {
                    Post(new EngineProblem(-1, Shorten($"{job.Name}: its worker did not complete its note releases in time, so the engine stopped playing it; notes it held may still sound."), EngineProblemArea.Audio));
                }
            }

            var reclaim = _leaseTiming.Start();
            InstrumentsRetired?.Invoke([.. retired.Releases.Keys]);
            var leaseCount = retired.Leases.Count;
            Drop(retired.Leases);
            foreach (var clip in retired.Clips)
            {
                clip.Dispose();
            }

            _leaseTiming.Record(LeasePhase.GraphReclaim, reclaim, retired.GraphId, leaseCount);
        }

        _plugins.Reclaim(abandoning ? int.MaxValue : budget);
    }

    private sealed record RetiredGraph(AudioEngine.RenderFence Fence, Dictionary<Guid, PluginRegistry.Lease> Leases,
        IReadOnlyList<ClipPlayerNode> Clips, Dictionary<PluginNode, PluginNode.Retirement> Releases, long GraphId, long QueuedAt);

    private static void Drop(Dictionary<Guid, PluginRegistry.Lease> leases)
    {
        foreach (var lease in leases.Values)
        {
            lease.Dispose();
        }
    }

    // An instrument that missed its depth-1 deadline too often fell back to depth 2: its latency changed, so the graph is
    // realized again to compensate, and Bluestone is told. Any graph whose nodes' latency changed is realized again too.
    // Under _gate.
    private void FallBack()
    {
        foreach (var name in _plugins.TakeFallbacks())
        {
            Post(new EngineProblem(-1, Shorten($"{name} missed its live deadline {AttachedPluginInstance.MissesToFallBack} times, so it plays one block later until it is monitored again."), EngineProblemArea.Audio));
        }

        if (_engine is { } engine && engine.Graph.IsLatencyStale && _lastGraph is { } last)
        {
            Realize(last.Load, last.Description, GraphRequest.Replay);
        }
    }

    // The smaller live queue while live input plays a plugin instrument, and the playback queue again after a quiet
    // while (ADR 0035). Only when the device renders ahead. Under _gate.
    private void FollowLiveInput()
    {
        if (_output is not { QueuedFrames: > 0 } output || _wanted is not { LiveQueuedFrames: > 0 } wanted || wanted.LiveQueuedFrames >= wanted.QueuedFrames)
        {
            return;
        }

        var last = _meter.LastInput;
        var recent = last != 0 && Midi.Timing.SystemMonotonicClock.Instance.Now - TimeSpan.FromTicks(last) < LiveHold;
        if (recent && !_liveQueue)
        {
            output.SetQueuedFrames(wanted.LiveQueuedFrames);
            _liveQueue = true;
        }
        else if (!recent && _liveQueue)
        {
            output.SetQueuedFrames(wanted.QueuedFrames);
            _liveQueue = false;
        }
    }

    // Tests: the current graph from the song's start, through the device callback's render path. Under _gate.
    private string? TestRenderNow(TestRender render)
    {
        if (!_test)
        {
            return "Only an engine with the test audio device renders for tests.";
        }

        if (_engine is not { } engine || _wanted is not { } wanted)
        {
            return "No audio device is open.";
        }

        engine.Transport.Follow(null, 0);
        engine.Transport.Play(0);

        // Offline is faster than real time and not paced like a device: collects wait their full collect wait, so the
        // samples do not depend on how busy the machine is.
        engine.CollectBudgetShare = 0;
        try
        {
            // Whole blocks, so the next render starts on a block boundary as this one did.
            var frames = (render.Frames + engine.BlockFrames - 1) / engine.BlockFrames * engine.BlockFrames;
            var samples = new float[frames * 2];
            var driver = new OfflineAudioDriver(engine) { StartTimestamp = Stopwatch.GetTimestamp() };
            var notes = render.Notes.IsDefault ? [] : render.Notes;
            for (var done = 0; done < frames; done += render.CallbackFrames)
            {
                var count = Math.Min(render.CallbackFrames, frames - done);

                // Live input arriving just before this callback, its timestamp the given lead before the callback is heard.
                foreach (var note in notes)
                {
                    if (note.Frame >= done && note.Frame < done + count)
                    {
                        var heard = Stopwatch.GetElapsedTime(0, driver.NextTimestamp);
                        if (PostLive?.Invoke(note.Track, note.Status, note.Data1, note.Data2,
                                heard - TimeSpan.FromTicks(note.Lead)) != true)
                        {
                            return $"Live input track {note.Track} has no prepared graph source or its ingress is full.";
                        }
                    }

                }

                driver.Render(samples.AsSpan(done * 2, count * 2), count);
            }

            File.WriteAllBytes(render.Path, MemoryMarshal.AsBytes(samples.AsSpan(0, render.Frames * 2)).ToArray());
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
        finally
        {
            engine.CollectBudgetShare = CollectShare;
            engine.Transport.Stop();
            engine.Transport.Follow(_timeline, ToleranceFrames(engine.SampleRate, Math.Max(wanted.BufferFrames, engine.BlockFrames), engine.BlockFrames));
        }
    }

    private EventNode? EventNodeFor(DescribedNode described) =>
        described.Kind == DescribedNodeKind.LiveInput
            ? RouteOwner?.LiveInputNode(described.Key)
            : BuiltInEventNode.Create(described);

    private static Dictionary<Guid, int> LiveInputLatencies(AudioGraphDescription description,
        AudioGraphRealizer.PreparedGraph prepared, AudioGraphRealization realization)
    {
        var outgoing = new List<int>[description.Nodes.Length];
        foreach (var step in description.Steps)
        {
            if (step.Kind == DescribedStepKind.WireEvents)
            {
                (outgoing[step.A] ??= []).Add(step.B);
            }
        }

        var result = new Dictionary<Guid, int>();
        for (var source = 0; source < description.Nodes.Length; source++)
        {
            if (description.Nodes[source].Kind != DescribedNodeKind.LiveInput)
            {
                continue;
            }

            var best = int.MaxValue;
            var path = new HashSet<int> { source };
            Visit(source, 0);
            result[description.Nodes[source].Key] = best == int.MaxValue ? 0 : best;

            void Visit(int current, long latency)
            {
                if (outgoing[current] is not { } targets)
                {
                    return;
                }

                foreach (var target in targets)
                {
                    if (!path.Add(target))
                    {
                        continue;
                    }

                    var described = description.Nodes[target];
                    var nodeLatency = described.Kind == DescribedNodeKind.Plugin
                        ? realization.LatencyFrames.GetValueOrDefault(described.Key)
                        : 0;
                    var total = latency + nodeLatency;
                    if (described.Kind == DescribedNodeKind.Plugin
                        && prepared.PluginNodes.TryGetValue(described.Key, out var plugin)
                        && realization.Graph.DelayToMasterOf(plugin) is { } delay)
                    {
                        best = (int)Math.Min(best, Math.Min(int.MaxValue, total + delay));
                    }

                    Visit(target, total);
                    path.Remove(target);
                }
            }
        }

        return result;
    }

    // Under _gate.
    private AudioDeviceStatus Status()
    {
        var state = _output is not null ? (_onFallback ? AudioDeviceState.Fallback : AudioDeviceState.Running)
            : _wanted is { Enabled: true } ? AudioDeviceState.Waiting
            : AudioDeviceState.Off;
        var problem = _problem is null ? null : Shorten(_problem);
        return _output is { } output && _engine is { } engine
            ? new AudioDeviceStatus(_wanted?.Request ?? 0, state, problem, output.SampleRate, output.Channels, engine.BlockFrames, output.QueuedFrames, output.RenderThreadPolicy, output.Status.DeviceBufferFrames)
            : new AudioDeviceStatus(_wanted?.Request ?? 0, state, problem, 0, 0, 0, 0, null);
    }

    // The meters and the stream's figures, while a stream is open. Under _gate; the meters themselves are read lock-free.
    private AudioStatus? Meters()
    {
        if (_output is not { } output || _engine is not { } engine || _realizer is not { } realizer)
        {
            return null;
        }

        AudioStreamStatus stream;
        try
        {
            stream = output.Status;
        }
        catch (Exception ex) when (ex is AudioDeviceException or ObjectDisposedException)
        {
            return null;
        }

        var strips = ImmutableArray.CreateBuilder<StripMeter>();
        foreach (var (key, state) in realizer.Strips)
        {
            if (strips.Count < EngineLimits.MaxMeters)
            {
                strips.Add(new StripMeter(key, Meter(state.Meter.ReadLevel())));
            }
        }

        var failed = 0L;
        foreach (var node in realizer.PluginNodes.Values)
        {
            failed += node.FailedBlocks;
        }

        var graph = engine.Graph;
        var counters = new AudioCounters(
            stream.Callbacks,
            stream.Xruns,
            stream.Discontinuities,
            stream.LateRenders,
            stream.QueueUnderrunFrames,
            engine.Statistics.Faults,
            stream.RenderMax.Ticks,
            stream.OutputLatency.Ticks,
            failed,
            graph.LatencyFrames,
            output.QueuedFrames,
            _liveQueue,
            (int)stream.CallbackThreadPolicy);
        var junctions = ImmutableArray.CreateBuilder<StripMeter>();
        foreach (var (key, meter) in realizer.WatchedJunctions)
        {
            if (junctions.Count < EngineLimits.MaxWatchedJunctions)
            {
                junctions.Add(new StripMeter(key, Meter(meter.Read())));
            }
        }

        return new AudioStatus(Meter(realizer.Master.Meter.ReadLevel()), strips.ToImmutable(), counters, _meter.Read(_plugins.DeadlineMisses)) { Junctions = junctions.ToImmutable() };
    }

    private static MeterSpec Meter(MeterReading reading) =>
        new(Level(reading.PeakLeft), Level(reading.PeakRight), Level(reading.RmsLeft), Level(reading.RmsRight))
        {
            LastOverTimestamp = reading.LastOverTimestamp,
        };

    private static MeterSpec Meter(MixerMeterReading reading) =>
        new(Level(reading.PeakRms.PeakLeft), Level(reading.PeakRms.PeakRight), Level(reading.PeakRms.RmsLeft), Level(reading.PeakRms.RmsRight))
        {
            DisplayMode = (byte)reading.Mode,
            LeftValue = reading.LeftValue,
            RightValue = reading.RightValue,
            IsReady = reading.IsReady,
            LastOverTimestamp = reading.PeakRms.LastOverTimestamp,
        };

    private static float Level(float value) => float.IsFinite(value) && value > 0 ? value : 0;

    private static string Shorten(string text) => text.Length <= MaxProblemLength ? text : text[..MaxProblemLength] + "…";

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

    private bool WantedDeviceListed(SetAudio settings)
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

    /// <summary>The playback engine's transport as the audio engine's timeline: the song time heard at a moment (ADR 0032).</summary>
    private sealed class EngineTimeline(PlaybackEngine playback) : IAudioTimeline
    {
        public bool TryGetPosition(long timestamp, out TimelinePosition position)
        {
            if (!playback.TryGetAudioSongTimeAt(Stopwatch.GetElapsedTime(0, timestamp), out var song))
            {
                position = default;
                return false;
            }

            position = new TimelinePosition(song.SongTime.TotalSeconds, song.LoopStart.TotalSeconds, song.LoopEnd.TotalSeconds, song.BeatsPerMinute, song.ClickGeneration);
            return true;
        }
    }

    private sealed class EngineAudioClickSource(IAudioMetronome metronome) : IAudioClickSource
    {
        public bool TryGetClick(TimeSpan from, TimeSpan until, long clickGeneration, out AudioClickEvent click, out bool ready)
        {
            var found = metronome.TryGetAudioClick(from, until, clickGeneration, out var scheduled, out ready);
            click = found ? new AudioClickEvent(scheduled.Timestamp, scheduled.Downbeat) : default;
            return found;
        }
    }

    /// <summary>The renderer the device holds; the engine behind it is set once the device's rate is known.</summary>
    private sealed class RendererSlot : IAudioRenderer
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
