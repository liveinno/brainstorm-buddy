namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// Гард файловых инструментов: нормализация, отказ при перенаправлении
/// и проверка вхождения в FileRoots. Пустой список корней = deny любого пути.
/// Roots читаются через делегат на каждый вызов — горячее обновление конфига.
/// </summary>
public sealed class FileRootsGuard
{
    private readonly Func<IReadOnlyList<string>> _roots;

    public FileRootsGuard(Func<IReadOnlyList<string>> roots)
        => _roots = roots ?? throw new ArgumentNullException(nameof(roots));

    /// <summary>Есть ли хотя бы один сконфигурированный корень.</summary>
    public bool HasRoots => NormalizeRoots().Count > 0;

    /// <summary>
    /// Корни на момент вызова. Перенаправленный корень не даёт прав на новое место.
    /// Возвращённые корни могут не существовать — вызывающий сам считает
    /// пропущенные (Directory.Exists), пустой список здесь = только «не настроено».
    /// </summary>
    public IReadOnlyList<string> CurrentRoots => NormalizeRoots();

    /// <summary>
    /// Проверяет существующий или создаваемый путь. true → fullPath заполнен
    /// нормализованным абсолютным путём внутри корня.
    /// </summary>
    public bool TryResolve(string? raw, out string fullPath, out string denyReason)
    {
        fullPath = "";
        denyReason = "";

        var roots = NormalizeRoots();
        if (roots.Count == 0)
        {
            denyReason = "file roots are not configured";
            return false;
        }
        if (string.IsNullOrWhiteSpace(raw))
        {
            denyReason = "path is empty";
            return false;
        }
        var expanded = Environment.ExpandEnvironmentVariables(raw);

        // Относительный путь от LLM не привязан к рабочему каталогу приложения:
        // пробуем его относительно каждого корня. Существующий файл внутри
        // корня выигрывает; иначе берём кандидата под первым корнем (write).
        if (!Path.IsPathRooted(expanded))
        {
            string? firstCandidate = null;
            foreach (var root in roots)
            {
                var candidate = NormalizeOperand(expanded, root);
                if (candidate == null || !IsInside(candidate, root)) continue;
                firstCandidate ??= candidate;
                if (File.Exists(candidate) || Directory.Exists(candidate))
                {
                    fullPath = candidate;
                    return true;
                }
            }

            if (firstCandidate != null)
            {
                fullPath = firstCandidate;
                return true;
            }

            denyReason = "path is outside configured file roots";
            return false;
        }

        // Проверяем сам операнд и существующих предков, не подменяя ссылку целью.
        var resolved = NormalizeOperand(expanded);

        foreach (var root in roots)
        {
            if (resolved != null && IsInside(resolved, root))
            {
                fullPath = resolved;
                return true;
            }
        }

        denyReason = "path is outside configured file roots";
        return false;
    }

    /// <summary>Проверка и источника, и назначения (rename/move).</summary>
    public bool TryResolvePair(string? source, string? destination,
        out string srcPath, out string dstPath, out string denyReason)
    {
        srcPath = dstPath = "";
        if (!TryResolve(source, out srcPath, out denyReason))
            return false;
        if (!TryResolve(destination, out dstPath, out denyReason))
            return false;
        return true;
    }

