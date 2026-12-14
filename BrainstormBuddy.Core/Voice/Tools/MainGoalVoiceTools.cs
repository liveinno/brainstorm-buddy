using System.Text.Json;
using System.Text.Json.Nodes;

namespace BrainstormBuddy.Voice.Tools;

/// <summary>
/// Голосовые инструменты цели основного контура (thread goal). Голос — только
/// наблюдатель и инициатор отмены: цель запускается/продолжается/завершается
/// хостом приложения, а не Omni. <see cref="IVoiceMainGoalHost"/> — контракт
/// с хостом; <c>null</c>-хост (сборки без целей) даёт честные ответы
/// «цели нет», а не падения.
/// </summary>
public sealed class MainGoalStatusTool : IVoiceTool
{
    private readonly IVoiceMainGoalHost? _host;

    private static readonly JsonObject Schema = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(),
    };

    public MainGoalStatusTool(IVoiceMainGoalHost? host) => _host = host;

    public static string ToolName => "main_goal_status";
    public string Name => ToolName;
    public string Description => "Возвращает статус цели основного чата (thread goal): идёт ли она сейчас, " +
        "её текст и прогресс по шагам. Целью владеет основной контур — Omni её не запускает и не меняет. " +
        "Быстрый инлайн-вызов без сети.";
    public JsonObject ParametersJsonSchema => Schema;
    public VoiceToolExecutionMode ExecutionMode => VoiceToolExecutionMode.ImmediateInline;

    public async Task<VoiceToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        VoiceToolContext context,
        CancellationToken ct)
    {
        if (_host == null)
        {
            return new VoiceToolExecutionResult(new JsonObject
            {
                ["running"] = false,
                ["message"] = "Цель основного чата недоступна в этой сборке.",
            });
        }
        var s = await _host.GetMainGoalStatusAsync(ct).ConfigureAwait(false);
        return new VoiceToolExecutionResult(new JsonObject
        {
            ["running"] = s.Running,
            ["goal"] = s.Goal,
            ["steps"] = s.Steps,
            ["last_status"] = s.LastStatus,
        });
    }
}

/// <summary>Отмена активной цели основного чата по явной просьбе
/// пользователя. Не воскрешает завершённое: нет цели → <c>cancelled=false</c>.
/// </summary>
public sealed class MainGoalCancelTool : IVoiceTool
{
    private readonly IVoiceMainGoalHost? _host;

    private static readonly JsonObject Schema = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(),
    };

    public MainGoalCancelTool(IVoiceMainGoalHost? host) => _host = host;

    public static string ToolName => "main_goal_cancel";
    public string Name => ToolName;
    public string Description => "Останавливает АКТИВНУЮ цель основного чата (thread goal), когда пользователь " +
        "явно просит её отменить («отмени цель», «останови задачу чата»). Отменяет только цель — фоновые " +
        "поручения Omni гасятся через cancel_delegated_task, сама голосовая сессия — командой «выключись». " +
        "Завершённую цель отменить нельзя — инструмент ответит cancelled=false.";
    public JsonObject ParametersJsonSchema => Schema;
    public VoiceToolExecutionMode ExecutionMode => VoiceToolExecutionMode.ImmediateInline;

    public async Task<VoiceToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        VoiceToolContext context,
        CancellationToken ct)
    {
        var cancelled = _host != null &&
            await _host.RequestMainGoalCancelAsync(ct).ConfigureAwait(false);
        return new VoiceToolExecutionResult(
            new JsonObject
            {
                ["cancelled"] = cancelled,
                ["message"] = cancelled
                    ? "Цель основного чата остановлена."
                    : "Активной цели нет — останавливать нечего.",
            },
            IsError: !cancelled,
            FollowUpSpeechHint: cancelled
                ? "Скажи коротко, что цель остановлена."
                : "Скажи коротко, что активной цели сейчас нет.");
    }
}
