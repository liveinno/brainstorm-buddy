using System.Text;
using System.Text.RegularExpressions;

namespace BrainstormBuddy.Voice.Tts;

internal static class SileroV56Text
{
    // The order is checked against acoustic.json from the SHA-pinned model.
    internal const string Symbols = "_~|!+,-.:;?абвгдежзийклмнопрстуфхцчшщъыьэюяё–… ";
    internal const string Vowels = "аоуыэиеяёю";
    internal const int MaxSegmentChars = 150;
    private const string Punctuation = "!,-.:;?–…";
    private const string SentenceEnd = ".!?…";

    // The model interprets *word* as focus and **word** as emphasis. Markdown
    // spanning several words and malformed/escaped delimiters are not prosody.
    private static readonly Regex MarkedWord = new(@"(?<![\w*\\])(\*{1,2})([а-яё+\-‑]+[,.!?…:;]*)\1(?![\w*])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Words = new(@"[а-яёa-z]+", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Tag = new(@"[,\s]+(правда|верно|да|не\s+так\s+ли|не\s+правда\s+ли|разве\s+не\s+так|ведь\s+так|ведь|а)\s*\?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly HashSet<string> QuestionWords = "кто кого кому кем ком что чего чему чем чём чё чо где куда откуда когда почему зачем как почём отчего насколько сколько скольких скольким сколькими какой какая какое какие какого каких какому каким какими каком какую чей чья чьё чье чьи чьего чьей чьих чьему чьим чьими чьём чьем чью который которая которое которые которого которой которых которому которым которыми котором которую каков какова каково каковы".Split().ToHashSet(StringComparer.Ordinal);
    private static readonly HashSet<string> Filler = "а ну и так вот слышь слушай скажите скажи пожалуйста вобще вообще типа короче".Split().ToHashSet(StringComparer.Ordinal);

    internal static bool HasProsodyMarkup(string text) => text.Contains('*') && MarkedWord.IsMatch(text);
    internal static string UnmarkProsody(string text) => MarkedWord.Replace(text, "$2");

    internal static IReadOnlyList<Segment> PrepareSegments(string? raw, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(raw)) return [];

        var expanded = SileroV56TextNumbers.Expand(raw);
        var text = new StringBuilder(expanded.Length);
        List<MarkedSpan>? marks = null;
        var at = 0;
        foreach (Match match in MarkedWord.Matches(expanded))
        {
            ct.ThrowIfCancellationRequested();
            AppendPlain(text, expanded.AsSpan(at, match.Index - at));
            var start = text.Length;
            AppendPlain(text, match.Groups[2].ValueSpan);
            if (text.Length != start)
                (marks ??= []).Add(new(start, text.Length, match.Groups[1].Length == 2));
            at = match.Index + match.Length;
        }
        AppendPlain(text, expanded.AsSpan(at));
        var plain = text.ToString();

        var segments = new List<Segment>();
        at = 0;
        var markIndex = 0;
        while (at < plain.Length)
        {
            ct.ThrowIfCancellationRequested();
            if (plain[at] == ' ') { at++; continue; }
            var end = SegmentEnd(plain, at);
            var segment = plain.AsSpan(at, end - at).TrimEnd();
            if (segment.ContainsAnyInRange('а', 'я') || segment.ContainsAnyInRange('А', 'Я') || segment.ContainsAny('ё', 'Ё'))
            {
                while (marks is not null && markIndex < marks.Count && marks[markIndex].End <= at) markIndex++;
                bool[]? focus = null;
                var emphasis = false;
                if (marks is not null && markIndex < marks.Count && marks[markIndex].Start < end)
                {
                    focus = new bool[segment.Count(' ') + 1];
                    for (int offset = 0, word = 0, m = markIndex; offset < segment.Length; word++)
                    {
                        var space = segment[offset..].IndexOf(' ');
                        var wordEnd = space < 0 ? segment.Length : offset + space;
                        while (m < marks.Count && marks[m].End <= at + offset) m++;
                        if (m < marks.Count && marks[m].Start < at + wordEnd)
                        {
                            focus[word] = true;
                            emphasis |= marks[m].Emphasis;
                        }
                        offset = wordEnd + 1;
                    }
                }
                var value = segment.ToString();
                segments.Add(new Segment(value, focus, emphasis, Classify(value)));
            }
            at = end;
        }
        return segments;
    }

