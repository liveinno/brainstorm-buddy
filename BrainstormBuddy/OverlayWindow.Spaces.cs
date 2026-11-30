using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Input;

namespace BrainstormBuddy;

// === BB-083: DTO контракта «Пространства/Треды» для OverlayWindow (2.57.0) ===
// Окно не знает о Core-сервисах: App.xaml.cs подписывается на события и
// передаёт готовое состояние через Apply*-методы.

/// <summary>Пространство в меню чипа: сфера (системная), проект или «Общий чат» (ProjectId=null).</summary>
public sealed record OverlaySpaceItem(
    long? ProjectId,
    string Name,
    string Kind,               // "general" | "area" | "project"
    bool IsIsolated,           // NDA-пространство: замок, роутер туда/оттуда не прыгает сам
    bool IsSystemArea,         // одна из 6 системных сфер жизни
    int ThreadCount,
    bool IsActive);

/// <summary>Тред текущего пространства для компактного переключателя «Треды».</summary>
public sealed record OverlayThreadItem(
    long MeetingId,
    string? TranscriptId,
    string Title,
    string Subtitle,           // например «вчера · 12 сообщений»
    long? ProjectId,
    bool IsActive,
    bool IsArchived);

/// <summary>Снимок состояния Пространств для полосы SpaceBar: активное пространство,
/// режим Авто/Закреплено и списки пространств/последних тредов для меню.
/// «Вернуть» убран (2.61.0): фича отката авто-пространства вырезана целиком.</summary>
public sealed record OverlaySpaceUiState(
    long? ActiveProjectId,
    string ActiveSpaceName,
    bool IsPinned,
    bool IsIsolated,
    IReadOnlyList<OverlaySpaceItem> Spaces,
    IReadOnlyList<OverlayThreadItem> RecentThreads);

public partial class OverlayWindow
{
    // ── Публичный контракт для App.xaml.cs (BB-083) ──────────────────────────

    /// <summary>Пользователь выбрал пространство в меню чипа.
    /// projectId: null = «Общий чат»; pin: true = ручной выбор закрепляет режим.</summary>
    public event Action<long?, bool>? SpaceSelectionRequested;

    /// <summary>Переключение режима роутера: isPinned=true — «Закреплено»
    /// (автопереключения выключены), false — «Авто».</summary>
    public event Action<bool>? SpacePinModeChanged;

    /// <summary>«+ Новый»: открыть чистый тред в текущем пространстве.</summary>
    public event Action? NewThreadRequested;

    /// <summary>Открыть/продолжить тред из меню «Треды» (meetingId).</summary>
    public event Action<long>? OpenThreadRequested;

    /// <summary>«Открыть историю встреч…» внизу меню тредов.</summary>
    public event Action? OpenThreadHistoryRequested;

    /// <summary>«Управление пространствами…» внизу меню чипа (Центр памяти/Пространств).</summary>
    public event Action? OpenSpacesManagerRequested;

    /// <summary>«Сжать в чистый тред» (Compact Handoff) — из кнопки или баннера-подсказки.</summary>
    public event Action? CompactThreadRequested;

    /// <summary>Цель треда сохранена из панели редактора (пустая строка = цель снята).</summary>
    public event Action<string>? ThreadGoalSaved;

    // ── Внутреннее состояние ─────────────────────────────────────────────────

    private ContextMenu? _spaceMenu;
    private ContextMenu? _threadsMenu;
    private OverlaySpaceUiState _spaceState = new(
        ActiveProjectId: null,
        ActiveSpaceName: UiText.Tr("Общий чат", "General chat"),
        IsPinned: false,
        IsIsolated: false,
        Spaces: Array.Empty<OverlaySpaceItem>(),
        RecentThreads: Array.Empty<OverlayThreadItem>());
    private bool _spacePinned;
    private string? _threadGoal;
    private Action? _projectSuggestAccept;
    private Action? _projectSuggestDismiss;
    // Подсказка компактификации: после «Скрыть» не всплывает повторно, пока
    // заполнение не упадёт ниже порога (иначе баннер вернётся на следующем тике).
    private bool _compactionHintDismissed;
    private const double CompactionHintRearmRatio = 0.5;

