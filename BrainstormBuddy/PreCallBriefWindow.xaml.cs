using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using BrainstormBuddy.Memory;
// ImplicitUsings+WinForms делают KeyEventArgs двусмысленным (CS0104) — фиксируем WPF-вариант.
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Key = System.Windows.Input.Key;

namespace BrainstormBuddy;

/// <summary>
/// «Перед встречей» (спека PRE-CALL BRIEF): показывается ДО старта звонка.
/// Строится из Memory (не из всей истории транскриптов): актуальные факты
/// (recall + свежие Active items), открытые вопросы/дедлайны, editable-агентда.
/// Вызывающий (W1) читает <see cref="AgendaText"/>, <see cref="UseMemoryChecked"/>,
/// <see cref="WriteMemoryChecked"/> после DialogResult=true.
/// Esc/«Пропустить» — закрытие без старта памяти (DialogResult=false).
/// </summary>
public partial class PreCallBriefWindow : Window
{
    private const string LogCategory = "Memory";
    private const int FactLimit = 10;
    private const int OpenLimit = 10;
    // Пороги адаптивной раскладки (спека 05 §B01), в DIP по ActualWidth области.
    private const double FactRowWideThreshold = 440;   // бейдж слева / над текстом
    private const double OptionsWideThreshold = 540;   // опции памяти в одну строку / столбиком

    // Типы, которые не относятся к «фактам» секции (у них своя секция/роль).
    private static readonly HashSet<MemoryItemType> NonFactTypes =
        [MemoryItemType.OpenQuestion, MemoryItemType.Deadline, MemoryItemType.Idea];

    private IMemoryStore? _store;
    private IMemoryRecallService? _recall;
    private long? _projectId;
    private CancellationTokenSource? _cts;
    private bool _loaded;
    // BB-083: чипы пространств («Общий чат» + сферы + проекты) — 1 клик переключает встречу.
    private readonly ObservableCollection<SpaceChip> _spaceChips = new();
    private ObservableCollection<DeltaLine>? _deltaLines;
    /// <summary>Коллбэк «→ В чат»: текст вопроса в композер оверлея (W1).</summary>
    private Action<string>? _sendToChat;


    public PreCallBriefWindow()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Подключить сервисы и загрузить бриф. <paramref name="projectId"/> —
    /// выбранный проект встречи (null → только Global scope). Вызывать ДО Show/ShowDialog.
    /// </summary>
    public void Initialize(IMemoryStore store, IMemoryRecallService recall, long? projectId,
        Action<string>? sendToChat = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _recall = recall ?? throw new ArgumentNullException(nameof(recall));
        _projectId = projectId;
        _sendToChat = sendToChat;
    }
    // MarkdownView в шаблонах строк: подписка на клик по ссылке при появлении
    // контейнера (как OverlayWindow.OnMarkdownViewLoaded) — buddy://settings/*
    // и http/https/mailto через общий MarkdownLinkOpener.
    private readonly HashSet<Controls.MarkdownView> _linkedViews = new();

