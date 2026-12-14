using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Tools.Impl;


/// <summary>
/// База OS-инструментов: availability завязан на BuddyToolsConfig.OsCommandsEnabled
/// (делегат читается на каждый вызов — горячее обновление из настроек).
/// </summary>
public abstract class OsAccessToolBase : BuddyToolBase
{
    private readonly Func<bool> _enabled;

    /// <summary>Настройка SettingsCatalog, снимающая OS-gate (тумблер «Команды ОС»).</summary>
    internal const string OsCommandsSettingsTarget = "voice.oscommands";

    /// <summary>Настройка SettingsCatalog глобального allowlist команд
    /// (точная ссылка для отказа «команда вне списка»).</summary>
    internal const string OsCommandAllowlistSettingsTarget = "voice.oscommandallowlist";

    protected OsAccessToolBase(
        Func<bool>? enabled, string stableId, string name, string description,
        BuddyToolRisk risk, JsonObject schema, bool requiresConfirmation = false)
        : base(stableId, name, description, BuddyToolGroup.OsCommands, risk, schema, requiresConfirmation)
        => _enabled = enabled ?? (() => true);

    public override Task<BuddyToolAvailability> CheckAvailabilityAsync(
        BuddyToolContext context, CancellationToken ct)
        => Task.FromResult(_enabled()
            ? BuddyToolAvailability.Ok
            : BuddyToolAvailability.Unavailable(
                "os-access-disabled",
                "OS commands are disabled in settings",
                OsCommandsSettingsTarget));
}
/// <summary>
/// Запуск приложения/документа (BB-2.60): три пути —
/// 1) <c>app_id</c>: точный идентификатор из app_search (AUMID packaged
///    приложения → запуск через «shell:AppsFolder\&lt;app_id&gt;»; реальный
///    exe/.lnk-путь → напрямую). Точная строка — без ранжирования.
/// 2) <c>path</c>: явный путь к exe/документу (прежнее поведение).
/// 3) <c>name</c>: имя приложения → детерминированный резолв по снимку
///    реально установленных приложений (<see cref="IBuddyInstalledApps"/>):
///    современное packaged приложение выигрывает у legacy при равном
///    совпадении. Никакого угадывания бинаря: «media player» резолвится в
///    фактический AUMID (напр. Microsoft.ZuneMusic_…!…), а не в wmplayer.
/// Неуловимый «запусти по имени» без снимка — честный
/// app-discovery-unavailable, а не молчаливый фолбэк на известные exe.
/// </summary>
public sealed class AppLaunchTool : OsAccessToolBase
{
    private readonly IBuddyAppLauncher _launcher;
    private readonly FileRootsGuard _roots;
    private readonly IBuddyInstalledApps? _installedApps;

    public AppLaunchTool(IBuddyAppLauncher launcher, FileRootsGuard roots,
        Func<bool>? osEnabled = null, IBuddyInstalledApps? installedApps = null) : base(
        osEnabled,
        "app.launch", "app_launch",
        "Launch an application or open a document. To open an installed app, " +
        "prefer app_id: the exact id returned by app_search (a packaged app's " +
        "AppUserModelID like 'Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft." +
        "ZuneMusic', an exe path, or a virtual app id) — it is launched " +
        "exactly, no guessing. Use name for a user-facing app name (resolved " +
        "against the installed-apps inventory; modern packaged apps win over " +
        "legacy ones). Use path for an explicit executable/document path. " +
        "When the user asks for a NEW app or a NEW player, run app_search and " +
        "pick the packaged entry; never guess legacy binaries like wmplayer.",
        BuddyToolRisk.Medium,
        Schema(new JsonObject
        {
            ["app_id"] = Prop("string",
                "Exact app id from app_search (AppUserModelID, exe path, or virtual app id). Launched verbatim."),
            ["path"] = Prop("string", "Executable or document path (or a command resolvable by the shell)."),
            ["name"] = Prop("string", "Installed app name to resolve via the inventory (use app_search first)."),
            ["args"] = Prop("string", "For a browser launch pass one http(s) URL. Use app_id=browser if the user named no browser: Chrome, then Firefox, then Edge. An explicit browser is never substituted. To read or interact with tabs use the permitted browser tools."),
            ["working_dir"] = Prop("string", "Optional working directory; must be inside file roots or owner-consented when set. Only for path launches."),
            ["wait_for_exit"] = Prop("boolean", "Wait for process exit and capture output (default false). Only for path launches."),
        }))
    {
        _launcher = launcher;
        _roots = roots;
        _installedApps = installedApps;
    }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var appId = GetString(arguments, "app_id");
        var name = GetString(arguments, "name");
        var path = GetString(arguments, "path");
        if (string.IsNullOrWhiteSpace(appId) && string.IsNullOrWhiteSpace(path)
            && string.IsNullOrWhiteSpace(name))
        {
            return InvalidArgs("one of app_id, name or path is required");
        }

        // app_id/name — запуск установленного приложения по инвентарю.
        // path вместе с ними — ошибка аргументов (иначе неясно, что запускать).
        if (!string.IsNullOrWhiteSpace(appId) || !string.IsNullOrWhiteSpace(name))
        {
            if (!string.IsNullOrWhiteSpace(path))
                return InvalidArgs("path cannot be combined with app_id/name");
            if (BrowserAppNavigation.TryParse(arguments, out var browser, out var url))
            {
                if (WebSearch.BuddySearchRouting.ReservedApi(url!)) return SafetyDenied("search-api-route", "Use the XMLStock search tool, not a raw API URL.");
                var exe = BrowserAppNavigation.InstalledExecutable(browser!);
                if (exe == null) return UnavailableResult("Requested browser executable not found. No other browser was opened.");
                var opened = await _launcher.LaunchAsync(exe, url!.AbsoluteUri, workingDir: null, waitForExit: false, ct).ConfigureAwait(false);
                return opened.Error != null ? Fail("launch-failed", opened.Error) : BuddyToolResult.Success(new JsonObject
                {
                    ["launched_app_id"] = appId ?? name, ["browser"] = Path.GetFileNameWithoutExtension(exe), ["url"] = url.AbsoluteUri, ["via"] = "browser-url"
                });
            }
            return await LaunchInstalledAsync(
                appId, name, GetString(arguments, "args"), context, ct).ConfigureAwait(false);
        }


