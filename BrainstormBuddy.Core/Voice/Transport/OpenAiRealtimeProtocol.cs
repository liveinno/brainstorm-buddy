using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BrainstormBuddy.Voice.Transport;

/// <summary>
/// OpenAI Realtime WebSocket API (<c>/v1/realtime?model=…</c>) и совместимые шлюзы,
/// включая Alibaba DashScope Qwen Omni Realtime (<c>/api-ws/v1/realtime?model=…</c>)
/// с произвольными realtime ID (<c>gpt-realtime-2.1-mini</c>,
/// <c>qwen3.8-omni-flash-realtime</c> и т.п.), а также xAI Grok Voice
/// через AIMLAPI-прокси (<c>x-ai/grok-voice-think-fast-2.0</c>, флаг <c>useGrokDialect</c>).
/// Обрабатываются и v1-, и GA-имена событий (<c>response.audio.delta</c> /
/// <c>response.output_audio.delta</c>).
/// </summary>
internal sealed class OpenAiRealtimeProtocol : IVoiceSessionProtocol
{
    private readonly VoiceProtocolContext _ctx;

    // Поля ниже мутируют из ДВУХ потоков: receive-цикл (HandleServerMessage)
    // и вызывающий поток (BuildInterruptMessages/BuildToolResultMessages/
    // BuildAudioAppendMessage через транспортные InterruptOutputAsync и пр.).
    // Скаляры — volatile (visibility), коллекции — ConcurrentDictionary:
    // HashSet/Dictionary без синхронизации на паре «поле зачищается в
    // interrupt-ветке ↔ пишется из дельты» ломались структурно.
    private volatile string? _activeOutputItemId;
    /// <summary>Response, которому принадлежит <see cref="_activeOutputItemId"/>:
    /// без этого аудио-дельта БЕЗ item_id по новому response продолжала бы
    /// копить байты на item прошлого ответа — truncate потом целился в чужой
    /// item с завышенным audio_end_ms (invalid_value).</summary>
    private volatile string? _activeOutputItemResponseId;
    private volatile string? _activeResponseId;
    /// <summary>Принятые PCM-байты по item_id текущего response — потолок для
    /// <c>conversation.item.truncate.audio_end_ms</c> (сервер отвергает end,
    /// больший реальной длины аудио item, ошибкой invalid_value).</summary>
    private readonly ConcurrentDictionary<string, long> _itemAudioBytes = new(StringComparer.Ordinal);
    /// <summary>Response, уже завершённые/отменённые: их поздние аудио-дельты
    /// (ещё в пути по сети после done/cancel) дропаем, чтобы отменённый ответ
    /// не воскресал в выходном буфере после локальной зачистки.</summary>
    private readonly ConcurrentDictionary<string, byte> _deadResponseIds = new(StringComparer.Ordinal);
    /// <summary>Response, для которых терминальное событие (response.done /
    /// response.cancelled) уже обработано: реплей done по прокси-шлюзу не должен
    /// повторно эмитить usage / дёргать состояние / стрелять отложенный
    /// response.create. НЕ путаем с <see cref="_deadResponseIds"/>: id туда
    /// попадает и от speech_started/cancel ДО терминального события, а первый
    /// настоящий done по такому response обработать всё равно нужно.</summary>
    private readonly ConcurrentDictionary<string, byte> _doneHandledResponseIds = new(StringComparer.Ordinal);
    /// <summary>Уже эмитнутые наверх секунды сессии: GetSessionSeconds()
    /// накопительные, а репорт — дельта (накопители суммируют).</summary>
    private double _usageEmittedSeconds;
    private volatile bool _followUpQueued;
    private volatile string? _queuedFollowUpHint;
    /// <summary>Подсказка последнего ОТПРАВЛЕННОГО нами <c>response.create</c>
    /// и флаг «create в пути»: нужны <see cref="HandleError"/>, чтобы create,
    /// отклонённый гонкой <c>conversation_already_has_active_response</c>,
    /// перевзвести на <c>response.done</c> активного ответа вместо баннера.
    /// Interrupt-ветки обнуляют пару — поздний отказ по уже отменённому ходу
    /// не воскрешает устаревший follow-up.</summary>
    private volatile string? _lastSentFollowUpHint;
    private volatile bool _createOutstanding;
    /// <summary>Обработанные call_id функциональных вызовов: прокси-шлюзы
    /// реплеят <c>function_call_arguments.done</c> — повторная эмиссия дала бы
    /// второй <c>function_call_output</c> на уже закрытый вызов
    /// (<c>unknown_call_id</c>). Размер ограничен: старые id вытесняются
    /// полной очисткой — промах дедупа на такой дистанции безобиден.</summary>
    private readonly ConcurrentDictionary<string, byte> _handledCallIds = new(StringComparer.Ordinal);
    private const int MaxTrackedCallIds = 256;

    /// <summary>xAI-диалект Realtime (Grok Voice): плоские <c>voice</c>/
    /// <c>turn_detection</c> в session + вложенный <c>audio.input/output.format</c>,
    /// tools в форме <c>{type:function, function:{…}}</c>. Включается резолвером
    /// для grok-моделей каталога AIMLAPI — шлюз отвергает OpenAI GA-форму.</summary>
    private readonly bool _useGrokDialect;

    public OpenAiRealtimeProtocol(VoiceProtocolContext context)
        : this(context, useGrokDialect: false)
    {
    }

    public OpenAiRealtimeProtocol(VoiceProtocolContext context, bool useGrokDialect)
    {
        _ctx = context;
        _useGrokDialect = useGrokDialect;
    }

    public int TargetInputSampleRateHz => 24000;

