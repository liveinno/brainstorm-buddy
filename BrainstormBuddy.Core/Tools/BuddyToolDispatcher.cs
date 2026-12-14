using System.Text.Json;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Tools;

/// <summary>Стабильные коды ошибок BuddyToolResult.ErrorCode (не локализуются).</summary>
public static class BuddyToolErrorCode
{
    public const string UnknownTool = "unknown-tool";
    public const string OutOfScope = "out-of-scope";
    public const string Unavailable = "unavailable";
    public const string PolicyDenied = "policy-denied";
    public const string ApprovalMissing = "approval-handler-missing";
    public const string ApprovalDenied = "approval-denied";
    public const string ApprovalBusy = "approval-busy";
    public const string Timeout = "timeout";
    public const string Cancelled = "cancelled";
    public const string InvalidArguments = "invalid-arguments";
    public const string ExecutorError = "executor-error";
    public const string EmptyResult = "empty-result";
}

/// <summary>
/// Может ли карточка предложить «всегда разрешать» это действие для этого
/// актора (персистентный ToolOverride → AllowAll, отзывается в редакторе
/// разрешений). Только ОБЫЧНЫЙ Ask: space-Allow/Scoped/Confirm, Deny и щит
/// недоверенного ввода — не основания для гранта. Запрещено запоминать
/// произвольный shell (os.command — одноразовое подтверждение не добавляет
/// команду в allowlist), управление рабочим столом, внешний MCP, чувствительные
/// инструменты (RequiresConfirmation/high-risk), недоверенный ход и вызовы
/// без локального актора (Delegation/Mcp/BackgroundJob — грант «для актора»
/// не выразить точным ключом override'а).
/// </summary>
public static class BuddyApprovalRememberable
{
    public static bool CanOffer(
        BuddyPolicyDecision decision,
        SpaceToolDecision spaceDecision,
        BuddyToolDescriptor tool,
        BuddyToolOrigin origin,
        bool turnHadUntrustedInput)
    {
        if (decision != BuddyPolicyDecision.Ask || spaceDecision != SpaceToolDecision.None)
            return false;
        if (turnHadUntrustedInput) return false;
        if (origin.Actor is not (BuddyToolActor.Voice or BuddyToolActor.MainLlm))
            return false;
        // RequiresConfirmation НЕ блокирует «всегда»: маркер необратимости остаётся
        // аннотацией карточки — стоящий грант применим и к write-инструментам.
        if (tool.Risk == BuddyToolRisk.High) return false;
        // Непостоянный контур: произвольный shell, внешний MCP, desktop-контроль
        // и прочие high-risk вызовы — одноразовое подтверждение, без грантов.
        if (tool.Group is BuddyToolGroup.Mcp or BuddyToolGroup.DesktopControl)
            return false;
        if (SpaceToolPolicy.IsHighRiskTool(tool) && tool.Group != BuddyToolGroup.LocalFiles) return false;
        return true;
    }

    /// <summary>Ключ ToolOverrides для гранта «всегда» показанных актора+инструмента
    /// («Voice:file.read»); null — актора точным ключом не выразить.</summary>
    public static string? NarrowGrantKey(BuddyApprovalRequest request)
        => CanOffer(BuddyPolicyDecision.Ask, SpaceToolDecision.None,
                request.Tool, request.Origin, request.TurnHadUntrustedInput)
           && request.Reason == BuddyApprovalReason.PolicyAsk
           && !string.IsNullOrWhiteSpace(request.Tool.StableId)
            ? request.Origin.Actor + ":" + request.Tool.StableId.Trim()
            : null;

