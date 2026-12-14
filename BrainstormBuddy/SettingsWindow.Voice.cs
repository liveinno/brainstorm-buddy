using ComboBox = System.Windows.Controls.ComboBox;
using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json.Nodes;
using System.IO;
using System.Linq;
using System.Windows.Media;
using BrainstormBuddy.Tools;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Config;
using BrainstormBuddy.Stt;
using BrainstormBuddy.Voice;
using BrainstormBuddy.Voice.Local;
using BrainstormBuddy.Voice.Transport;
using BrainstormBuddy.Voice.Tts;

namespace BrainstormBuddy;

/// <summary>
/// Вкладка «Голосовой режим» окна настроек (Этап 1, §5.1–§5.4 + Этап 2, §4).
/// Загрузка/сохранение идёт вручную через _vm.Config.Voice — ключ VoiceApiKey
/// полностью изолирован от Api.ApiKey/Api.SttApiKey (контракт §5.2), ключ
/// локальной LLM — от VoiceApiKey и Api.ApiKey.
///
/// Проверки и действия идут через статические делегаты-хендлеры: хост (App)
/// подставляет реальные реализации, UI только собирает клон конфига из полей
/// и печатает итог. Пустой хендлер → кнопка сообщает «недоступно».
/// </summary>
public partial class SettingsWindow
{
    /// <summary>
    /// Делегат проверки голосового WebSocket: принимает клон VoiceConfig из полей UI.
    /// Подписывается хостом (App) на VoiceWebSocketProber.ProbeAsync; может быть null —
    /// тогда кнопка сообщает «недоступно».
    /// </summary>
    public static Func<VoiceConfig, CancellationToken, Task<VoiceWebSocketProbeResult>>? VoiceWebSocketProbeHandler { get; set; }

    // ---- Хендлеры локального каскада (Этап 2): хост (App) подписывает реальные реализации ----

    /// <summary>
    /// Лёгкий статус локального STT для карточки настроек: есть ли файлы модели
    /// GigaAM v3 (onnx+vocab) и загружен ли уже движок в приложении.
    /// Принимает клон VoiceLocalConfig из полей UI. Может быть null → UI показывает
    /// только наличие файлов модели через GigaamV3ModelResolver.
    /// </summary>
    public static Func<VoiceLocalConfig, VoiceLocalSttUiStatus>? VoiceLocalSttStatusHandler { get; set; }

    /// <summary>Загрузить список моделей с локального LLM-сервера (обычно ILocalVoiceLlmClient.FetchModelsAsync).</summary>
    public static Func<LocalVoiceLlmEndpoint, CancellationToken, Task<IReadOnlyList<string>>>? VoiceLocalLlmFetchModelsHandler { get; set; }

    /// <summary>Проверить отклик локальной LLM (обычно ILocalVoiceLlmClient.ProbeAsync).</summary>
    public static Func<LocalVoiceLlmEndpoint, CancellationToken, Task<LocalVoiceLlmProbeResult>>? VoiceLocalLlmProbeHandler { get; set; }

    /// <summary>Снимок статусов всех локальных TTS-движков (обычно ILocalTtsManager.InspectAll).</summary>
    public static Func<VoiceLocalConfig, IReadOnlyList<LocalTtsEngineStatus>>? VoiceLocalTtsInspectHandler { get; set; }

    /// <summary>Загрузить/прогреть выбранный TTS-движок (обычно ILocalTtsManager.EnsureWarmAsync).</summary>
    public static Func<VoiceLocalConfig, CancellationToken, Task<LocalTtsEngineStatus>>? VoiceLocalTtsWarmHandler { get; set; }

    /// <summary>Пробный синтез «Проверить локальную озвучку» (обычно ILocalTtsManager.SynthesizePreviewAsync).</summary>
    public static Func<string, VoiceLocalConfig, CancellationToken, Task<LocalTtsPreviewResult>>? VoiceLocalTtsPreviewHandler { get; set; }

    /// <summary>Выгрузить TTS-модели из VRAM/RAM (обычно ILocalTtsManager.UnloadAllAsync).</summary>
    public static Func<CancellationToken, Task>? VoiceLocalTtsUnloadHandler { get; set; }

    /// <summary>Снимок памяти NVIDIA GPU для индикатора VRAM (обычно ILocalTtsManager.QueryGpuMemory).</summary>
    public static Func<LocalTtsGpuMemoryInfo>? VoiceLocalGpuInfoHandler { get; set; }

    /// <summary>Статус локального STT для UI (поставляет хост; модель может быть не загружена).</summary>
    public sealed record VoiceLocalSttUiStatus(
        bool ModelFound,
        string? ModelPath,
        bool EngineLoaded,
        string? Backend,
        string? ErrorMessage);

    private CancellationTokenSource? _voiceLocalOpCts;
    private string? _voiceLocalLlmSessionId;   // стабильный per-window Id для "{session}" в ExtraHeaders
    private int _voiceLocalGpuRefreshSeq;      // отбрасывает устаревший ответ фонового nvidia-smi


    /// <summary>Синк прогресса докачки TTS-моделей (LocalTtsManager.DownloadProgress).
    /// Ставится из App при открытой вкладке локального каскада; окно обновляет
    /// статусную строку «Проверка голоса». Маршаллинг на UI-поток — у подписчика.</summary>
    internal static Action<string>? VoiceLocalTtsProgressSink;
    private bool _voiceApiKeyVisible;
    private bool _voiceLocalLlmKeyVisible;
    private bool _voiceTabLoaded;
    private string[] _originalFileRoots = [];

    // The settings window is cached (even while hidden). Keep a newly persisted
    // grant visible and removable without discarding pending edits to other rows.
    internal void ShowGrantedFolder(string root)
    {
        if (!_originalFileRoots.Contains(root, StringComparer.Ordinal))
            _originalFileRoots = [.. _originalFileRoots, root];
        if (!BuddyFileRootsBox.Items.Contains(root)) BuddyFileRootsBox.Items.Add(root);
    }

