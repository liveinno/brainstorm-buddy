using BrainstormBuddy.Config;

namespace BrainstormBuddy.Ai;

/// <summary>
/// Сохранённое состояние чат-провайдера: ключ, модель и effort на конкретный
/// ProviderId. Хранится в <c>ApiConfig.ProviderStates</c> (config.json) — при
/// переключении провайдера настройки каждого вендора сохраняются и потом
/// восстанавливаются (сессии и перезапуски переживает как обычный конфиг).
/// <see cref="Endpoint"/> — нормализованный BaseUrl, под который ключ сохранялся:
/// ключ возвращается только если эндпоинт провайдера тот же (ключи не «переезжают»
/// на чужой адрес).
/// </summary>
public sealed class ChatProviderState
{
    public string ProviderId { get; set; } = "";
    /// <summary>Нормализованный (trim + без хвостого '/') BaseUrl на момент сохранения.</summary>
    public string Endpoint { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string ChatModel { get; set; } = "";
    public List<string> CatalogModels { get; set; } = [];
    /// <summary>Копия Api.ReasoningEffortOverride на момент ухода с провайдера
    /// (null = «по профилю», "" = не слать поле reasoning).</summary>
    public string? ReasoningEffort { get; set; }
    /// <summary>refresh_token подписки ChatGPT/Codex — тоже привязан к эндпоинту.</summary>
    public string CodexRefreshToken { get; set; } = "";
}

/// <summary>Запись MRU-списка «недавние пары провайдер/модель» (ApiConfig.RecentModels).</summary>
public sealed class RecentModelEntry
{
    public string ProviderId { get; set; } = "";
    public string Model { get; set; } = "";
}


/// <summary>
/// Переключение чат-провайдера с сохранением состояния каждого вендора.
/// Плоские поля ApiConfig (ProviderId/BaseUrl/ApiKey/ChatModel/ReasoningEffortOverride)
/// остаются «активными» — их читают все существующие транспорты
/// (OpenAiClient, AgentOrchestrator, голосовой клиент и т.д.), поэтому переключение
/// обратно совместимо и действует на следующие запросы; уже отправленные запросы
/// не затрагиваются (заголовки копируются в HttpRequestMessage на отправке).
/// Используется и настройками (SettingsWindow), и быстрым выбором в оверлее
/// (ChatModelPicker) — одинаковый фолбэк модели и restore-ключей.
/// </summary>
public static class ChatProviderSwitcher
{
    /// <summary>ProviderId, под которым хранить состояние: явный ProviderId,
    /// а для старых конфигов без него — id профиля, выведенный из BaseUrl.</summary>
    public static string EffectiveProviderId(ApiConfig api)
        => !string.IsNullOrWhiteSpace(api.ProviderId)
            ? api.ProviderId
            : (LlmProviderRegistry.Resolve(api).Id ?? "");

    /// <summary>URL, на который сейчас реально ушли бы запросы (BaseUrl конфига
    /// либо профиля — та же логика, что OpenAiClient.EndpointUrl).</summary>
    public static string EffectiveBaseUrl(ApiConfig api)
        => !string.IsNullOrWhiteSpace(api.BaseUrl)
            ? api.BaseUrl
            : (LlmProviderRegistry.Resolve(api).BaseUrl ?? "");

    /// <summary>Нормализованный эндпоинт для сравнений «тот же адрес».</summary>
    public static string NormalizeEndpoint(string? url)
        => ApiConfig.NormalizeEndpointUrl(url);

