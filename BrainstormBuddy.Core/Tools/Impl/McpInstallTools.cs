using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Config;
using BrainstormBuddy.Core.Mcp.Catalog;
using BrainstormBuddy.Core.Mcp.Outgoing;
using BrainstormBuddy.Tools;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// Регистрация инструментов авто-установки MCP (BB-087). Вызывается из
/// App.BuddyTools после BuddyToolImpls.RegisterAll одной строкой — сервисы
/// catalog/installer/host строит Main на этапе интеграции.
/// </summary>
public static class McpInstallTools
{
    public static void RegisterAll(
        IBuddyToolCatalog catalog,
        McpServerCatalogService mcpCatalog,
        McpServerInstaller installer,
        IMcpInstallHost? installHost = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(mcpCatalog);
        ArgumentNullException.ThrowIfNull(installer);
        catalog.Register(new McpServerSearchTool(mcpCatalog));
        catalog.Register(new McpServerInstallTool(mcpCatalog, installer, installHost));
        catalog.Register(new McpServerManageTool(installer));
    }
}

/// <summary>
/// mcp_server_search — поиск MCP-сервера по курируемому каталогу и живым
/// реестрам (MCP Registry + npm). Только чтение: риск Low.
/// </summary>
public sealed class McpServerSearchTool : BuddyToolBase
{
    private readonly McpServerCatalogService _catalog;

    public McpServerSearchTool(McpServerCatalogService catalog)
        : base(
            "mcp.server_search", "mcp_server_search",
            "Search the catalog of installable MCP servers (curated list + live "
            + "MCP Registry / npm). Args: query (text), limit (1-20, default 8), "
            + "include_online (default true). Returns candidates with id, name, "
            + "description, install_method, package_or_url, required_secrets, "
            + "source_url. Pass the chosen id to mcp_server_install.",
            BuddyToolGroup.Mcp, BuddyToolRisk.Low,
            Schema(new JsonObject
            {
                ["query"] = Prop("string", "Search text: tool name or capability (e.g. \"github\", \"browser\", \"sql\")."),
                ["limit"] = Prop("integer", "Max results (default 8, cap 20)."),
                ["include_online"] = Prop("boolean", "Also query live registries (default true; false = curated only)."),
            }, "query"))
        => _catalog = catalog;

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var query = GetString(arguments, "query");
        if (string.IsNullOrWhiteSpace(query))
            return InvalidArgs("query is required");

        var limit = Math.Clamp(GetInt(arguments, "limit") ?? 8, 1, 20);
        var includeOnline = GetBool(arguments, "include_online", true);

        IReadOnlyList<McpCatalogEntry> hits;
        try
        {
            hits = await _catalog.SearchAsync(query, limit, includeOnline, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("search-failed", ex.Message);
        }

        var arr = new JsonArray();
        foreach (var e in hits)
            arr.Add((JsonNode)EntryToJson(e));

        return BuddyToolResult.Success(new JsonObject
        {
            ["ok"] = true,
            ["count"] = hits.Count,
            ["candidates"] = arr,
        });
    }

    /// <summary>JSON-представление записи каталога для ответа модели.</summary>
    internal static JsonObject EntryToJson(McpCatalogEntry e)
    {
        var secrets = new JsonArray();
        foreach (var s in e.Secrets)
        {
            secrets.Add(new JsonObject
            {
                ["key"] = s.Key,
                ["description"] = s.Description,
                ["required"] = s.Required,
            });
        }
        var preview = e.InstallMethod == McpInstallMethod.RemoteHttp
            ? e.PackageOrUrl
            : $"{e.Command ?? ""} {e.Args ?? ""}".Trim();
        return new JsonObject
        {
            ["id"] = e.Id,
            ["name"] = e.Name,
            ["description"] = e.Description,
            ["install_method"] = e.InstallMethod.ToString(),
            ["package_or_url"] = e.PackageOrUrl,
            ["command_preview"] = preview,
            ["required_secrets"] = secrets,
            ["source_url"] = e.SourceUrl,
            ["source"] = e.Source,
        };
    }
}

/// <summary>
/// mcp_server_install — установка MCP-сервера: план → карточка подтверждения
/// с PasswordBox-секретами (модель их не видит) → установка + живой tools/list
/// без перезапуска → честный откат при сбое. Риск High.
/// </summary>
public sealed class McpServerInstallTool : BuddyToolBase
{
    private readonly McpServerCatalogService _catalog;
    private readonly McpServerInstaller _installer;
    private readonly IMcpInstallHost? _host;

