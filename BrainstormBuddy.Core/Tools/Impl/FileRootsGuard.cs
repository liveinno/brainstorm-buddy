namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// Гард файловых инструментов: нормализация, traversal, reparse/symlink-резолв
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
    /// Нормализованные (reparse-резолвнутые) корни на момент вызова.
    /// Для инструментов перебора (file.find): обход всегда проверяет
    /// каждый путь через IsInside — корни не раскрываются модели в ошибках.
    /// Возвращённые корни могут не существовать — вызывающий сам считает
    /// пропущенные (Directory.Exists), пустой список здесь = только «не настроено».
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
        string? expanded;
        string full;
        try
        {
            expanded = Environment.ExpandEnvironmentVariables(raw.Trim());
            full = Path.GetFullPath(expanded);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            denyReason = "path is invalid";
            return false;
        }

        // Относительный путь от LLM не привязан к рабочему каталогу приложения:
        // пробуем его относительно каждого корня. Существующий файл внутри
        // корня выигрывает; иначе берём кандидата под первым корнем (write).
        if (!Path.IsPathRooted(expanded!))
        {
            string? firstCandidate = null;
            foreach (var root in roots)
            {
                var candidate = ResolveExistingLinks(Path.GetFullPath(Path.Combine(root, expanded)));
                if (!IsInside(candidate, root)) continue; // ".." вылезает за корень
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

        // Цепочка существующих предков может содержать symlink/junction,
        // выводящий за пределы корня — резолвим их до проверки вхождения.
        var resolved = ResolveExistingLinks(full);

        foreach (var root in roots)
        {
            if (IsInside(resolved, root))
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
            try
            {
                var root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(r.Trim()));
                root = ResolveExistingLinks(root);
                list.Add(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Битый корень в конфиге просто не участвует в разрешениях.
            }
        }
        return list;
    }

    /// <summary>
    /// Резолвит reparse points по всей существующей цепочке пути.
    /// Последний компонент может не существовать (file_write/rename) —
    /// проверяем предков снизу вверх.
    /// </summary>
    internal static string ResolveExistingLinks(string fullPath)
    {
        var current = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var tail = new List<string>();

        for (var guard = 0; guard < 64; guard++)
        {
            if (current.Length == 0)
                break;

            var exists = File.Exists(current) || Directory.Exists(current);
            if (!exists)
            {
                var parent = Path.GetDirectoryName(current);
                if (parent == null)
                    break;
                tail.Add(Path.GetFileName(current));
                current = parent;
                continue;
            }

            // Самый глубокий существующий узел: если он (или любой из его
            // предков до корня диска) — reparse point, GetFinalPathNameByHandle
            // нет; используем ResolveLinkTarget по цепочке предков.
            var resolved = ResolveChain(current);
            for (var i = tail.Count - 1; i >= 0; i--)
                resolved = Path.Combine(resolved, tail[i]);
            return Path.GetFullPath(resolved);
        }
        return fullPath;
    }

    /// <summary>Идёт от узла вверх к корню тома, разворачивая каждый reparse point.</summary>
    private static string ResolveChain(string existingPath)
    {
        // Собираем сегменты от листа к корню; каждый существующий сегмент
        // проверяем на ReparsePoint.
        var segments = new List<string>();
        var cur = existingPath;
        string? anchor = null;
        while (cur != null)
        {
            var parent = Path.GetDirectoryName(cur);
            if (parent == null) { anchor = cur; break; }
            segments.Add(Path.GetFileName(cur));
            cur = parent;
        }
        if (anchor == null) return existingPath;

        var resolved = anchor;
        for (var i = segments.Count - 1; i >= 0; i--)
        {
            var candidate = Path.Combine(resolved, segments[i]);
            var target = TryResolveLinkTarget(candidate);
            resolved = target ?? candidate;
        }
        return Path.GetFullPath(resolved);
    }

    private static string? TryResolveLinkTarget(string path)
    {
        try
        {
            FileSystemInfo? info = Directory.Exists(path)
                ? new DirectoryInfo(path)
                : File.Exists(path)
                    ? new FileInfo(path)
                    : null;
            if (info == null || (info.Attributes & FileAttributes.ReparsePoint) == 0)
                return null;
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            return target?.FullName;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>path внутри root (строго: либо сам root, либо под ним). Регистронезависимо.</summary>
    internal static bool IsInside(string path, string root)
    {
        var p = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (p.Equals(r, StringComparison.OrdinalIgnoreCase))
            return true;
        return p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(r + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
