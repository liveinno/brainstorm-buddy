using BrainstormBuddy.Services;
using BrainstormBuddy.Voice;
using BrainstormBuddy.Voice.Tts;

namespace BrainstormBuddy;

internal readonly record struct BuddyTaskManagerAudioActivity(bool CaptureOpen, bool Muted, int? VadSamples);

internal readonly record struct BuddyTaskManagerActivity(
    BuddyTaskManagerAudioActivity Loopback, BuddyTaskManagerAudioActivity Microphone,
    string? SttEngine, int? SttQueued, int SttInFlight, bool DiarizerReady,
    VoiceTransportState VoiceState, LocalTtsEngineStatus? Tts,
    bool OcrWatcherRunning, int PendingOcrSnapshots,
    bool LlmDisabled, bool LlmPaused, int MeetingLlmTokens,
    bool MemoryWorkerRunning, bool McpPipeRunning, bool McpHttpRunning,
    string? SttProvider, string? DiarizerBackend,
    int WhisperGpuDevice, int TtsGpuDeviceIndex);

// Одна ячейка колонки GPU: компактное имя для таблицы + полное имя адаптера для ToolTip.
internal readonly record struct BuddyGpuCell(string Text, string Tip);

// GPU-столбец таблицы «Процессы и подсистемы»: Process — сводка по модулям,
// Modules индексируются (int)BuddyWorkModule.
internal readonly record struct BuddyTaskManagerGpuCells(BuddyGpuCell Process, BuddyGpuCell[] Modules);

public partial class App
{
    // Read already-published state only. In particular, don't use the lazy TTS/OCR accessors,
    // probe a model/provider or run a SQLite query to render the monitor.
    internal BuddyTaskManagerActivity ReadTaskManagerActivity()
    {
        var audio = AudioEngine;
        var sttQueue = Volatile.Read(ref _chunkReader);
        return new BuddyTaskManagerActivity(
            new(audio?.LoopbackActive == true, audio?.LoopbackMuted == true, AudioBuffer?.CurrentSampleCount),
            new(audio?.MicActive == true, audio?.MicMuted == true, MicAudioBuffer?.CurrentSampleCount),
            SttEngine?.Name, sttQueue is { CanCount: true } ? sttQueue.Count : null, Volatile.Read(ref _sttInFlight),
            Volatile.Read(ref _speakerDiarizer)?.IsReady == true,
            Volatile.Read(ref _voiceSession)?.TransportState ?? VoiceTransportState.Disconnected,
            Volatile.Read(ref _localVoiceTts)?.CurrentStatus,
            _screenWatcher?.IsRunning == true, Volatile.Read(ref _snapQ)?.PendingCount ?? 0,
            Config?.Ui.LlmDisabled == true, IsLlmPaused, TotalTokens,
            Volatile.Read(ref _memoryWorkerTask) is { IsCompleted: false },
            McpHost?.IsRunning == true, McpHttp?.Running == true,
            SttProviderName(), BrainstormBuddy.Core.Speaker.NemotronDiarizer.LastActiveBackend,
            Config?.Audio.WhisperGpuDevice ?? -1, Config?.Voice.Local.TtsGpuDeviceIndex ?? -1);
    }

    // Фактический execution provider живого STT-движка — без ленивых движков и проб.
    // GigaAM: честный ActiveProvider ("CPU" | "DirectML:N"). Whisper: только GPU/CPU-факт
    // из EngineName (Vulkan-индекс устройства движок наружу не отдаёт). remote → null.
    private string? SttProviderName() => SttEngine switch
    {
        BrainstormBuddy.Stt.IGigaamSttEngine g => g.ActiveProvider,
        BrainstormBuddy.Stt.WhisperSttEngine w
            => w.EngineName.Contains("GPU", StringComparison.OrdinalIgnoreCase) ? "Whisper:gpu" : "Whisper:cpu",
        _ => null,
    };

