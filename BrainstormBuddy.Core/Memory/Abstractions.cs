namespace BrainstormBuddy.Memory;

/// <summary>
/// Единая точка записи/чтения memory.db (SQLite source of truth). Все методы
/// потокобезопасны реализацией (одна SqliteConnection + lock). Миграции —
/// идемпотентный Migrate() с schema_version.
/// </summary>
public interface IMemoryStore : IDisposable
{
    /// <summary>Монотонный счётчик мутаций item/embedding-данных — для кэшей recall.</summary>
    long DataRevision { get; }
    string DbPath { get; }
    bool FtsAvailable { get; }                 // false → SearchFts падает в LIKE-fallback
    void Migrate();                            // идемпотентно

    // meetings / segments
    long UpsertMeeting(MemoryMeeting m);
    MemoryMeeting? GetMeeting(long id);
    List<MemoryMeeting> ListMeetings(int limit = 200, long? projectId = null,
        bool completedOnly = false, bool excludeIsolated = false);
    long AppendSegment(MemorySegment s);       // seq = max(seq)+1
    List<MemorySegment> GetSegments(long meetingId);

    /// <summary>
    /// Авто-титул + саммари встречи (voice stage 1, §4.4): summary пишется всегда,
    /// title — только когда новый титул не пустой, а текущий — placeholder ИЛИ
    /// generic автотитул (<see cref="MemoryMeetingTitleHelper.IsPlaceholderTitle"/>,
    /// <see cref="MemoryMeetingTitleHelper.IsGenericThreadTitle"/>); ручной титул
    /// пользователя не затирается. Дефолт — через Get/Upsert; SqliteMemoryStore
    /// делает точечный UPDATE. Возвращает false, если встречи нет.
    /// </summary>
    bool UpdateMeetingTitleAndSummary(long meetingId, string? title, string? summary)
    {
        var m = GetMeeting(meetingId);
        if (m == null) return false;
        var t = (title ?? "").Trim();
        if (t.Length > 0 && (MemoryMeetingTitleHelper.IsPlaceholderTitle(m.Title)
                             || MemoryMeetingTitleHelper.IsGenericThreadTitle(m.Title)))
            m.Title = t;
        var s = (summary ?? "").Trim();
        if (s.Length > 0) m.Summary = s;
        UpsertMeeting(m);
        return true;
    }

    // items
    long InsertItem(MemoryItem it);
    void UpdateItem(MemoryItem it);
    MemoryItem? GetItem(long id);
    List<MemoryItem> ListItems(MemoryScopeType? scope = null, long? scopeId = null,
        MemoryItemStatus? status = null, int limit = 500, long? personId = null);
    void SetStatus(long id, MemoryItemStatus st, long? supersededBy = null);
    void HardDeleteItem(long id);

    // projects / people / tags
    long UpsertProject(MemoryProject p);
    List<MemoryProject> ListProjects(bool includeArchived = false);
    long UpsertPerson(MemoryPerson p);
    List<MemoryPerson> ListPeople();
    void AddTag(long itemId, string tag);
    List<string> GetTags(long itemId);

    // ---------------- BB-083 Spaces / Threads (default impl — через sync API;
    // SqliteMemoryStore переопределяет точечными UPDATE-ами) ----------------

