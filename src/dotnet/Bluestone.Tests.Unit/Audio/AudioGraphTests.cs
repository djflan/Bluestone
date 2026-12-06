using System.Collections.Immutable;
using System.Diagnostics;
using Bluestone.Audio;

namespace Bluestone.Tests.Unit.Audio;

public sealed class AudioGraphTests
{
    private const int Rate = 48_000;
    private const int Block = 64;

    [Fact]
    public void ToneToMaster_RendersExactSineSamples_OnBothChannels()
    {
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        var builder = new AudioGraphBuilder();
        builder.ConnectToMaster(builder.AddNode(new ToneNode(1000, 0.5)));
        engine.Publish(builder.Build(Block, new MixerStripState()));

        // 300 frames in callbacks of 100: blocks of 64 inside each callback, so the phase must carry across both.
        var output = new OfflineAudioDriver(engine).Render(300, 100);

        for (var n = 0; n < 300; n++)
        {
            var expected = 0.5 * Math.Sin(2 * Math.PI * 1000 * n / Rate);
            Assert.Equal(expected, output[2 * n], 5);
            Assert.Equal(expected, output[(2 * n) + 1], 5);
        }
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(1, 0, 1)]
    [InlineData(-1, 1, 0)]
    [InlineData(0.5, 0.70710678, 1)]
    [InlineData(-0.5, 1, 0.70710678)]
    public void PanLaw_IsABalanceWithASineTaper(double pan, double left, double right)
    {
        var (l, r) = PanLaw.Gains(pan);

        Assert.Equal(left, l, 6);
        Assert.Equal(right, r, 6);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AutomationHandoff_RampsFromTheLastAppliedStereoGainsDuringPlayback(bool master, bool muted)
    {
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        var state = new MixerStripState();
        engine.Publish(StripGraph(state, new MixerStripSettings(), master));
        engine.Transport.Play(0);
        var driver = new OfflineAudioDriver(engine);
        driver.Render(Block, Block);

        engine.Publish(StripGraph(
            state,
            new MixerStripSettings(Muted: muted),
            master,
            [new DescribedAutomationPoint(0, -40, false)],
            [new DescribedAutomationPoint(0, 0.5, false)]));
        driver.Render(Block * 3, Block);

        engine.Publish(StripGraph(state, new MixerStripSettings(GainDecibels: -40, Pan: 0.5), master));
        var output = driver.Render(Block, Block);
        for (var i = 0; i < Block; i++)
        {
            var tone = 0.5 * Math.Sin(2 * Math.PI * 1000 * i / Rate);
            var gain = muted ? 0.01 * (i + 1) / Block : 0.01;
            Assert.Equal(tone * gain * Math.Cos(Math.PI / 4), output[2 * i], 6);
            Assert.Equal(tone * gain, output[(2 * i) + 1], 6);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomationBeforeFirstPoint_HoldsItsValueForTrackAndMaster(bool master)
    {
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        engine.Publish(StripGraph(
            new MixerStripState(),
            new MixerStripSettings(),
            master,
            [new DescribedAutomationPoint(Block * 4, -6.0206, false)],
            [new DescribedAutomationPoint(Block * 4, 0.5, false)]));
        engine.Transport.Play(0);

        var output = new OfflineAudioDriver(engine).Render(Block, Block);
        for (var i = 0; i < Block; i++)
        {
            var tone = 0.25 * Math.Sin(2 * Math.PI * 1000 * i / Rate);
            Assert.Equal(tone * Math.Cos(Math.PI / 4), output[2 * i], 6);
            Assert.Equal(tone, output[(2 * i) + 1], 6);
        }
    }

    [Fact]
    public void AutomationLookup_PreservesInterpolationAcrossSeekAndInBlockWrap()
    {
        var state = new MixerStripState();
        DescribedAutomationPoint[] gain = [new(0, -40, true), new(100, -20, false), new(200, -6, false)];
        DescribedAutomationPoint[] pan = [new(0, -1, true), new(100, 1, false), new(200, 0, false)];
        var left = new float[4];
        var right = new float[4];

        void Render(AudioRenderContext context)
        {
            left.AsSpan().Fill(1);
            right.AsSpan().Fill(1);
            state.ApplyAutomated(new StereoBuffer(left, right), context, 0, 0, true, gain, pan);
        }

        Render(new AudioRenderContext(4, Rate, true, 150, false));
        Assert.All(left, sample => Assert.Equal(0f, sample));
        Assert.All(right, sample => Assert.Equal(0.1f, sample, 6));

        Render(new AudioRenderContext(4, Rate, true, 50, true));
        Assert.Equal(PanLaw.DecibelsToGain(-30), left[0], 6);
        Assert.Equal(left[0], right[0]);

        Render(new AudioRenderContext(4, Rate, true, 99, false, WrapOffset: 2, WrapFrame: 0));
        (double Gain, double Pan)[] expected = [(-20.2, 0.98), (-20, 1), (-40, -1), (-39.8, -0.98)];
        for (var i = 0; i < expected.Length; i++)
        {
            var level = PanLaw.DecibelsToGain(expected[i].Gain);
            var balance = PanLaw.Gains(expected[i].Pan);
            Assert.Equal(level * balance.Left, left[i], 6);
            Assert.Equal(level * balance.Right, right[i], 6);
        }
    }

    [Fact]
    public void PartialAutomation_RampsTheManualParameterInsteadOfJumping()
    {
        var left = new float[4];
        var right = new float[4];
        var context = new AudioRenderContext(4, Rate, true, 0, false);
        DescribedAutomationPoint[] none = [];
        DescribedAutomationPoint[] centrePan = [new(0, 0, false)];
        DescribedAutomationPoint[] unityGain = [new(0, 0, false)];

        void Render(MixerStripState state, double gainDecibels, double pan, DescribedAutomationPoint[] gain, DescribedAutomationPoint[] panLane)
        {
            left.AsSpan().Fill(1);
            right.AsSpan().Fill(1);
            state.ApplyAutomated(new StereoBuffer(left, right), context, gainDecibels, pan, true, gain, panLane);
        }

        // Pan automated, manual fader moves from 0 dB to -20 dB: the gain ramps across the block.
        var faderState = new MixerStripState();
        Render(faderState, 0, 0, none, centrePan);
        Render(faderState, -20, 0, none, centrePan);
        var target = PanLaw.DecibelsToGain(-20);
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(1 + ((target - 1) * (i + 1) / 4.0), left[i], 5);
            Assert.Equal(left[i], right[i]);
        }

        // Gain automated, manual pan moves from centre to hard right: the pan ramps across the block.
        var panState = new MixerStripState();
        Render(panState, 0, 0, unityGain, none);
        Render(panState, 0, 1, unityGain, none);
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(PanLaw.Gains((i + 1) / 4.0).Left, left[i], 5);
            Assert.Equal(1f, right[i], 5);
        }
    }

    [Fact]
    public void AutomationLookup_SkipsDenseElapsedPointsWithoutRenderAllocations()
    {
        var state = new MixerStripState();
        var context = new AudioRenderContext(1, Rate, true, 100_001, false);
        var left = new float[1];
        var right = new float[1];
        DescribedAutomationPoint[] sparseGain = [new(0, -40, false)];
        DescribedAutomationPoint[] sparsePan = [new(0, 0.5, false)];
        var denseGain = new DescribedAutomationPoint[100_000];
        var densePan = new DescribedAutomationPoint[100_000];
        for (var i = 0; i < denseGain.Length; i++)
        {
            denseGain[i] = new DescribedAutomationPoint(i, -40, false);
            densePan[i] = new DescribedAutomationPoint(i, 0.5, false);
        }

        void Render(DescribedAutomationPoint[] gain, DescribedAutomationPoint[] pan)
        {
            left[0] = 1;
            right[0] = 1;
            state.ApplyAutomated(new StereoBuffer(left, right), context, 0, 0, true, gain, pan);
        }

        Action sparse = () => Render(sparseGain, sparsePan);
        Action dense = () => Render(denseGain, densePan);
        Assert.Equal(0, Allocations.InSteadyState(dense, 200));
        var sparseTime = BestTime(sparse);
        var denseTime = BestTime(dense);
        var limit = 32 * Math.Max(sparseTime, Stopwatch.Frequency / 1000);
        Assert.True(denseTime < limit, $"Dense elapsed automation took {denseTime} ticks; sparse took {sparseTime}, limit {limit}.");
        Assert.Equal(0.01 * Math.Cos(Math.PI / 4), left[0], 6);
        Assert.Equal(0.01, right[0], 6);

        static long BestTime(Action render)
        {
            var best = long.MaxValue;
            for (var round = 0; round < 5; round++)
            {
                var started = Stopwatch.GetTimestamp();
                for (var block = 0; block < 2048; block++)
                {
                    render();
                }

                best = Math.Min(best, Stopwatch.GetTimestamp() - started);
            }

            return best;
        }
    }

    [Fact]
    public void Strip_AppliesGainAndPan_AndMetersAfterTheFader()
    {
        var (output, strip) = RenderThroughStrip(new MixerStripSettings(GainDecibels: -6.0206, Pan: 0.5), frames: 4800);

        // -6.02 dB halves the 0.5 tone; pan 0.5 leaves the right side at unity and the left at cos(π/4).
        var peakLeft = output.Where((_, i) => i % 2 == 0).Max(Math.Abs);
        var peakRight = output.Where((_, i) => i % 2 == 1).Max(Math.Abs);
        Assert.Equal(0.25 * Math.Cos(Math.PI / 4), peakLeft, 3);
        Assert.Equal(0.25, peakRight, 3);
        var reading = strip.Meter.Read();
        Assert.Equal(0.25, reading.PeakRight, 3);
        Assert.Equal(0.25 * Math.Cos(Math.PI / 4), reading.PeakLeft, 3);
    }

    [Fact]
    public void Meter_RmsOfASteadySine_SettlesAtPeakOverRootTwo()
    {
        var (_, strip) = RenderThroughStrip(new MixerStripSettings(), frames: Rate * 3);

        var reading = strip.Meter.Read();
        Assert.Equal(0.5 / Math.Sqrt(2), reading.RmsLeft, 3);
        Assert.Equal(0.5 / Math.Sqrt(2), reading.RmsRight, 3);
    }

    [Fact]
    public void Meter_PeakFallsTwentyDecibelsPerSecond_AfterTheSoundStops()
    {
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        var strip = new MixerStripState();
        engine.Publish(StripGraph(strip, new MixerStripSettings()));
        var driver = new OfflineAudioDriver(engine);
        driver.Render(Rate / 10, Block);
        engine.Publish(StripGraph(strip, new MixerStripSettings(Muted: true)));

        // The first block ramps the mute in; after one second of silence the held peak has fallen 20 dB.
        driver.Render(Block, Block);
        var start = strip.Meter.Read();
        driver.Render(Rate, Block);

        var end = strip.Meter.Read();
        Assert.Equal(-20, MeterReading.ToDecibels(end.PeakLeft) - MeterReading.ToDecibels(start.PeakLeft), 1);
        // The mean square decays by e^(-t / 0.3 s), so the RMS falls by e^(-1 / 0.6) in a second.
        Assert.Equal(Math.Exp(-1 / 0.6), end.RmsLeft / start.RmsLeft, 2);
    }

    [Fact]
    public void Mute_SilencesTheStripExactly_AfterAOneBlockRamp()
    {
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        var strip = new MixerStripState();
        engine.Publish(StripGraph(strip, new MixerStripSettings()));
        var driver = new OfflineAudioDriver(engine);
        driver.Render(Block, Block);

        engine.Publish(StripGraph(strip, new MixerStripSettings(Muted: true)));
        var ramp = driver.Render(Block, Block);
        var after = driver.Render(Block * 4, Block);

        Assert.Contains(ramp, s => s != 0);
        Assert.All(after, s => Assert.Equal(0f, s));
    }

    [Fact]
    public void Solo_SilencesOtherStrips_ButKeepsTheBusTheSoloedStripFeeds()
    {
        var builder = new AudioGraphBuilder();
        var soloed = builder.AddStrip(new MixerStripState(), new MixerStripSettings(Soloed: true));
        var other = builder.AddStrip(new MixerStripState(), new MixerStripSettings());
        var bus = builder.AddStrip(new MixerStripState(), new MixerStripSettings());
        builder.RouteStrip(soloed, bus);
        builder.ConnectToStrip(builder.AddNode(new ToneNode(1000, 0.25)), soloed);
        builder.ConnectToStrip(builder.AddNode(new ToneNode(3000, 0.25)), other);
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        engine.Publish(builder.Build(Block, new MixerStripState()));

        var output = new OfflineAudioDriver(engine).Render(480, Block);

        // Only the 1 kHz tone (through the bus) is heard.
        for (var n = 0; n < 480; n++)
        {
            Assert.Equal(0.25 * Math.Sin(2 * Math.PI * 1000 * n / Rate), output[2 * n], 5);
        }
    }

    [Fact]
    public void Solo_OfABus_KeepsTheStripsThatFeedIt()
    {
        var builder = new AudioGraphBuilder();
        var source = builder.AddStrip(new MixerStripState(), new MixerStripSettings());
        var bus = builder.AddStrip(new MixerStripState(), new MixerStripSettings(Soloed: true));
        var other = builder.AddStrip(new MixerStripState(), new MixerStripSettings());
        builder.RouteStrip(source, bus);
        builder.ConnectToStrip(builder.AddNode(new ToneNode(1000, 0.25)), source);
        builder.ConnectToStrip(builder.AddNode(new ToneNode(3000, 0.25)), other);
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        engine.Publish(builder.Build(Block, new MixerStripState()));

        var output = new OfflineAudioDriver(engine).Render(Block, Block);

        Assert.Equal(0.25 * Math.Sin(2 * Math.PI * 1000 * 10 / Rate), output[20], 5);
    }

    [Fact]
    public void MuteOfASoloedStrip_StillSilencesIt()
    {
        var (output, _) = RenderThroughStrip(new MixerStripSettings(Muted: true, Soloed: true), frames: Block);

        Assert.All(output, s => Assert.Equal(0f, s));
    }

    [Fact]
    public void MasterGain_ScalesTheOutput()
    {
        var builder = new AudioGraphBuilder();
        builder.ConnectToMaster(builder.AddNode(new ToneNode(1000, 0.5)));
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        engine.Publish(builder.Build(Block, new MixerStripState(), masterGainDecibels: -120));

        Assert.All(new OfflineAudioDriver(engine).Render(Block, Block), s => Assert.Equal(0f, s));
    }

    [Fact]
    public void Builder_RefusesStripsRoutedInALoop()
    {
        var builder = new AudioGraphBuilder();
        var a = builder.AddStrip(new MixerStripState(), new MixerStripSettings());
        var b = builder.AddStrip(new MixerStripState(), new MixerStripSettings());
        builder.RouteStrip(a, b);
        builder.RouteStrip(b, a);

        Assert.Throws<InvalidOperationException>(() => builder.Build(Block, new MixerStripState()));
    }

    [Fact]
    public void Builder_RefusesNodesConnectedInALoop()
    {
        var builder = new AudioGraphBuilder();
        var a = builder.AddNode(new ToneNode());
        var b = builder.AddNode(new ToneNode());
        builder.Connect(a, b);
        builder.Connect(b, a);

        Assert.Throws<InvalidOperationException>(() => builder.Build(Block, new MixerStripState()));
    }

    [Fact]
    public void Engine_RefusesAGraphBuiltForAnotherBlockSize()
    {
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);

        Assert.Throws<ArgumentException>(() => engine.Publish(AudioGraph.Silent(128)));
    }