    private bool IsQwenSession =>
        (_ctx.Options.Model?.Contains("qwen", StringComparison.OrdinalIgnoreCase) ?? false)
        || ((_ctx.Options.BaseUrl ?? "").Contains("aliyuncs.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>Точный endpoint api.aimlapi.com для OpenAI-realtime моделей
    /// говорит GA-схемой: beta-поля <c>session.modalities</c>/<c>session.voice</c>/
    /// <c>session.turn_detection</c> отвергаются <c>unknown_parameter</c>, после
    /// двух ошибок коннект рвётся <c>1008 policy_violation</c>. Для этого хоста
    /// шлём вложенную <c>session.audio.input/output</c>-форму
    /// (калибровка .work/aimlapi-realtime). Проверка строго по хосту — подстрока
    /// «aimlapi.com» в чужом домене (aimlapi.com.evil, локальный путь) не должна
    /// переключать диалект. Grok-модели того же хоста идут
    /// <see cref="_useGrokDialect"/>-веткой (приоритет выше).</summary>
    private bool IsAimlapiSession => AimlapiVoiceCatalog.IsEndpoint(_ctx.Options.BaseUrl);

    /// <summary>Реплики юзера приходят от OpenAI-beta и xAI-диалектов
    /// (input_audio_transcription / автоматический updated+completed). GA-форма
    /// AIMLAPI (BuildGaSession) транскрипцию входа не включает → false, слова
    /// юзера зеркалит основной mic-STT контур.</summary>
    public bool EmitsInputTranscription => _useGrokDialect || !IsAimlapiSession;
    // ---------- connect ----------

    public Uri BuildConnectUri()
    {
        var o = _ctx.Options;
        var ub = VoiceWsUri.Create(o.BaseUrl);
        var path = ub.Path.TrimEnd('/');
        if (!path.EndsWith("/realtime", StringComparison.OrdinalIgnoreCase))
        {
            if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/api-ws/", StringComparison.OrdinalIgnoreCase))
            {
                // Путь уже «v1-подобный» или шлюз WS (Alibaba /api-ws/v1) — только realtime.
                path += "/realtime";
            }
            else
            {
                // Голый хост и любые прочие пути — стандартный маршрут /v1/realtime.
                path += "/v1/realtime";
            }
        }
        ub.Path = path;
        // На точном AIMLAPI-endpoint на провод уходит канонический ID каталога:
        // документированный алиас (grok-voice-latest, bare-форма) резолвится в
        // canonical, который шлюз объявляет в /v1/realtime/models. Ввод вне
        // каталога и кастомные хосты — без изменений.
        var model = o.Model;
        if (IsAimlapiSession)
            model = AimlapiVoiceCatalog.FindModel(model)?.Id ?? model;
        VoiceWsUri.SetQueryParam(ub, "model", model);
        return ub.Uri;
    }

    public IReadOnlyList<KeyValuePair<string, string>> BuildHeaders()
    {
        var o = _ctx.Options;
        var headers = new List<KeyValuePair<string, string>>(2);
        if (!string.IsNullOrEmpty(o.ApiKey))
            headers.Add(new("Authorization", $"Bearer {o.ApiKey}"));
        var ub = VoiceWsUri.Create(o.BaseUrl);
        // OpenAI-Beta — только «настоящим» beta-совместимым хостам: Alibaba его
        // не понимает, а AIMLAPI-шлюзу он не нужен (GA/xAI-маршруты документированы
        // без него; прокси игнорировал бы, но шлём строго по документации).
        if (!ub.Host.EndsWith(".aliyuncs.com", StringComparison.OrdinalIgnoreCase)
            && !IsAimlapiSession)
        {
            headers.Add(new("OpenAI-Beta", "realtime=v1"));
        }
        return headers;
    }

    public IReadOnlyList<string> BuildInitialMessages()
    {
        var session = _useGrokDialect ? BuildXaiSession()
            : IsAimlapiSession ? BuildGaSession() : new JsonObject
        {
            ["modalities"] = new JsonArray("text", "audio"),
            ["instructions"] = _ctx.Options.SystemInstructions ?? "",
            ["voice"] = string.IsNullOrWhiteSpace(_ctx.Options.VoiceName) ? "alloy" : _ctx.Options.VoiceName,
            ["input_audio_format"] = "pcm16",
            ["output_audio_format"] = "pcm16",
            ["input_audio_transcription"] = new JsonObject
            {
                ["model"] = IsQwenSession ? "gummy-realtime-v1" : "gpt-4o-mini-transcribe",
            },
            ["turn_detection"] = new JsonObject { ["type"] = "server_vad" },
        };
        // xAI-ветка уже вложила свои tools в BuildXaiSession (и у её схемы нет
        // tool_choice) — не затираем их OpenAI-плоской формой.
        var tools = _useGrokDialect ? new JsonArray() : SerializeTools();
        if (tools.Count > 0)
        {
            session["tools"] = tools;
            session["tool_choice"] = "auto";
        }
        var msg = new JsonObject
        {
            ["type"] = "session.update",
            ["session"] = session,
        };
        // Строгого ACK-гейтинга на session.update нет: после принятого кадра
        // AIMLAPI может прислать session.updated, но это не обязательный
        // повторный кадр; подтверждением работоспособности служат реальные
        // события сессии.
        return new[] { msg.ToJsonString() };
    }

    /// <summary>GA-форма <c>session.update</c> для AIMLAPI-прокси: вложенный
    /// <c>session.audio.input/output</c>. <c>input.transcription</c> НЕ шлём:
    /// шлюз принимает кадр, но падает <c>unsupported_transcription_model</c> на
    /// первом же аудио-чанке, отбрасывая весь update (включая instructions).</summary>
    private JsonObject BuildGaSession()
    {
        var session = new JsonObject
        {
            ["type"] = "realtime",
            ["instructions"] = _ctx.Options.SystemInstructions ?? "",
            ["audio"] = new JsonObject
            {
                ["input"] = new JsonObject
                {
                    ["format"] = new JsonObject
                    {
                        ["type"] = "audio/pcm",
                        ["rate"] = 24000,
                    },
                    ["turn_detection"] = new JsonObject
                    {
                        ["type"] = "server_vad",
                        ["silence_duration_ms"] = 500,
                    },
                },
                ["output"] = new JsonObject
                {
                    ["format"] = new JsonObject
                    {
                        ["type"] = "audio/pcm",
                        ["rate"] = 24000,
                    },
                    ["voice"] = string.IsNullOrWhiteSpace(_ctx.Options.VoiceName)
                        ? "marin"
                        : AimlapiVoiceCatalog.CanonicalizeVoice(_ctx.Options.Model, _ctx.Options.VoiceName),
                },
            },
        };
        var tools = SerializeTools();
        if (tools.Count > 0)
        {
            session["tools"] = tools;
            session["tool_choice"] = "auto";
        }
        return session;
    }

    /// <summary>xAI-форма <c>session.update</c> (Grok Voice,
    /// <c>docs.x.ai/voice-realtime.ws.json</c>): плоские <c>instructions</c>,
    /// <c>voice</c> и <c>turn_detection {type: server_vad}</c> в корне session +
    /// вложенный <c>audio.input/output.format {type: audio/pcm, rate: 24000}</c>.
    /// НЕЛЬЗЯ: OpenAI beta-поля (<c>modalities</c>, <c>input_audio_format</c>,
    /// <c>input_audio_transcription.model</c>) и GA-вложения
    /// (<c>session.type</c>, <c>audio.input.turn_detection</c>,
    /// <c>audio.output.voice</c>) — у xAI их нет в схеме, а AIMLAPI-прокси для
    /// этого семейства отвергает именно GA-форму. <c>tool_choice</c> в схеме
    /// отсутствует — не шлём; tools только xAI-вложенные
    /// (<c>{type:"function", function:{name,description,parameters}}</c>).
    /// Транскрипцию включать не нужно: сервер сам эмитит
    /// <c>conversation.item.input_audio_transcription.updated/completed</c>.</summary>
    private JsonObject BuildXaiSession()
    {
        var session = new JsonObject
        {
            ["instructions"] = _ctx.Options.SystemInstructions ?? "",
            // Канонический регистр голоса из каталога (документировано
            // case-insensitive — на провод уходит документированная форма);
            // дефолт семейства для standalone-тестов — "eve" (встроенный
            // голос из документации xAI); резолвер подставляет свой дефолт.
            ["voice"] = string.IsNullOrWhiteSpace(_ctx.Options.VoiceName)
                ? "eve"
                : AimlapiVoiceCatalog.CanonicalizeVoice(_ctx.Options.Model, _ctx.Options.VoiceName),
            ["turn_detection"] = new JsonObject
            {
                ["type"] = "server_vad",
            },
            ["audio"] = new JsonObject
            {
                ["input"] = new JsonObject
                {
                    ["format"] = new JsonObject
                    {
                        ["type"] = "audio/pcm",
                        ["rate"] = 24000,
                    },
                },
                ["output"] = new JsonObject
                {
                    ["format"] = new JsonObject
                    {
                        ["type"] = "audio/pcm",
                        ["rate"] = 24000,
                    },
                },
            },
        };
        var tools = SerializeXaiTools();
        if (tools.Count > 0)
            session["tools"] = tools;
        return session;
    }

    /// <summary>xAI-форма декларации функции: имя/схема вложены в
    /// <c>function</c>, а не размазаны по верхнему уровню как у OpenAI.</summary>
    private JsonArray SerializeXaiTools()
    {
        var arr = new JsonArray();
        var skipped = 0;
        foreach (var t in PrioritizedAimlapiTools())
        {
            if (IsAimlapiSession && arr.Count >= AimlapiMaxToolDeclarations)
            {
                skipped++;
                continue;
            }
            arr.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = t.ParametersJsonSchema.DeepClone(),
                },
            });
        }
        WarnIfToolsSkipped(skipped, arr.Count);
        return arr;
    }

    private JsonArray SerializeTools()
    {
        var arr = new JsonArray();
        var skipped = 0;
        foreach (var t in PrioritizedAimlapiTools())
        {
            if (IsAimlapiSession && arr.Count >= AimlapiMaxToolDeclarations)
            {
                skipped++;
                continue;
            }
            arr.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["parameters"] = t.ParametersJsonSchema.DeepClone(),
            });
        }
        WarnIfToolsSkipped(skipped, arr.Count);
        return arr;
    }

    /// <summary>Шлюз AIMLAPI отвергает session.update с &gt;32 tools
    /// (<c>[invalid_value] Invalid value for 'session.tools'</c> — подтверждено
    /// live-прогоном 2026-11-25: 32 принимает, 33+ отклоняет). Тот же потолок у
    /// Gemini Live (<see cref="GeminiLiveProtocol"/>); xAI-диалект режем так же.</summary>
    private const int AimlapiMaxToolDeclarations = VoiceToolPriority.AimlapiMaxToolDeclarations;

    /// <summary>Стабильная приоритизация перед срезом до 32: ключевые
    /// голосовые/хостовые инструменты гарантированно попадают в session.tools.
    /// Без AIMLAPI или в пределах лимита — исходный порядок.</summary>
    private IReadOnlyList<VoiceToolDeclaration> PrioritizedAimlapiTools()
    {
        var tools = _ctx.Options.Tools;
        if (!IsAimlapiSession)
            return tools;
        // Приоритеты — общие с GeminiLiveProtocol (VoiceToolPriority):
        // голос/окна/экран/browser_*/web_* удерживаются первыми.
        return VoiceToolPriority.Prioritized(tools, AimlapiMaxToolDeclarations);
    }

    /// <summary>Предупреждение в диагностику: часть tools урезана до лимита шлюза.
    /// PrioritizedAimlapiTools обрезает список до лимита до цикла — в цикл лишние
    /// не доходят, поэтому пропущенные считаем от исходного каталога.</summary>
    private void WarnIfToolsSkipped(int skipped, int declared)
    {
        if (IsAimlapiSession)
            skipped += _ctx.Options.Tools.Count - declared;
        if (skipped <= 0) return;
        _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Warning, "setup",
            $"AIMLAPI принимает до {AimlapiMaxToolDeclarations} tools — " +
            $"пропущено {skipped} объявлений (оставлено {declared})"));
    }

    // ---------- outgoing ----------

    public string? BuildAudioAppendMessage(ReadOnlyMemory<byte> pcm16MonoFrame, int sampleRate)
    {
        if (pcm16MonoFrame.IsEmpty) return null;
        var resampled = VoicePcm16.ResamplePcm16(pcm16MonoFrame.Span, sampleRate, TargetInputSampleRateHz);
        var payload = resampled ?? pcm16MonoFrame.ToArray();
        var msg = new JsonObject
        {
            ["type"] = "input_audio_buffer.append",
            ["audio"] = Convert.ToBase64String(payload),
        };
        return msg.ToJsonString();
    }

    /// <summary>
    /// Неинтераптное обновление контекста: system-сообщение в conversation,
    /// БЕЗ response.create — модель не начинает новый ответ.
    /// </summary>
    public string BuildContextUpdateMessage(string text)
    {
        var msg = new JsonObject
        {
            ["type"] = "conversation.item.create",
            ["item"] = new JsonObject
            {
                ["type"] = "message",
                ["role"] = "system",
                ["content"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "input_text",
                        ["text"] = text,
                    },
                },
            },
        };
        return msg.ToJsonString();
    }

    /// <summary>
    /// Явный текстовый ход пользователя: user-сообщение в conversation +
    /// response.create — без второго кадра Realtime на текст не отвечает
    /// (текст-вход только в conversation, триггер ответа отдельный).
    /// </summary>
    public IReadOnlyList<string> BuildUserTextTurnMessages(string text)
    {
        var item = new JsonObject
        {
            ["type"] = "conversation.item.create",
            ["item"] = new JsonObject
            {
                ["type"] = "message",
                ["role"] = "user",
                ["content"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "input_text",
                        ["text"] = text,
                    },
                },
            },
        };
        return new[] { item.ToJsonString(), BuildResponseCreate(null) };
    }

    /// <summary>
    /// Кадры прерывания вывода. <c>response.cancel</c> уходит ТОЛЬКО при живом
    /// response: сервер отвечает на cancel по завершённому ответу ошибкой
    /// <c>response_cancel_not_active</c> — типичная гонка «response.done уже
    /// пришёл, а локальный PCM-хвост ещё играет / пользователь нажал стоп».
    /// <c>conversation.item.truncate</c> допустим и после response.done —
    /// поэтому item_id живёт дольше response_id: barge-in во время локального
    /// доигрывания хвоста всё ещё обрезает аудио в conversation по факту
    /// проигранного (playedAudioMs), а не удаляет его целиком.
    /// Без активного response и без известного item — пустой список
    /// (транспорт ничего не шлёт, локальный клир буфера делает контроллер).
    /// </summary>
    public IReadOnlyList<string> BuildInterruptMessages(string reason, int playedAudioMs)
    {
        var list = new List<string>(2);
        var captionResponseId = _activeResponseId ?? _activeOutputItemResponseId;
        if (_activeResponseId != null)
        {
            list.Add(new JsonObject { ["type"] = "response.cancel" }.ToJsonString());
            _deadResponseIds.TryAdd(_activeResponseId, 0);
        }
        var itemId = _activeOutputItemId;
        if (captionResponseId != null || itemId != null)
            _ctx.EmitCaptionBoundary?.Invoke(new(captionResponseId, ItemId: captionResponseId == null ? itemId : null, Cancelled: true));
        if (!string.IsNullOrEmpty(itemId))
        {
            // audio_end_ms — «что реально доиграло у пользователя», но сервер
            // отвергает end выше принятой длины аудио item (invalid_value).
            // Локальный played-счётчик копится по сессии и может быть больше —
            // жмём к реально принятому по этому item числу байт. Байтов по item
            // ещё нет (interrupt до первой дельты) → end=0: иначе ушёл бы
            // кумулятивный playedAudioMs против нулевой длины item — та же
            // ошибка invalid_value.
            var endMs = Math.Max(0, playedAudioMs);
            var itemBytes = _itemAudioBytes.TryGetValue(itemId, out var known) ? known : 0L;
            var itemMs = (int)(itemBytes / (TargetInputSampleRateHz * 2.0 / 1000.0));
            endMs = Math.Min(endMs, itemMs);
            list.Add(new JsonObject
            {
                ["type"] = "conversation.item.truncate",
                ["item_id"] = itemId,
                ["content_index"] = 0,
                ["audio_end_ms"] = endMs,
            }.ToJsonString());
        }
        // Отложенный фоллоу-ап устарел вместе с прерванным ответом; след
        // отправленного create тоже — поздний отказ по нему не должен
        // перевзводить очередь.
        _followUpQueued = false;
        _queuedFollowUpHint = null;
        _lastSentFollowUpHint = null;
        _createOutstanding = false;
        _activeOutputItemId = null;
        _activeOutputItemResponseId = null;
        _activeResponseId = null;
        _itemAudioBytes.Clear();
        return list;
    }

    /// <summary>
    /// Результат инструмента: function_call_output + response.create.
    /// Неблокирующий результат, пришедший пока у сервера ЖИВОЙ ответ, НЕ
    /// форсирует новый сразу: follow-up ставится в очередь и уходит сразу
    /// после response.done, чтобы Omni плавно договорила текущую фразу.
    /// «Занято» здесь шире, чем <paramref name="isSpeaking"/>: ответ активен
    /// уже с <c>response.created</c> — окно Thinking/Listening до первой
    /// аудио-дельты взвешивал бы <c>conversation_already_has_active_response</c>
    /// ошибкой, и длинная делегация (скан памяти) попадала в него постоянно.
    /// Гонку «create отправлен до чужого <c>response.created</c>» локально
    /// не закрыть — её добирает <see cref="HandleError"/> перевзводом очереди.
    /// Отложенный финал фонового вызова (<see cref="VoiceToolCallResult.IsDeferredFollowUp"/>)
    /// НЕ может идти тем же кадром: серверный вызов уже закрыт мгновенным
    /// ack-ом, и повторный function_call_output по тому же call_id шлюз
    /// отклоняет <c>unknown_call_id</c>. Он доносится новым system-сообщением
    /// conversation (тот же кадр, что у обновления контекста), а речевой
    /// follow-up сохраняет NonBlocking-семантику очереди.
    /// </summary>
    public IReadOnlyList<string> BuildToolResultMessages(VoiceToolCallResult result, bool isSpeaking)
    {
        var list = new List<string>(2);
        if (result.IsDeferredFollowUp)
        {
            // Поздний итог ранее подтверждённого вызова: call_id на сервере
            // уже закрыт ack-ом — результат идёт новым элементом conversation,
            // который модель увидит в следующем ходе.
            list.Add(BuildContextUpdateMessage(BuildDeferredFollowUpText(result)));
        }
        else
        {
            list.Add(new JsonObject
            {
                ["type"] = "conversation.item.create",
                ["item"] = new JsonObject
                {
                    ["type"] = "function_call_output",
                    ["call_id"] = result.CallId,
                    ["output"] = result.Output.ToJsonString(),
                },
            }.ToJsonString());
        }

        // Живой ответ = response.created без done/cancel/speech_started.
        // Мёртвый _activeResponseId (dead-маркированный, но без терминального
        // события) занятостью не считаем — иначе очередь ждала бы done,
        // который для него уже не придёт.
        var liveResponse = _activeResponseId != null
            && !_deadResponseIds.ContainsKey(_activeResponseId);
        if (result.NonBlocking && (isSpeaking || liveResponse))
        {
            // Очередь на response.done — сохраняем последнюю подсказку.
            _followUpQueued = true;
            _queuedFollowUpHint = result.FollowUpSpeechHint;
            _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Debug, "tools",
                $"Отложенный ответ по '{result.ToolName}' в очереди до конца активного response"));
        }
        else
        {
            list.Add(BuildResponseCreate(result.FollowUpSpeechHint));
            // След попытки для HandleError: отказ активным response
            // перевзводит очередь с этой подсказкой вместо баннера.
            _lastSentFollowUpHint = result.FollowUpSpeechHint;
            _createOutstanding = true;
        }
        return list;
    }

    /// <summary>Текст позднего уведомления о завершении фонового вызова —
    /// та же компоновка, что у мини-хода локального каскада.</summary>
    private static string BuildDeferredFollowUpText(VoiceToolCallResult result)
    {
        var hint = string.IsNullOrWhiteSpace(result.FollowUpSpeechHint)
            ? "Сообщи пользователю результат кратко, одной-двумя фразами."
            : result.FollowUpSpeechHint;
        return $"[Фоновое поручение завершено: {result.ToolName}]\n"
            + result.Output.ToJsonString()
            + $"\nПодсказка для голосового ответа: {hint}";
    }

    private static string BuildResponseCreate(string? instructions)
    {
        var response = new JsonObject();
        if (!string.IsNullOrWhiteSpace(instructions))
            response["instructions"] = instructions;
        var msg = new JsonObject
        {
            ["type"] = "response.create",
            ["response"] = response,
        };
        return msg.ToJsonString();
    }

    // ---------- incoming ----------

    public void HandleServerMessage(string json)
    {
        // Транспорт уже умер по фатальной ошибке протокола (invalid_value и пр.) —
        // старый канал больше не принимает кадры: поздние события не вправе
        // шевелить состояние/аудио/субтитры закрытого контура.
        if (_ctx.GetState() == VoiceTransportState.Faulted) return;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;
        var type = root.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String
            ? typeProp.GetString() ?? ""
            : "";

        switch (type)
        {
            case "session.created":
                // session.created — только факт коннекта, НЕ доказательство, что
                // session.update принят: в xAI-диалекте Ready ставит session.updated.
                // На AIMLAPI спонтанный session.updated идёт тем же мгновением —
                // Ready по created там фактический (live-прогон: ready=true).
                if (!_useGrokDialect
                    && _ctx.GetState() is VoiceTransportState.Connecting or VoiceTransportState.Ready)
                {
                    _ctx.SetState(VoiceTransportState.Ready);
                }
                _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Info, "session",
                    $"Session {type}: {ExtractSessionId(root)}"));
                break;

            case "session.updated":
                // session.updated — сервер подтвердил принятие session.update:
                // единственное «evidence-grade» Ready-событие настройки сессии.
                // Пост-ACK гейтинга нет: AIMLAPI не шлёт повторный updated после
                // принятого update (калибровка .work/aimlapi-realtime/e2e-ga),
                // а отвергнутые поля приходят отдельными error-кадрами при живой
                // сессии — строгое ожидание ACK оставляло бы Connecting навсегда.
                if (_ctx.GetState() is VoiceTransportState.Connecting or VoiceTransportState.Ready)
                    _ctx.SetState(VoiceTransportState.Ready);
                _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Info, "session",
                    $"Session {type}: {ExtractSessionId(root)}"));
                break;

            case "input_audio_buffer.speech_started":
                // Серверная VAD-прерывалка: провайдер сам гасит текущий response
                // (interrupt_response по умолчанию), но его аудио-дельты ещё в
                // пути — помечаем response мёртвым сразу, чтобы поздние чанки
                // дропались, а не возобновляли звук после локального клира.
                // _activeResponseId НЕ чистим: на шлюзах без auto-cancel ручной
                // barge-in ещё должен суметь отправить response.cancel.
                if (_activeResponseId != null)
                    _deadResponseIds.TryAdd(_activeResponseId, 0);
                // Серверный VAD-прерыв уже обрезал аудио текущего item на стороне
                // провайдера (interrupt_response по умолчанию). Его поздние дельты
                // дропаются dead-меткой выше, но _itemAudioBytes хранит длину ДО
                // обрезки — следующий наш truncate с end больше новой длины item
                // это invalid_value. Зануляем потолок: пришедший вслед за этим
                // conversation.item.truncated восстановит точную границу
                // (см. обработчик ниже), а без него end=0 хотя бы не валится.
                if (_activeOutputItemId != null)
                    _itemAudioBytes[_activeOutputItemId] = 0;
                // Отложенный фоллоу-ап привязан к прерванному ответу — устарел.
                _followUpQueued = false;
                _queuedFollowUpHint = null;
                _lastSentFollowUpHint = null;
                _createOutstanding = false;
                _ctx.EmitCaptionBoundary?.Invoke(new(_activeResponseId ?? _activeOutputItemResponseId,
                    ItemId: _activeResponseId == null ? _activeOutputItemId : null, Cancelled: true));
                _ctx.EmitRemoteInterrupted();
                _ctx.SetState(VoiceTransportState.Listening);
                break;

            case "input_audio_buffer.speech_stopped":
                _ctx.SetState(VoiceTransportState.Thinking);
                break;

            case "conversation.item.input_audio_transcription.delta":
                EmitUserTranscript(root, isFinal: false);
                break;

            // xAI-шлюз шлёт «updated» вместо «delta» (кумулятивный текст) —
            // общий обработчик уже берёт transcript при отсутствии delta.
            case "conversation.item.input_audio_transcription.updated":
                EmitUserTranscript(root, isFinal: false);
                break;
            case "conversation.item.input_audio_transcription.completed":
                EmitUserTranscript(root, isFinal: true);
                break;

            case "response.created":
            {
                // id канонически вложен в response; часть OpenAI-совместимых
                // шлюзов кладёт его плоско (response_id).
                string? newResponseId = null;
                if (root.TryGetProperty("response", out var createdResp)
                    && createdResp.ValueKind == JsonValueKind.Object
                    && createdResp.TryGetProperty("id", out var createdId)
                    && createdId.ValueKind == JsonValueKind.String)
                {
                    newResponseId = createdId.GetString();
                }
                newResponseId ??= TryString(root, "response_id");

                // Дубликат/протухший created (повтор события по текущему
                // response или реплей уже завершённого на прокси-шлюзах)
                // трекинг НЕ сбрасывает: иначе живой response dead-маркируется,
                // его аудио и субтитры дропаются, а interrupt не шлёт
                // response.cancel — ответ ещё идёт на сервере, но становится
                // «неканселляемым зомби». Потеря _itemAudioBytes снимала бы и
                // потолок truncate.audio_end_ms → invalid_value в баннер.
                if (newResponseId != null
                    && (newResponseId == _activeResponseId
                        || _deadResponseIds.ContainsKey(newResponseId)))
                {
                    break;
                }

                // Новый response делает item_id прошлого ответа протухшим
                // для truncate — чистим сразу, а не ждём output_item.added.
                _activeOutputItemId = null;
                _activeOutputItemResponseId = null;
                _itemAudioBytes.Clear();
                // Прошлый ещё не завершённый response провайдер уже не договорит
                // — его поздние дельты тоже дропаем.
                if (_activeResponseId != null)
                    _deadResponseIds.TryAdd(_activeResponseId, 0);
                _activeResponseId = newResponseId;
                if (_ctx.GetState() is VoiceTransportState.Ready or VoiceTransportState.Listening
                    or VoiceTransportState.Thinking)
                {
                    _ctx.SetState(VoiceTransportState.Thinking);
                }
                break;
            }

            case "response.output_item.added":
                var addedResponseId = TryString(root, "response_id");
                // Поздний added по уже завершённому/отменённому response — не
                // воскрешаем его id. Added ЧУЖОГО response (гонка «done старого
                // против created нового») не смещает прицел cancel/truncate
                // с живого ответа.
                var activeIsDead = _activeResponseId != null
                    && _deadResponseIds.ContainsKey(_activeResponseId);
                var addedIsCurrent = addedResponseId != null
                    && !_deadResponseIds.ContainsKey(addedResponseId)
                    && (_activeResponseId == null || _activeResponseId == addedResponseId || activeIsDead);
                if (addedIsCurrent)
                    _activeResponseId = addedResponseId;
                if ((addedIsCurrent || addedResponseId == null)
                    && root.TryGetProperty("item", out var item)
                    && item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("type", out var itemType)
                    && itemType.GetString() == "message"
                    && item.TryGetProperty("id", out var idProp))
                {
                    _activeOutputItemId = idProp.GetString();
                    // Хозяин item — response, который его породил; без id в added
                    // привязываем к текущему прицелу (может быть null — тогда
                    // владелец неизвестен и удержание не ограничиваем).
                    _activeOutputItemResponseId = addedResponseId ?? _activeResponseId;
                }
                break;

            case "conversation.item.truncated":
            {
                // Сервер подтвердил фактическую обрезку аудио item и сообщает
                // его РЕАЛЬНУЮ длину (audio_end_ms): и у нашего клиентского
                // truncate, и у серверного VAD-прерыва. Переписываем байтовый
                // потолок авторитетным значением — _itemAudioBytes до этого
                // считались по принятым дельтам и после серверной обрезки
                // завышали длину → следующий truncate валился invalid_value.
                var truncatedItemId = TryString(root, "item_id");
                if (!string.IsNullOrEmpty(truncatedItemId))
                {
                    var endMs = TryInt(root, "audio_end_ms");
                    var limitBytes = (long)Math.Max(0, endMs) * (long)(TargetInputSampleRateHz * 2.0 / 1000.0);
                    _itemAudioBytes[truncatedItemId] = limitBytes;
                    _ctx.EmitCaptionBoundary?.Invoke(new(null, ItemId: truncatedItemId, Cancelled: true));
                }
                _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Debug, "session",
                    $"Server truncated audio item {truncatedItemId ?? "?"} at {TryInt(root, "audio_end_ms")} ms"));
                break;
            }

            case "response.audio.delta":
            case "response.output_audio.delta":
                HandleAudioDelta(root);
                break;

            case "response.audio_transcript.delta":
            case "response.output_audio_transcript.delta":
                EmitAssistantTranscript(root, isDelta: true);
                break;
            case "response.audio_transcript.done":
            case "response.output_audio_transcript.done":
                EmitAssistantTranscript(root, isDelta: false);
                break;

            case "response.function_call_arguments.done":
                HandleFunctionCallDone(root);
                break;

            case "response.done":
            // Неофициальный терминальный тип части OpenAI-совместимых шлюзов
            // (официальный done несёт status=cancelled) — та же разборка.
            case "response.cancelled":
                HandleResponseDone(root);
                break;

            case "aimlapi.warning":
            {
                // AIMLAPI-шлюз: предупреждения, не рвущие сессию
                // (idle_timeout_soon, max_duration_soon, insufficient_quota),
                // приходят отдельным типом — это НЕ error-event и не повод
                // для баннера: Warning + code + сырое тело в диагностику.
                var warning = root.TryGetProperty("warning", out var w)
                    && w.ValueKind == JsonValueKind.Object ? w : root;
                var code = TryString(warning, "code") ?? "aimlapi.warning";
                var message = TryString(warning, "message") ?? code;
                _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(VoiceDiagnosticSeverity.Warning,
                    "server", $"[{code}] {message}", RawServerBody: root.GetRawText()));
                break;
            }

            case "error":
                HandleError(root);
                break;
        }
    }

    private static string ExtractSessionId(JsonElement root)
    {
        if (root.TryGetProperty("session", out var session)
            && session.ValueKind == JsonValueKind.Object
            && session.TryGetProperty("id", out var id))
        {
            return id.GetString() ?? "";
        }
        return "";
    }

    private void EmitUserTranscript(JsonElement root, bool isFinal)
    {
        var text = (isFinal
                ? TryString(root, "transcript") ?? TryString(root, "delta")
                : TryString(root, "delta") ?? TryString(root, "transcript"))
            ?? "";
        if (text.Length == 0) return;
        // TurnId = item_id: финал input_audio_transcription.completed шлётся
        // ровно один раз на item, а дедуп контроллера по TurnId строже текстового
        // окна — повторный финал того же item (реплей кадра) не сможет второй
        // раз съесть команду/реплику, легальный повтор фразы в новом item
        // получает новый id и проходит.
        var evt = new VoiceTranscriptEvent(VoiceTurnRole.User, text, isFinal,
            TurnId: TryString(root, "item_id"));
        if (isFinal) _ctx.EmitTranscriptCompleted(evt);
        else _ctx.EmitTranscriptDelta(evt);
    }

    private void EmitAssistantTranscript(JsonElement root, bool isDelta)
    {
        // Поздние субтитры уже отменённого/завершённого response дропаем вместе
        // с его аудио — «зомби-текст» остановленной фразы в подписи не нужен.
        var transcriptResponseId = TryString(root, "response_id") ?? _activeResponseId;
        if (transcriptResponseId != null && _deadResponseIds.ContainsKey(transcriptResponseId)) return;
        var text = (isDelta
                ? TryString(root, "delta") ?? TryString(root, "transcript")
                : TryString(root, "transcript") ?? TryString(root, "delta"))
            ?? "";
        if (text.Length == 0) return;
        var itemId = TryString(root, "item_id");
        var captionItemId = itemId ?? _activeOutputItemId;
        var evt = new VoiceTranscriptEvent(VoiceTurnRole.Assistant, text, !isDelta, TurnId: itemId)
        {
            // Keep the existing subtitle/journal TurnId; the PCM metadata can also match a fallback item ID.
            AudioTranscript = new(transcriptResponseId ?? _activeOutputItemResponseId, TryString(root, "event_id"),
                IsSnapshot: !isDelta || !root.TryGetProperty("delta", out _), ItemId: captionItemId),
        };
        if (isDelta) _ctx.EmitTranscriptDelta(evt);
        else _ctx.EmitTranscriptCompleted(evt);
    }

    private void HandleAudioDelta(JsonElement root)
    {
        // Поздние чанки уже завершённого/отменённого response дропаем до
        // base64-декода: после barge-in сервер успевает прислать ещё аудио,
        // а локальный буфер уже зачищен — отыгрывать «призрака» нельзя.
        var responseId = TryString(root, "response_id");
        if (responseId != null && _deadResponseIds.ContainsKey(responseId)) return;
        // Живой response без response.created (некоторые шлюзы его не шлют):
        // adopt, только если прицел не стоит на другом ЖИВОМ ответе.
        if (responseId != null
            && (_activeResponseId == null
                || _activeResponseId == responseId
                || _deadResponseIds.ContainsKey(_activeResponseId)))
        {
            _activeResponseId = responseId;
        }
        var b64 = TryString(root, "delta") ?? TryString(root, "audio");
        if (string.IsNullOrEmpty(b64)) return;
        byte[] pcm;
        try { pcm = Convert.FromBase64String(b64); }
        catch (FormatException) { return; }
        _ctx.SetState(VoiceTransportState.Speaking);
        // Учёт длины аудио item для потолка truncate.audio_end_ms.
        // Item из дельты принадлежит её response: если прицел truncate стоит на
        // item ДРУГОГО (протухшего) response — перенацеливаемся, иначе truncate
        // ушёл бы по чужому item с завышенным audio_end_ms (invalid_value).
        // Байтовые потолки старых items заодно бесполезны — чистим словарь.
        var deltaItemId = TryString(root, "item_id");
        if (responseId != null && _activeOutputItemResponseId != null
            && _activeOutputItemResponseId != responseId)
        {
            _activeOutputItemId = null;
            _activeOutputItemResponseId = null;
            _itemAudioBytes.Clear();
        }
        var audioItemId = deltaItemId ?? _activeOutputItemId;
        if (audioItemId != null)
        {
            if (_activeOutputItemId == null)
            {
                // output_item.added не пришёл — item берём из самой дельты
                // (иначе truncate отправить вообще не по чему) и запоминаем,
                // какому response он принадлежит.
                _activeOutputItemId = audioItemId;
                _activeOutputItemResponseId = responseId ?? _activeResponseId;
            }
            _itemAudioBytes.AddOrUpdate(audioItemId, pcm.Length, (_, prev) => prev + pcm.Length);
        }
        var chunk = new VoiceAudioOutputChunk(
            pcm,
            24000,
            VoicePcm16.ComputeRms(pcm),
            responseId ?? _activeResponseId,
            deltaItemId)
        {
            CaptionResponseId = responseId ?? _activeOutputItemResponseId ?? _activeResponseId,
            CaptionItemId = audioItemId,
        };
        _ctx.EmitAudio(chunk);
    }

    private void HandleFunctionCallDone(JsonElement root)
    {
        // Поздний вызов уже прерванного/завершённого response не исполняем:
        // модель успела сформировать аргументы до cancel — это мусор хода,
        // который пользователь только что остановил.
        var callResponseId = TryString(root, "response_id");
        if (callResponseId != null && _deadResponseIds.ContainsKey(callResponseId)) return;
        var callId = TryString(root, "call_id") ?? "";
        // Реплей done по тому же call_id (прокси дублирует события истории):
        // повторная эмиссия дала бы второй function_call_output на уже
        // закрытый вызов — unknown_call_id-баннер ни по чему.
        if (callId.Length > 0)
        {
            if (_handledCallIds.Count >= MaxTrackedCallIds)
                _handledCallIds.Clear();
            if (!_handledCallIds.TryAdd(callId, 0))
                return;
        }
        var name = TryString(root, "name") ?? "";
        var argsText = TryString(root, "arguments");
        JsonElement arguments;
        if (!string.IsNullOrWhiteSpace(argsText))
        {
            try
            {
                using var argsDoc = JsonDocument.Parse(argsText);
                arguments = argsDoc.RootElement.Clone();
            }
            catch (JsonException)
            {
                arguments = JsonSerializer.SerializeToElement(new { error = "malformed_arguments", raw = argsText });
            }
        }
        else
        {
            arguments = JsonSerializer.SerializeToElement(new JsonObject());
        }
        _ctx.EmitToolCall(new VoiceToolCallRequest(callId, name, arguments, callResponseId));
    }

    private void HandleResponseDone(JsonElement root)
    {
        string? doneId = null;
        var usage = default(JsonElement);
        var hasUsage = false;
        if (root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object)
        {
            hasUsage = response.TryGetProperty("usage", out usage) && usage.ValueKind == JsonValueKind.Object;
            // Завершённый response — «мёртв»: поздние аудио-дельты по нему дропаем.
            if (response.TryGetProperty("id", out var doneIdProp)
                && doneIdProp.ValueKind == JsonValueKind.String)
            {
                doneId = doneIdProp.GetString();
            }
        }
        // Плоский response_id: OpenAI-совместимые шлюзы кладут id рядом с type.
        // Без этого doneId=null → doneTargetsActive истинно → протухший done
        // стирал бы НОВЫЙ живой response (неканселляемость + зряшный
        // отложенный response.create = conversation_already_has_active_response).
        doneId ??= TryString(root, "response_id");
        if (doneId != null)
            _deadResponseIds.TryAdd(doneId, 0);

        // Терминальные эффекты — только когда done относится к ТЕКУЩЕМУ
        // response (или активного вообще нет). Поздний done уже отменённого
        // response может прийти после response.created следующего: трогать
        // _activeResponseId/состояние/очередь нельзя — иначе новый ответ
        // становится неканселляемым, Speaking сбрасывается раньше времени,
        // а отложенный follow-up стреляет лишним response.create
        // (conversation_already_has_active_response). Usage при этом тоже не
        // эмитим: репорт был бы привязан ко времени НОВОГО ответа и пугал бы
        // учёт. Реплей/дубликат done по тому же response тоже пропускаем —
        // иначе usage задваивается.
        var cancelled = TryString(root, "type") == "response.cancelled"
            || (response.ValueKind == JsonValueKind.Object && TryString(response, "status") is ("cancelled" or "failed"));
        if (doneId != null || _activeResponseId != null || _activeOutputItemId != null || cancelled)
            _ctx.EmitCaptionBoundary?.Invoke(new(doneId ?? _activeResponseId ?? _activeOutputItemResponseId,
                ItemId: doneId == null && _activeResponseId == null ? _activeOutputItemId : null, Cancelled: cancelled));

        var doneTargetsActive = doneId == null
            || _activeResponseId == null
            || _activeResponseId == doneId
            || _deadResponseIds.ContainsKey(_activeResponseId);
        if (!doneTargetsActive
            || (doneId != null && !_doneHandledResponseIds.TryAdd(doneId, 0)))
            return;

        if (hasUsage)
            EmitUsage(usage);
        // НЕ переустанавливаем _activeResponseId из done.id: терминальное
        // событие всегда несёт id и воскрешало бы «активный» response после
        // нашего же cancel — а cancel по нему вернёт response_cancel_not_active.
        _activeResponseId = null;
        // _activeOutputItemId сохраняем: локальный PCM-хвост может доигрывать
        // после done, и поздний interrupt должен ещё суметь truncate.

        if (_ctx.GetState() is VoiceTransportState.Speaking or VoiceTransportState.Thinking)
            _ctx.SetState(VoiceTransportState.Listening);

        // Отложенный non-blocking follow-up: Omni договорила фразу — запускаем ответ.
        if (_followUpQueued)
        {
            var hint = _queuedFollowUpHint;
            _followUpQueued = false;
            _queuedFollowUpHint = null;
            // След попытки: HandleError по отказу активным response
            // перевзводит очередь с этой же подсказкой.
            _lastSentFollowUpHint = hint;
            _createOutstanding = true;
            _ctx.EnqueueSend(BuildResponseCreate(hint));
        }
    }

    private void EmitUsage(JsonElement usage)
    {
        var inputAudio = TryInt(usage, "input_audio_tokens", "input_token_details.audio_tokens");
        var outputAudio = TryInt(usage, "output_audio_tokens", "output_token_details.audio_tokens");
        var inputText = TryInt(usage, "input_text_tokens", "input_token_details.text_tokens");
        var outputText = TryInt(usage, "output_text_tokens", "output_token_details.text_tokens");
        // Кэшированный вход тарифицируется по своей ставке — парсим отдельно
        // (OpenAI GA: input_token_details.cached_tokens; живой лог AIMLAPI
        // подтверждает поле на gpt-realtime-2.1).
        var inputCached = TryInt(usage, "input_cached_tokens", "input_token_details.cached_tokens");
        if (inputAudio == 0 && outputAudio == 0 && inputText == 0 && outputText == 0)
        {
            inputText = TryInt(usage, "input_tokens");
            outputText = TryInt(usage, "output_tokens");
        }
        // Часы сессии накопительные — на провод только приращение, иначе
        // суммирующие накопители задваивают поминутный расход.
        var seconds = _ctx.GetSessionSeconds();
        var deltaSeconds = Math.Max(0, seconds - _usageEmittedSeconds);
        _usageEmittedSeconds = seconds;
        _ctx.EmitUsage(new VoiceUsageReport(
            inputText, outputText, inputAudio, outputAudio,
            deltaSeconds, true, inputCached));
    }

    private void HandleError(JsonElement root)
    {
        var message = root.GetRawText();
        string? code = null;
        if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
        {
            var msg = TryString(err, "message");
            code = TryString(err, "code") ?? TryString(err, "type");
            message = code != null ? $"[{code}] {msg}" : msg ?? message;
        }
        // conversation_already_has_active_response — гонка «наш create
        // отправлен до чужого response.created» (локальное окно занятости
        // не закрывает сетевой порядок). Это НЕ пользовательская ошибка:
        // если create в пути наш — перевзводим follow-up на done ответа,
        // который и занял сервер; interrupt-ветки уже обнулили след —
        // тогда просто Warning без очереди.
        var activeResponseCollision =
            (code != null
                && code.IndexOf("active_response", StringComparison.OrdinalIgnoreCase) >= 0)
            || message.Contains("already has an active response", StringComparison.OrdinalIgnoreCase);
        if (activeResponseCollision && _createOutstanding)
        {
            _createOutstanding = false;
            _followUpQueued = true;
            _queuedFollowUpHint ??= _lastSentFollowUpHint;
        }
        // response_cancel_not_active — штатное следствие гонки «наш cancel
        // против уже завершённого response» (done пришёл по сети раньше,
        // чем cancel дошёл до сервера). Желаемое состояние достигнуто:
        // это не пользовательская ошибка, оставляем в логах как Debug. Код
        // ловим и в error.code, и в message: совместимые шлюзы присылают его
        // без отдельного code/type — иначе та же гонка шла бы Error-баннером.
        // unknown_call_id — та же порода ожидаемой гонки, но для вызовов:
        // barge-in/отмена хода сносит на сервере pending function call
        // раньше, чем наш function_call_output до него доходит. Сам кадр
        // у нас больше не продуцируется (dedup _handledCallIds + deferred
        // идёт system-сообщением), поэтому пришедший отказ — провайдерская
        // гонка, не ложный баннер: Warning.
        var benignCancelNotActive = string.Equals(code, "response_cancel_not_active", StringComparison.Ordinal)
            || message.Contains("response_cancel_not_active", StringComparison.OrdinalIgnoreCase);
        var severity = benignCancelNotActive
            ? VoiceDiagnosticSeverity.Debug
            : activeResponseCollision
                || string.Equals(code, "unknown_call_id", StringComparison.Ordinal)
                || message.Contains("unknown_call_id", StringComparison.OrdinalIgnoreCase)
                ? VoiceDiagnosticSeverity.Warning
                : VoiceDiagnosticSeverity.Error;
        _ctx.EmitDiagnostic(new VoiceDiagnosticEvent(severity, "server",
            message, RawServerBody: root.GetRawText()));

        // Любая оставшаяся server-ошибка уровня Error — фатальна для контура:
        // это отказ на нашем кадре (invalid_value на truncate/session.update/
        // append и пр.), то есть провод и клиент разъехались по состоянию и
        // дальнейшим событиям/ответам доверять уже нельзя. Диагностика ушла
        // первой — LastDiagnosticMessage успел получить текст для баннера.
        if (severity == VoiceDiagnosticSeverity.Error)
            _ctx.ReportFatalProtocolError?.Invoke(message);
    }

    private static string? TryString(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object
           && obj.TryGetProperty(name, out var p)
           && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    /// <summary>Первый непустой числовой путь (плоский или вложенный через точку).</summary>
    private static int TryInt(JsonElement obj, params string[] paths)
    {
        foreach (var path in paths)
        {
            var cur = obj;
            var found = true;
            foreach (var part in path.Split('.'))
            {
                if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(part, out cur))
                {
                    found = false;
                    break;
                }
            }
            if (found && cur.ValueKind == JsonValueKind.Number && cur.TryGetInt32(out var v))
                return v;
        }
        return 0;
    }
}
