using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using BrainstormBuddy.Tools.Host;
using BrainstormBuddy.Transcription;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>Поиск фактов долговременной памяти (явный поиск, не legacy-авто-recall).</summary>
public sealed class MemorySearchTool : BuddyToolBase, IBuddySwitchableTool
{
    private readonly IBuddyMemoryAdapter _memory;
    private readonly Func<bool>? _enabled;
    public bool IsEnabledNow => _enabled?.Invoke() != false;

    public MemorySearchTool(IBuddyMemoryAdapter memory, Func<bool>? enabled = null) : base(
        "memory.search", "memory_search",
        "Search Buddy long-term memory: people cards, facts, meetings, agreements. " +
        "MANDATORY first step for any user question about a person, past conversation, " +
        "event or personal fact — call it BEFORE answering, never guess or substitute " +
        "a similar-sounding name (e.g. 'Есения' is the person Yesenia, not the poet " +
        "Есенин). Query with the name as heard; inflected and Cyrillic/Latin variants " +
        "are matched automatically — if unsure, also try the other alphabet or a " +
        "shorter name form. Returns matching facts and people cards with scores; " +
        "pass a source_ref to doc_read/source read for full text.",
        BuddyToolGroup.MemoryMeetings, BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["query"] = Prop("string", "Search query — name/topic as heard; a bare person name works."),
            ["max_tokens"] = Prop("integer", "Token budget for results (default 1500)."),
            ["scope"] = Prop("string", "active (default): current sphere, general facts and people; all: non-isolated spheres; global: general facts only."),
            ["person"] = Prop("string", "Optional person name. Filters facts by the linked person without creating a card."),
        }, "query"))
        => (_memory, _enabled) = (memory, enabled);

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        if (!IsEnabledNow) return Fail("memory-read-disabled", "Fact reading is disabled for this thread.");
        var query = GetString(arguments, "query");
        if (string.IsNullOrWhiteSpace(query))
            return InvalidArgs("query is required");
        var maxTokens = Math.Clamp(GetInt(arguments, "max_tokens") ?? 1500, 200, 8000);

        IReadOnlyList<BrainstormBuddy.Memory.MemoryRecallHit> hits;
        try
        {
            hits = await _memory.SearchMemoryAsync(query, maxTokens,
                GetString(arguments, "scope"), GetString(arguments, "person"), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("memory-search-failed", ex.Message);
        }

        var items = new JsonArray();
        foreach (var h in hits)
        {
            var item = h.Item;
            items.Add(new JsonObject
            {
                ["id"] = item.Id,
                ["content"] = item.Content,
                ["scope"] = item.ScopeType.ToString(),
                ["type"] = item.Type.ToString(),
                ["status"] = item.Status.ToString(),
                ["scope_id"] = item.ScopeId,
                ["person_id"] = item.PersonId,
                ["source_ref"] = $"memory:{item.Id}",
                ["score"] = Math.Round(h.Score, 3),
                ["pinned"] = item.Pinned,
            });
        }
        return BuddyToolResult.Success(new JsonObject
        {
            ["results"] = items,
            ["returned"] = items.Count,
        });
    }
}

/// <summary>Сохранение факта в память (через MemoryWriter за адаптером).</summary>
public sealed class MemorySaveTool : BuddyToolBase
{
    private readonly IBuddyMemoryAdapter _memory;

    public MemorySaveTool(IBuddyMemoryAdapter memory) : base(
        "memory.save", "memory_save",
        "Save a fact to Buddy long-term memory (optionally bound to a meeting). " +
        "VERBATIM RULE: 'text' must preserve the user's exact words — keep negations " +
        "(нельзя/не/нет/never), names, numbers, dates, addresses, diagnoses, allergies " +
        "and medication doses; never soften, " +
        "euphemize or paraphrase ('нельзя острую еду' ≠ 'определённую еду'). " +
        BrainstormBuddy.Memory.Extraction.MemoryPrompts.MetadataRules,
        BuddyToolGroup.MemoryMeetings, BuddyToolRisk.Medium,
        Schema(new JsonObject
        {
            ["text"] = Prop("string",
                "Fact text to remember — verbatim wording of the user's statement."),
            ["user_quote"] = Prop("string",
                "Optional: the user's exact phrase the fact comes from. When supplied, " +
                "the tool verifies negations/numbers survive into 'text'."),
            ["type"] = Prop("string", "decision|action_item|deadline|open_question|risk|idea|preference|constraint|correction|person|project|fact. Choose the meaning, not fact for everything."),
            ["person"] = Prop("string", "Canonical person name when the item concerns them; independent of its sphere."),
            ["space"] = Prop("string", "Existing sphere/project name; omit only to use the current thread's sphere or General."),
            ["status"] = Prop("string", "active (current), pending (needs review), superseded (resolved/replaced), invalidated (retracted). Default active."),
        }, "text"))
        => _memory = memory;

