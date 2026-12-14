using System.Buffers;
using System.Diagnostics;
using BrainstormBuddy.Audio;
using BrainstormBuddy.Config;
using BrainstormBuddy.Services;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace BrainstormBuddy.Voice.Audio;

/// <summary>
/// <see cref="IVoiceAudioPipeline"/> на NAudio/WASAPI — фулл-дуплекс контур Omni (ТЗ §4.5).
/// Вход: микрофон (WaveInEvent PCM16 или WasapiCapture float32 при включённом
/// Voice Capture DSP) + опционально системный loopback через
/// <see cref="VoiceLoopbackGate"/>. Все входные кадры сводятся к PCM16 mono
/// <see cref="OutputSampleRateHz"/> Гц и, склеенные в пачки по InputSendFrameMs,
/// уходят в <see cref="InputFrameReady"/>.
/// Выход: <see cref="BufferedWaveProvider"/> → <see cref="WaveOutEvent"/>
/// (желаемая задержка ~40 мс; фолбэк <see cref="WasapiOut"/> shared 40 мс).
/// <see cref="ClearOutputImmediate"/> мгновенно чистит выходной буфер —
/// вызывается из Barge-In ещё до отправки stop на сервер. Детект перебивания —
/// <see cref="VoiceBargeInDetector"/> (двухступенчатый VAD на мик-входе).
/// </summary>
public sealed class WasapiVoiceAudioPipeline : IVoiceAudioPipeline
{
    /// <summary>Единый формат контура: PCM16 mono 24000 Гц (OpenAI Realtime, унифицировано для Gemini 24k-out).</summary>
    public const int OutputSampleRateHz = VoicePcmResampler.OmniOutputRateHz;

    private const int MicBufferMs = 20;          // кадры захвата ~20 мс — в темп fast-onset Barge-In
    private const int InputSendFrameMs = 100;    // нормированный append-кадр на вход провайдера (~10 msg/s на источник)
    private const int OutputBufferSeconds = 120; // запас под быстрый burst локального TTS (120с×48КБ ≈ 5.7 МБ; чистится сразу на Barge-In)
    private const int PlaybackLatencyMs = 40;    // задержка WasapiOut-фолбэка (WaveOut: см. ниже)
    private const int WaveOutLatencyMs = 80;     // WaveOut: 3 буфера по ~26 мс — запас против underrun-треска;
    private const int WaveOutBufferCount = 3;    //  остаточный хвост после ClearOutputImmediate < 80 мс
    private const int MeterTickMs = 15;          // период тика уровней/состояния вывода
    private const int StopTaskTimeoutMs = 2000;  // дедлайн стопа capture-объектов (не вешаем UI)

    // Целевой размер append-кадра на провайдера: capture-колбэки идут в темпе
    // движка (мик ~20 мс; WasapiLoopbackCapture — по событию ~10 мс), и кадр-в-
    // кадр каждый колбэк становился отдельным input_audio_buffer.append: встречный
    // режим давал ~100–150 audio-сообщений/с — шлюз резал сессию rate limit'ом за
    // 2–3 секунды. Склейка в 100 мс без потерь (сервер сшивает append'и в один
    // буфер) держит темп ≤ ~20 msg/s на оба источника. Отдельный коалесер на
    // источник — метка VoiceAudioSource и порядок внутри источника сохраняются.
    private readonly VoiceInputFrameCoalescer _micSendCoalescer =
        new(OutputSampleRateHz * 2 / 1000 * InputSendFrameMs);
    private readonly VoiceInputFrameCoalescer _loopbackSendCoalescer =
        new(OutputSampleRateHz * 2 / 1000 * InputSendFrameMs);
    // Сумматор mic+loopback в ОДИН кадр за такт микрофона (cloud realtime имеет
    // единый input_audio_buffer: два независимых потока append'ов чередовались и
    // удваивали шкалу — речь резалась каждые 100 мс, сервер галлюцинировал).
    // Используется только для realtime-режима: у local-cascade источники —
    // разные STT-линии с отдельными VAD/метками спикеров, там потоки НЕ мешаем.
    private readonly VoicePcmMixer _inputMixer = new();

    private readonly VoiceConfig _voiceConfig;
    private readonly AudioConfig _audioConfig;
    private readonly LoggingService _logger;

    private readonly VoiceLoopbackGate _loopbackGate;
    private readonly VoiceBargeInDetector _bargeIn;

    private readonly object _captureLock = new();     // старт/стоп/диспоуз capture-объектов
    private readonly object _outputStateSync = new(); // enqueuedBytes — точный played-ms
    private readonly object _disposeLock = new();     // Dispose ждёт in-flight Stop

    private volatile WaveInEvent? _waveIn;
    private volatile WasapiCapture? _wasapiMic;
    private MMDevice? _micDevice;                   // владеем, пока жив wasapiMic
    private volatile WasapiLoopbackCapture? _loopback;

    private volatile BufferedWaveProvider? _outputBuffer;
    private volatile IWavePlayer? _player;

    private volatile bool _disposed;
    private volatile bool _started;
    private volatile bool _micMuted;
    private volatile VoiceInputListenMode _listenMode = VoiceInputListenMode.MicOnly;
    private volatile float _inputLevel;
    private volatile float _outputLevel;
    private volatile bool _isOutputPlaying;

