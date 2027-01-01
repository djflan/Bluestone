using Bluestone.Engine;

namespace Bluestone.Tests.Integration.Engine;

public sealed class LiveModelCaptureTests
{
    [Fact]
    public void Capture_IsBoundedAndCountsEveryOverflowedNote()
    {
        var capture = new LiveModelCapture();

        Assert.True(capture.Begin(1));
        for (var i = 0; i < LiveModelCapture.Capacity + 17; i++)
        {
            capture.Record(i, i + 100);
        }

        Assert.True(capture.TryEnd(1, out var samples, out var overflow));

        Assert.Equal(LiveModelCapture.Capacity, samples.Length);
        Assert.Equal(17, overflow);
        Assert.Equal(Enumerable.Range(0, LiveModelCapture.Capacity)
            .Select(i => ((long)i, (long)i + 100)), samples.Select(s => (s.InputTimestamp, s.ModeledHeardTimestamp)));
    }

    [Fact]
    public void Capture_RejectsOverlapAndRecoversAfterAnEndedWindow()
    {
        var capture = new LiveModelCapture();

        Assert.True(capture.Begin(1));
        Assert.False(capture.Begin(2));
        capture.Record(10, 20);
        Assert.False(capture.TryEnd(2, out _, out _));
        Assert.True(capture.TryEnd(1, out var first, out var firstOverflow));
        Assert.Single(first);
        Assert.Equal(0, firstOverflow);
        Assert.False(capture.TryEnd(1, out _, out _));
        capture.Record(30, 40);

        Assert.True(capture.Begin(3));
        capture.Record(50, 60);
        Assert.True(capture.TryEnd(3, out var second, out var secondOverflow));
        Assert.Equal(new Bluestone.Engine.Protocol.LiveModelSample(50, 60), Assert.Single(second));
        Assert.Equal(0, secondOverflow);
    }

    [Fact]
    public async Task Capture_StopsConcurrentlyWithTheSingleAudioThreadWriterWithoutTornPairs()
    {
        var capture = new LiveModelCapture();
        Assert.True(capture.Begin(1));
        using var started = new ManualResetEventSlim();
        var cancellationToken = TestContext.Current.CancellationToken;
        var writer = Task.Run(() =>
        {
            started.Set();
            for (var i = 0; i < 100_000; i++)
            {
                capture.Record(i, i + 123);
            }
        }, cancellationToken);
        Assert.True(started.Wait(TimeSpan.FromSeconds(2), cancellationToken));

        Assert.True(capture.TryEnd(1, out var samples, out var overflow));
        await writer.WaitAsync(cancellationToken);

        Assert.InRange(samples.Length, 0, LiveModelCapture.Capacity);
        Assert.All(samples, sample => Assert.Equal(sample.InputTimestamp + 123, sample.ModeledHeardTimestamp));
        Assert.InRange(overflow, 0, 100_000);
    }
}
