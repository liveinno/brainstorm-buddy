using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Button = System.Windows.Controls.Button;

namespace BrainstormBuddy;

/// <summary>
/// Модальный диалог в теме Buddy. Создаётся через AppMessageBox.
/// </summary>
public partial class StyledMessageBox : Window
{
    private MessageBoxResult _result = MessageBoxResult.None;

    /// <summary>Выбранная кнопка (читается AppMessageBox.Show после ShowDialog).</summary>
    internal MessageBoxResult Result => _result;

    private StyledMessageBox(string text, string caption)
    {
        InitializeComponent();
        Title = caption;
        MessageText.Text = text;
    }

    internal StyledMessageBox(string text, string caption, MessageBoxButton buttons, MessageBoxImage icon)
        : this(text, caption)
    {
        ApplyIcon(icon);
        BuildButtons(buttons);

        // Результат закрытия крестиком без нажатия кнопок: как у MessageBox —
        // OK-диалог → OK, всё остальное → Cancel.
        _result = buttons == MessageBoxButton.OK ? MessageBoxResult.OK : MessageBoxResult.Cancel;
    }

    internal StyledMessageBox(string text, string caption, string acceptText, string automationId, string automationPrefix)
        : this(text, caption)
    {
        WindowStyle = WindowStyle.None;
        DialogFrame.BorderThickness = new Thickness(1);
        ConfirmHeader.Visibility = Visibility.Visible;
        AutomationProperties.SetAutomationId(this, automationId);
        AutomationProperties.SetAutomationId(MessageText, automationPrefix + "Message");
        AutomationProperties.SetAutomationId(CloseButton, automationPrefix + "Close");

        _result = MessageBoxResult.Cancel;
        var cancel = AddButton(App.TT("L_Msg_Cancel", "Cancel"), MessageBoxResult.Cancel, isDefault: true, isCancel: true);
        var accept = AddButton(acceptText, MessageBoxResult.Yes, isPrimary: true);
        AutomationProperties.SetAutomationId(cancel, automationPrefix + "Cancel");
        AutomationProperties.SetAutomationId(accept, automationPrefix + "Accept");
        FocusManager.SetFocusedElement(this, cancel);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e) => DragMove();

    private void ApplyIcon(MessageBoxImage icon)
    {
        // Алиасы enum (Hand==Error, Exclamation==Warning, Asterisk==Information)
        // сводятся к каноническим именам — поэтому или-слияние по константам.
        var (glyph, brushKey) = icon switch
        {
            MessageBoxImage.Error => ("✕", "ErrorBrush"),
            MessageBoxImage.Warning => ("⚠", "WarnBrush"),
            MessageBoxImage.Question => ("?", "AccentBrush"),
            MessageBoxImage.Information => ("ℹ", "AccentBrush"),
            _ => (null, null)
        };
        if (glyph == null) return;
        IconGlyph.Text = glyph;
        if (brushKey != null)
            IconGlyph.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        IconGlyph.Visibility = Visibility.Visible;
    }

    private void BuildButtons(MessageBoxButton buttons)
    {
        // Порядок и результат — как у MessageBox: Yes/No[/Cancel] и OK[/Cancel].
        switch (buttons)
        {
            case MessageBoxButton.OK:
                AddButton("L_Msg_Ok", "OK", MessageBoxResult.OK, isDefault: true, isCancel: true);
                break;
            case MessageBoxButton.OKCancel:
                AddButton("L_Msg_Ok", "OK", MessageBoxResult.OK, isDefault: true);
                AddButton("L_Msg_Cancel", "Cancel", MessageBoxResult.Cancel, isCancel: true);
                break;
            case MessageBoxButton.YesNo:
                AddButton("L_Msg_Yes", "Yes", MessageBoxResult.Yes, isDefault: true);
                AddButton("L_Msg_No", "No", MessageBoxResult.No);
                break;
            default: // YesNoCancel
                AddButton("L_Msg_Yes", "Yes", MessageBoxResult.Yes, isDefault: true);
                AddButton("L_Msg_No", "No", MessageBoxResult.No);
                AddButton("L_Msg_Cancel", "Cancel", MessageBoxResult.Cancel, isCancel: true);
                break;
        }
    }

    private void AddButton(string resourceKey, string fallback, MessageBoxResult result,
                           bool isDefault = false, bool isCancel = false)
        => AddButton(System.Windows.Application.Current?.TryFindResource(resourceKey) as string ?? fallback,
            result, isDefault, isCancel, isPrimary: isDefault);

    private Button AddButton(string label, MessageBoxResult result,
                             bool isDefault = false, bool isCancel = false, bool isPrimary = false)
    {
        var btn = new Button
        {
            Content = label,
            MinWidth = 76,
            IsDefault = isDefault,
            IsCancel = isCancel,
            Margin = new Thickness(ButtonsPanel.Children.Count > 0 ? 8 : 0, 0, 0, 0)
        };
        if (isPrimary && TryFindResource("PrimaryActionButton") is Style style)
            btn.Style = style;
        btn.Click += (_, _) =>
        {
            _result = result;
            DialogResult = true;
        };
        ButtonsPanel.Children.Add(btn);
        return btn;
    }
}

/// <summary>
/// Статический API по образцу <see cref="System.Windows.MessageBox"/>:
/// диалог в теме приложения вместо системного окна (бэклог №59).
/// </summary>
public static class AppMessageBox
{
    /// <summary>Показать модальный диалог с текстом, заголовком, набором кнопок и иконкой.</summary>
    public static MessageBoxResult Show(Window? owner, string text, string caption,
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage icon = MessageBoxImage.None)
        => ShowOwned(new StyledMessageBox(text, caption, buttons, icon), owner);

    internal static bool Confirm(Window owner, string text, string caption, string acceptText,
        string automationId, string automationPrefix)
        => ShowOwned(new StyledMessageBox(text, caption, acceptText, automationId, automationPrefix), owner) == MessageBoxResult.Yes;

    private static MessageBoxResult ShowOwned(StyledMessageBox dlg, Window? owner)
    {
        // Owner можно задать только на окно с живым hwnd. IsLoaded НЕ эквивалентен:
        // 17.10 14:23 Application Error — пикер закрылся, IsLoaded ещё true, hwnd
        // уже сгорел → InvalidOperationException убила процесс. Проверяем Handle
        // (это же проверяет сам WPF перед приёмом владельца).
        var shownOwner = owner != null && owner.IsLoaded
            && new System.Windows.Interop.WindowInteropHelper(owner).Handle != IntPtr.Zero
            ? owner : null;
        if (shownOwner != null)
        {
            dlg.Owner = shownOwner;
            // Диалог над Topmost-владельцем (оверлей встречи) — owned-окно и так выше
            // владельца, но без Topmost может уйти под чужие topmost-окна.
            dlg.Topmost = shownOwner.Topmost;
        }
        else
        {
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            // Без владельца, но где-то висит Topmost-оверлей — иначе диалог уйдёт под него.
            dlg.Topmost = System.Windows.Application.Current?.Windows
                .Cast<Window>().Any(w => w.IsVisible && w.Topmost) == true;
        }
        dlg.ShowDialog();
        return dlg.Result;
    }

    /// <summary>Короткая форма без владельца (окно центрируется по экрану).</summary>
    public static MessageBoxResult Show(string text, string caption,
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage icon = MessageBoxImage.None)
        => Show(null, text, caption, buttons, icon);
}
