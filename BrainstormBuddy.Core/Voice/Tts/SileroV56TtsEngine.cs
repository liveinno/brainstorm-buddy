using System.Runtime.CompilerServices;
using BrainstormBuddy.Config;
using BrainstormBuddy.Services;
using TorchSharp;

namespace BrainstormBuddy.Voice.Tts;

internal sealed class SileroV56TtsEngine(VoiceLocalConfig config, string? modelPath, LoggingService? logger) : ILocalTtsEngine
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SileroV56Runtime? _runtime;
    private bool _disposed;
    private static int _interopConfigured;
    public string EngineId => SileroV56Assets.ModelId;
    public string DisplayName => "Silero 5.6 RU";
    public string ActiveBackend => "TorchSharp / libtorch CPU";
    public bool IsLoaded => Volatile.Read(ref _runtime) != null;
    public long EstimatedVramMb => 0;
    internal long? TensorPayloadBytes => Volatile.Read(ref _runtime)?.TensorPayloadBytes;

    public LocalTtsEngineStatus InspectStatus(VoiceLocalConfig _) => new(File.Exists(modelPath), EngineId, DisplayName,
        ActiveBackend, IsLoaded, modelPath ?? "", 0, File.Exists(modelPath) ? null : "Не найден пакет русской речи v5_6_ru.pt.");

    private void SetThreads()
    {
        int threads = OrtSessionHelper.EffectiveThreads(config.CpuMaxThreads, config.CpuMaxPercent);
        torch.set_num_threads(threads > 0 ? threads : Math.Max(Environment.ProcessorCount, 1));
        if (Interlocked.Exchange(ref _interopConfigured, 1) == 0)
            try { torch.set_num_interop_threads(1); }
            catch (InvalidOperationException) { /* LibTorch may already have initialized its process-wide inter-op pool. */ }
    }

    private SileroV56Runtime Load(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_runtime != null) return _runtime;
        if (modelPath == null) throw new FileNotFoundException("Не найден v5_6_ru.pt в каталоге локальной озвучки.");
        using var work = BuddyModuleMeter.Measure(BuddyWorkModule.Tts);
        var path = SileroV56Assets.Prepare(modelPath, ct);
        SetThreads();
        var loaded = new SileroV56Runtime(path, ct);
        Volatile.Write(ref _runtime, loaded);
        logger?.Info("Silero 5.6: модели ударений, омографов и синтеза загружены на CPU", "VoiceTts");
        return loaded;
    }

    public async Task WarmupAsync(LocalTtsSynthesisRequest? defaults = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { await Task.Run(() => Load(ct), ct).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    public async IAsyncEnumerable<LocalTtsAudioChunk> SynthesizeStreamingAsync(LocalTtsSynthesisRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var segments = SileroV56Text.PrepareSegments(request.Text, ct);
        if (segments.Count == 0) yield break;
        const int dst = LocalTtsAudioUtils.OutputSampleRateHz;
        const int gapMs = 120;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (int i = 0; i < segments.Count; i++)
            {
                var part = segments[i];
                var pcm = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    var runtime = Load(ct);
                    using var work = BuddyModuleMeter.Measure(BuddyWorkModule.Tts);
                    SetThreads(); // The intra-op limit also applies on the current native caller thread.
                    var samples = runtime.Synthesize(part, request.SileroSpeaker, request.SileroSampleRate, ct);
                    var converted = LocalTtsAudioUtils.ResampleLowPass(samples, request.SileroSampleRate, dst);
                    if (Math.Abs(request.SpeechSpeed - 1) >= 0.02)
                        converted = LocalTtsAudioUtils.ApplySpeechSpeed(converted, dst, Math.Clamp(request.SpeechSpeed, 0.5, 2.0));
                    LocalTtsAudioUtils.ApplyEdgeFade(converted, dst);
                    return LocalTtsAudioUtils.FloatToPcm16(converted);
                }, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var last = i == segments.Count - 1;
                if (!last) Array.Resize(ref pcm, pcm.Length + dst * 2 * gapMs / 1000);
                yield return new(pcm, dst, last) { SpokenText = part.Plain, TrailingSilenceMs = last ? 0 : gapMs };
            }
        }
        finally { _gate.Release(); }
    }

    public async Task UnloadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { Interlocked.Exchange(ref _runtime, null)?.Dispose(); }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _disposed = true; Interlocked.Exchange(ref _runtime, null)?.Dispose(); }
        finally { _gate.Release(); }
    }
}
