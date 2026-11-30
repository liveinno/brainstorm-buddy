using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace BrainstormBuddy.Voice.Tts;

/// Внутренние аудио-утилиты локальных TTS-движков:
///   - чтение WAV (PCM16 / IEEE float32) в float-массив;
///   - запись временного WAV для ElBruno.QwenTTS (пакет умеет писать только в файл);
///   - float→PCM16, генерация тишины, полифазный КИХ-ресемплинг с ФНЧ
///     (оконный sinc — без алиасинга, в отличие от линейной интерполяции);
///   - косинусные фейды на краях синтезированного сегмента (без DC-шага/щелчка
///     на стыке фраз — щелчки каждые ~120 мс субъективно звучат как «дрожание»);
///   - WSOLA-изменение темпа без сдвига питча для Qwen3-TTS (SpeechSpeed 0.5..2.0).
/// Без выделений на кадр там, где это существенно; scratch — через ArrayPool.
/// </summary>
internal static class LocalTtsAudioUtils
{
    /// <summary>Частота дискретизации выхода локальных движков и контракта чанков.</summary>
    public const int OutputSampleRateHz = 24000;

    /// <summary>
    /// Прочитать WAV-файл в float-моно. Поддерживает PCM16/24/32 (format 1) и float32 (format 3).
    /// Для голосового референса дополнительно приводится к целевой частоте ФНЧ-ресемплингом.
    /// </summary>
    public static float[] ReadWavToMonoFloat(string path, out int sampleRate, int targetRate = 0)
    {
        var raw = File.ReadAllBytes(path);
        return ParseWavToMonoFloat(raw, out sampleRate, targetRate);
    }

