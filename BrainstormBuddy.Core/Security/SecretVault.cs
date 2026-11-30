using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BrainstormBuddy.Core.Security;

/// <summary>
/// Сейф паролей/ключей Buddy (BB-086): записи лежат в
/// &lt;DataDir&gt;/vault/secrets.json, каждый секрет — DPAPI-блоб
/// (<see cref="DataProtectionScope.CurrentUser"/>) в base64. Файл
/// переносится между учётками только через зашифрованный .bbpack
/// (<c>vault-secrets.json</c> внутри ZIP, см. PortableArchiveSecrets);
/// чужой DPAPI-блоб без переноса не расшифруется — и не сольётся.
///
/// Гарантии утечек:
///  - <see cref="VaultEntryMeta"/> НИКОГДА не содержит секрет — только его
///    отдают наружу (UI и vault_list).
///  - Секрет покидает сейф лишь двумя путями: <see cref="TryResolveForDomain"/>
///    (после СТРОГОЙ проверки домена текущей вкладки — для vault_fill в
///    браузер) и <see cref="TryGetSecretForInternalHost"/> (внутренний хост:
///    MCP/autofill — НЕ для LLM), плюс <see cref="ExportDecryptedForBackup"/>
///    строго в память шифрованного архива.
///  - Логи не пишем вообще: вызывающий видит только метаданные и статусы.
///
/// Потокобезопасно (единый lock); запись атомарная (tmp-файл + Move).
/// </summary>
public sealed class SecretVault
{
    /// <summary>Путь файла сейфа внутри профиля (vault/secrets.json).</summary>
    public const string StoreRelativePath = "vault/secrets.json";

