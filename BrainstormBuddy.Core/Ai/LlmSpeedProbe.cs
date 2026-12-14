using BrainstormBuddy.Config;

namespace BrainstormBuddy.Ai;

/// <summary>
/// Результат скрытого бенчмарка скорости LLM (кнопка «Замерить скорость»).
/// Две скорости различаем честно: <see cref="OutputTokensPerSecond"/> — токены
/// генерации на ВСЁ время запроса (сеть + очередь + генерация, эталон сравнения
/// провайдеров); <see cref="GenerationTokensPerSecond"/> — только между первым
/// и последним токеном SSE-дельты (чистая скорость декодирования; null, если
/// ответ пришёл буфером и моменты дельт не видны). Токены — только реальный
/// usage провайдера (<see cref="UsageReported"/>); без него скорости не считаем
/// и не выдумываем.
/// </summary>
public sealed record LlmSpeedResult
{
    /// <summary>Замер завершился ответом модели (даже пустым текстом).</summary>
    public bool Ok { get; init; }
    /// <summary>Безопасная причина неудачи/особенности для UI (без ключей и тел).</summary>
    public string? Note { get; init; }

    public int PromptTokens { get; init; }
    public int CompletionTokens { get; init; }
    public int TotalTokens { get; init; }
    /// <summary>Провайдер прислал блок usage (буферный ответ или usage-чанк SSE).</summary>
    public bool UsageReported { get; init; }

    /// <summary>Полное время POST → последний байт ответа, сек.</summary>
    public double ElapsedSeconds { get; init; }
    /// <summary>Первый контентный токен SSE (time-to-first-token), сек; null — не стрим.</summary>
    public double? FirstDeltaSeconds { get; init; }
    /// <summary>Окно генерации [первый → последний токен], сек; null — не стрим/одна дельта.</summary>
    public double? GenerationSeconds { get; init; }

    /// <summary>Ответ пришёл потоком (stream=true принят / SSE-дельты видны).</summary>
    public bool Streamed { get; init; }
    /// <summary>Дельт content в потоке (0 при буферном ответе).</summary>
    public int DeltaCount { get; init; }
    /// <summary>Длина собранного текста ответа (диагностика, на экран не идёт).</summary>
    public int ContentChars { get; init; }
    /// <summary>finish_reason последнего choice (stop/length/…).</summary>
    public string? FinishReason { get; init; }

    /// <summary>Ответа в content нет, но usage съеден размышлениями
    /// (reasoning_content/reasoning): скорости ниже посчитаны по ВСЕМУ выводу
    /// включая скрытый CoT — «скоростью видимой генерации» их не называем.</summary>
    public bool ReasoningOnly { get; init; }

    /// <summary>completion_tokens / ElapsedSeconds. null — usage не сообщён.</summary>
    public double? OutputTokensPerSecond { get; init; }
    /// <summary>completion_tokens / GenerationSeconds. null — не стрим или usage не сообщён.</summary>
    public double? GenerationTokensPerSecond { get; init; }
}

