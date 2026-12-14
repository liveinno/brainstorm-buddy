using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>Общая база file.* — владеет FileRootsGuard и проверкой путей.</summary>
public abstract class FileToolBase : BuddyToolBase
{
    protected const int ReadLimitBytes = 512 * 1024;

    protected readonly FileRootsGuard Roots;
    protected readonly IBuddyFileShell Shell;

    protected FileToolBase(
        FileRootsGuard roots, IBuddyFileShell shell,
        string stableId, string name, string description, BuddyToolRisk risk,
        JsonObject schema, bool requiresConfirmation = false, bool supportsAsyncFollowUp = false,
        string? limitations = null)
        : base(stableId, name, description, BuddyToolGroup.LocalFiles, risk, schema,
            requiresConfirmation: requiresConfirmation,
            supportsAsyncFollowUp: supportsAsyncFollowUp,
            limitations: limitations)
    {
        Roots = roots;
        Shell = shell;
    }

    public override Task<BuddyToolAvailability> CheckAvailabilityAsync(
        BuddyToolContext context, CancellationToken ct)
        => Task.FromResult(Roots.HasRoots || HasWorkspace(context)
            || context?.FileConsentHandler != null
                ? BuddyToolAvailability.Ok
                : BuddyToolAvailability.Unavailable("file roots are not configured"));

    /// <summary>WorkspacePath активного пространства доступен как дополнительный корень (BB-083).</summary>
    protected static bool HasWorkspace(BuddyToolContext context)
        => SpaceToolPolicy.NormalizeWorkspacePath(context?.SpaceWorkspacePath) != null;

    /// <summary>BB-2.62: то же + ленивая карточка согласия владельца для путей
    /// вне корней (через context.FileConsentHandler; без него — отказ).</summary>
    protected Task<FileAccessResolution> ResolveForContextAsync(
        BuddyToolContext context, string? raw,
        BuddyFileConsentOperation operation, CancellationToken ct, bool directoryOperand = false)
        => FileAccessConsent.TryResolveAsync(Roots, context, raw, operation, Descriptor.StableId, ct, directoryOperand);

    // Имена, полученные от файловой системы, — литералы, не шаблоны с %переменными%.
    // Только явное разовое согласие разрешает обход вне текущих корней.
    protected bool CanUseEntry(BuddyToolContext context, string entry, string? onceScope)
        => onceScope != null
            ? FileRootsGuard.IsInside(entry, onceScope) && FileRootsGuard.NormalizeOperand(entry) == entry
            : SpaceToolPolicy.TryResolveWithWorkspace(Roots, entry, context.SpaceWorkspacePath,
                out var resolved, out _) && resolved == entry;

    /// <summary>Чтение файла с лимитом: контент до 512КБ + флаг усечения.</summary>
    protected static async Task<(string Text, long Bytes, bool Truncated)> ReadFileBoundedAsync(
        string path, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, useAsync: true);
        var length = stream.Length;
        var buf = new byte[64 * 1024];
        var sb = new StringBuilder();
        var decoder = Encoding.UTF8.GetDecoder();
        var chars = new char[buf.Length * 2];
        var total = 0L;
        while (total < ReadLimitBytes)
        {
            var want = (int)Math.Min(buf.Length, ReadLimitBytes - total);
            var read = await stream.ReadAsync(buf.AsMemory(0, want), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            var produced = decoder.GetChars(buf, 0, read, chars, 0);
            sb.Append(chars, 0, produced);
        }
        return (sb.ToString(), length, length > ReadLimitBytes);
    }
}

public sealed class FileReadTool : FileToolBase
{
    /// <summary>Дефолт строк на чтение (BB-2.59: страницы по 50 строк вместо целого файла).</summary>
    public const int DefaultReadLines = 50;
    /// <summary>Кеп аргумента lines, когда настройка не подключена (0 в настройке = без лимита).</summary>
    public const int FallbackMaxLines = 200;

    private readonly IFileTextReader? _fileReader;
    private readonly Func<int>? _getMaxLines;

