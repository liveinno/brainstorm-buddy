namespace BrainstormBuddy.Tools.Host;

/// <summary>
/// Результат резолвинга оконного селектора desktop_* (BB-082). <see cref="Match"/> —
/// единственное подходящее окно; <see cref="ErrorCode"/> — стабильный код из
/// <see cref="DesktopControlErrorCodes"/>; <see cref="Candidates"/> — список окон при
/// <see cref="DesktopControlErrorCodes.WindowAmbiguous"/> (чтобы модель могла уточнить hwnd).
/// </summary>
public sealed record WindowMatchResult(
    BuddyWindowInfo? Match,
    string? ErrorCode,
    string? ErrorMessage,
    IReadOnlyList<BuddyWindowInfo>? Candidates);

/// <summary>
/// Селектор окна для desktop_*-инструментов. Приоритеты:
///   1) явный hwnd (&gt;0) — точное совпадение;
///   2) точное совпадение Title/ProcessName (case-insensitive, «.exe» игнорируется)
///      — побеждает только будучи единственным;
///   3) подстрока в Title/ProcessName: 1 → Match, 0 → WindowNotFound, &gt;1 → WindowAmbiguous.
/// Собственный процесс Buddy и защищённые хосты отфильтровывает реализация
/// <c>IBuddyDesktopController</c> (см. AppBuddyDesktopController) — матчер остаётся
/// чистой функцией без Win32/PID-знаний и покрывается unit-тестами в Core.
/// </summary>
public static class DesktopWindowMatcher
{
    /// <summary>Максимум кандидатов, возвращаемых при неоднозначном совпадении.</summary>
    private const int MaxCandidates = 10;

    /// <summary>
    /// Разрешает селектор окна: <paramref name="hwnd"/> важнее <paramref name="windowQuery"/>.
    /// </summary>
    public static WindowMatchResult Resolve(
        IReadOnlyList<BuddyWindowInfo> windows,
        string? windowQuery,
        long? hwnd)
    {
        if (hwnd is > 0)
        {
            foreach (var w in windows)
            {
                if (w.Hwnd == hwnd.Value)
                    return new WindowMatchResult(w, null, null, null);
            }
            return new WindowMatchResult(
                null,
                DesktopControlErrorCodes.WindowNotFound,
                $"Window hwnd {hwnd} not found.",
                null);
        }

        if (string.IsNullOrWhiteSpace(windowQuery))
        {
            return new WindowMatchResult(
                null,
                DesktopControlErrorCodes.InvalidArgument,
                "Specify 'window' or 'hwnd'.",
                null);
        }

        var query = windowQuery.Trim();

        // 1) Точное совпадение Title или ProcessName (без расширения «.exe»).
        List<BuddyWindowInfo>? exact = null;
        foreach (var w in windows)
        {
            if (!TitleEquals(w, query) && !ProcessNameEquals(w, query))
                continue;
            (exact ??= new List<BuddyWindowInfo>()).Add(w);
        }
        if (exact is { Count: 1 })
            return new WindowMatchResult(exact[0], null, null, null);
        if (exact is { Count: > 1 })
        {
            return new WindowMatchResult(
                null,
                DesktopControlErrorCodes.WindowAmbiguous,
                $"Multiple windows match '{query}'; specify hwnd.",
                Cap(exact));
        }

        // 2) Подстрока в Title или ProcessName.
        List<BuddyWindowInfo>? partial = null;
        foreach (var w in windows)
        {
            if (!TitleContains(w, query) && !ProcessNameContains(w, query))
                continue;
            (partial ??= new List<BuddyWindowInfo>()).Add(w);
        }
        return partial switch
        {
            null => new WindowMatchResult(
                null,
                DesktopControlErrorCodes.WindowNotFound,
                $"No window matches '{query}'.",
                null),
            { Count: 1 } => new WindowMatchResult(partial[0], null, null, null),
            _ => new WindowMatchResult(
                null,
                DesktopControlErrorCodes.WindowAmbiguous,
                $"Multiple windows match '{query}'; specify hwnd.",
                Cap(partial)),
        };
    }

    private static IReadOnlyList<BuddyWindowInfo> Cap(List<BuddyWindowInfo> candidates)
        => candidates.Count <= MaxCandidates ? candidates : candidates.GetRange(0, MaxCandidates);

    private static bool TitleEquals(BuddyWindowInfo w, string query)
        => string.Equals(w.Title, query, StringComparison.OrdinalIgnoreCase);

