using System.Collections.Generic;

namespace BrainstormBuddy;

public static partial class SettingsCatalog
{
    private static SettingsCatalogEntry F(string section, string control, string title, string? description = null,
        params string[] aliases) => E(ControlIdPrefix + control.ToLowerInvariant(), title, section, description ?? title, control, aliases);

    // Index declarative metadata, not the live WPF tree or instance values. Template editors
    // have a named collection/heading anchor rather than a transient row or selection.
    private static IEnumerable<SettingsCatalogEntry> FieldEntries()
    {
        var section = "L_Tab_Api";
        yield return F(section, "ReasoningEffortCombo", "L_SetApi_ReasoningLabel", "L_SetApi_ReasoningHint");
        yield return F(section, "ProviderNameBox", "L_SetApi_NameLabel", "L_TT_ProviderName");
        yield return F(section, "ProviderBaseUrlBox", "L_SetNav_CustomProviderUrl", "L_TT_ProviderBaseUrl",
            "custom provider url", "адрес своего провайдера");
        yield return F(section, "ProviderProtocolCombo", "L_SetApi_ProtocolLabel", "L_TT_ProviderProtocol");
        yield return F(section, "ProviderAuthCombo", "L_SetApi_AuthLabel", "L_TT_ProviderAuth");
        yield return F(section, "ProviderPresetsBox", "L_SetApi_PresetsLabel", "L_TT_ProviderPresets");
        yield return F(section, "ProviderPrivacyBox", "L_SetApi_PrivacyNoteLabel", "L_TT_ProviderPrivacy");
        yield return F(section, "ProviderHeadersAnchor", "L_SetApi_HeadersLabel", "L_SetNav_RepeatedEditor",
            "http header name", "http header value", "ключ HTTP заголовка", "значение HTTP заголовка", "ProviderHeadersList");
        yield return F(section, "ProviderDiscoveryAnchor", "L_SetApi_DiscoverTitle", "L_SetNav_RepeatedEditor",
            "find provider models", "обнаружение моделей", "DiscoveryItems");
        yield return F(section, "LlmProviderAddBtn", "L_SetApi_AddProviderHint", "L_SetApi_AddProviderHint",
            "custom provider", "свой провайдер");
        yield return F(section, "LlmProviderDuplicateBtn", "L_SetApi_DupProviderHint");
        yield return F(section, "LlmProviderEditPanel", "L_SetApi_CustomTitle", "L_SetApi_CustomTitle",
            "custom provider editor", "настройки своего провайдера");
        yield return F(section, "SavedProvidersPanel", "L_SetApi_SavedProviders", "L_SetApi_SavedProviders",
            "saved providers", "настроенные профили", "быстрый выбор провайдера");
        yield return F(section, "CheckConnectionBtn", "L_CheckConnection", "L_TT_CheckConnection",
            "проверить связь", "check connection", "тест подключения");
        yield return F(section, "LlmSpeedTestBtn", "L_LlmSpeedBtn", "L_TT_LlmSpeed",
            "скорость llm", "llm speed test", "замер llm", "latency test");
        yield return F(section, "FetchModelsBtn", "L_SetApi_FetchModelsHint", "L_TT_ChatModel",
            "обновить модели", "fetch models", "получить список моделей", "refresh model list");
        yield return F(section, "LocalModelsScanBtn", "L_SetApi_ScanLocalBtn", "L_TT_ScanLocalModels",
            "локальные модели", "local models", "найти модели", "scan local models", "список локальных моделей");
        yield return F(section, "ProbeImageSupportBtn", "L_ImgProbeBtn", "L_ImgProbeNote",
            "изображения", "images", "картинки", "vision", "поддержка изображений",
            "image support", "мультимодальная модель", "multimodal", "фото в чат");
        yield return F(section, "LlmProviderDeleteBtn", "L_SetApi_DelProviderHint", "L_SetApi_DelProviderHint",
            "удалить провайдера", "delete provider", "remove provider");
        yield return F(section, "AddHeaderBtn", "L_SetApi_AddHeader", "L_TT_AddHeader",
            "добавить заголовок", "add header", "новый http заголовок");
        yield return F(section, "DiscoveryScanBtn", "L_SetApi_DiscoverScan", "L_TT_DiscoveryScan",
            "сканировать модели", "scan models", "найти модели провайдера", "discover models");

        section = "L_Tab_Prompts";
        yield return F(section, "PresetsList", "L_SetLlm_PresetsTitle");
        yield return F(section, "PresetNameBox", "L_SetLlm_PresetNameLabel", "L_Set_PresetNameHint");
        yield return F(section, "SaveAsNewPromptBtn", "L_SetLlm_SaveAsNew", "L_TT_SaveAsNew",
            "сохранить как новый", "save as new", "копия пресета", "дублировать промпт");
        yield return F(section, "DeletePresetBtn", "L_SetLlm_DeletePreset", "L_TT_DeletePreset",
            "удалить пресет", "delete preset", "удалить промпт", "стереть пресет");
        yield return F(section, "NewEmptyPromptBtn", "L_SetLlm_NewEmpty", "L_TT_NewEmpty",
            "новый промпт", "new prompt", "пустой пресет", "создать пресет");
        yield return F(section, "CoreSystemPromptResetBtn", "L_SetPt_CoreSystemPromptReset", "L_SetPt_CoreSystemPromptReset",
            "сбросить системный промпт", "reset system prompt", "вернуть промпт по умолчанию");
        yield return F(section, "VoiceResetInstructionsBtn", "L_SetVoice_ResetInstructions", "L_SetVoice_ResetInstructions",
            "сбросить инструкции", "reset instructions", "вернуть голосовой промпт");

        section = "L_Tab_Audio";
        yield return F(section, "AudioPresetCombo", "L_SetAudio_PresetLabel", "L_TT_AudioPreset");
        yield return F(section, "CaptureMicField", "L_SetAudio_ListenMic");
        yield return F(section, "SilenceThresholdMsField", "L_SetAudio_SilenceMsLabel", "L_TT_SilenceMs",
            "silence threshold", "порог тишины", "длительность паузы");
        yield return F(section, "MinSpeechMsUiField", "L_SetAudio_MinSpeechLabel", "L_TT_MinSpeech");
        yield return F(section, "PreRollMsUiField", "L_SetAudio_PreRollLabel", "L_TT_PreRoll");
        yield return F(section, "PostRollMsUiField", "L_SetAudio_PostRollLabel", "L_TT_PostRoll");
        yield return F(section, "AutoCalibrateThresholdField", "L_SetAudio_AutoCalibrate", "L_SetAudio_AutoCalibrateHint",
            "auto calibrate threshold", "автокалибровка порога");
        yield return F(section, "MicOnlyField", "L_SetAudio_MicOnly");
        yield return F(section, "VadModeCombo", "L_SetAudio_VadLabel", "L_SetAudio_VadHint");
        yield return F(section, "EnableDebugLogsField", "L_SetAudio_DebugLogs");
        yield return F(section, "MicTestButton", "L_SetAudio_MicTestStart", "L_SetAudio_MicTestStart",
            "проверить микрофон", "mic test", "тест микрофона");

        section = "L_Set_FileTranscribeTab";
        yield return F(section, "SummaryPromptBox", "L_Sum_PromptLabel", "L_Sum_PromptHint",
            "промпт", "prompt", "промпты", "prompts", "саммари", "summary prompt");
        yield return F(section, "OpenFileTranscriptionBtn", "L_Set_FileTranscribeTab", "L_TT_FileTranscription");
        yield return F(section, "SummaryPromptResetBtn", "L_Sum_PromptReset", "L_TT_SummaryReset",
            "сбросить промпт саммари", "reset summary prompt", "вернуть промпт сводки файла");

        section = "L_Tab_LocalStt";
        yield return F(section, "SttAccelCombo", "L_SetStt_AccelLabel", "L_TT_SttAccel");
        yield return F(section, "SttGpuCombo", "L_SetNav_GigaamGpu", "L_TT_SttGpu");
        yield return F(section, "WhisperAccelCombo", "L_SetStt_WhisperAccelLabel", "L_TT_SttAccel");
        yield return F(section, "WhisperGpuCombo", "L_SetNav_WhisperGpu", "L_TT_SttGpu");
        yield return F(section, "SttBaseUrlField", "L_SetStt_RemoteUrlLabel", "L_SetStt_RemoteUrlHint");
        yield return F(section, "SttModelField", "L_SetStt_RemoteModelLabel", "L_SetStt_RemoteModelHint");
        yield return F(section, "SttApiKeyPwdBox", "L_SetStt_RemoteKeyLabel", "L_TT_SttApiKey",
            "stt api key", "ключ API для распознавания речи");
        yield return F(section, "SttCompatCombo", "L_SetStt_CompatLabel", "L_TT_SttCompat");
        yield return F(section, "SpeakerDiarizationEnabledField", "L_SpeakerDiar_Enabled", "L_SpeakerDiar_Hint");
        yield return F(section, "SpeakerBackendCombo", "L_SpeakerDiar_Backend", "L_SpeakerDiar_Backend_Hint");
        yield return F(section, "HwCheckBtn", "L_SetStt_HwCheckBtn", "L_SetStt_HwCheckHint",
            "проверить оборудование", "hardware check", "какое железо", "cpu gpu stt");
        yield return F(section, "SttSpeedTestBtn", "L_SetStt_SpeedTestBtn", "L_SetStt_SpeedTestHint",
            "замерить скорость", "stt speed test", "скорость распознавания");
        yield return F(section, "DockerSettingsPanel", "L_SetStt_DockerTitle", "L_SetStt_DockerDesc",
            "docker", "докер", "контейнер", "container", "gigaam docker", "локальный сервер stt");
        yield return F(section, "SttDownloadBtn", "L_SetStt_GigaamDownloadBtn", "L_SetStt_GigaamDownloadBtn",
            "скачать gigaam", "download gigaam", "загрузить модель stt", "gigaam v3");
        yield return F(section, "GigaamDeleteBtn", "L_SetStt_DeleteModel", "L_TT_GigaamDelete",
            "удалить gigaam", "удалить модель stt", "delete model");
        yield return F(section, "WhisperDownloadBtn", "L_SetStt_WhisperDownloadBtn", "L_SetStt_WhisperDownloadBtn",
            "скачать whisper", "download whisper", "загрузить whisper");
        yield return F(section, "WhisperDeleteBtn", "L_SetStt_DeleteModel", "L_TT_WhisperDelete",
            "удалить whisper", "удалить модель whisper", "delete whisper");
        yield return F(section, "LocalSttStartBtn", "L_SetStt_StartBtn", "L_SetStt_StartBtn",
            "запустить docker", "start container", "запуск stt сервера", "старт контейнера");
        yield return F(section, "LocalSttStopBtn", "L_SetStt_StopBtn", "L_SetStt_StopBtn",
            "остановить docker", "stop container", "остановка stt", "стоп контейнера");
        yield return F(section, "LocalSttRemoveBtn", "L_SetStt_RemoveBtn", "L_TT_LocalSttRemove",
            "удалить контейнер", "remove container", "снести docker");
        yield return F(section, "LocalSttPingBtn", "L_SetStt_PingBtn", "L_TT_LocalSttPing",
            "ping", "проверить stt сервер", "проверка docker", "контейнер отвечает");
        yield return F(section, "LocalSttLogBox", "L_TT_LocalSttLog", "L_TT_LocalSttLog",
            "лог stt", "docker log", "журнал контейнера", "вывод контейнера");

        section = "L_Tab_Voice";
        yield return F(section, "VoiceRubRateBox", "L_SetVoice_RubRate", "L_SetVoice_RubRateTip");
        yield return F(section, "VoiceLocalLlmModeCombo", "L_TT_LlmMode");
        yield return F(section, "VoiceLocalLlmKeyBox", "L_SetVoiceL_LlmKey", "L_TT_LlmKey");
        yield return F(section, "VoiceLocalLlmLoadModelsBtn", "L_SetVoiceL_LoadModels", "L_SetVoiceL_LoadModelsTip",
            "загрузить модели", "load models", "список моделей llm", "обновить список моделей");
        yield return F(section, "VoiceLocalLlmProbeBtn", "L_SetVoiceL_CheckLlm", "L_SetVoiceL_CheckLlm",
            "проверить llm", "check local llm", "тест llm", "probe llm", "проверка локальной llm");
        yield return F(section, "VoiceLocalTtsAccelCombo", "L_SetVoiceL_TtsAccel", "L_TT_TtsAccel");
        yield return F(section, "VoiceLocalGpuCombo", "L_SetVoiceL_GpuDevice", "L_TT_VoiceGpu");
        yield return F(section, "VoiceLocalCpuThreadsCombo", "L_SetVoiceL_CpuThreads", "L_TT_VoiceCpuThreads");
        yield return F(section, "VoiceLocalTtsRefWavBox", "L_SetVoiceL_RefWav", "L_TT_RefWav");
        yield return F(section, "VoiceLocalTtsRefTranscriptBox", "L_SetVoiceL_RefTranscript", "L_SetVoiceL_RefTranscriptTip");
        yield return F(section, "VoiceLocalTtsSileroSpeakerCombo", "L_SetVoiceL_SileroSpeaker", "L_TT_SileroSpeaker");
        yield return F(section, "VoiceLocalTtsIdleSlider", "L_SetVoiceL_IdleUnloadMin", "L_TT_IdleMin");
        yield return F(section, "VoiceLocalTtsPreviewTextBox", "L_SetVoiceL_PreviewTextLabel", "L_TT_PreviewText");
        yield return F(section, "VoiceFactsSlider", "L_SetVoice_Facts", "L_TT_Facts");
        yield return F(section, "VoiceMeetingsSlider", "L_SetVoice_Meetings", "L_TT_Meetings");
        yield return F(section, "VoiceAutoSummaryCheck", "L_SetVoice_AutoSummary");
        yield return F(section, "VoiceLoopTailSlider", "L_SetVoice_LoopTail", "L_TT_LoopTail");
        yield return F(section, "VoiceBargeRmsSlider", "L_SetVoice_BargeRms", "L_TT_BargeRms");
        yield return F(section, "VoiceBargeMinMsSlider", "L_SetVoice_BargeMinMs", "L_TT_BargeMin");
        yield return F(section, "VoiceCopyFromMainBtn", "L_SetVoice_CopyFromMain", "L_SetVoice_CopyFromMainTip",
            "скопировать ключ", "copy key from main", "тот же ключ что в чате", "reuse api key");
        yield return F(section, "VoiceLocalSttRefreshBtn", "L_SetVoiceL_RefreshStatus", "L_SetVoiceL_RefreshStatus",
            "обновить статус", "refresh status", "перечитать статус stt");
        yield return F(section, "VoiceLocalTtsWarmBtn", "L_SetVoiceL_WarmModels", "L_SetVoiceL_WarmModelsTip",
            "прогреть модели", "warm up", "загрузить в память", "preload models");
        yield return F(section, "VoiceLocalTtsUnloadBtn", "L_SetVoiceL_UnloadNow", "L_SetVoiceL_UnloadNowTip",
            "выгрузить модели", "unload models", "освободить vram", "free memory");
        yield return F(section, "VoiceOpenPromptsBtn", "L_SetVoice_OpenPrompts", "L_SetVoice_OpenPromptsTip",
            "открыть промпты", "open prompts", "перейти к промптам");
        yield return F(section, "VoiceParticlePreviewBtn", "L_SetKar_Preview", "L_ParticlePreviewHint",
            "предпросмотр частиц", "particle preview", "анимация голоса", "посмотреть частицы");

        section = "L_Tab_Overlay";
        yield return F(section, "HideTrayIconField", "L_HideTrayIcon", "L_HideTrayIconHint");
        yield return F(section, "StealthProcessNameField", "L_SetOvl_StealthLabel", "L_SetOvl_StealthHint");
        yield return F(section, "PauseResumeMarkerField", "L_Ui_PauseMarkerLabel", "L_Ui_PauseMarkerHint");
        yield return F(section, "BubblePaddingSlider", "L_Ui_BubblePadding", "L_Ui_BubblePaddingHint",
            "bubble padding", "внутренний отступ");
        yield return F(section, "SavePathField", "L_Set_ExportFolderLabel", "L_Set_ExportFolderHint");

        section = "L_Tab_Limits";
        yield return F(section, "LimitsTab", "L_Tab_Limits", "L_Mcp_ChatLimitsHint");

        section = "L_Tab_Karaoke";
        yield return F(section, "KaraokeTextAlignmentField", "L_SetKar_Align", "L_TT_KarAlign");
        yield return F(section, "KaraokeContentAnchorField", "L_SetKar_AnchorLabel", "L_TT_KarAnchor");
        yield return F(section, "KaraokeWidthSlider", "L_SetKar_Width");
        yield return F(section, "KaraokeHeightSlider", "L_SetKar_Height");
        yield return F(section, "KaraokeOpacitySlider", "L_SetKar_Opacity");
        yield return F(section, "KaraokeBgOpacitySlider", "L_SetKar_BgOpacity");
        yield return F(section, "KaraokeSlideSlider", "L_SetKar_SlideMs");
        yield return F(section, "KaraokeFadeSlider", "L_SetKar_FadeMs");
        yield return F(section, "KaraokePaddingSlider", "L_SetKar_Padding");
        yield return F(section, "KaraokeMarginSlider", "L_SetKar_Margin");
        yield return F(section, "KaraokeTextColorField", "L_SetKar_TextColor", "L_TT_ColorHex");
        yield return F(section, "KaraokeAccentColorField", "L_SetKar_MarkerColor", "L_TT_ColorHex");
        yield return F(section, "KaraokeFreshColorField", "L_SetKar_FreshColor", "L_TT_ColorHex");
        yield return F(section, "KaraokeOldLinesColorField", "L_KaraokeOldColor", "L_TT_ColorHex");
        yield return F(section, "KaraokeQuestionColorField", "L_KaraokeQuestionColor", "L_TT_ColorHex");
        yield return F(section, "KaraokeBackgroundColorField", "L_SetKar_BgColor", "L_TT_ColorHex");
        yield return F(section, "KaraokeShowAnswersField", "L_SetKar_ShowAi");
        yield return F(section, "KaraokeShowQuestionsField", "L_SetKar_ShowQuestion");
        yield return F(section, "KaraokeShowUserLinesField", "L_SetKar_ShowMic");
        yield return F(section, "KaraokeHistoryFadeField", "L_KaraokeHistoryFade");
        yield return F(section, "KaraokeMinHistoryOpacitySlider", "L_KaraokeMinHistoryOpacity");
        yield return F(section, "KaraokeHistoryLineCountSlider", "L_KaraokeHistoryLineCount");
        yield return F(section, "KaraokeAgeColorFadeField", "L_SetKar_Gradient");
        yield return F(section, "KaraokeShowMarkerField", "L_SetKar_Marker");
        yield return F(section, "KaraokeShowBackgroundField", "L_SetKar_BgStrip");
        yield return F(section, "KaraokeTextShadowField", "L_SetKar_TextShadow");
        yield return F(section, "KaraokeWordWrapField", "L_SetKar_Wrap");
        yield return F(section, "KaraokeHiddenFromCaptureField", "L_SetKar_StealthCapture");
        yield return F(section, "KaraokeClickThroughField", "L_SetKar_ClickThrough");

        section = "L_Tab_Hotkeys";
        yield return F(section, "ToggleVoiceWindowHotkeyBox", "L_SetHK_ToggleVoice", "L_TT_Hotkey");
        yield return F(section, "ChangeOpacityHotkeyField", "L_SetHK_Opacity", "L_TT_Hotkey");
        yield return F(section, "OpenSettingsHotkeyField", "L_SetHK_OpenSettings", "L_TT_Hotkey");
        yield return F(section, "TogglePauseHotkeyField", "L_SetHK_PauseAudio", "L_TT_Hotkey");
        yield return F(section, "ToggleKaraokeHotkeyField", "L_SetHK_Karaoke", "L_TT_Hotkey");
        yield return F(section, "ToggleScreenOcrHotkeyField", "L_HK_ScreenOcr", "L_TT_Hotkey");
        yield return F(section, "ScreenOcrRecognizeNowHotkeyField", "L_HK_OcrNow", "L_TT_Hotkey");

        section = "L_Tab_Profile";
        yield return F(section, "ResumeSummaryBox", "L_SetProf_SummaryLabel", "L_TT_ResumeSummary");
        yield return F(section, "UserProfileCannotDoField", "L_SetProf_AvoidLabel", "L_TT_Avoid");
        yield return F(section, "ProfileAllScenariosCheck", "L_SetProf_AllScenarios", "L_TT_ProfileAllScenarios",
            "резюме во всех сценариях", "all scenarios", "profile in every scenario");

        section = "L_Tab_Agents";
        yield return F(section, "AgentsIsMultiAgentEnabledField", "L_SetAg_Enable");
        yield return F(section, "ScenarioCombo", "L_SetAg_Scenario", "L_TT_Scenario");
        yield return F(section, "AgentsAddSpecialistBtn", "L_Agent_Add");
        yield return F(section, "ScenarioAgentsList", "L_SetAg_Roles", "L_SetNav_RepeatedEditor",
            "role name", "role prompt", "role model", "имя роли", "промпт роли", "модель роли");

        section = "L_Tab_Mcp";
        yield return F(section, "McpConnectAgentBtn", "L_Mcp_ConnectAgent", "L_Mcp_ConnectAgent",
            "MCP permissions", "подключить агента", "McpIncomingList");
        yield return F(section, "McpAddToolBtn", "L_Mcp_AddTool", "L_Mcp_AddTool",
            "configure MCP server", "подключить MCP сервер");
        yield return F(section, "McpCloudSetupBtn", "L_Mcp_CloudSetup");
        yield return F(section, "McpIncomingAnchor", "L_Mcp_InGroup", "L_SetNav_RepeatedEditor",
            "MCP agent settings", "права MCP агента", "McpIncomingList");
        yield return F(section, "McpOutgoingAnchor", "L_Mcp_OutGroup", "L_SetNav_RepeatedEditor",
            "MCP tool connection", "исходящий MCP сервер", "McpOutgoingList");
        yield return F(section, "McpPendingPanel", "L_Mcp_PendingTitle", "L_Mcp_PendingTitle",
            "ожидают разрешения", "pending mcp clients", "oauth pending");
        yield return F(section, "McpPendingJobsList", "L_Mcp_PendingJobs", "L_Mcp_PendingJobs",
            "незавершённые задачи", "pending jobs", "mcp jobs");
        yield return F(section, "McpCheckPanel", "L_Mcp_CheckTitle", "L_Mcp_CheckTitle",
            "проверка mcp", "mcp check", "диагностика mcp", "mcp selftest");
        yield return F(section, "McpCheckBtn", "L_Mcp_CheckBtn", "L_Mcp_CheckBtn",
            "запустить проверку mcp", "run mcp check", "проверить mcp");
        yield return F(section, "McpCheckReport", "L_TT_McpReport", "L_TT_McpReport",
            "отчёт mcp", "mcp report", "результат проверки mcp");
        yield return F(section, "McpCopyInstructionsBtn", "L_Mcp_CopyInstructions", "L_Mcp_CopyInstructions",
            "инструкции mcp", "copy instructions", "инструкция для агента", "скопировать инструкции");
        yield return F(section, "McpJournalBtn", "L_Mcp_JournalLink", "L_Mcp_JournalLink",
            "журнал mcp", "mcp journal", "история mcp", "лог подключений mcp");

        section = "L_Tab_Permissions";
        yield return F(section, "XmlStockPersonalUrlBox", "L_Web_Url", "L_Web_Url",
            "xmlstock url", "личный url поиска", "search endpoint url");
        yield return F(section, "XmlStockManualConnectionExpander", "L_Web_ManageKey", "L_Web_ManageKey",
            "ввести ключ вручную", "manual api key", "xmlstock key");
        yield return F(section, "XmlStockCredentialServiceCombo", "L_Web_KeySource", "L_Web_KeySource",
            "сервис ключа", "credential service", "google yandex wordstat");
        yield return F(section, "XmlStockUserBox", "L_Web_UserId", "L_Web_UserId",
            "user id xmlstock", "идентификатор пользователя");
        yield return F(section, "XmlStockKeyBox", "L_Web_Key", "L_Web_Key",
            "ключ xmlstock", "xmlstock api key", "search api key");
        yield return F(section, "XmlStockRateKindCombo", "L_Web_RateOperation", "L_Web_RateOperation",
            "вид тарифа", "rate kind", "тариф поиска");
        yield return F(section, "XmlStockPriceBox", "L_Web_MaxPrice", "L_Web_MaxPrice",
            "верхняя цена", "max price", "цена за запрос", "price limit");
        yield return F(section, "XmlStockRateValidityCombo", "L_Web_RateValidFor", "L_Web_RateValidFor",
            "срок тарифа", "rate validity", "на сколько дней цена");
        yield return F(section, "XmlStockGoogleRegionCombo", "L_Web_GoogleRegion", "L_Web_GoogleRegion",
            "регион google", "google region", "регион поиска google");
        yield return F(section, "XmlStockLiveRegionCombo", "L_Web_LiveRegion", "L_Web_LiveRegion",
            "регион яндекса", "yandex region", "регион поиска яндекс");
        yield return F(section, "XmlStockProxyRegionCombo", "L_Web_ProxyRegion", "L_Web_ProxyRegion",
            "регион прокси", "proxy region", "yandex proxy region");
        yield return F(section, "XmlStockGoogleLanguageCombo", "L_Web_GoogleLanguage", "L_Web_GoogleLanguage",
            "язык google", "google language", "язык интерфейса поиска");
        yield return F(section, "XmlStockLiveLanguageCombo", "L_Web_LiveLanguage", "L_Web_LiveLanguage",
            "язык яндекса", "yandex language", "язык поиска яндекс");
        yield return F(section, "XmlStockImageCountryCombo", "L_Web_ImageCountry", "L_Web_ImageCountry",
            "страна картинок", "image country", "регион картинок");
        yield return F(section, "XmlStockDeviceCombo", "L_Web_Device", "L_Web_Device",
            "устройство поиска", "search device", "mobile desktop tablet");
        yield return F(section, "XmlStockPeriodCombo", "L_Web_Period", "L_Web_Period",
            "период поиска", "search period", "свежесть результатов");
        yield return F(section, "XmlStockSafeSearchCheck", "L_Web_SafeSearch", "L_Web_SafeSearch",
            "безопасный поиск", "safe search", "семейный фильтр");
        yield return F(section, "XmlStockSaveUrlBtn", "L_Web_SaveUrl", "L_Web_SaveUrl",
            "сохранить url", "save url", "применить адрес поиска");
        yield return F(section, "XmlStockSavePairBtn", "L_Web_SaveKey", "L_Web_SaveKey",
            "сохранить ключ", "save key", "применить пару ключей", "save credentials");
        yield return F(section, "XmlStockRemoveKeyBtn", "L_Web_RemoveKey", "L_Web_RemoveKey",
            "удалить ключ", "remove key", "стереть ключ xmlstock");
        yield return F(section, "XmlStockStopBtn", "L_Web_Stop", "L_Web_SaveHint",
            "остановить поиск", "stop paid search", "выключить xmlstock");
        yield return F(section, "XmlStockBalanceBtn", "L_Web_BalanceRefresh", "L_Web_BalanceRefresh",
            "обновить баланс", "refresh balance", "проверить баланс", "запросить баланс");
        yield return F(section, "XmlStockProbeServiceCombo", "L_Web_ProbeSource", "L_Web_ServiceChoose",
            "сервис проверки", "probe service", "что проверять");
        yield return F(section, "XmlStockConfirmProbeBtn", "L_Web_ProbeConfirm", "L_Web_ProbeConfirm",
            "запустить проверку", "run probe", "начать проверку", "подтвердить проверку");
        yield return F(section, "XmlStockSaveRateBtn", "L_Web_SaveRate", "L_Web_SaveRate",
            "сохранить тариф", "save rate", "применить цену");
        yield return F(section, "XmlStockRemoveRateBtn", "L_Web_RemoveRate", "L_Web_RemoveRate",
            "удалить тариф", "remove rate", "сбросить цену");
        yield return F(section, "BuddyFileRootsAddBtn", "L_SetBuddyTools_AddFolder", "L_SetBuddyTools_AddFolder",
            "добавить папку", "add folder", "новый корень", "add root", "разрешить папку");
        yield return F(section, "BuddyFileRootsRemoveBtn", "L_SetBuddyTools_RemoveFolder", "L_SetBuddyTools_RemoveFolder",
            "удалить папку", "remove folder", "убрать корень", "запретить папку");

        section = "L_Tab_TaskManager";
        yield return F(section, "TaskManagerTab", "L_Tab_TaskManager", "L_Tab_TaskManagerHint",
            "tasks", "диспетчер задач", "running tasks");

        section = "L_Tab_ScreenOcr";
        yield return F(section, "ScreenOcrEnabledField", "L_OcrEnabled");
        yield return F(section, "ScreenOcrAutoWatchField", "L_OcrAutoWatch", "L_OcrAutoWatchHint");
        yield return F(section, "ScreenOcrShowIndicatorField", "L_OcrShowIndicator");
        yield return F(section, "ScreenOcrMonitorCombo", "L_SetOcr_Monitor", "L_TT_OcrMonitor");
        yield return F(section, "ScreenOcrCooldownSlider", "L_SetOcr_Pause", "L_TT_OcrCooldown");
        yield return F(section, "ScreenOcrMinLenSlider", "L_SetOcr_MinLen", "L_TT_OcrMinLen");
        yield return F(section, "ScreenOcrPreviewBox", "L_TT_OcrPreview", "L_TT_OcrPreview",
            "превью ocr", "ocr preview", "что распознано", "распознанный текст");

        section = "L_Tab_LlmLogs";
        yield return F(section, "EnableFileLoggingField", "L_SetLog_File", "L_SetLog_FileHint");
        yield return F(section, "VerboseLoggingField", "L_SetLog_Verbose", "L_SetLog_VerboseHint");
        yield return F(section, "LogMaxFilesField", "L_SetLog_Rotation", "L_SetLog_RotationHint");
        yield return F(section, "CollectLogsBtn", "L_SetLog_Collect", "L_SetLog_Collect",
            "собрать логи", "collect logs", "логи для поддержки", "support logs", "диагностика");
        yield return F(section, "OpenLogsFolderBtn", "L_TT_OpenLogs", "L_TT_OpenLogs",
            "открыть логи", "open logs", "папка логов", "log folder", "журналы");
        yield return F(section, "OpenConfigFolderBtn", "L_TT_ConfigFolder", "L_TT_ConfigFolder",
            "папка конфигурации", "config folder", "config.json", "папка настроек", "где лежит конфиг");
        yield return F(section, "ClearLlmLogsBtn", "L_SetLog_Clear", "L_TT_ClearLogs",
            "очистить логи", "clear logs", "удалить логи", "стереть журнал");
        yield return F(section, "CopyLlmLogsBtn", "L_SetLog_Copy", "L_TT_CopyLogs",
            "копировать логи", "copy logs", "скопировать журнал");

        section = "L_Tab_History";
        yield return F(section, "MeetingHistoryList", "L_SetPt_History");
        yield return F(section, "OpenMeetingsFolderBtn", "L_TT_MeetingsFolder", "L_TT_MeetingsFolder",
            "папка встреч", "meetings folder", "записи встреч", "открыть встречи", "meeting files");
        yield return F(section, "HistoryDeleteBtn", "L_Hist_DeleteSelected", "L_TT_HistDelete",
            "удалить встречу", "delete meeting", "стереть историю", "удалить запись");

        section = "L_Tab_Memory";
        yield return F(section, "MemoryDefaultUseField", "L_Mem_DefaultUse", "L_Mem_DefaultUseHint");
        yield return F(section, "MemoryDefaultWriteField", "L_Mem_DefaultWrite", "L_Mem_DefaultWriteHint");
        yield return F(section, "MemorySaveModeField", "L_Mem_SaveMode", "L_TT_MemSaveMode");
        yield return F(section, "MemoryReviewModeField", "L_Mem_ReviewMode", "L_TT_MemReviewMode");
        yield return F(section, "MemoryProviderCombo", "L_Mem_Provider", "L_Mem_ModelHint");
        yield return F(section, "MemoryEmbeddingsModeCombo", "L_Mem_EmbeddingsMode", "L_TT_EmbMode");
        yield return F(section, "MemoryEmbeddingsModelField", "L_Mem_Emb_Model", "L_TT_EmbModel");
        yield return F(section, "MemoryE5ModeCombo", "L_Mem_E5_Mode", "L_TT_E5Mode");
        yield return F(section, "MemoryE5UnloadCombo", "L_Mem_E5_UnloadAfter", "L_TT_E5Unload");
        yield return F(section, "MemoryAutoRecallField", "L_Mem_AutoRecall", "L_Mem_AutoRecallHint");
        yield return F(section, "MemoryRecallItemsSlider", "L_Mem_RecallMaxItems", "L_Mem_RecallMaxItemsAllHint");
        yield return F(section, "FactExtractMaxCharsSlider", "L_Att_FactExtractMaxChars", "L_Att_FactExtractMaxCharsHint");
        yield return F(section, "MeetingSearchEnabledField", "L_Mem_MeetingSearch", "L_Mem_MeetingSearchHint");
        yield return F(section, "MeetingSearchTimeoutSlider", "L_Mem_MeetingSearchTimeout", "L_Mem_MeetingSearchTimeoutHint");
        yield return F(section, "MemoryTranscriptRetentionField", "L_Mem_TranscriptRetention", "L_TT_MemTranscriptRetention");
        yield return F(section, "MemoryRetentionDaysField", "L_Mem_RetentionDays", "L_Mem_RetentionDaysHint",
            "memory retention days", "дни хранения памяти");
        yield return F(section, "SkipPreCallBriefForTextChatField", "L_SetNav_SkipBrief", "L_SetNav_SkipBriefHint",
            "pre-call brief", "сводка перед звонком");
        yield return F(section, "SpacePinnedField", "L_SetNav_PinSpace", "L_SetNav_PinSpaceHint",
            "router mode", "space pin", "auto routing", "автовыбор пространства", "закрепить пространство");
        yield return F(section, "OpenImportWizardBtn", "L_MCS_ImportTt", "L_MCS_ImportTt",
            "импорт", "import", "мастер импорта", "импорт диалогов", "chatgpt", "claude",
            "codex", "перенос переписки", "import wizard");
        yield return F(section, "MemoryE5DownloadBtn", "L_Mem_E5_Download", "L_Mem_E5_Download",
            "скачать модель", "download model", "e5", "эмбеддинги", "embeddings", "multilingual-e5");
        yield return F(section, "MemoryE5CheckBtn", "L_Mem_E5_Check", "L_TT_E5Check",
            "проверить e5", "check e5", "проверка эмбеддингов", "e5 доступна");
        yield return F(section, "MemoryE5UnloadBtn", "L_Mem_E5_Unload", "L_TT_E5UnloadBtn",
            "выгрузить e5", "unload e5", "освободить память e5");
        yield return F(section, "MemoryProjectAddBtn", "L_Mem_ProjectAddHint", "L_Mem_ProjectAddHint",
            "добавить проект", "add project", "новый проект", "создать область");
        yield return F(section, "MemoryProjectEditBtn", "L_Mem_ProjectEditHint", "L_Mem_ProjectEditHint",
            "изменить проект", "edit project", "переименовать проект", "настроить область");
        yield return F(section, "MemoryProjectDeleteBtn", "L_Mem_ProjectDeleteHint", "L_Mem_ProjectDeleteHint",
            "удалить проект", "delete project", "стереть область");

        section = "L_Tab_Telegram";
        yield return F(section, "TelegramEnabledCheck", "L_Tg_Enable");
        yield return F(section, "TelegramAutoStartCheck", "L_Tg_AutoStart");
        yield return F(section, "TelegramAdminIdsBox", "L_Tg_AdminsLabel", "L_Tg_AdminsHint");
        yield return F(section, "TelegramVoiceEngineCombo", "L_Tg_VoiceEngineLabel", "L_TT_TgEngine");
        yield return F(section, "TelegramAssistForwardedCheck", "L_Tg_AssistForwarded");
        yield return F(section, "TelegramSyncCheck", "L_Tg_SyncMainChat");
        yield return F(section, "TelegramCheckBotBtn", "L_Tg_CheckBtn", "L_Tg_TokenHint",
            "проверить бота", "check bot", "тест бота", "bot test", "проверка телеграм");
        yield return F(section, "TelegramToggleBtn", "L_Tg_StartNow", "L_TT_TgToggleNow",
            "запустить бота", "start bot", "остановить бота", "stop bot",
            "включить телеграм", "выключить телеграм");

        section = "L_Tab_Routines";
        yield return F(section, "RoutinesList", "L_Routine_Tab", "L_SetNav_RepeatedEditor");
        yield return F(section, "RoutineNameBox", "L_Routine_Name", "L_Routine_NameTt");
        yield return F(section, "RoutineEnabledCheck", "L_Routine_Enabled");
        yield return F(section, "RoutineDatePicker", "L_Routine_DateTip");
        yield return F(section, "RoutineIntervalBox", "L_Routine_IntervalTip");
        yield return F(section, "RoutineDay1", "L_Routine_D1", "L_Routine_Weekdays");
        yield return F(section, "RoutineDay2", "L_Routine_D2", "L_Routine_Weekdays");
        yield return F(section, "RoutineDay3", "L_Routine_D3", "L_Routine_Weekdays");
        yield return F(section, "RoutineDay4", "L_Routine_D4", "L_Routine_Weekdays");
        yield return F(section, "RoutineDay5", "L_Routine_D5", "L_Routine_Weekdays");
        yield return F(section, "RoutineDay6", "L_Routine_D6", "L_Routine_Weekdays");
        yield return F(section, "RoutineDay7", "L_Routine_D7", "L_Routine_Weekdays");
        yield return F(section, "RoutineCatchUpCheck", "L_Routine_CatchUp", "L_Routine_CatchUpTt");
        yield return F(section, "RoutineDedupCheck", "L_Routine_Dedup", "L_Routine_DedupTt");
        yield return F(section, "RoutineSpaceCombo", "L_Routine_Space", "L_Routine_SpaceTt",
            "пространство задачи", "область задачи", "task scope", "routine space", "пространство",
            "scope", "целевое пространство", "target space", "куда падает результат");
        yield return F(section, "RoutineChannelCombo", "L_Routine_Channel", "L_Routine_Channel",
            "канал доставки", "delivery channel", "telegram channel", "куда отправлять результат");
        yield return F(section, "RoutinePromptBox", "L_Routine_Prompt");
        yield return F(section, "RoutineDaysPanel", "L_Routine_Weekdays", "L_Routine_Weekdays",
            "days of week", "дни недели", "по дням недели");
        yield return F(section, "RoutinePaidSearchConsentCheck", "L_RoutinePaidSearch_Consent",
            "L_RoutinePaidSearch_BudgetHint", "платный поиск", "paid search consent");
        yield return F(section, "RoutinePaidSearchRequestLimitBox", "L_RoutinePaidSearch_RequestLimit",
            "L_RoutinePaidSearch_BudgetHint", "запросов за запуск", "requests per run");
        yield return F(section, "RoutinePaidSearchRubleLimitBox", "L_RoutinePaidSearch_RubleLimit",
            "L_RoutinePaidSearch_BudgetHint", "лимит расходов", "ruble limit", "рублёвый лимит");
        yield return F(section, "RoutinePaidSearchReuseCacheCheck", "L_RoutinePaidSearch_ReuseCache",
            "L_RoutinePaidSearch_BudgetHint", "кеш результатов", "reuse cache", "свежий кеш");
        yield return F(section, "RoutineRunNowBtn", "L_Routine_RunNowBtn", "L_Routine_RunNowBtn",
            "запустить сейчас", "run now", "выполнить задание", "пробный запуск", "немедленный запуск");
        yield return F(section, "RoutineDeleteBtn", "L_Routine_DeleteBtn", "L_Routine_DeleteBtn",
            "удалить расписание", "delete routine", "удалить задание", "стереть routine");
        yield return F(section, "RoutineRefreshBtn", "L_Routine_RefreshBtn", "L_Routine_RefreshBtn",
            "обновить список", "refresh routines", "перечитать расписания");
        yield return F(section, "RoutineSaveBtn", "L_Routine_SaveBtn", "L_Routine_SaveBtn",
            "сохранить задание", "save routine", "применить расписание", "сохранить расписание");
        yield return F(section, "RoutineRunOutputBox", "L_Routine_RunOutputTip", "L_Routine_RunOutputTip",
            "вывод запуска", "run output", "результат запуска", "текст результата");

        section = "L_Tab_Backup";
        yield return F(section, "BackupPasswordBox", "L_Bak_Password", "L_TT_BackupPassword");
        yield return F(section, "BackupPasswordConfirmBox", "L_Bak_PasswordConfirm", "L_TT_BackupConfirm");
        yield return F(section, "BackupExcludeModelsCheck", "L_Bak_ExcludeModels", "L_Bak_ExcludeModelsHint");
        yield return F(section, "BackupIncludeLogsCheck", "L_Bak_IncludeLogs");
        yield return F(section, "BackupArchivePathBox", "L_Bak_ArchiveFile");
        yield return F(section, "BackupRestorePasswordBox", "L_SetNav_RestorePassword", "L_TT_BackupPassword");
        yield return F(section, "BackupSection", "L_SetSearch_BackupTitle", "L_SetSearch_BackupDescription",
            "бэкап", "backup", "резервная копия", "резерв", "перенос", "transfer", "archive", "архив");
        yield return F(section, "BackupCreateBtn", "L_SetSearch_BackupCreate", "L_SetSearch_BackupDescription",
            "create backup", "создать резервную копию", "экспорт");
        yield return F(section, "BackupRestoreBtn", "L_SetSearch_BackupRestore", "L_SetSearch_BackupDescription",
            "restore backup", "восстановить", "импорт");
        yield return F(section, "BackupBrowseBtn", "L_Bak_Browse", "L_Bak_ArchiveFile",
            "выбрать архив", "browse archive", "файл бэкапа", "путь к архиву");
        yield return F(section, "BackupValidateBtn", "L_Bak_ValidateBtn", "L_TT_BakValidate",
            "проверить архив", "validate backup", "проверка бэкапа", "целостность архива");
        yield return F(section, "BackupCancelBtn", "L_Bak_Cancel", "L_Bak_Cancel",
            "отменить бэкап", "cancel backup", "прервать архивацию", "отмена восстановления");

        section = "L_Tab_Vault";
        yield return F(section, "VaultSectionTitle", "L_Tab_Vault", "L_Vault_SettingsHint",
            "сейф", "пароли", "записи входа", "password vault", "logins");

        section = "L_Tab_Storage";
        yield return F(section, "StorageSection", "L_Tab_Storage", "L_Stor_Summary",
            "хранилище", "storage", "диск", "disk", "данные", "размер данных", "appdata",
            "аудит данных", "занято место", "сколько места");
        yield return F(section, "StorageOpenDataDirBtn", "L_Stor_OpenDataDir", "L_Stor_Summary",
            "открыть папку данных", "open data folder", "appdata", "папка buddy", "data dir", "data folder");
        yield return F(section, "StorageCleanAllBtn", "L_Stor_CleanAll", "L_Stor_CleanConfirmTitle",
            "очистить", "clean", "очистка", "удалить данные", "освободить место",
            "clean all", "очистить данные", "free up space");
        yield return F(section, "StorageRefreshBtn", "L_Stor_Refresh", "L_Stor_Summary",
            "обновить хранилище", "refresh storage", "пересчитать размер", "сканировать заново");
    }