    [Fact]
    public void MonoDevice_GetsTheAverageOfLeftAndRight_ExtraChannelsGetSilence()
    {
        var builder = new AudioGraphBuilder();
        var strip = builder.AddStrip(new MixerStripState(), new MixerStripSettings(Pan: 1));
        builder.ConnectToStrip(builder.AddNode(new ToneNode(1000, 0.5)), strip);
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        engine.Publish(builder.Build(Block, new MixerStripState()));

        var mono = new OfflineAudioDriver(engine, channels: 1).Render(Block, Block);
        Assert.Equal(0.25 * Math.Sin(2 * Math.PI * 1000 * 10 / Rate), mono[10], 5);

        var quad = new OfflineAudioDriver(engine, channels: 4).Render(Block, Block);
        Assert.Equal(0f, quad[(10 * 4) + 0]);
        Assert.NotEqual(0f, quad[(10 * 4) + 1]);
        Assert.Equal(0f, quad[(10 * 4) + 2]);
        Assert.Equal(0f, quad[(10 * 4) + 3]);
    }

    [Fact]
    public void Render_ThroughStripsAndTone_AllocatesNothing()
    {
        var builder = new AudioGraphBuilder();
        var bus = builder.AddStrip(new MixerStripState(), new MixerStripSettings(GainDecibels: -3));
        for (var i = 0; i < 8; i++)
        {
            var strip = builder.AddStrip(new MixerStripState(), new MixerStripSettings(GainDecibels: -6, Pan: (i - 4) / 4.0));
            builder.RouteStrip(strip, bus);
            builder.ConnectToStrip(builder.AddNode(new ToneNode(200 * (i + 1), 0.1)), strip);
        }

        using var engine = new AudioEngine(Rate, 128, streamFromDisk: false);
        engine.Publish(builder.Build(128, new MixerStripState()));
        engine.TestTone = new ToneNode();
        engine.Transport.SetLoop(1000, 5000);
        engine.Transport.Play(0);
        var driver = new OfflineAudioDriver(engine, serviceStreams: false);
        var buffer = new float[512 * 2];
        for (var i = 0; i < 50; i++)
        {
            driver.Render(buffer, 512);
        }

        Assert.Equal(0, Allocations.InSteadyState(() => driver.Render(buffer, 512), 200));
    }

