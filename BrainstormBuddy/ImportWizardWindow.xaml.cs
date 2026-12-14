using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BrainstormBuddy.Core.Import;
using BrainstormBuddy.Memory;
using BrainstormBuddy.Tools.Host;
namespace BrainstormBuddy;

/// <summary>
/// Мастер универсального импорта диалогов (BB-085). Три шага:
/// 1) выбор источника (файл экспорта ChatGPT/Claude, локальные папки
/// Codex/Claude Code/OMP, вкладка браузера через Browser Relay),
/// 2) превью диалогов + целевое пространство + режим,
/// 3) прогресс/лог + предпросмотр Playbook + итоговая сводка.
/// Окно самодостаточно: сервис и релей передаются извне, парсинг/дедуп —
/// в BrainstormBuddy.Core.Import.
/// </summary>
public partial class ImportWizardWindow : Window
{
    /// <summary>Строка целевого пространства в комбо.</summary>
    public sealed record SpaceItem(long? Id, string Name);

    private readonly UniversalImportService _service;
    private readonly IBrowserRelayClient? _relay;
    private readonly ObservableCollection<ImportPreviewItem> _items = new();
    private readonly List<ImportPreviewItem> _allItems = new();
    private readonly List<BrowserConversationTarget> _browserTargets = new();
    private BrowserConversationExtractor? _extractor;
    private CancellationTokenSource? _cts;
    private int _step = 1;
    private ImportResult? _lastResult;
    private bool _running;

    // Проекция прогресса на шаге 3 — связанная и прореженная:
    // отчёты сервиса копятся в очередях и сбрасываются таймером.
    private const int MaxLogLines = 400;
    private const int MaxFactGroups = 60;
    private const int MaxFactRowsPerGroup = 40;
    private readonly ObservableCollection<FactGroupVm> _factGroups = new();
    private readonly List<string> _pendingLog = new();
    private readonly List<FactGroupVm> _pendingGroups = new();
    private ImportProgress? _pendingProgress;
    private readonly DispatcherTimer _flushTimer;
    private readonly Stopwatch _runClock = new();
    private string? _lastLoggedStage;

    /// <summary>Строка факта в списке IW_FactsList.</summary>
    private sealed class FactRowVm
    {
        public required string Glyph { get; init; }
        public required System.Windows.Media.Brush GlyphBrush { get; init; }
        public required string Text { get; init; }
    }

    /// <summary>Группа фактов одного диалога (заголовок + строки).</summary>
    private sealed class FactGroupVm
    {
        public required string Header { get; init; }
        public required List<FactRowVm> Facts { get; init; }
    }

    /// <summary>
    /// Конструктор мастера. Подключение в MemoryCenterWindow/SettingsWindow:
    /// <code>
    /// var w = new ImportWizardWindow(
    ///     new UniversalImportService(memoryStore, appDataDir, apiClient),
    ///     browserRelay,                      // null — карточка браузера покажет диагностику
    ///     () => memoryStore.ListProjects()); // пространства для комбо
    /// w.Owner = this;
    /// w.ShowDialog();
    /// </code>
    /// </summary>
    /// <param name="service">Движок импорта (см. UniversalImportService).</param>
    /// <param name="relay">Клиент Browser Relay; null — браузерный источник недоступен.</param>
    /// <param name="projectsProvider">Провайдер пространств для комбо целевого проекта
    /// (null — комбо получит только «Без пространства»).</param>
    public ImportWizardWindow(UniversalImportService service,
        IBrowserRelayClient? relay = null,
        Func<IReadOnlyList<MemoryProject>>? projectsProvider = null)
    {
        InitializeComponent();
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _relay = relay;

        PreviewList.ItemsSource = _items;
        FactsList.ItemsSource = _factGroups;
        var spaces = new List<SpaceItem>
        {
            new(null, UiText.Tr("— Без пространства —", "— No space —"))
        };
        try
        {
            if (projectsProvider != null)
                foreach (var p in projectsProvider())
                    spaces.Add(new SpaceItem(p.Id, p.Name));
        }
        catch { /* проектный список — некритично */ }
        SpaceCombo.ItemsSource = spaces;
        SpaceCombo.SelectedIndex = 0;

        // RU/EN для динамических областей шага 3 (статичные подписи мастера
        // намеренно литеральные RU-first — см. XAML).
        RunStage.Text = UiText.Tr("Подготовка…", "Preparing…");
        FactsHeader.Text = UiText.Tr("Извлечённые факты", "Extracted facts");
        FactsEmpty.Text = UiText.Tr(
            "Факты появятся здесь по мере обработки диалогов.",
            "Facts will appear here as dialogs are processed.");
        PlaybookHeader.Text = UiText.Tr(
            "Предложенное дополнение к Playbook — текст можно отредактировать. Применится только по кнопке ниже:",
            "Proposed Playbook addition — the text is editable. Applied only via the button below:");
        ApplyPlaybookBtn.Content = UiText.Tr("Применить в Playbook пространства",
            "Apply to the space Playbook");
        PauseBtn.Content = UiText.Tr("Пауза", "Pause");
        StopBtn.Content = UiText.Tr("Остановить", "Stop");

        _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _flushTimer.Tick += (_, _) => FlushUi();

        DetectSources();
        UpdateStepUi();
    }

