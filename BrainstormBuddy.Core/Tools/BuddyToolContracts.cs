using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Core.Images;

namespace BrainstormBuddy.Tools;

/// <summary>Кто инициировал вызов инструмента (actor назначает host-код, не модель).</summary>
public enum BuddyToolActor
{
    Voice,
    MainLlm,
    Mcp,
    /// <summary>Дочерний вызов внутри Voice→Main делегации: применяется intersection Voice+MainLlm.</summary>
    Delegation,
    BackgroundJob
}

/// <summary>Откуда структурно пришёл вызов. Никогда не восстанавливать из текста промпта.</summary>
public sealed record BuddyToolOrigin(
    BuddyToolActor Actor,
    /// <summary>Исходный actor для делегированных вызовов (Voice при Voice→Main).</summary>
    BuddyToolActor? ParentActor = null,
    string? JobId = null,
    string? CallId = null);

/// <summary>Группа инструментов для групповых policy override'ов.</summary>
public enum BuddyToolGroup
{
    MemoryMeetings,
    Documents,
    Mcp,
    Web,
    Browser,
    BuddyWindow,
    LocalFiles,
    OsCommands,
    DesktopObservation,
    /// <summary>BB-082: управление чужими окнами (click/type/key/scroll/drag/activate).
    /// Отдельно от DesktopObservation: наблюдение read-only, контроль — запись ввода.</summary>
    DesktopControl
}

public enum BuddyPolicyMode
{
    AllowAll,
    AskEach,
    Deny,
    /// <summary>Только для override'ов: откат на базовый режим актора.</summary>
    Inherit
}

public enum BuddyToolRisk
{
    Low,
    Medium,
    High
}

/// <summary>Результат разрешения политики для конкретного вызова.</summary>
public enum BuddyPolicyDecision
{
    Allow,
    Ask,
    Deny
}

/// <summary>
/// Scope вызова: какие группы инструментов вообще достижимы в данном контексте.
/// Ограничивает, но никогда не расширяет: policy и safety применяются поверх.
/// </summary>
public sealed record BuddyToolScope(
    IReadOnlySet<BuddyToolGroup> AllowedGroups,
    bool IsFullAuto = false)
{
    public static readonly BuddyToolScope Full = new(
        new HashSet<BuddyToolGroup>(Enum.GetValues<BuddyToolGroup>()),
        IsFullAuto: true);

    public bool Allows(BuddyToolGroup group) => AllowedGroups.Contains(group);

    public BuddyToolScope Intersect(BuddyToolScope other) => new(
        new HashSet<BuddyToolGroup>(AllowedGroups.Where(other.AllowedGroups.Contains)),
        IsFullAuto && other.IsFullAuto);
}

/// <summary>Доступность инструмента в данный момент (независимо от политики).</summary>
public sealed record BuddyToolAvailability(
    bool Available,
    string? Reason = null,
    /// <summary>Стабильный машинный код причины недоступности (не локализуется);
    /// dispatcher пробрасывает его в <see cref="BuddyToolResult.ErrorCode"/>.</summary>
    string? Code = null,
    /// <summary>Стабильный id настройки (SettingsCatalog), которая снимает
    /// недоступность («voice.oscommands» для выключенных OS-команд): dispatcher
    /// переносит его в <see cref="BuddyToolResult.SettingsTarget"/>, и адаптеры
    /// добавляют в ответ ссылку buddy://settings/&lt;id&gt;.</summary>
    string? SettingsTarget = null)
{
    public static readonly BuddyToolAvailability Ok = new(true);
    public static BuddyToolAvailability Unavailable(string reason) => new(false, reason);
    /// <summary>Недоступность со структурным кодом (например, desktop-control-disabled)
    /// и опциональной ссылкой на настройку, которая её снимает.</summary>
    public static BuddyToolAvailability Unavailable(string code, string reason,
        string? settingsTarget = null) => new(false, reason, code, settingsTarget);
}

/// <summary>
/// Опциональный синхронный «выключатель» инструмента: реализация отвечает,
/// активен ли инструмент прямо сейчас (тумблер настроек). Выключенные
/// инструменты не попадают в <see cref="IBuddyToolCatalog.VisibleFor"/> —
/// не объявляются модели и не попадают в capability-промпт. Асинхронные
/// факторы (живость сервиса) по-прежнему проверяются через
/// <see cref="IBuddyTool.CheckAvailabilityAsync"/>.
/// </summary>
public interface IBuddySwitchableTool
{
    bool IsEnabledNow { get; }
}

