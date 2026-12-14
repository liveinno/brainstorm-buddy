using BrainstormBuddy.Ai;
using BrainstormBuddy.Telegram;

namespace BrainstormBuddy.Context;

/// <summary>
/// Оценка входного бюджета LLM-контекста по модели. Лимит берём из известных
/// профилей провайдера; неизвестная модель → консервативные 32768 (спека
/// контекста встречи: при неизвестном лимите — оценка 32768).
/// </summary>
public static class ContextBudgetResolver
{
    public const int UnknownModelLimit = 32768;

    /// <summary>Известные модели → контекст (токены). Подстроки в имени модели.</summary>
    private static readonly (string NamePart, int Ctx)[] Known =
    {
        ("gpt-5", 400_000), ("gpt-4.1", 1_047_576), ("gpt-4o", 128_000), ("gpt-oss", 131_072),
        ("o1", 200_000), ("o3", 200_000), ("o4-mini", 200_000),
        ("claude", 200_000), ("gemini-1.5", 1_000_000), ("gemini-2", 1_000_000),
        ("deepseek-v3", 65_536), ("deepseek-v4", 128_000), ("deepseek", 65_536),
        ("llama-3", 131_072), ("llama3", 131_072), ("llama", 8_192),
        ("qwen", 131_072), ("mistral", 128_000), ("nemotron", 131_072),
        ("large-v3", 0), // whisper-модели не для чата — не матчим
    };

    /// <summary>Входной бюджет запроса: min(contextModel, разумный потолок отправки).
    /// Неизвестная/локальная модель → 32768.</summary>
    public static int InputBudget(string? chatModel, string? baseUrl = null)
    {
        var name = chatModel?.ToLowerInvariant() ?? "";
        // Локальные Ollama/LM Studio часто ограничены 8–32k.
        var local = baseUrl != null &&
            (baseUrl.Contains("localhost") || baseUrl.Contains("127.0.0.1") || baseUrl.Contains("host.docker"));
        foreach (var (part, ctx) in Known)
        {
            if (part == "large-v3") continue;
            if (name.Contains(part))
                return local ? Math.Min(ctx, 32768) : Math.Min(ctx, 131_072);
        }
        return local ? 8192 : UnknownModelLimit;
    }

