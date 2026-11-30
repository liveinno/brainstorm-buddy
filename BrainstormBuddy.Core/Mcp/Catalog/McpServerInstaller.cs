using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BrainstormBuddy.Config;
using BrainstormBuddy.Core.Mcp.Outgoing;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Core.Mcp.Catalog;

/// <summary>
/// Шов хранилища секретов MCP-установщика. Совместим с SecretVault (BB-086):
/// та же семантика put/reveal/remove/list по строковому ключу — достаточно
/// адаптера-обёртки над методами сейфа. Встроенная реализация —
/// <see cref="DpapiMcpSecretStore"/> (DPAPI CurrentUser, атомарная запись).
/// Открытый текст секретов НИКОГДА не попадает в config.json и журналы.
/// </summary>
public interface IMcpSecretStore
{
    /// <summary>Сохранить секрет под ключом (повторный вызов заменяет значение).</summary>
    Task StoreAsync(string key, string value, CancellationToken ct);

    /// <summary>Раскрыть секрет (null — нет ключа / DPAPI не смог расшифровать).</summary>
    Task<string?> RevealAsync(string key, CancellationToken ct);

    /// <summary>Удалить секрет; false — ключа не было.</summary>
    Task<bool> RemoveAsync(string key, CancellationToken ct);

    /// <summary>Все ключи (для очистки/повторного применения env-секретов).</summary>
    Task<IReadOnlyList<string>> ListKeysAsync(CancellationToken ct);
}

/// <summary>
/// DPAPI-хранилище env-секретов MCP-серверов: &lt;DataDir&gt;/mcp/env-secrets.json.
/// В файле — только base64 DPAPI-блобы (CurrentUser); открытый текст на диске
/// не появляется. Потокобезопасно: операции под lock, запись атомарная через
/// AtomicFileWriter. Секрет — обычная строка (кодируется UTF-8 перед Protect).
/// </summary>
public sealed class DpapiMcpSecretStore : IMcpSecretStore
{
    private sealed class StoreFile
    {
        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("secrets")] public List<SecretRecord> Secrets { get; set; } = new();
    }

    private sealed class SecretRecord
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("protectedValue")] public string ProtectedValue { get; set; } = "";
        [JsonPropertyName("updatedUtc")] public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    }

    private readonly object _gate = new();
    private readonly string _filePath;
    private StoreFile _file;

    /// <param name="filePath">Путь env-secrets.json (обычно &lt;DataDir&gt;/mcp/env-secrets.json).</param>
    public DpapiMcpSecretStore(string filePath)
    {
        _filePath = filePath;
        _file = Load();
    }

    public string FilePath => _filePath;

    public Task StoreAsync(string key, string value, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrEmpty(value)) return Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        var blob = Protect(System.Text.Encoding.UTF8.GetBytes(value));
        lock (_gate)
        {
            ReloadLocked();
            _file.Secrets.RemoveAll(s => string.Equals(s.Id, key, StringComparison.Ordinal));
            _file.Secrets.Add(new SecretRecord { Id = key, ProtectedValue = blob, UpdatedUtc = DateTime.UtcNow });
            SaveLocked();
        }
        return Task.CompletedTask;
    }

    public Task<string?> RevealAsync(string key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key)) return Task.FromResult<string?>(null);
        lock (_gate)
        {
            ReloadLocked();
            var rec = _file.Secrets.FirstOrDefault(s => string.Equals(s.Id, key, StringComparison.Ordinal));
            if (rec == null) return Task.FromResult<string?>(null);
            var bytes = Unprotect(rec.ProtectedValue);
            return Task.FromResult(bytes == null ? null : System.Text.Encoding.UTF8.GetString(bytes));
        }
    }

    public Task<bool> RemoveAsync(string key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key)) return Task.FromResult(false);
        lock (_gate)
        {
            ReloadLocked();
            var removed = _file.Secrets.RemoveAll(s => string.Equals(s.Id, key, StringComparison.Ordinal)) > 0;
            if (removed) SaveLocked();
            return Task.FromResult(removed);
        }
    }

    public Task<IReadOnlyList<string>> ListKeysAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            ReloadLocked();
            return Task.FromResult<IReadOnlyList<string>>(
                _file.Secrets.Select(s => s.Id).ToList());
        }
    }

    private StoreFile Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return new StoreFile();
            return JsonSerializer.Deserialize<StoreFile>(File.ReadAllText(_filePath)) ?? new StoreFile();
        }
        catch (Exception) { return new StoreFile(); }
    }

    /// <summary>Подхватить внешние изменения файла (другой процесс записал).</summary>
    private void ReloadLocked()
    {
        try
        {
            var raw = File.Exists(_filePath) ? File.ReadAllText(_filePath) : "";
            if (raw.Length == 0) return;
            var parsed = JsonSerializer.Deserialize<StoreFile>(raw);
            if (parsed != null) _file = parsed;
        }
        catch (Exception) { /* битый файл — работаем с кешем */ }
    }

    private void SaveLocked()
        => AtomicFileWriter.WriteText(_filePath,
            JsonSerializer.Serialize(_file, new JsonSerializerOptions { WriteIndented = true }));

    private static string Protect(byte[] bytes)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("MCP env secret store requires Windows DPAPI");
        return Convert.ToBase64String(ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
    }

    private static byte[]? Unprotect(string base64)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return ProtectedData.Unprotect(Convert.FromBase64String(base64), null, DataProtectionScope.CurrentUser); }
        catch (CryptographicException) { return null; }
        catch (FormatException) { return null; }
    }
}

