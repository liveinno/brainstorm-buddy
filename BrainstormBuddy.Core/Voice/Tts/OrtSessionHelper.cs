using Microsoft.ML.OnnxRuntime;

namespace BrainstormBuddy.Voice.Tts;

/// <summary>
/// Фабрики <see cref="SessionOptions"/> для локального TTS-каскада (Qwen3-TTS ONNX).
///
/// Локальная копия: одноимённый <c>ElBruno.QwenTTS.Pipeline.OrtSessionHelper</c>
/// имеет другой контракт (<c>CreateDirectMlOptions</c> вместо CreateDirectMLGpuOptions)
/// и предполагает, что потребитель сам выбрал ровно один GPU-NuGet.
///
/// Нативная раскладка проекта (см. комментарий в BrainstormBuddy.Core.csproj):
/// единственный корневой onnxruntime.dll — DirectML-сборка (комбинированной
/// официальной сборки CUDA+DirectML у ORT нет; CUDA-сборка в корне ломала
/// DirectML STT — нет экспорта OrtSessionOptionsAppendExecutionProvider_DML).
/// CUDA при этом сохраняется через изолированный AssemblyLoadContext:
///   - QwenCudaHost/QwenIsolatedBridge грузят вторую копию Core.dll в свой ALC,
///     где managed Microsoft.ML.OnnxRuntime и нативный ort-cuda\onnxruntime.dll
///     резолвятся из подкаталога ort-cuda\ (CUDA-сборка + providers_*.dll
///     из Gpu.Windows-пакета);
///   - в итоге CUDA-проба честно работает: EP поднимется при наличии
///     ort-cuda\ и CUDA Runtime/cuDNN в системе, иначе InferenceSession бросит
///     и авто-выбор идёт на DirectML → CPU. Никакого фейкового «CUDA работает».
///   Файл используется из ОБОИХ контекстов: default (CPU/DML) и Qwen ALC
///   (CPU/CUDA) — зависимостей от default-ALC у него нет.
/// </summary>
internal static class OrtSessionHelper
{
    /// <summary>
    /// Эффективное число рабочих потоков ONNX из лимитов VoiceLocalConfig:
    /// CpuMaxThreads (>0 — жёсткий кап ядер) иначе CpuMaxPercent (<100 — доля
    /// от Environment.ProcessorCount, пол). 0 → авто-режим ORT.
    /// </summary>
    public static int EffectiveThreads(int cpuMaxThreads, int cpuMaxPercent)
    {
        var cores = Math.Max(1, Environment.ProcessorCount);
        if (cpuMaxThreads > 0)
            return Math.Clamp(cpuMaxThreads, 1, cores);
        var pct = Math.Clamp(cpuMaxPercent, 10, 100);
        if (pct >= 100)
            return 0; // авто: ORT сам подберёт параллелизм
        return Math.Max(1, (int)Math.Floor(cores * pct / 100.0));
    }

    /// <summary>
    /// Проставляет ограничение параллелизма ORT под посчитанные потоки:
    /// Sequential + Intra/InterOp caps — сессия не плодит потоки сверх лимита.
    /// </summary>
    public static void ApplyCpuThreadLimit(SessionOptions options, int effectiveThreads)
    {
        if (effectiveThreads <= 0) return;
        options.IntraOpNumThreads = effectiveThreads;
        options.InterOpNumThreads = Math.Max(1, Math.Min(2, effectiveThreads));
        options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
    }

    /// <summary>
    /// RAM-экономный режим: отключаем CPU-арену и pattern-кэш — ORT перестаёт
    /// удерживать гигабайты временных тензоров после каждого шага декодирования
    /// (иначе CPU-фолбэк Qwen3 раздувается до ~12 ГБ). use_env_allocators=0 —
    /// аллокации идут через heap и отдаются ОС; denormal-as-zero — безопасная
    /// оптимизация DSP-математики на x86/ARM.
    /// </summary>
    public static void ApplyMemorySaving(SessionOptions options)
    {
        options.EnableCpuMemArena = false;
        options.EnableMemoryPattern = false;
        options.AddSessionConfigEntry("session.use_env_allocators", "0");
        options.AddSessionConfigEntry("session.set_denormal_as_zero", "1");
    }

