using System.Runtime.InteropServices;
using System.Text;

namespace Bluestone.Tests.Integration.Engine.Goldens;

/// <summary>
/// Parity goldens (#211, ADR 0057 phase P2a): what the engine does, observed only at boundaries that outlive the route
/// tables (P2c, #215), frozen as text so every later cutover can be compared with it.
/// </summary>
/// <remarks>
/// <para><b>What a scenario drives.</b> Only surviving Application-level APIs against the real engine process:
/// <c>ProjectSession</c> commands, <c>PlaybackController</c> (refresh, inputs, thru track, <c>Live.Post</c>, Panic),
/// <c>EngineAudio</c> (graph rebuild, <c>RenderForTestAsync</c> with <c>TestNote</c>s) and loopback endpoints. Nothing
/// here names the engine's route classes or a route handle. After P2c the engine must still honour <c>TestRender</c>'s
/// live notes (posted to a track at a render frame) at graph ingress, or the scenarios lose their driver.</para>
/// <para><b>Golden format v1</b> (<c>src/dotnet/Bluestone.Tests.Integration/Engine/Goldens/Expected/&lt;name&gt;.golden.txt</c>,
/// found from the repository root, UTF-8, LF). A header (<c>#</c> line, <c>scenario:</c>, <c>class:</c>,
/// <c>audio-platform:</c>, <c>rate:</c>, <c>setup:</c>) and then, in the order things happened, sections:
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
/// <item><c>out PORT #i now HEX</c>: a message sent to an external output, in that port's send order. v1 records no
/// dispatch time: the current engine sends these immediately, so a <c>now</c> line is a bytes-and-order oracle only. The
/// story that first stamps due times (P2b-3, #214) defines format v2 and rebaselines the <c>out</c> lines in one reviewed
/// diff: <c>due f=F</c> for block-derived sends (the render frame of the due time on the render's clock) and
/// <c>due arrival</c> for live thru (the due time equals the arrival time the test gave). Bytes and per-port order must
/// stay unchanged; from then on those lines are exact. Until then a timestamped send is written <c>due</c> with no time:
/// a v1 placeholder that no golden contains and no comparison treats specially.</item>
/// <item><c>out PORT * now HEX</c>, in a <c>[between] what (unordered: why)</c> section: the step's sends to the port
/// come from producers whose relative order is not specified today, so they are written sorted, without an index.</item>
/// <item><c>post TRACK HEX</c>: a live message the test posted between renders; <c>in-port PORT HEX</c>: a message the
/// test injected into a loopback input port. Arrival times are the test's and are not written.</item>
/// <item><c>hanging …</c> and <c>tail …</c>: the hanging-note check, after the last step: each port's and probe's notes
/// left sounding (note-ons counted per channel and key; a released note stays sounding while that channel's sustain pedal
/// (CC64) is down, shown as <c>chN:sustain</c>; CC120, CC121 and CC123 clear the channel), and whether Master's last
/// block is silent (Sine renders only: a probe always writes its header). A scenario fails if anything hangs.</item>
/// </list></para>
/// <para><b>Classes.</b> <c>exact</c>: built-in processing and deterministic test plugins; every line must match.
/// <c>reference</c>: through a plugin MIDI effect, whose processing may legitimately change at cutover (ADR 0057): per
/// section (matched in order), each port's, probe's and input's events must keep their bytes and order (indexes, frames
/// and time classes are dropped), and the hanging and tail lines must match; other differences are reported in the test
/// output, not failed.</para>
/// <para><b>Platforms.</b> Master audio depends on the platform's math library, so <c>audio-platform:</c> names where the
/// golden was recorded. There, <c>audio master</c> lines compare whole. On any other platform they compare only their
/// <c>first=</c> field; hash and peak differences are reported, not failed. Probe <c>in</c> lines, <c>out</c> lines,
/// and the hanging and tail lines are exact everywhere.</para>
/// <para><b>Modes</b> (<c>BLUESTONE_GOLDENS</c>): unset compares by class; <c>record</c> writes the actual transcript
/// over the expected file in the source tree (review the diff before committing); <c>strict</c> compares every class
/// exactly (the determinism runs; the platform rule still applies). On a mismatch the actual transcript is written to
/// <c>golden-actual/&lt;name&gt;.actual.txt</c> under the test output directory, and the failure shows the first
/// differing line in context.</para>
/// <para><b>Known expected changes.</b>
/// <list type="bullet">
/// <item><c>live-builtins-to-instrument</c>, render 1: the arpeggiator's frames are one early at depth 2 (#234). P2b-2
/// may rebaseline them, but only onto the 3,000/1,500-frame grid.</item>
/// <item><c>panic</c>: the order of the held note's release and the all-notes-off sweep at the port is not specified
/// (#222; #229 fences immediate sends on main; #230), so that step is unordered.</item>
/// <item><c>arrangement-via-plugin-event-source</c>: not an expected change, a constraint. Echo's events (arranged and
/// live) reach the Probe track's instrument in the same block, at Echo's input frames. Since P2b-1 (#212) they arrive
/// through an event wire of the engine's graph, not a route, and <c>DelayEventsOneBlock</c> is gone; the frames did not
/// change.</item>
/// <item><c>thru-to-software-endpoint</c>: thru drops system exclusive today (<c>F07D0102F7</c> is injected and not
/// sent; the live runner bypasses the ring). The story that passes bounded system exclusive to outputs (ADR 0057, #214)
/// changes this golden deliberately.</item>
/// </list></para>
/// <para><b>Known limits.</b> Events at a source plugin's input (Test Echo) and at a plugin MIDI effect's input
/// (Reference Transpose on Harmony) are not probed directly: Echo's input shows only through the Master hash (exact only
/// on the recording platform), and the effect only through the v1 <c>out</c> bytes.</para>
/// </remarks>
internal static class Golden
{
    public const string Version = "# bluestone-golden v1";

