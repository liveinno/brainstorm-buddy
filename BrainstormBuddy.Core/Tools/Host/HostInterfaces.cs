using System.Text.Json.Nodes;
using BrainstormBuddy.Config;
using BrainstormBuddy.Memory;
using BrainstormBuddy.Transcription;

namespace BrainstormBuddy.Tools.Host;

/// <summary>
/// Действия над окном Buddy, захватом, микрофоном, voice-циклом, OCR и караоке.
/// Реализация — в app-проекте (WPF-зависимая); все методы возвращают
/// человекочитаемое ФАКТИЧЕСКОЕ состояние после применения («overlay: visible»).
/// </summary>
public interface IBuddyHostActions
{
    Task<string> SetOverlayVisibleAsync(bool visible, CancellationToken ct);
    /// <summary>mode: "minimize" | "maximize" | "restore".</summary>
    Task<string> SetOverlayModeAsync(string mode, CancellationToken ct);
    Task<string> SetCapturePausedAsync(bool paused, CancellationToken ct);
    Task<string> SetMicMutedAsync(bool muted, CancellationToken ct);
    Task<string> StopVoiceListeningAsync(CancellationToken ct);
    /// <summary>Старт голосовой сессии (Omni) с открытием окна VoiceWindow. Возвращает фактическое состояние.</summary>
    Task<string> StartVoiceListeningAsync(CancellationToken ct);
    Task<string> RunScreenOcrAsync(CancellationToken ct);
    Task<string> SetKaraokeEnabledAsync(bool enabled, CancellationToken ct);

    /// <summary>PNG-скриншот окна Buddy; возвращает абсолютный путь. Отказ (окно скрыто/не создано) — исключение.</summary>
    Task<string> CaptureOverlayScreenshotAsync(CancellationToken ct);

    /// <summary>Снимок экрана → картинка в главном чате (screen.share_to_chat).
    /// Без prompt: только пост в чат/журнал, LLM не вызывается; с prompt —
    /// обычная посылка картинки в чат с вопросом к LLM. Захват — вне UI-потока,
    /// постинг — через Dispatcher; возвращает строку состояния
    /// («posted|sent: WxH»). Отказ — исключение.</summary>
    Task<string> ShareScreenToChatAsync(string? prompt, CancellationToken ct)
        => throw new NotSupportedException("screen sharing to chat is not supported by host");

    /// <summary>Показ/скрытие окна Omni (VoiceWindow). Скрытие НЕ останавливает
    /// голосовую сессию — Omni продолжает слушать; показ поднимает существующее
    /// окно и восстанавливает свёрнутое состояние. Фактическое состояние наружу.</summary>
    Task<string> SetOmniWindowVisibleAsync(bool visible, CancellationToken ct)
        => throw new NotSupportedException("omni window control is not supported by host");

    /// <summary>Режим окна Omni: "minimize" | "restore" ("maximize" не поддержан —
    /// окно фиксированной формы). Возвращает фактическое состояние.</summary>
    Task<string> SetOmniWindowModeAsync(string mode, CancellationToken ct)
        => throw new NotSupportedException("omni window control is not supported by host");

    /// <summary>Полное закрытие окна Omni = завершение голосового режима (основной
    /// агент LLM и главное окно продолжают работать). Реализация дожидается конца
    /// речи Omni перед остановом сессии (bounded wait).</summary>
    Task<string> CloseOmniWindowAsync(CancellationToken ct)
        => throw new NotSupportedException("omni window control is not supported by host");

    /// <summary>
    /// Текущее состояние toggle-сущностей — нужно для аргумента target="toggle"
    /// (без него инструмент был бы blind toggle). Ключи: "overlay_visible",
    /// "capture_paused", "mic_muted", "karaoke_enabled", "voice_listening",
    /// "omni_visible" (окно Omni на экране), "omni_minimized" (окно Omni свёрнуто).
    /// </summary>
    Task<IReadOnlyDictionary<string, bool>> GetHostStateAsync(CancellationToken ct);

