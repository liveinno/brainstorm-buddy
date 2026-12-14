using System.Buffers;
using System.Buffers.Binary;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Voice.Audio;

/// <summary>
/// PCM16/float32 конвертер и моно-ресемплер для голосового контура Omni (Этап 1).
/// Горячие перегрузки без выделений на кадр: весь scratch берётся из <see cref="ArrayPool{T}"/>,
/// а вызывающий передаёт заранее выделенные буферы назначения.
/// Поддерживаемые входы: PCM16 mono/stereo и IEEE float32 mono/stereo
/// на 48000/44100/32000/24000/16000 Гц → PCM16 mono 24000 или 16000 Гц.
/// При даунсемплинге применяется тот же 17-tap Hamming-sinc анти-алиасинг,
/// что и в <see cref="BrainstormBuddy.Audio.Resampler"/> (cutoff 0.15·fs).
/// </summary>
public static class VoicePcmResampler
{
    public const int OmniOutputRateHz = 24000;
    public const int GeminiInputRateHz = 16000;

    /// <summary>Число выходных моно-сэмплов PCM16 для заданного входа (кадр).</summary>
    public static int GetOutputSampleCount(int inputFrameCount, int inputRate, int outputRate)
    {
        if (inputFrameCount <= 0) return 0;
        if (inputRate == outputRate) return inputFrameCount;
        return (int)(inputFrameCount * ((double)outputRate / inputRate));
    }

    /// <summary>Число выходных байт PCM16 (2 байта на моно-сэмпл).</summary>
    public static int GetOutputByteCount(int inputByteCount, int inputRate, int inputChannels, int outputRate)
        => GetOutputSampleCount(inputByteCount / (2 * Math.Max(1, inputChannels)), inputRate, outputRate) * 2;

    /// <summary>
    /// PCM16 (mono/stereo interleaved) → PCM16 mono <paramref name="outputRate"/>.
    /// Возвращает число записанных байт.
    /// </summary>
    public static int Pcm16ToPcm16Mono(
        ReadOnlySpan<byte> src,
        int inputRate,
        int inputChannels,
        int outputRate,
        Span<byte> dst)
    {
        using var work = BuddyModuleMeter.Measure(BuddyWorkModule.Voice, src.Length);
        var pool = ArrayPool<float>.Shared;
        if (inputChannels <= 0) inputChannels = 1;
        // Быстрый путь: уже PCM16 mono нужной частоты — копия без потерь и без математики.
        if (inputRate == outputRate && inputChannels == 1)
        {
            var copyBytes = Math.Min(src.Length - (src.Length & 1), dst.Length);
            src.Slice(0, copyBytes).CopyTo(dst);
            return copyBytes;
        }
        var inputFrames = src.Length / (2 * inputChannels);
        if (inputFrames <= 0 || dst.Length < 2) return 0;

        var mono = pool.Rent(inputFrames);
        var filtered = pool.Rent(inputFrames);
        try
        {
            DecodePcm16ToMono(src, inputChannels, inputFrames, mono);
            var srcSamples = mono;
            if (outputRate < inputRate)
            {
                LowPass17Tap(mono.AsSpan(0, inputFrames), filtered);
                srcSamples = filtered;
            }
            var outSamples = GetOutputSampleCount(inputFrames, inputRate, outputRate);
            ResampleToPcm16(srcSamples, inputFrames, inputRate, outputRate, outSamples, dst);
            return outSamples * 2;
        }
        finally
        {
            pool.Return(mono);
            pool.Return(filtered);
        }
    }

