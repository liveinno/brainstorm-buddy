using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Data;
using System.Windows.Media;
using System.Text.Json.Nodes;
using BrainstormBuddy.Core.Attachments;
using BrainstormBuddy.Memory;
using BrainstormBuddy.Memory.Spaces;
using BrainstormBuddy.Tools;
using BrainstormBuddy.Services;
using BrainstormBuddy.Transcription;
using BrainstormBuddy.Ai;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using TextBox = System.Windows.Controls.TextBox;
using ToggleButton = System.Windows.Controls.Primitives.ToggleButton;

namespace BrainstormBuddy;

/// <summary>
/// Memory Center (спека §4.5): отдельное окно просмотра и правки долговременной памяти.
/// Стор приходит снаружи через <see cref="Initialize"/> — окно НЕ владеет стором и не dispose'ит его.
/// Все обращения к стору на UI-потоке (методы синхронные, lock внутри SqliteMemoryStore).
/// </summary>
public partial class MemoryCenterWindow : Window
{
    private const string LogCategory = "Memory";

    private IMemoryStore? _store;
    private LoggingService? _log;
    private readonly DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };

    private readonly ObservableCollection<FactRow> _facts = new();
    private readonly ObservableCollection<FactRow> _history = new();
    private readonly ObservableCollection<MeetingRow> _meetings = new();
    private readonly ObservableCollection<ProjectRow> _projects = new();
    private readonly ObservableCollection<MemoryPerson> _people = new();
    private readonly ObservableCollection<JobRow> _jobs = new();
    /// <summary>Последний fact-job (извлечение фактов из вложения) для карточки на вкладке «Задачи».</summary>
    private FactJob? _factJob;

    private Dictionary<long, string> _projectNames = new();
    private Dictionary<long, string> _personNames = new();
    private Dictionary<long, string> _meetingTitles = new();
    private long? _activeProjectId;

    private MemoryProject _editingProject = new();
    /// <summary>Режим «создание проекта» (волна 05): редактор виден при SelectedItem==null; в базу не пишется.</summary>
    private bool _creatingProject;
    private MemoryPerson _editingPerson = new();
    /// <summary>BB-083: снимок карточек пространств (Kind/IsIsolated/LastActivityUtc) — бейджи и сортировка.</summary>
    private Dictionary<long, MemoryProject> _projectInfos = new();
    /// <summary>BB-083: привязанные к редактируемому пространству люди (ItemsSource чипов).</summary>
    private readonly ObservableCollection<MemoryPerson> _linkedPeople = new();
    /// <summary>Подавление реакции комбо на программную смену выделения.</summary>
    private bool _suppressComboEvents;
    /// <summary>«Авто-разложить всю память» уже бежит — блокируем повторный клик.</summary>
    private bool _autoOrganizing;
    /// <summary>Локализованный текст статус-бара на время авто-разложения (для сравнения в finally).</summary>
    private string _autoOrgStatusText = "";
    /// <summary>Ленивый journal-sidecar стор: титулы встреч для вкладки «Встречи» (BB-060).</summary>
    private MeetingTranscriptStore? _meetingTitlesStore;

    /// <summary>
    /// Callback «открыть журнал встречи» — подключает App (W1): обычно
    /// <c>path => { App.ShowMeetingHistoryFile(path); return Task.CompletedTask; }</c>.
    /// Пока не задан, двойной клик по встрече показывает заглушку-подсказку.
    /// </summary>
    public Func<string, Task>? OpenJournal { get; set; }

    public MemoryCenterWindow()
    {
        InitializeComponent();
        FactsList.ItemsSource = _facts;
        HistoryList.ItemsSource = _history;
        MeetingsList.ItemsSource = _meetings;
        ProjectsList.ItemsSource = _projects;
        PeopleList.ItemsSource = _people;
        JobsList.ItemsSource = _jobs;
        LinkedPeopleList.ItemsSource = _linkedPeople;
        _searchDebounce.Tick += (_, _) => { _searchDebounce.Stop(); RefreshFacts(); };
        // Адаптивная панель фильтров (волна 05): SizeChanged подписан здесь — элемент существует
        // после InitializeComponent (статическая разметка), к обработчику SizeChanged XAML не привязан.
        if (FiltersPanel is { } filtersPanel)
            filtersPanel.SizeChanged += OnFiltersPanelSizeChanged;
        UpdateProjectPanelState();   // стартовое состояние правой панели: «ничего не выбрано»
        Loaded += (_, _) =>
        {
            if (App.Current is { } app) app.FactJobChanged += OnFactJobChanged;
            RefreshCurrentTab();
            RefreshFactJobCard();
        };
        Closed += (_, _) =>
        {
            if (App.Current is { } app) app.FactJobChanged -= OnFactJobChanged;
        };
    }

    private static string L(string key)
        => Application.Current?.TryFindResource(key) as string ?? key;


    /// <summary>Подключить зависимости и наполнить окно. Можно вызывать повторно (rebind).</summary>
    public void Initialize(IMemoryStore store, IMemoryRecallService? recall, LoggingService log)
    {
        _store = store;
        _log = log;
        _ = recall; // recall резервируется под будущий hybrid-поиск; сейчас поиск — SearchFts (спека §4.5)
        DbPathText.Text = store.DbPath;
        // BB-083: идемпотентный сид 6 системных сфер жизни до первого чтения списков.
        try { _store.EnsureSystemLifeAreasAsync().GetAwaiter().GetResult(); }
        catch (Exception ex) { Warn($"EnsureSystemLifeAreas failed: {ex.Message}"); }
        PopulateScenarioCombo();
        RefreshCurrentTab();
    }
    private static string Lf(string key, params object[] args)
        => string.Format(CultureInfo.CurrentUICulture, L(key), args);

    private void Warn(string msg) => _log?.Warn(msg, LogCategory);
    private void Error(string msg, Exception ex) => _log?.Error(msg, ex, LogCategory);

    private void ShowInfo(string msg) =>
        AppMessageBox.Show(this, msg, L("L_MC_Title"), MessageBoxButton.OK, MessageBoxImage.Information);

    private static T? TagEnum<T>(ComboBox box) where T : struct, Enum =>
        box.SelectedItem is ComboBoxItem { Tag: string s } && Enum.TryParse<T>(s, out var v) ? v : null;

    /// <summary>Ленивый refresh: грузим данные только видимой вкладки (как OnSettingsTabChanged).</summary>
    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, MainTabs)) return;
        RefreshCurrentTab();
    }

    private void RefreshCurrentTab()
    {
        if (_store == null)
        {
            StatusBar.Text = L("L_MC_NoStore");
            return;
        }
        if (MainTabs.SelectedItem == FactsTab) RefreshFacts();
        else if (MainTabs.SelectedItem == MeetingsTab) RefreshMeetings();
        else if (MainTabs.SelectedItem == ProjectsTab) RefreshProjects();
        else if (MainTabs.SelectedItem == PeopleTab) RefreshPeople();
        else if (MainTabs.SelectedItem == JobsTab) RefreshJobs();
        RefreshStatusBar();
    }

    private void RefreshStatusBar()
    {
        if (_store == null) return;
        try
        {
            var s = _store.GetStats();
            // §MEMORY HEALTH: помимо счётчиков GetStats — активные/устаревшие/закреплённые.
            var all = _store.ListItems(status: null, limit: int.MaxValue);
            var active = all.Count(i => i.Status == MemoryItemStatus.Active);
            var superseded = all.Count(i => i.Status == MemoryItemStatus.Superseded);
            var pinned = all.Count(i => i.Pinned);
            StatusBar.Text = Lf("L_MC_StatusBarFmt", s.Items, s.Meetings, s.PendingJobs)
                + $"  ·  {L("L_MC_Status_Active")} {active}  ·  {L("L_MC_Status_Superseded")} {superseded}"
                + $"  ·  ★ {pinned}  ·  {FormatBytes(s.DbBytes)}";
        }
        catch (Exception ex) { Error("GetStats failed", ex); }
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes / (1024.0 * 1024):F1} MB",
    };

    private void RefreshLookups()
    {
        if (_store == null) return;
        _projectNames = _store.ListProjects(includeArchived: true).ToDictionary(p => p.Id, p => p.Name);
        _personNames = _store.ListPeople().ToDictionary(p => p.Id, p => p.Name);
        _meetingTitles = _store.ListMeetings(500).ToDictionary(m => m.Id, m => m.Title);
        _activeProjectId = (Application.Current as App)?.Config?.Memory?.ActiveProjectId;
        _projectInfos = _store.ListProjects(includeArchived: true).ToDictionary(p => p.Id);
        PopulateSpaceFilter(SpaceFilter);
        PopulatePersonFilter();
    }

    private string ScopeBadge(MemoryItem it) => it.ScopeType switch
    {
        MemoryScopeType.Global => L("L_MC_Scope_Global"),
        MemoryScopeType.Project => $"{L("L_MC_Scope_Project")}: {ProjectBadge(it.ScopeId)}",
        MemoryScopeType.Person => $"{L("L_MC_Scope_Person")}: {Lookup(_personNames, it.ScopeId)}",
        MemoryScopeType.Meeting => $"{L("L_MC_Scope_Meeting")}: {Lookup(_meetingTitles, it.ScopeId)}",
        _ => it.ScopeType.ToString(),
    };

    private static string Lookup(Dictionary<long, string> map, long? id)
        => id.HasValue && map.TryGetValue(id.Value, out var n) ? n : $"#{id}";

    /// <summary>BB-083: имя пространства + маркер изоляции (NDA-замок на бейдже).</summary>
    private string ProjectBadge(long? id)
        => id.HasValue && _projectInfos.TryGetValue(id.Value, out var p) && p.IsIsolated
            ? $"{Lookup(_projectNames, id)} 🔒"
            : Lookup(_projectNames, id);

    /// <summary>BB-083: подпись пространства встречи для карточки на вкладке «Встречи».</summary>
    private string SpaceBadgeFor(MemoryMeeting m)
        => m.ProjectId is { } pid ? ProjectBadge(pid) : L("L_MCS_CommonChat");

    /// <summary>
    /// BB-083: наполняет комбо фильтра пространств: «Все» / «Общий чат» /
    /// сферы жизни (канонический порядок) / пользовательские проекты.
    /// Tag: "all" | "general" | "p:&lt;id&gt;".
    /// </summary>
    private void PopulateSpaceFilter(ComboBox box)
    {
        var prev = (box.SelectedItem as ComboBoxItem)?.Tag as string;
        _suppressComboEvents = true;
        box.Items.Clear();
        box.Items.Add(new ComboBoxItem { Content = L("L_MCS_AllSpaces"), Tag = "all" });
        box.Items.Add(new ComboBoxItem { Content = L("L_MCS_CommonChat"), Tag = "general" });
        foreach (var p in _projectInfos.Values
                     .Where(p => !p.Archived)
                     .OrderByDescending(p => p.IsSystemArea)
                     .ThenBy(p => LifeAreaOrder(p))
                     .ThenBy(p => p.Name))
        {
            var mark = p.IsIsolated ? " 🔒" : "";
            var kind = p.IsSystemArea ? L("L_MCS_AreaPrefix") : "";
            box.Items.Add(new ComboBoxItem { Content = $"{kind}{p.Name}{mark}", Tag = $"p:{p.Id}" });
        }
        var restore = box.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(i => Equals(i.Tag as string, prev));
        box.SelectedItem = restore ?? box.Items.Cast<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag as string, "all"));
        _suppressComboEvents = false;
    }

    /// <summary>Индекс имени в каноническом списке сфер; null — не сфера.</summary>
    private static int? AreaIndexOf(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        for (var i = 0; i < SystemLifeAreas.All.Count; i++)
            if (string.Equals(SystemLifeAreas.All[i], name.Trim(), StringComparison.OrdinalIgnoreCase))
                return i;
        return null;
    }

    /// <summary>Канонический порядок сферы жизни (0..5); прочее — после сфер.</summary>
    private static int LifeAreaOrder(MemoryProject p)
        => p.IsSystemArea ? AreaIndexOf(p.Name) ?? int.MaxValue : int.MaxValue;

    /// <summary>BB-059 #18: наполняет комбо людей («Все» + список людей).
    /// Tag: "all" | "&lt;personId&gt;". Выбор сохраняется при перенаполнении.</summary>
    private void PopulatePersonFilter()
    {
        if (PersonFilter == null) return;
        var prev = (PersonFilter.SelectedItem as ComboBoxItem)?.Tag as string;
        _suppressComboEvents = true;
        PersonFilter.Items.Clear();
        PersonFilter.Items.Add(new ComboBoxItem { Content = L("L_MC_Filter_All"), Tag = "all" });
        foreach (var p in _personNames.OrderBy(kv => kv.Value, StringComparer.CurrentCultureIgnoreCase))
            PersonFilter.Items.Add(new ComboBoxItem { Content = p.Value, Tag = p.Key.ToString(CultureInfo.InvariantCulture) });
        var restore = PersonFilter.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(i => Equals(i.Tag as string, prev));
        PersonFilter.SelectedItem = restore ?? PersonFilter.Items.Cast<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag as string, "all"));
        _suppressComboEvents = false;
    }

    /// <summary>Выбранный personId фильтра; null — без фильтра по человеку.</summary>
    private long? SelectedPersonFilterId()
    {
        var tag = (PersonFilter?.SelectedItem as ComboBoxItem)?.Tag as string;
        return tag is not (null or "all") && long.TryParse(tag, out var pid) ? pid : null;
    }

    private void OnPersonFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents) return;
        OnFactFilterChanged(sender, e);
    }

    /// <summary>Фильтр фактов по пространству: null — все, "general" — ScopeType.Global, иначе ScopeId.</summary>
    private bool MatchSpaceFilter(MemoryItem i)
    {
        var tag = (SpaceFilter?.SelectedItem as ComboBoxItem)?.Tag as string;
        return tag switch
        {
            null or "all" => true,
            "general" => i.ScopeType == MemoryScopeType.Global,
            _ when tag.StartsWith("p:", StringComparison.Ordinal) && long.TryParse(tag.Substring(2), out var pid)
                => i.ScopeType == MemoryScopeType.Project && i.ScopeId == pid,
            _ => true,
        };
    }

    /// <summary>Фильтр встреч по пространству (встреча знает только ProjectId).</summary>
    private bool MatchMeetingSpace(MemoryMeeting m)
    {
        var tag = (MeetingSpaceFilter?.SelectedItem as ComboBoxItem)?.Tag as string;
        return tag switch
        {
            null or "all" => true,
            "general" => m.ProjectId == null,
            _ when tag.StartsWith("p:", StringComparison.Ordinal) && long.TryParse(tag.Substring(2), out var pid)
                => m.ProjectId == pid,
            _ => true,
        };
    }

    private void OnSpaceFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents) return;
        OnFactFilterChanged(sender, e);
    }

    private void OnMeetingSpaceFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents || _store == null) return;
        RefreshMeetings();
    }

    private string MetaText(MemoryItem it)
    {
        var parts = new List<string>
        {
            it.UpdatedAtUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.CurrentUICulture),
            Lf("L_MC_ImportanceFmt", it.Importance),
        };
        if (it.SourceMeetingId is { } mid)
            parts.Add(Lf("L_MC_MeetingFmt", mid));
        if (!string.IsNullOrEmpty(it.Source) && it.Source != "extraction")
            parts.Add(it.Source);
        return string.Join(" · ", parts);
    }

    // ------------------------------------------------ Факты -------------------

    private void OnFactFilterChanged(object sender, RoutedEventArgs e)
    {
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private void OnFactsSelectionChanged(object sender, SelectionChangedEventArgs e)
        => FactDeleteSelectedBtn.IsEnabled = FactsList.SelectedItems.Count > 0;

    private void OnFactSelectAll(object sender, RoutedEventArgs e)
        => FactsList.SelectAll();

    /// <summary>
    /// Адаптивная перестройка фильтров (волна 05, порог 600 DIP по ActualWidth панели):
    /// узко — каждый фильтр на всю строку панели; широко — фиксированные 160, как в XAML.
    /// Только layout: ни стора, ни данных не трогает, выбранные значения сохраняются.
    /// </summary>
    private void OnFiltersPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (FiltersPanel is null || ScopeFilterCol is null || TypeFilterCol is null || StatusFilterCol is null || SpaceFilterCol is null)
            return;                                     // разметка могла ещё не собраться — выходим тихо
        var narrow = FiltersPanel.ActualWidth < 600;
        var width = narrow ? FiltersPanel.ActualWidth : 160;
        ScopeFilterCol.Width = width;
        TypeFilterCol.Width = width;
        StatusFilterCol.Width = width;
        SpaceFilterCol.Width = width;
    }

    // Delete в списке = тот же путь, что кнопка «Удалить выбранные».
    private void OnFactsListKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Delete && FactsList.SelectedItems.Count > 0)
        {
            OnFactDeleteSelected(sender, e);
            e.Handled = true;
        }
    }

    // Пакетное удаление фактов: без per-item окна, одно подтверждение со счётчиком.
    private void OnFactDeleteSelected(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var rows = FactsList.SelectedItems.OfType<FactRow>().ToList();
        if (rows.Count == 0) return;
        var q = Lf("L_MCA_ConfirmDeleteManyFmt", rows.Count);
        if (AppMessageBox.Show(this, q, L("L_MC_Title"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        var deleted = 0;
        foreach (var row in rows)
        {
            try { _store.HardDeleteItem(row.Item.Id); deleted++; }
            catch (Exception ex) { Error($"HardDelete item #{row.Item.Id} failed", ex); }
        }
        _log?.Info($"Memory Center: {deleted}/{rows.Count} items deleted", LogCategory);
        RefreshFacts();
        RefreshStatusBar();
    }

    private void RefreshFacts()
    {
        if (_store == null) return;
        try
        {
            RefreshLookups();
            var scope = TagEnum<MemoryScopeType>(ScopeFilter);
            var type = TagEnum<MemoryItemType>(TypeFilter);
            var status = TagEnum<MemoryItemStatus>(StatusFilter);
            var personId = SelectedPersonFilterId();
            var query = SearchBox.Text.Trim();

            List<MemoryItem> items;
            if (query.Length > 0)
            {
                items = _store.SearchFts(query, 100)
                    .Select(h => h.Item)
                    .Where(i => (!scope.HasValue || i.ScopeType == scope)
                             && (!status.HasValue || i.Status == status)
                             && (!type.HasValue || i.Type == type)
                             && (!personId.HasValue || i.PersonId == personId)
                             && MatchSpaceFilter(i))
                    .ToList();
            }
            else
            {
                // personId — ортогональный фильтр (BB-059 #18): привязанные факты
                // ищутся по колонке PersonId вне зависимости от скоупа/сферы.
                items = _store.ListItems(scope, null, status, 500, personId)
                    .Where(i => (!type.HasValue || i.Type == type) && MatchSpaceFilter(i))
                    .ToList();
            }

            _facts.Clear();
            foreach (var it in items)
                _facts.Add(new FactRow(it, L($"L_MC_Type_{it.Type}"), ScopeBadge(it), MetaText(it), TagText(it)));
            FactsEmpty.Visibility = _facts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            HistoryPanel.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) { Error("RefreshFacts failed", ex); }
    }

    /// <summary>Теги факта для строки списка («#tag  #tag2»); сбой чтения тегов не должен ломать список.</summary>
    private string TagText(MemoryItem it)
    {
        if (_store == null) return "";
        try
        {
            var tags = _store.GetTags(it.Id);
            return tags.Count > 0 ? string.Join("  ", tags.Select(t => "#" + t)) : "";
        }
        catch (Exception ex) { Warn($"GetTags({it.Id}) failed: {ex.Message}"); return ""; }
    }

    private static FactRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as FactRow;

    private void OnPinToggle(object sender, RoutedEventArgs e)
    {
        if (_store == null || RowOf(sender) is not { } row || sender is not ToggleButton tb) return;
        try
        {
            row.Item.Pinned = tb.IsChecked == true;
            _store.UpdateItem(row.Item);
        }
        catch (Exception ex) { Error($"Pin item #{row.Item.Id} failed", ex); }
    }

    private void OnFactEdit(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        row.EditText = row.Item.Content;
        row.IsEditing = true;
    }

    private void OnFactCancelEdit(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) row.IsEditing = false;
    }

    private void OnFactSave(object sender, RoutedEventArgs e)
    {
        if (_store == null || RowOf(sender) is not { } row) return;
        var content = row.EditText.Trim();
        if (content.Length == 0 || content == row.Item.Content) { row.IsEditing = false; return; }
        try
        {
            row.Item.Content = content;
            row.Item.Source = "user-edited";          // спека: ручная правка → user-edited (больший trust)
            row.Item.UpdatedAtUtc = DateTime.UtcNow;
            _store.UpdateItem(row.Item);
            row.IsEditing = false;
            RefreshFacts();
        }
        catch (Exception ex) { Error($"Edit item #{row.Item.Id} failed", ex); }
    }

    /// <summary>Ручное создание факта (manual review mode: спека «Memory items пользователь создаёт сам»).</summary>
    private void OnFactNew(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var item = PromptNewFact();
        if (item == null) return;
        try
        {
            _store.InsertItem(item);
            _log?.Info($"Item #{item.Id} created manually from Memory Center", LogCategory);
            RefreshFacts();
            RefreshStatusBar();
        }
        catch (Exception ex) { ShowError("Insert item failed", ex); }
    }

    private void OnFactDelete(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) DoDelete(row);
    }

    /// <summary>Цепочка версий: назад (кто был superseded этой версией) + вперёд по superseded_by.</summary>
    private void OnFactHistory(object sender, RoutedEventArgs e)
    {
        if (_store == null || RowOf(sender) is not { } row) return;
        try
        {
            var all = _store.ListItems(status: null, limit: 2000);
            var chain = new List<MemoryItem>();
            var seen = new HashSet<long>();
            // вперёд по цепочке замещений
            for (var cur = row.Item; cur != null && seen.Add(cur.Id);)
            {
                chain.Add(cur);
                cur = cur.SupersededById is { } nid ? all.FirstOrDefault(i => i.Id == nid) : null;
            }
            // назад: версии, которые заместила текущая цепочка
            var anchor = chain[0];
            for (var cur = all.FirstOrDefault(i => i.SupersededById == anchor.Id); cur != null && seen.Add(cur.Id);)
            {
                chain.Insert(0, cur);
                anchor = cur;
            }

            _history.Clear();
            foreach (var it in chain)
                _history.Add(new FactRow(it, L($"L_MC_Type_{it.Type}"), ScopeBadge(it), MetaText(it), TagText(it)));
            var title = row.Item.Content.Length > 60 ? row.Item.Content[..60] + "…" : row.Item.Content;
            HistoryTitle.Text = Lf("L_MC_HistoryTitle", title);
            // §6.1 (аудит 2026-10-15): пустая история — не «тихое скрытие», а
            // видимое «Изменений пока нет»: одна версия = правок не было.
            var single = _history.Count <= 1;
            HistoryEmpty.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
            HistoryList.Visibility = single ? Visibility.Collapsed : Visibility.Visible;
            HistoryPanel.Visibility = Visibility.Visible;
        }
        catch (Exception ex) { Error($"History for item #{row.Item.Id} failed", ex); }
    }

    private void OnHistoryClose(object sender, RoutedEventArgs e) => HistoryPanel.Visibility = Visibility.Collapsed;

    // -------------------------------------------- Действия над фактом ---------
    // Спека «MEMORY ITEM ACTIONS»: view source / edit / pin(★ в строке) /
    // invalidate / delete / move scope / change project / add tag.
    // Меню строится в коде — пункты «встреча текущего факта» и списки проектов динамические.

    /// <summary>Клик по кнопке «⋯» в строке: открыть то же контекстное меню факта.</summary>
    private void OnFactActions(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || RowOf(sender) is not { } row) return;
        var menu = BuildFactMenu(row);
        menu.PlacementTarget = btn;
        menu.IsOpen = true;
    }

    /// <summary>Ленивая сборка меню на открытие (правый клик по строке факта).</summary>
    private void OnFactMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Grid grid || grid.DataContext is not FactRow row || _store == null) return;
        // пока идёт inline-редактирование — не перетираем штатное меню TextBox
        if (!row.IsEditing)
            grid.ContextMenu = BuildFactMenu(row);
    }

    private static MenuItem MItem(string header, RoutedEventHandler onClick)
    {
        var mi = new MenuItem { Header = header };
        mi.Click += onClick;
        return mi;
    }

    private ContextMenu BuildFactMenu(FactRow row)
    {
        var it = row.Item;
        var menu = new ContextMenu();

        menu.Items.Add(MItem(L("L_MCA_ViewSource"), (_, _) => DoViewSource(row)));
        menu.Items.Add(MItem(L("L_MCA_Edit"), (_, _) => DoEditFact(row)));
        if (it.Status == MemoryItemStatus.Pending)
            menu.Items.Add(MItem(L("L_MCA_Activate"), (_, _) => DoReactivate(row)));
        // 2.58.0: открытые вопросы/дедлайны — те же действия, что в брифе:
        // «✓ Закрыть» (Superseded), «→ В чат» (текст в композер оверлея),
        // «✕ Скрыть» (Invalidated). Только для активных пунктов NonFactTypes.
        if (it.Status == MemoryItemStatus.Active &&
            it.Type is MemoryItemType.OpenQuestion or MemoryItemType.Deadline or MemoryItemType.Idea)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(MItem(L("L_MCS_CloseItem"), (_, _) => DoResolveOpen(row)));
            menu.Items.Add(MItem(L("L_MCS_ToChat"), (_, _) => DoOpenToChat(row)));
            menu.Items.Add(MItem(L("L_MCS_HideItem"), (_, _) => DoInvalidate(row)));
        }
        if (it.Status == MemoryItemStatus.Invalidated)
            menu.Items.Add(MItem(L("L_MCA_Reactivate"), (_, _) => DoReactivate(row)));
        else
            menu.Items.Add(MItem(L("L_MCA_Invalidate"), (_, _) => DoInvalidate(row)));
        menu.Items.Add(MItem(L("L_MCA_Delete"), (_, _) => DoDelete(row)));
        menu.Items.Add(new Separator());

        // Move scope: Global / Meeting(встреча-источник текущего факта) / Project ▸
        var move = new MenuItem { Header = L("L_MCA_MoveScope") };
        move.Items.Add(MItem(L("L_MCA_ScopeGlobal"), (_, _) => SetScope(row, MemoryScopeType.Global, null)));
        var meetingId = it.ScopeType == MemoryScopeType.Meeting ? it.ScopeId : it.SourceMeetingId;
        // §6.1: недоступная область не молча-серая — клик объясняет причину.
        move.Items.Add(MItem(L("L_MCA_ScopeMeeting"), meetingId != null
            ? (_, _) => SetScope(row, MemoryScopeType.Meeting, meetingId)
            : (_, _) => ShowInfo(L("L_MC_NoLinkedMeeting"))));
        var projSub = new MenuItem { Header = L("L_MCA_ScopeProject") };
        foreach (var p in _store?.ListProjects(includeArchived: true) ?? new List<MemoryProject>())
            projSub.Items.Add(MItem(p.Name, (_, _) => SetScope(row, MemoryScopeType.Project, p.Id)));
        if (projSub.Items.Count == 0)
            projSub.Items.Add(MItem(L("L_MC_NoProjects"), (_, _) => ShowInfo(L("L_MC_NoProjects"))));
        move.Items.Add(projSub);
        // §6.1: scope Person был недостижим из меню — список людей, как проектов.
        var personSub = new MenuItem { Header = L("L_MCA_ScopePerson") };
        foreach (var pe in _store?.ListPeople() ?? new List<MemoryPerson>())
            personSub.Items.Add(MItem(pe.Name, (_, _) => SetScope(row, MemoryScopeType.Person, pe.Id)));
        if (personSub.Items.Count == 0)
            personSub.Items.Add(MItem(L("L_MC_NoPeople"), (_, _) => ShowInfo(L("L_MC_NoPeople"))));
        move.Items.Add(personSub);
        menu.Items.Add(move);
        var change = new MenuItem { Header = L("L_MCA_ChangeProject") };
        foreach (var p in _store?.ListProjects(includeArchived: true) ?? new List<MemoryProject>())
            change.Items.Add(MItem(p.Name, (_, _) => SetScope(row, MemoryScopeType.Project, p.Id)));
        change.IsEnabled = change.Items.Count > 0;
        menu.Items.Add(change);

        menu.Items.Add(new Separator());
        menu.Items.Add(MItem(L("L_MCA_AddTag"), (_, _) => DoAddTag(row)));
        return menu;
    }

    /// <summary>Источник факта: сегмент транскрипта и его временной диапазон, иначе встреча.</summary>
    private void DoViewSource(FactRow row)
    {
        if (_store == null) return;
        try
        {
            var it = row.Item;
            var meeting = it.SourceMeetingId is { } mid ? _store.GetMeeting(mid) : null;
            MemorySegment? seg = null;
            var segIndex = -1;   // позиция реплики в журнале для «перейти к реплике»
            if (meeting != null && it.SourceSegmentId is { } sid)
            {
                var segs = _store.GetSegments(meeting.Id);
                for (var i = 0; i < segs.Count; i++)
                    if (segs[i].Id == sid || segs[i].Seq == sid) { seg = segs[i]; segIndex = i; break; }
            }

            // §6.2 provenance: источник документа (SourceDocId/SourceDocName/SourceAnchor —
            // стабильные id, живут после рестарта; путь к копии берём из attachments.db).
            StoredDocument? doc = null;
            if (!string.IsNullOrEmpty(it.SourceDocumentId) && App.Current?.Attachments != null)
            {
                try { doc = App.Current.Attachments.Get(it.SourceDocumentId); }
                catch { /* документ стёрт/база недоступна — показываем что есть */ }
            }
            // SourceDocName без DocId — legacy: показываем имя, но НЕ ищем
            // «похожий» файл (имя ≠ путь, подмена источника недопустима).

            var isManual = it.SourceMeetingId == null
                && string.IsNullOrEmpty(it.SourceDocumentId)
                && it.SourceSegmentId == null
                && (it.Source == "user" || it.Source == "user-edited" || it.Source == "imported");

            if (meeting == null && seg == null && doc == null && !isManual)
            {
                // Неполный legacy-источник: честно показываем, что сохранено,
                // вместо молчания или выдуманного имени файла/спикера.
                if (string.IsNullOrEmpty(it.SourceDocName) && string.IsNullOrEmpty(it.SourceAnchor)
                    && it.SourceStartMs == null && string.IsNullOrEmpty(it.Speaker))
                {
                    ShowInfo(L("L_MCA_NoSource"));
                    return;
                }
            }

            var started = meeting?.StartedAtUtc.ToLocalTime()
                .ToString("d MMM yyyy HH:mm", CultureInfo.CurrentUICulture)
                ?? (doc != null ? doc.DisplayName : $"#{it.SourceMeetingId}");
            var header = Lf("L_MCA_SourceFmt", started, seg?.Seq.ToString() ?? "—");

            var body = new StringBuilder();
            // Шапка provenance: как создан + когда. Origin отдельно от текущего scope.
            body.AppendLine(Lf("L_MCA_OriginFmt",
                string.IsNullOrEmpty(it.Source) ? "?" : it.Source,
                it.CreatedAtUtc.ToLocalTime().ToString("d MMM yyyy HH:mm", CultureInfo.CurrentUICulture)));
            if (isManual)
                body.AppendLine(L("L_MCA_ManualSource"));

            if (doc != null || !string.IsNullOrEmpty(it.SourceDocName))
            {
                var name = doc?.DisplayName ?? it.SourceDocName;
                body.AppendLine($"📄 {name}");
                // SourceAnchor факта из документа — DocAnchor.JSON (локатор +
                // диапазон символов + дословная цитата). Legacy «часть i/N» не
                // парсится — показываем как есть.
                if (AttachmentFactExtractor.DocAnchor.TryParse(it.SourceAnchor, out var parts))
                {
                    var loc = AttachmentFactExtractor.DocAnchor.Describe(parts);
                    if (!string.IsNullOrEmpty(loc)) body.AppendLine($"📍 {loc}");
                    if (!string.IsNullOrEmpty(parts.Quote)) body.AppendLine($"❝ {parts.Quote} ❞");
                }
                else if (!string.IsNullOrEmpty(it.SourceAnchor))
                    body.AppendLine($"· {it.SourceAnchor}");
                if (doc?.Deleted == true)
                    body.AppendLine(L("L_MCA_DocDeleted"));
            }
            if (seg != null)
            {
                if (seg.StartMs != null || seg.EndMs != null)
                    body.AppendLine($"[{FmtMs(seg.StartMs)} → {FmtMs(seg.EndMs)}]");
                if (!string.IsNullOrEmpty(seg.Speaker))
                    body.AppendLine($"🗣 {seg.Speaker}");
                body.AppendLine(seg.Text);
            }
            else
            {
                if (it.SourceStartMs != null || it.SourceEndMs != null)
                    body.AppendLine($"[{FmtMs(it.SourceStartMs)} → {FmtMs(it.SourceEndMs)}] {it.Speaker ?? ""}".Trim());
                if (meeting != null)
                    body.AppendLine(meeting.Summary.Length > 0 ? meeting.Summary : meeting.Title ?? "");
            }

            // ── SourceQuote: сообщение-источник + структурированные метаданные
            // (Агент-4 контракт): Файл/Путь/Отправитель/Переслано от/Дата/Размер/
            // Длительность — показываем как есть; «Путь:» → кнопки ниже. ──
            string? srcQuote = TryGetSourceQuote(it);
            string? srcPath = null;
            if (!string.IsNullOrWhiteSpace(srcQuote))
            {
                body.AppendLine();
                foreach (var rawLine in srcQuote.Replace("\r", "").Split('\n'))
                {
                    var ln = rawLine.Trim();
                    if (ln.Length == 0) continue;
                    body.AppendLine(ln);
                    var p = ExtractLocalPath(ln);
                    if (p != null && srcPath == null) srcPath = p;
                }
            }
            // Кнопки реальной навигации: файл документа и реплика во встрече.
            var actions = new List<(string Label, Action OnClick)>();
            if (doc != null && App.Current?.Attachments != null)
            {
                string path;
                try { path = App.Current.Attachments.GetSourcePath(doc); }
                catch { path = ""; }
                if (path.Length > 0 && File.Exists(path))
                    actions.Add((L("L_MCA_SrcOpenDoc"), () => OpenExternalFile(path)));
            }
            // Локальный путь из SourceQuote («Путь: C:\…») — проводник и копия.
            if (srcPath != null)
            {
                var p = srcPath;
                actions.Add((L("L_MCA_SrcOpenFolder"), () => OpenInExplorer(p)));
                actions.Add((L("L_MCA_SrcCopyPath"), () => CopyText(p)));
            }
            if (meeting != null && seg != null && segIndex >= 0 && meeting.JournalPath.Length > 0)
                actions.Add((L("L_MCA_SrcJumpMeeting"), () => JumpToMeetingUtterance(meeting, seg, segIndex)));
            ShowTextDialog(header, body.ToString().Trim(), actions.ToArray());
        }
        catch (Exception ex) { ShowError($"ViewSource item #{row.Item.Id} failed", ex); }
    }

    /// <summary>Открыть файл документа системным приложением (ассоциация ОС).</summary>
    private static void OpenExternalFile(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            App.Current?.Logger?.Warn($"OpenExternalFile failed for {path}: {ex.Message}", "UI");
        }
    }

    /// <summary>Открыть историю встреч и выделить реплику факта (журнал
    /// meetings/&lt;id&gt;.jsonl, строка = позиция сегмента в mem_segment).</summary>
    private static void JumpToMeetingUtterance(MemoryMeeting meeting, MemorySegment seg, int lineIndex)
    {
        var hit = new MeetingSearchHit
        {
            MeetingId = Path.GetFileNameWithoutExtension(meeting.JournalPath),
            MeetingStartedAt = meeting.StartedAtUtc.ToLocalTime(),
            LineIndex = lineIndex,
            Ts = seg.StartMs is { } ms
                ? TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)
                : "",
            Role = seg.Role,
            Speaker = seg.Speaker,
            LineText = seg.Text,
            Snippet = seg.Text.Length > 160 ? seg.Text[..160] + "…" : seg.Text,
        };
        App.Current?.ShowMeetingHistory(hit);
    }

    private static string FmtMs(long? ms)
        => ms == null ? "—" : TimeSpan.FromMilliseconds(ms.Value).ToString(@"mm\:ss", CultureInfo.InvariantCulture);

    /// <summary>SourceQuote факта (поле добавляет миграция Агента 4; читаем
    /// рефлексией — до её появления диалог работает как раньше).</summary>
    private static string? TryGetSourceQuote(MemoryItem it)
        => it.GetType().GetProperty("SourceQuote")?.GetValue(it) as string;

    /// <summary>Локальный путь из строки метаданных SourceQuote:
    /// «Путь: C:\…» / «Path: …» / «Файл: …» (имя берём как путь, если файл
    /// существует), либо голый путь «C:\…»/«\\server\…». Пробелы допускаются —
    /// берём строку после двоеточия целиком. null = пути нет/не существует.</summary>
    private static string? ExtractLocalPath(string line)
    {
        string? cand = null;
        var colon = line.IndexOf(':');
        // Ключ «Путь:»/«Path:»/«Файл:»/«File:» — но не «C:\» (ключ из одной буквы
        // + ':' + '\' не является меткой).
        if (colon > 1 && colon < line.Length - 1
            && !(colon == 1 && (line[2] == '\\' || line[2] == '/')))
        {
            var key = line[..colon].Trim().TrimStart('#', '*', '-', '·', ' ');
            if (key.Equals("путь", StringComparison.OrdinalIgnoreCase)
                || key.Equals("path", StringComparison.OrdinalIgnoreCase)
                || key.Equals("файл", StringComparison.OrdinalIgnoreCase)
                || key.Equals("file", StringComparison.OrdinalIgnoreCase))
                cand = line[(colon + 1)..].Trim().Trim('"', '\'');
        }
        if (cand == null
            && ((line.Length > 3 && char.IsLetter(line[0]) && line[1] == ':'
                 && (line[2] == '\\' || line[2] == '/'))
                || line.StartsWith("\\\\", StringComparison.Ordinal)))
            cand = line.Trim().Trim('"', '\'');
        if (string.IsNullOrEmpty(cand) || cand.Length < 4) return null;
        try
        {
            // Отдаём путь, даже если его сейчас нет на диске (файл мог быть на
            // другой машине/съёмном диске) — кнопки обработают ошибку сами.
            return File.Exists(cand) || Directory.Exists(cand)
                || cand.IndexOfAny(Path.GetInvalidPathChars()) < 0 ? cand : null;
        }
        catch { return null; }
    }

    /// <summary>Открыть проводник с выделением файла (explorer /select); для
    /// папки/несуществующего пути — просто explorer на ближайший родитель.</summary>
    private static void OpenInExplorer(string path)
    {
        try
        {
            string arg;
            if (File.Exists(path)) arg = $"/select,\"{path}\"";
            else if (Directory.Exists(path)) arg = $"\"{path}\"";
            else
            {
                var parent = Path.GetDirectoryName(path);
                arg = !string.IsNullOrEmpty(parent) && Directory.Exists(parent)
                    ? $"\"{parent}\"" : $"\"{path}\"";
            }
            Process.Start(new ProcessStartInfo("explorer.exe", arg) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            App.Current?.Logger?.Warn($"OpenInExplorer failed for {path}: {ex.Message}", "UI");
        }
    }

    /// <summary>Скопировать текст в буфер обмена (Clipboard из System.Windows).</summary>
    private static void CopyText(string text)
    {
        try { Clipboard.SetText(text); }
        catch (Exception ex)
        {
            App.Current?.Logger?.Warn($"Clipboard copy failed: {ex.Message}", "UI");
        }
    }

    /// <summary>Правка текста + важности в диалоге; правка помечается user-edited, provenance сохраняется.</summary>
    private void DoEditFact(FactRow row)
    {
        if (_store == null) return;
        var edited = PromptEditFact(row.Item);
        if (edited == null) return;
        var (content, importance) = edited.Value;
        try
        {
            row.Item.Content = content;
            row.Item.Importance = importance;
            // §6.2: правка НЕ трогает Source — origin (extraction/attachment/user)
            // это provenance, её стирание ломает кнопку «источник». Last-edit —
            // это UpdatedAtUtc (бампится в сторе).
            _store.UpdateItem(row.Item);       // UpdatedAtUtc бампится в сторе
            RefreshFacts();
            RefreshStatusBar();
        }
        catch (Exception ex) { ShowError($"Edit item #{row.Item.Id} failed", ex); }
    }

    private void DoInvalidate(FactRow row)
    {
        if (_store == null) return;
        var preview = row.Item.Content.Length > 80 ? row.Item.Content[..80] + "…" : row.Item.Content;
        if (AppMessageBox.Show(this, Lf("L_MCA_ConfirmInvalidateFmt", preview), L("L_MC_Title"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        try
        {
            _store.SetStatus(row.Item.Id, MemoryItemStatus.Invalidated);
            _log?.Info($"Item #{row.Item.Id} invalidated from Memory Center", LogCategory);
            RefreshFacts();
            RefreshStatusBar();
        }
        catch (Exception ex) { ShowError($"Invalidate item #{row.Item.Id} failed", ex); }
    }

    /// <summary>«✓ Закрыть» открытый пункт — решён (Superseded), из активных исчезает.</summary>
    private void DoResolveOpen(FactRow row)
    {
        if (_store == null) return;
        try
        {
            _store.SetStatus(row.Item.Id, MemoryItemStatus.Superseded);
            _log?.Info($"Open item #{row.Item.Id} resolved from Memory Center", LogCategory);
            RefreshFacts();
            RefreshStatusBar();
        }
        catch (Exception ex) { ShowError($"Resolve item #{row.Item.Id} failed", ex); }
    }

    /// <summary>«→ В чат»: текст пункта уходит в композер главного оверлея.</summary>
    private void DoOpenToChat(FactRow row)
    {
        try { (Application.Current as App)?.SendTextToComposer(row.Item.Content); }
        catch (Exception ex) { ShowError($"Send to chat failed", ex); }
    }

    private void DoReactivate(FactRow row)
    {
        if (_store == null) return;
        try
        {
            var it = row.Item;
            it.Status = MemoryItemStatus.Active;
            it.ValidUntilUtc = null;            // снова актуален — верхняя граница validity снимается
            it.SupersededById = null;           // факт вне цепочки замещений
            it.LastConfirmedAtUtc = DateTime.UtcNow;
            _store.UpdateItem(it);
            _log?.Info($"Item #{it.Id} reactivated from Memory Center", LogCategory);
            RefreshFacts();
            RefreshStatusBar();
        }
        catch (Exception ex) { ShowError($"Reactivate item #{row.Item.Id} failed", ex); }
    }

    private void DoDelete(FactRow row)
    {
        if (_store == null) return;
        var preview = row.Item.Content.Length > 140 ? row.Item.Content[..140] + "…" : row.Item.Content;
        if (AppMessageBox.Show(this, Lf("L_MCA_ConfirmDeleteFmt", preview), L("L_MC_Title"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        try
        {
            _store.HardDeleteItem(row.Item.Id);
            _log?.Info($"Item #{row.Item.Id} hard-deleted from Memory Center", LogCategory);
            RefreshFacts();
            RefreshStatusBar();
        }
        catch (Exception ex) { ShowError($"Delete item #{row.Item.Id} failed", ex); }
    }

    private void SetScope(FactRow row, MemoryScopeType type, long? scopeId)
    {
        if (_store == null) return;
        try
        {
            row.Item.ScopeType = type;
            row.Item.ScopeId = scopeId;
            // §6.2: Source — provenance (как создан), не last-edit — не перетираем.
            _store.UpdateItem(row.Item);
            _log?.Info($"Item #{row.Item.Id} scope → {type}:{scopeId}", LogCategory);
            RefreshFacts();
            RefreshStatusBar();
        }
        catch (Exception ex) { ShowError($"Move scope item #{row.Item.Id} failed", ex); }
    }

    private void DoAddTag(FactRow row)
    {
        if (_store == null) return;
        var tag = PromptTextInput(L("L_MCA_TagPrompt"), "");
        if (string.IsNullOrWhiteSpace(tag)) return;
        try
        {
            _store.AddTag(row.Item.Id, tag.Trim().TrimStart('#'));
            RefreshFacts();
        }
        catch (Exception ex) { ShowError($"AddTag item #{row.Item.Id} failed", ex); }
    }

    // ------------------------------------------------ Экспорт / импорт --------

    private void OnExport(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = L("L_MX_FilterJson"),
            FileName = $"memory-export-{DateTime.Now:yyyyMMdd-HHmm}",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var n = MemoryTransfer.Export(_store, dlg.FileName);
            _log?.Info($"Memory export: {n} items → {dlg.FileName}", LogCategory);
            ShowInfo(Lf("L_MX_ExportDoneFmt", n, dlg.FileName));
        }
        catch (Exception ex) { ShowError($"Export to '{dlg.FileName}' failed", ex); }
    }

    private void OnImport(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = L("L_MX_FilterImport") };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var (imported, skipped) = MemoryTransfer.Import(_store, dlg.FileName);
            _log?.Info($"Memory import: {imported} items from {dlg.FileName}, {skipped} skipped", LogCategory);
            ShowInfo(Lf("L_MX_ImportDoneFmt", imported, skipped));
            RefreshCurrentTab();
        }
        catch (InvalidDataException)
        {
            AppMessageBox.Show(this, L("L_MX_BadFile"), L("L_MC_Title"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex) { ShowError($"Import from '{dlg.FileName}' failed", ex); }
    }

    private void ShowError(string msg, Exception ex)
    {
        Warn($"{msg}: {ex}");
        AppMessageBox.Show(this, Lf("L_MX_ErrorFmt", ex.Message), L("L_MC_Title"),
            MessageBoxButton.OK, MessageBoxImage.Error);
    }

    // ------------------------------------------------ Диалоги (код-билд, как OverlayWindow.PromptTextInput) --

    private Window NewDialog(string title, double width, double height) => new()
    {
        Title = title,
        Width = width, Height = height,
        Owner = this,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        ResizeMode = ResizeMode.CanResizeWithGrip,
        Background = TryFindResource("BgBrush") as Brush,
        Foreground = TryFindResource("TextBrush") as Brush,
        FontFamily = FontFamily,
        FontSize = FontSize,
    };

    /// <summary>Модальный просмотр текста (источник факта): заголовок + прокручиваемый
    /// текст + кнопки действий (слева) + Close. Кнопки — реальная навигация:
    /// открыть файл документа / перейти к реплике во встрече.</summary>
    private void ShowTextDialog(string title, string text,
        params (string Label, Action OnClick)[] actions)
    {
        var dlg = NewDialog(title, 560, 340);
        var grid = new Grid { Margin = new Thickness(14) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var tb = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 10, 0, 10),
            FontSize = 15,
            Padding = new Thickness(14, 12, 14, 12),
            Background = TryFindResource("BgDarkerBrush") as Brush,
        };
        var footer = new Grid();
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (label, onClick) in actions)
        {
            var btn = new Button { Content = label, Margin = new Thickness(0, 0, 6, 0), MinHeight = 26 };
            btn.Click += (_, _) => { dlg.DialogResult = true; onClick(); };
            left.Children.Add(btn);
        }
        var close = new Button
        {
            Content = L("L_MC_Close"), IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        close.Click += (_, _) => dlg.DialogResult = true;
        footer.Children.Add(left);
        Grid.SetColumn(close, 1);
        footer.Children.Add(close);
        Grid.SetRow(tb, 1);
        Grid.SetRow(footer, 2);
        grid.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        grid.Children.Add(tb);
        grid.Children.Add(footer);
        dlg.Content = grid;
        dlg.ShowDialog();
    }

    /// <summary>Минимальный ввод строки (тег): текст + TextBox + OK/Cancel (Enter/Esc).</summary>
    private string? PromptTextInput(string prompt, string initial)
    {
        var dlg = NewDialog(L("L_MC_Title"), 360, 150);
        dlg.ResizeMode = ResizeMode.NoResize;
        dlg.SizeToContent = SizeToContent.Height; // фиксированная высота съедала кнопки (No58)
        var sp = new StackPanel { Margin = new Thickness(12) };
        sp.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, FontSize = 14, Margin = new Thickness(0, 0, 0, 8) });
        var tb = new TextBox { Text = initial, Style = TryFindResource("InputText") as Style, Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(tb);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = L("L_Msg_Ok"), Margin = new Thickness(0, 0, 6, 0), IsDefault = true };
        var cancel = new Button { Content = L("L_MC_Btn_Cancel"), IsCancel = true };
        row.Children.Add(ok);
        row.Children.Add(cancel);
        sp.Children.Add(row);
        dlg.Content = sp;
        string? result = null;
        ok.Click += (_, _) => { result = tb.Text; dlg.DialogResult = true; };
        dlg.ShowDialog();
        return result;
    }

    /// <summary>Диалог правки факта: текст (multiline) + важность (slider 0–100%). null → отмена.</summary>
    private (string Content, double Importance)? PromptEditFact(MemoryItem it)
    {
        var dlg = NewDialog(L("L_MCA_Edit"), 520, 300);
        var sp = new StackPanel { Margin = new Thickness(14) };
        var textBox = new TextBox
        {
            Text = it.Content,
            Style = TryFindResource("MultilineInputText") as Style,
            MinHeight = 110,
            Margin = new Thickness(0, 0, 0, 10),
        };
        var impLabel = new TextBlock { FontSize = 12, Margin = new Thickness(0, 0, 0, 2) };
        var impSlider = new Slider
        {
            Minimum = 0, Maximum = 1, Value = it.Importance,
            TickFrequency = 0.05, IsSnapToTickEnabled = true,
            Margin = new Thickness(0, 0, 0, 12),
        };
        void UpdateLabel() => impLabel.Text = Lf("L_MC_ImportanceFmt", impSlider.Value);
        impSlider.ValueChanged += (_, _) => UpdateLabel();
        UpdateLabel();

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = L("L_MC_Btn_Save"), Margin = new Thickness(0, 0, 6, 0), IsDefault = true };
        var cancel = new Button { Content = L("L_MC_Btn_Cancel"), IsCancel = true };
        row.Children.Add(ok);
        row.Children.Add(cancel);
        sp.Children.Add(textBox);
        sp.Children.Add(impLabel);
        sp.Children.Add(impSlider);
        sp.Children.Add(row);
        dlg.Content = sp;

        (string, double)? result = null;
        ok.Click += (_, _) =>
        {
            var text = textBox.Text.Trim();
            if (text.Length == 0) return;          // пустой факт не сохраняем — остаёмся в диалоге
            result = (text, Math.Round(impSlider.Value, 2));
            dlg.DialogResult = true;
        };
        dlg.ShowDialog();
        return result;
    }

    /// <summary>Диалог создания факта: контент + тип + скоуп (Global/проекты) + важность + pin. null → отмена.</summary>
    private MemoryItem? PromptNewFact()
    {
        var dlg = NewDialog(L("L_MC_NewFact"), 540, 430);
        var sp = new StackPanel { Margin = new Thickness(14) };
        var dimBrush = TryFindResource("TextDimBrush") as Brush;
        TextBlock DimLabel(string key) => new()
        {
            Text = L(key), Foreground = dimBrush, FontSize = 13, FontWeight = FontWeights.Medium,
            Margin = new Thickness(0, 0, 0, 2),
        };

        var contentBox = new TextBox
        {
            Style = TryFindResource("MultilineInputText") as Style,
            MinHeight = 110,
            Margin = new Thickness(0, 0, 0, 10),
        };

        var typeBox = new ComboBox { Margin = new Thickness(0, 0, 0, 10) };
        foreach (var t in new[] { MemoryItemType.Fact, MemoryItemType.Decision, MemoryItemType.ActionItem, MemoryItemType.Preference })
            typeBox.Items.Add(new ComboBoxItem { Content = L($"L_MC_Type_{t}"), Tag = t });
        typeBox.SelectedIndex = 0;

        var scopeBox = new ComboBox { Margin = new Thickness(0, 0, 0, 10) };
        scopeBox.Items.Add(new ComboBoxItem { Content = L("L_MC_Scope_Global") });   // Tag=null → Global
        foreach (var p in _store?.ListProjects() ?? new List<MemoryProject>())
            scopeBox.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p.Id });
        scopeBox.SelectedIndex = 0;

        var impLabel = new TextBlock { FontSize = 12, Margin = new Thickness(0, 0, 0, 2) };
        var impSlider = new Slider
        {
            Minimum = 0, Maximum = 1, Value = 0.5,
            TickFrequency = 0.05, IsSnapToTickEnabled = true,
            Margin = new Thickness(0, 0, 0, 8),
        };
        void UpdateLabel() => impLabel.Text = Lf("L_MC_ImportanceFmt", impSlider.Value);
        impSlider.ValueChanged += (_, _) => UpdateLabel();
        UpdateLabel();

        var pinnedCheck = new CheckBox
        {
            Content = L("L_MC_Field_Pinned"),
            Margin = new Thickness(0, 0, 0, 12),
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = L("L_MC_Btn_Save"), Margin = new Thickness(0, 0, 6, 0), IsDefault = true };
        var cancel = new Button { Content = L("L_MC_Btn_Cancel"), IsCancel = true };
        row.Children.Add(ok);
        row.Children.Add(cancel);

        sp.Children.Add(DimLabel("L_MC_Field_Content"));
        sp.Children.Add(contentBox);
        sp.Children.Add(DimLabel("L_MC_Filter_Type"));
        sp.Children.Add(typeBox);
        sp.Children.Add(DimLabel("L_MC_Filter_Scope"));
        sp.Children.Add(scopeBox);
        sp.Children.Add(impLabel);
        sp.Children.Add(impSlider);
        sp.Children.Add(pinnedCheck);
        sp.Children.Add(row);
        dlg.Content = sp;

        MemoryItem? result = null;
        ok.Click += (_, _) =>
        {
            var text = contentBox.Text.Trim();
            if (text.Length == 0) return;          // пустой факт не сохраняем — остаёмся в диалоге
            var scopeId = scopeBox.SelectedItem is ComboBoxItem { Tag: long pid } ? pid : (long?)null;
            result = new MemoryItem
            {
                Content = text,
                Type = typeBox.SelectedItem is ComboBoxItem { Tag: MemoryItemType t } ? t : MemoryItemType.Fact,
                ScopeType = scopeId.HasValue ? MemoryScopeType.Project : MemoryScopeType.Global,
                ScopeId = scopeId,
                Importance = Math.Round(impSlider.Value, 2),
                Confidence = 1.0,
                Pinned = pinnedCheck.IsChecked == true,
                Source = "user",
                Status = MemoryItemStatus.Active,
            };
            dlg.DialogResult = true;
        };
        dlg.ShowDialog();
        return result;
    }

    // ------------------------------------------------ Встречи -----------------

    private void RefreshMeetings()
    {
        if (_store == null) return;
        try
        {
            RefreshLookups();                            // бейджи/фильтр пространств нуждаются в именах
            PopulateSpaceFilter(MeetingSpaceFilter);
            var items = _store.ListItems(status: null, limit: 2000);
            // BB-060: осмысленный титул живёт в journal-sidecar (MeetingTranscriptStore,
            // LLM-титул → фолбэк «первая реплика»). mem_meetings.title бывает
            // плейсхолдером («Встреча 27.11 …») — journal считаем ровно по JournalPath.
            var infos = LoadMeetingInfos();
            _meetings.Clear();
            foreach (var m in _store.ListMeetings(500).Where(MatchMeetingSpace))
            {
                var count = items.Count(i => i.SourceMeetingId == m.Id);
                var dur = m.EndedAtUtc is { } end && end > m.StartedAtUtc
                    ? $"{(end - m.StartedAtUtc).TotalMinutes:F0} min"
                    : "—";
                var meta = Lf("L_MC_Meeting_MetaFmt",
                    m.StartedAtUtc.ToLocalTime().ToString("d MMM yyyy HH:mm", CultureInfo.CurrentUICulture),
                    dur, m.MemoryMode, count);
                _meetings.Add(new MeetingRow(m, MeetingDisplayTitle(m, infos), meta, SpaceBadgeFor(m)));
            }


            MeetingsEmpty.Visibility = _meetings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) { Error("RefreshMeetings failed", ex); }
    }

    /// <summary>journal-sidecar'ы (имя jsonl → MeetingInfo); пусто при недоступном каталоге.</summary>
    private Dictionary<string, MeetingInfo> LoadMeetingInfos()
    {
        try
        {
            _meetingTitlesStore ??= new MeetingTranscriptStore(DataDir());
            return _meetingTitlesStore.LoadAll()
                .Where(i => i.JournalPath.Length > 0)
                .GroupBy(i => Path.GetFileName(i.JournalPath), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
        }
        catch { return new Dictionary<string, MeetingInfo>(StringComparer.OrdinalIgnoreCase); }
    }

    /// <summary>Титул строки: journal-sidecar → mem_meetings (не-плейсхолдер) → дата старта.</summary>
    private static string MeetingDisplayTitle(MemoryMeeting m, IReadOnlyDictionary<string, MeetingInfo> infos)
    {
        if (m.JournalPath.Length > 0
            && infos.TryGetValue(Path.GetFileName(m.JournalPath), out var info)
            && !string.IsNullOrWhiteSpace(info.Title))
            return info.Title;
        return !string.IsNullOrWhiteSpace(m.Title)
            ? m.Title
            : m.StartedAtUtc.ToLocalTime().ToString("d MMM yyyy HH:mm", CultureInfo.CurrentUICulture);
    }

    private async void OnMeetingOpen(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (MeetingsList.SelectedItem is not MeetingRow row) return;
        if (string.IsNullOrEmpty(row.Meeting.JournalPath))
        {
            ShowInfo(L("L_MC_JournalMissing"));
            return;
        }
        if (OpenJournal == null)
        {
            Warn("OpenJournal callback not wired (App.ShowMeetingHistoryFile)");
            ShowInfo(L("L_MC_OpenJournalStub"));
            return;
        }
        try { await OpenJournal(row.Meeting.JournalPath); }
        catch (Exception ex) { Error($"OpenJournal '{row.Meeting.JournalPath}' failed", ex); }
    }

    // ------------------------------------------------ Проекты -----------------

    internal void RevealSpacePolicy(long projectId)
    {
        MainTabs.SelectedItem = ProjectsTab;
        var row = _projects.FirstOrDefault(p => p.Project.Id == projectId);
        if (row == null) return; // Удалённое пространство не заменяем текущим.
        ProjectsList.SelectedItem = row;
        UpdateLayout();
        ToolAllowlistBox.BringIntoView();
        SettingsWindow.FlashElement(ToolAllowlistBox);
    }

    private void RefreshProjects()
    {
        if (_store == null) return;
        try
        {
            RefreshLookups();                            // _activeProjectId + _projectInfos свежие
            var includeArchived = ShowArchivedCheck.IsChecked == true;
            var items = _store.ListItems(status: null, limit: 2000);
            var threads = _store.ListMeetings(500).GroupBy(m => m.ProjectId ?? 0)
                .ToDictionary(g => g.Key, g => g.Count());
            _projects.Clear();
            foreach (var p in _store.ListProjects(includeArchived)
                         .OrderByDescending(p => p.IsSystemArea)
                         .ThenBy(LifeAreaOrder)
                         .ThenBy(p => p.Name))
            {
                var facts = items.Count(i => i.ScopeType == MemoryScopeType.Project && i.ScopeId == p.Id);
                threads.TryGetValue(p.Id, out var tc);
                var last = p.LastActivityUtc?.ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.CurrentUICulture) ?? "—";
                var meta = Lf("L_MCS_RowMetaFmt", facts, tc, last);
                _projects.Add(new ProjectRow(p, p.Id == _activeProjectId, meta));
            }
            UpdateProjectPanelState();      // refresh вкладки мог снять выделение (Clear → событие)
        }
        catch (Exception ex) { Error("RefreshProjects failed", ex); }
    }

    private void OnProjectFilter(object sender, RoutedEventArgs e) => RefreshProjects();

    private void OnProjectSelect(object sender, SelectionChangedEventArgs e)
    {
        if (ProjectsList.SelectedItem is ProjectRow row)
        {
            _creatingProject = false;                                  // выбор существующего проекта завершает режим «создание»
            _editingProject = row.Project;
            LoadProjectEditor(row.Project);
        }
        UpdateProjectPanelState();          // и на выборе, и на снятии выделения
    }

    /// <summary>BB-083: наполнение карточки пространства; у системной сферы — readonly-поля и отключённые Archive/Delete.</summary>
    private void LoadProjectEditor(MemoryProject p)
    {
        var isSystem = p.IsSystemArea;
        _suppressComboEvents = true;
        ProjectNameBox.Text = p.Name;
        ProjectNameBox.IsReadOnly = isSystem;
        SelectComboByTag(ProjectKindCombo, p.Kind);
        ProjectKindCombo.IsEnabled = !isSystem;
        ProjectDescBox.Text = p.Description;
        // 2.58.0: пустой путь → показываем дефолтную автопапку пространства
        // (&lt;DataDir&gt;\spaces\&lt;slug&gt;) — поле никогда не «слепое».
        WorkspacePathBox.Text = EffectiveWorkspacePath(p);
        IsolatedCheck.IsChecked = p.IsIsolated;
        PlaybookBox.Text = p.PlaybookMarkdown ?? "";
        ToolAllowlistBox.Text = p.ToolAllowlistJson ?? "";
        var spec = SpaceToolPolicy.Parse(p.ToolAllowlistJson);
        var hasCustom = spec.AllowedTools.Count > 0 || spec.DeniedTools.Count > 0
                        || spec.ConfirmTools.Count > 0 || spec.AllowedCommands.Count > 0;
        ToolPresetCombo.SelectedIndex = spec.Preset switch
        {
            SpaceToolPreset.InterviewSafe => 1,
            SpaceToolPreset.WorkMeeting => 2,
            SpaceToolPreset.PersonalCopilot => hasCustom ? 4 : 3,
            _ => hasCustom ? 4 : 0,
        };
        SelectComboByTag(ScenarioCombo, p.DefaultScenarioId ?? "");
        ProjectArchiveBtn.Content = L(p.Archived ? "L_MC_Unarchive" : "L_MC_Archive");
        ProjectActiveBtn.IsEnabled = !p.Archived;
        ProjectArchiveBtn.IsEnabled = !isSystem;
        ProjectArchiveBtn.ToolTip = isSystem ? L("L_MCS_NoArchiveArea") : null;
        ProjectDeleteBtn.IsEnabled = !isSystem;
        ProjectDeleteBtn.ToolTip = isSystem ? L("L_MCS_NoDeleteArea") : null;
        _suppressComboEvents = false;
        RefreshLinkedPeople();
    }

    private static void SelectComboByTag(ComboBox box, string? tag)
    {
        var t = tag ?? "";
        foreach (var it in box.Items)
        {
            if (it is ComboBoxItem ci && string.Equals(ci.Tag as string ?? "", t, StringComparison.Ordinal))
            {
                box.SelectedItem = ci;
                return;
            }
            if (it is BrainstormBuddy.Config.NamedPrompt np && np.Name == t)
            {
                box.SelectedItem = np;
                return;
            }
        }
        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }

    /// <summary>«Не менять сценарий» + пресеты из App.Config.Advanced.SystemPromptPresets.</summary>
    private void PopulateScenarioCombo()
    {
        ScenarioCombo.Items.Clear();
        ScenarioCombo.Items.Add(new ComboBoxItem { Content = L("L_MCS_ScenarioDefault"), Tag = "" });
        var presets = (Application.Current as App)?.Config?.Advanced?.SystemPromptPresets;
        if (presets != null)
            foreach (var p in presets)
                if (p != null && !string.IsNullOrWhiteSpace(p.Name))
                    ScenarioCombo.Items.Add(p);
        ScenarioCombo.SelectedIndex = 0;
    }

    /// <summary>Сброс редактора под «новый проект». Только поля UI — записи в базе нет (спека B23).</summary>
    private void ResetProjectEditor()
    {
        _editingProject = new MemoryProject();
        ProjectsList.SelectedItem = null;
        _suppressComboEvents = true;
        ProjectNameBox.Text = "";
        ProjectNameBox.IsReadOnly = false;
        SelectComboByTag(ProjectKindCombo, "project");
        ProjectKindCombo.IsEnabled = true;
        ProjectDescBox.Text = "";
        WorkspacePathBox.Text = "";
        IsolatedCheck.IsChecked = false;
        PlaybookBox.Text = "";
        ToolAllowlistBox.Text = "";
        ToolPresetCombo.SelectedIndex = 0;
        SelectComboByTag(ScenarioCombo, "");
        ProjectArchiveBtn.Content = L("L_MC_Archive");
        ProjectArchiveBtn.IsEnabled = true;
        ProjectArchiveBtn.ToolTip = null;
        ProjectActiveBtn.IsEnabled = false;
        ProjectDeleteBtn.IsEnabled = false;
        ProjectDeleteBtn.ToolTip = null;
        _suppressComboEvents = false;
        RefreshLinkedPeople();
    }


    /// <summary>
    /// Три состояния правой панели (волна 05): пустая подсказка ↔ редактор.
    /// Редактор виден при «создании» (даже при SelectedItem==null) или при выбранном проекте.
    /// </summary>
    private void UpdateProjectPanelState()
    {
        if (ProjectEditor is null || ProjectEmptyPanel is null || ProjectsList is null) return;
        var showEditor = _creatingProject || ProjectsList.SelectedItem != null;
        ProjectEditor.Visibility = showEditor ? Visibility.Visible : Visibility.Collapsed;
        ProjectEmptyPanel.Visibility = showEditor ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnProjectNew(object sender, RoutedEventArgs e)
    {
        _creatingProject = true;                // до SelectedItem=null: событие SelectionChanged не скроет редактор
        ResetProjectEditor();
        UpdateProjectPanelState();
        ProjectNameBox.Focus();
    }

    private void OnProjectSave(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var name = ProjectNameBox.Text.Trim();
        if (name.Length == 0) return;
        // BB-083: валидация политики инструментов до записи — битый JSON отклоняем без записи.
        var toolJson = ToolAllowlistBox.Text.Trim();
        SpaceToolPolicySpec? spec = null;
        if (toolJson.Length > 0)
        {
            spec = SpaceToolPolicy.Parse(toolJson);
            if (spec.ParseError != null)
            {
                ShowInfo(Lf("L_MCS_AllowlistErrFmt", spec.ParseError));
                return;
            }
        }
        try
        {
            _editingProject.Name = name;
            _editingProject.Description = ProjectDescBox.Text.Trim();
            if (!_editingProject.IsSystemArea)
                _editingProject.Kind = (ProjectKindCombo.SelectedItem as ComboBoxItem)?.Tag as string is "life_area"
                    ? "life_area" : "project";
            var ws = WorkspacePathBox.Text.Trim();
            _editingProject.WorkspacePath = ws.Length > 0 ? ws : null;
            _editingProject.DefaultScenarioId =
                (ScenarioCombo.SelectedItem as ComboBoxItem)?.Tag as string is { Length: > 0 } s ? s
                : ScenarioCombo.SelectedItem is BrainstormBuddy.Config.NamedPrompt np ? np.Name
                : null;
            _editingProject.IsIsolated = IsolatedCheck.IsChecked == true;
            _editingProject.ToolAllowlistJson = spec?.ToJson();
            _editingProject.PlaybookMarkdown = PlaybookBox.Text ?? "";
            _editingProject.LastActivityUtc = DateTime.UtcNow;
            _store.UpsertProject(_editingProject);
            RefreshOverlaySpaces();
            _creatingProject = false;           // запись появилась только здесь — по команде сохранения
            RefreshProjects();
            UpdateProjectPanelState();
        }
        catch (Exception ex) { Error("UpsertProject failed", ex); }
    }

    private static void RefreshOverlaySpaces()
    {
        if (Application.Current is App app) _ = app.RefreshOverlaySpaceStateAsync();
    }

    private void OnOpenImportWizard(object sender, RoutedEventArgs e)
    {
        App.Current.OpenImportWizard(this);
        RefreshProjects();
        RefreshFacts();
    }

    /// <summary>BB-083 §2.3: фоновой авто-роутер раскладывает Global-факты по сферам/проектам.</summary>
    private async void OnAutoOrganize(object sender, RoutedEventArgs e)
    {
        if (_store == null || _autoOrganizing) return;
        _autoOrganizing = true;
        AutoOrganizeBtn.IsEnabled = false;
        var prev = StatusBar.Text;
        _autoOrgStatusText = L("L_MCS_AutoOrgRunning");
        StatusBar.Text = _autoOrgStatusText;
        try
        {
            var embedder = (Application.Current as App)?.MemoryEmbedder;
            var router = new MemoryAutoRouterService(_store, embedder, _log);
            var res = await router.AutoOrganizeGlobalMemoryAsync(500, CancellationToken.None);
            StatusBar.Text = Lf("L_MCS_AutoOrgDoneFmt", res.Assigned, res.Skipped)
                             + (res.PerSpaceCounts.Count > 0
                                ? " · " + string.Join(", ", res.PerSpaceCounts
                                    .Select(kv => $"{Lookup(_projectNames, kv.Key)}: {kv.Value}"))
                                : "");
            RefreshLookups();
            RefreshCurrentTab();
        }
        catch (Exception ex)
        {
            Error("AutoOrganizeGlobalMemory failed", ex);
            StatusBar.Text = L("L_MCS_AutoOrgFailed");
        }
        finally
        {
            _autoOrganizing = false;
            AutoOrganizeBtn.IsEnabled = true;
            if (StatusBar.Text == _autoOrgStatusText)
                StatusBar.Text = prev;
        }
    }

    private void OnWorkspaceBrowse(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = L("L_MCS_WorkspacePickTitle"),
            Multiselect = false,
        };
        var dir = WorkspacePathBox.Text.Trim();
        if (dir.Length == 0) dir = _editingProject.WorkspacePath?.Trim() ?? "";
        if (dir.Length > 0 && Directory.Exists(dir)) dlg.InitialDirectory = dir;
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            WorkspacePathBox.Text = dlg.FolderName;
    }

    /// <summary>DataDir приложения — каталог файла SQLite памяти.</summary>
    private string DataDir()
        => Path.GetDirectoryName(_store?.DbPath)
           ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                           "BrainstormBuddy");

    /// <summary>Путь, который реально будет использоваться (пользовательский либо дефолт).</summary>
    private string EffectiveWorkspacePath(MemoryProject p)
    {
        try
        {
            return SpaceWorkspaceResolver.EffectiveWorkspacePath(DataDir(), p,
                _store?.ListProjects(includeArchived: true));
        }
        catch { return p.WorkspacePath ?? ""; }
    }

    /// <summary>«Открыть папку»: создаёт при отсутствии и показывает в Проводнике.</summary>
    private void OnWorkspaceOpen(object sender, RoutedEventArgs e)
    {
        var dir = WorkspacePathBox.Text.Trim();
        if (dir.Length == 0) dir = EffectiveWorkspacePath(_editingProject);
        if (dir.Length == 0) return;
        try
        {
            if (SpaceWorkspaceResolver.EnsureDirectory(dir) && Directory.Exists(dir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"")
                { UseShellExecute = true });
        }
        catch (Exception ex) { Error($"Open workspace failed: {dir}", ex); }
    }

    /// <summary>«Сбросить на стандартную» — возвращает &lt;DataDir&gt;\spaces\&lt;slug&gt;.</summary>
    private void OnWorkspaceReset(object sender, RoutedEventArgs e)
    {
        try
        {
            WorkspacePathBox.Text = SpaceWorkspaceResolver.DefaultWorkspacePath(
                DataDir(), _editingProject, _store?.ListProjects(includeArchived: true));
        }
        catch { /* резолвер не смог — оставляем как есть */ }
    }

    /// <summary>Импорт AGENTS.md / любого .md в playbook (UTF-8, дефолтная папка = WorkspacePath).</summary>
    private void OnPlaybookImport(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = L("L_MCS_PlaybookImportTitle"),
            Filter = L("L_MCS_MdFileFilter"),
            FileName = "AGENTS.md",
        };
        var ws = WorkspacePathBox.Text.Trim();
        if (ws.Length > 0 && Directory.Exists(ws)) dlg.InitialDirectory = ws;
        if (dlg.ShowDialog() != true) return;
        try
        {
            var text = File.ReadAllText(dlg.FileName);
            if (text.Length > SpacePromptBuilder.MaxPlaybookChars)
                text = text[..SpacePromptBuilder.MaxPlaybookChars];
            PlaybookBox.Text = text;
        }
        catch (Exception ex) { Error($"Playbook import '{dlg.FileName}' failed", ex); }
    }

    /// <summary>Экспорт playbook в AGENTS.md (UTF-8, дефолтная папка = WorkspacePath).</summary>
    private void OnPlaybookExport(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = L("L_MCS_PlaybookExportTitle"),
            Filter = L("L_MCS_MdFileFilter"),
            FileName = "AGENTS.md",
        };
        var ws = WorkspacePathBox.Text.Trim();
        if (ws.Length > 0 && Directory.Exists(ws)) dlg.InitialDirectory = ws;
        if (dlg.ShowDialog() != true) return;
        try { File.WriteAllText(dlg.FileName, PlaybookBox.Text ?? ""); }
        catch (Exception ex) { Error($"Playbook export '{dlg.FileName}' failed", ex); }
    }

    /// <summary>Пресет политики: 0-3 — чистый ToJson пресета; 4 — полный (patched preset в текущем JSON).</summary>
    private void OnToolPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents || ToolPresetCombo == null || ToolAllowlistBox == null) return;
        var tag = (ToolPresetCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        var preset = tag switch
        {
            "interview_safe" => SpaceToolPreset.InterviewSafe,
            "work_meeting" => SpaceToolPreset.WorkMeeting,
            "personal_copilot" or "personal_copilot_custom" => SpaceToolPreset.PersonalCopilot,
            _ => SpaceToolPreset.Inherit,
        };
        if (tag == "personal_copilot_custom")
        {
            // «Полный + свои разрешения»: сохраняем уже вписанные allow/deny-списки, меняем только preset.
            try
            {
                var obj = JsonNode.Parse(ToolAllowlistBox.Text) as JsonObject ?? new JsonObject();
                obj["preset"] = SpaceToolPolicy.PresetName(preset);
                ToolAllowlistBox.Text = obj.ToJsonString();
            }
            catch { ToolAllowlistBox.Text = new SpaceToolPolicySpec { Preset = preset }.ToJson(); }
        }
        else
        {
            ToolAllowlistBox.Text = new SpaceToolPolicySpec { Preset = preset }.ToJson();
        }
    }

    // -------- Связанные люди: person_ids/people_names в AutoMatchRulesJson --------

    private void RefreshLinkedPeople()
    {
        _linkedPeople.Clear();
        LinkPersonCombo.Items.Clear();
        if (_store == null) { LinkedPeopleEmpty.Visibility = Visibility.Visible; return; }
        var ids = new List<long>();
        var names = new List<string>();
        try
        {
            if (JsonNode.Parse(_editingProject.AutoMatchRulesJson ?? "") is JsonObject obj)
            {
                if (obj["person_ids"] is JsonArray idsArr)
                    ids = idsArr.Select(n => (int?)n is { } v ? (long)v : 0).Where(v => v > 0).ToList();
                if (obj["people_names"] is JsonArray namesArr)
                    names = namesArr.Select(n => (string?)n ?? "").Where(s => s.Length > 0).ToList();
            }
        }
        catch { /* битый JSON — трактуем как «нет связей» */ }
        var all = _store.ListPeople();
        foreach (var p in all.Where(p => ids.Contains(p.Id) || names.Contains(p.Name, StringComparer.OrdinalIgnoreCase)))
            _linkedPeople.Add(p);
        LinkedPeopleEmpty.Visibility = _linkedPeople.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var p in all.Where(p => _linkedPeople.All(l => l.Id != p.Id)).OrderBy(p => p.Name))
            LinkPersonCombo.Items.Add(p);
        LinkPersonCombo.DisplayMemberPath = "Name";
        if (LinkPersonCombo.Items.Count > 0) LinkPersonCombo.SelectedIndex = 0;
    }

    /// <summary>Пишет _linkedPeople обратно в AutoMatchRulesJson редактируемого проекта (в памяти, до «Сохранить»).</summary>
    private void SaveLinkedPeople()
    {
        try
        {
            var obj = JsonNode.Parse(_editingProject.AutoMatchRulesJson ?? "") as JsonObject ?? new JsonObject();
            obj["person_ids"] = new JsonArray(_linkedPeople.Select(p => JsonValue.Create(p.Id)).ToArray<JsonNode?>());
            obj["people_names"] = new JsonArray(_linkedPeople.Select(p => JsonValue.Create(p.Name)).ToArray<JsonNode?>());
            _editingProject.AutoMatchRulesJson = obj.ToJsonString();
        }
        catch (Exception ex) { Warn($"AutoMatchRulesJson update failed: {ex.Message}"); }
    }

    private void OnLinkPerson(object sender, RoutedEventArgs e)
    {
        if (LinkPersonCombo.SelectedItem is not MemoryPerson p) return;
        _linkedPeople.Add(p);
        SaveLinkedPeople();
        RefreshLinkedPeople();
    }

    private void OnLinkedPersonRemove(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not MemoryPerson p) return;
        var row = _linkedPeople.FirstOrDefault(x => x.Id == p.Id);
        if (row == null) return;
        _linkedPeople.Remove(row);
        SaveLinkedPeople();
        RefreshLinkedPeople();
    }

    private void OnProjectSetActive(object sender, RoutedEventArgs e)
    {
        if (_store == null || ProjectsList.SelectedItem is not ProjectRow row) return;
        try
        {
            _activeProjectId = row.Project.Id;
            if (Application.Current is App app)
            {
                app.Config.Memory.ActiveProjectId = row.Project.Id;
                app.SaveConfigSafe();
            }
            foreach (var p in _projects) p.IsActive = p.Project.Id == _activeProjectId;
            ProjectActiveBtn.IsEnabled = false;
        }
        catch (Exception ex) { Error("SetActiveProject failed", ex); }
    }

    private void OnProjectArchive(object sender, RoutedEventArgs e)
    {
        if (_store == null || ProjectsList.SelectedItem is not ProjectRow row || row.Project.IsSystemArea) return;
        try
        {
            row.Project.Archived = !row.Project.Archived;
            _store.UpsertProject(row.Project);
            RefreshOverlaySpaces();
            RefreshProjects();
            UpdateProjectPanelState();
        }
        catch (Exception ex) { Error($"Archive project #{row.Project.Id} failed", ex); }
    }

    private void OnProjectDelete(object sender, RoutedEventArgs e)
    {
        if (_store == null || ProjectsList.SelectedItem is not ProjectRow row || row.Project.IsSystemArea) return;
        if (AppMessageBox.Show(this, Lf("L_MC_ConfirmDeleteProject", row.Project.Name), L("L_MC_Title"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        try
        {
            _store.DeleteProject(row.Project.Id);
            if (_activeProjectId == row.Project.Id)
            {
                _activeProjectId = null;
                if (Application.Current is App app)
                {
                    app.Config.Memory.ActiveProjectId = null;
                    app.SaveConfigSafe();
                }
            }
            RefreshOverlaySpaces();
            ResetProjectEditor();           // после удаления — пустое состояние, не режим «создание»
            _creatingProject = false;
            RefreshProjects();
            UpdateProjectPanelState();
        }
        catch (Exception ex) { Error($"Delete project #{row.Project.Id} failed", ex); }
    }

    // ------------------------------------------------ Люди --------------------

    private void RefreshPeople()
    {
        if (_store == null) return;
        try
        {
            _people.Clear();
            foreach (var p in _store.ListPeople())
                _people.Add(p);
        }
        catch (Exception ex) { Error("RefreshPeople failed", ex); }
    }

    private void OnPersonSelect(object sender, SelectionChangedEventArgs e)
    {
        if (PeopleList.SelectedItem is not MemoryPerson p) return;
        _editingPerson = p;
        PersonNameBox.Text = p.Name;
        PersonNotesBox.Text = p.Notes;
        PersonDeleteBtn.IsEnabled = true;
    }

    private void OnPersonNew(object sender, RoutedEventArgs e)
    {
        _editingPerson = new MemoryPerson();
        PeopleList.SelectedItem = null;
        PersonNameBox.Text = "";
        PersonNotesBox.Text = "";
        PersonDeleteBtn.IsEnabled = false;
        PersonNameBox.Focus();
    }

    private void OnPersonSave(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var name = PersonNameBox.Text.Trim();
        if (name.Length == 0) return;
        try
        {
            _editingPerson.Name = name;
            _editingPerson.Notes = PersonNotesBox.Text.Trim();
            _store.UpsertPerson(_editingPerson);
            RefreshPeople();
        }
        catch (Exception ex) { Error("UpsertPerson failed", ex); }
    }

    private void OnPersonDelete(object sender, RoutedEventArgs e)
    {
        if (_store == null || PeopleList.SelectedItem is not MemoryPerson p) return;
        if (AppMessageBox.Show(this, Lf("L_MC_ConfirmDeletePerson", p.Name), L("L_MC_Title"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        try
        {
            _store.DeletePerson(p.Id);
            OnPersonNew(sender, e);
            RefreshPeople();
        }
        catch (Exception ex) { Error($"Delete person #{p.Id} failed", ex); }
    }

    /// <summary>«Заполнить из памяти»: извлекает людей из активных фактов
    /// (PeopleAutoSyncService). С LLM — полировка заметок; без API-ключа/сети —
    /// локальный детерминированный режим. Ручные заметки пользователя не затираются.</summary>
    private async void OnPersonSync(object sender, RoutedEventArgs e)
    {
        if (_store == null || _peopleSyncing) return;
        _peopleSyncing = true;
        PersonSyncBtn.IsEnabled = false;
        PersonSyncProgress.Visibility = Visibility.Visible;
        StatusBar.Text = L("L_MCP_Syncing");
        try
        {
            IApiClient? api = null;
            var app = App.Current;
            if (app?.ApiClient != null && app.Config != null)
            {
                try { api = ResolveMemoryApiClient.Resolve(app.Config, app.ApiClient, _log ?? app.Logger); }
                catch { api = app.ApiClient; }
            }
            var svc = new PeopleAutoSyncService(api, _log);
            var res = await Task.Run(() => svc.SyncFromMemoryWithLlmAsync(_store))
                .ConfigureAwait(true);
            RefreshPeople();
            StatusBar.Text = Lf("L_MCP_SyncDoneFmt", res.Created, res.Updated);
        }
        catch (Exception ex)
        {
            Error("People sync failed", ex);
            StatusBar.Text = L("L_MCP_SyncFailed");
        }
        finally
        {
            _peopleSyncing = false;
            PersonSyncProgress.Visibility = Visibility.Collapsed;
            PersonSyncBtn.IsEnabled = true;
        }
    }
    private bool _peopleSyncing;

    // ------------------------------------------------ Fact-job карточка -------

    /// <summary>App.FactJobChanged прилетает с фон-потока → маршалим на UI.</summary>
    private void OnFactJobChanged(FactJob job)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _factJob = job;
            RefreshFactJobCard();
            // BB-059 #18/#17: после завершения экстракции факты/люди уже в базе —
            // обновляем вкладку и список людей, чтобы фильтр видел новые связи.
            if (job.Status is not (FactJobStatus.Queued or FactJobStatus.Running))
            {
                if (MainTabs?.SelectedItem is TabItem { } tab && ReferenceEquals(tab, FactsTab))
                    RefreshFacts();
                else
                    RefreshLookups();
            }
        }));
    }

    /// <summary>
    /// Отрисовать карточку последнего fact-job'а на вкладке «Задачи»: живой %
    /// (RequestsDone/RequestsPlanned), имя файла, стоп-кнопка, текст состояния,
    /// причина ошибки. Пусто — карточка скрыта; Done/NoFacts/PendingReview скрывают её.
    /// </summary>
    private void RefreshFactJobCard()
    {
        var job = _factJob;
        if (job == null)
        {
            try { job = App.Current?.Attachments?.ListFactJobs().FirstOrDefault(); }
            catch { /* attachments.db недоступна — карточку просто прячем */ }
            _factJob = job;
        }

        if (job == null || job.Status is FactJobStatus.Done or FactJobStatus.NoFacts
                or FactJobStatus.PendingReview)
        {
            FactJobCard.Visibility = Visibility.Collapsed;
            return;
        }

        FactJobCard.Visibility = Visibility.Visible;

        // Имя файла — из attachments.db (FactJob хранит только DocumentId).
        var name = job.DocumentId;
        try
        {
            var doc = App.Current?.Attachments?.Get(job.DocumentId);
            if (!string.IsNullOrWhiteSpace(doc?.DisplayName)) name = doc!.DisplayName;
        }
        catch { /* best effort — остаётся id */ }
        FactJobTitle.Text = name;

        FactJobProgress.IsIndeterminate = job.Status == FactJobStatus.Running && job.RequestsPlanned <= 0;
        FactJobProgress.Value = job.RequestsPlanned > 0
            ? Math.Clamp((double)job.RequestsDone / job.RequestsPlanned, 0, 1)
            : 0;

        // Подпись статуса + доп.строка. Verify-mode → «На проверке: N» (не «сохранено»).
        FactJobStatusText.Text = job.Status switch
        {
            FactJobStatus.Queued => L("L_Att_FactsQueued"),
            FactJobStatus.Running when job.RequestsDone > 0 && job.RequestsPlanned > 0 =>
                // §6.1: процент + части + сохранённые факты («44% · обработано 4 из 9…»).
                Lf("L_MC_FactJob_RunningFullFmt",
                    job.RequestsDone * 100 / job.RequestsPlanned,
                    job.RequestsDone, job.RequestsPlanned, job.FactsSaved),
            // До первого ответа — «Обрабатываю часть 1 из N», не висим на «Запрос 0/N».
            FactJobStatus.Running when job.RequestsPlanned > 0 =>
                Lf("L_MC_FactJob_PartFmt", job.RequestsDone + 1, job.RequestsPlanned),
            FactJobStatus.Running => L("L_MC_FactJob_Starting"),
            FactJobStatus.Interrupted => L("L_Att_FactsInterrupted"),
            // §6.1: ошибка — какая часть не дошла + сколько фактов уже сохранено.
            FactJobStatus.Error => job.RequestsDone > 0
                ? Lf("L_MC_FactJob_ErrorFullFmt",
                    job.RequestsDone + 1, job.RequestsPlanned, job.FactsSaved, job.Error ?? "")
                : Lf("L_Att_FactsErrorFmt", job.Error ?? ""),
            FactJobStatus.Canceled => Lf("L_MC_FactJob_StoppedFmt",
                job.RequestsDone, job.RequestsPlanned, job.FactsSaved),
            _ => job.Status.ToString(),
        };

        // Verify-mode: промежуточные факты лежат «на проверке», а не «сохранено».
        if (job.Status == FactJobStatus.Running && job.FactsPending > 0)
            FactJobStatusText.Text += $" · {Lf("L_Att_FactsPendingReviewFmt", job.FactsPending)}";

        // Доп. строка ошибки — когда статус сам по себе её не показывает (причину держим видимой).
        var showError = !string.IsNullOrWhiteSpace(job.Error) && job.Status != FactJobStatus.Error;
        FactJobError.Visibility = showError ? Visibility.Visible : Visibility.Collapsed;
        FactJobError.Text = showError ? job.Error : "";

        // Остановить — для активных. Продолжить (Canceled) / Повторить (Error) — возобновляют
        // с RequestsDone: завершённые части повторно не отправляются, факты не дублируются.
        FactJobStopBtn.IsEnabled = job.Status is FactJobStatus.Queued
            or FactJobStatus.Running or FactJobStatus.Interrupted;
        FactJobStopBtn.Tag = job.Id;

        var canResume = job.Status is FactJobStatus.Canceled or FactJobStatus.Error;
        FactJobResumeBtn.Visibility = canResume ? Visibility.Visible : Visibility.Collapsed;
        if (canResume)
        {
            FactJobResumeBtn.Content = job.Status == FactJobStatus.Error
                ? L("L_MC_FactJob_Retry") : L("L_MC_FactJob_Resume");
            FactJobResumeBtn.IsEnabled = true;
            FactJobResumeBtn.Tag = job.Id;
        }
    }

    /// <summary>«Продолжить» (Canceled) / «Повторить» (Error): job → Queued, RequestsDone
    /// сохраняется — экстрактор доедет с неотправленной части (см. AttachmentFactExtractor).</summary>
    private void OnFactJobResume(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not long jobId) return;
        FactJobResumeBtn.IsEnabled = false;
        try
        {
            var app = App.Current;
            if (app == null) return;
            var job = app.Attachments?.ListFactJobs().FirstOrDefault(j => j.Id == jobId);
            if (job == null) return;
            var resumed = job with { Status = FactJobStatus.Queued, Error = null };
            app.Attachments?.UpdateFactJob(resumed);
            _factJob = resumed;   // карточка сразу показывает «В очереди»
            app.KickFactWorker();
            RefreshFactJobCard();
        }
        catch (Exception ex) { Error($"ResumeFactJob #{jobId} failed", ex); }
    }

    private async void OnFactJobStop(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not long jobId) return;
        FactJobStopBtn.IsEnabled = false;
        try
        {
            var app = App.Current;
            if (app != null)
                await app.CancelFactJobAsync(jobId); // seam: App.CancelFactJobAsync (интегратор)
            RefreshFactJobCard();
        }
        catch (Exception ex) { Error($"CancelFactJob #{jobId} failed", ex); }
    }

    // ------------------------------------------------ Задачи (джобы) ----------

    private void RefreshJobs()
    {
        if (_store == null) return;
        try
        {
            _jobs.Clear();
            foreach (var j in _store.ListJobs(null, 200).OrderByDescending(j => j.Id))
            {
                var meta = $"#{j.Id} · {Lf("L_MC_Job_AttemptsFmt", j.Attempts)} · " +
                           j.CreatedAtUtc.ToLocalTime().ToString("d MMM HH:mm", CultureInfo.CurrentUICulture);
                if (j.RunAfterUtc is { } ra)
                    meta += $" · → {ra.ToLocalTime():HH:mm}";
                _jobs.Add(new JobRow(j, meta));
            }
            JobsEmpty.Visibility = _jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) { Error("RefreshJobs failed", ex); }
    }

    private void OnJobsRefresh(object sender, RoutedEventArgs e) { RefreshJobs(); RefreshStatusBar(); }

    private void OnJobRetry(object sender, RoutedEventArgs e)
    {
        if (_store == null || (sender as FrameworkElement)?.DataContext is not JobRow row) return;
        try
        {
            _store.RetryJob(row.Job.Id);
            _log?.Info($"Job #{row.Job.Id} ({row.Job.Kind}) requeued from Memory Center", LogCategory);
            RefreshJobs();
        }
        catch (Exception ex) { Error($"RetryJob #{row.Job.Id} failed", ex); }
    }

    private void OnJobsClearFailed(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        try
        {
            var n = _store.DeleteJobsByStatus("failed");
            _log?.Info($"Deleted {n} failed jobs from Memory Center", LogCategory);
            RefreshJobs();
            RefreshStatusBar();
        }
        catch (Exception ex) { Error("DeleteJobsByStatus failed", ex); }
    }

    // ------------------------------------------------ row VMs -----------------

    /// <summary>Строка факта: модель + предвычисленные локализованные подписи.</summary>
    public sealed class FactRow : INotifyPropertyChanged
    {
        public MemoryItem Item { get; }
        public string TypeName { get; }
        public string ScopeBadge { get; }
        public string MetaText { get; }
        public string Tags { get; }
        public bool HasTags => Tags.Length > 0;

        private bool _isEditing;
        public bool IsEditing
        {
            get => _isEditing;
            set { _isEditing = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEditing))); }
        }

        private string _editText = "";
        public string EditText
        {
            get => _editText;
            set { _editText = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EditText))); }
        }

        public FactRow(MemoryItem item, string typeName, string scopeBadge, string meta, string tags = "")
        {
            Item = item;
            TypeName = typeName;
            ScopeBadge = scopeBadge;
            MetaText = meta;
            Tags = tags;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public sealed class MeetingRow
    {
        public MemoryMeeting Meeting { get; }
        /// <summary>BB-060: осмысленный титул (journal-sidecar → не-плейсхолдер → дата).</summary>
        public string Title { get; }
        public string MetaText { get; }
        /// <summary>BB-083: бейдж пространства встречи («Сфера: Здоровье» / «NDA …»).</summary>
        public string SpaceBadge { get; }
        public bool HasSummary => Meeting.Summary.Length > 0;
        public MeetingRow(MemoryMeeting m, string title, string meta, string spaceBadge = "") { Meeting = m; Title = title; MetaText = meta; SpaceBadge = spaceBadge; }
        public override string ToString() => $"{Title} · {SpaceBadge} · {MetaText}";
    }

    public sealed class ProjectRow : INotifyPropertyChanged
    {
        public MemoryProject Project { get; }
        private bool _isActive;
        public bool IsActive
        {
            get => _isActive;
            set { _isActive = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive))); }
        }
        /// <summary>BB-083: «Сфера жизни» / «Проект» + NDA-маркер; для бейджа под именем в списке.</summary>
        public string RowMeta
        {
            get
            {
                var kind = L(Project.IsSystemArea ? "L_MCS_KindArea" : (Project.Kind == "life_area" ? "L_MCS_KindAreaShort" : "L_MCS_KindProject"));
                return Project.IsIsolated ? $"{kind} · NDA" : kind;
            }
        }
        /// <summary>Строка «Фактов: N · Тредов: M · Активность: дата» под именем.</summary>
        public string Meta { get; }
        public ProjectRow(MemoryProject p, bool isActive, string meta = "") { Project = p; _isActive = isActive; Meta = meta; }
        public override string ToString() => $"{Project.Name} · {RowMeta}";
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public sealed class JobRow
    {
        public MemoryJob Job { get; }
        public string MetaText { get; }
        public bool HasError => !string.IsNullOrEmpty(Job.Error);
        public bool CanRetry => Job.Status is "failed" or "running" or "pending";
        public JobRow(MemoryJob j, string meta) { Job = j; MetaText = meta; }
        public override string ToString() => $"{Job.Kind} · {Job.Status} · {MetaText}";
    }
}

