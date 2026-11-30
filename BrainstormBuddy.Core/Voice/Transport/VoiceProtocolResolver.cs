using System.Text;
using System.Text.RegularExpressions;

namespace BrainstormBuddy.Voice.Transport;

/// <summary>
/// Выбор облачного протокола фулл-дуплекс голосового режима (TZ §4.2.3).
/// Ручной выбор фиксирует <c>"openai-realtime"</c> / <c>"gemini-live"</c>;
/// <c>"auto"</c> определяет протокол по имени модели и endpoint'у.
/// Также распознаёт известные REST-only chat-модели витрины Surplus,
/// чтобы диагностика WebSocket-апгрейда (HTTP 404/400) давала понятную
/// подсказку «это не Realtime/Live модель», а не голую ошибку.
/// </summary>
public static class VoiceProtocolResolver
{
    /// <summary>REST-only chat-модели витрины Surplus (текст/медиа → текст через /chat/completions).</summary>
    private static readonly string[] s_restOnlyModelIds =
    {
        "qwen3.8-omni-flash",
        "gemini-3.8-flash",
        "gpt-6-astra",
    };

    /// <summary>
    /// Резолвит протокол по настройкам: <c>"openai-realtime"</c> → <see cref="VoiceProtocolKind.OpenAiRealtime"/>,
    /// <c>"gemini-live"</c> → <see cref="VoiceProtocolKind.GeminiLive"/>,
    /// <c>"grok-realtime"</c> → <see cref="VoiceProtocolKind.GrokRealtime"/>,
    /// <c>"gpt-live"</c> → <see cref="VoiceProtocolKind.GptLive"/>, <c>"auto"</c>/прочее — эвристика:
    /// модель содержит <c>gemini</c> или baseUrl указывает на <c>generativelanguage.googleapis.com</c> /
    /// <c>BidiGenerateContent</c> → Gemini Live; на точном AIMLAPI-endpoint'е — протокол семейства
    /// из <see cref="AimlapiVoiceCatalog.FindModel"/>; иначе OpenAI Realtime.
    /// </summary>
    public static VoiceProtocolKind Resolve(string? protocol, string? model, string? baseUrl)
    {
        if (string.Equals(protocol, "openai-realtime", StringComparison.OrdinalIgnoreCase))
            return VoiceProtocolKind.OpenAiRealtime;
        if (string.Equals(protocol, "gemini-live", StringComparison.OrdinalIgnoreCase))
            return VoiceProtocolKind.GeminiLive;
        if (string.Equals(protocol, "grok-realtime", StringComparison.OrdinalIgnoreCase))
            return VoiceProtocolKind.GrokRealtime;
        if (string.Equals(protocol, "gpt-live", StringComparison.OrdinalIgnoreCase))
            return VoiceProtocolKind.GptLive;

        // "auto" / пусто / неизвестное значение — эвристика по модели и endpoint'у.
        if (!string.IsNullOrWhiteSpace(model)
            && model.Contains("gemini", StringComparison.OrdinalIgnoreCase))
        {
            return VoiceProtocolKind.GeminiLive;
        }
        if (!string.IsNullOrWhiteSpace(baseUrl)
            && (baseUrl.Contains("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase)
                || baseUrl.Contains("BidiGenerateContent", StringComparison.OrdinalIgnoreCase)))
        {
            return VoiceProtocolKind.GeminiLive;
        }
        if (AimlapiVoiceCatalog.IsEndpoint(baseUrl)
            && AimlapiVoiceCatalog.FindModel(model) is { } aimlapiModel)
        {
            return aimlapiModel.Protocol;
        }
        return VoiceProtocolKind.OpenAiRealtime;
    }

    /// <summary>
    /// Модель — известная REST-only chat-модель (у неё нет Realtime/Live WS-роута).
    /// Маркеры <c>realtime</c>/<c>live</c> в ID отменяют совпадение:
    /// <c>qwen3.8-omni-flash-realtime</c> — настоящая realtime-модель,
    /// <c>gemini-3.8-live</c> — live-модель, а не REST-only.
    /// </summary>
    public static bool IsKnownRestOnlyChatModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;
        var m = model.Trim();
        if (m.Contains("realtime", StringComparison.OrdinalIgnoreCase)
            || m.Contains("live", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        foreach (var id in s_restOnlyModelIds)
        {
            if (m.Equals(id, StringComparison.OrdinalIgnoreCase)
                || m.Contains(id, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Фабрика протокола для транспорта и пробника (internal — публичный контракт не расширяем).</summary>
    internal static IVoiceSessionProtocol Create(VoiceProtocolKind kind, VoiceProtocolContext context)
        => kind switch
        {
            VoiceProtocolKind.GeminiLive => new GeminiLiveProtocol(context),
            VoiceProtocolKind.GptLive => new GptLiveProtocol(context),
            VoiceProtocolKind.GrokRealtime => new OpenAiRealtimeProtocol(context, useGrokDialect: true),
            _ => new OpenAiRealtimeProtocol(context),
        };
}

/// <summary>Общие хелперы построения ws/wss URI обоих облачных протоколов.</summary>
internal static class VoiceWsUri
{
    /// <summary>Создаёт <see cref="UriBuilder"/> со схемой ws/wss по http/https базовому URL.</summary>
    public static UriBuilder Create(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new FormatException("Voice BaseUrl is empty.");
        var trimmed = baseUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new FormatException($"Voice BaseUrl '{trimmed}' is not a valid absolute URI.");
        var ub = new UriBuilder(uri);
        ub.Scheme = uri.Scheme switch
        {
            "https" or "wss" => "wss",
            "http" or "ws" => "ws",
            _ => "wss",
        };
        return ub;
    }

    /// <summary>Устанавливает query-параметр, заменяя существующий ключ (сохраняя прочие параметры).</summary>
    public static void SetQueryParam(UriBuilder ub, string key, string value)
    {
        var encoded = $"{key}={Uri.EscapeDataString(value)}";
        var query = ub.Query;
        if (string.IsNullOrEmpty(query))
        {
            ub.Query = encoded;
            return;
        }
        var parts = query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).ToList();
        var prefix = key + "=";
        var index = parts.FindIndex(p => p.StartsWith(prefix, StringComparison.Ordinal));
        if (index >= 0) parts[index] = encoded;
        else parts.Add(encoded);
        ub.Query = string.Join('&', parts);
    }

    /// <summary>Есть ли в query параметр с указанным ключом.</summary>
    public static bool HasQueryParam(UriBuilder ub, string key)
    {
        var query = ub.Query;
        if (string.IsNullOrEmpty(query)) return false;
        var prefix = key + "=";
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith(prefix, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// Строка URI для диагностики: значения чувствительных query-ключей
    /// (<c>key</c>, <c>api_key</c>, <c>access_token</c>) маскируются.
    /// </summary>
    public static string Sanitize(Uri uri)
    {
        var text = uri.ToString();
        return Regex.Replace(
            text,
            "([?&](?:key|api[_-]?key|access_token)=)[^&\\s]+",
            "$1***",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>Собирает человекочитаемый итог handshake-ошибки для диагностики.</summary>
    public static string DescribeConnectError(Exception ex)
    {
        var sb = new StringBuilder(ex.GetType().Name);
        sb.Append(": ").Append(ex.Message);
        if (ex.InnerException != null)
            sb.Append(" (").Append(ex.InnerException.Message).Append(')');
        return sb.ToString();
    }
}
