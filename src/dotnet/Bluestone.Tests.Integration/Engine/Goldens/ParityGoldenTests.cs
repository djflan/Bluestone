using Bluestone.Application.Editing;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Engine.Protocol;
using Bluestone.Midi.Wire;
using Bluestone.Tests.Integration.Plugins;
using static Bluestone.Tests.Integration.Engine.Goldens.GoldenRig;

namespace Bluestone.Tests.Integration.Engine.Goldens;

/// <summary>
/// The P2a parity goldens (#211): each scenario plays the post-lease engine through surviving Application APIs and
/// compares what it observed with <c>Expected/</c> (format and modes: <see cref="Golden"/>). Scenarios with a plugin
/// instrument run twice: with the Reference Sine (Master audio) and with Test Probe (the events at the instrument's
/// exchange input, by frame). At 120 bpm and 480 PPQN a tick is 50 frames; a block is 256.
/// </summary>
[Collection(EngineProcessTests.Name)]
public sealed class ParityGoldenTests
{
    // Four notes and a controller from song start: a chord, offsets inside blocks, all ended by tick 150 (frame 7500).
    private static TrackEvent[] Melody() =>
    [
        Note(0, 60, 60, 100),
        Note(30, 64, 60, 90),
        new ControllerEvent(new Tick(45), MidiChannel.FromIndex(0), ControllerNumber.ModulationWheel, ControlValue.FromSevenBit(64)),
        Note(90, 67, 60, 80),
        Note(90, 72, 30, 70),
    ];

    [Theory]
    [InlineData("sine")]
    [InlineData("probe")]
    public async Task ArrangementIntoAPluginInstrument(string instrument)
    {
        await using var host = new PluginTestHost();
        await using var rig = await StartAsync(host, s =>
        {
            var lead = s.Track("Lead", Melody(), toMaster: true);
            s.Chain(lead, Instrument(s, instrument));
        });

        var take = new GoldenTake(rig, "arrangement-to-instrument", GoldenClass.Exact, $"Lead (melody) -> [{instrument}] -> Master");
        await take.RenderAsync(48);
        Verify(take, instrument);
    }

    [Theory]
    [InlineData("sine")]
    [InlineData("probe")]
    public async Task ALiveKeyThroughBuiltInDevicesIntoAPluginInstrument(string instrument)
    {
        await using var host = new PluginTestHost();
        await using var rig = await StartAsync(host, s =>
        {
            var lead = s.Track("Lead", toMaster: true);
            s.Chain(lead, BuiltInDevices.CreateTranspose(7), BuiltInDevices.CreateArpeggiator(rate: 3), Instrument(s, instrument));
        });

        var take = new GoldenTake(rig, "live-builtins-to-instrument", GoldenClass.Exact, $"Lead (live) -> [Transpose +7, Arpeggiator 1/32 up, {instrument}] -> Master; not monitored, then monitored");
        TestNote[] keys =
        [
            rig.Key("Lead", (4 * Block) + 100, 0x90, 60, 100),
            rig.Key("Lead", 6 * Block, 0x90, 64, 90),
            rig.Key("Lead", (7 * Block) + 5, 0xB0, 1, 64),
            rig.Key("Lead", 20 * Block, 0x80, 60, 64),
            rig.Key("Lead", 22 * Block, 0x80, 64, 64),
        ];
        await take.RenderAsync(32, keys);
        await take.BetweenAsync("monitor Lead (its instrument at depth 1)", async () =>
        {
            rig.Controller.SetThruTrack(rig.Track("Lead"));
            await rig.WaitForANewGraphAsync();
        });
        await take.RenderAsync(32, keys);
        Verify(take, instrument);
    }

