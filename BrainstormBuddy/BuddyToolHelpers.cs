// Реализации host-интерфейсов BB-079, не зависящие от WPF: линкуемые
// файлы тестами по существующей схеме (<Compile Link>).
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Config;
using BrainstormBuddy.Tools;
using BrainstormBuddy.Tools.Host;
using BrainstormBuddy.Voice.Tools;

namespace BrainstormBuddy;

/// <summary>
/// Парсер UI-поля «корни файлового доступа» (по одному пути в строке) в
/// список для <see cref="BuddyToolsConfig.FileRoots"/> и обратно.
/// Пустые строки и пробелы отбрасываются; дубликаты схлопываются без учёта регистра.
/// </summary>
public static class BuddyFileRootsParser
{
    public static IReadOnlyList<string> Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<string>();
        foreach (var raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (seen.Add(line)) roots.Add(line);
        }
        return roots;
    }

    public static string Join(IEnumerable<string>? roots)
        => roots == null ? "" : string.Join(Environment.NewLine, roots.Where(r => !string.IsNullOrWhiteSpace(r)));
}

/// <summary>
/// Endpoint Browser Relay из env BUDDY_BROWSER_RELAY. Чистый helper —
/// без env релея нет, клиент обязан вернуть IsAvailable=false.
/// </summary>
public static class BuddyRelayEndpoint
{
    public const string EnvVar = "BUDDY_BROWSER_RELAY";

    /// <summary>Абсолютный http(s) URI базового endpoint'а или null.</summary>
    public static Uri? TryResolve()
    {
        var raw = Environment.GetEnvironmentVariable(EnvVar)?.Trim();
        if (string.IsNullOrEmpty(raw)) return null;
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : null;
    }
}

/// <summary>
/// Единственный HTTP-клиент к Browser Relay. Команды — фиксированный набор
/// (open|tabs|snapshot|screenshot|act|close): POST {command, args} → JsonObject ответа.
/// </summary>
public sealed class HttpBuddyBrowserRelayClient : IBrowserRelayClient
{
    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(45);

    public async Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        var uri = BuddyRelayEndpoint.TryResolve();
        if (uri == null) return false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(PingTimeout);
            using var http = new HttpClient();
            // /health — основной пробойник; если relay не отвечает 2xx на нём,
            // корневой GET тоже годится как признак живого сервиса.
            var health = new Uri(uri, "/health");
            using var resp = await http.GetAsync(health, cts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) return true;
            using var root = await http.GetAsync(uri, cts.Token).ConfigureAwait(false);
            return true; // любой HTTP-ответ = сервис жив
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<JsonObject?> SendAsync(string command, JsonObject args, CancellationToken ct)
    {
        var uri = BuddyRelayEndpoint.TryResolve();
        if (uri == null)
            return new JsonObject { ["ok"] = false, ["error"] = $"relay endpoint not configured ({BuddyRelayEndpoint.EnvVar})" };
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(SendTimeout);
            using var http = new HttpClient();
            var payload = new JsonObject
            {
                ["command"] = command,
                ["args"] = args?.DeepClone() as JsonObject ?? new JsonObject(),
            };
            using var content = new StringContent(payload.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync(uri, content, cts.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return new JsonObject { ["ok"] = false, ["error"] = $"relay HTTP {(int)resp.StatusCode}", ["body"] = Truncate(body, 500) };
            if (string.IsNullOrWhiteSpace(body)) return new JsonObject { ["ok"] = true };
            var parsed = JsonNode.Parse(body);
            return parsed as JsonObject
                ?? new JsonObject { ["ok"] = true, ["result"] = parsed?.DeepClone() };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "relay timeout" };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = $"relay error: {ex.Message}" };
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}

/// <summary>
/// UI-строка таблицы голосовых команд. Чистый маппинг UI ⇄ config
/// (<see cref="BuddyVoiceCommand"/>), тестируется без WPF.
/// </summary>
public sealed class BuddyVoiceCommandRow
{
    /// <summary>Маркер «аргументы не требуются» в UI-поле (никогда не пишется в конфиг).</summary>
    public static string NoArgsMarker => UiText.Tr("Не требуются", "Not required");

    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>Aliases через запятую (UI-формат).</summary>
    public string AliasesText { get; set; } = "";
    public string ToolId { get; set; } = "";
    public string ArgumentsJson { get; set; } = "";

