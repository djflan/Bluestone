using System.Diagnostics;
using Bluestone.Application.Audio;
using Bluestone.Audio;
using Bluestone.Audio.Devices;
using Bluestone.Audio.Plugins;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Tests.Unit.Plugins;

namespace Bluestone.Tests.Unit.Audio;

/// <summary>
/// Plugin collects in the engine's device callback share one budget (ADR 0044 step 7). Stalled-worker tests exercise
/// 64 and 128 frames; the three-plugin test measures Render wall time of qualified depth-1 misses, not worker-wait time.
/// </summary>
public sealed class CollectBudgetTests : IDisposable
{
    private const int Rate = 48_000;
    private const double Share = 0.6;
    private readonly TestDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Theory]
    [InlineData(64)]
    [InlineData(128)]
    public void FastestRenderTimeForDepthOneDeadlineMisses_IsWithinTheBudgetAndTolerance(int frames)
    {
        var shape = new ExchangeOptions(frames, 0, 2);
        const int rounds = 7;
        const int callbacksPerRound = 3;
        const int warmupCallbacks = 1;
        var budget = TimeSpan.FromSeconds(Share * frames / Rate);
        var renderTimes = new List<TimeSpan>(rounds * (callbacksPerRound - warmupCallbacks));

        for (var round = 0; round < rounds; round++)
        {
            var workers = new List<WorkerBlockExchange>();
            var instances = new List<AttachedPluginInstance>();
            try
            {
                var builder = new AudioGraphBuilder();
                for (var i = 0; i < 3; i++)
                {
                    var path = _directory.File($"plugin-{round}-{i}");
                    workers.Add(WorkerBlockExchange.Create(path, shape, 1));
                    var instance = new AttachedPluginInstance(shape, 1, TimeSpan.FromMilliseconds(2), bypassOnFailure: false);
                    instances.Add(instance);
                    instance.Attach(new PluginDataPlane(path, 1, shape));
                    builder.ConnectToMaster(builder.AddNode(new PluginNode(instance, $"Plugin {i}", frames)));
                }

                using var engine = new AudioEngine(Rate, frames, streamFromDisk: false) { CollectBudgetShare = Share };
                engine.Publish(builder.Build(frames, new MixerStripState()));
                var buffer = new float[2 * frames];
                for (var callback = 0; callback < callbacksPerRound; callback++)
                {
                    var missesBefore = instances.Select(i => i.LiveDeadlineMisses).ToArray();
                    var started = Stopwatch.GetTimestamp();
                    engine.Render(buffer, frames, 2, new AudioDeviceBlock(callback * frames, started, TimeSpan.Zero, Rate, false));
                    var renderTime = Stopwatch.GetElapsedTime(started);

                    // A miss marks a depth-1 late result; it is not a measurement of time spent waiting on workers.
                    for (var i = 0; i < instances.Count; i++)
                    {
                        Assert.Equal(1L, instances[i].LiveDeadlineMisses - missesBefore[i]);
                    }

                    Assert.All(buffer, s => Assert.Equal(0f, s));
                    if (callback >= warmupCallbacks)
                    {
                        renderTimes.Add(renderTime);
                    }
                }
            }
            finally
            {
                instances.ForEach(i => i.Dispose());
                workers.ForEach(w => w.Dispose());
            }
        }

        var orderedTimes = renderTimes.Order().ToArray();
        Assert.Equal(rounds * (callbacksPerRound - warmupCallbacks), orderedTimes.Length);
        var fastest = orderedTimes[0];
        var tolerance = TimeSpan.FromMilliseconds(0.25);
        // The miss counters qualify depth-1 late results, not worker-wait time. The fastest Render sample reduces
        // sensitivity to scheduler preemption; the lower bound also rejects a callback that skipped waiting.
        var lowerBound = budget - tolerance;
        var upperBound = budget + tolerance;
        Assert.True(
            fastest >= lowerBound && fastest <= upperBound,
            $"Fastest Render wall time for {orderedTimes.Length} depth-1 deadline-miss callbacks was {fastest.TotalMilliseconds:0.000} ms (range {fastest.TotalMilliseconds:0.000}-{orderedTimes[^1].TotalMilliseconds:0.000} ms); expected {lowerBound.TotalMilliseconds:0.000}-{upperBound.TotalMilliseconds:0.000} ms around budget {budget.TotalMilliseconds:0.000} ms.");
    }

    [Theory]
    [InlineData(64)]
    [InlineData(128)]
    public void InProcess_ASourceAndTheInstrumentItPlays_WhoseWorkersStall_WaitNoLongerThanTheBudgetInAll(int frames)
    {
        // Bluestone's own process rendering in the device callback (no render-ahead queue) bounds its collects as the
        // engine process does (ADR 0056): a depth-1 run-time source in series with the depth-1 instrument it plays.
        Assert.Equal(Share, AudioPlayback.CollectShareFor(0));
        Assert.Equal(0, AudioPlayback.CollectShareFor(512));
        var shape = new ExchangeOptions(frames, 0, 2);
        var workers = new List<WorkerBlockExchange>();
        var hosts = new List<HostBlockExchange>();
        var builder = new AudioGraphBuilder();
        var nodes = new int[2];
        for (var i = 0; i < nodes.Length; i++)
        {
            var path = _directory.File($"in-process-{i}");
            workers.Add(WorkerBlockExchange.Create(path, shape, 1));
            var host = HostBlockExchange.Open(path, 1, shape);
            hosts.Add(host);
            nodes[i] = builder.AddNode(new PluginNode(new InProcessProcessor(host, shape), i == 0 ? "Source" : "Instrument", frames));
            builder.ConnectToMaster(nodes[i]);
        }

        builder.ConnectEvents(nodes[0], nodes[1], 0);
        try
        {
            using var engine = new AudioEngine(Rate, frames, streamFromDisk: false) { CollectBudgetShare = AudioPlayback.CollectShareFor(0) };
            engine.Publish(builder.Build(frames, new MixerStripState()));
            var buffer = new float[2 * frames];
            var budget = TimeSpan.FromSeconds(Share * frames / Rate);
            var waits = new List<TimeSpan>();
            for (var callback = 0; callback < 20; callback++)
            {
                var started = Stopwatch.GetTimestamp();
                engine.Render(buffer, frames, 2, new AudioDeviceBlock(callback * frames, started, TimeSpan.Zero, Rate, false));
                waits.Add(Stopwatch.GetElapsedTime(started));
            }

            // Unbounded, every callback would wait 2 × 2 ms.
            var shortest = waits.Min();
            Assert.True(shortest <= budget + TimeSpan.FromMilliseconds(0.25), $"Shortest callback {shortest.TotalMilliseconds:0.000} ms; budget {budget.TotalMilliseconds:0.000} ms.");
        }
        finally
        {
            hosts.ForEach(h => h.Dispose());
            workers.ForEach(w => w.Dispose());
        }
    }

    [Fact]
    public void WithoutABudget_ACollectWaitsItsOwnCollectWait()
    {
        var shape = new ExchangeOptions(64, 0, 2);
        var path = _directory.File("plugin");
        using var worker = WorkerBlockExchange.Create(path, shape, 1);
        using var instance = new AttachedPluginInstance(shape, 1, TimeSpan.FromMilliseconds(20), bypassOnFailure: false);
        instance.Attach(new PluginDataPlane(path, 1, shape));

        var started = Stopwatch.GetTimestamp();
        instance.ProcessBlock(64, [], new float[128], [], new PluginEvent[shape.EventCapacity], new TransportState(0, 120, false));

        Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(19));
    }

    [Fact]
    public void ABudget_CutsAWaitToWhatIsLeft_AndToNothingOnceItHasPassed()
    {
        try
        {
            CollectBudget.Begin(Stopwatch.GetTimestamp() + Stopwatch.Frequency);
            Assert.Equal(TimeSpan.FromMilliseconds(2), CollectBudget.Bound(TimeSpan.FromMilliseconds(2)));
            Assert.InRange(CollectBudget.Bound(TimeSpan.FromSeconds(10)), TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1));
            CollectBudget.Begin(Stopwatch.GetTimestamp() - 1);
            Assert.Equal(TimeSpan.Zero, CollectBudget.Bound(TimeSpan.FromMilliseconds(2)));
        }
        finally
        {
            CollectBudget.End();
        }

        Assert.Equal(TimeSpan.FromMilliseconds(2), CollectBudget.Bound(TimeSpan.FromMilliseconds(2)));
    }

    // A plugin as Bluestone's own process plays it (PluginInstance's pipeline: not bounded by a callback of its own).
    private sealed class InProcessProcessor(HostBlockExchange exchange, ExchangeOptions shape) : IPluginProcessor
    {
        private readonly PluginBlockPipeline _pipeline = new(shape.MaxFrames, shape.InputChannels, shape.ParameterChangeCapacity, 1, TimeSpan.FromMilliseconds(2), bypassOnFailure: false);

        public event EventHandler<NotificationKind>? Changed
        {
            add
            {
            }

            remove
            {
            }
        }

        public int MaxBlockFrames => shape.MaxFrames;

        public int InputChannels => shape.InputChannels;

        public int OutputChannels => shape.OutputChannels;

        public int SidechainChannels => shape.SidechainChannels;

        public int EventCapacity => shape.EventCapacity;

        public int ReportedLatencyFrames => 0;

        public BlockOutcome ProcessBlock(int frames, ReadOnlySpan<float> input, Span<float> output, ReadOnlySpan<PluginEvent> inputEvents, Span<PluginEvent> outputEvents, in TransportState transport, ReadOnlySpan<float> sidechain = default) =>
            _pipeline.Process(exchange, frames, input, output[..(shape.OutputChannels * frames)], inputEvents, outputEvents, transport, sidechain);

        public bool QueueParameterChange(uint parameterId, double normalizedValue, int sampleOffset) => false;
    }
}