    [Fact]
    public async Task ThruToASoftwareEndpoint()
    {
        await using var host = new PluginTestHost();
        await using var rig = await StartAsync(host, s =>
        {
            var thru = s.Track("Thru");
            s.Chain(thru, BuiltInDevices.CreateTranspose(12));
            s.Output(thru, "Synth");
            s.Input("Keys");
        });

        // MIDI thru proper: bytes into a loopback input (a hardware keyboard's stand-in), through the thru track's live
        // route, to the output. The input opens on a refresh; neither the transport nor recording is needed.
        var take = new GoldenTake(rig, "thru-to-software-endpoint", GoldenClass.Exact, "Keys (loopback input) -> thru track Thru -> [Transpose +12] -> Synth (loopback port)");
        await take.BetweenAsync("select Keys as the input and Thru as the thru track", async () =>
        {
            rig.Controller.SelectInputs([rig.Ports["Keys"].InputId]);
            rig.Controller.SetThruTrack(rig.Track("Thru"));
            await rig.RefreshAsync();
            Assert.Empty(rig.Controller.InputProblems);
        });
        await take.BetweenAsync("play, with a short system exclusive message among the channel messages", () =>
        {
            take.Inject("Keys", 0x90, 60, 100);
            take.Inject("Keys", 0x90, 64, 90);
            take.Inject("Keys", 0xB0, 64, 127);
            take.Inject("Keys", 0xF0, 0x7D, 0x01, 0x02, 0xF7);
            take.Inject("Keys", 0xE0, 0, 72);
            take.Inject("Keys", 0x80, 60, 64);
            take.Inject("Keys", 0x80, 64, 0);
            take.Inject("Keys", 0xB0, 64, 0);
            take.Inject("Keys", 0xC1, 5);
            return Task.CompletedTask;
        });
        Verify(take);
    }

    [Fact]
    public async Task APluginSourceThroughAPluginMidiEffect_ToAnExternalOutput()
    {
        await using var host = new PluginTestHost();
        await using var rig = await StartAsync(host, s =>
        {
            var lead = s.Track("Lead", toMaster: true);
            var echo = s.Echo();
            s.Chain(lead, echo);
            var harmony = s.Track("Harmony");
            s.Chain(harmony, s.PluginTranspose(5));
            s.Output(harmony, "Synth");
            s.Connect(SignalKind.Events, SignalNode.Device(echo.Id), SignalNode.Track(harmony));
        });

        // A plugin MIDI effect on the way: a reference golden (ADR 0057).
        var take = new GoldenTake(rig, "plugin-source-midi-effect-to-external", GoldenClass.Reference, "Lead (live) -> [Test Echo] -> Master; Echo's events -> Harmony [Reference Transpose +5] -> Synth");
        await take.RenderAsync(32, LiveKeys(rig));
        Verify(take);
    }

    [Theory]
    [InlineData("sine")]
    [InlineData("probe")]
    public async Task ANoteSourceReceiver(string instrument)
    {
        await using var host = new PluginTestHost();
        await using var rig = await StartAsync(host, s =>
        {
            s.Track("Bass", [Note(0, 36, 120, 110), Note(60, 43, 60, 100)]);
            var lead = s.Track("Lead", [Note(30, 72, 60, 90)], toMaster: true);
            var receiver = DeviceInstance.Create(BuiltInDevices.NoteSource.ToReference());
            s.Chain(lead, receiver, Instrument(s, instrument));
            s.Connect(SignalKind.Events, SignalNode.Track(s.Tracks.Single(t => t.Name == "Bass").Track.Id), SignalNode.DeviceInput(receiver.Id, DeviceInputPort.Receive));
        });

        var take = new GoldenTake(rig, "note-source-receiver", GoldenClass.Exact, $"Bass (arranged) -> Note Source on Lead; Lead (arranged and live) -> [Note Source, {instrument}] -> Master");
        await take.RenderAsync(48, rig.Key("Lead", (20 * Block) + 3, 0x90, 81, 100), rig.Key("Lead", 26 * Block, 0x80, 81, 64));
        Verify(take, instrument);
    }

