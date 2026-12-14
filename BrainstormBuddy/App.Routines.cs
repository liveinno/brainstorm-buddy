using System.IO;
using System.Text;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Core.Mcp.Outgoing;
using BrainstormBuddy.Memory;
using BrainstormBuddy.Memory.Spaces;
using BrainstormBuddy.Routines;
using BrainstormBuddy.Tools;

namespace BrainstormBuddy;

/// <summary>
/// Интеграция подсистемы Расписаний (BB-083 этап D, Wave 3): живой
/// <see cref="RoutineStore"/> поверх общего memory.db + фоновой
/// <see cref="RoutineSchedulerService"/> с реальными исполнителями.
/// Инициализация — <see cref="InitRoutinesSubsystem"/> (идемпотентно) после
/// публикации <see cref="_memoryStore"/> из EnsureMemoryServices; останов —
/// <see cref="DisposeRoutinesSubsystem"/> при выходе/выключении памяти.
///
/// BriefRunner собирает «Утренний бриф» через <see cref="MorningBriefBuilder"/>
/// (LLM-делегат на основной <see cref="ApiClient"/>; без ключа/выключенной LLM
/// билдер честно уходит в fallback-дайджест). IsolatedRunner выполняет
/// пользовательские рутины в изолированном фоновом контексте: системный промпт
/// = роль + playbook целевого пространства (<see cref="SpacePromptBuilder"/>);
/// при заданном <c>allowed_tools</c> запрос идёт через tool-цикл
/// (<see cref="McpChatOrchestrator.AskWithToolsAsync"/>) с политикой
/// <see cref="SpaceToolPolicy"/> (спека рутины поверх спеки пространства),
/// иначе — прямым <see cref="IApiClient.AskAsync"/>. Доставка: Buddy — тост
/// <see cref="Notifier"/> + зелёный memory-тост оверлея; Telegram — через
/// <see cref="Core.Telegram.TelegramBotService.SendRoutineBriefAsync"/>
/// активного бота. Ошибки доставки логируются и не роняют рутину.
///
/// Вкладка «Расписания» настроек связывается статическими хуками
/// <see cref="SettingsWindow.RoutineStoreProvider"/> /
/// <see cref="SettingsWindow.RunRoutineNowHandler"/> — регистрируются на живой
/// экземпляр и сбрасываются только если указывают на нас (без гонок при
/// повторной инициализации памяти).
/// </summary>
public partial class App
{
    private RoutineStore? _routineStore;
    private RoutineSchedulerService? _routineScheduler;
    private readonly object _routinesGate = new();
    // Ссылки на делегаты хуков — чтобы Dispose сбрасывал ровно свои.
    private Func<RoutineStore?>? _routineStoreProviderHook;
    private Func<long, CancellationToken, Task<RoutineRun?>>? _routineRunNowHook;
    // Живой каталог инструментов для динамического пикера вкладки «Расписания».
    private Func<IBuddyToolCatalog?>? _routineToolCatalogProviderHook;

    /// <summary>Живой стор расписаний (null — подсистема не инициализирована).</summary>
    public RoutineStore? RoutineStore => _routineStore;

    /// <summary>Живой планировщик (null — подсистема не инициализирована).</summary>
    public RoutineSchedulerService? RoutineScheduler => _routineScheduler;

