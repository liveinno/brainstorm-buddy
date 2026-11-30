namespace BrainstormBuddy.Tools.Host;

/// <summary>
/// Причина аварийной остановки сессии desktop-управления (BB-082).
/// Живёт в Core рядом с <see cref="DesktopInputInterruptEvaluator"/>,
/// чтобы тестам и хосту не нужна ссылка на WPF-проект.
/// </summary>
public enum DesktopStopReason
{
    /// <summary>Сессия жива, остановки нет.</summary>
    None = 0,
    /// <summary>Пользователь явно отменил: физический Esc или клик по кнопке «Стоп».</summary>
    UserCancelled = 1,
    /// <summary>Пользователь перехватил управление: любой другой физический ввод
    /// (клавиши, клик мимо кнопки «Стоп», колёсико, заметное движение мыши).</summary>
    UserIntervened = 2,
}

/// <summary>
/// Чистая (pure) машина состояний «физический ввод пользователя → причина стопа»
/// для глобальных LL-хуков (WH_KEYBOARD_LL/WH_MOUSE_LL) BB-082.
/// Не содержит P/Invoke: события подаются уже распарсенными, поэтому класс
/// полностью тестируем без установки реальных хуков.
///
/// Правила:
///   • инъецированное событие (LLKHF_INJECTED/LLKHF_LOWER_IL_INJECTED,
///     LLMHF_INJECTED) ИЛИ событие при <see cref="IsSelfInputActive"/> → всегда
///     <see cref="DesktopStopReason.None"/> (агент управляет сам);
///   • физический keydown VK_ESCAPE (0x1B) → UserCancelled;
///   • любой другой физический keydown → UserIntervened;
///   • физический клик L/R/M внутри прямоугольника кнопки «Стоп»
///     (экранные физические пиксели) → UserCancelled; мимо → UserIntervened;
///   • физический WM_MOUSEMOVE: дельта от базовой точки &gt; MouseMoveThresholdPx
///     (по умолчанию 24 физических px) → UserIntervened;
///   • физический колёсико/горизонтальное колёсико → UserIntervened.
/// Первый зафиксированный стоп выигрывает — состояние идемпотентно до Reset().
/// </summary>
public sealed class DesktopInputInterruptEvaluator
{
    // ── Win32-константы (значения фиксированы SDK, держим здесь, чтобы
    //    pure-класс не тянул P/Invoke-объявления) ─────────────────────────
    public const int VK_ESCAPE = 0x1B;

    public const int WM_KEYDOWN = 0x0100;
    public const int WM_SYSKEYDOWN = 0x0104;
    public const int WM_MOUSEMOVE = 0x0200;
    public const int WM_LBUTTONDOWN = 0x0201;
    public const int WM_RBUTTONDOWN = 0x0204;
    public const int WM_MBUTTONDOWN = 0x0207;
    public const int WM_MOUSEWHEEL = 0x020A;
    public const int WM_MOUSEHWHEEL = 0x020E;

    public const uint LLKHF_INJECTED = 0x00000010;
    public const uint LLKHF_LOWER_IL_INJECTED = 0x00000002;
    public const uint LLMHF_INJECTED = 0x00000001;
    public const uint LLMHF_LOWER_IL_INJECTED = 0x00000002;

    private readonly object _gate = new();
    private volatile bool _selfInputActive;

    private int _stopL, _stopT, _stopR, _stopB;
    private bool _hasStopRect;

    private long _baseX, _baseY;
    private bool _hasBaseline;

    /// <summary>Порог движения мыши в физических пикселях от базовой точки
    /// (микро-дрожание курсора под ним игнорируется).</summary>
    public int MouseMoveThresholdPx { get; set; } = 24;

    /// <summary>TRUE, пока агент сам впрыскивает ввод (SendInput/mouse_event):
    /// весь ввод в это окно времени игнорируется. Потокобезопасно.</summary>
    public bool IsSelfInputActive
    {
        get => _selfInputActive;
        set => _selfInputActive = value;
    }

    /// <summary>Причина остановки; None, пока физический ввод не зафиксирован.</summary>
    public DesktopStopReason Reason { get; private set; } = DesktopStopReason.None;

