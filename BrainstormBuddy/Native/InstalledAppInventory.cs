using System.Runtime.InteropServices;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Native;

/// <summary>Enumerates the same shell namespace used to activate installed applications.</summary>
public sealed class InstalledAppInventory : IBuddyInstalledApps
{
    public Task<IReadOnlyList<BuddyInstalledApp>> GetSnapshotAsync(CancellationToken ct)
        => Task.Run(() => Enumerate(ct), ct);

    private static IReadOnlyList<BuddyInstalledApp> Enumerate(CancellationToken ct)
    {
        var apps = new List<BuddyInstalledApp>();
        // Один и тот же AUMID/путь встречается в AppsFolder неоднократно
        // (пользовательское + общее меню Пуск, документальные ярлыки) — дедуп
        // по AppId, иначе app-ambiguous стреляет на дубликатах.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var shellType = Type.GetTypeFromProgID("Shell.Application")
            ?? throw new InvalidOperationException("Windows Shell is unavailable.");
        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            dynamic folder = shell.NameSpace("shell:AppsFolder")
                ?? throw new InvalidOperationException("Windows AppsFolder is unavailable.");
            try
            {
                dynamic items = folder.Items();
                try
                {
                    int count = items.Count;
                    for (int i = 0; i < count; ++i)
                    {
                        ct.ThrowIfCancellationRequested();
                        dynamic? item;
                        try { item = items.Item(i); }
                        catch (COMException) { continue; }
                        if (item is null) continue;
                        try
                        {
                            // Per-item защита: отдельные элементы AppsFolder могут
                            // не иметь Path/Name или бросать COMException — не
                            // должны рушить весь снимок (раньше один битый ярлык
                            // убивал discovery целиком → app-discovery-unavailable).
                            string? id;
                            string? name;
                            try
                            {
                                id = (string?)item.Path;
                                name = (string?)item.Name;
                            }
                            catch (Exception ex) when (ex is COMException
                                or InvalidCastException or MissingMemberException)
                            {
                                continue;
                            }
                            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;
                            if (!seen.Add(id)) continue;
                            int bang = id.IndexOf('!');
                            apps.Add(new BuddyInstalledApp(name, id, bang > 0, bang > 0 ? id[..bang] : null));
                        }
                        finally { Marshal.ReleaseComObject((object)item); }
                    }
                }
                finally { Marshal.ReleaseComObject((object)items); }
            }
            finally { Marshal.ReleaseComObject((object)folder); }
        }
        catch (COMException ex) { throw new InvalidOperationException("Windows could not enumerate AppsFolder.", ex); }
        finally { Marshal.ReleaseComObject((object)shell); }
        return apps;
    }
}