    /// <summary>Полностью пустая строка таблицы (ни одно смысловое поле не заполнено).</summary>
    public bool IsEmpty()
        => string.IsNullOrWhiteSpace(Id)
           && string.IsNullOrWhiteSpace(Title)
           && string.IsNullOrWhiteSpace(AliasesText)
           && string.IsNullOrWhiteSpace(ToolId)
           && NormalizeArgumentsJson(ArgumentsJson).Length == 0;

    /// <summary>Значение поля ArgumentsJson → канон для конфига: маркер/пусто/"{}" → "".</summary>
    public static string NormalizeArgumentsJson(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0 || s == "{}" ||
            string.Equals(s, "Не требуются", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s, "Not required", StringComparison.OrdinalIgnoreCase))
            return "";
        return s;
    }
    public static BuddyVoiceCommandRow FromConfig(BuddyVoiceCommand c) => new()
    {
        Id = c.Id ?? "",
        Title = c.Title ?? "",
        Enabled = c.Enabled,
        AliasesText = string.Join(", ", c.Aliases ?? new List<string>()),
        ToolId = c.ToolId ?? "",
        ArgumentsJson = c.ArgumentsJson ?? "",
    };

    public BuddyVoiceCommand ToConfig() => new()
    {
        Id = (Id ?? "").Trim(),
        Title = (Title ?? "").Trim(),
        Enabled = Enabled,
        Aliases = (AliasesText ?? "")
            .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(a => a.Trim())
            .Where(a => a.Length > 0)
            .ToList(),
        ToolId = (ToolId ?? "").Trim(),
        ArgumentsJson = NormalizeArgumentsJson(ArgumentsJson),
    };
}

/// <summary>Одна ошибка валидации голосовой команды (Field: Id|Title|Aliases|ToolId|Args).</summary>
public sealed record BuddyVoiceCommandIssue(int RowIndex, string Field, string Message);

/// <summary>
/// Единая нормализация допустимых целей ToolId голосовых команд (BB-081).
/// Runtime-диспатч (<see cref="VoiceToolRegistry.TryResolve"/>): прямые
/// voice-native регистрации по имени + каталог по имени ИЛИ StableId.
/// Настройки принимают ровно то же множество — иначе сохранённые ToolId
/// по имени функции (старые конфиги) или прямых инструментов отклонялись.
/// </summary>
public static class BuddyVoiceCommandTargets
{
    /// <summary>Прямые voice-native регистрации из App.Voice
    /// (DelegateToMainLlmTool/PeekMeetingStateTool). До поднятия Voice-контура
    /// (или при отсутствии gate) их нет в каталоге — принимаются по имени.
    /// После создания VoiceToolRegistry их Register вносит IBuddyTool-фасад в
    /// каталог (BB-081): тогда по имени И StableId резолвит catalog.TryGet,
    /// а DirectTools добивает множество до гарантированного — настройки не
    /// зависят от того, запускалась ли голосовая сессия.</summary>
    private static readonly BuddyToolDescriptor[] DirectTools =
    {
        DelegateToMainLlmTool.CreateDescriptor(),
        PeekMeetingStateTool.CreateDescriptor(),
    };

