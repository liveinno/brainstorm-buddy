using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Threading;
using BrainstormBuddy.Services;
using Point = System.Windows.Point;
using UserControl = System.Windows.Controls.UserControl;

namespace BrainstormBuddy;

public partial class BuddyTaskManagerView : UserControl
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaximumChartGap = Interval * 3;
    private const int HistorySeconds = 60;
    private readonly Queue<HistoryPoint> _history = new(HistorySeconds + 2);
    private static readonly BuddyWorkModule[] Modules = [BuddyWorkModule.Stt, BuddyWorkModule.Tts, BuddyWorkModule.Memory,
        BuddyWorkModule.Chat, BuddyWorkModule.Loopback, BuddyWorkModule.Microphone, BuddyWorkModule.Diarizer,
        BuddyWorkModule.Voice, BuddyWorkModule.Ocr, BuddyWorkModule.Mcp];
    private readonly BuddyTaskManagerRow _processRow = new("Process"), _browserRow = new("Browser");
    private readonly Dictionary<BuddyWorkModule, BuddyTaskManagerRow> _rows = Modules.ToDictionary(m => m, m => new BuddyTaskManagerRow(m.ToString()));
    private BuddyWorkSample[] _work = new BuddyWorkSample[Modules.Length], _previousWork = new BuddyWorkSample[Modules.Length];
    private BuddyModuleMeter? _meter;
    private long _previousWorkTime;
    private readonly ObservableCollection<BuddyTaskManagerRow> _shownRows;
    private BuddyTaskManagerText _text = new(UiText.Lang);
    private DispatcherTimer? _timer;
    private App? _samplingApp;
    private long _sampleCount;
    private WindowsProcessResourceSample? _previousMain;
    private WindowsProcessResourceSample? _previousBrowser;

    public BuddyTaskManagerView()
    {
        InitializeComponent();
        _shownRows = new ObservableCollection<BuddyTaskManagerRow>(new[] { _processRow }.Concat(Modules.Select(m => _rows[m])));
        TasksList.ItemsSource = _shownRows;
        ApplyStaticText();
        ShowSamplerState();
    }

    // The Settings host owns the selection, hide and minimize transitions. The selected-content
    // presenter may reparent this control; a child Loaded event is not a visibility contract.
    internal void SetSampling(App? app)
    {
        _samplingApp = app;
        if (app == null)
        {
            StopSampling();
            return;
        }
        if (_timer != null) return;
        _meter = BuddyModuleMeter.Start();
        _timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = Interval };
        _timer.Tick += OnTick;
        _timer.Start();
        Sample(app);
    }

    private void StopSampling()
    {
        if (_timer is not { } timer) return;
        _timer = null;
        timer.Stop();
        timer.Tick -= OnTick;
        _meter?.Dispose();
        _meter = null;
        _previousWorkTime = 0;
        _previousMain = null;
        if (_previousBrowser.HasValue) _shownRows.Remove(_browserRow);
        _previousBrowser = null;
        _history.Clear();
        CpuTrace.Data = null;
        MemoryTrace.Data = null;
        ShowSamplerState();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _timer)) return;
        if (_samplingApp is { IsShuttingDown: false } app) Sample(app);
        else SetSampling(null);
    }

    private void Sample(App app)
    {
        var main = WindowsProcessResources.SampleCurrent();
        var browser = app.SampleTaskManagerBrowserRoot();
        var logicalCpus = WindowsProcessResources.LogicalProcessorCount;
        var mainCpu = BuddyTaskManagerMetrics.CpuPercent(_previousMain, main, logicalCpus);
        bool firstMainInterval = _previousMain?.CpuTimeTicks == null;
        _previousMain = main;

        if (_text.Language != UiText.Lang)
        {
            _text = new BuddyTaskManagerText(UiText.Lang);
            ApplyStaticText();
        }

        _sampleCount++;
        ShowSamplerState();
        CpuValue.Text = mainCpu != null ? _text.Cpu(mainCpu)
            : main.CpuTimeTicks.HasValue && firstMainInterval && logicalCpus > 0
                ? _text.T("Measuring…", "Замер…") : _text.Unavailable;
        AutomationProperties.SetName(CpuValue, _text.F("CPU: {0}", "ЦП: {0}", CpuValue.Text));
        WorkingSetValue.Text = main.WorkingSetBytes.HasValue ? _text.MiB(main.WorkingSetBytes) : _text.Unavailable;
        AutomationProperties.SetName(WorkingSetValue, _text.F("Working set: {0}", "Рабочий набор: {0}", WorkingSetValue.Text));

        var activity = app.ReadTaskManagerActivity();
        var gpu = app.TaskManagerGpuCells(activity);
        _processRow.Update("BrainstormBuddy", _text.F("PID {0} · Whole process · Working set", "PID {0} · Весь процесс · Рабочий набор", main.ProcessId),
            _text.Cpu(mainCpu), _text.MiB(main.WorkingSetBytes), gpu.Process.Text, gpu.Process.Tip);
        ShowBrowserRow(browser, logicalCpus);
        var identified = ShowSubsystems(app, activity, logicalCpus, gpu.Modules);
        ShowMemoryBalance(app, main, identified);

        _history.Enqueue(new HistoryPoint(main.Timestamp, mainCpu,
            main.WorkingSetBytes is { } bytes ? BuddyTaskManagerMetrics.ToMiB(bytes) : null));
        while (_history.Count > HistorySeconds + 1
            || Stopwatch.GetElapsedTime(_history.Peek().Timestamp, main.Timestamp).TotalSeconds > HistorySeconds)
            _history.Dequeue();
        DrawPlots();
    }

    private void ShowBrowserRow(WindowsProcessResourceSample? browser, uint logicalCpus)
    {
        var row = _browserRow;
        if (browser is { } root)
        {
            row.Update(_text.T("Embedded browser", "Встроенный браузер"),
                _text.F("PID {0} · Root process only, not browser workers", "PID {0} · Только корневой процесс, без дочерних", root.ProcessId),
                _text.Cpu(BuddyTaskManagerMetrics.CpuPercent(_previousBrowser, root, logicalCpus)),
                _text.MiB(root.WorkingSetBytes), "—", "—");
            if (_previousBrowser == null) _shownRows.Insert(1, row);
        }
        else if (_previousBrowser != null) _shownRows.Remove(row);
        _previousBrowser = browser;
    }

    private long? ShowSubsystems(App app, BuddyTaskManagerActivity activity, uint logicalCpus, BuddyGpuCell[] gpu)
    {
        _meter!.Read(_work);
        var now = Stopwatch.GetTimestamp();
        var intervalTicks = _previousWorkTime == 0 ? 0 : Stopwatch.GetElapsedTime(_previousWorkTime, now).Ticks;
        long identified = 0;
        var anyIdentified = false;
        Row(BuddyWorkModule.Stt, "Speech recognition", "Распознавание речи", _text.Stt(activity), "ONNX arena", "Арена ONNX",
            activity.SttEngine switch
            {
                "whisper" => _text.T("native whisper.cpp RAM not measured", "память whisper.cpp не измерена"),
                "remote" => _text.T("external process RAM not counted", "память внешнего процесса не учитывается"),
                _ => null,
            });
        Row(BuddyWorkModule.Tts, "Local speech synthesis", "Локальный синтез речи", _text.Tts(activity.Tts), "Model tensor payload", "Тензоры модели",
            _text.T("engine runtime and graphs not measured", "рантайм и графы движка не измерены"));
        Row(BuddyWorkModule.Memory, "Memory", "Память Buddy", activity.MemoryWorkerRunning ? _text.T("Worker running", "Обработчик запущен") : _text.T("Worker stopped", "Обработчик остановлен"), "Vector cache and E5 arena", "Кэш векторов и арена E5");
        Row(BuddyWorkModule.Chat, "LLM client", "Клиент основной LLM", _text.Chat(activity), "History text in managed heap", "Текст истории в куче .NET");
        Row(BuddyWorkModule.Loopback, "System audio", "Системный звук", _text.Capture(activity.Loopback), "VAD buffer capacity", "Ёмкость буферов VAD");
        Row(BuddyWorkModule.Microphone, "Microphone", "Микрофон", _text.Capture(activity.Microphone), "VAD buffer capacity", "Ёмкость буферов VAD");
        Row(BuddyWorkModule.Diarizer, "Speaker separation", "Разделение спикеров", activity.DiarizerReady ? _text.T("Stream ready", "Поток готов") : _text.T("No ready stream", "Нет готового потока"), "PCM being processed", "PCM в обработке",
            _text.T("native model RAM not measured", "память нативной модели не измерена"));
        Row(BuddyWorkModule.Voice, "Voice session", "Голосовая сессия", _text.Voice(activity.VoiceState), "Queued output PCM", "PCM в очереди воспроизведения");
        Row(BuddyWorkModule.Ocr, "Screen OCR", "Распознавание экрана", _text.Ocr(activity), "Snapshot pixels", "Пиксели снимков",
            _text.T("engine internals not measured", "внутренняя память движка не измерена"));
        Row(BuddyWorkModule.Mcp, "Incoming MCP", "Входящий MCP", _text.Mcp(activity), "JSON being parsed", "JSON в обработке");
        _previousWorkTime = now;
        (_work, _previousWork) = (_previousWork, _work);
        return anyIdentified ? identified : (long?)null;

        void Row(BuddyWorkModule module, string en, string ru, string status, string memEn, string memRu, string? memNote = null)
        {
            var measured = _work[(int)module];
            var ticks = measured.CpuTicks - _previousWork[(int)module].CpuTicks;
            double? percent = intervalTicks > 0 && logicalCpus > 0 && ticks is >= 0
                ? Math.Min(100, ticks.Value * 100d / (logicalCpus * (double)intervalTicks)) : null;
            var bytes = module is BuddyWorkModule.Diarizer or BuddyWorkModule.Mcp ? measured.ActiveInputBytes : app.TaskManagerPayload(module);
            if (bytes is { } counted) { identified += counted; anyIdentified = true; }
            var details = status + "\n" + _text.T(memEn, memRu);
            if (app.TaskManagerArenaStats(module) is { } arena)
                details += _text.F(": in use {0} · reserved {1}", ": занято {0} · зарезервировано {1}",
                    _text.Bytes(arena.InUseBytes), _text.Bytes(arena.CommittedBytes));
            if (memNote != null) details += " · " + memNote;
            if (measured.Finished != 0 || measured.Active != 0)
                details += _text.F(" · .NET allocated since tab opened: {0}", " · .NET: выделено с открытия вкладки: {0}", _text.Bytes(measured.AllocatedBytes));
            _rows[module].Update(_text.T(en, ru), details, _text.Cpu(percent), _text.Bytes(bytes), gpu[(int)module].Text, gpu[(int)module].Tip);
        }
    }

    // Working set is resident in RAM. Private commit can be paged out. The module
    // counters are separate observations and must not be added to either total.
    private void ShowMemoryBalance(App app, WindowsProcessResourceSample main, long? identified)
    {
        var gc = GC.GetGCMemoryInfo();
        ulong? managedCommitted = gc.Index > 0 ? (ulong)gc.TotalCommittedBytes : null;
        var arena = app.TaskManagerArenaTotals();

        // Private resident comes from the same snapshot as the working-set total
        // (PROCESS_MEMORY_COUNTERS_EX2); the remainder is other resident pages — shared
        // images, mapped files, timing — not a proven "actively shared" figure.
        var otherResident = main.WorkingSetBytes is { } ws && main.PrivateWorkingSetBytes is { } pw && ws >= pw
            ? ws - pw : (ulong?)null;
        BalanceWorkingSet.Text = _text.F("Working set (resident): {0} · private {1} · other resident {2}",
            "В ОЗУ: {0} · частные страницы {1} · остальные страницы {2}",
            _text.MiB(main.WorkingSetBytes), _text.MiB(main.PrivateWorkingSetBytes), _text.MiB(otherResident));

        PrivateBytesValue.Text = _text.F("Private commit: {0}", "Частная выделенная память: {0}", _text.MiB(main.PrivateCommitBytes));
        BalanceManaged.Text = _text.F("· .NET heap: {0} committed at last GC", "· Куча .NET: {0} на момент последней сборки мусора", _text.MiB(managedCommitted));
        BalanceArena.Text = arena is { } a
            ? _text.F("· Measured ONNX arenas: allocated {0} · in use {1}", "· Измеренные арены ONNX: выделено {0} · занято {1}",
                _text.MiB(a.CommittedBytes is { } c && c >= 0 ? (ulong)c : (ulong?)null), _text.MiB(a.InUseBytes >= 0 ? (ulong)a.InUseBytes : (ulong?)null))
            : _text.F("· Measured ONNX arenas: {0}", "· Измеренные арены ONNX: {0}",
                app.TaskManagerOnnxSessionsLoaded ? _text.Unavailable : _text.T("no loaded ONNX session", "нет загруженной сессии ONNX"));

        ulong? other = null;
        if (main.PrivateCommitBytes is { } priv && managedCommitted is { } managed)
        {
            var known = managed + (arena?.CommittedBytes is > 0 ? (ulong)arena.Value.CommittedBytes.Value : 0);
            other = priv >= known ? priv - known : null;
        }
        BalanceOther.Text = _text.F("· Other private commit (estimate, incl. unmeasured parts): {0}",
            "· Прочая частная память (оценка, вкл. неизмеренные части): {0}", _text.MiB(other));
        BalanceIdentified.Text = _text.F("Identified module data: {0}. Do not add this figure to the process totals.",
            "Измеренные данные модулей: {0}. Не прибавляйте их к памяти процесса.",
            _text.Bytes(identified));
    }


    private void Hint(FrameworkElement? element, string text)
    {
        if (element == null) return;
        element.ToolTip = text;
        AutomationProperties.SetHelpText(element, text);
    }


    private void ApplyStaticText()
    {
        TitleText.Text = _text.Title;
        AutomationProperties.SetName(this, _text.Title);
        BriefText.Text = _text.T("Charts show the BrainstormBuddy process, not system totals.",
            "Графики показывают показатели процесса BrainstormBuddy, а не всей системы.");
        CpuLabel.Text = _text.T("CPU", "ЦП");
        MemoryLabel.Text = _text.T("Memory · Working set", "Память · Рабочий набор");
        TasksTitle.Text = _text.T("Processes and subsystems", "Процессы и подсистемы");
        ScopeText.Text = _text.T("Process rows show the real resident working set; module rows show only the bytes identified under each name. The module column is not a share of the process — see Memory balance below.",
            "Строки процессов показывают реальный резидентный объём, в строках модулей — только подсчитанные по имени байты. Колонка модулей не равна доле процесса — разложение процесса ниже в «Балансе памяти».");
        TaskHeading.Text = _text.T("Task / activity", "Задача / активность");
        CpuHeading.Text = _text.T("CPU", "ЦП");
        MemoryHeading.Text = _text.T("Memory", "Память");
        GpuHeading.Text = _text.T("GPU", "GPU");
        Hint(GpuHeading, _text.T("The real GPU adapter each module runs on, taken from the live engine's execution provider (DirectML/CUDA/Vulkan) — not the configured preference. The MB figure is this process's video-memory usage on that adapter (DXGI). A dash means the module does not use a GPU or nothing is measured.",
            "Реальный адаптер GPU, на котором работает модуль: по фактическому провайдеру живого движка (DirectML/CUDA/Vulkan), а не по настройке. МБ — сколько видеопамяти на этом адаптере держит наш процесс (DXGI). Прочерк — модуль не использует GPU или замера нет."));
        Hint(MemoryHeading, _text.T("Process rows: resident working set. Module rows: only the bytes named in each row — payload, capacity or arena — never a share of the process total.",
            "Строки процессов: резидентный рабочий набор. Строки модулей: только указанный в строке объём — данные, ёмкость или арена — никогда доля процесса."));
        UnitsText.Text = _text.T("CPU is a share of machine capacity. Module memory lists only the bytes named in the row — engine internals, shared libraries and the .NET runtime are not attributed to modules. .NET allocations are cumulative since opening the tab, not retained RAM. A dash means no measurement.",
            "ЦП — доля мощности компьютера. В памяти модулей — только указанный в строке объём; внутренняя память движков, общие библиотеки и среда .NET модулям не приписываются. Выделения .NET считаются с открытия вкладки, это не занятая сейчас ОЗУ. Прочерк — нет замера.");
        CpuChartRange.Text = _text.F("0–100 % · Last {0} s", "0–100 % · Последние {0} с", HistorySeconds);
        BalanceTitle.Text = _text.T("Memory balance", "Баланс памяти");
        AutomationProperties.SetName(MemoryBalance, BalanceTitle.Text);
        BalanceNote.Text = _text.T("RAM shows physical pages. Private commit includes memory outside RAM. Module counters cover only the data named in each row.",
            "ОЗУ — физическая память процесса. Частная выделенная память может быть и вне ОЗУ. Строки модулей учитывают только указанные в них данные.");
        Hint(BalanceWorkingSet, _text.T("Physical pages held by the process now, measured in one snapshot. Private pages belong to this process only; other resident pages are the rest — shareable images, mapped files, caches — not a proven actively-shared figure.",
            "Физические страницы процесса сейчас, из одного снимка. Частные — только этого процесса; прочий резидент — остальные: общие образы, отображённые файлы, кэши — без гарантии, что они активно разделяются."));
        Hint(PrivateBytesValue, _text.T("Private committed bytes (MEM_PRIVATE) — memory promised to the process, may be paged out, unlike the resident set. Managed payloads and ONNX arenas live inside it.",
            "Частная выделенная память (MEM_PRIVATE) — обещанные процессу байты, могут быть выгружены, в отличие от резидентного набора. Управляемые данные и арены ONNX входят в неё."));
        Hint(BalanceManaged, _text.T("Bytes the .NET GC heap had committed at the last collection (TotalCommittedBytes): history text, buffers, vector cache and all managed allocations.",
            "Байты, выделенные кучей .NET на момент последней сборки (TotalCommittedBytes): текст истории, буферы, кэш векторов и все выделения .NET."));
        Hint(BalanceArena, _text.T("Committed chunks of loaded ONNX Runtime arenas (TotalAllocated). In-use tensors are a subset; the difference is free arena space kept for reuse.",
            "Выделенные блоки загруженных арен ONNX Runtime (TotalAllocated). Занятые тензоры — часть этого объёма; разница — свободное место арены, оставленное под повторное использование."));
        Hint(BalanceOther, _text.T("Estimate: private commit minus the last known .NET heap and the measured ONNX arenas. It includes unattributed memory such as engine data, stacks and native heaps.",
            "Оценка: частная выделенная память за вычетом последнего замера кучи .NET и измеренных арен ONNX. Сюда входят неучтённые данные движков, стеки и нативные кучи."));
        Hint(BalanceIdentified, _text.T("Sum of the named module counters. These are not separate allocations on top of the process totals.",
            "Сумма показателей модулей из таблицы. Это не дополнительный расход сверх памяти процесса."));
    }

    private void ShowSamplerState()
    {
        SamplingStateText.Text = _timer != null ? _text.T("Live · Updates about once a second", "Замер · Примерно раз в секунду")
            : _text.T("Sampling paused", "Замер приостановлен");
        SampleCountText.Text = _text.F("Samples: {0:N0}", "Замеров: {0:N0}", _sampleCount);
    }

    private void OnChartSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_timer != null) DrawPlots();
    }

    private void DrawPlots()
    {
        if (_previousMain is not { } latest) return;
        double peak = 0;
        foreach (var point in _history) peak = Math.Max(peak, point.MemoryMiB ?? 0);
        // Round up to an explicit axis in MiB rather than stretching to the sample bounds.
        var memoryCeiling = Math.Max(256d, Math.Ceiling(peak / 256d) * 256d);
        MemoryChartRange.Text = _text.F("0–{0:N0} MiB · Last {1} s", "0–{0:N0} МиБ · Последние {1} с", memoryCeiling, HistorySeconds);
        CpuTrace.Data = Plot(CpuChart.ActualWidth, CpuChart.ActualHeight, latest.Timestamp, 100, memory: false);
        MemoryTrace.Data = Plot(MemoryChart.ActualWidth, MemoryChart.ActualHeight, latest.Timestamp, memoryCeiling, memory: true);
    }

    private StreamGeometry? Plot(double width, double height, long end, double ceiling, bool memory)
    {
        if (width <= 2 || height <= 2 || _history.Count < 2) return null;
        var path = new StreamGeometry();
        using (var geometry = path.Open())
        {
            long? previous = null;
            foreach (var sample in _history)
            {
                var value = memory ? sample.MemoryMiB : sample.CpuPercent;
                if (value is not { } measured)
                {
                    previous = null;
                    continue;
                }
                var age = Stopwatch.GetElapsedTime(sample.Timestamp, end).TotalSeconds;
                var point = new Point(1 + (width - 2) * (1 - age / HistorySeconds),
                    1 + (height - 2) * (1 - measured / ceiling));
                if (previous is { } before && Stopwatch.GetElapsedTime(before, sample.Timestamp) <= MaximumChartGap)
                    geometry.LineTo(point, isStroked: true, isSmoothJoin: false);
                else
                    geometry.BeginFigure(point, isFilled: false, isClosed: false);
                previous = sample.Timestamp;
            }
        }
        path.Freeze();
        return path;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new TaskManagerPeer(this);

    private sealed class TaskManagerPeer(BuddyTaskManagerView owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(BuddyTaskManagerView);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
    }

    private readonly record struct HistoryPoint(long Timestamp, double? CpuPercent, double? MemoryMiB);
}