    [Theory]
    [InlineData("sine")]
    [InlineData("probe")]
    public async Task ARouteChangeWhileANoteIsHeld(string instrument)
    {
        await using var host = new PluginTestHost();
        await using var rig = await StartAsync(host, s =>
        {
            var lead = s.Track("Lead", toMaster: true);
            s.Chain(lead, BuiltInDevices.CreateTranspose(0), Instrument(s, instrument));
            var ext = s.Track("Ext");
            s.Chain(ext, BuiltInDevices.CreateTranspose(0));
            s.Output(ext, "Synth");
        });

        var take = new GoldenTake(rig, "route-change-while-held", GoldenClass.Exact, $"Lead (live) -> [Transpose, {instrument}] -> Master; Ext (live) -> [Transpose] -> Synth; both Transposes 0 then +7");
        var synth = rig.Ports["Synth"];
        await take.BetweenAsync("hold E4 on Lead and Ext", () =>
        {
            take.Post("Lead", Message(0x90, 64, 100));
            take.Post("Ext", Message(0x90, 64, 100));
            return Task.CompletedTask;
        }, () => synth.Sent.Count >= 1);
        await take.RenderAsync(16);
        await take.BetweenAsync("set both Transposes to +7 (the routes change)", async () =>
        {
            rig.Session.Execute(new ProjectCommand("Transpose +7", project =>
            {
                foreach (var chain in project.Chains)
                {
                    project = project.WithChain(chain with { Devices = [.. chain.Devices.Select(d => d.Definition.Id == BuiltInDevices.Transpose.Id ? BuiltInDevices.WithTranspose(d, 7) : d)] });
                }

                return project;
            }));
            await rig.RefreshAsync();
        });
        await take.BetweenAsync("release E4 on both, and play C4 on Ext", () =>
        {
            take.Post("Lead", Message(0x80, 64, 64));
            take.Post("Ext", Message(0x80, 64, 64));
            take.Post("Ext", Message(0x90, 60, 100));
            take.Post("Ext", Message(0x80, 60, 64));
            return Task.CompletedTask;
        });
        await take.RenderAsync(16, rig.Key("Lead", 2 * Block, 0x90, 60, 100), rig.Key("Lead", 6 * Block, 0x80, 60, 64));
        Verify(take, instrument);
    }

    [Theory]
    [InlineData("sine")]
    [InlineData("probe")]
    public async Task Panic(string instrument)
    {
        await using var host = new PluginTestHost();
        await using var rig = await StartAsync(host, s =>
        {
            var lead = s.Track("Lead", toMaster: true);
            s.Chain(lead, Instrument(s, instrument));
            s.Output(s.Track("Ext"), "Synth");
        });

        var take = new GoldenTake(rig, "panic", GoldenClass.Exact, $"Lead (live) -> [{instrument}] -> Master; Ext (live) -> Synth; keys held, then Panic");
        var synth = rig.Ports["Synth"];
        await take.BetweenAsync("hold A4 on Lead and C4 on Ext", () =>
        {
            take.Post("Lead", Message(0x90, 69, 100));
            take.Post("Ext", Message(0x90, 60, 100));
            return Task.CompletedTask;
        }, () => synth.Sent.Count >= 1);
        await take.RenderAsync(16);
        await take.BetweenAsync("panic", () =>
        {
            rig.Controller.Panic();
            return Task.CompletedTask;
        }, () => synth.Sent.Count > 1, unordered: "the held note's release and the all-notes-off sweep reach the port from different engine threads (#222)");
        await take.RenderAsync(16);
        Verify(take, instrument);
    }

