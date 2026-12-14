namespace BrainstormBuddy.Telegram;

/// <summary>Снимок состояния Telegram-бота для UI настроек и логов.</summary>
public sealed record TelegramBotStatus(
    bool IsRunning,
    string State,
    string? BotUsername,
    string? LastError,
    long ProcessedUpdates,
    DateTimeOffset? LastActivityUtc);

/// <summary>Информация о боте из Telegram getMe.</summary>
public sealed record TelegramBotIdentity(
    long Id,
    string Username,
    string FirstName);

/// <summary>
/// Скрытый под спойлером блок контента (транскрипт/превью источника).
/// В Telegram уходит сворачиваемой разметкой (expandable blockquote для HTML/
/// MarkdownV2, &lt;details&gt; для Rich); в главном чате Buddy рендерится
/// свёрнутым блоком «▸ Title» через QaPair.TelegramSpoilers.
/// </summary>
public sealed record TelegramSpoilerBlock(string Title, string Text);

/// <summary>
/// Текст одного элемента синхронизированной пачки пересланных ([k] внутри
/// ОДНОГО сообщения чата — не путать с абсолютным номером сообщения).
/// В промпт/архив идёт усечённая сборка (BatchItemMaxChars на элемент,
/// BatchPromptMaxChars на пачку); полный текст живёт отдельно в контексте
/// встречи и читается инструментом chat_read_messages?telegram_item=k.
/// Слишком длинные оригиналы сбрасываются в файл источников встречи:
/// <see cref="FileName"/> + честная <see cref="TotalChars"/> — потеря явная,
/// дочитывание идёт постранично из файла.
/// </summary>
public sealed record TelegramBatchItemText(
    /// <summary>Индекс элемента пачки [k] (1-based, как в промпте сводки).</summary>
    int ItemIndex,
    /// <summary>Человеческая метка элемента: «[k] вид · автор · HH:mm».</summary>
    string Label,
    /// <summary>Текст, держимый в памяти: полный оригинал ИЛИ голова при сбросе в файл.</summary>
    string FullText)
{
    /// <summary>Истинная длина оригинала в символах; 0 → равна FullText.Length
    /// (формат умеренных пачек не меняется). &gt; FullText.Length — текст сброшен
    /// в файл (<see cref="FileName"/>): потеря обозначена, не замаскирована.</summary>
    public int TotalChars { get; init; }

    /// <summary>Имя файла с ПОЛНЫМ оригиналом в каталоге источников контекста
    /// встречи (только имя файла, не путь); null — весь текст в <see cref="FullText"/>.</summary>
    public string? FileName { get; init; }
}

/// <summary>
/// Запрос к основному LLM-агенту Buddy из Telegram-канала.
/// <paramref name="Spoilers"/>: скрытые блоки, привязанные к этому ходу — хост
/// показывает их свёрнутыми в главном чате; промпт LLM их не дублирует
/// (содержимое уже входит в <paramref name="Text"/> при необходимости).
/// <paramref name="BatchId"/>/<paramref name="BatchSources"/>: для ask «общая
/// сводка пачки» — id пачки и ПОЛНЫЕ тексты её элементов; хост архивирует их
/// в контексте встречи отдельно от усечённого промпта (адресное дочитывание
/// через chat_read_messages?telegram_item). Не является частью <paramref name="Text"/>.
/// </summary>
public sealed record TelegramAskRequest(
    string Text,
    bool SyncToMainChat,
    bool UntrustedContent = false,
    IReadOnlyList<TelegramSpoilerBlock>? Spoilers = null,
    string? BatchId = null,
    IReadOnlyList<TelegramBatchItemText>? BatchSources = null)
{
    /// <summary>Direct text from an authenticated admin's private bot chat, not forwarded content.</summary>
    public bool IsPrivateAdminText { get; init; }
}

/// <summary>Результат обработки сообщения основным LLM-агентом Buddy для отправки обратно в Telegram.</summary>
public sealed record TelegramAgentReply(
    string Text,
    IReadOnlyList<string>? AttachedImagePaths = null,
    string? Error = null);

/// <summary>
/// Хост-адаптер между TelegramBotService (Core) и WPF-приложением Buddy (App).
/// Инкапсулирует вызов основного LLM-агента (с общим контекстом главного чата),
/// скриншот экрана, список окон, сброс чата и встроенную транскрибацию аудио.
/// </summary>
public interface ITelegramBuddyHost
{
    /// <summary>Отправить запрос основному LLM-агенту Buddy (с общим контекстом и инструментами) и вернуть ответ.</summary>
    Task<TelegramAgentReply> AskMainLlmAsync(TelegramAskRequest request, CancellationToken ct);

    /// <summary>Отправить изображение (с опциональным вопросом) основному LLM-агенту Buddy и вернуть ответ.</summary>
    Task<TelegramAgentReply> AskMainLlmWithImageAsync(string imagePath, string? prompt, bool syncToMainChat, CancellationToken ct);

