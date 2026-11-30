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

public static class SettingsCatalog
{
    /// <summary>URI-схема deeplink'а настройки: buddy://settings/&lt;id&gt;.</summary>
    public const string LinkPrefix = "buddy://settings/";

    /// <summary>Человекочитаемая подсказка-ссылка в тексте ошибки инструмента.</summary>
    public static string LinkFor(string settingId) => LinkPrefix + settingId;

    private static SettingsCatalogEntry E(
        string id, string titleKey, string sectionKey, string descriptionKey,
        string controlName, params string[] aliases)
        => new(id, titleKey, sectionKey, descriptionKey, controlName, aliases);

    /// <summary>Все настройки в стабильном порядке. Записи с отсутствующими
    /// контролами (опциональные вкладки) пропускаются окном при навигации.</summary>
    public static readonly IReadOnlyList<SettingsCatalogEntry> All = new[]
    {
        // ---- API / LLM ----
        E("api.provider", "L_SetApi_ProviderLabel", "L_Tab_Api", "L_SetApi_PrivacyHint",
            "LlmProviderCombo", "llm", "api", "провайдер", "provider", "подключение", "connection"),
        E("api.chatmodel", "L_SetApi_ChatModelLabel", "L_Tab_Api", "L_SetApi_ModelExample",
            "ChatModelCombo", "модель", "model", "чат", "chat", "llm"),
        E("api.baseurl", "L_SetApi_BaseUrlLabel", "L_Tab_Api", "L_SetApi_BaseUrlExample",
            "ActiveBaseUrlBox", "адрес", "url", "endpoint", "сервер", "server"),
        E("api.ratelimit", "L_SetApi_RateLimitLabel", "L_Tab_Api", "L_SetApi_RateLimitLabel",
            "RateLimitBox", "rate limit", "задержка", "частота запросов", "requests"),
        E("llm.prompt", "L_SetLlm_PresetsTitle", "L_Tab_Llm", "L_SetLlm_PresetsHint",
            "PromptEditor", "промпт", "prompt", "шаблон", "preset", "пресет", "llm"),
        E("llm.stream", "L_StreamLlm", "L_Tab_Llm", "L_StreamLlmHint",
            "StreamLlmCheck", "стриминг", "streaming", "stream", "поток", "llm"),
        E("llm.history", "L_SetLlm_HistorySizeLabel", "L_Tab_Llm", "L_SetLlm_HistorySizeNote",
            "HistorySizeSlider", "история чата", "chat history", "контекст", "context", "llm"),
        E("llm.maxtokens", "L_SetLlm_MaxTokensLabel", "L_Tab_Llm", "L_SetLlm_MaxTokensText",
            "MaxTokensBox", "токены", "токен", "tokens", "token", "max tokens",
            "лимит ответа", "длина ответа", "llm"),
        // BB-079: делегирование и голосовой системный промпт живут на вкладке «Промпты».
        E("voice.delegation", "L_SetVoice_DelegationMode", "L_Tab_Llm", "L_SetVoice_Hint",
            "VoiceDelegationModeCombo", "делегирование", "delegation", "delegate_to_main_llm"),
        E("voice.sysinstructions", "L_SetVoice_SysInstructions", "L_Tab_Llm", "L_SetVoice_Hint",
            "VoiceSystemInstructionsBox", "инструкции", "instructions", "промпт", "prompt", "системный"),

        // ---- Audio / STT ----
        E("audio.endpoint", "L_SetAudio_EndpointModeLabel", "L_Tab_Audio", "L_SetAudio_EndpointModeHint",
            "EndpointModeCombo", "аудио", "audio", "пауза", "тишина", "speech", "голос"),
        E("audio.mic", "L_SetAudio_MicLabel", "L_Tab_Audio", "L_SetAudio_MicTestHint",
            "MicDeviceCombo", "микрофон", "microphone", "mic", "звук", "audio"),
        E("audio.speaker", "L_SetAudio_SpeakerLabel", "L_Tab_Audio", "L_SetAudio_EndpointModeHint",
            "SpeakerDeviceCombo", "динамик", "speaker", "loopback", "звук", "audio"),
        E("stt.engine", "L_SetStt_EngineLabel", "L_Tab_LocalStt", "L_SetStt_EngineApplyNote",
            "SttEngineCombo", "stt", "распознавание", "speech recognition", "движок", "engine", "голос"),

        // ---- Overlay / UI ----
        E("ui.opacity", "L_SetOvl_OpacityLabel", "L_Tab_Overlay", "L_SetOvl_OpacityLabel",
            "OpacitySlider", "оверлей", "overlay", "прозрачность", "opacity"),
        E("ui.position", "L_SetOvl_PositionLabel", "L_Tab_Overlay", "L_SetOvl_PositionLabel",
            "PositionCombo", "позиция", "position", "расположение", "экран", "screen"),
        E("ui.fontsize", "L_SetOvl_FontSizeLabel", "L_Tab_Overlay", "L_SetOvl_FontSizeLabel",
            "FontSizeSlider", "шрифт", "font", "размер текста", "font size"),
        E("ui.maxanswerchars", "L_Ui_MaxAnswerChars", "L_Tab_Overlay", "L_Ui_MaxAnswerCharsHint",
            "MaxAnswerCharsBox", "символы", "символ", "characters", "chars", "лимит",
            "ответ", "answer length", "обрезан", "truncated"),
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
        E("voice.toolspolicy", "L_SetBuddyTools_Section", "L_Tab_Voice", "L_SetVoice_Hint",
            "BuddyVoicePolicyCombo", "инструменты", "tools", "политика", "policy", "ask", "allow"),
        E("voice.mainpolicy", "L_SetBuddyTools_MainPolicy", "L_Tab_Voice", "L_SetVoice_Hint",
            "BuddyMainPolicyCombo", "main llm policy", "политика llm", "инструменты llm"),
        E("voice.memorypolicy", "L_SetBuddyTools_MemoryPolicy", "L_Tab_Voice", "L_SetVoice_Hint",
            "BuddyMemoryPolicyCombo", "память политика", "memory policy", "memory_save"),
        E("voice.fileroots", "L_SetBuddyTools_FileRoots", "L_Tab_Voice", "L_SetVoice_Hint",
            "BuddyFileRootsBox", "корни", "roots", "file_read", "file_write", "file roots",
            "папки", "directories", "path-outside-roots"),
        E("voice.desktopobservation", "L_SetBuddyTools_DesktopObservation", "L_Tab_Voice", "L_SetVoice_Hint",
            "BuddyDesktopObservationCheck", "рабочий стол", "desktop", "окна", "windows", "observe"),
        E("voice.desktopcontrol", "L_SetBuddyTools_DesktopControl", "L_Tab_Voice", "L_SetVoice_Hint",
            "BuddyDesktopControlCheck", "управление окнами", "desktop control", "клики", "clicks",
            "desktop_click", "type", "esc"),
        E("voice.commands", "L_SetBuddyTools_VoiceCommands", "L_Tab_Voice", "L_SetVoice_Hint",
            "BuddyVoiceCommandsList", "голосовые команды", "voice commands", "команда", "shortcut"),
        E("voice.oscommands", "L_SetBuddyTools_OsCommands", "L_Tab_Voice", "L_SetVoice_Hint",
            "BuddyOsCommandsCheck", "os", "команды ос", "system", "shell", "os_commands",
            "запуск приложений", "os_command", "os.command", "os-access-disabled",
            "python", "команды", "commands"),
        E("voice.oscommandallowlist", "L_SetBuddyTools_OsCommandAllowlist", "L_Tab_Voice",
            "L_SetBuddyTools_OsCommandAllowlistTip", "BuddyOsCommandAllowlistBox",
            "allowlist", "allowlist команд", "allowed_commands", "python", "pytest", "git",
            "разрешённые команды", "command-not-allowed"),
        E("voice.oscommandtimeout", "L_SetBuddyTools_OsCommandTimeout", "L_Tab_Voice",
            "L_SetBuddyTools_OsCommandTimeoutTip", "BuddyOsCommandTimeoutBox",
            "timeout", "таймаут", "секунды", "seconds", "лимит времени",
            "os_command_timeout", "command timeout"),
        E("voice.oscommandoutputlimit", "L_SetBuddyTools_OsCommandOutputLimit", "L_Tab_Voice",
            "L_SetBuddyTools_OsCommandOutputLimitTip", "BuddyOsCommandOutputBox",
            "вывод", "output", "stdout", "stderr", "лимит вывода", "output limit",
            "обрезан", "truncated", "символы", "chars"),
        E("voice.filereadmaxlines", "L_SetBuddyTools_FileReadMaxLines", "L_Tab_Voice",
            "L_SetBuddyTools_FileReadMaxLinesTip", "BuddyFileReadMaxLinesBox",
            "file_read", "чтение файла", "file read", "строки", "lines", "max lines",
            "лимит строк", "head"),
        E("voice.filegrepmaxmatches", "L_SetBuddyTools_FileGrepMaxMatches", "L_Tab_Voice",
            "L_SetBuddyTools_FileGrepMaxMatchesTip", "BuddyFileGrepMaxMatchesBox",
            "file_grep", "grep", "совпадения", "matches", "limit", "поиск в файлах",
            "лимит совпадений"),
        E("voice.filegrepmaxfiles", "L_SetBuddyTools_FileGrepMaxFiles", "L_Tab_Voice",
            "L_SetBuddyTools_FileGrepMaxFilesTip", "BuddyFileGrepMaxFilesBox",
            "file_grep", "grep", "файлы", "files", "сколько файлов", "max files",
            "глубина поиска", "scan"),
        E("voice.groupoverrides", "L_SetBuddyTools_GroupOverrides", "L_Tab_Voice", "L_SetVoice_Hint",
            "BuddyGroupOverridesList", "группы", "groups", "переопределения", "override"),
        E("voice.tooloverrides", "L_SetBuddyTools_ToolOverrides", "L_Tab_Voice", "L_SetVoice_Hint",
            "BuddyToolOverridesList", "переопределение инструмента", "tool override", "tool_id"),
        E("voice.effectivepolicies", "L_SetBuddyTools_EffectivePolicies", "L_Tab_Voice", "L_SetVoice_Hint",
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
            "VoiceLocalGpuCombo", "gpu", "видеокарта", "cpu", "потоки", "threads", "ram",
            "память", "лимит", "железо", "onnx"),
        E("voicel.cpupercent", "L_SetVoiceL_CpuPercent", "L_Tab_Voice", "L_SetVoiceL_HwLimits",
            "VoiceLocalCpuPercentSlider", "cpu", "процент", "загрузка", "percent", "throttle"),
        E("voicel.maxram", "L_SetVoiceL_MaxRam", "L_Tab_Voice", "L_SetVoiceL_HwLimits",
            "VoiceLocalMaxRamCombo", "ram", "память", "лимит", "memory", "озу"),

        // ---- MCP: бюджет чатового tool-loop (bb059, был жёстко зашит) ----
        E("mcp.enabled", "L_Mcp_Enable", "L_Tab_Mcp", "L_Mcp_Hint",
            "McpEnabledCheck", "mcp", "агенты", "agents", "инструменты", "tools"),
        E("mcp.chatmaxsteps", "L_Mcp_ChatMaxSteps", "L_Tab_Mcp", "L_Mcp_ChatMaxStepsHint",
            "ChatMaxStepsBox", "шаги", "steps", "max steps", "лимит шагов", "tool loop",
            "цикл инструментов", "search steps"),
        E("mcp.chatmaxactiveseconds", "L_Mcp_ChatMaxActiveSeconds", "L_Tab_Mcp",
            "L_Mcp_ChatMaxActiveSecondsHint", "ChatMaxActiveSecondsBox",
            "таймаут", "timeout", "секунды", "seconds", "время поиска", "active seconds",
            "лимит времени", "search time"),
        E("mcp.chatmaxtokens", "L_Mcp_ChatMaxTokens", "L_Tab_Mcp", "L_Mcp_ChatMaxTokensHint",
            "ChatMaxTokensBox", "токены", "tokens", "бюджет", "budget", "расход",
            "лимит токенов", "search budget"),
        // ---- Расписания (bb059: редактор и журнал фоновых заданий) ----
        E("routines.editor", "L_Routine_Task", "L_Tab_Routines", "L_Routine_Desc",
            "RoutineEditorPanel", "расписания", "routines", "routine", "задание",
            "планировщик", "scheduler", "утренний бриф", "morning brief", "cron"),
        E("routines.schedule", "L_Routine_Schedule", "L_Tab_Routines", "L_Routine_TimeTip",
            "RoutineScheduleKindCombo", "расписание", "schedule", "ежедневно", "daily",
            "дни недели", "weekdays", "интервал", "interval"),
        E("routines.time", "L_Routine_Schedule", "L_Tab_Routines", "L_Routine_TimeTip",
            "RoutineTimeBox", "время запуска", "run time", "час", "hour", "hh:mm",
            "06:00", "точное время"),
        E("routines.limits", "L_Routine_MaxSteps", "L_Tab_Routines", "L_Routine_Timeout",
            "RoutineMaxStepsBox", "лимит шагов", "max steps", "лимиты задания"),
        E("routines.timeout", "L_Routine_Timeout", "L_Tab_Routines", "L_Routine_Timeout",
            "RoutineTimeoutBox", "таймаут", "timeout", "секунды", "seconds",
            "время выполнения", "лимит времени"),
        E("routines.tools", "L_Routine_Tools", "L_Tab_Routines", "L_Routine_Desc",
            "RoutineToolsPanel", "инструменты", "tools", "разрешённые инструменты",
            "routine tools", "os_command", "file_read"),
        E("routines.runs", "L_Routine_RunLog", "L_Tab_Routines", "L_Routine_RunOutputTip",
            "RoutineRunsList", "журнал", "log", "запуски", "runs", "результат",
            "output", "история запусков"),

        // ---- Telegram ----

        E("telegram.token", "L_Tg_TokenLabel", "L_Tab_Telegram", "L_Tg_TokenHint",
            "TelegramTokenBox", "токен", "token", "бот", "telegram", "bot", "телеграм"),
        E("telegram.parsemode", "L_Tg_ParseModeLabel", "L_Tab_Telegram", "L_Tg_TokenHint",
            "TelegramParseModeCombo", "parse", "разметка", "rich", "html", "markdown",
            "формат сообщений"),
        E("telegram.allowmediasend", "L_Tg_AllowMediaSend", "L_Tab_Telegram", "L_Tg_TokenHint",
            "TelegramAllowMediaSendCheck", "медиа", "media", "фото", "photo", "документы",
            "вложения", "send"),
    };

