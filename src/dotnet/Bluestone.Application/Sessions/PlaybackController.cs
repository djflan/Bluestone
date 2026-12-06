using System.Collections.Immutable;
using System.Diagnostics;
using Bluestone.Application.Editing;
using Bluestone.Application.Engine;
using Bluestone.Application.Live;
using Bluestone.Application.Recording;
using Bluestone.Application.Routing;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Midi.Wire;
using Bluestone.Playback;
using Bluestone.Profiles;
using Bluestone.Signal;

namespace Bluestone.Application.Sessions;

/// <summary>When the audio metronome clicks. Count-ins click whenever the metronome is on.</summary>
public enum MetronomeMode
{
    Off,
    WhileRecording,
    Always,
}

/// <summary>Metronome preferences.</summary>
/// <param name="Mode">When beats click during playback.</param>
public sealed record MetronomeSettings(MetronomeMode Mode = MetronomeMode.WhileRecording);

/// <summary>How a take is recorded.</summary>
/// <param name="CountInBars">Bars to count in before recording from a stop; 0 for none.</param>
/// <param name="Replace">Replace what is already on the track in the recorded range, rather than merging (overdub).</param>
public sealed record RecordOptions(int CountInBars = 1, bool Replace = false);

/// <summary>
/// Connects a <see cref="ProjectSession"/> to MIDI outputs and the playback engine. It keeps routes
/// resolved as endpoints come and go, keeps outputs open for the endpoints in use, and recompiles the
/// plan after every edit, including while playing.
/// </summary>
/// <remarks>
/// Playback runs in one of two places (<see cref="Transport"/>): in this process, on a <see cref="PlaybackThread"/>
/// (the default), or in the engine process (ADR 0044) through an <see cref="EnginePlayback"/>. With the engine, it opens
/// platform outputs and inputs and runs live routes to external instruments with built-in devices; outputs and inputs
/// only Bluestone can reach are opened here and forwarded.
/// </remarks>
/// <remarks>Methods are intended to be called from one (UI) thread; endpoint notifications from other threads are marshalled through <see cref="RefreshAsync"/>.</remarks>
public sealed class PlaybackController : IAsyncDisposable
{
    private readonly ProjectSession _session;
    private readonly EndpointDirectory _endpoints;
    private readonly PlaybackThread? _thread;
    private readonly PlaybackEngine? _local;
    private readonly EnginePlayback? _remote;
    private long _startRequests;

    // Serializes the last step of starting (the check that no Stop came since, and the command) with Stop and with the
    // engine being lost, so the latest transport command always wins.
    private readonly Lock _startGate = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _graphSnapshotGate = new();
    private readonly Dictionary<EndpointId, IMidiOutput> _open = [];

    // _open as of the last refresh, for thru and audition, which run outside the refresh gate.
    private ImmutableDictionary<EndpointId, IMidiOutput> _published = ImmutableDictionary<EndpointId, IMidiOutput>.Empty;
    private ImmutableArray<EndpointId> _slots = [];
    private MetronomeSettings _metronome = new();
    private TrackId? _thruTrack;
    private IReadOnlyCollection<EndpointId>? _inputSelection;
    private RecordOptions _recordOptions = new();
    private HeldKey? _audition;
    private readonly IMonotonicClock _clock;
    private long _takeWraps;

    // Orders output-slot changes and metronome settings sent to the engine.
    private readonly Lock _engineGate = new();

    /// <param name="session">The project being played.</param>
    /// <param name="endpoints">Every available MIDI provider.</param>
    /// <param name="profiles">Installed device profiles.</param>
    /// <param name="clock">The monotonic clock shared with the endpoints.</param>
    /// <param name="options">Scheduler options.</param>
    /// <param name="startThread">False to drive <see cref="PlaybackEngine.Pump"/> manually (tests).</param>
    /// <param name="playbackThreadSetup">Platform setup run on the playback thread, e.g. real-time scheduling (see ADR 0012).</param>
    /// <param name="playbackPreciseSleep">The platform's sub-millisecond sleep for the playback thread, if it has one (ADR 0043).</param>
    public PlaybackController(ProjectSession session, EndpointDirectory endpoints, ProfileCatalog profiles, IMonotonicClock clock, PlaybackOptions? options = null, bool startThread = true, Action? playbackThreadSetup = null, Action<TimeSpan>? playbackPreciseSleep = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
        Profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _local = new PlaybackEngine(clock, session.Project.Sequence.TempoMap, options);
        Transport = _local;
        Live = new LiveInput(_local, clock);
        Recorder = new MidiRecorder(_local, Live);
        _thread = startThread ? new PlaybackThread(_local, playbackThreadSetup, playbackPreciseSleep) : null;
        if (startThread)
        {
            Live.Start();
        }
    }

