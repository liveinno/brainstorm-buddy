using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Voice.Local;

/// <summary>
/// Потоковый клиент OpenAI-совместимой диалоговой LLM локального каскада (Этап 2):
/// POST {BaseUrl}/chat/completions со <c>stream: true</c>, SSE-чтение по строкам,
/// инкрементальная сборка <c>delta.tool_calls[*].function.arguments</c> и события
/// usage/finish. Провайдер и модель не зашиты — всё берётся из
/// <see cref="LocalVoiceLlmEndpoint"/> (URL, ApiKey, ExtraHeaders, Model).
/// В <see cref="LocalVoiceLlmEndpoint.ExtraHeaders"/> значения "{session}"
/// заменяются на стабильный per-client Guid (как у <c>LlmRequestHeaders</c>),
/// "{model}" — на модель эндпоинта. Ретраев нет: отмена хода голосом важнее
/// повторной попытки — реальный retry решает вызывающий.
/// </summary>
public sealed class OpenAiCompatibleVoiceLlmClient : ILocalVoiceLlmClient, IDisposable
{
    private static readonly TimeSpan s_probeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan s_modelsTimeout = TimeSpan.FromSeconds(20);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly LoggingService? _logger;
    // Стабильный ид для "{session}"-плейсхолдера в ExtraHeaders (кэш на жизнь клиента).
    private readonly string _sessionId = Guid.NewGuid().ToString("N");

    public OpenAiCompatibleVoiceLlmClient(HttpMessageHandler? handler = null, LoggingService? logger = null)
    {
        _logger = logger;
        if (handler is null)
        {
            _http = new HttpClient();
            _ownsHttp = true;
        }
        else
        {
            _http = new HttpClient(handler);
            _ownsHttp = false;
        }
        // Стрим живёт по токену отмены хода, а не по HttpClient.Timeout —
        // иначе долгий ответ локальной LLM обрывался бы глобальным таймаутом.
        _http.Timeout = Timeout.InfiniteTimeSpan;
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<LocalVoiceStreamEvent> StreamChatAsync(
        LocalVoiceLlmEndpoint endpoint,
        IReadOnlyList<LocalVoiceChatMessage> messages,
        IReadOnlyList<VoiceToolDeclaration> tools,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(tools);
        if (string.IsNullOrWhiteSpace(endpoint.BaseUrl))
            throw new ArgumentException("Local voice LLM endpoint BaseUrl is empty.", nameof(endpoint));
        if (string.IsNullOrWhiteSpace(endpoint.Model))
            throw new ArgumentException("Local voice LLM endpoint Model is empty.", nameof(endpoint));

        // Однократный ретрай без reasoning-параметра: сервер, ответивший
        // 400 «reasoning_effort / reasoning не поддерживается», не должен
        // валить диалог — повторяем чистое тело и помечаем в лог.
        var sendEffort = true;
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, ChatCompletionsUrl(endpoint));
            ApplyHeaders(request, endpoint);
            request.Headers.TryAddWithoutValidation("accept", "text/event-stream");
            request.Content = new StringContent(
                BuildRequestBody(endpoint, messages, tools, sendEffort), Encoding.UTF8, "application/json");

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new HttpRequestException($"Local voice LLM request failed: {ex.Message}", ex);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                response.Dispose();
                if (sendEffort
                    && (int)response.StatusCode == 400
                    && IsUnsupportedReasoningRejection(errBody)
                    && !string.IsNullOrWhiteSpace(endpoint.ReasoningEffort))
                {
                    sendEffort = false;
                    _logger?.Warn(
                        $"VoiceLLM: сервер отверг reasoning-параметр (effort={endpoint.ReasoningEffort}) — повтор без него: {Trim(errBody, 160)}",
                        "VoiceLLM");
                    continue;
                }
                throw new HttpRequestException(
                    $"Local voice LLM returned HTTP {(int)response.StatusCode}: {Trim(errBody, 240)}",
                    null, response.StatusCode);
            }

