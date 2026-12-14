using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using BrainstormBuddy.Config;
using BrainstormBuddy.Core.Mcp;
using BrainstormBuddy.Core.Mcp.Outgoing;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// Встроенный MCP-транспорт единого каталога BB-079: главный чат видит те же
/// host-инструменты, что и Voice, через synthetic-сервер «Инструменты Buddy».
/// Имена для модели: <c>buddy_&lt;legacyName&gt;</c>; OriginalName = legacy-имя
/// каталога. Вызов идёт через <see cref="IBuddyToolDispatcher.DispatchAsync"/>
/// со свежим контекстом: gate tool-loop резолвит настоящий дескриптор
/// (<see cref="DescriptorFor"/>) и передаёт свой исход (origin/scope/факт
/// карточки) явно — через <see cref="CallToolGatedAsync"/> и
/// <see cref="BuddyToolContext.OuterApproval"/>; внутри dispatcher повторный
/// Ask покрывается доказательством, без синтетического авто-approve.
///
/// Дедупликация с сервером «Память Buddy»: когда встроенный поиск памяти активен,
/// memory_search / meetings_search / memory_source_read каталога не экспортируются —
/// их покрывает <see cref="BuiltinMemoryTools"/> (включая бюджет и дедуп).
/// </summary>
public sealed class BuiltinCatalogTools : IMcpToolTransport
{
    public const string ServerId = "builtin-tools";

    /// <summary>Сервер-«обёртка» для tool-loop: каталог Buddy, не внешний MCP.</summary>
    public static McpOutgoingServer Server { get; } = new()
    {
        Id = ServerId,
        Name = UiText.Tr("Инструменты Buddy", "Buddy tools"),
        Transport = "builtin",
        Trust = "own",
        Enabled = true,
    };

    private static readonly HashSet<string> MemoryBuiltinNames = new(StringComparer.Ordinal)
    {
        "memory_search", "meetings_search", "memory_source_read",
    };

    private readonly IBuddyToolCatalog _catalog;
    private readonly IBuddyToolDispatcher _dispatcher;
    private readonly Func<bool> _memoryBuiltinActive;
    private readonly IMcpToolTransport? _fallback;

    /// <summary>Внешний транспорт ниже по цепочке (BuiltinMemoryTools → McpClientManager).</summary>
    public IMcpToolTransport? Fallback => _fallback;

    public BuiltinCatalogTools(
        IBuddyToolCatalog catalog,
        IBuddyToolDispatcher dispatcher,
        Func<bool>? memoryBuiltinActive = null,
        IMcpToolTransport? fallback = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(dispatcher);
        _catalog = catalog;
        _dispatcher = dispatcher;
        _memoryBuiltinActive = memoryBuiltinActive ?? (() => false);
        _fallback = fallback;
    }

    public Task<IReadOnlyList<McpToolSpec>> ListToolsAsync(McpOutgoingServer server, CancellationToken ct)
    {
        if (server.Id != ServerId)
            return _fallback?.ListToolsAsync(server, ct)
                ?? Task.FromResult<IReadOnlyList<McpToolSpec>>(Array.Empty<McpToolSpec>());

        var skipMemory = _memoryBuiltinActive();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var specs = new List<McpToolSpec>();
        foreach (var tool in _catalog.VisibleFor(BuddyToolActor.MainLlm, BuddyToolScope.Full))
        {
            var d = tool.Descriptor;
            if (skipMemory && MemoryBuiltinNames.Contains(d.Name))
                continue;
            var adapter = "buddy_" + d.Name;
            if (!used.Add(adapter))
                continue;
            specs.Add(new McpToolSpec(
                adapter, ServerId, Server.Name, d.Name,
                d.Description,
                JsonSerializer.SerializeToElement(d.ParametersJsonSchema),
                MapRisk(d.Risk)));
        }
        return Task.FromResult<IReadOnlyList<McpToolSpec>>(specs);
    }

    /// <summary>
    /// Настоящий дескриптор каталога для единого gate в tool-loop: stableId,
    /// группа, риск и RequiresConfirmation — иначе loop видел бы только
    /// mcp-обёртку и не резолвил бы ToolOverrides/групповые политики.
    /// </summary>
    public BuddyToolDescriptor? DescriptorFor(McpOutgoingServer server, McpToolSpec spec)
    {
        if (server.Id != ServerId || spec.ServerId != ServerId)
            return null;
        return _catalog.TryGet(spec.OriginalName, out var tool) ? tool?.Descriptor : null;
    }

    /// <summary>
    /// Настоящий IBuddyTool для спеки каталога — нужен gate'у tool-loop для
    /// capability-проверки (CheckAvailabilityAsync) ДО approval-карточки.
    /// </summary>
    public IBuddyTool? ToolFor(McpOutgoingServer server, McpToolSpec spec)
    {
        if (server.Id != ServerId || spec.ServerId != ServerId)
            return null;
        return _catalog.TryGet(spec.OriginalName, out var tool) ? tool : null;
    }

