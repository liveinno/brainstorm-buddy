using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BrainstormBuddy.Controls;

namespace BrainstormBuddy;

/// <summary>
/// Голосовое окно Omni — цветовая тема 3D-головы (FaceTheme, часть окна).
///
/// «auto»: палитра сферы подстраивается под фон ЗА окном. В pet-режиме и при
/// прозрачной подложке фон читается напрямую — 8 точек по кольцу 16 физ.
/// пикселей ВНЕ рамки окна (семплы строго снаружи: WDA_EXCLUDEFROMCAPTURE не
/// мешает GetPixel, но точки внутри рамки читали бы наши же пиксели). В
/// непрозрачном окне фон = PanelBrush темы приложения — экран не сэмплируем.
/// «dark»/«light» - ручной фикс: dark = глубокие чернила для светлого фона,
/// light = яркий неон для тёмного. «gray»/«cyan» - фиксированные монохромные
/// палитры (серебро/графит и холодный циан): цвет НЕ сэмплируется с экрана,
/// но светлый/глубокий вариант палитры непрерывно следует за фоном за окном
/// (тот же таймер сэмплинга, что и у «auto», плюс мгновенный пересчёт при
/// смене геометрии).
/// </summary>
public partial class VoiceWindow
{
    // Гистерезис авто-определения: зона 0.48..0.62 держит прошлое решение —
    // одна бликующая точка или полупрозрачный фон не дёргают палитру туда-сюда.
    private const double FaceLumLightBackdrop = 0.62; // выше — фон светлый → тёмные чернила
    private const double FaceLumDarkBackdrop = 0.48;  // ниже — фон тёмный → неон
    private const int FaceSampleRingPx = 16;          // кольцо семплов вне рамки окна, физ. px
    private const double FaceAutoPollMs = 750;        // ~1.5 Hz — фон за окном может меняться

    private string _faceTheme = "auto";
    private bool _faceAutoIsDark; // последнее авто-решение: true = чернила (светлый фон)
    private DispatcherTimer? _faceThemeTimer;
    private MenuItem? _faceThemeGrayItem; // «gray» — пункт меню создаётся программно
    private MenuItem? _faceThemeCyanItem; // «cyan» — пункт меню создаётся программно

    /// <summary>
    /// Применить тему головы: "auto" | "dark" | "light" | "gray" | "cyan" (остальное → "auto").
    /// Потокобезопасно — как и остальной публичный API окна.
    /// </summary>
    public void ApplyFaceTheme(string? mode) => MarshalToUi(() =>
    {
        var m = mode?.Trim().ToLowerInvariant();
        _faceTheme = m is "dark" or "light" or "gray" or "cyan" ? m : "auto";
        SyncFaceThemeMenu();
        Sphere.FacePalette = _faceTheme switch
        {
            "gray" => VoiceFacePalette.Gray,
            "cyan" => VoiceFacePalette.Cyan,
            _ => VoiceFacePalette.Color,
        };
        Sphere.FaceThemeBlend = _faceTheme switch
        {
            "dark" => 1.0,   // глубокие чернила — для светлого фона
            "light" => 0.0,  // яркий неон — для тёмного фона
            // auto/gray/cyan: светлый или глубокий вариант палитры по фону.
            _ => ResolveBackdropDark() ? 1.0 : 0.0,
        };
        UpdateFaceThemeTimer();
    });

    // ---- Жизненный цикл детектора фона (подписки висят на BgLayer) ----


    private void OnFaceThemeHostLoaded(object sender, RoutedEventArgs e)
    {
        LocationChanged += OnFaceThemeEnvChanged;
        SizeChanged += OnFaceThemeGeomChanged;
        IsVisibleChanged += OnFaceThemeVisibleChanged;
        // ApplyConfig мог отработать до инфляции/Loaded: тему берём из конфига —
        // своего (если ApplyConfig уже был) или живого App.Config.
        ApplyFaceTheme(_config?.FaceTheme ?? App.Current.Config.Voice.FaceTheme);
    }

    private void OnFaceThemeHostUnloaded(object sender, RoutedEventArgs e)
    {
        LocationChanged -= OnFaceThemeEnvChanged;
        SizeChanged -= OnFaceThemeGeomChanged;
        IsVisibleChanged -= OnFaceThemeVisibleChanged;
        _faceThemeTimer?.Stop();
    }

    /// <summary>Смена геометрии/видимости → мгновенный пересчёт авто-темы
    /// (без ожидания тика): окно уехало на другой фон — палитра должна поспеть.
    /// Два обёрточных обработчика — у EventHandler сендер nullable, у
    /// SizeChanged/IsVisibleChanged-делегатов нет.</summary>
    private void OnFaceThemeEnvChanged(object? sender, EventArgs e) => RefreshAutoFaceTheme();
    private void OnFaceThemeGeomChanged(object sender, EventArgs e) => RefreshAutoFaceTheme();
    private void OnFaceThemeVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => RefreshAutoFaceTheme();

