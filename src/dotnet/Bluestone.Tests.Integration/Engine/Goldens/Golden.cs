using System.Runtime.CompilerServices;
using System.Text;

namespace Bluestone.Tests.Integration.Engine.Goldens;

/// <summary>
/// Parity goldens (#211, ADR 0057 phase P2a): what the engine does, observed only at boundaries that outlive the route
/// tables (P2c, #215), frozen as text so every later cutover can be compared with it.
/// </summary>
/// <remarks>
/// <para><b>What a scenario drives.</b> Only surviving Application-level APIs against the real engine process:
/// <c>ProjectSession</c> commands, <c>PlaybackController</c> (refresh, thru track, <c>Live.Post</c>, Panic),
/// <c>EngineAudio</c> (graph rebuild, <c>RenderForTestAsync</c> with <c>TestNote</c>s) and loopback endpoints. Nothing
/// here names <c>EngineRoute</c>, <c>MidiEngine</c> or a route handle. After P2c the engine must still honour
/// <c>TestRender</c>'s live notes (posted to a track at a render frame) at graph ingress, or the scenarios lose their
/// driver.</para>
/// <para><b>Golden format v1</b> (<c>Expected/&lt;name&gt;.golden.txt</c>, UTF-8, LF). A header (<c>#</c> line,
/// <c>scenario:</c>, <c>class:</c>, <c>setup:</c>) and then, in the order things happened, sections:
/// <c>[render n frames=F latency=L]</c> for a test render (frames are render-local: frame 0 is the render's first frame
/// and song start), and <c>[between] what</c> for a step taken between renders (no audio renders then, so what it does
/// to an instrument lands at frame 0 of the next render). Lines in a section:
/// <list type="bullet">
/// <item><c>audio master sha256=… first=F peaks=v*n …</c>: the Master render (both channels, bit-exact hash), its first
/// non-zero frame, and per-block peaks, run-length encoded.</item>
/// <item><c>in probeP f=F HEX</c>: an event at a Test Probe's exchange input, at render frame F, in the order the plugin
/// received it (decoded from the probe's encoded output at Master; see <see cref="ProbeDecoder"/>). A probe's audio is
/// not hashed: its decoded events are its output. A negative F is the previous render's last block, still in the
/// instrument's pipeline when that render ended, so every render ends with idle blocks: what an instrument does in a
/// final render's last <c>latency</c> frames is never seen.</item>
/// <item><c>out PORT #i now HEX</c>: a message sent to an external output, in send order. <c>now</c> is the time class:
/// the current engine sends route output immediately, with no due time or frame. A later engine that stamps due times
/// matches a <c>now</c> line when the bytes and order match, whatever the due time; for live input the due time should
/// be the arrival time the test gave <c>Live.Post</c>. <c>due</c> marks a timestamped send (none are expected today).</item>
/// <item><c>post TRACK HEX</c>: a live message the test posted between renders (its arrival time is the test's choice and
/// is not written).</item>
/// <item><c>hanging …</c> and <c>tail …</c>: the hanging-note check, after the last step: each port's and probe's notes
/// left on (a note-on without its note-off, all-notes-off or all-sound-off), and whether Master's last block is
/// silent (Sine renders only: a probe always writes its header). A scenario fails if anything hangs.</item>
/// </list></para>
/// <para><b>Classes.</b> <c>exact</c>: built-in processing and deterministic test plugins; every line must match.
/// <c>reference</c>: through a plugin MIDI effect, whose processing may legitimately change at cutover (ADR 0057); only
/// the event bytes in each section (as multisets) and the hanging check must match; other differences are reported in
/// the test output, not failed.</para>
/// <para><b>Modes</b> (<c>BLUESTONE_GOLDENS</c>): unset compares by class; <c>record</c> writes the actual transcript
/// over the expected file in the source tree (review the diff before committing); <c>strict</c> compares every class
/// exactly (the determinism runs). On a mismatch the actual transcript is written to
/// <c>golden-actual/&lt;name&gt;.actual.txt</c> under the test output directory, and the failure shows the first
/// differing line in context.</para>
/// </remarks>
internal static class Golden
{
    public const string Version = "# bluestone-golden v1";