    /// <summary>Текущий список пользовательских голосовых команд из конфига.</summary>
    Task<IReadOnlyList<BuddyVoiceCommand>> ListVoiceCommandsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<BuddyVoiceCommand>>(Array.Empty<BuddyVoiceCommand>());

    /// <summary>Создаёт или обновляет пользовательскую голосовую команду и сохраняет конфиг.</summary>
    Task<BuddyVoiceCommand> UpsertVoiceCommandAsync(BuddyVoiceCommand command, CancellationToken ct)
        => throw new NotSupportedException("voice commands management is not supported by host");

    /// <summary>Удаляет пользовательскую голосовую команду по id и сохраняет конфиг. Возвращает true, если команда существовала.</summary>
    Task<bool> DeleteVoiceCommandAsync(string id, CancellationToken ct)
        => throw new NotSupportedException("voice commands management is not supported by host");

    /// <summary>Переименование текущего чат-треда (thread_rename): ручной титул
    /// поверх авто-титула — sidecar журнала + карточка встречи. Возвращает
    /// фактическое состояние («renamed: …»).</summary>
    Task<string> RenameThreadAsync(string title, CancellationToken ct)
        => throw new NotSupportedException("thread rename is not supported by host");
}

/// <summary>Windows-зависимые операции оболочки (корзина, Explorer).</summary>
public interface IBuddyFileShell
{
    /// <summary>Удаление ТОЛЬКО в корзину (восстановимое). Не физическое удаление.</summary>
    Task RecycleAsync(string fullPath, CancellationToken ct);
    Task OpenInExplorerAsync(string path, CancellationToken ct);
}

public sealed record BuddyProcessResult(int? ExitCode, string StdoutTail, string? Error)
{
    /// <summary>BB-083: stderr отдельно от stdout; null → пусто (старый контракт).</summary>
    public string? Stderr { get; init; }
    /// <summary>BB-083: длительность прогона; null → неизвестно (старый контракт).</summary>
    public long? DurationMs { get; init; }
    /// <summary>BB-083: явный флаг таймаута; null → выводится из ExitCode/Error.</summary>
    public bool? TimedOut { get; init; }
}

public interface IBuddyAppLauncher
{
    Task<BuddyProcessResult> LaunchAsync(string path, string? args, string? workingDir, bool waitForExit, CancellationToken ct);
    Task<BuddyProcessResult> RunCommandAsync(string fileName, string? args, string? workingDir, TimeSpan timeout, CancellationToken ct);
}

/// <summary>
/// Приложение, реально установленное на машине (BB-2.60): одна строка
/// инвентаря shell:AppsFolder — тот же список, что «Меню Пуск»/Get-StartApps.
/// <see cref="AppId"/> — единственный идентификатор запуска: AUMID packaged
/// приложения («Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic»), exe-
/// путь («…\VideoLAN\VLC\vlc.exe») или виртуальный AppID («Microsoft.Windows.
/// MediaPlayer32»); хост запускает его через «shell:AppsFolder\<AppId>»
/// (любой из трёх видов), либо напрямую, если это существующий путь к файлу.
/// </summary>
public sealed record BuddyInstalledApp(
    /// <summary>Отображаемое имя из Пуска (локализованное).</summary>
    string Name,
    /// <summary>AppUserModelID / exe-путь / виртуальный AppID — см. тип.</summary>
    string AppId,
    /// <summary>true — packaged/MSIX приложение (AppId содержит «!»).</summary>
    bool IsPackaged,
    /// <summary>PackageFamilyName packaged приложения; null для классики.</summary>
    string? PackageFamilyName = null);

/// <summary>
/// Снимок реально установленных приложений для app_search/app_launch по имени
/// (BB-2.60). Реализация — в app-проекте (перечисление shell:AppsFolder через
/// COM; Headless-проба линкует тот же файл). null при регистрации → app_search
/// честно Unavailable, а app_launch работает только с явным path/app_id.
/// </summary>
public interface IBuddyInstalledApps
{
    Task<IReadOnlyList<BuddyInstalledApp>> GetSnapshotAsync(CancellationToken ct);
}

public sealed record BuddyWindowInfo(long Hwnd, string Title, string ProcessName, bool IsVisible, string Rect);

