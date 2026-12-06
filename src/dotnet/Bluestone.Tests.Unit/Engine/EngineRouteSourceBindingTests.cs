using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Domain.Time;
using Bluestone.Engine;
using Bluestone.Engine.Protocol;
using Bluestone.Midi.Timing;
using Bluestone.Playback;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;
using PluginTransport = Bluestone.Plugins.Protocol.Exchange.TransportState;

namespace Bluestone.Tests.Unit.Engine;

public sealed class EngineRouteSourceBindingTests
{
    [Fact]
    public void RebindingToANewSourceNode_ClearsThePreviousFailureVersionWatermark()
    {
        const int frames = 64;
        var junction = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        var instrument = Guid.NewGuid();
        var spec = new SetRoute(1, Guid.NewGuid(), -1, 960, [], instrument, Source: sourceId)
        {
            Junctions = [new RouteJunction(junction, 0)],
        };
        using var playback = new PlaybackEngine(
            SystemMonotonicClock.Instance,
            TempoMap.Constant(new Ppqn(960), Tempo.Default));
        var route = EngineRoute.Create(spec, null, playback, new LiveMeter(), _ => throw new InvalidOperationException(), out var unknown);
        Assert.Null(unknown);

        var oldSource = new PluginNode(new TestProcessor { Fail = true }, "old source", frames);
        var context = new AudioRenderContext(frames, 48_000, false, 0, false);
        var input = new StereoBuffer(new float[frames], new float[frames]);
        var output = new StereoBuffer(new float[frames], new float[frames]);
        oldSource.Render(context, input, output);
        Assert.Equal(1, oldSource.EventOutput.FailureVersion);

        route.BindSource(oldSource);
        ProcessSourceEvents(route, oldSource, context, [PluginEvent.NoteOn(0, 0, 69, 100)], frames);
        Assert.True(route.Notes.HasHeldNotes(junction));
        ProcessSourceEvents(route, oldSource, context, [PluginEvent.NoteOff(0, 0, 69)], frames);
        Assert.False(route.Notes.HasHeldNotes(junction));

        var newSource = new PluginNode(new TestProcessor(), "new source", frames);
        route.BindSource(newSource);
        ProcessSourceEvents(route, newSource, context, [PluginEvent.NoteOn(0, 0, 69, 100)], frames);

        Assert.True(route.Notes.HasHeldNotes(junction));
        ProcessSourceEvents(route, newSource, context, [], frames);
        Assert.True(route.Notes.HasHeldNotes(junction));
    }

    private static void ProcessSourceEvents(EngineRoute route, PluginNode source, in AudioRenderContext context, PluginEvent[] events, int frames)
    {
        source.EventOutput.Publish(context, events);
        route.Render(context, new PluginEvent[frames]);
    }

    private sealed class TestProcessor : IPluginProcessor
    {
        public event EventHandler<NotificationKind>? Changed
        {
            add { }
            remove { }
        }

        public bool Fail { get; init; }

        public int MaxBlockFrames => 64;

        public int InputChannels => 0;

        public int OutputChannels => 2;

        public int SidechainChannels => 0;

        public int EventCapacity => 64;

        public int ReportedLatencyFrames => 0;

        public BlockOutcome ProcessBlock(int frames, ReadOnlySpan<float> input, Span<float> output, ReadOnlySpan<PluginEvent> inputEvents, Span<PluginEvent> outputEvents, in PluginTransport transport, ReadOnlySpan<float> sidechain = default)
        {
            output.Clear();
            return Fail
                ? new BlockOutcome(ProcessOutcome.PluginError, 0, false)
                : new BlockOutcome(ProcessOutcome.Processed, 0, false);
        }

        public bool QueueParameterChange(uint parameterId, double normalizedValue, int sampleOffset) => true;
    }
}
