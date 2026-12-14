using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BrainstormBuddy.Memory;

namespace BrainstormBuddy.Transcription;

/// <summary>Одна строка live-журнала встречи (jsonl). r — роль: question/user/answer.</summary>
public sealed class MeetingJournalLine
{
    [JsonPropertyName("t")] public string Ts { get; set; } = "";
    [JsonPropertyName("r")] public string Role { get; set; } = "";
    [JsonPropertyName("x")] public string Text { get; set; } = "";
    /// <summary>Speaker diarization id ("S1"..). Отсутствует в старых файлах → null.</summary>
    [JsonPropertyName("speaker")] public string? Speaker { get; set; }
    /// <summary>Стабильный id сообщения (для image_links и восстановления
    /// незавершённой отправки). Отсутствует в старых файлах → null.</summary>
    [JsonPropertyName("mid")] public string? MessageId { get; set; }
    /// <summary>imageIds изображений сообщения (img-*, см. IChatImageStore).
    /// Реплика без текста, но с ImageIds — полноценная (картинки без вопроса).
    /// Отсутствует в старых файлах → null.</summary>
    [JsonPropertyName("imgs")] public string[]? ImageIds { get; set; }
    /// <summary>Источник реплики: «omni» — голосовая сессия Omni, «main» —
    /// основной LLM-агент. Отсутствует в старых файлах → null (метка «ИИ»).</summary>
    [JsonPropertyName("src")] public string? Source { get; set; }
    [JsonPropertyName("sources"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? SourceDetails { get; set; }
    /// <summary>Сворачиваемые секции Telegram-файлов пузыря вопроса
    /// (транскрипты/превью пачки, BrainstormBuddy.Telegram). Отсутствует в старых
    /// файлах → null; при возврате в тред восстанавливаются на QaPair.</summary>
    [JsonPropertyName("sp"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BrainstormBuddy.Telegram.TelegramSpoilerBlock>? Spoilers { get; set; }
    /// <summary>Раскладка группового поста изображений (chat_post_image items):
    /// vertical|horizontal|grid. Одиночные посты и старые файлы → null
    /// (дефолтная горизонтальная лента).</summary>
    [JsonPropertyName("iml"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImageLayout { get; set; }
    /// <summary>Подписи изображений пачки, по индексу ImageIds — показываются
    /// под миниатюрами в пузыре. Отсутствует в старых файлах → null.</summary>
    [JsonPropertyName("imc"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? ImageCaptions { get; set; }
}

/// <summary>Метаданные встречи (sidecar &lt;id&gt;.meta.json) + производные для списка в UI.</summary>
public sealed class MeetingInfo
{
    public string Id { get; set; } = "";
    public string JournalPath { get; set; } = "";
    public DateTime StartedAt { get; set; }
    public DateTime LastLineAt { get; set; }
    public int LineCount { get; set; }
    public string FirstLine { get; set; } = "";
    public string Summary { get; set; } = "";
    /// <summary>Осмысленное название встречи: мгновенный фолбэк из первой
    /// содержательной реплики, позже переписывается авто-титулом LLM
    /// (MemoryJobHandlers.PushJournalTitle → SetTitle). Пусто = голая дата.
    /// Отсутствует в старых sidecar → пустая строка.</summary>
    public string Title { get; set; } = "";
    /// <summary>Титул выбран пользователем вручную (thread_rename →
    /// <see cref="SetTitle"/> manual:true) — авто-титул summarize-джобы его
    /// больше не переписывает. Отсутствует в старых sidecar → false.</summary>
    public bool TitleManual { get; set; }
    public string? SummaryCheckpointJson { get; set; }
    /// <summary>Сериализованный MeetingContextState (BrainstormBuddy.Context):
    /// накопительная сводка + прогресс фоновой сводки встречи. Переживает
    /// перезапуск приложения — свежий хвост реплик всегда в самом журнале.</summary>
    public string? ContextStateJson { get; set; }

    // ── Производные для списка (считать строки в XAML-биндингах хрупко). ──
    /// <summary>Число прикреплённых файлов встречи: заполняет UI из
    /// AttachmentStore.CountByMeeting(), в sidecar не сериализуется.</summary>
    [JsonIgnore] public int AttachmentCount { get; set; }
    /// <summary>Число изображений встречи: заполняет UI из
    /// IChatImageStore (GetForMeeting), в sidecar не сериализуется.</summary>
    [JsonIgnore] public int ImageCount { get; set; }
    /// <summary>Бейдж «📎 N» — устаревший текстовый вариант; UI рисует векторную
    /// скрепку (GeoPaperclip) + AttachmentCount. Оставлен как источник числа.</summary>
    [JsonIgnore] public string ListAttachments => AttachmentCount > 0 ? $"📎 {AttachmentCount}" : "";

    /// <summary>Строка 1 списка: осмысленный титул, иначе дата (старое поведение).</summary>
    [JsonIgnore] public string DisplayTitle =>
        !string.IsNullOrWhiteSpace(Title) ? Title : ListTitle;

    /// <summary>Строка 2 списка: дата · длительность · реплик · вложения.</summary>
    [JsonIgnore] public string MetaLine
    {
        get
        {
            var clip = AttachmentCount > 0 ? $" · 📎 {AttachmentCount}" : "";
            return $"{ListTitle} · {DurationText} · {UiText.Tr("реплик", "lines")}: {LineCount}{clip}";
        }
    }

    /// <summary>Строка 3 списка: превью первой реплики — только если отличается
    /// от титула (иначе дубль одной и той же строки подряд).</summary>
    [JsonIgnore] public string PreviewLine
    {
        get
        {
            if (string.IsNullOrWhiteSpace(FirstLine)) return "";
            var fl = FirstLine.Length > 120 ? FirstLine[..120] + "…" : FirstLine;
            return !string.IsNullOrWhiteSpace(Title)
                && fl.StartsWith(Title, StringComparison.OrdinalIgnoreCase) ? "" : fl;
        }
    }

    /// <summary>Есть ли отдельная строка превью (привязка видимости в XAML).</summary>
    [JsonIgnore] public bool HasPreview => PreviewLine.Length > 0;

    [JsonIgnore] public string DurationText
    {
        get
        {
            var d = LastLineAt - StartedAt;
            return d.TotalHours >= 1
                ? UiText.Tr($"{(int)d.TotalHours} ч {d.Minutes} мин", $"{(int)d.TotalHours} h {d.Minutes} min")
                : UiText.Tr($"{Math.Max(0, (int)d.TotalMinutes)} мин", $"{Math.Max(0, (int)d.TotalMinutes)} min");
        }
    }

    [JsonIgnore] public string ListTitle => StartedAt.ToString("dd.MM.yyyy HH:mm");
    [JsonIgnore] public string ListSubtitle
    {
        get
        {
            var tail = string.IsNullOrEmpty(FirstLine) ? "" : $" · {FirstLine}";
            return $"{DurationText} · {UiText.Tr("реплик", "lines")}: {LineCount}{tail}";
        }
    }
}

/// <summary>
/// Краш-безопасный журнал живого транскрипта: каждая завершённая реплика
/// (question/user/answer, включая финал стрим-ответа) НЕМЕДЛЕННО дописывается строкой
/// JSONL в %APPDATA%\BrainstormBuddy\meetings\&lt;timestamp&gt;.jsonl. Запись идёт
/// append-open → write → close → WriteThrough на каждую реплику (~1/5с), поэтому при
/// убийстве процесса на диске остаётся всё до последней реплики. Файл write-only:
/// ничего не держим в памяти, кроме пути и счётчиков.
/// Граница встречи = ResetConversation() («новый чат»/кнопка стирания): следующая
/// реплика начинает новый jsonl-файл. Рядом пишется sidecar &lt;id&gt;.meta.json
/// (длительность, первая реплика, саммари) — список окна истории не парсит журналы.
/// </summary>
public sealed class MeetingTranscriptStore
{
    private static readonly JsonSerializerOptions LineOpts = new();
    private static readonly JsonSerializerOptions MetaOpts = new() { WriteIndented = true };

    private readonly object _lock = new();
    private readonly string _dir;

    private string? _currentId;
    private long _threadGeneration;
    private string? _currentPath;
    private MeetingInfo? _currentInfo;
    private DateTime _currentStart;
    private DateTime _lastLineAt;

    public MeetingTranscriptStore(string appDataDir)
    {
        _dir = Path.Combine(appDataDir, "meetings");
        System.IO.Directory.CreateDirectory(_dir);
    }

    public string Directory => _dir;

    public string BatchSourceDirectory(string meetingId)
    {
        if (string.IsNullOrWhiteSpace(meetingId) || meetingId is "." or ".."
            || meetingId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Path.GetFileName(meetingId) != meetingId)
            throw new ArgumentException("Invalid meeting ID", nameof(meetingId));
        return Path.Combine(_dir, "batch-sources", meetingId);
    }

    /// <summary>Id текущей встречи (null — журнал ещё не создан лениво в Append /
    /// EnsureCurrentMeeting). Вложения чата привязываются к этому id — это НЕ
    /// mem_meetings.id из memory.db.</summary>
    public string? CurrentId
    {
        get { lock (_lock) return _currentId; }
    }

    /// <summary>Changes on a logical thread switch, not when the current thread gets its first journal file.</summary>
    public long ThreadGeneration
    {
        get { lock (_lock) return _threadGeneration; }
    }

    /// <summary>
    /// Гарантировать существование текущего файла встречи и вернуть его id.
    /// Идемпотентно: встреча создаётся один раз и переиспользуется до
    /// BeginNewMeeting()/Delete(). Используется UI вложений: прикрепление файла
    /// не должно ждать первой реплики, а фиктивная строка в журнале запрещена —
    /// создаём пустой .jsonl + sidecar с LineCount=0.
    /// </summary>
    public string EnsureCurrentMeeting()
    {
        lock (_lock)
            return EnsureFileLocked();
    }


    /// <summary>Путь текущего jsonl-файла встречи (null — файл ещё не создан лениво
    /// в Append). Memory-слой пишет его в mem_meetings.journal_path.</summary>
    public string? CurrentPath
    {
        get { lock (_lock) return _currentPath; }
    }

    /// <summary>Следующая реплика начнёт НОВЫЙ файл встречи (вызов при сбросе диалога).</summary>
    public void BeginNewMeeting()
    {
        lock (_lock)
        {
            _threadGeneration++;
            _currentId = null;
            _currentPath = null;
            _currentInfo = null;
        }
    }

    /// <summary>Дописать завершённую реплику в живой журнал. Потокобезопасно, best-effort.
    /// Реплика без текста, но с imageIds (картинки без вопроса) — полноценная строка;
    /// пустой text без imageIds по-прежнему пропускается. messageId — стабильный id
    /// сообщения для image_links и восстановления прерванной отправки.</summary>
    public void Append(string role, string text, string? speaker = null,
        string? messageId = null, string[]? imageIds = null, string? source = null,
        IReadOnlyList<string>? sourceDetails = null,
        IReadOnlyList<BrainstormBuddy.Telegram.TelegramSpoilerBlock>? spoilers = null,
        string? imageLayout = null, string[]? imageCaptions = null)
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(text) && imageIds is not { Length: > 0 }) return;
            try { TryAppendTo(EnsureFileLocked(), role, text, speaker, messageId, imageIds, source, sourceDetails, spoilers, imageLayout, imageCaptions); }
            catch (IOException) { /* Live capture must survive an unavailable journal. */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Append to the originating journal without changing the visible thread. Never recreate a deleted thread.</summary>
    public bool TryAppendTo(string journalId, string role, string text, string? speaker = null,
        string? messageId = null, string[]? imageIds = null, string? source = null,
        IReadOnlyList<string>? sourceDetails = null,
        IReadOnlyList<BrainstormBuddy.Telegram.TelegramSpoilerBlock>? spoilers = null,
        string? imageLayout = null, string[]? imageCaptions = null)
    {
        if (string.IsNullOrWhiteSpace(text) && imageIds is not { Length: > 0 }) return false;
        if (string.IsNullOrEmpty(journalId) || journalId is "." or ".." ||
            journalId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Path.GetFileName(journalId) != journalId) return false;
        try
        {
            lock (_lock)
            {
                var path = Path.Combine(_dir, journalId + ".jsonl");
                if (!File.Exists(path)) return false;
                var live = _currentId == journalId;
                var info = live ? _currentInfo : LoadInfo(journalId) ?? ScanJournal(path);
                if (info == null) return false;

                var now = DateTime.Now;
                var trimmed = text?.Trim() ?? "";
                var line = JsonSerializer.Serialize(new MeetingJournalLine
                {
                    Ts = now.ToString("HH:mm:ss"),
                    Role = role,
                    Text = trimmed,
                    Source = source,
                    Speaker = speaker,
                    MessageId = messageId,
                    SourceDetails = sourceDetails is { Count: > 0 } ? sourceDetails : null,
                    ImageIds = imageIds is { Length: > 0 } ? imageIds : null,
                    Spoilers = spoilers is { Count: > 0 } ? spoilers.ToList() : null,
                    ImageLayout = string.IsNullOrWhiteSpace(imageLayout) ? null : imageLayout.Trim(),
                    ImageCaptions = imageCaptions is { Length: > 0 } ? imageCaptions : null
                }, LineOpts);

                // WriteThrough: байты уходят на диск сразу — kill -9 процесса не теряет реплику.
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write,
                           FileShare.Read, 4096, FileOptions.WriteThrough))
                {
                    fs.Seek(0, SeekOrigin.End);
                    using var w = new StreamWriter(fs, new UTF8Encoding(true));
                    w.WriteLine(line);
                }

                if (live) _lastLineAt = now;
                info.LastLineAt = now;
                info.LineCount++;
                if (info.FirstLine.Length == 0 && trimmed.Length > 0)
                    info.FirstLine = trimmed.Replace("\r", " ").Replace('\n', ' ');
                // Мгновенный фолбэк-титул из первой содержательной пользовательской
                // реплики: встреча в истории сразу названа по теме, а не голой датой,
                // ещё до ответа LLM. Не затирает ни ручной, ни LLM-титул и не
                // placeholder, уже проставленный другим путём.
                if (info.Title.Length == 0 && trimmed.Length > 0
                    && (role == "user" || role == "question"))
                {
                    var t = FallbackTitle(trimmed);
                    if (t.Length > 0) info.Title = t;
                }
                WriteMetaLocked(info);
                return true;
            }
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Ленивое создание файла встречи (общая часть Append и EnsureCurrentMeeting).
    /// Возвращает id; при повторном вызове просто отдаёт существующий.
    /// Вызывается строго под _lock.
    /// </summary>
    private string EnsureFileLocked()
    {
        if (_currentPath != null)
            return _currentId!;
        return CreateNewFileLocked();
    }

    /// <summary>Создание файла новой встречи. Вызывается строго под _lock.</summary>
    private string CreateNewFileLocked()
    {
        // Первая запись встречи — создаём файл, имя = момент старта.
        _currentStart = DateTime.Now;
        _lastLineAt = _currentStart;
        // Две встречи в одну секунду (сбросили и тут же заговорили) → суффикс -2, -3…
        var id = _currentStart.ToString("yyyy-MM-dd_HH-mm-ss");
        var path = Path.Combine(_dir, id + ".jsonl");
        for (int n = 2; File.Exists(path); n++)
        {
            id = $"{_currentStart:yyyy-MM-dd_HH-mm-ss}-{n}";
            path = Path.Combine(_dir, id + ".jsonl");
        }
        _currentId = id;
        _currentPath = path;
        _currentInfo = new MeetingInfo
        {
            Id = id,
            JournalPath = path,
            StartedAt = _currentStart,
            LastLineAt = _currentStart
        };
        // Пустой журнал + sidecar на диске сразу: встреча видна в истории ещё
        // до первой реплики (например, когда к ней прикрепили только файл).
        File.WriteAllText(path, "", new UTF8Encoding(true));
        WriteMetaLocked(_currentInfo);
        return id;
    }

    /// <summary>
    /// BB-083 «возврат к прошлому треду»: переключить live-журнал на существующий
    /// файл. Следующие Append допишутся в конец ТОГО ЖЕ .jsonl (не перезаписывают
    /// и не создают файл-сироту); sidecar продолжает счётчики с накопленных.
    /// Возвращает id возобновлённой встречи или null — путь вне папки meetings/
    /// либо не .jsonl (файл ещё не созданный Append пойдёт обычным путём, стор
    /// его НЕ привяжет — сироты не рождаются, файл создаётся на месте старого).
    /// </summary>
    public string? ResumeJournal(string journalPath)
    {
        if (string.IsNullOrWhiteSpace(journalPath)) return null;
        try
        {
            lock (_lock)
            {
                var full = Path.GetFullPath(journalPath);
                var dir = Path.GetDirectoryName(full);
                // Принимаем только журналы своей папки: чужой путь — это не
                // встреча этого стора, привязывать его как «текущую» нельзя.
                if (!string.Equals(dir?.TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar), _dir, StringComparison.OrdinalIgnoreCase))
                    return null;
                if (!full.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                    return null;

                var id = Path.GetFileNameWithoutExtension(full);
                if (!File.Exists(full))
                {
                    // Журнал ещё не существует (тред только создан): создаём
                    // пустой файл + sidecar, чтобы встреча не висела сиротой.
                    _currentStart = DateTime.Now;
                    _lastLineAt = _currentStart;
                    _currentId = id;
                    _threadGeneration++;
                    _currentPath = full;
                    _currentInfo = new MeetingInfo
                    {
                        Id = id, JournalPath = full,
                        StartedAt = _currentStart, LastLineAt = _currentStart
                    };
                    File.WriteAllText(full, "", new UTF8Encoding(true));
                    WriteMetaLocked(_currentInfo);
                    return id;
                }

                // Восстанавливаем meta: sidecar есть → берём его счётчики/титул,
                // нет → сканируем журнал (LineCount/FirstLine/LastLineAt).
                var info = LoadInfo(id) ?? ScanJournal(full) ?? new MeetingInfo
                {
                    Id = id, JournalPath = full,
                    StartedAt = File.GetCreationTime(full),
                    LastLineAt = File.GetLastWriteTime(full)
                };
                info.Id = id;
                info.JournalPath = full;

                _currentId = id;
                _threadGeneration++;
                _currentPath = full;
                _currentInfo = info;
                _currentStart = info.StartedAt;
                _lastLineAt = info.LastLineAt;
                return id;
            }
        }
        catch { return null; }
    }

    /// <summary>Сохранить резюме и его прогресс, не откатывая состояние живой встречи.</summary>
    public void SaveInfo(MeetingInfo info)
    {
        lock (_lock)
        {
            var live = _currentInfo?.Id == info.Id ? _currentInfo : null;
            if (live != null)
            {
                info.LineCount = live.LineCount;
                info.LastLineAt = live.LastLineAt;
                info.FirstLine = live.FirstLine;
                info.ContextStateJson = live.ContextStateJson;
                // Титул: старые данные вызывающего не должны затереть уже
                // живой. Ручной титул (TitleManual) — вообще безусловно:
                // живой объект — единственный носитель свежего ручного имени.
                if (live.TitleManual
                    || string.IsNullOrWhiteSpace(info.Title)
                    || MemoryMeetingTitleHelper.IsPlaceholderTitle(info.Title)
                    || MemoryMeetingTitleHelper.IsGenericThreadTitle(info.Title))
                    info.Title = live.Title;
                // Флаг ручного титула «липкий»: старый объект вызывающего не
                // должен его снять (иначе авто-титул снова начал бы писать).
                if (live.TitleManual) info.TitleManual = true;
            }
            WriteMeta(info);
            if (live != null)
            {
                live.Summary = info.Summary;
                live.Title = info.Title;
                live.SummaryCheckpointJson = info.SummaryCheckpointJson;
            }
        }
    }

    /// <summary>Проставить осмысленный титул встрече в sidecar. Тихий no-op для
    /// пустого/placeholder-титула и неизвестной встречи. Живой встрече пишет в
    /// _currentInfo (SaveInfo его не перетрёт — Title копируется из live).
    /// <paramref name="manual"/>=true — ручное переименование (thread_rename):
    /// эвристика «мусорного титула» пропускается (смысл названия решает владелец),
    /// титул помечается <see cref="MeetingInfo.TitleManual"/> — последующие
    /// АВТО-вызовы (manual:false) его не переписывают.</summary>
    public void SetTitle(string meetingId, string? title, bool manual = false)
    {
        if (string.IsNullOrWhiteSpace(meetingId)) return;
        var t = title?.Trim() ?? "";
        if (t.Length == 0) return;
        // Мусорный автотитул («Тред 2026-...», «Новый тред») не пишем в sidecar —
        // иначе он навсегда перекроет умный титул (2.61.0, §4.4).
        if (!manual && (MemoryMeetingTitleHelper.IsPlaceholderTitle(t)
            || MemoryMeetingTitleHelper.IsGenericThreadTitle(t))) return;
        try
        {
            lock (_lock)
            {
                MeetingInfo? info;
                if (_currentInfo != null && _currentInfo.Id == meetingId)
                    info = _currentInfo;
                else
                {
                    info = LoadInfo(meetingId);
                    if (info == null) return;
                }
                // Ручной титул автотитулом не затираем; повторное ручное
                // переименование (manual:true) пишет как обычно.
                if (!manual && info.TitleManual) return;
                info.Title = t;
                if (manual) info.TitleManual = true;
                WriteMetaLocked(info);
            }
        }
        catch { /* sidecar best-effort */ }
        try { TitleWritten?.Invoke(meetingId); } catch { /* слушатель не должен ломать запись */ }
    }
    /// <summary>Срабатывает после записи осмысленного титула в sidecar
    /// (<see cref="SetTitle"/>) — слушатели обновляют списки тредов.
    /// Аргумент — id встречи (stem журнала).</summary>
    public event Action<string>? TitleWritten;

    /// <summary>Sidecar одной встречи; при отсутствии/битом meta — скан журнала.</summary>
    public MeetingInfo? LoadInfo(string meetingId)
    {
        try
        {
            var meta = Path.Combine(_dir, meetingId + ".meta.json");
            if (File.Exists(meta))
            {
                var info = JsonSerializer.Deserialize<MeetingInfo>(File.ReadAllText(meta));
                if (info != null)
                {
                    info.Id = meetingId;
                    if (string.IsNullOrEmpty(info.JournalPath))
                        info.JournalPath = Path.Combine(_dir, meetingId + ".jsonl");
                    return info;
                }
            }
            var journal = Path.Combine(_dir, meetingId + ".jsonl");
            return File.Exists(journal) ? ScanJournal(journal) : null;
        }
        catch { return null; }
    }
    /// <summary>Лёгкий титул для компактных списков (меню «Треды»): читает
    /// ТОЛЬКО .meta.json рядом с журналом; при отсутствии/повреждении sidecar —
    /// ленивое чтение журнала до первой осмысленной user/question строки
    /// (<see cref="TitleSeedFromJournal"/>, обычно несколько первых строк —
    /// файл целиком НЕ парсится). Вызывать только по видимой выборке тредов,
    /// не массово по всем журналам.</summary>
    public MeetingInfo? PeekInfoForTitle(MemoryMeeting m)
    {
        ArgumentNullException.ThrowIfNull(m);
        var journal = m.JournalPath ?? "";
        if (journal.Length == 0) return null;
        var stem = Path.GetFileNameWithoutExtension(journal);
        if (stem.Length == 0) return null;
        var meta = Path.Combine(Path.GetDirectoryName(journal) ?? _dir, stem + ".meta.json");
        try
        {
            if (File.Exists(meta))
            {
                var info = JsonSerializer.Deserialize<MeetingInfo>(File.ReadAllText(meta));
                if (info != null)
                {
                    info.Id = stem;
                    if (string.IsNullOrEmpty(info.JournalPath)) info.JournalPath = journal;
                    return info;
                }
            }
        }
        catch { /* битый sidecar — переходим к fallback */ }
        // Нет/битый sidecar: первая содержательная user/question строка —
        // ReadLines ленив, останавливаемся на первом хите (не скан всего файла).
        var seed = TitleSeedFromJournal(journal);
        return seed.Length == 0 ? null : new MeetingInfo
        {
            Id = stem, JournalPath = journal, Title = seed,
            StartedAt = m.StartedAtUtc.ToLocalTime(), LastLineAt = m.StartedAtUtc.ToLocalTime(),
        };
    }

    /// <summary>
    /// Титул треда для компактных списков (меню «Треды» оверлея) — ТОТ ЖЕ
    /// приоритет, что у строки истории встреч (<see cref="MeetingInfo.DisplayTitle"/>):
    /// осмысленный титул journal-sidecar (LLM-автотитул либо фолбэк первой
    /// содержательной реплики) → осмысленный титул mem_meetings (ручной —
    /// placeholder/generic «Встреча…»/«Тред…» отсекаются) → дата старта.
    /// </summary>
    public static string ResolveThreadDisplayTitle(MemoryMeeting m, MeetingInfo? info)
    {
        ArgumentNullException.ThrowIfNull(m);
        if (info != null && !string.IsNullOrWhiteSpace(info.Title))
            return info.Title;
        var db = (m.Title ?? "").Trim();
        if (db.Length > 0
            && !MemoryMeetingTitleHelper.IsPlaceholderTitle(db)
            && !MemoryMeetingTitleHelper.IsGenericThreadTitle(db))
            return db;
        if (info != null) return info.DisplayTitle;
        return m.StartedAtUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm",
            System.Globalization.CultureInfo.CurrentUICulture);
    }

    /// <summary>
    /// Быстрый локальный заголовок из первой реплики: срезаем служебные
    /// префиксы ([tg], [secret]…), приветствия/пустяки и многоточие; режем по
    /// первой точке/переводу строки и по словам (≤7 слов, ≤90 символов).
    /// Пусто = осмысленной темы нет.
    /// </summary>
    public static string FallbackTitle(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var s = text.Trim();
        // Служебные теги-префиксы: [tg] [img] [secret] (в начале, может быть несколько).
        while (s.Length > 0 && s[0] == '[')
        {
            var close = s.IndexOf(']');
            if (close <= 0 || close > 24) break;
            s = s[(close + 1)..].TrimStart();
        }
        // Типовые «пустые» вступления — не тема встречи. Цикл: «привет, как
        // дела? Тема» — каждый проход снимает один префикс-пустяк.
        for (var pass = 0; pass < 3 && s.Length > 0; pass++)
        {
            var low = s.ToLowerInvariant();
            var stripped = false;
            foreach (var g in _greetingPrefixes)
                if (low.StartsWith(g, StringComparison.Ordinal))
                {
                    s = s[g.Length..].TrimStart(' ', ',', '.', '!', '?', '—', '-', ':', '¿');
                    stripped = true;
                    break;
                }
            if (stripped) continue;
            // «как дела?» / «how are you?» — вопрос-пустяк после приветствия.
            if (low.StartsWith("как дела", StringComparison.Ordinal)
                || low.StartsWith("как ты", StringComparison.Ordinal)
                || low.StartsWith("how are you", StringComparison.Ordinal)
                || low.StartsWith("how's it", StringComparison.Ordinal))
            {
                var cut = s.IndexOfAny(_sentenceBreaks);
                if (cut < 0) return "";
                s = s[(cut + 1)..].TrimStart(' ', ',', '.', '!', '?', '—', '-', ':');
                continue;
            }
            break;
        }
        if (s.Length == 0) return "";
        // Первая осмысленная «фраза» (до точки/восклицания/вопроса/новой строки).
        var end = s.IndexOfAny(_sentenceBreaks);
        var head = end > 0 && end < 90 ? s[..end] : s;
        head = head.Trim().TrimEnd(',', ';', ':');
        if (head.Length == 0) return "";
        // Режем по словам (≤7) и символам (≤90), без обрыва слова с «…».
        var words = head.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return "";
        var joined = string.Join(' ', words.Take(7));
        if (joined.Length > 90)
        {
            joined = joined[..90];
            var sp = joined.LastIndexOf(' ');
            if (sp > 30) joined = joined[..sp];
            joined = joined.TrimEnd(' ', ',', ';', ':', '.') + "…";
        }
        // Мусор-фильтр: титул из 1-2 букв или сплошной пунктуации не титул.
        return joined.Any(char.IsLetterOrDigit) && joined.Count(char.IsLetterOrDigit) >= 3
            ? joined : "";
    }

    private static readonly char[] _sentenceBreaks = { '.', '!', '?', '\n', '\r' };
    private static readonly string[] _greetingPrefixes =
    {
        "привет", "здравствуй", "добрый день", "добрый вечер", "доброе утро",
        "как дела", "hello", "hi ", "hey ", "good morning", "good evening",
    };

    /// <summary>Сохранить состояние контекста встречи (сводка+прогресс) в sidecar
    /// текущей встречи. Best-effort: ошибка диска не должна ронять пайплайн.</summary>
    public void SaveContextState(string? contextStateJson)
    {
        try
        {
            lock (_lock)
            {
                if (_currentInfo == null) return;
                _currentInfo.ContextStateJson = contextStateJson;
                WriteMetaLocked(_currentInfo);
            }
        }
        catch { /* best-effort */ }
    }

    /// <summary>Прочитать состояние контекста из sidecar'а встречи по id
    /// (для восстановления после рестарта — встреча уже не «текущая»).</summary>
    public string? LoadContextState(string meetingId)
    {
        try
        {
            var meta = Path.Combine(_dir, meetingId + ".meta.json");
            if (!File.Exists(meta)) return null;
            var info = JsonSerializer.Deserialize<MeetingInfo>(File.ReadAllText(meta), MetaOpts);
            return info?.ContextStateJson;
        }
        catch { return null; }
    }

    /// <summary>Удалить встречу (журнал + sidecar). Если удаляют ЖИВУЮ встречу —
    /// сбрасываем «текущую», чтобы следующая реплика начала новый файл.</summary>
    public void Delete(string id)
    {
        try
        {
            lock (_lock)
            {
                var sourceDirectory = BatchSourceDirectory(id);
                if (System.IO.Directory.Exists(sourceDirectory)) System.IO.Directory.Delete(sourceDirectory, recursive: true);
                File.Delete(Path.Combine(_dir, id + ".jsonl"));
                File.Delete(Path.Combine(_dir, id + ".meta.json"));
                if (_currentId == id)
                {
                    _threadGeneration++;
                    _currentId = null;
                    _currentPath = null;
                    _currentInfo = null;
                }
            }
        }
        catch { /* best-effort */ }
    }

    /// <summary>Все встречи, свежие сверху. Берёт sidecar'ы; jsonl без sidecar
    /// (старые/повреждённые) сканирует напрямую — они тоже видны в истории.</summary>
    public List<MeetingInfo> LoadAll()
    {
        var list = new List<MeetingInfo>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var f in System.IO.Directory.GetFiles(_dir, "*.meta.json"))
            {
                try
                {
                    var raw = File.ReadAllText(f);
                    var info = JsonSerializer.Deserialize<MeetingInfo>(raw);
                    if (info == null) continue;
                    info.Id = Path.GetFileName(f)[..^".meta.json".Length];
                    if (string.IsNullOrEmpty(info.JournalPath) || !File.Exists(info.JournalPath))
                        info.JournalPath = Path.Combine(_dir, info.Id + ".jsonl");
                    // Backfill ТОЛЬКО для legacy-sidecar (формат до поля Title):
                    // заголовок из первой осмысленной реплики user/question —
                    // answer-реплики титулом не становятся. Sidecar текущего
                    // формата с пустым Title пропускаем: живой Append уже
                    // попробовал каждую реплику и осознанно оставил титул пустым
                    // (answer-only встреча) — иначе FirstLine ответа модели
                    // превратился бы в фальшивый заголовок. Файл не перезаписываем.
                    if (string.IsNullOrWhiteSpace(info.Title) && IsLegacySidecar(raw))
                    {
                        var ft = TitleSeedFromJournal(info.JournalPath);
                        if (ft.Length > 0) info.Title = ft;
                    }
                    list.Add(info);
                    known.Add(info.Id);
                }
                catch { /* повреждённый sidecar — журнал ниже подхватит сканер */ }
            }
            foreach (var f in System.IO.Directory.GetFiles(_dir, "*.jsonl"))
            {
                var id = Path.GetFileNameWithoutExtension(f);
                if (known.Contains(id)) continue;
                var info = ScanJournal(f);
                if (info != null) list.Add(info);
            }
        }
        catch { /* каталог недоступен — вернём что нашли */ }
        return list.OrderByDescending(m => m.StartedAt).ToList();
    }

    /// <summary>Все строки журнала по порядку (повреждённые строки пропускаем).</summary>
    public List<MeetingJournalLine> ReadLines(string journalPath)
    {
        var lines = new List<MeetingJournalLine>();
        try
        {
            foreach (var raw in File.ReadLines(journalPath))
            {
                try
                {
                    var l = JsonSerializer.Deserialize<MeetingJournalLine>(raw);
                    if (l != null) lines.Add(l);
                }
                catch { /* битая строка — пропускаем, остальное читаем */ }
            }
        }
        catch { /* файл могли удалить прямо сейчас */ }
        return lines;
    }
    /// <summary>Асинхронное чтение журнала (P0/§3 аудита 2026-10-15): построчно,
    /// не блокируя UI-поток, отменяемо через ct. Повреждённые строки пропускаем,
    /// недоступный/удалённый файл → пустой список (как у синхронного ReadLines).</summary>
    public async Task<List<MeetingJournalLine>> ReadLinesAsync(string journalPath,
        CancellationToken ct = default)
    {
        var lines = new List<MeetingJournalLine>();
        try
        {
            // FileShare.Read — стор пишет append-only с FileShare.Read: совместимо.
            using var fs = new FileStream(journalPath, FileMode.Open, FileAccess.Read,
                FileShare.Read, 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } raw)
            {
                try
                {
                    var l = JsonSerializer.Deserialize<MeetingJournalLine>(raw);
                    if (l != null) lines.Add(l);
                }
                catch { /* битая строка — пропускаем */ }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* файл могли удалить прямо сейчас */ }
        return lines;
    }

    /// <summary>BB-083: синоним ReadLines для кода тредов — прочитать реплики
    /// существующего журнала (битые строки пропускаются, файл-в-работе читается
    /// без блокировки writer'а).</summary>
    public List<MeetingJournalLine> ReadEntries(string journalPath)
        => ReadLines(journalPath);

    /// <summary>BB-083: асинхронное чтение реплик журнала для LoadThread —
    /// то же построчное чтение, что ReadLinesAsync, под именем контракта тредов.</summary>
    public Task<List<MeetingJournalLine>> ReadEntriesAsync(string journalPath,
        CancellationToken ct = default)
        => ReadLinesAsync(journalPath, ct);

    /// <summary>Асинхронный список встреч: тот же LoadAll, но на пуле потоков —
    /// перечисление каталога и парсинг sidecar'ов не держат UI-поток.</summary>
    public Task<List<MeetingInfo>> LoadAllAsync(CancellationToken ct = default) =>
        Task.Run(() => LoadAll(), ct);


    /// <summary>imageIds последнего сообщения роли "user" с картинками, на которое
    /// в журнале НЕТ следующей строки "answer" (прерванная отправка → восстановление
    /// черновика без автозапроса). Пустой список — такого сообщения нет. Best-effort:
    /// неизвестный/недоступный meetingId → пусто.</summary>
    public IReadOnlyList<string> FindLastUnansweredImageIds(string meetingId)
    {
        try
        {
            var path = Path.Combine(_dir, meetingId + ".jsonl");
            if (!File.Exists(path))
                return [];
            var lines = ReadLines(path);
            var answered = false;
            for (var i = lines.Count - 1; i >= 0; i--)
            {
                var l = lines[i];
                if (l.Role == "answer") answered = true;
                else if (l.Role == "user" && l.ImageIds is { Length: > 0 })
                    return answered ? [] : l.ImageIds;
            }
            return [];
        }
        catch { return []; }
    }

    /// <summary>Человекочитаемый транскрипт: [hh:mm:ss] Роль: текст + метки
    /// «[Изображение: имя]» за каждым ImageIds. imageNameResolver переводит
    /// imageId в имя файла (null/промах → короткий id с обрезкой до 12 символов).</summary>
    public static string FormatTranscript(IEnumerable<MeetingJournalLine> lines,
        Func<string, string?>? imageNameResolver = null)
    {
        var sb = new StringBuilder();
        foreach (var l in lines)
        {
            // Источник уточняет автора: «omni»/«main» → «Omni»/«Основной LLM»,
            // старые строки без src → прежняя метка роли («ИИ»/«Вы»/…).
            var label = l.Role == "question" && !string.IsNullOrEmpty(l.Speaker)
                ? l.Speaker
                : RoleLabel(l.Role, l.Source);
            sb.Append('[').Append(l.Ts).Append("] ").Append(label).Append(": ");
            if (!string.IsNullOrEmpty(l.Text))
                sb.Append(l.Text);
            if (l.ImageIds != null)
                foreach (var id in l.ImageIds)
                {
                    if (string.IsNullOrEmpty(id)) continue;
                    if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                    sb.Append('[').Append(UiText.Tr("Изображение", "Image")).Append(": ")
                      .Append(imageNameResolver?.Invoke(id) ?? ShortImageId(id)).Append(']');
                }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Короткая форма imageId для метки в тексте (img-abcdef123456… → первые 12 + …).</summary>
    private static string ShortImageId(string imageId) =>
        imageId.Length <= 12 ? imageId : imageId[..12] + "…";

    public static string RoleLabel(string role, string? source = null) => role switch
    {
        "question" => UiText.Tr("Собеседник", "Interviewer"),
        "user" => UiText.Tr("Вы", "You"),
        "answer" => source switch
        {
            "omni" => "Omni",
            "main" => UiText.Tr("Основной LLM", "Main LLM"),
            _ => UiText.Tr("ИИ", "AI"),
        },
        _ => role
    };

    // Сканирование jsonl без sidecar'а: первая/последняя валидные строки дают
    // время старта, конец, число реплик и превью. StartedAt — из имени файла.
    private static MeetingInfo? ScanJournal(string path)
    {
        try
        {
            var id = Path.GetFileNameWithoutExtension(path);
            var started = DateTime.TryParseExact(id, "yyyy-MM-dd_HH-mm-ss", null,
                System.Globalization.DateTimeStyles.None, out var p) ? p : File.GetCreationTime(path);
            var info = new MeetingInfo { Id = id, JournalPath = path, StartedAt = started, LastLineAt = started };
            string? lastTs = null;
            var titleSeed = "";
            foreach (var raw in File.ReadLines(path))
            {
                try
                {
                    var l = JsonSerializer.Deserialize<MeetingJournalLine>(raw);
                    if (l == null) continue;
                    info.LineCount++;
                    if (info.FirstLine.Length == 0 && !string.IsNullOrEmpty(l.Text))
                        info.FirstLine = l.Text.Replace("\r", " ").Replace('\n', ' ');
                    if (!string.IsNullOrEmpty(l.Ts)) lastTs = l.Ts;
                    // Зачаток титула — только из реплик user/question, как в
                    // живом Append: ответы модели заголовком не становятся.
                    if (titleSeed.Length == 0
                        && (l.Role == "user" || l.Role == "question"))
                    {
                        var ft = FallbackTitle(l.Text);
                        if (ft.Length > 0) titleSeed = ft;
                    }
                }
                catch { }
            }
            if (lastTs != null && DateTime.TryParseExact(lastTs, "HH:mm:ss", null,
                    System.Globalization.DateTimeStyles.None, out var t))
                info.LastLineAt = started.Date + t.TimeOfDay;
            // Старый журнал без sidecar: фолбэк-титул из первой осмысленной
            // реплики user/question — чтобы список истории показывал тему,
            // а не голую дату; answer-only журнал титула не получает.
            if (info.Title.Length == 0)
                info.Title = titleSeed;
            return info;
        }

        catch { return null; }
    }

    /// <summary>Sidecar формата ДО поля Title (2.8–2.55): в JSON нет ключа
    /// "Title". Только таким файлам разрешён backfill заголовка — sidecar
    /// текущего формата с пустым Title уже прошёл живую попытку Append
    /// (user/question → FallbackTitle) и пуст он осознанно.</summary>
    private static bool IsLegacySidecar(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            return !doc.RootElement.TryGetProperty("Title", out _);
        }
        catch { return false; }
    }

    /// <summary>Первая осмысленная реплика user/question журнала как заголовок
    /// (FallbackTitle уже внутри). answer-реплики и реплики без темы
    /// (приветствия, мусор) пропускаются. Пусто = титула в журнале нет.
    /// Используется только для backfill'а legacy-sidecar'ов: читает файл до
    /// первой подходящей строки, обычно несколько строк.</summary>
    private static string TitleSeedFromJournal(string journalPath)
    {
        try
        {
            if (!File.Exists(journalPath)) return "";
            foreach (var raw in File.ReadLines(journalPath))
            {
                try
                {
                    var l = JsonSerializer.Deserialize<MeetingJournalLine>(raw);
                    if (l == null || (l.Role != "user" && l.Role != "question"))
                        continue;
                    var ft = FallbackTitle(l.Text);
                    if (ft.Length > 0) return ft;
                }
                catch { /* битая строка — идём дальше */ }
            }
        }
        catch { /* файл недоступен — титула нет */ }
        return "";
    }

    private void WriteMetaLocked(MeetingInfo info)
    {
        try { WriteMeta(info); }
        catch { /* sidecar best-effort: журнал важнее */ }
    }

    private void WriteMeta(MeetingInfo info)
    {
        var path = Path.Combine(_dir, info.Id + ".meta.json");
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(info, MetaOpts));
        File.Move(temporary, path, overwrite: true);
    }
}