        string? workDir = null;
        var workDirArg = GetString(arguments, "working_dir");
        if (arguments.TryGetProperty("working_dir", out _))
        {
            // BB-2.62: вне корней — карточка согласия владельца (Open).
            var res = await FileAccessConsent.TryResolveAsync(_roots, context,
                workDirArg, BuddyFileConsentOperation.Open,
                Descriptor.StableId, ct, directoryOperand: true).ConfigureAwait(false);
            if (!res.Ok)
                return SafetyDenied("path-outside-roots", "working_dir: " + res.DenyReason,
                    OsAccessToolBase.FileRootsSettingsTarget);
            workDir = res.Path;
            if (!Directory.Exists(workDir)) return InvalidArgs("working_dir does not exist: " + workDir);
        }

        try
        {
            var res = await _launcher.LaunchAsync(
                path!.Trim(), GetString(arguments, "args"), workDir,
                GetBool(arguments, "wait_for_exit"), ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["exit_code"] = res.ExitCode,
                ["stdout_tail"] = Tail(res.StdoutTail ?? "", 4 * 1024),
                ["error"] = res.Error,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return Fail("launch-failed", ex.Message);
        }
    }

    /// <summary>
    /// Запуск по app_id (точный) или name (резолв по инвентарю). Реальный
    /// exe-файл идёт напрямую через launcher; всё остальное — через
    /// «shell:AppsFolder\&lt;appId&gt;» (работает и для AUMID, и для exe- и
    /// виртуальных AppID — та же механика, что у Меню Пуск).
    /// </summary>
    private async Task<BuddyToolResult> LaunchInstalledAsync(
        string? appId, string? name, string? args,
        BuddyToolContext context, CancellationToken ct)
    {
        IReadOnlyList<BuddyInstalledApp>? snapshot = null;
        if (_installedApps != null)
        {
            try { snapshot = await _installedApps.GetSnapshotAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                return UnavailableResult($"installed-apps enumeration failed: {ex.Message}");
            }
        }

        string? effectiveId = appId?.Trim();
        BuddyInstalledApp? chosen = null;

        if (!string.IsNullOrEmpty(effectiveId))
        {
            // Точный id: инвентарь нужен только для имени в ответе.
            if (snapshot != null)
            {
                foreach (var app in snapshot)
                {
                    if (string.Equals(app.AppId, effectiveId, StringComparison.OrdinalIgnoreCase))
                    { chosen = app; break; }
                }
            }
        }
        else
        {
            if (_installedApps == null || snapshot == null)
                return UnavailableResult(
                    "app-discovery-unavailable: no installed-apps inventory; pass an explicit app_id or path");
            var resolved = InstalledAppResolver.Resolve(snapshot, name!);
            if (resolved.Status == InstalledAppResolver.StatusKind.NotFound)
                return Fail("app-not-found",
                    $"No installed app matches \"{name}\". Use app_search to list real apps.");
            if (resolved.Status == InstalledAppResolver.StatusKind.Ambiguous)
            {
                var cands = new JsonArray();
                foreach (var c in resolved.Candidates)
                    cands.Add(InstalledAppResolver.ToJson(c));
                return new BuddyToolResult(BuddyToolResultKind.ExecutorError,
                    Output: new JsonObject { ["candidates"] = cands },
                    ErrorCode: "app-ambiguous",
                    UserMessage: $"\"{name}\" matches several installed apps; retry with the exact app_id.");
            }
            chosen = resolved.Match;
            effectiveId = chosen!.AppId;
        }

        string fileName, launchArgs;
        if (File.Exists(effectiveId))
        {
            // Реальный путь (exe/.lnk-классика): прямой запуск прежним способом.
            fileName = effectiveId;
            launchArgs = args ?? "";
        }
        else
        {
            fileName = "explorer.exe";
            launchArgs = $"shell:AppsFolder\\{effectiveId}";
        }

        try
        {
            var res = await _launcher.LaunchAsync(
                fileName, launchArgs, workingDir: null,
                waitForExit: false, ct).ConfigureAwait(false);
            if (res.Error != null)
                return Fail("launch-failed", res.Error);
            var output = new JsonObject
            {
                ["launched_app_id"] = effectiveId,
                ["launched_name"] = chosen?.Name,
                ["via"] = fileName == "explorer.exe" ? "shell:AppsFolder" : "path",
                ["note"] = fileName == "explorer.exe"
                    ? "args/working_dir/wait_for_exit do not apply to installed-app launches"
                    : null,
            };
            return BuddyToolResult.Success(output);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return Fail("launch-failed", ex.Message);
        }
    }

}

/// <summary>
/// app_search (BB-2.60): поиск по фактически установленным приложениям
/// (снимок <see cref="IBuddyInstalledApps"/> — перечисление shell:AppsFolder
/// на хосте). Возвращает реальные name/app_id/kind; модель передаёт выбранный
/// app_id в app_launch — так «новый проигрыватель» запускает современный
/// packaged Media Player (AUMID), а не угадывает wmplayer и не требует
/// расширения os_command allowlist. Read-only: НЕ зависит от тумблера
/// OsCommandsEnabled — открытие (app_launch) gated, а перечисление безопасно:
/// модель обязана искать по факту, а не говорить «blocked» без проверки.
/// </summary>
public sealed class AppSearchTool : BuddyToolBase
{
    private readonly IBuddyInstalledApps? _installedApps;

