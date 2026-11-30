using System.Text.Json;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Core.Mcp.Catalog;

/// <summary>Шов онлайн-поиска (официальный MCP Registry + npm search). Тесты подставляют мок.</summary>
public interface IMcpCatalogOnlineSource
{
    Task<IReadOnlyList<McpCatalogEntry>> SearchAsync(string query, int limit, CancellationToken ct);
}

/// <summary>
/// Каталог MCP-серверов (BB-087): встроенный курируемый список проверенных
/// серверов + живой онлайн-поиск по официальному MCP Registry и npm.
/// Онлайн-поиск — с коротким таймаутом; при любой ошибке сети молча
/// откатывается на курируемый каталог (офлайн-режим = та же точность курируемых).
/// Дедупликация: курируемые записи побеждают онлайн-совпадения по имени пакета.
/// </summary>
public sealed class McpServerCatalogService
{
    /// <summary>Таймаут онлайн-запроса к реестрам, с.</summary>
    public int OnlineTimeoutSeconds { get; set; } = 6;

    private readonly IMcpCatalogOnlineSource? _online;
    private readonly bool _onlineEnabled;
    private readonly LoggingService? _logger;

    public McpServerCatalogService(
        IMcpCatalogOnlineSource? online = null,
        bool onlineEnabled = true,
        LoggingService? logger = null)
    {
        _online = online;
        _onlineEnabled = onlineEnabled;
        _logger = logger;
    }

    /// <summary>Все курируемые записи (стабильный порядок).</summary>
    public IReadOnlyList<McpCatalogEntry> Curated => BuiltinEntries.All;

    /// <summary>
    /// Поиск: сначала курируемые совпадения (ранжирование по имени/алиасам/описанию),
    /// затем онлайн-реестр с дедупликацией по имени пакета и id.
    /// includeOnline=false — только курируемый каталог.
    /// </summary>
    public async Task<IReadOnlyList<McpCatalogEntry>> SearchAsync(
        string query, int limit = 10, bool includeOnline = true, CancellationToken ct = default)
    {
        if (limit <= 0) limit = 10;
        var q = (query ?? string.Empty).Trim();

        var result = new List<McpCatalogEntry>(limit);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in SearchCurated(q))
        {
            if (result.Count >= limit) break;
            if (seen.Add(DedupKey(e))) result.Add(e);
        }

