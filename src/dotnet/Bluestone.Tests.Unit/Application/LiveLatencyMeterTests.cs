using Bluestone.Application.Live;

namespace Bluestone.Tests.Unit.Application;

public sealed class LiveLatencyMeterTests
{
    [Fact]
    public void LiveLatency_ExistingFourArgumentConstructorAndDeconstructionRemainAvailable()
    {
        var latency = new LiveLatency(3, TimeSpan.FromTicks(2), TimeSpan.FromTicks(1), TimeSpan.FromTicks(3));

        var (count, average, min, max) = latency;

        Assert.Equal((3, TimeSpan.FromTicks(2), TimeSpan.FromTicks(1), TimeSpan.FromTicks(3)), (count, average, min, max));
        Assert.Equal(new LiveLatency(3, TimeSpan.FromTicks(2), TimeSpan.FromTicks(1), TimeSpan.FromTicks(3)), latency);
    }

    [Fact]
    public void Read_CalculatesP999FromRecentSamples_AndResetClearsItsWindow()
    {
        var meter = new LiveLatencyMeter();
        for (var ticks = 1; ticks <= 3; ticks++)
        {
            meter.Record(TimeSpan.FromTicks(ticks));
        }

        Assert.Equal((TimeSpan.FromTicks(3), 3), (meter.ReadMeasurement().P999, meter.ReadMeasurement().P999Samples));

        meter.Record(TimeSpan.FromTicks(1000));
        var measured = meter.Read();
        var percentile = meter.ReadMeasurement();
        Assert.Equal((TimeSpan.FromTicks(1000), 4), (percentile.P999, percentile.P999Samples));

        meter.Reset();

        var empty = meter.ReadMeasurement();
        Assert.Null(empty.P999);
        Assert.Equal(0, empty.P999Samples);

        for (var ticks = 1; ticks <= 2; ticks++)
        {
            meter.Record(TimeSpan.FromTicks(ticks));
        }

        Assert.Equal(TimeSpan.FromTicks(2), meter.ReadMeasurement().P999);
    }

    [Fact]
    public void Record_DoesNotAllocateAfterWarmup()
    {
        var meter = new LiveLatencyMeter();
        meter.Record(TimeSpan.FromTicks(1));
        var allocated = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < 1000; i++)
        {
            meter.Record(TimeSpan.FromTicks(i));
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocated);
    }
}
