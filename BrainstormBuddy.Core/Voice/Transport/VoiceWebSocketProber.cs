using System.Buffers;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using BrainstormBuddy.Config;

namespace BrainstormBuddy.Voice.Transport;

/// <summary>
/// Честная проверка голосового WebSocket-роута из окна настроек:
/// реальный WS-апгрейд -> стартовые кадры протокола -> ожидание
/// ПРИНЯТИЯ настройки сервером, а не просто факта коннекта:
/// <c>session.updated</c> (OpenAI Realtime GA и xAI Grok на api.aimlapi.com —
/// <c>session.created</c> там приходит ДО нашего session.update и ничего не
/// доказывает), <c>session.started</c> (GPT-Live, первый кадр session.start),
/// <c>setupComplete</c> (Gemini Live, первый кадр setup). Для кастомных
/// OpenAI-совместимых хостов сохранён мягкий fallback <c>session.created</c>.
/// При отказе handshake выполняется HTTP-диагностика РАЗРЕШЁННОГО роута
/// с захватом точного статуса и тела (секреты маскируются).
/// </summary>
public static class VoiceWebSocketProber
{
    /// <summary>Лимит ожидания подтверждения сессии после апгрейда.</summary>
    private static readonly TimeSpan s_sessionConfirmTimeout = TimeSpan.FromSeconds(8);

    /// <summary>Сколько вычитываем спонтанную преамбулу AIMLAPI (session.created +
    /// ранний session.updated приходят ~мгновенно после апгрейда).</summary>
    private static readonly TimeSpan s_preambleDrainTimeout = TimeSpan.FromMilliseconds(1500);

    /// <summary>Пауза в потоке = конец преамбулы. ВАЖНО: отменять одиночный
    /// ReceiveAsync нельзя — на .NET отмена абортирует весь ClientWebSocket;
    /// поэтому держим pending-получение и ждём его или idle через WhenAny.</summary>
    private static readonly TimeSpan s_preambleIdleTimeout = TimeSpan.FromMilliseconds(300);

    /// <summary>Окно дренажа границы закрытия после проводного close
    /// (GPT-Live session.close → session.closed): без него наш WS-close
    /// обрезал ACK/финальный usage — live-matrix no_close_boundary.</summary>
    private static readonly TimeSpan s_closeBoundaryTimeout = TimeSpan.FromMilliseconds(900);


    /// <summary>Лимит чтения тела ответа в диагностике (не тащим мегабайты в UI).</summary>
    private const int MaxDiagBodyChars = 4000;

    /// <summary>Оверлоад под делегат <c>VoiceWebSocketProbeHandler</c> окна настроек.</summary>
    public static Task<VoiceWebSocketProbeResult> ProbeAsync(VoiceConfig config, CancellationToken ct)
        => ProbeAsync(config, tools: null, ct);

