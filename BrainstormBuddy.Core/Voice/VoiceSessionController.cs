using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Config;
using BrainstormBuddy.Tools;
using BrainstormBuddy.Voice.Tools;
using BrainstormBuddy.Voice.Transport;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Voice;

/// <summary>
/// Единый координатор голосовой фулл-дуплекс сессии (Cloud Omni в Этапе 1, сменный транспорт в Этапе 2).
/// Связывает <see cref="IVoiceTransport"/>, <see cref="IVoiceAudioPipeline"/>, <see cref="IVoiceToolRegistry"/>,
/// <see cref="IVoiceBrainBridge"/>, <see cref="IVoiceStartupMemoryPackBuilder"/> и <see cref="TokenLedger"/>.
/// </summary>
public sealed class VoiceSessionController : IAsyncDisposable
{
    private readonly Func<VoiceConfig> _getConfig;
    private readonly Func<VoiceConfig, IVoiceTransport> _transportFactory;
    private readonly Func<VoiceConfig, IVoiceAudioPipeline> _audioPipelineFactory;
    private readonly IVoiceToolRegistry _toolRegistry;
    private readonly IVoiceBrainBridge _brainBridge;
    private readonly IVoiceStartupMemoryPackBuilder? _startupMemoryBuilder;
    private readonly TokenLedger _tokenLedger;
    private readonly LoggingService _logger;
    private readonly Func<string?>? _getCurrentMeetingKey;
    private readonly Func<long?>? _getCurrentMemoryMeetingId;
    private readonly Func<long, TimeSpan, CancellationToken, Task<VoiceStartupMeetingEntry?>>? _awaitPendingSummaryAsync;
    private readonly Func<string?>? _sessionReferenceContext;
    // BB-079: capability-блок инструментов в системные инструкции (строит host
    // через BuddyCapabilityPromptBuilder — контроллеру хватает провайдера строки).
    private readonly Func<string?>? _capabilityPromptProvider;
    private readonly Func<string>? _corePromptProvider;
    private readonly Func<string?>? _toolsPromptAddendumProvider;
    // BB-079: живой доступ к пользовательским голосовым командам (Enabled-only).
    private readonly Func<IReadOnlyList<BuddyVoiceCommand>?>? _getVoiceCommands;
    // BB-079: единая approval-карточка для AskEach вызовов голосового канала.
    private readonly BuddyApprovalHandler? _approvalHandler;
    private readonly BuddyFileConsentHandler? _fileConsentHandler;
    private readonly Func<(long? Id, string? Policy, string? Workspace, Func<bool>? IsCurrent)>? _activeSpacePolicy;
    private volatile BuddyToolTurnState _toolTurn = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    // BB-083: провайдер capability-блока с УЧЁТОМ фактически объявленных
    // деклараций (после лимита шлюза). При наличии имеет приоритет над
    // _capabilityPromptProvider — тот остаётся legacy-совместимым путём.
    private readonly Func<IReadOnlyList<VoiceToolDeclaration>, string?>? _declaredCapabilityPromptProvider;
    // BB-083: свежие реплики ОСНОВНОГО чата (user/assistant) — стартовый блок
    // «recent chat» в системных инструкциях, чтобы Omni не открывался «в вакууме».
    private readonly Func<IReadOnlyList<ChatMessage>?>? _getRecentChatTurns;
    // Атомарность «старт в полёте? → отмена session CTS»: под общим замком
    // CancelPendingSession не может доставить отмену уже ПОСЛЕ завершения
    // handshake (токен к тому моменту питает receive-loop транспорта), а
    // StartAsync детектирует отмену, упавшую точно на границу (см. ниже).
    private readonly object _startCancelLock = new();
    private readonly object _visualLock = new(); // сериализация compute→assign→raise визуального состояния
    private readonly object _echoLock = new();
    private readonly Queue<(string NormalizedText, DateTime Utc)> _recentVoiceTurns = new();
    private readonly ConcurrentDictionary<string, byte> _completedTurnIds = new(StringComparer.Ordinal);
    /// <summary>Недавние финалы транскриптов БЕЗ TurnId (нормализованный текст).
    /// Текстовый ключ нельзя дедуплицировать на всю сессию — легальный повтор
    /// реплики («да») отбросился бы. Гасим только повтор, приехавший в коротком
    /// окне: двойная эмиссия TranscriptCompleted за одну реплику идёт
    /// подряд/асинхронно сразу, а живой повтор требует нового произнесения
    /// и эндпойнта — заметно больше секунды. Замок — общий _echoLock.</summary>
    private readonly Queue<(string DedupKey, DateTime Utc)> _recentTextCompletions = new();
    private static readonly TimeSpan TextCompletionDedupWindow = TimeSpan.FromSeconds(1.5);

    private TransportEventBinding? _transportBinding;
    private AudioEventBinding? _audioBinding;
    private IVoiceTransport? _transport;
    private IVoiceAudioPipeline? _audioPipeline;
    private CancellationTokenSource? _sessionCts;
    // Попытка старта в полёте (session CTS создан, transport.StartAsync ещё не
    // вернулся): только в этом окне ранняя отмена CTS рвёт зависший handshake.
    // После возврата StartAsync токен питает receive-loop транспорта — его
    // отмена на живой сессии абортит сокет раньше проводного session.close
    // (GPT-Live биллингуется посекундно), поэтому живой контур гасит только
    // transport.StopAsync, а CTS отменяется уже после него в StopCoreAsync.
    private int _startInFlight;
    private int _backgroundToolActive;
    private int _disposed;
    private int _sentExternalContextChars;
    private VoiceVisualState _lastVisualState = VoiceVisualState.Idle;
    private volatile bool _micMuted;
    /// <summary>Пайплайн стартовал (audio.Start() успешно) — захват может идти.</summary>
    private volatile bool _audioRunning;
    /// <summary>Последнее состояние, эмитнутое через AudioCaptureActiveChanged.</summary>
    /// <summary>Число tool-calls в полёте (модель вызвала инструмент, результат
    /// ещё не отправлен в транспорт) — ComputeVisualState → ToolActive.</summary>
    private int _activeToolCalls;
    /// <summary>Имя последнего вызванного инструмента для статус-пилюли.</summary>
    private string? _activeToolName;
    private volatile bool _captureActive;
    /// <summary>Замок пары (_audioRunning, _micMuted) → _captureActive: MicMuted-toggle
    /// с UI-потока и Stop()/Start() с контура сессии гонятся — без общего замка
    /// переход «active» мог уехать после финального «inactive», оставив у
    /// дедупликатора основного контура вечно открытый интервал захвата (мик-чанки
    /// гасли бы без живой сессии — потеря речи навсегда).</summary>
    private readonly object _captureGateSync = new();
    private VoiceInputListenMode _listenMode = VoiceInputListenMode.MicOnly;

    // ── Транскрипт сессии и авто-reconnect ────────────────────────────────
    /// <summary>Журнальный трансктрипт текущего голосового режима в памяти:
    /// реплики диалога + краткие результаты инструментов. Живёт через любые
    /// переподключения (авто и ручной «Переподключить» — последний это
    /// StartAsync без StopAsync); очищается только на явном StopAsync/Dispose —
    /// «до явного завершения голосового режима» по контракту зоны.</summary>
    private readonly VoiceSessionTranscript _transcript = new();
    /// <summary>CTS запущенного авто-reconnect цикла (null — цикла нет).</summary>
    private CancellationTokenSource? _autoReconnectCts;
    /// <summary>Бегущий авто-reconnect таск — дедуп второго цикла.</summary>
    private Task? _autoReconnectTask;
    /// <summary>Номер текущей/последней попытки авто-reconnect (0 — цикл не идёт).
    /// Читается ComputeVisualState → Reconnecting, сбрасывается при выходе цикла.</summary>
    private int _autoReconnectAttempt;
    /// <summary>Краткая причина, вызвавшая авто-reconnect (для статуса/логов).</summary>
    private string? _autoReconnectReason;
    /// <summary>Максимум авто-попыток подряд на один разрыв.</summary>
    internal static int AutoReconnectMaxAttempts = 5;
    /// <summary>Backoff между попытками: индекс = попытка-1; последний элемент
    /// повторяется для хвоста (спек 0.5/1/2/4/8 — 4 паузы между 5 попытками).</summary>
    internal static readonly TimeSpan[] AutoReconnectBackoff =
    {
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
    };


    // Исходящий аудио-тракт сессии: capture-колбэки НЕ шлют в транспорт напрямую
    // (fire-and-forget на каждый кадр давал неограниченную пачку конкурирующих
    // SendAudioFrameAsync — при подтормаживании сокета сотни ожидающих тасков и
    // потерю порядка кадров). Вместо этого кадры льются в _pendingAudio, а один
    // pump-таск сливает их в транспорт FIFO-сегментами; при отставании сокета
    // сегменты копятся, а не плодят таски — backpressure без потери до лимита.
    private const int AudioSendChunkBytes = 48000;        // 1 с PCM16@24kHz — один WS-кадр за итерацию
    private const int AudioPendingMaxBytes = 240000;      // 5 с — лимит протухшего входа при мёртвом сокете
    private readonly object _audioSendLock = new();
    // Сегментная FIFO: у каждого сегмента СВОЯ метка источника — плоский буфер
    // с «последней подписью» метил смешанный чанк mic+loopback одним источником
    // (собеседник уезжал в транспорт как речь пользователя и наоборот).
    private readonly LinkedList<PendingAudioSegment> _pendingAudio = new();
    private long _pendingAudioBytes;
    private IVoiceTransport? _pendingAudioTransport;      // владелец накопленных байт: чужой сессии не отдаём
    private int _pendingAudioRate;
    private bool _audioSendPumpRunning;
    // Базис «played текущего ответа»: CurrentResponsePlayedMs пайплайна растёт
    // от последнего клира/дрейна буфера, а серверный truncate ждёт мс ТЕКУЩЕГО
    // response/item. Фиксируем накопленное на момент ПЕРВОГО чанка нового
    // response (или item): played_reported = current − baseline. Регресс:
    // накопление через ответы давало played=26..75с на коротких ответах.
    private volatile string? _outputResponseKey;
    private int _playedBaselineMs;

    // PCM writes and caption metadata must observe the same playback-buffer epoch.
    private readonly object _particleCaptionSync = new();
    private VoiceParticleTimeline? _particleCaptions;

    /// <summary>Атомарная единица очереди: байты ровно одного capture-кадра и
    /// его источник. Сегмент никогда не смешивает источники — метка всегда точна.</summary>
    private readonly struct PendingAudioSegment
    {
        public readonly byte[] Bytes;
        public readonly VoiceAudioSource Source;

        public PendingAudioSegment(byte[] bytes, VoiceAudioSource source)
        {
            Bytes = bytes;
            Source = source;
        }
    }

    public VoiceSessionController(
        Func<VoiceConfig> getConfig,
        Func<VoiceConfig, IVoiceTransport> transportFactory,
        Func<VoiceConfig, IVoiceAudioPipeline> audioPipelineFactory,
        IVoiceToolRegistry toolRegistry,
        IVoiceBrainBridge brainBridge,
        TokenLedger tokenLedger,
        LoggingService logger,
        IVoiceStartupMemoryPackBuilder? startupMemoryBuilder = null,
        Func<string?>? getCurrentMeetingKey = null,
        Func<long?>? getCurrentMemoryMeetingId = null,
        Func<long, TimeSpan, CancellationToken, Task<VoiceStartupMeetingEntry?>>? awaitPendingSummaryAsync = null,
        Func<string?>? sessionReferenceContext = null,
        Func<string?>? capabilityPromptProvider = null,
        Func<IReadOnlyList<BuddyVoiceCommand>?>? getVoiceCommands = null,
        BuddyApprovalHandler? approvalHandler = null,
        Func<IReadOnlyList<VoiceToolDeclaration>, string?>? declaredCapabilityPromptProvider = null,
        Func<IReadOnlyList<ChatMessage>?>? getRecentChatTurns = null,
        BuddyFileConsentHandler? fileConsentHandler = null, Func<(long? Id, string? Policy, string? Workspace, Func<bool>? IsCurrent)>? activeSpacePolicy = null,
        Func<string>? corePromptProvider = null, Func<string?>? toolsPromptAddendumProvider = null)
    {
        _getConfig = getConfig ?? throw new ArgumentNullException(nameof(getConfig));
        _transportFactory = transportFactory ?? throw new ArgumentNullException(nameof(transportFactory));
        _audioPipelineFactory = audioPipelineFactory ?? throw new ArgumentNullException(nameof(audioPipelineFactory));
        _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
        _brainBridge = brainBridge ?? throw new ArgumentNullException(nameof(brainBridge));
        _tokenLedger = tokenLedger ?? throw new ArgumentNullException(nameof(tokenLedger));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _startupMemoryBuilder = startupMemoryBuilder;
        _getCurrentMeetingKey = getCurrentMeetingKey;
        _getCurrentMemoryMeetingId = getCurrentMemoryMeetingId;
        _awaitPendingSummaryAsync = awaitPendingSummaryAsync;
        _sessionReferenceContext = sessionReferenceContext;
        _capabilityPromptProvider = capabilityPromptProvider;
        _corePromptProvider = corePromptProvider;
        _toolsPromptAddendumProvider = toolsPromptAddendumProvider;
        _getVoiceCommands = getVoiceCommands;
        _approvalHandler = approvalHandler;
        _fileConsentHandler = fileConsentHandler;
        _activeSpacePolicy = activeSpacePolicy;
        _declaredCapabilityPromptProvider = declaredCapabilityPromptProvider;
        _getRecentChatTurns = getRecentChatTurns;

        var initialCfg = _getConfig();
        _listenMode = ParseListenMode(initialCfg.ListenMode);

        _brainBridge.ActiveJobCountChanged += OnBrainActiveJobCountChanged;
    }

