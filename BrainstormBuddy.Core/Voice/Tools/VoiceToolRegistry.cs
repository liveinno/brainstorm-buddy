using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Services;
using BrainstormBuddy.Tools;

namespace BrainstormBuddy.Voice.Tools;

/// <summary>
/// BB-079: адаптер <see cref="IBuddyTool"/> → <see cref="IVoiceTool"/>.
/// Единственный маршрут вызовов из голосового канала в общий каталог:
/// <see cref="IBuddyToolDispatcher.DispatchAsync"/> (gate → approval → execute).
/// Origin по умолчанию — Actor=Voice; scope/approval/follow-up приходят из
/// <see cref="VoiceToolContext"/> структурно.
/// </summary>
public sealed class BuddyVoiceToolAdapter : IVoiceTool
{
    private readonly IBuddyTool _tool;
    private readonly IBuddyToolDispatcher _dispatcher;

    public BuddyVoiceToolAdapter(IBuddyTool tool, IBuddyToolDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(dispatcher);
        _tool = tool;
        _dispatcher = dispatcher;
    }

    public IBuddyTool Inner => _tool;

    public string Name => _tool.Descriptor.Name;
    public string Description => _tool.Descriptor.Description;
    public JsonObject ParametersJsonSchema => _tool.Descriptor.ParametersJsonSchema;
    // SupportsAsyncFollowUp ↔ AsyncBackgroundWithFollowUp: немедленный ack,
    // финал — через отложенный follow-up (Gemini NON_BLOCKING).
    public VoiceToolExecutionMode ExecutionMode => _tool.Descriptor.SupportsAsyncFollowUp
        ? VoiceToolExecutionMode.AsyncBackgroundWithFollowUp
        : VoiceToolExecutionMode.ImmediateInline;

    public async Task<VoiceToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        VoiceToolContext context,
        CancellationToken ct)
    {
        var buddyContext = new BuddyToolContext
        {
            CallId = context.CallId,
            // BB-079: origin назначает host-код; не задан → прямой голосовой вызов.
            Origin = context.Origin ?? new BuddyToolOrigin(BuddyToolActor.Voice),
            Scope = context.Scope,
            SpaceToolAllowlistJson = context.SpaceToolAllowlistJson,
            PolicySpaceId = context.PolicySpaceId,
            SpaceWorkspacePath = context.SpaceWorkspacePath,
            IsCurrentChat = context.IsCurrentChat,
            TurnState = context.TurnState,
            MeetingKey = context.MeetingKey,
            MemoryMeetingId = context.MemoryMeetingId,
            SubmitFollowUp = context.SubmitAsyncFollowUp is { } followUp
                // Отложенный результат привязываем к исходному вызову:
                // CallId захвачен в замыкание из текущего контекста.
                ? r => followUp(new VoiceToolCallResult(
                    CallId: context.CallId,
                    ToolName: _tool.Descriptor.Name,
                    Output: r.Output?.DeepClone() as JsonObject ?? new JsonObject(),
                    IsError: !r.IsSuccess,
                    NonBlocking: true,
                    FollowUpSpeechHint: r.FollowUpHint,
                    IsDeferredFollowUp: true))
                : null,
            SetBackgroundWorkActive = context.SetBackgroundWorkActive,
            ApprovalHandler = context.ApprovalHandler,
            // BB-2.62: карточка согласия file.* — тот же host-контур, что и у
            // approval; grant живёт в рамках этого вызова (per-call).
            FileConsentHandler = context.FileConsentHandler,
        };

        var result = await _dispatcher.DispatchAsync(
            _tool.Descriptor.Name, arguments, buddyContext, timeout: null, ct).ConfigureAwait(false);

        var payload = result.Output?.DeepClone() as JsonObject ?? new JsonObject();
        if (!result.IsSuccess)
        {
            var code = MapErrorCode(result);
            payload.TryAdd("error", code);
            if (!string.IsNullOrWhiteSpace(result.UserMessage))
                payload.TryAdd("message", result.UserMessage);
        }
        if (!string.IsNullOrWhiteSpace(result.SettingsTarget))
            payload.TryAdd("settings_link", "buddy://settings/" + Uri.EscapeDataString(result.SettingsTarget));

        return new VoiceToolExecutionResult(
            payload,
            IsError: !result.IsSuccess,
            FollowUpSpeechHint: result.FollowUpHint);
    }

    /// <summary>Стабильные snake_case коды для payload'а ошибки голосового
    /// канала: реестр исторически шлёт unknown_tool/tool_error — держим ту же
    /// конвенцию (BuddyToolErrorCode.* hyphenated остаются внутри gate).</summary>
    internal static string MapErrorCode(BuddyToolResult r) => r.Kind switch
    {
        BuddyToolResultKind.PolicyDenied => "policy_denied",
        BuddyToolResultKind.ApprovalDenied => "approval_denied",
        BuddyToolResultKind.Unavailable => "unavailable",
        BuddyToolResultKind.OutOfScope => "out_of_scope",
        BuddyToolResultKind.UnknownTool => "unknown_tool",
        BuddyToolResultKind.InvalidArguments => "invalid_arguments",
        BuddyToolResultKind.Timeout => "timeout",
        BuddyToolResultKind.Cancelled => "cancelled",
        _ => "tool_error",
    };
}