    public static async Task<VoiceWebSocketProbeResult> ProbeAsync(
        VoiceConfig config,
        IReadOnlyList<VoiceToolDeclaration>? tools = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var resolved = VoiceProtocolResolver.Resolve(config.Protocol, config.Model, config.BaseUrl);

        VoiceSessionStartOptions options;
        VoiceProtocolContext protoCtx;
        IVoiceSessionProtocol protocol;
        Uri uri;
        IReadOnlyList<KeyValuePair<string, string>> headers;
        try
        {
            options = new VoiceSessionStartOptions(
                config.TransportMode, resolved,
                config.BaseUrl ?? "", config.VoiceApiKey ?? "",
                config.Model ?? "", config.VoiceName ?? "",
                config.ResolveEffectiveSystemInstructions(),
                config.ContextBudgetTokens,
                tools ?? Array.Empty<VoiceToolDeclaration>());
            protoCtx = BuildProbeContext(options);
            protocol = VoiceProtocolResolver.Create(resolved, protoCtx);
            uri = protocol.BuildConnectUri();
            headers = protocol.BuildHeaders();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new VoiceWebSocketProbeResult(
                false, resolved, config.BaseUrl ?? "", sw.Elapsed.TotalMilliseconds, false,
                ErrorMessage: $"Некорректный endpoint: {ex.Message}",
                RawServerResponse: AppendRestOnlyHint(config, null));
        }
        var endpoint = VoiceWsUri.Sanitize(uri);

        var ws = new ClientWebSocket();
        try
        {
            foreach (var (name, value) in headers)
                ws.Options.SetRequestHeader(name, value);
            await ws.ConnectAsync(uri, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ws.Dispose();
            return new VoiceWebSocketProbeResult(
                false, resolved, endpoint, sw.Elapsed.TotalMilliseconds, false,
                ErrorMessage: "Отменено или истёк таймаут подключения");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ws.Dispose();
            // Handshake не прошёл — HTTP-диагностика РАЗРЕШЁННОГО роута (точный
            // статус/тело провайдера по фактическому адресу, а не по BaseUrl).
            var (status, body) = await HttpDiagnosticAsync(uri, headers, config.VoiceApiKey, ct).ConfigureAwait(false);
            var note = AppendRestOnlyHint(config,
                $"WS handshake failed: {MaskSecrets(VoiceWsUri.DescribeConnectError(ex), config.VoiceApiKey)}");
            return new VoiceWebSocketProbeResult(
                false, resolved, endpoint, sw.Elapsed.TotalMilliseconds, false,
                HttpStatusCode: status,
                ErrorMessage: note,
                RawServerResponse: body);
        }

        var handshakeMs = sw.Elapsed.TotalMilliseconds;
        var confirmEvent = ConfirmationEventFor(resolved, config.BaseUrl);
        string? firstError = null;
        string? confirmedJson = null;
        var closedNote = "";
        var lastSeen = "";
        var confirmed = false;
        Task<string?>? recv = null;
        try
        {
            using var confirmCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            confirmCts.CancelAfter(s_sessionConfirmTimeout);
            var token = confirmCts.Token;

            // AIMLAPI OpenAI-ветка шлёт session.created и спонтанный
            // session.updated СРАЗУ после апгрейда, ещё до нашего session.update
            // (калибровка .work/aimlapi-realtime, оба в ~1 мс друг от друга).
            // Спонтанный session.updated нельзя засчитывать как ACK — иначе
            // отвергнутый session.update (неверный голос/параметр) покажет
            // ложный успех. Перед отправкой вычитываем преамбулу до паузы.
            if (confirmEvent == SessionConfirmEvent.SessionUpdated)
            {
                var preambleDeadline = Environment.TickCount64
                    + (long)s_preambleDrainTimeout.TotalMilliseconds;
                while (Environment.TickCount64 < preambleDeadline && ws.State == WebSocketState.Open)
                {
                    recv ??= ReceiveJsonAsync(ws, protocol.AcceptsBinaryJson, token);
                    var idle = Task.Delay(s_preambleIdleTimeout, token);
                    var done = await Task.WhenAny(recv, idle).ConfigureAwait(false);
                    if (done == idle)
                    {
                        // Пауза в потоке — преамбула исчерпана; pending-получение
                        // остаётся живым и дочитывается после отправки.
                        await idle.ConfigureAwait(false); // бросит при отмене token
                        break;
                    }
                    var text = await recv.ConfigureAwait(false);
                    recv = null;
                    if (text == null) { closedNote = DescribeClose(ws); break; }
                    if (text.Length == 0) continue;
                    lastSeen = DescribeFrameType(text);
                    if (LooksLikeServerError(text, out var err)) { firstError = err; break; }
                    // Прочие кадры преамбулы (session.created, спонтанный
                    // session.updated, rate_limits…) — информационные.
                }
            }

            if (firstError == null && closedNote.Length == 0 && ws.State == WebSocketState.Open)
            {
                foreach (var msg in protocol.BuildInitialMessages())
                    await SendTextAsync(ws, msg, token).ConfigureAwait(false);
            }

            // Ждём доказательное событие принятия настроек или серверную ошибку.
            var deadline = Environment.TickCount64 + (long)s_sessionConfirmTimeout.TotalMilliseconds;
            while (firstError == null && Environment.TickCount64 < deadline && ws.State == WebSocketState.Open)
            {
                recv ??= ReceiveJsonAsync(ws, protocol.AcceptsBinaryJson, token);
                var text = await recv.ConfigureAwait(false);
                recv = null;
                if (text == null) { closedNote = DescribeClose(ws); break; }
                if (text.Length == 0) continue;
                lastSeen = DescribeFrameType(text);
                if (LooksLikeSessionConfirmation(text, confirmEvent))
                {
                    confirmed = true;
                    confirmedJson = text;
                    break;
                }
                if (LooksLikeServerError(text, out var err)) { firstError = err; break; }
            }

            // Корректное закрытие сессии протоколом (GPT-Live: session.close —
            // сессия биллингуется по длительности), bounded-дренаж границы
            // закрытия (session.closed/серверный close), затем WS close handshake.
            try
            {
                var stop = protocol.BuildStopMessage();
                if (stop != null && ws.State == WebSocketState.Open)
                {
                    await SendTextAsync(ws, stop, CancellationToken.None).ConfigureAwait(false);
                    recv = await DrainCloseBoundaryAsync(ws, protocol.AcceptsBinaryJson, recv, ct)
                        .ConfigureAwait(false);
                }
                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "probe", CancellationToken.None).ConfigureAwait(false);
            }
            catch { /* закрытие best-effort */ }

        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Таймаут подтверждения — handshake прошёл, но сервер молчит.
        }
        catch (OperationCanceledException)
        {
            return new VoiceWebSocketProbeResult(
                false, resolved, endpoint, sw.Elapsed.TotalMilliseconds, false,
                ErrorMessage: "Отменено или истёк таймаут подключения");
        }
        catch (WebSocketException wex)
        {
            // Обрыв сокета до подтверждения — диагностируемая неудача, не краш.
            firstError ??= $"WS обрыв: {wex.Message}";
        }
        finally
        {
            ws.Dispose();
        }

        var maskedError = firstError == null ? null : MaskSecrets(firstError, config.VoiceApiKey);
        string detail;
        if (maskedError != null)
        {
            detail = maskedError;
        }
        else if (closedNote.Length > 0)
        {
            detail = lastSeen.Length > 0
                ? $"{closedNote} (перед закрытием получено: {lastSeen})"
                : closedNote;
        }
        else
        {
            detail = "WS апгрейд выполнен, но сервер не подтвердил настройку сессии " +
                $"(ожидали {ExpectedEventName(confirmEvent)}; получено: {(lastSeen.Length > 0 ? lastSeen : "ничего")})";
        }
        return new VoiceWebSocketProbeResult(
            confirmed, resolved, endpoint, handshakeMs, confirmed,
            ErrorMessage: confirmed ? null : AppendRestOnlyHint(config, detail),
            RawServerResponse: maskedError
                ?? (confirmedJson == null ? null : MaskSecrets(confirmedJson, config.VoiceApiKey)));
    }

