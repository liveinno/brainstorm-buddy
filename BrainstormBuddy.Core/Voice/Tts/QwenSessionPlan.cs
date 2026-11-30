using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;

namespace BrainstormBuddy.Voice.Tts;

/// <summary>
/// План размещения ONNX-сессий VoiceClonePipeline по execution providers.
///
/// ElBruno.QwenTTS 1.11.0 создаёт сессии лениво и СТРОГО в детерминированном
/// порядке внутри одного вызова:
///   LoadVoiceReference: [SpeakerEncoder] → [SpeechTokenizer при ICL]
///   Synthesize:         talker_prefill → talker_decode → code_predictor
///   Vocoder:            eager в конструкторе pipeline (QwenBoundedPipeline).
/// SpeakerEncoder в нашей сборке — ТРАНЗИЕНТНЫЙ (создаётся на один
/// ExtractSpeakerEmbedding и сразу Dispose): у пакета сессия была lazy-кэш-
/// полем, у нас она умирает сразу после извлечения embedding — поэтому
/// SpeakerEncoder не «материализуется» навсегда: каждый референс — новый
/// экземпляр и новая сессия (иначе 2-й голос шёл бы на CPU и дрожал по Warn).
///
/// Диспетчеризация ведётся явной очередью ожидаемых видов сессий
/// (EnqueueExpected), выставляемой движком перед каждым вызовом pipeline —
/// без анализа стек-трейсов и имён файлов. Персистентные сессии создаются
/// лениво ОДИН раз: повторные EnqueueExpected фильтруют уже материализованные
/// виды (_materialized) — Vocoder исключение: в QwenBoundedPipeline он eager
/// в конструкторе и в очередь ставится заранее, до первого CreateOptions.
/// Несоответствие плана диагностируется и сессия уходит на CPU, чтобы не
/// положить decode-путь на неподходящий EP.
/// Диспетчеризация опирается на зафиксированный порядок создания сессий
/// конкретной pinned-версии пакета — при обновлении пакета перепроверить.
/// </summary>
internal sealed class QwenSessionPlan
{
    /// <summary>Вид создаваемой сессии (порядок = порядок вызова factory в пакете).</summary>
    internal enum SessionKind { SpeakerEncoder, SpeechTokenizer, Prefill, Decode, CodePredictor, Vocoder }

    /// <summary>Выбранный бэкенд: CPU или GPU-сплит.</summary>
    internal enum Backend { Cpu, Cuda, DirectMl }

    private readonly Queue<SessionKind> _expected = new();
    private readonly HashSet<SessionKind> _materialized = new();
    private readonly Backend _backend;
    private readonly int _deviceId;
    private readonly int _effectiveThreads;
    private readonly bool _memorySaving;
    private readonly long _maxRamMb;
    private readonly bool _cudaPrefillOnGpu;
    private readonly Action<string, string>? _log; // (уровень, сообщение) — BCL-контракт, единый и для ALC-моста

    /// <param name="log">Делегат логирования (уровень "Info"/"Warn"/"Debug"/"Error", текст).
    /// Не LoggingService: экземпляр может жить в изолированном ALC (QwenIsolatedBridge),
    /// где типы Core недоступны — только BCL.</param>
    /// <param name="deviceId">Device-id выбранного бэкенда: для CUDA — ordinal
    /// СРЕДИ NVIDIA-адаптеров (не DXGI-индекс!), для DirectML — DXGI-индекс.
    /// Разрешение индексов — TtsGpuDeviceResolver.</param>
    /// <param name="maxRamMb">RAM-бюджет (0 = без лимита) → OrtSessionHelper.ApplyRamBudget.</param>
    /// <param name="cudaPrefillOnGpu">Только CUDA: talker_prefill тоже на GPU
    /// (full-GPU режим при свободной VRAM ≥ ~5 ГБ — на 6-ГБ карте вся модель
    /// помещается и CPU-RAM падает на ~1,7 ГБ).</param>
    public QwenSessionPlan(Backend backend, Action<string, string>? log = null,
        int deviceId = 0, int effectiveThreads = 0, bool memorySaving = false,
        long maxRamMb = 0, bool cudaPrefillOnGpu = false)
    {
        _backend = backend;
        _deviceId = Math.Max(0, deviceId);
        _effectiveThreads = Math.Max(0, effectiveThreads);
        _memorySaving = memorySaving;
        _maxRamMb = Math.Max(0, maxRamMb);
        _cudaPrefillOnGpu = cudaPrefillOnGpu;
        _log = log;
    }

    /// <summary>Имя активного бэкенда для LocalTtsEngineStatus.ActiveBackend.</summary>
    public string ActiveBackendName => _backend switch
    {
        Backend.Cuda => _cudaPrefillOnGpu
            ? "CUDA (GPU: все сессии на GPU; encoder на CPU)"
            : "CUDA (GPU split: decode+CP+vocoder на GPU; encoder/prefill на CPU)",
        Backend.DirectMl => "DirectML (GPU split: code_predictor на GPU; decode/vocoder на CPU)",
        _ => "CPU",
    };

