using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Config;
using BrainstormBuddy.Services;
using BrainstormBuddy.Voice.Audio;
using BrainstormBuddy.Voice.Tools;
using BrainstormBuddy.Voice.Tts;

using BrainstormBuddy.Voice.Transport;
namespace BrainstormBuddy.Voice.Local;

/// <summary>
/// Этап 2: полностью локальный голосовой каскад (ТЗ BB-075) — замена
/// <c>CloudOmniVoiceTransport</c> без облачных сокетов:
///
///   PCM16 → <see cref="VoicePcmResampler"/> → <see cref="LocalCascadeSttStage"/>
///   (AudioBuffer + SimpleVAD + PauseAdaptiveController, быстрый эндпойнт
///   ~0,45–0,9 c) → арендованный GigaAM v3 (<see cref="LocalVoiceSttResolver"/>) →
///   текст → локальная OpenAI-совместимая LLM (<see cref="ILocalVoiceLlmClient"/>,
///   SSE-стриминг + tool_calls) → <see cref="VoiceSentenceChunker"/> →
///   <see cref="VoiceSpeechSanitizer"/> → <see cref="ILocalTtsManager"/> →
///   <see cref="AudioOutputReceived"/> в выходной пайплайн.
///
/// Инструменты — те же события <see cref="ToolCallRequested"/>/
/// <see cref="SubmitToolResultAsync"/>, что и у облачного транспорта:
/// <see cref="VoiceSessionController"/> диспетчит через VoiceToolRegistry.
/// Вейтер результата регистрируется ДО поднятия события — диспетч может
/// ответить синхронно. Немедленные результаты уходят в историю как
/// <c>tool</c>-сообщения и ход продолжается; фоновые follow-up
/// (delegate_to_main_llm) встают в очередь мини-ходов БЕЗ блокировки микрофона.
///
/// Перебивание: фронт речи пользователя во время ответа отменяет активный
/// LLM/TTS-ход (<see cref="RemoteInterrupted"/> → мгновенная тишина выходного
/// пайплайна). Тот же onset после конца хода чистит ещё играющий PCM-хвост
/// (<see cref="_outputBusyUntilTicks"/> — серийная оценка занятости буфера);
/// для полностью пустого контура interrupt не поднимается. Старые фразы/
/// TTS-чанки не утекают в следующий ход — фразовый канал живёт внутри одного
/// хода и закрывается вместе с ним.
///
/// Стоимость: локальный режим — ноль рублей; счётчик токенов честно помечает
/// <c>UsageReported</c> по наличию usage у провайдера (оценочные токены тоже
/// считаем, флаг остаётся ложным если провайдер их не вернул).
/// </summary>
public sealed class LocalCascadeVoiceTransport : IVoiceTransport, IVoiceFinalUserTurnGate
{
    /// <summary>Ожидание результата обычного инструмента. Реестр даёт исполнителю 15 с.
    /// Офлайн-тесты сокращают ожидание для проверки ошибки dispatch_timeout.</summary>
    internal static TimeSpan ToolResultWaitTimeout = TimeSpan.FromSeconds(20);

    // Leave time for a terminal receipt to reach the transport after the registry deadline.
    private static readonly TimeSpan SearchResultWaitTimeout = VoiceToolRegistry.SearchToolTimeout + TimeSpan.FromSeconds(5);

    /// <summary>Внутренний дедлайн join-ожиданий разборки сессии: зависший
    /// STT-consumer/TTS-прогрев/процессор ходов (или TTS/LLM внутри них,
    /// игнорирующий отмену) не должен вешать StopAsync навсегда. Применяется
    /// только к ожиданиям завершения — ресурсы всё равно освобождаются, а
    /// брошенная задача доживает сама. internal static — оффлайн-тестам нужен
    /// короткий дедлайн (как <see cref="ToolResultWaitTimeout"/>).</summary>
    internal static TimeSpan TeardownJoinTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Максимум элементов очереди ходов (реплики + follow-up); дальше — дроп follow-up.</summary>
    internal const int TurnQueueCapacity = 16;

    /// <summary>Буфер фраз, ожидающих синтеза: TTS бежит на 1–2 предложения впереди LLM.</summary>
    internal const int TtsPhraseBufferSize = 4;

    /// <summary>Максимум буферизованных контекст-апдейтов, пришедших до инициализации
    /// истории сессии (пока StartAsync ещё не засеял _history). Дальше — дроп старых.</summary>
    internal const int MaxPreStartContextUpdates = 8;

    /// <summary>Потолок system-заметок (чат/память/провенанс исключён — у него свой
    /// прун) в _history: живой синк чата пишет полные снапшоты каждый ход,
    /// без капа они вытесняли бы диалоговые реплики наружу бюджета.</summary>
    internal const int MaxContextNotesInHistory = 48;

    /// <summary>Примерная цена кириллического текста (символов на токен) для оценочного usage.</summary>
    private const double EstimatedCharsPerToken = 3.0;

    /// <summary>Стиль подачи результатов инструментов — часть системной
    /// инструкции, а НЕ синтетическая user-реплика после tool-сообщений:
    /// вставка лишней user-фразы между tool-ответами и следующим запросом
    /// ломала связку assistant(tool_calls)→tool по стандарту Chat Completions
    /// и провоцировала модель на повторные tool_calls до лимита цикла.</summary>
    private const string ToolResultSpeechInstruction =
        "Результаты инструментов приходят сообщениями роли tool — продолжай голосовой ответ пользователю кратко, не зачитывая служебный JSON.";

    /// <summary>Жёсткий потолок раундов с вызовами инструментов в одном ходу.
    /// По достижении ход НЕ обрывается молча: выполняется финальный запрос
    /// синтеза БЕЗ деклараций инструментов (BB-086 — в логах 2.54.0 метка
    /// «answering with what we have» не озвучивалась вообще: запроса синтеза
    /// не было, и пользователь слушал 11 секунд тишины).</summary>
    internal const int MaxToolCallRounds = 6;

    /// <summary>Мягкое напоминание за раунд до потолка: сворачиваться и
    /// отвечать по собранному — у модели остаётся шанс закончить осмысленным
    /// ответом до принудительной синтетики. Заметка живёт в истории как
    /// system — тот же приём, что у follow-up «[Фоновое поручение…]».</summary>
    private const string ToolWrapUpNudge =
        "[Система] Инструменты уже использованы достаточно — завершай сбор и дай краткий устный ответ пользователю по собранным данным.";

    /// <summary>Нажатие при исчерпании лимита вызовов: следующий запрос идёт
    /// без деклараций tools, модель обязана ответить текстом.</summary>
    private const string ToolExhaustedNudge =
        "[Система] Лимит вызовов инструментов исчерпан. Дай краткий устный ответ пользователю по уже собранным данным, без новых вызовов инструментов.";

    /// <summary>Последний рубеж против мёртвой тишины: модель так и не дала
    /// текста после инструментов и повторной синтетики без инструментов —
    /// озвучиваем честный короткий отказ, чтобы пользователь не думал, что
    /// ассистент завис.</summary>
    private const string EmptyAnswerFallback =
        "Извини, не получилось собрать ответ по собранным данным — попробуй переспросить.";

    /// <summary>Верхняя граница одного tool-результата в истории: полный вывод
    /// web_fetch/web_search (8–20 КБ) раздувал диалоговую часть сверх бюджета
    /// вытеснения, и следующая реплика пользователя выкидывала предыдущий ход
    /// ЦЕЛИКОМ (user → assistant(tool_calls) → tool → ответ) — модель теряла
    /// сам факт поиска и источник (BB-086, «на каком сайте ты нашёл?»).
    /// Головы результата хватает и для устного ответа, и для следа источника.</summary>
    internal const int MaxToolResultHistoryChars = 4000;

    /// <summary>Сколько provenance-заметок «[Инструменты использованы: …]»
    /// удерживаем в истории: они живут как system и не участвуют в бюджете
    /// вытеснения — без потолка копились бы вечно.</summary>
    internal const int MaxToolProvenanceNotes = 6;

    /// <summary>Префикс provenance-заметки (для обрезки хвоста и тестов).</summary>
    internal const string ToolProvenancePrefix = "[Инструменты использованы: ";

    private sealed record TurnWorkItem(
        VoiceTurnRole Role,
        VoiceAudioSource Source,
        string Text,
        string TurnId,
        ChunkInfoRef Info);

    /// <summary>Лёгкая ссылка на мету чанка (в записи хода только latency для диагностики).</summary>
    private readonly record struct ChunkInfoRef(double SpeechDurationSec, double EndpointLatencySec, string Reason);

    private sealed record FollowUpItem(string Text, string TurnId);

    /// <summary>Отложенный итог фонового поручения с готовым текстом озвучки
    /// (<see cref="VoiceToolCallResult.DirectSpeech"/>): TTS-насос
    /// синтезирует его напрямую — БЕЗ второго хода в LLM (результат звучит
    /// немедленно, без двойной речи «ack + пересказ» и без обращения к
    /// устаревшему ходу). <paramref name="ContextNote"/> всё равно пишется в
    /// историю system-заметкой — следующие ходы модели знают исход джобы.</summary>
    private sealed record DirectSpeechItem(string Text, string ContextNote, string TurnId);

    private readonly VoiceConfig _config;
    private readonly LocalVoiceSttResolver _sttResolver;
    private readonly LocalVoiceLlmEndpoint _endpoint;
    private readonly ILocalVoiceLlmClient _llm;
    private readonly ILocalTtsManager _tts;
    private readonly LoggingService? _logger;

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _historyLock = new();

    /// <summary>Ожидающий вызов инструмента: TCS + имя инструмента
    /// (для истории/диагностики при синтетическом закрытии).</summary>
    private sealed record PendingToolWaiter(
        TaskCompletionSource<VoiceToolCallResult> Completion,
        string ToolName);

    /// <summary>Стадия фонового tool-вызова (AsyncBackgroundWithFollowUp) после
    /// того, как его вейтер снят: вызов мог получить ack или ещё нет.
    /// AwaitingAck — немедленный результат не доехал (прерывание/таймаут до
    /// сабмита); AwaitingDeferred — ack учтён, осталось только отложенное
    /// завершение. Первый результат по AwaitingAck гасится как поздний ack
    /// (IsError — терминал, CallId закрывается сразу), второй (или сразу
    /// IsDeferredFollowUp) — это мини-ход завершения.</summary>
    private enum BgCallStage { AwaitingAck, AwaitingDeferred }

    private readonly List<LocalVoiceChatMessage> _history = new();
    /// <summary>Индекс первого сообщения АКТИВНОГО хода в <see cref="_history"/>
    /// (-1 — хода нет). Пишется/читается только под <see cref="_historyLock"/>.
    /// Защищённый хвост истории: <see cref="TrimHistoryLocked"/> никогда не
    /// вытесняет сообщения с индексом ≥ этого — посреди цикла
    /// user → assistant(tool_calls) → tool → следующий запрос история не
    /// должна терять вопрос пользователя, иначе модель отвечала цитатой
    /// системного промпта и лила английский CoT прямо в TTS (BB-081).</summary>
    private int _activeTurnStartIndex = -1;
    /// <summary>История сессии засеяна стартовым блоком StartAsync — контекстные
    /// апдейты можно писать прямо в _history. false — они буферятся в
    /// _preStartContext, иначе _history.Clear() при старте стирал бы реплики
    /// чата, пришедшие за 15–60 секунд до фактического открытия канала.</summary>
    private bool _historyReady;
    /// <summary>Контекст-апдейты, пришедшие до готовности истории (или в окне
    /// «Disconnected между сессиями»). Drained при сидировании истории.</summary>
    private readonly Queue<string> _preStartContext = new();
    private readonly ConcurrentDictionary<string, PendingToolWaiter> _pendingToolWaiters =
        new(StringComparer.Ordinal);
    private readonly VoiceSentenceChunker _chunker = new();
    private readonly VoiceSpeechSanitizer _speechSanitizer = new();
    /// <summary>Страж вывода (BB-081): вырезает неоттегованный CoT/эхо
    /// системных инструкций из фраз TTS и записываемых ответов — то, что
    /// клиентский SSE-фильтр и <see cref="ServiceHeadFilter"/> пропустили.
    /// Контекст инструкций обновляется на старте сессии.</summary>
    private readonly VoiceReplyGuard _voiceOutputGuard = new();

    /// <summary>CallId, чей результат уже учтён (отвеченный вызов, follow-up или
    /// закрытый прерыванием). Поздний SubmitToolResultAsync по такому id не создаёт
    /// дубль мини-хода и не анонсирует прерванный вызов повторно.</summary>
    private readonly HashSet<string> _closedToolCallIds = new(StringComparer.Ordinal);

    /// <summary>Открытые фоновые вызовы и их стадия (см. <see cref="BgCallStage"/>).
    /// Доступ только под _historyLock. Без стадии поздний ack фонового вызова
    /// анонсировался как «поручение завершено», а реальное завершение потом
    /// гасилось как stale — голосовая модель никогда не получала итог делегации.</summary>
    private readonly Dictionary<string, BgCallStage> _openBgCalls = new(StringComparer.Ordinal);