    /// <summary>Все цели, которые VoiceToolRegistry способен разрешить:
    /// StableId + Name каталога и Name/StableId прямых голосовых инструментов.</summary>
    public static IReadOnlySet<string> AcceptedToolIds(IBuddyToolCatalog? catalog)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (catalog != null)
            foreach (var t in catalog.All)
            {
                set.Add(t.Descriptor.StableId);
                set.Add(t.Descriptor.Name);
            }
        foreach (var d in DirectTools)
        {
            set.Add(d.Name);
            set.Add(d.StableId);
        }
        return set;
    }

    /// <summary>Пункты комбобокса ToolId: StableId каталога + имена прямых
    /// голосовых инструментов. Прямые IBuddyTool после старта Voice-контура
    /// входят в каталог (BB-081: их вызов идёт общим gate) — тогда их StableId
    /// уже выведен выше, а дубль по имени функции гасится общим seen (Name
    /// тоже заносится: диспатчабельность name↔StableId у каталога парная).
    /// Сохранённые по имени записи остаются валидными через AcceptedToolIds.</summary>
    public static IReadOnlyList<string> ComboItems(IBuddyToolCatalog? catalog)
    {
        var items = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (catalog != null)
            foreach (var t in catalog.All)
            {
                seen.Add(t.Descriptor.Name);
                if (seen.Add(t.Descriptor.StableId))
                    items.Add(t.Descriptor.StableId);
            }
        foreach (var d in DirectTools)
            if (seen.Add(d.Name))
                items.Add(d.Name);
        return items;
    }

    /// <summary>Дескриптор для валидации аргументов: каталог по имени/StableId,
    /// затем прямые voice-native по имени/StableId.</summary>
    public static BuddyToolDescriptor? Resolve(IBuddyToolCatalog? catalog, string nameOrId)
    {
        if (catalog != null && catalog.TryGet(nameOrId, out var tool) && tool != null)
            return tool.Descriptor;
        foreach (var d in DirectTools)
            if (string.Equals(d.Name, nameOrId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(d.StableId, nameOrId, StringComparison.OrdinalIgnoreCase))
                return d;
        return null;
    }
}

/// <summary>
/// Валидация таблицы голосовых команд ДО записи в конфиг (блокирует «Сохранить»):
/// id — slug; title и ≥1 алиас — обязательны; ToolId — диспатчабельная цель
/// (StableId или function name каталога / прямого voice-native инструмента);
/// ArgumentsJson — валидный JSON-объект; алиасы и id не дублируются между
/// командами (иначе первый совпавший молча забирал бы фразу — см. матчер
/// VoiceSessionController, first-wins). Нормализация алиаса зеркалит
/// VoiceSessionController.NormalizeCommandPhrase (internal, недоступен отсюда).
/// </summary>
public static class BuddyVoiceCommandValidator
{
    private static readonly char[] IdAllowedExtra = { '-', '_', '.' };

    /// <param name="resolveTool">Опционально: ToolId (имя/StableId) → дескриптор
    /// инструмента для проверки ArgumentsJson по схеме (required/unknown/type).</param>
    public static IReadOnlyList<BuddyVoiceCommandIssue> Validate(
        IReadOnlyList<BuddyVoiceCommandRow> rows,
        IReadOnlySet<string>? knownToolIds,
        Func<string, BuddyToolDescriptor?>? resolveTool = null)
    {
        var issues = new List<BuddyVoiceCommandIssue>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aliasOwner = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var n = i + 1;
            var id = (row.Id ?? "").Trim();
            if (id.Length == 0)
                issues.Add(new(i, "Id", $"#{n}: command id is required"));
            else if (!IsSlug(id))
                issues.Add(new(i, "Id", $"#{n}: id '{id}' must be latin slug (a-z, 0-9, -, _, .)"));
            else if (!seenIds.Add(id))
                issues.Add(new(i, "Id", $"#{n}: duplicate id '{id}'"));

            if (string.IsNullOrWhiteSpace(row.Title))
                issues.Add(new(i, "Title", $"#{n}: title is required"));

            var rowAliases = new HashSet<string>(StringComparer.Ordinal);
            foreach (var a in (row.AliasesText ?? "")
                .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0))
            {
                var norm = NormalizePhrase(a);
                if (norm.Length == 0) continue;
                if (!rowAliases.Add(norm))
                    issues.Add(new(i, "Aliases", $"#{n}: duplicate alias '{norm}' in this row"));
                else if (aliasOwner.TryGetValue(norm, out var owner) && owner != i)
                    issues.Add(new(i, "Aliases",
                        $"#{n}: alias '{norm}' duplicates row #{owner + 1} — only the first command fires"));
                else
                    aliasOwner[norm] = i;
            }
            if (rowAliases.Count == 0)
                issues.Add(new(i, "Aliases", $"#{n}: at least one alias phrase is required"));

