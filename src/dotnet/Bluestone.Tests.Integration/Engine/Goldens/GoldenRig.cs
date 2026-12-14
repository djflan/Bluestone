using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Bluestone.Application.Audio;
using Bluestone.Application.Editing;
using Bluestone.Application.Engine;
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
using Bluestone.Midi.Wire;
using Bluestone.Plugins.Protocol;
using Bluestone.Profiles;
using Bluestone.Signal;
using Bluestone.Tests.Integration.Plugins;
using static Bluestone.Tests.Integration.Plugins.PluginTestHost;

namespace Bluestone.Tests.Integration.Engine.Goldens;

/// <summary>
/// What a golden scenario plays on: a project (tracks, chains, connections, loopback ports) set up through project
/// commands, the engine process with its test audio device, and the Application clients that drive it.
/// </summary>
internal sealed class GoldenRig : IAsyncDisposable
{
    public const int Rate = 48_000;
    public const int Block = 256;
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    // How long every port must stay quiet before what was sent is taken as complete. Longer than any wall-clock timeout
    // in the engine's route code (a silent source is released after 250 ms), so such a release is always seen.
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(500);

    private readonly string _files;
    private readonly LoopbackMidiProvider _provider = new(SystemMonotonicClock.Instance);
    private readonly EndpointDirectory _endpoints;
    private readonly EnginePlayback _playback;
    private long _renders;

    private GoldenRig(PluginTestHost host, GoldenSetup setup)
    {
        _files = Path.Combine(host.Directory, "goldens");
        Directory.CreateDirectory(_files);
        Setup = setup;
        var project = Session.Project with
        {
            Sequence = new Sequence(TempoMap.Constant(new Ppqn(480), Tempo.Default), MeterMap.Constant(new Ppqn(480), TimeSignature.CommonTime), [.. setup.Tracks.Select(t => t.Track)], []),
            Connections = [.. setup.Connections],
        };
        Session.Execute(new ProjectCommand("Set up", _ => project));
        foreach (var name in setup.PortNames.Concat(setup.InputNames))
        {
            Ports[name] = _provider.CreatePort(name, name.ToLowerInvariant());
        }

        foreach (var (track, port) in setup.Outputs)
        {
            var target = Ports[port];
            Session.Execute(ProjectCommands.SetTrackOutput(track, new TrackOutput { Endpoint = new EndpointReference(LoopbackMidiProvider.ProviderId, target.OutputId.Value, target.Name) }));
        }

        // The chains last: setting an output re-validates the project's routing.
        Session.Execute(new ProjectCommand("Chains", p =>
        {
            foreach (var (track, devices) in setup.Chains)
            {
                p = p.WithChain(DeviceChain.Create(ChainOwner.ForTrack(track)) with { Devices = [.. devices] });
            }

            return p;
        }));
        _endpoints = new EndpointDirectory([_provider]);
        Supervisor = new EngineSupervisor(new EngineSupervisorOptions { AllowTestCommands = true, TestAudio = true }, new ActivityLog());
        _playback = new EnginePlayback(Supervisor, new EnginePlaybackOptions { PlanDirectory = Path.Combine(_files, "plans") });
        Controller = new PlaybackController(Session, _endpoints, ProfileCatalog.Empty, _playback);
        Devices = new PluginDeviceHost(host.Manager, Session, setup.Plugins, Rate, Block);
        Controller.Live.UsePlugins(Devices.InstanceOf);
        Audio = new EngineAudio(Supervisor, Controller, Session, Devices.InstanceOf, options: new EngineAudioOptions { GraphDirectory = Path.Combine(_files, "graphs"), MaxBlockFrames = Block });
    }

    public GoldenSetup Setup { get; }

    public ProjectSession Session { get; } = new();

    public EngineSupervisor Supervisor { get; }

    public PlaybackController Controller { get; }

    public EngineAudio Audio { get; }

    public PluginDeviceHost Devices { get; }

