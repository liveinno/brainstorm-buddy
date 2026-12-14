using System.Text.Json;
using System.Text.Json.Nodes;

namespace BrainstormBuddy.Voice.Tools;

/// <summary>One palette and argument contract for explicit phrases and automatic captions.</summary>
internal static class VoiceParticleAppearance
{
    public const string StyleKey = "style";
    private const string ColorKey = "color", Color2Key = "color2", EffectKey = "effect";
    private const string Default = "default", Solid = "solid", None = "none", NewYear = "new_year";

    private static readonly Dictionary<string, VoiceParticlePaint> s_paints = new(StringComparer.Ordinal)
    {
        [Solid] = VoiceParticlePaint.Solid,
        ["gradient"] = VoiceParticlePaint.Gradient,
        ["flow"] = VoiceParticlePaint.Flow,
        ["rainbow"] = VoiceParticlePaint.Rainbow,
    };

    private static readonly Dictionary<string, VoiceParticleColor> s_colors = new(StringComparer.Ordinal)
    {
        ["red"]       = new(0xFF625E, 0xAD2025),
        ["coral"]     = new(0xFF856E, 0xA53730),
        ["orange"]    = new(0xFFAA4C, 0x9F4300),
        ["amber"]     = new(0xFFC048, 0x875400),
        ["gold"]      = new(0xFFDF57, 0x7D5D00),
        ["yellow"]    = new(0xFFF878, 0x696400),
        ["lime"]      = new(0xB8F35D, 0x4D7100),
        ["green"]     = new(0x70E877, 0x186A30),
        ["emerald"]   = new(0x40DF9C, 0x006B47),
        ["mint"]      = new(0xA3F5D5, 0x27715E),
        ["teal"]      = new(0x3BD8BE, 0x006B60),
        ["turquoise"] = new(0x54E8E1, 0x00706E),
        ["cyan"]      = new(0x83E7FF, 0x006780),
        ["sky"]       = new(0x8ECFFF, 0x205B95),
        ["blue"]      = new(0x75A9FF, 0x2047A0),
        ["indigo"]    = new(0x9C9BFF, 0x433896),
        ["violet"]    = new(0xC098FF, 0x6A35A5),
        ["lavender"]  = new(0xDDC6FF, 0x6B568D),
        ["purple"]    = new(0xD67CF5, 0x79258D),
        ["magenta"]   = new(0xFF82DD, 0x9A2274),
        ["pink"]      = new(0xFFABD5, 0x9F3D6E),
        ["rose"]      = new(0xFF7BA9, 0xA42A59),
        ["white"]     = new(0xFFFFFF, 0x525960),
        ["silver"]    = new(0xCEDAE7, 0x425464),
        ["copper"]    = new(0xE99E7A, 0x8C4B2B),
    };

    public static void AddProperties(JsonObject properties, bool forCaptions)
    {
        properties[StyleKey] = Choice(forCaptions
            ? "Paint style. Use default alone to reset. Omit colors for rainbow."
            : "Solid color, left-to-right gradient, flowing gradient, or moving rainbow.",
            forCaptions ? s_paints.Keys.Prepend(Default) : s_paints.Keys);
        properties[ColorKey] = Choice(forCaptions
            ? "Solid color or first stop for gradient or flow. Gradient requires both colors."
            : "Solid color or first color for gradient or flow.", s_colors.Keys);
        properties[Color2Key] = Choice("Second color for gradient or flow.", s_colors.Keys);
        properties[EffectKey] = Choice("Optional New Year sparkles and fireworks; none by default.", [None, NewYear]);
    }

    private static JsonObject Choice(string description, IEnumerable<string> names) => new()
    {
        ["type"] = "string",
        ["description"] = description,
        ["enum"] = new JsonArray(names.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
    };

    /// <returns>Null on success; otherwise a validation message.</returns>
    public static string? Parse(JsonElement arguments, bool forCaptions, out VoiceParticleStyle appearance)
    {
        appearance = default;
        if (arguments.ValueKind != JsonValueKind.Object) return "Use a JSON object for the appearance options.";
        if (forCaptions)
        {
            foreach (var property in arguments.EnumerateObject())
                if (property.Name is not (StyleKey or ColorKey or Color2Key or EffectKey))
                    return "Only style, color, color2 and effect are allowed for automatic captions.";
        }
        if (!TryReadOption(arguments, StyleKey, out var style)
            || !TryReadOption(arguments, ColorKey, out var colorName)
            || !TryReadOption(arguments, Color2Key, out var color2Name)
            || !TryReadOption(arguments, EffectKey, out var effect))
            return "style, color, color2 and effect must be strings.";

        if (forCaptions)
        {
            if (style == null) return "Set style to a value from the schema.";
            if (style == Default)
                return colorName == null && color2Name == null && effect == null
                    ? null : "Omit color, color2 and effect when resetting to default.";
        }
        if (!s_paints.TryGetValue(style ?? Solid, out var paint))
            return forCaptions ? "Use style default, solid, gradient, flow or rainbow."
                : "Use style solid, gradient, flow or rainbow.";
        if (effect is not (null or None or NewYear)) return "Use effect none or new_year.";
        VoiceParticleColor? color = null, color2 = null;
        if (colorName != null)
        {
            if (!s_colors.TryGetValue(colorName, out var first)) return "Unknown color; use a name from the schema.";
            color = first;
        }
        if (color2Name != null)
        {
            if (!s_colors.TryGetValue(color2Name, out var second)) return "Unknown color2; use a name from the schema.";
            color2 = second;
        }
        if (paint == VoiceParticlePaint.Gradient && (!color.HasValue || !color2.HasValue))
            return "Set both color and color2 for a gradient.";
        if (paint == VoiceParticlePaint.Solid && color2.HasValue
            || paint == VoiceParticlePaint.Rainbow && (color.HasValue || color2.HasValue))
            return "Use color2 only for gradient or flow; omit both colors for rainbow.";
        appearance = new(paint, color, color2, effect == NewYear);
        return null;
    }

    private static bool TryReadOption(JsonElement arguments, string name, out string? value)
    {
        value = null;
        if (!arguments.TryGetProperty(name, out var option)) return true;
        if (option.ValueKind != JsonValueKind.String) return false;
        value = option.GetString()!.Trim().ToLowerInvariant();
        return true;
    }
}