    /// <param name="getMaxLines">Живой кеп lines из настроек (0 → без лимита); null → FallbackMaxLines.</param>
    public FileReadTool(FileRootsGuard roots, IBuddyFileShell shell,
        IFileTextReader? fileReader = null, Func<int>? getMaxLines = null) : base(
        roots, shell, "file.read", "file_read",
        "Read a file inside configured file roots. Plain text is returned as a page of " +
        "lines (default 50 — never the whole file): page through with start_line/lines. " +
        "Char offset/limit stays for byte-paging tool-overflow dumps. Documents " +
        "PDF/DOCX/XLSX/PPTX are extracted (PDF pages without a text layer go through OCR); " +
        "images PNG/JPG/WEBP are recognized via OCR — to let the model see the image " +
        "itself use file_view_image instead.",
        BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["path"] = Prop("string", "File path inside allowed roots."),
            ["start_line"] = Prop("integer",
                "1-based first line to return (default 1) — use with 'lines' to page through the file."),
            ["lines"] = Prop("integer",
                "How many lines to return (default 50, capped by the file-read limit setting)."),
            ["offset"] = Prop("integer",
                "Optional char offset (0-based) into the extracted text — byte paging for tool-overflow dumps."),
            ["limit"] = Prop("integer",
                "Optional max chars to return from offset — use for large reads/tool-overflow files."),
        }, "path"),
        limitations: "Plain-text output is paged by lines (50 by default) so a single read never floods context; page with start_line/lines. Extracted documents may also be paged by char offset/limit.")
    {
        _fileReader = fileReader;
        _getMaxLines = getMaxLines;
    }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var res = await ResolveForContextAsync(context, GetString(arguments, "path"),
            BuddyFileConsentOperation.Read, ct).ConfigureAwait(false);
        if (!res.Ok)
            return SafetyDenied("path-outside-roots", res.DenyReason, FileRootsSettingsTarget);
        var path = res.Path;
        if (!File.Exists(path))
            return Fail("file-not-found", "File does not exist: " + path);

        // Режимы: line-mode по умолчанию (страницы по 50 строк, BB-2.59),
        // char-mode только когда модель явно просит offset/limit (дочитка
        // overflow-файлов крупных tool-results, блок 1.6).
        var startLineArg = GetInt(arguments, "start_line");
        var linesArg = GetInt(arguments, "lines");
        var offsetArg = GetInt(arguments, "offset");
        var limitArg = GetInt(arguments, "limit");
        var lineMode = startLineArg != null || linesArg != null
            || (offsetArg == null && limitArg == null);
        var configuredMax = _getMaxLines?.Invoke() ?? FallbackMaxLines;
        var maxLines = configuredMax <= 0 ? int.MaxValue : configuredMax;
        var first = Math.Max(1, startLineArg ?? 1);
        var count = Math.Clamp(linesArg ?? DefaultReadLines, 1, maxLines);
        var offset = Math.Max(0, offsetArg ?? 0);

        static string SliceRange(string text, int offset, int? limit)
        {
            if (offset <= 0 && (limit == null || limit >= text.Length)) return text;
            if (offset >= text.Length) return "";
            var take = Math.Min(limit ?? int.MaxValue, text.Length - offset);
            return text.Substring(offset, take);
        }

        // Документы/изображения — через документный пайплайн (текстовый слой + OCR),
        // не сырым чтением: PDF/DOCX читаются как бинарный мусор без него.
        if (!FileDocumentTextReader.IsPlainTextPath(path) &&
            (FileDocumentTextReader.IsDocumentPath(path) ||
             FileDocumentTextReader.IsImagePath(path)))
        {
            if (_fileReader == null)
                return Fail("file-rejected",
                    "Чтение документов/изображений недоступно в этой среде");
            var docRes = await _fileReader.ReadAsync(path, ct).ConfigureAwait(false);
            if (docRes.Content == null)
                return Fail(docRes.Error ?? "file-read-failed",
                    docRes.UserMessage ?? "Не удалось прочитать файл");
            var full = docRes.Content.Text;
            JsonObject output;
            if (lineMode)
            {
                var sliced = SliceLines(full, first, count, out var totalLines, out var lastLine);
                output = new JsonObject
                {
                    ["path"] = path,
                    ["text"] = sliced,
                    ["bytes"] = full.Length,
                    ["start_line"] = first,
                    ["end_line"] = lastLine,
                    ["returned_lines"] = lastLine - first + 1,
                    ["total_lines"] = totalLines,
                    ["has_more"] = totalLines > lastLine,
                    ["truncated"] = docRes.Content.Truncated,
                    ["source"] = docRes.Content.SourceRef,
                };
            }
            else
            {
                var sliced = SliceRange(full, offset, limitArg);
                output = new JsonObject
                {
                    ["path"] = path,
                    ["text"] = sliced,
                    ["bytes"] = full.Length,
                    ["offset"] = offset,
                    ["returned"] = sliced.Length,
                    ["truncated"] = docRes.Content.Truncated || sliced.Length < full.Length,
                    ["source"] = docRes.Content.SourceRef,
                };
            }
            if (docRes.Content.Warnings != null) output["warnings"] = docRes.Content.Warnings;
            return BuddyToolResult.Success(output);
        }
        try
        {
            if (lineMode)
            {
                var page = await ReadLineRangeAsync(path, first, count, ct).ConfigureAwait(false);
                var last = first - 1 + page.ReturnedLines;
                return BuddyToolResult.Success(new JsonObject
                {
                    ["path"] = path,
                    ["text"] = page.Text,
                    ["bytes"] = page.Bytes,
                    ["start_line"] = first,
                    ["end_line"] = last,
                    ["returned_lines"] = page.ReturnedLines,
                    ["total_lines"] = page.TotalLines,
                    ["has_more"] = page.TotalLines > last,
                    ["truncated"] = page.Truncated,
                });
            }

            var (text, bytes, truncated) = await ReadFileBoundedAsync(path, ct).ConfigureAwait(false);
            var sliced = SliceRange(text, offset, limitArg);
            return BuddyToolResult.Success(new JsonObject
            {
                ["path"] = path,
                ["text"] = sliced,
                ["bytes"] = bytes,
                ["offset"] = offset,
                ["returned"] = sliced.Length,
                ["truncated"] = truncated || sliced.Length < text.Length,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("file-read-failed", ex.Message);
        }
    }

    /// <summary>Постраничное чтение: собирает строки startLine..startLine+maxLines-1,
    /// одновременно считая total_lines до конца файла. Накопленный текст ограничен
    /// ReadLimitBytes — переполнение помечается truncated.</summary>
    private static async Task<(string Text, long Bytes, int TotalLines, int ReturnedLines, bool Truncated)>
        ReadLineRangeAsync(string path, int startLine, int maxLines, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, useAsync: true);
        var length = stream.Length;
        using var reader = new StreamReader(stream, Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);
        var sb = new StringBuilder();
        var total = 0;
        var returned = 0;
        var truncated = false;
        string? line;
        while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) != null)
        {
            total++;
            if (total < startLine || returned >= maxLines || truncated) continue;
            var room = ReadLimitBytes - sb.Length - (returned > 0 ? 1 : 0);
            if (room <= 0)
            {
                truncated = true;
                continue;
            }
            if (returned > 0) sb.Append('\n');
            sb.Append(line, 0, Math.Min(line.Length, room));
            returned++;
            truncated = line.Length > room;
        }
        return (sb.ToString(), length, total, returned, truncated);
    }

    /// <summary>Срез строк из уже извлечённого текста (документный пайплайн).</summary>
    private static string SliceLines(string text, int first, int count,
        out int totalLines, out int lastLine)
    {
        var lines = text.Split('\n');
        totalLines = lines.Length;
        if (first > lines.Length)
        {
            lastLine = first - 1;
            return "";
        }
        lastLine = (int)Math.Min(first + (long)count - 1, lines.Length);
        return string.Join('\n', lines, first - 1, lastLine - first + 1);
    }
}

