using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BrainstormBuddy.Native;

namespace BrainstormBuddy.DesktopControl;

/// <summary>
/// BB-082: полупрозрачная рамка «агент управляет» вокруг целевого окна +
/// плавающая пилюля со статусом и красной кнопкой «Стоп (Esc)».
///
/// Защита:
///   • <see cref="WindowHelper.ApplyExcludeFromCapture"/> — оверлей НИКОГДА
///     не попадает в скриншоты desktop_inspect/OBS/Zoom;
///   • WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW — показ/обновление не крадут
///     фокус у управляемого окна;
///   • WM_NCHITTEST → HTTRANSPARENT везде, кроме кнопки «Стоп» — рамка на
///     100% click-through и не мешает кликам по целевому окну.
///
/// Геометрия: UpdateTargetRect принимает ФИЗИЧЕСКИЕ экранные пиксели,
/// конвертация в DIP — через TransformToDevice текущего PresentationSource
/// (Per-Monitor DPI).
/// </summary>
public partial class DesktopControlOverlayWindow : System.Windows.Window
{
    private const int WM_NCHITTEST = 0x0084;
    private const int HTTRANSPARENT = -1;

    /// <summary>Верхняя полоса под пилюлю, DIP (Grid.Row[0]).</summary>
    private const double PillBandDip = 40.0;
    /// <summary>Отступ рамки наружу от границ целевого окна, DIP.</summary>
    private const double FramePadDip = 6.0;

    private readonly DispatcherTimer _tracker;
    private IntPtr _targetHwnd = IntPtr.Zero;
    private Action? _onStopClicked;

    // Целевой прямоугольник в физических пикселях экрана.
    private int _targetL, _targetT, _targetW, _targetH;
    // Физических px на 1 DIP на текущем мониторе.
    private double _scaleX = 1.0, _scaleY = 1.0;
    private int _reportedL, _reportedT, _reportedR, _reportedB;
    private bool _stopRectReported;

    /// <summary>Текущий экранный прямоугольник кнопки «Стоп» в физических
    /// пикселях; подписчик пробрасывает его в emergency-stop-сессию.</summary>
    public Action<int, int, int, int>? OnStopButtonRectChanged;

    public DesktopControlOverlayWindow()
    {
        InitializeComponent();
        StopButton.Click += (_, _) => _onStopClicked?.Invoke();

        _tracker = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(200),
        };
        _tracker.Tick += TrackerTick;

        SourceInitialized += OnSourceInitialized;
        DpiChanged += (_, _) => { EnsureDpiScale(); ApplyLayout(); };
        Closed += (_, _) => _tracker.Stop();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // Оверлей невидим для захвата экрана и не ворует фокус.
        WindowHelper.ApplyExcludeFromCapture(this);

