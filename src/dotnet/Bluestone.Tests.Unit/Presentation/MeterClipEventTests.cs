using System.Diagnostics;
using Bluestone.Audio;
using Bluestone.Engine.Protocol;
using Bluestone.Presentation;

namespace Bluestone.Tests.Unit.Presentation;

/// <summary>
/// The clip light follows real over events from the audio meters, not their decaying held peak: a single over lights it
/// once, a reset or an expired hold stays dark through the silence after it, and only a new over lights it again.
/// </summary>
public sealed class MeterClipEventTests
{
    private const int Rate = 48_000;
    private const int Frames = 64;
    private static readonly long Second = Stopwatch.Frequency;

    public enum Source
    {
        Junction,
        Mixer,

        /// <summary>A junction meter's reading after a round trip through the engine's status message.</summary>
        EngineJunction,

        /// <summary>A strip meter's reading after a round trip through the engine's status message.</summary>
        EngineMixer,
    }

    [Theory]
    [InlineData(Source.Junction)]
    [InlineData(Source.Mixer)]
    [InlineData(Source.EngineJunction)]
    [InlineData(Source.EngineMixer)]
    public void AnImpulseThenSilence_ResetClip_DoesNotRelight(Source source)
    {
        var meter = new RenderedMeter(source);
        var levels = new MeterLevels { ClipHold = ClipIndicatorHold.UntilCleared };

        var over = meter.Over(2f);
        levels.Update(meter.Read(), over);
        Assert.True(levels.Clipped);

        levels.ResetClip();
        for (var poll = 1; poll <= 10; poll++)
        {
            meter.Render(0f);
            levels.Update(meter.Read(), over + poll);
            Assert.False(levels.Clipped);
        }
    }

    [Theory]
    [InlineData(Source.Junction)]
    [InlineData(Source.Mixer)]
    public void OnlyASampleOverFullScale_IsAnOver_StampedOnTheProcessClock(Source source)
    {
        var meter = new RenderedMeter(source);
        meter.Render(1f);
        meter.Render(-1f);
        Assert.Equal(0, meter.Read().LastOverTimestamp);

        var before = Stopwatch.GetTimestamp();
        meter.Render(-MathF.BitIncrement(1f));
        var first = meter.Read().LastOverTimestamp;
        var after = Stopwatch.GetTimestamp();
        Assert.InRange(first, before, after);
        meter.Render(0f);
        Assert.Equal(first, meter.Read().LastOverTimestamp);
        meter.Render(1.5f);
        Assert.True(meter.Read().LastOverTimestamp > first);
    }

    [Theory]
    [InlineData(Source.Junction, ClipIndicatorHold.OneSecond, 1)]
    [InlineData(Source.Junction, ClipIndicatorHold.TwoSeconds, 2)]
    [InlineData(Source.Junction, ClipIndicatorHold.ThreeSeconds, 3)]
    [InlineData(Source.EngineMixer, ClipIndicatorHold.OneSecond, 1)]
    [InlineData(Source.EngineMixer, ClipIndicatorHold.TwoSeconds, 2)]
    [InlineData(Source.EngineMixer, ClipIndicatorHold.ThreeSeconds, 3)]
    public void AnImpulseThenSilence_ClearsWhenTheHoldFromTheOverEnds_AndStaysClear(Source source, ClipIndicatorHold hold, int seconds)
    {
        var meter = new RenderedMeter(source);
        var levels = new MeterLevels { ClipHold = hold };
        var over = meter.Over(2f);
        var end = over + (seconds * Second);

        // Seen at once, then polled late: the hold is the over's, not the polls'.
        levels.Update(meter.Read(), over);
        meter.Render(0f);
        levels.Update(meter.Read(), end - 1);
        Assert.True(levels.Clipped);
        Assert.True(meter.Read().PeakLeft > 1f, "The held peak is still over full scale; only the over event may light the clip.");

        levels.Update(meter.Read(), end);
        Assert.False(levels.Clipped);
        for (var poll = 1; poll <= 10; poll++)
        {
            meter.Render(0f);
            levels.Update(meter.Read(), end + poll);
            Assert.False(levels.Clipped);
        }
    }

