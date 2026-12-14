using System.Text.Json;
using BrainstormBuddy.Tools.Impl;

namespace BrainstormBuddy.Tools;

/// <summary>Both the outer tool loop and the executor use this decision after the scope and Deny gates.</summary>
internal static class BuddyApprovalPolicy
{
    internal const string ExternalActionBlocked = "external-action-not-authorized";
    internal static string BlockedMessage => UiText.Tr(
        "Действие не выполнено после чтения сайта, файла или экрана. Для снимка страницы передайте capture_id из browser_screenshot. Произвольную команду ОС задайте отдельным сообщением. Повторно включать «Разрешить всё» не нужно.",
        "No action taken after reading a site, file or screen. To deliver a browser screenshot, pass the capture_id from browser_screenshot. Request an OS command in a separate message. You do not need to enable Allow all again.");

    internal readonly record struct Outcome(BuddyApprovalReason? Card = null, bool Blocked = false, long? PrivateRecipient = null);

    public static Outcome Evaluate(IBuddyToolPolicyProvider policy, BuddyPolicyDecision decision,
        SpaceToolDecision space, BuddyToolOrigin origin, bool external, BuddyToolDescriptor descriptor,
        IBuddyTool? builtin, JsonElement args, bool plannedBeforeExternalRead = false, BuddyToolTurnState? turn = null,
        string? workspacePath = null)
    {
        if (space == SpaceToolDecision.Confirm) return new(BuddyApprovalReason.SpaceConfirm);
        if (external && space != SpaceToolDecision.Allow)
        {
            var mainConsent = policy.AllowAllMainChatTools && origin is { Actor: BuddyToolActor.MainLlm, IsInteractiveMainChat: true };
            // The entire batch (names AND arguments) was fixed before the model saw the external reply.
            // This is not a confirmation for executor guards and does not apply to a later round.
            if (mainConsent && decision == BuddyPolicyDecision.Allow && plannedBeforeExternalRead) return default;
            // BB-2.77: под «Разрешить всё» запись file_write/file_patch СТРОГО внутри
            // рабочей папки текущего треда — это локальный артефакт чата, а не
            // внешнее действие. За пределами workspace-щит работает как раньше.
            if (mainConsent && decision == BuddyPolicyDecision.Allow
                && origin is { Actor: BuddyToolActor.MainLlm, IsInteractiveMainChat: true }
                && WriteInsideWorkspace(builtin, args, workspacePath)) return default;
            if (SpaceToolPolicy.IsHighRiskTool(descriptor) || mainConsent &&
                (descriptor.Risk == BuddyToolRisk.High || descriptor.RequiresConfirmation ||
                 descriptor.Group == BuddyToolGroup.Mcp && (builtin is McpCallTool || descriptor.Risk != BuddyToolRisk.Low)))
            {
                if (decision == BuddyPolicyDecision.Allow && (mainConsent || policy.AllowExternalDataShortcuts) &&
                    origin.Actor is BuddyToolActor.MainLlm or BuddyToolActor.Voice or BuddyToolActor.Delegation or BuddyToolActor.BackgroundJob)
                {
                    if (builtin is TelegramSendPhotoTool photo && turn?.ResolveCapture(args) != null &&
                        photo.PrivateRecipientForShortcut(args) is { } recipient) return new(PrivateRecipient: recipient);
                    if (IsOwnerShortcut(builtin, args, turn, out var privateRecipient)) return new(PrivateRecipient: privateRecipient);
                    if (mainConsent && builtin is AppLaunchTool && BrowserAppNavigation.TryParse(args, out _, out _)) return default;
                }
                // A standing owner choice suppresses repeated shield cards, not executor safeguards.
                var noPrompt = mainConsent || policy.AllowAllMainChatTools && policy.AllowExternalDataShortcuts &&
                    decision == BuddyPolicyDecision.Allow && origin.Actor is BuddyToolActor.Voice or BuddyToolActor.Delegation;
                return noPrompt ? new(Blocked: true) : new(BuddyApprovalReason.UntrustedInputShield);
            }
        }
        return decision == BuddyPolicyDecision.Ask && space is not (SpaceToolDecision.Allow or SpaceToolDecision.Scoped)
            ? new(BuddyApprovalReason.PolicyAsk) : default;
    }

    private static bool IsOwnerShortcut(IBuddyTool? tool, JsonElement args, BuddyToolTurnState? turn, out long? privateRecipient)
    {
        privateRecipient = null;
        if (args.ValueKind != JsonValueKind.Object) return false;
        // Match the registered implementation, not an external tool with a similar name.
        switch (tool)
        {
            case TelegramSendMessageTool text:
                privateRecipient = text.PrivateRecipientForShortcut(args);
                return privateRecipient.HasValue;
            case DesktopWindowActivateTool or DesktopScrollTool:
                return true;
            case BrowserActTool when args.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.String
                && KnownTabArg(args, turn):
                return action.ValueEquals("scroll") || action.ValueEquals("activate") || action.ValueEquals("switch_tab") ||
                    action.ValueEquals("back") || (action.ValueEquals("navigate") && args.TryGetProperty("url", out var address) &&
                    address.ValueKind == JsonValueKind.String && Uri.TryCreate(address.GetString(), UriKind.Absolute, out var uri) &&
                    uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0) ||
                    (action.ValueEquals("type") && BrowserActTool.IsOwnerSearchTyping(args, turn?.OwnerUtterance));
            default:
                return false;
        }
    }

    /// <summary>Явный `tab` аргумент действия адресует только вкладке, которую
    /// хост уже видел в этом ходе (browser_tabs): неизвестный id — не shortcut.</summary>
    private static bool KnownTabArg(JsonElement args, BuddyToolTurnState? turn)
        => !args.TryGetProperty("tab", out var tab) ||
           (tab.ValueKind == JsonValueKind.String && turn?.IsKnownBrowserTab(tab.GetString()) == true);

    /// <summary>file_write/file_patch с path СТРОГО внутри workspacePath (теми же
    /// проверками, что SpaceToolPolicy.TryResolveWithWorkspace: нормализация +
    /// reparse points + запрет «..»; абсолютный путь вне workspace не пропускаем).</summary>
    private static bool WriteInsideWorkspace(IBuddyTool? builtin, JsonElement args, string? workspacePath)
    {
        if (builtin is not (FileWriteTool or FilePatchTool)) return false;
        var ws = SpaceToolPolicy.NormalizeWorkspacePath(workspacePath);
        if (ws == null || args.ValueKind != JsonValueKind.Object ||
            !args.TryGetProperty("path", out var p) || p.ValueKind != JsonValueKind.String)
            return false;
        var raw = p.GetString();
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var expanded = Environment.ExpandEnvironmentVariables(raw);
        if (FileRootsGuard.HasParentSegment(expanded)) return false;
        return SpaceToolPolicy.TryResolveWithWorkspace(new FileRootsGuard(static () => []), expanded, ws, out var full, out _)
            && FileRootsGuard.IsInside(full, ws);
    }
}
