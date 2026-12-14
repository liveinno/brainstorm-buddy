using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using BrainstormBuddy.Memory;
using BrainstormBuddy.Routines;
using BrainstormBuddy.Tools;
using BrainstormBuddy.Tools.Impl;
using CheckBox = System.Windows.Controls.CheckBox;

namespace BrainstormBuddy;

/// <summary>
/// Вкладка «Расписания» (BB-083 этап D): список ScheduledRoutine + встроенный
/// «Утренний бриф», редактор задания и журнал RoutineRuns.
///
/// Источник данных — <see cref="RoutineStore"/> поверх общего memory.db. Чтобы
/// вкладка работала и до интеграции планировщика в App, используется пара
/// статических хуков: <see cref="RoutineStoreProvider"/> (App отдаёт живой стор,
/// иначе открываем свой экземпляр на memory.db) и <see cref="RunRoutineNowHandler"/>
/// («Запустить сейчас» → RoutineSchedulerService.RunNowAsync; без хендлера
/// кнопка честно отключена). Тексты — встроенные RU-строки, как у StorageTab.
/// </summary>
public partial class SettingsWindow
{
    /// <summary>Провайдер живого RoutineStore (подключает App при интеграции
    /// RoutineSchedulerService). null → вкладка открывает собственный стор на
    /// memory.db (данные те же — общий файл и схема v4).</summary>
    public static Func<RoutineStore?>? RoutineStoreProvider { get; set; }

    /// <summary>«Запустить сейчас»: App отдаёт планировщик
    /// (routineId, ct) → RoutineRun. null → кнопка выключена с подсказкой.</summary>
    public static Func<long, CancellationToken, Task<RoutineRun?>>? RunRoutineNowHandler { get; set; }

    /// <summary>Провайдер живого каталога инструментов App для динамического пикера
    /// «Разрешённые инструменты» (BB-083 fix): null → фолбэк на базовый список.
    /// Возвращает актуальный каталог на момент заполнения редактора.</summary>
    public static Func<IBuddyToolCatalog?>? RoutineToolCatalogProvider { get; set; }

    /// <summary>Кэш чекбоксов пикера: модельное имя инструмента → CheckBox.</summary>
    private readonly Dictionary<string, CheckBox> _routineToolChecks =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>BB-2.60: AllowedToolsJson на момент загрузки редактора. Если
    /// выбор инструментов НЕ трогали, при сохранении вернём его как есть —
    /// иначе пустой чек-лист «наследует всё» (null) перезаписывался бы
    /// «без инструментов» при любом сохранении остальных полей.</summary>
    private string? _routineToolsOriginalJson;

    /// <summary>BB-2.60: true после первого ручного изменения чекбоксов.
    /// Отличает «не трогали → сохранить исходное» от «осознанно сняли все →
    /// без инструментов» (deny по всем группам, RoutineToolSelection).</summary>
    private bool _routineToolSelectionDirty;

    private RoutineStore? _routineStore;
    private bool _routineStoreOwned;
    private bool _routinesLoaded;
    private bool _routinePopulating;
    private bool _editingNewRoutine;

    // ---------------- жизненный цикл ----------------

    /// <summary>Инициализация вкладки: дефолты редактора + ленивая загрузка при первом открытии.</summary>
    private void InitRoutinesTab()
    {
        if (_routinesLoaded) return;
        _routinesLoaded = true;
        _routinePopulating = true;
        try
        {
            RoutineScheduleKindCombo.SelectedValue = "daily";
            RoutineTimeBox.ItemsSource = BuildRoutineTimePresets();
            RoutineChannelCombo.SelectedValue = "both";
            SetSchedulePanels();
        }
        finally { _routinePopulating = false; }
        PopulateRoutineEditor(null);
        if (RoutinesTab.IsSelected)
            EnsureRoutinesTabLoaded();
    }

    /// <summary>Ленивая загрузка при каждом открытии вкладки (свежие пространства и журнал).</summary>
    private void EnsureRoutinesTabLoaded()
    {
        _routinePopulating = true;
        try { RefreshRoutineSpaces(); }
        finally { _routinePopulating = false; }
        _ = RefreshRoutinesAsync();
    }

    /// <summary>Dispose собственного RoutineStore при закрытии окна (вызывается из OnClosed).</summary>
    private void DisposeRoutinesTab()
    {
        if (!_routineStoreOwned) return;
        try { _routineStore?.Dispose(); }
        catch (Exception ex) { App.Current.Logger?.Warn("routine store dispose: " + ex.Message, "Routines"); }
        _routineStore = null;
        _routineStoreOwned = false;
    }

    /// <summary>Стор: живой экземпляр App через <see cref="RoutineStoreProvider"/> или свой на memory.db.</summary>
    private RoutineStore? ResolveRoutineStore()
    {
        try
        {
            var provided = RoutineStoreProvider?.Invoke();
            if (provided != null) return provided;
        }
        catch (Exception ex)
        {
            App.Current.Logger?.Warn("routine store provider failed: " + ex.Message, "Routines");
        }

        if (_routineStore == null)
        {
            try
            {
                var dir = App.Current?.AppDataDir;
                if (string.IsNullOrEmpty(dir)) return null;
                _routineStore = new RoutineStore(Path.Combine(dir, "memory.db"), App.Current?.Logger);
                _routineStoreOwned = true;
            }
            catch (Exception ex)
            {
                App.Current.Logger?.Warn("routine store open failed: " + ex.Message, "Routines");
                return null;
            }
        }
        return _routineStore;
    }

