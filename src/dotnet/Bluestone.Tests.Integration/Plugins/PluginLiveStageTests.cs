using Bluestone.Application.Live;
using Bluestone.Application.Plugins;
using Bluestone.Audio;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Sequencing;
using Bluestone.Midi.Endpoints;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Signal;
using Bluestone.Signal.Live;
using static Bluestone.Tests.Integration.Plugins.PluginTestHost;

namespace Bluestone.Tests.Integration.Plugins;

/// <summary>
/// A plugin MIDI effect on a live route (ADR 0056): its output replaces its input, so a block it cannot run puts out
/// nothing of what it was given, releases what it sounded, and the next block it can run plays again.
/// </summary>
[Collection(PluginProcessTests.Name)]
public sealed class PluginLiveStageTests
{
    private const int Frames = 64;

    [Fact]
    public async Task OnARouteIntoAnInstrument_TheEffectRunsAtTheSongsTransport_NotAStoppedClockOfItsOwn()
    {
        await using var host = new PluginTestHost();
        var plugins = await NativePluginTests.ScanAsync(host, "clap");
        var transpose = await host.CreateRunningAsync(NativePluginTests.Request(plugins["Test Transpose"], "clap", 0, 0, Frames));
        var definition = PluginDeviceHost.DefinitionOf(plugins["Test Transpose"]);
        var device = DeviceInstance.Create(definition.ToReference());
        var context = new LiveContext(Project.CreateNew(), DeviceCatalog.BuiltIn.With(definition), new Dictionary<EndpointId, IMidiOutput>(), id => id == device.Id ? transpose : null, null, null!);
        var runner = LiveRunner.Create(new LiveRoutePlan(default, [LiveRouteStage.Run(device)], LiveTargetKind.Software, null, DeviceId.New()), context, new LiveLatencyMeter());

        runner.Render(new AudioRenderContext(Frames, 48_000, true, 4_800, false, 90), new PluginEvent[Frames]);

        Assert.Equal(new TransportState(4_800, 90, true), Assert.Single(runner.PluginStages).Transport);
    }

    [Fact]
    public async Task ABlockTheEffectCannotRun_PutsOutOnlyTheReleaseOfWhatItSounded_AndTheNextOneRunsAgain()
    {
        await using var host = new PluginTestHost();
        var plugins = await NativePluginTests.ScanAsync(host, "clap");
        var transpose = await host.CreateRunningAsync(NativePluginTests.Request(plugins["Test Transpose"], "clap", 0, 0, Frames));
        await transpose.SetParameterAsync(0, (7 + 24) / 48.0, Ct);
        transpose.RequestPipelineDepth(1);
        var stage = new PluginLiveStage(transpose);
        var tick = 0L;

        Assert.Contains(Run(LiveEvent.NoteOn(0, 0, 60, 100)), e => e.IsNoteOn && e.Data1 == 67);

        // One frame more than the instance takes: the key is not passed on in its place, and the note it sounded ends.
        var output = new LiveEventBuffer();
        var key = LiveEvent.NoteOn(tick, 0, 62, 100);
        stage.Process(new LiveBlock(tick, tick + 1, Frames + 1), [key], output);
        tick++;
        var released = output.Events.ToArray();
        Assert.DoesNotContain(released, e => e.IsNoteOn);
        Assert.Contains(released, e => e.IsNoteOff && e.Data1 == 67);

        Assert.Contains(Run(LiveEvent.NoteOn(0, 0, 64, 100)), e => e.IsNoteOn && e.Data1 == 71);

        // Valid blocks until the instance answers (it may prime first); the key goes into the first.
        List<LiveEvent> Run(LiveEvent first)
        {
            var heard = new List<LiveEvent>();
            for (var i = 0; i < 8 && !heard.Any(e => e.IsNoteOn); i++)
            {
                var buffer = new LiveEventBuffer();
                stage.Process(new LiveBlock(tick, tick + 1, Frames), i == 0 ? [first.At(tick)] : [], buffer);
                tick++;
                heard.AddRange(buffer.Events.ToArray());
            }

            return heard;
        }
    }

    [Fact]
    public async Task ABlockTheEffectCannotRun_ReleasesTheSustainPedal_AndEveryOverlappingNoteItSounded()
    {
        await using var host = new PluginTestHost();
        var plugins = await NativePluginTests.ScanAsync(host, "clap");
        var transpose = await host.CreateRunningAsync(NativePluginTests.Request(plugins["Test Transpose"], "clap", 0, 0, Frames));
        await transpose.SetParameterAsync(0, (7 + 24) / 48.0, Ct);
        transpose.RequestPipelineDepth(1);
        var stage = new PluginLiveStage(transpose);
        var tick = 0L;

        // The pedal goes down and one key is struck twice: the effect puts out the pedal and two overlapping notes.
        var heard = new List<LiveEvent>();
        for (var i = 0; i < 8 && heard.Count(e => e.IsNoteOn) < 2; i++)
        {
            var buffer = new LiveEventBuffer();
            LiveEvent[] keys = i == 0 ? [new LiveEvent(tick, LiveEventKind.ControlChange, 0, 64, 127), LiveEvent.NoteOn(tick, 0, 60, 100), LiveEvent.NoteOn(tick, 0, 60, 100)] : [];
            stage.Process(new LiveBlock(tick, tick + 1, Frames), keys, buffer);
            tick++;
            heard.AddRange(buffer.Events.ToArray());
        }

        Assert.Equal(2, heard.Count(e => e.IsNoteOn && e.Data1 == 67));
        Assert.Contains(heard, e => e.Kind == LiveEventKind.ControlChange && e.Data1 == 64 && e.Data2 == 127);

        // A block it cannot run: the pedal comes up and both notes end.
        var output = new LiveEventBuffer();
        stage.Process(new LiveBlock(tick, tick + 1, Frames + 1), [], output);
        var released = output.Events.ToArray();
        Assert.Contains(released, e => e.Kind == LiveEventKind.ControlChange && e.Data1 == 64 && e.Data2 == 0);
        Assert.Equal(2, released.Count(e => e.IsNoteOff && e.Data1 == 67));
    }

