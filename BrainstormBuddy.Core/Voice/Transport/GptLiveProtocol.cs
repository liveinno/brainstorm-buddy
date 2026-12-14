using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BrainstormBuddy.Voice.Transport;

/// <summary>
/// OpenAI GPT-Live (<c>/v1/live/sessions</c>, официальный Node.js SDK <c>LiveWS</c>) —
/// на AIMLAPI это модель <c>openai/gpt-live-1</c> с «protocol: openai-live» в каталоге.
///
/// Отличия от <see cref="OpenAiRealtimeProtocol"/> (OpenAI Realtime):
/// — маршрут <c>/v1/live/sessions</c> БЕЗ query-параметра <c>model</c>
///   (модель — только в <c>session.start.session.model</c>);
/// — первым кадром <c>session.start</c> (в течение 10 с), до <c>session.started</c>
///   аудио не принимается — кадры до готовности дропаем, не накапливаем;
/// — вход <c>session.input_audio.append</c> (base64 PCM16 24 кГц), выход
///   <c>session.output_audio.delta</c> (base64 PCM16);
/// — субтитры: <c>session.input_transcript.delta</c> / <c>session.output_transcript.delta</c>;
/// — биллинг: <c>session.usage.updated.usage.seconds</c> (сессия платится за ДЛИТЕЛЬНОСТЬ,
///   а не за токены); финальный usage — в <c>session.closed</c>;
/// — остановка: <c>session.close</c> → <c>session.closed</c>;
/// — ошибки: событие <c>error</c> с <c>client_event_id</c> (не <c>error.event_id</c>),
///   предупреждения AIMLAPI приходят событием <c>info</c> {code,message};
/// — <c>session.update</c> запрещён (session_immutable), Responses-делегация,
///   <c>response.create</c>, <c>store</c>, кастомные голоса и binary-кадры
///   шлюз отвергает — ничего из этого протокол не строит.
///
/// Границы хода на проводе отсутствуют: нет response-id/item-id, нет speech_started /
/// response.done / turn boundary — output-дельты на primary WS даже без start_ms/end_ms.
/// Поэтому (см. замечания у методов): remote-interrupt события у провода НЕТ, ручной
/// стоп реализован честно двумя слоями — мгновенный локальный клир буфера (делает
/// контроллер) + документированная <c>session.instructions.append</c> остановка речи;
/// «воскресший» PCM-хвост неделим по принадлежности к ходу — играть его нельзя выборочно.
/// </summary>
internal sealed class GptLiveProtocol : IVoiceSessionProtocol
{
    /// <summary>Входной PCM16 ждём на 24 кГц (audio/pcm rate=24000 в session.start).</summary>
    private const int SessionRateHz = 24000;

    /// <summary>Окно «модель ещё может говорить» после последней output-дельты:
    /// у провода нет события конца реплики, поэтому живость оцениваем по потоку.
    /// 4 с — выше межфразовой паузы и ниже типичного следующего ответа.</summary>
    private static readonly TimeSpan OutputActivityWindow = TimeSpan.FromSeconds(4);

    /// <summary>Лимит content у append-событий AIMLAPI — 4096 символов; держим запас.</summary>
    private const int AppendContentMaxChars = 3800;

    private readonly VoiceProtocolContext _ctx;
    private readonly StringBuilder _assistantTurn = new();
    private readonly StringBuilder _userTurn = new();
    // GPT-Live has no wire ID or cancel acknowledgement; track only caption boundaries.
    private const int CaptionRestartGapMs = 1800;
    private volatile string _captionResponseId = Guid.NewGuid().ToString("N");
    private int _captionInterrupted;
    private long _lastCaptionAudioAt;
    private bool _discardCaptionFinal;

    /// <summary>session.started получен — до него аудио-кадры дропаются
    /// (AIMLAPI: «wait for session.started before sending audio»).</summary>
    private volatile bool _sessionStarted;
    /// <summary>UTC-тики последней output-дельты. Хранится в Int64 +
    /// Interlocked: читается из вызывающего потока
    /// (<see cref="BuildInterruptMessages"/> → <see cref="OutputProbablyActive"/>),
    /// пишется из receive-цикла — DateTime-поле читалось бы рваным (torn).</summary>
    private long _lastOutputAudioUtcTicks;