    private static bool ProcessNameEquals(BuddyWindowInfo w, string query)
        => string.Equals(StripExeSuffix(w.ProcessName), StripExeSuffix(query),
            StringComparison.OrdinalIgnoreCase);

    private static bool TitleContains(BuddyWindowInfo w, string query)
        => w.Title.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static bool ProcessNameContains(BuddyWindowInfo w, string query)
        => w.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase);

    /// <summary>Срезает хвост «.exe» у имени процесса/запроса (case-insensitive).</summary>
    private static string StripExeSuffix(string name)
        => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? name[..^4]
            : name;
}

/// <summary>
/// Одна клавиатурная комбинация: модификаторы + основная клавиша как Win32
/// Virtual-Key. <see cref="Canonical"/> — нормализованная форма («Ctrl+Shift+S»)
/// для логов и сравнений.
/// </summary>
public sealed record ParsedKeyChord(
    IReadOnlyList<ushort> ModifiersVk,
    ushort MainKeyVk,
    string Canonical);

/// <summary>
/// Парсер «Ctrl+Shift+S» / «Enter» / «Alt+F4» → Win32 virtual-key коды для SendInput.
/// Имена case-insensitive. Опасные системные комбинации уровня secure desktop
/// (Ctrl+Alt+Delete, Win+L) помечаются <see cref="IsBlockedDangerousChord"/> и
/// должны отклоняться контроллером до отправки в окно — они всё равно не доходят
/// до приложения, а попытка является признаком опасной команды. Обычные
/// комбинации приложений (Ctrl+S, Ctrl+C, Alt+F4, Alt+Tab) разрешены.
/// </summary>
public static class DesktopKeyChordParser
{
    // Win32 VK-коды (winuser.h).
    public const ushort VkBack = 0x08;
    public const ushort VkTab = 0x09;
    public const ushort VkReturn = 0x0D;
    public const ushort VkShift = 0x10;
    public const ushort VkControl = 0x11;
    public const ushort VkMenu = 0x12; // Alt
    public const ushort VkEscape = 0x1B;
    public const ushort VkSpace = 0x20;
    public const ushort VkPrior = 0x21; // PageUp
    public const ushort VkNext = 0x22;  // PageDown
    public const ushort VkEnd = 0x23;
    public const ushort VkHome = 0x24;
    public const ushort VkLeft = 0x25;
    public const ushort VkUp = 0x26;
    public const ushort VkRight = 0x27;
    public const ushort VkDown = 0x28;
    public const ushort VkPrintScreen = 0x2C;
    public const ushort VkInsert = 0x2D;
    public const ushort VkDelete = 0x2E;
    public const ushort VkLWin = 0x5B;
    public const ushort VkF1 = 0x70;
    public const ushort VkF24 = 0x87;

    /// <summary>Порядок модификаторов в каноническом виде: Ctrl, Alt, Shift, Win.</summary>
    private static readonly ushort[] CanonicalModifierOrder =
        { VkControl, VkMenu, VkShift, VkLWin };