    // ── Инициализация (вызывается из конструктора после InitializeComponent) ─

    private void InitSpacesUi()
    {
        _spaceMenu = new ContextMenu();
        AutomationProperties.SetAutomationId(_spaceMenu, "SpacePickerMenu");
        _spaceMenu.Opened += (_, _) => RebuildSpaceMenu();
        SpaceChipButton.ContextMenu = _spaceMenu;

        _threadsMenu = new ContextMenu();
        _threadsMenu.MaxWidth = 320; // длинные заголовки тредов — многоточие, не выпадание за край
        AutomationProperties.SetAutomationId(_threadsMenu, "ThreadsMenu");
        _threadsMenu.Opened += (_, _) => RebuildThreadsMenu();
        ThreadsMenuButton.ContextMenu = _threadsMenu;
    }

    // ── Применение состояния из App (потокобезопасно через RunOnUi) ──────────

    /// <summary>Обновить чип/меню по снимку состояния роутера пространств.</summary>
    public void ApplySpaceState(OverlaySpaceUiState state)
    {
        RunOnUi(() =>
        {
            _spaceState = state;
            _spacePinned = _spaceState.IsPinned;

            var name = _spaceState.ActiveProjectId == null
                    || string.IsNullOrWhiteSpace(_spaceState.ActiveSpaceName)
                // Нейтральное пространство подписываем по ТЕКУЩЕМУ языку —
                // снимок из ApplySpaceState мог собираться на другом UiText.Lang.
                ? UiText.Tr("Общий чат", "General chat") : _spaceState.ActiveSpaceName;
            SpaceChipText.Text = (_spacePinned
                ? UiText.Tr("Закреплено · ", "Pinned · ")
                : UiText.Tr("Авто · ", "Auto · ")) + name;
            SpaceChipLockIcon.Visibility = _spaceState.IsIsolated ? Visibility.Visible : Visibility.Collapsed;

            SpacePinToggleBtn.ToolTip = _spacePinned
                ? UiText.Tr("Включить Авто (роутер сам подбирает пространство)",
                            "Enable Auto (router picks the space)")
                : UiText.Tr("Закрепить пространство (выкл. автопереключения)",
                            "Pin space (disables auto switching)");
            UpdatePinToggleVisual();
        });
    }

    /// <summary>Цель треда: подсветка кнопки «Цель», превью-плашка и синхронизация поля.</summary>
    public void ApplyThreadGoal(string? goalMarkdown)
    {
        RunOnUi(() =>
        {
            _threadGoal = string.IsNullOrWhiteSpace(goalMarkdown) ? null : goalMarkdown.Trim();
            bool has = _threadGoal != null;

            // Активная цель: спокойная подложка SelectedRowBrush + акцентная рамка и чёткий текст
            // (AccentSoftBrush — яркий foreground-цвет, как фон превращает пилюлю в синее пятно).
            if (has)
            {
                ThreadGoalButton.SetResourceReference(BorderBrushProperty, "AccentBrush");
                ThreadGoalButton.SetResourceReference(BackgroundProperty, "SelectedRowBrush");
                ThreadGoalButton.SetResourceReference(ForegroundProperty, "TextBrightBrush");
            }
            else
            {
                ThreadGoalButton.SetResourceReference(BorderBrushProperty, "BorderBrush");
                ThreadGoalButton.SetResourceReference(BackgroundProperty, "PanelBrush");
                ThreadGoalButton.SetResourceReference(ForegroundProperty, "TextMutedBrush");
            }
            ThreadGoalPreviewBar.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
            if (has) ThreadGoalPreviewText.Text = _threadGoal;

            // Сброс цели извне (+ Новый / свежий старт): редактор сворачиваем,
            // иначе старый текст остаётся висеть после сброса треда.
            if (!has)
                ThreadGoalPanel.Visibility = Visibility.Collapsed;

            // Не затираем текст, пока пользователь редактирует его в открытой панели.
            if (ThreadGoalPanel.Visibility != Visibility.Visible)
                ThreadGoalBox.Text = _threadGoal ?? string.Empty;
        });
    }