            var toolId = (row.ToolId ?? "").Trim();
            if (toolId.Length == 0)
                issues.Add(new(i, "ToolId", $"#{n}: ToolId is required"));
            else if (knownToolIds != null && knownToolIds.Count > 0 &&
                     !knownToolIds.Contains(toolId))
                issues.Add(new(i, "ToolId",
                    $"#{n}: '{toolId}' is not a dispatchable tool (name or StableId)"));

            var tool = toolId.Length > 0 ? resolveTool?.Invoke(toolId) : null;
            var args = BuddyVoiceCommandRow.NormalizeArgumentsJson(row.ArgumentsJson);
            if (args.Length > 0)
            {
                try
                {
                    using var doc = JsonDocument.Parse(args);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        issues.Add(new(i, "Args", $"#{n}: arguments must be a JSON object"));
                    }
                    else if (tool != null)
                    {
                        // JSON валиден — сверяем со схемой инструмента из каталога:
                        // required, известные свойства, базовые типы (BB-081).
                        foreach (var issue in ValidateArgsAgainstSchema(n, tool.ParametersJsonSchema, doc.RootElement))
                            issues.Add(issue with { RowIndex = i });
                    }
                }
                catch (JsonException ex)
                {
                    issues.Add(new(i, "Args", $"#{n}: invalid JSON — {ex.Message}"));
                }
            }
            else if (tool != null &&
                     tool.ParametersJsonSchema?["required"] is JsonArray { Count: > 0 })
            {
                // Инструмент требует аргументы — «не требуются»/пусто не пройдёт вызов.
                var req = string.Join(", ",
                    ((JsonArray)tool.ParametersJsonSchema["required"]!)
                        .Select(r => r?.GetValue<string>()).Where(s => !string.IsNullOrEmpty(s)));
                issues.Add(new(i, "Args",
                    $"#{n}: '{tool.StableId}' requires arguments ({req}) — provide a JSON object"));
            }
        }
        return issues;
    }

    /// <summary>Проверка JSON-аргументов по схеме дескриптора: required-свойства,
    /// неизвестные ключи (additionalProperties:false) и грубое несовпадение типа.
    /// n — 1-based номер строки для текста ошибки.</summary>
    private static IEnumerable<BuddyVoiceCommandIssue> ValidateArgsAgainstSchema(
        int n, JsonObject? schema, JsonElement args)
    {
        if (schema == null || args.ValueKind != JsonValueKind.Object) yield break;
        var props = schema["properties"] as JsonObject;
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema["required"] is JsonArray reqArr)
            foreach (var r in reqArr)
                if (r?.GetValue<string>() is { } s) required.Add(s);

        var closed = schema["additionalProperties"]?.GetValue<bool>() == false;
        var propNames = props != null
            ? new HashSet<string>(props.Select(kv => kv.Key), StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        foreach (var req in required)
            if (!args.TryGetProperty(req, out _))
                yield return new BuddyVoiceCommandIssue(-1, "Args",
                    $"#{n}: missing required argument '{req}'");

        foreach (var p in args.EnumerateObject())
        {
            if (!propNames.Contains(p.Name))
            {
                if (closed || propNames.Count > 0)
                    yield return new BuddyVoiceCommandIssue(-1, "Args",
                        $"#{n}: unknown argument '{p.Name}' (schema has {propNames.Count} props)");
                continue;
            }
            var declared = (props?[p.Name] as JsonObject)?["type"]?.GetValue<string>();
            if (declared != null && !JsonTypeMatches(declared, p.Value))
                yield return new BuddyVoiceCommandIssue(-1, "Args",
                    $"#{n}: argument '{p.Name}' must be {declared}");
        }
    }

    /// <summary>Грубая сверка JSON-токена с declared type: integer принимает
    /// только целые числа; number — любые; прочее строго по ValueKind.</summary>
    private static bool JsonTypeMatches(string declared, JsonElement v) => declared switch
    {
        "string" => v.ValueKind == JsonValueKind.String,
        "integer" => v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out _),
        "number" => v.ValueKind == JsonValueKind.Number,
        "boolean" => v.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "array" => v.ValueKind == JsonValueKind.Array,
        "object" => v.ValueKind == JsonValueKind.Object,
        _ => true,
    };

    private static bool IsSlug(string id)
        => id.All(c => char.IsLetterOrDigit(c) && c < 128 || IdAllowedExtra.Contains(c));

    /// <summary>Та же нормализация, что у runtime-матчера алиасов.</summary>
    private static string NormalizePhrase(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new System.Text.StringBuilder(s.Length);
        var pendingSpace = false;
        foreach (var c in s)
        {
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c))
            {
                pendingSpace = true;
            }
            else
            {
                if (pendingSpace && sb.Length > 0) sb.Append(' ');
                pendingSpace = false;
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }
}

