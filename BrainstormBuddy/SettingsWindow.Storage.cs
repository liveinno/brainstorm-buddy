using System.IO;
using System.Windows;
using BrainstormBuddy.Services;

namespace BrainstormBuddy;

/// <summary>
/// Вкладка «Хранилище» (StorageTab): аудит занятого места профиля данных через
/// <see cref="StorageAuditService"/> и безопасная очистка. Тексты — через
/// <see cref="Stor"/>: берём ключи L_Stor_* из ресурсов (доезжают отдельно),
/// пока их нет — встроенный RU-фолбэк (окно работает без новых ресурсов).
/// </summary>
public partial class SettingsWindow
{
    private bool _storageLoaded;
    private bool _storageBusy;
    private StorageAuditResult? _storageAudit;

    /// <summary>Локализованная строка: ресурс есть → ресурс, иначе RU-фолбэк.</summary>
    private string Stor(string key, string fallback)
        => TryFindResource(key) as string ?? fallback;

    /// <summary>Инициализация вкладки: подписи + ленивое сканирование при первом открытии.</summary>
    private void InitializeStorageTab()
    {
        StorageTab.Header = Stor("L_Tab_Storage", "Хранилище");
        StorageTitleText.Text = Stor("L_SetPt_Storage", "Хранилище");
        StorageSummaryText.Text = Stor("L_Stor_Summary",
            "Сюда Buddy сохраняет входящие файлы и голосовые из Telegram, вложения чата, " +
            "транскрипты встреч, логи, скриншоты, модели и резервные копии.");
        StorageTotalText.Text = Stor("L_Stor_Scanning", "Сканирую хранилище…");
        StorageRefreshBtnText.Text = Stor("L_Stor_Refresh", "Обновить");
        StorageOpenDataDirBtnText.Text = Stor("L_Stor_OpenDataDir", "Открыть папку данных");
        StorageCleanAllBtnText.Text = Stor("L_Stor_CleanAll", "Очистить всё безопасное");
        StorageStatusText.Text = "";

        // TabItem не имеет Selected/Unselected — слушаем SelectionChanged родителя.
        SettingsTabs.SelectionChanged += (_, _) =>
        {
            if (StorageTab.IsSelected && !_storageLoaded)
            {
                _storageLoaded = true;
                _ = RefreshStorageAuditAsync();
            }
        };
    }

    private StorageAuditService NewStorageAudit()
        => new(App.Current.AppDataDir, App.Current.DefaultExportDir);

    /// <summary>Полное сканирование (в фоновом потоке) + перерисовка карточек.</summary>
    private async System.Threading.Tasks.Task RefreshStorageAuditAsync()
    {
        if (_storageBusy) return;
        _storageBusy = true;
        StorageRefreshBtn.IsEnabled = false;
        StorageStatusText.Text = Stor("L_Stor_Scanning", "Сканирую хранилище…");
        try
        {
            var audit = await System.Threading.Tasks.Task.Run(() => NewStorageAudit().Audit());
            _storageAudit = audit;
            StorageTotalText.Text = string.Format(
                Stor("L_Stor_TotalFmt", "Всего занято: {0} (очищаемые: {1} · защищённые: {2})"),
                FmtSize(audit.TotalBytes), FmtSize(audit.CleanableBytes), FmtSize(audit.ProtectedBytes));
            StorageCategoriesPanel.ItemsSource = audit.Categories
                .Where(c => c.Exists)
                .Select(ToVm)
                .ToList();
            StorageStatusText.Text = audit.Categories.Count == 0
                ? Stor("L_Stor_Empty", "Папка данных пуста или недоступна.")
                : "";
        }
        catch (Exception ex)
        {
            StorageStatusText.Text = string.Format(Stor("L_Stor_ErrorFmt", "Ошибка: {0}"), ex.Message);
        }
        finally
        {
            _storageBusy = false;
            StorageRefreshBtn.IsEnabled = true;
        }
    }

    private sealed record StorageCategoryVm(
        StorageCategory Category, string Title, string Description,
        string Path, string SizeLine, Visibility ShowClean, Visibility ShowProtected,
        string ProtectedText, string OpenFolderText, string CleanText);

