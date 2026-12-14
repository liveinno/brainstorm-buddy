using System.Text.Json;
using System.Text.Json.Nodes;

namespace BrainstormBuddy.Voice.Tools;

/// <summary>
/// <c>cancel_delegated_task</c> — отмена КОНКРЕТНОГО фонового поручения,
/// выданного через <see cref="DelegateToMainLlmTool"/> (обратная сторона
/// TZ §4.3). Ссылка — по <c>job_id</c> из ack/snapshot либо по подстроке
/// текста задачи (<c>task</c>): единственное совпадение отменяется, ноль —
/// «уже завершено/не найдено», несколько — честная неоднозначность со
/// списком совпавших job_id, без угадывания.
///
/// Семантика «отменить активное ≠ остановить завершённое»: CancelJob(true)
/// гасит именно летящую работу — завершённая джоба не находится и ничего
/// не воскрешает. Завершение отменённой джобы доезжает до bridge с
/// <c>Error="cancelled"</c> и НЕ дублируется follow-up-уведомлением
/// (пользователь уже услышал квитанцию отмены от этого вызова).
/// </summary>
public sealed class CancelDelegatedTaskTool : IVoiceTool
{
    private readonly IVoiceBrainBridge _bridge;

    private static readonly JsonObject Schema = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["job_id"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "job_id из подтверждения delegate_to_main_llm или delegated_jobs в peek_meeting_state.",
            },
            ["task"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Подстрока текста поручения — используется, когда job_id неизвестен. Должна совпадать ровно с одной активной джобой.",
            },
        },
    };

    public CancelDelegatedTaskTool(IVoiceBrainBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
    }

    public static string ToolName => "cancel_delegated_task";

    public string Name => ToolName;

    public string Description => "Отменяет КОНКРЕТНОЕ фоновое поручение, переданное основной LLM через " +
        "delegate_to_main_llm: пользователь явно просит отменить/остановить именно это поручение " +
        "(«отмени задачу про отчёт», «останови job vjob-…»). Укажи job_id из подтверждения или " +
        "peek_meeting_state → delegated_jobs; если id неизвестен — уникальную подстроку текста задачи. " +
        "НЕ отменяет другие джобы и НЕ останавливает цель основного чата (для неё — main_goal_cancel). " +
        "Завершённое поручение отменить нельзя — инструмент ответит, что оно уже завершено.";

    public JsonObject ParametersJsonSchema => Schema;

    public VoiceToolExecutionMode ExecutionMode => VoiceToolExecutionMode.ImmediateInline;

    public Task<VoiceToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        VoiceToolContext context,
        CancellationToken ct)
    {
        var jobId = arguments.TryGetProperty("job_id", out var jEl) &&
                    jEl.ValueKind == JsonValueKind.String
            ? jEl.GetString()?.Trim()
            : null;
        var taskText = arguments.TryGetProperty("task", out var tEl) &&
                       tEl.ValueKind == JsonValueKind.String
            ? tEl.GetString()?.Trim()
            : null;

        if (string.IsNullOrEmpty(jobId) && string.IsNullOrEmpty(taskText))
        {
            return Task.FromResult(new VoiceToolExecutionResult(
                new JsonObject
                {
                    ["error"] = "invalid_arguments",
                    ["message"] = "Specify job_id or a unique substring of the task text.",
                },
                IsError: true));
        }

        var jobs = _bridge.ActiveJobs;
        VoiceDelegatedJobInfo? resolved = null;

        if (!string.IsNullOrEmpty(jobId))
        {
            resolved = jobs.FirstOrDefault(j =>
                string.Equals(j.JobId, jobId, StringComparison.Ordinal));
            if (resolved == null)
                return Task.FromResult(new VoiceToolExecutionResult(
                    new JsonObject
                    {
                        ["error"] = "job_not_found",
                        ["message"] = $"No active delegated job '{jobId}' — it is already finished or never existed.",
                        ["status"] = "already_finished",
                    },
                    IsError: true));
        }
        else
        {
            var matches = jobs.Where(j =>
                    j.TaskPreview.Contains(taskText!, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 0)
                return Task.FromResult(new VoiceToolExecutionResult(
                    new JsonObject
                    {
                        ["error"] = "job_not_found",
                        ["message"] = "No active delegated job matches that description — it is already finished or never existed.",
                        ["status"] = "already_finished",
                    },
                    IsError: true));
            if (matches.Count > 1)
                return Task.FromResult(new VoiceToolExecutionResult(
                    new JsonObject
                    {
                        ["error"] = "ambiguous_task",
                        ["message"] = "Several active jobs match — retry with job_id.",
                        ["matches"] = new JsonArray(matches
                            .Select(m => (JsonNode?)new JsonObject
                            {
                                ["job_id"] = m.JobId,
                                ["task"] = m.TaskPreview,
                            }).ToArray()),
                    },
                    IsError: true));
            resolved = matches[0];
        }

        // Джоба могла завершиться между ActiveJobs и CancelJob — повторная
        // отмена невозможна по контракту bridge; честно отвечаем, что она уже
        // завершена, вместо ложного «отменено».
        var cancelled = _bridge.CancelJob(resolved.JobId);
        return Task.FromResult(new VoiceToolExecutionResult(
            new JsonObject
            {
                ["status"] = cancelled ? "cancel_requested" : "already_finished",
                ["job_id"] = resolved.JobId,
                ["task"] = resolved.TaskPreview,
                ["message"] = cancelled
                    ? "Поручение отменено."
                    : "Поручение уже завершилось — отменять нечего.",
            },
            IsError: !cancelled,
            FollowUpSpeechHint: cancelled
                ? "Скажи коротко, что поручение отменено — без деталей."
                : "Скажи коротко, что поручение уже завершилось — его отменять не нужно."));
    }
}
