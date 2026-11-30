using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace BrainstormBuddy;

public partial class SettingsWindow
{
    private readonly List<SettingsSearchEntry> _settingsSearchEntries = new();
    private bool _settingsSearchEntriesInitialized;
    // Дебаунс ввода: результат пересчитывается после паузы в печати, а не на каждый
    // символ — список не пересобирается и не дёргает layout под каждым нажатием.
    private DispatcherTimer? _settingsSearchDebounce;

    /// <summary>
    /// Static, safe catalog of settings. It deliberately contains labels and aliases only;
    /// never read bound values (in particular API keys, URLs, model names, or user prompts).
    /// </summary>
    internal sealed class SettingsSearchEntry
    {
        public SettingsSearchEntry(
            string titleKey,
            string sectionKey,
            string descriptionKey,
            Func<FrameworkElement?> target,
            params string[] aliases)
        {
            TitleKey = titleKey;
            SectionKey = sectionKey;
            DescriptionKey = descriptionKey;
            Target = target;
            Aliases = aliases;
        }

        public string TitleKey { get; }
        public string SectionKey { get; }
        public string DescriptionKey { get; }
        public Func<FrameworkElement?> Target { get; }
        public IReadOnlyList<string> Aliases { get; }
    }

    public sealed class SettingsSearchResult
    {
        internal SettingsSearchResult(SettingsSearchEntry entry, string title, string section, string description)
        {
            Entry = entry;
            Title = title;
            Section = section;
            Description = description;
        }

        private SettingsSearchEntry Entry { get; }
        public string Title { get; }
        public string Section { get; }
        public string Description { get; }

        internal FrameworkElement? ResolveTarget() => Entry.Target();
    }

    private void EnsureSettingsSearchEntries()
    {
        if (_settingsSearchEntriesInitialized) return;
        _settingsSearchEntriesInitialized = true;

        // bb059: единый источник — SettingsCatalog.All (те же записи, что видят
        // агентские инструменты settings_search/settings_open и deeplink'и
        // buddy://settings/<id>). Контрол резолвится по x:Name при клике —
        // содержимое вкладок может отсутствовать в визуальном дереве до их выбора.
        foreach (var e in SettingsCatalog.All)
        {
            var name = e.ControlName;
            AddSettingsSearchEntry(e.TitleKey, e.SectionKey, e.DescriptionKey,
                () => FindNamedSettingsElement(name), [e.Id, name, .. e.Aliases]);
        }
        // The archive/transfer page is added by the data-portability change. Keep its
        // registration optional: absent names are skipped, so this catalog never creates
        // a fake button or assumes a backup UI that is not present yet.
        RegisterOptionalSettingsSearchEntries();
    }

    private void AddSettingsSearchEntry(
        string titleKey,
        string sectionKey,
        string descriptionKey,
        Func<FrameworkElement?> target,
        params string[] aliases)
    {
        _settingsSearchEntries.Add(new SettingsSearchEntry(titleKey, sectionKey, descriptionKey, target, aliases));
    }

    private FrameworkElement? FindNamedSettingsElement(string name)
    {
        try
        {
            return FindName(name) as FrameworkElement;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Optional extension point for the later backup/transfer page. All candidates are
    /// resolved by name at runtime; entries are omitted until an actual control exists.
    /// </summary>
    private void RegisterOptionalSettingsSearchEntries()
    {
        RegisterOptionalSettingsSearchEntry("BackupSection", "L_SetSearch_BackupTitle", "L_SetSearch_BackupSection", "L_SetSearch_BackupDescription",
            "бэкап", "backup", "резервная копия", "резерв", "перенос", "transfer", "archive", "архив");
        RegisterOptionalSettingsSearchEntry("BackupCreateBtn", "L_SetSearch_BackupCreate", "L_SetSearch_BackupSection", "L_SetSearch_BackupDescription",
            "бэкап", "backup", "создать резервную копию", "create backup", "экспорт", "export");
        RegisterOptionalSettingsSearchEntry("CreateBackupBtn", "L_SetSearch_BackupCreate", "L_SetSearch_BackupSection", "L_SetSearch_BackupDescription",
            "бэкап", "backup", "создать резервную копию", "create backup", "экспорт", "export");
        RegisterOptionalSettingsSearchEntry("BackupRestoreBtn", "L_SetSearch_BackupRestore", "L_SetSearch_BackupSection", "L_SetSearch_BackupDescription",
            "бэкап", "backup", "восстановить", "restore", "импорт", "import", "архив");
        RegisterOptionalSettingsSearchEntry("RestoreBackupBtn", "L_SetSearch_BackupRestore", "L_SetSearch_BackupSection", "L_SetSearch_BackupDescription",
            "бэкап", "backup", "восстановить", "restore", "импорт", "import", "архив");
    }

    private void RegisterOptionalSettingsSearchEntry(
        string controlName,
        string titleKey,
        string sectionKey,
        string descriptionKey,
        params string[] aliases)
    {
        var target = FindNamedSettingsElement(controlName);
        if (target != null)
            AddSettingsSearchEntry(titleKey, sectionKey, descriptionKey, () => target, aliases);
    }

    private DispatcherTimer SearchDebounceTimer
    {
        get
        {
            _settingsSearchDebounce ??= CreateSearchDebounceTimer();
            return _settingsSearchDebounce;
        }
    }

    private DispatcherTimer CreateSearchDebounceTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (s, e) =>
        {
            timer.Stop();
            RunSettingsSearch();
        };
        return timer;
    }

    private void OnSettingsSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        EnsureSettingsSearchEntries();
        var query = SettingsSearchBox.Text?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            // Пустой запрос сворачивает выдачу сразу, без ожидания дебаунса.
            _settingsSearchDebounce?.Stop();
            ClearSettingsSearchResults();
            return;
        }

