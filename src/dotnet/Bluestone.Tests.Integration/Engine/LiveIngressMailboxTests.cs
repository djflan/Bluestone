using Bluestone.Engine;

namespace Bluestone.Tests.Integration.Engine;

public sealed class LiveIngressMailboxTests
{
    [Fact]
    public void Write_PreservesSourceTimestampAndSequence_AndReservesSpaceForReleases()
    {
        var source = Guid.NewGuid();
        var mailbox = new LiveIngressMailbox(source, capacity: 4, releaseReserve: 1);

        Assert.True(mailbox.TryWrite(0x90, 60, 100, TimeSpan.FromTicks(11)));
        Assert.True(mailbox.TryWrite(0x90, 61, 100, TimeSpan.FromTicks(12)));
        Assert.True(mailbox.TryWrite(0x90, 62, 100, TimeSpan.FromTicks(13)));
        Assert.False(mailbox.TryWrite(0x90, 63, 100, TimeSpan.FromTicks(14)));
        Assert.True(mailbox.TryWrite(0x80, 60, 0, TimeSpan.FromTicks(15)));

        var events = new LiveIngressEvent[4];
        for (var i = 0; i < events.Length; i++)
        {
            Assert.True(mailbox.TryRead(out events[i]));
        }

        Assert.Equal(new long[] { 1, 2, 3, 4 }, events.Select(e => e.Sequence));
        Assert.Equal(new long[] { 11, 12, 13, 15 }, events.Select(e => e.Timestamp));
        Assert.All(events, e => Assert.Equal(source, e.Source));
        Assert.True(events[^1].IsRelease);
    }

    [Fact]
    public void ReleaseOverflow_LatchesGenerationReset_AndAcceptsNewStartsAfterRecovery()
    {
        var mailbox = new LiveIngressMailbox(Guid.NewGuid(), capacity: 4, releaseReserve: 1);
        Assert.True(mailbox.TryWrite(0x90, 60, 100, TimeSpan.FromTicks(1)));
        Assert.True(mailbox.TryWrite(0x90, 61, 100, TimeSpan.FromTicks(2)));
        Assert.True(mailbox.TryWrite(0x90, 62, 100, TimeSpan.FromTicks(3)));
        Assert.True(mailbox.TryWrite(0x80, 60, 0, TimeSpan.FromTicks(4)));

        Assert.True(mailbox.TryWrite(0x80, 61, 0, TimeSpan.FromTicks(5)));

        var resetState = mailbox.State;
        Assert.NotEqual(0, resetState & 1);
        while (mailbox.TryRead(out var item))
        {
            Assert.NotEqual(resetState, item.State);
        }

        Assert.True(mailbox.ReleasePending);
        mailbox.CompleteRelease();
        Assert.False(mailbox.ReleasePending);
        Assert.True(mailbox.TryWrite(0x90, 64, 100, TimeSpan.FromTicks(6)));
        Assert.True(mailbox.TryRead(out var recovered));
        Assert.Equal(resetState & ~1L, recovered.State);
        Assert.Equal((byte)64, recovered.Data1);
    }

    [Fact]
    public void InvalidMidi_IsRejectedWithoutChangingQueueOrState()
    {
        var mailbox = new LiveIngressMailbox(Guid.NewGuid(), capacity: 4, releaseReserve: 1);

        Assert.False(mailbox.TryWrite(0x90, 128, 100, TimeSpan.Zero));
        Assert.False(mailbox.TryRead(out _));
        Assert.Equal(0, mailbox.State);
    }

    [Fact]
    public void RetiringTheSourceInvalidatesQueuedEvents_AndReactivationPreservesTheNewGeneration()
    {
        var mailbox = new LiveIngressMailbox(Guid.NewGuid(), capacity: 8, releaseReserve: 2);
        Assert.True(mailbox.TryWrite(0x90, 60, 100, TimeSpan.FromTicks(1)));

        mailbox.Retire();

        Assert.False(mailbox.TryWrite(0x90, 61, 100, TimeSpan.FromTicks(2)));
        mailbox.Activate();
        Assert.True(mailbox.TryWrite(0x90, 62, 100, TimeSpan.FromTicks(3)));
        Assert.True(mailbox.TryRead(out var retired));
        Assert.True(mailbox.TryRead(out var current));
        Assert.NotEqual(current.State, retired.State);
        Assert.Equal((byte)62, current.Data1);
    }

    [Fact]
    public async Task MultipleProducersPublishInReservationOrderWhileTheGraphDrains()
    {
        const int PerProducer = 400;
        var cancellationToken = TestContext.Current.CancellationToken;
        var mailbox = new LiveIngressMailbox(Guid.NewGuid(), capacity: 256, releaseReserve: 8);
        var first = Task.Run(() => Write(1), cancellationToken);
        var second = Task.Run(() => Write(2), cancellationToken);
        var received = 0;
        long previousSequence = 0;
        while (received < 2 * PerProducer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (mailbox.TryRead(out var item))
            {
                Assert.True(item.Sequence > previousSequence);
                previousSequence = item.Sequence;
                received++;
            }
            else
            {
                Thread.Yield();
            }
        }

        await Task.WhenAll(first, second);

        void Write(byte note)
        {
            for (var i = 0; i < PerProducer; i++)
            {
                while (!mailbox.TryWrite(0x90, note, 100, TimeSpan.FromTicks(i)))
                {
                    Thread.Yield();
                }
            }
        }
    }
}
