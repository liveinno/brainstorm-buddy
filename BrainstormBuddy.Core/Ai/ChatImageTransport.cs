using BrainstormBuddy.Core.Images;

namespace BrainstormBuddy.Ai;

/// <summary>
/// Бюджет изображений на один запрос к модели (блок 1.6): ограничивает и
/// количество «свежих» сообщений с картинками, и суммарный размер base64 —
/// иначе в длинном треде старые PNG/base64 раздувают prompt до сотен тысяч
/// токенов (кейс: 3 картинки + tool-results → 335k входных токенов).
/// </summary>
public sealed record ChatImageSendBudget(
    /// <summary>Сколько самых свежих сообщений с картинками шлём полными
    /// data-url (0 — все как раньше, без бюджета).</summary>
    int FreshImageMessages = 2,
    /// <summary>Потолок суммарных байт исходного изображения (до base64;
    /// base64 ~×1.33). 3 МБ base64 ≈ 2.25 МБ байт.</summary>
    int MaxImageBytesPerRequest = 3 * 1024 * 1024);

/// <summary>
/// Сборка мультимодального content сообщений для протокола openai-chat (ТЗ §7):
/// text-часть (если текст непустой) + image_url-части с data:...;base64.
/// Core ничего не знает о файлах - для истории байты даёт резолвер вызывающего.
/// </summary>
internal static class ChatImageTransport
{
    /// <summary>Массив частей user-сообщения: [{type:"text",text}] + image_url-части.
    /// Текст пустой -> только картинки; список картинок пустой -> только текст
    /// (вызывающий сам решает, нужен ли массив - для обычного текста content
    /// остаётся строкой).</summary>
    public static IReadOnlyList<object> BuildUserContent(string? text, IReadOnlyList<ChatImagePayload>? images)
    {
        var parts = new List<object>(1 + (images?.Count ?? 0));
        if (!string.IsNullOrEmpty(text))
            parts.Add(new { type = "text", text });
        if (images != null)
            foreach (var img in images)
                parts.Add(new
                {
                    type = "image_url",
                    image_url = new { url = $"data:{img.Mime};base64,{Convert.ToBase64String(img.Bytes)}" },
                });
        return parts;
    }

    /// <summary>Индексы сообщений истории (с конца), чьи картинки уходят в запрос
    /// полными data-url. Бюджет по байтам резервируется С СВЕЖИХ назад: старое
    /// сообщение с картинками, не влезшее в остаток бюджета, уходит плейсхолдером
    /// даже если оно в пределах FreshImageMessages-глубины.</summary>
    public static List<int> FreshImageMessageIndexes<T>(
        IReadOnlyList<T> messages, Func<T, int> imageBytes, ChatImageSendBudget budget)
    {
        var indexes = new List<int>(budget.FreshImageMessages <= 0 ? 8 : budget.FreshImageMessages);
        var remaining = budget.MaxImageBytesPerRequest;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var bytes = imageBytes(messages[i]);
            if (bytes <= 0) continue;
            if (indexes.Count >= budget.FreshImageMessages) break;
            if (bytes > remaining && indexes.Count > 0) break;
            indexes.Add(i);
            remaining = Math.Max(0, remaining - bytes);
            if (budget.MaxImageBytesPerRequest <= 0) continue;
            if (remaining <= 0) break;
        }
        return indexes;
    }

    /// <summary>Текстовая замена картинки в старом ходе истории: вместо повторной
    /// отправки base64 оставляем след для модели, что изображение уже обработано.</summary>
    public static string BuildImagePlaceholderText(ChatImageRef r, int ordinal)
    {
        var name = string.IsNullOrWhiteSpace(r.FileName) ? UiText.Tr("изображение", "image") : r.FileName;
        return UiText.Tr(
            $"[Вложенное изображение #{ordinal}: {name}, уже обработано ранее]",
            $"[Attached image #{ordinal}: {name}, already processed earlier]");
    }

    /// <summary>Подсчёт суммарных байт картинок сообщения (для
    /// <see cref="FreshImageMessageIndexes"/>): резолвер может не знать размер
    /// заранее — тогда возвращаем оценку ссылки (r.ByteSize либо дефолт).</summary>
    public static int MessageImageBytes(IReadOnlyList<ChatImageRef>? refs, int fallbackBytes = 512 * 1024)
    {
        if (refs is not { Count: > 0 } list) return 0;
        var sum = 0L;
        foreach (var r in list)
            sum += r.ByteSize > 0 ? r.ByteSize : fallbackBytes;
        return sum > int.MaxValue ? int.MaxValue : (int)sum;
    }

    /// <summary>Для каждой картинки истории (ChatMessage): у сообщения с ссылками на
    /// картинки резолвим каждую через делегат (null -> часть пропускается, решает
    /// резолвер и логирует сам вызывающий). Ни одна не резолвилась -> вернём
    /// строку - запрос не ломаем.</summary>
    public static object BuildMessageContent(ChatMessage m, Func<ChatImageRef, ChatImagePayload?> resolve)
    {
        if (m.Images is not { Count: > 0 } refs || resolve == null)
            return m.Content;
        var payloads = new List<ChatImagePayload>(refs.Count);
        foreach (var r in refs)
        {
            var p = resolve(r);
            if (p != null) payloads.Add(p);
        }
        return payloads.Count == 0 ? m.Content : BuildUserContent(m.Content, payloads);
    }

    /// <summary>То же, что <see cref="BuildMessageContent"/>, но с текстовым
    /// плейсхолдером для старых картинок: resolve вызывается только для ссылок,
    /// прошедших бюджет (freshOrdinal > 0 — порядковый номер «свежей» картинки с
    /// конца истории; 0 — картинка старая, вместо байтов вставляем подпись).</summary>
    public static object BuildMessageContentBudgeted(
        ChatMessage m,
        Func<ChatImageRef, int> freshOrdinal,
        Func<ChatImageRef, ChatImagePayload?> resolve)
    {
        if (m.Images is not { Count: > 0 } refs)
            return m.Content;
        var parts = new List<object>(refs.Count + 1);
        if (!string.IsNullOrEmpty(m.Content))
            parts.Add(new { type = "text", text = m.Content });
        for (var i = 0; i < refs.Count; i++)
        {
            var r = refs[i];
            var ord = freshOrdinal(r);
            if (ord > 0)
            {
                var p = resolve?.Invoke(r);
                if (p != null)
                {
                    parts.Add(new
                    {
                        type = "image_url",
                        image_url = new { url = $"data:{p.Mime};base64,{Convert.ToBase64String(p.Bytes)}" },
                    });
                    continue;
                }
            }
            parts.Add(new { type = "text", text = BuildImagePlaceholderText(r, i + 1) });
        }
        if (parts.Count == 0) return m.Content;
        if (parts.Count == 1 && parts[0] is { } only &&
            only.GetType().GetProperty("type")?.GetValue(only) as string == "text" &&
            m.Images.Count == 0)
            return m.Content;
        return parts;
    }
}
