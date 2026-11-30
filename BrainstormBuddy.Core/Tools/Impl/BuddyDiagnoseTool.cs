using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// BB-084: маскировка потенциальных секретов в строках диагностики перед
/// отдачей модели (sk-…, oc_sk_…, Telegram bot token, Bearer, api_key=… и т.п.).
/// Применяется рекурсивно к JSON-выводу buddy_diagnose — хост по контракту
/// секретов не возвращает, но строки логов (RecentErrors) могут содержать
/// случайно протёкшие токены.
/// </summary>
public static class SecretRedactor
{
    public const string Mask = "***";

    // Явные формы токенов/ключей в теле строки.
    private static readonly Regex s_tokenForms = new(
        @"oc_sk[_-][A-Za-z0-9_\-]+" +                    // OpenCode/OpenClaw-ключи
        @"|\bsk-[A-Za-z0-9_\-]{6,}" +                    // OpenAI-стиль sk-…
        @"|\b(?:xox[bapors]|xapp|xoxp)-[A-Za-z0-9\-]+" + // Slack-стиль (defense in depth)
        @"|\b(?:bot)?\d{6,}:[A-Za-z0-9_\-]{12,}" +       // Telegram bot token (с/без префикса bot)
        @"|\bBearer\s+[A-Za-z0-9_\-\.=]{8,}",            // Authorization: Bearer …
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // key=value / key: value пары с чувствительными именами.
    private static readonly Regex s_keyValue = new(
        @"(?<k>\b(?:api[_-]?key|apikey|key|token|secret|password|passwd|authorization|auth)" +
        @"\s*[:=]\s*[""']?)" +
        @"[A-Za-z0-9_\-\.+/=]{6,}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Маскирует секреты в одной строке.</summary>
    public static string MaskText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        var redacted = s_tokenForms.Replace(text, Mask);
        return s_keyValue.Replace(redacted, m => m.Groups["k"].Value + Mask);
    }

    /// <summary>Рекурсивно маскирует все строковые значения JSON-узла
    /// (in-place; ключи объектов не трогает — они имена полей DTO).</summary>
    public static void RedactJson(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return;
            case JsonObject obj:
                // материализуем ключи: значения заменяются во время обхода
                foreach (var key in obj.Select(kv => kv.Key).ToArray())
                    RedactNode(obj, key);
                return;
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is JsonValue v && v.TryGetValue<string>(out var s))
                        arr[i] = MaskText(s);
                    else
                        RedactJson(arr[i]);
                }
                return;
        }

        static void RedactNode(JsonObject obj, string key)
        {
            var child = obj[key];
            if (child is JsonValue v && v.TryGetValue<string>(out var s))
                obj[key] = MaskText(s);
            else
                RedactJson(child);
        }
    }
}

