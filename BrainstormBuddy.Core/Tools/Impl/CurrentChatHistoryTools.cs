using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BrainstormBuddy.Context;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// BB-2.56: внутренний поиск по ПОЛНОМУ архиву текущего чата (#1..#N), включая
/// свёрнутые compaction-ом сообщения. Read-only, 0 LLM-токенов на сам поиск.
/// Ответ на вопрос «что было в самом начале» — без галлюцинаций «вижу всё».
/// </summary>
public sealed class ChatSearchCurrentTool : BuddyToolBase
{
    private readonly Func<MeetingContextManager?> _getMeetingContext;

    public ChatSearchCurrentTool(Func<MeetingContextManager?> getMeetingContext) : base(
        "chat.search_current", "chat_search_current",
        "Search ALL messages of the CURRENT chat (#1..#N), including compacted/folded early ones. " +
        "Returns hit list: absolute #index, time, role and a text snippet. Use before answering " +
        "questions about earlier discussion; cite with chat_read_messages for verbatim text.",
        BuddyToolGroup.MemoryMeetings, BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["query"] = Prop("string", "What to find: exact phrase or several keywords (case-insensitive)."),
            ["role"] = Prop("string", "Optional role filter: user | assistant | system | tool."),
            ["limit"] = Prop("integer", "Max hits to return (default 8, max 20)."),
            ["context_window"] = Prop("integer", "Snippet radius in chars around the hit (default 120, max 400)."),
        }, "query"))
        => _getMeetingContext = getMeetingContext ?? throw new ArgumentNullException(nameof(getMeetingContext));

    public override Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var query = GetString(arguments, "query");
        if (string.IsNullOrWhiteSpace(query))
            return Task.FromResult(InvalidArgs("query is required"));
        var role = GetString(arguments, "role")?.Trim().ToLowerInvariant();
        if (role is { Length: 0 }) role = null;
        var limit = Math.Clamp(GetInt(arguments, "limit") ?? 8, 1, 20);
        var window = Math.Clamp(GetInt(arguments, "context_window") ?? 120, 40, 400);

        var mgr = _getMeetingContext();
        if (mgr == null)
            return Task.FromResult(BuddyToolResult.Success(new JsonObject
            {
                ["status"] = "no_meeting",
                ["message"] = "Контекст встречи ещё не создан — текущего чата нет.",
            }));
        var entries = mgr.ArchiveSnapshot();
        var hits = CurrentChatHistorySearch.Search(entries, query!, role, limit, window);
        return Task.FromResult(BuddyToolResult.Success(new JsonObject
        {
            ["total_messages"] = mgr.TotalMessageCount,
            ["scanned_messages"] = entries.Count,
            ["not_loaded"] = mgr.ArchiveBaseIndex,
            ["query"] = query,
            ["hits"] = hits,
        }));
    }
}

/// <summary>
/// BB-2.56: дословное чтение сообщений текущего чата по абсолютным номерам
/// (1-based). «первое сообщение чата» = from_index=1, count=1.
/// </summary>
public sealed class ChatReadMessagesTool : BuddyToolBase
{
    private readonly Func<MeetingContextManager?> _getMeetingContext;

