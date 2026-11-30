using System.Diagnostics;
using System.Text;
using System.Windows.Automation;

namespace BrainstormBuddy;

/// <summary>
/// Чтение текста окна через UI Automation: точнее и быстрее OCR для
/// приложений с доступным деревом контролов. Любой сбой (окно умерло,
/// элемент недоступен, UIA не отвечает) — null, вызывающий код уходит
/// в OCR-путь.
/// </summary>
public static class UiaWindowText
{
    /// <summary>
    /// Текст окна по подстроке заголовка/имени процесса либо «hwnd:&lt;dec&gt;».
    /// Пустой target — null: целый экран читается только OCR.
    /// </summary>
    public static string? TryReadWindowText(string? target, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(target) || maxChars <= 0) return null;
        try
        {
            var el = FindWindow(target.Trim());
            if (el == null) return null;

            var sb = new StringBuilder(Math.Min(maxChars, 8192));
            Append(sb, el.Current.Name, maxChars); // заголовок — полезный контекст
            // Document/TextPattern покрывает всё содержимое одним запросом;
            // его нет у hwnd-контролов и «немых» приложений — тогда обход.
            if (!(el.TryGetCurrentPattern(TextPattern.Pattern, out var pat)
                && pat is TextPattern tp
                && Append(sb, tp.DocumentRange.GetText(-1), maxChars)))
            {
                CollectText(el, sb, maxChars);
            }
            return sb.Length == 0 ? null : sb.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static AutomationElement? FindWindow(string target)
    {
        if (target.StartsWith("hwnd:", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(target["hwnd:".Length..], out var hwnd))
        {
            return AutomationElement.FromHandle(new IntPtr(hwnd));
        }
        var windows = AutomationElement.RootElement.FindAll(
            TreeScope.Children, Condition.TrueCondition);
        foreach (AutomationElement w in windows)
        {
            var name = w.Current.Name ?? "";
            if (name.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0)
                return w;
            try
            {
                var proc = Process.GetProcessById(w.Current.ProcessId);
                if (proc.ProcessName.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0)
                    return w;
            }
            catch { /* процесс умер либо недоступен */ }
        }
        return null;
    }

    private static void CollectText(AutomationElement el, StringBuilder sb, int maxChars, int depth = 0)
    {
        if (sb.Length >= maxChars || depth > 8) return;
        AutomationElementCollection children;
        try { children = el.FindAll(TreeScope.Children, Condition.TrueCondition); }
        catch { return; }
        foreach (AutomationElement child in children)
        {
            if (sb.Length >= maxChars) break;
            try
            {
                var type = child.Current.ControlType;
                if (type == ControlType.Document || type == ControlType.Edit)
                {
                    string? text = null;
                    if (child.TryGetCurrentPattern(TextPattern.Pattern, out var p)
                        && p is TextPattern tp)
                        text = tp.DocumentRange.GetText(-1);
                    else if (child.TryGetCurrentPattern(ValuePattern.Pattern, out p)
                        && p is ValuePattern vp)
                        text = vp.Current.Value;
                    // Текст забран целиком — вглубь этого поддерева не лезем.
                    if (Append(sb, text, maxChars)) continue;
                }
                else if (type == ControlType.Text || type == ControlType.ListItem
                    || type == ControlType.TreeItem || type == ControlType.Hyperlink)
                {
                    if (Append(sb, child.Current.Name, maxChars)) continue;
                }
                CollectText(child, sb, maxChars, depth + 1);
            }
            catch { /* элемент испарился — идём к следующему */ }
        }
    }

    private static bool Append(StringBuilder sb, string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (sb.Length > 0) sb.Append('\n');
        var room = maxChars - sb.Length;
        if (room <= 0) return true;
        sb.Append(text.Length > room ? text[..room] : text);
        return true;
    }
}
