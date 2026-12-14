using System.Buffers;
using System.Text;
using System.Text.Json;

namespace BrainstormBuddy.Core.Mcp.Outgoing;

internal static class ToolInvocationKey
{
    internal static string Create(string adapter, string arguments, string? captureDigest = null)
    {
        string normalized;
        try
        {
            using var doc = JsonDocument.Parse(arguments);
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer)) Write(writer, doc.RootElement);
            normalized = Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (JsonException) { normalized = arguments; }
        return captureDigest == null ? string.Concat(adapter, "\n", normalized) : string.Concat(adapter, "\n", normalized, "\n", captureDigest);
    }

    private static void Write(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var field in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(field.Name);
                    Write(writer, field.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) Write(writer, item);
                writer.WriteEndArray();
                break;
            default: value.WriteTo(writer); break;
        }
    }
}