    private double _enqueuedBytesTotal;             // под _outputStateSync; байты текущего ответа
    private long _captionEnqueuedBytes;             // same lock; monotonic until output is discarded
    private int _captionEpoch;                      // also bumps on overflow, without changing native enqueue semantics
    private int _outputEpoch;                       // под _outputStateSync; clear/stop/новый буфер → ++
    private volatile int _unsupportedFormatLogged;  // одноразовый warn о неизвестном формате захвата
    private int _oddChunkWarned;                    // одноразовый warn о битом (нечётном) PCM-чанке
    private long _lastOverflowWarnTicks;            // rate-limit warn о переполнении выходного буфера

    private System.Threading.Timer? _meterTimer;


    public WasapiVoiceAudioPipeline(VoiceConfig voiceConfig, LoggingService logger, AudioConfig? audioConfig = null)
    {
        _voiceConfig = voiceConfig ?? throw new ArgumentNullException(nameof(voiceConfig));
        _audioConfig = audioConfig ?? new AudioConfig();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _loopbackGate = new VoiceLoopbackGate
        {
            Enabled = _voiceConfig.LoopbackGateEnabled,
            TailMs = _voiceConfig.LoopbackGateTailMs
        };
        _bargeIn = new VoiceBargeInDetector
        {
            Enabled = _voiceConfig.BargeInEnabled,
            RmsThreshold = _voiceConfig.BargeInRmsThreshold,
            MinSpeechMs = _voiceConfig.BargeInMinSpeechMs
        };
        _bargeIn.Triggered += OnBargeIn;
        _listenMode = string.Equals(_voiceConfig.ListenMode, "mic_and_loopback", StringComparison.OrdinalIgnoreCase)
            ? VoiceInputListenMode.MicAndMeetingAudio
            : VoiceInputListenMode.MicOnly;
    }

    public bool IsRunning => _started;

    public bool MicMuted
    {
        get => _micMuted;
        set
        {
            if (_micMuted == value) return;
            _micMuted = value;
            // Переход mute↔unmute меняет роль loopback (mix vs отдельный поток):
            // гасим его накопители — протухший звук паузы не должен всплыть
            // внутри следующего mic-кадра или отдельным хвостом.
            _inputMixer.Reset();
            _loopbackSendCoalescer.Reset();
            _logger.Info($"[VoicePipeline] MicMuted={value}", "Voice");
        }
    }

    public VoiceInputListenMode ListenMode
    {
        get => _listenMode;
        set
        {
            var prev = _listenMode;
            if (prev == value) return;
            _listenMode = value;
            _inputMixer.Reset();
            _loopbackSendCoalescer.Reset();
            _logger.Info($"[VoicePipeline] ListenMode={value}", "Voice");
            // Переключение на лету: раньше loopback стартовал только из Start() —
            // тумблер в живой сессии молча ничего не менял до следующего входа.
            if (value == VoiceInputListenMode.MicAndMeetingAudio && _started && _loopback == null)
                TryStartLoopback(requireStarted: true);
        }
    }

    /// <summary>Сглаженный входной уровень (микрофон и пропущенный гейтом loopback), 0..1.</summary>
    public float CurrentInputLevel => _inputLevel;

    /// <summary>Сглаженный уровень воспроизводимого выхода Omni, 0..1.</summary>
    public float CurrentOutputLevel => _outputLevel;

    public bool IsOutputPlaying => _isOutputPlaying;
    public long? BufferedOutputBytes => _outputBuffer?.BufferedBytes;

    /// <summary>Микрофонный захват жив: контур стартовал и держит устройство
    /// (WaveIn или WASAPI+DSP). false — старт не удался либо захват отвалился
    /// посреди сессии; контроллер тогда не вправе гасить дубли основного
    /// mic-канала (речь юзера сессией не слышна).</summary>
    public bool MicCaptureActive => _started && (_waveIn != null || _wasapiMic != null);

    /// <summary>Микрофонный захват потерян/восстановлен на лету — см. контракт.</summary>
    public event Action? MicCaptureActiveChanged;

    /// <summary>
    /// Сколько миллисекунд текущего ответа Omni реально ушло в железо:
    /// enqueued − buffered; отброшенный клиром хвост в сыгранное не засчитывается.
    /// </summary>
    public int CurrentResponsePlayedMs
    {
        get
        {
            lock (_outputStateSync)
            {
                var buffered = _outputBuffer?.BufferedBytes ?? 0;
                var playedMs = (_enqueuedBytesTotal - buffered) / (OutputSampleRateHz * 2.0 / 1000.0);
                return (int)Math.Max(0, Math.Min(playedMs, int.MaxValue));
            }
        }
    }

    public VoicePlaybackClock OutputPlaybackClock
    {
        get
        {
            lock (_outputStateSync)
            {
                if (_outputBuffer is not { } buffer || _player == null) return default;
                const double bytesPerMs = OutputSampleRateHz * 2.0 / 1000.0;
                return new(_captionEpoch, Math.Max(0, _captionEnqueuedBytes - buffer.BufferedBytes) / bytesPerMs,
                    _captionEnqueuedBytes / bytesPerMs, IsAvailable: true);
            }
        }
    }

    /// <summary>Передано на вход Omni кадр PCM16 mono 24000 Гц + источник.</summary>
    public event Action<ReadOnlyMemory<byte>, int, VoiceAudioSource>? InputFrameReady;

    /// <summary>Пользователь перебил Omni; аргумент — мс от начала его речи до локальной тишины.</summary>
    public event Action<double>? BargeInTriggered;

    /// <summary>Публичный детектор — владение у пайплайна; для юнит-тестов/телеметрии.</summary>
    public VoiceBargeInDetector BargeInDetector => _bargeIn;

