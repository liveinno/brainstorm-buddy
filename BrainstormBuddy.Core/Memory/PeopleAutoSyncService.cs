using System.Text;
using System.Text.RegularExpressions;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Memory;

/// <summary>
/// Итог синхронизации «Людей» из памяти: сколько карточек создано/обновлено.
/// </summary>
public sealed record PeopleSyncResult(int Created, int Updated)
{
    public int Total => Created + Updated;
}

/// <summary>
/// Автозаполнение раздела «Люди» (mem_person) из активных фактов памяти (§4.5+):
/// извлекает имена из Person-скоупа, заголовков «Имя: ...», отправителей в
/// SourceQuote/якорях («Отправитель:», «Переслано от:», «Имя (пересланные голосовые)»,
/// «Имя пересылает»), мержит алиасы («Yesenia» + «Yesenia Romanova» → одна
/// карточка) и фильтрует служебные слова/даты.
///
/// Заметки: авто-секция помечена маркерами <see cref="AutoNotesBegin"/> /
/// <see cref="AutoNotesEnd"/> — синхронизация переписывает ТОЛЬКО этот блок,
/// ручной текст пользователя вне маркеров не затирается.
///
/// Два режима:
/// - локальный детерминированный (без IApiClient — надёжно офлайн);
/// - LLM-полировка заметок при наличии клиента (кнопка в UI): при ошибке сети
///   остаётся локальный вариант — результат никогда не ухудшается.
/// </summary>
public sealed class PeopleAutoSyncService
{
    private const string LogCategory = "Memory";
    /// <summary>Job kind фоновой синхронизации людей (MemoryJobWorker).</summary>
    public const string JobKind = "people_sync";

    /// <summary>Маркер начала авто-секции заметок (всё между маркерами —
    /// сгенерировано, переписывается при каждой синхронизации).</summary>
    public const string AutoNotesBegin = "── авто-заметки ──";
    /// <summary>Маркер конца авто-секции заметок.</summary>
    public const string AutoNotesEnd = "── /авто-заметки ──";

    private const int MaxPeople = 60;
    private const int MaxNotesPerPerson = 12;
    private const int MaxNoteLen = 160;