    /// <summary>Мягкая подсказка «Сжать в чистый тред» при заполнении контекста (~65%).
    /// fillRatio: 0..1 — доля занятого контекстного окна.</summary>
    public void ApplyCompactionHint(double fillRatio, bool showBanner)
    {
        RunOnUi(() =>
        {
            if (!showBanner || fillRatio < CompactionHintRearmRatio)
                _compactionHintDismissed = false; // контекст уменьшился/сжат — вооружаем заново

            var percent = (int)Math.Round(Math.Clamp(fillRatio, 0, 1) * 100);
            CompactionBannerText.Text = string.Format(
                UiText.Tr("Контекст заполнен на {0}% — сжать в чистый тред?",
                          "Context {0}% full — compact into a clean thread?"), percent);
            CompactionSuggestBanner.Visibility =
                showBanner && !_compactionHintDismissed ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    /// <summary>Мягкое предложение выделить проект (ProjectSuggestionService):
    /// «Похоже на отдельный проект …». onAccept/onDismiss — колбэки App.</summary>
    public void ShowProjectSuggestion(string suggestedName, string reason, Action onAccept, Action onDismiss)
    {
        RunOnUi(() =>
        {
            _projectSuggestAccept = onAccept;
            _projectSuggestDismiss = onDismiss;
            ProjectSuggestText.Text = string.Format(
                UiText.Tr("Похоже на отдельный проект «{0}». Создать пространство?",
                          "Looks like a separate project “{0}”. Create a space?"), suggestedName);
            ProjectSuggestText.ToolTip = string.IsNullOrWhiteSpace(reason) ? null : reason;
            ProjectSuggestBanner.Visibility = Visibility.Visible;
        });
    }

    /// <summary>Скрыть карточку предложения проекта (колбэки очищаются).</summary>
    public void HideProjectSuggestion()
    {
        RunOnUi(() =>
        {
            ProjectSuggestBanner.Visibility = Visibility.Collapsed;
            _projectSuggestAccept = null;
            _projectSuggestDismiss = null;
        });
    }

    /// <summary>Загрузить сообщения прошлого треда (LoadThread): очищает ленту,
    /// собирает QA-пузыри (question/user + следующий answer; одиночный answer —
    /// например seed-выжимка после Compact Handoff — показывается карточкой
    /// ассистента без пузыря вопроса), затем прокручивает вниз.
    /// headerNotice — необязательная строка-тост поверх истории.</summary>
    public void LoadThreadMessages(
        IEnumerable<(string Role, string Text, DateTime? Timestamp,
                    IReadOnlyList<string>? ImageIds)> messages,
        string? headerNotice = null)
    {
        RunOnUi(() =>
        {
            // Замена треда: как ClearHistory — сначала гасим взвешенные запросы,
            // чтобы поздний ответ не долился в чужой тред.
            History.Clear();
            foreach (var kv in _pendingRequests)
            {
                try { kv.Value.Cts.Cancel(); } catch (ObjectDisposedException) { }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
                try { kv.Value.Cts.Dispose(); } catch { }
            }
            _pendingRequests.Clear();
            _scrollAnchorItem = null;
            _llmBlink = false;

            var restored = new List<QaPair>();
            QaPair? pending = null;
            foreach (var (role, text, ts, imageIds) in messages)
            {
                bool isQuestion = IsQuestionRole(role);
                if (isQuestion)
                {
                    if (pending != null) { FinalizeLoadedPair(pending); restored.Add(pending); }
                    pending = new QaPair
                    {
                        Question = text,
                        Status = QaStatus.Answered,
                        ChunkReadyAt = ts,
                        ShowMeetingSources = _uiConfig.ShowMeetingSources,
                        // 2.61.0: восстановление вложений из journal imageIds —
                        // иначе в загруженном треде картинки не кликаются.
                        ImageTiles = ResolveLoadedImageTiles(imageIds),
                    };
                }
                else
                {
                    if (pending == null)
                    {
                        // Одиночный answer (seed-выжимка Compact Handoff и т.п.):
                        // карточка ассистента без пузыря вопроса (QuestionVisibility=Collapsed).
                        pending = new QaPair
                        {
                            Question = string.Empty,
                            Status = QaStatus.Answered,
                            ShowMeetingSources = _uiConfig.ShowMeetingSources,
                        };
                    }
                    ApplyAnswerCharLimit(pending, text);
                    pending.LlmReceivedAt = ts;
                    restored.Add(pending);
                    pending = null;
                }
            }
            if (pending != null) { FinalizeLoadedPair(pending); restored.Add(pending); }

            foreach (var item in restored) History.Add(item);
            lock (_fullHistory) { _fullHistory.Clear(); _fullHistory.AddRange(restored); }
            TrimHistory();
            if (_autoScroll) ProgrammaticScrollToEnd();

            if (!string.IsNullOrWhiteSpace(headerNotice))
                PushToast(headerNotice!, "", ToastKind.Info);
        });
    }

    // user/question/human → пузырь вопроса; answer/assistant/system и прочие — карточка ответа.
    private static bool IsQuestionRole(string? role) =>
        string.Equals(role, "question", StringComparison.OrdinalIgnoreCase)
        || string.Equals(role, "user", StringComparison.OrdinalIgnoreCase)
        || string.Equals(role, "human", StringComparison.OrdinalIgnoreCase);

    // Вопрос без ответа: Answered+пустой Answer прячет секцию ответа
    // (AnswerSectionVisibility) — реплика остаётся чистым транскрипт-пузырём.
    private static void FinalizeLoadedPair(QaPair pair)
    {
        pair.Status = QaStatus.Answered;
        pair.IsAnswerTruncated = false;
    }

    /// <summary>Плитки вложений из journal imageIds через ChatImageFlow.GetTile
    /// (thumb подгружается там же). id без тайла в сторе — пропускаем.</summary>
    private static List<ChatImageTileVm> ResolveLoadedImageTiles(IReadOnlyList<string>? imageIds)
    {
        var tiles = new List<ChatImageTileVm>();
        if (imageIds == null) return tiles;
        var flow = App.Current.ChatImages;
        foreach (var id in imageIds)
        {
            var t = flow?.GetTile(id);
            if (t != null) tiles.Add(t);
        }
        return tiles;
    }

    // ── Хендлеры кнопок полосы ───────────────────────────────────────────────

    private void OnSpaceChipClick(object sender, RoutedEventArgs e)
    {
        if (_spaceMenu == null) return;
        _spaceMenu.PlacementTarget = SpaceChipButton;
        _spaceMenu.Placement = PlacementMode.Bottom;
        _spaceMenu.IsOpen = true;
    }

    private void OnSpacePinToggleClick(object sender, RoutedEventArgs e)
    {
        _spacePinned = !_spacePinned;
        UpdatePinToggleVisual();
        SpacePinModeChanged?.Invoke(_spacePinned);
    }

    /// <summary>Подсветка замка закрепления: закрытая дужка + спокойный SelectedRowBrush
    /// и акцентный контур (без яркой заливки AccentSoftBrush).</summary>
    private void UpdatePinToggleVisual()
    {
        SpacePinToggleBtn.SetResourceReference(BorderBrushProperty,
            _spacePinned ? "AccentBrush" : "BorderBrush");
        SpacePinToggleBtn.SetResourceReference(BackgroundProperty,
            _spacePinned ? "SelectedRowBrush" : "PanelBrush");
        SpacePinShackleOpen.Visibility = _spacePinned ? Visibility.Collapsed : Visibility.Visible;
        SpacePinShackleLocked.Visibility = _spacePinned ? Visibility.Visible : Visibility.Collapsed;
        string strokeKey = _spacePinned ? "AccentBrush" : "TextMutedBrush";
        SpacePinBody.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, strokeKey);
        SpacePinDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, strokeKey);
        SpacePinToggleBtn.ToolTip = _spacePinned
            ? UiText.Tr("Пространство закреплено (нажмите, чтобы включить Авто)",
                        "Space pinned (click to enable Auto)")
            : UiText.Tr("Автопереключение пространства (нажмите, чтобы закрепить)",
                        "Auto space switching (click to pin)");
    }

    private void OnThreadsMenuClick(object sender, RoutedEventArgs e)
    {
        if (_threadsMenu == null) return;
        _threadsMenu.PlacementTarget = ThreadsMenuButton;
        // Кастомное размещение: правый край меню ровно под правым краем кнопки —
        // меню не вываливается за правый край окна (popupSize известен на момент колбэка).
        _threadsMenu.Placement = PlacementMode.Custom;
        _threadsMenu.CustomPopupPlacementCallback = (popupSize, targetSize, offset) =>
            new[] { new CustomPopupPlacement(
                new System.Windows.Point(targetSize.Width - popupSize.Width, targetSize.Height + 4), PopupPrimaryAxis.Horizontal) };
        _threadsMenu.IsOpen = true;
    }

    private void OnNewThreadClick(object sender, RoutedEventArgs e) => NewThreadRequested?.Invoke();

    private void OnCompactThreadClick(object sender, RoutedEventArgs e) => CompactThreadRequested?.Invoke();

    private void OnThreadGoalClick(object sender, RoutedEventArgs e)
    {
        bool open = ThreadGoalPanel.Visibility != Visibility.Visible;
        if (open) ThreadGoalBox.Text = _threadGoal ?? string.Empty;
        ThreadGoalPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open)
        {
            ThreadGoalBox.CaretIndex = ThreadGoalBox.Text.Length;
            Keyboard.Focus(ThreadGoalBox);
        }
    }
    private void OnThreadGoalSaveClick(object sender, RoutedEventArgs e)
    {
        var text = ThreadGoalBox.Text.Trim();
        ThreadGoalSaved?.Invoke(text);
        ApplyThreadGoal(text); // мгновенное обновление UI; App может эхом повторить ApplyThreadGoal
        ThreadGoalPanel.Visibility = Visibility.Collapsed;
    }

