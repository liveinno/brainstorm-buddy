using BrainstormBuddy.Core.Images;

namespace BrainstormBuddy.Tools.Host;

/// <summary>
/// Стабильные коды ошибок desktop-контракта (не локализуются). Возвращаются в
/// <see cref="DesktopActionResult.ErrorCode"/>/<see cref="DesktopInspectResult.ErrorCode"/>
/// и пробрасываются в <c>BuddyToolResult.ErrorCode</c> инструментами desktop_*.
/// </summary>
public static class DesktopControlErrorCodes
{
    /// <summary>Тумблер DesktopControlEnabled выключен — любой контроль запрещён.</summary>
    public const string DesktopControlDisabled = "desktop-control-disabled";
    /// <summary>Целевое окно не найдено по title/process/hwnd.</summary>
    public const string WindowNotFound = "window-not-found";
    /// <summary>Селектору соответствует несколько окон — нужен hwnd/уточнение.</summary>
    public const string WindowAmbiguous = "window-ambiguous";
    /// <summary>element_ref/snapshot_id устарел (снапшот другого состояния UI).</summary>
    public const string StaleRef = "stale-ref";
    /// <summary>Невалидные аргументы действия (пустой селектор, нет text/keys/точек).</summary>
    public const string InvalidArgument = "invalid-argument";
    /// <summary>Цель — защищённый хост (терминал/агент/сам Buddy): автоматизация запрещена.</summary>
    public const string TargetProtected = "target-protected";
    /// <summary>ОС/хост заблокировал ввод (secure desktop, elevated target, foreground lock).</summary>
    public const string InputBlocked = "input-blocked";
    /// <summary>Пользователь отменил действие (карточка/ESC/hotkey).</summary>
    public const string UserCancelled = "user-cancelled";
    /// <summary>Пользователь перехватил ввод во время выполнения (мышь/клавиатура сдвинулись).</summary>
    public const string UserIntervened = "user-intervened";
}

/// <summary>Запрос инспекции окна: UIA-дерево + опциональный скриншот.</summary>
public sealed record DesktopInspectRequest(
    /// <summary>Селектор окна: подстрока заголовка или имени процесса.</summary>
    string? Window,
    /// <summary>Точный hwnd — приоритетнее <paramref name="Window"/>.</summary>
    long? Hwnd,
    /// <summary>Приложить скриншот окна (ChatImagePayload для vision).</summary>
    bool IncludeScreenshot,
    /// <summary>Максимум элементов UIA-дерева в ответе.</summary>
    int MaxElements,
    /// <summary>Максимальная глубина UIA-дерева.</summary>
    int MaxDepth);

/// <summary>Один узел UIA-дерева. RefId — короткая ссылка снапшота («e1», «e2», …).</summary>
public sealed record DesktopElementInfo(
    /// <summary>Ссылка вида «e1»; валидна только внутри SnapshotId выдавшего её inspect.</summary>
    string RefId,
    /// <summary>UIA ControlType («Button», «Edit», «MenuItem», …).</summary>
    string ControlType,
    /// <summary>Отображаемое имя элемента.</summary>
    string Name,
    /// <summary>UIA AutomationId (может быть пустым).</summary>
    string AutomationId,
    /// <summary>Физический прямоугольник «left,top,width,height» (формат BuddyWindowInfo.Rect).</summary>
    string Rect,
    bool IsEnabled,
    bool IsOffscreen,
    /// <summary>Элемент поддерживает InvokePattern (кликабелен).</summary>
    bool CanInvoke,
    /// <summary>Элемент поддерживает ValuePattern (можно вводить текст).</summary>
    bool CanSetValue,
    /// <summary>Короткий предпросмотр текущего значения (для Edit/Text).</summary>
    string? ValuePreview);

