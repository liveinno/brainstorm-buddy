using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using BrainstormBuddy.Config;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Voice.Tts;

/// <summary>
/// Координатор жизненного цикла локальных TTS-движков внутри процесса BrainstormBuddy.
///
/// Обязанности:
/// - автовыбор "auto": Qwen3-TTS 0.6B ONNX (GPU/DirectML) -> Silero 5.6 (CPU);
///    с видимой причиной перехода в статусе. 2.61.0: Qwen3-TTS по умолчанию
///    выключен (см. _qwenEnabled / BUDDY_QWEN_TTS) — auto и сохранённый
///    "qwen3-tts" нормализуются в Silero 5.6, реализация сохранена для ре-энейбла;
///  - кеш прогретого движка между фразами (модель не выгружается между репликами);
///  - сериализация смены модели/выгрузки относительно активных синтезов;
///  - мгновенная отмена: CancellationToken пробрасывается в движок без очередей;
///  - автовыгрузка по таймауту простоя после закрытия VoiceWindow, немедленная
///    выгрузка при UnloadModelsOnClose, ручная UnloadAllAsync, повторный прогрев
///    при повторном открытии окна;
///  - честный опрос NVIDIA GPU через ограниченный вызов nvidia-smi (отсутствие
///    утилиты — прозрачный "GPU недоступен", без процесс-глобальных kill и Python).
/// </summary>
public sealed class LocalTtsManager : ILocalTtsManager
{
    // ── Тестовые крючки (internal ctor): фабрика движков, резолвер каталогов,
    // GPU-зонд, задержка. Плюс qwenEnabled — явный override флага доступности
    // Qwen3-TTS (см. _qwenEnabled): продакшн читает окружение, тесты задают явно.
    internal delegate ILocalTtsEngine EngineFactory(
        LocalTtsEngineKind kind, VoiceLocalConfig config, LocalTtsModelLayout layout);

    /// <summary>
    /// Понятные этапы прогрева для баннера VoiceWindow: загрузка весов → прогрев
    /// движка → готовность. Эмитится только из EnsureWarmAsync (сериализовано
    /// под _gate), поэтому порядок событий монотонен. Не входит в ILocalTtsManager —
    /// подписчикам нужен конкретный тип (LocalCascadeVoiceTransport подписывает
    /// кастом); прогреваемый интерфейс пришлось бы расширять у всех фейков.
    /// </summary>
    public event Action<TtsWarmupProgress>? WarmupProgress;


    // 2.61.0: Qwen3-TTS отключён в рантайме (ONNX-веса ~5.6 ГБ, долгий CPU-путь).
    // При false любой выбор (в т.ч. сохранённый "qwen3-tts"/"auto") нормализуется
    // в Silero 5.6: Qwen не инспектируется, не докачивается и не создаётся. Код
    // движка остаётся — ре-энейбл одной переменной окружения BUDDY_QWEN_TTS=1.
    private readonly bool _qwenEnabled;

    private readonly LoggingService? _logger;
    private readonly EngineFactory _engineFactory;
    private readonly Func<VoiceLocalConfig, LocalTtsModelLayout> _layoutResolver;
    private readonly Func<LocalTtsGpuMemoryInfo> _gpuProbe;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly ILocalTtsModelDownloader? _modelDownloader;

    // Сериализация выбора/смены движка и выгрузки относительно старта синтезов.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _idleLock = new();

    private LoadedEngine? _active;                    // прогретый движок (под _gate)
    private LocalTtsEngineStatus? _currentStatus;     // последний опубликованный статус
    private int _activeOps;                           // идущие синтезы (Interlocked)
    private TaskCompletionSource _opsDrained = NewDrainedSource();

    private CancellationTokenSource? _idleCts;        // таймер автовыгрузки (под _idleLock)
    private bool _voiceWindowOpen;                    // окно голосового режима открыто
    private DateTime _lastUsedUtc;                    // конец последнего синтеза (под _idleLock) — сдвигает дедлайн idle-выгрузки
    private VoiceLocalConfig? _lastConfig;            // последний конфиг для автовыгрузки
    private volatile bool _disposed;
    // Кеш референса атомарен (пара ключ+значение): BuildRequest читается и под
    // _gate, и из потокового синтеза после отпуска gate - раздельные поля
    // рвались пополам (ключа нового конфига + референс предыдущего).
    private VoiceRefCacheEntry? _refCache;

    private sealed record LoadedEngine(
        ILocalTtsEngine Engine,
        string Fingerprint,
        LocalTtsEngineStatus Status);

    private sealed record VoiceRefCacheEntry(string Key, LocalTtsVoiceReference? Reference);

    /// <summary>
    /// Доступен ли Qwen3-TTS в рантайме. 2.61.0: выключен по умолчанию; включение
    /// только для разработческих прогонов — переменная окружения BUDDY_QWEN_TTS
    /// ("1"/"true"/"yes", регистронезависимо) ПЛЮС наличие бинарей ElBruno рядом
    /// с Core.dll: Release-publish без -p:BuddyQwenTtsShip=true стрипает
    /// ElBruno.* из выхода (ExcludeAssets="runtime"), и флаг там ни к чему не
    /// приведёт — статус честно сообщит "движок снят", а не упадёт на загрузке
    /// типа. UI и installer Qwen не несут.
    /// </summary>
    internal static bool IsQwenRuntimeEnabled()
    {
        var v = Environment.GetEnvironmentVariable("BUDDY_QWEN_TTS");
        return v != null
            && (v.Equals("1", StringComparison.OrdinalIgnoreCase)
                || v.Equals("true", StringComparison.OrdinalIgnoreCase)
                || v.Equals("yes", StringComparison.OrdinalIgnoreCase))
            && File.Exists(Path.Combine(AppContext.BaseDirectory, "ElBruno.QwenTTS.Core.dll"))
            && File.Exists(Path.Combine(AppContext.BaseDirectory, "ElBruno.QwenTTS.VoiceCloning.dll"));
    }

    public LocalTtsManager(LoggingService? logger = null)
        : this(null, null, null, logger, modelDownloader: new LocalTtsModelDownloader())
    {
    }

    internal LocalTtsManager(
        EngineFactory? engineFactory,
        Func<LocalTtsGpuMemoryInfo>? gpuProbe,
        Func<TimeSpan, CancellationToken, Task>? delay,
        LoggingService? logger = null,
        Func<VoiceLocalConfig, LocalTtsModelLayout>? layoutResolver = null,
        ILocalTtsModelDownloader? modelDownloader = null,
        bool? qwenEnabled = null)
    {
        _logger = logger;
        _engineFactory = engineFactory ?? CreateEngine;
        _layoutResolver = layoutResolver ?? (cfg => LocalTtsModelResolver.Resolve(cfg));
        _gpuProbe = gpuProbe ?? QueryNvidiaSmi;
        _delay = delay ?? ((ts, ct) => Task.Delay(ts, ct));
        _modelDownloader = modelDownloader;
        _qwenEnabled = qwenEnabled ?? IsQwenRuntimeEnabled();
    }

    // ────────────────────────── Статус ──────────────────────────