    public ChatReadMessagesTool(Func<MeetingContextManager?> getMeetingContext) : base(
        "chat.read_messages", "chat_read_messages",
        "Read VERBATIM messages of the current chat by absolute 1-based index " +
        "(e.g. from_index=1 count=3 returns the very first messages). Works for " +
        "compacted/out-of-window messages too — use it for exact quotes.",
        BuddyToolGroup.MemoryMeetings, BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["from_index"] = Prop("integer", "First message number to read (1-based, default 1)."),
            ["count"] = Prop("integer", "How many messages to read (default 5, max 20)."),
            ["max_chars_per_message"] = Prop("integer", "Per-message text cap (default 2000; longer text is marked [truncated])."),
        }))
        => _getMeetingContext = getMeetingContext ?? throw new ArgumentNullException(nameof(getMeetingContext));

    public override Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var from = Math.Max(1, GetInt(arguments, "from_index") ?? 1);
        var count = Math.Clamp(GetInt(arguments, "count") ?? 5, 1, 20);
        var maxChars = Math.Clamp(GetInt(arguments, "max_chars_per_message") ?? 2000, 50, 20000);

        var mgr = _getMeetingContext();
        if (mgr == null)
            return Task.FromResult(BuddyToolResult.Success(new JsonObject
            {
                ["status"] = "no_meeting",
                ["message"] = "Контекст встречи ещё не создан — текущего чата нет.",
            }));
        var total = mgr.TotalMessageCount;
        if (total == 0)
            return Task.FromResult(BuddyToolResult.Success(new JsonObject
            {
                ["total_messages"] = 0,
                ["messages"] = new JsonArray(),
                ["note"] = "Чат пуст — сообщений пока нет.",
            }));

        var entries = mgr.ArchiveRange(from, count);
        var items = new JsonArray();
        foreach (var e in entries)
        {
            var text = e.Content;
            var truncated = text.Length > maxChars;
            if (truncated) text = text[..maxChars] + " [truncated]";
            var node = new JsonObject
            {
                ["index"] = e.Index,
                ["time"] = CurrentChatHistorySearch.FormatTime(e.TimestampUnixMs ?? 0),
                ["role"] = e.Role,
                ["text"] = text,
                ["has_attachments"] = e.HasAttachments,
            };
            if (e.AttachmentNames.Length > 0)
                node["attachments"] = new JsonArray(
                    e.AttachmentNames.Select(n => (JsonNode)JsonValue.Create(n)).ToArray());
            items.Add(node);
        }
        var result = new JsonObject
        {
            ["total_messages"] = total,
            ["from_index"] = from,
            ["returned"] = entries.Count,
            ["messages"] = items,
        };
        if (from <= mgr.ArchiveBaseIndex)
            result["note"] = $"Сообщения #1..#{mgr.ArchiveBaseIndex} не загружены в память после перезапуска " +
                             "(остались в файле журнала встречи); показано с первого доступного.";
        else if (from > total || entries.Count == 0)
            result["note"] = $"Запрошенный диапазон вне чата: всего {total} сообщений (#1..#{total}).";
        else if (entries.Count < count)
            result["note"] = $"Достигнут конец чата: возвращено {entries.Count} из {count} запрошенных.";
        return Task.FromResult(BuddyToolResult.Success(result));
    }
}

/// <summary>
/// BB-2.56: карта текущего чата за 1 вызов — ориентир для навигации в чате
/// на миллионы токенов: границы окна/сводки, время начала/конца, вехи.
/// </summary>
public sealed class ChatGetOutlineTool : BuddyToolBase
{
    private const int MaxMilestones = 25;
    private readonly Func<MeetingContextManager?> _getMeetingContext;

    public ChatGetOutlineTool(Func<MeetingContextManager?> getMeetingContext) : base(
        "chat.get_outline", "chat_get_outline",
        "Overview map of the current chat: total message count, verbatim vs folded ranges, " +
        "start/end times and milestones (every Nth message + attachment messages with previews). " +
        "Call first to navigate a long chat, then chat_read_messages/chat_search_current.",
        BuddyToolGroup.MemoryMeetings, BuddyToolRisk.Low,
        Schema(new JsonObject()))
        => _getMeetingContext = getMeetingContext ?? throw new ArgumentNullException(nameof(getMeetingContext));

    public override Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var mgr = _getMeetingContext();
        if (mgr == null)
            return Task.FromResult(BuddyToolResult.Success(new JsonObject
            {
                ["status"] = "no_meeting",
                ["message"] = "Контекст встречи ещё не создан — текущего чата нет.",
            }));
        var entries = mgr.ArchiveSnapshot();
        var total = mgr.TotalMessageCount;
        if (total == 0)
            return Task.FromResult(BuddyToolResult.Success(new JsonObject
            {
                ["total_messages"] = 0,
                ["note"] = "Чат пуст — сообщений пока нет.",
            }));

