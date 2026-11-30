namespace BrainstormBuddy.Voice.Audio;

/// <summary>
/// Loopback Gate (защита от самослышимости, ТЗ §4.5.2): пока Omni воспроизводит
/// собственный голос + настраиваемый защитный хвост <see cref="TailMs"/>,
/// кадры системного loopback-захвата НЕ подаются на вход Omni.
/// Микрофонные кадры гейтом не затрагиваются никогда.
/// Потокобезопасен: пишется с playback-треда, читается с capture-колбэка.
/// Временные метки — миллисекунды монотонных часов (<see cref="Environment.TickCount64"/>);
/// в тестах допустима явная синтетическая шкала (только монотонно возрастающая).
/// </summary>
public sealed class VoiceLoopbackGate
{
    public const int DefaultTailMs = 250;
    public const int MaxTailMs = 1000;

    private readonly object _sync = new();
    private bool _enabled = true;
    private int _tailMs = DefaultTailMs;
    private bool _isPlaying;
    // Момент последнего перехода воспроизведения в «остановлено».
    // До первой реальной остановки false: без playback хвоста не было,
    // и кадры loopback проходят сразу — иначе гейт безнадёжно глушит
    // первые TailMs мс каждой сессии, а спурные «stopped»-уведомления
    // продлевают несуществующий хвост.
    private long _stoppedAtTimestamp;
    private bool _hasStopped;

    /// <summary>Включает/выключает гейт. При выключенном гейте все кадры проходят.</summary>
    public bool Enabled
    {
        get { lock (_sync) return _enabled; }
        set { lock (_sync) _enabled = value; }
    }

    /// <summary>Защитный хвост после окончания озвучки Omni, мс (0..<see cref="MaxTailMs"/>).</summary>
    public int TailMs
    {
        get { lock (_sync) return _tailMs; }
        set { lock (_sync) _tailMs = Math.Clamp(value, 0, MaxTailMs); }
    }

    /// <summary>Текущее состояние «Omni говорит», как его видит гейт.</summary>
    public bool IsOutputPlaying
    {
        get { lock (_sync) return _isPlaying; }
    }

    /// <summary>Переходы выхода Omni (playing↔stopped) в той же шкале, что у
    /// <see cref="NotifyOutputPlaying"/>. Нужен внешним дедупликаторам основного
    /// контура (<see cref="VoiceSessionIngestionGate"/>): они строят историю
    /// интервалов воспроизведения, чтобы подавлять loopback-чанки, захваченные
    /// раньше обработки (одного «момента обработки» недостаточно).
    /// Эмитится только при реальной смене состояния; вызов подписчиков — вне lock.</summary>
    public event Action<bool, long>? OutputPlayingChanged;

    /// <summary>
    /// Уведомляет гейт о смене состояния выходного буфера Omni.
    /// <paramref name="nowTimestamp"/> — мс монотонных часов (см. <see cref="Environment.TickCount64"/>).
    /// </summary>

    public void NotifyOutputPlaying(bool isPlaying, long nowTimestamp)
    {
        var fire = false;
        lock (_sync)
        {
            if (isPlaying)
            {
                if (!_isPlaying)
                {
                    _isPlaying = true;
                    // Новая волна воспроизведения: хвост прошлой остановки
                    // отменяем — «hasStopped» иначе подавлял бы начало новой.
                    _hasStopped = false;
                    fire = true;
                }
            }
            else if (_isPlaying)
            {
                // Фиксируем именно ПЕРЕХОД playing→stopped; повторные уведомления
                // «тишина» хвост не продлевают — иначе гейт никогда не отпускал бы.
                _isPlaying = false;
                _hasStopped = true;
                _stoppedAtTimestamp = nowTimestamp;
                fire = true;
            }
        }
        // Подписчики — вне lock: лёгкие, но lock их не должен держать/дедло'чить.
        if (fire) OutputPlayingChanged?.Invoke(isPlaying, nowTimestamp);
    }

    /// <summary>
    /// true — кадр можно отдавать на вход Omni. Для <see cref="VoiceAudioSource.Microphone"/>
    /// всегда true; для <see cref="VoiceAudioSource.SystemLoopback"/> — false, пока играет
    /// выход Omni или после его остановки прошло меньше <see cref="TailMs"/>.
    /// </summary>
    public bool ShouldAllowFrame(VoiceAudioSource source, long nowTimestamp)
    {
        if (source != VoiceAudioSource.SystemLoopback) return true;
        lock (_sync)
        {
            if (!_enabled) return true;
            if (_isPlaying) return false;
            if (!_hasStopped) return true;
            var elapsed = nowTimestamp - _stoppedAtTimestamp;
            // Отрицательная разность (недетерминированный сдвиг шкалы назад) трактуем
            // как «только что остановились» — безопаснее подавить, чем завести эхо.
            if (elapsed < 0) elapsed = 0;
            return elapsed >= _tailMs;
        }
    }
}