/// <summary>
/// Скрытый детерминированный бенчмарк скорости генерации: один запрос
/// «system+user» на выбранную модель с фиксированным синтетическим текстом
/// (~1500 символов, генерится кодом — без данных юзера и истории чата).
/// Замер НЕ проходит через AskAsync: токены не попадают в TokenLedger, журнал
/// обмена и историю встреч не засоряются. Реализация внутри OpenAiClient —
/// тот же HttpClient/_sessionId/профиль, что у боевых запросов.
/// </summary>
public static class LlmSpeedProbe
{
    /// <summary>Кэп ответа: хватает на абзац итога, не жжёт лишнего.</summary>
    internal const int BenchmarkMaxTokens = 640;
    /// <summary>Дедлайн замера (медленные шлюзы не висят кнопку вечно).</summary>
    internal static readonly TimeSpan BenchmarkTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Детерминированный корпус ~1500 символов: нумерованные факты про
    /// вымышленный город «Меридиан». Повторяемость → сопоставимые замеры.
    /// </summary>
    public static string BuildBenchmarkText()
    {
        var sb = new System.Text.StringBuilder(1600);
        sb.Append("Отчёт наблюдателя о городе Меридиан. ");
        for (var i = 1; sb.Length < 1500; i++)
        {
            sb.Append($"Факт {i}: район {i % 7 + 1} насчитывает {1200 + i * 37} жителей, ");
            sb.Append($"зелёных зон — {3 + i % 5}, маршрутов транспорта — {2 + i % 4}. ");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Скрытый бенчмарк по ТЕКУЩИМ настройкам клиента (модель/ключ/BaseUrl —
    /// те же, что у AskAsync; reasoning-поля — как в боевом запросе). Просит
    /// стрим (для генерационной скорости и TTFT), но корректно принимает и
    /// буферный JSON-ответ: тогда считается только общая скорость.
    /// </summary>
    public static async Task<LlmSpeedResult> MeasureAsync(
        ApiConfig api, Func<HttpClient> http, string sessionId, CancellationToken ct)
    {
        var profile = LlmProviderRegistry.Resolve(api);
        var isResponses = profile.Protocol == ResponsesProtocol.Protocol;
        if ((profile.Protocol != "openai-chat" && !isResponses) || string.IsNullOrEmpty(profile.ChatPath))
            return Fail(UiText.Tr($"замер доступен только протоколам openai-chat/openai-responses (сейчас {profile.Protocol})", $"benchmark supports only openai-chat/openai-responses protocols (current: {profile.Protocol})"));
        var model = NormalizeModelId(api.ChatModel);
        if (model.Length == 0)
            return Fail(UiText.Tr("модель не указана — впишите ID модели", "chat model not set"));
        var baseUrl = string.IsNullOrWhiteSpace(api.BaseUrl) ? profile.BaseUrl : api.BaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
            return Fail(UiText.Tr("BaseUrl пуст", "base url empty"));
        var url = baseUrl.TrimEnd('/') + "/" + profile.ChatPath.TrimStart('/');

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(BenchmarkTimeout);
        var rct = cts.Token;

        var effort = api.ReasoningEffortOverride ?? profile.ReasoningEffort;
        var modelLower = model.ToLowerInvariant();
        string body;
        if (isResponses)
        {
            // Существующий переносимый протокол: sampling-параметры Responses
            // бэкенд отвергает, лимит вывода шлём только принимающим его API,
            // stream — всегда (бенчмарку нужны моменты дельт; Codex-бэкенд и так
            // требует поток).
            var cap = ResponsesProtocol.AcceptsOutputCaps(baseUrl) ? BenchmarkMaxTokens : (int?)null;
            body = ResponsesProtocol.BuildRequest(model,
                "Ты составляешь краткие итоги. Отвечай по делу, без вступлений.",
                "Ниже отчёт с фактами. Кратко перескажи его в 4–6 предложениях и заверши фразой «ИТОГ ГОТОВ».\n\n" + BuildBenchmarkText(),
                null, effort, stream: true, cap);
        }
        else
        {
            var req = new Dictionary<string, object>
            {
                ["model"] = model,
                ["messages"] = new object[]
                {
                    new { role = "system", content = "Ты составляешь краткие итоги. Отвечай по делу, без вступлений." },
                    new { role = "user", content =
                        "Ниже отчёт с фактами. Кратко перескажи его в 4–6 предложениях и заверши фразой «ИТОГ ГОТОВ».\n\n" + BuildBenchmarkText() },
                },
                ["temperature"] = 0.0,
                ["max_tokens"] = BenchmarkMaxTokens,
                ["stream"] = true,
                ["stream_options"] = new { include_usage = true },
            };
            // Те же reasoning-поля, что у боевого запроса: замер показывает
            // реальную скорость конфигурации, а не «лабораторную».
            OpenAiClient.ApplyChatEffort(req, profile, modelLower, effort);
            body = System.Text.Json.JsonSerializer.Serialize(req, JsonOpts);
        }

        var httpClient = http();
        LlmRequestHeaders.Apply(httpClient, api, sessionId);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        HttpResponseMessage response;
        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };
            response = await httpClient.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, rct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Только категория ошибки — Exception.Message может тащить URL с
            // query-кредами и текст прокси; в UI/лог это не отдаём.
            return Fail(ex is OperationCanceledException
                ? UiText.Tr($"таймаут {(int)BenchmarkTimeout.TotalSeconds}с", $"timeout {(int)BenchmarkTimeout.TotalSeconds}s")
                : $"network: {ex.GetType().Name}");
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                // Только код — тело ошибки может содержать текст провайдера с
                // URL/деталями запроса; в UI отдаём статус, не сырое тело.
                return Fail($"HTTP {(int)response.StatusCode}");
            }
            // Ответ может быть SSE или буферным JSON — различать умеем оба.
            var ctHeader = response.Content.Headers.ContentType?.MediaType;
            var isSse = ctHeader != null &&
                ctHeader.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase);
            if (isSse)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(rct).ConfigureAwait(false);
                return await FinishSseAsync(new StreamReader(stream, System.Text.Encoding.UTF8),
                    profile, isResponses, sw, rct).ConfigureAwait(false);
            }
            // Шлюз мог отдать SSE без Content-Type — узнаём по первым байтам.
            var (sse, reader) = await OpenReaderWithSniffAsync(response, rct).ConfigureAwait(false);
            using (reader)
            {
                if (sse)
                    return await FinishSseAsync(reader, profile, isResponses, sw, rct).ConfigureAwait(false);
                var text = await reader.ReadToEndAsync(rct).ConfigureAwait(false);
                return isResponses ? FinishResponsesBuffered(text, sw) : FinishBuffered(text, profile, sw);
            }
        }
    }

    /// <summary>Читает SSE: chat-протокол — через ChatCompletionSse,
    /// Responses — через ResponsesProtocol.StreamParser (дельты тем же
    /// таймингом [первый → последний], что у chat-дельт).</summary>
    private static async Task<LlmSpeedResult> FinishSseAsync(
        TextReader reader, LlmProviderProfile profile, bool isResponses,
        System.Diagnostics.Stopwatch sw, CancellationToken ct)
    {
        if (isResponses)
        {
            var t0 = sw.Elapsed.TotalSeconds;
            double? first = null, last = null;
            var parser = await ResponsesProtocol.ReadSseAsync(reader, _ =>
            {
                var t = sw.Elapsed.TotalSeconds - t0;
                first ??= t; last = t;
            }, ct).ConfigureAwait(false);
            sw.Stop();
            var genSec = first is double f && last is double l && l > f ? (double?)(l - f) : null;
            var content = parser.ResolveContent();
            var usage = parser.PromptTokens > 0 || parser.CompletionTokens > 0 || parser.TotalTokens > 0;
            if (!string.IsNullOrEmpty(parser.Error))
                return new LlmSpeedResult { Ok = false, Note = UiText.Tr("ошибка провайдера в потоке", "provider stream error") };
            return new LlmSpeedResult
            {
                Ok = true,
                Streamed = true,
                PromptTokens = parser.PromptTokens,
                CompletionTokens = parser.CompletionTokens,
                TotalTokens = parser.TotalTokens,
                UsageReported = usage,
                ElapsedSeconds = sw.Elapsed.TotalSeconds,
                FirstDeltaSeconds = first is double fd ? t0 + fd : null,
                GenerationSeconds = genSec,
                DeltaCount = parser.DeltaCount,
                ContentChars = content.Length,
                FinishReason = parser.FinishReason,
                ReasoningOnly = false,
                OutputTokensPerSecond = usage && parser.CompletionTokens > 0
                    ? parser.CompletionTokens / sw.Elapsed.TotalSeconds : null,
                GenerationTokensPerSecond = usage && parser.CompletionTokens > 0 && genSec > 0
                    ? parser.CompletionTokens / genSec.Value : null,
                Note = !parser.Terminal ? UiText.Tr("поток завершился без терминального события", "stream ended without terminal event") :
                       !usage ? UiText.Tr("провайдер не сообщил usage", "provider did not report usage") : null,
            };
        }
        return await FinishStreamAsync(reader, profile, sw, streamed: true, ct).ConfigureAwait(false);
    }

    /// <summary>Буферный Responses-ответ (без потока): usage + общее время.</summary>
    private static LlmSpeedResult FinishResponsesBuffered(string body, System.Diagnostics.Stopwatch sw)
    {
        sw.Stop();
        ResponsesProtocol.ParsedResponse parsed;
        try { parsed = ResponsesProtocol.ParseResponse(body); }
        catch (System.Text.Json.JsonException)
        {
            return new LlmSpeedResult { Ok = false, Note = UiText.Tr("ответ не JSON и не SSE — формат не разобран", "response is neither JSON nor SSE") };
        }
        if (!string.IsNullOrEmpty(parsed.Error))
            return new LlmSpeedResult { Ok = false, Note = UiText.Tr("ошибка провайдера", "provider error") };
        var usage = parsed.PromptTokens > 0 || parsed.CompletionTokens > 0 || parsed.TotalTokens > 0;
        return new LlmSpeedResult
        {
            Ok = true,
            Streamed = false,
            PromptTokens = parsed.PromptTokens,
            CompletionTokens = parsed.CompletionTokens,
            TotalTokens = parsed.TotalTokens,
            UsageReported = usage,
            ElapsedSeconds = sw.Elapsed.TotalSeconds,
            ContentChars = parsed.Content?.Length ?? 0,
            FinishReason = parsed.FinishReason,
            OutputTokensPerSecond = usage && parsed.CompletionTokens > 0
                ? parsed.CompletionTokens / sw.Elapsed.TotalSeconds : null,
            Note = !usage ? UiText.Tr("провайдер не сообщил usage", "provider did not report usage")
                          : UiText.Tr("ответ пришёл буфером — генерационная скорость недоступна", "buffered response — generation speed unavailable"),
        };
    }

    /// <summary>Потоковый ответ: собираем дельты, время первой/последней, usage.</summary>
    private static async Task<LlmSpeedResult> FinishStreamAsync(
        TextReader reader, LlmProviderProfile profile, System.Diagnostics.Stopwatch sw,
        bool streamed, CancellationToken ct)
    {
        var readStart = sw.Elapsed.TotalSeconds;
        var acc = await ChatCompletionSse.ReadAsync(reader, profile, null, ct).ConfigureAwait(false);
        sw.Stop();
        var genSec = acc.FirstDeltaSeconds is double f && acc.LastDeltaSeconds is double l && l > f
            ? (double?)(l - f) : null;
        return new LlmSpeedResult
        {
            Ok = true,
            Streamed = streamed,
            PromptTokens = acc.PromptTokens,
            CompletionTokens = acc.CompletionTokens,
            TotalTokens = acc.TotalTokens,
            UsageReported = acc.UsageReported,
            ElapsedSeconds = sw.Elapsed.TotalSeconds,
            FirstDeltaSeconds = acc.FirstDeltaSeconds is double first ? readStart + first : null,
            GenerationSeconds = genSec,
            DeltaCount = acc.DeltaCount,
            ContentChars = acc.Content.Length,
            FinishReason = acc.FinishReason,
            OutputTokensPerSecond = acc.UsageReported && acc.CompletionTokens > 0
                ? acc.CompletionTokens / sw.Elapsed.TotalSeconds : null,
            GenerationTokensPerSecond = acc.Reasoning == null && acc.UsageReported && acc.CompletionTokens > 0 && genSec > 0
                ? acc.CompletionTokens / genSec.Value : null,
            // completion_tokens у reasoning-моделей включает скрытый CoT:
            // скорость считаем по usage, но помечаем — «видимой генерацией»
            // это называть нельзя, когда текст пришёл пустым (всё ушло в мысли).
            ReasoningOnly = acc.Content.Length == 0 && acc.Reasoning != null,
            Note = acc.Aborted ? UiText.Tr("поток закрылся без [DONE]", "stream ended without [DONE]") :
                   !acc.UsageReported ? UiText.Tr("провайдер не сообщил usage", "provider did not report usage") : null,
        };
    }

    /// <summary>Буферный JSON-ответ: есть usage и общее время; моментов дельт нет.</summary>
    private static LlmSpeedResult FinishBuffered(string body, LlmProviderProfile profile,
        System.Diagnostics.Stopwatch sw)
    {
        sw.Stop();
        int prompt = 0, completion = 0, total = 0, contentChars = 0;
        var usage = false;
        var reasoningOnly = false;
        string? finish = null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var root = ChatJson.UnwrapDataEnvelope(doc.RootElement);
            if (ChatJson.TryGetByPath(root, profile.ContentPath) is System.Text.Json.JsonElement c &&
                c.ValueKind == System.Text.Json.JsonValueKind.String)
                contentChars = (c.GetString() ?? "").Length;
            if (ChatJson.TryGetByPath(root, profile.UsagePath) is System.Text.Json.JsonElement u &&
                u.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                usage = true;
                (prompt, completion, total) = ChatJson.ReadUsage(u);
            }
            finish = ChatJson.TryGetByPath(root, "choices[0].finish_reason") is { } fr &&
                     fr.ValueKind == System.Text.Json.JsonValueKind.String ? fr.GetString() : null;
            // Ответа в content нет, но есть reasoning_* — весь вывод ушёл в
            // скрытые мысли: usage-скорость ≠ видимой генерации (см. ReasoningOnly).
            if (contentChars == 0 &&
                ChatJson.TryGetByPath(root, "choices[0].message") is System.Text.Json.JsonElement msg &&
                (msg.TryGetProperty("reasoning_content", out _) ||
                 msg.TryGetProperty("reasoning_details", out _) ||
                 msg.TryGetProperty("reasoning", out _)))
                reasoningOnly = true;
        }
        catch (System.Text.Json.JsonException)
        {
            return new LlmSpeedResult { Ok = false, Note = UiText.Tr("ответ не JSON и не SSE — формат не разобран", "response is neither JSON nor SSE") };
        }
        return new LlmSpeedResult
        {
            Ok = true,
            Streamed = false,
            PromptTokens = prompt,
            CompletionTokens = completion,
            TotalTokens = total,
            UsageReported = usage,
            ElapsedSeconds = sw.Elapsed.TotalSeconds,
            ContentChars = contentChars,
            FinishReason = finish,
            ReasoningOnly = reasoningOnly,
            OutputTokensPerSecond = usage && completion > 0 ? completion / sw.Elapsed.TotalSeconds : null,
            Note = !usage ? UiText.Tr("провайдер не сообщил usage", "provider did not report usage")
                          : UiText.Tr("ответ пришёл буфером — генерационная скорость недоступна", "buffered response — generation speed unavailable"),
        };
    }

    /// <summary>Открывает reader тела и нюхает первый значимый байт:
    /// '{'/'[' → JSON; 'e'/'d' (event:/data:) → SSE (как в OpenAiClient).</summary>
    internal static async Task<(bool IsSse, StreamReader Reader)> OpenReaderWithSniffAsync(
        HttpResponseMessage response, CancellationToken ct)
    {
        var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var probe = new byte[64];
        var read = 0;
        while (read < probe.Length)
        {
            var n = await stream.ReadAsync(probe.AsMemory(read), ct).ConfigureAwait(false);
            if (n <= 0) break;
            read += n;
            if (FirstMeaningfulByte(probe, read) >= 0) break;
        }
        var idx = FirstMeaningfulByte(probe, read);
        var isSse = idx >= 0 && (probe[idx] == (byte)'e' || probe[idx] == (byte)'d');
        var combined = read > 0 ? new PrefixedStream(probe, read, stream) : stream;
        return (isSse, new StreamReader(combined, System.Text.Encoding.UTF8));
    }

    private static int FirstMeaningfulByte(byte[] buf, int len)
    {
        for (var i = 0; i < len; i++)
        {
            var b = buf[i];
            if (b is 0xEF or 0xBB or 0xBF && i < 3) continue;       // UTF-8 BOM
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') continue;
            return i;
        }
        return -1;
    }


    private static string NormalizeModelId(string model)
        => string.Concat((model ?? "").Trim().Where(c =>
            c != '​' && c != '‎' && c != '‏' && c != (char)0xFEFF && c != ' '));

    private static LlmSpeedResult Fail(string note) => new() { Ok = false, Note = note };


    private static readonly System.Text.Json.JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };
}