    /// <summary>
    /// Идемпотентный запуск подсистемы расписаний. Вызывается после публикации
    /// <see cref="_memoryStore"/> (память обязательна — без неё рутины не
    /// стартуют). Повторный вызов при живом планировщике — no-op.
    /// </summary>
    internal void InitRoutinesSubsystem()
    {
        lock (_routinesGate)
        {
            if (_routineScheduler != null) return;
            var memory = _memoryStore;
            if (memory == null) return;

            RoutineStore store;
            try
            {
                store = new RoutineStore(Path.Combine(AppDataDir, "memory.db"), Logger);
            }
            catch (Exception ex)
            {
                Logger?.Warn($"Routines init failed: {ex.Message}", "Routines");
                return;
            }
            try
            {
                // Сидинг «Утреннего брифа» (идемпотентен): синхронные
                // SQLite-операции внутри, await'ы завершаются синхронно —
                // безопасно и с UI-потока, и с фонового EnsureMemoryServices.
                store.EnsureDefaultMorningBriefAsync(enabledByDefault: false)
                    .GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Logger?.Warn($"Routines seed failed: {ex.Message}", "Routines");
                try { store.Dispose(); } catch { /* sqlite dispose best-effort */ }
                return;
            }

            RoutineSchedulerService scheduler;
            try
            {
                scheduler = new RoutineSchedulerService(store, memory, Logger)
                {
                    BriefRunner = BuildMorningBriefRunner(memory),
                    IsolatedRunner = RunRoutineIsolatedAsync,
                    ReadPaidSearchUsage = ReadRoutinePaidSearchUsage,
                    Deliver = DeliverRoutineResultAsync,
                };
            }
            catch (Exception ex)
            {
                Logger?.Warn($"Routines scheduler init failed: {ex.Message}", "Routines");
                try { store.Dispose(); } catch { /* best-effort */ }
                return;
            }

            _routineStore = store;
            _routineScheduler = scheduler;

            // Хуки вкладки «Расписания»: стор + «Запустить сейчас».
            _routineStoreProviderHook = () => _routineStore;
            _routineRunNowHook = RunRoutineNowCoreAsync;

            // Динамический пикер инструментов редактора: живой каталог App
            // (резолвится на момент открытия вкладки — после RegisterBuddyToolImpls
            // включает browser/file_grep/settings_* и новые регистрации).
            _routineToolCatalogProviderHook = () => _toolCatalog;
            SettingsWindow.RoutineToolCatalogProvider = _routineToolCatalogProviderHook;
            SettingsWindow.RoutineStoreProvider = _routineStoreProviderHook;
            SettingsWindow.RunRoutineNowHandler = _routineRunNowHook;

            try { scheduler.Start(); }
            catch (Exception ex) { Logger?.Warn($"Routines scheduler start failed: {ex.Message}", "Routines"); }
            Logger?.Info("Routines subsystem started (scheduler tick "
                + $"{scheduler.TickInterval.TotalSeconds:0}s)", "Routines");
        }
    }

    /// <summary>
    /// Останов и освобождение подсистемы: сброс хуков (только своих), Stop +
    /// Dispose планировщика и стора — в фоне, чтобы тикающий ран не дёргал
    /// поток выхода. Идемпотентно.
    /// </summary>
    internal void DisposeRoutinesSubsystem()
    {
        RoutineSchedulerService? scheduler;
        RoutineStore? store;
        lock (_routinesGate)
        {
            if (ReferenceEquals(SettingsWindow.RoutineStoreProvider, _routineStoreProviderHook))
                SettingsWindow.RoutineStoreProvider = null;
            if (ReferenceEquals(SettingsWindow.RunRoutineNowHandler, _routineRunNowHook))
                SettingsWindow.RunRoutineNowHandler = null;
            if (ReferenceEquals(SettingsWindow.RoutineToolCatalogProvider, _routineToolCatalogProviderHook))
                SettingsWindow.RoutineToolCatalogProvider = null;
            _routineToolCatalogProviderHook = null;
            _routineStoreProviderHook = null;
            _routineRunNowHook = null;

            scheduler = _routineScheduler;
            store = _routineStore;
            _routineScheduler = null;
            _routineStore = null;
        }

        if (scheduler == null && store == null) return;
        _ = Task.Run(() =>
        {
            if (scheduler != null)
            {
                try { scheduler.StopAsync().GetAwaiter().GetResult(); }
                catch (Exception ex) { Logger?.Debug($"Routine scheduler stop: {ex.Message}", "Routines"); }
                try { scheduler.Dispose(); }
                catch (Exception ex) { Logger?.Debug($"Routine scheduler dispose: {ex.Message}", "Routines"); }
            }
            if (store != null)
            {
                try { store.Dispose(); }
                catch (Exception ex) { Logger?.Debug($"Routine store dispose: {ex.Message}", "Routines"); }
            }
        });
    }

