using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Core.Images;
using BrainstormBuddy.Routines;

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
    string? CallId = null)
{
    // Set by the local chat entry point, not inferred from text, actor alone or tool arguments.
    public bool IsInteractiveMainChat { get; init; }
    public bool IsDirectOwnerText { get; init; }
}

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

/// <summary>Tools that project state into a specific assistant's UI.</summary>
public interface IBuddyActorTool { BuddyToolActor Actor { get; } }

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
    /// «requires-confirmation» в capability-промпте. Сам по себе не требует карточку.</summary>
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

    // Only executors may mark a local diagnostic that contains no external data.
    internal bool IsHostDiagnostic { get; init; }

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

/// <summary>Почему показана карточка подтверждения. Честная причина для UI:
/// обычный Ask политики, явное правило Confirm активного пространства или
/// щит после недоверенного ввода. Deny политики карточку не вызывает.</summary>
public enum BuddyApprovalReason
{
    /// <summary>Режим AskEach (base/override): подтверждение на каждый вызов.</summary>
    PolicyAsk,
    /// <summary>Активное пространство пометило вызов confirm_tools/preset → карточка.</summary>
    SpaceConfirm,
    /// <summary>В ходе был недоверенный ввод (экран/web/browser): высокорисковый
    /// вызов без явного space-Allow требует подтверждения владельца.</summary>
    UntrustedInputShield,
}

/// <summary>Стабильные id настроек из SettingsCatalog для ссылок отказов
/// и подсказок карточки. Константы живут здесь — адаптеры Core не зависят
/// от WPF-проекта; id проверены каталогом (brainstorm-buddy release 2.63).</summary>
public static class BuddyPermissionSettingsTarget
{
    /// <summary>Редактор поинструментных override'ов (Permissions tab) — точка
    /// отзыва грантов «всегда разрешать».</summary>
    public const string ToolOverrides = "voice.tooloverrides";
    /// <summary>Редактор групповых override'ов.</summary>
    public const string GroupOverrides = "voice.groupoverrides";
    /// <summary>Базовая политика Voice-актера.</summary>
    public const string ActorPolicy = "voice.toolspolicy";
    /// <summary>Базовая политика MainLlm (и делегированных/фоновых вызовов).</summary>
    public const string MainPolicy = "voice.mainpolicy";
    public const string MainChatConsent = "permissions.mainchatall";
    /// <summary>Политика инструментов памяти/встреч.</summary>
    public const string MemoryPolicy = "voice.memorypolicy";
    /// <summary>Матрица эффективных политик — нейтральная точка для отказов
    /// без отдельного редактора (повреждённая запись, safe-default).</summary>
    public const string EffectivePolicies = "voice.effectivepolicies";
    /// <summary>Тумблер OS-команд.</summary>
    public const string OsCommands = "voice.oscommands";
    /// <summary>Глобальный allowlist команд os_command.</summary>
    public const string OsCommandAllowlist = "voice.oscommandallowlist";

    private const string SpacePrefix = "space.toolpolicy.";
    public static string? ForSpace(long? projectId) => projectId is > 0
        ? SpacePrefix + projectId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