    [Theory]
    [InlineData(Source.Junction, ClipIndicatorHold.OneSecond, 1)]
    [InlineData(Source.Junction, ClipIndicatorHold.TwoSeconds, 2)]
    [InlineData(Source.Junction, ClipIndicatorHold.ThreeSeconds, 3)]
    [InlineData(Source.EngineJunction, ClipIndicatorHold.OneSecond, 1)]
    [InlineData(Source.EngineMixer, ClipIndicatorHold.TwoSeconds, 2)]
    [InlineData(Source.EngineMixer, ClipIndicatorHold.ThreeSeconds, 3)]
    public void AnOverFirstSeenLate_LightsOnlyForWhatRemainsOfItsHold(Source source, ClipIndicatorHold hold, int seconds)
    {
        var end = seconds * Second;

        // Seen just before the hold ends (a late status report, a paused UI): lit, and out at the over's boundary.
        var meter = new RenderedMeter(source);
        var levels = new MeterLevels { ClipHold = hold };
        var over = meter.Over(2f);
        meter.Render(0f);
        levels.Update(meter.Read(), over + end - 1);
        Assert.True(levels.Clipped);
        levels.Update(meter.Read(), over + end);
        Assert.False(levels.Clipped);

        // Seen at or after the boundary: already over, so it never lights, then or later.
        foreach (var late in new[] { end, end + 1, 10 * end })
        {
            meter = new RenderedMeter(source);
            levels = new MeterLevels { ClipHold = hold };
            over = meter.Over(2f);
            meter.Render(0f);
            levels.Update(meter.Read(), over + late);
            Assert.False(levels.Clipped);
            levels.Update(meter.Read(), over + late + 1);
            Assert.False(levels.Clipped);
        }
    }

    [Theory]
    [InlineData(Source.Junction)]
    [InlineData(Source.Mixer)]
    [InlineData(Source.EngineJunction)]
    [InlineData(Source.EngineMixer)]
    public void UntilCleared_StaysLit_HoweverLateItIsSeen_UntilResetClip(Source source)
    {
        var meter = new RenderedMeter(source);
        var levels = new MeterLevels { ClipHold = ClipIndicatorHold.UntilCleared };

        var over = meter.Over(2f);
        for (var block = 0; block < 2000; block++)
        {
            meter.Render(0f);
        }

        Assert.True(meter.Read().PeakLeft < 1f);
        levels.Update(meter.Read(), over + (60 * Second));
        Assert.True(levels.Clipped);
        levels.Update(meter.Read(), over + (600 * Second));
        Assert.True(levels.Clipped);

        levels.ResetClip();
        levels.Update(meter.Read(), over + (601 * Second));
        Assert.False(levels.Clipped);
    }

    [Theory]
    [InlineData(Source.Junction)]
    [InlineData(Source.Mixer)]
    [InlineData(Source.EngineJunction)]
    [InlineData(Source.EngineMixer)]
    public void ANewOver_AfterAResetOrBetweenPolls_LightsAgain_AndASustainedOverKeepsItLit(Source source)
    {
        var meter = new RenderedMeter(source);
        var levels = new MeterLevels { ClipHold = ClipIndicatorHold.OneSecond };

        var first = meter.Over(2f);
        levels.Update(meter.Read(), first);
        levels.ResetClip();

        // An over followed by silence before the next poll is still one the poll shows, held from that over.
        var between = meter.Over(1.5f);
        meter.Render(0f);
        meter.Render(0f);
        levels.Update(meter.Read(), between + 1);
        Assert.True(levels.Clipped);

        // A sustained over: every block stamps a newer over, so the clip relights after each reset and its hold
        // restarts from the latest over.
        var latest = between;
        for (var poll = 1; poll <= 5; poll++)
        {
            var next = meter.Over(1.5f);
            Assert.True(next > latest);
            latest = next;
            levels.Update(meter.Read(), latest);
            Assert.True(levels.Clipped);
            levels.ResetClip();
            Assert.False(levels.Clipped);
            latest = meter.Over(1.5f);
            levels.Update(meter.Read(), latest);
            Assert.True(levels.Clipped);
        }

        meter.Render(0f);
        levels.Update(meter.Read(), latest + Second - 1);
        Assert.True(levels.Clipped);
        levels.Update(meter.Read(), latest + Second);
        Assert.False(levels.Clipped);
    }

