using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BrainstormBuddy.Services;

/// <summary>Native counters for one process, not a process tree. CPU time is in 100 ns ticks.
/// <see cref="PrivateWorkingSetBytes"/> is the resident-private subset of
/// <see cref="WorkingSetBytes"/> from the same snapshot; null when the OS predates
/// PROCESS_MEMORY_COUNTERS_EX2.</summary>
public readonly record struct WindowsProcessResourceSample(
    int ProcessId, ulong? CreationFileTime, long Timestamp, ulong? CpuTimeTicks,
    ulong? WorkingSetBytes, ulong? PrivateCommitBytes)
{
    public ulong? PrivateWorkingSetBytes { get; init; }
}

public static class WindowsProcessResources
{
    public static WindowsProcessResourceSample SampleCurrent() => OperatingSystem.IsWindows()
        ? Sample(Environment.ProcessId, GetCurrentProcess())
        : new(Environment.ProcessId, null, Stopwatch.GetTimestamp(), null, null, null);

    // Use total system capacity, not the process's CPU quota or affinity.
    public static uint LogicalProcessorCount => OperatingSystem.IsWindows() ? GetActiveProcessorCount(0xffff) : 0;

    internal static WindowsProcessResourceSample? SampleOwned(int id, SafeProcessHandle handle)
    {
        var acquired = false;
        try
        {
            handle.DangerousAddRef(ref acquired);
            var nativeHandle = handle.DangerousGetHandle();
            var sample = Sample(id, nativeHandle);
            // Zero-time wait on the exact launch handle. Don't publish counters for an exited process.
            return WaitForSingleObject(nativeHandle, 0) == WaitTimeout ? sample : null;
        }
        catch (ObjectDisposedException) { return null; } // Owner exited/disposed concurrently.
        finally { if (acquired) handle.DangerousRelease(); }
    }

    private static WindowsProcessResourceSample Sample(int id, nint process)
    {
        // Sample by handle: no PID reopen, process table, command line, or window inspection.
        var hasTimes = GetProcessTimes(process, out var creation, out _, out var kernel, out var user);
        var timestamp = Stopwatch.GetTimestamp();
        var memory = new ProcessMemoryCountersEx2 { Size = s_ex2Size };
        var hasExtendedMemory = K32GetProcessMemoryInfo(process, ref memory, s_ex2Size);
        var hasMemory = hasExtendedMemory;
        if (!hasMemory)
        {
            // Older Windows can reject the larger buffer. Its EX counters still work.
            memory = new ProcessMemoryCountersEx2 { Size = s_exSize };
            hasMemory = K32GetProcessMemoryInfo(process, ref memory, s_exSize);
        }
        var privateResident = hasExtendedMemory && memory.PrivateWorkingSetSize > 0 &&
            memory.PrivateWorkingSetSize <= memory.WorkingSetSize ? (ulong?)memory.PrivateWorkingSetSize : null;
        return new WindowsProcessResourceSample(id, hasTimes ? creation : null, timestamp,
            hasTimes ? kernel + user : null,
            hasMemory ? (ulong?)memory.WorkingSetSize : null,
            hasMemory ? (ulong?)memory.PrivateUsage : null) { PrivateWorkingSetBytes = privateResident };
    }

    private const uint WaitTimeout = 258;
    private static readonly uint s_ex2Size = (uint)Marshal.SizeOf<ProcessMemoryCountersEx2>();
    private static readonly uint s_exSize = (uint)Marshal.OffsetOf<ProcessMemoryCountersEx2>(nameof(ProcessMemoryCountersEx2.PrivateWorkingSetSize)).ToInt32();

    // PROCESS_MEMORY_COUNTERS_EX2: documented EX layout plus the private-resident and
    // shared-commit tails. Fields the kernel does not fill keep their zero init.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx2
    {
        public uint Size;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivateUsage;
        public nuint PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess(); // Borrowed pseudo-handle; never close it.

    [DllImport("kernel32.dll")]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(nint process, out ulong creation, out ulong exit, out ulong kernel, out ulong user);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(nint process, ref ProcessMemoryCountersEx2 counters, uint size);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);
}

/// <summary>Observes a handle captured at launch. The launcher remains the sole handle owner.</summary>
internal sealed class OwnedWindowsProcessSource(int id, SafeProcessHandle handle)
{
    internal static OwnedWindowsProcessSource? FromStartedProcess(Process process)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return new OwnedWindowsProcessSource(process.Id, process.SafeHandle); }
        catch (InvalidOperationException) { return null; }
        catch (Win32Exception) { return null; }
    }

    internal WindowsProcessResourceSample? Sample() => WindowsProcessResources.SampleOwned(id, handle);
}