public sealed class FileWriteTool : FileToolBase
{
    public FileWriteTool(FileRootsGuard roots, IBuddyFileShell shell) : base(
        roots, shell, "file.write", "file_write",
        "Write text to a file. Use a relative path in the current space workspace for your own files. Use another allowed folder only when requested. Parent directories are created.",
        BuddyToolRisk.Medium,
        Schema(new JsonObject
        {
            ["path"] = Prop("string", "Destination file path inside allowed roots."),
            ["content"] = Prop("string", "Text content to write (UTF-8)."),
            ["append"] = Prop("boolean", "Append instead of overwrite (default false)."),
        }, "path", "content"),
        requiresConfirmation: true)
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var res = await ResolveForContextAsync(context, GetString(arguments, "path"),
            BuddyFileConsentOperation.Write, ct).ConfigureAwait(false);
        if (!res.Ok)
            return SafetyDenied("path-outside-roots", res.DenyReason, FileRootsSettingsTarget);
        var path = res.Path;
        var content = GetString(arguments, "content") ?? "";
        var append = GetBool(arguments, "append");

        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            if (append)
                await File.AppendAllTextAsync(path, content, Encoding.UTF8, ct).ConfigureAwait(false);
            else
                await File.WriteAllTextAsync(path, content, Encoding.UTF8, ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["path"] = path,
                ["bytes_written"] = new FileInfo(path).Length,
                ["appended"] = append,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("file-write-failed", ex.Message);
        }
    }
}

public sealed class FileRenameTool : FileToolBase
{
    public FileRenameTool(FileRootsGuard roots, IBuddyFileShell shell) : base(
        roots, shell, "file.rename", "file_rename",
        "Rename/move a file or directory. Both paths must stay inside configured file roots.",
        BuddyToolRisk.Medium,
        Schema(new JsonObject
        {
            ["source"] = Prop("string", "Current path inside allowed roots."),
            ["destination"] = Prop("string", "New path inside allowed roots."),
        }, "source", "destination"),
        requiresConfirmation: true)
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        // BB-2.62: source и destination резолвятся через единый гард с
        // карточкой согласия (Write); workspace+protected применяются к обоим.
        var srcRes = await ResolveForContextAsync(context,
            GetString(arguments, "source"), BuddyFileConsentOperation.Write, ct).ConfigureAwait(false);
        if (!srcRes.Ok)
            return SafetyDenied("path-outside-roots", srcRes.DenyReason, FileRootsSettingsTarget);
        var src = srcRes.Path;
        var isDirectory = Directory.Exists(src);
        if (!isDirectory && !File.Exists(src))
            return Fail("file-not-found", "Source does not exist: " + src);
        var dstRes = await ResolveForContextAsync(context,
            GetString(arguments, "destination"), BuddyFileConsentOperation.Write, ct, directoryOperand: isDirectory).ConfigureAwait(false);
        if (!dstRes.Ok)
            return SafetyDenied("path-outside-roots", dstRes.DenyReason, FileRootsSettingsTarget);
        var dst = dstRes.Path;
        if (!srcRes.StillAllowed(Roots, context) || !dstRes.StillAllowed(Roots, context) ||
            Directory.Exists(src) != isDirectory)
            return SafetyDenied("path-outside-roots", "Source or destination changed during authorization.", FileRootsSettingsTarget);
        if (File.Exists(dst) || Directory.Exists(dst))
            return Fail("destination-exists", "Destination already exists: " + dst);

        try
        {
            var dstDir = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(dstDir))
                Directory.CreateDirectory(dstDir);
            if (isDirectory) Directory.Move(src, dst);
            else File.Move(src, dst);
            return BuddyToolResult.Success(new JsonObject
            {
                ["source"] = src,
                ["destination"] = dst,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("file-rename-failed", ex.Message);
        }
    }
}

/// <summary>Удаление ТОЛЬКО через корзину; RequiresConfirmation — карточка при AskEach (AllowAll без UI).</summary>
public sealed class FileDeleteTool : FileToolBase
{
    public FileDeleteTool(FileRootsGuard roots, IBuddyFileShell shell) : base(
        roots, shell, "file.delete", "file_delete",
        "Move a file or directory to the Recycle Bin. Path must be inside configured file roots. Irreversible-looking action — requires confirmation.",
        BuddyToolRisk.High,
        Schema(new JsonObject { ["path"] = Prop("string", "Path inside allowed roots to recycle.") }, "path"),
        requiresConfirmation: true)
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var res = await ResolveForContextAsync(context, GetString(arguments, "path"),
            BuddyFileConsentOperation.Delete, ct).ConfigureAwait(false);
        if (!res.Ok)
            return SafetyDenied("path-outside-roots", res.DenyReason, FileRootsSettingsTarget);
        var path = res.Path;
        if (!File.Exists(path) && !Directory.Exists(path))
            return Fail("file-not-found", "Path does not exist: " + path);

        try
        {
            await Shell.RecycleAsync(path, ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["path"] = path,
                ["recycled"] = true,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Fail("file-delete-failed", ex.Message);
        }
    }
}

/// <summary>
/// Поиск файлов/папок по wildcard-маске внутри корней (или подкаталога корня).
/// Обход пропускает reparse points — symlink/junction не выводит за корень;
/// каждый результат дополнительно проверяется TryResolve (root-safe outcome).
/// </summary>
public sealed class FileFindTool : FileToolBase
{
    private const int MaxResultsCap = 200;
    private const int MaxScanEntries = 20000;