    [Fact]
    public void AMeterPoint_MeasuresTheSumOfItsNodes_OnlyWhileWatched_AndChangesNothingHeard()
    {
        // Two layered sources, as at the junction after a second instrument; the master hears only the first.
        var builder = new AudioGraphBuilder();
        var first = builder.AddNode(new ToneNode(1000, 0.25));
        var second = builder.AddNode(new ToneNode(1000, 0.5));
        builder.ConnectToMaster(first);
        var junction = new AudioMeter();
        var idle = new AudioMeter { IsWatched = false };
        builder.AddMeterPoint(junction, [first, second]);
        builder.AddMeterPoint(idle, [first]);
        builder.AddMeterPoint(new AudioMeter(), []);
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        engine.Publish(builder.Build(Block, new MixerStripState()));

        var output = new OfflineAudioDriver(engine).Render(Rate / 100, Block);

        Assert.Equal(0.75f, junction.Read().PeakLeft, 2);
        Assert.Equal(0.75f, junction.Read().PeakRight, 2);
        Assert.Equal(new MeterReading(0, 0, 0, 0), idle.Read());
        Assert.Equal(0.25, output.Max(), 2);
    }

    [Fact]
    public void AMeterPointWatchedAgain_StartsFromSilence_NotFromWhatItHeldBefore()
    {
        var junction = new AudioMeter();
        var loud = new AudioGraphBuilder();
        loud.AddMeterPoint(junction, [loud.AddNode(new ToneNode(1000, 0.5))]);
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        engine.Publish(loud.Build(Block, new MixerStripState()));
        new OfflineAudioDriver(engine).Render(Rate / 100, Block);
        Assert.Equal(0.5f, junction.Read().PeakLeft, 2);

        // Unwatched while the junction falls silent, then watched again: the old peak and average are gone.
        junction.IsWatched = false;
        var silent = new AudioGraphBuilder();
        silent.AddNode(new ToneNode(1000, 0.5));
        silent.AddMeterPoint(junction, []);
        engine.Publish(silent.Build(Block, new MixerStripState()));
        new OfflineAudioDriver(engine).Render(Rate, Block);
        junction.IsWatched = true;
        new OfflineAudioDriver(engine).Render(Block, Block);

        Assert.Equal(0f, junction.Read().PeakLeft);
        Assert.Equal(0f, junction.Read().RmsLeft);
    }

