namespace BrainstormBuddy.Tools.Host;

/// <summary>
/// BB-084: чистый шов самонастройки и самодиагностики Buddy для инструментов
/// (routine_*, space_*, scenario_set, thread_set_goal, settings_update_safe,
/// buddy_diagnose). Реализация — в app-проекте (WPF/AppConfig/планировщик),
/// ядро владеет только контрактом и DTO.
///
/// Контракт: методы возвращают ФАКТИЧЕСКОЕ состояние после применения
/// (upsert/switch/update → актуальный снапшот сущности). Доменные отказы
/// (сущность не найдена, недопустимое значение) — <see cref="SelfConfigException"/>
/// со стабильным ErrorCode; прочие исключения маппятся исполнителем в
/// "self-config-failed". НИКАКИХ сырых секретов в DTO: ApiKey/BotToken не
/// покидают хост ни в каком виде.
/// </summary>
public interface ISelfConfigHost
{
    // ---- рутины ----

    /// <summary>Все рутины (включая отключённые), в стабильном порядке.</summary>
    Task<IReadOnlyList<SelfConfigRoutineInfo>> ListRoutinesAsync(CancellationToken ct);

    /// <summary>Живой каталог инструментов, реально доступных фоновому актору
    /// рутин (BackgroundJob, Full scope): собственные регистрации, browser_*,
    /// динамические MCP-инструменты и новые регистрации. НЕ фиксированный
    /// whitelist — хост строит список из того же каталога, что обслуживает
    /// tool-loop и чекбокс-пикер настроек. Пустой список — только когда
    /// каталог не поднят; upsert с tool_ids тогда отклоняет выбор, не сохраняя.</summary>
    Task<IReadOnlyList<SelfConfigRoutineToolEntry>> ListRoutineToolsAsync(CancellationToken ct);

    /// <summary>Создание или обновление рутины. Совпадение — по <see cref="SelfConfigRoutineSpec.Id"/>
    /// (если задан), иначе по <see cref="SelfConfigRoutineSpec.Name"/> (без учёта регистра).
    /// Отсутствующая рутина создаётся. Поля null в spec — «не менять» при обновлении
    /// / дефолт хоста при создании. <see cref="SelfConfigRoutineSpec.ToolIds"/> null —
    /// не менять/дефолт; пустой список — осознанное «без инструментов» (хост пишет
    /// deny по всем группам). Возвращает актуальный снапшот.</summary>
    Task<SelfConfigRoutineInfo> UpsertRoutineAsync(SelfConfigRoutineSpec spec, CancellationToken ct);

    /// <summary>Удаление по числовому id или имени. Не найдена → SelfConfigException("not-found").</summary>
    Task DeleteRoutineAsync(string idOrName, CancellationToken ct);

    /// <summary>Немедленный запуск рутины (manual-триггер, обходит идемпотентность
    /// расписания). Возвращает фактический исход запуска.</summary>
    Task<SelfConfigRoutineRunResult> RunRoutineNowAsync(string idOrName, CancellationToken ct);

    // ---- пространства ----

    /// <summary>Все пространства с пометкой активного (<see cref="SelfConfigSpaceInfo.IsActive"/>).</summary>
    Task<IReadOnlyList<SelfConfigSpaceInfo>> ListSpacesAsync(CancellationToken ct);

    /// <summary>Создание пользовательского пространства. Системные области через
    /// этот шов не создаются. <see cref="SelfConfigSpaceCreateSpec.IsIsolated"/>
    /// может быть только true/false на создании — снятие изоляции с существующего
    /// пространства швом не поддерживается.</summary>
    Task<SelfConfigSpaceInfo> CreateSpaceAsync(SelfConfigSpaceCreateSpec spec, CancellationToken ct);

    /// <summary>Переключение активного пространства в текущем чате.
    /// pinMode: "auto" (роутер может увести) | "pinned" (закрепить) | null — дефолт хоста.</summary>
    Task<SelfConfigSpaceInfo> SwitchSpaceAsync(string spaceIdOrName, string? pinMode, CancellationToken ct);