    /// <summary>
    /// Жёсткий RAM-бюджет (VoiceLocalConfig.MaxRamMb &gt; 0): при активном лимите
    /// CPU-арена и pattern-кэш выключены ВСЕГДА (арена не отдаёт память ОС), а
    /// при бюджете ≤ 8 ГБ дополнительно режем граф до BASIC и запрещаем
    /// prepacking — layout-оптимизации и prepack копируют веса константных
    /// инициализаторов (для talker_prefill+decode это лишние ~3,4 ГБ поверх
    /// самих сессий, фактическая причина ~12 ГБ CPU-фолбэка).
    /// Вызывать ПОСЛЕДНЕЙ — перекрывает GraphOptimizationLevel.
    /// </summary>
    public static void ApplyRamBudget(SessionOptions options, long maxRamMb)
    {
        if (maxRamMb <= 0) return;
        options.EnableCpuMemArena = false;
        options.EnableMemoryPattern = false;
        if (maxRamMb <= 8192)
        {
            options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_BASIC;
            options.AddSessionConfigEntry("session.disable_prepacking", "1");
        }
    }

    /// <summary>CPU-исполнение (default): максимальная оптимизация графа.
    /// effectiveThreads — лимит потоков (0 = авто); memorySaving — снять
    /// арену/pattern для экономии RAM на тяжёлых сессиях; maxRamMb — жёсткий
    /// RAM-бюджет (0 = без ограничений, &gt;0 → ApplyRamBudget).</summary>
    public static SessionOptions CreateCpuOptions(int effectiveThreads = 0, bool memorySaving = false, long maxRamMb = 0)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        ApplyCpuThreadLimit(options, effectiveThreads);
        if (memorySaving) ApplyMemorySaving(options);
        ApplyRamBudget(options, maxRamMb);
        return options;
    }

    /// <summary>
    /// CUDA EP на устройстве <paramref name="deviceId"/>. Основной путь —
    /// typed-экспорт OrtSessionOptionsAppendExecutionProvider_CUDA (CUDA-сборка
    /// ядра, в т.ч. изолированный ort-cuda\ ALC). Fallback — shared-provider
    /// bridge AppendExecutionProvider("CUDA", …) для сборок, где EP живёт в
    /// onnxruntime_providers_cuda.dll рядом с onnxruntime.dll. Требует CUDA
    /// Runtime/cuDNN в системе; при отсутствии InferenceSession бросает
    /// (ловится пробой движка → честный fallback на DML/CPU).
    /// MemoryPattern выключен: autoregressive KV-cache decode растит формы каждый
    /// шаг (та же причина, что в ElBruno.QwenTTS).
    /// </summary>
    public static SessionOptions CreateCudaOptions(int deviceId = 0, int effectiveThreads = 0, bool memorySaving = false, long maxRamMb = 0)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            EnableMemoryPattern = false
        };
        try
        {
            var cudaOpts = new OrtCUDAProviderOptions();
            cudaOpts.UpdateOptions(new Dictionary<string, string>
                { ["device_id"] = deviceId.ToString() });
            options.AppendExecutionProvider_CUDA(cudaOpts);
        }
        catch (EntryPointNotFoundException)
        {
            // Ядро без typed CUDA-экспорта (DirectML-сборка с provider dll рядом).
            options.AppendExecutionProvider("CUDA",
                new Dictionary<string, string> { ["device_id"] = deviceId.ToString() });
        }
        options.AppendExecutionProvider_CPU(0);
        ApplyCpuThreadLimit(options, effectiveThreads);
        if (memorySaving) ApplyMemorySaving(options);
        ApplyRamBudget(options, maxRamMb);
        return options;
    }

    /// <summary>
    /// DirectML EP на устройстве <paramref name="deviceId"/> (NVIDIA/AMD/Intel,
    /// Win10+). Основной GPU-путь продукта: тот же набор опций, что в STT
    /// GigaamOnnxSession — MemoryPattern off, Sequential — стабильность на
    /// растущих KV-cache формах. CPU добавлен хвостом как EP-fallback внутри
    /// сессии.
    /// </summary>
    public static SessionOptions CreateDirectMLGpuOptions(int deviceId = 0, int effectiveThreads = 0, bool memorySaving = false, long maxRamMb = 0)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            EnableMemoryPattern = false,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
        };
        options.AppendExecutionProvider_DML(deviceId);
        options.AppendExecutionProvider_CPU(0);
        // Sequential уже выставлен выше; Intra/InterOp докручиваем лимитом потоков.
        if (effectiveThreads > 0)
        {
            options.IntraOpNumThreads = effectiveThreads;
            options.InterOpNumThreads = Math.Max(1, Math.Min(2, effectiveThreads));
        }
        if (memorySaving) ApplyMemorySaving(options);
        ApplyRamBudget(options, maxRamMb);
        return options;
    }
}
