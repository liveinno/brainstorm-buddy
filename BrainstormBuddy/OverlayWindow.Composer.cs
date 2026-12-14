using System.Windows;
using System.Windows.Input;
using BrainstormBuddy.Ai;

namespace BrainstormBuddy;

public partial class OverlayWindow
{
    private string[]? _recalled;
    private int _recallIndex;
    private string _recallDraft = "";

    private void ResetComposerRecall() { _recalled = null; _recallIndex = -1; _recallDraft = ""; }

    private bool TryRecallComposer(Key key)
    {
        if (key is not (Key.Up or Key.Down) || ChatInputBox.SelectionLength != 0) return false;
        if (_recalled != null && ChatInputBox.Text != _recalled[_recallIndex]) ResetComposerRecall();
        if (_recalled == null)
        {
            if (key != Key.Up || ChatInputBox.GetLineIndexFromCharacterIndex(ChatInputBox.CaretIndex) > 0) return false;
            _recalled = History.AsEnumerable().Reverse().Where(p => !p.HasSeparateQuestion).Select(p => p.Question)
                .Where(q => q.StartsWith("[secret] ", StringComparison.Ordinal) && q.Length > 9)
                .Select(q => q[9..]).Take(128).ToArray();
            if (_recalled.Length == 0) { ResetComposerRecall(); return false; }
            _recallDraft = ChatInputBox.Text; _recallIndex = -1;
        }
        _recallIndex = key == Key.Up ? Math.Min(_recallIndex + 1, _recalled.Length - 1) : _recallIndex - 1;
        if (_recallIndex < 0) { ChatInputBox.Text = _recallDraft; ResetComposerRecall(); }
        else ChatInputBox.Text = _recalled[_recallIndex];
        ChatInputBox.CaretIndex = ChatInputBox.Text.Length;
        return true;
    }

    internal FocusedChatExchange? FocusedExchange()
    {
        if (!Dispatcher.CheckAccess()) return Dispatcher.Invoke(FocusedExchange);
        var focused = History.FirstOrDefault(p => p.IsFocused);
        return focused == null ? null : new FocusedChatExchange(focused.Question, focused.FullAnswer);
    }

    private void OnChatToolsLoaded(object sender, RoutedEventArgs e) => RefreshChatTools();
    private void OnChatToolsClick(object sender, RoutedEventArgs e)
    {
        var app = App.Current;
        app.Config.Ui.ChatToolsEnabled = !app.Config.Ui.ChatToolsEnabled;
        app.SaveConfigSafe(); RefreshChatTools();
        FlashStatus(app.Config.Ui.ChatToolsEnabled
            ? UiText.Tr("Инструменты включены", "Chat tools are on")
            : UiText.Tr("Только текст. Чтобы Buddy выполнял действия, включите ключ на нижней панели.",
                "Text only. To let Buddy take actions, turn on the wrench in the bottom bar."));
    }
    private void RefreshChatTools()
    {
        var on = App.Current.Config.Ui.ChatToolsEnabled;
        // Единое правило нижних toggle: вкл — зелёный, выкл — оранжевый с перечёркиванием.
        ChatToolsButton.SetResourceReference(ForegroundProperty, on ? "SuccessBrush" : "WarnBrush");
        if (ChatToolsButton.Template?.FindName("Strike", ChatToolsButton) is FrameworkElement strike)
            strike.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        ChatToolsButton.ToolTip = on ? UiText.Tr("Инструменты главного чата включены. Нажмите, чтобы отвечать без инструментов.", "Main chat tools are on. Click for text-only answers.") : UiText.Tr("Инструменты главного чата выключены. Нажмите, чтобы включить.", "Main chat tools are off. Click to enable.");
    }
}