    // ════════════════════════ Шаг 1: источник ════════════════════════

    /// <summary>Подсветка найденных локальных папок в подсказках карточек.</summary>
    private void DetectSources()
    {
        try
        {
            var found = LocalConversationParsers.DetectLocalSources();
            foreach (var d in found)
            {
                var hint = d.Kind switch
                {
                    ImportSourceKind.Codex => SrcCodexHint,
                    ImportSourceKind.ClaudeCode => SrcClaudeCodeHint,
                    ImportSourceKind.Omp => SrcOmpHint,
                    _ => null,
                };
                if (hint != null)
                    hint.Text = $"Найдено: {d.SessionCount} сессий в {d.Path}";
            }
            if (found.Count == 0)
                SourceStatus.Text = "Локальные папки агентов (~/.codex, ~/.claude, ~/.omp) не найдены — выберите файл экспорта или откройте чат в браузере.";
        }
        catch { /* автопоиск best-effort */ }
    }

    private void OnSourceFile(object sender, RoutedEventArgs e)
    {
        var kind = ReferenceEquals(sender, SrcChatGpt)
            ? ImportSourceKind.ChatGpt : ImportSourceKind.Claude;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = kind == ImportSourceKind.ChatGpt
                ? "Экспорт ChatGPT (zip или conversations.json)"
                : "Экспорт Claude (zip или conversations.json)",
            Filter = "Экспорт (*.zip;*.json)|*.zip;*.json|Все файлы|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        _ = LoadFileSourceAsync(dlg.FileName, kind);
    }

