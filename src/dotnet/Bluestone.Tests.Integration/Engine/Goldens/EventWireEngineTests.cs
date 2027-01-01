using Bluestone.Application.Live;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Tests.Integration.Plugins;
using static Bluestone.Tests.Integration.Engine.Goldens.GoldenRig;

namespace Bluestone.Tests.Integration.Engine.Goldens;

/// <summary>
/// P2b-1 (#212, folding in #189): in the engine, a run-time source's events reach plugin instruments through event wires
/// of the one graph. A shared plugin MIDI effect runs once per block and fans out to every instrument after it, and
/// several sources into one effect are merged at its input, none dropped. Each instrument here is a Test Probe, which
/// records what reaches it by frame.
/// </summary>
[Collection(EngineProcessTests.Name)]
public sealed class EventWireEngineTests
{
    [Fact]
    public async Task ASourceThroughOneEffect_ReachesTwoInstruments_EachWithEverything()
    {
        await using var host = new PluginTestHost();
        await using var rig = await StartAsync(host, s =>
        {
            var lead = s.Track("Lead", Melody(), toMaster: true);
            var echo = s.Echo().WithParameter(new ParameterId(0), ControlValue.FromFraction(0));
            s.Chain(lead, echo);
            var harmony = s.Track("Harmony");
            s.Chain(harmony, s.PluginTranspose(5));
            var a = s.Track("A", toMaster: true);
            s.Chain(a, s.Probe(0));
            var b = s.Track("B", toMaster: true);
            s.Chain(b, s.Probe(1));
            s.Connect(SignalKind.Events, SignalNode.Device(echo.Id), SignalNode.Track(harmony));
            s.Connect(SignalKind.Events, SignalNode.Track(harmony), SignalNode.Track(a));
            s.Connect(SignalKind.Events, SignalNode.Track(harmony), SignalNode.Track(b));
        });

        var take = new GoldenTake(rig, "source-effect-fan-out", GoldenClass.Exact, "Lead -> [Echo]; Echo's events -> Harmony [Transpose +5] -> A [probe0] and B [probe1]");
        await take.RenderAsync(48);
        var lines = Lines(take);

        string[] a = [.. lines.Where(l => l.StartsWith("in probe0 ", StringComparison.Ordinal)).Select(l => l["in probe0 ".Length..])];
        string[] b = [.. lines.Where(l => l.StartsWith("in probe1 ", StringComparison.Ordinal)).Select(l => l["in probe1 ".Length..])];
        // The melody's notes as the P2a golden has them at a probe (Echo puts out its input an octave up), five semitones
        // higher, at the same frames.
        Assert.Equal(["f=0 904D64", "f=1500 90515A", "f=3000 804D40", "f=4500 805140", "f=4500 905450", "f=4500 905946", "f=6000 805940", "f=7500 805440"], a);
        Assert.Equal(a, b);
        Assert.Empty(take.Hanging);

        // Neither way is left out for sharing the effect, as one route per effect once did.
        Assert.Empty(SourceRouteProblems(rig));
    }

    [Fact]
    public async Task TwoTracksIntoOneEffect_AreMergedThere_NoneDropped()
    {
        await using var host = new PluginTestHost();
        await using var rig = await StartAsync(host, s =>
        {
            var first = s.Track("First", [Note(0, 60, 60, 100)], toMaster: true);
            var firstEcho = s.Echo().WithParameter(new ParameterId(0), ControlValue.FromFraction(0));
            s.Chain(first, firstEcho);
            var second = s.Track("Second", [Note(30, 67, 60, 90)], toMaster: true);
            var secondEcho = s.Echo().WithParameter(new ParameterId(0), ControlValue.FromFraction(0));
            s.Chain(second, secondEcho);
            var harmony = s.Track("Harmony", toMaster: true);
            s.Chain(harmony, s.PluginTranspose(5), s.Probe(0));
            s.Connect(SignalKind.Events, SignalNode.Device(firstEcho.Id), SignalNode.Track(harmony));
            s.Connect(SignalKind.Events, SignalNode.Device(secondEcho.Id), SignalNode.Track(harmony));
        });

        var take = new GoldenTake(rig, "two-sources-one-effect", GoldenClass.Exact, "First -> [Echo]; Second -> [Echo]; both Echoes' events -> Harmony [Transpose +5, probe0]");
        await take.RenderAsync(48);
        var probe = Lines(take).Where(l => l.StartsWith("in probe0 ", StringComparison.Ordinal)).Select(l => l["in probe0 ".Length..]).ToArray();

        // Both sources' notes (Echo puts out its input an octave up), transposed, at their own frames.
        Assert.Equal(["f=0 904D64", "f=1500 90545A", "f=3000 804D40", "f=4500 805440"], probe);
        Assert.Empty(take.Hanging);
        Assert.Empty(SourceRouteProblems(rig));
    }

