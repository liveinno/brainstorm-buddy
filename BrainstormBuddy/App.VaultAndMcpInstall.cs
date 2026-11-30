using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using BrainstormBuddy.Core.Import;
using BrainstormBuddy.Core.Mcp;
using BrainstormBuddy.Core.Mcp.Catalog;
using BrainstormBuddy.Core.Mcp.Outgoing;
using BrainstormBuddy.Core.Security;
using BrainstormBuddy.Memory;

namespace BrainstormBuddy;

/// <summary>
/// Интеграция BB-085 (Universal Import Wizard), BB-086 (Blind SecretVault)
/// и BB-087 (Agent MCP Server Auto-Install) на уровне App.
/// </summary>
public partial class App
{
    private SecretVault? _vault;
    private McpServerCatalogService? _mcpServerCatalog;
    private McpServerInstaller? _mcpServerInstaller;

    /// <summary>Сейф паролей (BB-086): DPAPI CurrentUser в &lt;DataDir&gt;\vault\secrets.json.</summary>
    public SecretVault Vault => _vault ??= new SecretVault(() => AppDataDir);

    /// <summary>Курируемый + онлайн каталог MCP-серверов (BB-087).</summary>
    public McpServerCatalogService McpServerCatalog
        => _mcpServerCatalog ??= new McpServerCatalogService(logger: Logger);

    /// <summary>Установщик/менеджер MCP-серверов (BB-087) поверх Config.Mcp.OutgoingServers + DPAPI.</summary>
    public McpServerInstaller McpServerInstaller => EnsureMcpAutoInstallInfra();

    /// <summary>Уведомление для открытых окон (SettingsWindow) о живом изменении списка MCP-серверов.</summary>
    public event EventHandler<McpServersChangedEventArgs>? McpServersChanged;

    /// <summary>
    /// Ленивая потокобезопасная инициализация установщика MCP-серверов (BB-087).
    /// Подключает McpOutgoing как живой транспорт (reconnect/tools/list без рестарта),
    /// McpPermissions для bearer-секретов и отдельный DpapiMcpSecretStore для env-переменных.
    /// </summary>
    internal McpServerInstaller EnsureMcpAutoInstallInfra()
    {
        if (_mcpServerInstaller != null) return _mcpServerInstaller;

        var sharedSecrets = McpPermissions is { } perms
            ? (IMcpSecretStore)new McpPermissionSecretStoreAdapter(perms)
            : null;

        var installer = new McpServerInstaller(
            getConfig: () => Config,
            saveConfig: SaveConfigSafe,
            transport: new DeferredMcpTransport(this),
            sharedSecrets: sharedSecrets,
            disconnect: srv => McpOutgoing?.DisconnectAsync(srv) ?? Task.CompletedTask,
            statusProvider: srv => McpOutgoing?.GetStatus(srv)
                ?? new McpServerState(McpServerConnectionStatus.Disconnected, null, 0, null),
            dataDir: AppDataDir,
            logger: Logger);

        installer.McpServersChanged += (_, args) =>
        {
            try { McpServersChanged?.Invoke(this, args); }
            catch (Exception ex) { Logger?.Warn($"McpServersChanged handler failed: {ex.Message}", "Mcp"); }
        };
        _mcpServerInstaller = installer;

        // Прогружаем сохранённые DPAPI env-секреты в текущий процесс (дочерние stdio MCP их унаследуют).
        _ = Task.Run(async () =>
        {
            try { await installer.ApplyAllEnvironmentSecretsAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { Logger?.Warn($"MCP env secrets restore failed: {ex.Message}", "Mcp"); }
        });

        return installer;
    }

    /// <summary>Открыть Мастер универсального импорта диалогов (BB-085).</summary>
    public void OpenImportWizard(Window? owner = null)
    {
        try
        {
            var store = _memoryStore;
            if (store == null)
            {
                MessageBox.Show("Импорт диалогов недоступен: память не инициализирована.",
                    "BrainstormBuddy", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var svc = new UniversalImportService(store, AppDataDir, ApiClient);
            var w = new ImportWizardWindow(
                svc,
                EnsureBrowserClient(),
                () => store?.ListProjects() ?? (IReadOnlyList<MemoryProject>)Array.Empty<MemoryProject>());
            if (owner != null && owner.IsLoaded) w.Owner = owner;
            w.ShowDialog();
            _ = RefreshOverlaySpaceStateAsync();
        }
        catch (Exception ex)
        {
            Logger?.Error("OpenImportWizard failed", ex, "UI");
            MessageBox.Show($"Не удалось открыть мастер импорта: {ex.Message}",
                "BrainstormBuddy", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

}
