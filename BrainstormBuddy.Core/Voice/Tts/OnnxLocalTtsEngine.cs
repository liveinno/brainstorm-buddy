using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using BrainstormBuddy.Config;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Voice.Tts;

/// <summary>
/// Внутрипроцессный TTS-движок Qwen3-TTS-12Hz-0.6B (ONNX, voice cloning)
/// поверх NuGet ElBruno.QwenTTS.VoiceCloning 1.11.0 + Microsoft.ML.OnnxRuntime.
///
/// Техника (доказано пробой .work/voice-stage2/probe на RTX 4050 6 ГБ):
///   - локальные веса из каталога модели (modelsDir или artifacts\tts\qwen3-tts-0.6b-onnx),
///     сеть не используется — публичный конструктор VoiceClonePipeline(modelDir,
///     factory) + bounded-адаптер QwenBoundedPipeline (reflection к internal
///     Generate*/Vocoder.Decode — pinned 1.11.0);
///   - референс голоса: preset-каталог voices\&lt;name&gt;\(reference.wav+reference.txt)
///     или config.ReferenceWavPath; embedding кешируется на конфиг голоса;
///   - если в каталоге модели есть tokenizer12hz_encode.onnx и у референса есть
///     транскрипт — ICL-режим (refTokenIds + refAudioCodes), иначе x_vector_only;
///     транскрипт без tokenizer12hz → Warn и честный x_vector_only, не "тихий игнор";
///   - диспетчеризация backend'ов — явный план QwenSessionPlan (очередь ожидаемых
///     сессий), без разбора стек-трейсов; ленивые сессии пакета материализуются
///     один раз — повторные EnqueueExpected фильтруются по _materialized;
///   - выбор backend'а: config.TtsAcceleration / request.Acceleration,
///     "auto" = CUDA-проба → DML-проба → CPU (проба = создание InferenceSession
///     на talker_decode.onnx — самой тяжёлой сессии; нативный EP либо загружается,
///     либо бросает);
///   - VRAM-сплит для 6 ГБ: encoder/prefill на CPU, decode+CP+vocoder на GPU
///     (probe-доказано; при свободной VRAM &lt; ~3.2 ГБ GPU пропускается в пользу CPU,
///     при ≥ ~5 ГБ на CUDA prefill тоже уезжает на GPU — full-GPU режим);
///   - нативный рантайм дефолтного контекста один — Microsoft.ML.OnnxRuntime.DirectML:
///     официальной комбинированной сборки onnxruntime.dll (CUDA+DirectML) нет,
///     а CUDA-сборка без DML-экспортов ломала бы существующий DirectML STT.
///     CUDA поэтому живёт в ИЗОЛИРОВАННОМ AssemblyLoadContext (QwenCudaHost +
///     QwenIsolatedBridge на второй копии Core.dll) с CUDA-сборкой
///     ort-cuda\onnxruntime.dll — честная CUDA и нетронутый DML STT в одном
///     процессе; без ort-cuda\ или CUDA Runtime/cuDNN проба падает → DML → CPU;
///
/// Ограничения пакета (явно документируются):
///   - истинного аудио-стриминга нет: сегмент синтеза возвращается целиком
///     (float[] 24 кГц из vocoder — WAV-файл и обратный парсинг не нужны);
///     стриминг эмулируется чанками по подфразам (см. SplitPhrase);
///   - AR-декод жёстко ограничен: maxNewTokens = min(512, max(128, 2.2·chars+64))
///     кодек-кадров (tolmach; ≈43 с речи потолок), cancellationToken проверяется
///     пакетом внутри AR-цикла и vocoder — не только при входе в Task.Run;
///   - веса: только локальный каталог модели (HF-загрузка не вызывается).
/// </summary>
public sealed class OnnxLocalTtsEngine : ILocalTtsEngine
{
    /// <summary>Макс. длина одного синтезируемого сегмента (связь с AR-cap 512 кадров).</summary>
    private const int MaxSegmentChars = 220;

    /// <summary>Минимум свободной VRAM (МБ) для GPU-сплита decode+CP+vocoder (~2.3 ГБ + запас).</summary>
    private const long MinGpuFreeMbForSplit = 3200;

    /// <summary>
    /// Порог свободной VRAM (МБ) для full-GPU CUDA (prefill+decode+CP+vocoder ≈ 4.24 ГБ
    /// весов + запас под арену/активации; на 6-ГБ RTX 4050 с ~5 ГБ свободно помещается,
    /// ниже — безопасный сплит с prefill на CPU, чтобы не ловить CUDA OOM).
    /// </summary>
    private const long MinGpuFreeMbForCudaFull = 5000;

    /// <summary>Пауза-разделитель между сегментами (мс) в одной фразе.</summary>
    private const int InterSegmentSilenceMs = 60;