    /// <summary>«Запустить сейчас» из вкладки настроек → RunNowAsync живого планировщика.</summary>
    private Task<RoutineRun?> RunRoutineNowCoreAsync(long routineId, CancellationToken ct)
    {
        var scheduler = _routineScheduler;
        if (scheduler == null) return Task.FromResult<RoutineRun?>(null);
        return scheduler.RunNowAsync(routineId, ct);
    }


    /// <summary>
    /// BriefRunner: «Утренний бриф» через <see cref="MorningBriefBuilder"/> поверх
    /// общего стора. LLM-делегат — основной ApiClient; без ключа/при выключенной
    /// LLM передаём null и билдер сам собирает fallback-дайджест.
    /// </summary>
    private Func<ScheduledRoutine, CancellationToken, Task<MorningBriefResult>> BuildMorningBriefRunner(
        IMemoryStore memory)
    {
        var llm = CreateRoutineLlm();
        var builder = new MorningBriefBuilder(memory, llm);
        return (_, ct) => builder.BuildAsync(ct);
    }
    /// <summary>Состояние LLM-шлюза рутин — вычисляется ЖИВО из текущего
    /// Config.Api (а не из стартового снапшота ApiKeyMissing): ключ,
    /// введённый после старта, провайдер без авторизации и codex-refresh
    /// учитываются корректно — чинит «missing key при рабочем чате».</summary>
    private enum RoutineLlmGate { Ready, LlmDisabled, LlmPaused, MissingKey, MissingModel, MissingEndpoint }

    private RoutineLlmGate ProbeRoutineLlmGate()
    {
        if (Config.Ui.LlmDisabled) return RoutineLlmGate.LlmDisabled;
        if (IsLlmPaused) return RoutineLlmGate.LlmPaused;
        var api = Config.Api;
        if (string.IsNullOrWhiteSpace(ChatProviderSwitcher.EffectiveBaseUrl(api)))
            return RoutineLlmGate.MissingEndpoint;
        var profile = LlmProviderRegistry.Resolve(api);
        // Use the same active provider credentials as the main chat.
        if ((profile?.AuthKind ?? "bearer") != "none"
            && string.IsNullOrWhiteSpace(api.ApiKey))
            return RoutineLlmGate.MissingKey;
        if (string.IsNullOrWhiteSpace(api.ChatModel))
            return RoutineLlmGate.MissingModel;
        return RoutineLlmGate.Ready;
    }

    private string RoutineLlmGateReason(RoutineLlmGate gate)
    {
        var providerName = LlmProviderRegistry.Resolve(Config.Api)?.Name ?? Config.Api.ProviderId;
        return gate switch
        {
            RoutineLlmGate.LlmDisabled => UiText.Tr(
                "LLM выключена (режим «только транскрибация») — рутина не выполнялась.",
                "LLM is off (transcribe-only mode) — the routine did not run."),
            RoutineLlmGate.LlmPaused => UiText.Tr(
                "LLM на паузе (Ctrl+Shift+Y) — рутина не выполнялась.",
                "LLM is paused (Ctrl+Shift+Y) — the routine did not run."),
            RoutineLlmGate.MissingKey => UiText.Tr(
                "Нет API-ключа для провайдера {0} — укажите ключ в настройках.",
                "No API key for provider {0} — set it in settings.").Replace("{0}", providerName),
            RoutineLlmGate.MissingModel => UiText.Tr(
                "Не выбрана модель для провайдера {0}.",
                "No model selected for provider {0}.").Replace("{0}", providerName),
            _ => UiText.Tr(
                "Не настроен адрес LLM-провайдера {0}.",
                "Provider endpoint {0} is not configured.").Replace("{0}", providerName),
        };
    }

