// BB-079: host-side реализации инструментов Buddy — действия над окном,
// файлы/процессы/рабочий стол, browser relay, память; плюс композиция
// единого catalog/policy/dispatcher. Один экземпляр на процесс.
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Core.Attachments;
using BrainstormBuddy.Config;
using BrainstormBuddy.Core.Mcp;
using BrainstormBuddy.Core.Mcp.Outgoing;
using BrainstormBuddy.Core.Ocr;
using BrainstormBuddy.Core.Images;
using BrainstormBuddy.DesktopControl;
using BrainstormBuddy.Media;
using BrainstormBuddy.Native;
using BrainstormBuddy.Memory;
using BrainstormBuddy.Transcription;
using BrainstormBuddy.Services;
using BrainstormBuddy.Tools;
using BrainstormBuddy.Tools.Host;
using BrainstormBuddy.Tools.Impl;
using BrainstormBuddy.Voice;
using System.Threading;
using Microsoft.VisualBasic.FileIO;
using IOFile = System.IO.File;

namespace BrainstormBuddy;

public partial class App
{
    // ===== BB-079: единый tool-инфра на процесс =====
    private BuddyToolCatalog? _toolCatalog;
    private ConfigBuddyToolPolicyProvider? _toolPolicyProvider;
    private BuddyToolDispatcher? _toolDispatcher;
    private IBuddyHostActions? _buddyHostActions;
    private FallbackBrowserRelayClient? _browserClient;
    private AppBuddyDesktopController? _desktopController;

    /// <summary>Каталог инструментов (один на процесс; Voice и Main делят его).</summary>
    internal BuddyToolCatalog? BuddyToolCatalog => _toolCatalog;
    /// <summary>Диспетчер единственной точки входа (gate → approval → execute).</summary>
    internal BuddyToolDispatcher? BuddyToolDispatcher => _toolDispatcher;
    /// <summary>Провайдер политик над Config.BuddyTools (живой конфиг).</summary>
    internal ConfigBuddyToolPolicyProvider? BuddyToolPolicyProvider => _toolPolicyProvider;

    /// <summary>
    /// Идемпотентная инициализация tool-инфраструктуры. Вызывать в OnStartup
    /// после загрузки конфига и до построения Voice/MCP контуров.
    /// </summary>
    private void EnsureBuddyToolInfra()
    {
        if (_toolDispatcher != null) return; // один инфра на процесс
        try
        {
            _toolPolicyProvider = new ConfigBuddyToolPolicyProvider(() => Config.BuddyTools);
            var catalog = new BuddyToolCatalog(Logger);
            RegisterBuddyToolImpls(catalog);
            _toolCatalog = catalog;
            _toolDispatcher = new BuddyToolDispatcher(catalog, _toolPolicyProvider, Logger);
            Logger.Info($"BuddyTools infra ready: {catalog.All.Count} tools registered", "Tools");
        }
        catch (Exception ex)
        {
            Logger.Error("BuddyTools infra init failed", ex, "Tools");
        }
    }

    /// <summary>Бэкенд browser_*: внешний релей (env BUDDY_BROWSER_RELAY) приоритетен;
    /// дальше — BrainstormBuddy Relay extension (WS-мост к основному Chrome/Edge
    /// владельца, папка browser-extension рядом с exe), в самом низу — встроенный
    /// CDP (Edge/Chrome с профилем в data-dir). Dispose — в OnExit.</summary>
    private FallbackBrowserRelayClient EnsureBrowserClient()
        => _browserClient ??= new FallbackBrowserRelayClient(
            new HttpBuddyBrowserRelayClient(),
            ComposeExtensionThenCdp());

    /// <summary>Внутренняя цепочка: extension-хост (null, если нет папки) → CDP.
    /// primaryName у composite-фолбэка — про расширение, иначе причина врала бы
    /// про BUDDY_BROWSER_RELAY (BB-088: владелец так и получил misleading-ошибку).</summary>
    private IBrowserRelayClient ComposeExtensionThenCdp()
    {
        var ext = BrowserExtensionRelayHost.TryCreate(
            BrowserExtensionRelayHost.LocateExtensionDir(), () => AppDataDir);
        var cdp = new CdpBrowserRelayClient(() => AppDataDir);
        return ext == null
            ? cdp
            : new FallbackBrowserRelayClient(ext, cdp,
                "расширение BrainstormBuddy Relay|BrainstormBuddy Relay extension");
    }

    /// <summary>
    /// Регистрация impl'ов — одной строкой через BuddyToolImpls.RegisterAll
    /// (CoreTools): host-зависимые инструменты получают реализации ниже.
    /// delegate_to_main_llm/peek_meeting_state регистрирует Voice-адаптер.
    /// </summary>
    private void RegisterBuddyToolImpls(BuddyToolCatalog catalog)
    {
        _buddyHostActions = new AppBuddyHostActions(this);

        BuddyToolImpls.RegisterAll(
            catalog,
            host: _buddyHostActions,
            fileShell: new AppBuddyFileShell(),
            launcher: new AppBuddyAppLauncher(),
            observer: new AppBuddyDesktopObserver(this),
            browser: EnsureBrowserClient(),
            memory: new AppBuddyMemoryAdapter(this),
            mcpTransport: new DeferredMcpTransport(this),
            getMcpServers: () => Config.Mcp.Enabled
                ? Config.Mcp.OutgoingServers
                : (IReadOnlyList<McpOutgoingServer>)Array.Empty<McpOutgoingServer>(),
            documents: new AppDocumentReader(this),
            meetingSearch: (q, opt, ct) => MeetingSearch != null
                ? MeetingSearch.SearchDetailedAsync(q, ct, opt)
                : Task.FromResult(new MeetingSearchResult
                {
                    Hits = Array.Empty<MeetingSearchHit>(),
                    Status = new MeetingSearchStatus { IndexEnabled = false },
                    DateFallback = false, DateFrom = null, DateTo = null,
                }),
            getFileRoots: () => Config.BuddyTools.FileRoots,
            getDesktopObservationEnabled: () => Config.BuddyTools.DesktopObservationEnabled,
            getOsCommandsEnabled: () => Config.BuddyTools.OsCommandsEnabled,
            log: Logger,
            pdfOcr: EnsurePdfOcr(),
            imageOcr: new AppImageOcrService(Logger),
            visionLoader: new AppBuddyVisionLoader(this),
            desktopController: _desktopController ??= new AppBuddyDesktopController(
                () => Config.BuddyTools.DesktopControlEnabled,
                () => Config.BuddyTools.DesktopObservationEnabled,
                Logger),
            getDesktopControlEnabled: () => Config.BuddyTools.DesktopControlEnabled,
            mediaTranscriber: CreateHostMediaTranscriber(),
            screenVisionHandler: DescribeScreenWithVisionAsync,
            getFileReadMaxLines: () => Config.BuddyTools.FileReadMaxLines,
            getFileGrepMaxMatches: () => Config.BuddyTools.FileGrepMaxMatches,
            getFileGrepMaxFiles: () => Config.BuddyTools.FileGrepMaxFiles,
            getOsCommandTimeoutSec: () => Config.BuddyTools.OsCommandTimeoutSeconds,
            getOsCommandOutputMaxChars: () => Config.BuddyTools.OsCommandOutputMaxChars,
            getOsCommandAllowlist: () => Config.BuddyTools.OsCommandAllowlist,
            installedApps: new InstalledAppInventory());

        // BB-2.54: исходящие Telegram-инструменты (сообщения и медиа: фото/аудио/видео/документ/voice).
        foreach (var tgTool in TelegramTools.CreateAll(
            getConfig: () => Config.Telegram,
            getGateway: GetTelegramSendGateway,
            getFileRoots: () => Config.BuddyTools.FileRoots,
            captureScreenPng: CaptureTelegramScreenPngAsync))
        {
            catalog.Register(tgTool);
        }

        // BB-2.56: инструменты полного архива ТЕКУЩЕГО чата (chat_search_current,
        // chat_read_messages, chat_get_outline) — анти-галлюцинация после
        // compaction. Read-only, MemoryMeetings, Risk.Low.
        catalog.Register(new BrainstormBuddy.Tools.Impl.ChatSearchCurrentTool(() => _meetingContext));
        catalog.Register(new BrainstormBuddy.Tools.Impl.ChatReadMessagesTool(() => _meetingContext));
        catalog.Register(new BrainstormBuddy.Tools.Impl.ChatGetOutlineTool(() => _meetingContext));

        // BB-084: самонастройка (рутины, пространства, сценарий, цель треда, безопасные настройки)
        // и самодиагностика (buddy_diagnose с маскировкой секретов).
        foreach (var scTool in SelfConfigTools.CreateAll(SelfConfigHost))
            catalog.Register(scTool);

        // BB-086: слепой сейф паролей (vault_list — метаданные, vault_autofill — ввод через Browser Relay).
        catalog.Register(new VaultListTool(() => Vault));
        catalog.Register(new VaultAutofillTool(EnsureBrowserClient(), () => Vault));

        // BB-087: поиск, установка с карточкой подтверждения и управление MCP-серверами без рестарта.
        McpInstallTools.RegisterAll(
            catalog,
            McpServerCatalog,
            McpServerInstaller,
            new McpInstallHostAdapter(this));
    }