    // Маркеры отрицания в дословной цитате пользователя: потеря их в text —
    // типичная ошибка «смягчения» (инцидент: «нельзя острую еду» → «определённую»).
    private static readonly Regex s_negationMarker = new(
        @"\b(нельзя|never|cannot|can't|не|нет|no|not|don't)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex s_number = new(@"\d+",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Кодовый гард дословности: если передана цитата пользователя,
    /// все её числа должны дойти в text, а при наличии отрицания в цитате text
    /// обязан содержать отрицание. Нарушение = InvalidArgs (модель исправляет
    /// аргументы и повторяет вызов).</summary>
    private static string? CheckVerbatimQuote(string quote, string text)
    {
        var q = quote.Trim();
        var t = text.Trim();
        foreach (Match m in s_number.Matches(q))
            if (!t.Contains(m.Value, StringComparison.Ordinal))
                return $"number '{m.Value}' from user_quote is missing in text — restate verbatim";
        if (s_negationMarker.IsMatch(q) && !s_negationMarker.IsMatch(t))
            return "negation from user_quote is missing in text — restate verbatim";
        return null;
    }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var text = GetString(arguments, "text");
        var quote = GetString(arguments, "user_quote");
        if (string.IsNullOrWhiteSpace(text))
            return InvalidArgs("text is required");
        if (text.Length > 4000)
            return InvalidArgs("text exceeds 4000 chars");
        if (!string.IsNullOrWhiteSpace(quote))
        {
            var guardError = CheckVerbatimQuote(quote, text);
            if (guardError != null)
                return InvalidArgs(guardError);
        }
        IReadOnlyList<string> applied;
        try
        {
            applied = await _memory.SaveFactAsync(text.Trim(), context.MemoryMeetingId,
                GetString(arguments, "type"), GetString(arguments, "person"),
                GetString(arguments, "space"), GetString(arguments, "status"), ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("memory-save-failed", ex.Message);
        }

        return BuddyToolResult.Success(new JsonObject
        {
            ["saved"] = applied.Count > 0,
            ["applied"] = new JsonArray(applied.Select(a => (JsonNode)a).ToArray()),
        });
    }
}

/// <summary>
/// Поиск по транскриптам прошлых встреч. Делегат поверх
/// MeetingSearchService.SearchDetailedAsync — сервис остаётся единственным
/// владельцем индекса, инструмент лишь маппит аргументы.
/// </summary>
public sealed class MeetingSearchTool : BuddyToolBase, IBuddySwitchableTool
{
    private readonly Func<string, MeetingSearchOptions?, CancellationToken, Task<MeetingSearchResult>> _search;
    private readonly Func<bool>? _enabled;
    public bool IsEnabledNow => _enabled?.Invoke() != false;

