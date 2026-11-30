using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BrainstormBuddy.Ai;

/// <summary>
/// Спасает ответы, где модель словами в TEXT-канале описала вызов инструмента
/// вместо structured tool_calls (deepseek-v4.x через OpenCode Go шлёт
/// «&lt;buddy_memory_search&gt;&lt;query&gt;…&lt;/query&gt;&lt;/buddy_memory_search&gt;»
/// прямо в content — BB-083). Три формы:
///   1) &lt;tool_call&gt;{"name":"…","arguments":{…}}&lt;/tool_call&gt; (также
///      без кавычек/в snake_case: name:, args:);
///   2) &lt;function=имя&gt;…&lt;/function&gt; (тело — JSON или свободный текст);
///   3) &lt;имя_инструмента&gt;…&lt;/имя&gt; — только если имя есть в списке
///      реальных инструментов запроса ИЛИ начинается с «buddy_» (фиксация
///      собственных builtin-адаптеров). Вложенные теги вида &lt;query&gt;…
///      извлекаются в JSON {"query": "…"}.
/// Всё, что распознано как вызов, вырезается из текста: в остатке остаются
/// только «человеческие» абзацы. Чужеродные XML-блоки (например case (3) с
/// неизвестным именем) НЕ вырезаем — это может быть легитимный текст.
/// </summary>
public static class PseudoToolCallParser
{
    public sealed class ParseResult
    {
        public List<ToolCallRequest> Calls { get; } = new();
        /// <summary>Текст ответа без вырезанных tool-блоков (trim, нормализация
        /// пустых строк), null — текста не было или весь ответ был разметкой.</summary>
        public string? Remainder { get; set; }
        /// <summary>В тексте были tool-подобные теги (даже если ничего не
        /// распознано) — сигнал «не-финальная» разметки для вызывающего.</summary>
        public bool HadMarkup { get; set; }
    }