    private static readonly Regex HeaderPerson = new(
        @"^\s*(?<name>[\p{L}][\p{L}\-.]+(?:\s+[\p{L}][\p{L}\-.]+){0,3})\s*:\s",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex VoiceParen = new(
        @"^\s*(?<name>[\p{L}][\p{L}\-.]+(?:\s+[\p{L}][\p{L}\-.]+){0,3})\s*\((?<kind>[^)]{0,80})\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // «Имя пересылает голосовое»: слово «пересылает» case-insensitive, имя — как написано.
    private static readonly Regex ForwardsPattern = new(
        @"(?<name>[\p{L}][\p{L}\-.]+(?:\s+[\p{L}][\p{L}\-.]+){0,3})\s+(?i:пересылает|forwards?)\s",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SenderLabel = new(
        @"(?:^|\n)\s*(?:Отправитель|От|Sender|Author|Автор|From|Переслано от|Переслал(?:а)?|Forwarded from|Forwarded)\s*:\s*(?<name>[^\n]{1,60})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "встреча", "проект", "система", "пользователь", "файл", "голосовое", "голосовых",
        "телеграм", "telegram", "бот", "бота", "модель", "тест", "ошибка", "настройки",
        "настройка", "конфиг", "сборка", "релиз", "ветка", "коммит", "память", "заметки",
        "реплика", "сегмент", "ответ", "вопрос", "резюме", "итоги", "протокол",
        "переслано", "пересланные", "переслан", "аудио", "видео", "документ",
        "meeting", "project", "system", "user", "file", "voice", "audio", "video",
        "document", "settings", "config", "model", "test", "error", "release",
        "commit", "memory", "notes", "segment", "reply", "answer", "question",
        "summary", "protocol", "forwarded", "attachment",
        // Спикер-метки каналов и самого ассистента/владельца — не люди
        // («[Omni · Вы]», «Динамик», «Микрофон», «screen», диаризация «Speaker N»).
        "вы", "мы", "ты", "omni", "buddy", "screen", "ocr", "tg",
        "speaker", "спикер", "динамик", "микрофон", "канал", "эхо", "голос",
        "человек", "кто", "никто",
        "суббота", "воскресенье", "понедельник", "вторник", "среда", "четверг", "пятница",
        "января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа",
        "сентября", "октября", "ноября", "декабря",
        "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday",
        "january", "february", "march", "april", "may", "june", "july", "august",
        "september", "october", "november", "december",
    };

    // Слова-роли: «Интервьюер: ...» — это не имя, а обозначение собеседника.
    private static readonly HashSet<string> RoleWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "интервьюер", "собеседник", "кандидат", "оператор", "ассистент", "помощник",
        "продавец", "менеджер", "клиент", "recruiter", "interviewer", "candidate",
        "assistant", "manager", "customer",
    };
    // Слова-ярлыки разделов документов/профилей: LLM и заголовочная эвристика
    // ставят заголовок секции как «имя» («Решение Yesenia Romanova», «Прошлые
    // партнёры: …», «Доходы: 400»). Срезаются ТОЛЬКО с краёв кандидата —
    // внутреннее имя сохраняется, а чистый заголовок отбрасывается целиком.
    // Это НЕ стоп-слова: имя «Иван Иванов» не пострадает.
    private static readonly HashSet<string> LabelWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "доходы", "расходы", "крупные", "крупный", "обновлённые", "обновленные",
        "обновлённый", "принято", "принятые", "прошлые", "прошлый", "регулярные",
        "регулярный", "ключевое", "ключевые", "ключевая", "открытие", "открытия",
        "решение", "решения", "партнёры", "партнеры", "партнёр", "партнер",
        "итог", "итоги", "цель", "цели", "план", "этап", "этапы", "раздел",
        "бюджет", "смета", "сметы", "оплата", "оплаты", "платежи", "взнос",
        "взносы", "условия", "сроки", "риски", "выводы", "контакты", "задачи",
        "задача", "финансы", "карьера", "образование", "навыки", "история",
        "опыт", "детали", "подробности", "выплаты", "выплата",
        // Метки метаданных «[Входящий файл]»/import-SourceQuote: строки
        // «Тип:/Файл:/Путь:/Дата:/Размер:/Длительность:/Источник:/Диалог:» —
        // HeaderPerson ловил метку как имя (карточки «Тип», «Размер», «Дата»).
        "тип", "путь", "дата", "размер", "длительность", "источник", "диалог",
        "отправитель", "автор", "метка", "тег", "название", "имя файла",
        "входящий", "входящие", "вложение", "вложения",
        // Склонения метаданных-меток: «Тип файла» → срез до «файла» — тоже мусор.
        "файла", "файлы", "типа", "пути", "даты", "размера", "длительности",
        "источника", "диалога", "рождения",
        "income", "expenses", "major", "updated", "accepted", "previous",
        "regular", "key", "insight", "decision", "partners", "partner",
        "type", "size", "path", "date", "duration", "source", "dialog",
        "conversation", "sender", "author", "label", "tag", "filename",
        "metadata", "incoming", "attachments",
        "goal", "goals", "plan", "stage", "section", "budget", "estimate",
        "payments", "terms", "deadlines", "risks", "conclusions", "contacts",
        "tasks", "details", "experience", "education", "skills",
    };

    private readonly IApiClient? _api;
    private readonly LoggingService? _log;

    public PeopleAutoSyncService(IApiClient? api = null, LoggingService? log = null)
    {
        _api = api;
        _log = log;
    }

    /// <summary>
    /// Локальный детерминированный прогон: без LLM, быстрый (один проход по
    /// активным фактам). Авто-триггер после записи новых фактов — этот режим.
    /// </summary>
    public Task<PeopleSyncResult> SyncFromMemoryAsync(IMemoryStore store,
        CancellationToken ct = default)
        => SyncCoreAsync(store, useLlm: false, ct);

    /// <summary>
    /// Полный прогон: локальная экстракция + при живом IApiClient — LLM-полировка
    /// заметок (несколько людей одним проходом). Кнопка «Заполнить из памяти».
    /// Ошибка LLM не отменяет локальные карточки.
    /// </summary>
    public Task<PeopleSyncResult> SyncFromMemoryWithLlmAsync(IMemoryStore store,
        CancellationToken ct = default)
        => SyncCoreAsync(store, useLlm: true, ct);

    /// <summary>
    /// Дебаунс-постановка фоновой people_sync-джобы: не ставим, если такая уже
    /// висит в pending/running — серия extract-джоб подряд не плодит дубликаты.
    /// Возвращает true, если джоба поставлена.
    /// </summary>
    public static bool EnqueueDebounced(IMemoryStore store)
    {
        try
        {
            foreach (var status in new[] { "pending", "running" })
            {
                var jobs = store.ListJobs(status, 200);
                foreach (var j in jobs)
                    if (string.Equals(j.Kind, JobKind, StringComparison.OrdinalIgnoreCase))
                        return false;
            }
            store.EnqueueJob(JobKind);
            return true;
        }
        catch { return false; } // стор без джоб / недоступен — синк не критичен
    }

    private async Task<PeopleSyncResult> SyncCoreAsync(IMemoryStore store,
        bool useLlm, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);

        List<MemoryItem> items;
        List<MemoryPerson> existing;
        try
        {
            // Все активные факты — имена прячутся и в Global/Meeting-скоупе
            // (extracted facts почти всегда Global/Meeting, Person-скоуп редок).
            items = store.ListItems(status: MemoryItemStatus.Active, limit: int.MaxValue);
            existing = store.ListPeople();
        }
        catch (Exception ex)
        {
            _log?.Warn($"people_sync: чтение стора не удалось: {ex.Message}", LogCategory);
            return new PeopleSyncResult(0, 0);
        }
        ct.ThrowIfCancellationRequested();

        // 1. Сбор кандидатов: name -> факты, где имя упомянуто.
        var buckets = new List<PersonBucket>();
        var byNameKey = new Dictionary<string, PersonBucket>(StringComparer.Ordinal);
        var garbage = new List<MemoryPerson>();
        foreach (var p in existing.OrderBy(p => p.Id))
        {
            // Старые карточки могли сохранить глагольный хвост («… заявила») или
            // ярлык секции («Решение Yesenia Romanova») — канонизируем ДО ключа
            // бакета: клон схлопывается в чистое имя (BB-085), а
            // MergeExistingDuplicates ниже удалит лишнюю карточку.
            var canon = Canonicalize(p.Name);
            if (canon == null)
            {
                // Имя вообще не канонизируется (заголовок «Доходы», «Принято»).
                // Кандидат на удаление — но ТОЛЬКО при доказанном авто-происхождении
                // (PurgeGarbagePeople): авто-маркеры заметок или связи фактов,
                // которые может проставить только extraction. Ручные заметки —
                // ручная карточка, живёт всегда; пустая неоднозначная — тоже.
                if (ManualNotesOf(p.Notes).Length == 0)
                {
                    garbage.Add(p);
                    continue;
                }
                canon = p.Name.Trim();
            }
            var b = new PersonBucket(canon) { Existing = p };
            if (!string.Equals(canon, p.Name, StringComparison.Ordinal))
                b.Aliases.Add(p.Name); // исходное написание — как алиас
            buckets.Add(b);
            byNameKey.TryAdd(NormKey(canon), b);
            byNameKey.TryAdd(NormKey(p.Name), b); // сырые упоминания старого имени
        }

        // 0. Чистка уже загрязнённых автокарточек-заголовков: удаляются только
        // при доказанном авто-происхождении (авто-маркеры заметок или связи
        // person_id — ставит только extraction; UI ручную связь не даёт).
        // Связи снимаются вручную (person_id → NULL, легаси scope=Person →
        // Global — та же семантика, что у DeletePerson), факты не удаляются.
        PurgeGarbagePeople(store, garbage, items, buckets, byNameKey, existing);

        // 1a. Два СУЩЕСТВУЮЩИХ человека с одним каноническим именем
        // («Yesenia Romanova заявила» и «Yesenia Romanova») — явный клон:
        // сливаем карточки, перенося факты/алиасы/ручные заметки победителю
        // и удаляя лишнюю запись (BB-085). ДО сбора фактов, чтобы scope-привязка
        // и FindBucket резолвились в победителя.
        MergeExistingDuplicates(store, buckets, byNameKey, items);

        foreach (var it in items)
        {
            ct.ThrowIfCancellationRequested();
            var texts = CollectFactTexts(it);
            var mentions = new List<string>();
            // Связь с человеком независима от сферы факта.
            var linkedPersonId = it.PersonId ?? (it.ScopeType == MemoryScopeType.Person ? it.ScopeId : null);
            if (linkedPersonId is { } pid)
            {
                var owner = existing.FirstOrDefault(p => p.Id == pid);
                if (owner != null)
                {
                    FindBucket(owner.Name)?.Facts.Add(it);
                }
            }
            foreach (var text in texts)
                ExtractNames(text, mentions);
            // Спикер как прямой кандидат: реальные имена проходят Canonicalize,
            // диаризация «S1»/метки источников отсекаются (цифры/стоп-слова).
            if (!string.IsNullOrWhiteSpace(it.Speaker))
                mentions.Add(it.Speaker);

            foreach (var raw in mentions)
            {
                var name = Canonicalize(raw);
                if (name == null) continue;
                var b = FindBucket(name) ?? AddBucket(name);
                if (!b.Facts.Contains(it)) b.Facts.Add(it);
            }
        }

        // 2. Алиасы: префиксное включение по каноническим словам
        // («Yesenia» ⊂ «Yesenia Romanova», «Есения» ⊂ «Yesenia Romanova») —
        // мержим в более полное имя; квалифицированные «Иван (…)» защищены.
        MergeAliasBuckets(buckets, byNameKey);

        // 3. Дополнительная разведка: факт, где алиас встречается как отдельное
        // слово («Yesenia одобрила…» без двоеточия), тоже попадает в заметки —
        // только когда такое имя уже найдено (не создаём новые карточки по
        // свободному вхождению — мусора было бы больше пользы).
        // BB-085: у существующих карточек сканируем ТОЛЬКО алиасы (бывшие
        // клон-имена с глагольным хвостом) — сами имена не сканируем, чтобы
        // короткое «Иван» не притягивало все упоминания.
        var aliasPatterns = buckets
            .SelectMany(b => (b.Existing == null ? b.Aliases.Append(b.Name) : b.Aliases)
                .Select(a => (Bucket: b, Re: new Regex(
                    $@"(?<![\p{{L}}]){Regex.Escape(a)}(?![\p{{L}}])",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))))
            .ToList();
        foreach (var it in items)
        {
            ct.ThrowIfCancellationRequested();
            if (it.PersonId != null || it.ScopeType == MemoryScopeType.Person) continue;
            var content = it.Content;
            if (content.Length == 0) continue;
            foreach (var (b, re) in aliasPatterns)
            {
                if (b.Facts.Contains(it)) continue;
                if (re.IsMatch(content)) b.Facts.Add(it);
            }
        }

        // 4. LLM-полировка (опционально): компактные дайджесты по людям.
        Dictionary<string, string>? llmNotes = null;
        if (useLlm && _api != null)
        {
            try { llmNotes = await SummarizePeopleViaLlmAsync(buckets, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log?.Warn($"people_sync: LLM-полировка недоступна ({ex.Message}) — локальные заметки", LogCategory);
            }
        }

        // 5. Запись карточек. UpsertPerson уникален по name — дублей не будет.
        int created = 0, updated = 0;
        foreach (var b in buckets.OrderBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (b.EatenBy != null) continue; // съеден мержем — не пишем
            if (b.SkipWrite) continue; // неоднозначная карточка — не трогаем вообще
            if (b.Existing == null && b.Facts.Count == 0) continue; // пустой алиас не создаём
            var auto = BuildAutoNotes(b, llmNotes);
            var person = b.Existing ?? new MemoryPerson { Name = b.Name };
            // Имя канонического варианта может отличаться от старой карточки
            // (мерж алиасов в длинное имя / отсечённый глагольный хвост) —
            // переименовываем.
            person.Name = b.Name;
            // Ручные заметки съеденного дубля дописываем к ручной части
            // победителя (снаружи авто-маркеров — MergeNotes их не трогает).
            var baseNotes = person.Notes ?? "";
            if (b.ManualTail.Length > 0 && !baseNotes.Contains(b.ManualTail, StringComparison.Ordinal))
                baseNotes = baseNotes.Trim().Length > 0
                    ? baseNotes.TrimEnd() + "\n" + b.ManualTail
                    : b.ManualTail;
            person.Notes = MergeNotes(baseNotes, auto);
            try
            {
                var isNew = person.Id == 0;
                person.Id = store.UpsertPerson(person);
                foreach (var fact in b.Facts)
                {
                    if (fact.PersonId != null) continue;
                    if (buckets.Any(other => other != b && other.EatenBy == null && other.Facts.Contains(fact)))
                        continue;
                    fact.PersonId = person.Id;
                    store.UpdateItem(fact);
                }
                if (isNew) created++; else updated++;
            }
            catch (Exception ex)
            {
                _log?.Warn($"people_sync: upsert '{b.Name}': {ex.Message}", LogCategory);
            }
        }
        _log?.Info($"people_sync: created={created} updated={updated} items={items.Count}", LogCategory);
        return new PeopleSyncResult(created, updated);

        PersonBucket AddBucket(string name)
        {
            var b = new PersonBucket(name);
            buckets.Add(b);
            byNameKey[NormKey(name)] = b;
            return b;
        }

        PersonBucket? FindBucket(string name)
        {
            if (!byNameKey.TryGetValue(NormKey(name), out var b)) return null;
            while (b.EatenBy != null) b = b.EatenBy;
            return b;
        }
    }

    // ---------- извлечение имён ----------

    /// <summary>Тексты факта, где может прятаться имя: контент, спикер, якорь,
    /// имя документа и SourceQuote (если поле добавлено миграцией — читаем
    /// рефлексией, чтобы не блокировать компиляцию на соседней правке).</summary>
    private static IEnumerable<string> CollectFactTexts(MemoryItem it)
    {
        if (!string.IsNullOrEmpty(it.Content)) yield return it.Content;
        if (!string.IsNullOrEmpty(it.Speaker)) yield return it.Speaker;
        if (!string.IsNullOrEmpty(it.SourceAnchor)) yield return it.SourceAnchor;
        if (!string.IsNullOrEmpty(it.SourceDocName)) yield return it.SourceDocName;
        var quote = it.GetType().GetProperty("SourceQuote")?.GetValue(it) as string;
        if (!string.IsNullOrEmpty(quote)) yield return quote;
    }

    private static void ExtractNames(string text, List<string> names)
    {
        // «Имя Фамилия: факт» / «Имя: факт» — заголовок в начале строк.
        foreach (var line in text.Split('\n'))
        {
            var m = HeaderPerson.Match(line);
            if (m.Success) names.Add(m.Groups["name"].Value);
        }
        // «Имя (пересланные голосовые): ...» — подпись медиа-факта.
        foreach (Match m in VoiceParen.Matches(text))
        {
            var kind = m.Groups["kind"].Value;
            if (kind.IndexOf("голосов", StringComparison.OrdinalIgnoreCase) >= 0 ||
                kind.IndexOf("voice", StringComparison.OrdinalIgnoreCase) >= 0 ||
                kind.IndexOf("аудио", StringComparison.OrdinalIgnoreCase) >= 0 ||
                kind.IndexOf("файл", StringComparison.OrdinalIgnoreCase) >= 0 ||
                kind.IndexOf("file", StringComparison.OrdinalIgnoreCase) >= 0 ||
                kind.IndexOf("фото", StringComparison.OrdinalIgnoreCase) >= 0 ||
                kind.IndexOf("photo", StringComparison.OrdinalIgnoreCase) >= 0 ||
                kind.IndexOf("документ", StringComparison.OrdinalIgnoreCase) >= 0)
                names.Add(m.Groups["name"].Value);
        }
        foreach (Match m in ForwardsPattern.Matches(text))
            names.Add(m.Groups["name"].Value);
        foreach (Match m in SenderLabel.Matches(text))
            names.Add(m.Groups["name"].Value);
    }

    /// <summary>Нормализация кандидата в имя: trim, схлопывание пробелов, снятие
    /// обрамляющих знаков, отсечение глагольного хвоста («Name Surname заявила»
    /// -&gt; «Name Surname», BB-085) и ярлыков секций документов с краёв
    /// («Решение Yesenia Romanova» -&gt; «Yesenia Romanova»; чистый заголовок
    /// «Доходы» -&gt; null); null → отброшен (мусор/стоп-слова/даты/
    /// аббревиатуры/предложения с глаголом в середине).</summary>
    internal static string? Canonicalize(string raw)
    {
        var name = raw.Trim().Trim("«»\"'()[]{}<>.,;:!?*#@~".ToCharArray()).Trim();
        name = Regex.Replace(name, @"\s+", " ");
        // Глагольный хвост отрезаем ДО проверки длины: LLM дописывает
        // «задаётся вопросами, как лучше…» и валидное имя раздувается за лимит.
        var stripped = PersonNameNormalizer.StripVerbTail(name);
        if (stripped != null) name = stripped;
        // Ярлыки секций только с краёв: «Прошлые партнёры» исчезает целиком,
        // «Решение Yesenia Romanova» отдаёт чистое имя, «Иван» не страдает.
        name = StripLabelAffixes(name);
        if (name.Length == 0) return null;
        if (name.Length > 50) return null;
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || words.Length > 4) return null;
        var inParen = false;
        for (var i = 0; i < words.Length; i++)
        {
            var w = words[i];
            if (w.Contains('(')) inParen = true;
            if (w.Any(char.IsDigit)) return null;                    // даты/тайм-коды
            if (w.Length == 1) return null;                          // инициалы-одиночки
            if (w.All(char.IsUpper) && w.Any(char.IsLetter)) return null; // АБВГД-аббревиатуры
            if (!w.Any(char.IsLetter)) return null;                  // чистая пунктуация
            if (!inParen)
            {
                if (StopWords.Contains(w)) return null;
                if (RoleWords.Contains(w)) return null;
                // глагол в середине имени («Иван сказал Петров», «Заявила Есения») —
                // это фрагмент предложения, а не имя человека.
                if (PersonNameNormalizer.LooksLikeVerbTail(w)) return null;
            }
            if (w.Contains(')')) inParen = false;
        }
        // Дата «12 ноября» / «12.11.2026» — цифры отсеяли выше; «Ноября 2026»
        // без цифр невозможна. Технические id вида S1/OCR-2 — цифрой отсеяны.
        return name;
    }
    /// <summary>Срез ярлыков секций документов с краёв кандидата
    /// (<see cref="LabelWords"/>): «Решение Yesenia Romanova» -&gt;
    /// «Yesenia Romanova», «Доходы» -&gt; «». Стоп-слова/роли/цифры не трогает —
    /// их решают проверки <see cref="Canonicalize"/>; имя из обычных слов
    /// («Иван Иванов») не страдает — срез идёт только по ярлыкам.</summary>
    private static string StripLabelAffixes(string name)
    {
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var start = 0;
        var end = words.Length;
        while (start < end && LabelWords.Contains(words[start])) start++;
        while (end > start && LabelWords.Contains(words[end - 1])) end--;
        if (start == 0 && end == words.Length) return name;
        return string.Join(' ', words, start, end - start);
    }

