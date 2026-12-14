using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Config;
using BrainstormBuddy.Core.Mcp.Outgoing;
using BrainstormBuddy.Services;
using BrainstormBuddy.Tools.Host;
using BrainstormBuddy.Tools.Impl;
using BrainstormBuddy.Transcription;
using BrainstormBuddy.Core.Attachments;

namespace BrainstormBuddy.Tools;

/// <summary>
/// Единая точка регистрации всех host-side инструментов BB-079 в каталоге.
/// AppWiring вызывает одной строкой после построения host-адаптеров.
/// Nullable-зависимости: инструмент регистрируется и отвечает Unavailable,
/// а не отсутствует в каталоге — модель видит честный статус.
/// </summary>
public static class BuddyToolImpls
{
    public static void RegisterAll(
        IBuddyToolCatalog catalog,
        IBuddyHostActions host,
        IBuddyFileShell fileShell,
        IBuddyAppLauncher launcher,
        IBuddyDesktopObserver observer,
        IBrowserRelayClient? browser,
        IBuddyMemoryAdapter memory,
        IMcpToolTransport? mcpTransport,
        Func<IReadOnlyList<McpOutgoingServer>> getMcpServers,
        IDocumentReader documents,
        Func<string, MeetingSearchOptions?, CancellationToken, Task<MeetingSearchResult>> meetingSearch,
        Func<IReadOnlyList<string>> getFileRoots,
        Func<bool> getDesktopObservationEnabled,
        Func<bool> getOsCommandsEnabled,
        IWebSearchProvider? webSearch = null,
        LoggingService? log = null,
        /// <summary>OCR страниц PDF (app: WinRT+Tesseract); null — текстовый слой только.</summary>
        IPdfPageOcr? pdfOcr = null,
        /// <summary>OCR файлов-изображений (app: декод+Tesseract); null — изображения не читаются.</summary>
        IImageFileOcr? imageOcr = null,
        /// <summary>Загрузчик изображений в vision-контекст (app: ChatImageCodec); null — file.view_image Unavailable.</summary>
        IBuddyVisionLoader? visionLoader = null,
        /// <summary>BB-082: контроллер управления чужими окнами (app: UIA+SendInput); null — desktop_* Unavailable.</summary>
        IBuddyDesktopController? desktopController = null,
        /// <summary>BB-082: живой тумблер DesktopControlEnabled; null/false — контроль недоступен и не объявляется.</summary>
        Func<bool>? getDesktopControlEnabled = null,
        /// <summary>Хост-сервис транскрибации аудио/видео (app: MediaAudioExtractor+STT); null — file.transcribe Unavailable.</summary>
        IFileMediaTranscriber? mediaTranscriber = null,
        /// <summary>BB-084: обработчик «глаз» Omni — скриншот экрана → vision-LLM
        /// (app: захват + основной LLM с картинкой); null — screen.vision Unavailable
        /// с подсказкой вызвать screen_ocr/screen_share_to_chat.</summary>
        Func<string?, CancellationToken, Task<string>>? screenVisionHandler = null,
        /// <summary>BB-2.59: живой кеп строк file_read (0 → без лимита); null → FallbackMaxLines.</summary>
        Func<int>? getFileReadMaxLines = null,
        /// <summary>BB-2.59: живой кеп limit file_grep (0 → без лимита); null → FallbackMaxMatches.</summary>
        Func<int>? getFileGrepMaxMatches = null,
        /// <summary>BB-2.59: живой кеп сканируемых файлов file_grep (0 → без лимита); null → FallbackMaxFiles.</summary>
        Func<int>? getFileGrepMaxFiles = null,
        /// <summary>BB-2.59: живой дефолт/кеп таймаута os_command в секундах
        /// (0 → без лимита); null → FallbackTimeoutCapSeconds.</summary>
        Func<int>? getOsCommandTimeoutSec = null,
        /// <summary>BB-2.59: живой лимит символов на stdout/stderr os_command
        /// (0 → без лимита); null → FallbackStreamCaptureLimitBytes.</summary>
        Func<int>? getOsCommandOutputMaxChars = null,
        /// <summary>BB-2.59: глобальный allowlist команд os_command (сужает поверх
        /// пространственного); null/пустой → без глобального ограничения.</summary>
        Func<IReadOnlyList<string>>? getOsCommandAllowlist = null,
        /// <summary>BB-2.60: снимок реально установленных приложений для
        /// app_search/app_launch (app: перечисление shell:AppsFolder);
        /// null → app_search Unavailable, app_launch только явные path/app_id.</summary>
        IBuddyInstalledApps? installedApps = null,
        Func<bool>? factReadEnabled = null,
        Func<bool>? meetingReadEnabled = null,
        WebSearch.XmlStockSearchHost? paidSearch = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        var roots = new FileRootsGuard(getFileRoots);

        var fileReader = new FileDocumentTextReader(pdfOcr, imageOcr);

        // MemoryMeetings
        catalog.Register(new MemorySearchTool(memory, factReadEnabled));
        catalog.Register(new MemorySaveTool(memory));
        catalog.Register(new MemorySourceReadTool(memory, factReadEnabled));
        catalog.Register(new MeetingSearchTool(meetingSearch, meetingReadEnabled));
        catalog.Register(new ThreadRenameTool(host));

        // Documents
        catalog.Register(new DocReadTool(documents, fileReader, roots));

        // Mcp
        catalog.Register(new McpCallTool(mcpTransport, getMcpServers));

        // Web
        catalog.Register(new WebSearchTool(webSearch ?? new DuckDuckGoLiteSearchProvider(), paidSearch));
        catalog.Register(new KeywordStatsTool(paidSearch));
        catalog.Register(new WebFetchTool());

        // Browser (relay nullable → Unavailable)
        catalog.Register(new BrowserOpenTool(browser));
        catalog.Register(new BrowserTabsTool(browser));
        catalog.Register(new BrowserSnapshotTool(browser));
        catalog.Register(new BrowserScreenshotTool(browser));
        catalog.Register(new BrowserActTool(browser));
        catalog.Register(new BrowserCloseTool(browser));
        catalog.Register(new BrowserExtensionStatusTool(browser));

        // BuddyWindow
        catalog.Register(new BuddyShowTool(host));
        catalog.Register(new BuddyHideTool(host));
        catalog.Register(new BuddyMinimizeTool(host));
        catalog.Register(new BuddyMaximizeTool(host));
        catalog.Register(new BuddyRestoreTool(host));
        catalog.Register(new BuddyWindowCloseTool(host));
        catalog.Register(new BuddyScreenshotTool(host));
        catalog.Register(new CapturePauseTool(host));
        catalog.Register(new CaptureResumeTool(host));
        catalog.Register(new MicMuteTool(host));
        catalog.Register(new MicUnmuteTool(host));
        catalog.Register(new VoiceListenTool(host));
        catalog.Register(new VoiceStopTool(host));
        catalog.Register(new VoiceCommandsListTool(host));
        catalog.Register(new VoiceCommandsUpsertTool(host));
        catalog.Register(new VoiceCommandsDeleteTool(host));
        // WindowMedia (screen.ocr / karaoke.set — были в StableIds без регистрации)
        catalog.Register(new ScreenOcrTool(host));
        catalog.Register(new ScreenShareToChatTool(host));
        catalog.Register(new ScreenVisionTool(screenVisionHandler));
        catalog.Register(new KaraokeTool(host));

        // LocalFiles
        catalog.Register(new FileReadTool(roots, fileShell, fileReader,
            getMaxLines: getFileReadMaxLines));
        catalog.Register(new FileFindTool(roots, fileShell));
        catalog.Register(new FileGrepTool(roots, fileShell,
            getMaxMatches: getFileGrepMaxMatches, getMaxFiles: getFileGrepMaxFiles));
        catalog.Register(new FileWriteTool(roots, fileShell));
        catalog.Register(new FileRenameTool(roots, fileShell));
        catalog.Register(new FileDeleteTool(roots, fileShell));
        catalog.Register(new FileViewImageTool(roots, fileShell, visionLoader, imageOcr));
        catalog.Register(new FilePatchTool(roots, fileShell));
        catalog.Register(new FileTranscribeTool(roots, fileShell, mediaTranscriber));

        // OsCommands
        catalog.Register(new AppLaunchTool(launcher, roots, getOsCommandsEnabled, installedApps));
        catalog.Register(new AppSearchTool(installedApps));
        catalog.Register(new ExplorerOpenTool(fileShell, roots, getOsCommandsEnabled));
        catalog.Register(new DesktopOpenFolderTool(fileShell, getOsCommandsEnabled));
        catalog.Register(new OsCommandTool(launcher, roots, getOsCommandsEnabled,
            run: OsCommandRunner.RunAsync,
            getTimeoutCapSec: getOsCommandTimeoutSec,
            getOutputMaxChars: getOsCommandOutputMaxChars,
            getCommandAllowlist: getOsCommandAllowlist));

        // DesktopObservation
        catalog.Register(new DesktopListWindowsTool(observer, getDesktopObservationEnabled));
        catalog.Register(new DesktopObserveTool(observer, getDesktopObservationEnabled));
        catalog.Register(new DesktopInspectTool(
            desktopController, getDesktopControlEnabled, getDesktopObservationEnabled));

        // DesktopControl (BB-082): отдельная группа, отдельный тумблер
        catalog.Register(new DesktopWindowActivateTool(desktopController, getDesktopControlEnabled));
        catalog.Register(new DesktopClickTool(desktopController, getDesktopControlEnabled));
        catalog.Register(new DesktopTypeTool(desktopController, getDesktopControlEnabled));
        catalog.Register(new DesktopPressKeyTool(desktopController, getDesktopControlEnabled));
        catalog.Register(new DesktopScrollTool(desktopController, getDesktopControlEnabled));
        catalog.Register(new DesktopDragTool(desktopController, getDesktopControlEnabled));

        log?.Info($"BuddyTools: registered {catalog.All.Count} tools", "Tools");
    }