    public AppSearchTool(IBuddyInstalledApps? installedApps) : base(
        "app.search", "app_search",
        "Search applications actually installed on this machine (Start Menu " +
        "inventory: packaged/UWP and classic). Returns name, app_id, kind and " +
        "package_family for each match — pass a returned app_id to app_launch " +
        "to open it exactly. Use this BEFORE launching an app by name; for a " +
        "NEW or MODERN app pick the entry with kind='packaged'.",
        BuddyToolGroup.OsCommands,
        BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["query"] = Prop("string", "App name or fragment; query in the language of the Start Menu names, or a family/app id fragment."),
            ["limit"] = Prop("integer", "Max results (default 8)."),
        }, "query"))
        => _installedApps = installedApps;

    public override Task<BuddyToolAvailability> CheckAvailabilityAsync(
        BuddyToolContext context, CancellationToken ct)
        => Task.FromResult(_installedApps != null
            ? BuddyToolAvailability.Ok
            : BuddyToolAvailability.Unavailable("app-discovery-unavailable",
                "installed-apps inventory is not wired on this host"));


    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var query = GetString(arguments, "query");
        if (string.IsNullOrWhiteSpace(query))
            return InvalidArgs("query is required");
        if (_installedApps == null)
            return UnavailableResult("app-discovery-unavailable: no installed-apps inventory");

        IReadOnlyList<BuddyInstalledApp> snapshot;
        try { snapshot = await _installedApps.GetSnapshotAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return UnavailableResult($"installed-apps enumeration failed: {ex.Message}");
        }

        var limit = GetInt(arguments, "limit") ?? 8;
        if (limit <= 0) limit = 8;
        var ranked = InstalledAppResolver.Rank(snapshot, query)
            .Take(limit)
            .Select(r => InstalledAppResolver.ToJson(r))
            .ToList();
        var arr = new JsonArray();
        foreach (var j in ranked) arr.Add(j);
        return BuddyToolResult.Success(new JsonObject
        {
            ["apps"] = arr,
            ["count"] = ranked.Count,
        });
    }
}

/// <summary>
/// Детерминированный ранжировщик installed-apps (BB-2.60), чистая логика:
/// словесное покрытие запроса по Name (основной корпус) и по словам AppId/
/// PackageFamilyName (вторичный, слабее), + бонусы exact/prefix и packaged.
/// «Новый» в запросе усиливает предпочтение packaged-приложения.
/// Единственный источник правды для app_search и app_launch(name).
/// </summary>
public static class InstalledAppResolver
{
    public enum StatusKind { Found, NotFound, Ambiguous }

    public sealed record Scored(BuddyInstalledApp App, int Score);

    public sealed record Result(
        StatusKind Status,
        BuddyInstalledApp? Match,
        IReadOnlyList<BuddyInstalledApp> Candidates);

    /// <summary>Маркеры «нового» приложения в запросе: усиливают packaged.</summary>
    private static readonly HashSet<string> NewMarkers = new(StringComparer.Ordinal)
        { "new", "новый", "новая", "новое", "новые", "modern", "modernized" };

