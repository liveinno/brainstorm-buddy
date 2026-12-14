using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BrainstormBuddy.Services;

public enum BuddyWorkModule { Loopback, Microphone, Stt, Diarizer, Voice, Tts, Ocr, Chat, Memory, Mcp }

public readonly record struct BuddyWorkSample(long? CpuTicks, long AllocatedBytes, long Finished, int Active, long ActiveInputBytes = 0);

/// <summary>Opt-in measurement of synchronous work. No sampler thread. Counts the calling
/// thread only, not a native engine's worker pool, GPU work, or managed heap residency.</summary>
public sealed class BuddyModuleMeter : IDisposable
{
    private static BuddyModuleMeter? _current;
    [ThreadStatic] private static Work? _onThread;
    private readonly object _gate = new();
    private readonly HashSet<Work> _active = [];
    private readonly BuddyWorkSample[] _done = new BuddyWorkSample[Enum.GetValues<BuddyWorkModule>().Length];
    private bool _stopped;

    private BuddyModuleMeter() => Array.Fill(_done, new BuddyWorkSample(OperatingSystem.IsWindows() ? 0L : null, 0, 0, 0));

    public static BuddyModuleMeter Start()
    {
        var next = new BuddyModuleMeter();
        Interlocked.Exchange(ref _current, next)?.Dispose();
        return next;
    }

    // A ref struct cannot survive an await. Do not double-count nested processing on one thread.
    public static Scope Measure(BuddyWorkModule module, long inputBytes = 0)
    {
        var meter = Volatile.Read(ref _current);
        if (meter == null || ReferenceEquals(_onThread?.Owner, meter)) return default;
        return meter.Begin(module, inputBytes);
    }

    private Scope Begin(BuddyWorkModule module, long inputBytes)
    {
        lock (_gate)
        {
            if (_stopped) return default;
            var work = new Work(this, module, inputBytes);
            _active.Add(work);
            _onThread = work;
            work.CpuStart = Cpu(work.Thread);
            work.AllocStart = GC.GetAllocatedBytesForCurrentThread();
            return new Scope(work);
        }
    }

    // In-flight CPU is included, so a long native call isn't displayed as a spike when it returns.
    // Allocations are accounted at completion; the GC supplies no cross-thread allocation counter.
    public void Read(Span<BuddyWorkSample> samples)
    {
        lock (_gate)
        {
            _done.AsSpan().CopyTo(samples);
            foreach (var work in _active)
            {
                ref var row = ref samples[(int)work.Module];
                row = row with { CpuTicks = row.CpuTicks + (Cpu(work.Thread) - work.CpuStart),
                    Active = row.Active + 1, ActiveInputBytes = row.ActiveInputBytes + work.InputBytes };
            }
        }
    }

    private void Finish(Work work)
    {
        var allocated = GC.GetAllocatedBytesForCurrentThread() - work.AllocStart;
        lock (_gate)
        {
            if (_active.Remove(work))
            {
                ref var row = ref _done[(int)work.Module];
                row = new(row.CpuTicks + (Cpu(work.Thread) - work.CpuStart), row.AllocatedBytes + allocated, row.Finished + 1, 0);
                work.Thread?.Dispose();
            }
        }
        if (ReferenceEquals(_onThread, work)) _onThread = null;
    }

    public static OrtArenaStats? ReadArenaStats(BuddyWorkModule module) => OrtArenaFootprint.StatsFor(module);

    public static OrtArenaStats? ReadArenaTotals() => OrtArenaFootprint.TotalStats();

    public static bool HasLoadedOnnxSession => OrtArenaFootprint.HasLiveSession;

    public void Dispose()
    {
        Interlocked.CompareExchange(ref _current, null, this);
        lock (_gate)
        {
            _stopped = true;
            foreach (var work in _active) work.Thread?.Dispose();
            _active.Clear();
        }
    }

    public readonly ref struct Scope
    {
        private readonly Work? _work;
        internal Scope(Work work) => _work = work;
        public void Dispose() { if (_work != null) _work.Owner.Finish(_work); }
    }

    internal sealed class Work(BuddyModuleMeter owner, BuddyWorkModule module, long inputBytes)
    {
        internal readonly BuddyModuleMeter Owner = owner;
        internal readonly BuddyWorkModule Module = module;
        internal readonly long InputBytes = inputBytes;
        internal readonly SafeWaitHandle? Thread = OperatingSystem.IsWindows() ? DuplicateCurrentThread() : null;
        internal long? CpuStart;
        internal long AllocStart;
    }

    private static SafeWaitHandle? DuplicateCurrentThread()
    {
        var process = GetCurrentProcess();
        // Keep a query-only reference to this exact thread until its scope ends or the tab closes.
        if (DuplicateHandle(process, GetCurrentThread(), process, out var thread, 0x0800, false, 0)) return thread;
        thread?.Dispose();
        return null;
    }

    private static long? Cpu(SafeWaitHandle? thread) => thread != null && GetThreadTimes(thread, out _, out _, out var kernel, out var user)
        ? kernel + user : null;

    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll")] private static extern bool DuplicateHandle(nint sourceProcess, nint source, nint targetProcess,
        out SafeWaitHandle target, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll")] private static extern bool GetThreadTimes(SafeWaitHandle thread, out long creation, out long exit,
        out long kernel, out long user);
}