    [Theory]
    [InlineData(Source.EngineJunction, ClipIndicatorHold.UntilCleared)]
    [InlineData(Source.EngineMixer, ClipIndicatorHold.UntilCleared)]
    [InlineData(Source.EngineJunction, ClipIndicatorHold.ThreeSeconds)]
    [InlineData(Source.EngineMixer, ClipIndicatorHold.OneSecond)]
    public void AnOverBeforeAClear_ReportedAfterIt_StaysDark_AndALaterOverLights(Source source, ClipIndicatorHold hold)
    {
        var meter = new RenderedMeter(source);
        var levels = new MeterLevels { ClipHold = hold };
        var a = meter.Over(2f);
        levels.Update(meter.Read(), a);
        Assert.True(levels.Clipped);

        // B happens while A is lit, but its status has not arrived when the lamp is clicked.
        var b = meter.Over(2f);
        Assert.True(b > a);
        levels.ResetClip();
        Assert.False(levels.Clipped);
        var delivered = Stopwatch.GetTimestamp();
        levels.Update(meter.Read(), delivered);
        Assert.Equal(b, meter.Read().LastOverTimestamp);
        Assert.False(levels.Clipped);

        var c = meter.Over(2f);
        levels.Update(meter.Read(), c);
        Assert.True(levels.Clipped);
    }

    [Theory]
    [InlineData(Source.EngineJunction)]
    [InlineData(Source.EngineMixer)]
    public void AClearWhileUnlit_StillClearsAnOverNotYetReported_WithoutAnUpdate(Source source)
    {
        var meter = new RenderedMeter(source);
        var levels = new MeterLevels { ClipHold = ClipIndicatorHold.UntilCleared };
        var updates = 0;
        levels.Updated += (_, _) => updates++;
        meter.Render(0f);
        levels.Update(meter.Read(), Stopwatch.GetTimestamp());
        Assert.False(levels.Clipped);
        updates = 0;

        // Clear All runs while this meter is dark; the over it already measured is reported only afterwards.
        meter.Over(2f);
        levels.ResetClip();
        Assert.Equal(0, updates);
        levels.Update(meter.Read(), Stopwatch.GetTimestamp());
        Assert.False(levels.Clipped);

        var c = meter.Over(2f);
        levels.Update(meter.Read(), c);
        Assert.True(levels.Clipped);
    }

    [Fact]
    public void TwoViews_ClearIndependently_AndNeitherRelightsFromTheSameOver()
    {
        var meter = new RenderedMeter(Source.EngineJunction);
        var first = new MeterLevels { ClipHold = ClipIndicatorHold.UntilCleared };
        var second = new MeterLevels { ClipHold = ClipIndicatorHold.UntilCleared };

        var over = meter.Over(2f);
        first.Update(meter.Read(), over);
        second.Update(meter.Read(), over);
        first.ResetClip();
        meter.Render(0f);
        first.Update(meter.Read(), over + 1);
        second.Update(meter.Read(), over + 1);

        Assert.False(first.Clipped);
        Assert.True(second.Clipped);
        second.ResetClip();
        second.Update(meter.Read(), over + 2);
        Assert.False(second.Clipped);
    }

