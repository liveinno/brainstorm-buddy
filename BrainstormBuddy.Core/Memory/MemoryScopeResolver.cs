namespace BrainstormBuddy.Memory;

using Spaces;

/// <summary>
/// Резолв «личности/сферы» из атрибутов директив и JSON-экстракции
/// (<c>person="…"</c> / <c>space="…"</c>) в памятные сущности.
/// Правила (спека 2.59 «метаданные извлечения»):
/// - СФЕРА ОБЯЗАТЕЛЬНА и НЕЗАВИСИМА от человека: факт о человеке живёт в сфере
///   встречи/пространства, а связь с человеком — ортогональная колонка
///   <see cref="MemoryItem.PersonId"/>. Иначе person-факты выпадают из
///   пространства (утечка/потеря сферы) и ломают потоковый контекст.
/// - person: человек ИЗВЕСТЕН (имя из транскрипта, сопоставимое с разделом
///   «Люди» через <see cref="PersonNameNormalizer"/> — без name-specific
///   эвристик) → <see cref="MemoryItem.PersonId"/>.
///   Неизвестное, но явно названное имя → создаём карточку человека
///   (<see cref="IMemoryStore.UpsertPerson"/>), чтобы привязка не терялась;
///   дальнейшее обогащение карточки — PeopleAutoSyncService.
/// - space: точное или регистронезависимое совпадение имени пространства
///   (<see cref="IMemoryStore.ListProjects"/>) → <see cref="MemoryScopeType.Project"/>.
///   Неизвестную сферу НЕ создаём (сферы — пользовательские/системные сущности,
///   LLM не должна их плодить) — атрибут молча игнорируется.
/// - фолбэк: scope Meeting при заданной встрече; если у встречи проставлен
///   ProjectId — факт живёт в сфере этой встречи (<see cref="MemoryScopeType.Project"/>),
/// - фолбэк факта: space → проект встречи → смысловая инференция сферы по тексту
///   (тот же детерминированный скоринг Слоя 1, что у SpaceRouterService/
///   MemoryAutoRouterService — имя, AutoMatchRules, доменные семена, люди) →
///   активное пространство треда → общая сфера-резерв (первая системная
///   life_area, иначе первое не-изолированное пространство) → Global ТОЛЬКО
///   если в сторе нет ни одного пространства. Scope Meeting НЕ назначается
///   факту: встреча без ProjectId не даёт потокового контекста, а «сфера
///   обязательна» (#20). Provenance SourceMeetingId сохраняется в любом случае.
/// </summary>
public static class MemoryScopeResolver
{
    /// <summary>Полный резолв пары атрибутов: сфера (scope) И человек (personId)
    /// независимо друг от друга. Sphere: space → meeting.project → инференция по
    /// тексту → активное пространство → общая сфера-резерв → global (только
    /// когда в сторе нет ни одного пространства).</summary>
    /// <param name="inferText">Текст факта для смысловой инференции сферы
    /// (используется только когда space-атрибут и проект встречи не дали сферу);
    /// null — шаг инференции пропускается.</param>
    /// <param name="activeProjectId">Пространство активного треда
    /// (MemoryConfig.ActiveProjectId) — фолбэк после инференции.</param>
    public static MemoryScopeResolution Resolve(IMemoryStore store,
        string? person, string? space, long? meetingId,
        string? inferText = null, long? activeProjectId = null)
        => new(ResolveScope(store, space, meetingId, inferText, activeProjectId),
               ResolvePerson(store, person));

    /// <summary>Сфера директивной записи БЕЗ учёта person: space → meeting/project →
    /// инференция по тексту → activeProjectId → общая сфера-резерв → global
    /// (только при пустом сторе). Scope Meeting для фактов
    /// не возвращается (#20): у факта всегда устойчивая сфера. Person здесь
    /// намеренно не участвует — привязка к человеку идёт через
    /// <see cref="MemoryItem.PersonId"/> (ResolvePerson).</summary>
    /// <param name="inferText">Текст факта для смысловой инференции сферы (см. Resolve).</param>
    /// <param name="activeProjectId">Пространство активного треда (см. Resolve).</param>
    public static (MemoryScopeType Type, long? Id) ResolveScope(
        IMemoryStore store, string? space, long? meetingId,
        string? inferText = null, long? activeProjectId = null)
    {
        var spaceId = ResolveSpace(store, space);
        if (spaceId != null) return (MemoryScopeType.Project, spaceId);

        // Сфера встречи: стабильный контекст треда (факт останется видимым
        // в пространстве, из которого велась встреча).
        var meetingProjectId = MeetingProjectId(store, meetingId);
        if (meetingProjectId is > 0) return (MemoryScopeType.Project, meetingProjectId);

        // Смысловая инференция: встреча без проекта — выбираем сферу тем же
        // лексическим скорингом, что Слой 1 авто-роутера (SpaceRouterService):
        // имя пространства, выученные AutoMatchRules, доменные семена, люди.
        // Изолированные пространства — вне авто-выбора (NDA hard boundary).
        var inferred = InferSpaceId(store, inferText);
        if (inferred is > 0) return (MemoryScopeType.Project, inferred);

        // Активное пространство треда (настройка памяти): последний явный
        // пользовательский контекст — лучше, чем безликий Global.
        if (activeProjectId is > 0) return (MemoryScopeType.Project, activeProjectId);

        // Общая сфера (#20): сфера у факта ОБЯЗАТЕЛЬНА, Global — недопустимый
        // ответ, пока в сторе есть хоть одно пригодное пространство. Канонический
        // резерв — первая системная сфера жизни в порядке SystemLifeAreas.All
        // (крайний резерв обязательной сферы); иначе — первое
        // не-изолированное не-архивное пространство. Только совсем пустой стор
        // (без единого пространства) отдаёт Global — резолвить не во что.
        var fallbackId = DefaultSpaceId(store);
        if (fallbackId != null) return (MemoryScopeType.Project, fallbackId);
        return (MemoryScopeType.Global, null);
    }