    /// <summary>То же для буфера (файл уже прочитан ElBruno — парсим из памяти без повторного I/O).</summary>
    public static float[] ParseWavToMonoFloat(ReadOnlySpan<byte> raw, out int sampleRate, int targetRate = 0)
    {
        if (raw.Length < 44 || raw[0] != 'R' || raw[1] != 'I' || raw[2] != 'F' || raw[3] != 'F')
            throw new InvalidDataException("Not a RIFF/WAVE file.");

        var pos = 12;
        ushort formatTag = 0, channels = 0, bitsPerSample = 0, blockAlign = 0;
        var rate = 0;
        var dataOffset = -1;
        var dataLength = 0;

        while (pos + 8 <= raw.Length)
        {
            var chunkId = raw.Slice(pos, 4);
            var chunkSize = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(pos + 4, 4));
            // Отрицательный/убегающий размер — битый файл: останавливаем обход,
            // иначе pos уходит назад (вечный цикл) либо дальше за границу буфера.
            if (chunkSize < 0) break;
            var body = pos + 8;
            if (body > raw.Length) break;
            var bodyLen = Math.Min(chunkSize, raw.Length - body);

            if (chunkId.SequenceEqual("fmt "u8) && bodyLen >= 16)
            {
                formatTag = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(body, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(body + 2, 2));
                rate = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(body + 4, 4));
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(body + 12, 2));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(body + 14, 2));
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                dataOffset = body;
                dataLength = bodyLen;
            }
            pos = body + chunkSize + (chunkSize & 1);
        }

        if (dataOffset < 0 || channels < 1 || rate <= 0)
            throw new InvalidDataException("WAVE file lacks fmt/data chunks.");
        if (formatTag is not 1 and not 3)
            throw new InvalidDataException($"Unsupported WAVE format tag {formatTag} (need PCM=1 or float=3).");
        if (blockAlign == 0)
            blockAlign = (ushort)(channels * Math.Max(1, bitsPerSample / 8));

        var frames = dataLength / blockAlign;
        var mono = new float[frames];
        var data = raw.Slice(dataOffset, dataLength);

        for (var f = 0; f < frames; f++)
        {
            var frameBase = f * blockAlign;
            float acc = 0;
            for (var c = 0; c < channels; c++)
            {
                var s = frameBase + c * (bitsPerSample / 8);
                float v;
                if (formatTag == 3)
                {
                    v = bitsPerSample >= 32 && s + 4 <= data.Length
                        ? BinaryPrimitives.ReadSingleLittleEndian(data.Slice(s, 4))
                        : 0f;
                }
                else if (bitsPerSample == 24 && s + 3 <= data.Length)
                {
                    var b0 = data[s]; var b1 = data[s + 1]; var b2 = data[s + 2];
                    var iv = b0 | (b1 << 8) | (b2 << 16);
                    if ((iv & 0x800000) != 0) iv |= unchecked((int)0xFF000000);
                    v = iv / 8388608f;
                }
                else if (bitsPerSample == 32 && s + 4 <= data.Length)
                {
                    v = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(s, 4)) / 2147483648f;
                }
                else if (bitsPerSample == 8 && s < data.Length)
                {
                    v = (data[s] - 128) / 128f;
                }
                else if (bitsPerSample == 16 && s + 2 <= data.Length)
                {
                    v = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(s, 2)) / 32768f;
                }
                else
                {
                    v = 0f;
                }
                acc += v;
            }
            mono[f] = acc / channels;
        }

        sampleRate = rate;
        if (targetRate > 0 && targetRate != rate)
            return ResampleLowPass(mono, rate, targetRate);
        return mono;
    }

    /// <summary>
    /// Записать float-моно в WAV (RIFF PCM16) — для голосового референса, который
    /// ElBruno читает через MelSpectrogram.FromWavFile / EncodeFromWav.
    /// </summary>
    public static void WriteWavPcm16(string path, ReadOnlySpan<float> samples, int sampleRate)
    {
        var dataBytes = samples.Length * 2;
        using var fs = File.Create(path);
        Span<byte> header = stackalloc byte[44];
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(4, 4), 36 + dataBytes);
        "WAVEfmt "u8.CopyTo(header.Slice(8));
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(22, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(28, 4), sampleRate * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(32, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(34, 2), 16);
        "data"u8.CopyTo(header.Slice(36));
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(40, 4), dataBytes);
        fs.Write(header);

        var buf = new byte[Math.Min(dataBytes, 1 << 16)];
        var written = 0;
        while (written < samples.Length)
        {
            var take = Math.Min(buf.Length / 2, samples.Length - written);
            for (var i = 0; i < take; i++)
            {
                var v = Math.Clamp(samples[written + i], -1f, 1f);
                BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 2, 2), (short)MathF.Round(v * 32767f));
            }
            fs.Write(buf, 0, take * 2);
            written += take;
        }
    }

    /// <summary>float-моно → PCM16-байты с насыщением в [-1,1] (как в пробе).</summary>
    public static byte[] FloatToPcm16(ReadOnlySpan<float> samples)
    {
        var dst = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            var v = Math.Clamp(samples[i], -1f, 1f);
            BinaryPrimitives.WriteInt16LittleEndian(dst.AsSpan(i * 2, 2), (short)MathF.Round(v * 32767f));
        }
        return dst;
    }

    /// <summary>Тишина заданной длины как PCM16-байты.</summary>
    public static byte[] SilencePcm16(int sampleRate, double durationSec)
    {
        var n = Math.Max(0, (int)(durationSec * sampleRate));
        return new byte[n * 2];
    }

    /// <summary>
    /// Полифазный ресемплинг mono float с ФНЧ: ядро — sinc(x) с Кайзер-окном,
    /// полуширина 16 отсчётов источника, cutoff 0.45·min(1, dstRate/srcRate)
    /// (в циклах/отсчёт источника). Убирает алиасинг при даунсемплинге
    /// (48 кГц → 24 кГц линейная интерполяция пропускала энергию 12–24 кГц
    /// в слышимую полосу как металлическое «дрожание» голоса) и зеркальные
    /// образы при апсемплинге. Для целочисленного 2:1 дециматора быстрее
    /// произвольного отношения вдвое (отсчёт одной фазы).
    /// </summary>
    public static float[] ResampleLowPass(float[] input, int fromRate, int toRate)
    {
        if (fromRate <= 0 || toRate <= 0) throw new ArgumentOutOfRangeException(nameof(fromRate));
        if (input.Length == 0 || fromRate == toRate) return input;

        const int halfWidth = 16;                // отсчётов источника в каждую сторону — 33-таповое ядро
        const double cutoffRatio = 0.45;         // граница 0.45·Найквист приёма, переход ~10%

        var gcd = Gcd(fromRate, toRate);
        var down = fromRate / gcd;               // шаг по источнику на отсчёт выхода (в единицах 1/up)
        var up = toRate / gcd;                   // число полифазных ядер (дробные задержки)

        var fc = cutoffRatio * Math.Min(1.0, (double)toRate / fromRate); // циклы/отсчёт источника

        // Полифазные ядра: ядро фазы p — sinc·Kaiser, сосредоточенное на
        // дробной задержке frac = p/up отсчёта источника. Отсчёты — целые
        // позиции источника j ∈ [-16,16]; аргумент sinc — d = j - frac.
        // DC-нормировка каждой фазы → точное усиление 1.0 на низких частотах.
        // Целочисленная децимация (down>1, up=1) сводится к одной симметричной
        // фазе frac=0 — быстрый и точный частный случай 48к→24к.
        var kernels = new float[up][];
        for (var p = 0; p < up; p++)
        {
            var k = new float[2 * halfWidth + 1];
            var frac = (double)p / up;
            var sum = 0.0;
            for (var j = -halfWidth; j <= halfWidth; j++)
            {
                var h = KaiserWindow(j / (double)halfWidth) * Sinc(2.0 * fc * (j - frac));
                k[j + halfWidth] = (float)h;
                sum += h;
            }
            if (Math.Abs(sum) > 1e-9)
            {
                var inv = (float)(1.0 / sum);
                for (var j = 0; j < k.Length; j++) k[j] *= inv;
            }
            kernels[p] = k;
        }

        var outLen = Math.Max(1, (int)Math.Round(input.Length * (double)toRate / fromRate));
        var dst = new float[outLen];
        var lastIn = input.Length - 1;

        // Выходной отсчёт n: непрерывная позиция t = n·down/up отсчётов
        // источника; c = ⌊t⌋, phase = frac(t)·up — целочисленная арифметика,
        // без накопления ошибки double.
        for (var n = 0; n < outLen; n++)
        {
            var centerQ = n * down;
            var c = centerQ / up;
            var kernel = kernels[centerQ - c * up];

            var acc = 0.0;
            for (var j = -halfWidth; j <= halfWidth; j++)
            {
                var idx = c + j;
                // Краевой кламп константой — не «просаживает» крайние отсчёты
                // в тишину (нулевой паддинг давал бы провал амплитуды на краю).
                if (idx < 0) idx = 0;
                else if (idx > lastIn) idx = lastIn;
                acc += input[idx] * kernel[j + halfWidth];
            }
            dst[n] = (float)acc;
        }
        return dst;
    }

    /// <summary>
    /// Косинусный фейд на краях сегмента (in/out по fadeMs, по умолчанию 6 мс —
    /// ≈144 отсчёта при 24 кГц), клампится до половины длины буфера. Убирает
    /// DC-скачок/щелчок на стыках фраз и клаузов TTS (эти щелчки каждые
    /// ~120–200 мс слышны как «дрожание»/металлический призвук голоса).
    /// Середину сигнала не трогает; на буфере короче двух фейдов безопасен.
    /// </summary>
    public static void ApplyEdgeFade(float[] samples, int sampleRate, double fadeMs = 6.0)
    {
        var n = samples.Length;
        if (n < 2 || sampleRate <= 0) return;
        var fade = Math.Clamp((int)Math.Round(sampleRate * fadeMs / 1000.0), 1, n / 2);
        for (var i = 0; i < fade; i++)
        {
            // Полупериод косинуса: 0→1 плавно, нулевая производная на обоих концах.
            var g = (float)(0.5 - 0.5 * Math.Cos(Math.PI * i / fade));
            samples[i] *= g;
            samples[n - 1 - i] *= g;
        }
    }

    private static double Sinc(double x) => Math.Abs(x) < 1e-12 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);

    /// <summary>Кайзер-окно (β=6.0): x ∈ [-1,1], края → ~0; компромисс узкий лепесток/глубокий стоп-банд (~−44 дБ).</summary>
    private static double KaiserWindow(double x)
    {
        if (Math.Abs(x) > 1.0) return 0.0;
        const double beta = 6.0;
        var t = Math.Sqrt(Math.Max(0.0, 1.0 - x * x));
        return BesselI0(beta * t) / BesselI0(beta);
    }

    /// <summary>I0 — модифицированная функция Бесселя нулевого порядка (ряд, |x| ≤ ~20).</summary>
    private static double BesselI0(double x)
    {
        var sum = 1.0;
        var term = 1.0;
        var xx = x * x / 4.0;
        for (var k = 1; k <= 40; k++)
        {
            term *= xx / (k * (double)k);
            sum += term;
            if (term < 1e-15 * sum) break;
        }
        return sum;
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0) { var t = a % b; a = b; b = t; }
        return Math.Max(1, a);
    }

    /// <summary>
    /// WSOLA (Waveform Similarity Overlap-Add): меняет длительность речи без сдвига питча.
    /// speed &gt; 1 — быстрее/короче, &lt; 1 — медленнее/длиннее. Устойчивость к падению
    /// обеспечивает вызывающий (перехватывает исключение и оставляет оригинал).
    /// </summary>
    /// <param name="samples">Моно float [-1,1] при sampleRate.</param>
    /// <param name="sampleRate">Частота дискретизации.</param>
    /// <param name="speed">Множитель темпа (0.5..2.0).</param>
    /// <param name="log">Диагностика (опционально).</param>
    public static float[] ApplySpeechSpeed(float[] samples, int sampleRate, double speed, Action<string>? log = null)
    {
        if (Math.Abs(speed - 1.0) < 0.02 || samples.Length < sampleRate / 4)
            return samples;

        // Параметры WSOLA: окно 20 мс, поиск ±10 мс, выходной шаг = половина окна.
        var window = sampleRate * 20 / 1000;               // 480 @ 24k
        var overlap = window / 2;                          // 240
        var search = sampleRate * 10 / 1000;               // 240
        var outHop = window - overlap;                     // 240
        var inHop = (int)Math.Round(outHop * speed);
        if (inHop < overlap / 4) inHop = overlap / 4;      // крайний случай очень быстрого темпа
        if (inHop <= 0) inHop = 1;

        var inLen = samples.Length;
        var outLen = Math.Max(1, (int)Math.Round(inLen / speed));
        var output = new float[outLen + window + outHop];

        var outPos = 0;    // позиция начала окна в выходе
        var inPos = 0;     // позиция начала окна во входе

        // Один раз строим окно Ханна для кроссфейда перекрытий.
        var win = new float[overlap];
        for (var i = 0; i < overlap; i++)
            win[i] = (float)(0.5 - 0.5 * Math.Cos(Math.PI * (i + 1) / overlap));

        while (inPos + window <= inLen && outPos + window <= output.Length)
        {
            if (outPos == 0)
            {
                // Первое окно копируем без поиска.
                Array.Copy(samples, inPos, output, outPos, window);
            }
            else
            {
                // Ищем сдвиг входного окна ±search, максимизирующий нормированную
                // корреляцию перекрытия с уже записанным хвостом выхода.
                var expected = inPos;
                var lo = Math.Max(0, expected - search);
                var hi = Math.Min(expected + search, inLen - window);
                var bestOff = expected;
                var bestScore = double.NegativeInfinity;
                var step = Math.Max(1, search / 24); // грубый проход для скорости
                for (var pass = 0; pass < 2; pass++)
                {
                    var pLo = pass == 0 ? lo : Math.Max(lo, bestOff - step);
                    var pHi = pass == 0 ? hi : Math.Min(hi, bestOff + step);
                    var pStep = pass == 0 ? step : 1;
                    for (var cand = pLo; cand <= pHi; cand += pStep)
                    {
                        var score = NormalizedOverlapCorrelation(samples, cand, output, outPos, overlap);
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestOff = cand;
                        }
                    }
                }

                // Кроссфейд перекрытия, затем хвост окна.
                for (var i = 0; i < overlap; i++)
                {
                    var src = samples[bestOff + i];
                    var existing = output[outPos + i];
                    output[outPos + i] = existing * (1f - win[i]) + src * win[i];
                }
                Array.Copy(samples, bestOff + overlap, output, outPos + overlap, window - overlap);
                inPos = bestOff + inHop;
            }

            outPos += outHop;
        }

        // Финальный хвост: дописываем остаток входа.
        var tailSrc = inPos;
        if (tailSrc < inLen && outPos < output.Length)
        {
            var copy = Math.Min(inLen - tailSrc, output.Length - outPos);
            Array.Copy(samples, tailSrc, output, outPos, copy);
            outPos += copy;
        }

        log?.Invoke($"WSOLA speed={speed:0.###}: {inLen} -> {outPos} samples");
        Array.Resize(ref output, Math.Max(1, Math.Min(outPos, outLen + window)));
        return output;
    }

    /// <summary>Нормированная корреляция двух участков длиной overlap.</summary>
    private static double NormalizedOverlapCorrelation(float[] src, int srcOff, float[] dst, int dstOff, int overlap)
    {
        var num = 0.0;
        var denA = 0.0;
        var denB = 0.0;
        for (var i = 0; i < overlap; i++)
        {
            var a = dst[dstOff + i];
            var b = src[srcOff + i];
            num += a * b;
            denA += a * a;
            denB += b * b;
        }
        var den = Math.Sqrt(denA * denB);
        return den > 1e-9 ? num / den : 0.0;
    }

    /// <summary>
    /// Нарезка длинной фразы на сегменты ≤ maxChars по границам слов/знаков
    /// препинания (используется OnnxLocalTtsEngine, т.к. пакет не умеет стримить
    /// и не ограничивает длину AR-декода).
    /// </summary>
    public static List<string> SplitPhrase(string text, int maxChars)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        var span = text.AsSpan().Trim();
        if (span.Length <= maxChars)
        {
            result.Add(span.ToString());
            return result;
        }

        var remaining = span;
        while (remaining.Length > maxChars)
        {
            var windowText = remaining.Slice(0, maxChars);
            // Ищем последний разделитель в окне: конец предложения, запятая, пробел.
            var cut = -1;
            for (var i = windowText.Length - 1; i >= windowText.Length / 3; i--)
            {
                var ch = windowText[i];
                if (ch is '.' or '!' or '?' or '…' or ':' or ';')
                {
                    cut = i + 1;
                    break;
                }
            }
            if (cut < 0)
            {
                for (var i = windowText.Length - 1; i >= windowText.Length / 3; i--)
                {
                    var ch = windowText[i];
                    if (ch is ',' or ' ' or '–' or '—' or '-')
                    {
                        cut = i + 1;
                        break;
                    }
                }
            }
            if (cut <= 0) cut = maxChars; // сплошное слово — режем жёстко
            result.Add(remaining.Slice(0, cut).Trim().ToString());
            remaining = remaining.Slice(cut).TrimStart();
        }
        if (remaining.Length > 0)
            result.Add(remaining.Trim().ToString());
        return result;
    }
}