    /// <summary>Публичный loopback-гейт — владение у пайплайна; для юнит-тестов/телеметрии.</summary>
    public VoiceLoopbackGate LoopbackGate => _loopbackGate;

    public void Start()
    {
        if (_disposed || _started) return;
        try
        {
            StartOutput();
            TryStartMicrophone();
            if (_listenMode == VoiceInputListenMode.MicAndMeetingAudio)
                TryStartLoopback();
            _meterTimer = new System.Threading.Timer(MeterTick, null, MeterTickMs, MeterTickMs);
            _started = true;
            // Dispose() мог пробежать между проверкой выше и этой строкой:
            // тогда фон-Stop() из Dispose ещё не видел присвоенные поля/таймер,
            // а сами мы бы вернулись «запущенными». Перепроверка — Stop()
            // соберёт всё, что успело назначиться.
            if (_disposed) { Stop(); return; }
            _logger.Info(
                $"[VoicePipeline] started: mic={(_wasapiMic != null ? "wasapi(dsp)" : _waveIn != null ? "wavein" : "none")}, " +
                $"loopback={_loopback != null}, player={_player?.GetType().Name ?? "none"}",
                "Voice");
        }
        catch (Exception ex)
        {
            _logger.Error("[VoicePipeline] start failed", ex, "Voice");
            Stop();
            throw;
        }
    }

    public void Stop()
    {
        WaveInEvent? waveIn;
        WasapiCapture? wasapiMic;
        MMDevice? micDevice;
        WasapiLoopbackCapture? loopback;
        IWavePlayer? player;
        lock (_captureLock)
        {
            // Полный набор живых полей (вкл. выходной буфер/таймер): полу-
            // проваленный Start() без этого пропускал Stop — выходной буфер
            // и MMDevice устройства оставались висеть до GC.
            if (!_started && _waveIn == null && _wasapiMic == null && _micDevice == null
                && _loopback == null && _player == null && _outputBuffer == null && _meterTimer == null)
                return;
            _started = false;

            // Снимаем ссылки и гасим поля АТОМАРНО: раньше фон-таск брал поля
            // под тем же локом, но фореграунд уже мог их занулить — живой захват
            // утекал без Stop/Dispose до GC и держал устройство после restart.
            waveIn = _waveIn;
            wasapiMic = _wasapiMic;
            micDevice = _micDevice;
            loopback = _loopback;
            player = _player;

            if (waveIn != null)
            {
                waveIn.DataAvailable -= OnMicData;
                waveIn.RecordingStopped -= OnRecordingStopped;
            }
            if (wasapiMic != null)
            {
                wasapiMic.DataAvailable -= OnMicData;
                wasapiMic.RecordingStopped -= OnRecordingStopped;
            }
            if (loopback != null)
            {
                loopback.DataAvailable -= OnLoopbackData;
                loopback.RecordingStopped -= OnRecordingStopped;
            }

            _waveIn = null;
            _wasapiMic = null;
            _micDevice = null;
            _loopback = null;
            _player = null;
        }

        try { _meterTimer?.Dispose(); } catch { /* диспоуз таймера безопасен */ }
        _meterTimer = null;

        BufferedWaveProvider? outputBuffer;
        lock (_outputStateSync)
        {
            _outputEpoch++;
            outputBuffer = _outputBuffer;
            _outputBuffer = null;
            _enqueuedBytesTotal = 0;
            _captionEnqueuedBytes = 0;
            _captionEpoch++;
        }

        // Блокирующая часть — фоном с дедлайном: StopRecording ждёт capture-нитку,
        // на битом драйвере это могло бы повесить вызывающий поток.
        var stopTask = Task.Run(() =>
        {
            try { waveIn?.StopRecording(); } catch { }
            try { waveIn?.Dispose(); } catch { }
            try { wasapiMic?.StopRecording(); } catch { }
            try { wasapiMic?.Dispose(); } catch { }
            try { micDevice?.Dispose(); } catch { }
            try { loopback?.StopRecording(); } catch { }
            try { loopback?.Dispose(); } catch { }
            try { player?.Stop(); } catch { }
            try { player?.Dispose(); } catch { }
            try { outputBuffer?.ClearBuffer(); } catch { }
        });
        try
        {
            if (!stopTask.Wait(StopTaskTimeoutMs))
                _logger.Warn("[VoicePipeline] capture stop не завершился за 2с — объекты диспоузятся фоном", "Voice");
        }
        catch (Exception ex)
        {
            _logger.Warn($"[VoicePipeline] stop task failed: {ex.Message}", "Voice");
        }

        _inputLevel = 0f;
        _outputLevel = 0f;
        SetOutputPlaying(false);
        // До-стопный хвост коалесеров не должен «отпечататься» в начале
        // следующего Start() — Restart-in-place легален (hot swap модели).
        _micSendCoalescer.Reset();
        _loopbackSendCoalescer.Reset();
        _inputMixer.Reset();
        _logger.Info("[VoicePipeline] stopped", "Voice");
    }

