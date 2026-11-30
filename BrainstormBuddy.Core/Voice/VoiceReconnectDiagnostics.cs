using System.Text;
using System.Text.Json.Nodes;

namespace BrainstormBuddy.Voice;

/// <summary>
/// Диагностика последнего внепланового разрыва канала голосового транспорта:
/// контроллер по ней решает — авто-reconnect (transient) или красная плашка
/// (фатальная конфигурация). Запись живёт до следующего StartAsync транспорта.
/// </summary>
public interface IVoiceDisconnectDiagnostics
{
    VoiceDisconnectInfo? LastDisconnect { get; }
}

/// <summary>Природа разрыва, зафиксированного транспортом.</summary>
public enum VoiceDisconnectKind
{
    Unknown,
    /// <summary>Сервер прислал WS close-фрейм (код + причина).</summary>
    ServerClose,
    /// <summary>WebSocketException/сетевая ошибка на живом сокете.</summary>
    SocketError,
    /// <summary>Провод сообщил фатальную ошибку протокола (invalid_value и пр.).</summary>
    ProtocolFatal,
    /// <summary>Старт/handshake не поднялся (DNS, HTTP-код, таймаут апгрейда).</summary>
    StartFailure,
}

/// <summary>Факты о разрыве: чего хватает — пустых полей не бывает только Reason.</summary>
public sealed record VoiceDisconnectInfo(
    VoiceDisconnectKind Kind,
    int? CloseStatus,
    string? CloseReason,
    string Reason,
    int? HttpStatusCode = null,
    bool ProtocolFatal = false);

/// <summary>Итог классификации: что делать с потерянной сессией.</summary>
public enum VoiceDisconnectCategory
{
    /// <summary>Кратковременная сетевая/серверная неполадка — авто-reconnect.</summary>
    Transient,
    /// <summary>Фатальная конфигурация/авторизация — плашка, повторять бессмысленно.</summary>
    FatalConfig,
}

/// <summary>
/// Классификатор разрыва голосового канала. Порядок проверок:
/// фатальные маркеры текста → коды/статусы → траниентные маркеры текста →
/// дефолт Transient (внеплановый разрыв без фактов почти всегда сетевой —
/// лучше попробовать восстановить, чем сразу показывать плашку).
/// </summary>
public static class VoiceDisconnectClassifier
{
    // Фатальные сигнатуры провайдера/конфигурации: «invalid_value» — ответ
    // сервера на наш setup (имена tools, схемы, голос); повтор с тем же
    // кадром бессмысленен, пока не починен код, строящий его.
    private static readonly string[] FatalMarkers =
    {
        "invalid_value", "invalid_request", "unsupported_voice", "input_transcription_not_supported",
        "session_resumption_not_supported", "access_revoked", "insufficient_quota", "quota_exceeded",
        "unauthorized", "forbidden", "invalid_api_key", "invalid key", "authentication",
        "model_not_found", "model not found", "permission_denied",
    };

    // Отказ сервера принять вывод ИНСТРУМЕНТА (не setup): AIMLAPI/xAI отвечает
    // «[invalid_value] Invalid value for 'item.output'» на conversation.item.create
    // со слишком крупным/неожиданным function_call_output (кейс владельца
    // 2026-11-26: browser_snapshot ~30KB убивал сессию). Кадр session.setup здесь
    // ни при чём — повторный коннект корректен и обязателен (сессия живёт
    // дальше с теми же tools+memory), а сам вывод уже урезан VoiceToolResultClamp.
    private static readonly string[] ToolOutputRejectionMarkers =
    {
        "item.output", "function_call_output", "toolresponse", "functionresponse",
    };

    /// <summary>Маркеры «настоящей» политики в причине WS close 1008
    /// (policy_violation за две protocol-ошибки, auth/restriction): повторный
    /// коннект с тем же кадром бессмысленен. Голый 1008 без этих сигнатур —
    /// шлюзовое завершение по таймауту/лимиту живости сессии (AIMLAPI рвёт
    /// долгоживущие realtime-сессии именно 1008): сессия восстановима —
    /// session.update со всеми tools/instructions уходит на каждый коннект.</summary>
    private static readonly string[] PolicyViolationMarkers =
    {
        "policy_violation", "policy violation", "violat",
        "unauthorized", "forbidden", "invalid",
    };

    private static readonly string[] TransientMarkers =
    {
        "upstream_error", "connection failed", "timed out", "timeout", "temporarily",
        "unavailable", "service unavailable", "bad gateway", "gateway", "rate limit",
        "too many", "overload", "reset by", "aborted", "abort", "обрыв", "оборвал",
        "refused", "unreachable", "no such host", "dns", "network", "socket",
    };