    /// <summary>Грубая оценка токенов: ~4 символа/токен (ru/en смешанный).</summary>
    public static int EstimateTokens(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : (int)Math.Ceiling(text.Length / 4.0);
}

/// <summary>Назначение LLM-вызова — ручное сообщение, фоновая речь, извлечение
/// фактов, фоновая сводка. Определяет правила системного промпта (правило
/// молчания — только для фоновой речи).</summary>
public enum AskPurpose { ManualChat, BackgroundSpeech, Extraction, Summary }

/// <summary>Состояние контекста одной встречи: накопительная сводка, свежий
/// дословный хвост, счётчик новых пар и позиция сводки. Персистится как
/// снапшот (метаданные встречи) — переживает перезапуск.</summary>
public sealed class MeetingContextState
{
    /// <summary>Сводка старой части беседы (≤ ~2000 токенов), null — сводки ещё нет.</summary>
    public string? RollingSummary { get; set; }
    /// <summary>Сколько пар из хвоста уже вошло в RollingSummary (сводка покрывает
    /// [0..SummaryCoveredPairs)).</summary>
    public int SummaryCoveredPairs { get; set; }
    /// <summary>Пар, добавленных после последней сводки (триггер ≥8).</summary>
    public int PairsSinceSummary { get; set; }
    /// <summary>UTC-время последней сводки (триггер «не чаще 30с»).</summary>
    public DateTime LastSummaryUtc { get; set; }
    /// <summary>Признак вынужденного отброса старого контекста до первой сводки
    /// («часть раннего контекста пока недоступна»).</summary>
    public bool EarlyContextDropped { get; set; }
    /// <summary>Идёт ли сейчас фоновая сводка (не более 1 задания на встречу).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool SummaryInFlight { get; set; }
    /// <summary>Полный счётчик сообщений текущей встречи (архив + хвост).
    /// Персистится: после рестарта нумерация продолжается с N+1, а read/search
    /// честно видят суммарную длину чата, даже если загружен только хвост.</summary>
    public int TotalMessages { get; set; }
    /// <summary>Абсолютный индекс (1-based) последнего сообщения, покрытого
    /// RollingSummary; 0 — сводка ещё ничего не покрыла.</summary>
    public int SummarizedThroughIndex { get; set; }
    /// <summary>Якорь начала чата: краткое превью самого первого сообщения
    /// встречи (~300 симв.) — переживает любое сжатие и рестарт.</summary>
    public string? FirstMessagePreview { get; set; }
    /// <summary>UTC-метка (unix ms) первого сообщения встречи.</summary>
    public long? FirstMessageUnixMs { get; set; }
    /// <summary>Полные исходные тексты элементов последних синхронизированных
    /// Telegram-пачек (≤4 пачек, ≤400k символов суммарно — капы в
    /// MeetingContextManager). Персистится в sidecar встречи — адресное
    /// дочитывание (chat_read_messages?telegram_item) работает и после рестарта.</summary>
    public List<TelegramSyncedBatchItems>? TelegramBatches { get; set; }
}

/// <summary>Неизменяемая запись полного архива текущего чата: каждое сообщение
/// встречи с абсолютным номером (1..N), меткой времени, ролью, ПОЛНЫМ текстом и
/// признаком вложений. Архив не усекается при compaction — он живёт вне
/// дословного хвоста и сбрасывается только вместе со встречей (Reset).</summary>
public sealed record MeetingArchiveEntry(
    /// <summary>Абсолютный номер сообщения в чате (1-based, монотонно 1..N).</summary>
    int Index,
    /// <summary>user / assistant / system / tool.</summary>
    string Role,
    /// <summary>UTC-метка в unix ms; null — время неизвестно (восстановленный хвост).</summary>
    long? TimestampUnixMs,
    /// <summary>Полный текст сообщения (никогда не урезается).</summary>
    string Content,
    /// <summary>Есть ли изображения/вложения.</summary>
    bool HasAttachments,
    /// <summary>Имена файлов вложений (для сниппетов/вех).</summary>
    string[] AttachmentNames);

/// <summary>Синхронизированная в чат пачка пересланных Telegram-сообщений:
/// id пачки + ПОЛНЫЕ исходные тексты её элементов ([k] — индекс элемента
/// внутри пачки, НЕ абсолютный номер сообщения чата). Персистится в sidecar
/// встречи (MeetingContextState.TelegramBatches) — переживает рестарт вместе
/// со сводкой; объём ограничен капами MeetingContextManager.</summary>
public sealed record TelegramSyncedBatchItems(
    /// <summary>Детерминированный id пачки («b{seq}» из TelegramBotService).</summary>
    string BatchId,
    /// <summary>Полные тексты элементов с индексами [k] и метками.</summary>
    IReadOnlyList<TelegramBatchItemText> Items);

/// <summary>План входного контекста для одного LLM-запроса.</summary>
public sealed record ContextPlan(
    /// <summary>Сводка старой части — вставляется в system prompt.</summary>
    string? SummaryBlock,
    /// <summary>Дословный хвост истории (последние пары).</summary>
    IReadOnlyList<ChatMessage> Tail,
    /// <summary>Оценка входных токенов (system+summary+tail+вопрос+вложения+recall).</summary>
    int EstimatedInputTokens,
    /// <summary>Входной бюджет модели.</summary>
    int InputBudget,
    /// <summary>Собрать ли фоновую сводку после этого запроса.</summary>
    bool ScheduleSummary);

/// <summary>
/// Менеджер контекста текущей встречи: хвост дословных пар + накопительная сводка.
/// Потокобезопасен (внутренний lock). Модель-независим — LLM-вызов делается
/// снаружи через делегат (App подставляет ApiClient с background=true).
/// </summary>
public sealed class MeetingContextManager
{
    /// <summary>Сколько последних пар всегда остаётся дословным хвостом.</summary>
    public const int VerbatimTailPairs = 6;
    /// <summary>Минимум новых пар между сводками.</summary>
    public const int MinPairsBetweenSummaries = 8;
    /// <summary>Минимальный интервал между сводками одной встречи.</summary>
    public static readonly TimeSpan MinSummaryInterval = TimeSpan.FromSeconds(30);
    /// <summary>Порог входного бюджета, при котором пора сворачивать (60%).</summary>
    public const double TriggerFraction = 0.60;
    /// <summary>Резерв под ответ (не более лимита ответа) + служебный запас.</summary>
    public const int ReserveSlack = 2048;

    /// <summary>Аварийный предел _tail (пар): предохранитель памяти, когда сводка
    /// хронически не публикуется (провайдер падает). Режем самое старое с флагом
    /// EarlyContextDropped — контекст честно помечается недоступным, а не теряется молча.</summary>
    private const int HardTailCapPairs = 120;
    private const int HardTailCapMsgs = HardTailCapPairs * 2;

    /// <summary>Минимальный остаток бюджета (токены), при котором не влезшее
    /// сообщение включается усечённой копией вместо полной потери.</summary>
    private const int TruncationMinTokens = 1024;

    /// <summary>Маркер в конце усечённой копии: объясняет модели, что текст
    /// обрезан под её текущее окно, а полная версия осталась в архиве встречи.</summary>
    private const string TruncatedForWindowMarker =
        "\n… [сообщение сокращено под окно модели; полная версия доступна в истории встречи через поиск/чтение чата]";

