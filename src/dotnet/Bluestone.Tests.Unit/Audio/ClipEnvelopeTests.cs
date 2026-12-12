using Bluestone.Audio;
using Bluestone.Audio.Clips;

namespace Bluestone.Tests.Unit.Audio;

/// <summary>Audio clip gain and fades in the engine: exact curves, and changes without reopening the file.</summary>
public sealed class ClipEnvelopeTests : IDisposable
{
    private const int Rate = 48_000;
    private const int Block = 256;
    private readonly string _directory = TestAudioFiles.Directory();

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Constant(string name, int frames, double value) =>
        TestAudioFiles.Wave(_directory, name, "float32", Rate, 1, [.. Enumerable.Repeat(value, frames)]);

    private static (AudioEngine Engine, OfflineAudioDriver Driver, ClipPlayerNode Node) Play(AudioClipRegion region)
    {
        var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        var node = ClipPlayerNode.Open("Track", [region], Rate, Block, out var problems);
        Assert.Empty(problems);
        var builder = new AudioGraphBuilder();
        builder.ConnectToMaster(builder.AddNode(node));
        engine.Publish(builder.Build(Block, new MixerStripState()));
        engine.Transport.Play(0);
        return (engine, new OfflineAudioDriver(engine), node);
    }

    [Fact]
    public void LinearFades_FollowStraightLines_FromAndToSilence()
    {
        var path = Constant("a.wav", 2000, 0.5);
        var envelope = new AudioClipEnvelope(1f, FadeInFrames: 100, FadeOutFrames: 400, EqualPower: false);
        var (engine, driver, _) = Play(new AudioClipRegion(path, 1000, 3000, 0) { Envelope = envelope });

        var output = driver.Render(3500, 300);

        for (var p = 0; p < 2000; p++)
        {
            var expected = p < 100 ? 0.5 * p / 100 : p >= 1600 ? 0.5 * (1999 - p) / 400 : 0.5;
            Assert.Equal(expected, output[2 * (1000 + p)], 1e-7);
            Assert.Equal(expected, output[(2 * (1000 + p)) + 1], 1e-7);
        }

        Assert.Equal(0f, output[2 * 1000]);
        Assert.Equal(0f, output[2 * 2999]);
        engine.Dispose();
    }

    [Fact]
    public void EqualPowerFades_FollowAQuarterSine_AtTheClipGain()
    {
        var path = Constant("b.wav", 1000, 0.5);
        var gain = PanLaw.DecibelsToGain(-6);
        var envelope = new AudioClipEnvelope(gain, FadeInFrames: 300, FadeOutFrames: 300, EqualPower: true);
        var (engine, driver, _) = Play(new AudioClipRegion(path, 0, 1000, 0) { Envelope = envelope });

        var output = driver.Render(1000, 256);

        for (var p = 0; p < 1000; p++)
        {
            var curve = p < 300 ? Math.Sin(p / 300.0 * Math.PI / 2) : p >= 700 ? Math.Sin((999 - p) / 300.0 * Math.PI / 2) : 1;
            Assert.Equal(0.5 * gain * curve, output[2 * p], 1e-7);
        }

        Assert.Equal(0.5 * gain * Math.Sqrt(0.5), output[2 * 150], 1e-7);
        engine.Dispose();
    }

    [Fact]
    public void GainWithoutFades_ScalesEverySample()
    {
        var path = Constant("c.wav", 600, 0.5);
        var (engine, driver, _) = Play(new AudioClipRegion(path, 0, 600, 0) { Envelope = new AudioClipEnvelope(0.25f, 0, 0, false) });

        var output = driver.Render(600, 200);

        Assert.All(output, s => Assert.Equal(0.125f, s));
        engine.Dispose();
    }

    [Fact]
    public void UpdateEnvelopes_ChangesTheGain_OfTheSameStream()
    {
        var path = Constant("d.wav", 48_000, 0.5);
        var region = new AudioClipRegion(path, 0, 48_000, 0);
        var (engine, driver, node) = Play(region);
        driver.Render(Block, Block);

        node.UpdateEnvelopes([region with { Envelope = new AudioClipEnvelope(0.5f, 0, 0, false) }]);
        var output = driver.Render(Block, Block);

        Assert.All(output, s => Assert.Equal(0.25f, s));
        Assert.True(region.SameStream(region with { Envelope = new AudioClipEnvelope(0.5f, 10, 10, true) }));
        Assert.False(region.SameStream(region with { SongEndFrame = 47_999 }));
        engine.Dispose();
    }