    /// <summary>
    /// LLM-делегат для билдера: гейт решается на момент вызова (живой конфиг);
    /// недоступная LLM бросает причину — билдер честно уходит в fallback-дайджест
    /// с текстом причины в error. Токены пишем в фоновый счётчик.
    /// </summary>
    private Func<string, CancellationToken, Task<string?>>? CreateRoutineLlm()
    {
        var api = ApiClient;
        return async (prompt, ct) =>
        {
            var gate = ProbeRoutineLlmGate();
            if (api == null) throw new InvalidOperationException("LLM-клиент не инициализирован");
            if (gate != RoutineLlmGate.Ready)
                throw new InvalidOperationException(RoutineLlmGateReason(gate));
            var res = await api.AskAsync(
                "Составь утренний бриф по фактам.", prompt, 1200,
                new List<ChatMessage>(), ct, background: true)
                .ConfigureAwait(false);
            AccountUsage(res, background: true);
            return res?.Content ?? "";
        };
    }

    /// <summary>
    /// IsolatedRunner: пользовательская рутина в изолированном фоновом контексте.
    /// Системный промпт = роль фоновой задачи + playbook целевого пространства
    /// (<see cref="ScheduledRoutine.SpaceId"/>) + запрет мешать живому чату.
    /// При настроенном tool-контуре — запрос через tool-цикл с политикой
    /// пространства (спека рутины поверх спеки пространства). Inherit наследует
    /// инструменты, а не отключает их. Гейт LLM (выключена/пауза/нет ключа/
    /// модели) → <see cref="RoutineRunResult.Blocked"/>; сбой провайдера/
    /// инструментов → Error; телеметрия (инструменты/токены) — в runContext.
    /// </summary>
    private async Task<string> RunRoutineIsolatedAsync(
        ScheduledRoutine routine, RoutineRunContext runContext, CancellationToken ct)
    {
        var gate = ProbeRoutineLlmGate();
        if (gate != RoutineLlmGate.Ready)
        {
            var reason = RoutineLlmGateReason(gate);
            Logger?.Info($"Routine '{routine.Name}' blocked: {gate}", "Routines");
            runContext.ReportBlocked(reason);
            return "";
        }

        MemoryProject? space = null;
        var memory = _memoryStore;
        if (routine.SpaceId.HasValue && memory != null)
        {
            try { space = await memory.GetProjectByIdAsync(routine.SpaceId.Value, ct).ConfigureAwait(false); }
            catch (Exception ex) { Logger?.Debug($"Routine space lookup: {ex.Message}", "Routines"); }
        }

        var systemPrompt = BuildRoutineSystemPrompt(routine, space);
        // Дедуп-контракт экрана 08: список «уже прислано» из routine_seen_items +
        // антиспам-правило 1–2 сообщения + маркер NO_NEW_ITEMS. SQLite-синхронные
        // операции внутри — await завершается синхронно (паттерн сидинга выше).
        var sched = _routineScheduler;
        if (sched != null)
        {
            try
            {
                systemPrompt += "\n\n" + sched
                    .BuildRoutineSystemPromptAsync(routine, ct: ct).GetAwaiter().GetResult();
            }
            catch (Exception ex) { Logger?.Debug($"Routine dedup prompt: {ex.Message}", "Routines"); }
        }
        var routineSpec = SpaceToolPolicy.Parse(routine.AllowedToolsJson);
        var mcp = McpChat;
        var toolReady = _toolDispatcher != null && _toolCatalog != null && mcp != null;

        if (toolReady)
        {
            try
            {
                var answer = await RunRoutineToolLoopAsync(
                    routine, runContext, space, routineSpec, systemPrompt, mcp!, ct).ConfigureAwait(false);
                if (answer != null) return answer;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Logger?.Warn($"Routine '{routine.Name}' tool-loop failed: {ex.Message}", "Routines");
                runContext.ReportFailure(UiText.Tr(
                    "ошибка выполнения инструментов — {0}",
                    "tool execution failed — {0}").Replace("{0}", ex.Message));
                return "";
            }
        }

        var result = await ApiClient.AskAsync(
            routine.PromptText, systemPrompt,
            12_000,
            new List<ChatMessage>(), ct, background: true).ConfigureAwait(false);
        AccountUsage(result, background: true);
        if (result?.UsageReported == true)
            runContext.RecordUsage(result.PromptTokens, result.CompletionTokens);
        ct.ThrowIfCancellationRequested();
        if (result?.Error is { } err)
        {
            runContext.ReportFailure(UiText.Tr("Ошибка LLM: ", "LLM error: ") + err);
            return result.Content ?? "";
        }
        if (!string.IsNullOrWhiteSpace(result?.Content)) return result.Content;
        runContext.ReportFailure(UiText.Tr("LLM не вернула результат.", "The LLM returned no result."));
        return "";
    }