    public bool IsActive => _transport is { State: not VoiceTransportState.Disconnected and not VoiceTransportState.Faulted };

    public VoiceTransportState TransportState => _transport?.State ?? VoiceTransportState.Disconnected;

    /// <summary>Живой транспорт отдаёт финальные реплики юзера сам
    /// (input transcription / локальный STT каскада). false → основной
    /// mic-STT контур зеркалит слова юзера транскриптом (иначе гейт
    /// подавления ронял бы их в никуда — дефект 2.48.0 на AIMLAPI).</summary>
    public bool EmitsInputTranscription => _transport?.EmitsInputTranscription ?? false;

    public VoiceVisualState VisualState => ComputeVisualState();

    public bool MicMuted
    {
        get => _audioPipeline?.MicMuted ?? _micMuted;
        set
        {
            _micMuted = value;
            if (_audioPipeline != null)
                _audioPipeline.MicMuted = value;
            if (value)
            {
                // Уже стоящие в очереди mic-сегменты не имеют права уйти в
                // realtime-сессию: mute обязан «обрезать хвост» сразу, иначе до
                // 5 с записанной до нажатия речи доехали бы до серверного VAD.
                lock (_audioSendLock)
                {
                    for (var node = _pendingAudio.First; node != null;)
                    {
                        var next = node.Next;
                        if (node.Value.Source == VoiceAudioSource.Microphone)
                        {
                            _pendingAudioBytes -= node.Value.Bytes.Length;
                            _pendingAudio.Remove(node);
                        }
                        node = next;
                    }
                }
            }
            // Заглушённый микрофон сессия не слышит: дедуп основного контура
            // должен закрыть интервал захвата (иначе речь юзера пропадает и из
            // главного STT, и из сессии — потеря навсегда). И наоборот.
            UpdateCaptureActive();
            RefreshVisualState();
        }
    }

    public VoiceInputListenMode ListenMode
    {
        get => _audioPipeline?.ListenMode ?? _listenMode;
        set
        {
            _listenMode = value;
            var cfg = _getConfig();
            cfg.ListenMode = FormatListenMode(value);
            if (_audioPipeline != null)
                _audioPipeline.ListenMode = value;
            ListenModeChanged?.Invoke(value);
        }
    }

    public float CurrentInputLevel => _audioPipeline?.CurrentInputLevel ?? 0f;

    public float CurrentOutputLevel => _audioPipeline?.CurrentOutputLevel ?? 0f;
    public long? BufferedOutputBytes => Volatile.Read(ref _audioPipeline)?.BufferedOutputBytes;

    /// <summary>Read the caption at the current playback position. There is no UI event per PCM chunk.</summary>
    public VoiceParticleCue? CurrentParticleCaption()
    {
        lock (_particleCaptionSync)
        {
            if (_particleCaptions == null || _audioPipeline is not { } audio
                || _transport?.State is null or VoiceTransportState.Disconnected or VoiceTransportState.Faulted)
                return null;
            return _particleCaptions.Current(audio.OutputPlaybackClock, Environment.TickCount64);
        }
    }

    public bool CanSetParticleCaptionStyle
    {
        get
        {
            lock (_particleCaptionSync) return LiveParticleCaptions() != null;
        }
    }

    /// <summary>Updates this session's caption appearance without advancing its playback timeline.</summary>
    public bool TrySetParticleCaptionStyle(VoiceParticleStyle style, CancellationToken ct)
    {
        lock (_particleCaptionSync)
        {
            ct.ThrowIfCancellationRequested();
            if (LiveParticleCaptions() is not { } captions) return false;
            captions.Style = style;
            return true;
        }
    }

    private VoiceParticleTimeline? LiveParticleCaptions() =>
        _audioPipeline != null && _sessionCts is { IsCancellationRequested: false } && IsActive
            ? _particleCaptions : null;

    public bool IsMainLlmWorking => _brainBridge.ActiveJobCount > 0 || Volatile.Read(ref _backgroundToolActive) != 0;

    public VoiceStartupMemoryPack? LastStartupMemoryPack { get; private set; }

    public string LastDiagnosticMessage { get; private set; } = "";

    public double? LastBargeInLatencyMs { get; private set; }
    /// <summary>Имя инструмента, чей вызов сейчас в полёте (ToolActive-визуал
    /// окна: «Использую инструмент …»). null — ни один tool-call не выполняется.</summary>
    public string? ActiveToolName =>
        Volatile.Read(ref _activeToolCalls) > 0 ? _activeToolName : null;


    public event Action<VoiceVisualState>? VisualStateChanged;
    public event Action<VoiceTransportState>? TransportStateChanged;
    public event Action<VoiceInputListenMode>? ListenModeChanged;
    public event Action<VoiceTranscriptEvent>? LiveSubtitleUpdated;
    public event Action<VoiceTranscriptEvent>? TurnCompleted;
    public event Action<VoiceDiagnosticEvent>? DiagnosticReceived;
    public event Action<double>? BargeInObserved;
    public event Action? UsageUpdated;

    /// <summary>Детерминированная голосовая команда останова («Выключись»):
    /// поднимается на ФИНАЛЬНОЙ user-реплике без всякого LLM-хода — хост
    /// останавливает сессию и закрывает окно Omni. Сам контроллер стоп не
    /// исполняет: StopAsync обязан идти общим lifecycle-гейтом хоста.</summary>
    public event Action? SessionStopRequested;
    /// <summary>Прогресс авто-восстановления соединения: (попытка, макс. попыток);
    /// (0, 0) — цикл завершился (успех или исчерпание, смотреть TransportState).</summary>
    public event Action<int, int>? ReconnectProgressChanged;

    /// <summary>Граница работы голосового аудио-захвата (микрофон/loopback сессии):
    /// true — после успешного audio.Start() нового контура, false — после Stop()
    /// разбираемого пайплайна (даже если старт не дошёл до audio.Start()).
    /// Таймстемп — Environment.TickCount64. Нужен дедупликатору основного
    /// STT-контура (<see cref="Audio.VoiceSessionIngestionGate"/>): mic-чанки,
    /// захваченные внутри этого интервала, — дубли зеркаленной в сессию речи.
    /// Закрывается и при потере микрофонного захвата (<see cref="IVoiceAudioPipeline.MicCaptureActive"/>):
    /// умерший захват не несёт речи в сессию, и гасить её в основном контуре нельзя.</summary>
    public event Action<bool, long>? AudioCaptureActiveChanged;


    public static VoiceInputListenMode ParseListenMode(string? raw) =>
        string.Equals(raw, "mic_and_loopback", StringComparison.OrdinalIgnoreCase)
            ? VoiceInputListenMode.MicAndMeetingAudio
            : VoiceInputListenMode.MicOnly;

    public static string FormatListenMode(VoiceInputListenMode mode) =>
        mode == VoiceInputListenMode.MicAndMeetingAudio ? "mic_and_loopback" : "mic_only";

    public static VoiceProtocolKind ParseProtocolKind(string? raw)
    {
        if (string.Equals(raw, "openai-realtime", StringComparison.OrdinalIgnoreCase))
            return VoiceProtocolKind.OpenAiRealtime;
        if (string.Equals(raw, "gemini-live", StringComparison.OrdinalIgnoreCase))
            return VoiceProtocolKind.GeminiLive;
        if (string.Equals(raw, "grok-realtime", StringComparison.OrdinalIgnoreCase))
            return VoiceProtocolKind.GrokRealtime;
        if (string.Equals(raw, "gpt-live", StringComparison.OrdinalIgnoreCase))
            return VoiceProtocolKind.GptLive;
        return VoiceProtocolKind.Auto;
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        // Внешний (ручной) старт снимает крутящийся авто-reconnect: явное
        // действие пользователя важнее фонового цикла, поверх него не стартуем.
        CancelAutoReconnect();
        return StartInternalAsync(ct);
    }