    private void OnSourceFolder(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)?.Tag as string;
        var kind = tag switch
        {
            "codex" => ImportSourceKind.Codex,
            "claudecode" => ImportSourceKind.ClaudeCode,
            "omp" => ImportSourceKind.Omp,
            _ => ImportSourceKind.Codex,
        };
        var detected = LocalConversationParsers.DetectLocalSources()
            .FirstOrDefault(d => d.Kind == kind);
        var dir = detected?.Path ?? PickFolder(kind switch
        {
            ImportSourceKind.Codex => "Папка сессий Codex (~/.codex)",
            ImportSourceKind.ClaudeCode => "Папка сессий Claude Code (~/.claude)",
            _ => "Папка сессий OMP (~/.omp/agent/sessions)",
        });
        if (dir == null) return;
        _ = LoadFileSourceAsync(dir, kind);
    }

    private static string? PickFolder(string title)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = title,
            UseDescriptionForTitle = true,
        };
        return dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK
            ? dlg.SelectedPath : null;
    }

    private async void OnSourceBrowser(object sender, RoutedEventArgs e)
    {
        if (_relay == null)
        {
            SourceStatus.Text = "Browser Relay не настроен — браузерный импорт недоступен.";
            return;
        }
        _extractor = new BrowserConversationExtractor(_relay);
        SourceStatus.Text = "Проверяю Browser Relay и открытые вкладки…";
        try
        {
            var problem = await _extractor.DiagnoseAsync(CancellationToken.None);
            if (problem != null) { SourceStatus.Text = problem; return; }
            var targets = await _extractor.ListTargetsAsync(CancellationToken.None);
            if (targets.Count == 0)
            {
                SourceStatus.Text = "Открытых вкладок с поддерживаемыми чатами нет.";
                return;
            }
            _browserTargets.Clear();
            _browserTargets.AddRange(targets);
            // Ленивые превью: реплики дочитает ConversationLoader в прогоне.
            var items = targets.Select(t => new ImportPreviewItem
            {
                Conversation = new ImportedConversation
                {
                    Source = ImportSourceKind.Browser,
                    Provider = t.ProviderId,
                    ExternalId = BrowserConversationExtractor.ExternalIdFor(t),
                    Title = string.IsNullOrWhiteSpace(t.Title) ? t.ProviderLabel : t.Title,
                    SourceUrl = t.Url,
                },
            }).ToList();
            _service.MarkAlreadyImported(items);
            FillPreview(items);
            SourceStatus.Text = "";
            GoToStep(2);
        }
        catch (Exception ex)
        {
            SourceStatus.Text = $"Browser Relay: {ex.Message}";
        }
    }

    private async Task LoadFileSourceAsync(string path, ImportSourceKind kind)
    {
        SourceStatus.Text = $"Читаю {Path.GetFileName(path)}…";
        SetSourceButtons(false);
        try
        {
            var warnings = new List<string>();
            var convs = await LocalConversationParsers.ParseAsync(path, kind,
                onWarning: w => warnings.Add(w)).ConfigureAwait(true);
            if (convs.Count == 0)
            {
                SourceStatus.Text = "Диалогов не найдено — проверьте формат источника.";
                return;
            }
            var items = convs.Select(c => new ImportPreviewItem { Conversation = c }).ToList();
            _service.MarkAlreadyImported(items);
            FillPreview(items);
            SourceStatus.Text = warnings.Count > 0
                ? $"Пропущено записей: {warnings.Count} (см. журнал импорта)" : "";
            foreach (var w in warnings.Take(50)) Log($"⚠ {w}");
            GoToStep(2);
        }
        catch (Exception ex)
        {
            SourceStatus.Text = $"Не удалось прочитать источник: {ex.Message}";
        }
        finally
        {
            SetSourceButtons(true);
        }
    }

    private void SetSourceButtons(bool enabled)
    {
        SrcChatGpt.IsEnabled = SrcClaude.IsEnabled = SrcCodex.IsEnabled
            = SrcClaudeCode.IsEnabled = SrcOmp.IsEnabled = SrcBrowser.IsEnabled = enabled;
    }

    private void OnPreviewItemPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ImportPreviewItem.Selected))
            UpdatePreviewCount();
    }

    private void FillPreview(IReadOnlyList<ImportPreviewItem> items)
    {
        foreach (var old in _allItems)
            old.PropertyChanged -= OnPreviewItemPropertyChanged;
        _allItems.Clear();
        foreach (var item in items)
            item.PropertyChanged += OnPreviewItemPropertyChanged;
        _allItems.AddRange(items);
        ApplyFilter();
    }

    // ════════════════════════ Шаг 2: фильтр/выбор ════════════════════════

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        var q = (SearchBox.Text ?? "").Trim();
        _items.Clear();
        foreach (var it in _allItems)
            if (q.Length == 0 || it.Conversation.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || it.SourceLabel.Contains(q, StringComparison.OrdinalIgnoreCase))
                _items.Add(it);
        UpdatePreviewCount();
    }

    private void UpdatePreviewCount()
    {
        var sel = _allItems.Count(i => i.Selected);
        var dup = _allItems.Count(i => i.AlreadyImported);
        PreviewCount.Text = $"{_allItems.Count} диалогов · выбрано {sel}"
            + (dup > 0 ? $" · уже импортировано {dup}" : "");
        UpdateStepUi(); // доступность «Импортировать» зависит от выбора
    }

    private void OnSelectAll(object sender, RoutedEventArgs e)
    {
        foreach (var it in _allItems)
            if (!it.AlreadyImported) it.Selected = true;
        UpdatePreviewCount();
    }

    private void OnSelectNone(object sender, RoutedEventArgs e)
    {
        foreach (var it in _allItems) it.Selected = false;
        UpdatePreviewCount();
    }

    private ImportMode CurrentMode =>
        ModeFacts.IsChecked == true ? ImportMode.MemoryFacts
        : ModePlaybook.IsChecked == true ? ImportMode.PlaybookStyle
        : ImportMode.ThreadArchive;

    // ════════════════════════ Навигация ════════════════════════

    private void GoToStep(int step)
    {
        _step = step;
        PanelSource.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        PanelPreview.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        PanelRun.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStepUi();
    }

    private void UpdateStepUi()
    {
        Step1Label.Foreground = (System.Windows.Media.Brush)
            FindResource(_step == 1 ? "AccentBrush" : "TextDimBrush");
        Step2Label.Foreground = (System.Windows.Media.Brush)
            FindResource(_step == 2 ? "AccentBrush" : "TextDimBrush");
        Step3Label.Foreground = (System.Windows.Media.Brush)
            FindResource(_step == 3 ? "AccentBrush" : "TextDimBrush");
        Step1Label.FontWeight = _step == 1 ? FontWeights.SemiBold : FontWeights.Normal;
        Step2Label.FontWeight = _step == 2 ? FontWeights.SemiBold : FontWeights.Normal;
        Step3Label.FontWeight = _step == 3 ? FontWeights.SemiBold : FontWeights.Normal;

        BackBtn.Visibility = _step == 2 ? Visibility.Visible : Visibility.Collapsed;
        NextBtn.Visibility = _step == 2 ? Visibility.Visible : Visibility.Collapsed;
        // К шагу 2 переходят карточки источника; дальше — только с выбранными.
        NextBtn.IsEnabled = _allItems.Any(i => i.Selected);
        NextBtn.Content = _step == 2 ? "Импортировать →" : "Далее →";
        PauseBtn.Visibility = _step == 3 && _running ? Visibility.Visible : Visibility.Collapsed;
        StopBtn.Visibility = _step == 3 && _running ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnNext(object sender, RoutedEventArgs e)
    {
        if (_step == 2) _ = RunImportAsync();
    }

    private void OnBack(object? sender = null, RoutedEventArgs? e = null)
    {
        if (_running) return;
        GoToStep(1);
    }

    // ════════════════════════ Шаг 3: прогон ════════════════════════

    private async Task RunImportAsync()
    {
        var selected = _allItems.Where(i => i.Selected)
            .Select(i => i.Conversation).ToList();
        if (selected.Count == 0) return;
        GoToStep(3);
        _running = true;
        _cts = new CancellationTokenSource();
        UpdateStepUi();
        RunLog.Items.Clear();
        _factGroups.Clear();
        _pendingLog.Clear();
        _pendingGroups.Clear();
        _pendingProgress = null;
        _lastLoggedStage = null;
        _lastResult = null;
        HideDetailPanel();
        if (CurrentMode == ImportMode.MemoryFacts)
            ShowDetailPanel(FactsPanel); // факты пополнятся по мере отчётов
        SummaryText.Text = "";
        RunProgress.IsIndeterminate = false;
        RunProgress.Value = 0;
        RunProgress.Maximum = Math.Max(1, selected.Count);
        RunStage.Text = UiText.Tr("Запуск импорта…", "Starting import…");
        _runClock.Restart();
        _flushTimer.Start();

        var options = new ImportOptions
        {
            Mode = CurrentMode,
            ProjectId = (SpaceCombo.SelectedItem as SpaceItem)?.Id,
            ReimportExisting = ReimportCheck.IsChecked == true,
        };
        if (_extractor != null)
        {
            var targets = _browserTargets;
            var extractor = _extractor;
            options.ConversationLoader = async (conv, ct) =>
            {
                var t = targets.FirstOrDefault(x =>
                    BrowserConversationExtractor.ExternalIdFor(x) == conv.ExternalId);
                if (t == null) return conv;
                return await extractor.ExtractAsync(t, ct).ConfigureAwait(false);
            };
        }

        // Прогресс копится и сбрасывается таймером — бар и списки не дёргаются
        // чаще 120 мс даже на длинных прогонах.
        var progress = new Progress<ImportProgress>(OnImportProgress);

        try
        {
            _lastResult = await _service.ImportAsync(selected, options, progress,
                _cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            _lastResult ??= new ImportResult { Canceled = true };
        }
        catch (Exception ex)
        {
            _lastResult = new ImportResult();
            _lastResult.ErrorDetails.Add(ex.Message);
            Log($"✗ {ex.Message}");
        }
        finally
        {
            _running = false;
            _cts?.Dispose();
            _cts = null;
            _flushTimer.Stop();
            FlushUi(); // последняя порция отчётов
            RunElapsed.Text = _runClock.Elapsed.ToString("mm\\:ss");
        }

        var r = _lastResult;
        SummaryText.Text =
            UiText.Tr($"Импортировано: {r.Imported} · Пропущено (дубликаты): {r.SkippedDuplicates}",
                      $"Imported: {r.Imported} · Skipped (duplicates): {r.SkippedDuplicates}")
            + (r.SkippedEmpty > 0 ? UiText.Tr($" · Пустых: {r.SkippedEmpty}",
                $" · Empty: {r.SkippedEmpty}") : "")
            + (r.FactsSaved > 0 ? UiText.Tr($" · Фактов: {r.FactsSaved}",
                $" · Facts: {r.FactsSaved}") : "")
            + (r.FactsDuplicates > 0 ? UiText.Tr($" · Фактов-дубликатов: {r.FactsDuplicates}",
                $" · Duplicate facts: {r.FactsDuplicates}") : "")
            + (r.FactsInvalid > 0 ? UiText.Tr($" · Отклонено фактов: {r.FactsInvalid}",
                $" · Rejected facts: {r.FactsInvalid}") : "")
            + (r.FactsStorageErrors > 0 ? UiText.Tr(
                $" · Не сохранено (хранилище): {r.FactsStorageErrors}",
                $" · Not saved (storage): {r.FactsStorageErrors}") : "")
            + (r.Errors > 0 ? UiText.Tr($" · Ошибок: {r.Errors}",
                $" · Errors: {r.Errors}") : "")
            + (r.PromptTokens + r.CompletionTokens > 0
                ? UiText.Tr($" · Токенов: {r.PromptTokens + r.CompletionTokens}",
                    $" · Tokens: {r.PromptTokens + r.CompletionTokens}") : "")
            + (r.Canceled ? UiText.Tr(" · ОСТАНОВЛЕНО", " · STOPPED") : "");
        foreach (var err in r.ErrorDetails.Take(30)) Log($"✗ {err}");

        if (r.PlaybookProposal != null)
        {
            PlaybookPreview.Text = r.PlaybookProposal;
            ShowDetailPanel(PlaybookPanel);
        }
        UpdateStepUi();
    }

    // ─────────── Проекция прогресса: очередь → FlushUi (≤ раза в 120 мс) ───────────

    private void OnImportProgress(ImportProgress p)
    {
        if (p.Item != null)
        {
            // Завершённый диалог: строка исхода в лог + факты в нижнюю область.
            _pendingLog.Add(UniversalImportService.DescribeItem(p.Item));
            if (p.Item.Facts is { Count: > 0 })
                _pendingGroups.Add(BuildFactGroup(p.Item));
        }
        else if (p.Indeterminate)
        {
            // Точку долгого запроса логируем один раз — тело окна не пустует,
            // пока идёт вызов модели или загрузка реплик.
            if (_lastLoggedStage != p.Message)
            {
                _pendingLog.Add("→ " + p.Message);
                _lastLoggedStage = p.Message;
            }
        }
        _pendingProgress = p;
    }

    private void FlushUi()
    {
        if (_pendingProgress != null)
        {
            var p = _pendingProgress;
            _pendingProgress = null;
            RunProgress.IsIndeterminate = p.Indeterminate;
            if (!p.Indeterminate)
            {
                RunProgress.Maximum = Math.Max(1, p.Total);
                RunProgress.Value = Math.Clamp(p.Current, 0, Math.Max(1, p.Total));
            }
            RunStage.Text = p.Message;
        }
        foreach (var line in _pendingLog) AppendLogLine(line);
        _pendingLog.Clear();
        foreach (var g in _pendingGroups) _factGroups.Add(g);
        _pendingGroups.Clear();
        while (_factGroups.Count > MaxFactGroups) _factGroups.RemoveAt(0);
        FactsEmpty.Visibility = _factGroups.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;
        if (FactsList.Items.Count > 0)
            FactsList.ScrollIntoView(FactsList.Items[FactsList.Items.Count - 1]);
        if (_running) RunElapsed.Text = _runClock.Elapsed.ToString("mm\\:ss");
    }

    private void AppendLogLine(string line)
    {
        RunLog.Items.Add(line);
        while (RunLog.Items.Count > MaxLogLines) RunLog.Items.RemoveAt(0);
        if (RunLog.Items.Count > 0)
            RunLog.ScrollIntoView(RunLog.Items[RunLog.Items.Count - 1]);
    }

    private FactGroupVm BuildFactGroup(ImportItemReport item)
    {
        var rows = new List<FactRowVm>();
        var facts = item.Facts ?? Array.Empty<ImportFactReport>();
        foreach (var f in facts.Take(MaxFactRowsPerGroup))
            rows.Add(MakeFactRow(f));
        if (facts.Count > MaxFactRowsPerGroup)
            rows.Add(new FactRowVm
            {
                Glyph = "…", GlyphBrush = (System.Windows.Media.Brush)FindResource("TextDimBrush"),
                Text = UiText.Tr($"ещё фактов: {facts.Count - MaxFactRowsPerGroup}",
                                 $"{facts.Count - MaxFactRowsPerGroup} more facts"),
            });
        return new FactGroupVm
        {
            Header = UniversalImportService.DescribeItem(item),
            Facts = rows,
        };
    }

    private FactRowVm MakeFactRow(ImportFactReport f)
    {
        string glyph; string brushKey; string note;
        switch (f.Status)
        {
            case ImportFactStatus.Duplicate:
                glyph = "="; brushKey = "TextDimBrush";
                note = UiText.Tr(" — дубликат", " — duplicate"); break;
            case ImportFactStatus.Invalid:
                glyph = "×"; brushKey = "TextMutedBrush";
                note = UiText.Tr(" — отклонён (невалидный)", " — rejected (invalid)"); break;
            case ImportFactStatus.StorageError:
                glyph = "✕"; brushKey = "ErrorBrush";
                note = UiText.Tr(" — ошибка хранилища", " — storage error"); break;
            default:
                glyph = "✓"; brushKey = "SuccessBrush"; note = ""; break;
        }
        var type = string.IsNullOrWhiteSpace(f.Type) ? "fact" : f.Type;
        return new FactRowVm
        {
            Glyph = glyph,
            GlyphBrush = (System.Windows.Media.Brush)FindResource(brushKey),
            Text = $"[{type}] {f.Content}{note}",
        };
    }

    /// <summary>Показать нижнюю область (факты или превью Playbook) в звёздной
    /// строке с разделителем: регион реально растягивается и ресайзится.</summary>
    private void ShowDetailPanel(FrameworkElement panel)
    {
        FactsPanel.Visibility = ReferenceEquals(panel, FactsPanel)
            ? Visibility.Visible : Visibility.Collapsed;
        PlaybookPanel.Visibility = ReferenceEquals(panel, PlaybookPanel)
            ? Visibility.Visible : Visibility.Collapsed;
        DetailRow.Height = new GridLength(1.4, GridUnitType.Star);
        DetailRow.MinHeight = 130;
        DetailSplitter.Visibility = Visibility.Visible;
        FactsEmpty.Visibility = panel == FactsPanel && _factGroups.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HideDetailPanel()
    {
        FactsPanel.Visibility = Visibility.Collapsed;
        PlaybookPanel.Visibility = Visibility.Collapsed;
        DetailSplitter.Visibility = Visibility.Collapsed;
        DetailRow.Height = GridLength.Auto;
        DetailRow.MinHeight = 0;
    }


    private async void OnApplyPlaybook(object sender, RoutedEventArgs e)
    {
        var r = _lastResult;
        var text = PlaybookPreview.Text.Trim();
        if (r?.PlaybookProjectId == null)
        {
            AppMessageBox.Show(this,
                UiText.Tr("Предложение готово только для выбранного пространства.",
                          "A proposal is available only for a selected space."),
                UiText.Tr("Импорт", "Import"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (text.Length == 0)
        {
            AppMessageBox.Show(this,
                UiText.Tr("Нечего применять — текст предпросмотра пуст.",
                          "Nothing to apply — the preview text is empty."),
                UiText.Tr("Импорт", "Import"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ApplyPlaybookBtn.IsEnabled = false;
        try
        {
            // Применяется отредактированный текст предпросмотра, не исходный
            // ответ модели — пользователь мог его поправить.
            var ok = await _service.ApplyPlaybookAsync(r.PlaybookProjectId.Value,
                text).ConfigureAwait(true);
            Log(ok
                ? UiText.Tr("✓ Дополнение применено к Playbook пространства",
                            "✓ Addition applied to the space Playbook")
                : UiText.Tr("✗ Пространство не найдено — изменения не применены",
                            "✗ Space not found — changes not applied"));
            SummaryText.Text += ok
                ? UiText.Tr(" · Playbook обновлён", " · Playbook updated")
                : UiText.Tr(" · Playbook НЕ обновлён", " · Playbook NOT updated");
        }
        finally
        {
            ApplyPlaybookBtn.IsEnabled = true;
        }
    }

    private void OnPause(object sender, RoutedEventArgs e)
    {
        FlushUi();
        if (_service.IsPaused)
        {
            _service.Resume();
            _extractor?.Resume();
            PauseBtn.Content = UiText.Tr("Пауза", "Pause");
            Log(UiText.Tr("▶ Продолжено", "▶ Resumed"));
        }
        else
        {
            _service.Pause();
            _extractor?.Pause();
            PauseBtn.Content = UiText.Tr("Продолжить", "Resume");
            Log(UiText.Tr("⏸ Пауза — текущий шаг завершится и импорт встанет",
                          "⏸ Paused — the current step finishes, then import halts"));
        }
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        _service.Resume();
        _extractor?.Resume();
        StopBtn.IsEnabled = false;
        FlushUi();
        Log(UiText.Tr("■ Остановка…", "■ Stopping…"));
    }

    private void OnClose(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            var res = AppMessageBox.Show(this,
                UiText.Tr("Импорт ещё идёт. Остановить и закрыть?",
                          "Import is still running. Stop and close?"),
                UiText.Tr("Импорт", "Import"),
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;
            _cts?.Cancel();
        }
        _flushTimer.Stop();
        Close();
    }

    /// <summary>Строка в журнале окна (RunLog) — только UI, факты/контент
    /// сюда не отправляются в файловые логи.</summary>
    private void Log(string line)
    {
        AppendLogLine(line);
    }
}

