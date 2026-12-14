using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BrainstormBuddy.Core.Backup;

/// <summary>
/// Отложенное восстановление профиля при следующем запуске приложения.
///
/// Зачем: RestoreAsync не может заменить профиль, пока приложение держит
/// открытыми stores/writers. UI планирует восстановление маркером
/// %LOCALAPPDATA%\BrainstormBuddy\pending-restore.json (НЕ внутри профиля —
/// иначе маркер уехал бы вместе со старым каталогом при swap). При старте,
/// ДО открытия хранилищ, App читает маркер, вызывает
/// PortableArchive.RestoreAsync(StoresClosed: true — ещё ничего не открыто)
/// и удаляет маркер. Ошибка применения оставляет маркер на месте, чтобы
/// показать пользователю причину и не зациклиться.
///
/// Путь маркера можно переназначить переменной окружения
/// BUDDY_DEFERRED_RESTORE_MARKER — для изолированных прогонов/тестов, чтобы
/// синтетический маркер не попал в реальный %LOCALAPPDATA%.
///
/// Пароль архива хранится DPAPI-блобом (CurrentUser): маркер живёт один
/// перезапуск и доступен только этой учётной записи. Plaintext-пароль на
/// диск не падает.
/// </summary>
public static class DeferredProfileRestore
{
    /// <summary>Содержимое маркера отложенного восстановления.</summary>
    public sealed record PendingRestore(
        [property: JsonPropertyName("archivePath")] string ArchivePath,
        [property: JsonPropertyName("destination")] string Destination,
        [property: JsonPropertyName("protectedPassword")] string ProtectedPassword,
        [property: JsonPropertyName("createdUtc")] DateTime CreatedUtc);

    /// <summary>Фиксированный путь маркера (вне каталога профиля).</summary>
    public static string MarkerPath()
    {
        // Изоляция для тестов/харнесса: реальный маркер приложения не трогаем.
        var over = Environment.GetEnvironmentVariable("BUDDY_DEFERRED_RESTORE_MARKER");
        if (!string.IsNullOrWhiteSpace(over))
            return Path.GetFullPath(over);
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BrainstormBuddy", "pending-restore.json");
    }

    /// <summary>
    /// Планирует восстановление при следующем запуске. Перезаписывает
    /// предыдущий маркер атомарно (temp + move). Пароль DPAPI-шифруется.
    /// Маркер обязан лежать ВНЕ destination: при swap профиля каталог
    /// назначения переименовывается, и маркер внутри него уехал бы в
    /// резервную копию до чтения — восстановление никогда бы не применилось.
    /// </summary>
    public static void Schedule(string archivePath, string destinationProfile, string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationProfile);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        var path = MarkerPath();
        var dest = Path.GetFullPath(destinationProfile)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var markerDir = Path.GetFullPath(Path.GetDirectoryName(path)!);
        if (string.Equals(markerDir, dest, StringComparison.OrdinalIgnoreCase) ||
            markerDir.StartsWith(dest + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new PortableArchiveException(
                "Отложенное восстановление невозможно: маркер оказался бы внутри " +
                "заменяемого профиля и был бы убран вместе с ним.",
                ArchiveFailureKind.InvalidFormat);
        }
        Directory.CreateDirectory(markerDir);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(
                "Отложенное восстановление требует DPAPI (Windows).");
        var marker = new PendingRestore(
            Path.GetFullPath(archivePath), Path.GetFullPath(destinationProfile),
            Convert.ToBase64String(ProtectedData.Protect(
                System.Text.Encoding.UTF8.GetBytes(password), null,
                DataProtectionScope.CurrentUser)),
            DateTime.UtcNow);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(marker));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Читает ожидающий маркер и расшифровывает пароль. null — маркера нет,
    /// он битый или DPAPI не сработал (вызывающий решает: удалить или
    /// сообщить). Битый маркер здесь же снимается, чтобы не блокировать запуск.
    /// </summary>
    public static (string ArchivePath, string Destination, string Password)? TryTake()
    {
        var path = MarkerPath();
        if (!File.Exists(path)) return null;
        PendingRestore? m = null;
        try
        {
            m = JsonSerializer.Deserialize<PendingRestore>(File.ReadAllText(path));
        }
        catch { }
        if (m == null || string.IsNullOrWhiteSpace(m.ArchivePath) ||
            string.IsNullOrWhiteSpace(m.Destination) ||
            string.IsNullOrWhiteSpace(m.ProtectedPassword))
        {
            Clear();
            return null;
        }
        try
        {
            if (!OperatingSystem.IsWindows()) { Clear(); return null; }
            var password = System.Text.Encoding.UTF8.GetString(
                ProtectedData.Unprotect(Convert.FromBase64String(m.ProtectedPassword),
                    null, DataProtectionScope.CurrentUser));
            return (m.ArchivePath, m.Destination, password);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // Чужая учётная запись, повреждённый блоб или битый base64 —
            // маркер бесполезен: снимаем, чтобы не блокировать запуск.
            Clear();
            return null;
        }
    }

