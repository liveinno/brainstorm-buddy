using System.Linq;
using System.IO;
using System.Text.Json;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Config;
using BrainstormBuddy.Memory.Extraction;
using BrainstormBuddy.Memory.Storage;
using BrainstormBuddy.Services;
using BrainstormBuddy.Transcription;
namespace BrainstormBuddy.Memory.Jobs;
/// <summary>
/// Стандартные handler'ы memory jobs. Возвращают null при успехе, строку ошибки —
/// при сбое. Строка с префиксом «fatal:» → джоба в failed СРАЗУ, без ретраев
/// (битый payload, встреча удалена — ретраи бессмысленны); остальные ошибки
/// worker ретраит с backoff до MaxAttempts.
/// kind'ы:
///   extract   {"meetingId":N} — саммари + extraction + consolidation для встречи
///   embed     {"itemIds":[...]} | {"meetingId":N} | {} — до-эмбед изменённых items
///   retention {}              — PurgeSegmentsOlderThan по TranscriptRetention
///   reembed   {}              — пересчитать все embeddings (смена embedding-модели)
/// </summary>
public sealed class MemoryJobHandlers
{
    private const string LogCategory = "Memory";
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IMemoryStore _store;
    private readonly MemoryConfig _cfg;
    private readonly IMemoryExtractionService? _extractor;
    private readonly IMemoryConsolidator? _consolidator;
    private readonly IMemoryEmbeddingProvider? _embedder;
    private readonly LoggingService? _log;
    private readonly CancellationToken _ct;
    /// <summary>Тумблер «Автосаммари и автоназвание» (voice stage 1, §4.4):
    /// читается на каждый прогон — live-подстройка настройки без рестарта worker'а.</summary>
    private readonly Func<bool>? _autoSummaryAndTitle;

    public MemoryJobHandlers(IMemoryStore store, MemoryConfig cfg,
        IMemoryExtractionService? extractor = null,
        IMemoryConsolidator? consolidator = null,
        IMemoryEmbeddingProvider? embedder = null,
        LoggingService? log = null,
        CancellationToken ct = default,
        Func<bool>? autoSummaryAndTitle = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
        _extractor = extractor;
        _consolidator = consolidator;
        _embedder = embedder;
        _log = log;
        _ct = ct;
        _autoSummaryAndTitle = autoSummaryAndTitle;
    }

    /// <summary>
    /// Колбэк после успешного extract-джоба (meetingId). Вызывается на потоке worker'а —
    /// подписчик (App) сам маршаллит на UI для показа MemoryReviewWindow в review-режиме.
    /// </summary>
    public Action<long>? ExtractionApplied { get; set; }

    /// <summary>
    /// Колбэк, когда title+summary встречи записаны в store (meetingId) — после
    /// extract-прогона (auto-режим) или summarize_meeting-джоба. Подписчик (voice
    /// pack builder / UI) может инвалидировать кэш стартового пакета.
    /// </summary>
    public event Action<long>? MeetingSummaryReady;

    /// <summary>
    /// Live-журнальный стор (MeetingTranscriptStore из App.MeetingJournal) —
    /// после записи авто-титула в mem_meetings продублируем его в sidecar
    /// .meta.json, чтобы окно истории (читающее журналы) показывало название.
    /// Подключается при интеграции: handlers.JournalTitleSink = app.MeetingJournal.
    /// </summary>
    public MeetingTranscriptStore? JournalTitleSink { get; set; }

    /// <summary>Опциональный LLM-клиент для people_sync-джобы: при наличии фоновый
    /// прогон красиво полирует авто-заметки; без него — локальный детерминированный
    /// режим (надёжен офлайн и без API-ключа).</summary>
    public IApiClient? PeopleLlmApi { get; set; }

    /// <summary>
    /// Продублировать авто-титул встречи в sidecar журнала (meetings/&lt;id&gt;.meta.json).
    /// Плейсхолдер («Встреча 2026-11-16 20:45») не пишем — фолбэк из первой реплики
    /// осмысленнее. Журнального стора в памяти может не быть (тесты) — тихий no-op.
    /// </summary>
    internal void PushJournalTitle(MemoryMeeting meeting, string? title)
    {
        try
        {
            if (JournalTitleSink == null || string.IsNullOrEmpty(meeting.JournalPath)
                || string.IsNullOrEmpty(title)
                || MemoryMeetingTitleHelper.IsPlaceholderTitle(title))
                return;
            var id = Path.GetFileNameWithoutExtension(meeting.JournalPath);
            if (id.Length > 0)
                JournalTitleSink.SetTitle(id, title);
        }
        catch (Exception ex) { _log?.Debug($"journal title sync: {ex.Message}", LogCategory); }
    }