    /// <summary>The loopback ports standing in for hardware, by name: outputs first, in the order the setup made them, then inputs.</summary>
    public Dictionary<string, LoopbackPort> Ports { get; } = [];

    /// <summary>The ports tracks play to: what they are sent is recorded.</summary>
    public IEnumerable<(string Name, LoopbackPort Port)> Outputs => Setup.PortNames.Select(n => (n, Ports[n]));

    /// <summary>The latency from an instrument's input to Master now: its pipeline block and the graph's compensation.</summary>
    public int LatencyFrames => Audio.Stream!.LatencyFrames;

    public static async Task<GoldenRig> StartAsync(PluginTestHost host, Action<GoldenSetup> configure)
    {
        var natives = await NativePluginTests.ScanAsync(host, "clap");
        var setup = new GoldenSetup(natives);
        configure(setup);
        var rig = new GoldenRig(host, setup);
        try
        {
            await rig.OpenAsync(host, natives);
            return rig;
        }
        catch
        {
            await rig.DisposeAsync();
            throw;
        }
    }

    private async Task OpenAsync(PluginTestHost host, IReadOnlyDictionary<string, PluginIdentity> natives)
    {
        var modules = Setup.Plugins.Where(p => natives.Values.Contains(p)).ToImmutableDictionary(p => p, _ => NativePluginTests.ModulePath("clap"));
        Devices.SetAvailable(Setup.Plugins, modules);
        await Devices.SyncAsync(Session.Project, Ct);
        foreach (var device in Session.Project.Chains.SelectMany(c => c.Devices))
        {
            if (Devices.InstanceOf(device.Id) is { } instance)
            {
                host.Track(instance);
            }
        }

        Controller.UseDevices(Devices.Extend(DeviceCatalog.BuiltIn));
        await Controller.RefreshAsync(Ct);
        await Supervisor.StartAsync();
        Assert.Equal(EngineState.Ready, Supervisor.State);
        Audio.Start(new AudioSettings(true, null, Rate, Block));
        await WaitUntilAsync(() => Audio.IsRunning, Patience, "the engine to open the audio device");
        await WaitForANewGraphAsync();
        PrepareLive();
    }

    /// <summary>The track named <paramref name="name"/>.</summary>
    public TrackId Track(string name) => Setup.Tracks.Single(t => t.Name == name).Track.Id;

    /// <summary>A live message on <paramref name="track"/> at render <paramref name="frame"/>, posted by the engine's test render just before that callback.</summary>
    public TestNote Key(string track, int frame, byte status, byte data1, byte data2) => new(Track(track).Value, frame, 0, status, data1, data2);

    /// <summary>Describes the graph again, and waits until the engine plays it: a barrier, not a recorded time.</summary>
    public async Task WaitForANewGraphAsync()
    {
        Audio.Rebuild();
        var described = Audio.DescribedGraph;
        await WaitUntilAsync(() => Audio.PlayingGraph >= described || !Audio.GraphProblems.IsEmpty, Patience, $"the engine to play graph {described}");
        Assert.Empty(Audio.GraphProblems);
    }

    /// <summary>Plans the project's routes again after an edit, waits for the engine's graph, and prepares live input.</summary>
    public async Task RefreshAsync()
    {
        await Controller.RefreshAsync(Ct);
        await WaitForANewGraphAsync();
        PrepareLive();
    }

    /// <summary>Renders <paramref name="blocks"/> blocks from the song's start through the device callback's path; interleaved stereo.</summary>
    public Task<float[]> RenderAsync(int blocks, ImmutableArray<TestNote> notes) =>
        Audio.RenderForTestAsync(Path.Combine(_files, $"render-{Interlocked.Increment(ref _renders)}.f32"), blocks * Block, Block, Ct, notes);