    private readonly VoiceLocalConfig _config;
    private readonly LoggingService? _log;
    private readonly SemaphoreSlim _op = new(1, 1);
    private readonly object _stateLock = new();

    private QwenBoundedPipeline? _pipeline;
    private QwenSpeechTokenizerEncoder? _speechEncoder;
    private QwenSessionPlan? _sessionPlan;
    private QwenSessionPlan.Backend _backend = QwenSessionPlan.Backend.Cpu;
    private string _modelDir = "";
    private bool _iclAvailable;
    private QwenCudaHost? _cudaHost;
    private string? _cudaBackendName;
    private long _cudaVramMb;
    private string? _loadError;

    // Разрешённый выбор адаптера (DXGI/DirectML-индекс и CUDA-ordinal могут
    // различаться на системах iGPU+dGPU — считается один раз в ChooseBackend).
    private TtsGpuDeviceResolver.Selection? _gpuChoice;
    private bool _cudaPrefillOnGpu;

    // Кеш референса голоса: ключ — источник (preset имя или путь к wav).
    private string _voiceKey = "";
    private float[]? _speakerEmbedding;
    private int[]? _refTokenIds;
    private long[,,]? _refAudioCodes;

    public OnnxLocalTtsEngine(VoiceLocalConfig config, LoggingService? logger = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _log = logger;
    }

    public string EngineId => "qwen3-tts";
    public string DisplayName => "Qwen3-TTS 0.6B (ONNX voice cloning)";
    public string ActiveBackend => _cudaBackendName ?? _sessionPlan?.ActiveBackendName ?? "не загружен";
    public bool IsLoaded => _pipeline is not null || _cudaHost is not null;
    public long EstimatedVramMb => _cudaHost is not null ? _cudaVramMb : _sessionPlan?.EstimatedVramMb ?? 0;

    public LocalTtsEngineStatus InspectStatus(VoiceLocalConfig config)
    {
        var roots = LocalTtsModelResolver.EnumerateSearchRoots(config);
        var dir = LocalTtsModelResolver.Resolve(roots).QwenModelDir;
        return new LocalTtsEngineStatus(
            Available: dir is not null,
            EngineId: EngineId,
            DisplayName: DisplayName,
            ActiveBackend: IsLoaded ? ActiveBackend : BackendPreferenceName(config),
            IsLoaded: IsLoaded,
            ModelPath: dir ?? "",
            EstimatedVramMb: EstimatedVramMb,
            ErrorMessage: dir is not null ? _loadError : $"ONNX-кит Qwen3-TTS не найден (искали: {string.Join("; ", roots)})");
    }

