using System.Buffers.Binary;

namespace BrainstormBuddy.Voice.Audio;

/// <summary>
/// Время-выравниваемый сумматор входных PCM16-потоков Omni (mic + system loopback)
/// для realtime-транспортов с ОДНИМ входным буфером (input_audio_buffer.append).
///
/// Проблема, которую закрывает класс: при ListenMode=MicAndMeetingAudio микрофон
/// и loopback приходили на сервер двумя НЕЗАВИСИМЫМИ последовательными потоками
/// 100-мс чанков — append'ы чередовались, временная шкала удваивалась и речь
/// резалась каждые 100 мс (сервер слышал галлюцинированный мусор и «странные
/// паузы»). Смешивать потоки в байтах до отправки — единственный способ слить
/// их в один буфер без разрыва шкалы.
///
/// Модель: микрофон — ведущие часы (его коалесер эмитит кадр нормированной
/// длины). Loopback накапливается в ограниченной очереди (<see cref="_maxLoopbackBytes"/>;
/// сверх лимита старое отбрасывается по границе сэмпла — протухшее аудио не
/// «отыгрывает» секундную давность). На каждый mic-кадр из очереди забирается
/// столько байт, сколько есть (не больше длины кадра), и досыпается посэмпловым
/// saturating-add (clamp в short.MinValue..short.MaxValue) — ровно один
/// эмитируемый кадр за такт микрофона. Нет данных loopback → кадр идёт как есть:
/// тишина вручную не подмешивается (коалесер loopback сам гарантирует
/// непрерывную ленту кадров, включая тихие, пока захват жив).
///
/// Потокобезопасен: Push/Mix/Reset вызываются с разных capture-колбэков и
/// стоп-потоков; состояние — только очередь.
/// </summary>
public sealed class VoicePcmMixer
{
    /// <summary>Дефолтный потолок очереди loopback: 400 мс PCM16 mono @24000 Гц.</summary>
    public const int DefaultMaxLoopbackBytes = 24000 * 2 / 1000 * 400;

    private readonly object _sync = new();
    private readonly Queue<byte[]> _loopbackQueue = new();
    private readonly int _maxLoopbackBytes;
    private int _loopbackBytes;

    /// <param name="maxLoopbackBytes">Максимум буферизуемых байт loopback.
    /// Нечётное значение округляется вниз до границы сэмпла (минимум 2).</param>
    public VoicePcmMixer(int maxLoopbackBytes = DefaultMaxLoopbackBytes)
    {
        _maxLoopbackBytes = Math.Max(2, maxLoopbackBytes & ~1);
    }

    /// <summary>Байт loopback в очереди сейчас (диагностика/тесты).</summary>
    public int PendingLoopbackBytes
    {
        get { lock (_sync) return _loopbackBytes; }
    }

    /// <summary>
    /// Кладёт декодированный кадр loopback (PCM16 mono, тот же sample rate, что и
    /// mic-кадры <see cref="MixMicFrame"/>). Нечётный хвост отрезается на границе
    /// сэмпла. Переполнение режет САМЫЕ старые байты — свежий звук встречи не
    /// опаздывает за протухший.
    /// </summary>
    public void PushLoopback(ReadOnlySpan<byte> pcm16)
    {
        if (pcm16.Length < 2) return;
        var copy = pcm16.ToArray();
        if ((copy.Length & 1) != 0)
            Array.Resize(ref copy, copy.Length - 1);
        lock (_sync)
        {
            _loopbackQueue.Enqueue(copy);
            _loopbackBytes += copy.Length;
            var excess = (_loopbackBytes - _maxLoopbackBytes) & ~1;
            while (excess > 0 && _loopbackQueue.Count > 0)
            {
                var head = _loopbackQueue.Peek();
                if (head.Length <= excess)
                {
                    _loopbackBytes -= head.Length;
                    excess -= head.Length;
                    _loopbackQueue.Dequeue();
                }
                else
                {
                    // Отрезаем протухшую голову старшего чанка по границе сэмпла —
                    // хвост чанка остаётся валидным PCM и возвращается на голову.
                    var trimmed = new byte[head.Length - excess];
                    Array.Copy(head, excess, trimmed, 0, trimmed.Length);
                    _loopbackQueue.Dequeue();
                    PrependHead(trimmed);
                    _loopbackBytes -= excess;
                    excess = 0;
                }
            }
        }
    }

    /// <summary>
    /// Подмешивает доступные байты loopback в mic-кадр in-place и возвращает его же.
    /// Забирает min(длина кадра, очередь) с головы — mic-кадр всегда идёт со своей
    /// родной длительностью; недостающая часть loopback не добивается (мик-часы
    /// не растягиваются).
    /// </summary>
    public byte[] MixMicFrame(byte[] micPcm16)
    {
        if (micPcm16.Length < 2) return micPcm16;
        lock (_sync)
        {
            var need = micPcm16.Length;
            var offset = 0;
            while (offset < need && _loopbackQueue.Count > 0)
            {
                var head = _loopbackQueue.Peek();
                var take = Math.Min(need - offset, head.Length) & ~1;
                if (take <= 0) break;
                AddSaturating(micPcm16, offset, head, 0, take);
                offset += take;
                _loopbackBytes -= take;
                if (take == head.Length)
                {
                    _loopbackQueue.Dequeue();
                }
                else
                {
                    var rest = new byte[head.Length - take];
                    Array.Copy(head, take, rest, 0, rest.Length);
                    _loopbackQueue.Dequeue();
                    PrependHead(rest);
                }
            }
        }
        return micPcm16;
    }

    /// <summary>Сброс очереди: стоп, mute mic-контура, закрытие gate, смена
    /// режима — старый loopback не должен всплыть в следующем окне.</summary>
    public void Reset()
    {
        lock (_sync)
        {
            _loopbackQueue.Clear();
            _loopbackBytes = 0;
        }
    }

    /// <summary>Вставляет чанк на ГОЛОВУ очереди (Enqueue в хвост + ротация
    /// остальных элементов в хвост). Очередь маленькая — O(n) дёшево.
    /// Вызывается под <see cref="_sync"/>.</summary>
    private void PrependHead(byte[] head)
    {
        var count = _loopbackQueue.Count;
        _loopbackQueue.Enqueue(head);
        for (var i = 0; i < count; i++)
            _loopbackQueue.Enqueue(_loopbackQueue.Dequeue());
    }

    /// <summary>Посэмпловый saturating-add src[srcOffset..+byteLen) в dst[dstOffset..).</summary>
    private static void AddSaturating(byte[] dst, int dstOffset, byte[] src, int srcOffset, int byteLen)
    {
        for (var i = 0; i + 1 < byteLen; i += 2)
        {
            var a = BinaryPrimitives.ReadInt16LittleEndian(dst.AsSpan(dstOffset + i, 2));
            var b = BinaryPrimitives.ReadInt16LittleEndian(src.AsSpan(srcOffset + i, 2));
            var sum = a + b;
            if (sum > short.MaxValue) sum = short.MaxValue;
            else if (sum < short.MinValue) sum = short.MinValue;
            BinaryPrimitives.WriteInt16LittleEndian(dst.AsSpan(dstOffset + i, 2), (short)sum);
        }
    }
}
