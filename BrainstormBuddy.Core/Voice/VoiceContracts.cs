using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Tools;

namespace BrainstormBuddy.Voice;

public enum VoiceTransportState
{
    Disconnected,
    Connecting,
    Ready,
    Listening,
    Thinking,
    Speaking,
    Faulted
}

public enum VoiceVisualState
{
    Idle,
    Listening,
    Thinking,
    MainLlmWorking,
    Speaking,
    /// <summary>Realtime-сессия ждёт результат вызванного инструмента:
    /// отдельный визуал сферы/пилюли, чтобы «тихое» ожидание не выглядело
    /// зависанием.</summary>
    ToolActive,
    /// <summary>Авто-восстановление оборванного канала: отдельный визуал
    /// вместо мигания Error→Idle на каждую попытку (transient-разрывы).</summary>
    Reconnecting,
    Error
}

public enum VoiceAudioSource
{
    Microphone,
    SystemLoopback
}

public enum VoiceInputListenMode
{
    MicOnly,
    MicAndMeetingAudio
}

public enum VoiceProtocolKind
{
    Auto,
    OpenAiRealtime,
    GeminiLive,
    GrokRealtime,
    GptLive
}

public enum VoiceTurnRole
{
    User,
    Assistant,
    System
}

public enum VoiceDiagnosticSeverity
{
    Debug,
    Info,
    Warning,
    Error
}

public sealed record VoiceToolDeclaration(
    string Name,
    string Description,
    JsonObject ParametersJsonSchema,
    VoiceToolExecutionMode ExecutionMode);

public sealed record VoiceSessionStartOptions(
    string TransportMode,
    VoiceProtocolKind Protocol,
    string BaseUrl,
    string ApiKey,
    string Model,
    string VoiceName,
    string SystemInstructions,
    int ContextBudgetTokens,
    IReadOnlyList<VoiceToolDeclaration> Tools,
    int InputSampleRateHz = 24000);

public sealed record VoiceAudioOutputChunk(
    ReadOnlyMemory<byte> Pcm16Mono,
    int SampleRateHz,
    float RmsAmplitude,
    string? ResponseId = null,
    string? ItemId = null)
{
    /// <summary>Text of this synthesized segment, not the raw LLM answer. Null for unlabelled PCM.</summary>
    public string? SpokenText { get; init; }
    public int TrailingSilenceMs { get; init; }
    public CancellationToken SpeechCancellation { get; init; }
    /// <summary>Caption-only stream identity for protocols without a native response ID.</summary>
    public string? CaptionResponseId { get; init; }
    public string? CaptionItemId { get; init; }
}

public sealed record VoiceTranscriptEvent(
    VoiceTurnRole Role,
    string Text,
    bool IsFinal,
    VoiceAudioSource? Source = null,
    string? TurnId = null)
{
    /// <summary>Only supplied by the cloud output-audio transcription channel.</summary>
    public VoiceAudioTranscript? AudioTranscript { get; init; }
}

public readonly record struct VoiceAudioTranscript(
    string? ResponseId = null, string? EventId = null, bool IsSnapshot = false, string? ItemId = null);

public readonly record struct VoiceCaptionBoundary(string? ResponseId, string? ItemId = null, bool Cancelled = false);

/// <summary>Cloud generation can end before the queued PCM finishes playing.</summary>
public interface IVoiceCaptionBoundaries
{
    event Action<VoiceCaptionBoundary>? CaptionBoundary;
}

/// <summary>PCM handed to playback and queued PCM, in milliseconds in one output-buffer epoch.</summary>
public readonly record struct VoicePlaybackClock(int Epoch, double PlayedMs, double QueuedMs, bool IsAvailable);

public sealed record VoiceToolCallRequest(
    string CallId,
    string ToolName,
    JsonElement Arguments,
    string? ResponseId = null)
{
    // Only the host transport can bind a call to the lifetime of a local turn.
    internal CancellationToken TurnCancellation { get; init; }
}

public sealed record VoiceToolCallResult(
    string CallId,
    string ToolName,
    JsonObject Output,
    bool IsError = false,
    bool NonBlocking = false,
    string? FollowUpSpeechHint = null,
    // Отложенный результат ранее подтверждённого (NonBlocking-ack) вызова —
    // локальный каскад отличает им финальный ответ от позднего ack-а,
    // если вейтер уже был снят прерыванием; облачный OpenAI-протокол по нему
    // выбирает кадр: серверный вызов уже закрыт ack-ом, поэтому результат идёт
    // новым элементом conversation, а не повторным function_call_output
    // (иначе шлюз отвечает unknown_call_id).
    bool IsDeferredFollowUp = false,
    // Готовый текст для озвучки БЕЗ повторного хода в LLM: локальный каскад
    // синтезирует его напрямую через TTS-насос (результат поручения звучит
    // сразу, без второго вызова модели и без двойной речи). Облачные
    // транспорты игнорируют поле — их аудио генерирует только серверная
    // модель, поэтому для них путь follow-up через response.create неизменен.
    string? DirectSpeech = null);

