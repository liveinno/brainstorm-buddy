using BrainstormBuddy.Memory.Spaces;
using Microsoft.Data.Sqlite;
using BrainstormBuddy.Routines;

namespace BrainstormBuddy.Memory.Storage;

/// <summary>
/// Идемпотентные миграции memory.db. schema_version хранит номер применённой версии
/// (одна строка на версию, текущая = MAX(v)). v1 создаёт весь schema по контракту
/// (.work/memory-contracts.md §SQLite schema v1) + FTS5 external-content таблицу
/// и sync-триггеры. Если FTS5 недоступен в этой сборке SQLite — таблица/триггеры
/// пропускаются, возвращается false и SearchFts() работает через LIKE-fallback.
/// </summary>
public static class MemoryDbMigrator
{
    public const int LatestVersion = 9;
    public const string LogCategory = "Memory";

    /// <summary>
    /// Применить все отложенные миграции. Безопасно вызывать повторно.
    /// Возвращает true, если FTS5 доступен (probe = CREATE VIRTUAL TABLE … fts5).
    /// </summary>
    public static bool Migrate(SqliteConnection db, Action<string>? warn = null)
    {
        EnsureVersionTable(db);

        var version = GetVersion(db);
        if (version < 1)
        {
            using var tx = db.BeginTransaction();
            ApplyV1(db);
            SetVersion(db, 1);
            tx.Commit();
        }
        if (version < 2)
        {
            using var tx = db.BeginTransaction();
            ApplyV2(db);
            SetVersion(db, 2);
            tx.Commit();
        }
        if (version < 3)
        {
            using var tx = db.BeginTransaction();
            ApplyV3(db);
            SetVersion(db, 3);
            tx.Commit();
        }
        if (version < 4)
        {
            using var tx = db.BeginTransaction();
            ApplyV4(db);
            SetVersion(db, 4);
            tx.Commit();
        }
        if (version < 5)
        {
            using var tx = db.BeginTransaction();
            ApplyV5(db);
            SetVersion(db, 5);
            tx.Commit();
        }
        if (version < 6)
        {
            using var tx = db.BeginTransaction();
            ApplyV6(db);
            SetVersion(db, 6);
            tx.Commit();
        }
        if (version < 7)
        {
            using var tx = db.BeginTransaction();
            RoutineStore.EnsurePaidSearchSchema(db, tx);
            SetVersion(db, 7);
            tx.Commit();
        }
        if (version < 8)
        {
            using var tx = db.BeginTransaction();
            RoutineStore.EnsurePaidSearchApprovalSchema(db, tx);
            SetVersion(db, 8);
            tx.Commit();
        }
        if (version < 9)
        {
            using var tx = db.BeginTransaction();
            RoutineStore.EnsureDedupSchema(db, tx);
            SetVersion(db, 9);
            tx.Commit();
        }


        // FTS5-probe на каждый Migrate: если движок без FTS5, CREATE VIRTUAL TABLE
        // бросит SqliteException → схема всё равно работает, FTS отключаем.
        var ftsExisted = TableExists(db, "mem_item_fts");
        if (TryCreateFtsTable(db, warn))
        {
            CreateFtsTriggers(db);
            if (!ftsExisted)
                RebuildFts(db); // FTS появился после того, как items уже писались — догоняем
            return true;
        }
        return false;
    }

    private static void EnsureVersionTable(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS schema_version(v INTEGER NOT NULL);";
        cmd.ExecuteNonQuery();
    }