    // ---------- helpers ----------

    private static VoiceProtocolContext BuildProbeContext(VoiceSessionStartOptions options)
    {
        // Пробнику нужен только билдер кадров протокола — эмиттеры заглушены.
        var state = VoiceTransportState.Connecting;
        return new VoiceProtocolContext
        {
            Options = options,
            SetState = s => state = s,
            GetState = () => state,
            GetSessionSeconds = () => 0,
            EmitAudio = _ => { },
            EmitTranscriptDelta = _ => { },
            EmitTranscriptCompleted = _ => { },
            EmitToolCall = _ => { },
            EmitUsage = _ => { },
            EmitDiagnostic = _ => { },
            EmitRemoteInterrupted = () => { },
            EnqueueSend = _ => { },
        };
    }

    private static async Task SendTextAsync(WebSocket ws, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
    }

    /// <summary>Читает следующее JSON-сообщение (null — close; "" — пропуск).</summary>
    private static async Task<string?> ReceiveJsonAsync(WebSocket ws, bool acceptsBinaryJson, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            using var assembly = new MemoryStream();
            while (true)
            {
                var result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                if (result.MessageType != WebSocketMessageType.Text && !acceptsBinaryJson)
                {
                    if (result.EndOfMessage) return "";
                    continue;
                }
                assembly.Write(buffer.AsSpan(0, result.Count));
                if (!result.EndOfMessage) continue;
                return Encoding.UTF8.GetString(assembly.GetBuffer(), 0, (int)assembly.Length);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Bounded-дренаж после проводного close: читаем до протокольной
    /// границы закрытия (GPT-Live <c>session.closed</c> с финальным usage),
    /// серверного close-фрейма или дедлайна <see cref="s_closeBoundaryTimeout"/>.
    /// Pending-получение дочитываем через <paramref name="recv"/>, а не бросаем —
    /// на .NET отмена pending ReceiveAsync абортирует весь сокет и рвёт границу.
    /// </summary>
    private static async Task<Task<string?>?> DrainCloseBoundaryAsync(
        WebSocket ws, bool acceptsBinaryJson, Task<string?>? recv, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)s_closeBoundaryTimeout.TotalMilliseconds;
        while (ws.State == WebSocketState.Open)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) return recv;
            recv ??= ReceiveJsonAsync(ws, acceptsBinaryJson, CancellationToken.None);
            var done = await Task.WhenAny(recv, Task.Delay((int)remaining, ct)).ConfigureAwait(false);
            if (done != recv) return recv; // сервер молчит — закрываемся сами
            var text = await recv.ConfigureAwait(false);
            recv = null;
            if (text == null) return null;   // серверный close-фрейм — граница есть
            if (text.Length == 0) continue;
            if (DescribeFrameType(text) == "session.closed" || LooksLikeServerError(text, out _))
                return null;
        }
        return recv;
    }

    /// <summary>
    /// Кадр, который ДОКАЗЫВАЕТ принятие настройки сессии выбранного протокола
    /// (не путать с фактом коннекта — см. <see cref="ConfirmationEventFor"/>).
    /// </summary>
    internal enum SessionConfirmEvent
    {
        /// <summary>OpenAI Realtime / xAI: session.updated — ACK нашего session.update.</summary>
        SessionUpdated,
        /// <summary>GPT-Live: session.started — принятие session.start (первый кадр).</summary>
        SessionStarted,
        /// <summary>Gemini Live: setupComplete — принятие setup (первый кадр).</summary>
        SetupComplete,
        /// <summary>Кастомный OpenAI-совместимый хост: мягкий fallback
        /// session.created ИЛИ session.updated (прежнее поведение).</summary>
        CreatedOrUpdated,
    }

    /// <summary>
    /// Выбор доказательного события подтверждения по резолвнутому протоколу и хосту.
    /// На api.aimlapi.com <c>session.created</c> и спонтанный <c>session.updated</c>
    /// приходят ДО ответа на наш session.update и не доказывают принятие настроек —
    /// для OpenAI Realtime GA и Grok (xAI-диалект) ждём строго session.updated
    /// после отправки. GPT-Live — session.started, Gemini — setupComplete.
    /// Кастомные OpenAI-совместимые хосты — прежний мягкий fallback.
    /// </summary>
    internal static SessionConfirmEvent ConfirmationEventFor(VoiceProtocolKind kind, string? baseUrl)
        => kind switch
        {
            VoiceProtocolKind.GeminiLive => SessionConfirmEvent.SetupComplete,
            VoiceProtocolKind.GptLive => SessionConfirmEvent.SessionStarted,
            VoiceProtocolKind.GrokRealtime => SessionConfirmEvent.SessionUpdated,
            _ => AimlapiVoiceCatalog.IsEndpoint(baseUrl)
                ? SessionConfirmEvent.SessionUpdated
                : SessionConfirmEvent.CreatedOrUpdated,
        };

    /// <summary>Человекочитаемое имя ожидаемого события для диагностики таймаута.</summary>
    private static string ExpectedEventName(SessionConfirmEvent confirmEvent)
        => confirmEvent switch
        {
            SessionConfirmEvent.SessionUpdated => "session.updated",
            SessionConfirmEvent.SessionStarted => "session.started",
            SessionConfirmEvent.SetupComplete => "setupComplete",
            _ => "session.created/session.updated",
        };

    /// <summary>Короткое описание типа входящего кадра для диагностики таймаута.</summary>
    private static string DescribeFrameType(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "не-json кадр";
            if (root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String)
                return t.GetString() ?? "json";
            if (root.TryGetProperty("setupComplete", out _)) return "setupComplete";
            if (root.TryGetProperty("error", out _)) return "error";
            return "json без type";
        }
        catch (JsonException)
        {
            return "не-json кадр";
        }
    }

    /// <summary>Описание WS-закрытия (код + reason — AIMLAPI кладёт туда code, напр. 1008 invalid_first_frame).</summary>
    private static string DescribeClose(WebSocket ws)
    {
        if (ws.CloseStatus is { } status)
        {
            var reason = string.IsNullOrEmpty(ws.CloseStatusDescription)
                ? ""
                : $" — {ws.CloseStatusDescription}";
            return $"Сервер закрыл соединение: {(int)status} {status}{reason}";
        }
        return "Сервер закрыл соединение до подтверждения сессии";
    }

    /// <summary>Сообщение — подтверждение принятия настройки нужного вида.</summary>
    internal static bool LooksLikeSessionConfirmation(string json, SessionConfirmEvent confirmEvent)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            switch (confirmEvent)
            {
                case SessionConfirmEvent.SetupComplete:
                    return root.TryGetProperty("setupComplete", out _);
                case SessionConfirmEvent.SessionStarted:
                    return IsType(root, "session.started");
                case SessionConfirmEvent.SessionUpdated:
                    return IsType(root, "session.updated");
                default:
                    if (root.TryGetProperty("type", out var typeProp)
                        && typeProp.ValueKind == JsonValueKind.String)
                    {
                        var type = typeProp.GetString();
                        return type is "session.created" or "session.updated";
                    }
                    // Gemini-шлюз может прислать setupComplete и на OpenAI-ветке при mixed.
                    return root.TryGetProperty("setupComplete", out _);
            }
        }
        catch (JsonException)
        {
            return false;
        }

        static bool IsType(JsonElement root, string expected)
            => root.TryGetProperty("type", out var typeProp)
               && typeProp.ValueKind == JsonValueKind.String
               && typeProp.GetString() == expected;
    }

    /// <summary>
    /// Серверная ошибка кадра: OpenAI-форма <c>{"type":"error","error":{message,code,param}}</c>
    /// и Google-форма <c>{"error":{"code":N,"status":"...","message":"..."}}</c>
    /// (Gemini Live AIMLAPI; единственная форма ошибки у этого семейства).
    /// Текст собираем как "[STATUS/CODE] message", чтобы код отказа
    /// (unsupported_voice, input_transcription_not_supported…) попадал в UI.
    /// </summary>
    internal static bool LooksLikeServerError(string json, out string error)
    {
        error = "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("error", out var errProp)
                && errProp.ValueKind != JsonValueKind.Null)
            {
                if (errProp.ValueKind == JsonValueKind.Object)
                {
                    string? message = errProp.TryGetProperty("message", out var m)
                        && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    string? code = errProp.TryGetProperty("code", out var c)
                        ? c.ValueKind == JsonValueKind.String ? c.GetString()
                            : c.ValueKind == JsonValueKind.Number ? c.GetRawText() : null
                        : null;
                    string? status = errProp.TryGetProperty("status", out var s)
                        && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                    var tag = status ?? code;
                    error = message == null
                        ? json
                        : tag == null ? message : $"[{tag}] {message}";
                }
                else
                {
                    // Плоская форма {"error": "…"}.
                    error = errProp.ValueKind == JsonValueKind.String
                        ? errProp.GetString() ?? json
                        : json;
                }
                return true;
            }
            if (root.TryGetProperty("type", out var typeProp)
                && typeProp.ValueKind == JsonValueKind.String
                && typeProp.GetString() == "error")
            {
                error = json;
                return true;
            }
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// HTTP-диагностика после отказа WS-апгрейда: повторяет запрос без Upgrade
    /// на РАЗРЕШЁННЫЙ роут (ws->http, wss->https), чтобы показать точный
    /// статус/тело провайдера (400 credential_in_query, 404 model_not_found,
    /// 401 и т.п.), а не заглушку корня BaseUrl.
    /// </summary>
    private static async Task<(int? Status, string? Body)> HttpDiagnosticAsync(
        Uri resolvedUri,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        string? apiKey,
        CancellationToken ct)
    {
        var httpUri = ToHttpDiagnosticUri(resolvedUri);
        if (httpUri == null) return (null, null);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var request = new HttpRequestMessage(HttpMethod.Get, httpUri);
            foreach (var (name, value) in headers)
            {
                try { request.Headers.TryAddWithoutValidation(name, value); }
                catch { /* экзотические заголовки не блокируют диагностику */ }
            }
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (body != null && body.Length > MaxDiagBodyChars)
                body = body[..MaxDiagBodyChars] + "…";
            return ((int)response.StatusCode, MaskSecrets(body ?? "", apiKey));
        }
        catch (OperationCanceledException)
        {
            return (null, "HTTP-диагностика отменена");
        }
