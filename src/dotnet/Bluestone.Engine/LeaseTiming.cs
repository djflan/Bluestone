using System.Diagnostics;

namespace Bluestone.Engine;

internal enum LeasePhase
{
    GraphPrepare,
    GraphPrepareRejected,
    GraphReprepare,
    GraphCommit,
    GraphCommitBusy,
    GraphCommitStale,
    RoutePrepare,
    RouteReprepare,
    RouteCommit,
    RouteCommitBusy,
    RouteCommitStale,
    GraphReclaimPoll,
    GraphReclaim,
    GraphRetireResidence,
    RouteReclaimPoll,
    RouteRelease,
    RouteReclaim,
    RouteRetireResidence,
    MappedDetach,
}

internal readonly record struct LeaseSample(LeasePhase Phase, long Key, long Start, long End, int Count);

/// <summary>
/// Opt-in control-thread sampling. Times are Stopwatch ticks; counters have Start and End zero.
/// The consumer supplies a nonthrowing writer (for example fixed-capacity storage) and handles overflow/export.
/// Graph, route-command, and report threads can be concurrent. No live executor calls the writer.
/// </summary>
internal sealed class LeaseTiming(Action<LeaseSample> write)
{
    public void Write(in LeaseSample sample) => write(sample);
}

internal static class LeaseTimingExtensions
{
    public static long Start(this LeaseTiming? timing) => timing is null ? 0 : Stopwatch.GetTimestamp();

    public static void Record(this LeaseTiming? timing, LeasePhase phase, long start, long key, int count = 1)
        => timing.Record(phase, start, timing.Start(), key, count);

    public static void Record(this LeaseTiming? timing, LeasePhase phase, long start, long end, long key, int count)
    {
        if (timing is not null && start != 0)
        {
            timing.Write(new LeaseSample(phase, key, start, end, count));
        }
    }

    public static void Count(this LeaseTiming? timing, LeasePhase phase, long key, int count = 1)
    {
        if (timing is not null && count != 0)
        {
            timing.Write(new LeaseSample(phase, key, 0, 0, count));
        }
    }
}
