using System;
using System.Collections.Generic;
using System.Linq;

namespace BrainstormBuddy;

/// <summary>
/// bb059: единый статический каталог настроек со стабильными id — источник для
/// поиска в окне настроек, подсветки по deeplink'у (OpenSettingsAndHighlight)
/// и агентских инструментов settings_search/settings_open.
///
/// Данные только навигационные: ресурс-ключи локализации, имя контрола и
/// алиасы. Значений настроек (API-ключи, URL, промпты, пути) здесь нет и не
/// должно появляться — каталог отдаёт наружу исключительно метаданные.
///
/// Стабильный <see cref="SettingsCatalogEntry.Id"/> формирует deeplink
/// "buddy://settings/&lt;id&gt;"; id не меняется при переименовании заголовков —
/// меняется только ресурс-ключ.
/// </summary>
public sealed record SettingsCatalogEntry(
    /// <summary>Стабильный id: "&lt;область&gt;.&lt;поле&gt;" ("ui.maxanswerchars").</summary>
    string Id,
    /// <summary>Ресурс-ключ заголовка поля (L_*).</summary>
    string TitleKey,
    /// <summary>Ресурс-ключ заголовка вкладки/секции (L_Tab_*).</summary>
    string SectionKey,
    /// <summary>Ресурс-ключ подсказки/описания (L_*); может совпадать с TitleKey.</summary>
    string DescriptionKey,
    /// <summary>x:Name контрола в SettingsWindow.xaml для точной подсветки.</summary>
    string ControlName,
    /// <summary>Дополнительные слова для поиска (ru+en), кроме id/заголовка.</summary>
    string[] Aliases)
{
    /// <summary>Deeplink на эту настройку.</summary>
    public string Link => SettingsCatalog.LinkPrefix + Id;
}

public static partial class SettingsCatalog
{
    /// <summary>URI-схема deeplink'а настройки: buddy://settings/&lt;id&gt;.</summary>
    public const string LinkPrefix = "buddy://settings/";
    public const string FileRootsSettingId = "voice.fileroots";
    private const string ControlIdPrefix = "control.";

    /// <summary>Человекочитаемая подсказка-ссылка в тексте ошибки инструмента.</summary>
    public static string LinkFor(string settingId) => LinkPrefix + settingId;

    private static SettingsCatalogEntry E(
        string id, string titleKey, string sectionKey, string descriptionKey,
        string controlName, params string[] aliases)
        => new(id, titleKey, sectionKey, descriptionKey, controlName, aliases);