    // Only matched stars disappear without a separator. Otherwise unsupported
    // symbols separate adjacent words instead of merging them into a new word.
    private static void AppendPlain(StringBuilder text, ReadOnlySpan<char> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            var ch = span[i] switch { '—' => '–', '‑' => '-', var c => c };
            if (ch == '+' && (i + 1 == span.Length || !Vowels.Contains(char.ToLowerInvariant(span[i + 1]))))
                continue; // stress is written before a vowel
            if (ch != ' ' && Symbols.AsSpan(3).Contains(char.ToLowerInvariant(ch)))
                text.Append(ch);
            else if (ch is not ('\'' or '"' or '«' or '»' or '‘' or '’' or '“' or '”' or '„') && text.Length > 0 && text[^1] != ' ')
                text.Append(' ');
        }
    }

    private static int SegmentEnd(string plain, int start)
    {
        var limit = start + Math.Min(MaxSegmentChars, plain.Length - start);
        var separator = -1;
        for (var i = start; i < limit; i++)
        {
            var c = plain[i];
            if (SentenceEnd.Contains(c) && (i + 1 == plain.Length || plain[i + 1] == ' '))
                return i + 1;
            if (c == ' ') separator = i + 1;
        }
        // Prefer a word boundary, with a hard cap for an unbroken token.
        return limit == plain.Length || separator < 0 ? limit : separator;
    }

    internal static AcousticInput Encode(Segment segment, string stressed)
    {
        var tokens = new long[stressed.Length + 2];
        var focus = new long[tokens.Length];
        tokens[0] = Symbols.IndexOf('|');
        tokens[^1] = Symbols.IndexOf('~');
        var word = 0;
        for (var i = 0; i < stressed.Length; i++)
        {
            var ch = stressed[i];
            var id = Symbols.IndexOf(ch);
            if (id < 3) throw new InvalidDataException("Недопустимый символ на выходе акцентора Silero 5.6.");
            tokens[i + 1] = id;
            if (ch == ' ') word++;
            else if (segment.WordFocus is { } marked && marked[word] && !Punctuation.Contains(ch))
                focus[i + 1] = 3;
        }
        // Align with the packaged place_tokens: mirror the first focus value on SOS, zero on EOS.
        focus[0] = focus[1];
        return new AcousticInput(stressed, tokens, focus, segment.BaseType, segment.Emphasis);
    }

    private static int Classify(string text)
    {
        var end = text.TrimEnd('.', '…');
        var question = end.TrimEnd('!');
        if (!question.EndsWith('?')) return end.EndsWith('!') ? 5 : 0;
        var normalized = question.ToLowerInvariant().Replace("+", "", StringComparison.Ordinal).Replace('ё', 'е');
        if (Tag.IsMatch(normalized)) return 4;
        var words = Words.Matches(normalized).Select(m => m.Value);
        if (words.Take(8).Where(w => !Filler.Contains(w)).Take(4).Any(QuestionWords.Contains)) return 1;
        return words.Contains("или", StringComparer.Ordinal) ? 3 : 2;
    }

    private readonly record struct MarkedSpan(int Start, int End, bool Emphasis);
    internal sealed record Segment(string Plain, bool[]? WordFocus, bool Emphasis, int BaseType);
    internal sealed record AcousticInput(string StressedText, long[] Tokens, long[] Focus, int BaseType, bool Emphasis)
    {
        internal int Type => BaseType + (Emphasis ? 6 : 0);
    }
}
