using System.Text;
using BrainstormBuddy.Config;

namespace BrainstormBuddy.Telegram;

/// <summary>
/// Фоновый Telegram-бот (long-polling): команды /status /screen /windows /new,
/// текст/фото/документы → основной LLM-агент Buddy, голосовые/аудио/видео →
/// встроенная транскрибация (с детектом пересланных через forward_origin и
/// legacy-поля) + контекстный разбор. Доступ строго по белому списку AdminUserIds.
/// Исходящие ответы рендерятся Markdown → Telegram-разметку по TelegramConfig.ParseMode
/// (HTML/MarkdownV2/Plain) через <see cref="TelegramMarkdownFormatter"/> с авто-fallback
/// на plain text при отказе Telegram. Реализует <see cref="ITelegramSendGateway"/> —
/// фасад для Buddy-инструментов telegram_send_*.
/// </summary>
public sealed class TelegramBotService : IDisposable, ITelegramSendGateway
{
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    private const int MaxTextPreviewBytes = 16 * 1024;

    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif" };

    private static readonly HashSet<string> AudioVideoExts = new(StringComparer.OrdinalIgnoreCase)
        { ".ogg", ".oga", ".opus", ".mp3", ".wav", ".m4a", ".flac", ".aac", ".wma",
          ".mp4", ".mkv", ".mov", ".webm", ".avi" };