    // ---------------- список расписаний ----------------

    private async Task RefreshRoutinesAsync(long? selectRoutineId = null)
    {
        var store = ResolveRoutineStore();
        if (store == null)
        {
            RoutinesList.Items.Clear();
            RoutinesEmptyText.Text = App.TT("L_Routine_StoreUnavailable", "Хранилище расписаний недоступно.");
            RoutinesEmptyText.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            // Идемпотентный сидинг: «Утренний бриф» всегда виден в списке.
            var builtIn = await store.EnsureDefaultMorningBriefAsync();
            var routines = await store.ListRoutinesAsync();
            var names = routines.ToDictionary(r => r.Id, r => r.Name);
            var selectedId = selectRoutineId ?? (RoutinesList.SelectedItem as RoutineVm)?.Routine.Id;

            _routinePopulating = true;
            try
            {
                RoutinesList.Items.Clear();
                foreach (var r in routines.OrderByDescending(x => x.Kind == RoutineKind.MorningBrief)
                                          .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                {
                    RoutinesList.Items.Add(RoutineVm.FromRoutine(r, SpaceName(r.SpaceId)));
                    if (r.Id == selectedId)
                        RoutinesList.SelectedIndex = RoutinesList.Items.Count - 1;
                }
            }
            finally { _routinePopulating = false; }

            RoutinesEmptyText.Visibility = RoutinesList.Items.Count == 0
                ? Visibility.Visible : Visibility.Collapsed;

            var selected = RoutinesList.SelectedItem as RoutineVm;
            PopulateRoutineEditor(selected?.Routine);
            RoutineRunOutputBox.Clear();
            RoutineRunSearchUsageText.Visibility = Visibility.Collapsed;
            await RefreshRoutineRunsAsync(selected?.Routine.Id, names);
            UpdateRoutineButtons(selected?.Routine);
        }
        catch (Exception ex)
        {
            App.Current.Logger?.Warn("routines refresh failed: " + ex.Message, "Routines");
        }
    }

    private void RefreshRoutineSpaces()
    {
        // ItemsSource заменяем под выбранным Id — SelectedItem иначе теряется.
        var prevId = (RoutineSpaceCombo.SelectedItem as RoutineSpaceOption)?.Id;
        var options = new List<RoutineSpaceOption> { new(null, App.TT("L_Routine_CommonChat", "Общий чат")) };
        try
        {
            var store = App.Current?.MemoryStore;
            if (store != null)
                foreach (var p in store.ListProjects())
                    options.Add(new RoutineSpaceOption(p.Id, p.Name));
        }
        catch (Exception ex)
        {
            App.Current.Logger?.Warn("routine spaces list failed: " + ex.Message, "Routines");
        }
        RoutineSpaceCombo.ItemsSource = options;
        RoutineSpaceCombo.SelectedItem = options.FirstOrDefault(o => o.Id == prevId)
            ?? options[0];
    }

    private string SpaceName(long? spaceId)
    {
        if (spaceId == null) return App.TT("L_Routine_CommonChat", "Общий чат");
        try
        {
            var p = App.Current?.MemoryStore?.ListProjects(includeArchived: true)
                .FirstOrDefault(x => x.Id == spaceId.Value);
            return p?.Name ?? $"#{spaceId.Value}";
        }
        catch { return $"#{spaceId.Value}"; }
    }

    // ---------------- редактор ----------------

    private void PopulateRoutineEditor(ScheduledRoutine? r)
    {
        _routinePopulating = true;
        try
        {
            RoutineNameBox.Text = r?.Name ?? "";
            RoutineEnabledCheck.IsChecked = r?.Enabled ?? true;
            RoutineCatchUpCheck.IsChecked = r?.CatchUpMissedToday ?? true;
            RoutineKindText.Text = r is { Kind: RoutineKind.MorningBrief }
                ? App.TT("L_Routine_KindBrief", "Утренний бриф (встроенный)")
                : App.TT("L_Routine_KindCustom", "Пользовательское");
            RoutineScheduleKindCombo.SelectedValue = RoutineDbNames.ToDb(
                r?.ScheduleKind ?? RoutineScheduleKind.Daily);
            RoutineTimeBox.Text = string.IsNullOrWhiteSpace(r?.TimeLocal) ? "06:00" : r!.TimeLocal;
            RoutineDatePicker.SelectedDate =
                r != null && r.ParseDateLocal() is { } d ? d.ToDateTime(TimeOnly.MinValue) : null;
            RoutineIntervalBox.Text = (r?.IntervalMinutes ?? 60).ToString(CultureInfo.InvariantCulture);

            var days = new HashSet<int>(r?.ParseDaysOfWeek() ?? Array.Empty<int>());
            RoutineDay1.IsChecked = days.Contains(1); RoutineDay2.IsChecked = days.Contains(2);
            RoutineDay3.IsChecked = days.Contains(3); RoutineDay4.IsChecked = days.Contains(4);
            RoutineDay5.IsChecked = days.Contains(5); RoutineDay6.IsChecked = days.Contains(6);
            RoutineDay7.IsChecked = days.Contains(7);

            // «Общий чат» (Id=null) — SelectedItem, т.к. SelectedValue(null) не сопоставляется.
            var spaceId = r?.SpaceId;
            RoutineSpaceCombo.SelectedItem = (RoutineSpaceCombo.ItemsSource as IEnumerable<RoutineSpaceOption>)
                ?.FirstOrDefault(o => o.Id == spaceId)
                ?? (RoutineSpaceCombo.ItemsSource as IEnumerable<RoutineSpaceOption>)?.FirstOrDefault();
            RoutineChannelCombo.SelectedValue = RoutineDbNames.ToDb(
                r?.DeliveryChannel ?? RoutineDeliveryChannel.Both);
            RoutineDedupCheck.IsChecked = r?.DedupEnabled == true;
            RoutinePromptBox.Text = r?.PromptText ?? "";
            RoutinePromptHint.Text = r is { Kind: RoutineKind.MorningBrief }
                ? App.TT("L_Routine_PromptHintBrief", "Дополнительные акценты для сводки (необязательно): например, «упоминай дедлайны клиентов».")
                : App.TT("L_Routine_PromptHintCustom", "Что делает задание, например: «Проверь свежие вакансии по списку и пришли выжимку».");

            var tools = r == null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "memory_search", "web_search" }
                : DeserializeTools(r.AllowedToolsJson);
            _routineToolsOriginalJson = r?.AllowedToolsJson;
            _routineToolSelectionDirty = r == null;
            EnsureRoutineToolPicker(tools);

            RoutineMaxStepsBox.Text = (r?.MaxSteps ?? 50).ToString(CultureInfo.InvariantCulture);
            RoutineTimeoutBox.Text = (r?.TimeoutSec ?? 300).ToString(CultureInfo.InvariantCulture);
            PopulateRoutinePaidSearchEditor(r);
            RoutineSaveStatusText.Text = "";
        }
        finally
        {
            _routinePopulating = false;
            SetSchedulePanels();
        }
    }

