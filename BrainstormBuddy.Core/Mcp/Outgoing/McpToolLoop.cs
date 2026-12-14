using System.Text.Json;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Core.Ai;
using BrainstormBuddy.Config;

namespace BrainstormBuddy.Core.Mcp.Outgoing;

/// <summary>Причина остановки tool-цикла.</summary>
public enum McpLoopStopReason
{
    /// <summary>Модель вернула финальный текст без вызовов.</summary>
    FinalText,
    /// <summary>Достигнут явный лимит шагов (задан вызовом; по умолчанию безлимит).</summary>
    MaxSteps,
    /// <summary>Повторные чтения без новых данных — прогресса нет.</summary>
    NoProgress,
    /// <summary>Превышен денежный бюджет (USD). Legacy-имя; см. BudgetExhausted.</summary>
    BudgetExceeded,
    /// <summary>LLM на паузе (IsLlmPausedFunc) — вызов не уходил.</summary>
    LlmPaused,
    /// <summary>Запрошена явная пауза job'а (PauseToken).</summary>
    Paused,
    /// <summary>Ошибка LLM/транспорта.</summary>
    Error,
    /// <summary>Отмена вызывающим.</summary>
    Cancelled,
    /// <summary>Исчерпан токеновый бюджет режима (prompt+completion, §6.5). Результат сохранён.</summary>
    BudgetExhausted,
    /// <summary>Исчерпан лимит активного времени режима. Результат сохранён.</summary>
    TimeExhausted,
    /// <summary>LLM на паузе ИЛИ исходящий MCP выключен в конфиге (Mcp.Enabled=false)
    /// — платные шаги запрещены, прогресс не теряется (§6.5). Вид отказа — по
    /// <see cref="McpToolLoopResult.Error"/> (LLM_PAUSED vs MCP_DISABLED).</summary>
    LlmMcpDisabled,
    /// <summary>Ни один сервер не доступен для запроса: ни включённых внешних,
    /// ни встроенных, ни каталога. Tool-loop не запускался — ответ типизирован
    /// оркестратором (McpError.NoServer).</summary>
    NoServer,
    /// <summary>Серверы в списке есть, но все недоступны (tools/list упал у всех:
    /// сеть/таймаут/протокол/авторизация). McpError.ServersUnreachable.</summary>
    ServersUnreachable,
    /// <summary>Серверы ответили, но не предложили ни одного инструмента
    /// (искомый инструмент отсутствует). McpError.NoTools.</summary>
    NoTools,
}

/// <summary>Сводка одного выполненного вызова инструмента для карточки ответа.</summary>
public sealed record McpToolCallSummary(
    string AdapterName, string ServerName, string ToolName,
    bool Success, bool Denied, long DurationMs)
{
    /// <summary>Изменяющее действие после обрыва/повтора с неизвестным исходом —
    /// НЕ выполнено повторно (защита от дубля), результат отмечен неопределённым.</summary>
    public bool Uncertain { get; init; }
    /// <summary>Машиночитаемый исход вызова: APPROVAL_DENIED / POLICY_DENIED /
    /// OUT_OF_SCOPE / UNAVAILABLE / TOOL_MISSING / BAD_ARGS / TRANSPORT / TOOL_ERROR.
    /// null у успешного вызова. Даёт различие «нет разрешения» vs «инструмент
    /// не найден» vs «ошибка транспорта» без разбора текста.</summary>
    public string? Code { get; init; }
    public string? SettingsTarget { get; init; }
    /// <summary>Длина ответа инструмента в символах; -1 — вызов не выполнялся.
    /// Пустой успешный ответ → 0 (см. <see cref="EmptyResult"/>).</summary>
    public int ResultChars { get; init; } = -1;
    /// <summary>Успешный вызов вернул пустой/пробельный результат — отличается
    /// от ошибки: сервер отработал, данных просто нет.</summary>
    public bool EmptyResult => Success && ResultChars == 0;
}

/// <summary>Вид типизированного прогресс-события tool-loop (BB-081).</summary>
public enum McpProgressKind
{
    /// <summary>Информационный этап («Запрос к LLM», «Подтверждение…»).</summary>
    Stage,
    /// <summary>Реальный вызов инструмента НАЧАЛСЯ (после gate/approval; ровно один
    /// раз на invocation). Только здесь появляется «Ищу в …».</summary>
    ToolInvokeBegin,
    /// <summary>Вызов инструмента завершился (успех или ошибка вызова).</summary>
    ToolInvokeEnd,
    /// <summary>Потоковый прогресс самого инструмента (MCP progress-уведомления).</summary>
    ToolProgress,
    /// <summary>Терминальное состояние цикла: финал/ошибка/отмена/бюджет —
    /// UI может снять индикатор «Ищу…» и показать итог.</summary>
    Terminal,
}

/// <summary>Типизированное прогресс-событие tool-loop. Legacy Progress
/// (string,int,int) сохраняется; этот канал добавляет различие «вызов начался»
/// vs «этап», идентификатор invocation'а и явный терминал.</summary>
public sealed record McpToolProgressEvent(
    McpProgressKind Kind,
    string? Stage,
    int? Done,
    int? Total,
    string? InvocationId = null,
    McpLoopStopReason? Reason = null,
    string? ErrorCode = null,
    /// <summary>Скорость генерации шага LLM (completion-токены/с), null — не
    /// сообщалось (например, шаг без ответа). Этап Stage со Stage=null —
    /// несёт только скорость, текстовый статус UI не меняет.</summary>
    double? TokensPerSecond = null);

/// <summary>Шов к LLM для tool-цикла (OpenAiClient.AskWithToolsAsync / фейк в тестах).</summary>
public interface IMcpToolLlm
{
    Task<ToolAskResult> AskAsync(
        IReadOnlyList<ToolLoopMessage> messages,
        IReadOnlyList<ToolSpecDto> tools,
        int maxTokens, CancellationToken ct, IAnswerPreview? preview = null);
}

/// <summary>Параметры одной итерации цикла.</summary>
public sealed class McpToolLoopRequest
{
    /// <summary>Полная история сообщений (system/user/…). Loop дописывает assistant/tool.</summary>
    public required List<ToolLoopMessage> Messages { get; init; }
    public required IReadOnlyList<McpToolSpec> Tools { get; init; }
    public IAnswerPreview? Preview { get; init; }
    /// <summary>Серверы по ServerId (для trust/approval/cost-mode).</summary>
    public required IReadOnlyDictionary<string, McpOutgoingServer> Servers { get; init; }
    /// <summary>Явный лимит шагов (ТЗ §6.5): null = безлимит, режим определяет бюджеты.</summary>
    public int? MaxSteps { get; init; }
    /// <summary>Режим задачи («normal»/«research») — дефолтные бюджеты McpTaskBudget.ForMode,
    /// если не задан <see cref="BaseBudget"/>.</summary>
    public string? Mode { get; init; }
    /// <summary>Пользовательский предел бюджета; мержится с базовым (<see cref="BaseBudget"/>
    /// или дефолтом режима <see cref="Mode"/>) — меньший из заданных выигрывает.</summary>
    public McpTaskBudget? Budget { get; init; }
    /// <summary>Базовый бюджет вместо дефолта режима (например, McpTaskBudget.Chat
    /// для синхронного чата — длинные цепочки 25+ вызовов). Пользовательский
    /// <see cref="Budget"/> по-прежнему зажимает сверху (меньший выигрывает).</summary>
    public McpTaskBudget? BaseBudget { get; init; }
    /// <summary>Оценка токенов сообщения без usage (chars→tokens). null → ContextBudgetResolver (~4.0).</summary>
    public Func<ToolLoopMessage, int>? EstimateTokensFunc { get; init; }
    /// <summary>Штатный максимум ОДНОГО ответа (§6.5: 25 000 с поправкой на окно
    /// модели через ContextWindowFunc; запрос может задать меньше).</summary>
    public int MaxTokens { get; init; } = 25_000;
    /// <summary>Потолок расходов в USD (0 = без лимита). Оценка — через CostPerTokenUsd.</summary>
    public double MaxCostUsd { get; init; }
    /// <summary>Оценка стоимости: (promptTokens, completionTokens) → USD. null = только MaxSteps.</summary>
    public Func<int, int, double>? CostPerTokenUsd { get; init; }
    /// <summary>Подтверждение опасного действия: (сервер, инструмент, argsJson, риск) → разрешить?</summary>
    public Func<McpOutgoingServer, McpToolSpec, string, McpActionRisk, Task<bool>>? ApprovalFunc { get; init; }
    /// <summary>Пауза LLM приложения (overlay печатает/микрофон) — запрос вообще не уходит.</summary>
    public Func<bool>? IsLlmPausedFunc { get; init; }
    /// <summary>Исходящий MCP выключен (Mcp.Enabled=false) — платные шаги запрещены.</summary>
    public Func<bool>? IsMcpDisabledFunc { get; init; }
    /// <summary>BB-079 единый gate: контекст вызова (origin/scope/approval-handler).
    /// Обязателен, когда задан PolicyProvider.</summary>
    public BrainstormBuddy.Tools.BuddyToolContext? GateContext { get; init; }
    /// <summary>BB-079 единый gate: провайдер политик. null → gate не сконфигурирован,
    /// действует legacy-путь с ApprovalFunc.</summary>
    public BrainstormBuddy.Tools.IBuddyToolPolicyProvider? PolicyProvider { get; init; }
    /// <summary>Входное окно модели в токенах (ContextBudgetResolver.InputBudget); null →
    /// без поправки. MaxTokens зажимается в (window − оценка контекста − 2048), min 1024.</summary>
    public Func<int>? ContextWindowFunc { get; init; }
    /// <summary>Прогресс для UI: (stage, done, total). Серверные progress-уведомления проксируются.</summary>
    public Action<string?, int?, int?>? Progress { get; init; }
    /// <summary>Типизированные прогресс-события (BB-081): ToolInvokeBegin — ровно
    /// один раз после старта вызова; Terminal — при каждом завершении цикла
    /// (успех/ошибка/отмена/бюджет) с Reason и ErrorCode. Не заменяет
    /// <see cref="Progress"/>: оба канала активны, legacy UI работает без правок.</summary>
    public Action<McpToolProgressEvent>? ProgressEvents { get; init; }
    /// <summary>Дамп состояния для ResumeToken (вызывается после каждого выполненного вызова).</summary>
    public Func<McpLoopSnapshot, Task>? SnapshotFunc { get; init; }
    /// <summary>Снимок восстановления: уже выполненные вызовы/стоимость/сообщения из ResumeToken.</summary>
    public McpLoopSnapshot? Resume { get; init; }
    /// <summary>Job-ид для журнала (null для синхронного чата).</summary>
    public string? JobId { get; init; }
    /// <summary>Пауза: в чате — ждать снятия; в job — новая пауза = отмена следующих шагов.</summary>
    public PauseToken Pause { get; init; } = PauseToken.None;
    /// <summary>true → при паузе ждать Resume() (чат); false → прерывать цикл (job).</summary>
    public bool WaitWhilePaused { get; init; }
    /// <summary>Инструменты, доступные, но НЕ объявленные модели при старте
    /// (компактный начальный набор схем). Вызываются двумя путями: явный импорт
    /// через <see cref="ImportToolName"/> либо прямой вызов по имени — тогда
    /// спека авто-импортируется и вызов выполняется тем же gate'ом. Схема
    /// импортированной функции доезжает провайдеру со следующего раунда в
    /// параметре tools; права/approval/taint не отличаются от объявленных.</summary>
    public IReadOnlyList<McpToolSpec>? DeferredTools { get; init; }
    /// <summary>Очередь подмешиваемых реплик активного треда (steering): цикл
    /// сливает её ОДНИМ user-сообщением перед каждым следующим запросом к модели
    /// и на границе последнего ответа. null → фича выключена. Владелец очереди —
    /// вызывающий: регистрация маршрута и закрытие на его стороне; недоставленный
    /// остаток умирает вместе с запросом (отмена/смена треда — без перетекания).</summary>
    public TurnSteeringQueue? Steering { get; init; }
    /// <summary>Живой учёт токенов по шагам (BB-2.77): вызывается сразу после
    /// каждого ответа LLM — (promptTokens, completionTokens, usageReported) этого
    /// шага (usage из провайдера либо оценка, как в счётчике цикла). Шаги с
    /// ошибкой без usage дают нули.</summary>
    public Action<int, int, bool>? OnStepUsage { get; init; }
    // Goal milestones share their queue; an ordinary tool turn owns it until terminal.
    public bool SealSteeringAtTerminal { get; init; }
    public GoalTableRequirement? GoalTable { get; init; }
    /// <summary>Имя синтетического инструмента импорта (объявляется модели,
    /// когда <see cref="DeferredTools"/> непуст; перехватывается циклом, в
    /// gate/транспорт не уходит).</summary>
    public const string ImportToolName = "buddy_import_tools";
}

