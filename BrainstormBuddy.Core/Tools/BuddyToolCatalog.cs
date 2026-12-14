using BrainstormBuddy.Services;

namespace BrainstormBuddy.Tools;

/// <summary>Единый каталог инструментов процесса. Thread-safe регистрация/lookup.</summary>
public sealed class BuddyToolCatalog : IBuddyToolCatalog
{
    private readonly object _gate = new();
    private readonly List<IBuddyTool> _tools = new();
    private readonly Dictionary<string, IBuddyTool> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly LoggingService? _log;

    public BuddyToolCatalog(LoggingService? log = null)
    {
        _log = log;
    }

    public IReadOnlyList<IBuddyTool> All
    {
        get { lock (_gate) return _tools.ToArray(); }
    }

    public void Register(IBuddyTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        lock (_gate)
        {
            var d = tool.Descriptor;
            if (_byName.ContainsKey(d.Name) || _byName.ContainsKey(d.StableId))
            {
                _log?.Warn($"BuddyToolCatalog: duplicate tool '{d.Name}'/'{d.StableId}' — keeping first", "Tools");
                return;
            }
            _tools.Add(tool);
            _byName[d.Name] = tool;
            _byName[d.StableId] = tool;
        }
    }

    public bool TryGet(string nameOrStableId, out IBuddyTool? tool)
    {
        lock (_gate) return _byName.TryGetValue(nameOrStableId, out tool);
    }

    public IReadOnlyList<IBuddyTool> VisibleFor(BuddyToolActor actor, BuddyToolScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        lock (_gate)
            return _tools.Where(t => scope.Allows(t.Descriptor.Group)
                && (t is not IBuddyActorTool specific || specific.Actor == actor)
                // Выключенные переключаемые инструменты не объявляются модели
                // и не попадают в capability-промпт (BB-082 desktop-control).
                && (t is not IBuddySwitchableTool sw || sw.IsEnabledNow)).ToArray();
    }
}