public sealed record VoiceUsageReport(
    int InputTextTokens,
    int OutputTextTokens,
    int InputAudioTokens,
    int OutputAudioTokens,
    // Биллинговые секунды сессии — ДЕЛЬТА с предыдущего репорта этого транспорта
    // (транспорты сами вычитают накопленные значения; накопители суммируют).
    double SessionSeconds,
    bool UsageReported = true,
    int InputCachedTextTokens = 0);

public sealed record VoiceDiagnosticEvent(
    VoiceDiagnosticSeverity Severity,
    string Stage,
    string Message,
    double? LatencyMs = null,
    int? HttpStatusCode = null,
    string? RawServerBody = null);

public sealed record VoiceWebSocketProbeResult(
    bool Ok,
    VoiceProtocolKind ResolvedProtocol,
    string EndpointSummary,
    double HandshakeLatencyMs,
    bool SessionConfirmed,
    int? HttpStatusCode = null,
    string? ErrorMessage = null,
    string? RawServerResponse = null);

/// <summary>
/// Сменный транспорт голосового фулл-дуплекс режима:
/// Этап 1 — <c>CloudOmniVoiceTransport</c>, Этап 2 — <c>LocalCascadeVoiceTransport</c>.
/// </summary>
public interface IVoiceTransport : IAsyncDisposable
{
    VoiceTransportState State { get; }

    /// <summary>Транспорт эмитит финальные реплики пользователя
    /// (TranscriptCompleted role=User): серверная input-transcription или
    /// локальный STT каскада. false → основной mic-STT контур обязан сам
    /// зеркалить слова юзера в ленту/журнал (гейт не роняет их в никуда).
    /// Дефолт false — безопасная сторона.</summary>
    bool EmitsInputTranscription => false;

    event Action<VoiceTransportState>? StateChanged;
    event Action<VoiceAudioOutputChunk>? AudioOutputReceived;
    event Action<VoiceTranscriptEvent>? TranscriptDelta;
    event Action<VoiceTranscriptEvent>? TranscriptCompleted;
    event Action<VoiceToolCallRequest>? ToolCallRequested;
    event Action<VoiceUsageReport>? UsageReported;
    event Action<VoiceDiagnosticEvent>? DiagnosticReceived;
    event Action? RemoteInterrupted;

    Task StartAsync(VoiceSessionStartOptions options, CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);

    ValueTask SendAudioFrameAsync(
        ReadOnlyMemory<byte> pcm16MonoFrame,
        int sampleRate,
        VoiceAudioSource source,
        CancellationToken ct = default);

    Task SendTextContextAsync(string systemOrContextUpdate, CancellationToken ct = default);

    Task InterruptOutputAsync(string reason, int? playedAudioMs = null, CancellationToken ct = default);

    Task SubmitToolResultAsync(VoiceToolCallResult result, CancellationToken ct = default);
}

public enum VoiceToolExecutionMode
{
    ImmediateInline,
    /// <summary>Алиас старого имени — то же, что <see cref="ImmediateInline"/>.</summary>
    Sync = ImmediateInline,
    AsyncBackgroundWithFollowUp
}

public sealed class VoiceToolContext
{
    public required string CallId { get; init; }
    public string? MeetingKey { get; init; }
    public long? MemoryMeetingId { get; init; }
    public Action<VoiceToolCallResult>? SubmitAsyncFollowUp { get; init; }
    public Action<bool>? SetBackgroundWorkActive { get; init; }