/// <summary>
/// Потокобезопасный реестр голосовых инструментов Omni (TZ §4.3).
/// Новый инструмент = новый класс <see cref="IVoiceTool"/> + <see cref="Register"/> —
/// транспорты и контроллер сессии не трогаем. Реестр сам сериализует декларации
/// в форматы OpenAI Realtime (<c>type:"function"</c>) и Gemini Live
/// (<c>functionDeclarations</c>, <c>behavior:"NON_BLOCKING"</c> для фоновых),
/// а <see cref="DispatchAsync"/> даёт единый контур: проверка имени, безопасный
/// парсинг аргументов (в т.ч. когда модель прислала JSON строкой), таймаут вызова
/// (15 с для обычных инструментов) и структурированный JSON-ответ об ошибке вместо исключения.
/// </summary>
public sealed class VoiceToolRegistry : IVoiceToolRegistry
{
    /// <summary>Таймаут одного вызова инструмента, если вызывающий не задал свой.</summary>
    public static readonly TimeSpan DefaultToolTimeout = TimeSpan.FromSeconds(15);

    // XMLStock can spend up to 45 s on a single HTTP attempt. Keep the full
    // lookup bounded, but let the provider settle that attempt before Voice gives up.
    internal static readonly TimeSpan SearchToolTimeout = TimeSpan.FromSeconds(60);

    internal static bool UsesSearchTimeout(string name) => name is
        "web_search" or "web.search" or "keyword_stats" or "web.keyword_stats";

    /// <summary>Сколько одинаковых вызовов (имя + канонические аргументы) реестр
    /// пропускает внутри <see cref="IdenticalCallWindow"/>. Начиная со следующего —
    /// структурированный <c>repeat_blocked</c>: realtime-модель при потерянных
    /// десктопных инструментах раньше крутила desktop_open_folder десятки раз.
    /// </summary>
    public const int IdenticalCallLimit = 3;

    /// <summary>Окно скользящего подсчёта одинаковых вызовов для
    /// <see cref="IdenticalCallLimit"/>.</summary>
    public static readonly TimeSpan IdenticalCallWindow = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<string, IVoiceTool> _tools = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _recentCalls = new(StringComparer.Ordinal);
    private readonly LoggingService? _logger;
    private readonly IBuddyToolCatalog? _catalog;
    private readonly IBuddyToolDispatcher? _dispatcher;
    private readonly BuddyToolScope _declarationScope;
    private readonly Func<DateTimeOffset> _clock;