    public static bool TryGetSpace(string? target, out long projectId)
    {
        projectId = 0;
        return target != null && target.StartsWith(SpacePrefix, StringComparison.Ordinal)
            && long.TryParse(target.AsSpan(SpacePrefix.Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out projectId) && projectId > 0;
    }
}

/// <summary>Запрос подтверждения. Данные уже санитизированы — секретов/полных персональных args нет.</summary>
public sealed record BuddyApprovalRequest(
    string CallId,
    BuddyToolOrigin Origin,
    BuddyToolDescriptor Tool,
    /// <summary>Краткое безопасное описание аргументов для карточки.</summary>
    string ArgumentsSummary,
    /// <summary>Аннотация риска из RequiresConfirmation, а не причина запроса карточки.</summary>
    bool MandatoryConfirmation,
    /// <summary>Честная причина карточки (см. <see cref="BuddyApprovalReason"/>).</summary>
    BuddyApprovalReason Reason = BuddyApprovalReason.PolicyAsk,
    /// <summary>Карточка МОЖЕТ предложить «всегда разрешать» этот инструмент
    /// для этого актора: только обычный Ask безопасного инструмента без
    /// недоверенного ввода. Ставит dispatcher/gate через
    /// <see cref="BuddyApprovalRememberable"/> — из аргументов модели не
    /// восстанавливается. Host обязан перепроверить флаг перед записью гранта.</summary>
    bool AllowRemember = false,
    /// <summary>В ходе уже был недоверенный ввод — контекст для текста карточки.</summary>
    bool TurnHadUntrustedInput = false);

public delegate Task<bool> BuddyApprovalHandler(
    BuddyApprovalRequest request,
    CancellationToken ct);

/// <summary>Операция file.* над путём для карточки согласия (не из kwargs — StableId инструмента).</summary>
public enum BuddyFileConsentOperation
{
    /// <summary>Чтение содержимого (file.read, doc.read, file.view_image, file.find/grep scope).</summary>
    Read,
    /// <summary>Создание/перезапись/переименование (file.write, file.rename, file_patch, save_path).</summary>
    Write,
    /// <summary>Удаление в корзину (file.delete).</summary>
    Delete,
    /// <summary>Обработка файла внешним конвейером (file.transcribe).</summary>
    Execute,
    /// <summary>Открытие пути в файловом менеджере ОС (explorer.open;
    /// working_dir app.launch).</summary>
    Open,
    /// <summary>Отправка файла во внешний канал (telegram_send_* file_path).</summary>
    Send,
}

/// <summary>Ответ владельца на карточку согласия за пределами file roots.</summary>
public enum BuddyFileConsentChoice
{
    /// <summary>Отказ. Не запоминается.</summary>
    Deny = 0,
    /// <summary>Разрешить разово этот путь для этого вызова. Не запоминается.</summary>
    AllowOnce,
    /// <summary>Разрешить всегда для <see cref="BuddyFileConsentRequest.SuggestedRoot"/>:
    /// host сохраняет корень в BuddyTools.FileRoots (устойчиво к перезапуску, удаляемо
    /// в настройках). Инструмент перепроверяет путь после сохранения.</summary>
    AlwaysForFolder,
}

/// <summary>
/// Запрос согласия на доступ file.* к пути вне разрешённых корней (BB-2.62).
/// Path — проверенный абсолютный путь без перенаправлений. Системные, секретные
/// и профильные пути не передаются обработчику согласия.
/// </summary>
public sealed record BuddyFileConsentRequest(
    /// <summary>Нормализованный абсолютный путь, который показывают на карточке.</summary>
    string Path,
    /// <summary>StableId вызвавшего инструмента ("file.write" и т.п.).</summary>
    string ToolId,
    /// <summary>Что инструмент собирается сделать с путём.</summary>
    BuddyFileConsentOperation Operation,
    /// <summary>Минимальный осмысленный корень для «Всегда для этой папки»
    /// (папка файла; никогда корень тома и не весь профиль пользователя).
    /// null — постоянное правило невозможно, кнопку «Всегда» скрывать.</summary>
    string? SuggestedRoot)
{
    // Не данные от модели: исполнитель привязывает карточку к исходному операнду
    // и знает тип ещё не созданного назначения при переносе каталога.
    internal string? RequestedPath { get; init; }
    internal bool IsDirectoryOperand { get; init; }
}

/// <summary>
/// Ленивый host-контракт согласия: вызывается file.*-инструментом только когда
/// путь вышел за FileRoots/WorkspacePath. null в контексте ⇒ отказ без карточки.
/// «Разрешить разово»/«Нет» ничего не сохраняют; «Всегда для этой папки» требует
/// от host'а немедленного сохранения SuggestedRoot в BuddyTools.FileRoots —
/// инструмент после ожидания перепроверяет путь и отказывает, если корня нет.
/// </summary>
public delegate Task<BuddyFileConsentChoice> BuddyFileConsentHandler(
    BuddyFileConsentRequest request, CancellationToken ct);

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

