using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;

namespace BrainstormBuddy.Tools;

/// <summary>
/// Санитизация аргументов для approval-карточки: значения ключей вида
/// key/token/secret/password/credential → "***", строки >200 chars обрезаны.
/// Никогда не вызывает исключений — при мусоре возвращает компактное
/// представление без содержимого.
/// </summary>
public static class BuddyArgsSanitizer
{
    /// <summary>Макс. длина одного строкового значения в сводке.</summary>
    public const int MaxValueChars = 200;

    /// <summary>Макс. число элементов массива, попадающих в сводку.</summary>
    public const int MaxArrayItems = 50;

    /// <summary>Макс. длина всей сводки.</summary>
    public const int MaxSummaryChars = 2_000;

    private static readonly string[] SecretWords =
    {
        "key", "token", "secret", "password", "passwd", "pwd",
        "credential", "authorization", "bearer", "cookie", "session",
    };

    // Дефолтный экранер STJ кодирует «…» как \u2026 — сводка карточки должна
    // показывать буквальный маркер обрезания, а не escape-последовательность.
    private static readonly JsonSerializerOptions RelaxedJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Сводка для карточки из JsonElement аргументов.</summary>
    public static string Summarize(JsonElement arguments)
    {
        try
        {
            var node = SanitizeValue(arguments, depth: 0);
            var json = node?.ToJsonString(RelaxedJson) ?? "{}";
            return json.Length > MaxSummaryChars ? json[..MaxSummaryChars] + "…" : json;
        }
        catch (Exception)
        {
            return "(arguments unavailable)";
        }
    }

    /// <summary>Сводка из сырой JSON-строки (MCP gate передаёт argsJson).</summary>
    public static string Summarize(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson))
            return "{}";
        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            return Summarize(doc.RootElement);
        }
        catch (JsonException)
        {
            return "(invalid arguments)";
        }
    }

    private static JsonNode? SanitizeValue(JsonElement el, int depth)
    {
        if (depth > 8) return JsonValue.Create("(deep)");
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var obj = new JsonObject();
                foreach (var p in el.EnumerateObject())
                    obj[p.Name] = IsSecretKey(p.Name)
                        ? "***"
                        : SanitizeValue(p.Value, depth + 1);
                return obj;
            }
            case JsonValueKind.Array:
            {
                var arr = new JsonArray();
                var i = 0;
                foreach (var item in el.EnumerateArray())
                {
                    if (i++ >= MaxArrayItems)
                    {
                        arr.Add("…");
                        break;
                    }
                    arr.Add(SanitizeValue(item, depth + 1));
                }
                return arr;
            }
            case JsonValueKind.String:
            {
                var s = el.GetString() ?? "";
                return JsonValue.Create(s.Length > MaxValueChars
                    ? s[..MaxValueChars] + "…" : s);
            }
            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
                return null;
            default:
                return JsonValue.Create(el.GetRawText());
        }
    }

    /// <summary>Ключ выглядит как секретный параметр (любой регистр, с разделителями).</summary>
    public static bool IsSecretKey(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            else sb.Append(' ');
        var normalized = sb.ToString();
        foreach (var word in SecretWords)
            if (normalized.Contains(word, StringComparison.Ordinal))
                return true;
        return false;
    }
}