    /// <summary>
    /// people_sync: автозаполнение раздела «Люди» из активных фактов
    /// (<see cref="PeopleAutoSyncService"/>). Локальный проход — после новых
    /// фактов (debounced enqueue); LLM-полировка — только если PeopleLlmApi
    /// подключён интеграцией.
    /// </summary>
    public async Task<string?> PeopleSyncAsync(MemoryJob job)
    {
        try
        {
            var svc = new PeopleAutoSyncService(PeopleLlmApi, _log);
            var res = PeopleLlmApi != null
                ? await svc.SyncFromMemoryWithLlmAsync(_store, _ct).ConfigureAwait(false)
                : await svc.SyncFromMemoryAsync(_store, _ct).ConfigureAwait(false);
            _log?.Info($"people_sync: created={res.Created} updated={res.Updated}", LogCategory);
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"people_sync: {ex.Message}"; }
    }

    /// <summary>Job kind для гарантированного автосаммари вне контура фактов.</summary>
    public const string SummarizeMeetingJobKind = "summarize_meeting";

    /// <summary>Текущее состояние тумблера автосаммари. Без источника — вкл.</summary>
    internal bool AutoSummaryAndTitle => _autoSummaryAndTitle?.Invoke() ?? true;

    /// <summary>
    /// Единая точка постановки post-meeting джоб (§4.4):
    /// - факты пишутся (WriteMemory && MemoryMode != off) и сегменты есть → extract;
    /// - extract выключен (SaveMode=off / ReviewMode=manual), но тумблер
    ///   автосаммари включён → summarize_meeting (только title+summary, без LLM-фактов).
    /// Вызывается из FinalizeMemoryMeeting при закрытии встречи/новой встрече/выходе.
    /// </summary>
    public static void EnqueueMeetingJobs(IMemoryStore store, MemoryMeeting m,
        MemoryConfig cfg, bool autoSummaryAndTitle)
    {
        if (store.GetSegments(m.Id).Count == 0) return;
        var writeFacts = m.WriteMemory &&
            !string.Equals(m.MemoryMode, "off", StringComparison.OrdinalIgnoreCase);
        var manualReview = cfg != null && string.Equals(cfg.ReviewMode, "manual",
            StringComparison.OrdinalIgnoreCase);
        var payload = MemoryJson.Serialize(new { meetingId = m.Id });
        if (writeFacts && !manualReview)
            EnqueueJobOnce(store, "extract", payload);
        else if (autoSummaryAndTitle)
            EnqueueJobOnce(store, SummarizeMeetingJobKind, payload);
    }

    /// <summary>Enqueue без дубля: повторная финализация того же треда
    /// (A/B/A-переключения, открытие уже загруженного треда) не плодит вторую
    /// pending/running-джобу с тем же kind+payload.</summary>
    private static void EnqueueJobOnce(IMemoryStore store, string kind, string payloadJson)
    {
        try
        {
            var dup = store.ListJobs("pending", 200)
                .Concat(store.ListJobs("running", 200))
                .Any(j => string.Equals(j.Kind, kind, StringComparison.OrdinalIgnoreCase)
                          && string.Equals(j.PayloadJson, payloadJson, StringComparison.Ordinal));
            if (dup) return;
        }
        catch { /* листинг недоступен — лучше лишняя джоба, чем пропущенная */ }
        store.EnqueueJob(kind, payloadJson);
    }

    /// <summary>Готовый dispatch-словарь для <see cref="MemoryJobWorker"/>.</summary>
    public IReadOnlyDictionary<string, Func<MemoryJob, Task<string?>>> CreateHandlers() =>
        new Dictionary<string, Func<MemoryJob, Task<string?>>>(StringComparer.OrdinalIgnoreCase)
        {
            ["extract"] = ExtractAsync,
            [SummarizeMeetingJobKind] = SummarizeMeetingAsync,
            ["embed"] = EmbedAsync,
            ["retention"] = RetentionAsync,
            ["reembed"] = ReembedAsync,
            [PeopleAutoSyncService.JobKind] = PeopleSyncAsync,
        };

