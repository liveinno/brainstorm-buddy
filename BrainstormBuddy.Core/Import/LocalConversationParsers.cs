using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace BrainstormBuddy.Core.Import;

/// <summary>
/// Парсеры локальных источников диалогов (BB-085): файлы экспорта ChatGPT/Claude
/// (conversations.json / zip) и JSONL-сессии агентов Codex (~/.codex/sessions),
/// Claude Code (~/.claude/projects), OMP (~/.omp/agent/sessions). Весь парсинг
/// офлайн, без вызовов LLM. Форматы выверены по реальным файлам 2026-11.
/// </summary>
public static class LocalConversationParsers
{
    /// <summary>Лимит чтения одного файла/архива (предохранитель от многогигабайтных дампов).</summary>
    public const long MaxFileBytes = 512L * 1024 * 1024;
    /// <summary>Лимит размера conversations.json внутри zip.</summary>
    public const long MaxEntryBytes = 256L * 1024 * 1024;
    /// <summary>Размер выборки первых строк для авто-определения формата JSONL.</summary>
    private const int SniffBytes = 64 * 1024;

    // ─────────────────────────── Автообнаружение ───────────────────────────

    /// <summary>Найти локальные каталоги сессий известных агентов
    /// (~/.codex/sessions, ~/.claude/projects, ~/.omp/agent/sessions). Возвращает
    /// только реально существующие папки с .jsonl-файлами.</summary>
    public static List<LocalSourceDescriptor> DetectLocalSources()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var list = new List<LocalSourceDescriptor>();
        Add(list, ImportSourceKind.Codex,
            Path.Combine(home, ".codex"), "Codex — ~/.codex");
        Add(list, ImportSourceKind.ClaudeCode,
            Path.Combine(home, ".claude"), "Claude Code — ~/.claude");
        Add(list, ImportSourceKind.Omp,
            Path.Combine(home, ".omp", "agent", "sessions"), "OMP — ~/.omp/agent/sessions");
        return list;