    // ── BB-079: проброс единого гейта инструментов ─────────────────────
    /// <summary>Scope вызова: реестр/адаптер ограничивает ей доступные группы
    /// инструментов. Ограничивает, никогда не расширяет.</summary>
    public BuddyToolScope Scope { get; init; } = BuddyToolScope.Full;
    /// <summary>Структурный origin вызова; null → адаптер выставит Actor=Voice.</summary>
    public BuddyToolOrigin? Origin { get; init; }
    /// <summary>Подтверждение для Ask, Confirm или защиты после недоверенного ввода.
    /// Если карточка нужна, но обработчика нет, вызов отклоняется.</summary>
    public BuddyApprovalHandler? ApprovalHandler { get; init; }
    /// <summary>Политика активного пространства на момент вызова. Задаёт только хост.</summary>
    public string? SpaceToolAllowlistJson { get; init; }
    public long? PolicySpaceId { get; init; }
    public string? SpaceWorkspacePath { get; init; }
    public Func<bool>? IsCurrentChat { get; init; }
    /// <summary>Общий признак недоверенного ввода для инструментов этого голосового хода.</summary>
    public BuddyToolTurnState? TurnState { get; init; }
    /// <summary>BB-2.62: host-контракт согласия file.* за пределами корней;
    /// пробрасывается в BuddyToolContext голосовых вызовов. null → выход за
    /// корни = отказ без карточки (согласия нет и у voice-канала).</summary>
    public BuddyFileConsentHandler? FileConsentHandler { get; init; }
}

public sealed record VoiceToolExecutionResult(
    JsonObject ImmediatePayload,
    bool IsError = false,
    string? FollowUpSpeechHint = null);

public interface IVoiceTool
{
    string Name { get; }
    string Description { get; }
    JsonObject ParametersJsonSchema { get; }
    VoiceToolExecutionMode ExecutionMode { get; }

    Task<VoiceToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        VoiceToolContext context,
        CancellationToken ct);
}

public interface IVoiceToolRegistry
{
    IReadOnlyList<IVoiceTool> Tools { get; }

    void Register(IVoiceTool tool);
    bool TryGet(string name, out IVoiceTool? tool);
    IReadOnlyList<VoiceToolDeclaration> GetDeclarations();
    JsonArray SerializeOpenAiTools();
    JsonArray SerializeGeminiFunctionDeclarations();

    Task<VoiceToolCallResult> DispatchAsync(
        VoiceToolCallRequest request,
        VoiceToolContext context,
        TimeSpan? timeout = null,
        CancellationToken ct = default);
}

public enum VoiceDelegationScope
{
    CurrentMeeting,
    MemoryAndPastMeetings,
    Attachments,
    Mcp,
    FullAuto
}

public enum VoiceDelegationOutputMode
{
    VoiceBriefAndChatFull,
    ChatArtifactOnly,
    VoiceBriefOnly
}

public sealed record VoiceDelegationRequest(
    string JobId,
    string TaskPrompt,
    VoiceDelegationScope Scope,
    VoiceDelegationOutputMode OutputMode,
    string? MeetingKey = null,
    // BB-079: структурная корреляция к исходному tool-call голосовой сессии
    // (без разбора текста), + scope вызывающего для intersection-политики.
    string? OriginCallId = null,
    BuddyToolScope? ToolScope = null,
    BuddyToolTurnState? TurnState = null);

public sealed record VoiceDelegationCompleted(
    string JobId,
    string TaskPrompt,
    string FullAnswer,
    string VoiceBrief,
    VoiceDelegationOutputMode OutputMode,
    bool Success,
    string? Error = null);

public sealed record VoiceDelegatedJobInfo(
    string JobId,
    string TaskPreview,
    VoiceDelegationScope Scope,
    VoiceDelegationOutputMode OutputMode,
    long EnqueuedUtcMs);

public sealed record VoiceMeetingSnapshot(
    string? MeetingId,
    string MeetingTitle,
    string ActiveScenarioName,
    IReadOnlyList<string> RecentTurns,
    IReadOnlyList<string> AttachedDocuments,
    IReadOnlyList<string> EnabledMcpServers,
    bool MainLlmBusy,
    int ActiveBackgroundJobs,
    // Активные фоновые поручения (id + краткий текст): по ним Omni может
    // ссылаться на конкретную джобу при отмене — счётчика одного мало.
    IReadOnlyList<VoiceDelegatedJobInfo>? ActiveDelegatedJobs = null);

public interface IVoiceMainLlmHost
{
    VoiceMeetingSnapshot GetMeetingSnapshot(int maxRecentTurns = 8);
    Task<VoiceDelegationCompleted> ExecuteDelegatedTaskAsync(VoiceDelegationRequest request, CancellationToken ct);
}

/// <summary>
/// Статус цели основного контура (thread goal) для голосового канала.
/// Жизненным циклом цели владеет хост приложения (App.ThreadGoal): голосовая
/// сторона только читает статус и просит отмену — саму цель она не запускает,
/// не продолжает и не меняет.
/// </summary>
public sealed record VoiceMainGoalStatus(
    bool Running,
    string? Goal = null,
    int Steps = 0,
    string? LastStatus = null);

