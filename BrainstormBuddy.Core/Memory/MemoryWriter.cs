using System.Text;
using System.Threading;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Memory;

/// <summary>
/// Параметры применения директив, извлечённых из прикреплённого документа
/// (AttachmentFactExtractor): provenance факта — документ-источник и якорь
/// фрагмента; ForcePending — review-режим памяти (кандидаты ждут подтверждения).
/// </summary>
public sealed record AttachmentApplyOptions(
    string? DocumentId,
    string? DocName,
    string? DocSha256,
    string? Anchor,
    bool ForcePending = false);

/// <summary>
/// Контекст входящего источника текущего хода LLM (входящее Telegram-медиа,
/// прикреплённый файл и т.п.). Выставляется слоем канала (App.Telegram) через
/// <see cref="MemoryWriter.CurrentSourceContext"/> до запуска ask-цепочки:
/// <see cref="Format"/> — человекочитаемый блок, одинаково идёт и в контекст
/// LLM (чтобы модель видела файл/отправителя/путь), и в
/// <see cref="MemoryItem.SourceQuote"/> каждого факта, созданного в этом ходе.
/// Метки полей («Файл:», «Путь:»…) — стабильный контракт: их парсит
/// диалог источника в MemoryCenterWindow.
/// </summary>
public sealed record MemorySourceContext(
    /// <summary>«Telegram голосовое» / «Telegram файл» / «Вложение» и т.п.</summary>
    string Kind,
    string? FileName,
    /// <summary>Полный путь сохранённого файла на диске (должен пережить сессию).</summary>
    string? FullPath,
    string? Sender = null,
    string? ForwardedFrom = null,
    DateTime? MessageDate = null,
    long? SizeBytes = null,
    TimeSpan? Duration = null)
{
    /// <summary>Структурированный блок метаданных (построчный «Метка: значение»).</summary>
    public string Format()
    {
        var sb = new StringBuilder(160);
        sb.Append("Тип: ").AppendLine(Kind);
        if (!string.IsNullOrWhiteSpace(FileName)) sb.Append("Файл: ").AppendLine(FileName.Trim());
        if (!string.IsNullOrWhiteSpace(FullPath)) sb.Append("Путь: ").AppendLine(FullPath.Trim());
        if (!string.IsNullOrWhiteSpace(Sender)) sb.Append("Отправитель: ").AppendLine(Sender.Trim());
        if (!string.IsNullOrWhiteSpace(ForwardedFrom))
            sb.Append("Переслано от: ").AppendLine(ForwardedFrom.Trim());
        if (MessageDate is { } d)
            sb.Append("Дата: ").AppendLine(d.ToString("dd.MM.yyyy HH:mm"));
        if (SizeBytes is { } sz) sb.Append("Размер: ").AppendLine(FormatSize(sz));
        if (Duration is { } dur && dur > TimeSpan.Zero)
            sb.Append("Длительность: ").AppendLine($"{(int)dur.TotalMinutes:d2}:{dur.Seconds:d2}");
        return sb.ToString().TrimEnd();
    }

    /// <summary>Компактный размер файла («812 КБ» / «3.4 МБ» / «1.2 ГБ»).</summary>
    public static string FormatSize(long bytes)
        => bytes switch
        {
            >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} ГБ",
            >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} МБ",
            >= 1L << 10 => $"{bytes / (double)(1L << 10):0.#} КБ",
            _ => $"{bytes} Б"
        };
}

/// <summary>
/// Применяет memory-директивы из ответа LLM (<see cref="MemoryDirectiveParser"/>)
/// к <see cref="IMemoryStore"/>. Add → вставка fact-item'а: type из атрибута
/// type="..." (<see cref="Extraction.MemoryExtractor.MapType"/>, по умолчанию Fact),
/// scope — <see cref="MemoryScopeResolver"/>: space="..." → Project, иначе сфера
/// встречи или Global. person="..." задаёт независимую связь PersonId;
/// неизвестное имя создаёт карточку. Update →
/// supersession-цепочка (старый item → Superseded, новый → Active);
/// Forget → Invalidate ближайшего активного item'а.
///
/// Дедупликация: все Add-директивы батча прогоняются через
/// <see cref="IMemoryConsolidator"/> (если передан — обычно из App), который
/// отсекает точные и семантические (embedding) дубли и превращает «тот же факт,
/// другими словами» в supersede, а не в новый ряд. Без консолидатора действует
/// прежний fallback: точное совпадение текста → пропуск. Это закрывает баг
/// 2.29.x: модель, повторяющая одну и ту же директиву на каждом STT-чанке,
/// плодила N строк одного факта (дедуп был только у attachment-directive).
public sealed class MemoryWriter
{
    private const string LogCategory = "Memory";
    private const string SourceTag = "llm-directive";
    private const string AttachmentSourceTag = "attachment-directive";
    private const int MatchLimit = 5;

