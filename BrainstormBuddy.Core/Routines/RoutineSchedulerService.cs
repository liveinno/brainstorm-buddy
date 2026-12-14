using System.Globalization;
using System.Text;
using BrainstormBuddy.Memory;
using BrainstormBuddy.Services;
namespace BrainstormBuddy.Routines;

/// <summary>
/// Фоновый планировщик проактивных задач Buddy (BB-083 этап D): каждые
/// <see cref="TickInterval"/> проверяет расписания, атомарно занимает запуск
/// через <see cref="RoutineStore.TryBeginRunAsync"/> (дублей нет даже при
/// гонке), выполняет рутину в изолированном контексте с таймаутом
/// (<c>timeout_sec</c>), складывает результат в тред целевого пространства и
/// долговременную память (<c>source="routine:{name}"</c>), доставляет через
/// заданный канал и эмитит <see cref="RoutineRunCompleted"/>.
/// Часы и делегаты инъектируются — тесты детерминированны и офлайн.
/// </summary>
public sealed class RoutineSchedulerService : IDisposable
{
    private const string Category = "Routines";

    private readonly RoutineStore _routines;
    private readonly IMemoryStore _memory;
    private readonly LoggingService? _log;
    private readonly Func<DateTime> _localClock;
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private readonly object _intervalGate = new();
    private readonly Dictionary<long, DateTime> _intervalNextUtc = new();
    private readonly object _runGatesLock = new();
    private readonly Dictionary<long, SemaphoreSlim> _runGates = new();
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _loop;
    private bool _disposed;

    /// <summary>Период фонового тика (дефолт 30 с; тесты вызывают TickOnceAsync напрямую).</summary>
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Сборщик утреннего брифа. Дефолт — <see cref="MorningBriefBuilder"/>
    /// поверх того же <see cref="IMemoryStore"/> и часов; можно заменить
    /// (тест/переопределённый LLM-провайдер).
    /// </summary>
    public Func<ScheduledRoutine, CancellationToken, Task<MorningBriefResult>>? BriefRunner { get; set; }

    /// <summary>
    /// Изолированный исполнитель Custom-рутин (Wave 2: LLM + allowed tools с
    /// учётом <c>MaxSteps</c>/<c>SpaceId</c>/<c>AllowedToolsJson</c>). null →
    /// Custom-рутины завершаются статусом error «runner не настроен».
    /// </summary>
    public Func<ScheduledRoutine, RoutineRunContext, CancellationToken, Task<string>>? IsolatedRunner { get; set; }

    /// <summary>Read the shared search ledger for the same root used by IsolatedRunner.</summary>
    public Func<RoutineRunContext, RoutinePaidSearchUsage>? ReadPaidSearchUsage { get; set; }
    /// <summary>
    /// Доставка результата: (название рутины, текст, канал, spaceId, runContext, ct).
    /// Внутри делегат сам раскладывает Buddy/Telegram по <see cref="RoutineDeliveryChannel"/>
    /// и фиксирует исход по каналам через <see cref="RoutineRunContext.RecordDelivery"/>
    /// ("ok"/"failed"/"off"). «failed» по запрошенному каналу переводит прогон
    /// в error; dedup «reported once» гейтится ВСЕМИ запрошенными каналами.
    /// </summary>
    public Func<string, string, RoutineDeliveryChannel, long?, RoutineRunContext, CancellationToken, Task>? Deliver { get; set; }

    /// <summary>Событие по завершении любого запуска (UI «Расписания», логи).</summary>
    public event EventHandler<RoutineRunCompletedEventArgs>? RoutineRunCompleted;

    /// <summary>Маркер «новых элементов нет» (экран 08): рутина возвращает его
    /// отдельной строкой — прогон журналируется «skipped», отправка пропускается.</summary>
    public const string NoNewItemsMarker = "NO_NEW_ITEMS";

    public RoutineSchedulerService(RoutineStore routines, IMemoryStore memory,
        LoggingService? log = null, Func<DateTime>? localClock = null)
    {
        _routines = routines ?? throw new ArgumentNullException(nameof(routines));
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _log = log;
        _localClock = localClock ?? (() => DateTime.Now);
    }

