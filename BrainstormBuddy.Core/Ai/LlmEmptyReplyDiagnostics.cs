using BrainstormBuddy.Ai;

namespace BrainstormBuddy.Core.Ai;

/// <summary>Структурная причина пустого ответа LLM (блок 1.6): вместо слепой
/// заглушки «модель промолчала» UI показывает понятную причину и действие.</summary>
public enum LlmEmptyReplyKind
{
    /// <summary>Причина неизвестна / ответ непустой.</summary>
    None,
    /// <summary>HTTP 200, finish_reason=stop, content пустой, повтор не помог.</summary>
    TrueEmpty,
    /// <summary>Пришли только reasoning_content/reasoning (DeepSeek/gpt-oss/thinking),
    /// финального ответа нет.</summary>
    ReasoningOnly,
    /// <summary>finish_reason=length/max_tokens: лимит съеден генерацией/размышлениями.</summary>
    FinishReasonLength,
    /// <summary>HTTP 400/413: context_length_exceeded / prompt too long / request too large.</summary>
    ContextOverflow,
    /// <summary>content_filter / отказ vision/формата изображения / прочий 4xx провайдера.</summary>
    VisionOrProviderRefusal,
    /// <summary>Обрыв соединения, таймаут, битый ответ, 5xx.</summary>
    NetworkOrTimeout,
}

/// <summary>Разобранная причина пустого ответа + деталь для лога/пользователя.</summary>
public sealed record LlmEmptyReplyInfo(
    LlmEmptyReplyKind Kind,
    string? Detail = null,
    int? PromptTokens = null,
    string? FinishReason = null);

/// <summary>
/// Классификатор причин пустого ответа и форматирование понятного сообщения
/// пользователю (блок 1.6). Никогда не возвращает слепое «модель промолчала»,
/// когда причина известна.
/// </summary>
public static class LlmEmptyReplyDiagnostics
{
    /// <summary>Разбор ошибки шага (ToolAskResult.Error / HTTP): null — когда
    /// ошибка говорит сама за себя (отмена/пауза/нет серверов — не «пустой ответ»).</summary>
    public static LlmEmptyReplyInfo? ClassifyFromError(McpError? error)
    {
        if (error == null) return null;
        var code = error.Code ?? "";
        var msg = error.Message ?? "";
        // Не «пустой ответ»: запрос не дошёл до модели или прерван пользователем —
        // UI показывает саму ошибку (Остановлено/Пауза/нет серверов).
        if (code is "CANCELLED" or "LLM_PAUSED" or "APPROVAL_DENIED" or "MCP_DISABLED"
            or "NO_SERVER" or "NO_TOOLS")
            return null;
        if (code == "SERVERS_UNREACHABLE")
            return new LlmEmptyReplyInfo(LlmEmptyReplyKind.NetworkOrTimeout, msg);
        if (code is "TIMEOUT" or "STREAM_ABORTED" or "HTTP")
            return new LlmEmptyReplyInfo(LlmEmptyReplyKind.NetworkOrTimeout, msg);
        if (code == "INTERNAL")
            return new LlmEmptyReplyInfo(LlmEmptyReplyKind.NetworkOrTimeout, msg);
        if (code == "IMG_ADAPTER_UNSUPPORTED")
            return new LlmEmptyReplyInfo(LlmEmptyReplyKind.VisionOrProviderRefusal, msg);
        if (code == "PARSE")
            return new LlmEmptyReplyInfo(LlmEmptyReplyKind.NetworkOrTimeout, msg);
        if (code.StartsWith("HTTP_", StringComparison.OrdinalIgnoreCase))
        {
            var status = int.TryParse(code.AsSpan(5), out var s) ? s : 0;
            if (IsContextOverflow(status, msg))
                return new LlmEmptyReplyInfo(LlmEmptyReplyKind.ContextOverflow, msg);
            if (status is 401 or 403 or 404 or 422 or 400 or 413 or 429)
                return new LlmEmptyReplyInfo(LlmEmptyReplyKind.VisionOrProviderRefusal, msg);
            if (status >= 500 || status == 0)
                return new LlmEmptyReplyInfo(LlmEmptyReplyKind.NetworkOrTimeout, msg);
            return new LlmEmptyReplyInfo(LlmEmptyReplyKind.VisionOrProviderRefusal, msg);
        }
        return new LlmEmptyReplyInfo(LlmEmptyReplyKind.TrueEmpty, $"{code}: {msg}");
    }

