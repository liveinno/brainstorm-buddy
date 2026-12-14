using System.Globalization;

namespace BrainstormBuddy.Routines;

/// <summary>Тип фоновой задачи (BB-083 этап D): встроенный утренний бриф или
/// пользовательская рутина с промптом и инструментами.</summary>
public enum RoutineKind
{
    MorningBrief,
    Custom,
}

/// <summary>Вид расписания: ежедневно в <see cref="ScheduledRoutine.TimeLocal"/>,
/// по дням недели (<see cref="ScheduledRoutine.DaysOfWeek"/>, 1=Пн..7=Вс),
/// каждые <see cref="ScheduledRoutine.IntervalMinutes"/> минут или одноразово
/// в дату <see cref="ScheduledRoutine.DateLocal"/> + время <see cref="ScheduledRoutine.TimeLocal"/>.</summary>
public enum RoutineScheduleKind
{
    Daily,
    Weekdays,
    IntervalMinutes,
    /// <summary>Разовый запуск: <see cref="ScheduledRoutine.DateLocal"/> («yyyy-MM-dd»,
    /// локальная) в <see cref="ScheduledRoutine.TimeLocal"/>. Дата в прошлом — рутина
    /// больше не срабатывает (просрочена), даже с catch_up.</summary>
    OneTime,
}

/// <summary>Канал доставки результата рутины.</summary>
public enum RoutineDeliveryChannel
{
    Buddy,
    Telegram,
    Both,
}

/// <summary>Статус запуска в журнале <c>RoutineRuns.status</c>.</summary>
public enum RoutineRunResult
{
    Running,
    Ok,
    Fallback,
    Error,
    /// <summary>Прогон прошёл, но отправлять было нечего — все найденные
    /// элементы уже в routine_seen_items / маркер «новых элементов нет».</summary>
    Skipped,
    /// <summary>Прогон не выполнялся по состоянию LLM-шлюза: LLM выключена,
    /// на паузе, нет ключа/модели/адреса провайдера. НЕ сбой провайдера —
    /// фактическая ошибка исполнения остаётся <see cref="Error"/>.</summary>
    Blocked,
}

/// <summary>Чем инициирован запуск (<c>RoutineRuns.trigger_kind</c>).</summary>
public enum RoutineTriggerKind
{
    Scheduled,
    CatchUp,
    Manual,
}

/// <summary>
/// Строковые значения колонок SQLite-схемы v4 (контракт BB-083):
/// <c>ScheduledRoutines.kind/schedule_kind/delivery_channel</c>,
/// <c>RoutineRuns.trigger_kind/status</c>. Именно эти литералы лежат в БД —
/// любые переименования синхронизируются с мигратором v4.
/// </summary>
public static class RoutineDbNames
{
    public const string MorningBriefKind = "morning_brief";
    public const string CustomKind = "custom";

    public const string DailySchedule = "daily";
    public const string WeekdaysSchedule = "weekdays";
    public const string IntervalSchedule = "interval_minutes";
    public const string OneTimeSchedule = "one_time";

    public const string BuddyChannel = "buddy";
    public const string TelegramChannel = "telegram";
    public const string BothChannel = "both";

    public const string ScheduledTrigger = "scheduled";
    public const string CatchUpTrigger = "catch_up";
    public const string ManualTrigger = "manual";
    /// <summary>«blocked» — запуск не выполнялся из-за состояния LLM
    /// (выключена/пауза/нет ключа/модели); причина — в error_text.</summary>
    public const string BlockedStatus = "blocked";

    public const string RunningStatus = "running";
    public const string OkStatus = "ok";
    public const string FallbackStatus = "fallback";
    public const string ErrorStatus = "error";

    /// <summary>«skipped» — прогон без отправки («skipped: no new items», дедупликация экрана 08).</summary>
    public const string SkippedStatus = "skipped";

    public static string ToDb(RoutineKind kind) => kind switch
    {
        RoutineKind.MorningBrief => MorningBriefKind,
        _ => CustomKind,
    };

    public static RoutineKind KindFromDb(string? s) =>
        string.Equals(s, MorningBriefKind, StringComparison.OrdinalIgnoreCase)
            ? RoutineKind.MorningBrief
            : RoutineKind.Custom;

