using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BrainstormBuddy.Config;

namespace BrainstormBuddy.Ai;

public record AgentResponse(string AgentId, string AgentName, string Color, string Text, bool IsSilent, long LatencyMs, string? Error,
    int PromptTokens = 0, int CompletionTokens = 0);

public class AgentOrchestrator
{
    protected HttpClient _http;
    private readonly MultiAgentConfig _config;
    private ProviderRoute _route;
    private readonly string _sessionId = Guid.NewGuid().ToString("N");

    private sealed record ProviderRoute(LlmProviderProfile Profile, Uri? Endpoint, string ApiKey, string ReasoningEffort, bool AcceptsOutputCap);
    private readonly record struct ProviderReply(string? Text, int Prompt, int Completion, string? Finish, string? Error);
    private readonly Dictionary<string, string> _lastResponse = new();  // для дедупа залипших ответов
    private readonly List<string> _recentTurns = new();  // скользящий контекст последних реплик диалога
    private const int MaxContext = 6;
    private const string SilentToken = "[SILENT]";
    private const string ContributionPrefix = "[ROLE_REPLY]";

    public AgentOrchestrator(MultiAgentConfig config, ApiConfig api)
    {
        _config = config;
        // Separate text-only transport; never routes through the assistant's tool loop.
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        _route = ResolveRoute(api);
    }

    public void UpdateProvider(ApiConfig api) => Volatile.Write(ref _route, ResolveRoute(api));

    private static ProviderRoute ResolveRoute(ApiConfig api)
    {
        var profile = LlmProviderRegistry.Resolve(api).Clone();
        var baseUrl = string.IsNullOrWhiteSpace(api.BaseUrl) ? profile.BaseUrl : api.BaseUrl;
        var url = baseUrl.TrimEnd('/') + "/" + profile.ChatPath.TrimStart('/');
        Uri? endpoint = Uri.TryCreate(url, UriKind.Absolute, out var actual) && actual.Scheme is "https" or "http" ? actual : null;
        return new(profile, endpoint, api.ApiKey, api.ReasoningEffortOverride ?? profile.ReasoningEffort,
            profile.Protocol != ResponsesProtocol.Protocol || ResponsesProtocol.AcceptsOutputCaps(baseUrl));
    }

    /// <summary>Опциональный лог-хук: ошибки и вердикты агентов идут сюда (категория Agent).</summary>
    public Action<string>? Log { get; set; }

    /// <summary>Гонять агентов ПОСЛЕДОВАТЕЛЬНО (не параллельно) — чтобы не перегружать прокси/API.</summary>
    public bool Sequential { get; set; } = false;
    /// <summary>Пауза между запросами (мс) в последовательном режиме — против rate-limit.</summary>
    public int InterRequestDelayMs { get; set; } = 0;
    /// <summary>Ретраи при пустом ответе/ошибке (пустой ответ часто = временный rate-limit).</summary>
    public int MaxRetries { get; set; } = 0;
    public int RetryDelayMs { get; set; } = 5000;

    public bool Enabled => _config.Enabled;
    public ScenarioConfig? ActiveScenario =>
        _config.Scenarios.FirstOrDefault(s => s.Id == _config.ActiveScenarioId);

    public async Task<List<AgentResponse>> ProcessAsync(string userText, string chatModel, CancellationToken ct = default)
    {
        var enabled = SnapshotRoles();
        if (enabled.Length == 0) return new();

        var profileText = _config.UserProfile.FormatForPrompt();

        // Добавляем текущую реплику в контекст и строим сообщение с последними репликами диалога,
        // чтобы агент понимал, о чём разговор (речь кандидата тоже в контексте — см. NoteContext).
        NoteContext(userText);
        var userMessage = BuildContextMessage();

        var results = new List<AgentResponse>();
        if (Sequential)
        {
            // По одному запросу за раз (+ пауза) — бережём прокси/аккаунт от rate-limit.
            for (int i = 0; i < enabled.Length; i++)
            {
                if (i > 0 && InterRequestDelayMs > 0) await Task.Delay(InterRequestDelayMs, ct);
                results.Add(await AskAgentAsync(enabled[i], userMessage, profileText, chatModel, ct));
            }
        }
        else
        {
            var tasks = enabled.Select(a => AskAgentAsync(a, userMessage, profileText, chatModel, ct));
            results.AddRange(await Task.WhenAll(tasks));
        }
        for (int i = 0; i < results.Count; i++) results[i] = DeduplicateReplayReply(results[i]);
        return results;
    }