            try
            {
                await foreach (var ev in ReadSseEventsAsync(response, ct).ConfigureAwait(false))
                    yield return ev;
            }
            finally
            {
                response.Dispose();
            }
            yield break;
        }
    }

    /// <summary>Ответ 400 именно про неподдерживаемый параметр рассуждений —
    /// сигнал снять его из тела и повторить (Groq: «property 'reasoning' is
    /// unsupported», OpenAI-клоны: «unrecognized/unsupported parameter»).</summary>
    private static bool IsUnsupportedReasoningRejection(string body)
    {
        if (string.IsNullOrEmpty(body)) return false;
        if (!body.Contains("reasoning", StringComparison.OrdinalIgnoreCase)) return false;
        return body.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
            || body.Contains("unrecognized", StringComparison.OrdinalIgnoreCase)
            || body.Contains("unknown", StringComparison.OrdinalIgnoreCase)
            || body.Contains("invalid", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> FetchModelsAsync(
        LocalVoiceLlmEndpoint endpoint,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(s_modelsTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, ModelsUrl(endpoint));
        ApplyHeaders(request, endpoint);
        request.Headers.TryAddWithoutValidation("accept", "application/json");
        using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Local voice LLM /models returned HTTP {(int)response.StatusCode}: {Trim(body, 240)}");
        }
        return ProviderModelLister.ParseModels(body);
    }

    /// <inheritdoc />
    public async Task<LocalVoiceLlmProbeResult> ProbeAsync(
        LocalVoiceLlmEndpoint endpoint,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var chatUrl = ChatCompletionsUrl(endpoint);
        var sw = Stopwatch.StartNew();
        var models = Array.Empty<string>();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(s_probeTimeout);
            try
            {
                models = ProviderModelLister.ParseModels(await FetchBodyAsync(endpoint, cts.Token)
                    .ConfigureAwait(false)).ToArray();
            }
            catch (Exception mex) when (mex is not OperationCanceledException)
            {
                // У части локальных серверов /models нет — чат при этом живой;
                // не считаем это фейлом пробы, просто список пустой.
                _logger?.Info($"VoiceLLM probe: /models недоступен ({mex.Message}) — проверяю чат", "VoiceLLM");
            }

            // Честная проверка: шлём РЕАЛЬНЫЙ запрос в форме рантайма —
            // с инструментом и reasoning_effort, а не голый «Say OK». Кнопка
            // «проверить» раньше слала мини-пинг без tools/effort и зеленела,
            // пока боевой запрос падал на 413/400 (Groq TPM 8000 — BB-084).
            using var request = new HttpRequestMessage(HttpMethod.Post, chatUrl);
            ApplyHeaders(request, endpoint);
            request.Headers.TryAddWithoutValidation("accept", "application/json");
            var probeBody = new JsonObject
            {
                ["model"] = endpoint.Model,
                ["stream"] = false,
                ["max_tokens"] = 8,
                ["messages"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = "Say OK"
                    }
                },
                ["tools"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = "probe_ping",
                            ["description"] = "No-op probe tool",
                            ["parameters"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject()
                            }
                        }
                    }
                },
                ["tool_choice"] = "auto"
            };
            ApplyReasoningEffort(probeBody, endpoint, sendEffort: true);
            request.Content = new StringContent(probeBody.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            sw.Stop();

            // TPM-лимит из заголовков Groq/OpenAI — показываем пользователю,
            // почему при низком лимите включится компактный режим инструментов.
            string? tpmNote = null;
            if (TryGetIntHeader(response, "x-ratelimit-limit-tokens", out var tpm) && tpm <= 10000)
                tpmNote = $"TPM-лимит {tpm} — в голосовом каскаде активен компактный режим инструментов/истории";

            if (!response.IsSuccessStatusCode)
            {
                // Никакого «зелёного OK»: отклонённый сервером запрос — это
                // отказ конфигурации (400 параметр / 401 ключ / 413 TPM и т.д.).
                return new LocalVoiceLlmProbeResult(
                    false, chatUrl, endpoint.Model, sw.Elapsed.TotalMilliseconds, models,
                    ErrorMessage: $"HTTP {(int)response.StatusCode}: {Trim(body, 200)}");
            }

            string? sample = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                    choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
                    choices[0].TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var content) &&
                    content.ValueKind == JsonValueKind.String)
                {
                    sample = Trim(content.GetString(), 200);
                }
            }
            catch (JsonException)
            {
                sample = null;
            }
            if (tpmNote != null)
                sample = string.IsNullOrEmpty(sample) ? tpmNote : $"{sample} — {tpmNote}";

            return new LocalVoiceLlmProbeResult(
                true, chatUrl, endpoint.Model, sw.Elapsed.TotalMilliseconds, models,
                SampleReply: sample);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new LocalVoiceLlmProbeResult(
                false, chatUrl, endpoint.Model ?? "", sw.Elapsed.TotalMilliseconds, models,
                ErrorMessage: ex.Message);
        }
    }

    private static bool TryGetIntHeader(HttpResponseMessage response, string name, out int value)
    {
        value = 0;
        if (response.Headers.TryGetValues(name, out var values) ||
            response.Content.Headers.TryGetValues(name, out values))
        {
            var raw = values.FirstOrDefault();
            if (raw != null && int.TryParse(raw.Split(',')[0].Trim(), out value))
                return true;
        }
        return false;
    }

    private async Task<string> FetchBodyAsync(LocalVoiceLlmEndpoint endpoint, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ModelsUrl(endpoint));
        ApplyHeaders(request, endpoint);
        request.Headers.TryAddWithoutValidation("accept", "application/json");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}: {Trim(body, 160)}");
        return body;
    }

    // ── SSE-разбор ──────────────────────────────────────────────────────────

    private async IAsyncEnumerable<LocalVoiceStreamEvent> ReadSseEventsAsync(
        HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        // Инкрементальная сборка tool_calls: ключ — (choice index, tool_call index),
        // id/name могут приходить позже arguments-фрагментов — копим всё по кускам.
        var pendingCalls = new SortedDictionary<(int Choice, int Index), ToolCallAcc>();
        var sawDone = false;
        var sawFinish = false;
        // Фильтр служебных блоков в delta.content на время одного ответа:
        // вырезает <think>…</think> / «begin of thinking» (в т.ч. разрезанные
        // границами SSE-чанков) и обрывает поток на маркере <|DSML —
        // reasoning-утечка deepseek и клонов не должна доезжать до TTS (BB-081).
        var contentFilter = new DeltaContentFilter();

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;
            var data = line[5..].Trim();
            if (data.Length == 0)
                continue;
            if (data == "[DONE]")
            {
                sawDone = true;
                break;
            }

            JsonElement root;
            try
            {
                using var doc = JsonDocument.Parse(data);
                root = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                _logger?.Warn($"VoiceLLM SSE: нераспарсенный чанк ({Trim(data, 120)})", "VoiceLLM");
                continue;
            }

            // Ошибка провайдера в потоке ({"error":{...}}) — громко, транспорт покажет сбой.
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("error", out var errEl) &&
                errEl.ValueKind == JsonValueKind.Object)
            {
                var msg = errEl.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString()
                    : Trim(errEl.GetRawText(), 200);
                throw new HttpRequestException($"Local voice LLM stream error: {msg}");
            }

            // usage может прийти отдельным финальным чанком с пустым choices[] —
            // поэтому читаем его до перебора choices.
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                int prompt = GetInt(usage, "prompt_tokens") ?? GetInt(usage, "input_tokens") ?? 0;
                int completion = GetInt(usage, "completion_tokens") ?? GetInt(usage, "output_tokens") ?? 0;
                if (prompt > 0 || completion > 0)
                {
                    yield return new LocalVoiceStreamEvent(
                        Usage: new VoiceUsageReport(prompt, completion, 0, 0, 0));
                }
            }

            if (!root.TryGetProperty("choices", out var choicesEl) ||
                choicesEl.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var choiceIndex = 0;
            foreach (var choice in choicesEl.EnumerateArray())
            {
                if (choice.TryGetProperty("delta", out var delta) &&
                    delta.ValueKind == JsonValueKind.Object)
                {
                    if (delta.TryGetProperty("content", out var content) &&
                        content.ValueKind == JsonValueKind.String)
                    {
                        var text = content.GetString();
                        if (!string.IsNullOrEmpty(text))
                        {
                            var clean = contentFilter.Apply(text);
                            if (!string.IsNullOrEmpty(clean))
                                yield return new LocalVoiceStreamEvent(TextDelta: clean);
                        }
                    }

                    if (delta.TryGetProperty("tool_calls", out var toolCalls) &&
                        toolCalls.ValueKind == JsonValueKind.Array)
                    {
                        AccumulateToolCalls(pendingCalls, choiceIndex, toolCalls);
                    }
                }

                if (choice.TryGetProperty("finish_reason", out var fr) &&
                    fr.ValueKind == JsonValueKind.String)
                {
                    var finishReason = fr.GetString();
                    sawFinish = true;
                    if (contentFilter.Flush() is { Length: > 0 } tailText)
                        yield return new LocalVoiceStreamEvent(TextDelta: tailText);
                    if (string.Equals(finishReason, "tool_calls", StringComparison.Ordinal))
                    {
                        foreach (var call in DrainToolCalls(pendingCalls))
                            yield return new LocalVoiceStreamEvent(ToolCall: call);
                    }
                    yield return new LocalVoiceStreamEvent(FinishReason: finishReason);
                }
                choiceIndex++;
            }
        }

        if (contentFilter.Flush() is { Length: > 0 } eofTail)
            yield return new LocalVoiceStreamEvent(TextDelta: eofTail);

        // Поток кончился без [DONE]: если накопленные tool_calls так и не
        // финализировались finish_reason — отдаём их, чтобы вызов не потерялся.
        foreach (var call in DrainToolCalls(pendingCalls))
            yield return new LocalVoiceStreamEvent(ToolCall: call);

        if (!sawDone && !sawFinish)
            _logger?.Warn("VoiceLLM SSE: поток оборвался без data: [DONE]", "VoiceLLM");
    }

    private sealed class ToolCallAcc
    {
        public readonly StringBuilder Id = new();
        public readonly StringBuilder Name = new();
        public readonly StringBuilder Args = new();

        public bool IsEmpty => Id.Length == 0 && Name.Length == 0 && Args.Length == 0;
    }

    private static void AccumulateToolCalls(
        SortedDictionary<(int Choice, int Index), ToolCallAcc> pending,
        int choiceIndex,
        JsonElement toolCalls)
    {
        var fallbackIndex = 0;
        foreach (var callEl in toolCalls.EnumerateArray())
        {
            if (callEl.ValueKind != JsonValueKind.Object)
                continue;
            var index = callEl.TryGetProperty("index", out var idxEl) && idxEl.ValueKind == JsonValueKind.Number
                ? idxEl.GetInt32()
                : fallbackIndex;
            fallbackIndex = index + 1;

            if (!pending.TryGetValue((choiceIndex, index), out var acc))
            {
                acc = new ToolCallAcc();
                pending[(choiceIndex, index)] = acc;
            }
            if (callEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                acc.Id.Append(idEl.GetString());
            if (callEl.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
            {
                if (fn.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                    acc.Name.Append(nameEl.GetString());
                if (fn.TryGetProperty("arguments", out var argsEl))
                {
                    if (argsEl.ValueKind == JsonValueKind.String)
                        acc.Args.Append(argsEl.GetString());
                    else if (argsEl.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        acc.Args.Append(argsEl.GetRawText());
                }
            }
        }
    }

    private List<VoiceToolCallRequest> DrainToolCalls(
        SortedDictionary<(int Choice, int Index), ToolCallAcc> pending)
    {
        var result = new List<VoiceToolCallRequest>(pending.Count);
        foreach (var acc in pending.Values)
        {
            if (acc.IsEmpty)
                continue;
            var callId = acc.Id.Length > 0 ? acc.Id.ToString() : $"call_{Guid.NewGuid():N}";
            var name = acc.Name.ToString();
            if (name.Length == 0)
            {
                _logger?.Warn("VoiceLLM SSE: tool_call без function.name — пропущен", "VoiceLLM");
                continue;
            }
            result.Add(new VoiceToolCallRequest(callId, name, ParseToolArguments(acc.Args.ToString())));
        }
        pending.Clear();
        return result;
    }

    // Аргументы приходят строкой по фрагментам; целый JSON → объект, пусто → {},
    // битый/нестандартный текст — тот же конверт malformed_arguments, что и в
    // OpenAiRealtimeProtocol (реестр отдаст структурированную ошибку, а не упадёт).
    private static JsonElement ParseToolArguments(string argsText)
    {
        var trimmed = argsText.Trim();
        if (trimmed.Length == 0)
            return JsonSerializer.SerializeToElement(new JsonObject());
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(new { error = "malformed_arguments", raw = argsText });
        }
    }

    // ── Запрос ──────────────────────────────────────────────────────────────

    internal static string BuildRequestBody(
        LocalVoiceLlmEndpoint endpoint,
        IReadOnlyList<LocalVoiceChatMessage> messages,
        IReadOnlyList<VoiceToolDeclaration> tools,
        bool sendReasoningEffort = true)
    {
        var arr = new JsonArray();
        foreach (var msg in messages)
        {
            var node = new JsonObject { ["role"] = msg.Role };
            if (msg.Role == "assistant" && msg.ToolCalls is { Count: > 0 } calls)
            {
                node["content"] = msg.Content is null ? null : JsonValue.Create(msg.Content);
                var tcArr = new JsonArray();
                foreach (var call in calls)
                {
                    tcArr.Add(new JsonObject
                    {
                        ["id"] = call.CallId,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = call.ToolName,
                            ["arguments"] = ToolArgumentsToString(call.Arguments)
                        }
                    });
                }
                node["tool_calls"] = tcArr;
            }
            else if (msg.Role == "tool")
            {
                node["tool_call_id"] = msg.ToolCallId;
                if (!string.IsNullOrEmpty(msg.ToolName))
                    node["name"] = msg.ToolName;
                node["content"] = msg.Content ?? "";
            }
            else
            {
                node["content"] = msg.Content is null ? null : JsonValue.Create(msg.Content);
            }
            arr.Add(node);
        }

        var body = new JsonObject
        {
            ["model"] = endpoint.Model,
            ["stream"] = true,
            // usage в финальном чанке (stream_options.include_usage): Ollama,
            // llama.cpp, vLLM и OpenAI поддерживают; сервер без поддержки поле игнорирует.
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
            // Как у основного OpenAiClient: 0.3 снижает галлюцинации и
            // саморефлексию (deepseek-v4.1-flash после пустого tool-результата
            // начинал английский CoT и цитату системного промпта — BB-081).
            ["temperature"] = 0.3,
            ["messages"] = arr
        };

        if (tools.Count > 0)
        {
            var toolArr = new JsonArray();
            foreach (var tool in tools)
            {
                toolArr.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = JsonNode.Parse(tool.ParametersJsonSchema.ToJsonString())
                    }
                });
            }
            body["tools"] = toolArr;
        }

        ApplyReasoningEffort(body, endpoint, sendReasoningEffort);
        return body.ToJsonString();
    }

    /// <summary>Поле глубины рассуждений в тело запроса по диалекту провайдера:
    /// OpenRouter принимает "reasoning":{"effort":X} (как OpenAiClient), а
    /// OpenAI/Groq-совместимые chat/completions (api.groq.com gpt-oss-120b —
    /// проверено live 2026-11-27: "reasoning" даёт 400 «property 'reasoning'
    /// is unsupported», "reasoning_effort":"low" — 200) — плоское
    /// "reasoning_effort":X. Пустой effort → поле не шлём.</summary>
    private static void ApplyReasoningEffort(JsonObject body, LocalVoiceLlmEndpoint endpoint, bool sendEffort)
    {
        if (!sendEffort) return;
        var effort = endpoint.ReasoningEffort?.Trim();
        if (string.IsNullOrEmpty(effort)) return;

        var provider = LlmProviderRegistry.InferProviderId(endpoint.BaseUrl ?? "");
        if (provider == "openrouter")
            body["reasoning"] = new JsonObject { ["effort"] = effort };
        else
            body["reasoning_effort"] = effort;
    }

    private static string ToolArgumentsToString(JsonElement args)
    {
        return args.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => "{}",
            JsonValueKind.String => args.GetString() ?? "{}",
            _ => args.GetRawText()
        };
    }

    // ── Заголовки и URL ─────────────────────────────────────────────────────

    // Auth — Bearer из endpoint.ApiKey (пустой ключ → без заголовка, локальные
    // серверы его не требуют). ExtraHeaders применяются ПОСЛЕ auth — как у
    // LlmRequestHeaders; "{session}" → стабильный Guid клиента, "{model}" →
    // модель эндпоинта (нужно шлюзам вроде подписки Codex при UseMainLlm).
    private void ApplyHeaders(HttpRequestMessage request, LocalVoiceLlmEndpoint endpoint)
    {
        if (!string.IsNullOrEmpty(endpoint.ApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.ApiKey);

        if (endpoint.ExtraHeaders is not null)
        {
            foreach (var (name, value) in endpoint.ExtraHeaders)
            {
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                var v = (value ?? string.Empty).Replace("{session}", _sessionId);
                if (v.Contains("{model}", StringComparison.Ordinal))
                    v = v.Replace("{model}", endpoint.Model ?? "");
                request.Headers.TryAddWithoutValidation(name, v);
            }
        }

        if (!request.Headers.UserAgent.Any())
        {
            request.Headers.TryAddWithoutValidation("User-Agent",
                $"BrainstormBuddy/{GetType().Assembly.GetName().Version?.ToString(3) ?? "1.0"}");
        }
    }

    // BaseUrl может содержать хвост /v1 или случайно введённый путь запроса —
    // нормализуем к базе и добавляем канонический суффикс.
    private static string NormalizeBaseUrl(string baseUrl)
    {
        var url = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        foreach (var suffix in new[] { "/chat/completions", "/models" })
        {
            if (url.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                url = url[..^suffix.Length];
                break;
            }
        }
        return url;
    }

    private static string ChatCompletionsUrl(LocalVoiceLlmEndpoint endpoint)
        => NormalizeBaseUrl(endpoint.BaseUrl) + "/chat/completions";

    private static string ModelsUrl(LocalVoiceLlmEndpoint endpoint)
        => NormalizeBaseUrl(endpoint.BaseUrl) + "/models";

    private static int? GetInt(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number
            ? el.GetInt32()
            : null;

    private static string Trim(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s!.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>
    /// Потоковый фильтр служебных блоков в delta.content одного SSE-ответа
    /// (BB-081): вырезает &lt;think&gt;…&lt;/think&gt; и
    /// &lt;|begin▁of▁thinking|&gt;…&lt;|end▁of▁thinking|&gt;, а встретив маркер
    /// DSML (&lt;|DSML, &lt;||DSML, &lt;｜DSML и т.п.) — глушит весь остаток
    /// текстового контента до конца ответа (зеркало LlmAnswerSanitizer).
    /// Буферизует короткий хвост, начинающийся на '&lt;', чтобы тег, разрезанный
    /// границей SSE-чанков («&lt;thi» + «nk&gt;…»), не просачивался в TextDelta/TTS;
    /// обычный '&lt;' флашится сразу, как только префикс перестал совпадать.
    /// </summary>
    private sealed class DeltaContentFilter
    {
        private static readonly string[] s_openTags = { "<think>", "<|begin▁of▁thinking|>", "<｜begin▁of▁thinking｜>" };
        private static readonly string[] s_closeTags = { "</think>", "<|end▁of▁thinking|>", "<｜end▁of▁thinking｜>" };

        private readonly StringBuilder _pending = new();
        private bool _inThink;
        private bool _dsmlDead;

        /// <summary>Очищенная часть чанка; null — чанк целиком служебный.</summary>
        public string? Apply(string delta)
        {
            if (_dsmlDead) return null;
            _pending.Append(delta);

            var output = new StringBuilder(_pending.Length);
            var pos = 0;

            while (pos < _pending.Length)
            {
                if (_inThink)
                {
                    // Внутри think-блока ищем закрывающий тег; хвост-префикс
                    // тега («</thi») держим в буфере до следующего чанка.
                    var closeIdx = IndexOfCloseTag(_pending, pos, out var tagLen);
                    if (closeIdx >= 0)
                    {
                        pos = closeIdx + tagLen;
                        _inThink = false;
                        continue;
                    }
                    var lastAngle = LastIndexOf(_pending, '<', _pending.Length - 1);
                    if (lastAngle >= pos && SuffixPrefixLength(_pending, lastAngle, s_closeTags) > 0)
                        pos = lastAngle; // хвост — возможный разрезанный закрывающий тег: держим в _pending до следующего чанка
                    else
                        pos = _pending.Length; // тега нет — весь хвост внутри блока, дропаем
                    break;
                }

                var lt = IndexOf(_pending, '<', pos);
                if (lt < 0)
                {
                    output.Append(_pending, pos, _pending.Length - pos);
                    pos = _pending.Length;
                    break;
                }
                if (lt > pos)
                {
                    output.Append(_pending, pos, lt - pos);
                    pos = lt;
                }

                var dsml = ScanDsmlMarker(_pending, pos);
                if (dsml == Scan.Full)
                {
                    _dsmlDead = true;
                    _pending.Clear();
                    return output.Length > 0 ? output.ToString() : null;
                }
                if (dsml == Scan.Partial) break; // добуферируем следующий чанк

                var open = PrefixMatch(_pending, pos, s_openTags, out var openLen);
                if (open == Scan.Full)
                {
                    _inThink = true;
                    pos += openLen;
                    continue;
                }
                if (open == Scan.Partial) break;

                // Обычный '<' — не тег: флашим его и идём дальше.
                output.Append('<');
                pos++;
            }

            _pending.Remove(0, pos);
            return output.Length > 0 ? output.ToString() : null;
        }

        /// <summary>Слив хвостового буфера в конце ответа: одиночный '&lt;' на EOF
        /// отдаём как обычный текст; незакрытый think-блок/DSML гасим.</summary>
        public string? Flush()
        {
            if (_dsmlDead || _inThink || _pending.Length == 0)
            {
                _pending.Clear();
                return null;
            }
            var tail = _pending.ToString();
            _pending.Clear();
            return tail;
        }

        private enum Scan { None, Partial, Full }

        /// <summary>Маркер DSML по форме &lt; [|｜]{1,3} \s* DSML — без regex,
        /// на символах: частичное совпадение (конец буфера) держим в pending.</summary>
        private static Scan ScanDsmlMarker(StringBuilder s, int pos)
        {
            // s[pos] == '<'
            if (pos + 1 >= s.Length) return Scan.Partial;
            var i = pos + 1;
            var pipes = 0;
            while (i < s.Length && pipes < 3 && (s[i] == '|' || s[i] == '｜')) { i++; pipes++; }
            if (i >= s.Length)
                return pipes >= 1 ? Scan.Partial : Scan.None;
            if (pipes == 0) return Scan.None;
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) return Scan.Partial;
            const string dsml = "DSML";
            for (var k = 0; k < dsml.Length; k++, i++)
            {
                if (i >= s.Length) return Scan.Partial;
                if (s[i] != dsml[k]) return Scan.None;
            }
            return Scan.Full;
        }

        /// <summary>На позиции pos стоит '&lt;': полное совпадение с тегом,
        /// частичное (хвост буфера — префикс тега) или промах.</summary>
        private static Scan PrefixMatch(StringBuilder s, int pos, string[] tags, out int tagLen)
        {
            foreach (var tag in tags)
            {
                var k = 0;
                var i = pos;
                while (k < tag.Length && i < s.Length && s[i] == tag[k]) { k++; i++; }
                if (k == tag.Length) { tagLen = tag.Length; return Scan.Full; }
                if (i == s.Length && k > 0) { tagLen = 0; return Scan.Partial; }
            }
            tagLen = 0;
            return Scan.None;
        }

        /// <summary>Индекс закрывающего тега think-блока от позиции pos;
        /// -1 — тега нет (хвост проверяет вызывающий через SuffixPrefixLength).</summary>
        private static int IndexOfCloseTag(StringBuilder s, int pos, out int tagLen)
        {
            var best = -1;
            tagLen = 0;
            foreach (var tag in s_closeTags)
            {
                var idx = IndexOf(s, tag, pos);
                if (idx >= 0 && (best < 0 || idx < best))
                {
                    best = idx;
                    tagLen = tag.Length;
                }
            }
            return best;
        }

        /// <summary>Хвост строки от startPos — префикс хотя бы одного из тегов?
        /// Возвращает длину совпавшего префикса (0 — не префикс ни одного).</summary>
        private static int SuffixPrefixLength(StringBuilder s, int startPos, string[] tags)
        {
            var suffixLen = s.Length - startPos;
            foreach (var tag in tags)
            {
                if (suffixLen >= tag.Length) continue;
                var match = true;
                for (var k = 0; k < suffixLen; k++)
                    if (s[startPos + k] != tag[k]) { match = false; break; }
                if (match) return suffixLen;
            }
            return 0;
        }

        // StringBuilder-аналоги IndexOf/LastIndexOf (без ToString-аллокаций).
        private static int IndexOf(StringBuilder s, char c, int start)
        {
            for (var i = start; i < s.Length; i++)
                if (s[i] == c) return i;
            return -1;
        }

        private static int IndexOf(StringBuilder s, string needle, int start)
        {
            for (var i = start; i + needle.Length <= s.Length; i++)
            {
                var ok = true;
                for (var k = 0; k < needle.Length; k++)
                    if (s[i + k] != needle[k]) { ok = false; break; }
                if (ok) return i;
            }
            return -1;
        }

        private static int LastIndexOf(StringBuilder s, char c, int start)
        {
            for (var i = Math.Min(start, s.Length - 1); i >= 0; i--)
                if (s[i] == c) return i;
            return -1;
        }
    }
}
