using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace BrainstormBuddy.Controls;

/// <summary>
/// Клик по текстовой части editable ComboBox (PART_EditableTextBox) открывает
/// выпадающий список: TextBox обрабатывает нажатие для курсора, поэтому до
/// ToggleButton в шаблоне оно не доходит (BB-082). Ввод руками не ломается —
/// событие НЕ помечается handled, каретка/выделение работают как прежде.
/// </summary>
public static class ComboBoxAssist
{
    public static readonly DependencyProperty OpenOnTextClickProperty =
        DependencyProperty.RegisterAttached(
            "OpenOnTextClick", typeof(bool), typeof(ComboBoxAssist),
            new PropertyMetadata(false, OnOpenOnTextClickChanged));

    public static bool GetOpenOnTextClick(DependencyObject d) => (bool)d.GetValue(OpenOnTextClickProperty);
    public static void SetOpenOnTextClick(DependencyObject d, bool value) => d.SetValue(OpenOnTextClickProperty, value);

    private static void OnOpenOnTextClickChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not System.Windows.Controls.TextBox tb) return;
        if ((bool)e.NewValue) tb.PreviewMouseLeftButtonDown += OnTextClick;
        else tb.PreviewMouseLeftButtonDown -= OnTextClick;
    }

    private static void OnTextClick(object sender, MouseButtonEventArgs e)
    {
        // Тоглим только закрытый список: клик по тексту при открытом popup
        // оставляем для установки каретки (нативный комбо закрывает по клику —
        // у нас важнее, чтобы поле продолжало принимать ручной ввод).
        if (sender is not FrameworkElement { TemplatedParent: System.Windows.Controls.ComboBox cb }
            || cb.IsDropDownOpen)
            return;
        // Открываем ПОСЛЕ завершения нажатия: иначе нативный ComboBox на
        // MouseUp тоглит IsDropDownOpen обратно и список мгновенно закрывается.
        _ = cb.Dispatcher.BeginInvoke(
            new System.Action(() =>
            {
                if (cb.IsEditable && !cb.IsDropDownOpen)
                    cb.IsDropDownOpen = true;
            }),
            System.Windows.Threading.DispatcherPriority.Input);
    }
}
