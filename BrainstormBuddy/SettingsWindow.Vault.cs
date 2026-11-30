using BrainstormBuddy.Controls;

namespace BrainstormBuddy;

/// <summary>
/// BB-086: привязка панели «Сейф паролей» к экземпляру SecretVault приложения.
/// Вся логика списка/CRUD живёт в Controls/VaultSettingsPanel — здесь только
/// точка входа: передай панель, она сама подпишется и обновится.
/// </summary>
public partial class SettingsWindow
{
    /// <summary>Вызывается интегратором после создания вкладки «Сейф».</summary>
    private void InitVaultPanel(VaultSettingsPanel panel)
    {
        panel.Vault = App.Current.Vault;
        panel.RefreshEntries();
    }
}