    private static readonly Dictionary<string, ushort> Modifiers =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Ctrl"] = VkControl, ["Control"] = VkControl,
            ["Alt"] = VkMenu, ["Menu"] = VkMenu,
            ["Shift"] = VkShift,
            ["Win"] = VkLWin, ["LWin"] = VkLWin, ["Super"] = VkLWin,
        };

    private static readonly Dictionary<string, ushort> NamedKeys =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Enter"] = VkReturn, ["Return"] = VkReturn,
            ["Tab"] = VkTab,
            ["Esc"] = VkEscape, ["Escape"] = VkEscape,
            ["Space"] = VkSpace,
            ["Backspace"] = VkBack, ["Back"] = VkBack,
            ["Delete"] = VkDelete, ["Del"] = VkDelete,
            ["Insert"] = VkInsert, ["Ins"] = VkInsert,
            ["Home"] = VkHome,
            ["End"] = VkEnd,
            ["PageUp"] = VkPrior, ["PgUp"] = VkPrior,
            ["PageDown"] = VkNext, ["PgDn"] = VkNext,
            ["Up"] = VkUp,
            ["Down"] = VkDown,
            ["Left"] = VkLeft,
            ["Right"] = VkRight,
            ["PrintScreen"] = VkPrintScreen, ["PrtSc"] = VkPrintScreen,
        };

    private static readonly IReadOnlyDictionary<ushort, string> CanonicalKeyNames =
        new Dictionary<ushort, string>
        {
            [VkReturn] = "Enter",
            [VkTab] = "Tab",
            [VkEscape] = "Esc",
            [VkSpace] = "Space",
            [VkBack] = "Backspace",
            [VkDelete] = "Delete",
            [VkInsert] = "Insert",
            [VkHome] = "Home",
            [VkEnd] = "End",
            [VkPrior] = "PageUp",
            [VkNext] = "PageDown",
            [VkUp] = "Up",
            [VkDown] = "Down",
            [VkLeft] = "Left",
            [VkRight] = "Right",
            [VkPrintScreen] = "PrintScreen",
        };

    /// <summary>
    /// Разбирает комбинацию «Mod+Mod+Key». false + <paramref name="error"/> при пустом
    /// вводе, неизвестном токене, второй основной клавише или комбинации из одних
    /// модификаторов.
    /// </summary>
    public static bool TryParse(string? chord, out ParsedKeyChord? parsed, out string? error)
    {
        parsed = null;
        error = null;
        if (string.IsNullOrWhiteSpace(chord))
        {
            error = "Chord is empty; specify e.g. 'Ctrl+S' or 'Enter'.";
            return false;
        }

        var tokens = chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            error = "Chord is empty; specify e.g. 'Ctrl+S' or 'Enter'.";
            return false;
        }

        List<ushort>? mods = null;
        ushort mainKey = 0;
        var hasMainKey = false;

        foreach (var token in tokens)
        {
            if (Modifiers.TryGetValue(token, out var modVk))
            {
                if (hasMainKey)
                {
                    error = $"Modifier '{token}' must come before the main key in '{chord}'.";
                    return false;
                }
                if (mods?.Contains(modVk) == true)
                {
                    error = $"Duplicate modifier '{token}' in '{chord}'.";
                    return false;
                }
                (mods ??= new List<ushort>(4)).Add(modVk);
                continue;
            }

            if (hasMainKey)
            {
                error = $"Chord '{chord}' has more than one main key ('{token}').";
                return false;
            }
            if (!TryMapMainKey(token, out mainKey))
            {
                error = $"Unknown key '{token}' in '{chord}'.";
                return false;
            }
            hasMainKey = true;
        }

        if (!hasMainKey)
        {
            error = $"Chord '{chord}' contains only modifiers; add a main key.";
            return false;
        }

        var modsList = mods ?? (IReadOnlyList<ushort>)Array.Empty<ushort>();
        parsed = new ParsedKeyChord(modsList, mainKey, BuildCanonical(modsList, mainKey));
        return true;
    }

    /// <summary>
    /// true для системных комбинаций уровня secure desktop: Ctrl+Alt+Delete и Win+L
    /// (блокировка сессии). До окна они не доходят — отправка опасна и бессмысленна.
    /// </summary>
    public static bool IsBlockedDangerousChord(ParsedKeyChord chord)
    {
        var ctrl = chord.ModifiersVk.Contains(VkControl);
        var alt = chord.ModifiersVk.Contains(VkMenu);
        var win = chord.ModifiersVk.Contains(VkLWin);
        return (ctrl && alt && chord.MainKeyVk == VkDelete)
            || (win && chord.MainKeyVk == 'L');
    }

    /// <summary>Основная клавиша: именованный ключ, буква A–Z, цифра 0–9 или F1–F24.</summary>
    private static bool TryMapMainKey(string token, out ushort vk)
    {
        if (NamedKeys.TryGetValue(token, out vk))
            return true;
        if (token.Length == 1)
        {
            var c = char.ToUpperInvariant(token[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                vk = c;
                return true;
            }
        }
        if (token.Length >= 2
            && (token[0] is 'F' or 'f')
            && int.TryParse(token[1..], out var n)
            && n is >= 1 and <= 24)
        {
            vk = (ushort)(VkF1 + n - 1);
            return true;
        }
        vk = 0;
        return false;
    }

    private static string BuildCanonical(IReadOnlyList<ushort> mods, ushort mainKey)
    {
        var sb = new System.Text.StringBuilder(32);
        // Фиксированный порядок модификаторов — Ctrl, Alt, Shift, Win.
        foreach (var vk in CanonicalModifierOrder)
        {
            if (!mods.Contains(vk))
                continue;
            if (sb.Length > 0) sb.Append('+');
            sb.Append(vk switch
            {
                VkControl => "Ctrl",
                VkMenu => "Alt",
                VkShift => "Shift",
                VkLWin => "Win",
                _ => $"VK{vk:X2}",
            });
        }
        if (sb.Length > 0) sb.Append('+');
        sb.Append(CanonicalMainKeyName(mainKey));
        return sb.ToString();
    }

    private static string CanonicalMainKeyName(ushort vk)
    {
        if (vk is >= 0x41 and <= 0x5A or >= 0x30 and <= 0x39)
            return ((char)vk).ToString(); // A–Z, 0–9
        if (vk is >= VkF1 and <= VkF24)
            return $"F{vk - VkF1 + 1}";
        return CanonicalKeyNames.TryGetValue(vk, out var name) ? name : $"VK{vk:X2}";
    }
}

