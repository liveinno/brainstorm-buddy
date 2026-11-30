using System.IO;

namespace BrainstormBuddy.Services;

/// <summary>
/// Одна категория данных Buddy для вкладки «Хранилище» в настройках.
/// <see cref="CanClean"/> — безопасно удалить кнопкой «Очистить» (медиа/кэш/логи);
/// защищённые категории (config.json, memory.db, модели, встречи, вложения) только
/// показываются и открываются — удаление через «Очистить всё» их не затрагивает.
/// UI-подписи не хранятся здесь: название/описание выбирает окно по <see cref="Id"/>.
/// </summary>
public sealed class StorageCategory
{
    /// <summary>Стабильный идентификатор категории (напр. "telegram-media").</summary>
    public required string Id { get; init; }
    /// <summary>Корень аудита категории — файл/папка внутри DataDir (aggregate-группы
    /// указывают на сам DataDir).</summary>
    public required string Path { get; init; }
    /// <summary>Можно очищать кнопкой (и участвует в «Очистить всё»).</summary>
    public bool CanClean { get; init; }
    /// <summary>Корни удаления внутри категории (null → сам <see cref="Path"/>).</summary>
    public string[]? CleanTargets { get; set; }
    /// <summary>Имена, которые НИКОГДА не удаляются (config.json, memory.db* …),
    /// OrdinalIgnoreCase; шаблон «name.*» покрывает wal/shm/bak.</summary>
    public string[]? KeepNames { get; init; }
    public long TotalBytes { get; set; }
    /// <summary>Байты, реально удалимые «Очистить» (после вычета keep-файлов).</summary>
    public long CleanableBytes { get; set; }
    /// <summary>Байты под защитой (для CanClean=false — весь объём категории).</summary>
    public long ProtectedBytes { get; set; }
    public int FileCount { get; set; }
    /// <summary>Каталог существует на диске на момент аудита.</summary>
    public bool Exists { get; set; }
}

/// <summary>Итог аудита: категории + сводные счётчики занятого места.</summary>
public sealed class StorageAuditResult
{
    public required string DataDir { get; init; }
    public required string ExportDir { get; init; }
    public required List<StorageCategory> Categories { get; init; }
    /// <summary>Уникальные занятые байты (сумма по категориям без двойного счёта:
    /// aggregate-группы типа «Прочие файлы» уже исключают известные корни).</summary>
    public long TotalBytes { get; set; }
    /// <summary>Байты в очищаемых категориях (после keep-фильтра).</summary>
    public long CleanableBytes { get; set; }
    /// <summary>Байты в защищённых категориях + keep-файлы очищаемых.</summary>
    public long ProtectedBytes { get; set; }
}

/// <summary>Сколько удалилось за один «Очистить».</summary>
public sealed class StorageCleanResult
{
    public int DeletedFiles { get; set; }
    public int DeletedDirs { get; set; }
    public long FreedBytes { get; set; }
    /// <summary>Заблокированные/недоступные пути (заняты другим процессом).</summary>
    public int Skipped { get; set; }
}

/// <summary>
/// Аудит и безопасная очистка данных приложения (BUDDY_DATA_DIR / AppDataDir):
/// перечисляет категории занятого места (входящие telegram-media, вложения чата,
/// встречи/транскрипты, memory.db, логи, скриншоты, модели, бэкапы, экспорт) и
/// удаляет ТОЛЬКО очищаемые категории — config.json, memory.db, вложения, встречи
/// и AI-модели защищены keep-фильтром и флагом CanClean=false.
/// Чистый файловый сервис без UI — используется вкладкой «Хранилище» и тестами.
/// </summary>
public sealed class StorageAuditService
{
    private readonly string _dataDir;
    private readonly string _exportDir;

    /// <param name="dataDir">Корень данных (BUDDY_DATA_DIR или AppDataDir).</param>
    /// <param name="exportDir">Папка экспорта/бэкапов (Documents\BrainstormBuddy; может не существовать).</param>
    public StorageAuditService(string dataDir, string? exportDir = null)
    {
        _dataDir = Path.GetFullPath(dataDir);
        _exportDir = string.IsNullOrWhiteSpace(exportDir) ? "" : Path.GetFullPath(exportDir);
    }

    private string Sub(string name) => Path.Combine(_dataDir, name);

    /// <summary>Файлы, которые никогда не удаляются из корня данных
    /// (конфиг, память, индекс вложений, история вопросов-ответов, бэкапы БД).</summary>
    private static readonly string[] RootKeep =
    {
        "config.json", "config.json.*", "memory.db", "memory.db.*",
        "attachments.db", "attachments.db.*", "qa_history.txt",
        "settings.bak", "settings.json", "settings.json.*"
    };

