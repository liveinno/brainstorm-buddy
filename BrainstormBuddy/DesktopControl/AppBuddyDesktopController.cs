// BB-082: реализация IBuddyDesktopController на Win32 (EnumWindows/SendInput/
// PrintWindow) + UI Automation. Все мутирующие действия работают ТОЛЬКО внутри
// guard-сессии: рамка-оверлей DesktopControlOverlayWindow + LL-хуки
// DesktopControlEmergencyStopSession (физический Esc/ввод пользователя →
// немедленная отмена). Собственные инъекции обёрнуты SetAgentInjecting(true),
// чтобы не срабатывать на UserIntervened. Хуки живут лишь на время действия.
//
// Защита: собственный PID Buddy и терминальные/агентские хосты
// (WindowsTerminal, wt, powershell, pwsh, cmd, conhost, OpenConsole, omp)
// НИКОГДА не получают инъектируемый ввод → TargetProtected. Inspect их читать
// можно (модель имеет право посмотреть), мутировать — нельзя.

using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using BrainstormBuddy.Core.Images;
using BrainstormBuddy.Services;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.DesktopControl;

/// <summary>
/// Контроллер управления чужими окнами для desktop_*-инструментов (BB-082).
/// Резолвинг селектора, парсер клавиш и кэш снапшотов — чистые хелперы Core
/// (<see cref="DesktopWindowMatcher"/>, <see cref="DesktopKeyChordParser"/>,
/// <see cref="DesktopSnapshotStore"/>, <see cref="DesktopElementSanitizer"/>,
/// <see cref="DesktopCoordinateScaler"/>); здесь только Win32/UIA/overlay-клей.
/// </summary>
public sealed class AppBuddyDesktopController : IBuddyDesktopController, IDisposable
{
    /// <summary>Максимальная длинная сторона скриншота окна (пиксели).</summary>
    private const int ScreenshotMaxEdge = 1280;
    /// <summary>Качество JPEG скриншота.</summary>
    private const long JpegQuality = 82;
    /// <summary>Пределы обхода UIA-дерева.</summary>
    private const int UiaMaxDepth = 6;
    private const int UiaMaxVisited = 400;
    private const int UiaMaxElements = 80;
    private static readonly TimeSpan UiaTimeout = TimeSpan.FromMilliseconds(1500);
    /// <summary>Пауза между символами при «живом» вводе текста.</summary>
    private static readonly TimeSpan TypePace = TimeSpan.FromMilliseconds(5);
    /// <summary>Шаги интерполяции drag и задержка между ними.</summary>
    private const int DragSteps = 10;
    private static readonly TimeSpan DragStepDelay = TimeSpan.FromMilliseconds(10);