    /// <summary>Ранжированный список совпадений (score &gt; 0), детерминированно:
    /// score ↓ → packaged ↓ → короткое имя ↑ → имя ↑ → app_id ↑.</summary>
    public static IReadOnlyList<Scored> Rank(IReadOnlyList<BuddyInstalledApp> apps, string query)
    {
        var scored = new List<Scored>();
        foreach (var app in apps)
        {
            var s = Score(app, query);
            if (s > 0) scored.Add(new Scored(app, s));
        }
        return scored
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.App.IsPackaged)
            .ThenBy(x => x.App.Name.Length)
            .ThenBy(x => x.App.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.App.AppId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Лучший матч для запуска: NotFound (ничего со score &gt; 0), Ambiguous
    /// (два разных app_id с одинаковым score и одинаковым kind — честный
    /// список кандидатов модели вместо молчаливого выбора), иначе Found.
    /// </summary>
    public static Result Resolve(IReadOnlyList<BuddyInstalledApp> apps, string query)
    {
        var ranked = Rank(apps, query);
        if (ranked.Count == 0)
            return new Result(StatusKind.NotFound, null, Array.Empty<BuddyInstalledApp>());
        var top = ranked[0];
        var tied = ranked
            .Where(r => r.Score == top.Score && r.App.IsPackaged == top.App.IsPackaged
                        && !string.Equals(r.App.AppId, top.App.AppId, StringComparison.OrdinalIgnoreCase))
            .Take(4)
            .ToList();
        if (tied.Count > 0)
        {
            var cands = new List<BuddyInstalledApp> { top.App };
            cands.AddRange(tied.Select(t => t.App));
            return new Result(StatusKind.Ambiguous, null, cands);
        }
        return new Result(StatusKind.Found, top.App,
            ranked.Take(5).Select(r => r.App).ToList());
    }

    /// <summary>JSON-строка результата для модели (name/app_id/kind/family/score).</summary>
    public static JsonObject ToJson(Scored s) => new()
    {
        ["name"] = s.App.Name,
        ["app_id"] = s.App.AppId,
        ["kind"] = s.App.IsPackaged ? "packaged" : "classic",
        ["package_family"] = s.App.PackageFamilyName,
        ["score"] = s.Score,
    };

    /// <summary>Плоская JSON-строка приложения без score (для candidates app-ambiguous).</summary>
    public static JsonObject ToJson(BuddyInstalledApp app) => new()
    {
        ["name"] = app.Name,
        ["app_id"] = app.AppId,
        ["kind"] = app.IsPackaged ? "packaged" : "classic",
        ["package_family"] = app.PackageFamilyName,
    };

    // ---- scoring ----

    /// <summary>
    /// &gt;0 — кандидат. Слова запроса ищутся в словах имени (startsWith, для
    /// слов ≥4 символов — и contains): «media player» покрывает «Windows Media
    /// Player Legacy» и «Media Player». Вторичный корпус — слова AppId и
    /// PackageFamilyName («Microsoft.Windows.MediaPlayer32» → media+player).
    /// </summary>
    public static int Score(BuddyInstalledApp app, string rawQuery)
    {
        var (query, wantsNew) = NormalizeQuery(rawQuery);
        if (query.Length == 0) return 0;

        var name = (app.Name ?? "").Trim();
        var queryWords = Words(query);
        var nameWords = Words(Normalize(name));

        int score = 0;
        if (string.Equals(Normalize(name), query, StringComparison.Ordinal))
            score += 100;
        else if (Normalize(name).StartsWith(query, StringComparison.Ordinal))
            score += 80;
        else if (Normalize(name).Contains(query, StringComparison.Ordinal))
            score += 55;

        var covered = Coverage(queryWords, nameWords);
        score += covered * 10;

        // Вторичный корпус: AppId + PackageFamilyName (хвост «8wekyb3d8bbwe»
        // без букв a–z кроме hex не мешает — слова запроса осмысленные).
        var idWords = Words(Normalize(app.AppId ?? ""))
            .Concat(Words(Normalize(app.PackageFamilyName ?? "")))
            .ToList();
        var idCovered = Coverage(queryWords, idWords);
        score += idCovered * 6;

        // BB-2.60 #8: локализованные имена («Медиаплеер») не пересекаются
        // со словами запроса на другом языке («новый проигрыватель»,
        // «media player»). Алиасы добавляют канонические слова КОНЦЕПЦИИ
        // только когда в РЕАЛЬНОМ корпусе (имя или AppId/семейство) уже есть
        // её токены — медиаплеер/mediaplayer32/zunemusic/pleer → плеер,
        // проигрыватель, media, player. Ничего не выдумываем: алиас не
        // создаёт записи, только лечит языковой зазор у существующих.
        if (queryWords.Any(q => IsPlayerToken(q))
            && (nameWords.Any(IsPlayerToken) || idWords.Any(IsPlayerToken)))
        {
            var corpus = nameWords.Concat(idWords).ToList();
            foreach (var alias in PlayerAliases)
                if (!corpus.Contains(alias)) corpus.Add(alias);
            var extra = Coverage(queryWords, corpus) - covered - idCovered;
            if (extra > 0) score += extra * 6;
        }

        if (score == 0) return 0;

        // Packaged-приложение — современная установка: выигрывает равное
        // совпадение у legacy («media player» → ZuneMediaPlayer, не wmplayer);
        // явное «новый» — доминирующий приоритет над любым частичным legacy.
        if (app.IsPackaged) score += wantsNew ? 20 : 12;
        return score;
    }

    /// <summary>Покрытие слов запроса словами корпуса (каждое слово запроса
    /// считается один раз; startsWith для коротких, contains для ≥4).</summary>
    private static int Coverage(IReadOnlyList<string> queryWords, IReadOnlyList<string> corpus)
    {
        var covered = 0;
        foreach (var qw in queryWords)
        {
            foreach (var cw in corpus)
            {
                if (cw.StartsWith(qw, StringComparison.Ordinal) ||
                    (qw.Length >= 4 && cw.Contains(qw, StringComparison.Ordinal)))
                { covered++; break; }
            }
        }
        return covered;
    }

    /// <summary>Концепт «медиаплеер»: консервативный набор синонимов ru/en
    /// для лечения языкового зазора по фактическому корпусу (см. Score).</summary>
    private static readonly string[] PlayerAliases =
        { "media", "player", "медиа", "плеер", "проигрыватель", "медиаплеер" };

    /// <summary>Токен корпуса/запроса, указывающий на концепт «медиаплеер»:
    /// слитные id-ослики (mediaplayer32, zunemusic, wmp, wmploc) и формы
    /// «плеер/проигрыватель» в русских именах.</summary>
    private static bool IsPlayerToken(string word)
        => PlayerAliases.Contains(word)
           || word is "mediaplayer" or "mediaplayer32" or "zunemusic"
                or "wmp" or "wmplayer" or "wmploc"
           || word.StartsWith("медиаплеер", StringComparison.Ordinal)
           || word.StartsWith("проигрывател", StringComparison.Ordinal);

    /// <summary>Нормализация + вынос маркеров «новый» из запроса.</summary>
    internal static (string Query, bool WantsNew) NormalizeQuery(string raw)
    {
        var words = Words(Normalize(raw));
        var kept = words.Where(w => !NewMarkers.Contains(w)).ToList();
        return (string.Join(' ', kept), kept.Count != words.Count);
    }

    /// <summary>lower-invariant + схлопывание пробелов.</summary>
    internal static string Normalize(string s)
        => string.Join(' ', (s ?? "")
            .Trim()
            .ToLowerInvariant()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Слова: разбиение по не-буквам/цифрам на уже нормализованной
    /// строке («microsoft.windows.mediaplayer32» → microsoft, windows,
    /// mediaplayer32; «_8wekyb3d8bbwe» → 8wekyb3d8bbwe). Подслова внутри
    /// слитного токена покрывает contains-сопоставление ≥4 букв.</summary>
    internal static List<string> Words(string normalized)
    {
        var words = new List<string>();
        var sb = new System.Text.StringBuilder();
        void Flush()
        {
            if (sb.Length > 0) { words.Add(sb.ToString()); sb.Clear(); }
        }
        foreach (var ch in normalized)
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            else Flush();
        }
        Flush();
        return words;
    }
}

/// <summary>Открыть путь в Проводнике. Путь ограничен file roots.</summary>
public sealed class ExplorerOpenTool : OsAccessToolBase
{
    private readonly IBuddyFileShell _shell;
    private readonly FileRootsGuard _roots;

    public ExplorerOpenTool(IBuddyFileShell shell, FileRootsGuard roots, Func<bool>? osEnabled = null) : base(
        osEnabled, "explorer.open", "explorer_open",
        "Open a file or folder in Windows Explorer. Path inside configured file roots " +
        "or the space workspace; outside roots the owner may grant it via the consent card.",
        BuddyToolRisk.Low,
        Schema(new JsonObject { ["path"] = Prop("string", "Path inside allowed roots (or owner-consented).") }, "path"))
    {
        _shell = shell;
        _roots = roots;
    }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        // BB-2.62: вне корней — ленивая карточка согласия (операция Open).
        var res = await FileAccessConsent.TryResolveAsync(_roots, context,
            GetString(arguments, "path"), BuddyFileConsentOperation.Open,
            Descriptor.StableId, ct).ConfigureAwait(false);
        if (!res.Ok)
            return SafetyDenied("path-outside-roots", res.DenyReason,
                OsAccessToolBase.FileRootsSettingsTarget);
        var path = res.Path;
        try
        {
            await _shell.OpenInExplorerAsync(path, ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject { ["opened"] = path });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return Fail("explorer-open-failed", ex.Message);
        }
    }
}