/// <summary>Статический дескриптор инструмента в едином каталоге.</summary>
public sealed record BuddyToolDescriptor(
    /// <summary>Стабильный ID, e.g. "memory.search", "file.read". Не локализуется.</summary>
    string StableId,
    /// <summary>Имя, уходящее в function-calling API модели.</summary>
    string Name,
    string Description,
    BuddyToolGroup Group,
    BuddyToolRisk Risk,
    JsonObject ParametersJsonSchema,
    /// <summary>Может выполняться в фоне с отложенным результатом (Voice follow-up / job).</summary>
    bool SupportsAsyncFollowUp = false,
    /// <summary>Маркер необратимого действия: аннотация карточки (MandatoryConfirmation) и тег
    /// «requires-confirmation» в capability-промпте при AskEach. Не влияет на решение gate:
    /// approval — только по decision=Ask, AllowAll выполняет без карточки.</summary>
    bool RequiresConfirmation = false,
    /// <summary>Краткие ограничения инструмента для capability-промпта (лимиты,
    /// корни, пропуски). Не меняет gate — только текст подсказки модели.</summary>
    string? Limitations = null);

public interface IBuddyTool
{
    BuddyToolDescriptor Descriptor { get; }

    /// <summary>Capability check: жив ли сервис/файл/окно до policy/approval.</summary>
    Task<BuddyToolAvailability> CheckAvailabilityAsync(BuddyToolContext context, CancellationToken ct);

    /// <summary>Вызывается ТОЛЬКО из dispatcher'а после gate. Не вызывать напрямую.</summary>
    Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments,
        BuddyToolContext context,
        CancellationToken ct);
}

public enum BuddyToolResultKind
{
    Success,
    /// <summary>Запрещено политикой (Deny или эффективный Deny при делегации).</summary>
    PolicyDenied,
    /// <summary>AskEach: отказано, отменено, карточка закрыта или handler отсутствует.</summary>
    ApprovalDenied,
    /// <summary>Инструмент/сервис недоступен capability-wise.</summary>
    Unavailable,
    /// <summary>Группа не входит в scope вызова.</summary>
    OutOfScope,
    UnknownTool,
    InvalidArguments,
    Timeout,
    Cancelled,
    ExecutorError
}

public sealed record BuddyToolResult(
    BuddyToolResultKind Kind,
    JsonObject? Output = null,
    string? ErrorCode = null,
    string? UserMessage = null,
    /// <summary>Deferred-режим: ack сразу, результат позже через SubmitFollowUp.</summary>
    bool DeferredFollowUp = false,
    string? FollowUpHint = null,
    /// <summary>
    /// Изображения, приложенные инструментом к результату (file.view_image).
    /// В tool-loop превращаются в отдельное user-сообщение с картинкой.
    /// </summary>
    IReadOnlyList<ChatImagePayload>? Images = null,
    /// <summary>Стабильный id настройки, открывающей нужный контрол
    /// (см. SettingsCatalog): адаптеры добавляют в сообщение ошибки ссылку
    /// buddy://settings/&lt;id&gt;, по которой хост подсвечивает точное поле.</summary>
    string? SettingsTarget = null)
{

    public bool IsSuccess => Kind == BuddyToolResultKind.Success;

    public static BuddyToolResult Success(JsonObject output) =>
        new(BuddyToolResultKind.Success, output);

    public static BuddyToolResult Success(JsonObject output,
        IReadOnlyList<ChatImagePayload> images) =>
        new(BuddyToolResultKind.Success, output, Images: images);

    /// <summary>Отказ с привязкой к настройке: адаптер добавит в сообщение
    /// ссылку buddy://settings/&lt;settingsTarget&gt;.</summary>
    public static BuddyToolResult Denied(string code, string message,
        string? settingsTarget = null) =>
        new(BuddyToolResultKind.PolicyDenied, ErrorCode: code, UserMessage: message,
            SettingsTarget: settingsTarget);

    public static BuddyToolResult Error(string code, string message) =>
        new(BuddyToolResultKind.ExecutorError, ErrorCode: code, UserMessage: message);
}