    /// <summary>Все категории в порядке показа (созданные, но не просканированные).</summary>
    public List<StorageCategory> BuildCategories()
    {
        var cats = new List<StorageCategory>
        {
            new() { Id = "telegram-media", Path = Sub("telegram-media"), CanClean = true },
            new() { Id = "attachments", Path = Sub("attachments"), CanClean = false },
            new() { Id = "meetings", Path = Sub("meetings"), CanClean = false },
            new() { Id = "logs", Path = Sub("logs"), CanClean = true },
            new() { Id = "shots", Path = Sub("shots"), CanClean = true },
            new() { Id = "memory-db", Path = Sub("memory.db"), CanClean = false },
            new() { Id = "models", Path = Sub("models"), CanClean = false },
        };
        if (_exportDir.Length > 0)
            cats.Add(new StorageCategory { Id = "export", Path = _exportDir, CanClean = true });
        // «Прочие данные» = loose-файлы и неизвестные каталоги в корне данных,
        // минус известные корни категорий выше. Keep-фильтр защищает конфиг/БД.
        cats.Add(new StorageCategory
        {
            Id = "other",
            Path = _dataDir,
            CanClean = true,
            CleanTargets = null, // вычисляется в ScanOther
            KeepNames = RootKeep,
        });
        return cats;
    }

