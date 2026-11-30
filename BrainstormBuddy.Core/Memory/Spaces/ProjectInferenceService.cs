using BrainstormBuddy.Services;

namespace BrainstormBuddy.Memory.Spaces;

/// <summary>Результат предвыбора пространства до звонка.</summary>
public sealed record SpaceInferenceResult(
    /// <summary>Пространство-кандидат; null — «Без проекта (Авто)».</summary>
    long? ProjectId,
    double Confidence,
    /// <summary>Что сработало: window-title | people | schedule | last-activity.</summary>
    string Reason);

/// <summary>
/// Предвыбор пространства перед звонком/тредом (BB-083 §2.2, plan Этап B.2):
/// лестница сигналов с убывающим весом —
///   1) заголовок активного окна/встречи ↔ имена/keywords/WindowTitles проектов;
///   2) участники (имена людей ↔ связи пространств);
///   3) расписание: та же встреча в этот день недели и час (±30 мин) в истории;
///   4) последнее активное неизолированное пространство (&lt;24 ч);
///   5) фолбэк: null («Без проекта (Авто)»).
/// Изолированные (NDA) пространства из автопредвыбора исключены.
/// </summary>
public sealed class ProjectInferenceService
{
    /// <summary>«Последний активный» живёт в предложении сутки.</summary>
    private static readonly TimeSpan LastActivityWindow = TimeSpan.FromHours(24);
    /// <summary>Расписание «то же время»: ±30 минут как в плане.</summary>
    private static readonly TimeSpan ScheduleSlack = TimeSpan.FromMinutes(30);
    /// <summary>Сколько недель истории сканируем для расписания.</summary>
    private const int ScheduleLookbackWeeks = 4;

    private readonly IMemoryStore _store;
    private readonly LoggingService? _log;

    public ProjectInferenceService(IMemoryStore store, LoggingService? log = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _log = log;
    }

