using System.Buffers.Binary;

namespace BrainstormBuddy.Voice.Audio;

/// <summary>
/// Двухступенчатое перебивание (Barge-In, ТЗ §4.5.3): локальный VAD на микрофонном
/// PCM16-входе, пока Omni воспроизводит ответ.
/// Ступень 1 (Fast Onset) — каждый 10–20 мс срез проверяется на энергию и
/// правдоподобие речи: отсекаются DC-смещение, одиночные выбросы (спайки/клики)
/// и тихий «пролив» колонок при громком выходе (echo-ratio guard).
/// Ступень 2 (Confirmation Window) — копит миллисекунды подряд-подтверждённой речи
/// (с малым допуском на межсловные паузы <see cref="GapToleranceMs"/>) и стреляет
/// <see cref="Triggered"/> при достижении <see cref="MinSpeechMs"/> (по умолчанию 45 мс —
/// вместе с буфер-клиром укладываемся в «до тишины» за &lt;100 мс). Короткие шорохи
/// &lt; MinSpeechMs ответ не обрывают. После срабатывания — кулдаун
/// <see cref="CooldownMs"/> (один ответ прерывается один раз).
/// Потокобезопасен; вызывается синхронно с потока аудио-захвата.
/// </summary>
public sealed class VoiceBargeInDetector
{
    public const int DefaultMinSpeechMs = 45;
    public const int DefaultCooldownMs = 250;
    public const double DefaultRmsThreshold = 0.022;
    /// <summary>Эффективный порог при громком выходе: max(RmsThreshold, outputRms·EchoGuardRatio).</summary>
    public const double DefaultEchoGuardRatio = 0.2;
    /// <summary>Допуск паузы между активными срезами внутри окна подтверждения, мс.</summary>
    public const int DefaultGapToleranceMs = 30;
    /// <summary>Минимальная доля сэмплов среза выше порога — защита от одиночного спайка.</summary>
    public const double MinActiveSampleRatio = 0.05;

    private readonly object _sync = new();
    private bool _enabled = true;
    private bool _isOutputPlaying;
    private double _rmsThreshold = DefaultRmsThreshold;
    private int _minSpeechMs = DefaultMinSpeechMs;
    private int _cooldownMs = DefaultCooldownMs;
    private double _echoGuardRatio = DefaultEchoGuardRatio;
    private int _gapToleranceMs = DefaultGapToleranceMs;

    // Состояние окна подтверждения (только под _sync):
    private long _activeMs;         // накопленные мс подтверждённой речи
    private long _gapMs;            // мс неактивности подряд внутри окна
    private long _firstActiveTimestamp = -1; // момент первого активного среза окна
    private long _lastTriggerTimestamp;
    private bool _hasTriggered;

    /// <summary>Стреляет один раз на подтверждённое перебивание; аргумент — мс от начала речи до триггера.</summary>
    public event Action<double>? Triggered;

    public bool Enabled
    {
        get { lock (_sync) return _enabled; }
        set { lock (_sync) { _enabled = value; ResetWindow(); } }
    }

    /// <summary>Порог RMS для fast-onset (0.005..0.15 по конфигу).</summary>
    public double RmsThreshold
    {
        get { lock (_sync) return _rmsThreshold; }
        set { lock (_sync) _rmsThreshold = Math.Clamp(value, 0.001, 1.0); }
    }

    /// <summary>Минимальная подтверждённая длительность речи для триггера, мс (20..200).</summary>
    public int MinSpeechMs
    {
        get { lock (_sync) return _minSpeechMs; }
        set { lock (_sync) _minSpeechMs = Math.Clamp(value, 20, 200); }
    }

    /// <summary>Пауза после срабатывания, мс — перебивание одного ответа стреляет однократно.</summary>
    public int CooldownMs
    {
        get { lock (_sync) return _cooldownMs; }
        set { lock (_sync) _cooldownMs = Math.Clamp(value, 0, 5000); }
    }

    /// <summary>Коэффициент echo-guard: порог поднимается до outputRms·ratio при громком выходе.</summary>
    public double EchoGuardRatio
    {
        get { lock (_sync) return _echoGuardRatio; }
        set { lock (_sync) _echoGuardRatio = Math.Clamp(value, 0.0, 1.0); }
    }

    /// <summary>Сколько мс тишины внутри окна ещё не сбрасывают накопленную речь.</summary>
    public int GapToleranceMs
    {
        get { lock (_sync) return _gapToleranceMs; }
        set { lock (_sync) _gapToleranceMs = Math.Clamp(value, 0, 200); }
    }

    /// <summary>Идёт ли воспроизведение ответа Omni (детектор активен только тогда).</summary>
    public bool IsOutputPlaying
    {
        get { lock (_sync) return _isOutputPlaying; }
    }

    /// <summary>Накопленная речь текущего окна подтверждения, мс (диагностика/тесты).</summary>
    public long ConfirmedActiveMs
    {
        get { lock (_sync) return _activeMs; }
    }