    private void SetSchedulePanels()
    {
        var kind = RoutineDbNames.ScheduleFromDb(RoutineScheduleKindCombo.SelectedValue as string);
        RoutineTimePanel.Visibility = kind == RoutineScheduleKind.IntervalMinutes
            ? Visibility.Collapsed : Visibility.Visible;
        RoutineDatePicker.Visibility = kind == RoutineScheduleKind.OneTime
            ? Visibility.Visible : Visibility.Collapsed;
        RoutineDaysPanel.Visibility = kind == RoutineScheduleKind.Weekdays
            ? Visibility.Visible : Visibility.Collapsed;
        RoutineIntervalPanel.Visibility = kind == RoutineScheduleKind.IntervalMinutes
            ? Visibility.Visible : Visibility.Collapsed;
        RoutineCatchUpCheck.Visibility = kind == RoutineScheduleKind.IntervalMinutes
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateRoutineButtons(ScheduledRoutine? r)
    {
        var isBuiltIn = r?.Kind == RoutineKind.MorningBrief;
        RoutineRunNowBtn.IsEnabled = r != null && RunRoutineNowHandler != null;
        RoutineRunNowBtn.ToolTip = RunRoutineNowHandler == null
            ? App.TT("L_Routine_RunNowUnavailableTt", "Планировщик ещё не подключён (интеграция App)")
            : App.TT("L_Routine_RunNowTt", "Выполнить задание сейчас, вне расписания");
        RoutineDeleteBtn.IsEnabled = r != null && !isBuiltIn;
        RoutineDeleteBtn.ToolTip = isBuiltIn
            ? App.TT("L_Routine_DeleteBuiltinTt", "Встроенный бриф удалить нельзя — можно только выключить") : null;
    }

    // ---------------- журнал запусков ----------------

    private async Task RefreshRoutineRunsAsync(long? routineId, Dictionary<long, string>? names)
    {
        var store = ResolveRoutineStore();
        if (store == null)
        {
            RoutineRunsList.Items.Clear();
            RoutineRunsEmptyText.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            var runs = await store.ListRecentRunsAsync(routineId, limit: 20);
            names ??= new Dictionary<long, string>();
            RoutineRunsList.Items.Clear();
            foreach (var run in runs)
            {
                if (!names.TryGetValue(run.RoutineId, out var name))
                    name = $"#{run.RoutineId}";
                RoutineRunsList.Items.Add(RoutineRunVm.FromRun(run, name));
            }
            RoutineRunsEmptyText.Visibility = RoutineRunsList.Items.Count == 0
                ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            App.Current.Logger?.Warn("routine runs refresh failed: " + ex.Message, "Routines");
        }
    }

    // ---------------- обработчики ----------------

    private void OnRoutineRefresh(object sender, RoutedEventArgs e)
        => _ = RefreshRoutinesAsync();

    private void OnRoutineSelected(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_routinePopulating) return;
        var r = (RoutinesList.SelectedItem as RoutineVm)?.Routine;
        _editingNewRoutine = false;
        PopulateRoutineEditor(r);
        UpdateRoutineButtons(r);
        var names = RoutinesList.Items.OfType<RoutineVm>()
            .ToDictionary(x => x.Routine.Id, x => x.Routine.Name);
        _ = RefreshRoutineRunsAsync(r?.Id, names);
        RoutineRunOutputBox.Clear();
        RoutineRunSearchUsageText.Visibility = Visibility.Collapsed;
    }