    public GptLiveProtocol(VoiceProtocolContext context)
    {
        _ctx = context;
    }

    public int TargetInputSampleRateHz => SessionRateHz;

    /// <summary>Вывод ещё «жив» по единственному наблюдаемому признаку — потоку дельт.</summary>
    private bool OutputProbablyActive =>
        DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastOutputAudioUtcTicks)
            < OutputActivityWindow.Ticks;

    // ---------- connect ----------

    /// <summary>
    /// wss-маршрут <c>/v1/live/sessions</c>: у AIMLAPI и api.openai.com это постоянный
    /// путь семейства — подставляется при любом базовом пути; базовый путь, уже
    /// оканчивающийся на <c>/live/sessions</c> (в т.ч. без сегмента /v1), считается
    /// живым маршрутом и не расширяется повторно. Модель в URI не кодируется,
    /// ключ в URI не попадает.
    /// </summary>
    public Uri BuildConnectUri()
    {
        var o = _ctx.Options;
        var ub = VoiceWsUri.Create(o.BaseUrl);
        var path = ub.Path.TrimEnd('/');
        if (!path.EndsWith("/live/sessions", StringComparison.OrdinalIgnoreCase))
        {
            path = path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? path + "/live/sessions"
                : path + "/v1/live/sessions";
        }
        ub.Path = path;
        return ub.Uri;
    }

    public IReadOnlyList<KeyValuePair<string, string>> BuildHeaders()
    {
        var o = _ctx.Options;
        var headers = new List<KeyValuePair<string, string>>(1);
        if (!string.IsNullOrEmpty(o.ApiKey))
            headers.Add(new("Authorization", $"Bearer {o.ApiKey}"));
        return headers;
    }

    /// <summary>
    /// Первый и единственный стартовый кадр — <c>session.start</c>: model /
    /// instructions / audio.format {audio/pcm, 24000} / audio.output.voice /
    /// delegation {type: client} (форма из примера спецификации). Инструкции
    /// неизменяемы после старта — поздние обновления идут через
    /// <see cref="BuildContextUpdateMessage"/>.
    /// </summary>
    public IReadOnlyList<string> BuildInitialMessages()
    {
        var o = _ctx.Options;
        // На точном AIMLAPI-endpoint session.model — канонический ID каталога
        // (документированная форма "openai/gpt-live-1"; bare "gpt-live-1" тоже
        // принимается, но canonical снимает двусмысленность). Пусто — bare
        // family default. Кастомные endpoint'ы получают модель как введена.
        var model = string.IsNullOrWhiteSpace(o.Model) ? "gpt-live-1" : o.Model;
        if (AimlapiVoiceCatalog.IsEndpoint(o.BaseUrl))
            model = AimlapiVoiceCatalog.FindModel(model)?.Id ?? model;
        var session = new JsonObject
        {
            ["model"] = model,
            ["instructions"] = o.SystemInstructions ?? "",
            ["audio"] = new JsonObject
            {
                ["format"] = new JsonObject
                {
                    ["type"] = "audio/pcm",
                    ["rate"] = SessionRateHz,
                },
                ["output"] = new JsonObject
                {
                    // Дефолт семейства — "marin" (задокументированный голос
                    // по умолчанию); регистр имени — канонический каталога.
                    ["voice"] = string.IsNullOrWhiteSpace(o.VoiceName)
                        ? "marin"
                        : AimlapiVoiceCatalog.CanonicalizeVoice(o.Model, o.VoiceName),
                },
            },
            // delegation/store по схеме AIMLAPI допускают ровно одно значение и
            // применяются автоматически — шлём единственное валидное значение
            // явно, чтобы у шлюза не было варианта дефолта "responses".
            ["delegation"] = new JsonObject
            {
                ["type"] = "client",
            },
        };
        var msg = new JsonObject
        {
            ["type"] = "session.start",
            ["session"] = session,
        };
        return new[] { msg.ToJsonString() };
    }

    // ---------- outgoing ----------

    /// <summary>
    /// <c>session.input_audio.append</c> c base64 PCM16 @24k. До
    /// <c>session.started</c> сервер аудио не принимает — кадр не строим
    /// (null = дроп у транспорта), а не буферизуем: переполненный append до
    /// готовности — это нарушение протокола, а не полезная нагрузка.
    /// </summary>
    public string? BuildAudioAppendMessage(ReadOnlyMemory<byte> pcm16MonoFrame, int sampleRate)
    {
        if (pcm16MonoFrame.IsEmpty || !_sessionStarted) return null;
        var resampled = VoicePcm16.ResamplePcm16(pcm16MonoFrame.Span, sampleRate, SessionRateHz);
        var payload = resampled ?? pcm16MonoFrame.ToArray();
        var msg = new JsonObject
        {
            ["type"] = "session.input_audio.append",
            ["audio"] = Convert.ToBase64String(payload),
        };
        return msg.ToJsonString();
    }

    /// <summary>
    /// Неинтераптное обновление контекста — <c>session.thinking.append</c>:
    /// документированный «тихий» канал (не просит речь, не прерывает вывод,
    /// не выводится пользователю). <c>delegation_id</c> обязателен-nullable →
    /// шлём явный null («общий контекст сессии»). Content режем до лимита
    /// шлюза (4096 символов с запасом).
    /// </summary>
    public string BuildContextUpdateMessage(string text)
    {
        var msg = new JsonObject
        {
            ["type"] = "session.thinking.append",
            ["delegation_id"] = null,
            ["content"] = ClipAppendContent(text),
        };
        return msg.ToJsonString();
    }

    /// <summary>
    /// Прерывание вывода у GPT-Live не имеет ни remote cancel, ни truncate:
    /// схема клиентских событий AIMLAPI исчерпана audio.append/mute/unmute +
    /// instructions/thinking/commentary.append + close — response.cancel и
    /// conversation.item.* в wire API ОТСУТСТВУЮТ. Поэтому «остановить речь,
    /// сохранив сессию» доступно только одним задокументированным способом:
    /// <c>session.instructions.append</c> — «the documented way to interrupt
    /// speech» (developers.openai.com live-conversations); текст инструкции
    /// отменяет pending acknowledgement и действует как разработческая
    /// директива в истории.
    /// Шлём, только когда вывод правдоподобно ещё активен (см.
    /// <see cref="OutputProbablyActive"/>): остановка уже молчащей сессии —
    /// лишняя строка в instruction-истории на каждый barge-in.
    /// Дальше локально гасит контроллер (ClearOutputImmediate): PCM-хвост,
    /// уже летящий по сети, без turn-id отделить от новой реплики невозможно —
    /// подавлять поток целиком нельзя, иначе свежий ответ после прерывания
    /// был бы беззвучным («new-turn starvation»). Это честная граница:
    /// протокол не даёт ничего больше.
    /// </summary>
    public IReadOnlyList<string> BuildInterruptMessages(string reason, int playedAudioMs)
    {
        if (!OutputProbablyActive)
            return Array.Empty<string>();
        Interlocked.Exchange(ref _captionInterrupted, 1);
        _ctx.EmitCaptionBoundary?.Invoke(new(_captionResponseId, Cancelled: true));

        var msg = new JsonObject
        {
            ["type"] = "session.instructions.append",
            ["delegation_id"] = null,
            ["content"] =
                "Stop speaking immediately — the user interrupted you. " +
                "Do not finish the interrupted sentence; listen for the user's next words.",
        };
        return new[] { msg.ToJsonString() };
    }

    /// <summary>
    /// Результат инструмента: named tool-calls у GPT-Live нет — провод знает
    /// только «делегацию задачи» по естественному языку
    /// (<c>session.delegation.created</c> с id/target, без аргументов) и
    /// клиентский ответ на неё — <c>session.commentary.append</c> /
    /// <c>session.thinking.append</c> c <c>delegation_id</c>. Наш
    /// <see cref="VoiceToolCallResult"/> не ссылается на delegation_id, а
    /// выдумывать tool-call-формат, которого в схеме нет, нельзя.
    /// Честный маппинг — speakable-контекст через
    /// <c>session.commentary.append</c> (delegation_id=null = «общий
    /// контекст»): модель может проговорить результат пользователю.
    /// </summary>
    public IReadOnlyList<string> BuildToolResultMessages(VoiceToolCallResult result, bool isSpeaking)
    {
        var content = $"[{result.ToolName}] {result.Output.ToJsonString()}";
        var msg = new JsonObject
        {
            ["type"] = "session.commentary.append",
            ["delegation_id"] = null,
            ["content"] = ClipAppendContent(content),
        };
        return new[] { msg.ToJsonString() };
    }

    /// <summary>Завершение сессии — <c>session.close</c>; финальный usage придёт
    /// в <c>session.closed</c> до закрытия сокета.</summary>
    public string? BuildStopMessage()
    {
        return new JsonObject { ["type"] = "session.close" }.ToJsonString();
    }

    private static string ClipAppendContent(string? text)
    {
        var t = text ?? "";
        if (t.Length <= AppendContentMaxChars) return t;
        return t[..(AppendContentMaxChars - 1)] + "…";
    }

    // ---------- incoming ----------

    public void HandleServerMessage(string json)
    {
        // Транспорт уже умер по фатальной ошибке протокола — поздние кадры
        // старого канала не вправе шевелить состояние/аудио/субтитры закрытого
        // контура (см. OpenAiRealtimeProtocol.HandleServerMessage).
        if (_ctx.GetState() == VoiceTransportState.Faulted) return;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;
        var type = TryString(root, "type") ?? "";

        switch (type)
        {
            case "session.started":
            {
                // ЕДИНСТВЕННОЕ доказательство, что session.start принят:
                // отказ приходит error-событием, а не session.created.
                // Состояние — Ready (настройки подтверждены): Listening на
                // проводе появляется с началом реплики пользователя
                // (session.input_transcript.delta), границей готовности он
                // не является. Бенч/диагностика ждут именно Ready.
                _sessionStarted = true;
                var sessionId = root.TryGetProperty("session", out var s)
                    && s.ValueKind == JsonValueKind.Object
                        ? TryString(s, "id")
                        : null;
                _ctx.SetState(VoiceTransportState.Ready);
                _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Info,
                    "session", $"GPT-Live session.started (id={sessionId ?? "?"})"));
                break;
            }

            case "session.output_audio.delta":
                HandleAudioDelta(root);
                break;

            case "session.input_transcript.delta":
                EmitTranscriptDelta(root, VoiceTurnRole.User);
                break;

            case "session.output_transcript.delta":
                EmitTranscriptDelta(root, VoiceTurnRole.Assistant);
                break;

            case "session.usage.updated":
                EmitUsage(root);
                break;

            case "session.closed":
                // Финальное событие: reason + session + usage. Биллинг итоговый —
                // эмитим usage ещё раз с секундами закрытой сессии.
                FlushPendingTranscripts();
                EmitUsage(root);
                _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Info,
                    "session", $"GPT-Live session.closed (reason={TryString(root, "reason") ?? "?"})"));
                // Проводная граница жизни сессии: после closed сокет доживает
                // до close-handshake, но сессия мертва — состояние Disconnected
                // честнее застрявшего Listening (транспорт сам увидит Close).
                _ctx.SetState(VoiceTransportState.Disconnected);
                break;

            case "session.delegation.created":
            {
                // Модель делегировала задачу «клиенту»: у провода нет named
                // tool-call — только id/target (задание — текстом в транскрипте).
                // Выполнить как tool нельзя; не имитируем исполнение — фиксируем
                // предупреждением, чтобы задача не пропала молча.
                var delegationId = root.TryGetProperty("delegation", out var d)
                    && d.ValueKind == JsonValueKind.Object
                        ? TryString(d, "id")
                        : null;
                var target = root.TryGetProperty("delegation", out var d2)
                    && d2.ValueKind == JsonValueKind.Object
                        ? TryString(d2, "target")
                        : null;
                _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Warning,
                    "delegation",
                    $"GPT-Live запросил клиентскую делегацию (id={delegationId ?? "?"}, target={target ?? "?"}): " +
                    "named tool-calls у протокола нет — задача не исполняется как инструмент"));
                break;
            }

            case "session.input_audio.muted":
            case "session.input_audio.unmuted":
            case "session.output_audio.fixture.playing":
            case "session.output_audio.fixture.played":
            case "session.instructions.appended":
            case "session.thinking.appended":
            case "session.commentary.appended":
            case "session.resumed":
            case "session.paused":
                // Подтверждения наших append/управляющих кадров и WebRTC-only
                // события — диагностикой уровня Debug, без смены состояния.
                _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Debug,
                    "session", $"GPT-Live {type}"));
                break;

            case "info":
            {
                // AIMLAPI-вариант aimlapi.warning: idle_timeout_soon /
                // max_duration_soon / insufficient_quota приходят как
                // {"type":"info", code, message} — пользовательское предупреждение.
                var code = TryString(root, "code");
                var message = TryString(root, "message") ?? code ?? "info";
                var severity = code is "idle_timeout_soon" or "max_duration_soon" or "insufficient_quota"
                    ? VoiceDiagnosticSeverity.Warning
                    : VoiceDiagnosticSeverity.Info;
                _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(severity, "server",
                    code != null ? $"[{code}] {message}" : message,
                    RawServerBody: root.GetRawText()));
                break;
            }

            case "error":
            {
                var message = root.GetRawText();
                string? code = null;
                if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                {
                    var msg = TryString(err, "message");
                    code = TryString(err, "code") ?? TryString(err, "type");
                    message = code != null ? $"[{code}] {msg}" : msg ?? message;
                }
                _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Error,
                    "server", message, RawServerBody: root.GetRawText()));
                // Server-ошибка GPT-Live — фатальна для контура (диагностика
                // ушла первой — текст для баннера); рвём контур и фиксируем
                // Faulted, чтобы поздние кадры не снимали состояние.
                _ctx.ReportFatalProtocolError?.Invoke(message);
                break;
            }

            // response.event (Responses-делегация не поддерживается AIMLAPI),
            // decision.* (Decisions не используем), transport.* (SIP),
            // session.updated (посылать session.update нельзя) — игнор молча.
        }
    }

    private void HandleAudioDelta(JsonElement root)
    {
        var b64 = TryString(root, "delta");
        if (string.IsNullOrEmpty(b64)) return;
        byte[] pcm;
        try { pcm = Convert.FromBase64String(b64); }
        catch (FormatException) { return; }

        Interlocked.Exchange(ref _lastOutputAudioUtcTicks, DateTime.UtcNow.Ticks);
        var now = Environment.TickCount64;
        if (now - _lastCaptionAudioAt >= CaptionRestartGapMs && Interlocked.Exchange(ref _captionInterrupted, 0) != 0)
        {
            _captionResponseId = Guid.NewGuid().ToString("N");
            _discardCaptionFinal = true; // the journal still owns the pre-interrupt transcript
        }
        _lastCaptionAudioAt = now;
        // Состояние Speaking НЕ ставим: границы «реплика закончилась» на
        // проводе нет; если шлюз не пришлёт ни input_transcript, ни closed,
        // застрявшее Speaking держало бы визуал бесконечно (exit-декая у
        // состояния нет). Индикатор речи точно показывает IsOutputPlaying
        // по буферу пайплайна, а границу хода даёт TranscriptCompleted при
        // смене говорящего — оба канала наблюдаемы без риска застревания.
        _ctx.EmitAudio(new VoiceAudioOutputChunk(
            pcm, SessionRateHz, VoicePcm16.ComputeRms(pcm)) { CaptionResponseId = _captionResponseId });
    }

    /// <summary>
    /// Субтитры — только дельтовые, «выполненной» границы хода у провода нет
    /// (документация: «no event marks a completed turn»). Эмитим потоковые
    /// дельты; финализацию делаем по единственным наблюдаемым границам —
    /// смене говорящего (начало реплики другой стороны закрывает ход) и
    /// session.closed. TurnId нет — дедуп контроллера по тексту в окне.
    /// </summary>
    private void EmitTranscriptDelta(JsonElement root, VoiceTurnRole role)
    {
        var text = TryString(root, "delta") ?? TryString(root, "text");
        if (string.IsNullOrEmpty(text)) return;

        var sb = role == VoiceTurnRole.User ? _userTurn : _assistantTurn;
        var other = role == VoiceTurnRole.User ? _assistantTurn : _userTurn;
        // Начало реплики второй стороны — честная граница: зафиксировать
        // накопленное первой стороной как завершённый ход до продолжения.
        if (other.Length > 0)
            FlushTranscript(role == VoiceTurnRole.User ? VoiceTurnRole.Assistant : VoiceTurnRole.User);

        if (role == VoiceTurnRole.User && (other.Length > 0 || _lastCaptionAudioAt != 0))
        {
            _ctx.EmitCaptionBoundary?.Invoke(new(_captionResponseId, Cancelled: Volatile.Read(ref _captionInterrupted) != 0));
            _captionResponseId = Guid.NewGuid().ToString("N");
            _lastCaptionAudioAt = 0;
            Interlocked.Exchange(ref _captionInterrupted, 0);
        }

        if (role == VoiceTurnRole.User
            && _ctx.GetState() is VoiceTransportState.Speaking or VoiceTransportState.Thinking)
        {
            // Пользователь заговорил поверх/после вывода модели (barge-in).
            _ctx.SetState(VoiceTransportState.Listening);
        }

        sb.Append(text);
        _ctx.EmitTranscriptDelta(new VoiceTranscriptEvent(role, text, false)
        {
            AudioTranscript = role == VoiceTurnRole.Assistant && Volatile.Read(ref _captionInterrupted) == 0
                ? new(_captionResponseId, TryString(root, "event_id")) : null,
        });
    }

    private void FlushTranscript(VoiceTurnRole role)
    {
        var sb = role == VoiceTurnRole.User ? _userTurn : _assistantTurn;
        if (sb.Length == 0) return;
        var text = sb.ToString();
        sb.Clear();
        _ctx.EmitTranscriptCompleted(new VoiceTranscriptEvent(role, text, true)
        {
            AudioTranscript = role == VoiceTurnRole.Assistant && !_discardCaptionFinal && Volatile.Read(ref _captionInterrupted) == 0
                ? new(_captionResponseId, IsSnapshot: true) : null,
        });
        if (role == VoiceTurnRole.Assistant) _discardCaptionFinal = false;
    }

    private void FlushPendingTranscripts()
    {
        FlushTranscript(VoiceTurnRole.User);
        FlushTranscript(VoiceTurnRole.Assistant);
    }

    /// <summary>
    /// Биллинг GPT-Live — за секунды сессии (pricing unit = second):
    /// <c>session.usage.updated.usage.seconds</c> — накопительные billed
    /// секунды, <c>active_seconds</c>/<c>paused_seconds</c> — разбивка.
    /// Токенного учёта у wire API нет → usage-репорт несёт только длительность
    /// (TokenInput/Output = 0, SessionSeconds из счётчика шлюза — точнее
    /// локальных часов).
    /// </summary>
    private void EmitUsage(JsonElement root)
    {
        double seconds = 0;
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            var sec = TryDouble(usage, "seconds");
            if (sec <= 0) sec = TryDouble(usage, "active_seconds") + TryDouble(usage, "paused_seconds");
            if (sec > 0) seconds = sec;
        }
        if (seconds <= 0) seconds = _ctx.GetSessionSeconds();
        // usage.seconds/session.clock накопительные — на провод только
        // приращение (накопители суммируют репорты).
        var delta = Math.Max(0, seconds - _usageEmittedSeconds);
        _usageEmittedSeconds = seconds;
        _ctx.EmitUsage(new VoiceUsageReport(0, 0, 0, 0, delta));
    }

    /// <summary>Уже эмитнутые наверх секунды сессии (дельта-формат репорта).</summary>
    private double _usageEmittedSeconds;

    private static string? TryString(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object
           && obj.TryGetProperty(name, out var p)
           && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static double TryDouble(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object
           && obj.TryGetProperty(name, out var p)
           && p.ValueKind == JsonValueKind.Number
            ? p.GetDouble()
            : 0;
}
