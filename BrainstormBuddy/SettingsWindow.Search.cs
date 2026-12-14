using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace BrainstormBuddy;

public partial class SettingsWindow
{
    // Дебаунс ввода: результат пересчитывается после паузы в печати, а не на каждый
    // символ — список не пересобирается и не дёргает layout под каждым нажатием.
    private DispatcherTimer? _settingsSearchDebounce;
    private int _settingsNavigationGeneration;


    public sealed class SettingsSearchResult
    {
        internal SettingsSearchResult(SettingsCatalogEntry entry, string title, string section, string description)
        {
            Entry = entry;
            Title = title;
            Section = section;
            Description = description;
        }

        internal SettingsCatalogEntry Entry { get; }
        public string Title { get; }
        public string Section { get; }
        public string Description { get; }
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
        if (result != null) RevealSetting(result.Entry);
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

    private void ShowSettingsNavigationNotice(string resourceKey)
    {
        SettingsSearchEmptyText.SetResourceReference(TextBlock.TextProperty, resourceKey);
        SettingsSearchEmptyText.Visibility = Visibility.Visible;
        SettingsSearchResultsList.Visibility = Visibility.Collapsed;
        SettingsSearchResultsPanel.Visibility = Visibility.Visible;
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
        var query = SettingsSearchBox.Text?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            ClearSettingsSearchResults();
            return;
        }

        var results = SettingsCatalog.Search(query, SearchResourceText)
            .Select(hit =>
            {
                var entry = hit.Entry;
                return new SettingsSearchResult(entry,
                    SearchResourceText(entry.TitleKey) ?? entry.TitleKey,
                    SearchResourceText(entry.SectionKey) ?? entry.SectionKey,
                    SearchResourceText(entry.DescriptionKey) ?? entry.DescriptionKey);
            }).ToArray();
        // 2.77.0 (IMG 7): «резиновая» высота — список растёт по контенту, потолок
        // привязан к высоте окна (70%, не меньше 240 и не больше 520 DIP):
        // при 1-6 результатах пустой зоны и скролла нет, скролл — только у
        // длинной выдачи. Раньше жёсткие 210 DIP резали уже 4-5 строк.
        SettingsSearchResultsList.MaxHeight = Math.Clamp(ActualHeight * 0.7, 240, 520);
        SettingsSearchResultsList.ItemsSource = results;
        SettingsSearchEmptyText.SetResourceReference(TextBlock.TextProperty, "L_SetSearch_NoResults");
        SettingsSearchResultsPanel.Visibility = Visibility.Visible;
        SettingsSearchResultsList.Visibility = results.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SettingsSearchEmptyText.Visibility = results.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
    }


    private string? SearchResourceText(string key) => TryFindResource(key) as string;
}