    public static string ToDb(RoutineScheduleKind kind) => kind switch
    {
        RoutineScheduleKind.Weekdays => WeekdaysSchedule,
        RoutineScheduleKind.IntervalMinutes => IntervalSchedule,
        RoutineScheduleKind.OneTime => OneTimeSchedule,
        _ => DailySchedule,
    };

    public static RoutineScheduleKind ScheduleFromDb(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        WeekdaysSchedule => RoutineScheduleKind.Weekdays,
        IntervalSchedule => RoutineScheduleKind.IntervalMinutes,
        OneTimeSchedule => RoutineScheduleKind.OneTime,
        _ => RoutineScheduleKind.Daily,
    };

    public static string ToDb(RoutineDeliveryChannel channel) => channel switch
    {
        RoutineDeliveryChannel.Buddy => BuddyChannel,
        RoutineDeliveryChannel.Telegram => TelegramChannel,
        _ => BothChannel,
    };

    public static RoutineDeliveryChannel ChannelFromDb(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        BuddyChannel => RoutineDeliveryChannel.Buddy,
        TelegramChannel => RoutineDeliveryChannel.Telegram,
        _ => RoutineDeliveryChannel.Both,
    };

    public static string ToDb(RoutineTriggerKind kind) => kind switch
    {
        RoutineTriggerKind.CatchUp => CatchUpTrigger,
        RoutineTriggerKind.Manual => ManualTrigger,
        _ => ScheduledTrigger,
    };

    public static RoutineTriggerKind TriggerFromDb(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        CatchUpTrigger => RoutineTriggerKind.CatchUp,
        ManualTrigger => RoutineTriggerKind.Manual,
        _ => RoutineTriggerKind.Scheduled,
    };

    public static string ToDb(RoutineRunResult status) => status switch
    {
        RoutineRunResult.Ok => OkStatus,
        RoutineRunResult.Fallback => FallbackStatus,
        RoutineRunResult.Error => ErrorStatus,
        RoutineRunResult.Skipped => SkippedStatus,
        RoutineRunResult.Blocked => BlockedStatus,
        _ => RunningStatus,
    };

    public static RoutineRunResult ResultFromDb(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        OkStatus => RoutineRunResult.Ok,
        FallbackStatus => RoutineRunResult.Fallback,
        ErrorStatus => RoutineRunResult.Error,
        SkippedStatus => RoutineRunResult.Skipped,
        BlockedStatus => RoutineRunResult.Blocked,
        _ => RoutineRunResult.Running,
    };
}