    private const string ModeVariable = "BLUESTONE_GOLDENS";

    public static void Verify(string name, string actual, [CallerFilePath] string source = "")
    {
        var expectedPath = Path.Combine(Path.GetDirectoryName(source)!, "Expected", name + ".golden.txt");
        var mode = Environment.GetEnvironmentVariable(ModeVariable);
        if (string.Equals(mode, "record", StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(expectedPath)!);
            File.WriteAllText(expectedPath, actual, new UTF8Encoding(false));
            return;
        }

        Assert.True(File.Exists(expectedPath), $"No golden at {expectedPath}. Record it with {ModeVariable}=record and review it.");
        var expected = File.ReadAllText(expectedPath).ReplaceLineEndings("\n");
        if (expected == actual)
        {
            return;
        }

        var actualPath = Path.Combine(AppContext.BaseDirectory, "golden-actual", name + ".actual.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(actualPath)!);
        File.WriteAllText(actualPath, actual, new UTF8Encoding(false));
        var diff = Diff(expected, actual);
        var reference = ClassOf(expected) == "reference" && !string.Equals(mode, "strict", StringComparison.OrdinalIgnoreCase);
        if (!reference)
        {
            Assert.Fail($"Golden '{name}' differs (actual: {actualPath}).\n{diff}");
        }

        var expectedEvents = EventsBySection(expected);
        var actualEvents = EventsBySection(actual);
        Assert.True(expectedEvents == actualEvents, $"Reference golden '{name}': the events or the hanging check differ (actual: {actualPath}).\n{diff}");
        TestContext.Current.TestOutputHelper?.WriteLine($"Reference golden '{name}' differs only in timing or audio (reported, not failed):\n{diff}");
    }

    private static string? ClassOf(string text) =>
        text.Split('\n').FirstOrDefault(l => l.StartsWith("class: ", StringComparison.Ordinal))?["class: ".Length..];

    // Per section: the multiset of event bytes (in, out, post) with indexes and times dropped, and the hanging check.
    private static string EventsBySection(string text)
    {
        var result = new StringBuilder();
        var section = new List<string>();
        void Flush()
        {
            section.Sort(StringComparer.Ordinal);
            foreach (var line in section)
            {
                result.Append(line).Append('\n');
            }

            section.Clear();
        }

        foreach (var line in text.Split('\n'))
        {
            var fields = line.Split(' ');
            if (line.StartsWith('['))
            {
                Flush();
                result.Append(line.StartsWith("[render", StringComparison.Ordinal) ? "[render]" : line).Append('\n');
            }
            else if (fields[0] is "in" or "out" or "post")
            {
                section.Add($"{fields[0]} {fields[1]} {fields[^1]}");
            }
            else if (fields[0] is "hanging")
            {
                section.Add(line);
            }
        }

        Flush();
        return result.ToString();
    }

    private static string Diff(string expected, string actual)
    {
        var e = expected.Split('\n');
        var a = actual.Split('\n');
        var first = 0;
        while (first < e.Length && first < a.Length && e[first] == a[first])
        {
            first++;
        }

        var from = Math.Max(0, first - 5);
        var text = new StringBuilder($"First difference at line {first + 1}.\n--- expected\n");
        for (var i = from; i < Math.Min(e.Length, first + 6); i++)
        {
            text.Append(i == first ? "> " : "  ").Append(e[i]).Append('\n');
        }

        text.Append("+++ actual\n");
        for (var i = from; i < Math.Min(a.Length, first + 6); i++)
        {
            text.Append(i == first ? "> " : "  ").Append(a[i]).Append('\n');
        }

        return text.ToString();
    }
}

/// <summary>Whether a golden is compared exactly or as a reference (see <see cref="Golden"/>).</summary>
internal enum GoldenClass
{
    Exact,
    Reference,
}