    /// <summary>
    /// Контекст входящего источника текущего хода (AsyncLocal — течёт по цепочке
    /// await внутри одного ask). Канал (App.Telegram) ставит его до запуска движка
    /// и снимает в finally; директивы, применённые в этом ходе, получают его блок
    /// в <see cref="MemoryItem.SourceQuote"/> — независимо от того, указала ли
    /// модель источник сама (её source="..." дописывается рядом через
    /// <see cref="ComposeSourceQuote"/>).
    /// </summary>
    public static readonly AsyncLocal<MemorySourceContext?> CurrentSourceContext = new();

    private readonly IMemoryStore _store;
    private readonly LoggingService? _logger;
    private readonly MemoryConsolidator? _consolidator;
    private readonly Func<long?>? _activeProjectId;

    /// <param name="consolidator">Конкретный консолидатор (не интерфейс —
    /// нужен ApplyAsync для самой вставки; IMemoryConsolidator его не гарантирует).</param>
    /// <param name="activeProjectSource">Пространство активного треда
    /// (MemoryConfig.ActiveProjectId): фолбэк сферы #20, когда атрибут space,
    /// проект встречи и смысловая инференция не дали результата.</param>
    public MemoryWriter(IMemoryStore store, LoggingService? logger = null,
        MemoryConsolidator? consolidator = null, Func<long?>? activeProjectSource = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger;
        _consolidator = consolidator;
        _activeProjectId = activeProjectSource;
    }

    /// <summary>
    /// Применить директивы по порядку. Возвращает человекочитаемые описания
    /// фактически применённых операций (для тоста/лога).
    /// </summary>
    public Task<IReadOnlyList<string>> ApplyAsync(IReadOnlyList<MemoryDirective> dirs,
        long? meetingId, CancellationToken ct)
        => ApplyAsync(dirs, meetingId, ct, opts: null);

