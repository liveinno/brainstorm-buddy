using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Config;
using BrainstormBuddy.Telegram;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// BB-2.54: исходящие инструменты telegram_send_* — Buddy (Main LLM и Omni) может слать
/// администратору сообщения и медиа (фото/аудио/видео/документы/голосовые) через Telegram-бота.
/// <para>Текст и подписи — обычный Markdown: сервис конвертирует в разметку по
/// TelegramConfig.ParseMode (HTML/MarkdownV2/Plain) с авто-fallback на plain text.</para>
/// <para>Гейтинг: Telegram.Enabled + BotToken + AdminUserIds + AllowMediaSend
/// (последнее — master-switch всех telegram_send_*); чужие file_path резолвятся через
/// FileRootsGuard. Живой канал — <see cref="ITelegramSendGateway"/> (App отдаёт
/// TelegramBotService); без него инструменты честно отвечают Unavailable.</para>
/// <para>Регистрация одной строкой: <c>foreach (var t in TelegramTools.CreateAll(...)) catalog.Register(t);</c></para>
/// </summary>
public static class TelegramTools
{
    /// <summary>
    /// Все telegram_send_* инструменты.
    /// <paramref name="getConfig"/> — актуальный TelegramConfig (nullable);
    /// <paramref name="getGateway"/> — живой <see cref="ITelegramSendGateway"/> (null — бот не запущен);
    /// <paramref name="getFileRoots"/> — разрешённые корни для file_path (null — только capture_screen);
    /// <paramref name="captureScreenPng"/> — снятие скриншота экрана в PNG-файл для capture_screen.
    /// </summary>
    public static IReadOnlyList<IBuddyTool> CreateAll(
        Func<TelegramConfig?> getConfig,
        Func<ITelegramSendGateway?> getGateway,
        Func<IReadOnlyList<string>>? getFileRoots = null,
        Func<CancellationToken, Task<string>>? captureScreenPng = null)
    {
        ArgumentNullException.ThrowIfNull(getConfig);
        ArgumentNullException.ThrowIfNull(getGateway);
        var support = new TelegramSendSupport(getConfig, getGateway,
            getFileRoots is null ? null : new FileRootsGuard(getFileRoots),
            captureScreenPng);
        return new IBuddyTool[]
        {
            new TelegramSendMessageTool(support),
            new TelegramSendPhotoTool(support),
            new TelegramSendAudioTool(support),
            new TelegramSendVideoTool(support),
            new TelegramSendDocumentTool(support),
            new TelegramSendVoiceTool(support),
        };
    }
}

/// <summary>Разделяемые зависимости и preflight для всех telegram_send_* инструментов.</summary>
public sealed class TelegramSendSupport
{
    private readonly Func<TelegramConfig?> _getConfig;
    private readonly Func<ITelegramSendGateway?> _getGateway;
    private readonly FileRootsGuard? _roots;
    private readonly Func<CancellationToken, Task<string>>? _captureScreen;

    public TelegramSendSupport(
        Func<TelegramConfig?> getConfig,
        Func<ITelegramSendGateway?> getGateway,
        FileRootsGuard? roots,
        Func<CancellationToken, Task<string>>? captureScreen)
    {
        _getConfig = getConfig;
        _getGateway = getGateway;
        _roots = roots;
        _captureScreen = captureScreen;
    }

    public TelegramConfig? Config => _getConfig();
    public ITelegramSendGateway? Gateway => _getGateway();
    public FileRootsGuard? Roots => _roots;
    public Func<CancellationToken, Task<string>>? CaptureScreen => _captureScreen;