    private readonly object _lock = new();
    private readonly List<ChatMessage> _tail = new();
    // BB-2.56: полный неизменяемый архив ТЕКУЩЕГО чата (#1..#N). Не усекается
    // при compaction/trimming — это почтовый ящик для chat_* инструментов и
    // якорь «первого сообщения» анти-галлюцинационного баннера.
    private readonly List<MeetingArchiveEntry> _archive = new();
    private readonly string? _meetingKey;
    private MeetingContextState _state;
    // Сколько сообщений до загруженного архива (после Restore — только хвост
    // журнала в памяти, префикс живёт в jsonl). Номера продолжаются с N+1.
    private int _archiveBase;
    // Абсолютный индекс последнего сообщения, покрытого RollingSummary.
    private int _summarizedThrough;
    // Абсолютный индекс первого сообщения последнего собранного дословного
    // окна (из BuildPlan); 0 — окна ещё не было.
    private int _lastWindowFrom;
    // ===== BB-2.73: полные тексты элементов синхронизированных Telegram-пачек =====
    // В архиве/промпте пачка лежит УСЕЧЁННОЙ (BatchItemMaxChars на элемент,
    // BatchPromptMaxChars на сборку). Исходники хранятся здесь отдельно — их
    // адресно читают chat_read_messages(telegram_item=k) и chat_search_current.
    // [k] — индекс элемента ВНУТРИ пачки, не абсолютный номер сообщения чата.
    // Жёсткие капы памяти: элемент >MaxBatchItemTextChars и/или сумма >MaxSyncedBatchChars
    // сбрасываются в файлы _batchSourcesDir (орига не теряется — читается постранично);
    // в RAM остаются только головы + FileName + честная TotalChars.
    private readonly List<TelegramSyncedBatchItems> _telegramBatches = new();
    private const int MaxSyncedTelegramBatches = 4;
    /// <summary>Потолок текста ОДНОГО элемента в памяти (~100k символов) —
    /// сверху оригинал уходит в файл источников, голова остаётся для поиска.</summary>
    private const int MaxBatchItemTextChars = 100_000;
    /// <summary>Суммарный потолок хранилища в памяти (~400k символов): лишнее
    /// сбрасывается в файлы (самые крупные элементы первыми), головы ≤4k.</summary>
    private const int MaxSyncedBatchChars = 400_000;
    /// <summary>Голова, остающаяся в памяти у элемента, сброшенного по суммарному
    /// потолку (для сниппетов поиска; полный текст — в файле).</summary>
    private const int SpilledHeadChars = 4_096;

    /// <summary>Каталог файлов полных текстов элементов (null — сброс невозможен:
    /// тогда держим голову, но честно помечаем TotalChars>FullText.Length).</summary>
    private string? _batchSourcesDir;

    /// <summary>Зарегистрировать полные тексты элементов пачки (вызывает хост
    /// при синхронизации «общей сводки» в главный чат — до ask, чтобы уже в этом
    /// запросе модель могла дочитать элемент). Повтор с тем же BatchId замещает.
    /// Пределы: ≤<see cref="MaxBatchItemTextChars"/> символов на элемент в памяти,
    /// ≤<see cref="MaxSyncedTelegramBatches"/> пачек и ≤<see cref="MaxSyncedBatchChars"/>
    /// символов суммарно в памяти; сверху — файлы источников, не потеря.</summary>
    public void RegisterTelegramBatch(string batchId, IReadOnlyList<TelegramBatchItemText> items, string? sourceDirectory = null)
    {
        var directory = sourceDirectory ?? _batchSourcesDir;
        var remaining = MaxSyncedBatchChars;
        var capped = new List<TelegramBatchItemText>(items.Count);
        foreach (var item in items)
        {
            var retained = item.FullText.Length <= Math.Min(MaxBatchItemTextChars, remaining)
                ? item : SpillItemToFile(item, directory, Math.Min(SpilledHeadChars, remaining));
            capped.Add(retained);
            remaining -= retained.FullText.Length;
        }
        // Файлы НЕ удаляем на переключении/сбросе/замещении: уже сохранённый
        // sidecar встречи может ссылаться на них (сценарий A→B→A). Жизненный
        // цикл файлов — с самой встречей/её каталогом, не с RAM-составом пачек.
        lock (_lock)
        {
            _batchSourcesDir = directory;
            _telegramBatches.RemoveAll(b => b.BatchId == batchId);
            _telegramBatches.Add(new TelegramSyncedBatchItems(batchId, capped));
            while (_telegramBatches.Count > MaxSyncedTelegramBatches)
                _telegramBatches.RemoveAt(0);
            // Глобальный потолок 400k на ВСЕ пачки в RAM: вытесняем старые
            // целиком; последняя пачка остаётся всегда (источник не теряем).
            while (_telegramBatches.Count > 1
                   && _telegramBatches.Sum(b => b.Items.Sum(i => i.FullText.Length)) > MaxSyncedBatchChars)
                _telegramBatches.RemoveAt(0);
        }
    }