/// <summary>Открыть папку в Проводнике Windows для пользователя — БЕЗ ограничения
/// file roots (explorer_open ограничен корнями) и БЕЗ флага OsCommandsEnabled:
/// это не shell-команда — только explorer.exe с одним валидированным путём, что
/// нужно и для оффера «открыть папку расширения» при выключенных OS-командах.
/// Принимает абсолютный путь ИЛИ имя известной папки пользователя
/// («Загрузки», «Downloads», «Рабочий стол», «Документы» и т.п.) — имена
/// резолвятся через Environment.SpecialFolder + User Shell Folders (Downloads),
/// поэтому запрос «открой папку Загрузки» не требует знания буквы диска.
/// Любой существующий путь: для каталога запускается explorer.exe &lt;path&gt;,
/// для файла — explorer.exe /select,&lt;path&gt; (IBuddyFileShell реализует launch).</summary>
public sealed class DesktopOpenFolderTool : BuddyToolBase
{
    private readonly IBuddyFileShell _shell;

    public DesktopOpenFolderTool(IBuddyFileShell shell, Func<bool>? osEnabled = null) : base(
        "desktop.open_folder", "desktop_open_folder",
        "Open a folder in Windows Explorer for the user. path accepts an absolute " +
        "path OR a well-known user folder name (case-insensitive): \"Downloads\", \"Desktop\", " +
        "\"Documents\", \"Pictures\", \"Music\", \"Videos\" — Russian names work too " +
        "(\"Загрузки\", \"Рабочий стол\", \"Мои документы\", \"Изображения\"). " +
        "For a file path Explorer selects the file. Launches explorer.exe only; " +
        "never runs other commands.",
        BuddyToolGroup.OsCommands, BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["path"] = Prop("string",
                "Absolute path to an existing folder (or file to select), OR a known folder name: " +
                "Downloads, Desktop, Documents, Pictures, Music, Videos — incl. Russian " +
                "Загрузки, Рабочий стол, Мои документы/Документы, Изображения, Музыка, Видео."),
        }, "path"))
        => _shell = shell;

    /// <summary>
    /// Алиасы известных папок → SpecialFolder. Сопоставление OrdinalIgnoreCase:
    /// модель может прислать «загрузки»/«DOWNLOADS»/«рабочий стол» как угодно.
    /// Downloads вынесено отдельно: в SpecialFolder члена нет (см. ниже).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, Environment.SpecialFolder> s_knownFolderAliases =
        new Dictionary<string, Environment.SpecialFolder>(StringComparer.OrdinalIgnoreCase)
        {
            ["desktop"] = Environment.SpecialFolder.Desktop,
            ["рабочий стол"] = Environment.SpecialFolder.Desktop,
            ["desktop folder"] = Environment.SpecialFolder.Desktop,
            ["documents"] = Environment.SpecialFolder.MyDocuments,
            ["my documents"] = Environment.SpecialFolder.MyDocuments,
            ["документы"] = Environment.SpecialFolder.MyDocuments,
            ["мои документы"] = Environment.SpecialFolder.MyDocuments,
            ["pictures"] = Environment.SpecialFolder.MyPictures,
            ["photos"] = Environment.SpecialFolder.MyPictures,
            ["images"] = Environment.SpecialFolder.MyPictures,
            ["изображения"] = Environment.SpecialFolder.MyPictures,
            ["картинки"] = Environment.SpecialFolder.MyPictures,
            ["мои рисунки"] = Environment.SpecialFolder.MyPictures,
            ["music"] = Environment.SpecialFolder.MyMusic,
            ["музыка"] = Environment.SpecialFolder.MyMusic,
            ["моя музыка"] = Environment.SpecialFolder.MyMusic,
            ["videos"] = Environment.SpecialFolder.MyVideos,
            ["movies"] = Environment.SpecialFolder.MyVideos,
            ["видео"] = Environment.SpecialFolder.MyVideos,
            ["мои видео"] = Environment.SpecialFolder.MyVideos,
        };

    private static readonly HashSet<string> s_downloadsAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "downloads", "download", "загрузки", "загрузка", "папка загрузки",
    };

    /// <summary>
    /// Резолвит имя известной папки пользователя в путь. true — имя распознано;
    /// resolvedPath может указывать на отсутствующий каталог (отсутствие —
    /// честная ошибка «path does not exist» на уровне вызова).
    /// </summary>
    internal static bool TryResolveKnownFolder(string name, out string? resolvedPath)
    {
        resolvedPath = null;
        var key = name.Trim().Trim('"', '\'').TrimEnd('\\', '/');
        if (key.Length == 0) return false;
        if (s_downloadsAliases.Contains(key))
        {
            resolvedPath = ResolveDownloadsFolder();
            return resolvedPath != null;
        }
        if (!s_knownFolderAliases.TryGetValue(key, out var folder)) return false;
        var p = Environment.GetFolderPath(folder);
        if (string.IsNullOrEmpty(p)) return false;
        resolvedPath = p;
        return true;
    }

    /// <summary>
    /// Папка Downloads: Environment.SpecialFolder члена для неё нет. Читаем
    /// Known Folder из реестра (User Shell Folders, GUID FOLDERID_Downloads) —
    /// так учитываются перенаправления OneDrive и переезд профиля; фолбэк —
    /// %USERPROFILE%\Downloads. null — имя не удалось развернуть в путь.
    /// </summary>
    private static string? ResolveDownloadsFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
                if (key?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") is string raw
                    && raw.Length > 0)
                {
                    var expanded = Environment.ExpandEnvironmentVariables(raw);
                    if (System.IO.Path.IsPathFullyQualified(expanded))
                        return expanded;
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or IOException
                or UnauthorizedAccessException or ObjectDisposedException)
            {
                // Реестр недоступен — уходим в фолбэк по UserProfile.
            }
        }
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(profile) ? null : System.IO.Path.Combine(profile, "Downloads");
    }

    public override Task<BuddyToolAvailability> CheckAvailabilityAsync(
        BuddyToolContext context, CancellationToken ct)
        => Task.FromResult(BuddyToolAvailability.Ok);

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var path = GetString(arguments, "path")?.Trim();
        if (string.IsNullOrEmpty(path))
            return InvalidArgs("argument 'path' (absolute path or known folder name like \"Downloads\"/\"Загрузки\") is required");
        if (!System.IO.Path.IsPathFullyQualified(path))
        {
            if (!TryResolveKnownFolder(path, out var known))
                return InvalidArgs(
                    $"path must be absolute or a known folder name (Downloads, Desktop, Documents, " +
                    $"Pictures, Music, Videos / Загрузки, Рабочий стол, Документы…): {path}");
            path = known!;
        }
        if (!Directory.Exists(path) && !File.Exists(path))
            return InvalidArgs($"path does not exist: {path}");
        try
        {
            await _shell.OpenInExplorerAsync(path, ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject { ["opened"] = path });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return Fail("open-folder-failed", ex.Message);
        }
    }
}

