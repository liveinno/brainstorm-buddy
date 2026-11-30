using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Memory;
using BrainstormBuddy.Memory.Extraction;
using BrainstormBuddy.Transcription;

namespace BrainstormBuddy.Core.Import;

/// <summary>
/// Индекс дедупликации импорта: provider+external_id → meeting_id.
/// Персистится в &lt;DataDir&gt;/import/import-dedup.json (atomic write через
/// tmp+move). Потокобезопасен (один lock), лениво читается с диска.
/// </summary>
public sealed class ImportDedupIndex
{
    private sealed class State
    {
        [JsonPropertyName("entries")]
        public Dictionary<string, long> Entries { get; set; } = new(StringComparer.Ordinal);
    }

    private readonly string _path;
    private readonly object _lock = new();
    private State? _state;

    public ImportDedupIndex(string dataDir)
    {
        _path = Path.Combine(dataDir, "import", "import-dedup.json");
    }

    /// <summary>Ключ записи: provider + external_id.</summary>
    public static string Key(string provider, string externalId)
        => $"{provider}:{externalId}";

    /// <summary>Путь файла индекса (диагностика/тесты).</summary>
    public string FilePath => _path;

    public bool Contains(string provider, string externalId)
    {
        lock (_lock) return Load().Entries.ContainsKey(Key(provider, externalId));
    }

    /// <summary>MeetingId по external-ключу (0 — нет записи).</summary>
    public long FindMeetingId(string provider, string externalId)
    {
        lock (_lock)
            return Load().Entries.TryGetValue(Key(provider, externalId), out var id) ? id : 0;
    }

    public void Mark(string provider, string externalId, long meetingId)
    {
        lock (_lock)
        {
            Load().Entries[Key(provider, externalId)] = meetingId;
            Save();
        }
    }

    /// <summary>Все ключи (для превью «уже импортирован»).</summary>
    public HashSet<string> SnapshotKeys()
    {
        lock (_lock) return new HashSet<string>(Load().Entries.Keys, StringComparer.Ordinal);
    }

    private State Load()
    {
        if (_state != null) return _state;
        try
        {
            if (File.Exists(_path))
            {
                _state = JsonSerializer.Deserialize<State>(File.ReadAllText(_path)) ?? new State();
                return _state;
            }
        }
        catch { /* битый индекс — начинаем с чистого, не роняем импорт */ }
        _state = new State();
        return _state;
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state), Encoding.UTF8);
            File.Move(tmp, _path, overwrite: true);
        }
        catch { /* индекс best-effort: падение записи не должно ронять импорт */ }
    }
}

/// <summary>
/// Движок универсального импорта диалогов (BB-085). Три режима:
/// ThreadArchive — диалоги → встречи/треды в пространстве (0 вызовов LLM),
/// MemoryFacts — тред + батч-экстракция фактов через LLM/делегат,
/// PlaybookStyle — анализ примеров → markdown-предложение в Playbook
/// (только предпросмотр; применение — ApplyPlaybookAsync).
/// Дедупликация по provider+external_id через <see cref="ImportDedupIndex"/>.
/// Пауза/стоп: <see cref="Pause"/>/<see cref="Resume"/> + CancellationToken.
/// </summary>
public sealed class UniversalImportService
{
    private readonly IMemoryStore _store;
    private readonly IApiClient? _api;
    private readonly ImportDedupIndex _dedup;
    private readonly string _meetingsDir;
    private volatile bool _paused;

    /// <summary>Прогресс-эмиттер (null — молчим).</summary>
    public UniversalImportService(IMemoryStore store, string dataDir, IApiClient? api = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _api = api;
        if (string.IsNullOrWhiteSpace(dataDir))
            throw new ArgumentException("dataDir required", nameof(dataDir));
        _dedup = new ImportDedupIndex(dataDir);
        _meetingsDir = Path.Combine(dataDir, "meetings");
    }