        if (includeOnline && _onlineEnabled && _online != null && result.Count < limit)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(OnlineTimeoutSeconds));
                var online = await _online.SearchAsync(q, limit, cts.Token).ConfigureAwait(false);
                foreach (var e in online)
                {
                    if (result.Count >= limit) break;
                    if (seen.Add(DedupKey(e))) result.Add(e);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger?.Debug("MCP catalog: онлайн-поиск — таймаут, остаёмся на курируемом каталоге", "Mcp");
            }
            catch (Exception ex)
            {
                // Офлайн/5xx — не ошибка: курируемый каталог уже отдан.
                _logger?.Debug($"MCP catalog: онлайн-поиск недоступен ({ex.Message})", "Mcp");
            }
        }
        return result;
    }

    /// <summary>
    /// Разрешить аргумент mcp_server_install: id курируемой записи, npm/PyPI-пакет,
    /// http(s) URL удалённого сервера или путь к локальному бинарнику.
    /// Для произвольного пакета/пути синтезирует запись Source="manual".
    /// </summary>
    public async Task<McpCatalogEntry?> FindAsync(string idOrPackage, CancellationToken ct = default)
    {
        var q = (idOrPackage ?? string.Empty).Trim();
        if (q.Length == 0) return null;

        // Точное совпадение по id / имени пакета / алиасу в курируемом каталоге.
        var direct = BuiltinEntries.All.FirstOrDefault(e =>
            e.Id.Equals(q, StringComparison.OrdinalIgnoreCase)
            || e.PackageOrUrl.Equals(q, StringComparison.OrdinalIgnoreCase)
            || e.Aliases?.Any(a => a.Equals(q, StringComparison.OrdinalIgnoreCase)) == true);
        if (direct != null) return direct;

        // URL удалённого сервера — RemoteHttp без установки.
        if (q.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || q.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return new McpCatalogEntry(
                Id: SlugOf(q), Name: HostNameOf(q), Description: "Удалённый MCP-сервер (HTTP/SSE), указан вручную.",
                InstallMethod: McpInstallMethod.RemoteHttp, PackageOrUrl: q,
                SourceUrl: q, Source: "manual");
        }

        // Локальный бинарник (.exe / путь на диске).
        var looksPath = q.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || q.Contains(":\\") || q.StartsWith("\\\\") || q.StartsWith("./") || q.StartsWith(".\\");
        if (looksPath)
        {
            return new McpCatalogEntry(
                Id: SlugOf(Path.GetFileNameWithoutExtension(q) ?? q),
                Name: Path.GetFileNameWithoutExtension(q) ?? q,
                Description: "Локальный бинарный MCP-сервер, указан вручную.",
                InstallMethod: McpInstallMethod.Binary, PackageOrUrl: q,
                SourceUrl: q, Source: "manual");
        }

        // Пакет: npm ("@scope/name[@ver]", "name[@ver]") или PyPI ("uvx <pkg>" / "pypi:<pkg>").
        var pypi = q.StartsWith("pypi:", StringComparison.OrdinalIgnoreCase)
            || q.StartsWith("uvx:", StringComparison.OrdinalIgnoreCase)
            || q.StartsWith("uvx ", StringComparison.OrdinalIgnoreCase);
        var pkg = pypi
            ? q[(q.IndexOf(':') >= 0 ? q.IndexOf(':') + 1 : q.IndexOf(' ') + 1)..].Trim()
            : q;
        if (pkg.Length == 0) return null;

        // Для npm-пакета пытаемся обогатить описание из онлайн-каталога.
        if (!pypi && _onlineEnabled && _online != null)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(OnlineTimeoutSeconds));
                var hits = await _online.SearchAsync(pkg, 3, cts.Token).ConfigureAwait(false);
                var exact = hits.FirstOrDefault(h =>
                    h.PackageOrUrl.Equals(pkg, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;
            }
            catch (Exception) { /* офлайн — ставим по имени пакета как есть */ }
        }

        return new McpCatalogEntry(
            Id: SlugOf(pkg), Name: PrettyNameOf(pkg),
            Description: pypi ? "PyPI MCP-пакет (uvx), указан вручную." : "npm MCP-пакет (npx), указан вручную.",
            InstallMethod: pypi ? McpInstallMethod.Uvx : McpInstallMethod.Npx,
            PackageOrUrl: pkg,
            SourceUrl: pypi ? $"https://pypi.org/project/{pkg}" : $"https://www.npmjs.com/package/{pkg}",
            Source: "manual");
    }

    // ── курируемый поиск ────────────────────────────────────────────────

    private static IEnumerable<McpCatalogEntry> SearchCurated(string q)
    {
        if (q.Length == 0) return BuiltinEntries.All;
        var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return BuiltinEntries.All
            .Select(e => (Entry: e, Score: Score(e, q, words)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Entry);
    }

    private static int Score(McpCatalogEntry e, string q, string[] words)
    {
        var score = 0;
        foreach (var w in words)
        {
            if (e.Name.Contains(w, StringComparison.OrdinalIgnoreCase)) score += 4;
            if (e.Id.Contains(w, StringComparison.OrdinalIgnoreCase)) score += 4;
            if (e.Aliases?.Any(a => a.Contains(w, StringComparison.OrdinalIgnoreCase)) == true) score += 3;
            if (e.PackageOrUrl.Contains(w, StringComparison.OrdinalIgnoreCase)) score += 2;
            if (e.Description.Contains(w, StringComparison.OrdinalIgnoreCase)) score += 1;
        }
        if (e.Name.Equals(q, StringComparison.OrdinalIgnoreCase)
            || e.Id.Equals(q, StringComparison.OrdinalIgnoreCase)
            || e.Aliases?.Any(a => a.Equals(q, StringComparison.OrdinalIgnoreCase)) == true)
            score += 20;
        return score;
    }

    private static string DedupKey(McpCatalogEntry e)
        => e.InstallMethod == McpInstallMethod.RemoteHttp
            ? "url:" + e.PackageOrUrl.TrimEnd('/')
            : "pkg:" + e.PackageOrUrl;

    internal static string SlugOf(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var c in s.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(c) ? c : '-');
        var slug = sb.ToString();
        while (slug.Contains("--", StringComparison.Ordinal)) slug = slug.Replace("--", "-", StringComparison.Ordinal);
        return slug.Trim('-') is { Length: > 0 } x ? x : "server";
    }

    private static string PrettyNameOf(string pkg)
    {
        var name = pkg;
        var at = name.LastIndexOf('@');
        if (at > 0) name = name[..at];            // срезать @version (scope-@ в начале оставить)
        if (name.StartsWith('@') && name.Contains('/'))
            name = name[(name.IndexOf('/') + 1)..]; // @scope/name → name
        return name;
    }

    private static string HostNameOf(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;

    // ── встроенный курируемый каталог ────────────────────────────────────

    private static class BuiltinEntries
    {
        private static McpEnvSecretSpec S(string key, string desc, bool required = true)
            => new(key, desc, required);

        public static readonly IReadOnlyList<McpCatalogEntry> All = new List<McpCatalogEntry>
        {
            new("filesystem", "Filesystem", "Чтение/запись файлов в указанных каталогах (официальный сервер MCP).",
                McpInstallMethod.Npx, "@modelcontextprotocol/server-filesystem",
                Command: "npx", Args: "-y @modelcontextprotocol/server-filesystem \"%USERPROFILE%\\Documents\"",
                SourceUrl: "https://github.com/modelcontextprotocol/servers/tree/main/src/filesystem",
                Aliases: new[] { "files", "file system", "fs", "папки", "файлы" }),
            new("github", "GitHub", "Репозитории, issues, PR и поиск по GitHub (официальный npm-пакет).",
                McpInstallMethod.Npx, "@modelcontextprotocol/server-github",
                Command: "npx", Args: "-y @modelcontextprotocol/server-github",
                RequiredSecrets: new[] { S("GITHUB_PERSONAL_ACCESS_TOKEN", "Personal Access Token GitHub (repo/read scope).") },
                SourceUrl: "https://github.com/modelcontextprotocol/servers/tree/main/src/github",
                Aliases: new[] { "git", "github.com", "gh", "репозиторий", "гитхаб" }),
            new("postgres", "PostgreSQL", "Read-only SQL-запросы и инспекция схемы PostgreSQL.",
                McpInstallMethod.Npx, "@modelcontextprotocol/server-postgres",
                Command: "npx", Args: "-y @modelcontextprotocol/server-postgres \"%PG_CONNECTION_STRING%\"",
                RequiredSecrets: new[] { S("PG_CONNECTION_STRING", "Строка подключения postgresql://user:pass@host/db.") },
                SourceUrl: "https://github.com/modelcontextprotocol/servers/tree/main/src/postgres",
                Aliases: new[] { "postgres", "postgresql", "psql", "бд", "база" }),
            new("sqlite", "SQLite", "SQL-запросы и аналитика по локальным SQLite-базам (PyPI-пакет).",
                McpInstallMethod.Uvx, "mcp-server-sqlite",
                Command: "uvx", Args: "mcp-server-sqlite --db-path \"%USERPROFILE%\\data.db\"",
                SourceUrl: "https://github.com/modelcontextprotocol/servers/tree/main/src/sqlite",
                Aliases: new[] { "sqlite3", "db", "база", "склайт" }),
            new("fetch", "Fetch", "Загрузка веб-страниц и конвертация в Markdown (официальный PyPI-пакет).",
                McpInstallMethod.Uvx, "mcp-server-fetch",
                Command: "uvx", Args: "mcp-server-fetch",
                SourceUrl: "https://github.com/modelcontextprotocol/servers/tree/main/src/fetch",
                Aliases: new[] { "web", "url", "http", "страница", "веб" }),
            new("brave-search", "Brave Search", "Поиск в интернете через Brave Search API.",
                McpInstallMethod.Npx, "@brave/brave-search-mcp-server",
                Command: "npx", Args: "-y @brave/brave-search-mcp-server",
                RequiredSecrets: new[] { S("BRAVE_API_KEY", "API-ключ Brave Search (brave.com/search/api).") },
                SourceUrl: "https://github.com/brave/brave-search-mcp-server",
                Aliases: new[] { "search", "brave", "поиск", "гугл" }),
            new("puppeteer", "Puppeteer", "Управление браузером: скриншоты, клики, навигация (Chromium).",
                McpInstallMethod.Npx, "@modelcontextprotocol/server-puppeteer",
                Command: "npx", Args: "-y @modelcontextprotocol/server-puppeteer",
                SourceUrl: "https://github.com/modelcontextprotocol/servers/tree/main/src/puppeteer",
                Aliases: new[] { "browser", "chrome", "скриншот", "браузер" }),
            new("playwright", "Playwright", "Управление браузером от Microsoft: клики, формы, снапшоты.",
                McpInstallMethod.Npx, "@playwright/mcp@latest",
                Command: "npx", Args: "-y @playwright/mcp@latest",
                SourceUrl: "https://github.com/microsoft/playwright-mcp",
                Aliases: new[] { "browser", "ms playwright", "браузер" }),
            new("slack", "Slack", "Каналы, сообщения и поиск в Slack-воркспейсе.",
                McpInstallMethod.Npx, "@modelcontextprotocol/server-slack",
                Command: "npx", Args: "-y @modelcontextprotocol/server-slack",
                RequiredSecrets: new[] { S("SLACK_BOT_TOKEN", "xoxb-… токен Slack-бота."), S("SLACK_TEAM_ID", "ID воркспейса (T…).") },
                SourceUrl: "https://github.com/modelcontextprotocol/servers/tree/main/src/slack",
                Aliases: new[] { "slack", "слак", "мессенджер" }),
            new("notion", "Notion", "Страницы и базы Notion (официальный пакет Notion).",
                McpInstallMethod.Npx, "@notionhq/notion-mcp-server",
                Command: "npx", Args: "-y @notionhq/notion-mcp-server",
                RequiredSecrets: new[] { S("NOTION_TOKEN", "Internal integration token (ntn_…).") },
                SourceUrl: "https://github.com/makenotion/notion-mcp-server",
                Aliases: new[] { "notion", "ноушн", "заметки" }),
            new("memory", "Memory", "Граф знаний: сущности, отношения и наблюдения (официальный сервер).",
                McpInstallMethod.Npx, "@modelcontextprotocol/server-memory",
                Command: "npx", Args: "-y @modelcontextprotocol/server-memory",
                SourceUrl: "https://github.com/modelcontextprotocol/servers/tree/main/src/memory",
                Aliases: new[] { "knowledge", "граф", "memory" }),
            new("time", "Time", "Текущее время и конвертация часовых поясов (PyPI-пакет).",
                McpInstallMethod.Uvx, "mcp-server-time",
                Command: "uvx", Args: "mcp-server-time --local-timezone UTC",
                SourceUrl: "https://github.com/modelcontextprotocol/servers/tree/main/src/time",
                Aliases: new[] { "часовой пояс", "время", "timezone", "дата" }),
            new("sequential-thinking", "Sequential Thinking", "Пошаговое рассуждение и планирование (официальный сервер).",
                McpInstallMethod.Npx, "@modelcontextprotocol/server-sequential-thinking",
                Command: "npx", Args: "-y @modelcontextprotocol/server-sequential-thinking",
                SourceUrl: "https://github.com/modelcontextprotocol/servers/tree/main/src/sequentialthinking",
                Aliases: new[] { "thinking", "reasoning", "план", "мышление" }),
            new("context7", "Context7", "Свежая документация библиотек для LLM (Upstash). Удалённый сервер.",
                McpInstallMethod.RemoteHttp, "https://mcp.context7.com/mcp",
                RequiredSecrets: new[] { S("CONTEXT7_API_KEY", "API-ключ Context7 (опционально, повышает лимиты).", required: false) },
                SourceUrl: "https://context7.com",
                Aliases: new[] { "docs", "документация", "context7", "upstash" }),
            new("git", "Git", "История, диффы и статус локальных git-репозиториев (PyPI-пакет).",
                McpInstallMethod.Uvx, "mcp-server-git",
                Command: "uvx", Args: "mcp-server-git --repository \"%USERPROFILE%\"",
                SourceUrl: "https://github.com/modelcontextprotocol/servers/tree/main/src/git",
                Aliases: new[] { "git", "репо", "коммиты" }),
            new("everart", "EverArt", "Генерация изображений через модели EverArt.",
                McpInstallMethod.Npx, "@modelcontextprotocol/server-everart",
                Command: "npx", Args: "-y @modelcontextprotocol/server-everart",
                RequiredSecrets: new[] { S("EVERART_API_KEY", "API-ключ EverArt.") },
                SourceUrl: "https://github.com/modelcontextprotocol/servers/tree/main/src/everart",
                Aliases: new[] { "image", "арт", "картинки" }),
            new("google-maps", "Google Maps", "Геокодинг, места и маршруты Google Maps.",
                McpInstallMethod.Npx, "@modelcontextprotocol/server-google-maps",
                Command: "npx", Args: "-y @modelcontextprotocol/server-google-maps",
                RequiredSecrets: new[] { S("GOOGLE_MAPS_API_KEY", "API-ключ Google Maps Platform.") },
                SourceUrl: "https://github.com/modelcontextprotocol/servers/tree/main/src/google-maps",
                Aliases: new[] { "maps", "карты", "гео" }),
            new("deepwiki", "DeepWiki", "Документация и Q&A по GitHub-репозиториям (удалённый сервер, без ключей).",
                McpInstallMethod.RemoteHttp, "https://mcp.deepwiki.com/mcp",
                SourceUrl: "https://deepwiki.com",
                Aliases: new[] { "docs", "github docs", "deepwiki" }),
            new("redis", "Redis", "Операции с ключами и структурами данных Redis.",
                McpInstallMethod.Npx, "@modelcontextprotocol/server-redis",
                Command: "npx", Args: "-y @modelcontextprotocol/server-redis redis://localhost:6379",
                SourceUrl: "https://github.com/modelcontextprotocol/servers/tree/main/src/redis",
                Aliases: new[] { "redis", "кэш", "редис" }),
        };
    }
}