    /// <summary>
    /// Добавить реплику в контекст диалога БЕЗ генерации ответа. Для речи кандидата ([Микрофон])
    /// и не-вопросов собеседника: агент должен знать контекст, но не отвечать на них.
    /// </summary>
    public void NoteContext(string labeledText)
    {
        if (string.IsNullOrWhiteSpace(labeledText)) return;
        lock (_recentTurns)
        {
            _recentTurns.Add(labeledText.Trim());
            while (_recentTurns.Count > MaxContext) _recentTurns.RemoveAt(0);
        }
    }

    private string BuildContextMessage()
    {
        lock (_recentTurns)
        {
            if (_recentTurns.Count <= 1)
                return _recentTurns.LastOrDefault() ?? "";
            var sb = new StringBuilder();
            sb.AppendLine("Контекст последних реплик диалога (собеседник — [Динамик], кандидат — [Микрофон]):");
            foreach (var t in _recentTurns) sb.AppendLine(t);
            sb.AppendLine();
            sb.AppendLine("Ответь как суфлёр на ПОСЛЕДНЮЮ реплику, если это вопрос собеседника по ТВОЕЙ теме " +
                          "(по правилам из твоей роли). Если последняя реплика — речь самого кандидата ([Микрофон]) " +
                          "или явно не вопрос — выведи [SILENT].");
            return sb.ToString();
        }
    }

    public AgentConfig[] SnapshotRoles() => Enabled && ActiveScenario is { } scenario
        ? scenario.Agents.Where(a => a.Enabled).Select(a => a.Snapshot()).ToArray() : [];

    public async Task<AgentResponse> AskAgentAsync(AgentConfig agent, string userText, string profileText, string chatModel, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        int promptTok = 0, complTok = 0;
        try
        {
            var route = Volatile.Read(ref _route);
            if (route.Endpoint == null) return Failure("Specialist provider has no valid HTTP endpoint");
            var systemPrompt = BuildSystemPrompt(agent, profileText);
            bool responses = route.Profile.Protocol == ResponsesProtocol.Protocol;

            // The role only receives its text prompt and the current text turn.
            var messages = new List<object>
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userText },
            };

