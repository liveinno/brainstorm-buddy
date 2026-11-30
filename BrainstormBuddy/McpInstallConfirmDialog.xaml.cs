using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using BrainstormBuddy.Core.Mcp.Catalog;

namespace BrainstormBuddy;

/// <summary>
/// Карточка подтверждения установки MCP-сервера (BB-087): источник, точная
/// команда/URL, уровень доверия и PasswordBox на каждый env-секрет — значения
/// вводит только пользователь, модель их не видит. «Установить и подключить»
/// недоступна, пока не заполнены обязательные секреты и имя.
/// </summary>
public partial class McpInstallConfirmDialog : Window
{
    private readonly McpInstallPlan _plan;
    private readonly Dictionary<string, PasswordBox> _secretBoxes = new(StringComparer.Ordinal);
    private McpInstallConfirmation? _confirmation;

    /// <param name="plan">План установки (DisplayCommand, RequiredSecrets, Trust по умолчанию).</param>
    public McpInstallConfirmDialog(McpInstallPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        _plan = plan;
        InitializeComponent();

        TitleText.Text = T("L_McpI_Title", "Установить MCP-сервер");
        Title = TitleText.Text;
        InstallBtn.Content = T("L_McpI_Install", "Установить и подключить");
        CancelBtn.Content = T("L_McpO_Cancel", "Отмена");

        NameBox.Text = plan.Name;
        DescriptionText.Text = plan.Description;
        DescriptionText.Visibility = plan.Description.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SourceText.Text = T("L_McpI_Source", "Источник: ") + (plan.SourceUrl ?? plan.PackageOrUrl);
        CommandLabel.Text = T("L_McpI_Command", "Команда запуска");

        // Уровень доверия по умолчанию из плана.
        var trust = plan.Trust;
        foreach (ComboBoxItem item in TrustCombo.Items)
        {
            if (string.Equals(item.Tag as string, trust, StringComparison.OrdinalIgnoreCase))
            {
                TrustCombo.SelectedItem = item;
                break;
            }
        }
        if (TrustCombo.SelectedItem == null) TrustCombo.SelectedIndex = TrustCombo.Items.Count - 1;

        BuildSecretRows(plan.RequiredSecrets);
        EnabledCheck.IsChecked = plan.Enabled;
        UpdateInstallState();
    }

    /// <summary>Показать модально и вернуть ответ; null — пользователь отменил/закрыл.</summary>
    public McpInstallConfirmation? ShowDialogConfirmation()
    {
        var ok = ShowDialog();
        return ok == true ? _confirmation : null;
    }

    /// <summary>
    /// Host-шов для <see cref="BrainstormBuddy.Tools.Host.IMcpInstallHost"/>:
    /// открывает карточку на UI-потоке. owner — активное окно (может быть null).
    /// </summary>
    public static Task<McpInstallConfirmation?> ConfirmOnUiAsync(
        McpInstallPlan plan, Window? owner, Dispatcher dispatcher, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(dispatcher);
        return dispatcher.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested) return null;
            var dlg = new McpInstallConfirmDialog(plan);
            var ownerWindow = owner ?? System.Windows.Application.Current?.Windows
                .OfType<Window>()
                .FirstOrDefault(w => w.IsActive)
                ?? System.Windows.Application.Current?.MainWindow;
            if (ownerWindow != null && ownerWindow != dlg)
            {
                try { dlg.Owner = ownerWindow; }
                catch (InvalidOperationException) { /* owner закрыт — центр экрана */ }
            }
            return dlg.ShowDialogConfirmation();
        }).Task;
    }

    // ── секреты ──────────────────────────────────────────────────────────

    private void BuildSecretRows(IReadOnlyList<McpEnvSecretSpec> secrets)
    {
        if (secrets.Count == 0)
        {
            SecretsPanel.Visibility = Visibility.Collapsed;
            return;
        }
        var header = new TextBlock
        {
            Text = T("L_McpI_SecretsHeader", "Секреты (env-переменные)"),
            Margin = new Thickness(0, 0, 0, 8),
        };
        header.SetResourceReference(TextBlock.StyleProperty, "LabelText");
        header.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        SecretsPanel.Children.Add(header);

        foreach (var spec in secrets)
        {
            var label = new TextBlock
            {
                Text = spec.Key + (spec.Required
                    ? ""
                    : " " + T("L_McpI_Optional", "(необязательно)")),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 4),
            };
            label.SetResourceReference(TextBlock.StyleProperty, "LabelText");
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            SecretsPanel.Children.Add(label);

            if (spec.Description.Length > 0)
            {
                var desc = new TextBlock
                {
                    Text = spec.Description,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 4),
                };
                desc.SetResourceReference(TextBlock.StyleProperty, "HelperText");
                desc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                SecretsPanel.Children.Add(desc);
            }

            var box = new PasswordBox
            {
                Height = 36,
                Margin = new Thickness(0, 0, 0, 2),
            };
            box.SetValue(AutomationProperties.AutomationIdProperty, "McpInstallSecret_" + spec.Key);
            box.PasswordChanged += OnFieldChanged;
            SecretsPanel.Children.Add(box);
            _secretBoxes[spec.Key] = box;

            var hint = new TextBlock
            {
                Text = T("L_McpI_SecretHint",
                    "Сохраняется в зашифрованный сейф DPAPI, модель не видит ключ"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10),
            };
            hint.SetResourceReference(TextBlock.StyleProperty, "HelperText");
            hint.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            SecretsPanel.Children.Add(hint);
        }
    }

    private void UpdateInstallState()
    {
        var missing = _plan.RequiredSecrets
            .Where(s => s.Required
                && _secretBoxes.TryGetValue(s.Key, out var b)
                && string.IsNullOrEmpty(b.Password))
            .Select(s => s.Key)
            .ToList();
        var nameMissing = string.IsNullOrWhiteSpace(NameBox.Text);
        InstallBtn.IsEnabled = missing.Count == 0 && !nameMissing;
        if (nameMissing)
            SetStatus(T("L_McpO_NoName", "Введите имя сервера"), isError: true);
        else if (missing.Count > 0)
            SetStatus(T("L_McpI_MissingSecrets", "Заполните обязательные секреты: ")
                      + string.Join(", ", missing), isError: true);
        else
            SetStatus("", isError: false);
    }

    private void SetStatus(string text, bool isError)
    {
        StatusText.Text = text;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty,
            isError ? "ErrorBrush" : "TextMutedBrush");
    }

    private void OnFieldChanged(object sender, RoutedEventArgs e) => UpdateInstallState();

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        _confirmation = null;
        DialogResult = false;
    }

    private void OnInstall(object sender, RoutedEventArgs e)
    {
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var spec in _plan.RequiredSecrets)
        {
            if (_secretBoxes.TryGetValue(spec.Key, out var box) && !string.IsNullOrEmpty(box.Password))
                secrets[spec.Key] = box.Password;
        }
        var trust = (TrustCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? _plan.Trust;
        _confirmation = new McpInstallConfirmation(
            Confirmed: true,
            Trust: trust,
            SecretValues: secrets,
            Name: NameBox.Text.Trim(),
            Enabled: EnabledCheck.IsChecked == true);
        DialogResult = true;
    }

    private static string T(string key, string fallback) =>
        System.Windows.Application.Current.TryFindResource(key) as string ?? fallback;
}