/// <summary>
/// Живой онлайн-поиск: официальный MCP Registry (registry.modelcontextprotocol.io)
/// + npm search API. Ответы парсятся строго десериализацией с деградацией на
/// ручной разбор; результаты фильтруются по связи с запросом и дедуплицируются.
/// Любая сетевая ошибка → пустой список (caller отдаёт курируемый каталог).
/// </summary>
public sealed class RegistryMcpCatalogOnlineSource : IMcpCatalogOnlineSource
{
    private readonly HttpClient _http;

    public RegistryMcpCatalogOnlineSource(HttpClient? http = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
    }

    public async Task<IReadOnlyList<McpCatalogEntry>> SearchAsync(
        string query, int limit, CancellationToken ct)
    {
        var list = new List<McpCatalogEntry>(limit);
        try
        {
            list.AddRange(await SearchRegistryAsync(query, limit, ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { /* реестр недоступен — пробуем npm */ }
        if (list.Count < limit)
        {
            try
            {
                list.AddRange(await SearchNpmAsync(query, limit - list.Count, ct).ConfigureAwait(false));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { /* npm недоступен — отдаём что есть */ }
        }

        // Дедупликация по имени пакета/id.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<McpCatalogEntry>(list.Count);
        foreach (var e in list)
        {
            if (seen.Add(e.PackageOrUrl)) result.Add(e);
        }
        return result;
    }

    // ── официальный MCP Registry ────────────────────────────────────────

    internal async Task<IReadOnlyList<McpCatalogEntry>> SearchRegistryAsync(
        string query, int limit, CancellationToken ct)
    {
        var url = "https://registry.modelcontextprotocol.io/v0/servers?search="
                  + Uri.EscapeDataString(query) + "&limit=" + Math.Clamp(limit, 1, 30);
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return Array.Empty<McpCatalogEntry>();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseRegistryResponse(json, query, limit);
    }

    /// <summary>
    /// Разбор ответа v0/servers: {"servers":[{...}]} (вариант: {"servers":[{"server":{...}}]}).
    /// Берём только записи, где имя/описание/пакет реально связаны с запросом.
    /// </summary>
    internal static IReadOnlyList<McpCatalogEntry> ParseRegistryResponse(string json, string query, int limit)
    {
        var result = new List<McpCatalogEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("servers", out var servers)
                || servers.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var item in servers.EnumerateArray())
            {
                var s = item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("server", out var inner)
                        && inner.ValueKind == JsonValueKind.Object
                    ? inner : item;

                var name = GetStr(s, "name") ?? GetStr(s, "title") ?? GetStr(s, "id");
                if (string.IsNullOrWhiteSpace(name)) continue;
                var desc = GetStr(s, "description") ?? "";
                var pkg = ExtractPackage(s);
                var remote = GetStr(s, "url") ?? GetStr(s, "endpoint") ?? ExtractRemoteUrl(s);

                McpCatalogEntry? entry = null;
                if (!string.IsNullOrWhiteSpace(pkg))
                {
                    entry = new McpCatalogEntry(
                        Id: McpServerCatalogService.SlugOf(pkg), Name: name!, Description: desc,
                        InstallMethod: McpInstallMethod.Npx, PackageOrUrl: pkg!,
                        Command: "npx", Args: "-y " + pkg,
                        SourceUrl: ExtractRepositoryUrl(s) ?? GetStr(s, "homepage"),
                        Source: "registry");
                }
                else if (!string.IsNullOrWhiteSpace(remote)
                         && remote.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    entry = new McpCatalogEntry(
                        Id: McpServerCatalogService.SlugOf(name!), Name: name!, Description: desc,
                        InstallMethod: McpInstallMethod.RemoteHttp, PackageOrUrl: remote!,
                        SourceUrl: remote, Source: "registry");
                }

                if (entry == null || !Relevant(entry, query)) continue;
                if (!seen.Add(entry.Id)) continue; // дубль записи реестра — один hit на Id
                result.Add(entry);
                if (result.Count >= limit) break;
            }
        }
        catch (JsonException) { /* битый JSON → пусто */ }
        return result;
    }

    /// <summary>Достаёт npm-пакет из packages[0].identifier / package / npm полей реестра.</summary>
    private static string? ExtractPackage(JsonElement s)
    {
        if (s.TryGetProperty("packages", out var pkgs) && pkgs.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in pkgs.EnumerateArray())
            {
                var registry = GetStr(p, "registry_type") ?? GetStr(p, "registryType") ?? GetStr(p, "type");
                var ident = GetStr(p, "identifier") ?? GetStr(p, "name") ?? GetStr(p, "id");
                if (!string.IsNullOrWhiteSpace(ident)
                    && (registry == null || registry.Equals("npm", StringComparison.OrdinalIgnoreCase)))
                    return ident;
            }
        }
        return GetStr(s, "package") ?? GetStr(s, "npm");
    }

    /// <summary>URL удалённого сервера из remotes[0].url (реальный формат реестра).</summary>
    private static string? ExtractRemoteUrl(JsonElement s)
    {
        if (s.TryGetProperty("remotes", out var remotes) && remotes.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in remotes.EnumerateArray())
            {
                var u = GetStr(r, "url");
                if (!string.IsNullOrWhiteSpace(u)) return u;
            }
        }
        return null;
    }