/// <summary>Состояние для ResumeToken: сообщения + выполненные вызовы + накопленная стоимость.</summary>
public sealed class McpLoopSnapshot
{
    public List<ToolLoopMessage> Messages { get; set; } = new();
    public List<ExecutedKey> Executed { get; set; } = new();
    public int Step { get; set; }
    public double CostUsd { get; set; }
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    /// <summary>Накопленное активное время цикла, мс (ожидание паузы не считается).</summary>
    public long ActiveMs { get; set; }
    /// <summary>Хотя бы один запрос посчитан оценкой (usage не пришёл).</summary>
    public bool Estimated { get; set; }

    /// <summary>Ключ выполненного вызова: Risk=-1 → legacy-снимок (считаем изменяющим);
    /// ResultHash — хэш ответа чтения (детект «без новых данных»).</summary>
    public sealed record ExecutedKey(string AdapterName, string ArgsJson,
        int Risk = -1, string? ResultHash = null, string? CaptureDigest = null);
}

/// <summary>Результат прогона цикла.</summary>
public sealed class McpToolLoopResult
{
    public string? FinalText { get; set; }
    public McpLoopStopReason StopReason { get; set; }
    public McpError? Error { get; set; }
    public List<McpToolCallSummary> ToolCalls { get; } = new();
    /// <summary>Финальная история (исходные + assistant/tool сообщения цикла).</summary>
    public List<ToolLoopMessage> Messages { get; } = new();
    public double CostUsd { get; set; }
    public int Steps { get; set; }
    /// <summary>Накопленные токены запроса (usage или оценка).</summary>
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    /// <summary>Хотя бы один запрос без usage — расход оценочный.</summary>
    public bool Estimated { get; set; }
    /// <summary>Активное время цикла (ожидание паузы не считается).</summary>
    public TimeSpan ElapsedActive { get; set; }
    /// <summary>Пояснение бюджета при останове BudgetExhausted/TimeExhausted.</summary>
    /// <summary>Разборчивый разбор причины пустого финального ответа
    /// (блок 1.6): overflow/length/reasoning/отказ/таймаут — не «молчание».</summary>
    public LlmEmptyReplyInfo? EmptyReply { get; set; }
    public string? BudgetReason { get; set; }
    /// <summary>true → job можно продолжить тем же checkpoint'ом (новый бюджет).</summary>
    public bool CanContinue { get; set; }
    /// <summary>Реплики, принятые очередью steering, но не доехавшие до запроса
    /// к модели (конец цикла/отмена/смена треда). Вызывающий направляет их
    /// обычным путём — принятое уточнение не теряется молча.</summary>
    public IReadOnlyList<string> PendingSteering { get; set; } = Array.Empty<string>();
    internal Queue<string>? AppliedSteering { get; set; }


    /// <summary>Выполненные вызовы (adapter+args) — точные ключи no-progress для ResumeToken.</summary>
    internal List<McpLoopSnapshot.ExecutedKey> ExecutedKeys { get; set; } = new();

    /// <summary>Снимок для ResumeToken job'а.</summary>
    public McpLoopSnapshot ToSnapshot()
        => new()
        {
            Messages = new List<ToolLoopMessage>(Messages),
            Executed = new List<McpLoopSnapshot.ExecutedKey>(ExecutedKeys),
            Step = Steps,
            CostUsd = CostUsd,
            PromptTokens = PromptTokens,
            CompletionTokens = CompletionTokens,
            ActiveMs = (long)ElapsedActive.TotalMilliseconds,
            Estimated = Estimated,
        };
}

/// <summary>
/// Ограниченный цикл «LLM ↔ MCP-инструменты»: вызов → подтверждение (gate) →
/// tools/call → role:tool ответ → повтор. Стоп: финальный текст, MaxSteps,
/// бюджет, повтор tool+args (нет прогресса), пауза, отмена.
/// </summary>
public sealed class McpToolLoop
{
    // Бюджет одного tool-result в контексте (блок 1.6): read-инструментам чуть
    // больше, остальным — 12k. Полный вывод уходит в McpToolResultStore и
    // дочитывается scoped-инструментом ReadToolResultToolName — без абсолютных
    // путей приватных tmp-файлов в ответе модели (они вели к file_read/os.command
    // по приватному пути).
    private const int MaxToolResultChars = 12_000;
    private const int MaxReadToolResultChars = 16_000;

    /// <summary>Имя встроенного scoped-инструмента дочтения сохранённых
    /// результатов. Синтетический (как <see cref="McpToolLoopRequest.ImportToolName"/>):
    /// объявляется всегда, перехватывается циклом, в gate/транспорт не уходит,
    /// читает только tool-result store этого процесса.</summary>
    internal const string ReadToolResultToolName = "buddy_read_tool_result";

    /// <summary>Страница дочтения по умолчанию и верхняя граница (UTF-8 байт):
    /// ответ вливается в tool-result, который сам бюджетится контекстом.</summary>
    private const int ReadResultDefaultLimitBytes = 8_000;
    private const int ReadResultMaxLimitBytes = 32_000;

    /// <summary>Сколько символов результата попадает в превью записи журнала.</summary>
    private const int MaxResultPreviewChars = 1000;

    private readonly IMcpToolLlm _llm;
    private readonly IMcpToolTransport _transport;
    private readonly McpJournal? _journal;
    private readonly McpToolResultStore _toolResults;