    /// <summary>Waits until no port has been sent anything for a while: a barrier, not a recorded time.</summary>
    public async Task SettleAsync(Func<bool>? until = null)
    {
        var deadline = DateTime.UtcNow + Patience;
        var count = Outputs.Sum(p => p.Port.Sent.Count);
        var since = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, Ct);
            var now = Outputs.Sum(p => p.Port.Sent.Count);
            if (now != count)
            {
                count = now;
                since = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - since >= Quiet && (until is null || until()))
            {
                return;
            }
        }

        Assert.Fail("The ports did not settle.");
    }

    // A route-era warm-up (LiveInput.Prepare makes each track's live runners, so the first live message plays at once);
    // delete it when P2b-2/P2c remove the runners.
    private void PrepareLive()
    {
        foreach (var track in Setup.Tracks)
        {
            Controller.Live.Prepare(track.Track.Id);
        }
    }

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

/// <summary>A scenario's project, built before the engine starts.</summary>
internal sealed class GoldenSetup(IReadOnlyDictionary<string, PluginIdentity> natives)
{
    public List<(string Name, Track Track)> Tracks { get; } = [];

    public List<(TrackId Track, DeviceInstance[] Devices)> Chains { get; } = [];

    public List<SignalConnection> Connections { get; } = [];

    public List<string> PortNames { get; } = [];

    /// <summary>Loopback ports whose input the test plays into (as a hardware keyboard would).</summary>
    public List<string> InputNames { get; } = [];

    public List<(TrackId Track, string Port)> Outputs { get; } = [];

    public List<PluginIdentity> Plugins { get; } = [];

    /// <summary>The probe slots in use, for decoding.</summary>
    public SortedSet<int> ProbeSlots { get; } = [];

    /// <summary>A track with <paramref name="events"/> arranged from song start, its audio to Master when <paramref name="toMaster"/>.</summary>
    public TrackId Track(string name, IEnumerable<TrackEvent>? events = null, bool toMaster = false)
    {
        var track = Domain.Sequencing.Track.FromEvents(TrackId.New(), name, events ?? []);
        if (toMaster)
        {
            track = track.WithAudioStrip(AudioStrip.Default);
            Connections.Add(SignalConnection.Create(SignalKind.Audio, SignalNode.Track(track.Id), SignalNode.Master));
        }

        Tracks.Add((name, track));
        return track.Id;
    }

    public void Chain(TrackId track, params DeviceInstance[] devices) => Chains.Add((track, devices));

    /// <summary><paramref name="track"/>'s events go out to a loopback port standing in for hardware.</summary>
    public void Output(TrackId track, string port)
    {
        if (!PortNames.Contains(port))
        {
            PortNames.Add(port);
        }

        Outputs.Add((track, port));
    }

    /// <summary>A loopback port the test injects MIDI into, as a hardware keyboard's input.</summary>
    public void Input(string port) => InputNames.Add(port);

    public void Connect(SignalKind kind, SignalNode from, SignalNode to) => Connections.Add(SignalConnection.Create(kind, from, to));

    /// <summary>The worker's Reference Sine: a sine per note, no release tail.</summary>
    public DeviceInstance Sine() => Plugin(PluginTestHost.Sine);

    /// <summary>The worker's Reference Transpose, a plugin MIDI effect, at <paramref name="semitones"/>.</summary>
    public DeviceInstance PluginTranspose(int semitones) =>
        Plugin(PluginTestHost.Transpose).WithParameter(new ParameterId(0), ControlValue.FromFraction((semitones + 24) / 48.0));

    /// <summary>Test Echo (CLAP): sounds like a sine and puts out every note it receives an octave up.</summary>
    public DeviceInstance Echo() => Plugin(natives["Test Echo"]);

    /// <summary>Test Probe (CLAP) in <paramref name="slot"/> (0-3): records what it receives in its output (see <see cref="ProbeDecoder"/>).</summary>
    public DeviceInstance Probe(int slot)
    {
        Assert.True(natives.ContainsKey("Test Probe"), "Test Probe is not in the CLAP test module.");
        ProbeSlots.Add(slot);
        return Plugin(natives["Test Probe"]).WithParameter(new ParameterId(0), ControlValue.FromFraction(slot / 3.0));
    }