    /// <summary>Поднимается один раз при первом зафиксированном стопе.
    /// Обработчик вызывается синхронно из Evaluate* — держать коротким.</summary>
    public event Action<DesktopStopReason>? Stopped;

    /// <summary>Экранный прямоугольник кнопки «Стоп» оверлея в физических
    /// пикселях (inclusive left/top, exclusive right/bottom). Клики внутри
    /// трактуются как UserCancelled, а не как вмешательство.</summary>
    public void SetStopButtonScreenRect(int left, int top, int right, int bottom)
    {
        lock (_gate)
        {
            _stopL = left; _stopT = top; _stopR = right; _stopB = bottom;
            _hasStopRect = right > left && bottom > top;
        }
    }

    /// <summary>Клик по кнопке «Стоп» оверлея дошёл до обработчика —
    /// фиксируем явную отмену.</summary>
    public DesktopStopReason TriggerCancel() => Stop(DesktopStopReason.UserCancelled);

    /// <summary>Сброс состояния для повторного использования в новой сессии.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            Reason = DesktopStopReason.None;
            _hasBaseline = false;
            // _hasStopRect не трогаем: прямоугольник кнопки выставит оверлей заново.
        }
    }

    /// <summary>Оценка события клавиатуры. wParam — WM_KEYDOWN/WM_SYSKEYDOWN и пр.;
    /// vkCode — виртуальный код; flags — KBDLLHOOKSTRUCT.flags.</summary>
    public DesktopStopReason EvaluateKeyboard(int wParam, int vkCode, uint flags)
    {
        lock (_gate)
        {
            if (Reason != DesktopStopReason.None) return Reason;
            if (_selfInputActive) return DesktopStopReason.None;
            if ((flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0)
                return DesktopStopReason.None;
            if (wParam != WM_KEYDOWN && wParam != WM_SYSKEYDOWN)
                return DesktopStopReason.None;

            return Stop(vkCode == VK_ESCAPE
                ? DesktopStopReason.UserCancelled
                : DesktopStopReason.UserIntervened);
        }
    }

    /// <summary>Оценка события мыши. wParam — WM_*; x/y — физические экранные
    /// координаты курсора; flags — MSLLHOOKSTRUCT.flags.</summary>
    public DesktopStopReason EvaluateMouse(int wParam, int x, int y, uint flags)
    {
        lock (_gate)
        {
            if (Reason != DesktopStopReason.None) return Reason;
            if (_selfInputActive) return DesktopStopReason.None;
            if ((flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) != 0)
                return DesktopStopReason.None;

            switch (wParam)
            {
                case WM_LBUTTONDOWN:
                case WM_RBUTTONDOWN:
                case WM_MBUTTONDOWN:
                    return Stop(InsideStopRect(x, y)
                        ? DesktopStopReason.UserCancelled
                        : DesktopStopReason.UserIntervened);

                case WM_MOUSEWHEEL:
                case WM_MOUSEHWHEEL:
                    return Stop(DesktopStopReason.UserIntervened);

                case WM_MOUSEMOVE:
                    if (!_hasBaseline)
                    {
                        _baseX = x; _baseY = y; _hasBaseline = true;
                        return DesktopStopReason.None;
                    }
                    long dx = x - _baseX, dy = y - _baseY;
                    long threshold = MouseMoveThresholdPx;
                    return dx * dx + dy * dy > threshold * threshold
                        ? Stop(DesktopStopReason.UserIntervened)
                        : DesktopStopReason.None;

                default:
                    return DesktopStopReason.None;
            }
        }
    }

    private bool InsideStopRect(int x, int y)
        => _hasStopRect && x >= _stopL && x < _stopR && y >= _stopT && y < _stopB;

    private DesktopStopReason Stop(DesktopStopReason reason)
    {
        // Вызывается под _gate: первый стоп выигрывает, повторные — no-op.
        if (Reason != DesktopStopReason.None) return Reason;
        Reason = reason;
        // Ивент наружу после присвоения — поллингу по Reason/Token достаточно
        // факта установки; обработчик держим коротким (LL-хук капнут по времени).
        Stopped?.Invoke(reason);
        return reason;
    }
}