    /// <summary>repository в реестре — объект {"url": "…"}; поддерживаем и строку.</summary>
    private static string? ExtractRepositoryUrl(JsonElement s)
    {
        if (!s.TryGetProperty("repository", out var repo)) return null;
        if (repo.ValueKind == JsonValueKind.String) return repo.GetString();
        return repo.ValueKind == JsonValueKind.Object ? GetStr(repo, "url") : null;
    }

    // ── npm search API ──────────────────────────────────────────────────

    internal async Task<IReadOnlyList<McpCatalogEntry>> SearchNpmAsync(
        string query, int limit, CancellationToken ct)
    {
        var url = "https://registry.npmjs.org/-/v1/search?text=mcp+"
                  + Uri.EscapeDataString(query) + "&size=" + Math.Clamp(limit, 1, 25);
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return Array.Empty<McpCatalogEntry>();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseNpmResponse(json, query, limit);
    }

    /// <summary>
    /// Разбор npm/-/v1/search: {"objects":[{"package":{name,description,links}}]}.
    /// Фильтр: в имени/описании есть "mcp" или совпадение с запросом (иначе шум).
    /// </summary>
    internal static IReadOnlyList<McpCatalogEntry> ParseNpmResponse(string json, string query, int limit)
    {
        var result = new List<McpCatalogEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("objects", out var objects)
                || objects.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var obj in objects.EnumerateArray())
            {
                if (!obj.TryGetProperty("package", out var p) || p.ValueKind != JsonValueKind.Object)
                    continue;
                var name = GetStr(p, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                var desc = GetStr(p, "description") ?? "";
                var mentionsMcp = name.Contains("mcp", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("mcp", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("model context protocol", StringComparison.OrdinalIgnoreCase);
                if (!mentionsMcp) continue;

                var entry = new McpCatalogEntry(
                    Id: McpServerCatalogService.SlugOf(name), Name: name!, Description: desc,
                    InstallMethod: McpInstallMethod.Npx, PackageOrUrl: name,
                    Command: "npx", Args: "-y " + name,
                    SourceUrl: GetStr(p, "links", "repository") ?? GetStr(p, "links", "npm"),
                    Source: "npm");
                if (!Relevant(entry, query)) continue;
                if (!seen.Add(entry.Id)) continue;
                result.Add(entry);
                if (result.Count >= limit) break;
            }
        }
        catch (JsonException) { /* битый JSON → пусто */ }
        return result;
    }

    private static bool Relevant(McpCatalogEntry e, string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return true;
        foreach (var w in words)
        {
            if (e.Name.Contains(w, StringComparison.OrdinalIgnoreCase)
                || e.PackageOrUrl.Contains(w, StringComparison.OrdinalIgnoreCase)
                || e.Description.Contains(w, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string? GetStr(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object
           && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static string? GetStr(JsonElement e, string parent, string name)
        => e.ValueKind == JsonValueKind.Object
           && e.TryGetProperty(parent, out var p) && p.ValueKind == JsonValueKind.Object
            ? GetStr(p, name)
            : null;
}