    /// <summary>Индекс дедупликации (тесты/диагностика).</summary>
    public ImportDedupIndex Dedup => _dedup;

    /// <summary>Поставить импорт на паузу (между диалогами и между LLM-вызовами).</summary>
    public void Pause() => _paused = true;
    /// <summary>Снять с паузы.</summary>
    public void Resume() => _paused = false;
    /// <summary>Импорт на паузе.</summary>
    public bool IsPaused => _paused;

    /// <summary>external_id уже в индексе (для пометки «уже импортирован» в превью).</summary>
    public bool IsImported(ImportedConversation c) => _dedup.Contains(c.Provider, c.ExternalId);

    /// <summary>Проставить флаг дедупа по списку превью.</summary>
    public void MarkAlreadyImported(IReadOnlyList<ImportPreviewItem> items)
    {
        var keys = _dedup.SnapshotKeys();
        foreach (var it in items)
            it.AlreadyImported = keys.Contains(it.Conversation.DedupKey);
    }

    private async Task WaitIfPausedAsync(CancellationToken ct)
    {
        while (_paused) await Task.Delay(120, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Прогон импорта по выбранным диалогам. Бросает OperationCanceledException
    /// только при жёсткой отмене до старта; остановка внутри → Canceled=true.
    /// </summary>
    public async Task<ImportResult> ImportAsync(
        IReadOnlyList<ImportedConversation> conversations,
        ImportOptions options,
        IProgress<ImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        var result = new ImportResult();
        var total = conversations.Count;
        var pos = 0;

        // Выборка образцов для режима PlaybookStyle: весь текст в одном вызове.
        var playbookSamples = new StringBuilder();
        string? existingPlaybook = null;

        foreach (var src in conversations)
        {
            ct.ThrowIfCancellationRequested();
            await WaitIfPausedAsync(ct).ConfigureAwait(false);
            pos++;
            var conv = src;
            progress?.Report(new ImportProgress("import", pos, total,
                $"Импорт «{Short(conv.Title)}»…", conv.ExternalId));

            try
            {
                // Ленивая загрузка реплик (браузерные цели).
                if (conv.Messages.Count == 0 && options.ConversationLoader != null)
                {
                    var loaded = await options.ConversationLoader(conv, ct).ConfigureAwait(false);
                    if (loaded != null) conv = loaded;
                }

                if (_dedup.Contains(conv.Provider, conv.ExternalId) && !options.ReimportExisting)
                {
                    result.SkippedDuplicates++;
                    continue;
                }

                var messages = Tail(conv.Messages, options.MaxMessagesPerConversation);
                if (messages.Count == 0)
                {
                    // Пустой диалог: помечаем, чтобы превью следующего прогона
                    // не предлагало его снова без толка? Нет — не импортирован,
                    // оставляем видимым. Просто пропуск.
                    result.SkippedEmpty++;
                    continue;
                }

                switch (options.Mode)
                {
                    case ImportMode.ThreadArchive:
                    {
                        var meetingId = ImportThread(conv, messages, options);
                        _dedup.Mark(conv.Provider, conv.ExternalId, meetingId);
                        result.Imported++;
                        break;
                    }
                    case ImportMode.MemoryFacts:
                    {
                        var meetingId = ImportThread(conv, messages, options);
                        await WaitIfPausedAsync(ct).ConfigureAwait(false);
                        progress?.Report(new ImportProgress("facts", pos, total,
                            $"Извлечение фактов «{Short(conv.Title)}»…", conv.ExternalId));
                        var candidates = await ExtractFactsAsync(conv, messages, options, result, ct)
                            .ConfigureAwait(false);
                        var (saved, dups) = SaveFacts(candidates, options, meetingId, conv);
                        result.FactsSaved += saved;
                        result.FactsDuplicates += dups;
                        _dedup.Mark(conv.Provider, conv.ExternalId, meetingId);
                        result.Imported++;
                        break;
                    }
                    case ImportMode.PlaybookStyle:
                    {
                        playbookSamples.AppendLine($"=== Диалог: {conv.Title} ({conv.Provider}) ===");
                        AppendBudgeted(playbookSamples, messages,
                            options.MaxPlaybookSampleChars);
                        result.Imported++;
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { result.Canceled = true; break; }
            catch (Exception ex)
            {
                result.Errors++;
                result.ErrorDetails.Add($"{conv.ExternalId}: {ex.Message}");
                progress?.Report(new ImportProgress("error", pos, total,
                    $"Ошибка «{Short(conv.Title)}»: {ex.Message}", conv.ExternalId));
            }
        }

        if (options.Mode == ImportMode.PlaybookStyle && !result.Canceled
            && result.Imported > 0)
        {
            await WaitIfPausedAsync(ct).ConfigureAwait(false);
            progress?.Report(new ImportProgress("playbook", total, total,
                "Анализ стиля и генерация предложения для Playbook…"));
            existingPlaybook = await GetPlaybookAsync(options.ProjectId, ct).ConfigureAwait(false);
            result.ExistingPlaybookMarkdown = existingPlaybook;
            result.PlaybookProjectId = options.ProjectId;
            var sample = playbookSamples.ToString();
            if (sample.Length > options.MaxPlaybookSampleChars)
                sample = sample[..options.MaxPlaybookSampleChars];
            var proposal = await GeneratePlaybookProposalAsync(sample, existingPlaybook ?? "",
                options, result, ct).ConfigureAwait(false);
            result.PlaybookProposal = proposal;
            if (proposal == null)
            {
                result.Errors++;
                result.ErrorDetails.Add("playbook: LLM не вернула предложение");
            }
            else
            {
                // Диалоги учтены в стиль — фиксируем, чтобы повторный прогон
                // не анализировал их заново.
                foreach (var c in conversations)
                    if (c.Messages.Count > 0)
                        _dedup.Mark(c.Provider, c.ExternalId,
                            _dedup.FindMeetingId(c.Provider, c.ExternalId));
            }
        }

        progress?.Report(new ImportProgress("done", total, total,
            result.Canceled ? "Импорт остановлен" : "Импорт завершён"));
        return result;
    }

    /// <summary>Применить предложенное дополнение к Playbook пространства.
    /// Дописывает секцию «Импортированные правила» в конец (не затирает
    /// существующий markdown). false — проект не найден.</summary>
    public async Task<bool> ApplyPlaybookAsync(long projectId, string additionMarkdown,
        CancellationToken ct = default)
    {
        var project = await _store.GetProjectByIdAsync(projectId, ct).ConfigureAwait(false);
        if (project == null) return false;
        var stamp = DateTime.Now.ToString("yyyy-MM-dd");
        var block = additionMarkdown.Trim();
        project.PlaybookMarkdown = project.PlaybookMarkdown.Length == 0
            ? $"## Импортированные правила (импорт {stamp})\n{block}\n"
            : $"{project.PlaybookMarkdown.TrimEnd()}\n\n## Импортированные правила (импорт {stamp})\n{block}\n";
        await _store.UpdateProjectAsync(project, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Текущий Playbook пространства ("" — нет проекта/пусто).</summary>
    public async Task<string> GetPlaybookAsync(long? projectId, CancellationToken ct = default)
    {
        if (projectId == null) return "";
        var p = await _store.GetProjectByIdAsync(projectId.Value, ct).ConfigureAwait(false);
        return p?.PlaybookMarkdown ?? "";
    }

    // ─────────────────────── Режим 1: архив тредов ───────────────────────

    /// <summary>Создать встречу/тред + jsonl-журнал + сегменты. Без LLM.</summary>
    private long ImportThread(ImportedConversation conv, List<ImportedMessage> messages,
        ImportOptions options)
    {
        var started = conv.StartedAtUtc ?? messages.FirstOrDefault()?.TimestampUtc
            ?? DateTime.UtcNow;
        var ended = conv.EndedAtUtc ?? messages.LastOrDefault()?.TimestampUtc;

        var meeting = new MemoryMeeting
        {
            Title = ComposeTitle(conv),
            ProjectId = options.ProjectId,
            StartedAtUtc = started,
            EndedAtUtc = ended,
            ThreadKind = "chat",
            MemoryMode = "full",
            Summary = $"Импортировано из {conv.Provider} ({conv.ExternalId})"
                + (conv.SourceFile != null ? $" · {conv.SourceFile}" : "")
                + (conv.SourceUrl != null ? $" · {conv.SourceUrl}" : ""),
        };
        var meetingId = _store.UpsertMeeting(meeting);

        // Журнал: <dataDir>/meetings/<id>.jsonl + sidecar <id>.meta.json —
        // окно истории и плейбек читают треды именно оттуда.
        var journal = WriteJournal(conv, messages, started, ended);
        meeting.JournalPath = journal;
        _store.UpsertMeeting(meeting);

        foreach (var m in messages)
        {
            _store.AppendSegment(new MemorySegment
            {
                MeetingId = meetingId,
                Role = m.IsAssistant ? "answer" : "user",
                Text = m.Text,
                TsUtc = m.TimestampUtc ?? started,
            });
        }
        if (options.ProjectId.HasValue)
            _ = _store.TouchProjectActivityAsync(options.ProjectId.Value);
        return meetingId;
    }

    private static string ComposeTitle(ImportedConversation conv)
    {
        var t = (conv.Title ?? "").Trim();
        if (t.Length == 0)
            t = conv.Messages.FirstOrDefault(m => m.IsUser)?.Text.Trim() ?? "Диалог";
        if (t.Length > 80) t = t[..80].TrimEnd() + "…";
        return $"[{conv.Provider}] {t}";
    }

    /// <summary>Запись jsonl-журнала + sidecar в формате MeetingTranscriptStore.</summary>
    private string WriteJournal(ImportedConversation conv, List<ImportedMessage> messages,
        DateTime startedUtc, DateTime? endedUtc)
    {
        Directory.CreateDirectory(_meetingsDir);
        var local = startedUtc.ToLocalTime();
        // Стабильный детерминированный хвост — коллизии добивает суффикс -N ниже.
        var id = $"import-{conv.Provider}-{local:yyyy-MM-dd_HH-mm-ss}-{Math.Abs(conv.DedupKey.GetHashCode(StringComparison.Ordinal)):x8}";
        var path = Path.Combine(_meetingsDir, id + ".jsonl");
        for (var n = 2; File.Exists(path); n++)
            path = Path.Combine(_meetingsDir, $"{id}-{n}.jsonl");
        id = Path.GetFileNameWithoutExtension(path);

        var lineOpts = new JsonSerializerOptions();
        var sb = new StringBuilder();
        var firstLine = "";
        var seq = 0;
        foreach (var m in messages)
        {
            seq++;
            var ts = (m.TimestampUtc ?? startedUtc).ToLocalTime().ToString("HH:mm:ss");
            var line = JsonSerializer.Serialize(new MeetingJournalLine
            {
                Ts = ts,
                Role = m.IsAssistant ? "answer" : "user",
                Text = m.Text.Trim(),
                Source = $"import:{conv.Provider}",
                MessageId = $"{conv.Provider}-{conv.ExternalId}-{seq}",
            }, lineOpts);
            sb.AppendLine(line);
            if (firstLine.Length == 0 && m.Text.Trim().Length > 0)
                firstLine = m.Text.Trim().Replace("\r", " ").Replace('\n', ' ');
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));

        var meta = new MeetingInfo
        {
            Id = id,
            JournalPath = path,
            StartedAt = local,
            LastLineAt = (endedUtc ?? startedUtc).ToLocalTime(),
            LineCount = seq,
            FirstLine = firstLine.Length > 200 ? firstLine[..200] : firstLine,
            Title = ComposeTitle(conv),
            Summary = $"Импорт из {conv.Provider}: {conv.Messages.Count} реплик",
        };
        File.WriteAllText(Path.Combine(_meetingsDir, id + ".meta.json"),
            JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(true));
        return path;
    }

    // ─────────────────────── Режим 2: выжимка фактов ───────────────────────

    private async Task<IReadOnlyList<ImportFactCandidate>> ExtractFactsAsync(
        ImportedConversation conv, List<ImportedMessage> messages,
        ImportOptions options, ImportResult result, CancellationToken ct)
    {
        if (options.FactExtractor != null)
            return await options.FactExtractor(conv, ct).ConfigureAwait(false);
        if (_api == null)
        {
            result.ErrorDetails.Add($"{conv.ExternalId}: LLM-клиент не настроен");
            return Array.Empty<ImportFactCandidate>();
        }

        var transcript = Flatten(messages, options.MaxExtractionChars);
        var prompt =
            "Ты — экстрактор памяти. Прочитай диалог и верни ТОЛЬКО JSON-массив фактов "
            + "(без пояснений и markdown-ограждений). Каждый элемент: "
            + "{\"content\": \"текст факта на языке диалога\", "
            + "\"type\": \"decision|action_item|fact|preference|constraint|deadline|"
            + "open_question|risk|idea|correction|person_fact|project_fact\", "
            + "\"importance\": 0..1, \"confidence\": 0..1, "
            + "\"person\": \"имя или null\"}. "
            + "Извлекай только долговременные факты: решения, договорённости, данные о людях "
            + "и проектах, предпочтения пользователя. Не выдумывай. Максимум "
            + "{MAX} фактов.".Replace("{MAX}", options.MaxFactsPerConversation.ToString());
        var ask = await _api.AskAsync(transcript, prompt, 2000,
            new List<ChatMessage>(), ct, background: true).ConfigureAwait(false);
        result.PromptTokens += ask.PromptTokens;
        result.CompletionTokens += ask.CompletionTokens;
        if (ask.Error != null || ask.Content == null)
            return Array.Empty<ImportFactCandidate>();
        return ParseFactCandidates(ask.Content, options.MaxFactsPerConversation);
    }

    /// <summary>JSON-массив ответа → кандидаты (терпим к markdown-ограждениям).</summary>
    internal static List<ImportFactCandidate> ParseFactCandidates(string? content, int max)
    {
        var list = new List<ImportFactCandidate>();
        if (string.IsNullOrWhiteSpace(content)) return list;
        var json = content.Trim();
        var start = json.IndexOf('[');
        var end = json.LastIndexOf(']');
        if (start < 0 || end <= start) return list;
        try
        {
            using var doc = JsonDocument.Parse(json[start..(end + 1)]);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var c = el.TryGetProperty("content", out var ce) && ce.ValueKind == JsonValueKind.String
                    ? ce.GetString() ?? "" : "";
                if (c.Trim().Length < 4) continue;
                var type = el.TryGetProperty("type", out var te) && te.ValueKind == JsonValueKind.String
                    ? te.GetString() ?? "fact" : "fact";
                var imp = el.TryGetProperty("importance", out var ie) && ie.ValueKind == JsonValueKind.Number
                    ? ie.GetDouble() : 0.5;
                var conf = el.TryGetProperty("confidence", out var cf) && cf.ValueKind == JsonValueKind.Number
                    ? cf.GetDouble() : 0.6;
                var person = el.TryGetProperty("person", out var pe)
                    && pe.ValueKind == JsonValueKind.String ? pe.GetString() : null;
                var space = el.TryGetProperty("space", out var se)
                    && se.ValueKind == JsonValueKind.String ? se.GetString() : null;
                var status = el.TryGetProperty("status", out var st)
                    && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
                list.Add(new ImportFactCandidate(c.Trim(), type,
                    Math.Clamp(imp, 0, 1), Math.Clamp(conf, 0, 1),
                    string.IsNullOrWhiteSpace(person) ? null : person.Trim(),
                    string.IsNullOrWhiteSpace(space) ? null : space.Trim(),
                    string.IsNullOrWhiteSpace(status) ? null : status.Trim()));
                if (list.Count >= max) break;
            }
        }
        catch (JsonException) { }
        return list;
    }

    /// <summary>Сохранить кандидатов с дедупликацией по (сфера + нормализованный
    /// текст). Сфера: явный space-атрибут LLM → выбранная пользователем сфера
    /// (FactsToProjectScope) → Global. PersonId и Status ставятся по атрибутам
    /// (#17/#19/#20); после записи — people_sync и embed джобы. (saved, dups).</summary>
    private (int saved, int dups) SaveFacts(IReadOnlyList<ImportFactCandidate> candidates,
        ImportOptions options, long meetingId, ImportedConversation conv)
    {
        var chosenScope = options.FactsToProjectScope && options.ProjectId != null
            ? MemoryScopeType.Project : MemoryScopeType.Global;
        var chosenScopeId = chosenScope == MemoryScopeType.Project ? options.ProjectId : null;

        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in _store.ListItems(status: MemoryItemStatus.Active, limit: 20000))
            existing.Add($"{it.ScopeType}:{it.ScopeId?.ToString() ?? "-"}:{NormalizeFact(it.Content)}");

        var saved = 0; var dups = 0;
        foreach (var c in candidates)
        {
            var itemSpace = MemoryScopeResolver.ResolveSpace(_store, c.Space);
            var scope = itemSpace != null ? MemoryScopeType.Project : chosenScope;
            var scopeId = itemSpace ?? (scope == MemoryScopeType.Project ? chosenScopeId : null);

            var key = $"{scope}:{scopeId?.ToString() ?? "-"}:{NormalizeFact(c.Content)}";
            if (NormalizeFact(c.Content).Length < 4 || !existing.Add(key)) { dups++; continue; }

            var status = MemoryExtractor.MapStatus(c.Status);
            var item = new MemoryItem
            {
                ScopeType = scope,
                ScopeId = scopeId,
                PersonId = MemoryScopeResolver.ResolvePerson(_store, c.Person),
                Type = MapFactType(c.Type),
                Content = c.Content,
                Importance = c.Importance,
                Confidence = c.Confidence,
                // pending уважаем; superseded/invalidated из LLM описывают старую
                // версию — для новой записи нормализуем в Active.
                Status = status == MemoryItemStatus.Pending
                    ? MemoryItemStatus.Pending : MemoryItemStatus.Active,
                SourceMeetingId = meetingId,
                SourceQuote = $"Тип: import\nИсточник: {conv.Provider}\nДиалог: {conv.Title}\n"
                    + $"external_id: {conv.ExternalId}",
                Source = "import",
            };
            _store.InsertItem(item);
            saved++;
        }
        // #17/#14: импорт — тот же контур памяти: people_sync (debounced) и
        // embed (векторный реколл без ожидания следующей встречи).
        if (saved > 0)
        {
            try { PeopleAutoSyncService.EnqueueDebounced(_store); }
            catch { /* стор без джоб — синк не критичен */ }
            try { _store.EnqueueJob("embed"); }
            catch { /* без embed-джоб — лексический recall работает */ }
        }
        return (saved, dups);
    }

    internal static string NormalizeFact(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Trim().ToLowerInvariant())
            if (!char.IsWhiteSpace(ch) && !char.IsPunctuation(ch)) sb.Append(ch);
        return sb.ToString();
    }

    internal static MemoryItemType MapFactType(string t) => t.Trim().ToLowerInvariant() switch
    {
        "decision" => MemoryItemType.Decision,
        "action_item" or "actionitem" or "action" => MemoryItemType.ActionItem,
        "preference" => MemoryItemType.Preference,
        "constraint" => MemoryItemType.Constraint,
        "deadline" => MemoryItemType.Deadline,
        "open_question" or "openquestion" => MemoryItemType.OpenQuestion,
        "risk" => MemoryItemType.Risk,
        "idea" => MemoryItemType.Idea,
        "correction" => MemoryItemType.Correction,
        "person_fact" or "personfact" or "person" => MemoryItemType.PersonFact,
        "project_fact" or "projectfact" or "project" => MemoryItemType.ProjectFact,
        _ => MemoryItemType.Fact,
    };

    // ─────────────────────── Режим 3: стиль в Playbook ───────────────────────

    private async Task<string?> GeneratePlaybookProposalAsync(string samples,
        string existingPlaybook, ImportOptions options, ImportResult result,
        CancellationToken ct)
    {
        if (options.PlaybookExtractor != null)
            return await options.PlaybookExtractor(samples, existingPlaybook, ct).ConfigureAwait(false);
        if (_api == null) return null;

        const string system =
            "Ты — аналитик стиля общения. На входе — образцы диалогов пользователя "
            + "с AI-ассистентами и текущий Playbook пространства. "
            + "Сформулируй markdown-дополнение к Playbook ТОЛЬКО новыми правилами: "
            + "стиль ответов, язык, формат, предпочтения и явные правила, видимые из "
            + "диалогов и ОТСУТСТВУЮЩИЕ в текущем Playbook. "
            + "Формат: заголовок '### <секция>' + маркированные пункты. "
            + "Не повторяй и не переписывай существующие правила, не добавляй "
            + "вводного текста и рассуждений — только готовый markdown-фрагмент.";
        var user = $"Текущий Playbook:\n{(existingPlaybook.Length == 0 ? "(пусто)" : existingPlaybook)}\n\n"
            + $"Образцы диалогов:\n{samples}";
        var ask = await _api.AskAsync(user, system, 2500, new List<ChatMessage>(), ct,
            background: true).ConfigureAwait(false);
        result.PromptTokens += ask.PromptTokens;
        result.CompletionTokens += ask.CompletionTokens;
        var content = ask.Content?.Trim();
        if (ask.Error != null || string.IsNullOrEmpty(content)) return null;
        // Срез типичных markdown-ограждений вокруг ответа.
        if (content.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNl = content.IndexOf('\n');
            var lastFence = content.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNl > 0 && lastFence > firstNl)
                content = content[(firstNl + 1)..lastFence].Trim();
        }
        return content.Length > 0 ? content : null;
    }

    // ─────────────────────────── Утилиты ───────────────────────────

    private static List<ImportedMessage> Tail(List<ImportedMessage> messages, int max)
    {
        if (max <= 0 || messages.Count <= max) return messages;
        return messages.GetRange(messages.Count - max, max);
    }

    private static void AppendBudgeted(StringBuilder sb, List<ImportedMessage> messages, int budget)
    {
        foreach (var m in messages)
        {
            var line = $"{(m.IsUser ? "User" : "Assistant")}: {m.Text}\n";
            if (sb.Length + line.Length > budget)
            {
                sb.AppendLine("… (усечено)");
                return;
            }
            sb.Append(line);
        }
    }

    private static string Flatten(List<ImportedMessage> messages, int maxChars)
    {
        var sb = new StringBuilder();
        foreach (var m in messages)
        {
            var line = $"{m.Role}: {m.Text}\n\n";
            if (sb.Length + line.Length > maxChars) { sb.AppendLine("… (усечено)"); break; }
            sb.Append(line);
        }
        return sb.ToString();
    }

    private static string Short(string? title)
    {
        var t = (title ?? "").Trim();
        return t.Length > 48 ? t[..48] + "…" : t;
    }
}