    /// <summary>Проверки перед отправкой: null → готово, иначе (code, сообщение модели что включить).</summary>
    public (string Code, string Message)? Preflight()
    {
        var cfg = _getConfig();
        if (cfg is null || !cfg.Enabled)
            return ("telegram-disabled",
                "Telegram bot is disabled. Enable it in Settings → Telegram (bot token + Admin user IDs).");
        if (string.IsNullOrWhiteSpace(cfg.BotToken))
            return ("telegram-no-token",
                "Telegram bot token is empty. Set it in Settings → Telegram.");
        if (!cfg.AllowMediaSend)
            return ("telegram-media-disabled",
                "Sending to Telegram is disabled: enable 'Allow Buddy to send messages and media to Telegram' "
                + "in Settings → Telegram.");
        if (cfg.ParseAdminIds().Count == 0)
            return ("telegram-no-admins",
                "No admin user IDs configured. Add your numeric Telegram user_id in Settings → Telegram.");
        if (_getGateway() is null)
            return ("telegram-offline",
                "Telegram bot is not running (no active send gateway). Enable the bot in Settings → Telegram.");
        return null;
    }
}

/// <summary>База telegram_send_*: preflight → availability, общие парсеры аргументов.</summary>
public abstract class TelegramToolBase : BuddyToolBase
{
    protected TelegramToolBase(
        string stableId, string name, string description,
        JsonObject parametersJsonSchema, TelegramSendSupport support,
        BuddyToolRisk risk = BuddyToolRisk.Medium)
        : base(stableId, name, description, BuddyToolGroup.Web, risk, parametersJsonSchema,
            requiresConfirmation: true, limitations:
            "Telegram bot must be enabled (Settings → Telegram); sending requires AllowMediaSend; "
            + "file_path must be inside configured file roots or owner-consented")
        => Tg = support;

    protected TelegramSendSupport Tg { get; }

    public override Task<BuddyToolAvailability> CheckAvailabilityAsync(
        BuddyToolContext context, CancellationToken ct)
    {
        var p = Tg.Preflight();
        return Task.FromResult(p is null
            ? BuddyToolAvailability.Ok
            : BuddyToolAvailability.Unavailable(p.Value.Code, p.Value.Message));
    }

    /// <summary>Preflight → структурированный результат-отказ; null = всё ок, Gateway жив.</summary>
    protected BuddyToolResult? PreflightResult()
    {
        var p = Tg.Preflight();
        if (p is null) return null;
        var (code, message) = p.Value;
        return UnavailableResult(message);
    }

    internal long? PrivateRecipientForShortcut(JsonElement args)
    {
        if (args.TryGetProperty("force_split", out var split) && split.ValueKind != JsonValueKind.False) return null;
        long? target = Tg.Gateway?.LastAdminChatId;
        if (args.TryGetProperty("chat_id", out var id))
        {
            if (id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var explicitId)) return null;
            target = explicitId;
        }
        return target is > 0 && Tg.Config?.ParseAdminIds().Contains(target.Value) == true ? target : null;
    }
    /// <summary>long-аргумент (chat_id бывает > int32).</summary>
    protected static long? GetLong(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
           && args.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.Number
           && v.TryGetInt64(out var l) ? l : null;

    /// <summary>Опциональный parse_mode: null = дефолт из настроек; некорректный → ошибка.</summary>
    protected static bool TryParseMode(JsonElement args, out string? parseMode, out BuddyToolResult? error)
    {
        parseMode = null;
        error = null;
        if (TelegramMarkdownFormatter.TryNormalizeParseModeArg(
                GetString(args, "parse_mode"), out parseMode, out var err))
            return true;
        error = InvalidArgs(err ?? "invalid parse_mode");
        return false;
    }

    /// <summary>file_path через единый гард (roots/WorkspacePath) + ленивую
    /// карточку согласия владельца вне корней (BB-2.62, операция Send) →
    /// абсолютный существующий файл или отказ. Согласие применимо только если
    /// host передал FileConsentHandler в контекст вызова.</summary>
    protected async Task<(string? Path, BuddyToolResult? Error)> TryResolveFileAsync(
        JsonElement args, BuddyToolContext context, CancellationToken ct)
    {
        var raw = GetString(args, "file_path");
        if (string.IsNullOrWhiteSpace(raw))
            return (null, InvalidArgs("argument \"file_path\" is required"));
        var roots = Tg.Roots;
        if (roots is null)
        {
            return (null, UnavailableResult(
                "file_path requires configured file roots (Settings → Buddy Tools → File roots). "
                + "For a screenshot use capture_screen instead."));
        }
        var res = await FileAccessConsent.TryResolveAsync(roots, context, raw,
            BuddyFileConsentOperation.Send, Descriptor.StableId, ct).ConfigureAwait(false);
        if (!res.Ok)
            return (null, SafetyDenied("path-outside-roots", res.DenyReason,
                FileRootsSettingsTarget));
        if (!File.Exists(res.Path))
            return (null, Fail("file-not-found", "File does not exist: " + res.Path));
        return (res.Path, null);
    }

    protected static string? Str(JsonElement args, string name) => GetString(args, name);

    /// <summary>Успех-результат с resolved chat_id и именем файла.</summary>
    protected static BuddyToolResult Sent(ITelegramSendGateway gw, long? chatId, string? fileName = null)
    {
        var o = new JsonObject
        {
            ["ok"] = true,
            ["status"] = "sent",
            ["chat_id"] = chatId ?? gw.LastAdminChatId,
        };
        if (fileName is not null) o["file"] = fileName;
        return BuddyToolResult.Success(o);
    }
}

