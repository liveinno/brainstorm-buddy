using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BrainstormBuddy.Memory;

namespace BrainstormBuddy.Routines;

/// <summary>Один собранный факт для брифа (предмет + опциональная дата события).</summary>
public sealed record MorningBriefFact(string Text, DateOnly? EventDate, string Group);

/// <summary>День рождения из people/facts-провайдера.</summary>
public sealed record MorningBirthday(string PersonName, int Month, int Day, int? Year, string? Note);

/// <summary>Результат сборки утреннего брифа.</summary>
public sealed record MorningBriefResult(
    string Text,
    string Status,                     // RoutineDbNames.OkStatus | FallbackStatus
    IReadOnlyList<MorningBriefFact> Facts,
    string? Error);

/// <summary>
/// Сборщик «Утреннего брифа» (BB-083 §4.2.1): вытягивает из общей памяти факты
/// на ближайшие 1–7 дней (дни рождения, дедлайны, договорённости, открытые
/// вопросы, незавершённые цели тредов), отдаёт их LLM на живую сводку, а при
/// недоступной LLM — сам форматирует аккуратный Markdown-дайджест.
/// Часы инъектируются (Func&lt;DateTime&gt;) — тесты детерминированы.
/// </summary>
public sealed class MorningBriefBuilder
{
    /// <summary>Горизонт обзора фактов, дней.</summary>
    public int HorizonDays { get; set; } = 7;

    private readonly IMemoryStore _store;
    private readonly Func<string, CancellationToken, Task<string?>>? _llm;
    private readonly Func<DateTime> _localClock;

    /// <summary>Опциональный провайдер дней рождения (People/внешний список).
    /// null → скан People.Notes + MemoryItem с ключевыми словами.</summary>
    public Func<CancellationToken, Task<IReadOnlyList<MorningBirthday>>>? BirthdaysProvider { get; set; }

    public MorningBriefBuilder(IMemoryStore store,
        Func<string, CancellationToken, Task<string?>>? llm = null,
        Func<DateTime>? localClock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _llm = llm;
        _localClock = localClock ?? (() => DateTime.Now);
    }

