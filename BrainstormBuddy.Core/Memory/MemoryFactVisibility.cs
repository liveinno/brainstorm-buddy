namespace BrainstormBuddy.Memory;

/// <summary>Visibility for model recall and direct source reads. Provenance can be narrower than the fact's own scope.</summary>
public static class MemoryFactVisibility
{
    public static bool CanReadItem(IMemoryStore store, MemoryItem item, long? activeProjectId) =>
        ForTurn(store, activeProjectId)(item);

    internal static Func<MemoryItem, bool> ForTurn(IMemoryStore store, long? activeProjectId)
    {
        var isolated = store.ListProjects(includeArchived: true).Where(p => p.IsIsolated).Select(p => p.Id).ToHashSet();
        if (isolated.Count == 0) return static _ => true;
        var activeIsolated = activeProjectId.HasValue && isolated.Contains(activeProjectId.Value);
        var owners = new Dictionary<long, long?>();
        long? Owner(long mid)
        {
            if (!owners.TryGetValue(mid, out var owner))
                owners[mid] = owner = store.GetMeeting(mid)?.ProjectId;
            return owner;
        }
        bool Allowed(long? project) => activeIsolated ? project == activeProjectId : project == null || !isolated.Contains(project.Value);
        return it =>
        {
            var scopeProject = it.ScopeType switch
            {
                MemoryScopeType.Project => it.ScopeId,
                MemoryScopeType.Meeting when it.ScopeId is long mid => Owner(mid),
                _ => null,
            };
            var sourceProject = it.SourceMeetingId is long source ? Owner(source) : null;
            // A global fact without meeting provenance is explicitly shared, including inside an isolated space.
            if (it.ScopeType == MemoryScopeType.Global && it.SourceMeetingId == null) return true;
            return Allowed(scopeProject ?? sourceProject) && (sourceProject == null || Allowed(sourceProject));
        };
    }

    /// <summary>Legacy unassigned journals belong to General. If a journal has conflicting owners, the most restrictive owner wins.</summary>
    public static Func<string, bool>? JournalFilter(IMemoryStore store, long? activeProjectId)
    {
        var isolated = store.ListProjects(includeArchived: true).Where(p => p.IsIsolated).Select(p => p.Id).ToHashSet();
        if (isolated.Count == 0) return null;
        var inside = activeProjectId.HasValue && isolated.Contains(activeProjectId.Value);
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in store.ListMeetings(int.MaxValue))
        {
            if (string.IsNullOrEmpty(m.JournalPath)) continue;
            var id = Path.GetFileNameWithoutExtension(m.JournalPath);
            if (inside && m.ProjectId == activeProjectId) owned.Add(id);
            else if (inside || (m.ProjectId is long p && isolated.Contains(p))) blocked.Add(id);
        }
        return id => !blocked.Contains(id) && (!inside || owned.Contains(id));
    }
}