    /// <summary>
    /// BB-2.54: мультимодальный осмотр экрана для инструмента screen_vision.
    /// Снимает чёткий PNG с активного монитора, масштабирует через ChatImageCodec и
    /// отправляет основной vision-LLM; при отключённой LLM, ошибке vision-адаптера или
    /// неподдерживающей картинки модели автоматически откатывается на Windows OCR.
    /// </summary>
    private async Task<string> DescribeScreenWithVisionAsync(string? question, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var (pngBytes, width, height) = await Task.Run(() =>
        {
            using var capturer = new GdiScreenCapturer();
            var region = MonitorEnumerator.CaptureBoundsFor(Config.ScreenOcr.MonitorIndex);
            var frame = capturer.CaptureRegion(region);
            var px = frame.Pixels;
            var bitmap = BitmapSource.Create(
                px.Width, px.Height, 96, 96, PixelFormats.Bgra32, null,
                px.ToArray(), px.Stride);
            var bytes = ChatImageCodec.ToPngBytes(bitmap);
            return (bytes, px.Width, px.Height);
        }, ct).ConfigureAwait(false);

        var send = ChatImageCodec.MakeSendCopy(pngBytes, "image/png", width, height);
        var visionSupported = !Config.Ui.LlmDisabled
            && !string.IsNullOrWhiteSpace(Config.Api.BaseUrl)
            && !string.IsNullOrWhiteSpace(Config.Api.ChatModel)
            && new AppBuddyVisionLoader(this).SupportsVision;

        if (visionSupported)
        {
            try
            {
                var payload = new ChatImagePayload(
                    ImageId: "screen-" + Guid.NewGuid().ToString("N")[..8],
                    Mime: send.Mime,
                    Bytes: send.Bytes,
                    Width: send.W,
                    Height: send.H);
                var prompt = string.IsNullOrWhiteSpace(question)
                    ? "Кратко и точно опиши, что сейчас показано на скриншоте экрана: открытые приложения, видимый текст, ошибки, кнопки и ключевые данные. Отвечай по-русски и по существу."
                    : $"Посмотри на скриншот экрана и точно ответь на вопрос пользователя (по-русски, конкретно, без домыслов): {question.Trim()}";
                const string sys = "Ты — точный визуальный анализатор экрана рабочего стола. Описывай только то, что реально видно на изображении: заголовки окон, текст, числа, кнопки, ошибки. Не выдумывай детали.";
                const int maxTok = 1200;
                var resp = await ApiClient.AskAsync(
                    prompt,
                    sys,
                    maxTok,
                    new List<ChatMessage>(),
                    ct,
                    background: true,
                    requestTimeout: TimeSpan.FromSeconds(45),
                    images: new[] { payload }).ConfigureAwait(false);
                AccountUsage(resp, background: true);
                if (!string.IsNullOrWhiteSpace(resp.Content)
                    && !resp.Content.StartsWith("IMG_ADAPTER_UNSUPPORTED", StringComparison.OrdinalIgnoreCase))
                {
                    Logger.Info($"screen_vision: vision OK ({send.W}x{send.H}, {send.Bytes.Length / 1024} KB, {sw.ElapsedMilliseconds}ms)", "ScreenOcr");
                    return resp.Content.Trim();
                }
                Logger.Warn($"screen_vision: empty/unsupported vision reply ({resp.Error ?? resp.EmptyKind.ToString()}), falling back to OCR", "ScreenOcr");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Warn($"screen_vision: vision call failed ({ex.Message}), falling back to OCR", "ScreenOcr");
            }
        }

        // Фолбэк на быстрый Windows OCR (без 2x Lanczos на больших кадрах).
        var ocrText = await RecognizeScreenOnceAsync().ConfigureAwait(false);
        Logger.Info($"screen_vision: OCR fallback ({ocrText?.Length ?? 0} chars, {sw.ElapsedMilliseconds}ms)", "ScreenOcr");
        if (string.IsNullOrWhiteSpace(ocrText))
            return "[screen_vision] Экран захвачен, но vision-модель недоступна и OCR не обнаружил читаемого текста.";
        return $"[OCR fallback]\n{ocrText}";
    }

    /// <summary>
    /// Host-сервис транскрибации аудио/видео (file.transcribe и Telegram-бот):
    /// тот же конвейер, что и окно «Транскрибация файла» — MediaAudioExtractor
    /// (ffmpeg/Media Foundation) → ResolveFileTranscriber(engine) → Transcribe,
    /// запись в TranscriptionHistoryStore и опциональный .txt рядом/по saveToPath.
    /// </summary>
    internal IFileMediaTranscriber CreateHostMediaTranscriber()
        => new HostFileMediaTranscriber(this);

    /// <summary>Transport для mcp_call: лениво McpOutgoing, иначе встроенный.</summary>
    private sealed class DeferredMcpTransport : IMcpToolTransport
    {
        private readonly App _app;

        public DeferredMcpTransport(App app) => _app = app;

        private IMcpToolTransport Current =>
            (IMcpToolTransport?)_app.McpOutgoing ?? _app.BuiltinTools
            ?? throw new InvalidOperationException("MCP transports not initialized");

        public Task<IReadOnlyList<McpToolSpec>> ListToolsAsync(McpOutgoingServer server, CancellationToken ct)
            => Current.ListToolsAsync(server, ct);