    /// <param name="catalog">BB-079: общий каталог инструментов процесса —
    /// видимые Voice-актору элементы попадают в реестр как адаптеры.</param>
    /// <param name="dispatcher">BB-079: единый gate; без него каталог не подключается.</param>
    /// <param name="declarationScope">Scope для деклараций/сериализации
    /// (VisibleFor). Вызовной scope приходит в <see cref="VoiceToolContext"/>.</param>
    /// <param name="clock">Источник времени для repeat-гварда (тесты подставляют
    /// управляемые часы); null — DateTimeOffset.UtcNow.</param>
    public VoiceToolRegistry(
        LoggingService? logger = null,
        IBuddyToolCatalog? catalog = null,
        IBuddyToolDispatcher? dispatcher = null,
        BuddyToolScope? declarationScope = null,
        Func<DateTimeOffset>? clock = null)
    {
        _logger = logger;
        _catalog = catalog;
        _dispatcher = dispatcher;
        _declarationScope = declarationScope ?? BuddyToolScope.Full;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        if (catalog != null && dispatcher == null)
            _logger?.Warn("VoiceToolRegistry: catalog without dispatcher — catalog tools skipped", "VoiceTools");
    }
    /// <inheritdoc />
    public IReadOnlyList<IVoiceTool> Tools => Snapshot();

    /// <inheritdoc />
    public void Register(IVoiceTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        if (string.IsNullOrWhiteSpace(tool.Name))
            throw new ArgumentException("Voice tool name must be non-empty.", nameof(tool));

        // BB-081: единый gate и для прямых регистраций. Инструмент, реализующий
        // и IVoiceTool, и IBuddyTool (delegate_to_main_llm, peek_meeting_state),
        // при наличии dispatcher'а объявляется и диспатчится через
        // BuddyVoiceToolAdapter — та же цепочка gate → approval → execute, что и
        // у каталожных (VoicePolicy/AskEach/Deny действуют и на него). Без
        // dispatcher'а поведение прежнее: прямой legacy IVoiceTool-вызов.
        if (tool is IBuddyTool buddy && _dispatcher != null)
        {
            if (WrapDirectBuddyTool(buddy, tool.Name, _dispatcher) is { } gated)
                tool = gated;
            else
            {
                // Ветки возврата null из WrapDirectBuddyTool (обход gate): имя
                // занято другим инструментом каталога, регистрация в каталог
                // отклонена либо dispatcher без каталога. Прямая регистрация
                // важнее — оставляем legacy-путь, факт залогирован выше.
                _tools[tool.Name] = tool;
                return;
            }
        }

        _tools[tool.Name] = tool;
    }

    /// <summary>
    /// Обёртка прямого IBuddyTool-инструмента в адаптер общего gate. Dispatcher
    /// резолвит вызов по имени/StableId в своём каталоге — при переданном
    /// каталоге инструмент сначала регистрируется там (идемпотентно; заодно
    /// начинает работать диспатч по StableId из голосовых команд). null — имя
    /// занято чужим инструментом каталога: вызывающий оставляет legacy-путь.
    /// Dispatcher без каталога — тоже null: обёртка была бы нечестной
    /// (unknown_tool при промахе резолва или молчаливый диспатч в чужой
    /// одноимённый инструмент внутреннего каталога dispatcher'а).
    /// </summary>
    private BuddyVoiceToolAdapter? WrapDirectBuddyTool(
        IBuddyTool buddy, string voiceName, IBuddyToolDispatcher dispatcher)
    {
        if (_catalog == null)
        {
            _logger?.Warn(
                $"VoiceToolRegistry: dispatcher without catalog for direct tool '{voiceName}' — keeping direct IVoiceTool path (outside gate)",
                "VoiceTools");
            return null;
        }
        if (!_catalog.TryGet(buddy.Descriptor.Name, out var existing) || existing == null)
            _catalog.Register(buddy);
        if (!_catalog.TryGet(buddy.Descriptor.Name, out var resolved) || resolved == null)
        {
            _logger?.Warn(
                $"VoiceToolRegistry: direct tool '{voiceName}' could not join the catalog — keeping direct IVoiceTool path (outside gate)",
                "VoiceTools");
            return null;
        }
        if (!ReferenceEquals(resolved, buddy))
        {
            _logger?.Warn(
                $"VoiceToolRegistry: direct tool '{voiceName}' collides with a different catalog tool — keeping direct IVoiceTool path",
                "VoiceTools");
            return null;
        }
        return new BuddyVoiceToolAdapter(resolved, dispatcher);
    }