    /// <summary>Совместимость со старыми ссылками оверлея: "llm", "stt",
    /// "overlay", "voice", "outputlimit". Новые ссылки — только id каталога.</summary>
    private static readonly Dictionary<string, string> LegacyTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["llm"] = "api.provider",
        ["stt"] = "stt.engine",
        ["overlay"] = "ui.maxanswerchars",
        ["voice"] = "voice.baseurl",
        ["outputlimit"] = "ui.maxanswerchars",
        ["roots"] = "voice.fileroots",
    };

    /// <summary>Резолв любого target'а ссылки: стабильный id, имя контрола или
    /// legacy-ключ. Возвращает запись каталога либо null.</summary>
    public static SettingsCatalogEntry? Resolve(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        var t = target.Trim();
        if (t.StartsWith(LinkPrefix, StringComparison.OrdinalIgnoreCase))
            t = t.Substring(LinkPrefix.Length);
        foreach (var e in All)
            if (string.Equals(e.Id, t, StringComparison.OrdinalIgnoreCase))
                return e;
        foreach (var e in All)
            if (string.Equals(e.ControlName, t, StringComparison.OrdinalIgnoreCase))
                return e;
        if (LegacyTargets.TryGetValue(t, out var id))
            foreach (var e in All)
                if (e.Id == id) return e;
        return null;
    }

    /// <summary>Поиск по id/имени контрола/алиасам (без локализованных строк —
    /// тексты матчатся на стороне вызывающего через ресурсы). Возвращает
    /// записи с весом (меньше = релевантнее), отсортированные.</summary>
    public static IReadOnlyList<(SettingsCatalogEntry Entry, int Score)> Search(string query)
        => Search(query, resolveResource: null);

    /// <summary>Поиск по запросу: стабильный id, имя контрола, алиасы и (если
    /// передан <paramref name="resolveResource"/>) локализованные заголовок,
    /// секция и описание. Запрос разбивается на термы — совпадать должны все
    /// (AND), как в поиске окна настроек. Значений настроек в хейстеке нет:
    /// только метаданные каталога. Вес: 0 — id, 1 — контрол, 2 — алиас,
    /// 3 — локализованный текст.</summary>
    public static IReadOnlyList<(SettingsCatalogEntry Entry, int Score)> Search(
        string query, Func<string, string?>? resolveResource)
    {
        var terms = (query ?? "")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.ToUpperInvariant())
            .Where(t => t.Length > 0)
            .ToArray();
        var hits = new List<(SettingsCatalogEntry, int)>();
        if (terms.Length == 0) return hits;
        foreach (var e in All)
        {
            var id = e.Id.ToUpperInvariant();
            var control = e.ControlName.ToUpperInvariant();
            var aliases = string.Join(" ", e.Aliases).ToUpperInvariant();
            string? localized = null;
            if (resolveResource != null)
            {
                try
                {
                    localized = string.Join(' ',
                            resolveResource(e.TitleKey),
                            resolveResource(e.SectionKey),
                            resolveResource(e.DescriptionKey))
                        .ToUpperInvariant();
                }
                catch { /* словарь недоступен — ищем по метаданным */ }
            }
            var allMatch = terms.All(t =>
                id.Contains(t) || control.Contains(t) || aliases.Contains(t)
                || (localized != null && localized.Contains(t)));
            if (!allMatch) continue;
            int score = terms.All(id.Contains) ? 0
                : terms.All(control.Contains) ? 1
                : terms.All(t => aliases.Contains(t)) ? 2
                : 3;
            hits.Add((e, score));
        }
        hits.Sort((a, b) => a.Item2.CompareTo(b.Item2));
        return hits;
    }
}