public interface IBuddyDesktopObserver
{
    Task<IReadOnlyList<BuddyWindowInfo>> ListWindowsAsync(CancellationToken ct);
    /// <summary>Снимок окна/экрана: UIA-дерево либо OCR-текст (fallback).</summary>
    Task<string> ObserveAsync(string? target, CancellationToken ct);
}

/// <summary>
/// Чтение файла из разрешённых корней как документа/изображения.
/// Ядро реализует пайплайн (классификация → <c>DocumentExtractor</c> →
/// <c>IPdfPageOcr</c>); app передаёт OCR-делегаты. Ошибка — <c>Error</c> с
/// коротким кодом и русским сообщением для модели.
/// </summary>
public interface IFileTextReader
{
    /// <param name="resolvedPath">Абсолютный путь уже внутри корней (TryResolve пройден).</param>
    Task<BuddyFileReadResult> ReadAsync(string resolvedPath, CancellationToken ct);
}

public sealed record BuddyFileReadResult(
    BuddyDocumentContent? Content,
    /// <summary>Короткий код отказа (file-rejected, doc-timeout, ocr-failed, ocr-empty).</summary>
    string? Error,
    string? UserMessage);

/// <summary>
/// OCR одного файла-изображения (png/jpg/webp/gif/bmp/ico) для file.read/doc.read.
/// Реализация — в app-проекте: декод WPF (EXIF) + Tesseract rus+eng.
/// </summary>
public interface IImageFileOcr
{
    Task<ImageOcrOutcome> RecognizeAsync(string resolvedPath, CancellationToken ct);
}

public sealed record ImageOcrOutcome(
    /// <summary>Текст; null при отказе среды/движка.</summary>
    string? Text,
    /// <summary>Движок вообще не поднялся (нет tessdata, WinRT, DLL).</summary>
    bool EngineUnavailable,
    string? Error);

/// <summary>
/// Загрузчик файла-изображения в vision-контекст главного LLM (тот же пайплайн,
/// что и у Ctrl+V: декод → нормализация → даунскейл до SendMaxSide/SendMaxPixels).
/// (Bytes, Error) — Bytes null + Error при отказе.
/// </summary>
public interface IBuddyVisionLoader
{
    /// <summary>
    /// Может ли текущая модель вообще принять картинку (протокол адаптера +
    /// кэшированный вердикт поддержки). false → file.view_image отдаёт OCR-текст
    /// через IImageFileOcr, а не вешает вызов ошибкой адаптера. Дефолт true —
    /// минимальные реализации (тесты/пробы) не обязаны знать о capability-кэше.
    /// </summary>
    bool SupportsVision => true;

    Task<BuddyVisionImage> LoadAsync(string resolvedPath, CancellationToken ct);
}

public sealed record BuddyVisionImage(
    byte[]? Bytes,
    string? Mime,
    int Width,
    int Height,
    /// <summary>true — исходник ужат до лимитов отправки.</summary>
    bool Downscaled,
    string? Error);

/// <summary>
/// Клиент бэкенда управляемого браузера для browser_*: внешний Browser Relay
/// (реализация в app; endpoint = env BUDDY_BROWSER_RELAY), встроенный CDP-клиент
/// (CdpBrowserRelayClient — Edge/Chrome через DevTools Protocol) или композит
/// (FallbackBrowserRelayClient: релей приоритетен, CDP — фолбэк). Никакого
/// произвольного JS-eval наружу — только фиксированные команды:
/// open | tabs | snapshot | screenshot | act(click|type|scroll|navigate|submit) | close.
/// </summary>
public interface IBrowserRelayClient
{
    Task<bool> IsAvailableAsync(CancellationToken ct);
    Task<JsonObject?> SendAsync(string command, JsonObject args, CancellationToken ct);
}

/// <summary>Опциональная диагностика клиента бэкенда браузера: почему недоступен —
/// чтобы Unavailable-причина инструмента говорила, что чинить (релей vs локальный
/// браузер). Пусто/null — инструменты показывают общий дефолт.</summary>
public interface IBrowserRelayDiagnostics
{
    string? LastUnavailableReason { get; }