    /// <summary>Правка Playbook пространства. append=false — полная замена текста,
    /// true — добавление к существующему. Изоляция и права инструментов через этот
    /// шов НЕ меняются (жёсткое правило BB-084).</summary>
    Task<SelfConfigSpaceInfo> UpdateSpacePlaybookAsync(
        string spaceIdOrName, string playbookText, bool append, CancellationToken ct);

    // ---- сценарий и цель треда ----

    /// <summary>Переключение активного сценария/пресета системного промпта
    /// по имени или id. Не найден → SelfConfigException("not-found").</summary>
    Task SetScenarioAsync(string scenarioNameOrId, CancellationToken ct);

    /// <summary>Установка/обновление цели текущего треда (thread goal).</summary>
    Task SetThreadGoalAsync(string goalText, CancellationToken ct);

    // ---- безопасные настройки ----

    /// <summary>Текущие значения ТОЛЬКО whitelisted пользовательских настроек
    /// (SelfConfigSecurityPolicy.AllowedSettingKeys). Секреты/политики сюда не
    /// попадают ни при каких условиях.</summary>
    Task<IReadOnlyDictionary<string, string>> GetSafeSettingsAsync(CancellationToken ct);

    /// <summary>Применение обновлений whitelisted настроек. Ключи уже проверены
    /// политикой ядра; хост обязан валидировать значения и игнорировать
    /// всё вне белого списка (defense in depth).</summary>
    Task UpdateSafeSettingsAsync(IReadOnlyDictionary<string, string> updates, CancellationToken ct);

    // ---- навигация по настройкам (bb059) ----

    /// <summary>Поиск по каталогу настроек (стабильные id → подсвечиваемый
    /// контрол). Возвращает совпадения в порядке релевантности (максимум
    /// <paramref name="limit"/>) БЕЗ значений настроек — только id, заголовок,
    /// секцию, описание и ссылку buddy://settings/&lt;id&gt;. Пустой запрос —
    /// пустой список.</summary>
    Task<IReadOnlyList<SelfConfigSettingLink>> SearchSettingsAsync(
        string query, int limit, CancellationToken ct);

    /// <summary>Открывает окно настроек и подсвечивает контрол по стабильному
    /// <paramref name="settingId"/> (точный контрол, не вкладка). Неизвестный id
    /// → SelfConfigException("not-found"). Возвращает найденную запись.</summary>
    Task<SelfConfigSettingLink> OpenSettingsAsync(string settingId, CancellationToken ct);

    // ---- самодиагностика ----

    /// <summary>Структурированный снимок состояния Buddy. focus: "all" | "llm" |
    /// "browser" | "telegram" | "mcp" | "routines" | "errors" | "space" | null —
    /// хост может пропустить нерелевантные секции (оставить null). Секреты не
    /// возвращаются; строки логов передаются как есть — редакция выполняется
    /// на стороне инструмента (SecretRedactor) перед отдачей модели.</summary>
    Task<BuddyDiagnosticReport> RunDiagnosticsAsync(string? focus, CancellationToken ct);
}

/// <summary>Запись каталога настроек для агента (bb059): стабильный id и
/// deeplink на точный контрол. Значений настроек здесь НЕТ — только метаданные
/// навигации (заголовок/секция/описание уже локализованы хостом).</summary>
public sealed record SelfConfigSettingLink(
    /// <summary>Стабильный id ("ui.maxanswerchars", "voice.oscommandallowlist").</summary>
    string Id,
    string Title,
    /// <summary>Имя вкладки/секции (локализованное).</summary>
    string Section,
    string Description,
    /// <summary>Deeplink вида "buddy://settings/&lt;id&gt;".</summary>
    string Link);

/// <summary>Доменный отказ шва самонастройки со стабильным машинным кодом.</summary>
public sealed class SelfConfigException : Exception
{
    public SelfConfigException(string errorCode, string message) : base(message)
        => ErrorCode = errorCode;

    /// <summary>Стабильный код ("not-found", "invalid-value", "space-locked"),
    /// пробрасывается в BuddyToolResult.ErrorCode.</summary>
    public string ErrorCode { get; }
}

// ============================ DTO: рутины ============================