    // ---------------- жизненный цикл ----------------

    /// <summary>Запустить фоновый цикл (идемпотентно).</summary>
    public void Start()
    {
        if (_disposed || _loop != null) return;
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>Остановить цикл и дождаться завершения тика.</summary>
    public async Task StopAsync()
    {
        _shutdown.Cancel();
        if (_loop != null)
        {
            try { await _loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log?.Warn("scheduler loop stopped with error: " + ex.Message, Category); }
            _loop = null;
        }
    }

    private async Task LoopAsync()
    {
        var ct = _shutdown.Token;
        while (!ct.IsCancellationRequested)
        {
            try { await TickOnceAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { _log?.Warn("routine tick failed: " + ex.Message, Category); }

            try { await Task.Delay(TickInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shutdown.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(5)); } catch { }
        _shutdown.Dispose();
        _tickGate.Dispose();
    }

    // ---------------- проверка расписаний ----------------

    /// <summary>
    /// Один тик проверки: для каждой включённой рутины решает, пора ли запуск
    /// (слот наступил / catch-up пропущенного / интервал истёк) и запускает.
    /// Публичен — тесты двигают инъектированные часы и дёргают тики вручную.
    /// </summary>
    public async Task TickOnceAsync(CancellationToken ct = default)
    {
        await _tickGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var localNow = _localClock();
            var localDate = RoutineStore.LocalDateKey(localNow);
            var routines = await _routines.ListRoutinesAsync(enabledOnly: true, ct)
                .ConfigureAwait(false);

            foreach (var routine in routines)
            {
                if (!Enabled(routine)) continue;
                if (routine.ScheduleKind == RoutineScheduleKind.IntervalMinutes)
                {
                    var lastUtc = routine.LastRunUtc ?? DateTime.MinValue;
                    if (IsIntervalDue(routine, lastUtc))
                        await ExecuteAsync(routine, localDate, RoutineTriggerKind.Scheduled,
                            ct).ConfigureAwait(false);
                    continue;
                }

                var due = routine.DueLocalOn(DateOnly.FromDateTime(localNow));
                if (due is null) continue;
                if (localNow >= due.Value)
                {
                    if (await _routines.HasRunOnLocalDateAsync(routine.Id, localDate, ct)
                            .ConfigureAwait(false))
                        continue; // уже отработала сегодня (или catch-up её подхватил)

                    var trigger = localNow - due.Value <= TimeSpan.FromMinutes(1)
                        ? RoutineTriggerKind.Scheduled
                        : routine.CatchUpMissedToday
                            ? RoutineTriggerKind.CatchUp
                            : RoutineTriggerKind.Scheduled;

                    // «Проспали и catch-up выключен» — пропускаем запуск, но не
                    // молотим каждый тик: журналируем не будет (идемпотентный
                    // ключ не занят → следующий тик снова проверит). Чтобы не
                    // спамить — пропускаем молча.
                    if (trigger == RoutineTriggerKind.Scheduled &&
                        localNow - due.Value > TimeSpan.FromMinutes(1) &&
                        !routine.CatchUpMissedToday)
                        continue;

                    await ExecuteAsync(routine, localDate, trigger, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _tickGate.Release();
        }
    }

    private static bool Enabled(ScheduledRoutine r) => r.Enabled;

    private bool IsIntervalDue(ScheduledRoutine r, DateTime lastUtc)
    {
        var interval = TimeSpan.FromMinutes(Math.Max(1, r.IntervalMinutes));
        lock (_intervalGate)
        {
            var nextUtc = _intervalNextUtc.TryGetValue(r.Id, out var n)
                ? n
                : lastUtc + interval;
            if (DateTime.UtcNow < nextUtc) return false;
            // «Занять» слот сразу, чтобы соседние тики/RunNow не стартовали
            // второй параллельный прогон; окончательно пересчитается в конце.
            _intervalNextUtc[r.Id] = DateTime.UtcNow + interval;
            return true;
        }
    }

    private void MarkIntervalExecuted(ScheduledRoutine r)
    {
        lock (_intervalGate)
            _intervalNextUtc[r.Id] = DateTime.UtcNow + TimeSpan.FromMinutes(Math.Max(1, r.IntervalMinutes));
    }

    // ---------------- ручной запуск («Запустить сейчас») ----------------

    /// <summary>Действующий таймаут прогона, сек: дефолт 300 при ≤0 и нижняя
    /// граница 5 с — верхнего клэмпа нет, значения 300+ (и любые большие)
    /// сохраняются и исполняются как введены (bb059 #22).</summary>
    internal static int ResolveTimeoutSec(int timeoutSec) =>
        Math.Max(timeoutSec <= 0 ? 300 : timeoutSec, 5);

    /// <summary>
    /// Кнопка «Запустить сейчас»: manual-запуск с уникальным идемпотентным
    /// ключом — разрешён даже после успешного scheduled-запуска в эти сутки.
    /// </summary>
    public Task<RoutineRun?> RunNowAsync(long routineId, CancellationToken ct = default) =>
        RunNowCoreAsync(routineId, agentInitiated: false, ct);

    /// <summary>A tool-triggered manual run has no authority to spend.</summary>
    public Task<RoutineRun?> RunNowFromAgentAsync(long routineId, CancellationToken ct = default) =>
        RunNowCoreAsync(routineId, agentInitiated: true, ct);

    private async Task<RoutineRun?> RunNowCoreAsync(long routineId, bool agentInitiated, CancellationToken ct)
    {
        var routine = await _routines.GetRoutineAsync(routineId, ct).ConfigureAwait(false);
        if (routine is null) return null;
        var localDate = RoutineStore.LocalDateKey(_localClock());
        return await ExecuteAsync(routine, localDate, RoutineTriggerKind.Manual, ct, agentInitiated)
            .ConfigureAwait(false);
    }

    // ---------------- исполнение ----------------

    /// <summary>Сериализованная обёртка исполнения: запуски ОДНОЙ рутины (тик +
    /// ручной «Запустить сейчас») выполняются строго последовательно — иначе
    /// два параллельных manual-ключа пройдут TryBeginRunAsync и продублируют
    /// доставку и дедуп-отметки.</summary>
    private async Task<RoutineRun?> ExecuteAsync(ScheduledRoutine routine, string localDate,
        RoutineTriggerKind trigger, CancellationToken outerCt, bool agentInitiated = false)
    {
        var gate = RunGateFor(routine.Id);
        await gate.WaitAsync(outerCt).ConfigureAwait(false);
        try
        {
            return await ExecuteCoreAsync(routine, localDate, trigger, outerCt, agentInitiated)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private SemaphoreSlim RunGateFor(long routineId)
    {
        lock (_runGatesLock)
        {
            if (!_runGates.TryGetValue(routineId, out var gate))
                _runGates[routineId] = gate = new SemaphoreSlim(1, 1);
            return gate;
        }
    }

    private async Task<RoutineRun?> ExecuteCoreAsync(ScheduledRoutine routine, string localDate,
        RoutineTriggerKind trigger, CancellationToken outerCt, bool agentInitiated = false)
    {
        var run = await _routines.TryBeginRunAsync(routine.Id, localDate, trigger, outerCt)
            .ConfigureAwait(false);
        if (run is null)
        {
            _log?.Info($"routine #{routine.Id} «{routine.Name}»: слот {localDate} уже занят", Category);
            return null;
        }

        var runContext = new RoutineRunContext(run, agentInitiated);
        var status = RoutineRunResult.Error;
        var output = "";
        string? error = null;
        long? threadId = null;
        long? memoryItemId = null;
        var timeoutSec = ResolveTimeoutSec(routine.TimeoutSec);

        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(outerCt, timeoutCts.Token);
            var finished = await ProduceAsync(routine, runContext, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            output = finished.Text;
            status = RoutineDbNames.ResultFromDb(finished.Status);
            error = finished.Error;
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            error = $"таймаут {timeoutSec} с";
            status = RoutineRunResult.Error;
        }
        catch (OperationCanceledException)
        {
            error = "остановлено";
            status = RoutineRunResult.Error;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            status = RoutineRunResult.Error;
        }
        // Терминальный исход исполнителя (Blocked — шлюз LLM: выкл/пауза/нет
        // ключа/модели; Error — явный сбой провайдера) приоритетнее текстового
        // статуса; текст при этом остаётся частичным результатом в журнале.
        if (runContext.OutcomeStatus is { } outcomeStatus)
        {
            status = outcomeStatus;
            error = runContext.OutcomeError ?? error;
        }


        // Дедупликация экрана 08: рутина вернула маркер «новых элементов нет» —
        // статус skipped, ничего не персистим и не доставляем.
        if (status is RoutineRunResult.Ok or RoutineRunResult.Fallback
            && OutputHasNoNewItems(output))
        {
            status = RoutineRunResult.Skipped;
            output = "skipped: no new items";
            error = null;
            _log?.Info($"routine «{routine.Name}»: новых элементов нет — пропуск отправки", Category);
        }

        // Детерминированная дедупликация элементов (opt-in dedup_enabled):
        // разбираем дайджест на элементы по каноническому публичному URL,
        // отбрасываем уже присланные (routine_seen_items) и доставляем только
        // свежие строки — повтор не уходит, даже если модель проигнорировала
        // инструкцию. Нарушение формата — Error с actionable-текстом и без
        // доставки/отметок; dry/failed receipt seen-отметок не создаёт.
        if (status is RoutineRunResult.Ok or RoutineRunResult.Fallback
            && routine.Kind == RoutineKind.Custom && routine.DedupEnabled)
        {
            var dedup = await ApplyItemDedupAsync(routine, output, runContext, outerCt)
                .ConfigureAwait(false);
            output = dedup.Output;
            if (dedup.Status is { } forced)
            {
                status = forced;
                error = dedup.Error;
            }
        }

        // Результат — в тред пространства и долговременную память (виден из
        // любого чата/пространства через memory recall).
        if (status is RoutineRunResult.Ok or RoutineRunResult.Fallback)
        {
            try
            {
                (threadId, memoryItemId) = await PersistResultAsync(routine, output, outerCt)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Warn($"routine «{routine.Name}»: не удалось сохранить результат: {ex.Message}", Category);
            }
        }

        // A failed, skipped or cancelled run can still have sent a paid query.
        if (routine.Kind == RoutineKind.Custom && ReadPaidSearchUsage is { } readUsage)
        {
            try { run.PaidSearchUsage = readUsage(runContext); }
            catch (Exception ex) { _log?.Warn($"routine #{routine.Id}: search accounting unavailable: {ex.Message}", Category); }
        }

        // Доставка — ДО записи журнала: факт «ушло/не ушло» по каналам
        // (runContext.Deliveries) попадает в строку журнала, а «reported once»
        // гейтится реальным успехом — при сбое всех каналов элементы останутся
        // «новыми» и уйдут следующим прогоном.
        if (Deliver != null && status is RoutineRunResult.Ok or RoutineRunResult.Fallback)
        {
            try
            {
                await Deliver(routine.Name, output, routine.DeliveryChannel,
                    routine.SpaceId, runContext, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Warn($"routine «{routine.Name}»: доставка не удалась: {ex.Message}", Category);
                runContext.MarkDeliveryFailed(routine.DeliveryChannel);
            }
        }

        // «failed» по запрошенному каналу (в т.ч. упавший Telegram при
        // channel=Both + buddy ok) — прогон Error: результат сохранён выше,
        // но пользователь должен видеть сбой доставки. «off» — не ошибка.
        if (runContext.FailedDeliveryChannels(routine.DeliveryChannel) is { } failedChannels)
        {
            status = RoutineRunResult.Error;
            error = UiText.Tr("доставка не удалась: ", "delivery failed: ") + failedChannels;
        }

        try
        {
            await _routines.CompleteRunAsync(run.Id, status, output, error,
                threadId, memoryItemId, run.PaidSearchUsage,
                new RoutineRunTelemetry(runContext.ToolUses, runContext.PromptTokens,
                    runContext.CompletionTokens, runContext.Deliveries),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Warn($"routine «{routine.Name}»: журнал не обновлён: {ex.Message}", Category);
        }

        // Дедуп: реально ушедшие элементы фиксируем ТОЛЬКО после подтверждённой
        // доставки («reported once», а не «seen once») по ВСЕМ запрошенным
        // каналам — «buddy ok» не дедупит упавший telegram. Делегат без отметок
        // (Deliveries==null) считаем успешным — старое поведение.
        if (status is RoutineRunResult.Ok or RoutineRunResult.Fallback
            && Deliver != null
            && runContext.SentItems is { Count: > 0 } sentItems
            && runContext.DeliverySatisfied(routine.DeliveryChannel))
        {
            try
            {
                var rid = routine.Id.ToString(CultureInfo.InvariantCulture);
                await _routines.MarkItemsSeenAsync(rid, sentItems,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Warn($"routine «{routine.Name}»: seen-отметки не записаны: {ex.Message}", Category);
            }
        }

        run.Status = status;
        run.OutputText = output;
        run.ErrorText = error;
        run.ThreadId = threadId;
        run.MemoryItemId = memoryItemId;
        run.ToolsUsed = runContext.ToolUses;
        run.PromptTokens = runContext.PromptTokens;
        run.CompletionTokens = runContext.CompletionTokens;
        run.Deliveries = runContext.Deliveries;
        run.FinishedUtc = DateTime.UtcNow;

        if (routine.ScheduleKind == RoutineScheduleKind.IntervalMinutes)
            MarkIntervalExecuted(routine);

        RoutineRunCompleted?.Invoke(this, new RoutineRunCompletedEventArgs
        {
            Routine = routine,
            Run = run,
        });
        return run;
    }

    /// <summary>Текст результата: бриф — через BriefRunner, custom — через IsolatedRunner.</summary>
    private async Task<MorningBriefResult> ProduceAsync(ScheduledRoutine routine,
        RoutineRunContext runContext, CancellationToken ct)
    {
        if (routine.Kind == RoutineKind.MorningBrief)
        {
            var runner = BriefRunner ?? DefaultBriefRunner();
            return await runner(routine, ct).ConfigureAwait(false);
        }

        if (IsolatedRunner is null)
            return new MorningBriefResult("", RoutineDbNames.ErrorStatus,
                Array.Empty<MorningBriefFact>(), "IsolatedRunner не настроен");
        var text = await IsolatedRunner(routine, runContext, ct).ConfigureAwait(false);
        return new MorningBriefResult(text ?? "", RoutineDbNames.OkStatus,
            Array.Empty<MorningBriefFact>(), null);
    }

    private Func<ScheduledRoutine, CancellationToken, Task<MorningBriefResult>> DefaultBriefRunner()
    {
        var builder = new MorningBriefBuilder(_memory, localClock: _localClock);
        return (_, ct) => builder.BuildAsync(ct);
    }

    /// <summary>
    /// Тред целевого пространства + долговременный факт source="routine:{name}"
    /// (§4.2 «Общая видимость результата»): следующий вопрос из любого чата
    /// находит выжимку через memory_search/recall.
    /// </summary>
    private async Task<(long ThreadId, long MemoryItemId)> PersistResultAsync(
        ScheduledRoutine routine, string output, CancellationToken ct)
    {
        var meeting = new MemoryMeeting
        {
            Title = $"⚙ {routine.Name}",
            ProjectId = routine.SpaceId,
            StartedAtUtc = DateTime.UtcNow,
            EndedAtUtc = DateTime.UtcNow,
            MemoryMode = "smart",
            UseMemory = true,
            WriteMemory = true,
            Summary = output,
            ThreadKind = "chat",
        };
        var threadId = _memory.UpsertMeeting(meeting);
        try
        {
            await _memory.UpdateMeetingThreadMetaAsync(threadId, routine.SpaceId,
                "chat", null, null, "pinned", ct).ConfigureAwait(false);
        }
        catch { /* мета необязательна */ }

        var item = new MemoryItem
        {
            ScopeType = routine.SpaceId.HasValue ? MemoryScopeType.Project : MemoryScopeType.Global,
            ScopeId = routine.SpaceId,
            Type = MemoryItemType.Fact,
            Content = $"Результат рутины «{routine.Name}»:\n{output}",
            Importance = 0.7,
            Confidence = 1.0,
            Status = MemoryItemStatus.Active,
            SourceMeetingId = threadId,
            Source = $"routine:{routine.Name}",
        };
        var itemId = _memory.InsertItem(item);
        return (threadId, itemId);
    }

    /// <summary>
    /// Хостовая дедупликация для рутин с <see cref="ScheduledRoutine.DedupEnabled"/>:
    /// парсит вывод исполнителя по контракту «одна строка — один linked-элемент»,
    /// фильтрует элементы через routine_seen_items и возвращает дайджест только
    /// из свежих (ограниченный <see cref="RoutineDigestItems.MaxDeliveredItems"/>).
    /// Все элементы уже присланы → Skipped; нарушение формата → Error с
    /// actionable-текстом; свежие элементы записываются в runContext.SentItems —
    /// пометка «отправлено» коммитится только после подтверждённой доставки,
    /// поэтому dry/failed receipt ничего не помечает.
    /// </summary>
    private async Task<(string Output, RoutineRunResult? Status, string? Error)> ApplyItemDedupAsync(
        ScheduledRoutine routine, string output, RoutineRunContext runContext, CancellationToken ct)
    {
        var parse = RoutineDigestItems.Parse(output);
        if (parse.HasViolations)
        {
            var reason = UiText.Tr(
                "дедуп-дайджест: нарушен формат ответа (",
                "dedup digest: response format violation (")
                + RoutineDigestItems.DescribeViolations(parse.Violations)
                + UiText.Tr(
                    ") — каждая непустая строка должна быть элементом '- [название](https://url)' либо единственной строкой NO_NEW_ITEMS; отправка отменена, элементы не отмечены",
                    ") — every non-empty line must be an item '- [title](https://url)' or the sole NO_NEW_ITEMS line; delivery cancelled, nothing marked sent");
            _log?.Warn($"routine «{routine.Name}»: dedup format violation — {reason}", Category);
            return (output, RoutineRunResult.Error, reason);
        }
        if (parse.Items.Count == 0)
        {
            var reason = UiText.Tr(
                "дедуп-дайджест: ответ не содержит элементов — пришлите список '- [название](https://url)' или ровно одну строку NO_NEW_ITEMS; отправка отменена",
                "dedup digest: response contains no items — send a '- [title](https://url)' list or exactly one NO_NEW_ITEMS line; delivery cancelled");
            _log?.Warn($"routine «{routine.Name}»: dedup output empty — {reason}", Category);
            return (output, RoutineRunResult.Error, reason);
        }

        var rid = routine.Id.ToString(CultureInfo.InvariantCulture);
        List<RoutineSeenItem> fresh;
        try
        {
            fresh = await _routines.FilterNewItemsAsync(rid,
                parse.Items.Select(i => i.ToSeenItem()), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Без seen-списка фильтровать нельзя — не доставляем, иначе возможны повторы.
            _log?.Warn($"routine «{routine.Name}»: dedup filter unavailable: {ex.Message}", Category);
            return (output, RoutineRunResult.Error,
                UiText.Tr("дедуп-дайджест: не удалось прочитать список присланного — ",
                    "dedup digest: cannot read the seen-items list — ") + ex.Message);
        }

        if (fresh.Count == 0)
        {
            _log?.Info($"routine «{routine.Name}»: все {parse.Items.Count} элементов уже присланы — пропуск отправки", Category);
            return ("skipped: no new items", RoutineRunResult.Skipped, null);
        }

        // Граница длины отчёта: сверх лимита свежие элементы НЕ отмечаются seen —
        // они не были доставлены и уйдут следующим прогоном.
        var deliverable = fresh.Take(RoutineDigestItems.MaxDeliveredItems).ToList();
        var freshKeys = new HashSet<string>(deliverable.Select(i => i.ItemKey), StringComparer.Ordinal);
        var deliveredItems = parse.Items.Where(i => freshKeys.Contains(i.ItemKey)).ToList();
        foreach (var item in deliveredItems)
            runContext.RecordSentItem(item.ToSeenItem());
        var rebuilt = RoutineDigestItems.BuildDigest(deliveredItems);
        _log?.Info($"routine «{routine.Name}»: dedup digest {deliveredItems.Count} новых из {parse.Items.Count} (всего свежих {fresh.Count})", Category);
        return (rebuilt, null, null);
    }

    // ---------------- дедупликация отправленного (routine_seen_items) ----------------

    /// <summary>
    /// Системный промпт для custom-рутин (вызывается из App.Routines при
    /// IsolatedRunner): контракт «только новое + 1–2 сообщения» и список
    /// уже присланных элементов из routine_seen_items (до <paramref name="limit"/>).
    /// </summary>
    public async Task<string> BuildRoutineSystemPromptAsync(ScheduledRoutine routine,
        int limit = 40, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(routine);
        var sb = new StringBuilder(512);
        sb.Append("АНТИСПАМ: в Telegram уходит 1–2 компактных сообщения на прогон ")
          .Append("(объединяй всё в одну сводку). ")
          .Append("ДЕДУПЛИКАЦИЯ: отправляй ТОЛЬКО новые элементы, которых нет в списке ")
          .Append("«уже прислано» ниже; если новых нет — ответь ровно одной строкой '")
          .Append(NoNewItemsMarker).Append("' и ничего не отправляй.");
        if (routine.Kind == RoutineKind.Custom && routine.DedupEnabled)
            sb.Append(" ФОРМАТ ОТВЕТА (обязателен для этой рутины): только Markdown-список, ")
              .Append("одна строка — один элемент вида '- [название](полный https-URL элемента) — детали'. ")
              .Append("Ссылка — канонический публичный URL элемента: хост сам нормализует регистр и ")
              .Append("utm/fbclid/gclid-трекеры, отбрасывает повторы и считает строки без ссылки ")
              .Append("ошибкой формата (прогон проваливается, ничего не отправляется). Без вступлений, ")
              .Append("заголовков и итоговых абзацев.");
        List<RoutineSeenItem> seen;
        try
        {
            seen = await _routines.ListSeenItemsAsync(
                routine.Id.ToString(CultureInfo.InvariantCulture), limit, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Warn($"routine «{routine.Name}»: seen-list не прочитан: {ex.Message}", Category);
            seen = new List<RoutineSeenItem>();
        }
        if (seen.Count > 0)
        {
            sb.Append("\n\nУже прислано ранее (item_key / заголовок / url / дата UTC):");
            foreach (var s in seen)
            {
                sb.Append("\n- ").Append(s.ItemKey);
                if (!string.IsNullOrEmpty(s.Title)) sb.Append(" — ").Append(s.Title);
                if (!string.IsNullOrEmpty(s.Url)) sb.Append(" <").Append(s.Url).Append('>');
                if (s.SentAtUtc.HasValue)
                    sb.Append(" (").Append(s.SentAtUtc.Value.ToString("yyyy-MM-dd",
                        CultureInfo.InvariantCulture)).Append(')');
            }
        }
        return sb.ToString();
    }

    /// <summary>«Новых элементов нет»: весь вывод — маркерная строка
    /// (NO_NEW_ITEMS отдельной строкой, или целиком 'no new items' / 'skipped: no new items').</summary>
    internal static bool OutputHasNoNewItems(string? output)
    {
        var s = (output ?? "").Trim();
        if (s.Length == 0) return false;
        if (s.Equals("no new items", StringComparison.OrdinalIgnoreCase)
            || s.Equals("skipped: no new items", StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var line in s.Split('\n'))
            if (line.Trim().Equals(NoNewItemsMarker, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}
