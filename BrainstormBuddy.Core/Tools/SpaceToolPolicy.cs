using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Tools.Impl;

namespace BrainstormBuddy.Tools;

/// <summary>Пресеты политики инструментов уровня Пространства (BB-083).</summary>
public enum SpaceToolPreset
{
    /// <summary>Глобальные дефолты политики, без пространственных ограничений.</summary>
    Inherit,
    /// <summary>Строгий read-only: без shell/записи/patch/telegram/browser/desktop-контроля.</summary>
    InterviewSafe,
    /// <summary>Чтение + память + web; запись/shell/контроль — только с подтверждением.</summary>
    WorkMeeting,
    /// <summary>Полный workspace-агент: чтение/запись/patch + allowlist команд + web/telegram.</summary>
    PersonalCopilot,
}

/// <summary>Результат оценки пространственной политики для вызова.</summary>
public enum SpaceToolDecision
{
    /// <summary>Пространство не вмешивается — решает глобальная политика.</summary>
    None,
    /// <summary>Пространство явно разрешает вызов (понижает глобальный Ask → Allow; Deny не отменяет).</summary>
    Allow,
    /// <summary>Пространство требует подтверждения (global Allow/Ask → карточка).</summary>
    Confirm,
    /// <summary>Маршрут (выбор инструментов рутины/планировщика) разрешает
    /// обычный вызов: глобальный Ask уже авторизован сохранённым выбором —
    /// карточки нет. В отличие от Allow НЕ снимает щит недоверенного ввода
    /// (capability-bound, не taint-exception) и не отменяет Deny/Confirm/preset.</summary>
    Scoped,
    /// <summary>Пространство запрещает вызов.</summary>
    Deny,
}

/// <summary>Распарсенный снимок MemoryProject.ToolAllowlistJson.</summary>
public sealed class SpaceToolPolicySpec
{
    public SpaceToolPreset Preset { get; set; } = SpaceToolPreset.Inherit;
    /// <summary>Явно разрешённые инструменты/группы (Name, StableId или имя BuddyToolGroup).</summary>
    public List<string> AllowedTools { get; set; } = new();
    /// <summary>Явно запрещённые инструменты/группы.</summary>
    public List<string> DeniedTools { get; set; } = new();
    /// <summary>Инструменты, для которых пространство требует подтверждения.</summary>
    public List<string> ConfirmTools { get; set; } = new();
    /// <summary>Allowlist команд для os_command: «python», «pytest», «git status» (префикс «команда + аргументы»).</summary>
    public List<string> AllowedCommands { get; set; } = new();
    /// <summary>Capability-bound маршрута (выбор инструментов рутины): при
    /// непустом списке инструменты вне его — Deny, перечисленные получают
    /// решение <see cref="SpaceToolDecision.Scoped"/> (Ask удовлетворён выбором,
    /// но Deny/Confirm/preset и недоверенный ввод продолжают действовать).</summary>
    public List<string> ScopedTools { get; set; } = new();
    /// <summary>Диагностика: текст ошибки разбора JSON (сам парсинг не падает — Inherit).</summary>
    public string? ParseError { get; set; }
    /// <summary>Преобразование обратно в ToolAllowlistJson (всегда с «preset»).</summary>
    public string ToJson()
    {
        var obj = new JsonObject
        {
            ["preset"] = SpaceToolPolicy.PresetName(Preset),
        };
        if (AllowedTools.Count > 0) obj["allowed_tools"] = new JsonArray(AllowedTools.Select(t => JsonValue.Create(t)).ToArray());
        if (DeniedTools.Count > 0) obj["denied_tools"] = new JsonArray(DeniedTools.Select(t => JsonValue.Create(t)).ToArray());
        if (AllowedCommands.Count > 0) obj["allowed_commands"] = new JsonArray(AllowedCommands.Select(t => JsonValue.Create(t)).ToArray());
        if (ConfirmTools.Count > 0) obj["confirm_tools"] = new JsonArray(ConfirmTools.Select(t => JsonValue.Create(t)).ToArray());
        if (ScopedTools.Count > 0) obj["scoped_tools"] = new JsonArray(ScopedTools.Select(t => JsonValue.Create(t)).ToArray());
        return obj.ToJsonString();
    }
}