    /// <summary>
    /// Перегрузка для фактов из прикреплённых документов: проставляет provenance
    /// (документ/имя/sha256/якорь фрагмента) и при <c>opts.ForcePending</c> пишет
    /// items как Pending (кандидаты на ревью, а не сохранённые факты).
    /// </summary>
    public async Task<IReadOnlyList<string>> ApplyAsync(IReadOnlyList<MemoryDirective> dirs,
        long? meetingId, CancellationToken ct, AttachmentApplyOptions? opts)
    {
        var applied = new List<string>();
        if (dirs is not { Count: > 0 })
            return applied;

        // Add-директивы — кандидаты для консолидатора: сначала прогоняем их пачкой
        // (intra-batch дедуп + дедуп против Active), затем по порядку применяем
        // Update/Forget и те Add, что консолидатор пропустил в insert. Порядок
        // внутри батча меняется только между Add и не-Add — приемлемо: Update/Forget
        // на только что добавленный факт — патологический кейс, не практика.
        var addCandidates = new List<(int Index, MemoryItem Item)>();
        var nonAdd = new List<MemoryDirective>();
        for (var i = 0; i < dirs.Count; i++)
        {
            var d = dirs[i];
            if (d.Kind == MemoryDirectiveKind.Add && !string.IsNullOrWhiteSpace(d.Old))
                addCandidates.Add((i, NewFactItem(d, meetingId, opts)));
            else
                nonAdd.Add(d);
        }

        var insertedIdx = new HashSet<int>();
        if (addCandidates.Count > 0 && _consolidator != null)
        {
            try
            {
                var plan = await _consolidator.PlanAsync(
                    addCandidates.Select(c => c.Item).ToList(), _store, ct).ConfigureAwait(false);
                await _consolidator.ApplyAsync(plan, _store).ConfigureAwait(false);

                // Кандидаты, попавшие в plan.Insert — вставлены; идентифицируем их по
                // ссылке (та же инстанция MemoryItem). Supersede — старый заменён новым
                // (тоже считается «добавлено», с пометкой). Confirm — дубль, пропуск.
                var insertedSet = new HashSet<MemoryItem>(plan.Insert);
                var supersedeNew = new HashSet<MemoryItem>(plan.Supersede.Select(s => s.NewItem));
                foreach (var (idx, item) in addCandidates)
                {
                    if (insertedSet.Contains(item))
                    {
                        applied.Add($"добавлено: {item.Content}");
                        insertedIdx.Add(idx);
                    }
                    else if (supersedeNew.Contains(item))
                    {
                        applied.Add($"уточнено: {item.Content}");
                        insertedIdx.Add(idx);
                    }
                    else
                    {
                        _logger?.Debug($"MemoryWriter: Add-дубликат (consolidator), пропуск: '{Trunc(item.Content)}'", LogCategory);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _logger?.Warn($"MemoryWriter: consolidator упал ({ex.Message}) — fallback на точный дедуп", LogCategory);
                insertedIdx = FallbackInsertAdds(addCandidates, applied);
            }
        }
        else if (addCandidates.Count > 0)
        {
            insertedIdx = FallbackInsertAdds(addCandidates, applied);
        }

        try
        {
            foreach (var d in nonAdd)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var desc = ApplyOne(d, meetingId, opts);
                    if (desc != null)
                        applied.Add(desc);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger?.Warn($"MemoryWriter: директива {d.Kind} '{Trunc(d.Old)}' не применена: {ex.Message}", LogCategory);
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger?.Error("MemoryWriter.ApplyAsync: ошибка применения директив", ex, LogCategory);
        }
        if (applied.Count > 0)
        {
            await new PeopleAutoSyncService(log: _logger).SyncFromMemoryAsync(_store, ct)
                .ConfigureAwait(false);
        }
        return applied;
    }

    /// <summary>Вставка Add без консолидатора: пропускаем точные нормализованные
    /// дубли (среди Active/Pending и внутри батча). Возвращает индексы вставленных.</summary>
    private HashSet<int> FallbackInsertAdds(List<(int Index, MemoryItem Item)> candidates,
        List<string> applied)
    {
        var inserted = new HashSet<int>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            // Дедуп в пределах сферы: одинаковые факты в разных сферах — легальные
            // разные записи (#20); источник-нейтральная нормализация текста та же.
            foreach (var it in _store.ListItems(status: MemoryItemStatus.Active, limit: 5000))
                seen.Add(FactKey(it));
            foreach (var it in _store.ListItems(status: MemoryItemStatus.Pending, limit: 5000))
                seen.Add(FactKey(it));
        }
        catch { /* стор без выборки — дедупим только внутри батча */ }

        var batch = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (idx, item) in candidates)
        {
            var norm = FactKey(item);
            if (norm.Length == 0 || !batch.Add(norm) || seen.Contains(norm))
            {
                _logger?.Debug($"MemoryWriter: Add-дубликат (fallback), пропуск: '{Trunc(item.Content)}'", LogCategory);
                continue;
            }
            _store.InsertItem(item);
            applied.Add($"добавлено: {item.Content}");
            inserted.Add(idx);
        }
        return inserted;
    }

    private static string FactKey(MemoryItem it)
        => $"{it.ScopeType}:{it.ScopeId?.ToString() ?? "-"}:{TextNormalizer.Normalize(it.Content)}";