/// <summary>
/// Один кэшированный снапшот UIA окна: геометрия окна и изображения в момент
/// inspect, DPI-шкала и карта элементов «eN» → <see cref="DesktopElementInfo"/>.
/// Ссылки элементов валидны только с <see cref="SnapshotId"/> выдавшего их inspect.
/// </summary>
public sealed record DesktopSnapshotEntry(
    string SnapshotId,
    long Hwnd,
    int WindowLeft,
    int WindowTop,
    int WindowWidth,
    int WindowHeight,
    int ImageWidth,
    int ImageHeight,
    double DpiScaleX,
    double DpiScaleY,
    DateTimeOffset CapturedAtUtc,
    IReadOnlyDictionary<string, DesktopElementInfo> ElementsByRef);

/// <summary>
/// Потокобезопасный ограниченный LRU-кэш снапшотов UIA (BB-082). Ссылка устаревает,
/// когда id неизвестен (невыданный/вытесненный) или истёк TTL — оба случая дают
/// <see cref="DesktopControlErrorCodes.StaleRef"/> из <see cref="TryResolveElement"/>.
/// Часы инъецируются (<paramref name="utcNow"/>) для детерминированных тестов TTL.
/// </summary>
public sealed class DesktopSnapshotStore
{
    private const int DefaultMaxEntries = 16;
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(3);

    private readonly object _gate = new();
    private readonly int _maxEntries;
    private readonly TimeSpan _ttl;
    private readonly Func<DateTimeOffset> _utcNow;

    private readonly LinkedList<string> _order = new();          // head — самый свежий
    private readonly Dictionary<string, LinkedListNode<string>> _nodes = new();
    private readonly Dictionary<string, DesktopSnapshotEntry> _entries = new();
    private long _nextId;