/// <summary>
/// Адаптер <see cref="IMcpSecretStore"/> поверх существующего McpPermissionStore
/// (тот же DPAPI в mcp/permissions.json, куда смотрит McpClientManager по SecretRef).
/// ListKeysAsync не поддерживается этим стором → всегда пустой список
/// (для env-секретов нужен DpapiMcpSecretStore или SecretVault с list).
/// </summary>
public sealed class McpPermissionSecretStoreAdapter : IMcpSecretStore
{
    private readonly McpPermissionStore _inner;

    public McpPermissionSecretStoreAdapter(McpPermissionStore inner) => _inner = inner;

    public Task StoreAsync(string key, string value, CancellationToken ct)
    {
        _inner.StoreSecret(key, value);
        return Task.CompletedTask;
    }

    public Task<string?> RevealAsync(string key, CancellationToken ct)
        => Task.FromResult(_inner.TryRevealSecret(key));

    public Task<bool> RemoveAsync(string key, CancellationToken ct)
    {
        var existed = _inner.TryRevealSecret(key) != null;
        _inner.RemoveSecret(key); // void — идемпотентно
        return Task.FromResult(existed);
    }

    /// <summary>McpPermissionStore не перечисляет ключи — всегда пусто.</summary>
    public Task<IReadOnlyList<string>> ListKeysAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
}

/// <summary>Поиск исполняемых файлов рантаймов в PATH и стандартных каталогах (Windows).</summary>
public static class RuntimeLocator
{
    /// <summary>Есть ли исполняемый файл name (name.exe/name.cmd/name.bat) в PATH или известных каталогах.</summary>
    public static bool ExistsOnPath(string name)
        => FindOnPath(name) != null;

    /// <summary>Полный путь к исполняемому или null.</summary>
    public static string? FindOnPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = name.Trim();

        // Явный путь — проверяем напрямую.
        if ((n.Contains('\\') || n.Contains('/')) && File.Exists(n)) return n;

        var names = Path.HasExtension(n)
            ? new[] { n }
            : new[] { n + ".exe", n + ".cmd", n + ".bat", n };

        var dirs = new List<string>();
        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(path))
            dirs.AddRange(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        // Стандартные каталоги, которых может не быть в PATH сервисного процесса.
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(pf)) dirs.Add(Path.Combine(pf, "nodejs"));
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local)) dirs.Add(Path.Combine(local, "Programs", "uv"));
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(roaming)) dirs.Add(Path.Combine(roaming, "npm"));

        foreach (var dir in dirs)
        {
            foreach (var file in names)
            {
                try
                {
                    var full = Path.Combine(dir, file);
                    if (File.Exists(full)) return full;
                }
                catch (Exception) { /* битая запись PATH — пропускаем */ }
            }
        }
        return null;
    }
}

/// <summary>
/// Построитель <see cref="McpInstallPlan"/> из записи каталога + переопределений
/// пользователя (имя/команда/args/url/env_keys из аргументов mcp_server_install).
/// Для Windows npx/uvx оборачиваются в «cmd.exe /d /c …»: CreateProcess не
/// ищет .cmd по PATHEXT, поэтому голый «npx» в StdioClientTransport не стартует.
/// </summary>
public static class McpInstallPlanner
{
    /// <summary>
    /// Собрать план. Возвращает (plan, null) или (null, ошибка-на-русском).
    /// </summary>
    public static (McpInstallPlan? Plan, string? Error) Build(
        McpCatalogEntry entry,
        string? name = null,
        string? transport = null,
        string? command = null,
        string? args = null,
        string? url = null,
        IEnumerable<string>? extraEnvKeys = null)
    {
        var method = entry.InstallMethod;
        var pkg = (url ?? entry.PackageOrUrl ?? string.Empty).Trim();
        var rawCommand = !string.IsNullOrWhiteSpace(command) ? command.Trim() : entry.Command?.Trim();
        var rawArgs = !string.IsNullOrWhiteSpace(args) ? args.Trim() : entry.Args?.Trim() ?? "";

        // Явный transport/команда переопределяют метод записи.
        if (!string.IsNullOrWhiteSpace(url) || string.Equals(transport, "http", StringComparison.OrdinalIgnoreCase))
        {
            method = McpInstallMethod.RemoteHttp;
            pkg = !string.IsNullOrWhiteSpace(url) ? url.Trim() : pkg;
        }
        else if (!string.IsNullOrWhiteSpace(rawCommand))
        {
            var leaf = Path.GetFileNameWithoutExtension(rawCommand) ?? rawCommand;
            if (leaf.Equals("npx", StringComparison.OrdinalIgnoreCase)) method = McpInstallMethod.Npx;
            else if (leaf.Equals("uvx", StringComparison.OrdinalIgnoreCase) || leaf.Equals("uv", StringComparison.OrdinalIgnoreCase)) method = McpInstallMethod.Uvx;
            else if (leaf.Equals("cmd", StringComparison.OrdinalIgnoreCase) || leaf.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase))
            {
                // Уже обёрнуто: метод по первому слову args («npx …», «uvx …»).
                var first = rawArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .LastOrDefault(a => a is "npx" or "uvx" or "uv") ?? "";
                method = first.StartsWith("uv", StringComparison.OrdinalIgnoreCase)
                    ? McpInstallMethod.Uvx : McpInstallMethod.Npx;
            }
            else method = McpInstallMethod.Binary;
        }

