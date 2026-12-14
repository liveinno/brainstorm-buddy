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

/// <summary>Пространство в меню чипа: сфера, проект или «Общий чат» (ProjectId=null).</summary>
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
    bool IsArchived,
    BrainstormBuddy.Transcription.ThreadWorkStatus WorkStatus = BrainstormBuddy.Transcription.ThreadWorkStatus.Idle);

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

    /// <summary>Запрос перечитать список при открытии меню пространства.</summary>
    public event Action? SpaceMenuRefreshRequested;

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
    public event Func<string, IReadOnlyList<string>, Task<bool>>? ThreadGoalSaved;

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
        _spaceMenu.Opened += (_, _) =>
        {
            RebuildSpaceMenu();
            SpaceMenuRefreshRequested?.Invoke();
        };
        SpaceChipButton.ContextMenu = _spaceMenu;

        _threadsMenu = new ContextMenu();
        AutomationProperties.SetAutomationId(_threadsMenu, "ThreadsMenu");
        _threadsMenu.Opened += (_, _) =>
        {
            // Ширина — от рабочей области: реальные заголовки видны целиком,
            // очень длинные режутся многоточием, но меню не шире экрана.
            _threadsMenu.MaxWidth = Math.Clamp(SystemParameters.WorkArea.Width * 0.45, 300, 640);
            RebuildThreadsMenu();
        };
        ThreadsMenuButton.ContextMenu = _threadsMenu;
    }

    // ── Применение состояния из App (потокобезопасно через RunOnUi) ──────────

    /// <summary>Обновить чип/меню по снимку состояния роутера пространств.</summary>
    public void ApplySpaceState(OverlaySpaceUiState state)
    {
        RunOnUi(() =>
        {
            var previous = _spaceState;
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
            if (_spaceMenu?.IsOpen == true && (previous.ActiveProjectId != state.ActiveProjectId
                || previous.IsPinned != state.IsPinned || !previous.Spaces.SequenceEqual(state.Spaces)))
                RebuildSpaceMenu();
            if (_threadsMenu?.IsOpen == true && !previous.RecentThreads.SequenceEqual(state.RecentThreads)) RebuildThreadsMenu();
        });
    }

    /// <summary>Цель треда: подсветка кнопки «Цель», превью-плашка и синхронизация поля.</summary>
    public void ApplyThreadGoal(string? goalMarkdown)
    {
        RunOnUi(() =>
        {
            _threadGoal = string.IsNullOrWhiteSpace(goalMarkdown) ? null : goalMarkdown.Trim();
            bool has = _threadGoal != null;

            // Активная цель отмечена золотой рамкой без яркой фоновой заливки.
            ThreadGoalButton.Tag = has ? "ActiveGoal" : null;
            if (has)
            {
                ThreadGoalButton.SetResourceReference(BorderBrushProperty, "WarnBrush");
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
                CloseGoalEditor();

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
                    IReadOnlyList<string>? ImageIds, IReadOnlyList<string>? SourceDetails,
                    IReadOnlyList<BrainstormBuddy.Telegram.TelegramSpoilerBlock>? Spoilers,
                    string? ImageLayout, IReadOnlyList<string>? ImageCaptions)> messages,
        string? headerNotice = null)
    {
        RunOnUi(() =>
        {
            CloseGoalEditor();
            History.Clear();
            CancelViewBoundRequests();
            _scrollAnchorItem = null;
            _llmBlink = false;

            var restored = new List<QaPair>();
            QaPair? pending = null;
            foreach (var (role, text, ts, imageIds, sourceDetails, spoilers, imageLayout, imageCaptions) in messages)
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
                    // 2.73.0: Telegram-спойлеры (sp) восстанавливаются из журнала —
                    // секции файлов не теряются при возврате в тред.
                    if (spoilers is { Count: > 0 }) pending.SetTelegramSpoilers(spoilers);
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
                    if (imageIds is { Count: > 0 }) pending.AnswerImages = ResolveLoadedImageTiles(imageIds, imageCaptions);
                    if (!string.IsNullOrEmpty(imageLayout)) pending.AnswerImageLayout = imageLayout;
                    // Журнальный текст пачки — машинная запись (склейка подписей +
                    // «[image] путь»): в пузыре её заменяют подписи под тайлами —
                    // дубль не показываем. Контекст LLM читает исходную строку.
                    ApplyAnswerCollapsePolicy(pending,
                        !string.IsNullOrEmpty(imageLayout) && imageIds is { Count: > 0 } ? "" : text);
                    pending.SourceDetails = sourceDetails ?? Array.Empty<string>();
                    pending.LlmReceivedAt = ts;
                    restored.Add(pending);
                    pending = null;
                }
            }
            if (pending != null) { FinalizeLoadedPair(pending); restored.Add(pending); }

            foreach (var req in PendingRequests.Where(r => r.ThreadId != null).OrderBy(r => r.RequestId))
            {
                var index = restored.FindLastIndex(row => row.Status != QaStatus.Sending && string.IsNullOrWhiteSpace(row.Answer) &&
                    (row.Question == req.Question || "[secret] " + row.Question == req.Question));
                if (index >= 0 && !req.Pair.HasSeparateQuestion) restored.RemoveAt(index);
                restored.Add(req.Pair);
            }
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
    }

    /// <summary>Плитки вложений из journal imageIds через ChatImageFlow.GetTile
    /// (thumb подгружается там же). id без тайла в сторе — пропускаем.
    /// captions — journal imc: подпись по индексу ImageIds (пустые скрыты).</summary>
    private static List<ChatImageTileVm> ResolveLoadedImageTiles(
        IReadOnlyList<string>? imageIds, IReadOnlyList<string>? captions = null)
    {
        var tiles = new List<ChatImageTileVm>();
        if (imageIds == null) return tiles;
        var flow = App.Current.ChatImages;
        for (var i = 0; i < imageIds.Count; i++)
        {
            var t = flow?.GetTile(imageIds[i]);
            if (t == null) continue;
            if (captions != null && i < captions.Count && !string.IsNullOrWhiteSpace(captions[i]))
                t.Caption = captions[i];
            tiles.Add(t);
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
        // Кастомное размещение: правый край меню ровно под правым краем кнопки;
        // левый клампится к рабочей области — широкое меню не уходит за экран
        // (popupSize известен на момент колбэка, кнопка уже на экране).
        _threadsMenu.Placement = PlacementMode.Custom;
        var buttonLeft = ThreadsMenuButton.PointToScreen(new System.Windows.Point()).X;
        _threadsMenu.CustomPopupPlacementCallback = (popupSize, targetSize, offset) =>
        {
            var x = Math.Max(targetSize.Width - popupSize.Width,
                             SystemParameters.WorkArea.Left + 4 - buttonLeft);
            return new[] { new CustomPopupPlacement(
                new System.Windows.Point(x, targetSize.Height + 4), PopupPrimaryAxis.Horizontal) };
        };
        _threadsMenu.IsOpen = true;
    }

    private void OnNewThreadClick(object sender, RoutedEventArgs e) => NewThreadRequested?.Invoke();

    private void OnCompactThreadClick(object sender, RoutedEventArgs e) => CompactThreadRequested?.Invoke();

    private void OnThreadGoalClick(object sender, RoutedEventArgs e)
    {
        if (ThreadGoalPanel.IsVisible) CloseGoalEditor();
        else OpenThreadGoalPanel();
    }

    public void OpenThreadGoalPanel() => RunOnUi(() =>
    {
        if (!ThreadGoalPanel.IsVisible)
        {
            ThreadGoalBox.Text = _threadGoal ?? string.Empty;
            LoadGoalImageDraft();
            ThreadGoalPanel.Visibility = Visibility.Visible;
        }
        ThreadGoalBox.CaretIndex = ThreadGoalBox.Text.Length;
        Keyboard.Focus(ThreadGoalBox);
    });

    private async void OnThreadGoalSaveClick(object sender, RoutedEventArgs e)
        => await SubmitGoalEditorAsync(clear: false);

    private async void OnThreadGoalClearClick(object sender, RoutedEventArgs e)
        => await SubmitGoalEditorAsync(clear: true);

    private void OnThreadGoalPanelClose(object sender, RoutedEventArgs e) => CloseGoalEditor();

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
        bool isChecked = false, bool isEnabled = true,
        double textMaxWidth = 280, UIElement? leading = null)
    {
        // TextBlock-заголовок: многоточие держит меню компактным,
        // а AutomationProperties.Name сохраняет полный текст для UIA/поиска.
        // leading — бейдж статуса внутри Header: колонка Icon у checkable-айтема
        // зарезервирована шаблоном под галку и глушит иконку (потерянные «часики»).
        var text = new TextBlock
        {
            Text = header,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        if (!double.IsNaN(textMaxWidth)) text.MaxWidth = textMaxWidth;
        object headerContent = text;
        if (leading != null)
        {
            var panel = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(leading, Dock.Left);
            panel.Children.Add(leading);
            panel.Children.Add(text);
            headerContent = panel;
        }
        var mi = new MenuItem
        {
            Header = headerContent,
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

        // Include both built-in and user-created life areas, even with no threads.
        var areas = st.Spaces.Where(s => s.Kind == "area").ToList();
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
        var projects = st.Spaces.Where(s => s.Kind == "project").ToList();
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
                // Статус работы — бейджом внутри заголовка: в колонке Icon у
                // отмеченного (активного) треда шаблон рисует галку и прячет
                // иконку, поэтому «часики» активного треда терялись.
                var badge = t.WorkStatus != BrainstormBuddy.Transcription.ThreadWorkStatus.Idle
                    ? new Controls.ThreadWorkBadge { Status = t.WorkStatus }
                    : null;
                var item = MakeMenuItem(header, $"ThreadItem_{id}",
                    () => OpenThreadRequested?.Invoke(id), isChecked: t.IsActive,
                    textMaxWidth: double.NaN, leading: badge);
                // Усечённый длинный заголовок читается полностью в тултипе.
                item.ToolTip = badge?.ToolTip is string state ? $"{state} — {header}" : header;
                if (badge != null)
                    AutomationProperties.SetHelpText(item, badge.ToolTip?.ToString() ?? "");
                _threadsMenu.Items.Add(item);
            }
        }

        _threadsMenu.Items.Add(new Separator());
        _threadsMenu.Items.Add(MakeMenuItem(UiText.Tr("Открыть историю встреч…", "Open meeting history…"), "ThreadsHistoryItem",
            () => OpenThreadHistoryRequested?.Invoke()));
    }
}
