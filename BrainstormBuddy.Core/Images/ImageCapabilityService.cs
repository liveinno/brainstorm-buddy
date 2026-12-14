using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Config;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Core.Images;

/// <summary>
/// Определение поддержки изображений моделью (ТЗ §8). Источники:
/// каталог провайдера (OpenRouter input_modalities / Ollama /api/show capabilities),
/// явный пробой синтетической картинкой, зафиксированный вердикт боевого запроса.
/// Ничего не ходит в сеть из GetCached; каталог — с рейт-лимитом раз в 24ч на
/// scope «provider|baseUrl». Сетевые ошибки любого шага → Unknown, без исключений.
/// </summary>
public sealed class ImageCapabilityService : IImageCapabilityService
{
    private static readonly TimeSpan CatalogMinInterval = TimeSpan.FromHours(24);

    private readonly HttpClient _http;
    private readonly IImageCapabilityCache _cache;
    private readonly Func<ApiConfig> _config;
    private readonly LoggingService? _log;
    // Per-client session-id для "{session}"-плейсхолдеров ExtraHeaders — как в OpenAiClient.
    private readonly string _sessionId = Guid.NewGuid().ToString("N");

    public ImageCapabilityService(HttpClient http, IImageCapabilityCache cache,
        Func<ApiConfig> config, LoggingService? logger = null)
    {
        _http = http;
        _cache = cache;
        _config = config;
        _log = logger;
    }

    /// <summary>Ключ возможностей из текущих настроек (для UI/транспорта):
    /// провайдер/endpoint/модель/протокол + версия авторизации — смена ключа
    /// или набора extra-заголовков делает чужой вердикт неприменимым.</summary>
    public static ImageCapabilityKey KeyFor(ApiConfig api)
    {
        var profile = LlmProviderRegistry.Resolve(api);
        var model = NormalizeModelId(api.ChatModel);
        var auth = profile.AuthKind
            + (string.IsNullOrEmpty(api.ApiKey) ? ":none" : ":key")
            + (profile.ExtraHeaders.Count > 0 ? ":hdr" + profile.ExtraHeaders.Count : "");
        return new ImageCapabilityKey(profile.Id, api.BaseUrl ?? "", model, profile.Protocol, auth);
    }

    public ImageSupportInfo GetCached(ImageCapabilityKey key)
        => _cache.Get(key.CacheKey()) ?? new ImageSupportInfo(ImageSupportState.Unknown, ImageSupportSource.None, DateTime.MinValue, null);