/// <summary>Снапшот рутины для отдачи модели (BB-084). Поля — уже из формата
/// ScheduledRoutine; выбор инструментов отдаётся как разобранный AllowedToolsJson
/// (ToolIds + ToolsMode), сырой JSON модели не нужен.</summary>
public sealed record SelfConfigRoutineInfo(
    long Id,
    string Name,
    string Kind,
    bool Enabled,
    string ScheduleKind,
    string TimeLocal,
    string DaysOfWeek,
    int IntervalMinutes,
    /// <summary>Локальная дата «yyyy-MM-dd» для schedule_kind="one_time"; иначе "".</summary>
    string DateLocal,
    long? SpaceId,
    string? SpaceName,
    string DeliveryChannel,
    bool DedupEnabled,
    int MaxTelegramMessages,
    string PromptPreview,
    DateTime? LastRunUtc,
    string LastStatus,
    string? LastError,
    string? NextRunLocal,
    /// <summary>Сохранённый набор инструментов (Descriptor.Name) из AllowedToolsJson;
    /// null — «наследует всё» (allowlist не задан). Пустой список при
    /// ToolsMode="none" — осознанное «без инструментов».</summary>
    IReadOnlyList<string>? ToolIds,
    /// <summary>"inherit" | "list" | "none" — фактический режим выбора инструментов.</summary>
    string ToolsMode);

/// <summary>Параметры upsert-вызова. null-поле = «не передано моделью»
/// (при update — не менять, при create — дефолт хоста).</summary>
public sealed class SelfConfigRoutineSpec
{
    public long? Id { get; set; }
    public string? Name { get; set; }
    public string? Prompt { get; set; }
    /// <summary>daily | weekdays | interval_minutes | one_time.</summary>
    public string? ScheduleKind { get; set; }
    /// <summary>"HH:mm" локального времени.</summary>
    public string? TimeLocal { get; set; }
    public int? IntervalMinutes { get; set; }
    /// <summary>Канонический вид "1,3,5" (1=Пн..7=Вс).</summary>
    public string? DaysOfWeek { get; set; }
    /// <summary>"yyyy-MM-dd" локальной даты — обязательна для schedule_kind="one_time".</summary>
    public string? Date { get; set; }
    public string? SpaceIdOrName { get; set; }
    public bool? Enabled { get; set; }
    public bool? SendToTelegram { get; set; }
    public bool? DedupEnabled { get; set; }
    public int? MaxTelegramMessages { get; set; }
    /// <summary>Исходная строка cron_or_schedule, если хост хочет свой парсер.</summary>
    public string? RawSchedule { get; set; }
    /// <summary>Выбор инструментов рутины: null — «не передано» (update — сохранить,
    /// create — дефолт хоста). Пустой список — осознанное «без инструментов».
    /// Элементы — Descriptor.Name или StableId из живого каталога
    /// (<see cref="ISelfConfigHost.ListRoutineToolsAsync"/>); хост канонизирует в Name
    /// (тот же идентификатор, что ставит UI-чекбокс и резолвит SpaceToolPolicy).</summary>
    public IReadOnlyList<string>? ToolIds { get; set; }
}

/// <summary>Исход немедленного запуска рутины.</summary>
public sealed record SelfConfigRoutineRunResult(
    bool Ok,
    /// <summary>"ok" | "skipped: no new items" | "error" — фактический статус.</summary>
    string Status,
    /// <summary>Сообщений отправлено (Telegram/чат).</summary>
    int SentMessages,
    string? Summary,
    string? Error,
    DateTime? FinishedUtc);

/// <summary>Запись живого каталога инструментов для routine_tools_list (2.60):
/// Name — канонический идентификатор для tool_ids (его же кладёт UI-чекбокс-пикер
/// и резолвит SpaceToolPolicy.MatchesAny); StableId — альтернативный вход upsert.</summary>
public sealed record SelfConfigRoutineToolEntry(
    /// <summary>Descriptor.Name, напр. "browser_snapshot".</summary>
    string Name,
    /// <summary>StableId, напр. "browser.snapshot".</summary>
    string StableId,
    string Group,
    /// <summary>"low" | "medium" | "high".</summary>
    string Risk,
    /// <summary>Короткое описание без переносов.</summary>
    string Description);