    public static bool SameEndpoint(string? a, string? b)
        => string.Equals(NormalizeEndpoint(a), NormalizeEndpoint(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Сохранённое состояние провайдера (null — провайдер ещё не настраивался).</summary>
    public static ChatProviderState? FindState(ApiConfig api, string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId) || api.ProviderStates == null) return null;
        return api.ProviderStates.FirstOrDefault(s =>
            string.Equals(s.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Разовая инициализация из существующего конфига: активному провайдеру без
    /// записи создаётся состояние из текущих плоских полей. Идемпотентно и НЕ
    /// клобберит уже сохранённые состояния (старые config.json без ProviderStates
    /// получают ровно одну запись — под активного провайдера).
    /// </summary>
    public static void EnsureSeeded(ApiConfig api)
    {
        api.ProviderStates ??= new List<ChatProviderState>();
        var id = EffectiveProviderId(api);
        if (string.IsNullOrWhiteSpace(id) || FindState(api, id) != null) return;
        api.ProviderStates.Add(Snapshot(api, id));
    }

    /// <summary>
    /// Запомнить текущие плоские поля под указанным ProviderId (вызывается ПЕРЕД
    /// сменой провайдера, пока ApiKey/ChatModel ещё принадлежат уходящему).
    /// </summary>
    public static void Stash(ApiConfig api, string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return;
        api.ProviderStates ??= new List<ChatProviderState>();
        var snap = Snapshot(api, providerId);
        var idx = api.ProviderStates.FindIndex(s =>
            string.Equals(s.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            var previous = api.ProviderStates[idx];
            if (SameEndpoint(previous.Endpoint, snap.Endpoint) && previous.ApiKey == snap.ApiKey)
                snap.CatalogModels = previous.CatalogModels ?? [];
            api.ProviderStates[idx] = snap;
        }
        else api.ProviderStates.Add(snap);
    }

    /// <summary>Stash под тем провайдером, который сейчас активен.</summary>
    public static void StashCurrent(ApiConfig api) => Stash(api, EffectiveProviderId(api));

    private static ChatProviderState Snapshot(ApiConfig api, string providerId) => new()
    {
        ProviderId = providerId,
        Endpoint = NormalizeEndpoint(EffectiveBaseUrl(api)),
        ApiKey = api.ApiKey ?? "",
        ChatModel = api.ChatModel ?? "",
        ReasoningEffort = api.ReasoningEffortOverride,
        CodexRefreshToken = api.CodexRefreshToken ?? "",
    };

    /// <summary>Размер MRU-списка в пикере моделей.</summary>
    public const int MaxRecentModels = 5;

    /// <summary>Нормализованный MRU: уникальные пары (ProviderId OrdinalIgnoreCase +
    /// Model Ordinal), непустые, не более <see cref="MaxRecentModels"/>, свежие первыми.
    /// Чтение не мутирует конфиг — запись поддерживает инвариант сама.</summary>
    public static IReadOnlyList<RecentModelEntry> RecentModels(ApiConfig api)
    {
        var clean = new List<RecentModelEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in api.RecentModels ?? Enumerable.Empty<RecentModelEntry>())
        {
            var pid = e?.ProviderId?.Trim() ?? "";
            var model = e?.Model?.Trim() ?? "";
            if (pid.Length == 0 || model.Length == 0) continue;
            if (!seen.Add(pid + "\n" + model)) continue;
            clean.Add(new RecentModelEntry { ProviderId = pid, Model = model });
            if (clean.Count == MaxRecentModels) break;
        }
        return clean;
    }

    /// <summary>Отметить текущую активную пару провайдер/модель как использованную:
    /// переносится в голову MRU, дубли (по паре, OrdinalIgnoreCase) схлопываются,
    /// список режется до <see cref="MaxRecentModels"/>. Пустая модель — не MRU-событие.</summary>
    public static void RecordRecentModel(ApiConfig api)
    {
        var providerId = EffectiveProviderId(api);
        var model = api.ChatModel?.Trim() ?? "";
        if (providerId.Length == 0 || model.Length == 0) return;
        api.RecentModels ??= new List<RecentModelEntry>();
        api.RecentModels.RemoveAll(e =>
            string.Equals(e.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.Model, model, StringComparison.OrdinalIgnoreCase));
        api.RecentModels.Insert(0, new RecentModelEntry { ProviderId = providerId, Model = model });
        if (api.RecentModels.Count > MaxRecentModels)
            api.RecentModels.RemoveRange(MaxRecentModels, api.RecentModels.Count - MaxRecentModels);
    }

    /// <summary>True, если пара входит в MRU (для дедупликации каталога пикера).</summary>
    public static bool IsRecentPair(ApiConfig api, string? providerId, string? model)
        => !string.IsNullOrWhiteSpace(providerId) && !string.IsNullOrWhiteSpace(model)
           && RecentModels(api).Any(e =>
               string.Equals(e.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)
               && string.Equals(e.Model, model, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Полное переключение активного провайдера: stash уходящего → ProviderId/
    /// BaseUrl нового → restore его сохранённых ключа/модели/effort (или фолбэк
    /// по профилю). <paramref name="model"/> — явный выбор модели (оверлей);
    /// null — восстановить сохранённую либо взять фолбэк провайдера.
    /// </summary>
    public static LlmProviderProfile? SwitchTo(ApiConfig api, string providerId, string? model = null)
    {
        var currentId = EffectiveProviderId(api);
        Stash(api, currentId);
        if (string.Equals(currentId, providerId, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(model)) api.ChatModel = model.Trim();
            RecordRecentModel(api);
            return LlmProviderRegistry.Resolve(api);
        }
        api.ProviderId = providerId;
        var profile = LlmProviderRegistry.FindById(providerId, api.CustomProviders);
        if (!string.IsNullOrWhiteSpace(profile?.BaseUrl))
            api.BaseUrl = profile.BaseUrl;
        else if (FindState(api, providerId) is { Endpoint: { Length: > 0 } ep })
            api.BaseUrl = ep; // у custom без BaseUrl в профиле — адрес из сохранённого состояния
        Restore(api, profile, model);
        RecordRecentModel(api);
        return profile;
    }

    /// <summary>
    /// Восстановление состояния выбранного провайдера в плоские поля.
    /// Ключ и refresh_token возвращаются ТОЛЬКО если эндпоинт совпадает с тем,
    /// под который они сохранялись, — ключ одного вендора никогда не уходит
    /// на адрес другого. Без состояния ключ очищается (то же правило).
    /// Модель: явный выбор → сохранённая (при том же эндпоинте) → фолбэк профиля.
    /// Effort: сохранённый override либо null («по профилю») — уходящий override
    /// одного провайдера не подделывает effort другого.
    /// </summary>
    public static void Restore(ApiConfig api, LlmProviderProfile? profile, string? model = null)
    {
        var state = FindState(api, profile?.Id ?? api.ProviderId);
        var endpoint = EffectiveBaseUrl(api);
        bool sameEndpoint = state != null && SameEndpoint(state.Endpoint, endpoint);
        api.ApiKey = sameEndpoint ? state!.ApiKey : "";
        api.CodexRefreshToken = sameEndpoint ? state!.CodexRefreshToken : "";
        api.ChatModel = !string.IsNullOrWhiteSpace(model) ? model.Trim()
            : (sameEndpoint && !string.IsNullOrWhiteSpace(state!.ChatModel)) ? state.ChatModel
            : DefaultChatModel(api, profile);
        api.ReasoningEffortOverride = state?.ReasoningEffort;
    }

    /// <summary>
    /// Фолбэк модели при переключении без сохранённой: первый пресет профиля;
    /// локальный провайдер без пресетов — рабочий дефолт; облачный без пресетов —
    /// пусто (локально-выглядящий ID на облаке невалиден — «not a valid model ID»).
    /// Та же политика, что у вкладки настроек (ApplyProviderSelection).
    /// </summary>
    public static string DefaultChatModel(ApiConfig api, LlmProviderProfile? profile)
    {
        var m = api.ChatModel ?? "";
        var presets = profile?.ModelPresets;
        if (presets is { Count: > 0 })
            return (string.IsNullOrWhiteSpace(m) || !presets.Contains(m)) ? presets[0] : m;
        bool isLocal = LocalModelDiscovery.IsLocalEndpoint(profile?.BaseUrl ?? api.BaseUrl)
                       || profile?.AuthKind == "none";
        if (isLocal)
            return (string.IsNullOrWhiteSpace(m) || m.Contains('/')) ? "deepseek-v4.1-flash" : m;
        if (!string.IsNullOrWhiteSpace(m) && !m.Contains('/') && !m.Contains(':'))
            return ""; // локального вида ID на облачном провайдере невалиден
        return m;
    }

    // ── Reasoning effort ────────────────────────────────────────────────────

    /// <summary>
    /// Effort виден/применим только там, где он реально уедет в запрос:
    /// протокол openai-chat И модель reasoning-типа (та же эвристика, что решает,
    /// слать ли поле reasoning в OpenAiClient). Иначе индикатор и пункты меню
    /// не показываются — без выдуманных возможностей.
    /// </summary>
    public static bool SupportsEffort(LlmProviderProfile? profile, string? model)
        => profile != null
           && profile.Protocol == "openai-chat"
           && !string.IsNullOrWhiteSpace(model)
           && OpenAiClient.IsReasoningModel(model.ToLowerInvariant())
           && EffortOptionsFor(profile).Count > 0;

    /// <summary>
    /// Уровни effort, которые backend провайдера реально принимает. Свой список в
    /// профиле (EffortLevels) перекрывает дефолт; Groq gpt-oss — только
    /// low/medium/high (остальное отклоняет), прочие openai-chat — стандартный
    /// OpenAI-диапазон minimal/low/medium/high/xhigh.
    /// </summary>
    public static IReadOnlyList<string> EffortOptionsFor(LlmProviderProfile? profile)
    {
        if (profile == null || profile.Protocol != "openai-chat") return Array.Empty<string>();
        if (profile.EffortLevels is { Count: > 0 } levels) return levels;
        if (profile.Id == "groq"
            || (profile.BaseUrl ?? "").Contains("api.groq.com", StringComparison.OrdinalIgnoreCase))
            return new[] { "low", "medium", "high" };
        return new[] { "minimal", "low", "medium", "high", "xhigh" };
    }

    /// <summary>Текущий effort для UI: "inherit" (по профилю) | "off" (не слать)
    /// | конкретный уровень. У встроенных провайдеров значение — глобальный
    /// override; у custom-профилей — их собственное поле ReasoningEffort.</summary>
    public static string EffortTagForUi(ApiConfig api, LlmProviderProfile? profile)
    {
        var raw = profile != null && !profile.IsBuiltIn
            ? profile.ReasoningEffort
            : api.ReasoningEffortOverride;
        return raw switch { null => "inherit", "" => "off", var v => v };
    }

    /// <summary>Выбор effort: built-in → Api.ReasoningEffortOverride; custom —
    /// собственное поле профиля (тот же расклад, что у комбо настроек).</summary>
    public static void SetEffort(ApiConfig api, LlmProviderProfile profile, string tag)
    {
        string? value = tag switch { "inherit" => null, "off" => "", var v => v };
        if (profile.IsBuiltIn) api.ReasoningEffortOverride = value;
        else profile.ReasoningEffort = value!;
    }

    /// <summary>Ключ каталога моделей для того же провайдера и адреса. У активного профиля
    /// используется текущее значение, в том числе после смены ключа в настройках.</summary>
    public static string? DiscoveryKey(ApiConfig api, LlmProviderProfile profile)
    {
        var active = EffectiveProviderId(api);
        if (string.Equals(active, profile.Id, StringComparison.OrdinalIgnoreCase)
            && SameEndpoint(EffectiveBaseUrl(api), profile.BaseUrl))
            return string.IsNullOrEmpty(api.ApiKey) ? null : api.ApiKey;
        var state = FindState(api, profile.Id);
        if (state != null && SameEndpoint(state.Endpoint, profile.BaseUrl))
            return string.IsNullOrEmpty(state.ApiKey) ? null : state.ApiKey;
        return null;
    }
}