        var secrets = new List<McpEnvSecretSpec>(entry.Secrets);
        if (extraEnvKeys != null)
        {
            foreach (var k in extraEnvKeys)
            {
                var key = (k ?? "").Trim();
                if (key.Length == 0 || secrets.Any(s => s.Key.Equals(key, StringComparison.OrdinalIgnoreCase))) continue;
                secrets.Add(new McpEnvSecretSpec(key, "Пользовательская переменная окружения.", Required: false));
            }
        }

        var serverName = !string.IsNullOrWhiteSpace(name) ? name.Trim() : entry.Name;
        if (serverName.Length == 0) return (null, "Пустое имя сервера");
        var serverId = string.IsNullOrWhiteSpace(entry.Id) ? McpServerCatalogService.SlugOf(serverName) : entry.Id;

        // Эффективные Command/Args/Url для McpOutgoingServer.
        string effCommand, effArgs, effUrl, display;
        switch (method)
        {
            case McpInstallMethod.RemoteHttp:
                if (!Uri.TryCreate(pkg, UriKind.Absolute, out var u)
                    || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
                    return (null, $"Некорректный URL удалённого MCP-сервера: {pkg}");
                effCommand = ""; effArgs = ""; effUrl = pkg; display = pkg;
                break;

            case McpInstallMethod.Binary:
                rawCommand ??= pkg;
                if (string.IsNullOrWhiteSpace(rawCommand))
                    return (null, "Не указан путь к бинарнику MCP-сервера");
                var isDownload = rawCommand.StartsWith("http", StringComparison.OrdinalIgnoreCase);
                if (!isDownload && !File.Exists(ExpandEnv(rawCommand)))
                    return (null, $"Бинарник не найден: {rawCommand}");
                effCommand = isDownload ? "" : QuoteIfNeeded(ExpandEnv(rawCommand));
                effArgs = rawArgs; effUrl = ""; display = $"{rawCommand} {rawArgs}".Trim();
                break;

            case McpInstallMethod.Uvx:
            {
                var inner = !string.IsNullOrWhiteSpace(rawCommand) && rawCommand != "uvx"
                    ? $"{rawCommand} {rawArgs}".Trim()
                    : $"uvx {(rawArgs.Length > 0 ? rawArgs : pkg)}".Trim();
                effCommand = WrapCommand(inner, out var wArgs);
                effArgs = wArgs; effUrl = ""; display = inner;
                break;
            }

            case McpInstallMethod.Npx:
            default:
            {
                var inner = !string.IsNullOrWhiteSpace(rawCommand) && rawCommand != "npx"
                    ? $"{rawCommand} {rawArgs}".Trim()
                    : $"npx {(rawArgs.Length > 0 ? rawArgs : "-y " + pkg)}".Trim();
                effCommand = WrapCommand(inner, out var wArgs);
                effArgs = wArgs; effUrl = ""; display = inner;
                break;
            }
        }

        var plan = new McpInstallPlan(
            ServerId: serverId,
            Name: serverName,
            Description: entry.Description,
            Method: method,
            PackageOrUrl: pkg,
            DisplayCommand: display,
            Transport: method == McpInstallMethod.RemoteHttp ? "http" : "stdio",
            Command: effCommand,
            Args: effArgs,
            Url: effUrl,
            Trust: "untrusted",
            RequiredSecrets: secrets,
            SourceUrl: entry.SourceUrl);
        return (plan, null);
    }

    /// <summary>
    /// Обёртка команды для Windows-запуска через cmd.exe: npx/uvx — .cmd-скрипты,
    /// голый CreateProcess их не находит. Возвращает «cmd.exe» + «/d /c &lt;inner&gt;».
    /// На не-Windows отдаёт команду как есть.
    /// </summary>
    internal static string WrapCommand(string inner, out string args)
    {
        if (OperatingSystem.IsWindows())
        {
            args = "/d /c " + inner;
            return "cmd.exe";
        }
        var first = inner.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        args = first.Length > 1 ? first[1] : "";
        return first.Length > 0 ? first[0] : inner;
    }

    private static string ExpandEnv(string path)
        => Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));

    private static string QuoteIfNeeded(string path)
        => path.Contains(' ') && !path.StartsWith('"') ? $"\"{path}\"" : path;
}