    // Actual owner utterance only, never screen text, model output or an attachment.
    public string? OwnerUtterance { get; init; }
    // Host-set only: OwnerUtterance came from a finalized microphone user turn
    // in this voice session (loopback/system audio sets HasUntrustedInput instead).
    internal bool OwnerFromMicrophone { get; init; }
    private int _voiceClarificationAccepted;
    internal bool TryClaimVoiceClarification() => Interlocked.CompareExchange(ref _voiceClarificationAccepted, 1, 0) == 0;
    // Host provenance for public search terms only; does not grant permission to spend or schedule.
    public bool OwnerFromPrivateTelegram { get; init; }
    // Host-only paid-search authority. One instance follows the entire root task.
    public long? RoutineId { get; init; }
    public string? PaidSearchRootTaskId { get; init; } = Guid.NewGuid().ToString("N");
    public WebSearch.BuddySearchChoice SearchChoice { get; init; } = new();
    // Bound by the host to a preceding direct user turn, never supplied by the model.
    public string? SearchFollowUpTopic { get; init; }
    public Action<string>? ReportWebStage { get; init; }
    public Action<string>? ReportWebReceipt { get; init; }
    public string? RoutinePaidSearchIntent { get; init; }
    public RoutinePaidSearchApproval? RoutinePaidSearchApproval { get; init; }
    public Func<CancellationToken, Task<RoutinePaidSearchSettings>>? ReadRoutinePaidSearchSettings { get; init; }
    private readonly List<Host.BrowserCaptureReceipt> _captures = new();
    private int _captureBytes;
    internal Host.BrowserCaptureReceipt? LatestBrowserCapture
    {
        get { lock (_captures) return _captures.LastOrDefault(); }
        set
        {
            lock (_captures)
            {
                if (value == null) { _captures.Clear(); _captureBytes = 0; return; }
                _captures.Add(value); _captureBytes += value.Png.Length;
                while (_captures.Count > 1 && (_captureBytes > 32_000_000 || _captures.Count > 32))
                { _captureBytes -= _captures[0].Png.Length; _captures.RemoveAt(0); }
            }
        }
    }

    internal Host.BrowserCaptureReceipt? ResolveCapture(System.Text.Json.JsonElement args)
    {
        if (args.ValueKind != System.Text.Json.JsonValueKind.Object || args.TryGetProperty("capture_screen", out _)) return null;
        lock (_captures)
        {
            if (args.TryGetProperty("capture_id", out var id))
                return id.ValueKind == System.Text.Json.JsonValueKind.String ? _captures.FindLast(c => c.Id == id.GetString()) : null;
            if (args.TryGetProperty("file_path", out var path))
                return path.ValueKind == System.Text.Json.JsonValueKind.String ? _captures.FindLast(c => string.Equals(c.Path, path.GetString(), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) : null;
            return args.TryGetProperty("browser_capture", out var latest) && latest.ValueKind == System.Text.Json.JsonValueKind.True ? _captures.LastOrDefault() : null;
        }
    }

    // Host-recorded ids of tabs reported by browser_tabs in this turn: a `tab`
    // argument may address only one of them — never an arbitrary window.
    private readonly HashSet<string> _browserTabs = new(StringComparer.Ordinal);
    internal void NoteBrowserTabs(System.Text.Json.Nodes.JsonArray? tabs)
    {
        if (tabs == null) return;
        lock (_browserTabs)
        {
            _browserTabs.Clear();
            foreach (var t in tabs)
                if (t is System.Text.Json.Nodes.JsonObject o &&
                    o["id"] is System.Text.Json.Nodes.JsonValue v &&
                    v.TryGetValue<string>(out var id) && id.Length > 0)
                    _browserTabs.Add(id);
        }
    }
    internal void ForgetBrowserTab(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        lock (_browserTabs) _browserTabs.Remove(id);
    }
    /// <summary>null/пусто/"current" — цель по умолчанию (текущая вкладка релея),
    /// не чужая. Явный id — только из записанных в этом ходе browser_tabs.</summary>
    internal bool IsKnownBrowserTab(string? tab)
    {
        if (string.IsNullOrWhiteSpace(tab) || string.Equals(tab, "current", StringComparison.OrdinalIgnoreCase))
            return true;
        lock (_browserTabs) return _browserTabs.Contains(tab);
    }
    // A goal spans multiple chat requests. Retain delivery receipts, not prior approvals.
    internal HashSet<string>? GoalDeliveryKeys { get; set; }
    public bool RequireGoalTelegramDelivery { get; init; }
    public bool GoalTelegramDelivered { get; internal set; }
}

/// <summary>Контекст одного вызова инструмента.</summary>
public sealed class BuddyToolContext
{
    public required string CallId { get; init; }
    public required BuddyToolOrigin Origin { get; init; }
    public required BuddyToolScope Scope { get; init; }