    private void OnRoutineAdd(object sender, RoutedEventArgs e)
    {
        _editingNewRoutine = true;
        RoutinesList.SelectedItem = null;
        PopulateRoutineEditor(null);
        UpdateRoutineButtons(null);
        RoutineNameBox.Focus();
    }

    private void OnRoutineScheduleKindChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_routinePopulating)
            SetSchedulePanels();
    }

    private async void OnRoutineEnabledToggle(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not System.Windows.Controls.CheckBox { Tag: RoutineVm vm } cb) return;
        var store = ResolveRoutineStore();
        if (store == null) return;
        try
        {
            var enabled = cb.IsChecked == true;
            await store.SetRoutineEnabledFromEditorAsync(vm.Routine.Id, enabled);
            vm.Routine.Enabled = enabled;
            vm.Enabled = vm.Routine.Enabled;
            if (ReferenceEquals(vm, RoutinesList.SelectedItem))
                RoutineEnabledCheck.IsChecked = enabled;
        }
        catch (Exception ex)
        {
            App.Current.Logger?.Warn("routine toggle failed: " + ex.Message, "Routines");
        }
    }

    private async void OnRoutineSave(object sender, RoutedEventArgs e)
    {
        var store = ResolveRoutineStore();
        if (store == null)
        {
            RoutineSaveStatusText.Text = App.TT("L_Routine_StoreUnavailable", "Хранилище расписаний недоступно.");
            return;
        }

        var name = RoutineNameBox.Text.Trim();
        if (name.Length == 0)
        {
            RoutineSaveStatusText.Text = App.TT("L_Routine_ErrName", "Введите название задания.");
            return;
        }

        var scheduleKind = RoutineDbNames.ScheduleFromDb(RoutineScheduleKindCombo.SelectedValue as string);
        var timeLocal = RoutineTimeBox.Text.Trim();
        if (scheduleKind != RoutineScheduleKind.IntervalMinutes)
        {
            if (string.IsNullOrEmpty(timeLocal)) timeLocal = "06:00";
            if (!TimeOnly.TryParse(timeLocal, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                RoutineSaveStatusText.Text = App.TT("L_Routine_ErrTime", "Время в формате ЧЧ:мм, например 06:00.");
                return;
            }
        }

        var interval = 0;
        if (scheduleKind == RoutineScheduleKind.IntervalMinutes)
        {
            if (!int.TryParse(RoutineIntervalBox.Text, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out interval) || interval < 5 || interval > 1440)
            {
                RoutineSaveStatusText.Text = App.TT("L_Routine_ErrInterval", "Интервал в минутах: от 5 до 1440.");
                return;
            }
        }

        var daysText = "";
        if (scheduleKind == RoutineScheduleKind.Weekdays)
        {
            var days = CheckedRoutineDays();
            if (days.Count == 0)
            {
                RoutineSaveStatusText.Text = App.TT("L_Routine_ErrDays", "Отметьте дни недели.");
                return;
            }
            daysText = days.Count == 7 ? "" : string.Join(',', days);
        }

        var dateText = "";
        if (scheduleKind == RoutineScheduleKind.OneTime)
        {
            if (RoutineDatePicker.SelectedDate is not { } picked)
            {
                RoutineSaveStatusText.Text = App.TT("L_Routine_ErrDate", "Выберите дату разового запуска.");
                return;
            }
            dateText = DateOnly.FromDateTime(picked).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (!int.TryParse(RoutineMaxStepsBox.Text, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var maxSteps) || maxSteps < 1)
        {
            RoutineSaveStatusText.Text = App.TT("L_Routine_ErrMaxSteps", "Лимит шагов: целое число от 1, без верхней границы.");
            return;
        }
        if (!int.TryParse(RoutineTimeoutBox.Text, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var timeout) || timeout < 5)
        {
            RoutineSaveStatusText.Text = App.TT("L_Routine_ErrTimeout", "Таймаут: целое число от 5 секунд, без верхней границы.");
            return;
        }

        var previous = _editingNewRoutine ? null : (RoutinesList.SelectedItem as RoutineVm)?.Routine;
        if (!TryReadRoutinePaidSearchEditor(previous, out var paidSearch)) return;
        var routine = new ScheduledRoutine
        {
            Id = previous?.Id ?? 0,
            Kind = previous?.Kind ?? RoutineKind.Custom,
        };

        routine.Name = name;
        routine.Enabled = RoutineEnabledCheck.IsChecked == true;
        routine.ScheduleKind = scheduleKind;
        routine.TimeLocal = timeLocal;
        routine.DaysOfWeek = daysText;
        routine.IntervalMinutes = scheduleKind == RoutineScheduleKind.IntervalMinutes ? interval : 0;
        routine.DateLocal = scheduleKind == RoutineScheduleKind.OneTime ? dateText : "";
        routine.CatchUpMissedToday = RoutineCatchUpCheck.IsChecked == true;
        routine.SpaceId = (RoutineSpaceCombo.SelectedItem as RoutineSpaceOption)?.Id;
        routine.DeliveryChannel = RoutineDbNames.ChannelFromDb(RoutineChannelCombo.SelectedValue as string);
        routine.PromptText = RoutinePromptBox.Text.Trim();
        routine.AllowedToolsJson = _routineToolSelectionDirty
            ? SerializeTools()
            : _routineToolsOriginalJson;
        routine.MaxSteps = maxSteps;
        routine.TimeoutSec = timeout;
        routine.DedupEnabled = RoutineDedupCheck.IsChecked == true;

        var paidSearchChanged = paidSearch != (previous?.PaidSearch ?? RoutinePaidSearchSettings.Default);
        if (paidSearch.CanSpend && (paidSearchChanged || previous is null || !previous.HasSameExecutionSettings(routine)))
        {
            if (!ConfirmRoutinePaidSearch(routine, paidSearch)) return;
            paidSearchChanged = true;
        }

        try
        {
            routine.Id = paidSearchChanged
                ? await store.SaveRoutineFromEditorAsync(routine, paidSearch)
                : await store.UpsertRoutineAsync(routine);
            _editingNewRoutine = false;
            await RefreshRoutinesAsync(routine.Id);
            RoutineSaveStatusText.Text = App.TT("L_Routine_Saved", "Сохранено.");
        }
        catch (Exception ex)
        {
            RoutineSaveStatusText.Text = App.TT("L_Routine_ErrSave", "Ошибка сохранения") + ": " + ex.Message;
            App.Current.Logger?.Warn("routine save failed: " + ex.Message, "Routines");
        }
    }

    private async void OnRoutineDelete(object sender, RoutedEventArgs e)
    {
        var vm = RoutinesList.SelectedItem as RoutineVm;
        if (vm == null) return;
        if (vm.Routine.Kind == RoutineKind.MorningBrief)
        {
            AppMessageBox.Show(this, App.TT("L_Routine_DelBuiltinBody", "Встроенный «Утренний бриф» удалить нельзя — его можно только выключить."),
                App.TT("L_Routine_Tab", "Расписания"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (AppMessageBox.Show(this, string.Format(App.TT("L_Routine_DelConfirm", "Удалить задание «{0}»? Журнал его запусков будет удалён вместе с ним."), vm.Routine.Name),
                App.TT("L_Routine_Tab", "Расписания"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        var store = ResolveRoutineStore();
        if (store == null) return;
        try
        {
            await store.DeleteRoutineAsync(vm.Routine.Id);
            await RefreshRoutinesAsync();
            PopulateRoutineEditor(null);
        }
        catch (Exception ex)
        {
            App.Current.Logger?.Warn("routine delete failed: " + ex.Message, "Routines");
        }
    }

    private async void OnRoutineRunNow(object sender, RoutedEventArgs e)
    {
        var vm = RoutinesList.SelectedItem as RoutineVm;
        var handler = RunRoutineNowHandler;
        if (vm == null || handler == null) return;

        RoutineRunNowBtn.IsEnabled = false;
        RoutineSaveStatusText.Text = App.TT("L_Routine_Starting", "Запускаю…");
        RoutineRun? run = null;
        string statusText;
        try
        {
            run = await handler(vm.Routine.Id, CancellationToken.None);
            statusText = run == null
                ? App.TT("L_Routine_RunSkipped", "Запуск не начат (слот уже занят?).")
                : App.TT("L_Routine_RunDone", "Запуск завершён.");
        }
        catch (Exception ex)
        {
            statusText = App.TT("L_Routine_ErrRun", "Ошибка запуска") + ": " + ex.Message;
            App.Current.Logger?.Warn("routine run-now failed: " + ex.Message, "Routines");
        }
        finally
        {
            UpdateRoutineButtons(vm.Routine);
            await RefreshRoutinesAsync();
        }
        if ((RoutinesList.SelectedItem as RoutineVm)?.Routine.Id == vm.Routine.Id)
        {
            RoutineSaveStatusText.Text = statusText;
            if (run is not null) ShowRoutineRunDetails(run);
        }
    }

    private void OnRoutineRunSelected(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (RoutineRunsList.SelectedItem is RoutineRunVm vm)
            ShowRoutineRunDetails(vm.Run);
    }

    // ---------------- данные ----------------

    private List<int> CheckedRoutineDays()
    {
        var days = new List<int>(7);
        if (RoutineDay1.IsChecked == true) days.Add(1);
        if (RoutineDay2.IsChecked == true) days.Add(2);
        if (RoutineDay3.IsChecked == true) days.Add(3);
        if (RoutineDay4.IsChecked == true) days.Add(4);
        if (RoutineDay5.IsChecked == true) days.Add(5);
        if (RoutineDay6.IsChecked == true) days.Add(6);
        if (RoutineDay7.IsChecked == true) days.Add(7);
        return days;
    }

    /// <summary>Пресеты времени каждые 30 минут — подсказка в editable-ComboBox;
    /// произвольное значение (например 06:17) вводится текстом и сохраняется как есть.</summary>
    private static List<string> BuildRoutineTimePresets()
    {
        var presets = new List<string>(48);
        for (var m = 0; m < 24 * 60; m += 30)
            presets.Add($"{m / 60:00}:{m % 60:00}");
        return presets;
    }

    /// <summary>
    /// Динамический пикер «Разрешённые инструменты»: чекбоксы из живого каталога App
    /// (<see cref="RoutineToolCatalogProvider"/>) — весь реальный состав, включая
    /// browser_*/file_grep/settings_*/новые регистрации; без провайдера — фолбэк
    /// на базовый набор. Храним модельное имя (Descriptor.Name): его же принимает
    /// allowlist SpaceToolPolicy (MatchesAny по Name/StableId/группе).
    /// </summary>
    private void EnsureRoutineToolPicker(HashSet<string> selected)
    {
        var entries = ResolveRoutineToolEntries();
        _routineToolChecks.Clear();
        RoutineToolsPanel.Children.Clear();
        // Группы с заголовком, внутри — UniformGrid в 2 колонки: читаемо и в
        // узком окне (имя эллипсится, полный id+описание — в тултипе).
        foreach (var group in entries.GroupBy(e => e.Group))
        {
            RoutineToolsPanel.Children.Add(new TextBlock
            {
                Text = RoutineToolDisplayNames.GroupName(group.Key),
                Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
                FontSize = 11,
                Margin = new Thickness(0, 8, 0, 4),
            });
            var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
            foreach (var e in group)
            {
                var cb = new CheckBox
                {
                    Content = new TextBlock { Text = e.Title, TextWrapping = TextWrapping.Wrap },
                    ToolTip = new TextBlock { Text = e.Tooltip, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 },
                    Margin = new Thickness(0, 0, 14, 4),
                    IsChecked = selected.Contains(e.Name),
                };
                AutomationProperties.SetAutomationId(cb, "RoutineTool_" + e.Name);
                cb.Checked += (_, _) => { if (!_routinePopulating) _routineToolSelectionDirty = true; };
                cb.Unchecked += (_, _) => { if (!_routinePopulating) _routineToolSelectionDirty = true; };
                _routineToolChecks[e.Name] = cb;
                grid.Children.Add(cb);
            }
            RoutineToolsPanel.Children.Add(grid);
        }
    }

    /// <summary>«Разрешить все» (2.77.0, IMG 12): отмечает весь чек-лист пикера
    /// инструментов задания — сохранённый allowlist покроет полный набор.
    /// Подавляем per-check dirty через _routinePopulating и ставим флаг один раз.</summary>
    private void OnRoutineAllowAllTools(object sender, RoutedEventArgs e)
    {
        _routinePopulating = true;
        try
        {
            foreach (var cb in _routineToolChecks.Values)
                cb.IsChecked = true;
        }
        finally { _routinePopulating = false; }
        _routineToolSelectionDirty = true;
    }

    private sealed record RoutineToolEntry(BuddyToolGroup Group, string Name, string Title, string Tooltip);

    /// <summary>Состав пикера: ВСЕ инструменты, доступные фоновому актору рутин
    /// (<see cref="BuddyToolActor.BackgroundJob"/> в полном scope — ровно тот
    /// набор, который реально исполним в tool-loop: browser_*, file_*, os_command,
    /// self-config и новые регистрации; выключенные переключаемые исключены
    /// VisibleFor). Без провайдера — фолбэк-четвёрка. Подпись — человекочитаемое
    /// имя (<see cref="RoutineToolDisplayNames"/>) с маркером риска; тултип —
    /// технический id, группа, риск и английское описание.</summary>
    private static List<RoutineToolEntry> ResolveRoutineToolEntries()
    {
        var list = new List<RoutineToolEntry>();
        try
        {
            var catalog = RoutineToolCatalogProvider?.Invoke();
            if (catalog != null)
                foreach (var t in catalog.VisibleFor(BuddyToolActor.BackgroundJob,
                             BuddyToolScope.Full)
                             .OrderBy(t => t.Descriptor.Group)
                             .ThenBy(t => RoutineToolDisplayNames.HumanName(t.Descriptor.Name, t.Descriptor.StableId), StringComparer.CurrentCultureIgnoreCase)
                             .ThenBy(t => t.Descriptor.Name, StringComparer.Ordinal))
                {
                    var d = t.Descriptor;
                    var risk = d.Risk == BuddyToolRisk.High ? " [WARN]"
                        : d.Risk == BuddyToolRisk.Medium ? " •" : "";
                    var title = RoutineToolDisplayNames.ChecklistName(d.Name, d.StableId) + risk;
                    var tooltip = $"{title}\n{d.Name} · {RoutineToolDisplayNames.GroupName(d.Group)} · {RoutineToolDisplayNames.RiskTag(d.Risk)}\n{d.Description}";
                    list.Add(new RoutineToolEntry(d.Group, d.Name, title, tooltip));
                }
        }
        catch (Exception ex)
        {
            App.Current.Logger?.Warn("routine tool catalog failed: " + ex.Message, "Routines");
        }
        if (list.Count == 0)
            foreach (var n in new[] { "memory_search", "web_search", "file_read", "os_command" })
                list.Add(new RoutineToolEntry(BuddyToolGroup.MemoryMeetings, n,
                    RoutineToolDisplayNames.HumanName(n), "id: " + n));
        return list;
    }

    /// <summary>Объектная спека SpaceToolPolicy ({"preset":"inherit","allowed_tools":[...]})
    /// — тот формат, который исполняет App.Routines через SpaceToolPolicy.Parse;
    /// bare array раньше не парсился и рутина молча уходила в прямой AskAsync.</summary>
    private string SerializeTools()
    {
        var selected = _routineToolChecks.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
        return RoutineToolSelection.SpecFromChecked(selected).ToJson();
    }

    /// <summary>Чтение спеки: объект SpaceToolPolicy либо legacy-формат — голый
    /// JSON-массив имён (мигрируется в объект при следующем сохранении).</summary>
    private static HashSet<string> DeserializeTools(string? json)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return set;
        try
        {
            var spec = SpaceToolPolicy.Parse(json);
            if (spec.ParseError == null)
            {
                foreach (var t in spec.AllowedTools) set.Add(t);
                return set;
            }
            foreach (var t in JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>())
                if (!string.IsNullOrWhiteSpace(t)) set.Add(t);
        }
        catch { /* битый JSON → пустой allowlist */ }
        return set;
    }

    // ---------------- VM ----------------

    /// <summary>Пункт ComboBox «Целевое Пространство» (null = общий чат).</summary>
    private sealed record RoutineSpaceOption(long? Id, string Name)
    {
        public override string ToString() => Name;
    }

    /// <summary>Строка списка расписаний.</summary>
    private sealed class RoutineVm
    {
        public required ScheduledRoutine Routine { get; init; }
        public string Name => Routine.Name;
        public bool Enabled { get; set; }
        public required string ScheduleText { get; init; }
        public required string SpaceText { get; init; }
        public required string ChannelText { get; init; }
        public required string LastRunText { get; init; }
        public required string StatusText { get; init; }
        public required string StatusKind { get; init; }

        public static RoutineVm FromRoutine(ScheduledRoutine r, string spaceName) => new()
        {
            Routine = r,
            Enabled = r.Enabled,
            ScheduleText = FormatSchedule(r),
            SpaceText = App.TT("L_Routine_SpaceFmt", "Пространство") + ": " + spaceName,
            ChannelText = FormatChannel(r.DeliveryChannel),
            LastRunText = r.LastRunUtc.HasValue
                ? App.TT("L_Routine_LastRunFmt", "Последний запуск") + ": " + r.LastRunUtc.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture)
                : App.TT("L_Routine_NeverRan", "Ещё не запускалось"),
            StatusText = string.IsNullOrEmpty(r.LastStatus) ? "—" : FormatStatus(r.LastStatus),
            StatusKind = RoutineDbNames.ResultFromDb(r.LastStatus) switch
            {
                RoutineRunResult.Ok => "ok",
                RoutineRunResult.Fallback => "fallback",
                RoutineRunResult.Error => "error",
                RoutineRunResult.Skipped => "skipped",
                RoutineRunResult.Blocked => "blocked",
                _ => string.IsNullOrEmpty(r.LastStatus) ? "" : "running",
            },
        };

        private static string FormatSchedule(ScheduledRoutine r) => r.ScheduleKind switch
        {
            RoutineScheduleKind.IntervalMinutes => string.Format(App.TT("L_Routine_EveryMinFmt", "Каждые {0} мин"), r.IntervalMinutes),
            RoutineScheduleKind.Weekdays => FormatDays(r.ParseDaysOfWeek()) + " " + r.TimeLocal,
            RoutineScheduleKind.OneTime => string.Format(App.TT("L_Routine_OnceFmt", "Разово {0} {1}"), r.DateLocal, r.TimeLocal),
            _ => string.Format(App.TT("L_Routine_DailyFmt", "Ежедневно {0}"), r.TimeLocal),
        };

        private static string FormatDays(IReadOnlyList<int> days)
        {
            if (days.Count == 0 || days.Count == 7) return App.TT("L_Routine_Daily", "Ежедневно");
            var names = new[]
            {
                "", App.TT("L_Routine_D1", "Пн"), App.TT("L_Routine_D2", "Вт"),
                App.TT("L_Routine_D3", "Ср"), App.TT("L_Routine_D4", "Чт"),
                App.TT("L_Routine_D5", "Пт"), App.TT("L_Routine_D6", "Сб"),
                App.TT("L_Routine_D7", "Вс"),
            };
            var sorted = days.OrderBy(d => d).ToList();
            if (sorted.SequenceEqual(new[] { 1, 2, 3, 4, 5 })) return App.TT("L_Routine_Weekdays", "Будни");
            if (sorted.SequenceEqual(new[] { 6, 7 })) return App.TT("L_Routine_Weekends", "Выходные");
            return string.Join(',', sorted.Select(d => names[d]));
        }

        private static string FormatChannel(RoutineDeliveryChannel ch) => ch switch
        {
            RoutineDeliveryChannel.Buddy => "Buddy",
            RoutineDeliveryChannel.Telegram => "Telegram",
            _ => "Buddy + Telegram",
        };

        private static string FormatStatus(string status) => status switch
        {
            RoutineDbNames.OkStatus => "OK",
            RoutineDbNames.FallbackStatus => "Fallback",
            RoutineDbNames.ErrorStatus => "Error",
            RoutineDbNames.SkippedStatus => App.TT("L_Routine_Skipped", "Нет новых элементов"),
            RoutineDbNames.BlockedStatus => App.TT("L_Routine_Blocked", "Остановлено"),
            RoutineDbNames.RunningStatus => App.TT("L_Routine_Running", "Выполняется"),
            _ => status,
        };

        public override string ToString() => $"{Name} · {ScheduleText} · {StatusText}";
    }

    /// <summary>Строка журнала запусков.</summary>
    private sealed class RoutineRunVm
    {
        public required RoutineRun Run { get; init; }
        public required string Name { get; init; }
        public required string WhenText { get; init; }
        public required string TriggerText { get; init; }
        public required string StatusText { get; init; }
        public required string StatusKind { get; init; }
        public required string Preview { get; init; }
        /// <summary>Мета-строка прогона: длительность, токены, инструменты,
        /// доставка; пусто — данных нет (старые прогоны).</summary>
        public required string MetaText { get; init; }
        public required Visibility MetaVisibility { get; init; }
        public override string ToString() => $"{Name} · {WhenText} · {StatusText} · {Preview}";

        /// <summary>Сборка мета-строки прогона (длительность · токены ·
        /// инструменты · доставка); «нет данных» не выводится.</summary>
        internal static string BuildRunMeta(RoutineRun run)
        {
            var parts = new List<string>(4);
            if (run.Duration is { } d)
                parts.Add($"{d.TotalSeconds:0.#} " + App.TT("L_Routine_SecShort", "с"));
            if (run.PromptTokens is { } prompt)
                parts.Add(App.TT("L_Routine_TokensFmt", "токены")
                    + $" {prompt}/{run.CompletionTokens ?? 0}");
            if (run.ToolsUsed is { Count: > 0 } tools)
                parts.Add(App.TT("L_Routine_ToolsFmt", "инструменты") + ": "
                    + string.Join(", ", tools.Select(t => $"{t.Name}·{t.Status}")));
            if (run.Deliveries is { Count: > 0 } marks)
                parts.Add(App.TT("L_Routine_DeliveryFmt", "доставка") + ": "
                    + string.Join(", ", marks.Select(m => $"{m.Channel}:{m.Status}")));
            return string.Join("  ·  ", parts);
        }

        public static RoutineRunVm FromRun(RoutineRun run, string routineName)
        {
            var preview = run.Status is RoutineRunResult.Error or RoutineRunResult.Blocked
                && !string.IsNullOrEmpty(run.ErrorText)
                ? run.ErrorText! : run.OutputText;
            var oneLine = (preview ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (oneLine.Length > 120) oneLine = oneLine[..120] + "…";
            if (oneLine.Length == 0) oneLine = "—";

            var meta = BuildRunMeta(run);

            return new RoutineRunVm
            {
                Run = run,
                Name = routineName,
                WhenText = run.StartedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture),
                TriggerText = run.TriggerKind switch
                {
                    RoutineTriggerKind.CatchUp => App.TT("L_Routine_TriggerCatchUp", "Догоняющий"),
                    RoutineTriggerKind.Manual => App.TT("L_Routine_TriggerManual", "Вручную"),
                    _ => App.TT("L_Routine_TriggerScheduled", "По расписанию"),
                },
                StatusText = run.Status switch
                {
                    RoutineRunResult.Ok => "OK",
                    RoutineRunResult.Fallback => "Fallback",
                    RoutineRunResult.Error => "Error",
                    RoutineRunResult.Skipped => App.TT("L_Routine_Skipped", "Нет новых элементов"),
                    RoutineRunResult.Blocked => App.TT("L_Routine_Blocked", "Остановлено"),
                    _ => App.TT("L_Routine_Running", "Выполняется"),
                },
                StatusKind = run.Status switch
                {
                    RoutineRunResult.Ok => "ok",
                    RoutineRunResult.Fallback => "fallback",
                    RoutineRunResult.Error => "error",
                    RoutineRunResult.Skipped => "skipped",
                    RoutineRunResult.Blocked => "blocked",
                    _ => "running",
                },
                Preview = oneLine,
                MetaText = meta,
                MetaVisibility = meta.Length > 0 ? Visibility.Visible : Visibility.Collapsed,
            };
        }
    }
}