/// <summary>telegram_send_message — красиво отформатированный текст администратору.</summary>
public sealed class TelegramSendMessageTool : TelegramToolBase
{
    /// <summary>Мягкий антиспам-лимит текстовых сообщений на один запуск рутины
    /// (JobId) / один ход (TurnState) / один вызов — 3-й блокируется без force_split.</summary>
    private const int AntiSpamLimit = 2;

    private static readonly object SentCountsGate = new();
    private static readonly Dictionary<string, int> SentCounts = new(StringComparer.Ordinal);
    private static readonly ConditionalWeakTable<BuddyToolTurnState, BoxedCount> TurnSent = new();
    private sealed class BoxedCount { public int Value; }

    public TelegramSendMessageTool(TelegramSendSupport support)
        : base("telegram.send_message", "telegram_send_message",
            "Отправить текстовое сообщение в чат администратора Telegram. Формат по "
            + "умолчанию — RICH MARKDOWN (режим Rich, метод sendRichMessage — серверный "
            + "рендер Telegram, Bot API 10.4): '# Заголовок', опционально обложка "
            + "![](https://url \"подпись\"), затем '<p>Короткий тизер — 1–3 предложения "
            + "итога</p>' и '<details><summary>Читать дальше</summary>\\n\\n…подробности: "
            + "списки -/1., **жирный**, *курсив*, таблицы | a | b | (рендерятся настоящей "
            + "grid-таблицей), ссылки…\\n\\n</details>'. Если API метод не поддерживает — "
            + "авто-fallback на sendMessage/HTML (<details> → expandable blockquote). "
            + "Прочие parse_mode: HTML / MarkdownV2 (таблицы — выровненной monospace в "
            + "<pre>/```), Plain (чистый текст), Widget (настоящая <table> через sendWidget, "
            + "личные чаты). Валидные Telegram-теги <b>/<i>/<code>/<pre>/<a href>/"
            + "<blockquote>/<tg-spoiler> в тексте сохраняются, прочие — экранируются.\n\n"
            + "АНТИСПАМ-КОНТРАКТ (жёстко): собирай сводки, анализ и результаты рутин в "
            + "ОДНО сообщение, максимум 2 компактных сообщения на запуск — никакого спама "
            + "десятками подряд! 3-я и дальше отправка в том же прогоне блокируется "
            + "(tool вернёт antispam-limit); исключение — явный force_split=true только "
            + "для чанков длиннее ~32KB. Дедупликация: перед повторной отправкой уже "
            + "присланных элементов рутины (новости/акции/напоминания) помечай их "
            + "уже-отправленными через routine_seen_* инструменты — повторы не шли.",
            Schema(new JsonObject
            {
                ["text"] = Prop("string",
                    "Текст сообщения. Для режима Rich — rich markdown ('# Заголовок', "
                    + "<p>тизер</p>, <details><summary>…</summary>…</details>, списки, "
                    + "таблицы | a | b |); иначе обычный Markdown."),
                ["chat_id"] = Prop("integer", "chat_id получателя; по умолчанию — последний чат администратора."),
                ["parse_mode"] = Prop("string",
                    "Режим разметки; по умолчанию из настроек (Rich). Rich = серверный рендер "
                    + "сырого Markdown (sendRichMessage; fallback — HTML). Widget = HTML-виджет "
                    + "sendWidget с настоящими <table> (личные чаты; fallback — HTML <pre>). "
                    + "Markdown — устаревший, авто-апгрейд до MarkdownV2.",
                    "Rich", "HTML", "MarkdownV2", "Markdown", "Plain", "Widget"),
                ["force_split"] = Prop("boolean",
                    "Разрешить отправку сверх антиспам-лимита (2 сообщения на прогон). "
                    + "Использовать ТОЛЬКО для неразрывно-длинных данных > ~32KB."),
            }, "text"),
            support)
    {
    }


    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var text = GetString(arguments, "text");
        if (string.IsNullOrWhiteSpace(text))
            return InvalidArgs("argument \"text\" is required");
        if (!TryParseMode(arguments, out var parseMode, out var argErr))
            return argErr!;
        if (PreflightResult() is { } deny)
            return deny;
        var sentInRun = NoteSent(context);
        var forceSplit = GetBool(arguments, "force_split");
        if (sentInRun >= AntiSpamLimit && !forceSplit)
        {
            return BuddyToolResult.Success(new JsonObject
            {
                ["ok"] = false,
                ["status"] = "antispam-limit",
                ["reason"] = $"anti-spam contract: уже отправлено {sentInRun} сообщения "
                             + $"в этом запуске — объедините текст в 1–2 компактных "
                             + "сообщения; force_split=true только для неразрывно-длинных "
                             + "данных > ~32KB",
            });
        }
        var gw = Tg.Gateway!;
        var recipient = context.PrivateTelegramRecipient ?? GetLong(arguments, "chat_id");
        if (context.PrivateTelegramRecipient is { } pinned && Tg.Config?.ParseAdminIds().Contains(pinned) != true)
            return SafetyDenied("telegram-admin-changed", "The administrator changed. Request delivery again.");
        try
        {
            await gw.SendFormattedTextToAdminAsync(text, recipient, parseMode, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail("telegram-send-failed", "Telegram send failed: " + ex.Message);
        }
        return Sent(gw, recipient);
    }

