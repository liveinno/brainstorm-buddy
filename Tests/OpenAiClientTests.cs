using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Config;
using BrainstormBuddy.Services;
using Moq;
using Moq.Protected;
using Xunit;

namespace BrainstormBuddy.Tests;

public class OpenAiClientTests
{
    [Fact]
    public async Task MockTranscribe_ReturnsText()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent("{\"text\":\"hello world\"}", Encoding.UTF8, "application/json")
            });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "test-key",
            SttModel = "whisper-1",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var text = await client.TranscribeAsync(new byte[] { 1, 2, 3 });

        Assert.Equal("hello world", text);
    }

    [Fact]
    public async Task RetryLogic_On503Error()
    {
        var callCount = 0;
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                callCount++;
                if (callCount == 1)
                {
                    return new HttpResponseMessage
                    {
                        StatusCode = HttpStatusCode.ServiceUnavailable,
                        Content = new StringContent("{\"error\":\"busy\"}")
                    };
                }
                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent("{\"text\":\"ok\"}", Encoding.UTF8, "application/json")
                };
            });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "test-key",
            SttModel = "whisper-1",
            RequestTimeoutSeconds = 5,
            MaxRetries = 2
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var text = await client.TranscribeAsync(new byte[] { 1, 2, 3 });

        Assert.Equal(2, callCount);
        Assert.Equal("ok", text);
    }

    [Fact]
    public async Task AskAsync_ReturnsAnswer()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"Yes.\"},\"finish_reason\":\"stop\"}]}",
                    Encoding.UTF8,
                    "application/json")
            });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "test-key",
            ChatModel = "test-model",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var result = await client.AskAsync("test question", "system", 50, new System.Collections.Generic.List<ChatMessage>());

        Assert.Equal("Yes.", result.Content);
    }

    [Fact]
    public async Task GetModels_AppliesProfileExtraHeaders_AndParsesIds()
    {
        HttpRequestMessage? captured = null;
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                captured = req;
                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(
                        "{\"data\":[{\"id\":\"space-bunny-free\"},{\"id\":\"deepseek-v4.1-flash\"}]}",
                        Encoding.UTF8, "application/json")
                };
            });

        var config = new ApiConfig
        {
            ProviderId = "opencode-go",
            BaseUrl = "https://opencode.ai/zen/go/v1",
            ApiKey = "oc_sk_test",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var models = await client.GetModelsAsync();

        Assert.Equal(new[] { "space-bunny-free", "deepseek-v4.1-flash" }, models);
        Assert.NotNull(captured);
        // Профиль opencode-go: Bearer + обязательный x-opencode-session (стабильный per-client).
        Assert.Equal("oc_sk_test", captured!.Headers.Authorization?.Parameter);
        Assert.True(captured.Headers.Contains("x-opencode-session"));
        Assert.Equal("/zen/go/v1/models", captured.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task AskAsync_NormalizesModelId_AndNeverShowsReasoning()
    {
        string? sentModel = null;
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                var json = req.Content!.ReadAsStringAsync().Result;
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                sentModel = doc.RootElement.GetProperty("model").GetString();
                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    // content пуст, рассуждения в reasoning_content — юзеру НЕ показываем CoT,
                    // поэтому AskResult.Content обязан быть null (а не «ответ» из головы модели).
                    Content = new StringContent(
                        "{\"choices\":[{\"message\":{\"content\":\"\",\"reasoning_content\":\"ответ\"}}]," +
                        "\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":2,\"total_tokens\":3}}",
                        Encoding.UTF8, "application/json")
                };
            });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "k",
            ChatModel = " model​ ", // zero-width + пробелы — должны срезаться (A7)
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var result = await client.AskAsync("q", "s", 2000, new System.Collections.Generic.List<ChatMessage>());

        Assert.Equal("model", sentModel);
        Assert.Null(result.Content);
        // finish_reason отсутствует → TransportOrParse: один ограниченный повтор
        // тем же запросом; итог тот же пустой ответ (без IsSilent).
        Assert.False(result.IsSilent);
        Assert.Equal(EmptyAnswerKind.TransportOrParse, result.EmptyKind);
        // R4: обе попытки — реальные оплаченные запросы; usage складывается.
        Assert.Equal(2, result.PromptTokens);
        Assert.Equal(4, result.CompletionTokens);
        Assert.Equal(6, result.TotalTokens);
    }

    [Fact]
    public async Task AskAsync_EmptyContent_RetriesOnce_AndNeverLeaksCoT()
    {
        var sentMaxTokens = new List<int>();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                var json = req.Content!.ReadAsStringAsync().Result;
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                sentMaxTokens.Add(doc.RootElement.GetProperty("max_tokens").GetInt32());
                var empty = sentMaxTokens.Count == 1; // первая попытка — только CoT, ретрай — ответ
                var body = empty
                    ? "{\"choices\":[{\"message\":{\"content\":\"\",\"reasoning_content\":\"длинные рассуждения модели\"}}]}"
                    : "{\"choices\":[{\"message\":{\"content\":\"\",\"reasoning_content\":\"опять думает\"," +
                      "\"reasoning_details\":[{\"text\":\"ещё CoT\"}]}}],\"usage\":{\"total_tokens\":9}}";
                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "k",
            ChatModel = "deepseek-v4.1-flash",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var result = await client.AskAsync("q", "s", 100, new System.Collections.Generic.List<ChatMessage>());

        // Пустой content (хоть с reasoning, хоть без), finish_reason нет →
        // TransportOrParse: один авто-ретрай тем же бюджетом (буст отменён §3.2).
        Assert.Equal(new[] { 100, 100 }, sentMaxTokens);
        // deepseek-v4.1-flash — reasoning-модель, но НЕ из allowlist «ответ в reasoning»:
        // её CoT не должен стать показываемым ответом. Content = null, CoT не утёк.
        Assert.Null(result.Content);
        Assert.False(result.IsSilent);
        Assert.Equal(EmptyAnswerKind.TransportOrParse, result.EmptyKind);
        Assert.Equal(9, result.TotalTokens);
    }

    [Fact]
    public async Task AskAsync_EmptyContentFinishStop_RetriesOnce_StopEmpty()
    {
        // Модель ответила 200 с finish_reason="stop" и пустым content — осознанное
        // молчание (промпт суфлёра требует тишины на small talk). НЕ ретраим,
        // помечаем IsSilent — UI покажет нейтральный статус, а не красную плашку.
        var sentMaxTokens = new List<int>();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                var json = req.Content!.ReadAsStringAsync().Result;
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                sentMaxTokens.Add(doc.RootElement.GetProperty("max_tokens").GetInt32());
                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(
                        "{\"choices\":[{\"message\":{\"content\":\"\"},\"finish_reason\":\"stop\"}]," +
                        "\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":3,\"total_tokens\":13}}",
                        Encoding.UTF8, "application/json")
                };
            });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "k",
            ChatModel = "deepseek-v4.1-flash",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var result = await client.AskAsync("q", "s", 100, new System.Collections.Generic.List<ChatMessage>());

        // §3.2: прямой запрос + stop + пустой content = StopEmpty, а не молчание:
        // один повтор тем же бюджетом, IsSilent=false (молчание — только у
        // фоновой речи с background:true → ExpectedSilence).
        Assert.False(result.IsSilent);
        Assert.Equal(EmptyAnswerKind.StopEmpty, result.EmptyKind);
        Assert.Equal("stop", result.FinishReason);
        Assert.Null(result.Content);
        Assert.Null(result.Error);
        Assert.Equal(new[] { 100, 100 }, sentMaxTokens); // ровно один повтор
    }

    [Fact]
    public async Task AskAsync_EmptyFinishLength_LowUsage_ProviderCap_NoRetry()
    {
        // Сценарий бага: первая попытка (180) съедена рассуждениями (finish_reason=
        // "length") → авто-ретрай с 1024 → ретрай тоже пуст, но finish_reason="stop"
        // (модель решила молчать). Должно стать IsSilent без ТРЕТЬЕГО запроса.
        var sentMaxTokens = new List<int>();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                var json = req.Content!.ReadAsStringAsync().Result;
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                sentMaxTokens.Add(doc.RootElement.GetProperty("max_tokens").GetInt32());
                var finish = sentMaxTokens.Count == 1 ? "length" : "stop";
                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(
                        "{\"choices\":[{\"message\":{\"content\":\"\"}," +
                        $"\"finish_reason\":\"{finish}\"}}]," +
                        "\"usage\":{\"total_tokens\":50}}",
                        Encoding.UTF8, "application/json")
                };
            });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "k",
            ChatModel = "deepseek-v4.1-flash",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var result = await client.AskAsync("q", "s", 180, new System.Collections.Generic.List<ChatMessage>());

        // §3.2: первая «length» с completion≪80% бюджета — провайдерский кап,
        // повтор тем же запросом бесполезен → ProviderCap без второго запроса.
        Assert.Equal(new[] { 180 }, sentMaxTokens);
        Assert.False(result.IsSilent);
        Assert.Equal(EmptyAnswerKind.ProviderCap, result.EmptyKind);
        Assert.Equal("length", result.FinishReason);
        Assert.Null(result.Content);
        Assert.Null(result.Error); // обрезка по капу провайдера — не провайдер-ошибка
    }

    [Fact]
    public async Task AskAsync_EmptyContentFinishLength_LengthExhausted_NoRetry()
    {
        // finish_reason="length" при пустом content = лимит реально съеден. Ретрай
        // остаётся; если и после буста пусто — это ошибка (НЕ IsSilent), UI клеит
        // «модель не ответила».
        var sentMaxTokens = new List<int>();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                var json = req.Content!.ReadAsStringAsync().Result;
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                sentMaxTokens.Add(doc.RootElement.GetProperty("max_tokens").GetInt32());
                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(
                        "{\"choices\":[{\"message\":{\"content\":\"\"},\"finish_reason\":\"length\"}]," +
                        "\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":180,\"total_tokens\":190}}",
                        Encoding.UTF8, "application/json")
                };
            });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "k",
            ChatModel = "deepseek-v4.1-flash",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var result = await client.AskAsync("q", "s", 180, new System.Collections.Generic.List<ChatMessage>());

        Assert.Equal(new[] { 180 }, sentMaxTokens); // usage≈бюджет → повтор тем же лимитом бесполезен
        Assert.False(result.IsSilent);
        Assert.Equal(EmptyAnswerKind.LengthExhausted, result.EmptyKind);
        Assert.Equal("length", result.FinishReason);
        Assert.Null(result.Content);
        Assert.Null(result.Error); // пустой ответ — не провайдер-ошибка; UI маппит в «модель не ответила»
    }

    [Fact]
    public async Task AskAsync_UnconfirmedPair_EmptyContent_NoReasoningFallback()
    {
        var sentMaxTokens = new List<int>();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                var json = req.Content!.ReadAsStringAsync().Result;
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                sentMaxTokens.Add(doc.RootElement.GetProperty("max_tokens").GetInt32());
                // space-bunny-free (бэклог A6): ответ живёт в reasoning_content,
                // content пустой по дизайну — обе попытки.
                var body = "{\"choices\":[{\"message\":{\"content\":\"\"," +
                           "\"reasoning_content\":\"Вот прямой ответ на вопрос.\"}," +
                           "\"finish_reason\":\"stop\"}]," +
                           "\"usage\":{\"total_tokens\":12}}";
                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "k",
            ChatModel = "space-bunny-free",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var result = await client.AskAsync("q", "s", 100, new System.Collections.Generic.List<ChatMessage>());

        // Мгновенный фолбэк на reasoning_content — у space-bunny ответ там по дизайну (A6),
        // ретрай бесполезен (content останется пустым): всего один запрос, без двойной
        // латентности.
        // Контракт А6 ужат: фолбэк на reasoning_content допускается ТОЛЬКО
        // подтверждённой парой (провайдер, подстрока модели): opencode-go+deepseek-v,
        // groq+gpt-oss. «space-bunny-free» — неподтверждённая пара → фолбэка нет:
        // один повтор тем же бюджетом (StopEmpty), CoT/ответ в reasoning не показываем.
        Assert.Equal(new[] { 100, 100 }, sentMaxTokens);
        Assert.Null(result.Content);
        Assert.False(result.IsSilent);
        Assert.Equal(EmptyAnswerKind.StopEmpty, result.EmptyKind);
    }

    [Fact]
    public async Task AskAsync_ContentPresent_IgnoresReasoningFields()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                // И content, и reasoning заполнены → берём только content.
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"content\":\"Готовый ответ.\"," +
                    "\"reasoning_content\":\"сначала подумаю вслух...\"}}]}",
                    Encoding.UTF8, "application/json")
            });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "k",
            ChatModel = "deepseek-v4.1-flash",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var result = await client.AskAsync("q", "s", 100, new System.Collections.Generic.List<ChatMessage>());

        Assert.Equal("Готовый ответ.", result.Content);
        Assert.DoesNotContain("подумаю", result.Content);
    }

    [Fact]
    public async Task CheckLlmConnectionDetailed_ReportsSteps_AndRetriesEmptyContent()
    {
        int chatCalls = 0;
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                if (req.Method == HttpMethod.Get)
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("{\"data\":[{\"id\":\"m1\"}]}") };
                chatCalls++;
                // Нечётные ответы пустые → каждый вызов проверки делает авто-ретрай (A6).
                var content = chatCalls % 2 == 1
                    ? "{\"choices\":[{\"message\":{\"content\":\"\"}}]}"
                    : "{\"choices\":[{\"message\":{\"content\":\"готов\"}}]}";
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(content, Encoding.UTF8, "application/json") };
            });

        var config = new ApiConfig
        {
            ProviderId = "ollama",
            BaseUrl = "http://127.0.0.1:11434/v1",
            ChatModel = "qwen2.5vl:7b",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var steps = await client.CheckLlmConnectionDetailedAsync();
        var (ok, _) = await client.CheckLlmConnectionAsync();

        Assert.Equal(new[] { "URL", "Auth", "Models", "Chat" }, steps.Select(s => s.Name));
        Assert.True(steps.All(s => s.Ok), string.Join(" | ", steps.Select(s => $"{s.Name}:{s.Detail}")));
        // Пустой content при лимите 60 → авто-ретрай с 1024, затем успех (A6).
        Assert.Equal(4, chatCalls); // 2 ретрая detailed + 2 ретрая collapsed-обёртки
        Assert.True(ok);
    }

    [Fact]
    public async Task GetModels_OnError_ReturnsEmpty()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.NotFound)
            { Content = new StringContent("no models") });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "k",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        Assert.Empty(await client.GetModelsAsync());
    }

    [Fact]
    public async Task AskAsync_Streaming_DeltasConcatenated()
    {
        // Стриминг вкл (onDelta != null): запрос несёт "stream":true и
        // "stream_options":{"include_usage":true}; SSE-дельты склеиваются в
        // Content, каждая идёт в onDelta, usage берём из финального чанка.
        var deltas = new System.Collections.Generic.List<string>();
        string? sentJson = null;
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                sentJson = req.Content!.ReadAsStringAsync().Result;
                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(
                        "data: {\"choices\":[{\"delta\":{\"content\":\"При\"}}]}\n" +
                        "data: {\"choices\":[{\"delta\":{\"content\":\"вет\"}}]}\n" +
                        "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]," +
                        "\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":2,\"total_tokens\":7}}\n" +
                        "data: [DONE]\n",
                        Encoding.UTF8,
                        "text/event-stream")
                };
            });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "test-key",
            ChatModel = "test-model",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var result = await client.AskAsync(
            "test question", "system", 50,
            new System.Collections.Generic.List<ChatMessage>(),
            CancellationToken.None,
            deltas.Add);

        Assert.Equal("Привет", result.Content);
        Assert.Equal(new[] { "При", "вет" }, deltas);
        Assert.Equal(7, result.TotalTokens);
        using var doc = System.Text.Json.JsonDocument.Parse(sentJson!);
        Assert.True(doc.RootElement.GetProperty("stream").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
    }

    [Fact]
    public async Task AskAsync_Streaming_NonSseFallback_BuffersNormally()
    {
        // Попросили стрим (onDelta != null), но прокси проигнорировал его и
        // ответил обычным application/json — парсим как раньше: Content
        // заполнен, onDelta не вызван, ошибки нет.
        var deltas = new System.Collections.Generic.List<string>();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"Yes.\"},\"finish_reason\":\"stop\"}]}",
                    Encoding.UTF8,
                    "application/json")
            });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "test-key",
            ChatModel = "test-model",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var result = await client.AskAsync(
            "test question", "system", 50,
            new System.Collections.Generic.List<ChatMessage>(),
            CancellationToken.None,
            deltas.Add);

        Assert.Equal("Yes.", result.Content);
        Assert.Empty(deltas);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task AskAsync_Streaming_Aborted_ReturnsError()
    {
        // Поток оборвался без "data: [DONE]" после непустых дельт — это ошибка,
        // а не «полуответ»: Content пуст, Error заполнен.
        var deltas = new System.Collections.Generic.List<string>();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"При\"}}]}\n" +
                    "data: {\"choices\":[{\"delta\":{\"content\":\"вет\"}}]}\n",
                    Encoding.UTF8,
                    "text/event-stream")
            });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "test-key",
            ChatModel = "test-model",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var result = await client.AskAsync(
            "q", "s", 50,
            new System.Collections.Generic.List<ChatMessage>(),
            CancellationToken.None,
            deltas.Add);

        Assert.NotNull(result.Error);
        Assert.Null(result.Content);
    }

    [Fact]
    public async Task AskAsync_NoDelta_NoStreamField()
    {
        // Регрессия выкл-режима: без onDelta в теле запроса поля "stream"
        // нет вообще (не false — отсутствует).
        string? sentJson = null;
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                sentJson = req.Content!.ReadAsStringAsync().Result;
                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(
                        "{\"choices\":[{\"message\":{\"content\":\"Yes.\"},\"finish_reason\":\"stop\"}]}",
                        Encoding.UTF8,
                        "application/json")
                };
            });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "test-key",
            ChatModel = "test-model",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var result = await client.AskAsync("q", "s", 50, new System.Collections.Generic.List<ChatMessage>());

        Assert.Equal("Yes.", result.Content);
        using var doc = System.Text.Json.JsonDocument.Parse(sentJson!);
        Assert.False(doc.RootElement.TryGetProperty("stream", out _));
    }

    [Fact]
    public async Task AskAsync_Streaming_EmptyStream_GoesEmptyBranch()
    {
        // SSE без единой дельты (сразу [DONE], без finish_reason) уходит в
        // существующую ветку «пустой ответ»: НЕ silent (finish_reason нет),
        // Content null, ошибки нет. maxTokens=1024 — чтобы ветка не ушла в
        // авто-ретрай с поднятым лимитом.
        var deltas = new System.Collections.Generic.List<string>();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent(
                    "data: [DONE]\n",
                    Encoding.UTF8,
                    "text/event-stream")
            });

        var config = new ApiConfig
        {
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "test-key",
            ChatModel = "test-model",
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
        var logger = new LoggingService(Path.Combine(Path.GetTempPath(), "bsb_test"));
        var client = new OpenAiClient(config, logger, handler.Object);

        var result = await client.AskAsync(
            "q", "s", 1024,
            new System.Collections.Generic.List<ChatMessage>(),
            CancellationToken.None,
            deltas.Add);

        Assert.Null(result.Content);
        Assert.False(result.IsSilent);
        Assert.Null(result.Error);
        Assert.Empty(deltas);
    }

    private static LoggingService TestLogger() =>
        new(Path.Combine(Path.GetTempPath(), "bsb_test"));

    // Мок-ответ 200 с обычным content — ни один авто-ретрай не срабатывает,
    // запрос ровно один. Тело запроса складывается в sentJson для проверок.
    private static Mock<HttpMessageHandler> CaptureChatHandler(Action<string?> sentJson)
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                sentJson(req.Content!.ReadAsStringAsync().Result);
                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(
                        "{\"choices\":[{\"message\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}",
                        Encoding.UTF8, "application/json")
                };
            });
        return handler;
    }

    // Провайдер с заданным ReasoningEffort (custom-запись побеждает built-in в Resolve).
    private static ApiConfig ChatConfig(string model, string? overrideEffort, string? profileEffort = null)
    {
        var profile = new LlmProviderProfile
        {
            Id = "test-effort",
            Name = "Test",
            Protocol = "openai-chat",
            BaseUrl = "https://test.example.com/v1",
            AuthKind = "bearer"
        };
        if (profileEffort != null) profile.ReasoningEffort = profileEffort;
        return new ApiConfig
        {
            ProviderId = "test-effort",
            CustomProviders = { profile },
            BaseUrl = "https://test.example.com/v1",
            ApiKey = "test-key",
            ChatModel = model,
            ReasoningEffortOverride = overrideEffort,
            RequestTimeoutSeconds = 5,
            MaxRetries = 0
        };
    }

    [Fact]
    public async Task AskAsync_ReasoningEffort_EmptyOverride_NotSent()
    {
        // Override "" = «не слать поле reasoning вообще», даже если профиль хочет effort.
        string? sentJson = null;
        var handler = CaptureChatHandler(j => sentJson = j);
        var config = ChatConfig("deepseek-v4", overrideEffort: "", profileEffort: "medium");
        var client = new OpenAiClient(config, TestLogger(), handler.Object);

        await client.AskAsync("q", "s", 800, new List<ChatMessage>());

        Assert.NotNull(sentJson);
        using var doc = System.Text.Json.JsonDocument.Parse(sentJson!);
        Assert.False(doc.RootElement.TryGetProperty("reasoning", out _));
    }

    [Fact]
    public async Task AskAsync_ReasoningEffort_High_Sent()
    {
        string? sentJson = null;
        var handler = CaptureChatHandler(j => sentJson = j);
        var config = ChatConfig("deepseek-v4", overrideEffort: "high");
        var client = new OpenAiClient(config, TestLogger(), handler.Object);

        await client.AskAsync("q", "s", 800, new List<ChatMessage>());

        Assert.NotNull(sentJson);
        using var doc = System.Text.Json.JsonDocument.Parse(sentJson!);
        Assert.Equal("high", doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
    }

    [Fact]
    public async Task AskAsync_ReasoningEffort_NullOverride_UsesProfile()
    {
        // Override null (дефолт) = берём ReasoningEffort из профиля провайдера.
        string? sentJson = null;
        var handler = CaptureChatHandler(j => sentJson = j);
        var config = ChatConfig("deepseek-v4", overrideEffort: null, profileEffort: "medium");
        var client = new OpenAiClient(config, TestLogger(), handler.Object);

        await client.AskAsync("q", "s", 800, new List<ChatMessage>());

        Assert.NotNull(sentJson);
        using var doc = System.Text.Json.JsonDocument.Parse(sentJson!);
        Assert.Equal("medium", doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
    }

    [Fact]
    public async Task AskAsync_ReasoningEffort_NonReasoningModel_NotSent()
    {
        // Даже с override="high" поле reasoning не шлём не-reasoning модели.
        string? sentJson = null;
        var handler = CaptureChatHandler(j => sentJson = j);
        var config = ChatConfig("qwen2.5vl:7b", overrideEffort: "high", profileEffort: "medium");
        var client = new OpenAiClient(config, TestLogger(), handler.Object);

        await client.AskAsync("q", "s", 800, new List<ChatMessage>());

        Assert.NotNull(sentJson);
        using var doc = System.Text.Json.JsonDocument.Parse(sentJson!);
        Assert.False(doc.RootElement.TryGetProperty("reasoning", out _));
    }

    [Fact]
    public async Task AskAsync_MaxTokens_Respected()
    {
        // MaxResponseTokens из Advanced доезжает до тела запроса как max_tokens.
        var appConfig = new AppConfig();
        appConfig.Advanced.MaxResponseTokens = 800;
        string? sentJson = null;
        var handler = CaptureChatHandler(j => sentJson = j);
        var config = ChatConfig("qwen2.5vl:7b", overrideEffort: null);
        var client = new OpenAiClient(config, TestLogger(), handler.Object);

        await client.AskAsync("q", "s", appConfig.Advanced.MaxResponseTokens, new List<ChatMessage>());

        Assert.NotNull(sentJson);
        using var doc = System.Text.Json.JsonDocument.Parse(sentJson!);
        Assert.Equal(800, doc.RootElement.GetProperty("max_tokens").GetInt32());
    }
}
