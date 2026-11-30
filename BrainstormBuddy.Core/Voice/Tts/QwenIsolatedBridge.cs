using Microsoft.ML.OnnxRuntime;

namespace BrainstormBuddy.Voice.Tts;

/// <summary>
/// Экземпляр этого класса живёт ТОЛЬКО внутри изолированного AssemblyLoadContext
/// (QwenCudaHost.QwenAlc), куда загружена ВТОРАЯ копия Core.dll. Вся работа
/// ONNX/ElBruno здесь выполняется на изолированной CUDA-сборке onnxruntime.dll
/// (ort-cuda\*.dll): managed Microsoft.ML.OnnxRuntime внутри ALC разрешает
/// нативные P/Invoke через AssemblyLoadContext.LoadUnmanagedDll → ort-cuda.
/// Дефолтный контекст с DirectML-сборкой (STT GigaamOnnxSession) не затрагивается.
///
/// Граница — только BCL-типы: логирование Action&lt;string,string&gt; (уровень,
/// текст), значения кортежей и массивы float/int/long. Типы Core (LoggingService,
/// VoiceLocalConfig и т.п.) сюда не передаются — вторая копия сборки несовместима
/// по identity с первой. Вызывается только через reflection из QwenCudaHost;
/// в дефолтном контексте экземпляр не создаётся.
/// </summary>
internal sealed class QwenIsolatedBridge
{
    private Action<string, string>? _log;
    private QwenSessionPlan? _plan;
    private QwenBoundedPipeline? _pipeline;
    private QwenSpeechTokenizerEncoder? _speechEncoder;
    private string _modelDir = "";
    private bool _iclAvailable;
    private string _voiceKey = "";
    private float[]? _embedding;
    private int[]? _refTokenIds;
    private long[,,]? _refAudioCodes;
    private int _deviceId;
    private int _effectiveThreads;
    private bool _memorySaving;
    private long _maxRamMb;
    private bool _prefillOnGpu;

    /// <summary>Установить мост логирования (уровень, текст) → хост-LoggingService.</summary>
    public void Configure(Action<string, string>? log) => _log = log;

    /// <summary>
    /// Лимиты ресурсов из VoiceLocalConfig ДО пробы/загрузки: CUDA ordinal
    /// (уже разрешённый TtsGpuDeviceResolver — это ordinal СРЕДИ NVIDIA-адаптеров,
    /// НЕ DXGI-индекс), потолок потоков ONNX, RAM-экономный режим и жёсткий
    /// RAM-бюджет. prefillOnGpu=true переносит talker_prefill на GPU
    /// (full-GPU режим при свободной VRAM ≥ ~5 ГБ — CPU-RAM ниже на ~1,7 ГБ).
    /// </summary>
    public void ConfigureResources(int deviceId, int effectiveThreads, bool memorySaving,
        long maxRamMb = 0, bool prefillOnGpu = false)
    {
        _deviceId = Math.Max(0, deviceId);
        _effectiveThreads = Math.Max(0, effectiveThreads);
        _memorySaving = memorySaving;
        _maxRamMb = Math.Max(0, maxRamMb);
        _prefillOnGpu = prefillOnGpu;
    }

