using BrainstormBuddy.Config;

namespace BrainstormBuddy.Voice.Tts;

public enum LocalTtsEngineKind
{
    Auto,
    Qwen3Tts,
    SileroV56
}

public enum LocalTtsAcceleration
{
    Auto,
    Cuda,
    DirectMl,
    Cpu
}

/// <summary>
/// Потоковый аудио-чанк локального синтезатора (PCM16 mono).
/// </summary>
public sealed record LocalTtsAudioChunk(
    ReadOnlyMemory<byte> Pcm16Mono,
    int SampleRateHz,
    bool IsFinalChunk = false)
{
    /// <summary>Text synthesized into this PCM segment. Silence placeholders have no text.</summary>
    public string? SpokenText { get; init; }
    public int TrailingSilenceMs { get; init; }
}

/// <summary>
/// Состояние и фактический execution provider локального TTS-движка.
/// </summary>
public sealed record LocalTtsEngineStatus(
    bool Available,
    string EngineId,
    string DisplayName,
    string ActiveBackend,
    bool IsLoaded,
    string ModelPath,
    long EstimatedVramMb,
    string? ErrorMessage = null);

/// <summary>Этапы прогрева локального TTS (модель/движок/проверка звука) для UI-баннера VoiceWindow.</summary>
public enum TtsWarmupStage
{
    /// <summary>Проверяем наличие файлов модели и кеш прогретого движка.</summary>
    Checking,
    /// <summary>Докачиваем отсутствующие веса модели (первый запуск может занять 1-2 мин).</summary>
    Downloading,
    /// <summary>Загружаем веса и прогреваем ONNX-сессию движка.</summary>
    Warming,
    /// <summary>Проверяем, что прогретый движок реально выдаёт аудио.</summary>
    Verifying,
    /// <summary>Голос готов: прогрев завершён, аудио-вывод подтверждён реальным сигналом.</summary>
    Ready,
    /// <summary>Прогрев не удался (см. сообщение).</summary>
    Failed,
}

/// <summary>
/// Точка прогресса прогрева локального TTS. <see cref="Message"/> — готовая
/// русская строка для пользователя; <see cref="Percent"/> — 0-100 либо null
/// (indeterminate); <see cref="IsAudioVerified"/> — true, когда реальный
/// аудио-вывод уже подтверждён (только тогда голос считается готовым к диалогу).
/// </summary>
public sealed record TtsWarmupProgress(
    TtsWarmupStage Stage,
    string Message,
    int? Percent = null,
    bool IsAudioVerified = false);

/// <summary>
/// Снимок памяти NVIDIA GPU (nvidia-smi / NVML) для UI и диагностики.
/// </summary>
public sealed record LocalTtsGpuMemoryInfo(
    bool HasNvidiaGpu,
    string GpuName,
    long UsedVramMb,
    long FreeVramMb,
    long TotalVramMb);

/// <summary>
/// Запрос синтеза одной подготовленной фразы.
/// </summary>
public sealed record LocalTtsSynthesisRequest(
    string Text,
    string Language = "russian",
    string VoicePreset = "denis",
    string? ReferenceWavPath = null,
    string? ReferenceTranscript = null,
    string SileroSpeaker = "xenia",
    int SileroSampleRate = 48000,
    double SpeechSpeed = 1.0,
    LocalTtsAcceleration Acceleration = LocalTtsAcceleration.Auto);

/// <summary>
/// Результат пробного синтеза в настройках («Проверить локальную озвучку»).
/// </summary>
public sealed record LocalTtsPreviewResult(
    bool Ok,
    LocalTtsEngineStatus EngineStatus,
    byte[] Pcm16Mono,
    int SampleRateHz,
    double WarmupOrFirstChunkMs,
    double TotalSynthesisMs,
    double AudioDurationSec,
    string? ErrorMessage = null);

/// <summary>
/// Контракт внутрипроцессного C# TTS-движка (без дочерних процессов Python).
/// Реализации: SileroV56TtsEngine (Silero 5.6 RU, CPU) и OnnxLocalTtsEngine (опциональная разработческая сборка).
/// </summary>
public interface ILocalTtsEngine : IAsyncDisposable
{
    string EngineId { get; }
    string DisplayName { get; }
    string ActiveBackend { get; }
    bool IsLoaded { get; }
    long EstimatedVramMb { get; }

    LocalTtsEngineStatus InspectStatus(VoiceLocalConfig config);

    Task WarmupAsync(LocalTtsSynthesisRequest? defaults = null, CancellationToken ct = default);

    IAsyncEnumerable<LocalTtsAudioChunk> SynthesizeStreamingAsync(
        LocalTtsSynthesisRequest request,
        CancellationToken ct = default);

    Task UnloadAsync(CancellationToken ct = default);
}

/// <summary>
/// Докачка отсутствующих локальных TTS-моделей при первом запуске (см.
/// <see cref="LocalTtsModelDownloader"/>). Вызывается EnsureWarm до перебора
/// кандидатов; прогресс — человекочитаемой строкой для UI/логов.
/// </summary>
public interface ILocalTtsModelDownloader
{
    Task EnsureAsync(
        LocalTtsEngineKind kind,
        string modelsRoot,
        IProgress<string>? progress,
        CancellationToken ct = default);
}


/// <summary>
/// Координатор жизненного цикла локальных TTS-двигов в процессе:
/// выбор локального движка, кеш прогретых сессий между репликами,
/// автовыгрузка по таймауту простоя / при закрытии VoiceWindow и ручное освобождение VRAM.
/// </summary>
public interface ILocalTtsManager : IAsyncDisposable
{
    string ActiveEngineSummary { get; }
    LocalTtsEngineStatus? CurrentStatus { get; }

    event Action<LocalTtsEngineStatus>? StatusChanged;

    /// <summary>Прогресс докачки TTS-моделей при первом запуске (человекочитаемая строка).</summary>
    event Action<string>? DownloadProgress;

    IReadOnlyList<LocalTtsEngineStatus> InspectAll(VoiceLocalConfig config);

    LocalTtsGpuMemoryInfo QueryGpuMemory();

    Task<LocalTtsEngineStatus> EnsureWarmAsync(VoiceLocalConfig config, CancellationToken ct = default);

    IAsyncEnumerable<LocalTtsAudioChunk> SynthesizeStreamingAsync(
        string text,
        VoiceLocalConfig config,
        string? sileroProsodyText = null,
        CancellationToken ct = default);

    Task<LocalTtsPreviewResult> SynthesizePreviewAsync(
        string sampleText,
        VoiceLocalConfig config,
        CancellationToken ct = default);

    void NotifyVoiceWindowOpened(VoiceLocalConfig config);

    Task NotifyVoiceWindowClosedAsync(VoiceLocalConfig config, CancellationToken ct = default);

    Task UnloadAllAsync(CancellationToken ct = default);
}