    /// <inheritdoc />
    public bool TryGet(string name, out IVoiceTool? tool)
        => TryResolve(name, out tool);

    /// <inheritdoc />
    public IReadOnlyList<VoiceToolDeclaration> GetDeclarations()
        => Snapshot()
            .Select(t => new VoiceToolDeclaration(
                t.Name,
                t.Description,
                CloneSchema(t.ParametersJsonSchema),
                t.ExecutionMode))
            .ToArray();

    /// <summary>
    /// Сериализация в формат OpenAI Realtime: плоский список
    /// <c>{ "type": "function", "name", "description", "parameters" }</c>
    /// (идёт в <c>session.update.tools</c>).
    /// </summary>
    public JsonArray SerializeOpenAiTools()
    {
        var arr = new JsonArray();
        foreach (var t in Snapshot())
        {
            arr.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["parameters"] = CloneSchema(t.ParametersJsonSchema),
            });
        }
        return arr;
    }

    /// <summary>
    /// Сериализация в формат Gemini Live: элементы <c>tools[].functionDeclarations</c>.
    /// Инструментам <see cref="VoiceToolExecutionMode.AsyncBackgroundWithFollowUp"/>
    /// добавляется <c>"behavior": "NON_BLOCKING"</c>, чтобы Gemini не ждал
    /// синхронного ответа на вызов в рамках живого хода.
    /// </summary>
    public JsonArray SerializeGeminiFunctionDeclarations()
    {
        var arr = new JsonArray();
        foreach (var t in Snapshot())
        {
            var decl = new JsonObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["parameters"] = CloneSchema(t.ParametersJsonSchema),
            };
            if (t.ExecutionMode == VoiceToolExecutionMode.AsyncBackgroundWithFollowUp)
                decl["behavior"] = "NON_BLOCKING";
            arr.Add(decl);
        }
        return arr;
    }

    /// <inheritdoc />
    public async Task<VoiceToolCallResult> DispatchAsync(
        VoiceToolCallRequest request,
        VoiceToolContext context,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        var toolName = request.ToolName;
        // Имя ИЛИ StableId (кастомные голосовые команды адресуются по StableId);
        // прямая регистрация выигрывает коллизию с каталогом.
        if (!TryResolve(toolName, out var tool) || tool is null)
        {
            _logger?.Warn($"Voice tool '{toolName}' is not registered.", "VoiceTools");
            return new VoiceToolCallResult(
                request.CallId,
                toolName,
                ErrorPayload("unknown_tool", $"Tool '{toolName}' is not registered."),
                IsError: true);
        }
        // BB-083: стоп-гвард против зацикливания. Realtime-модель при потерянном
        // инструменте способна крутить один и тот же вызов десятки раз подряд
        // (инцидент: 20 × desktop_open_folder «Музыка» вместо делегирования).
        // Одинаковые (имя + канонический JSON аргументов) вызовы сверх
        // IdenticalCallLimit за IdenticalCallWindow отклоняются здесь — до
        // парсинга/выполнения, с подсказкой переключиться на другой инструмент
        // или delegate_to_main_llm.
        if (IsRepeatedCall(tool.Name, request.Arguments, out var repeats))
        {
            _logger?.Warn(
                $"Voice tool '{tool.Name}' identical call #{repeats} in {IdenticalCallWindow.TotalSeconds:0}s — repeat-blocked.",
                "VoiceTools");
            return new VoiceToolCallResult(
                request.CallId,
                tool.Name,
                ErrorPayload("repeat_blocked",
                    $"Идентичный вызов '{tool.Name}' уже выполнялся {IdenticalCallLimit} раз за последнюю минуту. " +
                    "Повторять его бессмысленно: выбери ДРУГОЙ инструмент из списка " +
                    "(desktop_list_windows/desktop_inspect/desktop_click, browser_*, screen_ocr) " +
                    "или передай задачу через delegate_to_main_llm, затем честно скажи пользователю результат."),
                IsError: true);
        }

        var sw = Stopwatch.StartNew();
        var limit = timeout ?? (UsesSearchTimeout(tool.Name) ? SearchToolTimeout : DefaultToolTimeout);
        JsonDocument? parsedArgs = null;
        try
        {
            var args = ParseArguments(request.Arguments, ref parsedArgs);
            _logger?.Debug(
                $"Voice tool '{tool.Name}' args: {TruncateForLog(request.Arguments.GetRawText(), 300)}",
                "VoiceTools");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(limit);

            var exec = await tool.ExecuteAsync(args, context, timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();
            if (exec.IsError)
                _logger?.Warn(
                    $"Voice tool '{tool.Name}' finished in {sw.ElapsedMilliseconds} ms (error=True, payload={TruncateForLog(exec.ImmediatePayload?.ToJsonString(), 200)}).",
                    "VoiceTools");
            else
                _logger?.Info(
                    $"Voice tool '{tool.Name}' finished in {sw.ElapsedMilliseconds} ms (error=False).",
                    "VoiceTools");
            return new VoiceToolCallResult(
                request.CallId,
                tool.Name,
                exec.ImmediatePayload ?? new JsonObject(),
                exec.IsError,
                NonBlocking: tool.ExecutionMode == VoiceToolExecutionMode.AsyncBackgroundWithFollowUp,
                FollowUpSpeechHint: exec.FollowUpSpeechHint);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            _logger?.Warn(
                $"Voice tool '{tool.Name}' timed out after {sw.ElapsedMilliseconds} ms (limit {limit.TotalSeconds:0.#} s).",
                "VoiceTools");
            return new VoiceToolCallResult(
                request.CallId,
                tool.Name,
                ErrorPayload("timeout", $"Tool '{tool.Name}' exceeded the {limit.TotalSeconds:0.#} s execution limit."),
                IsError: true);
        }
        catch (JsonException jex)
        {
            sw.Stop();
            _logger?.Warn(
                $"Voice tool '{tool.Name}' got invalid JSON arguments: {jex.Message}",
                "VoiceTools");
            return new VoiceToolCallResult(
                request.CallId,
                tool.Name,
                ErrorPayload("invalid_arguments", $"Tool arguments are not valid JSON: {jex.Message}"),
                IsError: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            _logger?.Error(
                $"Voice tool '{tool.Name}' failed after {sw.ElapsedMilliseconds} ms",
                ex,
                "VoiceTools");
            return new VoiceToolCallResult(
                request.CallId,
                tool.Name,
                ErrorPayload("tool_error", ex.Message),
                IsError: true);
        }
        finally
        {
            parsedArgs?.Dispose();
        }
    }

    /// <summary>
    /// Аргументы вызова. Нормальный путь — готовый JSON-объект из протокола.
    /// Часть realtime-моделей присылает аргументы СТРОКОЙ с JSON внутри — парсим её
    /// (битая строка → JsonException → структурированная ошибка). Пустые/отсутствующие
    /// аргументы сводим к <c>{}</c>. Жизненный цикл выделенного документа — до конца
    /// вызова (<paramref name="owned"/> диспозится в finally у вызывающего).
    /// </summary>
    private static JsonElement ParseArguments(JsonElement raw, ref JsonDocument? owned)
    {
        if (raw.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            owned = JsonDocument.Parse("{}");
            return owned.RootElement;
        }

        if (raw.ValueKind == JsonValueKind.String)
        {
            var text = raw.GetString();
            owned = string.IsNullOrWhiteSpace(text)
                ? JsonDocument.Parse("{}")
                : JsonDocument.Parse(text);
            return owned.RootElement;
        }

        return raw;
    }

    private static string TruncateForLog(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "<empty>";
        var oneLine = s.Replace('\r', ' ').Replace('\n', ' ');
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }

    private static JsonObject ErrorPayload(string kind, string message)
        => new()
        {
            ["error"] = kind,
            ["message"] = message,
        };

    private static JsonObject CloneSchema(JsonObject? schema)
        => schema?.DeepClone() as JsonObject ?? new JsonObject();

    // Снимок под лог-порядок (стабильная сортировка по имени) — чтобы декларации
    // инструментов сериализовались детерминированно независимо от порядка регистрации.
    // BB-079: объединение _tools (приоритет при коллизии имени — явная
    // регистрация; прямые IBuddyTool там уже адаптерами gate — одна декларация,
    // GroupBy-выигрыш _tools исключает дубль с каталожным адаптером того же
    // инструмента) и адаптеров инструментов каталога, видимых Voice-актору в
    // _declarationScope. Scope фильтрует объявления; вызовной scope — из контекста.
    private IVoiceTool[] Snapshot()
        => _tools.Values.Concat(CatalogAdapters())
            .Where(t => (t is BuddyVoiceToolAdapter a ? a.Inner as IBuddySwitchableTool : t as IBuddySwitchableTool)?.IsEnabledNow != false)
            .GroupBy(t => t.Name, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToArray();

    private IEnumerable<IVoiceTool> CatalogAdapters()
    {
        if (_catalog == null || _dispatcher == null) yield break;
        foreach (var buddy in _catalog.VisibleFor(BuddyToolActor.Voice, _declarationScope))
            yield return new BuddyVoiceToolAdapter(buddy, _dispatcher);
    }

    /// <summary>
    /// Разрешение имени вызова: прямые регистрации по имени имеют приоритет
    /// (прямые IBuddyTool уже лежат здесь адаптерами общего gate — Register);
    /// иначе — lookup каталога (имя ИЛИ StableId — для кастомных голосовых
    /// команд, чей ToolId хранит StableId) → адаптер через общий gate.
    /// </summary>
    private bool TryResolve(string nameOrId, out IVoiceTool? tool)
    {
        if (_tools.TryGetValue(nameOrId, out var direct) && direct is not null)
        {
            tool = direct;
            return true;
        }
        if (_catalog != null && _dispatcher != null &&
            _catalog.TryGet(nameOrId, out var buddy) && buddy is not null)
        {
            tool = new BuddyVoiceToolAdapter(buddy, _dispatcher);
            return true;
        }
        tool = null;
        return false;
    }

    /// <summary>
    /// Скользящее окно одинаковых вызовов: ключ — «имя\nканонический JSON
    /// аргументов». Возвращает true, когда вызов идёт СВЕРХ
    /// <see cref="IdenticalCallLimit"/> внутри <see cref="IdenticalCallWindow"/>
    /// (сам факт вызова уже учтён в очереди). Карта лениво чистится от протухших
    /// ключей, чтобы долгая сессия не копила хвосты.
    /// </summary>
    private bool IsRepeatedCall(string toolName, JsonElement args, out int repeats)
    {
        var now = _clock();
        var rawArgs = args.ValueKind == JsonValueKind.Undefined ? "" : args.GetRawText();
        var key = toolName + "\n" + rawArgs;
        var q = _recentCalls.GetOrAdd(key, _ => new Queue<DateTimeOffset>());
        lock (q)
        {
            var cutoff = now - IdenticalCallWindow;
            while (q.Count > 0 && q.Peek() < cutoff) q.Dequeue();
            q.Enqueue(now);
            repeats = q.Count;
        }

        // Ленивая уборка протухших ключей — карта не растёт бесконечно.
        if (_recentCalls.Count > 256)
        {
            var staleCutoff = now - IdenticalCallWindow;
            foreach (var kv in _recentCalls)
            {
                var queue = kv.Value;
                var dead = false;
                lock (queue)
                    dead = queue.Count == 0 || queue.Peek() < staleCutoff;
                if (dead) _recentCalls.TryRemove(kv.Key, out _);
            }
        }

        return repeats > IdenticalCallLimit;
    }
}
