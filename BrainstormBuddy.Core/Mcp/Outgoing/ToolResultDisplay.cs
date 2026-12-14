using System.Text.Json;

namespace BrainstormBuddy.Core.Mcp.Outgoing;

/// <summary>Presentation only. The model receives the original, taint-wrapped tool result.</summary>
internal static class ToolResultDisplay
{
    internal static string Describe(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return "Готово";
        var lines = new List<string>(3);
        try
        {
            using var doc = JsonDocument.Parse(content);
            Visit(doc.RootElement, lines, 0);
            return lines.Count == 0 ? "Готово" : string.Join(" · ", lines);
        }
        catch (JsonException)
        {
            var text = content.TrimStart();
            // A truncated JSON envelope isn't useful as end-user text.
            return text.StartsWith('{') || text.StartsWith('[') ? "Выполнено" : Compact(text);
        }
    }

    private static void Visit(JsonElement item, List<string> lines, int depth)
    {
        if (depth > 5 || lines.Count >= 3) return;
        if (item.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in item.EnumerateArray()) { Visit(child, lines, depth + 1); if (lines.Count >= 3) break; }
        }
        else if (item.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in Fields)
                if (lines.Count < 3 && item.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                {
                    var value = Compact(v.ToString());
                    if (value.Length != 0 && !lines.Contains(value)) lines.Add(value);
                }
            foreach (var p in item.EnumerateObject())
                if (p.Name is not ("inputs" or "links" or "arguments") && p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    Visit(p.Value, lines, depth + 1);
        }
    }
    private static readonly string[] Fields = ["title", "path", "url", "id", "status", "count", "snippet", "content", "text", "result", "message"];
    private static string Compact(string text)
    {
        if (text.StartsWith("<untrusted_data ", StringComparison.Ordinal) && text.IndexOf('>') is var start && start >= 0)
            text = text[(start + 1)..].Replace("</untrusted_data>", "", StringComparison.Ordinal);
        text = text.Trim().Replace('\r', ' ').Replace('\n', ' ');
        return text.Length <= 140 ? text : text[..139] + "…";
    }
}