    /// <summary>
    /// Кладёт кусок озвучки Omni (PCM16 mono, sampleRateHz — обычно 24000) в выходной
    /// буфер. Другой sample-rate ресемплится на лету. Потокобезопасно с треда сети.
    /// </summary>
    public void EnqueueOutputPcm16(ReadOnlySpan<byte> pcm16Mono, int sampleRateHz)
    {
        if (_disposed || !_started || sampleRateHz <= 0) return;
        var buffer = _outputBuffer;
        if (buffer == null) return;
        // Нечётная длина = битый источник: лишний байт сдвинул бы выравнивание
        // сэмплов и превратил ВЕСЬ дальнейший поток в «радиопомехи». Хвостовой
        // байт режем (warn один раз на жизнь пайплайна, без спама).
        if ((pcm16Mono.Length & 1) != 0)
        {
            if (Interlocked.Exchange(ref _oddChunkWarned, 1) == 0)
                _logger.Warn($"[VoicePipeline] odd PCM16 chunk ({pcm16Mono.Length}B) — хвостовой байт отрезан", "Voice");
            pcm16Mono = pcm16Mono[..^1];
            if (pcm16Mono.IsEmpty) return;
        }
        // Эпоха ДО конвертации: чанк, материализованный до ClearOutputImmediate/Stop,
        // не должен попасть в буфер после него (иначе старый PCM доигрывает поверх ответа).
        int epoch;
        lock (_outputStateSync) { epoch = _outputEpoch; }

        byte[] pooled;
        int dataLen;
        if (sampleRateHz == OutputSampleRateHz)
        {
            pooled = ArrayPool<byte>.Shared.Rent(Math.Max(2, pcm16Mono.Length));
            pcm16Mono.CopyTo(pooled);
            dataLen = pcm16Mono.Length;
        }
        else
        {
            var outBytes = VoicePcmResampler.GetOutputByteCount(pcm16Mono.Length, sampleRateHz, 1, OutputSampleRateHz);
            pooled = ArrayPool<byte>.Shared.Rent(Math.Max(2, outBytes));
            int written;
            try
            {
                written = VoicePcmResampler.Pcm16ToPcm16Mono(pcm16Mono, sampleRateHz, 1, OutputSampleRateHz, pooled);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(pooled);
                throw;
            }
            dataLen = written;
            if (dataLen <= 0)
            {
                ArrayPool<byte>.Shared.Return(pooled);
                return;
            }
        }

        try
        {
            var rms = VoicePcmResampler.RmsPcm16(pooled.AsSpan(0, dataLen));
            var committed = false;
            lock (_outputStateSync)
            {
                // Коммит только если буфер и эпоха не сменились — иначе чанк «протух».
                if (epoch == _outputEpoch && ReferenceEquals(_outputBuffer, buffer))
                {
                    // Backpressure: буфер 120с, DiscardOnBufferOverflow молча режет
                    // КАЖДЫЙ новый чанк (ответ обрублен, буфер стоит полный). Живому
                    // голосу актуальнее свежего: сбрасываем протухшее и играем чанк.
                    var capacity = buffer.BufferLength;
                    if (capacity > 0 && buffer.BufferedBytes + dataLen > capacity)
                    {
                        var droppedMs = buffer.BufferedBytes / (OutputSampleRateHz * 2.0 / 1000.0);
                        _enqueuedBytesTotal = Math.Max(0, _enqueuedBytesTotal - buffer.BufferedBytes);
                        buffer.ClearBuffer();
                        _captionEpoch++;
                        _captionEnqueuedBytes = 0;
                        var now = Environment.TickCount64;
                        if (now - _lastOverflowWarnTicks > 5000)
                        {
                            _lastOverflowWarnTicks = now;
                            _logger.Warn($"[VoicePipeline] output overflow — dropped {droppedMs:F0}ms stale audio", "Voice");
                        }
                    }
                    // Естественный конец ответа (буфер доигран до нуля): played
                    // начинает отсчёт заново — суммарный счётчик через ответы
                    // давал played=26..75с на секундных ответах и ломал truncate.
                    if (buffer.BufferedBytes == 0)
                        _enqueuedBytesTotal = 0;
                    buffer.AddSamples(pooled, 0, dataLen);
                    _enqueuedBytesTotal += dataLen;
                    _captionEnqueuedBytes += dataLen;
                    committed = true;
                    // Уровень двигаем только у принятого чанка: дропнутый чанк
                    // умирающей сессии не должен «застревать» в индикаторе выхода.
                    var prev = _outputLevel;
                    _outputLevel = rms > prev ? prev + (rms - prev) * 0.4f : prev + (rms - prev) * 0.12f;
                }
            }
            if (committed && !_isOutputPlaying) SetOutputPlaying(true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pooled);
        }
    }

    /// <summary>
    /// Мгновенная локальная тишина: чистит выходной буфер до отправки stop на сервер.
    /// Возвращает замеренную задержку операции, мс.
    /// </summary>
    public double ClearOutputImmediate()
    {
        var sw = Stopwatch.StartNew();
        lock (_outputStateSync)
        {
            var buffer = _outputBuffer;
            _outputEpoch++; // инвалидируем in-flight Enqueue-чанки дорвавшейся до клира эпохи
            if (buffer != null)
            {
                // Отброшенный хвост НЕ считается сыгранным — playedMs = реально ушедшее в железо.
                _enqueuedBytesTotal = Math.Max(0, _enqueuedBytesTotal - buffer.BufferedBytes);
                buffer.ClearBuffer();
            }
            // Точка отсчёта played: клир = конец отыгранного ответа — зануляем
            // накопитель, чтобы следующий ответ отсчитывал сыгранное от нуля,
            // а не продолжал сумму по сессии (регресс: played=26..75с на
            // коротких ответах -> truncate улетал дальше реального хвоста).
            _enqueuedBytesTotal = 0;
            _captionEnqueuedBytes = 0;
            _captionEpoch++;
        }
        _outputLevel = 0f;
        SetOutputPlaying(false);
        sw.Stop();
        return sw.Elapsed.TotalMilliseconds;
    }

