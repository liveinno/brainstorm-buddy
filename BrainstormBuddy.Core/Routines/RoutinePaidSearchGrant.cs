using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BrainstormBuddy.Tools;
using BrainstormBuddy.Tools.Host;
using BrainstormBuddy.Tools.Impl;
using BrainstormBuddy.WebSearch;

namespace BrainstormBuddy.Routines;

/// <summary>The exact public query and provider authorized by the owner. Never an input to the tool.</summary>
public sealed record RoutinePaidSearchApproval(string Query, XmlStockService Service, bool RequiresAutomatic)
{
    private static readonly JsonSerializerOptions Storage = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter<XmlStockService>(allowIntegerValues: false) },
    };

    [JsonIgnore]
    public BuddySearchChoice SearchChoice => new(Service switch
    {
        XmlStockService.Google => BuddySearchSource.Google,
        XmlStockService.YandexLive => BuddySearchSource.YandexLive,
        XmlStockService.YandexProxy => BuddySearchSource.YandexProxy,
        _ => throw new InvalidOperationException("Not a public web search source"),
    }, XmlStockSearchKind.Web);

    internal string ToStorage() => JsonSerializer.Serialize(this, Storage);

    internal static RoutinePaidSearchApproval? Read(string json)
    {
        try
        {
            var value = JsonSerializer.Deserialize<RoutinePaidSearchApproval>(json, Storage);
            return value is { Service: XmlStockService.Google or XmlStockService.YandexLive or XmlStockService.YandexProxy }
                && RoutinePaidSearchGrant.IsPublicQuery(value.Query) ? value : null;
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>One successful write per trusted owner turn. Creating this grant never calls a search provider.</summary>
public sealed class RoutinePaidSearchGrant
{
    public static RoutinePaidSearchSettings Limits { get; } = new(true, 1, 0.05m, true);

    private sealed class TurnWrite { public bool Saved; }
    private static readonly ConditionalWeakTable<BuddyToolTurnState, TurnWrite> TurnWrites = new();
    private readonly BuddyToolContext _context;
    private readonly ScheduledRoutine _candidate;
    private readonly Action _recheck;

    private RoutinePaidSearchGrant(BuddyToolContext context, ScheduledRoutine candidate,
        RoutinePaidSearchApproval approval, Action recheck)
        => (_context, _candidate, Approval, _recheck) = (context, candidate.CopyForEdit(), approval, recheck);

    internal RoutinePaidSearchApproval Approval { get; }

    public static BuddyToolTurnState RequireDirectOwner(BuddyToolContext context)
    {
        if (context.Origin is not { Actor: BuddyToolActor.MainLlm, IsInteractiveMainChat: true, IsDirectOwnerText: true, ParentActor: null, JobId: null } ||
            !context.Scope.Allows(BuddyToolGroup.BuddyWindow) || !context.Scope.Allows(BuddyToolGroup.Web) ||
            context.HasUntrustedInputInTurn || context.TurnState is not { RoutineId: null } turn ||
            string.IsNullOrWhiteSpace(turn.OwnerUtterance) || string.IsNullOrWhiteSpace(turn.PaidSearchRootTaskId))
            throw new SelfConfigException("paid-search-not-authorized",
                "A direct, text-only owner request in the desktop chat is required. Nothing was saved.");
        return turn;
    }

    /// <summary>Apply the normal background tool policy without prompting or creating a tool grant.</summary>
    public static bool AllowsWebTool(IBuddyToolPolicyProvider policy, IBuddyTool tool, SpaceToolPolicySpec scope)
    {
        if (tool is not WebSearchTool) return false;
        var origin = new BuddyToolOrigin(BuddyToolActor.BackgroundJob);
        var decision = policy.Resolve(origin, tool.Descriptor);
        var spaceDecision = SpaceToolPolicy.Evaluate(scope, tool.Descriptor);
        if (decision == BuddyPolicyDecision.Deny || spaceDecision == SpaceToolDecision.Deny) return false;
        var approval = BuddyApprovalPolicy.Evaluate(policy, decision, spaceDecision, origin, false,
            tool.Descriptor, tool, default);
        return !approval.Blocked && approval.Card == null;
    }

    /// <param name="requireCurrentToolPolicy">Host check for the original scope and target routine's current tool policy.</param>
    public static RoutinePaidSearchGrant Authorize(BuddyToolContext context, ScheduledRoutine candidate,
        string requestedQuery, Func<XmlStockSettings> readSettings, Func<XmlStockService, string?> readAccountScope,
        Action requireCurrentToolPolicy, TimeProvider? clock = null)
    {
        var turn = RequireDirectOwner(context);
        clock ??= TimeProvider.System;
        if (candidate.Kind != RoutineKind.Custom || candidate.SpaceId != context.PolicySpaceId)
            throw StaleScope();

        var owner = turn.OwnerUtterance!.Trim();
        if (owner.Length > 4096 || !IsPublicQuery(requestedQuery)) throw InvalidQuery();
        var query = requestedQuery.Trim();
        if (!BuddySearchRouting.QueryFromOwner(query, owner)) throw InvalidQuery();
        if (BuddySearchRouting.KnownUrl(owner) ||
            BuddySearchRouting.Named(owner) is BuddySearchSource.Free or BuddySearchSource.Browser ||
            turn.SearchChoice is { Source: BuddySearchSource.Free or BuddySearchSource.Browser or BuddySearchSource.Wordstat } ||
            turn.SearchChoice.Kind is not (null or XmlStockSearchKind.Web) || NoPaid.IsMatch(owner))
            throw new SelfConfigException("paid-search-not-authorized", "The message does not authorize paid public web search. Nothing was saved.");
        var schedule = ScheduleStart.Match(owner);
        if (!schedule.Success)
            throw new SelfConfigException("paid-search-not-authorized", "Ask directly to schedule the search. Nothing was saved.");

        // Only the first search clause, in direct imperative form, can authorize the adjacent literal query.
        var start = owner.IndexOf(query, schedule.Length, StringComparison.Ordinal);
        if (start < 0 || !HasWordBoundaries(owner, start, query.Length))
            throw InvalidQuery();
        var leading = owner[schedule.Length..start];
        var slot = Slot.Match(leading);
        if (slot.Success)
            leading = leading.Remove(slot.Index, slot.Length);
        else
        {
            var trailing = owner[(start + query.Length)..].TrimStart(' ', '»', '”', '’', '"', '\'', ',');
            slot = Slot.Match(trailing);
            if (slot.Index != 0) throw InvalidSchedule();
        }
        if (!MatchesSlot(candidate, slot, clock.GetLocalNow().DateTime))
            throw InvalidSchedule();
        // Accept a quote around the query, not around the directive itself.
        var directive = leading.Trim(' ', '\t', ',', ':', '-', '–').TrimEnd('«', '“', '"', '\'').TrimEnd();
        var action = SearchClause.Match(directive);
        if (!action.Success)
            throw new SelfConfigException("paid-search-not-authorized", "Ask directly to schedule the search and put the public search words after the search instruction. Nothing was saved.");

        var sourceName = action.Groups["source"].Value;
        var named = sourceName.Length == 0 ? BuddySearchSource.Auto : BuddySearchRouting.Named("via " + sourceName);
        if (action.Groups["google"].Success)
        {
            if (named is not (BuddySearchSource.Auto or BuddySearchSource.Google))
                throw SourceMismatch();
            named = BuddySearchSource.Google;
        }
        var selected = turn.SearchChoice.Source;
        if (selected != BuddySearchSource.Auto && named != BuddySearchSource.Auto && selected != named)
            throw SourceMismatch();
        var explicitPaid = action.Groups["paid"].Success ||
            sourceName.Equals("XMLStock", StringComparison.OrdinalIgnoreCase);
        var requiresAutomatic = selected == BuddySearchSource.Auto && !explicitPaid;
        if (requiresAutomatic && named != BuddySearchSource.Google)
            throw new SelfConfigException("paid-search-not-authorized", "Ask for paid search or name Google in Automatic mode. A generic search request does not authorize payment.");
        var source = selected == BuddySearchSource.Auto ? named : selected;

        XmlStockService Resolve(XmlStockSettings settings) =>
            BuddySearchRouting.SelectConnected(settings, source, query, service => readAccountScope(service) != null);

        var initialSettings = readSettings();
        RequireMode(initialSettings);
        var approval = new RoutinePaidSearchApproval(query, Resolve(initialSettings), requiresAutomatic);
        var initialAccount = readAccountScope(approval.Service);
        if (initialAccount == null)
            throw new SelfConfigException("source-not-connected", "Connect the requested source in Settings → Web search. Nothing was saved.");

        void RequireMode(XmlStockSettings settings)
        {
            if (settings.Mode is not (XmlStockMode.OnRequest or XmlStockMode.Automatic) ||
                requiresAutomatic && settings.Mode != XmlStockMode.Automatic)
                throw new SelfConfigException("paid-search-disabled", "The current web search mode does not authorize this paid schedule. Nothing was saved.");
        }
        void Recheck()
        {
            if (candidate.ScheduleKind == RoutineScheduleKind.OneTime && candidate.NextOccurrenceLocal(clock.GetLocalNow().DateTime) == null)
                throw InvalidSchedule();
            requireCurrentToolPolicy();
            var settings = readSettings();
            RequireMode(settings);
            if (Resolve(settings) != approval.Service)
                throw SourceMismatch();
            if (approval.Service is not (XmlStockService.Google or XmlStockService.YandexLive or XmlStockService.YandexProxy) ||
                readAccountScope(approval.Service) != initialAccount)
                throw SourceMismatch();
            var request = BuddySearchRouting.Request(approval.Service, JsonSerializer.SerializeToElement(new { query }),
                approval.SearchChoice, settings, query) with { AiOverview = false, Turbo = false };
            if (XmlStockClient.ValidateRequest(request) != null)
                throw new SelfConfigException("invalid-search-request", "This source does not support the approved web query. Nothing was saved.");
            var price = settings.GetActivePriceCeiling(BuddySearchRouting.Rate(request), clock.GetUtcNow());
            if (price == null)
                throw new SelfConfigException("paid-search-price-unavailable", "The requested source has no current price. Nothing was saved.");
            var maximum = price.BaseRubles + price.SurchargeRubles;
            var budgets = settings.Budget;
            if (!budgets.IsValid || budgets.TaskRequests < 1 || budgets.DayRequests < 1 || budgets.MonthRequests < 1 ||
                maximum > Limits.MaxRublesPerRun || maximum > budgets.DayRubles || maximum > budgets.MonthRubles)
                throw new SelfConfigException("paid-search-budget", "The current price does not fit the configured caps. Nothing was saved.");
            // Do not reserve day/month quota now; the shared ledger checks remaining quota at execution.
        }
        return new(context, candidate, approval, Recheck);
    }

    internal T Save<T>(Func<T> write)
    {
        var state = TurnWrites.GetValue(RequireDirectOwner(_context), static _ => new TurnWrite());
        lock (state)
        {
            if (state.Saved)
                throw new SelfConfigException("paid-search-already-scheduled", "This owner message already saved a paid routine.");
            var result = write();
            state.Saved = true;
            return result;
        }
    }

    internal void Recheck(ScheduledRoutine routine)
    {
        RequireDirectOwner(_context);
        if (_candidate.Id != routine.Id || !_candidate.HasSameExecutionSettings(routine))
            throw StaleScope();
        _recheck();
        RequireDirectOwner(_context);
    }

    internal static bool IsPublicQuery(string? query) => query is { Length: > 0 and <= 512 }
        && !query.Any(char.IsControl) && PublicTerms.IsMatch(query.Trim()) && SecretRedactor.MaskText(query) == query;

    private static bool HasWordBoundaries(string owner, int start, int length) =>
        (start == 0 || !IsWord(owner[start - 1])) && (start + length == owner.Length || !IsWord(owner[start + length]));

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || CharUnicodeInfo.GetUnicodeCategory(c) is
        UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    private static bool MatchesSlot(ScheduledRoutine routine, Match slot, DateTime now)
    {
        if (!slot.Success) return false;
        // Build from the matched owner text, never cron_or_schedule from the model.
        var day = slot.Groups["day"].Value.ToLowerInvariant();
        if (day.Length != 0)
        {
            var today = DateOnly.FromDateTime(now);
            var date = day switch
            {
                "сегодня" or "today" => today,
                "завтра" or "tomorrow" => today.AddDays(1),
                "послезавтра" => today.AddDays(2),
                _ => DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var iso)
                    ? iso : (DateOnly?)null,
            };
            var time = slot.Groups["time"];
            if (date == null || routine.ScheduleKind != RoutineScheduleKind.OneTime ||
                time.Success && (!TimeOnly.TryParse(time.Value, CultureInfo.InvariantCulture, out var t) || routine.ParseTimeLocal() != t))
                return false;
            if (routine.DateLocal.Length == 0)
                routine.DateLocal = date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return routine.ParseDateLocal() == date && routine.NextOccurrenceLocal(now) != null;
        }

        var requested = new SelfConfigRoutineSpec();
        var text = slot.Value.StartsWith("каждый день", StringComparison.OrdinalIgnoreCase)
            ? "ежедневно" + slot.Value["каждый день".Length..] : slot.Value;
        if (!SelfConfigRoutineUpsertTool.TryParseNaturalSchedule(text, requested, out _)) return false;
        return requested.ScheduleKind == RoutineDbNames.ToDb(routine.ScheduleKind) &&
            (requested.TimeLocal == null || requested.TimeLocal == routine.TimeLocal) &&
            (requested.IntervalMinutes == null || requested.IntervalMinutes == routine.IntervalMinutes) &&
            (requested.DaysOfWeek == null || requested.DaysOfWeek == routine.DaysOfWeek);
    }

    private static SelfConfigException InvalidQuery() => new("query-not-in-request",
        "Copy a continuous phrase of exact public search words from the owner message. Nothing was saved.");
    private static SelfConfigException InvalidSchedule() => new("paid-search-schedule-mismatch",
        "Use the date or cadence requested by the owner. Nothing was saved.");
    private static SelfConfigException SourceMismatch() => new("source-mismatch",
        "The requested or configured search source changed or conflicts with the message. Nothing was saved.");
    internal static SelfConfigException StaleScope() => new("paid-search-scope-changed",
        "The source turn and target routine must match the current scope and saved settings. Nothing was saved.");

    private const RegexOptions TextOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex ScheduleStart = new("""
        \A(?:(?:buddy|бадди|пожалуйста|please)[,\s]+)*
        (?:(?:поставь|создай|добавь|настрой|установи|обнови)\s+(?:расписание|задачу|рутину)
        |запланируй|schedule|(?:create|set|update)\s+(?:a\s+)?(?:routine|schedule|task))\b
        """, TextOptions | RegexOptions.IgnorePatternWhitespace);
    private static readonly Regex Slot = new("""
        \b(?:
            (?:(?:на|on)\s+)?(?<day>сегодня|завтра|послезавтра|today|tomorrow|[0-9]{4}-[0-9]{2}-[0-9]{2})
            (?:\s+(?:(?:at|в)\s+)?(?<time>[0-9]{1,2}:[0-9]{2}))?
            |(?:ежедневно|каждый\ день|daily|every\ day|по\ будням|weekdays)(?:\s+(?:(?:at|в)\s+)?[0-9]{1,2}:[0-9]{2})?
            |(?:every|каждые)\s+[0-9]{1,4}\s+(?:minutes?|минут[а-я]*)
        )\b
        """, TextOptions | RegexOptions.IgnorePatternWhitespace);
    private static readonly Regex SearchClause = new("""
        \A(?:(?:чтобы|to|с|для|и|and)\s+)?
        (?:(?:выполни(?:ть)?|сделай|проведи|используй|использовать|run|do|use)\s+)?
        (?:(?<google>погугл(?:и|ите|ить))
          |(?<paid>платн(?:ый|ым|ого)\s+поиск(?:ом|а)?|paid\s+(?:web\s+)?search|xmlstock)
          |поищи(?:те)?|поиск(?:ом)?|искать|найди|найти|search|look\s+up)
        (?:\s+(?:через(?:\s+поиск)?|в|using|via|on|in)\s+
          (?<source>xmlstock|google|гугл\w*|(?:yandex|яндекс\w*)(?:\s+(?:xml|proxy|прокси))?))?
        (?:\s+(?:по\s+запросу|по\s+теме|для\s+поиска|запрос|for|query))?\z
        """, TextOptions | RegexOptions.IgnorePatternWhitespace);
    private static readonly Regex NoPaid = new("""
        \b(?:без\s+(?:оплаты|расходов|трат)|только\s+бесплатно|free\s+only
          |(?:without|no)\s+(?:payment|spending|paid\s+search)
          |не\s+(?:трать|плати|оплачивай|покупай|расходуй)
          |не\s+(?:(?:нужен|используй|делай)\s+)?(?:платн\w*\s+поиск\w*|xmlstock|погугл\w*)
          |do\s+not\s+(?:pay|spend|use\s+(?:paid\s+search|xmlstock))
          |(?:максимум|лимит(?:\s+поиска)?|бюджет(?:\s+поиска)?|search\s+budget|spending\s+cap|max(?:imum)?)
            \s*[:=]?\s*[0-9]+(?:[.,][0-9]+)?\s*(?:₽|рубл\w*|rubles?)
          |(?:платн\w*\s+поиск\w*|xmlstock)\s+не\s+нужен\b)
        """, TextOptions | RegexOptions.IgnorePatternWhitespace);
    private static readonly Regex PublicTerms = new(@"\A[\p{L}\p{M}\p{N} .,+_#:()&'’\-–]+\z", RegexOptions.CultureInvariant);
}