    /// <summary>
    /// extract: meeting+segments из store → extractor → consolidator.PlanAsync →
    /// применить план (insert/supersede/confirm) → meeting.Summary через UpsertMeeting.
    /// </summary>
    public async Task<string?> ExtractAsync(MemoryJob job)
    {
        ExtractPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<ExtractPayload>(
                string.IsNullOrWhiteSpace(job.PayloadJson) ? "{}" : job.PayloadJson, JsonOpts);
        }
        catch (JsonException ex)
        {
            return $"fatal: extract payload json: {ex.Message}";
        }
        if (payload?.MeetingId is not > 0)
            return "fatal: extract payload: missing meetingId";

        var meeting = _store.GetMeeting(payload.MeetingId.Value);
        if (meeting == null)
            return $"fatal: meeting {payload.MeetingId.Value} not found";

        // Manual-режим: автоматическая экстракция выключена (джоба могла остаться
        // в очереди от прошлой сессии/до смены настройки) — пропускаем до вызова LLM.
        if (string.Equals(_cfg.ReviewMode, "manual", StringComparison.OrdinalIgnoreCase))
        {
            _log?.Info($"extract meeting {meeting.Id}: skipped (review mode = manual)", LogCategory);
            return null;
        }

        var segments = _store.GetSegments(meeting.Id);

        // Пустая встреча (ни одной реплики) — LLM-вызов бессмысленен: джоба
        // завершается успехом, а не ретрами до failed из-за «пустого транскрипта».
        if (segments.Count == 0)
        {
            _log?.Info($"extract meeting {meeting.Id}: no segments — skipped", LogCategory);
            return null;
        }


        if (_extractor == null)
            return "extraction service unavailable";

        MemoryExtractionResult result;
        try
        {
            result = await _extractor.ExtractAsync(meeting, segments, _ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Отмена — не «extract: …»-ошибка и не ретрай: worker сам вернёт
            // джобу в pending по ct; пробрасываем, чтобы не засорять лог
            // и не жечь backoff на штатном shutdown.
            throw;
        }
        catch (Exception ex)
        {
            return $"extract: {ex.Message}";
        }
        if (result.Error != null)
        {
            // «Пустой транскрипт» — content-кейс, не ошибка: успех без ретраев.
            // Сегменты есть, но после чистки (пустые/[screen]-only) текста нет.
            if (string.Equals(result.Error, MemoryExtractor.EmptyTranscriptError, StringComparison.Ordinal))
            {
                _log?.Info($"extract meeting {meeting.Id}: пустой транскрипт — done без LLM", LogCategory);
                return null;
            }
            // «fatal: …» из extraction = детерминированный контент-провал (все части
            // транскрипта упёрлись в лимит ответа/нечитаемый JSON): ретрай джобы
            // повторит ровно те же запросы — пробрасываем префикс как есть, worker
            // закроет джобу сразу (спека §6).
            if (result.Error.StartsWith("fatal:", StringComparison.OrdinalIgnoreCase))
            {
                _log?.Warn($"extract meeting {meeting.Id}: {result.Error["fatal:".Length..].TrimStart()}", LogCategory);
                return result.Error;
            }
            return $"extract: {result.Error}";
        }

        if (_consolidator == null)
            return "consolidator unavailable";

        ConsolidationPlan plan;
        try
        {
            plan = await _consolidator.PlanAsync(result.Candidates, _store, _ct)
                .ConfigureAwait(false);
            ApplyPlan(plan, meeting.MemoryMode);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"consolidate: {ex.Message}";
        }

        if (AutoSummaryAndTitle)
        {
            // §4.4: title + summary одним точечным апдейтом; ручной титул не трогаем.
            _store.UpdateMeetingTitleAndSummary(meeting.Id, result.Title, result.Summary);
            // И в журнальный sidecar — окно истории читает .meta.json, не memory.db.
            PushJournalTitle(meeting, result.Title);
        }
        else if (result.Summary != meeting.Summary)
        {
            // Тумблер выключен — поведение как до §4.4: только summary.
            meeting.Summary = result.Summary;
            _store.UpsertMeeting(meeting);
        }
        _log?.Info($"extracted meeting {meeting.Id}: {plan.Insert.Count} new, " +
            $"{plan.Supersede.Count} superseded, {plan.ConfirmIds.Count} confirmed", LogCategory);
        // Только что появились активные факты → сразу ставим embed-доиндексацию
        // (спека §34): пустой payload = «всё без embedding текущего тега».
        try { _store.EnqueueJob("embed"); }
        catch (Exception ex) { _log?.Warn($"enqueue embed failed: {ex.Message}", LogCategory); }
        // Новые факты → актуализируем раздел «Люди» (debounced: повторные
        // extract-джобы подряд не плодят дубликаты people_sync).
        try { PeopleAutoSyncService.EnqueueDebounced(_store); }
        catch (Exception ex) { _log?.Warn($"enqueue people_sync failed: {ex.Message}", LogCategory); }
        try { ExtractionApplied?.Invoke(meeting.Id); }
        catch (Exception ex) { _log?.Warn($"extraction callback failed: {ex.Message}", LogCategory); }
        try { MeetingSummaryReady?.Invoke(meeting.Id); }
        catch (Exception ex) { _log?.Warn($"summary-ready callback failed: {ex.Message}", LogCategory); }
        return null;
    }