        var hwnd = WindowHelper.GetHandle(this);
        if (hwnd != IntPtr.Zero)
        {
            int exStyle = WindowHelper.GetWindowLong(hwnd, WindowHelper.GWL_EXSTYLE);
            WindowHelper.SetWindowLong(hwnd, WindowHelper.GWL_EXSTYLE,
                exStyle | WindowHelper.WS_EX_NOACTIVATE | WindowHelper.WS_EX_TOOLWINDOW);
            // FRAMECHANGED, чтобы Windows перечитала extended styles.
            WindowHelper.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                0x0001 /*SWP_NOSIZE*/ | 0x0002 /*SWP_NOMOVE*/ |
                0x0004 /*SWP_NOZORDER*/ | 0x0010 /*SWP_NOACTIVATE*/ | 0x0020 /*SWP_FRAMECHANGED*/);

            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        }

        EnsureDpiScale();
        ApplyLayout();
    }

    /// <summary>Привязка к окну: показ рамки + пилюли. Потокобезопасно —
    /// вызов с фонового потока маршаллируется на Dispatcher.</summary>
    public void AttachToWindow(IntPtr targetHwnd, string windowTitle, Action onStopClicked)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => AttachToWindow(targetHwnd, windowTitle, onStopClicked));
            return;
        }

        _targetHwnd = targetHwnd;
        _onStopClicked = onStopClicked;
        WindowTitleRun.Text = string.IsNullOrWhiteSpace(windowTitle) ? "—" : windowTitle;

        if (targetHwnd != IntPtr.Zero && GetWindowRect(targetHwnd, out RECT rc))
            UpdateTargetRect(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);

        EnsureDpiScale();
        if (!IsVisible)
            Show();
        _tracker.Start();
        ReportStopButtonRect();
    }

    /// <summary>Обновить обрамляемый прямоугольник (физические экранные px).</summary>
    public void UpdateTargetRect(int physLeft, int physTop, int physWidth, int physHeight)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => UpdateTargetRect(physLeft, physTop, physWidth, physHeight));
            return;
        }

        _targetL = physLeft; _targetT = physTop;
        _targetW = physWidth; _targetH = physHeight;
        ApplyLayout();
    }

    /// <summary>Строка текущего действия агента (после двоеточия в пилюле).</summary>
    public void SetActionText(string text)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => SetActionText(text));
            return;
        }
        ActionRun.Text = string.IsNullOrEmpty(text) ? "" : $" — {text}";
    }

    /// <summary>Снять привязку и скрыть оверлей.</summary>
    public void DetachAndHide()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(DetachAndHide);
            return;
        }

        _tracker.Stop();
        _targetHwnd = IntPtr.Zero;
        _onStopClicked = null;
        _stopRectReported = false;
        Hide();
    }

    // ── Позиционирование ────────────────────────────────────────────────

    private void ApplyLayout()
    {
        if (_targetW <= 0 || _targetH <= 0 || _scaleX <= 0 || _scaleY <= 0)
            return;

        double padPhysX = FramePadDip * _scaleX;
        double padPhysY = FramePadDip * _scaleY;
        double pillBandPhys = PillBandDip * _scaleY;

        double left = _targetL - padPhysX;
        double top = _targetT - pillBandPhys - padPhysY;
        double width = _targetW + 2 * padPhysX;
        double height = _targetH + 2 * padPhysY + pillBandPhys;

        Left = left / _scaleX;
        Top = top / _scaleY;
        Width = width / _scaleX;
        Height = height / _scaleY;
    }

    private void EnsureDpiScale()
    {
        var src = PresentationSource.FromVisual(this);
        if (src?.CompositionTarget is { } ct)
        {
            var m = ct.TransformToDevice;
            if (m.M11 > 0) _scaleX = m.M11;
            if (m.M22 > 0) _scaleY = m.M22;
        }
    }

    // ── Трекинг целевого окна + отчёт прямоугольника кнопки «Стоп» ───────

    private void TrackerTick(object? sender, EventArgs e)
    {
        if (_targetHwnd != IntPtr.Zero && GetWindowRect(_targetHwnd, out RECT rc))
        {
            int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top;
            if (rc.Left != _targetL || rc.Top != _targetT || w != _targetW || h != _targetH)
                UpdateTargetRect(rc.Left, rc.Top, w, h);
        }
        ReportStopButtonRect();
    }

    private void ReportStopButtonRect()
    {
        if (!TryGetStopButtonScreenRect(out int l, out int t, out int r, out int b))
            return;
        if (_stopRectReported && l == _reportedL && t == _reportedT && r == _reportedR && b == _reportedB)
            return;
        _reportedL = l; _reportedT = t; _reportedR = r; _reportedB = b;
        _stopRectReported = true;
        try { OnStopButtonRectChanged?.Invoke(l, t, r, b); } catch { }
    }

    private bool TryGetStopButtonScreenRect(out int l, out int t, out int r, out int b)
    {
        l = t = r = b = 0;
        if (!IsLoaded || !StopButton.IsLoaded || !IsVisible)
            return false;
        try
        {
            // PointToScreen отдаёт физические пиксели (Per-Monitor V2 manifest).
            var tl = StopButton.PointToScreen(new System.Windows.Point(0, 0));
            var br = StopButton.PointToScreen(new System.Windows.Point(StopButton.ActualWidth, StopButton.ActualHeight));
            l = (int)Math.Round(tl.X); t = (int)Math.Round(tl.Y);
            r = (int)Math.Round(br.X); b = (int)Math.Round(br.Y);
            return r > l && b > t;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    // ── Click-through: HTTRANSPARENT везде, кроме кнопки «Стоп» ─────────

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_NCHITTEST && !IsOverStopButton(lParam))
        {
            handled = true;
            return new IntPtr(HTTRANSPARENT);
        }
        // Над кнопкой «Стоп» — обычная обработка (DefWndProc → HTCLIENT → WPF hit-test).
        return IntPtr.Zero;
    }

    private bool IsOverStopButton(IntPtr lParam)
    {
        // GET_X_LPARAM/GET_Y_LPARAM: координаты — signed 16-битные (мульти-монитор
        // с отрицательными координатами), в физических экранных px.
        long packed = lParam.ToInt64();
        int x = unchecked((short)(packed & 0xFFFF));
        int y = unchecked((short)((packed >> 16) & 0xFFFF));
        return TryGetStopButtonScreenRect(out int l, out int t, out int r, out int b)
               && x >= l && x < r && y >= t && y < b;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
}