    /// <summary>Plays through the engine process (ADR 0044): <paramref name="engine"/> must be attached to its supervisor.</summary>
    /// <param name="session">The project being played.</param>
    /// <param name="endpoints">Every available MIDI provider.</param>
    /// <param name="profiles">Installed device profiles.</param>
    /// <param name="engine">The engine's playback; its clock is the system's monotonic clock, which the endpoints must share.</param>
    /// <param name="startLiveThread">False to pump live routes Bluestone runs by hand (tests).</param>
    public PlaybackController(ProjectSession session, EndpointDirectory endpoints, ProfileCatalog profiles, EnginePlayback engine, bool startLiveThread = true)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
        Profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
        _remote = engine ?? throw new ArgumentNullException(nameof(engine));
        _clock = engine.Clock;
        Transport = engine;
        Live = new LiveInput(engine, _clock, engine);
        Recorder = new MidiRecorder(engine, Live);
        engine.EngineLost += (_, _) =>
        {
            bool recording;
            lock (_startGate)
            {
                recording = Recorder.IsRecording;
            }

            if (recording)
            {
                RecordingInterrupted?.Invoke(this, EventArgs.Empty);
            }
        };
        if (startLiveThread)
        {
            Live.Start();
        }
    }

    /// <summary>The transport: the in-process engine, or the engine process's.</summary>
    public IPlaybackTransport Transport { get; }

    /// <summary>The in-process engine, for driving it by hand in tests.</summary>
    /// <exception cref="InvalidOperationException">Playback runs in the engine process.</exception>
    public PlaybackEngine Engine => _local ?? throw new InvalidOperationException("Playback runs in the engine process.");

    /// <summary>Whether playback runs in the engine process.</summary>
    public bool UsesEngineProcess => _remote is not null;

    /// <summary>Live input through the devices on each track's live route (ADR 0035). Without a live thread (tests), call <see cref="LiveInput.Pump"/>.</summary>
    public LiveInput Live { get; }

    /// <summary>MIDI input, thru, and take capture.</summary>
    public MidiRecorder Recorder { get; }

    public MetronomeSettings Metronome => _metronome;

    /// <summary>Problems opening MIDI inputs during the last refresh.</summary>
    public ImmutableArray<string> InputProblems { get; private set; } = [];

    public ProfileCatalog Profiles { get; private set; }

    /// <summary>The devices chains can run: built-ins, and plugin definitions as data (plugins run in workers).</summary>
    public DeviceCatalog Devices { get; private set; } = DeviceCatalog.BuiltIn;

    /// <summary>Every track's output as last resolved, in track order.</summary>
    public ImmutableArray<ResolvedTrackOutput> Tracks => Routing?.Tracks ?? [];

    /// <summary>Every external instrument as last resolved.</summary>
    public ImmutableArray<ResolvedInstrument> Instruments => Routing?.Instruments ?? [];

    /// <summary>The routing as last prepared, including the evaluated signal graph.</summary>
    public PreparedRouting? Routing { get; private set; }

    internal (PreparedRouting? Routing, LiveJunctionSnapshot Junctions) CaptureAudioGraphSnapshot(bool retainOutputs = false)
    {
        lock (_graphSnapshotGate)
        {
            return (Routing, Live.CaptureJunctions(retainOutputs));
        }
    }

    /// <summary>Problems opening outputs during the last refresh.</summary>
    public ImmutableArray<string> OutputProblems { get; private set; } = [];

    public ImmutableArray<PlanDiagnostic> PlanDiagnostics { get; private set; } = [];

    /// <summary>Raised after <see cref="Routing"/> or the prepared plan changes.</summary>
    public event EventHandler? Refreshed;

    /// <summary>
    /// The engine process stopped while a take was being recorded: the transport is stopped and input is no longer
    /// captured. Finish the take (<see cref="FinishRecording"/>) on the thread that edits the project. Any thread.
    /// </summary>
    public event EventHandler? RecordingInterrupted;

    public void UseProfiles(ProfileCatalog profiles) => Profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));

    public void UseDevices(DeviceCatalog devices) => Devices = devices ?? throw new ArgumentNullException(nameof(devices));

    /// <summary>
    /// Re-resolves routes against the current endpoints, opens and closes outputs as needed, and loads
    /// a freshly compiled plan into the engine. Call after edits and when endpoints change.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var project = _session.Project;
            var devices = Devices;
            var profiles = Profiles;
            var endpoints = _endpoints.GetEndpoints();

            // Out-of-process devices are asked over IPC while the graph is evaluated; keep that off the caller's thread.
            var prepared = !NeedsRendering(project, devices)
                ? PlaybackRouting.Prepare(project, devices, profiles, endpoints)
                : await Task.Run(() => PlaybackRouting.Prepare(project, devices, profiles, endpoints), cancellationToken).ConfigureAwait(false);
            var problems = ImmutableArray.CreateBuilder<string>();

            var slots = prepared.Slots;
            var stale = _slots.Any(id => !_open.TryGetValue(id, out var output) || output.State != EndpointState.Open);
            if (stale || !slots.SequenceEqual(_slots))
            {
                var outputs = new IMidiOutput?[slots.Length];
                for (var i = 0; i < outputs.Length; i++)
                {
                    outputs[i] = await GetOrOpenAsync(slots[i], problems, cancellationToken).ConfigureAwait(false);
                }

                lock (_engineGate)
                {
                    Transport.SetOutputs(outputs);
                    _slots = slots;
                }

            }

            var instruments = prepared.Instruments;
            lock (_graphSnapshotGate)
            {
                CloseUnused(slots);
                Volatile.Write(ref _published, _open.ToImmutableDictionary());
                Live.Update(project, devices, (id, port) => instruments.FirstOrDefault(i => i.Instrument.Id == id)?.FindPort(port) is { Endpoint.IsUsable: true } usable ? usable.Endpoint.Endpoint : null, Volatile.Read(ref _published));
                Routing = prepared;
            }
            ApplyMetronome();
            ApplyThru();
            InputProblems = await Recorder.SetInputsAsync(OpenInputAsync, WantedInputs(), cancellationToken).ConfigureAwait(false);

            var plan = prepared.Compile(project.Sequence);
            Transport.Load(plan);
            Transport.SetLoop(project.Loop.Active is { } loop ? new LoopRegion(loop.Start, loop.End) : null);
            PlanDiagnostics = [.. plan.Diagnostics];
            if (_remote is not null)
            {
                problems.AddRange(_remote.TakeProblems());
            }

            OutputProblems = problems.ToImmutable();
        }
        finally
        {
            _gate.Release();
        }

        Refreshed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>How long Play and Record wait for the engine process to be ready before they give up.</summary>
    public TimeSpan EngineReadyWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <exception cref="InvalidOperationException">The engine process is not ready (starting or restarting).</exception>
    public async Task PlayAsync(Tick? from = null, CancellationToken cancellationToken = default)
    {
        var request = Interlocked.Read(ref _startRequests);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        lock (_startGate)
        {
            if (_startRequests != request)
            {
                return;
            }

            if (!Transport.Play(from))
            {
                throw EngineNotReady();
            }
        }
    }

    private static InvalidOperationException EngineNotReady() => new("The audio engine is not ready yet. Try again in a moment.");

    // A command given while the engine is starting or restarting would be dropped, and Record would believe it had started.
    private async Task EnsureReadyAsync(CancellationToken cancellationToken)
    {
        // An engine the supervisor gave up on (it failed to start, or crashed too often) is started again on request.
        _remote?.RestartIfFailed();
        var started = Stopwatch.GetTimestamp();
        if (!await Transport.WhenReadyAsync(EngineReadyWait, cancellationToken).ConfigureAwait(false))
        {
            throw EngineNotReady();
        }

        if (AudioReady is { } audio && !await audio(Remaining(), cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The audio engine has not loaded this project's audio yet. If this persists, the Audio window shows why.");
        }

        TimeSpan Remaining()
        {
            var left = EngineReadyWait - Stopwatch.GetElapsedTime(started);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    /// <summary>
    /// With the engine process: whether its audio is ready to follow the transport (device open, graph loaded), waited
    /// for before Play and Record so playback does not start ahead of the audio. Null when audio needs no waiting.
    /// </summary>
    public Func<TimeSpan, CancellationToken, Task<bool>>? AudioReady { get; set; }

    /// <summary>A Play or Record still waiting for the engine will not start (the Stop button, when already stopped).</summary>
    public void CancelPendingStarts()
    {
        lock (_startGate)
        {
            _startRequests++;
        }
    }

    // Whether compiling the plan will ask a device outside Bluestone's process (a plugin MIDI effect in its worker).
    private static bool NeedsRendering(Project project, DeviceCatalog devices) =>
        devices.Renderer is { } renderer
        && project.Chains.Any(chain => chain.Devices.Any(device =>
            !device.IsBypassed && devices.Find(device.Definition.Id) is { } definition && renderer.CanRender(device, definition)));

    /// <summary>Stops playback. A take being recorded is finished and added to its track first.</summary>
    public RecordedTake? Stop()
    {
        // The latest transport command wins: a Play or Record still waiting for the engine does not start after this.
        lock (_startGate)
        {
            _startRequests++;
            var take = FinishRecording();
            Transport.Stop();
            return take;
        }
    }

    /// <summary>The input endpoints recording can use.</summary>
    public IReadOnlyList<EndpointDescriptor> InputEndpoints => _endpoints.GetEndpoints(EndpointDirection.Input);

    /// <summary>
    /// Chooses which inputs to listen to; <see langword="null"/> listens to every input except
    /// Bluestone's built-in test and monitor buses (which would echo Bluestone's own output back).
    /// Takes effect on the next <see cref="RefreshAsync"/>.
    /// </summary>
    public void SelectInputs(IReadOnlyCollection<EndpointId>? inputs) => _inputSelection = inputs;

    /// <summary>Echoes input to <paramref name="track"/>'s output (MIDI thru), or stops echoing when null.</summary>
    public void SetThruTrack(TrackId? track)
    {
        _thruTrack = track;
        ApplyThru();
    }

    /// <summary>Changes the metronome; the setting takes effect when the engine applies the queued update.</summary>
    public void SetMetronome(MetronomeSettings settings)
    {
        _metronome = settings ?? throw new ArgumentNullException(nameof(settings));
        ApplyMetronome();
    }

    /// <summary>
    /// Starts recording into <paramref name="track"/>. While playing, recording punches in at the
    /// playhead; from a stop, playback starts at the playhead after the count-in.
    /// </summary>
    /// <exception cref="InvalidOperationException">The engine process is not ready (starting or restarting).</exception>
    /// <param name="track">The track that receives the recording.</param>
    /// <param name="options">Recording and count-in options.</param>
    /// <param name="cancellationToken">Cancels while waiting for engine readiness or refresh.</param>
    public Task RecordAsync(TrackId track, RecordOptions? options = null, CancellationToken cancellationToken = default) =>
        RecordCoreAsync(track, options, countInPrepared: null, cancellationToken);

    /// <summary>
    /// Starts recording and reports the count-in built after engine readiness and refresh.
    /// </summary>
    /// <exception cref="InvalidOperationException">The engine process is not ready (starting or restarting).</exception>
    /// <param name="track">The track that receives the recording.</param>
    /// <param name="options">Recording and count-in options.</param>
    /// <param name="countInPrepared">Called with the actual count-in after readiness and refresh, before it is sent to the transport.</param>
    /// <param name="cancellationToken">Cancels while waiting for engine readiness or refresh.</param>
    public Task RecordWithCountInAsync(
        TrackId track,
        RecordOptions? options,
        Action<CountIn> countInPrepared,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(countInPrepared);
        return RecordCoreAsync(track, options, countInPrepared, cancellationToken);
    }

    private async Task RecordCoreAsync(
        TrackId track,
        RecordOptions? options,
        Action<CountIn>? countInPrepared,
        CancellationToken cancellationToken)
    {
        var request = Interlocked.Read(ref _startRequests);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        lock (_startGate)
        {
            if (_startRequests != request)
            {
                return;
            }

            _recordOptions = options ?? new RecordOptions();
            _takeWraps = Transport.LoopWraps;
            if (Transport.State == TransportState.Playing)
            {
                // Punch in. An engine lost from here on is reported (RecordingInterrupted) because the recorder is on.
                Recorder.Start(track, Transport.Position);
                ApplyMetronome();
                ApplyThru();
                return;
            }
        }

        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        lock (_startGate)
        {
            if (_startRequests != request)
            {
                return;
            }

            var from = Transport.Position;
            var sequence = _session.Project.Sequence;
            var countIn = _recordOptions.CountInBars > 0 ? CountIn.Bars(sequence.TempoMap, sequence.MeterMap, from, _recordOptions.CountInBars) : null;
            if (countIn is not null)
            {
                countInPrepared?.Invoke(countIn);
            }

            Recorder.Start(track, from);
            ApplyMetronome();
            ApplyThru();
            if (!Transport.Play(from, countIn))
            {
                // The engine went away after it was ready: nothing was played, so nothing is recorded.
                _ = Recorder.Stop(from, null);
                ApplyMetronome();
                ApplyThru();
                throw EngineNotReady();
            }
        }
    }

    /// <summary>
    /// Ends the take (punch out) and adds it to its track as one undoable step, leaving the transport
    /// running. Returns null when nothing was being recorded.
    /// </summary>
    public RecordedTake? FinishRecording()
    {
        if (!Recorder.IsRecording)
        {
            return null;
        }

        var project = _session.Project;
        var end = Transport.Position;
        // The loop is the take's range only if playback actually wrapped while recording.
        var loop = project.Loop.Active is { } l && Transport.LoopWraps != _takeWraps ? l : null;
        var take = Recorder.Stop(end, loop);
        ApplyMetronome();
        ApplyThru();
        if (project.Sequence.FindTrack(take.Track) is not null && (take.Events.Length > 0 || _recordOptions.Replace))
        {
            try
            {
                _session.Execute(ProjectCommands.Record(take.Track, take.Events, _recordOptions.Replace ? take.Range : null));
            }
            catch (CommandRefusedException ex)
            {
                take = take with { NotAdded = ex.Message };
            }
        }

        return take;
    }

    /// <summary>The channel <paramref name="track"/>'s live notes play on: the one its route forces, else its first event's, else channel 1.</summary>
    public MidiChannel ChannelFor(TrackId track) =>
        LiveRouteOf(track)?.Channel
        ?? _session.Project.Sequence.FindTrack(track)?.FirstChannel
        ?? MidiChannel.FromIndex(0);

    /// <summary>Where live and auditioned notes for <paramref name="track"/> go, as last resolved.</summary>
    public LiveRoute? LiveRouteOf(TrackId track) => Routing?.FindTrack(track)?.Live;

    /// <summary>Sounds a note on <paramref name="track"/>'s live route until <see cref="EndAudition"/>, e.g. while clicking or dragging a note.</summary>
    public void Audition(TrackId track, NoteNumber note, Velocity velocity)
    {
        EndAudition();
        if (SoundOn(track, note, velocity) is { } sounded)
        {
            _audition = new HeldKey(sounded, null);
        }
    }

    /// <summary>
    /// Plays a key of the on-screen keyboard until <see cref="EndAudition"/>. When <paramref name="track"/> is
    /// being recorded, the key is input like a note from a MIDI keyboard: it sounds through MIDI thru (or
    /// directly, with thru off) and is recorded. Otherwise it is auditioned.
    /// </summary>
    public void PlayKey(TrackId track, NoteNumber note, Velocity velocity)
    {
        if (Recorder.RecordingTrack != track)
        {
            Audition(track, note, velocity);
            return;
        }

        EndAudition();
        var channel = ChannelFor(track);
        var recordedOff = ChannelMessage.NoteOff(channel, note, Velocity.DefaultRelease);
        var echoed = Recorder.PlayOnScreen(ChannelMessage.NoteOn(channel, note, velocity), _clock.Now);
        _audition = new HeldKey(echoed ? null : SoundOn(track, note, velocity), recordedOff);
    }

    public void EndAudition()
    {
        if (_audition is not { } held)
        {
            return;
        }

        _audition = null;
        if (held.Recorded is { } recorded)
        {
            // The release is input too, so the recorded note gets its length and thru releases it.
            Recorder.PlayOnScreen(recorded, _clock.Now);
        }

        if (held.Sounded is { } sounded)
        {
            Live.Post(sounded.Track, sounded.Off, _clock.Now);
        }
    }

    /// <summary>
    /// Plays a note-on on <paramref name="track"/>'s live route, through its devices; returns the matching note-off, which
    /// is sent even when the route could not play the note, so live input does not keep it held.
    /// </summary>
    private (TrackId Track, ChannelMessage Off)? SoundOn(TrackId track, NoteNumber note, Velocity velocity)
    {
        var channel = ChannelFor(track);
        Live.Post(track, ChannelMessage.NoteOn(channel, note, velocity), _clock.Now);
        return (track, ChannelMessage.NoteOff(channel, note, Velocity.DefaultRelease));
    }

    public void Seek(Tick position) => Transport.Seek(position);

    /// <summary>Ends every live note, then sends every output's all-notes-off.</summary>
    public void Panic()
    {
        Live.ReleaseAll();
        Transport.Panic();
    }

    /// <summary>
    /// Sends the profile initialization messages (for example a System On) of the instrument <paramref name="track"/>'s live route reaches, after
    /// asking <paramref name="confirm"/> for each template that resets or overwrites instrument state.
    /// Nothing is sent unless the user asks; opening a project never does this.
    /// </summary>
    /// <returns>The number of messages sent.</returns>
    public async Task<int> InitializeInstrumentAsync(TrackId track, Func<SysExTemplate, Task<bool>> confirm, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(confirm);
        if (LiveRouteOf(track) is not { Instrument.Profile.Profile: { } profile } route)
        {
            return 0;
        }

        var problems = ImmutableArray.CreateBuilder<string>();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var output = await GetOrOpenAsync(route.Endpoint.Id, problems, cancellationToken).ConfigureAwait(false);
            if (output is null)
            {
                return 0;
            }

            var sent = 0;
            foreach (var step in profile.Initialization)
            {
                var template = profile.FindTemplate(step.TemplateId)!;
                if (template.RequiresConfirmation && !await confirm(template).ConfigureAwait(false))
                {
                    continue;
                }

                if (output.Send(template.Render().Bytes.Span, MidiTimestamp.Immediate) == SendResult.Sent)
                {
                    sent++;
                }

                await Task.Delay(step.DelayAfter, cancellationToken).ConfigureAwait(false);
            }

            return sent;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops playback (releasing sounding notes), stops the playback thread, then closes every output.</summary>
    public async ValueTask DisposeAsync()
    {
        EndAudition();
        Recorder.Dispose();
        Live.Dispose();
        Transport.Stop();
        if (_thread is not null)
        {
            // The thread applies the Stop on its way out; pumping here would race it.
            _thread.Dispose();
        }
        else
        {
            _local?.Pump();
        }

        lock (_graphSnapshotGate)
        {
            foreach (var output in _open.Values)
            {
                output.Dispose();
            }

            _open.Clear();
            _gate.Dispose();
        }

        _local?.Dispose();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>
    /// The chosen inputs, or by default every input except Bluestone's built-in buses and inputs that
    /// share a name with an output Bluestone is playing to (an IAC bus used both ways would record
    /// Bluestone's own playback).
    /// </summary>
    private IReadOnlyCollection<EndpointId> WantedInputs()
    {
        if (_inputSelection is { } chosen)
        {
            return chosen;
        }

        var outputs = _endpoints.GetEndpoints(EndpointDirection.Output);
        return DefaultInputs(InputEndpoints, [.. _slots.Select(id => outputs.FirstOrDefault(o => o.Id == id)).OfType<EndpointDescriptor>()]);
    }

    /// <summary>
    /// Every input except Bluestone's built-in buses and inputs that share a provider and name with an
    /// output being played to (an IAC bus used both ways would record Bluestone's own playback).
    /// </summary>
    internal static IReadOnlyCollection<EndpointId> DefaultInputs(IEnumerable<EndpointDescriptor> inputs, IReadOnlyCollection<EndpointDescriptor> playing) =>
        [.. inputs
            .Where(e => e.Transport != EndpointTransport.Test)
            .Where(e => !playing.Any(o => o.Id.Provider == e.Id.Provider && string.Equals(o.DisplayName, e.DisplayName, StringComparison.Ordinal)))
            .Select(e => e.Id)];

    private void ApplyMetronome()
    {
        var enabled = _metronome.Mode == MetronomeMode.Always || (_metronome.Mode == MetronomeMode.WhileRecording && Recorder.IsRecording);
        lock (_engineGate)
        {
            Transport.SetMetronome(null, enabled, audioClick: _metronome.Mode != MetronomeMode.Off);
        }
    }

    private void ApplyThru()
    {
        Recorder.SetThru(_thruTrack);
        Live.Monitored = Recorder.RecordingTrack ?? _thruTrack;
        if (_remote is not null)
        {
            // The engine plays input from its own inputs on the thru track's route.
            if (_thruTrack is { } thru)
            {
                Live.Prepare(thru);
            }

            _remote.SetThru(_thruTrack?.Value);
        }
    }

    // With the engine, it opens inputs it can reach; the rest are opened here.
    private ValueTask<IMidiInput> OpenInputAsync(EndpointId id, CancellationToken cancellationToken) =>
        _remote is not null && _endpoints.GetEndpoints(EndpointDirection.Input).FirstOrDefault(e => e.Id == id) is { } endpoint && _remote.Owns(endpoint)
            ? ValueTask.FromResult(_remote.OpenInput(endpoint))
            : _endpoints.OpenInputAsync(id, cancellationToken);

    private async Task<IMidiOutput?> GetOrOpenAsync(EndpointId id, ImmutableArray<string>.Builder problems, CancellationToken cancellationToken)
    {
        if (_open.TryGetValue(id, out var existing) && existing.State == EndpointState.Open)
        {
            return existing;
        }

        existing?.Dispose();
        _open.Remove(id);
        try
        {
            IMidiOutput output;
            if (_remote is null)
            {
                output = await _endpoints.OpenOutputAsync(id, cancellationToken).ConfigureAwait(false);
            }
            else if (_endpoints.GetEndpoints(EndpointDirection.Output).FirstOrDefault(e => e.Id == id) is { } endpoint && _remote.Owns(endpoint))
            {
                output = _remote.OpenOutput(endpoint);
            }
            else
            {
                output = _remote.Forward(await _endpoints.OpenOutputAsync(id, cancellationToken).ConfigureAwait(false));
            }

            _open[id] = output;
            return output;
        }
        catch (EndpointUnavailableException ex)
        {
            problems.Add(ex.Message);
            return null;
        }
    }

    internal void CloseUnusedGraphOutputs()
    {
        lock (_graphSnapshotGate)
        {
            try
            {
                if (!_gate.Wait(0))
                {
                    return; // The in-progress refresh also closes unused outputs.
                }
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                CloseUnused(_slots);
                Volatile.Write(ref _published, _open.ToImmutableDictionary());
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private void CloseUnused(ImmutableArray<EndpointId> inUse)
    {
        foreach (var id in _open.Keys.Except(inUse).ToList())
        {
            if (!Live.HoldsGraphOutput(_open[id]))
            {
                _open[id].Dispose();
                _open.Remove(id);
            }
        }
    }

    /// <summary>A held audition or key: the release to play on a track's live route, and the release to play into the take.</summary>
    private sealed record HeldKey((TrackId Track, ChannelMessage Off)? Sounded, ChannelMessage? Recorded);
}