    /// <summary>SettingsCatalog id для карточки/отказа по объяснению политики.
    /// Null — редактируемой точки нет (пространственная политика правится в
    /// редакторе пространства; UnknownActor — код, не настройка).</summary>
    public static string? PermissionTargetFor(BuddyPolicyExplanation? explanation)
    {
        if (explanation == null) return null;
        var sourceKey = explanation.SourceKey ?? "";
        // delegation:* — ключ выигравшей стороны; режем префикс и дальше общая схема.
        if (sourceKey.StartsWith("delegation:", StringComparison.Ordinal))
            sourceKey = sourceKey["delegation:".Length..];
        return explanation.Source switch
        {
            BuddyPolicySource.ActorPolicy => sourceKey == "VoicePolicy"
                ? BuddyPermissionSettingsTarget.ActorPolicy
                : BuddyPermissionSettingsTarget.MainPolicy,
            BuddyPolicySource.MemoryToolsPolicy => BuddyPermissionSettingsTarget.MemoryPolicy,
            BuddyPolicySource.MainChatConsent => BuddyPermissionSettingsTarget.MainChatConsent,
            BuddyPolicySource.ToolOverride => BuddyPermissionSettingsTarget.ToolOverrides,
            BuddyPolicySource.GroupOverride => BuddyPermissionSettingsTarget.GroupOverrides,
            // Повреждённая запись: ключ — имя правила → редактор override'ов,
            // «*Policy» → базовая политика, прочее → матрица эффективных политик.
            BuddyPolicySource.InvalidValue => sourceKey.EndsWith("Policy", StringComparison.Ordinal)
                ? (sourceKey == "VoicePolicy"
                    ? BuddyPermissionSettingsTarget.ActorPolicy : BuddyPermissionSettingsTarget.MainPolicy)
                : sourceKey.Length > 0
                    ? BuddyPermissionSettingsTarget.ToolOverrides
                    : BuddyPermissionSettingsTarget.EffectivePolicies,
            BuddyPolicySource.SafeDefault => BuddyPermissionSettingsTarget.EffectivePolicies,
            _ => null
        };
    }
}