    private void OnMarkdownViewLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Controls.MarkdownView mv) return;
        if (!_linkedViews.Add(mv)) return;
        mv.LinkClicked += (_, args) => MarkdownLinkOpener.Open(args.Url);
    }


    /// <summary>
    /// BB-083: пространство, выбранное пользователем чипом (null → «Общий чат»).
    /// Инициализируется аргументом <see cref="Initialize"/>, меняется чипами —
    /// вызывающий читает его вместо исходного projectId после «Начать встречу».
    /// </summary>
    public long? SelectedProjectId => _projectId;

    /// <summary>
    /// true, если окно закрыто кнопкой «Начать встречу». Немодальный Show() не даёт
    /// DialogResult — вызывающий различает «Начать»/«Пропустить»/Esc по этому флагу.
    /// </summary>
    public bool Started { get; private set; }

    /// <summary>Агентда, набранная пользователем (читать после «Начать встречу»).</summary>
    public string AgendaText => AgendaBox?.Text.Trim() ?? "";

    /// <summary>Пер-встречный тогл «читать память» (set — начальное значение из конфига).</summary>
    public bool UseMemoryChecked
    {
        get => UseMemoryCheck.IsChecked == true;
        set => UseMemoryCheck.IsChecked = value;
    }

    /// <summary>Пер-встречный тогл «запоминать встречу» (set — начальное значение из конфига).</summary>
    public bool WriteMemoryChecked
    {
        get => WriteMemoryCheck.IsChecked == true;
        set => WriteMemoryCheck.IsChecked = value;
    }

    /// <summary>Галочка «не показывать перед новым текстовым чатом» (→ Config.Memory).</summary>
    public bool SkipForTextChat => SkipForTextChatCheck?.IsChecked == true;

    protected override async void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        // 2.58.0: галочка «не показывать перед новым текстовым чатом» — из конфига.
        try { SkipForTextChatCheck.IsChecked = App.Current?.Config?.Memory?.SkipPreCallBriefForTextChat == true; }
        catch { /* конфиг недоступен — остаётся выключенной */ }
        if (_loaded) return;
        _loaded = true;
        await LoadBriefAsync();
    }

    /// <summary>
    /// BB-083: клик по чипу пространства — переключает пространство встречи и
    /// перезагружает бриф (факты/открытые пункты/дельта) под новый scope.
    /// </summary>
    private async void OnSpaceChip(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not SpaceChip chip) return;
        e.Handled = true;
        if (_projectId == chip.ProjectId) return;
        _projectId = chip.ProjectId;
        BuildSpaceChips();
        await LoadBriefAsync();
    }

    /// <summary>Чипы «Общий чат» + неархивные пространства (системные сферы и проекты).</summary>
    private void BuildSpaceChips()
    {
        _spaceChips.Clear();
        _spaceChips.Add(new SpaceChip(null, T("L_PB_GeneralChat"), _projectId is null));
        if (_store is null) { SpaceChips.ItemsSource = _spaceChips; return; }
        try
        {
            foreach (var p in _store.ListProjects(includeArchived: false)
                         .OrderByDescending(p => p.IsSystemArea)
                         .ThenBy(p => p.IsSystemArea ? AreaIndex(p.Name) : int.MaxValue)
                         .ThenBy(p => p.Name))
            {
                var name = p.IsIsolated ? $"{p.Name} 🔒" : p.Name;
                _spaceChips.Add(new SpaceChip(p.Id, name, _projectId == p.Id));
            }
        }
        catch { /* список недоступен — остаётся только «Общий чат» */ }
        SpaceChips.ItemsSource = _spaceChips;
    }

    /// <summary>Индекс имени в каноническом списке сфер жизни; не сфера → MaxValue.</summary>
    private static int AreaIndex(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return int.MaxValue;
        for (var i = 0; i < BrainstormBuddy.Memory.Spaces.SystemLifeAreas.All.Count; i++)
            if (string.Equals(BrainstormBuddy.Memory.Spaces.SystemLifeAreas.All[i],
                              name.Trim(), StringComparison.OrdinalIgnoreCase))
                return i;
        return int.MaxValue;
    }

    /// <summary>
    /// BB-083 §3.2 «Что изменилось с прошлого раза»: по последней завершённой встрече
    /// этого пространства — (a) новые факты/решения после неё, (b) открытые пункты,
    /// не закрытые на ту дату и всё ещё Active, (c) саммари. Без прошлых встреч —
    /// аккуратное «Первая встреча в этом пространстве».
    /// </summary>
    private void LoadDelta()
    {
        if (_store is null) { DeltaPanel.Visibility = Visibility.Collapsed; return; }
        try
        {
            var last = _store.ListMeetings(500)
                .Where(m => m.ProjectId == _projectId && m.EndedAtUtc is not null)
                .OrderByDescending(m => m.StartedAtUtc)
                .FirstOrDefault();

            _deltaLines = new ObservableCollection<DeltaLine>();
            DeltaLines.ItemsSource = _deltaLines;

            if (last is null)
            {
                DeltaTitle.Text = T("L_PB_DeltaTitle");
                _deltaLines.Add(new DeltaLine("•", T("L_PB_DeltaFirst"), "AccentSoftBrush"));
                DeltaSummary.Text = "";
                DeltaPanel.Visibility = Visibility.Visible;
                return;
            }

            var since = last.EndedAtUtc ?? last.StartedAtUtc;
            var scoped = _store.ListItems(status: null, limit: 4000)
                .Where(i => _projectId is null
                    ? i.ScopeType == MemoryScopeType.Global
                    : i.ScopeType == MemoryScopeType.Project && i.ScopeId == _projectId)
                .ToList();

            var newFacts = scoped.Count(i => i.CreatedAtUtc > since && i.Type is not MemoryItemType.Deadline and not MemoryItemType.OpenQuestion);
            var newOpen = scoped.Count(i => i.CreatedAtUtc > since && i.Type is MemoryItemType.Deadline or MemoryItemType.OpenQuestion);
            var carried = scoped.Count(i => i.CreatedAtUtc <= since
                && i.Type is MemoryItemType.Deadline or MemoryItemType.OpenQuestion
                && i.Status == MemoryItemStatus.Active);

            var lastLabel = last.EndedAtUtc!.Value.ToLocalTime().ToString("d MMM yyyy", System.Globalization.CultureInfo.CurrentUICulture);
            DeltaTitle.Text = Lf("L_PB_DeltaSinceFmt", lastLabel, last.Title);
            _deltaLines.Add(new DeltaLine("＋", Lf("L_PB_DeltaNewFactsFmt", newFacts), "AccentSoftBrush"));
            if (newOpen > 0)
                _deltaLines.Add(new DeltaLine("＋", Lf("L_PB_DeltaNewOpenFmt", newOpen), "WarnBrush"));
            _deltaLines.Add(new DeltaLine("⟳", Lf("L_PB_DeltaCarriedFmt", carried), "WarnBrush"));

            DeltaSummary.Text = last.Summary.Length > 0
                ? (last.Summary.Length > 220 ? last.Summary[..220] + "…" : last.Summary)
                : "";
            DeltaPanel.Visibility = Visibility.Visible;
        }
        catch
        {
            DeltaPanel.Visibility = Visibility.Collapsed;
        }
    }

    // ---------------- загрузка брифа ----------------

    private async Task LoadBriefAsync()
    {
        if (_store is null || _recall is null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        BuildSpaceChips();
        SubTitle.Text = T("L_PB_Loading");
        try
        {
            var project = _projectId is { } pid
                ? _store.ListProjects(includeArchived: true).FirstOrDefault(p => p.Id == pid)
                : null;
            SubTitle.Text = BuildSubtitle(project);

            var facts = await LoadFactsAsync(ct);
            FactsList.ItemsSource = facts.Select(it => ToRow(it, "AccentSoftBrush")).ToList();
            FactsEmpty.Visibility = facts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            var open = LoadOpenItems();
            OpenList.ItemsSource = open.Select(it => ToRow(it, "WarnBrush")).ToList();
            OpenEmpty.Visibility = open.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            LoadDelta();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            App.Current?.Logger?.Warn($"PreCallBrief load failed: {ex.Message}", LogCategory);
            SubTitle.Text = string.Format(T("L_PB_ErrorFmt"), ex.Message);
        }
    }

    /// <summary>
    /// «Актуальные факты»: top-N recall общим запросом (Global + активный проект).
    /// FTS не умеет пустой запрос — поэтому recall-добивка: пустой ответ recall
    /// добирается свежими Active items напрямую из store (importance/recency).
    /// </summary>
    private async Task<List<MemoryItem>> LoadFactsAsync(CancellationToken ct)
    {
        var result = new List<MemoryItem>(FactLimit);
        try
        {
            var q = new MemoryRecallQuery(
                Text: "",
                Scope: _projectId is null ? MemoryScopeType.Global : MemoryScopeType.Project,
                ScopeId: _projectId,
                MaxItems: FactLimit);
            foreach (var h in await _recall!.RecallAsync(q, ct))
                if (!NonFactTypes.Contains(h.Item.Type))
                    result.Add(h.Item);
        }
        catch (OperationCanceledException) { throw; }
        catch { /* recall недоступен — ниже добор из store */ }

        if (result.Count < FactLimit)
        {
            var seen = new HashSet<long>(result.Select(i => i.Id));
            foreach (var it in ScopedActiveItems()
                         .Where(i => !NonFactTypes.Contains(i.Type))
                         .OrderByDescending(i => i.Pinned)
                         .ThenByDescending(i => i.Importance)
                         .ThenByDescending(i => i.UpdatedAtUtc))
            {
                if (seen.Add(it.Id)) result.Add(it);
                if (result.Count >= FactLimit) break;
            }
        }
        return result;
    }

    /// <summary>Открытые вопросы/дедлайны: Active OpenQuestion|Deadline по scope встречи.</summary>
    private List<MemoryItem> LoadOpenItems()
        => ScopedActiveItems()
            .Where(i => i.Type is MemoryItemType.OpenQuestion or MemoryItemType.Deadline)
            .OrderByDescending(i => i.Pinned)
            .ThenByDescending(i => i.Importance)
            .ThenByDescending(i => i.UpdatedAtUtc)
            .Take(OpenLimit)
            .ToList();

    /// <summary>
    /// Active items в scope встречи — СТРОГО: при выбранном пространстве только
    /// его элементы (scope_type=Project AND scope_id=pid), без Global и без
    /// чужих проектов; при «Общем чате» — только Global. 2.58.0.
    /// </summary>
    private IEnumerable<MemoryItem> ScopedActiveItems()
    {
        if (_projectId is { } pid)
        {
            foreach (var it in _store!.ListItems(MemoryScopeType.Project, pid,
                         MemoryItemStatus.Active))
                yield return it;
            yield break;
        }
        foreach (var it in _store!.ListItems(MemoryScopeType.Global, null,
                     MemoryItemStatus.Active))
            yield return it;
    }

    private MemoryMeeting? LastMeeting()
    {
        try
        {
            return _store!.ListMeetings(50)
                .Where(m => _projectId is null || m.ProjectId == _projectId)
                .OrderByDescending(m => m.StartedAtUtc)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    private string BuildSubtitle(MemoryProject? project)
    {
        var last = LastMeeting();
        var lastText = last is null
            ? T("L_PB_NoMeetings")
            : string.Format(T("L_PB_LastMeetingFmt"), RelativeDays(last.StartedAtUtc));
        return project is null
            ? lastText
            : string.Format(T("L_PB_ProjectFmt"), project.Name) + " · " + lastText;
    }

    private string RelativeDays(DateTime utc)
    {
        var days = (int)Math.Max(0, (DateTime.UtcNow - utc).TotalDays);
        return days switch
        {
            0 => T("L_PB_Today"),
            1 => T("L_PB_Yesterday"),
            _ => string.Format(T("L_PB_DaysAgoFmt"), days),
        };
    }

    // ---------------- строки/кнопки ----------------

    private BriefRow ToRow(MemoryItem it, string badgeBrushKey) => new(this, it, badgeBrushKey);

    private string TypeLabel(MemoryItemType type) => type switch
    {
        MemoryItemType.Decision => T("L_AM_Type_Decision"),
        MemoryItemType.ActionItem => T("L_AM_Type_ActionItem"),
        MemoryItemType.Fact => T("L_AM_Type_Fact"),
        MemoryItemType.Preference => T("L_AM_Type_Preference"),
        MemoryItemType.Constraint => T("L_AM_Type_Constraint"),
        MemoryItemType.Deadline => T("L_AM_Type_Deadline"),
        MemoryItemType.OpenQuestion => T("L_AM_Type_OpenQuestion"),
        MemoryItemType.Risk => T("L_AM_Type_Risk"),
        MemoryItemType.Idea => T("L_AM_Type_Idea"),
        MemoryItemType.Correction => T("L_AM_Type_Correction"),
        MemoryItemType.PersonFact => T("L_AM_Type_PersonFact"),
        MemoryItemType.ProjectFact => T("L_AM_Type_ProjectFact"),
        _ => type.ToString(),
    };

    private string T(string key) => App.Current?.T(key) ?? key;
    /// <summary>Локализация с RU-fallback: ключ может ещё не существовать в Strings —
    /// тогда показываем русский дефолт вместо самого ключа.</summary>
    private string T2(string key, string fallback) => T(key) is { } s && s != key ? s : fallback;
    /// <summary>Форматированная локализация: шаблон из ресурсов + аргументы.</summary>
    private string Lf(string key, params object[] args)
        => string.Format(System.Globalization.CultureInfo.CurrentUICulture, T(key), args);

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            OnSkip(sender, e);
        }
    }

    private void OnSkip(object sender, RoutedEventArgs e) => Finish(start: false);
    private void OnStart(object sender, RoutedEventArgs e) => Finish(start: true);

    /// <summary>
    /// «Начать встречу» → DialogResult=true, «Пропустить»/Esc → false.
    /// При немодальном Show() DialogResult недоступен — вызывающий смотрит Closed.
    /// </summary>
    private void Finish(bool start)
    {
        Started = start;
        try { DialogResult = start; }
        catch (InvalidOperationException) { /* показано немодально — без DialogResult */ }
        Close();
    }

    // ---------------- действия открытых вопросов (2.58.0) ----------------

    /// <summary>Перечитать список открытых пунктов после закрытия/скрытия.</summary>
    private void RefreshOpenItems()
    {
        var open = LoadOpenItems();
        OpenList.ItemsSource = open.Select(it => ToRow(it, "WarnBrush")).ToList();
        OpenEmpty.Visibility = open.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static MemoryItem? OpenItemOf(object sender)
        => ((sender as FrameworkElement)?.Tag ?? (sender as FrameworkElement)?.DataContext) as MemoryItem;

    /// <summary>«Неактуально» у факта: статус Invalidated — запись остаётся в БД,
    /// помеченной неактуальной; строка сразу уходит из списка. Без подтверждения,
    /// как «✕» у открытых пунктов.</summary>
    private void OnFactIrrelevant(object sender, RoutedEventArgs e)
    {
        if (_store == null || OpenItemOf(sender) is not { } it) return;
        try { _store.SetStatus(it.Id, MemoryItemStatus.Invalidated); }
        catch (Exception ex)
        {
            App.Current?.Logger?.Warn($"PreCallBrief fact invalidate failed: {ex.Message}", LogCategory);
            return;
        }
        RemoveFactRow(it.Id);
    }

    /// <summary>«Удалить» у факта: полное удаление записи из БД без подтверждения —
    /// по кнопке «Удалить» отдельным действием от «Неактуально».</summary>
    private void OnFactDelete(object sender, RoutedEventArgs e)
    {
        if (_store == null || OpenItemOf(sender) is not { } it) return;
        try { _store.HardDeleteItem(it.Id); }
        catch (Exception ex)
        {
            App.Current?.Logger?.Warn($"PreCallBrief fact delete failed: {ex.Message}", LogCategory);
            return;
        }
        RemoveFactRow(it.Id);
    }

    /// <summary>Убрать строку факта из списка; опустевший список → FactsEmpty.</summary>
    private void RemoveFactRow(long itemId)
    {
        if (FactsList.ItemsSource is not System.Collections.IEnumerable src) return;
        var rows = src.OfType<BriefRow>().Where(r => r.Item.Id != itemId).ToList();
        FactsList.ItemsSource = rows;
        FactsEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>«✓ Закрыть»: вопрос решён — Superseded, исчезает из активных.</summary>
    private void OnOpenResolve(object sender, RoutedEventArgs e)
    {
        if (_store == null || OpenItemOf(sender) is not { } it) return;
        try { _store.SetStatus(it.Id, MemoryItemStatus.Superseded); }
        catch (Exception ex) { App.Current?.Logger?.Warn($"PreCallBrief resolve failed: {ex.Message}", LogCategory); }
        RefreshOpenItems();
    }

    /// <summary>«→ В чат»: текст пункта уходит в композер оверлея.</summary>
    private void OnOpenToChat(object sender, RoutedEventArgs e)
    {
        if (OpenItemOf(sender) is not { } it) return;
        try { _sendToChat?.Invoke(it.Content); }
        catch (Exception ex) { App.Current?.Logger?.Warn($"PreCallBrief to-chat failed: {ex.Message}", LogCategory); }
    }

    /// <summary>«✕»: скрыть без ответа — Invalidated, исчезает из активных.</summary>
    private void OnOpenDismiss(object sender, RoutedEventArgs e)
    {
        if (_store == null || OpenItemOf(sender) is not { } it) return;
        try { _store.SetStatus(it.Id, MemoryItemStatus.Invalidated); }
        catch (Exception ex) { App.Current?.Logger?.Warn($"PreCallBrief dismiss failed: {ex.Message}", LogCategory); }
        RefreshOpenItems();
    }

    protected override void OnClosed(EventArgs e)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        base.OnClosed(e);
    }

    /// <summary>Строка брифа: тип-чип + контент. BadgeForeground — кисть чипа секции.</summary>
    private sealed class BriefRow
    {
        public BriefRow(PreCallBriefWindow w, MemoryItem it, string badgeBrushKey)
        {
            Item = it;
            TypeLabel = w.TypeLabel(it.Type);
            Content = it.Content;
            BadgeForeground = w.TryFindResource(badgeBrushKey) as Brush
                              ?? w.TryFindResource("TextBrush") as Brush
                              ?? Brushes.LightGray;
            // Подписи/подсказки действий факта: T2 отдаёт русский дефолт,
            // если ключ Strings вдруг отсутствует в текущем словаре.
            IrrelevantLabel = w.T2("L_PB_FactIrrelevant", "Неактуально");
            DeleteLabel = w.T2("L_PB_FactDelete", "Удалить");
            IrrelevantTip = w.T2("L_PB_TT_FactIrrelevant",
                "Пометить факт неактуальным — запись остаётся в памяти");
            DeleteTip = w.T2("L_PB_TT_FactDelete",
                "Удалить факт из памяти без подтверждения");
        }
        public string TypeLabel { get; }
        public string Content { get; }
        public Brush BadgeForeground { get; }
        public string IrrelevantLabel { get; }
        public string DeleteLabel { get; }
        public string IrrelevantTip { get; }
        public string DeleteTip { get; }
        /// <summary>Исходный пункт (для действий строки: «Закрыть/В чат/✕» у
        /// открытых, «Неактуально/Удалить» у фактов).</summary>
        public MemoryItem Item { get; }
    }

    /// <summary>BB-083: чип пространства над списком фактов (клик = выбор пространства встречи).</summary>
    private sealed class SpaceChip
    {
        public SpaceChip(long? projectId, string name, bool isSelected)
        {
            ProjectId = projectId;
            Name = name;
            IsSelected = isSelected;
        }
        public long? ProjectId { get; }
        public string Name { get; }
        public bool IsSelected { get; }
    }

    /// <summary>BB-083: строка дельт-панели — маркер + текст; MarkBrush — кисть маркера.</summary>
    private sealed class DeltaLine
    {
        public DeltaLine(string mark, string text, string markBrushKey)
        {
            Mark = mark;
            Text = text;
            MarkBrush = App.Current?.TryFindResource(markBrushKey) as Brush
                        ?? App.Current?.TryFindResource("TextBrush") as Brush
                        ?? Brushes.LightGray;
        }
        public string Mark { get; }
        public string Text { get; }
        public Brush MarkBrush { get; }
    }

    // ---------------- адаптивная раскладка (спека 05 §B01) ----------------

    /// <summary>
    /// Строка факта: от 440 DIP бейдж слева (Auto|*), текст справа через 10;
    /// уже — бейдж над текстом через 6 (колонка 1 сплющена в 0, строки Auto|Auto).
    /// Переключаем колонки/строки существующего Grid — строка не пересоздаётся.
    /// </summary>
    private void OnBriefRowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid row || row.Children.Count < 2) return;
        bool wide = e.NewSize.Width >= FactRowWideThreshold;
        bool isWide = Grid.GetColumn(row.Children[1]) == 1;
        if (wide == isWide) return;
        var badge = (FrameworkElement)row.Children[0];
        var text = (FrameworkElement)row.Children[1];
        if (wide)
        {
            row.ColumnDefinitions[0].Width = GridLength.Auto;
            row.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(badge, 0);
            Grid.SetColumn(text, 1);
            Grid.SetRow(text, 0);
            badge.Margin = new Thickness(0, 0, 10, 0);
            text.Margin = new Thickness(0);
        }
        else
        {
            row.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            row.ColumnDefinitions[1].Width = new GridLength(0);
            Grid.SetColumn(text, 0);
            Grid.SetRow(badge, 0);
            Grid.SetRow(text, 1);
            badge.Margin = new Thickness(0, 0, 0, 6);
            text.Margin = new Thickness(0);
        }
    }

    /// <summary>
    /// Опции памяти: от 540 DIP в одну строку (Auto|*); уже — столбиком через 8,
    /// у второго чекбокса без левого отступа (общий шаблон CheckBox 03A).
    /// </summary>
    private void OnOptionsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wide = e.NewSize.Width >= OptionsWideThreshold;
        bool isWide = Grid.GetColumn(WriteMemoryCheck) == 1;
        if (wide == isWide) return;
        if (wide)
        {
            OptionsPanel.ColumnDefinitions[0].Width = GridLength.Auto;
            OptionsPanel.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(WriteMemoryCheck, 1);
            Grid.SetRow(WriteMemoryCheck, 0);
            UseMemoryCheck.Margin = new Thickness(0, 4, 0, 4);
            WriteMemoryCheck.Margin = new Thickness(16, 4, 0, 4);
        }
        else
        {
            OptionsPanel.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            OptionsPanel.ColumnDefinitions[1].Width = new GridLength(0);
            Grid.SetColumn(WriteMemoryCheck, 0);
            Grid.SetRow(WriteMemoryCheck, 1);
            UseMemoryCheck.Margin = new Thickness(0, 4, 0, 4);
            WriteMemoryCheck.Margin = new Thickness(0, 8, 0, 4);
        }
    }
}
