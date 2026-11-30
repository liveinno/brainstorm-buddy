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

    /// <summary>
    /// LLM-делегат для билдера: null, если LLM недоступна (нет ключа / выключена)
    /// — билдер тогда честно уходит в fallback. Токены пишем в фоновый счётчик.
    /// </summary>
    private Func<string, CancellationToken, Task<string?>>? CreateRoutineLlm()
    {
        if (ApiKeyMissing || Config.Ui.LlmDisabled) return null;
        var api = ApiClient;
        return async (prompt, ct) =>
        {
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
    /// инструменты, а не отключает их. Без LLM — понятное сообщение.
    /// </summary>
    private async Task<string> RunRoutineIsolatedAsync(ScheduledRoutine routine, CancellationToken ct)
    {
        if (ApiKeyMissing || Config.Ui.LlmDisabled)
            return UiText.Tr("Рутина «{0}» не выполнена: LLM недоступна (нет ключа или LLM выключена).",
                "Routine '{0}' skipped: LLM unavailable (no API key or LLM disabled).")
                .Replace("{0}", routine.Name);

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
                    routine, space, routineSpec, systemPrompt, mcp!, ct).ConfigureAwait(false);
                if (answer != null) return answer;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Logger?.Warn($"Routine '{routine.Name}' tool-loop failed: {ex.Message}", "Routines");
                return UiText.Tr("Рутина «{0}»: ошибка выполнения инструментов — {1}",
                    "Routine '{0}': tool execution failed — {1}")
                    .Replace("{0}", routine.Name).Replace("{1}", ex.Message);
            }
        }

        var result = await ApiClient.AskAsync(
            routine.PromptText, systemPrompt,
            12_000,
            new List<ChatMessage>(), ct, background: true).ConfigureAwait(false);
        AccountUsage(result, background: true);
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(result?.Content)) return result!.Content;
        return result?.Error is { } err
            ? UiText.Tr("Рутина «{0}»: ошибка LLM — {1}", "Routine '{0}': LLM error — {1}")
                .Replace("{0}", routine.Name).Replace("{1}", err)
            : "";
    }

    /// <summary>
    /// Тул-цикл рутины через общий оркестратор: gate-контекст с actor
    /// BackgroundJob, scope Full (фактические границы задаёт спека политики),
    /// workspace пространства и смержённый allowlist (рутина поверх пространства,
    /// более строгий пресет выигрывает). null — typed-error/нет текста.
    /// </summary>
    private async Task<string?> RunRoutineToolLoopAsync(
        ScheduledRoutine routine, MemoryProject? space, SpaceToolPolicySpec routineSpec,
        string systemPrompt, McpChatOrchestrator mcp, CancellationToken ct)
    {
        var spaceSpec = SpaceToolPolicy.Parse(space?.ToolAllowlistJson);
        var merged = MergeToolPolicySpecs(routineSpec, spaceSpec);

        var gateContext = new BuddyToolContext
        {
            CallId = Guid.NewGuid().ToString("N"),
            Origin = new BuddyToolOrigin(BuddyToolActor.BackgroundJob),
            Scope = BuddyToolScope.Full,
            ApprovalHandler = RequestBuddyApprovalAsync,
            SpaceWorkspacePath = space?.WorkspacePath,
            SpaceToolAllowlistJson = merged.ToJson(),
            BackupRootDir = SpaceToolPolicy.DefaultBackupRoot(),
            TurnState = new BuddyToolTurnState(),
        };

        var answer = await mcp.AskWithToolsAsync(
            routine.PromptText, systemPrompt: systemPrompt,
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
        if (!string.IsNullOrWhiteSpace(answer.Text)) return answer.Text;
        if (answer.Error is { } err)
            return UiText.Tr("Рутина «{0}»: {1}", "Routine '{0}': {1}")
                .Replace("{0}", routine.Name).Replace("{1}", err.Message);
        return null;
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
        return sb.ToString();
    }

    /// <summary>
    /// Спека рутины поверх спеки пространства: более строгий пресет выигрывает
    /// (Inherit = «без ограничений»), allowlist — пересечение при заданных двух,
    /// deny/confirm/commands — объединение. Итог — один JSON для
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
            AllowedCommands = routine.AllowedCommands.Count > 0
                ? routine.AllowedCommands.ToList()
                : space.AllowedCommands.ToList(),
        };
        merged.AllowedTools = routine.AllowedTools.Count > 0 && space.AllowedTools.Count > 0
            ? routine.AllowedTools.Intersect(space.AllowedTools, StringComparer.OrdinalIgnoreCase).ToList()
            : (routine.AllowedTools.Count > 0 ? routine.AllowedTools : space.AllowedTools).ToList();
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
        long? spaceId, CancellationToken ct)
    {
        _ = spaceId;
        if (channel == RoutineDeliveryChannel.Buddy || channel == RoutineDeliveryChannel.Both)
        {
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
            }
            catch (Exception ex)
            {
                Logger?.Warn($"Routine '{routineName}' buddy delivery failed: {ex.Message}", "Routines");
            }
        }

        if (channel == RoutineDeliveryChannel.Telegram || channel == RoutineDeliveryChannel.Both)
        {
            var bot = _telegramBot;
            if (bot == null)
            {
                Logger?.Info($"Routine '{routineName}' telegram delivery skipped: bot off", "Routines");
            }
            else
            {
                try
                {
                    var sent = await bot.SendRoutineBriefAsync(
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
            }
        }
    }
}