    /// <summary>
    /// Проба CUDA EP внутри изолированного контекста: реальный InferenceSession
    /// на speaker_encoder.onnx с CUDA options. null = провайдер поднялся.
    /// Это единственная честная проверка (DllImportResolvers и символы лгут,
    /// загрузку провайдера подтверждает только создание сессии).
    /// </summary>
    public string? Probe(string probeModelPath)
    {
        try
        {
            using var session = new InferenceSession(probeModelPath,
                OrtSessionHelper.CreateCudaOptions(_deviceId, _effectiveThreads, _memorySaving, _maxRamMb));
            return null;
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>Загрузка pipeline на CUDA-бэкенде. (имя бэкенда, оценка VRAM, ошибка).</summary>
    public (string? BackendName, long VramMb, string? Error) LoadPipeline(string modelDir)
    {
        DisposeState();
        _modelDir = modelDir;
        _iclAvailable = File.Exists(Path.Combine(modelDir, "tokenizer12hz_encode.onnx"));
        _plan = new QwenSessionPlan(QwenSessionPlan.Backend.Cuda, _log,
            deviceId: _deviceId, effectiveThreads: _effectiveThreads, memorySaving: _memorySaving,
            maxRamMb: _maxRamMb, cudaPrefillOnGpu: _prefillOnGpu);
        try
        {
            _pipeline = new QwenBoundedPipeline(modelDir, _plan.CreateOptions);
        }
        catch (Exception ex)
        {
            _plan = null;
            return (null, 0, $"{ex.GetType().Name}: {ex.Message}");
        }
        Log("Info", $"QwenTTS: backend = {_plan.ActiveBackendName} (изолированный ORT), modelDir={modelDir}");
        if (!_iclAvailable)
            Log("Info", "QwenTTS: tokenizer12hz_encode.onnx отсутствует — ICL-режим недоступен");
        return (_plan.ActiveBackendName, _plan.EstimatedVramMb, null);
    }

    /// <summary>Референс голоса: embedding (+ICL при наличии транскрипта и tokenizer12hz).</summary>
    public string? LoadReference(string voiceKey, string wavPath, string? transcript)
    {
        if (_pipeline is null || _plan is null)
            return "pipeline не загружен";
        try
        {
            if (voiceKey == _voiceKey && _embedding is not null)
                return null;

            Log("Info", $"QwenTTS: референс ({wavPath})");
            // SpeakerEncoder транзиентный: новая сессия на каждый референс —
            // в очередь ставим всегда (plan не материализует его «навсегда»).
            _plan.EnqueueExpected(QwenSessionPlan.SessionKind.SpeakerEncoder);
            _embedding = _pipeline.ExtractSpeakerEmbedding(wavPath);

            int[]? tokenIds = null;
            long[,,]? codes = null;
            if (!string.IsNullOrWhiteSpace(transcript))
            {
                if (!_iclAvailable)
                {
                    // Не "тихий игнор": транскрипт дан, а ICL-актив модели нет.
                    Log("Warn",
                        "QwenTTS: передан транскрипт референса, но tokenizer12hz_encode.onnx отсутствует — " +
                        "ICL невозможен, синтез в режиме x_vector_only");
                }
                else
                {
                    try
                    {
                        tokenIds = _pipeline.EncodeRefText(transcript);
                        _speechEncoder ??= new QwenSpeechTokenizerEncoder(
                            Path.Combine(_modelDir, "tokenizer12hz_encode.onnx"),
                            () => OrtSessionHelper.CreateCpuOptions(_effectiveThreads, _memorySaving, _maxRamMb));
                        var samples = LocalTtsAudioUtils.ReadWavToMonoFloat(
                            wavPath, out _, QwenSpeechTokenizerEncoder.SampleRate);
                        // SpeechTokenizer создаёт свою сессию сам (CPU) — в план не входит.
                        codes = _speechEncoder.Encode(samples);
                    }
                    catch (Exception ex)
                    {
                        Log("Warn", $"QwenTTS: ICL-коды не получены ({ex.Message}) — x_vector_only");
                        tokenIds = null;
                        codes = null;
                    }
                }
            }

            _refTokenIds = tokenIds;
            _refAudioCodes = codes;
            _voiceKey = voiceKey;
            Log("Info", $"QwenTTS: референс готов — embedding {_embedding.Length}, режим {(codes is not null ? "ICL" : "x_vector_only")}");
            return null;
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>
    /// Сегмент синтеза: bounded AR-декод (maxNewTokens) с отменой внутри цикла,
    /// vocoder → float[] 24 кГц. План сессий: ленивые сессии материализуются один
    /// раз (EnqueueExpected фильтрует уже созданные виды); реальный порядок
    /// создания внутри GenerateInternal — Prefill → Decode → CodePredictor
    /// (CP-сессия поднимается внутри первой итерации AR-цикла).
    /// </summary>
    public float[] Synthesize(string text, string language, int maxNewTokens, CancellationToken ct)
    {
        if (_pipeline is null || _plan is null || _embedding is null)
            throw new InvalidOperationException("QwenTTS: pipeline/референс не загружен");

            _plan.EnqueueExpected(
                QwenSessionPlan.SessionKind.Prefill,
                QwenSessionPlan.SessionKind.CodePredictor,
                QwenSessionPlan.SessionKind.Decode,
                QwenSessionPlan.SessionKind.Vocoder);
        try
        {
            return _pipeline.Synthesize(text, _embedding, language,
                _refTokenIds, _refAudioCodes, maxNewTokens, ct);
        }
        finally
        {
            if (_plan.PendingCount != 0)
                Log("Warn", $"QwenTTS: дрейф плана сессий — осталось {_plan.PendingCount} ожидаемых");
        }
    }

    /// <summary>Снять владение ресурсами ALC (сессии CUDA-рантайма).</summary>
    public void Shutdown() => DisposeState();

    private void DisposeState()
    {
        _speechEncoder?.Dispose();
        _speechEncoder = null;
        _pipeline?.Dispose();
        _pipeline = null;
        _plan = null;
        _embedding = null;
        _refTokenIds = null;
        _refAudioCodes = null;
        _voiceKey = "";
    }

    private void Log(string level, string message) => _log?.Invoke(level, message);
}