    /// <param name="toolResultsDir">Каталог полных результатов инструментов
    /// (%AppData%\BrainstormBuddy\mcp\tool-results по умолчанию).</param>
    public McpToolLoop(IMcpToolLlm llm, IMcpToolTransport transport, McpJournal? journal = null,
        string? toolResultsDir = null)
    {
        _llm = llm;
        _transport = transport;
        _journal = journal;
        _toolResults = new McpToolResultStore(toolResultsDir
            ?? McpToolResultStore.DefaultDir(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "BrainstormBuddy")));
    }


    public async Task<McpToolLoopResult> RunAsync(McpToolLoopRequest request, CancellationToken ct)
    {
        // Контракт BB-079: сконфигурированный gate требует контекста вызова.
        // null GateContext при заданном провайдере — баг wiring'а, не «разрешить всё».
        if (request.PolicyProvider != null && request.GateContext == null)
            throw new ArgumentException(
                "McpToolLoopRequest.GateContext is required when PolicyProvider is set.",
                nameof(request));

        using var browserSequence = BrainstormBuddy.Tools.BrowserTurnQueue.Shared.BeginSequence();
        var result = new McpToolLoopResult();
        var messages = request.Messages;
        // Изменяющие вызовы (risk>=Additive и legacy -1): повтор с неизвестным исходом
        // не выполняем дважды → Uncertain.
        var executedRisk = new Dictionary<string, int>(StringComparer.Ordinal);
        var executedKeys = new List<McpLoopSnapshot.ExecutedKey>();
        // Loop-guard чтений: последний read-ключ, серия одинаковых ответов, хэши.
        var readHashByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        string? lastReadKey = null;
        string? lastReadHash = null;
        var readStreak = 0;
        var readNudged = false;
        var mutRepeat = 0;
        // BB-083: один повторный запрос при пустом/разметочном «финале»
        // (модель отдала только pseudo-tool-разметку или вообще ничего).
        var emptyRetried = false;
        // Блок 1.6: reasoning-only/length → повтор с поднятым max_tokens, иначе
        // модель снова потратит весь лимит на мысли и вернёт пустой content.
        var boostMaxTokOnRetry = false;
        var repairedGoalTable = false;
        var repairedGoalDelivery = false;
        // Empty-result guard (BB-081-fix): один инструмент подряд даёт пустой
        // результат при РАЗНЫХ аргументах (перебор масок file_find, поиск статей
        // без хитов) — дедуп по ключу (tool+args) такую серию не ловит. 3 пустых
        // подряд → подсказка модели «сообщи и завершай»; ≥5 → NoProgress.
        // Диагностика последнего пустого ответа LLM (блок 1.6): выставляется на
        // ветках ошибки/финала, Finish() прокидывает в result.EmptyReply.
        LlmEmptyReplyInfo? emptyReply = null;
        string? lastEmptyTool = null;
        var emptyStreak = 0;
        var costUsd = 0.0;
        var promptTokens = 0;
        var completionTokens = 0;
        var estimated = false;
        long activeMs = 0;
        string? budgetReason = null;
        // Progress<McpToolProgress> маршаллит отчёты асинхронно (в пул или
        // SynchronizationContext): отложенный ToolProgress, пришедший после
        // Terminal, вернул бы в UI устаревшее «Ищу…». Флаг отсекает такие отчёты.
        var loopEnded = false;

        // Эффективные пределы: дефолт режима, смёрженный с пользовательским (меньший выигрывает).
        var budget = (request.BaseBudget
            ?? McpTaskBudget.ForMode(McpTaskBudget.ParseMode(request.Mode)))
            .MergeWith(request.Budget);
        var maxSteps = request.MaxSteps is { } rs
            ? (budget.MaxSteps is { } bs ? Math.Min(rs, bs) : rs)
            : budget.MaxSteps;
        var maxCost = request.MaxCostUsd > 0
            ? (budget.MaxCostUsd > 0 ? Math.Min(request.MaxCostUsd, budget.MaxCostUsd) : request.MaxCostUsd)
            : budget.MaxCostUsd;

        if (request.Resume != null)
        {
            foreach (var k in request.Resume.Executed)
            {
                var rk = ToolInvocationKey.Create(k.AdapterName, k.ArgsJson, k.CaptureDigest);
                if (k.Risk == -2) { /* poll-вызов: повтор не блокируем */ }
                else if (k.Risk > (int)McpActionRisk.ReadOnly || k.Risk < 0)
                    executedRisk[rk] = k.Risk;
                else if (k.ResultHash != null)
                    readHashByKey[rk] = k.ResultHash;
                executedKeys.Add(k);
            }
            costUsd = request.Resume.CostUsd;
            promptTokens = request.Resume.PromptTokens;
            completionTokens = request.Resume.CompletionTokens;
            activeMs = request.Resume.ActiveMs;
            estimated = request.Resume.Estimated;
            result.Steps = request.Resume.Step;
        }
        var specByAdapter = new Dictionary<string, McpToolSpec>(StringComparer.Ordinal);
        foreach (var t in request.Tools) specByAdapter[t.AdapterName] = t;
        // Отложенные инструменты: доступны (gate тот же), но объявляются модели
        // только после импорта — экономия schema-токенов на каждый раунд.
        var deferredByAdapter = new Dictionary<string, McpToolSpec>(StringComparer.Ordinal);
        if (request.DeferredTools != null)
            foreach (var t in request.DeferredTools) deferredByAdapter[t.AdapterName] = t;
        // Успешные вызовы инструментов: их фактический результат не должен
        // пропасть, даже если финальный запрос к модели не удался.
        var okResults = new List<(string Tool, string Content)>();
        // Only handles minted by this invocation grant access. Tool messages, including replayed ones, are untrusted.
        var exposedResultIds = new HashSet<string>(StringComparer.Ordinal);

        var llmTools = request.Tools
            .Select(t => new ToolSpecDto(t.AdapterName, t.Description, t.ParametersJsonSchema))
            .ToList();
        if (deferredByAdapter.Count > 0)
            llmTools.Add(new ToolSpecDto(McpToolLoopRequest.ImportToolName,
                "Import deferred tools: pass {\"names\": [tool names]} — full schemas " +
                "become available for the next calls in this turn.",
                JsonSerializer.SerializeToElement(new
                {
                    type = "object",
                    properties = new { names = new { type = "array", items = new { type = "string" } } },
                    required = new[] { "names" },
                })));
        // Встроенный scoped-ридер сохранённых результатов: объявляется всегда
        // (усечение может случиться в любом ходу), обслуживается циклом без
        // gate/транспорта — данных модель уже видела срезом, привилегий нет.
        llmTools.Add(new ToolSpecDto(ReadToolResultToolName,
            "Read a stored full tool result by id (results over the context " +
            "limit are saved out-of-band; the pointer is embedded in the " +
            "truncated message). Pages by offset/limit.",
            JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new
                {
                    id = new { type = "string", description = "toolResultId from the truncated-result pointer" },
                    offset = new { type = "integer", description = "character offset to start from (default 0)" },
                    limit = new { type = "integer", description = $"page size in bytes, 1..{ReadResultMaxLimitBytes} (default {ReadResultDefaultLimitBytes})" },
                },
                required = new[] { "id" },
            })));


        // Подключает отложенную спеку: модель получит полную схему в tools со
        // следующего раунда; уже объявленное не дублируется.
        bool ImportDeferred(McpToolSpec spec)
        {
            if (!deferredByAdapter.Remove(spec.AdapterName)) return false;
            specByAdapter[spec.AdapterName] = spec;
            llmTools.Add(new ToolSpecDto(spec.AdapterName, spec.Description,
                spec.ParametersJsonSchema));
            return true;
        }

        // Что реально уходит модели (адаптерные имена) — для расширенного журнала.
        _journal?.AppendEvent("tools/offered", jobId: request.JobId,
            toolCount: llmTools.Count, tools: llmTools.Select(t => t.Name).ToList(),
            state: "offered", detail: deferredByAdapter.Count > 0
                ? $"deferred={deferredByAdapter.Count}" : null);


        // Оценка токенов, когда провайдер не вернул usage (повторная передача
        // контекста учитывается — оценивается вся текущая история). tools[]
        // входят в промпт каждого раунда, поэтому их схемы считаются частью
        // prompt-оценки: без этого гард окна и MaxTotalTokens занижались на
        // десятки тысяч токенов и срабатывали поздно.
        int EstimateToolSchemas()
        {
            var sum = 0;
            foreach (var t in llmTools)
            {
                sum += BrainstormBuddy.Context.ContextBudgetResolver.EstimateTokens(
                    t.Name + " " + (t.Description ?? ""));
                if (t.ParametersSchema.ValueKind != JsonValueKind.Undefined)
                    sum += BrainstormBuddy.Context.ContextBudgetResolver
                        .EstimateTokens(t.ParametersSchema.GetRawText());
            }
            return sum;
        }
        int Estimate(IReadOnlyList<ToolLoopMessage> ms)
        {
            var f = request.EstimateTokensFunc;
            var sum = EstimateToolSchemas();
            foreach (var m in ms)
                sum += (f?.Invoke(m)
                    ?? BrainstormBuddy.Context.ContextBudgetResolver.EstimateTokens(
                        (m.Content ?? "") + string.Concat(
                            m.ToolCalls?.Select(c => c.ArgsJson) ?? Enumerable.Empty<string>())))
                    + (m.ImagePayloads?.Sum(EstimateImageTokens) ?? 0);
            return sum;
        }

        // Steering: слив очереди реплик в конец истории ОДНИМ user-сообщением.
        // Возвращает true, когда реплики были — ветка-вызывающий продолжает цикл
        // (реплика стала продолжением хода, а не потерянным «после финала»).
        bool DrainSteering()
        {
            var items = request.Steering?.Drain();
            if (items is not { Count: > 0 }) return false;
            messages.Add(ToolLoopMessage.User(TurnSteeringQueue.FormatForModel(items)));
            var applied = result.AppliedSteering ??= new Queue<string>();
            foreach (var item in items)
            {
                if (applied.Count == TurnSteeringQueue.Capacity) applied.Dequeue();
                applied.Enqueue(item);
            }
            _journal?.AppendEvent("llm/steering", jobId: request.JobId,
                detail: $"items={items.Count}");
            return true;
        }

        // Finish — локальная функция: забирает живые счётчики/messages из замыкания.
        // Ровно один терминал на прогон: UI снимает «Ищу…»-индикатор и видит
        // причину (успех/ошибка/отмена/бюджет) без ожидания ответа модели.
        McpToolLoopResult Finish()
        {
            result.CostUsd = costUsd;
            result.PromptTokens = promptTokens;
            result.CompletionTokens = completionTokens;
            result.Estimated = estimated;
            result.ElapsedActive = TimeSpan.FromMilliseconds(activeMs);
            result.BudgetReason = budgetReason;
            result.EmptyReply = emptyReply;
            result.CanContinue = result.StopReason is McpLoopStopReason.BudgetExceeded
                or McpLoopStopReason.BudgetExhausted or McpLoopStopReason.TimeExhausted
                or McpLoopStopReason.MaxSteps or McpLoopStopReason.Paused
                or McpLoopStopReason.LlmPaused or McpLoopStopReason.LlmMcpDisabled;
            result.ExecutedKeys = new List<McpLoopSnapshot.ExecutedKey>(executedKeys);
            result.Messages.Clear();
            result.Messages.AddRange(messages);
            // Steering: недоставленный остаток отдаём вызывающему — принятое
            // уточнение направляется обычным путём, а не теряется молча.
            if (request.Steering is { } steeringQ)
            {
                var rest = request.SealSteeringAtTerminal ? steeringQ.Close() : steeringQ.Drain();
                // A closed queue rejects new input after terminal; an accepted item is never sent twice.
                if (rest.Count > 0) result.PendingSteering = rest;
            }
            loopEnded = true;
            request.ProgressEvents?.Invoke(new McpToolProgressEvent(
                McpProgressKind.Terminal, TerminalStage(result.StopReason),
                null, null, Reason: result.StopReason,
                ErrorCode: result.Error?.Code
                    ?? (result.StopReason == McpLoopStopReason.Cancelled ? "CANCELLED" : null)));
            return result;
        }
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                // Пауза LLM или выключенный исходящий MCP → стоп без платного запроса.
                var mcpOff = request.IsMcpDisabledFunc?.Invoke() == true;
                if (request.IsLlmPausedFunc?.Invoke() == true || mcpOff)
                {
                    result.StopReason = mcpOff
                        ? McpLoopStopReason.LlmMcpDisabled
                        : McpLoopStopReason.LlmPaused;
                    result.Error = mcpOff ? McpError.McpDisabled : McpError.LlmPaused;
                    return Finish();
                }
                // Явная пауза job'а: ждать (чат) или прервать (job).
                if (request.Pause.IsPauseRequested)
                {
                    if (request.WaitWhilePaused)
                        await request.Pause.WaitWhilePausedAsync();
                    if (request.Pause.IsPauseRequested)
                    {
                        result.StopReason = McpLoopStopReason.Paused;
                        return Finish();
                    }
                }

                // Лимит активного времени режима (ожидание паузы не засчитано).
                if (budget.MaxActiveSeconds is { } mas &&
                    TimeSpan.FromMilliseconds(activeMs) >= TimeSpan.FromSeconds(mas))
                {
                    budgetReason = $"time: {mas}s";
                    result.StopReason = McpLoopStopReason.TimeExhausted;
                    return Finish();
                }
                if (maxSteps is { } ms && result.Steps >= ms)
                {
                    result.StopReason = McpLoopStopReason.MaxSteps;
                    return Finish();
                }
                result.Steps++;
                // Steering: реплики, накопленные с прошлого шага, доезжают ОДНИМ
                // user-сообщением прямо перед обращением к модели — выполненные
                // вызовы и собранная история не перезапускаются.
                DrainSteering();


                // Этап «Запрос к LLM» локализован через UiText (BB-082:
                // ru/en, индикатор бейджа показывает эту метку + N/Total).
                var llmStage = UiText.Tr("Запрос к LLM", "LLM request");
                request.Progress?.Invoke(llmStage, result.Steps, maxSteps);
                request.ProgressEvents?.Invoke(new McpToolProgressEvent(
                    McpProgressKind.Stage, llmStage, result.Steps, maxSteps));
                // Поправка на окно модели: ответ помещается в остаток входного бюджета
                // (контекст уже занят историей), штатный потолок — 25k. Ниже 1024 не жмём.
                var maxTok = request.MaxTokens;
                var ctxWindow = request.ContextWindowFunc?.Invoke() ?? 0;
                // Контекст-гарда (блок 1.6): при >65% окна сворачиваем старые
                // tool-results в компактные резюме ДО запроса — иначе суммарные
                // выводы инструментов раздувают prompt до переполнения.
                if (ctxWindow > 0 && Estimate(messages) > (long)(ctxWindow * 0.65))
                    CompactOldToolResults(messages, request, preserveImages: result.Steps == 1);
                if (ctxWindow > 0)
                    maxTok = Math.Max(1024, Math.Min(maxTok, ctxWindow - Estimate(messages) - 2048));
                // Блок 1.6: повтор после reasoning-only/length — минимум 4096,
                // иначе thinking-модель снова не дожмёт финальный ответ.
                if (boostMaxTokOnRetry)
                    maxTok = Math.Max(maxTok, 4096);
                // Диагностическая разбивка входного контекста — только при
                // приближении к окну (шум на обычных шагах не нужен).
                if (ctxWindow > 0 && Estimate(messages) > (long)(ctxWindow * 0.60))
                    _journal?.AppendEvent("llm/context_breakdown",
                        jobId: request.JobId, state: "guard",
                        argsJson: ContextBreakdown(messages, ctxWindow));
                // Проекция расхода ДО платного запроса: оценка всего контекста
                // + ожидаемых токенов ответа. Уже за пределом → стоп, запрос не уходит.
                if (budget.MaxTotalTokens is { } mtt)
                {
                    var projected = promptTokens + completionTokens
                        + Estimate(messages) + maxTok;
                    if (projected > mtt)
                    {
                        budgetReason = $"tokens: {promptTokens + completionTokens}/{mtt}";
                        result.StopReason = McpLoopStopReason.BudgetExhausted;
                        _journal?.Append("budget", request.JobId, null, null,
                            "stop", null, "BUDGET", budgetReason);
                        return Finish();
                    }
                }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var plannedBeforeExternalRead = request.GateContext is { HasUntrustedInputInTurn: false,
                    Origin: { Actor: BrainstormBuddy.Tools.BuddyToolActor.MainLlm, IsInteractiveMainChat: true } } &&
                    request.PolicyProvider?.AllowAllMainChatTools == true;
                var ask = await _llm.AskAsync(messages, llmTools, maxTok, ct, request.Preview).ConfigureAwait(false);
                activeMs += sw.ElapsedMilliseconds;
                _journal?.Append("llm", request.JobId, null, null,
                    ask.Error == null ? "ok" : "error", sw.ElapsedMilliseconds,
                    ask.Error?.Code, null, ask.TotalTokens,
                    ask.Error == null ? null : $"{ask.Error.Code}: {ask.Error.Message}");
                // Учёт расхода: usage из ответа; нет usage → честная оценка контекста.
                int stepPrompt = 0, stepCompletion = 0;
                if (ask.UsageReported || ask.PromptTokens > 0 || ask.CompletionTokens > 0)
                {
                    stepPrompt = ask.PromptTokens;
                    stepCompletion = ask.CompletionTokens;
                    promptTokens += stepPrompt;
                    completionTokens += stepCompletion;
                }
                else if (ask.Error == null)
                {
                    estimated = true;
                    stepPrompt = Estimate(messages);
                    stepCompletion = Math.Max(1, request.EstimateTokensFunc != null
                        ? request.EstimateTokensFunc(
                            ToolLoopMessage.Assistant(ask.AssistantContent, null))
                        : BrainstormBuddy.Context.ContextBudgetResolver.EstimateTokens(
                            ask.AssistantContent ?? ""));
                    promptTokens += stepPrompt;
                    completionTokens += stepCompletion;
                }
                // Живой расход шага для UI (ток/с по длительности самого ask'а).
                request.OnStepUsage?.Invoke(stepPrompt, stepCompletion, ask.UsageReported);
                if (stepCompletion > 0 && sw.ElapsedMilliseconds > 0)
                    request.ProgressEvents?.Invoke(new McpToolProgressEvent(
                        McpProgressKind.Stage, null, null, null,
                        TokensPerSecond: stepCompletion / (sw.ElapsedMilliseconds / 1000.0)));
                // Провайдер молча прислал нули (usage-блок отсутствовал) — это не
                // «ноль потрачено», а «расход неизвестен»: вся сумма цикла помечается
                // оценочной, и счётчик токенов покажет «расход недоступен».
                if (ask.Error == null && !ask.UsageReported) estimated = true;
                costUsd += request.CostPerTokenUsd?.Invoke(ask.PromptTokens, ask.CompletionTokens) ?? 0;
                if (ask.Error != null)
                {
                    result.Error = ask.Error;
                    emptyReply = ask.EmptyReply
                        ?? LlmEmptyReplyDiagnostics.ClassifyFromError(ask.Error);
                    var cancelled = ask.Error.Code == "CANCELLED";
                    result.StopReason = cancelled
                        ? McpLoopStopReason.Cancelled : McpLoopStopReason.Error;
                    // Инструменты могли уже выполниться (задача создана, тикет изменён):
                    // терять их результат из-за отказа финального запроса нельзя —
                    // отдаём пользователю фактические данные вызовов.
                    // Отмена пользователем — не сбой: UI показывает нейтральное
                    // «Остановлено», предупреждение о неполученном ответе модели
                    // в чат/историю не пишется.
                    if (!cancelled)
                        result.FinalText = BuildToolResultFallback(okResults, ask.Error);
                    return Finish();
                }

                if (maxCost > 0 && costUsd >= maxCost)
                {
                    budgetReason = $"usd: {costUsd:F4}/{maxCost:F4}";
                    result.StopReason = McpLoopStopReason.BudgetExceeded;
                    _journal?.Append("budget", request.JobId, null, null,
                        "stop", null, "BUDGET", budgetReason);
                    return Finish();
                }
                if (budget.MaxTotalTokens is { } mtt2 &&
                    promptTokens + completionTokens > mtt2)
                {
                    budgetReason = $"tokens: {promptTokens + completionTokens}/{mtt2}";
                    result.StopReason = McpLoopStopReason.BudgetExhausted;
                    _journal?.Append("budget", request.JobId, null, null,
                        "stop", null, "BUDGET", budgetReason);
                    return Finish();
                }

                // BB-083: модель могла описать вызов инструмента словами в TEXT-канале
                // (<buddy_memory_search><query>…</query></buddy_memory_search>,
                // <tool_call>{…}</tool_call>, <function=name>…</function>) вместо
                // structured tool_calls. Разбираем разметку в реальные вызовы и
                // исполняем; сырой текст в историю/на экран не пишем.
                var effectiveCalls = (IReadOnlyList<ToolCallRequest>)ask.ToolCalls;
                var assistantContent = ask.AssistantContent;
                if (ask.ToolCalls.Count == 0 && assistantContent != null)
                {
                    var callableNames = deferredByAdapter.Count == 0
                        ? specByAdapter.Keys.Append(ReadToolResultToolName).ToList()
                        : specByAdapter.Keys.Concat(deferredByAdapter.Keys)
                            .Append(McpToolLoopRequest.ImportToolName)
                            .Append(ReadToolResultToolName).ToList();
                    var pseudo = PseudoToolCallParser.TryParse(assistantContent, callableNames);
                    if (pseudo.Calls.Count > 0)
                    {
                        effectiveCalls = pseudo.Calls;
                        assistantContent = pseudo.Remainder;
                        _journal?.AppendEvent("llm/pseudo_tool_calls",
                            tools: pseudo.Calls.Select(c => c.Name).ToList());
                    }
                    else if (pseudo.HadMarkup)
                        assistantContent = pseudo.Remainder;
                }

                // The pending batch has not executed yet. If the owner revised the
                // request while it was being planned, keep prior tool results and
                // ask the model to replan against the revision, not the stale batch.
                if (effectiveCalls.Count > 0 && DrainSteering())
                {
                    request.Preview?.Reset();
                    continue;
                }

                messages.Add(ToolLoopMessage.Assistant(assistantContent,
                    effectiveCalls.Count > 0 ? effectiveCalls : null));

                if (effectiveCalls.Count == 0)
                {
                    // Steering-гарантия на границе последнего ответа: реплики,
                    // пришедшие, пока модель писала «финал», не теряются —
                    // становятся продолжением хода и уходят следующим запросом.
                    if (DrainSteering()) continue;

                    var silentAsEmpty = string.IsNullOrWhiteSpace(assistantContent)
                        || LlmAnswerSanitizer.IsSilentMarkerAnswer(assistantContent);
                    if (silentAsEmpty && !emptyRetried)
                    {
                        // Разбор причины: reasoning-only / length / true-empty —
                        // пользователю уйдёт понятный текст, не «модель промолчала».
                        emptyReply ??= ask.EmptyReply
                            ?? LlmEmptyReplyDiagnostics.ClassifyFromResult(
                                ask.FinishReason, ask.SawReasoningOnly,
                                EmptyAnswerKind.StopEmpty,
                                ask.PromptTokens, ask.CompletionTokens);
                        // BB-083: пустой ответ (reasoning-only, маркер молчания или
                        // финал был только tool-разметкой) — один честный повтор,
                        // ошибку пользователю показываем только после него.
                        // Блок 1.6: reasoning-only/length → повтор идёт с
                        // поднятым max_tokens (см. maxTok выше), иначе модель
                        // снова потратит лимит на мысли и вернёт пусто.
                        boostMaxTokOnRetry = emptyReply?.Kind is
                            BrainstormBuddy.Core.Ai.LlmEmptyReplyKind.ReasoningOnly
                            or BrainstormBuddy.Core.Ai.LlmEmptyReplyKind.FinishReasonLength;
                        emptyRetried = true;
                        _journal?.AppendEvent("llm/empty_retry");
                        messages.Add(ToolLoopMessage.User(
                            emptyReply?.Kind is BrainstormBuddy.Core.Ai.LlmEmptyReplyKind.ReasoningOnly
                                or BrainstormBuddy.Core.Ai.LlmEmptyReplyKind.FinishReasonLength
                                ? "Твой предыдущий ответ пришёл пустым (были только внутренние " +
                                  "рассуждения). Сформулируй СЕЙЧАС только итоговый ответ " +
                                  "пользователю обычным текстом в поле content — коротко, без " +
                                  "длинных рассуждений."
                                : "Твой предыдущий ответ пришёл пустым. Дай ответ обычным " +
                                  "текстом без каких-либо тегов, скобок и служебной разметки " +
                                  "(никаких <tool_call>, <function>, <buddy_*>). Если нужен " +
                                  "инструмент — вызывай его через function-calling, а не текстом. " +
                                  "Если инструмент не нужен — ответь пользователю текстом."));
                        continue;
                    }
                    if (!silentAsEmpty && !repairedGoalTable && request.GoalTable is { } table &&
                        ThreadGoalRun.ReadCheckpoint(assistantContent) is { State: "GOAL_DONE" } finished)
                    {
                        var (verified, required) = table.CountVerifiedRows(finished.Text);
                        if (verified < required)
                        {
                            repairedGoalTable = true;
                            request.Preview?.Reset();
                            messages.Add(ToolLoopMessage.User($"Only {verified}/{required} rows link to distinct product pages read during this goal. " +
                                "Finish the missing work or return the verified partial results with GOAL_MORE or GOAL_BLOCKED. " +
                                "Do not repeat finished actions."));
                            continue;
                        }
                    }
                    if (!silentAsEmpty && request.GateContext?.TurnState is
                            { RequireGoalTelegramDelivery: true, GoalTelegramDelivered: false } &&
                        ThreadGoalRun.ReadCheckpoint(assistantContent) is { State: "GOAL_DONE" } deliveryCheckpoint)
                    {
                        if (!repairedGoalDelivery)
                        {
                            repairedGoalDelivery = true;
                            request.Preview?.Reset();
                            messages.Add(ToolLoopMessage.User("Telegram delivery is not confirmed. Use telegram_send_message or telegram_send_photo as appropriate, only if allowed. If delivery failed or is unavailable, keep the report in chat and return GOAL_BLOCKED. Do not repeat an uncertain send."));
                            continue;
                        }
                        assistantContent = deliveryCheckpoint.Text + "\n\n" + UiText.Tr(
                            "Отправка в Telegram не подтверждена.", "Telegram delivery is not confirmed.") + "\nGOAL_BLOCKED";
                    }
                    if (request.SealSteeringAtTerminal && request.Steering?.TrySealIfEmpty() == false) continue;
                    // Маркер молчания не показываем как «ответ» — финал чистый.
                    result.FinalText = silentAsEmpty ? null : assistantContent;
                    // Блок 1.6: повтор не помог и причина разобрана — отдаём
                    // пользователю понятный текст причины вместо слепой
                    // заглушки «модель промолчала» (UI всё равно увидит
                    // result.EmptyReply, но текст — запасной канал).
                    if (result.FinalText == null && emptyReply != null)
                        result.FinalText = LlmEmptyReplyDiagnostics.FormatUserMessage(emptyReply);
                    result.StopReason = McpLoopStopReason.FinalText;
                    return Finish();
                }

                request.Preview?.Reset(); // A tool round is not a final answer.
                foreach (var call in effectiveCalls)
                {
                    // Валидность аргументов: кривой JSON — ошибка в tool-ответ, цикл живёт.
                    var argsJson = string.IsNullOrWhiteSpace(call.ArgsJson) ? "{}" : call.ArgsJson;
                    var argsValid = IsJson(argsJson);


                    // Импорт отложенных инструментов: синтетический вызов, в
                    // gate/транспорт не уходит; права импортированных вызовов
                    // те же, что у изначально объявленных.
                    if (call.Name == McpToolLoopRequest.ImportToolName)
                    {
                        var requested = new List<string>();
                        if (argsValid)
                        {
                            try
                            {
                                using var doc = System.Text.Json.JsonDocument.Parse(argsJson);
                                if (doc.RootElement.TryGetProperty("names", out var namesEl)
                                    && namesEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                                    foreach (var n in namesEl.EnumerateArray())
                                        if (n.ValueKind == System.Text.Json.JsonValueKind.String
                                            && n.GetString() is { Length: > 0 } nm)
                                            requested.Add(nm);
                            }
                            catch (System.Text.Json.JsonException) { }
                        }
                        var imported = new List<string>();
                        var unknown = new List<string>();
                        foreach (var nm in requested)
                        {
                            var key2 = deferredByAdapter.ContainsKey(nm) ? nm
                                : deferredByAdapter.Keys.FirstOrDefault(k =>
                                    string.Equals(k, "buddy_" + nm, StringComparison.Ordinal)
                                    || string.Equals(deferredByAdapter[k].OriginalName, nm,
                                        StringComparison.Ordinal));
                            if (key2 != null && deferredByAdapter.TryGetValue(key2, out var ds)
                                && ImportDeferred(ds))
                                imported.Add(key2);
                            else if (!specByAdapter.ContainsKey(nm)
                                && !specByAdapter.ContainsKey("buddy_" + nm))
                                unknown.Add(nm);
                        }
                        var importReply = "{\"imported\":[" + string.Join(",",
                                imported.Select(i => "\"" + i + "\"")) + "]" +
                            (unknown.Count > 0
                                ? ",\"unknown\":[" + string.Join(",",
                                    unknown.Select(u => "\"" + u + "\"")) + "]"
                                : "") +
                            ",\"hint\":\"imported tools are now declared — call them directly\"}";
                        messages.Add(ToolLoopMessage.ToolResult(call.Id, importReply));
                        _journal?.AppendEvent("tools/imported", jobId: request.JobId,
                            tools: imported, detail: unknown.Count > 0
                                ? $"unknown=[{string.Join(",", unknown)}]" : null);
                        continue;
                    }
                    // Scoped-дочтение сохранённого результата: синтетический
                    // вызов того же класса, что import — в gate/транспорт не
                    // уходит, файловых путей модель не получает (вместо
                    // file_read/os.command по приватному tmp-пути). Читается
                    // только id, уже открытый в этом прогоне (exposedResultIds).
                    if (call.Name == ReadToolResultToolName)
                    {
                        var readReply = ReadStoredToolResult(
                            argsValid ? argsJson : "{}", exposedResultIds);
                        messages.Add(ToolLoopMessage.ToolResult(call.Id, readReply));
                        // В журнал — только метаданные доступа: сырые страницы
                        // результата (могут содержать секреты) в событие не идут.
                        var readOk = !readReply.StartsWith("ERROR", StringComparison.Ordinal);
                        _journal?.AppendEvent("tools/read_result", jobId: request.JobId,
                            detail: $"ok={readOk} replyChars={readReply.Length}");
                        continue;
                    }
                    // Прямой вызов отложенного имени: авто-импорт и выполнение
                    // тем же gate'ом — схема доезжает модели со след. раунда.
                    if (!specByAdapter.ContainsKey(call.Name)
                        && deferredByAdapter.TryGetValue(call.Name, out var deferredSpec))
                    {
                        ImportDeferred(deferredSpec);
                        _journal?.AppendEvent("tools/imported", jobId: request.JobId,
                            tools: new List<string> { call.Name }, detail: "auto");
                    }
                    if (!specByAdapter.TryGetValue(call.Name, out var spec) ||
                        !request.Servers.TryGetValue(spec.ServerId, out var server))
                    {
                        messages.Add(ToolLoopMessage.ToolResult(call.Id,
                            $"ERROR: инструмент «{call.Name}» не найден или сервер отключён."));
                        result.ToolCalls.Add(new McpToolCallSummary(call.Name, "?", call.Name,
                            false, false, 0) { Code = "TOOL_MISSING" });
                        continue;
                    }

                    string? captureDigest = null;
                    if (argsValid && spec.ServerId == BrainstormBuddy.Tools.Impl.BuiltinCatalogTools.ServerId &&
                        spec.OriginalName == "telegram_send_photo" && request.GateContext?.TurnState?.LatestBrowserCapture is { } receipt)
                    {
                        using var json = JsonDocument.Parse(argsJson);
                        if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("browser_capture", out var flag) && flag.ValueKind == JsonValueKind.True)
                            captureDigest = receipt.Digest;
                    }
                    var key = ToolInvocationKey.Create(call.Name, argsJson, captureDigest);
                    var goalDeliveries = ThreadGoalRun.IsTelegramDelivery(spec)
                        ? request.GateContext?.TurnState?.GoalDeliveryKeys : null;
                    var isPoll = spec.OriginalName.Contains("status", StringComparison.OrdinalIgnoreCase)
                        || spec.OriginalName.Contains("poll", StringComparison.OrdinalIgnoreCase)
                        || spec.OriginalName.Contains("progress", StringComparison.OrdinalIgnoreCase);

                    // Loop-guard (§6.5): повтор ЧТЕНИЯ без новых данных —
                    // сначала толчок «меняй план», после 3-й подряд итерации — стоп.
                    // Опрос job_status/прогресса в счёт не входит.
                    if (!isPoll && spec.Risk <= McpActionRisk.ReadOnly &&
                        key == lastReadKey && readHashByKey.TryGetValue(key, out var ph)
                        && ph == lastReadHash)
                    {
                        if (readNudged || mutRepeat >= 2)
                        {
                            result.StopReason = McpLoopStopReason.NoProgress;
                            return Finish();
                        }
                        readNudged = true;
                        messages.Add(ToolLoopMessage.ToolResult(call.Id,
                            "NO_NEW_DATA: этот же запрос уже выполнялся и ответ не изменился. " +
                            "Смени план: используй другой инструмент/аргументы или заверши ответ текстом."));
                        continue;
                    }

                    // Повтор ИЗМЕНЯЮЩЕГО действия: результат первого вызова неизвестен
                    // → не дублировать. Один толчок-объяснение, второй повтор — стоп.
                    if (!isPoll && (executedRisk.ContainsKey(key) || goalDeliveries?.Contains(key) == true))
                    {
                        mutRepeat++;
                        messages.Add(ToolLoopMessage.ToolResult(call.Id,
                            $"UNCERTAIN: вызов «{call.Name}» уже выполнялся — результат " +
                            "неизвестен/возможно применён. Повтор НЕ выполнен (защита от дубля). " +
                            "Проверь чтением или уточни у пользователя."));
                        result.ToolCalls.Add(new McpToolCallSummary(call.Name, spec.ServerName,
                            spec.OriginalName, false, false, 0)
                            { Uncertain = true, Code = "UNCERTAIN" });
                        if (mutRepeat >= 2 || readNudged)
                        {
                            result.StopReason = McpLoopStopReason.NoProgress;
                            return Finish();
                        }
                        continue;
                    }

                    if (!argsValid)
                    {
                        messages.Add(ToolLoopMessage.ToolResult(call.Id,
                            "ERROR: некорректный JSON аргументов."));
                        result.ToolCalls.Add(new McpToolCallSummary(spec.AdapterName, spec.ServerName,
                            spec.OriginalName, false, false, 0) { Code = "BAD_ARGS" });
                        continue;
                    }

                    // BB-079 единый gate: scope → policy → approval → RE-RESOLVE.
                    // ApprovalFunc/ApprovedTools — метаданные сводки, обхода gate нет.
                    var provider = request.PolicyProvider;
                    // Исход единого gate для явной передачи транспорту (BB-080):
                    // builtin-адаптер получает реальные origin/scope и факт
                    // пройденной карточки — без дубля approval и без
                    // синтетического авто-разрешения внутри dispatcher'а.
                    BrainstormBuddy.Tools.BuddyToolContext? gateCtx = null;
                    BrainstormBuddy.Tools.BuddyToolOrigin? gateOrigin = null;
                    var gateApproved = false;
                    if (provider != null)
                    {
                        gateCtx = request.GateContext!;
                        // Каталог-адаптер: резолвим настоящий дескриптор
                        // (stableId/группа/RequiresConfirmation), иначе loop
                        // видел бы mcp-обёртку и ToolOverrides не работали.
                        var gateTool =
                            (_transport as BrainstormBuddy.Tools.Impl.BuiltinCatalogTools)
                                ?.DescriptorFor(server, spec)
                            ?? McpGateDescriptor(server, spec);
                        // Scope до политики: группа инструмента должна входить в scope вызова.
                        if (gateCtx.Scope == null || !gateCtx.Scope.Allows(gateTool.Group))
                        {
                            messages.Add(ToolLoopMessage.ToolResult(call.Id,
                                $"ERROR: вызов «{spec.OriginalName}» вне области текущего контекста (OUT_OF_SCOPE)."));
                            result.ToolCalls.Add(new McpToolCallSummary(spec.AdapterName, spec.ServerName,
                                spec.OriginalName, false, true, 0) { Code = "OUT_OF_SCOPE" });
                            continue;
                        }

                        // Capability до approval: выключенный инструмент
                        // (os-access-disabled и т.п.) должен вернуть ошибку, а не
                        // поднять карточку подтверждения для заведомого отказа.
                        var catalogTool =
                            (_transport as BrainstormBuddy.Tools.Impl.BuiltinCatalogTools)
                                ?.ToolFor(server, spec);
                        if (catalogTool != null)
                        {
                            BrainstormBuddy.Tools.BuddyToolAvailability availability;
                            try
                            {
                                availability = await catalogTool.CheckAvailabilityAsync(gateCtx, ct)
                                    .ConfigureAwait(false) ?? BrainstormBuddy.Tools.BuddyToolAvailability.Unavailable("null");
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                availability = BrainstormBuddy.Tools.BuddyToolAvailability.Unavailable(ex.GetType().Name);
                            }
                            if (!availability.Available)
                            {
                                _journal?.Append("tool", request.JobId, spec.ServerName, spec.OriginalName,
                                    "denied", null, "UNAVAILABLE", argsJson);
                                var unavail = $"ERROR: инструмент «{spec.OriginalName}» сейчас недоступен " +
                                    $"({availability.Reason ?? "unavailable"}). " +
                                    "Не повторяй этот вызов, продолжай без него или сообщи пользователю.";
                                if (!string.IsNullOrWhiteSpace(availability.SettingsTarget))
                                    unavail += $"\n[Настройка / Setting](buddy://settings/{Uri.EscapeDataString(availability.SettingsTarget)})";
                                messages.Add(ToolLoopMessage.ToolResult(call.Id, unavail));
                                result.ToolCalls.Add(new McpToolCallSummary(spec.AdapterName, spec.ServerName,
                                    spec.OriginalName, false, true, 0) { Code = "UNAVAILABLE", SettingsTarget = availability.SettingsTarget });
                                continue;
                            }
                        }

                        var origin = gateCtx.Origin ?? new BrainstormBuddy.Tools.BuddyToolOrigin(
                            BrainstormBuddy.Tools.BuddyToolActor.MainLlm, CallId: call.Id);
                        var spaceSpec = BrainstormBuddy.Tools.SpaceToolPolicy.Parse(gateCtx.SpaceToolAllowlistJson);
                        using var gateArgs = argsValid ? JsonDocument.Parse(argsJson) : null;
                        string? GateArgument(string name) =>
                            gateArgs?.RootElement.ValueKind == JsonValueKind.Object &&
                            gateArgs.RootElement.TryGetProperty(name, out var value) &&
                            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                        var spaceDecision = BrainstormBuddy.Tools.SpaceToolPolicy.Evaluate(
                            spaceSpec, gateTool, GateArgument("command"), GateArgument("args"));
                        var approved = false;
                        string? deniedCode = null;
                        string? deniedSettingsTarget = null;
                        for (var gateRound = 0; gateRound < 3; gateRound++)
                        {
                            var decision = provider.Resolve(origin, gateTool);
                            if (decision == BrainstormBuddy.Tools.BuddyPolicyDecision.Deny)
                            {
                                // Точная ссылка на редактируемое правило (если
                                // провайдер объясняет источник) — иначе честный
                                // код отказа без мёртвой ссылки.
                                if (provider is BrainstormBuddy.Tools.IBuddyToolPolicyExplainer explainer)
                                    deniedSettingsTarget = BrainstormBuddy.Tools
                                        .BuddyApprovalRememberable.PermissionTargetFor(
                                            explainer.Explain(origin, gateTool));
                                deniedCode = "POLICY_DENIED"; break;
                            }
                            if (spaceDecision == BrainstormBuddy.Tools.SpaceToolDecision.Deny)
                            {
                                deniedSettingsTarget = BrainstormBuddy.Tools.BuddyPermissionSettingsTarget.ForSpace(gateCtx.PolicySpaceId);
                                deniedCode = "space-policy-denied"; break;
                            }
                            if (approved) break;
                            var outcome = BrainstormBuddy.Tools.BuddyApprovalPolicy.Evaluate(provider, decision,
                                spaceDecision, origin, gateCtx.HasUntrustedInputInTurn, gateTool, catalogTool,
                                gateArgs?.RootElement ?? default, plannedBeforeExternalRead, gateCtx.TurnState,
                                gateCtx.SpaceWorkspacePath);
                            if (outcome.Blocked)
                            {
                                deniedCode = BrainstormBuddy.Tools.BuddyApprovalPolicy.ExternalActionBlocked;
                                deniedSettingsTarget = BrainstormBuddy.Tools.BuddyPermissionSettingsTarget.MainChatConsent;
                                break;
                            }
                            var approvalReason = outcome.Card;
                            if (approvalReason == null) break;
                            // Ask без обработчика — отказ (никаких неявных allow).
                            var handler = gateCtx.ApprovalHandler;
                            if (handler == null) { deniedCode = "APPROVAL_DENIED"; break; }
                            request.Progress?.Invoke($"Подтверждение «{spec.OriginalName}»", null, null);
                            request.ProgressEvents?.Invoke(new McpToolProgressEvent(
                                McpProgressKind.Stage, $"Подтверждение «{spec.OriginalName}»",
                                null, null, InvocationId: call.Id));
                            _journal?.AppendEvent("approval", server: spec.ServerName,
                                tool: spec.OriginalName, argsJson: argsJson, approval: "requested",
                                jobId: request.JobId, state: "requested", detail: approvalReason.Value.ToString());
                            var allowRemember = BrainstormBuddy.Tools.BuddyApprovalRememberable.CanOffer(
                                decision, spaceDecision, gateTool, origin,
                                gateCtx.HasUntrustedInputInTurn);
                            var approvalReq = new BrainstormBuddy.Tools.BuddyApprovalRequest(
                                call.Id, origin, gateTool,
                                BrainstormBuddy.Tools.BuddyArgsSanitizer.Summarize(argsJson),
                                gateTool.RequiresConfirmation,
                                approvalReason.Value, allowRemember,
                                gateCtx.HasUntrustedInputInTurn);
                            bool ok;
                            try
                            {
                                ok = await handler(approvalReq, ct).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                _journal?.AppendEvent("approval", server: spec.ServerName,
                                    tool: spec.OriginalName, approval: "cancelled",
                                    jobId: request.JobId, state: "cancelled");
                                throw;
                            }
                            catch (OperationCanceledException) { ok = false; }
                            catch (Exception ex)
                            {
                                _journal?.AppendEvent("approval", server: spec.ServerName,
                                    tool: spec.OriginalName, approval: "error",
                                    detail: ex.Message, jobId: request.JobId, state: "error");
                                ok = false;
                            }
                            _journal?.AppendEvent("approval", server: spec.ServerName,
                                tool: spec.OriginalName, argsJson: argsJson,
                                approval: ok ? "approved" : "denied",
                                jobId: request.JobId, state: ok ? "approved" : "denied");
                            if (!ok) { deniedCode = "APPROVAL_DENIED"; break; }
                            approved = true; // re-resolve policy перед вызовом (след. итерация).
                        }
                        // Фиксируем исход gate для транспорта (значимо только при
                        // прохождении — denied-ветки уходят в continue до вызова).
                        gateOrigin = origin;
                        gateApproved = approved;

                        if (deniedCode != null)
                        {
                            _journal?.Append("tool", request.JobId, spec.ServerName, spec.OriginalName,
                                "denied", null, deniedCode, argsJson);
                            var deniedMsg = $"ERROR: вызов «{spec.OriginalName}» отклонён ({deniedCode}). " +
                                "Не повторяй это действие, продолжай без него или сообщи пользователю.";
                            if (deniedCode == BrainstormBuddy.Tools.BuddyApprovalPolicy.ExternalActionBlocked)
                                deniedMsg += " " + BrainstormBuddy.Tools.BuddyApprovalPolicy.BlockedMessage;
                            if (!string.IsNullOrWhiteSpace(deniedSettingsTarget))
                                deniedMsg += $"\n[Настройка / Setting](buddy://settings/{Uri.EscapeDataString(deniedSettingsTarget)})";
                            messages.Add(ToolLoopMessage.ToolResult(call.Id, deniedMsg));
                            result.ToolCalls.Add(new McpToolCallSummary(spec.AdapterName, spec.ServerName,
                                spec.OriginalName, false, true, 0) { Code = deniedCode, SettingsTarget = deniedSettingsTarget });
                            continue;
                        }
                    }
                    // Gate подтверждения (legacy-путь при несконфигурированном gate):
                    // риск + trust + ApprovedTools.
                    else if (McpOutgoingApproval.NeedsApproval(server, spec))
                    {
                        request.Progress?.Invoke($"Подтверждение «{spec.OriginalName}»", null, null);
                        request.ProgressEvents?.Invoke(new McpToolProgressEvent(
                            McpProgressKind.Stage, $"Подтверждение «{spec.OriginalName}»",
                            null, null, InvocationId: call.Id));
                        _journal?.AppendEvent("approval", server: spec.ServerName,
                            tool: spec.OriginalName, argsJson: argsJson, approval: "requested",
                            jobId: request.JobId, state: "requested");
                        bool approved;
                        try
                        {
                            approved = request.ApprovalFunc == null ||
                                await request.ApprovalFunc(server, spec, argsJson, spec.Risk).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            _journal?.AppendEvent("approval", server: spec.ServerName,
                                tool: spec.OriginalName, approval: "cancelled",
                                jobId: request.JobId, state: "cancelled");
                            throw;
                        }
                        _journal?.AppendEvent("approval", server: spec.ServerName,
                            tool: spec.OriginalName, argsJson: argsJson,
                            approval: approved ? "approved" : "denied",
                            jobId: request.JobId, state: approved ? "approved" : "denied");
                        if (!approved)
                        {
                            _journal?.Append("tool", request.JobId, spec.ServerName, spec.OriginalName,
                                "denied", null, McpError.ApprovalDenied.Code, argsJson);
                            messages.Add(ToolLoopMessage.ToolResult(call.Id,
                                $"ERROR: вызов «{spec.OriginalName}» отклонён пользователем (APPROVAL_DENIED). " +
                                "Не повторяй это действие, продолжай без него или сообщи пользователю."));
                            result.ToolCalls.Add(new McpToolCallSummary(spec.AdapterName, spec.ServerName,
                                spec.OriginalName, false, true, 0)
                                { Code = McpError.ApprovalDenied.Code });
                            continue; // модель информирована, цикл продолжается
                        }
                    }

                    McpToolCallResult callResult;
                    // Флаг парности событий: ToolInvokeEnd испускается только если
                    // Begin уже ушёл — синхронное исключение при создании Task
                    // (вызов не начался) не должно давать End без Begin.
                    var invokeBegan = false;
                    _journal?.AppendEvent("tools/call", server: spec.ServerName, tool: spec.AdapterName,
                        argsJson: argsJson, jobId: request.JobId, state: "begin");
                    try
                    {
                        var progress = new Progress<McpToolProgress>(p =>
                        {
                            if (loopEnded) return; // отчёт после Terminal — устарел
                            var stage = string.IsNullOrWhiteSpace(p.Message)
                                ? spec.OriginalName : p.Message;
                            var done = p.Done is { } d ? (int)d : (int?)null;
                            var total = p.Total is { } t ? (int)t : (int?)null;
                            request.Progress?.Invoke(stage, done, total);
                            request.ProgressEvents?.Invoke(new McpToolProgressEvent(
                                McpProgressKind.ToolProgress, stage, done, total,
                                InvocationId: call.Id));
                        });
                        // «Ищу…» показываем ТОЛЬКО после прохождения gate/approval
                        // непосредственно при запуске вызова инструмента — ровно один
                        // ToolInvokeBegin на invocation, включая синхронный throw транспорта.
                        var friendly = FriendlyStage(server, spec);
                        request.Progress?.Invoke(friendly, null, null);
                        request.ProgressEvents?.Invoke(new McpToolProgressEvent(
                            McpProgressKind.ToolInvokeBegin, friendly, null, null,
                            InvocationId: call.Id));
                        invokeBegan = true;
                        // Record attempts before transport: a lost response doesn't prove non-delivery.
                        goalDeliveries?.Add(key);
                        var callTask =
                            _transport is BrainstormBuddy.Tools.Impl.BuiltinCatalogTools builtinCatalog
                                ? builtinCatalog.CallToolGatedAsync(server, spec, argsJson, progress,
                                    gateCtx, gateOrigin, gateApproved, ct, plannedBeforeExternalRead)
                                : _transport.CallToolAsync(server, spec, argsJson, progress, ct);
                        callResult = await callTask.ConfigureAwait(false);
                        if (goalDeliveries != null && gateCtx?.TurnState is { GoalTelegramDelivered: false } goalTurn &&
                            ThreadGoalRun.HasTelegramReceipt(spec, callResult)) goalTurn.GoalTelegramDelivered = true;
                        // A directly connected server bypasses the catalog dispatcher. Its reply is data,
                        // not permission for a subsequent host action (including error replies).
                        if (gateCtx != null && server.Id != BrainstormBuddy.Tools.Impl.BuiltinCatalogTools.ServerId &&
                            server.Id != BuiltinMemoryTools.ServerId)
                            gateCtx.HasUntrustedInputInTurn = true;
                        request.ProgressEvents?.Invoke(new McpToolProgressEvent(
                            McpProgressKind.ToolInvokeEnd, null, null, null,
                            InvocationId: call.Id,
                            ErrorCode: callResult.IsError ? "TOOL_ERROR" : null));
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (invokeBegan)
                            request.ProgressEvents?.Invoke(new McpToolProgressEvent(
                                McpProgressKind.ToolInvokeEnd, null, null, null,
                                InvocationId: call.Id, ErrorCode: "TRANSPORT"));
                        _journal?.Append("tool", request.JobId, spec.ServerName, spec.OriginalName,
                            "transport-error", null, "TRANSPORT", argsJson);
                        // Запись об ошибке вызова ведёт транспорт (McpClientManager):
                        // там же HTTP-статус. Дублировать нельзя — иначе одна
                        // неудача даёт две записи об ошибке.
                        messages.Add(ToolLoopMessage.ToolResult(call.Id,
                            $"ERROR: транспорт MCP-сервера «{server.Name}»: {ex.Message}"));
                        result.ToolCalls.Add(new McpToolCallSummary(spec.AdapterName, spec.ServerName,
                            spec.OriginalName, false, false, 0) { Code = "TRANSPORT" });
                        continue;
                    }

                    _journal?.Append("tool", request.JobId, spec.ServerName, spec.OriginalName,
                        callResult.IsError ? "tool-error" : "ok", callResult.DurationMs,
                        callResult.IsError ? "TOOL_ERROR" : null, argsJson, callResult.Content.Length);

                    // Расширенный след вызова: длительность, признак ошибки и превью
                    // результата (обрезанное, секреты вырезаны).
                    var longResult = callResult.Content.Length > MaxResultPreviewChars;
                    var resultFile = longResult
                        ? _journal?.SpillResult(spec.ServerName, spec.OriginalName, callResult.Content)
                        : null;
                    var preview = longResult
                        ? callResult.Content[..MaxResultPreviewChars]
                        : callResult.Content;
                    _journal?.AppendEvent("tools/call", server: spec.ServerName, tool: spec.AdapterName,
                        durationMs: callResult.DurationMs, isError: callResult.IsError,
                        resultPreview: preview, truncated: longResult, resultFile: resultFile,
                        jobId: request.JobId, state: "result");

                    var content = callResult.Content;
                    if (!callResult.IsError && spec.ServerId == BrainstormBuddy.Tools.Impl.BuiltinCatalogTools.ServerId)
                        request.GoalTable?.ObserveBrowserRead(spec.OriginalName, content);
                    var budgetChars = IsReadLikeTool(spec) ? MaxReadToolResultChars : MaxToolResultChars;
                    if (content.Length > budgetChars)
                    {
                        // Блок 1.6/§6.3/2.63: полный результат — вне контекста
                        // (McpToolResultStore), в контекст — срез голова+хвост +
                        // статистика и указатель. Дочтение ТОЛЬКО через
                        // встроенный scoped-ридер ReadToolResultToolName:
                        // абсолютных путей в ответе нет — модель не уходит в
                        // file_read/os.command по приватным tmp-файлам.
                        var serverCut = LooksServerTruncated(content);
                        var entry = _toolResults.Save(content,
                            toolName: spec.ServerName + "." + spec.OriginalName,
                            jobId: request.JobId, serverTruncated: serverCut);
                        // Открываем id для ридера этого прогона: только
                        // сохранённые ЗДЕСЬ результаты дочитываемы (fail closed
                        // для любых чужих/старых id из общего store).
                        exposedResultIds.Add(entry.Id);
                        var (slice, headChars, tailChars) = SliceToolResult(content, budgetChars);
                        content = slice + "\n…[result saved]\n" + JsonSerializer.Serialize(new
                        {
                            toolResultId = entry.Id,
                            totalChars = entry.TotalChars,
                            totalLines = CountLines(content),
                            headChars,
                            tailChars,
                            hasMore = true,
                            truncated = true,
                            reason = serverCut ? "server" : "context-limit",
                            readMoreTool = ReadToolResultToolName,
                            hint = serverCut
                                ? "исходный сервер сам ограничил ответ — полного текста может не быть"
                                : $"полный текст сохранён; дочитывай ТОЛЬКО через {ReadToolResultToolName}(id, offset, limit) — по страницам; file_read/paths для этого результата не используй",
                        });
                    }

                    // Картинки из инструмента (file.view_image): отдельным
                    // user-сообщением — тот же путь, что у Ctrl+V-вложений.
                    if (!callResult.IsError && callResult.Images is { Count: > 0 })
                    {
                        messages.Add(ToolLoopMessage.UserWithImages(
                            $"[Изображение из {spec.OriginalName}]",
                            callResult.Images));
                        content += $"\n\n[Изображение прикреплено: {callResult.Images.Count}]";
                    }
                    // Empty-result guard (BB-081-fix): серия пустых ответов ОДНОГО
                    // инструмента при РАЗНЫХ аргументах (find → 0 hits с разными
                    // масками) — дедуп по (tool+args) такую серию не ловит. 3-й
                    // пустой → подсказка в этом же tool-result (второго tool
                    // сообщения на один call.Id спека не допускает); ≥5 → стоп
                    // NoProgress: дальше только сжигание контекста без данных.
                    if (!callResult.IsError && LooksEmptyResult(callResult.Content) &&
                        spec.Risk <= McpActionRisk.ReadOnly && !isPoll)
                    {
                        emptyStreak = string.Equals(lastEmptyTool, spec.AdapterName,
                            StringComparison.OrdinalIgnoreCase) ? emptyStreak + 1 : 1;
                        lastEmptyTool = spec.AdapterName;
                        if (emptyStreak >= 5)
                        {
                            result.StopReason = McpLoopStopReason.NoProgress;
                            return Finish();
                        }
                        if (emptyStreak == 3)
                            content += "\n\nEMPTY_RESULTS: «" + spec.OriginalName +
                                "» уже дал пустой результат трижды подряд при разных " +
                                "аргументах — данных, скорее всего, нет. Сообщи пользователю, " +
                                "что не найдено, и завершай ответ текстом; дальнейшие " +
                                "переборы не нужны.";
                    }
                    else
                    {
                        emptyStreak = 0;
                        lastEmptyTool = null;
                    }

                    messages.Add(ToolLoopMessage.ToolResult(call.Id,
                        callResult.IsError ? "ERROR: " + content : content));
                    result.ToolCalls.Add(new McpToolCallSummary(spec.AdapterName, spec.ServerName,
                        spec.OriginalName, !callResult.IsError, false, callResult.DurationMs)
                    {
                        Code = callResult.IsError ? "TOOL_ERROR" : null,
                        SettingsTarget = callResult.SettingsTarget,
                        ResultChars = callResult.Content?.Trim().Length ?? 0,
                    });
                    if (!callResult.IsError)
                        okResults.Add((spec.ServerName + "." + spec.OriginalName, content));
                    // Resetting the active meeting terminates this turn. In particular do not execute
                    // additional batched actions against the newly opened, unrelated thread.
                    if (!callResult.IsError && spec.ServerId == BrainstormBuddy.Tools.Impl.BuiltinCatalogTools.ServerId &&
                        spec.OriginalName is "meeting_clear_history" or "meeting_new_thread")
                    {
                        result.FinalText = spec.OriginalName == "meeting_clear_history"
                            ? UiText.Tr("Текущий чат очищен.", "Current chat cleared.")
                            : UiText.Tr("Новый тред открыт.", "New thread started.");
                        result.StopReason = McpLoopStopReason.FinalText;
                        return Finish();
                    }

                    // Время работы инструмента — в активный счётчик; сброс толчков/повторов.
                    activeMs += callResult.DurationMs;
                    readNudged = false;
                    mutRepeat = 0;

                    // Loop-guard: хэш ответа чтения + серия подряд; изменяющие — в executedRisk.

                    var hash = isPoll ? null : Hash(callResult.Content ?? "");
                    if (spec.Risk <= McpActionRisk.ReadOnly && !isPoll)
                    {
                        readHashByKey[key] = hash!;
                        if (key == lastReadKey && hash == lastReadHash) readStreak++;
                        else { lastReadKey = key; lastReadHash = hash; readStreak = 1; }
                        if (readStreak >= 3)
                        {
                            result.StopReason = McpLoopStopReason.NoProgress;
                            return Finish();
                        }
                    }
                    else
                    {
                        lastReadKey = null;
                        if (!isPoll) executedRisk[key] = (int)spec.Risk;
                    }
                    executedKeys.Add(new McpLoopSnapshot.ExecutedKey(
                        call.Name, argsJson, isPoll ? -2 : (int)spec.Risk, hash, captureDigest));

                    // Точка снапшота: выполненные вызовы не повторяем после рестарта.
                    if (request.SnapshotFunc != null)
                    {
                        var snap = new McpLoopSnapshot
                        {
                            Messages = new List<ToolLoopMessage>(messages),
                            Executed = new List<McpLoopSnapshot.ExecutedKey>(executedKeys),
                            Step = result.Steps,
                            CostUsd = costUsd,
                            PromptTokens = promptTokens,
                            CompletionTokens = completionTokens,
                            ActiveMs = activeMs,
                            Estimated = estimated,
                        };
                        await request.SnapshotFunc(snap).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result.StopReason = McpLoopStopReason.Cancelled;
            return Finish();
        }
    }

    private static bool IsJson(string s)
    {
        try { using var _ = JsonDocument.Parse(s); return true; }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// Запасной текст ответа, когда финальный запрос к модели не удался, но
    /// инструменты уже отработали. Пользователь должен видеть фактический
    /// результат (номер/ссылку созданной задачи), а не пустоту.
    /// </summary>
    private string? BuildToolResultFallback(
        List<(string Tool, string Content)> okResults, McpError error)
    {
        if (okResults.Count == 0) return null;
        var secrets = _journal?.RegisteredSecrets;
        var sb = new System.Text.StringBuilder();
        sb.Append("[WARN] Финальный ответ модели не получен (")
          .Append(error.Code).Append(": ").Append(error.Message).AppendLine(").");
        sb.AppendLine("Выполненные действия:");
        foreach (var (tool, content) in okResults)
        {
            // Тот же секрет, что маскируется в журнале, не должен попасть
            // в ответ чата (он сохраняется в истории встреч).
            var text = McpJournal.Redact(ToolResultDisplay.Describe(content), secrets);
            sb.Append("* ").Append(tool).Append(": ").AppendLine(text);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Эвристика «сервер сам обрезал»: …/[truncated] в хвосте результата.</summary>
    private static bool LooksServerTruncated(string content)
    {
        var tail = content.Length > 200 ? content[^200..] : content;
        if (tail.Contains("…", StringComparison.Ordinal) ||
            tail.Contains("[truncated", StringComparison.OrdinalIgnoreCase))
            return true;
        if (tail.Contains("\"truncated\":false", StringComparison.OrdinalIgnoreCase) ||
            tail.Contains("\"truncated\": false", StringComparison.OrdinalIgnoreCase))
            return false;
        return tail.Contains("truncated", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Эвристика «пустой результат»: инструмент отработал, но данных нет —
    /// null/пустая строка/«null»/«[]»/«{}»/JSON с count/found/total = 0. Для
    /// empty-result guard: серия таких ответов одного инструмента = тупик, надо
    /// завершать, а не перебирать маски бесконечно (BB-081-fix).</summary>
    private static bool LooksEmptyResult(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return true;
        var t = content.Trim();
        if (t.Length < 8 &&
            (t == "null" || t == "[]" || t == "{}" || t == "\"\"" || t == "0"))
            return true;
        // JSON-объект с явным нулевым счётчиком — типичный ответ find/list/search.
        if (t.StartsWith('{'))
            try
            {
                using var doc = JsonDocument.Parse(t);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var propName in (string[])["count", "found", "total", "totalCount", "matches"])
                        if (doc.RootElement.TryGetProperty(propName, out var pv) &&
                            pv.ValueKind == JsonValueKind.Number && pv.GetInt64() == 0)
                        {
                            // count=0 вместе с пустым массивом items/results/hits =
                            // наверняка пусто; одиночный count=0 — тоже принимаем
                            // (find-инструменты редко отдают count=0 с данными).
                            return true;
                        }
            }
            catch (JsonException) { /* не JSON — оцениваем как текст ниже */ }
        return false;
    }


    /// <summary>
    /// Дескриптор-обёртка внешнего MCP-инструмента для единого gate:
    /// StableId "mcp.{server}.{tool}", группа Mcp, риск по аннотациям протокола.
    /// RequiresConfirmation = legacy NeedsApproval (destructive/не-доверенный
    /// mutating) — маркер для аннотации карточки/промпта; gate-решение даёт
    /// только policy (Ask → карточка, AllowAll — без карточки даже при флаге).
    /// </summary>
    private static BrainstormBuddy.Tools.BuddyToolDescriptor McpGateDescriptor(
        McpOutgoingServer server, McpToolSpec spec)
    {
        System.Text.Json.Nodes.JsonObject schema;
        try
        {
            schema = spec.ParametersJsonSchema.ValueKind == JsonValueKind.Object
                ? (System.Text.Json.Nodes.JsonNode.Parse(spec.ParametersJsonSchema.GetRawText())
                    as System.Text.Json.Nodes.JsonObject) ?? new System.Text.Json.Nodes.JsonObject()
                : new System.Text.Json.Nodes.JsonObject();
        }
        catch (JsonException)
        {
            schema = new System.Text.Json.Nodes.JsonObject();
        }
        var risk = spec.Risk switch
        {
            McpActionRisk.ReadOnly => BrainstormBuddy.Tools.BuddyToolRisk.Low,
            McpActionRisk.Additive => BrainstormBuddy.Tools.BuddyToolRisk.Medium,
            McpActionRisk.Mutating => BrainstormBuddy.Tools.BuddyToolRisk.Medium,
            _ => BrainstormBuddy.Tools.BuddyToolRisk.High,
        };
        return new BrainstormBuddy.Tools.BuddyToolDescriptor(
            $"mcp.{spec.ServerName}.{spec.OriginalName}",
            spec.AdapterName,
            spec.Description ?? spec.OriginalName,
            BrainstormBuddy.Tools.BuddyToolGroup.Mcp,
            risk,
            schema,
            RequiresConfirmation: McpOutgoingApproval.NeedsApproval(server, spec));
    }
    /// <summary>Стабильный хэш содержимого ответа (FNV-1a) — переживает рестарт процесса.</summary>
    private static string Hash(string s)
    {
        unchecked
        {
            var h = 1469598103934665603UL;
            foreach (var c in s) { h ^= c; h *= 1099511628211UL; }
            return h.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Понятный этап «Ищу в …»: встроенные имена — по таблице, внешний
    /// сервер — «Ищу в {ServerName}» для search-подобных инструментов (реальный
    /// YouTrack отображается именем подключения), остальные — «{сервер}: {tool}».
    /// Формируется один раз при старте вызова (см. ToolInvokeBegin).</summary>
    private static string FriendlyStage(McpOutgoingServer server, McpToolSpec spec)
    {
        if (spec.ServerId == BuiltinMemoryTools.ServerId)
            return spec.OriginalName switch
            {
                BuiltinMemoryTools.OriginalMemorySearch => UiText.Tr("Ищу в памяти", "Searching memory"),
                BuiltinMemoryTools.OriginalMeetingsSearch => UiText.Tr("Проверяю прошлые встречи", "Checking past meetings"),
                BuiltinMemoryTools.OriginalSourceRead => UiText.Tr("Читаю найденные источники", "Reading found sources"),
                _ => spec.OriginalName,
            };
        var name = spec.OriginalName;
        var who = string.IsNullOrWhiteSpace(server.Name) ? spec.ServerName : server.Name;
        if (name.Contains("search", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("find", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("query", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("list", StringComparison.OrdinalIgnoreCase))
            return UiText.Tr($"Ищу в {who}", $"Searching {who}");
        if (name.Contains("read", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("get", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("fetch", StringComparison.OrdinalIgnoreCase))
            return UiText.Tr($"Читаю из {who}", $"Reading {who}");
        return $"{who}: {name}";
    }

    /// <summary>Read/search/find/list-инструменты получают расширенный бюджет
    /// (16k): они штатно отдают длинные выдачи, а read-доступ к overflow
    /// компенсируется указателем на файл/страницы.</summary>
    private static bool IsReadLikeTool(McpToolSpec spec)
    {
        var n = (spec.OriginalName ?? "") + " " + (spec.AdapterName ?? "");
        return n.Contains("read", StringComparison.OrdinalIgnoreCase)
            || n.Contains("search", StringComparison.OrdinalIgnoreCase)
            || n.Contains("find", StringComparison.OrdinalIgnoreCase)
            || n.Contains("list", StringComparison.OrdinalIgnoreCase)
            || n.Contains("query", StringComparison.OrdinalIgnoreCase)
            || n.Contains("get", StringComparison.OrdinalIgnoreCase)
            || n.Contains("fetch", StringComparison.OrdinalIgnoreCase)
            || spec.OriginalName is "browser_snapshot" or "browser_open";
    }

    /// <summary>Срез результата на голову+хвост: голова крупнее (75%), метка
    /// пропуска не считается в бюджет (резерв под неё — в хвосте).</summary>
    internal static (string Slice, int HeadChars, int TailChars) SliceToolResult(
        string content, int budgetChars)
    {
        if (content.Length <= budgetChars) return (content, content.Length, 0);
        var marker = "\n…[omitted {0} chars / {1} lines]…\n";
        // Голова 75%, хвост — остаток минус резерв под строку-метку (консервативно 80).
        var head = Math.Max(1, (int)((budgetChars - 80) * 0.75));
        var tail = Math.Max(0, budgetChars - 80 - head);
        var headText = content[..head];
        var tailText = tail > 0 ? content[^tail..] : "";
        var skippedChars = content.Length - head - tail;
        var skippedLines = CountLines(content.Substring(head, Math.Max(0, content.Length - head - tail)));
        var slice = headText + string.Format(
            System.Globalization.CultureInfo.InvariantCulture, marker,
            skippedChars, skippedLines) + tailText;
        return (slice, head, tail);
    }

    private static int CountLines(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        var n = 1;
        foreach (var c in s) if (c == '\n') n++;
        return n;
    }

    /// <summary>
    /// Обработчик встроенного scoped-ридера <see cref="ReadToolResultToolName"/>:
    /// страница из tool-result store по id (+offset/limit). Ответ — компактный
    /// JSON; доступ ТОЛЬКО к id из <paramref name="exposedIds"/> — результатам,
    /// которые этот прогон сохранил сам или получил в указателе внутри своей
    /// истории (тот же авторизованный запрос/resume). Чужой или придуманный id
    /// из общего store не читается: store — на весь процесс и хвост прошлых
    /// запросов, без этого ридер стал бы обходом границ области (fail closed).
    /// Без файловых путей и без gate — данные уже шли через обычный tool-вызов.
    /// </summary>
    private string ReadStoredToolResult(string argsJson, IReadOnlySet<string> exposedIds)
    {
        string? id = null;
        long offset = 0;
        var limit = ReadResultDefaultLimitBytes;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("id", out var idEl) ||
                    root.TryGetProperty("toolResultId", out idEl) ||
                    root.TryGetProperty("tool_result_id", out idEl))
                    if (idEl.ValueKind == JsonValueKind.String)
                        id = idEl.GetString();
                if (root.TryGetProperty("offset", out var offEl) &&
                    offEl.ValueKind == JsonValueKind.Number && offEl.TryGetInt64(out var off))
                    offset = Math.Max(0, off);
                if (root.TryGetProperty("limit", out var limEl) &&
                    limEl.ValueKind == JsonValueKind.Number && limEl.TryGetInt32(out var lim))
                    limit = Math.Clamp(lim, 1, ReadResultMaxLimitBytes);
            }
        }
        catch (JsonException)
        {
            return "ERROR: некорректный JSON аргументов buddy_read_tool_result.";
        }
        if (string.IsNullOrWhiteSpace(id))
            return "ERROR: нужен аргумент id — toolResultId из указателя усечённого результата.";
        // Чужой/придуманный id: до чтения диска — обычный отказ, одинаковый
        // для «нет такого» и «не ваш» (без оракула существования записей).
        if (!exposedIds.Contains(id))
            return "ERROR: сохранённый результат недоступен в этом запросе " +
                "(id не выдавался текущему tool-loop).";
        var page = _toolResults.ReadPage(id, offset, limit);
        if (page == null)
            return "ERROR: сохранённый результат не найден (устаревший или удалённый id).";
        return JsonSerializer.Serialize(new
        {
            page.Id,
            text = page.Text,
            offset = page.Offset,
            page.TotalChars,
            page.HasMore,
            nextOffset = page.Offset + page.Text.Length,
            page.NextCursor,
            page.ToolName,
            page.ServerTruncated,
        });
    }


    /// <summary>
    /// Сжатие старых tool-results при >65% окна (блок 1.6): сообщения role=tool
    /// кроме последних трёх сворачиваются в 1-строчное резюме (полный текст уже
    /// на диске — McpToolResultStore, дочтение scoped-ридером); image-payload
    /// старых user-сообщений (file.view_image) заменяется текстовой пометкой —
    /// base64 заново не шлём.
    /// </summary>
    private void CompactOldToolResults(List<ToolLoopMessage> messages, McpToolLoopRequest request, bool preserveImages)
    {
        // Свежесть — по role=tool с конца: 3 последних тул-ответа не трогаем,
        // чтобы модель видела ближайшие факты целиком.
        var lastTool = new HashSet<int>();
        for (var i = messages.Count - 1; i >= 0 && lastTool.Count < 3; i--)
            if (messages[i].Role == "tool") lastTool.Add(i);
        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            if (m.Role == "tool" && !lastTool.Contains(i) &&
                m.Content is { Length: > 200 } c)
            {
                var firstLine = c.Split('\n', 2)[0];
                var head = firstLine.Length > 160 ? firstLine[..160] : firstLine;
                messages[i] = m with
                {
                    Content = "[compacted tool result " + c.Length + " chars] " + head +
                        "… (полный вывод уже сохранён — дочитывай через buddy_read_tool_result)",
                };
            }
            else if (!preserveImages && m.Role == "user" && m.ImagePayloads is { Count: > 0 })
            {
                messages[i] = m with
                {
                    ImagePayloads = null,
                    Content = (m.Content ?? "") + "\n[Изображение уже обработано ранее — не отправляется повторно]",
                };
            }
        }
        _journal?.AppendEvent("llm/context_compaction",
            jobId: request.JobId, state: "tool_results",
            argsJson: $"messages={messages.Count}");
    }

    // A planning estimate, not billed usage. Base64 is transport encoding, not model text.
    private static int EstimateImageTokens(BrainstormBuddy.Core.Images.ChatImagePayload image)
        => 256 + 256 * ((Math.Clamp(image.Width, 1, 4096) + 511) / 512)
                     * ((Math.Clamp(image.Height, 1, 4096) + 511) / 512);

    /// <summary>Отладочная разбивка оценки входного контекста.</summary>
    private string ContextBreakdown(IReadOnlyList<ToolLoopMessage> messages, int window)
    {
        long system = 0, history = 0, images = 0, toolRes = 0;
        foreach (var m in messages)
        {
            var t = Math.Max(1, ((m.Content?.Length ?? 0) + (m.ToolCalls?.Count ?? 0) * 64) / 4);
            if (m.Role == "tool") toolRes += t;
            else if (m.Role == "system") system += t;
            else history += t;
            if (m.ImagePayloads is { Count: > 0 } imgs)
                foreach (var im in imgs)
                    images += EstimateImageTokens(im);
        }
        var total = system + history + toolRes + images;
        return $"window={window} total~{total} system={system} memory=0 " +
               $"history={history} images={images} tool_results={toolRes}";
    }

    /// <summary>Короткий терминальный статус для UI по причине остановки цикла.</summary>
    internal static string TerminalStage(McpLoopStopReason reason) => reason switch
    {
        McpLoopStopReason.FinalText => UiText.Tr("Готово", "Done"),
        McpLoopStopReason.Cancelled => UiText.Tr("Остановлено", "Stopped"),
        McpLoopStopReason.Paused or McpLoopStopReason.LlmPaused
            => UiText.Tr("Пауза", "Paused"),
        McpLoopStopReason.LlmMcpDisabled => UiText.Tr("MCP выключен", "MCP disabled"),
        McpLoopStopReason.BudgetExceeded or McpLoopStopReason.BudgetExhausted
            => UiText.Tr("Бюджет исчерпан", "Budget exhausted"),
        McpLoopStopReason.TimeExhausted => UiText.Tr("Время исчерпано", "Time exhausted"),
        McpLoopStopReason.MaxSteps => UiText.Tr("Лимит шагов", "Step limit"),
        McpLoopStopReason.NoProgress => UiText.Tr("Нет новых данных", "No new data"),
        McpLoopStopReason.NoServer => UiText.Tr("Нет MCP-серверов", "No MCP servers"),
        McpLoopStopReason.ServersUnreachable => UiText.Tr("Серверы недоступны", "Servers unreachable"),
        McpLoopStopReason.NoTools => UiText.Tr("Нет инструментов", "No tools"),
        _ => UiText.Tr("Ошибка", "Error"),
    };

}