    // ====== входной тракт ======

    private void TryStartMicrophone()
    {
        if (_voiceConfig.VoiceCaptureDspEnabled)
        {
            if (TryStartWasapiMic()) return;
            _logger.Warn("[VoicePipeline] DSP-захват недоступен — фолбэк на WaveInEvent", "Voice");
        }
        TryStartWaveIn(OutputSampleRateHz);
    }

    private void TryStartWaveIn(int rate)
    {
        try
        {
            var micIndex = ResolveWaveInDeviceIndex();
            var waveIn = new WaveInEvent
            {
                DeviceNumber = micIndex,
                BufferMilliseconds = MicBufferMs,
                NumberOfBuffers = 3,
                WaveFormat = new WaveFormat(rate, 16, 1)
            };
            waveIn.DataAvailable += OnMicData;
            waveIn.RecordingStopped += OnRecordingStopped;
            lock (_captureLock)
            {
                if (_disposed || _waveIn != null) { waveIn.Dispose(); return; }
                _waveIn = waveIn;
                // Под локом: раньше старт шёл вне его — Stop() успевал снять и
                // обнулить ссылку между присвоением и StartRecording, и живой
                // захват оставался вне полей без Stop/Dispose.
                waveIn.StartRecording();
            }
            _logger.Info($"[VoicePipeline] mic via WaveIn #{micIndex} @ {rate} Hz/16bit/mono", "Voice");
        }
        catch (Exception ex)
        {
            // Упавший StartRecording оставлял в _waveIn мёртвый инстанс —
            // фолбэк на 48000 заходил в lock, видел «занято» и молча диспоузил
            // рабочее устройство: микрофон умирал без единой ошибки. Чистим
            // именно ТОТ инстанс, который присвоили на этой попытке.
            lock (_captureLock)
            {
                if (_waveIn != null)
                {
                    try { _waveIn.Dispose(); } catch { /* уже мёртв */ }
                    _waveIn = null;
                }
            }
            if (rate != 48000)
            {
                _logger.Warn($"[VoicePipeline] mic {rate} Hz не поддержан ({ex.Message}) — пробую 48000", "Voice");
                TryStartWaveIn(48000);
                return;
            }
            _logger.Error("[VoicePipeline] mic start failed — голосовой вход недоступен", ex, "Voice");
        }
    }


    private bool TryStartWasapiMic()
    {
        WasapiCapture? capture = null;
        MMDevice? device = null;
        try
        {
            var micDeviceId = !string.IsNullOrWhiteSpace(_voiceConfig.MicDeviceId)
                ? _voiceConfig.MicDeviceId
                : _audioConfig.MicDeviceId;
            device = VoiceCaptureDspHelper.ResolveMicDevice(micDeviceId, _logger)
                ?? VoiceCaptureDspHelper.GetDefaultCaptureDevice(_logger);
            if (device == null) return false;
            VoiceCaptureDspHelper.TryEnableCommunicationsCategory(device, _logger);
            capture = new WasapiCapture(device);
            capture.DataAvailable += OnMicData;
            capture.RecordingStopped += OnRecordingStopped;
            lock (_captureLock)
            {
                if (_disposed || _wasapiMic != null)
                {
                    capture.Dispose(); capture = null;
                    device.Dispose(); device = null;
                    return _wasapiMic != null;
                }
                _wasapiMic = capture;
                _micDevice = device;
                // Под локом — та же гонка, что и в TryStartWaveIn: старт после
                // Stop() давал неотслеживаемый живой захват.
                capture.StartRecording();
            }
            _logger.Info($"[VoicePipeline] mic via WASAPI+DSP '{device.FriendlyName}'", "Voice");
            // Владение перешло полям — локалы не трогаем в catch ниже.
            capture = null;
            device = null;
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn($"[VoicePipeline] WASAPI mic init failed ({ex.Message})", "Voice");
            // Ранний бросок (ResolveMicDevice/WasapiCapture-ctor) раньше оставлял
            // MMDevice/захват осиротевшими — устройство оставалось захваченным
            // до GC и следующий старт микрофона получал «занято». Диспоузим и
            // поля (успели присвоиться), и локалы (ещё не дошли до присвоения).
            lock (_captureLock)
            {
                if (_wasapiMic != null) { try { _wasapiMic.Dispose(); } catch { } _wasapiMic = null; }
                if (_micDevice != null) { try { _micDevice.Dispose(); } catch { } _micDevice = null; }
            }
            try { capture?.Dispose(); } catch { }
            try { device?.Dispose(); } catch { }
            return false;
        }
    }