    /// <summary>Старт сессионного контура без снятия авто-reconnect — вызывается
    /// из самого цикла восстановления и из публичного <see cref="StartAsync"/>.</summary>
    private async Task StartInternalAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Повторная проверка после гейта: DisposeAsync мог полностью
            // пройти, пока мы стояли в WaitAsync (гейт больше не Dispose'ится,
            // WaitAsync пост-диспоуза не падает) — без этого throw старт
            // поднял бы транспорт и микрофон на мёртвом контроллере.
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            // Идемпотентная разборка предыдущей сессии: IsActive ложно для
            // Faulted-транспорта и при упавшем старте, а их ресурсы (session CTS,
            // аренда STT, события, аудио-пайплайн) обязаны умереть до нового
            // контура — иначе старый consumer живёт рядом со свежим.
            if (_sessionCts != null || _transport != null || _audioPipeline != null)
                await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);

            var cfg = _getConfig();
            var captionsEnabled = UsesParticleCaptions(cfg);
            lock (_particleCaptionSync)
                _particleCaptions = captionsEnabled ? new() : null;
            _listenMode = ParseListenMode(cfg.ListenMode);
            _completedTurnIds.Clear();
            _toolTurn = new();
            lock (_echoLock) _recentTextCompletions.Clear();
            Volatile.Write(ref _sentExternalContextChars, 0);
            Volatile.Write(ref _backgroundToolActive, 0);
            Volatile.Write(ref _activeToolCalls, 0);
            _activeToolName = null;

            var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _sessionCts = sessionCts;
            Volatile.Write(ref _startInFlight, 1);

            var declaredTools = _toolRegistry.GetDeclarations();
            if (!captionsEnabled)
                declaredTools = declaredTools.Where(t => t.Name != VoiceSetCaptionStyleTool.FunctionName).ToArray();
            // BB-083: capability-блок и блок свежего чата строятся по ФАКТИЧЕСКОМУ
            // набору деклараций (после лимита шлюза для этого endpoint'а) — иначе
            // промпт обещал инструменты, которых модель физически не видела.
            var effectiveTools = EffectiveToolsFor(declaredTools, cfg);
            _logger.Info($"Omni particle display: mode={cfg.ParticleMode}, voice_show_words offered={effectiveTools.Any(t => t.Name == "voice_show_words")}", "Voice");
            _logger.Info($"Omni caption styling offered={effectiveTools.Any(t => t.Name == VoiceSetCaptionStyleTool.FunctionName)}", "Voice");
            var systemInstructions = BuildSessionSystemInstructions(cfg, effectiveTools, out var startupPack);
            LastStartupMemoryPack = startupPack;

            var transport = _transportFactory(cfg);
            _transport = transport;
            var transportBinding = new TransportEventBinding(this, transport);
            _transportBinding = transportBinding;
            transportBinding.Attach();
            // BB-079: транспорты со своим LLM-контуром (LocalCascade) гасят
            // финальную user-реплику-команду ДО истории/LLM: gate = тот же
            // match, что и в OnTranscriptCompleted (dispatch стартует там —
            // событие TranscriptCompleted эмитится до consult'а гейта).
            if (transport is IVoiceFinalUserTurnGate finalTurnGate)
                finalTurnGate.FinalUserTurnInterceptor = IsSwallowedCommandPhrase;


            var audio = _audioPipelineFactory(cfg);
            audio.MicMuted = _micMuted;
            audio.ListenMode = _listenMode;
            _audioPipeline = audio;
            var audioBinding = new AudioEventBinding(this, audio);
            _audioBinding = audioBinding;
            audioBinding.Attach();

            RefreshVisualState();

            var startOptions = new VoiceSessionStartOptions(
                TransportMode: string.IsNullOrWhiteSpace(cfg.TransportMode) ? "cloud-omni" : cfg.TransportMode,
                Protocol: ParseProtocolKind(cfg.Protocol),
                BaseUrl: cfg.BaseUrl ?? "",
                ApiKey: cfg.VoiceApiKey ?? "",
                Model: cfg.Model,
                VoiceName: cfg.VoiceName,
                SystemInstructions: systemInstructions,
                ContextBudgetTokens: cfg.ContextBudgetTokens,
                Tools: declaredTools,
                InputSampleRateHz: 24000);

            _logger.Info(
                $"VoiceSessionController.StartAsync: mode={startOptions.TransportMode} protocol={startOptions.Protocol} model={startOptions.Model} voice={startOptions.VoiceName} listen={_listenMode} startupMemTokens={startupPack?.EstimatedTokens ?? 0}",
                "Voice");

            try
            {
                await transport.StartAsync(startOptions, sessionCts.Token).ConfigureAwait(false);
                // Попытка старта завершилась — с этого момента токен принадлежит
                // живой сессии, и ранняя отмена (RequestSessionCancellation/
                // StopAsync/Dispose) её не трогает: закрытие идёт штатно через
                // transport.StopAsync (см. комментарий у _startInFlight).
                // Флаг снимается под _startCancelLock: атомарно с Cancel() в
                // CancelPendingSession. Без замка стоп-интент, пришедший точно
                // на завершение handshake (после возврата StartAsync, до записи
                // флага — либо уже доехавший до Cancel() после проверки),
                // отменял session-токен ЖИВОГО контура: receive-loop умирал до
                // проводного session.close, а сессия «взрывалась» спустя
                // миллисекунды после успешного старта.
                lock (_startCancelLock)
                {
                    Volatile.Write(ref _startInFlight, 0);
                    // Отмена, прошедшая под замком до нашего флага (окно между
                    // возвратом transport.StartAsync и этой точкой): сессия
                    // логически уже «остановлена» — разбираем штатной веткой
                    // отмены, чтобы transport.StopAsync успел проводной close.
                    // Поверх: любой гоночный поздний Cancel() (после записи
                    // флага CancelPendingSession — no-op, а до неё он ждал
                    // замок и отменил уже поданный токен) тоже ловится.
                    if (sessionCts.IsCancellationRequested)
                        throw new OperationCanceledException(sessionCts.Token);
                }
                // Транспорт вправе завершиться без броска в Faulted (напр. local:
                // нет STT-модели) — дёргать audio.Start под мёртвую сессию не нужно.
                if (transport.State == VoiceTransportState.Faulted)
                {
                    // Сессионный CTS отменяем сразу: иначе до следующего Start/Stop
                    // он жил неотменённым, и поздние guard'ы (PushExternalTurnContext,
                    // фон-таски) считали полуфейловую сессию живой.
                    try { sessionCts.Cancel(); } catch { /* ниже всё равно разборка */ }
                    _logger.Warn(
                        "VoiceSessionController.StartAsync: transport faulted — tearing down the partial session contour",
                        "Voice");
                    // Faulted-транспорт сохраняем ради диагностики (TransportState,
                    // VisualState=Error), но живой контур разбираем уже сейчас —
                    // та же разборка идёт и при фатале ЖИВОЙ сессии
                    // (TearDownSessionContourAfterFault): без неё аудио-пайплайн
                    // с подписками и session CTS были бы зомби, не видимым состоянием.
                    TearDownSessionContourAfterFault();
                    return;
                }
                audio.Start();
                // Захват реально пошёл: граница «сессия слышит» для дедупа
                // основного mic-канала (см. AudioCaptureActiveChanged).
                // Под mute пайплайн молчит — интервал не открываем.
                UpdateCaptureActive(running: true);
                RefreshVisualState();

                if (startupPack?.PendingSummaryMeetingId is long pendingId && _awaitPendingSummaryAsync != null)
                {
                    _ = RefreshPendingStartupSummaryOnceAsync(pendingId, transport, sessionCts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // Штатная отмена: stop-интент/Dispose отменил session CTS, пока
                // transport.StartAsync держал гейт на handshake. Это не фейл —
                // без Warn и без Error-диагностики/баннера. Контур разбираем
                // так же, как при ошибке: полуподнятый транспорт/аудио/CTS
                // иначе остались бы зомби рядом с новой сессией.
                _logger.Debug("VoiceSessionController.StartAsync canceled by stop intent", "Voice");
                try { await StopCoreAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception cleanupEx) { _logger.Debug($"Start cleanup: {cleanupEx.Message}", "Voice"); }
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warn($"VoiceSessionController.StartAsync failed: {ex.Message}", "Voice");
                EmitDiagnostic(new VoiceDiagnosticEvent(
                    VoiceDiagnosticSeverity.Error,
                    "start",
                    ex.Message));
                // Полная разборка: транспорт может остаться живым (Faulted/
                // Connecting с поднятым сокетом и receive-loop), _sessionCts —
                // не отменённым. Без этого старый consumer течёт в новую сессию,
                // а IsActive застревает на Connecting. Ошибка разборки не
                // подменяет исходную причину старта.
                try { await StopCoreAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception cleanupEx) { _logger.Debug($"Start cleanup: {cleanupEx.Message}", "Voice"); }
                throw;
            }
        }
        finally
        {
            // На любом выходе (ошибка фабрик/инструкций до try, реброс из catch)
            // попытка больше не летит — стоп-интент не должен по сталому флагу
            // отменять CTS уже живой следующей сессии.
            Volatile.Write(ref _startInFlight, 0);
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        // Явное завершение голосового режима: авто-reconnect теряет смысл —
        // цикл снимается ДО гейта, чтобы его взведённая попытка не висела на
        // WaitAsync, пока мы разбираем контур (её StartInternalAsync выйдет
        // отменой на гейте — linked-CTS уже отменён).
        CancelAutoReconnect();

        // Отмена ДО гейта — только пока летит StartAsync: гейт занят его
        // transport.StartAsync на всё время handshake, и без раннего сигнала
        // stop ждал бы сетевой таймаут зависшего сокета. На ЖИВОЙ сессии
        // CancelPendingSession — no-op (_startInFlight=0): преждевременная
        // отмена session CTS абортит WebSocket до проводного session.close.
        // Живую сессию гасит StopCoreAsync → transport.StopAsync под гейтом.
        CancelPendingSession();

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
            // Конец голосового режима = конец «жизни» транскрипта: следующий
            // запуск начинает чистый разговор (ручной «Переподключить» сюда не
            // ходит — он делает StartAsync поверх faulted-контура, и история
            // переживает такой рестарт по контракту).
            _transcript.Clear();
        }
    }

    public Task ToggleSessionAsync(CancellationToken ct = default) =>
        IsActive ? StopAsync(ct) : StartAsync(ct);

    /// <summary>
    /// «Новый чат» главного окна: Omni не должен помнить прежний разговор.
    /// Стирает сессионный транскрипт (resume-контекст для реконнектов) и
    /// дедуп-состояние, а если сессия жива — перезапускает контур, чтобы
    /// провайдер стартовал БЕЗ resume-блока и накопленного бокового контекста.
    /// Идёт под общим lifecycle-гейтом, как StopAsync/StartAsync.
    /// </summary>
    public async Task ResetConversationContextAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        // Цикл авто-reconnect и летящий handshake теряют смысл: их успешный
        // финал восстановил бы именно СТАРЫЙ разговор. Ранняя отмена не
        // трогает живой сессии — её гасит StopCoreAsync под гейтом ниже.
        CancelAutoReconnect();
        CancelPendingSession();

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        // Ливнесс снимаем под гейтом, рестарт — СНАРУЖИ через StartAsync:
        // StartInternalAsync сам берёт _lifecycleGate (нон-реентрантный
        // семафор) — вызов из-под удержанного гейта = дедлок. Транскрипт уже
        // стёрт, поэтому даже гоночный старт между Release и нашим StartAsync
        // соберёт пустой resume-блок — это и есть контракт сброса.
        bool wasLive;
        try
        {
            ClearConversationContext();
            wasLive = _transport != null || _audioPipeline != null || _sessionCts != null;
        }
        finally
        {
            _lifecycleGate.Release();
        }

        if (wasLive)
        {
            _logger.Info(
                "VoiceSessionController: conversation reset — restarting live session with clean context",
                "Voice");
            await StartAsync(ct).ConfigureAwait(false);
        }
        else
        {
            _logger.Info("VoiceSessionController: conversation reset (session idle)", "Voice");
        }
    }

    /// <summary>Накопитель расхода текущего разговора Omni (токены/секунды →
    /// строка счётчика окна). Сбрасывается «Новым чатом» — НЕ на reconnect.</summary>
    private readonly VoiceUsageAccumulator _conversationUsage = new();

    /// <summary>Накопленный расход текущего разговора для счётчика в окне.</summary>
    public VoiceUsageTotals ConversationUsageTotals => _conversationUsage.Snapshot();

    /// <summary>Мгновенный сброс разговорной памяти Omni без переподключения:
    /// последующие reconnect'ы этой же сессии уже не увидят старый транскрипт.
    /// Вызывается владельцем до enqueue рестарта (чтобы гоночный старт не
    /// успел собрать resume-блок) и внутри ResetConversationContextAsync —
    /// стирается только память для следующего подключения.</summary>
    public void ClearConversationContext()
    {
        _transcript.Clear();
        _completedTurnIds.Clear();
        _conversationUsage.Reset();
        _recentVoiceTurns.Clear();
        _recentTextCompletions.Clear();
        Volatile.Write(ref _sentExternalContextChars, 0);
        // «Новый чат» обнуляет строку расхода в окне Omni.
        UsageUpdated?.Invoke();
    }


    /// <summary>
    /// Неблокирующая отмена летящего StartAsync без гейта: только сигналит
    /// session CTS, чтобы прерванный handshake не ждал сетевой таймаут. Это НЕ
    /// teardown — контур разбирает StopCoreAsync под гейтом в уже выстроенном
    /// StopAsync/DisposeAsync. На живой сессии — намеренный no-op: тот же CTS
    /// питает receive-loop транспорта, и его ранняя отмена абортит сокет до
    /// проводного session.close. Безопасно звать в любой момент и повторно.
    /// </summary>
    public void RequestSessionCancellation() => CancelPendingSession();

    public bool ToggleMicMute()
    {
        MicMuted = !MicMuted;
        return MicMuted;
    }

    /// <summary>
    /// Ручной Interrupt от кнопки VoiceWindow: та же ветка, что и Barge-In —
    /// мгновенная тишина локального вывода + InterruptOutputAsync на сервер.
    /// clearLatency=0: мерить нечего, это не детект.
    /// </summary>
    public void RequestInterrupt() => OnAudioBargeInTriggered(_audioPipeline, 0);

    /// <summary>
    /// Неблокирующая досылка внешней реплики из текстового чата OverlayWindow в активную голосовую сессию
    /// (с защитой от эха собственных голосовых реплик и с соблюдением скользящего бюджета контекста).
    /// </summary>
    public async Task PushExternalTurnContextAsync(string roleLabel, string text, CancellationToken ct = default)
    {
        if (!IsActive || string.IsNullOrWhiteSpace(text)) return;
        if (WasOriginatedByVoice(text)) return;

        var transport = _transport;
        var sessionCts = _sessionCts;
        if (transport == null || sessionCts == null || sessionCts.IsCancellationRequested) return;

        var cfg = _getConfig();
        var maxExternalChars = Math.Max(600, cfg.ContextBudgetTokens * 2);
        var trimmed = text.Trim();
        if (trimmed.Length > 450)
            trimmed = trimmed[..450] + "…";

        var used = Interlocked.Add(ref _sentExternalContextChars, trimmed.Length);
        if (used > maxExternalChars)
        {
            _logger.Debug($"VoiceSessionController: external context skipped (sliding budget {used}>{maxExternalChars} chars)", "Voice");
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionCts.Token);
        try
        {
            // Перепроверка ПОСЛЕ создания linked-token: за время между guard'ами
            // сессия могла смениться — тогда досылка на захваченный (уже
            // диспоузнутый) транспорт дропается, а не падает/не висит на нём.
            if (!ReferenceEquals(_transport, transport) || sessionCts.IsCancellationRequested) return;
            await transport.SendTextContextAsync($"[Чат встречи — {roleLabel}]: {trimmed}", linked.Token).ConfigureAwait(false);
            // Досланная чат-реплика — часть того же разговора: журналируем под
            // меткой спикера, чтобы resume-блок после реконнекта видел её.
            _transcript.RecordExternalTurn(MapExternalRoleLabel(roleLabel), trimmed);
        }
        catch (OperationCanceledException)
        {
            // Сессия закрылась/перезапустилась пока шла досылка — штатно.
        }
        catch (Exception ex)
        {
            _logger.Debug($"VoiceSessionController.PushExternalTurnContextAsync failed: {ex.Message}", "Voice");
        }
    }

    /// <summary>Проверка, была ли реплика только что порождена самим голосовым каналом (защита от дублей).</summary>
    public bool WasOriginatedByVoice(string? text)
    {
        var norm = NormalizeForDedup(text);
        if (norm.Length == 0) return false;
        var cutoff = DateTime.UtcNow.AddSeconds(-20);
        lock (_echoLock)
        {
            while (_recentVoiceTurns.Count > 0 && _recentVoiceTurns.Peek().Utc < cutoff)
                _recentVoiceTurns.Dequeue();

            foreach (var item in _recentVoiceTurns)
            {
                if (string.Equals(item.NormalizedText, norm, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    private void RememberVoiceTurn(string text)
    {
        var norm = NormalizeForDedup(text);
        if (norm.Length == 0) return;
        lock (_echoLock)
        {
            while (_recentVoiceTurns.Count >= 32)
                _recentVoiceTurns.Dequeue();
            _recentVoiceTurns.Enqueue((norm, DateTime.UtcNow));
        }
    }

    private static string NormalizeForDedup(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        var prevSpace = false;
        foreach (var ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevSpace = false;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Безопасный потолок длины итоговой systemInstruction голосовой сессии.
    /// Шлюз Gemini Live / AIMLAPI отклоняет handshake при > 16384 символах
    /// (body.setup.systemInstruction.parts[0].text) — держим запас ниже порога.
    /// </summary>
    internal const int MaxSessionSystemInstructionsChars = 14_500;

    private static bool UsesParticleCaptions(VoiceConfig cfg) =>
        string.Equals(cfg.ParticleMode?.Trim(), "symbols", StringComparison.OrdinalIgnoreCase);

    /// <summary>Сборка системных инструкций сессии. <paramref name="declaredTools"/> —
    /// ФАКТИЧЕСКИ объявленные модели декларации (после лимита шлюза): capability-блок
    /// строится строго по ним, недекларированный хвост маршрутизируется в delegate.</summary>
    internal string BuildSessionSystemInstructions(
        VoiceConfig cfg, IReadOnlyList<VoiceToolDeclaration>? declaredTools, out VoiceStartupMemoryPack? pack)
    {
        pack = null;
        var basePrompt = cfg.ResolveEffectiveSystemInstructions();
        var baseLen = basePrompt.Length;
        var resumeLen = 0;
        if (basePrompt.Length > MaxSessionSystemInstructionsChars)
        {
            _logger.Info(
                $"VoiceSessionController: base system instructions truncated {basePrompt.Length} → {MaxSessionSystemInstructionsChars} chars",
                "Voice");
            basePrompt = SafeTruncate(basePrompt, MaxSessionSystemInstructionsChars);
        }
        var particleRules = "";
        if (declaredTools?.Any(t => t.Name == "voice_show_words") == true)
        {
            var cue = UsesParticleCaptions(cfg)
                ? "Озвученная речь отображается автоматически. Не вызывай инструмент для дублирования речи."
                : string.Equals(cfg.ParticleMode?.Trim(), "mixed", StringComparison.OrdinalIgnoreCase)
                    ? "Можешь показать короткую визуальную подсказку."
                    : "Показывай текст из частиц только по просьбе пользователя.";
            particleRules = "\nДля отдельной визуальной фразы вызови voice_show_words сам. Не делегируй показ. " + cue +
                " Передай фразу в text. Для однотонного текста задай color. Для style=gradient укажи color и color2." +
                " Для движения цвета выбери style=flow или style=rainbow. Для новогодних искр выбери effect=new_year.";
        }
        if (declaredTools?.Any(t => t.Name == VoiceSetCaptionStyleTool.FunctionName) == true)
        {
            particleRules += $"\nЧтобы изменить вид автоматических субтитров, вызови {VoiceSetCaptionStyleTool.FunctionName} сам. " +
                "По возможности выбери стиль до начала речи. Не передавай текст. " +
                "Стиль действует до следующего изменения или конца сессии. Не повторяй вызов для каждого фрагмента.";
        }
        var prompt = particleRules.Length == 0 ? basePrompt
            : SafeTruncate(basePrompt, MaxSessionSystemInstructionsChars - particleRules.Length) + particleRules;
        if (declaredTools?.Any(t => t.Name == "memory_lookup") == true && cfg.DelegationMode != "custom")
        {
            const string direct = "\nДля короткой проверки сохранённого факта используй memory_lookup напрямую. Делегируй глубокий анализ, а не каждое чтение.";
            if (prompt.Length + direct.Length <= MaxSessionSystemInstructionsChars) prompt += direct;
        }

        // Идентичность Buddy + проактивность инструментов + дословность записей
        // памяти — для ВСЕХ режимов делегирования, включая custom (это свойства
        // приложения, а не текст пресета). Встраивается на сборке, не в дефолты
        // VoiceConfig — иначе сохранённые инструкции стали бы «кастомными» и
        // заморозились бы на старой редакции. Высокий приоритет: раньше
        // capability/reference; их бюджетные окна считаются уже с учётом блока.
        var identLen = 0;
        var ident = _corePromptProvider?.Invoke() ?? BuiltinPrompts.CoreSystemPromptDefault;
        if (prompt.Length + ident.Length + 2 <= MaxSessionSystemInstructionsChars)
        {
            prompt += "\n\n" + ident;
            identLen = ident.Length;
        }

        // Резервируем место под стартовую память, если она включена, чтобы
        // capability/reference-блоки не съели весь бюджет без остатка.
        var reserveForMemory = cfg.LoadStartupMemory && _startupMemoryBuilder != null ? 2_400 : 0;
        // Резерв и под resume-блок переподключения: без него большой
        // base-prompt + capability + reference съедали весь бюджет, на
        // авто-reconnect история разговора не помещалась вовсе и новая
        // сессия вставала «без памяти» — жалоба владельца «ни о чём не
        // помнит после нескольких минут». Резерв считаем от фактической
        // истории (когда транскрипт пуст — ничего не теряем).
        var reserveForResume = _transcript.TurnCount > 0 ? 900 : 0;
        var capLen = 0;
        var refLen = 0;
        var memLen = 0;

        // BB-079: capability-блок единого каталога инструментов — приоритетнее
        // справочного контекста (модель обязана знать свои политики/инструменты).
        if (_capabilityPromptProvider != null)
        {
            try
            {
                var capabilities = (_declaredCapabilityPromptProvider != null && declaredTools != null
                        ? _declaredCapabilityPromptProvider(declaredTools)
                        : _capabilityPromptProvider?.Invoke())?.Trim();
                if (!string.IsNullOrWhiteSpace(capabilities))
                {
                    var avail = MaxSessionSystemInstructionsChars - reserveForMemory - reserveForResume - prompt.Length - 2;
                    if (avail >= 200)
                    {
                        if (capabilities.Length > avail)
                        {
                            _logger.Info(
                                $"VoiceSessionController: capability block truncated {capabilities.Length} → {avail} chars",
                                "Voice");
                            capabilities = SafeTruncate(capabilities, avail);
                        }
                        prompt += "\n\n" + capabilities;
                        capLen = capabilities.Length;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Debug($"VoiceSessionController: capability prompt skipped: {ex.Message}", "Voice");
            }
        }

        if (capLen > 0 && _toolsPromptAddendumProvider?.Invoke()?.Trim() is { Length: > 0 } addendum)
        {
            var available = MaxSessionSystemInstructionsChars - reserveForMemory - reserveForResume - prompt.Length - 2;
            if (available > 0) prompt += "\n\n" + SafeTruncate(addendum, available);
        }

        // Справочный блок хоста (сценарий/активный промпт основного раздела
        // «Промпты») — строго дополнение к голосовой системной инструкции
        // на старте сессии, сам VoiceConfig он не перезаписывает.
        if (_sessionReferenceContext != null)
        {
            try
            {
                var reference = _sessionReferenceContext()?.Trim();
                if (!string.IsNullOrWhiteSpace(reference))
                {
                    var avail = MaxSessionSystemInstructionsChars - reserveForMemory - reserveForResume - prompt.Length - 2;
                    if (avail >= 120)
                    {
                        if (reference.Length > avail)
                        {
                            _logger.Info(
                                $"VoiceSessionController: reference context truncated {reference.Length} → {avail} chars",
                                "Voice");
                            reference = SafeTruncate(reference, avail);
                        }
                        prompt += "\n\n" + reference;
                        refLen = reference.Length;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Debug($"VoiceSessionController: reference context skipped: {ex.Message}", "Voice");
            }
        }
        // История текущего голосового режима при переподключении: свежие
        // реплики + пометка «не здоровайся заново». Жертвуем резервом памяти —
        // живой контекст разговора важнее холодных фактов о прошлых встречах;
        // резерв памяти при этом честно сохраняется (история врезается ПОСЛЕ
        // него в бюджете).
        var resume = _transcript.BuildResumeBlock(
            MaxSessionSystemInstructionsChars - reserveForMemory - prompt.Length - 2);
        if (resume != null)
        {
            prompt += "\n\n" + resume;
            resumeLen = resume.Length;
        }

        // BB-083: свежие реплики ОСНОВНОГО чата — голосовой транскрипт их не
        // содержит, и после открытия Omni вопрос «что видела основная модель»
        // упирался в «пустой разговор в вакууме». Ставим после resume-блока,
        // до стартовой памяти: живой чат важнее холодных фактов.
        var chatLen = 0;
        if (_getRecentChatTurns != null)
        {
            try
            {
                var chatBlock = VoiceRecentChatContext.Build(
                    _getRecentChatTurns(),
                    MaxSessionSystemInstructionsChars - reserveForMemory - prompt.Length - 2);
                if (!string.IsNullOrWhiteSpace(chatBlock))
                {
                    prompt += "\n\n" + chatBlock;
                    chatLen = chatBlock.Length;
                }
            }
            catch (Exception ex)
            {
                _logger.Debug($"VoiceSessionController: recent chat context skipped: {ex.Message}", "Voice");
            }
        }

        if (cfg.LoadStartupMemory && _startupMemoryBuilder != null)
        {
            try
            {
                var currentMemId = _getCurrentMemoryMeetingId?.Invoke();
                pack = _startupMemoryBuilder.Build(currentMemId);
                if (pack != null && !string.IsNullOrWhiteSpace(pack.FormattedContextBlock))
                {
                    // Оставляем минимум половину бюджета под живой диалог, но не
                    // пробиваем потолок MaxSessionSystemInstructionsChars.
                    var budgetByTokens = Math.Max(800, cfg.ContextBudgetTokens * 2);
                    var remaining = MaxSessionSystemInstructionsChars - prompt.Length - 2;
                    var maxMemoryChars = Math.Min(budgetByTokens, remaining);
                    if (maxMemoryChars >= 120)
                    {
                        var block = pack.FormattedContextBlock.Trim();
                        if (block.Length > maxMemoryChars)
                        {
                            _logger.Info(
                                $"VoiceSessionController: startup memory truncated {block.Length} → {maxMemoryChars} chars",
                                "Voice");
                            block = SafeTruncate(block, maxMemoryChars);
                        }
                        prompt = $"{prompt}\n\n{block}";
                        memLen = block.Length;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warn($"VoiceSessionController: failed to build startup memory pack: {ex.Message}", "Voice");
            }
        }

        _logger.Debug(
            $"VoiceSessionController: systemInstructions built total={prompt.Length} (base={baseLen}, ident={identLen}, cap={capLen}, ref={refLen}, resume={resumeLen}, chat={chatLen}, mem={memLen})",
            "Voice");
        return prompt;
    }

    /// <summary>
    /// Декларации, которые модель реально увидит при этом конфиге: лимит шлюза
    /// применяется только к облачным omni-транспортам (local-cascade ведёт свой
    /// локальный LLM и должен видеть полный каталог). Используется ТОЛЬКО для
    /// capability-блока — на провод уходит полный список, транспорт режет сам.
    /// </summary>
    private static IReadOnlyList<VoiceToolDeclaration> EffectiveToolsFor(
        IReadOnlyList<VoiceToolDeclaration> declarations, VoiceConfig cfg)
    {
        var mode = (cfg.TransportMode ?? "").Trim();
        if (mode.Equals("local-cascade", StringComparison.OrdinalIgnoreCase))
            return declarations;
        // GPT-Live has no named tool declarations on its wire.
        if (VoiceProtocolResolver.Resolve(cfg.Protocol, cfg.Model, cfg.BaseUrl) == VoiceProtocolKind.GptLive)
            return Array.Empty<VoiceToolDeclaration>();
        return VoiceToolPriority.Prioritized(declarations, VoiceToolPriority.GatewayDeclarationLimit(cfg.BaseUrl));
    }

    /// <summary>Безопасная обрезка строки с суффиксом «…» без разрыва UTF-16 суррогатной пары.</summary>
    internal static string SafeTruncate(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || maxChars <= 0) return "";
        if (text.Length <= maxChars) return text;
        if (maxChars == 1) return "…";
        var cut = maxChars - 1;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return text[..cut].TrimEnd() + "…";
    }


    private async Task RefreshPendingStartupSummaryOnceAsync(
        long pendingMeetingId,
        IVoiceTransport transport,
        CancellationToken sessionCt)
    {
        try
        {
            var entry = await _awaitPendingSummaryAsync!(pendingMeetingId, TimeSpan.FromSeconds(8), sessionCt).ConfigureAwait(false);
            if (entry == null || string.IsNullOrWhiteSpace(entry.Summary) || sessionCt.IsCancellationRequested)
                return;

            if (!ReferenceEquals(_transport, transport) || !IsActive)
                return;

            var update =
                $"[Дополнение стартовой памяти — итог только что завершённой встречи «{entry.Title}» ({entry.StartedUtc:yyyy-MM-dd HH:mm})]:\n{entry.Summary}";
            await transport.SendTextContextAsync(update, sessionCt).ConfigureAwait(false);
            _logger.Info($"VoiceSessionController: pending meeting #{pendingMeetingId} summary pushed to active Omni context", "Voice");
        }
        catch (OperationCanceledException)
        {
            // Сессия штатно закрыта.
        }
        catch (Exception ex)
        {
            _logger.Debug($"VoiceSessionController: pending summary refresh skipped: {ex.Message}", "Voice");
        }
    }

    /// <summary>
    /// Отмена session CTS без гейта — только «добить» летящий StartAsync
    /// (_startInFlight=1); сам контур разбирает StopCoreAsync под гейтом.
    /// Живую сессию трогать нельзя: отмена доезжает до linked-токена
    /// receive-loop и абортит WebSocket до проводного session.close —
    /// штатное закрытие (биллинг GPT-Live посекундно) делает только
    /// transport.StopAsync. Проверка флага и Cancel() идут под
    /// _startCancelLock: иначе отмена могла доехать уже ПОСЛЕ завершения
    /// handshake (граница «попытка вернулась, флаг ещё не снят» или
    /// вытеснение между проверкой и Cancel()). Поздний Cancel, доехавший
    /// под замком на границе, детектируется проверкой IsCancellationRequested
    /// в StartAsync. Безопасно звать повторно: Cancel идемпотентен, гонка
    /// с dispose CTS ловится.
    /// </summary>
    private void CancelPendingSession()
    {
        lock (_startCancelLock)
        {
            if (Volatile.Read(ref _startInFlight) == 0) return;
            try { _sessionCts?.Cancel(); }
            catch (ObjectDisposedException) { /* CTS уже разобран StopCore */ }
        }
    }

    private async Task StopCoreAsync(CancellationToken ct)
    {
        var sessionCts = Interlocked.Exchange(ref _sessionCts, null);
        lock (_particleCaptionSync) _particleCaptions = null;
        // Отмену sessionCts НЕ делаем здесь: токен связан с receive-loop
        // транспорта, и ранняя отмена абортит сокет раньше проводного close —
        // живой сеанс обязан умереть в transport.StopAsync ниже.
        var audio = Interlocked.Exchange(ref _audioPipeline, null);
        var audioBinding = Interlocked.Exchange(ref _audioBinding, null);
        if (audio != null)
        {
            // Kill-флаг до stop: поздний кадр микрофона старого пайплайна
            // не уходит в новый транспорт, barge-in старой сессии гасится.
            audioBinding?.Detach();
            try { audio.Stop(); } catch (Exception ex) { _logger.Debug($"Audio stop: {ex.Message}", "Voice"); }
            // Граница «сессия больше не слышит» — закрывает интервал захвата
            // у дедупликатора основного контура (см. AudioCaptureActiveChanged).
            UpdateCaptureActive(running: false);
            try { audio.Dispose(); } catch { /* ignore */ }
        }
        else
        {
            audioBinding?.Detach();
        }

        var transport = Interlocked.Exchange(ref _transport, null);
        var transportBinding = Interlocked.Exchange(ref _transportBinding, null);
        if (transport != null)
        {
            // Kill + отписка: уже летящие колбеки старого транспорта гаснут по Live,
            // а не дописывают аудио/субтитры в следующую сессию (гонка остановки).
            transportBinding?.Detach();
            try { await transport.StopAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) { _logger.Debug($"Transport stop: {ex.Message}", "Voice"); }
            try { await transport.DisposeAsync().ConfigureAwait(false); }
            catch { /* ignore */ }
        }
        else
        {
            transportBinding?.Detach();
        }

        // Недосланный вход умершего контура стираем сразу: ждать первого кадра
        // следующей сессии (owner-guard в enqueue) значило бы держать мусор,
        // а отдать его новому транспорту guard всё равно не даст.
        lock (_audioSendLock)
        {
            _pendingAudio.Clear();
            _pendingAudioBytes = 0;
            _pendingAudioTransport = null;
        }

        // Базис played умирает вместе с контуром: следующая сессия отсчитывает
        // ответы от нуля (pipeline тоже пересоздаётся/клирится).
        _outputResponseKey = null;
        _playedBaselineMs = 0;

        // Теперь можно отменять session CTS: transport.StopAsync уже сделал
        // штатный close (session.close/WS-close при открытом сокете). Отмена
        // добивает фон-таски сессии (досылка контекста, deferred tool-call
        // результаты, ожидание итога встречи) и взведённые guard'ы.
        if (sessionCts != null)
        {
            try { sessionCts.Cancel(); } catch { /* ignore */ }
        }

        // Делегированные задачи основной LLM живут только внутри сессии: без
        // отмены их поздний результат гарантированно теряется — старый
        // sessionCts уже отменён и SubmitAsyncFollowUp его молча отбрасывает.
        // CancelAll отдаёт им ct → пузырь в оверлее помечается «отменено»,
        // счётчик фоновой работы гаснет по факту.
        try { _brainBridge.CancelAll(); }
        catch (Exception ex) { _logger.Debug($"Brain bridge cancel: {ex.Message}", "Voice"); }

        sessionCts?.Dispose();
        Volatile.Write(ref _backgroundToolActive, 0);
        Volatile.Write(ref _activeToolCalls, 0);
        _activeToolName = null;
        RefreshVisualState();
    }

    /// <summary>
    /// Приписка событий транспорта, живущая ровно вместе с его инстансом.
    /// Live гаснет ПРИ обмене _transport — колбек, снявший подписку до teardown
    /// старого транспорта, отбрасывается немедленно и не может дописать аудио
    /// в свежую сессию (устраняет «радио»/перекрёстный вывод после смены модели).
    /// </summary>
    private sealed class TransportEventBinding
    {
        private readonly VoiceSessionController _owner;
        private readonly IVoiceTransport _transport;
        private volatile bool _live = true;

        public TransportEventBinding(VoiceSessionController owner, IVoiceTransport transport)
        {
            _owner = owner;
            _transport = transport;
        }

        public void Attach()
        {
            _transport.StateChanged += OnStateChanged;
            _transport.AudioOutputReceived += OnAudioOutput;
            _transport.TranscriptDelta += OnTranscriptDelta;
            _transport.TranscriptCompleted += OnTranscriptCompleted;
            if (_transport is IVoiceCaptionBoundaries captions) captions.CaptionBoundary += OnCaptionBoundary;
            _transport.ToolCallRequested += OnToolCall;
            _transport.UsageReported += OnUsage;
            _transport.DiagnosticReceived += OnDiagnostic;
            _transport.RemoteInterrupted += OnRemoteInterrupted;
        }

        public void Detach()
        {
            _live = false;
            _transport.StateChanged -= OnStateChanged;
            _transport.AudioOutputReceived -= OnAudioOutput;
            _transport.TranscriptDelta -= OnTranscriptDelta;
            _transport.TranscriptCompleted -= OnTranscriptCompleted;
            if (_transport is IVoiceCaptionBoundaries captions) captions.CaptionBoundary -= OnCaptionBoundary;
            _transport.ToolCallRequested -= OnToolCall;
            _transport.UsageReported -= OnUsage;
            _transport.DiagnosticReceived -= OnDiagnostic;
            _transport.RemoteInterrupted -= OnRemoteInterrupted;
        }

        private void OnStateChanged(VoiceTransportState s) { if (_live) _owner.OnTransportStateChanged(_transport, s); }
        private void OnAudioOutput(VoiceAudioOutputChunk c) { if (_live) _owner.OnAudioOutputReceived(_transport, c); }
        private void OnTranscriptDelta(VoiceTranscriptEvent e) { if (_live) _owner.OnTranscriptDelta(_transport, e); }
        private void OnTranscriptCompleted(VoiceTranscriptEvent e) { if (_live) _owner.OnTranscriptCompleted(_transport, e); }
        private void OnCaptionBoundary(VoiceCaptionBoundary e) { if (_live) _owner.OnCaptionBoundary(_transport, e); }
        private void OnToolCall(VoiceToolCallRequest r) { if (_live) _owner.OnToolCallRequested(_transport, r); }
        private void OnUsage(VoiceUsageReport r) { if (_live) _owner.OnUsageReported(_transport, r); }
        private void OnDiagnostic(VoiceDiagnosticEvent e) { if (_live) _owner.OnDiagnosticReceived(_transport, e); }
        private void OnRemoteInterrupted() { if (_live) _owner.OnRemoteInterrupted(_transport); }
    }

    /// <summary>
    /// То же для аудио-пайплайна: умерший вход не должен докармливать
    /// следующий транспорт кадрами микрофона после горячей смены.
    /// </summary>
    private sealed class AudioEventBinding
    {
        private readonly VoiceSessionController _owner;
        private readonly IVoiceAudioPipeline _pipeline;
        private volatile bool _live = true;

        public AudioEventBinding(VoiceSessionController owner, IVoiceAudioPipeline pipeline)
        {
            _owner = owner;
            _pipeline = pipeline;
        }

        public void Attach()
        {
            _pipeline.InputFrameReady += OnInputFrame;
            _pipeline.BargeInTriggered += OnBargeIn;
            _pipeline.MicCaptureActiveChanged += OnMicCaptureActiveChanged;
        }

        public void Detach()
        {
            _live = false;
            _pipeline.InputFrameReady -= OnInputFrame;
            _pipeline.BargeInTriggered -= OnBargeIn;
            _pipeline.MicCaptureActiveChanged -= OnMicCaptureActiveChanged;
        }

        private void OnInputFrame(ReadOnlyMemory<byte> frame, int rate, VoiceAudioSource src)
        { if (_live) _owner.OnAudioInputFrameReady(_pipeline, frame, rate, src); }

        private void OnBargeIn(double ms) { if (_live) _owner.OnAudioBargeInTriggered(_pipeline, ms); }

        private void OnMicCaptureActiveChanged()
        { if (_live) _owner.OnAudioMicCaptureActiveChanged(_pipeline); }
    }

    private void OnAudioInputFrameReady(IVoiceAudioPipeline pipeline, ReadOnlyMemory<byte> pcm16Mono, int sampleRate, VoiceAudioSource source)
    {
        // Колбек старого пайплайна (Detach ещё не добежал по его потоку) не должен
        // докармливать транспорт СЛЕДУЮЩЕЙ сессии кадрами микрофона — иначе
        // после restart/смены TTS в модель уходит речь из чужого контура.
        if (!ReferenceEquals(_audioPipeline, pipeline)) return;
        var transport = _transport;
        var sessionCts = _sessionCts;
        if (transport == null || sessionCts == null || sessionCts.IsCancellationRequested) return;
        if (transport.State is VoiceTransportState.Disconnected or VoiceTransportState.Connecting or VoiceTransportState.Faulted)
            return;
        if (pcm16Mono.IsEmpty) return;
        // Mute на send-path: захват (AudioCaptureEngine/WASAPI) может ещё
        // везти уже записанные кадры, а серверный VAD не должен получить
        // ни байта микрофона, пока флаг стоит. MicMuted внутри читает
        // volatile-поле пайплайна — безопасно с capture-потока.
        if (source == VoiceAudioSource.Microphone && MicMuted) return;


        lock (_audioSendLock)
        {
            // Перепроверка сессии ПОД замком: между guard'ами выше и этой
            // точкой мог пройти полный Stop→Start — тогда захваченные
            // transport/sessionCts чужие. Без recheck'а owner-mismatch ниже
            // стёр бы очередь НОВОГО транспорта и назначил владельцем
            // мёртвый, а .Token уже разобранного CTS кинул бы ODE под замком
            // на взведённом _audioSendPumpRunning — pump больше никогда не
            // стартовал бы, и вход сессии молча копился до cap'а. CTS
            // разбирается строго после exchange _sessionCts (StopCoreAsync и
            // faulted-ветка StartAsync), поэтому совпавший snapshot гарантирует
            // живой токен ниже.
            if (!ReferenceEquals(_transport, transport)
                || !ReferenceEquals(_sessionCts, sessionCts)
                || sessionCts.IsCancellationRequested)
                return;

            // Накопленное принадлежит прошлому транспорту/формату: отдать его в
            // новый — то же «радио», что guard выше отсекает для кадров.
            if (!ReferenceEquals(_pendingAudioTransport, transport) || _pendingAudioRate != sampleRate)
            {
                _pendingAudio.Clear();
                _pendingAudioBytes = 0;
                _pendingAudioTransport = transport;
                _pendingAudioRate = sampleRate;
            }
            _pendingAudio.AddLast(new PendingAudioSegment(pcm16Mono.ToArray(), source));
            _pendingAudioBytes += pcm16Mono.Length;

            if (_pendingAudioBytes > AudioPendingMaxBytes)
            {
                // Сокет отстал больше лимита: держим СВЕЖИЙ хвост — серверный VAD
                // актуален последней речи, а отыгрыш протухших секунд путал бы
                // фазы turn-taking. Старые сегменты уходят целиком; если перерос
                // один сегмент, срезаем его протухшую голову на границе сэмпла —
                // свежие байты источника не теряем.
                var keep = AudioPendingMaxBytes / 2;
                while (_pendingAudioBytes > keep && _pendingAudio.First != null)
                {
                    var head = _pendingAudio.First;
                    var excess = _pendingAudioBytes - keep;
                    if (head.Value.Bytes.Length <= excess)
                    {
                        _pendingAudioBytes -= head.Value.Bytes.Length;
                        _pendingAudio.RemoveFirst();
                    }
                    else
                    {
                        var seg = head.Value;
                        var cut = (int)((excess / 2) * 2); // чётная граница PCM16
                        head.Value = new PendingAudioSegment(seg.Bytes[cut..], seg.Source);
                        _pendingAudioBytes -= cut;
                        break;
                    }
                }
                _logger.Warn($"VoiceSessionController: audio send backlog exceeded {AudioPendingMaxBytes} B — dropped stale head", "Voice");
            }

            if (!_audioSendPumpRunning)
            {
                _audioSendPumpRunning = true;
                _ = AudioSendPumpAsync(transport, sessionCts.Token);
            }
        }
    }

    /// Единственный потребитель исходящего входа: забирает сегменты строго
    /// с головы FIFO (один сегмент = один SendAudioFrameAsync со своей точной
    /// меткой источника; сегмент крупнее <see cref="AudioSendChunkBytes"/> идёт
    /// серией порций — метка остаётся верной, т.к. источник у частей общий),
    /// пока не осушит очередь или сессия/транспорт не сменится. Инварианты:
    /// в полёте не более одного SendAudioFrameAsync, порядок байт строго как
    /// в capture-колбэках, отмена — по session-токену. Транспорт сам фильтрует
    /// состояние сокета (closed ws → drop кадра с Warning), тут лишь уважаем
    /// отмену.
    /// </summary>
    private async Task AudioSendPumpAsync(IVoiceTransport transport, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                byte[] chunk;
                int rate;
                VoiceAudioSource src;
                lock (_audioSendLock)
                {
                    var head = _pendingAudio.First;
                    if (head == null
                        || !ReferenceEquals(_pendingAudioTransport, transport))
                    {
                        // Флаг НЕ сбрасываем здесь: он остаётся нашим до finally,
                        // где под тем же замком решается судьба очереди. Ранний
                        // false открывал зазор — capture мог стартовать новый
                        // pump между этой строкой и finally, а наш finally
                        // сбрасывал бы владение уже чужого pump'а: третий кадр
                        // поднимал ВТОРОЙ конкурирующий pump, и параллельные
                        // SendAudioFrameAsync ломали FIFO-порядок.
                        return;
                    }
                    // Зазор «кадр встал в очередь → юзер нажал mute → pump
                    // дочитал до него»: mic-сегменты под стоящим флагом
                    // молча сгорают (loopback при этом не блокируется —
                    // просто пропускаем узел). Setter на mute делает тот же
                    // purge сразу, это страховка на гонку по границе.
                    if (head.Value.Source == VoiceAudioSource.Microphone && MicMuted)
                    {
                        _pendingAudioBytes -= head.Value.Bytes.Length;
                        _pendingAudio.RemoveFirst();
                        continue;
                    }
                    var seg = head.Value;
                    if (seg.Bytes.Length <= AudioSendChunkBytes)
                    {
                        // Частый путь: сегмент уходит целиком, без копирования.
                        chunk = seg.Bytes;
                        _pendingAudio.RemoveFirst();
                        _pendingAudioBytes -= seg.Bytes.Length;
                    }
                    else
                    {
                        // Переросший кадр: голова разрезается на границе сэмплов,
                        // остаток остаётся первым — порядок байт не меняется.
                        var take = (AudioSendChunkBytes / 2) * 2; // чётная граница PCM16
                        chunk = seg.Bytes[..take];
                        head.Value = new PendingAudioSegment(seg.Bytes[take..], seg.Source);
                        _pendingAudioBytes -= take;
                    }
                    rate = _pendingAudioRate;
                    src = seg.Source;
                }
                ct.ThrowIfCancellationRequested();
                await transport.SendAudioFrameAsync(chunk, rate, src, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Штатная остановка сессии; сегменты в _pendingAudio уже стёрты
            // StopCoreAsync либо умрут со сменой владельца на первом кадре
            // следующей сессии (см. enqueue).
        }
        catch (Exception ex)
        {
            _logger.Debug($"VoiceSessionController.AudioSendPump failed: {ex.Message}", "Voice");
        }
        finally
        {
            lock (_audioSendLock)
            {
                _audioSendPumpRunning = false;
                // Кадры могли долиться в промежуток между последней проверкой и
                // этой строкой (в т.ч. при отмене/ошибке): перезапускаем pump
                // под ТЕКУЩИЙ транспорт, а не молча теряем их.
                var t = _transport;
                var c = _sessionCts;
                if (_pendingAudioBytes > 0 && t != null && c is { IsCancellationRequested: false }
                    && ReferenceEquals(_pendingAudioTransport, t))
                {
                    _audioSendPumpRunning = true;
                    _ = AudioSendPumpAsync(t, c.Token);
                }
            }
        }
    }

    private void OnAudioBargeInTriggered(IVoiceAudioPipeline? pipeline, double clearLatencyMs)
    {
        // Отписканный пайплайн прошлой сессии не вправе чистить буфер и
        // интерраптить транспорт следующей (гонка Detach/stop vs новый Start).
        if (!ReferenceEquals(_audioPipeline, pipeline)) return;
        // RequestInterrupt с pipeline=null тоже проходил бы проверку выше
        // (null==null) и писал бы фантомный barge-in в лог/метрики без
        // реального клира — а transport-интеррапт вне сессии не нужен.
        if (pipeline == null) return;
        var audio = pipeline;
        var playedMs = Math.Max(0, audio.CurrentResponsePlayedMs - _playedBaselineMs);
        // Клирим безусловно, а не по IsOutputPlaying: флаг живёт с задержкой до
        // тика метра (~15 мс) и ложится в false по пустому буферу — окно, где
        // Enqueue-чанк уже конвертируется в память, но ещё не committed.
        // ClearOutputImmediate бампает эпоху буфера и инвалидирует такие чанки;
        // условный клир пропускал бы их, и «убитый» ответ доигрывал хвостом.
        // На пустом буфере операция — no-op с замером ~0 мс.
        double extraMs;
        lock (_particleCaptionSync)
        {
            _particleCaptions?.Interrupt(Environment.TickCount64);
            extraMs = audio.ClearOutputImmediate();
        }
        if (clearLatencyMs <= 0) clearLatencyMs = extraMs;

        LastBargeInLatencyMs = clearLatencyMs;
        _logger.Info($"Voice Barge-In triggered: audio silenced in {clearLatencyMs:F1} ms (played={playedMs} ms)", "Voice");
        BargeInObserved?.Invoke(clearLatencyMs);
        RefreshVisualState();

        var transport = _transport;
        var sessionCts = _sessionCts;
        if (transport != null && sessionCts is { IsCancellationRequested: false })
        {
            _ = InterruptRemoteSafeAsync(transport, playedMs, sessionCts.Token);
        }
    }

    /// <summary>Пайплайн сообщил о потере/восстановлении микрофонного захвата
    /// (устройство умерло посреди сессии). Граница «сессия слышит» пересчитывается:
    /// без живого захвата дедуп основного mic-канала не вправе гасить речь юзера —
    /// иначе она потеряна и для сессии, и для основного контура.</summary>
    private void OnAudioMicCaptureActiveChanged(IVoiceAudioPipeline pipeline)
    {
        if (!ReferenceEquals(_audioPipeline, pipeline)) return;
        UpdateCaptureActive();
    }

    private async Task InterruptRemoteSafeAsync(IVoiceTransport transport, int? playedMs, CancellationToken ct)
    {
        try
        {
            await transport.InterruptOutputAsync("user_barge_in", playedMs, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.Debug($"VoiceSessionController.InterruptOutputAsync failed: {ex.Message}", "Voice");
        }
    }

    private void OnRemoteInterrupted(IVoiceTransport transport)
    {
        if (!ReferenceEquals(_transport, transport)) return;
        var audio = _audioPipeline;
        if (audio != null)
        {
            double ms;
            lock (_particleCaptionSync)
            {
                _particleCaptions?.Interrupt(Environment.TickCount64);
                ms = audio.ClearOutputImmediate();
            }
            _logger.Debug($"Voice remote interrupt cleared output buffer in {ms:F1} ms", "Voice");
        }
        RefreshVisualState();
    }

    private void OnAudioOutputReceived(IVoiceTransport transport, VoiceAudioOutputChunk chunk)
    {
        if (chunk.Pcm16Mono.IsEmpty || chunk.SpeechCancellation.IsCancellationRequested) return;
        // Ключевая граница от «радио»: чанк старого транспорта никогда не
        // попадает в буфер новой сессии. Пока _transport ещё старый,
        // _audioPipeline обязан быть старым или null (StopCore зануляет его
        // раньше; StartAsync присваивает транспорт до пайплайна) — старый чанк
        // либо дропается тут, либо пишется в уже остановленный старый буфер.
        if (!ReferenceEquals(_transport, transport)) return;
        // Первый чанк нового response/item — фиксируем накопленные played как
        // базис: barge-in должен отдавать мс ТЕКУЩЕГО ответа (см. _playedBaselineMs).
        var responseKey = chunk.ItemId ?? chunk.ResponseId;
        if (!string.Equals(responseKey, _outputResponseKey, StringComparison.Ordinal))
        {
            _outputResponseKey = responseKey;
            _playedBaselineMs = _audioPipeline?.CurrentResponsePlayedMs ?? 0;
        }
        lock (_particleCaptionSync)
        {
            if (!ReferenceEquals(_transport, transport) || _audioPipeline is not { } audio
                || chunk.SpeechCancellation.IsCancellationRequested) return;
            var before = _particleCaptions == null ? default : audio.OutputPlaybackClock;
            audio.EnqueueOutputPcm16(chunk.Pcm16Mono.Span, chunk.SampleRateHz);
            if (_particleCaptions is { } captions)
                captions.ObserveAudio(chunk, before, audio.OutputPlaybackClock, Environment.TickCount64);
        }
        RefreshVisualState();
    }

    private void OnTransportStateChanged(IVoiceTransport transport, VoiceTransportState state)
    {
        if (!ReferenceEquals(_transport, transport)) return;

        // Transient-разрыв живой сессии (обрыв сокета, upstream_error, серверный
        // abnormal close): авто-reconnect с backoff и статусом «переподключаюсь»
        // вместо красной плашки. Faulted/Disconnected НЕ прокидываем в UI и не
        // запускаем teardown — контур разберёт StartInternalAsync цикла
        // (StopCoreAsync в его голове). Пока летит transport.StartAsync
        // (startInFlight=1), разборкой занимается сам старт — цикл не нужен.
        if ((state == VoiceTransportState.Faulted || state == VoiceTransportState.Disconnected)
            && Volatile.Read(ref _startInFlight) == 0
            && Volatile.Read(ref _disposed) == 0
            && _sessionCts != null
            && ClassifyTransportDisconnect(transport) == VoiceDisconnectCategory.Transient
            && TryStartAutoReconnect(transport))
        {
            RefreshVisualState();
            return;
        }

        TransportStateChanged?.Invoke(state);
        RefreshVisualState();

        // Фатальный протокольный фейл ЖИВОЙ сессии (invalid_value и пр. — теперь
        // транспорт рвёт контур и держит терминальный Faulted): аудио-пайплайн,
        // его подписки и session CTS надо закрыть немедленно — иначе они живут
        // зомби до случайного Stop/перезапуска, а мик-захват продолжает
        // глушить основной STT через AudioCaptureActiveChanged.
        // StartInFlight: при фейле внутри transport.StartAsync разборку делает
        // его же ветка Faulted (она держит _lifecycleGate и знает sessionCts);
        // здесь — только зрелый контур.
        var faultedSessionCts = _sessionCts;
        if (state == VoiceTransportState.Faulted && Volatile.Read(ref _startInFlight) == 0
            && Volatile.Read(ref _disposed) == 0 && faultedSessionCts != null)
        {
            var faultedTransport = transport;
            _ = Task.Run(async () =>
            {
                try
                {
                    // Гейт сериализует с StopAsync/следующим StartAsync: обе
                    // стороны идемпотентны (Interlocked.Exchange), но без него
                    // параллельный Dispose пайплайна/CTS мог шуметь ObjectDisposed.
                    await _lifecycleGate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        // StartAsync may have won the gate and installed a fresh
                        // transport/CTS before this deferred teardown runs. Never
                        // dismantle that newer contour on behalf of the old fault.
                        if (!ReferenceEquals(_transport, faultedTransport)
                            || !ReferenceEquals(_sessionCts, faultedSessionCts))
                            return;
                        TearDownSessionContourAfterFault();
                    }
                    finally
                    {
                        _lifecycleGate.Release();
                    }
                }
                catch (Exception ex)
                {
                    _logger.Debug($"Fault teardown: {ex.Message}", "Voice");
                }
            });
        }
    }

    /// <summary>Идемпотентная разборка аудио+CTS контура мёртвой (Faulted)
    /// сессии: пайплайн с подписками, session CTS. Транспорт и его binding
    /// сохраняются — по ним отображаются TransportState/VisualState=Error
    /// и доводится graceful StopAsync. Все Exchange'и безопасны при гонке
    /// с StopCoreAsync/StartAsync.</summary>
    private void TearDownSessionContourAfterFault()
    {
        var faultAudioBinding = Interlocked.Exchange(ref _audioBinding, null);
        var faultAudio = Interlocked.Exchange(ref _audioPipeline, null);
        faultAudioBinding?.Detach();
        if (faultAudio != null)
        {
            try { faultAudio.Stop(); } catch (Exception ex) { _logger.Debug($"Audio stop: {ex.Message}", "Voice"); }
            // Граница «сессия больше не слышит» — подписчик дедупа основного
            // mic-канала обязан закрыть интервал захвата даже при мёртвой сессии.
            UpdateCaptureActive(running: false);
            try { faultAudio.Dispose(); } catch { /* ignore */ }
        }
        var cts = Interlocked.Exchange(ref _sessionCts, null);
        lock (_particleCaptionSync) _particleCaptions = null;
        // Отмена добивает фон-таски мёртвой сессии (досылка контекста, deferred
        // tool-call результаты, ожидание итога встречи) — transport уже сам
        // порвал receive-loop, отдельного проводного close ждать нечего.
        try { cts?.Cancel(); } catch { /* ignore */ }
        try { cts?.Dispose(); } catch { /* ignore */ }

        // Недосланный вход и делегированные задачи привязаны к мёртвому
        // контуру: гасим теми же шагами, что в StopCoreAsync — иначе их поздний
        // результат/кадр висит до следующего старта.
        lock (_audioSendLock)
        {
            _pendingAudio.Clear();
            _pendingAudioBytes = 0;
            _pendingAudioTransport = null;
        }
        try { _brainBridge.CancelAll(); }
        catch (Exception ex) { _logger.Debug($"Brain bridge cancel: {ex.Message}", "Voice"); }
        Volatile.Write(ref _backgroundToolActive, 0);

        // Завершённый контур догонит StopCore в верхнем guard'е следующего
        // StartAsync либо в StopAsync/DisposeAsync.
        RefreshVisualState();
    }

    private void OnCaptionBoundary(IVoiceTransport transport, VoiceCaptionBoundary boundary)
    {
        lock (_particleCaptionSync)
        {
            if (ReferenceEquals(_transport, transport) && _audioPipeline is { } audio)
                _particleCaptions?.ObserveBoundary(boundary, audio.OutputPlaybackClock, Environment.TickCount64);
        }
    }

    private void ObserveParticleTranscript(IVoiceTransport transport, VoiceTranscriptEvent evt, bool isFinal)
    {
        if (evt is not { Role: VoiceTurnRole.Assistant, AudioTranscript: not null }) return;
        lock (_particleCaptionSync)
        {
            if (ReferenceEquals(_transport, transport) && _audioPipeline is { } audio)
                _particleCaptions?.ObserveTranscript(evt, isFinal, audio.OutputPlaybackClock, Environment.TickCount64);
        }
    }

    private void OnTranscriptDelta(IVoiceTransport transport, VoiceTranscriptEvent evt)
    {
        if (!ReferenceEquals(_transport, transport)) return;
        ObserveParticleTranscript(transport, evt, isFinal: false);
        if (string.IsNullOrEmpty(evt.Text)) return;
        LiveSubtitleUpdated?.Invoke(evt);
    }

    private void OnTranscriptCompleted(IVoiceTransport transport, VoiceTranscriptEvent evt)
    {
        if (!ReferenceEquals(_transport, transport)) return;
        ObserveParticleTranscript(transport, evt, isFinal: true);
        if (string.IsNullOrWhiteSpace(evt.Text)) return;
        var dedupKey = !string.IsNullOrEmpty(evt.TurnId)
            ? $"{evt.Role}:{evt.TurnId}"
            : $"{evt.Role}:{NormalizeForDedup(evt.Text)}";

        if (!string.IsNullOrEmpty(evt.TurnId))
        {
            if (!_completedTurnIds.TryAdd(dedupKey, 1))
                return;
        }
        else
        {
            // Без TurnId дедуп по тексту — но только в коротком окне (см.
            // _recentTextCompletions): легальный повтор реплики позже окна
            // проходит, повторная эмиссия того же финала — гасится.
            var now = DateTime.UtcNow;
            lock (_echoLock)
            {
                var cutoff = now - TextCompletionDedupWindow;
                while (_recentTextCompletions.Count > 0 && _recentTextCompletions.Peek().Utc < cutoff)
                    _recentTextCompletions.Dequeue();
                foreach (var item in _recentTextCompletions)
                {
                    if (string.Equals(item.DedupKey, dedupKey, StringComparison.Ordinal))
                        return;
                }
                _recentTextCompletions.Enqueue((dedupKey, now));
            }
        }
        RememberVoiceTurn(evt.Text);
        if (evt.Role == VoiceTurnRole.User && evt.Source == VoiceAudioSource.Microphone)
        {
            // The bound continuation topic is only the immediately preceding clean
            // mic turn of THIS session — loopback taint in between drops it.
            var previousTopic = _toolTurn is { HasUntrustedInput: false, OwnerFromMicrophone: true } prior
                ? prior.OwnerUtterance : null;
            _toolTurn = new()
            {
                OwnerUtterance = evt.Text,
                OwnerFromMicrophone = true,
                SearchFollowUpTopic = WebSearch.XmlStockSearchHost.SelectFollowUpTopic(evt.Text, previousTopic),
            };
        }
        else if (evt.Source == VoiceAudioSource.SystemLoopback)
            _toolTurn.HasUntrustedInput = true;
        LiveSubtitleUpdated?.Invoke(evt with { IsFinal = true });
        // BB-079: кастомная голосовая команда — whole-phrase совпадение alias на
        // ФИНАЛЬНОМ user-финале (только микрофон, речь собеседника не триггерит)
        // → прямой dispatch инструмента без хода в LLM. TurnCompleted НЕ
        // поднимаем: команда — не реплика диалога. Транспорты со своим
        // LLM-контуром гасят реплику раньше через IVoiceFinalUserTurnGate.
        if (evt.Role == VoiceTurnRole.User &&
            evt.Source != VoiceAudioSource.SystemLoopback)
        {
            // Детерминированная команда останова («Выключись», «стоп omni»,
            // а также двусмысленное «выключи(ть)» без цели — при живой сессии
            // выключать нечего кроме самой Omni): исполняется БЕЗ LLM — даже
            // когда модель не может ответить, сессия обязана завершиться и
            // голова закрыться. Как кастомная команда: не реплика диалога — в
            // транскрипт/LLM не пишем, TurnCompleted не поднимаем.
            if (VoiceSessionStopCommand.ClassifyStopIntent(evt.Text) != VoiceStopIntent.None)
            {
                EmitDiagnostic(new VoiceDiagnosticEvent(
                    VoiceDiagnosticSeverity.Info,
                    "voice-stop-command",
                    "session stop phrase recognized — requesting deterministic stop"));
                try { SessionStopRequested?.Invoke(); }
                catch (Exception ex) { _logger.Warn($"SessionStopRequested handler failed: {ex.Message}", "Voice"); }
                return;
            }
            if (TryConsumeVoiceCommand(evt.Text, transport))
                return;
        }
        TurnCompleted?.Invoke(evt with { IsFinal = true });
        // Запись в транскрипт ПОСЛЕ фильтра голосовых команд: команда — не
        // реплика диалога и в историю реконнекта не должна попадать.
        _transcript.RecordTurn(evt.Role, evt.Text, evt.Source);
    }

    /// <summary>
    /// BB-079: whole-phrase match финальной user-реплики по алиасам включённых
    /// команд из Config.BuddyTools.VoiceCommands. true → команда съедена.
    /// Конфликт алиасов: побеждает ПЕРВАЯ команда в списке конфига; остальные
    /// с тем же нормализованным алиасом логируем Warn один раз на алиас.
    /// </summary>
    private bool TryConsumeVoiceCommand(string finalUserText, IVoiceTransport transport)
    {
        var matched = MatchPhrase(finalUserText);
        if (matched == null) return false;

        if (!TryGetTransportSessionToken(transport, out var sessionCt)) return false;
        EmitDiagnostic(new VoiceDiagnosticEvent(
            VoiceDiagnosticSeverity.Info,
            "voice-command",
            $"voice command '{matched.Aliases.FirstOrDefault() ?? matched.ToolId}' → {matched.ToolId}"));
        _ = DispatchVoiceCommandSafeAsync(transport, matched, sessionCt);
        return true;
    }

    /// <summary>Чистый предикат match'а для IVoiceFinalUserTurnGate: dispatch
    /// уже стартовал из OnTranscriptCompleted (событие эмитится до consult'а
    /// гейта) — гейт только глушит ход в LLM, повторного dispatch'а нет.
    /// Команда останова (явная «Выключись» или двусмысленное «выключи(ть)»)
    /// съедается так же: реплика не должна доезжать до истории/модели, пока
    /// хост гасит сессию.</summary>
    private bool IsSwallowedCommandPhrase(string finalUserText)
        => VoiceSessionStopCommand.ClassifyStopIntent(finalUserText) != VoiceStopIntent.None
           || MatchPhrase(finalUserText) != null;

    private BuddyVoiceCommand? MatchPhrase(string finalUserText)
    {
        var commands = _getVoiceCommands?.Invoke();
        if (commands == null || commands.Count == 0) return null;
        var norm = NormalizeCommandPhrase(finalUserText);
        if (norm.Length == 0) return null;
        return MatchVoiceCommand(commands, norm);
    }

    private readonly ConcurrentDictionary<string, byte> _warnedCommandAliases = new(StringComparer.Ordinal);
    internal BuddyVoiceCommand? MatchVoiceCommand(IReadOnlyList<BuddyVoiceCommand> commands, string normPhrase)
    {
        BuddyVoiceCommand? matched = null;
        foreach (var cmd in commands)
        {
            if (!cmd.Enabled) continue;
            var hit = cmd.Aliases.Any(a =>
                string.Equals(NormalizeCommandPhrase(a), normPhrase, StringComparison.Ordinal));
            if (!hit) continue;
            if (matched == null)
            {
                matched = cmd;
                continue;
            }
            // Конфликт алиасов между включёнными командами — предупреждаем
            // один раз на нормализованный алиас, не на каждое совпадение.
            if (_warnedCommandAliases.TryAdd(normPhrase, 1))
            {
                _logger.Warn(
                    $"VoiceSessionController: alias '{normPhrase}' matches multiple commands; using '{matched.ToolId}' (first).",
                    "Voice");
            }
        }
        return matched;
    }

    internal static string NormalizeCommandPhrase(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new System.Text.StringBuilder(s.Length);
        var pendingSpace = false;
        foreach (var c in s)
        {
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c))
            {
                pendingSpace = true;
            }
            else
            {
                if (pendingSpace && sb.Length > 0) sb.Append(' ');
                pendingSpace = false;
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }

    private async Task DispatchVoiceCommandSafeAsync(
        IVoiceTransport transport, BuddyVoiceCommand command, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeToolCalls);
        _activeToolName = command.ToolId;
        // Голосовая команда тоже dispatch'ит инструмент — тот же ToolActive-визуал.
        RefreshVisualState();
        try
        {
            JsonElement arguments;
            try
            {
                arguments = string.IsNullOrWhiteSpace(command.ArgumentsJson)
                    ? JsonDocument.Parse("{}").RootElement.Clone()
                    : JsonDocument.Parse(command.ArgumentsJson).RootElement.Clone();
            }
            catch (Exception ex)
            {
                _logger.Warn($"VoiceSessionController: command '{command.ToolId}' arguments JSON invalid: {ex.Message}", "Voice");
                return;
            }

            // ToolId = StableId каталога: реестр резолвит его через
            // catalog.TryGet (адаптер) — вызов идёт общим gate с Origin=Voice.
            var callId = $"vcmd-{Guid.NewGuid():N}"[..21];
            var space = _activeSpacePolicy?.Invoke();
            var ctx = new VoiceToolContext
            {
                CallId = callId,
                MeetingKey = _getCurrentMeetingKey?.Invoke(),
                MemoryMeetingId = _getCurrentMemoryMeetingId?.Invoke(),
                Origin = new BuddyToolOrigin(BuddyToolActor.Voice, CallId: callId),
                Scope = BuddyToolScope.Full,
                ApprovalHandler = _approvalHandler,
                FileConsentHandler = _fileConsentHandler,
                SpaceToolAllowlistJson = space?.Policy,
                PolicySpaceId = space?.Id,
                SpaceWorkspacePath = space?.Workspace,
                IsCurrentChat = space?.IsCurrent,
                TurnState = _toolTurn,
                SetBackgroundWorkActive = active =>
                {
                    Volatile.Write(ref _backgroundToolActive, active ? 1 : 0);
                    RefreshVisualState();
                },
                // Отложенный результат команды (NonBlocking-инструменты) — тем же
                // контуром, что и модельные tool-calls; stale-session guard общий.
                SubmitAsyncFollowUp = followUp =>
                {
                    if (!ct.IsCancellationRequested && ReferenceEquals(_transport, transport))
                    {
                        _ = SubmitFollowUpSafeAsync(transport, followUp, ct);
                    }
                    else
                    {
                        _logger.Debug($"VoiceSessionController: deferred command result '{followUp.ToolName}' dropped (session closed or transport replaced)", "Voice");
                    }
                },
            };
            var request = new VoiceToolCallRequest(callId, command.ToolId, arguments);
            var result = await _toolRegistry.DispatchAsync(request, ctx, ct: ct).ConfigureAwait(false);

            var summary = result.Output.TryGetPropertyValue("message", out var msg)
                ? msg?.GetValue<string>()
                : result.Output.ToJsonString();
            var note = $"[Голосовая команда «{command.Title}» → {result.ToolName}] " +
                (result.IsError ? $"ошибка: {summary}" : $"выполнено: {summary}");
            if (!ct.IsCancellationRequested && ReferenceEquals(_transport, transport))
            {
                try { await transport.SendTextContextAsync(note, ct).ConfigureAwait(false); }
                catch { /* ушла сессия — молча дропаем ответ команды */ }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.Warn($"VoiceSessionController voice command '{command.ToolId}' failed: {ex.Message}", "Voice");
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeToolCalls) <= 0)
                _activeToolName = null;
            RefreshVisualState();
        }
    }


    private void OnToolCallRequested(IVoiceTransport transport, VoiceToolCallRequest request)
    {
        // Тул-колл старого транспорта (callId его протокола) нельзя диспатчить
        // и тем более сабмитить в НОВЫЙ транспорт — результат ушёл бы по чужому
        // контексту и дал бы «осиротевший» ответ.
        if (TryGetTransportSessionToken(transport, out var sessionCt))
            _ = HandleToolCallSafeAsync(transport, request, sessionCt);
    }

    private bool TryGetTransportSessionToken(IVoiceTransport transport, out CancellationToken token)
    {
        token = default;
        // Capture the old session's token before checking the transport. A late
        // dispatch or approval must not reach the new session with a fresh token.
        var sessionCts = Volatile.Read(ref _sessionCts);
        if (sessionCts == null || !ReferenceEquals(Volatile.Read(ref _transport), transport)) return false;
        try { token = sessionCts.Token; }
        catch (ObjectDisposedException) { return false; }
        return !token.IsCancellationRequested;
    }

    private async Task HandleToolCallSafeAsync(
        IVoiceTransport transport,
        VoiceToolCallRequest request,
        CancellationToken ct)
    {
        Interlocked.Increment(ref _activeToolCalls);
        _activeToolName = request.ToolName;
        // ToolActive-визуал «инструмент выполняется» — тишина без индикации
        // выглядела зависанием; снимается в finally по завершении dispatch.
        RefreshVisualState();
        try
        {
            using var callLifetime = request.TurnCancellation.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, request.TurnCancellation)
                : null;
            var callCt = callLifetime?.Token ?? ct;
            var space = _activeSpacePolicy?.Invoke();
            var ctx = new VoiceToolContext
            {
                CallId = request.CallId,
                MeetingKey = _getCurrentMeetingKey?.Invoke(),
                MemoryMeetingId = _getCurrentMemoryMeetingId?.Invoke(),
                // BB-079: структурный origin/scope/approval — адаптер получает
                // их без разбора текста; AskEach идёт через единую карточку.
                Origin = new BuddyToolOrigin(BuddyToolActor.Voice, CallId: request.CallId),
                Scope = BuddyToolScope.Full,
                ApprovalHandler = _approvalHandler,
                FileConsentHandler = _fileConsentHandler,
                SpaceToolAllowlistJson = space?.Policy,
                PolicySpaceId = space?.Id,
                SpaceWorkspacePath = space?.Workspace,
                IsCurrentChat = space?.IsCurrent,
                TurnState = _toolTurn,
                SetBackgroundWorkActive = active =>
                {
                    Volatile.Write(ref _backgroundToolActive, active ? 1 : 0);
                    RefreshVisualState();
                },
                SubmitAsyncFollowUp = followUp =>
                {
                    if (!ct.IsCancellationRequested && ReferenceEquals(_transport, transport))
                    {
                        _ = SubmitFollowUpSafeAsync(transport, followUp, ct);
                    }
                    else
                    {
                        // Сессия закрылась/пересоздалась до прихода отложенного
                        // результата — дроп теперь виден в диагностике, а не молчит.
                        _logger.Debug($"VoiceSessionController: deferred tool result '{followUp.ToolName}' dropped (session closed or transport replaced)", "Voice");
                    }
                }
            };

            var immediateResult = await _toolRegistry.DispatchAsync(request, ctx, ct: callCt).ConfigureAwait(false);
            callCt.ThrowIfCancellationRequested();

            _transcript.RecordToolResult(
                immediateResult.ToolName,
                VoiceSessionTranscript.SummarizeToolOutput(immediateResult),
                immediateResult.IsError);

            await transport.SubmitToolResultAsync(immediateResult, callCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.Warn($"VoiceSessionController tool call '{request.ToolName}' failed: {ex.Message}", "Voice");
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeToolCalls) <= 0)
                _activeToolName = null;
            RefreshVisualState();
        }
    }

    private async Task SubmitFollowUpSafeAsync(
        IVoiceTransport transport,
        VoiceToolCallResult followUp,
        CancellationToken ct)
    {
        try
        {
            await transport.SubmitToolResultAsync(followUp, ct).ConfigureAwait(false);
            _transcript.RecordToolResult(
                followUp.ToolName,
                VoiceSessionTranscript.SummarizeToolOutput(followUp),
                followUp.IsError);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.Warn($"VoiceSessionController follow-up tool result '{followUp.ToolName}' failed: {ex.Message}", "Voice");
        }
    }

    private void OnUsageReported(IVoiceTransport transport, VoiceUsageReport report)
    {
        // Чужой usage старой сессии не должен портить учёт токенов текущей.
        if (!ReferenceEquals(_transport, transport)) return;
        if (_tokenLedger.AddVoice(report))
        {
            _conversationUsage.Add(report);
            UsageUpdated?.Invoke();
        }
    }

    private void OnDiagnosticReceived(IVoiceTransport transport, VoiceDiagnosticEvent evt)
    {
        if (!ReferenceEquals(_transport, transport)) return;

        // Transient-разрыв под авто-reconnect: понижаем Error до Warning,
        // чтобы App не показывал красную плашку на время, пока цикл уже
        // восстанавливает соединение. Фатальные диагностики (invalid_value и
        // пр.) остаются Error — они и есть триггер плашки. LastDisconnect уже
        // записан транспортом ДО EmitDiagnostic/SetState.
        if (evt.Severity == VoiceDiagnosticSeverity.Error
            && transport is IVoiceDisconnectDiagnostics diag
            && diag.LastDisconnect != null
            && VoiceDisconnectClassifier.Classify(diag.LastDisconnect) == VoiceDisconnectCategory.Transient
            && Volatile.Read(ref _autoReconnectAttempt) > 0)
        {
            evt = evt with { Severity = VoiceDiagnosticSeverity.Warning };
        }
        EmitDiagnostic(evt);
    }

    private void EmitDiagnostic(VoiceDiagnosticEvent evt)
    {
        if (!string.IsNullOrWhiteSpace(evt.Message))
            LastDiagnosticMessage = evt.Message;

        switch (evt.Severity)
        {
            case VoiceDiagnosticSeverity.Error:
                _logger.Warn($"Voice [{evt.Stage}]: {evt.Message}", "Voice");
                break;
            case VoiceDiagnosticSeverity.Warning:
                _logger.Warn($"Voice [{evt.Stage}]: {evt.Message}", "Voice");
                break;
            case VoiceDiagnosticSeverity.Info:
                _logger.Info($"Voice [{evt.Stage}]: {evt.Message}", "Voice");
                break;
            default:
                _logger.Debug($"Voice [{evt.Stage}]: {evt.Message}", "Voice");
                break;
        }

        DiagnosticReceived?.Invoke(evt);
        RefreshVisualState();
    }

    private void OnBrainActiveJobCountChanged(int count)
    {
        if (count <= 0)
            Volatile.Write(ref _backgroundToolActive, 0);
        RefreshVisualState();
    }

    /// <summary>Эмитит AudioCaptureActiveChanged только на реальном переходе:
    /// MicMuted-toggle и повторные Stop() не порождают лишних интервалов у
    /// подписчика-дедупликатора (gate идемпотентен, но лишний шум в логах ни к чему).
    /// Тройка (_audioRunning, _micMuted, pipeline.MicCaptureActive) → активность
    /// вычисляется и событие эмитится под _captureGateSync: иначе toggle с UI-потока мог прочитать
    /// _audioRunning=true до записи «false» в Stop() и его «active» уехал бы
    /// подписчику последним — вечно открытый интервал, мик-чанки гаснут без
    /// сессии. Событие под замком же даёт тотальный порядок пар start/stop;
    /// подписчик обязан быть чистым/неблокирующим (гейт таков).</summary>
    private void UpdateCaptureActive(bool? running = null)
    {
        lock (_captureGateSync)
        {
            if (running.HasValue) _audioRunning = running.Value;
            // MicCaptureActive — третий множитель границы «сессия слышит»:
            // захват умер (не стартовал/отвалился) → речь юзера в сессию не идёт,
            // и дедуп основного mic-канала обязан её пропускать. Null-пайплайн
            // трактуем как «неизвестно/жив» — прежнее поведение до Attach и
            // после Detach сохраняется.
            var active = _audioRunning && !_micMuted && (_audioPipeline?.MicCaptureActive ?? true);
            if (_captureActive == active) return;
            _captureActive = active;
            AudioCaptureActiveChanged?.Invoke(active, Environment.TickCount64);
        }
    }

    private VoiceVisualState ComputeVisualState()
    {
        var tState = _transport?.State ?? VoiceTransportState.Disconnected;
        // Пока идёт авто-reconnect — отдельный визуал, а не мигание Error/Idle
        // на каждую попытку (мёртвый транспорт ещё висит в _transport).
        if (Volatile.Read(ref _autoReconnectAttempt) > 0)
            return VoiceVisualState.Reconnecting;
        if (tState == VoiceTransportState.Disconnected)
            return VoiceVisualState.Idle;
        // Инструмент в полёте: «тихое» ожидание результата не должно выглядеть
        // простоем/подвисанием — сфера и пилюля показывают работу инструмента.
        if (Volatile.Read(ref _activeToolCalls) > 0)
            return VoiceVisualState.ToolActive;
        if (_audioPipeline is { IsOutputPlaying: true } || tState == VoiceTransportState.Speaking)
            return VoiceVisualState.Speaking;
        if (IsMainLlmWorking)
            return VoiceVisualState.MainLlmWorking;
        if (tState is VoiceTransportState.Thinking or VoiceTransportState.Connecting)
            return VoiceVisualState.Thinking;
        return VoiceVisualState.Listening;
    }


    public void RefreshVisualState()
    {
        // Сериализация compute→запоминание→вызов: колбеки прилетают с capture-,
        // сетевых и UI-потоков одновременно; без лока два конкурирующих прохода
        // теряли переход (оба видели prev, один клал next) или доставляли
        // события не по порядку — визуал застревал после restart/смены модели.
        lock (_visualLock)
        {
            var next = ComputeVisualState();
            var prev = _lastVisualState;
            if (next == prev) return;
            _lastVisualState = next;
            VisualStateChanged?.Invoke(next);
        }
    }

    // ── Авто-reconnect по transient-разрыву ──────────────────────────────

    /// <summary>Категория разрыва текущего транспорта: идём в
    /// <see cref="IVoiceDisconnectDiagnostics"/> (CloudOmni); иначе —
    /// консервативный transient (неизвестная сетевая ошибка не должна ронять
    /// сессию навсегда). Faulted без диагностик разрыва → Fault.</summary>
    private VoiceDisconnectCategory ClassifyTransportDisconnect(IVoiceTransport transport)
    {
        if (transport is IVoiceDisconnectDiagnostics diag && diag.LastDisconnect != null)
            return VoiceDisconnectClassifier.Classify(diag.LastDisconnect);
        return transport.State switch
        {
            VoiceTransportState.Disconnected => VoiceDisconnectCategory.Transient,
            _ => VoiceDisconnectCategory.FatalConfig,
        };
    }

    /// <summary>Запускает единственный фоновый цикл авто-reconnect для живой
    /// сессии. Второй цикл не стартует (дедуп по _autoReconnectTask); свежий
    /// session CTS захватывается здесь, пока событие ещё актуально.</summary>
    private bool TryStartAutoReconnect(IVoiceTransport transport)
    {
        var sessionCts = _sessionCts;
        if (sessionCts == null || sessionCts.IsCancellationRequested) return false;
        if (Volatile.Read(ref _disposed) != 0) return false;

        lock (_visualLock)
        {
            if (_autoReconnectTask is { IsCompleted: false }) return false;

            _autoReconnectReason = VoiceDisconnectClassifier.ShortReason(
                (transport as IVoiceDisconnectDiagnostics)?.LastDisconnect);
            // CTS цикла — автономный, БЕЗ линка к sessionCts: StartInternalAsync
            // каждой попытки разбирает старый контур (StopCoreAsync отменяет
            // _sessionCts), и связанный токен убивал бы саму попытку ещё до
            // transport.StartAsync. Внешняя отмена (Stop/Dispose/ручной старт)
            // всегда идёт через CancelAutoReconnect → этот же cts.Cancel() —
            // она покрывает и летящий handshake (sessionCts новой попытки сам
            // linked к токену цикла) и backoff-задержку.
            var cts = new CancellationTokenSource();
            _autoReconnectCts = cts;
            _autoReconnectTask = Task.Run(
                () => RunAutoReconnectAsync(transport, cts),
                CancellationToken.None);
            return true;
        }
    }

    /// <summary>Цикл авто-reconnect: teardown старого контура → StartInternalAsync
    /// с backoff до успеха, исчерпания попыток или внешней отмены (StopAsync /
    /// DisposeAsync / ручной StartAsync). Транскрипт переживает все попытки —
    /// resume-блок уезжает в instructions следующей сессии.</summary>
    private async Task RunAutoReconnectAsync(IVoiceTransport brokenTransport, CancellationTokenSource loopCts)
    {
        var ct = loopCts.Token;
        try
        {
            var maxAttempts = AutoReconnectMaxAttempts;
            var reason = _autoReconnectReason ?? "разрыв";
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                Volatile.Write(ref _autoReconnectAttempt, attempt);
                ReconnectProgressChanged?.Invoke(attempt, maxAttempts);
                RefreshVisualState();
                var (turns, chars) = _transcript.Stats;
                _logger.Info(
                    $"Voice reconnect {attempt}/{maxAttempts} reason={reason} history={turns} turns/{chars} chars",
                    "Voice");

                try
                {
                    await StartInternalAsync(ct).ConfigureAwait(false);
                    // Успех: новый контур жив. Транскрипт уже дослан в
                    // инструкции этой попытки (BuildSessionSystemInstructions).
                    return;
                }
                catch (OperationCanceledException)
                {
                    return; // снят StopAsync/Dispose/ручным StartAsync
                }
                catch (Exception ex)
                {
                    // Стартовый сбой мог сменить классификацию (401 на
                    // handshake = fatal): свежая запись важнее исходной причины.
                    if (ClassifyTransportDisconnect(brokenTransport) == VoiceDisconnectCategory.FatalConfig
                        || ClassifyTransportDisconnect(_transport ?? brokenTransport) == VoiceDisconnectCategory.FatalConfig)
                    {
                        _logger.Warn(
                            $"Voice reconnect {attempt}/{maxAttempts} aborted: fatal ({ex.Message})",
                            "Voice");
                        return;
                    }

                    _logger.Warn(
                        $"Voice reconnect {attempt}/{maxAttempts} failed: {ex.Message}",
                        "Voice");
                }

                if (attempt < maxAttempts)
                {
                    var delay = AutoReconnectBackoff[Math.Min(attempt - 1, AutoReconnectBackoff.Length - 1)];
                    try { await Task.Delay(delay, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }
            }

            // Попытки исчерпаны: контур мёртв, авто-цикл сдаётся. Error уходит
            // напрямую в EmitDiagnostic — понижение до Warning в
            // OnDiagnosticReceived его не касается → красная плашка
            // «Переподключить» появляется ровно в момент «сдаёмся».
            EmitDiagnostic(new VoiceDiagnosticEvent(
                VoiceDiagnosticSeverity.Error,
                "reconnect",
                $"Авто-переподключение не удалось ({maxAttempts} попыток, {reason}). " +
                "Нажмите «Переподключить»."));
        }
        finally
        {
            // Таск — последний читатель loopCts.Token: Dispose только здесь
            // (CancelAutoReconnect лишь отменяет — снятому CTS Dispose'ить рано
            // нельзя, токен может ещё ехать через Task.Delay/StartInternalAsync).
            Volatile.Write(ref _autoReconnectAttempt, 0);
            _autoReconnectReason = null;
            lock (_visualLock)
            {
                if (ReferenceEquals(_autoReconnectCts, loopCts))
                {
                    _autoReconnectCts = null;
                    _autoReconnectTask = null;
                }
            }
            ReconnectProgressChanged?.Invoke(0, 0);
            RefreshVisualState();
            try { loopCts.Dispose(); } catch { /* повторный dispose допустим */ }
        }
    }

    /// <summary>Снимает фоновый цикл авто-reconnect: StopAsync/DisposeAsync и
    /// внешний StartAsync. Не ждёт таск и не Dispose'ит CTS (его токен может
    /// ещё ехать через выходящий цикл) — таск сам Dispose'ит в finally.</summary>
    private void CancelAutoReconnect()
    {
        CancellationTokenSource? cts;
        lock (_visualLock)
        {
            cts = _autoReconnectCts;
            _autoReconnectCts = null;
            _autoReconnectTask = null;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { /* уже отменён/снят */ }
        }

        if (Volatile.Read(ref _autoReconnectAttempt) != 0)
        {
            Volatile.Write(ref _autoReconnectAttempt, 0);
            _autoReconnectReason = null;
            ReconnectProgressChanged?.Invoke(0, 0);
            RefreshVisualState();
        }
    }

    /// <summary>Метка спикера из «Чат встречи — X» → метка транскрипта.</summary>
    private static string MapExternalRoleLabel(string? roleLabel)
    {
        if (string.IsNullOrWhiteSpace(roleLabel)) return "участник";
        var s = roleLabel.Trim();
        if (s.Contains("assistant", StringComparison.OrdinalIgnoreCase)
            || s.Contains("модель", StringComparison.OrdinalIgnoreCase)
            || s.Contains("ассистент", StringComparison.OrdinalIgnoreCase))
            return "Omni";
        return s;
    }



    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _brainBridge.ActiveJobCountChanged -= OnBrainActiveJobCountChanged;
        // Снимаем авто-reconnect до разборки: его взведённый StartInternalAsync
        // не должен поднимать контур под Dispose.
        CancelAutoReconnect();

        // Как в StopAsync: летящий StartAsync держит гейт на весь handshake —
        // ранняя отмена session CTS не даёт teardown ждать сетевой таймаут
        // (у вызывающего TeardownVoiceSession дедлайн 5 с).
        CancelPendingSession();

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
            // Без Dispose(): параллельный StopAsync может ещё вызывать Release()
            // после нашего освобождения — Dispose семафора под ним дал бы
            // ObjectDisposedException и уронил бы teardown. SemaphoreSlim без
            // AvailableWaitHandle держит только managed-поля — уборка не нужна.
        }
    }
}