    /// <summary>Сбросить полный текст элемента в файл источников: в памяти
    /// остаётся голова ≤headChars, FileName и честная TotalChars. IO — best
    /// effort: при недоступном каталоге/ошибке возвращаем голову без файла,
    /// но TotalChars всегда отражает истинную длину (потеря не замаскирована).</summary>
    private static TelegramBatchItemText SpillItemToFile(
        TelegramBatchItemText item, string? directory, int headChars)
    {
        var full = item.FullText;
        var total = item.TotalChars > 0 ? item.TotalChars : full.Length;
        var head = full.Length <= headChars ? full : full[..headChars];
        if (directory != null)
        {
            try
            {
                System.IO.Directory.CreateDirectory(directory);
                var fn = $"tg-{Guid.NewGuid():N}.txt";
                System.IO.File.WriteAllText(Path.Combine(directory, fn), full);
                return item with { FullText = head, TotalChars = total, FileName = fn };
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"batch source spill failed: {ex.Message}"); }
        }
        return item with { FullText = head, TotalChars = total };
    }

    /// <summary>Прочитать страницу полного текста элемента: из памяти или из файла
    /// источника (потоково — без удержания всего текста в RAM). FileMissing=true —
    /// файл недоступен (перенос/очистка): отдана доступная голова с флагом.</summary>
    public (string Page, int TotalChars, bool FileMissing) ReadTelegramBatchItemText(
        TelegramBatchItemText item, int offset, int maxChars)
    {
        var total = item.TotalChars > 0 ? item.TotalChars : item.FullText.Length;
        if (item.FileName is { Length: > 0 } fn)
        {
            try
            {
                using var reader = OpenTelegramItemFile(fn);
                if (reader != null)
                {
                    var buffer = new char[8192];
                    var skip = offset;
                    while (skip > 0)
                    {
                        var count = reader.Read(buffer, 0, Math.Min(buffer.Length, skip));
                        if (count == 0) break;
                        skip -= count;
                    }
                    var pageText = new System.Text.StringBuilder(Math.Min(maxChars, 4096));
                    while (pageText.Length < maxChars)
                    {
                        var count = reader.Read(buffer, 0, Math.Min(buffer.Length, maxChars - pageText.Length));
                        if (count == 0) break;
                        pageText.Append(buffer, 0, count);
                    }
                    return (pageText.ToString(), total, false);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            var headPage = offset < item.FullText.Length
                ? item.FullText[offset..Math.Min(offset + maxChars, item.FullText.Length)]
                : "";
            return (headPage, total, true);
        }
        var page = offset < item.FullText.Length
            ? item.FullText[offset..Math.Min(offset + maxChars, item.FullText.Length)]
            : "";
        return (page, total, total > item.FullText.Length);
    }

    internal StreamReader? OpenTelegramItemFile(string fileName) =>
        _batchSourcesDir is { } directory && IsBatchSourceFile(fileName)
            ? File.OpenText(Path.Combine(directory, fileName)) : null;

    private static bool IsBatchSourceFile(string name) => name.Length == 39
        && name.StartsWith("tg-", StringComparison.Ordinal) && name.EndsWith(".txt", StringComparison.Ordinal)
        && Guid.TryParseExact(name.AsSpan(3, 32), "N", out _);

    /// <summary>Найти пачку по id; null/пустой id → ПОСЛЕДНЯЯ синхронизированная
    /// пачка текущего чата. null — пачек в этой встрече ещё не было (или смена
    /// треда/рестарт уже сбросила источники).</summary>
    public TelegramSyncedBatchItems? FindTelegramBatch(string? batchId)
    {
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(batchId))
                return _telegramBatches.LastOrDefault(b => b.BatchId == batchId);
            return _telegramBatches.Count > 0 ? _telegramBatches[^1] : null;
        }
    }

    /// <summary>Приложить сообщение к полному архиву (вызывается только под _lock).</summary>
    private void ArchiveAppend(ChatMessage m)
    {
        var names = m.Images is { Count: > 0 } imgs
            ? imgs.Select(i => i.FileName).ToArray()
            : Array.Empty<string>();
        _archive.Add(new MeetingArchiveEntry(
            _archiveBase + _archive.Count + 1,
            m.Role,
            m.Timestamp,
            m.Content ?? "",
            names.Length > 0,
            names));
        _state.FirstMessagePreview ??=
            ((m.Content ?? "").Length <= 300 ? m.Content ?? "" : (m.Content ?? "")[..300]);
        _state.FirstMessageUnixMs ??= m.Timestamp;
    }

    public MeetingContextManager(string? meetingKey = null, MeetingContextState? restored = null,
        string? batchSourcesDir = null)
    {
        _meetingKey = meetingKey;
        _state = restored ?? new MeetingContextState();
        _batchSourcesDir = batchSourcesDir;
        // FileName-элементы из sidecar читаются постранично из _batchSourcesDir.
        // Полные тексты Telegram-пачек из sidecar встречи — пережили рестарт.
        if (restored?.TelegramBatches is { Count: > 0 } savedBatches)
            _telegramBatches.AddRange(savedBatches);
    }

    /// <summary>Живая копия состояния (для статуса/снапшота).</summary>
    public MeetingContextState State { get { lock (_lock) return Snapshot(); } }

