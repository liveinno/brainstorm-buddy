using BrainstormBuddy.Services;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
namespace BrainstormBuddy.Stt;

/// <summary>Режим вычислений STT.</summary>
public enum SttAccel { Auto, Cpu, DirectML }

/// <summary>
/// Обёртка над ONNX-сессией GigaAM CTC. Вход: features [1,64,T] + feature_lengths [1];
/// выход: log_probs [1, T', vocab=34]. CPU по умолчанию (работает везде), DirectML — опция
/// (любая DX12-видеокарта, вкл. Intel UHD; на слабых iGPU может быть медленнее CPU).
/// </summary>
public sealed class GigaamOnnxSession : IDisposable
{
    private readonly InferenceSession _session;
    private readonly OrtArenaFootprint _footprint;
    // DirectML forbids overlapping Run calls on one InferenceSession. Live audio,
    // file recognition and warm-up share it, including during device changes.
    private readonly object _runGate = new();
    private bool _disposed;
    public string ActiveProvider { get; }

    public GigaamOnnxSession(string modelPath, SttAccel accel = SttAccel.Cpu, int gpuDevice = 0,
                             LoggingService? logger = null)
    {
        using var opts = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 3, 1, 4), InterOpNumThreads = 1 };
        opts.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        ActiveProvider = "CPU";
        if (accel == SttAccel.DirectML)
        {
            try
            {
                // gpuDevice = индекс DXGI-адаптера (0 обычно встройка, 1 — дискретная). DirectML EP
                // несовместим с параллельными оптимизациями памяти — отключаем как в доке ORT.
                opts.EnableMemoryPattern = false;
                opts.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
                opts.AppendExecutionProvider_DML(gpuDevice);
                ActiveProvider = $"DirectML:{gpuDevice}";
            }
            catch (Exception ex)
            {
                // нет DX12/драйвера/устройства — остаёмся на CPU. Причина в логах: раньше тихий
                // catch прятал dll-конфликт (чужой onnxruntime.dll без DML-EP →
                // EntryPointNotFoundException) и «GPU недоступно» возникало бесследно.
                logger?.Warn($"DirectML недоступен, откат на CPU (device={gpuDevice}): {ex.Message}", "Ai");
                ActiveProvider = "CPU";
            }
        }
        _session = new InferenceSession(modelPath, opts);
        _footprint = new OrtArenaFootprint(BuddyWorkModule.Stt, _session);
    }

    /// <summary>features [64][T] → log_probs [T'][vocab].</summary>
    public float[][] Run(float[][] features)
    {
        lock (_runGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return RunCore(features);
        }
    }

    private float[][] RunCore(float[][] features)
    {
        int mels = features.Length;
        int frames = features[0].Length;

        var feat = new DenseTensor<float>(new[] { 1, mels, frames });
        for (int m = 0; m < mels; m++)
            for (int t = 0; t < frames; t++)
                feat[0, m, t] = features[m][t];

        var len = new DenseTensor<long>(new[] { 1 });
        len[0] = frames;

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("features", feat),
            NamedOnnxValue.CreateFromTensor("feature_lengths", len),
        };

        using var results = _session.Run(inputs);
        var outT = results.First().AsTensor<float>(); // [1, T', vocab]
        int tOut = outT.Dimensions[1], vocab = outT.Dimensions[2];

        var logp = new float[tOut][];
        for (int t = 0; t < tOut; t++)
        {
            logp[t] = new float[vocab];
            for (int v = 0; v < vocab; v++) logp[t][v] = outT[0, t, v];
        }
        return logp;
    }

    public void Dispose()
    {
        lock (_runGate)
        {
            if (_disposed) return;
            _disposed = true;
            _footprint.Dispose();
            _session.Dispose();
        }
    }
}
