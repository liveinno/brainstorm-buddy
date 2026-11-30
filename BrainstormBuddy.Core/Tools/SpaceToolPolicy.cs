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

    /// <summary>Явные списки перекрывают пресет: denied → allow → confirm → preset.</summary>
    public static SpaceToolDecision Evaluate(
        SpaceToolPolicySpec? spec, BuddyToolDescriptor tool,
        string? command = null, string? commandArgs = null)
    {
        if (spec == null) return SpaceToolDecision.None;

        if (MatchesAny(spec.DeniedTools, tool))
            return SpaceToolDecision.Deny;

        if (MatchesAny(spec.AllowedTools, tool))
        {
            // os_command: грубое разрешение инструмента не обходит per-command allowlist.
            if (IsOsCommand(tool) && spec.AllowedCommands.Count > 0 &&
                !CommandAllowed(spec, command, commandArgs))
                return SpaceToolDecision.Confirm;
            return SpaceToolDecision.Allow;
        }

        if (MatchesAny(spec.ConfirmTools, tool))
            return SpaceToolDecision.Confirm;

        return spec.Preset switch
        {
            SpaceToolPreset.InterviewSafe => EvaluateInterviewSafe(tool),
            SpaceToolPreset.WorkMeeting => EvaluateWorkMeeting(tool),
            SpaceToolPreset.PersonalCopilot => EvaluatePersonalCopilot(tool, spec, command, commandArgs),
            _ => SpaceToolDecision.None,
        };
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
            "file.delete", "file_delete", "file.patch", "file_patch");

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
            if (StructuralFieldKeys.Contains(key)) continue;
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

    /// <summary>Вывод помечен недоверенным (tainted) либо источник — внешний контент.</summary>
    public static bool ResultIsUntrusted(BuddyToolDescriptor tool, BuddyToolResult result)
    {
        if (IsUntrustedSource(tool)) return true;
        var flag = result.Output?["tainted"];
        return flag is JsonValue v && v.TryGetValue<bool>(out var b) && b;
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
        if (roots.TryResolve(raw, out fullPath, out denyReason))
        {
            if (IsProtectedPath(fullPath, out var protectedReason))
            {
                denyReason = protectedReason;
                fullPath = "";
                return false;
            }
            return true;
        }
        denyReason = "";

        var ws = NormalizeWorkspacePath(workspacePath);
        if (ws == null || string.IsNullOrWhiteSpace(raw))
        {
            denyReason = ws == null ? "path is outside configured file roots" : "path is empty";
            return false;
        }
        string full;
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(raw.Trim());
            full = Path.IsPathRooted(expanded)
                ? Path.GetFullPath(expanded)
                : Path.GetFullPath(Path.Combine(ws, expanded));
            full = FileRootsGuard.ResolveExistingLinks(full);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            denyReason = "path is invalid";
            return false;
        }
        if (!FileRootsGuard.IsInside(full, ws))
        {
            denyReason = "path is outside configured file roots and space workspace";
            return false;
        }
        if (IsProtectedPath(full, out var reason))
        {
            denyReason = reason;
            return false;
        }
        fullPath = full;
        return true;
    }

    /// <summary>Нормализованный WorkspacePath (reparse-резолвнутый) или null.</summary>
    public static string? NormalizeWorkspacePath(string? workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath)) return null;
        try
        {
            var ws = Path.GetFullPath(Environment.ExpandEnvironmentVariables(workspacePath.Trim()));
            ws = FileRootsGuard.ResolveExistingLinks(ws);
            return ws.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static readonly string[] ProtectedDirMarkers =
    {
        ".ssh", ".gnupg", ".aws", ".azure", ".kube", ".docker",
    };

    /// <summary>
    /// Блок точечных инструментов для системных каталогов и секретных файлов —
    /// действует ПОВЕРХ file roots/WorkspacePath (корень = C:\ не открывает Windows).
    /// Каталог данных Buddy закрыт целиком, кроме служебной папки file-backups.
    /// </summary>
    public static bool IsProtectedPath(string fullPath, out string reason)
    {
        reason = "";
        var p = fullPath;

        foreach (var systemRoot in SystemRoots())
        {
            if (FileRootsGuard.IsInside(p, systemRoot))
            {
                reason = "path is inside a protected system directory";
                return true;
            }
        }

        var dataRoot = BuddyDataRoot();
        var backupRoot = DefaultBackupRoot();
        if (dataRoot != null && FileRootsGuard.IsInside(p, dataRoot) &&
            !(backupRoot != null && FileRootsGuard.IsInside(p, backupRoot)))
        {
            reason = "path is inside Buddy profile data (contains secrets)";
            return true;
        }

        var name = Path.GetFileName(p);
        var ext = Path.GetExtension(p);
        if (SecretFileNames.Contains(name) || SecretExtensions.Contains(ext) ||
            (name.StartsWith("id_", StringComparison.OrdinalIgnoreCase) &&
             !name.EndsWith(".pub", StringComparison.OrdinalIgnoreCase)) ||
            name.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("secret", StringComparison.OrdinalIgnoreCase))
        {
            reason = "path looks like a secret/credential file";
            return true;
        }

        var segments = p.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar,
            StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (ProtectedDirMarkers.Contains(seg, StringComparer.OrdinalIgnoreCase))
            {
                reason = $"path is inside protected directory '{seg}'";
                return true;
            }
        }
        return false;
    }

    private static readonly HashSet<string> SecretFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".env", ".env.local", ".env.production", ".env.development", ".netrc",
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

    /// <summary>Корень данных профиля Buddy: BUDDY_DATA_DIR или LocalApplicationData\BrainstormBuddy.</summary>
    public static string? BuddyDataRoot()
    {
        var raw = Environment.GetEnvironmentVariable("BUDDY_DATA_DIR");
        if (string.IsNullOrWhiteSpace(raw))
            raw = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BrainstormBuddy");
        try
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(raw.Trim()))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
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