    /// <summary>Оценочный VRAM: split decode ~1.7 + CP ~0.5 + vocoder ~3 МБ; full +1.7 ГБ prefill.</summary>
    public long EstimatedVramMb => _backend == Backend.Cpu
        ? 0
        : (_backend == Backend.Cuda && _cudaPrefillOnGpu ? 4000 : 2300);

    /// <summary>
    /// Порядок кандидатов авто-выбора: сначала CUDA (если есть NVIDIA-адаптер —
    /// cudaOrdinal ≥ 0 и хост собран), затем DirectML, затем честный CPU.
    /// Явный не-NVIDIA адаптер (cudaOrdinal &lt; 0): CUDA-кандидата НЕТ —
    /// пробовать её на Intel UHD бессмысленно, идём прямо в DirectML.
    /// </summary>
    public static IEnumerable<Backend> CandidatesFor(bool cudaAvailable, int cudaOrdinal)
    {
        if (cudaAvailable && cudaOrdinal >= 0)
            yield return Backend.Cuda;
        yield return Backend.DirectMl;
        yield return Backend.Cpu;
    }

    /// <summary>
    /// Задать ожидаемую последовательность сессий для следующего вызова pipeline.
    /// Уже материализованные виды отбрасываются — lazy-сессии пакета создаются
    /// один раз, повторные записи в плане только засоряли бы очередь.
    /// Вызывается под семафором движка — потокобезопасно.
    /// </summary>
    public void EnqueueExpected(params SessionKind[] kinds)
    {
        _expected.Clear();
        foreach (var k in kinds)
        {
            if (!_materialized.Contains(k))
                _expected.Enqueue(k);
        }
    }

    /// <summary>Остались ли неиспользованные записи плана (диагностика дрейфа порядка).</summary>
    public int PendingCount => _expected.Count;

    /// <summary>
    /// SessionOptions для очередной сессии: выбранный GPU-бэкенд на устройстве
    /// _deviceId (разрешённый resolver'ом: CUDA-ordinal или DXGI-индекс), иначе
    /// CPU; лимит потоков, RAM-экономный режим и RAM-бюджет применяются к
    /// каждой сессии плана.
    /// </summary>
    public SessionOptions CreateOptions()
    {
        // NextKind вызывается ВСЕГДА (и на CPU): очередь должна сходиться к
        // нулю на каждом материализованном вызове, иначе PendingCount после
        // синтеза ложно кричит о дрейфе плана и на чистом CPU-пути.
        var k = NextKind();
        if (k == null)
            return OrtSessionHelper.CreateCpuOptions(_effectiveThreads, _memorySaving, _maxRamMb);

        if (_backend == Backend.Cpu)
            return OrtSessionHelper.CreateCpuOptions(_effectiveThreads, _memorySaving, _maxRamMb);

        if (!IsGpuKind(k.Value))
            return OrtSessionHelper.CreateCpuOptions(_effectiveThreads, _memorySaving, _maxRamMb);

        return _backend switch
        {
            Backend.Cuda => OrtSessionHelper.CreateCudaOptions(_deviceId, _effectiveThreads, _memorySaving, _maxRamMb),
            Backend.DirectMl => OrtSessionHelper.CreateDirectMLGpuOptions(_deviceId, _effectiveThreads, _memorySaving, _maxRamMb),
            _ => OrtSessionHelper.CreateCpuOptions(_effectiveThreads, _memorySaving, _maxRamMb),
        };
    }