    /// <summary>Добавить завершённую пару (вопрос+ответ) в хвост встречи.</summary>
    public void AddPair(string userText, string answerText)
    {
        var user = ChatMessage.User(userText);
        var assistant = ChatMessage.Assistant(answerText);
        lock (_lock)
        {
            _tail.Add(user);
            _tail.Add(assistant);
            ArchiveAppend(user);
            ArchiveAppend(assistant);
            _state.PairsSinceSummary++;
        }
    }

    /// <summary>То же, но вопрос уже собран (может нести Images — ТЗ image-chat:
    /// в хвосте встречи живут ссылки, payload резолвится при отправке).</summary>
    public void AddPair(ChatMessage user, string answerText)
    {
        var assistant = ChatMessage.Assistant(answerText);
        lock (_lock)
        {
            _tail.Add(user);
            _tail.Add(assistant);
            ArchiveAppend(user);
            ArchiveAppend(assistant);
            _state.PairsSinceSummary++;
        }
    }

    /// <summary>Собрать план запроса: summary-блок + хвост, который помещается
    /// в бюджет вместе с резервом ответа.</summary>
    public ContextPlan BuildPlan(string question, string systemPrompt,
        int maxResponseTokens, string? recallBlock, string? attachmentsBlock,
        string chatModel, string? baseUrl)
    {
        var budget = ContextBudgetResolver.InputBudget(chatModel, baseUrl);
        var reserve = Math.Min(maxResponseTokens, 25000) + ReserveSlack;
        var fixedTokens = ContextBudgetResolver.EstimateTokens(systemPrompt)
            + ContextBudgetResolver.EstimateTokens(recallBlock)
            + ContextBudgetResolver.EstimateTokens(attachmentsBlock)
            + ContextBudgetResolver.EstimateTokens(question);

        lock (_lock)
        {
            var totalMessages = _archiveBase + _archive.Count;
            var capacity = budget - reserve - fixedTokens;
            // Пробный прогон без summary-токенов — нужен только для границ окна;
            // реальный capacity вычитаем уже после сборки баннера покрытия.
            var tail = TakeTailWithin(capacity);
            _lastWindowFrom = totalMessages - tail.Count + 1;
            var coverage = ContextSummarizer.BuildCoverageBlock(
                totalMessages,
                _lastWindowFrom,
                _archive.Count > 0 ? _archive.Count - tail.Count : 0,
                _summarizedThrough,
                _state.RollingSummary,
                _state.FirstMessagePreview,
                _state.FirstMessageUnixMs,
                _archiveBase,
                _state.EarlyContextDropped);
            // Баннер покрытия ПОЛНОСТЬЮ заменяет голую сводку в system-блоке:
            // модель видит «видишь #K..#N из N» вместо ложного «вижу всё».
            var summaryBlock = coverage ?? _state.RollingSummary;
            var summaryTokens = ContextBudgetResolver.EstimateTokens(summaryBlock);
            // Хвост: последние сообщения, но не меньше VerbatimTailPairs*2
            // (пока они покрыты сводкой — дословный хвост только сверх покрытого).
            capacity = budget - reserve - fixedTokens - summaryTokens;
            tail = TakeTailWithin(capacity);
            _lastWindowFrom = totalMessages - tail.Count + 1;
            var estimated = fixedTokens + summaryTokens + Estimate(tail);
            // Триггер фоновой сводки: заполнение >60% ИЛИ непокрытые пары хвоста
            // сами не влезают в бюджет — сворачиваем старое заранее.
            var schedule = ShouldSummarize(estimated, budget);
            return new ContextPlan(summaryBlock, tail, estimated, budget, schedule);
        }
    }

    /// <summary>
    /// Снимок пар, которые можно свернуть в сводку: всё, кроме последних
    /// VerbatimTailPairs пар. Возвращает КОПИЮ на момент вызова: реплики, пришедшие
    /// во время генерации сводки, в снимок не попадают и в <see cref="PublishSummary"/>
    /// удаляются только они (см. coveredPairs) — mid-flight сообщения выживают.
    /// </summary>
    public List<ChatMessage> TakeSummarizableSnapshot()
    {
        lock (_lock)
        {
            var pairs = _tail.Count / 2;
            var take = Math.Max(0, pairs - VerbatimTailPairs) * 2;
            return _tail.GetRange(0, take);
        }
    }

