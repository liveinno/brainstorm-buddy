using System.Text.Json.Nodes;

namespace BrainstormBuddy.Voice.Transport;

/// <summary>
/// Потолок размера вывода инструмента, уходящего в realtime-сессию
/// (function_call_output / toolResponse). Шлюзы realtime (AIMLAPI/xAI)
/// отклоняют слишком крупный payload ошибкой «invalid_value: item.output»
/// и это рвало всю сессию (кейс 2026-11-26: browser_snapshot ~30KB после
/// нескольких навигаций). Порог 12_000 символов сериализованного JSON —
/// консервативный: ниже известных стенок шлюзов, при этом снапшот страницы
/// (text 12k + links) после урезки остаётся полезным модели.
/// </summary>
internal static class VoiceToolResultClamp
{
    public const int MaxToolOutputChars = 12_000;

    /// <summary>
    /// Возвращает output, гарантированно влезающий в лимит; при превышении —
    /// глубокую копию с урезанным самым длинным строковым полем (repeat до
    /// влезания) и флагом "output_truncated". Деградация «many small strings» —
    /// урезка самого крупного массива; аварийный fallback — превью + флаг.
    /// </summary>
    public static JsonObject Clamp(JsonObject output)
    {
        var json = output.ToJsonString();
        if (json.Length <= MaxToolOutputChars)
            return output;

        var clone = (JsonObject)output.DeepClone();
        for (var attempt = 0; attempt < 16; attempt++)
        {
            json = clone.ToJsonString();
            if (json.Length <= MaxToolOutputChars)
            {
                MarkTruncated(clone);
                return clone;
            }
            var excess = json.Length - MaxToolOutputChars;
            if (TryShrinkLongestString(clone, excess))
                continue;
            if (TryShrinkLongestArray(clone, excess))
                continue;
            break;
        }

        // Аварийный fallback: сохраняем полезную голову как текст.
        var preview = json.Length > 2_000 ? json[..2_000] : json;
        return new JsonObject
        {
            ["ok"] = false,
            ["output_truncated"] = true,
            ["error"] = $"tool output exceeded realtime limit ({json.Length} chars); truncated",
            ["preview"] = preview,
        };
    }

    private static void MarkTruncated(JsonObject clone)
    {
        clone["output_truncated"] = true;
        clone["truncation_note"] ??= "result exceeded realtime tool-output limit; truncated";
    }

    /// <summary>
    /// Находит самое длинное строковое значение (до глубины 4) и обрезает его
    /// так, чтобы суммарный размер уменьшился на excess (+ запас под флаги и
    /// многобайтность). Возвращает false, когда урезать уже нечего.
    /// </summary>
    private static bool TryShrinkLongestString(JsonObject root, int excess)
    {
        JsonObject? owner = null;
        string? key = null;
        var longest = 0;
        FindLongest(root, 0, ref owner, ref key, ref longest);
        if (owner == null || key == null || longest < 64) return false;

        var original = (string)owner[key]!;
        // Строка в JSON занимает минимум длину + 2 кавычки; срезаем excess с
        // запасом под маркер-флаг и экранирование, но оставляем хотя бы 512.
        var cut = excess + 512;
        var keep = Math.Max(512, original.Length - cut);
        owner[key] = original[..keep] + "…[truncated]";
        return true;
    }

    private static void FindLongest(
        JsonNode node, int depth, ref JsonObject? owner, ref string? key, ref int longest)
    {
        if (depth > 4) return;
        if (node is JsonObject obj)
        {
            foreach (var (k, v) in obj)
            {
                if (v is JsonValue jv && jv.TryGetValue<string>(out var s) && s.Length > longest)
                {
                    longest = s.Length;
                    owner = obj;
                    key = k;
                }
                else if (v is JsonObject child)
                {
                    FindLongest(child, depth + 1, ref owner, ref key, ref longest);
                }
                else if (v is JsonArray arr)
                {
                    FindLongest(arr, depth + 1, ref owner, ref key, ref longest);
                }
            }
        }
        else if (node is JsonArray arr2)
        {
            foreach (var v in arr2)
            {
                if (v is JsonObject o) FindLongest(o, depth + 1, ref owner, ref key, ref longest);
                else if (v is JsonArray a) FindLongest(a, depth + 1, ref owner, ref key, ref longest);
            }
        }
    }

    /// <summary>Урезает самый большой массив пополам (много мелких строк без
    /// одного «кита» — напр. список links/errors).</summary>
    private static bool TryShrinkLongestArray(JsonObject root, int excess)
    {
        JsonArray? biggest = null;
        FindBiggestArray(root, 0, ref biggest);
        if (biggest == null || biggest.Count < 4) return false;
        var drop = Math.Min(biggest.Count - 1, Math.Max(1, biggest.Count / 2));
        for (var i = 0; i < drop; i++)
            biggest.RemoveAt(biggest.Count - 1);
        return true;
    }

    private static void FindBiggestArray(JsonNode node, int depth, ref JsonArray? biggest)
    {
        if (depth > 3) return;
        if (node is JsonObject obj)
        {
            foreach (var (_, v) in obj)
            {
                if (v is JsonArray arr)
                {
                    if (biggest == null || arr.Count > biggest.Count) biggest = arr;
                    FindBiggestArray(arr, depth + 1, ref biggest);
                }
                else if (v is JsonObject child)
                {
                    FindBiggestArray(child, depth + 1, ref biggest);
                }
            }
        }
        else if (node is JsonArray arr2)
        {
            foreach (var v in arr2)
            {
                if (v is JsonObject o) FindBiggestArray(o, depth + 1, ref biggest);
                else if (v is JsonArray a) FindBiggestArray(a, depth + 1, ref biggest);
            }
        }
    }
}