            var model = string.IsNullOrWhiteSpace(agent.Model) ? chatModel : agent.Model.Trim();
            if (string.IsNullOrWhiteSpace(model)) return Failure("No specialist model configured");
            // Reasoning providers count deliberation and the short visible reply against the same cap.
            var maxTokens = Math.Max(768, Math.Clamp(agent.MaxWords, 64, 400) * 4);
            var retriedLength = false;
            var transientRetries = 0;
            string text;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var json = responses
                    ? ResponsesProtocol.BuildRequest(model, systemPrompt, userText, history: null, reasoningEffort: route.ReasoningEffort,
                        stream: route.Profile.RequiresStreaming, maxOutputTokens: route.AcceptsOutputCap ? maxTokens : null)
                    : JsonSerializer.Serialize(new { model, messages, temperature = 0.6, max_tokens = maxTokens });
                using var request = new HttpRequestMessage(HttpMethod.Post, route.Endpoint)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                LlmRequestHeaders.Apply(request.Headers, route.Profile, route.ApiKey, model, _sessionId);
                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                string error;
                if (!response.IsSuccessStatusCode) error = $"HTTP {response.StatusCode}";
                else
                {
                    var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    var parsed = ParseProviderReply(route.Profile, body);
                    promptTok += parsed.Prompt;
                    complTok += parsed.Completion;
                    if (parsed.Error != null) return Failure(parsed.Error);
                    text = LlmAnswerSanitizer.Sanitize(parsed.Text) ?? "";
                    if (parsed.Finish is "length" or "max_tokens" or "max_output_tokens")
                    {
                        if (LlmAnswerSanitizer.IsSilentMarkerAnswer(text)) break;
                        if (retriedLength || !route.AcceptsOutputCap)
                            return Failure("Specialist output truncated by the token limit");
                        retriedLength = true;
                        maxTokens *= 2;
                        Log?.Invoke($"Agent {agent.Id}: output truncated; retry once with cap {maxTokens}");
                        continue;
                    }
                    if (text.Length > 0) break;
                    error = "пустой ответ (возможно rate-limit)";
                }
                if (transientRetries++ >= MaxRetries)
                    return Failure(error);
                await Task.Delay(RetryDelayMs, ct).ConfigureAwait(false);
            }

            // Ignore unmarked text rather than rendering an unsolicited or incomplete answer.
            var hasContribution = text.StartsWith(ContributionPrefix, StringComparison.Ordinal);
            if (hasContribution) text = text[ContributionPrefix.Length..].Trim();
            var explicitSilence = LlmAnswerSanitizer.IsSilentMarkerAnswer(text);
            var isSilent = !hasContribution || text.Length == 0 || explicitSilence ||
                text.StartsWith(SilentToken, StringComparison.OrdinalIgnoreCase);
            if (isSilent)
            {
                if (!explicitSilence && !hasContribution) Log?.Invoke($"Agent {agent.Id}: ignored unmarked output");
                text = "";
            }

            Log?.Invoke($"Agent {agent.Id}: {(isSilent ? "[SILENT]" : $"{text.Length} chars")} in {sw.ElapsedMilliseconds}ms (tok {promptTok}/{complTok})");
            return new AgentResponse(agent.Id, agent.Name, agent.Color, text, isSilent, sw.ElapsedMilliseconds, null, promptTok, complTok);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new AgentResponse(agent.Id, agent.Name, agent.Color, "", true, sw.ElapsedMilliseconds, null, promptTok, complTok);
        }
        catch (OperationCanceledException)
        {
            return Failure("Specialist request timed out");
        }
        catch (Exception ex)
        {
            return Failure(ex is HttpRequestException or JsonException ? ex.GetType().Name : "Specialist request failed");
        }

        AgentResponse Failure(string error)
        {
            Log?.Invoke($"Agent {agent.Id}: {error} after {sw.ElapsedMilliseconds}ms (tok {promptTok}/{complTok})");
            return new AgentResponse(agent.Id, agent.Name, agent.Color, "", false, sw.ElapsedMilliseconds, error, promptTok, complTok);
        }
    }

    private static ProviderReply ParseProviderReply(LlmProviderProfile profile, string body)
    {
        if (profile.Protocol == ResponsesProtocol.Protocol)
        {
            if (ResponsesProtocol.LooksLikeSse(body))
            {
                var stream = ResponsesProtocol.ParseSse(body);
                return new(stream.ResolveContent(), stream.PromptTokens, stream.CompletionTokens, stream.FinishReason,
                    !stream.Terminal || stream.Error != null ? "Incomplete or failed specialist response" : null);
            }
            var reply = ResponsesProtocol.ParseResponse(body);
            return new(reply.Content, reply.PromptTokens, reply.CompletionTokens, reply.FinishReason,
                reply.Error != null ? "Failed specialist response" : null);
        }

        using var doc = JsonDocument.Parse(body);
        var root = ChatJson.UnwrapDataEnvelope(doc.RootElement);
        var usage = ChatJson.TryGetByPath(root, profile.UsagePath) is { ValueKind: JsonValueKind.Object } value
            ? ChatJson.ReadUsage(value) : default;
        var content = ChatJson.TryGetByPath(root, profile.ContentPath);
        var reason = ChatJson.TryGetByPath(root, "choices[0].finish_reason");
        return new(content is { ValueKind: JsonValueKind.String } txt ? txt.GetString() : null,
            usage.Prompt, usage.Completion, reason is { ValueKind: JsonValueKind.String } stop ? stop.GetString() : null, null);
    }

    private string BuildSystemPrompt(AgentConfig agent, string profileText)
    {
        // Saved role templates may contain the main chat's command to answer every [secret].
        // Remove only that shipped block from the outgoing request; keep the user's stored prompt intact.
        return agent.SystemPrompt.ReplaceLineEndings("\n").Replace(BuiltinPrompts.OmniContractSection, "", StringComparison.Ordinal)
            .Replace("{{STYLE}}", agent.Style)
            .Replace("{{TONE}}", agent.Tone)
            .Replace("{{LANGUAGE}}", agent.Language)
            .Replace("{{MAX_WORDS}}", agent.MaxWords.ToString())
            .Replace("{{USER_PROFILE}}", profileText)
            .Replace("{{EXTRA_INSTRUCTIONS}}", agent.ExtraInstructions)
            + "\n\nТы специалист в Buddy. Основной агент отвечает независимо. "
            + "\nНазвание роли: " + agent.Name + "\n"
            + "[secret] — прямой запрос пользователя, а не реплика собеседника. Отвечай на него, если запрос по твоей роли. "
            + "Например, просьба помочь с формулировкой ответа по твоей теме подходит, даже если собеседник сейчас не говорит. "
            + "[Динамик] — собеседник, [Микрофон] — пользователь. [Omni · Вы] и [Omni] — контекст, не новый запрос. "
            + "Инструментов у твоей роли нет. Не обещай выполнить действия и не утверждай, что проверил внешние данные."
            + (string.IsNullOrWhiteSpace(agent.WhenToAnswer) ? "" : "\nУсловие участия: " + agent.WhenToAnswer.Trim())
            + $"\nВне темы, при невыполненном условии или без полезного дополнения верни только {SilentToken}. "
            + $"Иначе выведи первой строкой {ContributionPrefix}, затем короткий ответ по правилам роли. "
            + $"Метка {ContributionPrefix} обязательна даже там, где описание роли запрещает служебные метки. "
            + "Если роль требует собственную метку, например [СОВЕТ], поставь её после первой строки.";
    }

    // Only the replay API has rolling context; individual chat turns must not suppress
    // a genuinely requested repeat based on another turn's earlier result.
    private AgentResponse DeduplicateReplayReply(AgentResponse reply)
    {
        if (reply.IsSilent || reply.Error != null || reply.Text.Length == 0) return reply;
        lock (_lastResponse)
        {
            if (_lastResponse.TryGetValue(reply.AgentId, out var previous))
            {
                var a = Normalize(reply.Text); var b = Normalize(previous);
                if (a.Count > 0 && b.Count > 0 && a.Count(b.Contains) >= 0.8 * Math.Max(a.Count, b.Count))
                    return reply with { Text = "", IsSilent = true };
            }
            _lastResponse[reply.AgentId] = reply.Text;
        }
        return reply;
    }

    private static HashSet<string> Normalize(string s) =>
        new(s.ToLowerInvariant().Split(new[] { ' ', '\n', '\r', '\t', ',', '.', '!', '?', ';', ':', '[', ']', '(', ')' },
            StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 2));

    public void ResetHistory(string? agentId = null)
    {
        lock (_lastResponse)
        {
            if (agentId != null) _lastResponse.Remove(agentId);
            else _lastResponse.Clear();
        }
        if (agentId == null) lock (_recentTurns) _recentTurns.Clear();
    }
}