    private void OnThreadGoalClearClick(object sender, RoutedEventArgs e)
    {
        ThreadGoalBox.Text = string.Empty;
        ThreadGoalSaved?.Invoke(string.Empty);
        ApplyThreadGoal(null);
        ThreadGoalPanel.Visibility = Visibility.Collapsed;
    }

    private void OnCompactionBannerRun(object sender, RoutedEventArgs e)
    {
        CompactionSuggestBanner.Visibility = Visibility.Collapsed;
        CompactThreadRequested?.Invoke();
    }

    private void OnCompactionBannerDismiss(object sender, RoutedEventArgs e)
    {
        _compactionHintDismissed = true;
        CompactionSuggestBanner.Visibility = Visibility.Collapsed;
    }

    private void OnProjectSuggestAccept(object sender, RoutedEventArgs e)
    {
        var cb = _projectSuggestAccept;
        HideProjectSuggestion();
        cb?.Invoke();
    }

    private void OnProjectSuggestDismiss(object sender, RoutedEventArgs e)
    {
        var cb = _projectSuggestDismiss;
        HideProjectSuggestion();
        cb?.Invoke();
    }

    // ── Меню чипа пространства и меню тредов ─────────────────────────────────

    private static MenuItem MakeMenuItem(string header, string automationId, Action onClick,
        bool isChecked = false, bool isEnabled = true)
    {
        // TextBlock-заголовок: MaxWidth+многоточие держат меню компактным,
        // а AutomationProperties.Name сохраняет полный текст для UIA/поиска по тексту.
        var mi = new MenuItem
        {
            Header = new TextBlock
            {
                Text = header,
                MaxWidth = 280,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            },
            ToolTip = header.Length > 40 ? header : null,
            IsCheckable = isChecked,
            IsChecked = isChecked,
            IsEnabled = isEnabled,
        };
        AutomationProperties.SetAutomationId(mi, automationId);
        AutomationProperties.SetName(mi, header);
        mi.Click += (_, _) => onClick();
        return mi;
    }