    // The table's module column: bytes identified under each name, in the best measured scope —
    // committed/reserved where the engine reports it, otherwise payload/in-use. Never process RAM.
    internal long? TaskManagerPayload(BuddyWorkModule module) => module switch
    {
        BuddyWorkModule.Loopback => AudioBuffer?.SampleBufferBytes,
        BuddyWorkModule.Microphone => MicAudioBuffer?.SampleBufferBytes,
        BuddyWorkModule.Stt => ArenaHeadline(BuddyModuleMeter.ReadArenaStats(BuddyWorkModule.Stt)),
        BuddyWorkModule.Voice => Volatile.Read(ref _voiceSession)?.BufferedOutputBytes,
        BuddyWorkModule.Tts => Volatile.Read(ref _localVoiceTts)?.ActiveTensorPayloadBytes,
        BuddyWorkModule.Ocr => Volatile.Read(ref _snapQ)?.RetainedPixelBytes,
        BuddyWorkModule.Chat => HistoryTextBytes(),
        BuddyWorkModule.Memory => CombineArenaAndVectors(),
        _ => null,
    };

    // Reserved (committed) arena chunks outrank in-use payload: they are the private commit
    // the process actually holds for the model. InUse alone under-reports a loaded session.
    private static long? ArenaHeadline(OrtArenaStats? stats)
        => stats is { } s ? s.CommittedBytes ?? s.InUseBytes : null;

    private long? CombineArenaAndVectors()
    {
        var arena = ArenaHeadline(BuddyModuleMeter.ReadArenaStats(BuddyWorkModule.Memory));
        var vectors = (MemoryRecall as Memory.Recall.MemoryRecallService)?.VectorPayloadBytes;
        return arena is { } a ? a + (vectors ?? 0) : vectors;
    }

    internal OrtArenaStats? TaskManagerArenaStats(BuddyWorkModule module) => BuddyModuleMeter.ReadArenaStats(module);

    internal OrtArenaStats? TaskManagerArenaTotals() => BuddyModuleMeter.ReadArenaTotals();

    internal bool TaskManagerOnnxSessionsLoaded => BuddyModuleMeter.HasLoadedOnnxSession;

    private long? HistoryTextBytes()
    {
        if (!Monitor.TryEnter(_historyLock)) return null;
        try { return _conversationHistory.Sum(m => (long)m.Content.Length * sizeof(char)); }
        finally { Monitor.Exit(_historyLock); }
    }

    internal WindowsProcessResourceSample? SampleTaskManagerBrowserRoot() => _browserClient?.SampleOwnedBrowserRoot();

    // ---------- GPU-столбец «Процессы и подсистемы» ----------
    // Списки адаптеров кэшируются на процесс: DXGI/WMI/Vulkan-перечисление НЕ дёргается
    // каждый тик монитора. Ленивые WMI/Vulkan-списки грузятся только когда соответствующий
    // модуль реально на GPU.
    private IReadOnlyList<DxgiGpu>? _dxgiAdapters;
    private List<BrainstormBuddy.Native.GpuEnumerator.GpuInfo>? _wmiAdapters;
    private List<BrainstormBuddy.Stt.VulkanDeviceEnumerator.VkDevice>? _vulkanDevices;

    private IReadOnlyList<DxgiGpu> DxgiAdapters()
        => _dxgiAdapters ??= TtsGpuDeviceResolver.HardwareAdapters();