    /// <summary>
    /// IEEE float32 (mono/stereo interleaved) → PCM16 mono <paramref name="outputRate"/>.
    /// Возвращает число записанных байт.
    /// </summary>
    public static int Float32ToPcm16Mono(
        ReadOnlySpan<byte> src,
        int inputRate,
        int inputChannels,
        int outputRate,
        Span<byte> dst)
    {
        using var work = BuddyModuleMeter.Measure(BuddyWorkModule.Voice, src.Length);
        var pool = ArrayPool<float>.Shared;
        if (inputChannels <= 0) inputChannels = 1;
        var inputFrames = src.Length / (4 * inputChannels);
        if (inputFrames <= 0 || dst.Length < 2) return 0;

        var mono = pool.Rent(inputFrames);
        var filtered = pool.Rent(inputFrames);
        try
        {
            DecodeFloat32ToMono(src, inputChannels, inputFrames, mono);
            var srcSamples = mono;
            if (outputRate < inputRate)
            {
                LowPass17Tap(mono.AsSpan(0, inputFrames), filtered);
                srcSamples = filtered;
            }
            var outSamples = GetOutputSampleCount(inputFrames, inputRate, outputRate);
            ResampleToPcm16(srcSamples, inputFrames, inputRate, outputRate, outSamples, dst);
            return outSamples * 2;
        }
        finally
        {
            pool.Return(mono);
            pool.Return(filtered);
        }
    }

    /// <summary>Удобная обёртка: PCM16 → PCM16 mono с аллокацией результата (вне горячего пути).</summary>
    public static byte[] Pcm16ToPcm16Mono(byte[] src, int inputRate, int inputChannels, int outputRate)
    {
        var dst = new byte[Math.Max(2, GetOutputByteCount(src.Length, inputRate, inputChannels, outputRate))];
        var written = Pcm16ToPcm16Mono(src, inputRate, inputChannels, outputRate, dst);
        if (written == dst.Length) return dst;
        var exact = new byte[written];
        dst.AsSpan(0, written).CopyTo(exact);
        return exact;
    }

    /// <summary>Удобная обёртка: float32 → PCM16 mono с аллокацией результата (вне горячего пути).</summary>
    public static byte[] Float32ToPcm16Mono(byte[] src, int inputRate, int inputChannels, int outputRate)
    {
        var dst = new byte[Math.Max(2, GetOutputByteCount(src.Length / 2, inputRate, inputChannels, outputRate))];
        var written = Float32ToPcm16Mono(src, inputRate, inputChannels, outputRate, dst);
        if (written == dst.Length) return dst;
        var exact = new byte[written];
        dst.AsSpan(0, written).CopyTo(exact);
        return exact;
    }

    /// <summary>Те же обёртки для span-входа (NAudio e.Buffer.AsSpan — без копии в массив до конвертации).</summary>
    public static byte[] Pcm16ToPcm16Mono(ReadOnlySpan<byte> src, int inputRate, int inputChannels, int outputRate)
    {
        var dst = new byte[Math.Max(2, GetOutputByteCount(src.Length, inputRate, inputChannels, outputRate))];
        var written = Pcm16ToPcm16Mono(src, inputRate, inputChannels, outputRate, dst);
        if (written == dst.Length) return dst;
        var exact = new byte[written];
        dst.AsSpan(0, written).CopyTo(exact);
        return exact;
    }

    /// <inheritdoc cref="Pcm16ToPcm16Mono(ReadOnlySpan{byte},int,int,int)"/>
    public static byte[] Float32ToPcm16Mono(ReadOnlySpan<byte> src, int inputRate, int inputChannels, int outputRate)
    {
        var dst = new byte[Math.Max(2, GetOutputByteCount(src.Length / 2, inputRate, inputChannels, outputRate))];
        var written = Float32ToPcm16Mono(src, inputRate, inputChannels, outputRate, dst);
        if (written == dst.Length) return dst;
        var exact = new byte[written];
        dst.AsSpan(0, written).CopyTo(exact);
        return exact;
    }