    /// <summary>Разбор HTTP-200 с пустым финальным ответом: reasoning-only,
    /// finish_reason=length, provider cap — иначе настоящая пустота.</summary>
    public static LlmEmptyReplyInfo? ClassifyFromResult(
        string? finishReason, bool sawReasoningOnly,
        EmptyAnswerKind? emptyKind,
        int promptTokens = 0, int completionTokens = 0)
    {
        if (sawReasoningOnly)
            return new LlmEmptyReplyInfo(LlmEmptyReplyKind.ReasoningOnly,
                FinishReason: finishReason, PromptTokens: promptTokens);
        if (IsLengthReason(finishReason) ||
            emptyKind is EmptyAnswerKind.LengthExhausted or EmptyAnswerKind.ProviderCap)
        {
            var detail = emptyKind == EmptyAnswerKind.ProviderCap
                ? "provider-cap" : $"completion={completionTokens}";
            return new LlmEmptyReplyInfo(LlmEmptyReplyKind.FinishReasonLength,
                Detail: detail, FinishReason: finishReason, PromptTokens: promptTokens);
        }
        // Достоверный пустой ответ (stop без контента после повтора и т.п.).
        return new LlmEmptyReplyInfo(LlmEmptyReplyKind.TrueEmpty,
            FinishReason: finishReason, PromptTokens: promptTokens);
    }

    /// <summary>HTTP-статус+тело → это переполнение контекста провайдера.</summary>
    public static bool IsContextOverflow(int httpStatus, string? bodyOrMessage)
    {
        if (httpStatus is not (400 or 413)) return false;
        var t = bodyOrMessage ?? "";
        return t.Contains("context_length", StringComparison.OrdinalIgnoreCase)
            || t.Contains("context length", StringComparison.OrdinalIgnoreCase)
            || t.Contains("maximum context", StringComparison.OrdinalIgnoreCase)
            || t.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase)
            || t.Contains("too many tokens", StringComparison.OrdinalIgnoreCase)
            || t.Contains("request too large", StringComparison.OrdinalIgnoreCase)
            || t.Contains("reduce the length", StringComparison.OrdinalIgnoreCase)
            || t.Contains("превышен лимит контекста", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLengthReason(string? finishReason) =>
        finishReason != null &&
        (finishReason.Equals("length", StringComparison.OrdinalIgnoreCase)
         || finishReason.Contains("max_tokens", StringComparison.OrdinalIgnoreCase));

    /// <summary>Понятное пользователю сообщение по разобранной причине: причина +
    /// действие. Для известных причин «модель промолчала» не используется.</summary>
    public static string FormatUserMessage(LlmEmptyReplyInfo info)
    {
        var detail = string.IsNullOrWhiteSpace(info.Detail) ? "" : $" ({info.Detail})";
        return info.Kind switch
        {
            LlmEmptyReplyKind.ContextOverflow => UiText.Tr(
                $"Контекст переполнен{Tokens(info)}: начните новый тред или сожмите историю чата.",
                $"Context overflow{Tokens(info)}: start a new thread or compact chat history.")
                + detail,
            LlmEmptyReplyKind.FinishReasonLength => UiText.Tr(
                "Модель потратила весь лимит токенов на внутренние рассуждения (finish_reason=length): " +
                "уточните запрос или увеличьте «Максимум токенов ответа».",
                "The model spent the whole token budget on internal reasoning (finish_reason=length): " +
                "clarify the request or raise \"Max response tokens\".") + detail,
            LlmEmptyReplyKind.ReasoningOnly => UiText.Tr(
                "Модель вернула только внутренние рассуждения без финального ответа: " +
                "уточните запрос, поднимите лимит токенов или смените модель.",
                "The model returned only internal reasoning without a final answer: " +
                "clarify the request, raise the token limit, or switch models.") + detail,
            LlmEmptyReplyKind.VisionOrProviderRefusal => UiText.Tr(
                "Провайдер отклонил запрос или изображение",
                "The provider rejected the request or the image") + detail,
            LlmEmptyReplyKind.NetworkOrTimeout => UiText.Tr(
                "Сбой сети или таймаут провайдера — повторите запрос",
                "Network failure or provider timeout — retry the request") + detail,
            _ => UiText.Tr(
                $"Модель вернула пустой ответ{Finish(info)} — повторите или переформулируйте запрос.",
                $"The model returned an empty reply{Finish(info)} — retry or rephrase the request.")
                + detail,
        };

        static string Tokens(LlmEmptyReplyInfo i) =>
            i.PromptTokens is > 0 ? $" (~{i.PromptTokens} токенов)" : "";
        static string Finish(LlmEmptyReplyInfo i) =>
            string.IsNullOrEmpty(i.FinishReason) ? "" : $" (finish_reason={i.FinishReason})";
    }
}