    /// <summary>
    /// Опубликовать готовую сводку и удалить покрытые ею пары из хвоста.
    /// Удаляется РОВНО снимок, снятый в <see cref="TakeSummarizableSnapshot"/>
    /// (<paramref name="coveredPairs"/> пар): реплики, пришедшие во время сводки,
    /// остаются в хвосте и уйдут в следующую — их нельзя терять молча.
    /// </summary>
    public void PublishSummary(string summary, int coveredPairs)
    {
        lock (_lock)
        {
            _state.RollingSummary = summary;
            _state.LastSummaryUtc = DateTime.UtcNow;
            _state.PairsSinceSummary = 0;
            _state.SummaryInFlight = false;
            // Удаляется РОВНО снимок (coveredPairs пар) — он всё ещё является
            // ПРЕФИКСОМ _tail: реплики только добавляются в конец, а
            // TakeSummarizableSnapshot снимал первые пары на момент вызова.
            // Климпить по «tail минус дословное окно» НЕЛЬЗЯ: mid-flight пары,
            // пришедшие во время генерации, иначе попали бы под удаление,
            // не находясь в сводке (аудит §8.2 — молчаливая потеря реплик).
            var drop = Math.Min(Math.Max(0, coveredPairs) * 2, _tail.Count);
            if (drop > 0)
            {
                // Префикс _tail после удаления снимка сводкой НЕ покрыт —
                // эти пары уйдут в следующую сводку, молча не выбрасываем.
                _tail.RemoveRange(0, drop);
                _coveredFrontMsgs = 0;
            }
            // Абсолютная граница сводки: _tail — суффикс _archive, значит
            // последнее удалённое сообщение = конец архива минус живой хвост.
            _summarizedThrough = Math.Max(_summarizedThrough,
                _archiveBase + _archive.Count - _tail.Count);
            _state.SummarizedThroughIndex = _summarizedThrough;
            _state.SummaryCoveredPairs += Math.Max(0, coveredPairs);
            // Сводка покрыла ранний контекст → «недоступной» части больше нет.
            _state.EarlyContextDropped = false;
        }
    }
    /// <summary>Отметить факт запуска сводки (не больше 1 на встречу).</summary>
    public bool TryMarkSummaryInFlight()
    {
        lock (_lock)
        {
            if (_state.SummaryInFlight) return false;
            _state.SummaryInFlight = true;
            return true;
        }
    }

    /// <summary>Подсадка состояния после перезапуска: сводка из sidecar + хвост,
    /// восстановленный из jsonl-журнала. Вызывается ОДИН раз на старте, до первого
    /// Append — иначе свежие пары затирает парами прошлой сессии.</summary>
    public void Restore(MeetingContextState? state, IReadOnlyList<(string Question, string Answer)> tailPairs,
        string? sourceDirectory = null)
    {
        lock (_lock)
        {
            _state = state ?? new MeetingContextState();
            if (sourceDirectory != null) _batchSourcesDir = sourceDirectory;
            _coveredFrontMsgs = 0;
            _tail.Clear();
            _archive.Clear();
            _summarizedThrough = Math.Max(0, _state.SummarizedThroughIndex);
            _lastWindowFrom = 0;
            // Нумерация продолжается: в память загружается только дословный
            // хвост журнала, а TotalMessages в state — полная длина прошлой
            // сессии. Префикс остаётся в jsonl-журнале; инструменты честно
            // показывают «загружено X из N».
            _archiveBase = Math.Max(0, _state.TotalMessages - tailPairs.Count * 2);
            foreach (var (q, a) in tailPairs)
            {
                var user = new ChatMessage("user", q, null);
                var assistant = new ChatMessage("assistant", a, null);
                _tail.Add(user);
                _tail.Add(assistant);
                ArchiveAppend(user);
                ArchiveAppend(assistant);
            }
            // Восстановленный хвост не считаем «новыми парами» — иначе первая
            // же пара после рестарта триггered бы сводку по старому материалу.
            _state.PairsSinceSummary = 0;
            _state.SummaryInFlight = false;
            // Источники пачек персистятся в sidecar — восстанавливаем вместе с состоянием.
            _telegramBatches.Clear();
            if (_state.TelegramBatches is { Count: > 0 } restoredBatches)
                _telegramBatches.AddRange(restoredBatches);
            // Файлы источников сохраняются: sidecar уже может ссылаться на них.
        }
    }

    /// <summary>Снять флаг сводки после ошибки/отмены.</summary>
    public void MarkSummaryDone() { lock (_lock) _state.SummaryInFlight = false; }

    /// <summary>Хвост переполнен до первой сводки — старое пришлось отбросить.
    /// Запрос снабжается пометкой «часть раннего контекста недоступна».</summary>
    public void MarkEarlyContextDropped() { lock (_lock) _state.EarlyContextDropped = true; }