    private List<string> NormalizeRoots()
    {
        var list = new List<string>();
        foreach (var r in _roots() ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(r)) continue;
            var root = NormalizeRoot(Environment.ExpandEnvironmentVariables(r));
            if (root != null) list.Add(root);
        }
        return list;
    }

    // Разрешение FileRoots/workspace относится к сохранённому пути. Если каталог
    // заменён ссылкой, его новая цель не становится доверенным корнем.
    internal static string? NormalizeRoot(string path)
    {
        if (HasParentSegment(path)) return null;
        var root = NormalizeOperand(path);
        return root != null && !File.Exists(root) ? root : null;
    }

    internal static bool HasParentSegment(string path)
    {
        for (var start = 0; start < path.Length;)
        {
            var end = path.AsSpan(start).IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var length = end < 0 ? path.Length - start : end;
            if (length == 2 && path[start] == '.' && path[start + 1] == '.') return true;
            start += length + 1;
        }
        return false;
    }

    // Не расширяем права с имени ссылки на её цель, даже если она тоже внутри корня.
    internal static string? NormalizeOperand(string path, string? relativeTo = null)
    {
        var full = AbsolutePath(path, relativeTo);
        return !SpaceToolPolicy.IsUnavailableOrProtected(full, out _) ? full : null;
    }

    // Вход уже прошёл ExpandEnvironmentVariables (ровно один раз для ввода пользователя).
    internal static string? AbsolutePath(string path, string? relativeTo = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            if (!Path.IsPathFullyQualified(path))
            {
                if (relativeTo == null || Path.IsPathRooted(path)) return null;
                path = Path.Combine(relativeTo, path);
            }
            // GetFullPath убирает компоненты. До него не даём исчезнуть ADS,
            // именам устройств и завершающим пробелам/точкам. Остаточные пары
            // %...% не должны повторно раскрыться при сохранении корня.
            var percent = path.IndexOf('%');
            if (percent >= 0 && path.IndexOf('%', percent + 1) >= 0) return null;
            if (OperatingSystem.IsWindows())
            {
                path = path.Replace('/', '\\');
                if (!IsOrdinaryWindowsPath(path)) return null;
            }
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    // Локальное дерево обычных файлов. Имена устройств, потоки NTFS, короткие
    // псевдонимы и сетевые пространства имён нельзя сверять как обычные пути DOS.
    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

    private static bool IsOrdinaryWindowsPath(string full)
    {
        if (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\') return false;
        for (var start = 3; start < full.Length;)
        {
            var end = full.IndexOf('\\', start);
            if (end < 0) end = full.Length;
            var name = full.AsSpan(start, end - start);
            start = end + 1;
            if (name.IsEmpty || name.SequenceEqual(".") || name.SequenceEqual("..")) continue;
            if (name.IndexOfAny(InvalidNameChars) >= 0 || name[^1] is '.' or ' ') return false;
            var tilde = name.LastIndexOf('~');
            if (tilde >= 0 && tilde + 1 < name.Length && char.IsAsciiDigit(name[tilde + 1])) return false;
            var dot = name.IndexOf('.');
            var stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ');
            if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                    stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && "0123456789¹²³".Contains(stem[3]))) return false;
        }
        return true;
    }

    // File.Exists не различает отсутствующий файл, битую ссылку и отказ доступа.
    // Проверяем каждый существующий компонент. Несуществующий хвост допустим
    // для записи, но отказ в доступе или любой reparse point запрещает весь путь.
    internal static string? ResolvePhysical(string full)
    {
        try
        {
            var existing = Path.GetPathRoot(full)!;
            var attributes = File.GetAttributes(existing);
            if ((attributes & FileAttributes.ReparsePoint) != 0) return null;
            for (var start = existing.Length; start < full.Length;)
            {
                if ((attributes & FileAttributes.Directory) == 0) return null;
                var end = full.IndexOf(Path.DirectorySeparatorChar, start);
                var candidate = end < 0 ? full : full[..end];
                try { attributes = File.GetAttributes(candidate); }
                catch (FileNotFoundException) { break; }
                catch (DirectoryNotFoundException) { break; }
                if ((attributes & FileAttributes.ReparsePoint) != 0) return null;
                existing = candidate;
                if (end < 0) break;
                start = end + 1;
            }
            return !OperatingSystem.IsWindows() || WindowsFileIdentity.MatchesOrdinaryPath(existing) ? full : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Граница компонента пути. На Windows файловая система регистронезависима
    /// (пользователь/LLM могут написать «c:\users\temp\documents» при корне «C:\Users\Temp\Documents»).</summary>
    internal static bool IsInside(string path, string root, StringComparison? comparison = null)
    {
        var cmp = comparison ?? (OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        var p = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return p.Equals(r, cmp) || (p.Length > r.Length && p.StartsWith(r, cmp) &&
            (p[r.Length] == Path.DirectorySeparatorChar || p[r.Length] == Path.AltDirectorySeparatorChar));
    }
}
