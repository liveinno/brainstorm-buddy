using System.IO;
using System.Diagnostics;
using BrainstormBuddy.Config;
using BrainstormBuddy.Services;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace BrainstormBuddy.Voice.Audio;

/// <summary>
/// Тестовый <see cref="IVoiceAudioPipeline"/>: вместо микрофона читает WAV-файл,
/// приводит его к PCM16 mono 24000 Гц и выдаёт кадры по 20 мс в реальном темпе
/// через <see cref="InputFrameReady"/> (источник <see cref="VoiceAudioSource.Microphone"/>).
/// Железо не используется: после конца файла вход отдаёт тишину, а выход
/// воспроизводит только длительность полученного PCM по монотонным часам. Включается только env <see cref="WavPathEnvVar"/>;
/// в проде без переменной фабрика собирает обычный
/// <see cref="WasapiVoiceAudioPipeline"/>. Путь проверяется на старте:
/// отсутствующий/битый файл — явное исключение, а не тихая сессия.
/// </summary>
public sealed class FileVoiceAudioPipeline : IVoiceAudioPipeline
{
    /// <summary>Env-переменная с путём к WAV. Пусто/нет — файловый пайплайн не собирается.</summary>
    public const string WavPathEnvVar = "BUDDY_VOICE_WAV";

    /// <summary>Формат кадров контура — тот же, что у <see cref="WasapiVoiceAudioPipeline.OutputSampleRateHz"/>.</summary>
    public const int OutputSampleRateHz = VoicePcmResampler.OmniOutputRateHz;

    private const int FrameMs = 20;                                        // 20 мс/кадр — тот же темп, что у захвата
    private const int StopJoinTimeoutMs = 3000;                            // дедлайн join — UI-стоп не должен висеть

    private readonly LoggingService _logger;
    private readonly string _wavPath;
    private readonly object _sync = new();                                 // Start/Stop/Dispose сериализуются

    private byte[]? _pcm16;                                                // файл целиком: PCM16 mono 24 кГц
    private CancellationTokenSource? _feedCts;
    private Task? _feedTask;

    private volatile bool _disposed;
    private volatile bool _started;
    private volatile bool _micMuted;
    private volatile VoiceInputListenMode _listenMode = VoiceInputListenMode.MicOnly;
    private volatile float _inputLevel;
    private int _outputEpoch;
    private long _outputTimestamp;
    private double _outputQueuedMs;
    private double _outputPlayedMs;
    private double _outputBurstStartMs;
    private float _outputLevel;

    public FileVoiceAudioPipeline(VoiceConfig voiceConfig, LoggingService logger, string wavPath)
    {
        ArgumentNullException.ThrowIfNull(voiceConfig); // конфиг не читаем — сигнатура зеркалит Wasapi-пайплайн
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        if (string.IsNullOrWhiteSpace(wavPath))
            throw new ArgumentException($"WAV path is empty ({WavPathEnvVar} not set?)", nameof(wavPath));
        _wavPath = wavPath;
    }

    /// <summary>
    /// Опциональный путь к WAV из env <see cref="WavPathEnvVar"/>. Вызывается фабрикой
    /// аудио-пайплайна: null — продакшн-состав (Wasapi), непустое — тестовый WAV-фид.
    /// </summary>
    public static string? ResolveWavPathFromEnvironment()
    {
        var path = (Environment.GetEnvironmentVariable(WavPathEnvVar) ?? "").Trim();
        return path.Length == 0 ? null : path;
    }

    public bool IsRunning => _started;

    /// <summary>Семантика как у микрофона: кадры в транспорт не уходят (уровень при этом считается).</summary>
    public bool MicMuted
    {
        get => _micMuted;
        set
        {
            _micMuted = value;
            _logger.Info($"[FileVoicePipeline] MicMuted={value}", "Voice");
        }
    }

    /// <summary>Сохраняется для контракта; loopback-входа у файлового контура нет.</summary>
    public VoiceInputListenMode ListenMode
    {
        get => _listenMode;
        set => _listenMode = value;
    }

    /// <summary>Уровень последнего отданного кадра (0..1); в хвосте тишины — 0.</summary>
    public float CurrentInputLevel => _inputLevel;

    public float CurrentOutputLevel
    {
        get { lock (_sync) { AdvanceOutput(Stopwatch.GetTimestamp()); return _outputLevel; } }
    }