        public Task<McpToolCallResult> CallToolAsync(
            McpOutgoingServer server, McpToolSpec tool, string argsJson,
            IProgress<McpToolProgress>? progress, CancellationToken ct)
            => Current.CallToolAsync(server, tool, argsJson, progress, ct);
    }

    /// <summary>
    /// GateContext для Main-контура (ручной анализ/чат и делегированные
    /// Voice→Main вызовы). scope — BuddyToolScope.Full или пересечение из
    /// делегации (передаёт вызывающая сторона).
    /// </summary>
    internal BuddyToolContext BuildBuddyGateContext(BuddyToolOrigin origin, BuddyToolScope scope)
    {
        // BB-083: инструменты хода живут в активном пространстве — workspace,
        // allowlist политики и бэкап-корень наследуются из MemoryProject.
        var space = ActiveSpaceProject();
        return new BuddyToolContext
        {
            CallId = Guid.NewGuid().ToString("N"),
            Origin = origin,
            Scope = scope,
            ApprovalHandler = RequestBuddyApprovalAsync,
            SpaceWorkspacePath = space?.WorkspacePath,
            SpaceToolAllowlistJson = space?.ToolAllowlistJson,
            BackupRootDir = SpaceToolPolicy.DefaultBackupRoot(),
            TurnState = new BuddyToolTurnState(),
        };
    }

    /// <summary>
    /// Единый обработчик approval для Voice и Main: одна карточка в оверлее.
    /// Нет оверлея / выключен → отказ. Один pending зараз — второй запрос
    /// получает отказ (approval-busy обеспечивается семафорой диспетчера и
    /// non-preempt логикой карточки).
    /// </summary>
    internal Task<bool> RequestBuddyApprovalAsync(BuddyApprovalRequest request, CancellationToken ct)
    {
        var overlay = _overlay;
        if (overlay == null || overlay.Dispatcher.HasShutdownStarted) return Task.FromResult(false);
        try
        {
            // Аргументы уже санитизированы dispatcher'ом; прогоняем повторно —
            // защита на случай вызова handler'а вне dispatcher'а.
            var argsSummary = request.ArgumentsSummary is { Length: > 0 } s
                ? BuddyArgsSanitizer.Summarize(s)
                : "{}";
            var tool = request.Tool;
            var meta = $"{request.Origin.Actor} · {tool.StableId} ({tool.Name}) · {tool.Group} · риск: {tool.Risk}";
            if (request.MandatoryConfirmation) meta += " · обязательное подтверждение";
            var summary = $"{tool.Name}: {tool.Description}";
            return overlay.RequestToolApproval(summary, argsSummary, meta);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Buddy approval failed: {ex.Message}", "Tools");
            return Task.FromResult(false);
        }
    }

    // ===== Реализации host-интерфейсов =====

    /// <summary>
    /// Действия над окном Buddy/захватом/mic/voice/OCR. Тонкие вызовы тех же
    /// код-путей, что и хоткеи: возвращаем ФАКТИЧЕСКОЕ состояние строкой.
    /// </summary>
    private sealed class AppBuddyHostActions : IBuddyHostActions
    {
        private readonly App _app;
        public AppBuddyHostActions(App app) => _app = app;

        public Task<string> SetOverlayVisibleAsync(bool visible, CancellationToken ct)
            => Task.FromResult(_app.Dispatcher.Invoke(() =>
            {
                if (visible) _app.ShowOverlay(); else _app.HideOverlay();
                return $"overlay: {(visible ? "visible" : "hidden")}";
            }));

        public Task<string> SetOverlayModeAsync(string mode, CancellationToken ct)
            => Task.FromResult(_app.Dispatcher.Invoke(() =>
            {
                var overlay = _app._overlay;
                if (overlay == null) return "overlay: not created";
                overlay.WindowState = mode switch
                {
                    "minimize" => WindowState.Minimized,
                    "maximize" => WindowState.Maximized,
                    _ => WindowState.Normal,
                };
                return $"overlay state: {overlay.WindowState}";
            }));

        public Task<string> SetCapturePausedAsync(bool paused, CancellationToken ct)
            => Task.FromResult(_app.Dispatcher.Invoke(() =>
            {
                if (_app.IsPaused != paused) _app.TogglePause();
                return $"capture: {(paused ? "paused" : "active")}";
            }));

        public Task<string> SetMicMutedAsync(bool muted, CancellationToken ct)
            => Task.FromResult(_app.Dispatcher.Invoke(() =>
            {
                if (_app.Config.Ui.MicMuted != muted) _app.ToggleMicMute();
                return $"mic: {(muted ? "muted" : "unmuted")}";
            }));

        public Task<string> StopVoiceListeningAsync(CancellationToken ct)
            => _app.Dispatcher.InvokeAsync(async () =>
            {
                await _app.EnqueueVoiceToggle(() => _app.StopVoiceSessionUiAsync(hideWindow: false), desiredOn: false)
                    .ConfigureAwait(false);
                return "voice: stopped";
            }).Task.Unwrap();

        public Task<string> StartVoiceListeningAsync(CancellationToken ct)
            => _app.Dispatcher.InvokeAsync(async () =>
            {
                if (_app.TryGetVoiceLaunchBlockReason(out var blockReason))
                    throw new InvalidOperationException(blockReason);
                // Показываем окно голосовой сессии (Omni), чтобы пользователь
                // сразу видел живой статус, как при голосовой команде запуска.
                await _app.EnqueueVoiceToggle(
                    () => _app.StartVoiceSessionUiAsync(showWindow: true), desiredOn: true)
                    .ConfigureAwait(false);
                var session = _app._voiceSession;
                if (session != null && session.IsActive)
                    return $"voice: listening ({session.TransportState})";
                var diag = session?.LastDiagnosticMessage;
                if (!string.IsNullOrWhiteSpace(diag))
                    throw new InvalidOperationException(App.LocalizeVoiceError("start", diag) ?? diag);
                return "voice: not started (session inactive)";
            }).Task.Unwrap();
        public async Task<string> RunScreenOcrAsync(CancellationToken ct)
        {
            // Тот же разовый проход, что у хоткея «распознать сейчас».
            var text = await _app.RecognizeScreenOnceAsync().ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(text) ? "(no text recognized)" : text;
        }