    /// <summary>
    /// summarize_meeting (§4.4): только title+summary через
    /// <see cref="IMemoryExtractionService.ExtractSummaryAndTitleOnlyAsync"/>,
    /// БЕЗ извлечения фактов и без consolidation. Для встреч SaveMode=off и
    /// ReviewMode=manual — тумблер автосаммари работает независимо от режима фактов.
    /// Пустая встреча / выключенный тумблер / удалённая встреча → тихий успех.
    /// </summary>
    public async Task<string?> SummarizeMeetingAsync(MemoryJob job)
    {
        ExtractPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<ExtractPayload>(
                string.IsNullOrWhiteSpace(job.PayloadJson) ? "{}" : job.PayloadJson, JsonOpts);
        }
        catch (JsonException ex)
        {
            return $"fatal: summarize payload json: {ex.Message}";
        }
        if (payload?.MeetingId is not > 0)
            return "fatal: summarize payload: missing meetingId";

        var meeting = _store.GetMeeting(payload.MeetingId.Value);
        if (meeting == null) return null; // встречу удалили — ретраить нечего

        var segments = _store.GetSegments(meeting.Id);
        if (segments.Count == 0)
        {
            _log?.Info($"summarize meeting {meeting.Id}: no segments — skipped", LogCategory);
            return null;
        }

        if (_extractor == null)
            return "extraction service unavailable";

        MemoryExtractionResult result;
        try
        {
            result = await _extractor.ExtractSummaryAndTitleOnlyAsync(
                meeting.Id, segments, _ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"summarize: {ex.Message}";
        }
        if (result.Error != null)
        {
            if (string.Equals(result.Error, MemoryExtractor.EmptyTranscriptError,
                StringComparison.Ordinal))
            {
                _log?.Info($"summarize meeting {meeting.Id}: пустой транскрипт — done без LLM", LogCategory);
                return null;
            }
            if (result.Error.StartsWith("fatal:", StringComparison.OrdinalIgnoreCase))
            {
                _log?.Warn($"summarize meeting {meeting.Id}: {result.Error["fatal:".Length..].TrimStart()}", LogCategory);
                return result.Error;
            }
            return $"summarize: {result.Error}";
        }

        var safeTitle = MemoryMeetingTitleHelper.SanitizeTitle(result.Title);
        _store.UpdateMeetingTitleAndSummary(meeting.Id, safeTitle, result.Summary);
        // И в журнальный sidecar — окно истории читает .meta.json, не memory.db.
        PushJournalTitle(meeting, safeTitle);
        _log?.Info($"summarized meeting {meeting.Id}: title='{safeTitle}', " +
            $"summary={result.Summary.Length} симв.", LogCategory);
        try { MeetingSummaryReady?.Invoke(meeting.Id); }
        catch (Exception ex) { _log?.Warn($"summary-ready callback failed: {ex.Message}", LogCategory); }
        return null;
    }

    /// <summary>
    /// SaveMode-гейт (спека MEMORY SAVE MODES): summary/summaryonly → только Decision/ActionItem
    /// (саммари встречи пишется отдельно в ExtractAsync), off → ничего,
    /// smart/full/неизвестный → всё. Сегменты — отдельная retention-политика, тут не трогаем.
    /// </summary>
    internal static bool ShouldKeepItem(MemoryItemType type, string? saveMode) =>
        saveMode?.ToLowerInvariant() switch
        {
            "off" => false,
            "summary" or "summaryonly" =>
                type is MemoryItemType.Decision or MemoryItemType.ActionItem,
            _ => true,
        };

