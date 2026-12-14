using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BrainstormBuddy.WebSearch;

/// <summary>Local admission, accounting, cache and continuation for the single-attempt XMLStock transport.</summary>
public sealed partial class XmlStockLedger
{
    private static readonly TimeSpan AutoPollWindow = TimeSpan.FromMinutes(5);
    private const int MaximumAutoPolls = 3;
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly string _leasePath;
    private readonly string _goalSchema;
    private readonly TimeProvider _time;
    private readonly XmlStockQaBudget? _qa;
    private readonly DispatchLane _lane;
    private readonly byte[] _identityKey;
    private readonly byte[] _payloadKey;

    public XmlStockLedger(string databasePath, TimeProvider? timeProvider = null, XmlStockQaBudget? qaBudget = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _databasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        _time = timeProvider ?? TimeProvider.System;
        var comparer = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        _goalSchema = "main";
        if (qaBudget is not null)
        {
            if (qaBudget.Requests is < 0 or > 100 || qaBudget.Rubles > 200m || !XmlStockBudgetLimits.IsSupportedRubles(qaBudget.Rubles))
                throw new ArgumentOutOfRangeException(nameof(qaBudget));
            ArgumentException.ThrowIfNullOrWhiteSpace(qaBudget.DatabasePath);
            _qa = qaBudget with { DatabasePath = Path.GetFullPath(qaBudget.DatabasePath) };
            Directory.CreateDirectory(Path.GetDirectoryName(_qa.DatabasePath)!);
            if (!string.Equals(_databasePath, _qa.DatabasePath, comparer)) _goalSchema = "goal";
        }
        _leasePath = (_qa?.DatabasePath ?? _databasePath) + ".xmlstock-dispatch";
        _lane = Lanes.GetOrAdd(_leasePath, static _ => new());
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath, Pooling = false, DefaultTimeout = 2, Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString();
        var key = Initialize();
        _identityKey = HMACSHA256.HashData(key, "XMLStock identity v1"u8);
        _payloadKey = HMACSHA256.HashData(key, "XMLStock cache v1"u8);
        CryptographicOperations.ZeroMemory(key);
    }

    public XmlStockQuota GetQuota(XmlStockBudgetLimits limits, TimeZoneInfo? timeZone = null)
        => GetQuota(new(limits, null), timeZone, null, false);

    public XmlStockQuota GetQuota(XmlStockExecutionContext context)
        => GetQuota(context.Snapshot, context.TimeZone, Root(context.RootTaskId), context.IsRoutine);

    private XmlStockQuota GetQuota(XmlStockSpendPolicy policy, TimeZoneInfo? zone, string? root, bool routine)
    {
        using var db = OpenRecoveredIfIdle();
        using var tx = db.BeginTransaction(deferred: true);
        return ReadQuota(db, tx, _time.GetUtcNow(), policy, zone, root, routine);
    }

    public XmlStockRootUsage GetRootUsage(string rootTaskId)
    {
        using var db = OpenRecoveredIfIdle();
        var tally = ReadTally(db, null, "WHERE root_key=$root AND state<>'reserved'", ("$root", Root(rootTaskId)));
        return new(tally.Attempts, Rubles(tally.Charged), Rubles(tally.Unknown), tally.CacheHits);
    }

    /// <summary>Recent local accounting events. No query text, credentials, or provider continuation ID.</summary>
    public IReadOnlyList<XmlStockLedgerEntry> GetStatistics(int limit = 50)
    {
        using var db = OpenRecoveredIfIdle();
        using var cmd = Command(db, null, """
            SELECT at_ms,channel,service,operation,state,paid_slot,
                CASE WHEN state IN ('sending','reserved') THEN upper_cost ELSE charged+uncertain END,outcome
            FROM xmlstock_calls ORDER BY at_ms DESC,rowid DESC LIMIT $limit
            """, ("$limit", Math.Clamp(limit, 0, 500)));
        using var r = cmd.ExecuteReader();
        var entries = new List<XmlStockLedgerEntry>();
        while (r.Read()) entries.Add(new(At(r.GetInt64(0)), r.GetString(1), (XmlStockService)r.GetInt32(2), r.GetString(3),
            r.GetString(4), r.GetBoolean(5), Rubles(r.GetInt64(6)), r.IsDBNull(7) ? null : r.GetString(7)));
        return entries;
    }

