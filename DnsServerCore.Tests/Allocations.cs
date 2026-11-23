using System;

namespace DnsServerCore.Tests;

/// <summary>Measures what a piece of code allocates on the calling thread.</summary>
internal static class Allocations
{
    private const int Passes = 5;

    /// <summary>
    /// The bytes <paramref name="work"/> allocates on this thread, as the lowest of a few runs. One run isn't enough:
    /// a garbage collection another test sets off takes back this thread's unused allocation buffer, and the
    /// thread's counter adds what was left of it, up to 8 KB. A collection can only add to a run's count, so the
    /// lowest run is the work's own.
    /// </summary>
    /// <param name="work">Run once by the caller first, so one-time setup isn't counted.</param>
    public static long LowestOf(Action work)
    {
        long lowest = long.MaxValue;
        for (int pass = 0; (pass < Passes) && (lowest != 0); pass++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            work();
            lowest = Math.Min(lowest, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return lowest;
    }
}
