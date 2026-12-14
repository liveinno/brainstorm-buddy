using System.Text;
using BrainstormBuddy.Config;
using BrainstormBuddy.Memory;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Voice.Memory;

/// <summary>
/// Мгновенный стартовый пакет памяти для VoiceWindow (TZ stage 1, §4.4):
/// синхронное чтение SQLite-базы (одно соединение, lock внутри store) — без
/// async-контекста на UI-потоке. Содержит:
/// - активные memory-факты (Active), лимит VoiceConfig.StartupMemoryFactsCount;
/// - последние завершённые встречи (EndedAtUtc != null), лимит
///   VoiceConfig.StartupRecentMeetingsCount — дата, название, саммари;
/// - PendingSummaryMeetingId — id встречи, по которой ещё крутится
///   summarize_meeting/extract-джоба (саммари «в пути»);
/// - готовый форматированный markdown-блок для контекста Omni.
/// Пустая БД/выключенный тумблер → пустой пакет, никогда не бросает.
/// </summary>
public sealed class VoiceStartupMemoryPackBuilder : IVoiceStartupMemoryPackBuilder
{
    private const string LogCategory = "Voice";
    /// <summary>Грубая оценка токенов для EstimatedTokens (~4 символа на токен).</summary>
    private const int CharsPerToken = 4;

    private readonly IMemoryStore _store;
    private readonly Func<VoiceConfig> _cfgSource;
    private readonly LoggingService? _log;
    private readonly Func<long?>? _getActiveProjectId;

    public VoiceStartupMemoryPackBuilder(IMemoryStore store,
        Func<VoiceConfig> cfgSource, LoggingService? log = null,
        Func<long?>? getActiveProjectId = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _cfgSource = cfgSource ?? throw new ArgumentNullException(nameof(cfgSource));
        _log = log;
        _getActiveProjectId = getActiveProjectId;
    }

    /// <summary>
    /// Собрать пакет. <paramref name="excludeCurrentMeetingId"/> — текущая (ещё
    /// открытая) встреча: её саммари в стартовый контекст не нужно.
    /// Никогда не бросает: ошибки SQLite → пустой пакет + warn в лог.
    /// </summary>
    public VoiceStartupMemoryPack Build(long? excludeCurrentMeetingId = null) =>
        Build(excludeCurrentMeetingId, readThreadFacts: true, readMeetings: true);

    public VoiceStartupMemoryPack Build(long? excludeCurrentMeetingId, bool readThreadFacts, bool readMeetings)
    {
        try
        {
            var cfg = _cfgSource();
            if (!cfg.LoadStartupMemory || (!readThreadFacts && !readMeetings))
                return Empty();

            var factsCount = readThreadFacts ? Math.Clamp(cfg.StartupMemoryFactsCount, 0, 50) : 0;
            var meetingsCount = readMeetings ? Math.Clamp(cfg.StartupRecentMeetingsCount, 0, 20) : 0;

            var projectId = _getActiveProjectId?.Invoke();
            var visibleItems = factsCount == 0
                ? new List<MemoryItem>()
                : _store.ListItems(scope: MemoryScopeType.Global,
                    status: MemoryItemStatus.Active, limit: factsCount);
            if (factsCount > 0 && projectId is { } pid)
                visibleItems.AddRange(_store.ListItems(MemoryScopeType.Project, pid,
                    MemoryItemStatus.Active, factsCount));
            var selectedItems = visibleItems.Count == 0 ? visibleItems : visibleItems
                .Where(MemoryFactVisibility.ForTurn(_store, projectId))
                .OrderByDescending(i => i.UpdatedAtUtc).ThenByDescending(i => i.Id)
                .Take(factsCount).ToList();
            var facts = selectedItems.Select(i => new VoiceStartupFactEntry(
                i.Id, i.Type.ToString(), i.Content, i.UpdatedAtUtc)).ToList();

            // Встречи: только завершённые, без текущей (она ещё идёт).
            var meetings = meetingsCount == 0
                ? new List<VoiceStartupMeetingEntry>()
                : _store.ListMeetings(meetingsCount + 1, projectId, completedOnly: true,
                        excludeIsolated: projectId == null)
                    .Where(m => m.EndedAtUtc != null && m.Id != excludeCurrentMeetingId)
                    .Take(meetingsCount)
                    .Select(m => new VoiceStartupMeetingEntry(m.Id, m.StartedAtUtc, m.Title, m.Summary))
                    .ToList();

            // Имена берём только из видимой памяти, не из чужих сфер.
            var personIds = selectedItems.Where(i => i.PersonId.HasValue)
                .Select(i => i.PersonId!.Value).ToHashSet();
            List<string> people = new();
            try
            {
                if (personIds.Count > 0)
                    people = _store.ListPeople()
                        .Where(p => personIds.Contains(p.Id))
                        .Select(p => p.Name)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Take(30)
                        .ToList();
            }
            catch (Exception ex) { _log?.Debug($"people list failed: {ex.Message}", LogCategory); }

            var pending = meetingsCount > 0 ? FindPendingSummaryMeeting(excludeCurrentMeetingId, projectId) : null;
            var block = FormatBlock(facts, meetings, people, pending, readThreadFacts);

            return new VoiceStartupMemoryPack(
                facts, meetings, pending,
                block, EstimateTokens(block, cfg.ContextBudgetTokens));
        }
        catch (Exception ex)
        {
            _log?.Warn($"voice startup memory pack failed: {ex.Message}", LogCategory);
            return Empty();
        }
    }