    public FileFindTool(FileRootsGuard roots, IBuddyFileShell shell) : base(
        roots, shell, "file.find", "file_find",
        "Find files or directories by wildcard mask inside configured file roots (or a subdirectory within them). Returns up to 200 matches.",
        BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["mask"] = Prop("string", "Wildcard mask like '*.txt' or 'report*'; matches the name, or the path relative to the root if it contains a separator."),
            ["path"] = Prop("string", "Directory to search. Relative paths start in the current workspace. Without a path, search the active workspace and configured roots."),
            ["include_dirs"] = Prop("boolean", "Include directories in results (default false — files only)."),
            ["max_results"] = Prop("integer", "Maximum matches to return (default 100, hard cap 200)."),
        }, "mask"),
        limitations: "Search space is limited to configured file roots; reparse points are skipped; results are capped (200) — narrow the mask or path when truncated. Missing/inaccessible roots surface as roots-unavailable or skipped_roots, never as silent empty success.")
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var mask = GetString(arguments, "mask")?.Trim();
        if (string.IsNullOrEmpty(mask))
            return InvalidArgs("argument 'mask' is required");
        var includeDirs = GetBool(arguments, "include_dirs");
        var maxResults = Math.Clamp(GetInt(arguments, "max_results") ?? 100, 1, MaxResultsCap);

        // Отсутствие path означает все настроенные корни; пустой или неверный path — отказ.
        var searchRoots = new List<string>();
        string? consentedScope = null;
        var pathArg = GetString(arguments, "path");
        if (arguments.TryGetProperty("path", out _))
        {
            var res = await ResolveForContextAsync(context, pathArg,
                BuddyFileConsentOperation.Read, ct, directoryOperand: true).ConfigureAwait(false);
            if (!res.Ok)
                return SafetyDenied("path-outside-roots", res.DenyReason, FileRootsSettingsTarget);
            var start = res.Path;
            if (!Directory.Exists(start))
                return Fail("directory-not-found", "Directory does not exist: " + start);
            searchRoots.Add(start);
            if (res.Once) consentedScope = start;
        }
        else
        {
            var roots = Roots.CurrentRoots;
            var ws = SpaceToolPolicy.NormalizeWorkspacePath(context.SpaceWorkspacePath);
            if (ws != null && Directory.Exists(ws)) searchRoots.Add(ws);
            searchRoots.AddRange(roots.Where(r => !string.Equals(r, ws, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)));
            if (searchRoots.Count == 0) return UnavailableResult("no accessible workspace or file roots", FileRootsSettingsTarget);
        }

        var maskHasSep = mask.Contains('/') || mask.Contains('\\');
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matches = new List<JsonObject>();
        // capReached: max_results набран, но обход продолжается (в бюджете
        // MaxScanEntries) до доказательства — truncated ставится только когда
        // реально есть отброшенное уникальное совпадение или недообход.
        var capReached = false;
        var truncated = false;
        var scanned = 0;
        var skippedRoots = 0;

        foreach (var root in searchRoots)
        {
            if (truncated) break;
            // Отсутствующий/битый корень — не «пустой успех»: считаем и
            // отчитываемся (все пропущены → roots-unavailable, часть → skipped_roots).
            if (!Directory.Exists(root))
            {
                skippedRoots++;
                continue;
            }
            // ReparsePoint в AttributesToSkip: junction/symlink и его содержимое
            // не попадают в обход вообще — утечки за корень нет по построению.
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            IEnumerator<string> en;
            try
            {
                en = Directory.EnumerateFileSystemEntries(root, "*", options).GetEnumerator();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skippedRoots++; // корень недоступен — пропускаем, корни не раскрываем
                continue;
            }
            using (en)
            {
                var rootScanned = 0;
                while (!truncated)
                {
                    string entry;
                    try
                    {
                        if (!en.MoveNext()) break;
                        entry = en.Current;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Корень умер до первой записи — недоступен как целое;
                        // посреди обхода — покрытие заведомо неполное.
                        if (rootScanned == 0) skippedRoots++;
                        else truncated = true;
                        break;
                    }
                    rootScanned++;
                    if (ct.IsCancellationRequested)
                        return new BuddyToolResult(
                            BuddyToolResultKind.Cancelled, ErrorCode: "cancelled",
                            UserMessage: "file.find cancelled");
                    if (++scanned > MaxScanEntries)
                    {
                        truncated = true;
                        break;
                    }

                    var name = Path.GetFileName(entry);
                    var isDir = Directory.Exists(entry);
                    if (isDir && !includeDirs) continue;
                    var rel = Path.GetRelativePath(root, entry);
                    var hit = maskHasSep ? MaskMatches(rel.Replace('\\', '/'), mask.Replace('\\', '/'))
                                         : MaskMatches(name, mask);
                    if (!hit) continue;

                    // Второй контур безопасности: запись обязана пройти guard или
                    // лежать в папке, разрешённой карточкой согласия (защита и от
                    // гонок переименования, и от выхода за пределы согласия).
                    if (!CanUseEntry(context, entry, consentedScope))
                        continue;
                    if (!seen.Add(entry)) continue;
                    if (capReached)
                    {
                        // Есть уникальное совпадение сверх max_results — честное truncated.
                        truncated = true;
                        break;
                    }

                    matches.Add(new JsonObject
                    {
                        ["path"] = entry,
                        ["relative"] = rel,
                        ["kind"] = isDir ? "dir" : "file",
                    });
                    if (matches.Count >= maxResults) capReached = true;
                }
            }
        }

        // Все корни недоступны — структурная ошибка, а не «совпадений нет».
        if (skippedRoots == searchRoots.Count)
            return Fail("roots-unavailable",
                searchRoots.Count == 1
                    ? "Configured file root is missing or inaccessible."
                    : "All configured file roots are missing or inaccessible.");
        // Часть корней пропущена — выдача заведомо неполная, честно помечаем.
        if (skippedRoots > 0) truncated = true;

        var result = new JsonObject
        {
            ["count"] = matches.Count,
            ["truncated"] = truncated,
            ["skipped_roots"] = skippedRoots,
            ["searched"] = searchRoots.Count == 1 ? searchRoots[0] : "all-roots",
            ["matches"] = new JsonArray(matches.ToArray()),
        };
        return BuddyToolResult.Success(result);
    }

    /// <summary>Простой wildcard '*'/'?', регистронезависимо. Не regex.</summary>
    internal static bool MaskMatches(string text, string mask)
    {
        int t = 0, m = 0, starM = -1, starT = -1;
        while (t < text.Length)
        {
            if (m < mask.Length && (mask[m] == '?' ||
                char.ToUpperInvariant(mask[m]) == char.ToUpperInvariant(text[t])))
            {
                t++; m++;
            }
            else if (m < mask.Length && mask[m] == '*')
            {
                starM = m++; starT = t;
            }
            else if (starM >= 0)
            {
                m = starM + 1; t = ++starT;
            }
            else return false;
        }
        while (m < mask.Length && mask[m] == '*') m++;
        return m == mask.Length;
    }
}