    /// <summary>Классификация по фактам разрыва; null → Transient (см. summary класса).</summary>
    public static VoiceDisconnectCategory Classify(VoiceDisconnectInfo? info)
    {
        if (info == null) return VoiceDisconnectCategory.Transient;
        var reason = info.Reason ?? "";
        // Отклонение tool-вывода (ProtocolFatal от нашего function_call_output) —
        // НЕ фатал конфигурации: транзиентный разрыв, авто-reconnect продолжает
        // сессию с сохранёнными tools+memory. Должно стоять ДО FatalMarkers —
        // тот же кадр несёт подпись «invalid_value».
        if (info.ProtocolFatal && ContainsAny(reason, ToolOutputRejectionMarkers))
            return VoiceDisconnectCategory.Transient;
        if (ContainsAny(reason, FatalMarkers)) return VoiceDisconnectCategory.FatalConfig;
        if (info.HttpStatusCode is 401 or 403 or 404 or 400) return VoiceDisconnectCategory.FatalConfig;
        if (info.HttpStatusCode is >= 500 or 408 or 429) return VoiceDisconnectCategory.Transient;
        var status = info.CloseStatus;
        if (status.HasValue)
        {
            var code = status.Value;
            // WS-коды строгого протокольного нарушения — фатальны.
            if (code is 1002 or 1003 or 1007)
                return VoiceDisconnectCategory.FatalConfig;
            if (code == 1008)
            {
                // 1008 разделяем по тексту причины: явная policy-сигнатура —
                // фатал (иначе цикл бессмысленных переподключений), иначе —
                // траниентный конец жизни сессии на шлюзе → авто-reconnect.
                var closeText = $"{info.CloseReason} {info.Reason}";
                return ContainsAny(closeText, PolicyViolationMarkers)
                    ? VoiceDisconnectCategory.FatalConfig
                    : VoiceDisconnectCategory.Transient;
            }
            // Прикладные 4xxx провайдера: явные сетевые/серверные маркеры —
            // transient, всё прочее по-прежнему фатально (неизвестный код
            // провайдера чаще означает отказ конфигурации).
            if (code >= 4000)
            {
                var closeText = $"{info.CloseReason} {info.Reason}";
                return ContainsAny(closeText, TransientMarkers)
                    ? VoiceDisconnectCategory.Transient
                    : VoiceDisconnectCategory.FatalConfig;
            }
            // 1006/1011 и прочие абнормальные обрывы — траниентные.
            return VoiceDisconnectCategory.Transient;
        }
        if (info.ProtocolFatal) return VoiceDisconnectCategory.FatalConfig;
        if (ContainsAny(reason, TransientMarkers)) return VoiceDisconnectCategory.Transient;
        return VoiceDisconnectCategory.Transient;
    }