/// <summary>Inverse of BooleanToVisibilityConverter (true → Collapsed).</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is not Visibility.Visible;
}

/// <summary>
/// Цвет чипа по типу memory item (theme brushes — смена темы подхватывается).
/// ConverterParameter: "bg" — приглушённый фон плашки, "fg" — текст (всегда белый на цвете), иначе сама кисть.
/// </summary>
public sealed class MemoryTypeBrushConverter : IValueConverter
{
    private static readonly Dictionary<MemoryItemType, string> Map = new()
    {
        [MemoryItemType.Decision] = "AccentBrush",
        [MemoryItemType.ActionItem] = "WarnBrush",
        [MemoryItemType.Fact] = "TextMutedBrush",
        [MemoryItemType.Preference] = "SuccessBrush",
        [MemoryItemType.Constraint] = "AccentSoftBrush",
        [MemoryItemType.Deadline] = "ErrorBrush",
        [MemoryItemType.OpenQuestion] = "AccentSoftBrush",
        [MemoryItemType.Risk] = "ErrorBrush",
        [MemoryItemType.Idea] = "BoltBrush",
        [MemoryItemType.Correction] = "AccentBrush",
        [MemoryItemType.PersonFact] = "AccentSoftBrush",
        [MemoryItemType.ProjectFact] = "AccentBrush",
    };
    /// <summary>Контрастная заливка под белый текст: множительный даунскейл
    /// цвета к чёрному, пока контраст с белым не достигнет 4.5 (WCAG AA).
    /// Детерминировано для обеих тем, без пер-брашевых таблиц. Не Solid —
    /// возвращает нейтральный slate #3a4a68 (белый читается в обеих темах).</summary>
    private static Brush BadgeFill(Brush src)
    {
        if (src is not SolidColorBrush scb)
            return new SolidColorBrush(Color.FromRgb(0x3a, 0x4a, 0x68));
        var c = scb.Color;
        for (var k = 0; k < 24 && ContrastWhite(c) < 4.5; k++)
            c = Color.FromRgb(
                (byte)Math.Round(c.R * 0.82, MidpointRounding.AwayFromZero),
                (byte)Math.Round(c.G * 0.82, MidpointRounding.AwayFromZero),
                (byte)Math.Round(c.B * 0.82, MidpointRounding.AwayFromZero));
        return new SolidColorBrush(c);
    }

