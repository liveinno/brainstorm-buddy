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

    /// <summary>Создаёт директорию best-effort; true — папка существует.</summary>
    public static bool EnsureDirectory(string path)
    {
        try { Directory.CreateDirectory(path); return true; }
        catch { return false; }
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