    internal BuddyTaskManagerGpuCells TaskManagerGpuCells(in BuddyTaskManagerActivity activity)
    {
        _vramTick ??= new Dictionary<ulong, BrainstormBuddy.Native.DxgiVramQuery.VramSample?>();
        _vramTick.Clear(); // один замер на адаптер за тик — иначе та же строка удвоится при движении счётчика
        var modules = new BuddyGpuCell[Enum.GetValues<BuddyWorkModule>().Length];
        Array.Fill(modules, new BuddyGpuCell("—", "—"));
        modules[(int)BuddyWorkModule.Memory] = new BuddyGpuCell("CPU", "CPU"); // E5-эмбеддинги и кэш векторов — CPU-рантайм
        modules[(int)BuddyWorkModule.Stt] = SttGpuCell(activity);
        modules[(int)BuddyWorkModule.Tts] = TtsGpuCell(activity);
        modules[(int)BuddyWorkModule.Diarizer] = DiarizerGpuCell(activity);
        // Дедуп по (Text,Tip): два модуля на одном адаптере дают одинаковую ячейку.
        var onGpu = modules.Where(m => m.Text is not ("—" or "CPU")).Distinct();
        // Даже без модулей на GPU сам процесс держит VRAM — WPF/D3D-рендер и
        // 3D-голова VoiceWindow: честный замер по каждому аппаратному адаптеру
        // (модуль и рендер на одном адаптере склеиваются дедупом). Ноль/ошибки
        // везде → прежние «CPU»/«—», прогон помечает UNAVAILABLE.
        var all = onGpu.Concat(RenderVramCells()).Distinct().ToArray();
        var process = all.Length > 0 ? string.Join(" + ", all.Select(c => c.Text))
            : modules.Any(m => m.Text == "CPU") ? "CPU" : "—";
        // ToolTip — по строке на адаптер: полное имя + dedicated/shared VRAM.
        var processTip = all.Length > 0 ? string.Join("\n", all.Select(c => c.Tip)) : process;
        return new BuddyTaskManagerGpuCells(new BuddyGpuCell(process, processTip), modules);
    }

    // VRAM, который держит сам процесс (WPF/D3D-рендер, 3D-голова): по каждому
    // аппаратному адаптеру. Пусто — DXGI недоступен или реально 0 байт.
    private BuddyGpuCell[] RenderVramCells()
        => DxgiAdapters()
            .Where(g => VramOf(g) is { UsedMb: > 0 })
            .Select(AdapterCell)
            .ToArray();

    // Замеры одного тика: luid → снимок (один Query на адаптер — повтор не может
    // разойтись и продублировать адаптер в Process-строке).
    private Dictionary<ulong, BrainstormBuddy.Native.DxgiVramQuery.VramSample?>? _vramTick;

    private BrainstormBuddy.Native.DxgiVramQuery.VramSample? VramOf(DxgiGpu gpu)
    {
        var cache = _vramTick ??= new();
        if (!cache.TryGetValue(gpu.Luid, out var s))
            cache[gpu.Luid] = s = BrainstormBuddy.Native.DxgiVramQuery.Query(gpu.Luid);
        return s;
    }

    private BuddyGpuCell SttGpuCell(in BuddyTaskManagerActivity activity)
    {
        var provider = activity.SttProvider;
        if (provider == null) return new("—", "—");        // remote/внешний движок — адаптер не наш
        if (provider.StartsWith("DirectML:", StringComparison.Ordinal))
        {
            if (int.TryParse(provider["DirectML:".Length..], out var idx)
                && DxgiAdapters().FirstOrDefault(a => a.Index == idx) is { } gpu)
                return AdapterCell(gpu);
            return new("GPU", provider);
        }
        if (provider.Equals("Whisper:gpu", StringComparison.Ordinal)) return WhisperGpuCell(activity);
        return new("CPU", "CPU");                          // "CPU" GigaAM / "Whisper:cpu"
    }

    // Тот же выбор адаптера, что делал GetWhisperEngine: явный WhisperGpuDevice (индекс
    // GpuEnumerator/WMI) либо дискретный с максимумом VRAM, иначе первый в списке.
    private BuddyGpuCell WhisperGpuCell(in BuddyTaskManagerActivity activity)
    {
        var gpus = _wmiAdapters ??= BrainstormBuddy.Native.GpuEnumerator.List();
        var whisperDev = activity.WhisperGpuDevice;
        var pick = whisperDev >= 0
            ? gpus.FirstOrDefault(g => g.Index == whisperDev)
            : gpus.Where(g => !IsIntegratedGpuName(g.Name)).OrderByDescending(g => g.VramMb).FirstOrDefault()
              ?? gpus.FirstOrDefault();
        return pick != null ? AdapterCell(pick.Name) : new BuddyGpuCell("GPU", "GPU");
    }