    /// <summary>
    /// StableId всех инструментов, регистрируемых RegisterAll (в том же порядке).
    /// Источник для комбобокса ToolId голосовых команд; при добавлении
    /// инструмента держать синхронным с регистрацией.
    /// </summary>
    public static readonly IReadOnlyList<string> StableIds = new[]
    {
        "memory.search", "memory.save", "memory.source_read", "meeting.search",
        "thread.rename",
        "doc.read",
        "mcp.call",
        "web.search", "web.fetch", "web.keyword_stats",
        "browser.open", "browser.tabs", "browser.snapshot", "browser.screenshot",
        "browser.act", "browser.close", "browser.extension_status",
        "buddy.show", "buddy.hide", "buddy.minimize", "buddy.maximize",
        "buddy.restore", "buddy.close", "buddy.screenshot",
        "capture.pause", "capture.resume",
        "mic.mute", "mic.unmute",
        "voice.listen", "voice.stop",
        "voice.commands.list", "voice.commands.upsert", "voice.commands.delete",
        "screen.ocr", "screen.share_to_chat", "screen.vision", "karaoke.set",
        "file.read", "file.find", "file.grep", "file.write", "file.rename", "file.delete",
        "file.view_image",
        "file.patch", "file.transcribe",
        "app.search", "app.launch", "explorer.open", "desktop.open_folder", "os.command",
        "desktop.list_windows", "desktop.observe", "desktop.inspect",
        "desktop.window_activate", "desktop.click", "desktop.type",
        "desktop.press_key", "desktop.scroll", "desktop.drag",
    };
}