    private DeviceInstance Plugin(PluginIdentity identity)
    {
        if (!Plugins.Contains(identity))
        {
            Plugins.Add(identity);
        }

        return DeviceInstance.Create(PluginDeviceHost.DefinitionOf(identity).ToReference());
    }
}

/// <summary>
/// One run of a scenario, written as a golden transcript (format v1, see <see cref="Golden"/>): renders, the steps between
/// them, what reached every port and probe, and the hanging-note check.
/// </summary>
internal sealed class GoldenTake(GoldenRig rig, string scenario, GoldenClass kind, string setup)
{
    private readonly StringBuilder _text = new StringBuilder()
        .Append(Golden.Version).Append('\n')
        .Append("scenario: ").Append(scenario).Append('\n')
        .Append("class: ").Append(kind == GoldenClass.Exact ? "exact" : "reference").Append('\n')
        .Append("audio-platform: ").Append(Golden.Platform).Append('\n')
        .Append(CultureInfo.InvariantCulture, $"rate: {GoldenRig.Rate} block: {GoldenRig.Block} ppqn: 480 tempo: 120\n")
        .Append("setup: ").Append(setup).Append('\n');

    private readonly Dictionary<string, int> _seen = [];
    private readonly Dictionary<string, NoteLedger> _ledgers = [];
    private float[]? _lastAudio;
    private int _renders;

    public string Scenario => scenario;

    /// <summary>The notes left on when the scenario ended, by port or probe; empty when nothing hangs.</summary>
    public List<string> Hanging { get; } = [];

    /// <summary>Renders, then records Master (or the probes' events) and what the ports were sent.</summary>
    public Task<float[]> RenderAsync(int blocks, params TestNote[] notes) => RenderAsync(blocks, 0, notes);

    /// <summary>
    /// Renders, then records Master (or the probes' events) and what the ports were sent, once they have been sent at
    /// least <paramref name="sends"/> messages (all ports together) and then stay quiet.
    /// </summary>
    public async Task<float[]> RenderAsync(int blocks, int sends, params TestNote[] notes)
    {
        var until = Expect(sends);
        var samples = await rig.RenderAsync(blocks, [.. notes]);
        var latency = rig.LatencyFrames;
        Line(string.Create(CultureInfo.InvariantCulture, $"[render {++_renders} frames={blocks * GoldenRig.Block} latency={latency}]"));
        if (rig.Setup.ProbeSlots.Count > 0)
        {
            var (events, overflows) = ProbeDecoder.Decode(samples, GoldenRig.Block, latency, rig.Setup.ProbeSlots);
            foreach (var e in events)
            {
                Line(e.ToString());
                Ledger($"probe{e.Probe}").Apply(e.Status, e.Data1, e.Data2);
            }

            foreach (var (probe, frame) in overflows)
            {
                Line(string.Create(CultureInfo.InvariantCulture, $"in probe{probe} f={frame} overflow"));
            }

            _lastAudio = null;
        }
        else
        {
            Line(AudioLine(samples));
            _lastAudio = samples;
        }

        await rig.SettleAsync(until);
        RecordPorts();
        return samples;
    }

    /// <summary>
    /// A step between renders. Its port output is recorded once the ports have been sent at least <paramref name="sends"/>
    /// messages (all ports together, the number the scenario expects) and then stay quiet. When the order of what the step
    /// sends to a port is not specified (several producers), <paramref name="unordered"/> says why, and those sends are
    /// written sorted, without indexes.
    /// </summary>
    public async Task BetweenAsync(string what, Func<Task> step, int sends = 0, string? unordered = null)
    {
        Line(unordered is null ? "[between] " + what : $"[between] {what} (unordered: {unordered})");
        var until = Expect(sends);
        await step();
        await rig.SettleAsync(until);
        RecordPorts(unordered is not null);
    }