    /// <summary>
    /// <see cref="TryTake"/> с проверкой цели: маркер применяется только если
    /// его destination совпадает с текущим профилем приложения
    /// (<paramref name="expectedProfile"/>). Чужой маркер (например, маркер
    /// тестового профиля BUDDY_DATA_DIR, оставшийся в общем каталоге)
    /// НЕ снимается и не применяется: возвращается null, вызывающий логирует
    /// и продолжает обычный запуск — профиль не трогаем.
    /// </summary>
    public static (string ArchivePath, string Destination, string Password)? TryTakeForProfile(
        string expectedProfile)
    {
        var pending = TryTake();
        if (pending == null) return null;
        var expected = Path.GetFullPath(expectedProfile)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var actual = Path.GetFullPath(pending.Value.Destination)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)
            ? pending
            : null;
    }

    /// <summary>Удаляет маркер (после успешного применения или отказа).</summary>
    public static void Clear()
    {
        try { File.Delete(MarkerPath()); } catch { }
    }

    /// <summary>Есть ли запланированное восстановление (без расшифровки).</summary>
    public static bool IsPending => File.Exists(MarkerPath());

    /// <summary>
    /// Launch the same application, inheriting its profile. The child waits before acquiring the singleton.
    /// <paramref name="destinationProfile"/> — каталог, который заменит восстановление:
    /// образ процесса или рабочий каталог внутри него блокируют переименование
    /// (Windows: «Access to the path … is denied»), поэтому сторож запускается
    /// из каталога установки, а не копией внутри профиля.
    /// </summary>
    public static bool SpawnRestartWatchdog(
        string? executablePath = null, Action<string>? log = null,
        string? destinationProfile = null)
    {
        try
        {
            var psi = BuildWatchdogStartInfo(executablePath, destinationProfile);
            if (psi == null) return false;
            log?.Invoke($"Restart watchdog: {psi.FileName} (cwd: {psi.WorkingDirectory})");
            using var child = Process.Start(psi);
            return child != null;
        }
        catch (Exception ex)
        {
            log?.Invoke("Restart watchdog spawn failed: " + ex.Message);
            return false;
        }
    }

    internal static ProcessStartInfo? BuildWatchdogStartInfo(
        string? executablePath = null, string? destinationProfile = null)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var plan = PlanWatchdogLaunch(executablePath, destinationProfile);
        if (plan == null) return null;
        using var parent = Process.GetCurrentProcess();
        var psi = new ProcessStartInfo(plan.Value.Exe)
        { UseShellExecute = false, WorkingDirectory = plan.Value.WorkingDir };
        // Восстановление применяет только оригинальный exe: если включён
        // стелс-режим, сторож не должен перезапускаться копией
        // stealth\<alias>.exe внутри профиля — её образ снова залочит
        // переименование. BUDDY_STEALTH=1 (см. StealthModeService.GuardEnvVar)
        // гасит relaunch-цикл; BUDDY_INSTALL_DIR — каталог установки.
        psi.Environment["BUDDY_STEALTH"] = "1";
        if (!psi.Environment.TryGetValue("BUDDY_INSTALL_DIR", out var existingInstallDir)
            || string.IsNullOrWhiteSpace(existingInstallDir))
            psi.Environment["BUDDY_INSTALL_DIR"] = Path.GetDirectoryName(plan.Value.Exe);
        psi.ArgumentList.Add(ResumeArgument);
        psi.ArgumentList.Add(parent.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add(parent.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return psi;
    }

    /// <summary>
    /// Точка запуска сторожа: exe и его рабочий каталог. Если образ процесса
    /// лежит внутри заменяемого профиля (стелс-копия stealth\&lt;alias&gt;.exe),
    /// его файл нельзя переименовать вместе с каталогом — сторож берёт
    /// оригинальный BrainstormBuddy.exe из BUDDY_INSTALL_DIR. Если оригинал
    /// недоступен, сторож не запускается из заменяемого профиля.
    /// </summary>
    internal static (string Exe, string WorkingDir)? PlanWatchdogLaunch(
        string? executablePath, string? destinationProfile)
    {
        var exe = !string.IsNullOrWhiteSpace(executablePath)
            ? Path.GetFullPath(executablePath)
            : Environment.ProcessPath;
        var dest = !string.IsNullOrWhiteSpace(destinationProfile)
            ? Path.GetFullPath(destinationProfile)
            : null;

        if (exe != null && dest != null &&
            PortableArchiveScanner.IsAtOrUnderDirectory(exe, dest))
        {
            var installDir = Environment.GetEnvironmentVariable("BUDDY_INSTALL_DIR");
            if (!string.IsNullOrWhiteSpace(installDir))
            {
                var original = Path.Combine(Path.GetFullPath(installDir), "BrainstormBuddy.exe");
                if (File.Exists(original)) exe = original;
            }
            if (PortableArchiveScanner.IsAtOrUnderDirectory(exe, dest)) return null;
        }
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return null;

        var workDir = Path.GetDirectoryName(Path.GetFullPath(exe))!;
        return (exe, workDir);
    }

    internal const string ResumeArgument = "--resume-profile-restore";
    public static bool WaitForRestoreParent(string[] args)
    {
        if (args.Length == 0 || args[0] != ResumeArgument) return true;
        if (args.Length != 3 || !int.TryParse(args[1], out var pid) || pid <= 0 ||
            !long.TryParse(args[2], out var started) || pid == Environment.ProcessId) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited || process.StartTime.ToUniversalTime().Ticks != started || process.WaitForExit(90_000);
        }
        catch (ArgumentException) { return true; } // Parent exited before the child started.
        catch (InvalidOperationException) { return true; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