/// <summary>
/// Строка <c>ScheduledRoutines</c>: расписание + содержимое фоновой задачи.
/// Проперти названы по contract-колонкам (<c>time_local → TimeLocal</c> и т.д.).
/// </summary>
public sealed class ScheduledRoutine
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public RoutineKind Kind { get; set; } = RoutineKind.Custom;
    public bool Enabled { get; set; } = true;
    public RoutineScheduleKind ScheduleKind { get; set; } = RoutineScheduleKind.Daily;

    /// <summary>Локальное время запуска «HH:mm» (для Daily/Weekdays).</summary>
    public string TimeLocal { get; set; } = "06:00";

    /// <summary>Дни недели через запятую: «1,2,3,4,5» (Пн=1..Вс=7).</summary>
    public string DaysOfWeek { get; set; } = "";

    /// <summary>Интервал в минутах (для <see cref="RoutineScheduleKind.IntervalMinutes"/>).</summary>
    public int IntervalMinutes { get; set; }

    /// <summary>Локальная дата разового запуска «yyyy-MM-dd»
    /// (только для <see cref="RoutineScheduleKind.OneTime"/>; иначе пусто).</summary>
    public string DateLocal { get; set; } = "";

    /// <summary>Догнать пропущенный «сегодня» запуск после сна/выключения ПК.</summary>
    public bool CatchUpMissedToday { get; set; } = true;

    /// <summary>Целевое пространство (mem_project.id); null = общий контекст.</summary>
    public long? SpaceId { get; set; }

    /// <summary>Текст задания для Custom-рутин («проверь вакансии…»).</summary>
    public string PromptText { get; set; } = "";

    /// <summary>JSON пресет/allowlist инструментов (Wave 2 исполняет через SpaceToolPolicy).</summary>
    public string? AllowedToolsJson { get; set; }

    /// <summary>Детерминированная дедупликация элементов (opt-in, колонка
    /// <c>dedup_enabled</c>): прогон обязан вернуть список «одна строка — один
    /// элемент» вида <c>- [название](https://url)</c> или маркер
    /// <c>NO_NEW_ITEMS</c>; хост фильтрует по <c>routine_seen_items</c> и шлёт
    /// только новое. false — обычный текстовый вывод без разбора.</summary>
    public bool DedupEnabled { get; set; }

    public RoutineDeliveryChannel DeliveryChannel { get; set; } = RoutineDeliveryChannel.Both;
    public int MaxSteps { get; set; } = 50;
    public int TimeoutSec { get; set; } = 300;

    public RoutinePaidSearchSettings PaidSearch { get; set; } = RoutinePaidSearchSettings.Default;
    /// <summary>Exact query and source for a direct-chat grant. Null preserves editor-approved intent.</summary>
    public RoutinePaidSearchApproval? PaidSearchApproval { get; internal set; }
    public string? PaidSearchApprovedQuery => PaidSearchApproval?.Query;

    public DateTime? LastRunUtc { get; set; }
    public string LastStatus { get; set; } = "";
    public string LastSummary { get; set; } = "";
    public string? LastError { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public ScheduledRoutine CopyForEdit() => (ScheduledRoutine)MemberwiseClone();

    public bool HasSameExecutionSettings(ScheduledRoutine other) =>
        Name == other.Name && Kind == other.Kind && Enabled == other.Enabled && SpaceId == other.SpaceId &&
        PromptText == other.PromptText && AllowedToolsJson == other.AllowedToolsJson && DedupEnabled == other.DedupEnabled &&
        DeliveryChannel == other.DeliveryChannel && MaxSteps == other.MaxSteps && TimeoutSec == other.TimeoutSec &&
        ScheduleKind == other.ScheduleKind && TimeLocal == other.TimeLocal && DaysOfWeek == other.DaysOfWeek &&
        DateLocal == other.DateLocal && IntervalMinutes == other.IntervalMinutes && CatchUpMissedToday == other.CatchUpMissedToday;

    /// <summary>Распарсенный набор дней недели (Пн=1..Вс=7); пусто = все дни.</summary>
    public IReadOnlyList<int> ParseDaysOfWeek()
    {
        if (string.IsNullOrWhiteSpace(DaysOfWeek)) return Array.Empty<int>();
        var days = new List<int>(7);
        foreach (var part in DaysOfWeek.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) && d is >= 1 and <= 7)
                days.Add(d);
        return days;
    }

    /// <summary>Локальное время запуска или null при битом значении.</summary>
    public TimeOnly? ParseTimeLocal() =>
        TimeOnly.TryParse(TimeLocal, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
            ? t
            : null;

    /// <summary>Локальная дата разового запуска или null при битом/пустом значении.</summary>
    public DateOnly? ParseDateLocal() =>
        DateOnly.TryParseExact(DateLocal, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var d)
            ? d
            : null;

    /// <summary>
    /// Слот «в <see cref="TimeLocal"/>» применим к этой локальной дате
    /// (день недели входит в DaysOfWeek; пустой список = каждый день;
    /// OneTime — ровно в <see cref="DateLocal"/>).
    /// Для <see cref="RoutineScheduleKind.IntervalMinutes"/> всегда false —
    /// интервальные рутины планируются не по слоту дня.
    /// </summary>
    public bool RunsOnLocalDate(DateOnly date) => ScheduleKind switch
    {
        RoutineScheduleKind.Daily => true,
        RoutineScheduleKind.Weekdays => MatchesDayOfWeek(date),
        RoutineScheduleKind.OneTime => ParseDateLocal() == date,
        _ => false,
    };

    private bool MatchesDayOfWeek(DateOnly date)
    {
        var days = ParseDaysOfWeek();
        var iso = ((int)date.DayOfWeek + 6) % 7 + 1; // DayOfWeek.Sunday=0 → ISO 7
        return days.Count == 0 || days.Contains(iso);
    }

    /// <summary>Локальный момент запуска «в эту дату» (сегодняшний слот) или null.</summary>
    public DateTime? DueLocalOn(DateOnly date)
    {
        var t = ParseTimeLocal();
        return t.HasValue && RunsOnLocalDate(date) ? date.ToDateTime(t.Value) : null;
    }

    /// <summary>
    /// Следующее локальное время запуска после <paramref name="afterLocal"/>
    /// (строго позже). Для Daily/Weekdays перебирает ближайшие 14 дней;
    /// для IntervalMinutes — оценка «сейчас + интервал» (точные тики планировщик
    /// считает от LastRunUtc); для OneTime — сам слот, если он ещё впереди
    /// (просроченная разовая рутина возвращает null). null — расписание неразрешимо.
    /// </summary>
    public DateTime? NextOccurrenceLocal(DateTime afterLocal)
    {
        if (ScheduleKind == RoutineScheduleKind.IntervalMinutes)
            return IntervalMinutes > 0 ? afterLocal.AddMinutes(IntervalMinutes) : null;

        var time = ParseTimeLocal();
        if (time is null) return null;

        if (ScheduleKind == RoutineScheduleKind.OneTime)
        {
            var day = ParseDateLocal();
            if (day is null) return null;
            var once = day.Value.ToDateTime(time.Value);
            return once > afterLocal ? once : null;
        }

        var startDay = DateOnly.FromDateTime(afterLocal);
        for (var i = 0; i < 14; i++)
        {
            var day = startDay.AddDays(i);
            if (!RunsOnLocalDate(day)) continue;
            var due = day.ToDateTime(time.Value);
            if (due > afterLocal) return due;
        }
        return null;
    }

    /// <summary>
    /// Истёк ли сегодняшний слот: расписание применимо к <paramref name="localNow"/>
    /// и <paramref name="localNow"/> уже позже <see cref="TimeLocal"/>.
    /// </summary>
    public bool IsDueSlotMissedOrArrived(DateTime localNow)
    {
        var due = DueLocalOn(DateOnly.FromDateTime(localNow));
        return due.HasValue && localNow >= due.Value;
    }

    /// <summary>
    /// Пропустили ли мы «сегодняшний» запуск до просыпания (PC спал в слот):
    /// слот наступил, но реального запуска за эти локальные сутки не было.
    /// Используется только при <see cref="CatchUpMissedToday"/> = true и вместе
    /// с проверкой журнала запусков (идемпотентность по дате).
    /// </summary>
    public bool ShouldCatchUpToday(DateTime localNow) =>
        CatchUpMissedToday && IsDueSlotMissedOrArrived(localNow);
}