/// <summary>
/// BB-2.59: встроенный grep по содержимому файлов — без внешней утилиты.
/// Скоуп: один файл, каталог (рекурсивно) внутри корней/workspace, либо все
/// FileRoots + WorkspacePath активного пространства. Literal по умолчанию,
/// regex=true включает .NET-регулярки (таймаут матча против ReDoS).
/// include — wildcard-маски имён файлов через ';' (без маски сканируются все
/// текстовые файлы; бинарные распознаются по NUL в первых 8KB и пропускаются).
/// Пагинация — offset/limit по совпадениям (кепы — из настроек, 0 = без лимита);
/// has_more=true означает «есть что дочитывать через offset» или «сканирование
/// оборвано бюджетом/лимитом файлов» (покрытие фиксируется в
/// scanned_files/scan_complete).
/// </summary>
public sealed class FileGrepTool : FileToolBase
{
    /// <summary>Кеп limit, когда настройка не подключена (0 в настройке = без лимита).</summary>
    public const int FallbackMaxMatches = 200;
    /// <summary>Кеп числа сканируемых файлов, когда настройка не подключена.</summary>
    public const int FallbackMaxFiles = 500;
    /// <summary>Потолок символов на строку в выдаче (защита от мегастрок минифицированных файлов).</summary>
    private const int MaxLineChars = 400;
    /// <summary>Потолок байт сканируемого файла — дальше хвост файла пропускается (честный флаг).</summary>
    private const long MaxFileBytes = 32L * 1024 * 1024;
    /// <summary>Бюджет проверки NUL для бинарности.</summary>
    private const int BinarySniffBytes = 8 * 1024;
    /// <summary>Таймаут одного regex-матча — модельный паттерн не должен повесить поток.</summary>
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    private readonly Func<int>? _getMaxMatches;
    private readonly Func<int>? _getMaxFiles;

    private sealed record CtxLine(int Line, string Text);