    // &lt;tool_call&gt;…&lt;/tool_call&gt; — тело до парного закрытия (до 4000 симв.).
    private static readonly Regex s_toolCallBlock = new(
        @"<tool_call\b[^>]*>(.*?)</tool_call\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // &lt;function=имя&gt;…&lt;/function&gt; — допускаем имя в кавычках.
    private static readonly Regex s_functionBlock = new(
        @"<function\s*=\s*[""']?([A-Za-z_][\w.\-]*)[""']?\s*[^>]*>(.*?)</function\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // &lt;имя&gt;…&lt;/имя&gt; — кандидат на «тег = имя инструмента». Имя фильтруется
    // списком известных инструментов и префиксом buddy_*: «голый» HTML/легитимный
    // текст трогать нельзя.
    private static readonly Regex s_namedBlock = new(
        @"<([A-Za-z_][\w.\-]{2,})\s*>(.*?)</\1\s*>",
        RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Любой тег, похожий на tool-разметку (для HadMarkup-диагностики).
    private static readonly Regex s_toolishTag = new(
        @"</?(?:tool_call|function|buddy_[\w.\-]+)\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Вложенный «аргументный» тег: &lt;query&gt;x&lt;/query&gt;, &lt;k&gt;5&lt;/k&gt; и т.п.
    private static readonly Regex s_innerArg = new(
        @"<([A-Za-z_][\w.\-]{0,})\s*>([^<>]*)</\1\s*>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_multiBlank = new(@"\r?\n[ \t]*(\r?\n[ \t]*)+", RegexOptions.Compiled);

    /// <summary>
    /// Разбирает текст ответа на tool-вызовы и остаток. <paramref name="knownToolNames"/> —
    /// допустимые имена (case-insensitive); null → принимаются только buddy_*/явные
    /// формы. Никогда не бросает — пустой результат при отсутствии разметки.
    /// </summary>
    public static ParseResult TryParse(string? text, IReadOnlyCollection<string>? knownToolNames)
    {
        var res = new ParseResult();
        if (string.IsNullOrEmpty(text)) { res.Remainder = string.IsNullOrWhiteSpace(text) ? null : text; return res; }
        res.HadMarkup = s_toolishTag.IsMatch(text);
        var body = text;
        var seq = 0;

        // 1) <tool_call>{json|name=…|name:…}</tool_call>
        foreach (Match m in s_toolCallBlock.Matches(body).Cast<Match>())
        {
            if (TryBuildFromToolCallBody(m.Groups[1].Value, knownToolNames, seq, out var call))
            { res.Calls.Add(call); seq++; }
        }
        body = s_toolCallBlock.Replace(body, " ");

        // 2) <function=name>args</function>
        foreach (Match m in s_functionBlock.Matches(body).Cast<Match>())
        {
            var name = m.Groups[1].Value;
            if (!IsKnown(name, knownToolNames)) continue;
            res.Calls.Add(new ToolCallRequest($"pseudo_{seq}", name, ToArgsJson(m.Groups[2].Value, name)));
            seq++;
        }
        body = s_functionBlock.Replace(body, " ");

        // 3) <name>inner</name> — имя = инструмент (или buddy_*).
        var known = knownToolNames == null ? null : new HashSet<string>(knownToolNames, StringComparer.OrdinalIgnoreCase);
        var toCut = new List<(int Index, int Length)>();
        foreach (Match m in s_namedBlock.Matches(body).Cast<Match>())
        {
            var name = m.Groups[1].Value;
            if (!IsKnown(name, known)) continue;
            var inner = m.Groups[2].Value;
            // Защита от самопересечения диапазонов (regex даёт непересекающиеся).
            res.Calls.Add(new ToolCallRequest($"pseudo_{seq}", name, InnerToArgsJson(inner, name)));
            seq++;
            toCut.Add((m.Index, m.Length));
        }
        // Вырезаем блоки с конца, чтобы не сдвигать индексы.
        for (var i = toCut.Count - 1; i >= 0; i--)
            body = body.Remove(toCut[i].Index, toCut[i].Length);
        // Страховочный срез осиротевших закрывающих tool-тегов (</buddy_x> без
        // открывающего — остаток после кривой разметки, видеть юзеру не нужно).
        if (res.Calls.Count > 0)
            body = Regex.Replace(body, @"</(?:tool_call|function|buddy_[\w.\-]+)\s*>", " ",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        res.Remainder = NormalizeRemainder(body);
        if (res.HadMarkup && res.Calls.Count == 0) res.Remainder = StripStrayToolTags(res.Remainder);
        return res;
    }

    /// <summary>Вырезать tool-подобную разметку из текста (для поверхностей,
    /// где инструментов нет в принципе: финальный direct-ответ). Возвращает
    /// текст без блоков/строк-тегов; null — стало пусто.</summary>
    public static string? StripPseudoToolMarkup(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var s = s_toolCallBlock.Replace(text, " ");
        s = s_functionBlock.Replace(s, " ");
        s = Regex.Replace(s, @"<(?:buddy_[\w.\-]+)\s*>.*?</(?:buddy_[\w.\-]+)\s*>", " ",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
        s = Regex.Replace(s, @"</?(?:tool_call|function|buddy_[\w.\-]+)\b[^>]*>", " ",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return NormalizeRemainder(s);
    }

    private static bool IsKnown(string name, IReadOnlyCollection<string>? known)
    {
        if (name.StartsWith("buddy_", StringComparison.OrdinalIgnoreCase)) return true;
        return known != null && known.Contains(name);
    }

    private static bool TryBuildFromToolCallBody(string body, IReadOnlyCollection<string>? known,
        int seq, out ToolCallRequest call)
    {
        call = null!;
        var t = body.Trim();
        if (t.Length == 0) return false;
        // {"name":"x","arguments":{…}} — стандартный JSON.
        if (t.StartsWith("{") && t.EndsWith("}"))
        {
            try
            {
                using var doc = JsonDocument.Parse(t);
                var r = doc.RootElement;
                var name = r.TryGetProperty("name", out var n) ? n.GetString()
                    : r.TryGetProperty("tool", out var n2) ? n2.GetString()
                    : r.TryGetProperty("function", out var n3) ? n3.GetString() : null;
                if (string.IsNullOrEmpty(name) || !IsKnown(name!, known)) return false;
                var args = r.TryGetProperty("arguments", out var a) ? a.GetRawText()
                    : r.TryGetProperty("args", out var a2) ? a2.GetRawText()
                    : r.TryGetProperty("parameters", out var a3) ? a3.GetRawText() : "{}";
                call = new ToolCallRequest($"pseudo_{seq}", name!, args);
                return true;
            }
            catch (JsonException) { /* ниже — теги/имя=значение */ }
        }
        // name: x / name="x" + args {…} — потоковый вариант.
        var nm = Regex.Match(t, @"name\s*[:=]\s*[""']?([A-Za-z_][\w.\-]*)", RegexOptions.IgnoreCase);
        if (nm.Success && IsKnown(nm.Groups[1].Value, known))
        {
            var argPart = t[(nm.Index + nm.Length)..];
            var am = Regex.Match(argPart, @"(?:arguments|args|parameters)\s*[:=]\s*(\{.*)", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            var args = am.Success && IsJson(am.Groups[1].Value.Trim()) ? am.Groups[1].Value.Trim()
                : InnerToArgsJson(argPart, nm.Groups[1].Value);
            call = new ToolCallRequest($"pseudo_{seq}", nm.Groups[1].Value, args);
            return true;
        }
        return false;
    }

    /// <summary>Тело &lt;name&gt;…&lt;/name&gt; → JSON аргументов. Чистый JSON — как есть;
    /// &lt;query&gt;x&lt;/query&gt;… — в объект по именам тегов; свободный текст — в
    /// ключ «query» (поисковые инструменты) или «text».</summary>
    private static string InnerToArgsJson(string inner, string toolName)
    {
        var t = inner.Trim();
        if (t.Length == 0) return "{}";
        if (IsJson(t)) return t;
        var args = new Dictionary<string, object?>(StringComparer.Ordinal);
        var rest = s_innerArg.Replace(t, m =>
        {
            var key = m.Groups[1].Value.Trim().ToLowerInvariant();
            var val = m.Groups[2].Value.Trim();
            if (key.Length > 0 && val.Length > 0)
            {
                if (int.TryParse(val, out var iv)) args[key] = iv;
                else args[key] = val;
            }
            return " ";
        }).Trim();
        if (args.Count == 0 || rest.Length > 0)
        {
            // Остаточный свободный текст — тоже аргумент (если теги были, плюсуем).
            var key = args.ContainsKey("query") ? "text" : "query";
            if (rest.Length > 0) args[key] = rest;
        }
        if (args.Count == 0) return "{}";
        return JsonSerializer.Serialize(args);
    }

    private static string ToArgsJson(string raw, string toolName) => InnerToArgsJson(raw, toolName);

    private static bool IsJson(string s)
    {
        try { using var _ = JsonDocument.Parse(s); return true; }
        catch (JsonException) { return false; }
    }

    private static string? NormalizeRemainder(string s)
    {
        var r = s.Trim();
        if (r.Length == 0) return null;
        r = s_multiBlank.Replace(r, "\n\n");
        return r.Trim();
    }

    private static string? StripStrayToolTags(string? s)
    {
        if (s == null) return null;
        var r = Regex.Replace(s, @"</?(?:tool_call|function|buddy_[\w.\-]+)\b[^>]*>", " ",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return NormalizeRemainder(r);
    }
}