    /// <summary>Ключ бакета = кросс-алфавитный канон имени: «Есения Романова» и
    /// «Yesenia Romanova» попадают в ОДИН бакет сразу (BB-085).</summary>
    private static string NormKey(string name) =>
        PersonNameNormalizer.NameKey(name);

    /// <summary>Мерж алиасов (BB-085): сравнение по каноническим словам —
    /// кросс-алфавитно («Есения» ⊂ «Yesenia Romanova») и с глагольными хвостами
    /// («Yesenia Romanova заявила» ⊃ «Yesenia Romanova») через
    /// <see cref="PersonNameNormalizer.NamePrefixMatch"/>. Факты короткой
    /// карточки переезжают в длинную; короткая канибализируется.
    /// Если ОБЕ стороны уже имеют свои карточки в базе — факты короткой
    /// копируются в длинную (неразрушающий мерж), а явные дубли по имени
    /// сливаются отдельно в <see cref="MergeExistingDuplicates"/>.
    /// Квалифицированные имена («Иван (автосервис)») не поглощают голое
    /// совпадающее имя, пока есть выбор — это разные люди.</summary>
    private static void MergeAliasBuckets(List<PersonBucket> buckets,
        Dictionary<string, PersonBucket> byNameKey)
    {
        // Повторяем до стабилизации (цепочки «A» ⊂ «A B» ⊂ «A B C»).
        bool merged = true;
        while (merged)
        {
            merged = false;
            foreach (var shortB in buckets.ToList())
            {
                if (shortB.EatenBy != null) continue;
                var shortToks = PersonNameNormalizer.FoldedTokens(shortB.Name);
                if (shortToks.Count == 0) continue;

                var host = FindUniquePrefixHost(buckets, shortB, shortToks);
                if (host == null) continue;
                foreach (var f in shortB.Facts)
                    if (!host.Facts.Contains(f)) host.Facts.Add(f);
                foreach (var a in shortB.Aliases.Append(shortB.Name))
                    if (!host.Aliases.Contains(a)) host.Aliases.Add(a);
                // Обе стороны имеют свои карточки — обе живут (дубли имени
                // допустимы), иначе короткая съедается целиком.
                if (shortB.Existing == null || host.Existing == null
                    || shortB.Existing.Id == host.Existing.Id)
                {
                    host.Existing ??= shortB.Existing;
                    shortB.EatenBy = host;
                    byNameKey.Remove(NormKey(shortB.Name));
                    merged = true;
                }
            }
        }
        buckets.RemoveAll(b => b.EatenBy != null);
    }