    public FileGrepTool(FileRootsGuard roots, IBuddyFileShell shell,
        Func<int>? getMaxMatches = null, Func<int>? getMaxFiles = null) : base(
        roots, shell, "file.grep", "file_grep",
        "Search text inside files (built-in C# implementation — no external grep). " +
        "Scope: a file, a directory (recursive) inside the roots/workspace, or all " +
        "configured file roots plus the active space workspace. Literal match by " +
        "default; regex=true enables .NET regular expressions. 'include' restricts " +
        "file names by wildcard masks separated by ';'. Results are 1-based " +
        "file/line/text records; page long output with offset/limit and read more " +
        "while has_more is true.",
        BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["pattern"] = Prop("string", "Text or regex to search for."),
            ["path"] = Prop("string",
                "File or directory inside the roots/workspace (directories are scanned " +
                "recursively). Omit to search all configured file roots and the active " +
                "space workspace."),
            ["include"] = Prop("string",
                "Wildcard file-name masks separated by ';' (e.g. '*.cs;*.md'); " +
                "absent — every text file is scanned (binaries are skipped)."),
            ["regex"] = Prop("boolean", "Treat pattern as a .NET regular expression (default false — literal)."),
            ["case_sensitive"] = Prop("boolean", "Case-sensitive match (default false)."),
            ["context"] = Prop("integer",
                "Context lines around each match, like grep -C (0-10, default 0)."),
            ["offset"] = Prop("integer", "Skip this many matches for pagination (default 0)."),
            ["limit"] = Prop("integer",
                "Max matches to return (capped by the file_grep limit setting)."),
        }, "pattern"),
        limitations: "Scopes are confined to file roots and the space workspace; binaries and oversized files are skipped; long outputs are paged (offset/limit) and lines are capped at 400 chars — narrow with include/path or a more specific pattern when has_more is true.")
    {
        _getMaxMatches = getMaxMatches;
        _getMaxFiles = getMaxFiles;
    }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var pattern = GetString(arguments, "pattern");
        if (string.IsNullOrEmpty(pattern))
            return InvalidArgs("argument 'pattern' is required");
        var useRegex = GetBool(arguments, "regex");
        var caseSensitive = GetBool(arguments, "case_sensitive");
        var contextLines = Math.Clamp(GetInt(arguments, "context") ?? 0, 0, 10);

        var cfgMatches = _getMaxMatches?.Invoke() ?? FallbackMaxMatches;
        var capMatches = cfgMatches <= 0 ? int.MaxValue : Math.Max(1, cfgMatches);
        var cfgFiles = _getMaxFiles?.Invoke() ?? FallbackMaxFiles;
        var capFiles = cfgFiles <= 0 ? int.MaxValue : Math.Max(1, cfgFiles);
        var offset = Math.Max(0, GetInt(arguments, "offset") ?? 0);
        var limit = Math.Clamp(GetInt(arguments, "limit") ?? capMatches, 1, capMatches);
        // offset+limit+1 — разведка «есть ещё совпадение» за окном для честного has_more.
        var collectCap = limit == int.MaxValue || offset + (long)limit >= int.MaxValue
            ? int.MaxValue : offset + limit + 1;

        System.Text.RegularExpressions.Regex? rx = null;
        if (useRegex)
        {
            try
            {
                rx = new System.Text.RegularExpressions.Regex(pattern,
                    (caseSensitive
                        ? System.Text.RegularExpressions.RegexOptions.None
                        : System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                    RegexTimeout);
            }
            catch (ArgumentException ex)
            {
                return InvalidArgs("invalid regex pattern: " + ex.Message);
            }
        }

        var includeMasks = (GetString(arguments, "include") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // Скоуп: файл/каталог внутри корней+workspace (или разрешённый карточкой
        // согласия, BB-2.62), либо все корни + workspace. consentedScope — папка
        // вне корней, пропущенная только согласием: её содержимое сканируем.
        var fileScope = new List<string>();
        var dirScope = new List<string>();
        string? consentedScope = null;
        var pathArg = GetString(arguments, "path");
        if (arguments.TryGetProperty("path", out _))
        {
            var res = await ResolveForContextAsync(context, pathArg,
                BuddyFileConsentOperation.Read, ct).ConfigureAwait(false);
            if (!res.Ok)
                return SafetyDenied("path-outside-roots", res.DenyReason, FileRootsSettingsTarget);
            var resolved = res.Path;
            if (File.Exists(resolved)) fileScope.Add(resolved);
            else if (Directory.Exists(resolved)) dirScope.Add(resolved);
            else return Fail("path-not-found", "Path does not exist: " + resolved);
            if (res.Once) consentedScope = resolved;
        }
        else
        {
            var roots = Roots.CurrentRoots;
            var ws = SpaceToolPolicy.NormalizeWorkspacePath(context.SpaceWorkspacePath);
            if (roots.Count == 0 && ws == null)
                return UnavailableResult("file roots are not configured", FileRootsSettingsTarget);
            dirScope.AddRange(roots);
            if (ws != null) dirScope.Add(ws);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skippedRoots = 0;
        var enumIncomplete = false;
        foreach (var dir in dirScope)
        {
            if (!Directory.Exists(dir)) { skippedRoots++; continue; }
            IEnumerator<string> en;
            try
            {
                // ReparsePoint: junction/symlink не выводит за скоуп и не зацикливает обход.
                en = Directory.EnumerateFiles(dir, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                }).GetEnumerator();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skippedRoots++;
                continue;
            }
            using (en)
            {
                while (true)
                {
                    string entry;
                    try
                    {
                        if (!en.MoveNext()) break;
                        entry = en.Current;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        enumIncomplete = true; // частичное покрытие каталога
                        break;
                    }
                    if (includeMasks.Length > 0)
                    {
                        var name = Path.GetFileName(entry);
                        var hit = false;
                        foreach (var mask in includeMasks)
                            if (FileFindTool.MaskMatches(name, mask)) { hit = true; break; }
                        if (!hit) continue;
                    }
                    // Второй контур: финальный путь обязан пройти roots/workspace-гард
                    // или лежать в папке, разрешённой карточкой согласия (гонки
                    // переименования, каталоги-ссылки внутри скоупа).
                    if (!CanUseEntry(context, entry, consentedScope))
                        continue;
                    if (seen.Add(entry)) fileScope.Add(entry);
                }
            }
        }
        if (dirScope.Count > 0 && skippedRoots == dirScope.Count && fileScope.Count == 0)
            return Fail("roots-unavailable",
                dirScope.Count == 1
                    ? "Configured file root is missing or inaccessible."
                    : "All configured file roots are missing or inaccessible.");

        var scanned = 0;
        var scannedBytes = 0L;
        var skippedBinary = 0;
        var skippedOversize = 0;
        var erroredFiles = 0;
        var collected = 0;
        var matches = new List<JsonObject>();
        var scanComplete = true;
        var hasMore = false;

        foreach (var file in fileScope)
        {
            if (ct.IsCancellationRequested)
                return new BuddyToolResult(BuddyToolResultKind.Cancelled,
                    ErrorCode: "cancelled", UserMessage: "file_grep cancelled");
            if (scanned >= capFiles)
            {
                scanComplete = false;
                hasMore = true; // непроверенные файлы могут содержать совпадения
                break;
            }
            // Обход уже завершён; повторно проверяем тот же файл перед чтением.
            if (!CanUseEntry(context, file, consentedScope)) { enumIncomplete = true; continue; }
            long size;
            try { size = new FileInfo(file).Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                erroredFiles++;
                continue;
            }
            if (size > MaxFileBytes) { skippedOversize++; continue; }

            int added;
            try
            {
                added = await ScanFileAsync(
                    file, pattern, rx, caseSensitive, contextLines,
                    collectCap - collected, matches, ct).ConfigureAwait(false);
            }
            catch (BinaryFileException)
            {
                skippedBinary++;
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                erroredFiles++;
                continue;
            }
            scanned++;
            scannedBytes += size;
            collected += added;
            if (collected >= collectCap)
            {
                hasMore = true; // есть неотданные совпадения (или непроверенный хвост)
                break;
            }
        }

        // Окно offset..offset+limit по собранным совпадениям.
        var window = new List<JsonObject>();
        for (var i = offset; i < Math.Min((long)offset + limit, matches.Count); i++)
            window.Add(matches[i]);
        if (matches.Count > offset + (long)limit) hasMore = true;
        if (enumIncomplete) scanComplete = false;

        return BuddyToolResult.Success(new JsonObject
        {
            ["pattern"] = pattern,
            ["path"] = pathArg ?? "all-roots",
            ["regex"] = useRegex,
            ["case_sensitive"] = caseSensitive,
            ["offset"] = offset,
            ["limit"] = limit,
            ["count"] = window.Count,
            ["has_more"] = hasMore,
            ["matched_in_scanned"] = collected,
            ["scanned_files"] = scanned,
            ["scanned_bytes"] = scannedBytes,
            ["scan_complete"] = scanComplete,
            ["truncated"] = hasMore || skippedRoots > 0 || enumIncomplete,
            ["skipped_roots"] = skippedRoots,
            ["skipped_binary"] = skippedBinary,
            ["skipped_oversize"] = skippedOversize,
            ["errored_files"] = erroredFiles,
            ["matches"] = new JsonArray(window.ToArray()),
        });
    }

    /// <summary>Сканирует файл построчно; возвращает число добавленных совпадений.
    /// Контекст: кольцевой буфер последних строк + after-окно следующих строк,
    /// как в grep -C. Бинарность — NUL в первых 8KB сырых байт.</summary>
    private static async Task<int> ScanFileAsync(
        string file, string pattern, System.Text.RegularExpressions.Regex? rx,
        bool caseSensitive, int contextLines, int budget,
        List<JsonObject> matches, CancellationToken ct)
    {
        await using var stream = new FileStream(
            file, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            bufferSize: 64 * 1024, useAsync: true);

        // NUL-снифф по сырым байтам — бинарность не зависит от кодировки.
        var sniff = new byte[BinarySniffBytes];
        var sniffLen = await stream.ReadAsync(sniff.AsMemory(0, BinarySniffBytes), ct)
            .ConfigureAwait(false);
        for (var i = 0; i < sniffLen; i++)
            if (sniff[i] == 0) throw new BinaryFileException();
        stream.Position = 0;
        using var reader = new StreamReader(stream, Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);

        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var recent = new Queue<CtxLine>(contextLines);
        var lineNo = 0;
        var added = 0;
        JsonObject? lastMatch = null;
        var afterLeft = 0;

        string? line;
        while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) != null)
        {
            lineNo++;
            var isMatch = rx != null ? IsRegexMatch(rx, line) : line.Contains(pattern, comparison);
            if (isMatch)
            {
                if (added >= budget) break;
                var obj = new JsonObject
                {
                    ["file"] = file,
                    ["line"] = lineNo,
                    ["text"] = ClipLine(line),
                };
                if (contextLines > 0)
                {
                    var before = new JsonArray();
                    foreach (var c in recent)
                        before.Add(new JsonObject { ["line"] = c.Line, ["text"] = c.Text });
                    obj["context_before"] = before;
                }
                matches.Add(obj);
                lastMatch = obj;
                afterLeft = contextLines;
                added++;
            }
            else if (afterLeft > 0 && lastMatch != null)
            {
                (lastMatch["context_after"] ??= new JsonArray()).AsArray()
                    .Add(new JsonObject { ["line"] = lineNo, ["text"] = ClipLine(line) });
                afterLeft--;
            }

            if (contextLines > 0)
            {
                recent.Enqueue(new CtxLine(lineNo, ClipLine(line)));
                while (recent.Count > contextLines) recent.Dequeue();
            }

            if (added >= budget) break;
        }
        return added;
    }

    private static bool IsRegexMatch(System.Text.RegularExpressions.Regex rx, string line)
    {
        try { return rx.IsMatch(line); }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return false; }
    }

    private static string ClipLine(string line)
        => line.Length <= MaxLineChars ? line : line[..MaxLineChars];

    private sealed class BinaryFileException : Exception { }
}

