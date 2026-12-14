using System.Text;
using System.Text.RegularExpressions;

namespace BrainstormBuddy.Voice.Local;

/// <summary>
/// Готовит фрагмент ответа LLM к озвучке локальным TTS (Этап 2, §3.2):
/// убирает код-фенсы, таблицы, заголовки, маркеры списков и цитат, сырые URL,
/// HTML/служебные теги (DSML-блоки, &lt;|im_end|&gt;, tool-маячки, «Assistant:»),
/// эмодзи и markdown-акценты, схлопывает пробелы. В отличие от
/// <c>Tools.VoiceSpeechSanitizer.ToSpokenBrief</c> текст НЕ обрезается до брифа:
/// фраза уходит в TTS целиком. К чату этот класс отношения не имеет — исходный
/// текст ответа для отображения остаётся нетронутым.
/// </summary>
public sealed class VoiceSpeechSanitizer : IVoiceSpeechSanitizer
{
    private static readonly Regex s_url = new(
        @"https?://\S+|www\.\S+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_inlineCode = new(
        @"`([^`]*)`",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_image = new(
        @"!\[[^\]]*\]\([^)]*\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_link = new(
        @"\[([^\]]*)\]\([^)]*\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_heading = new(
        @"^\s{0,3}#{1,6}\s*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_quote = new(
        @"^\s{0,3}>{1,2}\s?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_bullet = new(
        @"^\s*(?:[-*+]|\d{1,3}[.)])\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_ruleOrTableDivider = new(
        @"^[\s\-*:_|]{3,}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_htmlTag = new(
        @"</?[a-zA-Z][^>]*>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Акценты markdown: звёздочки, тильды и подчёркивания снимаем только когда
    // они стоят на краях «слова» (иначе выражения 2*3, имена snake_case и
    // идентификаторы v4_ru.pt теряли бы символы, а слова слипались бы).
    private static readonly Regex s_emphasis = new(
        @"(?<![\w*])\*{1,3}([^*\n]+?)\*{1,3}(?![\w*])|(?<![\w])_{1,3}([^_\n]+?)_{1,3}(?![\w])|(?<![\w~])~~([^~\n]+?)~~(?![\w~])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Цельный DSML/tool-блок служебной разметки (протечка в content).
    private static readonly Regex s_dsmlBlock = new(
        @"<\s*[|｜]\s*dsml[^>]*>.*?<\s*[|｜]\s*/\s*dsml\s*[|｜]\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Строка-маячок служебной разметки генеративных моделей (протечка в content):
    // <|im_end|>, <|endoftext|>, [INST], строка из одного «Assistant:».
    private static readonly Regex s_serviceMarkerLine = new(
        @"^\s*(?:</?[|｜][^>]*>|\[(?:/?INST|/?SYSTEM)\]|(?:assistant|system|user|tool)\s*[:：])\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Те же маячки внутри строки — вырезаем сам маркер, текст оставляем.
    private static readonly Regex s_serviceMarkerInline = new(
        @"</?[|｜][^>]*>|\[(?:/?INST|/?SYSTEM)\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Ролевая приставка «Assistant: …» в начале строки — типичная протечка
    // генеративной разметки; в обычной речи фраза ролью не начинается.
    private static readonly Regex s_rolePrefix = new(
        @"^\s*(?:assistant|system|user|tool)\s*[:：]\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Протёкший JSON tool-вызова строкой («{"tool_call": ...}», «{"name": ...}»):
    // в естественной речи строка не начинается с фигурной скобки.
    private static readonly Regex s_jsonishLine = new(
        @"^\s*\{",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_multiSpace = new(
        @"\s{2,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Эмодзи и пиктограммы: TTS их всё равно не читает, а в потоке они рвут слово.
    // Вне-BMP — суррогатными парами (\Uxxxx в .NET Regex не поддерживается).
    private static readonly Regex s_emoji = new(
        @"[\uFE0F\u2190-\u2BFF\u2600-\u27BF]|[\uD800-\uDBFF][\uDC00-\uDFFF]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <inheritdoc />
    public string SanitizeForTts(string rawText) => Sanitize(rawText, false);

    internal static string Sanitize(string rawText, bool preserveStress)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return string.Empty;

        var sb = new StringBuilder(rawText.Length);
        var inFence = false;

        // Многострочные DSML/tool-блоки снимаем ДО построчного разбора:
        // на одной строке регекс блока не сработает, и внутренность протечёт в речь.
        rawText = s_dsmlBlock.Replace(rawText, " ");

        foreach (var rawLine in rawText.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;

            if (trimmed.StartsWith("```", StringComparison.Ordinal) ||
                trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence)
                continue;

            // Таблицы, горизонтальные линии, строки-маячки и голый JSON в голосе не читаем.
            if (trimmed[0] == '|' || s_ruleOrTableDivider.IsMatch(trimmed) ||
                s_serviceMarkerLine.IsMatch(trimmed) || s_jsonishLine.IsMatch(trimmed))
                continue;

            line = s_dsmlBlock.Replace(line, " ");
            line = s_serviceMarkerInline.Replace(line, " ");
            line = s_rolePrefix.Replace(line, string.Empty);
            line = s_heading.Replace(line, string.Empty);
            line = s_quote.Replace(line, string.Empty);
            line = s_bullet.Replace(line, string.Empty);
            line = s_image.Replace(line, string.Empty);
            line = s_link.Replace(line, "$1");
            line = s_url.Replace(line, string.Empty);
            line = s_inlineCode.Replace(line, "$1");
            line = s_htmlTag.Replace(line, " ");
            line = s_emphasis.Replace(line, m => preserveStress && Tts.SileroV56Text.HasProsodyMarkup(m.Value) ? m.Value
                : m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);
            line = s_emoji.Replace(line, " ");

            var cleaned = s_multiSpace.Replace(line, " ").Trim();
            if (cleaned.Length == 0)
                continue;

            if (sb.Length > 0)
                sb.Append(' ');
            sb.Append(cleaned);
        }

        return sb.ToString();
    }
}