    /// <summary>Полный сброс (новая встреча / очистка истории).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _tail.Clear();
            _archive.Clear();
            _archiveBase = 0;
            _summarizedThrough = 0;
            _lastWindowFrom = 0;
            _coveredFrontMsgs = 0;
            _telegramBatches.Clear();
            _state = new MeetingContextState();
        }
    }

    private bool ShouldSummarize(int estimatedTokens, int budget)
    {
        if (_state.SummaryInFlight) return false;
        if (_state.PairsSinceSummary < MinPairsBetweenSummaries) return false;
        if (DateTime.UtcNow - _state.LastSummaryUtc < MinSummaryInterval) return false;
        var pairs = _tail.Count / 2;
        if (pairs <= VerbatimTailPairs) return false;
        // Триггер: 60% входного бюджета ИЛИ пары уже выталкиваются из
        // дословного хвоста — сворачиваем заранее, пока контекст не потерян.
        return estimatedTokens >= budget * TriggerFraction
            || pairs - VerbatimTailPairs >= 1;
    }

    private int _coveredFrontMsgs;

    private List<ChatMessage> TakeTailWithin(int capacityTokens)
    {
        // В запрос идёт ТОЛЬКО последние VerbatimTailPairs пар (дословный
        // свежий хвост). Старшее покрывается RollingSummary; если сводки
        // ещё нет — старшее отбрасывается с флагом EarlyContextDropped
        // («часть раннего контекста пока недоступна»), а триггер сводки
        // ловит это по заполнению бюджета на следующих запросах.
        var tail = new List<ChatMessage>();
        var maxItems = Math.Min(_tail.Count, VerbatimTailPairs * 2);
        var used = 0;
        for (int i = _tail.Count - 1; i >= 0 && tail.Count < maxItems; i--)
        {
            var m = _tail[i];
            var t = ContextBudgetResolver.EstimateTokens(m.Content);
            if (used + t > capacityTokens)
            {
                // BB-2.73: крупное свежее сообщение (например, пачка транскриптов
                // из Telegram) не выкидываем бесследно — при достаточном остатке
                // бюджета кладём в хвост его усечённую КОПИЮ с маркером. Оригинал
                // в _tail/_archive не трогаем: вернувшись на модель с большим
                // окном (или через chat_search/chat_read), полный текст доступен.
                var remaining = capacityTokens - used;
                if (remaining >= TruncationMinTokens)
                {
                    tail.Insert(0, m with { Content = TruncateToTokens(m.Content, remaining) });
                    break; // усечённая копия съела остаток бюджета — конец окна
                }
                if (tail.Count > 0) break;
                // Бюджет крошечный и хвост пуст — «≥1 сообщение всегда»: целиком.
            }
            tail.Insert(0, m);
            used += t;
        }
        var dropped = _tail.Count - tail.Count;
        if (dropped > 0)
        {
            // §8.2: молча удаляем ТОЛЬКО то, что уже покрыто сводкой (начало
            // хвоста после Restore). Непокрытые сводкой сообщения остаются в
            // _tail до следующей публикации — иначе ранние реплики теряются
            // без следа (mid-flight и просто «ещё не сведённые» пары).
            var silentMin = Math.Min(dropped, _coveredFrontMsgs);
            if (silentMin > 0)
            {
                _tail.RemoveRange(0, silentMin);
                _coveredFrontMsgs -= silentMin;
            }
            var truncated = dropped - silentMin;
            if (truncated > 0)
            {
                // Старшее выпало из дословного хвоста, но сводка его ещё не
                // покрыла — честный флаг («часть раннего контекста недоступна»),
                // а не тихая потеря. Триггер сводки покроет их на следующем чанке.
                _state.EarlyContextDropped = true;
            }
            // Аварийный предохранитель памяти: если сводка хронически падает,
            // _tail не должен расти бесконечно — режем САМОЕ старое с флагом.
            if (_tail.Count > HardTailCapMsgs)
            {
                var extra = _tail.Count - HardTailCapMsgs;
                _tail.RemoveRange(0, extra);
                _coveredFrontMsgs = Math.Max(0, _coveredFrontMsgs - extra);
                _state.EarlyContextDropped = true;
            }
        }
        return tail;
    }

    /// <summary>Усечь текст до <paramref name="tokenBudget"/> токенов (оценка
    /// ~4 симв/токен) и добавить маркер сокращения. Результат по оценке
    /// не превышает бюджет; исходная строка не изменяется.</summary>
    private static string TruncateToTokens(string content, int tokenBudget)
    {
        var charBudget = Math.Max(0, tokenBudget * 4 - TruncatedForWindowMarker.Length);
        if (content.Length <= charBudget) return content;
        // Не разрываем суррогатную пару на границе среза.
        if (charBudget > 0 && char.IsHighSurrogate(content[charBudget - 1])) charBudget--;
        return content[..charBudget] + TruncatedForWindowMarker;
    }

    private static int Estimate(IReadOnlyList<ChatMessage> msgs)
    {
        var s = 0;
        foreach (var m in msgs) s += ContextBudgetResolver.EstimateTokens(m.Content);
        return s;
    }

    // ===== BB-2.56: публичный доступ к полному архиву (read-only) =====

    /// <summary>Полная длина текущего чата (включая выгруженный после рестарта
    /// префикс журнала): абсолютный номер последнего сообщения N.</summary>
    public int TotalMessageCount { get { lock (_lock) return _archiveBase + _archive.Count; } }

    /// <summary>Абсолютный индекс последнего сообщения, покрытого RollingSummary (0 — сводки нет).</summary>
    public int SummarizedThroughIndex { get { lock (_lock) return _summarizedThrough; } }

    /// <summary>Сколько сообщений предшествует загруженному в память архиву
    /// (после рестарта — хвост журнала). 0 — архив с самого начала.</summary>
    public int ArchiveBaseIndex { get { lock (_lock) return _archiveBase; } }

    /// <summary>Абсолютный индекс первого сообщения последнего дословного окна
    /// (собран в BuildPlan); 0 — окна ещё не собиралось.</summary>
    public int PromptWindowFrom { get { lock (_lock) return _lastWindowFrom; } }

    /// <summary>Разметила ли встреча потерю раннего контекста до первой сводки.</summary>
    public bool EarlyContextDropped { get { lock (_lock) return _state.EarlyContextDropped; } }

    /// <summary>Снимок всего загруженного архива (копия под lock). Неизменяемый,
    /// с абсолютной нумерацией — для chat_search_current / chat_get_outline.</summary>
    public IReadOnlyList<MeetingArchiveEntry> ArchiveSnapshot()
    {
        lock (_lock) return _archive.ToArray();
    }

    /// <summary>Вернуть записи архива по абсолютным индексам [fromIndex..fromIndex+count-1]
    /// (обе границы clamp'ятся к загруженному диапазону). Сообщения раньше
    /// ArchiveBaseIndex живут в журнале и сюда не попадают.</summary>
    public IReadOnlyList<MeetingArchiveEntry> ArchiveRange(int fromIndex, int count)
    {
        lock (_lock)
        {
            var first = _archiveBase + 1;
            var last = _archiveBase + _archive.Count;
            if (count <= 0 || _archive.Count == 0 || fromIndex > last || fromIndex + count - 1 < first)
                return Array.Empty<MeetingArchiveEntry>();
            var start = Math.Max(fromIndex, first) - _archiveBase;
            var take = Math.Min(count, last - Math.Max(fromIndex, first) + 1);
            return _archive.GetRange(start - 1, take).ToArray();
        }
    }

    private MeetingContextState Snapshot() => new()
    {
        RollingSummary = _state.RollingSummary,
        SummaryCoveredPairs = _state.SummaryCoveredPairs,
        PairsSinceSummary = _state.PairsSinceSummary,
        LastSummaryUtc = _state.LastSummaryUtc,
        EarlyContextDropped = _state.EarlyContextDropped,
        TotalMessages = _archiveBase + _archive.Count,
        SummarizedThroughIndex = _summarizedThrough,
        FirstMessagePreview = _state.FirstMessagePreview,
        FirstMessageUnixMs = _state.FirstMessageUnixMs,
        TelegramBatches = _telegramBatches.Count > 0 ? _telegramBatches.ToList() : null,
    };
}

