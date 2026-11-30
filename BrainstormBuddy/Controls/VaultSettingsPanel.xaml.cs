using System.Windows;
using System.Windows.Controls;
using BrainstormBuddy.Core.Security;

namespace BrainstormBuddy.Controls;

/// <summary>
/// Панель «Сейф паролей» (BB-086): список записей с метаданными БЕЗ секретов.
/// Self-contained: добавление/редактирование (VaultEntryDialog), удаление,
/// обновление. Секрет никогда не показывается в списке и не уходит в LLM.
/// </summary>
public partial class VaultSettingsPanel : System.Windows.Controls.UserControl
{
    private SecretVault? _vault;

    public VaultSettingsPanel()
    {
        InitializeComponent();
        VaultHintText.Text = UiText.Tr(
            "Логины и пароли сайтов — Buddy подставляет их сам (vault_autofill) и показывает только на странице нужного домена. Секреты шифруются Windows DPAPI и никогда не попадают в ответы модели.",
            "Site logins — Buddy fills them itself (vault_autofill) only on the matching domain. Secrets are encrypted with Windows DPAPI and never reach the model.");
        VaultAddBtn.Content = UiText.Tr("Добавить", "Add");
        VaultEditBtn.Content = UiText.Tr("Изменить", "Edit");
        VaultDeleteBtn.Content = UiText.Tr("Удалить", "Delete");
        VaultAddBtn.Click += OnVaultAdd;
        IsVisibleChanged += (_, _) => { if (IsVisible) RefreshEntries(); };
        Loaded += (_, _) => RefreshEntries();
    }

    /// <summary>Подключённый экземпляр сейфа — задаётся вызывающим (SettingsWindow).</summary>
    public SecretVault? Vault
    {
        get => _vault;
        set { _vault = value; RefreshEntries(); }
    }

    /// <summary>Перечитать список метаданных.</summary>
    public void RefreshEntries()
    {
        if (VaultListView == null) return;
        try
        {
            var items = (_vault?.ListMeta() ?? new List<VaultEntryMeta>(0))
                .Select(m => new VaultRow(m))
                .ToList();
            VaultListView.ItemsSource = items;
            VaultEditBtn.IsEnabled = VaultDeleteBtn.IsEnabled = items.Count > 0;
        }
        catch (Exception ex)
        {
            App.Current.Logger?.Info($"VaultSettingsPanel refresh failed: {ex.Message}", "UI");
        }
    }

    private VaultEntryMeta? Selected => (VaultListView.SelectedItem as VaultRow)?.Meta;

    private void OnVaultAdd(object sender, RoutedEventArgs e)
    {
        if (_vault == null) { Warn("Сейф недоступен.", "Vault is unavailable."); return; }
        var dlg = new VaultEntryDialog { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true || dlg.Result == null) return;
        if (!TrySave(dlg.Result, isNew: true)) return;
        RefreshEntries();
    }

    private void OnVaultEdit(object sender, RoutedEventArgs e)
    {
        var sel = Selected;
        if (sel == null) { Warn("Выберите запись.", "Select an entry first."); return; }
        if (_vault == null) { Warn("Сейф недоступен.", "Vault is unavailable."); return; }
        var dlg = new VaultEntryDialog(sel, keepSecretHint: true)
        {
            Owner = Window.GetWindow(this),
            // Редактирование по текущему alias; новый alias (переименование)
            // сохраняем как новую запись и старую удаляем после успеха.
        };
        if (dlg.ShowDialog() != true || dlg.Result == null) return;
        var oldAlias = sel.Alias;
        if (!TrySave(dlg.Result, isNew: false)) return;
        if (!string.Equals(dlg.Result.Alias, oldAlias, StringComparison.OrdinalIgnoreCase))
            _vault.Delete(oldAlias);
        RefreshEntries();
    }

    private void OnVaultDelete(object sender, RoutedEventArgs e)
    {
        var sel = Selected;
        if (sel == null) { Warn("Выберите запись.", "Select an entry first."); return; }
        if (_vault == null) { Warn("Сейф недоступен.", "Vault is unavailable."); return; }
        var q = UiText.Tr(
            $"Удалить запись \"{sel.Alias}\" ({sel.Domain})? Секрет будет стёрт безвозвратно.",
            $"Delete entry \"{sel.Alias}\" ({sel.Domain})? The secret will be erased permanently.");
        if (AppMessageBox.Show(Window.GetWindow(this), q,
                UiText.Tr("Сейф паролей", "Password vault"),
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        try { _vault.Delete(sel.Alias); }
        catch (Exception ex) { Warn($"Ошибка: {ex.Message}", $"Error: {ex.Message}"); return; }
        RefreshEntries();
    }

    private bool TrySave(VaultEntryDialog.VaultEntryDraft draft, bool isNew)
    {
        if (_vault == null) return false;
        if (isNew == false && draft.Secret == null)
        {
            // Редактирование без смены секрета: обновляем только метаданные —
            // секрет берём из текущего блога через внутреннее API.
            try
            {
                var secret = _vault.TryGetSecretForInternalHost(draft.Alias)
                             ?? _vault.TryGetSecretForInternalHost(draft.OriginalAlias ?? draft.Alias);
                if (secret == null)
                {
                    Warn("Не удалось прочитать текущий секрет (DPAPI). Введите пароль заново.",
                         "Failed to read the current secret (DPAPI). Re-enter the password.");
                    return false;
                }
                _vault.AddOrUpdate(draft.OriginalAlias ?? draft.Alias, draft.Domain,
                    draft.Login, secret, draft.Label, draft.Kind, draft.Notes);
                if (!string.Equals(draft.Alias, draft.OriginalAlias ?? draft.Alias,
                        StringComparison.OrdinalIgnoreCase))
                    _vault.AddOrUpdate(draft.Alias, draft.Domain, draft.Login, secret,
                        draft.Label, draft.Kind, draft.Notes);
                return true;
            }
            catch (Exception ex) { Warn($"Ошибка: {ex.Message}", $"Error: {ex.Message}"); return false; }
        }
        try
        {
            _vault.AddOrUpdate(draft.Alias, draft.Domain, draft.Login, draft.Secret ?? "",
                draft.Label, draft.Kind, draft.Notes);
            return true;
        }
        catch (Exception ex) { Warn($"Ошибка: {ex.Message}", $"Error: {ex.Message}"); return false; }
    }

    private void Warn(string ru, string en)
        => AppMessageBox.Show(Window.GetWindow(this), UiText.Tr(ru, en),
            UiText.Tr("Сейф паролей", "Password vault"),
            MessageBoxButton.OK, MessageBoxImage.Warning);

    /// <summary>Строка списка — ТОЛЬКО метаданные, секрета нет физически.</summary>
    private sealed record VaultRow(VaultEntryMeta Meta)
    {
        public string Alias => Meta.Alias;
        public string Domain => Meta.Domain;
        public string Login => Meta.Login ?? "—";
        public string LabelOrKind => !string.IsNullOrWhiteSpace(Meta.Label)
            ? Meta.Label! : Meta.Kind;
        public override string ToString() => $"{Alias} · {Domain} · {Login}";
    }
}
