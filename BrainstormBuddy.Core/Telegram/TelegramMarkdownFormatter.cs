using System.IO.Compression;
using System.Net;
using System.Text;

namespace BrainstormBuddy.Telegram;

/// <summary>
/// Конвертер обычного Markdown (как пишут LLM) в разметку Telegram Bot API:
/// <see cref="ToTelegramHtml"/> (parse_mode=HTML) и <see cref="ToTelegramMarkdownV2"/>.
/// <para>Блоки: # заголовки → жирные, ``` fenced code (+language), таблицы `| a | b |` →
/// выровненная моноширинная таблица с Unicode-рамкой внутри &lt;pre&gt;/```-блока (учёт
/// wide-символов CJK/emoji), `>` цитаты → blockquote (маркер `**>` или &gt;4 строк →
/// expandable), списки `-`/`*`/`1.`, `---` → визуальный разделитель.</para>
/// <para>Инлайн: `**b**`/`__b__` → bold, `*i*`/`_i_` → italic (flanking-правила, snake_case не ломается),
/// `~~s~~` → strike, `||sp||` → spoiler, `` `c` `` → code, `[t](url)`/`![a](url)` → ссылки,
/// `\x` → литерал.</para>
/// <para>Уже готовый Telegram HTML (&lt;b&gt; &lt;i&gt; &lt;u&gt; &lt;s&gt; &lt;code&gt; &lt;pre&gt;
/// &lt;a href&gt; &lt;tg-spoiler&gt; + strong/em/ins/del/strike и &lt;br&gt;) сохраняется как
/// родные сущности, а НЕ экранируется повторно; HTML-сущности (&amp;lt; и пр.) декодируются
/// до парсинга — двойное экранирование `&amp;lt;b&amp;gt;` исключено. Неподдерживаемые
/// Telegram-теги (&lt;table&gt;, &lt;div&gt;, …) по-прежнему экранируются литералом.</para>
/// <para>Для настоящих таблиц &lt;table&gt; есть <see cref="ToWidgetHtml"/>/
/// <see cref="TryBuildWidgetHtml"/> — компактный HTML для метода sendWidget (Bot API 10.4,
/// лимиты: 1–32768 байт UTF-8 и ≤4096 байт после zlib max).</para>
/// <para>Вывод всегда валиден: незакрытые/битые маркеры выводятся литералом, пересекающиеся
/// сущности не порождаются; при ошибке Telegram клиент дополнительно ретраит без parse_mode.</para>
/// </summary>
public static class TelegramMarkdownFormatter
{
    /// <summary>Все спецсимволы MarkdownV2 (экранируются '\' вне code/pre/url).</summary>
    private const string V2Specials = "\\_*[]()~`>#+-=|{}.!";

    // ============================== AST ==============================

    private abstract record Block;
    private sealed record ParaBlock(List<Inline> Inlines) : Block;
    private sealed record HeadingBlock(int Level, List<Inline> Inlines) : Block;
    private sealed record CodeBlock(string? Lang, string Code) : Block;
    private sealed record QuoteBlock(List<Inline> Inlines, bool Expandable) : Block;
    private sealed record ListBlock(List<List<Inline>> Items) : Block;
    private sealed record TableBlock(List<string[]> Rows, int[] Aligns) : Block;
    private sealed record HrBlock : Block;

    private abstract record Inline;
    private sealed record TextInline(string Text) : Inline;
    private sealed record CodeInline(string Code) : Inline;
    private sealed record PreInline(string Code) : Inline;
    private sealed record LinkInline(string Text, string Url) : Inline;
    private sealed record SpanInline(string Kind, List<Inline> Children) : Inline; // b|i|s|u|spoiler

    /// <summary>Максимальная ширина текстовой ячейки таблицы (в моноширинных колонках).</summary>
    private const int MaxTableCellWidth = 40;

    /// <summary>Максимальный размер HTML-кода виджета sendWidget в байтах UTF-8.</summary>
    internal const int MaxWidgetHtmlBytes = 32768;

    /// <summary>Максимальный размер HTML-кода виджета sendWidget после zlib max.</summary>
    internal const int MaxWidgetCompressedBytes = 4096;

    // ============================ публичное API ============================