/// <summary>
/// Установщик MCP-серверов (BB-087): проверка рантайма → запись секретов в
/// DPAPI-сейф → атомарное добавление McpOutgoingServer в конфиг → живое
/// подключение tools/list без перезапуска → честный откат при любой ошибке.
///
/// Env-секреты (GITHUB_* и т.п.) хранятся в <see cref="IMcpSecretStore"/>
/// (по умолчанию DpapiMcpSecretStore, &lt;DataDir&gt;/mcp/env-secrets.json) и
/// перед подключением пробрасываются в окружение процесса — stdio-транспорт
/// SDK наследует env родителя (McpClientManager: InheritEnvironmentVariables=true),
/// поэтому дочерний npx-процесс видит ключи без их попадания в config.json/Args.
/// Bearer-токен HTTP-сервера уходит в sharedSecrets (McpPermissionStore — тот
/// самый resolver по SecretRef, что использует McpClientManager).
/// </summary>
public sealed class McpServerInstaller
{
    /// <summary>Проверка пакета на удалённом реестре до установки (npm view / pypi json).
    /// true — существует; false — точно нет (404); null — сеть недоступна (не блокер).</summary>
    public delegate Task<bool?> PackageProber(McpInstallMethod method, string package, CancellationToken ct);

    /// <summary>Сброс кешированного подключения сервера (McpClientManager.DisconnectAsync).</summary>
    public delegate Task DisconnectServer(McpOutgoingServer server);

    /// <summary>Статус подключения сервера для manage list (McpClientManager.GetStatus).</summary>
    public delegate McpServerState? ServerStatusProvider(McpOutgoingServer server);

    /// <summary>Живое обновление списка серверов в настройках (и rollback-события).</summary>
    public event EventHandler<McpServersChangedEventArgs>? McpServersChanged;

    /// <summary>Таймаут живого tools/list при установке, с (npx качает пакет при первом старте).</summary>
    public int VerifyTimeoutSeconds { get; set; } = 60;
    /// <summary>Таймаут tools/list при reconnect/manage, с.</summary>
    public int ReconnectTimeoutSeconds { get; set; } = 30;

    /// <summary>Корень данных приложения (&lt;DataDir&gt;): mcp/bin, mcp/env-secrets.json.</summary>
    public string DataDir { get; }

