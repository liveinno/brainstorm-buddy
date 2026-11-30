using BrainstormBuddy.Core.Mcp.Catalog;

namespace BrainstormBuddy.Tools.Host;

/// <summary>
/// Шов UI-хоста для карточки подтверждения установки MCP-сервера (BB-087).
/// Реализация — app-слой (McpInstallHostAdapter → McpInstallConfirmDialog);
/// всегда вызывается на UI-потоке реализацией сама (Dispatcher). null =
/// пользователь отменил — инструмент возвращает ok:false/cancelled_by_user.
/// </summary>
public interface IMcpInstallHost
{
    /// <summary>Показать карточку подтверждения по плану; null — отмена.</summary>
    Task<McpInstallConfirmation?> ConfirmInstallAsync(
        McpInstallPlan plan, CancellationToken ct);
}