    /// <summary>Live-статус подключения Browser Relay extension к хосту:
    /// true — WS-сессия расширения сейчас открыта. Бэкенды без расширения —
    /// дефолт false; composite проксирует от своего extension-звена.</summary>
    bool ExtensionConnected => false;

    /// <summary>Подсказка про Browser Relay extension для системного промпта:
    /// расширение НЕ подключено, но папка с ним доступна — модель может
    /// подсказать владельцу, как поставить. null — расширение подключено или
    /// папки нет (упоминать незачем).</summary>
    string? ExtensionHint => null;
}

/// <summary>Результат чтения источника, найденного поиском памяти/встреч.</summary>
public sealed record BuddySourceReadResult(
    string SourceRef,
    string Text,
    string? Kind = null,
    string? Provenance = null,
    string? Meeting = null,
    string? MeetingDate = null,
    string? Speaker = null,
    bool Truncated = false,
    string? DocumentName = null);

/// <summary>
/// Шов к подсистеме памяти Buddy. Реализация — AppWiring поверх
/// MemoryRecallService / MeetingSearchService / BuiltinMemoryTools(read-path) /
/// MemoryWriter (save). BuiltinMemoryTools сам остаётся read-only.
/// </summary>
public interface IBuddyMemoryAdapter
{
    /// <summary>Поиск фактов памяти (явный поиск инструментом, не авто-recall).
    /// scope: null|"active" — контекст текущего треда (активный проект + люди +
    /// общая сфера); "all" — кросс-сферный поиск; "global" — только общая сфера.
    /// person: имя человека → фильтр по карточке (FindPerson; не найден → пусто).</summary>
    Task<IReadOnlyList<MemoryRecallHit>> SearchMemoryAsync(string query, int maxTokens,
        string? scope = null, string? person = null, CancellationToken ct = default);

    /// <summary>Детальный поиск по транскриптам встреч со статусом индекса.</summary>
    Task<MeetingSearchResult> SearchMeetingsAsync(string query, MeetingSearchOptions? options, CancellationToken ct);

    /// <summary>Чтение источника по source_ref из выдачи поиска. null — источник неизвестен.</summary>
    Task<BuddySourceReadResult?> ReadSourceAsync(string sourceRef, CancellationToken ct);

    /// <summary>Сохранить факт (MemoryDirective Add через MemoryWriter). Возвращает
    /// применённые операции. type → MapType; person → PersonId (карточка создаётся);
    /// space → scope Project; status → MapStatus (active/pending/resolved/archived).</summary>
    Task<IReadOnlyList<string>> SaveFactAsync(string text, long? meetingId = null,
        string? type = null, string? person = null, string? space = null,
        string? status = null, CancellationToken ct = default);

    /// <summary>
    /// Исходный текст по MemoryItem.Id: документ (attachment), сегмент встречи
    /// либо content факта + provenance. null — item не найден.
    /// </summary>
    Task<BuddySourceReadResult?> ReadMemoryItemSourceAsync(long itemId, CancellationToken ct);
}

/// <summary>Текст документа из хранилища вложений + ссылка на источник.</summary>
public sealed record BuddyDocumentContent(
    string DocumentId,
    string DisplayName,
    string Text,
    /// <summary>Ссылка на источник для цитирования (attachment://id / путь).</summary>
    string SourceRef,
    bool Truncated = false,
    /// <summary>Предупреждения извлечения (лимит OCR, пустые/нераспознанные страницы).</summary>
    string? Warnings = null);

/// <summary>
/// Чтение прикреплённых документов для doc_read: обёртка над
/// attachment-extraction (AttachmentStore + DocumentExtractor).
/// Реализация — в app-проекте. null — документ не найден.
/// </summary>
public interface IDocumentReader
{
    /// <summary>Принимает id документа из AttachmentStore либо путь/имя файла.</summary>
    Task<BuddyDocumentContent?> ReadAsync(string documentIdOrPath, CancellationToken ct);
}

public sealed record BuddyWebSearchHit(string Title, string Url, string? Snippet);
public sealed record BuddyWebSearchPage(string Provider, IReadOnlyList<BuddyWebSearchHit> Hits);

