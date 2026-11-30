using System.Threading.Channels;
using BrainstormBuddy.Audio;
using BrainstormBuddy.Services;
using BrainstormBuddy.Stt;
using BrainstormBuddy.Voice.Audio;

namespace BrainstormBuddy.Voice.Local;

/// <summary>
/// Стадия приёма PCM → разделение реплик → распознавание GigaAM для локального каскада.
///
/// Конвейер на один источник (<see cref="VoiceAudioSource.Microphone"/> и опционально
/// <see cref="VoiceAudioSource.SystemLoopback"/>):
///   PCM16 → <see cref="Resampler"/> (внутренний сэмплрейт 16 кГц mono float) →
///   <see cref="AudioBuffer"/> (VAD SimpleVad mode 3 + преролл/постролл) →
///   <see cref="PauseAdaptiveController"/> (адаптивный эндпойнтинг по паузам говорящего,
///   быстрый коридор из <see cref="VoiceEndpointProfile"/>) → WAV-чанк →
///   очередь → <see cref="IGigaamSttEngine.TranscribeAsync"/> → текст.
///
/// Распознавание сериализовано одним consumer-циклом: движок GigaAM не потокобезопасен
/// и арендуется транспортом через <see cref="LocalVoiceSttLease"/> — стадия НЕ владеет
/// движком и не диспозит его (только методы чтения).
///
/// Распознавание реплики НЕ блокирует приём аудио: <see cref="FeedPcm16"/> O(длина
/// фрейма), готовые WAV уходят в bounded-очередь (drop-oldest при переполнении —
/// лучше потерять старую реплику, чем дёргать микрофонный пайплайн задержкой).
/// </summary>
internal sealed class LocalCascadeSttStage
{
    /// <summary>Вместимость очереди реплик на распознавание (на источник в сумме).</summary>
    internal const int PendingUtteranceCapacity = 8;

    /// <summary>Реплика, готовая к распознаванию.</summary>
    internal readonly record struct PendingUtterance(
        VoiceAudioSource Source,
        byte[] Wav16kMono,
        ChunkInfo Info);

    /// <summary>Результат распознавания одной реплики.</summary>
    internal sealed record UtteranceRecognizedArgs(
        VoiceAudioSource Source,
        string Text,
        ChunkInfo Info,
        TimeSpan RecognizeElapsed);

    private readonly IGigaamSttEngine _engine;
    private readonly VoiceEndpointProfile _profile;
    private readonly LoggingService? _logger;
    private readonly bool _includeLoopback;

    private readonly AudioBuffer _micBuffer;
    private readonly AudioBuffer? _loopBuffer;
    private readonly PauseAdaptiveController _micAdaptive;
    private readonly PauseAdaptiveController? _loopAdaptive;

    private readonly Channel<PendingUtterance> _pending;
    private readonly CancellationTokenSource _stopCts = new();
    private readonly Task _consumer;
    private readonly object _feedLock = new();
    private int _droppedUtterances;
    private bool _micWasSpeaking;
    private bool _loopWasSpeaking;
    private bool _disposed;

    /// <summary>Начало речи на любом источнике (VAD-фронт; нужен транспорту для barge-in).</summary>
    public event Action<VoiceAudioSource>? SpeechStarted;

    /// <summary>Реплика распознана (текст уже очищен, пустые отфильтрованы).</summary>
    public event Action<UtteranceRecognizedArgs>? UtteranceRecognized;

    /// <summary>Диагностика стадии (переполнение очереди, ошибки STT, эндпойнт-метрики).</summary>
    public event Action<string>? Diagnostic;

