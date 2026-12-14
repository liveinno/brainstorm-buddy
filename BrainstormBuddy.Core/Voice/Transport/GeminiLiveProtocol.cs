using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BrainstormBuddy.Voice.Transport;

/// <summary>
/// Gemini Live Bidirectional WebSocket (<c>BidiGenerateContent</c>) — прямой
/// googleapis и шлюз AIMLAPI (<c>api.aimlapi.com</c>).
/// AIMLAPI (docs.aimlapi.com/capabilities/realtime-sessions + api-reference
/// realtime-models/google/gemini-3.8-live, проверено 2026-11-20): маршрут
/// строго <see cref="BidiPath"/>; креда — ровно один заголовок
/// <c>Authorization: Bearer</c> (креды в query — 400 credential_in_query,
/// два креденшела — ambiguous_credential); первый кадр — <c>setup</c> за 10 с,
/// иначе close 1008 invalid_first_frame; в setup НЕЛЬЗЯ
/// <c>inputAudioTranscription</c> (input_transcription_not_supported),
/// <c>sessionResumption</c> (session_resumption_not_supported),
/// <c>thinkingConfig</c>, proactive_audio, safetySettings, labels, fileData
/// и инструменты кроме functionDeclarations (≤32); контекст сжимается шлюзом
/// 32k→16k токенов; сессия ≤10 мин, idle 300 с без клиентских кадров.
/// Ошибки — JSON <c>{"error":{code,status?,message}}</c> и/или код/причина
/// close-кадра (1007 invalid_json, 1009 message_too_big>1MiB, 4409
/// max_duration и др.; 4xxx — фатальны).
/// Ответ настраивается <c>responseModalities=["AUDIO"]</c> +
/// <c>outputAudioTranscription</c>; удалённые поля (<c>thinking_level</c>,
/// <c>thinking_config</c>, <c>enable_affective_dialog</c>, <c>proactive_audio</c>)
/// НИКОГДА не отправляются.
/// Клиентского кадра отмены генерации в протоколе НЕТ: прерывание выполняет
/// серверный VAD и подтверждает <c>serverContent.interrupted</c>; ручной
/// локальный срез — только граница подавления устаревшего вывода.
/// Контекст обновляется <c>realtimeInput.text</c>: по спецификации Live API
/// (ai.google.dev/api-reference/live) clientContent у conversational-моделей
/// «interrupts any current model generation», а realtimeInput «can be sent
/// continuously without interruption to model generation»; молчаливого
/// канала контекста в протоколе нет — обновление может начать новый ход.
/// </summary>
internal sealed class GeminiLiveProtocol : IVoiceSessionProtocol
{
    /// <summary>WS-путь BidiGenerateContent относительно хоста (googleapis или AIMLAPI).</summary>
    internal const string BidiPath =
        "/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";

    /// <summary>Шлюз AIMLAPI принимает не более 32 functionDeclarations в setup
    /// (<see cref="VoiceToolPriority.AimlapiMaxToolDeclarations"/>).</summary>
    private const int AimlapiMaxFunctionDeclarations = VoiceToolPriority.AimlapiMaxToolDeclarations;

    /// <summary>
    /// Потолок длины setup.systemInstruction.parts[0].text на проводе.
    /// Шлюз AIMLAPI отклоняет handshake ошибкой invalid_value при > 16384 симв.
    /// </summary>
    internal const int MaxSystemInstructionChars = 16_000;
    /// <summary>Имена query-параметров, которые AIMLAPI считает кредами (400 credential_in_query).</summary>
    private static readonly string[] s_credentialQueryKeys =
        { "key", "api_key", "apikey", "token", "access_token", "auth_token" };

    private readonly VoiceProtocolContext _ctx;
    private readonly bool _isAimlapi;
    private readonly StringBuilder _assistantTurn = new();
    private readonly StringBuilder _userTurn = new();
    private string _captionResponseId = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Граница локального среза: пока взведена, аудио и output-субтитры текущей
    /// (обрезанной) генерации отбрасываются до ближайшего turnComplete|interrupted.
    /// </summary>
    private volatile bool _suppressModelOutput;

    // Монотонные счётчики usage: шлюз тарифицирует по ходам, usageMetadata нового
    // хода может прийти меньше накопленной — сводный отчёт не должен «сбрасываться».
    private int _usageInText, _usageOutText, _usageInAudio, _usageOutAudio;
    // Уже отправленные наверх дельты свода + секунды (дельта-формат репорта).
    private int _usageEmittedInText, _usageEmittedOutText, _usageEmittedInAudio, _usageEmittedOutAudio;
    private double _usageEmittedSeconds;

