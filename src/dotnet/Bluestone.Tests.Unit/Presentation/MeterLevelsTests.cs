using System.Diagnostics;
using Bluestone.Audio;
using Bluestone.Presentation;

namespace Bluestone.Tests.Unit.Presentation;

public sealed class MeterLevelsTests
{
    [Fact]
    public void ClipIndicator_UsesStrictThresholdAndClearsAtTheConfiguredBoundary()
    {
        var meter = new MeterLevels { ClipHold = ClipIndicatorHold.OneSecond };
        var start = Stopwatch.GetTimestamp();

        meter.Update(new MeterReading(1f, 0, 0, 0), start);
        Assert.False(meter.Clipped);

        meter.Update(new MeterReading(MathF.BitIncrement(1f), 0, 0, 0) { LastOverTimestamp = start + Stopwatch.Frequency }, start + Stopwatch.Frequency);
        Assert.True(meter.Clipped);

        meter.Update(null, start + (2 * Stopwatch.Frequency) - 1);
        Assert.True(meter.Clipped);

        meter.Update(null, start + (2 * Stopwatch.Frequency));
        Assert.False(meter.Clipped);
    }

    [Fact]
    public void NewOverLevelReading_RestartsTheClipIndicatorHold()
    {
        var meter = new MeterLevels { ClipHold = ClipIndicatorHold.OneSecond };
        var start = Stopwatch.GetTimestamp();

        meter.Update(new MeterReading(1.1f, 0, 0, 0) { LastOverTimestamp = start }, start);
        meter.Update(new MeterReading(0, 1.1f, 0, 0) { LastOverTimestamp = start + Stopwatch.Frequency - 1 }, start + Stopwatch.Frequency - 1);

        meter.Update(null, start + (2 * Stopwatch.Frequency) - 2);
        Assert.True(meter.Clipped);

        meter.Update(null, start + (2 * Stopwatch.Frequency) - 1);
        Assert.False(meter.Clipped);
    }

    [Fact]
    public void UntilCleared_StaysLatchedAndResetClipClearsImmediately()
    {
        var meter = new MeterLevels { ClipHold = ClipIndicatorHold.UntilCleared };
        var start = Stopwatch.GetTimestamp();
        meter.Update(new MeterReading(1.1f, 0, 0, 0) { LastOverTimestamp = start }, start);

        meter.Update(null, start + (10 * Stopwatch.Frequency));
        Assert.True(meter.Clipped);

        meter.ResetClip();
        Assert.False(meter.Clipped);
    }

    [Fact]
    public void DefaultClipIndicatorHold_IsThreeSeconds()
    {
        Assert.Equal(ClipIndicatorHold.ThreeSeconds, new MeterLevels().ClipHold);
    }
}