    /// <summary>RMS PCM16-фрейма (0..1), без промежуточных аллокаций.</summary>
    public static float RmsPcm16(ReadOnlySpan<byte> pcm16)
    {
        var samples = pcm16.Length / 2;
        if (samples == 0) return 0f;
        double sum = 0;
        for (var i = 0; i < samples; i++)
        {
            double s = BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(i * 2, 2));
            sum += s * s;
        }
        return (float)(Math.Sqrt(sum / samples) / 32768.0);
    }

    /// <summary>
    /// RMS и среднее (DC offset) PCM16-фрейма за один проход — для Barge-In.
    /// </summary>
    public static void RmsAndMeanPcm16(ReadOnlySpan<byte> pcm16, out float rms, out float mean)
    {
        var samples = pcm16.Length / 2;
        if (samples == 0)
        {
            rms = 0f;
            mean = 0f;
            return;
        }
        double sumSq = 0;
        double sum = 0;
        for (var i = 0; i < samples; i++)
        {
            double s = BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(i * 2, 2));
            sumSq += s * s;
            sum += s;
        }
        rms = (float)(Math.Sqrt(sumSq / samples) / 32768.0);
        mean = (float)(sum / samples / 32768.0);
    }

    private static void DecodePcm16ToMono(ReadOnlySpan<byte> src, int channels, int frames, float[] dst)
    {
        if (channels == 1)
        {
            for (var i = 0; i < frames; i++)
                dst[i] = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(i * 2, 2)) / 32768f;
            return;
        }
        var stride = channels * 2;
        for (var i = 0; i < frames; i++)
        {
            var baseIdx = i * stride;
            var sum = 0f;
            for (var c = 0; c < channels; c++)
                sum += BinaryPrimitives.ReadInt16LittleEndian(src.Slice(baseIdx + c * 2, 2));
            dst[i] = sum / (32768f * channels);
        }
    }

    private static void DecodeFloat32ToMono(ReadOnlySpan<byte> src, int channels, int frames, float[] dst)
    {
        if (channels == 1)
        {
            for (var i = 0; i < frames; i++)
                dst[i] = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(i * 4, 4));
            return;
        }
        var stride = channels * 4;
        for (var i = 0; i < frames; i++)
        {
            var baseIdx = i * stride;
            var sum = 0f;
            for (var c = 0; c < channels; c++)
                sum += BinaryPrimitives.ReadSingleLittleEndian(src.Slice(baseIdx + c * 4, 4));
            dst[i] = sum / channels;
        }
    }

    private static void ResampleToPcm16(
        float[] src,
        int srcLength,
        int inputRate,
        int outputRate,
        int outSamples,
        Span<byte> dst)
    {
        var maxBytes = outSamples * 2;
        if (dst.Length < maxBytes) outSamples = dst.Length / 2;
        if (srcLength == 0 || outSamples <= 0) return;

        var ratio = (double)outputRate / inputRate;
        for (var i = 0; i < outSamples; i++)
        {
            double value;
            if (inputRate == outputRate)
            {
                value = src[Math.Min(i, srcLength - 1)];
            }
            else
            {
                var sourceIndex = i / ratio;
                var i0 = (int)sourceIndex;
                var i1 = Math.Min(i0 + 1, srcLength - 1);
                var t = sourceIndex - i0;
                value = src[i0] * (1 - t) + src[i1] * t;
            }
            var clamped = value > 1.0 ? 1.0 : value < -1.0 ? -1.0 : value;
            var s = (short)Math.Clamp((int)Math.Round(clamped * 32767.0), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 2, 2), s);
        }
    }

    // 17-tap Hamming-windowed sinc lowpass — тот же фильтр, что у Audio.Resampler:
    // cutoff 0.15·fs (7200 Гц при 48 кГц входе): речь 0–4 кГц проходит без потерь,
    // >8 кГц давится на −50 дБ перед даунсемплингом (анти-алиасинг).
    private static readonly float[] AntiAliasKernel = BuildKernel();

    private static float[] BuildKernel()
    {
        const double cutoff = 0.15;
        const int taps = 17;
        const int half = taps / 2;
        var k = new float[taps];
        for (var i = 0; i < taps; i++)
        {
            var n = i - half;
            double sinc;
            if (Math.Abs(n) < 1e-9)
                sinc = 2.0 * cutoff;
            else
                sinc = Math.Sin(2.0 * Math.PI * cutoff * n) / (Math.PI * n);
            var hamming = 0.54 - 0.46 * Math.Cos(2.0 * Math.PI * i / (taps - 1));
            k[i] = (float)(sinc * hamming);
        }
        return k;
    }

    private static void LowPass17Tap(ReadOnlySpan<float> input, float[] output)
    {
        var half = AntiAliasKernel.Length / 2;
        for (var i = 0; i < input.Length; i++)
        {
            var sum = 0f;
            for (var k = -half; k <= half; k++)
            {
                var idx = Math.Clamp(i + k, 0, input.Length - 1);
                sum += input[idx] * AntiAliasKernel[k + half];
            }
            output[i] = sum;
        }
    }
}
