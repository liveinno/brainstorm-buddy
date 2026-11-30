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
/// Единый gate → approval → execute. Порядок: catalog → scope → capability →
/// policy → approval (только при decision=Ask) → RE-RESOLVE policy → execute с timeout.
/// AllowAll никогда не вызывает ApprovalHandler — в т.ч. для RequiresConfirmation-
/// инструментов (флаг — маркер риска/аннотации карточки, не отдельный gate).
/// AskEach без ApprovalHandler = отказ; одновременных pending approval не бывает
/// (второй вызов — «approval-busy»). Grant одноразовый и не переживает процесс.
/// </summary>
public sealed class BuddyToolDispatcher : IBuddyToolDispatcher
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    private readonly IBuddyToolCatalog _catalog;
    private readonly IBuddyToolPolicyProvider _policy;
    private readonly LoggingService? _log;

    /// <summary>Один pending approval на процесс: второй вызов сразу ApprovalDenied.</summary>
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

        // 4–6. Policy → approval → re-resolve (цикл покрывает переключение
        // политики во время ожидания карточки; не более 2 approvals на вызов).
        // BuddyOuterApproval — доказательство реальной карточки внешнего gate для
        // этого вызова: удовлетворяет Ask-раунд без второй карточки, но не
        // отменяет Deny (решение политики вычисляется до проверки флага).
        var approved = context.OuterApproval != null;
        // BB-083: снимок пространственной политики + щит prompt-injection.
        var spaceSpec = SpaceToolPolicy.Parse(context.SpaceToolAllowlistJson);
        var untrustedSeen = context.HasUntrustedInputInTurn;
        for (var round = 0; round < 3; round++)
        {
            var decision = _policy.Resolve(origin, descriptor);
            if (decision == BuddyPolicyDecision.Deny)
            {
                return new BuddyToolResult(BuddyToolResultKind.PolicyDenied,
                    ErrorCode: BuddyToolErrorCode.PolicyDenied,
                    UserMessage: UiText.Tr(
                        $"Вызов «{descriptor.Name}» запрещён политикой.",
                        $"Tool \"{descriptor.Name}\" is denied by policy."));
            }

            // Пространственная политика: Deny перекрывает; явный Allow понижает
            // глобальный Ask (но никогда не Deny — он уже возвращён выше);
            // Confirm поднимает Allow→Ask. После недоверенного ввода высокорисковые
            // вызовы требуют карточки, если пространство их явно не разрешило.
            var spaceDecision = SpaceToolPolicy.Evaluate(spaceSpec, descriptor,
                command: TryGetArgString(arguments, "command"),
                commandArgs: TryGetArgString(arguments, "args"));
            if (spaceDecision == SpaceToolDecision.Deny)
            {
                return new BuddyToolResult(BuddyToolResultKind.PolicyDenied,
                    ErrorCode: "space-policy-denied",
                    UserMessage: UiText.Tr(
                        $"Вызов «{descriptor.Name}» запрещён политикой активного пространства.",
                        $"Tool \"{descriptor.Name}\" is denied by the active space policy."));
            }

            var needsApproval = !approved &&
                ((decision == BuddyPolicyDecision.Ask && spaceDecision != SpaceToolDecision.Allow)
                    || spaceDecision == SpaceToolDecision.Confirm
                    || (untrustedSeen && SpaceToolPolicy.IsHighRiskTool(descriptor)
                        && spaceDecision != SpaceToolDecision.Allow));
            if (!needsApproval)
                break;

            var deny = await ApproveOnceAsync(descriptor, origin, arguments, context, ct)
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
                descriptor.RequiresConfirmation);
            var ok = await handler(request, ct).ConfigureAwait(false);
            // Capability-сигнал исполнителям: этот вызов прошёл карточку.
            if (ok) { context.ApprovalConfirmed = true; return null; }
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
                $"Tool \"{descriptor.Name}\" was denied."));
    }

    /// <summary>Строковый аргумент вызова для space-policy (command/args); null при иной форме.</summary>
    private static string? TryGetArgString(JsonElement arguments, string name)
        => arguments.ValueKind == JsonValueKind.Object
           && arguments.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    /// <summary>Делегация без родителя трактуется как Voice→MainLlm (спека BB-079).</summary>
    private static BuddyToolOrigin NormalizeOrigin(BuddyToolOrigin origin, string callId)
    {
        if (origin == null) return new BuddyToolOrigin(BuddyToolActor.MainLlm, CallId: callId);
        if (origin.Actor == BuddyToolActor.Delegation && origin.ParentActor == null)
            return origin with { ParentActor = BuddyToolActor.Voice, CallId = origin.CallId ?? callId };
        return origin.CallId == null ? origin with { CallId = callId } : origin;
    }
}