    private static readonly Regex AliasRe = new(
        @"^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex HostRe = new(
        @"^[a-z0-9]([a-z0-9.-]{0,251}[a-z0-9])?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Ipv4Re = new(
        @"^\d{1,3}(\.\d{1,3}){3}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions StoreJson = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    private static readonly JsonSerializerOptions ReadJson = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private readonly Func<string> _dataDir;
    private readonly object _gate = new();

    /// <param name="dataDir">Делегат каталога профиля (читается лениво —
    /// как у остальных сервисов, чтобы AppDataDir был готов на момент вызова).</param>
    public SecretVault(Func<string> dataDir)
        => _dataDir = dataDir ?? throw new ArgumentNullException(nameof(dataDir));

    /// <summary>Полный путь файла сейфа (для диагностики/UI, без чтения).</summary>
    public string StorePath
        => Path.Combine(_dataDir(), "vault", "secrets.json");

    /// <summary>true — файл сейфа существует и читается (DPAPI-обёртки могут
    /// при этом оказаться чужими — см. TryResolveForDomain → Unavailable).</summary>
    public bool HasEntries
    {
        get
        {
            lock (_gate)
                return (ReadStore(StorePath) ?? new List<VaultStoredRecord>()).Count > 0;
        }
    }

    // ==================== Публичный API ====================

    /// <summary>Метаданные всех записей (без секретов) — безопасно для UI и vault_list.</summary>
    public IReadOnlyList<VaultEntryMeta> ListMeta()
    {
        lock (_gate)
            return (ReadStore(StorePath) ?? new List<VaultStoredRecord>())
                .Select(ToMeta)
                .OrderBy(m => m.Alias, StringComparer.Ordinal)
                .ToList();
    }

    /// <summary>
    /// Добавить/обновить запись. alias — стабильный ключ (lower, [a-z0-9._-]);
    /// domain — хост или URL (нормализуется к eTLD+1-подобному хосту + схеме).
    /// Секрет шифруется DPAPI текущей учётной записи ДО записи на диск.
    /// kind: password | api_key | token.
    /// </summary>
    public VaultEntryMeta AddOrUpdate(
        string alias, string domain, string? login, string plaintextSecret,
        string? label, string kind, string? notes)
    {
        var a = NormalizeAlias(alias);
        if (!TryNormalizeDomain(domain, out var dom, out var host, out var scheme))
            throw new ArgumentException(
                UiText.Tr("Некорректный домен записи сейфа: ", "Invalid vault entry domain: ") + domain,
                nameof(domain));
        if (string.IsNullOrEmpty(plaintextSecret))
            throw new ArgumentException(
                UiText.Tr("Секрет не может быть пустым.", "Secret must not be empty."),
                nameof(plaintextSecret));
        var k = NormalizeKind(kind);
        var protectedBlob = ProtectCurrentUser(Encoding.UTF8.GetBytes(plaintextSecret))
            ?? throw new InvalidOperationException(UiText.Tr(
                "DPAPI недоступен: сейф работает только на Windows.",
                "DPAPI is unavailable: the vault is Windows-only."));

        lock (_gate)
        {
            var path = StorePath;
            var records = ReadStore(path)
                ?? throw new IOException(UiText.Tr(
                    "Файл сейфа повреждён — запись отклонена, чтобы не затереть данные.",
                    "Vault file is corrupt; write refused to avoid data loss."));
            var now = DateTime.UtcNow;
            var existing = records.FirstOrDefault(r =>
                string.Equals(r.Alias, a, StringComparison.Ordinal));
            if (existing != null)
            {
                existing.Domain = dom;
                existing.Host = host;
                existing.Scheme = scheme;
                existing.Login = EmptyToNull(login);
                existing.Label = EmptyToNull(label);
                existing.Kind = k;
                existing.Notes = EmptyToNull(notes);
                existing.ProtectedSecretBase64 = protectedBlob;
                existing.UpdatedUtc = now;
            }
            else
            {
                records.Add(new VaultStoredRecord
                {
                    Alias = a,
                    Domain = dom,
                    Host = host,
                    Scheme = scheme,
                    Login = EmptyToNull(login),
                    Label = EmptyToNull(label),
                    Kind = k,
                    Notes = EmptyToNull(notes),
                    ProtectedSecretBase64 = protectedBlob,
                    CreatedUtc = now,
                    UpdatedUtc = now,
                });
            }
            WriteStoreAtomic(path, records);
            return ToMeta(records.First(r => string.Equals(r.Alias, a, StringComparison.Ordinal)));
        }
    }

    /// <summary>Удалить запись по alias. false — записи не было.</summary>
    public bool Delete(string alias)
    {
        lock (_gate)
        {
            var path = StorePath;
            var records = ReadStore(path) ?? new List<VaultStoredRecord>();
            var removed = records.RemoveAll(r =>
                string.Equals(r.Alias, alias, StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return false;
            WriteStoreAtomic(path, records);
            return true;
        }
    }

    /// <summary>Валидность alias (lower, [a-z0-9._-], 1-64, начинать с буквы/цифры) — для UI-валидации до AddOrUpdate.</summary>
    public static bool IsValidAlias(string alias)
        => alias != null && AliasRe.IsMatch(alias.Trim().ToLowerInvariant());

    /// <summary>
    /// Разрешить секрет для ТЕКУЩЕЙ страницы браузера (vault_autofill).
    /// Строгая проверка в C# до выдачи секрета: схема http разрешена только
    /// если запись сама сохранена с http:// (защита от даунгрейда https→http),
    /// хост — точное совпадение или поддомен ожидаемого (login.example.com ✓,
    /// evil-example.com / example.com.evil.org ✗), IP и localhost — только
    /// точное совпадение.
    /// </summary>
    public VaultResolveResult TryResolveForDomain(string alias, string? currentPageUrl)
    {
        VaultStoredRecord? rec;
        lock (_gate)
        {
            rec = (ReadStore(StorePath) ?? new List<VaultStoredRecord>())
                .FirstOrDefault(r => string.Equals(r.Alias, alias, StringComparison.Ordinal));
        }
        if (rec == null)
            return new VaultResolveResult(VaultResolveStatus.NotFound, null, null, null);
        if (string.IsNullOrWhiteSpace(currentPageUrl) ||
            !Uri.TryCreate(currentPageUrl.Trim(), UriKind.Absolute, out var uri))
            return new VaultResolveResult(VaultResolveStatus.DomainMismatch, rec.Domain, null, null);
        if (!DomainMatches(rec, uri))
            return new VaultResolveResult(
                VaultResolveStatus.DomainMismatch, rec.Domain, PageHostOf(uri), null);

        var raw = UnprotectCurrentUser(rec.ProtectedSecretBase64);
        if (raw == null)
            return new VaultResolveResult(VaultResolveStatus.Unavailable, rec.Domain, PageHostOf(uri), null);
        try
        {
            return new VaultResolveResult(
                VaultResolveStatus.Ok, rec.Domain, PageHostOf(uri), Encoding.UTF8.GetString(raw));
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    /// <summary>
    /// Секрет для ВНУТРЕННЕГО потребителя (MCP-коннектор, http-client autofill)
    /// БЕЗ проверки страницы — вызывающий сам отвечает за канал. НИКОГДА не
    /// проксировать в ответ LLM/логи. null — нет записи или блоб чужой/битый.
    /// </summary>
    public string? TryGetSecretForInternalHost(string alias)
    {
        VaultStoredRecord? rec;
        lock (_gate)
        {
            rec = (ReadStore(StorePath) ?? new List<VaultStoredRecord>())
                .FirstOrDefault(r => string.Equals(r.Alias, alias, StringComparison.Ordinal));
        }
        var raw = rec == null ? null : UnprotectCurrentUser(rec.ProtectedSecretBase64);
        if (raw == null) return null;
        try { return Encoding.UTF8.GetString(raw); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    // ==================== Перенос в .bbpack ====================

    /// <summary>
    /// Расшифровать все записи для укладки в ШИФРОВАННЫЙ .bbpack
    /// (vault-secrets.json внутри AES-256-GCM ZIP). Возвращает null, если
    /// DPAPI недоступен — архив тогда идёт без секретов сейфа, а UI
    /// предупреждает. Plaintext живёт только в памяти, на диск отдельным
    /// файлом не падает никогда.
    /// </summary>
    public List<VaultBackupRecord>? ExportDecryptedForBackup()
    {
        List<VaultStoredRecord> records;
        lock (_gate)
            records = ReadStore(StorePath) ?? new List<VaultStoredRecord>();
        var result = new List<VaultBackupRecord>(records.Count);
        foreach (var r in records)
        {
            var raw = UnprotectCurrentUser(r.ProtectedSecretBase64);
            if (raw == null) continue; // чужой блоб — просто не переносится
            try
            {
                result.Add(new VaultBackupRecord(
                    r.Alias, r.Domain, r.Host, r.Scheme, r.Login, r.Label, r.Kind, r.Notes,
                    Convert.ToBase64String(raw), r.CreatedUtc, r.UpdatedUtc));
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        return result;
    }

    /// <summary>
    /// Перешифровать записи из расшифрованного .bbpack под DPAPI ТЕКУЩЕЙ
    /// учётной записи и целиком заменить содержимое сейфа (импорт — это
    /// состояние архива, слияние не делаем: alias-конфликты невозможны,
    /// файл перезаписывается атомарно). Возвращает число привязанных записей.
    /// </summary>
    public int ImportAndReprotectFromBackup(IReadOnlyList<VaultBackupRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        var rebuilt = new List<VaultStoredRecord>(records.Count);
        foreach (var r in records)
        {
            byte[] raw;
            try { raw = Convert.FromBase64String(r.SecretBase64); }
            catch { continue; }
            var blob = ProtectCurrentUser(raw);
            CryptographicOperations.ZeroMemory(raw);
            if (blob == null) continue;
            if (!TryNormalizeDomain(r.Domain, out var dom, out var host, out var scheme))
                continue;
            rebuilt.Add(new VaultStoredRecord
            {
                Alias = NormalizeAlias(r.Alias),
                Domain = dom,
                Host = host,
                Scheme = scheme,
                Login = r.Login,
                Label = r.Label,
                Kind = NormalizeKind(r.Kind),
                Notes = r.Notes,
                ProtectedSecretBase64 = blob,
                CreatedUtc = r.CreatedUtc,
                UpdatedUtc = r.UpdatedUtc,
            });
        }
        lock (_gate)
            WriteStoreAtomic(StorePath, rebuilt);
        return rebuilt.Count;
    }

    // ==================== Проверка домена ====================

    /// <summary>
    /// Строгое совпадение хоста страницы с записью: точный хост или поддомен
    /// ожидаемого (example.com → login.example.com ✓; evil-example.com и
    /// example.com.evil.org ✗). IP/localhost — только точное совпадение
    /// (поддомены для них не определены). Схема обязана совпадать с записью:
    /// https-запись на http-страницу не уходит (даунгрейд), http-запись на
    /// https-страницу — тоже (другой origin); прочие схемы отклоняются.
    /// </summary>
    public static bool DomainMatches(VaultStoredRecord entry, Uri pageUri)
    {
        var pageIsHttp = string.Equals(pageUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        var pageIsHttps = string.Equals(pageUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        if (!pageIsHttp && !pageIsHttps)
            return false; // чужая схема (file:, javascript: и т.п.) — не origin записи
        var expectHttp = string.Equals(entry.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal);
        if (expectHttp != pageIsHttp)
            return false; // и даунгрейд https→http, и смена origin http→https — отказ
        var host = PageHostOf(pageUri);
        var expected = entry.Host;
        if (host.Length == 0 || expected.Length == 0) return false;
        if (string.Equals(host, expected, StringComparison.Ordinal)) return true;
        if (IsIpOrLocalhost(expected)) return false;
        return host.EndsWith("." + expected, StringComparison.Ordinal);
    }

    /// <summary>Нормализованный хост страницы для сравнения (IdnHost, нижний регистр).</summary>
    public static string PageHostOf(Uri uri)
    {
        var h = uri.IdnHost ?? uri.Host ?? "";
        return h.Trim().TrimEnd('.').ToLowerInvariant();
    }

    /// <summary>
    /// Нормализация домена записи: «example.com», «https://login.example.com/path»
    /// → domain=login.example.com, host=login.example.com, scheme=https;
    /// «http://intranet.local» → scheme=http (единственный способ разрешить http).
    /// Выдаёт false на невалидном вводе — вызывающий отвечает ошибкой.
    /// </summary>
    public static bool TryNormalizeDomain(
        string input, out string domain, out string host, out string scheme)
    {
        domain = host = scheme = "";
        if (string.IsNullOrWhiteSpace(input)) return false;
        var s = input.Trim();
        Uri? uri = null;
        if (s.Contains("://", StringComparison.Ordinal))
            Uri.TryCreate(s, UriKind.Absolute, out uri);
        else if (s.StartsWith("http:", StringComparison.OrdinalIgnoreCase) ||
                 s.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
            Uri.TryCreate(s.Replace(":", "://", StringComparison.Ordinal), UriKind.Absolute, out uri);
        if (uri != null)
        {
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                return false;
            scheme = uri.Scheme;
            host = PageHostOf(uri);
        }
        else
        {
            // Голый хост/домен: отрезаем возможный путь и порт.
            var slash = s.IndexOf('/');
            if (slash >= 0) s = s[..slash];
            var colon = s.IndexOf(':');
            if (colon >= 0) s = s[..colon];
            host = s.Trim().TrimStart('@').TrimEnd('.').ToLowerInvariant();
            scheme = "https";
        }
        if (!IsValidHost(host)) return false;
        domain = host;
        return true;
    }

    // ==================== Внутреннее (общий формат файла) ====================

    /// <summary>Прочитать файл сейфа. null — файл битый (запись должна отказаться,
    /// чтобы не затереть чужие блобы); пустой список — файла нет.</summary>
    internal static List<VaultStoredRecord>? ReadStore(string path)
    {
        if (!File.Exists(path)) return new List<VaultStoredRecord>();
        try
        {
            var f = JsonSerializer.Deserialize<VaultStoreFile>(File.ReadAllText(path), ReadJson);
            return f?.Entries ?? new List<VaultStoredRecord>();
        }
        catch { return null; }
    }

    /// <summary>Атомарная запись: tmp + Move в том же каталоге.</summary>
    internal static void WriteStoreAtomic(string path, List<VaultStoredRecord> records)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tmp,
                JsonSerializer.Serialize(new VaultStoreFile(1, records), StoreJson));
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    internal static string? ProtectCurrentUser(byte[] bytes)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return Convert.ToBase64String(
                ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
        }
        catch { return null; }
    }

    internal static byte[]? UnprotectCurrentUser(string base64)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return ProtectedData.Unprotect(
                Convert.FromBase64String(base64), null, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException) { return null; }
        catch (FormatException) { return null; }
    }

    internal static VaultEntryMeta ToMeta(VaultStoredRecord r) => new(
        r.Alias, r.Domain, r.Login, r.Label, r.Kind, r.Notes, r.CreatedUtc, r.UpdatedUtc);

    private static bool IsIpOrLocalhost(string host)
        => host == "localhost" || host == "::1" || Ipv4Re.IsMatch(host) || host.Contains(':');

    private static bool IsValidHost(string host)
        => host.Length is > 0 and <= 253
           && (host == "localhost" || host.Contains(':') /* ipv6 */
               || Ipv4Re.IsMatch(host) || HostRe.IsMatch(host))
           && !host.Contains("..");

    private static string NormalizeAlias(string alias)
    {
        var a = (alias ?? "").Trim().ToLowerInvariant();
        if (!AliasRe.IsMatch(a))
            throw new ArgumentException(UiText.Tr(
                "Alias записи сейфа: латиница/цифры/._- до 64 символов, начинать с буквы или цифры.",
                "Vault alias: latin letters/digits/._- up to 64 chars, starting with a letter or digit."),
                nameof(alias));
        return a;
    }

    private static string NormalizeKind(string? kind)
        => (kind ?? "").Trim().ToLowerInvariant() switch
        {
            "api_key" => "api_key",
            "token" => "token",
            _ => "password",
        };

    private static string? EmptyToNull(string? s)
        => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

/// <summary>Метаданные записи сейфа — НИКОГДА не содержит секрет.</summary>
public sealed record VaultEntryMeta(
    string Alias,
    string Domain,
    string? Login,
    string? Label,
    /// <summary>password | api_key | token</summary>
    string Kind,
    string? Notes,
    DateTime CreatedUtc,
    DateTime UpdatedUtc);

/// <summary>Файловая запись: секрет — только DPAPI-блоб (base64).</summary>
public sealed class VaultStoredRecord
{
    [JsonPropertyName("alias")] public string Alias { get; set; } = "";
    /// <summary>Нормализованный домен записи (host; как вводил пользователь — нормализованный вид).</summary>
    [JsonPropertyName("domain")] public string Domain { get; set; } = "";
    /// <summary>Ожидаемый хост для строгой проверки (нижний регистр).</summary>
    [JsonPropertyName("host")] public string Host { get; set; } = "";
    /// <summary>Ожидаемая схема: http — только явно сохранённая, иначе https.</summary>
    [JsonPropertyName("scheme")] public string Scheme { get; set; } = "https";
    [JsonPropertyName("login")] public string? Login { get; set; }
    [JsonPropertyName("label")] public string? Label { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; set; } = "password";
    [JsonPropertyName("notes")] public string? Notes { get; set; }
    [JsonPropertyName("protectedSecret")] public string ProtectedSecretBase64 { get; set; } = "";
    [JsonPropertyName("createdUtc")] public DateTime CreatedUtc { get; set; }
    [JsonPropertyName("updatedUtc")] public DateTime UpdatedUtc { get; set; }
}

/// <summary>Корневой объект vault/secrets.json.</summary>
public sealed record VaultStoreFile(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("entries")] List<VaultStoredRecord> Entries);

/// <summary>
/// Запись для переноса внутри зашифрованного .bbpack (vault-secrets.json):
/// секрет — plaintext-base64, на диск не падает, живёт только в памяти между
/// ExportDecryptedForBackup и укладкой в AES-256-GCM ZIP / ImportAndReprotectFromBackup.
/// </summary>
public sealed record VaultBackupRecord(
    string Alias, string Domain, string Host, string Scheme,
    string? Login, string? Label, string Kind, string? Notes,
    string SecretBase64, DateTime CreatedUtc, DateTime UpdatedUtc);

public enum VaultResolveStatus
{
    /// <summary>Секрет разрешён — домен страницы строго совпал.</summary>
    Ok,
    /// <summary>Записи с таким alias нет.</summary>
    NotFound,
    /// <summary>Страница не на домене записи (фишинг/чужой хост/http-даунгрейд) — секрет не выдан.</summary>
    DomainMismatch,
    /// <summary>Блоб не расшифровался этой учётной записью (перенос без .bbpack).</summary>
    Unavailable,
}

/// <summary>
/// Исход разрешения секрета: Secret не-null ТОЛЬКО при Ok. ExpectedDomain/
/// ActualHost — для честного ответа модели без утечки (секрет наружу не идёт
/// ни при каком статусе, кроме Ok — и тогда только в браузерный vault_fill).
/// </summary>
public sealed record VaultResolveResult(
    VaultResolveStatus Status,
    string? ExpectedDomain,
    string? ActualHost,
    string? Secret);