    private VoiceTransportState _state = VoiceTransportState.Disconnected;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _turnCts;
    private LocalVoiceSttLease? _sttLease;
    private LocalCascadeSttStage? _sttStage;
    private Channel<object>? _turnQueue;
    private Task? _turnProcessor;
    private Task? _warmupTask;
    /// <summary>Флаг удержания TTS-окна: снятие только если открытие реально уведомлено.</summary>
    private bool _ttsWindowHeld;
    private VoiceLocalConfig? _localConfigSnapshot;
    private IReadOnlyList<VoiceToolDeclaration> _tools = Array.Empty<VoiceToolDeclaration>();
    private int _contextBudgetTokens;
    private long _turnCounter;
    private long _sessionStartedTicks;
    private volatile bool _assistantSpeaking;
    /// <summary>Оценка <see cref="Environment.TickCount64"/>, до которого выходной
    /// буфер пайплайна ещё доигрывает PCM текущей сессии: серийная модель очереди —
    /// max(прежний дедлайн, now) + длительность чанка. Пишется только насосом TTS
    /// (single writer). Нужна, чтобы speech onset после завершения активного хода
    /// чистил PCM-хвост через <see cref="RemoteInterrupted"/> (зеркально ручному
    /// <see cref="InterruptOutputAsync"/>), но не стрелял interrupt в полностью
    /// пустой пайплайн: занижение при фризе вывода и завышение после внешнего
    /// ClearOutputImmediate — обе ошибки безопасны (клир пустого буфера — no-op).</summary>
    private long _outputBusyUntilTicks;
    private int _disposed;

    public LocalCascadeVoiceTransport(
        VoiceConfig config,
        LocalVoiceSttResolver sttResolver,
        LocalVoiceLlmEndpoint endpoint,
        ILocalVoiceLlmClient llm,
        ILocalTtsManager tts,
        LoggingService? logger = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _sttResolver = sttResolver ?? throw new ArgumentNullException(nameof(sttResolver));
        _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        _llm = llm ?? throw new ArgumentNullException(nameof(llm));
        _tts = tts ?? throw new ArgumentNullException(nameof(tts));
        _logger = logger;
        // Прогрев-движок реального менеджера фонтанирует этапами — зеркалим в
        // собственное событие (интерфейс ILocalTtsManager события не несёт).
        if (_tts is LocalTtsManager concreteTts)
            concreteTts.WarmupProgress += ForwardTtsWarmupProgress;
    }

    public VoiceTransportState State => _state;

    /// <inheritdoc/>
    /// Реплики юзера — собственный локальный STT (свой input transcription),
    /// основной mic-STT контур их зеркалить не должен.
    public bool EmitsInputTranscription => true;

    /// <summary>
    /// Прогресс прогрева локального TTS для баннера VoiceWindow — зеркало
    /// LocalTtsManager.WarmupProgress с одним отличием: Ready менеджера
    /// (прогрев по статусу, без аудио-валидации) транслируется в Verifying,
    /// а Ready(IsAudioVerified=true) уходит только после реального проигрыша
    /// приветствия «Голос готов.» через аудио-пайплайн. Подписчик — App.Voice.
    /// </summary>
    public event Action<TtsWarmupProgress>? TtsWarmupProgress;
    public event Action<VoiceTransportState>? StateChanged;
    public event Action<VoiceAudioOutputChunk>? AudioOutputReceived;
    public event Action<VoiceTranscriptEvent>? TranscriptDelta;
    public event Action<VoiceTranscriptEvent>? TranscriptCompleted;
    public event Action<VoiceToolCallRequest>? ToolCallRequested;
    public event Action<VoiceUsageReport>? UsageReported;
    public event Action<VoiceDiagnosticEvent>? DiagnosticReceived;
    public event Action? RemoteInterrupted;
    /// <inheritdoc />
    public Func<string, bool>? FinalUserTurnInterceptor { get; set; }


    // ======================== lifecycle ========================

    public async Task StartAsync(VoiceSessionStartOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_state != VoiceTransportState.Disconnected)
                throw new InvalidOperationException($"LocalCascade transport already started (state={_state}).");

            SetState(VoiceTransportState.Connecting);

            // Сессионный CTS ЛИНКОВАН на токен звонящего: контроллер отменяет
            // его при Faulted/разборке, а несвязанный источник оставлял живой
            // контур (очередь ходов/стадия/прогрев) после внешней отмены Start.
            _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _turnCounter = 0;
            _contextBudgetTokens = options.ContextBudgetTokens > 0 ? options.ContextBudgetTokens : 4096;
            _tools = options.Tools;

            // BB-084: эндпоинты с жёстким TPM (Groq free-tier: 8000 токенов/мин)
            // не переваривают полный каталог + длинную историю — первый же
            // запрос 9289 токенов падал HTTP 413. Для них заранее включаем
            // компактный режим: сжатый набор топ-инструментов и узкий бюджет
            // истории (~3600 символов диалога ≈ 1200 токенов).
            if (IsLowTpmEndpoint(_endpoint.BaseUrl))
            {
                _contextBudgetTokens = Math.Min(_contextBudgetTokens, 1200);
                _tools = PrepareTools(options.Tools, LowTpmToolLimit, compactDescriptions: true);
                EmitDiagnostic(VoiceDiagnosticSeverity.Info, "llm",
                    $"low-TPM endpoint ({_endpoint.BaseUrl}): compact tools ({_tools.Count}) + tight history budget");
            }
            else
            {
                _tools = options.Tools;
            }
            _sessionStartedTicks = Environment.TickCount64;

            // Снимок локальной конфигурации на время сессии (правки настроек в процессе
            // не перечитываются на лету — как и у облачного транспорта).
            _localConfigSnapshot = _config.Local;
            _closedToolCallIds.Clear();
            lock (_historyLock) _openBgCalls.Clear();

            // Учёт «окно голоса открыто» теперь живёт в транспорте (раньше — в App):
            // менеджер взводит удержание моделей до NotifyVoiceWindowClosedAsync в StopAsync,
            // включая ветку провала старта ниже — иначе auto-unload может убить движки
            // посреди живой сессии или после hot-switch local→cloud.
            if (_localConfigSnapshot != null)
            {
                try { _tts.NotifyVoiceWindowOpened(_localConfigSnapshot); _ttsWindowHeld = true; }
                catch (Exception ex)
                {
                    _logger?.Debug($"LocalCascade TTS open-notify failed: {ex.Message}", "Voice");
                }
            }

            try
            {
                // 1) Аренда GigaAM: resolver решает — взять уже загруженный движок
                //    (ownsEngine=false) или поднять выделенный (ownsEngine=true).
                var lease = _sttResolver(_config, out var sttError);
                if (lease == null)
                {
                    EmitDiagnostic(VoiceDiagnosticSeverity.Error, "stt",
                        $"Local STT unavailable: {sttError ?? "no engine"}");
                    // Полная разборка частично поднятого контура (как в StopAsync):
                    // контроллер вправе бросить Faulted-транспорт без Stop, а
                    // удержание TTS-окна/CTS/аренда не должны висеть до случайного
                    // следующего старта.
                    await TeardownSessionCoreAsync().ConfigureAwait(false);
                    SetState(VoiceTransportState.Faulted);
                    return;
                }
                _sttLease = lease;

                // 2) Стадия PCM→текст: быстрый эндпойнт из настройки (300..2000 мс).
                var profile = VoiceEndpointProfile.Resolve(_localConfigSnapshot?.EndpointSilenceMs);
                bool loop = VoiceSessionController.ParseListenMode(_config.ListenMode) == VoiceInputListenMode.MicAndMeetingAudio;
                var stage = new LocalCascadeSttStage(lease.Engine, profile, loop, _logger);
                stage.SpeechStarted += OnStageSpeechStarted;
                stage.UtteranceRecognized += OnStageUtteranceRecognized;
                stage.Diagnostic += msg => EmitDiagnostic(VoiceDiagnosticSeverity.Debug, "stt", msg);
                _sttStage = stage;

                // 3) История: system-промпт + приветствие-контекст (стартовая память
                //    приходит через SendTextContextAsync от контроллера — сохраняем в
                //    историю как есть, до LLM доезжает вместе с ней).
                lock (_historyLock)
                {
                    _history.Clear();
                    _activeTurnStartIndex = -1;
                    if (!string.IsNullOrWhiteSpace(options.SystemInstructions) || _tools.Count > 0)
                    {
                        // Правило подачи tool-результатов живёт в system-сообщении
                        // (history[0] никогда не вытесняется TrimHistoryLocked) —
                        // раньше оно вклинивалось синтетической user-репликой после
                        // каждого tool-ответа и ломало связку Chat Completions.
                        var instructions = options.SystemInstructions;
                        var system = _tools.Count == 0
                            ? instructions
                            : (string.IsNullOrWhiteSpace(instructions) ? ToolResultSpeechInstruction
                                : instructions.Trim() + "\n\n" + ToolResultSpeechInstruction);
                        _history.Add(new LocalVoiceChatMessage("system", system));
                        // Эхо-детектору хватает текста системного сообщения:
                        // инструкции + capability-блок инструментов. Контекстные
                        // заметки (стартовая память) сюда НЕ идут — цитировать
                        // факты из памяти легитимно.
                        _voiceOutputGuard.SetInstructionContext(system);
                    }
                    else
                    {
                        // Без системного блока эхо-контекст прошлой сессии
                        // устарел — сбрасываем, остаются только статические маркеры.
                        _voiceOutputGuard.SetInstructionContext(null);
                    }
                    // Контекст, пришедший ДО засева истории (SendTextContextAsync в
                    // окне Connecting/Disconnected): сливаем ПОСЛЕ инструкций —
                    // промпт остаётся history[0], заметки ложатся следом.
                    while (_preStartContext.Count > 0)
                    {
                        _history.Add(new LocalVoiceChatMessage("system", _preStartContext.Dequeue()));
                    }
                    _historyReady = true;
                    PruneContextNotesLocked();
                }

                // 4) Очередь последовательной обработки ходов (user-реплики и follow-up).
                _turnQueue = Channel.CreateBounded<object>(new BoundedChannelOptions(TurnQueueCapacity)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.Wait,
                });
                _turnProcessor = Task.Run(TurnQueueLoopAsync);

                // 5) Прогрев TTS в фоне — старт сессии не ждёт загрузку ONNX-весов.
                //    Токен захватывается ДО Task.Run: чтение поля _sessionCts внутри
                //    лямбды — гонка с StopAsync, который обнуляет поле до отмены
                //    (NRE). Задача хранится в _warmupTask — StopAsync дожидается её
                //    до session.Dispose() и уведомления о закрытии окна.
                if (_localConfigSnapshot != null)
                {
                    var warmupCfg = _localConfigSnapshot;
                    var warmupCt = _sessionCts.Token;
                    _warmupTask = Task.Run(async () =>
                    {
                        try
                        {
                            var status = await _tts.EnsureWarmAsync(warmupCfg, warmupCt).ConfigureAwait(false);
                            EmitDiagnostic(status.Available ? VoiceDiagnosticSeverity.Info : VoiceDiagnosticSeverity.Warning,
                                "tts", $"Local TTS warm: {status.DisplayName} [{status.ActiveBackend}]" +
                                       (status.ErrorMessage != null ? $" — {status.ErrorMessage}" : ""));
                            // Слышимое подтверждение готовности: «Голос готов.»
                            // реально проигрывается в выходной пайплайн — только
                            // после него баннер «Подготавливаю голос…» гаснет.
                            if (status.Available && status.IsLoaded)
                                await PlayVoiceReadyGreetingAsync(warmupCfg, warmupCt).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { }
                        catch (Exception ex)
                        {
                            EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "tts", $"Local TTS warmup failed: {ex.Message}");
                        }
                    });
                }

                // Внешняя отмена в середине старта: linked CTS уже погасил стадию,
                // очередь и прогрев — сессию не объявляем Listening поверх мёртвого
                // контура, а разбираем и честно помечаем Faulted.
                ct.ThrowIfCancellationRequested();