/// <summary>
/// Порядок: каталог → scope → доступность → политика → подтверждение → исполнение.
/// Deny блокирует вызов даже после карточки. Space-Allow и Scoped снимают обычный Ask;
/// только Space-Allow снимает щит недоверенного ввода. Confirm требует карточку.
/// RequiresConfirmation аннотирует риск, но само по себе не вызывает карточку.
/// После карточки dispatcher повторно проверяет политику. Grant действует один вызов.
/// </summary>
public sealed class BuddyToolDispatcher : IBuddyToolDispatcher
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    private readonly IBuddyToolCatalog _catalog;
    private readonly IBuddyToolPolicyProvider _policy;
    private readonly LoggingService? _log;

    /// <summary>Одна ожидающая карточка на dispatcher; второй вызов получает approval-busy.</summary>
    private readonly SemaphoreSlim _approvalGate = new(1, 1);

    public BuddyToolDispatcher(
        IBuddyToolCatalog catalog,
        IBuddyToolPolicyProvider policy,
        LoggingService? log = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _log = log;
    }

    public async Task<BuddyToolResult> DispatchAsync(
        string toolNameOrId,
        JsonElement arguments,
        BuddyToolContext context,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        // ApprovalConfirmed — выход dispatcher'а (ставится после реальной карточки),
        // а не вход вызова: чужой true из переиспользованного контекста не должен
        // открывать capability-щиты исполнителей (browser_act submit и т.п.).
        context.ApprovalConfirmed = false;
        context.PrivateTelegramRecipient = null;
        context.RequireSearchField = false;

        // 1. Каталог.
        if (string.IsNullOrWhiteSpace(toolNameOrId) ||
            !_catalog.TryGet(toolNameOrId, out var tool) || tool == null)
        {
            return new BuddyToolResult(BuddyToolResultKind.UnknownTool,
                ErrorCode: BuddyToolErrorCode.UnknownTool,
                UserMessage: UiText.Tr($"Инструмент «{toolNameOrId}» не найден.",
                    $"Tool \"{toolNameOrId}\" not found."));
        }
        var descriptor = tool.Descriptor;
        var origin = NormalizeOrigin(context.Origin, context.CallId);

        // 2. Scope: группа инструмента должна быть достижимой в этом вызове.
        if (context.Scope == null || !context.Scope.Allows(descriptor.Group))
        {
            return new BuddyToolResult(BuddyToolResultKind.OutOfScope,
                ErrorCode: BuddyToolErrorCode.OutOfScope,
                UserMessage: UiText.Tr(
                    $"Инструмент «{descriptor.Name}» вне области текущего вызова.",
                    $"Tool \"{descriptor.Name}\" is outside the current call scope."));
        }

        using var browserSlot = descriptor.Group == BuddyToolGroup.Browser
            ? await BrowserTurnQueue.Shared.EnterAsync(ct).ConfigureAwait(false) : null;

        // 3. Capability до политики: dead service не должен тратить approval.
        BuddyToolAvailability availability;
        try
        {
            availability = await tool.CheckAvailabilityAsync(context, ct).ConfigureAwait(false)
                ?? BuddyToolAvailability.Unavailable("null");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new BuddyToolResult(BuddyToolResultKind.Cancelled,
                ErrorCode: BuddyToolErrorCode.Cancelled);
        }
        catch (Exception ex)
        {
            availability = BuddyToolAvailability.Unavailable(ex.GetType().Name);
            _log?.Warn($"BuddyTool {descriptor.StableId}: capability check failed: {ex.Message}", "Tools");
        }
        if (!availability.Available)
        {
            return new BuddyToolResult(BuddyToolResultKind.Unavailable,
                ErrorCode: availability.Code ?? BuddyToolErrorCode.Unavailable,
                UserMessage: availability.Reason,
                SettingsTarget: availability.SettingsTarget);
        }

        var spaceSpec = SpaceToolPolicy.Parse(context.SpaceToolAllowlistJson);
        var spaceDecision = SpaceToolPolicy.Evaluate(spaceSpec, descriptor,
            command: TryGetArgString(arguments, "command"),
            commandArgs: TryGetArgString(arguments, "args"));
        var approved = context.OuterApproval == BuddyOuterApproval.Granted;
        // После одной карточки проверяем живую политику ещё раз. Grant не отменяет Deny.
        while (true)
        {
            var decision = _policy.Resolve(origin, descriptor);
            if (decision == BuddyPolicyDecision.Deny)
            {
                // Точная причина запрета + ссылка на редактируемую настройку;
                // без редактора — честный текст без мёртвой ссылки.
                var denied = _policy is IBuddyToolPolicyExplainer explainer
                    ? explainer.Explain(origin, descriptor) : null;
                return new BuddyToolResult(BuddyToolResultKind.PolicyDenied,
                    ErrorCode: BuddyToolErrorCode.PolicyDenied,
                    UserMessage: PolicyDeniedMessage(descriptor, denied),
                    SettingsTarget: BuddyApprovalRememberable.PermissionTargetFor(denied));
            }

            if (spaceDecision == SpaceToolDecision.Deny)
            {
                return new BuddyToolResult(BuddyToolResultKind.PolicyDenied,
                    ErrorCode: "space-policy-denied",
                    UserMessage: UiText.Tr(
                        $"Вызов «{descriptor.Name}» запрещён политикой активного пространства " +
                        "(правится в редакторе пространства).",
                        $"Tool \"{descriptor.Name}\" is denied by the active space policy " +
                        "(edit the space's tool policy)."), SettingsTarget: BuddyPermissionSettingsTarget.ForSpace(context.PolicySpaceId));
            }

            if (approved) break;
            var outcome = BuddyApprovalPolicy.Evaluate(_policy, decision, spaceDecision, origin,
                context.HasUntrustedInputInTurn, descriptor, tool, arguments, context.PlannedBeforeExternalRead, context.TurnState,
                context.SpaceWorkspacePath);
            if (outcome.Blocked) return BuddyToolResult.Denied(BuddyApprovalPolicy.ExternalActionBlocked,
                BuddyApprovalPolicy.BlockedMessage, BuddyPermissionSettingsTarget.MainChatConsent);
            if (outcome.Card == null)
            {
                context.PrivateTelegramRecipient = outcome.PrivateRecipient;
                context.RequireSearchField = context.HasUntrustedInputInTurn && spaceDecision != SpaceToolDecision.Allow &&
                    tool is BrainstormBuddy.Tools.Impl.BrowserActTool && TryGetArgString(arguments, "action") == "type";
                break;
            }
            var allowRemember = BuddyApprovalRememberable.CanOffer(
                decision, spaceDecision, descriptor, origin,
                context.HasUntrustedInputInTurn);
            var deny = await ApproveOnceAsync(
                    descriptor, origin, arguments, context, outcome.Card.Value, allowRemember, ct)
                .ConfigureAwait(false);
            if (deny != null) return deny;
            approved = true;
        }

        // Внешняя карточка (BuddyOuterApproval) или внутренний Ask-раунд —
        // для capability-щитов исполнителей это одно реальное подтверждение.
        if (approved) context.ApprovalConfirmed = true;

        // 7. Execute с timeout (linked CTS: внешняя отмена → Cancelled, таймер → Timeout).
        var effectiveTimeout = timeout is { } t && t > TimeSpan.Zero ? t : DefaultTimeout;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(effectiveTimeout);
        try
        {
            var result = await tool.ExecuteAsync(arguments, context, linked.Token)
                .ConfigureAwait(false);
            if (result == null)
                return new BuddyToolResult(BuddyToolResultKind.ExecutorError,
                    ErrorCode: BuddyToolErrorCode.EmptyResult,
                    UserMessage: UiText.Tr("Инструмент вернул пустой результат.",
                        "Tool returned an empty result."));
            // BB-083: вывод недоверенного источника (или помеченный tainted)
            // оборачивается <untrusted_data> и помечает ход — последующие
            // высокорисковые вызовы в этом ходу требуют подтверждения.
            if (SpaceToolPolicy.ResultIsUntrusted(descriptor, result))
            {
                SpaceToolPolicy.WrapUntrustedOutputFields(result.Output, descriptor.Name);
                context.HasUntrustedInputInTurn = true;
            }
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new BuddyToolResult(BuddyToolResultKind.Cancelled,
                ErrorCode: BuddyToolErrorCode.Cancelled);
        }
        catch (OperationCanceledException)
        {
            return new BuddyToolResult(BuddyToolResultKind.Timeout,
                ErrorCode: BuddyToolErrorCode.Timeout,
                UserMessage: UiText.Tr(
                    $"Инструмент «{descriptor.Name}» не ответил за {effectiveTimeout.TotalSeconds:0} с.",
                    $"Tool \"{descriptor.Name}\" timed out after {effectiveTimeout.TotalSeconds:0}s."));
        }
        catch (JsonException ex)
        {
            return new BuddyToolResult(BuddyToolResultKind.InvalidArguments,
                ErrorCode: BuddyToolErrorCode.InvalidArguments,
                UserMessage: ex.Message);
        }
        catch (Exception ex)
        {
            _log?.Warn($"BuddyTool {descriptor.StableId} failed: {ex.Message}", "Tools");
            return new BuddyToolResult(BuddyToolResultKind.ExecutorError,
                ErrorCode: BuddyToolErrorCode.ExecutorError,
                UserMessage: UiText.Tr(
                    $"Инструмент «{descriptor.Name}» завершился ошибкой.",
                    $"Tool \"{descriptor.Name}\" failed."));
        }
    }

    /// <summary>
    /// Один раунд approval-карточки. null = разрешено; иначе терминальный отказ.
    /// </summary>
    private async Task<BuddyToolResult?> ApproveOnceAsync(
        BuddyToolDescriptor descriptor,
        BuddyToolOrigin origin,
        JsonElement arguments,
        BuddyToolContext context,
        BuddyApprovalReason reason,
        bool allowRemember,
        CancellationToken ct)
    {
        var handler = context.ApprovalHandler;
        if (handler == null)
        {
            return new BuddyToolResult(BuddyToolResultKind.ApprovalDenied,
                ErrorCode: BuddyToolErrorCode.ApprovalMissing,
                UserMessage: UiText.Tr(
                    $"Вызов «{descriptor.Name}» требует подтверждения, но обработчик недоступен.",
                    $"Tool \"{descriptor.Name}\" needs approval, but no handler is available."));
        }

        // Конкурентный pending approval → мгновенный отказ «busy» (без ожидания).
        bool entered;
        try
        {
            entered = await _approvalGate.WaitAsync(0, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new BuddyToolResult(BuddyToolResultKind.Cancelled,
                ErrorCode: BuddyToolErrorCode.Cancelled);
        }
        if (!entered)
        {
            return new BuddyToolResult(BuddyToolResultKind.ApprovalDenied,
                ErrorCode: BuddyToolErrorCode.ApprovalBusy,
                UserMessage: UiText.Tr("Уже ожидается другое подтверждение.",
                    "Another approval is already pending."));
        }

        try
        {
            var request = new BuddyApprovalRequest(
                context.CallId, origin, descriptor,
                BuddyArgsSanitizer.Summarize(arguments),
                descriptor.RequiresConfirmation,
                reason, allowRemember, context.HasUntrustedInputInTurn);
            var ok = await handler(request, ct).ConfigureAwait(false);
            if (ok) return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Карточка закрыта/отменена своим токеном — отказ, а не отмена вызова.
        }
        catch (OperationCanceledException)
        {
            return new BuddyToolResult(BuddyToolResultKind.Cancelled,
                ErrorCode: BuddyToolErrorCode.Cancelled);
        }
        catch (Exception ex)
        {
            _log?.Warn($"BuddyTool approval for {descriptor.StableId} failed: {ex.Message}", "Tools");
        }
        finally
        {
            _approvalGate.Release();
        }

        return new BuddyToolResult(BuddyToolResultKind.ApprovalDenied,
            ErrorCode: BuddyToolErrorCode.ApprovalDenied,
            UserMessage: UiText.Tr(
                $"Вызов «{descriptor.Name}» отклонён.",
                $"Tool \"{descriptor.Name}\" was denied."),
            SettingsTarget: GrantSettingsTarget(reason, allowRemember, context));
    }

    /// <summary>Карточка отклонена, а стоящий грант не применим — показываем
    /// отдельный маршрут в настройки: точечный override для обычного Ask,
    /// редактор политики пространства для SpaceConfirm. Щит недоверенного ввода
    /// грантом не снимается — маршрут ведёт на матрицу политик, не на грант.</summary>
    private static string? GrantSettingsTarget(BuddyApprovalReason reason, bool allowRemember,
        BuddyToolContext context)
        => allowRemember ? null : reason switch
        {
            BuddyApprovalReason.PolicyAsk => BuddyPermissionSettingsTarget.ToolOverrides,
            BuddyApprovalReason.SpaceConfirm =>
                BuddyPermissionSettingsTarget.ForSpace(context.PolicySpaceId)
                    ?? BuddyPermissionSettingsTarget.EffectivePolicies,
            _ => BuddyPermissionSettingsTarget.EffectivePolicies,
        };

    /// <summary>Строковый аргумент вызова для space-policy (command/args); null при иной форме.</summary>
    private static string? TryGetArgString(JsonElement arguments, string name)
        => arguments.ValueKind == JsonValueKind.Object
           && arguments.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    /// <summary>
    /// Причина Deny по объяснению провайдера: какая именно политика запретила
    /// (правится в редакторе разрешений) — без деталей недоступного конфига.
    /// </summary>
    private static string PolicyDeniedMessage(
        BuddyToolDescriptor descriptor, BuddyPolicyExplanation? denied)
        => denied?.Source switch
        {
            BuddyPolicySource.ActorPolicy => UiText.Tr(
                $"Вызов «{descriptor.Name}» запрещён базовой политикой {denied.SourceKey} (Deny).",
                $"Tool \"{descriptor.Name}\" is denied by the {denied.SourceKey} base policy (Deny)."),
            BuddyPolicySource.MemoryToolsPolicy => UiText.Tr(
                $"Вызов «{descriptor.Name}» запрещён политикой MemoryToolsPolicy (Deny).",
                $"Tool \"{descriptor.Name}\" is denied by MemoryToolsPolicy (Deny)."),
            BuddyPolicySource.ToolOverride => UiText.Tr(
                $"Вызов «{descriptor.Name}» запрещён поинструментным override «{denied.SourceKey}».",
                $"Tool \"{descriptor.Name}\" is denied by the tool override \"{denied.SourceKey}\"."),
            BuddyPolicySource.GroupOverride => UiText.Tr(
                $"Вызов «{descriptor.Name}» запрещён групповым override «{denied.SourceKey}».",
                $"Tool \"{descriptor.Name}\" is denied by the group override \"{denied.SourceKey}\"."),
            BuddyPolicySource.InvalidValue => UiText.Tr(
                $"Вызов «{descriptor.Name}» отклонён: запись политики повреждена " +
                $"({denied.SourceKey ?? "базовая политика"}) — проверьте настройку.",
                $"Tool \"{descriptor.Name}\" was rejected: a policy entry is invalid " +
                $"({denied.SourceKey ?? "base policy"}) — check the setting."),
            _ => UiText.Tr(
                $"Вызов «{descriptor.Name}» запрещён политикой.",
                $"Tool \"{descriptor.Name}\" is denied by policy.")
        };

    /// <summary>Делегация без родителя трактуется как Voice→MainLlm (спека BB-079).</summary>
    private static BuddyToolOrigin NormalizeOrigin(BuddyToolOrigin origin, string callId)
    {
        if (origin == null) return new BuddyToolOrigin(BuddyToolActor.MainLlm, CallId: callId);
        if (origin.Actor == BuddyToolActor.Delegation && origin.ParentActor == null)
            return origin with { ParentActor = BuddyToolActor.Voice, CallId = origin.CallId ?? callId };
        return origin.CallId == null ? origin with { CallId = callId } : origin;
    }
}
