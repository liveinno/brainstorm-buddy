using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BrainstormBuddy.Telegram;

/// <summary>
/// Минимальный клиент Telegram Bot API (long-polling): getMe/getUpdates, отправка
/// текста/фото/документов/chat-action и скачивание файлов через getFile.
/// Сырой токен никогда не попадает в логи и исключения — в выводе маска bot&lt;prefix&gt;:***.
/// </summary>
public sealed class TelegramBotApiClient : IDisposable
{
    /// <summary>Безопасная длина одного текстового сообщения (лимит Telegram — 4096).</summary>
    internal const int MaxMessageChars = 4000;

    /// <summary>Лимит подписи к медиа.</summary>
    internal const int MaxCaptionChars = 1000;

    /// <summary>Максимальный размер скачиваемого файла (лимит Bot API ~20–25 МБ).</summary>
    internal const long MaxDownloadBytes = 25L * 1024 * 1024;

    /// <summary>Максимальный размер файла на ОТПРАВКУ (лимит Bot API — 50 МБ multipart).</summary>
    internal const long MaxUploadBytes = 50L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _token;
    private readonly string _apiBase;
    private readonly string _fileBase;
    private readonly string _maskedToken;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Action<string, string>? _log;
    private bool _disposed;

    public TelegramBotApiClient(string botToken, HttpClient? httpClient = null, Action<string, string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(botToken))
            throw new ArgumentException("Bot token must not be empty.", nameof(botToken));
        _token = botToken;
        _apiBase = $"https://api.telegram.org/bot{botToken}";
        _fileBase = $"https://api.telegram.org/file/bot{botToken}";
        var colon = botToken.IndexOf(':');
        var prefix = colon > 0 ? botToken[..colon] : botToken[..Math.Min(6, botToken.Length)];
        _maskedToken = $"bot{prefix}:***";
        _http = httpClient ?? new HttpClient();
        _ownsHttp = httpClient is null;
        _log = log;
    }

    /// <summary>Информация о боте (getMe).</summary>
    public async Task<TelegramBotIdentity> GetMeAsync(CancellationToken ct = default)
    {
        var r = await SendAsync("getMe", null, ct).ConfigureAwait(false);
        if (r.ValueKind != JsonValueKind.Object)
            throw new TelegramApiException("getMe", null, "unexpected result shape");
        var me = new TelegramBotIdentity(
            r.TryGetProperty("id", out var id) ? id.GetInt64() : 0,
            r.TryGetProperty("username", out var u) ? u.GetString() ?? "" : "",
            r.TryGetProperty("first_name", out var f) ? f.GetString() ?? "" : "");
        Log("Info", $"getMe OK: @{me.Username}");
        return me;
    }

    /// <summary>Long-polling getUpdates (message + edited_message).</summary>
    public async Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(
        long? offset, int timeoutSeconds, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["timeout"] = timeoutSeconds,
            ["allowed_updates"] = new[] { "message", "edited_message", "callback_query" },
        };
        if (offset is { } o) body["offset"] = o;
        var r = await SendAsync("getUpdates", body, ct).ConfigureAwait(false);
        if (r.ValueKind != JsonValueKind.Array)
            return Array.Empty<TelegramUpdate>();
        return r.Deserialize<List<TelegramUpdate>>(JsonOpts) ?? new List<TelegramUpdate>();
    }

    /// <summary>
    /// Отправка текста с автоматической резкой на куски ≤4000 символов по границам строк.
    /// <paramref name="parseMode"/> — "HTML"/"MarkdownV2"/"Markdown"; при отказе Telegram
    /// (400 can't parse entities и т.п.) честный ретрай ЧИСТЫМ текстом
    /// (<paramref name="plainFallback"/>, если задан, иначе тот же text без parse_mode) —
    /// чтобы пользователь не видел сырой «&lt;b&gt;…»/markdown-мусор.
    /// </summary>
    public async Task<long?> SendMessageAsync(
        long chatId, string text, long? replyToMessageId = null, CancellationToken ct = default,
        string? parseMode = null, string? plainFallback = null)
    {
        if (string.IsNullOrEmpty(text)) return null;
        // plainFallback — это чистый текст ВСЕГО сообщения; делим его на куски заранее,
        // чтобы при «can't parse entities» каждый кусок ушёл СВОИМ plain-эквивалентом.
        var fallbacks = new List<string>(ChunkText(plainFallback ?? "", MaxMessageChars));
        var first = true;
        var disableParse = false;
        var index = 0;
        long? lastMessageId = null;
        foreach (var chunk in ChunkText(text, MaxMessageChars))
        {
            // После первого же «can't parse entities» разметка выключается: оставшиеся
            // куски уходят чистым текстом (plain-эквивалент либо снятые теги) — иначе
            // пользователь видел бы сырой «&lt;b&gt;»/HTML-разметку.
            var body = new Dictionary<string, object?> { ["chat_id"] = chatId };
            var plain = index < fallbacks.Count ? fallbacks[index] : null;
            body["text"] = disableParse
                ? plain ?? StripTags(chunk)
                : chunk;
            if (first && replyToMessageId is { } rid) body["reply_to_message_id"] = rid;
            var pm = disableParse ? null : parseMode;
            if (!string.IsNullOrEmpty(pm)) body["parse_mode"] = pm;
            try
            {
                var res = await SendWithRetryAsync("sendMessage", body, ct).ConfigureAwait(false);
                lastMessageId = TryMessageId(res) ?? lastMessageId;
            }
            catch (TelegramApiException ex) when (pm is not null && IsParseModeError(ex))
            {
                // Разметка не прошла — шлём чистый текст (без <tags>/markdown-мусора),
                // чтобы пользователь видел читаемое сообщение, а не сырой «&lt;b&gt;…».
                Log("Warn", $"sendMessage: Telegram отклонил parse_mode={pm} ({ex.Description}) — ретрай без разметки");
                disableParse = true;
                body.Remove("parse_mode");
                body["text"] = plain ?? StripTags(chunk);
                var res = await SendWithRetryAsync("sendMessage", body, ct).ConfigureAwait(false);
                lastMessageId = TryMessageId(res) ?? lastMessageId;
            }
            first = false;
            index++;
        }
        return lastMessageId;
    }

    /// <summary>Снимает HTML-теги варианта «разметка отключена» — последний заслон против
    /// сырой разметки в чате, когда plain-эквивалент не передан.</summary>
    internal static string StripTags(string html)
    {
        var sb = new StringBuilder(html.Length);
        for (var i = 0; i < html.Length; i++)
        {
            var c = html[i];
            if (c != '<') { sb.Append(c); continue; }
            var end = html.IndexOf('>', i + 1);
            var looksLikeTag = end > i + 1
                && (char.IsLetter(html[i + 1]) || html[i + 1] == '/');
            if (!looksLikeTag) { sb.Append(c); continue; }
            i = end; // пропускаем весь <тег>
        }
        return sb.ToString();
    }

    /// <summary>Отправка фото из локального файла (multipart), caption ≤1000 символов.</summary>
    public Task SendPhotoAsync(
        long chatId, string filePath, string? caption = null,
        long? replyToMessageId = null, CancellationToken ct = default, string? parseMode = null)
        => SendMediaFromPathAsync("sendPhoto", "photo", chatId, filePath, caption, parseMode,
            replyToMessageId, null, ct);

    /// <summary>Отправка фото из памяти (bytes + имя файла для Telegram).</summary>
    public Task SendPhotoAsync(
        long chatId, byte[] bytes, string fileName,
        string? caption = null, string? parseMode = null, CancellationToken ct = default)
        => SendMediaBytesAsync("sendPhoto", "photo", chatId, bytes, fileName, caption,
            parseMode, null, null, ct);

    /// <summary>Отправка аудиотрека (mp3/m4a/flac/wav/ogg) из локального файла.</summary>
    public Task SendAudioAsync(
        long chatId, string filePath, string? caption = null,
        string? title = null, string? performer = null,
        string? parseMode = null, CancellationToken ct = default)
        => SendMediaFromPathAsync("sendAudio", "audio", chatId, filePath, caption, parseMode,
            null, Extra(("title", title), ("performer", performer)), ct);

    /// <summary>Отправка аудиотрека из памяти (title/performer → метаданные плеера).</summary>
    public Task SendAudioAsync(
        long chatId, byte[] bytes, string fileName, string? caption = null,
        string? title = null, string? performer = null,
        string? parseMode = null, CancellationToken ct = default)
        => SendMediaBytesAsync("sendAudio", "audio", chatId, bytes, fileName, caption,
            parseMode, null, Extra(("title", title), ("performer", performer)), ct);

    /// <summary>Отправка видео из локального файла (supports_streaming — проигрывание в клиенте).</summary>
    public Task SendVideoAsync(
        long chatId, string filePath, string? caption = null,
        bool supportsStreaming = true, string? parseMode = null, CancellationToken ct = default)
        => SendMediaFromPathAsync("sendVideo", "video", chatId, filePath, caption, parseMode,
            null, Extra(("supports_streaming", supportsStreaming ? "true" : null)), ct);

    /// <summary>Отправка видео из памяти.</summary>
    public Task SendVideoAsync(
        long chatId, byte[] bytes, string fileName, string? caption = null,
        bool supportsStreaming = true, string? parseMode = null, CancellationToken ct = default)
        => SendMediaBytesAsync("sendVideo", "video", chatId, bytes, fileName, caption,
            parseMode, null, Extra(("supports_streaming", supportsStreaming ? "true" : null)), ct);

    /// <summary>Отправка документа из локального файла (multipart), caption ≤1000 символов.</summary>
    public Task SendDocumentAsync(
        long chatId, string filePath, string? caption = null,
        long? replyToMessageId = null, CancellationToken ct = default, string? parseMode = null)
        => SendMediaFromPathAsync("sendDocument", "document", chatId, filePath, caption,
            parseMode, replyToMessageId, null, ct);

    /// <summary>Отправка документа из памяти.</summary>
    public Task SendDocumentAsync(
        long chatId, byte[] bytes, string fileName,
        string? caption = null, string? parseMode = null, CancellationToken ct = default)
        => SendMediaBytesAsync("sendDocument", "document", chatId, bytes, fileName, caption,
            parseMode, null, null, ct);

    /// <summary>Отправка голосового сообщения-кружка (Telegram требует .ogg opus).</summary>
    public Task SendVoiceAsync(
        long chatId, string filePath, string? caption = null,
        string? parseMode = null, CancellationToken ct = default)
        => SendMediaFromPathAsync("sendVoice", "voice", chatId, filePath, caption,
            parseMode, null, null, ct);

    /// <summary>Отправка голосового сообщения из памяти.</summary>
    public Task SendVoiceAsync(
        long chatId, byte[] bytes, string fileName,
        string? caption = null, string? parseMode = null, CancellationToken ct = default)
        => SendMediaBytesAsync("sendVoice", "voice", chatId, bytes, fileName, caption,
            parseMode, null, null, ct);

    /// <summary>Индикатор действия ("typing", "upload_photo" и т.п.).</summary>
    public async Task SendChatActionAsync(
        long chatId, string action = "typing", CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?> { ["chat_id"] = chatId, ["action"] = action };
        await SendAsync("sendChatAction", body, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Отправка HTML-виджета (sendWidget, Bot API 10.4): настоящие &lt;table&gt;, богатая разметка.
    /// Лимиты Telegram: 1–32768 байт UTF-8 и ≤4096 байт после zlib max — проверяем заранее,
    /// чтобы не получать 400 от API. Только приватные чаты (группы вернут ошибку API —
    /// вызывающий код должен откатиться на sendMessage).
    /// </summary>
    public async Task SendWidgetAsync(
        long chatId, string html, int? width = null, int? height = null,
        long? replyToMessageId = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var rawBytes = Encoding.UTF8.GetByteCount(html);
        if (rawBytes < 1 || rawBytes > TelegramMarkdownFormatter.MaxWidgetHtmlBytes)
            throw new ArgumentException(
                $"widget html must be 1..{TelegramMarkdownFormatter.MaxWidgetHtmlBytes} UTF-8 bytes (got {rawBytes})",
                nameof(html));
        var compressed = TelegramMarkdownFormatter.ZlibCompressedSize(html);
        if (compressed > TelegramMarkdownFormatter.MaxWidgetCompressedBytes)
            throw new ArgumentException(
                $"widget html exceeds {TelegramMarkdownFormatter.MaxWidgetCompressedBytes} bytes after zlib ({compressed})",
                nameof(html));
        var body = new Dictionary<string, object?> { ["chat_id"] = chatId, ["html"] = html };
        if (width is { } w) body["width"] = w;
        if (height is { } h) body["height"] = h;
        if (replyToMessageId is { } rid)
            body["reply_parameters"] = new Dictionary<string, object?> { ["message_id"] = rid };
        await SendAsync("sendWidget", body, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Отправка rich-сообщения (sendRichMessage, Bot API 10.4): серверный рендер сырого
    /// Markdown через rich_message.markdown — Telegram сам разбирает таблицы/grid/details
    /// (эталон — tg_publish_v6.js из AI Dev days). 429/5xx ретраятся с учётом retry_after.
    /// Если API отклоняет метод или разметку — ПРОЗРАЧНЫЙ fallback на sendMessage/HTML:
    /// Rich-Markdown конвертируется (&lt;details&gt; → expandable blockquote, &lt;p&gt; → параграф),
    /// а результат честно отражает ModeUsed=HtmlFallback и FallbackReason.
    /// Лимит rich_message.markdown — 32768 байт UTF-8; лишнее обрезается с маркером.
    /// </summary>
    public async Task<TelegramSendResult> SendRichMessageAsync(
        long chatId, string markdown,
        long? replyToMessageId = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrEmpty(markdown))
            return new TelegramSendResult(false, Error: "empty rich markdown");
        var prepared = TelegramMarkdownFormatter.NormalizeRichMarkdown(markdown);
        var body = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["rich_message"] = new Dictionary<string, object?> { ["markdown"] = prepared },
        };
        if (replyToMessageId is { } rid)
            body["reply_parameters"] = new Dictionary<string, object?> { ["message_id"] = rid };
        try
        {
            var res = await SendWithRetryAsync("sendRichMessage", body, ct).ConfigureAwait(false);
            return new TelegramSendResult(true, TryMessageId(res), TelegramSendMode.Rich);
        }
        catch (TelegramApiException ex)
        {
            // sendRichMessage не поддержан этим ботом/сервером или разметка отклонена —
            // прозрачно уходим в sendMessage/HTML (контракт BB-083: пользователь не теряет текст).
            var reason = $"{ex.ErrorCode?.ToString() ?? "network"}: {ex.Description}";
            Log("Warn", $"sendRichMessage: отказ API ({reason}) — fallback на sendMessage/HTML");
            return await SendRichAsHtmlFallbackAsync(chatId, markdown,
                replyToMessageId, reason, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Fallback-ветка sendRichMessage: конвертация Rich-Markdown в Telegram-HTML и
    /// отправка через sendMessage (чанкинг + plain-запасной вариант — как у обычного пути).
    /// </summary>
    private async Task<TelegramSendResult> SendRichAsHtmlFallbackAsync(
        long chatId, string markdown, long? replyToMessageId,
        string richReason, CancellationToken ct)
    {
        var html = TelegramMarkdownFormatter.RichMarkdownToTelegramHtml(markdown);
        try
        {
            var id = await SendMessageAsync(chatId, html, replyToMessageId, ct,
                parseMode: "HTML",
                plainFallback: TelegramMarkdownFormatter.ToPlainText(
                    TelegramMarkdownFormatter.StripRichMarkup(markdown)))
                .ConfigureAwait(false);
            return new TelegramSendResult(true, id, TelegramSendMode.HtmlFallback,
                FallbackReason: richReason);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new TelegramSendResult(false, ModeUsed: TelegramSendMode.HtmlFallback,
                FallbackReason: richReason,
                Error: $"rich failed ({richReason}); html fallback failed ({ex.Message})");
        }
    }

    /// <summary>
    /// Отправка текста с inline-клавиатурой (sendMessage + reply_markup).
    /// <paramref name="keyboard"/> — ряды кнопок; каждая кнопка несёт callback_data
    /// (лимит Telegram — 64 байта). Текст не чанкается: меню/карточки ≤ MaxMessageChars.
    /// </summary>
    public async Task SendInlineKeyboardAsync(
        long chatId, string text,
        IReadOnlyList<IReadOnlyList<TelegramInlineButton>> keyboard,
        long? replyToMessageId = null, CancellationToken ct = default,
        string? parseMode = null, string? plainFallback = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrEmpty(text)) return;
        var markup = keyboard.Select(row => (object)row.Select(b => new Dictionary<string, object?>
        {
            ["text"] = b.Text,
            ["callback_data"] = b.CallbackData,
        }).ToArray()).ToArray();
        var body = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["text"] = text,
            ["reply_markup"] = new Dictionary<string, object?> { ["inline_keyboard"] = markup },
        };
        if (replyToMessageId is { } rid) body["reply_to_message_id"] = rid;
        if (!string.IsNullOrEmpty(parseMode)) body["parse_mode"] = parseMode;
        try
        {
            await SendAsync("sendMessage", body, ct).ConfigureAwait(false);
        }
        catch (TelegramApiException ex) when (parseMode is not null && IsParseModeError(ex))
        {
            // Клавиатуру сохраняем, а разметку снимаем — как в SendMessageAsync.
            Log("Warn", $"sendMessage(keyboard): Telegram отклонил parse_mode={parseMode} ({ex.Description}) — ретрай без разметки");
            body.Remove("parse_mode");
            body["text"] = plainFallback ?? StripTags(text);
            await SendAsync("sendMessage", body, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Ответ на нажатие inline-кнопки (answerCallbackQuery); text — всплывающий toast.</summary>
    public async Task AnswerCallbackQueryAsync(
        string callbackQueryId, string? text = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var body = new Dictionary<string, object?> { ["callback_query_id"] = callbackQueryId };
        if (!string.IsNullOrEmpty(text)) body["text"] = text;
        await SendAsync("answerCallbackQuery", body, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Правка текста (и опционально inline-клавиатуры) уже отправленного сообщения
    /// (editMessageText). «message is not modified» проглатывается как штатный no-op;
    /// при отказе parse_mode — честный ретрай без разметки.
    /// </summary>
    public async Task EditMessageTextAsync(
        long chatId, long messageId, string text,
        IReadOnlyList<IReadOnlyList<TelegramInlineButton>>? keyboard = null,
        CancellationToken ct = default,
        string? parseMode = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrEmpty(text)) return;
        var body = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["message_id"] = messageId,
            ["text"] = text,
        };
        if (keyboard is not null)
        {
            var markup = keyboard.Select(row => (object)row.Select(b => new Dictionary<string, object?>
            {
                ["text"] = b.Text,
                ["callback_data"] = b.CallbackData,
            }).ToArray()).ToArray();
            body["reply_markup"] = new Dictionary<string, object?> { ["inline_keyboard"] = markup };
        }
        if (!string.IsNullOrEmpty(parseMode)) body["parse_mode"] = parseMode;
        try
        {
            await SendAsync("editMessageText", body, ct).ConfigureAwait(false);
        }
        catch (TelegramApiException ex) when (IsMessageNotModifiedError(ex))
        {
            // Тот же текст/клавиатура — не ошибка, просто нечего менять.
        }
        catch (TelegramApiException ex) when (parseMode is not null && IsParseModeError(ex))
        {
            Log("Warn", $"editMessageText: Telegram отклонил parse_mode={parseMode} ({ex.Description}) — ретрай без разметки");
            body.Remove("parse_mode");
            body["text"] = StripTags(text);
            try
            {
                await SendAsync("editMessageText", body, ct).ConfigureAwait(false);
            }
            catch (TelegramApiException retry) when (IsMessageNotModifiedError(retry))
            {
                // no-op при неизменном содержимом.
            }
        }
    }

    /// <summary>«message is not modified» — правка идемпотентна, считаем успехом.</summary>
    internal static bool IsMessageNotModifiedError(TelegramApiException ex)
        => ex.ErrorCode == 400
           && ex.Description.Contains("not modified", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Скачивает файл по file_id (getFile + /file/bot&lt;token&gt;/&lt;file_path&gt;), до 25 МБ.
    /// Возвращает путь к локальному файлу в destDir.
    /// </summary>
    public async Task<string> DownloadFileAsync(
        string fileId, string destDir, string? preferredFileName, CancellationToken ct = default)
    {
        var info = await SendAsync("getFile",
            new Dictionary<string, object?> { ["file_id"] = fileId }, ct).ConfigureAwait(false);
        if (info.ValueKind != JsonValueKind.Object)
            throw new TelegramApiException("getFile", null, "unexpected result shape");
        var filePath = info.TryGetProperty("file_path", out var fp) ? fp.GetString() : null;
        if (string.IsNullOrEmpty(filePath))
            throw new TelegramApiException("getFile", null, "empty file_path");
        if (info.TryGetProperty("file_size", out var fs) && fs.ValueKind == JsonValueKind.Number
            && fs.GetInt64() > MaxDownloadBytes)
            throw new TelegramApiException("getFile", null, $"file too large ({fs.GetInt64()} bytes)");

        Directory.CreateDirectory(destDir);
        var name = SafeFileName(preferredFileName) ?? SafeFileName(Path.GetFileName(filePath)) ?? "telegram.bin";

        using var resp = await _http.GetAsync($"{_fileBase}/{filePath}",
            HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new TelegramApiException("download", (int)resp.StatusCode, resp.ReasonPhrase ?? "HTTP error");
        if (resp.Content.Headers.ContentLength is { } len && len > MaxDownloadBytes)
            throw new TelegramApiException("download", null, $"file too large ({len} bytes)");

        await using var input = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var output = CreateDownloadFile(Path.Combine(destDir, name));
        var dest = output.Name;
        try
        {
            await using (output)
            {
                var buffer = new byte[64 * 1024];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxDownloadBytes)
                        throw new TelegramApiException("download", null, "file too large (stream)");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
            return dest;
        }
        catch
        {
            try { File.Delete(dest); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsHttp) _http.Dispose();
    }

    // ---------- internals ----------

    private void Log(string level, string message)
        => _log?.Invoke(level, $"[{_maskedToken}] {Sanitize(message)}");

    private string Sanitize(string s) => s.Replace(_token, "***", StringComparison.Ordinal);

    /// <summary>Признак «капризной разметки»: Telegram 400 can't parse entities и родственные.</summary>
    internal static bool IsParseModeError(TelegramApiException ex)
    {
        if (ex.ErrorCode != 400) return false;
        var d = ex.Description;
        return d.Contains("parse", StringComparison.OrdinalIgnoreCase)
            || d.Contains("entities", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<KeyValuePair<string, string>>? Extra(
        params (string Key, string? Value)[] fields)
    {
        List<KeyValuePair<string, string>>? list = null;
        foreach (var (k, v) in fields)
            if (!string.IsNullOrEmpty(v)) (list ??= new()).Add(new KeyValuePair<string, string>(k, v!));
        return list;
    }

    /// <summary>Multipart-отправка локального файла с проверкой лимита до открытия потока.</summary>
    private Task SendMediaFromPathAsync(
        string method, string field, long chatId, string filePath,
        string? caption, string? parseMode, long? replyToMessageId,
        IEnumerable<KeyValuePair<string, string>>? extraFields, CancellationToken ct)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists)
            throw new FileNotFoundException("File not found: " + filePath, filePath);
        return SendMediaAsync(method, field, chatId, Path.GetFileName(filePath),
            () => new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read),
            info.Length, caption, parseMode, replyToMessageId, extraFields, ct);
    }

    /// <summary>Multipart-отправка байтов из памяти.</summary>
    private Task SendMediaBytesAsync(
        string method, string field, long chatId, byte[] bytes, string fileName,
        string? caption, string? parseMode, long? replyToMessageId,
        IEnumerable<KeyValuePair<string, string>>? extraFields, CancellationToken ct)
        => SendMediaAsync(method, field, chatId, fileName,
            () => new MemoryStream(bytes, writable: false), bytes.LongLength,
            caption, parseMode, replyToMessageId, extraFields, ct);

    /// <summary>
    /// Единый multipart-путь sendPhoto/sendAudio/sendVideo/sendDocument/sendVoice:
    /// лимит 50 МБ до загрузки, caption ≤1024 (хвост — отдельным текстовым сообщением),
    /// parse_mode с прозрачным ретраем без разметки при отказе Telegram.
    /// </summary>
    private async Task SendMediaAsync(
        string method, string field, long chatId, string fileName,
        Func<Stream> openStream, long length, string? caption, string? parseMode,
        long? replyToMessageId, IEnumerable<KeyValuePair<string, string>>? extraFields,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (length > MaxUploadBytes)
            throw new TelegramApiException(method, null,
                $"file too large for Bot API upload: {length} bytes > {MaxUploadBytes} (50 MB)");
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "file.bin";

        // Caption >1024: голова в подпись (по границе строки), хвост — follow-up текстом.
        string? tail = null;
        if (caption is { Length: > MaxCaptionChars })
        {
            var head = Math.Min(caption.Length, MaxCaptionChars - 2);
            var cut = caption.LastIndexOf('\n', head - 1);
            if (cut < MaxCaptionChars / 2) cut = head;
            tail = caption[cut..].TrimStart('\n', ' ');
            caption = caption[..cut].TrimEnd();
        }

        var disableParse = false;
        for (var attempt = 0; ; attempt++)
        {
            var pm = disableParse ? null : parseMode;
            await using var stream = openStream();
            // ВАЖНО: MultipartFormDataContent кодирует не-ASCII имена файлов через
            // RFC-2047 (filename="=?utf-8?B?...?="), а Telegram это НЕ декодирует и
            // показывает мусор «= utf-8 B ... =». Utf8MultipartContent пишет
            // Content-Disposition в чистом UTF-8 без encoded-word.
            using var form = new Utf8MultipartContent();
            form.AddField("chat_id", chatId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(caption)) form.AddField("caption", caption);
            if (!string.IsNullOrEmpty(pm)) form.AddField("parse_mode", pm);
            if (replyToMessageId is { } rid)
                form.AddField("reply_to_message_id",
                    rid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (extraFields is not null)
                foreach (var kv in extraFields)
                    form.AddField(kv.Key, kv.Value);
            form.SetFile(field, SafeFileName(fileName) ?? "file.bin", stream, length,
                "application/octet-stream");
            HttpResponseMessage resp;
            try
            {
                resp = await _http.PostAsync($"{_apiBase}/{method}", form, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log("Warn", $"{method}: сбой сети ({ex.GetType().Name})");
                throw new TelegramApiException(method, null, $"network: {ex.GetType().Name}");
            }
            try
            {
                using (resp)
                    await ReadApiResultAsync(resp, method, ct).ConfigureAwait(false);
                break;
            }
            catch (TelegramApiException ex) when (attempt == 0 && pm is not null && IsParseModeError(ex))
            {
                Log("Warn", $"{method}: Telegram отклонил parse_mode={pm} ({ex.Description}) — ретрай без разметки");
                disableParse = true;
            }
        }

        if (!string.IsNullOrEmpty(tail))
        {
            try { await SendMessageAsync(chatId, tail, ct: ct).ConfigureAwait(false); }
            catch (Exception ex) { Log("Warn", $"{method}: не удалось отправить хвост caption: {ex.Message}"); }
        }
    }

    private async Task<JsonElement> SendAsync(string method, object? body, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var json = JsonSerializer.Serialize(body ?? new Dictionary<string, object?>(), JsonOpts);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        HttpResponseMessage resp;
        try
        {
            resp = await _http.PostAsync($"{_apiBase}/{method}", content, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log("Warn", $"{method}: сбой сети ({ex.GetType().Name})");
            throw new TelegramApiException(method, null, $"network: {ex.GetType().Name}");
        }
        using (resp)
            return await ReadApiResultAsync(resp, method, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// SendAsync с ретраями: 429 (ждём parameters.retry_after), 5xx и сетевые сбои —
    /// до <paramref name="maxAttempts"/> попыток с экспоненциальной паузой (≤8 с).
    /// Неретраибельные ошибки (400/401/403/404…) пробрасываются сразу.
    /// </summary>
    private async Task<JsonElement> SendWithRetryAsync(
        string method, object? body, CancellationToken ct, int maxAttempts = 3)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendAsync(method, body, ct).ConfigureAwait(false);
            }
            catch (TelegramApiException ex) when (attempt < maxAttempts && IsRetryable(ex))
            {
                var delay = ex.RetryAfterSeconds is { } ra
                    ? TimeSpan.FromSeconds(Math.Clamp(ra, 1, 30))
                    : TimeSpan.FromMilliseconds(Math.Min(8000, 500 * attempt));
                Log("Warn", $"{method}: {ex.ErrorCode?.ToString() ?? "?"} — ретрай {attempt}/{maxAttempts - 1} через {delay.TotalSeconds:0.#}с");
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>429 (flood limit), 5xx и сетевой сбой (ErrorCode=null) — временные, повторяем.</summary>
    private static bool IsRetryable(TelegramApiException ex)
        => ex.ErrorCode is null or 429 or >= 500;

    /// <summary>Извлечь result.message_id из ответа send-метода (null — поля нет).</summary>
    private static long? TryMessageId(JsonElement result)
        => result.ValueKind == JsonValueKind.Object
           && result.TryGetProperty("message_id", out var mid)
           && mid.ValueKind == JsonValueKind.Number
           && mid.TryGetInt64(out var id)
            ? id
            : null;

    private async Task<JsonElement> ReadApiResultAsync(HttpResponseMessage resp, string method, CancellationToken ct)
    {
        var payload = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JsonDocument? doc = null;
        try { doc = JsonDocument.Parse(payload); } catch { /* не JSON — обработаем ниже */ }
        using (doc)
        {
            if (doc is not null
                && doc.RootElement.TryGetProperty("ok", out var ok)
                && ok.ValueKind == JsonValueKind.True)
            {
                return doc.RootElement.TryGetProperty("result", out var r)
                    ? r.Clone()
                    : default;
            }
            var desc = doc?.RootElement.TryGetProperty("description", out var d) == true
                ? d.GetString()
                : null;
            var code = doc?.RootElement.TryGetProperty("error_code", out var c) == true
                ? c.GetInt32()
                : (int?)null;
            // HTTP-статус как код ошибки, когда Telegram не прислал JSON error_code
            // (важно для 429/5xx-ретраев и 404 «method not found»).
            var httpCode = (int)resp.StatusCode;
            if (code is null && httpCode >= 400) code = httpCode;
            int? retryAfter = null;
            if (doc is not null
                && doc.RootElement.TryGetProperty("parameters", out var p)
                && p.ValueKind == JsonValueKind.Object
                && p.TryGetProperty("retry_after", out var ra)
                && ra.ValueKind == JsonValueKind.Number
                && ra.TryGetInt32(out var raSec))
                retryAfter = raSec;
            var reason = desc ?? resp.ReasonPhrase ?? $"HTTP {httpCode}";
            Log("Warn", $"{method}: ошибка API {code?.ToString() ?? httpCode.ToString()} — {reason}");
            throw new TelegramApiException(method, code, Sanitize(reason), retryAfter);
        }
    }

    /// <summary>Режет текст на куски ≤ maxChars, предпочитая границу перевода строки.</summary>
    internal static IEnumerable<string> ChunkText(string text, int maxChars)
    {
        var pos = 0;
        while (pos < text.Length)
        {
            var remaining = text.Length - pos;
            if (remaining <= maxChars)
            {
                yield return text[pos..];
                yield break;
            }
            var window = text.AsSpan(pos, maxChars);
            var cut = window.LastIndexOf('\n');
            var len = cut >= maxChars / 4 ? cut + 1 : maxChars;
            var piece = text.Substring(pos, len);
            pos += len;
            yield return piece;
        }
    }

    private static string? SafeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var clean = Path.GetFileName(name.Trim());
        foreach (var c in Path.GetInvalidFileNameChars())
            clean = clean.Replace(c, '_');
        return string.IsNullOrEmpty(clean) ? null : clean;
    }

    private static FileStream CreateDownloadFile(string path)
    {
        try
        {
            return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (IOException) when (File.Exists(path))
        {
            var suffix = Guid.NewGuid().ToString("N");
            var name = $"{Path.GetFileNameWithoutExtension(path)}_{suffix}{Path.GetExtension(path)}";
            var unique = Path.Combine(Path.GetDirectoryName(path)!, name);
            return new FileStream(unique, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
    }

    /// <summary>
    /// Multipart/form-data контент, который пишет заголовки частей в ЧИСТОМ UTF-8 —
    /// в отличие от <see cref="MultipartFormDataContent"/>, который сериализует не-ASCII
    /// filename в Content-Disposition через RFC-2047 encoded-word (=?utf-8?B?...?=).
    /// Telegram Bot API encoded-word не декодирует → имя файла превращалось в мусор
    /// «= utf-8 B 0J7QsdGJ…». Здесь байты заголовков собираются вручную, filename
    /// передаётся сырым UTF-8: Telegram отображает кириллицу/Unicode корректно.
    /// </summary>
    internal sealed class Utf8MultipartContent : HttpContent
    {
        private static readonly Encoding Utf8 = new UTF8Encoding(false);
        private readonly string _boundary = "bb-" + Guid.NewGuid().ToString("N");
        private readonly List<KeyValuePair<string, string>> _fields = new();
        private string? _fileField;
        private string? _fileName;
        private Stream? _fileStream;
        private long _fileLength;
        private string? _fileContentType;

        public Utf8MultipartContent()
        {
            Headers.ContentType = new MediaTypeHeaderValue("multipart/form-data")
            {
                CharSet = "\"utf-8\"",
                Parameters = { new NameValueHeaderValue("boundary", _boundary) },
            };
        }

        /// <summary>Добавить текстовое form-поле (значение передаётся как UTF-8).</summary>
        public void AddField(string name, string value) => _fields.Add(new(name, value));

        /// <summary>Установить файл-часть (одна на запрос, как у Telegram media-методов).</summary>
        public void SetFile(string field, string fileName, Stream stream, long length, string contentType)
        {
            _fileField = field;
            _fileName = fileName;
            _fileStream = stream;
            _fileLength = length;
            _fileContentType = contentType;
        }

        private byte[] PreambleBytes()
        {
            var sb = new StringBuilder();
            foreach (var (name, value) in _fields)
            {
                sb.Append("--").Append(_boundary).Append("\r\n");
                sb.Append("Content-Disposition: form-data; name=\"").Append(EscapeQuoted(name))
                    .Append("\"\r\n\r\n");
                sb.Append(value).Append("\r\n");
            }
            if (_fileField is not null)
            {
                sb.Append("--").Append(_boundary).Append("\r\n");
                sb.Append("Content-Disposition: form-data; name=\"").Append(EscapeQuoted(_fileField))
                    .Append("\"; filename=\"").Append(EscapeQuoted(_fileName ?? "file.bin"))
                    .Append("\"\r\n");
                sb.Append("Content-Type: ").Append(_fileContentType ?? "application/octet-stream")
                    .Append("\r\n\r\n");
            }
            return Utf8.GetBytes(sb.ToString());
        }

        private byte[] TrailerBytes() => Utf8.GetBytes("\r\n--" + _boundary + "--\r\n");

        /// <summary>Экранирование только `"` и `\` в quoted-string + срез CR/LF (RFC 7230).</summary>
        private static string EscapeQuoted(string s)
        {
            var clean = s.Replace("\r", "").Replace("\n", "");
            return clean.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var preamble = PreambleBytes();
            await stream.WriteAsync(preamble, 0, preamble.Length).ConfigureAwait(false);
            if (_fileStream is not null)
                await _fileStream.CopyToAsync(stream).ConfigureAwait(false);
            var trailer = TrailerBytes();
            await stream.WriteAsync(trailer, 0, trailer.Length).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            var fixedLen = PreambleBytes().LongLength + TrailerBytes().LongLength;
            if (_fileStream is not null) fixedLen += _fileLength;
            length = fixedLen;
            return true;
        }
    }
}

/// <summary>Ошибка Telegram Bot API (метод + error_code + описание). Никогда не содержит токен.</summary>
public sealed class TelegramApiException : Exception
{
    public TelegramApiException(string method, int? errorCode, string description,
        int? retryAfterSeconds = null)
        : base($"Telegram API {method} failed{(errorCode is { } c ? $" ({c})" : "")}: {description}")
    {
        Method = method;
        ErrorCode = errorCode;
        Description = description;
        RetryAfterSeconds = retryAfterSeconds;
    }

    public string Method { get; }
    public int? ErrorCode { get; }

    /// <summary>Описание ошибки от Telegram (санитизировано, без токена).</summary>
    public string Description { get; }

    /// <summary>parameters.retry_after из ответа 429 — сколько секунд просит подождать API.</summary>
    public int? RetryAfterSeconds { get; }
}

/// <summary>Объект update из getUpdates.</summary>
public sealed class TelegramUpdate
{
    [JsonPropertyName("update_id")] public long UpdateId { get; set; }
    [JsonPropertyName("message")] public TelegramMessage? Message { get; set; }
    [JsonPropertyName("edited_message")] public TelegramMessage? EditedMessage { get; set; }
    [JsonPropertyName("callback_query")] public TelegramCallbackQuery? CallbackQuery { get; set; }
}

/// <summary>Нажатие inline-кнопки (callback_query из getUpdates).</summary>
public sealed class TelegramCallbackQuery
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("from")] public TelegramUser? From { get; set; }
    [JsonPropertyName("message")] public TelegramMessage? Message { get; set; }
    [JsonPropertyName("data")] public string? Data { get; set; }
}

/// <summary>Кнопка inline-клавиатуры (callback_data ≤ 64 байт UTF-8).</summary>
public sealed record TelegramInlineButton(string Text, string CallbackData);

/// <summary>Сообщение Telegram (нужные боту поля).</summary>
public sealed class TelegramMessage
{
    [JsonPropertyName("message_id")] public long MessageId { get; set; }
    [JsonPropertyName("from")] public TelegramUser? From { get; set; }
    [JsonPropertyName("chat")] public TelegramChat? Chat { get; set; }
    [JsonPropertyName("date")] public long Date { get; set; }
    [JsonPropertyName("media_group_id")] public string? MediaGroupId { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("caption")] public string? Caption { get; set; }
    [JsonPropertyName("photo")] public List<TelegramPhotoSize>? Photo { get; set; }
    [JsonPropertyName("document")] public TelegramFile? Document { get; set; }
    [JsonPropertyName("voice")] public TelegramFile? Voice { get; set; }
    [JsonPropertyName("audio")] public TelegramFile? Audio { get; set; }
    [JsonPropertyName("video")] public TelegramFile? Video { get; set; }
    [JsonPropertyName("video_note")] public TelegramFile? VideoNote { get; set; }
    // Bot API 7+: структурированный forward_origin.
    [JsonPropertyName("forward_origin")] public TelegramForwardOrigin? ForwardOrigin { get; set; }
    // Legacy-поля пересылки (Bot API ≤6 / hidden users).
    [JsonPropertyName("forward_from")] public TelegramUser? ForwardFrom { get; set; }
    [JsonPropertyName("forward_sender_name")] public string? ForwardSenderName { get; set; }
    [JsonPropertyName("forward_from_chat")] public TelegramChat? ForwardFromChat { get; set; }
}

/// <summary>Пользователь Telegram.</summary>
public sealed class TelegramUser
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("first_name")] public string? FirstName { get; set; }
    [JsonPropertyName("last_name")] public string? LastName { get; set; }
    [JsonPropertyName("username")] public string? Username { get; set; }
}

/// <summary>Чат Telegram (личка/группа/канал).</summary>
public sealed class TelegramChat
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("first_name")] public string? FirstName { get; set; }
    [JsonPropertyName("username")] public string? Username { get; set; }
}

/// <summary>Файл Telegram (voice/audio/video/document/photo size).</summary>
public class TelegramFile
{
    [JsonPropertyName("file_id")] public string FileId { get; set; } = "";
    [JsonPropertyName("file_unique_id")] public string? FileUniqueId { get; set; }
    [JsonPropertyName("file_size")] public long? FileSize { get; set; }
    [JsonPropertyName("duration")] public int? Duration { get; set; }
    [JsonPropertyName("mime_type")] public string? MimeType { get; set; }
    [JsonPropertyName("file_name")] public string? FileName { get; set; }
}

/// <summary>Размер фото (photo[] — массив размеров, последний = самый большой).</summary>
public sealed class TelegramPhotoSize : TelegramFile
{
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
}

/// <summary>Структурированный forward_origin Bot API 7+ (type: user|hidden_user|chat|channel).</summary>
public sealed class TelegramForwardOrigin
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("sender_user")] public TelegramUser? SenderUser { get; set; }
    [JsonPropertyName("sender_user_name")] public string? SenderUserName { get; set; }
    [JsonPropertyName("sender_chat")] public TelegramChat? SenderChat { get; set; }
    [JsonPropertyName("chat")] public TelegramChat? Chat { get; set; }
}