    /// <summary>Учёт отправки: вернуть ПРЕДЫДУЩЕЕ число сообщений в рамках ключа
    /// (JobId рутины → объект хода TurnState → CallId). Работает и в песочнице тестов.</summary>
    internal static int NoteSent(BuddyToolContext context)
    {
        var jobId = context.Origin?.JobId;
        if (!string.IsNullOrEmpty(jobId))
        {
            lock (SentCountsGate)
            {
                SentCounts.TryGetValue(jobId, out var n);
                SentCounts[jobId] = n + 1;
                return n;
            }
        }
        if (context.TurnState is { } ts)
        {
            var c = TurnSent.GetValue(ts, static _ => new BoxedCount());
            var prev = c.Value;
            c.Value++;
            return prev;
        }
        lock (SentCountsGate)
        {
            var key = "call:" + (context.CallId ?? "");
            SentCounts.TryGetValue(key, out var n);
            SentCounts[key] = n + 1;
            return n;
        }
    }
}

/// <summary>telegram_send_photo — картинка по file_path или свежий скриншот экрана.</summary>
public sealed class TelegramSendPhotoTool : TelegramToolBase
{
    private static readonly HashSet<string> PhotoExts = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".webp", ".bmp" };

    public TelegramSendPhotoTool(TelegramSendSupport support)
        : base("telegram.send_photo", "telegram_send_photo",
            "Отправить изображение в Telegram-чат администратора: файл по file_path "
            + "(png/jpg/jpeg/webp/bmp внутри file roots) ИЛИ свежий скриншот экрана "
            + "(capture_screen=true). Для снимка браузера передай capture_id из результата browser_screenshot. Для последнего снимка можно передать browser_capture=true. Не ищи снимки в Pictures и не запускай shell. Подпись caption — Markdown.",
            Schema(new JsonObject
            {
                ["browser_capture"] = Prop("boolean", "Send the latest browser_screenshot from this request; no file_path or desktop capture."),
                ["capture_id"] = Prop("string", "Exact capture_id returned by browser_screenshot in this task. Use this for albums and earlier captures."),
                ["file_path"] = Prop("string", "Путь к файлу изображения (внутри file roots). "
                    + "Не нужен при capture_screen=true."),
                ["capture_screen"] = Prop("boolean", "Снять и отправить скриншот экрана сейчас "
                    + "(игнорирует file_path)."),
                ["caption"] = Prop("string", "Подпись к изображению (Markdown)."),
                ["chat_id"] = Prop("integer", "chat_id получателя; по умолчанию — чат администратора."),
            }),
            support)
    {
    }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        if (PreflightResult() is { } deny)
            return deny;
        var gw = Tg.Gateway!;
        var chatId = context.PrivateTelegramRecipient ?? GetLong(arguments, "chat_id");
        if (context.PrivateTelegramRecipient is { } recipient && Tg.Config?.ParseAdminIds().Contains(recipient) != true)
            return SafetyDenied("telegram-admin-changed", "The administrator changed. Request delivery again.");
        var caption = GetString(arguments, "caption");

        string path;
        var captureReceipt = context.TurnState?.ResolveCapture(arguments);
        if (context.PrivateTelegramRecipient.HasValue && captureReceipt == null)
            return SafetyDenied("capture-expired", "Take a new browser screenshot before sending the photo.");
        if (captureReceipt != null || GetBool(arguments, "browser_capture") || arguments.TryGetProperty("capture_id", out _))
        {
            if (captureReceipt == null || GetBool(arguments, "capture_screen"))
                return InvalidArgs("Take a browser_screenshot in this request first. Do not mix screenshot sources.");
            var temp = Path.Combine(Path.GetTempPath(), $"buddy-capture-{Guid.NewGuid():N}.png");
            try
            {
                await File.WriteAllBytesAsync(temp, captureReceipt.Png, ct).ConfigureAwait(false);
                await gw.SendMediaToAdminAsync(TelegramMediaKind.Photo, temp, caption, chatId, ct: ct).ConfigureAwait(false);
                return Sent(gw, chatId, Path.GetFileName(captureReceipt.Path));
            }
            finally { File.Delete(temp); }
        }
        if (GetBool(arguments, "capture_screen"))
        {
            var capture = Tg.CaptureScreen;
            if (capture is null)
                return UnavailableResult("Screen capture is not available for this tool (host did not provide it).");
            try
            {
                path = await capture(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return Fail("screen-capture-failed", "Screen capture failed: " + ex.Message);
            }
        }
        else
        {
            var (resolved, fileErr) = await TryResolveFileAsync(arguments, context, ct)
                .ConfigureAwait(false);
            if (fileErr != null)
                return fileErr;
            path = resolved!;
            if (!PhotoExts.Contains(Path.GetExtension(path)))
                return InvalidArgs("file_path is not a supported image "
                    + "(png/jpg/jpeg/webp/bmp): " + Path.GetFileName(path)
                    + " — use telegram_send_document for other formats");
        }

        try
        {
            await gw.SendMediaToAdminAsync(TelegramMediaKind.Photo, path, caption, chatId, ct: ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail("telegram-send-failed", "Telegram sendPhoto failed: " + ex.Message);
        }
        return Sent(gw, chatId, Path.GetFileName(path));
    }
}