/// <summary>Запрос подтверждения. Данные уже санитизированы — секретов/полных персональных args нет.</summary>
public sealed record BuddyApprovalRequest(
    string CallId,
    BuddyToolOrigin Origin,
    BuddyToolDescriptor Tool,
    /// <summary>Краткое безопасное описание аргументов для карточки.</summary>
    string ArgumentsSummary,
    /// <summary>Причина карточки: RequiresConfirmation инструмента (true = карточка
    /// «обязательного» действия) или чистый AskEach (false). Карточка вообще
    /// возникает только при decision=Ask — AllowAll сюда не доходит.</summary>
    bool MandatoryConfirmation);

public delegate Task<bool> BuddyApprovalHandler(
    BuddyApprovalRequest request,
    CancellationToken ct);

/// <summary>
/// Доказательство того, что ВНЕШНИЙ host-gate уже получил для ЭТОГО вызова
/// реальное подтверждение пользователя (карточка пройдена). Выставляется только
/// host-кодом при передаче gate-исхода вниз по цепочке (например, tool-loop →
/// builtin-адаптер каталога); из аргументов/текста модели не восстанавливается.
/// Не является обходом политики: scope и decision=Deny применяются как обычно,
/// доказательство лишь удовлетворяет повторный Ask-раунд и включает
/// ApprovalConfirmed для capability-щитов исполнителей.
/// </summary>
public sealed class BuddyOuterApproval
{
    private BuddyOuterApproval() { }

    /// <summary>Единственный экземпляр: «approval реально подтверждён наверху».</summary>
    public static readonly BuddyOuterApproval Granted = new();
}

/// <summary>
/// Общее состояние LLM-хода между вызовами инструментов (BB-083): ссылка на
/// один и тот же объект из последовательных BuddyToolContext'ов сохраняет
/// флаг «в этом ходе уже был недоверенный ввод» между диспатчами.
/// </summary>
public sealed class BuddyToolTurnState
{
    /// <summary>В ходе уже встречался вывод недоверенного источника
    /// (screen_vision/ocr, web, browser, tainted) — липкий, не сбрасывается.</summary>
    public bool HasUntrustedInput { get; set; }
}

/// <summary>Контекст одного вызова инструмента.</summary>
public sealed class BuddyToolContext
{
    public required string CallId { get; init; }
    public required BuddyToolOrigin Origin { get; init; }
    public required BuddyToolScope Scope { get; init; }

    public string? MeetingKey { get; init; }
    public long? MemoryMeetingId { get; init; }

    /// <summary>Handler approval-карточки; вызывается только при policy Ask
    /// (AllowAll — никогда). null ⇒ AskEach считается отказом.</summary>
    public BuddyApprovalHandler? ApprovalHandler { get; init; }

    /// <summary>Канал отложенного результата для deferred-инструментов (Voice follow-up, job).</summary>
    public Action<BuddyToolResult>? SubmitFollowUp { get; init; }
    public Action<bool>? SetBackgroundWorkActive { get; init; }

    /// <summary>Доказательство реального approval внешнего host-gate для этого
    /// вызова (см. <see cref="BuddyOuterApproval"/>). Только host-код ставит его
    /// при передаче исхода gate вниз по цепочке; модель не может его подделать —
    /// из аргументов вызова оно не восстанавливается. Ask-раунд, удовлетворённый
    /// доказательством, ставит ApprovalConfirmed так же, как внутренняя карточка;
    /// AllowAll доказательства не выдаёт — флаг остаётся false.</summary>
    public BuddyOuterApproval? OuterApproval { get; init; }

    /// <summary>Capability-щиты исполнителей: true только если для ЭТОГО вызова
    /// реально прошёл approval — dispatcher сбрасывает флаг на входе DispatchAsync
    /// и ставит после успешной карточки. AllowAll — всегда false: подтверждения не
    /// было. Инструменты, чьи опасные действия не сводятся к проверяемым аргументам
    /// (browser_act submit), обязаны честно отказать (safety-denied), а не молча
    /// выполнить.</summary>
    public bool ApprovalConfirmed { get; set; }

    // ---- BB-083: контекст активного Пространства (все поля с безопасными
    // дефолтами — существующие вызывающие не меняются) ----

    /// <summary>WorkspacePath активного пространства (null — не настроен).
    /// Добавляется к разрешённым корням file_patch/os_command и служит
    /// рабочим каталогом os_command по умолчанию.</summary>
    public string? SpaceWorkspacePath { get; init; }

    /// <summary>MemoryProject.ToolAllowlistJson активного пространства
    /// (preset/allowed_tools/denied_tools/allowed_commands/confirm_tools).</summary>
    public string? SpaceToolAllowlistJson { get; init; }