    public MeetingSearchTool(
        Func<string, MeetingSearchOptions?, CancellationToken, Task<MeetingSearchResult>> search, Func<bool>? enabled = null) : base(
        "meeting.search", "meeting_search",
        "Search past meeting transcripts. Returns transcript snippets with meeting date/speaker and source refs.",
        BuddyToolGroup.MemoryMeetings, BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["query"] = Prop("string", "Search query; dates like 'yesterday'/'22 october' act as meeting-date filters."),
            ["max_results"] = Prop("integer", "Max snippets to return (default 10, max 60)."),
            ["date_from"] = Prop("string", "Optional YYYY-MM-DD lower bound for meeting date."),
            ["date_to"] = Prop("string", "Optional YYYY-MM-DD upper bound for meeting date."),
            ["space"] = Prop("string", "Limit search to one space: 'active' (current space + General chat), 'all' (every non-isolated space), 'global' (General chat only) or an exact space/project name or id."),
        }, "query"))
        => (_search, _enabled) = (search, enabled);

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        if (!IsEnabledNow) return Fail("meeting-search-disabled", "Past-meeting search is disabled.");
        var query = GetString(arguments, "query") ?? "";
        var maxResults = Math.Clamp(GetInt(arguments, "max_results") ?? 10, 1, 60);

        DateOnly? from = null, to = null;
        if (GetString(arguments, "date_from") is { } sf)
        {
            if (!DateOnly.TryParse(sf, out var f)) return InvalidArgs("date_from must be YYYY-MM-DD");
            from = f;
        }
        if (GetString(arguments, "date_to") is { } st)
        {
            if (!DateOnly.TryParse(st, out var t)) return InvalidArgs("date_to must be YYYY-MM-DD");
            to = t;
        }

        var options = new MeetingSearchOptions
        {
            MaxResults = maxResults,
            DateFrom = from,
            DateTo = to,
            IncludeMeetingsInRange = from != null || to != null,
            SpaceFilter = GetString(arguments, "space")?.Trim() is { Length: > 0 } space
                ? space : null,
        };

        MeetingSearchResult result;
        try
        {
            result = await _search(query, options, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("meeting-search-failed", ex.Message);
        }

        var items = new JsonArray();
        foreach (var h in result.Hits)
        {
            items.Add(new JsonObject
            {
                ["source"] = h.SourceLabel,
                ["meeting_id"] = h.MeetingId,
                ["meeting_date"] = h.MeetingStartedAt.ToString("yyyy-MM-dd HH:mm"),
                ["speaker"] = h.SpeakerLabel,
                ["ts"] = h.Ts,
                ["snippet"] = h.Snippet,
                ["score"] = Math.Round(h.Score, 3),
            });
        }
        return BuddyToolResult.Success(new JsonObject
        {
            ["results"] = items,
            ["returned"] = items.Count,
            ["index_incomplete"] = result.Status.Incomplete,
        });
    }
}

/// <summary>
/// Чтение исходного текста факта памяти по MemoryItem.Id: документ-вложение,
/// сегмент встречи либо сам content + provenance. Разрешение — в адаптере.
/// </summary>
public sealed class MemorySourceReadTool : BuddyToolBase, IBuddySwitchableTool
{
    private readonly IBuddyMemoryAdapter _memory;
    private readonly Func<bool>? _enabled;
    public bool IsEnabledNow => _enabled?.Invoke() != false;

    public MemorySourceReadTool(IBuddyMemoryAdapter memory, Func<bool>? enabled = null) : base(
        "memory.source_read", "memory_source_read",
        "Read the original source text of a memory item by its id (attachment document, meeting segment or the fact itself with provenance).",
        BuddyToolGroup.MemoryMeetings, BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["id"] = Prop("integer", "Memory item id (from memory_search results)."),
        }, "id"))
        => (_memory, _enabled) = (memory, enabled);

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        if (!IsEnabledNow) return Fail("memory-read-disabled", "Fact reading is disabled for this thread.");
        var id = GetInt(arguments, "id");
        if (id is null or <= 0)
            return InvalidArgs("id is required");

        BuddySourceReadResult? result;
        try
        {
            result = await _memory.ReadMemoryItemSourceAsync(id.Value, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("source-read-failed", ex.Message);
        }

        if (result == null)
            return Fail("memory-item-not-found", $"Memory item not found: {id.Value}");

        return BuddyToolResult.Success(new JsonObject
        {
            ["id"] = id.Value,
            ["source_ref"] = result.SourceRef,
            ["kind"] = result.Kind,
            ["text"] = result.Text,
            ["provenance"] = result.Provenance,
            ["document_name"] = result.DocumentName,
            ["meeting"] = result.Meeting,
            ["meeting_date"] = result.MeetingDate,
            ["speaker"] = result.Speaker,
            ["truncated"] = result.Truncated,
        });
    }
}