/// <summary>
/// Строка раскрываемой таблицы «Эффективные политики»: инструмент каталога +
/// решение/источник для Voice и MainLlm. Строится по живому провайдеру.
/// </summary>
public sealed class BuddyEffectivePolicyRow
{
    public string StableId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Group { get; init; } = "";
    /// <summary>Тултип строки: name/description/схема/ограничения из дескриптора.</summary>
    public string DetailText { get; init; } = "";
    public string VoiceText { get; init; } = "";
    public string MainText { get; init; } = "";

    /// <summary>Многострочный тултип «карточки инструмента» из живого дескриптора
    /// (BB-081): имя-в-API, описание, риск/подтверждение, args-схема, ограничения.</summary>
    public static string Tooltip(BuddyToolDescriptor d)
    {
        var sb = new StringBuilder()
            .Append(d.Name).Append(" — ").Append(OneLine(d.Description, 240))
            .Append('\n').Append(UiText.Tr("группа", "group")).Append(": ").Append(d.Group)
            .Append(UiText.Tr(" · риск", " · risk")).Append(": ").Append(d.Risk);
        if (d.RequiresConfirmation)
            // Маркер риска, не отдельный gate: карточка «обязательного»
            // действия возникает только при decision=Ask; AllowAll — без UI.
            sb.Append(UiText.Tr(" · при AskEach — карточка подтверждения",
                                " · under AskEach — confirmation card"));
        var schema = d.ParametersJsonSchema?.ToJsonString();
        if (!string.IsNullOrEmpty(schema) && schema != "{}")
            sb.Append('\n').Append(UiText.Tr("args-схема", "args schema"))
              .Append(": ").Append(schema);
        if (!string.IsNullOrWhiteSpace(d.Limitations))
            sb.Append('\n').Append(UiText.Tr("ограничения", "limits"))
              .Append(": ").Append(OneLine(d.Limitations, 220));
        return sb.ToString();
    }

    private static string OneLine(string? s, int max)
    {
        var t = (s ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return t.Length > max ? t[..max] + "…" : t;
    }

    /// <summary>"{decision} — {source}: {detail}" для одного актора; при
    /// decision=Ask и RequiresConfirmation дескриптора — явный маркер
    /// обязательного подтверждения (BB-081: маркер риска, не отдельный gate).</summary>
    public static string Format(IBuddyToolPolicyProvider policy,
        BuddyToolActor actor, BuddyToolDescriptor d)
    {
        var exp = (policy as IBuddyToolPolicyExplainer)?.Explain(new BuddyToolOrigin(actor), d)
            ?? new BuddyPolicyExplanation(policy.Resolve(new BuddyToolOrigin(actor), d),
                BuddyPolicyMode.Deny, BuddyPolicySource.SafeDefault);
        var text = $"{exp.Decision} — {UiText.Tr("источник", "source")}: {BuddyCapabilityPromptBuilder.SourceText(exp)}";
        if (exp.Decision == BuddyPolicyDecision.Ask && d.RequiresConfirmation)
            text += UiText.Tr(" · подтверждение обязательно", " · confirmation required");
        return text;
    }
}