    /// <summary>
    /// Слияние уже существующих карточек-дублей: два MemoryPerson с одним
    /// каноническим именем (после отсечения глагольных хвостов и кросс-алфавитного
    /// фолдинга) — один и тот же человек. Победитель — карточка с бОльшим объёмом
    /// заметок, при равенстве — старшая по id; проигравший отдаёт факты, алиасы
    /// и ручную часть заметок, его Person-scope items перепривязываются,
    /// карточка удаляется через <see cref="IMemoryStore.DeletePerson"/>.
    /// </summary>
    private void MergeExistingDuplicates(IMemoryStore store, List<PersonBucket> buckets,
        Dictionary<string, PersonBucket> byNameKey, List<MemoryItem> items)
    {
        foreach (var group in buckets
            .Where(b => b.Existing != null)
            .GroupBy(b => NormKey(b.Name))
            .Where(g => g.Key.Length > 0 && g.Count() > 1))
        {
            var ordered = group
                .OrderByDescending(b => b.Existing!.Notes?.Length ?? 0)
                .ThenBy(b => b.Existing!.Id)
                .ToList();
            var winner = ordered[0];
            foreach (var loser in ordered.Skip(1))
            {
                foreach (var f in loser.Facts)
                    if (!winner.Facts.Contains(f)) winner.Facts.Add(f);
                foreach (var a in loser.Aliases.Append(loser.Name).Append(loser.Existing!.Name))
                    if (!winner.Aliases.Contains(a)
                        && !PersonNameNormalizer.SamePersonName(a, winner.Name))
                        winner.Aliases.Add(a);
                // Ручные заметки проигравшего не теряем — дописываются к карточке
                // победителя ВНЕ авто-маркеров при записи (см. ManualTail).
                var manual = ManualNotesOf(loser.Existing!.Notes);
                if (manual.Length > 0)
                    winner.ManualTail = winner.ManualTail.Length > 0
                        ? winner.ManualTail + "\n" + manual
                        : manual;

                // Переносим также неактивные записи до удаления карточки.
                var lid = loser.Existing!.Id;
                var wid = winner.Existing!.Id;
                var linked = store.ListItems(limit: int.MaxValue, personId: lid);
                foreach (var it in linked)
                {
                    if (it.PersonId == lid || (it.ScopeType == MemoryScopeType.Person && it.ScopeId == lid))
                    {
                        it.PersonId = wid;
                        if (it.ScopeType == MemoryScopeType.Person) it.ScopeId = wid;
                        foreach (var loaded in items.Where(f => f.Id == it.Id))
                        {
                            loaded.PersonId = wid;
                            loaded.ScopeId = it.ScopeId;
                        }
                        try { store.UpdateItem(it); }
                        catch (Exception ex)
                        {
                            _log?.Warn($"people_sync: перепривязка факта {it.Id} к person {wid}: {ex.Message}", LogCategory);
                        }
                    }
                }
                try { store.DeletePerson(lid); }
                catch (Exception ex)
                {
                    _log?.Warn($"people_sync: удаление дубля person {lid} '{loser.Existing!.Name}': {ex.Message}", LogCategory);
                }

                loser.EatenBy = winner;
            }
            // Все ключи, указывавшие на съеденные бакеты, переводим на победителя —
            // FindBucket по старому (сырому) имени резолвится в него.
            foreach (var key in byNameKey.Where(kv => kv.Value.EatenBy == winner)
                         .Select(kv => kv.Key).ToList())
                byNameKey[key] = winner;
        }
        buckets.RemoveAll(b => b.EatenBy != null);
    }
    /// <summary>
    /// Удаление карточек-заголовков ТОЛЬКО при доказанном авто-происхождении:
    /// авто-маркеры заметок (<see cref="AutoNotesBegin"/> ставит этот sync) или
    /// хотя бы одна связь факта (person_id проставляет только extraction —
    /// ручная привязка в UI отсутствует). Карточка без обоих признаков могла
    /// быть создана вручную без заметок — не удаляется, seed с сырым именем.
    /// Факты НЕ удаляются: связь снимается вручную (person_id → NULL, легаси
    /// scope=Person → scope Global — та же семантика, что у
    /// <see cref="IMemoryStore.DeletePerson"/>) — сфера факта сохраняется.
    /// </summary>
    private void PurgeGarbagePeople(IMemoryStore store, List<MemoryPerson> garbage,
        List<MemoryItem> items, List<PersonBucket> buckets,
        Dictionary<string, PersonBucket> byNameKey, List<MemoryPerson> existing)
    {
        if (garbage.Count == 0) return;
        var touched = new HashSet<long>();
        foreach (var g in garbage)
        {
            var linked = new List<MemoryItem>();
            try { linked.AddRange(store.ListItems(limit: int.MaxValue, personId: g.Id)); }
            catch (Exception ex) { _log?.Warn($"people_sync: выборка связей '{g.Name}': {ex.Message}", LogCategory); }
            // personId-выборка может не покрывать легаси scope=Person — добираем
            // из загруженного списка активных.
            foreach (var it in items)
                if (it.ScopeType == MemoryScopeType.Person && it.ScopeId == g.Id
                    && !linked.Contains(it))
                    linked.Add(it);

            var provenAuto = (g.Notes ?? "").Contains(AutoNotesBegin, StringComparison.Ordinal)
                || linked.Count > 0;
            if (!provenAuto)
            {
                // Неоднозначная карточка: seed сырым именем без записи, чтобы
                // осталась в фильтре как есть и не получила авто-маркеры
                // (иначе следующий sync сочтёт её «доказанным авто»).
                var raw = g.Name.Trim();
                var kb = new PersonBucket(raw) { Existing = g, SkipWrite = true };
                buckets.Add(kb);
                byNameKey.TryAdd(NormKey(raw), kb);
                continue;
            }

            foreach (var it in linked)
            {
                if (it.PersonId == g.Id) it.PersonId = null;
                if (it.ScopeType == MemoryScopeType.Person && it.ScopeId == g.Id)
                {
                    it.ScopeType = MemoryScopeType.Global;
                    it.ScopeId = null;
                }
                foreach (var loaded in items.Where(f => f.Id == it.Id))
                {
                    loaded.PersonId = it.PersonId;
                    loaded.ScopeType = it.ScopeType;
                    loaded.ScopeId = it.ScopeId;
                }
                if (!touched.Add(it.Id)) continue;
                try { store.UpdateItem(it); }
                catch (Exception ex)
                {
                    _log?.Warn($"people_sync: отвязка факта {it.Id} от '{g.Name}': {ex.Message}", LogCategory);
                }
            }
            try { store.DeletePerson(g.Id); }
            catch (Exception ex)
            {
                _log?.Warn($"people_sync: удаление заголовочной карточки person {g.Id} '{g.Name}': {ex.Message}", LogCategory);
            }
            existing.RemoveAll(x => x.Id == g.Id);
            _log?.Info($"people_sync: удалена авто-карточка-заголовок '{g.Name}'", LogCategory);
        }
    }