    public bool IsOutputPlaying
    {
        get { lock (_sync) { AdvanceOutput(Stopwatch.GetTimestamp()); return _outputPlayedMs < _outputQueuedMs; } }
    }

    public int CurrentResponsePlayedMs
    {
        get
        {
            lock (_sync)
            {
                AdvanceOutput(Stopwatch.GetTimestamp());
                return (int)Math.Min(int.MaxValue, _outputPlayedMs - _outputBurstStartMs);
            }
        }
    }

    public VoicePlaybackClock OutputPlaybackClock
    {
        get
        {
            lock (_sync)
            {
                AdvanceOutput(Stopwatch.GetTimestamp());
                return new(_outputEpoch, _outputPlayedMs, _outputQueuedMs, IsAvailable: _started);
            }
        }
    }

    public event Action<ReadOnlyMemory<byte>, int, VoiceAudioSource>? InputFrameReady;

    /// <summary>Локальный детектор перебивания не нужен: выход не звучит, обрыв ответа даёт серверный VAD.</summary>
    public event Action<double>? BargeInTriggered
    {
        add { }
        remove { }
    }

    /// <summary>Фид из файла работает весь Start→Stop: захват «жив», пока контур запущен.</summary>
    public bool MicCaptureActive => _started;

    /// <summary>Файловый вход не отваливается на лету — переходов нет.</summary>
    public event Action? MicCaptureActiveChanged
    {
        add { }
        remove { }
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || _started) return;
            try
            {
                _pcm16 = LoadPcm16Mono24k(_wavPath);
            }
            catch (Exception ex)
            {
                // Явный фейл: контроллер покажет диагностику/ошибку вместо молчащей сессии.
                throw new InvalidOperationException(
                    $"File voice pipeline: cannot load WAV '{_wavPath}' ({WavPathEnvVar}): {ex.Message}", ex);
            }

            var cts = new CancellationTokenSource();
            _feedCts = cts;
            ResetOutput(Stopwatch.GetTimestamp());
            _started = true;
            _feedTask = Task.Run(() => FeedLoopAsync(_pcm16, cts.Token));
            _logger.Info(
                $"[FileVoicePipeline] started: '{_wavPath}' {_pcm16.Length / 2.0 / OutputSampleRateHz:F1}s → {FrameMs}ms frames @{OutputSampleRateHz}Hz",
                "Voice");
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? feed;
        lock (_sync)
        {
            cts = _feedCts;
            feed = _feedTask;
            _feedCts = null;
            _feedTask = null;
            _started = false;
            ResetOutput(Stopwatch.GetTimestamp());
        }

        if (cts == null && feed == null) return;

        try { cts?.Cancel(); } catch { /* отмена не должна ронять стоп */ }

        if (feed != null)
        {
            try
            {
                // Синхронный контракт Stop(): ждём выхода из цикла, иначе хвостовой
                // кадр может уйти в уже отписанный транспорт следующей сессии.
                if (!feed.Wait(StopJoinTimeoutMs))
                    _logger.Warn("[FileVoicePipeline] feed loop did not stop within timeout", "Voice");
            }
            catch (AggregateException) { /* отмена внутри цикла — ожидаемое завершение */ }
            catch (Exception ex) { _logger.Debug($"[FileVoicePipeline] join: {ex.Message}", "Voice"); }
        }