/// <summary>
/// buddy_diagnose: структурированный снимок состояния Buddy (провайдер без
/// ключей, пространство, тред, контекст-токены, browser relay, telegram без
/// токена, MCP-серверы, рутины, последние ошибки лога, STT/память).
/// Read-only; весь вывод проходит SecretRedactor.
/// </summary>
public sealed class BuddyDiagnoseTool : SelfConfigTool
{
    public BuddyDiagnoseTool(ISelfConfigHost host) : base(
        host, "buddy.diagnose", "buddy_diagnose",
        "Self-diagnostics snapshot: active LLM provider (no keys), active space, current thread, " +
        "last context-token usage, browser relay, telegram (no token), MCP servers, routines " +
        "summary, recent WARN/ERROR log lines (secrets masked) and STT/memory status. " +
        "Use focus to limit sections.",
        BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["focus"] = Prop("string", "Section to focus (default: all).",
                "all", "llm", "browser", "telegram", "mcp", "routines", "errors", "space"),
        }))
    { }

    private static readonly HashSet<string> s_validFocus = new(StringComparer.OrdinalIgnoreCase)
    {
        "all", "llm", "browser", "telegram", "mcp", "routines", "errors", "space",
    };

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var focus = GetString(arguments, "focus");
        if (focus != null && !s_validFocus.Contains(focus))
            return InvalidArgs(
                "focus must be one of: all|llm|browser|telegram|mcp|routines|errors|space");

        try
        {
            var report = await Host.RunDiagnosticsAsync(focus, ct).ConfigureAwait(false);
            var output = BuildJson(report, focus ?? "all");
            // Все строковые значения (особенно RecentErrors) — через маскировку.
            SecretRedactor.RedactJson(output);
            return BuddyToolResult.Success(output);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }

    internal static JsonObject BuildJson(BuddyDiagnosticReport r, string focus)
    {
        var report = new JsonObject
        {
            ["generated_utc"] = r.GeneratedUtc.ToString("o"),
            ["focus"] = focus,
        };

        if (r.ActiveProvider is { } p)
            report["active_provider"] = new JsonObject
            {
                ["provider"] = p.ProviderName,
                ["model"] = p.Model,
                ["base_url"] = p.BaseUrl,
                ["configured"] = p.Configured,
            };

        if (r.ActiveSpace is { } sp)
            report["active_space"] = new JsonObject
            {
                ["id"] = sp.Id,
                ["name"] = sp.Name,
                ["router_mode"] = sp.RouterMode,
                ["workspace_path"] = sp.WorkspacePath,
                ["is_isolated"] = sp.IsIsolated,
            };

        if (r.CurrentThread is { } t)
            report["current_thread"] = new JsonObject
            {
                ["meeting_id"] = t.MeetingId,
                ["title"] = t.Title,
                ["has_agenda"] = t.HasAgenda,
                ["agenda_preview"] = t.AgendaPreview,
                ["has_thread_goal"] = t.HasThreadGoal,
                ["message_count"] = t.MessageCount,
            };

        if (r.LastContextTokens is { } c)
        {
            var sections = new JsonObject();
            if (c.Sections != null)
                foreach (var kv in c.Sections)
                    sections[kv.Key] = kv.Value;
            report["last_context_tokens"] = new JsonObject
            {
                ["total_tokens"] = c.TotalTokens,
                ["window_limit"] = c.WindowLimit,
                ["fill_ratio"] = c.FillRatio,
                ["sections"] = sections,
            };
        }

        if (r.BrowserRelayStatus is { } b)
            report["browser_relay"] = new JsonObject
            {
                ["extension_connected"] = b.ExtensionConnected,
                ["cdp_available"] = b.CdpAvailable,
                ["reason"] = b.Reason,
            };

        if (r.TelegramStatus is { } tg)
            report["telegram"] = new JsonObject
            {
                ["enabled"] = tg.Enabled,
                ["mode"] = tg.Mode,
                ["connected"] = tg.Connected,
                ["admin_count"] = tg.AdminCount,
                ["last_error"] = tg.LastError,
            };

        if (r.McpServers is { } servers)
        {
            var arr = new JsonArray();
            foreach (var s in servers)
                arr.Add(new JsonObject
                {
                    ["id"] = s.Id,
                    ["name"] = s.Name,
                    ["enabled"] = s.Enabled,
                    ["status"] = s.Status,
                    ["tool_count"] = s.ToolCount,
                    ["last_error"] = s.LastError,
                });
            report["mcp_servers"] = arr;
        }

        if (r.RoutinesSummary is { } rs)
            report["routines"] = new JsonObject
            {
                ["total"] = rs.TotalCount,
                ["enabled"] = rs.EnabledCount,
                ["last_run_utc"] = rs.LastRunUtc?.ToString("o"),
                ["last_run_status"] = rs.LastRunStatus,
                ["last_routine_name"] = rs.LastRoutineName,
            };

        if (r.RecentErrors is { } errors)
        {
            var arr = new JsonArray();
            foreach (var e in errors.Take(15))
                arr.Add(e);
            report["recent_errors"] = arr;
        }

        if (r.SttAndMemoryStatus is { } sm)
            report["stt_and_memory"] = new JsonObject
            {
                ["stt_engine"] = sm.SttEngine,
                ["memory_enabled"] = sm.MemoryEnabled,
                ["e5_ready"] = sm.E5Ready,
                ["fact_count"] = sm.FactCount,
                ["people_count"] = sm.PeopleCount,
            };

        return new JsonObject
        {
            ["ok"] = true,
            ["report"] = report,
        };
    }
}