    /// <summary>Процессы, которым автоматизация никогда не шлёт ввод/закрытие.</summary>
    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "windowsterminal", "wt", "powershell", "pwsh", "cmd",
        "conhost", "openconsole", "explorer", "omp",
    };

    private readonly LoggingService _log;
    private readonly Func<bool> _getControlEnabled;
    private readonly Func<bool> _getObservationEnabled;
    private readonly Action<string>? _onStatus;
    private readonly DesktopSnapshotStore _snapshots = new();
    private readonly object _overlayGate = new();

    private DesktopControlOverlayWindow? _overlay;
    private bool _disposed;

    public AppBuddyDesktopController(
        Func<bool> getControlEnabled,
        Func<bool> getObservationEnabled,
        LoggingService logger,
        Action<string>? onStatus = null)
    {
        _getControlEnabled = getControlEnabled ?? throw new ArgumentNullException(nameof(getControlEnabled));
        _getObservationEnabled = getObservationEnabled ?? throw new ArgumentNullException(nameof(getObservationEnabled));
        _log = logger ?? throw new ArgumentNullException(nameof(logger));
        _onStatus = onStatus;
    }

    // ── IBuddyDesktopController ─────────────────────────────────────────

    /// <inheritdoc/>
    public async Task<DesktopInspectResult> InspectAsync(
        DesktopInspectRequest request, CancellationToken ct)
    {
        if (!ControlEnabled() && !ObservationEnabled())
            return InspectFail(DesktopControlErrorCodes.DesktopControlDisabled,
                "Desktop observation and control are disabled.");
        var resolution = ResolveTarget(request.Window, request.Hwnd);
        if (resolution.Result is not { } win)
            return InspectFail(resolution);

        var hwnd = new IntPtr(win.Hwnd);
        if (!NativeMethods.GetWindowRect(hwnd, out var rc) || rc.Width <= 0 || rc.Height <= 0)
            return InspectFail(DesktopControlErrorCodes.WindowNotFound,
                $"Window hwnd {win.Hwnd} has no visible bounds.", win);

        ct.ThrowIfCancellationRequested();

        // ── Скриншот (опционально) ──────────────────────────────────────
        ChatImagePayload? screenshot = null;
        int imgW = rc.Width, imgH = rc.Height;
        double scaleX = 1.0, scaleY = 1.0; // windowPhysical / imagePx
        if (request.IncludeScreenshot)
        {
            var shot = await Task.Run(() => CaptureWindow(hwnd, rc), ct).ConfigureAwait(false);
            if (shot != null)
            {
                imgW = shot.Value.ImageWidth;
                imgH = shot.Value.ImageHeight;
                // Скейлер: «физических пикселей окна на один пиксель изображения».
                scaleX = (double)rc.Width / imgW;
                scaleY = (double)rc.Height / imgH;
                screenshot = new ChatImagePayload(
                    $"shot:{win.Hwnd}", "image/jpeg", shot.Value.Bytes, imgW, imgH);
            }
        }

        // ── UIA-обход ───────────────────────────────────────────────────
        int maxDepth = Math.Clamp(request.MaxDepth <= 0 ? UiaMaxDepth : request.MaxDepth, 1, UiaMaxDepth);
        int maxElements = Math.Clamp(request.MaxElements <= 0 ? UiaMaxElements : request.MaxElements, 1, UiaMaxElements);
        var elements = await Task.Run(
            () => CollectElements(hwnd, rc, maxDepth, maxElements, ct), ct).ConfigureAwait(false);

        var entry = _snapshots.Put(win.Hwnd, rc.Left, rc.Top, rc.Width, rc.Height,
            imgW, imgH, scaleX, scaleY, elements);

        return new DesktopInspectResult(
            Ok: true,
            ErrorCode: null,
            ErrorMessage: null,
            Hwnd: win.Hwnd,
            WindowTitle: win.Title,
            ProcessName: win.ProcessName,
            WindowRect: FormatRect(rc),
            SnapshotId: entry.SnapshotId,
            ScreenshotId: screenshot != null ? entry.SnapshotId : null,
            ImageWidth: imgW,
            ImageHeight: imgH,
            DpiScaleX: scaleX,
            DpiScaleY: scaleY,
            Elements: elements,
            Screenshot: screenshot,
            AmbiguousCandidates: null);
    }

    /// <inheritdoc/>
    public Task<DesktopActionResult> ActivateWindowAsync(
        string? window, long? hwnd, CancellationToken ct)
        => RunGuardedAsync(window, hwnd, "activate window", ct, (target, g) =>
        {
            BringToForeground(target.HwndValue);
            g.ThrowIfStopped();
            return Task.FromResult(Ok($"Activated '{target.Info.Title}'.", target, "setforeground"));
        });

    /// <inheritdoc/>
    public Task<DesktopActionResult> ClickAsync(
        string? window, long? hwnd,
        string? elementRef, string? snapshotId,
        int? x, int? y, string? screenshotId,
        string button, int clickCount, CancellationToken ct)
        => RunGuardedAsync(window, hwnd, $"click {button}", ct, async (target, g) =>
        {
            // 1) Точка клика: элемент снапшота ИЛИ координаты скриншота.
            DesktopElementInfo? element = null;
            int px, py;
            if (!string.IsNullOrWhiteSpace(elementRef))
            {
                if (!ResolveSnapshotElement(snapshotId, elementRef, target.HwndValue,
                        out var snap, out element, out var fail))
                    return fail;
                if (!TryElementScreenCenter(element!, target, out px, out py))
                    return Fail(DesktopControlErrorCodes.StaleRef,
                        $"Element '{elementRef}' is offscreen; re-run desktop inspect.", target);
                _ = snap;
            }
            else if (x != null && y != null)
            {
                if (!ResolveScreenshotPoint(screenshotId, x.Value, y.Value, target,
                        out px, out py, out var fail))
                    return fail;
            }
            else
            {
                return Fail(DesktopControlErrorCodes.InvalidArgument,
                    "element_ref or x/y coordinates are required.", target);
            }

            var isPrimarySingle = string.Equals(button, "left", StringComparison.OrdinalIgnoreCase)
                                  && clickCount <= 1;

            // 2) UIA-путь для одиночного левого клика: честный Invoke без мыши.
            if (element != null && isPrimarySingle)
            {
                var invoked = await Task.Run(
                    () => TryUiaInvoke(new IntPtr(target.HwndValue), element, g.Token), g.Token)
                    .ConfigureAwait(false);
                g.ThrowIfStopped();
                if (invoked)
                    return Ok($"Invoked '{element.Name}' ({element.ControlType}).", target, "uia-invoke");
            }

            // 3) SendInput: move + down/up.
            g.ThrowIfStopped();
            await MoveCursorAsync(px, py, g).ConfigureAwait(false);
            SendMouseClick(px, py, button, clickCount, g);
            g.ThrowIfStopped();
            return Ok($"Clicked {button} x{clickCount} at ({px},{py})" +
                      (element != null ? $" on '{element.Name}'." : "."), target, "sendinput");
        });

    /// <inheritdoc/>
    public Task<DesktopActionResult> TypeAsync(
        string? window, long? hwnd,
        string? elementRef, string? snapshotId,
        string text, bool clearFirst, CancellationToken ct)
        => RunGuardedAsync(window, hwnd, "type text", ct, async (target, g) =>
        {
            if (string.IsNullOrEmpty(text) && !clearFirst)
                return Fail(DesktopControlErrorCodes.InvalidArgument, "text is empty.", target);

            DesktopElementInfo? element = null;
            if (!string.IsNullOrWhiteSpace(elementRef))
            {
                if (!ResolveSnapshotElement(snapshotId, elementRef, target.HwndValue,
                        out _, out element, out var fail))
                    return fail;
            }

            // 1) UIA SetValue — только для не-чувствительных элементов с ValuePattern
            //    и когда не требуется clear_first (SetValue и так заменяет текст).
            if (element != null && element.CanSetValue
                && !DesktopElementSanitizer.IsSensitiveControl(
                    element.ControlType, element.Name, element.AutomationId, isPassword: false))
            {
                var set = await Task.Run(
                    () => TryUiaSetValue(new IntPtr(target.HwndValue), element, text, g.Token), g.Token)
                    .ConfigureAwait(false);
                g.ThrowIfStopped();
                if (set)
                    return Ok($"Set value on '{element.Name}' ({text.Length} chars).", target, "uia-value");
            }

            // 2) Фокус окна/элемента + посимвольный UNICODE-ввод.
            BringToForeground(target.HwndValue);
            if (element != null)
                await Task.Run(
                    () => TryUiaFocus(new IntPtr(target.HwndValue), element, g.Token), g.Token)
                    .ConfigureAwait(false);
            await Task.Delay(120, g.Token).ConfigureAwait(false);
            g.ThrowIfStopped();

            if (clearFirst)
            {
                SendChord(new ParsedKeyChord(
                    new ushort[] { DesktopKeyChordParser.VkControl }, (ushort)'A', "Ctrl+A"), g);
                await Task.Delay(30, g.Token).ConfigureAwait(false);
                SendChord(new ParsedKeyChord(
                    Array.Empty<ushort>(), DesktopKeyChordParser.VkBack, "Backspace"), g);
                await Task.Delay(30, g.Token).ConfigureAwait(false);
            }

            // Esc пользователя прерывает ввод посередине строки.
            foreach (var ch in text)
            {
                g.ThrowIfStopped();
                SendUnicodeChar(ch, g);
                await Task.Delay(TypePace, g.Token).ConfigureAwait(false);
            }
            return Ok($"Typed {text.Length} chars" +
                      (element != null ? $" into '{element.Name}'." : " into focused field."), target, "sendinput");
        });

    /// <inheritdoc/>
    public Task<DesktopActionResult> PressKeyAsync(
        string? window, long? hwnd, string keys, CancellationToken ct)
        => RunGuardedAsync(window, hwnd, $"press {keys}", ct, async (target, g) =>
        {
            if (!DesktopKeyChordParser.TryParse(keys, out var chord, out var error) || chord == null)
                return Fail(DesktopControlErrorCodes.InvalidArgument,
                    error ?? $"Cannot parse keys '{keys}'.", target);
            if (DesktopKeyChordParser.IsBlockedDangerousChord(chord))
                return Fail(DesktopControlErrorCodes.TargetProtected,
                    $"Chord '{chord.Canonical}' is a system combination and is never sent to a window.", target);

            BringToForeground(target.HwndValue);
            await Task.Delay(120, g.Token).ConfigureAwait(false);
            g.ThrowIfStopped();

            SendChord(chord, g);
            g.ThrowIfStopped();
            return Ok($"Pressed {chord.Canonical} in '{target.Info.Title}'.", target, "sendinput");
        });

    /// <inheritdoc/>
    public Task<DesktopActionResult> ScrollAsync(
        string? window, long? hwnd,
        string? elementRef, string? snapshotId,
        int? x, int? y, string? screenshotId,
        string direction, int amount, CancellationToken ct)
        => RunGuardedAsync(window, hwnd, $"scroll {direction}", ct, async (target, g) =>
        {
            if (amount <= 0)
                return Fail(DesktopControlErrorCodes.InvalidArgument, "amount must be >= 1.", target);
            if (direction is not ("up" or "down" or "left" or "right"))
                return Fail(DesktopControlErrorCodes.InvalidArgument,
                    $"direction must be up|down|left|right, got '{direction}'.", target);

            // 1) При element_ref сначала пробуем UIA ScrollPattern (без SendInput).
            DesktopElementInfo? element = null;
            int px, py;
            if (!string.IsNullOrWhiteSpace(elementRef))
            {
                if (!ResolveSnapshotElement(snapshotId, elementRef, target.HwndValue,
                        out var snap, out element, out var fail))
                    return fail;
                _ = snap;
                var uiaScrolled = await Task.Run(
                    () => TryUiaScroll(new IntPtr(target.HwndValue), element!, direction, amount, g.Token), g.Token)
                    .ConfigureAwait(false);
                g.ThrowIfStopped();
                if (uiaScrolled)
                    return Ok($"Scrolled '{element!.Name}' {direction} x{amount}.", target, "uia-scroll");
                if (!TryElementScreenCenter(element!, target, out px, out py))
                    return Fail(DesktopControlErrorCodes.StaleRef,
                        $"Element '{elementRef}' is offscreen; re-run desktop inspect.", target);
            }
            else if (x != null && y != null)
            {
                if (!ResolveScreenshotPoint(screenshotId, x.Value, y.Value, target,
                        out px, out py, out var fail))
                    return fail;
            }
            else
            {
                px = target.RectLeft + target.RectWidth / 2;
                py = target.RectTop + target.RectHeight / 2;
            }

            // 2) Fallback: колесо мыши в координатах окна.
            await MoveCursorAsync(px, py, g).ConfigureAwait(false);
            g.ThrowIfStopped();

            var vertical = direction is "up" or "down";
            var delta = direction is "up" or "left" ? 120 : -120;
            var flags = vertical
                ? NativeMethods.MOUSEEVENTF_WHEEL
                : NativeMethods.MOUSEEVENTF_HWHEEL;
            for (var i = 0; i < amount; i++)
            {
                g.ThrowIfStopped();
                SendMouseWheel(px, py, flags, delta, g);
                await Task.Delay(25, g.Token).ConfigureAwait(false);
            }
            return Ok($"Scrolled {direction} x{amount} at ({px},{py}).", target, "sendinput");
        });

    /// <inheritdoc/>
    public Task<DesktopActionResult> DragAsync(
        string? window, long? hwnd,
        string? fromElementRef, string? toElementRef, string? snapshotId,
        int? fromX, int? fromY, int? toX, int? toY, string? screenshotId,
        CancellationToken ct)
        => RunGuardedAsync(window, hwnd, "drag", ct, async (target, g) =>
        {
            int sx, sy, ex, ey;
            var byElements = !string.IsNullOrWhiteSpace(fromElementRef)
                             && !string.IsNullOrWhiteSpace(toElementRef);
            if (byElements)
            {
                if (!ResolveSnapshotElement(snapshotId, fromElementRef, target.HwndValue,
                        out _, out var fromEl, out var fail))
                    return fail;
                if (!ResolveSnapshotElement(snapshotId, toElementRef, target.HwndValue,
                        out _, out var toEl, out fail))
                    return fail;
                if (!TryElementScreenCenter(fromEl!, target, out sx, out sy)
                    || !TryElementScreenCenter(toEl!, target, out ex, out ey))
                    return Fail(DesktopControlErrorCodes.StaleRef,
                        "Drag endpoint is offscreen; re-run desktop inspect.", target);
            }
            else if (fromX != null && fromY != null && toX != null && toY != null)
            {
                if (!ResolveScreenshotPoint(screenshotId, fromX.Value, fromY.Value, target,
                        out sx, out sy, out var fail))
                    return fail;
                if (!ResolveScreenshotPoint(screenshotId, toX.Value, toY.Value, target,
                        out ex, out ey, out fail))
                    return fail;
            }
            else
            {
                return Fail(DesktopControlErrorCodes.InvalidArgument,
                    "Provide from/to element refs or all four coordinates.", target);
            }

            // Плавный drag: down → 10 интерполированных шагов → up; Esc/ввод
            // пользователя прерывает между шагами.
            await MoveCursorAsync(sx, sy, g).ConfigureAwait(false);
            try
            {
                SendMouseButton(sx, sy, "left", down: true, g);
            }
            catch
            {
                // Кнопку отпускаем ВСЕГДА — иначе система останется в drag-состоянии.
                TrySendMouseButtonUp(ex, ey, g);
                throw;
            }
            try
            {
                for (var i = 1; i <= DragSteps; i++)
                {
                    g.ThrowIfStopped();
                    var ix = sx + (ex - sx) * i / DragSteps;
                    var iy = sy + (ey - sy) * i / DragSteps;
                    await MoveCursorAsync(ix, iy, g).ConfigureAwait(false);
                    await Task.Delay(DragStepDelay, g.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                TrySendMouseButtonUp(ex, ey, g);
            }
            g.ThrowIfStopped();
            return Ok($"Dragged ({sx},{sy}) → ({ex},{ey}).", target, "sendinput");
        });

    // ── Guard-сессия: оверлей + emergency-stop вокруг мутирующего действия ──

    private sealed class GuardSession : IDisposable
    {
        public readonly DesktopControlEmergencyStopSession Stop = new();
        public readonly CancellationTokenSource Linked;

        public GuardSession(CancellationToken outer)
        {
            Linked = CancellationTokenSource.CreateLinkedTokenSource(outer, Stop.Token);
            Stop.Stopped += _ => { try { Linked.Cancel(); } catch { } };
        }

        public DesktopStopReason StopReason => Stop.Reason;
        public CancellationToken Token => Linked.Token;

        /// <summary>Бросает OCE, если стоп-сессия зафиксировала Esc/ввод пользователя.</summary>
        public void ThrowIfStopped()
        {
            if (StopReason != DesktopStopReason.None)
                throw new OperationCanceledException(StopReason.ToString(), null, Token);
            Token.ThrowIfCancellationRequested();
        }

        /// <summary>Scope вокруг SendInput: наш синтетический ввод не считается вмешательством.</summary>
        public IDisposable SelfInputScope()
        {
            Stop.SetAgentInjecting(true);
            return new Scope(Stop);
        }

        private sealed class Scope : IDisposable
        {
            private DesktopControlEmergencyStopSession? _s;
            public Scope(DesktopControlEmergencyStopSession s) => _s = s;
            public void Dispose() => Interlocked.Exchange(ref _s, null)?.SetAgentInjecting(false);
        }

        public void Dispose()
        {
            try { Linked.Dispose(); } catch { }
            Stop.Dispose(); // хуки снимаются гарантированно — ноль утечек.
        }
    }

    /// <summary>Разрешённая и проверенная цель мутирующего действия.</summary>
    private sealed record ActionTarget(
        BuddyWindowInfo Info,
        int RectLeft, int RectTop, int RectWidth, int RectHeight)
    {
        public long HwndValue => Info.Hwnd;
    }

    private async Task<DesktopActionResult> RunGuardedAsync(
        string? window, long? hwnd, string actionText, CancellationToken outerCt,
        Func<ActionTarget, GuardSession, Task<DesktopActionResult>> body)
    {
        if (!ControlEnabled())
            return Fail(DesktopControlErrorCodes.DesktopControlDisabled,
                "Desktop control is disabled.");

        var resolution = ResolveTarget(window, hwnd);
        if (resolution.Result is not { } win)
            return Fail(resolution);
        if (IsProtected(win))
            return Fail(DesktopControlErrorCodes.TargetProtected,
                $"Refused to automate host terminal/agent process '{win.ProcessName}'.",
                null, win);

        var h = new IntPtr(win.Hwnd);
        if (!NativeMethods.IsWindow(h))
            return Fail(DesktopControlErrorCodes.WindowNotFound,
                $"Window hwnd {win.Hwnd} no longer exists.", null, win);
        if (!NativeMethods.GetWindowRect(h, out var rc))
            return Fail(DesktopControlErrorCodes.WindowNotFound,
                $"Window hwnd {win.Hwnd} has no bounds.", null, win);

        var target = new ActionTarget(win, rc.Left, rc.Top, rc.Width, rc.Height);

        using var guard = new GuardSession(outerCt);
        var overlay = EnsureOverlay();
        if (overlay != null)
        {
            overlay.OnStopButtonRectChanged += OnOverlayStopRect;
            overlay.AttachToWindow(h, win.Title, guard.Stop.TriggerStopButton);
            overlay.SetActionText(actionText);
        }
        try
        {
            guard.Stop.Start(); // LL-хуки только на время действия.
            _onStatus?.Invoke(actionText);
            var result = await body(target, guard).ConfigureAwait(false);
            guard.ThrowIfStopped(); // стоп в самом конце — тоже честная отмена.
            return result;
        }
        catch (InputBlockedException ibe)
        {
            return Fail(DesktopControlErrorCodes.InputBlocked, ibe.Message, null, win);
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            var reason = guard.StopReason;
            var code = reason == DesktopStopReason.UserIntervened
                ? DesktopControlErrorCodes.UserIntervened
                : DesktopControlErrorCodes.UserCancelled;
            var msg = reason == DesktopStopReason.UserIntervened
                ? "User intervened during desktop control; action aborted."
                : "User cancelled desktop control (Esc/Stop).";
            return Fail(code, msg, null, win);
        }
        finally
        {
            if (overlay != null)
            {
                overlay.OnStopButtonRectChanged -= OnOverlayStopRect;
                overlay.DetachAndHide();
            }
        }

        void OnOverlayStopRect(int l, int t, int r, int b)
            => guard.Stop.SetStopButtonScreenRect(l, t, r, b);
    }

    private bool ControlEnabled()
    {
        try { return _getControlEnabled(); }
        catch { return false; }
    }

    private bool ObservationEnabled()
    {
        try { return _getObservationEnabled(); }
        catch { return false; }
    }

    // ── Резолвинг окна ──────────────────────────────────────────────────

    private readonly struct TargetResolution
    {
        public readonly BuddyWindowInfo? Result;
        public readonly string? Code;
        public readonly string? Message;
        public readonly IReadOnlyList<BuddyWindowInfo>? Candidates;
        public TargetResolution(BuddyWindowInfo? r, string? c, string? m, IReadOnlyList<BuddyWindowInfo>? k)
        { Result = r; Code = c; Message = m; Candidates = k; }
    }

    private TargetResolution ResolveTarget(string? window, long? hwnd)
    {
        // Явный hwnd своего процесса — отказ до матчинга (свои окна не перечисляем).
        if (hwnd is > 0)
        {
            var h = new IntPtr(hwnd.Value);
            if (!NativeMethods.IsWindow(h))
                return new TargetResolution(null, DesktopControlErrorCodes.WindowNotFound,
                    $"Window hwnd {hwnd} not found.", null);
            _ = NativeMethods.GetWindowThreadProcessId(h, out var pid);
            if (pid == Environment.ProcessId)
                return new TargetResolution(null, DesktopControlErrorCodes.TargetProtected,
                    "Refused to automate own Buddy window.", null);
        }

        var windows = ListTopLevelWindows();
        var m = DesktopWindowMatcher.Resolve(windows, window, hwnd);
        if (m.Match is { } match)
            return new TargetResolution(match, null, null, null);
        return new TargetResolution(null,
            m.ErrorCode ?? DesktopControlErrorCodes.WindowNotFound,
            m.ErrorMessage ?? "Window not found.", m.Candidates);
    }

    private static bool IsProtected(BuddyWindowInfo w)
        => ProtectedProcesses.Contains(StripExe(w.ProcessName));

    private static string StripExe(string name)
        => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    // ── Снапшоты: element_ref / координаты скриншота ────────────────────

    private bool ResolveSnapshotElement(
        string? snapshotId, string? elementRef, long hwnd,
        out DesktopSnapshotEntry? snap, out DesktopElementInfo? element,
        out DesktopActionResult fail)
    {
        snap = null; element = null;
        if (_snapshots.TryResolveElement(snapshotId, elementRef, out snap, out element,
                out var code, out var msg))
        {
            if (snap!.Hwnd == hwnd)
            {
                fail = null!;
                return true;
            }
            fail = Fail(DesktopControlErrorCodes.StaleRef,
                $"Snapshot '{snapshotId}' belongs to another window; re-run desktop inspect.");
            return false;
        }
        fail = Fail(code, msg);
        return false;
    }

    private bool ResolveScreenshotPoint(
        string? screenshotId, int x, int y, ActionTarget target,
        out int px, out int py, out DesktopActionResult fail)
    {
        px = py = 0;
        if (!_snapshots.TryGet(screenshotId, out var entry, out var expired) || entry == null)
        {
            fail = Fail(DesktopControlErrorCodes.StaleRef,
                expired
                    ? $"Screenshot '{screenshotId}' expired; re-run desktop inspect."
                    : $"Unknown screenshot '{screenshotId}'; re-run desktop inspect.", target);
            return false;
        }
        if (entry.Hwnd != target.HwndValue)
        {
            fail = Fail(DesktopControlErrorCodes.StaleRef,
                $"Screenshot '{screenshotId}' belongs to another window; re-run desktop inspect.", target);
            return false;
        }
        // Окно могло сдвинуться со снимка — берём актуальный origin, шкала из снимка.
        if (!DesktopCoordinateScaler.TryMapToScreen(x, y,
                entry.ImageWidth, entry.ImageHeight,
                target.RectLeft, target.RectTop, target.RectWidth, target.RectHeight,
                entry.DpiScaleX, entry.DpiScaleY, out px, out py))
        {
            fail = Fail(DesktopControlErrorCodes.InvalidArgument,
                $"Coordinates ({x},{y}) are outside the screenshot {entry.ImageWidth}x{entry.ImageHeight}.", target);
            return false;
        }
        fail = null!;
        return true;
    }

    /// <summary>Центр элемента (rect хранится в координатах окна) → экранные px.</summary>
    private static bool TryElementScreenCenter(
        DesktopElementInfo element, ActionTarget target,
        out int px, out int py)
    {
        px = py = 0;
        if (!TryParseRect(element.Rect, out var l, out var t, out var w, out var h)
            || w <= 0 || h <= 0 || element.IsOffscreen)
            return false;
        // Актуальный origin окна: элементные rect'ы привязаны к окну, не к экрану.
        px = target.RectLeft + l + w / 2;
        py = target.RectTop + t + h / 2;
        return true;
    }

    // ── UIA: сбор элементов и повторный поиск живого элемента ───────────

    private List<DesktopElementInfo> CollectElements(
        IntPtr hwnd, RECT winRc, int maxDepth, int maxElements, CancellationToken ct)
    {
        var result = new List<DesktopElementInfo>(Math.Min(maxElements, UiaMaxElements));
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root == null) return result;

            var sw = Stopwatch.StartNew();
            var visited = 0;
            var nextRef = 1;
            var queue = new Queue<(AutomationElement El, int Depth)>();
            queue.Enqueue((root, 0));
            var walker = TreeWalker.ControlViewWalker;

            while (queue.Count > 0 && visited < UiaMaxVisited
                   && result.Count < maxElements && sw.Elapsed < UiaTimeout)
            {
                ct.ThrowIfCancellationRequested();
                var (el, depth) = queue.Dequeue();
                visited++;

                AutomationElement.AutomationElementInformation cur;
                try { cur = el.Current; }
                catch { continue; } // мёртвый/отключённый UIA-прокси — пропускаем.

                if (depth > 0) // само окно в список не включаем.
                {
                    var info = TryBuildElementInfo(el, cur, winRc, nextRef);
                    if (info != null)
                    {
                        result.Add(info);
                        nextRef++;
                    }
                }

                if (depth >= maxDepth) continue;
                AutomationElement? child = null;
                try { child = walker.GetFirstChild(el); }
                catch { }
                while (child != null && visited + queue.Count < UiaMaxVisited
                       && sw.Elapsed < UiaTimeout)
                {
                    queue.Enqueue((child, depth + 1));
                    AutomationElement? sibling = null;
                    try { sibling = walker.GetNextSibling(child); }
                    catch { }
                    child = sibling;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.Warn($"desktop_inspect UIA walk failed: {ex.Message}", "Desktop");
        }
        return result;
    }

    private static DesktopElementInfo? TryBuildElementInfo(
        AutomationElement el, AutomationElement.AutomationElementInformation cur,
        RECT winRc, int refNum)
    {
        string controlType, name, automationId;
        System.Windows.Rect rect;
        bool enabled, offscreen, isPassword;
        try
        {
            controlType = cur.ControlType.ProgrammaticName ?? "";
            name = cur.Name ?? "";
            automationId = cur.AutomationId ?? "";
            rect = cur.BoundingRectangle;
            enabled = cur.IsEnabled;
            offscreen = cur.IsOffscreen;
            isPassword = cur.IsPassword;
        }
        catch { return null; }

        var canInvoke = HasPattern(el, InvokePattern.Pattern)
                        || HasPattern(el, SelectionItemPattern.Pattern)
                        || HasPattern(el, TogglePattern.Pattern);
        var canSetValue = HasPattern(el, ValuePattern.Pattern)
                          || HasPattern(el, TextPattern.Pattern);
        var canScroll = HasPattern(el, ScrollPattern.Pattern);
        var hasRange = HasPattern(el, RangeValuePattern.Pattern);

        // Чисто декоративные контейнеры без паттернов пропускаем — иначе дерево
        // забивает шумом и полезные элементы не влезают в лимит.
        var interesting = canInvoke || canSetValue || canScroll || hasRange;
        if (!interesting)
        {
            interesting = controlType.EndsWith(".Button", StringComparison.Ordinal)
                          || controlType.EndsWith(".Edit", StringComparison.Ordinal)
                          || controlType.EndsWith(".ComboBox", StringComparison.Ordinal)
                          || controlType.EndsWith(".CheckBox", StringComparison.Ordinal)
                          || controlType.EndsWith(".RadioButton", StringComparison.Ordinal)
                          || controlType.EndsWith(".ListItem", StringComparison.Ordinal)
                          || controlType.EndsWith(".MenuItem", StringComparison.Ordinal)
                          || controlType.EndsWith(".TabItem", StringComparison.Ordinal)
                          || controlType.EndsWith(".TreeItem", StringComparison.Ordinal)
                          || controlType.EndsWith(".Hyperlink", StringComparison.Ordinal)
                          || controlType.EndsWith(".Slider", StringComparison.Ordinal)
                          || controlType.EndsWith(".Spinner", StringComparison.Ordinal)
                          || (controlType.EndsWith(".Text", StringComparison.Ordinal) && name.Length > 0);
        }
        if (!interesting || rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0)
            return null;

        var typeName = StripControlType(controlType);
        var sensitive = DesktopElementSanitizer.IsSensitiveControl(
            typeName, name, automationId, isPassword);
        // Пароли никогда не читаем: сразу метка [REDACTED].
        string? valuePreview = sensitive ? DesktopElementSanitizer.Redacted : null;
        if (!sensitive && (canSetValue || controlType.EndsWith(".Edit", StringComparison.Ordinal)
                           || controlType.EndsWith(".Text", StringComparison.Ordinal)))
        {
            try
            {
                if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp)
                    && vp is ValuePattern v)
                    valuePreview = DesktopElementSanitizer.SanitizeValue(v.Current.Value, false);
            }
            catch { }
        }

        // Rect — относительно окна (физические px), формат «left,top,width,height».
        var relL = (int)Math.Round(rect.X) - winRc.Left;
        var relT = (int)Math.Round(rect.Y) - winRc.Top;
        return new DesktopElementInfo(
            RefId: $"e{refNum}",
            ControlType: typeName,
            Name: name,
            AutomationId: automationId,
            Rect: string.Create(CultureInfo.InvariantCulture,
                $"{relL},{relT},{(int)Math.Round(rect.Width)},{(int)Math.Round(rect.Height)}"),
            IsEnabled: enabled,
            IsOffscreen: offscreen,
            CanInvoke: canInvoke,
            CanSetValue: canSetValue && !isPassword,
            ValuePreview: valuePreview);
    }

    private static bool HasPattern(AutomationElement el, AutomationPattern pattern)
    {
        try { return el.TryGetCurrentPattern(pattern, out _); }
        catch { return false; }
    }

    private static string StripControlType(string programmaticName)
        => programmaticName.StartsWith("ControlType.", StringComparison.Ordinal)
            ? programmaticName["ControlType.".Length..]
            : programmaticName;

    /// <summary>Живой элемент по данным снапшота: совпадение типа + rect + AutomationId/имени.</summary>
    private AutomationElement? FindLiveElement(
        IntPtr hwnd, DesktopElementInfo info, RECT winRc, CancellationToken ct)
    {
        AutomationElement? best = null;
        var bestScore = int.MinValue;
        var sw = Stopwatch.StartNew();
        var visited = 0;
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root == null) return null;
            var queue = new Queue<(AutomationElement El, int Depth)>();
            queue.Enqueue((root, 0));
            var walker = TreeWalker.ControlViewWalker;
            TryParseRect(info.Rect, out var il, out var it, out var iw, out var ih);

            while (queue.Count > 0 && visited < 200 && sw.ElapsedMilliseconds < 800)
            {
                ct.ThrowIfCancellationRequested();
                var (el, depth) = queue.Dequeue();
                visited++;
                AutomationElement.AutomationElementInformation cur;
                try { cur = el.Current; }
                catch { goto Enqueue; }

                if (depth > 0)
                {
                    var score = 0;
                    var sameType = string.Equals(
                        StripControlType(cur.ControlType.ProgrammaticName ?? ""),
                        info.ControlType, StringComparison.Ordinal);
                    if (sameType)
                    {
                        score += 2;
                        try
                        {
                            var r = cur.BoundingRectangle;
                            var relL = (int)Math.Round(r.X) - winRc.Left;
                            var relT = (int)Math.Round(r.Y) - winRc.Top;
                            if (Math.Abs(relL - il) <= 8 && Math.Abs(relT - it) <= 8
                                && Math.Abs((int)Math.Round(r.Width) - iw) <= 8
                                && Math.Abs((int)Math.Round(r.Height) - ih) <= 8)
                                score += 4;
                            else
                                goto Enqueue;
                        }
                        catch { goto Enqueue; }
                        var aid = cur.AutomationId ?? "";
                        if (info.AutomationId.Length > 0 || aid.Length > 0)
                        {
                            if (!string.Equals(aid, info.AutomationId, StringComparison.Ordinal))
                                goto Enqueue;
                            score += 4;
                        }
                        if (string.Equals(cur.Name ?? "", info.Name, StringComparison.Ordinal))
                            score += 1;
                        if (score > bestScore) { bestScore = score; best = el; }
                    }
                }

            Enqueue:
                if (depth >= UiaMaxDepth) continue;
                AutomationElement? child = null;
                try { child = walker.GetFirstChild(el); } catch { }
                while (child != null && sw.ElapsedMilliseconds < 800)
                {
                    queue.Enqueue((child, depth + 1));
                    AutomationElement? sibling = null;
                    try { sibling = walker.GetNextSibling(child); } catch { }
                    child = sibling;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return best;
    }

    private bool TryUiaInvoke(IntPtr hwnd, DesktopElementInfo info, CancellationToken ct)
    {
        try
        {
            if (!NativeMethods.GetWindowRect(hwnd, out var rc)) return false;
            var el = FindLiveElement(hwnd, info, rc, ct);
            if (el == null) return false;
            if (el.TryGetCurrentPattern(InvokePattern.Pattern, out var ip)
                && ip is InvokePattern invoke)
            {
                invoke.Invoke();
                return true;
            }
            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sp)
                && sp is SelectionItemPattern sel)
            {
                sel.Select();
                return true;
            }
            if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tp)
                && tp is TogglePattern tog)
            {
                tog.Toggle();
                return true;
            }
            if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ecp)
                && ecp is ExpandCollapsePattern ec)
            {
                if (ec.Current.ExpandCollapseState == ExpandCollapseState.Collapsed)
                    ec.Expand();
                else
                    ec.Collapse();
                return true;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log.Warn($"uia-invoke failed: {ex.Message}", "Desktop"); }
        return false;
    }

    private bool TryUiaSetValue(IntPtr hwnd, DesktopElementInfo info, string text, CancellationToken ct)
    {
        try
        {
            if (!NativeMethods.GetWindowRect(hwnd, out var rc)) return false;
            var el = FindLiveElement(hwnd, info, rc, ct);
            if (el == null) return false;
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp)
                && vp is ValuePattern v && !v.Current.IsReadOnly)
            {
                v.SetValue(text);
                return true;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log.Warn($"uia-value failed: {ex.Message}", "Desktop"); }
        return false;
    }

    private bool TryUiaScroll(
        IntPtr hwnd, DesktopElementInfo info, string direction, int amount, CancellationToken ct)
    {
        try
        {
            if (!NativeMethods.GetWindowRect(hwnd, out var rc)) return false;
            var el = FindLiveElement(hwnd, info, rc, ct);
            if (el == null) return false;
            if (!el.TryGetCurrentPattern(ScrollPattern.Pattern, out var sp) || sp is not ScrollPattern scroll)
                return false;
            var horiz = ScrollAmount.NoAmount;
            var vert = ScrollAmount.NoAmount;
            switch (direction)
            {
                case "up":
                    if (!scroll.Current.VerticallyScrollable) return false;
                    vert = ScrollAmount.SmallDecrement;
                    break;
                case "down":
                    if (!scroll.Current.VerticallyScrollable) return false;
                    vert = ScrollAmount.SmallIncrement;
                    break;
                case "left":
                    if (!scroll.Current.HorizontallyScrollable) return false;
                    horiz = ScrollAmount.SmallDecrement;
                    break;
                case "right":
                    if (!scroll.Current.HorizontallyScrollable) return false;
                    horiz = ScrollAmount.SmallIncrement;
                    break;
                default:
                    return false;
            }
            var steps = Math.Min(amount, 20);
            for (var i = 0; i < steps; i++)
            {
                ct.ThrowIfCancellationRequested();
                scroll.Scroll(horiz, vert);
            }
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log.Warn($"uia-scroll failed: {ex.Message}", "Desktop"); }
        return false;
    }

    private bool TryUiaFocus(IntPtr hwnd, DesktopElementInfo info, CancellationToken ct)
    {
        try
        {
            if (!NativeMethods.GetWindowRect(hwnd, out var rc)) return false;
            var el = FindLiveElement(hwnd, info, rc, ct);
            if (el == null) return false;
            el.SetFocus();
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    // ── Перечисление окон ───────────────────────────────────────────────

    private List<BuddyWindowInfo> ListTopLevelWindows()
    {
        var list = new List<BuddyWindowInfo>(64);
        var selfPid = unchecked((uint)Environment.ProcessId);
        var sb = new StringBuilder(256);

        _ = NativeMethods.EnumWindows((h, lParam) =>
        {
            if (!NativeMethods.IsWindowVisible(h)) return true;
            var len = NativeMethods.GetWindowTextLength(h);
            if (len <= 0) return true;
            sb.Capacity = Math.Max(sb.Capacity, len + 1);
            _ = NativeMethods.GetWindowText(h, sb, sb.Capacity);
            var title = sb.ToString().Trim();
            sb.Clear();
            if (title.Length == 0) return true;

            if (!NativeMethods.GetWindowRect(h, out var rc) || rc.Width <= 0 || rc.Height <= 0)
                return true;
            _ = NativeMethods.GetWindowThreadProcessId(h, out var pid);
            if (pid == selfPid) return true; // свои окна — никогда не цель.
            if (IsCloaked(h)) return true;   // UWP shell-фреймы (cloaked).

            string processName;
            try { processName = Process.GetProcessById(unchecked((int)pid)).ProcessName; }
            catch { processName = ""; }

            list.Add(new BuddyWindowInfo(
                h.ToInt64(), title, processName,
                IsVisible: !NativeMethods.IsIconic(h),
                Rect: FormatRect(rc)));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private static bool IsCloaked(IntPtr hwnd)
    {
        try
        {
            return NativeMethods.DwmGetWindowAttribute(
                       hwnd, NativeMethods.DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0
                   && cloaked != 0;
        }
        catch { return false; }
    }

    // ── Передний план / фокус ───────────────────────────────────────────

    private static void BringToForeground(long hwndValue)
    {
        var hwnd = new IntPtr(hwndValue);
        try
        {
            if (NativeMethods.IsIconic(hwnd))
                _ = NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
            var foreground = NativeMethods.GetForegroundWindow();
            if (foreground == hwnd) return;

            var fgThread = NativeMethods.GetWindowThreadProcessId(foreground, out _);
            var thisThread = NativeMethods.GetCurrentThreadId();
            var attached = false;
            if (fgThread != 0 && fgThread != thisThread)
                attached = NativeMethods.AttachThreadInput(thisThread, fgThread, true);
            try
            {
                _ = NativeMethods.BringWindowToTop(hwnd);
                _ = NativeMethods.SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached)
                    _ = NativeMethods.AttachThreadInput(thisThread, fgThread, false);
            }
        }
        catch { }
    }

    // ── SendInput: мышь/клавиатура ──────────────────────────────────────

    private async Task MoveCursorAsync(int x, int y, GuardSession g)
    {
        SendMouseMove(x, y, g);
        await Task.Delay(15, g.Token).ConfigureAwait(false);
    }

    private void SendMouseMove(int x, int y, GuardSession g)
    {
        SendOne(new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            U = new NativeMethods.INPUTUNION
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = ToAbsoluteX(x),
                    dy = ToAbsoluteY(y),
                    dwFlags = NativeMethods.MOUSEEVENTF_MOVE
                              | NativeMethods.MOUSEEVENTF_ABSOLUTE
                              | NativeMethods.MOUSEEVENTF_VIRTUALDESK,
                },
            },
        }, g);
    }

    private void SendMouseClick(int x, int y, string button, int clickCount, GuardSession g)
    {
        var (down, up) = button?.ToLowerInvariant() switch
        {
            "right" => (NativeMethods.MOUSEEVENTF_RIGHTDOWN, NativeMethods.MOUSEEVENTF_RIGHTUP),
            "middle" => (NativeMethods.MOUSEEVENTF_MIDDLEDOWN, NativeMethods.MOUSEEVENTF_MIDDLEUP),
            _ => (NativeMethods.MOUSEEVENTF_LEFTDOWN, NativeMethods.MOUSEEVENTF_LEFTUP),
        };
        var n = Math.Clamp(clickCount, 1, 3);
        var inputs = new List<NativeMethods.INPUT>(n * 2 + 1)
        {
            new() { type = NativeMethods.INPUT_MOUSE, U = new NativeMethods.INPUTUNION
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = ToAbsoluteX(x), dy = ToAbsoluteY(y),
                    dwFlags = NativeMethods.MOUSEEVENTF_MOVE
                              | NativeMethods.MOUSEEVENTF_ABSOLUTE
                              | NativeMethods.MOUSEEVENTF_VIRTUALDESK,
                },
            } },
        };
        for (var i = 0; i < n; i++)
        {
            inputs.Add(MouseEvent(x, y, down));
            inputs.Add(MouseEvent(x, y, up));
        }
        SendBatch(inputs, g);
    }

    private void SendMouseButton(int x, int y, string button, bool down, GuardSession g)
    {
        var flag = (button?.ToLowerInvariant(), down) switch
        {
            ("right", true) => NativeMethods.MOUSEEVENTF_RIGHTDOWN,
            ("right", false) => NativeMethods.MOUSEEVENTF_RIGHTUP,
            ("middle", true) => NativeMethods.MOUSEEVENTF_MIDDLEDOWN,
            ("middle", false) => NativeMethods.MOUSEEVENTF_MIDDLEUP,
            (_, true) => NativeMethods.MOUSEEVENTF_LEFTDOWN,
            (_, false) => NativeMethods.MOUSEEVENTF_LEFTUP,
        };
        SendOne(MouseEvent(x, y, flag, absolute: true), g);
    }

    /// <summary>Отпускание кнопки мыши в cleanup-пути: ошибки не маскируют отмену.</summary>
    private void TrySendMouseButtonUp(int x, int y, GuardSession g)
    {
        try { SendMouseButton(x, y, "left", down: false, g); }
        catch { }
    }

    private void SendMouseWheel(int x, int y, uint flags, int delta, GuardSession g)
    {
        SendBatch(new[]
        {
            new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_MOUSE,
                U = new NativeMethods.INPUTUNION
                {
                    mi = new NativeMethods.MOUSEINPUT
                    {
                        dx = ToAbsoluteX(x), dy = ToAbsoluteY(y),
                        dwFlags = NativeMethods.MOUSEEVENTF_MOVE
                                  | NativeMethods.MOUSEEVENTF_ABSOLUTE
                                  | NativeMethods.MOUSEEVENTF_VIRTUALDESK,
                    },
                },
            },
            new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_MOUSE,
                U = new NativeMethods.INPUTUNION
                {
                    mi = new NativeMethods.MOUSEINPUT
                    {
                        mouseData = unchecked((uint)delta),
                        dwFlags = flags,
                    },
                },
            },
        }, g);
    }

    private static NativeMethods.INPUT MouseEvent(int x, int y, uint flags, bool absolute = false)
        => new()
        {
            type = NativeMethods.INPUT_MOUSE,
            U = new NativeMethods.INPUTUNION
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = absolute ? ToAbsoluteX(x) : 0,
                    dy = absolute ? ToAbsoluteY(y) : 0,
                    dwFlags = flags | (absolute
                        ? NativeMethods.MOUSEEVENTF_MOVE
                          | NativeMethods.MOUSEEVENTF_ABSOLUTE
                          | NativeMethods.MOUSEEVENTF_VIRTUALDESK
                        : 0),
                },
            },
        };

    /// <summary>Модификаторы вниз → клавиша down/up → модификаторы вверх (обратный порядок).</summary>
    private void SendChord(ParsedKeyChord chord, GuardSession g)
    {
        var inputs = new List<NativeMethods.INPUT>(chord.ModifiersVk.Count * 2 + 2);
        foreach (var m in chord.ModifiersVk)
            inputs.Add(KeyEvent(m, IsExtendedVk(m), keyUp: false));
        var ext = IsExtendedVk(chord.MainKeyVk);
        inputs.Add(KeyEvent(chord.MainKeyVk, ext, keyUp: false));
        inputs.Add(KeyEvent(chord.MainKeyVk, ext, keyUp: true));
        for (var i = chord.ModifiersVk.Count - 1; i >= 0; i--)
            inputs.Add(KeyEvent(chord.ModifiersVk[i], IsExtendedVk(chord.ModifiersVk[i]), keyUp: true));
        SendBatch(inputs, g);
    }

    private static bool IsExtendedVk(ushort vk)
        => vk is >= DesktopKeyChordParser.VkPrior and <= DesktopKeyChordParser.VkDown
           or DesktopKeyChordParser.VkInsert or DesktopKeyChordParser.VkDelete
           or DesktopKeyChordParser.VkLWin or 0x5C;

    private void SendUnicodeChar(char ch, GuardSession g)
    {
        SendBatch(new[]
        {
            new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_KEYBOARD,
                U = new NativeMethods.INPUTUNION
                {
                    ki = new NativeMethods.KEYBDINPUT
                    {
                        wVk = 0, wScan = ch,
                        dwFlags = NativeMethods.KEYEVENTF_UNICODE,
                    },
                },
            },
            new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_KEYBOARD,
                U = new NativeMethods.INPUTUNION
                {
                    ki = new NativeMethods.KEYBDINPUT
                    {
                        wVk = 0, wScan = ch,
                        dwFlags = NativeMethods.KEYEVENTF_UNICODE | NativeMethods.KEYEVENTF_KEYUP,
                    },
                },
            },
        }, g);
    }

    private static NativeMethods.INPUT KeyEvent(ushort vk, bool extended, bool keyUp)
        => new()
        {
            type = NativeMethods.INPUT_KEYBOARD,
            U = new NativeMethods.INPUTUNION
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = vk,
                    dwFlags = (extended ? NativeMethods.KEYEVENTF_EXTENDEDKEY : 0)
                              | (keyUp ? NativeMethods.KEYEVENTF_KEYUP : 0),
                },
            },
        };

    private void SendOne(NativeMethods.INPUT input, GuardSession g)
    {
        using var _ = g.SelfInputScope();
        var sent = NativeMethods.SendInput(1, new[] { input }, Marshal.SizeOf<NativeMethods.INPUT>());
        if (sent == 0)
        {
            var err = Marshal.GetLastWin32Error();
            _log.Warn($"SendInput blocked (err={err})", "Desktop");
            throw new InputBlockedException($"SendInput failed: Win32 error {err}.");
        }
    }

    private void SendBatch(IReadOnlyList<NativeMethods.INPUT> inputs, GuardSession g)
    {
        if (inputs.Count == 0) return;
        using var _ = g.SelfInputScope();
        var arr = inputs as NativeMethods.INPUT[] ?? new List<NativeMethods.INPUT>(inputs).ToArray();
        var sent = NativeMethods.SendInput((uint)arr.Length, arr, Marshal.SizeOf<NativeMethods.INPUT>());
        if (sent == 0)
        {
            var err = Marshal.GetLastWin32Error();
            _log.Warn($"SendInput blocked (err={err})", "Desktop");
            throw new InputBlockedException($"SendInput failed: Win32 error {err}.");
        }
    }

    private sealed class InputBlockedException : Exception
    {
        public InputBlockedException(string message) : base(message) { }
    }

    private static int ToAbsoluteX(int x)
    {
        var vx = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        var vw = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        return vw > 1 ? (int)Math.Round((x - vx) * 65535.0 / (vw - 1)) : 0;
    }

    private static int ToAbsoluteY(int y)
    {
        var vy = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        var vh = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
        return vh > 1 ? (int)Math.Round((y - vy) * 65535.0 / (vh - 1)) : 0;
    }

    // ── Скриншот окна: PrintWindow → BitBlt fallback, даунскейл, JPEG ────

    private (byte[] Bytes, int ImageWidth, int ImageHeight)? CaptureWindow(IntPtr hwnd, RECT rc)
    {
        var w = rc.Width;
        var h = rc.Height;
        if (w <= 0 || h <= 0) return null;

        try
        {
            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            var printed = false;
            using (var g = Graphics.FromImage(bmp))
            {
                var hdc = g.GetHdc();
                try { printed = NativeMethods.PrintWindow(hwnd, hdc, NativeMethods.PW_RENDERFULLCONTENT); }
                finally { g.ReleaseHdc(hdc); }
            }

            if (!printed || IsMostlyBlack(bmp))
            {
                // Fallback: BitBlt с экрана (PrintWindow отказал/вернул чёрное —
                // частая история для GPU-окон и некоторых UWP).
                using var g = Graphics.FromImage(bmp);
                var dest = g.GetHdc();
                var screen = NativeMethods.GetDC(IntPtr.Zero);
                try
                {
                    _ = NativeMethods.BitBlt(dest, 0, 0, w, h, screen, rc.Left, rc.Top,
                        NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT);
                }
                finally
                {
                    g.ReleaseHdc(dest);
                    _ = NativeMethods.ReleaseDC(IntPtr.Zero, screen);
                }
            }

            var scale = Math.Min(1.0, (double)ScreenshotMaxEdge / Math.Max(w, h));
            var outW = Math.Max(1, (int)Math.Round(w * scale));
            var outH = Math.Max(1, (int)Math.Round(h * scale));
            Bitmap final = bmp;
            if (scale < 1.0)
            {
                var scaled = new Bitmap(outW, outH, PixelFormat.Format24bppRgb);
                using (var g2 = Graphics.FromImage(scaled))
                {
                    g2.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g2.DrawImage(bmp, 0, 0, outW, outH);
                }
                final = scaled;
            }
            try
            {
                var bytes = EncodeJpeg(final);
                return bytes.Length > 0 ? (bytes, outW, outH) : null;
            }
            finally
            {
                if (!ReferenceEquals(final, bmp)) final.Dispose();
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"window screenshot failed: {ex.Message}", "Desktop");
            return null;
        }
    }

    /// <summary>Грубая проверка «PrintWindow вернул чёрный кадр»: выборка пикселей.</summary>
    private static bool IsMostlyBlack(Bitmap bmp)
    {
        try
        {
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                long lit = 0, sampled = 0;
                var stepX = Math.Max(1, bmp.Width / 32);
                var stepY = Math.Max(1, bmp.Height / 32);
                var stride = data.Stride;
                var scan0 = data.Scan0;
                for (var y = 0; y < bmp.Height; y += stepY)
                {
                    var rowOff = (long)y * stride;
                    for (var x = 0; x < bmp.Width; x += stepX)
                    {
                        var p = scan0 + (nint)(rowOff + (long)x * 4);
                        sampled++;
                        var sum = Marshal.ReadByte(p)
                                  + Marshal.ReadByte(p + 1)
                                  + Marshal.ReadByte(p + 2);
                        if (sum > 24) lit++; // ~среднее > 8/255
                    }
                }
                return sampled > 0 && lit * 100 / sampled < 2;
            }
            finally { bmp.UnlockBits(data); }
        }
        catch { return false; }
    }

    private static byte[] EncodeJpeg(Bitmap bmp)
    {
        var codec = ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(c => c.MimeType == "image/jpeg");
        if (codec == null)
        {
            using var png = new MemoryStream();
            bmp.Save(png, ImageFormat.Png);
            return png.ToArray();
        }
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, JpegQuality);
        using var ms = new MemoryStream();
        bmp.Save(ms, codec, ep);
        return ms.ToArray();
    }

    // ── Оверлей на UI-потоке ────────────────────────────────────────────

    private DesktopControlOverlayWindow? EnsureOverlay()
    {
        var disp = System.Windows.Application.Current?.Dispatcher;
        if (disp == null || disp.HasShutdownStarted) return null;
        lock (_overlayGate)
        {
            if (_overlay == null || _overlay.Dispatcher.HasShutdownStarted)
            {
                try { _overlay = disp.Invoke(() => new DesktopControlOverlayWindow()); }
                catch { return null; }
            }
            return _overlay;
        }
    }

    // ── Результаты ──────────────────────────────────────────────────────

    private static DesktopActionResult Ok(string summary, ActionTarget target, string method)
        => new(true, null, null, summary, target.HwndValue, target.Info.Title, method);

    private static DesktopActionResult Fail(
        string code, string message, ActionTarget? target = null,
        BuddyWindowInfo? win = null, IReadOnlyList<BuddyWindowInfo>? candidates = null)
        => new(false, code, message, message,
            target?.HwndValue ?? win?.Hwnd,
            target?.Info.Title ?? win?.Title,
            null, candidates);

    private static DesktopActionResult Fail(TargetResolution r)
        => new(false, r.Code ?? DesktopControlErrorCodes.WindowNotFound,
            r.Message ?? "Window not found.", r.Message ?? "Window not found.",
            null, null, null, r.Candidates);

    private static DesktopInspectResult InspectFail(string code, string message, BuddyWindowInfo? win = null)
        => new(false, code, message, win?.Hwnd ?? 0, win?.Title ?? "", win?.ProcessName ?? "",
            "", null, null, null, null, 0, 0,
            Array.Empty<DesktopElementInfo>(), null, null);

    private static DesktopInspectResult InspectFail(TargetResolution r)
        => new(false, r.Code ?? DesktopControlErrorCodes.WindowNotFound,
            r.Message ?? "Window not found.", 0, "", "", "",
            null, null, null, null, 0, 0,
            Array.Empty<DesktopElementInfo>(), null, r.Candidates);

    private static string FormatRect(RECT r)
        => string.Create(CultureInfo.InvariantCulture, $"{r.Left},{r.Top},{r.Width},{r.Height}");

    private static bool TryParseRect(string? rect, out int l, out int t, out int w, out int h)
    {
        l = t = w = h = 0;
        if (string.IsNullOrWhiteSpace(rect)) return false;
        var parts = rect.Replace('x', ',').Replace('X', ',').Split(',');
        if (parts.Length != 4) return false;
        if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out l)
            || !int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out t)
            || !int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out w)
            || !int.TryParse(parts[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out h))
            return false;
        return true;
    }

    // ── Dispose ─────────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _snapshots.Clear();
        DesktopControlOverlayWindow? overlay;
        lock (_overlayGate) { overlay = _overlay; _overlay = null; }
        if (overlay != null)
        {
            try
            {
                if (overlay.Dispatcher.CheckAccess()) overlay.Close();
                else overlay.Dispatcher.BeginInvoke(new Action(() => overlay.Close()));
            }
            catch { }
        }
    }

    // ── Win32 ───────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    private static class NativeMethods
    {
        internal delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        internal const int INPUT_MOUSE = 0;
        internal const int INPUT_KEYBOARD = 1;

        internal const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        internal const uint KEYEVENTF_KEYUP = 0x0002;
        internal const uint KEYEVENTF_UNICODE = 0x0004;

        internal const uint MOUSEEVENTF_MOVE = 0x0001;
        internal const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        internal const uint MOUSEEVENTF_LEFTUP = 0x0004;
        internal const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        internal const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        internal const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        internal const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
        internal const uint MOUSEEVENTF_WHEEL = 0x0800;
        internal const uint MOUSEEVENTF_HWHEEL = 0x1000;
        internal const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
        internal const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

        internal const int SM_XVIRTUALSCREEN = 76;
        internal const int SM_YVIRTUALSCREEN = 77;
        internal const int SM_CXVIRTUALSCREEN = 78;
        internal const int SM_CYVIRTUALSCREEN = 79;

        internal const int SW_RESTORE = 9;
        internal const uint PW_RENDERFULLCONTENT = 2;
        internal const int DWMWA_CLOAKED = 14;
        internal const uint SRCCOPY = 0x00CC0020;
        internal const uint CAPTUREBLT = 0x40000000;

        [StructLayout(LayoutKind.Sequential)]
        internal struct MOUSEINPUT
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct KEYBDINPUT
        {
            public ushort wVk, wScan;
            public uint dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit)]
        internal struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct INPUT
        {
            public uint type;
            public INPUTUNION U;
        }

        [DllImport("user32.dll")]
        internal static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        internal static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        internal static extern uint GetCurrentThreadId();


        [DllImport("dwmapi.dll")]
        internal static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute,
            out int pvAttribute, int cbAttribute);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll")]
        internal static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        internal static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest,
            int wDest, int hDest, IntPtr hdcSource, int xSrc, int ySrc, uint rop);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        internal static extern int GetSystemMetrics(int nIndex);
    }
}
