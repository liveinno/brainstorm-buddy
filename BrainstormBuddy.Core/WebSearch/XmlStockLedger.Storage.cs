using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BrainstormBuddy.WebSearch;

public sealed partial class XmlStockLedger
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS xmlstock_meta (name TEXT PRIMARY KEY, value BLOB NOT NULL);
        CREATE TABLE IF NOT EXISTS xmlstock_calls (
            id TEXT PRIMARY KEY, at_ms INTEGER NOT NULL, root_key TEXT NOT NULL, scope_key TEXT NOT NULL,
            channel TEXT NOT NULL, service INTEGER NOT NULL, operation TEXT NOT NULL, request_key TEXT NOT NULL,
            paid_slot INTEGER NOT NULL, upper_cost INTEGER NOT NULL, charged INTEGER NOT NULL DEFAULT 0,
            uncertain INTEGER NOT NULL DEFAULT 0, state TEXT NOT NULL, outcome TEXT,
            pending_id TEXT, automatic INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS ix_xmlstock_calls_time ON xmlstock_calls(at_ms);
        CREATE INDEX IF NOT EXISTS ix_xmlstock_calls_root ON xmlstock_calls(root_key);
        CREATE INDEX IF NOT EXISTS ix_xmlstock_calls_key ON xmlstock_calls(request_key);
        CREATE TABLE IF NOT EXISTS xmlstock_cache (
            request_key TEXT PRIMARY KEY, call_id TEXT NOT NULL, expires_ms INTEGER NOT NULL, response BLOB NOT NULL
        );
        CREATE TABLE IF NOT EXISTS xmlstock_pending (
            id TEXT PRIMARY KEY, request_key TEXT NOT NULL UNIQUE, root_key TEXT NOT NULL, scope_key TEXT NOT NULL,
            service INTEGER NOT NULL, is_routine INTEGER NOT NULL, created_ms INTEGER NOT NULL,
            next_ms INTEGER NOT NULL, halted TEXT, data BLOB NOT NULL
        );
        """;

    private const string TallySql = """
        SELECT coalesce(sum(paid_slot),0), coalesce(sum(charged),0), coalesce(sum(uncertain),0),
            coalesce(sum(CASE WHEN state IN ('reserved','sending') THEN upper_cost ELSE 0 END),0),
            count(CASE WHEN state = 'cache' THEN 1 END)
        FROM xmlstock_calls
        """;

    private readonly record struct Tally(int Attempts, long Charged, long Unknown, long Reserved, int CacheHits)
    {
        public long Committed => Charged + Unknown + Reserved;
        public XmlStockPeriodQuota ToQuota(int requestLimit, decimal rubleLimit) => new(
            Attempts, requestLimit, Rubles(Charged), Rubles(Unknown), Rubles(Reserved), rubleLimit);
    }

    private sealed record AccountingKey(string Root, string Scope, string Request, string Channel, string Operation);
    private sealed record Reservation(string Id, bool PaidSlot, long Base, long Upper);
    private sealed record CachedResult(string Version, XmlStockResponse Response);
    private sealed record PendingPayload(XmlStockPending Continuation, XmlStockRequest Request, bool HasOriginal);
    private sealed record PendingRow(string Id, string RequestKey, string Root, string Scope,
        XmlStockService Service, bool IsRoutine, DateTimeOffset Created, DateTimeOffset Next, string? Halted, PendingPayload Data);

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        try
        {
            db.Open();
            if (_qa is not null && _goalSchema != "main")
            {
                using var attach = Command(db, null, "ATTACH DATABASE $path AS goal", ("$path", _qa.DatabasePath));
                attach.ExecuteNonQuery();
            }
            // FULL on both files, and rollback mode (not WAL), keeps the QA/local reservation
            // atomic even across power loss in an SQLite multi-database commit.
            Execute(db, null, "PRAGMA main.synchronous=FULL");
            if (_goalSchema == "goal") Execute(db, null, "PRAGMA goal.synchronous=FULL");
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private byte[] Initialize()
    {
        using var db = Open();
        foreach (var schema in _goalSchema == "goal" ? new[] { "main", "goal" } : new[] { "main" })
        {
            using var mode = Command(db, null, $"PRAGMA {schema}.journal_mode=DELETE");
            if (!string.Equals(mode.ExecuteScalar() as string, "delete", StringComparison.OrdinalIgnoreCase))
                throw new IOException("XMLStock requires a rollback journal for durable accounting.");
        }
        using var tx = db.BeginTransaction(deferred: false);
        Execute(db, tx, Schema);
        Execute(db, tx, $"""
            CREATE TABLE IF NOT EXISTS {_goalSchema}.xmlstock_throttle (
                service INTEGER PRIMARY KEY, last_send INTEGER NOT NULL, cooldown INTEGER NOT NULL
            );
            """);
        if (_qa is not null)
            Execute(db, tx, $"""
                CREATE TABLE IF NOT EXISTS {_goalSchema}.qa_reservations (
                    id TEXT PRIMARY KEY, service TEXT NOT NULL, max_microrub INTEGER NOT NULL,
                    state TEXT NOT NULL, utc TEXT NOT NULL
                );
                """);
        using var get = Command(db, tx, "SELECT value FROM xmlstock_meta WHERE name='local_key'");
        var saved = get.ExecuteScalar() as byte[];
        byte[] key;
        if (OperatingSystem.IsWindows())
        {
            key = saved is not null ? ProtectedData.Unprotect(saved, null, DataProtectionScope.CurrentUser)
                : RandomNumberGenerator.GetBytes(32);
            if (saved is null)
                SaveKey(db, tx, ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
        }
        else
        {
            // Keep the Unix key out of the journal and readable only by the OS account.
            var keyPath = _databasePath + ".key";
            if (!File.Exists(keyPath) && saved is null)
            {
                using var file = new FileStream(keyPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                });
                file.Write(RandomNumberGenerator.GetBytes(32));
                file.Flush(flushToDisk: true);
            }
            key = File.ReadAllBytes(keyPath);
            var check = SHA256.HashData(key);
            if (saved is null) SaveKey(db, tx, check);
            else if (!CryptographicOperations.FixedTimeEquals(saved, check))
                throw new CryptographicException("The XMLStock accounting key does not match this database.");
        }
        tx.Commit();
        return key;
    }

    private static void SaveKey(SqliteConnection db, SqliteTransaction tx, byte[] protectedKey) =>
        Execute(db, tx, "INSERT INTO xmlstock_meta(name,value) VALUES ('local_key',$value)", ("$value", protectedKey));

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] args)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static void Execute(SqliteConnection db, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] args)
    {
        using var cmd = Command(db, tx, sql, args);
        cmd.ExecuteNonQuery();
    }

    private string QaTable => _goalSchema + ".qa_reservations";
    private string RateTable => _goalSchema + ".xmlstock_throttle";
    private static long Micros(decimal value) => (long)(value * XmlStockBudgetLimits.MicrorublesPerRuble);
    private static decimal Rubles(long value) => (decimal)value / XmlStockBudgetLimits.MicrorublesPerRuble;
    private static long Stamp(DateTimeOffset utc) => utc.ToUnixTimeMilliseconds();
    private static DateTimeOffset At(long timestamp) => DateTimeOffset.FromUnixTimeMilliseconds(timestamp);

    private static Tally ReadTally(SqliteConnection db, SqliteTransaction? tx, string where,
        params (string Name, object? Value)[] args)
    {
        using var cmd = Command(db, tx, TallySql + " " + where, args);
        using var r = cmd.ExecuteReader();
        r.Read();
        return new(r.GetInt32(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt32(4));
    }

    private Tally ReadGoal(SqliteConnection db, SqliteTransaction? tx)
    {
        // Every pre-existing smoke row and every potentially billable call counts at its
        // full upper bound. Never infer a refund from a caller's QA outcome label.
        using var cmd = Command(db, tx, $"""
            SELECT count(*),
                coalesce(sum(CASE WHEN state IN ('reserved','sent','pending','unknown') THEN 0 ELSE max_microrub END),0),
                coalesce(sum(CASE WHEN state='unknown' THEN max_microrub ELSE 0 END),0),
                coalesce(sum(CASE WHEN state IN ('reserved','sent','pending') THEN max_microrub ELSE 0 END),0),
                count(CASE WHEN typeof(max_microrub)<>'integer' OR max_microrub<0 THEN 1 END)
            FROM {QaTable}
            """);
        using var r = cmd.ExecuteReader();
        r.Read();
        if (r.GetInt32(4) > 0) throw new InvalidDataException("Invalid XMLStock QA accounting data.");
        return new(r.GetInt32(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), 0);
    }

    private static DateTimeOffset DayStart(DateTime date, TimeZoneInfo zone)
    {
        // Some zones transition at midnight, including skipping a whole date.
        while (zone.IsInvalidTime(date)) date = date.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(date) ? zone.GetAmbiguousTimeOffsets(date).Max() : zone.GetUtcOffset(date);
        return new(date, offset);
    }

    private XmlStockQuota ReadQuota(SqliteConnection db, SqliteTransaction? tx, DateTimeOffset now,
        XmlStockSpendPolicy policy, TimeZoneInfo? timeZone, string? root = null, bool isRoutine = false)
    {
        var zone = timeZone ?? TimeZoneInfo.Local;
        var date = TimeZoneInfo.ConvertTime(now, zone).Date;
        var month = date.AddDays(1 - date.Day);
        const string period = "WHERE at_ms >= $start AND at_ms < $end";
        Tally Window(DateTime start, DateTime end) => ReadTally(db, tx, period,
            ("$start", Stamp(DayStart(start, zone))), ("$end", Stamp(DayStart(end, zone))));
        var task = root is null ? default : ReadTally(db, tx, "WHERE root_key=$root", ("$root", root));
        return new(Window(date, date.AddDays(1)).ToQuota(policy.Limits.DayRequests, policy.Limits.DayRubles),
            Window(month, month.AddMonths(1)).ToQuota(policy.Limits.MonthRequests, policy.Limits.MonthRubles),
            zone.Id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), month.ToString("yyyy-MM", CultureInfo.InvariantCulture))
        {
            Task = root is null ? null : new(task.Attempts, policy.Limits.TaskRequests),
            Routine = isRoutine ? task.ToQuota(policy.RoutineRequestLimit, policy.RoutineRublesLimit) : null,
            Goal = _qa is null ? null : ReadGoal(db, tx).ToQuota(_qa.Requests, _qa.Rubles),
        };
    }

    private static XmlStockBlockReason CheckCaps(XmlStockQuota quota, long upper)
    {
        if (quota.Task?.RequestsRemaining == 0) return XmlStockBlockReason.TaskRequests;
        if (quota.Routine is { RequestsRemaining: 0 }) return XmlStockBlockReason.RoutineRequests;
        if (quota.Day.RequestsRemaining == 0) return XmlStockBlockReason.DayRequests;
        if (quota.Month.RequestsRemaining == 0) return XmlStockBlockReason.MonthRequests;
        if (quota.Goal is { RequestsRemaining: 0 }) return XmlStockBlockReason.GoalRequests;
        var rubles = Rubles(upper);
        if (quota.Routine is { } routine && rubles > routine.RublesRemaining) return XmlStockBlockReason.RoutineRubles;
        if (rubles > quota.Day.RublesRemaining) return XmlStockBlockReason.DayRubles;
        if (rubles > quota.Month.RublesRemaining) return XmlStockBlockReason.MonthRubles;
        if (quota.Goal is { } goal && rubles > goal.RublesRemaining) return XmlStockBlockReason.GoalRubles;
        return XmlStockBlockReason.None;
    }

    private (Reservation? Held, XmlStockExecutionResult? Blocked) Reserve(SqliteConnection db, DateTimeOffset now,
        AccountingKey key, XmlStockService service, XmlStockExecutionContext context, XmlStockSpendPolicy policy,
        bool canBill, PendingRow? pending, bool manual)
    {
        using var tx = db.BeginTransaction(deferred: false);
        var quota = ReadQuota(db, tx, now, policy, context.TimeZone, key.Root, context.IsRoutine);
        var price = policy.Price;
        if (canBill && (price is null || !price.IsValidAt(now)))
            return (null, Block(XmlStockBlockReason.PriceUnconfirmed, quota));
        var r = new Reservation(Guid.NewGuid().ToString("N"), canBill,
            canBill ? Micros(price!.BaseRubles) : 0, canBill ? Micros(price!.BaseRubles + price.SurchargeRubles) : 0);
        var reason = canBill ? CheckCaps(quota, r.Upper) : XmlStockBlockReason.None;
        if (reason != XmlStockBlockReason.None) return (null, Block(reason, quota));
        Execute(db, tx, """
            INSERT INTO xmlstock_calls(id,at_ms,root_key,scope_key,channel,service,operation,request_key,
                paid_slot,upper_cost,state,pending_id,automatic)
            VALUES ($id,$now,$root,$scope,$channel,$service,$op,$key,$paid,$upper,'reserved',$pending,$auto)
            """, ("$id", r.Id), ("$now", Stamp(now)), ("$root", key.Root), ("$scope", key.Scope),
            ("$channel", key.Channel), ("$service", (int)service), ("$op", key.Operation), ("$key", key.Request),
            ("$paid", canBill ? 1 : 0), ("$upper", r.Upper), ("$pending", pending?.Id),
            ("$auto", pending is not null && !manual ? 1 : 0));
        if (canBill && _qa is not null)
            Execute(db, tx, $"INSERT INTO {QaTable} VALUES ($id,$service,$upper,'reserved',$utc)",
                ("$id", r.Id), ("$service", service.ToString()), ("$upper", r.Upper), ("$utc", now.ToString("O")));
        tx.Commit();
        return (r, null);
    }

    private (DateTimeOffset? Rate, DateTimeOffset? Cooldown) ReadRate(SqliteConnection db, XmlStockService service)
    {
        using var cmd = Command(db, null, $"SELECT last_send,cooldown FROM {RateTable} WHERE service=$service",
            ("$service", (int)service));
        using var r = cmd.ExecuteReader();
        return r.Read() ? (At(r.GetInt64(0)).Add(DispatchSpacing), At(r.GetInt64(1))) : (null, null);
    }

    private void MarkSending(SqliteConnection db, Reservation reservation, XmlStockService service, DateTimeOffset now)
    {
        using var tx = db.BeginTransaction(deferred: false);
        Execute(db, tx, "UPDATE xmlstock_calls SET state='sending',at_ms=$now WHERE id=$id",
            ("$now", Stamp(now)), ("$id", reservation.Id));
        if (_qa is not null && reservation.PaidSlot)
            Execute(db, tx, $"UPDATE {QaTable} SET state='sent' WHERE id=$id", ("$id", reservation.Id));
        Execute(db, tx, $"""
            INSERT INTO {RateTable}(service,last_send,cooldown) VALUES ($service,$now,0)
            ON CONFLICT(service) DO UPDATE SET last_send=excluded.last_send
            """, ("$service", (int)service), ("$now", Stamp(now)));
        tx.Commit();
    }

    private void Undo(SqliteConnection db, Reservation reservation)
    {
        using var tx = db.BeginTransaction(deferred: false);
        if (_qa is not null && reservation.PaidSlot)
            Execute(db, tx, $"DELETE FROM {QaTable} WHERE id=$id AND state IN ('reserved','sent')", ("$id", reservation.Id));
        Execute(db, tx, "DELETE FROM xmlstock_calls WHERE id=$id AND state IN ('reserved','sending')", ("$id", reservation.Id));
        tx.Commit();
    }

    // Called only under the same exclusive OS lease used to make an HTTP call. A row left
    // in 'sending' is ambiguous, not a failed/retryable request. 'reserved' never crossed it.
    private void Recover(SqliteConnection db)
    {
        using var tx = db.BeginTransaction(deferred: false);
        if (_qa is not null)
        {
            Execute(db, tx, $"DELETE FROM {QaTable} WHERE id IN (SELECT id FROM xmlstock_calls WHERE state='reserved')");
            Execute(db, tx, $"UPDATE {QaTable} SET state='unknown' WHERE id IN (SELECT id FROM xmlstock_calls WHERE state='sending')");
        }
        Execute(db, tx, "DELETE FROM xmlstock_calls WHERE state='reserved'");
        Execute(db, tx, """
            UPDATE xmlstock_pending SET halted='unknown' WHERE id IN
                (SELECT pending_id FROM xmlstock_calls WHERE state='sending' AND pending_id IS NOT NULL);
            UPDATE xmlstock_calls SET uncertain=upper_cost,state='unknown',outcome='Interrupted'
                WHERE state='sending';
            """);
        tx.Commit();
    }

    private CachedResult? ReadCache(SqliteConnection db, string key, DateTimeOffset now)
    {
        using var cmd = Command(db, null, "SELECT call_id,response FROM xmlstock_cache WHERE request_key=$key AND expires_ms>$now",
            ("$key", key), ("$now", Stamp(now)));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new(r.GetString(0), Unseal<XmlStockResponse>((byte[])r.GetValue(1), key)) : null;
    }

    private static void RecordCacheHit(SqliteConnection db, AccountingKey key, XmlStockService service, DateTimeOffset now)
        => RecordLocalEvent(db, key, service, now, "cache");

    private static void RecordLocalEvent(SqliteConnection db, AccountingKey key, XmlStockService service,
        DateTimeOffset now, string state, string? outcome = null)
        => Execute(db, null, """
            INSERT INTO xmlstock_calls(id,at_ms,root_key,scope_key,channel,service,operation,request_key,paid_slot,upper_cost,state,outcome)
            VALUES ($id,$now,$root,$scope,$channel,$service,$op,$key,0,0,$state,$outcome)
            """, ("$id", Guid.NewGuid().ToString("N")), ("$now", Stamp(now)), ("$root", key.Root), ("$scope", key.Scope),
            ("$channel", key.Channel), ("$service", (int)service), ("$op", key.Operation), ("$key", key.Request),
            ("$state", state), ("$outcome", outcome));

    private PendingRow? ReadPending(SqliteConnection db, string value, string scope, bool byId)
    {
        using var cmd = Command(db, null, $"""
            SELECT id,request_key,root_key,scope_key,service,is_routine,created_ms,next_ms,halted,data
            FROM xmlstock_pending WHERE {(byId ? "id" : "request_key")}=$value AND scope_key=$scope
            """, ("$value", value), ("$scope", scope));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var id = r.GetString(0);
        return new(id, r.GetString(1), r.GetString(2), r.GetString(3), (XmlStockService)r.GetInt32(4), r.GetBoolean(5),
            At(r.GetInt64(6)), At(r.GetInt64(7)), r.IsDBNull(8) ? null : r.GetString(8),
            Unseal<PendingPayload>((byte[])r.GetValue(9), id));
    }

    private static int AutoPolls(SqliteConnection db, string root)
    {
        using var cmd = Command(db, null, "SELECT count(*) FROM xmlstock_calls WHERE root_key=$root AND automatic=1", ("$root", root));
        return (int)(long)cmd.ExecuteScalar()!;
    }

    private static XmlStockBlockReason CheckPrevious(SqliteConnection db, AccountingKey key, bool confirmedAnotherCharge, bool forcedRefresh)
    {
        using var cmd = Command(db, null, """
            SELECT state,root_key,outcome,request_key FROM xmlstock_calls
            WHERE paid_slot=1 AND (root_key=$root OR (request_key=$key AND pending_id IS NULL))
            ORDER BY rowid DESC
            """, ("$key", key.Request), ("$root", key.Root));
        using var r = cmd.ExecuteReader();
        bool newestThisRequest = true;
        while (r.Read())
        {
            var sameRoot = r.GetString(1) == key.Root;
            var sameRequest = r.GetString(3) == key.Request;
            if ((sameRoot || sameRequest && newestThisRequest) && (r.GetString(0) is "unknown" or "sending")
                && (sameRoot || !confirmedAnotherCharge)) return XmlStockBlockReason.AmbiguousPreviousSend;
            if (sameRequest) newestThisRequest = false;
            if (sameRoot && sameRequest && !forcedRefresh && !r.IsDBNull(2) && r.GetString(2) == nameof(XmlStockStatus.Empty))
                return XmlStockBlockReason.PreviousEmptyResult;
            if (sameRoot && !r.IsDBNull(2) && (r.GetString(2) is nameof(XmlStockStatus.AuthenticationFailed)
                or nameof(XmlStockStatus.DailyLimit) or nameof(XmlStockStatus.InsufficientBalance) or nameof(XmlStockStatus.Forbidden)))
                return XmlStockBlockReason.PreviousProviderRejection;
        }
        return XmlStockBlockReason.None;
    }

    private void Settle(SqliteConnection db, Reservation r, AccountingKey key, XmlStockService service,
        DateTimeOffset now, XmlStockResponse? response, long charged, long unknown, bool ambiguous, DateTimeOffset? cooldown,
        PendingRow? prior, PendingRow? next, XmlStockResponse? cache, TimeSpan ttl)
    {
        using var tx = db.BeginTransaction(deferred: false);
        var state = ambiguous ? "unknown" : response is { Billing: XmlStockBilling.Billed } && r.PaidSlot ? "charged" : "unbilled";
        Execute(db, tx, "UPDATE xmlstock_calls SET state=$state,outcome=$outcome,charged=$charged,uncertain=$unknown WHERE id=$id",
            ("$state", state), ("$outcome", response?.Status.ToString() ?? "Interrupted"), ("$charged", charged),
            ("$unknown", unknown), ("$id", r.Id));
        if (_qa is not null && r.PaidSlot)
            Execute(db, tx, $"UPDATE {QaTable} SET state=$state WHERE id=$id", ("$state", ambiguous ? "unknown" : "success"), ("$id", r.Id));
        // Rate from the end of a call, so time spent connecting cannot shorten wire-to-wire spacing.
        Execute(db, tx, $"UPDATE {RateTable} SET last_send=max(last_send,$ended) WHERE service=$service",
            ("$ended", Stamp(now)), ("$service", (int)service));
        if (cooldown is { } until)
            Execute(db, tx, $"UPDATE {RateTable} SET cooldown=max(cooldown,$until) WHERE service=$service",
                ("$until", Stamp(until)), ("$service", (int)service));
        if (prior is not null && next is null)
            Execute(db, tx, "DELETE FROM xmlstock_pending WHERE id=$id", ("$id", prior.Id));
        if (next is not null)
            Execute(db, tx, """
                INSERT INTO xmlstock_pending(id,request_key,root_key,scope_key,service,is_routine,created_ms,next_ms,halted,data)
                VALUES ($id,$key,$root,$scope,$service,$routine,$created,$next,$halted,$data)
                ON CONFLICT(id) DO UPDATE SET next_ms=excluded.next_ms,halted=excluded.halted,data=excluded.data
                """, ("$id", next.Id), ("$key", next.RequestKey), ("$root", next.Root), ("$scope", next.Scope),
                ("$service", (int)next.Service), ("$routine", next.IsRoutine ? 1 : 0), ("$created", Stamp(next.Created)),
                ("$next", Stamp(next.Next)), ("$halted", next.Halted), ("$data", Seal(next.Data, next.Id)));
        Execute(db, tx, "DELETE FROM xmlstock_cache WHERE expires_ms<=$now", ("$now", Stamp(now)));
        if (cache is not null)
            Execute(db, tx, """
                INSERT INTO xmlstock_cache(request_key,call_id,expires_ms,response) VALUES ($key,$id,$expires,$data)
                ON CONFLICT(request_key) DO UPDATE SET call_id=excluded.call_id,expires_ms=excluded.expires_ms,response=excluded.response
                """, ("$key", key.Request), ("$id", r.Id), ("$expires", Stamp(now.Add(ttl))),
                ("$data", Seal(cache, key.Request)));
        tx.Commit();
    }

    private byte[] Seal<T>(T value, string identity)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        var payload = new byte[28 + bytes.Length]; // 12-byte nonce, 16-byte tag, ciphertext
        RandomNumberGenerator.Fill(payload.AsSpan(0, 12));
        using var aes = new AesGcm(_payloadKey, 16);
        aes.Encrypt(payload.AsSpan(0, 12), bytes, payload.AsSpan(28), payload.AsSpan(12, 16), Convert.FromHexString(identity));
        return payload;
    }

    private T Unseal<T>(byte[] payload, string identity) where T : class
    {
        if (payload.Length < 28) throw new CryptographicException("Invalid XMLStock cache payload.");
        var bytes = new byte[payload.Length - 28];
        using var aes = new AesGcm(_payloadKey, 16);
        aes.Decrypt(payload.AsSpan(0, 12), payload.AsSpan(28), payload.AsSpan(12, 16), bytes, Convert.FromHexString(identity));
        return JsonSerializer.Deserialize<T>(bytes) ?? throw new JsonException("Invalid XMLStock cache payload.");
    }
}
