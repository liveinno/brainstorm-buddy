using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Config;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// База buddy_*: все вызовы идут через IBuddyHostActions и возвращают
/// ФАКТИЧЕСКОЕ состояние, которое вернул host (не blind-ack).
/// </summary>
public abstract class BuddyActionToolBase : BuddyToolBase
{
    protected readonly IBuddyHostActions Host;

    protected BuddyActionToolBase(
        IBuddyHostActions host,
        string stableId, string name, string description, JsonObject schema,
        BuddyToolRisk risk = BuddyToolRisk.Low,
        string? limitations = null)
        : base(stableId, name, description, BuddyToolGroup.BuddyWindow,
            risk, schema, limitations: limitations)
        => Host = host;

    protected static BuddyToolResult StateResult(string state, JsonObject? extra = null)
    {
        var output = extra ?? new JsonObject();
        output["state"] = state;
        return BuddyToolResult.Success(output);
    }

    protected async Task<BuddyToolResult> RunAsync(
        Func<CancellationToken, Task<string>> action, CancellationToken ct)
    {
        try
        {
            var state = await action(ct).ConfigureAwait(false);
            return StateResult(state);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("host-action-failed", ex.Message);
        }
    }

    /// <summary>Чтение текущего состояния toggle (для target="toggle").</summary>
    protected async Task<bool?> GetStateAsync(string key, CancellationToken ct)
    {
        try
        {
            var map = await Host.GetHostStateAsync(ct).ConfigureAwait(false);
            return map.TryGetValue(key, out var v) ? v : null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Свойство схемы «какое окно»: "omni" — голосовое окно Omni
    /// (VoiceWindow, его сворачивание/скрытие не останавливает сессию),
    /// "main" — основное окно Buddy (оверлей основного LLM).</summary>
    protected static JsonObject WindowProp()
        => Prop("string",
            "Which window to act on: \"omni\" = the Omni voice window (VoiceWindow), " +
            "\"main\" = the main Buddy overlay window of the main LLM. " +
            "Default: \"omni\" when called from the voice channel, \"main\" otherwise.",
            "omni", "main");

    /// <summary>Разрешение аргумента window: "omni" → окно Omni, "main" → оверлей;
    /// дефолт по актору вызова (голосовой канал действует на своё окно).</summary>
    protected static bool ResolveWindow(JsonElement args, BuddyToolContext ctx, out bool isOmni, out string? error)
    {
        error = null;
        var raw = GetString(args, "window");
        if (string.IsNullOrWhiteSpace(raw))
        {
            // Омни-окно — своя поверхность голосовой сессии; Main-LLM/делегированные
            // вызовы без window исторически действовали на оверлей — сохраняем.
            isOmni = ctx.Origin.Actor == BuddyToolActor.Voice;
            return true;
        }
        switch (raw.Trim().ToLowerInvariant())
        {
            case "omni":
            case "voice":
                isOmni = true;
                return true;
            case "main":
            case "overlay":
                isOmni = false;
                return true;
            default:
                isOmni = false;
                error = "window must be \"omni\" or \"main\"";
                return false;
        }
    }

    protected Task<BuddyToolResult> RunWindowVisibleAsync(
        JsonElement args, BuddyToolContext ctx, bool visible, CancellationToken ct)
    {
        if (!ResolveWindow(args, ctx, out var omni, out var error))
            return Task.FromResult(InvalidArgs(error!));
        return RunAsync(
            x => omni ? Host.SetOmniWindowVisibleAsync(visible, x)
                      : Host.SetOverlayVisibleAsync(visible, x),
            ct);
    }

    protected Task<BuddyToolResult> RunWindowModeAsync(
        JsonElement args, BuddyToolContext ctx, string mode, CancellationToken ct)
    {
        if (!ResolveWindow(args, ctx, out var omni, out var error))
            return Task.FromResult(InvalidArgs(error!));
        // Окно Omni — компактная фиксированная форма без maximize: честный
        // отказ в аргументах вместо молчаливого no-op на хосте.
        if (omni && mode == "maximize")
            return Task.FromResult(InvalidArgs("the Omni voice window cannot be maximized"));
        return RunAsync(
            x => omni ? Host.SetOmniWindowModeAsync(mode, x)
                      : Host.SetOverlayModeAsync(mode, x),
            ct);
    }
}

public sealed class BuddyShowTool : BuddyActionToolBase
{
    public BuddyShowTool(IBuddyHostActions host) : base(host,
        "buddy.show", "buddy_show",
        "Show a Buddy window: \"omni\" = the Omni voice window (shows it without stopping the voice session), " +
        "\"main\" = the main Buddy overlay window. Default: own window of the caller (voice → omni).",
        Schema(new JsonObject { ["window"] = WindowProp() })) { }

    public override Task<BuddyToolResult> ExecuteAsync(JsonElement a, BuddyToolContext c, CancellationToken ct)
        => RunWindowVisibleAsync(a, c, visible: true, ct);
}

public sealed class BuddyHideTool : BuddyActionToolBase
{
    public BuddyHideTool(IBuddyHostActions host) : base(host,
        "buddy.hide", "buddy_hide",
        "Hide a Buddy window: \"omni\" = the Omni voice window (the voice session keeps listening), " +
        "\"main\" = the main Buddy overlay window. Default: own window of the caller (voice → omni).",
        Schema(new JsonObject { ["window"] = WindowProp() })) { }

    public override Task<BuddyToolResult> ExecuteAsync(JsonElement a, BuddyToolContext c, CancellationToken ct)
        => RunWindowVisibleAsync(a, c, visible: false, ct);
}

public sealed class BuddyMinimizeTool : BuddyActionToolBase
{
    public BuddyMinimizeTool(IBuddyHostActions host) : base(host,
        "buddy.minimize", "buddy_minimize",
        "Minimize a Buddy window: \"omni\" = the Omni voice window, \"main\" = the main Buddy overlay window. " +
        "Default: own window of the caller (voice → omni).",
        Schema(new JsonObject { ["window"] = WindowProp() })) { }

    public override Task<BuddyToolResult> ExecuteAsync(JsonElement a, BuddyToolContext c, CancellationToken ct)
        => RunWindowModeAsync(a, c, "minimize", ct);
}

public sealed class BuddyMaximizeTool : BuddyActionToolBase
{
    public BuddyMaximizeTool(IBuddyHostActions host) : base(host,
        "buddy.maximize", "buddy_maximize",
        "Maximize a Buddy window. Only \"main\" (the main Buddy overlay window) can be maximized — " +
        "the Omni voice window has a fixed compact form and does not support maximize.",
        Schema(new JsonObject { ["window"] = WindowProp() })) { }

    public override Task<BuddyToolResult> ExecuteAsync(JsonElement a, BuddyToolContext c, CancellationToken ct)
        => RunWindowModeAsync(a, c, "maximize", ct);
}

public sealed class BuddyRestoreTool : BuddyActionToolBase
{
    public BuddyRestoreTool(IBuddyHostActions host) : base(host,
        "buddy.restore", "buddy_restore",
        "Restore a Buddy window to normal size: \"omni\" = the Omni voice window, " +
        "\"main\" = the main Buddy overlay window. Default: own window of the caller (voice → omni).",
        Schema(new JsonObject { ["window"] = WindowProp() })) { }

    public override Task<BuddyToolResult> ExecuteAsync(JsonElement a, BuddyToolContext c, CancellationToken ct)
        => RunWindowModeAsync(a, c, "restore", ct);
}

public sealed class BuddyWindowCloseTool : BuddyActionToolBase
{
    public BuddyWindowCloseTool(IBuddyHostActions host) : base(host,
        "buddy.close", "buddy_close",
        "Close a Buddy window. \"omni\" = the Omni voice window: ends the voice mode session " +
        "(Omni finishes its current reply before the session stops; the main LLM agent and the main " +
        "window keep running). \"main\" (the main Buddy overlay window) CANNOT be closed by tools — " +
        "the call is refused. Default: own window of the caller (voice → omni).",
        Schema(new JsonObject { ["window"] = WindowProp() }),
        risk: BuddyToolRisk.Medium) { }

    public override Task<BuddyToolResult> ExecuteAsync(JsonElement a, BuddyToolContext c, CancellationToken ct)
    {
        if (!ResolveWindow(a, c, out var omni, out var error))
            return Task.FromResult(InvalidArgs(error!));
        if (!omni)
            return Task.FromResult(Fail("not-allowed",
                "The main Buddy window cannot be closed via tools. Only the Omni voice window can be closed " +
                "(it ends the voice mode session). Use window=\"omni\"."));
        return RunAsync(Host.CloseOmniWindowAsync, ct);
    }
}

public sealed class CapturePauseTool : BuddyActionToolBase
{
    public CapturePauseTool(IBuddyHostActions host) : base(host,
        "capture.pause", "capture_pause",
        "Pause audio/screen capture of the current meeting. " +
        "Call ONLY on an explicit pause request — the owner utterance must name the " +
        "pause («пауза», «останови запись», 'pause the meeting', 'stop recording'). " +
        "An ambiguous 'turn off / выключи(ть)' WITHOUT a pause word is refused: for " +
        "the Omni voice session use voice_stop, for the mic use mic_mute; otherwise " +
        "ask the user to clarify instead of guessing.",
        Schema(new JsonObject())) { }

    public override Task<BuddyToolResult> ExecuteAsync(JsonElement a, BuddyToolContext c, CancellationToken ct)
    {
        var utterance = c.TurnState?.OwnerUtterance;
        if (UtteranceIntentGuard.Denies(utterance, UtteranceIntentGuard.HasMeetingPauseIntent))
            return Task.FromResult(Fail("ambiguous-request",
                "Refused: the request does not explicitly ask to pause the meeting capture. " +
                "Ask the user to say e.g. «поставь встречу на паузу» / 'pause the meeting'. " +
                "Omni voice session off → voice_stop; microphone off → mic_mute."));
        return RunAsync(x => Host.SetCapturePausedAsync(true, x), ct);
    }
}

public sealed class CaptureResumeTool : BuddyActionToolBase
{
    public CaptureResumeTool(IBuddyHostActions host) : base(host,
        "capture.resume", "capture_resume",
        "Resume audio/screen capture of the current meeting. " +
        "Call ONLY on an explicit resume request («продолжи», «возобнови запись», " +
        "'resume', 'unpause') — ambiguous speech is refused.",
        Schema(new JsonObject())) { }

    public override Task<BuddyToolResult> ExecuteAsync(JsonElement a, BuddyToolContext c, CancellationToken ct)
    {
        var utterance = c.TurnState?.OwnerUtterance;
        if (UtteranceIntentGuard.Denies(utterance, UtteranceIntentGuard.HasMeetingResumeIntent))
            return Task.FromResult(Fail("ambiguous-request",
                "Refused: the request does not explicitly ask to resume the meeting capture. " +
                "Ask the user to say e.g. «продолжи запись» / 'resume recording'."));
        return RunAsync(x => Host.SetCapturePausedAsync(false, x), ct);
    }
}

public sealed class MicMuteTool : BuddyActionToolBase
{
    public MicMuteTool(IBuddyHostActions host) : base(host,
        "mic.mute", "mic_mute",
        "Mute Buddy microphone input. Call ONLY when the owner utterance mentions the " +
        "microphone («микрофон», «мик», 'mic', 'microphone') — an ambiguous 'turn off' " +
        "without that word is refused: clarify the target instead.",
        Schema(new JsonObject())) { }

    public override Task<BuddyToolResult> ExecuteAsync(JsonElement a, BuddyToolContext c, CancellationToken ct)
    {
        var utterance = c.TurnState?.OwnerUtterance;
        if (UtteranceIntentGuard.Denies(utterance, UtteranceIntentGuard.HasMicIntent))
            return Task.FromResult(Fail("ambiguous-request",
                "Refused: the request does not mention the microphone. Ask the user to " +
                "say e.g. «выключи микрофон» / 'mute the mic'."));
        return RunAsync(x => Host.SetMicMutedAsync(true, x), ct);
    }
}

public sealed class MicUnmuteTool : BuddyActionToolBase
{
    public MicUnmuteTool(IBuddyHostActions host) : base(host,
        "mic.unmute", "mic_unmute",
        "Unmute Buddy microphone input. Call ONLY when the owner utterance mentions the " +
        "microphone — ambiguous speech is refused.",
        Schema(new JsonObject())) { }

    public override Task<BuddyToolResult> ExecuteAsync(JsonElement a, BuddyToolContext c, CancellationToken ct)
    {
        var utterance = c.TurnState?.OwnerUtterance;
        if (UtteranceIntentGuard.Denies(utterance, UtteranceIntentGuard.HasMicIntent))
            return Task.FromResult(Fail("ambiguous-request",
                "Refused: the request does not mention the microphone. Ask the user to " +
                "say e.g. «включи микрофон» / 'unmute the mic'."));
        return RunAsync(x => Host.SetMicMutedAsync(false, x), ct);
    }
}


public sealed class VoiceStopTool : BuddyActionToolBase
{
    public VoiceStopTool(IBuddyHostActions host) : base(host,
        "voice.stop", "voice_stop",
        "Stop ONLY the active BrainstormBuddy voice mode (Omni) conversation session. " +
        "Call ONLY when the user explicitly asks to disable/stop/turn off voice mode itself " +
        "(e.g. 'выключи голосовой режим', 'выключи омни', 'stop listening'). The owner " +
        "utterance must name Omni/voice/assistant or a stop word — an ambiguous " +
        "'выключи(ть) / turn off' WITHOUT such a target is refused (clarify instead: " +
        "meeting pause → capture_pause, mic → mic_mute). NEVER call as a reaction to " +
        "conversation content ('say something', 'be quiet for a second'), tool chatter, or " +
        "to close/hide the window — window control is buddy.window_close / buddy.hide. " +
        "The Omni window stays open in Idle state after this tool.",
        Schema(new JsonObject())) { }

    /// <summary>Стоп сессии — да, голова НЕ исчезает: StopVoiceListeningAsync
    /// прячет окно как побочный эффект full-stop'а, поэтому после останова
    /// поднимаем окно обратно в Idle (спецификация «остановил голос» ≠ «закрыл голову»).</summary>
    public override Task<BuddyToolResult> ExecuteAsync(JsonElement a, BuddyToolContext c, CancellationToken ct)
    {
        var utterance = c.TurnState?.OwnerUtterance;
        if (UtteranceIntentGuard.Denies(utterance, UtteranceIntentGuard.HasVoiceStopIntent))
            return Task.FromResult(Fail("ambiguous-request",
                "Refused: the request does not name the voice mode / Omni / assistant. " +
                "Ask the user to say e.g. «выключи омни» / 'stop voice mode'."));
        return RunAsync(async x =>
        {
            var stopped = await Host.StopVoiceListeningAsync(x).ConfigureAwait(false);
            try
            {
                await Host.SetOmniWindowVisibleAsync(true, x).ConfigureAwait(false);
            }
            catch (NotSupportedException) { /* хост без управления окном — окно остаётся как есть */ }
            return $"{stopped}; omni window kept visible";
        }, ct);
    }
}


public sealed class VoiceListenTool : BuddyActionToolBase
{
    public VoiceListenTool(IBuddyHostActions host) : base(host,
        "voice.listen", "voice_listen",
        "Open the BrainstormBuddy voice mode (Omni) window and start the interactive voice conversation session. " +
        "Use whenever the user asks to enable, open, start, or switch to voice mode / Omni.",
        Schema(new JsonObject())) { }

    public override Task<BuddyToolResult> ExecuteAsync(JsonElement a, BuddyToolContext c, CancellationToken ct)
        => RunAsync(Host.StartVoiceListeningAsync, ct);
}

public sealed class VoiceCommandsListTool : BuddyActionToolBase
{
    public VoiceCommandsListTool(IBuddyHostActions host) : base(host,
        "voice.commands.list", "voice_commands_list",
        "List all configured custom voice commands (id, title, enabled, aliases, toolId, argumentsJson) in BrainstormBuddy.",
        Schema(new JsonObject())) { }

    public override async Task<BuddyToolResult> ExecuteAsync(JsonElement a, BuddyToolContext c, CancellationToken ct)
    {
        try
        {
            var list = await Host.ListVoiceCommandsAsync(ct).ConfigureAwait(false);
            var arr = new JsonArray();
            foreach (var cmd in list)
            {
                var aliases = new JsonArray();
                foreach (var al in cmd.Aliases ?? new List<string>())
                    if (!string.IsNullOrWhiteSpace(al)) aliases.Add(al);
                arr.Add(new JsonObject
                {
                    ["id"] = cmd.Id ?? "",
                    ["title"] = cmd.Title ?? "",
                    ["enabled"] = cmd.Enabled,
                    ["aliases"] = aliases,
                    ["toolId"] = cmd.ToolId ?? "",
                    ["argumentsJson"] = cmd.ArgumentsJson ?? "",
                });
            }
            return BuddyToolResult.Success(new JsonObject
            {
                ["count"] = arr.Count,
                ["commands"] = arr,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Fail("voice-commands-list-failed", ex.Message); }
    }
}

public sealed class VoiceCommandsUpsertTool : BuddyActionToolBase
{
    public VoiceCommandsUpsertTool(IBuddyHostActions host) : base(host,
        "voice.commands.upsert", "voice_commands_upsert",
        "Create or update a custom voice command that maps spoken aliases to a Buddy tool " +
        "(e.g., voice.listen, voice.stop, file.find, file.read, karaoke.set, screen.ocr, memory.search) and save config immediately.",
        Schema(new JsonObject
        {
            ["id"] = Prop("string", "Unique slug identifier for the command (letters, digits, '-', '_', '.'). Example: 'open-notes'."),
            ["title"] = Prop("string", "Human-readable command title shown in Settings."),
            ["aliases"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "One or more spoken trigger phrases that invoke this command.",
            },
            ["toolId"] = Prop("string", "Target tool StableId or function name (e.g. 'file.read', 'karaoke.set', 'screen.ocr', 'voice.stop')."),
            ["argumentsJson"] = Prop("string", "Optional JSON object string of arguments passed to the tool (omit or '{}' if none)."),
            ["enabled"] = Prop("boolean", "Whether the command is active (default true)."),
        }, "id", "title", "aliases", "toolId"),
        risk: BuddyToolRisk.Medium) { }

    public override async Task<BuddyToolResult> ExecuteAsync(JsonElement a, BuddyToolContext c, CancellationToken ct)
    {
        var id = GetString(a, "id")?.Trim() ?? "";
        var title = GetString(a, "title")?.Trim() ?? "";
        var toolId = GetString(a, "toolId")?.Trim() ?? "";
        var argsJson = GetString(a, "argumentsJson")?.Trim() ?? "";
        var enabled = GetBool(a, "enabled", fallback: true);
        var aliases = new List<string>();
        if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty("aliases", out var alProp))
        {
            if (alProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in alProp.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        aliases.Add(item.GetString()!.Trim());
            }
            else if (alProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(alProp.GetString()))
            {
                aliases.Add(alProp.GetString()!.Trim());
            }
        }
        if (id.Length == 0) return InvalidArgs("id is required");
        if (title.Length == 0) return InvalidArgs("title is required");
        if (toolId.Length == 0) return InvalidArgs("toolId is required");
        if (aliases.Count == 0) return InvalidArgs("at least one alias is required");
        try
        {
            var saved = await Host.UpsertVoiceCommandAsync(new BuddyVoiceCommand
            {
                Id = id,
                Title = title,
                Enabled = enabled,
                Aliases = aliases,
                ToolId = toolId,
                ArgumentsJson = argsJson == "{}" ? "" : argsJson,
            }, ct).ConfigureAwait(false);
            var savedAliases = new JsonArray();
            foreach (var al in saved.Aliases) savedAliases.Add(al);
            return BuddyToolResult.Success(new JsonObject
            {
                ["saved"] = true,
                ["id"] = saved.Id,
                ["title"] = saved.Title,
                ["enabled"] = saved.Enabled,
                ["aliases"] = savedAliases,
                ["toolId"] = saved.ToolId,
                ["argumentsJson"] = saved.ArgumentsJson,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Fail("voice-command-upsert-failed", ex.Message); }
    }
}

public sealed class VoiceCommandsDeleteTool : BuddyActionToolBase
{
    public VoiceCommandsDeleteTool(IBuddyHostActions host) : base(host,
        "voice.commands.delete", "voice_commands_delete",
        "Delete a custom voice command by its id and save config.",
        Schema(new JsonObject
        {
            ["id"] = Prop("string", "Identifier (id) of the voice command to remove."),
        }, "id"),
        risk: BuddyToolRisk.Medium) { }

    public override async Task<BuddyToolResult> ExecuteAsync(JsonElement a, BuddyToolContext c, CancellationToken ct)
    {
        var id = GetString(a, "id")?.Trim() ?? "";
        if (id.Length == 0) return InvalidArgs("id is required");
        try
        {
            var deleted = await Host.DeleteVoiceCommandAsync(id, ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["id"] = id,
                ["deleted"] = deleted,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Fail("voice-command-delete-failed", ex.Message); }
    }
}

public sealed class ScreenOcrTool : BuddyActionToolBase
{
    public ScreenOcrTool(IBuddyHostActions host) : base(host,
        "screen.ocr", "screen_ocr",
        "Run OCR over the screen region and return recognized text. Untrusted visual data.",
        Schema(new JsonObject())) { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement a, BuddyToolContext c, CancellationToken ct)
    {
        try
        {
            var text = await Host.RunScreenOcrAsync(ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["text"] = text,
                ["tainted"] = true,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("screen-ocr-failed", ex.Message);
        }
    }
}

/// <summary>
/// Караоке-оверлей: единственный toggle-инструмент. target: "on"|"off"|"toggle";
/// "toggle" читает фактическое состояние через GetHostStateAsync — не blind.
/// </summary>
public sealed class KaraokeTool : BuddyActionToolBase
{
    public KaraokeTool(IBuddyHostActions host) : base(host,
        "karaoke.set", "karaoke",
        "Toggle the karaoke subtitles overlay. Args: target = \"on\" | \"off\" | \"toggle\" (default \"on\").",
        Schema(new JsonObject
        {
            ["target"] = Prop("string", "Desired state.", "on", "off", "toggle"),
        }))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var target = GetString(arguments, "target") ?? "on";
        var current = await GetStateAsync("karaoke_enabled", ct).ConfigureAwait(false);
        if (current == null && target.Equals("toggle", StringComparison.OrdinalIgnoreCase))
            return UnavailableResult("karaoke state is unknown — use target \"on\" or \"off\"");

        var desired = ResolveTarget(target, current ?? false, out var err);
        if (err != null) return InvalidArgs(err);

        try
        {
            var state = await Host.SetKaraokeEnabledAsync(desired!.Value, ct).ConfigureAwait(false);
            return StateResult(state, new JsonObject { ["enabled"] = desired.Value });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("host-action-failed", ex.Message);
        }
    }
}

/// <summary>
/// Скриншот окна Buddy (overlay). Реальный PNG на диске; host отвечает
/// отказом (исключением), если окно скрыто или ещё не создано.
/// </summary>
public sealed class BuddyScreenshotTool : BuddyActionToolBase
{
    public BuddyScreenshotTool(IBuddyHostActions host) : base(host,
        "buddy.screenshot", "buddy_screenshot",
        "Capture a PNG screenshot of the Buddy overlay window and return its file path.",
        Schema(new JsonObject())) { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement a, BuddyToolContext c, CancellationToken ct)
    {
        try
        {
            var path = await Host.CaptureOverlayScreenshotAsync(ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject { ["path"] = path });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("screenshot-failed", ex.Message);
        }
    }
}

/// <summary>
/// Скриншот ЭКРАНА → картинка-сообщение в главный чат (screen.share_to_chat).
/// Сценарий: голосовая просьба «сфоткай экран и отправь основному агенту».
/// Без prompt — честный пост картинки без расхода LLM; с prompt — та же
/// картинка идёт в чат с вопросом, ответ даёт основной агент в главном окне.
/// Сами окна Buddy в кадр не попадают (WDA_EXCLUDEFROMCAPTURE). Захват и
/// постинг делает host; инструмент лишь валидирует args и пробрасывает итог.
/// </summary>
public sealed class ScreenShareToChatTool : BuddyActionToolBase
{
    /// <summary>Длина prompt ограничена разумным вопросом — экранные промпты короткие.</summary>
    private const int MaxPromptChars = 2000;

    public ScreenShareToChatTool(IBuddyHostActions host) : base(host,
        "screen.share_to_chat", "screen_share_to_chat",
        "Capture the whole screen (Buddy windows are excluded) and post it as an image message "
        + "to the main chat — use for \"photo/screenshot the screen and send to the main agent\". "
        + "Args: prompt (optional) = question the main LLM should answer about the image; "
        + "without prompt the image is just posted to the chat history (no LLM call).",
        Schema(new JsonObject
        {
            ["prompt"] = Prop("string",
                "Optional question or instruction for the main LLM about the screenshot "
                + "(e.g. 'what is on my screen?'). Omit to post the image without an LLM call."),
        }),
        risk: BuddyToolRisk.Medium,
        limitations: "Captures the screen of the monitor selected in Screen OCR settings "
            + "(default: primary). Buddy's own windows never appear in the image.") { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement a, BuddyToolContext c, CancellationToken ct)
    {
        // prompt — опциональный текст; тип строго string, null = «просто картинка».
        var prompt = GetString(a, "prompt")?.Trim();
        if (prompt is { Length: 0 }) prompt = null;
        if (prompt is { Length: > MaxPromptChars })
            return InvalidArgs($"prompt is too long (max {MaxPromptChars} chars)");
        if (a.ValueKind == JsonValueKind.Object
            && a.TryGetProperty("prompt", out var p) && p.ValueKind != JsonValueKind.String
            && p.ValueKind != JsonValueKind.Null && p.ValueKind != JsonValueKind.Undefined)
            return InvalidArgs("prompt must be a string");

        try
        {
            var state = await Host.ShareScreenToChatAsync(prompt, ct).ConfigureAwait(false);
            // «sent:» — host принял посылку с вопросом к основному LLM; «posted:»
            // может значить и гейт (LLM выкл → буфер, модель без image-входа →
            // только пост), в таких исходах ответа LLM ждать нельзя.
            var sent = state?.StartsWith("sent:", StringComparison.Ordinal) == true;
            return BuddyToolResult.Success(new JsonObject
            {
                ["state"] = state,
                ["sent_to_llm"] = sent,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("screen-share-failed", ex.Message);
        }
    }
}