    public async Task<ImageSupportInfo> RefreshCatalogAsync(ImageCapabilityKey key, bool force, CancellationToken ct)
    {
        var scope = key.ProviderId + "|" + key.BaseUrlNormalized;
        if (!force && _cache.CatalogRefreshedUtc(scope) is DateTime last &&
            DateTime.UtcNow - last < CatalogMinInterval)
            return GetCached(key); // каталог не дёргаем чаще раза в сутки
        _cache.MarkCatalogRefreshed(scope);

        var info = new ImageSupportInfo(ImageSupportState.Unknown, ImageSupportSource.ProviderCatalog, DateTime.UtcNow, null);
        try
        {
            ApplyHeaders(_config());
            info = key.ProviderId switch
            {
                "openrouter" => await OpenRouterCatalogAsync(key, ct).ConfigureAwait(false),
                "ollama" => await OllamaShowAsync(key, ct).ConfigureAwait(false),
                _ => info, // у прочих openai-chat провайдеров каталога модальностей нет
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Info($"ImageCapability: catalog refresh failed ({ex.GetType().Name})", "Ai");
        }
        _cache.Set(key.CacheKey(), info, KeyJson(key));
        return info;
    }

    public Task<ImageSupportInfo> ProbeAsync(ImageCapabilityKey key, CancellationToken ct)
        => ProbeAsync(_config(), ct);

    /// <summary>Проба по конкретному снапшоту настроек (кнопка настроек передаёт
    /// конфиг из полей UI — «stale state»-фикс: вердикт считается и кэшируется
    /// по ключу ТОГО ЖЕ конфига, из которого слали запрос; раньше переданный
    /// key и реальный _config() могли разойтись).</summary>
    public async Task<ImageSupportInfo> ProbeAsync(ApiConfig api, CancellationToken ct)
    {
        var key = KeyFor(api);
        ImageSupportInfo info;
        try
        {
            info = await ProbeCoreAsync(api, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            info = ProbeUnknown($"probe error: {ex.GetType().Name}");
        }
        _cache.Set(key.CacheKey(), info, KeyJson(key));
        return info;
    }

    /// <summary>Проба боевым запросом с синтетической картинкой (ТЗ §8): явный
    /// отказ на изображение → Unsupported; правильный ответ «2 и 1» → Supported;
    /// таймаут/сеть/пустой или неверный текст → Unknown «не удалось подтвердить».</summary>
    private async Task<ImageSupportInfo> ProbeCoreAsync(ApiConfig api, CancellationToken ct)
    {
        var profile = LlmProviderRegistry.Resolve(api);
        if (profile.Protocol != "openai-chat" || string.IsNullOrEmpty(profile.ChatPath))
            return ProbeUnknown($"протокол {profile.Protocol}: чат-запроса с картинкой нет");

        ApplyHeaders(api);
        var url = EndpointUrl(api, profile, profile.ChatPath);
        var model = NormalizeModelId(api.ChatModel);
        object content = ChatImageTransport.BuildUserContent(
            "Сколько прямоугольников и кругов на картинке? Ответь двумя числами.",
            new[] { new ChatImagePayload("probe", "image/png", ProbePng, 160, 120) });
        var req = new Dictionary<string, object>
        {
            ["model"] = model,
            ["messages"] = new object[]
            {
                new { role = "system", content = "Ты точно считаешь фигуры на изображении. Отвечай сразу, без размышлений." },
                new { role = "user", content },
            },
            ["temperature"] = 0.0,
            // 32 токена reasoning-модель (deepseek-v4.x) сжигала на CoT и
            // возвращала content="" + finish=length — ложный «unknown».
            ["max_tokens"] = 256,
        };
        // Поля мышления — как в боевом запросе OpenAiClient: на opencode-go
        // deepseek-v* CoT выключается только thinking:{type:"disabled"}
        // (reasoning.effort='none' шлюз игнорирует — живой факт bb061).
        var effort = api.ReasoningEffortOverride ?? profile.ReasoningEffort;
        var modelLower = model.ToLowerInvariant();
        if (OpenAiClient.IsReasoningModel(modelLower))
        {
            var eff = string.IsNullOrEmpty(effort) ? "low" : effort;
            if (eff == "none" && profile.Id == "opencode-go" && modelLower.Contains("deepseek-v"))
                req["thinking"] = new { type = "disabled" };
            else
                req["reasoning"] = new { effort = eff };
        }
        // Бэкенды, принимающие только поток (подписка ChatGPT/Codex), иначе
        // отвечают 400 «Stream must be set to true» — просим SSE с usage.
        if (profile.RequiresStreaming)
        {
            req["stream"] = true;
            req["stream_options"] = new { include_usage = true };
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(45));
        var rct = cts.Token;

        HttpResponseMessage response;
        try
        {
            response = await _http.PostAsJsonAsync(url, req, JsonOpts, rct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ProbeUnknown(ex is OperationCanceledException ? UiText.Tr("таймаут 45с","timeout 45s") : $"network: {ex.GetType().Name}");
        }
        using (response)
        {
            var ctHeader = response.Content.Headers.ContentType?.MediaType;
            var looksSse = ctHeader != null &&
                ctHeader.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase);
            // Тело читаем один раз: не-успех и буферный ответ — строкой; SSE — потоком.
            string body;
            string? answer = null;
            string? finishReason = null;
            var reasoningUsed = false;
            var parseFailed = false;
            if (looksSse && response.IsSuccessStatusCode)
            {
                body = "";
                try
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(rct).ConfigureAwait(false);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    var sse = await ChatCompletionSse.ReadAsync(reader, profile, null, rct).ConfigureAwait(false);
                    answer = string.IsNullOrWhiteSpace(sse.Content) ? null : sse.Content;
                    finishReason = sse.FinishReason;
                    if (answer == null && OpenAiClient.AnswersInReasoningContent(profile.Id, modelLower) &&
                        !string.IsNullOrWhiteSpace(sse.Reasoning))
                    {
                        answer = sse.Reasoning;
                        reasoningUsed = true;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    return ProbeUnknown(ex is OperationCanceledException ? UiText.Tr("таймаут 45с","timeout 45s") : $"stream: {ex.GetType().Name}");
                }
            }
            else
            {
                try { body = await response.Content.ReadAsStringAsync(rct).ConfigureAwait(false); }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    return ProbeUnknown(UiText.Tr("не удалось прочитать ответ","failed to read response"));
                }
                // SSE пришёл без Content-Type (шлюзы подписок): разбираем дельты.
                if (response.IsSuccessStatusCode && LooksLikeSse(body))
                {
                    var sse = await ChatCompletionSse.ReadStringAsync(body, profile, null, rct).ConfigureAwait(false);
                    answer = string.IsNullOrWhiteSpace(sse.Content) ? null : sse.Content;
                    finishReason = sse.FinishReason;
                    if (answer == null && OpenAiClient.AnswersInReasoningContent(profile.Id, modelLower) &&
                        !string.IsNullOrWhiteSpace(sse.Reasoning))
                    {
                        answer = sse.Reasoning;
                        reasoningUsed = true;
                    }
                    body = "";
                }
            }

            if (!response.IsSuccessStatusCode)
            {
                var (code, type, msg) = ParseApiError(body);
                var verdict = ImageApiErrorClassifier.Classify((int)response.StatusCode, code, type, msg);
                if (verdict == ImageApiVerdict.ExplicitImageRejection)
                    return new ImageSupportInfo(ImageSupportState.Unsupported, ImageSupportSource.ExplicitProbe,
                        DateTime.UtcNow, UiText.Tr("API отклонил ввод изображения", "API rejected image input"));
                // No raw provider text in the UI or cache: some gateways echo request credentials.
                var missingSession = string.Equals(code, "MissingSessionID", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(msg, "MissingSessionID", StringComparison.OrdinalIgnoreCase);
                return ProbeUnknown($"HTTP {(int)response.StatusCode}" + (missingSession ? ": MissingSessionID" : ""));
            }

            if (answer == null && body.Length > 0)
            {
                // Буферный JSON: content может быть строкой, массивом частей или
                // лежать в reasoning_content у подтверждённых контрактов.
                (answer, finishReason, reasoningUsed, parseFailed) =
                    ExtractProbeAnswer(body, profile, modelLower);
            }
            if (answer != null && AnswerMatches(answer))
                return new ImageSupportInfo(ImageSupportState.Supported, ImageSupportSource.ExplicitProbe,
                    DateTime.UtcNow, reasoningUsed ? UiText.Tr("ответ пришёл в reasoning_content","answer arrived in reasoning_content") : null);
            return ProbeUnknown(answer == null
                ? parseFailed ? UiText.Tr("ответ не распознан (ни JSON, ни SSE)","response unrecognized (neither JSON nor SSE)")
                    : finishReason == "length" ? UiText.Tr("пустой ответ: лимит токенов ушёл на размышления (finish=length)","empty answer: token budget burned on reasoning (finish=length)")
                    : UiText.Tr("пустой ответ","empty answer")
                : UiText.Tr("Ответ не подтвердил число фигур на тестовом изображении", "The response did not confirm the shapes in the test image"));
        }
    }

    /// <summary>OpenRouter: GET {base}/models → точный modelId →
    /// architecture.input_modalities содержит "image". Модели нет/поля нет → Unknown.</summary>
    private async Task<ImageSupportInfo> OpenRouterCatalogAsync(ImageCapabilityKey key, CancellationToken ct)
    {
        var api = _config();
        var profile = LlmProviderRegistry.Resolve(api);
        var url = EndpointUrl(api, profile, profile.ModelsPath);
        using var r = await _http.GetAsync(url, ct).ConfigureAwait(false);
        var body = await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!r.IsSuccessStatusCode)
            return new ImageSupportInfo(ImageSupportState.Unknown, ImageSupportSource.ProviderCatalog,
                DateTime.UtcNow, $"models ← HTTP {(int)r.StatusCode}");

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return CatalogUnknown("в ответе /models нет массива data");
        foreach (var m in data.EnumerateArray())
        {
            if (!m.TryGetProperty("id", out var id) || id.GetString() != key.ModelId)
                continue;
            // Модель есть: смотрим заявленные входные модальности.
            if (!m.TryGetProperty("architecture", out var arch) ||
                !arch.TryGetProperty("input_modalities", out var mods) ||
                mods.ValueKind != JsonValueKind.Array)
                return CatalogUnknown("у модели нет architecture.input_modalities");
            var hasImage = mods.EnumerateArray().Any(x =>
                string.Equals(x.GetString(), "image", StringComparison.OrdinalIgnoreCase));
            return new ImageSupportInfo(
                hasImage ? ImageSupportState.Supported : ImageSupportState.Unsupported,
                ImageSupportSource.ProviderCatalog, DateTime.UtcNow,
                hasImage ? null : "в input_modalities нет \"image\"");
        }
        return CatalogUnknown($"модель «{key.ModelId}» не найдена в каталоге");
    }

    /// <summary>Ollama: POST {base-без-/v1}/api/show {"model": id} →
    /// capabilities[] содержит "vision". Поля нет → Unknown.</summary>
    private async Task<ImageSupportInfo> OllamaShowAsync(ImageCapabilityKey key, CancellationToken ct)
    {
        var api = _config();
        var profile = LlmProviderRegistry.Resolve(api);
        var baseUrl = EndpointUrl(api, profile, "").TrimEnd('/');
        if (baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            baseUrl = baseUrl[..^3];
        var url = baseUrl + "/api/show";
        using var msg = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { model = key.ModelId }),
                Encoding.UTF8, "application/json")
        };
        using var r = await _http.SendAsync(msg, ct).ConfigureAwait(false);
        var body = await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!r.IsSuccessStatusCode)
            return new ImageSupportInfo(ImageSupportState.Unknown, ImageSupportSource.ProviderCatalog,
                DateTime.UtcNow, $"api/show ← HTTP {(int)r.StatusCode}");

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("capabilities", out var caps) ||
            caps.ValueKind != JsonValueKind.Array)
            return CatalogUnknown("в api/show нет capabilities[]");
        var hasVision = caps.EnumerateArray().Any(x =>
            string.Equals(x.GetString(), "vision", StringComparison.OrdinalIgnoreCase));
        return new ImageSupportInfo(
            hasVision ? ImageSupportState.Supported : ImageSupportState.Unsupported,
            ImageSupportSource.ProviderCatalog, DateTime.UtcNow,
            hasVision ? null : "в capabilities нет \"vision\"");
    }

    public void RecordApiResult(ImageCapabilityKey key, ImageApiVerdict verdict, string? note)
    {
        switch (verdict)
        {
            case ImageApiVerdict.ExplicitImageRejection:
                _cache.Set(key.CacheKey(),
                    new ImageSupportInfo(ImageSupportState.Unsupported, ImageSupportSource.ApiRefusal,
                        DateTime.UtcNow, note), KeyJson(key));
                break;
            case ImageApiVerdict.Accepted:
                // Принятый API запрос с картинкой — подтверждение транспорта (ТЗ §8).
                _cache.Set(key.CacheKey(),
                    new ImageSupportInfo(ImageSupportState.Supported, ImageSupportSource.ApiRefusal,
                        DateTime.UtcNow, note ?? "accepted-request"), KeyJson(key));
                break;
            // Inconclusive — ничего не записываем.
        }
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private void ApplyHeaders(ApiConfig api) => LlmRequestHeaders.Apply(_http, api, _sessionId);

    private static ImageSupportInfo CatalogUnknown(string note)
        => new(ImageSupportState.Unknown, ImageSupportSource.ProviderCatalog, DateTime.UtcNow, note);

    private static ImageSupportInfo ProbeUnknown(string note)
        => new(ImageSupportState.Unknown, ImageSupportSource.ExplicitProbe, DateTime.UtcNow,
            UiText.Tr("Поддержку не удалось подтвердить","Support could not be confirmed") + (string.IsNullOrEmpty(note) ? "" : $": {note}"));

    private static string KeyJson(ImageCapabilityKey key) => JsonSerializer.Serialize(key, JsonOpts);

    /// <summary>Тот же URL-контракт, что у OpenAiClient: конфиг BaseUrl (или
    /// профильный) + путь; пустой path → база без слеша.</summary>
    private static string EndpointUrl(ApiConfig api, LlmProviderProfile profile, string path)
    {
        var baseUrl = string.IsNullOrWhiteSpace(api.BaseUrl) ? profile.BaseUrl : api.BaseUrl;
        var b = baseUrl.TrimEnd('/');
        return string.IsNullOrEmpty(path) ? b : b + "/" + path.TrimStart('/');
    }

    private static string NormalizeModelId(string model)
        => string.Concat((model ?? "").Trim().Where(c =>
            c != '​' && c != '‎' && c != '‏' && c != (char)0xFEFF && c != ' '));

    /// <summary>Ответ на пробу «сколько прямоугольников и кругов»: должны быть
    /// числа 2 и 1 (картинка: 2 прямоугольника + 1 круг).</summary>
    private static bool AnswerMatches(string answer)
    {
        var hasTwo = false;
        var hasOne = false;
        foreach (var ch in answer)
        {
            if (ch == '2') hasTwo = true;
            else if (ch == '1') hasOne = true;
        }
        return hasTwo && hasOne;
    }

    /// <summary>Буферный ответ пробы: текст по ContentPath (строка или массив
    /// частей [{type:"text",text:…}]), фолбэк в reasoning_content/reasoning —
    /// только для подтверждённых пар (провайдер, модель), как в боевом клиенте.
    /// Также возвращает finish_reason и признак «тело не JSON и не SSE».</summary>
    private static (string? Answer, string? FinishReason, bool ReasoningUsed, bool ParseFailed)
        ExtractProbeAnswer(string body, LlmProviderProfile profile, string modelLower)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = ChatJson.UnwrapDataEnvelope(doc.RootElement);
            string? answer = null;
            if (ChatJson.TryGetByPath(root, profile.ContentPath) is JsonElement c)
            {
                if (c.ValueKind == JsonValueKind.String)
                    answer = c.GetString();
                else if (c.ValueKind == JsonValueKind.Array)
                {
                    // Некоторые vision-ответы отдают массив частей — склеиваем text.
                    var sb = new StringBuilder();
                    foreach (var part in c.EnumerateArray())
                        if (part.TryGetProperty("type", out var t) &&
                            string.Equals(t.GetString(), "text", StringComparison.OrdinalIgnoreCase) &&
                            part.TryGetProperty("text", out var tx) &&
                            tx.ValueKind == JsonValueKind.String)
                            sb.Append(tx.GetString());
                    if (sb.Length > 0) answer = sb.ToString();
                }
            }
            var reasoningUsed = false;
            if (string.IsNullOrWhiteSpace(answer) &&
                OpenAiClient.AnswersInReasoningContent(profile.Id, modelLower) &&
                ChatJson.TryGetByPath(root, "choices[0].message") is JsonElement m)
            {
                if (m.TryGetProperty("reasoning_content", out var rc) && !string.IsNullOrWhiteSpace(rc.GetString()))
                { answer = rc.GetString(); reasoningUsed = true; }
                else if (m.TryGetProperty("reasoning_details", out var rd) &&
                         rd.ValueKind == JsonValueKind.Array && rd.GetArrayLength() > 0 &&
                         rd[0].TryGetProperty("text", out var rdt) && !string.IsNullOrWhiteSpace(rdt.GetString()))
                { answer = rdt.GetString(); reasoningUsed = true; }
                else if (m.TryGetProperty("reasoning", out var rsn) &&
                         rsn.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(rsn.GetString()))
                { answer = rsn.GetString(); reasoningUsed = true; }
            }
            var finish = ChatJson.TryGetByPath(root, "choices[0].finish_reason") is { } fr &&
                         fr.ValueKind == JsonValueKind.String ? fr.GetString() : null;
            return (string.IsNullOrWhiteSpace(answer) ? null : answer, finish, reasoningUsed, false);
        }
        catch (JsonException)
        {
            return (null, null, false, ParseFailed: true);
        }
    }

    /// <summary>Тело выглядит как SSE-поток (data:/event: строки) — шлюзы без
    /// Content-Type: проверяем первую непустую строку.</summary>
    private static bool LooksLikeSse(string body)
    {
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            return line.StartsWith("data:", StringComparison.Ordinal) ||
                   line.StartsWith("event:", StringComparison.Ordinal);
        }
        return false;
    }

    /// <summary>(code, type, message) из тела ошибки API: {error:{code,type,message}}
    /// (openai) / {error:"строка"} / плоские поля.</summary>
    internal static (string? Code, string? Type, string? Message) ParseApiError(string? body)
    {
        if (string.IsNullOrEmpty(body)) return (null, null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String)
                    return (null, null, err.GetString());
                if (err.ValueKind == JsonValueKind.Object)
                    return (TryStr(err, "code") ?? TryStr(err, "param"),
                            TryStr(err, "type"), TryStr(err, "message"));
            }
            if (root.ValueKind == JsonValueKind.Object)
            {
                var msg = TryStr(root, "message") ?? TryStr(root, "error_description");
                if (msg != null) return (null, TryStr(root, "type"), msg);
            }
        }
        catch (JsonException) { }
        return (null, null, null);
    }

    private static string? TryStr(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;


    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Синтетическая PNG 160x120: белый фон, 2 цветных прямоугольника,
    /// 1 круг (генерится кодом — см. историю фичи; WIC из Core недоступен).</summary>
    private static readonly byte[] ProbePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAKAAAAB4CAIAAAD6wG44AAACXklEQVR4nO3cMW5aQRhF4cFK5UWkYQm09gpSeQdZRBq3btx4L66ygtCyBG/jb0kXuYhA8uMx/z2cU2MJ6dOdh4SZzfF4HMbtbvYbsHUTGJ7A8ASGJzA8geEJDE9geALDExiewPAEhicwPIHhCQxPYHgCwxMYnsDwvi3544/dbgS2PRzGzeSC4QkMT2B4AsMTGJ7A8ASGJzA8geEJDE9geALDExiewPAEhicwPIHhCQxPYHibJfdkRfxP1s+X76df8OfH++DGBD6LejvYNOAv01KZIcAXcUVKEz5kraQ7xnj8/TTCy17werSYKQcv+Gq6I3nKqcDX1I02jgS+vm6ucR7wLN1Q4zDgubqJxknAHXTjjGOA++hmGWcAd9MNMs4ANjJwz/mmjLg7cGfdCOPuwLYwgeG1Bu5/Pvc/pRfdk2X/2j1/jHkdXrerfB98s7P4b7V/G/2AWx/RtjyB4QkMrylw3AN4jHH/8Gv0qymwXSqB4QkMT2B4AsMTGJ7A8ASGJzA8geE1BU78uWbN+7owD9gulcDwBIbXFzjrMVwtH8CtgY0PnDLi6jrf7sC2PIHhdQfuf0pX4/M5ALi5cfXWzQA2PnDPEVf7+cYANzSuBN0k4FbGFaIbBtzEuHJ084CnG1eUbiTwRONK000FnmJcgbrBwFc2rkzd1lc4NPmtaSXQwq9wWG/KlaDLX/DF11xprpG37ExhrjTas8DMe7I+H9qP57A/v3i3n3nd1RoxF2yoD1l2IoHhCQxPYHgCwxMYnsDwBIYnMDyB4QkMT2B4AsMTGJ7A8ASGJzA8gQe7vxP3q6dD7XoqAAAAAElFTkSuQmCC");
}