    public McpServerInstallTool(
        McpServerCatalogService catalog,
        McpServerInstaller installer,
        IMcpInstallHost? host)
        : base(
            "mcp.server_install", "mcp_server_install",
            "Install an MCP server found via mcp_server_search (or an explicit "
            + "npm/PyPI package, http(s) URL or local .exe path). Shows the user "
            + "a confirmation card with the exact command and secret fields, "
            + "then connects live (tools/list) without restart; rolls back on "
            + "any failure. Args: id_or_package (required), name?, transport? "
            + "(stdio|http), command?, args?, url?, env_keys? (comma-separated "
            + "extra env var names). NEVER put secret VALUES into arguments — "
            + "the user types them into the card.",
            BuddyToolGroup.Mcp, BuddyToolRisk.High,
            Schema(new JsonObject
            {
                ["id_or_package"] = Prop("string", "Catalog id, npm/PyPI package, http(s) URL or .exe path."),
                ["name"] = Prop("string", "Display name override."),
                ["transport"] = Prop("string", "stdio|http (default: auto by method).", "stdio", "http"),
                ["command"] = Prop("string", "Explicit launch command (npx/uvx/exe path)."),
                ["args"] = Prop("string", "Explicit launch args (e.g. \"-y @scope/pkg dir1\")."),
                ["url"] = Prop("string", "Remote http(s) MCP endpoint (forces transport=http)."),
                ["env_keys"] = Prop("string", "Comma-separated extra env var names the server needs (values go via the card)."),
            }, "id_or_package"),
            requiresConfirmation: false, // своя обязательная карточка через IMcpInstallHost
            limitations: "Секреты вводит только пользователь в карточке; "
                         + "модель передаёт только ИМЕНА env-переменных.")
    {
        _catalog = catalog;
        _installer = installer;
        _host = host;
    }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var idOrPkg = GetString(arguments, "id_or_package");
        if (string.IsNullOrWhiteSpace(idOrPkg))
            return InvalidArgs("id_or_package is required");

        // 1. Разрешить запись каталога / синтезировать manual-запись.
        McpCatalogEntry? entry;
        try
        {
            entry = await _catalog.FindAsync(idOrPkg, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("lookup-failed", ex.Message);
        }
        if (entry == null)
            return Fail("server-not-found", $"Не найден MCP-сервер/пакет: {idOrPkg}");

        // 2. Собрать план с переопределениями из аргументов.
        var envKeys = ParseEnvKeys(arguments);
        var (plan, planError) = McpInstallPlanner.Build(
            entry,
            name: GetString(arguments, "name"),
            transport: GetString(arguments, "transport"),
            command: GetString(arguments, "command"),
            args: GetString(arguments, "args"),
            url: GetString(arguments, "url"),
            extraEnvKeys: envKeys);
        if (plan == null)
            return Fail("invalid-plan", planError ?? "Некорректный план установки");

        // 3. Обязательная карточка подтверждения (без host — отказ: безопаснее).
        if (_host == null)
            return UnavailableResult(
                "Карточка подтверждения установки MCP недоступна (нет host) — установка отклонена.");

        McpInstallConfirmation? confirmation;
        try
        {
            confirmation = await _host.ConfirmInstallAsync(plan, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("confirm-failed", ex.Message);
        }

        if (confirmation is not { Confirmed: true })
        {
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = false,
                ["status"] = "cancelled_by_user",
                ["message"] = "Установка отменена пользователем в карточке подтверждения.",
            });
        }

        // 4. Подтверждено: применяем выбор пользователя (trust/имя/enabled) и ставим.
        var finalPlan = plan with
        {
            Trust = confirmation.Trust ?? plan.Trust,
            Name = string.IsNullOrWhiteSpace(confirmation.Name) ? plan.Name : confirmation.Name!.Trim(),
            Enabled = confirmation.Enabled,
        };

