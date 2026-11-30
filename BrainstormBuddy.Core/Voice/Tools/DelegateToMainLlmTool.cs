using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Tools;

namespace BrainstormBuddy.Voice.Tools;

/// <summary>
/// <c>delegate_to_main_llm</c> — фоновое поручение основной LLM главного окна
/// (TZ §4.3). Возвращает Omni мгновенный ack <c>{ status:"accepted", job_id }</c>
/// (&lt; 5 мс), чтобы голосовой разговор шёл без паузы. Реальная работа выполняется
/// через <see cref="IVoiceBrainBridge"/>; по завершении результат уходит обратно
/// в активный протокол через <see cref="VoiceToolContext.SubmitAsyncFollowUp"/>
/// с <c>NonBlocking=true</c> и <c>IsDeferredFollowUp=true</c> (Gemini — повторный
/// <c>toolResponse</c> со <c>scheduling:"WHEN_IDLE"</c>, OpenAI — новое
/// system-сообщение conversation + <c>response.create</c>, который при живом
/// ответе (с <c>response.created</c>, а не с первой аудио-дельты) откладывается
/// до его <c>response.done</c>: повторный <c>function_call_output</c> по уже
/// закрытому ack-ом call_id шлюз отклоняет <c>unknown_call_id</c>, а create
/// на занятую сессию — <c>conversation_already_has_active_response</c>).
/// Длинная джоба (скан/запись памяти) НЕ ждётся ни ExecuteAsync, ни
/// транспортом: реальная задержка живёт только между ack и follow-up.
/// BB-079: инструмент живёт в общем каталоге (группа BuddyWindow, риск Low) —
/// голосовой фасад IVoiceTool и Buddy-фасад IBuddyTool оба идут через один
/// enqueue-контур; структурный origin/call_id вызвавшего tool-call пробрасывается
/// в <see cref="VoiceDelegationRequest"/> без разбора текста.
/// </summary>
public sealed class DelegateToMainLlmTool : IVoiceTool, IBuddyTool
{
    private readonly IVoiceBrainBridge _bridge;