    internal static string? AlternateControl(string anchor) => anchor switch
    {
        "ApiKeyPwdBox" => "ApiKeyBox",
        "SttApiKeyPwdBox" => "SttApiKeyBox",
        "VoiceApiKeyPwdBox" => "VoiceApiKeyBox",
        "VoiceLocalLlmKeyBox" => "VoiceLocalLlmKeyTextBox",
        "TelegramTokenBox" => "TelegramTokenVisibleBox",
        // Секционные заголовки-якоря: ссылка на сам контейнер резолвится в ту же запись.
        "XmlStockSectionTitle" => "XmlStockPanel",
        "VaultSectionTitle" => "VaultPanel",
        "TaskManagerTab" => "ResourceMonitor",
        _ => null,
    };

    internal static string? CollectionControl(string anchor) => anchor switch
    {
        "ProviderHeadersAnchor" => "ProviderHeadersList",
        "ProviderDiscoveryAnchor" => "DiscoveryItems",
        "McpIncomingAnchor" => "McpIncomingList",
        "McpOutgoingAnchor" => "McpOutgoingList",
        "SavedProvidersPanel" => "SavedProvidersItems",
        "McpPendingPanel" => "McpPendingList",
        "BuddyEffectivePoliciesExpander" => "BuddyEffectivePoliciesList",
        "StorageSection" => "StorageCategoriesPanel",
        _ => null,
    };