        var windowFrom = mgr.PromptWindowFrom;
        var outOfWindow = windowFrom > 1 ? windowFrom - 1 : 0;
        var summarized = Math.Min(mgr.SummarizedThroughIndex, total);
        var first = entries[0];
        var last = entries[^1];
        var attachmentCount = entries.Count(e => e.HasAttachments);
        var firstPreview = first.Content.Length <= 200 ? first.Content : first.Content[..200] + "...";

        // Вехи: равномерная сетка по всему чату + все сообщения с вложениями.
        var milestoneIdx = new SortedSet<int> { 1, total };
        var step = Math.Max(1, total / MaxMilestones);
        for (var idx = 1; idx <= total; idx += step) milestoneIdx.Add(idx);
        foreach (var e in entries.Where(e => e.HasAttachments)) milestoneIdx.Add(e.Index);

        var milestones = new JsonArray();
        foreach (var idx in milestoneIdx.Take(MaxMilestones))
        {
            var e = idx >= first.Index && idx <= last.Index
                ? entries[idx - first.Index]
                : null;
            var node = new JsonObject
            {
                ["index"] = idx,
                ["time"] = e?.TimestampUnixMs is { } ms ? CurrentChatHistorySearch.FormatTime(ms) : "?",
                ["role"] = e?.Role ?? "?",
                ["preview"] = e == null
                    ? "(не загружено — см. журнал встречи)"
                    : CurrentChatHistorySearch.Preview(e.Content, 80),
            };
            if (e?.HasAttachments == true)
                node["attachments"] = new JsonArray(
                    e.AttachmentNames.Select(n => (JsonNode)JsonValue.Create(n)).ToArray());
            milestones.Add(node);
        }

        return Task.FromResult(BuddyToolResult.Success(new JsonObject
        {
            ["total_messages"] = total,
            ["loaded_range"] = $"#{first.Index}..#{last.Index}",
            ["verbatim_window"] = windowFrom >= 1 ? $"#{windowFrom}..#{total}" : "not built yet",
            ["folded_range"] = outOfWindow > 0 ? $"#1..#{outOfWindow}" : null,
            ["summarized_through"] = summarized > 0 ? summarized : null,
            ["not_loaded_after_restart"] = mgr.ArchiveBaseIndex > 0 ? $"#1..#{mgr.ArchiveBaseIndex}" : null,
            ["early_context_dropped"] = mgr.EarlyContextDropped,
            ["start_time"] = CurrentChatHistorySearch.FormatTime(first.TimestampUnixMs ?? 0),
            ["last_time"] = CurrentChatHistorySearch.FormatTime(last.TimestampUnixMs ?? 0),
            ["first_message_preview"] = firstPreview,
            ["message_counts"] = new JsonObject
            {
                ["user"] = entries.Count(e => e.Role == "user"),
                ["assistant"] = entries.Count(e => e.Role == "assistant"),
                ["other"] = entries.Count(e => e.Role != "user" && e.Role != "assistant"),
            },
            ["attachments_count"] = attachmentCount,
            ["milestones"] = milestones,
        }));
    }
}

/// <summary>
/// Чистая статическая логика поиска по архиву текущего чата (тестируемо без App).
/// Ранжирование: точная подстрока важнее набора токенов; сниппет — окно вокруг
/// первого совпадения.
/// </summary>
public static class CurrentChatHistorySearch
{
    /// <summary>Найти в <paramref name="entries"/> до <paramref name="limit"/>
    /// лучших совпадений по запросу. Возвращает JsonArray hit-объектов
    /// (index/time/role/snippet/score).</summary>
    public static JsonArray Search(
        IReadOnlyList<MeetingArchiveEntry> entries,
        string query,
        string? role,
        int limit,
        int contextWindow)
    {
        var phrase = query.Trim();
        var tokens = Tokenize(phrase);
        var scored = new List<(MeetingArchiveEntry E, double Score, int Pos)>();
        foreach (var e in entries)
        {
            if (role != null && !string.Equals(e.Role, role, StringComparison.OrdinalIgnoreCase))
                continue;
            var (score, pos) = ScoreEntry(e, phrase, tokens);
            if (score > 0) scored.Add((e, score, pos));
        }
        var hits = new JsonArray();
        foreach (var (e, score, pos) in scored
                     .OrderByDescending(s => s.Score)
                     .ThenBy(s => s.E.Index)
                     .Take(limit))
        {
            hits.Add(new JsonObject
            {
                ["index"] = e.Index,
                ["time"] = FormatTime(e.TimestampUnixMs ?? 0),
                ["role"] = e.Role,
                ["score"] = Math.Round(score, 2),
                ["snippet"] = Snippet(e.Content, pos, contextWindow),
                ["has_attachments"] = e.HasAttachments,
            });
        }
        return hits;
    }

