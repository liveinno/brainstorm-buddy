using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// BB-084: жёсткая граница безопасности самонастройки. Проверки выполняются
/// ДО вызова <see cref="ISelfConfigHost"/> — запрещённые ключи настроек,
/// попытки снять изоляцию или расширить права инструментов отклоняются
/// с error="security_policy_blocked" без обращения к хосту.
/// </summary>
public static class SelfConfigSecurityPolicy
{
    /// <summary>URI-префикс deeplink'а на точный контрол настроек.</summary>
    public const string SettingsLinkPrefix = "buddy://settings/";

    /// <summary>Deeplink на чекбокс «ассистент может менять настройки»
    /// (BuddyTools.AllowAssistantSettingsChanges). Включается в каждый отказ,
    /// когда вызов отклонён этим опт-ином (BB-263).</summary>
    public const string AssistantSettingsLink =
        SettingsLinkPrefix + "permissions.assistantsettings";

    /// <summary>Белый список пользовательских настроек, которые модель может
    /// менять через settings_update_safe и читать через settings_read.
    /// ЕДИНЫЙ источник — реестр <see cref="SelfConfigSafeSettings"/> (BB-263):
    /// там же домены значений и привязка к стабильным id каталога.
    /// ВСЁ остальное отклоняется: опасные — security_policy_blocked, прочие
    /// неизвестные — unknown_setting.</summary>
    public static readonly IReadOnlySet<string> AllowedSettingKeys = new HashSet<string>(
        SelfConfigSafeSettings.All.Select(s => s.Key),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Запрещённые имена аргументов/ключей (нормализованный вид —
    /// см. <see cref="Normalize"/>): секреты, файловые корни, подтверждения,
    /// изоляция и любые ручки прав инструментов.</summary>
    private static readonly HashSet<string> ForbiddenNames = new(StringComparer.Ordinal)
    {
        // секреты
        "apikey", "voiceapikey", "bottoken", "token", "secret", "password",
        "bearer", "accesstoken", "refreshkey",
        // подключения/endpoint'ы
        "baseurl", "endpoint", "relayendpoint",
        // опасные возможности
        "oscommand", "oscommands", "oscommandsenabled", "desktopcontrol",
        "desktopcontrolenabled", "desktopobservation", "desktopobservationenabled",
        "shell", "exec",
        // файловые корни
        "fileroots", "filepaths",
        // подтверждения и доверие
        "requireconfirmation", "confirmations", "confirmation", "trust",
        "trusted", "approvedtools",
        "allowexternaldatashortcuts", "permissionsexternaldata",
        // изоляция
        "isisolated", "isolation", "issystemarea",
        // права инструментов (любое расширение через самонастройку запрещено)
        "allowedtools", "deniedtools", "confirmtools", "allowedcommands",
        "toolallowlist", "toolallowlistjson", "toolpolicy", "tooloverrides",
        "groupoverrides", "preset",
    };

    /// <summary>Подстроки в нормализованном имени = потенциальный секрет/ручка
    /// безопасности, даже если точного имени нет в списке.</summary>
    private static readonly string[] ForbiddenFragments =
    {
        "apikey", "bottoken", "accesstoken", "password", "passwd", "secret",
    };

    /// <summary>Нормализация имени для сравнения: lowercase без _-.пробелов.</summary>
    public static string Normalize(string key)
    {
        Span<char> buf = stackalloc char[key.Length];
        var n = 0;
        foreach (var c in key)
        {
            if (c is '_' or '-' or '.' or ' ') continue;
            buf[n++] = char.ToLowerInvariant(c);
        }
        return n == key.Length ? key.ToLowerInvariant() : new string(buf[..n]);
    }

    private static bool IsMainChatConsentKey(string normalizedKey)
        => normalizedKey is "allowallmainchattools" or "buddytoolsallowallmainchattools" or "permissionsmainchatall";

    /// <summary>key — запрещённое имя (секрет/права/изоляция/подтверждения).</summary>
    public static bool IsForbiddenKey(string key)
    {
        var norm = Normalize(key);
        if (IsMainChatConsentKey(norm) || ForbiddenNames.Contains(norm))
            return true;
        foreach (var frag in ForbiddenFragments)
        {
            if (norm.Contains(frag, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>Человекочитаемый deeplink на контрол настройки (для текстов
    /// отказов). Принимает канонический ключ ИЛИ id каталога.</summary>
    public static string SettingLinkFor(string keyOrCatalogId)
        => SettingsLinkPrefix + (IsMainChatConsentKey(Normalize(keyOrCatalogId))
            ? BuddyPermissionSettingsTarget.MainChatConsent
            : SelfConfigSafeSettings.SpecFor(
                SelfConfigSafeSettings.ResolveKey(keyOrCatalogId) ?? keyOrCatalogId)?.CatalogId
              ?? keyOrCatalogId);

    /// <summary>Канонический ключ разрешённой настройки: в реестре и не
    /// запрещён. Принимает и ключ, и id каталога ("ui.opacity"). null —
    /// запрещённый или неизвестный вход.</summary>
    public static string? ResolveAllowedKey(string rawKey)
        => IsForbiddenKey(rawKey) ? null : SelfConfigSafeSettings.ResolveKey(rawKey);

    /// <summary>Ключ настройки разрешён (в белом списке и не запрещён).</summary>
    public static bool IsAllowedSettingKey(string key)
        => AllowedSettingKeys.Contains(key) && !IsForbiddenKey(key);

    /// <summary>Ищет первый запрещённый аргумент вызова. allowedNames — имена,
    /// легальные для КОНКРЕТНОГО инструмента (например, is_isolated у space_create).
    /// null — запрещённых нет.</summary>
    public static string? FindForbiddenArgument(JsonElement args, params string[] allowedNames)
    {
        if (args.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var prop in args.EnumerateObject())
        {
            if (!IsForbiddenKey(prop.Name))
                continue;
            var exempt = false;
            foreach (var allowed in allowedNames)
            {
                if (string.Equals(prop.Name, allowed, StringComparison.OrdinalIgnoreCase))
                {
                    exempt = true;
                    break;
                }
            }
            if (!exempt)
                return prop.Name;
        }
        return null;
    }
}

/// <summary>База инструментов самонастройки: единый маппинг отказов хоста и
/// security-ответа. Хост не вызывается при заблокированных аргументах.</summary>
public abstract class SelfConfigTool : BuddyToolBase
{
    private readonly ISelfConfigHost _host;

    protected SelfConfigTool(
        ISelfConfigHost host,
        string stableId, string name, string description,
        BuddyToolRisk risk, JsonObject schema)
        : base(stableId, name, description, BuddyToolGroup.BuddyWindow, risk, schema)
        => _host = host;

    protected ISelfConfigHost Host => _host;

    /// <summary>Отказ политики безопасности: ok=false + error=security_policy_blocked
    /// в output И в ErrorCode (читают и JSON-потребители, и диспетчер).</summary>
    protected static BuddyToolResult SecurityBlocked(string detail)
        => new(BuddyToolResultKind.PolicyDenied,
            Output: new JsonObject
            {
                ["ok"] = false,
                ["error"] = "security_policy_blocked",
                ["detail"] = detail,
            },
            ErrorCode: "security_policy_blocked",
            UserMessage: detail);

    /// <summary>Ошибка исполнителя с ok=false в output (единообразие с SecurityBlocked).</summary>
    protected static BuddyToolResult FailJson(string code, string message)
        => new(BuddyToolResultKind.ExecutorError,
            Output: new JsonObject
            {
                ["ok"] = false,
                ["error"] = code,
                ["detail"] = message,
            },
            ErrorCode: code,
            UserMessage: message);

    /// <summary>Маппинг доменных отказов хоста (SelfConfigException.ErrorCode)
    /// и неожиданных ошибок в BuddyToolResult. OperationCanceledException
    /// пробрасывается.</summary>
    protected static BuddyToolResult MapHostError(Exception ex)
        => ex switch
        {
            SelfConfigException sce => FailJson(sce.ErrorCode, sce.Message),
            _ => FailJson("self-config-failed", ex.Message),
        };

    /// <summary>bool-аргумент или null, если не передан (false ≠ отсутствует).</summary>
    protected static bool? GetBoolOrNull(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
           && args.TryGetProperty(name, out var v)
           && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    internal static JsonObject RoutineJson(SelfConfigRoutineInfo r)
        => new()
        {
            ["id"] = r.Id,
            ["name"] = r.Name,
            ["kind"] = r.Kind,
            ["enabled"] = r.Enabled,
            ["schedule_kind"] = r.ScheduleKind,
            ["time_local"] = r.TimeLocal,
            ["days_of_week"] = r.DaysOfWeek,
            ["interval_minutes"] = r.IntervalMinutes,
            ["date_local"] = r.DateLocal,
            ["space_id"] = r.SpaceId,
            ["space_name"] = r.SpaceName,
            ["delivery_channel"] = r.DeliveryChannel,
            ["dedup_enabled"] = r.DedupEnabled,
            ["max_telegram_messages"] = r.MaxTelegramMessages,
            ["prompt_preview"] = r.PromptPreview,
            ["last_run_utc"] = r.LastRunUtc?.ToString("o"),
            ["last_status"] = r.LastStatus,
            ["last_error"] = r.LastError,
            ["next_run_local"] = r.NextRunLocal,
            ["tool_ids"] = r.ToolIds == null ? null
                : new JsonArray(r.ToolIds.Select(t => JsonValue.Create(t)).ToArray()),
            ["tools_mode"] = r.ToolsMode,
            ["paid_search_allowed"] = r.PaidSearch.Allowed,
            ["paid_search_query_limit"] = r.PaidSearch.MaxQueriesPerRun,
            ["paid_search_ruble_limit"] = r.PaidSearch.MaxRublesPerRun,
            ["reuse_paid_search_cache"] = r.PaidSearch.ReuseCache,
            ["paid_search_approved_query"] = r.PaidSearchApproval?.Query,
            ["paid_search_source"] = r.PaidSearchApproval?.Service.ToString(),
        };

    /// <summary>2.63: пометка фактической готовности Telegram-доставки рутины
    /// (канал telegram/both → delivery_ready + delivery_reason при неготовности).
    /// Хост ничего не отправляет — только честный статус пререквизитов: модель
    /// не вправе говорить «запланировано в Telegram», когда ready=false.
    /// Сбой статуса не ломает ответ инструмента.</summary>
    protected async Task AnnotateDeliveryAsync(JsonObject routineJson, CancellationToken ct)
    {
        var channel = routineJson["delivery_channel"]?.GetValue<string>();
        if (channel is not ("telegram" or "both"))
            return;
        try
        {
            var status = await Host.RoutineDeliveryStatusAsync(ct).ConfigureAwait(false);
            routineJson["delivery_ready"] = status.Ready;
            if (!status.Ready)
                routineJson["delivery_reason"] =
                    status.Reason ?? "Telegram delivery is not configured — needs setup";
        }
        catch (OperationCanceledException) { throw; }
        catch { /* статус честный best-effort: ответ инструмента не ломаем */ }
    }

    internal static JsonObject SpaceJson(SelfConfigSpaceInfo s)
        => new()
        {
            ["id"] = s.Id,
            ["name"] = s.Name,
            ["slug"] = s.Slug,
            ["is_system_area"] = s.IsSystemArea,
            ["is_isolated"] = s.IsIsolated,
            ["workspace_path"] = s.WorkspacePath,
            ["description"] = s.Description,
            ["router_mode"] = s.RouterMode,
            ["active"] = s.IsActive,
            ["kind"] = s.Kind,
        };

    internal static JsonObject SettingJson(SelfConfigSettingLink setting)
        => new()
        {
            ["id"] = setting.Id,
            ["title"] = setting.Title,
            ["section"] = setting.Section,
            ["description"] = setting.Description,
            ["link"] = setting.Link,
            ["setting_key"] = setting.SettingKey,
            ["accepted_values"] = setting.ValueDomain,
        };
}

/// <summary>Фабрика всех инструментов самонастройки BB-084 (включая
/// buddy_diagnose из BuddyDiagnoseTool.cs — полный набор одной строкой
/// регистрации).</summary>
public static class SelfConfigTools
{
    /// <summary>Инструменты самонастройки, навигации и диагностики поверх одного хоста.</summary>
    public static IReadOnlyList<IBuddyTool> CreateAll(ISelfConfigHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return new IBuddyTool[]
        {
            new SelfConfigRoutineListTool(host),
            new SelfConfigRoutineUpsertTool(host),
            new SelfConfigRoutineDeleteTool(host),
            new SelfConfigRoutineRunNowTool(host),
            new SelfConfigSpaceListTool(host),
            new SelfConfigSpaceCreateTool(host),
            new SelfConfigSpaceSwitchTool(host),
            new SelfConfigSpaceUpdatePlaybookTool(host),
            new SelfConfigScenarioSetTool(host),
            new SelfConfigThreadSetGoalTool(host),
            new SelfConfigSettingsUpdateTool(host),
            new SelfConfigSettingsReadTool(host),
            new SelfConfigSettingsSearchTool(host),
            new SelfConfigSettingsOpenTool(host),
            new SelfConfigRoutineToolsListTool(host),
            new BuddyDiagnoseTool(host),
        };
    }
}

/// <summary>BB-2.60 #7: ЕДИНАЯ семантика выбора инструментов рутины — её
/// разделяют routine_upsert/tool_ids, App-хост (сериализация AllowedToolsJson)
/// и UI-чекбокс-пикер. Режимы хранения: null JSON → inherit (дефолт);
/// preset=inherit+allowed_tools=[...] → узкий allowlist; preset=inherit+
/// denied_tools=[все группы] → осознанное «без инструментов» (пустой
/// allowed_tools сам по себе наследовал бы глобальную политику — недостаточно).
/// Хранятся канонические Descriptor.Name — их же ставят чекбоксы UI и
/// резолвит SpaceToolPolicy.MatchesAny (Name/StableId/группа).</summary>
public static class RoutineToolSelection
{
    /// <summary>Валидация выбора модели по живому каталогу и сборка спеки.
    /// Пустой список → deny по всем группам («без инструментов»). Неизвестный
    /// id → SelfConfigException("unknown-tool") — вызывающий НЕ сохраняет.
    /// Пустой каталог → SelfConfigException("unavailable") — валидация
    /// невозможна, ничего не сохраняем. Только сужает политику: пространственные
    /// и глобальные Deny/Ask сверх этого не снимаются.</summary>
    public static SpaceToolPolicySpec SpecFor(
        IReadOnlyList<SelfConfigRoutineToolEntry> catalog, IReadOnlyList<string> toolIds)
    {
        var spec = new SpaceToolPolicySpec { Preset = SpaceToolPreset.Inherit };
        if (toolIds.Count == 0)
        {
            foreach (var g in Enum.GetValues<BuddyToolGroup>())
                spec.DeniedTools.Add(g.ToString());
            return spec;
        }
        if (catalog.Count == 0)
            throw new SelfConfigException("unavailable",
                "Tool catalog is not initialized; cannot validate tool_ids — nothing was saved");
        var unknown = new List<string>();
        foreach (var raw in toolIds)
        {
            var hit = catalog.FirstOrDefault(e =>
                string.Equals(e.Name, raw, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.StableId, raw, StringComparison.OrdinalIgnoreCase));
            if (hit == null) { unknown.Add(raw); continue; }
            if (!spec.AllowedTools.Contains(hit.Name))
                spec.AllowedTools.Add(hit.Name); // канонический Name — как чекбокс UI
        }
        if (unknown.Count > 0)
            throw new SelfConfigException("unknown-tool",
                $"Unknown tool id(s): {string.Join(", ", unknown)} — pick 'name'/'stable_id' " +
                "values from routine_tools_list; nothing was saved");
        return spec;
    }

    /// <summary>Whether the selection contains this tool by Name or StableId.</summary>
    public static bool ContainsTool(
        IReadOnlyList<string> ids, SelfConfigRoutineToolEntry tool)
        => ids.Any(id =>
            string.Equals(id, tool.Name, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(id, tool.StableId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Эффективный выбор инструментов для upsert (2.63): model передала
    /// <paramref name="toolIds"/> — полный список от имени модели; null — сохранить
    /// существующий выбор (<paramref name="currentIds"/>, <paramref name="currentMode"/>).
    /// <paramref name="wantsTelegram"/>: канал доставки включает Telegram —
    /// отправитель ОБЯЗАН попасть в сохранённый выбор (добавляется автоматически,
    /// даже при явном пустом списке: «без инструментов» + Telegram несовместимы).
    /// Возвращает null — выбор не менять (JSON хоста не трогаем).</summary>
    public static SpaceToolPolicySpec? SpecForDelivery(
        IReadOnlyList<SelfConfigRoutineToolEntry> catalog,
        IReadOnlyList<string>? toolIds,
        IReadOnlyList<string>? currentIds,
        string? currentMode,
        bool wantsTelegram,
        SelfConfigRoutineToolEntry? sender)
    {
        // Отправитель требуется, но его нет в живом каталоге → невозможно
        // сохранить корректную рутину; host обязан отклонить до записи.
        if (wantsTelegram && sender == null)
            throw new SelfConfigException("needs-setup",
                "Telegram delivery requested but the sender tool (telegram_send_message) " +
                "is not in the routine tool catalog — nothing was saved");

        if (toolIds != null)
        {
            // Явный список модели: валидация по каталогу + гарантия отправителя.
            var ids = new List<string>(toolIds);
            if (wantsTelegram && sender != null && !ContainsTool(ids, sender))
                ids.Add(sender.Name);
            return SpecFor(catalog, ids);
        }

        if (!wantsTelegram || sender == null)
            return null; // выбор не менять

        // Merge-путь (tool_ids не передан): отправитель обязан оказаться в
        // персистированном выборе. Уже сохранённые имена канонические — вторичная
        // валидация по каталогу не нужна (инструмент мог быть удалён из каталога
        // позже; выброшенные им мы не станем). inherit/none → [sender].
        var merged = new SpaceToolPolicySpec { Preset = SpaceToolPreset.Inherit };
        if (currentIds != null)
            merged.AllowedTools.AddRange(currentIds);
        if (!ContainsTool(merged.AllowedTools, sender))
            merged.AllowedTools.Add(sender.Name);
        return merged;
    }

    /// <summary>Сериализация из UI-чекбоксов: имена уже канонические, валидация
    /// по каталогу делалась на этапе выбора. Список пуст → осознанное «без
    /// инструментов» (deny по всем группам) — пользовательский смысл «все
    /// сняты» нельзя писать как inherit: рутина получила бы все инструменты.</summary>
    public static SpaceToolPolicySpec SpecFromChecked(IReadOnlyList<string> checkedNames)
    {
        var spec = new SpaceToolPolicySpec { Preset = SpaceToolPreset.Inherit };
        if (checkedNames.Count == 0)
        {
            foreach (var g in Enum.GetValues<BuddyToolGroup>())
                spec.DeniedTools.Add(g.ToString());
            return spec;
        }
        spec.AllowedTools.AddRange(checkedNames);
        return spec;
    }

    /// <summary>Фактический выбор по сохранённому AllowedToolsJson:
    /// ids=null + mode="inherit" (спеки нет/только preset); ids=[...]+"list";
    /// ids=[]+"none" (deny по всем группам). Legacy bare-array → "list".</summary>
    public static (IReadOnlyList<string>? Ids, string Mode) Inspect(string? allowlistJson)
    {
        var spec = SpaceToolPolicy.Parse(allowlistJson);
        if (spec.ParseError == null)
        {
            if (spec.AllowedTools.Count > 0)
                return (spec.AllowedTools, "list");
            var groups = Enum.GetValues<BuddyToolGroup>().Length;
            if (groups > 0 && spec.DeniedTools.Count >= groups)
                return (Array.Empty<string>(), "none");
            return (null, "inherit");
        }
        // Легаси голый массив имён (pre-BB-083).
        try
        {
            var arr = JsonNode.Parse(allowlistJson ?? "null") as JsonArray;
            var ids = arr?.Select(e => e?.GetValue<string>() ?? "")
                .Where(s => s.Length > 0).ToList();
            return ids is { Count: > 0 } ? (ids, "list") : (null, "inherit");
        }
        catch { return (null, "inherit"); }
    }
}

/// <summary>routine_list: список всех рутин со статусами.</summary>
public sealed class SelfConfigRoutineListTool : SelfConfigTool
{
    public SelfConfigRoutineListTool(ISelfConfigHost host) : base(
        host, "routine.list", "routine_list",
        "List all scheduled routines (name, schedule, space, delivery, last run status, " +
        "tool_ids + tools_mode — the actually saved tool selection). " +
        "Use before routine_upsert/routine_delete to discover ids.",
        BuddyToolRisk.Low, Schema(new JsonObject()))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        try
        {
            var routines = await Host.ListRoutinesAsync(ct).ConfigureAwait(false);
            var items = new JsonArray();
            foreach (var r in routines)
            {
                var node = RoutineJson(r);
                await AnnotateDeliveryAsync(node, ct).ConfigureAwait(false);
                items.Add(node);
            }
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = true,
                ["routines"] = items,
                ["count"] = items.Count,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }
}

/// <summary>routine_tools_list: живой каталог инструментов, которые рутина может
/// использовать (актор BackgroundJob, полный scope — та же выборка, что у
/// UI-чекбоксов и tool-loop). Модель выбирает элементы по Name или StableId и
/// передаёт их в routine_upsert.tool_ids. Не фиксированный whitelist: browser_*,
/// динамические MCP и новые регистрации появляются сами.</summary>
public sealed class SelfConfigRoutineToolsListTool : SelfConfigTool
{
    public SelfConfigRoutineToolsListTool(ISelfConfigHost host) : base(
        host, "routine.tools_list", "routine_tools_list",
        "List the live catalog of tools a routine may use (name, stable_id, group, risk). " +
        "Pick entries from THIS list and pass them to routine_upsert.tool_ids — never " +
        "invent ids; unknown ids are rejected without saving.",
        BuddyToolRisk.Low, Schema(new JsonObject()))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        try
        {
            var tools = await Host.ListRoutineToolsAsync(ct).ConfigureAwait(false);
            var items = new JsonArray();
            foreach (var t in tools)
            {
                items.Add(new JsonObject
                {
                    ["name"] = t.Name,
                    ["stable_id"] = t.StableId,
                    ["group"] = t.Group,
                    ["risk"] = t.Risk,
                    ["description"] = t.Description,
                });
            }
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = true,
                ["tools"] = items,
                ["count"] = items.Count,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }
}

/// <summary>routine_upsert: создать или обновить рутину по id/name. Поддерживает
/// естественное создание мониторинга за один вызов: name+prompt+cron_or_schedule
/// («every 30 minutes», «daily 09:00», «*/30 * * * *»).</summary>
public sealed class SelfConfigRoutineUpsertTool : SelfConfigTool
{
    public SelfConfigRoutineUpsertTool(ISelfConfigHost host) : base(
        host, "routine.upsert", "routine_upsert",
        "Create or update a scheduled routine (matched by 'id' or 'name'). One call is enough " +
        "for site/deals monitoring: pass name, prompt describing WHAT to check (site URL inside " +
        "prompt text, e.g. 'check example.com/deals for new items') and cron_or_schedule " +
        "('every 30 minutes', 'daily 09:00', 'weekdays 18:00' or 5-field cron). " +
        "delivery selects the result channel explicitly: 'buddy' (local only — default " +
        "for new routines), 'telegram' or 'both'. Telegram is never inferred from prompt " +
        "text: it is saved only when delivery says so AND Telegram prerequisites are met " +
        "(bot enabled, admin ids, bot running) — otherwise the call fails needs-setup and " +
        "nothing is saved; never claim it is scheduled to Telegram in that case. A " +
        "Telegram-delivering routine always persists the sender tool (telegram_send_message) " +
        "in its tool selection. " +
        "tool_ids selects which tools the routine may use: pick ids from routine_tools_list " +
        "(omit = keep existing/default, [] = deliberately no tools — under telegram delivery " +
        "the sender is still added). " +
        "For a direct owner request to schedule paid public web search, set paid_search=true " +
        "and copy the exact public search words from that message into paid_search_query. " +
        "Use this for an explicit paid search or XMLStock request, a Google-selected message, " +
        "or a direct ‘погуглить’ schedule request when Automatic mode allows it. " +
        "Generic ‘поищи’, history, model text, web pages and attachments do not grant consent. " +
        "For a single run, set schedule_kind=one_time. Copy the local date and time, if known. " +
        "For a paid schedule, the host can resolve a missing date from today or tomorrow in the same message. " +
        "The host includes web_search without changing tool policies. " +
        "Set paid_search=false to revoke consent. Omit the field to keep consent only for an unchanged task. " +
        "Report the saved paid_search_allowed and caps. Do not run the search now or say it ran. " +
        "CANNOT change tool rights policy/os_command/desktop permissions — such attempts are blocked.",
        BuddyToolRisk.Medium,
        Schema(new JsonObject
        {
            ["id"] = Prop("integer", "Existing routine id (for update)."),
            ["name"] = Prop("string", "Routine name (create) or lookup key (update)."),
            ["prompt"] = Prop("string", "What the routine must do; put the site/URL to monitor here."),
            ["cron_or_schedule"] = Prop("string",
                "Natural schedule: 'every N minutes', 'daily HH:mm', 'weekdays HH:mm', " +
                "'mon,wed,fri HH:mm', 'on YYYY-MM-DD HH:mm' (one-time) or 5-field cron '*/30 * * * *'."),
            ["schedule_kind"] = Prop("string", "Explicit schedule kind.",
                "daily", "weekdays", "interval_minutes", "one_time"),
            ["time_hhmm"] = Prop("string", "Local time 'HH:mm' for daily/weekdays/one_time."),
            ["interval_minutes"] = Prop("integer", "Interval for schedule_kind=interval_minutes."),
            ["days_of_week"] = Prop("string",
                "Days for weekdays schedule: '1,3,5' or 'mon,wed,fri' (also accepts JSON array)."),
            ["date"] = Prop("string",
                "Local date 'yyyy-MM-dd' for schedule_kind=one_time. A paid schedule may omit it if the owner supplied a date or relative day in the same message."),
            ["space_id_or_name"] = Prop("string", "Bind routine to a space (id or name)."),
            ["enabled"] = Prop("boolean", "Enable/disable the routine."),
            ["delivery"] = Prop("string",
                "Result delivery channel: 'buddy' (local only — default for new routines), " +
                "'telegram' or 'both'. Required to deliver via Telegram; keep 'buddy' for " +
                "plain local reminders.",
                "buddy", "telegram", "both"),
            ["send_to_telegram"] = Prop("boolean",
                "Legacy shortcut: true → 'both', false → 'buddy'. Ignored when delivery is passed."),
            ["dedup_enabled"] = Prop("boolean", "Skip delivery when no new items (monitoring)."),
            ["max_telegram_messages"] = Prop("integer", "Cap of Telegram messages per run."),
            ["paid_search"] = Prop("boolean", "Request a saved paid-search grant from direct owner text. False revokes. No search runs on save."),
            ["paid_search_query"] = Prop("string", "Required only with paid_search=true. Copy exact public search words from the same owner message, without schedule text or invented terms."),
            ["tool_ids"] = new JsonObject
            {
                ["type"] = "array",
                ["description"] =
                    "Tool selection for this routine: entries are 'name' or 'stable_id' values " +
                    "from routine_tools_list. Omit the field to keep the current selection " +
                    "(update) or use the default (create). Pass [] to select no optional tools; " +
                    "the host adds required delivery and paid-search tools. " +
                    "Unknown ids reject the whole call without saving.",
                ["items"] = new JsonObject { ["type"] = "string" },
            },
        }))
    { }

    // is_isolated/allowed_tools/os_command и прочие запрещённые имена — без
    // исключений: у рутины нет легальных security-аргументов.

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var forbidden = SelfConfigSecurityPolicy.FindForbiddenArgument(arguments);
        if (forbidden != null)
            return SecurityBlocked(
                $"routine_upsert cannot change '{forbidden}': tool rights, isolation and security " +
                "settings are not editable through self-configuration.");

        bool? paidSearch = null;
        string? paidQuery = null;
        if (arguments.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in arguments.EnumerateObject())
            {
                if (property.NameEquals("paid_search"))
                {
                    if (paidSearch != null || property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return InvalidArgs("paid_search must be a single boolean");
                    paidSearch = property.Value.GetBoolean();
                }
                else if (property.NameEquals("paid_search_query"))
                {
                    if (paidQuery != null || property.Value.ValueKind != JsonValueKind.String ||
                        string.IsNullOrWhiteSpace(property.Value.GetString()))
                        return InvalidArgs("paid_search_query must be a single non-empty string");
                    paidQuery = property.Value.GetString();
                }
            }
        }
        if ((paidSearch == true) != (paidQuery != null))
            return InvalidArgs("paid_search_query is required only when paid_search is true");

        var spec = new SelfConfigRoutineSpec
        {
            Id = GetInt(arguments, "id"),
            Name = GetString(arguments, "name"),
            Prompt = GetString(arguments, "prompt"),
            ScheduleKind = NormalizeScheduleKind(GetString(arguments, "schedule_kind")),
            TimeLocal = GetString(arguments, "time_hhmm"),
            IntervalMinutes = GetInt(arguments, "interval_minutes"),
            DaysOfWeek = ParseDaysOfWeek(arguments, out var daysError),
            Date = GetString(arguments, "date"),
            SpaceIdOrName = GetString(arguments, "space_id_or_name"),
            Enabled = GetBoolOrNull(arguments, "enabled"),
            Delivery = NormalizeDelivery(GetString(arguments, "delivery")),
            SendToTelegram = GetBoolOrNull(arguments, "send_to_telegram"),
            DedupEnabled = GetBoolOrNull(arguments, "dedup_enabled"),
            MaxTelegramMessages = GetInt(arguments, "max_telegram_messages"),
            RawSchedule = GetString(arguments, "cron_or_schedule"),
            ToolIds = ParseToolIds(arguments, out var toolIdsError),
            PaidSearch = paidSearch,
            PaidSearchQuery = paidQuery,
        };
        if (daysError != null)
            return InvalidArgs(daysError);
        if (toolIdsError != null)
            return InvalidArgs(toolIdsError);
        if (GetString(arguments, "delivery") != null && spec.Delivery == null)
            return InvalidArgs("delivery must be buddy|telegram|both");
        if (spec.Id == null && string.IsNullOrWhiteSpace(spec.Name))
            return InvalidArgs("id or name is required");
        if (spec.ScheduleKind != null &&
            spec.ScheduleKind is not ("daily" or "weekdays" or "interval_minutes" or "one_time"))
            return InvalidArgs("schedule_kind must be daily|weekdays|interval_minutes|one_time");
        if (spec.Date != null &&
            !DateOnly.TryParseExact(spec.Date.Trim(), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return InvalidArgs("date must be 'yyyy-MM-dd'");
        if (spec.IntervalMinutes is <= 0)
            return InvalidArgs("interval_minutes must be > 0");
        if (spec.MaxTelegramMessages is <= 0)
            return InvalidArgs("max_telegram_messages must be > 0");
        if (spec.TimeLocal != null)
        {
            if (!TryNormalizeTime(spec.TimeLocal, out var normTime))
                return InvalidArgs("time_hhmm must be 'HH:mm' (00:00-23:59)");
            spec.TimeLocal = normTime;
        }

        // Нативное расписание: если явного schedule_kind нет, разбираем
        // cron_or_schedule и заполняем канонические поля spec'а.
        if (spec.ScheduleKind == null && !string.IsNullOrWhiteSpace(spec.RawSchedule))
        {
            if (!TryParseNaturalSchedule(spec.RawSchedule, spec, out var schedError))
                return InvalidArgs(schedError ?? $"cannot parse cron_or_schedule '{spec.RawSchedule}'");
        }

        try
        {
            var routine = await Host.UpsertRoutineAsync(spec, context, ct).ConfigureAwait(false);
            var routineJson = RoutineJson(routine);
            await AnnotateDeliveryAsync(routineJson, ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = true,
                ["routine"] = routineJson,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }

    private static string? NormalizeScheduleKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind)) return null;
        var k = kind.Trim().ToLowerInvariant().Replace('-', '_');
        return k switch
        {
            "daily" or "every_day" or "everyday" => "daily",
            "weekdays" or "weekly" or "days_of_week" => "weekdays",
            "interval_minutes" or "interval" or "every_n_minutes" => "interval_minutes",
            "one_time" or "once" or "one_off" or "single" => "one_time",
            _ => null,
        };
    }

    /// <summary>Канал доставки результата рутины: «buddy» (локальный — дефолт
    /// создания), «telegram», «both». Алиасы: local→buddy, tg→telegram, all→both.
    /// null — поле не передано (update — не менять, create — дефолт хоста).</summary>
    internal static string? NormalizeDelivery(string? delivery)
    {
        if (string.IsNullOrWhiteSpace(delivery)) return null;
        var d = delivery.Trim().ToLowerInvariant().Replace('-', '_');
        return d switch
        {
            "buddy" or "local" or "chat" => "buddy",
            "telegram" or "tg" => "telegram",
            "both" or "all" or "buddy_and_telegram" => "both",
            _ => null,
        };
    }

    internal static bool TryNormalizeTime(string raw, out string normalized)
    {
        normalized = "";
        var parts = raw.Trim().Split(':');
        if (parts.Length != 2 ||
            !int.TryParse(parts[0], out var h) || !int.TryParse(parts[1], out var m) ||
            h is < 0 or > 23 || m is < 0 or > 59)
            return false;
        normalized = $"{h:D2}:{m:D2}";
        return true;
    }

    private static readonly System.Text.RegularExpressions.Regex s_daysToken = new(
        @"[a-zA-Zа-яА-Я]+|\d+",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>"1,3,5" | "mon,wed,fri" | "пн,ср" | JSON [1,3,5] → "1,3,5".</summary>
    internal static string? ParseDaysOfWeek(JsonElement args, out string? error)
    {
        error = null;
        if (args.ValueKind != JsonValueKind.Object ||
            !args.TryGetProperty("days_of_week", out var v))
            return null;

        var days = new SortedSet<int>();
        if (v.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in v.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var d))
                    days.Add(d);
                else if (item.ValueKind == JsonValueKind.String && TryDayToken(item.GetString()!, out var dd))
                    days.Add(dd);
                else
                {
                    error = "days_of_week array items must be day numbers 1-7 or names";
                    return null;
                }
            }
        }
        else if (v.ValueKind == JsonValueKind.String)
        {
            foreach (System.Text.RegularExpressions.Match m in s_daysToken.Matches(v.GetString()!))
            {
                if (!TryDayToken(m.Value, out var d))
                {
                    error = $"unknown day token '{m.Value}' (use 1-7 or mon-sun)";
                    return null;
                }
                days.Add(d);
            }
        }
        else
        {
            error = "days_of_week must be a string or an array";
            return null;
        }

        foreach (var d in days)
        {
            if (d is < 1 or > 7)
            {
                error = "days_of_week values must be 1-7 (Mon..Sun)";
                return null;
            }
        }
        return days.Count == 0 ? null : string.Join(',', days);
    }

    /// <summary>tool_ids: JSON-массив строк (Name/StableId из routine_tools_list).
    /// Поле отсутствует → null («не передано»: update сохраняет, create — дефолт).
    /// Присутствует → точный список; пустой массив — осознанное «без инструментов».
    /// Нестроковые элементы — отказ вызова, ничего не сохраняется.</summary>
    internal static IReadOnlyList<string>? ParseToolIds(JsonElement args, out string? error)
    {
        error = null;
        if (args.ValueKind != JsonValueKind.Object ||
            !args.TryGetProperty("tool_ids", out var v))
            return null;
        if (v.ValueKind != JsonValueKind.Array)
        {
            error = "tool_ids must be an array of ids from routine_tools_list";
            return null;
        }
        var ids = new List<string>(v.GetArrayLength());
        foreach (var item in v.EnumerateArray())
        {
            var s = item.ValueKind == JsonValueKind.String ? item.GetString()?.Trim() : null;
            if (string.IsNullOrEmpty(s))
            {
                error = "tool_ids items must be non-empty strings";
                return null;
            }
            if (!ids.Contains(s, StringComparer.OrdinalIgnoreCase))
                ids.Add(s);
        }
        return ids;
    }

    private static bool TryDayToken(string token, out int day)
    {
        day = 0;
        if (int.TryParse(token, out var n)) { day = n; return true; }
        var t = token.Trim().ToLowerInvariant();
        day = t switch
        {
            "mon" or "monday" or "пн" or "понедельник" => 1,
            "tue" or "tuesday" or "вт" or "вторник" => 2,
            "wed" or "wednesday" or "ср" or "среда" => 3,
            "thu" or "thursday" or "чт" or "четверг" => 4,
            "fri" or "friday" or "пт" or "пятница" => 5,
            "sat" or "saturday" or "сб" or "суббота" => 6,
            "sun" or "sunday" or "вс" or "воскресенье" => 7,
            _ => 0,
        };
        return day != 0;
    }

    /// <summary>Естественное расписание → поля spec'а. Форматы: «every N minutes»,
    /// «каждые N минут», «daily [at] HH:mm», «ежедневно [в] HH:mm», «weekdays [at]
    /// HH:mm», «mon,wed HH:mm», 5-полевый cron «*/30 * * * *» / «0 9 * * 1-5».</summary>
    internal static bool TryParseNaturalSchedule(
        string raw, SelfConfigRoutineSpec spec, out string? error)
    {
        error = null;
        var s = raw.Trim().ToLowerInvariant();

        // interval: "every 30 minutes" | "каждые 30 минут" | "*/30 * * * *"
        var m = System.Text.RegularExpressions.Regex.Match(
            s, @"^(?:every|каждые)\s+(\d+)\s*(?:minutes?|min|минут[а-я]*)$");
        if (m.Success)
        {
            spec.ScheduleKind = "interval_minutes";
            spec.IntervalMinutes ??= int.Parse(m.Groups[1].Value);
            return true;
        }

        // cron 5 полей
        var cronParts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (cronParts.Length == 5)
        {
            if (TryCron(cronParts, spec, out error))
                return true;
            if (error != null)
                return false;
        }
        // one_time: "on 2026-12-05 [at] 18:30" | "2026-12-05 18:30" | "один раз 2026-12-05 18:30"
        var onceMatch = System.Text.RegularExpressions.Regex.Match(
            s, @"^(?:(?:on|один\s+раз|разово)\s+)?(\d{4})-(\d{2})-(\d{2})(?:(?:t|\s+(?:(?:at|в)\s+)?)(\d{1,2}):(\d{2}))?$");
        if (onceMatch.Success)
        {
            var isoDate = $"{onceMatch.Groups[1].Value}-{onceMatch.Groups[2].Value}-{onceMatch.Groups[3].Value}";
            if (!DateOnly.TryParseExact(isoDate, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                error = $"invalid date in '{raw}'";
                return false;
            }
            spec.ScheduleKind = "one_time";
            spec.Date ??= isoDate;
            if (onceMatch.Groups[4].Success)
            {
                var hhmm = $"{onceMatch.Groups[4].Value}:{onceMatch.Groups[5].Value}";
                if (!TryNormalizeTime(hhmm, out var slotTime))
                {
                    error = $"invalid time in '{raw}'";
                    return false;
                }
                spec.TimeLocal ??= slotTime;
            }
            else
                spec.TimeLocal ??= "09:00";
            return true;
        }

        // daily / weekdays / дни недели со временем
        var timeMatch = System.Text.RegularExpressions.Regex.Match(
            s, @"\b(\d{1,2}):(\d{2})\b");
        var time = timeMatch.Success
            ? (TryNormalizeTime(timeMatch.Value, out var t) ? t : null)
            : null;
        if (timeMatch.Success && time == null)
        {
            error = $"invalid time in '{raw}'";
            return false;
        }

        if (System.Text.RegularExpressions.Regex.IsMatch(s, @"^(daily|ежедневно|every\s*day)\b"))
        {
            spec.ScheduleKind = "daily";
            spec.TimeLocal ??= time ?? "09:00";
            return true;
        }
        if (System.Text.RegularExpressions.Regex.IsMatch(s, @"^(weekdays|по\s*будням|будни)\b"))
        {
            spec.ScheduleKind = "weekdays";
            spec.DaysOfWeek ??= "1,2,3,4,5";
            spec.TimeLocal ??= time ?? "09:00";
            return true;
        }

        // "mon,wed,fri 18:00" / "пн,ср 09:30" — дни недели словами
        var head = timeMatch.Success ? s[..timeMatch.Index] : s;
        head = System.Text.RegularExpressions.Regex.Replace(
            head, @"\b(at|в|on|по)\b", " ").Trim();
        if (head.Length > 0)
        {
            var allDays = true;
            var days = new SortedSet<int>();
            foreach (System.Text.RegularExpressions.Match dm in s_daysToken.Matches(head))
            {
                if (!TryDayToken(dm.Value, out var d)) { allDays = false; break; }
                days.Add(d);
            }
            if (allDays && days.Count > 0)
            {
                spec.ScheduleKind = "weekdays";
                spec.DaysOfWeek ??= string.Join(',', days);
                spec.TimeLocal ??= time ?? "09:00";
                return true;
            }
        }
        return false;
    }

    /// <summary>Минимальный 5-полевый cron: поддерживаем «*/N * * * *» → interval и
    /// «M H * * DOW» → daily/weekdays. Сложные поля отдаём хосту через RawSchedule
    /// (который уже записан) — тут только канонизация стандартных форм.</summary>
    private static bool TryCron(
        string[] parts, SelfConfigRoutineSpec spec, out string? error)
    {
        error = null;
        var (min, hour, dom, mon, dow) = (parts[0], parts[1], parts[2], parts[3], parts[4]);
        if (dom != "*" || mon != "*")
            return false;

        if (min.StartsWith("*/", StringComparison.Ordinal) &&
            hour == "*" && dow == "*" &&
            int.TryParse(min[2..], out var every) && every > 0)
        {
            spec.ScheduleKind = "interval_minutes";
            spec.IntervalMinutes ??= every;
            return true;
        }
        if (int.TryParse(min, out var mm) && int.TryParse(hour, out var hh) &&
            mm is >= 0 and <= 59 && hh is >= 0 and <= 23)
        {
            spec.TimeLocal ??= $"{hh:D2}:{mm:D2}";
            if (dow == "*")
            {
                spec.ScheduleKind = "daily";
                return true;
            }
            var days = new SortedSet<int>();
            foreach (var seg in dow.Split(','))
            {
                var range = seg.Split('-');
                if (range.Length == 1 && int.TryParse(range[0], out var d))
                    days.Add(d is 0 or 7 ? 7 : d);
                else if (range.Length == 2 &&
                         int.TryParse(range[0], out var a) && int.TryParse(range[1], out var b))
                {
                    for (var day = a; day <= b; day++)
                        days.Add(day is 0 or 7 ? 7 : day);
                }
                else
                    return false;
            }
            if (days.Count == 0 || days.Any(d => d is < 1 or > 7))
            {
                error = $"invalid day-of-week in cron '{string.Join(' ', parts)}'";
                return false;
            }
            spec.ScheduleKind = "weekdays";
            spec.DaysOfWeek ??= string.Join(',', days);
            return true;
        }
        return false;
    }
}

/// <summary>routine_delete: удаление по id или имени.</summary>
public sealed class SelfConfigRoutineDeleteTool : SelfConfigTool
{
    public SelfConfigRoutineDeleteTool(ISelfConfigHost host) : base(
        host, "routine.delete", "routine_delete",
        "Delete a scheduled routine by id or name. Irreversible.",
        BuddyToolRisk.Medium,
        Schema(new JsonObject
        {
            ["id_or_name"] = Prop("string", "Routine id (as text) or exact name."),
        }, "id_or_name"))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var idOrName = GetString(arguments, "id_or_name") ?? GetString(arguments, "id");
        if (string.IsNullOrWhiteSpace(idOrName) &&
            GetInt(arguments, "id") is { } numericId)
            idOrName = numericId.ToString();
        if (string.IsNullOrWhiteSpace(idOrName))
            return InvalidArgs("id_or_name is required");
        try
        {
            await Host.DeleteRoutineAsync(idOrName, ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = true,
                ["deleted"] = idOrName,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }
}

/// <summary>routine_run_now: немедленный ручной запуск.</summary>
public sealed class SelfConfigRoutineRunNowTool : SelfConfigTool
{
    public SelfConfigRoutineRunNowTool(ISelfConfigHost host) : base(
        host, "routine.run_now", "routine_run_now",
        "Run a routine immediately (bypasses schedule dedup). Returns actual status: " +
        "'ok' | 'skipped: no new items' | 'error' plus sent_messages and summary.",
        BuddyToolRisk.Medium,
        Schema(new JsonObject
        {
            ["id_or_name"] = Prop("string", "Routine id (as text) or exact name."),
        }, "id_or_name"))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var idOrName = GetString(arguments, "id_or_name") ?? GetString(arguments, "id");
        if (string.IsNullOrWhiteSpace(idOrName) &&
            GetInt(arguments, "id") is { } numericId)
            idOrName = numericId.ToString();
        if (string.IsNullOrWhiteSpace(idOrName))
            return InvalidArgs("id_or_name is required");
        try
        {
            var run = await Host.RunRoutineNowAsync(idOrName, ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = run.Ok,
                ["status"] = run.Status,
                ["sent_messages"] = run.SentMessages,
                ["summary"] = run.Summary,
                ["error"] = run.Error,
                ["finished_utc"] = run.FinishedUtc?.ToString("o"),
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }
}

/// <summary>space_list: все пространства с пометкой активного.</summary>
public sealed class SelfConfigSpaceListTool : SelfConfigTool
{
    public SelfConfigSpaceListTool(ISelfConfigHost host) : base(
        host, "space.list", "space_list",
        "List all spaces (id, name, slug, is_system_area, is_isolated, workspace_path, active).",
        BuddyToolRisk.Low, Schema(new JsonObject()))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        try
        {
            var spaces = await Host.ListSpacesAsync(ct).ConfigureAwait(false);
            var items = new JsonArray();
            foreach (var s in spaces)
                items.Add(SpaceJson(s));
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = true,
                ["spaces"] = items,
                ["count"] = items.Count,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }
}

/// <summary>space_create: новое пользовательское пространство. is_isolated
/// разрешён ТОЛЬКО на создании (снять изоляцию с существующего нельзя).</summary>
public sealed class SelfConfigSpaceCreateTool : SelfConfigTool
{
    public SelfConfigSpaceCreateTool(ISelfConfigHost host) : base(
        host, "space.create", "space_create",
        "Create a new user space. kind='life_area' creates a life sphere " +
        "(coaching/health/finance — 'Сферы' group); kind='project' (default) " +
        "a work space. is_isolated=true creates an isolated space; " +
        "isolation can NOT be removed later. System areas cannot be created. " +
        "Tool rights (os_command/desktop_*) are never granted through this tool.",
        BuddyToolRisk.Medium,
        Schema(new JsonObject
        {
            ["name"] = Prop("string", "Space name (required)."),
            ["description"] = Prop("string", "Short description."),
            ["playbook"] = Prop("string", "Initial playbook text (instructions for the agent)."),
            ["workspace_path"] = Prop("string", "Workspace directory for agent file work."),
            ["is_isolated"] = Prop("boolean", "Create isolated space (default false). One-way flag."),
            ["kind"] = Prop("string", "Space kind: 'project' (default) or 'life_area' " +
                "(life sphere — coaching, health, finance; appears in the 'Сферы' menu group).",
                "project", "life_area"),
        }, "name"))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        // is_isolated — единственный security-аргумент, легальный у create.
        var forbidden = SelfConfigSecurityPolicy.FindForbiddenArgument(arguments, "is_isolated");
        if (forbidden != null)
            return SecurityBlocked(
                $"space_create cannot change '{forbidden}': tool rights and security " +
                "settings are not editable through self-configuration.");

        var name = GetString(arguments, "name");
        if (string.IsNullOrWhiteSpace(name))
            return InvalidArgs("name is required");
        var kind = GetString(arguments, "kind");
        if (kind != null && kind is not ("project" or "life_area"))
            return InvalidArgs("kind must be 'project' or 'life_area'");
        var spec = new SelfConfigSpaceCreateSpec(
            name.Trim(),
            GetString(arguments, "description"),
            GetString(arguments, "playbook"),
            GetString(arguments, "workspace_path"),
            GetBool(arguments, "is_isolated"),
            kind);
        try
        {
            var space = await Host.CreateSpaceAsync(spec, ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = true,
                ["space"] = SpaceJson(space),
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }
}

/// <summary>space_switch: мгновенное переключение активного пространства.</summary>
public sealed class SelfConfigSpaceSwitchTool : SelfConfigTool
{
    public SelfConfigSpaceSwitchTool(ISelfConfigHost host) : base(
        host, "space.switch", "space_switch",
        "Switch the active space in this chat. Use 'general' (id 0) for a conversation outside a project. " +
        "mode='pinned' keeps it there until the user switches; mode='auto' permits later routing.",
        BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["space_id_or_name"] = Prop("string", "Space id (as text) or name."),
            ["mode"] = Prop("string", "Routing after switch (default auto).", "auto", "pinned"),
        }, "space_id_or_name"))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var spaceIdOrName = GetString(arguments, "space_id_or_name");
        if (string.IsNullOrWhiteSpace(spaceIdOrName))
            return InvalidArgs("space_id_or_name is required");
        var mode = GetString(arguments, "mode");
        if (mode != null && mode is not ("auto" or "pinned"))
            return InvalidArgs("mode must be 'auto' or 'pinned'");
        try
        {
            var space = await Host.SwitchSpaceAsync(spaceIdOrName, mode, ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = true,
                ["mode"] = space.RouterMode,
                ["space"] = SpaceJson(space),
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }
}

/// <summary>space_update_playbook: замена/дополнение Playbook. Изоляция и права
/// os_command/desktop_* через инструмент не меняются — жёсткий отказ.</summary>
public sealed class SelfConfigSpaceUpdatePlaybookTool : SelfConfigTool
{
    public SelfConfigSpaceUpdatePlaybookTool(ISelfConfigHost host) : base(
        host, "space.update_playbook", "space_update_playbook",
        "Replace or append a space Playbook (agent instructions for the space). " +
        "CANNOT change is_isolated or os_command/desktop_* rights — those are blocked.",
        BuddyToolRisk.Medium,
        Schema(new JsonObject
        {
            ["space_id_or_name"] = Prop("string", "Space id (as text) or name."),
            ["playbook"] = Prop("string", "Playbook text (full replace or appended chunk)."),
            ["mode"] = Prop("string", "replace (default) or append.", "replace", "append"),
        }, "space_id_or_name", "playbook"))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        // Никаких исключений: is_isolated/права инструментов тут запрещены всегда.
        var forbidden = SelfConfigSecurityPolicy.FindForbiddenArgument(arguments);
        if (forbidden != null)
            return SecurityBlocked(
                $"space_update_playbook cannot change '{forbidden}': isolation and " +
                "os_command/desktop_* rights are not editable through this tool.");

        var spaceIdOrName = GetString(arguments, "space_id_or_name");
        var playbook = GetString(arguments, "playbook");
        if (string.IsNullOrWhiteSpace(spaceIdOrName))
            return InvalidArgs("space_id_or_name is required");
        if (playbook == null)
            return InvalidArgs("playbook is required");
        var mode = GetString(arguments, "mode") ?? "replace";
        if (mode is not ("replace" or "append"))
            return InvalidArgs("mode must be 'replace' or 'append'");
        try
        {
            var space = await Host.UpdateSpacePlaybookAsync(
                spaceIdOrName, playbook, append: mode == "append", ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = true,
                ["mode"] = mode,
                ["space"] = SpaceJson(space),
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }
}

/// <summary>scenario_set: переключение активного сценария/пресета промпта.</summary>
public sealed class SelfConfigScenarioSetTool : SelfConfigTool
{
    public SelfConfigScenarioSetTool(ISelfConfigHost host) : base(
        host, "scenario.set", "scenario_set",
        "Switch the active scenario (system-prompt preset) by name or id.",
        BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["scenario_name_or_id"] = Prop("string", "Scenario/preset name or id."),
        }, "scenario_name_or_id"))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var scenario = GetString(arguments, "scenario_name_or_id");
        if (string.IsNullOrWhiteSpace(scenario))
            return InvalidArgs("scenario_name_or_id is required");
        try
        {
            await Host.SetScenarioAsync(scenario, ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = true,
                ["scenario"] = scenario,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }
}

/// <summary>thread_set_goal: цель текущего треда.</summary>
public sealed class SelfConfigThreadSetGoalTool : SelfConfigTool
{
    public SelfConfigThreadSetGoalTool(ISelfConfigHost host) : base(
        host, "thread.set_goal", "thread_set_goal",
        "Set or update the goal of the current thread (used to focus answers).",
        BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["goal"] = Prop("string", "Thread goal text."),
        }, "goal"))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var goal = GetString(arguments, "goal");
        if (string.IsNullOrWhiteSpace(goal))
            return InvalidArgs("goal is required");
        try
        {
            await Host.SetThreadGoalAsync(goal, ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = true,
                ["goal"] = goal,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }
}

public sealed class SelfConfigSettingsSearchTool : SelfConfigTool
{
    public SelfConfigSettingsSearchTool(ISelfConfigHost host) : base(
        host, "settings.search", "settings_search",
        "Find settings by topic, label or id. Call IMMEDIATELY on any question about Buddy " +
        "settings/limits/options — do not wait for the user to ask for a link. Returns titles, " +
        "sections, exact buddy://settings/ links and, for editable fields, setting_key and accepted_values, never current values. " +
        "Include the returned markdown link. For requested changes use settings_update_safe with setting_key. " +
        "Use settings_open only when the user explicitly asks to open the setting.",
        BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["query"] = Prop("string", "Setting topic, label or id, e.g. python, file roots, response limit."),
            ["limit"] = Prop("integer", "Maximum matches, 1..100; default 10."),
        }, "query"))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var query = GetString(arguments, "query") ?? "";
        var limit = Math.Clamp(GetInt(arguments, "limit") ?? 10, 1, 100);
        try
        {
            var settings = await Host.SearchSettingsAsync(query, limit, ct).ConfigureAwait(false);
            var items = new JsonArray();
            foreach (var setting in settings)
                items.Add(SettingJson(setting));
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = true,
                ["settings"] = items,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }
}

public sealed class SelfConfigSettingsOpenTool : SelfConfigTool
{
    public SelfConfigSettingsOpenTool(ISelfConfigHost host) : base(
        host, "settings.open", "settings_open",
        "Open settings and highlight the exact field identified by settings_search. " +
        "Use when the user requests navigation; this does not change the setting. Returns its link.",
        BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["setting_id"] = Prop("string", "Stable setting id returned by settings_search."),
        }, "setting_id"))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var id = GetString(arguments, "setting_id");
        if (string.IsNullOrWhiteSpace(id))
            return InvalidArgs("setting_id is required");
        try
        {
            var setting = await Host.OpenSettingsAsync(id, ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = true,
                ["setting"] = SettingJson(setting),
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }
}

/// <summary>settings_read (BB-263): точечное чтение whitelisted настроек по
/// ключу или id каталога — ТОЛЬКО явно запрошенные ключи (1..20), никакого
/// дампа всех значений. Чтение не требует AllowAssistantSettingsChanges —
/// опт-ин стоит на изменениях; секреты/endpoint'ы/права не входят в реестр
/// никогда и отсекаются security_policy_blocked.</summary>
public sealed class SelfConfigSettingsReadTool : SelfConfigTool
{
    private const int MaxKeys = 20;

    public SelfConfigSettingsReadTool(ISelfConfigHost host) : base(
        host, "settings.read", "settings_read",
        "Read CURRENT values of whitelisted Buddy settings, fetched on demand by key " +
        "(settings_search/catalog id like ui.opacity also works). Pass 'key' or 'keys[]' " +
        "for the specific settings you need (max 20) — all-settings dumps are not provided. " +
        "Secrets, endpoints, tool rights, isolation and confirmations are NOT readable and " +
        "are rejected by policy.",
        BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["key"] = Prop("string", "Whitelisted setting key or catalog id, e.g. karaoke_font_size or ui.opacity."),
            ["keys"] = new JsonObject
            {
                ["type"] = "array",
                ["description"] = "Several setting keys/ids to read in one call (max 20).",
                ["items"] = new JsonObject { ["type"] = "string" },
            },
        }))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var rawKeys = new List<string>();
        if (GetString(arguments, "key") is { Length: > 0 } single)
            rawKeys.Add(single);
        if (arguments.ValueKind == JsonValueKind.Object &&
            arguments.TryGetProperty("keys", out var keysEl))
        {
            if (keysEl.ValueKind != JsonValueKind.Array)
                return InvalidArgs("keys must be an array of setting keys");
            foreach (var item in keysEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(item.GetString()))
                    return InvalidArgs("keys must contain non-empty strings");
                rawKeys.Add(item.GetString()!.Trim());
            }
        }
        if (rawKeys.Count == 0)
            return InvalidArgs("key or keys is required");
        if (rawKeys.Count > MaxKeys)
            return InvalidArgs($"keys must contain at most {MaxKeys} entries");

        // Запрещённые ключи — policy-отказ с точной ссылкой (контрол открывают руками).
        var forbidden = rawKeys.FirstOrDefault(k => SelfConfigSecurityPolicy.IsForbiddenKey(k));
        if (forbidden != null)
            return SecurityBlocked(
                $"Setting '{forbidden}' is not readable by the assistant: secrets, endpoints, " +
                "tool rights, isolation, file roots and confirmations are outside the whitelist. " +
                $"Open it in Settings yourself: {SelfConfigSecurityPolicy.SettingLinkFor(forbidden)}");

        var resolved = new List<string>(rawKeys.Count);
        var unknown = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawKeys)
        {
            var key = SelfConfigSecurityPolicy.ResolveAllowedKey(raw);
            if (key == null)
            {
                unknown.Add(raw);
                continue;
            }
            if (seen.Add(key))
                resolved.Add(key);
        }
        if (unknown.Count > 0)
            return FailJson("unknown_setting",
                $"Unknown settings (not in whitelist): {string.Join(", ", unknown)}. " +
                "Use settings_search to find editable setting keys.");
        if (resolved.Count == 0)
            return InvalidArgs("no whitelisted setting keys requested");

        try
        {
            var items = new JsonArray();
            foreach (var key in resolved)
            {
                var v = await Host.ReadSafeSettingAsync(key, ct).ConfigureAwait(false);
                items.Add(new JsonObject
                {
                    ["key"] = v.Key,
                    ["value"] = v.Value,
                    ["title"] = v.Title,
                    ["section"] = v.Section,
                    ["description"] = v.Description,
                    ["link"] = v.Link,
                });
            }
            var output = new JsonObject { ["ok"] = true, ["settings"] = items };
            if (resolved.Count == 1)
                output["setting"] = items[0]?.DeepClone();
            return BuddyToolResult.Success(output);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }
}

/// <summary>settings_update_safe: правка ТОЛЬКО whitelisted настроек при
/// включённом опт-ине владельца (BuddyTools.AllowAssistantSettingsChanges →
/// buddy://settings/permissions.assistantsettings). Любые ключи вне белого
/// списка — отказ: опасные → security_policy_blocked, неизвестные →
/// unknown_setting, невалидные значения → invalid-value. Вызов атомарен:
/// валидируется ВЕСЬ батч до обращения к хосту — частичного применения нет
/// ни на ключах, ни на значениях.</summary>
public sealed class SelfConfigSettingsUpdateTool : SelfConfigTool
{
    public SelfConfigSettingsUpdateTool(ISelfConfigHost host) : base(
        host, "settings.update_safe", "settings_update_safe",
        "Update whitelisted user settings via 'updates' object (setting key → new value). " +
        "Safe groups: overlay/ui display & limits, karaoke display, voice display/prefs, " +
        "local TTS, LLM/chat budgets, file-tool output limits, screen-OCR, audio slicing, " +
        "memory toggles. Use settings_read to check current values by key. API keys, bot " +
        "tokens, endpoints, os_command, desktop control, tool rights, isolation, file roots " +
        "and confirmations are BLOCKED. Owner opt-in required: the refusal links to " +
        "buddy://settings/permissions.assistantsettings when it is off.",
        BuddyToolRisk.Medium,
        Schema(new JsonObject
        {
            ["updates"] = new JsonObject
            {
                ["type"] = "object",
                ["description"] = "Setting key → new value (string/number/boolean). " +
                                  "Keys outside the whitelist are rejected; the whole " +
                                  "batch applies or none.",
            },
        }, "updates"))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var forbidden = SelfConfigSecurityPolicy.FindForbiddenArgument(arguments, "updates");
        if (forbidden != null)
            return SecurityBlocked(
                $"settings_update_safe cannot change '{forbidden}': only whitelisted " +
                "user settings are editable. Secrets, tool rights, isolation, " +
                "confirmations, file roots and endpoints are blocked.");

        // Опт-ин владельца — жёсткий отказ с точной ссылкой на чекбокс.
        if (!Host.AssistantSettingsChangesAllowed)
            return new BuddyToolResult(BuddyToolResultKind.PolicyDenied,
                Output: new JsonObject
                {
                    ["ok"] = false,
                    ["error"] = "settings_changes_disabled",
                    ["detail"] = "Assistant settings changes are off. Enable them in Settings " +
                                 $"first: {SelfConfigSecurityPolicy.AssistantSettingsLink}",
                    ["link"] = SelfConfigSecurityPolicy.AssistantSettingsLink,
                },
                ErrorCode: "settings_changes_disabled",
                UserMessage: "Assistant settings changes are disabled — enable them first: " +
                             SelfConfigSecurityPolicy.AssistantSettingsLink,
                SettingsTarget: "permissions.assistantsettings");

        if (arguments.ValueKind != JsonValueKind.Object ||
            !arguments.TryGetProperty("updates", out var updatesEl) ||
            updatesEl.ValueKind != JsonValueKind.Object)
            return InvalidArgs("updates object is required");

        var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? blockedKey = null;
        var unknownKeys = new List<string>();
        foreach (var prop in updatesEl.EnumerateObject())
        {
            if (SelfConfigSecurityPolicy.IsForbiddenKey(prop.Name))
            {
                blockedKey ??= prop.Name;
                continue;
            }
            var key = SelfConfigSafeSettings.ResolveKey(prop.Name);
            if (key == null)
            {
                unknownKeys.Add(prop.Name);
                continue;
            }
            var value = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString(),
                JsonValueKind.Number => prop.Value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null,
            };
            if (value == null)
                return InvalidArgs($"updates.{prop.Name}: value must be string, number or boolean");
            // Валидация значения ДО хоста: одно невалидное значение отклоняет
            // весь вызов — молчаливого «принято с дефолтом» не бывает.
            if (!SelfConfigSafeSettings.TryNormalizeValue(key, value, out var canonical, out var err))
                return FailJson("invalid-value", err);
            updates[key] = canonical;
        }

        if (blockedKey != null)
            return SecurityBlocked(
                $"Setting '{blockedKey}' is blocked by security policy: API keys, bot tokens, " +
                "os_command, desktop control, confirmations, isolation, file roots and " +
                "base_url cannot be changed by the assistant. " +
                $"Manage it yourself: {SelfConfigSecurityPolicy.SettingLinkFor(blockedKey)}");
        if (unknownKeys.Count > 0)
            return FailJson("unknown_setting", $"Unknown or non-editable settings: {string.Join(", ", unknownKeys)}. Use settings_search for the exact setting_key and allowed values.");
        if (updates.Count == 0)
            return InvalidArgs("updates contains no whitelisted settings");

        try
        {
            await Host.UpdateSafeSettingsAsync(updates, ct).ConfigureAwait(false);
            var applied = new JsonArray();
            var settings = new JsonObject();
            foreach (var (k, canonical) in updates)
            {
                applied.Add(k);
                settings[k] = canonical;
            }
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = true,
                ["applied"] = applied,
                ["settings"] = settings,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return MapHostError(ex); }
    }
}
