using Bluestone.Audio;

namespace Bluestone.Tests.Unit.Audio;

/// <summary>ADR 0056: an event edge carries no audio, renders its source first, and its source's latency is compensated after it.</summary>
public sealed class AudioGraphEventEdgeTests
{
    private const int Block = 64;

    [Fact]
    public void AnEventEdge_RendersTheSourceFirst_EvenWhenTheDestinationHasAudioOfItsOwn()
    {
        var order = new List<string>();
        var builder = new AudioGraphBuilder();
        var other = builder.AddNode(new Probe("other", 0, order));
        var destination = builder.AddNode(new Probe("destination", 0, order));
        var source = builder.AddNode(new Probe("source", 0, order));
        builder.Connect(other, destination);
        builder.ConnectToMaster(destination);
        builder.ConnectToMaster(source);
        builder.ConnectEvents(source, destination);
        var graph = builder.Build(Block, new MixerStripState());

        Render(graph);

        Assert.True(order.IndexOf("source") < order.IndexOf("destination"), string.Join(", ", order));
    }

    [Fact]
    public void WithoutAnEventEdge_TheOrderFollowsTheNodes()
    {
        var order = new List<string>();
        var builder = new AudioGraphBuilder();
        var destination = builder.AddNode(new Probe("destination", 0, order));
        var source = builder.AddNode(new Probe("source", 0, order));
        builder.ConnectToMaster(destination);
        builder.ConnectToMaster(source);
        var graph = builder.Build(Block, new MixerStripState());

        Render(graph);

        Assert.True(order.IndexOf("destination") < order.IndexOf("source"));
    }

    [Fact]
    public void TheSourcesLatency_IsCompensatedAfterTheDestination_AndCarriesNoAudio()
    {
        var order = new List<string>();
        var builder = new AudioGraphBuilder();
        var source = new Probe("source", 100, order) { Level = 1 };
        var destination = new Probe("destination", 10, order);
        var sourceIndex = builder.AddNode(source);
        var destinationIndex = builder.AddNode(destination);
        builder.ConnectEvents(sourceIndex, destinationIndex);
        builder.ConnectToMaster(destinationIndex);
        var graph = builder.Build(Block, new MixerStripState());

        Render(graph);

        // The destination's events come 100 frames late, so its output does too: 110 in all, and nothing reaches it as audio.
        Assert.Equal(110, graph.LatencyFrames);
        Assert.Equal(0f, destination.InputPeak);
    }

    [Fact]
    public void AnEventEdgeDelayedOneBlock_AddsTheBlockToTheCompensation()
    {
        var order = new List<string>();
        var builder = new AudioGraphBuilder();
        var source = builder.AddNode(new Probe("source", 100, order));
        var destination = builder.AddNode(new Probe("destination", 0, order));
        builder.ConnectEvents(source, destination, Block);
        builder.ConnectToMaster(destination);
        var graph = builder.Build(Block, new MixerStripState());

        Assert.Equal(100 + Block, graph.LatencyFrames);
    }

    [Fact]
    public void AnEventEdgeThatWouldCloseALoop_IsLeftOut()
    {
        var order = new List<string>();
        var builder = new AudioGraphBuilder();
        var a = builder.AddNode(new Probe("a", 0, order));
        var b = builder.AddNode(new Probe("b", 0, order));
        builder.Connect(a, b);
        builder.ConnectEvents(b, a);
        builder.ConnectToMaster(b);

        var graph = builder.Build(Block, new MixerStripState());
        Render(graph);

        Assert.Equal(["a", "b"], order);
        Assert.Equal([(b, a)], builder.LoopingEventEdges());
    }

    private static void Render(AudioGraph graph)
    {
        var output = new StereoBuffer(new float[Block], new float[Block]);
        graph.Render(new AudioRenderContext(Block, 48_000, true, 0, true), output);
    }

    private sealed class Probe(string name, int latency, List<string> order) : AudioNode
    {
        public override string Name => name;

        public override int LatencyFrames => latency;

        public float Level { get; init; }

        public float InputPeak { get; private set; }

        public override void Render(in AudioRenderContext context, StereoBuffer input, StereoBuffer output)
        {
            order.Add(name);
            for (var i = 0; i < context.Frames; i++)
            {
                InputPeak = Math.Max(InputPeak, Math.Abs(input.Left[i]));
                output.Left[i] = Level;
                output.Right[i] = Level;
            }
        }
    }
}
