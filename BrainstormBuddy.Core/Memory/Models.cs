namespace BrainstormBuddy.Memory;

/// <summary>Скоуп памяти: Global / Project / Person / Meeting.</summary>
public enum MemoryScopeType { Global, Project, Person, Meeting }

/// <summary>Типы долговременных memory items (минимальный набор по спеке).</summary>
public enum MemoryItemType
{
    Decision, ActionItem, Fact, Preference, Constraint, Deadline,
    OpenQuestion, Risk, Idea, Correction, PersonFact, ProjectFact
}

/// <summary>Lifecycle: Pending → Active → (Superseded | Invalidated). Hard delete — отдельная операция.</summary>
public enum MemoryItemStatus { Pending, Active, Superseded, Invalidated }

/// <summary>Режим сохранения встречи.</summary>
public enum MemorySaveMode { Off, SummaryOnly, SmartMemory, FullArchive }

/// <summary>Ревью извлечённых memories перед записью.</summary>
public enum MemoryReviewMode { Automatic, Review, Manual }

/// <summary>Проект — лёгкая группировка встреч/фактов. BB-083: единая сущность
/// «Пространство» (Space): life_area — системная сфера жизни, project — обычный
/// пользовательский проект. Новые поля имеют безопасные дефолты, старые
/// вызывающие коды не меняются (миграция v4 добавляет колонки с DEFAULT).</summary>
public sealed class MemoryProject
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public bool Archived { get; set; }

    /// <summary>"life_area" — системная сфера жизни; "project" — обычный проект.</summary>
    public string Kind { get; set; } = "project";
    /// <summary>Одна из 6 встроенных сфер жизни (seed миграции v4); не удаляется.</summary>
    public bool IsSystemArea { get; set; }
    /// <summary>Опциональная локальная рабочая папка пространства.</summary>
    public string? WorkspacePath { get; set; }
    /// <summary>Правила ассистента этого пространства (внутренний AGENTS.md);
    /// инжектируется в промпт как &lt;space_playbook&gt;.</summary>
    public string PlaybookMarkdown { get; set; } = "";
    /// <summary>Сценарий работы по умолчанию при входе в пространство.</summary>
    public string? DefaultScenarioId { get; set; }
    /// <summary>Пресет и ограничения инструментов (JSON SpaceToolPolicy).</summary>
    public string? ToolAllowlistJson { get; set; }
    /// <summary>Выученные правила автосопоставления пространству (JSON).</summary>
    public string AutoMatchRulesJson { get; set; } = "";
    /// <summary>NDA-изоляция: авто-роутер никогда не заходит внутрь/наружу.</summary>
    public bool IsIsolated { get; set; }
    /// <summary>Последняя активность (сортировка, авто-архивация).</summary>
    public DateTime? LastActivityUtc { get; set; }

    /// <summary>Системная сфера жизни (регистронезависимо по Kind).</summary>
    public bool IsLifeArea => string.Equals(Kind, "life_area", StringComparison.OrdinalIgnoreCase);

    public override string ToString() => Name;
}

/// <summary>Персона — только ручные алиасы (S1→«Иван» per-meeting), без биометрии.</summary>
public sealed class MemoryPerson
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Notes { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public override string ToString() => Name;
}

/// <summary>Встреча = сессия звонка ИЛИ чат-тред (BB-083: единая сущность
/// «Тред» — вторую БД чатов не строим). Подпитывается из MeetingTranscriptStore
/// (jsonl); ParentThreadId связывает «сжатый в чистый тред» наследником.</summary>
public sealed class MemoryMeeting
{
    public long Id { get; set; }
    public string Title { get; set; } = "";
    public long? ProjectId { get; set; }
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EndedAtUtc { get; set; }
    public string MemoryMode { get; set; } = "smart";      // off|summary|smart|full
    public bool UseMemory { get; set; }                  // читать прошлую память в этом звонке
    public bool WriteMemory { get; set; }                // записывать эту встречу
    public string Summary { get; set; } = "";
    public string JournalPath { get; set; } = "";        // meetings/<id>.jsonl из MeetingTranscriptStore
    public string Agenda { get; set; } = "";             // повестка из Pre-call Brief → <memory_context>