    /// <summary>
    /// Гарантирует наличие 6 системных сфер жизни (<see cref="Spaces.SystemLifeAreas"/>).
    /// Идемпотентно: сопоставление по имени регистронезависимо — существующий
    /// пользовательский проект «Здоровье» повышается до life_area+system, а не
    /// дублируется. Безопасно вызывать при каждом старте.
    /// </summary>
    Task EnsureSystemLifeAreasAsync(CancellationToken ct = default)
    {
        var existing = ListProjects(includeArchived: true);
        var now = DateTime.UtcNow;
        foreach (var name in Spaces.SystemLifeAreas.All)
        {
            var p = existing.FirstOrDefault(x =>
                string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (p == null)
            {
                UpsertProject(new MemoryProject
                {
                    Name = name, Kind = "life_area", IsSystemArea = true,
                    CreatedAtUtc = now, LastActivityUtc = now,
                });
            }
            else if (!p.IsSystemArea || !p.IsLifeArea)
            {
                p.Kind = "life_area";
                p.IsSystemArea = true;
                UpsertProject(p);
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>Пространство по id (null — не найдено).</summary>
    Task<MemoryProject?> GetProjectByIdAsync(long projectId, CancellationToken ct = default)
        => Task.FromResult(ListProjects(includeArchived: true)
            .FirstOrDefault(p => p.Id == projectId));

    /// <summary>Полное обновление карточки пространства (Playbook, WorkspacePath,
    /// IsIsolated, сценарий/allowlist и пр.).</summary>
    Task UpdateProjectAsync(MemoryProject project, CancellationToken ct = default)
    {
        UpsertProject(project);
        return Task.CompletedTask;
    }

    /// <summary>Проставить время последней активности пространства
    /// (сортировка/авто-архивация); utc == null → DateTime.UtcNow.</summary>
    Task TouchProjectActivityAsync(long projectId, DateTime? utc = null,
        CancellationToken ct = default)
    {
        var p = ListProjects(includeArchived: true).FirstOrDefault(x => x.Id == projectId);
        if (p == null) return Task.CompletedTask;
        p.LastActivityUtc = utc ?? DateTime.UtcNow;
        UpsertProject(p);
        return Task.CompletedTask;
    }

    /// <summary>Тред/встреча по id (null — не найдено).</summary>
    Task<MemoryMeeting?> GetMeetingByIdAsync(long meetingId, CancellationToken ct = default)
        => Task.FromResult(GetMeeting(meetingId));

    /// <summary>
    /// Список тредов (mem_meeting) с фильтрами: projectId == null — все
    /// пространства; threadKind ("chat"|"meeting") — по типу. Свежие сверху.
    /// </summary>
    Task<IReadOnlyList<MemoryMeeting>> ListThreadsAsync(long? projectId = null,
        string? threadKind = null, int limit = 50, CancellationToken ct = default)
    {
        IEnumerable<MemoryMeeting> q = ListMeetings(limit: int.MaxValue);
        if (projectId.HasValue) q = q.Where(m => m.ProjectId == projectId.Value);
        if (!string.IsNullOrEmpty(threadKind))
            q = q.Where(m => string.Equals(m.ThreadKind, threadKind,
                StringComparison.OrdinalIgnoreCase));
        return Task.FromResult<IReadOnlyList<MemoryMeeting>>(q.Take(limit).ToList());
    }

    /// <summary>
    /// Точечный апдейт метаданных треда; null-параметр = «не менять»
    /// (projectId обновляется только когда передан — перенос в пространство).
    /// </summary>
    Task UpdateMeetingThreadMetaAsync(long meetingId, long? projectId,
        string? threadKind, string? pinnedGoalMarkdown, long? parentThreadId,
        string? spaceRoutingMode, CancellationToken ct = default)
    {
        var m = GetMeeting(meetingId);
        if (m == null) return Task.CompletedTask;
        if (projectId.HasValue) m.ProjectId = projectId.Value;
        if (threadKind != null) m.ThreadKind = threadKind;
        if (pinnedGoalMarkdown != null) m.PinnedGoalMarkdown = pinnedGoalMarkdown;
        if (parentThreadId.HasValue) m.ParentThreadId = parentThreadId.Value;
        if (spaceRoutingMode != null) m.SpaceRoutingMode = spaceRoutingMode;
        UpsertMeeting(m);
        return Task.CompletedTask;
    }

    // FTS + embeddings
    List<(MemoryItem Item, double FtsScore)> SearchFts(string query, int limit = 50);
    void SaveEmbedding(long itemId, float[] vec, string model);
    List<(long ItemId, float[] Vec, string Model)> LoadEmbeddings();


    /// <summary>Числа тредов по пространствам для меню чипа — та же выборка, что
    /// история встреч: mem_meeting с НЕпустым journal_path (тред имеет журнал),
    /// сгруппированные по project_id. Архивные входят — история их показывает.
    /// ByProject: только реальные project_id; GeneralCount: треды «Общего чата»
    /// (project_id IS NULL) отдельно — Dictionary не держит null-ключ.</summary>
    Task<(IReadOnlyDictionary<long, int> ByProject, int GeneralCount)>
        CountThreadsBySpaceAsync(CancellationToken ct = default);

    /// <summary>Один проход по тредам для меню чипа (2.61.0): видимый тред =
    /// mem_meeting с журналом, суЩествующим на диске (File.Exists — грузить
    /// «призрак» нельзя). projectId — строгое сравнение (null = ТОЛЬКО «Общий
    /// чат», в отличие от ListThreadsAsync где null = все). Лимит применяется
    /// ПОСЛЕ проверки журнала — ghost'ы не вытесняют валидные треды.
    /// Возвращает и счётчики пространств, и топ spaceLimit тредов сферы —
    /// второй File.Exists-проход по одним строкам не нужен.</summary>
    Task<(IReadOnlyDictionary<long, int> ByProject, int GeneralCount,
          IReadOnlyList<MemoryMeeting> SpaceThreads)>
        ListVisibleSpaceThreadsAsync(long? projectId, int spaceLimit = 10,
            CancellationToken ct = default);
    // jobs (persisted, переживают рестарт)
    long EnqueueJob(string kind, string payloadJson = "");
    List<MemoryJob> ListJobs(string? status = null, int limit = 100);
    MemoryJob? ClaimJob(TimeSpan staleAfter);  // pending|stale-running → running
    void FinishJob(long id, string? error = null);
    void RequeueStale(TimeSpan staleAfter);
    void RetryJob(long id);                    // failed|running → pending, attempts=0, run_after=NULL
    int DeleteJobsByStatus(string status);     // например "failed" — массовая зачистка
    void DeleteProject(long id);               // проект + его scope-items; meetings теряют ссылку
    void DeletePerson(long id);                // персона + её scope-items

    // maintenance
    void DeleteMeeting(long id, bool deleteDerivedItems, bool deleteSegments);
    int PurgeSegmentsOlderThan(DateTime beforeUtc);
    MemoryStats GetStats();
}

/// <summary>Провайдер эмбеддингов. Disabled → EmbedAsync возвращает null.</summary>
public interface IMemoryEmbeddingProvider
{
    string Name { get; }
    /// <summary>
    /// Тег vector-space для сохранённых эмбеддингов: провайдер+модель+фингерпринт.
    /// SaveEmbedding пишет его, recall/consolidator/embed-job фильтруют по нему —
    /// смена embedding-модели не смешивает старые и новые векторы (reindex через
    /// embed-джобу). Дефолт = Name: провайдерам без версионирования ничего не надо.
    /// </summary>
    string EmbeddingTag => Name;
    bool IsAvailable { get; }
    Task<float[]?> EmbedAsync(string text, bool isQuery, CancellationToken ct);
    /// <summary>
    /// Пакетный эмбеддинг: дефолт — последовательный EmbedAsync; реализации с
    /// дорогим lifecycle (lazy-load ONNX) переопределяют, чтобы держать модель
    /// один раз на весь батч (важно для режима MemorySaver).
    /// </summary>
    async Task<float[]?[]> EmbedBatchAsync(IReadOnlyList<string> texts, bool isQuery,
        CancellationToken ct)
    {
        var result = new float[]?[texts.Count];
        for (int i = 0; i < texts.Count; i++)
            result[i] = await EmbedAsync(texts[i], isQuery, ct).ConfigureAwait(false);
        return result;
    }
}

/// <summary>Гибридный ранкер: FTS + vector + scope + recency + importance + status.</summary>
public interface IMemoryRanker
{
    List<MemoryRecallHit> Rank(MemoryRecallQuery q,
        List<(MemoryItem Item, double FtsScore)> fts,
        List<(MemoryItem Item, double VecScore)> vec);
}

/// <summary>Recall для assistant/Ask Memory/Pre-call Brief.</summary>
public interface IMemoryRecallService
{
    Task<List<MemoryRecallHit>> RecallAsync(MemoryRecallQuery q, CancellationToken ct,
        Action<Recall.MemoryRecallTrace>? trace = null);
    Task<List<MemoryRecallHit>> RecallCrossSpaceAsync(MemoryRecallQuery q, CancellationToken ct,
        IReadOnlyList<long>? additionalProjectIds = null, long? activeProjectId = null,
        Action<Recall.MemoryRecallTrace>? trace = null);
    /// <summary>&lt;memory_context&gt;…&lt;/memory_context&gt; блок, уложенный в токен-бюджет.</summary>
    string BuildContextBlock(List<MemoryRecallHit> hits, int maxTokens);
}

/// <summary>Memory LLM: саммари + извлечение структурированных items. Никогда не блокирует live.</summary>
public interface IMemoryExtractionService
{
    Task<MemoryExtractionResult> ExtractAsync(MemoryMeeting m,
        List<MemorySegment> segs, CancellationToken ct);

    /// <summary>
    /// Один компактный LLM-вызов «только title+summary» (voice stage 1, §4.4):
    /// без извлечения фактов — для встреч SaveMode=off / ReviewMode=manual.
    /// Дефолт — полный прогон ExtractAsync с отброшенными кандидатами;
    /// MemoryExtractor реализует укороченным промптом одним запросом.
    /// </summary>
    async Task<MemoryExtractionResult> ExtractSummaryAndTitleOnlyAsync(long meetingId,
        IReadOnlyList<MemorySegment> segs, CancellationToken ct)
    {
        var full = await ExtractAsync(
            new MemoryMeeting { Id = meetingId }, new List<MemorySegment>(segs), ct)
            .ConfigureAwait(false);
        return new MemoryExtractionResult(full.Summary, new List<MemoryItem>(), full.Error, full.Title);
    }
}

/// <summary>Дедупликация и supersession: решить, что insert/supersede/confirm.</summary>
public interface IMemoryConsolidator
{
    Task<ConsolidationPlan> PlanAsync(List<MemoryItem> candidates,
        IMemoryStore store, CancellationToken ct);
    /// <summary>Применить план к store (insert/supersede/confirm; идемпотентно при retry).</summary>
    Task ApplyAsync(ConsolidationPlan plan, IMemoryStore store);
}