/// <summary>
/// Буфер речи за период паузы LLM: реплики продолжают приходить от STT и
/// копятся здесь (пузыри транскрипта при этом показываются сразу). На снятии
/// паузы буфер превращается в ОДИН контекстный запрос — очереди ответов
/// на старые фразы нет.
/// </summary>
public sealed class LlmPauseBuffer
{
    private readonly object _lock = new();
    private readonly List<(DateTime At, string Label, string Text, string[]? ImageIds)> _items = new();

    /// <summary>Добавить реплику, пришедшую во время паузы.
    /// imageIds — картинки, отправленные с репликой (буферизуются вместе с текстом,
    /// спека image-chat §9: пауза LLM буферизует снапшот с imageIds).</summary>
    public void Add(string label, string text, string[]? imageIds = null)
    {
        lock (_lock) _items.Add((DateTime.Now, label, text, imageIds));
    }

    public bool IsEmpty { get { lock (_lock) return _items.Count == 0; } }

    /// <summary>Бросить накопленное (новая встреча/очистка истории).</summary>
    public void Clear() { lock (_lock) _items.Clear(); }

    /// <summary>Все imageIds накопленных реплик в порядке добавления (для слива
    /// одним запросом — картинки периода паузы едут вместе с объединённым текстом).</summary>
    public IReadOnlyList<string> SnapshotImageIds()
    {
        lock (_lock)
            return _items.Where(i => i.ImageIds is { Length: > 0 })
                         .SelectMany(i => i.ImageIds!).ToList();
    }

    /// <summary>Один объединённый текст периода паузы для LLM (или null, если пусто).
    /// Формат: метка-инструкция + строки «[Динамик] …» — модель отвечает на
    /// актуальный последний вопрос с учётом всего периода. Текст инструкции — ТОЛЬКО
    /// для LLM, в чат/журнал он не попадает (см. App.DrainPauseBufferAsync).</summary>
    public string? DrainAsSingleRequest(out int itemCount)
    {
        lock (_lock)
        {
            itemCount = _items.Count;
            if (_items.Count == 0) return null;
            var sb = new System.Text.StringBuilder();
            sb.Append("[Пока LLM был выключен/на паузе, в разговоре прозвучало — ответь на самый актуальный/последний вопрос с учётом всего этого контекста:]\n");
            foreach (var (_, label, text, _) in _items)
                sb.Append(label).Append(' ').Append(text).Append('\n');
            _items.Clear();
            return sb.ToString().TrimEnd();
        }
    }
}