    /// <summary>Markdown → Telegram HTML (parse_mode=HTML).</summary>
    public static string ToTelegramHtml(string markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return "";
        var sb = new StringBuilder(markdown.Length + 64);
        var first = true;
        foreach (var b in ParseBlocks(markdown))
        {
            if (!first) sb.Append("\n\n");
            first = false;
            switch (b)
            {
                case ParaBlock p:
                    InlinesToHtml(p.Inlines, sb);
                    break;
                case HeadingBlock h:
                    sb.Append("<b>");
                    for (var i = 0; i < h.Level && i < 6; i++) sb.Append('#');
                    sb.Append(' ');
                    InlinesToHtml(h.Inlines, sb);
                    sb.Append("</b>");
                    break;
                case CodeBlock c:
                    sb.Append("<pre>");
                    if (!string.IsNullOrEmpty(c.Lang))
                    {
                        sb.Append("<code class=\"language-");
                        sb.Append(EscapeHtmlAttr(c.Lang));
                        sb.Append("\">");
                        sb.Append(EscapeHtml(c.Code));
                        sb.Append("</code>");
                    }
                    else
                    {
                        sb.Append(EscapeHtml(c.Code));
                    }
                    sb.Append("</pre>");
                    break;
                case QuoteBlock q:
                    sb.Append(q.Expandable ? "<blockquote expandable>" : "<blockquote>");
                    InlinesToHtml(q.Inlines, sb);
                    sb.Append("</blockquote>");
                    break;
                case ListBlock l:
                    for (var i = 0; i < l.Items.Count; i++)
                    {
                        if (i > 0) sb.Append('\n');
                        sb.Append("• ");
                        InlinesToHtml(l.Items[i], sb);
                    }
                    break;
                case TableBlock t:
                    sb.Append("<pre>");
                    sb.Append(EscapeHtml(string.Join('\n', BuildTableLines(t))));
                    sb.Append("</pre>");
                    break;
                case HrBlock:
                    sb.Append("⸻");
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Markdown → Telegram MarkdownV2.</summary>
    public static string ToTelegramMarkdownV2(string markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return "";
        var sb = new StringBuilder(markdown.Length + 64);
        var first = true;
        foreach (var b in ParseBlocks(markdown))
        {
            if (!first) sb.Append("\n\n");
            first = false;
            switch (b)
            {
                case ParaBlock p:
                    InlinesToV2(p.Inlines, sb);
                    break;
                case HeadingBlock h:
                    sb.Append('*');
                    for (var i = 0; i < h.Level && i < 6; i++) sb.Append("\\#");
                    sb.Append(' ');
                    InlinesToV2(h.Inlines, sb);
                    sb.Append('*');
                    break;
                case CodeBlock c:
                    sb.Append("```");
                    if (!string.IsNullOrEmpty(c.Lang)) sb.Append(c.Lang);
                    sb.Append('\n');
                    sb.Append(EscapeV2Code(c.Code));
                    sb.Append("\n```");
                    break;
                case QuoteBlock q:
                {
                    var body = new StringBuilder();
                    InlinesToV2(q.Inlines, body);
                    var lines = body.ToString().Split('\n');
                    for (var i = 0; i < lines.Length; i++)
                    {
                        if (i > 0) sb.Append('\n');
                        sb.Append(q.Expandable && i == 0 ? "**>" : ">");
                        sb.Append(lines[i]);
                    }
                    if (q.Expandable) sb.Append("||");
                    break;
                }
                case ListBlock l:
                    for (var i = 0; i < l.Items.Count; i++)
                    {
                        if (i > 0) sb.Append('\n');
                        sb.Append("• ");
                        InlinesToV2(l.Items[i], sb);
                    }
                    break;
                case TableBlock t:
                    sb.Append("```\n");
                    sb.Append(EscapeV2Code(string.Join('\n', BuildTableLines(t))));
                    sb.Append("\n```");
                    break;
                case HrBlock:
                    sb.Append("⸻");
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Markdown → чистый текст без разметки (fallback для parse_mode=Plain и аварийный путь).</summary>
    public static string ToPlainText(string markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return "";
        var sb = new StringBuilder(markdown.Length);
        var first = true;
        foreach (var b in ParseBlocks(markdown))
        {
            if (!first) sb.Append("\n\n");
            first = false;
            switch (b)
            {
                case ParaBlock p:
                {
                    var body = new StringBuilder();
                    InlinesToPlain(p.Inlines, body);
                    // Сиротская строка-разделитель таблицы (| --- | --- | без распознанного
                    // заголовка) — чистый markdown-мусор: в plain-тексте её не должно быть.
                    foreach (var line in body.ToString().Split('\n'))
                    {
                        if (IsTableSeparator(line.Trim())) continue;
                        sb.Append(line).Append('\n');
                    }
                    if (sb.Length > 0 && sb[^1] == '\n') sb.Length--;
                    break;
                }
                case HeadingBlock h:
                    InlinesToPlain(h.Inlines, sb);
                    break;
                case CodeBlock c:
                    sb.Append(c.Code);
                    break;
                case QuoteBlock q:
                {
                    var body = new StringBuilder();
                    InlinesToPlain(q.Inlines, body);
                    foreach (var line in body.ToString().Split('\n'))
                        sb.Append("> ").Append(line).Append('\n');
                    if (sb.Length > 0 && sb[^1] == '\n') sb.Length--;
                    break;
                }
                case ListBlock l:
                    for (var i = 0; i < l.Items.Count; i++)
                    {
                        if (i > 0) sb.Append('\n');
                        sb.Append("• ");
                        InlinesToPlain(l.Items[i], sb);
                    }
                    break;
                case TableBlock t:
                    sb.Append(string.Join('\n', BuildTableLines(t)));
                    break;
                case HrBlock:
                    sb.Append("⸻");
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Markdown → компактный самодостаточный HTML для метода sendWidget (Bot API 10.4):
    /// абзацы/инлайн-сущности, таблицы `| a | b |` → настоящая &lt;table&gt; с рамками.
    /// Возвращает null, если результат невозможен или превышает лимиты Telegram
    /// (1–<see cref="MaxWidgetHtmlBytes"/> байт UTF-8 и ≤<see cref="MaxWidgetCompressedBytes"/>
    /// байт после zlib max) — в этом случае вызывающий код должен откатиться на
    /// sendMessage с <see cref="ToTelegramHtml"/>.
    /// </summary>
    public static string? ToWidgetHtml(string markdown)
        => TryBuildWidgetHtml(markdown, out var html) ? html : null;

    /// <summary>Try-вариант <see cref="ToWidgetHtml"/> (false → html=null).</summary>
    internal static bool TryBuildWidgetHtml(string markdown, out string? html)
    {
        html = null;
        if (string.IsNullOrWhiteSpace(markdown)) return false;
        var candidate = BuildWidgetHtml(markdown);
        var rawBytes = Encoding.UTF8.GetByteCount(candidate);
        if (rawBytes < 1 || rawBytes > MaxWidgetHtmlBytes) return false;
        if (ZlibCompressedSize(candidate) > MaxWidgetCompressedBytes) return false;
        html = candidate;
        return true;
    }

    /// <summary>Размер строки в байтах после zlib-сжатия на максимальном уровне (лимит sendWidget).</summary>
    internal static int ZlibCompressedSize(string text)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            zlib.Write(bytes, 0, bytes.Length);
        }
        return checked((int)output.Length);
    }

    /// <summary>
    /// Нарезка длинного Markdown на куски ≤ <paramref name="maxLen"/> символов ДО конвертации —
    /// по пустым строкам (абзацам), затем по строкам, затем по пробелам; fenced-блоки целиком
    /// считаются неделимыми юнитами, поэтому разрыв никогда не оказывается внутри открытого
    /// тега/code-блока. <paramref name="parseMode"/> — режим рендера ("HTML"/"MarkdownV2"/"Plain"):
    /// нарезка всегда идёт по исходному Markdown и от режима не зависит (параметр зарезервирован).
    /// </summary>
    public static IReadOnlyList<string> SplitFormattedChunks(string markdown, string parseMode, int maxLen = 3900)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(markdown)) return result;
        if (maxLen < 200) maxLen = 200;

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var units = new List<string>(); // неделимые (fence/таблица/quote-run) и обычные строки
        var inFence = false;
        var unitIsTable = false;
        var unit = new StringBuilder();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            var fenceStart = trimmed.StartsWith("```") || trimmed.StartsWith("~~~");
            if (inFence)
            {
                unit.Append('\n').Append(line);
                if (fenceStart)
                {
                    units.Add(unit.ToString());
                        unit.Clear();
                        inFence = false;
                }
                continue;
            }
            if (fenceStart)
            {
                if (unit.Length > 0) { units.Add(unit.ToString()); unit.Clear(); unitIsTable = false; }
                unit.Append(line);
                inFence = true;
                continue;
            }
            // Табличная линия: `|...|`, разделитель `|---|`/`---|---`, GFM-строка
            // без крайнего пайпа (`a | b`), за которой идёт разделитель, и любая
            // строка с ≥2 колонками ВНУТРИ уже открытого GFM-юнита (unitIsTable).
            // Юнит из таких строк неделим — иначе таблица рвётся между кусками
            // и продолжение уезжает набором сырых |...|-строк без шапки.
            var isTable = trimmed.StartsWith('|') || IsTableSeparator(trimmed)
                || (i + 1 < lines.Length && IsTableSeparator(lines[i + 1].Trim())
                    && SplitTableRow(trimmed).Length >= 2)
                || (unitIsTable && SplitTableRow(trimmed).Length >= 2);
            var isQuote = trimmed.StartsWith('>');
            if (unit.Length > 0)
            {
                var prevIsTable = unit.ToString().TrimStart().StartsWith('|') || unitIsTable;
                var prevIsQuote = unit.ToString().TrimStart().StartsWith('>');
                if (prevIsTable != isTable || prevIsQuote != isQuote)
                {
                    units.Add(unit.ToString());
                    unit.Clear();
                    unitIsTable = false;
                }
                else
                {
                    unit.Append('\n');
                }
            }
            if (isTable) unitIsTable = true;
            unit.Append(line);
        }
        if (unit.Length > 0) units.Add(unit.ToString());

        // Дробим юниты длиннее maxLen (кроме одиночных fence/таблиц/quote — те остаются как есть).
        var pieces = new List<string>();
        foreach (var u in units)
        {
            var t = u.TrimStart();
            // GFM-таблица без крайнего пайпа: вторая строка юнита — разделитель.
            var gfmTable = !t.StartsWith('|') && !t.StartsWith("```") && !t.StartsWith("~~~")
                && u.Split('\n') is { } ul && ul.Length > 1 && IsTableSeparator(ul[1].Trim());
            var indivisible = t.StartsWith("```") || t.StartsWith("~~~") || t.StartsWith('|')
                || t.StartsWith('>') || gfmTable;
            if (u.Length <= maxLen || indivisible)
            {
                pieces.Add(u);
                continue;
            }
            foreach (var ln in u.Split('\n'))
            {
                if (ln.Length <= maxLen)
                {
                    pieces.Add(ln);
                    continue;
                }
                // очень длинная строка — режем по последнему пробелу в окне, иначе жёстко.
                var rest = ln;
                while (rest.Length > maxLen)
                {
                    var cut = rest.LastIndexOf(' ', maxLen - 1);
                    if (cut < maxLen / 2) cut = maxLen;
                    pieces.Add(rest[..cut]);
                    rest = rest[cut..].TrimStart(' ');
                }
                if (rest.Length > 0) pieces.Add(rest);
            }
        }

        // Склейка в куски ≤ maxLen по границам юнитов/строк.
        var cur = new StringBuilder();
        foreach (var p in pieces)
        {
            var add = p.Length + (cur.Length == 0 ? 0 : 1);
            if (cur.Length > 0 && cur.Length + add > maxLen)
            {
                result.Add(cur.ToString().TrimEnd('\n'));
                cur.Clear();
            }
            if (cur.Length > 0)
            {
                // пустая строка-разделитель между абзацами уже есть внутри pieces (""-строки).
                cur.Append('\n');
            }
            cur.Append(p);
        }
        if (cur.Length > 0) result.Add(cur.ToString().TrimEnd('\n'));

        // Страховка: ни один кусок не длиннее maxLen*2 (fence-единственное легальное превышение).
        return result.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();

    }

    /// <summary>Нормализация parse_mode: null/мусор → "HTML"; legacy "Markdown" апгрейдится до
    /// "MarkdownV2" (старый режим Telegram не знает таблиц/**bold** — через него и утекал сырой
    /// markdown пользователю); "Widget"/"Rich" проходят как есть.</summary>
    public static string NormalizeParseMode(string? parseMode)
    {
        var m = (parseMode ?? "").Trim();
        if (m.Length == 0) return "HTML";
        if (m.Equals("MarkdownV2", StringComparison.OrdinalIgnoreCase)
            || m.Equals("Markdown", StringComparison.OrdinalIgnoreCase)) return "MarkdownV2";
        if (m.Equals("Plain", StringComparison.OrdinalIgnoreCase)
            || m.Equals("none", StringComparison.OrdinalIgnoreCase)
            || m.Equals("text", StringComparison.OrdinalIgnoreCase)) return "Plain";
        if (m.Equals("Widget", StringComparison.OrdinalIgnoreCase)
            || m.Equals("HtmlWidget", StringComparison.OrdinalIgnoreCase)) return "Widget";
        if (m.Equals("Rich", StringComparison.OrdinalIgnoreCase)
            || m.Equals("RichMessage", StringComparison.OrdinalIgnoreCase)) return "Rich";
        return "HTML";
    }

    /// <summary>Рендер текста под заданный parse_mode (уже нормализованный).</summary>
    public static string Render(string markdown, string parseMode) => parseMode switch
    {
        "MarkdownV2" or "Markdown" => ToTelegramMarkdownV2(markdown), // legacy "Markdown" → V2
        "Plain" => ToPlainText(markdown),
        _ => ToTelegramHtml(markdown),
    };

    /// <summary>Экранирует динамический фрагмент (имя, заголовок, путь) для
    /// вставки в markdown-ввод команд/ответов: результат рендерится литералом
    /// в любом parse_mode — '_'/'*'/скобки/углы не рвут разметку вокруг.</summary>
    public static string EscapeInlineText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            if (c is '\\' or '*' or '_' or '`' or '[' or ']' or '~' or '|'
                or '<' or '>' or '#')
                sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Признак валидного parse_mode-аргумента инструмента (null = дефолт из конфига).
    /// "Markdown" принимается, но апгрейдится до "MarkdownV2" — сырой legacy-режим не шлём.</summary>
    public static bool TryNormalizeParseModeArg(string? raw, out string? normalized, out string? error)
    {
        normalized = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        switch (raw.Trim().ToLowerInvariant())
        {
            case "html": normalized = "HTML"; return true;
            case "markdownv2" or "markdown": normalized = "MarkdownV2"; return true;
            case "plain" or "none" or "text": normalized = "Plain"; return true;
            case "widget" or "htmlwidget": normalized = "Widget"; return true;
            case "rich" or "richmessage" or "sendrichmessage": normalized = "Rich"; return true;
            default:
                error = "parse_mode must be one of: HTML, MarkdownV2, Plain, Widget, Rich";
                return false;
        }
    }

    // ====================== Rich Markdown (sendRichMessage) ======================

    /// <summary>Лимит rich_message.markdown у sendRichMessage — байт UTF-8 (Bot API 10.4).</summary>
    public const int MaxRichMarkdownBytes = 32768;

    /// <summary>Порог авто-обёртки: тело длиннее уходит в &lt;details&gt; с тизером.</summary>
    internal const int RichDetailsThresholdChars = 600;

    /// <summary>
    /// Подготовить rich_message.markdown к отправке: обрезка по лимиту UTF-8 и
    /// авто-обёртка длинного текста в «заголовок + &lt;p&gt;тизер&lt;/p&gt; +
    /// &lt;details&gt;&lt;summary&gt;Читать дальше&lt;/summary&gt;…&lt;/details&gt;» —
    /// админ видит компактное сообщение, детали раскрываются кликом.
    /// </summary>
    public static string NormalizeRichMarkdown(string markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return markdown;
        var text = TrimRichToLimit(markdown);
        if (text.Length <= RichDetailsThresholdChars
            || text.IndexOf("<details", StringComparison.OrdinalIgnoreCase) >= 0)
            return text;

        // Ведущий заголовок '# …' (и строка картинки '![]()' сразу после него)
        // остаётся снаружи details — как в эталонной разметке tg_publish_v6.js.
        var (head, body) = SplitRichHead(text);
        var teaser = MakeTeaser(body);
        var sb = new StringBuilder(text.Length + 128);
        if (head.Length > 0) sb.Append(head).Append("\n\n");
        sb.Append("<p>").Append(teaser).Append("</p>\n\n");
        sb.Append("<details><summary>Читать дальше</summary>\n\n")
          .Append(body.Trim())
          .Append("\n\n</details>");
        var wrapped = sb.ToString();
        // После обёртки лимит мог быть превышен только если тело уже на границе —
        // тогда авто-обёртку не делаем (исходный текст уже влезает).
        return Encoding.UTF8.GetByteCount(wrapped) <= MaxRichMarkdownBytes
            ? wrapped
            : text;
    }

    /// <summary>Обрезать rich_message.markdown до лимита UTF-8 с маркером-срезом.</summary>
    internal static string TrimRichToLimit(string markdown)
    {
        if (Encoding.UTF8.GetByteCount(markdown) <= MaxRichMarkdownBytes)
            return markdown;
        const string marker = "\n…";
        var trimmed = TruncateUtf8(markdown, MaxRichMarkdownBytes - Encoding.UTF8.GetByteCount(marker));
        return trimmed.TrimEnd() + marker;
    }

    /// <summary>Байто-безопасная обрезка UTF-8 (не рвём многобайтовый символ).</summary>
    internal static string TruncateUtf8(string text, int maxBytes)
    {
        if (maxBytes <= 0) return "";
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes) return text;
        var end = maxBytes;
        // Ищем начало последнего (возможно обрезанного) символа — байт не вида 10xxxxxx.
        var start = end - 1;
        while (start > 0 && (bytes[start] & 0xC0) == 0x80) start--;
        var lead = bytes[start];
        var expected = lead < 0x80 ? 1 : lead < 0xE0 ? 2 : lead < 0xF0 ? 3 : 4;
        if (start + expected > end) end = start;
        return Encoding.UTF8.GetString(bytes, 0, end);
    }

    /// <summary>
    /// Отделить ведущий '#'-заголовок (и картинку '![](url)' под ним) от тела —
    /// для авто-обёртки &lt;details&gt;: шапка остаётся видимой в свёрнутом виде.
    /// </summary>
    private static (string Head, string Body) SplitRichHead(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var i = 0;
        while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
        if (i >= lines.Length || !lines[i].TrimStart().StartsWith('#'))
            return ("", text);
        i++;
        // пустые строки и ОДНА картинка-превью — часть шапки
        while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
        if (i < lines.Length && lines[i].TrimStart().StartsWith("![")) i++;
        while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
        var headEnd = i;
        var head = string.Join('\n', lines[..headEnd]).TrimEnd();
        var body = i < lines.Length ? string.Join('\n', lines[i..]) : "";
        return (head, body);
    }

    /// <summary>Тизер 1–3 предложения: первая непустая строка/параграф тела, ≤ ~280 символов.</summary>
    private static string MakeTeaser(string body)
    {
        var cleaned = StripRichMarkup(body).Trim();
        if (cleaned.Length == 0) return "Подробности внутри.";
        var firstPara = cleaned.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim()
            ?? cleaned;
        return firstPara.Length <= 280 ? firstPara : firstPara[..277].TrimEnd() + "…";
    }

    /// <summary>
    /// Убрать контейнеры Rich-разметки, непригодные для markdown-парсера/Plain:
    /// &lt;details&gt;/&lt;/details&gt;/&lt;summary&gt;/&lt;/summary&gt;/&lt;p&gt;/&lt;/p&gt;
    /// и &lt;br&gt; → перевод строки. Сам текст внутри сохраняется.
    /// </summary>
    public static string StripRichMarkup(string markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return markdown;
        var text = ReplaceTagToken(markdown, "br", "\n");
        text = StripTagToken(text, "p");
        text = StripTagToken(text, "details");
        text = StripTagToken(text, "summary");
        return text;
    }

    /// <summary>Удалить все вхождения тега &lt;tag…&gt; и &lt;/tag&gt; (без проверки вложенности).</summary>
    private static string StripTagToken(string text, string tag)
        => ReplaceTagToken(text, tag, "");

    /// <summary>Заменить все вхождения &lt;tag…&gt; и &lt;/tag&gt; на заданную строку.</summary>
    private static string ReplaceTagToken(string text, string tag, string replacement)
    {
        var sb = new StringBuilder(text.Length + 8);
        var pos = 0;
        for (var i = IndexOfTag(text, 0, tag); i >= 0; i = IndexOfTag(text, pos, tag))
        {
            var gt = text.IndexOf('>', i);
            if (gt < 0) break;
            sb.Append(text, pos, i - pos).Append(replacement);
            pos = gt + 1;
        }
        // Второй проход: вырезаем закрывающие теги из уже собранного текста.
        var merged = sb.Append(text, pos, text.Length - pos).ToString();
        var sb2 = new StringBuilder(merged.Length);
        var p2 = 0;
        for (var i = IndexOfTag(merged, 0, "/" + tag); i >= 0;
             i = IndexOfTag(merged, p2, "/" + tag))
        {
            var gt = merged.IndexOf('>', i);
            if (gt < 0) break;
            sb2.Append(merged, p2, i - p2).Append(replacement);
            p2 = gt + 1;
        }
        return sb2.Append(merged, p2, merged.Length - p2).ToString();
    }

    /// <summary>Удалить первый элемент &lt;tag&gt;…&lt;/tag&gt; ЦЕЛИКОМ вместе с содержимым.</summary>
    private static string RemoveTagElement(string text, string tag)
    {
        var open = IndexOfTag(text, 0, tag);
        if (open < 0) return text;
        var openEnd = text.IndexOf('>', open);
        if (openEnd < 0) return StripTagToken(text, tag);
        var close = IndexOfTag(text, openEnd + 1, "/" + tag);
        if (close < 0) return StripTagToken(text, tag);
        var closeEnd = text.IndexOf('>', close);
        return closeEnd < 0 ? text[..open] : text[..open] + text[(closeEnd + 1)..];
    }
    /// <summary>
    /// Rich-Markdown → обычный markdown, понятный ToTelegramHtml:
    /// &lt;details&gt;&lt;summary&gt;S&lt;/summary&gt;…&lt;/details&gt; → expandable-цитата
    /// («**&gt; S» + строки тела через '&gt; '), &lt;p&gt; и &lt;br&gt; раскрываются.
    /// </summary>
    internal static string DetailsToExpandableQuotes(string markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return markdown;
        var sb = new StringBuilder(markdown.Length + 64);
        var pos = 0;
        while (pos < markdown.Length)
        {
            var open = IndexOfTag(markdown, pos, "details");
            if (open < 0) { sb.Append(markdown, pos, markdown.Length - pos); break; }
            var openEnd = markdown.IndexOf('>', open);
            var close = openEnd >= 0 ? FindTagClose(markdown, "details", openEnd + 1) : -1;
            if (openEnd < 0 || close < 0)
            {
                // незакрытый <details> — оставляем как текст, тег сам снимет StripRichMarkup
                sb.Append(markdown, pos, markdown.Length - pos);
                break;
            }
            sb.Append(markdown, pos, open - pos);
            var inner = markdown[(openEnd + 1)..close];
            var summary = ExtractTagInnerText(inner, "summary");
            var body = RemoveTagElement(inner, "summary");
            body = ReplaceTagToken(body, "br", "\n");
            body = StripTagToken(body, "p").Trim();
            if (summary.Length > 0) sb.Append("**> ").Append(summary).Append('\n');
            // Табличные строки и fenced-код внутри <details> НЕ укладываются в
            // blockquote (blockquote — только инлайн-контент; <pre> внутрь нельзя).
            // Выводим их сырыми строками: blockquote-цитата разрывается, а
            // таблица/код отрендерятся обычными <pre>-блоками между цитатами.
            var bodyLines = body.Replace("\r\n", "\n").Split('\n');
            var inFence = false;
            var inTable = false;
            for (var bi = 0; bi < bodyLines.Length; bi++)
            {
                var rawLine = bodyLines[bi];
                var t = rawLine.Trim();
                var isFence = t.StartsWith("```") || t.StartsWith("~~~");
                if (inFence)
                {
                    sb.Append(rawLine.TrimEnd()).Append('\n');
                    if (isFence) inFence = false;
                    continue;
                }
                if (isFence)
                {
                    inFence = true;
                    inTable = false;
                    sb.Append(rawLine.TrimEnd()).Append('\n');
                    continue;
                }
                // Табличная строка: `|...|`, разделитель, GFM-строка перед
                // разделителем либо продолжение уже открытого табличного ряда.
                var isTableLine = t.Length > 0
                    && (t.StartsWith('|') || IsTableSeparator(t)
                        || (inTable && SplitTableRow(t).Length >= 2)
                        || (!inTable && bi + 1 < bodyLines.Length
                            && IsTableSeparator(bodyLines[bi + 1].Trim())
                            && SplitTableRow(t).Length >= 2));
                if (isTableLine)
                {
                    inTable = true;
                    sb.Append(rawLine.TrimEnd()).Append('\n');
                    continue;
                }
                inTable = false;
                if (t.Length == 0) sb.Append('\n');
                else sb.Append("> ").Append(rawLine.TrimEnd()).Append('\n');
            }
            sb.Append('\n');
            var closeEnd = markdown.IndexOf('>', close);
            pos = closeEnd < 0 ? markdown.Length : closeEnd + 1;
        }
        return sb.ToString();
    }

    /// <summary>Текст внутри первого &lt;tag&gt;…&lt;/tag&gt; (без вложенности), "" если нет.</summary>
    private static string ExtractTagInnerText(string text, string tag)
    {
        var open = IndexOfTag(text, 0, tag);
        if (open < 0) return "";
        var openEnd = text.IndexOf('>', open);
        if (openEnd < 0) return "";
        var close = IndexOfTag(text, openEnd + 1, "/" + tag);
        if (close < 0) return "";
        return text[(openEnd + 1)..close].Trim();
    }

    /// <summary>
    /// Конвертер Rich-Markdown → Telegram-HTML для fallback sendRichMessage→sendMessage:
    /// details сворачиваются в expandable blockquote, контейнеры &lt;p&gt; снимаются.
    /// </summary>
    public static string RichMarkdownToTelegramHtml(string markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return markdown;
        var converted = DetailsToExpandableQuotes(markdown);
        return ToTelegramHtml(StripRichMarkup(converted));
    }

    // ============================ блок-парсер ============================

    private static List<Block> ParseBlocks(string markdown)
    {
        var lines = DecodeEntities(markdown).Replace("\r\n", "\n").Split('\n');
        var blocks = new List<Block>();
        var para = new List<string>();

        void FlushPara()
        {
            if (para.Count == 0) return;
            var text = string.Join('\n', para);
            para.Clear();
            if (!string.IsNullOrWhiteSpace(text))
                blocks.Add(new ParaBlock(ParseInlines(text.TrimEnd())));
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var t = line.TrimStart();
            if (t.StartsWith("```") || t.StartsWith("~~~"))
            {
                FlushPara();
                var marker = t[..3];
                var lang = t.Length > 3 ? t[3..].Trim() : "";
                if (lang.Length == 0) lang = null;
                var code = new StringBuilder();
                var closed = false;
                for (i++; i < lines.Length; i++)
                {
                    var l2 = lines[i];
                    if (l2.TrimStart().StartsWith(marker)) { closed = true; break; }
                    if (code.Length > 0) code.Append('\n');
                    code.Append(l2);
                }
                if (!closed) { /* незакрытый fence: весь хвост — код */ }
                blocks.Add(new CodeBlock(SanitizeLang(lang), code.ToString()));
                continue;
            }
            if (string.IsNullOrWhiteSpace(line))
            {
                FlushPara();
                continue;
            }
            // Таблица: `|...|` или GFM-стиль без крайних пайпов (`a | b`) +
            // следующая строка-разделитель `|---|---|` / `---|---`.
            // Число колонок = max(header, separator): «рваные» таблицы от LLM всё равно
            // доезжают до пользователя выровненной рамкой, а не сырыми |---|.
            if (i + 1 < lines.Length && IsTableSeparator(lines[i + 1].Trim()))
            {
                var headerCells = SplitTableRow(line);
                var sepCells = SplitTableRow(lines[i + 1]);
                if (t.StartsWith('|') || headerCells.Length >= 2)
                {
                    FlushPara();
                    var rows = new List<string[]> { headerCells };
                    var cols = Math.Max(headerCells.Length, sepCells.Length);
                    var aligns = new int[cols];
                    var sepAligns = ParseTableAligns(sepCells);
                    for (var a = 0; a < sepAligns.Length && a < cols; a++) aligns[a] = sepAligns[a];
                    i += 2;
                    while (i < lines.Length)
                    {
                        var rowTrim = lines[i].TrimStart();
                        if (rowTrim.Length == 0) break;
                        if (IsTableSeparator(rowTrim)) { i++; continue; } // повторный разделитель — не данные
                        if (!rowTrim.StartsWith('|') && SplitTableRow(rowTrim).Length < 2) break;
                        rows.Add(SplitTableRow(lines[i]));
                        i++;
                    }
                    i--;
                    blocks.Add(new TableBlock(rows, aligns));
                    continue;
                }
            }
            if (IsHr(t))
            {
                FlushPara();
                blocks.Add(new HrBlock());
                continue;
            }
            if (t.StartsWith('#'))
            {
                var level = 0;
                while (level < t.Length && t[level] == '#') level++;
                if (level is >= 1 and <= 6 && level < t.Length && t[level] == ' ')
                {
                    FlushPara();
                    var head = t[(level + 1)..].Trim();
                    if (head.Length > 0)
                        blocks.Add(new HeadingBlock(level, ParseInlines(head)));
                    continue;
                }
            }
            if (t.StartsWith('>') || t.StartsWith("**>"))
            {
                FlushPara();
                var expandable = false;
                var quoteLines = new List<string>();
                while (i < lines.Length)
                {
                    var q = lines[i].TrimStart();
                    if (!q.StartsWith('>') && !q.StartsWith("**>")) break;
                    quoteLines.Add(StripQuoteMarker(q, ref expandable));
                    i++;
                }
                i--;
                if (quoteLines.Count > 4) expandable = true;
                var text = string.Join('\n', quoteLines).TrimEnd();
                blocks.Add(new QuoteBlock(ParseInlines(text), expandable));
                continue;
            }
            if (IsListItem(t, out var itemText))
            {
                FlushPara();
                var items = new List<List<Inline>>();
                while (i < lines.Length)
                {
                    var l2 = lines[i].TrimStart();
                    if (IsListItem(l2, out var it))
                    {
                        items.Add(ParseInlines(it.Trim()));
                        i++;
                        continue;
                    }
                    // продолжение пункта (отступ или «ленивая» строка)
                    if (!string.IsNullOrWhiteSpace(lines[i]) && !IsBlockStart(l2) && items.Count > 0)
                    {
                        var merged = new List<Inline>(items[^1]) { new TextInline("\n" + l2.TrimEnd()) };
                        items[^1] = merged;
                        i++;
                        continue;
                    }
                    break;
                }
                i--;
                blocks.Add(new ListBlock(items));
                continue;
            }
            para.Add(line);
        }
        FlushPara();
        return blocks;
    }

    private static bool IsBlockStart(string trimmed)
        => trimmed.StartsWith('#') || trimmed.StartsWith('>') || trimmed.StartsWith("**>")
           || trimmed.StartsWith('|')
           || trimmed.StartsWith("```") || trimmed.StartsWith("~~~") || IsHr(trimmed)
           || IsListItem(trimmed, out _);

    private static string StripQuoteMarker(string trimmedLine, ref bool expandable)
    {
        var s = trimmedLine;
        if (s.StartsWith("**>")) { expandable = true; s = s[3..]; }
        else if (s.StartsWith('>')) s = s[1..];
        if (s.Length > 0 && s[0] == ' ') s = s[1..];
        // форма ">**> текст" (маркер expandable после обычного '>')
        if (s.StartsWith("**>"))
        {
            expandable = true;
            s = s[3..];
            if (s.Length > 0 && s[0] == ' ') s = s[1..];
        }
        return s;
    }

    private static bool IsHr(string trimmed)
    {
        if (trimmed.Length < 3) return false;
        var c = trimmed[0];
        if (c is not ('-' or '*' or '_')) return false;
        var count = 0;
        foreach (var ch in trimmed)
        {
            if (ch == c) count++;
            else if (ch != ' ') return false;
        }
        return count >= 3;
    }

    private static bool IsTableSeparator(string trimmed)
    {
        // Разделитель таблицы: только |-: и пробелы, обязательно и пайп, и тире.
        // `---` без пайпа — это Setext-заголовок/HR, а не разделитель (важно для
        // GFM-таблиц без крайних пайпов, где `---` легко перепутать с подчёрком).
        var hasDash = false;
        var hasPipe = false;
        foreach (var ch in trimmed)
        {
            if (ch == '-') hasDash = true;
            else if (ch == '|') hasPipe = true;
            else if (ch is not (' ' or ':')) return false;
        }
        return hasDash && hasPipe;
    }

    private static bool IsListItem(string trimmed, out string itemText)
    {
        itemText = "";
        if (trimmed.Length >= 2 && trimmed[0] is '-' or '*' or '+' && trimmed[1] == ' ')
        {
            itemText = trimmed[2..];
            return true;
        }
        var d = 0;
        while (d < trimmed.Length && char.IsDigit(trimmed[d])) d++;
        if (d is >= 1 and <= 3 && d + 1 < trimmed.Length && trimmed[d] == '.' && trimmed[d + 1] == ' ')
        {
            itemText = trimmed[(d + 2)..];
            return true;
        }
        return false;
    }

    private static string? SanitizeLang(string? lang)
    {
        if (string.IsNullOrEmpty(lang)) return null;
        var ok = true;
        foreach (var ch in lang)
            if (!char.IsLetterOrDigit(ch) && ch is not ('+' or '#' or '-' or '_')) { ok = false; break; }
        return ok && lang.Length <= 32 ? lang : null;
    }

    // ============================ инлайн-парсер ============================

    private static List<Inline> ParseInlines(string text)
    {
        var nodes = new List<Inline>();
        var lit = new StringBuilder();

        void FlushLit()
        {
            if (lit.Length == 0) return;
            nodes.Add(new TextInline(lit.ToString()));
            lit.Clear();
        }

        for (var i = 0; i < text.Length;)
        {
            var c = text[i];

            if (c == '\\' && i + 1 < text.Length && IsEscapablePunct(text[i + 1]))
            {
                lit.Append(text[i + 1]);
                i += 2;
                continue;
            }

            if (c == '`')
            {
                var run = CountRun(text, i, '`');
                var close = FindRunClose(text, i + run, run);
                if (close >= 0)
                {
                    FlushLit();
                    var code = text[(i + run)..close];
                    nodes.Add(new CodeInline(TrimOneSpace(code)));
                    i = close + run;
                    continue;
                }
                lit.Append(c);
                i++;
                continue;
            }

            if (c == '!' && i + 1 < text.Length && text[i + 1] == '['
                || c == '[')
            {
                var alt = c == '!';
                var start = alt ? i + 1 : i;
                var close = text.IndexOf(']', start + 1);
                if (close > start)
                {
                    var j = close + 1;
                    if (j < text.Length && text[j] == '(')
                    {
                        var urlEnd = FindLinkUrlEnd(text, j + 1);
                        if (urlEnd > 0)
                        {
                            FlushLit();
                            var label = text[(start + 1)..close];
                            var url = text[(j + 1)..urlEnd].Trim();
                            if (IsSafeUrl(url))
                            {
                                nodes.Add(new LinkInline(alt ? "🖼 " + label : label, url));
                            }
                            else
                            {
                                lit.Append(text[i..(urlEnd + 1)]);
                            }
                            i = urlEnd + 1;
                            continue;
                        }
                    }
                }
                lit.Append(c);
                i++;
                continue;
            }

            if (c == '<' && i + 1 < text.Length
                && (text.AsSpan(i + 1).StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || text.AsSpan(i + 1).StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                var end = text.IndexOf('>', i + 1);
                if (end > i + 1)
                {
                    FlushLit();
                    var url = text[(i + 1)..end];
                    nodes.Add(new LinkInline(url, url));
                    i = end + 1;
                    continue;
                }
                lit.Append(c);
                i++;
                continue;
            }

            // Уже готовый Telegram HTML: валидные теги сохраняем сущностями (не экранируем).
            if (c == '<' && i + 1 < text.Length && char.IsLetter(text[i + 1])
                && TryParseHtmlInline(text, i, out var htmlInline, out var htmlLen))
            {
                FlushLit();
                nodes.Add(htmlInline);
                i += htmlLen;
                continue;
            }

            if (c == '*' || c == '_')
            {
                var run = CountRun(text, i, c);
                if (run >= 3 && CanOpen(text, i, c))
                {
                    var close = FindClose3(text, i + 3, c);
                    if (close >= 0)
                    {
                        FlushLit();
                        var inner = ParseInlines(text[(i + 3)..close]);
                        nodes.Add(new SpanInline("b", new List<Inline> { new SpanInline("i", inner) }));
                        i = close + 3;
                        continue;
                    }
                }
                if (run >= 2 && CanOpen(text, i, c))
                {
                    var close = FindClose2(text, i + 2, c);
                    if (close >= 0)
                    {
                        FlushLit();
                        nodes.Add(new SpanInline("b", ParseInlines(text[(i + 2)..close])));
                        i = close + 2;
                        continue;
                    }
                }
                if (run >= 1 && CanOpen(text, i, c) && IsItalicDelimiter(text, i))
                {
                    var close = FindClose1(text, i + 1, c);
                    if (close >= 0)
                    {
                        FlushLit();
                        nodes.Add(new SpanInline("i", ParseInlines(text[(i + 1)..close])));
                        i = close + 1;
                        continue;
                    }
                }
                lit.Append(c);
                i++;
                continue;
            }

            if (c == '~' && i + 1 < text.Length && text[i + 1] == '~')
            {
                var close = IndexOfUnescaped(text, "~~", i + 2);
                if (close >= 0)
                {
                    FlushLit();
                    nodes.Add(new SpanInline("s", ParseInlines(text[(i + 2)..close])));
                    i = close + 2;
                    continue;
                }
                lit.Append(c);
                i++;
                continue;
            }

            if (c == '|' && i + 1 < text.Length && text[i + 1] == '|')
            {
                var close = IndexOfUnescaped(text, "||", i + 2);
                if (close >= 0)
                {
                    FlushLit();
                    nodes.Add(new SpanInline("spoiler", ParseInlines(text[(i + 2)..close])));
                    i = close + 2;
                    continue;
                }
                lit.Append(c);
                i++;
                continue;
            }

            lit.Append(c);
            i++;
        }
        FlushLit();
        return nodes;
    }

    private static bool IsEscapablePunct(char c)
        => char.IsAscii(c) && char.IsPunctuation(c);

    private static int CountRun(string s, int pos, char c)
    {
        var n = 0;
        while (pos + n < s.Length && s[pos + n] == c) n++;
        return n;
    }

    /// <summary>Закрывающий run ровно той же длины (для code-span).</summary>
    private static int FindRunClose(string s, int from, int runLen)
    {
        for (var i = from; i < s.Length; i++)
        {
            if (s[i] != '`') continue;
            var n = CountRun(s, i, '`');
            if (n == runLen) return i;
            i += n - 1;
        }
        return -1;
    }

    private static string TrimOneSpace(string code)
    {
        if (code.Length >= 2 && code[0] == ' ' && code[^1] == ' ' && code.Trim().Length > 0)
            return code[1..^1];
        return code;
    }

    /// <summary>Конец URL в (...): баланс скобок, без пробелов.</summary>
    private static int FindLinkUrlEnd(string s, int from)
    {
        var depth = 0;
        for (var i = from; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch == '\\') { i++; continue; }
            if (ch == '(') depth++;
            else if (ch == ')')
            {
                if (depth == 0) return i;
                depth--;
            }
            else if (ch == ' ' || ch == '\n')
            {
                // заголовок ссылки "title" — обрезаем по пробелу, ищем ')'
                var end = s.IndexOf(')', i);
                return end > 0 ? end : -1;
            }
        }
        return -1;
    }

    private static bool IsSafeUrl(string url)
    {
        if (url.Length == 0 || url.Length > 2048) return false;
        var colon = url.IndexOf(':');
        if (colon <= 0) return false;
        var scheme = url[..colon];
        return scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            || scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            || scheme.Equals("tg", StringComparison.OrdinalIgnoreCase)
            || scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Ищет `**`/`__` — закрытие должно быть не внутри более длинного run.</summary>
    private static int FindClose2(string s, int from, char c)
    {
        var marker = new string(c, 2);
        for (var i = s.IndexOf(marker, from, StringComparison.Ordinal); i >= 0;
             i = s.IndexOf(marker, i + 1, StringComparison.Ordinal))
        {
            if (i > 0 && s[i - 1] == '\\') continue;
            // закрытие, за которым следует тот же символ, — часть более длинного run, пропускаем
            if (i + 2 < s.Length && s[i + 2] == c) continue;
            // пустое тело (i == from) не считаем закрытием
            if (i > from) return i;
        }
        return -1;
    }

    private static int FindClose3(string s, int from, char c)
    {
        var marker = new string(c, 3);
        for (var i = s.IndexOf(marker, from, StringComparison.Ordinal); i >= 0;
             i = s.IndexOf(marker, i + 1, StringComparison.Ordinal))
        {
            if (i > 0 && s[i - 1] == '\\') continue;
            if (i > from) return i;
        }
        return -1;
    }

    private static int FindClose1(string s, int from, char c)
    {
        for (var i = from; i < s.Length; i++)
        {
            if (s[i] != c) continue;
            if (s[i - 1] == '\\') continue;
            // не внутри длинного run
            if (i + 1 < s.Length && s[i + 1] == c) continue;
            if (i > from && s[i - 1] == c) continue;
            if (c == '_')
            {
                // intraword `_` не считаем: закрытие после буквы перед буквой — не italic
                var prevAlnum = i > 0 && char.IsLetterOrDigit(s[i - 1]);
                var nextAlnum = i + 1 < s.Length && char.IsLetterOrDigit(s[i + 1]);
                if (prevAlnum && nextAlnum) continue;
            }
            return i;
        }
        return -1;
    }

    /// <summary>Открывающий фланкинг: символ сразу после run существует и не whitespace.</summary>
    private static bool CanOpen(string s, int pos, char c)
    {
        var after = pos + CountRun(s, pos, c);
        return after < s.Length && !char.IsWhiteSpace(s[after]);
    }

    /// <summary>Одиночный `*`/`_` — не часть длинного run и для `_` не intraword.</summary>
    private static bool IsItalicDelimiter(string s, int pos)
    {
        if (pos + 1 < s.Length && s[pos + 1] == s[pos]) return false;
        if (s[pos] != '_') return true;
        var prevAlnum = pos > 0 && char.IsLetterOrDigit(s[pos - 1]);
        var nextAlnum = pos + 1 < s.Length && char.IsLetterOrDigit(s[pos + 1]);
        return !(prevAlnum && nextAlnum);
    }

    private static int IndexOfUnescaped(string s, string marker, int from)
    {
        for (var i = s.IndexOf(marker, from, StringComparison.Ordinal); i >= 0;
             i = s.IndexOf(marker, i + 1, StringComparison.Ordinal))
        {
            if (i == 0 || s[i - 1] != '\\') return i;
        }
        return -1;
    }

    // ====================== вход: HTML-сущности и теги ======================

    /// <summary>
    /// Однократно (до устойчивости) декодирует HTML-сущности входа: LLM нередко присылает
    /// уже экранированный &amp;lt;b&amp;gt;/&amp;amp; — без декода они уехали бы в Telegram как
    /// литерал "&lt;b&gt;". Декод ДО парсинга восстанавливает и теги, и литералы.
    /// </summary>
    private static string DecodeEntities(string text)
    {
        if (text.IndexOf('&') < 0) return text;
        var prev = text;
        for (var pass = 0; pass < 3; pass++)
        {
            var decoded = WebUtility.HtmlDecode(prev);
            if (decoded == prev) break;
            prev = decoded;
        }
        return prev;
    }

    /// <summary>Символ сразу после имени тега: пробел, '/' или '&gt;'.</summary>
    private static bool AfterTagName(string s, int pos)
        => pos >= s.Length || s[pos] is ' ' or '\t' or '/' or '>';

    /// <summary>Позиция '&lt;tag' или '&lt;/tag' начиная с from (case-insensitive), -1 если нет.</summary>
    private static int IndexOfTag(string s, int from, string needle)
    {
        for (var i = s.IndexOf('<', from); i >= 0; i = s.IndexOf('<', i + 1))
        {
            var start = i + 1;
            if (s.AsSpan(start).StartsWith(needle, StringComparison.OrdinalIgnoreCase)
                && AfterTagName(s, start + needle.Length))
                return i;
        }
        return -1;
    }

    /// <summary>
    /// Закрывающий '&lt;/tag&gt;' для тега, открытого в позиции from; вложенные одноимённые
    /// теги учитываются по глубине. Возвращает индекс символа '&lt;' закрывающего тега или -1.
    /// </summary>
    private static int FindTagClose(string s, string tag, int from)
    {
        var open = "<" + tag;
        var close = "/" + tag;
        var depth = 1;
        for (var p = from; p < s.Length;)
        {
            var oc = IndexOfTag(s, p, open);
            var cc = IndexOfTag(s, p, close);
            if (cc < 0) return -1;
            if (oc >= 0 && oc < cc) { depth++; p = oc + 1; continue; }
            if (--depth == 0) return cc;
            p = cc + 1;
        }
        return -1;
    }

    /// <summary>Первое значение атрибута href="..." / href='...' внутри тега &lt;a&gt;.</summary>
    private static string? ExtractHref(string inside)
    {
        var idx = inside.IndexOf("href", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var p = idx + 4;
        while (p < inside.Length && inside[p] == ' ') p++;
        if (p >= inside.Length || inside[p] != '=') return null;
        p++;
        while (p < inside.Length && inside[p] == ' ') p++;
        if (p >= inside.Length) return null;
        if (inside[p] is '"' or '\'')
        {
            var q = inside[p];
            var e = inside.IndexOf(q, p + 1);
            return e > p ? inside[(p + 1)..e] : null;
        }
        var sp = p;
        while (sp < inside.Length && inside[sp] is not (' ' or '\t' or '/' or '>')) sp++;
        return sp > p ? inside[p..sp] : null;
    }

    /// <summary>Обёртка &lt;pre&gt;&lt;code&gt;...&lt;/code&gt;&lt;/pre&gt; → голое содержимое.</summary>
    private static string UnwrapPreCode(string inner)
    {
        var s = inner.Trim();
        if (s.StartsWith("<code", StringComparison.OrdinalIgnoreCase)
            && s.EndsWith("</code>", StringComparison.OrdinalIgnoreCase))
        {
            var gt = s.IndexOf('>');
            if (gt >= 0) s = s[(gt + 1)..^7];
        }
        return s;
    }

    /// <summary>
    /// Парсит тег Telegram HTML начиная с pos: &lt;b&gt;/&lt;i&gt;/&lt;u&gt;/&lt;s&gt; (+ strong/em/ins/del/strike),
    /// &lt;tg-spoiler&gt;, &lt;code&gt;, &lt;pre&gt;, &lt;a href="..."&gt;, &lt;br&gt;. Всё прочее
    /// (&lt;table&gt;, &lt;div&gt;, одиночный '&lt;') отклоняется → попадёт в литерал и экранируется.
    /// </summary>
    private static bool TryParseHtmlInline(string text, int pos, out Inline inline, out int consumed)
    {
        inline = null!;
        consumed = 0;
        var gt = text.IndexOf('>', pos + 1);
        if (gt < 0) return false;
        var inside = text[(pos + 1)..gt];
        var nameLen = 0;
        while (nameLen < inside.Length && (char.IsLetterOrDigit(inside[nameLen]) || inside[nameLen] == '-'))
            nameLen++;
        if (nameLen == 0) return false;
        var tag = inside[..nameLen].ToLowerInvariant();
        var rest = inside[nameLen..];
        var selfClose = rest.TrimEnd().EndsWith("/", StringComparison.Ordinal);

        if (tag == "br")
        {
            inline = new TextInline("\n");
            consumed = gt + 1 - pos;
            return true;
        }

        if (tag is "code" or "pre")
        {
            if (rest.TrimStart().Length > 0 && !selfClose) return false; // атрибуты у pre/code не читаем
            var end = FindTagClose(text, tag, gt + 1);
            if (end < 0) return false;
            var closeEnd = text.IndexOf('>', end);
            if (closeEnd < 0) return false;
            var content = text[(gt + 1)..end];
            if (tag == "pre") content = UnwrapPreCode(content);
            inline = tag == "pre" ? new PreInline(content.Trim('\n')) : new CodeInline(content);
            consumed = closeEnd + 1 - pos;
            return true;
        }

        if (tag is "b" or "i" or "u" or "s" or "strong" or "em" or "ins" or "del" or "strike" or "tg-spoiler")
        {
            if (rest.TrimStart().Length > 0 && !selfClose) return false;
            var end = FindTagClose(text, tag, gt + 1);
            if (end < 0) return false;
            var closeEnd = text.IndexOf('>', end);
            if (closeEnd < 0) return false;
            inline = new SpanInline(MapSpanKind(tag), ParseInlines(text[(gt + 1)..end]));
            consumed = closeEnd + 1 - pos;
            return true;
        }

        if (tag == "a")
        {
            var href = ExtractHref(rest);
            if (href is null || !IsSafeUrl(href)) return false;
            var end = FindTagClose(text, "a", gt + 1);
            if (end < 0) return false;
            var closeEnd = text.IndexOf('>', end);
            if (closeEnd < 0) return false;
            var label = new StringBuilder();
            InlinesToPlain(ParseInlines(text[(gt + 1)..end]), label);
            inline = new LinkInline(label.ToString(), href);
            consumed = closeEnd + 1 - pos;
            return true;
        }

        return false;
    }

    private static string MapSpanKind(string tag) => tag switch
    {
        "b" or "strong" => "b",
        "i" or "em" => "i",
        "u" or "ins" => "u",
        "s" or "strike" or "del" => "s",
        _ => "spoiler",
    };

    // ============================ таблицы ============================

    /// <summary>Разбивает строку `| a | b |` на ячейки (\| — литерал, не разделитель).</summary>
    private static string[] SplitTableRow(string line)
    {
        var s = line.Trim();
        if (s.StartsWith('|')) s = s[1..];
        if (s.EndsWith('|') && !s.EndsWith("\\|", StringComparison.Ordinal)) s = s[..^1];
        var cells = new List<string>();
        var cur = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\\' && i + 1 < s.Length && s[i + 1] == '|')
            {
                cur.Append('|');
                i++;
                continue;
            }
            if (c == '|') { cells.Add(cur.ToString().Trim()); cur.Clear(); continue; }
            cur.Append(c);
        }
        cells.Add(cur.ToString().Trim());
        return cells.ToArray();
    }

    /// <summary>Выравнивание колонок по строке `|---|---:|:---:|`: 0=left, 1=right, 2=center.</summary>
    private static int[] ParseTableAligns(string[] separatorCells)
    {
        var aligns = new int[separatorCells.Length];
        for (var i = 0; i < separatorCells.Length; i++)
        {
            var c = separatorCells[i].Trim();
            if (c.Length == 0) { aligns[i] = 0; continue; }
            var left = c[0] == ':';
            var right = c[^1] == ':';
            aligns[i] = left && right ? 2 : right ? 1 : 0;
        }
        return aligns;
    }

    /// <summary>Чистый текст ячейки: инлайн-разметка/теги снимаются, переносы → пробелы.</summary>
    private static string InlineText(List<Inline> nodes)
    {
        var sb = new StringBuilder();
        InlinesToPlain(nodes, sb);
        return sb.ToString().Replace('\n', ' ').Trim();
    }

    /// <summary>Экранная ширина строки в моноширинных колонках (CJK/emoji = 2).</summary>
    private static int DisplayWidth(string s)
    {
        var w = 0;
        foreach (var r in s.EnumerateRunes())
        {
            if (r.Value is 0x200D or 0xFE0F || (r.Value >= 0x0300 && r.Value <= 0x036F)) continue;
            w += IsWide(r.Value) ? 2 : 1;
        }
        return w;
    }

    private static bool IsWide(int v) => v switch
    {
        >= 0x1100 and <= 0x115F => true,   // Hangul Jamo
        >= 0x2E80 and <= 0xA4CF => true,   // CJK
        >= 0xAC00 and <= 0xD7A3 => true,   // Hangul syllables
        >= 0xF900 and <= 0xFAFF => true,   // CJK compat
        >= 0xFE30 and <= 0xFE6F => true,   // CJK forms
        >= 0xFF00 and <= 0xFF60 => true,   // Fullwidth
        >= 0xFFE0 and <= 0xFFE6 => true,
        >= 0x1F300 and <= 0x1FAFF => true, // emoji
        >= 0x20000 and <= 0x3FFFD => true, // CJK ext
        _ => false,
    };

    /// <summary>Обрезает строку до maxWidth моноширинных колонок с «…».</summary>
    private static string TruncateToWidth(string s, int maxWidth)
    {
        if (DisplayWidth(s) <= maxWidth) return s;
        var sb = new StringBuilder(s.Length);
        var w = 0;
        foreach (var r in s.EnumerateRunes())
        {
            var rw = IsWide(r.Value) ? 2 : 1;
            if (w + rw > maxWidth - 1) break;
            sb.Append(r);
            w += rw;
        }
        sb.Append('…');
        return sb.ToString();
    }

    /// <summary>Ячейки таблицы → чистый текст (Markdown/теги сняты) с капом ширины.</summary>
    private static List<string[]> CellsToText(TableBlock t)
    {
        var cols = t.Aligns.Length;
        var rows = new List<string[]>(t.Rows.Count);
        foreach (var row in t.Rows)
        {
            var cells = new string[cols];
            for (var i = 0; i < cols; i++)
            {
                var raw = i < row.Length ? row[i] : "";
                cells[i] = TruncateToWidth(InlineText(ParseInlines(raw)), MaxTableCellWidth);
            }
            rows.Add(cells);
        }
        return rows;
    }

    private static string PadCell(string text, int width, int align)
    {
        var pad = width - DisplayWidth(text);
        if (pad <= 0) return text;
        return align switch
        {
            1 => new string(' ', pad) + text,
            2 => new string(' ', pad / 2) + text + new string(' ', pad - pad / 2),
            _ => text + new string(' ', pad),
        };
    }

    private static string BoxLine(int[] widths, char left, char mid, char right)
    {
        var sb = new StringBuilder();
        sb.Append(left);
        for (var i = 0; i < widths.Length; i++)
        {
            sb.Append('─', widths[i] + 2);
            sb.Append(i < widths.Length - 1 ? mid : right);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Выровненная по колонкам Unicode-таблица с рамкой для &lt;pre&gt;/```/plain:
    /// ┌─┬─┐ │ … │ ├─┼─┤ │ … │ └─┴─┘. Ячейки — чистый текст с капом MaxTableCellWidth.
    /// </summary>
    private static List<string> BuildTableLines(TableBlock t)
    {
        var rows = CellsToText(t);
        var cols = t.Aligns.Length;
        var widths = new int[cols];
        for (var i = 0; i < cols; i++)
        {
            var w = 3;
            foreach (var r in rows)
                w = Math.Max(w, DisplayWidth(r[i]));
            widths[i] = Math.Min(w, MaxTableCellWidth);
        }

        var lines = new List<string> { BoxLine(widths, '┌', '┬', '┐') };
        for (var ri = 0; ri < rows.Count; ri++)
        {
            var sb = new StringBuilder();
            sb.Append('│');
            for (var i = 0; i < cols; i++)
            {
                sb.Append(' ');
                sb.Append(PadCell(rows[ri][i], widths[i], ri == 0 ? 2 : t.Aligns[i]));
                sb.Append(" │");
            }
            lines.Add(sb.ToString());
            if (ri == 0) lines.Add(BoxLine(widths, '├', '┼', '┤'));
        }
        lines.Add(BoxLine(widths, '└', '┴', '┘'));
        return lines;
    }

    // ============================ виджет sendWidget ============================

    /// <summary>Компактный HTML виджета: CSS + блоки; таблицы — настоящие &lt;table&gt;.</summary>
    private static string BuildWidgetHtml(string markdown)
    {
        var sb = new StringBuilder(markdown.Length + 384);
        sb.Append("<style>");
        sb.Append("body{font-family:system-ui,-apple-system,sans-serif;font-size:13px;line-height:1.35;color:#000;background:#fff;margin:0;padding:6px}");
        sb.Append("table{border-collapse:collapse;margin:6px 0;font-size:12px}");
        sb.Append("th,td{border:1px solid #8a8a8a;padding:3px 8px;text-align:left}");
        sb.Append("th{background:#efefef;font-weight:600}");
        sb.Append("pre,code{font-family:ui-monospace,Consolas,monospace;font-size:12px}");
        sb.Append("pre{background:#f4f4f4;padding:6px;border-radius:4px;white-space:pre-wrap;margin:4px 0}");
        sb.Append("p{margin:4px 0}blockquote{margin:4px 0;padding-left:8px;border-left:3px solid #bbb;color:#444}");
        sb.Append("ul{margin:4px 0;padding-left:18px}.sp{color:#777;font-style:italic}");
        sb.Append("</style>");
        foreach (var b in ParseBlocks(markdown))
        {
            switch (b)
            {
                case ParaBlock p:
                    sb.Append("<p>");
                    InlinesToWidgetHtml(p.Inlines, sb);
                    sb.Append("</p>");
                    break;
                case HeadingBlock h:
                    sb.Append("<p><b>");
                    InlinesToWidgetHtml(h.Inlines, sb);
                    sb.Append("</b></p>");
                    break;
                case CodeBlock c:
                    sb.Append("<pre>");
                    sb.Append(EscapeHtml(c.Code));
                    sb.Append("</pre>");
                    break;
                case QuoteBlock q:
                    sb.Append("<blockquote>");
                    InlinesToWidgetHtml(q.Inlines, sb);
                    sb.Append("</blockquote>");
                    break;
                case ListBlock l:
                    sb.Append("<ul>");
                    foreach (var item in l.Items)
                    {
                        sb.Append("<li>");
                        InlinesToWidgetHtml(item, sb);
                        sb.Append("</li>");
                    }
                    sb.Append("</ul>");
                    break;
                case TableBlock t:
                    WidgetTableToHtml(t, sb);
                    break;
                case HrBlock:
                    sb.Append("<hr>");
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Таблица → настоящая &lt;table&gt;&lt;tr&gt;&lt;th/td&gt; для виджета.</summary>
    private static void WidgetTableToHtml(TableBlock t, StringBuilder sb)
    {
        var cols = t.Aligns.Length;
        sb.Append("<table>");
        for (var ri = 0; ri < t.Rows.Count; ri++)
        {
            var row = t.Rows[ri];
            sb.Append("<tr>");
            var tag = ri == 0 ? "th" : "td";
            for (var i = 0; i < cols; i++)
            {
                var raw = i < row.Length ? row[i] : "";
                sb.Append('<').Append(tag).Append('>');
                InlinesToWidgetHtml(ParseInlines(raw), sb);
                sb.Append("</").Append(tag).Append('>');
            }
            sb.Append("</tr>");
        }
        sb.Append("</table>");
    }

    /// <summary>Инлайны → обычный HTML виджета (spoiler → .sp, остальное — нативные теги).</summary>
    private static void InlinesToWidgetHtml(List<Inline> nodes, StringBuilder sb)
    {
        foreach (var n in nodes)
        {
            switch (n)
            {
                case TextInline t:
                    sb.Append(EscapeHtml(t.Text));
                    break;
                case CodeInline c:
                    sb.Append("<code>").Append(EscapeHtml(c.Code)).Append("</code>");
                    break;
                case PreInline p:
                    sb.Append("<pre>").Append(EscapeHtml(p.Code)).Append("</pre>");
                    break;
                case LinkInline l:
                    sb.Append("<a href=\"").Append(EscapeHtmlAttr(l.Url)).Append("\">")
                        .Append(EscapeHtml(l.Text)).Append("</a>");
                    break;
                case SpanInline s:
                    var (open, close) = s.Kind switch
                    {
                        "b" => ("<b>", "</b>"),
                        "i" => ("<i>", "</i>"),
                        "s" => ("<s>", "</s>"),
                        "u" => ("<u>", "</u>"),
                        _ => ("<span class=\"sp\">", "</span>"),
                    };
                    sb.Append(open);
                    InlinesToWidgetHtml(s.Children, sb);
                    sb.Append(close);
                    break;
            }
        }
    }

    // ============================ эмиттеры ============================

    private static void InlinesToHtml(List<Inline> nodes, StringBuilder sb)
    {
        foreach (var n in nodes)
        {
            switch (n)
            {
                case TextInline t:
                    sb.Append(EscapeHtml(t.Text));
                    break;
                case CodeInline c:
                    sb.Append("<code>").Append(EscapeHtml(c.Code)).Append("</code>");
                    break;
                case PreInline p:
                    sb.Append("<pre>").Append(EscapeHtml(p.Code)).Append("</pre>");
                    break;
                case LinkInline l:
                    sb.Append("<a href=\"").Append(EscapeHtmlAttr(l.Url)).Append("\">")
                        .Append(EscapeHtml(l.Text)).Append("</a>");
                    break;
                case SpanInline s:
                    var (open, close) = s.Kind switch
                    {
                        "b" => ("<b>", "</b>"),
                        "i" => ("<i>", "</i>"),
                        "s" => ("<s>", "</s>"),
                        "u" => ("<u>", "</u>"),
                        _ => ("<tg-spoiler>", "</tg-spoiler>"),
                    };
                    sb.Append(open);
                    InlinesToHtml(s.Children, sb);
                    sb.Append(close);
                    break;
            }
        }
    }

    private static void InlinesToV2(List<Inline> nodes, StringBuilder sb)
    {
        foreach (var n in nodes)
        {
            switch (n)
            {
                case TextInline t:
                    sb.Append(EscapeV2(t.Text));
                    break;
                case CodeInline c:
                    sb.Append('`').Append(EscapeV2Code(c.Code)).Append('`');
                    break;
                case PreInline p:
                    sb.Append("```\n").Append(EscapeV2Code(p.Code)).Append("\n```");
                    break;
                case LinkInline l:
                    sb.Append('[').Append(EscapeV2(StripMarkup(l.Text))).Append("](")
                        .Append(EscapeV2Url(l.Url)).Append(')');
                    break;
                case SpanInline s:
                    var marker = s.Kind switch
                    {
                        "b" => "*",
                        "i" => "_",
                        "s" => "~",
                        "u" => "__",
                        _ => "||",
                    };
                    sb.Append(marker);
                    InlinesToV2(s.Children, sb);
                    sb.Append(marker);
                    break;
            }
        }
    }

    private static void InlinesToPlain(List<Inline> nodes, StringBuilder sb)
    {
        foreach (var n in nodes)
        {
            switch (n)
            {
                case TextInline t:
                    sb.Append(t.Text);
                    break;
                case CodeInline c:
                    sb.Append(c.Code);
                    break;
                case PreInline p:
                    sb.Append(p.Code);
                    break;
                case LinkInline l:
                    sb.Append(l.Text);
                    if (l.Text != l.Url) sb.Append(" (").Append(l.Url).Append(')');
                    break;
                case SpanInline s:
                    InlinesToPlain(s.Children, sb);
                    break;
            }
        }
    }

    /// <summary>Убирает markdown-маркеры из текста (для V2-ссылок, где внутри [] нельзя сущности).</summary>
    private static string StripMarkup(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var i in ParseInlines(text)) InlinesToPlain(new List<Inline> { i }, sb);
        return sb.ToString();
    }

    private static string EscapeHtml(string text)
    {
        var sb = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private static string EscapeHtmlAttr(string text)
    {
        var sb = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private static string EscapeV2(string text)
    {
        var sb = new StringBuilder(text.Length + 16);
        foreach (var c in text)
        {
            if (V2Specials.IndexOf(c) >= 0) sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Внутри pre/code экранируются только `\` и '`'.</summary>
    private static string EscapeV2Code(string text)
    {
        var sb = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            if (c is '\\' or '`') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Внутри URL ссылки экранируются только `\` и ')'.</summary>
    private static string EscapeV2Url(string url)
    {
        var sb = new StringBuilder(url.Length + 4);
        foreach (var c in url)
        {
            if (c is '\\' or ')') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }
}