        static void Add(List<LocalSourceDescriptor> list, ImportSourceKind kind,
            string dir, string name)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                var count = Directory.EnumerateFiles(dir, "*.jsonl",
                    SearchOption.AllDirectories).Take(500).Count();
                if (count > 0)
                    list.Add(new LocalSourceDescriptor(kind, dir, name, count));
            }
            catch { /* недоступная папка — не источник */ }
        }
    }

    /// <summary>
    /// Определить источник по выбранному файлу/папке. Имя папки даёт подсказку
    /// (.codex/.claude/.omp), содержимое первых строк — решает. null — формат
    /// не распознан.
    /// </summary>
    public static ImportSourceKind? DetectSource(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (File.Exists(path)) return DetectFile(path);
            if (Directory.Exists(path)) return DetectDirectory(path);
        }
        catch { }
        return null;
    }

    private static ImportSourceKind? DetectDirectory(string dir)
    {
        var name = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar)) ?? "";
        // Определяем по содержимому первого .jsonl — надёжнее имени папки.
        try
        {
            var file = Directory.EnumerateFiles(dir, "*.jsonl", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if (file != null)
            {
                var kind = DetectJsonlKind(SniffFirstLines(file));
                if (kind != null) return kind;
            }
            // Пустая по jsonl папка — только по имени.
            if (name.Equals(".codex", StringComparison.OrdinalIgnoreCase)) return ImportSourceKind.Codex;
            if (name.Equals(".claude", StringComparison.OrdinalIgnoreCase)) return ImportSourceKind.ClaudeCode;
            if (name.Equals("sessions", StringComparison.OrdinalIgnoreCase)
                && dir.Replace('/', '\\').Contains(".omp", StringComparison.OrdinalIgnoreCase))
                return ImportSourceKind.Omp;
        }
        catch { }
        return null;
    }

    private static ImportSourceKind? DetectFile(string path)
    {
        var ext = Path.GetExtension(path);
        if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = FindConversationsEntry(zip);
            if (entry == null) return null;
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            var buf = new char[SniffBytes / 4];
            var head = new string(buf, 0, reader.Read(buf, 0, buf.Length));
            return DetectConversationsJson(head);
        }
        if (ext.Equals(".jsonl", StringComparison.OrdinalIgnoreCase))
            return DetectJsonlKind(SniffFirstLines(path));
        if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
            return DetectConversationsJson(ReadHead(path, SniffBytes));
        return null;
    }

    private static string ReadHead(string path, int bytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new StreamReader(fs, Encoding.UTF8);
        var buf = new char[bytes];
        return new string(buf, 0, r.Read(buf, 0, buf.Length));
    }

    private static string SniffFirstLines(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new StreamReader(fs, Encoding.UTF8);
        var sb = new StringBuilder();
        for (var i = 0; i < 5; i++)
        {
            var line = r.ReadLine();
            if (line == null) break;
            sb.AppendLine(line.Length > 8000 ? line[..8000] : line);
        }
        return sb.ToString();
    }

    /// <summary>Определить вид JSONL-сессии по первым строкам.</summary>
    private static ImportSourceKind? DetectJsonlKind(string head)
    {
        if (head.Contains("\"type\":\"session_meta\"", StringComparison.Ordinal)
            || head.Contains("\"type\": \"session_meta\"", StringComparison.Ordinal)
            || head.Contains("rollout-", StringComparison.Ordinal))
            return ImportSourceKind.Codex;
        if (head.Contains("\"sessionId\"", StringComparison.Ordinal)
            || head.Contains("\"parentUuid\"", StringComparison.Ordinal)
            || head.Contains("\"queue-operation\"", StringComparison.Ordinal))
            return ImportSourceKind.ClaudeCode;
        if (head.Contains("\"type\":\"session\"", StringComparison.Ordinal)
            || head.Contains("\"type\":\"title\"", StringComparison.Ordinal)
            || head.Contains("\"type\": \"session\"", StringComparison.Ordinal))
            return ImportSourceKind.Omp;
        return null;
    }

    /// <summary>ChatGPT vs Claude по началу conversations.json: у ChatGPT массив
    /// с "mapping", у Claude — с "chat_messages" (и "uuid").</summary>
    private static ImportSourceKind? DetectConversationsJson(string head)
    {
        if (head.Contains("\"chat_messages\"", StringComparison.Ordinal)) return ImportSourceKind.Claude;
        if (head.Contains("\"mapping\"", StringComparison.Ordinal)) return ImportSourceKind.ChatGpt;
        return null;
    }

    // ─────────────────────────── Точка входа ───────────────────────────

    /// <summary>
    /// Разобрать источник целиком → список диалогов. kind == null → авто-определение
    /// по содержимому. Ошибки файлов не валят весь импорт — пишутся в onWarning.
    /// </summary>
    public static Task<List<ImportedConversation>> ParseAsync(
        string path, ImportSourceKind? kind = null, int maxConversations = 0,
        Action<string>? onWarning = null, CancellationToken ct = default)
        => Task.Run(() => Parse(path, kind, maxConversations, onWarning, ct), ct);

    /// <summary>Синхронная версия ParseAsync (для тестов/CLI).</summary>
    public static List<ImportedConversation> Parse(
        string path, ImportSourceKind? kind = null, int maxConversations = 0,
        Action<string>? onWarning = null, CancellationToken ct = default)
    {
        kind ??= DetectSource(path);
        if (kind == null)
            throw new InvalidDataException(
                $"Не удалось определить формат источника: {path}");

        var result = new List<ImportedConversation>();
        switch (kind.Value)
        {
            case ImportSourceKind.ChatGpt:
            case ImportSourceKind.Claude:
                ParseExport(path, kind.Value, result, onWarning, ct);
                break;
            case ImportSourceKind.Codex:
            case ImportSourceKind.ClaudeCode:
            case ImportSourceKind.Omp:
                ParseJsonlSource(path, kind.Value, result, onWarning, ct);
                break;
            default:
                throw new InvalidDataException($"Локальный парсер не поддерживает {kind.Value}");
        }

        // Свежие диалоги первыми; лимит — по верху списка.
        result.Sort((a, b) => Nullable.Compare(b.StartedAtUtc, a.StartedAtUtc));
        if (maxConversations > 0 && result.Count > maxConversations)
            result.RemoveRange(maxConversations, result.Count - maxConversations);
        return result;
    }

    // ─────────────────────── JSONL-сессии (агенты) ───────────────────────

    private static void ParseJsonlSource(string path, ImportSourceKind kind,
        List<ImportedConversation> result, Action<string>? onWarning,
        CancellationToken ct)
    {
        IEnumerable<string> files;
        if (File.Exists(path)) files = new[] { path };
        else
            files = Directory.EnumerateFiles(path, "*.jsonl", SearchOption.AllDirectories)
                .OrderByDescending(f => File.GetLastWriteTimeUtc(f));

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var conv = kind switch
                {
                    ImportSourceKind.Codex => ParseCodexJsonl(file),
                    ImportSourceKind.ClaudeCode => ParseClaudeCodeJsonl(file),
                    ImportSourceKind.Omp => ParseOmpJsonl(file),
                    _ => null
                };
                if (conv != null && conv.Messages.Count > 0) result.Add(conv);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                onWarning?.Invoke($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }
    }

    /// <summary>Маркеры служебных «user»-сообщений Codex (контекст окружения,
    /// инструкции, плагины) — в диалог не включаем.</summary>
    private static bool IsCodexNoise(string text)
    {
        var t = text.TrimStart();
        return t.StartsWith("<environment_context", StringComparison.Ordinal)
            || t.StartsWith("<user_instructions", StringComparison.Ordinal)
            || t.StartsWith("<permissions", StringComparison.Ordinal)
            || t.StartsWith("<app-context", StringComparison.Ordinal)
            || t.StartsWith("<recommended_plugins", StringComparison.Ordinal)
            || t.StartsWith("<system", StringComparison.Ordinal);
    }

    /// <summary>Codex rollout-*.jsonl: записи {"type": "response_item",
    /// "payload": {"type":"message","role":…,"content":[{"type":"input_text"|
    /// "output_text"|"text","text":…}]}} + session_meta для id/времени.</summary>
    private static ImportedConversation? ParseCodexJsonl(string file)
    {
        var conv = new ImportedConversation
        {
            Source = ImportSourceKind.Codex,
            Provider = "codex",
            SourceFile = file,
        };
        conv.ExternalId = Path.GetFileNameWithoutExtension(file);

        var hasResponseItems = false;
        var legacy = new List<ImportedMessage>();
        foreach (var doc in ReadJsonLines(file))
        {
            if (!doc.RootElement.TryGetProperty("type", out var tEl)) continue;
            var type = tEl.GetString();
            var ts = TryTime(doc.RootElement);
            if (ts != null) Touch(conv, ts);

            if (type == "session_meta" && doc.RootElement.TryGetProperty("payload", out var meta))
            {
                conv.ExternalId =
                    GetStr(meta, "session_id") ?? GetStr(meta, "id") ?? conv.ExternalId;
                var cwd = GetStr(meta, "cwd");
                if (cwd != null && conv.Title.Length == 0)
                    conv.Title = Path.GetFileName(cwd) ?? cwd;
            }
            else if (type == "response_item" && doc.RootElement.TryGetProperty("payload", out var p))
            {
                if (GetStr(p, "type") is not "message") continue;
                hasResponseItems = true;
                var role = GetStr(p, "role") ?? "assistant";
                var text = ExtractContentText(p);
                if (text.Length == 0) continue;
                if (role is "developer" or "system") continue;
                if (role == "user" && IsCodexNoise(text)) continue;
                conv.Messages.Add(new ImportedMessage(role, text, ts));
            }
            else if (type == "event_msg" && doc.RootElement.TryGetProperty("payload", out var ev))
            {
                // Старый формат Codex CLI: user_message / agent_message в event_msg.
                var evType = GetStr(ev, "type");
                var text = GetStr(ev, "message") ?? "";
                if (evType == "user_message" && text.Length > 0 && !IsCodexNoise(text))
                    legacy.Add(new ImportedMessage("user", text, ts));
                else if (evType == "agent_message" && text.Length > 0)
                    legacy.Add(new ImportedMessage("assistant", text, ts));
            }
        }
        if (!hasResponseItems && legacy.Count > 0)
            conv.Messages.AddRange(legacy);
        else if (hasResponseItems && legacy.Count > 0)
            conv.Warnings.Add("event_msg дубликаты отброшены (есть response_item)");

        if (conv.Title.Length == 0) conv.Title = TitleFromFirstUser(conv);
        return conv;
    }

    /// <summary>Claude Code *.jsonl: {"type":"user|assistant","message":{"role",
    /// "content": строка | [{"type":"text","text":…}]}, "timestamp", "sessionId"}.
    /// sidechain-ветки субагентов пропускаем — это не основной диалог.</summary>
    private static ImportedConversation? ParseClaudeCodeJsonl(string file)
    {
        var conv = new ImportedConversation
        {
            Source = ImportSourceKind.ClaudeCode,
            Provider = "claudecode",
            SourceFile = file,
            ExternalId = Path.GetFileNameWithoutExtension(file),
        };
        foreach (var doc in ReadJsonLines(file))
        {
            var root = doc.RootElement;
            var type = GetStr(root, "type");
            if (type is not ("user" or "assistant")) continue;
            if (root.TryGetProperty("isSidechain", out var sc)
                && sc.ValueKind == JsonValueKind.True) continue;

            var ts = TryTime(root);
            if (ts != null) Touch(conv, ts);
            if (root.TryGetProperty("sessionId", out var sid)
                && sid.ValueKind == JsonValueKind.String)
                conv.ExternalId = sid.GetString() ?? conv.ExternalId;

            if (!root.TryGetProperty("message", out var msg)) continue;
            var role = GetStr(msg, "role") ?? type;
            if (role is not ("user" or "assistant")) continue;
            var text = ExtractContentText(msg);
            if (text.Length == 0) continue;
            conv.Messages.Add(new ImportedMessage(role, text, ts));
        }
        if (conv.Title.Length == 0) conv.Title = TitleFromFirstUser(conv);
        return conv;
    }

    /// <summary>OMP *.jsonl: {"type":"session","id","title","timestamp"} + записи
    /// {"type":"message","message":{"role","content":[{"type":"text","text":…}]}}.
    /// toolResult/thinking/custom — не реплики, пропускаем.</summary>
    private static ImportedConversation? ParseOmpJsonl(string file)
    {
        var conv = new ImportedConversation
        {
            Source = ImportSourceKind.Omp,
            Provider = "omp",
            SourceFile = file,
            ExternalId = Path.GetFileNameWithoutExtension(file),
        };
        foreach (var doc in ReadJsonLines(file))
        {
            var root = doc.RootElement;
            var type = GetStr(root, "type");
            var ts = TryTime(root);
            if (ts != null) Touch(conv, ts);

            if (type == "session")
            {
                conv.ExternalId = GetStr(root, "id") ?? conv.ExternalId;
                conv.Title = GetStr(root, "title") ?? conv.Title;
            }
            else if (type == "title" && conv.Title.Length == 0)
            {
                conv.Title = GetStr(root, "title") ?? "";
            }
            else if (type == "message" && root.TryGetProperty("message", out var msg))
            {
                var role = GetStr(msg, "role") ?? "";
                if (role is not ("user" or "assistant")) continue;
                var text = ExtractContentText(msg);
                if (text.Length == 0) continue;
                conv.Messages.Add(new ImportedMessage(role, text, ts));
            }
        }
        if (conv.Title.Length == 0) conv.Title = TitleFromFirstUser(conv);
        return conv;
    }

    // ─────────────────────── Экспорты (json / zip) ───────────────────────

    private static ZipArchiveEntry? FindConversationsEntry(ZipArchive zip)
    {
        ZipArchiveEntry? best = null;
        foreach (var e in zip.Entries)
        {
            var name = Path.GetFileName(e.FullName);
            if (!name.Equals("conversations.json", StringComparison.OrdinalIgnoreCase))
                continue;
            // В zip может быть несколько — берём самый большой (корневой дамп).
            if (best == null || e.Length > best.Length) best = e;
        }
        return best;
    }

    private static void ParseExport(string path, ImportSourceKind kind,
        List<ImportedConversation> result, Action<string>? onWarning,
        CancellationToken ct)
    {
        string json;
        if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = FindConversationsEntry(zip)
                ?? throw new InvalidDataException("В архиве нет conversations.json");
            if (entry.Length > MaxEntryBytes)
                throw new InvalidDataException("conversations.json слишком большой");
            using var s = entry.Open();
            using var r = new StreamReader(s, Encoding.UTF8);
            json = r.ReadToEnd();
        }
        else
        {
            var info = new FileInfo(path);
            if (info.Length > MaxFileBytes)
                throw new InvalidDataException("Файл слишком большой");
            json = File.ReadAllText(path, Encoding.UTF8);
        }
        ct.ThrowIfCancellationRequested();

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        IEnumerable<JsonElement> convs = root.ValueKind == JsonValueKind.Array
            ? root.EnumerateArray()
            : root.ValueKind == JsonValueKind.Object
                ? new[] { root }
                : Enumerable.Empty<JsonElement>();

        foreach (var c in convs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var conv = kind == ImportSourceKind.ChatGpt
                    ? ParseChatGptConversation(c, path)
                    : ParseClaudeConversation(c, path);
                if (conv.Messages.Count > 0) result.Add(conv);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                onWarning?.Invoke($"диалог: {ex.Message}");
            }
        }
    }

    /// <summary>ChatGPT conversations.json: текущая ветка — цепочка parent-ссылок
    /// от current_node (или самого свежего листа) до корня. system/tool узлы и
    /// пустые content-части пропускаем.</summary>
    private static ImportedConversation ParseChatGptConversation(JsonElement c, string file)
    {
        var conv = new ImportedConversation
        {
            Source = ImportSourceKind.ChatGpt,
            Provider = "chatgpt",
            SourceFile = file,
            ExternalId = GetStr(c, "id") ?? GetStr(c, "conversation_id")
                ?? Convert.ToBase64String(
                    System.Security.Cryptography.SHA256.HashData(
                        Encoding.UTF8.GetBytes(c.GetRawText())))[..16],
            Title = GetStr(c, "title") ?? "",
            StartedAtUtc = TryUnixTime(c, "create_time"),
            EndedAtUtc = TryUnixTime(c, "update_time"),
        };
        Touch(conv, conv.StartedAtUtc);
        Touch(conv, conv.EndedAtUtc);

        if (!c.TryGetProperty("mapping", out var mapping)
            || mapping.ValueKind != JsonValueKind.Object)
            return conv;

        var nodes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var children = new HashSet<string>(StringComparer.Ordinal);
        var currentId = GetStr(c, "current_node");
        foreach (var prop in mapping.EnumerateObject())
        {
            nodes[prop.Name] = prop.Value;
            var parent = prop.Value.TryGetProperty("parent", out var p)
                && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            if (parent != null) children.Add(prop.Name);
        }

        // current_node валиден → цепочка от него; иначе самый свежий лист.
        if (currentId == null || !nodes.ContainsKey(currentId))
        {
            string? leaf = null;
            double leafTime = double.MinValue;
            foreach (var (id, node) in nodes)
            {
                if (children.Contains(id)) continue; // у листа нет потомков
                var t = node.TryGetProperty("message", out var m)
                    && m.ValueKind == JsonValueKind.Object
                    && m.TryGetProperty("create_time", out var ctEl)
                    && ctEl.ValueKind == JsonValueKind.Number
                        ? ctEl.GetDouble() : 0;
                if (t >= leafTime) { leafTime = t; leaf = id; }
            }
            currentId = leaf;
        }

        var chain = new List<JsonElement>();
        var guard = nodes.Count + 8;
        for (var id = currentId; id != null && nodes.TryGetValue(id, out var node) && guard-- > 0;)
        {
            chain.Add(node);
            id = node.TryGetProperty("parent", out var p) && p.ValueKind == JsonValueKind.String
                ? p.GetString() : null;
        }
        chain.Reverse();

        foreach (var node in chain)
        {
            if (!node.TryGetProperty("message", out var msg)
                || msg.ValueKind != JsonValueKind.Object) continue;
            var role = msg.TryGetProperty("author", out var a)
                && a.ValueKind == JsonValueKind.Object ? GetStr(a, "role") : null;
            if (role is not ("user" or "assistant")) continue;
            var text = ExtractContentText(msg);
            if (text.Length == 0) continue;
            var ts = msg.TryGetProperty("create_time", out var ctEl)
                && ctEl.ValueKind == JsonValueKind.Number
                ? DateTimeOffset.FromUnixTimeSeconds((long)ctEl.GetDouble()).UtcDateTime
                : (DateTime?)null;
            Touch(conv, ts);
            conv.Messages.Add(new ImportedMessage(role!, text, ts));
        }
        if (conv.Title.Length == 0) conv.Title = TitleFromFirstUser(conv);
        return conv;
    }

    /// <summary>Claude conversations.json: плоский массив chat_messages
    /// (uuid, sender:"human"|"assistant", text | content[…text…]).</summary>
    private static ImportedConversation ParseClaudeConversation(JsonElement c, string file)
    {
        var conv = new ImportedConversation
        {
            Source = ImportSourceKind.Claude,
            Provider = "claude",
            SourceFile = file,
            ExternalId = GetStr(c, "uuid") ?? GetStr(c, "id")
                ?? Convert.ToBase64String(
                    System.Security.Cryptography.SHA256.HashData(
                        Encoding.UTF8.GetBytes(c.GetRawText())))[..16],
            Title = GetStr(c, "name") ?? GetStr(c, "title") ?? "",
            StartedAtUtc = TryTime(c),
            EndedAtUtc = TryTime(c, "updated_at"),
        };
        Touch(conv, conv.StartedAtUtc);
        Touch(conv, conv.EndedAtUtc);

        var msgs = new List<(DateTime? ts, ImportedMessage m)>();
        if (c.TryGetProperty("chat_messages", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var msg in arr.EnumerateArray())
            {
                var sender = GetStr(msg, "sender");
                var role = sender == "human" ? "user"
                    : sender == "assistant" ? "assistant" : null;
                if (role == null) continue;
                var text = ExtractContentText(msg);
                if (text.Length == 0) continue;
                var ts = TryTime(msg, "created_at") ?? TryTime(msg);
                msgs.Add((ts, new ImportedMessage(role, text, ts)));
            }
        }
        // chat_messages могут идти не в порядке — сортируем по времени.
        msgs.Sort((a, b) => Nullable.Compare(a.ts, b.ts));
        foreach (var (ts, m) in msgs) { Touch(conv, ts); conv.Messages.Add(m); }
        if (conv.Title.Length == 0) conv.Title = TitleFromFirstUser(conv);
        return conv;
    }

    // ─────────────────────────── Общие хелперы ───────────────────────────

    /// <summary>Построчный читатель JSONL (битые строки пропускаются).</summary>
    private static IEnumerable<JsonDocument> ReadJsonLines(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > MaxFileBytes) yield break;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.Length == 0 || (line[0] != '{' && line.TrimStart().Length == 0)) continue;
            JsonDocument? doc = null;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { /* битая строка — пропускаем */ }
            if (doc != null) yield return doc;
        }
    }

    /// <summary>Вытащить текст реплики: content может быть строкой ИЛИ массивом
    /// частей {type, text|content}. Собираем только text-подобные части.</summary>
    internal static string ExtractContentText(JsonElement holder)
    {
        if (!holder.TryGetProperty("content", out var content))
        {
            // Claude-формат часто кладёт плоский text на уровень сообщения.
            var flat = GetStr(holder, "text");
            return flat?.Trim() ?? "";
        }
        return ExtractText(content);
    }

    private static string ExtractText(JsonElement content)
    {
        switch (content.ValueKind)
        {
            case JsonValueKind.String:
                return content.GetString()?.Trim() ?? "";
            case JsonValueKind.Array:
            {
                var sb = new StringBuilder();
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.String)
                    {
                        Append(sb, part.GetString());
                        continue;
                    }
                    if (part.ValueKind != JsonValueKind.Object) continue;
                    var type = GetStr(part, "type") ?? "";
                    // Текстовые части всех форматов; tool_use/tool_result/thinking —
                    // не реплики диалога.
                    if (type is not ("text" or "input_text" or "output_text")
                        && type.Length > 0) continue;
                    var t = GetStr(part, "text") ?? GetStr(part, "content");
                    Append(sb, t);
                }
                return sb.ToString().Trim();
            }
            case JsonValueKind.Object:
            {
                // ChatGPT content: {"content_type":"text","parts":["…"]}
                if (content.TryGetProperty("parts", out var parts)
                    && parts.ValueKind == JsonValueKind.Array)
                {
                    var sb = new StringBuilder();
                    foreach (var p in parts.EnumerateArray())
                        if (p.ValueKind == JsonValueKind.String) Append(sb, p.GetString());
                    return sb.ToString().Trim();
                }
                var t = GetStr(content, "text");
                return t?.Trim() ?? "";
            }
            default:
                return "";
        }

        static void Append(StringBuilder sb, string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(s.Trim());
        }
    }

    /// <summary>Часть дерева → "role" автора (ChatGPT message.author.role).</summary>
    private static string? GetStr(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        if (!el.TryGetProperty(name, out var v)) return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private static DateTime? TryTime(JsonElement el, string name = "timestamp")
    {
        if (el.ValueKind == JsonValueKind.Object
            && el.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var dto))
                return dto.UtcDateTime;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d > 0)
                return DateTimeOffset.FromUnixTimeSeconds((long)d).UtcDateTime;
        }
        return null;
    }

    private static DateTime? TryUnixTime(JsonElement el, string name)
    {
        if (el.ValueKind == JsonValueKind.Object
            && el.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d > 0)
            return DateTimeOffset.FromUnixTimeSeconds((long)d).UtcDateTime;
        return null;
    }

    /// <summary>Обновить Started/Ended новой временной меткой.</summary>
    private static void Touch(ImportedConversation conv, DateTime? ts)
    {
        if (ts == null) return;
        if (conv.StartedAtUtc == null || ts < conv.StartedAtUtc) conv.StartedAtUtc = ts;
        if (conv.EndedAtUtc == null || ts > conv.EndedAtUtc) conv.EndedAtUtc = ts;
    }

    /// <summary>Титул из первой реплики пользователя (~60 символов).</summary>
    private static string TitleFromFirstUser(ImportedConversation conv)
    {
        var first = conv.Messages.FirstOrDefault(m => m.IsUser && m.Text.Length > 0);
        var t = (first?.Text ?? conv.Messages.FirstOrDefault()?.Text ?? "").Trim()
            .Replace("\r", " ").Replace('\n', ' ');
        return t.Length > 60 ? t[..60].TrimEnd() + "…" : t;
    }
}
