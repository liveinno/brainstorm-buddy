using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using BrainstormBuddy.Core.Mcp.Catalog;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy;

/// <summary>
/// App-слой для <see cref="IMcpInstallHost"/>: показывает карточку
/// <see cref="McpInstallConfirmDialog"/> на UI-потоке с владельцем —
/// активным окном приложения. Тонкий адаптер; вся логика — в диалоге.
/// </summary>
public sealed class McpInstallHostAdapter : IMcpInstallHost
{
    private readonly App _app;

    public McpInstallHostAdapter(App app) => _app = app;

    public Task<McpInstallConfirmation?> ConfirmInstallAsync(
        McpInstallPlan plan, CancellationToken ct)
    {
        Window? owner = null;
        try { owner = _app.MainWindow; } catch (System.Exception) { /* окна ещё нет */ }
        return McpInstallConfirmDialog.ConfirmOnUiAsync(plan, owner, _app.Dispatcher, ct);
    }
}