    private readonly Func<AppConfig> _getConfig;
    private readonly Func<Task>? _saveConfigAsync;
    private readonly Action? _saveConfig;
    private readonly IMcpToolTransport? _transport;
    private readonly IMcpSecretStore _envSecrets;
    private readonly IMcpSecretStore _sharedSecrets;
    private readonly Func<string, bool> _runtimeExists;
    private readonly PackageProber? _packageProber;
    private readonly DisconnectServer? _disconnect;
    private readonly ServerStatusProvider? _statusProvider;
    private readonly Func<HttpClient> _httpFactory;
    private readonly LoggingService? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public McpServerInstaller(
        Func<AppConfig> getConfig,
        Action? saveConfig = null,
        Func<Task>? saveConfigAsync = null,
        IMcpToolTransport? transport = null,
        IMcpSecretStore? envSecrets = null,
        IMcpSecretStore? sharedSecrets = null,
        Func<string, bool>? runtimeExists = null,
        PackageProber? packageProber = null,
        DisconnectServer? disconnect = null,
        ServerStatusProvider? statusProvider = null,
        Func<HttpClient>? httpFactory = null,
        string? dataDir = null,
        LoggingService? logger = null)
    {
        _getConfig = getConfig ?? throw new ArgumentNullException(nameof(getConfig));
        _saveConfig = saveConfig;
        _saveConfigAsync = saveConfigAsync;
        _transport = transport;
        DataDir = !string.IsNullOrWhiteSpace(dataDir)
            ? dataDir!
            : !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BUDDY_DATA_DIR"))
                ? Environment.GetEnvironmentVariable("BUDDY_DATA_DIR")!
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "BrainstormBuddy");
        _envSecrets = envSecrets ?? new DpapiMcpSecretStore(EnvSecretsFilePath);
        _sharedSecrets = sharedSecrets ?? _envSecrets;
        _runtimeExists = runtimeExists ?? RuntimeLocator.ExistsOnPath;
        _packageProber = packageProber ?? new PackageProber(RegistryPackageProbe);
        _disconnect = disconnect;
        _statusProvider = statusProvider;
        _httpFactory = httpFactory ?? (() => new HttpClient { Timeout = TimeSpan.FromSeconds(30) });
        _logger = logger;
    }

    private string EnvSecretsFilePath => Path.Combine(DataDir, "mcp", "env-secrets.json");
    private string BinDir(string serverId) => Path.Combine(DataDir, "mcp", "bin", serverId);

    private static string EnvKey(string serverId, string envName) => $"env:{serverId}:{envName}";
    private static string BearerKey(string serverId) => $"bearer:{serverId}";

    // ── install ──────────────────────────────────────────────────────────

    /// <summary>
    /// Установить сервер по плану. Полный цикл: валидация → рантайм → секреты →
    /// конфиг → live tools/list; при сбое на любом шаге — откат к исходному
    /// состоянию (сервер из конфига удалён, секреты стёрты, файлы почищены).
    /// </summary>
    public async Task<McpInstallResult> InstallAsync(
        McpInstallPlan plan,
        IReadOnlyDictionary<string, string>? secretValues,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var config = _getConfig();
        var secretsApplied = false;
        var envKeysApplied = new List<string>();
        var addedToConfig = false;
        string? downloadedDir = null;

        try
        {
            // 1. Базовая валидация и дедупликация.
            var err = ValidatePlan(plan, config, out var reason);
            if (err != null) return new McpInstallResult(false, reason, plan.ServerId, Error: err);

            // 2. Проверка рантайма до побочных эффектов.
            err = CheckRuntime(plan, out var missingRuntime);
            if (err != null) return new McpInstallResult(false, "runtime-missing", plan.ServerId, Error: err);
            _ = missingRuntime;

            // 3. Проверка пакета на реестре (мягкая: сеть-ошибка не блокирует).
            if (_packageProber != null && plan.Method is McpInstallMethod.Npx or McpInstallMethod.Uvx)
            {
                bool? exists;
                try { exists = await _packageProber(plan.Method, plan.PackageOrUrl, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { exists = null; }
                if (exists == false)
                    return new McpInstallResult(false, "package-not-found", plan.ServerId,
                        Error: $"Пакет не найден на реестре: {plan.PackageOrUrl}");
            }

            // 4. Обязательные секреты должны быть даны.
            var missing = plan.RequiredSecrets
                .Where(s => s.Required
                    && (secretValues == null
                        || !secretValues.TryGetValue(s.Key, out var v)
                        || string.IsNullOrWhiteSpace(v)))
                .Select(s => s.Key)
                .ToList();
            if (missing.Count > 0)
                return new McpInstallResult(false, "missing-secrets", plan.ServerId,
                    Error: "Не заданы секреты: " + string.Join(", ", missing));

            // 5. Binary: скачать/проверить файл до записи в конфиг.
            var effectivePlan = plan;
            if (plan.Method == McpInstallMethod.Binary)
            {
                var (binPath, binErr) = await EnsureBinaryAsync(plan, ct).ConfigureAwait(false);
                if (binErr != null)
                    return new McpInstallResult(false, "invalid-plan", plan.ServerId, Error: binErr);
                downloadedDir = binPath != null && binPath.StartsWith(BinDir(plan.ServerId), StringComparison.OrdinalIgnoreCase)
                    ? BinDir(plan.ServerId) : null;
                if (binPath != null && !string.Equals(binPath, plan.Command.Trim('"'), StringComparison.OrdinalIgnoreCase))
                    effectivePlan = plan with { Command = binPath, DisplayCommand = $"{binPath} {plan.Args}".Trim() };
            }

            // 6. Секреты — в DPAPI-сейфы (env — в envSecrets, bearer — в sharedSecrets).
            if (secretValues != null)
            {
                foreach (var spec in effectivePlan.RequiredSecrets)
                {
                    if (!secretValues.TryGetValue(spec.Key, out var value) || string.IsNullOrEmpty(value))
                        continue;
                    if (effectivePlan.Method == McpInstallMethod.RemoteHttp)
                    {
                        // Первый секрет удалённого сервера — Bearer-токен (SecretRef).
                        await _sharedSecrets.StoreAsync(BearerKey(effectivePlan.ServerId), value, ct)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await _envSecrets.StoreAsync(EnvKey(effectivePlan.ServerId, spec.Key), value, ct)
                            .ConfigureAwait(false);
                        envKeysApplied.Add(spec.Key);
                    }
                }
                secretsApplied = true;
            }

            // 7. Атомарное добавление в конфиг + сохранение.
            var server = new McpOutgoingServer
            {
                Id = effectivePlan.ServerId,
                Name = effectivePlan.Name,
                Transport = effectivePlan.Transport,
                Command = effectivePlan.Command,
                Args = effectivePlan.Args,
                Url = effectivePlan.Url,
                Trust = effectivePlan.Trust,
                Enabled = effectivePlan.Enabled,
                SecretRef = effectivePlan.Method == McpInstallMethod.RemoteHttp
                            && effectivePlan.RequiredSecrets.Count > 0
                            && secretValues?.Count > 0
                        ? BearerKey(effectivePlan.ServerId)
                        : "",
            };
            config.Mcp.OutgoingServers.RemoveAll(s => s.Id == server.Id);
            config.Mcp.OutgoingServers.Add(server);
            addedToConfig = true;
            await SaveConfigAsync().ConfigureAwait(false);

            // 8. Env-секреты в окружение процесса (stdio-наследование) + живой tools/list.
            if (envKeysApplied.Count > 0)
                ApplyProcessEnv(envKeysApplied, secretValues!);

            var tools = await VerifyConnectionAsync(server, VerifyTimeoutSeconds, ct).ConfigureAwait(false);
            if (tools == null)
            {
                // Откат: транспорт уже вернул null/исключение — чистим всё.
                await RollbackAsync(config, server, envKeysApplied, downloadedDir, addedToConfig, ct)
                    .ConfigureAwait(false);
                RaiseChanged("rolled-back", server.Id, "tools/list не ответил (таймаут или ошибка подключения)");
                return new McpInstallResult(false, "failed", server.Id,
                    Error: "Подключение и tools/list не удались — установка откачена.",
                    RolledBack: true);
            }

            RaiseChanged("installed", server.Id, null);
            _logger?.Info($"MCP install: «{server.Name}» установлен, инструментов {tools.Count}", "Mcp");
            return new McpInstallResult(true, "installed", server.Id, Tools: tools);
        }
        catch (OperationCanceledException)
        {
            // Отмена: грязное состояние откатываем на CancellationToken.None
            // (ct уже отменён — RollbackAsync(ct) бросила бы мгновенно).
            try
            {
                if (addedToConfig || secretsApplied || envKeysApplied.Count > 0 || downloadedDir != null)
                    await RollbackAsync(config, new McpOutgoingServer { Id = plan.ServerId },
                        envKeysApplied, downloadedDir, addedToConfig, CancellationToken.None)
                        .ConfigureAwait(false);
            }
            catch (Exception) { /* отмена важнее — чистка best-effort */ }
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Warn($"MCP install «{plan.Name}»: {ex.Message}", "Mcp");
            try
            {
                await RollbackAsync(config, new McpOutgoingServer { Id = plan.ServerId },
                    envKeysApplied, downloadedDir, addedToConfig, ct).ConfigureAwait(false);
            }
            catch (Exception rbEx)
            {
                _logger?.Warn($"MCP install rollback «{plan.Name}»: {rbEx.Message}", "Mcp");
            }
            RaiseChanged("rolled-back", plan.ServerId, ex.Message);
            return new McpInstallResult(false, "failed", plan.ServerId,
                Error: ex.Message, RolledBack: addedToConfig || secretsApplied);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ── manage ───────────────────────────────────────────────────────────

    /// <summary>Управление установленными серверами (сразу обновляет конфиг/UI).</summary>
    public async Task<McpManageResult> ManageAsync(
        McpManageAction action, string? serverId, CancellationToken ct)
    {
        var config = _getConfig();
        var server = string.IsNullOrWhiteSpace(serverId)
            ? null
            : config.Mcp.OutgoingServers.FirstOrDefault(s =>
                s.Id.Equals(serverId.Trim(), StringComparison.OrdinalIgnoreCase)
                || s.Name.Equals(serverId.Trim(), StringComparison.OrdinalIgnoreCase));

        switch (action)
        {
            case McpManageAction.List:
            {
                var rows = config.Mcp.OutgoingServers
                    .Select(s => new McpOutgoingServer
                    {
                        Id = s.Id, Name = s.Name, Transport = s.Transport,
                        Command = s.Command, Args = s.Args, Url = s.Url,
                        Trust = s.Trust, Enabled = s.Enabled, SecretRef = s.SecretRef,
                    })
                    .ToList();
                return new McpManageResult(true, "listed", Servers: rows);
            }

            case McpManageAction.Enable:
            case McpManageAction.Disable:
            {
                if (server == null) return NotFound(serverId);
                var enable = action == McpManageAction.Enable;
                if (server.Enabled == enable)
                    return new McpManageResult(true, enable ? "enabled" : "disabled", Server: server);
                server.Enabled = enable;
                await SaveConfigAsync().ConfigureAwait(false);
                if (!enable && _disconnect != null)
                    await SafeDisconnect(server).ConfigureAwait(false);
                if (enable)
                    await ApplyEnvironmentSecretsAsync(server.Id, ct).ConfigureAwait(false);
                RaiseChanged(enable ? "enabled" : "disabled", server.Id, null);
                return new McpManageResult(true, enable ? "enabled" : "disabled", Server: server);
            }

            case McpManageAction.Reconnect:
            {
                if (server == null) return NotFound(serverId);
                if (_disconnect != null) await SafeDisconnect(server).ConfigureAwait(false);
                await ApplyEnvironmentSecretsAsync(server.Id, ct).ConfigureAwait(false);
                var tools = await VerifyConnectionAsync(server, ReconnectTimeoutSeconds, ct).ConfigureAwait(false);
                if (tools == null)
                    return new McpManageResult(false, "failed",
                        Error: "Переподключение не удалось (tools/list не ответил).", Server: server);
                RaiseChanged("reconnected", server.Id, null);
                return new McpManageResult(true, "reconnected", Server: server, Tools: tools);
            }

            case McpManageAction.ListTools:
            {
                if (server == null) return NotFound(serverId);
                if (_transport == null)
                    return new McpManageResult(false, "failed", Error: "MCP-транспорт недоступен", Server: server);
                await ApplyEnvironmentSecretsAsync(server.Id, ct).ConfigureAwait(false);
                var tools = await VerifyConnectionAsync(server, ReconnectTimeoutSeconds, ct).ConfigureAwait(false);
                if (tools == null)
                    return new McpManageResult(false, "failed", Error: "tools/list не ответил", Server: server);
                return new McpManageResult(true, "tools", Server: server, Tools: tools);
            }

            case McpManageAction.Remove:
            {
                if (server == null) return NotFound(serverId);
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_disconnect != null) await SafeDisconnect(server).ConfigureAwait(false);
                    await RemoveSecretsAsync(server.Id, ct).ConfigureAwait(false);
                    TryDeleteDirectory(BinDir(server.Id));
                    config.Mcp.OutgoingServers.RemoveAll(s => s.Id == server.Id);
                    await SaveConfigAsync().ConfigureAwait(false);
                    RaiseChanged("removed", server.Id, null);
                    return new McpManageResult(true, "removed", Server: server);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    return new McpManageResult(false, "failed", Error: ex.Message, Server: server);
                }
                finally { _gate.Release(); }
            }

            default:
                return new McpManageResult(false, "failed", Error: $"Неизвестное действие: {action}");
        }
    }

    // ── env-секреты ──────────────────────────────────────────────────────

    /// <summary>
    /// Повторно применить env-секреты сервера из сейфа в окружение процесса
    /// (нужно при старте приложения и перед reconnect — DPAPI-сейф переживает
    /// рестарт, а окружение процесса нет). Вызывать для каждого stdio-сервера.
    /// </summary>
    public async Task ApplyEnvironmentSecretsAsync(string serverId, CancellationToken ct)
    {
        var prefix = $"env:{serverId}:";
        var keys = await _envSecrets.ListKeysAsync(ct).ConfigureAwait(false);
        foreach (var key in keys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var envName = key[prefix.Length..];
            var value = await _envSecrets.RevealAsync(key, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(value))
                TrySetEnv(envName, value);
        }
    }

    /// <summary>Применить env-секреты всех серверов конфига (точка вызова — старт приложения).</summary>
    public async Task ApplyAllEnvironmentSecretsAsync(CancellationToken ct)
    {
        foreach (var s in _getConfig().Mcp.OutgoingServers)
            await ApplyEnvironmentSecretsAsync(s.Id, ct).ConfigureAwait(false);
    }

    /// <summary>Раскрыть Bearer-токен HTTP-сервера (для ручного резолва SecretRef).</summary>
    public Task<string?> RevealBearerSecretAsync(string serverId, CancellationToken ct)
        => _sharedSecrets.RevealAsync(BearerKey(serverId), ct);

    // ── внутренности ─────────────────────────────────────────────────────

    private string? ValidatePlan(McpInstallPlan plan, AppConfig config, out string status)
    {
        status = "invalid-plan";
        if (string.IsNullOrWhiteSpace(plan.ServerId) || string.IsNullOrWhiteSpace(plan.Name))
            return "Пустой id/имя сервера в плане установки";
        if (config.Mcp.OutgoingServers.Any(s => s.Id.Equals(plan.ServerId, StringComparison.OrdinalIgnoreCase)))
        {
            status = "already-exists";
            return $"Сервер с id «{plan.ServerId}» уже установлен";
        }
        if (plan.Method == McpInstallMethod.RemoteHttp && string.IsNullOrWhiteSpace(plan.Url))
            return "RemoteHttp-план без URL";
        var binaryPendingDownload = plan.Method == McpInstallMethod.Binary
            && plan.PackageOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase);
        if (plan.Method != McpInstallMethod.RemoteHttp && !binaryPendingDownload
            && string.IsNullOrWhiteSpace(plan.Command))
            return "stdio-план без команды запуска";
        return null;
    }

    private string? CheckRuntime(McpInstallPlan plan, out string? missing)
    {
        missing = null;
        switch (plan.Method)
        {
            case McpInstallMethod.Npx:
                if (!_runtimeExists("npx"))
                {
                    missing = "npx (Node.js)";
                    return "Не найден npx — установите Node.js (nodejs.org) и повторите.";
                }
                break;
            case McpInstallMethod.Uvx:
                if (!_runtimeExists("uvx") && !_runtimeExists("uv"))
                {
                    missing = "uv/uvx (astral)";
                    return "Не найден uvx — установите uv (docs.astral.sh/uv) и повторите.";
                }
                break;
            case McpInstallMethod.Binary:
                // Файл/URL проверяется на шаге EnsureBinaryAsync.
                break;
            case McpInstallMethod.RemoteHttp:
                break;
        }
        return null;
    }

    /// <summary>Binary: http(s) — скачать в mcp/bin/&lt;id&gt;/ с проверкой размера; локальный — вернуть путь.</summary>
    private async Task<(string? Path, string? Error)> EnsureBinaryAsync(McpInstallPlan plan, CancellationToken ct)
    {
        var src = plan.PackageOrUrl;
        if (string.IsNullOrWhiteSpace(src)) src = plan.Command;
        if (src.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || src.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var dir = BinDir(plan.ServerId);
                Directory.CreateDirectory(dir);
                var fileName = Path.GetFileName(new Uri(src).LocalPath);
                if (string.IsNullOrWhiteSpace(fileName) || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    fileName = plan.ServerId + ".exe";
                var dest = Path.Combine(dir, fileName);
                using var http = _httpFactory();
                var bytes = await http.GetByteArrayAsync(src, ct).ConfigureAwait(false);
                if (bytes == null || bytes.Length < 1024)
                    return (null, $"Скачанный файл подозрительно мал ({bytes?.Length ?? 0} байт): {src}");
                await File.WriteAllBytesAsync(dest, bytes, ct).ConfigureAwait(false);
                return (dest, null);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return (null, $"Не удалось скачать бинарник: {ex.Message}");
            }
        }
        var local = Environment.ExpandEnvironmentVariables(src.Trim().Trim('"'));
        if (!File.Exists(local))
            return (null, $"Бинарник не найден: {src}");
        return (local, null);
    }

    /// <summary>Живой tools/list через транспорт; null — ошибка/таймаут (без деталей наверх).</summary>
    private async Task<IReadOnlyList<McpToolSpec>?> VerifyConnectionAsync(
        McpOutgoingServer server, int timeoutSeconds, CancellationToken ct)
    {
        if (_transport == null) return null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            return await _transport.ListToolsAsync(server, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null; // таймаут — откат снаружи
        }
        catch (Exception ex)
        {
            _logger?.Debug($"MCP install verify «{server.Name}»: {ex.Message}", "Mcp");
            return null;
        }
    }

    /// <summary>Откат: отключить клиент → убрать сервер из конфига → стереть секреты → по чистить файлы/env.</summary>
    private async Task RollbackAsync(
        AppConfig config,
        McpOutgoingServer server,
        List<string> envKeysApplied,
        string? downloadedDir,
        bool addedToConfig,
        CancellationToken ct)
    {
        if (_disconnect != null) await SafeDisconnect(server).ConfigureAwait(false);
        await RemoveSecretsAsync(server.Id, ct).ConfigureAwait(false);
        foreach (var envName in envKeysApplied)
            TrySetEnv(envName, null);
        if (downloadedDir != null) TryDeleteDirectory(downloadedDir);
        if (addedToConfig)
        {
            config.Mcp.OutgoingServers.RemoveAll(s => s.Id == server.Id);
            await SaveConfigAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Стирание всех секретов сервера: env:* + bearer + сброс env-процесса.</summary>
    private async Task RemoveSecretsAsync(string serverId, CancellationToken ct)
    {
        var prefix = $"env:{serverId}:";
        IReadOnlyList<string> keys;
        try { keys = await _envSecrets.ListKeysAsync(ct).ConfigureAwait(false); }
        catch (Exception) { keys = Array.Empty<string>(); }
        foreach (var key in keys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            TrySetEnv(key[prefix.Length..], null);
            try { await _envSecrets.RemoveAsync(key, ct).ConfigureAwait(false); }
            catch (Exception) { /* сейф недоступен — продолжаем чистку */ }
        }
        try { await _sharedSecrets.RemoveAsync(BearerKey(serverId), ct).ConfigureAwait(false); }
        catch (Exception) { /* то же */ }
    }

    /// <summary>Запись env-переменных в окружение процесса (наследуется stdio-дочерними).</summary>
    private static void ApplyProcessEnv(List<string> envKeys, IReadOnlyDictionary<string, string> values)
    {
        foreach (var envName in envKeys)
        {
            if (values.TryGetValue(envName, out var v) && !string.IsNullOrEmpty(v))
                TrySetEnv(envName, v);
        }
    }

    private static void TrySetEnv(string name, string? value)
    {
        try { Environment.SetEnvironmentVariable(name, value); }
        catch (Exception) { /* readonly env — ничего не поделать */ }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception) { /* занято/уже удалено — оставляем как есть */ }
    }

    private async Task SafeDisconnect(McpOutgoingServer server)
    {
        if (_disconnect == null) return;
        try { await _disconnect(server).ConfigureAwait(false); }
        catch (Exception) { /* клиент уже мёртв — ок */ }
    }

    private async Task SaveConfigAsync()
    {
        if (_saveConfigAsync != null) await _saveConfigAsync().ConfigureAwait(false);
        else _saveConfig?.Invoke();
    }

    private void RaiseChanged(string change, string? serverId, string? error)
    {
        try
        {
            McpServersChanged?.Invoke(this,
                new McpServersChangedEventArgs { Change = change, ServerId = serverId, Error = error });
        }
        catch (Exception) { /* подписчик не должен ломать установку */ }
    }

    private static McpManageResult NotFound(string? serverId)
        => new(false, "server-not-found", Error: $"MCP-сервер не найден: {serverId}");

    /// <summary>GET-проверка пакета: npm registry 200/404, PyPI JSON 200/404; сеть-ошибка → null.</summary>
    private static async Task<bool?> RegistryPackageProbe(
        McpInstallMethod method, string package, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            string url = method == McpInstallMethod.Uvx
                ? "https://pypi.org/pypi/" + Uri.EscapeDataString(package) + "/json"
                : "https://registry.npmjs.org/" + package.Replace("/", "%2F", StringComparison.Ordinal);
            using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound) return false;
            return resp.IsSuccessStatusCode ? true : null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return null; }
    }
}