    public string ActiveEngineSummary =>
        _active is { } e
            ? $"{e.Engine.DisplayName} [{e.Engine.ActiveBackend}]"
            : "Локальный TTS не загружен";

    public LocalTtsEngineStatus? CurrentStatus => _currentStatus;
    public long? ActiveTensorPayloadBytes => (Volatile.Read(ref _active)?.Engine as SileroV56TtsEngine)?.TensorPayloadBytes;

    public event Action<LocalTtsEngineStatus>? StatusChanged;

    /// <inheritdoc />
    public event Action<string>? DownloadProgress;

    /// <summary>Статусы доступных движков для карточки настроек (без загрузки весов).
    /// При выключенном Qwen возвращает только Silero — недоступный движок не
    /// «висит» в списке со статусом-заглушкой.</summary>
    public IReadOnlyList<LocalTtsEngineStatus> InspectAll(VoiceLocalConfig config)
    {
        var result = new List<LocalTtsEngineStatus>(2);
        var active = _active;
        var kinds = _qwenEnabled
            ? new[] { LocalTtsEngineKind.Qwen3Tts, LocalTtsEngineKind.SileroV56 }
            : new[] { LocalTtsEngineKind.SileroV56 };
        foreach (var kind in kinds)
        {
            if (active != null && KindOfEngine(active.Engine) == kind)
            {
                result.Add(SafeInspect(active.Engine, config, active.Status));
                continue;
            }
            var layout = SafeResolveLayout(config);
            ILocalTtsEngine probe;
            try
            {
                probe = _engineFactory(kind, config, layout);
            }
            catch (Exception ex)
            {
                result.Add(new LocalTtsEngineStatus(
                    Available: false, EngineId: EngineIdOf(kind), DisplayName: DisplayNameOf(kind),
                    ActiveBackend: "-", IsLoaded: false, ModelPath: "", EstimatedVramMb: 0,
                    ErrorMessage: ex.Message));
                continue;
            }
            try
            {
                result.Add(probe.InspectStatus(config));
            }
            catch (Exception ex)
            {
                result.Add(new LocalTtsEngineStatus(
                    Available: false, EngineId: probe.EngineId, DisplayName: probe.DisplayName,
                    ActiveBackend: probe.ActiveBackend, IsLoaded: false,
                    ModelPath: "", EstimatedVramMb: 0, ErrorMessage: ex.Message));
            }
            finally
            {
                // Транзитный инспектор: веса не грузились, DisposeAsync дёшев.
                // Метод синхронный по контракту — блокируемся только на дешёвый Dispose.
                try { probe.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                catch (Exception ex) { _logger?.Debug($"TTS inspect dispose: {ex.Message}", "VoiceTts"); }
            }
        }
        return result;
    }

    // ─────────────────────── GPU-зонд (nvidia-smi) ───────────────────────

    /// <summary>
    /// Опрос памяти NVIDIA GPU через ограниченный процесс nvidia-smi (2,5 с).
    /// Отсутствие утилиты/GPU/драйвера — честный HasNvidiaGpu=false, без исключений наружу.
    /// </summary>
    public LocalTtsGpuMemoryInfo QueryGpuMemory()
    {
        try
        {
            return _gpuProbe();
        }
        catch (Exception ex)
        {
            _logger?.Warn($"nvidia-smi probe failed: {ex.Message}", "VoiceTts");
            return new LocalTtsGpuMemoryInfo(false, "", 0, 0, 0);
        }
    }

    internal static LocalTtsGpuMemoryInfo QueryNvidiaSmi()
    {
        var exe = FindNvidiaSmi();
        if (exe == null)
        {
            return new LocalTtsGpuMemoryInfo(false, "", 0, 0, 0);
        }

        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = "--query-gpu=name,memory.used,memory.free,memory.total --format=csv,noheader,nounits",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            // stderr НЕ перенаправляем: недренируемый полный пайп блокировал бы
            // дочку, и спасал только таймаут Kill — классический deadlock на выводе.
            CreateNoWindow = true,
        };

        try
        {
            if (!process.Start())
            {
                return new LocalTtsGpuMemoryInfo(false, "", 0, 0, 0);
            }
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var exited = process.WaitForExit(2500);
            if (!exited)
            {
                try { process.Kill(); } catch { /* процесс уже завершился */ }
                return new LocalTtsGpuMemoryInfo(false, "", 0, 0, 0);
            }
            // stdout уже дренируется ReadToEndAsync — после Exit читаем безопасно.
            var line = stdoutTask.GetAwaiter().GetResult()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (line == null || process.ExitCode != 0)
            {
                return new LocalTtsGpuMemoryInfo(false, "", 0, 0, 0);
            }
            var parts = line.Split(',');
            if (parts.Length < 4)
            {
                return new LocalTtsGpuMemoryInfo(false, "", 0, 0, 0);
            }
            long Parse(string s) =>
                long.TryParse(s.Trim(), out var v) ? v : 0;
            return new LocalTtsGpuMemoryInfo(
                HasNvidiaGpu: true,
                GpuName: parts[0].Trim(),
                UsedVramMb: Parse(parts[1]),
                FreeVramMb: Parse(parts[2]),
                TotalVramMb: Parse(parts[3]));
        }
        catch (Exception)
        {
            // Утилита есть на диске, но не запускается — честно «GPU недоступна».
            return new LocalTtsGpuMemoryInfo(false, "", 0, 0, 0);
        }
    }

