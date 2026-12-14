using System.Windows;
using System.Windows.Input;
using WpfClipboard = System.Windows.Clipboard;
using WpfCommands = System.Windows.Input.ApplicationCommands;

namespace BrainstormBuddy;

public partial class OverlayWindow
{
    private const int MaxGoalImages = 10;
    private const int MaxGoalImageSourceBytes = 24_000_000;
    private readonly List<ChatImageTileVm> _goalImages = new();
    private int _goalEditorGeneration;
    private bool _goalPasteBusy;
    private bool _goalSubmitBusy;
    private bool _goalComposerBusy;

    private void BindGoalImagePaste()
    {
        ThreadGoalBox.CommandBindings.Add(new CommandBinding(WpfCommands.Paste, async (_, _) =>
        {
            var text = ClipboardTextOrNull();
            if (!string.IsNullOrEmpty(text)) ThreadGoalBox.SelectedText = text;
            await PasteGoalImagesAsync();
        }, (_, e) =>
        {
            try
            {
                if (!WpfClipboard.ContainsImage() && !WpfClipboard.ContainsFileDropList()
                    && !WpfClipboard.ContainsData("PNG") && !WpfClipboard.ContainsData(System.Windows.DataFormats.Dib)) return;
                e.CanExecute = !_goalPasteBusy && !_goalSubmitBusy;
                e.Handled = true;
            }
            catch (System.Runtime.InteropServices.ExternalException) { }
        }));
    }

    private void LoadGoalImageDraft()
    {
        _goalImages.Clear();
        foreach (var id in App.Current.ActiveThreadGoalImageIds)
            _goalImages.Add(App.Current.ChatImages?.GetTile(id) ?? new ChatImageTileVm
            {
                ImageId = id,
                State = ChatImageTileState.Error,
                ErrorText = App.TT("L_ImgUnavailable", "Original unavailable")
            });
        RefreshGoalImages();
    }

    private void CloseGoalEditor()
    {
        ++_goalEditorGeneration;
        _goalImages.Clear();
        _goalPasteBusy = false;
        _goalSubmitBusy = false;
        ThreadGoalBox.IsReadOnly = false;
        ThreadGoalPanel.Visibility = Visibility.Collapsed;
        SetGoalImageNotice(null);
        RefreshGoalImages();
    }

    private void RefreshGoalImages()
    {
        for (int i = 0; i < _goalImages.Count; i++) _goalImages[i].Caption = $"#{i + 1}";
        GoalImageList.ItemsSource = _goalImages.ToArray();
        GoalImageStrip.Visibility = _goalImages.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetGoalImageNotice(string? text)
    {
        GoalImageNotice.Text = text ?? "";
        GoalImageNotice.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnGoalPasteImage(object sender, RoutedEventArgs e) => await PasteGoalImagesAsync();

    private async Task PasteGoalImagesAsync()
    {
        if (_goalPasteBusy || _goalSubmitBusy || !ThreadGoalPanel.IsVisible) return;
        var flow = App.Current.ChatImages;
        var items = ChatImageCodec.GetClipboardImages();
        if (flow == null || items.Count == 0)
        {
            SetGoalImageNotice(UiText.Tr("Нет доступного изображения в буфере обмена.", "No image is available in the clipboard."));
            return;
        }
        if (items.Count > MaxGoalImages - _goalImages.Count || items.Any(x => x.bytes.Length > MaxGoalImageSourceBytes))
        {
            SetGoalImageNotice(UiText.Tr("До 10 изображений, до 24 МБ каждое.", "Up to 10 images, 24 MB each."));
            return;
        }
        int generation = _goalEditorGeneration;
        _goalPasteBusy = true;
        SetGoalImageNotice(App.TT("L_ImagePreparing", "Preparing images…"));
        bool failed = false;
        try
        {
            foreach (var (bytes, fileName) in items)
            {
                if (generation != _goalEditorGeneration) return;
                try
                {
                    var tile = await flow.PrepareTileFromBytesAsync(bytes, fileName);
                    if (generation != _goalEditorGeneration) return;
                    if (tile?.IsReady == true)
                    {
                        _goalImages.Add(tile);
                        RefreshGoalImages();
                    }
                    else failed = true;
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
                {
                    failed = true;
                }
            }
        }
        finally
        {
            if (generation == _goalEditorGeneration)
            {
                _goalPasteBusy = false;
                SetGoalImageNotice(failed ? UiText.Tr("Не удалось вставить часть изображений. Проверьте список.",
                    "Some images could not be pasted. Check the list.") : null);
            }
        }
    }

    private void OnGoalImageRemove(object sender, RoutedEventArgs e)
    {
        if (_goalSubmitBusy || sender is not FrameworkElement { Tag: ChatImageTileVm tile }) return;
        _goalImages.Remove(tile);
        RefreshGoalImages();
    }

    private async Task SubmitGoalEditorAsync(bool clear)
    {
        if (_goalSubmitBusy || _goalPasteBusy || ThreadGoalSaved is not { } save) return;
        var text = clear ? "" : ThreadGoalBox.Text.Trim();
        if (!clear && _goalImages.Count > 0 && (text.Length == 0 || _goalImages.Any(i => !i.IsReady)))
        {
            SetGoalImageNotice(UiText.Tr("Опишите цель и уберите недоступные изображения.",
                "Describe the goal and remove any unavailable images."));
            return;
        }
        var ids = clear ? Array.Empty<string>() : _goalImages.Select(i => i.ImageId).ToArray();
        var generation = _goalEditorGeneration;
        _goalSubmitBusy = true;
        ThreadGoalBox.IsReadOnly = true;
        try
        {
            if (await save(text, ids) && generation == _goalEditorGeneration) CloseGoalEditor();
        }
        finally
        {
            if (generation == _goalEditorGeneration)
            {
                _goalSubmitBusy = false;
                ThreadGoalBox.IsReadOnly = false;
            }
        }
    }

    private async Task SendGoalFromComposerAsync(string command)
    {
        if (_goalComposerBusy) return;
        var flow = App.Current.ChatImages;
        var input = ChatInputBox.Text;
        var arg = command["/goal".Length..].Trim();
        var verb = arg.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant();
        var setsGoal = verb is not (null or "drop" or "clear" or "pause" or "resume" or "status" or "help");
        var tiles = setsGoal ? flow?.DraftTiles.ToArray() ?? [] : [];
        if (tiles.Length > MaxGoalImages || tiles.Any(t => !t.IsReady))
        {
            flow?.SetDraftNotice(UiText.Tr("Для цели нужны готовые изображения (не более 10).", "A goal accepts up to 10 ready images."));
            return;
        }
        var threadGeneration = App.Current.MeetingJournal?.ThreadGeneration;
        _goalComposerBusy = true;
        try
        {
            if (!await App.Current.HandleGoalSlashCommandAsync(command, tiles.Select(t => t.ImageId).ToArray())) return;
            if (threadGeneration != App.Current.MeetingJournal?.ThreadGeneration) return;
            foreach (var t in tiles) flow?.RemoveDraft(t.ImageId);
            if (ChatInputBox.Text == input) ChatInputBox.Clear();
        }
        finally { _goalComposerBusy = false; }
    }
}
