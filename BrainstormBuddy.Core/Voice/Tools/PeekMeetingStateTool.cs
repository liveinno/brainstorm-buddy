using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Tools;

namespace BrainstormBuddy.Voice.Tools;

/// <summary>
/// <c>peek_meeting_state</c> — мгновенный (&lt; 20 мс) снимок текущего состояния
/// встречи из памяти процесса (TZ §4.3): активный сценарий, окно последних реплик,
/// прикреплённые документы, включённые MCP-серверы и статус фоновых поручений.
/// Идёт строго синхронно через <see cref="IVoiceBrainBridge.PeekMeetingState"/>,
/// без сети и без ожиданий — выполняется инлайном внутри живого хода Omni.
/// BB-079: Buddy-фасад (группа BuddyWindow, риск Low) делит тот же снимок —
/// голос и основной канал вызывают идентичный код без дублирования.
/// </summary>
public sealed class PeekMeetingStateTool : IVoiceTool, IBuddyTool
{
    private readonly IVoiceBrainBridge _bridge;

    private static readonly JsonObject Schema = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["max_turns"] = new JsonObject
            {
                ["type"] = "integer",
                ["minimum"] = 1,
                ["maximum"] = 20,
                ["description"] = "Сколько последних реплик встречи включить (по умолчанию 8).",
            },
        },
    };

    public PeekMeetingStateTool(IVoiceBrainBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
    }

    /// <summary>Имя function-call (единственный диспатчируемый id прямой
    /// регистрации в VoiceToolRegistry — ToolId голосовой команды).</summary>
    /// <summary>Текст описания (общий для IVoiceTool и Buddy-фасада).</summary>
    private const string DescriptionText = "Возвращает мгновенный снимок текущего состояния: активный сценарий, " +
        "последние реплики ОСНОВНОГО ЧАТА (вопросы пользователя и ответы основной LLM — НЕ голосовая " +
        "стенограмма), прикреплённые документы, включённые MCP-серверы и статус фоновых поручений. " +
        "Содержимое вкладок браузера сюда НЕ входит — для него вызывай browser_tabs / browser_snapshot. " +
        "Быстрый инлайн-вызов.";

    public static string ToolName => "peek_meeting_state";

    public string Name => ToolName;

    /// <summary>Дескриптор без живого bridge — для валидации настроек
    /// (схема аргументов/StableId), экземпляр не нужен.</summary>
    public static BuddyToolDescriptor CreateDescriptor() => new(
        StableId: "buddy.peek_meeting_state",
        Name: ToolName,
        Description: DescriptionText,
        Group: BuddyToolGroup.BuddyWindow,
        Risk: BuddyToolRisk.Low,
        ParametersJsonSchema: (JsonObject)Schema.DeepClone());

    public string Description => DescriptionText;

    public JsonObject ParametersJsonSchema => Schema;

    public VoiceToolExecutionMode ExecutionMode => VoiceToolExecutionMode.ImmediateInline;

    // ── IVoiceTool ──────────────────────────────────────────────────────

    public Task<VoiceToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        VoiceToolContext context,
        CancellationToken ct)
    {
        var maxTurns = 8;
        if (arguments.TryGetProperty("max_turns", out var el) &&
            el.ValueKind == JsonValueKind.Number &&
            el.TryGetInt32(out var n))
        {
            maxTurns = Math.Clamp(n, 1, 20);
        }

        VoiceMeetingSnapshot snapshot;
        try
        {
            snapshot = _bridge.PeekMeetingState(maxTurns);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Task.FromResult(new VoiceToolExecutionResult(
                new JsonObject
                {
                    ["error"] = "snapshot_failed",
                    ["message"] = ex.Message,
                },
                IsError: true));
        }

        var payload = new JsonObject
        {
            ["meeting_id"] = snapshot.MeetingId,
            ["meeting_title"] = snapshot.MeetingTitle,
            ["active_scenario"] = snapshot.ActiveScenarioName,
            ["recent_turns"] = new JsonArray(snapshot.RecentTurns.Select(t => (JsonNode?)t).ToArray()),
            ["attached_documents"] = new JsonArray(snapshot.AttachedDocuments.Select(t => (JsonNode?)t).ToArray()),
            ["enabled_mcp_servers"] = new JsonArray(snapshot.EnabledMcpServers.Select(t => (JsonNode?)t).ToArray()),
            ["main_llm_busy"] = snapshot.MainLlmBusy,
            ["active_background_jobs"] = snapshot.ActiveBackgroundJobs,
        };

        return Task.FromResult(new VoiceToolExecutionResult(payload));
    }

    // ── IBuddyTool ──────────────────────────────────────────────────────

    public BuddyToolDescriptor Descriptor => CreateDescriptor();

    public Task<BuddyToolAvailability> CheckAvailabilityAsync(
        BuddyToolContext context,
        CancellationToken ct)
        => Task.FromResult(BuddyToolAvailability.Ok);

    public async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments,
        BuddyToolContext context,
        CancellationToken ct)
    {
        // Тот же снимок, что и у голосового фасада; контекст нужен только
        // для CallId — peek не трогает meeting-поля контекста.
        var voiceContext = new VoiceToolContext { CallId = context.CallId };
        var result = await ExecuteAsync(arguments, voiceContext, ct).ConfigureAwait(false);
        var payload = result.ImmediatePayload.DeepClone() as JsonObject ?? new JsonObject();
        return new BuddyToolResult(
            result.IsError ? BuddyToolResultKind.ExecutorError : BuddyToolResultKind.Success,
            Output: payload,
            UserMessage: result.IsError ? payload["message"]?.GetValue<string>() : null);
    }
}
