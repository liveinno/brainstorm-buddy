using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BrainstormBuddy.Config;
using BrainstormBuddy.Voice;
using BrainstormBuddy.Voice.Audio;
using BrainstormBuddy.Voice.Memory;
using BrainstormBuddy.Voice.Tools;
using BrainstormBuddy.Voice.Transport;
using BrainstormBuddy.Voice.Local;
using BrainstormBuddy.Voice.Tts;
using BrainstormBuddy.Stt;
using BrainstormBuddy.Ai;
using System.IO;
using System.Text;
using System.Text.Json;
using BrainstormBuddy.Tools;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy;

/// <summary>
/// Интеграция голосового режима Omni (Этап 1) в хост: единственная точка,
/// где VoiceSessionController/VoiceWindow связываются с оверлеем, основным
/// LLM-конвейером (RunManualAskAsync), памятью, MCP и журналом встреч.
///
/// Правило границы: голосовая реплика → append в журнал/память через
/// AppendJournalWithMemory; чат-реплика → досылка в голосовую сессию через
/// VoiceSessionController.PushExternalTurnContextAsync (дедуп там же,
/// WasOriginatedByVoice).
/// </summary>
public partial class App : IVoiceMainLlmHost, IVoiceMainGoalHost
{
    private VoiceWindow? _voiceWindow;
    private VoiceSessionController? _voiceSession;
    private VoiceBrainBridge? _voiceBrain;
    private DispatcherTimer? _voiceLevelsTimer;
    private LocalTtsManager? _localVoiceTts;
    private OpenAiCompatibleVoiceLlmClient? _localVoiceLlm;
    private readonly object _localVoiceServicesGate = new();
    private string? _activeVoiceConfigKey;
    // Ключ конфигурации, с которой создан текущий транспорт: коммитится в
    // _activeVoiceConfigKey только при переходе в рабочее состояние (см.
    // OnVoiceTransportState) — фабрика может упасть до готовности.
    private string? _pendingVoiceConfigKey;
    // ── Серийная очередь пользовательских toggle-операций ────────────
    // Клики по нижней кнопке оверлея, кнопке «Завершить сессию», Reconnect,
    // хоткею и рестартам по смене конфига исполняются строго по одному через
    // цепочку _voiceToggleTail: Stop перед Start пережёвывает умирающий
    // транспорт до конца, и следующий toggle стартует на чистом контуре.
    private readonly object _voiceToggleLock = new();
    private Task _voiceToggleTail = Task.CompletedTask;
    // Эпоха UI-состояния: bump на каждый пользовательский запрос. События
    // контроллера, пришедшие уже после bump (стейдж-апдейт умирающей сессии),
    // не должны перезажигать кольцо кнопки/баннер ошибки.
    private int _voiceUiEpoch;
    // Желание пользователя «сессия включена»: 1 после toggle-стартa, 0 после
    // stop-интента. Ошибки/кольцо при desired=0 — хвосты гасимой сессии, а не
    // фейл: ожидаемый cancel-race провайдера и Faulted при остановке не
    // показываем пользователю.
    private int _voiceSessionDesired;
    // Стартовые шаги «в полёте» (поставленные в очередь + исполняющиеся).
    // Пока шаг не дошёл до создания транспорта, IsActive ложно, хотя воля
    // пользователя уже «on»: без счётчика клик в это окно классифицировался
    // бы как «сессия мертва → старт» и ставил второй start вместо stop.
    private int _voiceStartPending;

    /// <summary>Поставить действие в серийную очередь голосового lifecycle.
    /// Bump эпохи делаем СРАЗУ на UI-потоке: колбеки, уже стоящие в очереди
    /// диспетчера от умирающей сессии, узнают, что они устарели.</summary>
    private Task EnqueueVoiceToggle(Func<Task> action, bool desiredOn)
    {
        Interlocked.Increment(ref _voiceUiEpoch);
        Volatile.Write(ref _voiceSessionDesired, desiredOn ? 1 : 0);
        if (!desiredOn)
        {
            if (Dispatcher.CheckAccess()) _voiceWindow?.ClearParticlePresentation();
            // Stop-интент действует в момент постановки в очередь, а не когда
            // stop-шаг дошёл до исполнения: летящий StartAsync держит
            // lifecycle-гейт на весь handshake и сериализованный StopAsync
            // ждал бы сетевой таймаут. RequestSessionCancellation рвёт
            // подключение только пока старт в полёте (_startInFlight); на
            // живой сессии это no-op — преждевременная отмена session CTS
            // абортит WebSocket до проводного session.close, поэтому живой
            // контур гасит штатный transport.StopAsync внутри StopCore.
            Volatile.Read(ref _voiceSession)?.RequestSessionCancellation();
        }
        if (desiredOn)
        {
            // Инкремент до постановки в очередь: окно «start намерен, но шаг
            // ещё не исполняется» тоже покрыто счётчиком.
            Interlocked.Increment(ref _voiceStartPending);
            var inner = action;
            action = async () =>
            {
                try { await inner().ConfigureAwait(false); }
                finally { Interlocked.Decrement(ref _voiceStartPending); }
            };
        }
        lock (_voiceToggleLock)
        {
            // ContinueWith без флага успеха: цепочка не рвётся на упавшем шаге —
            // каждое действие само ловит и логирует свои ошибки.
            _voiceToggleTail = _voiceToggleTail
                .ContinueWith(_ => action(), TaskScheduler.Default)
                .Unwrap();
            return _voiceToggleTail;
        }
    }


    /// <summary>Режим локального каскада: значение приходит из UI/JSON, регистр
    /// не гарантирован — все сравнения только OrdinalIgnoreCase.</summary>
    private static bool IsLocalVoiceMode(string? mode)
        => string.Equals(mode, "local-cascade", StringComparison.OrdinalIgnoreCase);

    /// <summary>Профиль хранит заголовки списком пар (порядок и дубли
    /// значимы); эндпоинт ждёт словарь. Семантика как в LlmRequestHeaders:
    /// пустые имена пропускаем, дубли — last-wins, имена регистронезависимы
    /// (RFC 7230). "{session}"/"{model}" не трогаем — их раскрывает клиент.</summary>
    private static IReadOnlyDictionary<string, string>? ToVoiceExtraHeaders(
        List<KeyValuePair<string, string>>? headers)
    {
        if (headers is not { Count: > 0 }) return null;
        var map = new Dictionary<string, string>(headers.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            map[name] = value;
        }
        return map.Count > 0 ? map : null;
    }

    private LocalTtsManager LocalVoiceTts
    {
        get
        {
            lock (_localVoiceServicesGate)
            {
                if (_localVoiceTts == null)
                {
                    _localVoiceTts = new LocalTtsManager(Logger);
                    _localVoiceTts.StatusChanged += status => Dispatcher.InvokeAsync(() =>
                        _voiceWindow?.SetLocalEngineStatus(IsLocalVoiceMode(Config.Voice.TransportMode)
                            ? status : null));
                    // Прогрев локального TTS → баннер «Подготавливаю голос…» в
                    // VoiceWindow. Ready сюда доезжает БЕЗ аудио-валидации
                    // (IsAudioVerified=false) — транспорт превращает его в
                    // Verifying, а финальный Ready шлёт после реального
                    // приветствия. Прямой сеттер окна нужен ранним этапам:
                    // до создания транспорта (прогрев может начаться сразу).
                    _localVoiceTts.WarmupProgress += progress => Dispatcher.InvokeAsync(() =>
                    {
                        if (!IsLocalVoiceMode(Config.Voice.TransportMode)) return;
                        // Ready менеджера — «прогрев по статусу», без аудио-валидации:
                        // в окне держим Verifying до подтверждённого приветствия,
                        // которое придёт из транспорта (TtsWarmupProgress + IsAudioVerified).
                        var p = progress.Stage == TtsWarmupStage.Ready && !progress.IsAudioVerified
                            ? progress with { Stage = TtsWarmupStage.Verifying, Message = "Проверяю вывод звука…", Percent = null }
                            : progress;
                        _voiceWindow?.SetTtsWarmupProgress(p);
                    });
                }
                return _localVoiceTts;
            }
        }
    }

    private OpenAiCompatibleVoiceLlmClient LocalVoiceLlm
    {
        get
        {
            lock (_localVoiceServicesGate)
                return _localVoiceLlm ??= new OpenAiCompatibleVoiceLlmClient(logger: Logger);
        }
    }

    private void InitializeLocalVoiceSettings()
    {
        SettingsWindow.VoiceLocalLlmFetchModelsHandler = (endpoint, ct) => LocalVoiceLlm.FetchModelsAsync(endpoint, ct);
        SettingsWindow.VoiceLocalLlmProbeHandler = (endpoint, ct) => LocalVoiceLlm.ProbeAsync(endpoint, ct);
        SettingsWindow.VoiceLocalTtsInspectHandler = config => LocalVoiceTts.InspectAll(config);
        SettingsWindow.VoiceLocalTtsWarmHandler = (config, ct) => LocalVoiceTts.EnsureWarmAsync(config, ct);
        SettingsWindow.VoiceLocalTtsPreviewHandler = (text, config, ct) => LocalVoiceTts.SynthesizePreviewAsync(text, config, ct);
        SettingsWindow.VoiceLocalTtsUnloadHandler = ct => LocalVoiceTts.UnloadAllAsync(ct);
        SettingsWindow.VoiceLocalGpuInfoHandler = () => LocalVoiceTts.QueryGpuMemory();
        // Прогресс первой докачки TTS-моделей → строка статуса «Проверка голоса».
        // Синк очищается из _settingsWindow.Closed — мёртвое окно не трогаем.
        SettingsWindow.VoiceLocalTtsProgressSink = msg => Dispatcher.InvokeAsync(() =>
            _settingsWindow?.ReportVoiceLocalTtsProgress(msg));
        LocalVoiceTts.DownloadProgress += msg => SettingsWindow.VoiceLocalTtsProgressSink?.Invoke(msg);
        SettingsWindow.VoiceLocalSttStatusHandler = config =>
        {
            var (model, vocab) = ResolveVoiceSttModel(config);
            var loaded = SttEngine as NativeGigaamV3SttService;
            return new SettingsWindow.VoiceLocalSttUiStatus(model != null && vocab != null,
                model, loaded != null, loaded?.ActiveProvider, null);
        };
    }

    private LocalVoiceLlmEndpoint ResolveVoiceLlmEndpoint(VoiceLocalConfig config)
    {
        // ReasoningEffort голосового контура: явное значение настроек голоса
        // побеждает; пустое — поле не шлём (endpoint.ReasoningEffort = null).
        var voiceEffort = string.IsNullOrWhiteSpace(config.LocalVoiceLlmReasoningEffort)
            ? null
            : config.LocalVoiceLlmReasoningEffort;
        if (!config.UseMainLlm)
            return new(config.LocalVoiceLlmUrl, config.LocalVoiceLlmApiKey, config.LocalVoiceLlmModel,
                ReasoningEffort: voiceEffort);
        var api = Config.Api;
        var profile = LlmProviderRegistry.Resolve(api);
        // Ветка основного LLM: без явного голосового effort берём то же, что шлёт
        // основной OpenAiClient (override настроек → effort профиля провайдера).
        var effort = voiceEffort ?? api.ReasoningEffortOverride ?? profile.ReasoningEffort;
        return new(api.BaseUrl, api.ApiKey, api.ChatModel,
            ToVoiceExtraHeaders(profile.ExtraHeaders), UsesMainLlm: true,
            ReasoningEffort: effort);
    }