/// <summary>База медиа-инструментов file_path + caption (+chat_id) → SendMediaToAdminAsync.</summary>
public abstract class TelegramSendFileToolBase : TelegramToolBase
{
    protected TelegramSendFileToolBase(
        string stableId, string name, string description,
        JsonObject parametersJsonSchema, TelegramSendSupport support, TelegramMediaKind kind)
        : base(stableId, name, description, parametersJsonSchema, support)
        => Kind = kind;

    protected TelegramMediaKind Kind { get; }

    /// <summary>Доп. аргументы конкретного типа (title/performer/supports_streaming).</summary>
    protected virtual (string? Title, string? Performer, bool Streaming) ReadMediaArgs(JsonElement args)
        => (null, null, true);

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        if (PreflightResult() is { } deny)
            return deny;
        var (path, fileErr) = await TryResolveFileAsync(arguments, context, ct)
            .ConfigureAwait(false);
        if (fileErr != null)
            return fileErr;
        var (title, performer, streaming) = ReadMediaArgs(arguments);
        var gw = Tg.Gateway!;
        var chatId = GetLong(arguments, "chat_id");
        try
        {
            await gw.SendMediaToAdminAsync(Kind, path!, GetString(arguments, "caption"),
                chatId, title, performer, streaming, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail("telegram-send-failed", $"Telegram {Kind} send failed: " + ex.Message);
        }
        return Sent(gw, chatId, Path.GetFileName(path));
    }
}