    /// <summary>Ручная часть заметок человека: всё, что вне авто-маркеров
    /// (<see cref="AutoNotesBegin"/>…<see cref="AutoNotesEnd"/>), trimmed.</summary>
    internal static string ManualNotesOf(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes)) return "";
        var begin = notes.IndexOf(AutoNotesBegin, StringComparison.Ordinal);
        var end = notes.IndexOf(AutoNotesEnd, StringComparison.Ordinal);
        if (begin >= 0 && end > begin)
        {
            var tail = end + AutoNotesEnd.Length;
            return (notes[..begin] + notes[tail..]).Trim();
        }
        return notes.Trim();
    }

    /// <summary>Единственный бакет, чьё имя покрывает имя shortB как префикс
    /// (по каноническим словам). Несколько квалифицированных кандидатов
    /// («Иван (банк)» и «Иван (автосервис)» для голого «Иван») — неоднозначно,
    /// мерж запрещён; единственный квалифицированный — допустим.</summary>
    private static PersonBucket? FindUniquePrefixHost(List<PersonBucket> buckets,
        PersonBucket shortB, List<string> shortToks)
    {
        PersonBucket? plainHost = null;
        var plainCount = 0;
        PersonBucket? qualHost = null;
        var qualCount = 0;
        foreach (var cand in buckets)
        {
            if (ReferenceEquals(cand, shortB) || cand.EatenBy != null) continue;
            var candToks = PersonNameNormalizer.FoldedTokens(cand.Name);
            if (candToks.Count <= shortToks.Count) continue;
            // Префикс по каноническим словам (кросс-алфавитное сравнение).
            if (!PrefixTokensMatch(shortToks, candToks)) continue;
            if (cand.Name.Contains('('))
            {
                qualCount++;
                qualHost ??= cand;
            }
            else
            {
                plainCount++;
                plainHost = cand;
            }
        }
        // Предпочитаем «чистое» имя без скобок; при равенстве — только если оно единственное.
        if (plainCount == 1) return plainHost;
        if (plainCount > 1) return null;
        if (qualCount == 1) return qualHost;
        return null;
    }

    /// <summary>Префикс по каноническим словам: каждое слово короткого имени
    /// эквивалентно слову кандидата на той же позиции (токены уже сложены
    /// PersonNameNormalizer — «esenia» покрывает и «yesenia»).</summary>
    private static bool PrefixTokensMatch(List<string> shortToks, List<string> candToks)
    {
        for (var i = 0; i < shortToks.Count; i++)
        {
            if (!SameNameToken(shortToks[i], candToks[i])) return false;
        }
        return true;
    }

    /// <summary>Токены имён равны полностью или по основе ≥4 («eseni»/«eseniia»).</summary>

    private static bool SameNameToken(string foldedA, string foldedB)
    {
        if (foldedA == foldedB) return true;
        var min = Math.Min(foldedA.Length, foldedB.Length);
        if (min < 4) return false;
        var i = 0;
        while (i < min && foldedA[i] == foldedB[i]) i++;
        return i >= 4;
    }

    // ---------- заметки ----------

    /// <summary>Авто-блок заметок: буллеты ключевых фактов (top по важности и
    /// свежести), статистика (число фактов, дата последнего обновления). При
    /// живом LLM — его версия текста (иначе локальная).</summary>
    private string BuildAutoNotes(PersonBucket b, Dictionary<string, string>? llmNotes)
    {
        if (llmNotes != null && llmNotes.TryGetValue(NormKey(b.Name), out var llm)
            && !string.IsNullOrWhiteSpace(llm))
            return llm.Trim();

        var sb = new StringBuilder();
        // Алиасы показываем в заметках: карточка одна, а поиск/узнавание по
        // альтернативным написаниям («Есения» ↔ «Yesenia») сохраняется.
        var shownAliases = b.Aliases
            .Where(a => !PersonNameNormalizer.SamePersonName(a, b.Name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();
        if (shownAliases.Count > 0)
            sb.AppendLine(UiText.Tr($"Алиасы: {string.Join(", ", shownAliases)}",
                $"Aliases: {string.Join(", ", shownAliases)}"));
        var facts = b.Facts
            .OrderByDescending(f => f.Importance)
            .ThenByDescending(f => f.UpdatedAtUtc)
            .Take(MaxNotesPerPerson)
            .ToList();
        foreach (var f in facts)
        {
            var line = f.Content.Replace("\r", " ").Replace('\n', ' ').Trim();
            if (line.Length > MaxNoteLen) line = line[..MaxNoteLen].TrimEnd() + "…";
            sb.AppendLine($"• {line}");
        }
        var last = b.Facts.Count > 0 ? b.Facts.Max(f => f.UpdatedAtUtc) : DateTime.UtcNow;
        sb.Append(UiText.Tr($"Фактов: {b.Facts.Count} · обновлено {last.ToLocalTime():dd.MM.yyyy}",
            $"Facts: {b.Facts.Count} · updated {last.ToLocalTime():dd.MM.yyyy}"));
        return sb.ToString().TrimEnd();
    }

    /// <summary>Слияние авто-блока с ручными заметками: всё между маркерами
    /// переписывается, текст до/после — сохраняется. Маркеров нет → авто-блок
    /// дописывается вниз (ручное сверху не трогаем).</summary>
    public static string MergeNotes(string? existing, string autoBlock)
    {
        // autoBlock — СОДЕРЖИМОЕ секции (маркеры добавляем здесь); если вдруг
        // пришёл уже обёрнутый блок, не заворачиваем второй раз.
        var block = autoBlock.Contains(AutoNotesBegin, StringComparison.Ordinal)
            ? autoBlock
            : $"{AutoNotesBegin}\n{autoBlock}\n{AutoNotesEnd}";
        if (string.IsNullOrEmpty(existing))
            return block;

        var begin = existing.IndexOf(AutoNotesBegin, StringComparison.Ordinal);
        var end = existing.IndexOf(AutoNotesEnd, StringComparison.Ordinal);
        if (begin >= 0 && end > begin)
        {
            var tail = end + AutoNotesEnd.Length;
            return existing[..begin] + block + existing[tail..];
        }
        return existing.TrimEnd() + "\n\n" + block;
    }

    // ---------- LLM-полировка ----------

    /// <summary>Одним запросом на человека — короткие заметки из буллетов.
    /// Лимит: только карточки с фактами, максимум MaxPeople штук за прогон
    /// (кнопка в UI — не фоновый спам).</summary>
    private async Task<Dictionary<string, string>> SummarizePeopleViaLlmAsync(
        List<PersonBucket> buckets, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_api == null) return result;
        var system = "Ты редактор личных заметок о людях. По сырым фактам о человеке " +
            "напиши компактные заметки: 2-8 маркированных пунктов (• ...), только " +
            "проверенное из текста, без домыслов и воды. Язык — как у фактов. " +
            "Никаких заголовков и вводных — сразу буллеты.";
        foreach (var b in buckets.Where(x => x.Facts.Count > 0)
                                 .OrderByDescending(x => x.Facts.Count)
                                 .Take(MaxPeople))
        {
            ct.ThrowIfCancellationRequested();
            var facts = b.Facts
                .OrderByDescending(f => f.Importance)
                .ThenByDescending(f => f.UpdatedAtUtc)
                .Take(20)
                .Select(f => "- " + f.Content.Replace('\n', ' ').Trim());
            var prompt = $"Человек: {b.Name}\nФакты из памяти:\n{string.Join('\n', facts)}";
            try
            {
                var res = await _api.AskAsync(prompt, system, 400,
                    new List<ChatMessage>(), ct, background: true,
                    requestTimeout: TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(res?.Content))
                    result[NormKey(b.Name)] = res.Content.Trim();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log?.Debug($"people_sync: LLM-заметки для '{b.Name}': {ex.Message}", LogCategory);
            }
        }
        return result;
    }

    /// <summary>Рабочий бакет имени: каноническое имя, известные алиасы, факты
    /// и карточка из базы (для upsert по id, а не по имени).</summary>
    private sealed class PersonBucket
    {
        public PersonBucket(string name) => Name = name;
        public string Name { get; set; }
        public List<string> Aliases { get; } = new();
        public List<MemoryItem> Facts { get; } = new();
        public MemoryPerson? Existing { get; set; }
        public PersonBucket? EatenBy { get; set; }
        /// <summary>Ручные заметки съеденных дублей — дописываются к карточке
        /// победителя снаружи авто-маркеров при записи.</summary>
        public string ManualTail { get; set; } = "";
        /// <summary>Не писать карточку в store: неоднозначная ручная карточка —
        /// авто-маркеры бы её скомпрометировали для следующего прогона.</summary>
        public bool SkipWrite { get; set; }
    }
}