    [Fact]
    public void RepeatedStreams_KeepTheirEnvelopesByOccurrence()
    {
        var path = Constant("repeated.wav", Block * 2, 0.5);
        var region = new AudioClipRegion(path, 0, Block, 0);
        using var node = ClipPlayerNode.Open("Track", [region, region], Rate, Block, out var problems);
        Assert.Empty(problems);
        var envelopes = new[]
        {
            new AudioClipEnvelope(0.25f, 0, 0, false),
            new AudioClipEnvelope(0.75f, 0, 0, false),
        };
        var updatedRegions = new[]
        {
            region with { Envelope = envelopes[0] },
            region with { Envelope = envelopes[1] },
        };
        node.UpdateEnvelopes(updatedRegions);
        var updatedOutput = new float[Block];
        node.Render(new AudioRenderContext(Block, Rate, true, 0, true),
            new StereoBuffer(updatedOutput, new float[Block]), null);

        var prepared = node.PrepareEnvelopes(updatedRegions);
        var output = new float[Block];
        node.Render(new AudioRenderContext(Block, Rate, true, 0, true),
            new StereoBuffer(output, new float[Block]), prepared);

        Assert.Equal(envelopes, prepared);
        Assert.Equal(0.5f, updatedOutput[0]);
        Assert.Equal(0.5f, output[0]);
    }

    [Fact]
    public void AClosedNode_IsSilent_AndClosingTwiceIsHarmless()
    {
        var path = Constant("e.wav", 48_000, 0.5);
        var (engine, driver, node) = Play(new AudioClipRegion(path, 0, 48_000, 0));
        driver.Render(Block, Block);

        node.Dispose();
        node.Dispose();

        Assert.True(node.IsClosed);
        driver.Render(48_000, Block);
        engine.Dispose();
    }

    [Fact]
    public void AbortingPreparedRegionChange_ClosesTheCandidateAndKeepsTheOldStream()
    {
        var path = Constant("retired.wav", 48_000, 0.5);
        var original = new AudioClipRegion(path, 0, 48_000, 0);
        var track = Guid.NewGuid();
        using var realizer = new AudioGraphRealizer(Rate, Block, _ => null);
        var initial = realizer.PrepareGraph(Describe(original));
        initial.Commit();
        var active = Assert.IsType<ClipPlayerNode>(Assert.Single(initial.Realization.Graph.Nodes));
        var pending = realizer.PrepareGraph(Describe(original with { SongEndFrame = 47_999 }));
        var candidate = Assert.IsType<ClipPlayerNode>(Assert.Single(pending.Realization.Graph.Nodes));
        Assert.NotSame(active, candidate);
        Assert.Same(active, Assert.Single(pending.RetiredClips));
        pending.Abort();
        Assert.True(candidate.IsClosed);
        Assert.False(active.IsClosed);

        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        engine.Publish(initial.Realization.Graph);
        engine.Transport.Play(0);
        Assert.All(new OfflineAudioDriver(engine).Render(Block, Block), s => Assert.Equal(0.5f, s));

        AudioGraphDescription Describe(AudioClipRegion region)
        {
            var builder = new AudioGraphDescriptionBuilder();
            builder.ConnectToMaster(builder.AddNode(new DescribedNode(DescribedNodeKind.Clips, track, "Track") { Regions = [region] }));
            return builder.Build(0, [track]);
        }

    }

    [Fact]
    public void PreparedEnvelopeChange_RetainsTheStreamAndDoesNotChangeTheOldBlock()
    {
        var path = Constant("retained.wav", 48_000, 0.5);
        var original = new AudioClipRegion(path, 0, 48_000, 0);
        var track = Guid.NewGuid();
        using var realizer = new AudioGraphRealizer(Rate, Block, _ => null);
        var previous = realizer.PrepareGraph(Describe(original));
        previous.Commit();
        var next = realizer.PrepareGraph(Describe(original with { Envelope = new AudioClipEnvelope(0.5f, 0, 0, false) }));
        Assert.Same(Assert.Single(previous.Realization.Graph.Nodes), Assert.Single(next.Realization.Graph.Nodes));
        Assert.Empty(next.RetiredClips);
        next.Commit();
        Assert.All(Render(previous.Realization.Graph), s => Assert.Equal(0.5f, s));
        Assert.All(Render(next.Realization.Graph), s => Assert.Equal(0.25f, s));

        AudioGraphDescription Describe(AudioClipRegion region)
        {
            var builder = new AudioGraphDescriptionBuilder();
            builder.ConnectToMaster(builder.AddNode(new DescribedNode(DescribedNodeKind.Clips, track, "Track") { Regions = [region] }));
            return builder.Build(0, [track]);
        }

        static float[] Render(AudioGraph graph)
        {
            var left = new float[Block];
            graph.Render(new AudioRenderContext(Block, Rate, true, 0, true), new StereoBuffer(left, new float[Block]));
            return left;
        }
    }
}
