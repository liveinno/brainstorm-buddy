using BrainstormBuddy.Audio;

namespace BrainstormBuddy.Voice.Local;

/// <summary>
/// Профиль разделения фраз пользователя (endpointing) локального голосового каскада.
/// Иммутабельный снимок «как резать реплику на паузе» для <see cref="LocalCascadeSttStage"/>:
/// VAD-режим, окна подхвата/дотягивания, порог тишины и адаптивный коридор паузы.
///
/// ТЗ Этапа 2: живой диалог без облака — быстрый отклик, поэтому дефолтный порог
/// тишины ~550 мс (коридор 300..2000 мс), а <see cref="PauseAdaptiveController"/>
/// подстраивает паузу в узком диапазоне вокруг него по фактической ритмике речи.
/// </summary>
public sealed record VoiceEndpointProfile
{
    /// <summary>Минимально допустимый порог тишины конца реплики (мс).</summary>
    public const int MinEndpointSilenceMs = 300;

    /// <summary>Максимально допустимый порог тишины конца реплики (мс).</summary>
    public const int MaxEndpointSilenceMs = 2000;

    /// <summary>Дефолтный «быстрый» порог тишины (мс) — комфортный для живого диалога.</summary>
    public const int DefaultEndpointSilenceMs = 550;

    /// <summary>
    /// Рабочая частота кадров для <see cref="AudioBuffer"/>: единый внутренний
    /// сэмплрейт каскада = 16 кГц mono (входной формат GigaAM, удобные 30 мс фреймы).
    /// </summary>
    public const int WorkingSampleRateHz = 16000;

    /// <summary>
    /// Максимальная длина одной реплики (с): форс-сброс чанка по таймеру,
    /// чтобы монолог без паузы не разрастался бесконечно.
    /// </summary>
    public double MaxUtteranceSeconds { get; init; } = 20.0;

    /// <summary>Порог тишины конца реплики (мс) до адаптации (клэмп 300..2000).</summary>
    public int EndpointSilenceMs { get; init; } = DefaultEndpointSilenceMs;

    /// <summary>
    /// Автокалибровка порога RMS под фактический шумовой пол этой сессии
    /// (микрофон/комната/клавиатура у всех разные — фиксированный порог либо
    /// глотает тихую речь, либо реагирует на шорохи).
    /// </summary>
    public bool AutoCalibrateVad { get; init; } = true;

    /// <summary>
    /// Сколько аудио до первого «речевого» фрейма включать в реплику (мс)
    /// — не даём съедать первые согласные фразы.
    /// </summary>
    public int PreRollMs { get; init; } = 400;

    /// <summary>
    /// Хвост после последнего речевого фрейма (мс) — дотягиваем финальные
    /// согласные/шипящие, которые VAD уже считает тишиной.
    /// </summary>
    public int PostRollMs { get; init; } = 300;

    /// <summary>
    /// Перекрытие между последовательными репликами (мс): если фраза резкили
    /// в середине, следующая не начинается «с полуслова».
    /// </summary>
    public int OverlapMs { get; init; } = 500;

    /// <summary>
    /// Минимальная длина речи (мс) для принятия реплики в распознавание —
    /// отсекает клики, кашель, короткие шорохи.
    /// </summary>
    public int MinSpeechMs { get; init; } = 220;

    /// <summary>
    /// Нижняя граница адаптивного коридора паузы (с). Вычисляется из
    /// <see cref="EndpointSilenceMs"/> — но не ниже 0,45 c «быстрого» пола.
    /// </summary>
    public double AdaptiveMinSeconds { get; init; }

    /// <summary>
    /// Верхняя граница адаптивного коридора паузы (с). Ограничена 2,2 c,
    /// чтобы уперевшийся в раздумья собеседник не держал эндпоинт бесконечно.
    /// </summary>
    public double AdaptiveMaxSeconds { get; init; }

    /// <summary>
    /// Строит профиль из порога тишины пользовательской настройки
    /// (<see cref="Config.VoiceLocalConfig.EndpointSilenceMs"/>) с клэмпом
    /// и вычислением адаптивного коридора вокруг него.
    /// </summary>
    public static VoiceEndpointProfile Resolve(int? endpointSilenceMs)
    {
        int silence = endpointSilenceMs ?? DefaultEndpointSilenceMs;
        silence = Math.Clamp(silence, MinEndpointSilenceMs, MaxEndpointSilenceMs);

        // Коридор адаптации: ±~40% вокруг настроенного порога, но не быстрее
        // 0,45 c и не медленнее 2,2 c — «быстрый отклик» ТЗ сохраняется и при
        // медленном пользовательском пороге (коридор просто сдвигается выше).
        double minSec = Math.Max(0.45, silence * 0.70 / 1000.0);
        double maxSec = Math.Min(2.2, Math.Max(minSec + 0.05, silence * 1.60 / 1000.0));

        return new VoiceEndpointProfile
        {
            EndpointSilenceMs = silence,
            AdaptiveMinSeconds = minSec,
            AdaptiveMaxSeconds = maxSec,
        };
    }

    /// <summary>Параметры конструктора <see cref="AudioBuffer"/> (API буфера позиционный).</summary>
    public sealed record BufferTuning(
        int SampleRate,
        int MaxChunkSeconds,
        double SilenceSeconds,
        int VadMode,
        int PreRollMs,
        int PostRollMs,
        int OverlapMs,
        int MinSpeechMs,
        bool AutoCalibrate);

    /// <summary>Конфиг <see cref="AudioBuffer"/> под этот профиль.</summary>
    public BufferTuning ToBufferTuning()
        => new(
            SampleRate: WorkingSampleRateHz,
            MaxChunkSeconds: (int)Math.Ceiling(MaxUtteranceSeconds),
            SilenceSeconds: EndpointSilenceMs / 1000.0,
            VadMode: 3, // VeryAggressive: RMS + ZCR отсекает широкополосный шум
            PreRollMs: PreRollMs,
            PostRollMs: PostRollMs,
            OverlapMs: OverlapMs,
            MinSpeechMs: MinSpeechMs,
            AutoCalibrate: AutoCalibrateVad);

    /// <summary>Конфиг <see cref="PauseAdaptiveController"/> под этот профиль.</summary>
    public AdaptiveEndpointConfig ToAdaptiveConfig()
        => new()
        {
            MinGapMs = 120, // внутрисловесные паузы (к/п/т-взрывы) не считаем паузой фразы
            MinSamples = 6,
            Window = 32,
            MinSeconds = AdaptiveMinSeconds,
            MaxSeconds = AdaptiveMaxSeconds,
        };
}