/// <summary>Local limits for one run, in addition to the installation-wide limits.</summary>
public readonly record struct RoutinePaidSearchSettings(
    bool Allowed, int MaxQueriesPerRun, decimal MaxRublesPerRun, bool ReuseCache)
{
    public bool CanSpend => Allowed && MaxQueriesPerRun > 0 && MaxRublesPerRun > 0m;
    public static RoutinePaidSearchSettings Default => new(false, 0, 0m, true);
}

/// <summary>Host-only identity of the already claimed scheduler run.</summary>
public sealed class RoutineRunContext
{
    /// <summary>Верхняя граница записываемых в журнал вызовов инструментов —
    /// журнал остаётся компактным даже при длинном tool-цикле.</summary>
    internal const int MaxRecordedToolUses = 40;

    private List<RoutineSeenItem>? _sentItems;
    private List<RoutineToolUse>? _toolUses;
    private List<RoutineDeliveryMark>? _deliveries;

    internal RoutineRunContext(RoutineRun run, bool agentInitiated)
    {
        RoutineId = run.RoutineId;
        RootTaskId = FormattableString.Invariant($"routine-run:{run.Id}:{run.StartedUtc.Ticks}");
        AgentInitiated = agentInitiated;
    }

    public long RoutineId { get; }
    public string RootTaskId { get; }
    public bool AgentInitiated { get; }

    // Record only this run's candidates; the scheduler commits them after delivery.
    internal IReadOnlyList<RoutineSeenItem>? SentItems => _sentItems;
    internal void RecordSentItem(RoutineSeenItem item) => (_sentItems ??= []).Add(item);