    public DesktopSnapshotStore(
        int maxEntries = DefaultMaxEntries,
        TimeSpan? ttl = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _maxEntries = Math.Max(1, maxEntries);
        _ttl = ttl ?? DefaultTtl;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Число живых записей (под lock; для диагностики и тестов).</summary>
    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    /// <summary>
    /// Сохраняет снапшот окна и возвращает запись с выданным <see cref="DesktopSnapshotEntry.SnapshotId"/>.
    /// При превышении <paramref name="maxEntries"/> вытесняет самую старую запись (LRU).
    /// </summary>
    public DesktopSnapshotEntry Put(
        long hwnd,
        int winLeft, int winTop, int winWidth, int winHeight,
        int imgWidth, int imgHeight,
        double dpiScaleX, double dpiScaleY,
        IReadOnlyList<DesktopElementInfo> elements)
    {
        var byRef = new Dictionary<string, DesktopElementInfo>(StringComparer.Ordinal);
        if (elements is not null)
        {
            foreach (var e in elements)
                byRef[e.RefId] = e;
        }

        var entry = new DesktopSnapshotEntry(
            SnapshotId: $"snap-{Interlocked.Increment(ref _nextId)}",
            Hwnd: hwnd,
            WindowLeft: winLeft,
            WindowTop: winTop,
            WindowWidth: winWidth,
            WindowHeight: winHeight,
            ImageWidth: imgWidth,
            ImageHeight: imgHeight,
            DpiScaleX: dpiScaleX,
            DpiScaleY: dpiScaleY,
            CapturedAtUtc: _utcNow(),
            ElementsByRef: byRef);

        lock (_gate)
        {
            _entries[entry.SnapshotId] = entry;
            _nodes[entry.SnapshotId] = _order.AddFirst(entry.SnapshotId);
            while (_order.Count > _maxEntries && _order.Last is { } tail)
                RemoveLocked(tail.Value);
        }
        return entry;
    }

    /// <summary>
    /// Ищет снапшот по id. Возвращает false, если id неизвестен либо запись просрочена
    /// (тогда <paramref name="expired"/> = true и запись удаляется из кэша).
    /// </summary>
    public bool TryGet(
        string? snapshotId,
        out DesktopSnapshotEntry? entry,
        out bool expired)
    {
        entry = null;
        expired = false;
        lock (_gate)
        {
            if (string.IsNullOrEmpty(snapshotId) || !_entries.TryGetValue(snapshotId, out var found))
                return false;
            if (IsExpiredLocked(found))
            {
                RemoveLocked(snapshotId);
                expired = true;
                return false;
            }
            TouchLocked(snapshotId);
            entry = found;
            return true;
        }
    }

    /// <summary>
    /// Разрешает «snapshot_id + element_ref» в элемент снапшота. Любая устаревшая
    /// ссылка — неизвестный/просроченный snapshot_id или отсутствующий element_ref —
    /// честно возвращает <see cref="DesktopControlErrorCodes.StaleRef"/>.
    /// </summary>
    public bool TryResolveElement(
        string? snapshotId,
        string? elementRef,
        out DesktopSnapshotEntry? snapshot,
        out DesktopElementInfo? element,
        out string errorCode,
        out string errorMessage)
    {
        snapshot = null;
        element = null;
        errorCode = string.Empty;
        errorMessage = string.Empty;

        lock (_gate)
        {
            if (string.IsNullOrEmpty(snapshotId) || !_entries.TryGetValue(snapshotId, out var found))
            {
                errorCode = DesktopControlErrorCodes.StaleRef;
                errorMessage = $"Unknown snapshot '{snapshotId}'; re-run desktop inspect.";
                return false;
            }
            if (IsExpiredLocked(found))
            {
                RemoveLocked(snapshotId);
                errorCode = DesktopControlErrorCodes.StaleRef;
                errorMessage = $"Snapshot '{snapshotId}' expired; re-run desktop inspect.";
                return false;
            }
            if (string.IsNullOrEmpty(elementRef)
                || !found.ElementsByRef.TryGetValue(elementRef, out var el))
            {
                errorCode = DesktopControlErrorCodes.StaleRef;
                errorMessage = $"Element '{elementRef}' not found in snapshot '{snapshotId}'; re-run desktop inspect.";
                return false;
            }

            TouchLocked(snapshotId);
            snapshot = found;
            element = el;
            return true;
        }
    }

    /// <summary>Снимает все записи (например, при отключении тумблера контроля).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _order.Clear();
            _nodes.Clear();
            _entries.Clear();
        }
    }

    private bool IsExpiredLocked(DesktopSnapshotEntry entry)
        => _utcNow() - entry.CapturedAtUtc > _ttl;

    /// <summary>LRU-hit: поднимает запись в голову, чтобы живая ссылка не вытеснялась.</summary>
    private void TouchLocked(string snapshotId)
    {
        if (_nodes.TryGetValue(snapshotId, out var node))
        {
            _order.Remove(node);
            _order.AddFirst(node);
        }
    }

    private void RemoveLocked(string snapshotId)
    {
        _entries.Remove(snapshotId);
        if (_nodes.Remove(snapshotId, out var node))
            _order.Remove(node);
    }
}

/// <summary>
/// Санитайзер значений элементов UIA для логов и ответов модели (BB-082). Поля
/// ввода паролей/PIN/CVV/токенов никогда не должны протекать в промпт, журнал
/// действий или превью значений — маскируются как «[REDACTED]». Длинные значения
/// урезаются до 200 символов с многоточием.
/// </summary>
public static class DesktopElementSanitizer
{
    private const int MaxValuePreviewLength = 200;
    public const string Redacted = "[REDACTED]";

    private static readonly string[] SensitiveTokens =
        { "password", "парол", "pin", "cvv", "secret", "token" };

    /// <summary>
    /// true, если элемент выглядит чувствительным: UIA IsPassword либо name/automationId
    /// содержит password/парол…/pin/cvv/secret/token (case-insensitive).
    /// </summary>
    public static bool IsSensitiveControl(
        string? controlType,
        string? name,
        string? automationId,
        bool isPassword)
    {
        if (isPassword)
            return true;
        // controlType проверяем только на «password»: обычные типы вроде «Spinner»
        // содержат подстроку «pin» и дали бы ложные срабатывания.
        if (controlType?.Contains("password", StringComparison.OrdinalIgnoreCase) == true)
            return true;
        return ContainsSensitive(name) || ContainsSensitive(automationId);
    }

    /// <summary>
    /// Маскирует чувствительные значения и урезает длинные до 200 символов + «…».
    /// </summary>
    public static string? SanitizeValue(string? value, bool isSensitive)
        => isSensitive
            ? Redacted
            : value is { Length: > MaxValuePreviewLength }
                ? value[..MaxValuePreviewLength] + "…"
                : value;

    private static bool ContainsSensitive(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        foreach (var token in SensitiveTokens)
        {
            if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