/// <summary>
/// BB-083: точечная правка файла (file_patch) — два режима:
/// точная замена old_text→new_text (обязательно единственное совпадение;
/// при 0 или >1 совпадении — точная диагностика, файл не портится) и замена
/// диапазона строк start_line..end_line (1-based, включительно). Перед записью
/// — обязательная .bak-копия в %BUDDY_DATA_DIR%/file-backups с ротацией (50).
/// Пути: FileRootsGuard + WorkspacePath активного пространства; системные и
/// секретные пути заблокированы. Кодировка — UTF-8 (с BOM или без) / UTF-16 по BOM;
/// другие кодировки честно отклоняются (лучше ошибка, чем порча файла).
/// </summary>
public sealed class FilePatchTool : FileToolBase
{
    /// <summary>Держим в бэкап-каталоге последние N копий.</summary>
    private const int MaxBackups = 50;

    public FilePatchTool(FileRootsGuard roots, IBuddyFileShell shell) : base(
        roots, shell, "file.patch", "file_patch",
        "Patch a file in place inside file roots or the active space workspace. " +
        "Modes: (1) exact replacement — old_text + new_text; old_text must match " +
        "EXACTLY once (on 0 or multiple matches the file is left untouched and a " +
        "precise error is returned; supply more surrounding context or start_line/" +
        "end_line). (2) line-range replacement — start_line/end_line (1-based, " +
        "inclusive) + new_text (empty new_text deletes the range). " +
        "A timestamped .bak backup of the original is always created first.",
        BuddyToolRisk.Medium,
        Schema(new JsonObject
        {
            ["path"] = Prop("string", "File path inside allowed roots or the space workspace."),
            ["old_text"] = Prop("string", "Exact fragment to replace (must match exactly once)."),
            ["new_text"] = Prop("string", "Replacement text (required; empty deletes the matched range/lines)."),
            ["start_line"] = Prop("integer", "First line to replace, 1-based inclusive (line-range mode)."),
            ["end_line"] = Prop("integer", "Last line to replace, 1-based inclusive (line-range mode)."),
        }, "path", "new_text"),
        requiresConfirmation: true)
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var res = await ResolveForContextAsync(context, GetString(arguments, "path"),
            BuddyFileConsentOperation.Write, ct).ConfigureAwait(false);
        if (!res.Ok)
            return SafetyDenied("path-outside-roots", res.DenyReason, FileRootsSettingsTarget);
        var path = res.Path;
        if (!File.Exists(path))
            return Fail("file-not-found", "Файл не существует: " + path);

        var newText = GetString(arguments, "new_text");
        if (newText == null)
            return InvalidArgs("new_text is required (use \"\" to delete the matched fragment/lines)");
        var oldText = GetString(arguments, "old_text");
        var startLine = GetInt(arguments, "start_line");
        var endLine = GetInt(arguments, "end_line");
        if (oldText != null && (startLine != null || endLine != null))
            return InvalidArgs("choose one mode: either old_text OR start_line/end_line — not both");
        if ((startLine == null) != (endLine == null))
            return InvalidArgs("start_line and end_line must be provided together");
        if (oldText != null && oldText.Length == 0)
            return InvalidArgs("old_text is empty — nothing to locate; use start_line/end_line");
        if (oldText == null && startLine == null)
            return InvalidArgs("provide either old_text or start_line+end_line");

