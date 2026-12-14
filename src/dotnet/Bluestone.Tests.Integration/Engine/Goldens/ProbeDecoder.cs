using System.Globalization;

namespace Bluestone.Tests.Integration.Engine.Goldens;

/// <summary>
/// Decodes what Test Probes (the CLAP test plugin <c>com.bluestone.test.probe</c>) received from their encoded output,
/// rendered at Master, and proves on the way that it reached Master bit-exact.
/// </summary>
/// <remarks>
/// A probe with slot <c>p</c> (its parameter 0 is <c>p / 3</c>) writes, in each block of N frames, records at samples
/// <c>p + 4k</c> of both channels and zeros everywhere else; a record value is <c>x / 2^24</c>. Record 0 is a header:
/// left <c>0x800000 | count</c>, right <c>p &lt;&lt; 12</c> plus <c>0x800</c> when events did not fit. Records 1..count
/// are the events in the order the plugin received them: left <c>status &lt;&lt; 16 | data1 &lt;&lt; 8 | data2</c>,
/// right <c>p &lt;&lt; 12 | (offset + 1)</c>. The probe's block <c>b</c> reaches Master <c>latency</c> frames later (its
/// pipeline block and the graph's compensation), so an event's frame is the Master block's start minus the latency plus
/// its offset. A render's first <c>latency</c> frames at Master carry what was still in the pipeline from the render
/// before (the probe's last blocks there, at negative frames), or silence before the engine's first render. Every sample
/// is checked: a header, a record or zero, each value an exact multiple of 2^-24 with the
/// right slot; anything else (a gain, a fade, a shifted block) fails decoding.
/// </remarks>
internal static class ProbeDecoder
{
    private const float Scale = 1 << 24;

    public sealed record Event(int Probe, long Frame, byte Status, byte Data1, byte Data2)
    {
        public string Hex => (Status & 0xF0) switch
        {
            0xC0 or 0xD0 => $"{Status:X2}{Data1:X2}",
            0xF0 when Status >= 0xF4 => $"{Status:X2}",
            _ => $"{Status:X2}{Data1:X2}{Data2:X2}",
        };

        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"in probe{Probe} f={Frame} {Hex}");
    }

    /// <summary>Decodes the probes in <paramref name="slots"/> from interleaved stereo <paramref name="samples"/>.</summary>
    /// <returns>The events, by probe slot and then in order; and each slot's blocks that overflowed (by render frame).</returns>
    public static (List<Event> Events, List<(int Probe, long Frame)> Overflows) Decode(float[] samples, int block, int latency, IReadOnlyCollection<int> slots)
    {
        if (latency % block != 0)
        {
            throw new InvalidOperationException($"The probes' latency ({latency} frames) is not whole blocks of {block}; the decoder cannot place records.");
        }

        var frames = samples.Length / 2;
        var expected = new bool[frames];
        var events = new List<Event>();
        var overflows = new List<(int, long)>();
        foreach (var p in slots.Order())
        {
            for (var start = 0; start + block <= frames; start += block)
            {
                var at = start + p;
                var header = Code(samples, at, 0);
                if (start < latency && header == 0 && Code(samples, at, 1) == 0)
                {
                    // Nothing in the pipeline from before the render (the engine's first render): silence.
                    continue;
                }

                Check((header & 0x800000) != 0, $"probe {p}: no header at frame {at} (left {samples[2 * at]})");
                var right = Code(samples, at, 1);
                Check((right & ~0x800) == p << 12, $"probe {p}: header slot at frame {at} is {right:X6}");
                expected[at] = true;
                var count = header & 0x7FFFFF;
                var origin = start - latency;
                if ((right & 0x800) != 0)
                {
                    overflows.Add((p, origin));
                }

                for (var k = 1; k <= count; k++)
                {
                    var record = at + (4 * k);
                    Check(record < start + block, $"probe {p}: {count} records do not fit the block at frame {start}");
                    var word = Code(samples, record, 0);
                    var place = Code(samples, record, 1);
                    Check(place >> 12 == p && (place & 0xFFF) != 0 && word <= 0xFFFFFF, $"probe {p}: record {k} at frame {record} is {word:X6}/{place:X6}");
                    expected[record] = true;
                    events.Add(new Event(p, origin + (place & 0xFFF) - 1, (byte)(word >> 16), (byte)(word >> 8), (byte)word));
                }
            }
        }

        for (var i = 0; i < frames; i++)
        {
            Check(expected[i] || (samples[2 * i] == 0 && samples[(2 * i) + 1] == 0), $"a stray sample at frame {i} ({samples[2 * i]}, {samples[(2 * i) + 1]}): the probes' output did not reach Master bit-exact");
        }

        return (events, overflows);
    }

    // The integer a channel's sample encodes; fails unless it is exactly one.
    private static int Code(float[] samples, int frame, int channel)
    {
        var value = samples[(2 * frame) + channel] * Scale;
        Check(value >= 0 && value < Scale && value == MathF.Floor(value), $"frame {frame} channel {channel}: {samples[(2 * frame) + channel]} is not a probe record");
        return (int)value;
    }

    private static void Check(bool condition, string problem)
    {
        if (!condition)
        {
            throw new InvalidDataException("Probe decoding failed: " + problem);
        }
    }
}
