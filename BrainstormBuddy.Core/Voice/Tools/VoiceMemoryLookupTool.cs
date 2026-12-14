using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Memory;
using BrainstormBuddy.Tools;

namespace BrainstormBuddy.Voice.Tools;

/// <summary>
/// <c>memory_lookup</c> — ПРЯМОЕ чтение memory.db для голосового Omni.
/// В отличие от <c>memory_search</c> (гибридный recall: FTS+векторы+ранкер, может
/// стоять за recall-сервисом и настройкой поиска) этот инструмент читает
/// <see cref="IMemoryStore"/> напрямую и синхронно (<20 мс): факт по id, факты
/// о человеке по имени, FTS/лексический поиск по активным фактам, список людей
/// и последние факты без запроса. Модель больше не отвечает «у меня нет доступа
/// к памяти» — доступ есть, пока это разрешено активной нитью
/// (<c>ThreadFactReadEnabled</c>) и изоляцией пространств
/// (<see cref="MemoryFactVisibility"/>): факты чужих изолированных сфер сюда
/// не попадают никогда. Статусы pending/superseded отдаются только явным
/// читателем по id/человеку и всегда помечены <c>status</c>.
/// </summary>
public sealed class VoiceMemoryLookupTool : IVoiceTool, IBuddyTool, IBuddySwitchableTool, IBuddyActorTool
{
    public static string ToolName => "memory_lookup";
    private const string DescriptionText =
        "Read saved facts visible in the active space by query, person or item_id. " +
        "An empty request lists people and recent visible facts. Use this before delegating a memory question.";