    private void RebuildSpaceMenu()
    {
        if (_spaceMenu == null) return;
        _spaceMenu.Items.Clear();
        var st = _spaceState;

        // Режим роутера: Авто / Закреплено (радио-пара).
        _spaceMenu.Items.Add(MakeMenuItem(UiText.Tr("Режим: Авто (роутер)", "Mode: Auto (router)"), "SpaceModeAutoItem",
            () => SpacePinModeChanged?.Invoke(false), isChecked: !st.IsPinned));
        _spaceMenu.Items.Add(MakeMenuItem(UiText.Tr("Режим: Закреплено (без автопереключений)", "Mode: Pinned (no auto switching)"), "SpaceModePinnedItem",
            () => SpacePinModeChanged?.Invoke(true), isChecked: st.IsPinned));
        _spaceMenu.Items.Add(new Separator());

        // «Общий чат» — всегда доступен.
        _spaceMenu.Items.Add(MakeMenuItem(UiText.Tr("Общий чат", "General chat"), "SpaceMenuGeneralItem",
            () => SpaceSelectionRequested?.Invoke(null, true), isChecked: st.ActiveProjectId == null));

        // Сферы жизни: все 6 системных сфер доступны в меню всегда (пустые — со счётчиком 0).
        var areas = st.Spaces.Where(s => s.IsSystemArea).ToList();
        if (areas.Count > 0)
        {
            _spaceMenu.Items.Add(MakeMenuItem(UiText.Tr("Сферы", "Life areas"), "SpaceMenuAreasHeader", () => { }, isEnabled: false));
            foreach (var area in areas)
            {
                var id = area.ProjectId;
                var suffix = area.ThreadCount > 0 ? $"  · {area.ThreadCount}" : "";
                _spaceMenu.Items.Add(MakeMenuItem(
                    (area.IsIsolated ? "🔒 " : "   ") + area.Name + suffix,
                    $"SpaceItem_{id}", () => SpaceSelectionRequested?.Invoke(id, true),
                    isChecked: area.IsActive));
            }
        }

        // Рабочие проекты (замок у NDA/изолированных).
        var projects = st.Spaces.Where(s => !s.IsSystemArea && s.ProjectId != null).ToList();
        if (projects.Count > 0)
        {
            _spaceMenu.Items.Add(MakeMenuItem(UiText.Tr("Проекты", "Projects"), "SpaceMenuProjectsHeader", () => { }, isEnabled: false));
            foreach (var proj in projects)
            {
                var id = proj.ProjectId;
                var suffix = proj.ThreadCount > 0 ? $"  · {proj.ThreadCount}" : "";
                _spaceMenu.Items.Add(MakeMenuItem(
                    (proj.IsIsolated ? "🔒 " : "   ") + proj.Name + suffix,
                    $"SpaceItem_{id}", () => SpaceSelectionRequested?.Invoke(id, true),
                    isChecked: proj.IsActive));
            }
        }

        _spaceMenu.Items.Add(new Separator());
        _spaceMenu.Items.Add(MakeMenuItem(UiText.Tr("Управление пространствами…", "Manage spaces…"), "SpacesManagerItem",
            () => OpenSpacesManagerRequested?.Invoke()));
    }

    private void RebuildThreadsMenu()
    {
        if (_threadsMenu == null) return;
        _threadsMenu.Items.Clear();
        var threads = _spaceState.RecentThreads;

        if (threads.Count == 0)
        {
            _threadsMenu.Items.Add(MakeMenuItem(UiText.Tr("Нет тредов", "No threads"), "ThreadsEmptyItem", () => { }, isEnabled: false));
        }
        else
        {
            foreach (var t in threads)
            {
                var id = t.MeetingId;
                var header = string.IsNullOrWhiteSpace(t.Subtitle)
                    ? t.Title
                    : $"{t.Title}  ·  {t.Subtitle}";
                _threadsMenu.Items.Add(MakeMenuItem(header, $"ThreadItem_{id}",
                    () => OpenThreadRequested?.Invoke(id), isChecked: t.IsActive));
            }
        }

        _threadsMenu.Items.Add(new Separator());
        _threadsMenu.Items.Add(MakeMenuItem(UiText.Tr("Открыть историю встреч…", "Open meeting history…"), "ThreadsHistoryItem",
            () => OpenThreadHistoryRequested?.Invoke()));
    }
}
