using System.Globalization;
using BrainstormBuddy.Markdown;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace BrainstormBuddy.Karaoke;

[Flags]
public enum KaraokeTextStyle { Plain = 0, Bold = 1, Italic = 2, Strike = 4, Code = 8 }

public readonly record struct KaraokeTextRun(string Text, KaraokeTextStyle Style);

/// <summary>Projects the shared Markdown AST into inert text runs for the compact teleprompter.</summary>
public static class KaraokeMarkdown
{
    /// <returns><see langword="null"/> for unchanged plain text, an empty list for non-visible markup.</returns>
    public static IReadOnlyList<KaraokeTextRun>? Format(string text)
    {
        var document = MarkdownSupport.Parse(text);
        if (!MarkdownSupport.ContainsMarkup(document)) return null;

        var runs = new List<KaraokeTextRun>();
        AppendBlocks(document, runs);
        return runs;
    }

    /// <summary>Remove known echoed role labels, not arbitrary leading brackets or Markdown links.</summary>
    public static string PrepareAnswer(string? text)
    {
        if (text == null) return string.Empty;
        var remainder = text.AsSpan();
        bool stripped = false;
        while (true)
        {
            var start = remainder.TrimStart();
            if (start.IsEmpty || start[0] != '[') break;
            int close = start.IndexOf(']');
            if (close < 0 || !IsRoleLabel(start[1..close])) break;
            var after = start[(close + 1)..];
            // '(' and '[' are Markdown link continuations, not separators after a role label.
            if (!after.IsEmpty && !char.IsWhiteSpace(after[0])) break;
            // A matching reference definition can also turn a bare [label]
            // into a link. Indented code may start with those same characters.
            if (start.Length != remainder.Length || after.IndexOf('[') >= 0)
            {
                var document = MarkdownSupport.Parse(remainder.ToString());
                var leadingBlock = document.OfType<LeafBlock>().FirstOrDefault();
                if (leadingBlock is CodeBlock || leadingBlock?.Inline?.FirstChild is LinkInline) break;
            }
            remainder = after.TrimStart(" \t".AsSpan());
            // When the label is on its own line, keep indentation on the next line (code).
            if (remainder.StartsWith("\r\n", StringComparison.Ordinal)) remainder = remainder[2..];
            else if (!remainder.IsEmpty && remainder[0] is '\r' or '\n') remainder = remainder[1..];
            stripped = true;
        }
        return stripped ? remainder.ToString() : text;
    }

    private static bool IsRoleLabel(ReadOnlySpan<char> label) => label is
        "secret" or "screen" or "Динамик" or "Микрофон" or "Speaker" or "You" or "Microphone"
        || (label.Length == 2 && label[0] == 'S' && label[1] is >= '0' and <= '9');

    private static void AppendBlocks(ContainerBlock container, List<KaraokeTextRun> runs,
        KaraokeTextStyle style = KaraokeTextStyle.Plain, int listDepth = 0)
    {
        int start = runs.Count;
        foreach (var block in container)
        {
            int before = runs.Count;
            if (before > start) Add(runs, "\n", style);
            int afterSeparator = runs.Count;
            AppendBlock(block, runs, style, listDepth);
            if (afterSeparator == runs.Count && before != afterSeparator)
                runs.RemoveAt(before); // skipped HTML or another invisible block
        }
    }

    private static void AppendBlock(Block block, List<KaraokeTextRun> runs, KaraokeTextStyle style, int listDepth)
    {
        switch (block)
        {
            case HtmlBlock:
                break;
            case HeadingBlock heading:
                AppendInlines(heading.Inline, runs, style | KaraokeTextStyle.Bold);
                break;
            case CodeBlock code:
                bool first = true;
                foreach (var line in code.Lines)
                {
                    if (!first) Add(runs, "\n", style);
                    first = false;
                    Add(runs, line?.ToString() ?? string.Empty, style | KaraokeTextStyle.Code);
                }
                break;
            case ThematicBreakBlock:
                Add(runs, "────", style);
                break;
            case ListBlock list:
                AppendList(list, runs, style, listDepth);
                break;
            case QuoteBlock quote:
                int before = runs.Count;
                AppendBlocks(quote, runs, style | KaraokeTextStyle.Italic, listDepth);
                if (runs.Count > before) runs.Insert(before, new KaraokeTextRun("│ ", style));
                break;
            case Table table:
                AppendTable(table, runs, style);
                break;
            case LeafBlock leaf:
                AppendInlines(leaf.Inline, runs, style);
                break;
            case ContainerBlock nested:
                AppendBlocks(nested, runs, style, listDepth);
                break;
        }
    }

    private static void AppendList(ListBlock list, List<KaraokeTextRun> runs, KaraokeTextStyle style, int depth)
    {
        int n = int.TryParse(list.OrderedStart, NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            ? start : 1;
        int listStart = runs.Count;
        var indent = depth > 0 ? new string(' ', depth * 2) : string.Empty;
        foreach (var block in list)
        {
            if (block is not ListItemBlock item) continue;
            int before = runs.Count;
            if (before > listStart) Add(runs, "\n", style);
            int contentStart = runs.Count;
            AppendBlocks(item, runs, style, depth + 1);
            if (runs.Count == contentStart)
            {
                if (before != contentStart) runs.RemoveAt(before);
            }
            else
            {
                string marker = list.IsOrdered ? n.ToString(CultureInfo.InvariantCulture) + ". " : "• ";
                runs.Insert(contentStart, new KaraokeTextRun(indent + marker, style));
            }
            n++;
        }
    }

    private static void AppendTable(Table table, List<KaraokeTextRun> runs, KaraokeTextStyle style)
    {
        bool firstRow = true;
        foreach (var block in table)
        {
            if (block is not TableRow row) continue;
            if (!firstRow) Add(runs, "\n", style);
            firstRow = false;
            bool firstCell = true;
            var cellStyle = row.IsHeader ? style | KaraokeTextStyle.Bold : style;
            foreach (var child in row)
            {
                if (child is not TableCell cell) continue;
                if (!firstCell) Add(runs, "  │  ", style);
                firstCell = false;
                AppendBlocks(cell, runs, cellStyle);
            }
        }
    }

    private static void AppendInlines(ContainerInline? container, List<KaraokeTextRun> runs, KaraokeTextStyle style)
    {
        if (container == null) return;
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    Add(runs, literal.Content.ToString(), style);
                    break;
                case HtmlEntityInline entity:
                    Add(runs, entity.Transcoded.ToString(), style);
                    break;
                case HtmlInline:
                    break;
                case LineBreakInline:
                    Add(runs, "\n", style);
                    break;
                case CodeInline code:
                    Add(runs, code.Content, style | KaraokeTextStyle.Code);
                    break;
                case EmphasisInline emphasis:
                    var emphasisStyle = emphasis.DelimiterChar == '~' ? KaraokeTextStyle.Strike
                        : emphasis.DelimiterCount >= 2 ? KaraokeTextStyle.Bold : KaraokeTextStyle.Italic;
                    AppendInlines(emphasis, runs, style | emphasisStyle);
                    break;
                case AutolinkInline autolink:
                    Add(runs, autolink.Url, style);
                    break;
                case PipeTableDelimiterInline:
                    Add(runs, "|", style);
                    break;
                case ContainerInline nested:
                    // Link labels and image alt text render like other text. Never use the destination.
                    AppendInlines(nested, runs, style);
                    break;
            }
        }
    }

    private static void Add(List<KaraokeTextRun> runs, string text, KaraokeTextStyle style)
    {
        if (text.Length > 0) runs.Add(new KaraokeTextRun(text, style));
    }
}
