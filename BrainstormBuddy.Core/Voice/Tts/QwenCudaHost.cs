using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Voice.Tts;

/// <summary>
/// Хост изолированного CUDA-контекста для Qwen3-TTS (дефолтный контекст).
///
/// Раздельных ORT-рантаймов в одном процессе на одной managed-сборке нет:
/// managed Microsoft.ML.OnnxRuntime привязана к имени "onnxruntime", а два
/// EP-билда несовместимы. Поэтому для CUDA поднимается отдельный collectible
/// AssemblyLoadContext, в который грузится ВТОРАЯ копия Core.dll; её
/// QwenIsolatedBridge работает на CUDA-сборке ort-cuda\onnxruntime.dll
/// (LoadUnmanagedDll ALC ищет нативы сначала в этом каталоге). Дефолтный
/// контекст продолжает использовать DirectML-сборку корня — DirectML STT не ломается.
///
/// Граница контекстов — только BCL-типы (делегат логирования, кортежи, массивы,
/// Task/CancellationToken): типы Core в двух ALC различны по identity.
/// Один ALC на время жизни CUDA-бэкенда; Unload — на закрытии движка.
/// </summary>
internal sealed class QwenCudaHost : IDisposable
{
    /// <summary>Имя подкаталога с CUDA-сборкой onnxruntime + providers (выкладывается csproj).</summary>
    internal const string CudaDirName = "ort-cuda";

    private readonly AssemblyLoadContext _alc;
    private readonly object _bridge; // QwenIsolatedBridge — только через reflection
    private bool _disposed;

    private QwenCudaHost(AssemblyLoadContext alc, object bridge)
    {
        _alc = alc;
        _bridge = bridge;
    }

    /// <summary>
    /// Поднять изолированный контекст и мост. null — ort-cuda не выложен или
    /// managed-мост не собрался (деталь в err для лога).
    /// </summary>
    internal static QwenCudaHost? TryCreate(LoggingService? log, out string? err)
    {
        err = null;
        try
        {
            var baseDir = AppContext.BaseDirectory;
            var cudaDir = Path.Combine(baseDir, CudaDirName);
            var corePath = typeof(QwenCudaHost).Assembly.Location;
            if (!Directory.Exists(cudaDir) || !File.Exists(Path.Combine(cudaDir, "onnxruntime.dll")))
            {
                err = $"каталог {CudaDirName}\\ с CUDA-сборкой onnxruntime не выложен ({cudaDir})";
                return null;
            }

            var alc = new QwenAlc(cudaDir, corePath);
            var copy = alc.LoadFromAssemblyPath(corePath);
            var type = copy.GetType("BrainstormBuddy.Voice.Tts.QwenIsolatedBridge", throwOnError: true)!;
            var bridge = Activator.CreateInstance(type)!;
            Invoke(bridge, "Configure", MapLog(log));
            return new QwenCudaHost(alc, bridge);
        }
        catch (Exception ex)
        {
            err = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    /// <summary>Проба CUDA EP внутри изолированного контекста. null = успех.</summary>
    internal string? ProbeCuda(string probeModelPath) =>
        (string?)Invoke(_bridge, "Probe", probeModelPath);

    /// <summary>Лимиты ресурсов (CUDA ordinal/потоки/RAM/prefill-на-GPU) — до Probe/LoadPipeline.</summary>
    internal void ConfigureResources(int cudaOrdinal, int effectiveThreads, bool memorySaving,
        long maxRamMb = 0, bool prefillOnGpu = false)
    {
        try
        {
            Invoke(_bridge, "ConfigureResources", cudaOrdinal, effectiveThreads,
                memorySaving, maxRamMb, prefillOnGpu);
        }
        catch { /* старый мост без расширенной сигнатуры — дефолты */ }
    }

    /// <summary>Загрузка pipeline. (имя бэкенда, оценка VRAM, ошибка).</summary>
    internal (string? Name, long VramMb, string? Error) LoadPipeline(string modelDir) =>
        ((string?, long, string?))Invoke(_bridge, "LoadPipeline", modelDir)!;

    internal string? LoadReference(string voiceKey, string wavPath, string? transcript) =>
        (string?)Invoke(_bridge, "LoadReference", voiceKey, wavPath, transcript);

    /// <summary>Сегмент синтеза: bounded AR-декод + vocoder → float[] 24 кГц.</summary>
    internal float[] Synthesize(string text, string language, int maxNewTokens, CancellationToken ct) =>
        (float[])Invoke(_bridge, "Synthesize", text, language, maxNewTokens, ct)!;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Invoke(_bridge, "Shutdown"); } catch { /* мост уже умер — не страшно */ }
        _alc.Unload();
    }