    /// <summary>"chat" — обычный чат-тред; "meeting" — сессия звонка.</summary>
    public string ThreadKind { get; set; } = "meeting";
    /// <summary>Закреплённая «Цель треда» (1–3 строки markdown): подклеивается в
    /// системный контекст каждого запроса как &lt;thread_goal&gt;.</summary>
    public string PinnedGoalMarkdown { get; set; } = "";
    /// <summary>Тред-родитель после Compact Handoff («свежий старт»); старый тред
    /// остаётся в архиве.</summary>
    public long? ParentThreadId { get; set; }
    /// <summary>"auto" — авто-роутер пространств; "pinned" — пользователь закрепил
    /// пространство вручную, авто-прыжки отключены.</summary>
    public string SpaceRoutingMode { get; set; } = "auto";
}

/// <summary>Долговременный факт с temporal validity и provenance.</summary>
public sealed class MemoryItem
{
    public long Id { get; set; }
    public MemoryScopeType ScopeType { get; set; } = MemoryScopeType.Global;
    public long? ScopeId { get; set; }                   // null для Global
    // Связь «факт О человеке» — ОРТОГОНАЛЬНА сфере (2.59): person-факт живёт
    // в пространстве встречи/указанной сфере, а PersonId — кросс-сферный фильтр
    // (memory_search person="…", карточка человека). Легаси scope=Person
    // мигрирован сюда (schema v5).
    public long? PersonId { get; set; }
    public MemoryItemType Type { get; set; } = MemoryItemType.Fact;
    public string Content { get; set; } = "";
    public double Importance { get; set; } = 0.5;        // 0..1
    public double Confidence { get; set; } = 0.5;        // 0..1
    public bool Pinned { get; set; }
    public MemoryItemStatus Status { get; set; } = MemoryItemStatus.Active;
    public DateTime ValidFromUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ValidUntilUtc { get; set; }         // null = актуален
    public long? SupersededById { get; set; }
    // Provenance — обязателен для extracted items
    public long? SourceMeetingId { get; set; }
    public long? SourceSegmentId { get; set; }
    public long? SourceStartMs { get; set; }
    public long? SourceEndMs { get; set; }
    public string? Speaker { get; set; }
    // Provenance источника-документа (чат-вложения): заполняется при извлечении
    // фактов из прикреплённого файла (AttachmentFactExtractor). NULL у обычных фактов.
    public string? SourceDocumentId { get; set; }
    public string? SourceDocName { get; set; }
    public string? SourceDocSha256 { get; set; }
    public string? SourceAnchor { get; set; }
    // Provenance входящего внешнего источника (Telegram голосовое/файл и пр.):
    // структурированный блок «Тип:/Файл:/Путь:/Отправитель:/…». NULL у обычных фактов.
    public string? SourceQuote { get; set; }
    public string Source { get; set; } = "extraction";   // extraction|user|user-edited
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastConfirmedAtUtc { get; set; }
}

