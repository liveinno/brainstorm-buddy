using BrainstormBuddy.Config;
using BrainstormBuddy.Core.Mcp.Outgoing;

namespace BrainstormBuddy.Core.Mcp.Catalog;

/// <summary>Способ установки MCP-сервера (BB-087).</summary>
public enum McpInstallMethod
{
    /// <summary>npm-пакет через «npx -y &lt;pkg&gt;» (требует Node.js).</summary>
    Npx,
    /// <summary>PyPI-пакет через «uvx &lt;pkg&gt;» (требует uv/astral).</summary>
    Uvx,
    /// <summary>Локальный бинарник: скачивается в &lt;DataDir&gt;/mcp/bin/&lt;id&gt;/ либо уже лежит на диске.</summary>
    Binary,
    /// <summary>Удалённый Streamable-HTTP/SSE сервер (подключение без установки).</summary>
    RemoteHttp,
}

/// <summary>
/// Требуемый серверу env-секрет (GITHUB_PERSONAL_ACCESS_TOKEN, BRAVE_API_KEY…).
/// Значение вводит ТОЛЬКО пользователь в карточке подтверждения — модель
/// видит лишь имена ключей и никогда не получает сами секреты.
/// </summary>
public sealed record McpEnvSecretSpec(
    string Key,
    string Description,
    bool Required = true);

/// <summary>
/// Запись каталога MCP-серверов. Курируемые записи имеют Source="curated",
/// результаты онлайн-реестра — "registry" / "npm", ручной ввод — "manual".
/// </summary>
public sealed record McpCatalogEntry(
    /// <summary>Стабильный id записи/будущего сервера (slug).</summary>
    string Id,
    string Name,
    string Description,
    McpInstallMethod InstallMethod,
    /// <summary>
    /// Что ставим: npm-пакет (@modelcontextprotocol/server-github), PyPI-пакет
    /// (mcp-server-time), https-URL скачивания/локальный путь (Binary) или
    /// URL эндпоинта (RemoteHttp).
    /// </summary>
    string PackageOrUrl,
    /// <summary>Команда запуска в «сыром» виде для stdio-вариантов (npx/uvx/путь к exe).</summary>
    string? Command = null,
    /// <summary>Аргументы запуска в «сыром» виде (без cmd-обёртки).</summary>
    string? Args = null,
    IReadOnlyList<McpEnvSecretSpec>? RequiredSecrets = null,
    /// <summary>Ссылка на источник (репозиторий/страница пакета) — показывается в карточке.</summary>
    string? SourceUrl = null,
    /// <summary>curated | registry | npm | manual.</summary>
    string Source = "curated",
    IReadOnlyList<string>? Aliases = null)
{
    /// <summary>Секреты записи (никогда не null).</summary>
    public IReadOnlyList<McpEnvSecretSpec> Secrets => RequiredSecrets ?? Array.Empty<McpEnvSecretSpec>();
}

/// <summary>
/// План установки: что показать в карточке подтверждения (DisplayCommand) и что
/// реально записать в McpOutgoingServer (Command/Args уже с cmd-обёрткой для npx/uvx).
/// </summary>
public sealed record McpInstallPlan(
    /// <summary>Id сервера в Config.Mcp.OutgoingServers.</summary>
    string ServerId,
    string Name,
    string Description,
    McpInstallMethod Method,
    /// <summary>Пакет/URL/путь — что ставим (для Binary: источник скачивания или путь).</summary>
    string PackageOrUrl,
    /// <summary>Человекочитаемая точная команда/URL для карточки («npx -y @mcp/x»).</summary>
    string DisplayCommand,
    /// <summary>stdio|http — поле McpOutgoingServer.Transport.</summary>
    string Transport,
    /// <summary>Эффективный McpOutgoingServer.Command (npx/uvx → cmd.exe).</summary>
    string Command,
    /// <summary>Эффективный McpOutgoingServer.Args (для npx: «/d /c npx -y …»).</summary>
    string Args,
    /// <summary>McpOutgoingServer.Url (только RemoteHttp).</summary>
    string Url,
    /// <summary>own|trusted|untrusted — дефолт до выбора в карточке.</summary>
    string Trust,
    IReadOnlyList<McpEnvSecretSpec> RequiredSecrets,
    string? SourceUrl = null,
    bool Enabled = true);

/// <summary>
/// Ответ карточки подтверждения. null у host-делегата = пользователь отменил.
/// SecretValues — только из полей PasswordBox, заполненных пользователем.
/// </summary>
public sealed record McpInstallConfirmation(
    bool Confirmed,
    /// <summary>Выбранный уровень доверия (own|trusted|untrusted); null — дефолт плана.</summary>
    string? Trust = null,
    /// <summary>Введённые секреты: ENV_KEY → значение (может содержать только часть ключей).</summary>
    IReadOnlyDictionary<string, string>? SecretValues = null,
    /// <summary>Изменённое пользователем имя сервера (null — из плана).</summary>
    string? Name = null,
    /// <summary>Чекбокс «включить сразу» из карточки.</summary>
    bool Enabled = true);

/// <summary>Итог установки (или честный отказ с причиной).</summary>
public sealed record McpInstallResult(
    bool Ok,
    /// <summary>installed | already-exists | failed | runtime-missing | package-not-found | missing-secrets | invalid-plan.</summary>
    string Status,
    string? ServerId = null,
    /// <summary>Инструменты из живого tools/list (null при сбое).</summary>
    IReadOnlyList<McpToolSpec>? Tools = null,
    string? Error = null,
    /// <summary>true — установка была полностью откачена (сервер/секреты/файлы удалены).</summary>
    bool RolledBack = false);

/// <summary>Действия mcp_server_manage.</summary>
public enum McpManageAction
{
    List,
    Enable,
    Disable,
    Reconnect,
    Remove,
    ListTools,
}

public static class McpManageActions
{
    public static McpManageAction? Parse(string? action) =>
        action?.Trim().ToLowerInvariant() switch
        {
            "list" => McpManageAction.List,
            "enable" => McpManageAction.Enable,
            "disable" => McpManageAction.Disable,
            "reconnect" => McpManageAction.Reconnect,
            "remove" => McpManageAction.Remove,
            "list_tools" or "listtools" => McpManageAction.ListTools,
            _ => null,
        };
}

/// <summary>Итог операции управления сервером.</summary>
public sealed record McpManageResult(
    bool Ok,
    /// <summary>listed | enabled | disabled | reconnected | removed | tools | server-not-found | failed.</summary>
    string Status,
    string? Error = null,
    /// <summary>Снимок серверов (для list).</summary>
    IReadOnlyList<McpOutgoingServer>? Servers = null,
    /// <summary>Инструменты (для reconnect/list_tools).</summary>
    IReadOnlyList<McpToolSpec>? Tools = null,
    McpOutgoingServer? Server = null);

/// <summary>Аргументы события живого обновления списка MCP-серверов в настройках.</summary>
public sealed class McpServersChangedEventArgs : EventArgs
{
    /// <summary>installed | removed | enabled | disabled | reconnected | rolled-back.</summary>
    public required string Change { get; init; }
    public string? ServerId { get; init; }
    /// <summary>Текст ошибки при rolled-back (иначе null).</summary>
    public string? Error { get; init; }
}