    internal static string? EmptyCollectionAnchor(string control) => control switch
    {
        "BuddyVoiceCommandsList" => "BuddyVoiceCommandAddBtn",
        "BuddyGroupOverridesList" => "BuddyGroupOverridesExpander",
        "BuddyToolOverridesList" => "BuddyToolOverridesExpander",
        "ScenarioAgentsList" => "AgentsAddSpecialistBtn",
        "RoutinesList" => "RoutineAddBtn",
        "BuddyFileRootsBox" => "BuddyFileRootsAddBtn",
        "MeetingHistoryList" => "HistoryEmptyText",
        "RoutineRunsList" => "RoutineRunsEmptyText",
        _ => null,
    };

    // Used only for unavailable controls after navigation selects the tab. Hints explain
    // prerequisites; the UI never changes a provider, mode, checkbox, or row selection.
    internal static (string Control, string Hint)? UnavailableSetting(string name) => name switch
    {
        "LlmProviderEditPanel" => ("LlmProviderCombo", "L_SetNav_CustomProvider"),
        "ReasoningEffortRow" => ("LlmProviderCombo", "L_SetNav_ProviderReasoning"),
        "AudioPresetCombo" or "SilenceThresholdMsField" => ("EndpointModeCombo", "L_SetNav_ManualEndpoint"),
        "RmsSlider" => ("AutoCalibrateThresholdField", "L_SetNav_RmsAuto"),
        "GigaamSettingsPanel" => ("SttEngineCombo", "L_SetNav_Gigaam"),
        "WhisperSettingsPanel" => ("SttEngineCombo", "L_SetNav_Whisper"),
        "WhisperAccelPanel" => ("SttEngineCombo", "L_SetNav_WhisperAccel"),
        "RemoteUrlPanel" => ("SttEngineCombo", "L_SetNav_RemoteStt"),
        "SttCompatPanel" => ("SttEngineCombo", "L_SetNav_SttCompat"),
        "DockerSettingsPanel" => ("SttEngineCombo", "L_SetNav_SttCompat"),
        "SpeakerBackendCombo" => ("SpeakerDiarizationEnabledField", "L_SetNav_Diarization"),
        "VoiceCloudPanel" => ("VoiceTransportCombo", "L_SetNav_CloudVoice"),
        "VoiceLocalPanel" => ("VoiceTransportCombo", "L_SetNav_LocalVoice"),
        "VoiceLocalLlmPanel" => ("VoiceLocalLlmModeCombo", "L_SetNav_SeparateVoiceLlm"),
        "VoiceLocalTtsCustomPanel" => ("VoiceLocalTtsVoicePresetCombo", "L_SetVoiceL_VoicePreset"),
        "VoiceLocalTtsQwenPanel" or "VoiceLocalTtsSileroPanel" or "VoiceLocalTtsGpuPanel" or "VoiceLocalTtsGpuDevicePanel" =>
            ("VoiceLocalTtsEngineCombo", "L_SetNav_VoiceTtsEngine"),
        "KaraokeMinHistoryOpacitySlider" => ("KaraokeHistoryFadeField", "L_SetNav_KaraokeFade"),
        "ScreenOcrAutoWatchField" or "ScreenOcrShowIndicatorField" => ("ScreenOcrEnabledField", "L_SetNav_OcrEnabled"),
        "MemorySeparatePanel" => ("MemoryModelModeCombo", "L_SetNav_SeparateMemory"),
        "MemoryEmbeddingsPanel" => ("MemoryEmbeddingsModeCombo", "L_SetNav_RemoteEmbeddings"),
        "MemoryLocalPanel" => ("MemoryEmbeddingsModeCombo", "L_SetNav_LocalEmbeddings"),
        "MeetingSearchTimeoutSlider" => ("MeetingSearchEnabledField", "L_SetNav_MeetingSearch"),
        "MemoryRetentionDaysPanel" => ("MemoryRetentionCombo", "L_SetNav_RetentionDays"),
        "RoutineTimePanel" or "RoutineCatchUpCheck" => ("RoutineScheduleKindCombo", "L_SetNav_RoutineTimed"),
        "RoutineDatePicker" => ("RoutineScheduleKindCombo", "L_SetNav_RoutineOnce"),
        "RoutineIntervalPanel" => ("RoutineScheduleKindCombo", "L_SetNav_RoutineInterval"),
        "RoutineDaysPanel" => ("RoutineScheduleKindCombo", "L_SetNav_RoutineWeekdays"),
        _ => null,
    };
}