/// <summary>telegram_send_audio — аудиотрек с метаданными title/performer.</summary>
public sealed class TelegramSendAudioTool : TelegramSendFileToolBase
{
    private static readonly HashSet<string> AudioExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".wav", ".ogg", ".oga", ".opus", ".m4a", ".flac", ".aac", ".wma" };

    public TelegramSendAudioTool(TelegramSendSupport support)
        : base("telegram.send_audio", "telegram_send_audio",
            "Отправить аудиофайл в Telegram-чат администратора (mp3/wav/ogg/m4a/flac/aac и др.) "
            + "по file_path. Показывается встроенным плеером; caption/title/performer — Markdown/текст.",
            Schema(new JsonObject
            {
                ["file_path"] = Prop("string", "Путь к аудиофайлу (внутри file roots)."),
                ["caption"] = Prop("string", "Подпись (Markdown)."),
                ["title"] = Prop("string", "Название трека (отображается в плеере)."),
                ["performer"] = Prop("string", "Исполнитель (отображается в плеере)."),
                ["chat_id"] = Prop("integer", "chat_id получателя; по умолчанию — чат администратора."),
            }, "file_path"),
            support, TelegramMediaKind.Audio)
    {
    }

    protected override (string? Title, string? Performer, bool Streaming) ReadMediaArgs(JsonElement args)
        => (Str(args, "title"), Str(args, "performer"), true);

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        if (arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("file_path", out var fp)
            && fp.ValueKind == JsonValueKind.String
            && !AudioExts.Contains(Path.GetExtension(fp.GetString() ?? "")))
        {
            return InvalidArgs("file_path is not a supported audio file "
                + "(mp3/wav/ogg/m4a/flac/aac/wma): " + Path.GetFileName(fp.GetString())
                + " — use telegram_send_document for other formats");
        }
        return await base.ExecuteAsync(arguments, context, ct).ConfigureAwait(false);
    }
}

/// <summary>telegram_send_video — видеофайл (плеер + supports_streaming).</summary>
public sealed class TelegramSendVideoTool : TelegramSendFileToolBase
{
    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mov", ".mkv", ".webm", ".avi", ".m4v", ".ts" };

