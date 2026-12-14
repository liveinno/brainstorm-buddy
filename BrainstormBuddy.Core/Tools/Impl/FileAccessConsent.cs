namespace BrainstormBuddy.Tools.Impl;

/// <summary>Исход резолва пути file.* (успех с нормализованным путём или отказ с причиной).</summary>
public readonly struct FileAccessResolution
{
    public bool Ok { get; }
    public string Path { get; }
    public string DenyReason { get; }

    // Only an explicit AllowOnce can be reused for this operand during this call.
    internal bool Once { get; }
    private FileAccessResolution(bool ok, string path, string denyReason, bool once = false)
    { Ok = ok; Path = path; DenyReason = denyReason; Once = once; }

    internal bool StillAllowed(FileRootsGuard roots, BuddyToolContext? context) => Ok &&
        (Once ? FileRootsGuard.NormalizeOperand(Path) == Path :
            SpaceToolPolicy.TryResolveWithWorkspace(roots, Path, context?.SpaceWorkspacePath,
                out var resolved, out _) && resolved == Path);

    public static FileAccessResolution Granted(string path, bool once = false) => new(true, path, "", once);
    public static FileAccessResolution Denied(string reason) => new(false, "", reason);
}

/// <summary>
/// BB-2.62: единый гард адресных файловых операций — FileRootsGuard +
/// WorkspacePath + IsProtectedPath, а поверх «вне корней» — ленивая карточка
/// согласия владельца через <see cref="BuddyToolContext.FileConsentHandler"/>.
///
/// Инварианты:
/// — нормализация и reparse/link containment те же, что у FileRootsGuard;
/// — системные/секретные/профильные пути согласию не подлежат (карточки нет);
/// — «Разрешить разово»/«Нет» ничего не запоминают; путь перепроверяется после
///   ожидания карточки (гонки symlink/переименования);
/// — «Всегда для этой папки» работает только если host реально сохранил
///   SuggestedRoot в BuddyTools.FileRoots — повторный TryResolveWithWorkspace
///   обязан пройти, иначе отказ;
/// — без локального handler'а любой выход за корни = отказ (AllowAll политики
///   доступ не расширяет);
/// — относительные и битые пути, пустой ввод — deny без карточки.
/// </summary>
public static class FileAccessConsent
{
    /// <summary>
    /// Резолв с учётом согласия: сначала штатный roots/workspace-гард, затем
    /// (только для абсолютного пути вне корней) — карточка владельца.
    /// Согласие не отменяет IsProtectedPath.
    /// </summary>
    public static async Task<FileAccessResolution> TryResolveAsync(
        FileRootsGuard roots, BuddyToolContext? context, string? raw,
        BuddyFileConsentOperation operation, string toolId, CancellationToken ct, bool directoryOperand = false)
    {
        ct.ThrowIfCancellationRequested();
        if (SpaceToolPolicy.TryResolveWithWorkspace(roots, raw,
                context?.SpaceWorkspacePath, out var path, out var denyReason))
            return FileAccessResolution.Granted(path);

        var handler = context?.FileConsentHandler;
        var normalized = handler == null ? null : NormalizeCandidate(raw);
        if (handler == null || normalized == null) return FileAccessResolution.Denied(denyReason);

        var wasDirectory = Directory.Exists(normalized);
        var request = new BuddyFileConsentRequest(normalized, toolId, operation, SuggestRoot(normalized, directoryOperand))
        {
            RequestedPath = raw,
            IsDirectoryOperand = directoryOperand,
        };
        BuddyFileConsentChoice choice;
        try { choice = await handler(request, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return FileAccessResolution.Denied("file access was not approved"); }
        ct.ThrowIfCancellationRequested();

        if (NormalizeCandidate(raw) != normalized || Directory.Exists(normalized) != wasDirectory)
            return FileAccessResolution.Denied("the displayed path changed during authorization");
        if (choice == BuddyFileConsentChoice.AllowOnce)
            return FileAccessResolution.Granted(normalized, once: true);
        if (choice == BuddyFileConsentChoice.AlwaysForFolder && request.SuggestedRoot is { } folder &&
            SuggestRoot(normalized, directoryOperand) == folder &&
            roots.CurrentRoots.Contains(folder, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) &&
            roots.TryResolve(normalized, out var grantedPath, out _) &&
            string.Equals(grantedPath, normalized, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return FileAccessResolution.Granted(grantedPath);
        return FileAccessResolution.Denied("file access was denied or the displayed path or folder grant changed");
    }

    /// <summary>
    /// Только однозначный абсолютный операнд без переходов вверх. Правила для
    /// ссылок и защищённых компонентов те же, что внутри разрешённых корней.
    /// </summary>
    public static string? NormalizeCandidate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var expanded = Environment.ExpandEnvironmentVariables(raw);
        return FileRootsGuard.HasParentSegment(expanded) ? null : FileRootsGuard.NormalizeOperand(expanded);
    }

    /// <summary>
    /// Минимальный осмысленный корень для «Всегда для этой папки»: содержащая
    /// папка файла (или сам каталог). Корень тома и корень профиля пользователя
    /// постоянным правилом не становятся — слишком широкий grant.
    /// </summary>
    public static string? SuggestRoot(string normalizedPath, bool directoryOperand = false)
    {
        var dir = directoryOperand || Directory.Exists(normalizedPath)
            ? normalizedPath
            : Path.GetDirectoryName(normalizedPath);
        if (string.IsNullOrEmpty(dir)) return null;
        var trimmed = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var volumeRoot = Path.GetPathRoot(trimmed)?.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(trimmed) ||
            string.Equals(trimmed, volumeRoot, StringComparison.OrdinalIgnoreCase))
            return null;
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.IsNullOrEmpty(userProfile) &&
            FileRootsGuard.IsInside(userProfile, trimmed, StringComparison.OrdinalIgnoreCase))
            return null;
        return FileRootsGuard.NormalizeRoot(trimmed) == trimmed ? trimmed : null;
    }

    public static bool IsCurrentSuggestedRoot(BuddyFileConsentRequest request) =>
        request.SuggestedRoot != null && NormalizeCandidate(request.RequestedPath ?? request.Path) == request.Path &&
        SuggestRoot(request.Path, request.IsDirectoryOperand) == request.SuggestedRoot;

}
