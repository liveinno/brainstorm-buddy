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
    /// <summary>Отправить текстовый запрос основному LLM-агенту Buddy (с общим контекстом и инструментами) и вернуть ответ.</summary>
    Task<TelegramAgentReply> AskMainLlmAsync(string userText, bool syncToMainChat, CancellationToken ct);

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