    private int ResolveWaveInDeviceIndex()
    {
        var preferred = !string.IsNullOrWhiteSpace(_voiceConfig.MicDeviceId)
            ? _voiceConfig.MicDeviceId
            : _audioConfig.MicDeviceId;
        if (string.IsNullOrWhiteSpace(preferred)) return 0;

        // GUID эндпойнта MMDevice — сопоставляем с WaveIn по FriendlyName.
        var mmDevice = VoiceCaptureDspHelper.ResolveMicDevice(preferred, _logger);
        string? friendly = null;
        if (mmDevice != null)
        {
            try { friendly = mmDevice.FriendlyName; } catch { /* имя недоступно — сравним по id */ }
            mmDevice.Dispose();
        }
        var needle = friendly ?? preferred;
        for (var i = 0; i < WaveInEvent.DeviceCount; i++)
        {
            try
            {
                var caps = WaveInEvent.GetCapabilities(i);
                if (caps.ProductName.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                    needle.Contains(caps.ProductName, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            catch { /* битый драйвер одного устройства не валит весь перебор */ }
        }
        _logger.Warn($"[VoicePipeline] mic '{preferred}' не найден среди WaveIn — беру дефолт #0", "Voice");
        return 0;
    }

    private void TryStartLoopback(bool requireStarted = false)
    {
        try
        {
            var loopback = CreateLoopbackCapture();
            loopback.DataAvailable += OnLoopbackData;
            loopback.RecordingStopped += OnRecordingStopped;
            lock (_captureLock)
            {
                // _loopback != null тоже ранний выход: повторный старт
                // (ListenMode-тумблер на лету) перезатирал поле без Dispose —
                // старый захват продолжал работать до GC и утекал устройство.
                // requireStarted — перепроверка под локом: Stop() между проверкой
                // в сеттере и этим местом стартовал бы loopback уже мёртвой
                // сессии (захват вне полей до следующего Start — утечка).
                if (_disposed || _loopback != null || (requireStarted && !_started))
                {
                    loopback.Dispose();
                    return;
                }
                _loopback = loopback;
                // Под локом: старт после Stop() давал неотслеживаемый живой захват.
                loopback.StartRecording();
            }
            _logger.Info("[VoicePipeline] loopback захват активен (гейт включён)", "Voice");
        }
        catch (Exception ex)
        {
            // Упавший StartRecording оставлял в _loopback мёртвый инстанс:
            // ListenMode-переключение потом видело «занято» и не могло
            // перезапустить loopback до следующей сессии.
            lock (_captureLock)
            {
                if (_loopback != null)
                {
                    try { _loopback.Dispose(); } catch { /* уже мёртв */ }
                    _loopback = null;
                }
            }
            _logger.Error("[VoicePipeline] loopback start failed — идём только по микрофону", ex, "Voice");
        }
    }

    private WasapiLoopbackCapture CreateLoopbackCapture()
    {
        var preferred = _audioConfig.LoopbackDeviceId;
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            var device = VoiceCaptureDspHelper.ResolveMicDevice(preferred, _logger);
            if (device is { DataFlow: DataFlow.Render })
            {
                try
                {
                    return new WasapiLoopbackCapture(device);
                }
                catch
                {
                    // ctor бросил — захват не взял владение, device остаётся нашим.
                    try { device.Dispose(); } catch { }
                    throw;
                }
            }
            device?.Dispose();
            _logger.Warn($"[VoicePipeline] loopback-устройство '{preferred}' недоступно — дефолтный render", "Voice");
        }
        return new WasapiLoopbackCapture();
    }

    private void OnMicData(object? sender, WaveInEventArgs e)
    {
        if (_disposed || !_started) return;
        // Поля читаем ОДИН раз в локалы: Stop() зануляет их под _captureLock
        // параллельно колбеку — двойное чтение ловило NRE/чужой формат.
        var waveIn = _waveIn;
        var wasapiMic = _wasapiMic;
        WaveFormat? format;
        if (ReferenceEquals(sender, waveIn) && waveIn != null) format = waveIn.WaveFormat;
        else if (ReferenceEquals(sender, wasapiMic) && wasapiMic != null) format = wasapiMic.WaveFormat;
        else return;
        try
        {
            var pcm16 = DecodeCaptureFrameToPcm16(e.Buffer, e.BytesRecorded, format, "mic");
            if (pcm16.Length == 0) return;
            ProcessMicFrame(pcm16);
        }
        catch (Exception ex)
        {
            _logger.Error("[VoicePipeline] mic data callback failed", ex, "Voice");
        }
    }

    /// <summary>
    /// WASAPI shared-mode отдаёт <see cref="WaveFormatExtensible"/>: голый
    /// <see cref="WaveFormat.Encoding"/> там Extensible — старая диспетчеризация молча
    /// роняла ВСЕ mic-кадры на DSP-пути, а loopback декодился как float32 безусловно
    /// (PCM-субформат давал «радио-шум»). Нормализуем субформат до диспетчеризации.
    /// </summary>
    private byte[] DecodeCaptureFrameToPcm16(byte[] buffer, int bytesRecorded, WaveFormat? format, string channel)
    {
        if (format == null || bytesRecorded <= 0) return Array.Empty<byte>();
        if (format is WaveFormatExtensible extensible)
        {
            try { format = extensible.ToStandardWaveFormat(); }
            catch (Exception ex)
            {
                LogUnsupportedCaptureFormatOnce(channel, format, ex);
                return Array.Empty<byte>();
            }
        }

        var raw = buffer.AsSpan(0, bytesRecorded);
        if (format.Encoding == WaveFormatEncoding.IeeeFloat)
            return VoicePcmResampler.Float32ToPcm16Mono(raw, format.SampleRate, format.Channels, OutputSampleRateHz);
        if (format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 16)
            return VoicePcmResampler.Pcm16ToPcm16Mono(raw, format.SampleRate, format.Channels, OutputSampleRateHz);

        LogUnsupportedCaptureFormatOnce(channel, format, null);
        return Array.Empty<byte>();
    }

    private void LogUnsupportedCaptureFormatOnce(string channel, WaveFormat format, Exception? ex)
    {
        if (Interlocked.Exchange(ref _unsupportedFormatLogged, 1) != 0) return;
        var desc = $"{channel}: {format.Encoding} {format.SampleRate}Hz/{format.BitsPerSample}bit/{format.Channels}ch";
        if (ex != null)
            _logger.Warn($"[VoicePipeline] неподдерживаемый формат захвата {desc} ({ex.Message}) — кадры пропускаются", "Voice");
        else
            _logger.Warn($"[VoicePipeline] неподдерживаемый формат захвата {desc} — кадры пропускаются", "Voice");
    }

    private void ProcessMicFrame(byte[] pcm16)
    {
        var now = Environment.TickCount64;
        var rms = VoicePcmResampler.RmsPcm16(pcm16);
        var prev = _inputLevel;
        _inputLevel = rms > prev ? prev + (rms - prev) * 0.4f : prev + (rms - prev) * 0.12f;

        if (_micMuted)
        {
            // «мик выкл»: уровень ведём, но речь в модель не уходит (раньше
            // утекала!); хвост коалесера гасим — до-mute звук не должен
            // отпечататься первым кадром после unmute.
            _micSendCoalescer.Reset();
            return;
        }

        _bargeIn.EvaluatePcm16Frame(pcm16, OutputSampleRateHz, now, _outputLevel);
        if (_micSendCoalescer.Append(pcm16) is not { } chunk) return;

        if (MixLoopbackActive())
        {
            // ОДИН кадр за такт микрофона: loopback подмешан в mic-чанк —
            // два отдельных потока append'ов удваивали шкалу и резали речь
            // каждые 100 мс (cloud realtime кладёт всё в единый
            // input_audio_buffer; у local-cascade свои STT-линии — см. ниже).
            if (_loopbackSendCoalescer.Flush() is { } lbTail)
                _inputMixer.PushLoopback(lbTail); // до-переходный остаток standalone-пути
            InputFrameReady?.Invoke(_inputMixer.MixMicFrame(chunk), OutputSampleRateHz, VoiceAudioSource.Microphone);
        }
        else
        {
            InputFrameReady?.Invoke(chunk, OutputSampleRateHz, VoiceAudioSource.Microphone);
        }
    }

    /// <summary>
    /// Смешивать loopback в mic-кадр сейчас: режим «мик + звук встречи», мик
    /// жив и не замьючен, и транспорт — realtime с единым входным буфером.
    /// Local-cascade («local-cascade») получает источники раздельно — у него по
    /// каждому своя STT-линия и метка спикера, сведение испортило бы атрибуцию.
    /// </summary>
    private bool MixLoopbackActive()
        => _listenMode == VoiceInputListenMode.MicAndMeetingAudio
           && !_micMuted
           && MicCaptureActive
           && !string.Equals(_voiceConfig.TransportMode, "local-cascade", StringComparison.OrdinalIgnoreCase);

    private void OnLoopbackData(object? sender, WaveInEventArgs e)
    {
        if (_disposed || !_started) return;
        var loopback = _loopback;
        if (!ReferenceEquals(sender, loopback) || loopback == null) return;
        try
        {
            if (_listenMode != VoiceInputListenMode.MicAndMeetingAudio)
            {
                _loopbackSendCoalescer.Reset();
                _inputMixer.Reset();
                return;
            }
            var now = Environment.TickCount64;
            if (!_loopbackGate.ShouldAllowFrame(VoiceAudioSource.SystemLoopback, now))
            {
                // До закрытия gate сюда уже могли попасть до ~100 мс настоящего
                // loopback-звука. Это валидный вход предыдущего окна, сохраняем
                // хвост: в mixer-режиме он уйдёт внутрь следующего mic-кадра,
                // в раздельном — отдельным чанком.
                if (_loopbackSendCoalescer.Flush() is { } tail)
                {
                    if (MixLoopbackActive())
                        _inputMixer.PushLoopback(tail);
                    else
                        InputFrameReady?.Invoke(tail, OutputSampleRateHz, VoiceAudioSource.SystemLoopback);
                }
                return;
            }

            var pcm16 = DecodeCaptureFrameToPcm16(e.Buffer, e.BytesRecorded, loopback.WaveFormat, "loopback");
            if (pcm16.Length == 0) return;
            var rms = VoicePcmResampler.RmsPcm16(pcm16);
            var prev = _inputLevel;
            _inputLevel = rms > prev ? prev + (rms - prev) * 0.4f : prev + (rms - prev) * 0.12f;

            if (MixLoopbackActive())
            {
                // Loopback — только накопитель микшера; своих кадров наружу
                // у активного микрофона у него НЕТ (иначе снова чередование).
                _inputMixer.PushLoopback(pcm16);
                return;
            }

            // Раздельный путь: мик замьючен/потерян либо транспорт — каскад.
            // Микшеру этот звук не нужен — очередь гасим, чтобы не всплыла
            // протухшая копия при возврате в mix-режим.
            _inputMixer.Reset();
            if (_loopbackSendCoalescer.Append(pcm16) is { } chunk)
                InputFrameReady?.Invoke(chunk, OutputSampleRateHz, VoiceAudioSource.SystemLoopback);
        }
        catch (Exception ex)
        {
            _logger.Error("[VoicePipeline] loopback data callback failed", ex, "Voice");
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
            _logger.Error("[VoicePipeline] capture stopped with error", e.Exception, "Voice");

        // Устройство умерло посреди сессии (отключение/драйвер): ссылка оставалась
        // в поле, и «занято» навсегда блокировало пересоздание — после такого
        // отвала loopback/мик молчал до перезапуска сессии. Снимаем ТОЛЬКО sender'а
        // и диспоузим мёртвый объект; следующий тумблер/restart поднимет новый.
        // micLost — флаг уведомления: потерю микрофона контроллер обязан отразить
        // в границе «сессия слышит» (дедуп основного mic-канала снимается — речь
        // юзера сессией уже не слышна).
        var micLost = false;
        lock (_captureLock)
        {
            if (ReferenceEquals(sender, _loopback))
            {
                try { _loopback?.Dispose(); } catch { /* уже мёртв */ }
                _loopback = null;
            }
            if (ReferenceEquals(sender, _wasapiMic))
            {
                micLost = true;
                try { _wasapiMic?.Dispose(); } catch { /* уже мёртв */ }
                _wasapiMic = null;
                if (_micDevice != null) { try { _micDevice.Dispose(); } catch { } _micDevice = null; }
            }
            if (ReferenceEquals(sender, _waveIn))
            {
                micLost = true;
                try { _waveIn?.Dispose(); } catch { /* уже мёртв */ }
                _waveIn = null;
            }
        }
        // Вне лока: подписчик — контроллер сессии, пересчёт его гейта берёт свой
        // замок; держать _captureLock под чужим вызовом не нужно.
        if (micLost)
        {
            _logger.Warn("[VoicePipeline] mic capture lost mid-session — речь юзера в сессию не идёт до перезапуска", "Voice");
            try { MicCaptureActiveChanged?.Invoke(); }
            catch (Exception ex) { _logger.Debug($"[VoicePipeline] MicCaptureActiveChanged handler: {ex.Message}", "Voice"); }
        }
    }

    private void OnBargeIn(double speechMs)
    {
        // Локальная тишина — до любого сетевого вызова.
        var clearMs = ClearOutputImmediate();
        var totalMs = speechMs + clearMs;
        _logger.Info(
            $"[VoicePipeline] BARGE-IN: речь {speechMs:F0}мс + клир буфера {clearMs:F1}мс = {totalMs:F1}мс",
            "Voice");
        try { BargeInTriggered?.Invoke(totalMs); }
        catch (Exception ex) { _logger.Error("[VoicePipeline] BargeInTriggered handler failed", ex, "Voice"); }
    }

    // ====== выходной тракт ======

    private void StartOutput()
    {
        // Единый источник истины формата воспроизведения: PCM16 mono 24000 Гц.
        var waveFormat = new WaveFormat(OutputSampleRateHz, 16, 1);
        var buffer = new BufferedWaveProvider(waveFormat)
        {
            BufferDuration = TimeSpan.FromSeconds(OutputBufferSeconds),
            DiscardOnBufferOverflow = true,
            ReadFully = true
        };
        IWavePlayer? player = null;
        try
        {
            // 3 буфера по ~26 мс: после перезаполнения одного в запасе ещё ~53 мс —
            // прежние 48/2 (~24 мс запаса) под UI/GC-джиттером ловили underrun-треск.
            var waveOut = new WaveOutEvent { DesiredLatency = WaveOutLatencyMs, NumberOfBuffers = WaveOutBufferCount };
            waveOut.Init(buffer);
            player = waveOut;
        }
        catch (Exception ex)
        {
            _logger.Warn($"[VoicePipeline] WaveOut init failed ({ex.Message}) — пробую WasapiOut", "Voice");
            try
            {
                var wasapi = new WasapiOut(AudioClientShareMode.Shared, PlaybackLatencyMs);
                wasapi.Init(buffer);
                player = wasapi;
            }
            catch (Exception ex2)
            {
                _logger.Error("[VoicePipeline] выход недоступен — озвучка Omni будет копиться в буфере без звука", ex2, "Voice");
            }
        }

        lock (_outputStateSync)
        {
            _outputEpoch++; // чанки старой эпохи/буфера не должны дописываться в новый
            _enqueuedBytesTotal = 0;
            _captionEnqueuedBytes = 0;
            _captionEpoch++;
            _outputBuffer = buffer;
        }
        lock (_captureLock)
        {
            if (_disposed)
            {
                player?.Dispose();
                lock (_outputStateSync) { _outputBuffer = null; }
                return;
            }
            _player = player;
        }
        player?.Play();
        if (player != null)
            _logger.Info($"[VoicePipeline] output via {player.GetType().Name} @ {OutputSampleRateHz} Hz/16bit/mono", "Voice");
    }

    private void SetOutputPlaying(bool playing)
    {
        var now = Environment.TickCount64;
        var changed = _isOutputPlaying != playing;
        _isOutputPlaying = playing;
        if (changed)
        {
            _loopbackGate.NotifyOutputPlaying(playing, now);
            _bargeIn.NotifyOutputPlaying(playing, now);
        }
    }

    private void MeterTick(object? state)
    {
        if (_disposed || !_started) return;
        try
        {
            var playing = _player != null && (_outputBuffer?.BufferedBytes ?? 0) > 0;
            if (playing != _isOutputPlaying) SetOutputPlaying(playing);
            if (!playing) _outputLevel = 0f;
        }
        catch { /* тик не должен валить timer-нитку */ }
    }


    public void Dispose()
    {
        if (_disposed) return;
        lock (_disposeLock)
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            _bargeIn.Triggered -= OnBargeIn;
            _logger.Info("[VoicePipeline] disposed", "Voice");
        }
    }
}