    public IReadOnlyList<XmlStockPendingInfo> GetPending(XmlStockExecutionContext context)
    {
        using var db = OpenRecoveredIfIdle();
        using var cmd = Command(db, null, """
            SELECT p.id,p.service,p.created_ms,p.next_ms,p.halted,
                (SELECT count(*) FROM xmlstock_calls c WHERE c.root_key=p.root_key AND c.automatic=1)
            FROM xmlstock_pending p WHERE p.scope_key=$scope AND p.is_routine=$routine
                AND (p.is_routine=0 OR p.root_key=$root) ORDER BY p.created_ms DESC LIMIT 100
            """, ("$scope", Scope(context)), ("$routine", context.IsRoutine ? 1 : 0), ("$root", Root(context.RootTaskId)));
        using var r = cmd.ExecuteReader();
        var pending = new List<XmlStockPendingInfo>();
        while (r.Read()) pending.Add(new(r.GetString(0), (XmlStockService)r.GetInt32(1), At(r.GetInt64(2)), At(r.GetInt64(3)),
            !r.IsDBNull(4) || r.GetInt32(5) >= MaximumAutoPolls || _time.GetUtcNow() >= At(r.GetInt64(2)).Add(AutoPollWindow)));
        return pending;
    }

    private SqliteConnection OpenRecoveredIfIdle()
    {
        var db = Open();
        try
        {
            using var lease = TryLease();
            if (lease is not null) Recover(db);
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    /// <summary>Execute one page/method, using only a host-resolved spend policy. Never re-sends a pending creation.</summary>
    public async Task<XmlStockExecutionResult> ExecuteAsync(XmlStockRequest request, XmlStockExecutionContext context,
        XmlStockClient client, XmlStockCredentials? credentials, CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!ValidIdentity(context)) return Block(XmlStockBlockReason.InvalidRequest);
            if (XmlStockClient.ValidateRequest(request) is { } validation)
                return Block(XmlStockBlockReason.InvalidRequest) with { ValidationError = validation };
            var scope = Scope(context);
            var canonical = CanonicalRequest(request);
            var key = new AccountingKey(Root(context.RootTaskId), scope, RequestKey(scope, canonical), Channel(context.Channel),
                Operation(request));
            var policy = await context.GetPolicyAsync(ct).ConfigureAwait(false);
            if (!SameAccount(context, policy)) return Block(XmlStockBlockReason.Disabled);
            CachedResult? observed;
            using (var db = Open())
            {
                observed = context.StoreResults ? ReadCache(db, key.Request, _time.GetUtcNow()) : null;
                if (observed is not null && !context.ForceRefresh)
                    return FromCache(db, request, context, policy, key, observed);
            }
            if (credentials is null) return Block(XmlStockBlockReason.Disabled);
            var deny = CheckPolicy(context, policy);
            if (deny != XmlStockBlockReason.None) return Block(deny);

            // Include the cache version being bypassed so a refresh cannot join an older cache read.
            var flightKey = key.Request + ":" + (observed?.Version ?? "new") + (context.StoreResults ? ":store" : ":volatile");
            var owner = new Flight(key.Root, context.IsRoutine);
            var flight = _lane.Flights.GetOrAdd(flightKey, owner);
            if (!ReferenceEquals(flight, owner))
            {
                var result = await flight.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
                if (result.PendingId is not null && !MayUsePending(flight.IsRoutine, flight.Root, context, key.Root))
                    return Block(XmlStockBlockReason.PendingInAnotherTask);
                if (result.State is not (XmlStockExecutionState.Blocked or XmlStockExecutionState.Cancelled))
                {
                    var current = await context.GetPolicyAsync(ct).ConfigureAwait(false);
                    if (!SameAccount(context, current)) return Block(XmlStockBlockReason.Disabled);
                    using var db = Open();
                    if (result.State != XmlStockExecutionState.Unknown)
                        RecordCacheHit(db, key, request.Service, _time.GetUtcNow());
                    return result with
                    {
                        Response = Clip(result.Response, request.MaxResults, sent: false),
                        CacheHit = result.State != XmlStockExecutionState.Unknown,
                        EstimatedCharge = 0,
                        Quota = ReadQuota(db, null, _time.GetUtcNow(), current, context.TimeZone, key.Root, context.IsRoutine),
                    };
                }
                // A different root or consent snapshot may admit this caller even when the leader never sent.
                var admitted = await RunSearchAsync(request, canonical, context, client, credentials, key, observed?.Version, ct)
                    .ConfigureAwait(false);
                return Clip(admitted, request.MaxResults);
            }
            try
            {
                var result = await RunSearchAsync(request, canonical, context, client, credentials, key, observed?.Version, ct)
                    .ConfigureAwait(false);
                owner.Completion.TrySetResult(result);
                return Clip(result, request.MaxResults);
            }
            catch (Exception ex) when (IsBoundaryFailure(ex, ct))
            {
                var result = BoundaryFailure(ex, ct);
                owner.Completion.TrySetResult(result);
                return result;
            }
            finally
            {
                _lane.Flights.TryRemove(flightKey, out _);
                // Even a bug in a host-provided policy callback must not strand other callers.
                owner.Completion.TrySetResult(Block(XmlStockBlockReason.StorageUnavailable));
            }
        }
        catch (Exception ex) when (IsBoundaryFailure(ex, ct)) { return BoundaryFailure(ex, ct); }
    }