    /// <summary>Терминальный исход, выставленный исполнителем: запуск не дал
    /// результата (Blocked — шлюз LLM; Error — сбой). null — исход по тексту.</summary>
    public RoutineRunResult? OutcomeStatus { get; internal set; }
    /// <summary>Причина терминального исхода (error_text журнала).</summary>
    public string? OutcomeError { get; internal set; }

    /// <summary>Запуск не выполнялся: LLM выключена/на паузе/нет ключа/модели.</summary>
    public void ReportBlocked(string reason) { OutcomeStatus = RoutineRunResult.Blocked; OutcomeError = reason; }
    /// <summary>Запуск упал: сбой провайдера/инструментов (фактическая ошибка).</summary>
    public void ReportFailure(string reason) { OutcomeStatus = RoutineRunResult.Error; OutcomeError = reason; }

    /// <summary>Выполненные вызовы инструментов прогона — имя + статус,
    /// БЕЗ аргументов (аргументы могут содержать секреты).</summary>
    public IReadOnlyList<RoutineToolUse>? ToolUses => _toolUses;
    public void RecordToolUse(string name, string status)
    {
        if ((_toolUses?.Count ?? 0) >= MaxRecordedToolUses) return;
        (_toolUses ??= []).Add(new RoutineToolUse(name, status));
    }

    /// <summary>Суммарные токены прогона по фактическому usage (null —
    /// провайдер usage не сообщил / LLM не вызывалась; это НЕ «ноль»).</summary>
    public int? PromptTokens { get; internal set; }
    public int? CompletionTokens { get; internal set; }
    public void RecordUsage(int promptTokens, int completionTokens)
    {
        PromptTokens = (PromptTokens ?? 0) + Math.Max(0, promptTokens);
        CompletionTokens = (CompletionTokens ?? 0) + Math.Max(0, completionTokens);
    }

    /// <summary>Фактическая доставка по каналам («buddy»/«telegram» → статус).</summary>
    public IReadOnlyList<RoutineDeliveryMark>? Deliveries => _deliveries;
    public void RecordDelivery(string channel, string status)
        => (_deliveries ??= []).Add(new RoutineDeliveryMark(channel, status));
    /// <summary>Запрошенные рутиной каналы доставки.</summary>
    internal static IReadOnlyList<string> ExpectedDeliveryChannels(RoutineDeliveryChannel requested) =>
        requested switch
        {
            RoutineDeliveryChannel.Buddy => ["buddy"],
            RoutineDeliveryChannel.Telegram => ["telegram"],
            _ => ["buddy", "telegram"],
        };