    /// <summary>Общая сфера-резерв для фактов без сигнала (#20): первая системная
    /// life_area в каноническом порядке <see cref="SystemLifeAreas.All"/>, иначе
    /// любое не-изолированное не-архивное пространство; null — пространств нет.
    /// Изолированные пространства исключаются — их контекст не должен
    /// поглощать чужие факты (hard boundary).</summary>
    internal static long? DefaultSpaceId(IMemoryStore store)
    {
        try
        {
            var projects = store.ListProjects();
            if (projects.Count == 0) return null;
            foreach (var area in SystemLifeAreas.All)
            {
                var sys = projects.FirstOrDefault(p => !p.IsIsolated && !p.Archived
                    && SystemLifeAreas.IsSystemAreaName(p.Name)
                    && string.Equals(p.Name, area, StringComparison.OrdinalIgnoreCase));
                if (sys != null) return sys.Id;
            }
            var any = projects.FirstOrDefault(p => !p.IsIsolated && !p.Archived);
            return any?.Id;
        }
        catch { return null; }
    }
    /// <summary>Проект встречи без scope-атрибутов: id проекта встречи или null.
    /// Meeting как scope для новых фактов не возвращается (#20) — метод оставлен
    /// для сущностей, которым meeting-scope легален (саммари/служебные записи).</summary>
    public static (MemoryScopeType Type, long? Id) MeetingScope(IMemoryStore store, long? meetingId)
    {
        if (meetingId == null) return (MemoryScopeType.Global, null);
        try
        {
            var projectId = store.GetMeeting(meetingId.Value)?.ProjectId;
            if (projectId is > 0) return (MemoryScopeType.Project, projectId);
        }
        catch { /* стор без meetings — просто scope Meeting */ }
        return (MemoryScopeType.Meeting, meetingId);
    }

    /// <summary>id человека по имени из директивы/запроса; null — имя пустое.
    /// Совпадение — каноническое сравнение имён (фолд кириллицы/латиницы,
    /// отсечение глагольных хвостов и ярлыков секций) без привязки к конкретным
    /// именам. Неизвестное названное имя → создаём запись и возвращаем её id;
    /// заголовок («Доходы», «Решение Yesenia Romanova») карточку НЕ создаёт —
    /// каноническая часть («Yesenia Romanova») резолвится, голый ярлык → null.
    /// Используется и для фильтра memory_search(person="…") — там карточку
    /// создавать не нужно, см. <see cref="FindPerson"/>.</summary>
    public static long? ResolvePerson(IMemoryStore store, string? person)
    {
        var raw = (person ?? "").Trim();
        if (raw.Length == 0) return null;
        // Авто-пути записи: имя приводится к канону — заголовки секций и
        // глагольные хвосты не плодят карточки (PeopleAutoSyncService.Canonicalize).
        var name = PeopleAutoSyncService.Canonicalize(raw);
        var found = FindPerson(store, name ?? raw);
        if (found != null) return found;
        if (name == null) return null; // голый заголовок/мусор — не человек
        try
        {
            return store.UpsertPerson(new MemoryPerson { Name = name });
        }
        catch { return null; }
    }

    /// <summary>Только поиск существующей карточки по имени (без создания):
    /// для фильтров поиска — запрос по человеку не должен плодить пустые карточки.</summary>
    public static long? FindPerson(IMemoryStore store, string? person)
    {
        var raw = (person ?? "").Trim();
        if (raw.Length == 0) return null;
        // Ищем по канону; при не-каноническом запросе — по сырому написанию,
        // чтобы ручные карточки с необычными именами оставались находимыми.
        var name = PeopleAutoSyncService.Canonicalize(raw) ?? raw;
        try
        {
            foreach (var p in store.ListPeople())
            {
                if (PersonNameNormalizer.SamePersonName(name, p.Name))
                    return p.Id;
            }
        }
        catch { }
        return null;
    }

    /// <summary>id пространства по имени из директивы; null — пустое/не найдено.
    /// Сферы не создаём: «life_area» и пользовательские проекты — осознанные
    /// сущности, авто-плодить их из текста LLM нельзя.</summary>
    public static long? ResolveSpace(IMemoryStore store, string? space)
    {
        var name = (space ?? "").Trim();
        if (name.Length == 0) return null;
        try
        {
            return store.ListProjects(includeArchived: true)
                .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                ?.Id;
        }
        catch { return null; }
    }