public interface IVoiceMainGoalHost
{
    Task<VoiceMainGoalStatus> GetMainGoalStatusAsync(CancellationToken ct);
    /// <summary>true — цель была активна и отмена затребована; false — цели
    /// нет/уже завершена (отменять «завершённое» — не воскрешение работы).</summary>
    Task<bool> RequestMainGoalCancelAsync(CancellationToken ct);
}

public interface IVoiceBrainBridge
{
    int ActiveJobCount { get; }

    /// <summary>Активные (ещё не завершённые) поручения — снимок для
    /// ссылок по job_id/task при отмене. Пустой список, когда работы нет.</summary>
    IReadOnlyList<VoiceDelegatedJobInfo> ActiveJobs { get; }

    event Action<int>? ActiveJobCountChanged;
    event Action<VoiceDelegationCompleted>? JobCompleted;

    string EnqueueDelegation(
        string taskPrompt,
        VoiceDelegationScope scope,
        VoiceDelegationOutputMode outputMode,
        string? meetingKey,
        Func<VoiceDelegationCompleted, Task>? onCompletedAsync = null,
        // BB-079: структурный контекст гейта — id вызвавшего tool-call и scope.
        string? originCallId = null,
        BuddyToolScope? toolScope = null,
        BuddyToolTurnState? turnState = null);

    VoiceMeetingSnapshot PeekMeetingState(int maxRecentTurns = 8);

    /// <summary>Отмена КОНКРЕТНОГО поручения по job_id. true — джоба была
    /// активна и отмена затребована; false — не найдена/уже завершена
    /// (повторная отмена завершённого ничего не воскрешает).</summary>
    bool CancelJob(string jobId);

    void CancelAll();
}

/// <summary>
/// BB-079: перехват финальной user-реплики для кастомных голосовых команд.
/// Транспорты с собственным LLM-ходом (LocalCascade) вызывают
/// <see cref="FinalUserTurnInterceptor"/> ПОСЛЕ эмита TranscriptCompleted, но
/// ДО записи хода в историю и вызова LLM; true = реплика съедена командой,
/// в модель её отправлять нельзя. Облачные omni-транспорты гейт не нуждаются:
/// серверная LLM уже «слышала» аудио — команда там исполняется прямым
/// dispatch'ем инструмента без LLM-вызова.
/// </summary>
public interface IVoiceFinalUserTurnGate
{
    Func<string, bool>? FinalUserTurnInterceptor { get; set; }
}

public sealed record VoiceStartupFactEntry(
    long Id,
    string Type,
    string Text,
    DateTime UpdatedUtc);

public sealed record VoiceStartupMeetingEntry(
    long Id,
    DateTime StartedUtc,
    string Title,
    string Summary);

public sealed record VoiceStartupMemoryPack(
    IReadOnlyList<VoiceStartupFactEntry> ActiveFacts,
    IReadOnlyList<VoiceStartupMeetingEntry> RecentMeetings,
    long? PendingSummaryMeetingId,
    string FormattedContextBlock,
    int EstimatedTokens);

public interface IVoiceStartupMemoryPackBuilder
{
    VoiceStartupMemoryPack Build(long? excludeCurrentMeetingId = null);
}

public interface IVoiceAudioPipeline : IDisposable
{
    bool IsRunning { get; }
    bool MicMuted { get; set; }
    VoiceInputListenMode ListenMode { get; set; }
    float CurrentInputLevel { get; }
    float CurrentOutputLevel { get; }
    bool IsOutputPlaying { get; }
    int CurrentResponsePlayedMs { get; }
    /// <summary>PCM bytes currently queued for playback, not the driver's entire working set.</summary>
    long? BufferedOutputBytes => null;
    /// <summary>A stable PCM cursor for captions, separate from the response-relative truncate cursor.</summary>
    VoicePlaybackClock OutputPlaybackClock => default;
    /// <summary>Микрофонный захват реально жив (устройство стартовало и не отвалилось
    /// посреди сессии). false, если старт микрофона не удался либо захват умер —
    /// речь юзера тогда в сессию НЕ идёт, и дедуп основного mic-канала не вправе
    /// её гасить (иначе реплика теряется из обоих контуров).</summary>
    bool MicCaptureActive { get; }

    /// <summary>Микрофонный захват потерян/восстановлен на лету (устройство умерло
    /// посреди сессии). Подписчик (контроллер) пересчитывает границу «сессия слышит».</summary>
    event Action? MicCaptureActiveChanged;


    event Action<ReadOnlyMemory<byte>, int, VoiceAudioSource>? InputFrameReady;
    event Action<double>? BargeInTriggered;

    void Start();
    void Stop();
    void EnqueueOutputPcm16(ReadOnlySpan<byte> pcm16Mono, int sampleRateHz);
    double ClearOutputImmediate();
}