    private async Task<XmlStockExecutionResult> RunSearchAsync(XmlStockRequest display, XmlStockRequest canonical,
        XmlStockExecutionContext context, XmlStockClient client, XmlStockCredentials credentials, AccountingKey key,
        string? observedVersion, CancellationToken ct)
    {
        using var permit = await _lane.EnterAsync(context.IsRoutine, ct).ConfigureAwait(false);
        if (permit is null) return Block(XmlStockBlockReason.QueueFull);
        using var lease = await TakeLeaseAsync(ct).ConfigureAwait(false);
        if (lease is null) return Block(XmlStockBlockReason.QueueFull);
        using var db = Open();
        Recover(db);

        var now = _time.GetUtcNow();
        var policy = await context.GetPolicyAsync(ct).ConfigureAwait(false);
        if (!SameAccount(context, policy)) return Block(XmlStockBlockReason.Disabled);
        if (context.StoreResults && ReadCache(db, key.Request, now) is { } cache
            && (!context.ForceRefresh || cache.Version != observedVersion))
            return FromCache(db, canonical, context, policy, key, cache);
        if (ReadPending(db, key.Request, key.Scope, byId: false) is { } queued)
            return MayUsePending(queued.IsRoutine, queued.Root, context, key.Root) ? PendingResult(queued)
                : Block(XmlStockBlockReason.PendingInAnotherTask);
        var previous = CheckPrevious(db, key, context.AllowAmbiguousResend, context.ForceRefresh);
        if (previous != XmlStockBlockReason.None)
            return StopBeforeSend(db, key, canonical.Service, Block(previous, TryQuota(db, policy, context, key.Root)));

        return await DispatchAsync(db, display, canonical, context, client, credentials, key, null, false, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Check exactly one existing job, and only once due. No timer survives cancellation or waits inside the model call.
    /// A host may schedule the next background check using NextPollAt, or offer a separate manual action.
    /// </summary>
    public async Task<XmlStockExecutionResult> ContinuePendingAsync(string pendingId, XmlStockRequest? originalRequest,
        XmlStockExecutionContext context, XmlStockClient client, XmlStockCredentials credentials, bool manual,
        CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(pendingId, "N", out _) || !ValidIdentity(context))
                return Block(XmlStockBlockReason.PendingNotFound);
            var scope = Scope(context);
            using var permit = await _lane.EnterAsync(!manual || context.IsRoutine, ct).ConfigureAwait(false);
            if (permit is null) return Block(XmlStockBlockReason.QueueFull);
            using var lease = await TakeLeaseAsync(ct).ConfigureAwait(false);
            if (lease is null) return Block(XmlStockBlockReason.QueueFull);
            using var db = Open();
            Recover(db);
            var pending = ReadPending(db, pendingId, scope, byId: true);
            if (pending is null || !MayUsePending(pending.IsRoutine, pending.Root, context, Root(context.RootTaskId)))
                return Block(XmlStockBlockReason.PendingNotFound);
            if (context.PrepaidProxyRetrievalOnly && (pending.Service != XmlStockService.YandexProxy ||
                pending.Data.Continuation.Kind != XmlStockQueueKind.ProxyDelayed || pending.Data.Continuation.PollMayBeBilled))
                return Block(XmlStockBlockReason.InvalidRequest);
            if (PollGuard(db, pending, context, manual, _time.GetUtcNow()) is { } stop) return stop;
            var display = pending.Data.Request;
            if (originalRequest is not null)
            {
                if (XmlStockClient.ValidateRequest(originalRequest) is not null
                    || RequestKey(scope, CanonicalRequest(originalRequest)) != pending.RequestKey)
                    return Block(XmlStockBlockReason.InvalidRequest);
                display = originalRequest;
            }
            else if (!pending.Data.HasOriginal && pending.Data.Continuation.Kind != XmlStockQueueKind.ProxyDelayed)
                return Block(XmlStockBlockReason.OriginalRequestRequired);
            var key = new AccountingKey(pending.Root, scope, pending.RequestKey, Channel(context.Channel), Operation(display) + ":poll");
            var result = await DispatchAsync(db, display, CanonicalRequest(display), context, client, credentials, key, pending, manual, ct)
                .ConfigureAwait(false);
            return Clip(result, display.MaxResults);
        }
        catch (Exception ex) when (IsBoundaryFailure(ex, ct)) { return BoundaryFailure(ex, ct); }
    }