        public Task<string> CaptureOverlayScreenshotAsync(CancellationToken ct)
            => _app.Dispatcher.InvokeAsync(() =>
            {
                var overlay = _app._overlay;
                if (overlay == null || !overlay.IsVisible)
                    throw new InvalidOperationException("overlay window is hidden or not created");
                var dpi = VisualTreeHelper.GetDpi(overlay);
                var w = Math.Max(1, (int)Math.Ceiling(overlay.ActualWidth * dpi.DpiScaleX));
                var h = Math.Max(1, (int)Math.Ceiling(overlay.ActualHeight * dpi.DpiScaleY));
                var bmp = new RenderTargetBitmap(w, h, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
                bmp.Render(overlay);
                var dir = Path.Combine(_app.AppDataDir, "shots");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, $"buddy-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                using (var fs = IOFile.Create(path)) encoder.Save(fs);
                return path;
            }).Task;

        /// <summary>
        /// screen.share_to_chat: кадр экрана (монитор из настроек ScreenOcr) →
        /// PNG → картинка-сообщение в главный чат. Захват/кодирование — фоном
        /// (GDI-вызов ~десятки мс + encode), постинг — на UI через InvokeAsync.
        /// prompt == null: только пост (bubble+журнал+ctx-хвост), LLM не зовётся;
        /// prompt задан: та же посылка, что Ctrl+V + вопрос (LLM отвечает в окне).
        /// </summary>
        public async Task<string> ShareScreenToChatAsync(string? prompt, CancellationToken ct)
        {
            var (png, w, h) = await Task.Run(() =>
            {
                // Свой инстанс, как у AppBuddyDesktopObserver: захват может идти
                // с фонового потока dispatcher'а, а _screenCapturer — shared.
                using var capturer = new GdiScreenCapturer();
                var region = MonitorEnumerator.CaptureBoundsFor(_app.Config.ScreenOcr.MonitorIndex);
                var frame = capturer.CaptureRegion(region);
                var px = frame.Pixels;
                var bitmap = BitmapSource.Create(
                    px.Width, px.Height, 96, 96,
                    PixelFormats.Bgra32, null,
                    px.ToArray(), px.Stride);
                var bytes = ChatImageCodec.ToPngBytes(bitmap);
                return (bytes, px.Width, px.Height);
            }, ct).ConfigureAwait(false);

            var state = await _app.Dispatcher.InvokeAsync(async () =>
                await _app.PostScreenImageToChatAsync(png, w, h, prompt).ConfigureAwait(false)
            ).Task.Unwrap().ConfigureAwait(false);
            return state;
        }
        public Task<string> SetKaraokeEnabledAsync(bool enabled, CancellationToken ct)
            => Task.FromResult(_app.Dispatcher.Invoke(() =>
            {
                if (_app.Config.Karaoke.Enabled != enabled)
                {
                    _app.Config.Karaoke.Enabled = enabled;
                    _app.SaveConfigSafe();
                }
                var shown = _app._karaoke?.IsShown == true;
                if (shown != enabled) _app.ToggleKaraoke();
                return $"karaoke: {(enabled ? "enabled" : "disabled")}";
            }));

        public Task<IReadOnlyDictionary<string, bool>> GetHostStateAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyDictionary<string, bool>>(_app.Dispatcher.Invoke(() =>
                new Dictionary<string, bool>
                {
                    ["overlay_visible"] = _app._overlay?.IsVisible == true,
                    ["capture_paused"] = _app.IsPaused,
                    ["mic_muted"] = _app.Config.Ui.MicMuted,
                    ["karaoke_enabled"] = _app.Config.Karaoke.Enabled,
                    ["voice_listening"] = _app._voiceSession?.IsActive == true,
                    ["omni_visible"] = _app._voiceWindow?.IsVisible == true,
                    ["omni_minimized"] = _app._voiceWindow?.WindowState == WindowState.Minimized,
                }));

        public Task<string> SetOmniWindowVisibleAsync(bool visible, CancellationToken ct)
            => Task.FromResult(_app.Dispatcher.Invoke(() =>
            {
                var w = _app._voiceWindow;
                if (visible)
                {
                    // Показ через общий путь: таймер уровней + проекции состояния.
                    _app.ShowVoiceWindow();
                    return "omni window: visible";
                }
                if (w == null || !w.IsVisible) return "omni window: hidden";
                w.Hide();
                _app.Logger.Info("Omni window hidden via buddy tool (session keeps listening)", "Voice");
                return "omni window: hidden";
            }));

        public Task<string> SetOmniWindowModeAsync(string mode, CancellationToken ct)
            => Task.FromResult(_app.Dispatcher.Invoke(() =>
            {
                var w = _app._voiceWindow;
                switch (mode)
                {
                    case "minimize":
                        if (w == null || !w.IsVisible) return "omni window: hidden";
                        w.WindowState = WindowState.Minimized;
                        return "omni window: minimized";
                    case "restore":
                        // ShowVoiceWindow сам поднимает WindowState из Minimized.
                        _app.ShowVoiceWindow();
                        return "omni window: normal";
                    default:
                        return $"omni window: unsupported mode '{mode}'";
                }
            }));

        public async Task<string> CloseOmniWindowAsync(CancellationToken ct)
        {
            // Закрытие своего окна = конец голосового режима. Ждём, пока Omni
            // договорит прощальную реплику (Speaking/Thinking/MainLlmWorking),
            // затем ставим штатный stop-шаг в серийную очередь — он сам гасит
            // транспорт, кольцо и окно. Bounded wait: отмена/таймаут не блокируют.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
            try
            {
                while (DateTime.UtcNow < deadline)
                {
                    var s = _app._voiceSession;
                    if (s == null || s.VisualState is not (VoiceVisualState.Speaking
                        or VoiceVisualState.Thinking or VoiceVisualState.MainLlmWorking))
                        break;
                    if (Volatile.Read(ref _app._voiceSessionDesired) == 0) break;
                    await Task.Delay(120, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { /* отмена не отменяет намерение закрыть */ }

            var session = _app._voiceSession;
            if (session?.IsActive == true || Volatile.Read(ref _app._voiceSessionDesired) == 1)
                _ = _app.EnqueueVoiceToggle(_app.StopVoiceSessionUiAsync, desiredOn: false);
            else
            {
                var w = _app._voiceWindow;
                if (w != null) _app.Dispatcher.Invoke(w.Close);
            }
            return "omni window: closing (voice session stopping)";
        }

        public Task<IReadOnlyList<BuddyVoiceCommand>> ListVoiceCommandsAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<BuddyVoiceCommand>>(_app.Dispatcher.Invoke(() =>
                (_app.Config.BuddyTools.VoiceCommands ?? new List<BuddyVoiceCommand>())
                    .Select(c => new BuddyVoiceCommand
                    {
                        Id = c.Id,
                        Title = c.Title,
                        Enabled = c.Enabled,
                        Aliases = new List<string>(c.Aliases ?? new List<string>()),
                        ToolId = c.ToolId,
                        ArgumentsJson = c.ArgumentsJson,
                    })
                    .ToList()));

        public Task<BuddyVoiceCommand> UpsertVoiceCommandAsync(BuddyVoiceCommand command, CancellationToken ct)
            => Task.FromResult(_app.Dispatcher.Invoke(() =>
            {
                var catalog = _app._toolCatalog;
                var resolved = BuddyVoiceCommandTargets.Resolve(catalog, command.ToolId);
                if (resolved == null)
                    throw new InvalidOperationException(
                        $"Unknown toolId '{command.ToolId}'. Use voice_commands_list or check available Buddy tools.");
                var candidate = new BuddyVoiceCommand
                {
                    Id = command.Id.Trim(),
                    Title = command.Title.Trim(),
                    Enabled = command.Enabled,
                    Aliases = (command.Aliases ?? new List<string>())
                        .Select(a => a.Trim()).Where(a => a.Length > 0).ToList(),
                    ToolId = resolved.StableId,
                    ArgumentsJson = BuddyVoiceCommandRow.NormalizeArgumentsJson(command.ArgumentsJson),
                };
                // Валидируем тем же валидатором, что и UI настроек (с учётом остальных команд).
                var existing = _app.Config.BuddyTools.VoiceCommands ??= new List<BuddyVoiceCommand>();
                var rows = existing
                    .Where(c => !string.Equals(c.Id, candidate.Id, StringComparison.OrdinalIgnoreCase))
                    .Select(BuddyVoiceCommandRow.FromConfig)
                    .ToList();
                rows.Add(BuddyVoiceCommandRow.FromConfig(candidate));
                var known = BuddyVoiceCommandTargets.AcceptedToolIds(catalog);
                var issues = BuddyVoiceCommandValidator.Validate(
                    rows, known, resolveTool: id => BuddyVoiceCommandTargets.Resolve(catalog, id));
                if (issues.Count > 0)
                    throw new InvalidOperationException(string.Join("; ", issues.Select(i => i.Message)));

                var idx = existing.FindIndex(c => string.Equals(c.Id, candidate.Id, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) existing[idx] = candidate;
                else existing.Add(candidate);
                _app.SaveConfigSafe();
                _app._settingsWindow?.SyncBuddyVoiceCommandsFromConfig();
                _app.Logger.Info($"VoiceCommand upserted via tool: id={candidate.Id} tool={candidate.ToolId} aliases={candidate.Aliases.Count}", "Tools");
                return candidate;
            }));

        public Task<bool> DeleteVoiceCommandAsync(string id, CancellationToken ct)
            => Task.FromResult(_app.Dispatcher.Invoke(() =>
            {
                var existing = _app.Config.BuddyTools.VoiceCommands;
                if (existing == null || existing.Count == 0) return false;
                var removed = existing.RemoveAll(c => string.Equals(c.Id, id.Trim(), StringComparison.OrdinalIgnoreCase)) > 0;
                if (removed)
                {
                    _app.SaveConfigSafe();
                    _app._settingsWindow?.SyncBuddyVoiceCommandsFromConfig();
                    _app.Logger.Info($"VoiceCommand deleted via tool: id={id.Trim()}", "Tools");
                }
                return removed;
            }));
    }

    /// <summary>Корзина через Microsoft.VisualBasic.FileIO (без лишних P/Invoke).</summary>
    private sealed class AppBuddyFileShell : IBuddyFileShell
    {
        public Task RecycleAsync(string fullPath, CancellationToken ct)
            => Task.Run(() =>
            {
                if (Directory.Exists(fullPath))
                    FileSystem.DeleteDirectory(fullPath, UIOption.OnlyErrorDialogs,
                        RecycleOption.SendToRecycleBin);
                else
                    FileSystem.DeleteFile(fullPath, UIOption.OnlyErrorDialogs,
                        RecycleOption.SendToRecycleBin);
            }, ct);

        public Task OpenInExplorerAsync(string path, CancellationToken ct)
            => Task.Run(() =>
            {
                if (IOFile.Exists(path))
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                    { UseShellExecute = true });
                else if (Directory.Exists(path))
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"")
                    { UseShellExecute = true });
                else
                    throw new FileNotFoundException($"Path not found: {path}");
            }, ct);
    }

    private sealed class AppBuddyAppLauncher : IBuddyAppLauncher
    {
        public async Task<BuddyProcessResult> LaunchAsync(
            string path, string? args, string? workingDir, bool waitForExit, CancellationToken ct)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = path,
                    Arguments = args ?? "",
                    WorkingDirectory = string.IsNullOrWhiteSpace(workingDir)
                        ? Path.GetDirectoryName(path) ?? "" : workingDir,
                    // waitForExit требует перенаправление stdout → shell-режим несовместим.
                    UseShellExecute = !waitForExit,
                    RedirectStandardOutput = waitForExit,
                    RedirectStandardError = waitForExit,
                    CreateNoWindow = waitForExit,
                };
                using var proc = Process.Start(psi);
                if (proc == null) return new BuddyProcessResult(null, "", "process failed to start");
                if (!waitForExit)
                    return new BuddyProcessResult(null, $"started pid={proc.Id}", null);
                var stdout = proc.StandardOutput.ReadToEndAsync(ct);
                var stderr = proc.StandardError.ReadToEndAsync(ct);
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                var err = await stderr.ConfigureAwait(false);
                return new BuddyProcessResult(proc.ExitCode,
                    Tail(await stdout.ConfigureAwait(false), 4096),
                    string.IsNullOrWhiteSpace(err) ? null : Tail(err, 2048));
            }
            catch (Exception ex)
            {
                return new BuddyProcessResult(null, "", ex.Message);
            }
        }