/// <summary>Хит поиска картинок: прямая ссылка на изображение + страница-источник.</summary>
public sealed record BuddyWebImageHit(string? Title, string Url, string ImageUrl);

/// <summary>Провайдер веб-поиска для web_search (endpoint инжектируется реализацией).</summary>
public interface IWebSearchProvider
{
    Task<BuddyWebSearchPage> SearchAsync(string query, int maxResults, CancellationToken ct);

    /// <summary>Поиск прямых ссылок на изображения (web_search kind="images").
    /// Дефолт — не поддерживается (null → честный Unavailable, не падение).</summary>
    Task<IReadOnlyList<BuddyWebImageHit>?> SearchImagesAsync(
        string query, int maxResults, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<BuddyWebImageHit>?>(null);
}

/// <summary>Результат транскрибации аудио/видео файла встроенным движком Buddy (file_transcribe).</summary>
public sealed record BuddyMediaTranscribeResult(
    bool Ok,
    string SourcePath,
    string? SavedTranscriptPath,
    string PlainText,
    string TimestampedText,
    TimeSpan Duration,
    string EngineUsed,
    string ExtractMethod,
    int SegmentCount,
    bool IsComplete = true,
    string? Error = null);

/// <summary>
/// Хост-сервис транскрибации аудио/видео файлов встроенным пайплайном Buddy
/// (ffmpeg + GigaAM/Whisper/Cloud). Используется инструментом file.transcribe и Telegram-ботом.
/// </summary>
public interface IFileMediaTranscriber
{
    /// <param name="resolvedPath">Существующий путь к аудио/видео файлу.</param>
    /// <param name="engineChoice">"gigaam" (дефолт) | "whisper" | "cloud" | null (=gigaam).</param>
    /// <param name="saveToPath">Опциональный путь для сохранения транскриба (.txt/.md). null = не сохранять на диск.</param>
    /// <param name="saveToHistory">Сохранить ли запись в TranscriptionHistoryStore.</param>
    Task<BuddyMediaTranscribeResult> TranscribeFileAsync(
        string resolvedPath,
        string? engineChoice,
        string? saveToPath,
        bool saveToHistory,
        CancellationToken ct);
}

/// <summary>
/// Defence-in-depth скруббер секретов в ответах браузерных бэкендов (BB-086):
///  - value у объектов с type=password (входы из snapshot/act) → "[REDACTED_PASSWORD]";
///  - ключи password/passwd/secret/token на любой глубине → "[REDACTED]".
/// Применяется в исполнителях (extension host, CDP-клиент) и повторно в
/// BrowserToolBase — секрет не уходит модели даже при баге одной из сторон.
/// </summary>
public static class BrowserResponseScrub
{
    public static void Scrub(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                var passwordInput =
                    string.Equals((string?)o["type"], "password", StringComparison.OrdinalIgnoreCase);
                foreach (var kv in o.ToList())
                {
                    if (passwordInput && kv.Key.Equals("value", StringComparison.OrdinalIgnoreCase))
                    {
                        o[kv.Key] = "[REDACTED_PASSWORD]";
                        continue;
                    }
                    if (IsSecretKey(kv.Key))
                    {
                        o[kv.Key] = "[REDACTED]";
                        continue;
                    }
                    Scrub(kv.Value);
                }
                break;
            case JsonArray a:
                foreach (var item in a)
                    Scrub(item);
                break;
        }
    }

    private static bool IsSecretKey(string key)
        => key.Equals("password", StringComparison.OrdinalIgnoreCase)
           || key.Equals("passwd", StringComparison.OrdinalIgnoreCase)
           || key.Equals("secret", StringComparison.OrdinalIgnoreCase)
           || key.Equals("protectedsecret", StringComparison.OrdinalIgnoreCase)
           || key.Equals("accesstoken", StringComparison.OrdinalIgnoreCase)
           || key.Equals("apikey", StringComparison.OrdinalIgnoreCase)
           || key.Equals("api_key", StringComparison.OrdinalIgnoreCase);
}