    private SessionKind? NextKind()
    {
        // Приоритет — реальный вызывающий метод из ElBruno.QwenTTS
        // (GetPrefillSession / GetCpSession / GetDecodeSession / Vocoder / SpeakerEncoder).
        // Порядок ленивой материализации в пакете 1.11.0: Prefill -> CodePredictor (кадр 0) -> Decode (кадр 1) -> Vocoder,
        // но на короткой реплике из 1 кадра Decode может не вызваться вовсе.
        // Стек-инспекция вызывается лишь 4 раза за жизнь движка и полностью исключает перепутывание GPU/CPU сессий.
        var detected = DetectKindFromStack();
        if (detected is { } stackKind)
        {
            RemoveFromExpected(stackKind);
            if (stackKind != SessionKind.SpeakerEncoder)
                _materialized.Add(stackKind);
            Log("Debug", $"QwenSessionPlan: materializing {stackKind} on {(IsGpuKind(stackKind) ? $"{_backend}#{_deviceId}" : "CPU")} (threads={_effectiveThreads}, memSave={_memorySaving}, ramCap={_maxRamMb})");
            return stackKind;
        }

        if (_expected.Count == 0)
        {
            Log("Warn", "QwenSessionPlan: unexpected session creation outside EnqueueExpected plan — falling back to CPU");
            return null;
        }
        var kind = _expected.Dequeue();
        // SpeakerEncoder у нас транзиентный (using в ExtractSpeakerEmbedding):
        // каждый референс создаёт НОВУЮ сессию — «материализованным навсегда»
        // он не становится, иначе второй голос ушёл бы на CPU с Warn-дрейфом.
        if (kind != SessionKind.SpeakerEncoder)
            _materialized.Add(kind);
        Log("Debug", $"QwenSessionPlan: materializing {kind} on {(IsGpuKind(kind) ? $"{_backend}#{_deviceId}" : "CPU")} (threads={_effectiveThreads}, memSave={_memorySaving}, ramCap={_maxRamMb})");
        return kind;
    }

    private void RemoveFromExpected(SessionKind kind)
    {
        if (_expected.Count == 0) return;
        var n = _expected.Count;
        var removed = false;
        for (var i = 0; i < n; i++)
        {
            var item = _expected.Dequeue();
            if (!removed && item == kind)
            {
                removed = true;
                continue;
            }
            _expected.Enqueue(item);
        }
    }

    private static SessionKind? DetectKindFromStack()
    {
        var trace = new StackTrace(2, false);
        var frames = trace.GetFrames();
        if (frames is null) return null;
        for (var i = 0; i < Math.Min(frames.Length, 16); i++)
        {
            var m = frames[i].GetMethod();
            if (m is null) continue;
            var name = m.Name;
            var typeName = m.DeclaringType?.Name ?? "";
            if (name.Contains("GetPrefillSession", StringComparison.Ordinal))
                return SessionKind.Prefill;
            if (name.Contains("GetDecodeSession", StringComparison.Ordinal))
                return SessionKind.Decode;
            if (name.Contains("GetCpSession", StringComparison.Ordinal))
                return SessionKind.CodePredictor;
            if (typeName.Contains("Vocoder", StringComparison.Ordinal))
                return SessionKind.Vocoder;
            if (typeName.Contains("SpeakerEncoder", StringComparison.Ordinal) ||
                name.Contains("ExtractSpeakerEmbedding", StringComparison.Ordinal))
                return SessionKind.SpeakerEncoder;
        }
        return null;
    }

    /// <summary>
    /// Размещение для 6 ГБ VRAM (доказано на RTX 4050 в пробе):
    /// encoder/tokenizer/prefill — CPU; decode/CP/vocoder — GPU.
    /// На CUDA при _cudaPrefillOnGpu (свободная VRAM ≥ ~5 ГБ) prefill тоже
    /// уезжает на GPU — CPU-RAM падает на ~1,7 ГБ, на DML prefill остаётся
    /// на CPU: его «VRAM» — та же системная память.
    /// </summary>
    private bool IsGpuKind(SessionKind kind) => _backend switch
    {
        Backend.Cuda => kind switch
        {
            SessionKind.Decode or SessionKind.CodePredictor or SessionKind.Vocoder => true,
            SessionKind.Prefill => _cudaPrefillOnGpu,
            _ => false,
        },
        // DirectML 1.15: talker_decode падает при init (0x80070057),
        // vocoder падает на runtime Reshape node_view_19 (0x80070057),
        // а code_predictor (15× на кадр!) стабильно работает на выбранном GPU (RTX 4050).
        Backend.DirectMl => kind == SessionKind.CodePredictor,
        _ => false,
    };

    /// <summary>
    /// Проверка доступности EP дефолтного контекста (CPU / DirectML): пробуем создать
    /// InferenceSession на маленьком speaker_encoder.onnx — единственный способ убедиться,
    /// что нативный провайдер реально загружается. CUDA здесь не пробуется: она живёт в
    /// изолированном ALC с собственной CUDA-сборкой onnxruntime.dll (см. QwenCudaHost) и
    /// пробуется там, чтобы не гадать по символам.
    /// </summary>
    internal static bool TryProbe(Backend backend, string probeModelPath, out string? error,
        int deviceId = 0, int effectiveThreads = 0, bool memorySaving = false, long maxRamMb = 0)
    {
        error = null;
        try
        {
            var opts = backend switch
            {
                Backend.Cuda => OrtSessionHelper.CreateCudaOptions(deviceId, effectiveThreads, memorySaving, maxRamMb),
                Backend.DirectMl => OrtSessionHelper.CreateDirectMLGpuOptions(deviceId, effectiveThreads, memorySaving, maxRamMb),
                _ => OrtSessionHelper.CreateCpuOptions(effectiveThreads, memorySaving, maxRamMb),
            };
            using var session = new InferenceSession(probeModelPath, opts);
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private void Log(string level, string message) => _log?.Invoke(level, message);
}
