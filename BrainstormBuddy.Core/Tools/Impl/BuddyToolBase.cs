using System.Text.Json;
using System.Text.Json.Nodes;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// База инструментов BB-079: descriptor + парсинг аргументов + типовые результаты.
/// Диспетчер гейтит до ExecuteAsync; здесь только capability и безопасность executor'а.
/// </summary>
public abstract class BuddyToolBase : IBuddyTool
{
    protected BuddyToolBase(
        string stableId, string name, string description,
        BuddyToolGroup group, BuddyToolRisk risk,
        JsonObject parametersJsonSchema,
        // requiresConfirmation — маркер необратимости (аннотация карточки/тег
        // промпта при AskEach); gate-решения не меняет: AllowAll без карточки.
        bool requiresConfirmation = false,
        bool supportsAsyncFollowUp = false,
        // limitations — короткое описание ограничений для capability-промпта
        // (лимиты/корни); на gate и исполнение не влияет.
        string? limitations = null)
    {
        Descriptor = new BuddyToolDescriptor(
            stableId, name, description, group, risk, parametersJsonSchema,
            supportsAsyncFollowUp, requiresConfirmation, limitations);
    }

    public BuddyToolDescriptor Descriptor { get; }

    public virtual Task<BuddyToolAvailability> CheckAvailabilityAsync(
        BuddyToolContext context, CancellationToken ct)
        => Task.FromResult(BuddyToolAvailability.Ok);

    public abstract Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct);

    // ---- парсинг аргументов ----

    protected static string? GetString(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
           && args.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    protected static bool GetBool(JsonElement args, string name, bool fallback = false)
        => args.ValueKind == JsonValueKind.Object
           && args.TryGetProperty(name, out var v)
           && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : fallback;

    protected static int? GetInt(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
           && args.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.Number
           && v.TryGetInt32(out var i)
            ? i
            : null;

    /// <summary>target: "on" | "off" | "toggle" → желаемое состояние; null = toggle.</summary>
    protected static bool? ResolveTarget(string? target, bool current, out string? error)
    {
        error = null;
        switch ((target ?? "on").Trim().ToLowerInvariant())
        {
            case "on":
            case "enable":
            case "enabled":
            case "true": return true;
            case "off":
            case "disable":
            case "disabled":
            case "false": return false;
            case "toggle": return !current;
            default:
                error = "target must be \"on\", \"off\" or \"toggle\"";
                return null;
        }
    }

    // ---- типовые результаты ----

    /// <summary>Настройка корней файловых инструментов (path-outside-roots /
    /// «корни не сконфигурированы») — id из SettingsCatalog.</summary>
    internal const string FileRootsSettingsTarget = "voice.fileroots";

    protected static BuddyToolResult InvalidArgs(string message)
        => new(BuddyToolResultKind.InvalidArguments, ErrorCode: "invalid-arguments", UserMessage: message);

    /// <summary>Safety-отказ до executor (roots/SSRF). Не policy — отдельный код.
    /// <paramref name="settingsTarget"/> — id настройки, снимающей отказ:
    /// адаптеры добавляют ссылку buddy://settings/&lt;id&gt; в ответ.</summary>
    protected static BuddyToolResult SafetyDenied(string code, string message,
        string? settingsTarget = null)
        => new(BuddyToolResultKind.PolicyDenied, ErrorCode: code, UserMessage: message,
            SettingsTarget: settingsTarget);

    /// <summary>Недоступность без настройки-кода. <paramref name="settingsTarget"/>
    /// — id настройки, снимающей недоступность (напр., корни не заданы).</summary>
    protected static BuddyToolResult UnavailableResult(string reason,
        string? settingsTarget = null)
        => new(BuddyToolResultKind.Unavailable, ErrorCode: "unavailable",
            UserMessage: reason, SettingsTarget: settingsTarget);

    protected static BuddyToolResult Fail(string code, string message)
        => BuddyToolResult.Error(code, message);

    // ---- JSON-схемы ----

    protected static JsonObject Schema(JsonObject properties, params string[] required)
        => new()
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
            ["additionalProperties"] = false,
        };

    protected static JsonObject Prop(string type, string description, params string[]? enumValues)
    {
        var p = new JsonObject { ["type"] = type, ["description"] = description };
        if (enumValues is { Length: > 0 })
            p["enum"] = new JsonArray(enumValues.Select(v => (JsonNode)(JsonValue)v!).ToArray());
        return p;
    }

    /// <summary>Обрезка строки до лимита символов (tail — хвост, head — голова).</summary>
    protected static string Tail(string text, int maxChars)
        => text.Length <= maxChars ? text : text[^maxChars..];
}