        // Чтение строго в обнаруженной кодировке: UTF-8 (BOM/без) / UTF-16 по BOM;
        // иное — отказ: перезапись «кракозябрами» хуже ошибки.
        string text;
        Encoding encoding;
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            encoding = DetectEncoding(bytes);
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            text = encoding.CodePage == 65001 && encoding.GetPreamble().Length == 0
                ? utf8NoBom.GetString(bytes)
                : encoding.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Fail("unsupported-encoding",
                "Файл не в UTF-8/UTF-16 (по BOM). file_patch поддерживает только UTF-8/UTF-16 — " +
                "перекодируйте файл или используйте file_write.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("file-read-failed", ex.Message);
        }

        var eol = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string patched;
        int linesReplaced, linesAdded;
        string mode;

        if (oldText != null)
        {
            // EOL-нормализация: модель присылает \n, файл может быть CRLF.
            var needle = oldText.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", eol);
            var count = CountOccurrences(text, needle);
            if (count == 0)
            {
                return Fail("patch-no-match",
                    "old_text не найден в файле. Проверьте точный текст (пробелы, переносы, регистр) " +
                    "— используйте file_read и скопируйте фрагмент дословно, либо задайте start_line/end_line.");
            }
            if (count > 1)
            {
                var lines = MatchLines(text, needle);
                return Fail("patch-ambiguous",
                    $"old_text найден {count} раз (строки {string.Join(", ", lines)}). " +
                    "Добавьте больше окружающего контекста в old_text для уникального совпадения " +
                    "или задайте start_line/end_line. Файл НЕ изменён.");
            }
            var replacement = newText.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", eol);
            var idx = text.IndexOf(needle, StringComparison.Ordinal);
            patched = string.Concat(text.AsSpan(0, idx), replacement, text.AsSpan(idx + needle.Length));
            mode = "exact";
            linesReplaced = CountLines(needle);
            linesAdded = CountLines(replacement);
        }
        else
        {
            var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            var endsWithNl = normalized.EndsWith('\n');
            var body = endsWithNl ? normalized[..^1] : normalized;
            var lines = body.Length == 0
                ? new List<string>()
                : new List<string>(body.Split('\n'));
            if (startLine!.Value < 1 || endLine!.Value < 1 || startLine > endLine)
                return InvalidArgs("invalid line range: require 1 <= start_line <= end_line");
            if (startLine > lines.Count || endLine > lines.Count)
            {
                return InvalidArgs(
                    $"line range {startLine}..{endLine} is outside the file (total lines: {lines.Count})");
            }
            var insert = newText.Length == 0
                ? new List<string>()
                : new List<string>(
                    newText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'));
            linesReplaced = endLine.Value - startLine.Value + 1;
            lines.RemoveRange(startLine.Value - 1, linesReplaced);
            lines.InsertRange(startLine.Value - 1, insert);
            linesAdded = insert.Count;
            patched = string.Join(eol, lines) + (endsWithNl && lines.Count > 0 ? eol : "");
            // Пустой файл (удалили все строки) — не дописываем висячий EOL.
            if (lines.Count == 0) patched = "";
            mode = "lines";
        }

        // Обязательная страховка: .bak ДО записи; ошибка бэкапа отменяет правку.
        string backupPath;
        try
        {
            backupPath = CreateBackup(path, context?.BackupRootDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("backup-failed", "Не удалось создать .bak-копию: " + ex.Message);
        }

        try
        {
            await File.WriteAllTextAsync(path, patched, encoding, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("file-write-failed", ex.Message);
        }

        return BuddyToolResult.Success(new JsonObject
        {
            ["path"] = path,
            ["mode"] = mode,
            ["backup_path"] = backupPath,
            ["lines_replaced"] = linesReplaced,
            ["lines_added"] = linesAdded,
            ["bytes_written"] = new FileInfo(path).Length,
        });
    }

    /// <summary>Копия оригинала в %BUDDY_DATA_DIR%/file-backups (или context.BackupRootDir)
    /// с именем yyyyMMdd_HHmmss_fff_&lt;имя&gt;.bak; ротация — последние 50.</summary>
    internal static string CreateBackup(string sourcePath, string? backupRootDir)
    {
        var root = backupRootDir;
        if (string.IsNullOrWhiteSpace(root))
            root = SpaceToolPolicy.DefaultBackupRoot()
                ?? Path.Combine(Path.GetTempPath(), "buddy-file-backups");
        Directory.CreateDirectory(root);

        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        var safeName = SanitizeFileName(Path.GetFileName(sourcePath));
        var backup = Path.Combine(root, $"{stamp}_{safeName}.bak");
        for (var i = 1; File.Exists(backup) && i < 100; i++)
            backup = Path.Combine(root, $"{stamp}_{i}_{safeName}.bak");
        File.Copy(sourcePath, backup, overwrite: false);

        // Ротация: имя начинается с метки времени → лексикографическая сортировка.
        var stale = Directory.EnumerateFiles(root, "*.bak")
            .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
            .Skip(MaxBackups)
            .ToList();
        foreach (var old in stale)
        {
            try { File.Delete(old); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return backup;
    }

    private static string SanitizeFileName(string name)
    {
        var chars = name.ToCharArray();
        var invalid = Path.GetInvalidFileNameChars();
        for (var i = 0; i < chars.Length; i++)
            if (invalid.Contains(chars[i])) chars[i] = '_';
        return new string(chars);
    }

    /// <summary>UTF-8/UTF-16 по BOM, иначе строгий UTF-8 без BOM (бросит на битом).</summary>
    private static Encoding DetectEncoding(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);
        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }

    /// <summary>1-based номера строк каждого совпадения (для диагностики неоднозначности).</summary>
    private static List<int> MatchLines(string text, string needle)
    {
        var lines = new List<int>();
        var idx = 0;
        while ((idx = text.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            lines.Add(1 + CountChar(text, '\n', 0, idx));
            idx += needle.Length;
        }
        return lines;
    }

    private static int CountChar(string s, char c, int start, int end)
    {
        var n = 0;
        for (var i = start; i < end; i++) if (s[i] == c) n++;
        return n;
    }

    private static int CountLines(string s)
        => s.Length == 0 ? 0 : 1 + CountChar(s, '\n', 0, s.Length);
}