    /// <summary>
    /// Собрать факты и вернуть готовый текст брифа. Никогда не бросает и не
    /// возвращает пустой текст: при отказе LLM — <see cref="RoutineDbNames.FallbackStatus"/>
    /// и детерминированный дайджест; при отсутствии фактов — дружелюбная заглушка.
    /// </summary>
    public async Task<MorningBriefResult> BuildAsync(CancellationToken ct = default)
    {
        var today = DateOnly.FromDateTime(_localClock());
        List<MorningBriefFact> facts;
        string? gatherError = null;
        try
        {
            facts = await GatherFactsAsync(today, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            facts = new List<MorningBriefFact>();
            gatherError = ex.Message;
        }

        if (_llm != null)
        {
            try
            {
                var prompt = BuildPrompt(today, facts);
                var llmText = await _llm(prompt, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(llmText))
                    return new MorningBriefResult(llmText.Trim(), RoutineDbNames.OkStatus, facts, gatherError);
            }
            catch (Exception ex)
            {
                gatherError = gatherError is null
                    ? "LLM: " + ex.Message
                    : gatherError + "; LLM: " + ex.Message;
            }
        }

        return new MorningBriefResult(FormatFallback(today, facts),
            RoutineDbNames.FallbackStatus, facts, gatherError);
    }

    // ---------------- сбор фактов ----------------

    /// <summary>Факты на горизонт 0..HorizonDays (+ просроченное «Срочно»).</summary>
    public async Task<List<MorningBriefFact>> GatherFactsAsync(DateOnly today,
        CancellationToken ct = default)
    {
        var facts = new List<MorningBriefFact>();
        var horizonEnd = today.AddDays(HorizonDays);

        // --- люди и дни рождения ---
        var peopleById = new Dictionary<long, MemoryPerson>();
        try
        {
            foreach (var p in _store.ListPeople())
                peopleById[p.Id] = p;
        }
        catch { /* people-таблица может быть недоступна — не критично */ }

        var birthdays = BirthdaysProvider != null
            ? await BirthdaysProvider(ct).ConfigureAwait(false)
            : ScanBirthdaysFromStore(peopleById);

        foreach (var b in birthdays)
        {
            var next = NextBirthday(today, b.Month, b.Day);
            if (next is null || next.Value > horizonEnd) continue;
            var when = next.Value == today ? "сегодня"
                : next.Value == today.AddDays(1) ? "завтра"
                : next.Value.ToString("d MMMM", Russian);
            var note = string.IsNullOrWhiteSpace(b.Note) ? "" : $" — {b.Note.Trim()}";
            facts.Add(new MorningBriefFact(
                $"День рождения: {b.PersonName} ({when}){note}", next, "birthdays"));
        }

        // --- memory items: дедлайны / договорённости / вопросы ---
        List<MemoryItem> items;
        try
        {
            items = _store.ListItems(status: MemoryItemStatus.Active, limit: 500);
        }
        catch
        {
            items = new List<MemoryItem>();
        }

        foreach (var it in items)
        {
            ct.ThrowIfCancellationRequested();
            var date = ExtractDate(it.Content, today);
            switch (it.Type)
            {
                case MemoryItemType.Deadline:
                case MemoryItemType.ActionItem:
                    // Факты без даты в бриф не тащим — иначе получится простыня.
                    if (date is null || date.Value > horizonEnd) continue;
                    facts.Add(new MorningBriefFact(CleanLine(it.Content), date,
                        date.Value <= today.AddDays(1) ? "urgent" : "week"));
                    break;
                case MemoryItemType.OpenQuestion:
                    // Вопрос без даты берём только свежий (≤30 дней).
                    if (date is { } d && d > horizonEnd) continue;
                    if (date is null && it.UpdatedAtUtc < DateTime.UtcNow.AddDays(-30)) continue;
                    facts.Add(new MorningBriefFact(CleanLine(it.Content), date, "questions"));
                    break;
                default:
                    continue;
            }
        }

        // --- незавершённые цели активных тредов ---
        try
        {
            var threads = await _store.ListThreadsAsync(
                projectId: null, threadKind: null, limit: 20, ct).ConfigureAwait(false);
            foreach (var t in threads)
            {
                var goal = t.PinnedGoalMarkdown?.Trim();
                if (string.IsNullOrEmpty(goal)) continue;
                var title = string.IsNullOrWhiteSpace(t.Title) ? $"тред #{t.Id}" : t.Title.Trim();
                facts.Add(new MorningBriefFact($"{title}: {goal}", null, "goals"));
            }
        }
        catch
        {
            // Старые схемы без pinned_goal_markdown: целей просто нет.
        }

        // Просроченные дедлайны — в «Срочно» наверх.
        for (var i = 0; i < facts.Count; i++)
        {
            var f = facts[i];
            if (f.EventDate is { } d && d < today && f.Group is "week" or "questions")
                facts[i] = f with { Group = "urgent" };
        }

        return facts
            .OrderBy(f => GroupOrder(f.Group))
            .ThenBy(f => f.EventDate ?? DateOnly.MaxValue)
            .ToList();
    }

    private static int GroupOrder(string g) => g switch
    {
        "urgent" => 0,
        "week" => 1,
        "birthdays" => 2,
        "goals" => 3,
        "questions" => 4,
        _ => 5,
    };

    // ---------------- LLM prompt ----------------

    /// <summary>Компактный промпт: сегодняшняя дата + сгруппированные факты.</summary>
    private string BuildPrompt(DateOnly today, List<MorningBriefFact> facts)
    {
        var sb = new StringBuilder(1024);
        sb.Append("Сегодня ").Append(today.ToString("dddd, d MMMM yyyy", Russian)).AppendLine(".");
        sb.AppendLine("Составь короткий дружелюбный утренний бриф на русском (5–12 строк, "
            + "по делу, без воды). Сгруппируй: срочное и сегодня, ближайшая неделя, "
            + "дни рождения, открытые цели/вопросы. Если фактов мало — скажи об этом "
            + "тепло и кратко. Формат: Markdown, пункты «- », даты «d MMM».");
        if (facts.Count == 0)
        {
            sb.AppendLine("Фактов на ближайшие дни в памяти не найдено.");
        }
        else
        {
            sb.AppendLine("Факты из личной памяти:");
            foreach (var f in facts)
            {
                sb.Append("- [").Append(f.Group).Append(']');
                if (f.EventDate is { } d)
                    sb.Append(' ').Append(d.ToString("d MMMM", Russian)).Append(':');
                sb.Append(' ').AppendLine(f.Text);
            }
        }
        return sb.ToString();
    }

    // ---------------- fallback-дайджест ----------------

    /// <summary>Детерминированный Markdown-дайджест из фактов (без LLM).</summary>
    public string FormatFallback(DateOnly today, IReadOnlyList<MorningBriefFact> facts)
    {
        var sb = new StringBuilder(1024);
        sb.Append("## 🌅 Утренний бриф — ")
            .Append(today.ToString("dddd, d MMMM", Russian)).AppendLine();
        if (facts.Count == 0)
        {
            sb.AppendLine("В памяти пока нет событий на ближайшие дни — день свободен для фокуса. ✨");
            return sb.ToString();
        }

        AppendGroup(sb, facts, "urgent", "### ⏰ Срочно и сегодня", today);
        AppendGroup(sb, facts, "week", "### 📅 Эта неделя", today);
        AppendGroup(sb, facts, "birthdays", "### 🎂 Дни рождения", today);
        AppendGroup(sb, facts, "goals", "### 🎯 Открытые цели", today);
        AppendGroup(sb, facts, "questions", "### ❓ Открытые вопросы", today);
        return sb.ToString();
    }

    private static void AppendGroup(StringBuilder sb, IReadOnlyList<MorningBriefFact> facts,
        string group, string header, DateOnly today)
    {
        var groupFacts = facts.Where(f => f.Group == group).ToList();
        if (groupFacts.Count == 0) return;
        sb.AppendLine().AppendLine(header);
        foreach (var f in groupFacts)
        {
            sb.Append("- ");
            if (f.EventDate is { } d)
            {
                var dateText = d == today
                    ? "сегодня"
                    : d.ToString("d MMM", Russian);
                sb.Append("**").Append(dateText).Append("** — ");
            }
            sb.AppendLine(f.Text);
        }
    }

    // ---------------- парсинг дат и дней рождения ----------------

    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    private static readonly Regex IsoDate = new(
        @"\b(?<y>20\d{2})-(?<m>0[1-9]|1[0-2])-(?<d>0[1-9]|[12]\d|3[01])\b",
        RegexOptions.Compiled);

    private static readonly Regex RuNumericDate = new(
        @"\b(?<d>0?[1-9]|[12]\d|3[01])[.\-/](?<m>0?[1-9]|1[0-2])(?:[.\-/](?<y>20\d{2}|\d{2}))?\b",
        RegexOptions.Compiled);

    // «15 марта», «15 марта 2026», «до 3 апреля»
    private static readonly Regex RuMonthNameDate = new(
        @"\b(?<d>[1-9]|[12]\d|3[01])\s+(?<mon>января|февраля|марта|апреля|мая|июня|июля|августа|сентября|октября|ноября|декабря)(?:\s+(?<y>20\d{2}))?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] BirthdayMarkers =
        ["день рождения", "дня рождения", "днюха", "др ", "д/р", "birthday", "родился", "родилась"];

    /// <summary>
    /// Вытащить дату события из текста факта: ISO «2026-12-01», «01.12[.2026]»,
    /// «1 декабря [2026]» + слова «сегодня/завтра/послезавтра».
    /// Без года — ближайшее наступление (сегодня → +1 год).
    /// </summary>
    public static DateOnly? ExtractDate(string text, DateOnly today)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.ToLowerInvariant();

        if (t.Contains("послезавтра")) return today.AddDays(2);
        if (t.Contains("завтра")) return today.AddDays(1);
        if (Regex.IsMatch(t, @"\bсегодня\b")) return today;

        var m = IsoDate.Match(text);
        if (m.Success &&
            DateOnly.TryParseExact(m.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var iso))
            return iso;

        m = RuMonthNameDate.Match(t);
        if (m.Success)
        {
            var day = int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
            var month = MonthFromName(m.Groups["mon"].Value);
            var year = m.Groups["y"].Success
                ? int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture)
                : 0;
            var y = year > 0 ? year : today.Year;
            if (month > 0 && day <= DateTime.DaysInMonth(y, month))
            {
                var candidate = new DateOnly(y, month, day);
                if (year == 0 && candidate < today) candidate = candidate.AddYears(1);
                return candidate;
            }
        }

        m = RuNumericDate.Match(text);
        if (m.Success)
        {
            var day = int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
            var month = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
            var year = 0;
            if (m.Groups["y"].Success)
            {
                year = int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);
                if (year < 100) year += 2000;
            }
            var y = year > 0 ? year : today.Year;
            if (month <= 12 && day <= DateTime.DaysInMonth(y, month))
            {
                var candidate = new DateOnly(y, month, day);
                if (year == 0 && candidate < today) candidate = candidate.AddYears(1);
                return candidate;
            }
        }