    /// <summary>Plays <paramref name="message"/> into a loopback port's input, as a hardware keyboard would, arriving now.</summary>
    public void Inject(string port, params byte[] message)
    {
        Line($"in-port {port} {Convert.ToHexString(message)}");
        rig.Ports[port].Inject(message);
    }

    /// <summary>Plays <paramref name="message"/> on the track as live input arriving now (between renders: the next render's frame 0).</summary>
    public void Post(string track, ChannelMessage message)
    {
        Span<byte> bytes = stackalloc byte[3];
        var length = message.CopyTo(bytes);
        Line($"post {track} {Convert.ToHexString(bytes[..length])}");
        Assert.True(rig.Controller.Live.Post(rig.Track(track), message, SystemMonotonicClock.Instance.Now), $"{track} cannot play live input");
    }

    /// <summary>The transcript, ending with the hanging-note check.</summary>
    public string Finish()
    {
        foreach (var (name, ledger) in _ledgers.OrderBy(l => l.Key, StringComparer.Ordinal))
        {
            var held = ledger.Held();
            Line($"hanging {name}: {(held.Length == 0 ? "none" : held)}");
            if (held.Length > 0)
            {
                Hanging.Add($"{name}: {held}");
            }
        }

        if (_lastAudio is { } audio)
        {
            var peak = Peak(audio, (audio.Length / 2) - GoldenRig.Block, audio.Length / 2);
            Line(peak == 0 ? "tail master: silent" : string.Create(CultureInfo.InvariantCulture, $"tail master: sounding peak={peak:F4}"));
            if (peak != 0)
            {
                Hanging.Add("master: sounding");
            }
        }

        return _text.ToString();
    }

    // A barrier for a step's or render's sends: without it, a stall longer than the quiet window would push them into the
    // next section. More than expected is still caught: the quiet window records any extra.
    private Func<bool>? Expect(int sends)
    {
        if (sends == 0)
        {
            return null;
        }

        var target = rig.Outputs.Sum(p => p.Port.Sent.Count) + sends;
        return () => rig.Outputs.Sum(p => p.Port.Sent.Count) >= target;
    }

    private void RecordPorts(bool unordered = false)
    {
        foreach (var (name, port) in rig.Outputs)
        {
            var sent = port.Sent;
            var from = _seen.GetValueOrDefault(name);
            var lines = new List<string>();
            for (var i = from; i < sent.Count; i++)
            {
                // `due` (a timestamped send) is a v1 placeholder: none is expected until P2b-3 defines format v2.
                var m = sent[i];
                var time = m.Requested.IsImmediate ? "now" : "due";
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"out {name} {(unordered ? "*" : $"#{i}")} {time} {Convert.ToHexString(m.Bytes)}"));
                if (m.Bytes.Length > 0)
                {
                    Ledger(name).Apply(m.Bytes[0], m.Bytes.Length > 1 ? m.Bytes[1] : (byte)0, m.Bytes.Length > 2 ? m.Bytes[2] : (byte)0);
                }
            }

            if (unordered)
            {
                lines.Sort(StringComparer.Ordinal);
            }

            lines.ForEach(Line);
            _seen[name] = sent.Count;
            _ = Ledger(name);
        }
    }

    private NoteLedger Ledger(string name)
    {
        if (!_ledgers.TryGetValue(name, out var ledger))
        {
            _ledgers[name] = ledger = new NoteLedger();
        }

        return ledger;
    }

    private void Line(string line) => _text.Append(line).Append('\n');