    private void OnBuddyFileRootAdd(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Multiselect = false };
        if (picker.ShowDialog(this) != true) return;
        var path = picker.FolderName;
        if (!BuddyFileRootsBox.Items.Cast<string>().Contains(path, StringComparer.OrdinalIgnoreCase))
            BuddyFileRootsBox.Items.Add(path);
        BuddyFileRootsBox.SelectedItem = path;
    }

    private void OnBuddyFileRootRemove(object sender, RoutedEventArgs e)
    {
        if (BuddyFileRootsBox.SelectedIndex >= 0)
            BuddyFileRootsBox.Items.RemoveAt(BuddyFileRootsBox.SelectedIndex);
    }
    private CancellationTokenSource? _voiceWsCts;
    /// <summary>Программная подстановка текста VoiceModelCombo (init/пересборка
    /// списков): пересборка голосов в OnVoiceModelChanged не нужна.</summary>
    private bool _suppressVoiceModelChanged;
    /// <summary>ID каталога AIMLAPI, под который в последний раз собран список
    /// голосов (canonical). null — список собран не под каталог.</summary>
    private string? _lastAppliedAimlapiModelId;
    /// <summary>SelectedIndex VoiceProtocolCombo до фиксации на «Авто» под
    /// api.aimlapi.com: при уходе с шлюза на custom-эндпоинт восстанавливаем
    /// явный выбор пользователя, иначе сохранение записало бы «auto» вместо
    /// ранее выбранного протокола.</summary>
    private int? _protocolIndexBeforeAimlapi;

    /// <summary>Перейти на вкладку «Голосовой режим (Omni)» (кнопка шестерёнки VoiceWindow).</summary>
    public void SelectVoiceOmniTab()
    {
        if (!SettingsTabs.Items.Contains(VoiceOmniTab)) return;
        SettingsTabs.SelectedItem = VoiceOmniTab;
        UpdateLayout();
        try { VoiceOmniTab.BringIntoView(); } catch { /* best-effort */ }
    }

    /// <summary>Сброс синка прогресса докачки при закрытии окна (вызывается из конструктора).</summary>
    internal static void ResetVoiceLocalTtsProgressSink() => VoiceLocalTtsProgressSink = null;

    /// <summary>Строка прогресса докачки TTS в поле «Проверка голоса» (из sink'а App).</summary>
    internal void ReportVoiceLocalTtsProgress(string msg)
    {
        VoiceLocalTtsPreviewResultText.Text = msg;
        VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty, "TextMutedBrush");
    }

    /// <summary>Загрузить VoiceConfig в контролы вкладки (вызывается из конструктора).</summary>
    private void InitVoiceTab()
    {
        var cfg = _vm.Config.Voice;

        // Микрофон: первый пункт — дефолт основных настроек, дальше устройства из VM.
        VoiceMicDeviceCombo.Items.Clear();
        VoiceMicDeviceCombo.Items.Add(new ComboBoxItem
        {
            Tag = "",
            Content = TryFindResource("L_SetVoice_MicDefault") as string ?? "Как в настройках аудио",
        });
        foreach (var dev in _vm.AudioDevices)
            VoiceMicDeviceCombo.Items.Add(new ComboBoxItem { Tag = dev.Id, Content = dev.Name });
        SelectVoiceMicItem(cfg.MicDeviceId);

        VoiceBaseUrlBox.Text = cfg.BaseUrl;
        VoiceApiKeyPwdBox.Password = cfg.VoiceApiKey;
        VoiceApiKeyBox.Text = cfg.VoiceApiKey;
        SetVoiceApiKeyVisible(false);

        VoiceProtocolCombo.SelectedIndex = cfg.Protocol switch
        {
            "openai-realtime" => 1,
            "gemini-live" => 2,
            "grok-realtime" => 3,
            "gpt-live" => 4,
            _ => 0,
        };
        // Сначала текст модели из cfg.Model, потом ApplyVoiceCloudCapabilityUi:
        // для AIMLAPI список голосов перестраивается под семейство этой модели.

        VoiceContextBudgetSlider.Value = Math.Clamp(cfg.ContextBudgetTokens, 500, 32000);
        VoiceDelegationModeCombo.SelectedIndex = cfg.DelegationMode switch
        {
            "balanced" => 1,
            "custom" => 2,
            _ => 0,
        };
        VoiceSystemInstructionsBox.Text = cfg.SystemInstructions;
        VoiceRubRateBox.Text = cfg.CostRubPerUsd.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

        VoiceLoadStartupMemoryCheck.IsChecked = cfg.LoadStartupMemory;
        VoiceFactsSlider.Value = Math.Clamp(cfg.StartupMemoryFactsCount, 0, 50);
        VoiceMeetingsSlider.Value = Math.Clamp(cfg.StartupRecentMeetingsCount, 0, 20);
        VoiceAutoSummaryCheck.IsChecked = cfg.AutoSummaryAndTitle;

        // BB-079: политики инструментов / корни файлов / наблюдение рабочего стола
        // / пользовательские голосовые команды (общий BuddyTools-блок).
        var bt = _vm.Config.BuddyTools;
        SelectComboByTag(BuddyVoicePolicyCombo, bt.VoicePolicy, fallback: 1);
        SelectComboByTag(BuddyMainPolicyCombo, bt.MainLlmPolicy, fallback: 1);
        SelectComboByTag(BuddyMemoryPolicyCombo, bt.MemoryToolsPolicy, fallback: 1);
        _originalFileRoots = bt.FileRoots.ToArray();
        BuddyFileRootsBox.Items.Clear();
        foreach (var root in _originalFileRoots) BuddyFileRootsBox.Items.Add(root);
        BuddyDesktopObservationCheck.IsChecked = bt.DesktopObservationEnabled;
        BuddyDesktopControlCheck.IsChecked = bt.DesktopControlEnabled;
        BuddyAssistantSettingsCheck.IsChecked = bt.AllowAssistantSettingsChanges;
        BuddyExternalDataShortcutsCheck.IsChecked = bt.AllowExternalDataShortcuts;
        _buddyVoiceCommands = new ObservableCollection<BuddyVoiceCommandRow>(
            (bt.VoiceCommands ?? new List<BuddyVoiceCommand>()).Select(BuddyVoiceCommandRow.FromConfig));
        BuddyVoiceCommandsList.ItemsSource = _buddyVoiceCommands;
        // StableId каталога + прямые voice-native имена (delegate_to_main_llm,
        // peek_meeting_state — BB-081 вносятся в каталог при регистрации в
        // VoiceToolRegistry; ComboItems дедупит, AcceptedToolIds хранит старые
        // id по имени функции валидными).
        BuddyToolStableIds = BuddyVoiceCommandTargets.ComboItems(App.Current.BuddyToolCatalog);
        BuddyOsCommandsCheck.IsChecked = bt.OsCommandsEnabled;
        BuddyGroupOverridesList.ItemsSource = _vm.BuddyGroupOverrides;
        BuddyToolOverridesList.ItemsSource = _vm.BuddyToolOverrides;

        VoiceListenModeCombo.SelectedIndex = cfg.ListenMode == "mic_and_loopback" ? 1 : 0;
        VoiceLoopGateCheck.IsChecked = cfg.LoopbackGateEnabled;
        VoiceLoopTailSlider.Value = Math.Clamp(cfg.LoopbackGateTailMs, 0, 1000);
        VoiceBargeInCheck.IsChecked = cfg.BargeInEnabled;
        VoiceBargeRmsSlider.Value = Math.Clamp(cfg.BargeInRmsThreshold, 0.005, 0.15);
        VoiceBargeMinMsSlider.Value = Math.Clamp(cfg.BargeInMinSpeechMs, 20, 200);
        VoiceDspCheck.IsChecked = cfg.VoiceCaptureDspEnabled;
        VoiceShowSubtitlesCheck.IsChecked = cfg.ShowLiveSubtitles;
        VoiceHiddenFromCaptureCheck.IsChecked = cfg.HiddenFromCapture;
        VoiceWindowOpacitySlider.Value = Math.Clamp(_vm.VoiceWindowOpacity, 0.25, 1.0);
        RebuildFaceThemeCombo();
        SelectComboByTag(VoiceFaceThemeCombo, cfg.FaceTheme, fallback: 0);
        SelectComboByTag(VoiceParticleModeCombo, cfg.ParticleMode, fallback: 0);

        ToggleVoiceWindowHotkeyBox.Text = _vm.Config.Hotkeys.ToggleVoiceWindow;

        // ---- Этап 2: режим транспорта и карточка локального каскада ----
        var local = cfg.Local;
        VoiceTransportCombo.SelectedIndex = cfg.TransportMode == "local-cascade" ? 1 : 0;
        VoiceLocalSttPathBox.Text = local.LocalSttModelPath;
        VoiceLocalEndpointSlider.Value = Math.Clamp(local.EndpointSilenceMs, 300, 2000);
        VoiceLocalLlmModeCombo.SelectedIndex = local.UseMainLlm ? 1 : 0;
        VoiceLocalLlmUrlBox.Text = local.LocalVoiceLlmUrl;
        VoiceLocalLlmKeyBox.Password = local.LocalVoiceLlmApiKey;
        VoiceLocalLlmKeyTextBox.Text = local.LocalVoiceLlmApiKey;
        SetVoiceLocalLlmKeyVisible(false);
        VoiceLocalLlmModelCombo.Text = local.LocalVoiceLlmModel;
        // 2.61.0: единственный движок в комбо — Silero 5.6 (index 0). Сохранённые
        // "auto"/"qwen3-tts" показываются как Silero — менеджер нормализует их же.
        VoiceLocalTtsEngineCombo.SelectedIndex = 0;
        VoiceLocalTtsAccelCombo.SelectedIndex = local.TtsAcceleration switch
        {
            "cuda" => 1,
            "dml" => 2,
            "cpu" => 3,
            _ => 0,
        };
        VoiceLocalTtsModelsDirBox.Text = local.ModelsDirectory;
        VoiceLocalTtsVoicePresetCombo.SelectedIndex = local.VoicePreset switch
        {
            "dmitri" => 1,
            "custom" => 2,
            _ => 0,
        };
        VoiceLocalTtsRefWavBox.Text = local.ReferenceWavPath;
        VoiceLocalTtsRefTranscriptBox.Text = local.ReferenceTranscript;
        VoiceLocalTtsSileroSpeakerCombo.SelectedValue = local.SileroSpeaker?.Trim().ToLowerInvariant();
        if (VoiceLocalTtsSileroSpeakerCombo.SelectedIndex < 0) VoiceLocalTtsSileroSpeakerCombo.SelectedIndex = 0;
        VoiceLocalTtsSpeedSlider.Value = Math.Clamp(local.SpeechSpeed, 0.5, 2.0);
        VoiceLocalTtsUnloadOnCloseCheck.IsChecked = local.UnloadModelsOnClose;
        VoiceLocalTtsIdleSlider.Value = Math.Clamp(local.UnloadIdleMinutes, 0, 60);
        // Глубина рассуждений отдельной диалоговой LLM (2.54.0): null/"" = не слать.
        SelectComboByTag(VoiceLocalLlmReasoningEffortCombo, local.LocalVoiceLlmReasoningEffort ?? "", fallback: 0);
        // Лимиты железа: GPU из GpuEnumerator, потоки по числу ядер.
        FillVoiceLocalGpuCombo(local.TtsGpuDeviceIndex);
        FillVoiceLocalCpuThreadsCombo(local.CpuMaxThreads);
        VoiceLocalCpuPercentSlider.Value = Math.Clamp(local.CpuMaxPercent, 20, 100);
        SelectComboByTag(VoiceLocalMaxRamCombo, local.MaxRamMb.ToString(System.Globalization.CultureInfo.InvariantCulture), fallback: 0);
        ApplyVoiceLocalGpuEnabledUi();

        PressedIconSwap.Wire(VoiceApiKeyVisibilityBtn, "BuddySettings.Icon.Visibility.Default");
        PressedIconSwap.Wire(VoiceLocalLlmKeyVisibilityBtn, "BuddySettings.Icon.Visibility.Default");
        _voiceTabLoaded = true;
        // TextChanged у ComboBox не является CLR-свойством: для editable-комбо
        // событие поднимается от внутреннего PART_EditableTextBox.
        VoiceModelCombo.AddHandler(
            System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent,
            new TextChangedEventHandler(OnVoiceModelChanged));

        ApplyVoiceTransportUi();
        ApplyVoiceLocalLlmModeUi();
        ApplyVoiceLocalTtsVoicePresetUi();
        ApplyVoiceLocalGpuEnabledUi();
        SyncVoiceLocalTtsPanelsVisibility();
        // Программная подстановка модели не должна триггерить пересборку голосов
        // в OnVoiceModelChanged — список собирает ApplyVoiceCloudCapabilityUi под
        // уже подставленный текст (сохранённая модель → её семейство голосов).
        _suppressVoiceModelChanged = true;
        try
        {
            VoiceModelCombo.Text = cfg.Model;
            ApplyVoiceCloudCapabilityUi();
        }
        finally { _suppressVoiceModelChanged = false; }
        // Семейная подсказка зависит от модели (см. OnVoiceModelChanged).
        UpdateVoiceAimlapiFamilyHint();
        VoiceNameCombo.Text = cfg.VoiceName;
        RefreshVoiceLocalStatuses();
    }

    private void SelectVoiceMicItem(string? deviceId)
    {
        VoiceMicDeviceCombo.SelectedIndex = 0;
        if (string.IsNullOrEmpty(deviceId)) return;
        for (int i = 1; i < VoiceMicDeviceCombo.Items.Count; i++)
        {
            if (VoiceMicDeviceCombo.Items[i] is ComboBoxItem { Tag: string tag } &&
                string.Equals(tag, deviceId, StringComparison.Ordinal))
            {
                VoiceMicDeviceCombo.SelectedIndex = i;
                return;
            }
        }
    }

    private async void OnParticlePreviewClick(object sender, RoutedEventArgs e)
    {
        VoiceParticlePreviewBtn.IsEnabled = false;
        var mode = ComboTag(VoiceParticleModeCombo, "classic");
        var face = ComboTag(VoiceFaceThemeCombo, "auto");
        var preview = new VoiceWindow { Owner = this };
        preview.SessionClosedByUser += preview.Close;
        try
        {
            preview.ApplyConfig(new VoiceConfig { ParticleMode = mode, FaceTheme = face,
                HiddenFromCapture = _vm.Config.Voice.HiddenFromCapture });
            preview.Show();
            preview.ApplyFaceTheme(face);
            foreach (var tool in new[] { "routine_run_now", "os_command" })
            {
                if (!preview.IsVisible) return;
                preview.SetVisualState(VoiceVisualState.ToolActive, tool);
                await Task.Delay(2200);
            }
            if (!preview.IsVisible) return;
            preview.SetVisualState(VoiceVisualState.Listening);
            if (mode != "classic") preview.ShowParticlePhrase("Привет\nHello");
            await Task.Delay(4500);
        }
        finally
        {
            if (preview.IsLoaded) preview.Close();
            VoiceParticlePreviewBtn.IsEnabled = true;
        }
    }

    /// <summary>
    /// Пересобирает пункты VoiceFaceThemeCombo: «auto», «gray», «light»,
    /// «dark», «cyan». Подписи — из ресурсов (Strings.*.xaml пополняет соседний
    /// слой задачи) с русским fallback, чтобы список был валиден всегда.
    /// Вызывать ДО SelectComboByTag — выбор идёт по Tag.
    /// </summary>
    private void RebuildFaceThemeCombo()
    {
        VoiceFaceThemeCombo.Items.Clear();
        VoiceFaceThemeCombo.Items.Add(new ComboBoxItem
        {
            Content = TryFindResource("L_SetVoice_FaceTheme_Auto") as string ?? "Авто (под фон экрана)",
            Tag = "auto",
        });
        VoiceFaceThemeCombo.Items.Add(new ComboBoxItem
        {
            Content = TryFindResource("L_SetVoice_FaceTheme_Gray") as string ?? "Серая монохромная (серые голова и глаза)",
            Tag = "gray",
        });
        VoiceFaceThemeCombo.Items.Add(new ComboBoxItem
        {
            Content = TryFindResource("L_SetVoice_FaceTheme_Light") as string ?? "Неон (цветная, для тёмного фона)",
            Tag = "light",
        });
        VoiceFaceThemeCombo.Items.Add(new ComboBoxItem
        {
            Content = TryFindResource("L_SetVoice_FaceTheme_Dark") as string ?? "Графит / тёмная (для светлого фона)",
            Tag = "dark",
        });
        VoiceFaceThemeCombo.Items.Add(new ComboBoxItem
        {
            Content = TryFindResource("L_SetVoice_FaceTheme_Cyan") as string ?? "Холодный циан (монохром циан/сталь)",
            Tag = "cyan",
        });
    }

    /// <summary>Сохранить поля вкладки в _vm.Config.Voice (вызывается из OnSave).
    /// false — валидация не пройдена, OnSave прерывает запись.</summary>
    private bool SaveVoiceTabToConfig()
    {
        if (!_voiceTabLoaded) return true;
        if (!TryValidateVoiceCloudConfig(out var voiceErr))
        {
            ShowVoiceCloudValidationError(voiceErr);
            return false;
        }
        var cfg = _vm.Config.Voice;

        cfg.BaseUrl = VoiceBaseUrlBox.Text.Trim();
        cfg.VoiceApiKey = _voiceApiKeyVisible ? VoiceApiKeyBox.Text : VoiceApiKeyPwdBox.Password;
        // На api.aimlapi.com протокол резолвится транспортом из модели каталога —
        // сохраняем "auto" независимо от сохранённого ранее значения; модель
        // нормализуется к canonical ID, пустой голос — к дефолту семейства.
        var aimlapiModel = IsVoiceAimlapiEndpoint
            ? AimlapiVoiceCatalog.FindModel(
                string.IsNullOrWhiteSpace(VoiceModelCombo.Text)
                    ? VoiceConfig.DefaultModel : VoiceModelCombo.Text)
            : null;
        cfg.Protocol = aimlapiModel != null
            ? "auto"
            : VoiceProtocolCombo.SelectedIndex switch
            {
                1 => "openai-realtime",
                2 => "gemini-live",
                3 => "grok-realtime",
                4 => "gpt-live",
                _ => "auto",
            };
        cfg.Model = aimlapiModel?.Id
            ?? (string.IsNullOrWhiteSpace(VoiceModelCombo.Text) ? VoiceConfig.DefaultModel : VoiceModelCombo.Text.Trim());
        cfg.VoiceName = string.IsNullOrWhiteSpace(VoiceNameCombo.Text)
            ? (aimlapiModel?.DefaultVoice ?? VoiceConfig.DefaultVoiceName)
            : CanonicalAimlapiVoice(aimlapiModel, VoiceNameCombo.Text)
              ?? VoiceNameCombo.Text.Trim();
        cfg.ContextBudgetTokens = (int)Math.Round(VoiceContextBudgetSlider.Value);
        cfg.CostRubPerUsd = double.TryParse(VoiceRubRateBox.Text?.Replace(',', '.'),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var rubRate)
            && rubRate > 0 ? rubRate : 92.0;
        cfg.DelegationMode = VoiceDelegationModeCombo.SelectedIndex switch
        {
            1 => "balanced",
            2 => "custom",
            _ => "strict",
        };
        cfg.SystemInstructions = VoiceSystemInstructionsBox.Text.Trim();
        cfg.LoadStartupMemory = VoiceLoadStartupMemoryCheck.IsChecked == true;
        cfg.StartupMemoryFactsCount = (int)Math.Round(VoiceFactsSlider.Value);
        cfg.StartupRecentMeetingsCount = (int)Math.Round(VoiceMeetingsSlider.Value);
        cfg.AutoSummaryAndTitle = VoiceAutoSummaryCheck.IsChecked == true;
        cfg.MicDeviceId = VoiceMicDeviceCombo.SelectedItem is ComboBoxItem { Tag: string micTag } ? micTag : "";
        cfg.ListenMode = VoiceListenModeCombo.SelectedIndex == 1 ? "mic_and_loopback" : "mic_only";
        cfg.LoopbackGateEnabled = VoiceLoopGateCheck.IsChecked == true;
        cfg.LoopbackGateTailMs = (int)Math.Round(VoiceLoopTailSlider.Value);
        cfg.BargeInEnabled = VoiceBargeInCheck.IsChecked == true;
        cfg.BargeInRmsThreshold = VoiceBargeRmsSlider.Value;
        cfg.BargeInMinSpeechMs = (int)Math.Round(VoiceBargeMinMsSlider.Value);
        cfg.VoiceCaptureDspEnabled = VoiceDspCheck.IsChecked == true;
        cfg.ShowLiveSubtitles = VoiceShowSubtitlesCheck.IsChecked == true;
        cfg.HiddenFromCapture = VoiceHiddenFromCaptureCheck.IsChecked == true;
        _vm.VoiceWindowOpacity = Math.Clamp(VoiceWindowOpacitySlider.Value, 0.25, 1.0);
        cfg.FaceTheme = ComboTag(VoiceFaceThemeCombo, "auto");
        cfg.ParticleMode = ComboTag(VoiceParticleModeCombo, "classic");

        // BB-079: BuddyTools-блок — политики/корни/наблюдение/команды.
        var bt = _vm.Config.BuddyTools;
        bt.VoicePolicy = ComboTag(BuddyVoicePolicyCombo, "AskEach");
        bt.MainLlmPolicy = ComboTag(BuddyMainPolicyCombo, "AskEach");
        bt.MemoryToolsPolicy = ComboTag(BuddyMemoryPolicyCombo, "AskEach");
        bt.DesktopObservationEnabled = BuddyDesktopObservationCheck.IsChecked == true;
        bt.DesktopControlEnabled = BuddyDesktopControlCheck.IsChecked == true;
        bt.AllowAssistantSettingsChanges = BuddyAssistantSettingsCheck.IsChecked == true;
        bt.AllowExternalDataShortcuts = BuddyExternalDataShortcutsCheck.IsChecked == true;
        _vm.BuddyOsCommandsEnabled = BuddyOsCommandsCheck.IsChecked == true;
        if (_buddyVoiceCommands != null)
        {
            // Полностью пустые строки (случайно очищенные или из старого конфига)
            // убираем до валидации — они не должны блокировать сохранение других
            // настроек окна. Частично заполненные строки по-прежнему валидируются.
            for (var i = _buddyVoiceCommands.Count - 1; i >= 0; i--)
            {
                if (_buddyVoiceCommands[i].IsEmpty())
                    _buddyVoiceCommands.RemoveAt(i);
            }
            // BB-081: блокируем запись при невалидных строках — иначе битый
            // ToolId/алиасы молча попадали в конфиг и команда не срабатывала.
            var rows = _buddyVoiceCommands.ToList();
            // Тот же набор целей, что резолвит VoiceToolRegistry: StableId и
            // function name каталога + прямые voice-native имена (BB-081).
            var known = BuddyVoiceCommandTargets.AcceptedToolIds(App.Current.BuddyToolCatalog);
            var issues = BuddyVoiceCommandValidator.Validate(
                rows, known,
                resolveTool: id => BuddyVoiceCommandTargets.Resolve(
                    App.Current.BuddyToolCatalog, id));
            if (issues.Count > 0)
            {
                ShowBuddyVoiceCommandErrors(issues);
                return false;
            }
            BuddyVoiceCommandsError.Visibility = Visibility.Collapsed;
            bt.VoiceCommands = rows.Select(r => r.ToConfig()).ToList();
        }

        // ---- Этап 2: локальный каскад ----
        cfg.TransportMode = VoiceTransportCombo.SelectedIndex == 1 ? "local-cascade" : "cloud-omni";
        var local = cfg.Local;
        local.LocalSttModelPath = VoiceLocalSttPathBox.Text.Trim();
        local.EndpointSilenceMs = (int)Math.Round(VoiceLocalEndpointSlider.Value);
        local.UseMainLlm = VoiceLocalLlmModeCombo.SelectedIndex == 1;
        local.LocalVoiceLlmUrl = VoiceLocalLlmUrlBox.Text.Trim();
        local.LocalVoiceLlmApiKey = _voiceLocalLlmKeyVisible
            ? VoiceLocalLlmKeyTextBox.Text : VoiceLocalLlmKeyBox.Password;
        local.LocalVoiceLlmModel = VoiceLocalLlmModelCombo.Text.Trim();
        var effort = ComboTag(VoiceLocalLlmReasoningEffortCombo, "");
        local.LocalVoiceLlmReasoningEffort = string.IsNullOrEmpty(effort) ? null : effort;
        // 2.61.0: в комбо один пункт — Silero 5.6 (Qwen снят с рантайма).
        local.TtsEngine = "silero-v56";
        local.TtsAcceleration = VoiceLocalTtsAccelCombo.SelectedIndex switch
        {
            1 => "cuda",
            2 => "dml",
            3 => "cpu",
            _ => "auto",
        };
        local.ModelsDirectory = VoiceLocalTtsModelsDirBox.Text.Trim();
        local.VoicePreset = VoiceLocalTtsVoicePresetCombo.SelectedIndex switch
        {
            1 => "dmitri",
            2 => "custom",
            _ => "denis",
        };
        local.ReferenceWavPath = VoiceLocalTtsRefWavBox.Text.Trim();
        local.ReferenceTranscript = VoiceLocalTtsRefTranscriptBox.Text.Trim();
        local.SileroSpeaker = VoiceLocalTtsSileroSpeakerCombo.SelectedValue as string ?? "xenia";
        local.SpeechSpeed = VoiceLocalTtsSpeedSlider.Value;
        local.UnloadModelsOnClose = VoiceLocalTtsUnloadOnCloseCheck.IsChecked == true;
        local.UnloadIdleMinutes = (int)Math.Round(VoiceLocalTtsIdleSlider.Value);
        // Лимиты железа локального каскада (2.54.0): GPU/CPU/RAM для ONNX-сессий Omni.
        local.TtsGpuDeviceIndex = int.TryParse(ComboTag(VoiceLocalGpuCombo, "-1"), out var gpuIdx) ? gpuIdx : -1;
        local.CpuMaxThreads = int.TryParse(ComboTag(VoiceLocalCpuThreadsCombo, "0"), out var cpuTh) ? cpuTh : 0;
        local.CpuMaxPercent = (int)Math.Round(VoiceLocalCpuPercentSlider.Value);
        local.MaxRamMb = int.TryParse(ComboTag(VoiceLocalMaxRamCombo, "0"), out var ramMb) ? ramMb : 0;

        var hotkey = ToggleVoiceWindowHotkeyBox.Text.Trim();
        if (hotkey.Length > 0) _vm.Config.Hotkeys.ToggleVoiceWindow = hotkey;
        return true;
    }

    // ---- Voice API key: видимость (зеркало пары ApiKey выше, секрет НИКОГДА не в Api.ApiKey) ----

    private void SetVoiceApiKeyVisible(bool visible)
    {
        var secret = _voiceApiKeyVisible ? VoiceApiKeyBox.Text : VoiceApiKeyPwdBox.Password;
        if (visible)
        {
            VoiceApiKeyBox.Text = secret;
            VoiceApiKeyPwdBox.Visibility = Visibility.Collapsed;
            VoiceApiKeyBox.Visibility = Visibility.Visible;
            App.Current.Logger.Debug("Settings: VoiceApiKey shown (TextBox)", "UI");
        }
        else
        {
            VoiceApiKeyPwdBox.Password = secret;
            VoiceApiKeyBox.Visibility = Visibility.Collapsed;
            VoiceApiKeyPwdBox.Visibility = Visibility.Visible;
            App.Current.Logger.Debug("Settings: VoiceApiKey hidden (PasswordBox shown)", "UI");
        }
        _voiceApiKeyVisible = visible;

        PressedIconSwap.UpdateKey(VoiceApiKeyVisibilityBtn,
            visible ? "BuddySettings.Icon.VisibilityOff.Default" : "BuddySettings.Icon.Visibility.Default");
        var tipKey = visible ? "L_TT_HideKey" : "L_TT_ShowKey";
        if (TryFindResource(tipKey) is string)
        {
            VoiceApiKeyVisibilityBtn.SetResourceReference(ToolTipProperty, tipKey);
            VoiceApiKeyVisibilityBtn.SetResourceReference(System.Windows.Automation.AutomationProperties.NameProperty, tipKey);
        }
        else
        {
            VoiceApiKeyVisibilityBtn.ToolTip = visible ? "Скрыть ключ" : "Показать ключ";
            System.Windows.Automation.AutomationProperties.SetName(
                VoiceApiKeyVisibilityBtn, (string)VoiceApiKeyVisibilityBtn.ToolTip);
        }
    }

    private void OnToggleVoiceApiKeyVisibility(object sender, RoutedEventArgs e)
        => SetVoiceApiKeyVisible(!_voiceApiKeyVisible);

    private void OnVoiceApiKeyPwdChanged(object sender, RoutedEventArgs e)
        => VoiceApiKeyBox.Text = VoiceApiKeyPwdBox.Password;

    private void OnVoiceApiKeyBoxChanged(object sender, TextChangedEventArgs e)
    {
        // Обратный пуш при видимом TextBox держим только в памяти поля (секрет в config пишет OnSave).
        if (_voiceApiKeyVisible) VoiceApiKeyPwdBox.Password = VoiceApiKeyBox.Text;
    }

    // ---- Локальная LLM: видимость ключа (зеркало пары VoiceApiKey, секрет изолирован от Api.ApiKey) ----

    private void SetVoiceLocalLlmKeyVisible(bool visible)
    {
        var secret = _voiceLocalLlmKeyVisible ? VoiceLocalLlmKeyTextBox.Text : VoiceLocalLlmKeyBox.Password;
        if (visible)
        {
            VoiceLocalLlmKeyTextBox.Text = secret;
            VoiceLocalLlmKeyBox.Visibility = Visibility.Collapsed;
            VoiceLocalLlmKeyTextBox.Visibility = Visibility.Visible;
            App.Current.Logger.Debug("Settings: VoiceLocalLlm key shown (TextBox)", "UI");
        }
        else
        {
            VoiceLocalLlmKeyBox.Password = secret;
            VoiceLocalLlmKeyTextBox.Visibility = Visibility.Collapsed;
            VoiceLocalLlmKeyBox.Visibility = Visibility.Visible;
            App.Current.Logger.Debug("Settings: VoiceLocalLlm key hidden (PasswordBox shown)", "UI");
        }
        _voiceLocalLlmKeyVisible = visible;

        PressedIconSwap.UpdateKey(VoiceLocalLlmKeyVisibilityBtn,
            visible ? "BuddySettings.Icon.VisibilityOff.Default" : "BuddySettings.Icon.Visibility.Default");
        var tipKey = visible ? "L_TT_HideKey" : "L_TT_ShowKey";
        if (TryFindResource(tipKey) is string)
        {
            VoiceLocalLlmKeyVisibilityBtn.SetResourceReference(ToolTipProperty, tipKey);
            VoiceLocalLlmKeyVisibilityBtn.SetResourceReference(System.Windows.Automation.AutomationProperties.NameProperty, tipKey);
        }
        else
        {
            VoiceLocalLlmKeyVisibilityBtn.ToolTip = visible ? "Скрыть ключ" : "Показать ключ";
            System.Windows.Automation.AutomationProperties.SetName(
                VoiceLocalLlmKeyVisibilityBtn, (string)VoiceLocalLlmKeyVisibilityBtn.ToolTip);
        }
    }

    private void OnToggleVoiceLocalLlmKeyVisibility(object sender, RoutedEventArgs e)
        => SetVoiceLocalLlmKeyVisible(!_voiceLocalLlmKeyVisible);

    private void OnVoiceLocalLlmKeyPwdChanged(object sender, RoutedEventArgs e)
        => VoiceLocalLlmKeyTextBox.Text = VoiceLocalLlmKeyBox.Password;

    private void OnVoiceLocalLlmKeyTextChanged(object sender, TextChangedEventArgs e)
    {
        // Синхронизация с PasswordBox только в памяти поля (секрет в config пишет OnSave).
        if (_voiceLocalLlmKeyVisible) VoiceLocalLlmKeyBox.Password = VoiceLocalLlmKeyTextBox.Text;
    }

    /// <summary>Скопировать текущие значения основного подключения в голосовые поля (не сохраняя).</summary>
    private void OnVoiceCopyFromMain(object sender, RoutedEventArgs e)
    {
        VoiceBaseUrlBox.Text = _vm.BaseUrl;
        var key = _vm.ApiKey;
        VoiceApiKeyPwdBox.Password = key;
        VoiceApiKeyBox.Text = key;
        VoiceWsCheckResultText.Text = TryFindResource("L_SetVoice_CopiedFromMain") as string ?? "";
        VoiceWsCheckResultText.SetResourceReference(ForegroundProperty, "TextMutedBrush");
        ApplyVoiceCloudCapabilityUi();
    }

    // ---- Возможности облачного эндпоинта (провайдер-специфичные списки моделей/голосов) ----

    /// <summary>true, если поле Base URL указывает ровно на api.aimlapi.com —
    /// единый источник: <see cref="AimlapiVoiceCatalog.IsEndpoint"/> (точный
    /// хост, без субдоменов и «…aimlapi.com.*»).</summary>
    private bool IsVoiceAimlapiEndpoint =>
        AimlapiVoiceCatalog.IsEndpoint(VoiceBaseUrlBox.Text);

    /// <summary>Перестроить пункты модели/голоса под возможности текущего эндпоинта
    /// и показать/скрыть подсказки. На api.aimlapi.com список моделей — пять
    /// realtime-моделей каталога шлюза с документированными алиасами
    /// (<see cref="AimlapiVoiceCatalog"/>), список голосов — встроенные тембры
    /// выбранного семейства, а комбобокс протокола фиксируется на «Авто»:
    /// каждое семейство едет своим протоколом, и его выбирает транспорт, не UI.
    /// Ручной ввод (IsEditable) не трогаем — значения вне документированных
    /// списков отклонит валидация при сохранении/проверке. Неизвестные эндпоинты
    /// сохраняют свободные списки.</summary>
    private void ApplyVoiceCloudCapabilityUi()
    {
        var isAimlapi = IsVoiceAimlapiEndpoint;
        VoiceAimlapiHintText.Visibility = isAimlapi ? Visibility.Visible : Visibility.Collapsed;

        // Протокол на api.aimlapi.com не выбирается руками: у каждой модели
        // каталога свой wire-протокол (Realtime GA, xAI-диалект, GPT-Live,
        // Gemini Live), транспорт резолвит его из модели. Пункты остаются
        // (другие эндпоинты не трогаем), но комбобокс блокируется на «Авто».
        VoiceProtocolCombo.IsEnabled = !isAimlapi;
        if (isAimlapi)
        {
            // Запоминаем выбор до фиксации на «Авто» — при уходе с шлюза
            // возвращаем явный протокол, а не молчаливый «auto».
            if (VoiceProtocolCombo.SelectedIndex > 0)
                _protocolIndexBeforeAimlapi ??= VoiceProtocolCombo.SelectedIndex;
            VoiceProtocolCombo.SelectedIndex = 0;
            VoiceAimlapiProtocolHintText.Text =
                TryFindResource("L_SetVoice_AimlapiProtocolAuto") as string ?? "";
        }
        else if (_protocolIndexBeforeAimlapi is { } prev &&
                 prev < VoiceProtocolCombo.Items.Count)
        {
            VoiceProtocolCombo.SelectedIndex = prev;
            _protocolIndexBeforeAimlapi = null;
        }
        VoiceAimlapiProtocolHintText.Visibility =
            isAimlapi ? Visibility.Visible : Visibility.Collapsed;

        var curModel = VoiceModelCombo.Text;
        VoiceModelCombo.Items.Clear();
        if (isAimlapi)
        {
            // Пять realtime-моделей шлюза: canonical ID + документированные
            // алиасы (живой GET /v1/realtime/models 2026-11-20 + hint-блоки
            // «valid for» страниц api-references/realtime-models).
            foreach (var id in AimlapiVoiceCatalog.SelectorIds)
                VoiceModelCombo.Items.Add(new ComboBoxItem { Content = id });
        }
        else
        {
            foreach (var m in new[]
                     {
                         "gpt-realtime-2.1", "openai/gpt-realtime-2.1",
                         "gpt-realtime-2.1-mini", "openai/gpt-realtime-2.1-mini",
                         "gpt-4o-realtime-preview", "gpt-realtime",
                         "gemini-2.5-flash-native-audio",
                     })
                VoiceModelCombo.Items.Add(new ComboBoxItem { Content = m });
        }
        VoiceModelCombo.Text = curModel;

        // Голоса — строго выбранного семейства: на AIMLAPI сервер отвергает
        // чужой тембр ошибкой unsupported_voice, поэтому список голосов
        // пересобирается только под FindModel(текст модели).
        var model = isAimlapi ? AimlapiVoiceCatalog.FindModel(curModel) : null;
        RebuildVoiceNameItems(model);
        _lastAppliedAimlapiModelId = model?.Id;
        UpdateVoiceAimlapiFamilyHint();
    }

    /// <summary>Пересобрать пункты VoiceNameCombo, не трогая текущий текст.
    /// model != null — только голоса этого семейства AIMLAPI; иначе — свободный
    /// смешанный список известных тембров для прочих эндпоинтов.</summary>
    private void RebuildVoiceNameItems(AimlapiVoiceModel? model)
    {
        var curVoice = VoiceNameCombo.Text;
        VoiceNameCombo.Items.Clear();
        IEnumerable<string> voices = model?.VoiceNames
            ?? new[]
               {
                   "alloy", "ash", "ballad", "coral", "echo", "sage", "shimmer",
                   "verse", "marin", "cedar",
                   "Puck", "Charon", "Kore", "Fenrir", "Aoede", "Zephyr",
               };
        foreach (var v in voices)
            VoiceNameCombo.Items.Add(new ComboBoxItem { Content = v });
        VoiceNameCombo.Text = curVoice;
    }

    /// <summary>Нормализовать введённый голос к канонической форме из
    /// <see cref="AimlapiVoiceModel.VoiceNames"/> (OrdinalIgnoreCase — на провод
    /// и в конфиг уходит регистр каталога, не пользовательский). null — голос
    /// не из каталога модели; кастомный ввод/непустой текст сохраняется как есть.</summary>
    private static string? CanonicalAimlapiVoice(AimlapiVoiceModel? model, string? voice)
    {
        if (model == null || string.IsNullOrWhiteSpace(voice)) return null;
        var trimmed = voice.Trim();
        return model.VoiceNames.FirstOrDefault(v =>
            string.Equals(v, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Подсказка возможностей выбранного семейства AIMLAPI (лимиты
    /// провайдера по докам; неизвестная модель — общая строка).</summary>
    private void UpdateVoiceAimlapiFamilyHint()
    {
        if (!IsVoiceAimlapiEndpoint)
        {
            VoiceAimlapiFamilyHintText.Visibility = Visibility.Collapsed;
            return;
        }
        var key = AimlapiVoiceCatalog.FindModel(VoiceModelCombo.Text)?.Protocol switch
        {
            VoiceProtocolKind.GrokRealtime => "L_SetVoice_FamGrok",
            VoiceProtocolKind.GptLive => "L_SetVoice_FamGptLive",
            VoiceProtocolKind.GeminiLive => "L_SetVoice_FamGemini",
            VoiceProtocolKind.OpenAiRealtime => "L_SetVoice_FamGptRealtime",
            _ => "L_SetVoice_FamUnknown",
        };
        VoiceAimlapiFamilyHintText.Text = TryFindResource(key) as string ?? "";
        VoiceAimlapiFamilyHintText.Visibility = Visibility.Visible;
    }

    /// <summary>Смена модели на api.aimlapi.com: пересобрать список голосов под
    /// семейство и подставить голос — совместимый сохраняется, несовместимый
    /// заменяется дефолтом нового семейства (unsupported_voice не отправляем).</summary>
    private void OnVoiceModelChanged(object sender, TextChangedEventArgs e)
    {
        if (!_voiceTabLoaded || _suppressVoiceModelChanged || !IsVoiceAimlapiEndpoint) return;
        var model = AimlapiVoiceCatalog.FindModel(VoiceModelCombo.Text);
        // Текст набирают посимвольно — реагируем только на изменение
        // РАСПОЗНАННОЙ модели (клик по селектору или полный ручной ID).
        if (model?.Id == _lastAppliedAimlapiModelId)
        {
            UpdateVoiceAimlapiFamilyHint();
            return;
        }
        _lastAppliedAimlapiModelId = model?.Id;

        _suppressVoiceModelChanged = true;
        try
        {
            RebuildVoiceNameItems(model);
            if (model != null)
            {
                var voice = VoiceNameCombo.Text.Trim();
                if (voice.Length == 0
                    || !model.VoiceNames.Any(v =>
                        string.Equals(v, voice, StringComparison.OrdinalIgnoreCase)))
                {
                    VoiceNameCombo.Text = model.DefaultVoice;
                }
            }
        }
        finally { _suppressVoiceModelChanged = false; }
        UpdateVoiceAimlapiFamilyHint();
    }

    /// <summary>
    /// Валидация облачной части конфига из полей UI. На api.aimlapi.com протокол
    /// зафиксирован «Авто» (UI блокирует выбор), модель должна быть из каталога
    /// <see cref="AimlapiVoiceCatalog"/> (canonical ID или документированный
    /// алиас; сравнение OrdinalIgnoreCase — ComboBox редактируемый, регистр не
    /// наказываем), голос — из встроенных голосов этой модели, иначе шлюз отвечает
    /// unsupported_voice. Пустые поля = дефолты приложения (оба в каталоге).
    /// Кастомный ввод на других шлюзах всегда проходит — проверка только для
    /// точного хоста api.aimlapi.com.
    /// </summary>
    private bool TryValidateVoiceCloudConfig(out string? error)
    {
        error = null;
        if (IsVoiceLocalTransportSelected || !IsVoiceAimlapiEndpoint) return true;

        // Модель: пять realtime-моделей каталога AIMLAPI или их алиасы;
        // остальной ручной ввод — отказ до сети.
        var modelText = VoiceModelCombo.Text?.Trim() ?? "";
        if (modelText.Length == 0) modelText = VoiceConfig.DefaultModel;
        var model = AimlapiVoiceCatalog.FindModel(modelText);
        if (model == null)
        {
            error = string.Format(
                VoiceLoc("L_SetVoice_AimlapiBadModelFmt",
                    "Модель «{0}» не входит в realtime-каталог AIMLAPI. Доступны: {1}."),
                modelText,
                string.Join(", ", AimlapiVoiceCatalog.SelectorIds));
            return false;
        }

        // Голос/тембр: только встроенные голоса выбранной модели.
        var voiceName = VoiceNameCombo.Text?.Trim() ?? "";
        if (voiceName.Length == 0) voiceName = model.DefaultVoice;
        if (!model.VoiceNames.Any(v => string.Equals(v, voiceName, StringComparison.OrdinalIgnoreCase)))
        {
            error = string.Format(
                VoiceLoc("L_SetVoice_AimlapiBadVoiceFmt",
                    "Голос «{0}» не входит во встроенные голосы модели «{2}» — " +
                    "сервер отвечает unsupported_voice. Доступны: {1}."),
                voiceName,
                string.Join(", ", model.VoiceNames),
                model.Id);
            return false;
        }
        return true;
    }

    /// <summary>Показать ошибку валидации: и в статус-строке пробника, и в flash «Сохранить».</summary>
    private void ShowVoiceCloudValidationError(string? error)
    {
        if (string.IsNullOrEmpty(error)) return;
        App.Current.Logger.Warn($"Settings: voice cloud config rejected - {error}", "UI");
        VoiceWsCheckResultText.Text = error;
        VoiceWsCheckResultText.SetResourceReference(ForegroundProperty, "ErrorBrush");
        ShowSaveStatus(SaveFlash, error, "ErrorBrush", autoHide: false);
    }

    private void OnVoiceBaseUrlChanged(object sender, TextChangedEventArgs e)
    {
        if (!_voiceTabLoaded) return;
        ApplyVoiceCloudCapabilityUi();
    }


    // ---- Пресеты системной инструкции по режиму делегирования ----

    private void OnVoiceDelegationModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_voiceTabLoaded || _reflectingDelegationMode) return;
        // strict/balanced подставляют свой пресет; custom — текст редактируется руками.
        if (VoiceDelegationModeCombo.SelectedIndex is 0 or 1)
            VoiceSystemInstructionsBox.Text = VoiceConfig.GetPresetPrompt(
                VoiceDelegationModeCombo.SelectedIndex == 1 ? "balanced" : "strict");
    }

    private void OnVoiceResetInstructions(object sender, RoutedEventArgs e)
        => VoiceSystemInstructionsBox.Text = VoiceConfig.GetPresetPrompt(
            VoiceDelegationModeCombo.SelectedIndex switch
            {
                1 => "balanced",
                2 => "custom",
                _ => "strict",
            });

    /// <summary>Переход к редактору голосового промпта на вкладке «Промпты».</summary>
    private void OnVoiceOpenPrompts(object sender, RoutedEventArgs e)
        => SelectTabContaining(VoiceSystemInstructionsBox);

    // ---- BB-079: инструменты и политика ----

    /// <summary>Строки таблицы пользовательских голосовых команд (редактируются прямо в ItemsControl).</summary>
    private ObservableCollection<BuddyVoiceCommandRow>? _buddyVoiceCommands;

    private static void SelectComboByTag(ComboBox combo, string? tag, int fallback)
    {
        for (var i = 0; i < combo.Items.Count; i++)
            if (combo.Items[i] is ComboBoxItem { Tag: string t } &&
                string.Equals(t, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        combo.SelectedIndex = fallback;
    }

    private static string ComboTag(ComboBox combo, string fallback)
        => combo.SelectedItem is ComboBoxItem { Tag: string t } ? t : fallback;

    private void OnBuddyVoiceCommandAdd(object sender, RoutedEventArgs e)
    {
        _buddyVoiceCommands ??= new ObservableCollection<BuddyVoiceCommandRow>();
        if (BuddyVoiceCommandsList.ItemsSource == null)
            BuddyVoiceCommandsList.ItemsSource = _buddyVoiceCommands;
        // BB-081: предзаполненная валидная строка (реальный StableId каталога,
        // уникальный id/алиас, маркер «Не требуются») — раньше пустая строка
        // гарантированно не проходила ни одну проверку.
        var n = 1;
        while (_buddyVoiceCommands.Any(r =>
            string.Equals(r.Id?.Trim(), $"cmd-{n:00}", StringComparison.OrdinalIgnoreCase)))
            n++;
        _buddyVoiceCommands.Add(new BuddyVoiceCommandRow
        {
            Id = $"cmd-{n:00}",
            Title = UiText.Tr($"Голосовая команда {n}", $"Voice command {n}"),
            Enabled = true,
            AliasesText = UiText.Tr($"выполни cmd-{n:00}", $"run cmd-{n:00}"),
            ToolId = BuddyToolStableIds.FirstOrDefault(id =>
                string.Equals(id, "screen.ocr", StringComparison.OrdinalIgnoreCase))
                ?? BuddyToolStableIds.FirstOrDefault() ?? "",
            ArgumentsJson = BuddyVoiceCommandRow.NoArgsMarker,
        });
    }

    private void OnBuddyVoiceCommandRemove(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: BuddyVoiceCommandRow row })
            _buddyVoiceCommands?.Remove(row);
        if (_buddyVoiceCommands == null || _buddyVoiceCommands.Count == 0)
            BuddyVoiceCommandsError.Visibility = Visibility.Collapsed;
    }

    /// <summary>Синхронизирует таблицу голосовых команд с текущим конфигом (вызывается,
    /// когда модель добавляет/редактирует/удаляет команды через voice_commands_*).</summary>
    internal void SyncBuddyVoiceCommandsFromConfig()
    {
        var list = App.Current.Config.BuddyTools.VoiceCommands ?? new List<BuddyVoiceCommand>();
        _buddyVoiceCommands = new ObservableCollection<BuddyVoiceCommandRow>(
            list.Select(BuddyVoiceCommandRow.FromConfig));
        if (BuddyVoiceCommandsList != null)
            BuddyVoiceCommandsList.ItemsSource = _buddyVoiceCommands;
        if (BuddyVoiceCommandsError != null)
            BuddyVoiceCommandsError.Visibility = Visibility.Collapsed;
    }

    /// <summary>Список ошибок валидации голосовых команд: блок внимания под
    /// таблицей + первая ошибка в flash «Сохранить» (сам статус показывает OnSave).</summary>
    private void ShowBuddyVoiceCommandErrors(IReadOnlyList<BuddyVoiceCommandIssue> issues)
    {
        var text = UiText.Tr(
                "Голосовые команды — исправьте перед сохранением:",
                "Voice commands — fix before saving:")
            + "\n• " + string.Join("\n• ", issues.Take(6).Select(i => i.Message));
        if (issues.Count > 6)
            text += $"\n… +{issues.Count - 6}";
        BuddyVoiceCommandsError.Text = text;
        BuddyVoiceCommandsError.Visibility = Visibility.Visible;
        // Блок ошибок на вкладке «Голос»: пока она не выбрана, элемент не в
        // визуальном дереве и BringIntoView прокручивал бы невидимое (BB-081).
        SelectTabContaining(BuddyVoiceCommandsError);
        try { UpdateLayout(); } catch { /* best-effort */ }
        BuddyVoiceCommandsError.BringIntoView();
        App.Current.Logger.Warn(
            $"Settings: voice commands validation failed ({issues.Count} issues)", "UI");
        ShowSaveStatus(SaveFlash, UiText.Tr(
            "Голосовые команды не сохранены — есть ошибки",
            "Voice commands not saved — fix errors"), "ErrorBrush", autoHide: false);
    }

    /// <summary>Заполняет таблицу эффективных политик по живому каталогу и
    /// текущим значениям UI, включая ещё не сохранённые overrides.</summary>
    private void OnBuddyEffectivePoliciesExpanded(object sender, RoutedEventArgs e)
    {
        // BB-081: таблица строится по черновому состоянию — подписываемся на
        // правки строк override, иначе смена Key/Policy существующей строки
        // не обновляла её до переключения экспандера.
        HookBuddyOverridesNotifications();
        RebuildBuddyEffectivePolicies();
    }

    private bool _buddyOverridesHooked;

    /// <summary>Одноразовая подписка на изменения списков override (PropertyChanged
    /// строк цепляется через CollectionChanged). VM-коллекции живые и сами синкаются
    /// в _config.BuddyTools; здесь только триггер перестройки таблицы (BB-081).</summary>
    private void HookBuddyOverridesNotifications()
    {
        if (_buddyOverridesHooked) return;
        _buddyOverridesHooked = true;
        _vm.BuddyGroupOverrides.CollectionChanged += OnBuddyOverrideRowsChanged;
        _vm.BuddyToolOverrides.CollectionChanged += OnBuddyOverrideRowsChanged;
        // Строки, загруженные из конфига ДО первого раскрытия экспандера, тоже
        // должны триггерить перестройку — иначе правка Key/Policy существующей
        // строки не обновляла таблицу до переключения экспандера (BB-081).
        foreach (var r in _vm.BuddyGroupOverrides.Concat(_vm.BuddyToolOverrides))
        {
            r.PropertyChanged -= OnBuddyOverrideRowEdited;
            r.PropertyChanged += OnBuddyOverrideRowEdited;
        }
    }

    private void OnBuddyOverrideRowsChanged(object? sender,
        System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
            foreach (var r in e.OldItems.OfType<BuddyPolicyOverrideRow>())
                r.PropertyChanged -= OnBuddyOverrideRowEdited;
        if (e.NewItems != null)
            foreach (var r in e.NewItems.OfType<BuddyPolicyOverrideRow>())
            {
                // -/+ идемпотентно: повторный Add той же строки не плодит
                // двойные подписки.
                r.PropertyChanged -= OnBuddyOverrideRowEdited;
                r.PropertyChanged += OnBuddyOverrideRowEdited;
            }
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            // При Reset NewItems пуст — подписываем фактическое содержимое обеих
            // коллекций (idempotent -/+): уцелевшие строки не теряют хук.
            foreach (var r in _vm.BuddyGroupOverrides.Concat(_vm.BuddyToolOverrides))
            {
                r.PropertyChanged -= OnBuddyOverrideRowEdited;
                r.PropertyChanged += OnBuddyOverrideRowEdited;
            }
        OnBuddyPolicyComboChanged(this, null!);
    }

    private void OnBuddyOverrideRowEdited(object? sender,
        System.ComponentModel.PropertyChangedEventArgs e)
        => OnBuddyPolicyComboChanged(this, null!);

    private void OnBuddyPolicyComboChanged(object sender, SelectionChangedEventArgs e)
        => RefreshBuddyEffectivePoliciesIfExpanded();

    private void OnMainChatToolConsentChanged(object sender, RoutedEventArgs e)
        => RefreshBuddyEffectivePoliciesIfExpanded();

    private void RefreshBuddyEffectivePoliciesIfExpanded()
    {
        if (BuddyEffectivePoliciesExpander?.IsExpanded == true)
            RebuildBuddyEffectivePolicies();
    }

    private void RebuildBuddyEffectivePolicies()
    {
        if (BuddyEffectivePoliciesList == null) return;
        var catalog = App.Current.BuddyToolCatalog;
        if (catalog == null || catalog.All.Count == 0)
        {
            BuddyEffectivePoliciesList.ItemsSource = null;
            BuddyEffectivePoliciesEmpty.Visibility = Visibility.Visible;
            return;
        }
        BuddyEffectivePoliciesEmpty.Visibility = Visibility.Collapsed;

        var draft = new BuddyToolsConfig
        {
            VoicePolicy = ComboTag(BuddyVoicePolicyCombo, "AskEach"),
            MainLlmPolicy = ComboTag(BuddyMainPolicyCombo, "AskEach"),
            AllowAllMainChatTools = BuddyAllowAllMainChatToolsCheck.IsChecked == true,
            MemoryToolsPolicy = ComboTag(BuddyMemoryPolicyCombo, "AskEach"),
            // BB-081: ключ словаря — ConfigKey (actor-prefix «Voice:»/«MainLlm:» +
            // ключ, "" = applies-to-both), чтобы превью повторяло матрицу
            // провайдера: qualified tool > shared tool > qualified group >
            // shared group > база актора. OrdinalIgnoreCase — паритет с
            // BuildOverrideMap в VM и TryGetValue конфига.
            GroupOverrides = _vm.BuddyGroupOverrides
                .Where(r => !string.IsNullOrWhiteSpace(r.Key))
                .GroupBy(r => r.ConfigKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last().Policy,
                    StringComparer.OrdinalIgnoreCase),
            ToolOverrides = _vm.BuddyToolOverrides
                .Where(r => !string.IsNullOrWhiteSpace(r.Key))
                .GroupBy(r => r.ConfigKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last().Policy,
                    StringComparer.OrdinalIgnoreCase),
        };
        var provider = new ConfigBuddyToolPolicyProvider(() => draft);
        var voice = new BuddyToolOrigin(BuddyToolActor.Voice);
        var main = new BuddyToolOrigin(BuddyToolActor.MainLlm) { IsInteractiveMainChat = true };
        BuddyEffectivePoliciesList.ItemsSource = catalog.All
            .Select(t => new BuddyEffectivePolicyRow
            {
                StableId = t.Descriptor.StableId,
                Name = t.Descriptor.Name,
                Group = t.Descriptor.Group.ToString(),
                DetailText = BuddyEffectivePolicyRow.Tooltip(t.Descriptor),
                VoiceText = BuddyEffectivePolicyRow.Format(provider, voice, t.Descriptor),
                MainText = BuddyEffectivePolicyRow.Format(provider, main, t.Descriptor),
            })
            .ToList();
    }

    /// <summary>StableId'ы каталога Buddy-инструментов — единый источник имён для ToolId-комб.</summary>
    public IReadOnlyList<string> BuddyToolStableIds { get; private set; } = Array.Empty<string>();

    /// <summary>Имена групп инструментов — ключи BuddyTools.GroupOverrides в конфиге.</summary>
    public IReadOnlyList<string> BuddyToolGroupNames { get; } = Enum.GetNames<BuddyToolGroup>();

    private void OnBuddyGroupOverrideAdd(object sender, RoutedEventArgs e)
    {
        _vm.BuddyGroupOverrides.Add(new BuddyPolicyOverrideRow("", "Inherit"));
        OnBuddyPolicyComboChanged(sender, null!);
    }

    private void OnBuddyGroupOverrideRemove(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: BuddyPolicyOverrideRow row })
            _vm.BuddyGroupOverrides.Remove(row);
        OnBuddyPolicyComboChanged(sender, null!);
    }

    private void OnBuddyToolOverrideAdd(object sender, RoutedEventArgs e)
    {
        _vm.BuddyToolOverrides.Add(new BuddyPolicyOverrideRow("", "AskEach"));
        OnBuddyPolicyComboChanged(sender, null!);
    }

    private void OnBuddyToolOverrideRemove(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: BuddyPolicyOverrideRow row })
            _vm.BuddyToolOverrides.Remove(row);
        OnBuddyPolicyComboChanged(sender, null!);
    }

    private void OnBuddyGroupKeyComboLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ComboBox combo)
            combo.ItemsSource = BuddyToolGroupNames;
    }

    private void OnBuddyToolIdComboLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ComboBox combo)
        {
            combo.ItemsSource = BuddyToolStableIds;
            UpdateBuddyToolIdValidation(combo);
        }
    }

    private void OnBuddyToolIdTextChanged(object sender, TextChangedEventArgs e)
        => UpdateBuddyToolIdValidation(sender as ComboBox);

    private void OnBuddyToolIdSelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateBuddyToolIdValidation(sender as ComboBox);

    /// <summary>Подсветка неизвестного StableId + каталог-детали известного
    /// инструмента (name/description/схема аргументов) в тултипе. Для строки
    /// голосовой команды заодно обновляет поле аргументов: схема-подсказка,
    /// пример JSON и явное «Не требуются» для инструментов без параметров.
    /// Неизвестный id в строке команды блокирует сохранение (валидатор),
    /// в строке tool-override — допустим как пользовательская запись.</summary>
    private void UpdateBuddyToolIdValidation(ComboBox? combo)
    {
        if (combo == null) return;
        var id = (combo.Text ?? "").Trim();
        var catalog = App.Current.BuddyToolCatalog;
        var resolved = id.Length > 0 ? BuddyVoiceCommandTargets.Resolve(catalog, id) : null;
        var known = resolved != null;

        var argsBox = FindBuddyArgsBox(combo);
        if (known)
        {
            combo.ClearValue(ComboBox.BorderBrushProperty);
            combo.ToolTip = BuddyCatalogTooltip(resolved!);
        }
        else if (id.Length > 0)
        {
            combo.BorderBrush = _toolIdWarnBrush;
            // В строке команды неизвестный id — ошибка сохранения, в override — кастом.
            var warnKey = argsBox != null
                ? "L_SetBuddyTools_CmdToolUnknown" : "L_SetBuddyTools_UnknownTool";
            combo.ToolTip = TryFindResource(warnKey) as string ?? "Unknown tool id";
        }
        else
        {
            combo.ClearValue(ComboBox.BorderBrushProperty);
            if (combo.Tag is string baseKey)
                combo.SetResourceReference(FrameworkElement.ToolTipProperty, baseKey);
        }
        if (argsBox != null)
            UpdateBuddyCommandArgsUi(argsBox, resolved);
    }

    /// <summary>Тултип «карточка инструмента» из живого каталога: имя, описание,
    /// группа/риск, JSON-схема аргументов и ограничения (BB-081).</summary>
    private string BuddyCatalogTooltip(BuddyToolDescriptor d)
    {
        var sb = new StringBuilder()
            .Append(d.Name).Append(" — ").Append(ShortOneLine(d.Description, 220))
            .Append('\n').Append(UiText.Tr("группа: ", "group: ")).Append(d.Group)
            .Append(UiText.Tr(" · риск: ", " · risk: ")).Append(d.Risk);
        if (d.RequiresConfirmation)
            // RequiresConfirmation — маркер риска, не отдельный gate: при AskEach
            // карточка помечается «обязательное действие», при AllowAll вызов
            // идёт без UI (см. BuddyToolContracts / dispatcher BB-080).
            sb.Append(UiText.Tr(" · при AskEach — карточка подтверждения",
                                " · under AskEach — confirmation card"));
        var schema = d.ParametersJsonSchema?.ToJsonString();
        if (!string.IsNullOrEmpty(schema) && schema != "{}")
            sb.Append('\n').Append(UiText.Tr("args-схема: ", "args schema: ")).Append(schema);
        if (!string.IsNullOrWhiteSpace(d.Limitations))
            sb.Append('\n').Append(UiText.Tr("ограничения: ", "limits: "))
              .Append(ShortOneLine(d.Limitations, 200));
        return sb.ToString();
    }

    /// <summary>Найти TextBox аргументов той же строки шаблона команды
    /// (Tag="BuddyArgs" в XAML). null — комбо не в строке команды (override-список).</summary>
    private static System.Windows.Controls.TextBox? FindBuddyArgsBox(DependencyObject? node)
    {
        // Комбо лежит внутри Grid строки: поднимаемся до Grid с нашим маркером
        // среди детей и делаем BFS по VisualTree (шаблон — один Grid на строку).
        var grid = node as FrameworkElement;
        while (grid != null && grid is not Grid) grid = grid.Parent as FrameworkElement;
        if (grid == null) return null;
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(grid);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is System.Windows.Controls.TextBox tb &&
                tb.Tag is string tag && tag == "BuddyArgs")
                return tb;
            var count = VisualTreeHelper.GetChildrenCount(cur);
            for (var i = 0; i < count; i++)
                queue.Enqueue(VisualTreeHelper.GetChild(cur, i));
        }
        return null;
    }

    /// <summary>Подсказка поля аргументов по выбранному инструменту: базовая
    /// подсказка + схема + живой пример из required-свойств. Для инструментов
    /// без параметров поле заполняется явным «Не требуются» (маркер UI,
    /// в конфиг пишется пустая строка); при переходе на инструмент с
    /// параметрами маркер убирается, чтобы валидатор не увидел текст.</summary>
    private void UpdateBuddyCommandArgsUi(System.Windows.Controls.TextBox argsBox, BuddyToolDescriptor? d)
    {
        var baseTip = TryFindResource("L_SetBuddyTools_CmdArgsTip") as string ?? "";
        if (d == null)
        {
            argsBox.ToolTip = baseTip;
            return;
        }

        var props = d.ParametersJsonSchema?["properties"] as JsonObject;
        if (props == null || props.Count == 0)
        {
            // Инструмент без параметров: показываем маркер — явно и валидации не мешает.
            var cur = (argsBox.Text ?? "").Trim();
            if (cur.Length == 0 || cur == "{}")
                argsBox.Text = BuddyVoiceCommandRow.NoArgsMarker;
            argsBox.ToolTip = baseTip + "\n" + UiText.Tr(
                $"У «{d.Name}» параметров нет — оставьте «{BuddyVoiceCommandRow.NoArgsMarker}».",
                $"'{d.Name}' takes no arguments — keep '{BuddyVoiceCommandRow.NoArgsMarker}'.");
            return;
        }

        if (string.Equals((argsBox.Text ?? "").Trim(),
                          BuddyVoiceCommandRow.NoArgsMarker, StringComparison.OrdinalIgnoreCase))
            argsBox.Clear();

        var example = BuddyArgsExample(d.ParametersJsonSchema);
        argsBox.ToolTip = baseTip
            + "\n" + UiText.Tr("Схема ", "Schema ") + d.Name + ": " + d.ParametersJsonSchema!.ToJsonString()
            + (example != null
                ? "\n" + UiText.Tr("Пример: ", "Example: ") + example
                : "");
    }

    /// <summary>Мини-пример JSON-аргументов по схеме инструмента: все required
    /// + до двух необязательных, значения-заглушки по типу (enum — первый).</summary>
    private static string? BuddyArgsExample(JsonObject? schema)
    {
        var props = schema?["properties"] as JsonObject;
        if (props == null || props.Count == 0) return null;
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema!["required"] is JsonArray req)
            foreach (var r in req)
                if (r?.GetValue<string>() is { } s) required.Add(s);

        var picked = props
            .OrderBy(kv => required.Contains(kv.Key) ? 0 : 1)
            .Take(Math.Max(1, Math.Min(3, required.Count + 2)));
        var parts = picked.Select(kv => "\"" + kv.Key + "\":" + SampleArgValue(kv.Value as JsonObject));
        return "{" + string.Join(",", parts) + "}";
    }

    private static string SampleArgValue(JsonObject? prop)
    {
        if (prop?["enum"] is JsonArray { Count: > 0 } en && en[0] != null)
            return en[0]!.ToJsonString();
        return prop?["type"]?.GetValue<string>() switch
        {
            "string" => "\"…\"",
            "integer" => "1",
            "number" => "1.0",
            "boolean" => "true",
            "array" => "[]",
            "object" => "{}",
            _ => "\"…\"",
        };
    }

    private static string ShortOneLine(string? s, int max)
    {
        var t = (s ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return t.Length > max ? t[..max] + "…" : t;
    }

    private static readonly SolidColorBrush _toolIdWarnBrush =
        new(Color.FromRgb(0xE1, 0xB8, 0x5A));

    // ---- Проверка голосового WebSocket ----

    private async void OnCheckVoiceWs(object sender, RoutedEventArgs e)
    {
        if (VoiceWebSocketProbeHandler == null)
        {
            VoiceWsCheckResultText.Text = TryFindResource("L_SetVoice_WsNoHandler") as string ?? "Probe unavailable";
            VoiceWsCheckResultText.SetResourceReference(ForegroundProperty, "WarnBrush");
            return;
        }

        // Заведомо неподдерживаемая комбинация на доказанном эндпоинте — не тратим
        // коннект: та же валидация, что и у «Сохранить».
        if (!TryValidateVoiceCloudConfig(out var voiceErr))
        {
            ShowVoiceCloudValidationError(voiceErr);
            return;
        }

        _voiceWsCts?.Cancel();
        _voiceWsCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        CheckVoiceWsBtn.IsEnabled = false;
        VoiceWsCheckResultText.Text = TryFindResource("L_SetVoice_WsChecking") as string ?? "…";
        VoiceWsCheckResultText.SetResourceReference(ForegroundProperty, "TextMutedBrush");
        App.Current.Logger.Info($"Settings: voice WS probe started, url={VoiceBaseUrlBox.Text}", "UI");

        // Клон конфига из полей UI — живой конфиг не трогаем до OnSave.
        // Та же нормализация, что у «Сохранить»: на AIMLAPI модель → canonical,
        // протокол "auto" (резолвер транспорта), пустой голос → дефолт семейства.
        var aimlapiModel = IsVoiceAimlapiEndpoint
            ? AimlapiVoiceCatalog.FindModel(
                string.IsNullOrWhiteSpace(VoiceModelCombo.Text)
                    ? VoiceConfig.DefaultModel : VoiceModelCombo.Text)
            : null;
        var cfg = new VoiceConfig
        {
            BaseUrl = VoiceBaseUrlBox.Text.Trim(),
            VoiceApiKey = _voiceApiKeyVisible ? VoiceApiKeyBox.Text : VoiceApiKeyPwdBox.Password,
            Protocol = aimlapiModel != null
                ? "auto"
                : VoiceProtocolCombo.SelectedIndex switch
                {
                    1 => "openai-realtime",
                    2 => "gemini-live",
                    3 => "grok-realtime",
                    4 => "gpt-live",
                    _ => "auto",
                },
            Model = aimlapiModel?.Id
                ?? (string.IsNullOrWhiteSpace(VoiceModelCombo.Text) ? VoiceConfig.DefaultModel : VoiceModelCombo.Text.Trim()),
            VoiceName = string.IsNullOrWhiteSpace(VoiceNameCombo.Text)
                ? (aimlapiModel?.DefaultVoice ?? VoiceConfig.DefaultVoiceName)
                : CanonicalAimlapiVoice(aimlapiModel, VoiceNameCombo.Text)
                  ?? VoiceNameCombo.Text.Trim(),
            SystemInstructions = VoiceSystemInstructionsBox.Text.Trim(),
            ContextBudgetTokens = (int)Math.Round(VoiceContextBudgetSlider.Value),
        };

        try
        {
            var r = await VoiceWebSocketProbeHandler(cfg, _voiceWsCts.Token).ConfigureAwait(true);
            VoiceWsCheckResultText.Text = FormatVoiceProbeResult(r);
            VoiceWsCheckResultText.SetResourceReference(ForegroundProperty, r.Ok ? "SuccessBrush" : "ErrorBrush");
            App.Current.Logger.Info($"Settings: voice WS probe ok={r.Ok}", "UI");
        }
        catch (OperationCanceledException)
        {
            VoiceWsCheckResultText.Text = TryFindResource("L_SetVoice_WsTimeout") as string ?? "Timeout";
            VoiceWsCheckResultText.SetResourceReference(ForegroundProperty, "WarnBrush");
        }
        catch (Exception ex)
        {
            VoiceWsCheckResultText.Text =
                string.Format(TryFindResource("L_SetVoice_WsFailFmt") as string ?? "{0}", ex.Message);
            VoiceWsCheckResultText.SetResourceReference(ForegroundProperty, "ErrorBrush");
            App.Current.Logger.Warn($"Settings: voice WS probe failed - {ex.Message}", "UI");
        }
        finally
        {
            CheckVoiceWsBtn.IsEnabled = true;
        }
    }

    /// <summary>Формат результата проверки: [OK]/[FAIL], протокол, латентность, HTTP-диагностика.</summary>
    private string FormatVoiceProbeResult(VoiceWebSocketProbeResult r)
    {
        var okKey = r.Ok ? "L_SetVoice_WsOk" : "L_SetVoice_WsFail";
        var prefix = TryFindResource(okKey) as string ?? (r.Ok ? "[OK]" : "[FAIL]");
        var lat = r.Ok ? $" · {r.HandshakeLatencyMs:F0} ms" : "";
        var http = r.HttpStatusCode is { } code ? $" · HTTP {code}" : "";
        var err = string.IsNullOrEmpty(r.ErrorMessage) ? "" : $" — {r.ErrorMessage}";
        var ep = string.IsNullOrEmpty(r.EndpointSummary) ? "" : $" · {r.EndpointSummary}";
        return $"{prefix} [{r.ResolvedProtocol}]{lat}{http}{ep}{err}";
    }


    // ==================== Этап 2: локальный каскад (UI-хендлеры) ====================

    /// <summary>Текущий выбор режима транспорта в UI (без записи в конфиг).</summary>
    private bool IsVoiceLocalTransportSelected => VoiceTransportCombo.SelectedIndex == 1;

    /// <summary>Собрать клон VoiceLocalConfig из полей UI — живой конфиг не трогаем до OnSave.</summary>
    private VoiceLocalConfig BuildVoiceLocalConfig()
    {
        return new VoiceLocalConfig
        {
            LocalSttModelPath = VoiceLocalSttPathBox.Text.Trim(),
            EndpointSilenceMs = (int)Math.Round(VoiceLocalEndpointSlider.Value),
            UseMainLlm = VoiceLocalLlmModeCombo.SelectedIndex == 1,
            LocalVoiceLlmUrl = VoiceLocalLlmUrlBox.Text.Trim(),
            LocalVoiceLlmApiKey = _voiceLocalLlmKeyVisible
                ? VoiceLocalLlmKeyTextBox.Text : VoiceLocalLlmKeyBox.Password,
            LocalVoiceLlmModel = VoiceLocalLlmModelCombo.Text.Trim(),
            // 2.61.0: в комбо один пункт — Silero 5.6 (Qwen снят с рантайма).
            TtsEngine = "silero-v56",
            TtsAcceleration = VoiceLocalTtsAccelCombo.SelectedIndex switch
            {
                1 => "cuda",
                2 => "dml",
                3 => "cpu",
                _ => "auto",
            },
            ModelsDirectory = VoiceLocalTtsModelsDirBox.Text.Trim(),
            VoicePreset = VoiceLocalTtsVoicePresetCombo.SelectedIndex switch
            {
                1 => "dmitri",
                2 => "custom",
                _ => "denis",
            },
            ReferenceWavPath = VoiceLocalTtsRefWavBox.Text.Trim(),
            ReferenceTranscript = VoiceLocalTtsRefTranscriptBox.Text.Trim(),
            SileroSpeaker = VoiceLocalTtsSileroSpeakerCombo.SelectedValue as string ?? "xenia",
            SpeechSpeed = VoiceLocalTtsSpeedSlider.Value,
            UnloadModelsOnClose = VoiceLocalTtsUnloadOnCloseCheck.IsChecked == true,
            UnloadIdleMinutes = (int)Math.Round(VoiceLocalTtsIdleSlider.Value),
        };
    }

    /// <summary>
    /// Разрешённый эндпоинт локальной LLM из полей UI. При режиме «как в основном LLM»
    /// подставляет BaseUrl/ApiKey/ChatModel из _vm.Config.Api. ExtraHeaders берём из
    /// профиля провайдера (LlmProviderRegistry.Resolve): для бэкенда подписки
    /// ChatGPT/Codex там x-opencode-session/x-codex-routing-hint. Плейсхолдеры
    /// "{session}"/"{model}" раскрываем здесь — стабильный sessionId кэшируется в поле
    /// окна, клиенту остаются готовые значения.
    /// </summary>
    private LocalVoiceLlmEndpoint BuildVoiceLocalLlmEndpoint()
    {
        var local = BuildVoiceLocalConfig();
        ApiConfig api;
        if (local.UseMainLlm)
        {
            api = _vm.Config.Api;
        }
        else
        {
            // Отдельный эндпоинт: синтетический ApiConfig, чтобы Resolve подобрал
            // профиль по BaseUrl (infer: lmstudio/ollama/custom → bearer или none).
            api = new ApiConfig
            {
                BaseUrl = local.LocalVoiceLlmUrl,
                ApiKey = local.LocalVoiceLlmApiKey,
                ChatModel = local.LocalVoiceLlmModel,
            };
        }

        var profile = LlmProviderRegistry.Resolve(api);
        var sessionId = _voiceLocalLlmSessionId ??= Guid.NewGuid().ToString("N");
        IReadOnlyDictionary<string, string>? headers = null;
        if (profile.ExtraHeaders.Count > 0)
        {
            var resolved = new Dictionary<string, string>(profile.ExtraHeaders.Count);
            foreach (var (name, value) in profile.ExtraHeaders)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                var v = value.Replace("{session}", sessionId);
                if (v.Contains("{model}", StringComparison.Ordinal))
                    v = v.Replace("{model}", api.ChatModel ?? "");
                resolved[name] = v;
            }
            if (resolved.Count > 0) headers = resolved;
        }

        return new LocalVoiceLlmEndpoint(
            BaseUrl: api.BaseUrl,
            ApiKey: api.ApiKey,
            Model: api.ChatModel ?? string.Empty,
            ExtraHeaders: headers,
            UsesMainLlm: local.UseMainLlm);
    }

    private string VoiceLoc(string key, string fallback)
        => TryFindResource(key) as string ?? fallback;

    private void ApplyVoiceTransportUi()
    {
        var isLocal = IsVoiceLocalTransportSelected;
        VoiceCloudPanel.Visibility = isLocal ? Visibility.Collapsed : Visibility.Visible;
        VoiceLocalPanel.Visibility = isLocal ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyVoiceLocalLlmModeUi()
    {
        VoiceLocalLlmPanel.IsEnabled = VoiceLocalLlmModeCombo.SelectedIndex != 1;
    }

    private void ApplyVoiceLocalTtsVoicePresetUi()
    {
        var isCustom = VoiceLocalTtsVoicePresetCombo.SelectedIndex == 2;
        VoiceLocalTtsCustomPanel.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnVoiceTransportChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_voiceTabLoaded) return;
        ApplyVoiceTransportUi();
        if (IsVoiceLocalTransportSelected) RefreshVoiceLocalStatuses();
    }

    private void OnVoiceLocalLlmModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_voiceTabLoaded) return;
        ApplyVoiceLocalLlmModeUi();
    }

    private void OnVoiceLocalTtsVoicePresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_voiceTabLoaded) return;
        ApplyVoiceLocalTtsVoicePresetUi();
    }

    /// <summary>
    /// 2.61.0: Qwen3-TTS снят с рантайма — в комбо остался один пункт (Silero 5.6).
    /// Все Qwen-панели (ускорение, GPU-выбор, пресеты/клонирование голоса,
    /// VRAM-индикатор) всегда Collapsed; видна только Silero-панель. Панели
    /// оставлены в XAML для будущего ре-энейбла — логика сведена к одной ветке.
    /// </summary>
    private void SyncVoiceLocalTtsPanelsVisibility()
    {
        VoiceLocalTtsQwenPanel.Visibility = Visibility.Collapsed;
        VoiceLocalTtsSileroPanel.Visibility = Visibility.Visible;
        VoiceLocalTtsGpuPanel.Visibility = Visibility.Collapsed;
        VoiceLocalTtsGpuDevicePanel.Visibility = Visibility.Collapsed;
        VoiceLocalGpuText.Visibility = Visibility.Collapsed;
    }

    private void OnVoiceLocalTtsEngineChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_voiceTabLoaded) return;
        SyncVoiceLocalTtsPanelsVisibility();
    }

    // ---- Лимиты железа локального каскада (2.54.0) ----

    /// <summary>Список GPU для локального TTS/Omni: «-1» = авто, далее индексы
    /// GpuEnumerator.List(). Тот же паттерн, что у SttGpuDeviceCombo на вкладке
    /// Аудио.</summary>
    private void FillVoiceLocalGpuCombo(int savedIndex)
    {
        VoiceLocalGpuCombo.Items.Clear();
        VoiceLocalGpuCombo.Items.Add(new ComboBoxItem
        {
            Tag = "-1",
            Content = VoiceLoc("L_SetVoiceL_GpuAuto", "Авто (лучший GPU)"),
        });
        try
        {
            foreach (var gpu in BrainstormBuddy.Native.GpuEnumerator.List())
            {
                VoiceLocalGpuCombo.Items.Add(new ComboBoxItem
                {
                    Tag = gpu.Index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Content = $"{gpu.Index}: {gpu.Name} ({gpu.VramMb} МБ)",
                });
            }
        }
        catch (Exception ex)
        {
            App.Current.Logger.Debug($"Settings: GPU enum for VoiceLocalGpuCombo failed: {ex.Message}", "UI");
        }
        // Сохранённый индекс мог отсутствовать (GPU сняли/переименовали) —
        // добавляем его пунктом, чтобы не потерять значение в конфиге.
        if (savedIndex >= 0 && VoiceLocalGpuCombo.Items.OfType<ComboBoxItem>()
                .All(i => i.Tag as string != savedIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)))
        {
            VoiceLocalGpuCombo.Items.Add(new ComboBoxItem
            {
                Tag = savedIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Content = $"{savedIndex}: GPU {savedIndex}",
            });
        }
        SelectComboByTag(VoiceLocalGpuCombo,
            savedIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), fallback: 0);
    }

    /// <summary>Потоки CPU для локальных ONNX-сессий: «0» = авто + стандартные
    /// значения, отфильтрованные по ProcessorCount (плюс сохранённое значение,
    /// если оно не из списка).</summary>
    private void FillVoiceLocalCpuThreadsCombo(int savedThreads)
    {
        VoiceLocalCpuThreadsCombo.Items.Clear();
        VoiceLocalCpuThreadsCombo.Items.Add(new ComboBoxItem
        {
            Tag = "0",
            Content = VoiceLoc("L_SetVoiceL_CpuThreadsAuto", "Авто (0)"),
        });
        var cores = Math.Max(1, Environment.ProcessorCount);
        var options = new[] { 1, 2, 4, 6, 8, 12, 16 }
            .Where(n => n <= cores)
            .ToList();
        if (savedThreads > 0 && !options.Contains(savedThreads)) options.Add(savedThreads);
        foreach (var n in options.OrderBy(n => n))
        {
            VoiceLocalCpuThreadsCombo.Items.Add(new ComboBoxItem
            {
                Tag = n.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Content = n.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
        }
        SelectComboByTag(VoiceLocalCpuThreadsCombo,
            Math.Max(0, savedThreads).ToString(System.Globalization.CultureInfo.InvariantCulture), fallback: 0);
    }

    /// <summary>Выбор «cpu» в ускорении TTS отключает выбор GPU.</summary>
    private void ApplyVoiceLocalGpuEnabledUi()
    {
        var cpuOnly = VoiceLocalTtsAccelCombo.SelectedIndex == 3;
        VoiceLocalGpuCombo.IsEnabled = !cpuOnly;
    }

    private void OnVoiceLocalTtsAccelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_voiceTabLoaded) return;
        ApplyVoiceLocalGpuEnabledUi();
    }

    private void OnVoiceLocalCpuPercentChanged(object sender,
        System.Windows.RoutedPropertyChangedEventArgs<double> e)
    {
        if (VoiceLocalCpuPercentValue == null) return;
        var pct = (int)Math.Round(e.NewValue);
        VoiceLocalCpuPercentValue.Text = pct >= 100
            ? VoiceLoc("L_SetVoiceL_CpuPercentUnlimited", "100% — без лимита")
            : $"{pct}%";
    }

    // ---- Файловые диалоги ----

    private void OnVoiceLocalSttBrowse(object sender, RoutedEventArgs e)
    {
        try
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = VoiceLoc("L_SetVoiceL_SttPathPick", "Файл модели GigaAM v3 (onnx)"),
                Filter = "ONNX (*.onnx)|*.onnx|" + VoiceLoc("L_SetVoiceL_AllFiles", "Все файлы") + " (*.*)|*.*",
                CheckFileExists = false,
            };
            if (dlg.ShowDialog(this) == true) VoiceLocalSttPathBox.Text = dlg.FileName;
        }
        catch (Exception ex) { App.Current.Logger.Error("Settings: voice local STT browse failed", ex, "UI"); }
    }

    private void OnVoiceLocalTtsModelsBrowse(object sender, RoutedEventArgs e)
    {
        try
        {
            using var dlg = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = VoiceLoc("L_SetVoiceL_ModelsDirPick", "Каталог локальных TTS-моделей"),
                ShowNewFolderButton = true,
            };
            var cur = VoiceLocalTtsModelsDirBox.Text.Trim();
            if (cur.Length > 0 && Directory.Exists(cur)) dlg.SelectedPath = cur;
            if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                VoiceLocalTtsModelsDirBox.Text = dlg.SelectedPath;
        }
        catch (Exception ex) { App.Current.Logger.Error("Settings: voice TTS models dir browse failed", ex, "UI"); }
    }

    private void OnVoiceLocalTtsRefWavBrowse(object sender, RoutedEventArgs e)
    {
        try
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = VoiceLoc("L_SetVoiceL_RefWavPick", "Референсный WAV голоса"),
                Filter = "WAV (*.wav)|*.wav|" + VoiceLoc("L_SetVoiceL_AllFiles", "Все файлы") + " (*.*)|*.*",
            };
            if (dlg.ShowDialog(this) == true) VoiceLocalTtsRefWavBox.Text = dlg.FileName;
        }
        catch (Exception ex) { App.Current.Logger.Error("Settings: voice TTS ref wav browse failed", ex, "UI"); }
    }

    // ---- Статусы: STT + TTS + GPU ----

    /// <summary>Обновить строки статуса STT/TTS/GPU (вызывается из init, переключателя и кнопки «Обновить»).</summary>
    private void RefreshVoiceLocalStatuses()
    {
        if (!_voiceTabLoaded) return;
        RefreshVoiceLocalSttStatus();
        RefreshVoiceLocalTtsStatus();
        RefreshVoiceLocalGpuStatus();
    }

    private void RefreshVoiceLocalSttStatus()
    {
        var local = BuildVoiceLocalConfig();
        var (onnx, _) = GigaamV3ModelResolver.Resolve(
            local.LocalSttModelPath,
            new[]
            {
                Path.Combine(App.Current.AppDataDir, "models"),
                Path.Combine(AppContext.BaseDirectory, "models"),
            });

        string text;
        string brush = "TextMutedBrush";
        var st = VoiceLocalSttStatusHandler?.Invoke(local);
        if (st != null)
        {
            if (!st.ModelFound)
            {
                text = VoiceLoc("L_SetVoiceL_SttMissing", "Модель GigaAM v3 не найдена")
                    + (string.IsNullOrEmpty(st.ErrorMessage) ? "" : $" — {st.ErrorMessage}");
                brush = "ErrorBrush";
            }
            else
            {
                var loaded = st.EngineLoaded
                    ? VoiceLoc("L_SetVoiceL_SttLoaded", "движок загружен")
                    : VoiceLoc("L_SetVoiceL_SttNotLoaded", "движок не загружен");
                var backend = string.IsNullOrEmpty(st.Backend) ? "" : $" · {st.Backend}";
                var path = string.IsNullOrEmpty(st.ModelPath) ? "" : $" · {st.ModelPath}";
                text = $"{VoiceLoc("L_SetVoiceL_SttOk", "Модель GigaAM v3 найдена")}{path} · {loaded}{backend}";
                brush = st.EngineLoaded ? "SuccessBrush" : "WarnBrush";
            }
        }
        else if (onnx != null)
        {
            text = $"{VoiceLoc("L_SetVoiceL_SttOk", "Модель GigaAM v3 найдена")} · {onnx}";
            brush = "SuccessBrush";
        }
        else
        {
            text = VoiceLoc("L_SetVoiceL_SttMissing", "Модель GigaAM v3 не найдена");
            brush = "ErrorBrush";
        }
        VoiceLocalSttStatusText.Text = text;
        VoiceLocalSttStatusText.SetResourceReference(ForegroundProperty, brush);
    }

    private void RefreshVoiceLocalTtsStatus()
    {
        var handler = VoiceLocalTtsInspectHandler;
        if (handler == null)
        {
            VoiceLocalTtsStatusText.Text = VoiceLoc("L_SetVoiceL_TtsStatusNoHandler",
                "Статус TTS недоступен (хендлер не подключён)");
            VoiceLocalTtsStatusText.SetResourceReference(ForegroundProperty, "TextMutedBrush");
            return;
        }
        try
        {
            var statuses = handler(BuildVoiceLocalConfig());
            if (statuses.Count == 0)
            {
                VoiceLocalTtsStatusText.Text = VoiceLoc("L_SetVoiceL_TtsStatusEmpty", "Движки TTS не зарегистрированы");
                VoiceLocalTtsStatusText.SetResourceReference(ForegroundProperty, "TextMutedBrush");
                return;
            }
            var parts = statuses.Select(s =>
            {
                var state = s.IsLoaded
                    ? VoiceLoc("L_SetVoiceL_TtsLoaded", "загружен")
                    : VoiceLoc("L_SetVoiceL_TtsUnloaded", "не загружен");
                var vram = s.EstimatedVramMb > 0
                    ? $" · {string.Format(VoiceLoc("L_SetVoiceL_VramEstFmt", "VRAM (оценка) {0} МБ"), s.EstimatedVramMb)}"
                    : "";
                var err = string.IsNullOrEmpty(s.ErrorMessage) ? "" : $" — {s.ErrorMessage}";
                var avail = s.Available ? "" : $" ({VoiceLoc("L_SetVoiceL_TtsUnavailable", "недоступен")})";
                return $"{s.DisplayName}{avail}: {s.ActiveBackend} · {state}{vram}{err}";
            });
            VoiceLocalTtsStatusText.Text = string.Join(Environment.NewLine, parts);
            var anyErr = statuses.Any(s => !s.Available || !string.IsNullOrEmpty(s.ErrorMessage));
            var anyLoaded = statuses.Any(s => s.IsLoaded);
            VoiceLocalTtsStatusText.SetResourceReference(ForegroundProperty,
                anyErr ? "WarnBrush" : anyLoaded ? "SuccessBrush" : "TextMutedBrush");
        }
        catch (Exception ex)
        {
            VoiceLocalTtsStatusText.Text = ex.Message;
            VoiceLocalTtsStatusText.SetResourceReference(ForegroundProperty, "ErrorBrush");
        }
    }

    private async void RefreshVoiceLocalGpuStatus()
    {
        var handler = VoiceLocalGpuInfoHandler;
        if (handler == null)
        {
            VoiceLocalGpuText.Text = "";
            return;
        }
        // nvidia-smi — внешний процесс (до ~2,5 с): пробуем в фоне, чтобы не стопить
        // открытие вкладки и переключение транспорта. Seq отбрасывает устаревший ответ.
        var seq = ++_voiceLocalGpuRefreshSeq;
        LocalTtsGpuMemoryInfo g;
        try { g = await Task.Run(handler).ConfigureAwait(true); }
        catch (Exception ex)
        {
            if (seq == _voiceLocalGpuRefreshSeq) VoiceLocalGpuText.Text = ex.Message;
            return;
        }
        if (seq != _voiceLocalGpuRefreshSeq) return;
        VoiceLocalGpuText.Text = !g.HasNvidiaGpu
            ? VoiceLoc("L_SetVoiceL_GpuNone", "NVIDIA GPU не обнаружена — TTS будет работать на CPU/DirectML")
            : string.Format(VoiceLoc("L_SetVoiceL_GpuFmt", "GPU: {0} · VRAM {1}/{2} МБ занято"),
                g.GpuName, g.UsedVramMb, g.TotalVramMb);
    }

    private void OnVoiceLocalRefreshStatuses(object sender, RoutedEventArgs e)
        => RefreshVoiceLocalStatuses();

    // ---- Локальная LLM: список моделей и проверка отклика ----

    private CancellationTokenSource RenewVoiceLocalOpCts(int timeoutSec)
    {
        try { _voiceLocalOpCts?.Cancel(); } catch { /* уже отменён */ }
        _voiceLocalOpCts?.Dispose();
        _voiceLocalOpCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        return _voiceLocalOpCts;
    }

    private async void OnVoiceLocalLlmLoadModels(object sender, RoutedEventArgs e)
    {
        var handler = VoiceLocalLlmFetchModelsHandler;
        if (handler == null)
        {
            VoiceLocalLlmProbeResultText.Text = VoiceLoc("L_SetVoice_WsNoHandler", "Проверка недоступна (хендлер не подключён)");
            VoiceLocalLlmProbeResultText.SetResourceReference(ForegroundProperty, "WarnBrush");
            return;
        }
        var ct = RenewVoiceLocalOpCts(20).Token;
        VoiceLocalLlmLoadModelsBtn.IsEnabled = false;
        try
        {
            var models = await handler(BuildVoiceLocalLlmEndpoint(), ct).ConfigureAwait(true);
            VoiceLocalLlmModelCombo.Items.Clear();
            foreach (var m in models) VoiceLocalLlmModelCombo.Items.Add(m);
            VoiceLocalLlmProbeResultText.Text = string.Format(
                VoiceLoc("L_SetVoiceL_ModelsLoadedFmt", "Загружено моделей: {0}"), models.Count);
            VoiceLocalLlmProbeResultText.SetResourceReference(ForegroundProperty,
                models.Count > 0 ? "SuccessBrush" : "WarnBrush");
        }
        catch (OperationCanceledException)
        {
            VoiceLocalLlmProbeResultText.Text = VoiceLoc("L_SetVoice_WsTimeout", "Таймаут");
            VoiceLocalLlmProbeResultText.SetResourceReference(ForegroundProperty, "WarnBrush");
        }
        catch (Exception ex)
        {
            VoiceLocalLlmProbeResultText.Text = ex.Message;
            VoiceLocalLlmProbeResultText.SetResourceReference(ForegroundProperty, "ErrorBrush");
        }
        finally
        {
            VoiceLocalLlmLoadModelsBtn.IsEnabled = true;
        }
    }

    private async void OnVoiceLocalLlmProbe(object sender, RoutedEventArgs e)
    {
        var handler = VoiceLocalLlmProbeHandler;
        if (handler == null)
        {
            VoiceLocalLlmProbeResultText.Text = VoiceLoc("L_SetVoice_WsNoHandler", "Проверка недоступна (хендлер не подключён)");
            VoiceLocalLlmProbeResultText.SetResourceReference(ForegroundProperty, "WarnBrush");
            return;
        }
        var ct = RenewVoiceLocalOpCts(30).Token;
        VoiceLocalLlmProbeBtn.IsEnabled = false;
        VoiceLocalLlmProbeResultText.Text = VoiceLoc("L_SetVoiceL_Probing", "Проверка локальной LLM…");
        VoiceLocalLlmProbeResultText.SetResourceReference(ForegroundProperty, "TextMutedBrush");
        try
        {
            var r = await handler(BuildVoiceLocalLlmEndpoint(), ct).ConfigureAwait(true);
            var prefix = r.Ok
                ? VoiceLoc("L_SetVoice_WsOk", "[OK] Подключение установлено")
                : VoiceLoc("L_SetVoice_WsFail", "[FAIL] Подключение не удалось");
            var models = r.AvailableModels.Count > 0 ? $" · models {r.AvailableModels.Count}" : "";
            var err = string.IsNullOrEmpty(r.ErrorMessage) ? "" : $" — {r.ErrorMessage}";
            var sample = string.IsNullOrEmpty(r.SampleReply) ? "" : $" · «{r.SampleReply}»";
            VoiceLocalLlmProbeResultText.Text =
                $"{prefix} · {r.EndpointUrl} · {r.Model} · {r.LatencyMs:F0} ms{models}{sample}{err}";
            VoiceLocalLlmProbeResultText.SetResourceReference(ForegroundProperty,
                r.Ok ? "SuccessBrush" : "ErrorBrush");
        }
        catch (OperationCanceledException)
        {
            VoiceLocalLlmProbeResultText.Text = VoiceLoc("L_SetVoice_WsTimeout", "Таймаут");
            VoiceLocalLlmProbeResultText.SetResourceReference(ForegroundProperty, "WarnBrush");
        }
        catch (Exception ex)
        {
            VoiceLocalLlmProbeResultText.Text = ex.Message;
            VoiceLocalLlmProbeResultText.SetResourceReference(ForegroundProperty, "ErrorBrush");
        }
        finally
        {
            VoiceLocalLlmProbeBtn.IsEnabled = true;
        }
    }

    // ---- Локальный TTS: прогрев, проверка озвучки, выгрузка ----

    private async void OnVoiceLocalTtsWarm(object sender, RoutedEventArgs e)
    {
        var handler = VoiceLocalTtsWarmHandler;
        if (handler == null)
        {
            VoiceLocalTtsPreviewResultText.Text = VoiceLoc("L_SetVoice_WsNoHandler", "Проверка недоступна (хендлер не подключён)");
            VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty, "WarnBrush");
            return;
        }
        // 3600s: первый прогрев может включать докачку Qwen-кита (~5.6 ГБ) —
        // прогресс виден через синк в VoiceLocalTtsPreviewResultText.
        var ct = RenewVoiceLocalOpCts(3600).Token;
        VoiceLocalTtsWarmBtn.IsEnabled = false;
        VoiceLocalTtsPreviewResultText.Text = VoiceLoc("L_SetVoiceL_Warming", "Загрузка TTS-моделей…");
        VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty, "TextMutedBrush");
        try
        {
            var st = await handler(BuildVoiceLocalConfig(), ct).ConfigureAwait(true);
            var vram = st.EstimatedVramMb > 0 ? $" · VRAM {st.EstimatedVramMb} MB" : "";
            var err = string.IsNullOrEmpty(st.ErrorMessage) ? "" : $" — {st.ErrorMessage}";
            VoiceLocalTtsPreviewResultText.Text =
                $"{VoiceLoc("L_SetVoice_WsOk", "[OK]")} {st.DisplayName}: {st.ActiveBackend}{vram}{err}";
            VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty,
                st.Available && string.IsNullOrEmpty(st.ErrorMessage) ? "SuccessBrush" : "WarnBrush");
        }
        catch (OperationCanceledException)
        {
            VoiceLocalTtsPreviewResultText.Text = VoiceLoc("L_SetVoice_WsTimeout", "Таймаут");
            VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty, "WarnBrush");
        }
        catch (Exception ex)
        {
            VoiceLocalTtsPreviewResultText.Text = ex.Message;
            VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty, "ErrorBrush");
        }
        finally
        {
            VoiceLocalTtsWarmBtn.IsEnabled = true;
            RefreshVoiceLocalTtsStatus();
            RefreshVoiceLocalGpuStatus();
        }
    }

    private async void OnVoiceLocalTtsPreview(object sender, RoutedEventArgs e)
    {
        var handler = VoiceLocalTtsPreviewHandler;
        if (handler == null)
        {
            VoiceLocalTtsPreviewResultText.Text = VoiceLoc("L_SetVoice_WsNoHandler", "Проверка недоступна (хендлер не подключён)");
            VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty, "WarnBrush");
            return;
        }
        var ct = RenewVoiceLocalOpCts(300).Token;
        var sample = VoiceLocalTtsPreviewTextBox.Text.Trim();
        if (sample.Length == 0)
            sample = VoiceLoc("L_SetVoiceL_PreviewSample", "Проверка локальной озвучки BrainstormBuddy.");

        VoiceLocalTtsPreviewBtn.IsEnabled = false;
        VoiceLocalTtsPreviewResultText.Text = VoiceLoc("L_SetVoiceL_Synthesizing", "Синтез тестовой фразы…");
        VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty, "TextMutedBrush");
        try
        {
            var r = await handler(sample, BuildVoiceLocalConfig(), ct).ConfigureAwait(true);
            if (!r.Ok)
            {
                var err = string.IsNullOrEmpty(r.ErrorMessage) ? "" : $" — {r.ErrorMessage}";
                VoiceLocalTtsPreviewResultText.Text =
                    $"{VoiceLoc("L_SetVoice_WsFail", "[FAIL]")} {r.EngineStatus.DisplayName}{err}";
                VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty, "ErrorBrush");
            }
            else
            {
                VoiceLocalTtsPreviewResultText.Text =
                    $"{VoiceLoc("L_SetVoice_WsOk", "[OK]")} {r.EngineStatus.DisplayName}: {r.EngineStatus.ActiveBackend}" +
                    $" · TTFA {r.WarmupOrFirstChunkMs:F0} ms · {r.TotalSynthesisMs:F0} ms · {r.AudioDurationSec:F1} s";
                VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty, "SuccessBrush");
                PlayPcm16Preview(r.Pcm16Mono, r.SampleRateHz);
            }
        }
        catch (OperationCanceledException)
        {
            VoiceLocalTtsPreviewResultText.Text = VoiceLoc("L_SetVoice_WsTimeout", "Таймаут");
            VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty, "WarnBrush");
        }
        catch (Exception ex)
        {
            VoiceLocalTtsPreviewResultText.Text = ex.Message;
            VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty, "ErrorBrush");
        }
        finally
        {
            VoiceLocalTtsPreviewBtn.IsEnabled = true;
            RefreshVoiceLocalTtsStatus();
            RefreshVoiceLocalGpuStatus();
        }
    }

    /// <summary>Проиграть PCM16 mono из пробного синтеза через обёртку WAV-заголовка в память.</summary>
    private static void PlayPcm16Preview(byte[] pcm, int sampleRate)
    {
        if (pcm.Length == 0 || sampleRate <= 0) return;
        try
        {
            var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, System.Text.Encoding.ASCII, leaveOpen: true))
            {
                var dataLen = pcm.Length;
                w.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
                w.Write(36 + dataLen);
                w.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
                w.Write(16);            // PCM chunk size
                w.Write((short)1);      // PCM format
                w.Write((short)1);      // mono
                w.Write(sampleRate);
                w.Write(sampleRate * 2);// byte rate
                w.Write((short)2);      // block align
                w.Write((short)16);     // bits per sample
                w.Write(System.Text.Encoding.ASCII.GetBytes("data"));
                w.Write(dataLen);
                w.Write(pcm);
            }
            ms.Position = 0;
            new SoundPlayer(ms).Play();
        }
        catch (Exception ex)
        {
            App.Current.Logger.Warn($"Settings: TTS preview playback failed - {ex.Message}", "UI");
        }
    }

    private async void OnVoiceLocalTtsUnload(object sender, RoutedEventArgs e)
    {
        var handler = VoiceLocalTtsUnloadHandler;
        if (handler == null)
        {
            VoiceLocalTtsPreviewResultText.Text = VoiceLoc("L_SetVoice_WsNoHandler", "Проверка недоступна (хендлер не подключён)");
            VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty, "WarnBrush");
            return;
        }
        var ct = RenewVoiceLocalOpCts(60).Token;
        VoiceLocalTtsUnloadBtn.IsEnabled = false;
        try
        {
            await handler(ct).ConfigureAwait(true);
            VoiceLocalTtsPreviewResultText.Text = VoiceLoc("L_SetVoiceL_Unloaded", "TTS-модели выгружены");
            VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty, "SuccessBrush");
        }
        catch (OperationCanceledException)
        {
            VoiceLocalTtsPreviewResultText.Text = VoiceLoc("L_SetVoice_WsTimeout", "Таймаут");
            VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty, "WarnBrush");
        }
        catch (Exception ex)
        {
            VoiceLocalTtsPreviewResultText.Text = ex.Message;
            VoiceLocalTtsPreviewResultText.SetResourceReference(ForegroundProperty, "ErrorBrush");
        }
        finally
        {
            VoiceLocalTtsUnloadBtn.IsEnabled = true;
            RefreshVoiceLocalTtsStatus();
            RefreshVoiceLocalGpuStatus();
        }
    }

}
