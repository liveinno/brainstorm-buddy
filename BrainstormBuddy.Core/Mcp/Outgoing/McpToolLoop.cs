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
    string? ErrorCode = null);

/// <summary>Шов к LLM для tool-цикла (OpenAiClient.AskWithToolsAsync / фейк в тестах).</summary>
public interface IMcpToolLlm
{
    Task<ToolAskResult> AskAsync(
        IReadOnlyList<ToolLoopMessage> messages,
        IReadOnlyList<ToolSpecDto> tools,
        int maxTokens, CancellationToken ct);
}

/// <summary>Параметры одной итерации цикла.</summary>
public sealed class McpToolLoopRequest
{
    /// <summary>Полная история сообщений (system/user/…). Loop дописывает assistant/tool.</summary>
    public required List<ToolLoopMessage> Messages { get; init; }
    public required IReadOnlyList<McpToolSpec> Tools { get; init; }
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
        int Risk = -1, string? ResultHash = null);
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
    // больше, остальным — 12k. Полный вывод уходит в McpToolResultStore
    // (buddy_read_tool_result) и в overflow-файл под {appData}\tmp\tool-overflow.
    private const int MaxToolResultChars = 12_000;
    private const int MaxReadToolResultChars = 16_000;

    /// <summary>Сколько символов результата попадает в превью записи журнала.</summary>
    private const int MaxResultPreviewChars = 1000;

    private readonly IMcpToolLlm _llm;
    private readonly IMcpToolTransport _transport;
    private readonly McpJournal? _journal;
    private readonly McpToolResultStore _toolResults;
   /// <summary>{appData}\tmp\tool-overflow — текстовые срезы больших выводов
   /// для file_read(offset, limit).</summary>
   private readonly string _overflowDir;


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
        var appDataDir = Path.GetFullPath(
            Path.Combine(_toolResults.Dir, "..", ".."));
        _overflowDir = Path.Combine(appDataDir, "tmp", "tool-overflow");
    }

    public async Task<McpToolLoopResult> RunAsync(McpToolLoopRequest request, CancellationToken ct)
    {
        // Контракт BB-079: сконфигурированный gate требует контекста вызова.
        // null GateContext при заданном провайдере — баг wiring'а, не «разрешить всё».
        if (request.PolicyProvider != null && request.GateContext == null)
            throw new ArgumentException(
                "McpToolLoopRequest.GateContext is required when PolicyProvider is set.",
                nameof(request));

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
                var rk = Key(k.AdapterName, k.ArgsJson);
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
        // Успешные вызовы инструментов: их фактический результат не должен
        // пропасть, даже если финальный запрос к модели не удался.
        var okResults = new List<(string Tool, string Content)>();
        var llmTools = request.Tools
            .Select(t => new ToolSpecDto(t.AdapterName, t.Description, t.ParametersJsonSchema))
            .ToList();

        // Что реально уходит модели (адаптерные имена) — для расширенного журнала.
        _journal?.AppendEvent("tools/offered", jobId: request.JobId,
            toolCount: llmTools.Count, tools: llmTools.Select(t => t.Name).ToList(),
            state: "offered");

        static string Key(string adapter, string argsJson) => adapter + "\n" + argsJson;

        // Оценка токенов, когда провайдер не вернул usage (повторная передача
        // контекста учитывается — оценивается вся текущая история).
        int Estimate(IReadOnlyList<ToolLoopMessage> ms)
        {
            var f = request.EstimateTokensFunc;
            var sum = 0;
            foreach (var m in ms)
                sum += (f?.Invoke(m)
                    ?? BrainstormBuddy.Context.ContextBudgetResolver.EstimateTokens(
                        (m.Content ?? "") + string.Concat(
                            m.ToolCalls?.Select(c => c.ArgsJson) ?? Enumerable.Empty<string>())))
                    // Блок 1.6: картинки (file.view_image) — байты/3 ≈ токены.
                    + (m.ImagePayloads?.Sum(p => p.Bytes.Length) ?? 0) / 3;
            return sum;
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
                    CompactOldToolResults(messages, request);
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
                var ask = await _llm.AskAsync(messages, llmTools, maxTok, ct).ConfigureAwait(false);
                activeMs += sw.ElapsedMilliseconds;
                _journal?.Append("llm", request.JobId, null, null,
                    ask.Error == null ? "ok" : "error", sw.ElapsedMilliseconds,
                    ask.Error?.Code, null, ask.TotalTokens,
                    ask.Error == null ? null : $"{ask.Error.Code}: {ask.Error.Message}");
                // Учёт расхода: usage из ответа; нет usage → честная оценка контекста.
                if (ask.UsageReported || ask.PromptTokens > 0 || ask.CompletionTokens > 0)
                {
                    promptTokens += ask.PromptTokens;
                    completionTokens += ask.CompletionTokens;
                }
                else if (ask.Error == null)
                {
                    estimated = true;
                    promptTokens += Estimate(messages);
                    completionTokens += Math.Max(1, request.EstimateTokensFunc != null
                        ? request.EstimateTokensFunc(
                            ToolLoopMessage.Assistant(ask.AssistantContent, null))
                        : BrainstormBuddy.Context.ContextBudgetResolver.EstimateTokens(
                            ask.AssistantContent ?? ""));
                }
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
                    var pseudo = PseudoToolCallParser.TryParse(assistantContent, specByAdapter.Keys);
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

                messages.Add(ToolLoopMessage.Assistant(assistantContent,
                    effectiveCalls.Count > 0 ? effectiveCalls : null));

                if (effectiveCalls.Count == 0)
                {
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

                foreach (var call in effectiveCalls)
                {
                    // Валидность аргументов: кривой JSON — ошибка в tool-ответ, цикл живёт.
                    var argsJson = string.IsNullOrWhiteSpace(call.ArgsJson) ? "{}" : call.ArgsJson;
                    var argsValid = IsJson(argsJson);

                    var key = Key(call.Name, argsJson);

                    if (!specByAdapter.TryGetValue(call.Name, out var spec) ||
                        !request.Servers.TryGetValue(spec.ServerId, out var server))
                    {
                        messages.Add(ToolLoopMessage.ToolResult(call.Id,
                            $"ERROR: инструмент «{call.Name}» не найден или сервер отключён."));
                        result.ToolCalls.Add(new McpToolCallSummary(call.Name, "?", call.Name,
                            false, false, 0) { Code = "TOOL_MISSING" });
                        continue;
                    }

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
                    if (!isPoll && executedRisk.ContainsKey(key))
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
                                messages.Add(ToolLoopMessage.ToolResult(call.Id,
                                    $"ERROR: инструмент «{spec.OriginalName}» сейчас недоступен " +
                                    $"({availability.Reason ?? "unavailable"}). " +
                                    "Не повторяй этот вызов, продолжай без него или сообщи пользователю."));
                                result.ToolCalls.Add(new McpToolCallSummary(spec.AdapterName, spec.ServerName,
                                    spec.OriginalName, false, true, 0) { Code = "UNAVAILABLE" });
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
                        for (var gateRound = 0; gateRound < 3; gateRound++)
                        {
                            var decision = provider.Resolve(origin, gateTool);
                            if (decision == BrainstormBuddy.Tools.BuddyPolicyDecision.Deny)
                            { deniedCode = "POLICY_DENIED"; break; }
                            if (spaceDecision == BrainstormBuddy.Tools.SpaceToolDecision.Deny)
                            { deniedCode = "space-policy-denied"; break; }
                            // Тот же приоритет, что в dispatcher: явный Allow снимает Ask,
                            // но не глобальный Deny; Confirm и недоверенный ввод требуют карточки.
                            var needApproval = !approved &&
                                ((decision == BrainstormBuddy.Tools.BuddyPolicyDecision.Ask &&
                                    spaceDecision != BrainstormBuddy.Tools.SpaceToolDecision.Allow)
                                || spaceDecision == BrainstormBuddy.Tools.SpaceToolDecision.Confirm
                                || (gateCtx.HasUntrustedInputInTurn &&
                                    BrainstormBuddy.Tools.SpaceToolPolicy.IsHighRiskTool(gateTool) &&
                                    spaceDecision != BrainstormBuddy.Tools.SpaceToolDecision.Allow));
                            if (!needApproval) break;
                            // Ask без обработчика — отказ (никаких неявных allow).
                            var handler = gateCtx.ApprovalHandler;
                            if (handler == null) { deniedCode = "APPROVAL_DENIED"; break; }
                            request.Progress?.Invoke($"Подтверждение «{spec.OriginalName}»", null, null);
                            request.ProgressEvents?.Invoke(new McpToolProgressEvent(
                                McpProgressKind.Stage, $"Подтверждение «{spec.OriginalName}»",
                                null, null, InvocationId: call.Id));
                            _journal?.AppendEvent("approval", server: spec.ServerName,
                                tool: spec.OriginalName, argsJson: argsJson, approval: "requested",
                                jobId: request.JobId, state: "requested");
                            var approvalReq = new BrainstormBuddy.Tools.BuddyApprovalRequest(
                                call.Id, origin, gateTool,
                                BrainstormBuddy.Tools.BuddyArgsSanitizer.Summarize(argsJson),
                                gateTool.RequiresConfirmation);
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
                            messages.Add(ToolLoopMessage.ToolResult(call.Id,
                                $"ERROR: вызов «{spec.OriginalName}» отклонён ({deniedCode}). " +
                                "Не повторяй это действие, продолжай без него или сообщи пользователю."));
                            result.ToolCalls.Add(new McpToolCallSummary(spec.AdapterName, spec.ServerName,
                                spec.OriginalName, false, true, 0) { Code = deniedCode });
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
                        var callTask =
                            _transport is BrainstormBuddy.Tools.Impl.BuiltinCatalogTools builtinCatalog
                                ? builtinCatalog.CallToolGatedAsync(server, spec, argsJson, progress,
                                    gateCtx, gateOrigin, gateApproved, ct)
                                : _transport.CallToolAsync(server, spec, argsJson, progress, ct);
                        callResult = await callTask.ConfigureAwait(false);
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
                    var budgetChars = IsReadLikeTool(spec) ? MaxReadToolResultChars : MaxToolResultChars;
                    if (content.Length > budgetChars)
                    {
                        // Блок 1.6/§6.3: полный результат — вне контекста на диске
                        // (McpToolResultStore + текстовый overflow-файл для
                        // file_read(offset,limit)), в контекст — срез голова+хвост
                        // + статистика и указатель, чем дочитывать.
                        var serverCut = LooksServerTruncated(content);
                        var entry = _toolResults.Save(content,
                            toolName: spec.ServerName + "." + spec.OriginalName,
                            jobId: request.JobId, serverTruncated: serverCut);
                        var overflowPath = WriteOverflowFile(call.Id, spec, content);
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
                            readMoreTool = "buddy_read_tool_result",
                            overflowPath,
                            fileReadTool = "file_read",
                            hint = serverCut
                                ? "исходный сервер сам ограничил ответ — полного текста может не быть"
                                : $"полный текст сохранён; дочитывай кусками через file_read(path=\"{overflowPath}\", offset, limit) или buddy_read_tool_result(toolResultId)",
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
                        ResultChars = callResult.Content?.Trim().Length ?? 0,
                    });
                    if (!callResult.IsError)
                        okResults.Add((spec.ServerName + "." + spec.OriginalName, content));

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
                        call.Name, argsJson, isPoll ? -2 : (int)spec.Risk, hash));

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
        sb.AppendLine("Инструменты выполнены, фактические результаты:");
        foreach (var (tool, content) in okResults)
        {
            // Тот же секрет, что маскируется в журнале, не должен попасть
            // в ответ чата (он сохраняется в истории встреч).
            var text = McpJournal.Redact((content ?? "").Trim(), secrets);
            if (text.Length > 600) text = text[..600] + "…";
            sb.Append("* ").Append(tool).Append(" → ").AppendLine(text);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Эвристика «сервер сам обрезал»: …/[truncated] в хвосте результата.</summary>
    private static bool LooksServerTruncated(string content)
    {
        var tail = content.Length > 200 ? content[^200..] : content;
        return tail.Contains("…", StringComparison.Ordinal) ||
               tail.Contains("[truncated", StringComparison.OrdinalIgnoreCase) ||
               tail.Contains("truncated", StringComparison.OrdinalIgnoreCase);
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
            McpActionRisk.Additive => BrainstormBuddy.Tools.BuddyToolRisk.Low,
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
            || n.Contains("fetch", StringComparison.OrdinalIgnoreCase);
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

    /// <summary>Полный вывод инструмента — в текстовый overflow-файл
    /// {appData}\tmp\tool-overflow\tool_{callId}_{tool}.txt: модель дочитывает
    /// кусками через file_read(offset,limit). null при ошибке записи.</summary>
    private string? WriteOverflowFile(string callId, McpToolSpec spec, string content)
    {
        try
        {
            Directory.CreateDirectory(_overflowDir);
            var safe = new string((spec.OriginalName ?? "tool")
                .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_')
                .ToArray());
            var path = Path.Combine(_overflowDir,
                $"tool_{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}_{safe}.txt");
            File.WriteAllText(path, content); // UTF-8 без BOM
            return path;
        }
        catch (Exception ex)
        {
            _journal?.AppendEvent("tools/overflow_write_error",
                argsJson: ex.Message, jobId: null, state: "error");
            return null;
        }
    }

    /// <summary>
    /// Сжатие старых tool-results при >65% окна (блок 1.6): сообщения role=tool
    /// кроме последних трёх сворачиваются в 1-строчное резюме (полный текст уже
    /// на диске — McpToolResultStore/overflow-файл); image-payload старых
    /// user-сообщений (file.view_image) заменяется текстовой пометкой — base64
    /// заново не шлём.
    /// </summary>
    private void CompactOldToolResults(List<ToolLoopMessage> messages, McpToolLoopRequest request)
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
                        "… (полный вывод уже сохранён: buddy_read_tool_result / file_read overflow)",
                };
            }
            else if (m.Role == "user" && m.ImagePayloads is { Count: > 0 })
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

    /// <summary>Приблизительная разбивка входного контекста на шаге цикла —
    /// в журнал при приближении к окну (блок 1.6).</summary>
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
                    images += im.Bytes.Length / 3; // base64 ≈ 4/3 байт → токены ~ байт/3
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
