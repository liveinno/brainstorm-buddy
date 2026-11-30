using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace BrainstormBuddy.Voice.Tts;

/// <summary>
/// Вендоренная копия internal SpeechTokenizer из ElBruno.QwenTTS.VoiceCloning 1.11.0
/// (Apache-2.0) — обёртка над tokenizer12hz_encode.onnx. Воспроизведена дословно,
/// т.к. оригинальный тип internal и недоступен из сборки приложения.
/// Используется для ICL-режима клонирования голоса: из референс-аудио получаются
/// codec-коды [1,T,16], которые передаются в VoiceClonePipeline.SynthesizeWithEmbeddingAsync
/// вместе с транскриптом референса.
/// </summary>
internal sealed class QwenSpeechTokenizerEncoder : IDisposable
{
    private InferenceSession? _session;
    private readonly string _modelPath;
    private readonly Func<SessionOptions> _sessionOptionsFactory;

    public const int SampleRate = 24000;
    public const int SamplesPerFrame = 1920;
    public const int NumCodebooks = 16;

    public QwenSpeechTokenizerEncoder(string modelPath, Func<SessionOptions> sessionOptionsFactory)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("Speech tokenizer encoder model not found.", modelPath);
        _modelPath = modelPath;
        _sessionOptionsFactory = sessionOptionsFactory;
    }

    private InferenceSession GetSession() => _session ??= new InferenceSession(_modelPath, _sessionOptionsFactory());

    /// <summary>Кодировать float32-сэмплы 24 кГц mono в codec-коды [1, T, 16].</summary>
    public long[,,] Encode(float[] samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Length == 0)
            throw new ArgumentException("Audio samples cannot be empty.", nameof(samples));

        var inputTensor = new DenseTensor<float>(samples, [1, 1, samples.Length]);
        var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor("audio_waveform", inputTensor) };

        using var results = GetSession().Run(inputs);
        var outputTensor = results.First().AsTensor<long>();

        var dims = outputTensor.Dimensions;
        var batch = dims[0];
        var codebooks = dims[1];
        var tFrames = dims[2];

        var codes = new long[batch, tFrames, codebooks];
        var idx = 0;
        foreach (var val in outputTensor)
        {
            var b = idx / (codebooks * tFrames);
            var cb = (idx % (codebooks * tFrames)) / tFrames;
            var t = idx % tFrames;
            codes[b, t, cb] = val;
            idx++;
        }
        return codes;
    }

    public void Dispose() => _session?.Dispose();
}