#pragma warning disable CA1031 // диагностический запрос обязан вернуть результат при ЛЮБОМ сбое
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return (null, $"HTTP-диагностика не удалась: {MaskSecrets(ex.Message, apiKey)}");
        }
    }

    private static Uri? ToHttpDiagnosticUri(Uri wsUri)
    {
        var s = wsUri.ToString();
        if (s.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            s = "https://" + s[6..];
        else if (s.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
            s = "http://" + s[5..];
        return Uri.TryCreate(s, UriKind.Absolute, out var uri) ? uri : null;
    }

    /// <summary>Подсказка про REST-only модель из витрины Surplus при отказе WS.</summary>
    private static string AppendRestOnlyHint(VoiceConfig config, string? message)
    {
        var note = VoiceProtocolResolver.IsKnownRestOnlyChatModel(config.Model)
            ? $" (подсказка: '{config.Model}' — REST-only chat-модель без Realtime/Live WebSocket-роута; " +
              "выберите realtime/live ID, например qwen3.8-omni-flash-realtime, gpt-realtime-2.1-mini или gemini-3.8-live)"
            : "";
        return (message ?? "") + note;
    }

    /// <summary>Маскирует API-ключ и чувствительные query-ключи в диагностических текстах.</summary>
    internal static string MaskSecrets(string text, string? apiKey)
    {
        var result = MaskQuerySecrets(text);
        if (!string.IsNullOrEmpty(apiKey) && apiKey.Length >= 4)
            result = result.Replace(apiKey, "***", StringComparison.Ordinal);
        return result;
    }

    private static string MaskQuerySecrets(string text)
        => System.Text.RegularExpressions.Regex.Replace(
            text,
            "([?&=\\s](?:key|api[_-]?key|access_token|authorization|bearer)[=: ]+)[^&\\s\"']+",
            "$1***",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase
            | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
}
