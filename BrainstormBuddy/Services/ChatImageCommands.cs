// Общие действия «Копировать» / «Сохранить как…» над ОРИГИНАЛОМ картинки чата.
// Один код для просмотрщика и контекстных меню тайлов (оверлей, история встреч):
// байты оригинала читаются через ChatImageFlow.LoadOriginalBytesAsync — имя,
// формат и содержимое сохраняются побайтово (никакой перекодировки при Save).

using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace BrainstormBuddy;

internal static class ChatImageCommands
{
    /// <summary>«Копировать изображение»: оригинал → PNG + Bitmap в буфер
    /// (PNG — для мессенджеров/Office, Bitmap — для Paint и классики; данные
    /// переживают закрытие приложения). Оригинал недоступен → копируем то,
    /// что на экране (fallback-битмап: превью тайла или текущий кадр вьюера).
    /// true — в буфере есть картинка.</summary>
    public static async Task<bool> CopyToClipboardAsync(
        ChatImageTileVm tile, ChatImageFlow flow, BitmapSource? fallback = null)
    {
        try
        {
            var bytes = await flow.LoadOriginalBytesAsync(tile.ImageId).ConfigureAwait(true);
            if (bytes is { Length: > 0 })
            {
                var decoded = ChatImageCodec.TryDecode(bytes, tile.FileName);
                if (decoded != null)
                {
                    // PNG-оригинал кладём исходными байтами — без перекодирования.
                    var png = tile.Mime == "image/png" ? bytes : ChatImageCodec.ToPngBytes(decoded.Bitmap);
                    ChatImageCodec.PutImageToClipboard(png, decoded.Bitmap);
                    return true;
                }
            }
        }
        catch { /* файл ушёл — пробуем fallback ниже */ }
        if (fallback == null) return false;
        try { ChatImageCodec.PutImageToClipboard(ChatImageCodec.ToPngBytes(fallback), fallback); }
        catch (System.Runtime.InteropServices.ExternalException) { return false; } // буфер занят
        return true;
    }

    /// <summary>«Сохранить как…»: байты оригинала побайтово, имя и расширение
    /// из тайла. Отмена диалога/отсутствующий оригинал → false.</summary>
    public static async Task<bool> SaveOriginalAsAsync(
        ChatImageTileVm tile, ChatImageFlow flow, Window? owner)
    {
        byte[]? bytes;
        try { bytes = await flow.LoadOriginalBytesAsync(tile.ImageId).ConfigureAwait(true); }
        catch { return false; }
        if (bytes is not { Length: > 0 }) return false;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = App.TT("L_ImgSaveTitle", "Сохранить изображение"),
            FileName = tile.FileName,
            Filter = "Image|*" + Path.GetExtension(tile.FileName) + "|All files|*.*",
        };
        if (dlg.ShowDialog(owner) != true) return false;
        await File.WriteAllBytesAsync(dlg.FileName, bytes).ConfigureAwait(true);
        return true;
    }
}