/// <summary>
/// Произвольная shell-команда (BB-083/BB-2.59): stdout И stderr с флагом
/// truncated, exit_code/duration_ms/timed_out. Таймаут и лимит захвата
/// настраиваются (OsCommandTimeoutSeconds/OsCommandOutputMaxChars; 0 = без
/// лимита). По умолчанию cwd = WorkspacePath активного пространства; явный
/// working_dir обязан попадать в file roots или WorkspacePath. Двойной
/// allowlist команд: глобальный (настройка OsCommandAllowlist) сужается
/// пространственным (ToolAllowlistJson.allowed_commands) — команда вне списка
/// даёт явный отказ без карточки, если подтверждение не было выдано
/// диспетчером. RequiresConfirmation — карточка при AskEach; AllowAll без
/// подтверждения. При таймауте/отмене процесс убивается целиком
/// (Kill(entireProcessTree)) — дочерние процессы не тикают.
/// </summary>
public sealed class OsCommandTool : OsAccessToolBase
{
    /// <summary>Кеп таймаута, когда настройка не подключена (как в настройке по умолчанию).</summary>
    public const int FallbackTimeoutCapSeconds = 180;
    /// <summary>Лимит захвата каждого потока, когда настройка не подключена (32KiB по TZ §2.4).</summary>
    public const int FallbackStreamCaptureLimitBytes = 32 * 1024;
    // legacy-контракт launcher'а (stdout tail 4KB) сохранён для совместимости ветки _launcher

    private readonly IBuddyAppLauncher _launcher;
    private readonly FileRootsGuard _roots;
    private readonly Func<string, string?, string?, TimeSpan, int, CancellationToken, Task<OsCommandRun>>? _run;
    private readonly Func<int>? _getTimeoutCapSec;
    private readonly Func<int>? _getOutputMaxChars;
    private readonly Func<IReadOnlyList<string>>? _getCommandAllowlist;

    /// <param name="run">Опциональный раннер процесса; null → OsCommandRunner.RunAsync
    /// (новый формат: stderr/duration/timed_out). Launcher-ветка остаётся для совместимости.</param>
    /// <param name="getTimeoutCapSec">Живой дефолт и кеп таймаута в секундах
    /// (0 → без лимита); null → FallbackTimeoutCapSeconds.</param>
    /// <param name="getOutputMaxChars">Живой лимит символов на stdout и stderr
    /// (0 → без лимита); null → FallbackStreamCaptureLimitBytes.</param>
    /// <param name="getCommandAllowlist">Глобальный allowlist команд (сужает
    /// поверх пространственного); null/пустой → без глобального ограничения.</param>
    public OsCommandTool(IBuddyAppLauncher launcher, FileRootsGuard roots,
        Func<bool>? osEnabled = null,
        Func<string, string?, string?, TimeSpan, int, CancellationToken, Task<OsCommandRun>>? run = null,
        Func<int>? getTimeoutCapSec = null,
        Func<int>? getOutputMaxChars = null,
        Func<IReadOnlyList<string>>? getCommandAllowlist = null) : base(
        osEnabled,
        "os.command", "os_command",
        "Run a shell command and capture stdout and stderr (each capped by the " +
        "output-limit setting with a truncated flag), exit code, duration_ms, " +
        "timed_out. Timeout defaults to the configured cap (0 = unlimited); on " +
        "timeout the whole process tree is killed. Default working directory is " +
        "roots, the workspace, or an owner-consented folder). A global command allowlist and per-space " +
        "allowed_commands may restrict commands. Marked requires-confirmation " +
        "(card under AskEach; AllowAll executes directly).",
        BuddyToolRisk.High,
        Schema(new JsonObject
        {
            ["command"] = Prop("string", "Executable or shell command file name."),
            ["args"] = Prop("string", "Command-line arguments."),
            ["working_dir"] = Prop("string",
                "Working directory; must be inside file roots, the space workspace, or owner-consented. " +
                "Defaults to the active space workspace when configured."),
            ["timeout_seconds"] = Prop("integer",
                "Timeout in seconds (defaults to the configured cap; 0 = unlimited). " +
                "Alias 'timeout_sec' accepted."),
        }, "command"),
        requiresConfirmation: true)
    {
        _launcher = launcher;
        _roots = roots;
        _run = run;
        _getTimeoutCapSec = getTimeoutCapSec;
        _getOutputMaxChars = getOutputMaxChars;
        _getCommandAllowlist = getCommandAllowlist;
    }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var command = GetString(arguments, "command");
        if (string.IsNullOrWhiteSpace(command))
            return InvalidArgs("command is required");
        var args = GetString(arguments, "args");