    private StorageCategoryVm ToVm(StorageCategory c)
    {
        var (title, desc) = c.Id switch
        {
            "telegram-media" => ("Входящие файлы и голосовые из Telegram",
                "Медиа, присланные боту (фото, документы, голосовые) — сохраняются, чтобы агент мог вернуться к ним и сослаться в памяти."),
            "attachments" => ("Вложения чата",
                "Прикреплённые к чату документы и их разметка — источник фактов памяти."),
            "meetings" => ("История встреч",
                "Транскрипты и журналы встреч (jsonl) — основа саммари и поиска."),
            "logs" => ("Логи", "Технические логи приложения и ошибок."),
            "shots" => ("Скриншоты и OCR", "Захваты экрана инструментом capture_screen и OCR-артефакты."),
            "memory-db" => ("Память (memory.db)",
                "Долговременная память фактов — защищена от очистки."),
            "models" => ("Локальные AI-модели",
                "STT/TTS/E5-модели для офлайн-работы — защищены (удаление сломает офлайн-режим)."),
            "export" => ("Экспорт и бэкапы",
                "Support-бандлы и резервные копии в «Документы\\BrainstormBuddy»."),
            "other" => ("Прочие данные",
                "Остальные файлы профиля данных (кэш, временные и служебные файлы)."),
            _ => (c.Id, "")
        };
        var size = string.Format(Stor("L_Stor_FilesFmt", "файлов: {0} · {1}"),
            c.FileCount, FmtSize(c.TotalBytes));
        return new StorageCategoryVm(
            c, title, desc, c.Path, size,
            c.CanClean ? Visibility.Visible : Visibility.Collapsed,
            c.CanClean ? Visibility.Collapsed : Visibility.Visible,
            Stor("L_Stor_Protected", "Защищено"),
            Stor("L_Stor_OpenFolder", "Открыть папку"),
            Stor("L_Stor_Clean", "Очистить"));
    }

    private void OnStorageRefresh(object sender, RoutedEventArgs e)
        => _ = RefreshStorageAuditAsync();

    private void OnStorageOpenDataDir(object sender, RoutedEventArgs e)
        => OpenInExplorer(App.Current.AppDataDir, isFile: false);

    private void OnStorageOpenFolder(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string path && path.Length > 0)
            OpenInExplorer(path, isFile: File.Exists(path));
    }

    private static void OpenInExplorer(string path, bool isFile)
    {
        try
        {
            // Файл → выделяем его в проводнике; папка → открываем.
            var args = isFile ? $"/select,\"{path}\"" : $"\"{path}\"";
            var target = isFile ? Path.GetDirectoryName(path) : path;
            System.Diagnostics.Process.Start("explorer.exe",
                isFile ? args : $"\"{target}\"");
        }
        catch (Exception ex)
        {
            App.Current.Logger.Warn($"Storage: explorer open failed: {ex.Message}", "UI");
        }
    }

    private void OnStorageCleanCategory(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not StorageCategoryVm vm) return;
        var c = vm.Category;
        var confirm = AppMessageBox.Show(this,
            string.Format(Stor("L_Stor_CleanCatConfirmFmt",
                    "Удалить «{0}»?\n\nПуть: {1}\nФайлов: {2} · освободится {3}.\nЗащищённые данные не трогаются."),
                vm.Title, c.Path, c.FileCount, FmtSize(c.CleanableBytes)),
            Stor("L_Stor_CleanConfirmTitle", "Очистка хранилища"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;
        var res = NewStorageAudit().Clean(c);
        ReportCleanResult(res);
        _ = RefreshStorageAuditAsync();
    }

    private void OnStorageCleanAll(object sender, RoutedEventArgs e)
    {
        var audit = _storageAudit;
        if (audit == null) { _ = RefreshStorageAuditAsync(); return; }
        var cleanable = audit.Categories.Where(c => c.CanClean && c.CleanableBytes > 0).ToList();
        if (cleanable.Count == 0)
        {
            AppMessageBox.Show(this,
                Stor("L_Stor_NothingToClean", "Нечего чистить — всё защищено или пусто."),
                Stor("L_Stor_CleanConfirmTitle", "Очистка хранилища"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var names = string.Join(", ", cleanable.Select(c => ToVm(c).Title));
        var files = cleanable.Sum(c => c.FileCount);
        var confirm = AppMessageBox.Show(this,
            string.Format(Stor("L_Stor_CleanAllConfirmFmt",
                    "Удалить все очищаемые данные?\n\nКатегории: {0}\nФайлов: {1} · освободится {2}.\n\nСохранятся: config.json, memory.db, модели, встречи и вложения."),
                names, files, FmtSize(audit.CleanableBytes)),
            Stor("L_Stor_CleanConfirmTitle", "Очистка хранилища"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;
        var res = NewStorageAudit().CleanAll(audit);
        ReportCleanResult(res);
        _ = RefreshStorageAuditAsync();
    }

    private void ReportCleanResult(StorageCleanResult res)
    {
        var skipped = res.Skipped > 0
            ? string.Format(Stor("L_Stor_SkippedFmt", " · пропущено занятых: {0}"), res.Skipped)
            : "";
        StorageStatusText.Text = string.Format(
            Stor("L_Stor_CleanDoneFmt", "Готово: удалено файлов {0}, освобождено {1}.{2}"),
            res.DeletedFiles, FmtSize(res.FreedBytes), skipped);
    }

    /// <summary>Компактный размер («812 КБ» / «3.4 МБ» / «1.2 ГБ»).</summary>
    private static string FmtSize(long bytes)
        => bytes switch
        {
            >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} ГБ",
            >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} МБ",
            >= 1L << 10 => $"{bytes / (double)(1L << 10):0.#} КБ",
            _ => $"{bytes} Б"
        };
}