    /// <summary>Адаптер LoggingService → BCL-делегат (уровень, текст) для моста.</summary>
    private static Action<string, string> MapLog(LoggingService? log) => (level, msg) =>
    {
        if (log is null) return;
        switch (level)
        {
            case "Info": log.Info(msg, "VoiceTts"); break;
            case "Warn": log.Warn(msg, "VoiceTts"); break;
            case "Error": log.Error(msg, null, "VoiceTts"); break;
            default: log.Debug(msg, "VoiceTts"); break;
        }
    };

    private static object? Invoke(object bridge, string method, params object?[] args)
    {
        try
        {
            return bridge.GetType().GetMethod(method)!.Invoke(bridge, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw; // unreachable
        }
    }

    /// <summary>
    /// Изолированный ALC: managed-зависимости — сначала локально (каталог приложения),
    /// затем AssemblyDependencyResolver по deps.json (если он есть у выходного файла);
    /// нативные — сначала ort-cuda\ (CUDA-сборка + providers), затем deps.json.
    /// </summary>
    private sealed class QwenAlc : AssemblyLoadContext
    {
        private readonly string _cudaDir;
        private readonly string _baseDir;
        private readonly AssemblyDependencyResolver? _resolver;

        public QwenAlc(string cudaDir, string corePath)
            : base("QwenCuda", isCollectible: true)
        {
            _cudaDir = cudaDir;
            _baseDir = Path.GetDirectoryName(corePath)!;
            try
            {
                var deps = Path.ChangeExtension(corePath, ".deps.json");
                if (File.Exists(deps))
                    _resolver = new AssemblyDependencyResolver(corePath);
            }
            catch { _resolver = null; }
        }

        protected override Assembly? Load(AssemblyName name)
        {
            var local = Path.Combine(_baseDir, name.Name + ".dll");
            if (File.Exists(local)) return LoadFromAssemblyPath(local);
            var resolved = _resolver?.ResolveAssemblyToPath(name);
            if (resolved is not null && File.Exists(resolved)) return LoadFromAssemblyPath(resolved);
            return null; // дефолтный контекст доберёт framework-типы сам (TPA)
        }
        protected override nint LoadUnmanagedDll(string unmanagedDllName)
        {
            // Managed ORT (NativeMethods.DllImportResolver) вызывает
            // NativeLibrary.TryLoad("onnxruntime.dll", …) — имя уже с расширением.
            // Было `unmanagedDllName + ".dll"` → искался ort-cuda\onnxruntime.dll.dll
            // (нет) → падение в дефолтный каталог → грузилась DirectML-сборка
            // onnxruntime.dll корня приложения, а она ищет providers_cuda рядом с
            // собой → "onnxruntime_providers_cuda.dll is missing (Error 126)".
            var file = unmanagedDllName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? unmanagedDllName
                : unmanagedDllName + ".dll";
            var cuda = Path.Combine(_cudaDir, file);
            if (File.Exists(cuda)) return LoadUnmanagedDllFromPath(cuda);
            var resolved = _resolver?.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (resolved is not null && File.Exists(resolved)) return LoadUnmanagedDllFromPath(resolved);
            return nint.Zero; // корень НЕ подставляем: DirectML-сборка под тем же
                              // именем маскирует CUDA и сыпет Error 126. Пусть
                              // платформа добирает kernel32/ucrt по таблицам.
        }
    }
}
