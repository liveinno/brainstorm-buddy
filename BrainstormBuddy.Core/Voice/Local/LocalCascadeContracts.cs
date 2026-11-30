using BrainstormBuddy.Config;
using BrainstormBuddy.Stt;

namespace BrainstormBuddy.Voice.Local;

/// <summary>
/// Аренда нативного STT-движка GigaAM v3 без повторной загрузки ONNX-весов, если приложение уже держит экземпляр.
/// </summary>
public sealed class LocalVoiceSttLease(IGigaamSttEngine engine, bool ownsEngine) : IDisposable
{
    public IGigaamSttEngine Engine { get; } = engine ?? throw new ArgumentNullException(nameof(engine));
    public bool OwnsEngine { get; } = ownsEngine;

    public void Dispose()
    {
        if (OwnsEngine)
        {
            Engine.Dispose();
        }
    }
}

/// <summary>
/// Делегат получения локального STT-движка GigaAM v3 для голосового каскада.
/// </summary>
public delegate LocalVoiceSttLease? LocalVoiceSttResolver(VoiceConfig voiceConfig, out string? error);

/// <summary>
/// Разрешённые параметры OpenAI-совместимой диалоговой LLM для локального голосового каскада.
/// </summary>
public sealed record LocalVoiceLlmEndpoint(
    string BaseUrl,
    string ApiKey,
    string Model,
    IReadOnlyDictionary<string, string>? ExtraHeaders = null,
    bool UsesMainLlm = false,
    /// <summary>Глубина рассуждений из VoiceLocalConfig.LocalVoiceLlmReasoningEffort:
    /// null/"" — поле не шлём; "none"|"minimal"|"low"|"medium"|"high" — шлём
    /// в формате провайдера (reasoning_effort / reasoning.effort).</summary>
    string? ReasoningEffort = null);

/// <summary>
/// Сообщение диалоговой истории локального голосового каскада (system / user / assistant / tool).
/// </summary>
public sealed record LocalVoiceChatMessage(
    string Role,
    string? Content,
    string? ToolCallId = null,
    string? ToolName = null,
    IReadOnlyList<VoiceToolCallRequest>? ToolCalls = null);

/// <summary>
/// Событие потокового SSE-ответа диалоговой LLM (/chat/completions?stream=true).
/// </summary>
public sealed record LocalVoiceStreamEvent(
    string? TextDelta = null,
    VoiceToolCallRequest? ToolCall = null,
    VoiceUsageReport? Usage = null,
    string? FinishReason = null);

/// <summary>
/// Результат проверки отклика локальной диалоговой LLM в настройках.
/// </summary>
public sealed record LocalVoiceLlmProbeResult(
    bool Ok,
    string EndpointUrl,
    string Model,
    double LatencyMs,
    IReadOnlyList<string> AvailableModels,
    string? SampleReply = null,
    string? ErrorMessage = null);

/// <summary>
/// Потоковый клиент OpenAI-совместимой диалоговой LLM (локальный сервер или выбранный профиль Api)
/// с поддержкой SSE-стриминга и вызовов инструментов IVoiceToolRegistry.
/// </summary>
public interface ILocalVoiceLlmClient
{
    IAsyncEnumerable<LocalVoiceStreamEvent> StreamChatAsync(
        LocalVoiceLlmEndpoint endpoint,
        IReadOnlyList<LocalVoiceChatMessage> messages,
        IReadOnlyList<VoiceToolDeclaration> tools,
        CancellationToken ct = default);

    Task<IReadOnlyList<string>> FetchModelsAsync(
        LocalVoiceLlmEndpoint endpoint,
        CancellationToken ct = default);

    Task<LocalVoiceLlmProbeResult> ProbeAsync(
        LocalVoiceLlmEndpoint endpoint,
        CancellationToken ct = default);
}

/// <summary>
/// Потоковый нарезчик ответа LLM по синтагмам/предложениям для минимизации TTFA.
/// </summary>
public interface IVoiceSentenceChunker
{
    IReadOnlyList<string> Push(ReadOnlySpan<char> textDelta);
    string? Flush();
    void Reset();
}

/// <summary>
/// Очистка фрагмента перед передачей в локальный TTS (удаляет Markdown/URL/служебные символы, не трогая текст в чате).
/// </summary>
public interface IVoiceSpeechSanitizer
{
    string SanitizeForTts(string rawText);
}