    /// <summary>
    /// Применение ConsolidationPlan: insert новых, supersede старых, confirm.
    /// ReviewMode=review → новые items пишутся Pending и ждут MemoryReviewWindow;
    /// при отклонении pending-item окно возвращает superseded-оригинал в Active.
    /// </summary>
    private void ApplyPlan(ConsolidationPlan plan, string? saveMode)
    {
        var review = string.Equals(_cfg.ReviewMode, "review", StringComparison.OrdinalIgnoreCase);

        // Записываемый статус (#19): pending кандидата уважаем (review-режим
        // памяти); superseded/invalidated из JSON описывают СТАРУЮ версию факта —
        // для новой записи нормализуем в Active. ReviewMode="review" всё равно
        // перебивает на Pending.
        MemoryItemStatus WrittenStatus(MemoryItemStatus candidate) =>
            review || candidate == MemoryItemStatus.Pending
                ? MemoryItemStatus.Pending
                : MemoryItemStatus.Active;

        foreach (var it in plan.Insert)
        {
            if (!ShouldKeepItem(it.Type, saveMode)) continue;
            it.Status = WrittenStatus(it.Status);
            _store.InsertItem(it);
        }
        foreach (var (existingId, newItem) in plan.Supersede)
        {
            if (!ShouldKeepItem(newItem.Type, saveMode)) continue;
            newItem.Status = WrittenStatus(newItem.Status);
            _store.InsertItem(newItem);
            _store.SetStatus(existingId, MemoryItemStatus.Superseded, newItem.Id);
        }
        foreach (var id in plan.ConfirmIds)
        {
            var item = _store.GetItem(id);
            if (item == null) continue;
            item.LastConfirmedAtUtc = DateTime.UtcNow;
            item.UpdatedAtUtc = DateTime.UtcNow;
            _store.UpdateItem(item);
        }
    }

    /// <summary>
    /// retention: {} → PurgeSegmentsOlderThan(now − TranscriptRetention) +
    /// PurgeItemsOlderThan(now − MemoryRetention[Days]) — две независимые политики
    /// (спека RETENTION: transcript и extracted memory хранятся раздельно).
    /// never|forever → соответствующий purge пропускается.
    /// </summary>
    public Task<string?> RetentionAsync(MemoryJob job)
    {
        string? error = null;

        var segDays = RetentionDays(_cfg.TranscriptRetention);
        if (segDays == null)
        {
            _log?.Debug($"transcript retention '{_cfg.TranscriptRetention}' → skip purge", LogCategory);
        }
        else
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromDays(segDays.Value);
            try
            {
                var purged = _store.PurgeSegmentsOlderThan(cutoff);
                if (purged > 0)
                    _log?.Info($"retention: purged {purged} transcript segments older than {segDays.Value}d", LogCategory);
            }
            catch (Exception ex)
            {
                error = $"segment purge: {ex.Message}";
            }
        }