    /// <summary>
    /// Встреча с незавершённым summarize_meeting/extract-прогоном: pending или
    /// running-джоба с {"meetingId": N} в payload. null → саммари нигде не крутится.
    /// </summary>
    private long? FindPendingSummaryMeeting(long? excludeCurrentMeetingId, long? projectId)
    {
        try
        {
            foreach (var status in new[] { "pending", "running" })
            {
                foreach (var job in _store.ListJobs(status))
                {
                    if (job.Kind is not ("summarize_meeting" or "extract")) continue;
                    var mid = ReadMeetingId(job.PayloadJson);
                    if (mid is > 0 && mid != excludeCurrentMeetingId)
                    {
                        var meeting = _store.GetMeeting(mid.Value);
                        if (meeting != null && (projectId is { } pid
                                ? meeting.ProjectId == pid
                                : meeting.ProjectId == null))
                            return mid;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _log?.Debug($"pending summary probe failed: {ex.Message}", LogCategory);
        }
        return null;
    }

    /// <summary>Вытащить meetingId из payload-JSON джобы без полной десериализации.</summary>
    private static long? ReadMeetingId(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(payloadJson);
            foreach (var p in doc.RootElement.EnumerateObject())
                if (string.Equals(p.Name, "meetingId", StringComparison.OrdinalIgnoreCase)
                    && p.Value.ValueKind == System.Text.Json.JsonValueKind.Number
                    && p.Value.TryGetInt64(out var id))
                    return id;
        }
        catch (System.Text.Json.JsonException) { }
        return null;
    }

    /// <summary>Markdown-блок для контекста Omni: факты + люди + последние встречи.</summary>
    private static string FormatBlock(List<VoiceStartupFactEntry> facts,
        List<VoiceStartupMeetingEntry> meetings, List<string> people, long? pendingMeetingId, bool readThreadFacts)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine("<voice_startup_memory>");
        if (facts.Count > 0)
        {
            sb.AppendLine("## Активные факты памяти");
            foreach (var f in facts)
                sb.Append("- [").Append(f.Type).Append("] ").AppendLine(f.Text);
            sb.AppendLine();
        }
        if (people.Count > 0)
        {
            // Имена — чтобы вопрос «что ты знаешь про …» не гадал:
            // memory_search принимает любую падежную/латинскую форму.
            sb.AppendLine("## Люди в памяти");
            sb.AppendLine(string.Join("; ", people));
            sb.AppendLine();
        }
        if (meetings.Count > 0)
        {
            sb.AppendLine("## Последние встречи");
            foreach (var m in meetings)
            {
                sb.Append("- ").Append(m.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))
                  .Append(" — ").Append(m.Title);
                if (pendingMeetingId == m.Id) sb.Append(" (саммари готовится)");
                sb.AppendLine();
                if (!string.IsNullOrWhiteSpace(m.Summary))
                    sb.Append("  ").AppendLine(m.Summary.Trim());
            }
        }
        if (facts.Count == 0 && meetings.Count == 0 && people.Count == 0)
            sb.AppendLine("(память пуста)");
        // BB-085: жёсткое правило — вопрос о человеке/событии/договорённости
        // всегда сначала в memory_search, имена не выдумывать и не подменять
        // на похожие слова.
        if (readThreadFacts)
        {
            sb.AppendLine("## Правило памяти");
            sb.AppendLine("На вопрос о сохранённом факте сначала вызови memory_search. " +
                "Не выдумывай имена. Если поиск пуст, проверь другое написание.");
        }
        sb.Append("</voice_startup_memory>");
        return sb.ToString();
    }

    private static int EstimateTokens(string block, int budgetTokens)
    {
        var est = block.Length / CharsPerToken;
        return budgetTokens > 0 ? Math.Min(est, budgetTokens) : est;
    }

    private static VoiceStartupMemoryPack Empty() =>
        new(new List<VoiceStartupFactEntry>(), new List<VoiceStartupMeetingEntry>(),
            null, "", 0);
}