    private static string RoutineToolCallStatus(McpToolCallSummary c) =>
        c.Denied ? "denied"
        : c.Success ? "ok"
        : c.Uncertain ? "uncertain"
        : "error";

    /// <summary>
    /// Тул-цикл рутины через общий оркестратор: gate-контекст с actor
    /// BackgroundJob, scope Full (фактические границы задаёт спека политики),
    /// workspace пространства и смержённый allowlist (рутина поверх пространства,
    /// более строгий пресет выигрывает). null — typed-error/нет текста.
    /// </summary>
    private async Task<string?> RunRoutineToolLoopAsync(
        ScheduledRoutine routine, RoutineRunContext runContext, MemoryProject? space, SpaceToolPolicySpec routineSpec,
        string systemPrompt, McpChatOrchestrator mcp, CancellationToken ct)
    {
        var spaceSpec = SpaceToolPolicy.Parse(space?.ToolAllowlistJson);
        var merged = MergeToolPolicySpecs(routineSpec, spaceSpec);
        // Don't authorize a paid request when the routine's space could not be resolved.
        var store = routine.SpaceId == null || space?.Id == routine.SpaceId ? _routineStore : null;
        var canUseSavedConsent = store != null && !runContext.AgentInitiated && routine.PaidSearch.CanSpend;
        var approval = canUseSavedConsent ? routine.PaidSearchApproval : null;

        var gateContext = new BuddyToolContext
        {
            CallId = Guid.NewGuid().ToString("N"),
            Origin = new BuddyToolOrigin(BuddyToolActor.BackgroundJob),
            Scope = BuddyToolScope.Full,
            ApprovalHandler = RequestBuddyApprovalAsync,
            PolicySpaceId = routine.SpaceId,
            SpaceWorkspacePath = routine.SpaceId == null || space != null
                ? WorkspaceForThread(space, "routine-" + runContext.RoutineId) : null,
            SpaceToolAllowlistJson = merged.ToJson(),
            BackupRootDir = SpaceToolPolicy.DefaultBackupRoot(),
            TurnState = new BuddyToolTurnState
            {
                RoutineId = runContext.RoutineId,
                PaidSearchRootTaskId = runContext.RootTaskId,
                RoutinePaidSearchIntent = canUseSavedConsent ? approval?.Query ?? routine.PromptText : null,
                RoutinePaidSearchApproval = approval,
                SearchChoice = approval?.SearchChoice ?? new(),
                ReadRoutinePaidSearchSettings = !canUseSavedConsent ? null :
                    token => ReadRoutinePaidSearchForDispatchAsync(store!, routine, runContext, token),
            },
        };

        var question = routine.PromptText;
        if (approval != null)
        {
            // The topic selector reads the question, not the system prompt, to declare web_search.
            question = $"Scheduled web search query (verbatim):\n{approval.Query}\n\nRoutine task:\n{question}";
            systemPrompt += "\nCall web_search before reading external content. Copy the saved web search query verbatim. " +
                "Do not add terms, change the source or request another page. Report any denial. Do not say a denied search ran.";
        }
        var answer = await mcp.AskWithToolsAsync(
            question, systemPrompt: systemPrompt,
            maxSteps: Math.Max(1, routine.MaxSteps),
            maxTokens: 12_000,
            mode: "normal",
            // Фоновые рутины не наследуют интерактивный Chat-бюджет
            // (MaxSteps=12 там — защита от бесконечного перебора в чате):
            // пределы рутины — только её собственные max_steps/timeout_sec.
            baseBudget: McpTaskBudget.None,
            gateContext: gateContext,
            policyProvider: _toolPolicyProvider,
            ct: ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (answer == null || answer.RequiresFallback) return null;
        AccountUsage(new AskResult(answer.Text ?? "", answer.PromptTokens,
            answer.CompletionTokens, answer.PromptTokens + answer.CompletionTokens)
            { UsageReported = !answer.Estimated }, background: true);
        // Журнал прогона: имена+статусы инструментов (без аргументов — приватность)
        // и фактический usage токенов (null у оценки — «не сообщён», а не «0»).
        if (answer.ToolCalls is { Count: > 0 } calls)
            foreach (var c in calls)
                runContext.RecordToolUse(c.ToolName, RoutineToolCallStatus(c));
        if (!answer.Estimated)
            runContext.RecordUsage(answer.PromptTokens, answer.CompletionTokens);
        if (answer.Error is { } err)
            runContext.ReportFailure(err.Message);
        else if (TerminalRoutineStopReason(answer.StopReason) is { } stopErr)
        {
            // Пауза/выключение — «остановлено», исчерпанные лимиты/бюджет и
            // прочие терминалы — Error; текст ниже остаётся частичным результатом.
            if (answer.StopReason is McpLoopStopReason.LlmPaused
                or McpLoopStopReason.LlmMcpDisabled)
                runContext.ReportBlocked(stopErr);
            else
                runContext.ReportFailure(stopErr);
        }
        else if (answer.StopReason == McpLoopStopReason.Cancelled)
            runContext.ReportFailure(UiText.Tr("Запрос отменён.", "The request was cancelled."));
        else if (string.IsNullOrWhiteSpace(answer.Text))
            runContext.ReportFailure(UiText.Tr("LLM не вернула результат.", "The LLM returned no result."));
        return answer.Text ?? "";
    }

    /// <summary>Причина терминального завершения tool-цикла для журнала
    /// (null — нормальный финал/отмена — отмену бросает ct выше).</summary>
    private static string? TerminalRoutineStopReason(McpLoopStopReason reason) => reason switch
    {
        McpLoopStopReason.FinalText or McpLoopStopReason.Cancelled => null,
        McpLoopStopReason.LlmPaused => UiText.Tr("LLM на паузе", "LLM is paused"),
        McpLoopStopReason.LlmMcpDisabled => UiText.Tr("LLM/MCP выключены", "LLM/MCP are disabled"),
        McpLoopStopReason.Paused => UiText.Tr("прогон приостановлен", "run paused"),
        McpLoopStopReason.MaxSteps => UiText.Tr("исчерпан лимит шагов", "step limit exhausted"),
        McpLoopStopReason.NoProgress => UiText.Tr("цикл без прогресса", "loop stalled without progress"),
        McpLoopStopReason.BudgetExceeded or McpLoopStopReason.BudgetExhausted
            or McpLoopStopReason.TimeExhausted =>
            UiText.Tr("исчерпан бюджет/время прогона", "run budget/time exhausted"),
        _ => UiText.Tr("tool-цикл завершился без ответа", "tool loop ended without an answer"),
    };

    private async Task<RoutinePaidSearchSettings> ReadRoutinePaidSearchForDispatchAsync(RoutineStore store,
        ScheduledRoutine routine, RoutineRunContext runContext, CancellationToken ct)
    {
        var saved = await store.ReadPaidSearchSettingsForRunAsync(routine, runContext, ct).ConfigureAwait(false);
        if (!saved.CanSpend || routine.PaidSearchApproval == null)
            return saved; // The editor-approved flow keeps its existing intent and approval rules.
        if (store != _routineStore) return default;
        var memory = _memoryStore;
        var space = routine.SpaceId is { } id && memory != null
            ? await memory.GetProjectByIdAsync(id, ct).ConfigureAwait(false) : null;
        return RoutinePaidSearchToolAllowed(routine, space) ? saved : default;
    }

    private bool RoutinePaidSearchToolAllowed(ScheduledRoutine routine, MemoryProject? space)
    {
        if (routine.SpaceId != space?.Id || space?.Archived == true || _toolPolicyProvider == null ||
            _toolCatalog == null || !_toolCatalog.TryGet("web.search", out var tool) || tool == null)
            return false;
        var routineSpec = SpaceToolPolicy.Parse(routine.AllowedToolsJson);
        var spaceSpec = SpaceToolPolicy.Parse(space?.ToolAllowlistJson);
        if (routineSpec.ParseError != null || spaceSpec.ParseError != null) return false;
        return RoutinePaidSearchGrant.AllowsWebTool(_toolPolicyProvider, tool, MergeToolPolicySpecs(routineSpec, spaceSpec));
    }

    private RoutinePaidSearchUsage ReadRoutinePaidSearchUsage(RoutineRunContext run)
    {
        var usage = XmlStockSearchLedger.GetRootUsage(run.RootTaskId);
        return new(usage.Attempts, usage.ChargedRubles, usage.UnknownRubles, usage.CacheHits);
    }

    /// <summary>Системный промпт изолированной рутины: роль + playbook пространства + границы.</summary>
    private static string BuildRoutineSystemPrompt(ScheduledRoutine routine, MemoryProject? space)
    {
        var sb = new StringBuilder(2048);
        sb.Append("Ты — фоновый агент BrainstormBuddy, выполняющий запланированную задачу «")
          .Append(routine.Name).Append("».");
        if (space != null)
            sb.Append(" Пространство: «").Append(space.Name).Append("».");
        var spaceContext = SpacePromptBuilder.BuildSpaceContext(space, null);
        if (spaceContext.Length > 0)
            sb.Append("\n\n").Append(spaceContext);
        sb.Append("\n\nПравила: задача выполняется в фоне и НЕ должна мешать живому чату/созвону — "
            + "не задавай вопросов, не проси уточнений; при нехватке данных честно опиши "
            + "ограничение. Отвечай кратко и структурированно в Markdown — результат уйдёт "
            + "в тред пространства и канал доставки рутины.");
        if (routine.DeliveryChannel is RoutineDeliveryChannel.Telegram or RoutineDeliveryChannel.Both)
            sb.Append(" Планировщик сам доставит финальный текст в Telegram. Не отправляй копию через telegram_send_message.");
        return sb.ToString();
    }

    /// <summary>
    /// Выбор рутины ограничивает набор инструментов, но не создаёт исключений
    /// для недоверенного содержимого. Явные исключения берутся только из пространства.
    /// <see cref="BuddyToolContext.SpaceToolAllowlistJson"/>.
    /// </summary>
    private static SpaceToolPolicySpec MergeToolPolicySpecs(
        SpaceToolPolicySpec routine, SpaceToolPolicySpec space)
    {
        var merged = new SpaceToolPolicySpec
        {
            Preset = StricterPreset(routine.Preset, space.Preset),
            DeniedTools = routine.DeniedTools.Union(space.DeniedTools).ToList(),
            ConfirmTools = routine.ConfirmTools.Union(space.ConfirmTools).ToList(),
            AllowedCommands = space.AllowedCommands.Count == 0 ? routine.AllowedCommands.ToList()
                : routine.AllowedCommands.Count == 0 ? space.AllowedCommands.ToList()
                : routine.AllowedCommands.Intersect(space.AllowedCommands, StringComparer.OrdinalIgnoreCase).ToList(),
            ScopedTools = routine.AllowedTools.ToList(),
            AllowedTools = space.AllowedTools.ToList(),
        };
        if (routine.AllowedCommands.Count > 0 && space.AllowedCommands.Count > 0 && merged.AllowedCommands.Count == 0)
            merged.ConfirmTools.Add("os.command");
        return merged;

        static SpaceToolPreset StricterPreset(SpaceToolPreset a, SpaceToolPreset b)
        {
            if (a == SpaceToolPreset.Inherit) return b;
            if (b == SpaceToolPreset.Inherit) return a;
            return (SpaceToolPreset)Math.Min((int)a, (int)b);
        }
    }

    // ---------------- доставка ----------------

    /// <summary>
    /// Deliver: Buddy — balloon-тост + зелёный memory-тост оверлея (мягко, без
    /// карточек); Telegram — активному админ-чату через живого бота. Ошибки
    /// канала логируются и не роняют запуск.
    /// </summary>
    private async Task DeliverRoutineResultAsync(
        string routineName, string outputText, RoutineDeliveryChannel channel,
        long? spaceId, RoutineRunContext runContext, CancellationToken ct)
    {
        _ = spaceId;
        if (channel == RoutineDeliveryChannel.Buddy || channel == RoutineDeliveryChannel.Both)
        {
            var buddyOk = false;
            try
            {
                var body = outputText.Length <= 0 ? ""
                    : outputText.Length > 240 ? outputText[..240] + "…" : outputText;
                Notifier?.ShowInfo(
                    UiText.Tr("Рутина: {0}", "Routine: {0}").Replace("{0}", routineName),
                    body);
                var overlay = _overlay;
                if (overlay != null)
                {
                    try
                    {
                        await Dispatcher.InvokeAsync(() =>
                            overlay.ShowMemoryToast(routineName, body.Length > 160
                                ? body[..160] + "…" : body));
                    }
                    catch (Exception ex) { Logger?.Debug($"Routine overlay toast: {ex.Message}", "Routines"); }
                }
                Logger?.Info($"Routine '{routineName}' delivered to Buddy", "Routines");
                buddyOk = true;
            }
            catch (Exception ex)
            {
                Logger?.Warn($"Routine '{routineName}' buddy delivery failed: {ex.Message}", "Routines");
            }
            runContext.RecordDelivery("buddy", buddyOk ? "ok" : "failed");
        }

        if (channel == RoutineDeliveryChannel.Telegram || channel == RoutineDeliveryChannel.Both)
        {
            var bot = _telegramBot;
            if (bot == null)
            {
                Logger?.Info($"Routine '{routineName}' telegram delivery skipped: bot off", "Routines");
                runContext.RecordDelivery("telegram", "off");
            }
            else
            {
                var sent = false;
                try
                {
                    sent = await bot.SendRoutineBriefAsync(
                        UiText.Tr("Рутина: {0}", "Routine: {0}").Replace("{0}", routineName),
                        outputText, ct).ConfigureAwait(false);
                    if (!sent)
                        Logger?.Warn($"Routine '{routineName}' telegram delivery failed (no admin chat)", "Routines");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    Logger?.Warn($"Routine '{routineName}' telegram delivery failed: {ex.Message}", "Routines");
                }
                runContext.RecordDelivery("telegram", sent ? "ok" : "failed");
            }
        }
    }
}