        try { cts?.Dispose(); } catch { /* ignore */ }
        _inputLevel = 0f;
    }

    /// <summary>Queues playback duration without storing PCM or opening an audio device.</summary>
    public void EnqueueOutputPcm16(ReadOnlySpan<byte> pcm16Mono, int sampleRateHz)
    {
        if (sampleRateHz <= 0) return;
        var samples = VoicePcmResampler.GetOutputSampleCount(pcm16Mono.Length / 2, sampleRateHz, OutputSampleRateHz);
        if (samples <= 0) return;
        lock (_sync)
        {
            if (!_started || _disposed) return;
            var now = Stopwatch.GetTimestamp();
            AdvanceOutput(now);
            var durationMs = samples * 1000.0 / OutputSampleRateHz;
            if (_outputQueuedMs - _outputPlayedMs + durationMs > 120_000)
                ResetOutput(now);
            if (_outputPlayedMs >= _outputQueuedMs)
                _outputBurstStartMs = _outputQueuedMs;
            _outputQueuedMs += durationMs;
            _outputLevel = VoicePcmResampler.RmsPcm16(pcm16Mono);
        }
    }

    public double ClearOutputImmediate()
    {
        var started = Stopwatch.GetTimestamp();
        lock (_sync) ResetOutput(Stopwatch.GetTimestamp());
        return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    private void AdvanceOutput(long now)
    {
        if (_outputPlayedMs < _outputQueuedMs)
            _outputPlayedMs = Math.Min(_outputQueuedMs, _outputPlayedMs + Stopwatch.GetElapsedTime(_outputTimestamp, now).TotalMilliseconds);
        _outputTimestamp = now;
        if (_outputPlayedMs >= _outputQueuedMs) _outputLevel = 0;
    }

    private void ResetOutput(long now)
    {
        _outputEpoch++;
        _outputTimestamp = now;
        _outputQueuedMs = _outputPlayedMs = _outputBurstStartMs = 0;
        _outputLevel = 0;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
    }

    /// <summary>
    /// Проигрывает файл кадрами по <see cref="FrameMs"/> мс в реальном времени
    /// (коррекция дрейфа по стопвотчу), после EOF — тишина в том же темпе.
    /// </summary>
    private async Task FeedLoopAsync(byte[] pcm16, CancellationToken ct)
    {
        var frameBytes = OutputSampleRateHz * 2 * FrameMs / 1000; // 960 B @ 24 кГц PCM16 mono
        var silence = new byte[frameBytes];
        var clock = Stopwatch.StartNew();
        long emitted = 0;
        var offset = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ReadOnlyMemory<byte> frame;
                if (offset < pcm16.Length)
                {
                    var len = Math.Min(frameBytes, pcm16.Length - offset);
                    frame = pcm16.AsMemory(offset, len); // кадр — срез буфера, без копии
                    offset += len;
                }
                else
                {
                    frame = silence; // хвост «молчащего микрофона»
                }

                _inputLevel = VoicePcmResampler.RmsPcm16(frame.Span);
                if (!_micMuted)
                {
                    try { InputFrameReady?.Invoke(frame, OutputSampleRateHz, VoiceAudioSource.Microphone); }
                    catch (Exception ex) { _logger.Debug($"[FileVoicePipeline] InputFrameReady handler: {ex.Message}", "Voice"); }
                }

                emitted++;
                var dueMs = emitted * FrameMs - clock.ElapsedMilliseconds;
                if (dueMs > 0)
                    await Task.Delay((int)Math.Min(dueMs, FrameMs * 4), ct).ConfigureAwait(false);
                else if (dueMs < -FrameMs * 10)
                {
                    // Отладочная пауза: не догоняем — сбрасываем И счётчик кадров:
                    // clock.Restart() без emitted=0 делал dueMs огромным положительным
                    // навсегда — каждая итерация спала 80-мс кап, и фид шёл в 4 раза
                    // медленнее реального времени до конца сессии.
                    emitted = 0;
                    clock.Restart();
                }
            }
        }
        catch (OperationCanceledException) { /* штатный стоп */ }
        catch (Exception ex) { _logger.Error("[FileVoicePipeline] feed loop failed", ex, "Voice"); }
        finally
        {
            _inputLevel = 0f;
        }
    }

    /// <summary>WAV любого входного формата → PCM16 mono 24 кГц (NAudio: mono-mix + WDL-ресемпл).</summary>
    private static byte[] LoadPcm16Mono24k(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("WAV file not found", path);
        using var reader = new WaveFileReader(path); // не-RIFF/битый заголовок → FormatException с именем файла
        ISampleProvider sp = reader.ToSampleProvider();
        if (sp.WaveFormat.Channels > 1)
            sp = new StereoToMonoSampleProvider(sp) { LeftVolume = 0.5f, RightVolume = 0.5f };
        if (sp.WaveFormat.SampleRate != OutputSampleRateHz)
            sp = new WdlResamplingSampleProvider(sp, OutputSampleRateHz);

        var ms = new MemoryStream();
        var buf = new float[OutputSampleRateHz];
        int read;
        while ((read = sp.Read(buf, 0, buf.Length)) > 0)
            for (var i = 0; i < read; i++)
            {
                var v = (short)Math.Clamp(buf[i] * 32767f, short.MinValue, short.MaxValue);
                ms.WriteByte((byte)(v & 0xFF));
                ms.WriteByte((byte)((v >> 8) & 0xFF));
            }
        var pcm = ms.ToArray();
        if (pcm.Length == 0)
            throw new InvalidDataException($"WAV '{path}' decodes to zero PCM samples");
        return pcm;
    }
}