                EmitDiagnostic(VoiceDiagnosticSeverity.Info, "transport",
                    $"Local cascade ready (endpoint={_endpoint.BaseUrl}, model={_endpoint.Model}, " +
                    $"silence={profile.EndpointSilenceMs}ms)");
                SetState(VoiceTransportState.Listening);
            }
            catch
            {
                // Любой сбой после захвата ресурсов (аренда, стадия, очередь,
                // отмена звонящего): без разборки оставался Connecting-труп с
                // живым session-контуром до случайного следующего Start/Stop.
                await TeardownSessionCoreAsync().ConfigureAwait(false);
                SetState(VoiceTransportState.Faulted);
                throw;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        // Весь разбор сессии — под lifecycle-гейтом: параллельный StopAsync/
        // StartAsync сериализуются, двойной teardown и double-close уведомлений
        // TTS-окна исключены (раньше гейт отпускали до очистки — два стопа могли
        // пройти внутрь одновременно).
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Faulted тоже проходит через разборку: StartAsync мог упасть ПОСЛЕ
            // открытия окна/аренды движка — уведомление о закрытии ниже обязано
            // отработать, иначе удержание TTS-моделей зависнет. Повторный вызов
            // (Disconnected) — штатный no-op.
            if (_state == VoiceTransportState.Disconnected)
                return;

            // Публичный контракт Этапа 1 не содержит «промежуточного» состояния
            // разрыва — переходим сразу в Disconnected: аудио-пайплайн перестаёт
            // подавать кадры, а контроллер видит честное завершение сессии.
            SetState(VoiceTransportState.Disconnected);

            await TeardownSessionCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Разборка сессионного контура (CTS, стадия, очередь ходов, прогрев,
    /// аренда, удержание TTS-окна) БЕЗ изменения публичного состояния и БЕЗ
    /// lifecycle-гейта: вызывается из StopAsync после SetState(Disconnected)
    /// и из StartAsync при срыве инициализации (состояние потом Faulted).
    /// Внутренние дренажи намеренно НЕ на токене звонящего — полуразобранная
    /// сессия опаснее медленной остановки.
    /// </summary>
    private async Task TeardownSessionCoreAsync()
    {
        var session = Interlocked.Exchange(ref _sessionCts, null);
        try { session?.Cancel(); } catch { /* ignore */ }

        var stage = Interlocked.Exchange(ref _sttStage, null);
        if (stage != null)
        {
            stage.SpeechStarted -= OnStageSpeechStarted;
            stage.UtteranceRecognized -= OnStageUtteranceRecognized;
            // Дренаже joining'и НЕ на токене звонящего: отмена вызова StopAsync
            // посреди разборки не должна оставлять полуразобранную сессию —
            // внутренние циклы уже получили session-cancel и завершаются сами.
            // Но и вечно ждать нельзя: движок, игнорирующий отмену, раньше вешал
            // StopAsync навсегда — все join'ы ниже ограничены TeardownJoinTimeout.
            try { await stage.StopAsync(CancellationToken.None).WaitAsync(TeardownJoinTimeout).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                _logger?.Warn("LocalCascade STT stage stop timed out — abandoned", "Voice");
            }
            catch { /* ignore */ }
        }

        var queue = Interlocked.Exchange(ref _turnQueue, null);
        queue?.Writer.TryComplete();
        var processor = Interlocked.Exchange(ref _turnProcessor, null);
        if (processor != null)
        {
            try { await processor.WaitAsync(TeardownJoinTimeout).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                _logger?.Warn("LocalCascade turn processor stop timed out — abandoned", "Voice");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger?.Debug($"LocalCascade turn processor stop: {ex.Message}", "Voice"); }
        }

        // Сессия мертва — забываем след выхода, чтобы speech onset следующей
        // сессии (или поздний onset от умирающей стадии) не сработал в ложный
        // RemoteInterrupted по протухшей оценке занятости выходного буфера.
        _assistantSpeaking = false;
        Volatile.Write(ref _outputBusyUntilTicks, 0);

        FailPendingToolWaiters("session_stopped");

        // История умирает вместе с контуром — дальнейшие контекст-апдейты снова
        // буферятся в _preStartContext до засева следующей сессии.
        lock (_historyLock)
        {
            _historyReady = false;
        }

        // Прогрев TTS гасим до уведомления о закрытии окна и Dispose сессии:
        // менеджеру нельзя сменить жизненный цикл, пока его же EnsureWarmAsync
        // ещё бежит на токене умирающей сессии.
        var warmup = Interlocked.Exchange(ref _warmupTask, null);
        if (warmup != null)
        {
            try { await warmup.WaitAsync(TeardownJoinTimeout).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                _logger?.Warn("LocalCascade warmup join timed out — abandoned", "Voice");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger?.Debug($"LocalCascade warmup join: {ex.Message}", "Voice"); }
        }
        session?.Dispose();

        // Аренда движка заканчивается вместе с сессией (OwnsEngine решает,
        // диспозить ли общий экземпляр). Повторный Stop безопасен.
        var lease = Interlocked.Exchange(ref _sttLease, null);
        try { lease?.Dispose(); } catch { /* ignore */ }

        // «Окно закрыто» — в самом конце, после отмены и дренажа: так
        // авто-выгрузка моделей настраивается на реально пустой пайплайн.
        // Deadline на само уведомление: NotifyVoiceWindowClosedAsync ждёт
        // дренаж активных синтезов, который без границы вешал весь стоп.
        using var closeDeadline = new CancellationTokenSource(TeardownJoinTimeout);
        await ReleaseTtsWindowHoldAsync(closeDeadline.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Однократное снятие удержания TTS-окна: пары opened/closed строго 1:1,
    /// даже если StartAsync упал до конца инициализации или StopAsync вызван
    /// несколько раз. Ошибка уведомления — только диагностика (флаг уже снят:
    /// повторная попытка ничего бы не спасла, а двойной close опаснее).
    /// </summary>
    private async Task ReleaseTtsWindowHoldAsync(CancellationToken ct)
    {
        var cfg = _localConfigSnapshot;
        if (!_ttsWindowHeld || cfg == null) return;
        _ttsWindowHeld = false;

        try { await _tts.NotifyVoiceWindowClosedAsync(cfg, ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            // Внутренний deadline разборки: уведомление висело на дренаже
            // синтезов — удержание считаем снятым, продолжаем стоп.
            _logger?.Warn("LocalCascade TTS close-notify timed out — hold released", "Voice");
        }
        catch (Exception ex) { _logger?.Debug($"LocalCascade TTS close-notify failed: {ex.Message}", "Voice"); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { /* ignore */ }
        // Аренда — единственный владелец движка; сама аренда решает, диспозить ли
        // разделяемый экземпляр (OwnsEngine=false → no-op). Дубль-владения нет.
        try { _sttLease?.Dispose(); } catch { /* ignore */ }
        try { _turnCts?.Dispose(); } catch { /* ignore */ }
        _lifecycleGate.Dispose();
        try { _sessionCts?.Dispose(); } catch { /* ignore */ }
    }

    // ======================== audio in ========================

    public async ValueTask SendAudioFrameAsync(
        ReadOnlyMemory<byte> pcm16MonoFrame,
        int sampleRate,
        VoiceAudioSource source,
        CancellationToken ct = default)
    {
        if (_state != VoiceTransportState.Listening &&
            _state != VoiceTransportState.Thinking &&
            _state != VoiceTransportState.Speaking)
            return;

        var stage = _sttStage;
        if (stage == null || pcm16MonoFrame.IsEmpty) return;

        // Горячий путь: ресэмпл → VAD/эндпойнт → очередь STT. Никаких await
        // на распознавание/LLM — микрофон не блокируется никогда.
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            stage.FeedPcm16(pcm16MonoFrame.Span, sampleRate, source);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void OnStageSpeechStarted(VoiceAudioSource source)
    {
        // Фронт речи во время ответа/размышления ассистента = barge-in: гасим
        // ход и просим выходной пайплайн очистить уже отыгранное. Живого хода
        // может уже не быть (он завершился, но буфер ещё играет хвост, либо
        // попали в микроокно «_assistantSpeaking=true, _turnCts=null») — тогда
        // RemoteInterrupted поднимает ClearStaleOutputTail, зеркально ручному
        // InterruptOutputAsync. Для полностью простаивающего контура (нет хода
        // и буфер пуст) ни один путь interrupt не поднимает.
        if (_assistantSpeaking || _state == VoiceTransportState.Speaking)
        {
            if (!CancelActiveTurn($"barge_in:{source}"))
                ClearStaleOutputTail($"barge_in_tail:{source}");
        }
        else if (_state == VoiceTransportState.Thinking)
        {
            if (!CancelActiveTurn($"speech_onset:{source}"))
                ClearStaleOutputTail($"speech_onset_tail:{source}");
        }
        else
        {
            ClearStaleOutputTail($"stale_tail:{source}");
        }
    }

    /// <summary>PCM-хвост доигрывает вне живого хода (он кончился или попали в
    /// микроокно его finally): клирим выходной буфер тем же RemoteInterrupted,
    /// что и ручной interrupt. Без активного вывода — no-op.</summary>
    private void ClearStaleOutputTail(string reason)
    {
        if (!_assistantSpeaking
            && Environment.TickCount64 >= Volatile.Read(ref _outputBusyUntilTicks))
            return;
        EmitDiagnostic(VoiceDiagnosticSeverity.Debug, "transport",
            $"stale output tail cleared on speech onset ({reason})");
        RemoteInterrupted?.Invoke();
    }

    private void OnStageUtteranceRecognized(LocalCascadeSttStage.UtteranceRecognizedArgs args)
    {
        var turnId = NextTurnId();
        TranscriptDelta?.Invoke(new VoiceTranscriptEvent(
            VoiceTurnRole.User, args.Text, IsFinal: false, args.Source, turnId));

        var item = new TurnWorkItem(
            VoiceTurnRole.User,
            args.Source,
            args.Text,
            turnId,
            new ChunkInfoRef(args.Info.SpeechDurationSec, args.Info.EndpointLatencySec, args.Info.Reason));

        var writer = _turnQueue?.Writer;
        var queued = writer?.TryWrite(item) == true;
        if (writer != null && !queued)
        {
            // Очередь переполнена: реплику пользователя не теряем — выталкиваем
            // самый старый элемент, предпочтительно устаревший follow-up.
            if (_turnQueue?.Reader.TryRead(out var dropped) == true)
            {
                EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "transport",
                    dropped is FollowUpItem or DirectSpeechItem
                        ? "turn queue full: dropped stale follow-up"
                        : "turn queue full: dropped oldest user utterance");
                // Вытесненная user-реплика: её дельта уже показана, а процессор
                // её финал никогда не даст — закрываем субтитр сами, реплику
                // не прячем (для follow-up дельты не было — закрывать нечего).
                if (dropped is TurnWorkItem droppedTurn)
                    TranscriptCompleted?.Invoke(new VoiceTranscriptEvent(
                        droppedTurn.Role, droppedTurn.Text, IsFinal: true,
                        droppedTurn.Source, droppedTurn.TurnId));
                queued = writer.TryWrite(item);
            }
        }

        if (!queued)
        {
            // В очередь реплика не попала (переполнение даже после вытеснения
            // или очередь уже закрыта): дельта выше уже показана, а без финала
            // субтитр зависал бы «живым» навсегда. Завершаем её тем же
            // TranscriptCompleted, что дал бы процессор — реплика не скрыта,
            // порядок delta→final сохранён.
            EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "transport",
                writer != null
                    ? "turn queue full: user utterance dropped (finalized)"
                    : "turn queue unavailable: user utterance finalized");
            TranscriptCompleted?.Invoke(new VoiceTranscriptEvent(
                item.Role, item.Text, IsFinal: true, item.Source, item.TurnId));
        }
    }

    // ======================== context / tools ========================

    public Task SendTextContextAsync(string systemOrContextUpdate, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(systemOrContextUpdate)) return Task.CompletedTask;
        lock (_historyLock)
        {
            if (!_historyReady)
            {
                // История ещё не засеяна (Connecting) или уже разобрана
                // (Disconnected между сессиями): прямой Add в _history либо
                // стирался _history.Clear() при старте, либо висел мусором в
                // мёртвой сессии — в обоих случаях реплика чата терялась.
                // Буферим свежий хвост: drained при сидировании истории.
                while (_preStartContext.Count >= MaxPreStartContextUpdates)
                    _preStartContext.Dequeue();
                _preStartContext.Enqueue(systemOrContextUpdate);
                return Task.CompletedTask;
            }
            _history.Add(new LocalVoiceChatMessage("system", systemOrContextUpdate));
            PruneContextNotesLocked();
            TrimHistoryLocked();
        }
        return Task.CompletedTask;
    }

    public Task SubmitToolResultAsync(VoiceToolCallResult result, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);

        // Результат на ожидающий вызов → продолжает активный ход немедленно.
        // Снятие вейтера — в той же критической секции (_historyLock), что и
        // таймаут/прерывание в RunAssistantTurnAsync: иначе реальный результат,
        // доехавший в микроокно между истёкшим дедлайном и TryRemove таймаута,
        // терялся — в историю уходила синтетика dispatch_timeout.
        bool queue;
        string? dropReason = null;
        lock (_historyLock)
        {
            if (_pendingToolWaiters.TryRemove(result.CallId, out var waiter))
            {
                // TCS с RunContinuationsAsynchronously — TrySetResult не
                // выполняет продолжение хода на этом стеке, оно выйдет из
                // ожидания уже вне _historyLock.
                waiter.Completion.TrySetResult(result);
                return Task.CompletedTask;
            }
            // Вейтеров нет — вызов уже завершён, прерван или это отложенный
            // follow-up фоновой джобы. Здесь без стадии был двойной баг:
            // (1) поздний немедленный ack фонового вызова (диспетч доехал уже после
            //     прерывания хода) анонсировался как «фоновое поручение завершено»,
            //     CallId закрывался, а настоящий итог делегации потом гасился как
            //     stale → голосовая модель результата не получала вообще;
            // (2) тот же сценарий после потребленной синтетики прерывания.
            // Отличить их может только стадия (_openBgCalls) + метка
            // IsDeferredFollowUp на финальном результате.
            if (_closedToolCallIds.Contains(result.CallId))
            {
                dropReason = "already closed";
                queue = false;
            }
            else if (_openBgCalls.TryGetValue(result.CallId, out var stage)
                     && stage == BgCallStage.AwaitingAck
                     && !result.IsDeferredFollowUp)
            {
                if (result.IsError)
                {
                    // Поздний отказ фонового вызова — терминал, а не ack:
                    // отложенного итога уже не будет (delegation_rejected,
                    // таймаут диспетча), иначе CallId навсегда завис бы в
                    // AwaitingDeferred. Гасим и закрываем — в истории уже
                    // есть финал хода/turn_interrupted.
                    _openBgCalls.Remove(result.CallId);
                    _closedToolCallIds.Add(result.CallId);
                    dropReason = "late background error consumed, call closed";
                }
                else
                {
                    // Это поздний ack (или первый результат вызова после снятия
                    // вейтера): гасим и ждём настоящее завершение — в истории
                    // уже есть финал хода/turn_interrupted.
                    _openBgCalls[result.CallId] = BgCallStage.AwaitingDeferred;
                    dropReason = "late background ack consumed, awaiting deferred result";
                }
                queue = false;
            }
            else
            {
                // Финальный результат (AwaitingDeferred, либо сразу deferred
                // при несабмиченном ack) или внешний follow-up — мини-ход.
                _openBgCalls.Remove(result.CallId);
                _closedToolCallIds.Add(result.CallId);
                queue = true;
            }
        }
        if (!queue)
        {
            EmitDiagnostic(VoiceDiagnosticSeverity.Debug, "tool",
                $"tool result not queued: {result.ToolName} (call_id={result.CallId}, {dropReason})");
            return Task.CompletedTask;
        }

        // DirectSpeech: готовый бриф озвучивается напрямую TTS-насосом —
        // второй LLM-ход не нужен (немедленный слышимый итог, без дубля
        // «модель пересказывает свой же ack»). Контекст-заметка идёт с
        // элементом и попадёт в историю при обработке.
        var text = BuildFollowUpContext(result);
        object item = !string.IsNullOrWhiteSpace(result.DirectSpeech)
            ? new DirectSpeechItem(result.DirectSpeech, text, NextTurnId())
            : new FollowUpItem(text, NextTurnId());
        if (_turnQueue?.Writer.TryWrite(item) != true)
            EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "transport",
                $"turn queue full: follow-up '{result.ToolName}' dropped");
        return Task.CompletedTask;
    }

    private static string BuildFollowUpContext(VoiceToolCallResult result)
    {
        var sb = new StringBuilder(256);
        sb.Append("[Фоновое поручение завершено: ").Append(result.ToolName).Append("]\n");
        sb.Append(result.Output.ToJsonString());
        if (!string.IsNullOrWhiteSpace(result.FollowUpSpeechHint))
            sb.Append("\nПодсказка для голосового ответа: ").Append(result.FollowUpSpeechHint);
        else
            sb.Append("\nСообщи пользователю результат кратко, одной-двумя фразами.");
        return sb.ToString();
    }

    // ======================== interrupt ========================

    public Task InterruptOutputAsync(string reason, int? playedAudioMs = null, CancellationToken ct = default)
    {
        // Ручной interrupt от контроллера (кнопка, аудио-barge-in детектор):
        // отменяем активный ход и ВСЕГДА просим пайплайн стереть буферы —
        // отыгранный PCM-хвост может пережить CancellationTokenSource хода.
        var cancelled = CancelActiveTurn($"manual:{reason}");
        // При активном ходе RemoteInterrupted уже поднят внутри CancelActiveTurn;
        // без хода оповещаем сами — PCM-хвост может играть вне живого хода.
        if (!cancelled)
            RemoteInterrupted?.Invoke();
        return Task.CompletedTask;
    }

    /// <summary>Отменяет активный ход. true — ход был и отменён (interrupt уже поднят).</summary>
    private bool CancelActiveTurn(string reason)
    {
        var turn = _turnCts;
        if (turn == null || turn.IsCancellationRequested) return false;

        try { turn.Cancel(); } catch (ObjectDisposedException) { return false; }
        EmitDiagnostic(VoiceDiagnosticSeverity.Info, "turn", $"turn cancelled ({reason})");

        // Честный RemoteInterrupted: просим пайплайн немедленно стереть буферы,
        // даже если играл уже хвост фразы без активного стрима.
        RemoteInterrupted?.Invoke();
        FailPendingToolWaiters("turn_interrupted");
        return true;
    }

    private void FailPendingToolWaiters(string error)
    {
        foreach (var kv in _pendingToolWaiters)
        {
            // TryRemove объявляет out-значение nullable; при успешном удалении
            // словарь гарантирует фактический PendingToolWaiter.
            if (!_pendingToolWaiters.TryRemove(kv.Key, out var w))
                continue;
            bool markClosed = false;
            // Снятие вейтера и переход CallId — под _historyLock, в той же
            // критической секции, что и SubmitToolResultAsync/таймаут: иначе
            // результат, доехавший в микроокно «вейтер снят, CallId ещё не
            // закрыт», классифицировался бы как внешний follow-up (bogus
            // мини-ход «поручение завершено»).
            lock (_historyLock)
            {
                if (!_pendingToolWaiters.TryRemove(kv.Key, out w))
                    continue;
                // Фоновому вейтеру синтетический результат НЕ ставим: ack/итог
                // джобы ещё могут прийти (CancelAll в контроллере срывает только
                // саму работу на стопе, а при barge-in джоба живёт). Потребление
                // такого TCS превратило бы синтетику в «ack» и поздний реальный
                // ack съедал бы финальный результат. Ход, висящий на этом TCS,
                // всегда ждёт с ct — он и так обрывается отменой хода/сессии
                // (или 20-с таймаутом), и в finally дозакрывает вызов
                // turn_interrupted, оставив CallId открытым для отложенного
                // follow-up.
                markClosed = !IsBackgroundTool(w.ToolName);
                if (markClosed)
                    _closedToolCallIds.Add(kv.Key);
            }
            if (markClosed)
                w.Completion.TrySetResult(new VoiceToolCallResult(
                    kv.Key,
                    w.ToolName,
                    new JsonObject { ["error"] = error, ["message"] = "Voice turn was interrupted." },
                    IsError: true));
        }
    }


    // ======================== turn processing ========================

    private async Task TurnQueueLoopAsync()
    {
        var sessionCt = _sessionCts?.Token ?? CancellationToken.None;
        try
        {
            var queue = _turnQueue;
            if (queue == null) return; // Stop до первого чтения — штатный выход
            var reader = queue.Reader;
            while (await reader.WaitToReadAsync(sessionCt).ConfigureAwait(false))
            {
                while (reader.TryRead(out var item))
                {
                    sessionCt.ThrowIfCancellationRequested();
                    switch (item)
                    {
                        case TurnWorkItem u:
                            await ProcessUserUtteranceAsync(u, sessionCt).ConfigureAwait(false);
                            break;
                        case FollowUpItem f:
                            await ProcessFollowUpAsync(f, sessionCt).ConfigureAwait(false);
                            break;
                        case DirectSpeechItem d:
                            await ProcessDirectSpeechAsync(d, sessionCt).ConfigureAwait(false);
                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // стоп сессии — штатно
        }
        catch (Exception ex)
        {
            _logger?.Error("LocalCascade turn processor failed", ex, "Voice");
            EmitDiagnostic(VoiceDiagnosticSeverity.Error, "transport", $"turn processor crashed: {ex.Message}");
        }
    }

    private async Task ProcessUserUtteranceAsync(TurnWorkItem item, CancellationToken sessionCt)
    {
        TranscriptCompleted?.Invoke(new VoiceTranscriptEvent(
            item.Role, item.Text, IsFinal: true, item.Source, item.TurnId));

        // BB-079: финальная user-реплика может быть кастомной голосовой командой.
        // Гейт консультируем ПОСЛЕ TranscriptCompleted (контроллер уже сматчил
        // фразу и запустил dispatch инструмента), но ДО истории/LLM — реплика-
        // команда не должна попадать ни в чат-историю, ни в модель.
        if (item.Role == VoiceTurnRole.User &&
            item.Source != VoiceAudioSource.SystemLoopback &&
            FinalUserTurnInterceptor?.Invoke(item.Text) == true)
        {
            EmitDiagnostic(VoiceDiagnosticSeverity.Info, "voice-command",
                $"user turn consumed as voice command: \"{Truncate(item.Text, 60)}\"");
            return;
        }
        lock (_historyLock)
        {
            var text = item.Source == VoiceAudioSource.SystemLoopback
                ? $"[Собеседник/встреча] {item.Text}"
                : item.Text;
            // Начало активного хода: индекс запоминаем ДО add — весь ход
            // (user → assistant(tool_calls) → tool → ответ) защищён от
            // вытеснения, даже если системный контекст раздул историю.
            _activeTurnStartIndex = _history.Count;
            _history.Add(new LocalVoiceChatMessage("user", text));
            TrimHistoryLocked();
        }

        EmitDiagnostic(VoiceDiagnosticSeverity.Debug, "stt",
            $"user turn ({item.Source}): \"{Truncate(item.Text, 60)}\" " +
            $"[speech={item.Info.SpeechDurationSec:F1}s e2e+{item.Info.EndpointLatencySec:F2}s]",
            latencyMs: item.Info.EndpointLatencySec * 1000);

        try
        {
            await RunAssistantTurnAsync(item.TurnId, sessionCt).ConfigureAwait(false);
        }
        finally
        {
            lock (_historyLock) _activeTurnStartIndex = -1;
        }
    }

    private async Task ProcessFollowUpAsync(FollowUpItem item, CancellationToken sessionCt)
    {
        lock (_historyLock)
        {
            // То же для follow-up хода: system-триггер + весь цикл ответа
            // защищены от вытеснения до конца хода.
            _activeTurnStartIndex = _history.Count;
            _history.Add(new LocalVoiceChatMessage("system", item.Text));
            TrimHistoryLocked();
        }
        try
        {
            await RunAssistantTurnAsync(item.TurnId, sessionCt).ConfigureAwait(false);
        }
        finally
        {
            lock (_historyLock) _activeTurnStartIndex = -1;
        }
    }

    /// <summary>
    /// Мини-ход «озвучить готовый итог напрямую»: НИКАКОГО LLM-запроса — текст
    /// (<see cref="VoiceToolCallResult.DirectSpeech"/>, уже зачищен
    /// VoiceSpeechSanitizer на стороне инструмента) идёт в TTS-насос как есть.
    /// Итог поручения звучит немедленно и РОВНО один раз: ни второго вызова
    /// модели, ни пересказа ack'а, ни обращения к старому ходу. Barge-in
    /// сохранён — InterruptOutputAsync отменяет _turnCts, как у обычного хода.
    /// ContextNote пишется в историю до озвучки: модель знает исход джобы
    /// для следующих реплик, не переспрашивая итог.
    /// </summary>
    private async Task ProcessDirectSpeechAsync(DirectSpeechItem item, CancellationToken sessionCt)
    {
        lock (_historyLock)
        {
            _activeTurnStartIndex = _history.Count;
            _history.Add(new LocalVoiceChatMessage("system", item.ContextNote));
            TrimHistoryLocked();
        }

        var turnCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
        Interlocked.Exchange(ref _turnCts, turnCts);
        var ct = turnCts.Token;

        var phrases = Channel.CreateBounded<SpeechPhrase>(new BoundedChannelOptions(TtsPhraseBufferSize)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        var ttsPump = Task.Run(() => TtsPumpAsync(phrases, item.TurnId, ct), CancellationToken.None);
        try
        {
            SetState(VoiceTransportState.Thinking);
            // Последний рубеж санитарии тот же, что у ответа модели: срезаем
            // протечку служебной разметки и страж вывода — озвучивается
            // только чистый текст.
            var answer = LlmAnswerSanitizer.Sanitize(item.Text)?.Trim() ?? "";
            answer = _voiceOutputGuard.Scrub(answer)?.Trim() ?? "";
            if (answer.Length == 0) answer = EmptyAnswerFallback;
            await EnqueuePhraseAsync(phrases.Writer, answer, ct).ConfigureAwait(false);
            phrases.Writer.TryComplete();
            await ttsPump.ConfigureAwait(false);
            // История + транскрипт — ровно одна assistant-реплика, как у
            // обычного ответа: субтитры показывают произнесённую строку, а
            // следующий ход модели видит, ЧТО было сказано.
            CommitAssistantAnswer(answer, item.TurnId, new List<string>());
        }
        catch (OperationCanceledException)
        {
            // barge-in/стоп сессии — штатно, повторного озвучивания нет.
        }
        catch (ChannelClosedException ex)
        {
            var reason = ex.InnerException?.Message ?? ex.Message;
            _logger?.Warn($"LocalCascade direct speech: phrases channel closed — {reason}", "Voice");
            EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "tts", $"TTS interrupted direct speech: {reason}");
        }
        catch (Exception ex)
        {
            _logger?.Warn($"LocalCascade direct speech failed: {ex.Message}", "Voice");
            EmitDiagnostic(VoiceDiagnosticSeverity.Error, "tts", $"Direct speech failed: {ex.Message}");
        }
        finally
        {
            phrases.Writer.TryComplete();
            try { await ttsPump.ConfigureAwait(false); } catch { /* насос уже отчитался */ }
            Interlocked.Exchange(ref _turnCts, null);
            turnCts.Dispose();
            _chunker.Reset();
            _assistantSpeaking = false;
            lock (_historyLock) _activeTurnStartIndex = -1;
            if (_state is VoiceTransportState.Thinking or VoiceTransportState.Speaking)
                SetState(VoiceTransportState.Listening);
        }
    }

    /// <summary>
    /// Один ассистентский ход: цикл «LLM-стрим → tool_calls → повтор» до
    /// чистого текстового завершения. Озвучка идёт по ходу — фразы из
    /// чанкера улетают в TTS-насос, работающий параллельно со стримом.
    /// </summary>
    private async Task RunAssistantTurnAsync(string turnId, CancellationToken sessionCt)
    {
        var turnCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
        Interlocked.Exchange(ref _turnCts, turnCts);
        var ct = turnCts.Token;

        var phrases = Channel.CreateBounded<SpeechPhrase>(new BoundedChannelOptions(TtsPhraseBufferSize)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        var ttsPump = Task.Run(() => TtsPumpAsync(phrases, turnId, ct), CancellationToken.None);
        var reply = new StringBuilder();
        bool interrupted = false;
        // Usage агрегируем по ВСЕМ раундам хода (текст + tool-call повторы):
        // раньше переменная перезаписывалась и в отчёт уходил только
        // последний раунд — токены предыдущих запросов терялись.
        VoiceUsageReport? totalUsage = null;
        int round = 0;
        int totalReplyChars = 0;
        // BB-084: запас прочности против TPM-отказов (Groq 8000/мин). Полный
        // набор инструментов хода + флаг усечения истории поднимаем на уровень
        // метода — catch-фильтр не видит переменных внутри while-тела.
        var allTools = _tools;
        var turnTools = _tools;
        int tpmRetries = 0;
        int shrinkLastN = 0;

        // BB-086: «выживший» ответ после исчерпания лимита tool-раундов
        // запрашивается отдельным проходом БЕЗ деклараций инструментов —
        // модель физически не может вызвать tool ещё раз и обязана ответить
        // текстом (раньше «answering with what we have» было ложью: ход просто
        // break'ался, пользователь слушал тишину).
        bool toolLessSynthesisRequested = false;
        // Мягкий nudge «сворачивайся» за раунд до потолка — тоже только в
        // следующий запрос, не в историю (см. инъекцию в messages).
        bool wrapUpNudgePending = false;
        // Компактный след источников хода: «web_search("…"), web_fetch("url")» —
        // пишется system-заметкой ПОСЛЕ финального ответа (см.
        // CommitAssistantAnswer). Заметка — метаданные хода: уходит вместе
        // с ним при вытеснении (последний ход защищён) и подрезается до
        // MaxToolProvenanceNotes — источник последнего поиска при этом
        // всегда виден следующему ходу («на каком сайте ты нашёл?»).
        var turnProvenance = new List<string>();

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                SetState(VoiceTransportState.Thinking);

                List<LocalVoiceChatMessage> messages;
                lock (_historyLock)
                {
                    var snapshot = new List<LocalVoiceChatMessage>(_history);
                    messages = shrinkLastN > 0
                        ? ShrinkMessagesForTpm(snapshot, shrinkLastN)
                        : snapshot;
                }
                // Nudge-заметки — только в этот запрос (не в историю): иначе
                // «лимит инструментов исчерпан» жил бы в контексте вечно и
                // пугал модель от инструментов на всех последующих ходах.
                if (wrapUpNudgePending)
                    messages.Add(new LocalVoiceChatMessage("system", ToolWrapUpNudge));
                if (toolLessSynthesisRequested)
                    messages.Add(new LocalVoiceChatMessage("system", ToolExhaustedNudge));
                var toolCalls = new List<VoiceToolCallRequest>();
                // Usage одного LLM-запроса: провайдер шлёт его ОДИН раз, но
                // SSE-шлюзы могут дублировать usage-блок в нескольких чанках —
                // оставляем ПОСЛЕДНИЙ (внутри запроса это один счёт, суммировать
                // = задвоить токены). Сумма — только между раундами хода.
                VoiceUsageReport? roundUsage = null;
                string? finishReason = null;
                // Страховка головы ответа: если клиентский фильтр пропустил
                // служебный <think>/<|DSML-заголовок (сторонний SSE-шлюз с
                // собственной сегментацией), не пускаем CoT ни в reply,
                // ни в TTS-чанкер.
                var headFilter = new ServiceHeadFilter();

                await foreach (var ev in _llm.StreamChatAsync(_endpoint, messages,
                    toolLessSynthesisRequested ? Array.Empty<VoiceToolDeclaration>() : turnTools,
                    ct).ConfigureAwait(false))
                {
                    if (ev.TextDelta is { Length: > 0 } rawDelta)
                    {
                        var delta = headFilter.Apply(rawDelta);
                        if (delta is { Length: > 0 })
                        {
                            reply.Append(delta);
                            foreach (var phrase in _chunker.Push(delta))
                                await EnqueuePhraseAsync(phrases.Writer, phrase, ct).ConfigureAwait(false);
                        }
                    }
                    if (ev.ToolCall != null) toolCalls.Add(ev.ToolCall);
                    if (ev.Usage != null) roundUsage = ev.Usage;
                    if (ev.FinishReason != null) finishReason = ev.FinishReason;
                }

                // Запрос завершён — его usage (последний блок) идёт в общую
                // сумму хода; дубли внутри одного запроса уже сколлапсированы.
                if (roundUsage != null) totalUsage = AddUsage(totalUsage, roundUsage);

                // Финальный хвост ответа — в озвучку до закрытия канала фраз.
                var tail = _chunker.Flush();
                if (!string.IsNullOrWhiteSpace(tail))
                    await EnqueuePhraseAsync(phrases.Writer, tail, ct).ConfigureAwait(false);

                if (toolCalls.Count == 0)
                {
                    // Чистый текстовый ответ — ход завершён. Единая санитизация
                    // финала (та же, что в tool-loop OpenAiClient): срезает
                    // протечку <|DSML|>/CoT-преамбул; пустой/«маркер молчания»
                    // не попадает ни в историю, ни в транскрипт встречи.
                    var answer = LlmAnswerSanitizer.Sanitize(reply.ToString())?.Trim() ?? "";
                    // BB-081: убираем выжившие служебные предложения — неоттегованный
                    // CoT/саморефлексию и эхо инструкций. Если ничего не осталось,
                    // ответ трактуется как пустой (модель выдала только шум).
                    answer = _voiceOutputGuard.Scrub(answer)?.Trim() ?? "";
                    if (answer.Length > 0 && !LlmAnswerSanitizer.IsSilentMarkerAnswer(answer))
                    {
                        CommitAssistantAnswer(answer, turnId, turnProvenance);
                    }
                    else if (turnProvenance.Count > 0 && !toolLessSynthesisRequested)
                    {
                        // Инструменты отработали, а текст — пустой/«молчание»:
                        // ОДИН повтор синтеза без инструментов (принуждение к
                        // тексту). BB-086: пользователь не должен оставаться
                        // в мёртвой тишине после успешных вызовов.
                        toolLessSynthesisRequested = true;
                        EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "llm",
                            "empty assistant answer after tool calls — retrying tool-less synthesis");
                        reply.Clear();
                        _chunker.Reset();
                        continue;
                    }
                    else if (turnProvenance.Count > 0)
                    {
                        // И принудительная синтетика пуста/«молчит» — последний
                        // рубеж: озвучиваем честный короткий отказ, чтобы не было
                        // мёртвой тишины (запрос вопроса был явным).
                        EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "llm",
                            "empty assistant answer after tool-less synthesis — speaking fallback");
                        CommitAssistantAnswer(EmptyAnswerFallback, turnId, turnProvenance);
                        // Ответ коммитнут; длину стримнувшегося (но не
                        // озвученного) буфера учитываем в usage перед очисткой.
                        totalReplyChars += reply.Length;
                        reply.Clear();
                        try
                        {
                            await EnqueuePhraseAsync(phrases.Writer, EmptyAnswerFallback, ct)
                                .ConfigureAwait(false);
                        }
                        catch (ChannelClosedException)
                        {
                            // TTS-насос умер — причину уже отчитал catch хода.
                        }
                    }
                    break;
                }

                if (toolLessSynthesisRequested)
                {
                    // Инструменты не декларировались вообще, а модель всё равно
                    // вернула tool_calls — выполнять нечего, но молчать нельзя:
                    // тот же честный фолбэк, что и при пустой синтетике.
                    EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "tool",
                        "model emitted tool_calls in tool-less synthesis — speaking fallback");
                    CommitAssistantAnswer(EmptyAnswerFallback, turnId, turnProvenance);
                    totalReplyChars += reply.Length;
                    reply.Clear();
                    _chunker.Reset();
                    try
                    {
                        await EnqueuePhraseAsync(phrases.Writer, EmptyAnswerFallback, ct)
                            .ConfigureAwait(false);
                    }
                    catch (ChannelClosedException)
                    {
                    }
                    break;
                }

                // Ход с вызовами инструментов: сначала фиксируем assistant-сообщение
                // с tool_calls (часть ответа модели, текст может быть пустым).
                var calls = toolCalls.ToArray();
                lock (_historyLock)
                {
                    _history.Add(new LocalVoiceChatMessage(
                        "assistant",
                        reply.Length > 0 ? _voiceOutputGuard.Scrub(reply.ToString()) : null,
                        ToolCalls: calls));
                    foreach (var call in calls)
                        turnProvenance.Add(ToolCallSummary(call));
                    TrimHistoryLocked();
                }
                totalReplyChars += reply.Length;
                reply.Clear();
                _chunker.Reset();

                // Вейтеры регистрируются ДО поднятия ToolCallRequested — диспетч
                // контроллера может вернуть результат синхронно (регистрация после
                // события = потерянный результат и повисший ход).
                var waiters = new Task<VoiceToolCallResult>?[calls.Length];
                var callAnswered = new bool[calls.Length];
                try
                {
                    for (int i = 0; i < calls.Length; i++)
                    {
                        var tcs = new TaskCompletionSource<VoiceToolCallResult>(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        var isBg = IsBackgroundTool(calls[i].ToolName);
                        _pendingToolWaiters[calls[i].CallId] = new PendingToolWaiter(
                            tcs, calls[i].ToolName);
                        // Фоновый вызов сразу получает стадию AwaitingAck: если
                        // вейтер снимут прерыванием/таймаутом до прихода ack,
                        // SubmitToolResultAsync различит поздний ack и финальный
                        // follow-up (см. BgCallStage).
                        if (isBg)
                            lock (_historyLock)
                                _openBgCalls[calls[i].CallId] = BgCallStage.AwaitingAck;
                        waiters[i] = tcs.Task;
                    }

                    foreach (var call in calls)
                    {
                        EmitDiagnostic(VoiceDiagnosticSeverity.Info, "tool",
                            $"tool call: {call.ToolName} (call_id={call.CallId})");
                        // Unlike accepted background jobs, a public search belongs to this turn.
                        // An interrupt must stop unused query variants and settle an in-flight send.
                        ToolCallRequested?.Invoke(VoiceToolRegistry.UsesSearchTimeout(call.ToolName)
                            ? call with { TurnCancellation = ct }
                            : call);
                    }

                    for (int i = 0; i < calls.Length; i++)
                    {
                        var timeoutResult = false;
                        VoiceToolCallResult result;
                        try
                        {
                            var waitTimeout = VoiceToolRegistry.UsesSearchTimeout(calls[i].ToolName)
                                ? SearchResultWaitTimeout : ToolResultWaitTimeout;
                            result = await waiters[i]!.WaitAsync(waitTimeout, ct).ConfigureAwait(false);
                        }
                        catch (TimeoutException)
                        {
                            // Снятие вейтера и закрытие CallId — одна критическая
                            // секция с путём результата SubmitToolResultAsync
                            // (там TryRemove+TrySetResult тоже под _historyLock).
                            // Иначе реальный результат, доехавший в микроокно
                            // между истёкшим дедлайном и нашим TryRemove, терялся:
                            // в историю шла синтетика dispatch_timeout, а его
                            // самого потом гасил «already closed».
                            var racedResult = false;
                            lock (_historyLock)
                            {
                                if (waiters[i]!.IsCompletedSuccessfully)
                                {
                                    // Дедлайн истёк, но результат успел попасть
                                    // в TCS до нашего снятия — забираем его
                                    // как настоящий (wasReal), синтетику не
                                    // подменяем.
                                    result = waiters[i]!.Result;
                                    racedResult = true;
                                }
                                else
                                {
                                    if (_pendingToolWaiters.TryRemove(calls[i].CallId, out var timedOut))
                                    {
                                        // Таймаут синхронного/inline вызова —
                                        // терминал: отложенного итога у него нет,
                                        // CallId закрываем. Фоновый остаётся
                                        // AwaitingAck — его настоящий ack/итог
                                        // ещё может прийти.
                                        if (!IsBackgroundTool(timedOut.ToolName))
                                            _closedToolCallIds.Add(calls[i].CallId);
                                    }
                                    // else: вейтер уже снят другим путём
                                    // (прерывание хода) и результата не будет —
                                    // синтетика всё равно нужна.
                                    timeoutResult = true;
                                    result = new VoiceToolCallResult(
                                        calls[i].CallId, calls[i].ToolName,
                                        new JsonObject { ["error"] = "dispatch_timeout", ["message"] = "Tool dispatch did not return a result." },
                                        IsError: true);
                                }
                            }
                            if (!racedResult)
                                EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "tool",
                                    $"tool result timeout: {calls[i].ToolName}");
                        }

                        callAnswered[i] = true;
                        lock (_historyLock)
                        {
                            // Синтетический результат локального таймаута — НЕ
                            // реальный ответ диспетча: стадию фонового вызова он
                            // не двигает (настоящий ack может ещё прийти поздно).
                            var wasReal = !timeoutResult;
                            if (wasReal && (result.IsDeferredFollowUp || result.IsError))
                            {
                                // Финальный результат фонового вызова потреблён
                                // вейтером (по контракту его не может обойти ack,
                                // но метку страхуем) — либо реальный отказ.
                                // Закрываем CallId: отложенных ответов больше нет.
                                _openBgCalls.Remove(result.CallId);
                                _closedToolCallIds.Add(result.CallId);
                            }
                            else if (wasReal && result.NonBlocking)
                            {
                                // Немедленный ack фонового инструмента
                                // (delegate_to_main_llm): CallId остаётся
                                // открытым, ждём отложенное завершение — оно
                                // придёт через SubmitToolResultAsync мини-ходом.
                                _openBgCalls[result.CallId] = BgCallStage.AwaitingDeferred;
                            }
                            else if (wasReal)
                            {
                                _closedToolCallIds.Add(result.CallId);
                            }
                            _history.Add(new LocalVoiceChatMessage(
                                "tool", ClampToolResultForHistory(result.Output.ToJsonString()),
                                ToolCallId: result.CallId, ToolName: result.ToolName));
                            TrimHistoryLocked();
                        }
                    }

                    // Продолжение хода — следующим запросом: история идёт в LLM
                    // как есть по стандарту Chat Completions
                    // (assistant(tool_calls) → tool(tool_call_id) → … → LLM).
                    // Синтетическая user-реплика между tool-ответами и запросом
                    // ломала связку и провоцировала deepseek-v4.1-flash на
                    // повторные tool_calls до лимита цикла; стиль подачи
                    // результатов задан системной инструкцией на старте.
                }
                finally
                {
                    // Инвариант API: assistant с tool_calls обязан идти со своими
                    // tool-сообщениями. Прерывание (barge-in/стоп) до ответа
                    // вейтеров оставляло «висячие» tool_calls — следующий запрос
                    // к LLM такой историей отвергается (400). Дозакрываем хвост
                    // ошибками: поздние реальные результаты по этим CallId будут
                    // отброшены в SubmitToolResultAsync (см. _closedToolCallIds).
                    for (int i = 0; i < calls.Length; i++)
                    {
                        if (callAnswered[i]) continue;
                        lock (_historyLock)
                        {
                            _pendingToolWaiters.TryRemove(calls[i].CallId, out _);
                            if (IsBackgroundTool(calls[i].ToolName))
                            {
                                // Фоновой инструмент может ещё прислать ack/итог —
                                // CallId не закрываем и стадию не откатываем:
                                // TryAdd сохраняет AwaitingDeferred от позднего
                                // ack, а проверка _closedToolCallIds не воскрешает
                                // id, уже закрытый приехавшим deferred-итогом.
                                if (!_closedToolCallIds.Contains(calls[i].CallId))
                                    _openBgCalls.TryAdd(calls[i].CallId, BgCallStage.AwaitingAck);
                            }
                            else
                            {
                                _closedToolCallIds.Add(calls[i].CallId);
                            }
                            _history.Add(new LocalVoiceChatMessage(
                                "tool",
                                new JsonObject { ["error"] = "turn_interrupted", ["message"] = "Voice turn was interrupted." }.ToJsonString(),
                                ToolCallId: calls[i].CallId, ToolName: calls[i].ToolName));
                            TrimHistoryLocked();
                        }
                    }
                }

                if (++round == MaxToolCallRounds - 1)
                {
                    // За раунд до потолка — мягкое напоминание сворачиваться:
                    // у модели ещё есть шанс осмысленно закончить самой.
                    wrapUpNudgePending = true;
                    EmitDiagnostic(VoiceDiagnosticSeverity.Debug, "tool",
                        "tool-call wrap-up nudge: one round left before forced synthesis");
                }
                else if (round >= MaxToolCallRounds)
                {
                    // Жёсткий потолок: ход НЕ обрываем молча — следующий проход
                    // идёт без деклараций tools, модель обязана ответить текстом
                    // (BB-086: «answering with what we have» без самого ответа
                    // давало 11 секунд тишины в логах 2.54.0).
                    wrapUpNudgePending = false;
                    toolLessSynthesisRequested = true;
                    EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "tool",
                        $"tool-call loop limit ({MaxToolCallRounds}) reached — forcing tool-less synthesis");
                }
            }
        }
        catch (HttpRequestException hre) when (IsTokenLimitRejection(hre) && tpmRetries < 2)
        {
            // HTTP 413 / «tokens per minute» / «Request too large»: ход не
            // валим — сжимаемся и повторяем. Первая попытка: узкий набор
            // ключевых инструментов + последние 2 диалоговых хода истории;
            // повторный 413 — вообще без инструментов (ответ идёт текстом).
            tpmRetries++;
            turnTools = PrepareTools(allTools, tpmRetries == 1 ? LowTpmToolLimit : 0,
                compactDescriptions: true);
            shrinkLastN = tpmRetries == 1 ? 2 : 4;
            EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "llm",
                $"TPM rejection ({Truncate(hre.Message, 120)}) — retry #{tpmRetries}: tools={turnTools.Count}, history≤{shrinkLastN} msgs");
            _logger?.Warn(
                $"LocalCascade TPM retry #{tpmRetries}: tools={turnTools.Count}, history≤{shrinkLastN}, cause={Truncate(hre.Message, 160)}",
                "Voice");
            reply.Clear();
            _chunker.Reset();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !sessionCt.IsCancellationRequested)
        {
            interrupted = true;
        }
        catch (OperationCanceledException)
        {
            interrupted = true; // стоп сессии
        }
        catch (ChannelClosedException ex)
        {
            // Насос фраз завершил writer из-за TTS-ошибки (модель не найдена /
            // прогрев упал): WriteAsync в EnqueuePhraseAsync падает
            // ChannelClosedException, реальная причина — в InnerException
            // (TryComplete(ex) в TtsPumpAsync). Голое «The channel has been
            // closed» прячет настоящий диагноз («модель не ответила»):
            // выводим inner-причину, без неё — само сообщение.
            var reason = ex.InnerException?.Message ?? ex.Message;
            _logger?.Warn($"LocalCascade turn: phrases channel closed — {reason}", "Voice");
            EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "tts", $"TTS interrupted turn: {reason}");
        }
        catch (Exception ex)
        {
            _logger?.Warn($"LocalCascade LLM turn failed: {ex.Message}", "Voice");
            // HTTP-ошибку от LLM показываем диагностично (код + суть, без
            // мусора провайдера): 401/403 ключ, 413/429 лимит, 400 параметр.
            EmitDiagnostic(VoiceDiagnosticSeverity.Error, "llm",
                $"LLM turn failed: {DescribeLlmError(ex)}");
        }

        finally
        {
            phrases.Writer.TryComplete();
            try { await ttsPump.ConfigureAwait(false); } catch { /* насос уже отчитался */ }
            Interlocked.Exchange(ref _turnCts, null);
            turnCts.Dispose();
            _chunker.Reset();
            _assistantSpeaking = false;

            if (interrupted && reply.Length > 0)
            {
                // Обрезанный ответ остаётся в истории с маркером — модель видит,
                // что фраза была прервана, и не повторит её дословно.
                var partial = (_voiceOutputGuard.Scrub(reply.ToString()) ?? "").Trim();
                if (partial.Length > 0)
                {
                    lock (_historyLock)
                    {
                        _history.Add(new LocalVoiceChatMessage("assistant", partial + " [прервано]"));
                        if (turnProvenance.Count > 0)
                            AppendProvenanceNoteLocked(turnProvenance);
                        TrimHistoryLocked();
                    }
                }
            }

            if (totalUsage != null)
                EmitUsageReport(totalUsage, totalReplyChars + reply.Length);

            if (_state is VoiceTransportState.Thinking or VoiceTransportState.Speaking)
                SetState(VoiceTransportState.Listening);
        }
    }

    // ── BB-084: TPM-экономика low-quota эндпоинтов (Groq free-tier и т.п.) ──

    /// <summary>Сколько деклараций инструментов удерживаем под жёстким TPM:
    /// тир-0/1 <see cref="VoiceToolPriority"/> (маршрутизация + экран + браузер).</summary>
    internal const int LowTpmToolLimit = 12;

    /// <summary>Эндпоинт с жёстким per-minute токенным лимитом (Groq free-tier:
    /// 8000 TPM — полный каталог + история сразу упираются в HTTP 413).</summary>
    internal static bool IsLowTpmEndpoint(string? baseUrl)
        => !string.IsNullOrEmpty(baseUrl)
            && baseUrl.Contains("api.groq.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>Отказ провайдера из-за объёма запроса (не из-за rate-частоты):
    /// HTTP 413 либо 429 с явным текстом про токенный лимит/размер контекста.</summary>
    internal static bool IsTokenLimitRejection(HttpRequestException ex)
    {
        var status = ex.StatusCode;
        if (status == HttpStatusCode.RequestEntityTooLarge) return true; // 413
        if (status == (HttpStatusCode)429) return IsTokenLimitMessage(ex.Message);
        return false;
    }

    /// <summary>Текст ошибки говорит именно о токенах/контексте, а не о
    /// частоте запросов (plain 429 «rate limit» без этих маркеров — НЕ retry).</summary>
    internal static bool IsTokenLimitMessage(string? message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        return message.Contains("rate_limit_exceeded", StringComparison.OrdinalIgnoreCase)
            || message.Contains("request too large", StringComparison.OrdinalIgnoreCase)
            || message.Contains("tokens per minute", StringComparison.OrdinalIgnoreCase)
            || message.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase)
            || message.Contains("TPM", StringComparison.Ordinal);
    }

    /// <summary>Срез деклараций под TPM-бюджет: приоритет
    /// <see cref="VoiceToolPriority.Prioritized"/> (или порядок списка, если
    /// приоритетный слой недоступен), <paramref name="maxCount"/> ≤ 0 →
    /// инструментов нет вообще. <paramref name="compactDescriptions"/>
    /// укорачивает описания самих инструментов (≤120 симв.) и параметров в
    /// JSON-схеме (≤90 симв.) — имена параметров, enum и required не трогаем,
    /// иначе модель ломает аргументы вызова.</summary>
    internal static IReadOnlyList<VoiceToolDeclaration> PrepareTools(
        IReadOnlyList<VoiceToolDeclaration> tools, int maxCount, bool compactDescriptions)
    {
        IReadOnlyList<VoiceToolDeclaration> selected =
            maxCount <= 0
                ? Array.Empty<VoiceToolDeclaration>()
                : VoiceToolPriority.Prioritized(tools, maxCount);
        if (!compactDescriptions || selected.Count == 0)
            return selected;
        var compacted = new List<VoiceToolDeclaration>(selected.Count);
        foreach (var t in selected)
            compacted.Add(t with
            {
                Description = Shorten(t.Description, 120),
                ParametersJsonSchema = CompactSchema(t.ParametersJsonSchema),
            });
        return compacted;
    }

    /// <summary>Копия JSON-схемы с укороченными description (≤90 симв.) на всех
    /// уровнях — структура/типы/enum/required сохранены полностью.</summary>
    private static JsonObject CompactSchema(JsonObject schema)
    {
        var clone = schema.DeepClone().AsObject();
        ShortenSchemaDescriptions(clone);
        return clone;
    }

    private static void ShortenSchemaDescriptions(JsonObject obj)
    {
        if (obj["description"] is JsonValue v && v.TryGetValue<string>(out var s))
            obj["description"] = Shorten(s, 90);
        foreach (var (_, node) in obj)
        {
            switch (node)
            {
                case JsonObject o: ShortenSchemaDescriptions(o); break;
                case JsonArray a:
                    foreach (var item in a)
                        if (item is JsonObject io) ShortenSchemaDescriptions(io);
                    break;
            }
        }
    }

    private static string Shorten(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>Экстренное усечение истории после TPM-отказа: system-инструкция
    /// (если первое сообщение) + последние <paramref name="keepLastN"/> реплик.
    /// Хвост никогда не начинается с сироты tool-сообщения — при срезе внутри
    /// пары assistant(tool_calls)→tool дотягиваем вызывающее assistant-сообщение,
    /// иначе OpenAI-совместимый API отвергнет историю (400 orphan tool_call).</summary>
    internal static List<LocalVoiceChatMessage> ShrinkMessagesForTpm(
        IReadOnlyList<LocalVoiceChatMessage> messages, int keepLastN)
    {
        if (keepLastN <= 0 || messages.Count == 0)
            return new List<LocalVoiceChatMessage>(messages);

        int start = messages[0].Role == "system" ? 1 : 0;
        int tail = messages.Count - start;
        if (tail <= keepLastN)
            return new List<LocalVoiceChatMessage>(messages);

        int cut = messages.Count - keepLastN;
        // Срез попал в середину tool-блока: идём влево до assistant(tool_calls),
        // держа пару целиком (может превысить keepLastN на пару сообщений).
        while (cut > start && messages[cut].Role == "tool")
            cut--;

        var result = new List<LocalVoiceChatMessage>(1 + (messages.Count - cut));
        if (start == 1) result.Add(messages[0]);
        for (int i = cut; i < messages.Count; i++) result.Add(messages[i]);
        return result;
    }

    /// <summary>Понятное пользователю описание отказа LLM: HTTP-код переведён
    /// в причину (ключ/модель/лимит), внутренние ошибки отдаём как есть.</summary>
    internal static string DescribeLlmError(Exception ex)
    {
        if (ex is HttpRequestException http)
        {
            var status = http.StatusCode;
            if (status == HttpStatusCode.RequestEntityTooLarge ||
                (status == (HttpStatusCode)429 && IsTokenLimitMessage(http.Message)))
                return "Провайдер отклонил запрос по лимиту токенов (TPM/размер контекста): " +
                    Truncate(http.Message, 160);
            return status switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    "Ошибка авторизации у провайдера LLM — проверьте API-ключ в настройках голоса.",
                HttpStatusCode.NotFound =>
                    "Модель или URL не найдены у провайдера LLM — проверьте BaseUrl и имя модели.",
                (HttpStatusCode)429 =>
                    "Превышен лимит запросов провайдера LLM — подождите или снизьте нагрузку.",
                _ => http.Message,
            };
        }
        return ex.Message;
    }

    /// <summary>Коммит финального ответа ассистента: в историю + транскрипт.
    /// Перед ответом складывает компактную provenance-заметку использованных
    /// инструментов (system — вытесняется вместе со своим ходом, хвост заметок
    /// подрезан до MaxToolProvenanceNotes), чтобы следующий ход помнил
    /// источники («на каком сайте ты нашёл?»).</summary>
    private void CommitAssistantAnswer(string answer, string turnId, List<string> turnProvenance)
    {
        lock (_historyLock)
        {
            if (turnProvenance.Count > 0)
                AppendProvenanceNoteLocked(turnProvenance);
            _history.Add(new LocalVoiceChatMessage("assistant", answer));
            TrimHistoryLocked();
        }
        TranscriptCompleted?.Invoke(new VoiceTranscriptEvent(
            VoiceTurnRole.Assistant, answer, IsFinal: true,
            Source: null, turnId));
    }

    /// <summary>Схлопывает собранные за ход вызовы в одну заметку
    /// «[Инструменты использованы: web_search("…"), web_fetch("url")]» и
    /// обрезает хвост накопленных заметок до <see cref="MaxToolProvenanceNotes"/>.
    /// Только под _historyLock.</summary>
    private void AppendProvenanceNoteLocked(List<string> summaries)
    {
        var text = string.Concat(ToolProvenancePrefix, string.Join(", ", summaries), "]");
        if (text.Length > 512)
            text = string.Concat(text.AsSpan(0, 512), "…]");
        _history.Add(new LocalVoiceChatMessage("system", text));
        PruneToolProvenanceNotesLocked();
    }

    /// <summary>Provenance-заметки живут как system и вытесняются ВМЕСТЕ со
    /// своим ходом; поверх этого хвост держим не длиннее MaxToolProvenanceNotes —
    /// иначе при защищённом накоплении заметки жили бы вечно. Только под
    /// _historyLock.</summary>
    private void PruneToolProvenanceNotesLocked()
    {
        var count = 0;
        for (var i = _history.Count - 1; i >= 0; i--)
        {
            var m = _history[i];
            if (m.Role != "system" ||
                m.Content?.StartsWith(ToolProvenancePrefix, StringComparison.Ordinal) != true)
                continue;
            if (++count > MaxToolProvenanceNotes)
                _history.RemoveAt(i);
        }
    }

    /// <summary>True — это provenance-заметка хода (system с маркером):
    /// вытесняется вместе с ходом, а не «бесплатный контекст», как обычные
    /// system-сообщения (<see cref="SendTextContextAsync"/>).</summary>
    private static bool IsToolProvenanceNote(string? content)
        => content?.StartsWith(ToolProvenancePrefix, StringComparison.Ordinal) == true;

    /// <summary>Компактное описание вызова для provenance-заметки:
    /// «web_fetch("https://www.cbr.ru/scripts/XML_daily.asp")» — строковые
    /// значения аргументов (query/url/…) собираем через запятую, длинные режем.
    /// Аккуратно ограничено: заметка — след источника, а не дубль аргументов.</summary>
    private static string ToolCallSummary(VoiceToolCallRequest call)
    {
        var sb = new StringBuilder(96);
        sb.Append(call.ToolName).Append('(');
        var added = false;
        if (call.Arguments.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in call.Arguments.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String) continue;
                var v = p.Value.GetString();
                if (string.IsNullOrWhiteSpace(v)) continue;
                if (added) sb.Append(", ");
                sb.Append('"').Append(Truncate(v, 160)).Append('"');
                added = true;
                if (sb.Length > 360) break;
            }
        }
        if (!added && call.Arguments.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            sb.Append(Truncate(call.Arguments.GetRawText(), 160));
        return sb.Append(')').ToString();
    }

    /// <summary>Верхняя граница одного tool-результата в истории. Полный вывод
    /// web_fetch/web_search раздувал диалоговую часть сверх бюджета вытеснения,
    /// и следующая реплика пользователя выкидывала предыдущий ход ЦЕЛИКОМ —
    /// модель теряла сам факт поиска и источник (BB-086). Головы результата
    /// хватает для устного ответа, а URL/имена живут и в аргументах вызова.</summary>
    internal static string ClampToolResultForHistory(string json)
    {
        if (json.Length <= MaxToolResultHistoryChars) return json;
        return json.Substring(0, MaxToolResultHistoryChars) +
            "\n…[truncated для голосовой истории]";
    }

    private readonly record struct SpeechPhrase(string Plain, string? Prosody);

    private async Task EnqueuePhraseAsync(ChannelWriter<SpeechPhrase> writer, string phrase, CancellationToken ct)
    {
        var clean = _speechSanitizer.SanitizeForTts(phrase);
        if (string.IsNullOrWhiteSpace(clean)) return;
        // BB-081: последний рубеж перед TTS — режем неоттегованный CoT,
        // саморефлексию модели и дословное эхо системных инструкций, которое
        // прошло мимо SSE-фильтра и ServiceHeadFilter.
        clean = _voiceOutputGuard.ScrubForSpeech(clean) ?? "";
        if (clean.Length == 0) return;
        string? prosody = null;
        if (SileroV56Text.HasProsodyMarkup(phrase))
        {
            var marked = VoiceSpeechSanitizer.Sanitize(phrase, preserveStress: true);
            // Markup may annotate only the exact text that survived both output guards.
            if (marked != clean && SileroV56Text.UnmarkProsody(marked) == clean) prosody = marked;
        }
        await writer.WriteAsync(new SpeechPhrase(clean, prosody), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Насос озвучки: фразы → TTS-стрим → PCM-чанки наружу. Живёт внутри хода:
    /// отмена хода обрывает синтез на текущем чанке, канал фраз умирает с ходом —
    /// старые фразы в следующий ход не протекают. Насос — единственный читатель
    /// канала: при ненормальном выходе (нет конфига/ошибка синтеза) он обязан
    /// завершить writer — иначе EnqueuePhraseAsync повис бы на полном буфере
    /// навсегда и уронил бы весь turn processor.
    /// </summary>
    private async Task TtsPumpAsync(Channel<SpeechPhrase> phrases, string turnId, CancellationToken ct)
    {
        try
        {
            while (await phrases.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (phrases.Reader.TryRead(out var phrase))
                {
                    ct.ThrowIfCancellationRequested();
                    var cfg = _localConfigSnapshot;
                    if (cfg == null)
                    {
                        // Без снапшота конфига синтез невозможен — выходим;
                        // finally ниже закроет writer, и ход завершится ошибкой,
                        // а не повиснет на полном буфере фраз.
                        EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "tts",
                            "local config snapshot missing — TTS pump exiting, turn will end with error");
                        return;
                    }

                    var first = true;
                    await foreach (var chunk in _tts.SynthesizeStreamingAsync(phrase.Plain, cfg, phrase.Prosody, ct).ConfigureAwait(false))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!_assistantSpeaking)
                        {
                            _assistantSpeaking = true;
                            if (_state == VoiceTransportState.Thinking)
                                SetState(VoiceTransportState.Speaking);
                        }
                        AudioOutputReceived?.Invoke(new VoiceAudioOutputChunk(
                            chunk.Pcm16Mono,
                            chunk.SampleRateHz,
                            VoicePcmResampler.RmsPcm16(chunk.Pcm16Mono.Span),
                            ResponseId: turnId)
                        {
                            SpokenText = chunk.SpokenText,
                            TrailingSilenceMs = chunk.TrailingSilenceMs,
                            SpeechCancellation = ct,
                        });
                        // Серийная модель выходного буфера: чанк доиграет не
                        // раньше, чем кончится очередь перед ним. Дедлайн идёт
                        // на ClearStaleOutputTail — speech onset после конца
                        // хода чистит ещё играющий хвост, а не стреляет в
                        // пустой пайплайн.
                        if (chunk.SampleRateHz > 0)
                        {
                            var now = Environment.TickCount64;
                            var chunkMs = (long)Math.Ceiling(chunk.Pcm16Mono.Length * 500.0 / chunk.SampleRateHz);
                            Volatile.Write(ref _outputBusyUntilTicks,
                                Math.Max(Volatile.Read(ref _outputBusyUntilTicks), now) + chunkMs);
                        }
                        first = false;
                    }
                    if (first)
                        EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "tts",
                            "TTS produced no audio for a nonempty phrase");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // прервание хода — штатно: writer уже закрыт ходом (или будет
            // закрыт в его finally), ничего дополнительно не делаем.
        }
        catch (Exception ex)
        {
            _logger?.Warn($"LocalCascade TTS pump failed: {ex.Message}", "Voice");
            EmitDiagnostic(VoiceDiagnosticSeverity.Error, "tts", $"TTS failed: {ex.Message}");
            // Writer завершаем с самой ошибкой: ожидающий WriteAsync хода
            // разблокируется ChannelClosedException (InnerException = ex) и
            // ход выйдет диагностикой, а не зависнет.
            phrases.Writer.TryComplete(ex);
        }
        finally
        {
            // Любой ненормальный выход без отмены хода (ранний return, сбой до
            // catch) обязан закрыть writer — иначе WriteAsync в EnqueuePhraseAsync
            // ждал бы буфер, который больше никто не читает. Штатная отмена
            // (ct запрошена) ничего не делает: EnqueuePhraseAsync выходит по
            // OCE, а завершение канала остаётся за finally хода.
            if (!ct.IsCancellationRequested)
                phrases.Writer.TryComplete();
        }
    }

    // ======================== helpers ========================

    private void EmitUsageReport(VoiceUsageReport provider, int replyChars)
    {
        // Локальный каскад: денежная стоимость ноль, но токены считаем для
        // прозрачности. Если провайдер usage не вернул — отдаём оценку с
        // честным флагом UsageReported=false (NA, а не «0 потрачено»).
        var report = provider.UsageReported
            ? provider
            : provider with
            {
                InputTextTokens = Math.Max(provider.InputTextTokens, EstimateHistoryTokens()),
                OutputTextTokens = Math.Max(provider.OutputTextTokens, EstimateTokens(replyChars)),
                UsageReported = false,
            };
        UsageReported?.Invoke(report);
    }

    /// <summary>Сумма usage по раундам одного хода: токены складываем,
    /// SessionSeconds берём максимальные, UsageReported — только если
    /// все раунды репортили (иначе фолбэк в EmitUsageReport остаётся
    /// честным «не репортил»).</summary>
    private static VoiceUsageReport AddUsage(VoiceUsageReport? acc, VoiceUsageReport next)
        => acc is null
            ? next
            : new VoiceUsageReport(
                acc.InputTextTokens + next.InputTextTokens,
                acc.OutputTextTokens + next.OutputTextTokens,
                acc.InputAudioTokens + next.InputAudioTokens,
                acc.OutputAudioTokens + next.OutputAudioTokens,
                Math.Max(acc.SessionSeconds, next.SessionSeconds),
                acc.UsageReported && next.UsageReported,
                acc.InputCachedTextTokens + next.InputCachedTextTokens);

    private int EstimateHistoryTokens()
    {
        lock (_historyLock)
        {
            int chars = 0;
            foreach (var m in _history) chars += m.Content?.Length ?? 0;
            return EstimateTokens(chars);
        }
    }

    private static int EstimateTokens(int chars) => (int)Math.Ceiling(chars / EstimatedCharsPerToken);

    /// <summary>Инструмент объявлен фоновым: немедленный ack — не финальный
    /// результат, отложенный итог придёт отдельным follow-up.</summary>
    private bool IsBackgroundTool(string toolName)
    {
        foreach (var t in _tools)
            if (string.Equals(t.Name, toolName, StringComparison.Ordinal))
                return t.ExecutionMode == VoiceToolExecutionMode.AsyncBackgroundWithFollowUp;
        return false;
    }

    /// <summary>Режет ДИАЛОГОВУЮ историю до бюджета. Бюджет считается только по
    /// диалоговым сообщениям (user/assistant/tool): system[0]-инструкции и
    /// контекстные заметки SendTextContextAsync в стоимость не входят и сами не
    /// вытесняются (раньше раздутый system[0] мгновенно выкидывал свежий вопрос
    /// пользователя — BB-081). Активный ход (<see cref="_activeTurnStartIndex"/>)
    /// защищён целиком: посреди цикла user → assistant(tool_calls) → tool → ответ
    /// ничего не выбрасывается. Вне хода защищён ПОСЛЕДНИЙ ход (его могло
    /// «раздуть» сверх бюджета — выкидывать свежий вопрос нельзя). Старые ходы
    /// вытесняются целиком — история никогда не начинается с сироты
    /// assistant/tool.</summary>
    private void TrimHistoryLocked()
    {
        int budget = Math.Max(1024, _contextBudgetTokens) * (int)EstimatedCharsPerToken;

        while (DialogueCharsLocked() > budget)
        {
            int protectFrom = _activeTurnStartIndex >= 0
                ? Math.Clamp(_activeTurnStartIndex, 1, _history.Count)
                : FindLastUserOrFollowUpIndexLocked();

            int idx = -1;
            for (int i = 1; i < protectFrom; i++)
            {
                // system[0] и контекстные заметки — не трогаем; provenance-заметка
                // (ToolProvenancePrefix) — метаданные хода и уходит ВМЕСТЕ с ним.
                if (_history[i].Role == "system" &&
                    !IsToolProvenanceNote(_history[i].Content)) continue;
                idx = i;
                break;
            }
            if (idx < 0) break; // вытеснять больше нечего (активный/последний ход может быть жирнее бюджета)

            int drop;
            if (_history[idx].Role == "user")
            {
                // Завершённый ход удаляем ЦЕЛИКОМ: user + все подряд следующие
                // assistant/tool вплоть до protectFrom или до следующей границы
                // хода (user/system) — иначе останутся сироты tool-ответов.
                drop = 1;
                while (idx + drop < protectFrom &&
                       (_history[idx + drop].Role is "assistant" or "tool" ||
                        IsToolProvenanceNote(_history[idx + drop].Content)))
                    drop++;
            }
            else
            {
                // Страховка: сиротый assistant/tool (пользователь уже ушёл) —
                // режем вместе со своими tool-ответами.
                drop = 1;
                while (idx + drop < protectFrom && _history[idx + drop].Role == "tool")
                    drop++;
            }

            _history.RemoveRange(idx, drop);
            if (_activeTurnStartIndex > idx)
                _activeTurnStartIndex = Math.Max(1, _activeTurnStartIndex - drop);
        }
    }

    /// <summary>Индекс начала последнего ПОЛЬЗОВАТЕЛЬСКОГО или follow-up хода
    /// (защищённый хвост при вытеснении вне активного хода). Follow-up ход —
    /// system-сообщение «[Фоновое поручение завершено: …]». Ни одного хода
    /// ещё не было — 1 (история из одних контекстных заметок не трогается,
    /// она и так бесплатна).</summary>
    private int FindLastUserOrFollowUpIndexLocked()
    {
        for (int i = _history.Count - 1; i >= 1; i--)
        {
            var m = _history[i];
            if (m.Role == "user" ||
                (m.Role == "system" && m.Content != null &&
                 m.Content.StartsWith("[Фоновое поручение завершено", StringComparison.Ordinal)))
                return i;
        }
        return 1;
    }

    /// <summary>Стоимость истории в символах ТОЛЬКО для диалоговых сообщений:
    /// system-инструкции [0] и контекстные заметки в бюджет вытеснения не входят
    /// (тест ContextUpdate_PersistsInHistory_AndCostsNothing).</summary>
    private int DialogueCharsLocked()
    {
        int chars = 0;
        for (int i = 1; i < _history.Count; i++)
        {
            var m = _history[i];
            if (m.Role == "system") continue;
            chars += (m.Content?.Length ?? 0) + 16;
            if (m.ToolCalls != null)
                foreach (var tc in m.ToolCalls)
                    chars += (tc.ToolName?.Length ?? 0) + ToolArgumentsChars(tc.Arguments) + 32;
        }
        return chars;
    }

    private static int ToolArgumentsChars(JsonElement args)
        => args.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? 0
            : args.GetRawText().Length;

    /// <summary>Страховка головы ОДНОГО ответа LLM: если клиентский SSE-фильтр
    /// пропустил служебный заголовок (сторонний шлюз, отвечающий нестандартными
    /// чанками), отсекаем ведущий &lt;think&gt;…&lt;/think&gt;/«begin of thinking»
    /// — блок или весь поток после маркера &lt;|DSML. Активна только до первого
    /// реального текста — угловые скобки в середине ответа не трогаем.</summary>
    private sealed class ServiceHeadFilter
    {
        private bool _headOpen = true;
        private bool _inThink;
        private bool _dsmlDead;

        /// <summary>Очищенный кусок дельты (null — вся дельта служебная).</summary>
        public string? Apply(string delta)
        {
            if (_dsmlDead) return null;
            var s = delta;
            if (_inThink)
            {
                var (end, endLen) = FindFirstCloseTag(s);
                if (end < 0) return null;
                _inThink = false;
                s = s[(end + endLen)..];
                if (s.Length == 0) return null;
            }
            if (_headOpen)
            {
                var t = s.TrimStart();
                if (t.Length == 0) return s; // чистый пробел — голова ещё жива, текст пропускаем
                if (t.StartsWith("<|DSML", StringComparison.Ordinal) ||
                    t.StartsWith("<｜DSML", StringComparison.Ordinal))
                {
                    _dsmlDead = true;
                    return null;
                }
                var thinkTag = t.StartsWith("<think>", StringComparison.Ordinal)
                    ? "<think>"
                    : t.StartsWith("<|begin▁of▁thinking|>", StringComparison.Ordinal)
                        ? "<|begin▁of▁thinking|>"
                        : t.StartsWith("<｜begin▁of▁thinking｜>", StringComparison.Ordinal)
                            ? "<｜begin▁of▁thinking｜>"
                            : null;
                if (thinkTag != null)
                {
                    _inThink = true;
                    return Apply(t[thinkTag.Length..]);
                }
                _headOpen = false;
            }
            return s;
        }

        private static (int Index, int Length) FindFirstCloseTag(string s)
        {
            ReadOnlySpan<string> tags = ["</think>", "<|end▁of▁thinking|>", "<｜end▁of▁thinking｜>"];
            int best = -1, bestLen = 0;
            foreach (var tag in tags)
            {
                var idx = s.IndexOf(tag, StringComparison.Ordinal);
                if (idx >= 0 && (best < 0 || idx < best)) { best = idx; bestLen = tag.Length; }
            }
            return (best, bestLen);
        }
    }


    /// <summary>
    /// Зеркало прогресса прогрева LocalTtsManager → TtsWarmupProgress наружу.
    /// Ready менеджера НЕ означает подтверждённый звук: он опирается на статус
    /// движка. Поэтому Ready доезжает до подписчика только после реального
    /// приветствия через SynthesizeStreamingAsync + AudioOutputReceived
    /// (<see cref="PlayVoiceReadyGreetingAsync"/>), а до него шлём Verifying —
    /// баннер «Подготавливаю голос…» не гаснет раньше слышимого сигнала.
    /// </summary>
    private void ForwardTtsWarmupProgress(TtsWarmupProgress progress)
    {
        if (progress.Stage == TtsWarmupStage.Ready && !progress.IsAudioVerified)
            progress = progress with
            {
                Stage = TtsWarmupStage.Verifying,
                Message = "Проверяю вывод звука…",
                Percent = null,
            };
        TtsWarmupProgress?.Invoke(progress);
    }

    /// <summary>
    /// Реальный слышимый сигнал готовности: синтез короткого приветствия тем же
    /// конвейером, что и ответы ассистента (фразы → PCM-чанки → AudioOutputReceived
    /// → выходной пайплайн). Готовность объявляем только когда движок вернул
    /// хотя бы один аудио-чанк; пустой синтез или исключение → Failed.
    /// </summary>
    private async Task PlayVoiceReadyGreetingAsync(VoiceLocalConfig cfg, CancellationToken ct)
    {
        var delivered = false;
        try
        {
            var synth = _tts.SynthesizeStreamingAsync("Голос готов.", cfg, ct: ct);
            await foreach (var chunk in synth.ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (chunk.Pcm16Mono.Length == 0) continue;
                delivered = true;
                AudioOutputReceived?.Invoke(new VoiceAudioOutputChunk(
                    chunk.Pcm16Mono,
                    chunk.SampleRateHz,
                    VoicePcmResampler.RmsPcm16(chunk.Pcm16Mono.Span))
                {
                    SpokenText = chunk.SpokenText,
                    SpeechCancellation = ct,
                });
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            TtsWarmupProgress?.Invoke(new TtsWarmupProgress(
                TtsWarmupStage.Failed, $"Голос не прогрелся: {ex.Message}"));
            EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "tts",
                $"Voice-ready greeting synthesis failed: {ex.Message}");
            return;
        }
        if (delivered)
        {
            TtsWarmupProgress?.Invoke(new TtsWarmupProgress(
                TtsWarmupStage.Ready, "Голос готов", Percent: 100, IsAudioVerified: true));
            EmitDiagnostic(VoiceDiagnosticSeverity.Info, "tts",
                "Voice-ready greeting played — local TTS audio verified");
        }
        else
        {
            TtsWarmupProgress?.Invoke(new TtsWarmupProgress(
                TtsWarmupStage.Failed, "Голос прогрет, но синтез не выдал звук"));
            EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "tts",
                "Voice-ready greeting produced no audio");
        }
    }

    /// <summary>
    /// Кап system-заметок (контекст чата/памяти) в _history: живой синк шлёт
    /// полные снапшоты чата каждый ход — без пруна они копились выше бюджета
    /// диалога и вытесняли реплики разговора. Удаляем САМЫЕ СТАРЫЕ заметки;
    /// history[0] (системный промпт) и провенанс-заметки инструментов не
    /// трогаем (у провенанса свой прун, промпт защищён индексом 0).
    /// Вызов — только под <see cref="_historyLock"/>.
    /// </summary>
    private void PruneContextNotesLocked()
    {
        var notes = 0;
        foreach (var m in _history)
            if (m.Role == "system" && !IsToolProvenanceNote(m.Content ?? ""))
                notes++;
        if (notes <= MaxContextNotesInHistory) return;
        var drop = notes - MaxContextNotesInHistory;
        for (var i = 1; i < _history.Count && drop > 0; i++)
        {
            var m = _history[i];
            if (m.Role != "system" || IsToolProvenanceNote(m.Content ?? "")) continue;
            _history.RemoveAt(i);
            i--;
            drop--;
            if (_activeTurnStartIndex > i) _activeTurnStartIndex--;
        }
    }
    private void SetState(VoiceTransportState next)
    {
        if (_state == next) return;
        _state = next;
        StateChanged?.Invoke(next);
    }

    private void EmitDiagnostic(
        VoiceDiagnosticSeverity severity, string stage, string message,
        double? latencyMs = null, int? httpStatusCode = null)
    {
        var ev = new VoiceDiagnosticEvent(severity, stage, message, latencyMs, httpStatusCode);
        DiagnosticReceived?.Invoke(ev);
        _logger?.Debug($"[local-cascade/{stage}] {message}", "Voice");
    }

    private string NextTurnId() => $"lc-{Interlocked.Increment(ref _turnCounter):x4}";

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";
}
