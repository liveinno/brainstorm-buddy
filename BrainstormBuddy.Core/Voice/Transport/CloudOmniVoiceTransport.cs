using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Voice.Transport;

/// <summary>
/// Контекст сеанса, который транспорт передаёт протоколу:
/// опции старта + каналы эмита событий <see cref="IVoiceTransport"/>
/// + неблокирующая очередь исходящих сообщений (для отложенного
/// <c>response.create</c> сразу после <c>response.done</c>).
/// </summary>
internal sealed class VoiceProtocolContext
{
    public required VoiceSessionStartOptions Options { get; init; }
    public required Action<VoiceTransportState> SetState { get; init; }
    public required Func<VoiceTransportState> GetState { get; init; }
    public required Func<double> GetSessionSeconds { get; init; }
    public required Action<VoiceAudioOutputChunk> EmitAudio { get; init; }
    public required Action<VoiceTranscriptEvent> EmitTranscriptDelta { get; init; }
    public required Action<VoiceTranscriptEvent> EmitTranscriptCompleted { get; init; }
    public Action<VoiceCaptionBoundary>? EmitCaptionBoundary { get; init; }
    public required Action<VoiceToolCallRequest> EmitToolCall { get; init; }
    public required Action<VoiceUsageReport> EmitUsage { get; init; }
    public required Action<VoiceDiagnosticEvent> EmitDiagnostic { get; init; }
    public required Action EmitRemoteInterrupted { get; init; }
    public required Action<string> EnqueueSend { get; init; }

    /// <summary>Невосстановимая ошибка протокола (например, <c>invalid_value</c>
    /// на нашем кадре): сессия десинхронизирована и дальше жить не может.
    /// Транспорт рвёт сокет/receive-цикл и фиксирует Faulted до того, как
    /// поздние кадры успеют сменить состояние обратно (зомби «Speaking»).
    /// null — у синтетических контекстов пробника/тестов.</summary>
    public Action<string>? ReportFatalProtocolError { get; init; }
}

/// <summary>
/// Внутренний контракт облачного WS-протокола (OpenAI Realtime / Qwen Omni / Gemini Live):
/// протокол строит URI, заголовки и исходящие JSON-кадры и разбирает входящие,
/// а транспорт владеет сокетом, состоянием и событиями.
/// </summary>
internal interface IVoiceSessionProtocol
{
    /// <summary>Частота входного PCM16, которую ждёт протокол (24 kHz / 16 kHz).</summary>
    int TargetInputSampleRateHz { get; }

    Uri BuildConnectUri();
    IReadOnlyList<KeyValuePair<string, string>> BuildHeaders();

    /// <summary>Стартовые кадры после WS-апгрейда (session.update / setup).</summary>
    IReadOnlyList<string> BuildInitialMessages();

    /// <summary>Кадр аппенда аудио (или null, если кадр пустой).</summary>
    string? BuildAudioAppendMessage(ReadOnlyMemory<byte> pcm16MonoFrame, int sampleRate);

    /// <summary>Неинтераптное обновление текстового контекста (БЕЗ форсирования ответа).</summary>
    string BuildContextUpdateMessage(string text);

    /// <summary>Явный текстовый ход пользователя (вопрос/фраза текстом, а не аудио):
    /// протокол вправе снабдить его форсированием ответа (OpenAI-семейство —
    /// conversation.item.create + response.create; Gemini Live — realtimeInput.text,
    /// который отвечает сам). Дефолт — тот же апдейт контекста.</summary>
    IReadOnlyList<string> BuildUserTextTurnMessages(string text)
        => new[] { BuildContextUpdateMessage(text) };

    /// <summary>Явная граница аудио-хода (Gemini Live <c>realtimeInput.audioStreamEnd</c>;
    /// у OpenAI-семейства end определяет серверный VAD — null).</summary>
    string? BuildAudioStreamEndMessage() => null;

    /// <summary>Кадры прерывания вывода: <c>response.cancel</c> при живом response,
    /// <c>conversation.item.truncate</c> при известном item_id, либо пусто.</summary>
    IReadOnlyList<string> BuildInterruptMessages(string reason, int playedAudioMs);

    /// <summary>Кадры результата инструмента; <paramref name="isSpeaking"/> — Omni сейчас говорит.</summary>
    IReadOnlyList<string> BuildToolResultMessages(VoiceToolCallResult result, bool isSpeaking);

    /// <summary>Кадр штатного закрытия сессии перед WS-close (GPT-Live
    /// <c>session.close</c> — сессия биллингуется посекундно); null — у
    /// протокола нет проводного close.</summary>
    string? BuildStopMessage() => null;

    /// <summary>Протокол может передавать UTF-8 JSON в бинарных сообщениях WebSocket.</summary>
    bool AcceptsBinaryJson => false;

    /// <summary>Протокол шлёт финальные реплики пользователя (input
    /// transcription). false → слова юзера зеркалит основной mic-STT контур
    /// (иначе гейт ронял бы их в никуда). Дефолт true — историческое поведение.</summary>
    bool EmitsInputTranscription => true;

    /// <summary>Разбор JSON-сообщения сервера.</summary>
    void HandleServerMessage(string json);
}

