namespace Bluestone.Tests.Integration.Engine.Goldens;

/// <summary>The probe decoder on hand-encoded blocks: it reads what Test Probe writes, and refuses anything not bit-exact.</summary>
public sealed class ProbeDecoderTests
{
    private const int Block = 16;

    [Fact]
    public void EventsAreReadInOrder_AtTheBlocksStartMinusTheLatency_PlusTheirOffsets()
    {
        // Two blocks of probe 1 after one block of latency: the first block at Master is the pipeline's silence.
        var samples = new float[2 * 3 * Block];
        Write(samples, Block, 1, [(0x903C64, 5), (0xB00140, 5)]);
        Write(samples, 2 * Block, 1, [(0x803C40, 0)]);

        var (events, overflows) = ProbeDecoder.Decode(samples, Block, Block, [1]);

        Assert.Equal(["in probe1 f=5 903C64", "in probe1 f=5 B00140", "in probe1 f=16 803C40"], events.Select(e => e.ToString()));
        Assert.Empty(overflows);
    }

    [Fact]
    public void ARenderStartingWithTheBlockStillInThePipeline_PutsItBeforeFrame0()
    {
        var samples = new float[2 * 2 * Block];
        Write(samples, 0, 0, [(0x804540, 3)]);
        Write(samples, Block, 0, []);

        var (events, _) = ProbeDecoder.Decode(samples, Block, Block, [0]);

        Assert.Equal("in probe0 f=-13 804540", Assert.Single(events).ToString());
    }

    [Fact]
    public void AStraySample_OrAGainOnTheWay_FailsDecoding()
    {
        var samples = new float[2 * 2 * Block];
        Write(samples, Block, 0, [(0x903C64, 0)]);
        var stray = (float[])samples.Clone();
        stray[2 * (Block + 1)] = 1e-3f;
        var quieter = samples.Select(s => s * 0.5f).ToArray();

        Assert.Throws<InvalidDataException>(() => ProbeDecoder.Decode(stray, Block, Block, [0]));
        Assert.Throws<InvalidDataException>(() => ProbeDecoder.Decode(quieter, Block, Block, [0]));
    }

    // Test Probe's encoding of one block, at Master frame `start`.
    private static void Write(float[] samples, int start, int slot, (int Word, int Offset)[] events)
    {
        Put(samples, start + slot, 0x800000 | events.Length, slot << 12);
        for (var k = 0; k < events.Length; k++)
        {
            Put(samples, start + slot + (4 * (k + 1)), events[k].Word, (slot << 12) | (events[k].Offset + 1));
        }
    }

    private static void Put(float[] samples, int frame, int left, int right)
    {
        samples[2 * frame] = left / (float)(1 << 24);
        samples[(2 * frame) + 1] = right / (float)(1 << 24);
    }
}
