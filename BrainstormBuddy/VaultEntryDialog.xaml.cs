using System.Windows;
using System.Windows.Controls;
using BrainstormBuddy.Core.Security;

namespace BrainstormBuddy;

/// <summary>
/// Диалог записи сейфа (BB-086): alias/domain/login/secret(PasswordBox)/label/kind/notes.
/// Секрет покидает диалог только через Result.Secret при явном вводе — в списке
/// и в LLM он не фигурирует.
/// </summary>
public partial class VaultEntryDialog : Window
{
    /// <summary>
    /// Черновик записи. Secret == null при редактировании без смены пароля
    /// (поле оставлено пустым — владелец не трогал блоб).
    /// </summary>
    public sealed record VaultEntryDraft(
        string Alias, string? OriginalAlias, string Domain, string? Login,
        string? Secret, string? Label, string Kind, string? Notes);

    public VaultEntryDraft? Result { get; private set; }

    private readonly string? _originalAlias;

    public VaultEntryDialog()
    {
        InitializeComponent();
        InitTexts(isEdit: false);
        KindBox.SelectedIndex = 0;
        AliasBox.Focus();
    }

    public VaultEntryDialog(BrainstormBuddy.Core.Security.VaultEntryMeta meta,
                            bool keepSecretHint) : this()
    {
        _originalAlias = meta.Alias;
        Title = UiText.Tr("Запись сейфа — изменить", "Vault entry — edit");
        InitTexts(isEdit: true, keepSecret: keepSecretHint);
        AliasBox.Text = meta.Alias;
        DomainBox.Text = meta.Domain;
        LoginBox.Text = meta.Login ?? "";
        LabelBox.Text = meta.Label ?? "";
        NotesBox.Text = meta.Notes ?? "";
        SelectKind(meta.Kind);
    }

    private void InitTexts(bool isEdit, bool keepSecret = false)
    {
        Title = isEdit
            ? UiText.Tr("Запись сейфа — изменить", "Vault entry — edit")
            : UiText.Tr("Запись сейфа — добавить", "Vault entry — add");
        AliasLabel.Text = UiText.Tr("Алиас:", "Alias:");
        DomainLabel.Text = UiText.Tr("Домен:", "Domain:");
        LoginLabel.Text = UiText.Tr("Логин:", "Login:");
        SecretLabel.Text = keepSecret
            ? UiText.Tr("Секрет (пусто — не менять):", "Secret (empty — keep):")
            : UiText.Tr("Секрет:", "Secret:");
        LabelLabel.Text = UiText.Tr("Метка:", "Label:");
        KindLabel.Text = UiText.Tr("Тип:", "Kind:");
        NotesLabel.Text = UiText.Tr("Заметки:", "Notes:");
        OkBtn.Content = UiText.Tr("Сохранить", "Save");
        CancelBtn.Content = UiText.Tr("Отмена", "Cancel");
    }

    private void SelectKind(string kind)
    {
        for (var i = 0; i < KindBox.Items.Count; i++)
            if (KindBox.Items[i] is ComboBoxItem ci &&
                string.Equals(ci.Tag?.ToString(), kind, StringComparison.OrdinalIgnoreCase))
            { KindBox.SelectedIndex = i; return; }
        KindBox.SelectedIndex = 0;
    }

    private void Fail(string ru, string en)
    {
        ErrorText.Text = UiText.Tr(ru, en);
        ErrorText.Visibility = Visibility.Visible;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        var alias = (AliasBox.Text ?? "").Trim().ToLowerInvariant();
        var domain = (DomainBox.Text ?? "").Trim();
        var secret = SecretBox.Password; // читается один раз при подтверждении
        if (!SecretVault.IsValidAlias(alias))
        {
            Fail("Алиас: строчные буквы/цифры/._-, без пробелов.",
                 "Alias: lowercase letters/digits/._-, no spaces.");
            return;
        }
        if (!SecretVault.TryNormalizeDomain(domain, out _, out _, out _))
        {
            Fail("Домен: example.com, https://example.com или поддомен — без путей/портов.",
                 "Domain: example.com, https://example.com or a subdomain — no paths/ports.");
            return;
        }
        if (_originalAlias == null && string.IsNullOrEmpty(secret))
        {
            Fail("Секрет обязателен для новой записи.",
                 "Secret is required for a new entry.");
            return;
        }
        var kind = KindBox.SelectedItem is ComboBoxItem ci
            ? ci.Tag?.ToString() ?? "password" : "password";
        Result = new VaultEntryDraft(
            alias, _originalAlias, domain,
            string.IsNullOrWhiteSpace(LoginBox.Text) ? null : LoginBox.Text.Trim(),
            string.IsNullOrEmpty(secret) ? null : secret,
            string.IsNullOrWhiteSpace(LabelBox.Text) ? null : LabelBox.Text.Trim(),
            kind,
            string.IsNullOrWhiteSpace(NotesBox.Text) ? null : NotesBox.Text.Trim());
        DialogResult = true;
        Close();
    }
}
