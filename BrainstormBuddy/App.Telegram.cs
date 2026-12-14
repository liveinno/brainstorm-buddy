using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BrainstormBuddy.Core.Ocr;
using BrainstormBuddy.Media;
using BrainstormBuddy.Memory;
using BrainstormBuddy.Services;
using BrainstormBuddy.Telegram;
using BrainstormBuddy.Tools;
using BrainstormBuddy.Tools.Host;
using BrainstormBuddy.Transcription;
using BrainstormBuddy.Memory.Spaces;


namespace BrainstormBuddy;

/// <summary>
/// Интеграция Telegram-бота: жизненный цикл <see cref="TelegramBotService"/> (старт из
/// OnStartup / перезапуск из ApplyLiveConfigChanges / остановка в OnExit), хост-адаптер
/// <see cref="TelegramBuddyHost"/> (мост в главный LLM-агент, скриншот, список окон,
/// сброс чата, транскрибация голосовых) и мост к основному LLM-агенту Buddy
/// (<see cref="App.AskMainLlmForExternalChannelAsync"/>).
/// Отправка в главный чат идёт через общий движок RunManualAskAsync: при SyncWithMainChat
/// вопрос/ответ кладутся в оверлей, журнал и историю; при выключенной синхронизации движок
/// работает на отсоединённом пузыре (тот же контекст и инструменты, без постинга в UI).
/// </summary>
public partial class App
{
    // Long-polling крутится в фоновом потоке; событие статуса маршалируется на UI
    // для подписчиков-окон (вкладка «Telegram» в настройках).
    private TelegramBotService? _telegramBot;
    private int _telegramBotRestartInFlight;

    public event Action<TelegramBotStatus>? TelegramStatusChanged;