    public string? MeetingKey { get; init; }
    public long? MemoryMeetingId { get; init; }
    public Func<bool>? IsCurrentChat { get; init; }

    /// <summary>Карточка для Ask, явного Confirm или защиты после недоверенного ввода.
    /// Если карточка нужна, но обработчика нет, вызов отклоняется.</summary>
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
    /// и ставит после реального согласия. AllowAll или выбор инструмента рутины сам по себе
    /// согласия не даёт. Исполнитель сохраняет собственные защитные проверки.</summary>
    public bool ApprovalConfirmed { get; set; }

    // Only the inner gate pins the approved private destination. Never supplied by the model.
    internal long? PrivateTelegramRecipient { get; set; }
    internal bool RequireSearchField { get; set; }
    internal bool PlannedBeforeExternalRead { get; init; }

    /// <summary>BB-2.62: ленивый host-контракт согласия на доступ file.* к пути
    /// вне FileRoots/WorkspacePath. Устанавливает только host-код — из аргументов
    /// или текста модели не восстанавливается. null ⇒ выход за корни = отказ без
    /// карточки. Не является обходом политики: scope/Deny/untrusted-щиты
    /// применяются dispatcher'ом раньше; AllowAll не отменяет согласие —
    /// шире сконфигурированных корней без решения владельца не даёт.</summary>
    public BuddyFileConsentHandler? FileConsentHandler { get; init; }

    // ---- BB-083: контекст активного Пространства (все поля с безопасными
    // дефолтами — существующие вызывающие не меняются) ----

    /// <summary>WorkspacePath активного пространства (null — не настроен).
    /// Добавляется к разрешённым корням file_patch/os_command и служит
    /// рабочим каталогом os_command по умолчанию.</summary>
    public string? SpaceWorkspacePath { get; init; }

    /// <summary>MemoryProject.ToolAllowlistJson активного пространства
    /// (preset/allowed_tools/denied_tools/allowed_commands/confirm_tools).</summary>
    public string? SpaceToolAllowlistJson { get; init; }
    public long? PolicySpaceId { get; init; }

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
        set
        {
            if (TurnState != null) TurnState.HasUntrustedInput |= value;
            else _hasUntrustedInput = value;
        }
    }
}

/// <summary>Снапшот эффективных политик. Host-код строит из AppConfig.</summary>
public interface IBuddyToolPolicyProvider
{
    /// <summary>Эффективное решение для (actor, group, tool). Пересчитывается на каждый вызов.</summary>
    BuddyPolicyDecision Resolve(BuddyToolOrigin origin, BuddyToolDescriptor tool);
    bool AllowExternalDataShortcuts => false;
    bool AllowAllMainChatTools => false;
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
    MainChatConsent,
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