    private static string? FindNvidiaSmi()
    {
        // Штатный путь NVSMI в Program Files, затем PATH.
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidate = Path.Combine(pf, "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe");
        if (File.Exists(candidate)) return candidate;
        var pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
        if (!string.IsNullOrWhiteSpace(pf86))
        {
            candidate = Path.Combine(pf86, "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe");
            if (File.Exists(candidate)) return candidate;
        }
        // PATH: Process.Start("nvidia-smi") сам разрешит — вернём имя, Start отловит отсутствие.
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var c = Path.Combine(dir.Trim(), "nvidia-smi.exe");
                if (File.Exists(c)) return c;
            }
            catch { /* недоступный каталог PATH */ }
        }
        return null;
    }

    // ─────────────────────── Прогрев / выбор движка ───────────────────────

    /// <summary>
    /// Гарантирует прогретый движок под конфиг: кешированный возвращается как есть,
    /// при смене настроек старый дожидается конца синтезов и выгружается.
    /// В "auto" недоступный Qwen3-TTS заменяется на Silero 5.6 с видимой причиной.
    /// Ошибки возвращаются в статусе (Available=false + ErrorMessage), не бросаясь наружу.
    /// </summary>
    public async Task<LocalTtsEngineStatus> EnsureWarmAsync(VoiceLocalConfig config, CancellationToken ct = default)
    {
        // «Checking» — до ожидания gate: баннер в окне появляется сразу,
        // даже если прогрев ещё ждёт завершения текущего синтеза.
        EmitWarmup(new TtsWarmupProgress(TtsWarmupStage.Checking,
            "Проверяю голосовую модель…", Percent: null));
        LocalTtsEngineStatus status;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            status = await EnsureWarmInsideGateAsync(config, ct).ConfigureAwait(false);
            // Запись статуса под gate: раньше писали ПОСЛЕ отпуска — два параллельных
            // EnsureWarm публиковали статусы в обратном порядке, и «unloaded» от
            // старой попытки перекрывал свежий «loaded».
            _currentStatus = status;
        }
        finally
        {
            _gate.Release();
        }
        PublishStatus(status);
        // Терминальная точка прогресса — только когда статус зафиксирован и
        // опубликован. Готовность объявляется по статусу движка; реальный
        // аудио-сигнал подтверждает транспорт приветствием (IsAudioVerified
        // доедет от него отдельным событием).
        EmitWarmup(status.Available && status.IsLoaded
            ? new TtsWarmupProgress(TtsWarmupStage.Ready, "Голос готов",
                Percent: 100, IsAudioVerified: false)
            : new TtsWarmupProgress(TtsWarmupStage.Failed,
                status.ErrorMessage ?? "Не удалось подготовить голосовой движок"));
        return status;
    }

    /// <summary>Тело EnsureWarmAsync под уже захваченным _gate (используется и стартом синтеза).</summary>
    private async Task<LocalTtsEngineStatus> EnsureWarmInsideGateAsync(
        VoiceLocalConfig config, CancellationToken ct)
    {
        ThrowIfDisposed();
        var layout = SafeResolveLayout(config);
        var fingerprint = Fingerprint(config, layout);

        // Кеш: движок прогрет и конфиг не менялся → переиспользуем без перезагрузки весов.
        if (_active is { } cached && cached.Fingerprint == fingerprint)
        {
            if (cached.Engine.IsLoaded)
            {
                return cached.Status;
            }
            // Движок разгрузился снаружи (маловероятно, но честно): догреваем его же.
            try
            {
                await cached.Engine.WarmupAsync(BuildRequest("", config, layout), ct).ConfigureAwait(false);
                var refreshed = RefreshStatus(cached.Engine, config, cached.Status);
                _active = cached with { Status = refreshed };
                return refreshed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.Warn($"TTS re-warm failed ({cached.Engine.EngineId}): {ex.Message}", "VoiceTts");
                await DisposeActiveInsideGateAsync(ct).ConfigureAwait(false);
            }
        }

        var requested = ParseEngineKind(config.TtsEngine, _qwenEnabled);
        var plan = BuildCandidatePlan(requested, config, layout);

        var errors = new List<string>(2);

        // Докачка при первом запуске: модели нет ни в одном корне — скачиваем в
        // фоне с видимым прогрессом, вместо мгновенного «модель не найдена».
        // Выбор объёма: явный выбор честим как просили; "auto" сначала тянет
        // лёгкий Silero (~141 МБ — быстрый первый голос), тяжёлый Qwen3-TTS
        // (~5.6 ГБ) качаем только если Silero тоже недоступен. Прогресс виден
        // через DownloadProgress — трафик не уходит молча.
        // 2.61.0: при выключенном Qwen докачиваем только Silero — requested
        // уже нормализован парсером, но страхуемся от прямого kind-запроса.
        if (_modelDownloader != null && plan.Any(c => !c.ModelPresent))
        {
            var want = layout.SileroModelPath == null
                ? LocalTtsEngineKind.SileroV56
                : _qwenEnabled && requested == LocalTtsEngineKind.Qwen3Tts
                    ? LocalTtsEngineKind.Qwen3Tts
                    : (LocalTtsEngineKind?)null;
            if (want is { } kindToFetch)
            {
                var progress = new Progress<string>(msg =>
                {
                    _logger?.Info($"TTS model download: {msg}", "VoiceTts");
                    DownloadProgress?.Invoke(msg);
                    // Докачка весов — самый долгий этап первого запуска: сырой
                    // текст загрузчика уходит в баннер как есть (там уже «…%»/скорость).
                    EmitWarmup(new TtsWarmupProgress(TtsWarmupStage.Downloading, msg));
                });
                try
                {
                    var root = LocalTtsModelDownloader.DownloadTargetRoot(config);
                    await _modelDownloader.EnsureAsync(kindToFetch, root, progress, ct).ConfigureAwait(false);
                    // Раскладка и план пересчитываются: скачанная модель входит
                    // в кандидаты тем же проходом, fingerprint — по свежей раскладке.
                    layout = SafeResolveLayout(config);
                    fingerprint = Fingerprint(config, layout);
                    plan = BuildCandidatePlan(requested, config, layout);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger?.Warn($"TTS model download failed ({kindToFetch}): {ex.Message}", "VoiceTts");
                    errors.Add($"докачка {DisplayNameOf(kindToFetch)}: {ex.Message}");
                }
            }
        }

        foreach (var candidate in plan)
        {
            ct.ThrowIfCancellationRequested();
            if (!candidate.ModelPresent)
            {
                errors.Add($"{candidate.DisplayName}: {candidate.MissingReason}");
                continue;
            }

            ILocalTtsEngine engine;
            try
            {
                engine = _engineFactory(candidate.Kind, config, layout);
            }
            catch (Exception ex)
            {
                errors.Add($"{candidate.DisplayName}: {ex.Message}");
                continue;
            }

            // Движок создан — веса на диске есть; загрузка в VRAM/RAM + первый
            // пробный прогон занимает заметное время (секунды…десятки секунд).
            EmitWarmup(new TtsWarmupProgress(TtsWarmupStage.Warming,
                $"Прогреваю синтезатор речи ({candidate.DisplayName})… "
                + "Первый запуск может занять 1–2 минуты, пожалуйста, подождите.",
                Percent: null));

            try
            {
                await engine.WarmupAsync(BuildRequest("", config, layout), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await SafeDisposeAsync(engine).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"{candidate.DisplayName}: {ex.Message}");
                _logger?.Warn($"TTS warmup failed ({candidate.DisplayName}): {ex.Message}", "VoiceTts");
                await SafeDisposeAsync(engine).ConfigureAwait(false);
                continue;
            }
            // "auto"-правило GPU-гейта: Qwen3-TTS на CPU синтезирует ~30-80 с
            // на фразу — голос мёртв, хотя warmup формально «успешен». Если
            // backend разрешился в CPU (ни CUDA, ни DirectML не поднялись),
            // кандидат считается провалившимся и выбор идёт к следующему —
            // Silero 5.6 (сотни мс на фразу). Нет следующего кандидата —
            // CPU-Qwen останется честной ошибкой плана, а не молчаливым ступором.
            if (requested == LocalTtsEngineKind.Auto
                && candidate.Kind == LocalTtsEngineKind.Qwen3Tts
                && IsCpuBackend(engine.ActiveBackend)
                && plan.SkipWhile(c => !ReferenceEquals(c, candidate)).Skip(1).Any(c => c.ModelPresent))
            {
                var reason = $"Qwen3-TTS разрешил backend {engine.ActiveBackend} — CPU-синтез непригоден для диалога (десятки секунд на фразу); auto выбирает Silero 5.6";
                errors.Add($"{candidate.DisplayName}: {reason}");
                _logger?.Warn($"TTS auto-fallback: {reason}", "VoiceTts");
                await SafeDisposeAsync(engine).ConfigureAwait(false);
                continue;
            }


            // Прежний движок (другой конфиг/вид) выгружаем ПОСЛЕ успешного прогрева нового,
            // чтобы смена модели не оставляла систему без TTS дольше необходимого.
            // Если дренаж срывается по ct (barge-in/закрытие), прогретый движок
            // нельзя бросать недиспознутым — VRAM/веса утекли бы под активным
            // старым движком и статус «loaded» стал бы ложью.
            try
            {
                await DisposeActiveInsideGateAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await SafeDisposeAsync(engine).ConfigureAwait(false);
                throw;
            }

            // InspectStatus движка может кинуть (не все реализации гарантируют
            // чистый ответ) — не роняем прогретый движок исключением наружу.
            var status = SafeInspect(engine, config, new LocalTtsEngineStatus(
                Available: true,
                EngineId: candidate.Kind == LocalTtsEngineKind.Qwen3Tts ? "qwen3-tts" : "silero-v56",
                DisplayName: candidate.DisplayName, ActiveBackend: "-",
                IsLoaded: true, ModelPath: "", EstimatedVramMb: 0));
            if (requested == LocalTtsEngineKind.Auto && errors.Count > 0)
            {
                // Fallback виден в статусе: что не взлетело и почему выбрали этот движок.
                status = status with
                {
                    ErrorMessage = $"auto: выбран {status.DisplayName}; пропущено: {string.Join("; ", errors)}",
                };
            }
            _active = new LoadedEngine(engine, fingerprint, status);
            _logger?.Info($"TTS active: {status.DisplayName} [{status.ActiveBackend}] vram≈{status.EstimatedVramMb} МБ", "VoiceTts");
            return status;
        }

        // Ничего не поднялось: честный статус с агрегированной причиной.
        var failed = new LocalTtsEngineStatus(
            Available: false,
            EngineId: EngineIdOf(requested == LocalTtsEngineKind.Auto ? LocalTtsEngineKind.SileroV56 : requested),
            DisplayName: DisplayNameOf(requested),
            ActiveBackend: "-",
            IsLoaded: false,
            ModelPath: "",
            EstimatedVramMb: 0,
            ErrorMessage: errors.Count > 0
                ? string.Join("; ", errors)
                : "Нет доступных локальных TTS-движков.");
        // Публикует вызывающий (PublishStatus после освобождения gate) — прямой
        // записи тут нет: читатели CurrentStatus не должны видеть промежуточный
        // failed до унифицированной публикации.
        return failed;
    }

    private sealed record EngineCandidate(
        LocalTtsEngineKind Kind,
        string DisplayName,
        bool ModelPresent,
        string MissingReason);

    /// <summary>
    /// План попыток: явный выбор — один кандидат (ошибки видимы, без скрытого fallback);
    /// "auto" — Qwen3-TTS затем Silero 5.6. Явное "cuda" без NVIDIA GPU пропускает Qwen
    /// сразу (DirectML/CPU-режимы Qwen в auto допускаются — решает движок).
    /// 2.61.0: при _qwenEnabled=false Qwen-кандидат в план не добавляется вовсе —
    /// auto и сохранённый явный "qwen3-tts" (ParseEngineKind уже отдал SileroV56)
    /// сводятся к единственному кандидату Silero.
    /// </summary>
    private IReadOnlyList<EngineCandidate> BuildCandidatePlan(
        LocalTtsEngineKind requested, VoiceLocalConfig config, LocalTtsModelLayout layout)
    {
        var accel = ParseAcceleration(config.TtsAcceleration);
        EngineCandidate Qwen()
        {
            if (layout.QwenModelDir == null)
            {
                return new EngineCandidate(LocalTtsEngineKind.Qwen3Tts, "Qwen3-TTS 0.6B ONNX",
                    false, $"не найден каталог {LocalTtsModelResolver.QwenModelDirName} (models/tts)");
            }
            if (accel == LocalTtsAcceleration.Cuda)
            {
                var gpu = QueryGpuMemory();
                if (!gpu.HasNvidiaGpu)
                {
                    return new EngineCandidate(LocalTtsEngineKind.Qwen3Tts, "Qwen3-TTS 0.6B ONNX",
                        false, "TtsAcceleration=cuda, но NVIDIA GPU/nvidia-smi недоступны");
                }
            }
            // RAM-гейт auto-режима: жёсткий лимит <2.5 ГБ или критически мало
            // свободной памяти ОС — Qwen3 CPU-фолбэк раздувается до ~12 ГБ и вешает
            // машину: в auto честно пропускаем его и уходим в лёгкий Silero 5.6.
            // Явный "qwen3-tts" сюда не заходит — он идёт с memorySaving-флагами ORT.
            if (requested == LocalTtsEngineKind.Auto)
            {
                var freeMb = AvailablePhysicalRamMb();
                if (ShouldPreferSileroForRam(config.MaxRamMb, freeMb))
                {
                    _logger?.Warn($"Qwen3 TTS пропущен: требует >2.5 ГБ RAM (лимит MaxRamMb={config.MaxRamMb}, свободно≈{freeMb} МБ) — авто-переключение на лёгкий Silero 5.6", "VoiceTts");
                    return new EngineCandidate(LocalTtsEngineKind.Qwen3Tts, "Qwen3-TTS 0.6B ONNX",
                        false, $"Qwen3 требует >2.5 ГБ RAM (лимит {config.MaxRamMb} МБ, свободно≈{freeMb} МБ) — auto → Silero 5.6");
                }
            }
            return new EngineCandidate(LocalTtsEngineKind.Qwen3Tts, "Qwen3-TTS 0.6B ONNX", true, "");
        }
        EngineCandidate Silero() => layout.SileroModelPath == null
            ? new EngineCandidate(LocalTtsEngineKind.SileroV56, "Silero 5.6 (CPU)",
                false, $"не найден {LocalTtsModelResolver.SileroModelFileName} (models/tts)")
            : new EngineCandidate(LocalTtsEngineKind.SileroV56, "Silero 5.6 (CPU)", true, "");

        if (!_qwenEnabled)
        {
            // Qwen снят с рантайма: единственный кандидат — Silero 5.6.
            // Запрошенный Qwen3Tts сюда не доходит (ParseEngineKind нормализует),
            // ветка оставлена защитно на случай прямого вызова.
            return new[] { Silero() };
        }
        return requested switch
        {
            LocalTtsEngineKind.Qwen3Tts => new[] { Qwen() },
            LocalTtsEngineKind.SileroV56 => new[] { Silero() },
            _ => new[] { Qwen(), Silero() },
        };
    }

    /// <summary>
    /// True, если в auto-режиме от Qwen3 нужно отказаться ради RAM: жёсткий лимит
    /// MaxRamMb < 2500 МБ (минимум для 4 сессий Qwen без арены) или свободной
    /// физической памяти критически мало (<2 ГБ — пиковая аллокация пайплайна
    /// уронит систему). availableRamMb ≤ 0 трактуем как «неизвестно» → не режем.
    /// </summary>
    internal static bool ShouldPreferSileroForRam(int maxRamMb, long availableRamMb)
    {
        if (maxRamMb > 0 && maxRamMb < 2500)
            return true;
        return availableRamMb > 0 && availableRamMb < 2048;
    }

    /// <summary>Оценка доступной физической памяти ОС (МБ). 0 — неизвестно.</summary>
    internal static long AvailablePhysicalRamMb()
    {
        try
        {
            var info = GC.GetGCMemoryInfo();
            if (info.TotalAvailableMemoryBytes > 0)
                return info.TotalAvailableMemoryBytes / (1024 * 1024);
        }
        catch { /* платформа без счётчика */ }
        return 0;
    }

    // ─────────────────────── Синтез (стриминг) ───────────────────────

    /// <summary>
    /// Потоковый синтез фразы кешированным прогретым движком.
    /// Токен отмены идёт напрямую в движок (Barge-In обрывает генерацию немедленно).
    /// Если прогретый движок недоступен — InvalidOperationException с видимой причиной.
    /// </summary>
    public async IAsyncEnumerable<LocalTtsAudioChunk> SynthesizeStreamingAsync(
        string text,
        VoiceLocalConfig config,
        string? sileroProsodyText = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        LocalTtsEngineStatus status;
        ILocalTtsEngine? engine;
        LocalTtsModelLayout? layout;

        // Захват gate только на выбор движка: смена модели/выгрузка не стартует,
        // пока синтез не снят (счётчик _activeOps), а сам поток gate не держит.
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            status = await EnsureWarmInsideGateAsync(config, ct).ConfigureAwait(false);
            _currentStatus = status; // запись под gate — упорядочено с параллельными warm/unload
            if (!status.Available || _active == null)
            {
                engine = null;
                layout = null;
            }
            else
            {
                engine = _active.Engine;
                layout = SafeResolveLayout(config);
                Interlocked.Increment(ref _activeOps);
            }
        }
        finally
        {
            _gate.Release();
        }

        // Статус (включая причину auto-fallback'а) публикуем после освобождения gate.
        PublishStatus(status);
        if (engine == null)
        {
            throw new InvalidOperationException(
                status.ErrorMessage ?? "Локальный TTS недоступен.");
        }

        Exception? synthError = null;
        try
        {
            // CS1626: yield return недопустим в try с catch — поток ведём ручным
            // enumerator'ом: ошибки перехватываются вокруг MoveNextAsync/DisposeAsync,
            // а чанки отдаются из try, у которого есть только finally.
            IAsyncEnumerator<LocalTtsAudioChunk>? stream = null;
            try
            {
                // Use the engine pinned for this stream, not the previous status or the saved setting.
                var spoken = engine.EngineId == SileroV56Assets.ModelId ? sileroProsodyText ?? text : text;
                var request = BuildRequest(spoken, config, layout!);
                stream = engine.SynthesizeStreamingAsync(request, ct).GetAsyncEnumerator(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                synthError = ex;
            }

            if (stream != null)
            {
                try
                {
                    while (true)
                    {
                        LocalTtsAudioChunk chunk;
                        try
                        {
                            if (!await stream.MoveNextAsync().ConfigureAwait(false))
                            {
                                break;
                            }
                            chunk = stream.Current;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // Отмена — штатно (barge-in); настоящий сбой движка фиксируем и
                            // ниже снимаем его с _active: прокешированный «полумёртвый» движок
                            // ронял КАЖДУЮ следующую фразу — модель «замолкала» до рестарта.
                            synthError = ex;
                            break;
                        }
                        yield return chunk;
                    }
                }
                finally
                {
                    // Как у await foreach: ошибка DisposeAsync вытесняет ошибку чтения.
                    try
                    {
                        await stream.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        synthError = ex;
                    }
                }
            }
        }
        finally
        {
            // Порядок важен: сначала снять себя с дренажа, затем инвалидация —
            // иначе DisposeActiveInsideGateAsync ждал бы нашего декремента.
            EndOperation();
            if (synthError != null)
            {
                // Если потребитель уже отменил поток (barge-in/стоп хода),
                // «ошибка» из MoveNext/DisposeAsync — это следствие отмены, а не
                // сбой движка: инвалидировать его и подменять штатную
                // OperationCanceledException этой ошибкой нельзя. Стек
                // настоящего сбоя сохраняем через EDI ниже.
                if (ct.IsCancellationRequested)
                    ct.ThrowIfCancellationRequested();
                _logger?.Warn($"TTS synthesis failed ({engine.EngineId}): {synthError.Message} — engine invalidated", "VoiceTts");
                await InvalidateActiveEngineAsync(engine).ConfigureAwait(false);
                ExceptionDispatchInfo.Capture(synthError).Throw();
            }
        }
    }

    /// <summary>Пробный синтез из настроек («Проверить локальную озвучку») с замерами.</summary>
    public async Task<LocalTtsPreviewResult> SynthesizePreviewAsync(
        string sampleText,
        VoiceLocalConfig config,
        CancellationToken ct = default)
    {
        var total = Stopwatch.StartNew();
        var status = await EnsureWarmAsync(config, ct).ConfigureAwait(false);
        if (!status.Available)
        {
            return new LocalTtsPreviewResult(
                Ok: false, EngineStatus: status, Pcm16Mono: Array.Empty<byte>(),
                SampleRateHz: 0, WarmupOrFirstChunkMs: 0,
                TotalSynthesisMs: total.Elapsed.TotalMilliseconds,
                AudioDurationSec: 0, ErrorMessage: status.ErrorMessage);
        }

        var chunks = new List<LocalTtsAudioChunk>();
        double firstChunkMs = 0;
        try
        {
            await foreach (var chunk in SynthesizeStreamingAsync(sampleText, config, ct: ct).ConfigureAwait(false))
            {
                if (chunk.Pcm16Mono.IsEmpty) continue;
                if (chunks.Count == 0) firstChunkMs = total.Elapsed.TotalMilliseconds;
                chunks.Add(chunk);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var st = _currentStatus ?? status;
            return new LocalTtsPreviewResult(
                Ok: false, EngineStatus: st, Pcm16Mono: Array.Empty<byte>(),
                SampleRateHz: 0, WarmupOrFirstChunkMs: firstChunkMs,
                TotalSynthesisMs: total.Elapsed.TotalMilliseconds,
                AudioDurationSec: 0, ErrorMessage: ex.Message);
        }

        if (chunks.Count == 0)
            return new LocalTtsPreviewResult(false, status, [], 0, 0, total.Elapsed.TotalMilliseconds, 0,
                "Движок не вернул аудио для этой фразы.");
        var sampleRate = chunks[0].SampleRateHz;
        var pcm = new byte[chunks.Sum(c => c.Pcm16Mono.Length)];
        var offset = 0;
        foreach (var c in chunks)
        {
            c.Pcm16Mono.Span.CopyTo(pcm.AsSpan(offset));
            offset += c.Pcm16Mono.Length;
        }
        var seconds = sampleRate > 0 ? pcm.Length / 2.0 / sampleRate : 0;
        return new LocalTtsPreviewResult(
            Ok: true,
            EngineStatus: _currentStatus ?? status,
            Pcm16Mono: pcm,
            SampleRateHz: sampleRate,
            WarmupOrFirstChunkMs: firstChunkMs,
            TotalSynthesisMs: total.Elapsed.TotalMilliseconds,
            AudioDurationSec: seconds);
    }

    // ─────────────────── Открытие/закрытие окна, выгрузка ───────────────────

    /// <summary>Окно открыто: отменяет таймер простоя; прогретый движок переиспользуется (reopen).</summary>
    public void NotifyVoiceWindowOpened(VoiceLocalConfig config)
    {
        lock (_idleLock)
        {
            _voiceWindowOpen = true;
            _lastConfig = config;
            _idleCts?.Cancel();
            _idleCts = null;
        }
    }

    /// <summary>
    /// Окно закрыто: UnloadModelsOnClose или таймаут 0 → немедленная выгрузка
    /// (дождавшись завершения синтезов); иначе таймер простоя UnloadIdleMinutes.
    /// </summary>
    public async Task NotifyVoiceWindowClosedAsync(VoiceLocalConfig config, CancellationToken ct = default)
    {
        lock (_idleLock)
        {
            _voiceWindowOpen = false;
            _lastConfig = config;
        }

        if (config.UnloadModelsOnClose || config.UnloadIdleMinutes <= 0)
        {
            // Гонка «закрыть-переоткрыть»: пока этот unload стоит в очереди на
            // _gate или ждёт дренаж синтезов, окно может переоткрыться и
            // EnsureWarm прогреть движок заново — протухший unload обязан уйти,
            // не трогая активный движок (см. staleCheck внутри).
            await UnloadAllAsync(ct, staleCheck: () =>
            {
                lock (_idleLock) { return _voiceWindowOpen; }
            }).ConfigureAwait(false);
            return;
        }

        ScheduleIdleUnload(TimeSpan.FromMinutes(config.UnloadIdleMinutes));
        await Task.CompletedTask;
    }

    /// <summary>
    /// Ручная выгрузка («Освободить VRAM сейчас»): ждёт завершения активных синтезов,
    /// затем DisposeAsync движка. Повторный вызов без движка — no-op.
    /// </summary>
    public Task UnloadAllAsync(CancellationToken ct = default) => UnloadAllAsync(ct, staleCheck: null);

    /// <summary>
    /// Общее тело выгрузки под _gate. <paramref name="staleCheck"/> (не-null для
    /// автоматических выгрузок «по закрытию» и «по простою») вызывается ПОСЛЕ
    /// захвата _gate и ПОСЛЕ дренажа синтезов, но ДО Dispose движка: если за
    /// время ожидания окно переоткрылось или случилась новая активность —
    /// unload протух и прерывается, не трогая свежепрогретый движок.
    /// </summary>
    private async Task UnloadAllAsync(CancellationToken ct, Func<bool>? staleCheck)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        // IsLoaded=false публикуем только если движок реально выгружен: при
        // отмене дренажа/выгрузки по ct (reopen окна) движок остаётся живым,
        // и статус «не загружен» лгал бы карточке настроек.
        LocalTtsEngineStatus? unloaded = null;
        try
        {
            // Ждём дренаж активных синтезов. Новые не стартуют: BeginOp держит _gate.
            while (Volatile.Read(ref _activeOps) > 0)
            {
                ct.ThrowIfCancellationRequested();
                var drained = _opsDrained;
                // Освобождаем gate на время ожидания? Нет: синтез уже захватил движок
                // и завершает без gate; BeginOp под gate не пройдёт — это и нужно.
                await drained.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            if (staleCheck?.Invoke() == true)
            {
                _logger?.Debug("TTS unload skipped: window reopened / activity during wait — stale unload aborted", "VoiceTts");
                return;
            }
            await DisposeActiveInsideGateAsync(ct).ConfigureAwait(false);
            // Отметка «не загружен» пишется под gate: параллельный EnsureWarm,
            // успевший прогреть новый движок до нашей публикации, не теряет
            // свой «loaded»-статус.
            if (_active == null && _currentStatus is { IsLoaded: true } s)
            {
                unloaded = s with { IsLoaded = false };
                _currentStatus = unloaded;
            }
        }
        finally
        {
            _gate.Release();
        }
        CancelIdleTimer();
        if (unloaded != null)
        {
            PublishStatus(unloaded);
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Идемпотентно: повторный Dispose (App teardown + явный вызов) — no-op;
        // флаг под _idleLock исключает двойной проход двух одновременных вызовов.
        lock (_idleLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        CancelIdleTimer();
        try
        {
            // Дедлайн дренажа: повисший движок (игнор ct) раньше вешал
            // teardown приложения навсегда — UnloadAll ждал синтез без границы.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await UnloadAllAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.Warn($"TTS dispose unload: {ex.Message}", "VoiceTts");
        }

        // Fail-safe: UnloadAllAsync, сорванный дедлайном на дренаже, оставляет в
        // _active живой движок — после _gate.Dispose() он уже недостижим и держал
        // бы VRAM/веса до выхода процесса. Отцепляем его под gate (ожидание
        // ограничено — gate держится только прогретой/выгружающей операцией,
        // которая сама завершает) и диспоузим фоном: await SafeDisposeAsync тут
        // мог бы зависнуть на зависшем синтезе и вернуть вечный teardown-hang.
        ILocalTtsEngine? orphan = null;
        bool gateHeld = false;
        try
        {
            gateHeld = await _gate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            if (gateHeld)
            {
                orphan = _active?.Engine;
                _active = null;
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug($"TTS dispose orphan-detach: {ex.Message}", "VoiceTts");
        }
        finally
        {
            if (gateHeld) _gate.Release();
        }
        if (orphan != null)
        {
            _logger?.Warn($"TTS dispose: engine {orphan.EngineId} force-detached (unload deadline) — disposing in background", "VoiceTts");
            _ = SafeDisposeAsync(orphan);
        }
        else if (_active != null)
        {
            _logger?.Warn($"TTS dispose: active engine left attached — gate busy, release deferred to owner", "VoiceTts");
        }
        (_modelDownloader as IDisposable)?.Dispose();
        _gate.Dispose();
    }

    // ────────────────────────── Внутреннее ──────────────────────────

    private void EndOperation()
    {
        // Захватываем источник ДО декремента: после нуля дренаж
        // (DisposeActiveInsideGateAsync) заменяет _opsDrained на новое поколение.
        // Без захвата поздний TrySetResult завершал бы НОВЫЙ источник заранее -
        // следующий drainer получил бы уже-завершённую задачу и крутил бы
        // ожидание в плотном цикле на протухшем токене.
        var drained = _opsDrained;
        if (Interlocked.Decrement(ref _activeOps) == 0)
        {
            drained.TrySetResult();
        }
        // Активность продлевает простой: перепланируем таймер, если окно уже закрыто.
        VoiceLocalConfig? cfg;
        bool reschedule;
        lock (_idleLock)
        {
            _lastUsedUtc = DateTime.UtcNow; // отметка активности: сдвигает дедлайн idle-выгрузки
            cfg = _lastConfig;
            reschedule = !_voiceWindowOpen && _active != null
                && cfg is { UnloadModelsOnClose: false, UnloadIdleMinutes: > 0 };
        }
        if (reschedule)
        {
            ScheduleIdleUnload(TimeSpan.FromMinutes(cfg!.UnloadIdleMinutes));
        }
    }

    private void ScheduleIdleUnload(TimeSpan delay)
    {
        CancellationTokenSource cts;
        lock (_idleLock)
        {
            _idleCts?.Cancel();
            cts = _idleCts = new CancellationTokenSource();
        }
        _ = IdleUnloadLoopAsync(delay, cts);
    }

    private async Task IdleUnloadLoopAsync(TimeSpan delay, CancellationTokenSource cts)
    {
        try
        {
            await _delay(delay, cts.Token).ConfigureAwait(false);

            // Окно могло переоткрыться уже ПОСЛЕ срабатывания таймера (гонка с
            // NotifyVoiceWindowOpened): Cancel() не откатывает начавшийся
            // UnloadAllAsync - движок гасил бы под активное окно. Перепроверяем
            // состояние и актуальность таймера, а токен пробрасываем в дренаж,
            // чтобы reopen/перепланирование отменяли и ожидание синтезов.
            lock (_idleLock)
            {
                if (_voiceWindowOpen || !ReferenceEquals(_idleCts, cts))
                {
                    return;
                }
            }
            // Двойной пересмотр ПОСЛЕ _gate и дренажа (внутри UnloadAllAsync):
            // пока unload ждал, окно могло переоткрыться, таймер —
            // перепланироваться, или синтез — завершиться совсем недавно
            // (простой меньше delay). Протухший unload уходит, не трогая движок.
            await UnloadAllAsync(cts.Token, staleCheck: () =>
            {
                lock (_idleLock)
                {
                    return _voiceWindowOpen
                        || !ReferenceEquals(_idleCts, cts)
                        || DateTime.UtcNow - _lastUsedUtc < delay;
                }
            }).ConfigureAwait(false);
            _logger?.Info("TTS unloaded by idle timeout", "VoiceTts");
        }
        catch (OperationCanceledException) { /* перепланировано/окно открыто */ }
        catch (Exception ex)
        {
            _logger?.Warn($"TTS idle unload failed: {ex.Message}", "VoiceTts");
        }
        finally
        {
            lock (_idleLock)
            {
                if (ReferenceEquals(_idleCts, cts)) _idleCts = null;
            }
            cts.Dispose();
        }
    }

    private void CancelIdleTimer()
    {
        lock (_idleLock)
        {
            _idleCts?.Cancel();
            _idleCts = null;
        }
    }

    /// <summary>
    /// Выгрузка активного движка; вызывается строго под _gate.
    /// Сначала ждёт дренаж активных синтезов (новые под gate не стартуют),
    /// затем UnloadAsync + DisposeAsync — смена модели не убивает движок под фразой.
    /// ct проброшен в ожидание дренажа: отмена прогрева/idle-выгрузки не должна
    /// висеть на чужом синтезе вечно.
    /// </summary>
    private async Task DisposeActiveInsideGateAsync(CancellationToken ct = default)
    {
        var active = _active;
        if (active == null) return;
        while (Volatile.Read(ref _activeOps) > 0)
        {
            await _opsDrained.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        _active = null;
        _opsDrained = NewDrainedSource();
        await SafeDisposeAsync(active.Engine).ConfigureAwait(false);
        _logger?.Info($"TTS unloaded: {active.Engine.EngineId}", "VoiceTts");
    }

    private async Task SafeDisposeAsync(ILocalTtsEngine engine)
    {
        try
        {
            await engine.UnloadAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.Debug($"TTS UnloadAsync: {ex.Message}", "VoiceTts");
        }
        try
        {
            await engine.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.Warn($"TTS DisposeAsync({engine.EngineId}): {ex.Message}", "VoiceTts");
        }
    }

    /// <summary>
    /// Снимает упавший движок с _active после сбоя синтеза: без этого битый кеш
    /// ронял КАЖДУЮ следующую фразу — голос «замолкал» до рестарта.
    /// Дренажа тут нет (свой EndOperation уже отработал): оставшиеся синтезы того
    /// же движка и так завершатся тем же исключением. _opsDrained НЕ трогаем —
    /// поколение обязано дожить, пока эти синтезы его сигналят.
    /// </summary>
    private async Task InvalidateActiveEngineAsync(ILocalTtsEngine failed)
    {
        LocalTtsEngineStatus? unloaded = null;
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var active = _active;
                // Двигатель мог уже смениться (unload/warm соседа) — трогаем
                // только если _active всё ещё ОН.
                if (active == null || !ReferenceEquals(active.Engine, failed))
                    return;
                _active = null;
                if (_currentStatus is { IsLoaded: true } s)
                {
                    unloaded = s with { IsLoaded = false };
                    _currentStatus = unloaded;
                }
                _logger?.Info($"TTS invalidated after failure: {active.Engine.EngineId}", "VoiceTts");
            }
            finally
            {
                _gate.Release();
            }
            await SafeDisposeAsync(failed).ConfigureAwait(false);
            if (unloaded != null) PublishStatus(unloaded);
        }
        catch (Exception ex)
        {
            _logger?.Debug($"TTS invalidate: {ex.Message}", "VoiceTts");
        }
    }

    private void PublishStatus(LocalTtsEngineStatus status)
    {
        // Запись идёт под _gate, вызов события — после. Протухший статус
        // (уже заменённый более новым под gate) подписчикам не отдаём:
        // иначе «unloaded» от старой операции перекрывал свежий «loaded».
        if (!ReferenceEquals(_currentStatus, status)) return;
        try
        {
            StatusChanged?.Invoke(status);
        }
        catch (Exception ex)
        {
            _logger?.Debug($"TTS StatusChanged handler: {ex.Message}", "VoiceTts");
        }
    }

    /// <summary>
    /// Безопасный эмит точки прогресса прогрева: исключение подписчика (UI-баннер)
    /// не должно ронять прогрев движка — событие информационное.
    /// </summary>
    private void EmitWarmup(TtsWarmupProgress progress)
    {
        try
        {
            WarmupProgress?.Invoke(progress);
        }
        catch (Exception ex)
        {
            _logger?.Debug($"TTS WarmupProgress handler: {ex.Message}", "VoiceTts");
        }
    }

    private LocalTtsEngineStatus SafeInspect(ILocalTtsEngine engine, VoiceLocalConfig config, LocalTtsEngineStatus fallback)
    {
        try
        {
            return engine.InspectStatus(config);
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    private LocalTtsEngineStatus RefreshStatus(ILocalTtsEngine engine, VoiceLocalConfig config, LocalTtsEngineStatus fallback) =>
        SafeInspect(engine, config, fallback);

    private LocalTtsModelLayout SafeResolveLayout(VoiceLocalConfig config)
    {
        try
        {
            return _layoutResolver(config);
        }
        catch (Exception ex)
        {
            _logger?.Warn($"TTS model resolve failed: {ex.Message}", "VoiceTts");
            return new LocalTtsModelLayout(null, null, null, null);
        }
    }

    /// <summary>Запрос к движку: параметры речи из конфига + разрешённый референс голоса.</summary>
    private LocalTtsSynthesisRequest BuildRequest(string text, VoiceLocalConfig config, LocalTtsModelLayout layout)
    {
        string? refWav = null;
        string? refText = null;
        var preset = string.IsNullOrWhiteSpace(config.VoicePreset) ? "denis" : config.VoicePreset.Trim();

        if (string.Equals(preset, "custom", StringComparison.OrdinalIgnoreCase))
        {
            refWav = string.IsNullOrWhiteSpace(config.ReferenceWavPath) ? null : config.ReferenceWavPath.Trim();
            refText = string.IsNullOrWhiteSpace(config.ReferenceTranscript) ? null : config.ReferenceTranscript.Trim();
        }
        else
        {
            // Пресетные референсы из каталогов моделей: кешируем по пресету+каталогам,
            // чтобы не читать reference.txt на каждой фразе.
            var key = preset + "\x1F" + (config.ModelsDirectory ?? "")
                + "\x1F" + (Environment.GetEnvironmentVariable("BUDDY_DATA_DIR") ?? "");
            var refEntry = Volatile.Read(ref _refCache);
            if (refEntry?.Key != key)
            {
                refEntry = new VoiceRefCacheEntry(
                    key,
                    LocalTtsModelResolver.ResolveVoiceReference(
                        config, LocalTtsModelResolver.EnumerateSearchRoots(config), out _));
                Volatile.Write(ref _refCache, refEntry);
            }
            if (refEntry.Reference != null)
            {
                refWav = refEntry.Reference.WavPath;
                refText = refEntry.Reference.Transcript;
            }
        }

        return new LocalTtsSynthesisRequest(
            Text: text,
            Language: "russian",
            VoicePreset: preset,
            ReferenceWavPath: refWav,
            ReferenceTranscript: refText,
            SileroSpeaker: string.IsNullOrWhiteSpace(config.SileroSpeaker) ? "xenia" : config.SileroSpeaker.Trim(),
            SileroSampleRate: config.SileroSampleRate is 8000 or 24000 or 48000 ? config.SileroSampleRate : 48000,
            SpeechSpeed: config.SpeechSpeed is >= 0.5 and <= 2.0 ? config.SpeechSpeed : 1.0,
            Acceleration: ParseAcceleration(config.TtsAcceleration));
    }

    /// <summary>
    /// Ключ кеша прогретого движка: только параметры, реально запечённые в движок
    /// (выбор движка/ускорения, каталоги моделей, файлы на диске). Тембр/референс/
    /// скорость/частота Silero НЕ входят: они уходят в каждый запрос синтеза
    /// (LocalTtsSynthesisRequest), а Qwen переключает голос через _voiceKey без
    /// пересоздания сессий — иначе смена тембра роняла движок и давала секунды
    /// тишины на полном re-warmup'е. Lifecycle-флаги (UnloadModelsOnClose,
    /// UnloadIdleMinutes) тоже вне ключа: они управляют выгрузкой, а не движком.
    /// </summary>
    internal string Fingerprint(VoiceLocalConfig config, LocalTtsModelLayout layout) =>
        string.Join('\x1F',
            // Сырая строка → нормализованный вид движка: при выключенном Qwen
            // сохранённый "qwen3-tts" резолвится в тот же Silero, что и
            // "silero-v56" — не триггерим лишний re-warmup. "auto" остаётся
            // отдельным токеном (поведение включённого режима не меняется).
            ParseEngineKind(config.TtsEngine, _qwenEnabled).ToString(),
            config.TtsAcceleration ?? "",
            config.TtsGpuDeviceIndex.ToString(),
            config.CpuMaxThreads.ToString(),
            config.CpuMaxPercent.ToString(),
            config.MaxRamMb.ToString(),
            config.ModelsDirectory ?? "",
            Environment.GetEnvironmentVariable("BUDDY_DATA_DIR") ?? "",
            layout.QwenModelDir ?? "",
            layout.SileroModelPath ?? "");

    /// <summary>Разбор TtsEngine → вид движка. При выключенном Qwen любой
    /// qwen-токен (в т.ч. сохранённый "qwen3-tts" старой установки) нормализуется
    /// консервативно в SileroV56 — движок не выбирается, не качается, не греется.
    /// "auto" остаётся Auto: при включённом Qwen это каскад, при выключенном —
    /// план всё равно сводится к Silero (см. BuildCandidatePlan).</summary>
    internal static LocalTtsEngineKind ParseEngineKind(string? value, bool qwenEnabled = true) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "qwen3-tts" or "qwen" or "qwen3"
                => qwenEnabled ? LocalTtsEngineKind.Qwen3Tts : LocalTtsEngineKind.SileroV56,
            SileroV56Assets.ModelId or "silero-v4" or "silero" or "silero_v4" => LocalTtsEngineKind.SileroV56,
            _ => LocalTtsEngineKind.Auto,
        };

    internal static LocalTtsAcceleration ParseAcceleration(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "cuda" => LocalTtsAcceleration.Cuda,
            "dml" or "directml" => LocalTtsAcceleration.DirectMl,
            "cpu" => LocalTtsAcceleration.Cpu,
            _ => LocalTtsAcceleration.Auto,
        };

    /// <summary>Backend движка разрешился в чистый CPU: "CPU" (QwenSessionPlan)
    /// — без GPU-префиксов ("CUDA …"/"DirectML …" содержат слово CPU в описании
    /// сплита, их не матчим; "не загружен" — тоже не CPU-бэкенд).</summary>
    private static bool IsCpuBackend(string? backend)
        => string.Equals(backend?.Trim(), "CPU", StringComparison.OrdinalIgnoreCase);

    private ILocalTtsEngine CreateEngine(
        LocalTtsEngineKind kind, VoiceLocalConfig config, LocalTtsModelLayout layout)
    {
        // Движки принимают конфиг целиком; пути резолвят через LocalTtsModelResolver.
        return kind switch
        {
            LocalTtsEngineKind.Qwen3Tts => new OnnxLocalTtsEngine(config, _logger),
            LocalTtsEngineKind.SileroV56 => new SileroV56TtsEngine(config, layout.SileroModelPath, _logger),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Expected a concrete local speech engine"),
        };
    }

    private LocalTtsEngineKind KindOfEngine(ILocalTtsEngine engine) =>
        engine.EngineId.Contains("silero", StringComparison.OrdinalIgnoreCase)
            ? LocalTtsEngineKind.SileroV56
            : LocalTtsEngineKind.Qwen3Tts;

    private static string EngineIdOf(LocalTtsEngineKind kind) =>
        kind == LocalTtsEngineKind.SileroV56 ? "silero-v56" : "qwen3-tts";

    private static string DisplayNameOf(LocalTtsEngineKind kind) => kind switch
    {
        LocalTtsEngineKind.Qwen3Tts => "Qwen3-TTS 0.6B ONNX",
        LocalTtsEngineKind.SileroV56 => "Silero 5.6 (CPU)",
        _ => "Локальный TTS (auto)",
    };

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(LocalTtsManager));
    }

    private static TaskCompletionSource NewDrainedSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