    /// <summary>
    /// Инференс по контексту начала звонка.
    /// <paramref name="windowTitle"/> — заголовок активного окна
    /// (Zoom/Teams/Meet/Telegram), может быть null;
    /// <paramref name="participants"/> — имена/учётки участников (может быть пусто);
    /// <paramref name="whenLocal"/> — локальное время старта (для расписания).
    /// </summary>
    public async Task<SpaceInferenceResult> InferAsync(
        string? windowTitle = null,
        IReadOnlyList<string>? participants = null,
        DateTime? whenLocal = null,
        CancellationToken ct = default)
    {
        var spaces = _store.ListProjects()
            .Where(p => !p.IsIsolated && !p.Archived).ToList();
        if (spaces.Count == 0)
            return new SpaceInferenceResult(null, 0.0, "no-spaces");

        // 1) Заголовок окна ↔ имя/keywords/window_titles пространства.
        if (!string.IsNullOrWhiteSpace(windowTitle))
        {
            var titleTokens = SpaceTextScoring.InformativeTokens(windowTitle);
            var best = (Project: (MemoryProject?)null, Score: 0.0);
            foreach (var p in spaces)
            {
                double score = 0.0;
                var rules = SpaceTextScoring.ParseRules(p.AutoMatchRulesJson);
                var nameHits = SpaceTextScoring.Tokenize(p.Name)
                    .Count(nt => titleTokens.Any(t => SpaceTextScoring.TokenMatches(t, nt)));
                score += nameHits * 0.6;
                score += SpaceTextScoring.CountKeywordHits(titleTokens, rules.Keywords) * 0.3;
                score += SpaceTextScoring.CountKeywordHits(titleTokens, rules.WindowTitles) * 0.4;
                // Прямое вхождение имени проекта в заголовок — сильный сигнал.
                if (p.Name.Length >= 4 && windowTitle.Contains(p.Name,
                        StringComparison.OrdinalIgnoreCase))
                    score += 0.5;
                if (score > best.Score) best = (p, score);
            }
            if (best.Project != null && best.Score >= 0.6)
                return new SpaceInferenceResult(best.Project.Id,
                    Math.Min(best.Score, 0.95), $"window-title→{best.Project.Name}");
        }

        // 2) Участники ↔ связанные персоны (по именам из правил и заметкам).
        if (participants is { Count: > 0 })
        {
            var people = _store.ListPeople();
            var votes = new Dictionary<long, (MemoryProject P, int Hits)>();
            foreach (var raw in participants)
            {
                var name = raw?.Trim();
                if (string.IsNullOrEmpty(name)) continue;
                var matchedPeople = people.Where(person =>
                        SpaceTextScoring.Tokenize(person.Name).Count > 0
                        && SpaceTextScoring.Tokenize(person.Name).All(nt =>
                            SpaceTextScoring.Tokenize(name).Any(t =>
                                SpaceTextScoring.TokenMatches(t, nt)))
                        || person.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                // Имя участника прямо в правилах пространства.
                foreach (var p in spaces)
                {
                    var rules = SpaceTextScoring.ParseRules(p.AutoMatchRulesJson);
                    var inRules = rules.PeopleNames.Any(pn =>
                            pn.Equals(name, StringComparison.OrdinalIgnoreCase))
                        || matchedPeople.Any(mp => rules.PersonIds.Contains(mp.Id))
                        || matchedPeople.Any(mp =>
                            rules.PeopleNames.Any(pn =>
                                pn.Equals(mp.Name, StringComparison.OrdinalIgnoreCase)));
                    // Персона упоминает проект в заметках — мягкая связь.
                    var inNotes = matchedPeople.Any(mp =>
                        !string.IsNullOrWhiteSpace(mp.Notes)
                        && mp.Notes.Contains(p.Name, StringComparison.OrdinalIgnoreCase));
                    if (!inRules && !inNotes) continue;
                    var hit = inRules ? 2 : 1;
                    if (votes.TryGetValue(p.Id, out var v)) votes[p.Id] = (v.P, v.Hits + hit);
                    else votes[p.Id] = (p, hit);
                }
            }
            if (votes.Count > 0)
            {
                var top = votes.Values.OrderByDescending(v => v.Hits).First();
                return new SpaceInferenceResult(top.P.Id,
                    Math.Min(0.55 + top.Hits * 0.1, 0.9), $"people→{top.P.Name}");
            }
        }

        // 3) Расписание: встреча того же проекта в этот день недели и час
        //    (±30 мин) за последние ~4 недели.
        var when = whenLocal ?? DateTime.Now;
        {
            var sinceUtc = DateTime.UtcNow - TimeSpan.FromDays(7 * ScheduleLookbackWeeks);
            var meetings = _store.ListMeetings(limit: 400)
                .Where(m => m.ProjectId.HasValue && m.StartedAtUtc >= sinceUtc)
                .ToList();
            var votes = new Dictionary<long, int>();
            foreach (var m in meetings)
            {
                // StartedAtUtc хранится UTC — расписание считаем по локальному
                // времени встречи (ToLocalTime), как его видел пользователь.
                var local = m.StartedAtUtc.ToLocalTime();
                if (local.DayOfWeek != when.DayOfWeek) continue;
                var delta = Math.Abs((local.TimeOfDay - when.TimeOfDay).TotalMinutes);
                if (delta <= ScheduleSlack.TotalMinutes && m.ProjectId is { } pid
                    && spaces.Any(s => s.Id == pid))
                    votes[pid] = votes.GetValueOrDefault(pid) + 1;
            }
            if (votes.Count > 0)
            {
                var top = votes.OrderByDescending(kv => kv.Value).First();
                var p = spaces.First(s => s.Id == top.Key);
                return new SpaceInferenceResult(p.Id,
                    Math.Min(0.5 + top.Value * 0.1, 0.8), $"schedule→{p.Name}");
            }
        }

        // 4) Последнее активное неизолированное пространство (<24 ч).
        var recent = spaces
            .Where(p => p.LastActivityUtc.HasValue
                && DateTime.UtcNow - p.LastActivityUtc.Value <= LastActivityWindow)
            .OrderByDescending(p => p.LastActivityUtc)
            .FirstOrDefault();
        if (recent != null)
            return new SpaceInferenceResult(recent.Id, 0.4, $"last-activity→{recent.Name}");

        // 5) Фолбэк.
        return new SpaceInferenceResult(null, 0.0, "no-signal");
    }
}
