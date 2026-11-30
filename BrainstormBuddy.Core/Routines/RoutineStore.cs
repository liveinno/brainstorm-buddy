using System.Globalization;
using Microsoft.Data.Sqlite;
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
        " created_utc, updated_utc, date_local";

    private const string RunColumns =
        "id, routine_id, local_date, idempotency_key, trigger_kind, status, started_utc," +
        " finished_utc, output_text, error_text, thread_id, memory_item_id";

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

        // Best-effort: таблицы могут появиться параллельно из мигратора v4 —
        // CREATE IF NOT EXISTS в обоих местах делает гонку безвредной.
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

    /// <summary>Идемпотентное создание таблиц (контракт DDL выше) + дорогрузка
    /// колонок, добавленных после v4 (date_local — разовое расписание, 2.61):
    /// SQLite не умеет ADD COLUMN IF NOT EXISTS — проверяем PRAGMA table_info.</summary>
    public static void EnsureSchema(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = SchemaSql;
        cmd.ExecuteNonQuery();
        // Дедуп-таблица — отдельной константой (добавлена после контракта v4).
        cmd.CommandText = SeenItemsSql;
        cmd.ExecuteNonQuery();

        var hasDateLocal = false;
        cmd.CommandText = "PRAGMA table_info(ScheduledRoutines);";
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                if (string.Equals(r.GetString(1), "date_local", StringComparison.OrdinalIgnoreCase))
                    hasDateLocal = true;
        if (!hasDateLocal)
        {
            cmd.CommandText =
                "ALTER TABLE ScheduledRoutines ADD COLUMN date_local TEXT NOT NULL DEFAULT '';";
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
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"SELECT {RoutineColumns} FROM ScheduledRoutines WHERE id=$id;";
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            return Task.FromResult(r.Read() ? ReadRoutine(r) : null);
        }

    }
    /// <summary>Insert (Id=0) или update существующего; возвращает Id.</summary>
    public Task<long> UpsertRoutineAsync(ScheduledRoutine routine, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(routine);
        lock (_gate)
        {
            var now = Iso(DateTime.UtcNow);
            using var cmd = _db.CreateCommand();
            if (routine.Id > 0)
            {
                cmd.CommandText = """
                    UPDATE ScheduledRoutines SET name=$name, kind=$kind, enabled=$enabled,
                        schedule_kind=$sched, time_local=$time, days_of_week=$days,
                        interval_minutes=$interval, date_local=$date,
                        catch_up_missed_today=$catchup,
                        space_id=$space, prompt_text=$prompt, allowed_tools_json=$tools,
                        delivery_channel=$channel, max_steps=$steps, timeout_sec=$timeout,
                        last_run_utc=$lastRun, last_status=$lastStatus,
                        last_summary=$lastSummary, last_error=$lastError, updated_utc=$now
                    WHERE id=$id;
                    """;
                cmd.Parameters.AddWithValue("$id", routine.Id);
            }
            else
            {
                cmd.CommandText = """
                    INSERT INTO ScheduledRoutines(name, kind, enabled, schedule_kind, time_local,
                        days_of_week, interval_minutes, date_local, catch_up_missed_today, space_id,
                        prompt_text, allowed_tools_json, delivery_channel, max_steps, timeout_sec,
                        last_run_utc, last_status, last_summary, last_error, created_utc, updated_utc)
                    VALUES($name, $kind, $enabled, $sched, $time, $days, $interval, $date, $catchup,
                        $space, $prompt, $tools, $channel, $steps, $timeout,
                        $lastRun, $lastStatus, $lastSummary, $lastError, $now, $now);
                    SELECT last_insert_rowid();
                    """;
            }
            FillRoutineParams(cmd, routine, now);
            var result = cmd.ExecuteScalar();
            if (routine.Id <= 0 && result is long rowId)
                routine.Id = rowId;
            routine.UpdatedUtc = DateTime.UtcNow;
            return Task.FromResult(routine.Id);
        }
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
        var key = triggerKind == RoutineTriggerKind.Manual
            ? $"{routineId}:manual:{DateTime.UtcNow.Ticks}"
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
                cmd.Parameters.AddWithValue("$started", Iso(DateTime.UtcNow));
                var id = (long)(cmd.ExecuteScalar() ?? 0L);
                return Task.FromResult<RoutineRun?>(new RoutineRun
                {
                    Id = id,
                    RoutineId = routineId,
                    LocalDate = localDate,
                    IdempotencyKey = key,
                    TriggerKind = triggerKind,
                    Status = RoutineRunResult.Running,
                    StartedUtc = DateTime.UtcNow,
                });
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19 /* SQLITE_CONSTRAINT */)
            {
                return Task.FromResult<RoutineRun?>(null);
            }
        }
    }

    /// <summary>Зафиксировать завершение запуска + проставить last_* у рутины.</summary>
    public Task CompleteRunAsync(long runId, RoutineRunResult status, string outputText,
        string? errorText, long? threadId, long? memoryItemId,
        CancellationToken ct = default)
    {
        lock (_gate)
        {
            var finished = Iso(DateTime.UtcNow);
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = """
                    UPDATE RoutineRuns SET status=$st, finished_utc=$fin, output_text=$out,
                        error_text=$err, thread_id=$thread, memory_item_id=$mem
                    WHERE id=$id;
                    """;
                cmd.Parameters.AddWithValue("$st", RoutineDbNames.ToDb(status));
                cmd.Parameters.AddWithValue("$fin", finished);
                cmd.Parameters.AddWithValue("$out", outputText ?? "");
                cmd.Parameters.AddWithValue("$err", (object?)errorText ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$thread", (object?)threadId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$mem", (object?)memoryItemId ?? DBNull.Value);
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

    private static ScheduledRoutine ReadRoutine(SqliteDataReader r) => new()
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
    };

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