    /// <summary>Снять PNG-скриншот экрана в локальный файл (caller удаляет или переиспользует temp).</summary>
    Task<string> CaptureScreenPngAsync(CancellationToken ct);

    /// <summary>Краткий статус Buddy (активные режимы, модель, окно, аудио/Omni).</summary>
    Task<string> GetStatusSummaryAsync(CancellationToken ct);

    /// <summary>Список видимых окон Windows для команды /windows.</summary>
    Task<string> GetWindowsSummaryAsync(CancellationToken ct);

    /// <summary>Сбросить текущий диалог (как «Новый чат» в Buddy).</summary>
    Task ResetMainChatAsync(CancellationToken ct);

    /// <summary>Распознать аудио/голосовое/видео встроенным пайплайном Buddy (ffmpeg + GigaAM/Whisper/Cloud).</summary>
    Task<BrainstormBuddy.Tools.Host.BuddyMediaTranscribeResult> TranscribeAudioFileAsync(
        string localFilePath,
        string? engineChoice,
        CancellationToken ct);
}

/// <summary>Тип медиавложения для отправки из Buddy в Telegram.</summary>
public enum TelegramMediaKind
{
    /// <summary>sendPhoto (png/jpg/webp и др.).</summary>
    Photo,
    /// <summary>sendAudio (mp3/m4a/flac/wav и др., с title/performer).</summary>
    Audio,
    /// <summary>sendVideo (mp4/mov/mkv/webm и др., supports_streaming).</summary>
    Video,
    /// <summary>sendDocument (любой файл как документ).</summary>
    Document,
    /// <summary>sendVoice (кружок-голосовое; Telegram требует .ogg opus).</summary>
    Voice,
}

/// <summary>Фактически использованный путь отправки текстового сообщения.</summary>
public enum TelegramSendMode
{
    /// <summary>sendRichMessage — серверный рендер rich_message.markdown (Bot API 10.4).</summary>
    Rich,
    /// <summary>sendMessage с parse_mode=HTML (запрошен режим HTML/MarkdownV2-конвейер).</summary>
    Html,
    /// <summary>Запрошен sendRichMessage, но API его отклонил — сообщение ушло sendMessage/HTML.</summary>
    HtmlFallback,
    /// <summary>Сообщение ушло чистым текстом без разметки.</summary>
    Plain,
}

/// <summary>
/// Структурированный итог отправки сообщения (sendRichMessage/sendMessage):
/// ok, message_id, какой режим реально сработал и почему был fallback.
/// Исключений нет — ошибки возвращаются полями, чтобы вызывающий код логировал факт.
/// </summary>
public sealed record TelegramSendResult(
    bool Ok,
    long? MessageId = null,
    TelegramSendMode ModeUsed = TelegramSendMode.Html,
    string? FallbackReason = null,
    string? Error = null)
{
    /// <summary>true — API отклонил основной метод и сообщение ушло запасным путём.</summary>
    public bool UsedFallback => ModeUsed is TelegramSendMode.HtmlFallback;
}

/// <summary>
/// Узкий фасад отправки в Telegram для Buddy-инструментов (telegram_send_*).
/// Реализуется <see cref="TelegramBotService"/>; хост отдаёт его в Core-инструменты,
/// чтобы модель могла слать сообщения/медиа администратору из главного чата и Omni.
/// Все методы потокобезопасны относительно вызовов из диспетчера инструментов.
/// </summary>
public interface ITelegramSendGateway
{
    /// <summary>
    /// Последний активный chat_id администратора (из входящих сообщений).
    /// Если бот ещё ничего не получал — первый id из белого списка AdminUserIds
    /// (в личке Telegram chat_id == user_id). null, если белый список пуст.
    /// </summary>
    long? LastAdminChatId { get; }

    /// <summary>
    /// Отправить администратору текст. <paramref name="text"/> — обычный Markdown;
    /// <paramref name="parseMode"/> null → режим из настроек Telegram (по умолчанию Rich —
    /// sendRichMessage с прозрачным fallback на sendMessage/HTML).
    /// </summary>
    Task SendFormattedTextToAdminAsync(string text, long? chatId = null, string? parseMode = null,
        CancellationToken ct = default);

    /// <summary>
    /// Отправить администратору локальный файл как медиа заданного типа.
    /// <paramref name="caption"/> — Markdown; <paramref name="chatId"/> null → LastAdminChatId;
    /// <paramref name="title"/>/<paramref name="performer"/> учитываются только для Audio.
    /// Бросает TelegramApiException/InvalidOperationException при ошибках.
    /// </summary>
    Task SendMediaToAdminAsync(TelegramMediaKind kind, string filePath, string? caption = null,
        long? chatId = null, string? title = null, string? performer = null,
        bool supportsStreaming = true, CancellationToken ct = default);
}
