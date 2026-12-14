using System.Text;

namespace BrainstormBuddy.Memory.Spaces;

/// <summary>
/// BB-083 «Рабочая папка пространства»: единое место, которое знает дефолтный
/// путь вида &lt;DataDir&gt;\spaces\&lt;safe-slug&gt; для каждого пространства.
/// Имена встроенных сфер фиксированы (work/finance/health/family/home/learning,
/// «Общий чат» = general); пользовательские проекты получают латинский slug
/// транслитом с коллизионной дедупликацией числовым суффиксом.
/// Папка создаётся лениво на «открыть/сохранить/показать», WorkspacePath
/// автозаполняется при первом обращении к карточке пространства.
/// </summary>
public static class SpaceWorkspaceResolver
{
    /// <summary>Slug «Общего чата» (проект null) — общая служебная папка.</summary>
    public const string GlobalSlug = "general";

    /// <summary>Каталог spaces внутри DataDir.</summary>
    public static string SpacesRoot(string dataDir) => Path.Combine(dataDir, "spaces");

    /// <summary>
    /// Канонический латинский slug имени: сначала таблица системных сфер,
    /// потом транслитерация кириллицы; не-буквы/цифры → '-'. Минимум "space".
    /// </summary>
    public static string SlugFor(string? name)
    {
        var n = (name ?? "").Trim();
        var lower = n.ToLowerInvariant();
        var fixed_ = lower switch
        {
            "работа" => "work",
            "финансы" => "finance",
            "здоровье" => "health",
            "отношения и семья" or "семья" => "family",
            "быт и еда" or "дом и быт" or "дом" => "home",
            "обучение и идеи" or "обучение" => "learning",
            _ => null,
        };
        if (fixed_ != null) return fixed_;
        var sb = new StringBuilder(n.Length);
        foreach (var c in lower)
        {
            var t = Transliterate(c);
            if (t == "-") { if (sb.Length > 0 && sb[^1] != '-') sb.Append('-'); }
            else sb.Append(t);
        }
        var slug = sb.ToString().Trim('-');
        return slug.Length > 0 ? slug : "space";
    }

    /// <summary>Дефолтный путь для slug (без коллизионного суффикса).</summary>
    public static string DefaultPathForSlug(string dataDir, string slug)
        => Path.Combine(SpacesRoot(dataDir), slug);