/// <summary>
/// BB-083: пространственные пресеты инструментов + анти-prompt-injection щит.
/// Парсинг ToolAllowlistJson, решение Deny/Confirm/Allow поверх глобальной
/// политики, allowlist команд os_command, пометка недоверенного вывода
/// (&lt;untrusted_data&gt;) и щит высокорисковых вызовов после недоверенного ввода.
/// </summary>
public static class SpaceToolPolicy
{
    /// <summary>Лимит вывода на поток у os_command (BB-083 §2.4/§3.2).</summary>
    public const int OsCommandStreamLimitBytes = 32 * 1024;

    // ---- пресеты ----

    public static string PresetName(SpaceToolPreset preset) => preset switch
    {
        SpaceToolPreset.InterviewSafe => "interview_safe",
        SpaceToolPreset.WorkMeeting => "work_meeting",
        SpaceToolPreset.PersonalCopilot => "personal_copilot",
        _ => "inherit",
    };

    /// <summary>Разбор ToolAllowlistJson. Пусто/битый JSON → Inherit (без исключений).</summary>
    public static SpaceToolPolicySpec Parse(string? allowlistJson)
    {
        var spec = new SpaceToolPolicySpec();
        if (string.IsNullOrWhiteSpace(allowlistJson))
            return spec;
        try
        {
            var node = JsonNode.Parse(allowlistJson) as JsonObject;
            if (node == null)
            {
                spec.ParseError = "tool_allowlist_json is not a JSON object";
                return spec;
            }
            spec.Preset = ParsePreset(node["preset"]?.GetValue<string>());
            ReadStringList(node, "allowed_tools", spec.AllowedTools);
            ReadStringList(node, "denied_tools", spec.DeniedTools);
            ReadStringList(node, "confirm_tools", spec.ConfirmTools);
            ReadStringList(node, "allowed_commands", spec.AllowedCommands);
            ReadStringList(node, "scoped_tools", spec.ScopedTools);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            spec.ParseError = ex.Message;
        }
        return spec;
    }

    private static SpaceToolPreset ParsePreset(string? value) => value?.Trim() switch
    {
        "interview_safe" => SpaceToolPreset.InterviewSafe,
        "work_meeting" => SpaceToolPreset.WorkMeeting,
        "personal_copilot" => SpaceToolPreset.PersonalCopilot,
        "inherit" or null or "" => SpaceToolPreset.Inherit,
        _ => SpaceToolPreset.Inherit,
    };