        return null;
    }

    private static int MonthFromName(string name) => name switch
    {
        "января" => 1, "февраля" => 2, "марта" => 3, "апреля" => 4,
        "мая" => 5, "июня" => 6, "июля" => 7, "августа" => 8,
        "сентября" => 9, "октября" => 10, "ноября" => 11, "декабря" => 12,
        _ => 0,
    };

    /// <summary>Ближайшее наступление дня рождения (без учёта года).</summary>
    private static DateOnly? NextBirthday(DateOnly today, int month, int day)
    {
        if (month is < 1 or > 12) return null;
        var year = today.Year;
        if (day > DateTime.DaysInMonth(year, month))
        {
            // 29 февраля в невисокосный год → 28 февраля.
            if (month == 2 && day == 29) day = 28;
            else return null;
        }
        var candidate = new DateOnly(year, month, day);
        return candidate < today ? candidate.AddYears(1) : candidate;
    }

    /// <summary>
    /// Дни рождения без внешнего провайдера: заметки People + MemoryItem
    /// с ключевыми словами и датой (scope Person → имя из People).
    /// </summary>
    private IReadOnlyList<MorningBirthday> ScanBirthdaysFromStore(
        Dictionary<long, MemoryPerson> peopleById)
    {
        var list = new List<MorningBirthday>();
        var today = DateOnly.FromDateTime(_localClock());
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? name, string text)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            var lower = text.ToLowerInvariant();
            if (!BirthdayMarkers.Any(m => lower.Contains(m))) return;
            var date = ExtractDate(text, today);
            if (date is null) return;
            var key = name.Trim();
            if (!seen.Add(key)) return;
            var note = CleanLine(text, 120);
            list.Add(new MorningBirthday(key, date.Value.Month, date.Value.Day, null, note));
        }

        foreach (var p in peopleById.Values)
            if (!string.IsNullOrWhiteSpace(p.Notes))
                TryAdd(p.Name, p.Notes);

        List<MemoryItem> items;
        try { items = _store.ListItems(status: MemoryItemStatus.Active, limit: 500); }
        catch { return list; }

        foreach (var it in items)
        {
            string? name;
            if (it.ScopeType == MemoryScopeType.Person && it.ScopeId is { } pid &&
                peopleById.TryGetValue(pid, out var person))
            {
                name = person.Name;
            }
            else if (it.Type is MemoryItemType.PersonFact or MemoryItemType.Fact)
            {
                name = ExtractPersonName(it.Content);
            }
            else
            {
                continue;
            }
            TryAdd(name, it.Content);
        }
        return list;
    }

    /// <summary>Имя из «У Мамы день рождения 15 марта» / «День рождения Ани …».</summary>
    private static readonly Regex PersonNamePatterns = new(
        @"у\s+(?<n>[А-ЯЁ][а-яё]+)\s+день\s+рождения|день\s+рождения\s+(?<n>[А-ЯЁ][а-яё]+)|(?<n>[А-ЯЁ][а-яё]+)\s*[:-]\s*(?:день\s+рождения|др\b)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string? ExtractPersonName(string text)
    {
        var m = PersonNamePatterns.Match(text);
        return m.Success ? m.Groups["n"].Value : null;
    }

    private static string CleanLine(string text, int max = 220)
    {
        var one = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return one.Length <= max ? one : one[..max].TrimEnd() + "…";
    }
}
