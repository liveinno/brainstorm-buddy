using System.Globalization;
using Microsoft.Data.Sqlite;
using BrainstormBuddy.WebSearch;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Routines;

/// <summary>
/// SQLite-хранилище расписаний и журнала запусков (BB-083 этап D) в общем
/// <c>memory.db</c>. Таблицы <c>ScheduledRoutines</c>/<c>RoutineRuns</c>
/// создаются миграцией схемы v4 (MemoryDbMigrator); <see cref="EnsureSchema"/>
/// дублирует ровно тот же DDL идемпотентно, чтобы стор оставался
/// самодостаточным и не падал, если он открыт раньше мигратора.
/// Одно соединение + lock — тот же паттерн, что и SqliteMemoryStore.
/// DateTime храним ISO-8601 UTC TEXT, даты запусков — «yyyy-MM-dd» LOCAL.
/// </summary>
public sealed class RoutineStore : IDisposable
{
    private const string Category = "Routines";

    /// <summary>DDL таблиц — дословно контракт schema v4 (bb083-wave1-contract §3–§4).</summary>
    public const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS ScheduledRoutines(
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            name TEXT NOT NULL,
            kind TEXT NOT NULL DEFAULT 'custom',
            enabled INTEGER NOT NULL DEFAULT 1,
            schedule_kind TEXT NOT NULL DEFAULT 'daily',
            time_local TEXT NOT NULL DEFAULT '06:00',
            days_of_week TEXT NOT NULL DEFAULT '',
            interval_minutes INTEGER NOT NULL DEFAULT 0,
            date_local TEXT NOT NULL DEFAULT '',
            catch_up_missed_today INTEGER NOT NULL DEFAULT 1,
            space_id INTEGER NULL REFERENCES mem_project(id) ON DELETE SET NULL,
            prompt_text TEXT NOT NULL DEFAULT '',
            allowed_tools_json TEXT NULL,
            delivery_channel TEXT NOT NULL DEFAULT 'both',
            max_steps INTEGER NOT NULL DEFAULT 50,
            timeout_sec INTEGER NOT NULL DEFAULT 300,
            last_run_utc TEXT NULL,
            last_status TEXT NOT NULL DEFAULT '',
            last_summary TEXT NOT NULL DEFAULT '',
            last_error TEXT NULL,
            created_utc TEXT NOT NULL,
            updated_utc TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS RoutineRuns(
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            routine_id INTEGER NOT NULL REFERENCES ScheduledRoutines(id) ON DELETE CASCADE,
            local_date TEXT NOT NULL,
            idempotency_key TEXT NOT NULL,
            trigger_kind TEXT NOT NULL DEFAULT 'scheduled',
            status TEXT NOT NULL DEFAULT 'running',
            started_utc TEXT NOT NULL,
            finished_utc TEXT NULL,
            output_text TEXT NOT NULL DEFAULT '',
            error_text TEXT NULL,
            thread_id INTEGER NULL,
            memory_item_id INTEGER NULL,
            UNIQUE(idempotency_key)
        );
        CREATE INDEX IF NOT EXISTS ix_routine_runs_routine ON RoutineRuns(routine_id, started_utc DESC);
        """;

    /// <summary>
    /// DDL таблицы дедупликации «уже отправленное в Telegram» (экран 08, блок 1.7) —
    /// отдельной константой от контракта v4: вне мигратора, создаётся идемпотентно
    /// тем же <see cref="EnsureSchema"/>. Пара (routine_id, item_key) UNIQUE.
    /// </summary>
    public const string SeenItemsSql = """
        CREATE TABLE IF NOT EXISTS routine_seen_items (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            routine_id TEXT NOT NULL,
            item_key TEXT NOT NULL,
            title TEXT,
            url TEXT,
            content_hash TEXT,
            sent_at_utc TEXT NOT NULL,
            UNIQUE(routine_id, item_key)
        );
        CREATE INDEX IF NOT EXISTS ix_routine_seen_items_routine ON routine_seen_items(routine_id, sent_at_utc DESC);
        """;

    private const string RoutineColumns =
        "id, name, kind, enabled, schedule_kind, time_local, days_of_week, interval_minutes," +
        " catch_up_missed_today, space_id, prompt_text, allowed_tools_json, delivery_channel," +
        " max_steps, timeout_sec, last_run_utc, last_status, last_summary, last_error," +
        " created_utc, updated_utc, date_local," +
        " CASE WHEN paid_search_approved_space_id IS space_id THEN allow_paid_search ELSE 0 END," +
        " paid_search_query_limit, paid_search_ruble_limit, reuse_paid_search_cache, paid_search_approval_json," +
        " dedup_enabled";

    private const string RunColumns =
        "id, routine_id, local_date, idempotency_key, trigger_kind, status, started_utc," +
        " finished_utc, output_text, error_text, thread_id, memory_item_id," +
        " paid_search_attempts, paid_search_estimated_rubles, paid_search_unknown_rubles," +
        " paid_search_cache_hits, tools_json, prompt_tokens, completion_tokens, delivered_json";

    private readonly SqliteConnection _db;
    private readonly LoggingService? _log;
    private readonly object _gate = new();
    private readonly bool _ownsConnection;
    private bool _disposed;

    /// <summary>Открыть стор на том же файле, что и SqliteMemoryStore.</summary>
    public RoutineStore(string dbPath, LoggingService? log = null)
    {
        DbPath = dbPath;
        _log = log;

        var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        _db.Open();
        _ownsConnection = true;

        using (var pragma = _db.CreateCommand())
        {
            pragma.CommandText =
                "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
            pragma.ExecuteNonQuery();
        }

        // Стор может открыться раньше общего мигратора.
        try { EnsureSchema(_db); }
        catch (Exception ex) { _log?.Warn("routine schema ensure: " + ex.Message, Category); }
    }

    /// <summary>Открыть стор поверх уже открытого соединения (тесты).</summary>
    public RoutineStore(SqliteConnection db, LoggingService? log = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _log = log;
        DbPath = db.DataSource;
        try { EnsureSchema(_db); }
        catch (Exception ex) { _log?.Warn("routine schema ensure: " + ex.Message, Category); }
    }

    public string DbPath { get; }

    /// <summary>Создаёт таблицы и добавляет новые колонки, даже если общий мигратор ещё не запущен.</summary>
    public static void EnsureSchema(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = SchemaSql + SeenItemsSql;
        cmd.ExecuteNonQuery();
        EnsureColumns(db, tx, "ScheduledRoutines", [("date_local", "TEXT NOT NULL DEFAULT ''")]);
        EnsurePaidSearchSchema(db, tx);
        EnsurePaidSearchApprovalSchema(db, tx);
        EnsureRunJournalSchema(db, tx);
        EnsureDedupSchema(db, tx);
        tx.Commit();
    }

    internal static void EnsurePaidSearchSchema(SqliteConnection db, SqliteTransaction tx)
    {
        EnsureColumns(db, tx, "ScheduledRoutines",
        [
            ("allow_paid_search", "INTEGER NOT NULL DEFAULT 0"),
            ("paid_search_query_limit", "INTEGER NOT NULL DEFAULT 0"),
            // SQLite REAL would lose precision. Store decimals as invariant text.
            ("paid_search_ruble_limit", "TEXT NOT NULL DEFAULT '0'"),
            ("reuse_paid_search_cache", "INTEGER NOT NULL DEFAULT 1"),
            // A foreign-key SET NULL must never turn a space grant into a general-chat grant.
            ("paid_search_approved_space_id", "INTEGER NULL"),
        ]);
        EnsureColumns(db, tx, "RoutineRuns",
        [
            ("paid_search_attempts", "INTEGER NULL"),
            ("paid_search_estimated_rubles", "TEXT NULL"),
            ("paid_search_unknown_rubles", "TEXT NULL"),
            ("paid_search_cache_hits", "INTEGER NULL"),
        ]);
    }

    internal static void EnsurePaidSearchApprovalSchema(SqliteConnection db, SqliteTransaction tx) =>
        EnsureColumns(db, tx, "ScheduledRoutines", [("paid_search_approval_json", "TEXT NULL")]);
    /// <summary>Журнальные колонки прогона (2.76): вызванные инструменты
    /// (имена+статусы, без аргументов), фактические токены и факт доставки.
    /// NULL у прогонов старых версий — «нет данных», а не «0/пусто».</summary>
    internal static void EnsureRunJournalSchema(SqliteConnection db, SqliteTransaction tx) =>
        EnsureColumns(db, tx, "RoutineRuns",
        [
            ("tools_json", "TEXT NULL"),
            ("prompt_tokens", "INTEGER NULL"),
            ("completion_tokens", "INTEGER NULL"),
            ("delivered_json", "TEXT NULL"),
        ]);

    /// <summary>Добавляет колонку dedup_enabled — opt-in детерминированной
    /// дедупликации элементов мониторинг-рутин (экран 08, блок 1.7).</summary>
    internal static void EnsureDedupSchema(SqliteConnection db, SqliteTransaction tx) =>
        EnsureColumns(db, tx, "ScheduledRoutines", [("dedup_enabled", "INTEGER NOT NULL DEFAULT 0")]);

    private static void EnsureColumns(SqliteConnection db, SqliteTransaction tx, string table,
        ReadOnlySpan<(string Name, string Ddl)> columns)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA table_info({table});";
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
                existing.Add(reader.GetString(1));
        foreach (var (name, ddl) in columns)
        {
            if (existing.Contains(name)) continue;
            cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {name} {ddl};";
            cmd.ExecuteNonQuery();
        }
    }

    // ---------------- routines CRUD ----------------

    /// <summary>Все расписания (или только включённые), по имени.</summary>
    public Task<List<ScheduledRoutine>> ListRoutinesAsync(bool enabledOnly = false,
        CancellationToken ct = default)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"SELECT {RoutineColumns} FROM ScheduledRoutines" +
                              (enabledOnly ? " WHERE enabled=1" : "") +
                              " ORDER BY name, id;";
            var list = new List<ScheduledRoutine>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                ct.ThrowIfCancellationRequested();
                list.Add(ReadRoutine(r));
            }
            return Task.FromResult(list);
        }
    }

    public Task<ScheduledRoutine?> GetRoutineAsync(long id, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(ReadRoutineById(id));
        }
    }

    private ScheduledRoutine? ReadRoutineById(long id, SqliteTransaction? tx = null)
    {
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT {RoutineColumns} FROM ScheduledRoutines WHERE id=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadRoutine(r) : null;
    }

    /// <summary>An ordinary write cannot grant or enlarge spending privileges.</summary>
    public Task<long> UpsertRoutineAsync(ScheduledRoutine routine, CancellationToken ct = default) =>
        UpsertRoutineCoreAsync(routine, null, ct);

    public Task<long> UpsertRoutineRevokingPaidSearchAsync(ScheduledRoutine routine, CancellationToken ct = default) =>
        UpsertRoutineCoreAsync(routine, null, ct, revoke: true);

    /// <summary>Save one exact grant proven by a direct owner turn, without sending a search.</summary>
    public Task<long> SaveRoutineFromOwnerRequestAsync(ScheduledRoutine routine, ScheduledRoutine? expected,
        RoutinePaidSearchGrant grant, CancellationToken ct = default) =>
        grant.Save(() => UpsertRoutineCoreAsync(routine, null, ct, grant: grant, expected: expected));

    /// <summary>Save the human editor's explicit decision and its existing prompt-based intent.</summary>
    public Task<long> SaveRoutineFromEditorAsync(ScheduledRoutine routine, RoutinePaidSearchSettings paidSearch,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(paidSearch.MaxQueriesPerRun);
        if (!XmlStockBudgetLimits.IsSupportedRubles(paidSearch.MaxRublesPerRun))
            throw new ArgumentOutOfRangeException(nameof(paidSearch), "The ruble limit must fit in integer microrubles.");
        return UpsertRoutineCoreAsync(routine, paidSearch, ct);
    }

    private Task<long> UpsertRoutineCoreAsync(ScheduledRoutine routine, RoutinePaidSearchSettings? editorChoice,
        CancellationToken ct, bool revoke = false, RoutinePaidSearchGrant? grant = null, ScheduledRoutine? expected = null)
    {
        ArgumentNullException.ThrowIfNull(routine);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            // Serialize read + write even against another RoutineStore/connection.
            using var tx = _db.BeginTransaction(deferred: false);
            var paidSearch = RoutinePaidSearchSettings.Default;
            RoutinePaidSearchApproval? approval = null;
            var current = routine.Id > 0 && editorChoice == null && (grant != null || routine.Kind == RoutineKind.Custom)
                ? ReadRoutineById(routine.Id, tx) : null;
            if (grant != null)
            {
                if (routine.Id > 0 && (current == null || expected == null || expected.Id != routine.Id ||
                    !current.HasSameExecutionSettings(expected) || current.PaidSearch != expected.PaidSearch ||
                    current.PaidSearchApproval != expected.PaidSearchApproval))
                    throw RoutinePaidSearchGrant.StaleScope();
                if (routine.Id == 0 && RoutineNameExists(routine.Name, tx))
                    throw RoutinePaidSearchGrant.StaleScope();
                grant.Recheck(routine);
                ct.ThrowIfCancellationRequested();
                paidSearch = RoutinePaidSearchGrant.Limits;
                approval = grant.Approval;
            }
            else if (routine.Kind == RoutineKind.Custom)
            {
                if (editorChoice is { } choice)
                    paidSearch = choice;
                else if (current != null)
                {
                    // Editing the task, tools, scope or cadence cannot reuse old consent.
                    var retain = !revoke && current.HasSameExecutionSettings(routine);
                    paidSearch = retain ? current.PaidSearch : current.PaidSearch with { Allowed = false };
                    if (retain && paidSearch.Allowed) approval = current.PaidSearchApproval;
                }
            }

            var now = Iso(DateTime.UtcNow);
            using var cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            if (routine.Id > 0)
            {
                cmd.CommandText = """
                    UPDATE ScheduledRoutines SET name=$name, kind=$kind, enabled=$enabled,
                        schedule_kind=$sched, time_local=$time, days_of_week=$days,
                        interval_minutes=$interval, date_local=$date,
                        catch_up_missed_today=$catchup,
                        space_id=$space, prompt_text=$prompt, allowed_tools_json=$tools,
                        delivery_channel=$channel, max_steps=$steps, timeout_sec=$timeout, dedup_enabled=$dedup,
                        allow_paid_search=$paid, paid_search_query_limit=$queryCap,
                        paid_search_ruble_limit=$rubleCap, reuse_paid_search_cache=$reuseCache,
                        paid_search_approved_space_id=$space, paid_search_approval_json=$approval,
                        updated_utc=$now
                    WHERE id=$id;
                    """;
                cmd.Parameters.AddWithValue("$id", routine.Id);
            }
            else
            {
                cmd.CommandText = """
                    INSERT INTO ScheduledRoutines(name, kind, enabled, schedule_kind, time_local,
                        days_of_week, interval_minutes, date_local, catch_up_missed_today, space_id,
                        prompt_text, allowed_tools_json, delivery_channel, max_steps, timeout_sec, dedup_enabled,
                        last_run_utc, last_status, last_summary, last_error, created_utc, updated_utc,
                        allow_paid_search, paid_search_query_limit, paid_search_ruble_limit, reuse_paid_search_cache,
                        paid_search_approved_space_id, paid_search_approval_json)
                    VALUES($name, $kind, $enabled, $sched, $time, $days, $interval, $date, $catchup,
                        $space, $prompt, $tools, $channel, $steps, $timeout, $dedup,
                        $lastRun, $lastStatus, $lastSummary, $lastError, $now, $now,
                        $paid, $queryCap, $rubleCap, $reuseCache, $space, $approval);
                    SELECT last_insert_rowid();
                    """;
            }
            FillRoutineParams(cmd, routine, now);
            cmd.Parameters.AddWithValue("$paid", paidSearch.Allowed ? 1 : 0);
            cmd.Parameters.AddWithValue("$queryCap", paidSearch.MaxQueriesPerRun);
            cmd.Parameters.AddWithValue("$rubleCap", paidSearch.MaxRublesPerRun.ToString(CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$reuseCache", paidSearch.ReuseCache ? 1 : 0);
            cmd.Parameters.AddWithValue("$approval", (object?)approval?.ToStorage() ?? DBNull.Value);
            var result = cmd.ExecuteScalar();
            tx.Commit();
            if (routine.Id <= 0 && result is long rowId)
                routine.Id = rowId;
            routine.PaidSearch = paidSearch;
            routine.PaidSearchApproval = approval;
            routine.UpdatedUtc = DateTime.UtcNow;
            return Task.FromResult(routine.Id);
        }
    }

    private bool RoutineNameExists(string name, SqliteTransaction tx)
    {
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT name FROM ScheduledRoutines;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            if (string.Equals(reader.GetString(0), name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>Update the human list toggle without writing a stale copy of the task or its consent.</summary>
    public Task SetRoutineEnabledFromEditorAsync(long id, bool enabled)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "UPDATE ScheduledRoutines SET enabled=$enabled, updated_utc=$now WHERE id=$id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", Iso(DateTime.UtcNow));
            cmd.ExecuteNonQuery();
            return Task.CompletedTask;
        }
    }

    /// <summary>Recheck the saved decision. A queued or running task cannot gain new privileges.</summary>
    public async Task<RoutinePaidSearchSettings> ReadPaidSearchSettingsForRunAsync(ScheduledRoutine launch,
        RoutineRunContext runContext, CancellationToken ct = default)
    {
        if (runContext.AgentInitiated || runContext.RoutineId != launch.Id)
            return default;
        var current = await GetRoutineAsync(launch.Id, ct).ConfigureAwait(false);
        if (current is not { Kind: RoutineKind.Custom } || !current.HasSameExecutionSettings(launch))
            return default;
        if (current.PaidSearchApproval != launch.PaidSearchApproval)
            return default;

        var initial = launch.PaidSearch;
        var saved = current.PaidSearch;
        return new(initial.Allowed && saved.Allowed,
            Math.Min(initial.MaxQueriesPerRun, saved.MaxQueriesPerRun),
            Math.Min(initial.MaxRublesPerRun, saved.MaxRublesPerRun),
            initial.ReuseCache && saved.ReuseCache);
    }

    private static void FillRoutineParams(SqliteCommand cmd, ScheduledRoutine r, string nowUtc)
    {
        cmd.Parameters.AddWithValue("$name", r.Name);
        cmd.Parameters.AddWithValue("$kind", RoutineDbNames.ToDb(r.Kind));
        cmd.Parameters.AddWithValue("$enabled", r.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$sched", RoutineDbNames.ToDb(r.ScheduleKind));
        cmd.Parameters.AddWithValue("$time", r.TimeLocal);
        cmd.Parameters.AddWithValue("$days", r.DaysOfWeek);
        cmd.Parameters.AddWithValue("$interval", r.IntervalMinutes);
        cmd.Parameters.AddWithValue("$date", r.DateLocal);
        cmd.Parameters.AddWithValue("$catchup", r.CatchUpMissedToday ? 1 : 0);
        cmd.Parameters.AddWithValue("$space", (object?)r.SpaceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$prompt", r.PromptText);
        cmd.Parameters.AddWithValue("$tools", (object?)r.AllowedToolsJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$channel", RoutineDbNames.ToDb(r.DeliveryChannel));
        cmd.Parameters.AddWithValue("$steps", r.MaxSteps);
        cmd.Parameters.AddWithValue("$timeout", r.TimeoutSec);
        cmd.Parameters.AddWithValue("$dedup", r.DedupEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$lastRun", (object?)IsoOrNull(r.LastRunUtc) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lastStatus", r.LastStatus);
        cmd.Parameters.AddWithValue("$lastSummary", r.LastSummary);
        cmd.Parameters.AddWithValue("$lastError", (object?)r.LastError ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", nowUtc);
    }

    /// <summary>Удалить расписание (журнал уходит CASCADE по FK).</summary>
    public Task<bool> DeleteRoutineAsync(long id, CancellationToken ct = default)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "DELETE FROM ScheduledRoutines WHERE id=$id;";
            cmd.Parameters.AddWithValue("$id", id);
            return Task.FromResult(cmd.ExecuteNonQuery() > 0);
        }
    }

    /// <summary>
    /// Идемпотентный сидинг встроенного утреннего брифа: если строки
    /// <c>kind='morning_brief'</c> ещё нет — создаёт «Утренний бриф» (06:00,
    /// выключен по умолчанию, доставка в оба канала, catch-up включён).
    /// Повторный вызов ничего не дублирует. Возвращает рутину.
    /// </summary>
    public async Task<ScheduledRoutine> EnsureDefaultMorningBriefAsync(
        bool enabledByDefault = false, CancellationToken ct = default)
    {
        var existing = await ListRoutinesAsync(enabledOnly: false, ct).ConfigureAwait(false);
        var found = existing.FirstOrDefault(r => r.Kind == RoutineKind.MorningBrief);
        if (found != null) return found;

        var seed = new ScheduledRoutine
        {
            Name = "Утренний бриф",
            Kind = RoutineKind.MorningBrief,
            Enabled = enabledByDefault,
            ScheduleKind = RoutineScheduleKind.Daily,
            TimeLocal = "06:00",
            CatchUpMissedToday = true,
            DeliveryChannel = RoutineDeliveryChannel.Both,
            PromptText = "",
        };
        seed.Id = await UpsertRoutineAsync(seed, ct).ConfigureAwait(false);
        _log?.Info("routine seeded: утренний бриф 06:00 (enabled=" + enabledByDefault + ")", Category);
        return seed;
    }

    // ---------------- runs journal ----------------

    /// <summary>
    /// Атомарно занять запуск: INSERT с UNIQUE(idempotency_key). Для
    /// scheduled/catch_up ключ «{routineId}:{localDate}» — второй запуск в те
    /// же локальные сутки невозможен даже при гонке. Для manual ключ
    /// «{routineId}:manual:{utcTicks}» — ручной запуск всегда разрешён.
    /// null = слот уже занят.
    /// </summary>
    public Task<RoutineRun?> TryBeginRunAsync(long routineId, string localDate,
        RoutineTriggerKind triggerKind, CancellationToken ct = default)
    {
        var started = DateTime.UtcNow;
        var key = triggerKind == RoutineTriggerKind.Manual
            ? $"{routineId}:manual:{started.Ticks}"
            : $"{routineId}:{localDate}";

        lock (_gate)
        {
            try
            {
                using var cmd = _db.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO RoutineRuns(routine_id, local_date, idempotency_key,
                        trigger_kind, status, started_utc)
                    VALUES($rid, $date, $key, $trigger, 'running', $started);
                    SELECT last_insert_rowid();
                    """;
                cmd.Parameters.AddWithValue("$rid", routineId);
                cmd.Parameters.AddWithValue("$date", localDate);
                cmd.Parameters.AddWithValue("$key", key);
                cmd.Parameters.AddWithValue("$trigger", RoutineDbNames.ToDb(triggerKind));
                cmd.Parameters.AddWithValue("$started", Iso(started));
                var id = (long)(cmd.ExecuteScalar() ?? 0L);
                return Task.FromResult<RoutineRun?>(new RoutineRun
                {
                    Id = id,
                    RoutineId = routineId,
                    LocalDate = localDate,
                    IdempotencyKey = key,
                    TriggerKind = triggerKind,
                    Status = RoutineRunResult.Running,
                    StartedUtc = started,
                });
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19 /* SQLITE_CONSTRAINT */)
            {
                return Task.FromResult<RoutineRun?>(null);
            }
        }
    }

    /// <summary>Зафиксировать завершение запуска + проставить last_* у рутины.
    /// Телеметрия (инструменты/токены/доставка) — из <paramref name="telemetry"/>;
    /// null-поля пишут NULL: «нет данных» отличается от «0».</summary>
    public Task CompleteRunAsync(long runId, RoutineRunResult status, string outputText,
        string? errorText, long? threadId, long? memoryItemId,
        RoutinePaidSearchUsage? paidSearchUsage = null,
        RoutineRunTelemetry? telemetry = null,
        CancellationToken ct = default)
    {
        lock (_gate)
        {
            var finished = Iso(DateTime.UtcNow);
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = """
                    UPDATE RoutineRuns SET status=$st, finished_utc=$fin, output_text=$out,
                        error_text=$err, thread_id=$thread, memory_item_id=$mem,
                        paid_search_attempts=$attempts, paid_search_estimated_rubles=$estimated,
                        paid_search_unknown_rubles=$unknown, paid_search_cache_hits=$cacheHits,
                        tools_json=$tools, prompt_tokens=$ptok, completion_tokens=$ctok,
                        delivered_json=$delivered
                    WHERE id=$id;
                    """;
                cmd.Parameters.AddWithValue("$st", RoutineDbNames.ToDb(status));
                cmd.Parameters.AddWithValue("$fin", finished);
                cmd.Parameters.AddWithValue("$out", outputText ?? "");
                cmd.Parameters.AddWithValue("$err", (object?)errorText ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$thread", (object?)threadId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$mem", (object?)memoryItemId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$attempts", (object?)paidSearchUsage?.Attempts ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$estimated", (object?)paidSearchUsage?.EstimatedRubles.ToString(CultureInfo.InvariantCulture) ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$unknown", (object?)paidSearchUsage?.UnknownRubles.ToString(CultureInfo.InvariantCulture) ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$cacheHits", (object?)paidSearchUsage?.CacheHits ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$tools", (object?)SerializeToolUses(telemetry?.ToolsUsed) ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$ptok", (object?)telemetry?.PromptTokens ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$ctok", (object?)telemetry?.CompletionTokens ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$delivered", (object?)SerializeDeliveries(telemetry?.Deliveries) ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$id", runId);
                cmd.ExecuteNonQuery();
            }

            // Зеркалим итог на карточку расписания (экран «Расписания»).
            using (var upd = _db.CreateCommand())
            {
                upd.CommandText = """
                    UPDATE ScheduledRoutines SET last_run_utc=$fin, last_status=$st,
                        last_summary=$sum, last_error=$err, updated_utc=$fin
                    WHERE id=(SELECT routine_id FROM RoutineRuns WHERE id=$id);
                    """;
                upd.Parameters.AddWithValue("$fin", finished);
                upd.Parameters.AddWithValue("$st", RoutineDbNames.ToDb(status));
                upd.Parameters.AddWithValue("$sum", ShortSummary(outputText));
                upd.Parameters.AddWithValue("$err", (object?)errorText ?? DBNull.Value);
                upd.Parameters.AddWithValue("$id", runId);
                upd.ExecuteNonQuery();
            }
            return Task.CompletedTask;
        }
    }

    // Журнальный кодек: только имя+статус — аргументы инструментов (URL,
    // тексты, токены) в журнал не попадают. Компактный JSON-массив объектов.
    internal static string? SerializeToolUses(IReadOnlyList<RoutineToolUse>? tools)
    {
        if (tools is not { Count: > 0 }) return null;
        var arr = new System.Text.Json.Nodes.JsonArray();
        foreach (var t in tools.Take(RoutineRunContext.MaxRecordedToolUses))
            arr.Add(new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = t.Name.Length <= 120 ? t.Name : t.Name[..120],
                ["status"] = t.Status.Length <= 40 ? t.Status : t.Status[..40],
            });
        return arr.ToJsonString();
    }

    internal static List<RoutineToolUse>? ParseToolUses(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonArray arr)
                return null;
            var list = new List<RoutineToolUse>(arr.Count);
            foreach (var n in arr)
                if (n is System.Text.Json.Nodes.JsonObject o)
                    list.Add(new RoutineToolUse(
                        o["name"]?.GetValue<string>() ?? "",
                        o["status"]?.GetValue<string>() ?? ""));
            return list.Count > 0 ? list : null;
        }
        catch { return null; }
    }

    internal static string? SerializeDeliveries(IReadOnlyList<RoutineDeliveryMark>? deliveries)
    {
        if (deliveries is not { Count: > 0 }) return null;
        var arr = new System.Text.Json.Nodes.JsonArray();
        foreach (var d in deliveries.Take(8))
            arr.Add(new System.Text.Json.Nodes.JsonObject
            {
                ["channel"] = d.Channel,
                ["status"] = d.Status,
            });
        return arr.ToJsonString();
    }

    internal static List<RoutineDeliveryMark>? ParseDeliveries(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonArray arr)
                return null;
            var list = new List<RoutineDeliveryMark>(arr.Count);
            foreach (var n in arr)
                if (n is System.Text.Json.Nodes.JsonObject o)
                    list.Add(new RoutineDeliveryMark(
                        o["channel"]?.GetValue<string>() ?? "",
                        o["status"]?.GetValue<string>() ?? ""));
            return list.Count > 0 ? list : null;
        }
        catch { return null; }
    }

    private static string ShortSummary(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return "";
        var oneLine = output.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return oneLine.Length <= 200 ? oneLine : oneLine[..200];
    }

    /// <summary>Последние запуски (всех рутин или одной), новые первыми.</summary>
    public Task<List<RoutineRun>> ListRecentRunsAsync(long? routineId = null,
        int limit = 30, CancellationToken ct = default)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"SELECT {RunColumns} FROM RoutineRuns" +
                              (routineId.HasValue ? " WHERE routine_id=$rid" : "") +
                              " ORDER BY started_utc DESC, id DESC LIMIT $lim;";
            if (routineId.HasValue)
                cmd.Parameters.AddWithValue("$rid", routineId.Value);
            cmd.Parameters.AddWithValue("$lim", Math.Max(1, limit));
            var list = new List<RoutineRun>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                ct.ThrowIfCancellationRequested();
                list.Add(ReadRun(r));
            }
            return Task.FromResult(list);
        }
    }

    /// <summary>Есть ли запуск рутины в указанные локальные сутки (scheduled/catch_up/manual).</summary>
    public Task<bool> HasRunOnLocalDateAsync(long routineId, string localDate,
        CancellationToken ct = default)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText =
                "SELECT COUNT(1) FROM RoutineRuns WHERE routine_id=$rid AND local_date=$date;";
            cmd.Parameters.AddWithValue("$rid", routineId);
            cmd.Parameters.AddWithValue("$date", localDate);
            return Task.FromResult(Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0);
        }
    }

    // ---------------- row readers ----------------

    private static ScheduledRoutine ReadRoutine(SqliteDataReader r)
    {
        var hasApproval = !r.IsDBNull(26);
        var approval = hasApproval ? RoutinePaidSearchApproval.Read(r.GetString(26)) : null;
        // Never interpret invalid agent intent as an editor-approved prompt.
        var allowed = r.GetInt64(22) == 1 && (!hasApproval || approval != null);
        return new()
        {
            Id = r.GetInt64(0),
            Name = r.GetString(1),
            Kind = RoutineDbNames.KindFromDb(r.GetString(2)),
            Enabled = r.GetInt32(3) != 0,
            ScheduleKind = RoutineDbNames.ScheduleFromDb(r.GetString(4)),
            TimeLocal = r.GetString(5),
            DaysOfWeek = r.GetString(6),
            IntervalMinutes = r.GetInt32(7),
            CatchUpMissedToday = r.GetInt32(8) != 0,
            SpaceId = r.IsDBNull(9) ? null : r.GetInt64(9),
            PromptText = r.GetString(10),
            AllowedToolsJson = r.IsDBNull(11) ? null : r.GetString(11),
            DeliveryChannel = RoutineDbNames.ChannelFromDb(r.GetString(12)),
            MaxSteps = r.GetInt32(13),
            TimeoutSec = r.GetInt32(14),
            LastRunUtc = r.IsDBNull(15) ? null : ParseIso(r.GetString(15)),
            LastStatus = r.GetString(16),
            LastSummary = r.GetString(17),
            LastError = r.IsDBNull(18) ? null : r.GetString(18),
            CreatedUtc = ParseIso(r.GetString(19)),
            UpdatedUtc = ParseIso(r.GetString(20)),
            DateLocal = r.GetString(21),
            PaidSearch = new(allowed, r.GetInt32(23), r.GetDecimal(24), r.GetInt64(25) == 1),
            PaidSearchApproval = allowed ? approval : null,
            DedupEnabled = r.GetInt32(27) != 0,
        };
    }

    private static RoutineRun ReadRun(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        RoutineId = r.GetInt64(1),
        LocalDate = r.GetString(2),
        IdempotencyKey = r.GetString(3),
        TriggerKind = RoutineDbNames.TriggerFromDb(r.GetString(4)),
        Status = RoutineDbNames.ResultFromDb(r.GetString(5)),
        StartedUtc = ParseIso(r.GetString(6)),
        FinishedUtc = r.IsDBNull(7) ? null : ParseIso(r.GetString(7)),
        OutputText = r.GetString(8),
        ErrorText = r.IsDBNull(9) ? null : r.GetString(9),
        ThreadId = r.IsDBNull(10) ? null : r.GetInt64(10),
        MemoryItemId = r.IsDBNull(11) ? null : r.GetInt64(11),
        PaidSearchUsage = r.IsDBNull(12) ? null :
            new RoutinePaidSearchUsage(r.GetInt32(12), r.GetDecimal(13), r.GetDecimal(14), r.GetInt32(15)),
        ToolsUsed = r.IsDBNull(16) ? null : ParseToolUses(r.GetString(16)),
        PromptTokens = r.IsDBNull(17) ? null : r.GetInt32(17),
        CompletionTokens = r.IsDBNull(18) ? null : r.GetInt32(18),
        Deliveries = r.IsDBNull(19) ? null : ParseDeliveries(r.GetString(19)),
    };

    private static string Iso(DateTime dt)
        => dt.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

    private static string? IsoOrNull(DateTime? dt)
        => dt.HasValue ? Iso(dt.Value) : null;

    private static DateTime ParseIso(string s)
        => DateTime.Parse(s, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind | DateTimeStyles.AllowWhiteSpaces);

    /// <summary>Локальная дата «yyyy-MM-dd» (половина идемпотентного ключа).</summary>
    public static string LocalDateKey(DateTime localNow)
        => localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // ---------------- routine_seen_items: дедупликация отправленного ----------------

    /// <summary>Последние присланные элементы рутины (новые первыми) — для промпта
    /// дедупликации и экранов.</summary>
    public Task<List<RoutineSeenItem>> ListSeenItemsAsync(string routineId,
        int limit = 500, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(routineId);
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText =
                "SELECT item_key, title, url, content_hash, sent_at_utc" +
                " FROM routine_seen_items WHERE routine_id=$rid" +
                " ORDER BY sent_at_utc DESC, id DESC LIMIT $lim;";
            cmd.Parameters.AddWithValue("$rid", routineId);
            cmd.Parameters.AddWithValue("$lim", Math.Max(1, limit));
            var list = new List<RoutineSeenItem>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                ct.ThrowIfCancellationRequested();
                list.Add(new RoutineSeenItem(
                    r.GetString(0),
                    r.IsDBNull(1) ? null : r.GetString(1),
                    r.IsDBNull(2) ? null : r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3),
                    ParseIso(r.GetString(4))));
            }
            return Task.FromResult(list);
        }
    }

    /// <summary>Оставить из candidates только те item_key, которых ещё нет
    /// в routine_seen_items для рутины (порядок сохраняется).</summary>
    public Task<List<RoutineSeenItem>> FilterNewItemsAsync(string routineId,
        IEnumerable<RoutineSeenItem> candidates, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(routineId);
        ArgumentNullException.ThrowIfNull(candidates);
        var list = candidates.ToList();
        if (list.Count == 0) return Task.FromResult(new List<RoutineSeenItem>());
        var fresh = new List<RoutineSeenItem>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText =
                "SELECT 1 FROM routine_seen_items WHERE routine_id=$rid AND item_key=$k LIMIT 1;";
            cmd.Parameters.AddWithValue("$rid", routineId);
            var pk = cmd.Parameters.Add("$k", SqliteType.Text);
            foreach (var c in list)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(c.ItemKey)) continue;
                pk.Value = c.ItemKey;
                if (cmd.ExecuteScalar() is null) fresh.Add(c);
            }
        }
        return Task.FromResult(fresh);
    }

    /// <summary>Пометить элементы присланными (INSERT OR REPLACE по UNIQUE
    /// (routine_id,item_key)); повторная отметка обновляет sent_at_utc.</summary>
    public Task MarkItemsSeenAsync(string routineId,
        IEnumerable<RoutineSeenItem> items, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(routineId);
        ArgumentNullException.ThrowIfNull(items);
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            using var cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO routine_seen_items(routine_id,item_key,title,url,content_hash,sent_at_utc)" +
                " VALUES($rid,$k,$t,$u,$h,$s)" +
                " ON CONFLICT(routine_id,item_key) DO UPDATE SET" +
                " title=excluded.title, url=excluded.url, content_hash=excluded.content_hash," +
                " sent_at_utc=excluded.sent_at_utc;";
            cmd.Parameters.AddWithValue("$rid", routineId);
            var pk = cmd.Parameters.Add("$k", SqliteType.Text);
            var pt = cmd.Parameters.Add("$t", SqliteType.Text);
            var pu = cmd.Parameters.Add("$u", SqliteType.Text);
            var ph = cmd.Parameters.Add("$h", SqliteType.Text);
            var ps = cmd.Parameters.Add("$s", SqliteType.Text);
            foreach (var it in items)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(it.ItemKey)) continue;
                pk.Value = it.ItemKey;
                pt.Value = (object?)it.Title ?? DBNull.Value;
                pu.Value = (object?)it.Url ?? DBNull.Value;
                ph.Value = (object?)it.ContentHash ?? DBNull.Value;
                ps.Value = Iso(it.SentAtUtc ?? DateTime.UtcNow);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        return Task.CompletedTask;
    }

    /// <summary>Снять отметку у одного элемента (тесты, «отправить заново»).</summary>
    public Task<bool> RemoveSeenItemAsync(string routineId, string itemKey,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(routineId);
        ArgumentException.ThrowIfNullOrEmpty(itemKey);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            using var cmd = _db.CreateCommand();
            cmd.CommandText =
                "DELETE FROM routine_seen_items WHERE routine_id=$rid AND item_key=$k;";
            cmd.Parameters.AddWithValue("$rid", routineId);
            cmd.Parameters.AddWithValue("$k", itemKey);
            return Task.FromResult(cmd.ExecuteNonQuery() > 0);
        }
    }

    /// <summary>Полный сброс дедупа рутины (все элементы станут «новыми»).</summary>
    public Task<int> ClearSeenItemsAsync(string routineId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(routineId);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "DELETE FROM routine_seen_items WHERE routine_id=$rid;";
            cmd.Parameters.AddWithValue("$rid", routineId);
            return Task.FromResult(cmd.ExecuteNonQuery());
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_ownsConnection)
                _db.Dispose();
        }
    }
}

/// <summary>Телеметрия одного прогона для журнала: вызванные инструменты
/// (имя+статус, без аргументов), фактический usage токенов и исход доставки.
/// Все поля nullable — «нет данных» отличается от «0/пусто».</summary>
public sealed record RoutineRunTelemetry(
    IReadOnlyList<RoutineToolUse>? ToolsUsed,
    int? PromptTokens,
    int? CompletionTokens,
    IReadOnlyList<RoutineDeliveryMark>? Deliveries);