    private static void ReadStringList(JsonObject node, string key, List<string> target)
    {
        if (node[key] is not JsonArray arr) return;
        foreach (var item in arr)
        {
            var s = item?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(s)) target.Add(s.Trim());
        }
    }

    /// <summary>Явные списки перекрывают пресет: denied → scoped-bound → confirm →
    /// allow → preset → scoped (маршрутный выбор рутины — capability bound:
    /// не снимает Deny/Confirm/preset и щит недоверенного ввода).</summary>
    public static SpaceToolDecision Evaluate(
        SpaceToolPolicySpec? spec, BuddyToolDescriptor tool,
        string? command = null, string? commandArgs = null)
    {
        if (spec == null) return SpaceToolDecision.None;

        if (MatchesAny(spec.DeniedTools, tool))
            return SpaceToolDecision.Deny;

        var scoped = MatchesAny(spec.ScopedTools, tool);
        // Capability-bound маршрута: выбор инструментов — граница, не исключение.
        if (!scoped && spec.ScopedTools.Count > 0)
            return SpaceToolDecision.Deny;

        if (MatchesAny(spec.ConfirmTools, tool))
            return SpaceToolDecision.Confirm;

        if (MatchesAny(spec.AllowedTools, tool))
        {
            // os_command: грубое разрешение инструмента не обходит per-command allowlist.
            if (IsOsCommand(tool) && spec.AllowedCommands.Count > 0 &&
                !CommandAllowed(spec, command, commandArgs))
                return SpaceToolDecision.Confirm;
            return SpaceToolDecision.Allow;
        }

        var preset = spec.Preset switch
        {
            SpaceToolPreset.InterviewSafe => EvaluateInterviewSafe(tool),
            SpaceToolPreset.WorkMeeting => EvaluateWorkMeeting(tool),
            SpaceToolPreset.PersonalCopilot => EvaluatePersonalCopilot(tool, spec, command, commandArgs),
            _ => SpaceToolDecision.None,
        };
        if (preset != SpaceToolDecision.None) return preset;

        if (scoped)
        {
            // scoped os_command: сохранённый выбор рутины авторизует вызов,
            // но per-command allowlist пространства в силе → Confirm.
            if (IsOsCommand(tool) && spec.AllowedCommands.Count > 0 &&
                !CommandAllowed(spec, command, commandArgs))
                return SpaceToolDecision.Confirm;
            return SpaceToolDecision.Scoped;
        }

        return SpaceToolDecision.None;
    }

    /// <summary>Строгий read-only: без shell/записи/patch/telegram/browser/desktop-контроля.</summary>
    private static SpaceToolDecision EvaluateInterviewSafe(BuddyToolDescriptor tool)
        => tool.Group is BuddyToolGroup.OsCommands or BuddyToolGroup.Browser or BuddyToolGroup.DesktopControl
            || IsWritePathTool(tool) || IsTelegramSendTool(tool)
            ? SpaceToolDecision.Deny
            : SpaceToolDecision.None;

    /// <summary>Чтение + память + web свободно; запись/shell/контроль — подтверждение.</summary>
    private static SpaceToolDecision EvaluateWorkMeeting(BuddyToolDescriptor tool)
        => tool.Group is BuddyToolGroup.OsCommands or BuddyToolGroup.DesktopControl
            || IsWritePathTool(tool) || IsTelegramSendTool(tool) || IsBrowserActionTool(tool)
            ? SpaceToolDecision.Confirm
            : SpaceToolDecision.None;

    /// <summary>Workspace-агент: чтение/запись/patch/telegram/web свободно; os_command —
    /// по allowlist команд (список есть и команда вне его → Confirm; пустой список → Confirm
    /// для произвольных команд), desktop-контроль — Confirm.</summary>
    private static SpaceToolDecision EvaluatePersonalCopilot(
        BuddyToolDescriptor tool, SpaceToolPolicySpec spec, string? command, string? commandArgs)
    {
        if (IsOsCommand(tool))
            return spec.AllowedCommands.Count > 0 && CommandAllowed(spec, command, commandArgs)
                ? SpaceToolDecision.Allow
                : SpaceToolDecision.Confirm;
        if (tool.Group == BuddyToolGroup.DesktopControl)
            return SpaceToolDecision.Confirm;
        if (tool.Group is BuddyToolGroup.OsCommands or BuddyToolGroup.LocalFiles
            || tool.Group is BuddyToolGroup.Web or BuddyToolGroup.Browser or BuddyToolGroup.MemoryMeetings)
            return SpaceToolDecision.None;
        return SpaceToolDecision.None;
    }

    private static bool IsOsCommand(BuddyToolDescriptor tool)
        => NameIs(tool, "os.command", "os_command");

    /// <summary>Пишущие пути file.* (patch/write/rename/delete). find/read/view_image — read-only.</summary>
    private static bool IsWritePathTool(BuddyToolDescriptor tool)
        => NameIs(tool, "file.write", "file_write", "file.rename", "file_rename",
            "file.delete", "file_delete", "file.patch", "file_patch", "meeting.export_minutes", "meeting.export_transcript",
            "meeting.clear_history", "meeting.new_thread");

    private static bool IsTelegramSendTool(BuddyToolDescriptor tool)
        => tool.Name.StartsWith("telegram_send", StringComparison.OrdinalIgnoreCase)
            || tool.StableId.StartsWith("telegram.send", StringComparison.OrdinalIgnoreCase);

    private static bool IsBrowserActionTool(BuddyToolDescriptor tool)
        => NameIs(tool, "browser.act", "browser_act", "browser.open", "browser_open");

    private static bool NameIs(BuddyToolDescriptor tool, params string[] ids)
    {
        foreach (var id in ids)
        {
            if (string.Equals(tool.Name, id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tool.StableId, id, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>Попадание инструмента в список: по Name, StableId или имени группы.</summary>
    public static bool MatchesAny(IReadOnlyList<string> list, BuddyToolDescriptor tool)
    {
        foreach (var entry in list)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            var e = entry.Trim();
            if (string.Equals(e, tool.Name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e, tool.StableId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e, tool.Group.ToString(), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // ---- allowlist команд os_command ----

    /// <summary>
    /// Команда покрыта allowed_commands: полное совпадение либо префикс по границе слова
    /// («git status» разрешает «git status -s»; «python» разрешает «python script.py»).
    /// </summary>
    public static bool CommandAllowed(SpaceToolPolicySpec spec, string? command, string? args)
        => CommandAllowed(spec.AllowedCommands, command, args);

    /// <summary>Тот же матчинг по произвольному списку (глобальный OsCommandAllowlist).</summary>
    public static bool CommandAllowed(IReadOnlyList<string> allowed, string? command, string? args)
    {
        var full = NormalizeCommand(command, args);
        if (full.Length == 0) return false;
        foreach (var raw in allowed)
        {
            var entry = (raw ?? "").Trim();
            if (entry.Length == 0) continue;
            var norm = entry.Replace('/', '\\');
            if (string.Equals(full, norm, StringComparison.OrdinalIgnoreCase))
                return true;
            if (full.StartsWith(norm, StringComparison.OrdinalIgnoreCase) &&
                full.Length > norm.Length && char.IsWhiteSpace(full[norm.Length]))
                return true;
        }
        return false;
    }

    /// <summary>Нормализованная строка «command args» для сопоставления с allowlist.</summary>
    public static string NormalizeCommand(string? command, string? args)
    {
        var c = (command ?? "").Trim().Replace('/', '\\');
        var a = (args ?? "").Trim();
        return a.Length == 0 ? c : c + " " + a;
    }

    // ---- анти-prompt-injection ----

    /// <summary>Инструменты-источники недоверенного внешнего контента (экран/OCR/web/browser).</summary>
    public static bool IsUntrustedSource(BuddyToolDescriptor tool)
        => NameIs(tool,
               "screen.vision", "screen_vision", "screen.ocr", "screen_ocr",
               "web.fetch", "web_fetch", "web.search", "web_search",
               "desktop.observe", "desktop_observe", "desktop.inspect", "desktop_inspect")
           || tool.Name.StartsWith("browser_", StringComparison.OrdinalIgnoreCase)
           || tool.StableId.StartsWith("browser.", StringComparison.OrdinalIgnoreCase);

    /// <summary>Высокорисковые вызовы, которым после недоверенного ввода нужна
    /// карточка подтверждения (без явного space-Allow).</summary>
    public static bool IsHighRiskTool(BuddyToolDescriptor tool)
        => NameIs(tool,
               "os.command", "os_command", "app.launch", "app_launch",
               "file.write", "file_write", "file.patch", "file_patch",
               "file.rename", "file_rename", "file.delete", "file_delete",
               "browser.act", "browser_act")
           || IsWritePathTool(tool)
           || tool.Group == BuddyToolGroup.DesktopControl
           || IsTelegramSendTool(tool);

    /// <summary>
    /// Обёртка недоверенного контента перед отдачей модели: закрывающий тег
    /// внутри payload нейтрализуется пробелом, чтобы внешний текст не «вырвался»
    /// из маркера и не был принят за инструкцию.
    /// </summary>
    public static string WrapUntrustedOutput(string source, string? content)
    {
        if (string.IsNullOrEmpty(content)) return "";
        if (content.Contains("<untrusted_data", StringComparison.Ordinal))
            return content; // уже обёрнуто — не двоим
        var safe = content.Replace("</untrusted_data", "< /untrusted_data", StringComparison.Ordinal);
        return $"<untrusted_data source=\"{source}\">\n{safe}\n</untrusted_data>";
    }

    /// <summary>
    /// Оборачивает строковые листья JsonObject недоверенного результата.
    /// Структурные поля (path/url/backup_path/source_ref/source/… — сформированы
    /// кодом/хостом, не внешним контентом) и уже обёрнутые значения пропускаются.
    /// </summary>
    public static void WrapUntrustedOutputFields(JsonObject? output, string source)
    {
        if (output == null) return;
        foreach (var key in output.ToArray().Select(p => p.Key))
        {
            if (StructuralFieldKeys.Contains(key) || IsWebResultMetadata(source, key)) continue;
            var cur = output[key];
            var wrapped = WrapNode(cur, source);
            if (!ReferenceEquals(wrapped, cur)) output[key] = wrapped;
        }
    }

    private static JsonNode? WrapNode(JsonNode? node, string source) => node switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s)
            => JsonValue.Create(WrapUntrustedOutput(source, s)),
        JsonObject obj => WrapObject(obj, source),
        JsonArray arr => WrapArray(arr, source),
        _ => node,
    };

    private static JsonObject WrapObject(JsonObject obj, string source)
    {
        foreach (var key in obj.ToArray().Select(p => p.Key))
        {
            if (StructuralFieldKeys.Contains(key)) continue;
            if (source == "browser_screenshot" && key == "capture_id" && obj[key] is JsonValue id && id.TryGetValue<string>(out var token) && Guid.TryParseExact(token, "N", out _)) continue;
            if (source == "browser_snapshot" && key == "href" && obj[key] is JsonValue link && link.TryGetValue<string>(out var href) &&
                Uri.TryCreate(href, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0) continue;
            var cur = obj[key];
            var wrapped = WrapNode(cur, source);
            if (!ReferenceEquals(wrapped, cur)) obj[key] = wrapped;
        }
        return obj;
    }

    private static JsonArray WrapArray(JsonArray arr, string source)
    {
        for (var i = 0; i < arr.Count; i++)
        {
            var cur = arr[i];
            var wrapped = WrapNode(cur, source);
            if (!ReferenceEquals(wrapped, cur)) arr[i] = wrapped;
        }
        return arr;
    }

    private static readonly HashSet<string> StructuralFieldKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "path", "backup_path", "url", "source", "source_ref", "command", "working_dir",
        "destination", "tainted", "tool", "server",
    };

    // Only these top-level fields are assigned by the web executors. Nested results,
    // statistics and overview text remain untrusted.
    private static bool IsWebResultMetadata(string source, string key) =>
        source is ("web_search" or "keyword_stats") && key is ("provider" or "engine" or "status" or "kind" or "as_of");

    /// <summary>External data is untrusted; a host-only refusal does not read an external source.</summary>
    public static bool ResultIsUntrusted(BuddyToolDescriptor tool, BuddyToolResult result)
    {
        if (result.Output?["tainted"] is JsonValue v && v.TryGetValue<bool>(out var b) && b) return true;
        return !result.IsHostDiagnostic && IsUntrustedSource(tool);
    }

    // ---- workspace-резолв путей и защита системных/секретных файлов ----

    /// <summary>
    /// Резолв пути сначала по FileRootsGuard, затем — по WorkspacePath активного
    /// пространства (корень добавляется, путь проверяется IsInside — «..» вне
    /// workspace отсекается). Результат всегда проходит IsProtectedPath.
    /// </summary>
    public static bool TryResolveWithWorkspace(
        FileRootsGuard roots, string? raw, string? workspacePath,
        out string fullPath, out string denyReason)
    {
        fullPath = "";

        var ws = NormalizeWorkspacePath(workspacePath);
        if (ws == null || string.IsNullOrWhiteSpace(raw)) return roots.TryResolve(raw, out fullPath, out denyReason);
        var expanded = Environment.ExpandEnvironmentVariables(raw);
        var full = FileRootsGuard.AbsolutePath(expanded, ws);
        if (full == null || !FileRootsGuard.IsInside(full, ws) || FileRootsGuard.HasParentSegment(expanded))
        {
            if (Path.IsPathFullyQualified(expanded) && !FileRootsGuard.HasParentSegment(expanded))
                return roots.TryResolve(raw, out fullPath, out denyReason);
            denyReason = "path is outside the active workspace";
            return false;
        }
        if (IsUnavailableOrProtected(full, out denyReason, ws)) return false;
        fullPath = full;
        return true;
    }

    /// <summary>Абсолютный WorkspacePath без перенаправлений и защищённых компонентов.</summary>
    public static string? NormalizeWorkspacePath(string? workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath)) return null;
        var raw = Environment.ExpandEnvironmentVariables(workspacePath);
        if (FileRootsGuard.HasParentSegment(raw)) return null;
        var full = FileRootsGuard.AbsolutePath(raw);
        return !IsUnavailableOrProtected(full, out _, full) && !File.Exists(full) ? full : null;
    }

    private static readonly string[] ProtectedDirMarkers =
    {
        ".ssh", ".gnupg", ".aws", ".azure", ".kube", ".docker",
    };

    /// <summary>
    /// Блок точечных инструментов для системных каталогов и секретных файлов —
    /// действует ПОВЕРХ file roots/WorkspacePath (корень = C:\ не открывает Windows).
    /// Служебная запись file_patch в file-backups не даёт инструментам доступ к профилю.
    /// </summary>
    public static bool IsProtectedPath(string fullPath, out string reason)
        => IsUnavailableOrProtected(FileRootsGuard.AbsolutePath(fullPath), out reason);

    internal static bool IsUnavailableOrProtected(string? p, out string reason, string? workspace = null)
    {
        reason = "";
        if (p == null)
        {
            reason = "path is not an ordinary absolute path";
            return true;
        }

        foreach (var systemRoot in SystemRoots())
        {
            if (InsideProtectedDirectory(p, systemRoot))
            {
                reason = "path is inside a protected system directory";
                return true;
            }
        }

        var activeProfile = BuddyDataRoot();
        // Only the bound space's own directory tree is a workspace grant. FileRoots,
        // consent cards and arbitrary paths never get this profile exception. The
        // workspace must live strictly below <profile>\spaces — spaces\<slug> or
        // spaces\<slug>\threads\<id>; the spaces root itself is never managed, so
        // sibling spaces and other threads' folders stay protected.
        var managed = activeProfile != null && workspace != null &&
            IsStrictlyInside(workspace, Path.Combine(activeProfile, "spaces")) &&
            FileRootsGuard.IsInside(p, workspace);
        if (!managed && (activeProfile == null || InsideProtectedDirectory(p, activeProfile) ||
            InsideProtectedDirectory(p, ProfileDirectory(Environment.SpecialFolder.ApplicationData)) ||
            InsideProtectedDirectory(p, ProfileDirectory(Environment.SpecialFolder.LocalApplicationData))))
        {
            reason = "path is inside Buddy profile data (contains secrets)";
            return true;
        }

        foreach (var name in p.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (ProtectedDirMarkers.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                SecretFileNames.Contains(name) || SecretExtensions.Contains(Path.GetExtension(name)) ||
                name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) ||
                (name.StartsWith("id_", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".pub", StringComparison.OrdinalIgnoreCase)) ||
                name.Contains("credential", StringComparison.OrdinalIgnoreCase) || name.Contains("secret", StringComparison.OrdinalIgnoreCase))
            {
                reason = "path contains a protected or secret name";
                return true;
            }
        }
        if (FileRootsGuard.ResolvePhysical(p) == null)
        {
            reason = "path is redirected, aliased or inaccessible";
            return true;
        }
        return false;
    }

    private static bool InsideProtectedDirectory(string path, string? directory)
    {
        if (string.IsNullOrEmpty(directory)) return false;
        if (FileRootsGuard.IsInside(path, directory, StringComparison.OrdinalIgnoreCase)) return true;
        // A redirected profile/system folder is also protected under its real name.
        var physical = OperatingSystem.IsWindows() ? WindowsFileIdentity.FinalDirectory(directory) : null;
        return physical != null && FileRootsGuard.IsInside(path, physical, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>path строго НИЖЕ root (равенство не считается): проверка,
    /// что workspace — подкаталог, а не сам корень spaces.</summary>
    private static bool IsStrictlyInside(string path, string root)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var p = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return p.Length > r.Length && p.StartsWith(r, cmp)
            && (p[r.Length] == Path.DirectorySeparatorChar || p[r.Length] == Path.AltDirectorySeparatorChar);
    }

    private static readonly HashSet<string> SecretFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".env", ".netrc", ".npmrc", ".pypirc", ".git-credentials",
        "web.config", "appsettings.secrets.json", "credentials.json",
    };

    private static readonly HashSet<string> SecretExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pem", ".key", ".pfx", ".p12", ".kdbx", ".keystore", ".jks",
    };

    private static IEnumerable<string> SystemRoots()
    {
        foreach (var raw in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            })
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string full;
            try { full = Path.GetFullPath(raw).TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch { continue; }
            yield return full;
        }
    }

    private static string? ProfileDirectory(Environment.SpecialFolder folder)
    {
        var parent = Environment.GetFolderPath(folder);
        return string.IsNullOrEmpty(parent) ? null : Path.Combine(parent, "BrainstormBuddy");
    }

    /// <summary>Тот же путь, что AppDataDir хоста: BUDDY_DATA_DIR или %APPDATA%\BrainstormBuddy.</summary>
    public static string? BuddyDataRoot()
    {
        var raw = Environment.GetEnvironmentVariable("BUDDY_DATA_DIR");
        if (string.IsNullOrWhiteSpace(raw))
            return ProfileDirectory(Environment.SpecialFolder.ApplicationData);
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
        }
        catch { return null; }
    }

    /// <summary>%BUDDY_DATA_DIR%/file-backups — дефолт BackupRootDir для file_patch.</summary>
    public static string? DefaultBackupRoot()
    {
        var data = BuddyDataRoot();
        return data == null ? null : Path.Combine(data, "file-backups");
    }
}