    // ---------- клиентский VAD-гейт (только шлюз AIMLAPI) ----------
    // AIMLAPI Bidi не исполняет серверный VAD по realtimeInput.audio: без
    // явной границы хода модель молчит вечно (live-прогон 2026-11-25:
    // realtimeInput.text и audioStreamEnd отвечают, голая аудиодорожка — нет).
    // Локальный энергетический VAD закрывает ход audioStreamEnd после
    // VadSilenceTailMs тишины, следующий кадр снова открывает поток.
    private const double VadSpeechRms = 180.0;      // порог RMS int16 (микрофон ~речь >> фон)
    private const int VadMinSpeechMs = 240;         // короткие шумы не образуют ход
    private const int VadSilenceTailMs = 650;       // хвост тишины, после которой конец реплики
    private int _vadSpeechMs;
    private int _vadSilenceMs;
    private bool _vadInSpeech;

    public GeminiLiveProtocol(VoiceProtocolContext context)
    {
        _ctx = context;
        _isAimlapi = AimlapiVoiceCatalog.IsEndpoint(context.Options.BaseUrl);
    }

    /// <summary>Gemini Live принимает входной PCM16 на 16 кГц.</summary>
    public int TargetInputSampleRateHz => 16000;

    public bool AcceptsBinaryJson => true;

    /// <summary>Шлюз AIMLAPI отклоняет inputAudioTranscription фатально на setup
    /// (input_transcription_not_supported, проверено voice-bench 2026-11-25 на
    /// gemini-3.8-live) → реплик юзера от транспорта не будет; слова юзера
    /// зеркалит основной mic-STT контур.</summary>
    public bool EmitsInputTranscription => !_isAimlapi;

    // ---------- connect ----------

    public Uri BuildConnectUri()
    {
        var o = _ctx.Options;
        var ub = VoiceWsUri.Create(o.BaseUrl);
        if (_isAimlapi)
        {
            // Документированный маршрут AIMLAPI — фиксированный путь от хоста;
            // сохранённый family-path и креды в query из BaseUrl отсекаются.
            ub.Path = BidiPath;
            ub.Query = RemoveCredentialQueryParams(ub.Query);
            return ub.Uri;
        }
        var path = ub.Path.TrimEnd('/');
        if (!path.Contains("BidiGenerateContent", StringComparison.OrdinalIgnoreCase)
            && !path.Contains("/ws/", StringComparison.OrdinalIgnoreCase))
        {
            path += BidiPath;
        }
        ub.Path = path;
        if (!string.IsNullOrEmpty(o.ApiKey) && !VoiceWsUri.HasQueryParam(ub, "key"))
            VoiceWsUri.SetQueryParam(ub, "key", o.ApiKey);
        return ub.Uri;
    }

    public IReadOnlyList<KeyValuePair<string, string>> BuildHeaders()
    {
        var o = _ctx.Options;
        var headers = new List<KeyValuePair<string, string>>(2);
        if (string.IsNullOrEmpty(o.ApiKey))
            return headers;
        if (_isAimlapi)
        {
            // AIMLAPI: ровно один креденшел в заголовке — ?key= в URL отклоняется
            // (400 credential_in_query), два креденшела — ambiguous_credential.
            headers.Add(new("Authorization", $"Bearer {o.ApiKey}"));
            return headers;
        }
        headers.Add(new("x-goog-api-key", o.ApiKey));
        var ub = VoiceWsUri.Create(o.BaseUrl);
        // На кастомном (не googleapis) шлюзе дополнительно шлём Bearer —
        // googleapis сам игнорирует Authorization при ?key=.
        if (!ub.Host.EndsWith(".googleapis.com", StringComparison.OrdinalIgnoreCase))
            headers.Add(new("Authorization", $"Bearer {o.ApiKey}"));
        return headers;
    }

