using System.Diagnostics;

namespace Bluestone.Engine;

internal static partial class AllocationCheck
{
    // Benchmark launcher only. The ordinary engine entry point and IPC protocol do not opt into capture.
    private static int RunWithLeaseTiming()
    {
        var args = Environment.GetCommandLineArgs();
        var path = Value("--lease-timing-output");
        var capture = new LeaseCapture();
        var result = EngineHost.RunAsync(Value("--pipe"), Value("--token"), args.Contains("--restarted"),
            allowTestCommands: false, testAudio: false, leaseTiming: new LeaseTiming(capture.Write)).GetAwaiter().GetResult();
        if (result == 0)
        {
            capture.Export(path);
        }

        return result;

        string Value(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length
                ? args[index + 1]
                : throw new ArgumentException($"Missing {key} value in the lease probe launcher.");
        }
    }

    private sealed class LeaseCapture
    {
        private readonly (LeaseSample Sample, long Observed)[] _records = new (LeaseSample, long)[131_072];
        private int _written;

        public void Write(LeaseSample sample)
        {
            var index = Interlocked.Increment(ref _written) - 1;
            if ((uint)index < (uint)_records.Length)
            {
                _records[index] = (sample, sample.End == 0 ? Stopwatch.GetTimestamp() : sample.End);
            }
        }

        public void Export(string path)
        {
            // The session has stopped and EngineHost has disposed its producers. Export never writes on an executor.
            using var output = new StreamWriter(path, append: false);
            var count = Math.Min(_written, _records.Length);
            output.WriteLine(FormattableString.Invariant($"bluestone-lease-v1\t{Stopwatch.Frequency}\t{count}\t{_written - count}"));
            for (var i = 0; i < count; i++)
            {
                var (sample, at) = _records[i];
                output.WriteLine(FormattableString.Invariant($"{sample.Phase}\t{sample.Key}\t{sample.Start}\t{sample.End}\t{sample.Count}\t{at}"));
            }
        }
    }
}