    private string? ApplyOne(MemoryDirective d, long? meetingId, AttachmentApplyOptions? opts)
    {
        switch (d.Kind)
        {
            case MemoryDirectiveKind.Add:
            {
                // Повторный прогон извлечения из документа не должен плодить
                // дубликаты: активный факт с таким же текстом уже есть → пропуск.
                if (opts?.DocumentId != null)
                {
                    var dup = FindActiveMatch(d.Old);
                    if (dup != null &&
                        string.Equals(dup.Content.Trim(), d.Old.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        _logger?.Debug($"MemoryWriter: Add-дубликат из документа, пропуск: '{Trunc(d.Old)}'", LogCategory);
                        return null;
                    }
                }
                var item = NewFactItem(d, meetingId, opts);
                _store.InsertItem(item);
                return $"добавлено: {d.Old}";
            }
            case MemoryDirectiveKind.Update:
            {
                if (string.IsNullOrWhiteSpace(d.New))
                {
                    _logger?.Warn($"MemoryWriter: UPDATE без нового текста, пропуск: '{Trunc(d.Old)}'", LogCategory);
                    return null;
                }
                var oldItem = FindActiveMatch(d.Old);
                if (oldItem == null)
                {
                    _logger?.Warn($"MemoryWriter: UPDATE — активный факт не найден: '{Trunc(d.Old)}'", LogCategory);
                    return null;
                }
                // Сначала вставляем новый — получаем id для superseded_by-ссылки.
                var newDir = d with { Kind = MemoryDirectiveKind.Add, Old = d.New.Trim(), New = null };
                var newItem = NewFactItem(newDir, meetingId ?? oldItem.SourceMeetingId, opts);
                var newId = _store.InsertItem(newItem);
                _store.SetStatus(oldItem.Id, MemoryItemStatus.Superseded, newId);
                return $"обновлено: {d.New}";
            }
            case MemoryDirectiveKind.Forget:
            {
                var item = FindActiveMatch(d.Old);
                if (item == null)
                {
                    _logger?.Warn($"MemoryWriter: FORGET — активный факт не найден: '{Trunc(d.Old)}'", LogCategory);
                    return null;
                }
                _store.SetStatus(item.Id, MemoryItemStatus.Invalidated);
                return $"удалено: {item.Content}";
            }
            default:
                return null;
        }
    }

    private MemoryItem NewFactItem(MemoryDirective d, long? meetingId,
        AttachmentApplyOptions? opts = null)
    {
        var res = MemoryScopeResolver.Resolve(_store, d.Person, d.Space, meetingId,
            inferText: d.Old, activeProjectId: _activeProjectId?.Invoke());
        return new MemoryItem
        {
            ScopeType = res.Scope.Type,
            ScopeId = res.Scope.Id,
            PersonId = res.PersonId,
            Type = Extraction.MemoryExtractor.MapType(d.Type),
            Content = d.Old.Trim(),
            Status = Extraction.MemoryExtractor.MapStatus(d.Status)
                ?? (opts is { ForcePending: true } ? MemoryItemStatus.Pending : MemoryItemStatus.Active),
            Source = opts?.DocumentId != null ? AttachmentSourceTag : SourceTag,
            SourceMeetingId = meetingId,
            SourceDocumentId = opts?.DocumentId,
            SourceDocName = opts?.DocName,
            SourceDocSha256 = opts?.DocSha256,
            SourceAnchor = opts?.Anchor,
            SourceQuote = ComposeSourceQuote(d.Source),
        };
    }

    /// <summary>
    /// SourceQuote факта: системный блок метаданных входящего источника
    /// (<see cref="CurrentSourceContext"/> — файл/путь/отправитель, всегда,
    /// независимо от LLM) + необязательная подпись source="...", которую модель
    /// указала в самой директиве (строкой «Источник (LLM): …»). Оба null → null.
    /// </summary>
    private static string? ComposeSourceQuote(string? llmSource)
    {
        var sys = CurrentSourceContext.Value?.Format();
        var llm = string.IsNullOrWhiteSpace(llmSource) ? null : llmSource.Trim();
        if (sys == null && llm == null) return null;
        if (llm == null) return sys;
        return (sys ?? "") + (sys == null ? "" : "\n") + $"Источник (LLM): {llm}";
    }

    /// <summary>
    /// Ближайший активный item по тексту директивы: FTS при доступности,
    /// иначе ListItems + Contains (SQLite store умеет LIKE-fallback сам, но
    /// контракт IMemoryStore его не гарантирует — страхуемся явно).
    /// </summary>
    private MemoryItem? FindActiveMatch(string query)
    {
        try
        {
            if (_store.FtsAvailable)
            {
                return _store.SearchFts(query, MatchLimit)
                    .Select(h => h.Item)
                    .FirstOrDefault(i => i.Status == MemoryItemStatus.Active);
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn($"MemoryWriter: SearchFts упал, fallback на Contains: {ex.Message}", LogCategory);
        }

        return _store.ListItems(status: MemoryItemStatus.Active)
            .FirstOrDefault(i => i.Content.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private static string Trunc(string s, int max = 80) =>
        s.Length <= max ? s : s[..max] + "…";
}