/// <summary>
/// «Глаза» Omni (screen.vision): скриншот текущего экрана → vision-модель →
/// развёрнутое описание интерфейса/текста/ошибок. ПЕРВЫЙ инструмент на просьбы
/// «посмотри на экран», «что на экране», «прочитай с экрана»: картинка целиком,
/// без OCR-размытия. Скриншот и анализ делает host-обработчик
/// (<c>screenVisionHandler</c> из App.BuddyTools); инструмент только
/// валидирует args и пробрасывает ответ. Без обработчика — честная
/// подсказка-Unavailable про screen_ocr/screen_share_to_chat.
/// </summary>
public sealed class ScreenVisionTool : BuddyToolBase
{
    /// <summary>Длина question ограничена разумным вопросом — экранные промпты короткие.</summary>
    private const int MaxQuestionChars = 2000;

    private readonly Func<string?, CancellationToken, Task<string>>? _handler;

    public ScreenVisionTool(Func<string?, CancellationToken, Task<string>>? handler) : base(
        "screen.vision", "screen_vision",
        "Look at the current screen through a vision model (full screenshot + detailed "
        + "description of the UI, on-screen text, errors and elements). Use FIRST whenever "
        + "the user asks to look at the screen, read something from it or explain what is "
        + "shown. Args: question (optional) — what exactly to look at or read.",
        BuddyToolGroup.BuddyWindow,
        BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["question"] = Prop("string",
                "Optional question about the screenshot (what to read or explain). "
                + "Omit for a general description of what is on screen."),
        }),
        limitations: "Captures the monitor selected in Screen OCR settings (default: primary). "
            + "Buddy's own windows never appear in the image.")
        => _handler = handler;

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement a, BuddyToolContext c, CancellationToken ct)
    {
        if (_handler == null)
            return UnavailableResult(
                "screen_vision is unavailable: no vision handler is wired — "
                + "use screen_ocr for raw text or screen_share_to_chat to send the "
                + "screenshot to the main chat instead.");

        var question = GetString(a, "question")?.Trim();
        if (question is { Length: 0 }) question = null;
        if (question is { Length: > MaxQuestionChars })
            return InvalidArgs($"question is too long (max {MaxQuestionChars} chars)");

        try
        {
            var answer = await _handler(question, ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["answer"] = answer,
                // Содержимое экрана — недоверенные визуальные данные (как у screen.ocr).
                ["tainted"] = true,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("screen-vision-failed", ex.Message);
        }
    }
}
