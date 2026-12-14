namespace BrainstormBuddy.Transcription;

public enum ThreadWorkStatus { Idle, Running, Completed, Interrupted }

/// <summary>Tracks foreground and detached turns by journal identity, not by window or title.</summary>
public sealed class ThreadWorkTracker
{
    private sealed class Entry { public int Count; public bool Unsuccessful; }
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    public event Action<string>? Changed;

    public ThreadWorkStatus Status(string? id)
    {
        lock (_sync) return id != null && _entries.TryGetValue(id, out var entry)
            ? entry.Count > 0 ? ThreadWorkStatus.Running : entry.Unsuccessful ? ThreadWorkStatus.Interrupted : ThreadWorkStatus.Completed
            : ThreadWorkStatus.Idle;
    }

    public void Start(string id)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(id, out var entry)) _entries[id] = entry = new();
            if (entry.Count++ != 0) return;
            entry.Unsuccessful = false;
        }
        Changed?.Invoke(id);
    }

    public void Finish(string id, bool success, bool viewed)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(id, out var entry) || entry.Count == 0) return;
            entry.Unsuccessful |= !success;
            if (--entry.Count != 0) return;
            if (viewed) _entries.Remove(id);
        }
        Changed?.Invoke(id);
    }

    public void Viewed(string id)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(id, out var entry) || entry.Count != 0) return;
            _entries.Remove(id);
        }
        Changed?.Invoke(id);
    }
}