    private static string AudioLine(float[] samples)
    {
        var hash = Convert.ToHexString(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan())))[..32];
        var frames = samples.Length / 2;
        var first = -1;
        for (var i = 0; i < samples.Length; i++)
        {
            if (samples[i] != 0)
            {
                first = i / 2;
                break;
            }
        }

        var peaks = new StringBuilder();
        string? run = null;
        var count = 0;
        for (var start = 0; start < frames; start += GoldenRig.Block)
        {
            var peak = Peak(samples, start, Math.Min(frames, start + GoldenRig.Block));
            var value = peak == 0 ? "0" : peak.ToString("F4", CultureInfo.InvariantCulture);
            if (value == run)
            {
                count++;
                continue;
            }

            Flush();
            run = value;
            count = 1;
        }

        Flush();
        return $"audio master sha256={hash} first={(first < 0 ? "none" : first.ToString(CultureInfo.InvariantCulture))} peaks={peaks}";

        void Flush()
        {
            if (run is not null)
            {
                peaks.Append(peaks.Length > 0 ? " " : "").Append(run).Append(CultureInfo.InvariantCulture, $"*{count}");
            }
        }
    }

    private static float Peak(float[] samples, int from, int to)
    {
        var peak = 0f;
        for (var i = 2 * from; i < 2 * to; i++)
        {
            peak = Math.Max(peak, Math.Abs(samples[i]));
        }

        return peak;
    }

    /// <summary>
    /// What would still sound, by channel: note-ons counted per key (a note-off or velocity-0 note-on takes one away), and
    /// a note released while the channel's sustain pedal (CC64 at 64 or more) is down keeps sounding until pedal-up. CC120
    /// (all sound off), CC121 (reset controllers: the pedal) and CC123 (all notes off) clear what they cover.
    /// </summary>
    internal sealed class NoteLedger
    {
        private readonly SortedDictionary<(int Channel, int Key), int> _held = [];
        private readonly SortedSet<(int Channel, int Key)> _sustained = [];
        private readonly SortedSet<int> _pedal = [];

        public void Apply(byte status, byte data1, byte data2)
        {
            var channel = status & 0x0F;
            switch (status & 0xF0)
            {
                case 0x90 when data2 > 0:
                    _held[(channel, data1)] = _held.GetValueOrDefault((channel, data1)) + 1;
                    break;
                case 0x90 or 0x80:
                    if (_held.TryGetValue((channel, data1), out var count))
                    {
                        if (count > 1)
                        {
                            _held[(channel, data1)] = count - 1;
                        }
                        else
                        {
                            _held.Remove((channel, data1));
                        }

                        if (_pedal.Contains(channel))
                        {
                            _sustained.Add((channel, data1));
                        }
                    }

                    break;
                case 0xB0 when data1 == 64:
                    if (data2 >= 64)
                    {
                        _pedal.Add(channel);
                    }
                    else
                    {
                        _pedal.Remove(channel);
                        _sustained.RemoveWhere(n => n.Channel == channel);
                    }

                    break;
                case 0xB0 when data1 == 121:
                    _pedal.Remove(channel);
                    _sustained.RemoveWhere(n => n.Channel == channel);
                    break;
                case 0xB0 when data1 is 120 or 123:
                    foreach (var key in _held.Keys.Where(n => n.Channel == channel).ToList())
                    {
                        _held.Remove(key);
                    }

                    _sustained.RemoveWhere(n => n.Channel == channel);
                    break;
            }
        }

        public string Held()
        {
            var parts = new List<string>();
            foreach (var ((channel, key), count) in _held)
            {
                parts.Add(count > 1 ? string.Create(CultureInfo.InvariantCulture, $"ch{channel + 1}:{key}x{count}") : string.Create(CultureInfo.InvariantCulture, $"ch{channel + 1}:{key}"));
            }

            parts.AddRange(_sustained.Where(n => !_held.ContainsKey(n)).Select(n => string.Create(CultureInfo.InvariantCulture, $"ch{n.Channel + 1}:{n.Key}(sustained)")));
            parts.AddRange(_pedal.Select(c => string.Create(CultureInfo.InvariantCulture, $"ch{c + 1}:sustain")));
            return string.Join(" ", parts);
        }
    }
}