        // Глобальный allowlist (настройка OsCommandAllowlist) — сужает поверх
        // пространственного: при активном списке команда вне его — чистый отказ,
        // если диспетчер не выдал подтверждение (ApprovalConfirmed). Ссылка —
        // на сам редактор списка, а не на тумблер OS-команд.
        var globalAllowed = _getCommandAllowlist?.Invoke();
        if (globalAllowed != null && globalAllowed.Count > 0
            && !SpaceToolPolicy.CommandAllowed(globalAllowed, command, args)
            && context?.ApprovalConfirmed != true)
        {
            return SafetyDenied("command-not-allowed",
                "Команда не входит в глобальный список разрешённых команд (OsCommandAllowlist) " +
                "и требует подтверждения пользователя. Одноразовое «Разрешить» не добавляет " +
                "её в список — постоянное разрешение правится в настройке.",
                OsAccessToolBase.OsCommandAllowlistSettingsTarget);
        }
        // Защита вглубь: при активном списке allowed_commands неразрешённая команда —
        // чистый отказ, если диспетчер не выдал подтверждение (ApprovalConfirmed).
        var spaceSpec = SpaceToolPolicy.Parse(context?.SpaceToolAllowlistJson);
        if (spaceSpec?.AllowedCommands.Count > 0
            && !SpaceToolPolicy.CommandAllowed(spaceSpec, command, args)
            && context?.ApprovalConfirmed != true)
        {
            return SafetyDenied("command-not-allowed",
                "Команда не входит в allowed_commands активного пространства и требует " +
                "подтверждения пользователя. Список правится в настройках пространства.",
                BuddyPermissionSettingsTarget.ForSpace(context?.PolicySpaceId));
        }

        // working_dir: явный — roots/WorkspacePath либо разово/постоянно
        // согласованная владельцем папка (BB-2.62, Open); иначе — WorkspacePath.
        string? workDir = null;
        var workDirArg = GetString(arguments, "working_dir");
        if (arguments.TryGetProperty("working_dir", out _))
        {
            var res = await FileAccessConsent.TryResolveAsync(_roots, context,
                workDirArg, BuddyFileConsentOperation.Open,
                Descriptor.StableId, ct, directoryOperand: true).ConfigureAwait(false);
            if (!res.Ok)
                return SafetyDenied("path-outside-roots", "working_dir: " + res.DenyReason,
                    OsAccessToolBase.FileRootsSettingsTarget);
            workDir = res.Path;
            if (!Directory.Exists(workDir))
                return InvalidArgs("working_dir does not exist: " + workDir);
        }
        else if (!string.IsNullOrEmpty(context?.SpaceWorkspacePath))
        {
            workDir = SpaceToolPolicy.NormalizeWorkspacePath(context.SpaceWorkspacePath);
            if (workDir == null || !Directory.Exists(workDir))
                return SafetyDenied("path-outside-roots", "The space workspace is unsafe or unavailable.",
                    OsAccessToolBase.FileRootsSettingsTarget);
        }

        // Таймаут: аргумент опускается до настроенного кепа; кеп 0 — без лимита.
        var cap = _getTimeoutCapSec?.Invoke() ?? FallbackTimeoutCapSeconds;
        var requested = GetInt(arguments, "timeout_seconds") ?? GetInt(arguments, "timeout_sec");
        TimeSpan timeout;
        if (cap <= 0)
            timeout = requested is > 0 ? TimeSpan.FromSeconds(requested.Value) : Timeout.InfiniteTimeSpan;
        else
            timeout = TimeSpan.FromSeconds(Math.Clamp(requested ?? cap, 1, cap));

        // Лимит захвата: 0 в настройке — без лимита (int.MaxValue как маркер).
        var configuredMaxChars = _getOutputMaxChars?.Invoke() ?? FallbackStreamCaptureLimitBytes;
        var maxChars = configuredMaxChars <= 0 ? int.MaxValue : configuredMaxChars;