    /// <summary>Единая точка «старт/рестарт/останов» бота по текущему конфигу.
    /// Вызывается из OnStartup (respectAutoStart=true: запуск только при Enabled+AutoStart)
    /// и из ApplyLiveConfigChanges (respectAutoStart=false: Enabled=on запускает сразу,
    /// независимо от флага автозапуска — сохранение настроек = явное решение юзера).</summary>
    public void StartOrReloadTelegramBot(bool respectAutoStart = false)
    {
        var cfg = Config.Telegram;
        if (cfg == null || !cfg.Enabled || (respectAutoStart && !cfg.AutoStart))
        {
            // Выключен — гасим сервис, если жил.
            var orphan = _telegramBot;
            _telegramBot = null;
            if (orphan != null)
            {
                try { orphan.StatusChanged -= OnTelegramBotStatusChanged; } catch { }
                _ = Task.Run(async () =>
                {
                    try { await orphan.StopAsync().ConfigureAwait(false); } catch { }
                    try { orphan.Dispose(); } catch { }
                });
            }
            return;
        }
        if (string.IsNullOrWhiteSpace(cfg.BotToken))
        {
            Logger.Warn("Telegram bot: enabled but BotToken is empty — service not started", "Telegram");
            return;
        }
        if (cfg.ParseAdminIds().Count == 0)
        {
            // Пустой whitelist = безопасный дефолт «никого не пускаем». Сервис всё же
            // стартуем — он сам ответит чужакам отказом; но без админов это бесполезно,
            // предупреждаем в лог.
            Logger.Warn("Telegram bot: AdminUserIds is empty — every user will be rejected", "Telegram");
        }
        if (Interlocked.Exchange(ref _telegramBotRestartInFlight, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var old = _telegramBot;
                _telegramBot = null;
                if (old != null)
                {
                    try { old.StatusChanged -= OnTelegramBotStatusChanged; } catch { }
                    try { await old.StopAsync().ConfigureAwait(false); } catch { }
                    try { old.Dispose(); } catch { }
                }
                if (_shuttingDown) return;
                var svc = new TelegramBotService(
                    cfg,
                    new TelegramBuddyHost(this),
                    log: (level, msg) => Logger.Info($"[tg:{level}] {msg}", "Telegram"));
                _telegramBot = svc;
                svc.SetOwnerGoal = (goal, chat, token) => Dispatcher.InvokeAsync(
                    async () => (await ReplaceOwnerGoalAsync(goal, chat, token).ConfigureAwait(true)).Message).Task.Unwrap();
                // BB-083: мост пространств — /space, /threads, переключение режима авто/pin.
                try { svc.Spaces = _spacesBridge ??= new AppSpacesBridge(this); }
                catch (Exception ex) { Logger.Warn($"Telegram spaces bridge attach failed: {ex.Message}", "Telegram"); }
                svc.StatusChanged += OnTelegramBotStatusChanged;
                svc.Start();
                Logger.Info("Telegram bot service started", "Telegram");
            }
            catch (Exception ex)
            {
                Logger.Error("Telegram bot service failed to start", ex, "Telegram");
            }
            finally
            {
                Interlocked.Exchange(ref _telegramBotRestartInFlight, 0);
            }
        });
    }

    /// <summary>Аккуратная остановка long-polling (выход приложения, выключение опции).</summary>
    public async Task StopTelegramBotAsync()
    {
        var svc = _telegramBot;
        _telegramBot = null;
        if (svc == null) return;
        try { svc.StatusChanged -= OnTelegramBotStatusChanged; } catch { }
        try { await svc.StopAsync().ConfigureAwait(false); }
        catch (Exception ex) { Logger.Warn($"Telegram bot stop: {ex.Message}", "Telegram"); }
        try { svc.Dispose(); } catch { }
    }

    /// <summary>Живой статус для вкладки настроек; остановленный бот — нулевой снимок.</summary>
    public TelegramBotStatus GetTelegramBotStatus()
        => _telegramBot?.GetStatus()
           ?? new TelegramBotStatus(false, "stopped", null, null, 0, null);

    /// <summary>
    /// Фабрика зависимостей для <see cref="BrainstormBuddy.Tools.Impl.TelegramTools.CreateAll"/>:
    /// актуальный конфиг, живой send-gateway (null — бот не запущен), корни файлов и
    /// захват экрана. Каталог берёт delegates — состояние читается на каждый вызов,
    /// поэтому рестарт бота/смена настроек подхватываются без пересоздания инструментов.
    /// </summary>
    public ITelegramSendGateway? GetTelegramSendGateway()
        => _telegramBot; // TelegramBotService : ITelegramSendGateway

    /// <summary>
    /// Мост «спойлеры Telegram -> главный чат» (BB-085): бот просит спрятать блоки
    /// (транскрипты/превью пачки) сворачиваемыми секциями в пузыре <see cref="QaPair"/>.
    /// Реализация хранения живёт в UI-части приложения; сюда подставляется делегат.
    /// </summary>
    internal Action<QaPair, IReadOnlyList<TelegramSpoilerBlock>>? TelegramSpoilersAttacher = (pair, blocks) =>
        pair.SetTelegramSpoilers(blocks);

    private void OnTelegramBotStatusChanged(TelegramBotStatus status)
    {
        try
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Normal,
                new Action(() => TelegramStatusChanged?.Invoke(status)));
        }
        catch { }
    }

    /// <summary>
    /// Вопрос из внешнего канала (Telegram) к главному LLM-агенту Buddy — тот же
    /// движок, что у ручного вопроса из оверлея: память/контекст/журнал, общий хвост
    /// истории, MCP tool-loop со ВСЕМИ инструментами Buddy (desktop/browser/files/
    /// memory/external MCP). <paramref name="imagePath"/> готовится той же картиночной
    /// цепочкой, что Ctrl+V/скриншот (ChatImageFlow → send-копия → ChatImagePayload).
    /// <paramref name="syncToMainChat"/>: true — пузырь «[tg] …» в оверлей + журнал +
    /// история + контекст (полная синхронизация с главным чатом и Omni); false — тот же
    /// агент и контекст, но без записи в оверлей/журнал/историю.
    /// Никогда не вешается при закрытом/скрытом оверлее — ask работает на отсоединённом
    /// пузыре, UI-ветки движка уже безопасны к отсутствующему оверлею.
    /// </summary>
    internal async Task<TelegramAgentReply> AskMainLlmForExternalChannelAsync(
        string text, string? imagePath, bool syncToMainChat, CancellationToken ct,
        TelegramAskRequest? meta = null)
    {
        if (Config.Ui.LlmDisabled)
            return new TelegramAgentReply("", null, TT("L_LlmDisabledMark", "LLM выключен"));

        // Входящее медиа: аудио/фото уже закреплены хостом (TryAdoptTelegramIncomingMedia),
        // файл-документ доезжает путём внутри промпта («Локальный путь: …»). Блок
        // метаданных идёт и в контекст LLM (модель видит файл/путь/отправителя),
        // и — через AsyncLocal — в SourceQuote фактов этого хода.
        var media = ConsumeTelegramIncomingMedia(text);
        MemorySourceContext? srcCtx = null;
        if (media != null)
        {
            srcCtx = new MemorySourceContext(
                media.Kind, media.FileName, media.Path,
                media.Sender ?? "пользователь Telegram", media.ForwardedFrom,
                media.ReceivedAt, media.SizeBytes, media.Duration);
            text += "\n\n[Входящий файл]\n" + srcCtx.Format();
        }

        if (Config.Ui.LlmDisabled)
            return new TelegramAgentReply("", null, TT("L_LlmDisabledMark", "LLM выключен"));

        // Картинка → тайл через общий фасад (store/save/send-копия вне UI-потока).
        // Файл сливает TelegramBotService (temp-скачок), потому copy в ChatImageStore
        // до ответа обязателен — агент читает SendPath внутри tool-loop.
        ChatImageTileVm? tile = null;
        string? attachNote = null;
        if (!string.IsNullOrWhiteSpace(imagePath))
        {
            var flow = ChatImages;
            if (flow == null)
            {
                attachNote = UiText.Tr("[картинку не получилось прикрепить: хранилище картинок выключено]",
                                       "[image could not be attached: image store unavailable]");
            }
            else
            {
                try
                {
                    var bytes = await File.ReadAllBytesAsync(imagePath, ct).ConfigureAwait(false);
                    tile = await flow.PrepareTileFromBytesAsync(
                        bytes, Path.GetFileName(imagePath), ct).ConfigureAwait(false);
                    if (tile == null)
                        attachNote = UiText.Tr("[не удалось декодировать изображение]",
                                               "[image could not be decoded]");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Logger.Warn($"Telegram: image attach failed: {ex.Message}", "Telegram");
                    attachNote = $"[{UiText.Tr("не удалось прикрепить изображение", "failed to attach image")}: {ex.Message}]";
                }
            }
        }

        var labelText = $"[tg] {text}{attachNote}";
        var label = tile != null && string.IsNullOrWhiteSpace(text) && attachNote == null
            ? "[tg]"
            : labelText;
        var tiles = tile != null ? new List<ChatImageTileVm> { tile } : null;
        var mid = "tg-" + Guid.NewGuid().ToString("N")[..12];

        // Пузырь в главном чате — только при синхронизации и живом оверлее.
        // Оверлей мог быть закрыт/скрыт → ask идёт на отсоединённом пузыре и
        // не блокируется ни одним UI-вызовом (движок null-безопасен к _overlay).
        QaPair? pair = null;
        if (syncToMainChat && _overlay != null)
        {
            try
            {
                pair = _overlay.AddSendingItem(labelText, 0, DateTime.Now, null, null, 0,
                    transcriptOnly: false, ocrLatencyMs: 0,
                    speakerId: null, imageTiles: tiles);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Telegram: overlay bubble failed ({ex.Message}) — ask detached", "Telegram");
                pair = null;
            }
        }
        pair ??= new QaPair
        {
            Question = labelText,
            Answer = "",
            Status = QaStatus.Sending,
            IsManual = true,
            ImageTiles = tiles ?? new List<ChatImageTileVm>(),
        };

        // Спойлер-блоки Telegram (транскрипты/превью пачки): хост прячет их
        // сворачиваемыми секциями в пузыре главного чата; промпт LLM не меняется.
        if (meta?.Spoilers is { Count: > 0 } spoilerBlocks)
        {
            try { TelegramSpoilersAttacher?.Invoke(pair, spoilerBlocks); }
            catch (Exception ex) { Logger.Warn($"Telegram: spoiler attach failed: {ex.Message}", "Telegram"); }
        }

        // Полные исходные тексты элементов синхронизируемой Telegram-пачки →
        // хранилище контекста встречи ДО ask: уже в этом запросе модель может
        // дочитать элемент [k] через chat_read_messages(telegram_item=k). В
        // архив/промпт идёт усечённая сборка; пачки без синхронизации в главный
        // чат не регистрируем — иначе указатель вёл бы к отсутствующему сообщению.
        if (syncToMainChat && meta?.BatchSources is { Count: > 0 } batchSources && MeetingJournal is { } journal)
            _meetingContext?.RegisterTelegramBatch(meta.BatchId ?? "", batchSources,
                journal.BatchSourceDirectory(journal.EnsureCurrentMeeting()));

        // Контекст источника хода: AsyncLocal течёт по await-цепочке движка —
        // директивы памяти этого ответа получат блок метаданных файла в SourceQuote.
        MemoryWriter.CurrentSourceContext.Value = srcCtx;
        try
        {
            // Текст авторизованного отправителя сам по себе не требует карточки.
            // Медиа и его метаданные — внешний ввод; пространство выбирает общий роутер.
            var mediaTurn = meta?.UntrustedContent == true || media != null || !string.IsNullOrWhiteSpace(imagePath)
                ? new BuddyToolTurnState { HasUntrustedInput = true }
                : new BuddyToolTurnState { OwnerUtterance = text, OwnerFromPrivateTelegram = meta?.IsPrivateAdminText == true };
            var (answer, error) = await RunManualAskAsync(
                pair, label, isScreen: false, isManual: true,
                messageId: mid, imageTiles: tiles, syncToMainChat: syncToMainChat,
                externalCt: ct, externalTurnState: mediaTurn).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(answer))
                return new TelegramAgentReply(answer);
            return new TelegramAgentReply("", null,
                error ?? UiText.Tr("Отменено или пустой ответ", "Cancelled or empty reply"));
        }
        finally
        {
            MemoryWriter.CurrentSourceContext.Value = null;
        }
    }

    /// <summary>PNG-скриншот всего виртуального экрана (все мониторы) во временный файл
    /// %TEMP%\BrainstormBuddy\telegram-screen — для команды /screen. Захват тот же
    /// GDI-пайплайн, что у screen.share_to_chat; кодирование — ChatImageCodec.</summary>
    internal Task<string> CaptureTelegramScreenPngAsync(CancellationToken ct)
        => Task.Run(() =>
        {
            using var capturer = new GdiScreenCapturer();
            var region = MonitorEnumerator.VirtualScreenBounds();
            if (region.IsEmpty)
                region = MonitorEnumerator.CaptureBoundsFor(Config.ScreenOcr.MonitorIndex);
            var frame = capturer.CaptureRegion(region);
            var px = frame.Pixels;
            var bmp = BitmapSource.Create(
                px.Width, px.Height, 96, 96,
                PixelFormats.Bgra32, null, px.ToArray(), px.Stride);
            bmp.Freeze();
            var bytes = ChatImageCodec.ToPngBytes(bmp);
            var dir = Path.Combine(Path.GetTempPath(), "BrainstormBuddy", "telegram-screen");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir,
                $"buddy-tg-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.png");
            File.WriteAllBytes(path, bytes);
            return path;
        }, ct);

    /// <summary>Список видимых top-level окон для команды /windows (общий observer
    /// из BuddyTools: EnumWindows + заголовок + процесс).</summary>
    internal async Task<string> GetTelegramWindowsSummaryAsync(CancellationToken ct)
    {
        var obs = new AppBuddyDesktopObserver(this);
        var wins = await obs.ListWindowsAsync(ct).ConfigureAwait(false);
        var sb = new StringBuilder();
        sb.AppendLine(UiText.Tr(
            $"Видимых окон: {wins.Count} (топ-40):",
            $"Visible windows: {wins.Count} (top 40):"));
        foreach (var w in wins.Take(40))
        {
            var title = w.Title.Length > 90 ? w.Title[..90] + "…" : w.Title;
            sb.Append("• ").Append(title);
            if (!string.IsNullOrEmpty(w.ProcessName))
                sb.Append("  [").Append(w.ProcessName).Append(']');
            sb.AppendLine();
        }
        if (wins.Count > 40)
            sb.AppendLine(UiText.Tr($"…и ещё {wins.Count - 40}", $"…and {wins.Count - 40} more"));
        return sb.ToString();
    }

    /// <summary>
    /// Метаданные входящего Telegram-медиа текущего ask'а (голосовое/аудио/фото/
    /// документ): дозагружается в <see cref="TryAdoptTelegramIncomingMedia"/>
    /// (файлы с картинками — локальный путь уже есть, из TempDir) и потребляется
    /// <see cref="AskMainLlmForExternalChannelAsync"/>. Источник — только скачки
    /// бота (%TEMP%\buddy_telegram): скриншоты /screen и прочие локальные пути
    /// источником не становятся.
    /// </summary>
    internal sealed class TelegramIncomingMedia
    {
        internal required string Path { get; set; }
        internal string? FileName { get; set; }
        internal string? Sender { get; set; }
        internal string? ForwardedFrom { get; set; }
        internal long? SizeBytes { get; set; }
        internal TimeSpan? Duration { get; set; }
        internal string Kind { get; set; } = "Telegram файл";
        internal DateTime ReceivedAt { get; set; } = DateTime.Now;
    }

    private TelegramIncomingMedia? _tgPendingMedia;

    private static readonly Regex TgLocalPathRx = new(
        @"^Локальный путь:\s*(?<p>.+?)\s*$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex TgSenderRx = new(
        @"^Отправитель:\s*(?<s>[^—\n]+?)(?:\s*—\s*переслано от\s*(?<f>.+?))?\s*$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // «[Telegram — пересланное голосовое от Имя]» — маркер промпта
    // HandleAudioAsync; исходный автор голосового = ForwardedFrom.
    private static readonly Regex TgFwdVoiceRx = new(
        @"^\[Telegram\s*—\s*пересланное голосовое от\s*(?<f>[^\]\n]+?)\s*\]",
        RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    /// <summary>Корень скачков TelegramBotService (%TEMP%\buddy_telegram) —
    /// только файлы отсюда считаются входящим медиа-источником.</summary>
    private static string TelegramMediaTempRoot()
        => Path.Combine(Path.GetTempPath(), "buddy_telegram");

    /// <summary>
    /// Входящее медиа: переносит скачанный ботом файл из %TEMP%\buddy_telegram в
    /// папку ТРЕДА (images/ для картинок, files/ для остального — при привязанном
    /// журнале) иначе в постоянное хранилище AppDataDir\telegram-media\yyyy-MM\
    /// (путь живёт после чистки temp и показывается в «Хранилище»). Возвращает
    /// метаданные. Сторонний путь (скриншот /screen и т.п.) → null: файл не
    /// трогаем, источник не помечаем.
    /// </summary>
    private TelegramIncomingMedia? TryAdoptTelegramIncomingMedia(
        string? localPath, string? sender, string? forwardedFrom,
        string kind, TimeSpan? duration)
    {
        if (string.IsNullOrWhiteSpace(localPath)) return null;
        var full = Path.GetFullPath(localPath);
        var tempRoot = TelegramMediaTempRoot() + Path.DirectorySeparatorChar;
        var inTempDownload = full.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetDirectoryName(full), TelegramMediaTempRoot(),
                StringComparison.OrdinalIgnoreCase);
        if (!inTempDownload || !File.Exists(full))
            return null;

        var finalPath = full;
        try
        {
            // BB-2.75: входящее медиа закрепляем в папке ТРЕДА — картинки в
            // images/, остальное в files/ (репарс-безопасное создание скелета).
            // Путь живёт в ветке и доступен модели на следующих ходах.
            // Без привязанного журнала — старое хранилище telegram-media\yyyy-MM\.
            var projectId = BoundProjectId;
            var threadWs = PrepareThreadWorkspace(projectId, SpaceProjectById(projectId),
                BoundJournalId ?? SafeEnsureMeeting());
            var ext = Path.GetExtension(full);
            var threadDir = threadWs != null
                ? Path.Combine(threadWs, IsImageExtension(ext) ? "images" : "files")
                : null;
            var monthDir = Path.Combine(AppDataDir, "telegram-media",
                DateTime.Now.ToString("yyyy-MM"));
            var targetDir = threadDir != null && SpaceWorkspaceResolver.EnsureDirectoryNoReparse(threadDir)
                ? threadDir : monthDir;
            Directory.CreateDirectory(targetDir);
            var rawName = Path.GetFileName(full);
            var safe = SanitizeIncomingFileName(rawName);
            var candidate = Path.Combine(targetDir, safe);
            if (File.Exists(candidate) || IsReparsePath(candidate))
                candidate = Path.Combine(targetDir,
                    $"{Path.GetFileNameWithoutExtension(safe)}-{Guid.NewGuid().ToString("N")[..6]}{Path.GetExtension(safe)}");
            File.Move(full, candidate);
            finalPath = candidate;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Telegram: persist incoming media failed: {ex.Message}", "Telegram");
        }

        return new TelegramIncomingMedia
        {
            Path = finalPath,
            FileName = Path.GetFileName(finalPath),
            Sender = sender,
            ForwardedFrom = forwardedFrom,
            SizeBytes = new FileInfo(finalPath).Length,
            Duration = duration,
            Kind = kind,
        };
    }

    /// <summary>Имя файла в telegram-media: «yyyyMMdd-HHmmss — исходное имя», без
    /// недопустимых символов, ≤ 80 знаков.</summary>
    private static string SanitizeIncomingFileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw)
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        var clean = sb.ToString().Trim();
        if (clean.Length == 0) clean = "file.bin";
        if (clean.Length > 80) clean = clean[..80];
        return $"{DateTime.Now:yyyyMMdd-HHmmss} — {clean}";
    }
    /// <summary>Репарс-поинт на целевом пути — ссылку не обходим.</summary>
    private static bool IsReparsePath(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    /// <summary>Расширения, которые складываем в images/ папки треда.</summary>
    private static bool IsImageExtension(string? ext)
        => ext is not null && (ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Потребляет входящее медиа текущего ask'а: сперва staged-слот (аудио —
    /// закреплено хостом при транскрибации, фото — при ask'е с картинкой), затем
    /// разбор промпта файлового пути («Отправитель: …», «Локальный путь: …» —
    /// строки, которые кладёт TelegramBotService). Одно сообщение — один источник;
    /// слот чистится в любом случае.
    /// </summary>
    private TelegramIncomingMedia? ConsumeTelegramIncomingMedia(string? promptText)
    {
        var m = _tgPendingMedia;
        _tgPendingMedia = null;
        var hasPrompt = !string.IsNullOrWhiteSpace(promptText);
        var pm = hasPrompt ? TgLocalPathRx.Match(promptText!) : Match.Empty;
        var sm = hasPrompt ? TgSenderRx.Match(promptText!) : Match.Empty;
        var fv = hasPrompt ? TgFwdVoiceRx.Match(promptText!) : Match.Empty;
        if (m != null)
        {
            // Дополняем staged метаданные строками промпта (отправитель/пересылка).
            if (m.Sender == null && sm.Success) m.Sender = sm.Groups["s"].Value;
            if (m.ForwardedFrom == null && sm.Success && sm.Groups["f"].Success)
                m.ForwardedFrom = sm.Groups["f"].Value;
            if (m.ForwardedFrom == null && fv.Success)
                m.ForwardedFrom = fv.Groups["f"].Value;
            return m;
        }
        if (!pm.Success) return null;
        return TryAdoptTelegramIncomingMedia(
            pm.Groups["p"].Value,
            sm.Success ? sm.Groups["s"].Value : null,
            sm.Success && sm.Groups["f"].Success ? sm.Groups["f"].Value : null,
            "Telegram файл", null);
    }

    /// <summary>
    /// Ранняя закрепка входящего медиа (вызывается хостом при транскрибации голосового
    /// и при ask'е с фото): файл переносится в telegram-media сразу, а метаданные ждут
    /// <see cref="ConsumeTelegramIncomingMedia"/> в ask'е. Возвращает итоговый путь
    /// (или исходный, если путь не из скачек бота — скриншоты не считаются входящими).
    /// </summary>
    internal string StageTelegramIncomingMedia(
        string localPath, string kind, string? sender = null,
        string? forwardedFrom = null, TimeSpan? duration = null)
    {
        var m = TryAdoptTelegramIncomingMedia(localPath, sender, forwardedFrom, kind, duration);
        if (m != null)
        {
            _tgPendingMedia = m;
            return m.Path;
        }
        return localPath;
    }

    /// <summary>Краткий русский статус Buddy для /status: версия, провайдер/модель,
    /// голосовой режим, микрофон/динамик, журнал встречи и состояние самого бота.</summary>
    internal Task<string> BuildTelegramStatusSummaryAsync(CancellationToken ct)
    {
        var st = GetTelegramBotStatus();
        var ver = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "?";
        var sb = new StringBuilder();
        sb.AppendLine($"🤖 BrainstormBuddy v{ver}");
        sb.AppendLine(UiText.Tr(
            $"LLM: {Config.Api.ProviderId} · {Config.Api.ChatModel}",
            $"LLM: {Config.Api.ProviderId} · {Config.Api.ChatModel}"));
        if (Config.Ui.LlmDisabled)
            sb.AppendLine($"⚠ {TT("L_LlmDisabledMark", "LLM выключен")}");
        var voiceOn = _voiceSession?.IsActive == true
                      && Volatile.Read(ref _voiceSessionDesired) == 1;
        sb.AppendLine(voiceOn
            ? UiText.Tr(
                $"Omni: активен ({_voiceSession!.TransportState})",
                $"Omni: active ({_voiceSession!.TransportState})")
            : UiText.Tr("Omni: не активен", "Omni: inactive"));
        var mic = !Config.Audio.CaptureMic ? UiText.Tr("микрофон выключен в настройках", "mic disabled in settings")
            : Config.Ui.MicMuted ? UiText.Tr("микрофон заглушён", "mic muted")
            : IsPaused ? UiText.Tr("на паузе", "paused")
            : UiText.Tr("слушает", "listening");
        sb.AppendLine(UiText.Tr($"Микрофон: {mic}", $"Mic: {mic}"));
        sb.AppendLine(UiText.Tr(
            $"Динамик (loopback): {(Config.Ui.LoopbackMuted ? "muted" : "on")}",
            $"Loopback speaker: {(Config.Ui.LoopbackMuted ? "muted" : "on")}"));
        sb.AppendLine(UiText.Tr(
            $"Журнал встречи: {(MeetingJournal != null ? "активен" : "нет")}",
            $"Meeting journal: {(MeetingJournal != null ? "active" : "none")}"));
        var uptime = st.LastActivityUtc.HasValue
            ? (DateTimeOffset.UtcNow - st.LastActivityUtc.Value).ToString(@"hh\:mm\:ss")
            : "—";
        sb.AppendLine(UiText.Tr(
            $"Telegram: {(st.IsRunning ? "работает" : "остановлен")} · @{st.BotUsername ?? "?"} · обновлений: {st.ProcessedUpdates} · активность: {uptime} назад",
            $"Telegram: {(st.IsRunning ? "running" : "stopped")} · @{st.BotUsername ?? "?"} · updates: {st.ProcessedUpdates} · last activity: {uptime} ago"));
        if (!string.IsNullOrEmpty(st.LastError))
            sb.AppendLine($"⚠ {UiText.Tr("ошибка", "error")}: {st.LastError}");
        return Task.FromResult(sb.ToString());
    }

    /// <summary>Общий движок транскрибации медиафайла (FileTranscriptionWindow):
    /// ffmpeg/WMF → 16 кГц mono → выбранный STT-движок (gigaam/whisper/cloud).
    /// Движок Dispose'им только если он owned (Whisper-кэш живёт в App и не наш).</summary>
    internal Task<BuddyMediaTranscribeResult> TranscribeMediaFileForTelegramAsync(
        string resolvedPath, string? engineChoice, string? saveToPath, bool saveToHistory,
        CancellationToken ct)
        => CreateHostMediaTranscriber().TranscribeFileAsync(
            resolvedPath, engineChoice, saveToPath, saveToHistory, ct);
}

/// <summary>
/// Адаптер между Core-им <see cref="TelegramBotService"/> и WPF-App. Реализует
/// <see cref="ITelegramBuddyHost"/> (вызовы сервиса) и <see cref="IFileMediaTranscriber"/>
/// (общий хост-контракт транскрибации медиа) — оба ведут в те же методы App.
/// </summary>
internal sealed class TelegramBuddyHost : ITelegramBuddyHost, IFileMediaTranscriber
{
    private readonly App _app;
    public TelegramBuddyHost(App app) => _app = app;

    public Task<TelegramAgentReply> AskMainLlmAsync(TelegramAskRequest request, CancellationToken ct)
        => _app.AskMainLlmForExternalChannelAsync(request.Text, null, request.SyncToMainChat, ct, request);

    public Task<TelegramAgentReply> AskMainLlmWithImageAsync(string imagePath, string? prompt,
        bool syncToMainChat, CancellationToken ct)
    {
        // Фото от пользователя → входящее медиа (пути не из скачек бота — /screen —
        // возвращаются без переноса и не помечаются источником).
        var path = _app.StageTelegramIncomingMedia(imagePath, "Telegram фото");
        return _app.AskMainLlmForExternalChannelAsync(prompt ?? "", path, syncToMainChat, ct);
    }

    public Task<string> CaptureScreenPngAsync(CancellationToken ct)
        => _app.CaptureTelegramScreenPngAsync(ct);

    public Task<string> GetStatusSummaryAsync(CancellationToken ct)
        => _app.BuildTelegramStatusSummaryAsync(ct);

    public Task<string> GetWindowsSummaryAsync(CancellationToken ct)
        => _app.GetTelegramWindowsSummaryAsync(ct);

    /// <summary>«Новый чат» из Telegram — тот же ResetConversation, что у хоткея;
    /// маршаллим на UI-поток (сброс истории/журнала потоконебезопасен снаружи).</summary>
    public async Task ResetMainChatAsync(CancellationToken ct)
        => await _app.Dispatcher.InvokeAsync(
            () => _app.ResetConversation(), DispatcherPriority.Normal, ct).Task.ConfigureAwait(false);

    public Task<BuddyMediaTranscribeResult> TranscribeAudioFileAsync(
        string localFilePath, string? engineChoice, CancellationToken ct)
    {
        // Голосовое/аудио от пользователя → входящее медиа: перенос в постоянное
        // хранилище до транскрибации (путь живёт и попадает в SourceQuote).
        var path = _app.StageTelegramIncomingMedia(localFilePath, "Telegram голосовое");
        return _app.TranscribeMediaFileForTelegramAsync(
            path, engineChoice, saveToPath: null, saveToHistory: false, ct);
    }

    // ── IFileMediaTranscriber (общий контракт движка file_transcribe) ──
    public Task<BuddyMediaTranscribeResult> TranscribeFileAsync(
        string resolvedPath, string? engineChoice, string? saveToPath,
        bool saveToHistory, CancellationToken ct)
        => _app.TranscribeMediaFileForTelegramAsync(
            resolvedPath, engineChoice, saveToPath, saveToHistory, ct);
}
