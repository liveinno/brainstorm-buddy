using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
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
        var spaces = new List<SpaceItem> { new(null, "— Без пространства —") };
        try
        {
            if (projectsProvider != null)
                foreach (var p in projectsProvider())
                    spaces.Add(new SpaceItem(p.Id, p.Name));
        }
        catch { /* проектный список — некритично */ }
        SpaceCombo.ItemsSource = spaces;
        SpaceCombo.SelectedIndex = 0;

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

    private void FillPreview(IReadOnlyList<ImportPreviewItem> items)
    {
        _allItems.Clear();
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
        PlaybookPanel.Visibility = Visibility.Collapsed;
        SummaryText.Text = "";
        RunProgress.Value = 0;
        RunProgress.Maximum = selected.Count;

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

        var progress = new Progress<ImportProgress>(p =>
        {
            RunProgress.Maximum = Math.Max(1, p.Total);
            RunProgress.Value = Math.Min(p.Current, p.Total);
            RunStage.Text = p.Message;
            if (p.Stage is "error" or "done") Log(p.Message);
        });

        try
        {
            _lastResult = await _service.ImportAsync(selected, options, progress,
                _cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            _lastResult = new ImportResult { Canceled = true };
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
        }

        var r = _lastResult;
        SummaryText.Text =
            $"Импортировано: {r.Imported} · Пропущено (дубликаты): {r.SkippedDuplicates}"
            + (r.SkippedEmpty > 0 ? $" · Пустых: {r.SkippedEmpty}" : "")
            + (r.FactsSaved > 0 ? $" · Фактов: {r.FactsSaved}" : "")
            + (r.FactsDuplicates > 0 ? $" · Фактов-дубликатов: {r.FactsDuplicates}" : "")
            + (r.Errors > 0 ? $" · Ошибок: {r.Errors}" : "")
            + (r.PromptTokens + r.CompletionTokens > 0
                ? $" · Токенов: {r.PromptTokens + r.CompletionTokens}" : "")
            + (r.Canceled ? " · ОСТАНОВЛЕНО" : "");
        foreach (var err in r.ErrorDetails.Take(30)) Log($"✗ {err}");

        if (r.PlaybookProposal != null)
        {
            PlaybookPreview.Text = r.PlaybookProposal;
            PlaybookPanel.Visibility = Visibility.Visible;
        }
        UpdateStepUi();
    }

    private async void OnApplyPlaybook(object sender, RoutedEventArgs e)
    {
        var r = _lastResult;
        if (r?.PlaybookProposal == null || r.PlaybookProjectId == null)
        {
            AppMessageBox.Show(this,
                "Предложение готово только для выбранного пространства.",
                "Импорт", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ApplyPlaybookBtn.IsEnabled = false;
        try
        {
            var ok = await _service.ApplyPlaybookAsync(r.PlaybookProjectId.Value,
                r.PlaybookProposal).ConfigureAwait(true);
            Log(ok ? "✓ Дополнение применено к Playbook пространства"
                   : "✗ Пространство не найдено — изменения не применены");
            SummaryText.Text += ok ? " · Playbook обновлён" : " · Playbook НЕ обновлён";
        }
        finally
        {
            ApplyPlaybookBtn.IsEnabled = true;
        }
    }

    private void OnPause(object sender, RoutedEventArgs e)
    {
        if (_service.IsPaused)
        {
            _service.Resume();
            _extractor?.Resume();
            PauseBtn.Content = "Пауза";
            Log("▶ Продолжено");
        }
        else
        {
            _service.Pause();
            _extractor?.Pause();
            PauseBtn.Content = "Продолжить";
            Log("⏸ Пауза — текущий шаг завершится и импорт встанет");
        }
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        _service.Resume();
        _extractor?.Resume();
        StopBtn.IsEnabled = false;
        Log("■ Остановка…");
    }

    private void OnClose(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            var res = AppMessageBox.Show(this,
                "Импорт ещё идёт. Остановить и закрыть?",
                "Импорт", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;
            _cts?.Cancel();
        }
        Close();
    }

    private void Log(string line)
    {
        RunLog.Items.Add(line);
        if (RunLog.Items.Count > 0)
            RunLog.ScrollIntoView(RunLog.Items[RunLog.Items.Count - 1]);
    }
}