    public LocalCascadeSttStage(
        IGigaamSttEngine engine,
        VoiceEndpointProfile profile,
        bool includeSystemLoopback = false,
        LoggingService? logger = null,
        TimeProvider? timeProvider = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _includeLoopback = includeSystemLoopback;
        _logger = logger;

        var time = timeProvider ?? TimeProvider.System;
        var cfg = profile.ToBufferTuning();

        _micAdaptive = new PauseAdaptiveController(profile.ToAdaptiveConfig(), profile.EndpointSilenceMs / 1000.0, time);
        _micBuffer = CreateBuffer(cfg, time);
        _micBuffer.EnableAdaptiveEndpointing(_micAdaptive);

        if (_includeLoopback)
        {
            _loopAdaptive = new PauseAdaptiveController(profile.ToAdaptiveConfig(), profile.EndpointSilenceMs / 1000.0, time);
            _loopBuffer = CreateBuffer(cfg, time);
            _loopBuffer.EnableAdaptiveEndpointing(_loopAdaptive);
        }

        _pending = Channel.CreateBounded<PendingUtterance>(new BoundedChannelOptions(PendingUtteranceCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _consumer = Task.Run(ConsumeAsync);
    }

    private AudioBuffer CreateBuffer(VoiceEndpointProfile.BufferTuning cfg, TimeProvider time)
    {
        var buffer = new AudioBuffer(
            sampleRate: cfg.SampleRate,
            chunkMaxSeconds: cfg.MaxChunkSeconds,
            silenceSeconds: cfg.SilenceSeconds,
            rmsThreshold: 0.012, // fallback: при AutoCalibrate буфер сам выведет шумовой пол
            vadMode: cfg.VadMode,
            preRollMs: cfg.PreRollMs,
            postRollMs: cfg.PostRollMs,
            overlapMs: cfg.OverlapMs,
            minSpeechMs: cfg.MinSpeechMs,
            logger: _logger,
            timeProvider: time);
        // Автокалибровка включается только через UpdateParameters (публичного сеттера нет).
        buffer.UpdateParameters(0.012, cfg.SilenceSeconds, cfg.PreRollMs, cfg.PostRollMs, cfg.MinSpeechMs, cfg.AutoCalibrate);
        return buffer;
    }

    /// <summary>
    /// Подача PCM16-кадра (любого сэмплрейта, mono) в стадию. Быстрый метод для
    /// аудио-пайплайна: ресэмплит в 16 кГц, кормит VAD-буфер, готовые реплики
    /// складывает в очередь распознавания. Потокобезопасно по отношению к другим
    /// вызовам <see cref="FeedPcm16"/>.
    /// </summary>
    public void FeedPcm16(ReadOnlySpan<byte> pcm16Mono, int sampleRateHz, VoiceAudioSource source)
    {
        if (_disposed || pcm16Mono.Length < 2) return;

        var buffer = SelectBuffer(source);
        if (buffer == null) return;

        // Ресэмпл входа в 16 кГц через общий голосовой ресэмплер (тот же путь,
        // что у облачного каскада — анти-алиасный фильтр при децимации).
        ReadOnlySpan<byte> pcm16k = sampleRateHz == VoiceEndpointProfile.WorkingSampleRateHz
            ? pcm16Mono
            : VoicePcmResampler.Pcm16ToPcm16Mono(pcm16Mono, sampleRateHz, 1, VoiceEndpointProfile.WorkingSampleRateHz);
        var samples = Pcm16ToFloat(pcm16k);

        lock (_feedLock)
        {
            if (_disposed) return;
            bool wasSpeaking = source == VoiceAudioSource.Microphone ? _micWasSpeaking : _loopWasSpeaking;
            buffer.AddSamples(samples);
            DrainReadyChunks(buffer, source);

            bool nowSpeaking = buffer.IsSpeaking;
            if (source == VoiceAudioSource.Microphone) _micWasSpeaking = nowSpeaking;
            else _loopWasSpeaking = nowSpeaking;

            if (!wasSpeaking && nowSpeaking)
                SpeechStarted?.Invoke(source);
        }
    }

    private AudioBuffer? SelectBuffer(VoiceAudioSource source)
        => source switch
        {
            VoiceAudioSource.Microphone => _micBuffer,
            VoiceAudioSource.SystemLoopback => _loopBuffer,
            _ => _micBuffer,
        };

    private void DrainReadyChunks(AudioBuffer buffer, VoiceAudioSource source)
    {
        while (buffer.TryGetReadyChunk(out var wav, out var info))
        {
            var pending = new PendingUtterance(source, wav, info);
            if (!_pending.Writer.TryWrite(pending))
            {
                // Переполнение: выбрасываем САМУЮ СТАРУЮ реплику — она устарела сильнее,
                // чем свежая (drop-newest терял бы последнюю реплику говорящего).
                if (_pending.Reader.TryRead(out _))
                {
                    Interlocked.Increment(ref _droppedUtterances);
                    RaiseDiag($"stt-queue full: dropped oldest utterance (source={source})");
                    _pending.Writer.TryWrite(pending);
                }
            }
        }
    }

    private async Task ConsumeAsync()
    {
        try
        {
            while (await _pending.Reader.WaitToReadAsync(_stopCts.Token).ConfigureAwait(false))
            {
                while (_pending.Reader.TryRead(out var u))
                {
                    try
                    {
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        var raw = await _engine.TranscribeAsync(u.Wav16kMono, _stopCts.Token).ConfigureAwait(false);
                        sw.Stop();

                        var cleaned = TextPostProcessor.Clean(raw);
                        // Фильтр IsValid подстроен под логи встреч («≥3 значимых слов»):
                        // для живого голоса короткие осмысленные реплики («да», «нет»,
                        // «давай дальше») отбрасывать нельзя — режем только пустой
                        // после очистки текст (VAD-щелчки, чистые филлеры, мусор).
                        if (string.IsNullOrWhiteSpace(cleaned.Text))
                        {
                            RaiseDiag($"utterance dropped by post-filter ({cleaned.Reason}; " +
                                      $"{u.Info.SpeechDurationSec:F1}s speech, latency {u.Info.EndpointLatencySec:F2}s)");
                            continue;
                        }
                        if (!cleaned.IsValid)
                        {
                            RaiseDiag($"short utterance accepted ({cleaned.Reason}): {cleaned.Text}");
                        }

                        var adaptive = u.Source == VoiceAudioSource.SystemLoopback ? _loopAdaptive : _micAdaptive;
                        adaptive?.NoteTranscript(cleaned.Text.Length, Math.Max(0.5, u.Info.SpeechDurationSec));

                        UtteranceRecognized?.Invoke(new UtteranceRecognizedArgs(
                            u.Source, cleaned.Text, u.Info, sw.Elapsed));
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        RaiseDiag($"stt recognize failed: {ex.Message}");
                        _logger?.Warn($"LocalCascadeSttStage: recognize failed: {ex.Message}", "Voice");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // штатная остановка
        }
    }

    /// <summary>Остановка стадии: прекращает распознавание и ждёт consumer (недолго).</summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        lock (_feedLock) { _disposed = true; }
        try { _stopCts.Cancel(); } catch { /* ignore */ }
        _pending.Writer.TryComplete();
        try { await _consumer.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* внешняя отмена — выходим */ }
        catch (Exception ex) { _logger?.Debug($"LocalCascadeSttStage stop: {ex.Message}", "Voice"); }
    }

    private void RaiseDiag(string message) => Diagnostic?.Invoke(message);

    /// <summary>Статистика для диагностики/тестов.</summary>
    internal (int Emitted, int Suppressed, int DroppedByQueue, int PendingNow) Stats()
        => (_micBuffer.UtterancesEmitted + (_loopBuffer?.UtterancesEmitted ?? 0),
            _micBuffer.ChunksSuppressed + (_loopBuffer?.ChunksSuppressed ?? 0),
            Volatile.Read(ref _droppedUtterances),
            _pending.Reader.Count);

    private static float[] Pcm16ToFloat(ReadOnlySpan<byte> pcm)
    {
        int n = pcm.Length / 2;
        var samples = new float[n];
        for (int i = 0; i < n; i++)
            samples[i] = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8)) / 32768f;
        return samples;
    }
}