    public TelegramSendVideoTool(TelegramSendSupport support)
        : base("telegram.send_video", "telegram_send_video",
            "Отправить видеофайл в Telegram-чат администратора (mp4/mov/mkv/webm/avi) по file_path. "
            + "supports_streaming=true (default) — проигрывание прямо в чате.",
            Schema(new JsonObject
            {
                ["file_path"] = Prop("string", "Путь к видеофайлу (внутри file roots)."),
                ["caption"] = Prop("string", "Подпись (Markdown)."),
                ["supports_streaming"] = Prop("boolean", "Разрешить стриминг в клиенте (default true)."),
                ["chat_id"] = Prop("integer", "chat_id получателя; по умолчанию — чат администратора."),
            }, "file_path"),
            support, TelegramMediaKind.Video)
    {
    }

    protected override (string? Title, string? Performer, bool Streaming) ReadMediaArgs(JsonElement args)
        => (null, null, GetBool(args, "supports_streaming", fallback: true));

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        if (arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("file_path", out var fp)
            && fp.ValueKind == JsonValueKind.String
            && !VideoExts.Contains(Path.GetExtension(fp.GetString() ?? "")))
        {
            return InvalidArgs("file_path is not a supported video file "
                + "(mp4/mov/mkv/webm/avi/m4v/ts): " + Path.GetFileName(fp.GetString())
                + " — use telegram_send_document for other formats");
        }
        return await base.ExecuteAsync(arguments, context, ct).ConfigureAwait(false);
    }
}

/// <summary>telegram_send_document — любой файл как документ (pdf/docx/zip/код/логи).</summary>
public sealed class TelegramSendDocumentTool : TelegramSendFileToolBase
{
    public TelegramSendDocumentTool(TelegramSendSupport support)
        : base("telegram.send_document", "telegram_send_document",
            "Отправить произвольный файл как документ в Telegram-чат администратора "
            + "(PDF, DOCX, ZIP, код, логи, выгрузки — любой тип) по file_path с подписью caption.",
            Schema(new JsonObject
            {
                ["file_path"] = Prop("string", "Путь к файлу (внутри file roots)."),
                ["caption"] = Prop("string", "Подпись (Markdown)."),
                ["chat_id"] = Prop("integer", "chat_id получателя; по умолчанию — чат администратора."),
            }, "file_path"),
            support, TelegramMediaKind.Document)
    {
    }
}

/// <summary>telegram_send_voice — голосовое-кружок (.ogg opus; прочее уходит документом).</summary>
public sealed class TelegramSendVoiceTool : TelegramSendFileToolBase
{
    public TelegramSendVoiceTool(TelegramSendSupport support)
        : base("telegram.send_voice", "telegram_send_voice",
            "Отправить голосовое сообщение (кружок с волной) в Telegram-чат администратора. "
            + "Telegram требует .ogg (opus): файл с другим расширением будет отправлен документом.",
            Schema(new JsonObject
            {
                ["file_path"] = Prop("string", "Путь к .ogg/.opus файлу (внутри file roots)."),
                ["caption"] = Prop("string", "Подпись (Markdown)."),
                ["chat_id"] = Prop("integer", "chat_id получателя; по умолчанию — чат администратора."),
            }, "file_path"),
            support, TelegramMediaKind.Voice)
    {
    }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        if (arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("file_path", out var fp)
            && fp.ValueKind == JsonValueKind.String)
        {
            var ext = Path.GetExtension(fp.GetString() ?? "");
            if (!ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".opus", StringComparison.OrdinalIgnoreCase))
                return InvalidArgs("sendVoice requires .ogg/.opus audio (Telegram limitation). "
                    + "For " + (ext.Length > 0 ? ext : "this file") + " use telegram_send_audio or telegram_send_document.");
        }
        return await base.ExecuteAsync(arguments, context, ct).ConfigureAwait(false);
    }
}