        McpInstallResult result;
        try
        {
            result = await _installer.InstallAsync(
                finalPlan, confirmation.SecretValues, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("install-failed", ex.Message);
        }

        var output = new JsonObject
        {
            ["ok"] = result.Ok,
            ["status"] = result.Status,
            ["server_id"] = result.ServerId,
            ["rolled_back"] = result.RolledBack,
            ["message"] = result.Ok
                ? $"MCP-сервер «{finalPlan.Name}» установлен и подключён."
                : result.Error ?? "Установка не удалась (откат выполнен).",
        };
        if (result.Tools is { Count: > 0 } tools)
        {
            var names = new JsonArray();
            foreach (var t in tools)
                names.Add((JsonNode)(JsonValue)t.AdapterName);
            output["tools"] = names;
            output["tool_count"] = tools.Count;
        }
        if (result.Error != null) output["error"] = result.Error;
        return result.Ok
            ? BuddyToolResult.Success(output)
            : BuddyToolResult.Error(result.Status, result.Error ?? "install failed");
    }

    /// <summary>env_keys: строка «A,B,C» или JSON-массив строк.</summary>
    private static IEnumerable<string>? ParseEnvKeys(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty("env_keys", out var v))
            return null;
        if (v.ValueKind == JsonValueKind.String)
        {
            return v.GetString()!
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        if (v.ValueKind == JsonValueKind.Array)
        {
            return v.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .Where(s => s.Length > 0)
                .ToList();
        }
        return null;
    }
}

/// <summary>
/// mcp_server_manage — управление установленными серверами:
/// list | enable | disable | reconnect | remove | list_tools.
/// Конфиг и UI обновляются немедленно (событие McpServersChanged).
/// </summary>
public sealed class McpServerManageTool : BuddyToolBase
{
    private readonly McpServerInstaller _installer;

    public McpServerManageTool(McpServerInstaller installer)
        : base(
            "mcp.server_manage", "mcp_server_manage",
            "Manage installed MCP servers. Args: action = list|enable|disable|"
            + "reconnect|remove|list_tools; server_id (required for all but "
            + "\"list\"). remove also deletes stored secrets and downloaded "
            + "binaries. State and settings UI update immediately.",
            BuddyToolGroup.Mcp, BuddyToolRisk.High,
            Schema(new JsonObject
            {
                ["action"] = Prop("string", "list|enable|disable|reconnect|remove|list_tools",
                    "list", "enable", "disable", "reconnect", "remove", "list_tools"),
                ["server_id"] = Prop("string", "Server id or name from config (all actions but \"list\")."),
            }, "action"),
            requiresConfirmation: true, // remove стирает секреты — необратимо
            limitations: "remove необратим: сервер, его секреты и скачанные файлы удаляются.")
        => _installer = installer;

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var actionStr = GetString(arguments, "action");
        var action = McpManageActions.Parse(actionStr);
        if (action == null)
            return InvalidArgs("action must be list|enable|disable|reconnect|remove|list_tools");

        var serverId = GetString(arguments, "server_id");
        if (action != McpManageAction.List && string.IsNullOrWhiteSpace(serverId))
            return InvalidArgs("server_id is required for this action");

        McpManageResult result;
        try
        {
            result = await _installer.ManageAsync(action.Value, serverId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("manage-failed", ex.Message);
        }

        var output = new JsonObject
        {
            ["ok"] = result.Ok,
            ["status"] = result.Status,
        };
        if (result.Error != null) output["error"] = result.Error;

        if (result.Servers != null)
        {
            var arr = new JsonArray();
            foreach (var s in result.Servers)
            {
                arr.Add(new JsonObject
                {
                    ["id"] = s.Id,
                    ["name"] = s.Name,
                    ["transport"] = s.Transport,
                    ["enabled"] = s.Enabled,
                    ["trust"] = s.Trust,
                    ["command"] = s.Command,
                    ["args"] = Tail(s.Args, 200),
                    ["url"] = s.Url,
                });
            }
            output["servers"] = arr;
            output["count"] = result.Servers.Count;
        }
        if (result.Server != null)
        {
            output["server"] = new JsonObject
            {
                ["id"] = result.Server.Id,
                ["name"] = result.Server.Name,
                ["enabled"] = result.Server.Enabled,
            };
        }
        if (result.Tools is { Count: > 0 } tools)
        {
            var names = new JsonArray();
            foreach (var t in tools)
            {
                names.Add(new JsonObject
                {
                    ["name"] = t.OriginalName,
                    ["adapter_name"] = t.AdapterName,
                    ["description"] = t.Description,
                    ["risk"] = t.Risk.ToString(),
                });
            }
            output["tools"] = names;
            output["tool_count"] = tools.Count;
        }
        return result.Ok
            ? BuddyToolResult.Success(output)
            : BuddyToolResult.Error(result.Status, result.Error ?? "manage failed");
    }
}