    [Fact]
    public void AWatchRestart_ForgetsTheOldOver_AndANewMeterAfterARebuildLightsOnlyOnItsOwnOver()
    {
        var meter = new RenderedMeter(Source.EngineJunction);
        var levels = new MeterLevels { ClipHold = ClipIndicatorHold.UntilCleared };
        var over = meter.Over(2f);
        levels.Update(meter.Read(), over);
        levels.ResetClip();

        // Unwatched while no view shows it, then watched again: the meter starts from silence, over included.
        meter.Junction.IsWatched = false;
        meter.Junction.IsWatched = true;
        meter.Render(0f);
        Assert.Equal(0, meter.Read().LastOverTimestamp);
        levels.Update(meter.Read(), over + 1);
        Assert.False(levels.Clipped);

        // A graph rebuild gives the junction a fresh meter; its first over is later, on the same clock, than any before.
        var rebuilt = new RenderedMeter(Source.EngineJunction);
        rebuilt.Render(0f);
        levels.Update(rebuilt.Read(), over + 2);
        Assert.False(levels.Clipped);
        var fresh = rebuilt.Over(2f);
        Assert.True(fresh > over);
        levels.Update(rebuilt.Read(), fresh);
        Assert.True(levels.Clipped);
    }

    [Fact]
    public void AfterTheJunctionMoves_AnOverFromBeforeIsNotShown_ButTheNextOneIs()
    {
        var old = new RenderedMeter(Source.Junction);
        var moved = new RenderedMeter(Source.Junction);
        var signal = new JunctionSignal { CanCarryAudio = true };
        signal.Levels.ClipHold = ClipIndicatorHold.UntilCleared;
        old.Render(0f);
        signal.Update(false, old.Read(), Stopwatch.GetTimestamp());

        // The junction now shows another point, whose meter clipped before this view watched it.
        var before = moved.Over(2f);
        signal.Key = Guid.NewGuid();
        signal.Update(false, moved.Read(), before + 1);
        Assert.False(signal.Levels.Clipped);

        var after = moved.Over(2f);
        signal.Update(false, moved.Read(), after);
        Assert.True(signal.Levels.Clipped);
    }

    private sealed class RenderedMeter(Source source)
    {
        private readonly AudioMeter _junction = new();
        private readonly MixerMeter _mixer = new();
        private readonly float[] _left = new float[Frames];
        private readonly float[] _right = new float[Frames];

        public AudioMeter Junction => _junction;

        /// <summary>Renders a block whose first sample is <paramref name="peak"/>, an over, and returns when it was.</summary>
        public long Over(float peak)
        {
            Render(peak);
            var at = (source is Source.Junction or Source.EngineJunction ? _junction.Read() : _mixer.Read()).LastOverTimestamp;
            Assert.True(at > 0);
            return at;
        }

        public void Render(float first)
        {
            Array.Clear(_left);
            Array.Clear(_right);
            _left[0] = _right[0] = first;
            var block = new StereoBuffer(_left, _right);
            if (source is Source.Junction or Source.EngineJunction)
            {
                _junction.Update(block, Rate);
            }
            else
            {
                _mixer.Update(block, new AudioRenderContext(Frames, Rate, true, 0, false));
            }
        }

        public MeterReading Read() => source switch
        {
            Source.Junction => _junction.Read(),
            Source.Mixer => _mixer.Read(),
            Source.EngineJunction => ThroughEngine(Spec(_junction.Read()), junction: true),
            _ => ThroughEngine(Spec(_mixer.Read()), junction: false),
        };

        private static MeterSpec Spec(MeterReading reading) =>
            new(reading.PeakLeft, reading.PeakRight, reading.RmsLeft, reading.RmsRight) { LastOverTimestamp = reading.LastOverTimestamp };

        private static MeterReading ThroughEngine(MeterSpec spec, bool junction)
        {
            var key = Guid.NewGuid();
            var status = junction
                ? new AudioStatus(default, [], default) { Junctions = [new StripMeter(key, spec)] }
                : new AudioStatus(spec, [new StripMeter(key, spec)], default);
            var body = new byte[EngineLimits.MaxFrameBytes];
            var decoded = (AudioStatus)EngineChannel.Decode(body.AsSpan(0, EngineChannel.Encode(status, body)));
            var read = junction ? decoded.Junctions[0].Levels : decoded.Strips[0].Levels;
            Assert.Equal(spec.LastOverTimestamp, read.LastOverTimestamp);
            return new MeterReading(read.PeakLeft, read.PeakRight, read.RmsLeft, read.RmsRight) { LastOverTimestamp = read.LastOverTimestamp };
        }
    }
}