    public async Task WarmupAsync(LocalTtsSynthesisRequest? defaults = null, CancellationToken ct = default)
    {
        await _op.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLocked(ct).ConfigureAwait(false);

            // Прогрев: короткий синтез создаёт оставшиеся ленивые сессии
            // (prefill/decode/code_predictor) в плановом порядке — vocoder
            // уже материализован eager-конструктором пайплайна.
            var sw = Stopwatch.StartNew();
            await SynthesizeSegmentLocked(defaults is not null
                    ? defaults with { Text = "Тестовая фраза." }
                    : new LocalTtsSynthesisRequest("Тестовая фраза."),
                ct).ConfigureAwait(false);
            _log?.Info($"QwenTTS warmup: pipeline готов за {sw.ElapsedMilliseconds} мс, backend={ActiveBackend}", "VoiceTts");
        }
        finally
        {
            _op.Release();
        }
    }

    public async IAsyncEnumerable<LocalTtsAudioChunk> SynthesizeStreamingAsync(
        LocalTtsSynthesisRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await _op.WaitAsync(ct).ConfigureAwait(false);
        IAsyncEnumerable<LocalTtsAudioChunk> stream;
        try
        {
            stream = SynthesizeStreamingLocked(request, ct);
        }
        finally
        {
            // семафор освобождается в finally итератора
        }

        try
        {
            await foreach (var chunk in stream.WithCancellation(ct).ConfigureAwait(false))
                yield return chunk;
        }
        finally
        {
            _op.Release();
        }
    }

    private async IAsyncEnumerable<LocalTtsAudioChunk> SynthesizeStreamingLocked(
        LocalTtsSynthesisRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await EnsureLoadedLocked(ct).ConfigureAwait(false);

        var text = (request.Text ?? string.Empty).Trim();
        var segments = LocalTtsAudioUtils.SplitPhrase(text, MaxSegmentChars);
        if (segments.Count == 0)
        {
            // Пустой/непроизносимый ввод — тишина-заглушка как у silero_runner.
            var silence = LocalTtsAudioUtils.SilencePcm16(OutputRate, 0.5);
            yield return new LocalTtsAudioChunk(silence, OutputRate, IsFinalChunk: true);
            yield break;
        }

        var speed = Math.Clamp(request.SpeechSpeed, 0.5, 2.0);
        var gap = LocalTtsAudioUtils.SilencePcm16(OutputRate, InterSegmentSilenceMs / 1000.0);

        for (var i = 0; i < segments.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var isLast = i == segments.Count - 1;
            var samples = await SynthesizeSegmentLocked(request with { Text = segments[i] }, ct).ConfigureAwait(false);

            if (Math.Abs(speed - 1.0) >= 0.02)
            {
                try
                {
                    samples = LocalTtsAudioUtils.ApplySpeechSpeed(samples, OutputRate, speed,
                        m => _log?.Debug(m, "VoiceTts"));
                }
                catch (Exception ex)
                {
                    _log?.Warn($"QwenTTS: WSOLA не сработал ({ex.Message}) — темп оставлен 1.0", "VoiceTts");
                }
            }

            var pcm = LocalTtsAudioUtils.FloatToPcm16(samples);
            if (!isLast)
                pcm = [.. pcm, .. gap];

            yield return new LocalTtsAudioChunk(pcm, OutputRate, IsFinalChunk: isLast)
            {
                SpokenText = samples.Length > 0 ? segments[i] : null,
                TrailingSilenceMs = isLast ? 0 : InterSegmentSilenceMs,
            };
        }
    }

    /// <summary>Частота выхода локальных движков (контракт чанков).</summary>
    private const int OutputRate = LocalTtsAudioUtils.OutputSampleRateHz;

    public async Task UnloadAsync(CancellationToken ct = default)
    {
        await _op.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_stateLock)
            {
                _pipeline?.Dispose();
                _pipeline = null;
                _speechEncoder?.Dispose();
                _speechEncoder = null;
                _sessionPlan = null;
                _cudaHost?.Dispose();
                _cudaHost = null;
                _cudaBackendName = null;
                _cudaVramMb = 0;
                _speakerEmbedding = null;
                _voiceKey = "";
                _gpuChoice = null;
                _cudaPrefillOnGpu = false;
            }
            _log?.Info("QwenTTS: сессии выгружены (Unload)", "VoiceTts");
            // Рабочий набор освобождаем честно: сессии держали гигабайты —
            // LOH-компакция + EmptyWorkingSet возвращают их ОС, а не «висят»
            // в счётчике процесса до следующей загрузки.
            try
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                if (OperatingSystem.IsWindows())
                    NativeMemoryTrim.TryTrimWorkingSet();
            }
            catch { /* подрезка памяти — best effort, загрузке не мешает */ }
        }
        finally
        {
            _op.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await UnloadAsync().ConfigureAwait(false);
        _op.Dispose();
    }

    // ------------------------------------------------------------------
    // Загрузка: разрешение путей → выбор backend'а → pipeline → референс.
    // ------------------------------------------------------------------


    private async Task EnsureLoadedLocked(CancellationToken ct)
    {
        if (_pipeline is not null || _cudaHost is not null) return;

        try
        {
            var roots = LocalTtsModelResolver.EnumerateSearchRoots(_config);
            var dir = LocalTtsModelResolver.Resolve(roots).QwenModelDir
                ?? throw new DirectoryNotFoundException(
                    $"Каталог весов Qwen3-TTS не найден. Ожидаемый layout: <root>/qwen3-tts-0.6b-onnx/*.onnx+.data. Искали: {string.Join("; ", roots)}");

            _modelDir = dir;
            _iclAvailable = File.Exists(Path.Combine(dir, "tokenizer12hz_encode.onnx"));

            _backend = await Task.Run(() => ChooseBackend(dir), ct).ConfigureAwait(false);

            if (_backend == QwenSessionPlan.Backend.Cuda && _cudaHost is not null)
            {
                // CUDA: пайплайн живёт в изолированном ALC с собственной CUDA-сборкой
                // onnxruntime.dll (орт-каталог ort-cuda\) — дефолтный DirectML-рантайм
                // (STT) не затрагивается.
                var (name, vram, loadErr) = await Task.Run(() => _cudaHost.LoadPipeline(dir), ct).ConfigureAwait(false);
                if (loadErr is not null)
                {
                    _log?.Warn($"QwenTTS: изолированный CUDA-пайплайн не поднялся — {loadErr}; fallback на CPU", "VoiceTts");
                    _cudaHost.Dispose();
                    _cudaHost = null;
                    _backend = QwenSessionPlan.Backend.Cpu;
                }
                else
                {
                    _cudaBackendName = name;
                    _cudaVramMb = vram;
                }
            }

            if (_cudaHost is null)
            {
                // Device/потоки/RAM-режим из VoiceLocalConfig: -1 → авто (GPU 0),
                // memorySaving при лимите RAM и на чистом CPU-фолбэке (12 ГБ → контроль).
                var memSaving = _config.MaxRamMb > 0 || _backend == QwenSessionPlan.Backend.Cpu;
                _sessionPlan = new QwenSessionPlan(_backend, PlanLog,
                    deviceId: DeviceId(),
                    effectiveThreads: OrtSessionHelper.EffectiveThreads(_config.CpuMaxThreads, _config.CpuMaxPercent),
                    memorySaving: memSaving,
                    maxRamMb: _config.MaxRamMb,
                    cudaPrefillOnGpu: _cudaPrefillOnGpu);
                _log?.Info($"QwenTTS: backend = {_sessionPlan.ActiveBackendName}, modelDir={dir}", "VoiceTts");
                var plan = _sessionPlan;
                _pipeline = new QwenBoundedPipeline(dir, plan.CreateOptions);
            }

            // Референс голоса (embedding + опционально ICL-коды).
            await LoadVoiceReferenceLocked(null, ct).ConfigureAwait(false);
            _loadError = null;
        }
        catch (Exception ex)
        {
            _loadError = $"Загрузка Qwen3-TTS не удалась: {ex.Message}";
            throw;
        }
    }

    /// <summary>Адаптер лога для QwenSessionPlan (BCL-делегат уровень+текст → LoggingService).</summary>
    private void PlanLog(string level, string msg)
    {
        switch (level)
        {
            case "Info": _log?.Info(msg, "VoiceTts"); break;
            case "Warn": _log?.Warn(msg, "VoiceTts"); break;
            case "Error": _log?.Error(msg, null, "VoiceTts"); break;
            default: _log?.Debug(msg, "VoiceTts"); break;
        }
    }

    private QwenSessionPlan.Backend ChooseBackend(string modelDir)
    {
        var pref = ParseAcceleration(_config, null);

        // Разрешаем пользовательский индекс GPU в честные device-id провайдеров:
        // DirectML ждёт DXGI-индекс, CUDA — ordinal среди NVIDIA-адаптеров
        // (RTX 4050 на системе iGPU+dGPU — DXGI #1, но CUDA #0; голый индекс
        // ставил CUDA на Intel UHD). Считается один раз на загрузку.
        var gpuChoice = TtsGpuDeviceResolver.Resolve(
            TtsGpuDeviceResolver.EnumerateAdapters(), _config.TtsGpuDeviceIndex);
        _gpuChoice = gpuChoice;
        _log?.Info($"QwenTTS: {gpuChoice.Describe}", "VoiceTts");
        var cudaOrdinal = gpuChoice.CudaOrdinal;

        // CUDA пробуем на talker_decode (самая тяжёлая GPU-сессия плана).
        // DirectML 1.15 не поддерживает операторы talker_decode (0x80070057),
        // но ускоряет code_predictor (15× на кадр) и vocoder на выбранном GPU —
        // для DirectML пробуем code_predictor (фолбэк vocoder / speaker_encoder).
        var cudaProbe = File.Exists(Path.Combine(modelDir, "talker_decode.onnx"))
            ? Path.Combine(modelDir, "talker_decode.onnx")
            : Path.Combine(modelDir, "speaker_encoder.onnx");
        var dmlProbe = File.Exists(Path.Combine(modelDir, "code_predictor.onnx"))
            ? Path.Combine(modelDir, "code_predictor.onnx")
            : File.Exists(Path.Combine(modelDir, "vocoder.onnx"))
                ? Path.Combine(modelDir, "vocoder.onnx")
                : Path.Combine(modelDir, "speaker_encoder.onnx");
        foreach (var cand in CandidatesFor(pref, cudaOrdinal))
        {
            if (cand == QwenSessionPlan.Backend.Cpu)
            {
                _log?.Info("QwenTTS: backend CPU (по конфигурации или исчерпаны GPU-варианты)", "VoiceTts");
                return QwenSessionPlan.Backend.Cpu;
            }
            string? err;
            // CUDA-кандидат только на реальном NVIDIA-адаптере (CudaOrdinal ≥ 0):
            // на выбранном Intel UHD пробовать CUDA бессмысленно.
            if (cand == QwenSessionPlan.Backend.Cuda && cudaOrdinal < 0)
            {
                _log?.Info("QwenTTS: CUDA пропущена — выбранный адаптер не NVIDIA", "VoiceTts");
                continue;
            }
            // VRAM-гейт считаем ДО пробы для CUDA: prefillOnGpu передаётся в
            // ConfigureResources до Probe/LoadPipeline — решение нужно заранее.
            // -i <cudaOrdinal>: nvidia-smi индексирует в том же порядке, что и
            // CUDA, — для Intel-адаптера (cudaOrdinal −1) отдельный замер
            // бессмысленен, VRAM-гейт там не применяем (она системная).
            (bool ok, long freeMb, string src) vram = (false, 0, "");
            if (cand == QwenSessionPlan.Backend.Cuda ||
                (cand == QwenSessionPlan.Backend.DirectMl && cudaOrdinal >= 0))
            {
                vram = QueryFreeVramMb(cudaOrdinal);
            }
            if (cand == QwenSessionPlan.Backend.Cuda)
            {
                // CUDA живёт в изолированном ALC (QwenCudaHost) с собственной
                // CUDA-сборкой ort-cuda\onnxruntime.dll: в дефолтном контексте
                // с DirectML-сборкой честная CUDA-проба невозможна. Только
                // реальный InferenceSession внутри ALC доказывает, что провайдер
                // загружен (ни символы, ни опции этого не гарантируют).
                string? createErr = null;
                _cudaHost ??= QwenCudaHost.TryCreate(_log, out createErr);
                // Лимиты движка в изолированном ALC: CUDA ordinal (НЕ DXGI-индекс),
                // потоки, RAM-режим и prefill-на-GPU передаются ДО пробы.
                _cudaPrefillOnGpu = vram.ok && vram.freeMb >= MinGpuFreeMbForCudaFull;
                _cudaHost?.ConfigureResources(cudaOrdinal,
                    OrtSessionHelper.EffectiveThreads(_config.CpuMaxThreads, _config.CpuMaxPercent),
                    _config.MaxRamMb > 0,
                    maxRamMb: _config.MaxRamMb,
                    prefillOnGpu: _cudaPrefillOnGpu);
                err = _cudaHost?.ProbeCuda(cudaProbe) ?? createErr;
            }
            else if (!QwenSessionPlan.TryProbe(cand, dmlProbe, out err,
                       deviceId: cand == QwenSessionPlan.Backend.DirectMl ? _gpuChoice!.DmlDeviceId : 0,
                       effectiveThreads: OrtSessionHelper.EffectiveThreads(_config.CpuMaxThreads, _config.CpuMaxPercent),
                       memorySaving: _config.MaxRamMb > 0,
                       maxRamMb: _config.MaxRamMb))
            {
                // заполнено TryProbe
            }
            if (err is not null)
            {
                _log?.Warn($"QwenTTS: проба {cand} неуспешна — {err}", "VoiceTts");
                if (cand == QwenSessionPlan.Backend.Cuda && _cudaHost is not null)
                {
                    _cudaHost.Dispose();
                    _cudaHost = null;
                }
                _cudaPrefillOnGpu = false;
                continue;
            }
            // VRAM-гейт: GPU-сплит требует ~3.2 ГБ свободной памяти.
            if (vram.ok && vram.freeMb < MinGpuFreeMbForSplit)
            {
                _log?.Warn($"QwenTTS: {cand} пропущен — свободно {vram.freeMb} МБ VRAM < {MinGpuFreeMbForSplit} МБ ({vram.src})", "VoiceTts");
                if (cand == QwenSessionPlan.Backend.Cuda && _cudaHost is not null)
                {
                    _cudaHost.Dispose();
                    _cudaHost = null;
                }
                _cudaPrefillOnGpu = false;
                continue;
            }
            _log?.Info($"QwenTTS: проба {cand} успешна{(vram.ok ? $", VRAM free≈{vram.freeMb} МБ" : ", VRAM не определена")}{(cand == QwenSessionPlan.Backend.Cuda ? $", prefill на GPU: {_cudaPrefillOnGpu}" : "")}", "VoiceTts");
            return cand;
        }
        return QwenSessionPlan.Backend.Cpu;
    }

    /// <summary>
    /// Порядок кандидатов по предпочтению. "auto" делегирует плану:
    /// Cuda (только при NVIDIA-адаптере, cudaOrdinal ≥ 0) → DirectMl → Cpu.
    /// Явная "cuda" без NVIDIA-адаптера честно падает на CPU — пробовать CUDA
    /// на Intel UHD бессмысленно.
    /// </summary>
    private static IEnumerable<QwenSessionPlan.Backend> CandidatesFor(
        LocalTtsAcceleration pref, int cudaOrdinal) => pref switch
    {
        LocalTtsAcceleration.Cuda => cudaOrdinal >= 0
            ? [QwenSessionPlan.Backend.Cuda, QwenSessionPlan.Backend.Cpu]
            : [QwenSessionPlan.Backend.Cpu],
        LocalTtsAcceleration.DirectMl => [QwenSessionPlan.Backend.DirectMl, QwenSessionPlan.Backend.Cpu],
        LocalTtsAcceleration.Cpu => [QwenSessionPlan.Backend.Cpu],
        _ => QwenSessionPlan.CandidatesFor(cudaAvailable: cudaOrdinal >= 0, cudaOrdinal: cudaOrdinal),
    };

    /// <summary>
    /// Device-id выбранного бэкенда: CUDA — ordinal среди NVIDIA-адаптеров,
    /// DirectML/CPU — DXGI-индекс выбранного адаптера (оба из TtsGpuDeviceResolver).
    /// </summary>
    private int DeviceId() => _backend switch
    {
        QwenSessionPlan.Backend.Cuda => Math.Max(0, _gpuChoice?.CudaOrdinal ?? 0),
        _ => _gpuChoice?.DmlDeviceId ?? 0,
    };
    internal static LocalTtsAcceleration ParseAcceleration(VoiceLocalConfig cfg, LocalTtsSynthesisRequest? req)
    {
        if (req?.Acceleration is { } a && a != LocalTtsAcceleration.Auto) return a;
        return (cfg.TtsAcceleration ?? "auto").Trim().ToLowerInvariant() switch
        {
            "cuda" => LocalTtsAcceleration.Cuda,
            "dml" or "directml" => LocalTtsAcceleration.DirectMl,
            "cpu" => LocalTtsAcceleration.Cpu,
            _ => LocalTtsAcceleration.Auto,
        };
    }

    /// <summary>
    /// Язык для Qwen-пайплайна: req.Language (контракт, дефолт "russian"),
    /// нормализуем к lowercase-коду модели ("russian"/"english"/…);
    /// пусто/пробелы → "auto" (автодетект в BuildPrefillEmbedding пакета).
    /// </summary>
    internal static string ResolveLanguage(LocalTtsSynthesisRequest? req) =>
        string.IsNullOrWhiteSpace(req?.Language) ? "auto" : req!.Language.Trim().ToLowerInvariant();

    private string BackendPreferenceName(VoiceLocalConfig config) =>
        ParseAcceleration(config, null) switch
        {
            LocalTtsAcceleration.Cuda => "CUDA (ожидает загрузки)",
            LocalTtsAcceleration.DirectMl => "DirectML (ожидает загрузки)",
            LocalTtsAcceleration.Cpu => "CPU",
            _ => "auto (CUDA → DirectML → CPU)",
        };

    /// <summary>nvidia-smi (если есть в PATH) → free VRAM выбранного GPU; без WMI/CIM.
    /// gpuIndex — CUDA-ordinal (порядок nvidia-smi тот же); &lt;0 → без фильтра -i.</summary>
    private (bool ok, long freeMb, string source) QueryFreeVramMb(int gpuIndex)
    {
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi",
                $"{(gpuIndex >= 0 ? $"-i {gpuIndex} " : "")}--query-gpu=memory.free,memory.total --format=csv,noheader,nounits")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return (false, 0, "nvidia-smi недоступен");
            if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } return (false, 0, "nvidia-smi таймаут"); }
            var line = p.StandardOutput.ReadLine();
            if (line is null) return (false, 0, "nvidia-smi пустой вывод");
            var parts = line.Split(',');
            if (parts.Length >= 1 && long.TryParse(parts[0].Trim(), out var free))
                return (true, free, "nvidia-smi");
            return (false, 0, "nvidia-smi не распарсен");
        }
        catch (Exception ex)
        {
            return (false, 0, $"nvidia-smi: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Референс голоса: preset-каталог voices/&lt;name&gt;/ или произвольный wav
    /// (пресет "custom"). Разрешение путей — через LocalTtsModelResolver
    /// (общий с LocalTtsManager). Кешируется embedding (и ICL-коды при наличии
    /// tokenizer12hz_encode.onnx и транскрипта). req=null → поля из _config.
    /// </summary>
    private async Task LoadVoiceReferenceLocked(LocalTtsSynthesisRequest? req, CancellationToken ct)
    {
        var eff = EffectiveConfig(req);
        // Каноничный ключ источника голоса: для пресетов — ИМЯ ПРЕСЕТА, а не
        // resolved-пути. LocalTtsManager.BuildRequest передаёт в запросе уже
        // разрешённые reference.wav/transcript пресета, а Load-путь (req=null)
        // держит только имя пресета — ключ по сырым полям разъезжался
        // ("denis||" против "denis|<wav>|<text>"), и EnsureVoiceReferenceLocked
        // запускал ПОВТОРНУЮ экстракцию embedding на уже освобождённом
        // speaker_encoder → NRE на warmup и каждой первой фразе.
        var inputsKey = VoiceSourceKey(eff);
        if (inputsKey == _voiceKey && (_speakerEmbedding is not null || _cudaHost is not null)) return;
        // Резолвер читает reference.txt/source.json синхронно — файлы маленькие,
        // но вызов идёт на сериализованном потоке движка: выносим в пул.
        string? vrefError = null;
        var vref = await Task.Run(
            () => LocalTtsModelResolver.ResolveVoiceReference(
                eff, LocalTtsModelResolver.EnumerateSearchRoots(eff), out vrefError),
            ct).ConfigureAwait(false)
            ?? throw new FileNotFoundException($"Не найден референс голоса Qwen3-TTS: {vrefError}");

        _log?.Info($"QwenTTS: референс '{vref.PresetName}' ({vref.WavPath})", "VoiceTts");

        if (_cudaHost is not null)
        {
            // Изолированный CUDA-контекст кеширует референс по voiceKey сам —
            // повторный вызов при неизменном ключе дёшево возвращает null.
            var refErr = await Task.Run(() => _cudaHost.LoadReference(inputsKey, vref.WavPath, vref.Transcript), ct).ConfigureAwait(false);
            if (refErr is not null)
                throw new InvalidOperationException($"QwenTTS: референс не загружен в изолированный CUDA-контекст: {refErr}");
            _voiceKey = inputsKey;
            return;
        }

        _sessionPlan!.EnqueueExpected(QwenSessionPlan.SessionKind.SpeakerEncoder);
        var emb = await Task.Run(() => _pipeline!.ExtractSpeakerEmbedding(vref.WavPath), ct).ConfigureAwait(false);

        int[]? tokenIds = null;
        long[,,]? codes = null;
        if (!string.IsNullOrWhiteSpace(vref.Transcript))
        {
            if (!_iclAvailable)
            {
                // Транскрипт дан пользователем/пресетом, но ICL-актив модели отсутствует —
                // не "тихий игнор": предупреждаем и честно синтезируем в x_vector_only.
                _log?.Warn("QwenTTS: передан транскрипт референса, но tokenizer12hz_encode.onnx отсутствует — ICL невозможен, синтез в режиме x_vector_only", "VoiceTts");
            }
            else
            {
                try
                {
                    tokenIds = await Task.Run(() => _pipeline!.EncodeRefText(vref.Transcript), ct).ConfigureAwait(false);
                    _speechEncoder ??= new QwenSpeechTokenizerEncoder(
                        Path.Combine(_modelDir, "tokenizer12hz_encode.onnx"),
                        () => OrtSessionHelper.CreateCpuOptions(
                            OrtSessionHelper.EffectiveThreads(_config.CpuMaxThreads, _config.CpuMaxPercent),
                            _config.MaxRamMb > 0));
                    var samples = await Task.Run(
                        () => LocalTtsAudioUtils.ReadWavToMonoFloat(vref.WavPath, out _, QwenSpeechTokenizerEncoder.SampleRate),
                        ct).ConfigureAwait(false);
                    // SpeechTokenizer создаёт свою сессию сам (CPU) — в план не входит.
                    codes = await Task.Run(() => _speechEncoder.Encode(samples), ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log?.Warn($"QwenTTS: ICL-коды не получены ({ex.Message}) — fallback на x_vector_only", "VoiceTts");
                    tokenIds = null;
                    codes = null;
                }
            }
        }

        _speakerEmbedding = emb;
        _refTokenIds = tokenIds;
        _refAudioCodes = codes;
        // SpeakerEncoder у QwenBoundedPipeline ТРАНЗИЕНТНЫЙ (using на время
        // ExtractSpeakerEmbedding) — отдельного Release уже нет и не нужно:
        // сотни МБ encoder-сессии умерли вместе с using до этого места.
        _voiceKey = inputsKey;
        _log?.Info($"QwenTTS: референс готов — embedding {emb.Length}, режим {(codes is not null ? "ICL (transcript+audio)" : "x_vector_only")}", "VoiceTts");
    }

    /// <summary>Конфиг с полями референса из запроса (request overrides config).</summary>
    private VoiceLocalConfig EffectiveConfig(LocalTtsSynthesisRequest? req)
    {
        if (req is null) return _config;
        return new VoiceLocalConfig
        {
            VoicePreset = !string.IsNullOrWhiteSpace(req.VoicePreset) ? req.VoicePreset : _config.VoicePreset,
            ReferenceWavPath = !string.IsNullOrWhiteSpace(req.ReferenceWavPath) ? req.ReferenceWavPath : _config.ReferenceWavPath,
            ReferenceTranscript = !string.IsNullOrWhiteSpace(req.ReferenceTranscript) ? req.ReferenceTranscript : _config.ReferenceTranscript,
            ModelsDirectory = _config.ModelsDirectory,
        };
    }

    /// <summary>
    /// Каноничный ключ источника голоса: "preset:denis" / "custom:|wav|transcript".
    /// Пресет кешируется по имени — resolved wav/txt детерминированно следуют из
    /// пресета и каталогов моделей, а сравнение по сырым путям ломалось между
    /// Load-путём (config, только имя) и synth-путём (BuildRequest с resolved
    /// путями): ключи "denis||" vs "denis|<wav>|<text>" не совпадали → повторная
    /// экстракция на освобождённом speaker_encoder → NRE.
    /// </summary>
    internal static string VoiceSourceKey(VoiceLocalConfig eff)
    {
        var preset = string.IsNullOrWhiteSpace(eff.VoicePreset) ? "denis" : eff.VoicePreset.Trim();
        return string.Equals(preset, "custom", StringComparison.OrdinalIgnoreCase)
            ? $"custom|{eff.ReferenceWavPath}|{eff.ReferenceTranscript}"
            : $"preset:{preset.ToLowerInvariant()}";
    }

    /// <summary>Смена референса при изменении preset/пути между репликами.</summary>
    private Task EnsureVoiceReferenceLocked(LocalTtsSynthesisRequest req, CancellationToken ct)
    {
        return VoiceSourceKey(EffectiveConfig(req)) == _voiceKey
               && (_speakerEmbedding is not null || _cudaHost is not null)
            ? Task.CompletedTask
            : LoadVoiceReferenceLocked(req, ct);
    }

    /// <summary>
    /// Жёсткая граница длины AR-декода (tolmach): min(512, max(128, 2.2·chars + 64))
    /// кодек-кадров — вместо безграничных 2048 шагов по умолчанию пакета.
    /// </summary>
    private static int ComputeMaxNewTokens(int chars) => Math.Min(512, Math.Max(128, (int)(2.2 * chars) + 64));

    /// <summary>
    /// Один сегмент синтеза: bounded/cancellable AR-декод → vocoder → float mono 24 кГц
    /// (= OutputRate, без ресемплинга и temp-WAV). Вызывается под _op.
    /// </summary>
    private async Task<float[]> SynthesizeSegmentLocked(LocalTtsSynthesisRequest req, CancellationToken ct)
    {
        await EnsureVoiceReferenceLocked(req, ct).ConfigureAwait(false);

        var text = req.Text;
        var maxNewTokens = ComputeMaxNewTokens(text.Length);

        // Язык — из запроса (контракт LocalTtsSynthesisRequest.Language,
        // дефолт "russian"; VoiceLocalConfig поля языка не имеет).
        var language = ResolveLanguage(req);
        var sw = Stopwatch.StartNew();

        if (_cudaHost is not null)
        {
            // CUDA: весь вызов в изолированном ALC; ct доезжает до AR-цикла.
            var isolated = await Task.Run(
                () => _cudaHost.Synthesize(text, language, maxNewTokens, ct), ct).ConfigureAwait(false);
            _log?.Debug($"QwenTTS synth (CUDA): \"{Truncate(text)}\" за {sw.ElapsedMilliseconds} мс", "VoiceTts");
            return isolated;
        }

        // Реальный порядок ленивых сессий в пакете 1.11.0:
        // prefill -> code_predictor (кадр 0) -> decode (кадр 1+) -> vocoder.
        _sessionPlan!.EnqueueExpected(
            QwenSessionPlan.SessionKind.Prefill,
            QwenSessionPlan.SessionKind.CodePredictor,
            QwenSessionPlan.SessionKind.Decode,
            QwenSessionPlan.SessionKind.Vocoder);
        try
        {
            var samples = await Task.Run(
                () => _pipeline!.Synthesize(text, _speakerEmbedding!, language,
                    _refTokenIds, _refAudioCodes, maxNewTokens, ct), ct).ConfigureAwait(false);
            _log?.Debug($"QwenTTS synth: \"{Truncate(text)}\" за {sw.ElapsedMilliseconds} мс", "VoiceTts");
            return samples;
        }
        finally
        {
            if (_sessionPlan.PendingCount != 0)
                _log?.Warn($"QwenTTS: дрейф плана сессий — осталось {_sessionPlan.PendingCount} ожидаемых (пакет изменил порядок?)", "VoiceTts");
        }
    }


    private static string Truncate(string s) => s.Length <= 60 ? s : s[..57] + "…";
}

/// <summary>
/// psapi.EmptyWorkingSet: подрезка рабочего набора процесса после Unload —
/// освобождённые ONNX-сессиями гигабайты возвращаются Windows немедленно,
/// а не «висят» в счётчике рабочего набора до следующей загрузки.
/// Весь вызов best-effort: любая ошибка глотается (psapi может отсутствовать
/// или отказать) — она не должна ломать выгрузку модели.
/// </summary>
internal static class NativeMemoryTrim
{
    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    /// <summary>Безопасная подрезка рабочего набора текущего процесса (Windows).</summary>
    internal static void TryTrimWorkingSet()
    {
        try
        {
            EmptyWorkingSet(Process.GetCurrentProcess().Handle);
        }
        catch { /* best effort */ }
    }
}