    [Fact]
    public async Task PluginStage_PreservesRetiredReleaseProvenanceAcrossRecoveredNotes()
    {
        await using var host = new PluginTestHost();
        var plugins = await NativePluginTests.ScanAsync(host, "clap");
        var transpose = await host.CreateRunningAsync(NativePluginTests.Request(plugins["Test Transpose"], "clap", 0, 0, Frames));
        transpose.RequestPipelineDepth(1);
        var junction = new LiveJunction(Guid.NewGuid(), 1);
        var chain = new LiveChain([(new PluginLiveStage(transpose), EventClass.Notes)], junctions: [junction]);
        var tick = 0L;

        Assert.Contains(Run(Versioned(LiveEvent.NoteOn(tick, 0, 60, 100), 0)), e => e.IsNoteOn);
        Assert.True(chain.Notes.HasHeldNotes(junction.Key));

        Assert.Contains(Run(Versioned(LiveEvent.NoteOn(tick, 0, 60, 100), 1)), e => e.IsNoteOn);
        Assert.True(chain.Notes.HasHeldNotes(junction.Key));

        var releases = Run(Versioned(LiveEvent.NoteOff(tick, 0, 60), 1) with { IsRetiredRelease = true });

        Assert.Contains(releases, e => e.IsNoteOff && e.IsRetiredRelease);
        Assert.True(chain.Notes.HasHeldNotes(junction.Key));

        List<LiveEvent> Run(LiveEvent first)
        {
            var heard = new List<LiveEvent>();
            for (var i = 0; i < 8 && !heard.Any(e => e.IsNoteOn || e.IsNoteOff); i++)
            {
                var output = new LiveEventBuffer();
                chain.Process(new LiveBlock(tick, tick + 1, Frames), i == 0 ? [first.At(tick)] : [], output);
                tick++;
                heard.AddRange(output.Events.ToArray());
            }

            return heard;
        }

        static LiveEvent Versioned(LiveEvent e, long version) => e with { SourceVersion = version, HasSourceVersion = true };
    }

    [Fact]
    public async Task AFailedEffect_ClearsItsOutputObservationsWithoutClearingItsInput_AndRecovers()
    {
        await using var host = new PluginTestHost();
        var plugins = await NativePluginTests.ScanAsync(host, "clap");
        var transpose = await host.CreateRunningAsync(NativePluginTests.Request(plugins["Test Transpose"], "clap", 0, 0, Frames));
        await transpose.SetParameterAsync(0, (7 + 24) / 48.0, Ct);
        transpose.RequestPipelineDepth(1);
        var stage = new PluginLiveStage(transpose);
        var inputKey = Guid.NewGuid();
        var outputKey = Guid.NewGuid();
        var chain = new LiveChain(
            [(stage, EventClass.Notes)],
            capacity: 1024,
            junctions: [new(inputKey, 0), new(outputKey, 1)]);
        var output = new LiveEventBuffer(1024);
        LiveEvent[] overlaps = [.. Enumerable.Repeat(LiveEvent.NoteOn(0, 0, 60, 100), 60)];
        var tick = 0L;

        for (var block = 0; block < 10; block++)
        {
            output.Clear();
            chain.Process(new LiveBlock(tick, tick + 1, Frames), overlaps, output);
            tick++;
        }

        Assert.True(chain.Notes.HasHeldNotes(inputKey));
        Assert.True(chain.Notes.HasHeldNotes(outputKey));

        output.Clear();
        chain.Process(new LiveBlock(tick, tick + 1, Frames + 1), [], output);
        tick++;
        Assert.True(chain.Notes.HasHeldNotes(inputKey));
        Assert.False(chain.Notes.HasHeldNotes(outputKey));
        Assert.Equal(255, output.Events.ToArray().Count(e => e.IsNoteOff && e.Data1 == 67));

        var recovered = new List<LiveEvent>();
        for (var block = 0; block < 8 && !recovered.Any(e => e.IsNoteOn && e.Data1 == 69); block++)
        {
            output.Clear();
            chain.Process(
                new LiveBlock(tick, tick + 1, Frames),
                block == 0 ? [LiveEvent.NoteOn(tick, 0, 62, 100)] : [],
                output);
            tick++;
            recovered.AddRange(output.Events.ToArray());
        }

        Assert.Contains(recovered, e => e.IsNoteOn && e.Data1 == 69);
        Assert.True(chain.Notes.HasHeldNotes(outputKey));

        output.Clear();
        chain.Process(new LiveBlock(tick, tick + 1, Frames), [LiveEvent.NoteOff(tick, 0, 62)], output);
        Assert.False(chain.Notes.HasHeldNotes(outputKey));
        Assert.True(chain.Notes.HasHeldNotes(inputKey));
    }
}
