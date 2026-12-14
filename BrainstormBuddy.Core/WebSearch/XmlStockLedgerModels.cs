namespace BrainstormBuddy.WebSearch;

public sealed record XmlStockBudgetLimits(
    int TaskRequests = 20,
    int DayRequests = 500,
    int MonthRequests = 5000,
    decimal DayRubles = 20m,
    decimal MonthRubles = 200m)
{
    internal const long MicrorublesPerRuble = 1_000_000;
    public const decimal MaximumRubles = 1_000_000_000m;

    public static bool IsSupportedRubles(decimal amount) => amount is >= 0 and <= MaximumRubles
        && decimal.Truncate(amount * MicrorublesPerRuble) == amount * MicrorublesPerRuble;

    internal bool IsValid => TaskRequests >= 0 && DayRequests >= 0 && MonthRequests >= 0
        && IsSupportedRubles(DayRubles) && IsSupportedRubles(MonthRubles);
}

/// <summary>Host-confirmed upper bound for this exact operation, including any optional feature.</summary>
public sealed record XmlStockPriceCeiling(
    decimal BaseRubles, DateTimeOffset ConfirmedAt, DateTimeOffset ValidUntil, decimal SurchargeRubles = 0m)
{
    internal bool IsValidAt(DateTimeOffset now) => ConfirmedAt <= now && now < ValidUntil
        && BaseRubles > 0 && XmlStockBudgetLimits.IsSupportedRubles(BaseRubles)
        && XmlStockBudgetLimits.IsSupportedRubles(SurchargeRubles)
        && BaseRubles + SurchargeRubles <= XmlStockBudgetLimits.MaximumRubles;
}

/// <summary>An additional, non-resetting shared test envelope. Never sourced from tool arguments.</summary>
public sealed record XmlStockQaBudget(string DatabasePath, int Requests = 100, decimal Rubles = 200m);

public sealed record XmlStockSpendPolicy(
    XmlStockBudgetLimits Limits, XmlStockPriceCeiling? Price, bool AllowPaid = true, int RoutineRequestLimit = 0,
    decimal RoutineRublesLimit = 0m, string? AccountScope = null);

/// <summary>Resolved by the host, not the model. Scopes must be stable and must not contain credentials.</summary>
public sealed record XmlStockExecutionContext(
    string RootTaskId, string VisibilityScope, string AccountScope, string Channel,
    XmlStockBudgetLimits Limits, XmlStockPriceCeiling? Price)
{
    public TimeZoneInfo? TimeZone { get; init; }
    public decimal RoutineRublesLimit { get; init; }
    public bool IsRoutine { get; init; }
    public int RoutineRequestLimit { get; init; }
    public bool StoreResults { get; init; } = true;
    public bool ForceRefresh { get; init; }
    public bool AllowPaid { get; init; } = true;
    // A receipt-only lookup must never create a job or resend a potentially billable query.
    internal bool PrepaidProxyRetrievalOnly { get; init; }

    /// <summary>A fresh human decision to risk another charge; never set for automatic retries.</summary>
    public bool AllowAmbiguousResend { get; init; }
    public Func<CancellationToken, ValueTask<XmlStockSpendPolicy>>? RefreshPolicy { get; init; }

    internal XmlStockSpendPolicy Snapshot => new(Limits, Price, AllowPaid, RoutineRequestLimit, RoutineRublesLimit, AccountScope);
    internal ValueTask<XmlStockSpendPolicy> GetPolicyAsync(CancellationToken ct) => RefreshPolicy?.Invoke(ct)
        ?? ValueTask.FromResult(Snapshot);
}

public sealed record XmlStockPeriodQuota(
    int Attempts, int AttemptLimit, decimal ChargedRubles, decimal UnknownRubles,
    decimal ReservedRubles, decimal RubleLimit)
{
    public int RequestsRemaining => Math.Max(0, AttemptLimit - Attempts);
    public decimal CommittedRubles => ChargedRubles + UnknownRubles + ReservedRubles;
    public decimal RublesRemaining => Math.Max(0, RubleLimit - CommittedRubles);
    public bool NearLimit => AttemptLimit > 0 && (decimal)Attempts / AttemptLimit >= 0.8m
        || RubleLimit > 0 && CommittedRubles / RubleLimit >= 0.8m;
}

public sealed record XmlStockCountQuota(int Attempts, int AttemptLimit)
{
    public int RequestsRemaining => Math.Max(0, AttemptLimit - Attempts);
    public bool NearLimit => AttemptLimit > 0 && (decimal)Attempts / AttemptLimit >= 0.8m;
}

public sealed record XmlStockQuota(
    XmlStockPeriodQuota Day, XmlStockPeriodQuota Month, string TimeZoneId, string DayKey, string MonthKey)
{
    public XmlStockCountQuota? Task { get; init; }
    public XmlStockPeriodQuota? Routine { get; init; }
    public XmlStockPeriodQuota? Goal { get; init; }
}

public sealed record XmlStockRootUsage(int Attempts, decimal ChargedRubles, decimal UnknownRubles, int CacheHits);

public enum XmlStockExecutionState { Completed, Pending, Blocked, Unknown, Cancelled }

public enum XmlStockBlockReason
{
    None, Disabled, RoutineDisabled, InvalidRequest, PriceUnconfirmed, InvalidLimits, QueueFull,
    DayRequests, MonthRequests, DayRubles, MonthRubles, TaskRequests, RoutineRequests, RoutineRubles, GoalRequests, GoalRubles,
    AmbiguousPreviousSend, CoolingDown, PendingNotFound, OriginalRequestRequired, PollNotDue, PollLimit,
    PollHalted, StorageUnavailable, PreviousProviderRejection, PreviousEmptyResult, PendingInAnotherTask,
}

/// <summary>The ledger's local estimate, not the provider balance or an invoice.</summary>
public sealed record XmlStockExecutionResult(
    XmlStockExecutionState State,
    XmlStockResponse? Response = null,
    XmlStockBlockReason BlockReason = XmlStockBlockReason.None,
    bool CacheHit = false,
    DateTimeOffset? AsOf = null,
    decimal EstimatedCharge = 0m,
    XmlStockQuota? Quota = null,
    string? PendingId = null,
    DateTimeOffset? NextPollAt = null)
{
    public XmlStockValidationError? ValidationError { get; init; }
}

public sealed record XmlStockLedgerEntry(
    DateTimeOffset At, string Channel, XmlStockService Service, string Operation, string State,
    bool PotentiallyBillable, decimal EstimatedRubles, string? Outcome);

public sealed record XmlStockPendingInfo(
    string Id, XmlStockService Service, DateTimeOffset CreatedAt, DateTimeOffset NextPollAt, bool AutomaticHalted);
