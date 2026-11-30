using System.Runtime.InteropServices;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.DesktopControl;

/// <summary>
/// Сессия аварийной остановки desktop-управления (BB-082).
///
/// Устанавливает глобальные low-level хуки WH_KEYBOARD_LL (13) и WH_MOUSE_LL (14)
/// на отдельном STA-потоке с лёгким message-pump'ом и ТОЛЬКО на время активной
/// сессии: хуки поднимаются в Start() и гарантированно снимаются в Dispose()
/// (идемпотентно, без исключений, WM_QUIT + bounded join).
///
/// События хуков прогоняются через чистый
/// <see cref="DesktopInputInterruptEvaluator"/> (Core): физический Esc или клик
/// по кнопке «Стоп» → UserCancelled; любой другой физический ввод →
/// UserIntervened; инъецированный ввод и события при SetAgentInjecting(true)
/// игнорируются.
///
/// Хук-колбэки выполняются на pump-потоке с жёстким бюджетом времени — обработчик
/// <see cref="Stopped"/> держать коротким (UI-маршаллинг делает подписчик).
/// </summary>
public sealed class DesktopControlEmergencyStopSession : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const uint WM_QUIT = 0x0012;

    /// <summary>Делегаты хуков живут в полях: GC-рут обязателен, пока хук активен,
    /// иначе CLR может собрать managed-обёртку и винда упадёт в мёртвый thunк.</summary>
    private readonly NativeMethods.HookProc _kbdProc;
    private readonly NativeMethods.HookProc _mouseProc;
    private readonly DesktopInputInterruptEvaluator _evaluator = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly ManualResetEventSlim _ready = new(false);

    private Thread? _pumpThread;
    private uint _pumpThreadId;
    private IntPtr _kbdHook = IntPtr.Zero;
    private IntPtr _mouseHook = IntPtr.Zero;
    private int _disposed; // 0/1 для Interlocked

    public DesktopControlEmergencyStopSession()
    {
        _kbdProc = KbdHookProc;
        _mouseProc = MouseHookProc;
    }

    /// <summary>Токен отмены сессии: переходит в cancelled при первом стопе
    /// и при Dispose.</summary>
    public CancellationToken Token => _cts.Token;

    /// <summary>Зафиксированная причина остановки (None — сессия жива).</summary>
    public DesktopStopReason Reason => _evaluator.Reason;

    /// <summary>Диагностика: ошибка установки хуков/странности pump-потока.</summary>
    public string? LastError { get; private set; }

    /// <summary>Поднимается один раз при первом стопе (на pump-потоке!).</summary>
    public event Action<DesktopStopReason>? Stopped;

    /// <summary>Экранный прямоугольник кнопки «Стоп» оверлея (физические px) —
    /// клик внутри него считается отменой, а не вмешательством.</summary>
    public void SetStopButtonScreenRect(int left, int top, int right, int bottom)
        => _evaluator.SetStopButtonScreenRect(left, top, right, bottom);

    /// <summary>Дополнительный барьер вокруг собственных Win32-вызовов агента:
    /// true — весь ввод игнорируется (агент сам впрыскивает).</summary>
    public void SetAgentInjecting(bool injecting)
        => _evaluator.IsSelfInputActive = injecting;

    /// <summary>Клик по кнопке «Стоп» дошёл до оверлея — явная отмена.</summary>
    public void TriggerStopButton()
        => OnStopped(_evaluator.TriggerCancel());

    /// <summary>
    /// Поднимает pump-поток и ставит оба LL-хука. Идемпотентно. НИКОГДА не
    /// вызывается из конструктора/при простое — только при активной сессии.
    /// </summary>
    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(DesktopControlEmergencyStopSession));
        lock (_cts)
        {
            if (_pumpThread != null) return;
            _pumpThread = new Thread(HookThreadMain)
            {
                IsBackground = true,
                Name = "BuddyDesktopControl.StopHook",
            };
            _pumpThread.SetApartmentState(ApartmentState.STA);
            _pumpThread.Start();
        }

        // Хуки реально стоят только когда pump-поток их установил.
        if (!_ready.Wait(TimeSpan.FromSeconds(5)) && LastError == null)
            LastError = "hook pump thread did not signal readiness within 5s";
    }

    private void HookThreadMain()
    {
        // Создаём очередь сообщений до публикации thread-id — PostThreadMessage
        // в Dispose не должен упасть на «очереди ещё нет».
        _ = NativeMethods.PeekMessage(out _, IntPtr.Zero, 0, 0, NativeMethods.PM_NOREMOVE);
        _pumpThreadId = NativeMethods.GetCurrentThreadId();

        try
        {
            IntPtr module = NativeMethods.GetModuleHandle(null);
            _kbdHook = NativeMethods.SetWindowsHookEx(WH_KEYBOARD_LL, _kbdProc, module, 0);
            _mouseHook = NativeMethods.SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
            if (_kbdHook == IntPtr.Zero || _mouseHook == IntPtr.Zero)
                LastError = $"SetWindowsHookEx failed: kbd=0x{_kbdHook.ToInt64():x} mouse=0x{_mouseHook.ToInt64():x} err={Marshal.GetLastWin32Error()}";
        }
        catch (Exception ex)
        {
            LastError = "hook install: " + ex.Message;
        }
        finally
        {
            _ready.Set();
        }

        // LL-хуки доставляются только в поток с message-queue: крутим pump,
        // пока Dispose не кинет WM_QUIT.
        while (Volatile.Read(ref _disposed) == 0 &&
               NativeMethods.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            _ = NativeMethods.TranslateMessage(ref msg);
            _ = NativeMethods.DispatchMessage(ref msg);
        }

        Unhook();
    }

    private IntPtr KbdHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var data = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                var reason = _evaluator.EvaluateKeyboard(
                    unchecked((int)wParam.ToInt64()), unchecked((int)data.vkCode), data.flags);
                if (reason != DesktopStopReason.None)
                    OnStopped(reason);
            }
            catch { /* хук-колбэк не должен бросать наружу */ }
        }
        return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var data = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                var reason = _evaluator.EvaluateMouse(
                    unchecked((int)wParam.ToInt64()), data.pt.x, data.pt.y, data.flags);
                if (reason != DesktopStopReason.None)
                    OnStopped(reason);
            }
            catch { /* хук-колбэк не должен бросать наружу */ }
        }
        return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private void OnStopped(DesktopStopReason reason)
    {
        if (reason == DesktopStopReason.None) return;
        try { _cts.Cancel(); } catch { }
        try { Stopped?.Invoke(reason); } catch { }
    }

    private void Unhook()
    {
        IntPtr kbd = Interlocked.Exchange(ref _kbdHook, IntPtr.Zero);
        if (kbd != IntPtr.Zero)
            _ = NativeMethods.UnhookWindowsHookEx(kbd);
        IntPtr mouse = Interlocked.Exchange(ref _mouseHook, IntPtr.Zero);
        if (mouse != IntPtr.Zero)
            _ = NativeMethods.UnhookWindowsHookEx(mouse);
    }

    /// <summary>
    /// Гарантированно снимает оба хука (идемпотентно, без исключений):
    /// шлёт WM_QUIT в pump-поток, ждёт join с ограниченным таймаутом,
    /// потом страховочный прямой unhook (безопасен с любого потока).
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _cts.Cancel(); } catch { }

        var thread = _pumpThread;
        uint tid = _pumpThreadId;
        if (thread != null && tid != 0)
        {
            // Очередь может ещё не существовать на раннем Dispose — до трёх попыток.
            bool joined = false;
            for (int attempt = 0; attempt < 3 && !joined; attempt++)
            {
                _ = NativeMethods.PostThreadMessage(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                joined = thread.Join(TimeSpan.FromMilliseconds(700));
            }
        }

        // Pump завершился → хуки уже сняты в HookThreadMain; если нет —
        // прямой unhook здесь гарантирует отсутствие глобальной утечки.
        Unhook();
        _ready.Dispose();
        _cts.Dispose();
    }

    private static class NativeMethods
    {
        internal delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        internal const uint PM_NOREMOVE = 0x0000;

        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT { public int x; public int y; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public UIntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
        }

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        internal static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr GetModuleHandle(string? lpModuleName);

        [DllImport("kernel32.dll")]
        internal static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        internal static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        internal static extern IntPtr DispatchMessage(ref MSG lpMsg);
    }
}
