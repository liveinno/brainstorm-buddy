using System.IO;
using System.Text;
using BrainstormBuddy.Core.Images;
using BrainstormBuddy.Memory.Spaces;
using BrainstormBuddy.Tools;

namespace BrainstormBuddy;

public partial class App
{
    /// <summary>Пачка картинок в ОДИН пузырь чата (chat_post_image с items):
    /// раскладка миниатюр по layout (vertical|horizontal|grid — AnswerImageLayout
    /// пузыря), подпись под каждой картинкой (ChatImageTileVm.Caption) и одна
    /// запись в журнале встречи: текст — склейка подписей + стабильные пути
    /// images/ для контекста модели и reparse, а iml/imc — раскладка и подписи
    /// для восстановления того же пузыря при переоткрытии треда.</summary>
    private async Task<bool> PostAssistantImagesAsync(
        IReadOnlyList<(byte[] Bytes, string Name, string Caption)> items,
        string? layout, BuddyToolContext context, CancellationToken ct)
    {
        var flow = ChatImages;
        if (flow == null || items.Count == 0) return false;
        if (items.Count == 1)
        {
            var single = items[0];
            return await PostAssistantImageAsync(single.Bytes, single.Name,
                single.Caption?.Trim() ?? "", context, ct);
        }
        // Чужих значений layout инструмент не пропускает; страхуемся от ручных
        // вызовов — неизвестный токен → дефолтная горизонтальная лента (null).
        var imageLayout = layout is "vertical" or "horizontal" or "grid" ? layout : null;
        var imageCaptions = items.Select(it => it.Caption?.Trim() ?? "").ToArray();
        var foreground = context.IsCurrentChat?.Invoke() == true;
        if (!foreground && string.IsNullOrEmpty(context.MeetingKey)) return false;

        // Все тайлы готовим до публикации: частичный пост «3 из 5» в пузырь не уходит.
        var tiles = new List<ChatImageTileVm>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var tile = await flow.PrepareTileFromBytesAsync(items[i].Bytes, items[i].Name, ct).ConfigureAwait(false);
            if (tile?.State != ChatImageTileState.Ready) return false;
            tile.Caption = imageCaptions[i];
            tiles.Add(tile);
        }

        // Журнальный текст — склейка подписей (контекст модели при перечтении);
        // в пузыре дубль не нужен — те же подписи отрисованы под тайлами.
        var journal = new StringBuilder(string.Join("\n",
            imageCaptions.Where(c => c.Length > 0)));

        // Retention: копия каждой в images/ папки треда (CreateNew, reparse-safe) —
        // стабильный путь фиксируется в журнале, модель может переслать его позже.
        for (var i = 0; i < items.Count; i++)
        {
            var storedPath = SpaceWorkspaceResolver.StoreThreadFile(
                context.SpaceWorkspacePath, "images", Path.GetFileName(items[i].Name), items[i].Bytes);
            if (storedPath != null)
                journal.Append(journal.Length > 0 ? "\n[image] " : "[image] ").Append(storedPath);
        }
        var journalText = journal.ToString();

        if (!foreground)
        {
            // Отсоединённый/фоновый пост: вся пачка — одна запись в журнале исходного
            // треда (imageIds по seq), БЕЗ оверлея и эха в Omni/живой чат.
            var boundMeeting = context.MeetingKey!;
            var detachedMid = Guid.NewGuid().ToString("N");
            for (var i = 0; i < tiles.Count; i++)
            {
                try { flow.Store.Link(tiles[i].ImageId, boundMeeting, detachedMid, i); }
                catch (Exception ex) { Logger?.Warn($"chat-image: link {detachedMid}: {ex.Message}", "ChatImg"); }
            }
            return MeetingJournal?.TryAppendTo(boundMeeting, "answer", journalText,
                messageId: detachedMid, imageIds: tiles.Select(t => t.ImageId).ToArray(), source: "main",
                imageLayout: imageLayout, imageCaptions: imageCaptions) == true;
        }
        return await Dispatcher.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (_overlay == null || context.IsCurrentChat?.Invoke() != true ||
                context.MeetingKey != null && context.MeetingKey != MeetingJournal?.CurrentId || SafeEnsureMeeting() is not { } meeting) return false;
            var mid = Guid.NewGuid().ToString("N");
            var refs = new List<ChatImageRef>(tiles.Count);
            for (var i = 0; i < tiles.Count; i++)
            {
                var t = tiles[i];
                refs.Add(new ChatImageRef(t.ImageId, items[i].Name, t.Mime ?? "image/png", t.Width, t.Height, t.SendByteSize));
                flow.Store.Link(t.ImageId, meeting, mid, i);
            }
            AppendJournalWithMemory("answer", journalText, source: "main", messageId: mid, imgs: refs,
                imageLayout: imageLayout, imageCaptions: imageCaptions);
            // Текст пузыря пуст: подписи — под миниатюрами, раскладка — AnswerImageLayout.
            _overlay.AddHistoryItem("", "", tiles, imageLayout);
            return true;
        }, System.Windows.Threading.DispatcherPriority.Normal, ct);
    }

    private async Task<bool> PostAssistantImageAsync(byte[] bytes, string name, string caption, BuddyToolContext context, CancellationToken ct)
    {
        var flow = ChatImages;
        if (flow == null) return false;
        var foreground = context.IsCurrentChat?.Invoke() == true;
        if (!foreground && string.IsNullOrEmpty(context.MeetingKey)) return false;
        var tile = await flow.PrepareTileFromBytesAsync(bytes, name, ct).ConfigureAwait(false);
        if (tile?.State != ChatImageTileState.Ready) return false;

        // Retention: копия в images/ папки треда (CreateNew, reparse-safe) — стабильный
        // путь фиксируется в журнале, модель может переслать его на следующих ходах.
        var storedPath = SpaceWorkspaceResolver.StoreThreadFile(
            context.SpaceWorkspacePath, "images", Path.GetFileName(name), bytes);
        var journalText = storedPath != null ? caption + "\n[image] " + storedPath : caption;

        if (!foreground)
        {
            // Отсоединённый/фоновый пост: картинка сохраняется в исходный
            // журнал треда (repostable в следующих ходах) — БЕЗ оверлея и
            // без эха в Omni/живой чат.
            var boundMeeting = context.MeetingKey!;
            var detachedMid = Guid.NewGuid().ToString("N");
            try { flow.Store.Link(tile.ImageId, boundMeeting, detachedMid, 0); }
            catch (Exception ex) { Logger?.Warn($"chat-image: link {detachedMid}: {ex.Message}", "ChatImg"); }
            return MeetingJournal?.TryAppendTo(boundMeeting, "answer", journalText,
                messageId: detachedMid, imageIds: [tile.ImageId], source: "main") == true;
        }
        return await Dispatcher.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (_overlay == null || context.IsCurrentChat?.Invoke() != true ||
                context.MeetingKey != null && context.MeetingKey != MeetingJournal?.CurrentId || SafeEnsureMeeting() is not { } meeting) return false;
            var mid = Guid.NewGuid().ToString("N");
            var image = new ChatImageRef(tile.ImageId, name, tile.Mime ?? "image/png", tile.Width, tile.Height, tile.SendByteSize);
            flow.Store.Link(tile.ImageId, meeting, mid, 0);
            AppendJournalWithMemory("answer", journalText, source: "main", messageId: mid, imgs: [image]);
            _overlay.AddHistoryItem("", caption, [tile]);
            return true;
        }, System.Windows.Threading.DispatcherPriority.Normal, ct);
    }
}
