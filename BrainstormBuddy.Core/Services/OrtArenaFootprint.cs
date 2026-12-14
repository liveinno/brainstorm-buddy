using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace BrainstormBuddy.Services;
/// <summary>Arena bytes reported by one loaded session: <see cref="InUseBytes"/> is payload
/// handed out to tensors; <see cref="CommittedBytes"/> (ORT TotalAllocated) is arena chunks
/// committed from the OS — the real private-commit footprint. Missing key → null, not zero.</summary>
public readonly record struct OrtArenaStats(long InUseBytes, long? CommittedBytes);

/// <summary>Bytes in use in the CPU arena of a loaded session, not file length, RSS, GPU memory
/// or all native memory. ORT 1.23+ exposes AllocatorGetStats in its public OrtApi table; the
/// pinned C# binding declares the table but has no managed OrtAllocator.GetStats wrapper.</summary>
internal sealed class OrtArenaFootprint : IDisposable
{
    private static readonly List<WeakReference<OrtArenaFootprint>> Sources = [];
    private static readonly Lazy<Api?> Runtime = new(LoadApi);
    private readonly BuddyWorkModule _module;
    private readonly InferenceSession _session;
    private readonly WeakReference<OrtArenaFootprint> _registration;
    private bool _unsupported;

    internal OrtArenaFootprint(BuddyWorkModule module, InferenceSession session)
    {
        _module = module;
        _session = session;
        _registration = new(this);
        lock (Sources)
        {
            Sources.RemoveAll(r => !r.TryGetTarget(out _));
            Sources.Add(_registration);
        }
    }

    // Unregister before disposing the session. The same lock prevents a use-after-dispose.
    public void Dispose() { lock (Sources) Sources.Remove(_registration); }

    internal static OrtArenaStats? StatsFor(BuddyWorkModule module) => Total(s => s._module == module);

    internal static OrtArenaStats? TotalStats() => Total(null);

    internal static bool HasLiveSession { get { lock (Sources) return Sources.Any(r => r.TryGetTarget(out _)); } }

    private static OrtArenaStats? Total(Func<OrtArenaFootprint, bool>? filter)
    {
        long inUse = 0;
        long? committed = null;
        var any = false;
        lock (Sources)
        {
            foreach (var weak in Sources)
                if (weak.TryGetTarget(out var source) && (filter?.Invoke(source) ?? true) && source.Read() is { } stats)
                {
                    any = true;
                    inUse += stats.InUseBytes;
                    if (stats.CommittedBytes is { } c) committed = (committed ?? 0) + c;
                }
        }
        return any ? new OrtArenaStats(inUse, committed) : null;
    }

    private OrtArenaStats? Read()
    {
        if (_unsupported || Runtime.Value is not { } api) return null;
        try
        {
            using var allocator = new OrtAllocator(_session, OrtMemoryInfo.DefaultInstance);
            var status = api.Stats(allocator, out var pairs);
            if (status != 0) { api.ReleaseStatus(status); _unsupported = true; return null; }
            if (pairs == 0) { _unsupported = true; return null; }
            try
            {
                string? value = Marshal.PtrToStringUTF8(api.Get(pairs, "InUse"));
                if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var inUse))
                {
                    _unsupported = true;
                    return null;
                }
                // TotalAllocated = arena chunks committed from the OS; InUse is only the
                // tensor payload inside them. Missing key → CommittedBytes stays null.
                string? reserved = Marshal.PtrToStringUTF8(api.Get(pairs, "TotalAllocated"));
                long? committed = long.TryParse(reserved, NumberStyles.None, CultureInfo.InvariantCulture, out var total)
                    ? total : null;
                return new OrtArenaStats(inUse, committed);
            }
            finally { api.ReleasePairs(pairs); }
        }
        catch (OnnxRuntimeException) { _unsupported = true; return null; }
    }

    private sealed record Api(GetStats Stats, GetValue Get, Release ReleasePairs, Release ReleaseStatus);
    private delegate nint GetApi(uint version);
    private delegate nint GetStats(OrtAllocator allocator, out nint pairs);
    private delegate nint GetValue(nint pairs, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
    private delegate void Release(nint pointer);

    private static Api? LoadApi()
    {
        if (!OperatingSystem.IsWindows()) return null;
        // Bind through the library already used to construct the session. Resolve named SDK
        // fields, never guessed slot numbers; requesting version 23 guarantees their ABI.
        var getApi = Marshal.GetDelegateForFunctionPointer<GetApi>(Marshal.ReadIntPtr(OrtGetApiBase()));
        var table = getApi(23);
        if (table == 0) return null;
        T Entry<T>(string field) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(
            Marshal.ReadIntPtr(table, (int)Marshal.OffsetOf<OrtApi>(field)));
        return new Api(Entry<GetStats>(nameof(OrtApi.AllocatorGetStats)), Entry<GetValue>(nameof(OrtApi.GetKeyValue)),
            Entry<Release>(nameof(OrtApi.ReleaseKeyValuePairs)), Entry<Release>(nameof(OrtApi.ReleaseStatus)));
    }

    [DllImport("onnxruntime", ExactSpelling = true)] private static extern nint OrtGetApiBase();
}