    // BB-079: схема общая для обеих фасадов (реестр клонирует её при
    // сериализации деклараций — совместное владение безопасно).
    private static readonly JsonObject Schema = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["task"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Что нужно найти, проверить или сгенерировать.",
            },
            ["scope"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray(
                    "current_meeting",
                    "memory_and_past_meetings",
                    "attachments",
                    "mcp",
                    "full_auto"),
                ["description"] = "Область поиска/контекста для основной LLM.",
            },
            ["output_mode"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray(
                    "voice_brief_and_chat_full",
                    "chat_artifact_only",
                    "voice_brief_only"),
                ["description"] = "Куда выводить результат: голос+чат, только чат, только голос.",
            },
        },
        ["required"] = new JsonArray("task"),
    };

    public DelegateToMainLlmTool(IVoiceBrainBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
    }

    /// <summary>Имя function-call (единственный диспатчируемый id прямой
    /// регистрации в VoiceToolRegistry — ToolId голосовой команды).</summary>
    /// <summary>Текст описания (общий для IVoiceTool и Buddy-фасада).</summary>
    private const string DescriptionText = "Делегирует задачу основной LLM главного окна в фоне. У основной " +
            "модели ВСЕ инструменты (полный набор desktop_*/browser_*/file_*/os_*/web_*/memory_*) и ПОЛНАЯ " +
            "история основного чата — передавай ей всё, чего нет в твоих объявленных инструментах, и любые " +
            "сложные многошаговые сценарии (окна, приложения, файлы, документы, память, MCP, длинный ответ). " +
            "ПРАВИЛО: не отвечай «не могу/нет доступа», пока не исчерпал свои инструменты и эту делегацию. " +
            "Возвращает мгновенное подтверждение; итог придёт отдельным уведомлением.";

    public static string ToolName => "delegate_to_main_llm";

    public string Name => ToolName;

    /// <summary>Дескриптор без живого bridge — для валидации настроек
    /// (схема аргументов/StableId), экземпляр не нужен.</summary>
    public static BuddyToolDescriptor CreateDescriptor() => new(
        StableId: "buddy.delegate_to_main_llm",
        Name: ToolName,
        Description: DescriptionText,
        Group: BuddyToolGroup.BuddyWindow,
        Risk: BuddyToolRisk.Low,
        ParametersJsonSchema: (JsonObject)Schema.DeepClone(),
        SupportsAsyncFollowUp: true);

    public string Description => DescriptionText;

    public JsonObject ParametersJsonSchema => Schema;

    public VoiceToolExecutionMode ExecutionMode => VoiceToolExecutionMode.AsyncBackgroundWithFollowUp;

    // ── IVoiceTool ──────────────────────────────────────────────────────

    public Task<VoiceToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        VoiceToolContext context,
        CancellationToken ct)
        => Task.FromResult(ExecuteCore(arguments, context));

    // ── IBuddyTool ──────────────────────────────────────────────────────

    // BB-079: группа BuddyWindow (действие самого Buddy, не внешний сервис);
    // вызов делегации дополнительно гейтится политикой Voice-актора.
    public BuddyToolDescriptor Descriptor => CreateDescriptor();

    public Task<BuddyToolAvailability> CheckAvailabilityAsync(
        BuddyToolContext context,
        CancellationToken ct)
        => Task.FromResult(BuddyToolAvailability.Ok);

    public Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments,
        BuddyToolContext context,
        CancellationToken ct)
    {
        // Buddy-вызов идёт тем же enqueue-контуром; обратный follow-up
        // маппится на BuddyToolResult (dispatcher привязывает его к вызову
        // по CallId контекста — отдельный id тут не нужен).
        var voiceContext = new VoiceToolContext
        {
            CallId = context.CallId,
            MeetingKey = context.MeetingKey,
            MemoryMeetingId = context.MemoryMeetingId,
            SubmitAsyncFollowUp = context.SubmitFollowUp is { } followUp
                ? r => followUp(new BuddyToolResult(
                    r.IsError ? BuddyToolResultKind.ExecutorError : BuddyToolResultKind.Success,
                    Output: r.Output,
                    UserMessage: r.IsError ? r.Output["message"]?.GetValue<string>() : null,
                    FollowUpHint: r.FollowUpSpeechHint))
                : null,
            SetBackgroundWorkActive = context.SetBackgroundWorkActive,
            Origin = context.Origin,
            Scope = context.Scope,
            ApprovalHandler = context.ApprovalHandler,
        };

        var result = ExecuteCore(arguments, voiceContext);
        var payload = result.ImmediatePayload.DeepClone() as JsonObject ?? new JsonObject();
        return Task.FromResult(new BuddyToolResult(
            result.IsError ? BuddyToolResultKind.ExecutorError : BuddyToolResultKind.Success,
            Output: payload,
            UserMessage: result.IsError ? payload["message"]?.GetValue<string>() : null,
            // Делегация — всегда deferred: ack сразу, финал через follow-up.
            DeferredFollowUp: !result.IsError,
            FollowUpHint: result.FollowUpSpeechHint));
    }

    // ── Общий enqueue-контур ────────────────────────────────────────────

    private VoiceToolExecutionResult ExecuteCore(JsonElement arguments, VoiceToolContext context)
    {
        var task = arguments.TryGetProperty("task", out var taskEl) &&
                   taskEl.ValueKind == JsonValueKind.String
            ? taskEl.GetString()
            : null;

        if (string.IsNullOrWhiteSpace(task))
        {
            return new VoiceToolExecutionResult(
                new JsonObject
                {
                    ["error"] = "invalid_arguments",
                    ["message"] = "Required parameter 'task' is missing or empty.",
                },
                IsError: true);
        }

        var scope = ParseScope(arguments);
        var outputMode = ParseOutputMode(arguments);

        string jobId;
        // Индикатор взводим ДО enqueue, а не после: джоба может завершиться
        // внутри EnqueueDelegation ещё до возврата (мгновенный отказ/кэш), тогда
        // её ack-путь обнулит счётчик, а поздний Set(true) оставил бы индикатор
        // гореть при ActiveJobCount == 0 навсегда.
        try { context.SetBackgroundWorkActive?.Invoke(true); }
        catch { /* слушатель индикатора не должен ломать вызов инструмента */ }

        try
        {
            // BB-079: CallId вызвавшего tool-call и его scope уезжают
            // структурно — host собирает из них BuddyToolOrigin{Actor=
            // Delegation, ParentActor=Voice, CallId} и intersection-scope
            // для дочерних вызовов (текстовый префикс убран).
            jobId = _bridge.EnqueueDelegation(
                task,
                scope,
                outputMode,
                context.MeetingKey,
                onCompletedAsync: done => OnDelegationDoneAsync(context, done),
                originCallId: context.CallId,
                toolScope: context.Scope);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Отказ очереди: фоновой работы не появилось — гасим индикатор
            // по фактическому остатку (другие джобы могли успеть стартовать).
            try { context.SetBackgroundWorkActive?.Invoke(_bridge.ActiveJobCount > 0); }
            catch { /* UI/контроллер мог уже отписаться — не критично */ }

            return new VoiceToolExecutionResult(
                new JsonObject
                {
                    ["error"] = "delegation_rejected",
                    ["message"] = ex.Message,
                },
                IsError: true);
        }


        return new VoiceToolExecutionResult(
            new JsonObject
            {
                ["status"] = "accepted",
                ["job_id"] = jobId,
                ["message"] = "Задача передана основной LLM в фоне. Продолжай разговор — итог придёт отдельным уведомлением.",
            },
            FollowUpSpeechHint: "Коротко подтверди, что взял задачу в работу, и продолжай разговор, не дожидаясь результата.");
    }

    /// <summary>
    /// Завершение фоновой джобы: гасим индикатор по фактическому остатку работы
    /// и отправляем сводку обратно в голосовую сессию как неблокирующее
    /// follow-up-уведомление по тому же вызову.
    /// </summary>
    private Task OnDelegationDoneAsync(VoiceToolContext context, VoiceDelegationCompleted done)
    {
        try { context.SetBackgroundWorkActive?.Invoke(_bridge.ActiveJobCount > 0); }
        catch { /* UI/контроллер мог уже отписаться — не критично */ }

        var payload = new JsonObject
        {
            ["status"] = done.Success ? "done" : "error",
            ["job_id"] = done.JobId,
            ["voice_brief"] = done.VoiceBrief,
        };
        if (!done.Success)
            payload["error"] = done.Error ?? "unknown";

        var hint = !done.Success
            ? "Сообщи пользователю коротко, что фоновое поручение не удалось, без технических деталей."
            : string.IsNullOrWhiteSpace(done.VoiceBrief)
                // ChatArtifactOnly: голосовой бриф намеренно пуст — без явной
                // подсказки Omni импровизирует или «глотает» уведомление.
                ? "Коротко скажи пользователю, что поручение выполнено, а полный результат уже отправлен в чат."
                : "Передай пользователю итог поручения голосом по voice_brief, коротко и без чтения длинных списков.";

        try
        {
            // IsDeferredFollowUp=true: это ФИНАЛЬНЫЙ результат вызова, а не
            // дубль ack'а — локальный каскад отличает его от позднего ack'а,
            // пришедшего уже после снятия вейтера (прерывание хода/таймаут).
            context.SubmitAsyncFollowUp?.Invoke(new VoiceToolCallResult(
                context.CallId,
                Name,
                payload,
                IsError: !done.Success,
                NonBlocking: true,
                FollowUpSpeechHint: hint,
                IsDeferredFollowUp: true));
        }
        catch { /* сессия могла закрыться до прихода результата */ }

        return Task.CompletedTask;
    }

    private static VoiceDelegationScope ParseScope(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("scope", out var el) || el.ValueKind != JsonValueKind.String)
            return VoiceDelegationScope.FullAuto;
        return el.GetString() switch
        {
            "current_meeting" => VoiceDelegationScope.CurrentMeeting,
            "memory_and_past_meetings" => VoiceDelegationScope.MemoryAndPastMeetings,
            "attachments" => VoiceDelegationScope.Attachments,
            "mcp" => VoiceDelegationScope.Mcp,
            _ => VoiceDelegationScope.FullAuto,
        };
    }

    private static VoiceDelegationOutputMode ParseOutputMode(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("output_mode", out var el) || el.ValueKind != JsonValueKind.String)
            return VoiceDelegationOutputMode.VoiceBriefAndChatFull;
        return el.GetString() switch
        {
            "chat_artifact_only" => VoiceDelegationOutputMode.ChatArtifactOnly,
            "voice_brief_only" => VoiceDelegationOutputMode.VoiceBriefOnly,
            _ => VoiceDelegationOutputMode.VoiceBriefAndChatFull,
        };
    }
}