    private void RefreshAutoFaceTheme()
    {
        // Монохромные палитры тоже переподбирают светлый/глубокий вариант при
        // смене фона за окном (таймер при этом остаётся выключенным).
        if (_faceTheme is not ("auto" or "gray" or "cyan")) return;
        Sphere.FaceThemeBlend = ResolveBackdropDark() ? 1.0 : 0.0;
        UpdateFaceThemeTimer();
    }

    /// <summary>Таймер сэмплинга живёт только пока окно видимо и тема читает
    /// фон (auto/gray/cyan): скрытому окну фон не нужен, а ручным «dark»/«light»
    /// опрос не нужен вовсе. «gray»/«cyan» опрашиваются так же — в pet-режиме
    /// голова летает над разными окнами и светлый/глубокий вариант палитры
    /// обязан поспевать за фоном, иначе серебро сливается с белым, а графит — с чёрным.</summary>
    private void UpdateFaceThemeTimer()
    {
        var run = (_faceTheme is "auto" or "gray" or "cyan") && IsVisible;
        if (!run)
        {
            _faceThemeTimer?.Stop();
            return;
        }
        _faceThemeTimer ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(FaceAutoPollMs),
        };
        _faceThemeTimer.Tick -= OnFaceThemeTimerTick;
        _faceThemeTimer.Tick += OnFaceThemeTimerTick;
        _faceThemeTimer.Start();
    }

    private void OnFaceThemeTimerTick(object? sender, EventArgs e)
    {
        if (_faceTheme is not ("auto" or "gray" or "cyan") || !IsVisible)
        {
            _faceThemeTimer?.Stop();
            return;
        }
        Sphere.FaceThemeBlend = ResolveBackdropDark() ? 1.0 : 0.0;
    }

    // ---- Авто-определение фона ----

    /// <summary>true = сфере нужна «чернильная» палитра (фон светлый);
    /// false = неоновая (фон тёмный/неопределённый).</summary>
    private bool ResolveBackdropDark()
    {
        // Фон ПОД головой — это не рабочий стол «в чистом виде»: голова рисуется
        // внутри окна поверх BgLayer. Итоговый пиксель = BgLayer (его альфа ×
        // Opacity окна) поверх того, что за окном. Раньше при Opacity < 0.995
        // (дефолтный Voice.WindowOpacity = 0.90!) окно считалось «прозрачным» и
        // палитру выбирал чужой яркий рабочий стол — на тёмной панели рисовалась
        // чернильная палитра и нижняя половина челюсти (d2=38 ≈ цвет панели)
        // полностью исчезала. Считаем эффективную яркость: cover·panel +
        // (1-cover)·desktop, где cover — реальная непрозрачность панели.
        var panelAlpha = 0.0;
        var panelLum = 0.0;
        if (BgLayer.Background is SolidColorBrush solid)
        {
            panelAlpha = solid.Color.A / 255.0;
            panelLum = RelativeLuminance(solid.Color);
        }
        // cover ∈ [0..1]: доля панели в итоговом фоне под головой. Pet-режим
        // (PetHitTestBrush, A=0x01) или несолидная кисть → cover ≈ 0 → стол.
        var cover = Math.Clamp(Opacity, 0.0, 1.0) * panelAlpha;

        double effective;
        if (cover >= 0.999)
        {
            // Непрозрачная панель: стол за окном не виден — сэмпл не нужен.
            effective = panelLum;
        }
        else
        {
            var deskLum = SampleBackdropLuminance();
            if (double.IsNaN(deskLum))
            {
                // Стол нечитаем (нет hwnd/край экрана): если панель доминирует —
                // считаем фон равным панели; иначе держим прошлое решение.
                if (cover >= 0.5) deskLum = panelLum;
                else return _faceAutoIsDark;
            }
            effective = cover * panelLum + (1.0 - cover) * deskLum;
        }

        if (effective > FaceLumLightBackdrop) _faceAutoIsDark = true;
        else if (effective < FaceLumDarkBackdrop) _faceAutoIsDark = false;
        // В зоне гистерезиса — держим прошлое решение.
        return _faceAutoIsDark;
    }

    private static double RelativeLuminance(Color c)
        => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    /// <summary>
    /// Средняя Rec.709-яркость 8 точек по кольцу 16 px вокруг рамки окна
    /// (середины сторон и углы, отодвинутые наружу; физ. пиксели, virtual
    /// screen). NaN — hwnd ещё нет или все точки оказались нечитаемыми
    /// (край виртуального экрана, отказ GetPixel).
    /// </summary>
    private double SampleBackdropLuminance()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var rc)) return double.NaN;

        int cx = (rc.Left + rc.Right) / 2, cy = (rc.Top + rc.Bottom) / 2, k = FaceSampleRingPx;
        Span<int> xs = stackalloc int[8] { cx, cx, rc.Left - k, rc.Right + k, rc.Left - k, rc.Left - k, rc.Right + k, rc.Right + k };
        Span<int> ys = stackalloc int[8] { rc.Top - k, rc.Bottom + k, cy, cy, rc.Top - k, rc.Bottom + k, rc.Top - k, rc.Bottom + k };

        // Virtual screen строго в физических пикселях (в тон GetWindowRect/GetPixel):
        // SystemParameters.VirtualScreen* возвращает DIP и резал бы правую/нижнюю часть на HiDPI (150%/200%).
        var vsL = GetSystemMetrics(SmXVirtualScreen);
        var vsT = GetSystemMetrics(SmYVirtualScreen);
        var vsW = GetSystemMetrics(SmCxVirtualScreen);
        var vsH = GetSystemMetrics(SmCyVirtualScreen);
        if (vsW <= 0 || vsH <= 0) return double.NaN;
        var vsR = vsL + vsW;
        var vsB = vsT + vsH;

        var hdc = GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero) return double.NaN;
        try
        {
            double sum = 0;
            var n = 0;
            for (var i = 0; i < 8; i++)
            {
                var x = Math.Clamp(xs[i], vsL, vsR - 1);
                var y = Math.Clamp(ys[i], vsT, vsB - 1);
                // Кламп на краю экрана мог вернуть точку внутрь рамки — такой
                // семпл читал бы наши пиксели: пропускаем.
                if (x > rc.Left && x < rc.Right && y > rc.Top && y < rc.Bottom) continue;
                var px = GetPixel(hdc, x, y);
                if (px == 0xFFFFFFFFu) continue; // CLR_INVALID
                sum += (0.2126 * (px & 0xFF) + 0.7152 * ((px >> 8) & 0xFF) + 0.0722 * ((px >> 16) & 0xFF)) / 255.0;
                n++;
            }
            return n > 0 ? sum / n : double.NaN;
        }
        finally { ReleaseDC(IntPtr.Zero, hdc); }
    }

    // ---- Контекстное меню BgLayer: подменю темы головы ----

    /// <summary>Перед раскрытием подменю отмечаем текущий режим.</summary>
    private void OnFaceThemeMenuOpened(object sender, RoutedEventArgs e) => SyncFaceThemeMenu();

    private void SyncFaceThemeMenu()
    {
        if (FaceThemeAutoItem == null) return; // меню ещё не инфлейтировано
        EnsureFaceThemeMenuItems();
        FaceThemeAutoItem.IsChecked = _faceTheme == "auto";
        FaceThemeDarkItem.IsChecked = _faceTheme == "dark";
        FaceThemeLightItem.IsChecked = _faceTheme == "light";
        if (_faceThemeGrayItem != null) _faceThemeGrayItem.IsChecked = _faceTheme == "gray";
        if (_faceThemeCyanItem != null) _faceThemeCyanItem.IsChecked = _faceTheme == "cyan";
    }

    /// <summary>
    /// Пунктов «gray»/«cyan» в XAML-меню нет (ресурсы — соседний слой задачи),
    /// поэтому вставляем их программно в подменю темы головы BgLayer:
    /// «gray» — после «auto», «cyan» — в конец.
    /// </summary>
    private void EnsureFaceThemeMenuItems()
    {
        var parent = FaceThemeAutoItem.Parent as MenuItem;
        if (parent == null) return;
        if (_faceThemeGrayItem == null)
        {
            _faceThemeGrayItem = new MenuItem
            {
                Header = TryFindResource("L_Voice_FaceTheme_Gray") as string ?? "Серая монохромная",
                Tag = "gray",
                IsCheckable = true,
            };
            _faceThemeGrayItem.Click += OnFaceThemeMenuClick;
            var idx = parent.Items.IndexOf(FaceThemeDarkItem);
            parent.Items.Insert(idx < 0 ? 1 : idx, _faceThemeGrayItem);
        }
        if (_faceThemeCyanItem == null)
        {
            _faceThemeCyanItem = new MenuItem
            {
                Header = TryFindResource("L_Voice_FaceTheme_Cyan") as string ?? "Холодный циан",
                Tag = "cyan",
                IsCheckable = true,
            };
            _faceThemeCyanItem.Click += OnFaceThemeMenuClick;
            parent.Items.Add(_faceThemeCyanItem);
        }
    }

    /// <summary>Клик по пункту темы: Tag → применить + сохранить в конфиг.</summary>
    private void OnFaceThemeMenuClick(object sender, RoutedEventArgs e)
    {
        ApplyFaceTheme((sender as MenuItem)?.Tag as string);
        var normalized = _faceTheme;
        if (_config != null) _config.FaceTheme = normalized;
        // Живой конфиг приложения тоже обновляем — ApplyConfig мог передать
        // другой экземпляр VoiceConfig, а сохраняется именно App.Config.
        App.Current.Config.Voice.FaceTheme = normalized;
        App.Current.SaveConfigSafe();
    }

    // ---- Win32: рамка окна и чтение пикселей экрана (физические пиксели) ----

    [StructLayout(LayoutKind.Sequential)]
    private struct FaceRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out FaceRect lpRect);

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr hdc, int x, int y);
}