/// <summary>
/// Мелкие общие хелперы разбора ответов chat-протокола (конверт {"data":{…}},
/// обход JsonElement по пути "choices[0].message.content", блок usage).
/// Используются LlmSpeedProbe и ImageCapabilityService — логика одна, копий нет.
/// </summary>
internal static class ChatJson
{
    /// <summary>Обход JsonElement по пути вида "choices[0].message.content";
    /// null — сегмент не найден (семантика OpenAiClient.TryGetByPath).</summary>
    public static System.Text.Json.JsonElement? TryGetByPath(System.Text.Json.JsonElement root, string path)
    {
        var el = root;
        foreach (var seg in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = seg;
            var bracket = seg.IndexOf('[');
            if (bracket >= 0) name = seg[..bracket];
            if (name.Length > 0)
            {
                if (el.ValueKind != System.Text.Json.JsonValueKind.Object ||
                    !el.TryGetProperty(name, out el))
                    return null;
            }
            if (bracket >= 0)
            {
                if (el.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
                var idx = seg.IndexOf(']', bracket);
                if (idx < 0 || !int.TryParse(seg[(bracket + 1)..idx], out var i) ||
                    i < 0 || i >= el.GetArrayLength())
                    return null;
                el = el[i];
            }
        }
        return el;
    }

    /// <summary>Конверт {"data":{…}}: часть шлюзов кладёт тело ответа внутрь data.</summary>
    public static System.Text.Json.JsonElement UnwrapDataEnvelope(System.Text.Json.JsonElement root)
        => root.ValueKind == System.Text.Json.JsonValueKind.Object &&
           root.TryGetProperty("data", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.Object &&
           !root.TryGetProperty("choices", out _) && d.TryGetProperty("choices", out _)
            ? d : root;

    /// <summary>(prompt, completion, total) из usage-объекта: prompt_tokens/
    /// input_tokens, completion_tokens/output_tokens, total_tokens.</summary>
    public static (int Prompt, int Completion, int Total) ReadUsage(System.Text.Json.JsonElement u)
    {
        var prompt = u.TryGetProperty("prompt_tokens", out var pt) ? pt.GetInt32()
            : u.TryGetProperty("input_tokens", out var it) ? it.GetInt32() : 0;
        var completion = u.TryGetProperty("completion_tokens", out var ct) ? ct.GetInt32()
            : u.TryGetProperty("output_tokens", out var ot) ? ot.GetInt32() : 0;
        var total = u.TryGetProperty("total_tokens", out var tt) ? tt.GetInt32() : 0;
        return (prompt, completion, total);
    }
}

/// <summary>
/// Разобранный chat-SSE поток: склеенный content, склеенные reasoning-дельты,
/// usage финального чанка, finish_reason, время первой/последней контентной
/// дельты (для генерационной скорости бенчмарка).
/// </summary>
internal sealed record ChatSseReadResult(
    string Content,
    string? Reasoning,
    string? FinishReason,
    int PromptTokens,
    int CompletionTokens,
    int TotalTokens,
    bool UsageReported,
    int DeltaCount,
    bool Aborted,
    double? FirstDeltaSeconds,
    double? LastDeltaSeconds);

/// <summary>
/// Чтение text/event-stream chat-протокола (data: {chunk}…, data: [DONE]).
/// Семантика — как у OpenAiClient.ReadSseStreamAsync: дельты по DeltaPath
/// профиля, reasoning_*-дельты копятся отдельно, usage берётся из любого чанка.
/// onDelta вызывается на каждую непустую дельту content (может быть null).
/// </summary>
internal static class ChatCompletionSse
{
    public static async Task<ChatSseReadResult> ReadAsync(
        TextReader reader, LlmProviderProfile profile,
        Action<string>? onDelta, CancellationToken ct)
    {
        var sb = new System.Text.StringBuilder();
        var rsn = new System.Text.StringBuilder();
        string? finishReason = null;
        int promptTokens = 0, completionTokens = 0, totalTokens = 0, deltaCount = 0;
        var usage = false;
        var done = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        double? firstDelta = null, lastDelta = null;
        var deltaPath = string.IsNullOrEmpty(profile.DeltaPath) ? "choices[0].delta.content" : profile.DeltaPath;
        var deltaPrefix = deltaPath[..(deltaPath.LastIndexOf('.') + 1)];

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") { done = true; break; }
            if (data.Length == 0) continue;
            System.Text.Json.JsonElement chunkRoot;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(data);
                chunkRoot = ChatJson.UnwrapDataEnvelope(doc.RootElement).Clone();
            }
            catch (System.Text.Json.JsonException) { continue; }

            if (ChatJson.TryGetByPath(chunkRoot, deltaPath) is System.Text.Json.JsonElement delta &&
                delta.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var d = delta.GetString();
                if (!string.IsNullOrEmpty(d))
                {
                    var t = sw.Elapsed.TotalSeconds;
                    firstDelta ??= t;
                    lastDelta = t;
                    sb.Append(d);
                    deltaCount++;
                    if (onDelta != null)
                    {
                        try { onDelta(d); }
                        catch { /* колбэк юзера не должен убивать стрим */ }
                    }
                }
            }
            if (ChatJson.TryGetByPath(chunkRoot, deltaPrefix + "reasoning_content") is { } rc &&
                rc.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrEmpty(rc.GetString()))
                rsn.Append(rc.GetString());
            else if (ChatJson.TryGetByPath(chunkRoot, deltaPrefix + "reasoning_details") is { } rd &&
                     rd.ValueKind == System.Text.Json.JsonValueKind.Array && rd.GetArrayLength() > 0 &&
                     rd[0].TryGetProperty("text", out var rdt) && !string.IsNullOrEmpty(rdt.GetString()))
                rsn.Append(rdt.GetString());
            else if (ChatJson.TryGetByPath(chunkRoot, deltaPrefix + "reasoning") is { } rsnEl &&
                     rsnEl.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrEmpty(rsnEl.GetString()))
                rsn.Append(rsnEl.GetString());
            if (ChatJson.TryGetByPath(chunkRoot, "choices[0].finish_reason") is { } fr &&
                fr.ValueKind == System.Text.Json.JsonValueKind.String)
                finishReason = fr.GetString();
            if (ChatJson.TryGetByPath(chunkRoot, profile.UsagePath) is { } u &&
                u.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                usage = true;
                (promptTokens, completionTokens, totalTokens) = ChatJson.ReadUsage(u);
            }
        }
        return new ChatSseReadResult(
            sb.ToString(), rsn.Length > 0 ? rsn.ToString() : null, finishReason,
            promptTokens, completionTokens, totalTokens, usage, deltaCount,
            Aborted: !done, firstDelta, lastDelta);
    }

    /// <summary>Тот же разбор, но из готового тела (когда SSE пришёл без
    /// Content-Type и уже прочитан в строку).</summary>
    public static Task<ChatSseReadResult> ReadStringAsync(
        string body, LlmProviderProfile profile, Action<string>? onDelta, CancellationToken ct)
    {
        using var reader = new StringReader(body);
        return ReadAsync(reader, profile, onDelta, ct);
    }
}