    /// <summary>id проекта встречи (её стабильная сфера); null — без встречи/без проекта.
    /// Не возвращает scope Meeting: фактам требуется устойчивая сфера (#20).</summary>
    private static long? MeetingProjectId(IMemoryStore store, long? meetingId)
    {
        if (meetingId == null) return null;
        try { return store.GetMeeting(meetingId.Value)?.ProjectId; }
        catch { return null; } // стор без meetings — сфера определится ниже по цепочке
    }

    /// <summary>
    /// Смысловая инференция сферы: тот же детерминированный лексический скоринг,
    /// что Layer 1 авто-роутера (<see cref="SpaceTextScoring"/>): имя пространства,
    /// выученные AutoMatchRules, доменные семена, имена людей пространства
    /// (legacy person-scope). Те же пороги, что у SpaceRouterService —
    /// единая настройка маршрутизации. IsIsolated-проекты не участвуют:
    /// их контекст не должен «вытягивать» чужие факты (hard boundary).
    /// </summary>
    private static long? InferSpaceId(IMemoryStore store, string? inferText)
    {
        var text = (inferText ?? "").Trim();
        if (text.Length == 0) return null;
        try
        {
            List<MemoryProject> projects;
            try { projects = store.ListProjects().Where(p => !p.IsIsolated).ToList(); }
            catch { projects = store.ListProjects().ToList(); }
            if (projects.Count == 0) return null;
            var tokens = SpaceTextScoring.InformativeTokens(text);
            if (tokens.Count == 0) return null;

            List<MemoryPerson> people;
            try { people = store.ListPeople().ToList(); }
            catch { people = new List<MemoryPerson>(); }

            var bestId = -1L;
            var best = -1e9;
            var second = -1e9;
            foreach (var p in projects)
            {
                double score = 0.0;
                var rules = SpaceTextScoring.ParseRules(p.AutoMatchRulesJson);

                // Веса — копия Слоя 1 SpaceRouterService (без эмбеддингов):
                // единая формула маршрутизации текста → пространство.
                var nameTokens = SpaceTextScoring.Tokenize(p.Name);
                var nameHits = nameTokens.Count(nt => tokens.Any(t => SpaceTextScoring.TokenMatches(t, nt)));
                if (nameHits > 0) score += 0.35 * nameHits;

                var kwHits = SpaceTextScoring.CountKeywordHits(tokens, rules.Keywords);
                if (kwHits > 0) score += Math.Min(3, kwHits) * 0.30;
                var negHits = SpaceTextScoring.CountKeywordHits(tokens, rules.NegativeKeywords);
                if (negHits > 0) score -= Math.Min(3, negHits) * 0.35;

                var seeds = SpaceTextScoring.DomainSeedsFor(p);
                if (seeds != null)
                {
                    var seedHits = SpaceTextScoring.CountKeywordHits(tokens, seeds);
                    if (seedHits > 0) score += 0.50 + Math.Min(3, seedHits - 1) * 0.14;
                }

                var descHits = SpaceTextScoring.CountKeywordHits(tokens,
                    SpaceTextScoring.InformativeTokens(p.Description));
                if (descHits > 0) score += Math.Min(2, descHits) * 0.12;
                var playbookHits = SpaceTextScoring.CountKeywordHits(tokens,
                    SpaceTextScoring.InformativeTokens(p.PlaybookMarkdown));
                if (playbookHits > 0) score += Math.Min(2, playbookHits) * 0.08;

                // Люди: имена из правил + персоны, привязанные к пространству
                // (PersonIds) или упомянувшие его в заметке — как в роутере.
                var peopleHits = SpaceTextScoring.CountKeywordHits(tokens, rules.PeopleNames);
                foreach (var person in people)
                {
                    var pNameTokens = SpaceTextScoring.Tokenize(person.Name);
                    var nameMentioned = pNameTokens.Count > 0 &&
                        pNameTokens.All(nt => tokens.Any(t => SpaceTextScoring.TokenMatches(t, nt)));
                    if (!nameMentioned) continue;
                    var linked = rules.PersonIds.Contains(person.Id)
                        || (!string.IsNullOrWhiteSpace(person.Notes)
                            && person.Notes.Contains(p.Name, StringComparison.OrdinalIgnoreCase));
                    if (linked) peopleHits++;
                }
                if (peopleHits > 0) score += Math.Min(3, peopleHits) * 0.15;

                if (score > best + 1e-9) { second = best; best = score; bestId = p.Id; }
                else if (score > second + 1e-9) { second = score; }
            }
            if (bestId < 0) return null;
            return best >= SpaceRouterService.SwitchConfidence &&
                   best - second >= SpaceRouterService.SwitchMargin
                ? bestId
                : null;
        }
        catch { return null; }
    }
}

/// <summary>Результат резолва метаданных: сфера факта + независимая связь с человеком.</summary>
public sealed record MemoryScopeResolution(
    (MemoryScopeType Type, long? Id) Scope,
    long? PersonId);