    private BuddyGpuCell TtsGpuCell(in BuddyTaskManagerActivity activity)
    {
        if (activity.Tts is not { IsLoaded: true } status) return new("—", "—");
        var backend = status.ActiveBackend ?? "";
        // "CUDA (…)" / "DirectML (…)" — GPU-сплиты; "CPU"/"TorchSharp / libtorch CPU" — честный CPU.
        var onGpu = backend.StartsWith("CUDA", StringComparison.OrdinalIgnoreCase)
                    || backend.StartsWith("DirectML", StringComparison.OrdinalIgnoreCase);
        if (!onGpu) return new("CPU", "CPU");
        // Зеркало выбора движка (TtsGpuDeviceResolver.Resolve): явный индекс — DXGI-адаптер,
        // авто (-1) — NVIDIA с максимумом VRAM → дискретный → первый.
        var adapters = DxgiAdapters();
        var ttsDev = activity.TtsGpuDeviceIndex;
        var pick = ttsDev >= 0
            ? adapters.FirstOrDefault(a => a.Index == ttsDev)
            : AutoPickAdapter(adapters);
        return pick != null ? AdapterCell(pick) : new BuddyGpuCell("GPU", backend);
    }

    private BuddyGpuCell DiarizerGpuCell(in BuddyTaskManagerActivity activity)
    {
        var adapters = DxgiAdapters();
        return activity.DiarizerBackend switch
        {
            null => new("—", "—"),
            "cpu" => new("CPU", "CPU"),
            // CUDA device 0 — первый NVIDIA-адаптер (CudaOrdinalOf нумерует их по DXGI-порядку).
            "cuda" => adapters.FirstOrDefault(a => IsNvidiaGpuName(a.Name)) is { } nv ? AdapterCell(nv)
                : AutoPickCell(adapters),
            // Vulkan device 0 — первое устройство vkEnumeratePhysicalDevices (тот же порядок видит нативный код).
            "vulkan" => (_vulkanDevices ??= BrainstormBuddy.Stt.VulkanDeviceEnumerator.List()).FirstOrDefault() is { } vk
                ? AdapterCell(vk.Name) : AutoPickCell(adapters),
            _ => AutoPickCell(adapters),                   // "gpu" и прочие GPU-бэкенды — дискретный адаптер
        };
    }

    private static DxgiGpu? AutoPickAdapter(IReadOnlyList<DxgiGpu> adapters)
        => adapters.Where(a => IsNvidiaGpuName(a.Name)).OrderByDescending(a => a.VramMb).FirstOrDefault()
           ?? adapters.Where(a => !IsIntegratedGpuName(a.Name)).OrderByDescending(a => a.VramMb).FirstOrDefault()
           ?? adapters.FirstOrDefault();

    private BuddyGpuCell AutoPickCell(IReadOnlyList<DxgiGpu> adapters)
        => AutoPickAdapter(adapters) is { } gpu ? AdapterCell(gpu) : new BuddyGpuCell("GPU", "GPU");

    // Имя пришло из WMI/Vulkan-перечисления (Whisper GpuInfo, VkDevice) — сопоставляем
    // DXGI-адаптеру по строке, как GpuEnumerator.DirectMlIndex; нет пары — ячейка без МБ.
    // ВАЖНО: WMI/Vulkan отдают маркетинговое имя ("Intel(R) UHD Graphics 770"),
    // а DXGI-Description урезанное ("Intel(R) UHD Graphics") — поэтому сравнение
    // нормализованное и по префиксу в любую сторону, не по точному равенству.
    private BuddyGpuCell AdapterCell(string fullName)
        => MatchDxgiAdapter(fullName) is { } gpu ? AdapterCell(gpu) : new BuddyGpuCell(ShortGpuName(fullName), fullName);