    [Fact]
    public async Task OneSourceThroughTwoWaysIntoOneEffect_ReachesItByBoth()
    {
        await using var host = new PluginTestHost();
        await using var rig = await StartAsync(host, s =>
        {
            var lead = s.Track("Lead", [Note(0, 60, 60, 100)], toMaster: true);
            var echo = s.Echo().WithParameter(new ParameterId(0), ControlValue.FromFraction(0));
            s.Chain(lead, echo);
            var fifth = s.Track("Fifth");
            s.Chain(fifth, s.PluginTranspose(5));
            var seventh = s.Track("Seventh");
            s.Chain(seventh, s.PluginTranspose(7));
            var shared = s.Track("Shared", toMaster: true);
            s.Chain(shared, s.PluginTranspose(12), s.Probe(0));
            s.Connect(SignalKind.Events, SignalNode.Device(echo.Id), SignalNode.Track(fifth));
            s.Connect(SignalKind.Events, SignalNode.Device(echo.Id), SignalNode.Track(seventh));
            s.Connect(SignalKind.Events, SignalNode.Track(fifth), SignalNode.Track(shared));
            s.Connect(SignalKind.Events, SignalNode.Track(seventh), SignalNode.Track(shared));
        });

        var take = new GoldenTake(rig, "one-source-diamond", GoldenClass.Exact, "Lead -> [Echo]; Echo's events -> Fifth [Transpose +5] and Seventh [Transpose +7] -> Shared [Transpose +12, probe0]");
        await take.RenderAsync(48);
        var probe = Lines(take).Where(l => l.StartsWith("in probe0 ", StringComparison.Ordinal)).Select(l => l["in probe0 ".Length..]).Order(StringComparer.Ordinal).ToArray();

        // Echo's note (an octave up, 72) by both ways, +5 and +7, then +12 in the shared effect, at the source's frames.
        Assert.Equal(["f=0 905964", "f=0 905B64", "f=3000 805940", "f=3000 805B40"], probe);
        Assert.Empty(take.Hanging);
        Assert.Empty(SourceRouteProblems(rig));
    }

    [Fact]
    public async Task ATracksLiveRouteIntoAnEffectTheGraphRuns_ReachesTheSharedEffect()
    {
        await using var host = new PluginTestHost();
        string? effect = null;
        await using var rig = await StartAsync(host, s =>
        {
            var lead = s.Track("Lead", [Note(0, 60, 60, 100)], toMaster: true);
            var echo = s.Echo().WithParameter(new ParameterId(0), ControlValue.FromFraction(0));
            s.Chain(lead, echo);
            var transpose = s.PluginTranspose(5);
            effect = transpose.DisplayName;
            var harmony = s.Track("Harmony", toMaster: true);
            s.Chain(harmony, transpose, s.Probe(0));
            var keys = s.Track("Keys");
            s.Connect(SignalKind.Events, SignalNode.Device(echo.Id), SignalNode.Track(harmony));
            s.Connect(SignalKind.Events, SignalNode.Track(keys), SignalNode.Track(harmony));
        });

        var live = rig.Controller.Live;
        Assert.Equal(LiveTargetKind.Software, Assert.Single(live.PlansOf(rig.Track("Keys"))).Target);
        Assert.DoesNotContain(live.RouteProblems, problem => problem.Contains(effect!, StringComparison.Ordinal));

        await rig.RefreshAsync();
        Assert.Equal(LiveTargetKind.Software, Assert.Single(live.PlansOf(rig.Track("Keys"))).Target);
        Assert.DoesNotContain(live.RouteProblems, problem => problem.Contains(effect!, StringComparison.Ordinal));

        var take = new GoldenTake(rig, "live-source-through-shared-effect", GoldenClass.Exact, $"Lead -> [Echo]; Echo and Keys live input -> Harmony [{effect}, probe0]");
        await take.RenderAsync(48,
            rig.Key("Keys", 4 * Block, 0x90, 60, 100),
            rig.Key("Keys", 12 * Block, 0x80, 60, 64));
        var probe = Lines(take).Where(l => l.StartsWith("in probe0 ", StringComparison.Ordinal)).ToArray();

        Assert.Contains(probe, line => line.EndsWith("904164", StringComparison.Ordinal));
        Assert.Contains(probe, line => line.EndsWith("804140", StringComparison.Ordinal));
        Assert.Empty(take.Hanging);
    }

    private static string[] Lines(GoldenTake take) => take.Finish().Split('\n');

    // Ways from a source left out; a track's live input is routed through the graph.
    private static IEnumerable<string> SourceRouteProblems(GoldenRig rig) =>
        rig.Controller.Live.RouteProblems.Where(p => !p.StartsWith("Live input ", StringComparison.Ordinal));

    private static TrackEvent[] Melody() =>
    [
        Note(0, 60, 60, 100),
        Note(30, 64, 60, 90),
        new ControllerEvent(new Tick(45), MidiChannel.FromIndex(0), ControllerNumber.ModulationWheel, ControlValue.FromSevenBit(64)),
        Note(90, 67, 60, 80),
        Note(90, 72, 30, 70),
    ];

    private static NoteEvent Note(long tick, int key, long length, int velocity) =>
        new(new Tick(tick), new TickSpan(length), MidiChannel.FromIndex(0), new NoteNumber(key), new Velocity(velocity));
}