    /// <summary>ВСЕ запрошенные каналы подтвердили отправку ("ok") — только тогда
    /// элементы можно помечать «сообщёнными»: «buddy ok» НЕ покрывает упавший
    /// telegram. Меток нет вообще — делегат без журналирования (legacy/тесты),
    /// считаем доставленным.</summary>
    internal bool DeliverySatisfied(RoutineDeliveryChannel requested)
    {
        if (_deliveries is not { Count: > 0 } d) return true;
        return ExpectedDeliveryChannels(requested).All(ch =>
            d.Any(m => string.Equals(m.Channel, ch, StringComparison.OrdinalIgnoreCase)
                && string.Equals(m.Status, "ok", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Запрошенные каналы со статусом "failed" (null — провалов нет).
    /// "off" (канал не настроен) — не ошибка прогона, но и не подтверждение.</summary>
    internal string? FailedDeliveryChannels(RoutineDeliveryChannel requested)
    {
        if (_deliveries is not { Count: > 0 } d) return null;
        var failed = ExpectedDeliveryChannels(requested)
            .Where(ch => d.Any(m => string.Equals(m.Channel, ch, StringComparison.OrdinalIgnoreCase)
                && string.Equals(m.Status, "failed", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return failed.Count > 0 ? string.Join(", ", failed) : null;
    }

    /// <summary>Делегат доставки упал/не отметил часть каналов — добиваем
    /// "failed" всем запрошенным без отметки (консервативно для dedup).</summary>
    internal void MarkDeliveryFailed(RoutineDeliveryChannel requested)
    {
        foreach (var ch in ExpectedDeliveryChannels(requested))
            if (_deliveries?.Any(m => string.Equals(m.Channel, ch, StringComparison.OrdinalIgnoreCase)) != true)
                RecordDelivery(ch, "failed");
    }
}

/// <summary>Paid-search accounting from the common ledger; unknown charges are separate.</summary>
public readonly record struct RoutinePaidSearchUsage(
    int Attempts, decimal EstimatedRubles, decimal UnknownRubles, int CacheHits);

/// <summary>Строка <c>RoutineRuns</c> — один запуск рутины (журнал + идемпотентность).</summary>
public sealed class RoutineRun
{
    public long Id { get; set; }
    public long RoutineId { get; set; }

    /// <summary>Локальная дата запуска «yyyy-MM-dd» — половина идемпотентного ключа.</summary>
    public string LocalDate { get; set; } = "";

    /// <summary>«{routineId}:{localDate}» для scheduled/catch_up,
    /// «{routineId}:manual:{ticks}» для manual.</summary>
    public string IdempotencyKey { get; set; } = "";

    public RoutineTriggerKind TriggerKind { get; set; } = RoutineTriggerKind.Scheduled;
    public RoutineRunResult Status { get; set; } = RoutineRunResult.Running;
    public DateTime StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public string OutputText { get; set; } = "";
    public string? ErrorText { get; set; }

    /// <summary>Тред пространства (mem_meeting.id), куда записан результат.</summary>
    public long? ThreadId { get; set; }

    /// <summary>Долговременный факт-резюме (mem_item.id, source="routine:{name}").</summary>
    public long? MemoryItemId { get; set; }

    /// <summary>Null for runs without accounting data, including runs from older versions.</summary>
    public RoutinePaidSearchUsage? PaidSearchUsage { get; internal set; }

    /// <summary>Вызванные инструменты прогона (имя+статус, без аргументов).
    /// null — нет данных: прогоны старых версий и путь без tool-цикла.</summary>
    public IReadOnlyList<RoutineToolUse>? ToolsUsed { get; internal set; }

    /// <summary>Токены запроса прогона (фактический usage; null — не сообщён).</summary>
    public int? PromptTokens { get; internal set; }
    public int? CompletionTokens { get; internal set; }

    /// <summary>Фактическая доставка по каналам; null — старые прогоны или
    /// запуск без доставки (skipped/blocked/error).</summary>
    public IReadOnlyList<RoutineDeliveryMark>? Deliveries { get; internal set; }

    /// <summary>Длительность прогона (null — ещё выполняется).</summary>
    public TimeSpan? Duration => FinishedUtc is { } f ? f - StartedUtc : null;
}

/// <summary>Один вызов инструмента в журнале прогона: только имя и статус —
/// аргументы не журналируются (могут содержать секреты/личные данные).</summary>
public sealed record RoutineToolUse(string Name, string Status);

/// <summary>Факт отправки по каналу доставки: "ok" | "failed" | "off".</summary>
public sealed record RoutineDeliveryMark(string Channel, string Status);

/// <summary>Итог прогона <see cref="RoutineSchedulerService"/> — payload события
/// <see cref="RoutineSchedulerService.RoutineRunCompleted"/> и результата RunNowAsync.</summary>
public sealed class RoutineRunCompletedEventArgs : EventArgs
{
    public required ScheduledRoutine Routine { get; init; }
    public required RoutineRun Run { get; init; }

    /// <summary>Текст результата (бриф/выжимка рутины); пусто при ошибке.</summary>
    public string OutputText => Run.OutputText;
}

/// <summary>
/// Элемент, уже присланный рутиной в Telegram (таблица <c>routine_seen_items</c>) —
/// основа дедупликации «не слать дважды» между прогонами. <see cref="ItemKey"/> —
/// устойчивый ключ элемента внутри рутины (например, url, id новости/акции или
/// content-hash); пара (routine_id, item_key) UNIQUE.
/// </summary>
public sealed record RoutineSeenItem(
    string ItemKey,
    string? Title = null,
    string? Url = null,
    string? ContentHash = null,
    DateTime? SentAtUtc = null);
