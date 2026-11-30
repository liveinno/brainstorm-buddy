namespace BrainstormBuddy.Voice.Audio;

/// <summary>
/// Склейка входного PCM-потока в кадры нормированной длительности перед отправкой
/// в realtime-провайдера. Зачем: WASAPI-колбэки приходят в темпе движка (микрофон
/// ~20 мс, system-loopback — по событию движка ~10 мс), и каждый колбэк раньше
/// становился отдельным <c>input_audio_buffer.append</c> — в режиме «встреча»
/// провайдер получал ~100–150 audio-сообщений в секунду и почти сразу резал
/// сессию по rate limit. Сервер сшивает append'и в один непрерывный буфер, поэтому
/// объединение соседних кадров строго не теряет аудио: меняется только упаковка.
/// Каждый источник (микрофон/loopback) держит свой инстанс — метка источника и
/// порядок кадров внутри него сохраняются.
/// </summary>
public sealed class VoiceInputFrameCoalescer
{
    private readonly int _targetBytes;
    private readonly object _sync = new(); // отдельный объект: _buf заменяется Resize'ом
    private byte[] _buf;
    private int _pending;

    /// <param name="targetBytes">Минимальный размер эмитируемого кадра, байт PCM16
    /// (напр. 100 мс при 24 кГц mono = 4800). Входной кадр крупнее цели проходит
    /// как есть — дробления не делаем.</param>
    public VoiceInputFrameCoalescer(int targetBytes)
    {
        if (targetBytes <= 0) throw new ArgumentOutOfRangeException(nameof(targetBytes));
        _targetBytes = targetBytes;
        _buf = new byte[targetBytes];
    }

    /// <summary>
    /// Добавляет кадр; возвращает готовый чанк (≥ targetBytes), когда накопилось,
    /// иначе null. Потокобезопасно: вызывается с capture-колбэка своего источника,
    /// конкурирует только с <see cref="Reset"/> стоп-/переключатель-потоков.
    /// </summary>
    public byte[]? Append(ReadOnlySpan<byte> pcm16)
    {
        if (pcm16.IsEmpty) return null;
        lock (_sync)
        {
            if (_pending == 0 && pcm16.Length >= _targetBytes)
                return pcm16.ToArray(); // крупный кадр без буферизации — проходит 1:1
            Ensure(_pending + pcm16.Length);
            pcm16.CopyTo(_buf.AsSpan(_pending));
            _pending += pcm16.Length;
            if (_pending < _targetBytes) return null;
            var chunk = new byte[_pending];
            Buffer.BlockCopy(_buf, 0, chunk, 0, _pending);
            _pending = 0;
            return chunk;
        }
    }

    /// <summary>Вариант для массива: крупный кадр возвращается самим массивом,
    /// без копии — capture-декодер и так выделяет свежий byte[] на кадр.</summary>
    public byte[]? Append(byte[] pcm16)
    {
        if (pcm16.Length == 0) return null;
        lock (_sync)
        {
            if (_pending == 0 && pcm16.Length >= _targetBytes) return pcm16;
        }
        return Append(pcm16.AsSpan());
    }


    /// <summary>Возвращает накопленный неполный хвост и очищает буфер. Вызывать
    /// при автоматическом gate-отказе: кадры, которые прошли gate до его закрытия,
    /// остаются валидным входом и не должны теряться.</summary>
    public byte[]? Flush()
    {
        lock (_sync)
        {
            if (_pending == 0) return null;
            var tail = new byte[_pending];
            Buffer.BlockCopy(_buf, 0, tail, 0, _pending);
            _pending = 0;
            return tail;
        }
    }

    /// <summary>Отбрасывает накопленный хвост при явном глушении источника,
    /// смене режима и остановке.</summary>
    public void Reset()
    {
        lock (_sync) _pending = 0;
    }

    /// <summary>Сколько байт ждёт добивки до целевого кадра. Диагностический
    /// хук для тестов/логов: чтение под тем же замком, состояния не меняет.</summary>
    public int PendingBytes
    {
        get { lock (_sync) return _pending; }
    }

    private void Ensure(int capacity)
    {
        if (_buf.Length >= capacity) return;
        Array.Resize(ref _buf, Math.Max(_buf.Length * 2, capacity));
    }
}