    /// <summary>Сканирует все категории и возвращает сводный результат.</summary>
    public StorageAuditResult Audit()
    {
        var cats = BuildCategories();
        var known = cats.Where(c => c.Id != "other")
            .Select(c => c.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Корни, являющиеся файлами (memory.db) — для исключения сайдкаров в «other».
        var fileRoots = cats.Where(c => c.Id != "other" && File.Exists(c.Path))
            .Select(c => Path.GetFullPath(c.Path)).ToList();
        foreach (var c in cats)
        {
            if (c.Id == "other") ScanOther(c, known, fileRoots);
            else ScanDirectory(c);
        }
        var r = new StorageAuditResult { DataDir = _dataDir, ExportDir = _exportDir, Categories = cats };
        // TotalBytes = сумма категорий; «other» не пересекается с known-корнями,
        // а loose-файлы корня не входят ни в одну подкатегорию — двойного счёта нет.
        r.TotalBytes = cats.Sum(c => c.TotalBytes);
        r.CleanableBytes = cats.Sum(c => c.CleanableBytes);
        // ProtectedBytes уже накоплен внутри категорий (non-cleanable → весь объём,
        // cleanable → keep-файлы) — второй раз Total-Cleanable НЕ прибавляем.
        r.ProtectedBytes = cats.Sum(c => c.ProtectedBytes);
        return r;
    }

    /// <summary>Размер одного файла (+ -wal/-shm/-journal рядом для БД-категорий).</summary>
    private void ScanFileCategory(StorageCategory c)
    {
        var fi = new FileInfo(c.Path);
        if (!fi.Exists) return;
        c.Exists = true;
        long bytes = fi.Length;
        var files = 1;
        foreach (var side in new[] { "-wal", "-shm", "-journal" })
        {
            var f = new FileInfo(c.Path + side);
            if (f.Exists) { bytes += f.Length; files++; }
        }
        c.TotalBytes = bytes;
        c.CleanableBytes = 0;
        c.ProtectedBytes = bytes;
        c.FileCount = files;
    }

    /// <summary>Рекурсивный размер каталога с учётом keep-фильтра.</summary>
    private void ScanDirectory(StorageCategory c)
    {
        if (File.Exists(c.Path)) { ScanFileCategory(c); return; }
        if (!Directory.Exists(c.Path)) return;
        c.Exists = true;
        foreach (var f in EnumerateFilesSafe(c.Path))
        {
            c.FileCount++;
            var len = SafeLength(f);
            c.TotalBytes += len;
            var keep = IsKeep(Path.GetFileName(f), c.KeepNames);
            if (keep) c.ProtectedBytes += len;
            else if (c.CanClean) c.CleanableBytes += len;
            else c.ProtectedBytes += len;
        }
    }

    /// <summary>«Прочие данные»: loose-файлы и неизвестные каталоги корня данных.
    /// <paramref name="fileRoots"/> — корни файловых категорий (memory.db): сам файл
    /// и его сайдкары (-wal/-shm/-journal/.bak) считаются в своей категории.</summary>
    private void ScanOther(StorageCategory c, HashSet<string> knownRoots, List<string> fileRoots)
    {
        if (!Directory.Exists(_dataDir)) return;
        c.Exists = true;
        var targets = new List<string>();
        foreach (var f in EnumerateDirFilesSafe(_dataDir))
        {
            // Файловые категории (memory.db + -wal/-shm/-journal сайдкары)
            // считаются отдельно — не дублируем.
            var full = Path.GetFullPath(f);
            if (fileRoots.Any(k => string.Equals(full, k, StringComparison.OrdinalIgnoreCase)
                                || full.StartsWith(k + "-", StringComparison.OrdinalIgnoreCase)
                                || full.StartsWith(k + ".", StringComparison.OrdinalIgnoreCase))) continue;
            var keep = IsKeep(Path.GetFileName(f), c.KeepNames);
            c.FileCount++;
            var len = SafeLength(f);
            c.TotalBytes += len;
            if (keep) c.ProtectedBytes += len;
            else { c.CleanableBytes += len; targets.Add(f); }
        }
        foreach (var d in EnumerateDirsSafe(_dataDir))
        {
            // Пропускаем известные корни категорий (они считаются отдельно).
            if (knownRoots.Contains(Path.GetFullPath(d))) continue;
            foreach (var f in EnumerateFilesSafe(d))
            {
                c.FileCount++;
                var len = SafeLength(f);
                c.TotalBytes += len;
                var keep = IsKeep(Path.GetFileName(f), c.KeepNames);
                if (keep) c.ProtectedBytes += len;
                else c.CleanableBytes += len;
            }
            targets.Add(d); // неизвестный подкаталог целиком очищаем (keep-файлы внутри уцелеют фильтром удаления)
        }
        c.CleanTargets = targets.ToArray();
    }

    /// <summary>
    /// Удаляет содержимое категории (clean-таргеты или корень), соблюдая keep-имена.
    /// Защищённые категории (CanClean=false) не трогаются — возвращается нулевой
    /// результат. Удалённые файлы считаются по факту; заблокированные → Skipped.
    /// </summary>
    public StorageCleanResult Clean(StorageCategory c)
    {
        var res = new StorageCleanResult();
        if (!c.CanClean) return res;
        var targets = c.CleanTargets ?? new[] { c.Path };
        foreach (var t in targets)
            CleanTarget(t, c.KeepNames, res);
        return res;
    }

    /// <summary>«Очистить всё»: прогон Clean по всем очищаемым категориям.</summary>
    public StorageCleanResult CleanAll(StorageAuditResult audit)
    {
        var total = new StorageCleanResult();
        foreach (var c in audit.Categories.Where(c => c.CanClean))
        {
            var r = Clean(c);
            total.DeletedFiles += r.DeletedFiles;
            total.DeletedDirs += r.DeletedDirs;
            total.FreedBytes += r.FreedBytes;
            total.Skipped += r.Skipped;
        }
        return total;
    }

    private void CleanTarget(string target, string[]? keepNames, StorageCleanResult res)
    {
        try
        {
            if (File.Exists(target))
            {
                if (!IsKeep(Path.GetFileName(target), keepNames))
                {
                    var len = SafeLength(target);
                    File.Delete(target);
                    res.DeletedFiles++;
                    res.FreedBytes += len;
                }
                else res.Skipped++;
                return;
            }
            if (!Directory.Exists(target)) return;
            // Сначала файлы (снизу вверх), потом опустевшие подкаталоги.
            foreach (var f in EnumerateFilesSafe(target))
            {
                try
                {
                    if (IsKeep(Path.GetFileName(f), keepNames)) { res.Skipped++; continue; }
                    var len = SafeLength(f);
                    File.Delete(f);
                    res.DeletedFiles++;
                    res.FreedBytes += len;
                }
                catch (IOException) { res.Skipped++; }
                catch (UnauthorizedAccessException) { res.Skipped++; }
            }
            // Пустые подкаталоги — deepest first.
            foreach (var d in Directory.EnumerateDirectories(target, "*", SearchOption.AllDirectories)
                         .OrderByDescending(p => p.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(d).Any())
                    { Directory.Delete(d); res.DeletedDirs++; }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            try
            {
                if (!Directory.EnumerateFileSystemEntries(target).Any())
                { Directory.Delete(target); res.DeletedDirs++; }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        catch (Exception) { res.Skipped++; }
    }

    /// <summary>Имя подпадает под keep-фильтр («name» или «name.*» для wal/shm/bak).</summary>
    private static bool IsKeep(string fileName, string[]? keepNames)
    {
        if (keepNames == null) return false;
        foreach (var k in keepNames)
        {
            if (k.EndsWith(".*", StringComparison.Ordinal))
            {
                var stem = k[..^2];
                if (fileName.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (string.Equals(fileName, k, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private static IEnumerable<string> EnumerateFilesSafe(string dir)
    {
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList(); }
        catch { yield break; }
        foreach (var f in files) yield return f;
    }

    private static IEnumerable<string> EnumerateDirFilesSafe(string dir)
    {
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir).ToList(); }
        catch { yield break; }
        foreach (var f in files) yield return f;
    }

    private static IEnumerable<string> EnumerateDirsSafe(string dir)
    {
        IEnumerable<string> dirs;
        try { dirs = Directory.EnumerateDirectories(dir).ToList(); }
        catch { yield break; }
        foreach (var d in dirs) yield return d;
    }
}