    private const string ModeVariable = "BLUESTONE_GOLDENS";

    /// <summary>Where Master audio is rendered now: the runtime identifier (for example <c>osx-arm64</c>).</summary>
    public static string Platform => RuntimeInformation.RuntimeIdentifier;

    public static string ExpectedDirectory => Path.Combine(RepositoryPaths.Root, "src", "dotnet", "Bluestone.Tests.Integration", "Engine", "Goldens", "Expected");

    public static void Verify(string name, string actual)
    {
        var expectedPath = Path.Combine(ExpectedDirectory, name + ".golden.txt");
        var mode = Environment.GetEnvironmentVariable(ModeVariable);
        if (string.Equals(mode, "record", StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(ExpectedDirectory);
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
        var reference = Field(expected, "class") == "reference" && !string.Equals(mode, "strict", StringComparison.OrdinalIgnoreCase);
        var samePlatform = Field(expected, "audio-platform") == Platform;
        string View(string text) => reference ? ReferenceView(text) : samePlatform ? text : OtherPlatformView(text);
        var expectedView = View(expected);
        var actualView = View(actual);
        Assert.True(expectedView == actualView, $"Golden '{name}' differs (actual: {actualPath}).\n{Diff(expectedView, actualView)}");
        TestContext.Current.TestOutputHelper?.WriteLine($"Golden '{name}' differs only where its class or platform allows (reported, not failed):\n{Diff(expected, actual)}");
    }

    private static string? Field(string text, string name) =>
        text.Split('\n').FirstOrDefault(l => l.StartsWith(name + ": ", StringComparison.Ordinal))?[(name.Length + 2)..];

    // Recorded elsewhere: audio lines keep only their first sound.
    private static string OtherPlatformView(string text) =>
        string.Join('\n', text.Split('\n').Select(line =>
            line.StartsWith("audio-platform: ", StringComparison.Ordinal) ? "audio-platform: *"
            : line.StartsWith("audio master ", StringComparison.Ordinal) ? "audio master " + line.Split(' ').Single(f => f.StartsWith("first=", StringComparison.Ordinal))
            : line));

    // Per section, in order: each stream's event bytes in order (indexes, frames and time classes dropped), then the
    // hanging and tail lines.
    private static string ReferenceView(string text)
    {
        var result = new StringBuilder();
        var streams = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        void Flush()
        {
            foreach (var (stream, events) in streams)
            {
                result.Append(stream).Append(": ").AppendJoin(' ', events).Append('\n');
            }

            streams.Clear();
        }

        foreach (var line in text.Split('\n'))
        {
            var fields = line.Split(' ');
            if (line.StartsWith('['))
            {
                Flush();
                result.Append(line.StartsWith("[render", StringComparison.Ordinal) ? "[render]" : line).Append('\n');
            }
            else if (fields[0] is "in" or "out" or "post" or "in-port")
            {
                var stream = $"{fields[0]} {fields[1]}";
                if (!streams.TryGetValue(stream, out var events))
                {
                    streams[stream] = events = [];
                }

                events.Add(fields[^1]);
            }
            else if (fields[0] is "hanging" or "tail")
            {
                Flush();
                result.Append(line).Append('\n');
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