/// <summary>Результат инспекции окна.</summary>
public sealed record DesktopInspectResult(
    bool Ok,
    /// <summary>Стабильный код ошибки из <see cref="DesktopControlErrorCodes"/>; null при Ok.</summary>
    string? ErrorCode,
    string? ErrorMessage,
    /// <summary>HWND целевого окна (0 при ошибке до выбора окна).</summary>
    long Hwnd,
    string WindowTitle,
    string ProcessName,
    /// <summary>Физический прямоугольник окна «left,top,width,height».</summary>
    string WindowRect,
    /// <summary>ID снапшота UIA — элементные ссылки действительны только с ним.</summary>
    string? SnapshotId,
    /// <summary>ID выданного скриншота — принимается действиями для координатных кликов.</summary>
    string? ScreenshotId,
    int? ImageWidth,
    int? ImageHeight,
    /// <summary>DPI-шкала окна (physical/logical) по осям.</summary>
    double DpiScaleX,
    double DpiScaleY,
    IReadOnlyList<DesktopElementInfo> Elements,
    /// <summary>Скриншот окна для vision-контекста (тот же канал, что у file.view_image).</summary>
    ChatImagePayload? Screenshot,
    /// <summary>Кандидаты при <see cref="DesktopControlErrorCodes.WindowAmbiguous"/>.</summary>
    IReadOnlyList<BuddyWindowInfo>? AmbiguousCandidates);

/// <summary>Результат одного действия контроля (activate/click/type/key/scroll/drag).</summary>
public sealed record DesktopActionResult(
    bool Ok,
    /// <summary>Стабильный код ошибки из <see cref="DesktopControlErrorCodes"/>; null при Ok.</summary>
    string? ErrorCode,
    string? ErrorMessage,
    /// <summary>Человекочитаемая сводка фактически выполненного действия.</summary>
    string Summary,
    long? Hwnd = null,
    string? WindowTitle = null,
    /// <summary>Способ выполнения («uia-invoke», «uia-value», «sendinput», «setforeground»).</summary>
    string? MethodUsed = null,
    /// <summary>Кандидаты при <see cref="DesktopControlErrorCodes.WindowAmbiguous"/>.</summary>
    IReadOnlyList<BuddyWindowInfo>? AmbiguousCandidates = null);

/// <summary>
/// Хост-контракт управления чужими окнами Windows (BB-082). Реализация — в
/// app-проекте (UIA + SendInput + DWM): ядро не знает Win32. Все координаты —
/// ФИЗИЧЕСКИЕ пиксели экрана; element_ref/snapshot_id/screenshot_id выдаются
/// <see cref="InspectAsync"/> и валидируются реализацией (stale →
/// <see cref="DesktopControlErrorCodes.StaleRef"/>). Контроль обязан честно
/// отказывать кодами ошибок, а не молча промахиваться.
/// </summary>
public interface IBuddyDesktopController
{
    /// <summary>Выбор окна + UIA-снимок (+ опционально скриншот).</summary>
    Task<DesktopInspectResult> InspectAsync(DesktopInspectRequest request, CancellationToken ct);

    /// <summary>Активировать (вывести на передний план) окно.</summary>
    Task<DesktopActionResult> ActivateWindowAsync(
        string? window, long? hwnd, CancellationToken ct);

    /// <summary>Клик по элементу снапшота (element_ref) или по координатам
    /// скриншота (x,y + screenshot_id). button: "left"|"right"|"middle".</summary>
    Task<DesktopActionResult> ClickAsync(
        string? window, long? hwnd,
        string? elementRef, string? snapshotId,
        int? x, int? y, string? screenshotId,
        string button, int clickCount, CancellationToken ct);

    /// <summary>Ввод текста в элемент (element_ref + clearFirst) или в
    /// фокус целевого окна.</summary>
    Task<DesktopActionResult> TypeAsync(
        string? window, long? hwnd,
        string? elementRef, string? snapshotId,
        string text, bool clearFirst, CancellationToken ct);

    /// <summary>Нажатие клавиши/комбинации («Ctrl+S», «Enter», «Alt+Tab») в окно.</summary>
    Task<DesktopActionResult> PressKeyAsync(
        string? window, long? hwnd, string keys, CancellationToken ct);

