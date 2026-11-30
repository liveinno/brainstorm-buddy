using BrainstormBuddy.Config;

namespace BrainstormBuddy.Voice.Transport;

/// <summary>
/// Один realtime/live-голосовой профиль модели каталога AIMLAPI.
/// Данные — primary-доки docs.aimlapi.com (capabilities/realtime-sessions +
/// api-references/realtime-models/&lt;vendor&gt;/&lt;model&gt;) и живой GET
/// /v1/realtime/models от 2026-11-20 (.work/voice-2441-release).
/// </summary>
public sealed record AimlapiVoiceModel
{
    /// <summary>Канонический (provider-prefixed) ID, который шлюз объявляет в /v1/realtime/models.</summary>
    public required string Id { get; init; }

    /// <summary>Протокол семейства: OpenAI Realtime GA / xAI-диалект / GPT-Live / Gemini Live.</summary>
    public required VoiceProtocolKind Protocol { get; init; }

    /// <summary>Документированные встроенные голоса (на провод уходят как есть).</summary>
    public required IReadOnlyList<string> VoiceNames { get; init; }

    /// <summary>Голос по умолчанию при пустом поле настроек.</summary>
    public required string DefaultVoice { get; init; }

    /// <summary>Формы ID, которые подставляем в селектор UI (canonical + документированные алиасы).</summary>
    public required IReadOnlyList<string> SelectorIds { get; init; }
}

/// <summary>
/// Единый источник документированных realtime-моделей api.aimlapi.com:
/// канонические ID, алиасы, wire-протокол семейства и его встроенные голоса.
/// Пять моделей объявлены живым GET /v1/realtime/models (2026-11-20):
/// openai/gpt-realtime-2.1, openai/gpt-realtime-2.1-mini,
/// x-ai/grok-voice-think-fast-2.0, openai/gpt-live-1, google/gemini-3.8-live.
/// Алиасы принимаем только документированные (hint-блоки «valid for the
/// following models» на страницах api-references/realtime-models): bare-формы
/// всех моделей + x-ai/grok-voice-latest/grok-voice-latest (всегда открывают
/// сессию на think-fast-2.0) + models/-префиксы Gemini (документированные
/// значения поля setup.model).
/// </summary>
public static class AimlapiVoiceCatalog
{
    private const string AimlapiHost = "api.aimlapi.com";

    /// <summary>10 built-in voices OpenAI Realtime GA — один набор у full и mini
    /// (docs.aimlapi.com/api-references/realtime-models/openai/gpt-realtime-2.1,
    /// session.audio.output.voice). Runtime-проверен marin; сервер отвергает всё
    /// вне списка ошибкой unsupported_voice (owner app.log, voice=Kore).</summary>
    private static readonly string[] s_openAiRealtimeVoices =
        { "alloy", "ash", "ballad", "cedar", "coral", "echo", "marin", "sage", "shimmer", "verse" };

    /// <summary>26 built-in voices xAI-диалекта Grok Voice (документированы
    /// case-insensitive; session.voice, страница xai/grok-voice-think-fast-2.0).</summary>
    private static readonly string[] s_grokVoices =
        { "eve", "ara", "leo", "rex", "sal", "carina", "zagan", "helix", "orion",
          "luna", "iris", "altair", "zenith", "perseus", "helios", "lux", "kepler",
          "rigel", "cosmo", "celeste", "ursa", "sirius", "lumen", "castor", "naksh",
          "atlas" };

    /// <summary>31 built-in voice GPT-Live (session.audio.output.voice, страница
    /// openai/gpt-live-1): 10 тембров Realtime GA + 21 новый.</summary>
    private static readonly string[] s_gptLiveVoices =
        { "alloy", "ash", "ballad", "beacon", "bossa", "brise", "cedar", "cinder",
          "coral", "delta", "echo", "flitz", "gleam", "harema", "juni", "marin",
          "meridian", "nira", "noeul", "nuri", "quartz", "ripple", "sage", "shida",
          "shimmer", "sillage", "stone", "tempo", "verse", "vesper", "willow" };

    /// <summary>30 HD-голосов Gemini Live API (документированы с заглавной:
    /// Puck, Kore…; docs.cloud.google.com configure-language-voice — тот же набор
    /// принимает AIMLAPI gemini-3.8-live через prebuiltVoiceConfig.voiceName).</summary>
    private static readonly string[] s_geminiLiveVoices =
        { "Puck", "Charon", "Kore", "Fenrir", "Leda", "Orus", "Aoede", "Callirrhoe",
          "Autonoe", "Enceladus", "Iapetus", "Umbriel", "Algieba", "Despina",
          "Erinome", "Algenib", "Rasalgethi", "Laomedeia", "Achernar", "Alnilam",
          "Schedar", "Gacrux", "Pulcherrima", "Achird", "Zubenelgenubi",
          "Vindemiatrix", "Sadachbia", "Sadaltager", "Sulafat", "Zephyr" };