        public async Task<BuddyProcessResult> RunCommandAsync(
            string fileName, string? args, string? workingDir, TimeSpan timeout, CancellationToken ct)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = args ?? "",
                    WorkingDirectory = workingDir ?? "",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                using var proc = Process.Start(psi);
                if (proc == null) return new BuddyProcessResult(null, "", "process failed to start");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeout);
                var stdout = proc.StandardOutput.ReadToEndAsync(cts.Token);
                var stderr = proc.StandardError.ReadToEndAsync(cts.Token);
                try
                {
                    await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    return new BuddyProcessResult(null, Tail(await Safe(stdout), 4096),
                        $"timeout {timeout.TotalSeconds:F0}s exceeded");
                }
                var err = await stderr.ConfigureAwait(false);
                return new BuddyProcessResult(proc.ExitCode,
                    Tail(await stdout.ConfigureAwait(false), 4096),
                    string.IsNullOrWhiteSpace(err) ? null : Tail(err, 2048));
            }
            catch (Exception ex)
            {
                return new BuddyProcessResult(null, "", ex.Message);
            }

            static async Task<string> Safe(Task<string> t)
            { try { return await t.ConfigureAwait(false); } catch { return ""; } }
        }

        private static string Tail(string s, int max)
            => s.Length <= max ? s : "…" + s[^max..];
    }

    /// <summary>
    /// Окна через Win32 EnumWindows; Observe — OCR-текст региона/экрана через
    /// существующий GDI-захват и движок распознавания (fallback-путь спеки).
    /// </summary>
    private sealed class AppBuddyDesktopObserver : IBuddyDesktopObserver
    {
        private readonly App _app;
        public AppBuddyDesktopObserver(App app) => _app = app;

        public Task<IReadOnlyList<BuddyWindowInfo>> ListWindowsAsync(CancellationToken ct)
            => Task.Run<IReadOnlyList<BuddyWindowInfo>>(() =>
            {
                var list = new List<BuddyWindowInfo>();
                _ = EnumWindows((hwnd, lParam) =>
                {
                    if (!IsWindowVisible(hwnd)) return true;
                    var len = GetWindowTextLength(hwnd);
                    if (len == 0) return true;
                    var sb = new StringBuilder(len + 1);
                    _ = GetWindowText(hwnd, sb, sb.Capacity);
                    _ = GetWindowThreadProcessId(hwnd, out var pid);
                    var procName = "";
                    try { procName = Process.GetProcessById((int)pid).ProcessName; } catch { }
                    _ = GetWindowRect(hwnd, out var rc);
                    list.Add(new BuddyWindowInfo(
                        hwnd.ToInt64(), sb.ToString(), procName, true,
                        $"{rc.Left},{rc.Top},{rc.Right - rc.Left}x{rc.Bottom - rc.Top}"));
                    return list.Count < 500; // safety cap
                }, IntPtr.Zero);
                return list;
            }, ct);

        public async Task<string> ObserveAsync(string? target, CancellationToken ct)
        {
            // Только при явно включённом наблюдении рабочего стола.
            if (!_app.Config.BuddyTools.DesktopObservationEnabled)
                return "desktop observation: disabled in settings";

            // UIA-first: текст контролов точнее OCR и бесплатен; null → OCR fallback.
            var uiaText = await Task.Run(() => UiaWindowText.TryReadWindowText(target, 20000), ct)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(uiaText)) return uiaText;
            var capturer = new GdiScreenCapturer();
            try
            {
                var region = MonitorEnumerator.VirtualScreenBounds();
                if (!string.IsNullOrWhiteSpace(target))
                {
                    var hwnd = FindWindowByTitle(target);
                    if (hwnd == IntPtr.Zero)
                        return $"window '{target}': not found";
                    _ = GetWindowRect(hwnd, out var rc);
                    region = new PixelRect(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);
                }
                var frame = await Task.Run(() => capturer.CaptureRegion(region), ct).ConfigureAwait(false);
                var recognizer = _app.CreateScreenRecognizer();
                var pixels = ImagePreprocessor.LimitWidth(frame.Pixels, _app.Config.ScreenOcr.MaxOcrWidth);
                var result = await recognizer.RecognizeAsync(pixels, RecognitionOptions.Default, ct)
                    .ConfigureAwait(false);
                var text = ScreenTextWatcher.CleanupText(result.RawText);
                return string.IsNullOrWhiteSpace(text) ? "(no text recognized)" : text;
            }
            finally
            {
                capturer.Dispose();
            }
        }

        private static IntPtr FindWindowByTitle(string title)
        {
            var found = IntPtr.Zero;
            _ = EnumWindows((hwnd, lParam) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                var len = GetWindowTextLength(hwnd);
                var sb = new StringBuilder(len + 1);
                _ = GetWindowText(hwnd, sb, sb.Capacity);
                if (sb.ToString().IndexOf(title, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    found = hwnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int count);
        [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    }

    /// <summary>Шов к памяти Buddy: recall/meeting-search/read/save поверх живых сервисов.</summary>
    private sealed class AppBuddyMemoryAdapter : IBuddyMemoryAdapter
    {
        private readonly App _app;
        public AppBuddyMemoryAdapter(App app) => _app = app;

        public async Task<IReadOnlyList<MemoryRecallHit>> SearchMemoryAsync(
            string query, int maxTokens, string? scope = null, string? person = null,
            CancellationToken ct = default)
            => await _app.RecallMemoryForChatAsync(query, 12, maxTokens, scope, person, ct)
                .ConfigureAwait(false);

        public async Task<MeetingSearchResult> SearchMeetingsAsync(
            string query, MeetingSearchOptions? options, CancellationToken ct)
        {
            var search = _app.MeetingSearch;
            if (search == null)
                return new MeetingSearchResult
                {
                    Hits = Array.Empty<MeetingSearchHit>(),
                    Status = new MeetingSearchStatus { IndexEnabled = false },
                    DateFallback = false, DateFrom = null, DateTo = null,
                };
            return await search.SearchDetailedAsync(query, ct, options).ConfigureAwait(false);
        }

        public async Task<BuddySourceReadResult?> ReadSourceAsync(string sourceRef, CancellationToken ct)
        {
            // Формат source_ref: «meeting:<id>» | «memory:<id>» | путь к файлу.
            if (string.IsNullOrWhiteSpace(sourceRef)) return null;
            if (sourceRef.StartsWith("meeting:", StringComparison.OrdinalIgnoreCase))
            {
                var journal = _app.MeetingJournal;
                if (journal == null) return null;
                var id = sourceRef["meeting:".Length..];
                var infos = await journal.LoadAllAsync(ct).ConfigureAwait(false);
                var info = infos.FirstOrDefault(m =>
                    m.Id.Equals(id, StringComparison.OrdinalIgnoreCase) ||
                    m.JournalPath.Contains(id, StringComparison.OrdinalIgnoreCase));
                if (info == null) return null;
                var lines = await journal.ReadLinesAsync(info.JournalPath, ct).ConfigureAwait(false);
                var text = MeetingTranscriptStore.FormatTranscript(lines);
                var truncated = text.Length > 40000;
                return new BuddySourceReadResult(sourceRef,
                    truncated ? text[..40000] : text,
                    "meeting", Meeting: info.Id,
                    MeetingDate: info.StartedAt.ToString("yyyy-MM-dd"),
                    Truncated: truncated);
            }
            if (sourceRef.StartsWith("memory:", StringComparison.OrdinalIgnoreCase))
            {
                var store = _app.MemoryStore;
                if (store == null || !long.TryParse(sourceRef["memory:".Length..], out var id)) return null;
                var item = store.GetItem(id);
                if (item == null) return null;
                var provenance = item.SourceMeetingId is { } mid ? $"meeting:{mid}" : item.Source;
                return new BuddySourceReadResult(sourceRef, item.Content, "memory",
                    Provenance: provenance, Speaker: item.Speaker);
            }
            if (IOFile.Exists(sourceRef))
            {
                var text = await IOFile.ReadAllTextAsync(sourceRef, ct).ConfigureAwait(false);
                var truncated = text.Length > 20000;
                return new BuddySourceReadResult(sourceRef,
                    truncated ? text[..20000] : text, "file", Truncated: truncated);
            }
            return null;
        }

        public async Task<BuddySourceReadResult?> ReadMemoryItemSourceAsync(long itemId, CancellationToken ct)
        {
            var store = _app.MemoryStore;
            var item = store?.GetItem(itemId);
            if (item == null) return null;
            var provenance = item.SourceDocumentId is { } did ? $"attachment:{did}"
                : item.SourceMeetingId is { } mid ? $"meeting:{mid}"
                : item.Source;

            // Источник-документ: весь текст вложения, как у doc.read.
            if (item.SourceDocumentId is { } docId)
            {
                var att = _app.Attachments;
                var doc = att?.Get(docId);
                if (att != null && doc != null)
                {
                    var segments = await att.LoadSegmentsAsync(doc.DocumentId, ct).ConfigureAwait(false);
                    var text = string.Join("\n", segments.Select(s => s.Text));
                    if (string.IsNullOrWhiteSpace(text) && IOFile.Exists(att.GetSourcePath(doc)))
                        text = await IOFile.ReadAllTextAsync(att.GetSourcePath(doc), ct).ConfigureAwait(false);
                    var truncated = text.Length > 40000;
                    return new BuddySourceReadResult(
                        $"attachment://{doc.DocumentId}",
                        truncated ? text[..40000] : text,
                        "document", Provenance: provenance,
                        Truncated: truncated, DocumentName: doc.DisplayName);
                }
            }

            // Сегмент встречи: точная реплика, если указан SourceSegmentId.
            if (item.SourceMeetingId is { } mId && store != null)
            {
                var meeting = store.GetMeeting(mId);
                var seg = item.SourceSegmentId is { } segId
                    ? store.GetSegments(mId).FirstOrDefault(s => s.Id == segId)
                    : null;
                if (meeting != null && seg != null)
                {
                    return new BuddySourceReadResult(
                        $"memory:{item.Id}", seg.Text, "meeting-segment",
                        Provenance: provenance,
                        Meeting: meeting.Title, MeetingDate: meeting.StartedAtUtc.ToString("yyyy-MM-dd"),
                        Speaker: seg.Speaker ?? item.Speaker);
                }
            }

            // Fallback: сам контент факта + provenance.
            return new BuddySourceReadResult(
                $"memory:{item.Id}", item.Content, "memory",
                Provenance: provenance, Speaker: item.Speaker);
        }

        public async Task<IReadOnlyList<string>> SaveFactAsync(string text, long? meetingId = null,
            string? type = null, string? person = null, string? space = null,
            string? status = null, CancellationToken ct = default)
        {
            var store = _app.MemoryStore;
            if (store == null || string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
            var writer = new MemoryWriter(store, _app.Logger,
                _app.MemoryConsolidator as MemoryConsolidator,
                activeProjectSource: () => _app.Config.Memory.ActiveProjectId);
            var dir = new MemoryDirective(MemoryDirectiveKind.Add, text.Trim(), null,
                Type: type, Person: person, Space: space, Status: status);
            return await writer.ApplyAsync(new[] { dir },
                meetingId ?? _app.CurrentMeetingId, ct).ConfigureAwait(false);
        }
    }

    /// <summary>doc_read: чтение вложений через AttachmentStore (id, attachment:// или имя вложения).</summary>
    private sealed class AppDocumentReader : IDocumentReader
    {
        private readonly App _app;
        public AppDocumentReader(App app) => _app = app;

        public async Task<BuddyDocumentContent?> ReadAsync(string documentIdOrPath, CancellationToken ct)
        {
            var store = _app.Attachments;
            if (store == null || string.IsNullOrWhiteSpace(documentIdOrPath)) return null;
            var doc = store.ResolveActiveDocument(documentIdOrPath, _app.MeetingJournal?.CurrentId);
            if (doc == null) return null;
            var segments = await store.LoadSegmentsAsync(doc.DocumentId, ct).ConfigureAwait(false);
            var text = string.Join("\n", segments.Select(s => s.Text));
            if (string.IsNullOrWhiteSpace(text) && IOFile.Exists(store.GetSourcePath(doc)))
                text = await IOFile.ReadAllTextAsync(store.GetSourcePath(doc), ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return null;
            var truncated = text.Length > 40000;
            return new BuddyDocumentContent(
                doc.DocumentId, doc.DisplayName,
                truncated ? text[..40000] : text,
                $"attachment://{doc.DocumentId}", truncated);
        }
    }

    /// <summary>
    /// OCR файлов-изображений для file.read/doc.read (file roots): декод WPF
    /// (EXIF-ориентация, даунскейл до лимитов отправки) → Tesseract rus+eng.
    /// Движок — ленивый синглтон; tessdata ищется рядом с exe (установленная
    /// раскладка {app}\tessdata покрывается TesseractRecognizer.DefaultTessdataPath).
    /// </summary>
    private sealed class AppImageOcrService : IImageFileOcr
    {
        private readonly LoggingService? _log;
        private readonly object _gate = new();
        private ITextRecognizer? _engine;
        private bool _initTried;

        public AppImageOcrService(LoggingService? log) => _log = log;

        public async Task<ImageOcrOutcome> RecognizeAsync(string path, CancellationToken ct)
        {
            var engine = EnsureEngine();
            if (engine == null)
                return new ImageOcrOutcome(null, true,
                    "OCR-движок недоступен (проверьте каталог tessdata рядом с приложением)");

            byte[] bytes;
            try { bytes = await IOFile.ReadAllBytesAsync(path, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new ImageOcrOutcome(null, false, ex.Message);
            }

            var decoded = ChatImageCodec.TryDecode(bytes, Path.GetFileName(path));
            if (decoded == null)
                return new ImageOcrOutcome(null, false,
                    "Файл не декодируется как изображение");
            // Большие файлы — через тот же даунскейл, что и отправка в чат.
            var send = ChatImageCodec.MakeSendCopy(bytes, decoded.Mime, decoded.W, decoded.H);
            decoded = ChatImageCodec.TryDecode(send.Bytes, Path.GetFileName(path)) ?? decoded;

            var conv = new FormatConvertedBitmap(
                decoded.Bitmap, PixelFormats.Bgra32, null, 0);
            conv.Freeze();
            var pixels = new byte[conv.PixelWidth * conv.PixelHeight * 4];
            conv.CopyPixels(pixels, conv.PixelWidth * 4, 0);
            var buffer = new PixelBuffer(
                conv.PixelWidth, conv.PixelHeight, PixelFormatKind.Bgra32, pixels);

            var res = await engine.RecognizeAsync(buffer, RecognitionOptions.Default, ct)
                .ConfigureAwait(false);
            return new ImageOcrOutcome(res.RawText, false, null);
        }

        private ITextRecognizer? EnsureEngine()
        {
            lock (_gate)
            {
                if (_initTried) return _engine;
                _initTried = true;
                try
                {
                    var engine = RecognizerFactory.Create();
                    engine.InitializeAsync(RecognitionLanguages.RussianAndEnglish,
                        CancellationToken.None).GetAwaiter().GetResult();
                    if (engine.Availability == RecognizerAvailability.Available)
                        _engine = engine;
                    else
                        _log?.Warn("ImageOcr: движок недоступен " +
                            $"({engine.Availability})", "Ocr");
                }
                catch (Exception ex)
                {
                    _log?.Warn($"ImageOcr: инициализация не удалась: {ex.Message}", "Ocr");
                }
                return _engine;
            }
        }
    }

    /// <summary>
    /// Транскрибация аудио/видео файла для file.transcribe и Telegram-бота —
    /// тот же пайплайн, что и окно «Транскрибация файла»: MediaAudioExtractor
    /// → ResolveFileTranscriber(engine) → IFileTranscriber.Transcribe, запись в
    /// историю и опциональный .txt. Очередь serial'ится семафором: движок
    /// распознавания один, параллельные запросы ждут. Собственные инстансы
    /// (явное железо/облако) Dispose'ит сама обёртка/движок — см. окно.
    /// </summary>
    private sealed class HostFileMediaTranscriber : IFileMediaTranscriber
    {
        private readonly App _app;
        private readonly MediaAudioExtractor _extractor = new();
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Lazy<TranscriptionHistoryStore> _history;

        public HostFileMediaTranscriber(App app)
        {
            _app = app;
            _history = new Lazy<TranscriptionHistoryStore>(
                () => new TranscriptionHistoryStore(_app.AppDataDir));
        }

        public async Task<BuddyMediaTranscribeResult> TranscribeFileAsync(
            string resolvedPath, string? engineChoice, string? saveToPath,
            bool saveToHistory, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await TranscribeCoreAsync(
                    resolvedPath, engineChoice, saveToPath, saveToHistory, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<BuddyMediaTranscribeResult> TranscribeCoreAsync(
            string resolvedPath, string? engineChoice, string? saveToPath,
            bool saveToHistory, CancellationToken ct)
        {
            var engine = string.IsNullOrWhiteSpace(engineChoice)
                ? "gigaam" : engineChoice.Trim().ToLowerInvariant();
            try
            {
                if (!IOFile.Exists(resolvedPath))
                    return Fail(resolvedPath, engine, "Файл не найден: " + resolvedPath);

                var transcriber = _app.ResolveFileTranscriber(engine, out var err);
                if (transcriber == null)
                    return Fail(resolvedPath, engine,
                        err ?? "Движок транскрибации недоступен (не скачана модель STT?)");

                Stt.FileTranscriptResult result;
                string engineName;
                try
                {
                    // Синхронная длинная работа — на фоновом потоке, как в окне.
                    result = await Task.Run(() =>
                    {
                        var audio = _extractor.Extract(resolvedPath, ct);
                        return transcriber.Transcribe(
                            audio.Samples, audio.Duration, audio.Method, null, ct);
                    }, ct).ConfigureAwait(false);
                    try { engineName = transcriber.EngineName; }
                    catch { engineName = engine; }
                }
                finally
                {
                    // Окно Dispose'ит свой транскрибатор в любом случае; NonOwning-
                    // обёртки и owned-движки обрабатывают это корректно.
                    transcriber.Dispose();
                }

                if (result.IsCanceled)
                {
                    ct.ThrowIfCancellationRequested(); // отмена вызывающего — наружу
                    return Fail(resolvedPath, engineName,
                        result.FailureReason ?? "Транскрибация остановлена");
                }

                var hasText = !string.IsNullOrWhiteSpace(result.PlainText);
                if (saveToHistory && hasText)
                    SaveHistory(resolvedPath, result, engineName);

                string? saved = null;
                if (saveToPath != null)
                {
                    var dir = Path.GetDirectoryName(saveToPath);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);
                    // В файл всегда полный текст с тайм-кодами (пустой — сплошной),
                    // как в карточке окна; выбор формата — на стороне вызвавшего
                    // инструмента (include_timestamps).
                    var body = hasText ? result.TimestampedText : "";
                    await IOFile.WriteAllTextAsync(saveToPath, body, ct).ConfigureAwait(false);
                    saved = saveToPath;
                }

                var res = new BuddyMediaTranscribeResult(
                    Ok: result.IsComplete || hasText,
                    SourcePath: resolvedPath,
                    SavedTranscriptPath: saved,
                    PlainText: result.PlainText,
                    TimestampedText: result.TimestampedText,
                    Duration: result.Duration,
                    EngineUsed: engineName,
                    ExtractMethod: result.ExtractMethod,
                    SegmentCount: result.Segments.Count,
                    IsComplete: result.IsComplete,
                    Error: result.IsComplete
                        ? null
                        : result.FailureReason ?? "Транскрибация завершилась не полностью");
                NotifyDone(res);
                return res;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _app.Logger.Warn($"HostFileTranscriber '{resolvedPath}': {ex.Message}", "Tools");
                return Fail(resolvedPath, engine, ex.Message);
            }
        }

        /// <summary>Запись истории как у окна — те же поля TranscriptionRecord.</summary>
        private void SaveHistory(string path, Stt.FileTranscriptResult result, string engineName)
        {
            try
            {
                _history.Value.Save(new TranscriptionRecord
                {
                    SourcePath = path,
                    FileName = Path.GetFileName(path),
                    DurationSeconds = result.Duration.TotalSeconds,
                    ExtractMethod = $"{result.ExtractMethod} · {engineName}",
                    TimestampedText = result.TimestampedText,
                    PlainText = result.PlainText,
                    Summary = ""
                });
            }
            catch (Exception ex)
            {
                _app.Logger.Warn($"Transcription history save failed: {ex.Message}", "Tools");
            }
        }

        /// <summary>
        /// Тост о завершении: для deferred-вызовов (в т.ч. без follow-up-канала
        /// у Main-контура) это единственный гарантированный сигнал о фоновом итоге.
        /// </summary>
        private void NotifyDone(BuddyMediaTranscribeResult r)
        {
            try
            {
                var file = Path.GetFileName(r.SourcePath);
                if (r.Ok)
                {
                    _app.Notifier?.ShowInfo(
                        UiText.Tr("Транскрибация завершена", "Transcription finished"),
                        UiText.Tr(
                            $"{file}: {r.SegmentCount} сегментов · {r.Duration:mm\\:ss}",
                            $"{file}: {r.SegmentCount} segments · {r.Duration:mm\\:ss}")
                        + (r.IsComplete ? "" : UiText.Tr(" (частично)", " (partial)"))
                        + (r.SavedTranscriptPath != null
                            ? "\n" + r.SavedTranscriptPath : ""));
                }
                else
                {
                    _app.Notifier?.ShowError(
                        UiText.Tr("Транскрибация не удалась", "Transcription failed"),
                        $"{file}: {r.Error ?? ""}");
                }
            }
            catch { /* тост не должен ломать результат */ }
        }

        private static BuddyMediaTranscribeResult Fail(string path, string engine, string error)
            => new(Ok: false, SourcePath: path, SavedTranscriptPath: null,
                PlainText: "", TimestampedText: "", Duration: TimeSpan.Zero,
                EngineUsed: engine, ExtractMethod: "", SegmentCount: 0,
                IsComplete: false, Error: error);
    }

    /// <summary>
    /// Загрузчик файла-изображения в vision-контекст модели — ровно пайплайн
    /// вложения Ctrl+V: ChatImageCodec.TryDecode (EXIF) + MakeSendCopy (даунскейл
    /// до SendMaxSide/SendMaxPixels, ≤8 МиБ, BMP→PNG).
    /// </summary>
    private sealed class AppBuddyVisionLoader : IBuddyVisionLoader
    {
        private readonly App _app;
        public AppBuddyVisionLoader(App app) => _app = app;

        /// <summary>
        /// Модель принимает картинки? Мультимодальный контент строит только
        /// адаптер openai-chat (IMG_ADAPTER_UNSUPPORTED иначе); поверх — кэшированный
        /// вердикт capability-сервиса: Unsupported после явного отказа API = не шлём
        /// картинку вообще (file.view_image уходит в OCR-текст). Unknown — пробуем.
        /// </summary>
        public bool SupportsVision
        {
            get
            {
                var profile = LlmProviderRegistry.Resolve(_app.Config.Api);
                if (!string.Equals(profile?.Protocol, "openai-chat", StringComparison.Ordinal))
                    return false;
                var support = _app.ChatImages?.GetSupportInfo();
                return support?.State != Core.Images.ImageSupportState.Unsupported;
            }
        }

        public async Task<BuddyVisionImage> LoadAsync(string path, CancellationToken ct)
        {
            byte[] bytes;
            try { bytes = await IOFile.ReadAllBytesAsync(path, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new BuddyVisionImage(null, null, 0, 0, false, ex.Message);
            }
            if (bytes.LongLength > AttachmentLimits.MaxFileBytes)
                return new BuddyVisionImage(null, null, 0, 0, false,
                    "Файл больше 25 МБ — слишком большой для vision");

            var decoded = ChatImageCodec.TryDecode(bytes, Path.GetFileName(path));
            if (decoded == null)
                return new BuddyVisionImage(null, null, 0, 0, false,
                    "Файл не декодируется как изображение (поддерживаются PNG/JPEG/GIF/BMP/WebP/ICO)");

            var send = ChatImageCodec.MakeSendCopy(bytes, decoded.Mime, decoded.W, decoded.H);
            var downscaled = !ReferenceEquals(send.Bytes, bytes) &&
                !(send.Bytes.LongLength == bytes.LongLength &&
                  send.Bytes.AsSpan().SequenceEqual(bytes));
            return new BuddyVisionImage(send.Bytes, send.Mime,
                send.W, send.H, downscaled, null);
        }
    }
}
