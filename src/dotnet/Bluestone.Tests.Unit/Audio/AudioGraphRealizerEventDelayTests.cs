using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Tests.Unit.Audio;

/// <summary>
/// The realizer's switch for a run-time source's events (ADR 0056, <see cref="AudioGraphRealizer.DelayEventsOneBlock"/>):
/// off, the source's events reach the plugin after it in the same block; on, one block later, held by the source's event
/// output and compensated, so the source's audio is delayed one block more on its way to the master.
/// </summary>
public sealed class AudioGraphRealizerEventDelayTests
{
    private const int Rate = 48_000;
    private const int Block = 128;

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void DelayingEventsOneBlock_HoldsTheSourcesEvents_AndCompensatesForTheBlock(bool delay, int delayBlocks)
    {
        var sourceKey = Guid.NewGuid();
        var instrumentKey = Guid.NewGuid();
        var builder = new AudioGraphDescriptionBuilder();
        var source = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, sourceKey, "Chords"));
        var instrument = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, instrumentKey, "Synth"));
        builder.ConnectEvents(source, instrument);
        builder.ConnectToMaster(source);
        builder.ConnectToMaster(instrument);
        var description = builder.Build(0, [sourceKey, instrumentKey]);
        using var realizer = new AudioGraphRealizer(Rate, Block, _ => new SilentProcessor()) { DelayEventsOneBlock = delay };

        var realized = realizer.Realize(description);

        var sourceNode = realizer.PluginNodes[sourceKey];
        var instrumentNode = realizer.PluginNodes[instrumentKey];
        Assert.Empty(realized.Problems);
        Assert.Equal(delayBlocks, sourceNode.EventOutput.DelayBlocks);
        Assert.Equal(0, instrumentNode.EventOutput.DelayBlocks);
        Assert.Equal(delayBlocks * Block, realized.Graph.LatencyFrames);
        Assert.Equal(delayBlocks * Block, realized.Graph.DelayToMasterOf(sourceNode));
        Assert.Equal(0, realized.Graph.DelayToMasterOf(instrumentNode));
    }

    [Fact]
    public void SwitchingTheDelayOff_ReleasesTheSourceAtTheNextRealization()
    {
        var sourceKey = Guid.NewGuid();
        var instrumentKey = Guid.NewGuid();
        var builder = new AudioGraphDescriptionBuilder();
        var source = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, sourceKey, "Chords"));
        var instrument = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, instrumentKey, "Synth"));
        builder.ConnectEvents(source, instrument);
        builder.ConnectToMaster(instrument);
        var description = builder.Build(0, [sourceKey, instrumentKey]);
        using var realizer = new AudioGraphRealizer(Rate, Block, _ => new SilentProcessor()) { DelayEventsOneBlock = true };
        realizer.Realize(description);

        realizer.DelayEventsOneBlock = false;
        var realized = realizer.Realize(description);

        Assert.Equal(0, realizer.PluginNodes[sourceKey].EventOutput.DelayBlocks);
        Assert.Equal(0, realized.Graph.LatencyFrames);
    }

    [Fact]
    public async Task HeldOldReader_PlaysTheOldSchedule_WhenAnotherGraphIsRealized()
    {
        var ct = TestContext.Current.CancellationToken;
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var gate = Guid.NewGuid();
        var target = Guid.NewGuid();
        var gateProcessor = new SilentProcessor(() =>
        {
            entered.Set();
            Assert.True(resume.Wait(TimeSpan.FromSeconds(10), ct));
        });
        var targetProcessor = new SilentProcessor();
        using var realizer = new AudioGraphRealizer(Rate, Block, node => node.Key == gate ? gateProcessor : targetProcessor);
        var old = realizer.PrepareGraph(Description(60));
        old.Commit();
        var reading = Task.Run(() => Render(old.Realization.Graph), ct);
        AudioGraphRealizer.PreparedGraph next;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10), ct));
            next = realizer.PrepareGraph(Description(61));
            Assert.Same(old.Realization.Graph.Nodes.Last(), next.Realization.Graph.Nodes.Last());
        }
        finally
        {
            resume.Set();
            await reading.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }

        Assert.Equal(60, targetProcessor.LastNote);
        next.Commit();
        Render(next.Realization.Graph);
        Assert.Equal(61, targetProcessor.LastNote);

        AudioGraphDescription Description(int note)
        {
            var builder = new AudioGraphDescriptionBuilder();
            var first = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, gate, "Gate"));
            var second = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, target, "Target")
            {
                Schedule = new PluginSchedule([new ScheduledEvent(0, PluginEvent.NoteOn(0, 0, note, 100))], []),
            });
            builder.Connect(first, second);
            builder.ConnectToMaster(second);
            return builder.Build(0, [gate, target]);
        }

        static void Render(AudioGraph graph)
        {
            var output = new StereoBuffer(new float[Block], new float[Block]);
            graph.Render(new AudioRenderContext(Block, Rate, true, 0, true), output);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AbortedGraphDoesNotPruneThePublishedDelayHistory(bool throughStrip)
    {
        var fast = Guid.NewGuid();
        var slow = Guid.NewGuid();
        var channel = Guid.NewGuid();
        var first = new SilentProcessor(impulse: true);
        const int offset = 32;
        var second = new SilentProcessor(latency: Block + offset);
        using var realizer = new AudioGraphRealizer(Rate, Block, node => node.Key == fast ? first : second);
        var published = realizer.PrepareGraph(Describe(withFastPath: true));
        published.Commit();
        Assert.All(Render(published.Realization.Graph), s => Assert.Equal(0f, s));
        realizer.PrepareGraph(Describe(withFastPath: false)).Abort();
        var next = realizer.PrepareGraph(Describe(withFastPath: true));
        next.Commit();
        Assert.Equal(1f, Render(next.Realization.Graph)[offset]);

        AudioGraphDescription Describe(bool withFastPath)
        {
            var builder = new AudioGraphDescriptionBuilder();
            if (withFastPath)
            {
                var from = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, fast, "Fast"));
                if (throughStrip)
                {
                    var strip = builder.AddStrip(new DescribedStrip(channel, default));
                    builder.ConnectToStrip(from, strip);
                    builder.RouteStripToMaster(strip);
                }
                else
                {
                    builder.ConnectToMaster(from);
                }
            }

            builder.ConnectToMaster(builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, slow, "Slow")));
            return builder.Build(0, withFastPath ? [fast, slow] : [slow]);
        }

        static float[] Render(AudioGraph graph)
        {
            var left = new float[Block];
            graph.Render(new AudioRenderContext(Block, Rate, true, 0, true), new StereoBuffer(left, new float[Block]));
            return left;
        }
    }

    private sealed class SilentProcessor(Action? onProcess = null, int latency = 0, bool impulse = false) : IPluginProcessor
    {
        private bool _impulse = impulse;
        public event EventHandler<NotificationKind>? Changed
        {
            add
            {
            }

            remove
            {
            }
        }

        public int MaxBlockFrames => Block;

        public int InputChannels => 0;

        public int OutputChannels => 2;

        public int SidechainChannels => 0;

        public int EventCapacity => 16;

        public int ReportedLatencyFrames => latency;

        public int LastNote { get; private set; }

        public BlockOutcome ProcessBlock(int frames, ReadOnlySpan<float> input, Span<float> output, ReadOnlySpan<PluginEvent> inputEvents, Span<PluginEvent> outputEvents, in TransportState transport, ReadOnlySpan<float> sidechain = default)
        {
            onProcess?.Invoke();
            foreach (var e in inputEvents)
            {
                if (e.Kind == PluginEventKind.NoteOn)
                {
                    LastNote = e.Data1;
                }
            }

            output.Clear();
            if (_impulse)
            {
                output[0] = 1;
                output[frames] = 1;
                _impulse = false;
            }

            return new BlockOutcome(ProcessOutcome.Processed, 0, false);
        }

        public bool QueueParameterChange(uint parameterId, double normalizedValue, int sampleOffset) => true;
    }
}