    private static readonly JsonObject Schema = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["query"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Search text: name, topic or keywords (as heard). Optional.",
            },
            ["person"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Person name: returns their card and linked facts. Optional.",
            },
            ["item_id"] = new JsonObject
            {
                ["type"] = "integer",
                ["description"] = "Exact memory item id (from memory_search/memory_lookup results).",
            },
            ["limit"] = new JsonObject
            {
                ["type"] = "integer",
                ["minimum"] = 1,
                ["maximum"] = 25,
                ["description"] = "Max facts to return (default 8, max 25).",
            },
        },
    };

    private const int MaxItemsPerCall = 25;
    private const int MaxItemChars = 600;
    private const int MaxPeopleListed = 15;

    private readonly Func<IMemoryStore?> _getStore;
    private readonly Func<bool> _isReadAllowed;
    private readonly Func<long?> _getActiveProjectId;

    /// <param name="getStore">Ленивый стор: память может включиться/выключиться после
    /// создания голосового контура — читаем в момент вызова.</param>
    /// <param name="isReadAllowed">Гейт нити (ThreadFactReadEnabled): выключенное
    /// чтение фактов — честный отказ, а не утечка.</param>
    /// <param name="getActiveProjectId">Активная сфера для изоляции
    /// (<see cref="MemoryFactVisibility.CanReadItem"/>).</param>
    public VoiceMemoryLookupTool(
        Func<IMemoryStore?> getStore,
        Func<bool> isReadAllowed,
        Func<long?> getActiveProjectId)
    {
        _getStore = getStore ?? throw new ArgumentNullException(nameof(getStore));
        _isReadAllowed = isReadAllowed ?? throw new ArgumentNullException(nameof(isReadAllowed));
        _getActiveProjectId = getActiveProjectId ?? throw new ArgumentNullException(nameof(getActiveProjectId));
    }

    public static BuddyToolDescriptor CreateDescriptor() => new(
        StableId: "memory.lookup",
        Name: ToolName,
        Description: DescriptionText,
        Group: BuddyToolGroup.MemoryMeetings,
        Risk: BuddyToolRisk.Low,
        ParametersJsonSchema: (JsonObject)Schema.DeepClone());

    public string Name => ToolName;
    public string Description => DescriptionText;
    public JsonObject ParametersJsonSchema => Schema;
    public VoiceToolExecutionMode ExecutionMode => VoiceToolExecutionMode.ImmediateInline;
    public BuddyToolDescriptor Descriptor => CreateDescriptor();
    public bool IsEnabledNow => _isReadAllowed();
    public BuddyToolActor Actor => BuddyToolActor.Voice;

    public Task<BuddyToolAvailability> CheckAvailabilityAsync(
        BuddyToolContext context, CancellationToken ct)
        => Task.FromResult(IsEnabledNow && context.Origin.Actor == Actor ? BuddyToolAvailability.Ok :
            BuddyToolAvailability.Unavailable("memory-read-disabled", "Saved fact lookup is unavailable in this context."));

    // ── IVoiceTool ──────────────────────────────────────────────────────

    public Task<VoiceToolExecutionResult> ExecuteAsync(
        JsonElement arguments, VoiceToolContext context, CancellationToken ct)
    {
        var result = Run(arguments);
        return Task.FromResult(new VoiceToolExecutionResult(
            result.Payload, result.IsError));
    }

    // ── IBuddyTool ──────────────────────────────────────────────────────

    public Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var result = Run(arguments);
        return Task.FromResult(new BuddyToolResult(
            result.IsError ? BuddyToolResultKind.ExecutorError : BuddyToolResultKind.Success,
            Output: result.Payload,
            UserMessage: result.IsError ? result.Payload["message"]?.GetValue<string>() : null));
    }

    // ── ядро ────────────────────────────────────────────────────────────

    private (JsonObject Payload, bool IsError) Run(JsonElement arguments)
    {
        if (!_isReadAllowed())
            return (Error("memory_read_disabled", "Чтение памяти выключено для текущей нити."), true);
        var store = _getStore();
        if (store == null)
            return (Error("memory_unavailable", "Хранилище памяти сейчас недоступно."), true);

        try
        {
            var projectId = _getActiveProjectId();
            var itemId = GetInt(arguments, "item_id");
            var personArg = GetString(arguments, "person");
            var query = GetString(arguments, "query");
            var limit = Math.Clamp(GetInt(arguments, "limit") ?? 8, 1, MaxItemsPerCall);

            // Точечная запись по id — самый быстрый путь («прочти факт 42»).
            if (itemId is int id)
            {
                var item = store.GetItem(id);
                if (item == null || !MemoryFactVisibility.CanReadItem(store, item, projectId))
                    return (new JsonObject { ["found"] = false, ["item_id"] = id }, false);
                return (new JsonObject
                {
                    ["found"] = true,
                    ["item"] = ToJson(item),
                }, false);
            }

            var people = new JsonArray();
            long? personId = null;
            if (!string.IsNullOrWhiteSpace(personArg))
            {
                personId = MemoryScopeResolver.FindPerson(store, personArg);
                if (personId == null)
                {
                    var words = PersonNameNormalizer.Words(personArg);
                    var matches = store.ListPeople().Where(p => PersonNameNormalizer.PersonMatchesWords(
                        PersonNameNormalizer.Words(p.Name), words) && store.ListItems(status: null, limit: 200, personId: p.Id)
                        .Any(i => MemoryFactVisibility.CanReadItem(store, i, projectId))).Take(2).ToArray();
                    if (matches.Length == 1) personId = matches[0].Id;
                }
                if (personId == null)
                {
                    return NoVisiblePerson();
                }
            }

            List<MemoryItem> items;
            if (personId != null && string.IsNullOrWhiteSpace(query))
            {
                // «Что ты знаешь про X?» — вся карточка фактов о человеке
                // (status-filtered списком; просроченные/замещённые помечены).
                items = store.ListItems(status: null, limit: 200, personId: personId);
            }
            else if (!string.IsNullOrWhiteSpace(query))
            {
                items = SearchActiveFacts(store, query, personId);
            }
            else
            {
                // Пустой вызов — «что вообще в памяти»: люди + свежие активные факты.
                items = store.ListItems(status: MemoryItemStatus.Active, limit: 200)
                    .OrderByDescending(i => i.UpdatedAtUtc).ToList();
            }

            var visibleAll = items
                .Where(i => MemoryFactVisibility.CanReadItem(store, i, projectId))
                .OrderByDescending(i => i.Pinned)
                .ThenByDescending(i => i.Importance)
                .ThenByDescending(i => i.UpdatedAtUtc)
                .ToList();
            var visible = visibleAll.Take(limit).ToList();

            // Карточки людей строятся ТОЛЬКО из видимых фактов: человек без
            // видимого в этой сфере факта не раскрывается вообще — ни именем,
            // ни заметками (иначе утечка карточки, чей единственный источник —
            // изолированная встреча). Notes/метаданные не отдаём. Множество
            // считается по ПОЛНОМУ видимому списку, не по выданной странице —
            // иначе срез лимита создавал бы ложное «фактов нет».
            var visiblePersonIds = visibleAll
                .Where(i => i.PersonId != null)
                .Select(i => i.PersonId!.Value)
                .ToHashSet();
            var personVisible = personId != null && visiblePersonIds.Contains(personId.Value);
            if (personId != null && !personVisible)
            {
                return NoVisiblePerson();
            }
            if (visiblePersonIds.Count > 0)
                foreach (var p in store.ListPeople())
                    if (visiblePersonIds.Contains(p.Id) && people.Count < MaxPeopleListed)
                        people.Add(ToJson(p));

            var facts = new JsonArray();
            foreach (var it in visible) facts.Add(ToJson(it));

            var payload = new JsonObject
            {
                ["returned"] = facts.Count,
                ["facts"] = facts,
                ["scope_note"] = "Показано только видимое в активном пространстве.",
            };
            if (people.Count > 0) payload["people"] = people;
            if (personVisible) payload["person_found"] = true;
            if (facts.Count == 0)
                payload["note"] = "Ничего не найдено в видимой памяти — так говори, не выдумывай.";
            return (payload, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (Error("memory_lookup_failed", ex.Message), true);
        }
    }

    private static (JsonObject, bool) NoVisiblePerson() => (new JsonObject
    {
        ["person_found"] = false, ["returned"] = 0, ["facts"] = new JsonArray(),
        ["note"] = "В текущем пространстве нет однозначного совпадения с видимыми фактами.",
    }, false);

    /// <summary>FTS-поиск по активным фактам с LIKE-фолбэком стора; personId
    /// сужает выдачу до фактов о человеке, но сам запрос идёт тем же путём.</summary>
    private static List<MemoryItem> SearchActiveFacts(IMemoryStore store, string query, long? personId)
    {
        List<MemoryItem> hits;
        try
        {
            hits = store.SearchFts(query, limit: 80).Select(h => h.Item).ToList();
        }
        catch
        {
            hits = new List<MemoryItem>();
        }
        if (hits.Count == 0)
        {
            // Стор без FTS / пустой индекс: простой contains по активным.
            var q = query.Trim();
            hits = store.ListItems(status: MemoryItemStatus.Active, limit: 500)
                .Where(i => i.Content.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        if (personId != null)
            hits = hits.Where(i => i.PersonId == personId).ToList();
        // Явный поиск — активные факты; замещённые/аннулированные не должны
        // выдаваться за актуальные (история — через item_id/карточку человека).
        return hits.Where(i => i.Status == MemoryItemStatus.Active).ToList();
    }

    private static JsonObject ToJson(MemoryItem it)
    {
        var content = it.Content ?? "";
        var truncated = content.Length > MaxItemChars;
        if (truncated) content = content[..MaxItemChars] + "…";
        var node = new JsonObject
        {
            ["id"] = it.Id,
            ["type"] = it.Type.ToString(),
            ["status"] = it.Status.ToString(),
            ["scope"] = it.ScopeType.ToString(),
            ["content"] = content,
            ["updated_utc"] = it.UpdatedAtUtc.ToString("yyyy-MM-dd HH:mm"),
        };
        if (it.PersonId is long pid) node["person_id"] = pid;
        if (it.Pinned) node["pinned"] = true;
        if (truncated) node["truncated"] = true;
        if (it.SourceMeetingId is long mid) node["source_meeting_id"] = mid;
        return node;
    }

    /// <summary>Карточка человека: только id + имя — само существование уже
    /// доказано видимым фактом; Notes и прочие метаданные не раскрываются.</summary>
    private static JsonObject ToJson(MemoryPerson p) => new()
    {
        ["id"] = p.Id,
        ["name"] = p.Name,
    };

    private static JsonObject Error(string code, string message) => new()
    {
        ["error"] = code,
        ["message"] = message,
    };

    private static string? GetString(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
           && args.TryGetProperty(name, out var p)
           && p.ValueKind == JsonValueKind.String
            ? p.GetString()?.Trim()
            : null;

    private static int? GetInt(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
           && args.TryGetProperty(name, out var p)
           && p.ValueKind == JsonValueKind.Number
           && p.TryGetInt32(out var n)
            ? n
            : null;
}
