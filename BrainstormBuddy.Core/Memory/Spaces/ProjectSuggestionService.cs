using BrainstormBuddy.Services;

namespace BrainstormBuddy.Memory.Spaces;

/// <summary>Мягкое предложение выделить новый проект из накопившейся темы.</summary>
public sealed record ProjectSuggestion(
    /// <summary>Предлагаемое имя (доминантный ключевой токен кластера).</summary>
    string SuggestedName,
    /// <summary>Сфера-родитель (life_area), если кластер живёт внутри сферы;
    /// null — кластер глобальный.</summary>
    long? ParentAreaId,
    /// <summary>Сколько артефактов (тредов + фактов) поддерживает тему.</summary>
    int EvidenceCount,
    /// <summary>Примеры заголовков тредов/фактов для карточки.</summary>
    IReadOnlyList<string> SampleTitles);

/// <summary>
/// Детектор накопившейся темы (BB-083 §2.2, plan Этап B.3): ищет повторяющиеся
/// неразмеченные кластеры — ≥3 треда (тред засчитывается только с ≥10
/// осмысленных сообщений) ИЛИ ≥8 фактов, объединённых общим
/// не-generic ключевым словом/сущностью — и возвращает мягкие предложения
/// для карточек в MemoryCenterWindow. Ничего не создаёт автоматически и не
/// показывает попапов.
/// </summary>
public sealed class ProjectSuggestionService
{
    private const int MinThreads = 3;
    private const int MinItems = 8;
    /// <summary>Тред — доказательство темы только с реальным контекстом: ≥10
    /// осмысленных (непустых) сообщений. Пара коротких чатов с общим словом в
    /// заголовке карточку проекта не оправдывает.</summary>
    private const int MinThreadMessages = 10;
    private const int MaxSuggestions = 5;
    private const int MaxSamples = 4;

    /// <summary>Слишком общие токены: кластер вокруг них не информативен
    /// («работа» — это сама сфера, а не проект).</summary>
    private static readonly HashSet<string> GenericTokens = new(StringComparer.Ordinal)
    {
        "работа", "проект", "задача", "вопрос", "ответ", "встреча", "созвон",
        "деньги", "финансы", "здоровье", "семья", "еда", "дом", "идея",
        "обучение", "курс", "разговор", "обсуждение", "информация", "данные",
        "новый", "новая", "новое", "старый", "хорошо", "плохо", "сейчас",
        "потом", "завтра", "сегодня", "вчера", "файл", "текст", "пример",
        // Участники и механика самого чата — кластер «Пользователь» не проект.
        "пользователь", "пользователя", "пользователю", "пользователем",
        "ассистент", "модель", "агент", "бадди", "buddy", "secret", "секрет",
        "omni", "омни", "чат", "тред", "сообщение", "сообщения",
        "привет", "спасибо", "пожалуйста",
        "нужно", "можно", "сделать", "проверить", "найти", "показать", "сказать",
        "user", "assistant", "model", "agent", "message", "thread", "chat",
        "system", "prompt", "промпт",
    };

    private readonly IMemoryStore _store;
    private readonly LoggingService? _log;

    public ProjectSuggestionService(IMemoryStore store, LoggingService? log = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _log = log;
    }

    /// <summary>
    /// Сканирует неразмеченные треды (ProjectId == null) и факты Global/сфер
    /// на повторяющиеся ключевые токены. Возвращает предложения, отсортированные
    /// по силе доказательств. Изолированные пространства не участвуют.
    /// </summary>
    public Task<IReadOnlyList<ProjectSuggestion>> SuggestAsync(
        CancellationToken ct = default)
    {
        var suggestions = new List<ProjectSuggestion>();
        var projects = _store.ListProjects();
        var lifeAreas = projects.Where(p => p.IsLifeArea).ToList();
        var projectNameTokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in projects)
            foreach (var t in SpaceTextScoring.Tokenize(p.Name))
                projectNameTokens.Add(t);

        // Группа «тред»: треды без проекта и с ≥MinThreadMessages осмысленными
        // сообщениями, сгруппированные по общему токену заголовка.
        var threads = _store.ListMeetings(limit: 500)
            .Where(m => m.ProjectId is null && !string.IsNullOrWhiteSpace(m.Title)
                && MeaningfulSegmentCount(m.Id) >= MinThreadMessages)
            .ToList();