/// <summary>Сегмент транскрипта встречи (зеркало jsonl-реплик + timing).</summary>
public sealed class MemorySegment
{
    public long Id { get; set; }
    public long MeetingId { get; set; }
    public long Seq { get; set; }
    public string Role { get; set; } = "";               // question|user|answer
    public string Text { get; set; } = "";
    public string? Speaker { get; set; }                 // "S1" — внутри встречи
    public long? StartMs { get; set; }
    public long? EndMs { get; set; }
    public DateTime TsUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Фоновая задача memory-пайплайна (переживает рестарт).</summary>
public sealed class MemoryJob
{
    public long Id { get; set; }
    public string Kind { get; set; } = "";               // extract|summarize_meeting|embed|retention|reembed
    public string PayloadJson { get; set; } = "";
    public string Status { get; set; } = "pending";      // pending|running|completed|failed
    public int Attempts { get; set; }
    public DateTime? RunAfterUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
    public string? Error { get; set; }
}

/// <summary>Один hit из recall с объяснением (почему достали).</summary>
public sealed record MemoryRecallHit(MemoryItem Item, double Score, string Why = "");

/// <summary>Параметры recall-запроса.</summary>
public sealed record MemoryRecallQuery(
    string Text,
    MemoryScopeType? Scope = null,
    long? ScopeId = null,
    long? MeetingId = null,
    int MaxItems = 8,
    int MaxTokens = 2000,
    bool IncludeSuperseded = false,
    bool IncludeHistorical = false,
    // Явный поиск инструментом (memory_search): пользователь/модель запросили
    // выборку шире авто-подборки, поэтому лимит фактов не режем настройкой
    // RecallMaxItems. Авто-recall оставляет флаг false.
    bool ExplicitSearch = false,
    // Кросс-сферный фильтр «факты о человеке» (memory_search person="…"):
    // при заданном PersonId ограничивает выдачу и делает person-факты видимыми
    // из любой сферы (они никогда NDA-bound).
    long? PersonId = null,
    // Контекст треда (host): подмешивать person-факты (PersonId-колонка и
    // легаси scope=Person) поверх scope-фильтра — иначе вопрос о человеке внутри
    // проекта даёт fts0 и модель галлюцинирует.
    bool IncludePersons = false,
    // Контекст треда (host): подмешивать общую сферу Global поверх конкретного
    // scope — универсальные факты не привязаны к пространству.
    bool IncludeGlobal = false);

/// <summary>Сводка для диагностики/health.</summary>
public sealed record MemoryStats(
    long Meetings, long Items, long Active, long Superseded,
    long PendingJobs, long DbBytes, bool FtsAvailable);

/// <summary>Результат extraction: саммари + кандидаты. Title — авто-название
/// встречи (Stage 1 voice, §4.4): модель возвращает его в том же JSON; пусто,
/// если промпт/ответ без title.</summary>
public sealed record MemoryExtractionResult(
    string Summary, List<MemoryItem> Candidates, string? Error, string Title = "");

/// <summary>План консолидации: что вставить / что заменить / что подтвердить.</summary>
public sealed record ConsolidationPlan(
    List<MemoryItem> Insert,
    List<(long ExistingId, MemoryItem NewItem)> Supersede,
    List<long> ConfirmIds);

/// <summary>
/// Распознавание дефолтного авто-названия встречи («Встреча 2026-11-16 20:45» /
/// «Meeting 2026-11-16 20:45»), созданного при старте. Авто-титул (§4.4 voice
/// stage 1) переписывает ТОЛЬКО placeholder — ручной титул пользователя никогда
/// не затирается.
/// </summary>
public static class MemoryMeetingTitleHelper
{
    /// <summary>
    /// Пустой/дефолтный титул → true: «Встреча …», «Meeting …», «Новая встреча…»
    /// / «New meeting…» с любыми датой/временем в хвосте (название формируется из
    /// DateTime.Now на старте встречи). Отдельные слова без даты тоже считаются
    /// placeholder'ами («Встреча», «Meeting»).
    /// </summary>
    public static bool IsPlaceholderTitle(string? title)
    {
        var t = (title ?? "").Trim();
        if (t.Length == 0) return true;
        return t.StartsWith("Встреча", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("Meeting", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("Новая встреча", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("New meeting", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Нормализация авто-титула: trim, схлопывание пробелов, снятие обрамляющих
    /// кавычек/маркеров, срез до ~7 слов (модель может превысить 3-7 слов).
    /// Пусто → "" (вызывающий сам решает, ставить placeholder или нет).
    /// </summary>
    public static string SanitizeTitle(string? title, int maxWords = 7)

    {
        var t = (title ?? "").Trim().Trim('"', '«', '»', '“', '”', '\'', '.', '—', '-');
        var words = t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        t = words.Length > maxWords ? string.Join(' ', words[..maxWords]) : string.Join(' ', words);
        return t;
    }

    /// <summary>Родовой (шаблонный) титул треда: «Тред 2026-11-29 14:00», «Новый тред»,
    /// «Thread …», «New thread» — семантики нет, LLM-титул должен его заменить.
    /// Контентный титул, НАЧИНАЮЩИЙСЯ со слова «Тред …» («Тред для обсуждения
    /// бюджета»), не считается шаблонным: суффикс после слова должен быть датой/
    /// временем/номером или пустым.</summary>
    public static bool IsGenericThreadTitle(string? title)
    {
        var t = (title ?? "").Trim();
        if (t.Length == 0) return true;
        foreach (var head in new[] { "новый тред", "new thread" })
            if (t.Equals(head, StringComparison.OrdinalIgnoreCase))
                return true;
        foreach (var head in new[] { "тред", "thread" })
        {
            if (!t.StartsWith(head, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = t.Substring(head.Length).TrimStart(' ', '-', '–', ':');
            if (rest.Length == 0) return true;
            // «Тред <дата/время/номер/…>» — родовой; «Тред <слово>» — контентный.
            if (rest.StartsWith("#") || char.IsDigit(rest[0]) || rest.StartsWith("{0"))
                return true;
        }
        return false;
    }
}