// ============================ DTO: пространства ============================

/// <summary>Снапшот пространства для отдачи модели.</summary>
public sealed record SelfConfigSpaceInfo(
    long Id,
    string Name,
    string Slug,
    bool IsSystemArea,
    bool IsIsolated,
    string? WorkspacePath,
    string? Description,
    string RouterMode,
    /// <summary>Пространство активно в текущем чате прямо сейчас.</summary>
    bool IsActive);

/// <summary>Параметры создания пространства. IsIsolated может только включать
/// изоляцию при создании — обратной операции через шов нет.</summary>
public sealed record SelfConfigSpaceCreateSpec(
    string Name,
    string? Description,
    string? Playbook,
    string? WorkspacePath,
    bool IsIsolated);

// ============================ DTO: диагностика ============================

/// <summary>Снимок состояния Buddy для buddy_diagnose. Секции могут быть null,
/// если focus их не покрывал или данные недоступны. Сырых секретов нет по
/// контракту; RecentErrors дополнительно редактируется SecretRedactor'ом.</summary>
public sealed record BuddyDiagnosticReport(
    DateTime GeneratedUtc,
    DiagProviderInfo? ActiveProvider,
    DiagSpaceInfo? ActiveSpace,
    DiagThreadInfo? CurrentThread,
    DiagContextTokens? LastContextTokens,
    DiagBrowserRelayStatus? BrowserRelayStatus,
    DiagTelegramStatus? TelegramStatus,
    IReadOnlyList<DiagMcpServerStatus>? McpServers,
    DiagRoutinesSummary? RoutinesSummary,
    /// <summary>Последние ≤15 WARN/ERROR из LoggingService (сырьё — маскирует инструмент).</summary>
    IReadOnlyList<string>? RecentErrors,
    DiagSttMemoryStatus? SttAndMemoryStatus);

/// <summary>Активный LLM-провайдер БЕЗ ApiKey.</summary>
public sealed record DiagProviderInfo(
    string ProviderName,
    string Model,
    string? BaseUrl,
    bool Configured);

/// <summary>Активное пространство.</summary>
public sealed record DiagSpaceInfo(
    long Id,
    string Name,
    string RouterMode,
    string? WorkspacePath,
    bool IsIsolated);

/// <summary>Текущий тред/встреча.</summary>
public sealed record DiagThreadInfo(
    string? MeetingId,
    string? Title,
    bool HasAgenda,
    /// <summary>Первые ~200 символов повестки, не весь текст.</summary>
    string? AgendaPreview,
    bool HasThreadGoal,
    int MessageCount);

/// <summary>Последняя известная разбивка контекстного окна.</summary>
public sealed record DiagContextTokens(
    int TotalTokens,
    int WindowLimit,
    double FillRatio,
    IReadOnlyDictionary<string, int>? Sections);

/// <summary>Доступность браузерного бэкенда.</summary>
public sealed record DiagBrowserRelayStatus(
    bool ExtensionConnected,
    bool CdpAvailable,
    string? Reason);

/// <summary>Состояние Telegram-интеграции БЕЗ токена бота.</summary>
public sealed record DiagTelegramStatus(
    bool Enabled,
    /// <summary>"rich" | "html" | null.</summary>
    string? Mode,
    bool Connected,
    int AdminCount,
    string? LastError);

/// <summary>Состояние одного MCP-сервера.</summary>
public sealed record DiagMcpServerStatus(
    string Id,
    string Name,
    bool Enabled,
    /// <summary>"connected" | "connecting" | "failed" | "disabled".</summary>
    string Status,
    int ToolCount,
    string? LastError);

/// <summary>Сводка по рутинам.</summary>
public sealed record DiagRoutinesSummary(
    int TotalCount,
    int EnabledCount,
    DateTime? LastRunUtc,
    string? LastRunStatus,
    string? LastRoutineName);

/// <summary>STT и память.</summary>
public sealed record DiagSttMemoryStatus(
    string SttEngine,
    bool MemoryEnabled,
    bool E5Ready,
    long FactCount,
    long PeopleCount);