        // Кластеризация по ключевым токенам: token → (threads, items, areaId).
        var tokenThreads = new Dictionary<string, List<MemoryMeeting>>(StringComparer.Ordinal);
        foreach (var m in threads)
        {
            foreach (var tok in KeyTokens(m.Title))
                if (tokenThreads.TryGetValue(tok, out var l)) l.Add(m);
                else tokenThreads[tok] = new List<MemoryMeeting> { m };
        }

        // Кластеризация фактов по токенам; факт в сфере наследует её как parent.
        var tokenItems = new Dictionary<string, (List<MemoryItem> Items, Dictionary<long, int> AreaVotes)>
            (StringComparer.Ordinal);
        var items = _store.ListItems(limit: 3000)
            .Where(i => i.Status == MemoryItemStatus.Active
                && !string.IsNullOrWhiteSpace(i.Content))
            .ToList();
        var isolatedIds = projects.Where(p => p.IsIsolated).Select(p => p.Id)
                                  .ToHashSet();
        foreach (var it in items)
        {
            // Факты уже привязанного к НЕ-life_area проекту — тема размечена.
            if (it.ScopeType == MemoryScopeType.Project && it.ScopeId is { } pid)
            {
                if (isolatedIds.Contains(pid)) continue;
                var proj = projects.FirstOrDefault(p => p.Id == pid);
                if (proj != null && !proj.IsLifeArea) continue; // уже в проекте
            }
            foreach (var tok in KeyTokens(it.Content))
            {
                if (!tokenItems.TryGetValue(tok, out var slot))
                    tokenItems[tok] = slot = (new List<MemoryItem>(), new Dictionary<long, int>());
                slot.Items.Add(it);
                if (it.ScopeType == MemoryScopeType.Project && it.ScopeId is { } aid
                    && lifeAreas.Any(a => a.Id == aid))
                    slot.AreaVotes[aid] = slot.AreaVotes.GetValueOrDefault(aid) + 1;
            }
        }

        // Скоринг кандидатов: токен, покрытый ≥3 тредами ИЛИ ≥8 фактами.
        var candidates = new List<(string Token, int Evidence,
            List<MemoryMeeting> Threads, List<MemoryItem> Items, long? AreaId)>();
        var coveredTokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (tok, l) in tokenThreads)
            if (l.Count >= MinThreads && !projectNameTokens.Contains(tok))
                candidates.Add((tok, l.Count, l, new List<MemoryItem>(), null));
        foreach (var (tok, (items2, areaVotes)) in tokenItems)
        {
            if (items2.Count < MinItems || projectNameTokens.Contains(tok)) continue;
            var merged = candidates.FirstOrDefault(c => c.Token == tok);
            var areaId = areaVotes.Count > 0
                ? areaVotes.OrderByDescending(kv => kv.Value).First().Key
                : (long?)null;
            candidates.Add((tok, items2.Count, merged.Threads ?? new List<MemoryMeeting>(),
                items2, areaId));
        }

        foreach (var cand in candidates
                     .OrderByDescending(c => c.Evidence)
                     .ThenBy(c => c.Token))
        {
            ct.ThrowIfCancellationRequested();
            if (suggestions.Count >= MaxSuggestions) break;
            // Не плодим пересекающиеся кластеры: «андроид» и «андроида» —
            // один токен-кластер (стем-проверка).
            if (coveredTokens.Any(t => SpaceTextScoring.TokenMatches(t, cand.Token)))
                continue;
            coveredTokens.Add(cand.Token);
            var samples = cand.Threads.Select(m => m.Title)
                .Concat(cand.Items.Select(i =>
                    i.Content.Length > 80 ? i.Content[..80] : i.Content))
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Take(MaxSamples).ToList();
            suggestions.Add(new ProjectSuggestion(
                Capitalize(cand.Token), cand.AreaId, cand.Evidence, samples));
        }
        return Task.FromResult<IReadOnlyList<ProjectSuggestion>>(suggestions);
    }

    /// <summary>Осмысленные сообщения треда — сегменты с непустым текстом
    /// (пустые сегменты — технический шум, а не контекст темы).</summary>
    private int MeaningfulSegmentCount(long meetingId) =>
        _store.GetSegments(meetingId).Count(s => !string.IsNullOrWhiteSpace(s.Text));

    /// <summary>Ключевые токены текста: информативные, не generic, длина ≥ 4
    /// (короткие слова шумят кластеры).</summary>
    private static IEnumerable<string> KeyTokens(string text) =>
        SpaceTextScoring.InformativeTokens(text)
            .Where(t => t.Length >= 4 && !GenericTokens.Contains(t))
            .Distinct(StringComparer.Ordinal);

    private static string Capitalize(string s) =>
        s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