    // Tool results are JSON nested in the model request, not HTML. Avoid emitting six ASCII
    // characters per Cyrillic letter and truncating usable source text mid-page.
    private static readonly JsonSerializerOptions WebOutputJson = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.Cyrillic),
    };

    /// <summary>
    /// Вызов инструмента каталога. Gate tool-loop (при сконфигурированном
    /// PolicyProvider) передаёт свой исход через <see cref="CallToolGatedAsync"/>:
    /// реальные origin/scope и факт пройденной карточки. Прямой интерфейсный
    /// вызов (тесты, legacy-путь без gate) диспетчит со scope Full, origin
    /// MainLlm и БЕЗ доказательства approval — повторный Ask внутри dispatcher
    /// обрабатывает переданный handler как обычно; при его отсутствии AskEach
    /// завершится отказом, а не синтетическим авто-разрешением.
    /// </summary>
    public Task<McpToolCallResult> CallToolAsync(
        McpOutgoingServer server, McpToolSpec tool, string argsJson,
        IProgress<McpToolProgress>? progress, CancellationToken ct)
        => CallToolGatedAsync(server, tool, argsJson, progress, null, null, false, ct);

    /// <summary>
    /// Явная передача исхода внешнего gate (BB-080): loop зовёт этот метод
    /// вместо <see cref="CallToolAsync"/> для вызовов каталога, чтобы внутренний
    /// dispatch получил те же origin/scope и доказательство реальной карточки
    /// (<paramref name="gateApproved"/> → <see cref="BuddyToolContext.OuterApproval"/>).
    /// Дубля карточки нет: dispatcher удовлетворяет Ask-раунд доказательством;
    /// реальный <paramref name="gateContext"/>.ApprovalHandler сохраняется для
    /// случая переключения политики между resolve — новый Ask = новая карточка,
    /// а не авто-grant. AllowAll: gateApproved=false → ApprovalConfirmed остаётся
    /// false, чувствительные действия (browser_act submit) честно safety-deny.
    /// </summary>
    public async Task<McpToolCallResult> CallToolGatedAsync(
        McpOutgoingServer server, McpToolSpec tool, string argsJson,
        IProgress<McpToolProgress>? progress,
        BuddyToolContext? gateContext, BuddyToolOrigin? gateOrigin,
        bool gateApproved, CancellationToken ct, bool plannedBeforeExternalRead = false)
    {
        if (server.Id != ServerId)
            return await (_fallback?.CallToolAsync(server, tool, argsJson, progress, ct)
                ?? Task.FromResult(new McpToolCallResult(
                    "ERROR: каталог инструментов Buddy не настроен, внешний MCP-сервер недоступен",
                    true, 0))).ConfigureAwait(false);

        var sw = Stopwatch.StartNew();
        JsonElement args;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);
            args = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return new McpToolCallResult("ERROR: некорректный JSON аргументов.", true, sw.ElapsedMilliseconds);
        }

        // Свежий контекст на вызов: origin — вычисленный gate'ом (при Voice→Main
        // делегации это Delegation с ParentActor=Voice, иначе MainLlm), scope —
        // тот же, что проверял gate. Реальный handler передаётся для честного
        // нового Ask при смене политики; доказательство — только при факте карточки.
        var context = new BuddyToolContext
        {
            CallId = Guid.NewGuid().ToString("N"),
            Origin = gateOrigin ?? new BuddyToolOrigin(BuddyToolActor.MainLlm),
            Scope = gateContext?.Scope ?? BuddyToolScope.Full,
            ApprovalHandler = gateContext?.ApprovalHandler,
            OuterApproval = gateApproved ? BuddyOuterApproval.Granted : null,
            PlannedBeforeExternalRead = plannedBeforeExternalRead,
            ApprovalConfirmed = gateApproved || gateContext?.ApprovalConfirmed == true,
            // BB-083: вложенный вызов живёт в том же пространстве и том же ходе —
            // workspace/allowlist/untrusted-флаг наследуются от внешнего контекста.
            SpaceWorkspacePath = gateContext?.SpaceWorkspacePath,
            MeetingKey = gateContext?.MeetingKey,
            MemoryMeetingId = gateContext?.MemoryMeetingId,
            IsCurrentChat = gateContext?.IsCurrentChat,
            SpaceToolAllowlistJson = gateContext?.SpaceToolAllowlistJson,
            PolicySpaceId = gateContext?.PolicySpaceId,
            // BB-2.62: карточка согласия file.* — тот же host-контур, что и у
            // внешнего вызова (per-call grant, без кэша между вызовами).
            FileConsentHandler = gateContext?.FileConsentHandler,
            BackupRootDir = gateContext?.BackupRootDir,
            // Also inherit the per-context flag when no shared turn was supplied.
            HasUntrustedInputInTurn = gateContext?.HasUntrustedInputInTurn == true,
            TurnState = gateContext?.TurnState,
        };

        var result = await _dispatcher.DispatchAsync(tool.OriginalName, args, context, timeout: null, ct)
            .ConfigureAwait(false);
        if (gateContext is { TurnState: null } && context.HasUntrustedInputInTurn)
            gateContext.HasUntrustedInputInTurn = true;

        if (result.IsSuccess)
        {
            // Браузерные чтения тоже несут живой текст страницы (links/text/
            // open) — та же причина держать кириллицу без \uXXXX-эскейпа.
            var content = result.Output?.ToJsonString(
                (tool.OriginalName is "web_fetch" or "web_search" or "keyword_stats")
                || tool.OriginalName.StartsWith("browser_", StringComparison.Ordinal)
                    ? WebOutputJson : null) ?? "{}";
            return new McpToolCallResult(content, false, sw.ElapsedMilliseconds, result.Images);
        }
        var error = $"ERROR ({result.ErrorCode ?? result.Kind.ToString()}): {result.UserMessage ?? "вызов не выполнен"}";
        if (!string.IsNullOrWhiteSpace(result.SettingsTarget))
            error += $"\n[Настройка / Setting](buddy://settings/{Uri.EscapeDataString(result.SettingsTarget)})";
        return new McpToolCallResult(error, true, sw.ElapsedMilliseconds) { SettingsTarget = result.SettingsTarget };
    }

    private static McpActionRisk MapRisk(BuddyToolRisk risk) => risk switch
    {
        BuddyToolRisk.Low => McpActionRisk.ReadOnly,
        BuddyToolRisk.Medium => McpActionRisk.Mutating,
        _ => McpActionRisk.Destructive,
    };
}