    public IReadOnlyList<string> BuildInitialMessages()
    {
        var o = _ctx.Options;
        var model = o.Model ?? "";
        if (!model.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            model = "models/" + model;

        var generationConfig = new JsonObject
        {
            ["responseModalities"] = new JsonArray("AUDIO"),
            ["speechConfig"] = new JsonObject
            {
                ["voiceConfig"] = new JsonObject
                {
                    ["prebuiltVoiceConfig"] = new JsonObject
                    {
                        // Регистр имени — канонический каталога (Puck/Kore…);
                        // дефолт семейства — "Puck" из документации Live API.
                        ["voiceName"] = string.IsNullOrWhiteSpace(o.VoiceName)
                            ? "Puck"
                            : AimlapiVoiceCatalog.CanonicalizeVoice(o.Model, o.VoiceName),
                    },
                },
            },
        };

        var setup = new JsonObject
        {
            ["model"] = model,
            ["generationConfig"] = generationConfig,
            ["outputAudioTranscription"] = new JsonObject(),
        };
        // Шлюз AIMLAPI отклоняет inputAudioTranscription
        // (input_transcription_not_supported — fatal на setup, проверено
        // voice-bench 2026-11-25 на gemini-3.8-live): поле отправляем только
        // прямому googleapis и прочим совместимым endpoint'ам. Реплики юзера
        // на AIMLAPI зеркалит основной mic-STT контур: подавленные гейтом
        // voice-suppress чанки идут транскриптом в ленту/журнал (App.xaml.cs).
        if (!_isAimlapi)
            setup["inputAudioTranscription"] = new JsonObject();

        var instructions = o.SystemInstructions ?? "";
        if (instructions.Length > MaxSystemInstructionChars)
        {
            var origLen = instructions.Length;
            instructions = VoiceSessionController.SafeTruncate(instructions, MaxSystemInstructionChars);
            _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Warning, "setup",
                $"systemInstruction обрезан с {origLen} до {instructions.Length} символов " +
                $"(лимит протокола ≤ {MaxSystemInstructionChars})"));
        }
        if (instructions.Length > 0)
        {
            setup["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray
                {
                    new JsonObject { ["text"] = instructions },
                },
            };
        }

        var tools = SerializeTools();
        if (tools.Count > 0)
            setup["tools"] = tools;