    /// <summary>Пять realtime-моделей шлюза в объявленном порядке: обе GPT Realtime,
    /// Grok Voice (xAI-диалект), GPT-Live (session.start), Gemini Live.</summary>
    public static readonly IReadOnlyList<AimlapiVoiceModel> Models = new AimlapiVoiceModel[]
    {
        new()
        {
            Id = "openai/gpt-realtime-2.1",
            Protocol = VoiceProtocolKind.OpenAiRealtime,
            VoiceNames = s_openAiRealtimeVoices,
            DefaultVoice = VoiceConfig.DefaultVoiceName, // "alloy" — дефолт приложения (для GA-ветки wire-дефолт "marin")
            SelectorIds = new[] { "openai/gpt-realtime-2.1", "gpt-realtime-2.1" },
        },
        new()
        {
            Id = "openai/gpt-realtime-2.1-mini",
            Protocol = VoiceProtocolKind.OpenAiRealtime,
            VoiceNames = s_openAiRealtimeVoices,
            DefaultVoice = VoiceConfig.DefaultVoiceName,
            SelectorIds = new[] { "openai/gpt-realtime-2.1-mini", "gpt-realtime-2.1-mini" },
        },
        new()
        {
            Id = "x-ai/grok-voice-think-fast-2.0",
            Protocol = VoiceProtocolKind.GrokRealtime,
            VoiceNames = s_grokVoices,
            DefaultVoice = "eve", // voice из официального примера session.update
            SelectorIds = new[]
            {
                "x-ai/grok-voice-think-fast-2.0", "grok-voice-think-fast-2.0",
                "x-ai/grok-voice-latest", "grok-voice-latest",
            },
        },
        new()
        {
            Id = "openai/gpt-live-1",
            Protocol = VoiceProtocolKind.GptLive,
            VoiceNames = s_gptLiveVoices,
            DefaultVoice = "marin", // voice из официального примера session.start
            SelectorIds = new[] { "openai/gpt-live-1", "gpt-live-1" },
        },
        new()
        {
            Id = "google/gemini-3.8-live",
            Protocol = VoiceProtocolKind.GeminiLive,
            VoiceNames = s_geminiLiveVoices,
            DefaultVoice = "Puck", // wire-дефолт GeminiLiveProtocol
            SelectorIds = new[] { "google/gemini-3.8-live", "gemini-3.8-live" },
        },
    };

    private static readonly IReadOnlyDictionary<string, AimlapiVoiceModel> s_byId =
        BuildLookup();

    /// <summary>Все ID, которые селектор UI предлагает на api.aimlapi.com
    /// (canonical + документированные алиасы; models/-формы Gemini — только ввод,
    /// в селекторе не дублируем).</summary>
    public static IReadOnlyList<string> SelectorIds { get; } =
        Models.SelectMany(m => m.SelectorIds).ToArray();

    /// <summary>true, если Base URL указывает ровно на хост api.aimlapi.com
    /// (схема http/https/ws/wss и порт допускаются; субдомены и строки вида
    /// «…aimlapi.com.evil» — нет).</summary>
    public static bool IsEndpoint(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return false;
        var s = baseUrl.Trim();
        var schemeEnd = s.IndexOf("://", StringComparison.Ordinal);
        var hostPort = schemeEnd >= 0 ? s[(schemeEnd + 3)..] : s;
        var slash = hostPort.IndexOf('/');
        if (slash >= 0) hostPort = hostPort[..slash];
        var colon = hostPort.IndexOf(':');
        var host = colon >= 0 ? hostPort[..colon] : hostPort;
        return string.Equals(host, AimlapiHost, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Канонический регистр имени голоса каталога для провода: lookup
    /// case-insensitive (шлюз/UI принимают любой регистр), на провод уходит
    /// документированная форма (Gemini — заглавная, остальные — строчная).
    /// Голос вне набора модели возвращается как введён — кастомный endpoint
    /// может знать свои имена, шлюз сам ответит unsupported_voice.</summary>
    public static string? CanonicalizeVoice(string? model, string? voice)
    {
        if (string.IsNullOrWhiteSpace(voice)) return voice;
        var trimmed = voice.Trim();
        var m = FindModel(model);
        if (m == null) return trimmed;
        foreach (var v in m.VoiceNames)
        {
            if (string.Equals(v, trimmed, StringComparison.OrdinalIgnoreCase))
                return v;
        }
        return trimmed;
    }

    /// <summary>Модель каталога по каноническому ID или документированному алиасу
    /// (OrdinalIgnoreCase — шлюз и UI допускают любой регистр; null — ввод не из
    /// каталога).</summary>
    public static AimlapiVoiceModel? FindModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;
        return s_byId.TryGetValue(model.Trim(), out var m) ? m : null;
    }

    private static IReadOnlyDictionary<string, AimlapiVoiceModel> BuildLookup()
    {
        var map = new Dictionary<string, AimlapiVoiceModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in Models)
        {
            // Canonical + все селекторные формы.
            map[m.Id] = m;
            foreach (var alias in m.SelectorIds)
                map[alias] = m;
        }
        // Документированные формы поля setup.model у Gemini (models/-префикс):
        // принимаем на вводе, но в селектор не добавляем.
        var gemini = Models[^1];
        map["models/gemini-3.8-live"] = gemini;
        map["models/google/gemini-3.8-live"] = gemini;
        return map;
    }
}