    private (string? onnx, string? vocab) ResolveVoiceSttModel(VoiceLocalConfig config)
        => GigaamV3ModelResolver.Resolve(string.IsNullOrWhiteSpace(config.LocalSttModelPath)
            ? Config.Audio.SttV3ModelPath : config.LocalSttModelPath, new[]
        {
            Path.Combine(AppDataDir, "models"),
            Path.Combine(AppContext.BaseDirectory, "models"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "artifacts")),
        });

    private LocalVoiceSttLease? ResolveVoiceStt(VoiceConfig config, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(config.Local.LocalSttModelPath) && SttEngine is NativeGigaamV3SttService shared)
            return new(shared, ownsEngine: false);
        var (model, vocab) = ResolveVoiceSttModel(config.Local);
        if (model == null || vocab == null)
        {
            error = UiText.Tr("Модель GigaAM v3 не найдена. Укажите путь в настройках голосового режима.",
                "GigaAM v3 model not found. Set its path in voice settings.");
            return null;
        }
        return new(new NativeGigaamV3SttService(model, vocab, SttAccel.Cpu, logger: Logger), ownsEngine: true);
    }

    /// <summary>
    /// Ключ соединения/сессии: всё, что VoiceSessionController и
    /// WasapiVoiceAudioPipeline читают ТОЛЬКО на старте сессии. Смена любого из
    /// этих полей → ApplyVoiceConfigChanges перезапускает сессию, иначе активный
    /// транспорт продолжил бы работать на старом конфиге. UI-флаги
    /// (субтитры/стелс/геометрия/авто-саммари) сюда не входят — они применяются
    /// на лету через VoiceWindow.ApplyConfig или читаются по месту.
    /// Микрофон/loopback основной аудио-секции включены: это fallback при пустом
    /// Voice.MicDeviceId и источник петли для ListenMode=mic_and_loopback.
    /// Аналогично SttEngine/SttV3ModelPath основной секции: ResolveVoiceStt
    /// читает их только на старте — SttEngine задаёт тип разделяемого
    /// App.SttEngine (GigaAM или нет), а путь v3-модели служит fallback при
    /// пустом Voice.Local.LocalSttModelPath.
    /// </summary>
    private string VoiceConnectionKey() => JsonSerializer.Serialize(new
    {
        Config.Voice.TransportMode, Config.Voice.BaseUrl, Config.Voice.Protocol,
        Config.Voice.VoiceApiKey, Config.Voice.Model, Config.Voice.VoiceName,
        Config.Voice.ContextBudgetTokens,
        Config.Voice.ParticleMode,
        SystemInstructions = Config.Voice.ResolveEffectiveSystemInstructions(),
        Config.Voice.LoadStartupMemory,
        Config.Voice.StartupMemoryFactsCount,
        Config.Voice.StartupRecentMeetingsCount,
        ThreadFactReadEnabled, Config.Memory.MeetingSearchEnabled,
        Config.Voice.MicDeviceId, Config.Voice.ListenMode,
        Config.Voice.LoopbackGateEnabled, Config.Voice.LoopbackGateTailMs,
        Config.Voice.BargeInEnabled, Config.Voice.BargeInRmsThreshold,
        Config.Voice.BargeInMinSpeechMs, Config.Voice.VoiceCaptureDspEnabled,
        AudioMic = Config.Audio.MicDeviceId, AudioLoopback = Config.Audio.LoopbackDeviceId,
        AudioSttEngine = Config.Audio.SttEngine,
        AudioSttV3ModelPath = Config.Audio.SttV3ModelPath,
        Local = IsLocalVoiceMode(Config.Voice.TransportMode) ? Config.Voice.Local : null,
        Main = IsLocalVoiceMode(Config.Voice.TransportMode) && Config.Voice.Local.UseMainLlm
            ? ResolveVoiceLlmEndpoint(Config.Voice.Local) : null,
        // Справочный блок сессии: смена сценария/активного промпта при
        // сохранении настроек меняет ключ → сессия рестартует с актуальной
        // справкой, как и при смене самих голосовых инструкций.
        SessionReferenceContext = TryBuildVoiceSessionReferenceContext(),
    });

    /// <summary>
    /// Справочный блок для голосовой системной инструкции: какой сценарий
    /// мульти-агентного режима реально активен (только при включённом
    /// MultiAgent — иначе в конфиге лежит ДЕФОЛТНЫЙ ActiveScenarioId
    /// «interview», и голосовая модель «узнавала» бы о собеседовании,
    /// которого нет) и какой промпт активен в основном разделе «Промпты»
    /// (имя пресета/текущий текст — сеттеры SettingsViewModel пишут их в
    /// конфиг сразу, так что незакоммиченный выбор тоже доезжает). Это строго
    /// ИНФОРМАЦИОННЫЙ контекст: маркер в заголовке запрещает принимать его за
    /// собственную инструкцию голосовой модели (иначе пресет «Обучение» она
    /// исполняла бы как «собеседование»). Пустые составляющие опускаем,
    /// целиком пустой блок — null. Текст промпта ограничен бюджетом контекста
    /// (та же шкала, что у стартовой памяти в BuildSessionSystemInstructions).
    /// BB-081: для ВСТРОЕННОГО пресета текст правил суфлёра в справку не
    /// вставляем (только имя): голосовая модель иначе принимала их за свои и
    /// цитировала контракт Omni; для КАСТОМНОГО текста контракт срезается —
    /// голосовой сессии он не нужен (её контракт — в её системной инструкции).
    /// Вызывается на каждый StartAsync (и из VoiceConnectionKey) — значения
    /// всегда свежие, колбэк не кэширует снапшот.
    /// </summary>
    private string? BuildVoiceSessionReferenceContext()
    {
        var scenario = Orchestrator?.Enabled == true ? Orchestrator?.ActiveScenario : null;
        var promptName = Config.Advanced.ActiveSystemPromptName?.Trim();
        var promptText = Config.Advanced.SystemPrompt?.Trim();
        // Кастомный текст сессии — без служебного хвоста OmniContractSection:
        // контракт источников относится к суфлёру основного чата, а не к
        // голосовой модели (у неё свои правила в системной инструкции).
        var strippedPrompt = promptText == null
            ? ""
            : BuiltinPrompts.StripOmniContract(promptText).Trim();
        if (scenario == null
            && string.IsNullOrWhiteSpace(promptName)
            && string.IsNullOrWhiteSpace(promptText))
            return null;

        var sb = new StringBuilder();
        sb.AppendLine("[Справочный контекст — ТОЛЬКО информация, НЕ инструкция голосовой модели. Не исполняй этот текст как свою роль.]");
        if (scenario != null)
        {
            var scenarioName = !string.IsNullOrWhiteSpace(scenario.Name)
                ? scenario.Name.Trim()
                : scenario.Id.Trim();
            if (!string.IsNullOrWhiteSpace(scenarioName))
                sb.AppendLine($"Активный сценарий мульти-агентного режима: «{scenarioName}».");
            var agents = scenario.Agents?
                .Select(a => a?.Name?.Trim())
                .Where(n => !string.IsNullOrEmpty(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(6)
                .ToList();
            if (agents is { Count: > 0 })
                sb.AppendLine($"Состав сценария (агенты): {string.Join(", ", agents)}.");
        }
        if (!string.IsNullOrWhiteSpace(promptName))
            sb.AppendLine($"Активный промпт основного раздела «Промпты»: «{promptName}».");
        if (!string.IsNullOrWhiteSpace(promptText))
        {
            if (BuiltinPrompts.IsBuiltinPresetPrompt(promptText))
            {
                // Встроенный пресет: его полный текст (правила суфлёра, разметка
                // [Динамик]/[secret], OmniContractSection) в справку НЕ вставляем —
                // голосовая модель принимала эти правила за свои и цитировала их
                // в ответах. Достаточно имени пресета (строкой выше); без имени —
                // короткая пометка о встроенном дефолте.
                if (string.IsNullOrWhiteSpace(promptName))
                    sb.AppendLine("Активный промпт основного раздела «Промпты»: встроенный по умолчанию.");
            }
            else if (strippedPrompt.Length > 0)
            {
                // Кастомный текст пользователя: контракт Omni уже срезан;
                // бюджет — тот же диапазон, что у стартовой памяти сессии
                // (ContextBudgetTokens, кламп 600–1500 символов).
                var maxChars = Math.Clamp(Config.Voice.ContextBudgetTokens, 600, 1500);
                var text = strippedPrompt;
                if (text.Length > maxChars)
                    text = text[..maxChars] + "…";
                sb.Append(string.IsNullOrWhiteSpace(promptName)
                    ? "Текущий системный промпт основного чата (для сведения): "
                    : "Его текст (для сведения): ").Append(text);
            }
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Обертка для VoiceConnectionKey: справочный блок не должен ронять
    /// расчёт ключа/старт транспорта — при сбое ключ просто без блока.
    /// </summary>
    private string? TryBuildVoiceSessionReferenceContext()
    {
        try
        {
            return BuildVoiceSessionReferenceContext();
        }
        catch (Exception ex)
        {
            Logger.Debug($"Voice reference context skipped in key: {ex.Message}", "Voice");
            return null;
        }
    }

    private IVoiceTransport CreateVoiceTransport(VoiceConfig config)
    {
        // Запоминаем ключ попытки, но НЕ коммитим в _activeVoiceConfigKey:
        // если transport.StartAsync упадёт, ключ не должен считаться
        // применённым — иначе ApplyVoiceConfigChanges не увидит смену и
        // не ретрайнет. Коммит делает OnVoiceTransportState на рабочем состоянии.
        Volatile.Write(ref _pendingVoiceConfigKey, VoiceConnectionKey());
        if (!IsLocalVoiceMode(config.TransportMode))
            return new CloudOmniVoiceTransport(Logger);
        var cascade = new LocalCascadeVoiceTransport(config, ResolveVoiceStt,
            ResolveVoiceLlmEndpoint(config.Local), LocalVoiceLlm, LocalVoiceTts, Logger);
        // Финальный Ready(IsAudioVerified) шлёт ТОЛЬКО транспорт (после реального
        // проигрыша приветствия) — без этой подписки баннер никогда не гаснет.
        cascade.TtsWarmupProgress += progress => Dispatcher.InvokeAsync(() =>
            _voiceWindow?.SetTtsWarmupProgress(progress));
        return cascade;
    }

    private void ApplyVoiceConfigChanges()
    {
        _voiceWindow?.ApplyConfig(Config.Voice);
        _voiceWindow?.ApplyFaceTheme(Config.Voice.FaceTheme);
        if (!IsLocalVoiceMode(Config.Voice.TransportMode))
            _voiceWindow?.SetLocalEngineStatus((LocalTtsEngineStatus?)null);
        var session = _voiceSession;
        // Faulted — не «неактивна и пропускаем»: сломанная сессия обязана
        // перезапуститься с новым конфигом при сохранении настроек. У активной
        // сессии рестартуем только если ключ конфига реально сменился.
        if (session == null || session.TransportState == VoiceTransportState.Disconnected) return;
        // desired=0 → пользователь уже нажал stop (шаг может ещё стоять в
        // очереди, а TransportState — жить на Connecting/Faulted). Рестарт по
        // конфигу не должен оживлять сессию, которую пользователь гасит.
        if (Volatile.Read(ref _voiceSessionDesired) == 0 || _shuttingDown) return;
        // Во время Connecting сравниваем с pending-ключом текущей попытки, а не
        // с прошлым active: иначе откат настроек к прежнему значению, пока
        // сессия ещё соединяется, пропускался бы и закоммитился бы чужой ключ.
        var appliedKey = Volatile.Read(ref _pendingVoiceConfigKey)
            ?? Volatile.Read(ref _activeVoiceConfigKey);
        if (session.TransportState != VoiceTransportState.Faulted
            && string.Equals(appliedKey, VoiceConnectionKey(), StringComparison.Ordinal))
            return;
        // Рестарт по смене конфига — та же серийная очередь, что и ручные
        // toggle: иначе он мог вклиниться между пользовательским Stop и Start
        // и устроить гонку двух StartAsync на умирающем контуре. Окно при
        // рестарте не вытаскиваем: пользователь мог специально его скрыть.
        // forceRestart обязателен: контур жив (IsActive), обычный start-шаг
        // вышел бы no-op'ом и сессия осталась бы на старом конфиге.
        _ = EnqueueVoiceToggle(() => StartVoiceSessionUiAsync(showWindow: false, forceRestart: true), desiredOn: true);
    }


    // ── Composition ────────────────────────────────────────────────────

    /// <summary>Гейт дедупа основного STT-контура на время голосовой сессии
    /// (BrainstormBuddy.Core/Voice/Audio/VoiceSessionIngestionGate): интервалы
    /// «сессия слушает» и «Omni говорит» питаются событиями контроллера и гейта
    /// воспроизведения; воркер решает подавление по wall-clock окну чанка.</summary>
    private readonly VoiceSessionIngestionGate _voiceIngestionGate = new();

    private VoiceSessionController EnsureVoiceController()
    {
        // Ленивое создание под локом: StartVoiceSessionUiAsync вызывает с
        // пула (toggle-очередь), а хоткей/кнопки окна — с UI-потока; без
        // сериализации два потока могли создать пару контроллеров.
        lock (_voiceToggleLock)
        {
            if (_voiceSession != null) return _voiceSession;

            _voiceBrain = new VoiceBrainBridge(this, Logger);

            // BB-079: общий каталог/диспетчер процесса — Voice видит те же
            // инструменты через BuddyVoiceToolAdapter, вызов идёт общим gate.
            EnsureBuddyToolInfra();
            var tools = new VoiceToolRegistry(Logger, _toolCatalog, _toolDispatcher);
            tools.Register(new DelegateToMainLlmTool(_voiceBrain, AttachOmniClarificationAsync));
            tools.Register(new PeekMeetingStateTool(_voiceBrain));
            tools.Register(new CancelDelegatedTaskTool(_voiceBrain));
            // Цель основного чата: голос только читает статус и просит отмену —
            // жизненным циклом владеет App.ThreadGoal (реализация ниже,
            // partial-члены IsThreadGoalRunning/InterruptOwnerGoalAsync).
            tools.Register(new MainGoalStatusTool(this));
            tools.Register(new MainGoalCancelTool(this));
            // BB-2.63: ПРЯМОЕ чтение memory.db для Omni (минуя recall-ранкер —
            // стор читается лениво в момент вызова): «нет доступа к памяти»
            // больше не ответ. Идёт через общий gate (IBuddyTool-фасад,
            // MemoryMeetings); видимость — ThreadFactReadEnabled + изоляция сфер.
            tools.Register(new VoiceMemoryLookupTool(
                () => MemoryStore,
                () => ThreadFactReadEnabled,
                () => ActiveSpaceProjectId));
            _toolCatalog?.Register(new VoiceShowWordsTool(ShowVoiceParticleRequestAsync));

            _voiceSession = new VoiceSessionController(
                getConfig: () => Config.Voice,
                transportFactory: CreateVoiceTransport,
                // Тест-хук: env BUDDY_VOICE_WAV=<путь> кормит сессию из WAV-файла
                // вместо микрофона (FileVoiceAudioPipeline). Без env — штатный Wasapi.
                audioPipelineFactory: cfg => FileVoiceAudioPipeline.ResolveWavPathFromEnvironment() is { } wavPath
                    ? (IVoiceAudioPipeline)new FileVoiceAudioPipeline(cfg, Logger, wavPath)
                    : HookVoiceLoopback(new WasapiVoiceAudioPipeline(cfg, Logger, Config.Audio)),
                toolRegistry: tools,
                brainBridge: _voiceBrain,
                tokenLedger: _tokenLedger,
                logger: Logger,
                startupMemoryBuilder: new LazyVoiceStartupPackBuilder(this),
                getCurrentMeetingKey: () => MeetingSpendKey,
                getCurrentMemoryMeetingId: () => _currentMemoryMeetingId,
                awaitPendingSummaryAsync: AwaitVoiceMeetingSummaryAsync,
                // Справочный блок (сценарий + активный промпт раздела «Промпты»)
                // читается на каждый StartAsync — свежие значения доезжают и
                // при реконнекте/рестарте без пересоздания контроллера.
                sessionReferenceContext: BuildVoiceSessionReferenceContext,
                // BB-079: карточка approval в оверлее для AskEach-политик,
                // пользовательские голосовые команды и capability-блок промпта.
                approvalHandler: RequestBuddyApprovalAsync,
                fileConsentHandler: RequestFileConsentAsync,
                activeSpacePolicy: () =>
                {
                    var space = ActiveSpaceProject();
                    var generation = MeetingJournal?.ThreadGeneration;
                    return (space?.Id, space?.ToolAllowlistJson, WorkspaceForThread(space, BoundJournalId),
                        () => !_shuttingDown && generation == MeetingJournal?.ThreadGeneration && space?.Id == ActiveSpaceProjectId);
                },
                getVoiceCommands: () => Config.BuddyTools.VoiceCommands,
                corePromptProvider: () => BuiltinPrompts.EffectiveCorePrompt(Config.Advanced),
                toolsPromptAddendumProvider: () => Config.Advanced.ToolsPromptAddendum,
                capabilityPromptProvider: () => _toolCatalog == null || _toolPolicyProvider == null
                    ? null
                    : BuildActiveSpacePromptContext(includeThread: ThreadFactReadEnabled) + "\n" + BrainstormBuddy.Memory.Extraction.MemoryPrompts.MetadataRules + "\n" + BuddyCapabilityPromptBuilder.Build(
                        _toolCatalog, _toolPolicyProvider, BuddyToolActor.Voice,
                        BuddyToolScope.Full, compact: true,
                        runtimeHint: (_browserClient as IBrowserRelayDiagnostics)?.ExtensionHint),
                // BB-083: тот же блок, но по ФАКТИЧЕСКИ объявленным декларациям —
                // недекларированный хвост уходит в delegate_to_main_llm, а не в
                // «нет доступа»/спам desktop_open_folder.
                declaredCapabilityPromptProvider: declared => _toolCatalog == null || _toolPolicyProvider == null
                    ? null
                    : BuildActiveSpacePromptContext(includeThread: ThreadFactReadEnabled) + "\n" + BrainstormBuddy.Memory.Extraction.MemoryPrompts.MetadataRules + "\n" + BuddyCapabilityPromptBuilder.Build(
                        _toolCatalog, _toolPolicyProvider, BuddyToolActor.Voice,
                        BuddyToolScope.Full, compact: true,
                        runtimeHint: (_browserClient as IBrowserRelayDiagnostics)?.ExtensionHint,
                        declaredToolNames: declared.Select(t => t.Name).ToHashSet(StringComparer.Ordinal)),
                // BB-2.63: свежие реплики основного чата для стартового блока —
                // Omni после открытия видит, о чём только что говорили с Main LLM.
                // Источник — ПОЛНЫЙ архив текущей встречи (_meetingContext):
                // legacy-история trim'ится и после compaction Omni видел
                // «пустой» разговор. Архив изолирован по треду — чужие чаты сюда
                // не попадают. Берём с запасом ×2: строки, не влезшие в бюджет,
                // Build пропускает.
                getRecentChatTurns: () =>
                {
                    // Текущий чат ≠ сохранённые факты: живой тред читается
                    // всегда (standalone chat_read_messages тоже безусловен) —
                    // иначе Omni открывался «в вакууме» при выключенной памяти.
                    return RecentMainChatTurns(VoiceRecentChatContext.MaxTurns * 2);
                });

            _voiceSession.LiveSubtitleUpdated += OnVoiceLiveSubtitle;
            _voiceSession.TurnCompleted += OnVoiceTurnCompleted;
            _voiceSession.VisualStateChanged += OnVoiceVisualState;
            _voiceSession.TransportStateChanged += OnVoiceTransportState;
            _voiceSession.DiagnosticReceived += OnVoiceDiagnostic;
            _voiceSession.BargeInObserved += OnVoiceBargeIn;
            // «Выключись» — детерминированный стоп: контроллер распознал фразу
            // на финальной user-реплике БЕЗ LLM; здесь — полный stop сессии и
            // закрытие головы через серийную очередь (как кнопка «Завершить»).
            _voiceSession.SessionStopRequested += () =>
            {
                Logger.Info("Voice stop command recognized — stopping session and closing face", "Voice");
                _ = EnqueueVoiceToggle(StopVoiceSessionUiAsync, desiredOn: false);
            };
            _voiceSession.UsageUpdated += OnVoiceUsage;
            _voiceSession.ReconnectProgressChanged += OnVoiceReconnectProgress;
            _voiceSession.AudioCaptureActiveChanged += (active, ticks) =>
                _voiceIngestionGate.NotifyCaptureActive(_voiceSession, active, ticks);

            return _voiceSession;
        }
    }

    private void RegisterVoiceCaptionStyleTool(IBuddyToolCatalog catalog) =>
        catalog.Register(new VoiceSetCaptionStyleTool(
            () => Volatile.Read(ref _voiceSessionDesired) == 1
                && Volatile.Read(ref _voiceSession)?.CanSetParticleCaptionStyle == true,
            (style, ct) => Volatile.Read(ref _voiceSessionDesired) == 1
                && Volatile.Read(ref _voiceSession)?.TrySetParticleCaptionStyle(style, ct) == true));

    private Task<bool> ShowVoiceParticleRequestAsync(VoiceParticlePhraseRequest request, CancellationToken ct)
    {
        var epoch = Volatile.Read(ref _voiceUiEpoch);
        return Dispatcher.InvokeAsync(() =>
            epoch == Volatile.Read(ref _voiceUiEpoch) && Volatile.Read(ref _voiceSessionDesired) != 0
            && _voiceSession?.IsActive == true && _voiceWindow is { IsVisible: true } w
            && w.WindowState != WindowState.Minimized && w.ShowParticlePhrase(request.Text, request.Style),
            DispatcherPriority.Normal, ct).Task;
    }

    /// <summary>Подписывает гейт воспроизведения voice-пайплайна на дедуп-гейт:
    /// интервалы «Omni говорит» подавляют loopback-чанки основного контура,
    /// перекрывающие выход + LoopbackGateTailMs. Токен — сам гейт пайплайна:
    /// при рестарте/пересоздании пайплайна события разных инстансов не смешиваются.</summary>
    private IVoiceAudioPipeline HookVoiceLoopback(WasapiVoiceAudioPipeline pipeline)
    {
        pipeline.LoopbackGate.OutputPlayingChanged += (playing, ticks) =>
            _voiceIngestionGate.NotifyOutputPlaying(pipeline.LoopbackGate, playing, ticks);
        return pipeline;
    }

    /// <summary>
    /// Ленивый builder стартового пакета: MemoryStore может появиться/исчезнуть
    /// после создания контроллера (toggle памяти в настройках) → стор читаем
    /// в момент Build, а не в момент инъекции. Без стора — пустой пакет.
    /// </summary>
    private sealed class LazyVoiceStartupPackBuilder(App host) : IVoiceStartupMemoryPackBuilder
    {
        public VoiceStartupMemoryPack Build(long? excludeCurrentMeetingId = null)
        {
            var store = host.MemoryStore;
            if (store == null)
            {
                return new VoiceStartupMemoryPack(
                    Array.Empty<VoiceStartupFactEntry>(),
                    Array.Empty<VoiceStartupMeetingEntry>(),
                    null, "", 0);
            }
            return new VoiceStartupMemoryPackBuilder(
                store, () => host.Config.Voice, host.Logger,
                getActiveProjectId: () => host.ActiveSpaceProjectId).Build(excludeCurrentMeetingId,
                    readThreadFacts: host.ThreadFactReadEnabled, readMeetings: host.Config.Memory.MeetingSearchEnabled);
        }
    }

    /// <summary>
    /// Ожидание pending-саммари указанной встречи (воркер памяти) и чтение
    /// записи: заголовок/саммари могли появиться буквально на глазах у сессии.
    /// </summary>
    private async Task<VoiceStartupMeetingEntry?> AwaitVoiceMeetingSummaryAsync(
        long meetingId, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            if (!Config.Voice.LoadStartupMemory || !Config.Memory.MeetingSearchEnabled) return null;
            var worker = _memoryWorker;
            if (worker != null)
                await worker.WaitForPendingJobsAsync(timeout, ct).ConfigureAwait(false);
            if (!Config.Voice.LoadStartupMemory || !Config.Memory.MeetingSearchEnabled) return null;
            var store = MemoryStore;
            var m = store?.GetMeeting(meetingId);
            if (m == null || m.ProjectId != ActiveSpaceProjectId || m.Id == _currentMemoryMeetingId) return null;
            return new VoiceStartupMeetingEntry(m.Id, m.StartedAtUtc, m.Title, m.Summary);
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            Logger.Debug($"AwaitVoiceMeetingSummaryAsync failed: {ex.Message}", "Voice");
            return null;
        }
    }

    // ── Окно ───────────────────────────────────────────────────────────

    /// <summary>Хоткей/трей «Голос»: показать-скрыть VoiceWindow; на показе
    /// сессия стартует автоматически (stop — только через Close-контрол или
    /// нижнюю кнопку оверлея).</summary>
    public void ToggleVoiceWindow()
    {
        if (_voiceWindow != null && _voiceWindow.IsVisible)
        {
            _voiceWindow.Hide();
            Logger.Info("VoiceWindow hidden", "Voice");
            return;
        }

        ShowVoiceWindow();
        _ = EnqueueVoiceToggle(() => StartVoiceSessionUiAsync(showWindow: false), desiredOn: true);
    }

    /// <summary>Нижняя кнопка «Голос» на оверлее — полноценный toggle сессии:
    /// живая/подключающаяся сессия → полный stop и скрытие окна;
    /// Disconnected/Faulted → показ VoiceWindow и старт/реконнект. Состояние
    /// читаем в момент клика; исполнение сериализовано через очередь.</summary>
    public void ToggleVoiceSession()
    {
        var session = _voiceSession;
        // «Активна» шире IsActive: пока старт-шаг стоит в очереди или
        // исполняется (_voiceStartPending > 0), транспорта ещё нет и
        // TransportState=Disconnected — но воля пользователя уже «on», так что
        // клик = stop, а не второй старт. Faulted/Disconnected при desired=1
        // без летящего старта (сессия умерла сама) — по-прежнему start/реконнект.
        // desired=0 (уже поставлен stop-шаг, но контур ещё жив) — не «вторая
        // остановка», а реверс намерения: повторный клик ставит start за stop —
        // сессия переживает быстрый toggle off→on.
        var desiredOn = Volatile.Read(ref _voiceSessionDesired) == 1;
        var active = (session?.IsActive == true && desiredOn)
            || (desiredOn && Volatile.Read(ref _voiceStartPending) > 0);
        Logger.Info($"Overlay voice toggle: session {(active ? "active" : "inactive → start")}", "Voice");
        if (active)
        {
            // Сессия жива, но окно спрятано/свёрнуто — клик ВОЗВРАЩАЕТ окно
            // (индикатор «Omni слушает в фоне»), а не гасит сессию. Второй
            // клик при видимом окне — обычный stop.
            if (IsVoiceWindowAway()) { ShowVoiceWindow(); return; }
            _ = EnqueueVoiceToggle(StopVoiceSessionUiAsync, desiredOn: false);
        }
        else
            _ = EnqueueVoiceToggle(() => StartVoiceSessionUiAsync(showWindow: true), desiredOn: true);
    }

    /// <summary>Окно Omni недоступно взгляду: Hide() или WindowState=Minimized
    /// (ShowInTaskbar=false — свёрнутое окно не вернуть из панели задач).</summary>
    private bool IsVoiceWindowAway()
        => _voiceWindow != null
           && (!_voiceWindow.IsVisible || _voiceWindow.WindowState == WindowState.Minimized);
    // ── Голосовая команда из основного STT («Запусти Omni» и т.п.) ──

    /// <summary>BB-081: команда запуска голосового режима, распознанная из
    /// ФИНАЛЬНОЙ реплики основного микрофонного STT (WorkerLoop). Срабатывает
    /// только на собственном mic-канале: loopback, выход Omni и отражённые
    /// реплики сессии сюда не попадают по построению, а пауза записи/мьют
    /// микрофона отсекаются ниже. Реплика-команда в LLM не уходит — пузырю
    /// подставляется конкретный исход (запущено / уже активно / причина
    /// недоступности конфигурации). Пузырь может отсутствовать (оверлей
    /// закрыт) — запуск всё равно исполняется, исход уходит в караоке/журнал.
    /// true → команда распознана и обработана; false → обычная реплика.</summary>
    private bool TryHandleVoiceLaunchCommand(string text, QaPair? pair)
    {
        // Пауза записи / выключенный микрофон: распознанный текст не считается
        // финальной mic-репликой — идёт обычным путём (буфер/LLM). BB-081:
        // выключенный захват микрофона (CaptureMic=false) — то же «микрофон
        // выключен»: команда не срабатывает, фоновое прослушивание не включается.
        if (IsPaused || Config.Ui.MicMuted || !Config.Audio.CaptureMic) return false;
        // Детектор уже-слушающей сессии — только локальный gate/состояние,
        // без обращения к незапущенному Omni.
        if (!VoiceModeLaunchCommand.IsVoiceModeLaunchCommand(text)) return false;

        var session = _voiceSession;
        var desiredOn = Volatile.Read(ref _voiceSessionDesired) == 1;
        if (session?.IsActive == true && desiredOn)
        {
            ReportVoiceLaunchResult(pair, TT("L_VoiceLaunch_AlreadyActive", "Голосовой режим уже активен"), failed: false);
            return true;
        }
        if (desiredOn && Volatile.Read(ref _voiceStartPending) > 0)
        {
            ReportVoiceLaunchResult(pair, TT("L_VoiceLaunch_AlreadyStarting", "Запуск голосового режима уже выполняется"), failed: false);
            return true;
        }

        // Конфигурация недоступна — конкретная причина без постановки старта
        // в очередь (упавший handshake дал бы общий баннер вместо причины).
        if (TryGetVoiceLaunchBlockReason(out var reason))
        {
            ReportVoiceLaunchResult(pair, reason, failed: true);
            return true;
        }

        // Живой путь как у нижней кнопки оверлея: окно + сериализованный start
        // в общей toggle-очереди (дедуп/рестарт решает StartVoiceSessionUiAsync).
        // Промежуточный статус ставим ДО постановки/подписки: старт-шаг может
        // завершиться синхронно (ранний выход — desired=0, shutdown), и тогда
        // финальный исход из ContinueWith не должен перекрываться «запускаю».
        // Сам шаг ждём НЕ в STT-воркере: ContinueWith домаршалит итог в пузырь,
        // не блокируя распознавание следующих фраз.
        Logger.Info("Voice launch command recognized from main mic STT — enqueueing session start", "Voice");
        ReportVoiceLaunchResult(pair, TT("L_VoiceLaunch_Starting", "Запускаю голосовой режим…"), failed: false);
        var startTask = EnqueueVoiceToggle(
            () => StartVoiceSessionUiAsync(showWindow: true), desiredOn: true);
        _ = startTask.ContinueWith(
            t => ReportVoiceLaunchOutcome(pair, t),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return true;
    }

    /// <summary>Итог сериализованного start-шага в пузырь команды: успех по
    /// живому состоянию контроллера, провал — по диагностике транспорта через
    /// общий локализатор голосовых ошибок; отмена stop-интентом — нейтрально.</summary>
    private void ReportVoiceLaunchOutcome(QaPair? pair, Task startTask)
    {
        try
        {
            var session = _voiceSession;
            if (session?.IsActive == true)
            {
                ReportVoiceLaunchResult(pair, TT("L_VoiceLaunch_Started", "Голосовой режим запущен"), failed: false);
                return;
            }
            if (Volatile.Read(ref _voiceSessionDesired) == 0)
            {
                ReportVoiceLaunchResult(pair, TT("L_VoiceLaunch_Cancelled", "Запуск отменён"), failed: false);
                return;
            }
            var reason = LocalizeVoiceError("start", session?.LastDiagnosticMessage)
                ?? TT("L_Voice_ErrStart", "Не удалось запустить голосовую сессию — проверьте настройки голосового режима");
            if (startTask.IsFaulted)
                Logger.Warn($"Voice launch step faulted: {startTask.Exception?.GetBaseException().Message}", "Voice");
            ReportVoiceLaunchResult(pair, reason, failed: true);
        }
        catch (Exception ex)
        {
            Logger.Debug($"Voice launch outcome report failed: {ex.Message}", "Voice");
        }
    }

    /// <summary>Зеркало <see cref="TryHandleVoiceLaunchCommand"/>: детерминированная
    /// команда «выключить Omni» из ФИНАЛЬНОЙ реплики основного mic-STT. Реплика в
    /// LLM не уходит — пузырь получает конкретный исход. Двусмысленные фразы
    /// («выключить» без цели) при живой сессии тоже гасят Omni; без сессии — просто
    /// съедаются с пояснением: они НЕ должны доезжать до tool-loop, где модель
    /// принимала их за просьбу встать на паузу и дёргала capture_pause (инцидент:
    /// mic STT дал «Выключить» → req-20 → capture_pause). Хвост финальной
    /// транскрипции, дошедший уже после остановки Omni, накрывается веткой
    /// «сессия не жива» — он тоже не доезжает до LLM.
    /// true → команда распознана и обработана; false → обычная реплика.</summary>
    private bool TryHandleVoiceStopCommand(string text, QaPair? pair)
    {
        // Тот же канальный гейт, что у запуска: пауза записи/выключенный
        // микрофон → не команда (тест-инъекция/хвост буфера), обычный путь.
        if (IsPaused || Config.Ui.MicMuted || !Config.Audio.CaptureMic) return false;
        var intent = VoiceSessionStopCommand.ClassifyStopIntent(text);
        if (intent == VoiceStopIntent.None) return false;

        var session = _voiceSession;
        var desiredOn = Volatile.Read(ref _voiceSessionDesired) == 1;
        var live = desiredOn
            && (session?.IsActive == true || Volatile.Read(ref _voiceStartPending) > 0);
        if (live)
        {
            // Живой путь как у нижней кнопки и SessionStopRequested: сериализованный
            // stop-шаг в общей toggle-очереди (захват встречи он не трогает —
            // выключается только сессия Omni). Итог домаршалится в пузырь.
            Logger.Info("Voice stop command recognized from main mic STT — enqueueing session stop", "Voice");
            ReportVoiceLaunchResult(pair, TT("L_VoiceStop_Stopping", "Выключаю голосовой режим…"), failed: false);
            var stopTask = EnqueueVoiceToggle(StopVoiceSessionUiAsync, desiredOn: false);
            _ = stopTask.ContinueWith(
                t => ReportVoiceStopOutcome(pair, t),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return true;
        }

        // Сессия не жива: либо не запускалась, либо уже остановлена — тогда это
        // хвост финальной транскрипции той же команды (или повтор «выключить»).
        // Гасить нечего, но и в LLM фразу не отпускаем: двусмысленное
        // «выключить» не должно ставить запись встречи на паузу.
        var message = intent == VoiceStopIntent.Explicit
            ? TT("L_VoiceStop_AlreadyOff", "Голосовой режим уже выключен")
            : TT("L_VoiceStop_Clarify", "Что выключить? Скажите «выключи омни» — голосовой режим, «пауза встречи» — паузу записи, «выключи микрофон» — микрофон");
        ReportVoiceLaunchResult(pair, message, failed: false);
        Logger.Info($"Voice stop phrase with no live session swallowed (intent={intent})", "Voice");
        return true;
    }

    /// <summary>Итог сериализованного stop-шага в пузырь команды: сессия
    /// погашена / намерение отменено новым start / ещё жива (стейл итог не
    /// перекрывает фейл — StopAsync сам логирует ошибку).</summary>
    private void ReportVoiceStopOutcome(QaPair? pair, Task stopTask)
    {
        try
        {
            var session = _voiceSession;
            if (session == null || !session.IsActive)
            {
                ReportVoiceLaunchResult(pair, TT("L_VoiceStop_Stopped", "Голосовой режим выключен"), failed: false);
                return;
            }
            if (Volatile.Read(ref _voiceSessionDesired) == 1)
            {
                ReportVoiceLaunchResult(pair, TT("L_VoiceStop_Cancelled", "Выключение отменено"), failed: false);
                return;
            }
            if (stopTask.IsFaulted)
                Logger.Warn($"Voice stop step faulted: {stopTask.Exception?.GetBaseException().Message}", "Voice");
            ReportVoiceLaunchResult(pair, TT("L_VoiceStop_StillActive", "Голосовой режим ещё активен — повторите «выключи омни»"), failed: false);
        }
        catch (Exception ex)
        {
            Logger.Debug($"Voice stop outcome report failed: {ex.Message}", "Voice");
        }
    }

    /// <summary>Подстановка исхода команды в пузырь + та же строка в караоке
    /// и журнал встречи (как у обычного ответа — команда видна на ленте).</summary>
    private void ReportVoiceLaunchResult(QaPair? pair, string status, bool failed)
    {
        if (pair == null) { _karaoke?.PushLine("answer", status); AppendJournalWithMemory("answer", status); return; }
        if (failed) _overlay?.MarkFailed(pair, status, DateTime.Now, 0);
        else _overlay?.MarkAnswered(pair, status, DateTime.Now, 0);
        _karaoke?.PushLine("answer", status);
        AppendJournalWithMemory("answer", status);
    }

    /// <summary>Префлайт конфигурации голосового режима до постановки старта:
    /// конкретная локализованная причина недоступности (нет адреса/ключа/
    /// модели/локального контура) либо false — старт разрешён, дальнейшие
    /// сетевые фейлы покажет штатный баннер сессии.</summary>
    private bool TryGetVoiceLaunchBlockReason(out string reason)
    {
        reason = "";
        var cfg = Config.Voice;
        if (IsLocalVoiceMode(cfg.TransportMode))
        {
            var local = cfg.Local;
            if (local.UseMainLlm)
            {
                if (string.IsNullOrWhiteSpace(Config.Api.BaseUrl))
                {
                    reason = TT("L_VoiceLaunch_NoMainLlmEndpoint", "Не задан адрес основной LLM (Api.BaseUrl) для локального голосового каскада");
                    return true;
                }
                if (string.IsNullOrWhiteSpace(Config.Api.ChatModel))
                {
                    reason = TT("L_VoiceLaunch_NoMainLlmModel", "Не задана модель основной LLM для локального голосового каскада");
                    return true;
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(local.LocalVoiceLlmUrl))
                {
                    reason = TT("L_VoiceLaunch_NoLocalLlmEndpoint", "Не задан адрес локальной голосовой LLM в настройках голосового режима");
                    return true;
                }
                if (string.IsNullOrWhiteSpace(local.LocalVoiceLlmModel))
                {
                    reason = TT("L_VoiceLaunch_NoLocalLlmModel", "Не задана модель локальной голосовой LLM в настройках голосового режима");
                    return true;
                }
            }
            // STT контура: расшаренный GigaAM движок основного STT (когда свой
            // путь не задан) либо разрешимый путь к модели — тяжёлый
            // NativeGigaamV3SttService здесь не создаём, проверяем только
            // доступность файлов модели.
            if (!string.IsNullOrWhiteSpace(local.LocalSttModelPath)
                || SttEngine is not NativeGigaamV3SttService)
            {
                var (model, vocab) = ResolveVoiceSttModel(local);
                if (model == null || vocab == null)
                {
                    reason = TT("L_VoiceLaunch_NoSttModel", "Модель GigaAM v3 не найдена — укажите путь в настройках голосового режима");
                    return true;
                }
            }
            return false;
        }

        if (string.IsNullOrWhiteSpace(cfg.BaseUrl))
        {
            reason = TT("L_VoiceLaunch_NoEndpoint", "Не задан Base URL голосового сервера — укажите его в настройках голосового режима");
            return true;
        }
        if (!Uri.TryCreate(cfg.BaseUrl.Trim(), UriKind.Absolute, out _))
        {
            reason = TT("L_VoiceLaunch_BadEndpoint", "Некорректный адрес голосового сервера — проверьте Base URL в настройках голосового режима");
            return true;
        }
        if (string.IsNullOrWhiteSpace(cfg.Model))
        {
            reason = TT("L_VoiceLaunch_NoModel", "Не задана модель голосового режима — укажите её в настройках");
            return true;
        }
        if (string.IsNullOrWhiteSpace(cfg.VoiceApiKey))
        {
            reason = TT("L_VoiceLaunch_NoKey", "Не задан API-ключ голосового режима — укажите его в настройках (раздел «Голос»)");
            return true;
        }
        return false;
    }

    /// <summary>Показать/поднять VoiceWindow и синхронизировать его проекции
    /// с текущим состоянием сессии. Только UI-поток.</summary>
    private void ShowVoiceWindow()
    {
        _voiceWindow ??= CreateVoiceWindow();
        _voiceWindow.ApplyConfig(Config.Voice);
        _voiceWindow.ApplyFaceTheme(Config.Voice.FaceTheme);
        // Первый показ окна — сразу pet-режим (только 3D-голова; двойной клик
        // по голове разворачивает). Разовый вызов до Show(): геометрия
        // развёрнутого состояния уже применена из конфига — не 0×0.
        _voiceWindow.EnterPetModeInitially();
        if (!_voiceWindow.IsVisible) _voiceWindow.Show();
        // Свёрнутое (minimize) окно возвращаем в Normal — иначе Show/Activate
        // оставили бы его на панели свёрнутых borderless-окон.
        if (_voiceWindow.WindowState == WindowState.Minimized)
            _voiceWindow.WindowState = WindowState.Normal;
        _voiceWindow.Activate();

        _voiceLevelsTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(66) };
        _voiceLevelsTimer.Tick -= OnVoiceLevelsTick;
        _voiceLevelsTimer.Tick += OnVoiceLevelsTick;
        _voiceLevelsTimer.Start();

        var session = EnsureVoiceController();
        _voiceWindow.SetVisualState(session.VisualState, session.ActiveToolName);
        _voiceWindow.SetMicMuted(session.MicMuted);
        _voiceWindow.SetListenMode(session.ListenMode);
        _voiceWindow.SetBackgroundJobs(_voiceBrain?.ActiveJobCount ?? 0);
        UpdateVoiceUsageLine();
        _voiceWindow.SetLocalEngineStatus(IsLocalVoiceMode(Config.Voice.TransportMode)
            ? _localVoiceTts?.CurrentStatus : null);
        UpdateOverlayVoiceButton(session.TransportState);
        Logger.Info("VoiceWindow shown", "Voice");
    }

    /// <summary>Сериализованный шаг «запустить сессию»: показ окна (если
    /// просили) → StartAsync. IsActive в момент исполнения перепроверяем —
    /// сессия могла подняться между кликом и нашей очередью. Переподключение
    /// и смена настроек обходят этот guard: StartAsync сначала полностью
    /// останавливает предыдущий транспорт и аудиопайплайн.</summary>
    private async Task StartVoiceSessionUiAsync(bool showWindow, bool forceRestart = false)
    {
        try
        {
            // Шаг мог устареть до исполнения: пользователь уже нажал stop
            // (desired=0 — stop/reconnect-клик позже нас) или приложение
            // завершается. Без проверки выстроенный в очередь старт поднял бы
            // микрофон/транспорт и всплыло бы окно на всё время StartAsync,
            // пока встречный stop-шаг не дошёл до исполнения.
            if (Volatile.Read(ref _voiceSessionDesired) == 0 || _shuttingDown) return;
            if (showWindow)
            {
                try { await Dispatcher.InvokeAsync(ShowVoiceWindow).Task.ConfigureAwait(false); }
                catch (Exception ex) { Logger.Debug($"Voice window show: {ex.Message}", "Voice"); }
            }

            var session = EnsureVoiceController();
            // После ошибки провайдера транспорт может оставаться подключённым.
            // Явный рестарт всё равно пересоздаёт его через StartAsync.
            if (session.IsActive && !forceRestart) return;
            await session.StartAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Отмена — всегда следствие stop-интента (RequestSessionCancellation
            // при enqueue stop'а или teardown): брошенная попытка не является
            // фейлом, баннер «не удалось запустить» не показываем даже если
            // desired к этому моменту снова 1 (быстрый toggle off→on).
            Logger.Debug("Voice session start canceled by stop intent", "Voice");
        }
        catch (Exception ex)
        {
            Logger.Warn($"Voice session start failed: {ex.Message}", "Voice");
            // desired=0: старт — брошенная попытка (пользователь успел нажать
            // stop или сессию гасят): баннер не открываем, следующий stop-шаг
            // сам гасит кольцо и окно.
            if (Volatile.Read(ref _voiceSessionDesired) == 0) return;
            try
            {
                await Dispatcher.InvokeAsync(() =>
                    _voiceWindow?.ShowError(
                        LocalizeVoiceError("start", ex.Message)
                            ?? TT("L_Voice_ErrStart", "Не удалось запустить голосовую сессию — проверьте настройки голосового режима")))
                    .Task.ConfigureAwait(false);
            }
            catch (Exception) { /* диспетчер уже умирает — выход идёт */ }
        }
    }

    /// <summary>Сериализованный шаг «остановить сессию»: StopAsync → сброс
    /// кольца/баннера и скрытие окна. Ошибку останова не показываем — это
    /// явное действие пользователя, а не фейл сессии.</summary>
    private Task StopVoiceSessionUiAsync() => StopVoiceSessionUiAsync(hideWindow: true);

    private async Task StopVoiceSessionUiAsync(bool hideWindow)
    {
        var s = _voiceSession;
        try
        {
            if (s != null) await s.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex) { Logger.Warn($"Voice session stop failed: {ex.Message}", "Voice"); }

        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                // Stop-шаг не трогает UI, если намерение уже «on»: WM_CLOSE
                // ставит stop в очередь, а быстрый хоткей успевает показать
                // НОВОЕ окно до исполнения этого callback — Hide() гасил бы его
                // и убивал уровни по чужому стопу. desired=1 ставится только
                // вместе с start-шагом, который сам отрисует окно/кольцо.
                if (Volatile.Read(ref _voiceSessionDesired) != 0) return;
                // Idle сбрасывает ленту субтитров (ResetSubtitles внутри
                // SetVisualState): иначе хвост умершей сессии встретил бы
                // пользователя при следующем показе окна до первой проекции
                // новой сессии.
                _voiceWindow?.SetVisualState(VoiceVisualState.Idle);
                _voiceWindow?.ShowError(null);
                if (hideWindow) _voiceWindow?.Hide();
                UpdateOverlayVoiceButton(VoiceTransportState.Disconnected);
                // Сессия мертва — тик уровней на невидимом окне бессмыслен;
                // ShowVoiceWindow перезапустит его при следующем показе.
                _voiceLevelsTimer?.Stop();
            }).Task.ConfigureAwait(false);
        }
        catch (Exception) { /* диспетчер умирает — teardown и так идёт */ }
    }


    private VoiceWindow CreateVoiceWindow()
    {
        var w = new VoiceWindow();
        w.MicMuteToggled += muted =>
        {
            var s = EnsureVoiceController();
            if (s.MicMuted != muted) s.MicMuted = muted;
            _voiceWindow?.SetMicMuted(s.MicMuted);
        };
        w.ListenModeToggled += mode =>
        {
            var s = EnsureVoiceController();
            s.ListenMode = mode;
            _voiceWindow?.SetListenMode(s.ListenMode);
        };
        w.InterruptRequested += () =>
        {
            EnsureVoiceController().RequestInterrupt();
            w.ProjectParticleCaption(null);
        };
        w.OpenVoiceSettingsRequested += () => OpenSettingsAndHighlight("voice");
        w.ReconnectRequested += () =>
        {
            _ = EnqueueVoiceToggle(() => StartVoiceSessionUiAsync(showWindow: false, forceRestart: true), desiredOn: true);
        };
        w.SessionClosedByUser += () =>
        {
            // «Завершить голосовую сессию»: полный stop через очередь —
            // окно прячется внутри шага после отработки StopAsync.
            _ = EnqueueVoiceToggle(StopVoiceSessionUiAsync, desiredOn: false);
        };
        // Hide-only пути (кнопка шапки OnHideWindowClick, ToggleVoiceWindow —
        // сессия живёт дальше) приходят сюда же, что и stop-скрытие: тик
        // уровней на невидимом окне не нужен. Повторный запуск — только в
        // ShowVoiceWindow, как и задумано (Show() даёт IsVisible=true).
        w.IsVisibleChanged += (_, _) =>
        {
            if (w.IsVisible) return;
            _voiceLevelsTimer?.Stop();
            // Скрыли окно при живой сессии — пользователю нужна подсказка,
            // как вернуть (трей / кнопка голосового режима в оверлее / голосом),
            // и индикатор на кнопке оверлея («слушает в фоне»).
            if (_voiceSession?.IsActive == true)
            {
                UpdateOverlayVoiceButton(_voiceSession.TransportState);
                ShowVoiceHiddenHint();
            }
        };
        // Свёртка в панель задач/восстановление меняют «доступность взгляду»
        // без IsVisibleChanged — то же кольцо «слушает в фоне» на оверлее.
        w.StateChanged += (_, _) =>
        {
            if (_voiceSession?.IsActive == true)
                UpdateOverlayVoiceButton(_voiceSession.TransportState);
        };


        // Крестик шапки завершает сессию полностью (full stop через
        // SessionClosedByUser), отдельная кнопка шапки делает Hide. Истинный
        // Close (Alt+F4/WM_CLOSE, Close() на выходе) убивает HWND навсегда:
        // ссылку обнуляем, иначе следующий ShowVoiceWindow упал бы на Show()
        // у мёртвого окна, а stop-шаг — на Hide() до сброса кольца оверлея.
        w.Closed += (_, _) =>
        {
            if (ReferenceEquals(_voiceWindow, w)) _voiceWindow = null;
            // Закрытое окно = конец сессии, как у кнопки «Завершить»: иначе
            // микрофон/транспорт продолжали работать вслепую (скрытое окно
            // сюда не попадает — Hide() не вызывает Closed). Только stop через
            // серийную очередь: без прямых вызовов StopAsync из обработчика.
            var session = _voiceSession;
            if (session?.IsActive == true || Volatile.Read(ref _voiceSessionDesired) == 1)
                _ = EnqueueVoiceToggle(StopVoiceSessionUiAsync, desiredOn: false);
        };
        return w;
    }


    /// <summary>Синхронный teardown на выходе: OnExit не async, поэтому ждём
    /// короткий дедлайн — дальше процесс уходит, сессия гаснет вместе с ним.</summary>
    private void TeardownVoiceSession()
    {
        _voiceLevelsTimer?.Stop();
        var s = _voiceSession;
        try
        {
            Task.Run(async () =>
            {
                if (s != null) await s.DisposeAsync().ConfigureAwait(false);
                if (_localVoiceTts != null) await _localVoiceTts.DisposeAsync().ConfigureAwait(false);
                (_localVoiceLlm as IDisposable)?.Dispose();
            }).Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) { Logger?.Debug($"Voice teardown: {ex.Message}", "Voice"); }
        try { _voiceWindow?.Close(); } catch { /* выход идёт в любом случае */ }
    }

    private void OnVoiceLevelsTick(object? sender, EventArgs e)
    {
        var s = _voiceSession;
        var w = _voiceWindow;
        if (s == null || w == null) return;
        // Переоценка каждый тик: Speaking→Listening при дренаже выходного буфера
        // не имеет события (IVoiceAudioPipeline без OutputPlayingChanged) — иначе
        // рот «жевал» в тишине до следующего транспортного события.
        s.RefreshVisualState();
        w.SetLevels(s.CurrentInputLevel, s.CurrentOutputLevel);
        if (w.IsVisible && w.WindowState != WindowState.Minimized)
            w.ProjectParticleCaption(Volatile.Read(ref _voiceSessionDesired) == 1 ? s.CurrentParticleCaption() : null);
        w.SetBackgroundJobs(_voiceBrain?.ActiveJobCount ?? 0);
    }

    /// <summary>Индикатор кнопки голосового режима в нижней панели оверлея —
    /// общее правило toggle: зелёное кольцо = сессия жива (Ready/Listening/
    /// Thinking/Speaking), золотое = частичное (подключение, «слушает в фоне»
    /// при спрятанном окне), красное = Faulted, оранжевое + перечёркивание =
    /// выкл. Приводим через OverlayWindow.ApplyToggleIndicator (общий хелпер
    /// всех нижних тумблеров — кольцо «Bd» + линия «Strike» шаблона).</summary>
    private void UpdateOverlayVoiceButton(VoiceTransportState state)
    {
        var overlay = _overlay;
        var btn = overlay?.VoiceButton;
        if (overlay == null || btn == null) return;
        // Окно спрятано/свёрнуто при живой сессии — частичное состояние
        // «слушает в фоне» и подсказка, что клик вернёт окно (не остановит).
        var away = IsVoiceWindowAway() && _voiceSession?.IsActive == true;
        var visual = away ? OverlayWindow.ToggleIndicatorVisual.Partial : state switch
        {
            VoiceTransportState.Faulted => OverlayWindow.ToggleIndicatorVisual.Faulted,
            VoiceTransportState.Connecting => OverlayWindow.ToggleIndicatorVisual.Partial,
            VoiceTransportState.Ready or VoiceTransportState.Listening
                or VoiceTransportState.Thinking or VoiceTransportState.Speaking => OverlayWindow.ToggleIndicatorVisual.On,
            _ => OverlayWindow.ToggleIndicatorVisual.Off,
        };
        overlay.ApplyToggleIndicator(btn, visual);
        btn.SetResourceReference(ToolTipService.ToolTipProperty,
            away ? "L_Voice_ShowWindowTip"
                 : visual == OverlayWindow.ToggleIndicatorVisual.Off ? "L_Ovl_VoiceOffTip" : "L_TT_Voice");
    }

    /// <summary>Трей-балун при скрытии окна Omni при живой сессии: Omni
    /// продолжает слушать, вернуть окно — через трей, кнопку голосового
    /// режима в оверлее или голосом («покажи окно»). Балун повторяем при
    /// каждом скрытии — пользователь мог пропустить первый.</summary>
    private void ShowVoiceHiddenHint()
    {
        try
        {
            if (TrayIcon == null || !TrayIcon.Visible) return;
            TrayIcon.BalloonTipTitle = TT("L_Voice_HiddenTitle", "Omni слушает");
            TrayIcon.BalloonTipText = TT("L_Voice_HiddenBody",
                "Окно Omni скрыто — сессия продолжает слушать. Вернуть: трей → «Показать голосовое окно Omni» или кнопка голосового режима в оверлее. Можно и голосом — если в настройках есть команда на «показать окно».");
            TrayIcon.ShowBalloonTip(4000);
            Logger.Info("Omni window hidden — tray hint shown", "Voice");
        }
        catch (Exception ex) { Logger.Warn($"ShowVoiceHiddenHint failed: {ex.Message}", "Voice"); }
    }

    // ── События контроллера → UI/журнал ───────────────────────────────

    private void OnVoiceLiveSubtitle(VoiceTranscriptEvent evt)
    {
        // Та же эпоха, что у OnVoiceVisualState: субтитр умирающей сессии,
        // стоящий в очереди диспетчера, не должен всплыть на окне новой
        // (быстрый restart/hide→show). Журнальный финал (OnVoiceTurnCompleted)
        // эпохой сознательно не режется — реплика реально прозвучала.
        var epoch = Volatile.Read(ref _voiceUiEpoch);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (epoch != Volatile.Read(ref _voiceUiEpoch)) return;
            _voiceWindow?.ShowLiveSubtitle(evt.Role, evt.Text, evt.IsFinal);
        });
    }

    private void OnVoiceTurnCompleted(VoiceTranscriptEvent evt)
    {
        // Финальные реплики сессии — полноценные строки журнала/памяти.
        // System-реплики шумные, в журнал не пишем.
        var role = evt.Role switch
        {
            VoiceTurnRole.User => "user",
            VoiceTurnRole.Assistant => "answer",
            _ => null,
        };
        if (role == null || string.IsNullOrWhiteSpace(evt.Text)) return;
        // Речь собеседника журналирует основной STT-контур, не Voice-зеркало.
        if (evt.Source == VoiceAudioSource.SystemLoopback) return;
        var speaker = evt.Source switch
        {
            VoiceAudioSource.Microphone => "mic",
            VoiceAudioSource.SystemLoopback => "loopback",
            _ => null,
        };
        AppendJournalWithMemory(role, evt.Text.Trim(), speaker, source: "omni");

        // Дефект B: зеркало финальных реплик голосовой сессии в основную ленту —
        // ровно один раз (дедуп до TurnCompleted живёт в контроллере).
        // SystemLoopback-реплики НЕ зеркалим: речь собеседника основной контур
        // сам выводит строкой [Динамик] — дубль был бы у каждой её реплики.
        // Пузырь чисто транскрипторный (transcriptOnly): LLM-задачи нет — на
        // вопрос юзера уже ответила сама Omni голосом.
        var label = evt.Role == VoiceTurnRole.User
            ? TT("L_Label_OmniUser", "[Omni · Вы]")
            : TT("L_Label_Omni", "[Omni]");
        var text = evt.Text.Trim();
        _ = Dispatcher.InvokeAsync(() =>
        {
            _overlay?.AddSendingItem($"{label} {text}", 0, DateTime.Now, null, null, 0, transcriptOnly: true, omniMirror: true);
            _karaoke?.PushLine(role, $"{label} {text}");
        });
    }

    private void OnVoiceVisualState(VoiceVisualState state)
    {
        var epoch = Volatile.Read(ref _voiceUiEpoch);
        _ = Dispatcher.InvokeAsync(() =>
        {
            // Та же защита от опоздавших проекций, что у OnVoiceTransportState:
            // колбек, рождённый до пользовательского действия, не рисует
            // сферу/пилюлю; и даже в своей эпохе проецируем только актуальное
            // состояние контроллера (событие могло устареть пока ехало в
            // очереди диспетчера — после него уже есть более новое).
            if (epoch != Volatile.Read(ref _voiceUiEpoch)) return;
            if (_voiceSession?.VisualState != state) return;
            _voiceWindow?.SetVisualState(state, _voiceSession?.ActiveToolName);
        });
    }

    private void OnVoiceTransportState(VoiceTransportState state)
    {
        // Коммит ключа конфигурации: транспорт реально поднялся (первый переход
        // в рабочее состояние — Ready/Listening/Thinking/Speaking). На Faulted/
        // Disconnected pending-ключ обнуляем, чтобы не закоммитить чужую попытку.
        // Идёт вне проверки эпохи — это состояние данных, не UI-проекция.
        if (state is VoiceTransportState.Ready or VoiceTransportState.Listening
            or VoiceTransportState.Thinking or VoiceTransportState.Speaking)
            Interlocked.Exchange(ref _activeVoiceConfigKey,
                Volatile.Read(ref _pendingVoiceConfigKey));
        else if (state is VoiceTransportState.Faulted or VoiceTransportState.Disconnected)
            Interlocked.Exchange(ref _pendingVoiceConfigKey, null);

        var epoch = Volatile.Read(ref _voiceUiEpoch);
        _ = Dispatcher.InvokeAsync(() =>
        {
            var stale = epoch != Volatile.Read(ref _voiceUiEpoch);
            var desired = Volatile.Read(ref _voiceSessionDesired) == 1;
            // Эпоха не ловит события, рождённые уже после неё: умирающий
            // транспорт ещё эмитит Disconnected/Faulted в teardown, пока
            // следующая сессия поднимается. Проецируем только то, что
            // совпадает с живым состоянием контроллера — опоздавшее
            // Disconnected не гасит кольцо новой сессии, опоздавший Faulted
            // не жжёт на ней баннер «соединение потеряно».
            var live = _voiceSession?.TransportState ?? VoiceTransportState.Disconnected;
            if (live != state) return;
            // desired=0: показываем только Disconnected — он гасит кольцо.
            // Connecting от брошенной попытки (юзер уже нажал stop, а старт ещё
            // докручивает сокет) кольцо перезажигать не должен: любой путь,
            // который реально поднимает сессию, ставит desired=1.
            var showUi = !stale
                && (desired || state is VoiceTransportState.Disconnected);
            if (showUi) UpdateOverlayVoiceButton(state);
            var w = _voiceWindow;
            if (w == null) return;
            if (state == VoiceTransportState.Faulted)
            {
                if (!showUi) return;
                w.ClearParticlePresentation();
                var msg = LocalizeVoiceError("server", _voiceSession?.LastDiagnosticMessage)
                    ?? TT("L_Voice_ConnectionLost", "Соединение голосового канала потеряно");
                w.ShowError(msg);
            }
            else if (state is VoiceTransportState.Ready or VoiceTransportState.Connecting)
            {
                w.ShowError(null);
            }
        });
    }

    private void OnVoiceDiagnostic(VoiceDiagnosticEvent evt)
    {
        if (evt.Severity >= VoiceDiagnosticSeverity.Warning)
            Logger.Warn($"Voice diag [{evt.Stage}]: {evt.Message}", "Voice");
        else
            Logger.Debug($"Voice diag [{evt.Stage}]: {evt.Message}", "Voice");
        if (evt.Severity != VoiceDiagnosticSeverity.Error) return;

        // Ожидаемые ошибки не показываем: гонка response.cancel против уже
        // завершившегося ответа — штатная ситуация, а не фейл канала.
        var localized = LocalizeVoiceError(evt.Stage, evt.Message);
        if (localized == null) return;

        var epoch = Volatile.Read(ref _voiceUiEpoch);
        _ = Dispatcher.InvokeAsync(() =>
        {
            // Поздняя ошибка умирающей сессии (пользователь уже нажал stop)
            // не открывает баннер — stop-шаг сам гасит кольцо и баннер.
            if (epoch != Volatile.Read(ref _voiceUiEpoch)) return;
            if (Volatile.Read(ref _voiceSessionDesired) == 0) return;
            _voiceWindow?.ShowError(localized);
        });
    }

    /// <summary>Прогресс авто-reconnect в пилюлю статуса: «Переподключаюсь…
    /// (попытка k/N)» вместо красной плашки на время цикла; (0,0) — финал,
    /// текст возвращает следующее SetVisualState (фолбэк — явный сброс,
    /// чтобы строка попытки не зависла после успешного восстановления,
    /// где SetVisualState уже может совпадать с прошлым).</summary>
    private void OnVoiceReconnectProgress(int attempt, int maxAttempts)
    {
        var epoch = Volatile.Read(ref _voiceUiEpoch);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (epoch != Volatile.Read(ref _voiceUiEpoch)) return;
            var w = _voiceWindow;
            if (w == null) return;
            if (attempt > 0)
                w.SetStatusText(
                    string.Format(
                        TT("L_Voice_State_ReconnectingFmt", "Переподключаюсь… (попытка {0})"),
                        attempt),
                    "WarnBrush");
            else
                w.SetVisualState(_voiceSession?.VisualState ?? VoiceVisualState.Idle);
        });
    }

    /// <summary>«Новый чат» главного окна: Omni теряет контекст прежнего разговора.
    /// Живая сессия перезапускается без resume-блока (сессионный транскрипт
    /// стёрт ДО enqueue — гоночный старт не успеет собрать резюме); на простое
    /// стирается только память для следующего подключения.</summary>
    internal void ResetOmniVoiceContext()
    {
        var ctl = _voiceSession;
        if (ctl == null) return;
        ctl.ClearConversationContext();
        _ = ResetOmniVoiceContextSafeAsync(ctl);
    }

    private async Task ResetOmniVoiceContextSafeAsync(VoiceSessionController ctl)
    {
        try
        {
            await ctl.ResetConversationContextAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Omni conversation reset failed: {ex.Message}", "Voice");
        }
    }


    /// <summary>Граница локализации голосовых ошибок: технические строки
    /// транспорта/протокола превращаем в полностью локализованные причины.
    /// Код провайдера ([code] в начале payload) показываем как технический
    /// идентификатор в скобках; сырой английский текст сервера в баннер не
    /// тащим — он уже в журнале (OnVoiceDiagnostic пишет Warn/Debug).
    /// Возвращает null для ожидаемых ошибок, которые показывать не надо
    /// (гонка response.cancel против уже завершённого response).</summary>
    private static string? LocalizeVoiceError(string? stage, string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var msg = message.Trim();

        // Код провайдера: OpenAI-протокол публикует ошибку как "[code] message".
        string? code = null;
        if (msg.Length > 2 && msg[0] == '[')
        {
            var close = msg.IndexOf(']');
            if (close > 1)
            {
                code = msg[1..close];
                msg = msg[(close + 1)..].TrimStart();
            }
        }

        // response_cancel_not_active — штатная гонка нашего cancel против уже
        // завершённого response (протокол шлёт её Debug'ом; если вдруг пришла
        // Error'ом — итог тот же). Подавляем строго по коду либо по точной
        // серверной формулировке: прочие ошибки отмены и invalid_value —
        // настоящие ошибки, их показываем.
        if (string.Equals(code, "response_cancel_not_active", StringComparison.Ordinal)
            || (code == null && msg.Contains(
                "Cancellation failed: no active response", StringComparison.OrdinalIgnoreCase)))
            return null;

        var reason = VoiceErrorReason(stage, code, msg);
        return code != null
            ? string.Format(TT("L_Voice_ErrorCodeFmt", "{0} [{1}]"), reason, code)
            : reason;
    }

    // Числовые статусы провайдера — только как отдельные слова («HTTP 401»,
    // «status 429»), не внутри длинных чисел/идентификаторов.
    private static readonly System.Text.RegularExpressions.Regex VoiceAuthStatusRe = new(@"\b(401|403)\b", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex VoiceQuotaStatusRe = new(@"\b429\b", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Классификация причины голосовой ошибки: точные коды провайдера
    /// и известные стадии → конкретная локализованная причина; сигнатуры в
    /// тексте (включая кириллические слова собственных диагностик) → общий
    /// класс; ничего не распознано → безопасный локализованный fallback по
    /// стадии (сырой payload любого языка в баннер не поднимаем).</summary>
    private static string VoiceErrorReason(string? stage, string? code, string msg)
    {
        // Стадии локального каскада известны точно по stage.
        switch (stage)
        {
            case "stt":
                return TT("L_Voice_ErrStt",
                    "Распознавание речи недоступно — проверьте модель STT в настройках голосового режима");
            case "llm":
                return TT("L_Voice_ErrLlm",
                    "Голосовая модель не ответила — проверьте адрес и ключ локальной LLM в настройках");
            case "tts":
                return TT("L_Voice_ErrTts",
                    "Синтез речи недоступен — проверьте движок TTS в настройках голосового режима");
            case "reconnect":
                // Исчерпание авто-цикла: текст уже собран контроллером с
                // причиной — показываем как есть (русская фраза диагностики).
                return msg;
        }

        // Точные коды провайдера (OpenAI realtime / OpenAI-совместимые шлюзы).
        switch (code)
        {
            case "unsupported_voice" or "invalid_voice":
                return TT("L_Voice_ErrUnsupportedVoice",
                    "Выбранный голос не поддерживается голосовым сервером — смените голос в настройках");
            case "model_not_found" or "unsupported_model" or "invalid_model" or "model_not_supported":
                return TT("L_Voice_ErrModel",
                    "Модель недоступна для голосового режима или не найдена — проверьте имя модели в настройках");
            case "invalid_parameter" or "unknown_parameter" or "missing_parameter"
                or "missing_required_parameter" or "unsupported_parameter"
                or "invalid_value" or "invalid_request_error":
                return TT("L_Voice_ErrInvalidParam",
                    "Сервер отклонил параметры голосовой сессии — проверьте настройки голосового режима");
            case "missing_api_key":
                return TT("L_Voice_ErrMissingKey",
                    "Не задан API-ключ голосового режима — укажите его в настройках (раздел «Голос»)");
            case "invalid_api_key" or "api_key_invalid" or "authentication_error"
                or "permission_denied" or "unauthorized":
                return TT("L_Voice_ErrAuth",
                    "Голосовой сервер отклонил авторизацию — проверьте API-ключ голосового режима в настройках");
            case "rate_limit_exceeded" or "rate_limit" or "insufficient_quota"
                or "quota_exceeded" or "resource_exhausted":
                return TT("L_Voice_ErrQuota",
                    "Превышен лимит или квота голосового сервиса — проверьте баланс/тариф провайдера или повторите позже");
            case "content_policy_violation" or "content_filter" or "safety"
                or "moderation_blocked" or "usage_policy_violation":
                return TT("L_Voice_ErrPolicy",
                    "Запрос заблокирован политикой провайдера — переформулируйте реплику или смените модель");
        }

        // Сигнатуры в тексте: от частных классов к общим. Кириллические слова
        // тоже учитываем — сюда проходят и собственные диагностики транспорта.
        if (HasAny(msg, "api key", "api_key", "apikey", "api-ключ")
            && HasAny(msg, "missing", "empty", "not set", "not configured", "required",
                "absent", "не задан", "пуст"))
            return TT("L_Voice_ErrMissingKey",
                "Не задан API-ключ голосового режима — укажите его в настройках (раздел «Голос»)");
        if (HasAny(msg, "unauthorized", "authentication", "forbidden", "access denied",
                "permission_denied", "не авторизован", "отклонил авторизацию")
            || VoiceAuthStatusRe.IsMatch(msg)
            || (HasAny(msg, "api key", "api_key", "apikey", "api-ключ")
                && HasAny(msg, "invalid", "incorrect", "revoked", "expired", "not valid", "reject")))
            return TT("L_Voice_ErrAuth",
                "Голосовой сервер отклонил авторизацию — проверьте API-ключ голосового режима в настройках");
        if (HasAny(msg, "rate limit", "rate_limit", "too many requests", "quota",
                "insufficient", "billing", "credit", "resource_exhausted", "usage limit",
                "квот", "лимит")
            || VoiceQuotaStatusRe.IsMatch(msg))
            return TT("L_Voice_ErrQuota",
                "Превышен лимит или квота голосового сервиса — проверьте баланс/тариф провайдера или повторите позже");
        if (HasAny(msg, "policy", "safety", "moderation", "content_filter",
                "blocked by provider", "политик", "модерац"))
            return TT("L_Voice_ErrPolicy",
                "Запрос заблокирован политикой провайдера — переформулируйте реплику или смените модель");
        if (HasAny(msg, "unsupported voice", "invalid voice", "unknown voice")
            || (HasAny(msg, "voice") && HasAny(msg, "not supported", "unsupported", "must be one of")))
            return TT("L_Voice_ErrUnsupportedVoice",
                "Выбранный голос не поддерживается голосовым сервером — смените голос в настройках");
        if (HasAny(msg, "model")
            && HasAny(msg, "not found", "does not exist", "unknown", "unsupported",
                "not supported", "invalid", "unavailable", "must be one of"))
            return TT("L_Voice_ErrModel",
                "Модель недоступна для голосового режима или не найдена — проверьте имя модели в настройках");
        if (HasAny(msg, "invalid_parameter", "unknown parameter", "invalid parameter",
                "unexpected parameter", "missing required", "invalid value",
                "unrecognized", "unsupported parameter", "некорректный параметр"))
            return TT("L_Voice_ErrInvalidParam",
                "Сервер отклонил параметры голосовой сессии — проверьте настройки голосового режима");
        if (HasAny(msg, "baseurl", "base url", "absolute uri", "invalid uri", "endpoint"))
            return TT("L_Voice_ErrEndpoint",
                "Некорректный адрес голосового сервера — проверьте Base URL в настройках голосового режима");
        if (HasAny(msg, "timed out", "timeout", "deadline exceeded",
                "не завершил", "не ответил", "превышено время"))
            return TT("L_Voice_ErrTimeout",
                "Голосовой сервер не ответил вовремя — повторите попытку или проверьте адрес и сеть");
        if (HasAny(msg, "websocket", "socket", "connection", "connect ", "refused",
                "unreachable", "network", "handshake", "remote party", "closed the",
                "оборвал", "соединен", "не удалось подключ"))
            return TT("L_Voice_ErrConnection",
                "Не удалось соединиться с голосовым сервером — проверьте сеть, адрес и доступность сервиса");

        return stage switch
        {
            "server" => TT("L_Voice_ErrProvider",
                "Голосовой сервис вернул ошибку — подробности в журнале"),
            "connect" or "socket" or "setup" => TT("L_Voice_ErrConnection",
                "Не удалось соединиться с голосовым сервером — проверьте сеть, адрес и доступность сервиса"),
            "start" => TT("L_Voice_ErrStart",
                "Не удалось запустить голосовую сессию — проверьте настройки голосового режима"),
            _ => TT("L_Voice_ErrUnknown",
                "Сбой голосовой сессии — подробности в журнале"),
        };
    }

    private static bool HasAny(string haystack, params string[] needles)
    {
        foreach (var n in needles)
            if (haystack.Contains(n, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void OnVoiceBargeIn(double latencyMs)
    {
        _ = Dispatcher.InvokeAsync(() => _voiceWindow?.ShowError(null));
        Logger.Debug($"Voice barge-in observed: {latencyMs:F1} ms", "Voice");
    }

    private void OnVoiceUsage()
    {
        // Расход голосовой сессии лёг в TokenLedger — пересчитываем счётчики оверлея
        // и строку расхода текущего разговора в окне Omni.
        _ = Dispatcher.InvokeAsync(() =>
        {
            UpdateTokenDisplay();
            UpdateVoiceUsageLine();
        });
    }

    /// <summary>
    /// Строка счётчика окна Omni: токены текущего разговора + $/₽ по тарифу
    /// модели (поминутным — по секундам сессии). Неизвестная модель — только
    /// токены и «цена неизвестна», $ не выдумываем.
    /// </summary>
    private void UpdateVoiceUsageLine()
    {
        var w = _voiceWindow;
        var session = _voiceSession;
        if (w == null) return;
        if (session == null)
        {
            w.SetUsageLine(null, null);
            return;
        }
        var t = session.ConversationUsageTotals;
        var total = t.TotalTokens;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var usd = VoicePricingCatalog.ComputeCostUsd(t, Config.Voice.Model);
        string text;
        if (usd.HasValue)
        {
            var rubRate = Config.Voice.CostRubPerUsd > 0 ? Config.Voice.CostRubPerUsd : 92.0;
            text = string.Format(inv,
                TT("L_Voice_UsageLineFmt", "{0} ток · {1} · ≈{2} ₽"),
                VoicePricingCatalog.FormatTokens(total),
                usd.Value.ToString("$0.###", inv),
                (usd.Value * rubRate).ToString("0.##", inv));
        }
        else
        {
            text = string.Format(inv,
                TT("L_Voice_UsageLineUnknownFmt", "{0} ток · {1}"),
                VoicePricingCatalog.FormatTokens(total),
                TT("L_Voice_UsagePriceUnknown", "цена неизвестна"));
        }
        var tip = string.Format(inv,
            TT("L_Voice_UsageTipFmt",
                "Модель: {0}\nВход: текст {1} (кэш {2}), аудио {3}\nВыход: текст {4}, аудио {5}\nСессия: {6} с"),
            Config.Voice.Model,
            t.InputTextTokens.ToString(inv), t.InputCachedTextTokens.ToString(inv),
            t.InputAudioTokens.ToString(inv),
            t.OutputTextTokens.ToString(inv), t.OutputAudioTokens.ToString(inv),
            t.SessionSeconds.ToString("0.#", inv));
        w.SetUsageLine(text, tip);
    }

    /// <summary>Дополнение системного промпта основной LLM на время активной
    /// голосовой сессии: пользователь говорит со второй (голосовой) моделью,
    /// а основная остаётся текстовым каналом чата и целью delegate_to_main_llm.
    /// Клауза живая — строится заново на каждый запрос и исчезает сразу после
    /// закрытия сессии; при выключенной основной LLM (LlmDisabled) не добавляется
    /// вообще — контекст голосового режима ей не отправляется.</summary>
    private const string VoiceSessionContextClause =
        "\n\n[Голосовой режим активен] Пользователь параллельно общается вслух со второй " +
        "(голосовой) моделью — это отдельная сессия, не этот чат. Её реплики в транскрипт " +
        "идут с ролями user/answer и пометкой источника; фоновые поручения от голосовой " +
        "модели приходят как обычные запросы оператора (в чате они помечены тегом " +
        "[Voice]) — выполняй их в той же манере. Не отвечай самой голосовой модели: " +
        "твои ответы видит только пользователь.";

    /// <summary>Применяет <see cref="VoiceSessionContextClause"/> к собранному
    /// системному промпту: добавляет пометку только когда голосовая сессия жива
    /// И основная LLM не выключена. Все LLM-пути (ручной чат, фоновая речь,
    /// расширение ответа) зовут это после ApplyContextToPrompt.</summary>
    internal string ApplyVoiceSessionContextToPrompt(string prompt)
    {
        if (Config.Ui.LlmDisabled) return prompt;
        if (_voiceSession?.IsActive != true) return prompt;
        return prompt + VoiceSessionContextClause;
    }

    // ── IVoiceMainLlmHost: peek-инструмент и делегация в основную LLM ──

    public VoiceMeetingSnapshot GetMeetingSnapshot(int maxRecentTurns = 8)
    {
        var turns = new List<string>();
        // Текущий чат — живой разговорный контекст (как chat_read_messages:
        // читается безусловно), это НЕ чтение сохранённых фактов памяти —
        // ThreadFactReadEnabled сюда не применяем (BB-2.63 decoupling).
        foreach (var m in RecentMainChatTurns(Math.Max(1, maxRecentTurns)))
        {
            var text = m.Content ?? "";
            if (text.Length > 240) text = text[..240] + "…";
            turns.Add($"{m.Role}: {text}");
        }

        var readMeetings = Config.Memory.MeetingSearchEnabled;
        var meetingId = readMeetings ? MeetingJournal?.CurrentId : null;
        var memId = readMeetings ? _currentMemoryMeetingId : null;
        var title = "Текущая встреча";
        if (memId != null)
        {
            try
            {
                var t = MemoryStore?.GetMeeting(memId.Value)?.Title;
                if (!string.IsNullOrWhiteSpace(t)) title = t;
            }
            catch { /* стор мог потухнуть — заголовок не критичен */ }
        }

        var docs = new List<string>();
        if (meetingId != null && _attachmentStore != null)
        {
            try
            {
                foreach (var att in _attachmentStore.ListMeetingDocuments(meetingId))
                    if (!att.Doc.Deleted) docs.Add(att.Doc.DisplayName);
            }
            catch (Exception ex) { Logger.Debug($"Voice snapshot docs failed: {ex.Message}", "Voice"); }
        }

        var mcp = new List<string>();
        try
        {
            foreach (var s in Config.Mcp.OutgoingServers)
                if (s.Enabled) mcp.Add(s.Name);
        }
        catch { /* конфиг MCP не должен ронять снапшот */ }

        return new VoiceMeetingSnapshot(
            MeetingId: meetingId ?? memId?.ToString(),
            MeetingTitle: title,
            ActiveScenarioName: Orchestrator?.Enabled == true ? Orchestrator?.ActiveScenario?.Name ?? "" : "",
            RecentTurns: turns,
            AttachedDocuments: docs,
            EnabledMcpServers: mcp,
            MainLlmBusy: (_overlay?.PendingRequests.Count ?? 0) > 0,
            ActiveBackgroundJobs: _voiceBrain?.ActiveJobCount ?? 0,
            ActiveDelegatedJobs: _voiceBrain?.ActiveJobs);
    }

    /// <summary>
    /// Последние N реплик ОСНОВНОГО чата текущей встречи в хронологии
    /// (BB-2.63). Источник — полный архив <see cref="_meetingContext"/>: он не
    /// урезается compaction'ом и изолирован по треду, поэтому Omni видит живой
    /// чат целиком, а не «пустой» обрезанный хвост. Фолбэк — хвост
    /// legacy-истории (архив пуст до первой реплики/после рестарта без журнала).
    /// Текущий живой тред — НЕ чтение сохранённых фактов: вызывается
    /// безусловно, ThreadFactReadEnabled сюда не применяется (BB-2.63
    /// decoupling; гейт остался только на memory_lookup).
    /// </summary>
    private List<ChatMessage> RecentMainChatTurns(int maxTurns)
    {
        // Служебные записи журнала (метки «[Voice]», зеркала «[Omni …]»,
        // записи цели «Цель:…»/«Goal:…») — НЕ реплики диалога: показывать их
        // Omni как «свежую историю» провоцирует повторное исполнение старых
        // целей/поручений (воскрешённая работа). Фильтр — общий с
        // VoiceRecentChatContext.
        List<ChatMessage> source;
        var archive = _meetingContext?.ArchiveSnapshot();
        if (archive is { Count: > 0 })
        {
            source = new List<ChatMessage>(archive.Count);
            foreach (var e in archive)
                source.Add(new ChatMessage(e.Role, e.Content ?? "", e.TimestampUnixMs));
        }
        else
        {
            lock (_historyLock)
                source = _conversationHistory.ToList();
        }
        return source
            .Where(m => !VoiceRecentChatContext.IsInternalRecord(m.Content ?? ""))
            .TakeLast(Math.Max(1, maxTurns))
            .ToList();
    }

    /// <summary>
    /// Делегированная задача голосового канала → обычный текстовый запрос к
    /// основной LLM (тот же RunManualAskAsync, что и чат): вопрос+ответ видны
    /// в оверлее и журнале, ответ возвращается для VoiceBrainBridge.
    /// </summary>
    public async Task<VoiceDelegationCompleted> ExecuteDelegatedTaskAsync(
        VoiceDelegationRequest request, CancellationToken ct)
    {
        // «LLM выкл» = чистый транскрибатор: делегированные задачи основной LLM
        // не отправляются вообще (ни запроса, ни контекста) — голосовая модель
        // получает понятную отказную квитанцию вместо мёртвого пузыря.
        if (Config.Ui.LlmDisabled)
        {
            return new VoiceDelegationCompleted(request.JobId, request.TaskPrompt, "", "",
                request.OutputMode, Success: false, Error: "llm_disabled");
        }

        // BB-079: метка в чате — чисто UI-пометка источника (короткий тег),
        // НЕ источник правды: LLM и журнал получают голый request.TaskPrompt,
        // origin/scope едут структурным gateContext.
        var question = $"[Voice] {request.TaskPrompt}";
        // Длинная делегация вяжется к треду входа: Bound* (журнал/встреча/
        // сфера) и gateContext держат снапшот исходного треда на всю задачу —
        // смена открытого треда в полёте не утаскивает thread_rename,
        // scoped-поиск и запись ответа на чужой тред. AsyncLocal живёт на
        // этом async-потоке и течёт внутрь RunManualAskAsync и tool-вызовов.
        using var owner = SafeBindDelegatedTurn();
        if (owner == null || request.MeetingKey != owner.Meeting?.ToString())
            return new VoiceDelegationCompleted(request.JobId, request.TaskPrompt, "", "",
                request.OutputMode, Success: false, Error: "originating_thread_unavailable");
        QaPair? pair = null;
        await Dispatcher.InvokeAsync(() =>
        {
            if (owner.Viewed && !ct.IsCancellationRequested)
                pair = _overlay?.AddSendingItem(question, 0, DateTime.Now, null, null, 0);
        });
        if (pair == null)
        {
            return new VoiceDelegationCompleted(request.JobId, request.TaskPrompt, "", "",
                request.OutputMode, Success: false, Error: ct.IsCancellationRequested ? "cancelled" : "overlay_unavailable");
        }
        AppendJournalWithMemory("user", question, source: "omni");

        // Ответ после смены треда уходит в исходный журнал через
        // AppendOwnedResult (пузырь в невидимом треде не маркируется) —
        // текст приходит tuple'ом; без него делегация получила бы фальшивый
        // no_answer при успешно записанном ответе.
        string? askAnswer = null, askError = null;
        try
        {
            // BB-079: дочерний вызов единого gate — Origin=Delegation с
            // ParentActor=Voice и CallId вызвавшего tool-call; scope =
            // пересечение scope вызывающего (если делегация вложенная) и
            // маппинга декларативного request.Scope. Политика — общий
            // _toolPolicyProvider внутри TryMcpChatAnswerAsync.
            var delegationScope = (request.ToolScope ?? BuddyToolScope.Full)
                .Intersect(VoiceScopeMapper.Map(request.Scope));
            var gateContext = BuildBuddyGateContext(
                new BuddyToolOrigin(
                    BuddyToolActor.Delegation,
                    ParentActor: BuddyToolActor.Voice,
                    JobId: request.JobId,
                    CallId: request.OriginCallId),
                delegationScope, request.TurnState);
            (askAnswer, askError) = await RunManualAskAsync(pair, request.TaskPrompt, isScreen: false, isManual: true,
                    gateContext: gateContext, externalCt: ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new VoiceDelegationCompleted(request.JobId, request.TaskPrompt, "", "",
                request.OutputMode, Success: false, Error: ex.Message);
        }

        var answered = pair.Status == QaStatus.Answered && !string.IsNullOrWhiteSpace(pair.FullAnswer);
        var full = answered ? pair.FullAnswer.Trim() : (askAnswer?.Trim() ?? "");
        answered = full.Length > 0;
        var brief = answered
            ? Voice.Tools.VoiceSpeechSanitizer.ToSpokenBrief(full, null, request.OutputMode)
            : "";
        return new VoiceDelegationCompleted(
            request.JobId, request.TaskPrompt, full, brief, request.OutputMode,
            Success: answered,
            Error: answered ? null : (string.IsNullOrWhiteSpace(pair.FullAnswer)
                ? askError ?? "no_answer" : pair.FullAnswer));
    }

    /// <summary>Привязка делегированной задачи; без журнала задача не запускается.</summary>
    private OwnedTurn? SafeBindDelegatedTurn()
    {
        try { return BindOwnerTurn(); }
        catch (Exception ex)
        {
            Logger.Warn($"delegated turn bind failed: {ex.Message}", "Voice");
            return null;
        }
    }

    // ── IVoiceMainGoalHost: статус/отмена цели основного чата ─────────
    // Жизненным циклом цели владеет App.ThreadGoal (_goalStop/_goalTask,
    // InterruptOwnerGoalAsync); голосовой контракт только читает и просит
    // отмену. Text/steps цели хост сюда не выносит — честный статус
    // «бежит/нет», обогащение — за владельцем lifecycle.

    public Task<VoiceMainGoalStatus> GetMainGoalStatusAsync(CancellationToken ct)
        => Task.FromResult(new VoiceMainGoalStatus(Running: IsThreadGoalRunning));

    public async Task<bool> RequestMainGoalCancelAsync(CancellationToken ct)
    {
        if (!IsThreadGoalRunning) return false;
        await InterruptOwnerGoalAsync().ConfigureAwait(false);
        return true;
    }
}