    [Fact]
    public void Builder_RefusesAMeterPointOnAMissingNode()
    {
        var builder = new AudioGraphBuilder();
        builder.AddNode(new ToneNode());

        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddMeterPoint(new AudioMeter(), [1]));
    }

    [Fact]
    public void Render_WithWatchedMeterPoints_AllocatesNothing()
    {
        var builder = new AudioGraphBuilder();
        var nodes = Enumerable.Range(0, 8).Select(i => builder.AddNode(new ToneNode(200 * (i + 1), 0.1))).ToList();
        nodes.ForEach(builder.ConnectToMaster);
        for (var i = 0; i < nodes.Count; i++)
        {
            builder.AddMeterPoint(new AudioMeter(), nodes.Take(i + 1));
        }

        using var engine = new AudioEngine(Rate, 128, streamFromDisk: false);
        engine.Publish(builder.Build(128, new MixerStripState()));
        engine.Transport.Play(0);
        var driver = new OfflineAudioDriver(engine, serviceStreams: false);
        var buffer = new float[512 * 2];
        for (var i = 0; i < 50; i++)
        {
            driver.Render(buffer, 512);
        }

        Assert.Equal(0, Allocations.InSteadyState(() => driver.Render(buffer, 512), 200));
    }

    private static AudioGraph StripGraph(
        MixerStripState state,
        MixerStripSettings settings,
        bool master = false,
        ImmutableArray<DescribedAutomationPoint> gainAutomation = default,
        ImmutableArray<DescribedAutomationPoint> panAutomation = default)
    {
        var builder = new AudioGraphBuilder();
        if (master)
        {
            builder.ConnectToMaster(builder.AddNode(new ToneNode(1000, 0.5)));
            return builder.Build(
                Block,
                state,
                masterGainDecibels: settings.GainDecibels,
                masterPan: settings.Pan,
                masterMuted: settings.Muted,
                masterGainAutomation: gainAutomation,
                masterPanAutomation: panAutomation);
        }

        var strip = builder.AddStrip(state, settings, gainAutomation, panAutomation);
        builder.ConnectToStrip(builder.AddNode(new ToneNode(1000, 0.5)), strip);
        return builder.Build(Block, new MixerStripState());
    }

    private static (float[] Output, MixerStripState Strip) RenderThroughStrip(MixerStripSettings settings, int frames)
    {
        var strip = new MixerStripState();
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        engine.Publish(StripGraph(strip, settings));
        return (new OfflineAudioDriver(engine).Render(frames, Block), strip);
    }
}