    /// <summary>Прокрутка в элементе/точке окна. direction: "up"|"down"|"left"|"right".</summary>
    Task<DesktopActionResult> ScrollAsync(
        string? window, long? hwnd,
        string? elementRef, string? snapshotId,
        int? x, int? y, string? screenshotId,
        string direction, int amount, CancellationToken ct);

    /// <summary>Перетаскивание between двумя точками: элементы снапшота или
    /// координаты скриншота (оба конца одного типа).</summary>
    Task<DesktopActionResult> DragAsync(
        string? window, long? hwnd,
        string? fromElementRef, string? toElementRef, string? snapshotId,
        int? fromX, int? fromY, int? toX, int? toY, string? screenshotId,
        CancellationToken ct);
}

/// <summary>
/// Пересчёт координат снимка окна в физические пиксели экрана. Чистые функции
/// без Win32 — единая точка истины для tool-валидации и app-реализации.
///
/// Скриншот может быть ужат (SendMaxSide): dpiScaleX/Y — это «физических
/// пикселей окна на один пиксель изображения» = windowPhysical / imageSize.
/// Для 1:1-растра окна она совпадает с DPI-шкалой монитора; для даунскейленного
/// снимка — больше. Координаты вне изображения/окна отвергаются (null), а не
/// клампятся — молчаливый клик мимо цели опаснее честного отказа.
/// </summary>
public static class DesktopCoordinateScaler
{
    /// <summary>
    /// Точка изображения → физическая точка экрана внутри окна.
    /// <paramref name="windowLeft"/>/<paramref name="windowTop"/>/
    /// <paramref name="windowWidth"/>/<paramref name="windowHeight"/> — физические
    /// пиксели (могут быть отрицательными на мониторах левее/выше primary).
    /// </summary>
    public static bool TryMapToScreen(
        double imageX, double imageY,
        int imageWidth, int imageHeight,
        double windowLeft, double windowTop,
        double windowWidth, double windowHeight,
        double dpiScaleX, double dpiScaleY,
        out int screenX, out int screenY)
    {
        screenX = 0;
        screenY = 0;
        if (imageWidth <= 0 || imageHeight <= 0 ||
            windowWidth <= 0 || windowHeight <= 0 ||
            dpiScaleX <= 0 || dpiScaleY <= 0 ||
            imageX < 0 || imageY < 0 ||
            imageX >= imageWidth || imageY >= imageHeight)
            return false;

        var physicalX = imageX * dpiScaleX;
        var physicalY = imageY * dpiScaleY;
        if (physicalX >= windowWidth || physicalY >= windowHeight)
            return false;

        screenX = (int)Math.Round(windowLeft + physicalX, MidpointRounding.AwayFromZero);
        screenY = (int)Math.Round(windowTop + physicalY, MidpointRounding.AwayFromZero);
        return true;
    }

    /// <summary>Обёртка с кортежным результатом для вызовов вида Try-pattern.</summary>
    public static (int X, int Y)? MapToScreen(
        double imageX, double imageY,
        int imageWidth, int imageHeight,
        double windowLeft, double windowTop,
        double windowWidth, double windowHeight,
        double dpiScaleX, double dpiScaleY)
        => TryMapToScreen(imageX, imageY, imageWidth, imageHeight,
                windowLeft, windowTop, windowWidth, windowHeight,
                dpiScaleX, dpiScaleY, out var sx, out var sy)
            ? (sx, sy)
            : null;

    /// <summary>
    /// Линейный пересчёт без явной шкалы: растр изображения покрывает всё окно
    /// (scale выводится из window/image). Эквивалентен
    /// <see cref="TryMapToScreen"/> c dpiScale = windowSize/imageSize.
    /// </summary>
    public static bool TryMapFraction(
        double imageX, double imageY,
        int imageWidth, int imageHeight,
        double windowLeft, double windowTop,
        double windowWidth, double windowHeight,
        out int screenX, out int screenY)
        => TryMapToScreen(imageX, imageY, imageWidth, imageHeight,
            windowLeft, windowTop, windowWidth, windowHeight,
            windowWidth / imageWidth, windowHeight / imageHeight,
            out screenX, out screenY);
}