    // Hand-curated stable ids and keywords. Additional settings use their XAML control names.
    private static readonly SettingsCatalogEntry[] Curated =
    {
        // ---- API / LLM ----
        E("api.provider", "L_SetApi_ProviderLabel", "L_Tab_Api", "L_SetApi_PrivacyHint",
            "LlmProviderCombo", "llm", "api", "провайдер", "provider", "подключение", "connection"),
        E("api.chatmodel", "L_SetApi_ChatModelLabel", "L_Tab_Api", "L_SetApi_ModelExample",
            "ChatModelCombo", "модель", "model", "чат", "chat", "llm"),
        E("api.baseurl", "L_SetApi_BaseUrlLabel", "L_Tab_Api", "L_SetApi_BaseUrlExample",
            "ActiveBaseUrlBox", "адрес", "url", "endpoint", "сервер", "server"),
        E("api.apikey", "L_SetNav_ApiKey", "L_Tab_Api", "L_SetApi_ApiKeyHint",
            "ApiKeyPwdBox", "api key", "ключ API", "ключ провайдера"),
        E("api.ratelimit", "L_SetApi_RateLimitLabel", "L_Tab_Api", "L_SetApi_RateLimitLabel",
            "RateLimitBox", "rate limit", "задержка", "частота запросов", "requests"),
        // ---- Prompts and main chat ----
        E("llm.prompt", "L_SetLlm_PresetsTitle", "L_Tab_Prompts", "L_SetLlm_PresetsHint",
            "PromptEditor", "промпт", "prompt", "промпты", "prompts", "шаблон", "preset", "пресет", "llm"),
        E("llm.stream", "L_StreamLlm", "L_Tab_Overlay", "L_StreamLlmHint",
            "StreamLlmCheck", "стриминг", "streaming", "stream", "поток", "llm"),
        E("llm.history", "L_SetLlm_HistorySizeLabel", "L_Tab_Overlay", "L_SetLlm_HistorySizeNote",
            "HistorySizeSlider", "история чата", "chat history", "контекст", "context", "llm"),
        E("llm.maxtokens", "L_SetLlm_MaxTokensLabel", "L_Tab_Overlay", "L_SetLlm_MaxTokensText",
            "MaxTokensBox", "токены", "токен", "tokens", "token", "max tokens",
            "лимит ответа", "длина ответа", "llm"),
        E("llm.mergemicloopback", "L_SetLlm_MergeMicLoop", "L_Tab_Overlay", "L_TT_MergeMicLoop",
            "MergeMicLoopbackCheck", "merge speaker and microphone", "смешивание аудио", "объединять микрофон и динамик"),
        // BB-079: делегирование и голосовой системный промпт живут на вкладке «Промпты».
        E("voice.delegation", "L_SetVoice_DelegationMode", "L_Tab_Prompts", "L_SetVoice_Hint",
            "VoiceDelegationModeCombo", "делегирование", "delegation", "delegate_to_main_llm"),
        E("voice.sysinstructions", "L_SetVoice_SysInstructions", "L_Tab_Prompts", "L_SetVoice_Hint",
            "VoiceSystemInstructionsBox", "инструкции", "instructions", "промпт", "prompt", "системный",
            "промпты", "prompts"),
        // 2.77.0: основной системный промпт и дополнение к блоку инструментов.
        E("llm.coreprompt", "L_SetPt_CoreSystemPrompt", "L_Tab_Prompts", "L_SetPt_CoreSystemPromptHint",
            "CoreSystemPromptBox", "основной системный промпт", "core system prompt",
            "системный промпт", "идентичность", "identity", "core prompt", "prompts", "промпты"),
        E("llm.toolsaddendum", "L_SetPt_ToolsPromptAddendum", "L_Tab_Prompts", "L_SetPt_ToolsPromptAddendumHint",
            "ToolsPromptAddendumBox", "дополнение к промпту инструментов", "tools prompt addendum",
            "промпт инструментов", "дополнение промпта", "prompts", "промпты"),
        E("llm.toolspreview", "L_SetPt_ToolsPromptPreview", "L_Tab_Prompts", "L_SetPt_ToolsPromptAddendumHint",
            "ToolsPromptPreview", "предпросмотр инструментов", "tools preview",
            "available tools", "доступные инструменты", "список инструментов", "prompts", "промпты"),

        // ---- Audio / STT ----
        E("audio.endpoint", "L_SetAudio_EndpointModeLabel", "L_Tab_Audio", "L_SetAudio_EndpointModeHint",
            "EndpointModeCombo", "аудио", "audio", "пауза", "тишина", "speech", "голос"),
        E("audio.mic", "L_SetAudio_MicLabel", "L_Tab_Audio", "L_SetAudio_MicTestHint",
            "MicDeviceCombo", "микрофон", "microphone", "mic", "звук", "audio"),
        E("audio.speaker", "L_SetAudio_SpeakerLabel", "L_Tab_Audio", "L_SetAudio_EndpointModeHint",
            "SpeakerDeviceCombo", "динамик", "speaker", "loopback", "звук", "audio"),
        E("audio.rms", "L_SetAudio_RmsLabel", "L_Tab_Audio", "L_SetAudio_RmsHint",
            "RmsSlider", "rms", "rms threshold", "microphone sensitivity", "mic sensitivity", "noise threshold",
            "порог rms", "rms порог", "порог микрофона", "порог громкости", "чувствительность микрофона"),
        E("stt.engine", "L_SetStt_EngineLabel", "L_Tab_LocalStt", "L_SetStt_EngineApplyNote",
            "SttEngineCombo", "stt", "распознавание", "speech recognition", "движок", "engine", "голос"),

        // ---- Overlay / UI ----
        E("ui.opacity", "L_SetOvl_OpacityLabel", "L_Tab_Overlay", "L_TT_OvlOpacity",
            "OpacitySlider", "оверлей", "overlay", "прозрачность", "opacity"),
        E("ui.alwaysontop", "L_SetOvl_AlwaysOnTop", "L_Tab_Overlay", "L_SetOvl_AlwaysOnTopHint",
            "AlwaysOnTopCheck", "always on top", "topmost", "поверх всех окон", "поверх других окон"),
        E("ui.position", "L_SetOvl_PositionLabel", "L_Tab_Overlay", "L_SetOvl_PositionLabel",
            "PositionCombo", "позиция", "position", "расположение", "экран", "screen"),
        E("ui.remembergeometry", "L_SetOvl_RememberGeometry", "L_Tab_Overlay", "L_SetOvl_RememberGeometry",
            "RememberWindowGeometryCheck", "remember window size", "запоминать размер окна"),
        E("ui.compatibilityborder", "L_SetOvl_CompatBorder", "L_Tab_Overlay", "L_SetOvl_CompatBorder",
            "ShowCompatibilityBorderCheck", "border", "рамка", "compatibility", "совместимость"),
        E("ui.clickthrough", "L_SetOvl_ClickThrough", "L_Tab_Overlay", "L_SetOvl_ClickThrough",
            "ClickThroughCheck", "click through", "пропускать клики"),
        E("ui.timings", "L_SetOvl_TechLine", "L_Tab_Overlay", "L_SetOvl_TechLine",
            "ShowTimingLineCheck", "answer timings", "тайминги ответа"),
        E("ui.questiontimings", "L_SetOvl_QTechLine", "L_Tab_Overlay", "L_SetOvl_QTechLine",
            "ShowQuestionTimingLineCheck", "question timings", "тайминги вопроса"),
        E("ui.sessionstats", "L_SetOvl_SessionStats", "L_Tab_Overlay", "L_SetOvl_SessionStats",
            "ShowSessionStatsCheck", "session stats", "статистика встречи", "footer"),
        E("ui.livetokenrate", "L_SetOvl_LiveTokenRate", "L_Tab_Overlay", "L_SetOvl_LiveTokenRateHint",
            "ShowLiveTokenRateCheck", "скорость генерации", "ток/с", "tok/s", "token rate",
            "tokens per second", "generation speed", "скорость ответа", "скорость вывода"),
        E("ui.steering", "L_SetOvl_Steering", "L_Tab_Overlay", "L_SetOvl_SteeringHint",
            "SteeringEnabledCheck", "подмешивать", "подмешать", "подмешивание", "реплики",
            "уточнения", "steering",
            "mix speech", "подмешивание реплик", "вставить реплику в ответ",
            "рулить ответом", "перебить", "steer", "interrupt"),
        E("ui.meetingsources", "L_SetOvl_ShowMeetingSources", "L_Tab_Overlay", "L_SetOvl_ShowMeetingSourcesHint",
            "ShowMeetingSourcesCheck", "meeting sources", "источники встреч"),
        E("ui.engineermode", "L_SetOvl_EngineerMode", "L_Tab_Overlay", "L_SetOvl_EngineerModeHint",
            "EngineerModeCheck", "engineer mode", "инженерный режим"),
        E("ui.fontsize", "L_SetOvl_FontSizeLabel", "L_Tab_Overlay", "L_SetOvl_FontSizeLabel",
            "FontSizeSlider", "шрифт", "font", "размер текста", "font size"),
        E("ui.messagegap", "L_Ui_MessageGap", "L_Tab_Overlay", "L_Ui_MessageGapHint",
            "MessageGapSlider", "message gap", "message spacing", "bubble gap", "интервал между сообщениями", "зазор между сообщениями"),
        E("ui.answercollapselines", "L_Ui_AnswerCollapseLines", "L_Tab_Overlay", "L_Ui_AnswerCollapseLinesHint",
            "AnswerCollapseLinesBox", "строки", "строк", "lines", "сворачивать", "спойлер",
            "spoiler", "collapse", "expand", "длинные ответы", "long answers", "развернуть"),
        E("ui.theme", "L_Theme", "L_Tab_Overlay", "L_Theme",
            "ThemeCombo", "тема", "theme", "оформление"),
        E("ui.language", "L_Language", "L_Tab_Overlay", "L_Language",
            "LanguageCombo", "язык", "language", "локализация", "localization"),
        E("ui.voicetimings", "L_SetOvl_VoiceStageTimings", "L_Tab_Overlay", "L_SetOvl_VoiceStageTimings",
            "ShowVoiceStageTimingsCheck", "тайминги", "timings", "stt", "llm", "tts",
            "стадии", "секунды", "latency"),

        // ---- Karaoke ----
        E("karaoke.enabled", "L_SetKar_Enable", "L_Tab_Karaoke", "L_SetKar_Enable",
            "KaraokeEnabledCheck", "караоке", "karaoke", "телесуфлёр", "teleprompter"),
        E("karaoke.position", "L_SetKar_Position", "L_Tab_Karaoke", "L_SetKar_Position",
            "KaraokePositionCombo", "полоса", "strip", "позиция", "position"),
        E("karaoke.fontsize", "L_SetKar_FontSize", "L_Tab_Karaoke", "L_SetKar_FontSize",
            "KaraokeFontSizeSlider", "караоке шрифт", "karaoke font", "размер шрифта", "font size"),
        E("karaoke.maxlines", "L_SetKar_MaxLines", "L_Tab_Karaoke", "L_SetKar_MaxLines",
            "KaraokeMaxLinesSlider", "строки", "lines", "видимых строк", "visible lines"),
        E("karaoke.preview", "L_SetKar_Preview", "L_Tab_Karaoke", "L_SetKar_Preview",
            "KaraokePreviewButton", "предпросмотр", "preview", "тест"),

        // ---- Hotkeys ----
        E("hotkeys.toggleoverlay", "L_SetHK_ToggleOverlay", "L_Tab_Hotkeys", "L_SetHK_Modifiers",
            "ToggleVisibilityHotkeyBox", "горячие клавиши", "hotkeys", "hotkey", "клавиши",
            "клавиша", "сочетание", "shortcut", "бинды", "keys"),
        E("hotkeys.tray", "L_HK_ShowTray", "L_Tab_Hotkeys", "L_SetHK_Modifiers",
            "ShowTrayIconHotkeyBox", "горячие клавиши", "hotkeys", "hotkey", "клавиши",
            "трей", "tray", "иконка", "keys"),

        // ---- Screen OCR ----
        E("ocr.engine", "L_SetOcr_Engine", "L_Tab_ScreenOcr", "L_SetOcr_EngineHint",
            "ScreenOcrEngineCombo", "ocr", "экран", "screen", "распознавание экрана", "text recognition"),
        E("ocr.interval", "L_SetOcr_Interval", "L_Tab_ScreenOcr", "L_SetOcr_HotkeyNote",
            "ScreenOcrPollSlider", "ocr interval", "интервал", "poll", "опрос"),
        E("ocr.threshold", "L_SetOcr_Threshold", "L_Tab_ScreenOcr", "L_SetOcr_Threshold",
            "ScreenOcrThresholdSlider", "порог", "threshold", "изменения", "change"),
        E("ocr.once", "L_SetOcr_OnceLabel", "L_Tab_ScreenOcr", "L_SetOcr_HotkeyNote",
            "ScreenOcrOnceBtn", "распознать сейчас", "recognize now", "once", "разово"),
        E("ocr.autoanswer", "L_SetOcr_AutoAnswer", "L_Tab_ScreenOcr", "L_SetOcr_HotkeyNote",
            "ScreenOcrAutoAnswerCheck", "ocr answer", "ответ через llm", "автоответ", "auto answer"),

        // ---- Memory ----
        E("memory.enabled", "L_Mem_Enabled", "L_Tab_Memory", "L_Mem_EnabledHint",
            "MemoryEnabledCheck", "память", "memory", "факты", "facts", "buddy memory"),
        E("memory.modelmode", "L_Mem_ModelMode", "L_Tab_Memory", "L_Mem_ModelHint",
            "MemoryModelModeCombo", "модель памяти", "memory model", "model"),
        E("memory.model", "L_Mem_Model", "L_Tab_Memory", "L_Mem_ModelHint",
            "MemoryModelCombo", "модель", "model", "память", "memory"),
        E("memory.autobudget", "L_Mem_AutoBudget", "L_Tab_Memory", "L_Mem_AutoBudgetHint",
            "MemoryAutoBudgetSlider", "токены памяти", "memory tokens", "tokens", "контекст памяти"),
        E("memory.extrasearchbudget", "L_Mem_ExtraSearchBudget", "L_Tab_Memory", "L_Mem_ExtraSearchBudgetHint",
            "MemoryExtraBudgetSlider", "дополнительный поиск", "extra search", "budget", "бюджет поиска"),
        E("memory.builtintools", "L_Mem_BuiltinTools", "L_Tab_Memory", "L_Mem_BuiltinToolsHint",
            "MemoryBuiltinToolsCheck", "инструменты", "tools", "поиск модели", "self search"),
        E("memory.extraction", "L_Mem_ExtractIntensity", "L_Tab_Memory", "L_Mem_ExtractIntensityHint",
            "MemoryIntensityCombo", "интенсивность", "intensity", "извлечение", "extraction"),
        E("memory.retention", "L_Mem_Retention", "L_Tab_Memory", "L_Mem_RetentionDaysHint",
            "MemoryRetentionCombo", "хранение памяти", "memory retention", "retention", "срок"),
        E("memory.project", "L_Mem_Project", "L_Tab_Memory", "L_Mem_ProjectAddHint",
            "MemoryProjectCombo", "проект", "project", "область", "scope"),
        E("memory.meetingsearchscope", "L_Mem_MeetingSearchScope", "L_Tab_Memory", "L_Mem_MeetingSearchScopeHint",
            "MeetingSearchScopeCombo", "область поиска", "сфера поиска", "все встречи",
            "all meetings", "meeting scope", "global chat", "общий чат", "scope", "область"),

        // ---- Voice (Omni) ----
        E("voice.baseurl", "L_SetVoice_BaseUrl", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceBaseUrlBox", "voice", "голос", "omni", "websocket", "вебсокет", "realtime"),
        E("voice.apikey", "L_SetVoice_ApiKey", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceApiKeyPwdBox", "voice key", "голосовой ключ", "api key", "omni"),
        E("voice.checkws", "L_SetVoice_CheckWs", "L_Tab_Voice", "L_SetVoice_Hint",
            "CheckVoiceWsBtn", "проверить", "check", "websocket", "probe", "проверка связи"),
        E("voice.protocol", "L_SetVoice_Protocol", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceProtocolCombo", "протокол", "protocol", "openai", "gemini", "realtime"),
        E("voice.model", "L_SetVoice_Model", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceModelCombo", "модель", "model", "realtime", "голосовая модель"),
        E("voice.name", "L_SetVoice_VoiceName", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceNameCombo", "голос", "voice", "тембр", "alloy"),
        E("voice.ctxbudget", "L_SetVoice_CtxBudget", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceContextBudgetSlider", "контекст", "context", "токены", "tokens", "бюджет"),
        E(Tools.BuddyPermissionSettingsTarget.MainChatConsent, "L_MainChatAllTools", "L_Tab_Permissions", "L_MainChatAllToolsHint",
            "BuddyAllowAllMainChatToolsCheck", "главный чат", "главного чата", "разрешить все", "без подтверждения",
            "main chat", "allow all", "skip prompts"),
        E("voice.toolspolicy", "L_SetBuddyTools_Section", "L_Tab_Permissions", "L_Permission_Intro",
            "BuddyVoicePolicyCombo", "инструменты", "tools", "политика", "policy", "ask", "allow"),
        E("web.search", "L_Web_Title", "L_Tab_Permissions", "L_Web_Intro",
            "XmlStockSectionTitle", "xmlstock", "веб-поиск", "интернет", "web search", "internet", "google", "яндекс", "yandex", "wordstat"),
        E("web.connection", "L_Web_Connect", "L_Tab_Permissions", "L_Web_Privacy",
            "XmlStockConnectionExpander", "ключ xmlstock", "подключить google", "подключить яндекс", "xmlstock api key"),
        E("web.mode", "L_Web_Mode", "L_Tab_Permissions", "L_Web_ModeRequestHint",
            "XmlStockModeCombo", "выключить платный поиск", "автоматический поиск", "paid web search mode", "paid search off"),
        E("web.source", "L_Web_Source", "L_Tab_Permissions", "L_Web_SourceAuto",
            "XmlStockSourceCombo", "поисковая система", "источник веб-поиска", "search engine", "default web source"),
        E("web.budget", "L_Web_Budget", "L_Tab_Permissions", "L_Web_BudgetHint",
            "XmlStockBudgetExpander", "лимит", "лимит поиска", "расходы на поиск", "search budget", "search limit"),
        E("web.budget.task", "L_Web_TaskRequests", "L_Tab_Permissions", "L_Web_BudgetHint",
            "XmlStockTaskRequestsBox", "запросов на задачу", "requests per task"),
        E("web.budget.dayrequests", "L_Web_DayRequests", "L_Tab_Permissions", "L_Web_BudgetHint",
            "XmlStockDayRequestsBox", "дневной лимит запросов", "daily request limit"),
        E("web.budget.monthrequests", "L_Web_MonthRequests", "L_Tab_Permissions", "L_Web_BudgetHint",
            "XmlStockMonthRequestsBox", "месячный лимит запросов", "monthly request limit"),
        E("web.budget.dayrubles", "L_Web_DayRubles", "L_Tab_Permissions", "L_Web_BudgetHint",
            "XmlStockDayRublesBox", "дневной денежный лимит", "daily ruble limit"),
        E("web.budget.monthrubles", "L_Web_MonthRubles", "L_Tab_Permissions", "L_Web_BudgetHint",
            "XmlStockMonthRublesBox", "месячный денежный лимит", "monthly ruble limit"),
        E("web.probe", "L_Web_Probe", "L_Tab_Permissions", "L_Web_ProbeHint",
            "XmlStockProbeExpander", "проверить доступ xmlstock", "xmlstock probe", "test search"),
        E("web.prices", "L_Web_Rates", "L_Tab_Permissions", "L_Web_RateHint",
            "XmlStockRatesExpander", "верхняя цена", "цена за запрос", "tariff", "per-request price"),
        E("web.balance", "L_Web_BalanceLabel", "L_Tab_Permissions", "L_Web_BalanceUnknown",
            "XmlStockBalanceText", "баланс xmlstock", "остаток на счету", "provider balance"),
        E("web.aioverview", "L_Web_AllowAi", "L_Tab_Permissions", "L_Web_AiHint",
            "XmlStockGoogleAiCheck", "ai overview", "ии-обзор google", "надбавка google"),
        E("web.turbo", "L_Web_AllowTurbo", "L_Tab_Permissions", "L_Web_TurboHint",
            "XmlStockTurboCheck", "турбо", "яндекс turbo", "yandex live turbo"),
        E("web.filters", "L_Web_Filters", "L_Tab_Permissions", "L_Web_FilterHint",
            "XmlStockFiltersExpander", "регион поиска", "язык поиска", "устройство поиска", "период поиска", "search filters", "search region"),
        E("web.fallback", "L_Web_Fallback", "L_Tab_Permissions", "L_Web_FallbackHint",
            "XmlStockFallbackCheck", "бесплатный поиск", "запасной поиск", "free fallback", "free web search"),
        E("voice.mainpolicy", "L_SetBuddyTools_MainPolicy", "L_Tab_Permissions", "L_TT_MainPolicy",
            "BuddyMainPolicyCombo", "main llm policy", "политика llm", "инструменты llm"),
        E("permissions.externaldata", "L_ExternalDataShortcuts", "L_Tab_Permissions", "L_ExternalDataShortcutsHint",
            "BuddyExternalDataShortcutsCheck", "внешние данные", "external data", "telegram", "прокрутка", "подтверждение", "поисковый запрос", "site search"),
        E("permissions.assistantsettings", "L_AssistantSettings", "L_Tab_Permissions", "L_AssistantSettingsHint",
            "BuddyAssistantSettingsCheck", "самонастройка", "изменение настроек", "edit settings", "settings_update_safe"),
        E("voice.memorypolicy", "L_SetBuddyTools_MemoryPolicy", "L_Tab_Permissions", "L_Permission_Intro",
            "BuddyMemoryPolicyCombo", "память политика", "memory policy", "memory_save"),
        E(FileRootsSettingId, "L_SetBuddyTools_FileRoots", "L_Tab_Permissions", "L_SetBuddyTools_FileRootsTip",
            "BuddyFileRootsBox", "корни", "roots", "file_read", "file_write", "file roots",
            "разрешённые папки", "разрешенные папки", "allowed folders", "workspace folders",
            "directories", "path-outside-roots"),
        E("voice.desktopobservation", "L_SetBuddyTools_DesktopObservation", "L_Tab_Permissions", "L_Permission_Intro",
            "BuddyDesktopObservationCheck", "рабочий стол", "desktop", "окна", "windows", "observe"),
        E("voice.desktopcontrol", "L_SetBuddyTools_DesktopControl", "L_Tab_Permissions", "L_Permission_Intro",
            "BuddyDesktopControlCheck", "управление окнами", "desktop control", "клики", "clicks",
            "desktop_click", "type", "esc"),
        E("voice.commands", "L_SetBuddyTools_VoiceCommands", "L_Tab_Voice", "L_SetNav_RepeatedEditor",
            "BuddyVoiceCommandsList", "голосовые команды", "voice commands", "команда", "shortcut"),
        E("voice.oscommands", "L_SetBuddyTools_OsCommands", "L_Tab_Permissions", "L_Permission_Intro",
            "BuddyOsCommandsCheck", "os", "команды ос", "system", "shell", "os_commands",
            "запуск приложений", "os_command", "os.command", "os-access-disabled",
            "python", "команды", "commands"),
        E("voice.oscommandallowlist", "L_SetBuddyTools_OsCommandAllowlist", "L_Tab_Permissions",
            "L_SetBuddyTools_OsCommandAllowlistTip", "BuddyOsCommandAllowlistBox",
            "allowlist", "allowlist команд", "allowed_commands", "python", "pytest", "git",
            "разрешённые команды", "command-not-allowed"),
        E("voice.oscommandtimeout", "L_SetBuddyTools_OsCommandTimeout", "L_Tab_Permissions",
            "L_SetBuddyTools_OsCommandTimeoutTip", "BuddyOsCommandTimeoutBox",
            "timeout", "таймаут", "секунды", "seconds", "лимит времени",
            "os_command_timeout", "command timeout"),
        E("voice.oscommandoutputlimit", "L_SetBuddyTools_OsCommandOutputLimit", "L_Tab_Permissions",
            "L_SetBuddyTools_OsCommandOutputLimitTip", "BuddyOsCommandOutputBox",
            "вывод", "output", "stdout", "stderr", "лимит вывода", "output limit",
            "обрезан", "truncated", "символы", "chars"),
        E("voice.filereadmaxlines", "L_SetBuddyTools_FileReadMaxLines", "L_Tab_Permissions",
            "L_SetBuddyTools_FileReadMaxLinesTip", "BuddyFileReadMaxLinesBox",
            "file_read", "чтение файла", "file read", "строки", "lines", "max lines",
            "лимит строк", "head"),
        E("voice.filegrepmaxmatches", "L_SetBuddyTools_FileGrepMaxMatches", "L_Tab_Permissions",
            "L_SetBuddyTools_FileGrepMaxMatchesTip", "BuddyFileGrepMaxMatchesBox",
            "file_grep", "grep", "совпадения", "matches", "limit", "поиск в файлах",
            "лимит совпадений"),
        E("voice.filegrepmaxfiles", "L_SetBuddyTools_FileGrepMaxFiles", "L_Tab_Permissions",
            "L_SetBuddyTools_FileGrepMaxFilesTip", "BuddyFileGrepMaxFilesBox",
            "file_grep", "grep", "файлы", "files", "сколько файлов", "max files",
            "глубина поиска", "scan"),
        E("voice.groupoverrides", "L_SetBuddyTools_GroupOverrides", "L_Tab_Permissions", "L_SetNav_RepeatedEditor",
            "BuddyGroupOverridesList", "группы", "groups", "переопределения", "override"),
        E("voice.tooloverrides", "L_SetBuddyTools_ToolOverrides", "L_Tab_Permissions", "L_SetNav_RepeatedEditor",
            "BuddyToolOverridesList", "переопределение инструмента", "tool override", "tool_id"),
        E("voice.effectivepolicies", "L_SetBuddyTools_EffectivePolicies", "L_Tab_Permissions", "L_SetBuddyTools_EffectivePoliciesHint",
            "BuddyEffectivePoliciesExpander", "эффективные", "effective", "источник", "source",
            "матрица", "matrix"),
        E("voice.startupmemory", "L_SetVoice_LoadStartupMemory", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceLoadStartupMemoryCheck", "память", "memory", "факты", "facts", "встречи", "meetings"),
        E("voice.mic", "L_SetVoice_MicDevice", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceMicDeviceCombo", "микрофон", "microphone", "mic", "устройство"),
        E("voice.listenmode", "L_SetVoice_ListenMode", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceListenModeCombo", "прослушивание", "listen", "loopback", "встреча", "звук встречи"),
        E("voice.loopgate", "L_SetVoice_LoopGate", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceLoopGateCheck", "loopback gate", "гейт", "самослышимость", "эхо"),
        E("voice.bargein", "L_SetVoice_BargeIn", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceBargeInCheck", "barge", "перебивание", "прерывание", "interrupt"),
        E("voice.dsp", "L_SetVoice_Dsp", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceDspCheck", "aec", "эхоподавление", "dsp", "колонки"),
        E("voice.subtitles", "L_SetVoice_Subtitles", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceShowSubtitlesCheck", "субтитры", "subtitles", "титры"),
        E("voice.hiddenfromcapture", "L_SetVoice_HiddenFromCapture", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceHiddenFromCaptureCheck", "стелс", "stealth", "захват экрана", "capture", "скрыть окно"),
        E("voice.windowopacity", "L_SetVoice_WindowOpacity", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceWindowOpacitySlider", "прозрачность", "opacity", "прозрачное окно", "transparent"),
        E("voice.particlemode", "L_ParticleMode", "L_Tab_Voice", "L_ParticleMixed",
            "VoiceParticleModeCombo", "слова", "фразы", "фигуры", "частицы", "particles", "head", "words", "голова", "voice_show_words"),
        E("voice.facetheme", "L_SetVoice_FaceTheme", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceFaceThemeCombo", "тема головы", "face theme", "сфера", "sphere", "неон", "neon",
            "цвет головы"),
        E("voice.transport", "L_SetVoice_Transport", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceTransportCombo", "транспорт", "transport", "режим", "mode", "local",
            "локальный", "облако", "cloud", "omni"),
        E("voicel.sttpath", "L_SetVoiceL_SttPath", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceLocalSttPathBox", "gigaam", "stt", "модель", "model", "onnx",
            "распознавание", "speech recognition", "локальный stt"),
        E("voicel.endpointms", "L_SetVoiceL_EndpointMs", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceLocalEndpointSlider", "тишина", "silence", "endpointer", "endpoint",
            "конец фразы", "пауза"),
        E("voicel.llmurl", "L_SetVoiceL_LlmUrl", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceLocalLlmUrlBox", "локальная llm", "local llm", "url", "сервер",
            "server", "endpoint", "lm studio", "llamacpp"),
        E("voicel.llmmodel", "L_SetVoiceL_LlmModel", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceLocalLlmModelCombo", "модель", "model", "локальная llm", "local llm",
            "qwen", "llama"),
        E("voicel.ttsengine", "L_SetVoiceL_TtsEngine", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceLocalTtsEngineCombo", "tts", "озвучка", "синтез", "speech",
            "silero", "локальный tts"),
        E("voicel.modelsdir", "L_SetVoiceL_ModelsDir", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceLocalTtsModelsDirBox", "модели", "models", "каталог", "folder", "путь",
            "path", "onnx"),
        E("voicel.voicepreset", "L_SetVoiceL_VoicePreset", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceLocalTtsVoicePresetCombo", "голос", "voice", "тембр", "preset", "speaker",
            "клонирование", "clone", "референс"),
        E("voicel.speed", "L_SetVoiceL_Speed", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceLocalTtsSpeedSlider", "скорость", "speed", "темп речи", "speech rate"),
        E("voicel.lifecycle", "L_SetVoiceL_LifecycleSection", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceLocalTtsUnloadOnCloseCheck", "выгрузка", "unload", "vram", "память",
            "gpu", "простой", "idle"),
        E("voicel.checktts", "L_SetVoiceL_CheckTts", "L_Tab_Voice", "L_SetVoice_Hint",
            "VoiceLocalTtsPreviewBtn", "проверить", "check", "озвучка", "preview",
            "прослушать", "tts", "тест"),
        E("voicel.reasoningeffort", "L_SetVoiceL_ReasoningEffort", "L_Tab_Voice",
            "L_SetVoiceL_ReasoningEffort", "VoiceLocalLlmReasoningEffortCombo",
            "reasoning", "effort", "рассужден", "thinking", "глубина", "gpt-oss"),
        E("voicel.hwlimits", "L_SetVoiceL_HwLimits", "L_Tab_Voice", "L_SetVoiceL_HwLimits",
            "VoiceHardwareAnchor", "gpu", "видеокарта", "cpu", "потоки", "threads", "ram",
            "память", "лимит", "железо", "onnx"),
        E("voicel.cpupercent", "L_SetVoiceL_CpuPercent", "L_Tab_Voice", "L_SetVoiceL_HwLimits",
            "VoiceLocalCpuPercentSlider", "cpu", "процент", "загрузка", "percent", "throttle"),
        E("voicel.maxram", "L_SetVoiceL_MaxRam", "L_Tab_Voice", "L_SetVoiceL_HwLimits",
            "VoiceLocalMaxRamCombo", "ram", "память", "лимит", "memory", "озу"),

        // ---- MCP and chat tool-loop limits ----
        E("mcp.enabled", "L_Mcp_Enable", "L_Tab_Mcp", "L_Mcp_Hint",
            "McpEnabledCheck", "mcp", "агенты", "agents", "инструменты", "tools"),
        E("mcp.chatmaxsteps", "L_Mcp_ChatMaxSteps", "L_Tab_Limits", "L_Mcp_ChatMaxStepsHint",
            "ChatMaxStepsBox", "шаги", "steps", "max steps", "лимит шагов", "tool loop",
            "цикл инструментов", "search steps"),
        E("mcp.chatmaxactiveseconds", "L_Mcp_ChatMaxActiveSeconds", "L_Tab_Limits",
            "L_Mcp_ChatMaxActiveSecondsHint", "ChatMaxActiveSecondsBox",
            "таймаут", "timeout", "секунды", "seconds", "время поиска", "active seconds",
            "лимит времени", "search time"),
        E("mcp.chatmaxtokens", "L_Mcp_ChatMaxTokens", "L_Tab_Limits", "L_Mcp_ChatMaxTokensHint",
            "ChatMaxTokensBox", "токены", "tokens", "бюджет", "budget", "расход",
            "лимит токенов", "search budget"),
        // ---- Расписания (bb059: редактор и журнал фоновых заданий) ----
        E("routines.editor", "L_Routine_Task", "L_Tab_Routines", "L_Routine_Desc",
            "RoutineEditorPanel", "расписания", "routines", "routine", "задание",
            "планировщик", "scheduler", "утренний бриф", "morning brief", "cron"),
        E("routines.schedule", "L_Routine_Schedule", "L_Tab_Routines", "L_Routine_TimeTip",
            "RoutineScheduleKindCombo", "расписание", "schedule", "ежедневно", "daily",
            "дни недели", "weekdays", "интервал", "interval"),
        E("routines.time", "L_SetNav_RoutineTime", "L_Tab_Routines", "L_Routine_TimeTip",
            "RoutineTimeBox", "время запуска", "run time", "час", "hour", "hh:mm",
            "06:00", "точное время"),
        E("routines.limits", "L_Routine_MaxSteps", "L_Tab_Routines", "L_Routine_Timeout",
            "RoutineMaxStepsBox", "лимит шагов", "max steps", "лимиты задания"),
        E("routines.timeout", "L_Routine_Timeout", "L_Tab_Routines", "L_Routine_Timeout",
            "RoutineTimeoutBox", "таймаут", "timeout", "секунды", "seconds",
            "время выполнения", "лимит времени"),
        E("routines.tools", "L_Routine_Tools", "L_Tab_Routines", "L_Routine_Desc",
            "RoutineToolsPanel", "инструменты", "tools", "разрешённые инструменты",
            "routine tools", "os_command", "file_read", "tool picker", "tool selector",
            "выбор инструментов", "чек-лист инструментов", "tool checklist",
            "список инструментов задания"),
        E("routines.allowalltools", "L_Routine_AllowAllTools", "L_Tab_Routines", "L_Routine_AllowAllToolsTip",
            "RoutineAllowAllToolsBtn", "разрешить все", "allow all", "все инструменты",
            "every tool", "allow all tools"),
        E("routines.paidsearch", "L_RoutinePaidSearch_Title", "L_Tab_Routines", "L_RoutinePaidSearch_BudgetHint",
            "RoutinePaidSearchPanel", "платный поиск", "paid search", "xmlstock",
            "лимиты поиска", "routine paid search"),
        E("routines.runs", "L_Routine_RunLog", "L_Tab_Routines", "L_Routine_RunOutputTip",
            "RoutineRunsList", "журнал", "log", "запуски", "runs", "результат",
            "output", "история запусков"),

        // ---- Telegram ----

        E("telegram.token", "L_Tg_TokenLabel", "L_Tab_Telegram", "L_Tg_TokenHint",
            "TelegramTokenBox", "токен", "token", "бот", "telegram", "bot", "телеграм"),
        E("telegram.parsemode", "L_Tg_ParseModeLabel", "L_Tab_Telegram", "L_TT_TgParseMode",
            "TelegramParseModeCombo", "parse", "разметка", "rich", "html", "markdown",
            "формат сообщений"),
        E("telegram.allowmediasend", "L_Tg_AllowMediaSend", "L_Tab_Permissions", "L_Tg_TokenHint",
            "TelegramAllowMediaSendCheck", "медиа", "media", "фото", "photo", "документы",
            "вложения", "send"),
    };

    public static readonly IReadOnlyList<SettingsCatalogEntry> All = [.. Curated, .. FieldEntries()];

    private static readonly Dictionary<string, SettingsCatalogEntry> ById =
        All.ToDictionary(entry => entry.Id, StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, SettingsCatalogEntry> ByControl = IndexControls();

    private static Dictionary<string, SettingsCatalogEntry> IndexControls()
    {
        var result = new Dictionary<string, SettingsCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in All)
        {
            result.Add(entry.ControlName, entry);
            if (AlternateControl(entry.ControlName) is { } alternate)
                result.Add(alternate, entry);
            if (CollectionControl(entry.ControlName) is { } collection)
                result.Add(collection, entry);
        }
        return result;
    }

    /// <summary>Совместимость со старыми ссылками оверлея: "llm", "stt",
    /// "overlay", "voice", "outputlimit". Новые ссылки — только id каталога.</summary>
    private static readonly Dictionary<string, string> LegacyTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["llm"] = "api.provider",
        ["stt"] = "stt.engine",
        ["overlay"] = "ui.answercollapselines",
        ["voice"] = "voice.baseurl",
        ["outputlimit"] = "ui.answercollapselines",
        // 2.73.0: MaxAnswerChars убран из UI — старые deeplink'и и имя контрола
        // ведут на построчный спойлер, который пришёл ему на замену.
        ["ui.maxanswerchars"] = "ui.answercollapselines",
        ["control.maxanswercharsbox"] = "ui.answercollapselines",
        ["maxanswercharsbox"] = "ui.answercollapselines",
        ["control.showlivetokencheck"] = "ui.livetokenrate",
        ["roots"] = "voice.fileroots",
    };

    /// <summary>Резолв любого target'а ссылки: стабильный id, имя контрола или
    /// legacy-ключ. Возвращает запись каталога либо null.</summary>
    public static SettingsCatalogEntry? Resolve(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        var key = WithoutLinkPrefix(target.Trim());
        return ResolveExact(key) ?? (LegacyTargets.TryGetValue(key, out var id) ? ById[id] : null);
    }

    private static string WithoutLinkPrefix(string key) =>
        key.StartsWith(LinkPrefix, StringComparison.OrdinalIgnoreCase) ? key[LinkPrefix.Length..] : key;

    private static SettingsCatalogEntry? ResolveExact(string key)
    {
        if (Tools.BuddyPermissionSettingsTarget.TryGetSpace(key, out var projectId))
            return E(Tools.BuddyPermissionSettingsTarget.ForSpace(projectId)!, "L_MCS_AllowlistLabel", "L_MCS_TabTitle",
                "L_MCS_AllowlistTt", "ToolAllowlistBox");
        if (ById.TryGetValue(key, out var entry)) return entry;
        // Exact control aliases also work for controls with a curated canonical id.
        var name = key.StartsWith(ControlIdPrefix, StringComparison.OrdinalIgnoreCase) ? key[ControlIdPrefix.Length..] : key;
        return ByControl.GetValueOrDefault(name);
    }

    /// <summary>Поиск по id/имени контрола/алиасам (без локализованных строк —
    /// тексты матчатся на стороне вызывающего через ресурсы). Возвращает
    /// записи с весом (меньше = релевантнее), отсортированные.</summary>
    public static IReadOnlyList<(SettingsCatalogEntry Entry, int Score)> Search(string query)
        => Search(query, resolveResource: null);

    /// <summary>
    /// AND-поиск по статическим метаданным. Точный id или имя контрола адресует одно поле;
    /// затем учитываем точный заголовок, алиасы и частичные совпадения.
    /// </summary>
    public static IReadOnlyList<(SettingsCatalogEntry Entry, int Score)> Search(
        string query, Func<string, string?>? resolveResource)
    {
        var text = query?.Trim();
        if (string.IsNullOrEmpty(text)) return [];
        if (Resolve(text) is { } exact) return [(exact, 0)];

        var terms = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var hits = new List<(SettingsCatalogEntry Entry, int Score)>();
        foreach (var entry in All)
        {
            var title = resolveResource?.Invoke(entry.TitleKey);
            var section = resolveResource?.Invoke(entry.SectionKey);
            var description = resolveResource?.Invoke(entry.DescriptionKey);
            var alternate = AlternateControl(entry.ControlName);
            bool MetadataMatches(string term) => Contains(entry.Id, term) || Contains(entry.ControlName, term)
                || Contains(alternate, term) || entry.Aliases.Any(alias => Contains(alias, term));

            int score;
            if (string.Equals(title, text, StringComparison.OrdinalIgnoreCase)) score = 1;
            else if (entry.Aliases.Contains(text, StringComparer.OrdinalIgnoreCase)) score = 2;
            else if (terms.All(term => Contains(title, term))) score = 3;
            else if (terms.All(MetadataMatches)) score = 4;
            else if (terms.All(term => MetadataMatches(term) || Contains(title, term)
                || Contains(section, term) || Contains(description, term))) score = 5;
            else continue;

            hits.Add((entry, score));
        }
        // Стабильный порядок для одноимённых настроек и одинаковых алиасов.
        return hits.OrderBy(hit => hit.Score).ToArray();
    }

    private static bool Contains(string? value, string term) =>
        value?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
}