    [Fact]
    public async Task ArrangementThroughAPluginEventSourceRoute()
    {
        await using var host = new PluginTestHost();
        await using var rig = await StartAsync(host, s =>
        {
            // Echo silent (Level 0), so Master carries only the probe's records.
            var lead = s.Track("Lead", Melody(), toMaster: true);
            var echo = s.Echo().WithParameter(new ParameterId(0), ControlValue.FromFraction(0));
            s.Chain(lead, echo);
            var harmony = s.Track("Harmony");
            s.Output(harmony, "Synth");
            s.Connect(SignalKind.Events, SignalNode.Device(echo.Id), SignalNode.Track(harmony));
            var probe = s.Track("Probe", toMaster: true);
            s.Chain(probe, s.Probe(0));
            s.Connect(SignalKind.Events, SignalNode.Device(echo.Id), SignalNode.Track(probe));
        });

        var take = new GoldenTake(rig, "arrangement-via-plugin-event-source", GoldenClass.Exact,
            "Lead (melody and live) -> [Test Echo, silent] -> Master; Echo's events -> Harmony -> Synth, and -> Probe [probe] -> Master");
        await take.RenderAsync(48, rig.Key("Lead", (20 * Block) + 17, 0x90, 81, 127), rig.Key("Lead", 24 * Block, 0x80, 81, 64));
        Verify(take);
    }

    [Fact]
    public async Task ArrangementThroughAPluginMidiEffect()
    {
        await using var host = new PluginTestHost();
        await using var rig = await StartAsync(host, s =>
        {
            var lead = s.Track("Lead", Melody(), toMaster: true);
            s.Chain(lead, s.PluginTranspose(5), s.Probe(0));
        });

        // Playback through a plugin MIDI effect: a reference golden (ADR 0057).
        var take = new GoldenTake(rig, "arrangement-through-plugin-midi-effect", GoldenClass.Reference, "Lead (melody) -> [Reference Transpose +5, probe] -> Master");
        await take.RenderAsync(48);
        Verify(take, "probe");
    }

    [Fact]
    public async Task ASourceRouteToAnExternalOutput()
    {
        await using var host = new PluginTestHost();
        await using var rig = await StartAsync(host, s =>
        {
            var lead = s.Track("Lead", toMaster: true);
            var echo = s.Echo();
            s.Chain(lead, echo);
            var harmony = s.Track("Harmony");
            s.Chain(harmony, BuiltInDevices.CreateTranspose(-5));
            s.Output(harmony, "Synth");
            s.Connect(SignalKind.Events, SignalNode.Device(echo.Id), SignalNode.Track(harmony));
        });

        var take = new GoldenTake(rig, "source-route-to-external", GoldenClass.Exact, "Lead (live) -> [Test Echo] -> Master; Echo's events -> Harmony [Transpose -5] -> Synth");
        await take.RenderAsync(32, LiveKeys(rig));
        Verify(take);
    }

    private static TestNote[] LiveKeys(GoldenRig rig) =>
    [
        rig.Key("Lead", (4 * Block) + 17, 0x90, 69, 127),
        rig.Key("Lead", 8 * Block, 0x90, 72, 100),
        rig.Key("Lead", 14 * Block, 0x80, 69, 64),
        rig.Key("Lead", 16 * Block, 0x80, 72, 64),
    ];

    private static DeviceInstance Instrument(GoldenSetup setup, string instrument) =>
        instrument == "probe" ? setup.Probe(0) : setup.Sine();

    private static void Verify(GoldenTake take, string? variant = null)
    {
        var name = variant is null ? take.Scenario : $"{take.Scenario}.{variant}";
        Golden.Verify(name, take.Finish());
        Assert.True(take.Hanging.Count == 0, $"{name}: notes left hanging: {string.Join("; ", take.Hanging)}");
    }

    private static NoteEvent Note(long tick, int key, long length, int velocity) =>
        new(new Tick(tick), new TickSpan(length), MidiChannel.FromIndex(0), new NoteNumber(key), new Velocity(velocity));

    private static ChannelMessage Message(byte status, byte data1, byte data2) =>
        ChannelMessage.TryCreate(status, data1, data2, out var message) ? message : throw new ArgumentException("Not a channel message.");
}