    private static readonly HashSet<string> TextPreviewExts = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".md", ".csv", ".json", ".log", ".xml", ".yaml", ".yml", ".ini", ".cs", ".py", ".js", ".ts" };

    private readonly TelegramConfig _config;
    private readonly ITelegramBuddyHost _host;
    private readonly TelegramBotApiClient _api;
    private readonly Action<string, string>? _log;
    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private string _state = "Stopped";
    private string? _botUsername;
    private string? _lastError;
    private long _processedUpdates;
    private DateTimeOffset? _lastActivityUtc;
    private bool _disposed;
    private long _lastAdminChatId; // Interlocked: 0 = ещё не видели сообщений

    /// <summary>
    /// Мост к Пространствам/тредам Buddy (BB-083): команды /space /threads, новый тред
    /// в активном пространстве, чипы пространства в /status. Подключает хост (App.Telegram.cs);
    /// null — бот работает в прежнем режиме «один главный чат».
    /// </summary>
    public ITelegramSpacesBridge? Spaces { get; set; }

    public TelegramBotService(
        TelegramConfig config, ITelegramBuddyHost host,
        HttpClient? httpClient = null, Action<string, string>? log = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _log = log;
        _api = new TelegramBotApiClient(config.BotToken, httpClient,
            (level, msg) => log?.Invoke(level, $"[Telegram] {msg}"));
    }

    /// <summary>Изменение состояния бота (для UI настроек).</summary>
    public event Action<TelegramBotStatus>? StatusChanged;

    /// <summary>Текущий снимок состояния.</summary>
    public TelegramBotStatus GetStatus()
    {
        lock (_sync)
        {
            return new TelegramBotStatus(
                _worker is { IsCompleted: false },
                _state,
                _botUsername,
                _lastError,
                _processedUpdates,
                _lastActivityUtc);
        }
    }

    /// <summary>Запускает фоновый polling-цикл (идемпотентно).</summary>
    public void Start()
    {
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(TelegramBotService));
            if (_worker is { IsCompleted: false }) return;
            _cts = new CancellationTokenSource();
            _worker = Task.Run(() => PollLoopAsync(_cts.Token));
        }
    }

    /// <summary>Останавливает polling и ждёт завершения цикла.</summary>
    public async Task StopAsync()
    {
        Task? worker;
        lock (_sync)
        {
            worker = _worker;
            _cts?.Cancel();
        }
        if (worker is null) return;
        try { await worker.ConfigureAwait(false); }
        catch (OperationCanceledException) { /* штатная остановка */ }
        finally
        {
            lock (_sync) { _state = "Stopped"; _worker = null; _cts?.Dispose(); _cts = null; }
            Emit();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { /* ignore */ }
        try { _worker?.Wait(TimeSpan.FromSeconds(10)); } catch { /* ignore */ }
        _cts?.Dispose();
        _api.Dispose();
    }

    // ---------- polling ----------

    private async Task PollLoopAsync(CancellationToken ct)
    {
        SetState("Starting");
        try
        {
            var me = await _api.GetMeAsync(ct).ConfigureAwait(false);
            _botUsername = me.Username;
            _lastError = null;
            SetState("Running");
            Log("Info", $"Бот @{me.Username} запущен (long-polling)");
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            Log("Error", $"getMe не удался: {ex.Message}");
            SetState("Error");
            return;
        }

        long? offset = null;
        var backoff = MinBackoff;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var updates = await _api.GetUpdatesAsync(
                    offset, Math.Clamp(_config.PollTimeoutSeconds, 5, 50), ct).ConfigureAwait(false);
                backoff = MinBackoff;
                foreach (var u in updates)
                {
                    offset = u.UpdateId + 1;
                    await ProcessUpdateAsync(u, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                Log("Warn", $"Ошибка polling: {ex.Message} — повтор через {backoff.TotalSeconds:0}с");
                Emit();
                try { await Task.Delay(backoff, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
            }
        }
    }

    // ---------- dispatch ----------

    /// <summary>Обрабатывает один update (виден и тестам — можно гонять без HTTP-polling).</summary>
    public async Task ProcessUpdateAsync(TelegramUpdate update, CancellationToken ct = default)
    {
        var msg = update.Message ?? update.EditedMessage;
        var cb = update.CallbackQuery;
        if (cb is null && msg?.Chat is null) return;
        var chatId = msg?.Chat?.Id ?? cb?.Message?.Chat?.Id ?? 0;
        var userId = cb?.From?.Id ?? msg?.From?.Id ?? 0;
        try
        {
            var admins = _config.ParseAdminIds();
            if (admins.Count == 0 || !admins.Contains(userId))
            {
                Log("Warn", $"Отклонён неавторизованный user_id={userId}");
                if (cb is not null)
                {
                    // Отвечаем на callback (гасим «часики») и шлём отказ в чат.
                    try { await _api.AnswerCallbackQueryAsync(cb.Id, "⛔ Доступ запрещён", ct).ConfigureAwait(false); }
                    catch { /* не блокируемся */ }
                }
                try
                {
                    await SendFormattedAsync(chatId,
                        "⛔ Доступ запрещён. Ваш user_id не входит в белый список администраторов Buddy.",
                        msg?.MessageId ?? 0, ct).ConfigureAwait(false);
                }
                catch { /* не блокируемся на недоступном чате */ }
                return;
            }
            Interlocked.Exchange(ref _lastAdminChatId, chatId);
            if (cb is not null)
                await HandleCallbackAsync(cb, chatId, ct).ConfigureAwait(false);
            else
                await DispatchAsync(msg!, chatId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Log("Error", $"Ошибка обработки update {update.UpdateId}: {ex.Message}");
            _lastError = ex.Message;
            Emit();
            try { await SendFormattedAsync(chatId, $"⚠️ Ошибка: {ex.Message}", msg?.MessageId ?? 0, ct).ConfigureAwait(false); }
            catch { /* не блокируемся */ }
        }
        finally
        {
            lock (_sync) { _processedUpdates++; _lastActivityUtc = DateTimeOffset.UtcNow; }
            Emit();
        }
    }

    private async Task DispatchAsync(TelegramMessage msg, long chatId, CancellationToken ct)
    {
        var text = msg.Text ?? "";
        if (text.StartsWith('/'))
        {
            await HandleCommandAsync(msg, chatId, ct).ConfigureAwait(false);
            return;
        }
        if (msg.Photo is { Count: > 0 })
        {
            await HandlePhotoAsync(msg, chatId, ct).ConfigureAwait(false);
            return;
        }
        if (msg.Voice is not null || msg.Audio is not null || msg.VideoNote is not null || msg.Video is not null)
        {
            await HandleAudioAsync(msg, chatId, msg.Voice ?? msg.Audio ?? msg.VideoNote ?? msg.Video!, ct)
                .ConfigureAwait(false);
            return;
        }
        if (msg.Document is { } doc)
        {
            var ext = ExtOf(doc.FileName);
            if (ImageExts.Contains(ext))
            {
                await HandleImageDocumentAsync(msg, chatId, doc, ct).ConfigureAwait(false);
                return;
            }
            if (AudioVideoExts.Contains(ext)
                || (doc.MimeType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ?? false)
                || (doc.MimeType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                await HandleAudioAsync(msg, chatId, doc, ct).ConfigureAwait(false);
                return;
            }
            await HandleOtherDocumentAsync(msg, chatId, doc, ct).ConfigureAwait(false);
            return;
        }
        if (!string.IsNullOrWhiteSpace(text))
        {
            await HandleTextAsync(text, chatId, msg.MessageId, ct).ConfigureAwait(false);
        }
    }

    // ---------- commands ----------

    private async Task HandleCommandAsync(TelegramMessage msg, long chatId, CancellationToken ct)
    {
        var raw = (msg.Text ?? "").Trim();
        var space = raw.IndexOf(' ');
        var command = (space > 0 ? raw[..space] : raw);
        var at = command.IndexOf('@');
        if (at > 0) command = command[..at];
        var args = space > 0 ? raw[(space + 1)..].Trim() : "";

        switch (command.ToLowerInvariant())
        {
            case "/start":
            case "/help":
                await SendFormattedAsync(chatId, HelpText(), msg.MessageId, ct).ConfigureAwait(false);
                break;

            case "/status":
                var summary = await _host.GetStatusSummaryAsync(ct).ConfigureAwait(false);
                if (Spaces is { } statusBridge)
                {
                    var spaceStatus = await statusBridge.GetActiveSpaceStatusAsync(ct).ConfigureAwait(false);
                    var sb = new StringBuilder("📊 Статус Buddy:\n").Append(summary)
                        .Append("\n\n🗂 Пространство: **").Append(spaceStatus.Name).Append("**")
                        .Append(" · Маршрутизация: ").Append(RoutingModeLabel(spaceStatus.RoutingMode));
                    if (!string.IsNullOrWhiteSpace(spaceStatus.ThreadTitle))
                        sb.Append("\n🧵 Тред: ").Append(spaceStatus.ThreadTitle);
                    await SendFormattedAsync(chatId, sb.ToString(), msg.MessageId, ct).ConfigureAwait(false);
                }
                else
                {
                    await SendFormattedAsync(chatId, $"📊 Статус Buddy:\n{summary}", msg.MessageId, ct)
                        .ConfigureAwait(false);
                }
                break;

            case "/windows":
                var windows = await _host.GetWindowsSummaryAsync(ct).ConfigureAwait(false);
                await SendFormattedAsync(chatId, $"🪟 Окна:\n{windows}", msg.MessageId, ct)
                    .ConfigureAwait(false);
                break;

            case "/space":
            case "/spaces":
                await HandleSpaceCommandAsync(chatId, msg.MessageId, ct).ConfigureAwait(false);
                break;

            case "/threads":
                await HandleThreadsCommandAsync(chatId, msg.MessageId, ct).ConfigureAwait(false);
                break;

            case "/new":
            case "/reset":
                if (Spaces is { } newBridge)
                {
                    // BB-083: /new создаёт чистый тред в активном пространстве.
                    var st = await newBridge.GetActiveSpaceStatusAsync(ct).ConfigureAwait(false);
                    var thread = await newBridge.CreateNewThreadAsync(st.ProjectId, ct).ConfigureAwait(false);
                    var spaceName = string.IsNullOrWhiteSpace(thread.SpaceName) ? st.Name : thread.SpaceName;
                    await SendFormattedAsync(chatId,
                        $"🧵 Новый тред «{thread.Title}» создан в пространстве **{spaceName}**.",
                        msg.MessageId, ct).ConfigureAwait(false);
                }
                else
                {
                    await _host.ResetMainChatAsync(ct).ConfigureAwait(false);
                    await SendFormattedAsync(chatId, "🧹 Диалог Buddy сброшен — начат новый чат.",
                        msg.MessageId, ct).ConfigureAwait(false);
                }
                break;

            case "/screen":
            case "/screenshot":
                await _api.SendChatActionAsync(chatId, "upload_photo", ct).ConfigureAwait(false);
                var png = await _host.CaptureScreenPngAsync(ct).ConfigureAwait(false);
                var caption = string.IsNullOrEmpty(args) ? "📸 Скриншот экрана" : args;
                var (capFmt, capPm) = FormatCaption(caption);
                await _api.SendPhotoAsync(chatId, png, capFmt, msg.MessageId, ct, parseMode: capPm)
                    .ConfigureAwait(false);
                if (!string.IsNullOrEmpty(args))
                {
                    await _api.SendChatActionAsync(chatId, "typing", ct).ConfigureAwait(false);
                    var reply = await _host.AskMainLlmWithImageAsync(
                        png, args, _config.SyncWithMainChat, ct).ConfigureAwait(false);
                    await SendReplyAsync(chatId, reply, msg.MessageId, ct).ConfigureAwait(false);
                }
                break;

            default:
                await SendFormattedAsync(chatId,
                    "❓ Неизвестная команда. Введите /help для списка команд.", msg.MessageId, ct)
                    .ConfigureAwait(false);
                break;
        }
    }

    private static string HelpText() => """
        🤖 BrainstormBuddy — удалённое управление ассистентом.

        Команды:
        /status — краткий статус Buddy (режимы, модель, окно, активное пространство)
        /space — выбор Пространства и режим маршрутизации (Авто/Закреплено)
        /threads — недавние треды активного пространства (вернуться в тред)
        /new — новый тред в активном пространстве (без Пространств — сброс диалога)
        /screen [вопрос] — скриншот экрана (+ ответ LLM по скриншоту)
        /windows — список видимых окон Windows
        /help — эта справка

        Сообщения:
        • Текст — вопрос основному LLM-агенту Buddy (общий контекст чата)
        • Фото / картинка-документ — анализ изображения (caption = вопрос)
        • Голосовое / аудио / кружок — транскрибация встроенным STT, затем ответ агента
        • Пересланное голосовое — транскрипт + разбор сути и помощь с ответом
        • Файл (.txt/.md/.pdf/.docx/…) — содержимое передаётся агенту (для небольших текстовых — с превью)
        """;

    // ---------- spaces & inline callbacks (BB-083) ----------

    /// <summary>Маршрутизация callback_query от inline-кнопок (префикс-схема data).</summary>
    private async Task HandleCallbackAsync(TelegramCallbackQuery cb, long chatId, CancellationToken ct)
    {
        var data = cb.Data ?? "";
        var bridge = Spaces;
        if (bridge is null)
        {
            await AnswerSafeAsync(cb, "Пространства не подключены", ct).ConfigureAwait(false);
            return;
        }

        const string selPrefix = "space:sel:";
        const string modeToggle = "space:mode:toggle";
        const string threadPrefix = "thread:open:";
        var cbMsg = cb.Message;

        if (data.StartsWith(selPrefix, StringComparison.Ordinal))
        {
            var pidRaw = data[selPrefix.Length..];
            long? projectId = pidRaw == "general" ? null
                : long.TryParse(pidRaw, out var p) ? p : null;
            // Ручной выбор пространства → режим «Закреплено» (как чип «закрепить» в Buddy).
            var st = await bridge.SelectSpaceAsync(projectId, "pinned", ct).ConfigureAwait(false);
            await AnswerSafeAsync(cb, $"✅ {st.Name}", ct).ConfigureAwait(false);
            await RenderSpaceMenuAsync(bridge, chatId, cbMsg?.MessageId ?? 0, ct)
                .ConfigureAwait(false);
        }
        else if (data == modeToggle)
        {
            var cur = await bridge.GetActiveSpaceStatusAsync(ct).ConfigureAwait(false);
            var nextMode = string.Equals(cur.RoutingMode, "pinned", StringComparison.OrdinalIgnoreCase)
                ? "auto" : "pinned";
            var st = await bridge.SelectSpaceAsync(cur.ProjectId, nextMode, ct).ConfigureAwait(false);
            await AnswerSafeAsync(cb, $"Маршрутизация: {RoutingModeLabel(st.RoutingMode)}", ct)
                .ConfigureAwait(false);
            await RenderSpaceMenuAsync(bridge, chatId, cbMsg?.MessageId ?? 0, ct)
                .ConfigureAwait(false);
        }
        else if (data.StartsWith(threadPrefix, StringComparison.Ordinal)
                 && long.TryParse(data[threadPrefix.Length..], out var meetingId))
        {
            var thread = await bridge.SwitchToThreadAsync(meetingId, ct).ConfigureAwait(false);
            if (thread is null)
            {
                await AnswerSafeAsync(cb, "⚠️ Тред не найден", ct).ConfigureAwait(false);
                return;
            }
            await AnswerSafeAsync(cb, $"🧵 {Truncate(thread.Title, 50)}", ct).ConfigureAwait(false);
            await EditTextAsync(chatId, cbMsg?.MessageId ?? 0,
                $"🧵 Вернулись в тред **«{thread.Title}»**\nПространство: {thread.SpaceName} · {FormatStartedLocal(thread.StartedUtc)}",
                keyboard: null, ct).ConfigureAwait(false);
        }
        else
        {
            await AnswerSafeAsync(cb, "Неизвестная команда кнопки", ct).ConfigureAwait(false);
        }
    }

    /// <summary>/space: текущее пространство + режим + inline-кнопки выбора и переключателя Авто/Закреплено.</summary>
    private async Task HandleSpaceCommandAsync(long chatId, long replyTo, CancellationToken ct)
    {
        var bridge = Spaces;
        if (bridge is null)
        {
            await SendFormattedAsync(chatId,
                "⚠️ Пространства пока не подключены к Telegram-боту.", replyTo, ct)
                .ConfigureAwait(false);
            return;
        }
        await RenderSpaceMenuAsync(bridge, chatId, 0, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Единый рендер меню пространств: <paramref name="editMessageId"/> &gt; 0 — правим
    /// исходное сообщение (inline-меню живёт в одном сообщении), иначе шлём новое.
    /// </summary>
    private async Task RenderSpaceMenuAsync(
        ITelegramSpacesBridge bridge, long chatId, long editMessageId, CancellationToken ct)
    {
        var status = await bridge.GetActiveSpaceStatusAsync(ct).ConfigureAwait(false);
        var spaces = await bridge.ListSpacesAsync(ct).ConfigureAwait(false);
        var text = BuildSpaceMenuText(status);
        var keyboard = BuildSpaceKeyboard(spaces, status);
        if (editMessageId > 0)
        {
            await EditTextAsync(chatId, editMessageId, text, keyboard, ct).ConfigureAwait(false);
        }
        else
        {
            await SendFormattedKeyboardAsync(chatId, text, keyboard, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Текст меню /space: активное пространство, режим маршрутизации, тред, цель.</summary>
    private static string BuildSpaceMenuText(TelegramActiveSpaceStatus status)
    {
        var sb = new StringBuilder("🗂 **Пространства**\n")
            .Append("Активно: **").Append(status.Name).Append("**")
            .Append(" · Режим: ").Append(RoutingModeLabel(status.RoutingMode));
        if (!string.IsNullOrWhiteSpace(status.ThreadTitle))
            sb.Append("\n🧵 Тред: ").Append(status.ThreadTitle);
        if (!string.IsNullOrWhiteSpace(status.PinnedGoal))
            sb.Append("\n🎯 Цель: ").Append(status.PinnedGoal);
        sb.Append("\n\nВыберите пространство или переключите режим:");
        return sb.ToString();
    }

    /// <summary>
    /// Клавиатура /space: проекты и непустые сферы (пустые life_area скрыты — анти-шум),
    /// «Общий чат» и переключатель режима Авто ↔ Закреплено.
    /// </summary>
    private static List<List<TelegramInlineButton>> BuildSpaceKeyboard(
        IReadOnlyList<TelegramSpaceChoice> spaces, TelegramActiveSpaceStatus status)
    {
        var kb = new List<List<TelegramInlineButton>>();
        var seen = new HashSet<long>();
        foreach (var s in spaces)
        {
            if (s.ProjectId is { } pid && !seen.Add(pid)) continue;
            // Анти-шум: пустые неактивные сферы жизни не засоряют быстрый список.
            var isLifeArea = string.Equals(s.Kind, "life_area", StringComparison.OrdinalIgnoreCase);
            if (isLifeArea && s.ThreadCount <= 0 && !s.IsActive) continue;

            var label = (s.IsActive ? "✅ " : "") + (s.IsIsolated ? "🔒 " : "")
                + (isLifeArea ? "🏠 " : s.ProjectId is null ? "" : "📁 ")
                + s.Name;
            if (s.ThreadCount > 0) label += $" ({s.ThreadCount})";
            var data = s.ProjectId is { } p ? $"space:sel:{p}" : "space:sel:general";
            kb.Add(new List<TelegramInlineButton> { new(Truncate(label, 60), data) });
        }
        var generalActive = status.ProjectId is null;
        kb.Add(new List<TelegramInlineButton>
            { new((generalActive ? "✅ " : "") + "💬 Общий чат", "space:sel:general") });
        kb.Add(new List<TelegramInlineButton>
            { new($"🔀 Режим: {RoutingModeLabel(status.RoutingMode)} — переключить", "space:mode:toggle") });
        return kb;
    }

    /// <summary>/threads: недавние треды активного пространства с inline-кнопками возврата.</summary>
    private async Task HandleThreadsCommandAsync(long chatId, long replyTo, CancellationToken ct)
    {
        var bridge = Spaces;
        if (bridge is null)
        {
            await SendFormattedAsync(chatId,
                "⚠️ Пространства пока не подключены к Telegram-боту.", replyTo, ct)
                .ConfigureAwait(false);
            return;
        }
        var status = await bridge.GetActiveSpaceStatusAsync(ct).ConfigureAwait(false);
        var threads = await bridge.ListRecentThreadsAsync(status.ProjectId, 8, ct)
            .ConfigureAwait(false);
        if (threads.Count == 0)
        {
            await SendFormattedAsync(chatId,
                $"🧵 В пространстве **{status.Name}** пока нет тредов.", replyTo, ct)
                .ConfigureAwait(false);
            return;
        }
        var kb = new List<List<TelegramInlineButton>>();
        var sb = new StringBuilder("🧵 **Недавние треды**\nПространство: ")
            .Append(status.Name).Append("\n");
        foreach (var t in threads)
        {
            var title = Truncate(t.Title, 40);
            var started = FormatStartedLocal(t.StartedUtc);
            var inSpace = string.IsNullOrWhiteSpace(t.SpaceName) || t.SpaceName == status.Name
                ? "" : $" · {t.SpaceName}";
            sb.Append("\n• ").Append(title).Append(' ').Append(started).Append(inSpace);
            var preview = FormatThreadPreview(t.Preview);
            if (preview.Length > 0) sb.Append("\n   ").Append(preview);
            kb.Add(new List<TelegramInlineButton>
                { new(Truncate($"🧵 {title} {started}{inSpace}", 60), $"thread:open:{t.MeetingId}") });
        }
        await SendFormattedKeyboardAsync(chatId, sb.ToString(), kb, ct).ConfigureAwait(false);
    }

    /// <summary>Подпись режима маршрутизации на русском.</summary>
    private static string RoutingModeLabel(string? routingMode)
        => string.Equals(routingMode, "pinned", StringComparison.OrdinalIgnoreCase)
            ? "📌 Закреплено" : "🔀 Авто";

    /// <summary>Дата/время старта треда в локальном времени, компактно.</summary>
    private static string FormatStartedLocal(DateTime utc)
        => utc.ToLocalTime().ToString("dd.MM HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Превью треда — одна строка до 90 символов.</summary>
    private static string FormatThreadPreview(string? preview)
    {
        if (string.IsNullOrWhiteSpace(preview)) return "";
        var oneLine = preview.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return "— " + Truncate(oneLine, 90);
    }

    private static string Truncate(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s[..Math.Max(1, max - 1)] + "…";
    }

    /// <summary>Ответ на callback_query, не роняющий обработчик при сбое API.</summary>
    private async Task AnswerSafeAsync(TelegramCallbackQuery cb, string? text, CancellationToken ct)
    {
        try { await _api.AnswerCallbackQueryAsync(cb.Id, text, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log("Warn", $"answerCallbackQuery не удался: {ex.Message}");
        }
    }

    /// <summary>
    /// Отправка форматированного текста с inline-клавиатурой. Рендер тот же, что у
    /// SendFormattedAsync (markdown → текущий parse_mode; Widget/Rich → HTML для меню),
    /// но одним сообщением: меню не чанкаются.
    /// </summary>
    private async Task SendFormattedKeyboardAsync(
        long chatId, string markdown,
        IReadOnlyList<IReadOnlyList<TelegramInlineButton>> keyboard, CancellationToken ct)
    {
        var pm = EffectiveParseMode;
        string text;
        string? sendPm;
        if (pm is "Plain")
        {
            text = TelegramMarkdownFormatter.ToPlainText(markdown);
            sendPm = null;
        }
        else
        {
            var renderMode = pm is "Widget" or "Rich" ? "HTML" : pm;
            text = TelegramMarkdownFormatter.Render(markdown, renderMode);
            sendPm = renderMode;
            if (text.Length > TelegramBotApiClient.MaxMessageChars)
            {
                text = TelegramMarkdownFormatter.ToPlainText(markdown);
                sendPm = null;
            }
        }
        if (text.Length > TelegramBotApiClient.MaxMessageChars)
            text = Truncate(text, TelegramBotApiClient.MaxMessageChars);
        await _api.SendInlineKeyboardAsync(chatId, text, keyboard,
            replyToMessageId: null, ct: ct, parseMode: sendPm,
            plainFallback: TelegramMarkdownFormatter.ToPlainText(markdown)).ConfigureAwait(false);
    }

    /// <summary>Правка текста/клавиатуры сообщения (markdown → текущий parse_mode).</summary>
    private async Task EditTextAsync(
        long chatId, long messageId, string markdown,
        IReadOnlyList<IReadOnlyList<TelegramInlineButton>>? keyboard, CancellationToken ct)
    {
        if (messageId <= 0) return;
        var pm = EffectiveParseMode;
        string text;
        string? sendPm;
        if (pm is "Plain")
        {
            text = TelegramMarkdownFormatter.ToPlainText(markdown);
            sendPm = null;
        }
        else
        {
            var renderMode = pm is "Widget" or "Rich" ? "HTML" : pm;
            text = TelegramMarkdownFormatter.Render(markdown, renderMode);
            sendPm = renderMode;
        }
        if (text.Length > TelegramBotApiClient.MaxMessageChars)
            text = Truncate(text, TelegramBotApiClient.MaxMessageChars);
        await _api.EditMessageTextAsync(chatId, messageId, text, keyboard, ct, sendPm)
            .ConfigureAwait(false);
    }

    // ---------- messages ----------

    private async Task HandleTextAsync(string text, long chatId, long replyTo, CancellationToken ct)
    {
        await _api.SendChatActionAsync(chatId, "typing", ct).ConfigureAwait(false);
        var reply = await _host.AskMainLlmAsync(text, _config.SyncWithMainChat, ct).ConfigureAwait(false);
        await SendReplyAsync(chatId, reply, replyTo, ct).ConfigureAwait(false);
    }

    private async Task HandlePhotoAsync(TelegramMessage msg, long chatId, CancellationToken ct)
    {
        var best = msg.Photo![^1]; // самый большой размер — последний в массиве
        await _api.SendChatActionAsync(chatId, "typing", ct).ConfigureAwait(false);
        var local = await _api.DownloadFileAsync(best.FileId, TempDir(), "photo.jpg", ct)
            .ConfigureAwait(false);
        var reply = await _host.AskMainLlmWithImageAsync(
            local, msg.Caption, _config.SyncWithMainChat, ct).ConfigureAwait(false);
        await SendReplyAsync(chatId, reply, msg.MessageId, ct).ConfigureAwait(false);
    }

    private async Task HandleImageDocumentAsync(
        TelegramMessage msg, long chatId, TelegramFile doc, CancellationToken ct)
    {
        await _api.SendChatActionAsync(chatId, "typing", ct).ConfigureAwait(false);
        var local = await _api.DownloadFileAsync(doc.FileId, TempDir(), doc.FileName, ct)
            .ConfigureAwait(false);
        var reply = await _host.AskMainLlmWithImageAsync(
            local, msg.Caption, _config.SyncWithMainChat, ct).ConfigureAwait(false);
        await SendReplyAsync(chatId, reply, msg.MessageId, ct).ConfigureAwait(false);
    }

    private async Task HandleAudioAsync(
        TelegramMessage msg, long chatId, TelegramFile file, CancellationToken ct)
    {
        await _api.SendChatActionAsync(chatId, "typing", ct).ConfigureAwait(false);
        var local = await _api.DownloadFileAsync(
            file.FileId, TempDir(), PreferredAudioName(file), ct).ConfigureAwait(false);

        var tr = await _host.TranscribeAudioFileAsync(local, _config.VoiceSttEngine, ct)
            .ConfigureAwait(false);
        if (!tr.Ok)
        {
            await SendFormattedAsync(chatId,
                $"⚠️ Не удалось распознать аудио ({tr.EngineUsed}): {tr.Error ?? "ошибка"}",
                msg.MessageId, ct).ConfigureAwait(false);
            return;
        }
        var transcript = (tr.PlainText ?? "").Trim();
        if (transcript.Length == 0)
        {
            await SendFormattedAsync(chatId,
                "🎙 Речь не распознана (пустой транскрипт).", msg.MessageId, ct).ConfigureAwait(false);
            return;
        }

        var sender = TryGetForwardSender(msg);
        var transcriptLine = sender is not null
            ? $"🎙 Транскрипт (переслано от {sender}):\n{transcript}"
            : $"🎙 Вы сказали:\n{transcript}";
        await SendFormattedAsync(chatId, transcriptLine, msg.MessageId, ct).ConfigureAwait(false);

        string prompt;
        if (sender is not null)
        {
            if (!_config.AssistForwardedVoice) return; // только транскрипт, без разбора
            var comment = string.IsNullOrWhiteSpace(msg.Caption) ? "—" : msg.Caption.Trim();
            prompt = $"[Telegram — пересланное голосовое от {sender}] (комментарий пользователя: {comment})\n"
                + $"Транскрипт:\n{transcript}\n\n"
                + "Разбери суть, помоги с ответом/действиями и сохрани контекст в диалоге.";
        }
        else
        {
            prompt = $"[Telegram — голосовое сообщение пользователя]\n{transcript}";
            if (!string.IsNullOrWhiteSpace(msg.Caption))
                prompt += $"\nКомментарий: {msg.Caption.Trim()}";
        }

        await _api.SendChatActionAsync(chatId, "typing", ct).ConfigureAwait(false);
        var reply = await _host.AskMainLlmAsync(prompt, _config.SyncWithMainChat, ct).ConfigureAwait(false);
        await SendReplyAsync(chatId, reply, msg.MessageId, ct).ConfigureAwait(false);
    }

    private async Task HandleOtherDocumentAsync(
        TelegramMessage msg, long chatId, TelegramFile doc, CancellationToken ct)
    {
        await _api.SendChatActionAsync(chatId, "typing", ct).ConfigureAwait(false);
        var local = await _api.DownloadFileAsync(doc.FileId, TempDir(), doc.FileName, ct)
            .ConfigureAwait(false);
        var name = string.IsNullOrWhiteSpace(doc.FileName) ? Path.GetFileName(local) : doc.FileName;

        var prompt = $"[Telegram — файл от пользователя: {name}]\n"
            + (string.IsNullOrWhiteSpace(msg.Caption) ? "" : $"Комментарий: {msg.Caption.Trim()}\n")
            + $"Локальный путь: {local}\n";

        var preview = TryReadTextPreview(local, MaxTextPreviewBytes);
        prompt += preview is not null
            ? $"Содержимое (фрагмент):\n{preview}"
            : "Прочитай/проанализируй файл при необходимости.";

        var reply = await _host.AskMainLlmAsync(prompt, _config.SyncWithMainChat, ct).ConfigureAwait(false);
        await SendReplyAsync(chatId, reply, msg.MessageId, ct).ConfigureAwait(false);
    }

    // ---------- helpers ----------

    private async Task SendReplyAsync(long chatId, TelegramAgentReply reply, long replyTo, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(reply.Text))
            await SendFormattedAsync(chatId, reply.Text, replyTo, ct).ConfigureAwait(false);
        if (reply.AttachedImagePaths is { Count: > 0 } images)
            foreach (var img in images.Where(p => !string.IsNullOrEmpty(p)))
            {
                try { await _api.SendPhotoAsync(chatId, img, null, null, ct).ConfigureAwait(false); }
                catch (Exception ex) { Log("Warn", $"Не удалось отправить картинку {img}: {ex.Message}"); }
            }
        if (!string.IsNullOrEmpty(reply.Error))
            await SendFormattedAsync(chatId, $"⚠️ {reply.Error}", replyTo, ct).ConfigureAwait(false);
    }

    /// <summary>parse_mode из конфига, нормализованный (HTML по умолчанию).</summary>
    private string EffectiveParseMode => TelegramMarkdownFormatter.NormalizeParseMode(_config.ParseMode);

    /// <summary>Рендер подписи к медиа под текущий parse_mode (null caption → nulls).</summary>
    private (string? Caption, string? ParseMode) FormatCaption(string? caption)
    {
        if (string.IsNullOrWhiteSpace(caption)) return (null, null);
        var pm = EffectiveParseMode;
        if (pm is "Plain") return (TelegramMarkdownFormatter.ToPlainText(caption), null);
        // Widget/Rich — режимы sendMessage/sendWidget/sendRichMessage, в caption к медиа
        // их нет: Bot API вернёт 400 на parse_mode. Для подписей — HTML-рендер.
        if (pm is "Widget" or "Rich") pm = "HTML";
        return (TelegramMarkdownFormatter.Render(caption, pm), pm);
    }

    /// <summary>
    /// Единый исходящий путь: markdown → разметка по TelegramConfig.ParseMode → sendMessage.
    /// Режем ДО конвертации (никогда не ломаем открытый тег); кусок, не влезший в лимит
    /// после рендера (огромный code-блок), уходит plain-text'ом. При 400 can't parse
    /// клиент сам прозрачно ретраит без разметки.
    /// </summary>
    private async Task SendFormattedAsync(long chatId, string markdown, long replyTo,
        CancellationToken ct, string? parseMode = null)
    {
        var pm = parseMode is null ? EffectiveParseMode
            : TelegramMarkdownFormatter.NormalizeParseMode(parseMode);
        foreach (var chunk in TelegramMarkdownFormatter.SplitFormattedChunks(markdown, pm))
        {
            // Режим Widget (parse_mode=Widget): настоящая HTML-таблица через sendWidget
            // (Bot API 10.4, только личные чаты); при отказе — откат на sendMessage/HTML.
            if (pm is "Widget")
            {
                if (TelegramMarkdownFormatter.TryBuildWidgetHtml(chunk, out var widgetHtml)
                    && widgetHtml is not null)
                {
                    try
                    {
                        await _api.SendWidgetAsync(chatId, widgetHtml,
                            replyToMessageId: replyTo > 0 ? replyTo : null, ct: ct)
                            .ConfigureAwait(false);
                        continue;
                    }
                    catch (TelegramApiException ex)
                    {
                        Log("Warn", $"sendWidget: отказ API ({ex.Description}) — fallback на sendMessage/HTML");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log("Warn", $"sendWidget: сбой ({ex.GetType().Name}: {ex.Message}) — fallback на sendMessage/HTML");
                    }
                }
                var widgetFallback = TelegramMarkdownFormatter.ToTelegramHtml(chunk);
                if (widgetFallback.Length > TelegramBotApiClient.MaxMessageChars)
                {
                    await _api.SendMessageAsync(chatId,
                        TelegramMarkdownFormatter.ToPlainText(chunk), replyTo, ct)
                        .ConfigureAwait(false);
                }
                else
                {
                    await _api.SendMessageAsync(chatId, widgetFallback, replyTo, ct,
                        parseMode: "HTML",
                        plainFallback: TelegramMarkdownFormatter.ToPlainText(chunk))
                        .ConfigureAwait(false);
                }
                continue;
            }

            // Режим Rich (parse_mode=Rich): серверный rich_message.markdown
            // (sendRichMessage — Telegram сам рендерит markdown, включая таблицы
            // настоящими grid-элементами и <details>-спойлеры, эталон tg_publish_v6.js).
            // Клиент сам прозрачно откатывается на sendMessage/HTML и сообщает об этом
            // через TelegramSendResult — здесь только логируем факт fallback.
            if (pm is "Rich")
            {
                var sendResult = await _api.SendRichMessageAsync(chatId, chunk,
                    replyToMessageId: replyTo > 0 ? replyTo : null, ct: ct)
                    .ConfigureAwait(false);
                if (sendResult.Ok)
                {
                    if (sendResult.UsedFallback)
                        Log("Warn", $"sendRichMessage: отказ API ({sendResult.FallbackReason}) — сообщение ушло sendMessage/HTML (message_id={sendResult.MessageId?.ToString() ?? "?"})");
                    continue;
                }
                Log("Warn", $"sendRichMessage: не удалось отправить ({sendResult.Error ?? "unknown"}) — fallback на sendMessage/HTML для остатка");
                pm = "HTML";
            }

            string text;
            string? sendPm;
            if (pm is "Plain")
            {
                text = TelegramMarkdownFormatter.ToPlainText(chunk);
                sendPm = null;
            }
            else
            {
                var rendered = TelegramMarkdownFormatter.Render(chunk, pm);
                if (rendered.Length > TelegramBotApiClient.MaxMessageChars)
                {
                    // неделимый огромный блок (code/таблица) — надёжнее уйти в plain
                    text = TelegramMarkdownFormatter.ToPlainText(chunk);
                    sendPm = null;
                }
                else
                {
                    text = rendered;
                    sendPm = pm;
                }
            }
            // plainFallback: при 400 «can't parse entities» клиент ретраит ЧИСТЫМ текстом,
            // а не сырым rendered («&lt;b&gt;…») — см. SendMessageAsync.
            await _api.SendMessageAsync(chatId, text, replyTo, ct, parseMode: sendPm,
                plainFallback: sendPm is null ? null : TelegramMarkdownFormatter.ToPlainText(chunk))
                .ConfigureAwait(false);
        }
    }

    // ---------- ITelegramSendGateway (фасад для Buddy-инструментов telegram_send_*) ----------

    /// <inheritdoc />
    public long? LastAdminChatId
    {
        get
        {
            var last = Interlocked.Read(ref _lastAdminChatId);
            if (last != 0) return last;
            // бот ещё не получал сообщений: в личке Telegram chat_id == user_id
            var admins = _config.ParseAdminIds();
            return admins.Count > 0 ? admins.Min() : null;
        }
    }

    /// <inheritdoc />
    public Task SendFormattedTextToAdminAsync(string text, long? chatId = null,
        string? parseMode = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Task.CompletedTask;
        var target = ResolveAdminChatId(chatId);
        return SendFormattedAsync(target, text, 0, ct, parseMode);
    }

    /// <summary>
    /// Проактивная доставка брифа рутины (BB-083, RoutineSchedulerService): заголовок +
    /// Markdown-тело рендерятся через общий конвейер форматирования (таблицы/болд/списки
    /// доезжают без двойного экранирования) в последний активный чат администратора
    /// (или первый из белого списка). false — отправить не удалось/нет чата.
    /// </summary>
    public async Task<bool> SendRoutineBriefAsync(
        string title, string markdownBody, CancellationToken ct = default)
    {
        try
        {
            var target = LastAdminChatId;
            if (target is null)
            {
                Log("Warn", $"Бриф «{title}» не доставлен: нет chat_id администратора");
                return false;
            }
            var markdown = string.IsNullOrWhiteSpace(title)
                ? markdownBody
                : $"# {title}\n\n{markdownBody}";
            if (EffectiveParseMode == "Rich")
            {
                // Режим Rich: весь бриф — ОДНО rich-сообщение (антиспам-контракт
                // 1–2 сообщения на прогон рутины); клиент сам откатится на HTML.
                var r = await _api.SendRichMessageAsync(target.Value, markdown, ct: ct)
                    .ConfigureAwait(false);
                if (r.Ok)
                {
                    if (r.UsedFallback)
                        Log("Info", $"Бриф «{title}» ушёл через HTML-fallback ({r.FallbackReason})");
                    return true;
                }
                Log("Warn", $"Бриф «{title}»: sendRichMessage не прошёл ({r.Error ?? "?"}) — общий конвейер");
            }
            else
            {
                // Не-Rich режимы: заголовок через **bold** как раньше.
                markdown = string.IsNullOrWhiteSpace(title)
                    ? markdownBody
                    : $"**{title}**\n\n{markdownBody}";
            }
            await SendFormattedAsync(target.Value, markdown, 0, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Log("Warn", $"Не удалось доставить бриф «{title}»: {ex.Message}");
            return false;
        }
    }

    /// <inheritdoc />
    public async Task SendMediaToAdminAsync(TelegramMediaKind kind, string filePath,
        string? caption = null, long? chatId = null, string? title = null,
        string? performer = null, bool supportsStreaming = true, CancellationToken ct = default)
    {
        var target = ResolveAdminChatId(chatId);
        var (cap, pm) = FormatCaption(caption);
        switch (kind)
        {
            case TelegramMediaKind.Photo:
                await _api.SendPhotoAsync(target, filePath, cap, null, ct, parseMode: pm)
                    .ConfigureAwait(false);
                break;
            case TelegramMediaKind.Audio:
                await _api.SendAudioAsync(target, filePath, cap, title, performer, pm, ct)
                    .ConfigureAwait(false);
                break;
            case TelegramMediaKind.Video:
                await _api.SendVideoAsync(target, filePath, cap, supportsStreaming, pm, ct)
                    .ConfigureAwait(false);
                break;
            case TelegramMediaKind.Document:
                await _api.SendDocumentAsync(target, filePath, cap, null, ct, parseMode: pm)
                    .ConfigureAwait(false);
                break;
            case TelegramMediaKind.Voice:
                await _api.SendVoiceAsync(target, filePath, cap, pm, ct).ConfigureAwait(false);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown media kind");
        }
    }

    private long ResolveAdminChatId(long? chatId)
        => chatId ?? LastAdminChatId
           ?? throw new InvalidOperationException(
               "No Telegram admin chat yet (empty AdminUserIds and no incoming messages)");

    /// <summary>Имя отправителя пересланного сообщения (Bot API 7 forward_origin + legacy-поля).</summary>
    internal static string? TryGetForwardSender(TelegramMessage msg)
    {
        if (msg.ForwardOrigin is { } fo)
            return fo.Type switch
            {
                "user" => DisplayName(fo.SenderUser),
                "hidden_user" => fo.SenderUserName ?? "скрытый пользователь",
                "chat" => fo.SenderChat?.Title ?? "чат",
                "channel" => fo.Chat?.Title ?? "канал",
                _ => fo.SenderUserName ?? DisplayName(fo.SenderUser) ?? fo.SenderChat?.Title ?? fo.Chat?.Title,
            };
        if (msg.ForwardFrom is not null) return DisplayName(msg.ForwardFrom);
        if (!string.IsNullOrEmpty(msg.ForwardSenderName)) return msg.ForwardSenderName;
        if (msg.ForwardFromChat is not null) return msg.ForwardFromChat.Title ?? "чат";
        return null;
    }

    private static string DisplayName(TelegramUser? u)
    {
        if (u is null) return "пользователь";
        var name = string.Join(' ', new[] { u.FirstName, u.LastName }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        if (name.Length == 0) name = u.Username is { } un ? $"@{un}" : $"id{u.Id}";
        return name;
    }

    private static string PreferredAudioName(TelegramFile f)
        => !string.IsNullOrWhiteSpace(f.FileName) ? f.FileName!
            : f.MimeType == "audio/ogg" ? "audio.ogg"
            : "audio.bin";

    private static string ExtOf(string? name)
        => string.IsNullOrEmpty(name) ? "" : Path.GetExtension(name);

    private static string? TryReadTextPreview(string path, int maxBytes)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > maxBytes) return null;
            if (!TextPreviewExts.Contains(Path.GetExtension(path))) return null;
            var text = File.ReadAllText(path);
            return text.Length > 4000 ? text[..4000] + "\n…" : text;
        }
        catch { return null; }
    }

    private static string TempDir() => Path.Combine(Path.GetTempPath(), "buddy_telegram");

    private void SetState(string state)
    {
        lock (_sync) _state = state;
        Emit();
    }

    private void Emit()
    {
        var handler = StatusChanged;
        if (handler is null) return;
        var status = GetStatus();
        try { handler(status); } catch { /* подписчики не должны ронять сервис */ }
    }

    private void Log(string level, string message) => _log?.Invoke(level, $"[Telegram] {message}");
}