    private static bool ContainsAny(string text, string[] markers)
    {
        foreach (var marker in markers)
        {
            if (text.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    /// <summary>Короткая фраза причины разрыва для статуса/логов
    /// («close 1006», «socket error», «fatal protocol»…).</summary>
    public static string ShortReason(VoiceDisconnectInfo? info)
    {
        if (info == null) return "разрыв соединения";
        return info.Kind switch
        {
            VoiceDisconnectKind.ServerClose =>
                $"сервер закрыл соединение ({info.CloseStatus?.ToString() ?? "?"}"
                + (string.IsNullOrWhiteSpace(info.CloseReason) ? ")" : $": {Trim(info.CloseReason!)})"),
            VoiceDisconnectKind.SocketError => $"обрыв сокета ({Trim(info.Reason)})",
            VoiceDisconnectKind.ProtocolFatal => $"ошибка протокола ({Trim(info.Reason)})",
            VoiceDisconnectKind.StartFailure => $"старт не удался ({Trim(info.Reason)})",
            _ => Trim(info.Reason),
        };

        static string Trim(string s) => s.Length <= 80 ? s : s[..79] + "…";
    }
}

/// <summary>
/// Журнальный транскрипт текущей Omni-сессии в памяти (реплики пользователя,
/// собеседника, Omni и краткие результаты инструментов). Живёт до явного
/// завершения голосового режима — авто- и ручной reconnect его сохраняют и
/// подмешивают в instructions новой сессии <see cref="BuildResumeBlock"/>.
/// </summary>
public sealed class VoiceSessionTranscript
{
    /// <summary>Жёсткий потолок хранимой истории (символы) — слайдинг вытесняет
    /// хвост, новые реплики никогда не теряются.</summary>
    private const int MaxStoredChars = 48_000;
    private const int MaxStoredTurns = 400;
    /// <summary>Одна реплика длиннее — храним усечённой, чтобы один монолог
    /// не съедал весь журнал.</summary>
    private const int MaxLineChars = 1_200;
    /// <summary>Результат инструмента в историю — только краткий итог.</summary>
    private const int MaxToolSummaryChars = 300;
    /// <summary>История в resume-блоке не должна съедать весь бюджет
    /// instructions: даже при большом запасе — не более этого потолка.</summary>
    private const int ResumeHardCapChars = 6_000;

    private readonly LinkedList<string> _lines = new();
    private int _chars;

    /// <summary>Число хранимых реплик (для логов history=X turns).</summary>
    public int TurnCount => _lines.Count;
    /// <summary>Суммарная длина хранимых строк с учётом переводов.</summary>
    public int StoredChars => _chars;

    /// <summary>Снимок для логов: (хранимых реплик, суммарная длина).</summary>
    public (int Turns, int Chars) Stats => (_lines.Count, _chars);

    /// <summary>Записать реплику транскрипт-события. System-роль не журналируется.</summary>
    public void RecordTurn(VoiceTurnRole role, string? text, VoiceAudioSource? source)
    {
        var label = role switch
        {
            VoiceTurnRole.User => source == VoiceAudioSource.SystemLoopback ? "Собеседник" : "Пользователь",
            VoiceTurnRole.Assistant => "Omni",
            _ => null,
        };
        if (label == null) return;
        AppendLine($"{label}: {text}");
    }

    /// <summary>Записать досланную в сессию реплику текстового чата
    /// (PushExternalTurnContextAsync) — она часть того же разговора.</summary>
    public void RecordExternalTurn(string speakerLabel, string text) =>
        AppendLine($"{speakerLabel}: {text}");

    /// <summary>Краткая запись результата инструмента: какая команда и что вышло.</summary>
    public void RecordToolResult(string toolName, string? summary, bool isError)
    {
        var body = string.IsNullOrWhiteSpace(summary) ? "(пусто)" : summary.Trim();
        if (body.Length > MaxToolSummaryChars)
            body = body[..MaxToolSummaryChars] + "…";
        AppendLine(isError ? $"[Инструмент {toolName} — ошибка] {body}" : $"[Инструмент {toolName}] {body}");
    }

    /// <summary>
    /// Блок «история разговора до разрыва» для instructions новой сессии.
    /// Влезают самые свежие реплики; выпавшая середина/начало помечается.
    /// null — истории нет или бюджет мизерный (меньше заголовка).
    /// </summary>
    public string? BuildResumeBlock(int maxChars)
    {
        if (_lines.Count == 0) return null;
        const string header = "[Восстановленная сессия — соединение было оборвано и поднято заново. "
            + "История разговора до разрыва ниже. Продолжай разговор с места обрыва: "
            + "не здоровайся заново и не повторяй уже сказанное. Если пользователь молчит — молчи и ты.]";
        var budget = Math.Min(maxChars, ResumeHardCapChars) - header.Length - 1;
        if (budget < 24) return null;

        // Идём от конца: свежие реплики дороже старых. Insert(0) разворачивает
        // их обратно в хронологию для итогового текста.
        var kept = new List<string>();
        var used = 0;
        var dropped = 0;
        var node = _lines.Last;
        while (node != null)
        {
            var line = node.Value;
            if (used + line.Length + 1 <= budget)
            {
                kept.Insert(0, line);
                used += line.Length + 1;
            }
            else
            {
                dropped++;
            }
            node = node.Previous;
        }

        if (kept.Count == 0)
        {
            // Даже самая свежая реплика не влезла целиком — кладём её хвост
            // (он ближе всего к точке обрыва), обрезанный по левому краю.
            var last = _lines.Last!.Value;
            var tail = "…" + last.Substring(Math.Max(0, last.Length - (budget - 1)));
            kept.Add(tail);
            used = tail.Length;
            dropped = _lines.Count;
        }
        else if (dropped > 0)
        {
            var marker = $"…(ещё {dropped} реплик до разрыва опущено)…";
            if (used + marker.Length + 1 <= budget)
            {
                kept.Insert(0, marker);
            }
            else
            {
                // Маркер вытесняет старшую из удержанных реплик — пометка о
                // пропуске важнее самой старой уцелевшей строки.
                used -= kept[0].Length + 1;
                kept[0] = marker;
            }
        }

        var sb = new StringBuilder(header.Length + used + 1);
        sb.Append(header).Append('\n');
        foreach (var line in kept) sb.Append(line).Append('\n');
        return sb.ToString().TrimEnd();
    }

    /// <summary>Полный сброс при явном завершении голосового режима (StopAsync),
    /// dispose и смене конфигурации — новая «жизнь» начинается без истории.</summary>
    public void Clear()
    {
        _lines.Clear();
        _chars = 0;
    }

    private void AppendLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var line = text.Trim().Replace('\r', ' ').Replace('\n', ' ');
        if (line.Length > MaxLineChars)
            line = line[..MaxLineChars] + "…";
        _lines.AddLast(line);
        _chars += line.Length + 1;
        while (_lines.Count > MaxStoredTurns || _chars > MaxStoredChars)
        {
            var first = _lines.First!;
            _chars -= first.Value.Length + 1;
            _lines.RemoveFirst();
        }
    }

    /// <summary>Краткий текст результата инструмента для журнала:
    /// message-поле output, иначе компактный JSON.</summary>
    public static string? SummarizeToolOutput(VoiceToolCallResult result)
    {
        try
        {
            var output = result.Output;
            if (output == null) return null;
            if (output.TryGetPropertyValue("message", out var msg) && msg is JsonValue v
                && v.TryGetValue<string>(out var s))
                return s;
            return output.ToJsonString();
        }
        catch { return null; }
    }
}