    private static double ContrastWhite(Color c)
    {
        var l = 0.2126 * Srgb(c.R) + 0.7152 * Srgb(c.G) + 0.0722 * Srgb(c.B);
        return 1.05 / (l + 0.05);
    }

    private static double Srgb(byte v)
    {
        var s = v / 255.0;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var key = value is MemoryItemType t && Map.TryGetValue(t, out var k) ? k : "TextMutedBrush";
        var brush = Application.Current?.TryFindResource(key) as Brush
                    ?? System.Windows.Media.Brushes.Gray;
        var mode = parameter as string;
        // BB-059 #1: белый текст на 18%-тонировке нечитаем в обеих темах —
        // подпись белая на контрастно тёмной заливке оттенка типа.
        if (mode == "fg")
            return System.Windows.Media.Brushes.White;
        if (mode == "bg")
            return BadgeFill(brush);
        return brush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Цвет чипа по статусу mem_job: pending/running/completed/failed.</summary>
public sealed class MemoryJobStatusBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var key = (value as string) switch
        {
            "pending" => "AccentSoftBrush",
            "running" => "WarnBrush",
            "completed" => "SuccessBrush",
            "failed" => "ErrorBrush",
            _ => "TextMutedBrush",
        };
        var brush = Application.Current?.TryFindResource(key) as Brush
                    ?? System.Windows.Media.Brushes.Gray;
        var mode = parameter as string;
        // BB-059 #1: белый текст на 18%-подложке нечитаем (особенно в Light);
        // чип-конвенция центра памяти — насыщенный цвет статуса на той же тонировке.
        if (mode == "fg")
            return brush;
        if (mode == "bg")
        {
            var clone = brush.Clone();
            clone.Opacity = 0.18;
            return clone;
        }
        return brush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