    /// <summary>
    /// Уведомление о смене состояния вывода. Выход остановился — окно подтверждения
    /// сбрасывается: речь без «Omni говорит» — это обычная реплика, не перебивание.
    /// </summary>
    public void NotifyOutputPlaying(bool isPlaying, long nowTimestamp)
    {
        lock (_sync)
        {
            _isOutputPlaying = isPlaying;
            if (!isPlaying) ResetWindow();
        }
    }

    /// <summary>
    /// Оценивает очередной PCM16-срез микрофона. Вызывать ТОЛЬКО пока играет выход.
    /// Возвращает true на срезе, который довёл окно до триггера (событие тоже поднято).
    /// </summary>
    /// <param name="pcm16Mono">PCM16 mono фрейм (10–20 мс).</param>
    /// <param name="sampleRateHz">частота фрейма (16000/24000/48000).</param>
    /// <param name="nowTimestamp">мс монотонных часов (<see cref="Environment.TickCount64"/>).</param>
    /// <param name="outputRms">текущий RMS выхода Omni — для echo-ratio guard.</param>
    public bool EvaluatePcm16Frame(
        ReadOnlySpan<byte> pcm16Mono,
        int sampleRateHz,
        long nowTimestamp,
        float outputRms = 0f)
    {
        var sampleCount = pcm16Mono.Length / 2;
        if (sampleCount <= 0 || sampleRateHz <= 0) return false;
        var frameMs = sampleCount * 1000.0 / sampleRateHz;

        double elapsedSinceOnset = -1;
        lock (_sync)
        {
            if (!_enabled || !_isOutputPlaying) { ResetWindow(); return false; }
            // Кулдаун — только после реального триггера: long.MinValue-инициализация
            // давала переполнение now-MinValue<0 и вечную блокировку. Сдвиг шкалы
            // назад считаем «ещё внутри кулдауна» — безопаснее подавить.
            if (_hasTriggered && nowTimestamp - _lastTriggerTimestamp < _cooldownMs) { ResetWindow(); return false; }

            var threshold = _rmsThreshold;
            if (outputRms > 0f)
            {
                var guard = outputRms * _echoGuardRatio;
                if (guard > threshold) threshold = guard;
            }

            if (IsSpeechPlausible(pcm16Mono, sampleCount, threshold))
            {
                if (_firstActiveTimestamp < 0)
                    _firstActiveTimestamp = nowTimestamp;
                _gapMs = 0;
                _activeMs += (long)Math.Round(frameMs, MidpointRounding.AwayFromZero);
                if (_activeMs >= _minSpeechMs)
                {
                    _lastTriggerTimestamp = nowTimestamp;
                    _hasTriggered = true;
                    elapsedSinceOnset = Math.Max(0, nowTimestamp - _firstActiveTimestamp) + frameMs;
                    ResetWindow();
                }
            }
            else
            {
                _gapMs += (long)Math.Round(frameMs, MidpointRounding.AwayFromZero);
                if (_gapMs > _gapToleranceMs) ResetWindow();
            }
        }

        if (elapsedSinceOnset >= 0)
        {
            Triggered?.Invoke(elapsedSinceOnset);
            return true;
        }
        return false;
    }

    private void ResetWindow()
    {
        _activeMs = 0;
        _gapMs = 0;
        _firstActiveTimestamp = -1;
    }

    /// <summary>
    /// Fast-onset фильтр правдоподобия речи: RMS выше порога, без выраженного
    /// DC-смещения (сдвинутый по базе постоянный уровень — не речь) и без
    /// одиночного спайка (доля активных сэмплов &lt; <see cref="MinActiveSampleRatio"/>).
    /// </summary>
    private static bool IsSpeechPlausible(ReadOnlySpan<byte> pcm16, int sampleCount, double threshold)
    {
        double sumSq = 0;
        double sum = 0;
        var threshold16 = threshold * 32768.0;
        var activeThreshold16 = threshold16 * 0.5;
        var active = 0;
        for (var i = 0; i < sampleCount; i++)
        {
            var s = (double)BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(i * 2, 2));
            sumSq += s * s;
            sum += s;
            if (s > activeThreshold16 || s < -activeThreshold16) active++;
        }
        var rms = Math.Sqrt(sumSq / sampleCount);
        if (rms < threshold16) return false;

        // DC offset: ровный сдвиг базы выше половины порога при низкой AC-энергии.
        var mean = sum / sampleCount;
        var acRmsSq = (sumSq / sampleCount) - mean * mean;
        var acRms = acRmsSq > 0 ? Math.Sqrt(acRmsSq) : 0;
        if (mean > threshold16 * 0.5 || mean < -threshold16 * 0.5)
        {
            if (acRms < threshold16 * 0.6) return false;
        }

        // Спайк/клик: меньше 5% сэмплов среза выше половины порога — не речь.
        if (active < sampleCount * MinActiveSampleRatio) return false;
        return true;
    }
}