    private XmlStockExecutionResult? PollGuard(SqliteConnection db, PendingRow pending,
        XmlStockExecutionContext context, bool manual, DateTimeOffset now)
    {
        if (pending.Halted == "unknown" && (!manual || (pending.Data.Continuation.PollMayBeBilled && !context.AllowAmbiguousResend)))
            return PendingResult(pending, XmlStockBlockReason.PollHalted);
        if (pending.Halted is not null && !manual) return PendingResult(pending, XmlStockBlockReason.PollHalted);
        if (!manual && (now >= pending.Created.Add(AutoPollWindow) || AutoPolls(db, pending.Root) >= MaximumAutoPolls))
            return PendingResult(pending, XmlStockBlockReason.PollLimit);
        if (now < pending.Next) return PendingResult(pending, XmlStockBlockReason.PollNotDue);
        return null;
    }

    private async Task<XmlStockExecutionResult> DispatchAsync(SqliteConnection db, XmlStockRequest display, XmlStockRequest request,
        XmlStockExecutionContext context, XmlStockClient client, XmlStockCredentials credentials, AccountingKey key,
        PendingRow? pending, bool manual, CancellationToken ct)
    {
        var (rate, pause) = ReadRate(db, request.Service);
        var now = _time.GetUtcNow();
        if (pause > now) return Block(XmlStockBlockReason.CoolingDown) with { NextPollAt = pause, PendingId = pending?.Id };
        if (rate is { } notBefore && notBefore > now) await Task.Delay(notBefore - now, _time, ct).ConfigureAwait(false);
        var policy = await context.GetPolicyAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        now = _time.GetUtcNow();
        var deny = CheckPolicy(context, policy);
        if (deny != XmlStockBlockReason.None) return StopBeforeSend(db, key, request.Service, Block(deny));
        if (pending is not null && PollGuard(db, pending, context, manual, now) is { } stop) return stop;
        var canBill = pending is null || pending.Data.Continuation.PollMayBeBilled;
        if (canBill && request.AiOverview && policy.Price?.SurchargeRubles is not > 0)
            return StopBeforeSend(db, key, request.Service, Block(XmlStockBlockReason.PriceUnconfirmed, TryQuota(db, policy, context, key.Root)));
        if (context.PrepaidProxyRetrievalOnly && canBill) return Block(XmlStockBlockReason.InvalidRequest);
        var (reservation, blocked) = Reserve(db, now, key, request.Service, context, policy, canBill, pending, manual);
        if (reservation is null) return StopBeforeSend(db, key, request.Service, blocked!);
        if (ct.IsCancellationRequested)
        {
            Undo(db, reservation);
            return Cancelled();
        }
        MarkSending(db, reservation, request.Service, now);
        if (ct.IsCancellationRequested)
        {
            Undo(db, reservation);
            return Cancelled();
        }

        XmlStockResponse? response;
        try
        {
            if (pending is null)
                response = await client.SendAsync(request, credentials, ct).ConfigureAwait(false);
            else if (!manual)
            {
                // Include the HTTP operation in the original five-minute automatic budget.
                var left = pending.Created.Add(AutoPollWindow) - _time.GetUtcNow();
                if (left <= TimeSpan.Zero)
                {
                    Undo(db, reservation);
                    return PendingResult(pending, XmlStockBlockReason.PollLimit);
                }
                using var deadline = new CancellationTokenSource(left, _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
                response = await client.PollAsync(request, credentials, pending.Data.Continuation, linked.Token).ConfigureAwait(false);
            }
            else response = await client.PollAsync(request, credentials, pending.Data.Continuation, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or TimeoutException)
        {
            // Once the transport is entered an exception cannot prove that the request was not received.
            response = null;
        }

        try
        {
            var ended = _time.GetUtcNow();
            if (response is { WasSent: false })
            {
                Undo(db, reservation);
                return response.Status == XmlStockStatus.Cancelled ? Cancelled()
                    : new(XmlStockExecutionState.Completed, response with { Pending = null }, AsOf: ended,
                        Quota: TryQuota(db, policy, context, key.Root));
            }
            var continuation = response?.Pending;
            if (pending is not null && continuation is not null &&
                (continuation.Kind != pending.Data.Continuation.Kind || continuation.RequestId != pending.Data.Continuation.RequestId))
                continuation = null; // Never switch the existing provider job to a different ID or mode.
            var pendingResponse = response?.Status == XmlStockStatus.Pending;
            var ambiguous = response is null || response.Billing == XmlStockBilling.Unknown || (pendingResponse && continuation is null);
            long charged = 0, unknown = 0;
            if (ambiguous) unknown = reservation.Upper;
            else if (response is { Billing: XmlStockBilling.Billed })
            {
                charged = reservation.Upper;
                if (request.AiOverview && response.AiCharge != XmlStockAiCharge.Present)
                {
                    charged = reservation.Base;
                    if (response.AiCharge != XmlStockAiCharge.Absent)
                    {
                        unknown = reservation.Upper - reservation.Base;
                        ambiguous = unknown > 0;
                    }
                }
            }
            var pauseUntil = CoolDownUntil(response, ended);
            var next = UpdatePending(pending, continuation, response, display, key, context, now, ended, pauseUntil, ambiguous);
            var sanitized = response is null ? null : response with { Pending = null, AsOf = ended };
            var cache = context.StoreResults && !ambiguous && (sanitized?.Status is XmlStockStatus.Success or XmlStockStatus.Empty)
                ? sanitized : null;
            Settle(db, reservation, key, request.Service, ended, response, charged, unknown, ambiguous, pauseUntil,
                pending, next, cache, CacheTtl(request));
            var state = ambiguous ? XmlStockExecutionState.Unknown
                : response?.Status == XmlStockStatus.Cancelled ? XmlStockExecutionState.Cancelled
                : pendingResponse && next is not null ? XmlStockExecutionState.Pending : XmlStockExecutionState.Completed;
            return new(state, sanitized, AsOf: ended, EstimatedCharge: Rubles(charged + unknown),
                Quota: TryQuota(db, policy, context, key.Root), PendingId: next?.Id, NextPollAt: next?.Next ?? pauseUntil);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            // Sending was committed. On the next open recovery must classify it at the upper bound.
            return new(XmlStockExecutionState.Unknown, BlockReason: XmlStockBlockReason.StorageUnavailable,
                AsOf: _time.GetUtcNow(), EstimatedCharge: Rubles(reservation.Upper), PendingId: pending?.Id);
        }
    }

    private static PendingRow? UpdatePending(PendingRow? prior, XmlStockPending? continuation, XmlStockResponse? outcome,
        XmlStockRequest display, AccountingKey key, XmlStockExecutionContext context, DateTimeOffset started,
        DateTimeOffset now, DateTimeOffset? pauseUntil, bool ambiguous)
    {
        if (outcome?.Status == XmlStockStatus.Pending && continuation is not null)
        {
            var next = now.Add(PollDelay(continuation, prior is null));
            if (pauseUntil is { } retryAt && retryAt > next) next = retryAt;
            var data = prior is null
                ? new PendingPayload(continuation, context.StoreResults ? display : display with { Query = "", PublicImageUrl = null }, context.StoreResults)
                : prior.Data with { Continuation = continuation };
            return new(prior?.Id ?? Guid.NewGuid().ToString("N"), key.Request, key.Root, key.Scope, display.Service,
                context.IsRoutine, prior?.Created ?? started, next, ambiguous ? "unknown" : null, data);
        }
        if (prior is null || outcome?.Status is XmlStockStatus.Success or XmlStockStatus.Empty or XmlStockStatus.QueueExpired)
            return null;
        var later = now.Add(PollDelay(prior.Data.Continuation, first: false));
        if (pauseUntil is { } resumeAt && resumeAt > later) later = resumeAt;
        return prior with { Next = later, Halted = ambiguous ? "unknown" : "provider" };
    }

    private static TimeSpan PollDelay(XmlStockPending pending, bool first)
    {
        var required = pending.Kind switch
        {
            XmlStockQueueKind.ProxyHybrid when first => TimeSpan.FromSeconds(30),
            XmlStockQueueKind.LiveTurbo => TimeSpan.FromSeconds(20),
            _ => TimeSpan.FromMinutes(1),
        };
        var published = first ? pending.MinimumFirstPollDelay : pending.MinimumNextPollDelay;
        return published > required ? published : required;
    }

    private static DateTimeOffset? CoolDownUntil(XmlStockResponse? response, DateTimeOffset now)
    {
        if (response is null || !(response.HttpStatus is 429 or 503 || response.ProviderCode == 55
            || response.Status == XmlStockStatus.Throttled)) return null;
        var retry = response.RetryAfter ?? TimeSpan.FromMinutes(1);
        if (retry < DispatchSpacing) retry = DispatchSpacing;
        return retry < DateTimeOffset.MaxValue - now ? now.Add(retry) : DateTimeOffset.MaxValue;
    }

    private static bool ValidIdentity(XmlStockExecutionContext c) => !string.IsNullOrWhiteSpace(c.RootTaskId)
        && !string.IsNullOrWhiteSpace(c.VisibilityScope) && !string.IsNullOrWhiteSpace(c.AccountScope);
    private static bool SameAccount(XmlStockExecutionContext c, XmlStockSpendPolicy p)
        => p.AccountScope is null || string.Equals(c.AccountScope, p.AccountScope, StringComparison.Ordinal);

    private static bool MayUsePending(bool routine, string originalRoot, XmlStockExecutionContext context, string root)
        => routine == context.IsRoutine && (!routine || originalRoot == root);

    private static XmlStockBlockReason CheckPolicy(XmlStockExecutionContext c, XmlStockSpendPolicy p)
    {
        if (!p.AllowPaid || !SameAccount(c, p)) return XmlStockBlockReason.Disabled;
        if (!p.Limits.IsValid || (c.IsRoutine && (p.RoutineRequestLimit < 0 || !XmlStockBudgetLimits.IsSupportedRubles(p.RoutineRublesLimit))))
            return XmlStockBlockReason.InvalidLimits;
        if (c.IsRoutine && (p.RoutineRequestLimit == 0 || p.RoutineRublesLimit == 0)) return XmlStockBlockReason.RoutineDisabled;
        return XmlStockBlockReason.None;
    }

    private static XmlStockRequest CanonicalRequest(XmlStockRequest request) => request with
    {
        Query = request.Query?.Trim() ?? "",
        MaxResults = request.Service == XmlStockService.Wordstat ? 2000 : 100,
        WordstatRegions = request.WordstatRegions.IsDefault ? [] : request.WordstatRegions,
        GroupBy = request.GroupBy ?? (request.Service switch
        {
            XmlStockService.YandexProxy => 10,
            XmlStockService.Wordstat when request.WordstatMethod == XmlStockWordstatMethod.Words => 50,
            _ => (int?)null,
        }),
    };

    private string Tag<T>(T value) => Convert.ToHexString(HMACSHA256.HashData(_identityKey, JsonSerializer.SerializeToUtf8Bytes(value)));
    private string Root(string root) => Tag(new { domain = "root", root });
    private string Scope(XmlStockExecutionContext c) => Tag(new { c.VisibilityScope, c.AccountScope });
    private string RequestKey(string scope, XmlStockRequest request) => Tag(new { scope, request });
    private static string Channel(string channel) => channel is { Length: > 0 and <= 32 }
        && channel.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') ? channel : "other";
    private static string Operation(XmlStockRequest request) => request.Service == XmlStockService.Wordstat ? request.WordstatMethod.ToString()
        : request.Kind + (request.AiOverview ? ":ai" : request.Turbo ? ":turbo" : "");
    private static TimeSpan CacheTtl(XmlStockRequest request) => request.Service == XmlStockService.Wordstat ? TimeSpan.FromHours(6)
        : request.Kind == XmlStockSearchKind.News ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(15);

    private XmlStockExecutionResult FromCache(SqliteConnection db, XmlStockRequest request, XmlStockExecutionContext context,
        XmlStockSpendPolicy policy, AccountingKey key, CachedResult cache)
    {
        RecordCacheHit(db, key, request.Service, _time.GetUtcNow());
        return new(XmlStockExecutionState.Completed, Clip(cache.Response, request.MaxResults, sent: false), CacheHit: true,
            AsOf: cache.Response.AsOf, Quota: TryQuota(db, policy, context, key.Root));
    }

    private XmlStockExecutionResult StopBeforeSend(SqliteConnection db, AccountingKey key, XmlStockService service,
        XmlStockExecutionResult stop)
    {
        RecordLocalEvent(db, key, service, _time.GetUtcNow(), "blocked", stop.BlockReason.ToString());
        return stop;
    }

    private XmlStockQuota? TryQuota(SqliteConnection db, XmlStockSpendPolicy policy, XmlStockExecutionContext context, string root)
    {
        try { return ReadQuota(db, null, _time.GetUtcNow(), policy, context.TimeZone, root, context.IsRoutine); }
        catch (Exception ex) when (IsStorageFailure(ex)) { return null; }
    }

    private static XmlStockExecutionResult Clip(XmlStockExecutionResult result, int max)
        => result with { Response = Clip(result.Response, max) };

    private static XmlStockResponse? Clip(XmlStockResponse? response, int max, bool? sent = null)
    {
        if (response is null) return null;
        if (response.Returned > max)
            response = response.Statistics is { } stats
                ? response with { Statistics = stats with { Rows = stats.Rows.Take(max).ToArray() }, Truncated = true }
                : response with { Results = response.Results.Take(max).ToArray(), Truncated = true };
        return sent is false ? response with { WasSent = false, Billing = XmlStockBilling.NotBilled } : response;
    }

    private static XmlStockExecutionResult PendingResult(PendingRow row, XmlStockBlockReason reason = XmlStockBlockReason.None)
        => new(XmlStockExecutionState.Pending, BlockReason: reason, AsOf: row.Created, PendingId: row.Id, NextPollAt: row.Next);
    private static XmlStockExecutionResult Block(XmlStockBlockReason reason, XmlStockQuota? quota = null)
        => new(XmlStockExecutionState.Blocked, BlockReason: reason, Quota: quota);
    private static XmlStockExecutionResult Cancelled() => new(XmlStockExecutionState.Cancelled);
    private static bool IsStorageFailure(Exception ex)
        => ex is SqliteException or IOException or UnauthorizedAccessException or CryptographicException or JsonException;
    private static bool IsBoundaryFailure(Exception ex, CancellationToken ct)
        => IsStorageFailure(ex) || (ex is OperationCanceledException && ct.IsCancellationRequested);
    private static XmlStockExecutionResult BoundaryFailure(Exception ex, CancellationToken ct)
        => ex is OperationCanceledException && ct.IsCancellationRequested ? Cancelled() : Block(XmlStockBlockReason.StorageUnavailable);
}
