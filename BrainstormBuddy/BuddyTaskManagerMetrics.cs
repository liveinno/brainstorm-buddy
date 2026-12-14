using System.Diagnostics;
using BrainstormBuddy.Services;

namespace BrainstormBuddy;

internal static class BuddyTaskManagerMetrics
{
    internal const ulong BytesPerMiB = 1024 * 1024;

    internal static double? CpuPercent(WindowsProcessResourceSample? previous,
        WindowsProcessResourceSample current, uint logicalProcessorCount)
    {
        if (previous is not { } start || logicalProcessorCount == 0 || start.ProcessId != current.ProcessId
            || current.CreationFileTime is not { } creation || start.CreationFileTime != creation
            || start.CpuTimeTicks is not { } first || current.CpuTimeTicks is not { } last || last < first)
            return null;

        var elapsed = Stopwatch.GetElapsedTime(start.Timestamp, current.Timestamp);
        if (elapsed.Ticks <= 0) return null;
        return Math.Min(100d, (last - first) * 100d / (elapsed.Ticks * (double)logicalProcessorCount));
    }

    internal static double ToMiB(ulong bytes) => bytes / (double)BytesPerMiB;

    internal static long VadSamplePayloadBytes(int sampleCount) => (long)sampleCount * sizeof(float);
}
