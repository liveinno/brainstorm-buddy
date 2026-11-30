using BrainstormBuddy.Config;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Memory.Jobs;

/// <summary>
/// Фоновый worker memory-pipeline. Строго один job за раз — порядок важен
/// (consolidation/embed зависят от результата extraction). Цикл:
/// RequeueStale → ClaimJob → dispatch по <see cref="MemoryJob.Kind"/> → FinishJob.
/// Запускается из App как фоновая задача (Task.Run(worker.RunAsync)).
/// Ошибка handler'а → retry с backoff 30s·attempts; после <see cref="MaxAttempts"/>
/// попыток job уходит в failed. Незнакомый kind — сразу failed.
/// Memory-ошибки не должны ломать приложение: луп ловит всё и пишет в лог.
/// </summary>
public sealed class MemoryJobWorker
{
    internal const int MaxAttempts = 5;
    private const string LogCategory = "Memory";
    private static readonly TimeSpan RetryBase = TimeSpan.FromSeconds(30);

    private readonly IMemoryStore _store;
    private readonly IReadOnlyDictionary<string, Func<MemoryJob, Task<string?>>> _handlers;
    private readonly MemoryConfig _cfg;
    private readonly LoggingService? _log;
    private readonly TimeSpan _idleDelay;

    /// <summary>Будильник для <see cref="WakeUp"/>: один TCS на ожидание, swap+complete.</summary>
    private readonly object _wakeGate = new();
    private TaskCompletionSource _wakeTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Текущий сигнал пробуждения (новый TCS после каждого WakeUp).</summary>
    private Task WakeSignal { get { lock (_wakeGate) return _wakeTcs.Task; } }

    /// <summary>
    /// <paramref name="handlers"/> — dispatch по Kind; handler возвращает null при
    /// успехе или строку ошибки (worker сам решает retry/fail).
    /// </summary>
    public MemoryJobWorker(IMemoryStore store,
        IReadOnlyDictionary<string, Func<MemoryJob, Task<string?>>> handlers,
        MemoryConfig cfg, LoggingService? log = null, TimeSpan? idleDelay = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _handlers = handlers ?? throw new ArgumentNullException(nameof(handlers));
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
        _log = log;
        _idleDelay = idleDelay ?? TimeSpan.FromSeconds(1);
    }

    /// <summary>Фоновый луп до отмены. Пустая очередь → короткий sleep и снова poll.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        _log?.Info("memory job worker started", LogCategory);
        while (!ct.IsCancellationRequested)
        {
            bool didWork = false;
            try
            {
                didWork = await ProcessNextAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Memory не должна ронять host-приложение.
                _log?.Error("memory job loop error", ex, LogCategory);
            }

            if (!didWork)
            {
                try
                {
                    // WakeUp() (новая джоба/exit-flush) прерывает idle-сон мгновенно.
                    await Task.WhenAny(Task.Delay(_idleDelay, ct), WakeSignal).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
            }
        }
        _log?.Info("memory job worker stopped", LogCategory);
    }

    /// <summary>
    /// Одна итерация: requeue зависших running → claim → выполнить → finish.
    /// Возвращает true, если job был обработан (false = очередь пуста).
    /// </summary>
    internal async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        var stale = TimeSpan.FromSeconds(Math.Max(1, _cfg.JobStaleSec));
        _store.RequeueStale(stale);

        var job = _store.ClaimJob(stale);
        if (job == null)
            return false;

        if (!_handlers.TryGetValue(job.Kind, out var handler))
        {
            _log?.Warn($"memory job {job.Id}: unknown kind '{job.Kind}'", LogCategory);
            _store.FinishJob(job.Id, $"unknown kind '{job.Kind}'");
            return true;
        }

        string? error;
        try
        {
            error = await handler(job).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Error($"memory job {job.Id} ({job.Kind}) handler failed", ex, LogCategory);
            error = ex.Message;
        }

        if (error == null)
        {
            _store.FinishJob(job.Id);
            return true;
        }

        // Отмена (shutdown/ct) — job возвращаем в pending без расхода attempt
        // и без backoff: AskAsync при отмене возвращает Canceled/ошибку, а не бросает.
        if (ct.IsCancellationRequested)
        {
            job.Status = "pending";
            job.Error = "canceled";
            job.RunAfterUtc = null;
            return true;
        }

        // «fatal: …» — безусловный провал без ретраев (битый payload, встреча
        // удалена): повторять бессмысленно, сразу failed.
        if (error.StartsWith("fatal:", StringComparison.OrdinalIgnoreCase))
        {
            var reason = error["fatal:".Length..].TrimStart();
            _store.FinishJob(job.Id, reason);
            _log?.Warn($"memory job {job.Id} ({job.Kind}) failed permanently (fatal): {reason}", LogCategory);
            return true;
        }

        // ClaimJob уже инкрементировал Attempts: 1..MaxAttempts.
        if (job.Attempts >= MaxAttempts)
        {
            _store.FinishJob(job.Id, error);
            _log?.Warn($"memory job {job.Id} ({job.Kind}) failed permanently " +
                $"after {job.Attempts} attempts: {error}", LogCategory);
        }
        else
        {
            // Retry с экспоненциальным backoff: RunAfterUtc = now + 30s·attempts.
            // Persistence: InMemoryMemoryStore персистит мутации по ссылке;
            // SqliteMemoryStore — identity-map, поля сливаются write-back'ом
            // на следующих ClaimJob/ListJobs/RequeueStale (подтверждено M2).
            var delay = RetryBase * job.Attempts;
            job.Status = "pending";
            job.Error = error;
            job.RunAfterUtc = DateTime.UtcNow + delay;
            _log?.Info($"memory job {job.Id} ({job.Kind}): попытка {job.Attempts}/{MaxAttempts} не удалась, " +
                $"повтор через {delay.TotalSeconds:0}s — {error}", LogCategory);
        }
        return true;
    }

    /// <summary>
    /// Разбудить фоновый луп досрочно (§4.4: свежепоставленная summarize/extract
    /// джоба не должна ждать _idleDelay). Безопасно из любого потока; no-op,
    /// если worker не ждёт.
    /// </summary>
    public void WakeUp()
    {
        TaskCompletionSource tcs;
        lock (_wakeGate)
        {
            tcs = _wakeTcs;
            _wakeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        tcs.TrySetResult();
    }

    /// <summary>
    /// Дождаться дренажа очереди (§4.4: exit-flush на закрытии/новой встрече):
    /// прогоняет pending-джобы сам (тот же claim/handler/finish путь), пока
    /// pending+running не опустеет или не истечёт timeout. Фоновый RunAsync
    /// при этом может работать параллельно — оба делят очередь через ClaimJob.
    /// Возвращает true, если очередь пуста к дедлайну; ct — отмена ожидания.
    /// </summary>
    public async Task<bool> WaitForPendingJobsAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try { await ProcessNextAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }

            var pending = PendingCount();
            if (pending == 0) return true;
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return false;
            try { await Task.Delay(left > TimeSpan.FromMilliseconds(100) ? TimeSpan.FromMilliseconds(100) : left, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return PendingCount() == 0; }
        }
    }

    private int PendingCount()
    {
        try { return _store.ListJobs("pending").Count + _store.ListJobs("running").Count; }
        catch { return 0; }
    }
}