        SearchDebounceTimer.Stop();
        SearchDebounceTimer.Start();
    }

    /// <summary>Клавиатура в поле поиска: Down — в выдачу, Enter — перейти к
    /// выбранному/первому результату, Escape — закрыть поиск.</summary>
    private void OnSettingsSearchBoxPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        bool hasResults = SettingsSearchResultsList.Visibility == Visibility.Visible
                          && SettingsSearchResultsList.Items.Count > 0;
        switch (e.Key)
        {
            case Key.Down when hasResults:
                if (SettingsSearchResultsList.SelectedIndex < 0)
                    SettingsSearchResultsList.SelectedIndex = 0;
                Keyboard.Focus(SettingsSearchResultsList);
                e.Handled = true;
                break;
            case Key.Enter when hasResults:
                ActivateSettingsSearchResult(
                    SettingsSearchResultsList.SelectedItem as SettingsSearchResult
                    ?? SettingsSearchResultsList.Items.OfType<SettingsSearchResult>().FirstOrDefault());
                e.Handled = true;
                break;
            case Key.Escape:
                CloseSettingsSearch();
                e.Handled = true;
                break;
        }
    }

    /// <summary>Клик мышью — единственный «мышиный» способ активации. Намеренно не
    /// SelectionChanged: стрелки по списку только ходят по пунктам, а переход к
    /// настройке выполняют клик и Enter. Иначе клавиатурный просмотр выдачи
    /// переключал бы вкладки под пользователем.</summary>
    private void OnSettingsSearchResultClick(object sender, MouseButtonEventArgs e)
    {
        // MouseLeftButtonUp приходит до SelectionChanged в некоторых шаблонах:
        // SelectedItem ещё указывает на прошлую строку. Берём DataContext именно
        // нажатого контейнера, а не «текущее выделение».
        var container = ItemsControl.ContainerFromElement(
            SettingsSearchResultsList, e.OriginalSource as DependencyObject) as ListBoxItem;
        if (container?.DataContext is not SettingsSearchResult result) return;
        ActivateSettingsSearchResult(result);
    }

    /// <summary>Enter на выбранном пункте выдачи переходит к настройке;
    /// Escape возвращает фокус в поле и закрывает поиск.</summary>
    private void OnSettingsSearchResultsKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                ActivateSettingsSearchResult(SettingsSearchResultsList.SelectedItem as SettingsSearchResult);
                e.Handled = true;
                break;
            case Key.Escape:
                CloseSettingsSearch();
                SettingsSearchBox.Focus();
                e.Handled = true;
                break;
        }
    }

    private void ActivateSettingsSearchResult(SettingsSearchResult? result)
    {
        var target = result?.ResolveTarget();
        if (target == null) return;

        // Закрываем выдачу до прокрутки, чтобы она не перекрывала целевое поле.
        ClearSettingsSearchResults();
        RevealSetting(target);
    }

    private void OnSettingsSearchClose(object sender, RoutedEventArgs e) => CloseSettingsSearch();

    private void CloseSettingsSearch()
    {
        // Очищается только поисковый UI — привязанные редакторы не трогаем,
        // несохранённые правки настроек остаются на месте.
        _settingsSearchDebounce?.Stop();
        SettingsSearchBox.Clear();
        ClearSettingsSearchResults();
    }

    private void ClearSettingsSearchResults()
    {
        SettingsSearchResultsList.ItemsSource = null;
        SettingsSearchResultsPanel.Visibility = Visibility.Collapsed;
        SettingsSearchEmptyText.Visibility = Visibility.Collapsed;
    }

    /// <summary>Смена языка: пересчитать подписи выдачи немедленно (не через
    /// дебаунс), чтобы уже открытый список показал новый язык.</summary>
    private void RefreshSettingsSearchResults()
    {
        _settingsSearchDebounce?.Stop();
        if (SettingsSearchBox.Text?.Length > 0)
            RunSettingsSearch();
    }

    private void RunSettingsSearch()
    {
        EnsureSettingsSearchEntries();
        var query = SettingsSearchBox.Text?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            ClearSettingsSearchResults();
            return;
        }

        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeSearchText)
            .Where(static term => term.Length > 0)
            .ToArray();
        var results = new List<(SettingsSearchResult Result, int Score)>();
        foreach (var entry in _settingsSearchEntries)
        {
            var title = SearchResourceText(entry.TitleKey);
            var section = SearchResourceText(entry.SectionKey);
            var description = SearchResourceText(entry.DescriptionKey);
            var aliases = NormalizeSearchText(string.Join(" ", entry.Aliases));
            var haystack = NormalizeSearchText(string.Join(" ", title, section, description, aliases));
            if (terms.All(haystack.Contains))
            {
                var score = terms.All(aliases.Contains) ? 0
                    : terms.All(NormalizeSearchText(title).Contains) ? 1 : 2;
                results.Add((new SettingsSearchResult(entry, title, section, description), score));
            }
        }

        SettingsSearchResultsList.ItemsSource = results.OrderBy(r => r.Score).Select(r => r.Result).ToList();
        SettingsSearchResultsPanel.Visibility = Visibility.Visible;
        SettingsSearchResultsList.Visibility = results.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SettingsSearchEmptyText.Visibility = results.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    }


    private string SearchResourceText(string key)
    {
        try
        {
            var value = TryFindResource(key);
            return value as string ?? value?.ToString() ?? key;
        }
        catch
        {
            return key;
        }
    }

    private static string NormalizeSearchText(string value)
        => value.Trim().ToUpperInvariant();
}