        var itemDays = ItemRetentionDays(_cfg.MemoryRetention, _cfg.MemoryRetentionDays);
        if (itemDays == null)
        {
            _log?.Debug($"memory retention '{_cfg.MemoryRetention}' → skip purge", LogCategory);
        }
        else if (_store is SqliteMemoryStore sqlite)
        {
            // PurgeItemsOlderThan — конкретный метод SqliteMemoryStore (интерфейс стабилен).
            var cutoff = DateTime.UtcNow - TimeSpan.FromDays(itemDays.Value);
            try
            {
                var purged = sqlite.PurgeItemsOlderThan(cutoff);
                if (purged > 0)
                    _log?.Info($"retention: purged {purged} memory items older than {itemDays.Value}d", LogCategory);
            }
            catch (Exception ex)
            {
                error = error == null ? $"item purge: {ex.Message}" : $"{error}; item purge: {ex.Message}";
            }
        }
        return Task.FromResult(error);
    }

    /// <summary>MemoryRetention → дни хранения extracted items; null = хранить вечно.</summary>
    private int? ItemRetentionDays(string? mode, int customDays) => mode?.ToLowerInvariant() switch
    {
        "days30" => 30,
        "days90" => 90,
        "custom" => customDays > 0 ? customDays : null,
        _ => null,   // forever/неизвестный — факты не удаляем
    };

    private static int? RetentionDays(string mode) => mode?.ToLowerInvariant() switch
    {
        "days7" => 7,
        "days30" => 30,
        "days90" => 90,
        "never" or "forever" or null => null,
        _ => null,   // неизвестный режим — ничего не удаляем
    };

    /// <summary>
    /// embed: re-embed изменённых items. Payload:
    ///   {"itemIds":[1,2]}  — точечно
    ///   {"meetingId":N}    — items, извлечённые из встречи
    ///   {}                 — items без embedding текущей модели
    /// </summary>
    public Task<string?> EmbedAsync(MemoryJob job)
    {
        EmbedPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<EmbedPayload>(
                string.IsNullOrWhiteSpace(job.PayloadJson) ? "{}" : job.PayloadJson, JsonOpts);
        }
        catch (JsonException ex)
        {
            return Task.FromResult<string?>($"embed payload json: {ex.Message}");
        }

        var items = ResolveEmbedTargets(payload);
        return EmbedItemsAsync(items);
    }

    /// <summary>reembed: пересчитать embeddings для всех items (смена embedding-модели).</summary>
    public Task<string?> ReembedAsync(MemoryJob job) =>
        EmbedItemsAsync(_store.ListItems(limit: int.MaxValue));

    private List<MemoryItem> ResolveEmbedTargets(EmbedPayload? payload)
    {
        if (payload?.ItemIds is { Count: > 0 } ids)
        {
            var items = new List<MemoryItem>(ids.Count);
            foreach (var id in ids)
            {
                var it = _store.GetItem(id);
                if (it != null) items.Add(it);
            }
            return items;
        }
        if (payload?.MeetingId is long mid && mid > 0)
        {
            // Items без embedding ТЕКУЩЕГО vector-space тега для данной встречи —
            // как и пустой payload ниже: embedding под прошлой моделью не считается,
            // иначе после смены embedding-модели часть фактов осталась бы без индекса.
            var have = new HashSet<long>(_store.LoadEmbeddings()
                .Where(e => e.Model == _embedder?.EmbeddingTag).Select(e => e.ItemId));
            return _store.ListItems(limit: int.MaxValue)
                .Where(i => i.SourceMeetingId == mid && !have.Contains(i.Id)).ToList();
        }
        // Изменённые/новые = без embedding под текущим vector-space тегом (§35):
        // тег включает модель+фингерпринт — смена модели переименовывает пространство.
        var embedded = _store.LoadEmbeddings()
            .Where(e => e.Model == _embedder?.EmbeddingTag)
            .Select(e => e.ItemId).ToHashSet();
        return _store.ListItems(status: MemoryItemStatus.Active, limit: int.MaxValue)
            .Where(i => !embedded.Contains(i.Id)).ToList();
    }

    /// <summary>
    /// Весь набор — ОДНИМ батчем EmbedBatchAsync: провайдер чанкует сам, но держит
    /// один lease на задание — для MemorySaver «задание» = весь embed-джоб,
    /// а не per-item load/unload (спека §13/§36). До-эмбед происходит между
    /// acquire и release — idle countdown стартует после backfill.
    /// </summary>
    private async Task<string?> EmbedItemsAsync(List<MemoryItem> items)
    {
        // Сначала пустая выборка: embed-джоба без целей — no-op даже при
        // выключенном/недоступном embedder'е (иначе каждая такая джоба —
        // а они ставятся при каждом extract и на старте — ретраилась до failed).
        if (items.Count == 0) return null;
        if (_embedder == null || !_embedder.IsAvailable)
            return "embedding provider unavailable";

        float[]?[] vecs;
        try
        {
            vecs = await _embedder.EmbedBatchAsync(
                       items.Select(i => i.Content).ToArray(), isQuery: false, _ct)
                   .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"embed batch: {ex.Message}";
        }

        var tag = _embedder.EmbeddingTag;
        int done = 0, skipped = 0;
        for (int i = 0; i < items.Count && i < vecs.Length; i++)
        {
            var vec = vecs[i];
            if (vec == null) { skipped++; continue; }
            _store.SaveEmbedding(items[i].Id, vec, tag);
            done++;
        }
        if (skipped > 0)
            _log?.Warn($"embed: {skipped} items skipped (provider returned null)", LogCategory);
        _log?.Info($"embed: {done} items embedded", LogCategory);
        return null;
    }

    private sealed class ExtractPayload { public long? MeetingId { get; set; } }
    private sealed class EmbedPayload
    {
        public List<long>? ItemIds { get; set; }
        public long? MeetingId { get; set; }
    }
}