    /// <summary>Оценка совпадения: 0 — нет. Точная фраза (case-insensitive) = 100;
    /// каждый найденный токен +30; мягкое начало слова (префикс ≥3) +10; бонус
    /// коротким репликам, целиком про запрос.</summary>
    public static (double Score, int Pos) ScoreEntry(
        MeetingArchiveEntry e, string phrase, IReadOnlyList<string> tokens)
    {
        var hay = e.Content.Length > 0 ? e.Content : string.Join(' ', e.AttachmentNames);
        if (hay.Length == 0) return (0, -1);
        var bestPos = phrase.Length >= 2
            ? hay.IndexOf(phrase, StringComparison.OrdinalIgnoreCase)
            : -1;
        double score = bestPos >= 0 ? 100 : 0;
        foreach (var tok in tokens)
        {
            var tp = hay.IndexOf(tok, StringComparison.OrdinalIgnoreCase);
            if (tp >= 0)
            {
                score += 30;
                if (bestPos < 0) bestPos = tp;
            }
            else if (tok.Length >= 4)
            {
                // Морфо-стем: укорачиваем токен на 1-2 символа — «расскажи»
                // через стем «расска» ловит «рассказывал» (IndexOf токена уже
                // промахнулся; чистый префикс токена был бы подстрокой).
                for (var cut = 1; cut <= 2 && tok.Length - cut >= 3; cut++)
                {
                    var stem = Regex.Escape(tok[..^cut]);
                    var m = Regex.Match(hay, $@"(?i)\b{stem}\w*",
                        RegexOptions.None, TimeSpan.FromMilliseconds(50));
                    if (m.Success)
                    {
                        score += 10;
                        if (bestPos < 0) bestPos = m.Index;
                        break;
                    }
                }
            }
        }
        if (score <= 0) return (0, -1);
        // Плотность: короткая реплика, целиком про запрос, выше длинной мимоходом.
        score += Math.Min(20, 200.0 * tokens.Count / Math.Max(1, hay.Length / 50));
        return (score, bestPos);
    }

    /// <summary>Сниппет вокруг первого совпадения с ellipses по краям.</summary>
    public static string Snippet(string text, int pos, int contextWindow)
    {
        if (text.Length == 0) return "(нет текста)";
        var center = pos >= 0 ? pos : 0;
        var half = Math.Max(20, contextWindow / 2);
        var start = Math.Max(0, center - half);
        var len = Math.Min(text.Length - start, Math.Max(contextWindow, 60));
        var s = text.Substring(start, len).Replace('\n', ' ').Replace('\r', ' ').Trim();
        return (start > 0 ? "…" : "") + s + (start + len < text.Length ? "…" : "");
    }

    /// <summary>Короткое превью для вех (одна строка, ≤ max).</summary>
    public static string Preview(string? text, int max)
    {
        var s = (text ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return s.Length > max ? s[..max] + "…" : s;
    }

    /// <summary>Токенизация запроса: слова ≥2 символов, lowercase, без дублей.</summary>
    public static IReadOnlyList<string> Tokenize(string query)
        => Regex.Matches(query.ToLowerInvariant(), @"[\w\-]{2,}")
            .Select(m => m.Value)
            .Distinct()
            .ToArray();

    /// <summary>Локальное HH:mm для сниппетов («?» при отсутствии метки).</summary>
    public static string FormatTime(long unixMs)
        => unixMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime.ToString("HH:mm")
            : "?";
}
