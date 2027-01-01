using Bluestone.Engine;

namespace Bluestone.Tests.Integration.Engine;

public sealed class LiveMeterTests
{
    [Fact]
    public void Read_CalculatesNearestRankP999ForAnyNonemptyWindow()
    {
        var meter = new LiveMeter();
        for (var ticks = 1; ticks < 1000; ticks++)
        {
            meter.Record(TimeSpan.FromTicks(ticks));
        }

        var insufficient = meter.Read(0);
        Assert.Equal(999, insufficient.P999Samples);
        Assert.Equal(999, insufficient.P999);

        meter.Record(TimeSpan.FromTicks(1000));
        var measured = meter.Read(0);
        Assert.Equal(1000, measured.P999Samples);
        Assert.Equal(999, measured.P999);
        Assert.Equal(1000, measured.Max);
    }

    [Fact]
    public void ResetPercentileWindow_ExcludesWarmupAndRetainsCumulativeStatistics()
    {
        var meter = new LiveMeter();
        meter.Record(TimeSpan.FromTicks(100));
        meter.ResetPercentileWindow();

        var empty = meter.Read(0);
        Assert.Equal(0, empty.P999Samples);
        Assert.Equal(0, empty.P999);
        Assert.Equal(1, empty.Notes);

        meter.Record(TimeSpan.FromTicks(20));
        var measured = meter.Read(0);
        Assert.Equal(1, measured.P999Samples);
        Assert.Equal(20, measured.P999);
        Assert.Equal(2, measured.Notes);
    }

    [Fact]
    public void Record_DoesNotAllocateAfterWarmup()
    {
        var meter = new LiveMeter();
        meter.Record(TimeSpan.FromTicks(1));
        var allocated = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < 1000; i++)
        {
            meter.Record(TimeSpan.FromTicks(i));
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocated);
    }

    [Fact]
    public void Read_UsesOnlyTheBoundedMostRecentSampleWindow()
    {
        var meter = new LiveMeter();
        for (var ticks = 1; ticks <= LiveMeter.PercentileCapacity + 1000; ticks++)
        {
            meter.Record(TimeSpan.FromTicks(ticks));
        }

        var measured = meter.Read(0);

        Assert.Equal(LiveMeter.PercentileCapacity, measured.P999Samples);
        Assert.Equal(LiveMeter.PercentileCapacity + 992, measured.P999);
    }
}