        try
        {
            if (_run != null)
            {
                var res = await _run(command.Trim(), args, workDir, timeout, maxChars, ct).ConfigureAwait(false);
                return SuccessResult(res, maxChars);
            }

            // Legacy-ветка: app-реализация launcher'а ещё на старом контракте
            // (stderr/duration появятся при миграции app на OsCommandRunner).
            var legacy = await _launcher.RunCommandAsync(
                command.Trim(), args, workDir, timeout, ct)
                .ConfigureAwait(false);
            var stderr = legacy.Stderr ?? "";
            var timedOut = legacy.TimedOut ?? (legacy.ExitCode == null && legacy.Error != null);
            var stdout = Truncate(legacy.StdoutTail ?? "", maxChars, out var outTrunc);
            var stderrTrunc = Truncate(stderr, maxChars, out var errTrunc);
            return BuddyToolResult.Success(new JsonObject
            {
                ["command"] = command.Trim(),
                ["exit_code"] = legacy.ExitCode,
                ["stdout"] = stdout,
                ["stdout_truncated"] = outTrunc,
                ["stderr"] = stderrTrunc,
                ["stderr_truncated"] = errTrunc,
                ["truncated"] = outTrunc || errTrunc,
                ["duration_ms"] = legacy.DurationMs ?? -1,
                ["timed_out"] = timedOut,
                ["error"] = legacy.Error,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return Fail("command-failed", ex.Message);
        }
    }

    private static BuddyToolResult SuccessResult(OsCommandRun res, int maxChars)
    {
        var stdout = Truncate(res.Stdout ?? "", maxChars, out var outTrunc);
        var stderr = Truncate(res.Stderr ?? "", maxChars, out var errTrunc);
        var stdoutTruncated = res.StdoutTruncated || outTrunc;
        var stderrTruncated = res.StderrTruncated || errTrunc;
        return BuddyToolResult.Success(new JsonObject
        {
            ["exit_code"] = res.ExitCode,
            ["stdout"] = stdout,
            ["stderr"] = stderr,
            ["truncated"] = stdoutTruncated || stderrTruncated,
            ["stdout_truncated"] = stdoutTruncated,
            ["stderr_truncated"] = stderrTruncated,
            ["duration_ms"] = res.DurationMs,
            ["timed_out"] = res.TimedOut,
            ["error"] = res.Error,
        });
    }

    /// <summary>Усечение до лимита захвата; возвращает флаг «отрезали».
    /// maxChars == int.MaxValue — без лимита.</summary>
    private static string Truncate(string s, int maxChars, out bool truncated)
    {
        truncated = s.Length > maxChars;
        return truncated ? s[..maxChars] : s;
    }
}

/// <summary>Результат прогона процесса контракта BB-2.59 (раздельные флаги усечения потоков).</summary>
public sealed record OsCommandRun(
    int? ExitCode,
    string Stdout,
    string Stderr,
    long DurationMs,
    bool TimedOut,
    bool Cancelled,
    bool StdoutTruncated,
    bool StderrTruncated,
    string? Error)
{
    /// <summary>Хотя бы один поток усечён.</summary>
    public bool Truncated => StdoutTruncated || StderrTruncated;
}

/// <summary>
/// Нативный запуск процесса для os_command (BB-083/BB-2.59): UTF-8 stdout+stderr
/// каждый до maxStreamChars (int.MaxValue = без лимита), duration_ms,
/// Kill(entireProcessTree) при таймауте/отмене — дочерние процессы не тикают.
/// PYTHONIOENCODING=utf-8 проставляется, если не задан — на русской консоли
/// Windows Python без этого печатает в cp1251.
/// </summary>
public static class OsCommandRunner
{
    /// <summary>Легаси-сигнатура: лимит потоков = настроенный дефолт.</summary>
    public static Task<OsCommandRun> RunAsync(
        string fileName, string? args, string? workingDir,
        TimeSpan timeout, CancellationToken ct)
        => RunAsync(fileName, args, workingDir, timeout,
            OsCommandTool.FallbackStreamCaptureLimitBytes, ct);

    public static async Task<OsCommandRun> RunAsync(
        string fileName, string? args, string? workingDir,
        TimeSpan timeout, int maxStreamChars, CancellationToken ct)
    {
        var limit = maxStreamChars <= 0 ? int.MaxValue : maxStreamChars;
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = fileName,
            Arguments = args ?? "",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        if (!string.IsNullOrWhiteSpace(workingDir))
            psi.WorkingDirectory = workingDir;
        if (!psi.Environment.ContainsKey("PYTHONIOENCODING"))
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

        var sw = System.Diagnostics.Stopwatch.StartNew();
        System.Diagnostics.Process? proc;
        try
        {
            proc = System.Diagnostics.Process.Start(psi);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            sw.Stop();
            return new OsCommandRun(null, "", "", sw.ElapsedMilliseconds,
                TimedOut: false, Cancelled: false,
                StdoutTruncated: false, StderrTruncated: false, Error: ex.Message);
        }
        if (proc == null)
        {
            sw.Stop();
            return new OsCommandRun(null, "", "", sw.ElapsedMilliseconds,
                TimedOut: false, Cancelled: false,
                StdoutTruncated: false, StderrTruncated: false,
                Error: "process failed to start");
        }

        var outTrunc = false;
        var errTrunc = false;
        var outTask = DrainAsync(proc.StandardOutput, limit, () => outTrunc = true, ct);
        var errTask = DrainAsync(proc.StandardError, limit, () => errTrunc = true, ct);

        var timedOut = false;
        var cancelled = false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // CancelAfter принимает только <= int.MaxValue-1 мс; Infinite — «без таймаута».
        if (timeout == Timeout.InfiniteTimeSpan || timeout.TotalMilliseconds >= int.MaxValue - 1)
            linked.CancelAfter(Timeout.InfiniteTimeSpan);
        else
            linked.CancelAfter(timeout);
        try
        {
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            cancelled = ct.IsCancellationRequested;
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        }

        var grace = Task.Delay(TimeSpan.FromSeconds(2));
        await Task.WhenAny(Task.WhenAll(outTask, errTask), grace).ConfigureAwait(false);
        var stdout = outTask.IsCompleted ? outTask.GetAwaiter().GetResult() : "";
        var stderr = errTask.IsCompleted ? await errTask.ConfigureAwait(false) : "";
        int? exitCode;
        try { exitCode = proc.HasExited ? proc.ExitCode : null; }
        catch (InvalidOperationException) { exitCode = null; }
        sw.Stop();
        proc.Dispose();
        return new OsCommandRun(exitCode, stdout, stderr,
            sw.ElapsedMilliseconds, timedOut, cancelled, outTrunc, errTrunc,
            timedOut ? $"timeout {timeout.TotalSeconds:0}s exceeded"
                : cancelled ? "cancelled" : null);
    }

    /// <summary>Чтение потока с посимвольным лимитом; хвост читается и отбрасывается.
    /// maxChars == int.MaxValue — без лимита.</summary>
    private static async Task<string> DrainAsync(
        System.IO.StreamReader reader, int maxChars, Action markTruncated, CancellationToken ct)
    {
        var sb = new System.Text.StringBuilder();
        var buf = new char[4096];
        try
        {
            while (true)
            {
                var room = maxChars - sb.Length;
                var n = await reader.ReadAsync(
                    buf.AsMemory(0, room > 0 ? Math.Min(buf.Length, room) : buf.Length), ct)
                    .ConfigureAwait(false);
                if (n == 0) break;
                if (sb.Length + n > maxChars)
                {
                    sb.Append(buf, 0, maxChars - sb.Length);
                    markTruncated();
                }
                else
                {
                    sb.Append(buf, 0, n);
                }
            }
        }
        catch (OperationCanceledException) { /* возвращаем уже прочитанное */ }
        catch (IOException) { /* поток закрыт при Kill */ }
        return sb.ToString();
    }
}