    private static int GetVersion(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(v),0) FROM schema_version;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static void SetVersion(SqliteConnection db, int v)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO schema_version(v) VALUES($v);";
        cmd.Parameters.AddWithValue("$v", v);
        cmd.ExecuteNonQuery();
    }

    private static bool TableExists(SqliteConnection db, string name)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$n;";
        cmd.Parameters.AddWithValue("$n", name);
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }

    private static bool TryCreateFtsTable(SqliteConnection db, Action<string>? warn)
    {
        try
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE VIRTUAL TABLE IF NOT EXISTS mem_item_fts USING fts5(
                    content, content='mem_item', content_rowid='id',
                    tokenize='unicode61 remove_diacritics 2');
                """;
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (SqliteException ex)
        {
            warn?.Invoke($"FTS5 недоступен, SearchFts будет использовать LIKE-fallback: {ex.Message}");
            return false;
        }
    }

    /// <summary>Триггеры держат external-content FTS в синхроне с mem_item.</summary>
    private static void CreateFtsTriggers(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TRIGGER IF NOT EXISTS mem_item_ai AFTER INSERT ON mem_item BEGIN
                INSERT INTO mem_item_fts(rowid, content) VALUES (new.id, new.content);
            END;
            CREATE TRIGGER IF NOT EXISTS mem_item_ad AFTER DELETE ON mem_item BEGIN
                INSERT INTO mem_item_fts(mem_item_fts, rowid, content)
                    VALUES('delete', old.id, old.content);
            END;
            CREATE TRIGGER IF NOT EXISTS mem_item_au AFTER UPDATE OF content ON mem_item BEGIN
                INSERT INTO mem_item_fts(mem_item_fts, rowid, content)
                    VALUES('delete', old.id, old.content);
                INSERT INTO mem_item_fts(rowid, content) VALUES (new.id, new.content);
            END;
            """;
        cmd.ExecuteNonQuery();
    }

    private static void RebuildFts(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        // Штатный external-content rebuild: переливает mem_item в индекс целиком.
        cmd.CommandText = "INSERT INTO mem_item_fts(mem_item_fts) VALUES('rebuild');";
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV1(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS mem_project(
                id          INTEGER PRIMARY KEY,
                name        TEXT NOT NULL UNIQUE,
                description TEXT NOT NULL DEFAULT '',
                created_utc TEXT NOT NULL,
                archived    INTEGER NOT NULL DEFAULT 0);

            CREATE TABLE IF NOT EXISTS mem_person(
                id          INTEGER PRIMARY KEY,
                name        TEXT NOT NULL UNIQUE,
                notes       TEXT NOT NULL DEFAULT '',
                created_utc TEXT NOT NULL);

            CREATE TABLE IF NOT EXISTS mem_meeting(
                id          INTEGER PRIMARY KEY,
                title       TEXT NOT NULL DEFAULT '',
                project_id  INTEGER NULL REFERENCES mem_project(id),
                started_utc TEXT NOT NULL,
                ended_utc   TEXT NULL,
                memory_mode TEXT NOT NULL DEFAULT 'smart',
                use_memory  INTEGER NOT NULL DEFAULT 0,
                write_memory INTEGER NOT NULL DEFAULT 0,
                summary     TEXT NOT NULL DEFAULT '',
                journal_path TEXT NOT NULL DEFAULT '');

            CREATE TABLE IF NOT EXISTS mem_segment(
                id         INTEGER PRIMARY KEY,
                meeting_id INTEGER NOT NULL,
                seq        INTEGER NOT NULL,
                role       TEXT NOT NULL DEFAULT '',
                text       TEXT NOT NULL DEFAULT '',
                speaker    TEXT NULL,
                start_ms   INTEGER NULL,
                end_ms     INTEGER NULL,
                ts_utc     TEXT NOT NULL);

            CREATE TABLE IF NOT EXISTS mem_item(
                id                 INTEGER PRIMARY KEY,
                scope_type         TEXT NOT NULL,
                scope_id           INTEGER NULL,
                type               TEXT NOT NULL,
                content            TEXT NOT NULL,
                importance         REAL NOT NULL DEFAULT 0.5,
                confidence         REAL NOT NULL DEFAULT 0.5,
                pinned             INTEGER NOT NULL DEFAULT 0,
                status             TEXT NOT NULL DEFAULT 'Active',
                valid_from_utc     TEXT NOT NULL,
                valid_until_utc    TEXT NULL,
                superseded_by      INTEGER NULL,
                source_meeting_id  INTEGER NULL,
                source_segment_id  INTEGER NULL,
                source_start_ms    INTEGER NULL,
                source_end_ms      INTEGER NULL,
                speaker            TEXT NULL,
                source             TEXT NOT NULL DEFAULT 'extraction',
                created_utc        TEXT NOT NULL,
                updated_utc        TEXT NOT NULL,
                last_confirmed_utc TEXT NULL);

            CREATE TABLE IF NOT EXISTS mem_embedding(
                item_id INTEGER PRIMARY KEY REFERENCES mem_item(id) ON DELETE CASCADE,
                model   TEXT NOT NULL,
                dim     INTEGER NOT NULL,
                vec     BLOB NOT NULL);

            CREATE TABLE IF NOT EXISTS mem_tag(
                item_id INTEGER NOT NULL REFERENCES mem_item(id) ON DELETE CASCADE,
                tag     TEXT NOT NULL,
                PRIMARY KEY(item_id, tag));

            CREATE TABLE IF NOT EXISTS mem_job(
                id            INTEGER PRIMARY KEY,
                kind          TEXT NOT NULL,
                payload_json  TEXT NOT NULL DEFAULT '',
                status        TEXT NOT NULL DEFAULT 'pending',
                attempts      INTEGER NOT NULL DEFAULT 0,
                run_after_utc TEXT NULL,
                created_utc   TEXT NOT NULL,
                started_utc   TEXT NULL,
                finished_utc  TEXT NULL,
                error         TEXT NULL);

            CREATE INDEX IF NOT EXISTS idx_mem_item_scope      ON mem_item(scope_type, scope_id);
            CREATE INDEX IF NOT EXISTS idx_mem_item_status     ON mem_item(status);
            CREATE INDEX IF NOT EXISTS idx_mem_item_type       ON mem_item(type);
            CREATE INDEX IF NOT EXISTS idx_mem_segment_meeting ON mem_segment(meeting_id, seq);
            CREATE INDEX IF NOT EXISTS idx_mem_job_status      ON mem_job(status, run_after_utc);
            CREATE INDEX IF NOT EXISTS idx_mem_meeting_started ON mem_meeting(started_utc);
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>v2: повестка встречи из Pre-call Brief (PreCallBriefWindow → memory_context).</summary>
    private static void ApplyV2(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "ALTER TABLE mem_meeting ADD COLUMN agenda TEXT NOT NULL DEFAULT '';";
        cmd.ExecuteNonQuery();
    }

    /// <summary>v3 (§6.3 аудита 2026-10-15): теги персистятся нормализованным
    /// ключом (tag, PK — поиск/дедуп регистронезависимы), а отображаемое написание
    /// живёт в tag_disp. Старые строки получают disp = tag (уже нормализованы).</summary>
    private static void ApplyV3(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "ALTER TABLE mem_tag ADD COLUMN tag_disp TEXT NULL;";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "UPDATE mem_tag SET tag_disp = tag WHERE tag_disp IS NULL;";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// v4 (BB-083 «Пространства»): расширяем mem_project до единой сущности
    /// «Пространство» и mem_meeting до единой сущности «Тред», создаём
    /// ScheduledRoutines/RoutineRuns (Этап D) и сидим 6 системных сфер жизни.
    /// SQLite не умеет ADD COLUMN IF NOT EXISTS — проверяем PRAGMA table_info;
    /// сид идемпотентен (name COLLATE NOCASE → UPDATE вместо дубля).
    /// </summary>
    private static void ApplyV4(SqliteConnection db)
    {
        foreach (var (table, column, ddl) in V4Columns)
            AddColumnIfMissing(db, table, column, ddl);

        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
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
                CREATE INDEX IF NOT EXISTS ix_routine_runs_routine
                    ON RoutineRuns(routine_id, started_utc DESC);
                """;
            cmd.ExecuteNonQuery();
        }

        EnsureSystemLifeAreas(db);
    }

    /// <summary>v5 (2.59): ортогональная связь «факт о человеке» — колонка
    /// mem_item.person_id; легаси scope='Person' переносится в person_id, а сфера
    /// факта восстанавливается: проект встречи (source_meeting_id → mem_meeting
    /// .project_id), иначе Global. Факты не теряют пространство, а человек
    /// становится кросс-сферным фильтром.</summary>
    private static void ApplyV5(SqliteConnection db)
    {
        AddColumnIfMissing(db, "mem_item", "person_id",
            "person_id INTEGER NULL REFERENCES mem_person(id) ON DELETE SET NULL");
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE mem_item SET person_id=scope_id WHERE scope_type='Person';
            UPDATE mem_item SET scope_type='Project',
                scope_id=(SELECT project_id FROM mem_meeting
                          WHERE mem_meeting.id=mem_item.source_meeting_id)
            WHERE scope_type='Person' AND source_meeting_id IN
                (SELECT id FROM mem_meeting WHERE project_id IS NOT NULL);
            UPDATE mem_item SET scope_type='Global', scope_id=NULL
            WHERE scope_type='Person';
            CREATE INDEX IF NOT EXISTS idx_mem_item_person ON mem_item(person_id);
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>v6 (2.61): разовое расписание рутин — ScheduledRoutines.date_local
    /// («yyyy-MM-dd», локальная; schedule_kind='one_time'). AddColumnIfMissing
    /// идемпотентен: свежая v4-таблица уже содержит колонку.</summary>
    private static void ApplyV6(SqliteConnection db)
    {
        AddColumnIfMissing(db, "ScheduledRoutines", "date_local",
            "date_local TEXT NOT NULL DEFAULT ''");
    }

    /// <summary>v4-колонки mem_project/mem_meeting (имя, DDL-фрагмент).</summary>
    private static readonly (string Table, string Column, string Ddl)[] V4Columns =
    {
        ("mem_project", "kind",              "kind TEXT NOT NULL DEFAULT 'project'"),
        ("mem_project", "is_system_area",    "is_system_area INTEGER NOT NULL DEFAULT 0"),
        ("mem_project", "workspace_path",    "workspace_path TEXT NULL"),
        ("mem_project", "playbook_markdown", "playbook_markdown TEXT NOT NULL DEFAULT ''"),
        ("mem_project", "default_scenario_id", "default_scenario_id TEXT NULL"),
        ("mem_project", "tool_allowlist_json", "tool_allowlist_json TEXT NULL"),
        ("mem_project", "auto_match_rules_json", "auto_match_rules_json TEXT NOT NULL DEFAULT ''"),
        ("mem_project", "is_isolated",       "is_isolated INTEGER NOT NULL DEFAULT 0"),
        ("mem_project", "last_activity_utc", "last_activity_utc TEXT NULL"),
        ("mem_meeting", "thread_kind",       "thread_kind TEXT NOT NULL DEFAULT 'meeting'"),
        ("mem_meeting", "pinned_goal_markdown", "pinned_goal_markdown TEXT NOT NULL DEFAULT ''"),
        ("mem_meeting", "parent_thread_id",
            "parent_thread_id INTEGER NULL REFERENCES mem_meeting(id) ON DELETE SET NULL"),
        ("mem_meeting", "space_routing_mode", "space_routing_mode TEXT NOT NULL DEFAULT 'auto'"),
    };

    private static void AddColumnIfMissing(SqliteConnection db, string table,
        string column, string ddl)
    {
        using (var info = db.CreateCommand())
        {
            info.CommandText = $"PRAGMA table_info({table});";
            using var r = info.ExecuteReader();
            while (r.Read())
                if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                    return; // колонка уже есть — повторный Migrate идемпотентен
        }

        using var alter = db.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {ddl};";
        alter.ExecuteNonQuery();
    }

    /// <summary>
    /// Сид 6 системных сфер жизни. Идемпотентно и без дублей: строка с таким же
    /// именем (case-insensitive, COLLATE NOCASE) повышается до life_area+system,
    /// иначе вставляется новая. Повторный вызов — no-op.
    /// </summary>
    internal static void EnsureSystemLifeAreas(SqliteConnection db)
    {
        // SQLite COLLATE NOCASE работает только для ASCII — для кириллицы
        // («здоровье» vs «Здоровье») сравниваем в .NET через OrdinalIgnoreCase.
        var existing = new List<(long Id, string Name, string Kind, bool IsSystem, bool Archived)>();
        using (var sel = db.CreateCommand())
        {
            sel.CommandText = "SELECT id, name, kind, is_system_area, archived FROM mem_project;";
            using var r = sel.ExecuteReader();
            while (r.Read())
            {
                existing.Add((
                    r.GetInt64(0),
                    r.IsDBNull(1) ? "" : r.GetString(1),
                    r.IsDBNull(2) ? "project" : r.GetString(2),
                    !r.IsDBNull(3) && r.GetInt64(3) != 0,
                    !r.IsDBNull(4) && r.GetInt64(4) != 0));
            }
        }

        var now = DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var name in SystemLifeAreas.All)
        {
            var match = existing.FirstOrDefault(e =>
                string.Equals(e.Name.Trim(), name, StringComparison.OrdinalIgnoreCase));
            if (match.Id > 0)
            {
                if (match.Kind != "life_area" || !match.IsSystem || match.Archived
                    || !string.Equals(match.Name, name, StringComparison.Ordinal))
                {
                    using var upd = db.CreateCommand();
                    upd.CommandText = """
                        UPDATE mem_project
                        SET name = $name, kind = 'life_area', is_system_area = 1, archived = 0
                        WHERE id = $id;
                        """;
                    upd.Parameters.AddWithValue("$name", name);
                    upd.Parameters.AddWithValue("$id", match.Id);
                    upd.ExecuteNonQuery();
                }
            }
            else
            {
                using var ins = db.CreateCommand();
                ins.CommandText = """
                    INSERT INTO mem_project(name, description, created_utc, archived,
                                            kind, is_system_area, last_activity_utc)
                    VALUES($name, '', $now, 0, 'life_area', 1, $now);
                    """;
                ins.Parameters.AddWithValue("$name", name);
                ins.Parameters.AddWithValue("$now", now);
                ins.ExecuteNonQuery();
            }
        }
    }
}