    /// <summary>
    /// Дефолтный путь проекта. Уникален: если базовый slug уже занят другим
    /// проектом (по WorkspacePath или тому же дефолту имени) — суффикс -2,-3…
    /// </summary>
    public static string DefaultWorkspacePath(string dataDir, MemoryProject project,
        IReadOnlyList<MemoryProject>? existing = null)
    {
        var slug = SlugFor(project.Name);
        var path = DefaultPathForSlug(dataDir, slug);
        if (existing == null || existing.Count == 0) return path;
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in existing)
        {
            if (p.Id == project.Id) continue;
            taken.Add(Normalize(p.WorkspacePath ?? DefaultPathForSlug(dataDir, SlugFor(p.Name))));
        }
        for (var i = 2; taken.Contains(Normalize(path)); i++)
            path = DefaultPathForSlug(dataDir, $"{slug}-{i}");
        return path;
    }

    /// <summary>
    /// Эффективная папка: заданная WorkspacePath либо дефолтная. Удобно для
    /// отображения/открытия, не трогает модель.
    /// </summary>
    public static string EffectiveWorkspacePath(string dataDir, MemoryProject project,
        IReadOnlyList<MemoryProject>? existing = null)
        => string.IsNullOrWhiteSpace(project.WorkspacePath)
            ? DefaultWorkspacePath(dataDir, project, existing)
            : project.WorkspacePath!;

    /// <summary>Дефолтная папка «Общего чата».</summary>
    public static string GlobalWorkspacePath(string dataDir)
        => DefaultPathForSlug(dataDir, GlobalSlug);

    // ── BB-2.75: рабочая папка ТРЕДА (<spaceRoot>\threads\<safe journal id>) ──

    /// <summary>Имя подпапки тредов внутри папки пространства.</summary>
    public const string ThreadsDirName = "threads";

    /// <summary>
    /// Безопасное имя папки треда из journal id (basename .jsonl):
    /// [A-Za-z0-9._-] сохраняются, прочее → '_'; без букв/цифр, пустое,
    /// "." / ".." → null. Итог ≤64 символов, без краевых пробелов/точек.
    /// </summary>
    public static string? SafeThreadFolderName(string? journalId)
    {
        var id = (journalId ?? "").Trim();
        if (id.Length == 0) return null;
        var sb = new StringBuilder(Math.Min(id.Length, 64));
        var alnum = false;
        foreach (var c in id)
        {
            if (char.IsAsciiLetterOrDigit(c)) { alnum = true; sb.Append(c); }
            else if (c is '_' or '-' or '.') sb.Append(c);
            else sb.Append('_');
        }
        var name = sb.ToString().Trim(' ', '.');
        if (!alnum || name.Length == 0 || name is "." or "..") return null;
        return name.Length > 64 ? name[..64].TrimEnd(' ', '.') : name;
    }

    /// <summary>
    /// Папка треда: &lt;spaceRoot&gt;\threads\&lt;safeId&gt;; journalId
    /// null/небезопасен → null: неизвестному треду общей папки НЕ дают
    /// (контекст остаётся только на FileRoots). Ничего не создаёт — для
    /// создания скелета <see cref="EnsureThreadLayout"/>.
    /// </summary>
    public static string? ThreadWorkspacePath(string spaceWorkspaceRoot, string? journalId)
        => SafeThreadFolderName(journalId) is { } safe
            ? Path.Combine(spaceWorkspaceRoot, ThreadsDirName, safe)
            : null;

    /// <summary>Создаёт директорию best-effort; true — папка существует.</summary>
    public static bool EnsureDirectory(string path)
    {
        try { Directory.CreateDirectory(path); return true; }
        catch { return false; }
    }

    /// <summary>Репарс-поинт (junction/symlink): ссылку не читаем и не обходим.</summary>
    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    /// <summary>
    /// Компонентное создание каталога: каждый сегмент пути проверяется на
    /// reparse point ДО спуска — посаженные junction/symlink не обходятся
    /// (ни при навигации, ни при записи). Файл на месте сегмента → false.
    /// Работает и для managed-workspace, и для пользовательской папки.
    /// </summary>
    public static bool EnsureDirectoryNoReparse(string path)
    {
        try
        {
            var full = Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return false;
            var cur = root;
            foreach (var part in full[root.Length..].Split(
                         Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar,
                         StringSplitOptions.RemoveEmptyEntries))
            {
                cur = Path.Combine(cur, part);
                FileAttributes? attrs = null;
                try { attrs = File.GetAttributes(cur); } catch { /* нет — создадим */ }
                if (attrs.HasValue)
                {
                    if ((attrs.Value & FileAttributes.ReparsePoint) != 0) return false;
                    if (!Directory.Exists(cur)) return false; // файл на пути каталога
                    continue;
                }
                Directory.CreateDirectory(cur);
                if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0) return false;
            }
            return Directory.Exists(cur);
        }
        catch { return false; }
    }

    /// <summary>Одноразовый stub-заголовок AGENTS.md папки треда (FileMode.CreateNew).</summary>
    private const string ThreadAgentsStub =
        "# AGENTS.md — рабочая папка треда BrainstormBuddy.\n" +
        "# Материалы этой ветки: images/ (картинки), files/ (файлы), shots/ (снимки экрана).\n";

    /// <summary>
    /// Идемпотентный скелет папки треда: images/, files/, AGENTS.md.
    /// Существующее не затирается (AGENTS.md — только FileMode.CreateNew);
    /// любой reparse point на пути → false.
    /// AGENTS.md сеется ровно один раз — в момент создания файла: заданный
    /// <paramref name="spacePlaybook"/> (PlaybookMarkdown проекта) дописывается
    /// под stub-заголовок; для «Общего чата» и пространств без playbook
    /// остаётся один stub. Открытие существующего треда и смена playbook
    /// пространства файл НЕ переписывают — правки пользователя сохраняются.
    /// Атомарность гонок даёт CreateNew: побеждает один писатель.
    /// </summary>
    public static bool EnsureThreadLayout(string threadRoot, string? spacePlaybook = null)
    {
        if (!EnsureDirectoryNoReparse(threadRoot)) return false;
        if (!EnsureDirectoryNoReparse(Path.Combine(threadRoot, "images"))) return false;
        if (!EnsureDirectoryNoReparse(Path.Combine(threadRoot, "files"))) return false;
        var agents = Path.Combine(threadRoot, "AGENTS.md");
        if (File.Exists(agents) || IsReparsePoint(agents)) return true;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(ThreadAgentsSeed(spacePlaybook));
            using var fs = new FileStream(agents, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            fs.Write(bytes, 0, bytes.Length);
        }
        catch (IOException) { /* уже существует — не перезаписываем */ }
        catch { }
        return true;
    }

    /// <summary>Содержимое первичного AGENTS.md: stub-заголовок + playbook
    /// пространства (без playbook — только stub).</summary>
    private static string ThreadAgentsSeed(string? spacePlaybook)
    {
        var playbook = (spacePlaybook ?? "").Trim();
        return playbook.Length == 0 ? ThreadAgentsStub : ThreadAgentsStub + "\n" + playbook + "\n";
    }

    /// <summary>
    /// Записать файл в подпапку треда (images/files): имя нормализуется,
    /// коллизии получают суффикс -N, запись только FileMode.CreateNew —
    /// существующее и посаженные ссылки не затираются. Путь компонентно
    /// проверен на reparse. Успех → полный путь, иначе null.
    /// </summary>
    public static string? StoreThreadFile(
        string? threadRoot, string subdir, string fileName, byte[] bytes)
    {
        if (string.IsNullOrEmpty(threadRoot)) return null;
        var sub = SafeThreadFolderName(subdir);
        if (sub == null) return null;
        var stem = SafeThreadFolderName(Path.GetFileNameWithoutExtension(fileName)) ?? "file";
        var ext = Path.GetExtension(fileName) ?? "";
        if (ext.Length > 16 || ext.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ext = "";
        if (!EnsureDirectoryNoReparse(threadRoot!)) return null;
        var dir = Path.Combine(threadRoot!, sub);
        if (!EnsureDirectoryNoReparse(dir)) return null;
        for (var i = 0; i < 16; i++)
        {
            var p = Path.Combine(dir, i == 0 ? stem + ext : $"{stem}-{i}{ext}");
            if (IsReparsePoint(p)) return null;
            try
            {
                using var fs = new FileStream(p, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                fs.Write(bytes, 0, bytes.Length);
                return p;
            }
            catch (IOException)
            {
                if (!File.Exists(p) && !Directory.Exists(p)) return null;
            }
            catch { return null; }
        }
        return null;
    }
    private static string Normalize(string p) => p.TrimEnd('\\', '/');

    private static string Transliterate(char c) => c switch
    {
        'а' => "a", 'б' => "b", 'в' => "v", 'г' => "g", 'д' => "d", 'е' => "e",
        'ё' => "e", 'ж' => "zh", 'з' => "z", 'и' => "i", 'й' => "y", 'к' => "k",
        'л' => "l", 'м' => "m", 'н' => "n", 'о' => "o", 'п' => "p", 'р' => "r",
        'с' => "s", 'т' => "t", 'у' => "u", 'ф' => "f", 'х' => "h", 'ц' => "ts",
        'ч' => "ch", 'ш' => "sh", 'щ' => "sch", 'ъ' => "", 'ы' => "y",
        'ь' => "", 'э' => "e", 'ю' => "yu", 'я' => "ya",
        >= 'a' and <= 'z' => c.ToString(), >= '0' and <= '9' => c.ToString(),
        _ => "-",
    };
}