    /// <summary>Каталог бэкапов file_patch; null → %BUDDY_DATA_DIR%/file-backups.</summary>
    public string? BackupRootDir { get; init; }

    /// <summary>Ссылка на состояние LLM-хода (общая между вызовами инструментов
    /// одного хода). null — флаг живёт только внутри этого контекста.</summary>
    public BuddyToolTurnState? TurnState { get; init; }

    private bool _hasUntrustedInput;

    /// <summary>В ходе уже был недоверенный ввод (web/экран/browser/tainted).
    /// При TurnState — липкий флаг на весь ход; иначе — на этот контекст.
    /// Dispatcher ставит его после недоверенного результата; высокорисковые
    /// инструменты без явного space-Allow получают карточку подтверждения.</summary>
    public bool HasUntrustedInputInTurn
    {
        get => TurnState?.HasUntrustedInput ?? _hasUntrustedInput;
        set { if (TurnState != null) TurnState.HasUntrustedInput = value; else _hasUntrustedInput = value; }
    }
}

/// <summary>Снапшот эффективных политик. Host-код строит из AppConfig.</summary>
public interface IBuddyToolPolicyProvider
{
    /// <summary>Эффективное решение для (actor, group, tool). Пересчитывается на каждый вызов.</summary>
    BuddyPolicyDecision Resolve(BuddyToolOrigin origin, BuddyToolDescriptor tool);
}

/// <summary>Откуда взялось эффективное правило политики для вызова.</summary>
public enum BuddyPolicySource
{
    /// <summary>Базовый режим актора (VoicePolicy / MainLlmPolicy).</summary>
    ActorPolicy,
    /// <summary>Отдельная политика MemoryToolsPolicy (группа MemoryMeetings).</summary>
    MemoryToolsPolicy,
    /// <summary>Групповой override (BuddyTools.GroupOverrides).</summary>
    GroupOverride,
    /// <summary>Поинструментный override (BuddyTools.ToolOverrides) — высший приоритет.</summary>
    ToolOverride,
    /// <summary>Строчное значение режима повреждено/неизвестно → консервативный Deny.</summary>
    InvalidValue,
    /// <summary>Актор без собственной политики → консервативный Deny.</summary>
    UnknownActor,
    /// <summary>Конфиг недоступен/повреждён → консервативный Deny.</summary>
    SafeDefault,
}

/// <summary>
/// Эффективное правило + источник для отображения (settings UI) и
/// capability-промпта. Решение идентично <see cref="IBuddyToolPolicyProvider.Resolve"/>.
/// </summary>
public sealed record BuddyPolicyExplanation(
    BuddyPolicyDecision Decision,
    /// <summary>Эффективный режим после override'ов (Inherit не встречается — откатывается на базовый).</summary>
    BuddyPolicyMode EffectiveMode,
    BuddyPolicySource Source,
    /// <summary>Ключ источника: StableId инструмента или имя группы для override'ов; null для базовых.</summary>
    string? SourceKey = null);

/// <summary>
/// Опциональное расширение провайдера: объяснение эффективного решения
/// (режим + источник + ключ) без второго механизма резолва — та же матрица.
/// </summary>
public interface IBuddyToolPolicyExplainer
{
    BuddyPolicyExplanation Explain(BuddyToolOrigin origin, BuddyToolDescriptor tool);
}

/// <summary>
/// Опциональное расширение провайдера: стабильная строка-«версия» текущего
/// снимка политик (для ResumeToken job'ов — повторная проверка, не grant).
/// </summary>
public interface IBuddyToolPolicyVersioned
{
    string PolicyVersion { get; }
}

/// <summary>Единый каталог инструментов. Один на процесс.</summary>
public interface IBuddyToolCatalog
{
    IReadOnlyList<IBuddyTool> All { get; }
    void Register(IBuddyTool tool);
    bool TryGet(string nameOrStableId, out IBuddyTool? tool);

    /// <summary>Инструменты, достижимые актором в данном scope (для capability prompt-блока).</summary>
    IReadOnlyList<IBuddyTool> VisibleFor(BuddyToolActor actor, BuddyToolScope scope);
}

/// <summary>Единая точка входа: gate → approval → execute. Нет других путей к IBuddyTool.ExecuteAsync.</summary>
public interface IBuddyToolDispatcher
{
    Task<BuddyToolResult> DispatchAsync(
        string toolNameOrId,
        JsonElement arguments,
        BuddyToolContext context,
        TimeSpan? timeout = null,
        CancellationToken ct = default);
}