        var msg = new JsonObject { ["setup"] = setup };
        return new[] { msg.ToJsonString() };
    }

    /// <summary>
    /// Декларации инструментов в формате Gemini Live; для
    /// <see cref="VoiceToolExecutionMode.AsyncBackgroundWithFollowUp"/>
    /// добавляется <c>"behavior": "NON_BLOCKING"</c>. На шлюзе AIMLAPI
    /// разрешены только functionDeclarations и не более 32 штук —
    /// лишние отсекаем с диагностикой, иначе setup отклонится целиком.
    /// </summary>
    private JsonArray SerializeTools()
    {
        var declarations = new JsonArray();
        var skipped = 0;
        // Стабильная приоритизация перед срезом до 32 (AIMLAPI): ключевые
        // голосовые/хостовые/памятные/файловые инструменты гарантированно
        // попадают в setup.tools даже при расширении каталога.
        var orderedTools = _isAimlapi
            ? VoiceToolPriority.Prioritized(_ctx.Options.Tools, AimlapiMaxFunctionDeclarations)
            : _ctx.Options.Tools;
        foreach (var t in orderedTools)
        {
            if (_isAimlapi && declarations.Count >= AimlapiMaxFunctionDeclarations)
            {
                skipped++;
                continue;
            }
            var decl = new JsonObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["parameters"] = t.ParametersJsonSchema.DeepClone(),
            };
            if (t.ExecutionMode == VoiceToolExecutionMode.AsyncBackgroundWithFollowUp)
                decl["behavior"] = "NON_BLOCKING";
            declarations.Add(decl);
        }
        // Prioritized уже обрезал список до лимита — до цикла лишние не
        // доходят; пропущенные считаем от исходного каталога.
        if (_isAimlapi)
            skipped += _ctx.Options.Tools.Count - orderedTools.Count;
        if (skipped > 0)
        {
            _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Warning, "setup",
                $"AIMLAPI принимает до {AimlapiMaxFunctionDeclarations} functionDeclarations — " +
                $"пропущено {skipped} объявлений"));
        }
        var tools = new JsonArray();
        if (declarations.Count > 0)
            tools.Add(new JsonObject { ["functionDeclarations"] = declarations });
        return tools;
    }

    // Приоритет среза tools — в VoiceToolPriority (общий с OpenAiRealtimeProtocol).

    // ---------- outgoing ----------

    public string? BuildAudioAppendMessage(ReadOnlyMemory<byte> pcm16MonoFrame, int sampleRate)
    {
        if (pcm16MonoFrame.IsEmpty) return null;
        var resampled = VoicePcm16.ResamplePcm16(pcm16MonoFrame.Span, sampleRate, TargetInputSampleRateHz);
        var payload = resampled ?? pcm16MonoFrame.ToArray();
        if (_isAimlapi)
            TrackAimlapiVad(payload);
        var msg = new JsonObject
        {
            ["realtimeInput"] = new JsonObject
            {
                ["audio"] = new JsonObject
                {
                    ["mimeType"] = $"audio/pcm;rate={TargetInputSampleRateHz}",
                    ["data"] = Convert.ToBase64String(payload),
                },
            },
        };
        return msg.ToJsonString();
    }

    /// <summary>Явный конец аудио-хода: флашит серверный VAD Live API и
    /// форсирует turnComplete. Без него шлюз AIMLAPI не поднимает ответ на
    /// <c>realtimeInput.audio</c> даже после длинной тишины (live-прогон
    /// 2026-11-25: realtimeInput.text отвечает, аудио — нет).</summary>
    public string? BuildAudioStreamEndMessage()
    {
        var msg = new JsonObject
        {
            ["realtimeInput"] = new JsonObject
            {
                ["audioStreamEnd"] = true,
            },
        };
        return msg.ToJsonString();
    }

    /// <summary>Энергетический VAD по готовому payload'у кадра: речь
    /// ≥<see cref="VadMinSpeechMs"/> + тишина ≥<see cref="VadSilenceTailMs"/>
    /// → <c>audioStreamEnd</c> через <see cref="VoiceProtocolContext.EnqueueSend"/>.
    /// Маркер уходит тем же сокетом; редкая гонка с последним аудиокадром
    /// безвредна — шлюз закрывает ход по накопленному буферу.</summary>
    private void TrackAimlapiVad(byte[] pcm16)
    {
        var samples = pcm16.Length / 2;
        if (samples == 0) return;
        double sumSq = 0;
        for (var i = 0; i < pcm16.Length - 1; i += 2)
        {
            var s = (short)(pcm16[i] | (pcm16[i + 1] << 8));
            sumSq += (double)s * s;
        }
        var rms = Math.Sqrt(sumSq / samples);
        var frameMs = (int)Math.Round(samples * 1000.0 / TargetInputSampleRateHz);

        if (rms >= VadSpeechRms)
        {
            _vadInSpeech = true;
            _vadSpeechMs += frameMs;
            _vadSilenceMs = 0;
            return;
        }
        if (!_vadInSpeech) return;
        _vadSilenceMs += frameMs;
        if (_vadSilenceMs < VadSilenceTailMs) return;

        var spoke = _vadSpeechMs;
        _vadInSpeech = false;
        _vadSpeechMs = 0;
        _vadSilenceMs = 0;
        if (spoke < VadMinSpeechMs) return; // шумовой всплеск — хода не было

        var end = BuildAudioStreamEndMessage();
        if (end != null) _ctx.EnqueueSend(end);
    }

    /// <summary>
    /// Фоновое обновление контекста — <c>realtimeInput.text</c>. По спецификации
    /// Live API realtimeInput «can be sent continuously without interruption to
    /// model generation», тогда как clientContent у conversational-моделей
    /// безусловно прерывает генерацию (неинтераптный turnComplete=false —
    /// только у TTS-моделей). Обновление может инициировать новый ход модели;
    /// полностью «молчаливого» канала контекста в протоколе нет.
    /// </summary>
    public string BuildContextUpdateMessage(string text)
    {
        // Лимит realtimeInput.text — 32 768 символов на часть (AIMLAPI Live):
        // контекст длиннее режем с маркером, иначе шлюз отклонит кадр целиком.
        const int maxTextChars = 32768;
        var body = "[Контекст обновлён]\n" + (text ?? "");
        if (body.Length > maxTextChars)
        {
            body = body[..(maxTextChars - 1)] + "…";
            _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Warning,
                "context", $"Контекст урезан до {maxTextChars} символов (лимит realtimeInput.text)"));
        }
        var msg = new JsonObject
        {
            ["realtimeInput"] = new JsonObject
            {
                ["text"] = body,
            },
        };
        return msg.ToJsonString();
    }

    /// <summary>
    /// Клиентского кадра отмены генерации в Gemini Live НЕТ (barge-in делает
    /// серверный VAD и подтверждает <c>serverContent.interrupted</c>;
    /// <c>response.cancel</c> — кадр OpenAI Realtime, здесь он фантом).
    /// Ручной локальный срез работает только на приёме: если модель сейчас
    /// говорит/думает, взводим <see cref="_suppressModelOutput"/> — аудио и
    /// output-субтитры обрезанной генерации отбрасываются до первого
    /// turnComplete|interrupted, который и закрывает границу. Пока генерация
    /// не идёт, взводить нечего: следующее serverContent — уже новый ход,
    /// и гасить его нельзя.
    /// </summary>
    public IReadOnlyList<string> BuildInterruptMessages(string reason, int playedAudioMs)
    {
        if (_ctx.GetState() is VoiceTransportState.Speaking or VoiceTransportState.Thinking)
        {
            _suppressModelOutput = true;
            _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Debug, "interrupt",
                $"Локальный срез '{reason}': вывод текущей генерации подавляется до границы хода"));
        }
        return Array.Empty<string>();
    }

    public IReadOnlyList<string> BuildToolResultMessages(VoiceToolCallResult result, bool isSpeaking)
    {
        var response = (JsonObject)result.Output.DeepClone();
        if (result.NonBlocking)
            response["scheduling"] = "WHEN_IDLE";
        var msg = new JsonObject
        {
            ["toolResponse"] = new JsonObject
            {
                ["functionResponses"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = result.CallId,
                        ["name"] = result.ToolName,
                        ["response"] = response,
                    },
                },
            },
        };
        return new[] { msg.ToJsonString() };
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

        if (root.TryGetProperty("setupComplete", out _))
        {
            if (_ctx.GetState() is VoiceTransportState.Connecting or VoiceTransportState.Ready)
                _ctx.SetState(VoiceTransportState.Ready);
            _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Info, "session",
                "Gemini Live setupComplete"));
        }

        if (root.TryGetProperty("serverContent", out var serverContent)
            && serverContent.ValueKind == JsonValueKind.Object)
        {
            HandleServerContent(serverContent);
        }

        if (root.TryGetProperty("toolCall", out var toolCall)
            && toolCall.ValueKind == JsonValueKind.Object)
        {
            HandleToolCall(toolCall);
        }

        // Сервер просит отменить ранее выданные functionCalls (приходит при
        // прерывании хода). В контракте транспорта события отмены нет —
        // фиксируем в диагностике; поздний toolResponse шлюз проигнорирует.
        if (root.TryGetProperty("toolCallCancellation", out var cancellation)
            && cancellation.ValueKind == JsonValueKind.Object)
        {
            var ids = new StringBuilder();
            if (cancellation.TryGetProperty("ids", out var idArr)
                && idArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var id in idArr.EnumerateArray())
                {
                    if (id.ValueKind != JsonValueKind.String) continue;
                    if (ids.Length > 0) ids.Append(", ");
                    ids.Append(id.GetString());
                }
            }
            _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Warning, "tools",
                $"Сервер отменил вызовы инструментов (ids: {(ids.Length > 0 ? ids.ToString() : "?")})",
                RawServerBody: root.GetRawText()));
        }

        // goAway — сервер скоро закроет соединение (timeLeft до ABORTED).
        if (root.TryGetProperty("goAway", out var goAway)
            && goAway.ValueKind == JsonValueKind.Object)
        {
            var left = TryString(goAway, "timeLeft");
            _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Warning, "session",
                $"Сервер скоро закроет соединение (goAway{(left != null ? $", timeLeft={left}" : "")})",
                RawServerBody: root.GetRawText()));
        }

        if (root.TryGetProperty("usageMetadata", out var usage)
            && usage.ValueKind == JsonValueKind.Object)
        {
            EmitUsage(usage);
        }

        // Ошибка шлюза — Google-форма {"error":{"code":400,"status":"...",
        // "message":"..."}} (AIMLAPI шлёт её перед закрытием сокета, warning-
        // событий у Gemini Live нет) или неструктурное значение.
        if (root.TryGetProperty("error", out var error)
            && error.ValueKind != JsonValueKind.Null)
        {
            string message;
            int? code = null;
            if (error.ValueKind == JsonValueKind.Object)
            {
                message = TryString(error, "message") ?? error.GetRawText();
                var status = TryString(error, "status");
                if (!string.IsNullOrEmpty(status) && !message.Contains(status))
                    message = $"{status}: {message}";
                if (error.TryGetProperty("code", out var codeProp))
                {
                    if (codeProp.ValueKind == JsonValueKind.Number
                        && codeProp.TryGetInt32(out var numericCode)
                        && numericCode is >= 100 and <= 599)
                    {
                        code = numericCode;
                    }
                    else if (codeProp.ValueKind == JsonValueKind.String
                             && codeProp.GetString() is { Length: > 0 } codeText
                             && !message.Contains(codeText))
                    {
                        message = $"[{codeText}] {message}";
                    }
                }
            }
            else
            {
                message = error.GetRawText();
            }
            _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Error, "server",
                message, HttpStatusCode: code, RawServerBody: root.GetRawText()));
            // Server-ошибка Gemini Live — фатальна для контура: диагностика
            // ушла первой (текст для баннера), дальше рвём сокет и фиксируем
            // Faulted, поздние кадры не снимут сессию с ошибки.
            _ctx.ReportFatalProtocolError?.Invoke(message);
        }
    }

    private void HandleServerContent(JsonElement serverContent)
    {
        // modelTurn.parts[].inlineData: PCM16 (audio/pcm;rate=24000).
        if (serverContent.TryGetProperty("modelTurn", out var modelTurn)
            && modelTurn.ValueKind == JsonValueKind.Object)
        {
            FlushUserTranscript();
            if (modelTurn.TryGetProperty("parts", out var parts)
                && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object
                        || !part.TryGetProperty("inlineData", out var inlineData)
                        || inlineData.ValueKind != JsonValueKind.Object
                        || !inlineData.TryGetProperty("data", out var dataProp)
                        || dataProp.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }
                    byte[] pcm;
                    try { pcm = Convert.FromBase64String(dataProp.GetString()!); }
                    catch (FormatException) { continue; }
                    // Граница локального среза: аудио обрезанной генерации
                    // молча отбрасывается — иначе «мёртвый» ответ оживёт в
                    // playback-очереди после ручного перебивания.
                    if (_suppressModelOutput) continue;
                    var rate = ParseRateFromMime(
                        inlineData.TryGetProperty("mimeType", out var mime)
                            ? mime.GetString()
                            : null);
                    _ctx.SetState(VoiceTransportState.Speaking);
                    _ctx.EmitAudio(new VoiceAudioOutputChunk(
                        pcm, rate, VoicePcm16.ComputeRms(pcm)) { CaptionResponseId = _captionResponseId });
                }
            }
        }

        // outputTranscription — текст голоса Omni (Assistant). При активной
        // границе среза субтитры той же обрезанной генерации отбрасываем.
        if (serverContent.TryGetProperty("outputTranscription", out var outTr)
            && outTr.ValueKind == JsonValueKind.Object)
        {
            var text = TryString(outTr, "text");
            if (!string.IsNullOrEmpty(text) && !_suppressModelOutput)
            {
                _assistantTurn.Append(text);
                _ctx.EmitTranscriptDelta(new VoiceTranscriptEvent(
                    VoiceTurnRole.Assistant, text, false) { AudioTranscript = new(_captionResponseId) });
            }
        }

        // inputTranscription — реплика пользователя (User).
        if (serverContent.TryGetProperty("inputTranscription", out var inTr)
            && inTr.ValueKind == JsonValueKind.Object)
        {
            var text = TryString(inTr, "text");
            if (!string.IsNullOrEmpty(text))
            {
                _userTurn.Append(text);
                _ctx.EmitTranscriptDelta(new VoiceTranscriptEvent(
                    VoiceTurnRole.User, text, false));
            }
        }

        // serverContent.interrupted — пользователь перебил ответ Omni (barge-in)
        // либо шлюз подтвердил обрыв генерации. Это граница хода: снимаем
        // подавление — следующее serverContent принадлежит новой генерации.
        if (serverContent.TryGetProperty("interrupted", out var interrupted)
            && IsTruthy(interrupted))
        {
            FlushUserTranscript();
            if (Interlocked.Exchange(ref _suppressModelOutput, false))
            {
                DiscardAssistantTranscript();
            }
            else
            {
                FlushAssistantTranscript();
            }
            _ctx.EmitRemoteInterrupted();
            _ctx.EmitCaptionBoundary?.Invoke(new(_captionResponseId, Cancelled: true));
            _captionResponseId = Guid.NewGuid().ToString("N");
            if (_ctx.GetState() is VoiceTransportState.Speaking or VoiceTransportState.Thinking)
                _ctx.SetState(VoiceTransportState.Listening);
        }

        if (serverContent.TryGetProperty("turnComplete", out var turnComplete)
            && IsTruthy(turnComplete))
        {
            FlushUserTranscript();
            if (Interlocked.Exchange(ref _suppressModelOutput, false))
            {
                DiscardAssistantTranscript();
                _ctx.EmitCaptionBoundary?.Invoke(new(_captionResponseId, Cancelled: true));
            }
            else
            {
                FlushAssistantTranscript();
                _ctx.EmitCaptionBoundary?.Invoke(new(_captionResponseId));
            }
            _captionResponseId = Guid.NewGuid().ToString("N");
            if (_ctx.GetState() is VoiceTransportState.Speaking or VoiceTransportState.Thinking)
                _ctx.SetState(VoiceTransportState.Listening);
        }
    }

    private void HandleToolCall(JsonElement toolCall)
    {
        if (!toolCall.TryGetProperty("functionCalls", out var calls)
            || calls.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var call in calls.EnumerateArray())
        {
            if (call.ValueKind != JsonValueKind.Object) continue;
            var callId = TryString(call, "id") ?? "";
            var name = TryString(call, "name") ?? "";
            var args = call.TryGetProperty("args", out var argsProp)
                && argsProp.ValueKind == JsonValueKind.Object
                ? argsProp.Clone()
                : JsonSerializer.SerializeToElement(new JsonObject());
            _ctx.EmitToolCall(new VoiceToolCallRequest(callId, name, args));
        }
    }

    private void EmitUsage(JsonElement usage)
    {
        // promptTokenDetails[].tokenCount по modality AUDIO/TEXT (camelCase),
        // с фолбэком на верхнеуровневые счётчики и snake_case.
        var inputText = DetailTokenCount(usage, "promptTokenDetails", "TEXT");
        var inputAudio = DetailTokenCount(usage, "promptTokenDetails", "AUDIO");
        // responseTokenDetails и candidatesTokenDetails — ДВА имени одной
        // разбивки ответа (generationConfig.candidates ↔ response): суммировать
        // нельзя — шлюз шлёт обе с одинаковым содержимым, и выход задваивался.
        var outTextDetail = DetailTokenCount(usage, "responseTokenDetails", "TEXT");
        var outAudioDetail = DetailTokenCount(usage, "responseTokenDetails", "AUDIO");
        var outputText = outTextDetail > 0 ? outTextDetail
            : DetailTokenCount(usage, "candidatesTokenDetails", "TEXT");
        var outputAudio = outAudioDetail > 0 ? outAudioDetail
            : DetailTokenCount(usage, "candidatesTokenDetails", "AUDIO");
        if (inputText == 0 && inputAudio == 0)
        {
            // camelCase/snake_case — два написания одного поля, сумма
            // задваивала вход при шлюзе, шлющем обе формы.
            inputText = TryInt(usage, "promptTokenCount") + TryInt(usage, "prompt_token_count");
        }
        if (outputText == 0 && outputAudio == 0)
        {
            // responseTokenCount и candidatesTokenCount — тоже алиасы (один
            // кандидат): берём первый ненулевой, сумма задваивала выход.
            outputText = Math.Max(TryInt(usage, "responseTokenCount"), TryInt(usage, "response_token_count"));
            if (outputText == 0)
                outputText = Math.Max(TryInt(usage, "candidatesTokenCount"), TryInt(usage, "candidates_token_count"));
        }
        // Несбрасывающий свод: AIMLAPI тарифицирует Gemini Live по ходам и
        // usageMetadata нового хода может быть меньше накопленной за сессию.
        var inText = Math.Max(_usageInText, inputText);
        var outText = Math.Max(_usageOutText, outputText);
        var inAudio = Math.Max(_usageInAudio, inputAudio);
        var outAudio = Math.Max(_usageOutAudio, outputAudio);
        _usageInText = inText; _usageOutText = outText;
        _usageInAudio = inAudio; _usageOutAudio = outAudio;
        // На провод — ДЕЛЬТА со сводного максимума: накопители
        // (TokenLedger.AddVoice, VoiceUsageAccumulator) суммируют репорты, и
        // полный cumulative-значение задваивало бы расход каждый ход.
        var seconds = _ctx.GetSessionSeconds();
        var deltaSeconds = Math.Max(0, seconds - _usageEmittedSeconds);
        _usageEmittedSeconds = seconds;
        _ctx.EmitUsage(new VoiceUsageReport(
            inText - _usageEmittedInText, outText - _usageEmittedOutText,
            inAudio - _usageEmittedInAudio, outAudio - _usageEmittedOutAudio,
            deltaSeconds));
        _usageEmittedInText = inText; _usageEmittedOutText = outText;
        _usageEmittedInAudio = inAudio; _usageEmittedOutAudio = outAudio;
    }

    private static int DetailTokenCount(JsonElement usage, string detailsName, string modality)
    {
        var snake = ToSnakeCase(detailsName);
        JsonElement details = default;
        var found = (usage.TryGetProperty(detailsName, out details)
                     || usage.TryGetProperty(snake, out details))
                    && details.ValueKind == JsonValueKind.Array;
        if (!found) return 0;
        var total = 0;
        foreach (var d in details.EnumerateArray())
        {
            if (d.ValueKind != JsonValueKind.Object) continue;
            var mod = TryString(d, "modality");
            if (!string.Equals(mod, modality, StringComparison.OrdinalIgnoreCase)) continue;
            total += TryInt(d, "tokenCount") + TryInt(d, "token_count");
        }
        return total;
    }

    private static string ToSnakeCase(string name)
    {
        var sb = new StringBuilder(name.Length + 4);
        foreach (var c in name)
        {
            if (char.IsUpper(c)) { sb.Append('_'); sb.Append(char.ToLowerInvariant(c)); }
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private void FlushUserTranscript()
    {
        if (_userTurn.Length == 0) return;
        var text = _userTurn.ToString();
        _userTurn.Clear();
        _ctx.EmitTranscriptCompleted(new VoiceTranscriptEvent(VoiceTurnRole.User, text, true));
    }

    private void FlushAssistantTranscript()
    {
        if (_assistantTurn.Length == 0) return;
        var text = _assistantTurn.ToString();
        _assistantTurn.Clear();
        _ctx.EmitTranscriptCompleted(new VoiceTranscriptEvent(VoiceTurnRole.Assistant, text, true)
        {
            AudioTranscript = new(_captionResponseId, IsSnapshot: true),
        });
    }

    /// <summary>Отбрасывает накопленный буфер субтитров обрезанной генерации без эмита.</summary>
    private void DiscardAssistantTranscript() => _assistantTurn.Clear();

    /// <summary>
    /// Удаляет из query строку параметров-кредов (<c>key</c>, <c>api_key</c>,
    /// <c>token</c>, <c>access_token</c> и пр.) — AIMLAPI отклоняет такое
    /// подключение как <c>credential_in_query</c>. Прочие параметры сохраняются.
    /// </summary>
    private static string RemoveCredentialQueryParams(string query)
    {
        if (string.IsNullOrEmpty(query)) return query;
        var parts = query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            var eq = part.IndexOf('=');
            var name = eq >= 0 ? part[..eq] : part;
            if (!IsCredentialQueryKey(name)) kept.Add(part);
        }
        return string.Join('&', kept);
    }

    private static bool IsCredentialQueryKey(string name)
    {
        foreach (var key in s_credentialQueryKeys)
        {
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsTruthy(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.Number => value.TryGetInt32(out var n) && n != 0,
        JsonValueKind.String => bool.TryParse(value.GetString(), out var b) && b,
        JsonValueKind.Object => true, // {"interrupted":{...}} форма тоже означает прерывание
        _ => false,
    };

    private static int ParseRateFromMime(string? mimeType)
    {
        if (string.IsNullOrEmpty(mimeType)) return 24000;
        var idx = mimeType.IndexOf("rate=", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return 24000;
        var span = mimeType.AsSpan(idx + 5);
        var len = 0;
        while (len < span.Length && char.IsDigit(span[len])) len++;
        return int.TryParse(span[..len], out var rate) && rate > 0 ? rate : 24000;
    }

    private static string? TryString(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object
           && obj.TryGetProperty(name, out var p)
           && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static int TryInt(JsonElement obj, params string[] path)
    {
        var cur = obj;
        for (var i = 0; i < path.Length; i++)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(path[i], out cur))
                return 0;
        }
        return cur.ValueKind == JsonValueKind.Number && cur.TryGetInt32(out var v) ? v : 0;
    }
}