/// <summary>
/// PCM16-утилиты протоколов: RMS-амплитуда чанка и линейный моно-ресемплер.
/// Ресемплер нужен на границе провайдера (48/44.1/16 кГц микрофон → 24/16 кГц сессии);
/// точного SRC-качества для телефонного голоса хватает линейной интерполяции.
/// </summary>
internal static class VoicePcm16
{
    /// <summary>RMS-амплитуда PCM16-чанка (0..1), для 3D-сферы и уровня выхода.</summary>
    public static float ComputeRms(ReadOnlySpan<byte> pcm16)
    {
        var n = pcm16.Length / 2;
        if (n <= 0) return 0f;
        double sum = 0;
        for (var i = 0; i < n; i++)
        {
            var s = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            sum += (double)s * s;
        }
        var rms = Math.Sqrt(sum / n) / 32768.0;
        return (float)Math.Clamp(rms, 0.0, 1.0);
    }

    /// <summary>
    /// Линейный ресемплер PCM16 mono; возвращает null, если частота уже целевая
    /// (или данные пустые) — тогда сериализация идёт без копии.
    /// </summary>
    public static byte[]? ResamplePcm16(ReadOnlySpan<byte> pcm16Mono, int sourceRate, int targetRate)
    {
        if (sourceRate <= 0 || targetRate <= 0 || sourceRate == targetRate || pcm16Mono.Length < 4)
            return null;
        var srcSamples = pcm16Mono.Length / 2;
        var dstSamples = (int)Math.Max(1, Math.Round(srcSamples * (double)targetRate / sourceRate));
        var dst = new byte[dstSamples * 2];
        var step = (srcSamples - 1) / (double)dstSamples;
        for (var i = 0; i < dstSamples; i++)
        {
            var pos = i * step;
            var i0 = (int)pos;
            var i1 = Math.Min(i0 + 1, srcSamples - 1);
            var frac = pos - i0;
            var s0 = (short)(pcm16Mono[i0 * 2] | (pcm16Mono[i0 * 2 + 1] << 8));
            var s1 = (short)(pcm16Mono[i1 * 2] | (pcm16Mono[i1 * 2 + 1] << 8));
            var v = (int)Math.Round(s0 + (s1 - s0) * frac);
            v = Math.Clamp(v, short.MinValue, short.MaxValue);
            dst[i * 2] = (byte)(v & 0xFF);
            dst[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        return dst;
    }
}

/// <summary>
/// Транспорт Этапа 1 «Cloud Omni»: один <see cref="ClientWebSocket"/> + сменный протокол
/// (<see cref="OpenAiRealtimeProtocol"/> или <see cref="GeminiLiveProtocol"/>).
/// Все исходящие кадры сериализуются через <see cref="SemaphoreSlim"/>,
/// состояние и события соответствуют <see cref="IVoiceTransport"/>.
/// </summary>
public sealed class CloudOmniVoiceTransport : IVoiceTransport, IVoiceDisconnectDiagnostics, IVoiceCaptionBoundaries
{
    private readonly LoggingService? _logger;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    /// <summary>Дедлайн WebSocket-апгрейда. internal (как дедлайны LocalCascade):
    /// оффлайн-тестам нужен короткий таймаут без правки исходника.</summary>
    internal static TimeSpan ConnectHandshakeTimeout = TimeSpan.FromSeconds(15);


    /// <summary>Окно наблюдения проводной границы закрытия ПОСЛЕ отправки
    /// BuildStopMessage и ДО ws.CloseAsync (GPT-Live: session.close → session.closed,
    /// финальный usage едет именно в нём). Без окна наш close-фрейм стартует
    /// раньше, чем сервер успел обработать session.close, — протокольный ACK и
    /// usage теряются (live-matrix no_close_boundary). internal: оффлайн-тестам
    /// нужен короткий таймаут без правки исходника.</summary>
    internal static TimeSpan StopAckTimeout = TimeSpan.FromMilliseconds(1200);

    /// <summary>Максимум буферизованных контекст-апдейтов чата/памяти, пришедших
    /// до готовности WebSocket (Connecting/Disconnected): без буфера
    /// SendTextContextAsync молча дропал их, и Omni «не видела» реплики чата,
    /// отправленные за секунды до фактического открытия канала.</summary>
    internal const int MaxPendingContextUpdates = 8;

    private ClientWebSocket? _ws;
    private IVoiceSessionProtocol? _protocol;
    // Способность протокола отдавать реплики юзера — выставляется при старте
    // до handshake, сбрасывается вместе с _protocol при teardown.
    private bool _emitsInputTranscription;

    private CancellationTokenSource? _sessionCts;
    private Task? _receiveTask;
    private System.Diagnostics.Stopwatch? _sessionClock;

    private volatile VoiceTransportState _state = VoiceTransportState.Disconnected;
    private volatile bool _stopping;
    private volatile int _currentResponsePlayedMs;
    /// <summary>Факты последнего внепланового разрыва (close-фрейм, обрыв сокета,
    /// фатал протокола, фейл старта) для классификатора авто-reconnect контроллера.
    /// Пишется ДО смены состояния в каждой ветке ошибки; StartAsync обнуляет.</summary>
    private VoiceDisconnectInfo? _lastDisconnect;

    /// <summary>Контекст-апдейты, пришедшие до Open-сокета: StartAsync сливает
    /// их сразу после стартовых кадров (session.update/setup), до первого хода.
    /// Очередь не очищается на Stop: недоставленный контекст актуален и для
    /// следующей попытки (реконнект/перезапуск).</summary>
    private readonly Queue<string> _pendingContextUpdates = new();

    /// <summary>Число буферизованных, ещё не отправленных контекст-апдейтов (диагностика/тесты).</summary>
    internal int PendingContextCount
    {
        get { lock (_pendingContextUpdates) return _pendingContextUpdates.Count; }
    }


    /// <summary>Взводится на время graceful-стопа: срабатывает, когда receive-loop
    /// донёс проводную границу закрытия — протокольный closed-кадр (session.closed
    /// ставит Disconnected) или серверный close-фрейм (тот же Disconnected).
    /// Стоп дожидается его, не отменяя session CTS: отмена pending ReceiveAsync
    /// абортирует сокет и рвёт границу ещё до её прихода.</summary>
    private TaskCompletionSource? _closeBoundary;


    public CloudOmniVoiceTransport(LoggingService? logger = null)
    {
        _logger = logger;
    }

    public VoiceTransportState State => _state;

    /// <inheritdoc/>
    public bool EmitsInputTranscription => _emitsInputTranscription;

    public event Action<VoiceTransportState>? StateChanged;
    public event Action<VoiceAudioOutputChunk>? AudioOutputReceived;
    public event Action<VoiceTranscriptEvent>? TranscriptDelta;
    public event Action<VoiceTranscriptEvent>? TranscriptCompleted;
    public event Action<VoiceCaptionBoundary>? CaptionBoundary;
    public event Action<VoiceToolCallRequest>? ToolCallRequested;
    public event Action<VoiceUsageReport>? UsageReported;
    public event Action<VoiceDiagnosticEvent>? DiagnosticReceived;
    public event Action? RemoteInterrupted;

    /// <inheritdoc/>
    public VoiceDisconnectInfo? LastDisconnect => _lastDisconnect;

    /// <summary>Тестовый крюк: жёсткий обрыв сокета без graceful-close —
    /// receive-loop превращает его в тот же Faulted/socket-error, что и
    /// сетевой разрыв, доводя контроллер до авто-reconnect. Abort() не будит
    /// pending ReceiveAsync надёжно (TLS-обёртка глотает wake на части
    /// рантаймов), поэтому фейл сокета записываем и эмитим сами — исход и
    /// порядок событий тот же, что у реального обрыва.</summary>
    public void AbortSocketForTest()
    {
        var ws = _ws;
        if (ws == null) return;
        try { ws.Abort(); } catch { /* сокет уже мёртв */ }
        if (ReferenceEquals(_ws, ws) && _state != VoiceTransportState.Faulted)
        {
            RecordDisconnect(new VoiceDisconnectInfo(
                VoiceDisconnectKind.SocketError, null, null,
                "Соединение оборвалось (AbortSocketForTest)"));
            EmitDiagnostic(VoiceDiagnosticSeverity.Error, "socket",
                "Соединение оборвалось (AbortSocketForTest)");
            SetState(VoiceTransportState.Faulted);
        }
    }

    /// <summary>Запоминает причину разрыва до перехода состояния: контроллер
    /// читает её из OnTransportStateChanged/OnDiagnosticReceived.</summary>
    private void RecordDisconnect(VoiceDisconnectInfo info) => _lastDisconnect = info;


    /// <summary>
    /// Аудио-пайплайн сообщает, сколько миллисекунд текущего ответа уже
    /// проиграно локально — транспорт подставляет точное значение в
    /// <c>conversation.item.truncate</c> при перебивании.
    /// </summary>
    public void SetCurrentResponsePlayedMs(int playedMs) => _currentResponsePlayedMs = playedMs;

    public async Task StartAsync(VoiceSessionStartOptions options, CancellationToken ct = default)
    {
        if (_state is VoiceTransportState.Connecting or VoiceTransportState.Ready
            or VoiceTransportState.Listening or VoiceTransportState.Thinking
            or VoiceTransportState.Speaking)
        {
            throw new InvalidOperationException($"Voice transport already active (state {_state}).");
        }

        _stopping = false;
        _currentResponsePlayedMs = 0;
        _lastDisconnect = null;
        // Новая попытка — новая эпоха: терминальный Faulted прошлого контура
        // (см. SetState) снимается только здесь, явной записью, чтобы
        // SetState(Connecting) ниже мог сработать.
        _state = VoiceTransportState.Disconnected;
        // Подмётка остатков мёртвого контура до подмены полей: фатальный путь
        // (OnFatalProtocolError) и серверный close оставляют _sessionCts/
        // _receiveTask/_ws на месте до следующего StartAsync — linked-CTS иначе
        // держит регистрацию на внешнем токене до GC, а ссылка на старый
        // receive-loop и недиспоузнутый ClientWebSocket доживают под новой
        // эпохой. Активный контур сюда не доходит — страж состояний выше.
        var staleSessionCts = _sessionCts;
        if (staleSessionCts != null)
        {
            try { staleSessionCts.Cancel(); } catch { /* уже отменён */ }
            try { staleSessionCts.Dispose(); } catch { /* токен мог ещё читаться размоткой старого цикла */ }
            _sessionCts = null;
        }
        var staleWs = _ws;
        if (staleWs != null)
        {
            _ws = null;
            try { staleWs.Abort(); } catch { /* сокет уже мёртв */ }
            try { staleWs.Dispose(); } catch { /* ignore */ }
        }
        _receiveTask = null;
        _sessionClock = null;
        _closeBoundary = null;
        SetState(VoiceTransportState.Connecting);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        IVoiceSessionProtocol protocol;
        Uri uri;
        try
        {
            var kind = options.Protocol == VoiceProtocolKind.Auto
                ? VoiceProtocolResolver.Resolve("auto", options.Model, options.BaseUrl)
                : options.Protocol;
            protocol = VoiceProtocolResolver.Create(kind, BuildContext(options));
            uri = protocol.BuildConnectUri();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordDisconnect(new VoiceDisconnectInfo(
                VoiceDisconnectKind.StartFailure, null, null,
                $"endpoint: {ex.Message}", ProtocolFatal: true));
            EmitDiagnostic(VoiceDiagnosticSeverity.Error, "connect", $"Некорректный endpoint голосового режима: {ex.Message}");
            SetState(VoiceTransportState.Faulted);
            throw;
        }

        var ws = new ClientWebSocket();
        try
        {
            foreach (var (name, value) in protocol.BuildHeaders())
                ws.Options.SetRequestHeader(name, value);
            // Собственный дедлайн апгрейда поверх внешнего ct: сервер, принявший
            // TCP/TLS, но зависший на HTTP Upgrade, вешал ConnectAsync навсегда —
            // lifecycle-гейт контроллера держит именно этот await, поэтому ни
            // Stop, ни скрытие окна, ни повторный toggle не могли до него дойти.
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(ConnectHandshakeTimeout);
            await ws.ConnectAsync(uri, handshakeCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ws.Dispose();
            RecordDisconnect(new VoiceDisconnectInfo(
                VoiceDisconnectKind.StartFailure, null, null,
                $"WS handshake failed: {VoiceWsUri.DescribeConnectError(ex)}"));
            EmitDiagnostic(VoiceDiagnosticSeverity.Error, "connect",
                $"WS handshake failed: {VoiceWsUri.DescribeConnectError(ex)}",
                latencyMs: sw.Elapsed.TotalMilliseconds);
            SetState(VoiceTransportState.Faulted);
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Внешняя отмена не прилетала — дедлайн апгрейда сработал сам.
            await AbortStartContourAsync(ws).ConfigureAwait(false);
            RecordDisconnect(new VoiceDisconnectInfo(
                VoiceDisconnectKind.StartFailure, null, null,
                $"WS handshake timeout ({ConnectHandshakeTimeout.TotalSeconds:0} s) → {VoiceWsUri.Sanitize(uri)}"));
            EmitDiagnostic(VoiceDiagnosticSeverity.Error, "connect",
                $"WS handshake timeout ({ConnectHandshakeTimeout.TotalSeconds:0} с): " +
                $"сервер не завершил апгрейд → {VoiceWsUri.Sanitize(uri)}",
                latencyMs: sw.Elapsed.TotalMilliseconds);
            SetState(VoiceTransportState.Faulted);
            throw new TimeoutException(
                $"Голосовой сервер не завершил WebSocket-апгрейд за " +
                $"{ConnectHandshakeTimeout.TotalSeconds:0} с");
        }
        catch (OperationCanceledException)
        {
            // Внешняя отмена вызывающего — это не фейл канала: вернуть контур в
            // Disconnected, чтобы транспорт не числился Connecting до teardown.
            await AbortStartContourAsync(ws).ConfigureAwait(false);
            SetState(VoiceTransportState.Disconnected);
            throw;
        }

        // Способность транспорта отдать финальные реплики юзера решается
        // протоколом ещё до handshake — воркер спрашивает флаг с первого чанка.
        _emitsInputTranscription = protocol.EmitsInputTranscription;
        _ws = ws;
        _protocol = protocol;
        _sessionClock = System.Diagnostics.Stopwatch.StartNew();
        _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sessionToken = _sessionCts.Token;
        // Receive-loop запускаем ДО стартовых кадров, чтобы не потерять session.created/setupComplete.
        _receiveTask = ReceiveLoopAsync(ws, protocol, sessionToken);
        try
        {
            foreach (var msg in protocol.BuildInitialMessages())
                await SendJsonAsync(ws, msg, sessionToken).ConfigureAwait(false);
            // Контекст чата/памяти, пришедший ДО Open-сокета (раньше тихо
            // дропался SendTextContextAsync — отсюда «Omni не видит чат»):
            // сливаем сразу после setup-кадров, до первого хода. Если сокет
            // уже умер — закидываем обратно в очередь для следующей попытки.
            while (_ws.State == WebSocketState.Open)
            {
                string? note;
                lock (_pendingContextUpdates)
                {
                    note = _pendingContextUpdates.Count > 0 ? _pendingContextUpdates.Dequeue() : null;
                }
                if (note == null) break;
                try
                {
                    var frame = protocol.BuildContextUpdateMessage(note);
                    if (frame != null)
                        await SendJsonAsync(ws, frame, sessionToken).ConfigureAwait(false);
                }
                catch
                {
                    // Внешняя отмена — не сбой заметки: обрабатывает общий
                    // catch OperationCanceledException ниже.
                    if (sessionToken.IsCancellationRequested) throw;
                    lock (_pendingContextUpdates) _pendingContextUpdates.Enqueue(note);
                    // Заметка возвращена в очередь — сессию из-за неё не валим:
                    // ближайший живой синк чата отправит свежий снапшот.
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordDisconnect(new VoiceDisconnectInfo(
                VoiceDisconnectKind.StartFailure, null, null,
                $"setup frames send failed: {ex.Message}"));
            // Faulted до попытки закрытия: иначе receive-loop успевал увидеть
            // Close-handshake как «сервер закрыл» и перезатирал Faulted на
            // Disconnected — визуально старт «не упал».
            SetState(VoiceTransportState.Faulted);
            EmitDiagnostic(VoiceDiagnosticSeverity.Error, "setup",
                $"Не удалось отправить стартовые кадры сессии: {ex.Message}",
                latencyMs: sw.Elapsed.TotalMilliseconds);
            // Дедлайн как у закрытия в StopAsync: безграничный CloseAsync держит
            // тот же lifecycle-гейт, что и зависший handshake.
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "setup-failed", closeCts.Token).ConfigureAwait(false);
            }
            catch { /* сокет уже мёртв — cleanup ниже */ }
            // Контур частично поднят (_ws/_sessionCts/_receiveTask заполнены):
            // контроллер вправе оставить Faulted-транспорт ради диагностики без
            // Stop — убираем сокет/CTS/receive-task здесь, а не «до следующего
            // старта» (LocalCascade делает то же своим TeardownSessionCoreAsync).
            await AbortStartContourAsync(ws).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException)
        {
            // Внешняя отмена в середине setup-кадров — не Faulted.
            await AbortStartContourAsync(ws).ConfigureAwait(false);
            SetState(VoiceTransportState.Disconnected);
            throw;
        }

        EmitDiagnostic(VoiceDiagnosticSeverity.Info, "connect",
            $"WS подключён за {sw.ElapsedMilliseconds} мс → {VoiceWsUri.Sanitize(uri)}",
            latencyMs: sw.Elapsed.TotalMilliseconds);
        _logger?.Info($"[Voice] WS connected ({sw.ElapsedMilliseconds} ms): {VoiceWsUri.Sanitize(uri)}", "Voice");
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        _stopping = true;
        var ws = _ws;
        var protocol = _protocol;
        _ws = null;
        _protocol = null;
        _emitsInputTranscription = false;

        if (ws != null)
        {
            try
            {
                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    closeCts.CancelAfter(TimeSpan.FromSeconds(2));
                    // Просим провод закрыть сессию до WS-close (GPT-Live:
                    // биллинг посекундный — session.close обрывает счётчик,
                    // финальный usage приезжает в session.closed).
                    var stop = protocol?.BuildStopMessage();
                    if (stop != null)
                    {
                        // Взводим ДО отправки: гонка «ответ пришёл до арма» — уже
                        // Disconnected, тогда TCS стартует завершённым.
                        var boundary = _state == VoiceTransportState.Disconnected
                            ? null
                            : (_closeBoundary = new TaskCompletionSource(
                                TaskCreationOptions.RunContinuationsAsynchronously));
                        await SendJsonAsync(ws, stop, closeCts.Token).ConfigureAwait(false);
                        // Даём проводу bounded-окно прислать protocol-close
                        // (session.closed) или серверный close-фрейм ДО нашего
                        // close-handshake: раньше CloseAsync стартовал сразу и
                        // закрывал сокет до обработки session.close шлюзом —
                        // ACK/usage терялись (no_close_boundary). Выходы окна:
                        // boundary (Disconnected), конец receive-loop (обрыв) или
                        // StopAckTimeout — StopAsync не виснет на молчащем сервере.
                        if (boundary != null)
                            await WaitCloseBoundaryAsync(boundary.Task, _receiveTask, closeCts.Token)
                                .ConfigureAwait(false);
                    }
                    if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", closeCts.Token).ConfigureAwait(false);
                }
            }
            catch { /* CloseAsync best-effort: сокет может быть уже оборван сетью */ }
            finally { ws.Dispose(); }
        }

        _sessionCts?.Cancel();
        var receive = _receiveTask;
        if (receive != null)
        {
            try { await receive.ConfigureAwait(false); }
            catch { /* ошибки receive-loop уже превращены в диагностику/состояние */ }
        }
        _receiveTask = null;
        _sessionCts?.Dispose();
        _sessionCts = null;
        _closeBoundary = null;
        _sessionClock = null;

        if (_state != VoiceTransportState.Faulted)
            SetState(VoiceTransportState.Disconnected);
    }

    /// <summary>Bounded-ожидание границы закрытия: завершается на первом из —
    /// protocol close boundary (TCS), конец receive-loop (обрыв/ошибка/отмена
    /// уже превращены им в диагностику/состояние) или дедлайн StopAckTimeout /
    /// отмена бюджета закрытия.</summary>
    private static async Task WaitCloseBoundaryAsync(
        Task boundary, Task? receive, CancellationToken ct)
    {
        var tasks = receive == null ? new[] { boundary } : new[] { boundary, receive };
        await Task.WhenAny(Task.WhenAny(tasks), Task.Delay(StopAckTimeout, ct))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Аварийная разборка контура при провале StartAsync: отмена session CTS,
    /// Abort+Dispose сокета, bounded join receive-loop, обнуление всех полей
    /// сеанса. Отличается от StopAsync: без graceful CloseAsync (сокет уже
    /// неисправен/не поднялся) и без смены состояния — её ставит ветка ошибки.
    /// </summary>
    private async Task AbortStartContourAsync(ClientWebSocket ws)
    {
        _ws = null;
        _protocol = null;
        _emitsInputTranscription = false;
        try { _sessionCts?.Cancel(); } catch { /* CTS мог быть уже отменён */ }
        try { ws.Abort(); } catch { /* неподнятый сокет может не принимать Abort */ }
        ws.Dispose();
        var receive = _receiveTask;
        _receiveTask = null;
        _sessionClock = null;
        if (receive != null)
        {
            // Receive-loop уходит по отмене CTS + Abort сокета; дедлайн — на случай
            // багнутого сокет-стека, который игнорирует и то, и другое: старт не
            // должен висеть на join внутри lifecycle-гейта контроллера.
            try { await receive.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { /* ошибки loop'а уже диагностированы/брошенная задача доживает фоном */ }
        }
        try { _sessionCts?.Dispose(); } catch { /* гонка отмены с Dispose безопасна для чтения токена */ }
        _sessionCts = null;
        _closeBoundary = null;

    }

    public async ValueTask SendAudioFrameAsync(
        ReadOnlyMemory<byte> pcm16MonoFrame,
        int sampleRate,
        VoiceAudioSource source,
        CancellationToken ct = default)
    {
        var protocol = _protocol;
        var ws = _ws;
        if (protocol == null || ws == null || ws.State != WebSocketState.Open) return;
        ct.ThrowIfCancellationRequested();

        string? json;
        try { json = protocol.BuildAudioAppendMessage(pcm16MonoFrame, sampleRate); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "audio-in",
                $"Кадр {source} отброшен: {ex.Message}");
            return;
        }
        if (json == null) return;
        try { await SendJsonAsync(ws, json, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Поток аудио 20 мс/кадр не должен умирать на первой ошибке сокета.
            EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "audio-in",
                $"Кадр {source} не отправлен: {ex.Message}");
        }
    }

    public async Task SendTextContextAsync(string systemOrContextUpdate, CancellationToken ct = default)
    {
        var protocol = _protocol;
        var ws = _ws;
        if (protocol == null || ws == null || ws.State != WebSocketState.Open)
        {
            // Сокет ещё не поднят (Connecting) или уже разобран — дропать заметку
            // нельзя: это и был разрыв «Omni не видит чат». Буферим свежий хвост,
            // StartAsync сливает очередь сразу после setup-кадров.
            lock (_pendingContextUpdates)
            {
                while (_pendingContextUpdates.Count >= MaxPendingContextUpdates)
                    _pendingContextUpdates.Dequeue();
                _pendingContextUpdates.Enqueue(systemOrContextUpdate);
            }
            return;
        }
        await SendJsonAsync(ws, protocol.BuildContextUpdateMessage(systemOrContextUpdate), ct).ConfigureAwait(false);
    }

    /// <summary>Явный текстовый ход пользователя: в отличие от
    /// <see cref="SendTextContextAsync"/> протокол может форсировать ответ
    /// модели (response.create у OpenAI-диалектов). Не зовётся на реконнекте —
    /// авто-ответ после восстановления истории не нужен.</summary>
    public async Task SendUserTextTurnAsync(string text, CancellationToken ct = default)
    {
        var protocol = _protocol;
        var ws = _ws;
        if (protocol == null || ws == null || ws.State != WebSocketState.Open) return;
        foreach (var msg in protocol.BuildUserTextTurnMessages(text))
            await SendJsonAsync(ws, msg, ct).ConfigureAwait(false);
    }

    /// <summary>Явная граница аудио-хода — флашит серверный VAD и форсирует ответ
    /// (Gemini Live на шлюзе AIMLAPI не поднимает ответ по тишине; realtimeInput
    /// там теряет VAD-гейт). Протоколы без маркера — no-op.</summary>
    public async Task SendAudioStreamEndAsync(CancellationToken ct = default)
    {
        var protocol = _protocol;
        var ws = _ws;
        if (protocol == null || ws == null || ws.State != WebSocketState.Open) return;
        var json = protocol.BuildAudioStreamEndMessage();
        if (json == null) return;
        await SendJsonAsync(ws, json, ct).ConfigureAwait(false);
    }

    public async Task InterruptOutputAsync(string reason, int? playedAudioMs = null, CancellationToken ct = default)
    {
        var protocol = _protocol;
        var ws = _ws;
        var played = Math.Max(0, playedAudioMs ?? _currentResponsePlayedMs);
        if (protocol == null || ws == null || ws.State != WebSocketState.Open) return;
        var messages = protocol.BuildInterruptMessages(reason ?? "", played);
        foreach (var msg in messages)
            await SendJsonAsync(ws, msg, ct).ConfigureAwait(false);
        EmitDiagnostic(VoiceDiagnosticSeverity.Debug, "interrupt",
            $"Interrupt '{reason}', played={played} ms, frames={messages.Count}");
    }

    public async Task SubmitToolResultAsync(VoiceToolCallResult result, CancellationToken ct = default)
    {
        var protocol = _protocol;
        var ws = _ws;
        if (protocol == null || ws == null || ws.State != WebSocketState.Open) return;
        // Шлюзы realtime рвут сессию на слишком крупном function_call_output
        // (invalid_value: 'item.output') — обрезаем вывод ДО сериализации кадра
        // (кейс 2026-11-26: browser_snapshot ~30KB убивал Omni после навигаций).
        var clamped = VoiceToolResultClamp.Clamp(result.Output);
        if (!ReferenceEquals(clamped, result.Output))
        {
            EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "tools",
                $"Tool '{result.ToolName}' output exceeded {VoiceToolResultClamp.MaxToolOutputChars} chars — truncated before send");
            result = result with { Output = clamped };
        }
        foreach (var msg in protocol.BuildToolResultMessages(result, _state == VoiceTransportState.Speaking))
            await SendJsonAsync(ws, msg, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync().ConfigureAwait(false); }
        catch { /* dispose не должен кидать — всё уже залогировано в диагностику */ }
        _sendLock.Dispose();
        GC.SuppressFinalize(this);
    }

    // ---------- receive loop ----------

    private async Task ReceiveLoopAsync(ClientWebSocket ws, IVoiceSessionProtocol protocol, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var assembly = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    // Кадр принадлежит ЭТОМУ сокету: после фатала/обрыва быстрый
                    // StartAsync той же инстанции уже подменил _ws — поздний close
                    // старого канала не вправе снимать состояние НОВОГО контура
                    // (та же эпоха-дискриминация, что у SendSafeAsync → _ws).
                    var mine = ReferenceEquals(_ws, ws);
                    // Коды 4000–4999 у AIMLAPI финальные и несут причину в
                    // close-фрейме (session_idle, max_duration, access_revoked,
                    // insufficient_quota…) — это не штатный «bye» при активной
                    // сессии: Warning, иначе внезапный обрыв уходит в Info.
                    var abnormal = mine && result.CloseStatus.HasValue
                        && result.CloseStatus is not (
                            WebSocketCloseStatus.NormalClosure or WebSocketCloseStatus.Empty)
                        && !_stopping;
                    EmitDiagnostic(abnormal ? VoiceDiagnosticSeverity.Warning : VoiceDiagnosticSeverity.Info,
                        "socket",
                        $"Сервер закрыл соединение: {result.CloseStatus} {result.CloseStatusDescription}");
                    if (mine && !_stopping && _state != VoiceTransportState.Faulted)
                    {
                        RecordDisconnect(new VoiceDisconnectInfo(
                            VoiceDisconnectKind.ServerClose,
                            (int?)result.CloseStatus,
                            result.CloseStatusDescription,
                            $"Сервер закрыл соединение: {result.CloseStatus} {result.CloseStatusDescription}"));
                        SetState(VoiceTransportState.Disconnected);
                    }
                    break;
                }
                if (result.MessageType != WebSocketMessageType.Text && !protocol.AcceptsBinaryJson) continue;

                assembly.Write(buffer.AsSpan(0, result.Count));
                if (!result.EndOfMessage) continue;

                var text = Encoding.UTF8.GetString(assembly.GetBuffer(), 0, (int)assembly.Length);
                assembly.SetLength(0);
                try { protocol.HandleServerMessage(text); }
                catch (JsonException ex)
                {
                    EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "parse",
                        $"Некорректный JSON от сервера: {ex.Message}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    EmitDiagnostic(VoiceDiagnosticSeverity.Warning, "receive",
                        $"Ошибка обработки кадра: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) { /* штатная остановка сессии */ }
        catch (WebSocketException ex)
        {
            // ReferenceEquals: исключение принадлежит захваченному сокету —
            // после фатала быстрый рестарт подменил _ws/_stopping, и ошибка
            // старого канала не должна фаталить НОВЫЙ контур.
            if (ReferenceEquals(_ws, ws) && !_stopping && _state != VoiceTransportState.Faulted)
            {
                RecordDisconnect(new VoiceDisconnectInfo(
                    VoiceDisconnectKind.SocketError, null, null,
                    $"Соединение оборвалось: {VoiceWsUri.DescribeConnectError(ex)}"));
                EmitDiagnostic(VoiceDiagnosticSeverity.Error, "socket",
                    $"Соединение оборвалось: {VoiceWsUri.DescribeConnectError(ex)}");
                SetState(VoiceTransportState.Faulted);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ReferenceEquals(_ws, ws) && !_stopping && _state != VoiceTransportState.Faulted)
            {
                RecordDisconnect(new VoiceDisconnectInfo(
                    VoiceDisconnectKind.SocketError, null, null,
                    $"Сбой receive-loop: {ex.Message}"));
                EmitDiagnostic(VoiceDiagnosticSeverity.Error, "socket",
                    $"Сбой receive-loop: {ex.Message}");
                SetState(VoiceTransportState.Faulted);
            }
        }
        finally
        {
            assembly.Dispose();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // ---------- send ----------

    /// <summary>Сериализованная отправка текстового кадра по ЗАХВАЧЕННОМУ сокету
    /// (не по _ws — иначе гонка со StopAsync могла бы записать кадр старой сессии
    /// в сокет новой либо упасть InvalidOperationException); бросает при обрыве.</summary>
    private async Task SendJsonAsync(ClientWebSocket ws, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Неблокирующий enqueue исходящего кадра из receive-loop
    /// (отложенный response.create после response.done). Ошибки не бросаются —
    /// уходят в диагностику, чтобы не уронить receive-loop.
    /// </summary>
    private void TryEnqueueSend(string json)
    {
        // Кадр принадлежит текущему сокету: захватываем его, чтобы поздний send
        // не ушёл в сокет СЛЕДУЮЩЕЙ сессии после reconnect.
        _ = SendSafeAsync(_ws, json);
    }

    private async Task SendSafeAsync(ClientWebSocket? ws, string json)
    {
        if (ws == null) return; // сессия уже разобрана — отложенный кадр устарел
        try { await SendJsonAsync(ws, json, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Сокет уже подменён/закрыт StopAsync — это устаревший кадр teardown,
            // не диагностика уровня Warning.
            var severity = !ReferenceEquals(_ws, ws) || _stopping
                ? VoiceDiagnosticSeverity.Debug
                : VoiceDiagnosticSeverity.Warning;
            EmitDiagnostic(severity, "send",
                $"Отложенная отправка не удалась: {ex.Message}");
        }
    }

    // ---------- protocol context ----------

    private VoiceProtocolContext BuildContext(VoiceSessionStartOptions options) => new()
    {
        Options = options,
        SetState = SetState,
        GetState = () => _state,
        GetSessionSeconds = () => _sessionClock?.Elapsed.TotalSeconds ?? 0,
        EmitAudio = chunk => AudioOutputReceived?.Invoke(chunk),
        EmitTranscriptDelta = e => TranscriptDelta?.Invoke(e),
        EmitTranscriptCompleted = e => TranscriptCompleted?.Invoke(e),
        EmitCaptionBoundary = e => CaptionBoundary?.Invoke(e),
        EmitToolCall = r => ToolCallRequested?.Invoke(r),
        EmitUsage = r => UsageReported?.Invoke(r),
        EmitDiagnostic = d => DiagnosticReceived?.Invoke(d),
        EmitRemoteInterrupted = () => RemoteInterrupted?.Invoke(),
        EnqueueSend = TryEnqueueSend,
        ReportFatalProtocolError = OnFatalProtocolError,
    };

    /// <summary>
    /// Фатальная ошибка протокола по нашему кадру (invalid_value и пр.): состояние
    /// клиента и сервера разъехались — досылать кадры/доигрывать дельты нельзя,
    /// иначе старый ответ воскресает поверх баннера (зомби-сессия). Рвём контур
    /// без graceful-close: сокет и receive-цикл умирают сразу, исходящие send'ы
    /// дальше не пройдут (_ws=null + Abort), а Faulted терминален до StartAsync.
    /// Ничего не ждём: вызывает receive-нить из HandleServerMessage — join
    /// собственного receive-таска был бы дедлоком.
    /// </summary>
    private void OnFatalProtocolError(string reason)
    {
        if (_state == VoiceTransportState.Faulted) return;
        // _stopping до разборки полей: боковые ветки диагностики (close-фрейм,
        // catch receive-loop) не перезатирают Faulted и не шумят лишний раз.
        _stopping = true;
        RecordDisconnect(new VoiceDisconnectInfo(
            VoiceDisconnectKind.ProtocolFatal, null, null,
            reason, ProtocolFatal: true));
        _emitsInputTranscription = false;
        var ws = _ws;
        _ws = null;
        _protocol = null;
        try { _sessionCts?.Cancel(); } catch { /* уже отменён/разобран */ }
        _logger?.Warn($"[Voice] fatal protocol error ({reason}) — session contour aborted", "Voice");
        SetState(VoiceTransportState.Faulted);
        if (ws != null)
        {
            // Abort/Dispose вне receive-нити: Abort из того же потока безопасен,
            // но Dispose должен случиться после того, как ReceiveAsync вернулся —
            // фоном, а не синхронно под нами.
            _ = Task.Run(() =>
            {
                try { ws.Abort(); } catch { /* сокет мог уже умереть */ }
                try { ws.Dispose(); } catch { /* ignore */ }
            });
        }
    }

    private void SetState(VoiceTransportState state)
    {
        if (_state == state) return;
        // Faulted терминален до StartAsync: поздние кадры умирающей сессии
        // (дельта→Speaking, close→Disconnected, protocol close) не должны
        // снимать ошибку с транспорта — сессия мертва, а не «пере-подключилась».
        // Выход из Faulted только явной записью _state в StartAsync новой попытки.
        if (_state == VoiceTransportState.Faulted) return;
        _state = state;
        // Проводная граница закрытия во время graceful-стопа: протокольный
        // closed-кадр (GPT-Live session.closed → Disconnected) или серверный
        // close-фрейм (receive-loop → Disconnected) отпускают окно ожидания.
        if (state == VoiceTransportState.Disconnected)
            _closeBoundary?.TrySetResult();
        StateChanged?.Invoke(state);
    }

    private void EmitDiagnostic(VoiceDiagnosticSeverity severity, string stage, string message,
        double? latencyMs = null, int? httpStatusCode = null, string? rawServerBody = null)
    {
        var evt = new VoiceDiagnosticEvent(severity, stage, message, latencyMs, httpStatusCode, rawServerBody);
        DiagnosticReceived?.Invoke(evt);
        if (severity >= VoiceDiagnosticSeverity.Warning)
            _logger?.Warn($"[Voice][{stage}] {message}", "Voice");
        else
            _logger?.Info($"[Voice][{stage}] {message}", "Voice");
    }
}