    private DxgiGpu? MatchDxgiAdapter(string name)
    {
        var probe = NormalizeGpuName(name);
        return DxgiAdapters().FirstOrDefault(a =>
        {
            var n = NormalizeGpuName(a.Name);
            return probe.StartsWith(n, StringComparison.OrdinalIgnoreCase)
                || n.StartsWith(probe, StringComparison.OrdinalIgnoreCase);
        });
    }

    // "Intel(R) UHD   Graphics 770" -> "intel uhd graphics 770" — сравнимая форма
    // для WMI/Vulkan/DXGI имён одного и того же адаптера.
    private static string NormalizeGpuName(string name)
        => string.Join(' ', name.Replace("(R)", "").Replace("(TM)", "")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    // Ячейка «<VRAM> МБ · <короткое имя>»: замер — DXGI QueryVideoMemoryInfo по LUID
    // адаптера. Цифра — потребление VRAM ВСЕГО ПРОЦЕССА на этом адаптере (local +
    // non-local сегменты), а не доля конкретного модуля: одинаковое значение в
    // строках разных модулей — одна и та же процессная величина (ToolTip это
    // проговаривает). COM/DXGI 1.4 недоступен → фолбэк на голое короткое имя.
    private BuddyGpuCell AdapterCell(DxgiGpu gpu)
    {
        var shortName = ShortGpuName(gpu.Name);
        if (VramOf(gpu) is not { } vram)
            return new(shortName, gpu.Name);
        var mb = UiText.Tr("МБ", "MB");
        var text = $"{vram.UsedMb:N0} {mb} · {shortName}";
        var tip = UiText.Lang == "en"
            ? $"{gpu.Name}\nProcess VRAM on this adapter: {vram.UsedMb:N0} / {vram.BudgetMb:N0} {mb} (local {vram.LocalUsedMb:N0} + shared {vram.NonLocalUsedMb:N0}) · adapter capacity: dedicated {vram.DedicatedMb:N0} {mb} · shared {vram.SharedMb:N0} {mb}\nWhole-process usage on this adapter — not the module's share."
            : $"{gpu.Name}\nVRAM процесса на этом адаптере: {vram.UsedMb:N0} / {vram.BudgetMb:N0} {mb} (local {vram.LocalUsedMb:N0} + shared {vram.NonLocalUsedMb:N0}) · ёмкость адаптера: выделенная {vram.DedicatedMb:N0} {mb} · общая {vram.SharedMb:N0} {mb}\nПамять всего процесса на адаптере — не доля модуля.";
        return new(text, tip);
    }

    // Компактное имя для узкой колонки: "NVIDIA GeForce RTX 4060" → "RTX 4060",
    // "Intel(R) UHD Graphics" → "UHD Graphics". Полное имя остаётся в ToolTip.
    private static string ShortGpuName(string name)
    {
        var n = name.Trim();
        foreach (var prefix in new[] { "NVIDIA GeForce ", "NVIDIA ", "Intel(R) ", "AMD Radeon(TM) ", "AMD Radeon ", "AMD " })
            if (n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { n = n[prefix.Length..]; break; }
        n = n.Replace("(R)", "").Replace("(TM)", "").Trim();
        return n.Length == 0 ? name.Trim() : n;
    }

    private static bool IsNvidiaGpuName(string name)
        => name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
           || name.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
           || name.Contains("Quadro", StringComparison.OrdinalIgnoreCase);

    // То же правило «встройки», что GpuEnumerator.IsIntegrated (набор имён из тех же списков).
    private static bool IsIntegratedGpuName(string name)
        => name.Contains("Intel", StringComparison.OrdinalIgnoreCase)
           || name.Contains("UHD", StringComparison.OrdinalIgnoreCase)
           || name.Contains("Iris", StringComparison.OrdinalIgnoreCase)
           || name.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase)
           || name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase);
}
