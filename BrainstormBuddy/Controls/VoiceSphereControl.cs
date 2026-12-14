using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrainstormBuddy.Voice;
using Point = System.Windows.Point;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace BrainstormBuddy.Controls;

/// 3D-голова Omni из регулярной сферической халфтон-сетки по реальной 3D-анатомии
/// (5 051 точка головы + 532 точки миндалевидных глаз, WriteableBitmap Pbgra32 без аллокаций в кадре).
/// Поддерживает:
/// - 5 настоящих ARKit-блендшейпов: челюсть/губы, улыбка+щёки, округление губ (funnel/pucker),
///   моргание век с динамическим перекрытием глаз, брови;
/// - плавный 3D-поворот головы (вплоть до 3/4 и профиля) и взгляд за курсором мыши на экране;
/// - рассыпание на парящие 3D-атомы при наведении мыши на голову и магнитную сборку обратно;
/// - монохромные миндалевидные глаза в тон головы (как в тёмной, так и в светлой теме);
/// - режимы состояний Idle / Listening / Thinking / MainLlmWorking / Speaking / ToolActive / Reconnecting / Error;
/// - живая «старая» сфера 2.44 (Fibonacci-шар: дыхание, морфинг формы, переливы по
///   глубине, аура, адаптация к тёмному/светлому фону) в простое и на старте
///   (<see cref="UseIdleSphere"/>), с плавным рассып-сборка-морфом в голову;
/// - 3D-фигуры инструментов (<see cref="VoiceToolShapes"/>): песочные часы с текущим
///   песком, глобус со спутником, мозг с синапсами, документ со сканирующим лучом,
///   сцеплённые шестерёнки, бумажный самолётик и пульсирующее сердце — голова
///   рассыпается в вихрь и собирается в фигуру на время Thinking/ToolActive
///   (<see cref="SetActiveTool"/>, <see cref="MapToolNameToVisualKind"/>);
/// - pet-режим (свёрнутая 3D-голова ~260×260, без рассыпания во время перетаскивания).
/// </summary>
public sealed class VoiceSphereControl : Control
{
    // ---- Публичный API ----

    public static readonly DependencyProperty VisualStateProperty = DependencyProperty.Register(
        nameof(VisualState), typeof(VoiceVisualState), typeof(VoiceSphereControl),
        new FrameworkPropertyMetadata(VoiceVisualState.Idle,
            FrameworkPropertyMetadataOptions.AffectsRender, OnVisualStateChanged));

    public VoiceVisualState VisualState
    {
        get => (VoiceVisualState)GetValue(VisualStateProperty);
        set => SetValue(VisualStateProperty, value);
    }

    public static readonly DependencyProperty InputLevelProperty = DependencyProperty.Register(
        nameof(InputLevel), typeof(double), typeof(VoiceSphereControl),
        new FrameworkPropertyMetadata(0.0));

    public double InputLevel
    {
        get => (double)GetValue(InputLevelProperty);
        set => SetValue(InputLevelProperty, value);
    }

    public static readonly DependencyProperty OutputLevelProperty = DependencyProperty.Register(
        nameof(OutputLevel), typeof(double), typeof(VoiceSphereControl),
        new FrameworkPropertyMetadata(0.0));

    public double OutputLevel
    {
        get => (double)GetValue(OutputLevelProperty);
        set => SetValue(OutputLevelProperty, value);
    }

    public static readonly DependencyProperty IsDarkThemeProperty = DependencyProperty.Register(
        nameof(IsDarkTheme), typeof(bool?), typeof(VoiceSphereControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public bool? IsDarkTheme
    {
        get => (bool?)GetValue(IsDarkThemeProperty);
        set => SetValue(IsDarkThemeProperty, value);
    }

    public static readonly DependencyProperty IsPetModeProperty = DependencyProperty.Register(
        nameof(IsPetMode), typeof(bool), typeof(VoiceSphereControl),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public bool IsPetMode
    {
        get => (bool)GetValue(IsPetModeProperty);
        set => SetValue(IsPetModeProperty, value);
    }

    /// <summary>
    /// Целевой бленд палитры головы: 0 = светлая «неоновая» (для тёмного фона),
    /// 1 = тёмная «чернильная» (для светлого фона). NaN — авто-резолв из ресурсов
    /// (BgBrush) / IsDarkTheme, как раньше. Плавно лерпается в StepSimulation.
    /// </summary>
    public static readonly DependencyProperty FaceThemeBlendProperty = DependencyProperty.Register(
        nameof(FaceThemeBlend), typeof(double), typeof(VoiceSphereControl),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender, OnFaceThemeBlendChanged));

    public double FaceThemeBlend
    {
        get => (double)GetValue(FaceThemeBlendProperty);
        set => SetValue(FaceThemeBlendProperty, value);
    }

    /// <summary>
    /// Цветовая палитра головы: Color = цветной неон↔чернила, Gray = полностью
    /// серая монохромная (голова, глаза и губы в оттенках серебра/графита),
    /// Cyan = монохромный холодный циан/сталь. FaceThemeBlend по-прежнему
    /// выбирает светлый/глубокий вариант внутри палитры.
    /// </summary>
    public static readonly DependencyProperty FacePaletteProperty = DependencyProperty.Register(
        nameof(FacePalette), typeof(VoiceFacePalette), typeof(VoiceSphereControl),
        new FrameworkPropertyMetadata(VoiceFacePalette.Color,
            FrameworkPropertyMetadataOptions.AffectsRender, OnFacePaletteChanged));

    public VoiceFacePalette FacePalette
    {
        get => (VoiceFacePalette)GetValue(FacePaletteProperty);
        set => SetValue(FacePaletteProperty, value);
    }

    /// <summary>
    /// Показывать живую «старый шар» сферу в простое (<see cref="VoiceVisualState.Idle"/>)
    /// и на старте: точечный Fibonacci-шар с дыханием, морфингом формы и переливами
    /// цвета по глубине (адаптируется к тёмному и светлому фону). Выключите, чтобы
    /// в простое оставалась 3D-голова (тесты/снапшоты головы).
    /// </summary>
    public bool UseIdleSphere { get; set; } = true;

    /// <summary>
    /// Устанавливает визуал активного инструмента по имени инструмента Buddy
    /// (<c>web.search</c>, <c>browser.open</c>, <c>memory.recall</c>, <c>file.read</c>,
    /// <c>telegram.send</c>, <c>desktop.click</c> и т.д.). <see langword="null"/> или
    /// пустая строка — сброс эффекта (автовыбор по состоянию). Фигура появляется только
    /// в рабочих состояниях (<see cref="VoiceVisualState.Thinking"/>,
    /// <see cref="VoiceVisualState.ToolActive"/>, <see cref="VoiceVisualState.MainLlmWorking"/>):
    /// голова рассыпается в вихрь и собирается в 3D-фигуру инструмента.
    /// </summary>
    public void SetActiveTool(string? toolName) => SetToolVisualKind(MapToolNameToVisualKind(toolName));

    /// <summary>
    /// Явно задаёт 3D-фигуру инструмента. <see cref="VoiceToolVisualKind.None"/> возвращает
    /// автовыбор (для <see cref="VoiceVisualState.Thinking"/> — мозг).
    /// </summary>
    public void SetToolVisualKind(VoiceToolVisualKind kind)
    {
        _toolVisual = kind;
        _hasToolVisual = kind != VoiceToolVisualKind.None;
        _frameDirty = true;
        InvalidateVisual();
    }

    /// <summary>
    /// Режим частиц: <see cref="VoiceParticleMode.Classic"/> (голова+фигуры,
    /// дефолт — голова нетронута), <see cref="VoiceParticleMode.Mixed"/>
    /// (голова+фигуры+слова-фразы), <see cref="VoiceParticleMode.Symbols"/>
    /// (только фигуры и слова — голова не показывается ни на один кадр, вес
    /// слоя головы принудительно 0 уже при установке режима).
    /// Явные визуальные фразы работают в каждом режиме.
    /// </summary>
    public VoiceParticleMode ParticleMode
    {
        get => _particleMode;
        set
        {
            if (_particleMode == value) return;
            _particleMode = value;
            if (_wordIsAutomatic && value != VoiceParticleMode.Symbols) ClearParticlePhrase();
            if (value == VoiceParticleMode.Symbols)
            {
                // Никакой вспышки головы: вес обнуляется мгновенно, не через
                // экспоненциальный лерп (первый же кадр — без головы).
                _wHead = 0.0;
            }
            _frameDirty = true;
            InvalidateVisual();
        }
    }

    /// <summary>Нормализует строку конфига ("classic"/"mixed"/"symbols",
    /// регистронезависимо; неизвестное → Classic).</summary>
    public static VoiceParticleMode ParseParticleMode(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "mixed" => VoiceParticleMode.Mixed,
            "symbols" => VoiceParticleMode.Symbols,
            _ => VoiceParticleMode.Classic,
        };

    /// <summary>
    /// Показать фразу-слово слоем частиц (короткое слово или двухстрочный текст,
    /// рус./англ.; «\n» — перенос строки, длинный текст переносится по словам
    /// и обрезается «…»). Глифы растрируются в точечное облако
    /// (<see cref="VoiceTextShapes"/>) один раз — кадр работает по массивам.
    /// Явный вызов показывает фразу в любом режиме. Через заданное время
    /// возвращается обычная анимация выбранного режима.
    /// </summary>
    public bool SetParticlePhrase(string? text, double durationSeconds = 10.0, VoiceParticleStyle style = default)
    {
        var shape = VoiceTextShapes.Build(text);
        if (shape == null) return false;
        _wordShape = shape;
        _wordStyle = style;
        _wordIsAutomatic = false;
        SetWordColorSpan(shape, style.Paint);
        _wordStarted = _clock.Elapsed.TotalSeconds;
        _wordUntil = durationSeconds > 0.0
            ? _wordStarted + durationSeconds
            : double.PositiveInfinity;
        _frameDirty = true;
        InvalidateVisual();
        return true;
    }

    /// <summary>The newest explicit phrase owns the layer until its timer expires; missed speech is not replayed.</summary>
    public bool SetPlaybackParticleCaption(VoiceParticleCue? cue)
    {
        if (_particleMode != VoiceParticleMode.Symbols || cue is not { } next)
        {
            if (_wordIsAutomatic) ClearParticlePhrase();
            return false;
        }

        var now = _clock.Elapsed.TotalSeconds;
        if (!_wordIsAutomatic && _wordShape != null && now < _wordUntil) return false;
        var remaining = next.EndMs - next.PlayedMs;
        if (remaining <= 0) return false;
        if (_lastAutomaticCue == next.Sequence)
        {
            if (!_wordIsAutomatic || _wordShape is not { } currentShape) return false;
            _wordUntil = now + remaining / 1000.0;
            if (_wordStyle == next.Style) return false;

            // Same PCM cue: keep the glyphs, animation age and layer weight.
            _wordStyle = next.Style;
            SetWordColorSpan(currentShape, next.Style.Paint);
            _frameDirty = true;
            InvalidateVisual();
            return true;
        }

        var shape = VoiceTextShapes.Build(next.Text);
        _lastAutomaticCue = next.Sequence;
        if (shape == null)
        {
            if (_wordIsAutomatic) ClearParticlePhrase();
            return false;
        }
        _wordShape = shape;
        _wordStyle = next.Style;
        SetWordColorSpan(shape, next.Style.Paint);
        _wordIsAutomatic = true;
        _wordStarted = now - Math.Max(0, next.PlayedMs - next.StartMs) / 1000.0;
        // The playback poll normally clears the phrase sooner on interruption.
        // This deadline also prevents stale text when the UI timer stops.
        _wordUntil = now + remaining / 1000.0;
        _wWords = Math.Max(_wWords, 0.87);
        _frameDirty = true;
        InvalidateVisual();
        return true;
    }

    /// <summary>Убрать слой слов немедленно.</summary>
    public void ClearParticlePhrase()
    {
        _wordShape = null;
        _wordUntil = 0.0;
        _wordIsAutomatic = false;
        _wWords = 0.0;
        _frameDirty = true;
        InvalidateVisual();
    }


    /// <summary>
    /// Маппит имя инструмента Buddy (префиксы/ключевые слова из BuddyToolCatalog и
    /// VoiceToolRegistry; «_» и «.» эквивалентны) на 3D-визуал. Неизвестный инструмент —
    /// <see cref="VoiceToolVisualKind.Hourglass"/> (ожидание/прогресс).
    /// </summary>
    public static VoiceToolVisualKind MapToolNameToVisualKind(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return VoiceToolVisualKind.None;
        string t = toolName.Trim().ToLowerInvariant().Replace('_', '.');
        if (t.StartsWith("web.") || t.StartsWith("browser.") || t.StartsWith("http.")
            || t.StartsWith("mcp.") || t.Contains("fetch") || t.Contains("search")
            || t.Contains("url") || t.Contains("globe"))
            return VoiceToolVisualKind.Globe;
        if (t.StartsWith("memory.") || t.StartsWith("meeting.") || t.StartsWith("chat.")
            || t.Contains("brain") || t.Contains("recall") || t.Contains("think")
            || t.Contains("reason") || t.Contains("llm") || t.Contains("meeting"))
            return VoiceToolVisualKind.Brain;
        if (t.StartsWith("file.") || t.StartsWith("doc.") || t.StartsWith("pdf.")
            || t.StartsWith("ocr.") || t.StartsWith("screen.") || t.StartsWith("image.")
            || t.StartsWith("clipboard.") || t.Contains("transcribe") || t.Contains("document"))
            return VoiceToolVisualKind.Document;
        if (t.StartsWith("telegram.") || t.StartsWith("send.") || t.Contains("plane"))
            return VoiceToolVisualKind.PaperPlane;
        // Командный терминал до voice.*/os.*: «voice.oscommands» начинается с voice,
        // а голые «os.command»/«shell.*»/«process.*» — это консоль, не механика.
        if (t == "os.command" || t.StartsWith("shell.") || t.StartsWith("process.")
            || t.Contains("oscommands") || t.Contains("terminal")
            || t.Contains("command_prompt") || t.Contains("console"))
            return VoiceToolVisualKind.Terminal;
        if (t.StartsWith("routine.") || t.StartsWith("schedule.") || t.StartsWith("alarm.")
            || t.Contains("cron") || t.Contains("remind"))
            return VoiceToolVisualKind.Clock;
        if (t.StartsWith("vault.") || t.StartsWith("secret.") || t.StartsWith("credential")
            || t.Contains("autofill") || t.Contains("password") || t.Contains("unlock"))
            return VoiceToolVisualKind.KeyLock;
        if (t.StartsWith("scenario.") || t.StartsWith("thread.") || t.StartsWith("goal.")
            || t.Contains("set_goal") || t.Contains("target"))
            return VoiceToolVisualKind.Target;
        if (t.StartsWith("space.") || t.StartsWith("spaces.") || t.Contains("layer"))
            return VoiceToolVisualKind.Layers;
        if (t.StartsWith("voice.") || t.StartsWith("mic.") || t.StartsWith("audio.")
            || t.StartsWith("speak.") || t.StartsWith("heart") || t.Contains("capture")
            || t.Contains("karaoke") || t.Contains("unmute") || t.Contains("mute"))
            return VoiceToolVisualKind.Heart;
        if (t.StartsWith("os.") || t.StartsWith("desktop.") || t.StartsWith("window.")
            || t.StartsWith("app.") || t.StartsWith("explorer.")
            || t.StartsWith("settings.") || t.StartsWith("buddy.")
            || t.Contains("gear"))
            return VoiceToolVisualKind.Gears;
        if (t.Contains("hour") || t.Contains("timer") || t.Contains("wait")
            || t.Contains("delay") || t.Contains("sleep"))
            return VoiceToolVisualKind.Hourglass;
        return VoiceToolVisualKind.Hourglass;
    }

    // ---- Данные меша и преаллоцированные буферы (0 аллокаций в кадре) ----

    private readonly VoiceFaceMesh.FaceData _mesh;
    private readonly int _maxDots;

    private readonly float[] _px;
    private readonly float[] _py;
    private readonly float[] _pr;
    private readonly byte[] _pR;
    private readonly byte[] _pG;
    private readonly byte[] _pB;
    private readonly float[] _pAlpha;
    private readonly float[] _sortZ;
    private readonly int[] _sortIdx;
    private readonly int[] _sortLayer;

    // ---- Живая «старая» сфера (простой/старт) — статическая Fibonacci-сетка ----
    private readonly float[] _sphX;
    private readonly float[] _sphY;
    private readonly float[] _sphJit;   // индивидуальная радиальная фаза формы
    private const int SphereCount = 500;
    private double _sphRot;
    private float _sphBaseR, _sphBaseG, _sphBaseB;
    private float _sphBrightR, _sphBrightG, _sphBrightB;
    private float _sphAccR, _sphAccG, _sphAccB;
    private bool _sphPaletteDirty = true;
    private bool _sphPaletteDark = true;

    // ---- Веса визуальных слоёв: голова / сфера простоя / фигура инструмента / слова ----
    private double _wHead = 1.0, _wSphere, _wShape, _wWords;
    private VoiceParticleMode _particleMode = VoiceParticleMode.Classic;
    private VoiceToolShape? _wordShape;      // точечное облако текущей фразы (VoiceTextShapes)
    private double _wordUntil;               // абс. время автоистечения (часы _clock), 0 = нет фразы
    private double _wordStarted;
    private bool _wordIsAutomatic;
    private long _lastAutomaticCue;
    private VoiceParticleStyle _wordStyle;
    private float _wordMinX, _wordInvWidth;
    private const int NewYearDotCount = 144;

    private static readonly VoiceParticleColor DefaultWordColor = new(0xABE8FF, 0x29406F);
    private static readonly VoiceParticleColor DefaultFlowColor = new(0xEA9DFF, 0x8A276D);
    private static readonly VoiceParticleColor[] WordRainbow =
    [
        new(0xFF625E, 0xAD2025), new(0xFFAA4C, 0x9F4300), new(0xFFDF57, 0x7D5D00),
        new(0x70E877, 0x186A30), new(0x83E7FF, 0x006780), new(0x75A9FF, 0x2047A0),
        new(0xC098FF, 0x6A35A5), new(0xFF82DD, 0x9A2274),
    ];
    private static readonly VoiceParticleColor[] NewYearColors =
    [new(0xFFE078, 0x7D5D00), new(0xA1ECFF, 0x006780), new(0xFF8FB2, 0xA42A59)];
    private VoiceToolVisualKind _toolVisual = VoiceToolVisualKind.None;
    private VoiceToolVisualKind _effKind = VoiceToolVisualKind.None;
    private bool _hasToolVisual;
    private VoiceToolShape? _shape;
    private VoiceToolVisualKind _shapeKind = VoiceToolVisualKind.None;
    private bool _shapeDark = true;
    private readonly float[] _shapePal = new float[9];
    private double _shapeAngle;          // общий медленный поворот фигуры
    private double _forcedT = -1.0;      // детерминированное время для снапшотов
    private bool _forcedTSet;

    // Бленд палитры головы (0 = неоновая для тёмного фона, 1 = тёмная для светлого).
    // _fallbackBlend — последний авто-резолв из ресурсов (когда FaceThemeBlend = NaN).
    private double _faceBlend;
    private double _fallbackBlend;
    private bool _faceBlendInitialized;

    // WriteableBitmap буфер (пересоздаётся только при изменении размера контрола)
    private WriteableBitmap? _bitmap;
    private uint[] _pixels = [];
    private int _bmpW;
    private int _bmpH;
    private bool _frameDirty = true;

    // ---- Анимационное состояние ----

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _tPrev;
    private bool _renderHooked;

    // Сглаженные уровни и ARKit-веса мимики
    private double _levelIn;
    private double _levelOut;
    private double _jaw;
    private double _smile;
    private double _funnel;
    private double _brow;
    private double _blink;
    private double _nextBlinkAt = 3.1;
    private double _blinkStart = -10.0;
    private double _blinkDur = 0.16;

    // Поворот головы (плавный, до 3/4 и профиля) и взгляд за курсором
    private double _yawDeg;
    private double _pitchDeg;
    private double _rollDeg;
    private double _gazeX;
    private double _gazeY;

    // Рассыпание на атомы при наведении мыши и магнитная сборка обратно
    private double _scatter;
    private double _scatterVel;
    private double _hoverHold;
    private bool _manualSnapshot;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    public VoiceSphereControl()
    {
        _mesh = VoiceFaceMesh.Data;
        // + запас на слой сферы простоя (+4 точки ауры), слой 3D-фигуры
        // инструмента и слой слов-фраз: во время морфа слои кратковременно
        // рисуются одновременно.
        _maxDots = _mesh.HeadCount + _mesh.EyeCount + SphereCount + 4
            + VoiceToolShapes.MaxDots + VoiceTextShapes.MaxDots + NewYearDotCount;

        _px = new float[_maxDots];
        _py = new float[_maxDots];
        _pr = new float[_maxDots];
        _pR = new byte[_maxDots];
        _pG = new byte[_maxDots];
        _pB = new byte[_maxDots];
        _pAlpha = new float[_maxDots];
        _sortZ = new float[_maxDots];
        _sortIdx = new int[_maxDots];
        _sortLayer = new int[_maxDots];

        // Статическая Fibonacci-сетка сферы простоя (как в сфере 2.44): равномерное
        // покрытие шара без полюсов; _sphJit — лёгкий индивидуальный радиус для
        // живого «мохнатого» силуэта при морфинге формы.
        _sphX = new float[SphereCount];
        _sphY = new float[SphereCount];
        _sphJit = new float[SphereCount];
        for (int i = 0; i < SphereCount; i++)
        {
            double y = 1.0 - 2.0 * (i + 0.5) / SphereCount;
            double r = Math.Sqrt(Math.Max(0.0, 1.0 - y * y));
            double th = 2.39996323 * i; // золотой угол
            _sphX[i] = (float)(r * Math.Cos(th));
            _sphY[i] = (float)y;
            _sphJit[i] = (float)Math.Abs(Math.Sin(i * 12.9898) * 43758.5453 % 1.0);
        }

        IsVisibleChanged += (_, _) => UpdateRenderHook();
        Loaded += (_, _) => UpdateRenderHook();
        Unloaded += (_, _) => StopRendering();
    }

    /// <summary>Остановить цикл отрисовки при закрытии окна.</summary>
    public void StopRendering()
    {
        if (!_renderHooked) return;
        CompositionTarget.Rendering -= OnRendering;
        _renderHooked = false;
    }

    private void UpdateRenderHook()
    {
        bool need = IsVisible && IsLoaded && !_manualSnapshot;
        if (need && !_renderHooked)
        {
            _tPrev = _clock.Elapsed.TotalSeconds;
            CompositionTarget.Rendering += OnRendering;
            _renderHooked = true;
        }
        else if (!need && _renderHooked)
        {
            CompositionTarget.Rendering -= OnRendering;
            _renderHooked = false;
        }
    }

    private static void OnVisualStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (VoiceSphereControl)d;
        var ns = (VoiceVisualState)e.NewValue;
        // Уход из рабочих состояний сбрасывает явный визуал инструмента —
        // следующий Thinking снова покажет мозг до вызова SetActiveTool.
        if (ns != VoiceVisualState.Thinking && ns != VoiceVisualState.ToolActive && ns != VoiceVisualState.MainLlmWorking)
            c._hasToolVisual = false;
        // Завершение вызова сразу меняет ToolActive на Listening/Speaking.
        // Фраза должна пережить этот переход и погаснуть по своему таймеру.
        c._frameDirty = true;
    }

    private static void OnFaceThemeBlendChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (VoiceSphereControl)d;
        if (!c._renderHooked && e.NewValue is double v && !double.IsNaN(v))
        {
            c._faceBlend = Math.Clamp(v, 0.0, 1.0);
            c._faceBlendInitialized = true;
        }
        c._frameDirty = true;
    }

    private static void OnFacePaletteChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((VoiceSphereControl)d)._frameDirty = true;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!IsVisible || ActualWidth < 16 || ActualHeight < 16) return;
        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _tPrev, 0.001, 0.05);
        _tPrev = now;

        StepSimulation(now, dt);
        _frameDirty = true;
        InvalidateVisual();
    }

    private void StepSimulation(double t, double dt)
    {
        var state = VisualState;

        // 1. Плавные уровни микрофона и речи модели
        double targetIn = Math.Clamp(InputLevel, 0.0, 1.0);
        double targetOut = Math.Clamp(OutputLevel, 0.0, 1.0);
        if (state != VoiceVisualState.Speaking || targetOut < 0.025)
        {
            // Шумовой гейт: вне речи и на паузах рот остаётся закрытым — никакой
            // синтетической амплитуды, из-за неё губы «жевались» на тишине.
            targetOut = 0.0;
        }
        double inAlpha = 1.0 - Math.Exp(-dt * (targetIn > _levelIn ? 18.0 : 8.5));
        double outAlpha = 1.0 - Math.Exp(-dt * (targetOut > _levelOut ? 22.0 : 10.5));
        _levelIn += (targetIn - _levelIn) * inAlpha;
        _levelOut += (targetOut - _levelOut) * outAlpha;

        // 2. Позиция курсора на рабочем столе → взгляд + неспешный 3D-поворот головы + hover-атомы
        double targetYaw = 0.0;
        double targetPitch = 0.0;
        double targetGazeX = 0.0;
        double targetGazeY = 0.0;
        bool cursorOnHead = false;

        if (IsLoaded && PresentationSource.FromVisual(this) != null && GetCursorPos(out var pt))
        {
            try
            {
                Point local = PointFromScreen(new Point(pt.X, pt.Y));
                double w = ActualWidth;
                double h = ActualHeight;
                double cx = w * 0.5;
                double cy = h * 0.5;
                double dx = local.X - cx;
                double dy = local.Y - cy;

                // Проверка наведения непосредственно на силуэт головы (не рассыпаемся, пока юзер тащит окно мышкой)
                bool dragging = Mouse.LeftButton == MouseButtonState.Pressed;
                double headRx = Math.Min(w, h) * 0.34;
                double headRy = Math.Min(w, h) * 0.43;
                if (!dragging && headRx > 8 && headRy > 8)
                {
                    double ex = dx / headRx;
                    double ey = dy / headRy;
                    cursorOnHead = (ex * ex + ey * ey) <= 1.0;
                }

                // Мягкая нелинейная кривая слежения: близко — деликатно, далеко сбоку — поворачивается вплоть до 3/4–профиля (±42°)
                double nx = Math.Tanh(dx / 380.0);
                double ny = Math.Tanh(dy / 340.0);
                targetYaw = nx * 42.0;
                targetPitch = ny * 21.0;
                targetGazeX = Math.Clamp(nx * 1.15, -1.0, 1.0);
                targetGazeY = Math.Clamp(ny * 0.95, -0.85, 0.85);
            }
            catch
            {
                // Окно могло скрыться между кадрами
            }
        }

        // Живое дыхание + естественный микро-дрейф головы
        double breath = Math.Sin(t * 1.35);
        double swayYaw = Math.Sin(t * 0.41) * 2.2 + Math.Sin(t * 0.87) * 0.9;
        double swayPitch = Math.Sin(t * 0.57 + 0.8) * 1.3 + breath * 0.6;
        double swayRoll = Math.Sin(t * 0.33 + 1.4) * 1.6;

        if (state == VoiceVisualState.Speaking)
        {
            // Естественные речевые акценты и лёгкие кивки в такт интонации
            swayPitch += Math.Sin(t * 4.3) * _levelOut * 3.4;
            swayYaw += Math.Sin(t * 2.4 + 0.5) * _levelOut * 3.8;
            swayRoll += Math.Sin(t * 1.9) * _levelOut * 2.2;
        }
        else if (state == VoiceVisualState.Thinking || state == VoiceVisualState.ToolActive || state == VoiceVisualState.MainLlmWorking)
        {
            // Задумчивый взгляд чуть в сторону-вверх
            targetYaw += 8.0 * Math.Sin(t * 0.65);
            targetPitch -= 4.0;
            targetGazeX = Math.Clamp(targetGazeX + 0.35 * Math.Sin(t * 0.8), -1.0, 1.0);
            targetGazeY = Math.Clamp(targetGazeY - 0.25, -0.85, 0.85);
        }
        else if (state == VoiceVisualState.Listening)
        {
            // Заинтересованная микро-реакция: кивок к говорящему. Постоянный
            // наклон +3.2° убран (Image #5 «Пизанская башня»): голова в покое
            // должна стоять ровно — roll остаётся только живой синусоидой.
            swayRoll += Math.Sin(t * 1.1 + 0.6) * 1.1;
            swayPitch += 1.2 + _levelIn * 1.5;
        }

        // Критически демпфированное медленное следование (НЕ эпилепсик!):
        // глаза поворачиваются чуть быстрее головы, голова — плавно и благородно.
        double headAlpha = 1.0 - Math.Exp(-dt * 2.5);
        double gazeAlpha = 1.0 - Math.Exp(-dt * 6.2);
        _yawDeg += (Math.Clamp(targetYaw + swayYaw, -50.0, 50.0) - _yawDeg) * headAlpha;
        _pitchDeg += (Math.Clamp(targetPitch + swayPitch, -26.0, 26.0) - _pitchDeg) * headAlpha;
        _rollDeg += (Math.Clamp(swayRoll - targetYaw * 0.035, -4.5, 4.5) - _rollDeg) * headAlpha;
        _gazeX += (targetGazeX - _gazeX) * gazeAlpha;
        _gazeY += (targetGazeY - _gazeY) * gazeAlpha;

        // 3. Рассыпание на атомы при наведении мыши и упругая сборка обратно
        if (cursorOnHead)
            _hoverHold = Math.Min(0.45, _hoverHold + dt);
        else
            _hoverHold = Math.Max(0.0, _hoverHold - dt * 3.2);

        double scatterTarget = _hoverHold > 0.08 ? 1.0 : 0.0;
        // Пружинная динамика (чуть быстрее рассыпается, мягко с магнитным притяжением собирается)
        double kSpring = scatterTarget > 0.5 ? 24.0 : 32.0;
        double damping = scatterTarget > 0.5 ? 8.8 : 10.6;
        double acc = kSpring * (scatterTarget - _scatter) - damping * _scatterVel;
        _scatterVel += acc * dt;
        _scatter = Math.Clamp(_scatter + _scatterVel * dt, 0.0, 1.15);

        // 4. Естественное моргание (каждые 2.8–5.6 с + редкое двойное моргание)
        if (t >= _nextBlinkAt)
        {
            _blinkStart = t;
            _blinkDur = 0.14 + 0.05 * ((Math.Sin(t * 17.3) + 1.0) * 0.5);
            double hash = Math.Abs(Math.Sin(t * 12.9898) * 43758.5453) % 1.0;
            _nextBlinkAt = t + (hash < 0.14 ? 0.34 : 2.8 + hash * 2.8);
        }
        double bt = (t - _blinkStart) / _blinkDur;
        if (bt >= 0.0 && bt <= 1.0)
        {
            // Быстрое смыкание (0..0.38), плавное раскрытие (0.38..1.0)
            _blink = bt < 0.38
                ? Math.Sin((bt / 0.38) * (Math.PI * 0.5))
                : Math.Cos(((bt - 0.38) / 0.62) * (Math.PI * 0.5));
        }
        else
        {
            _blink = 0.0;
        }

        // 5. Живые ARKit-блендшейпы: челюсть, округление губ, улыбка+щёки, брови
        double targetJaw = 0.0;
        double targetFunnel = 0.0;
        double targetSmile = 0.08 + 0.04 * breath;
        double targetBrow = 0.04 * breath;

        if (state == VoiceVisualState.Speaking)
        {
            // 3-формантная модуляция слогов — живая артикуляция без механического «открыл-закрыл»
            double syl1 = 0.5 + 0.5 * Math.Sin(t * 12.6 + Math.Sin(t * 3.1));
            double syl2 = 0.5 + 0.5 * Math.Sin(t * 7.8 + 1.7);
            double syl3 = 0.5 + 0.5 * Math.Cos(t * 5.2 + 0.4);
            double voice = Math.Clamp(_levelOut * 1.18, 0.0, 1.0);

            targetJaw = voice * (0.14 + 0.34 * syl1 * (0.45 + 0.55 * syl2));
            targetFunnel = voice * (0.10 + 0.32 * (1.0 - syl1 * 0.6) * syl3);
            targetSmile = 0.14 + voice * (0.14 + 0.14 * syl2);
            targetBrow = 0.08 + voice * (0.22 * syl3 + 0.10 * syl1);
        }
        else if (state == VoiceVisualState.Listening)
        {
            targetSmile = 0.22 + 0.10 * _levelIn;
            targetBrow = 0.18 + 0.16 * _levelIn;
            targetJaw = 0.02;
        }
        else if (state == VoiceVisualState.Thinking || state == VoiceVisualState.ToolActive || state == VoiceVisualState.MainLlmWorking)
        {
            targetSmile = 0.06;
            targetFunnel = 0.05;
            targetBrow = 0.22 + 0.08 * Math.Sin(t * 1.7);
        }
        else if (state == VoiceVisualState.Error || state == VoiceVisualState.Reconnecting)
        {
            targetSmile = 0.0;
            targetBrow = 0.16;
        }

        double jawAlpha = 1.0 - Math.Exp(-dt * 20.0);
        double funnelAlpha = 1.0 - Math.Exp(-dt * (targetFunnel > _funnel ? 20.0 : 30.0));
        double exprAlpha = 1.0 - Math.Exp(-dt * 9.5);
        _jaw += (Math.Clamp(targetJaw, 0.0, 0.52) - _jaw) * jawAlpha;
        _funnel += (Math.Clamp(targetFunnel, 0.0, 0.48) - _funnel) * funnelAlpha;
        _smile += (Math.Clamp(targetSmile, 0.0, 0.45) - _smile) * exprAlpha;
        _brow += (Math.Clamp(targetBrow, -0.05, 0.40) - _brow) * exprAlpha;

        // 6. Бленд палитры головы (неоновая ↔ тёмная): NaN → авто-резолв ресурсов.
        double blendTarget = FaceThemeBlend;
        if (double.IsNaN(blendTarget)) blendTarget = _fallbackBlend;
        double blendAlpha = 1.0 - Math.Exp(-dt * 6.0);
        _faceBlend += (Math.Clamp(blendTarget, 0.0, 1.0) - _faceBlend) * blendAlpha;

        // 7. Веса визуальных слоёв: голова / сфера простоя / фигура инструмента.
        //    Рассып-сборка морф: входящий слой «задержан» (extra-w), поэтому
        //    частицы старого слоя разлетаются в вихрь, а новые собираются из него.
        bool workState = state == VoiceVisualState.Thinking
            || state == VoiceVisualState.ToolActive
            || state == VoiceVisualState.MainLlmWorking;
        var desired = workState
            ? (_hasToolVisual ? _toolVisual
                : (state == VoiceVisualState.ToolActive ? VoiceToolVisualKind.Hourglass : VoiceToolVisualKind.Brain))
            : VoiceToolVisualKind.None;
        if (desired != _effKind && _wShape < 0.10)
            _effKind = desired;
        // Пока desired != _effKind слой растворяется (wShape→0) и только потом
        // подменяется облаком — так фигура↔фигура и фигура→голова идут через
        // честное рассыпание, а не мгновенную замену.
        double wShapeTarget = (desired == VoiceToolVisualKind.None || desired != _effKind) ? 0.0 : 1.0;
        bool showIdleShape = _particleMode == VoiceParticleMode.Symbols || (state == VoiceVisualState.Idle && !IsPetMode);
        double wSphereTarget = UseIdleSphere && !workState && showIdleShape ? 1.0 : 0.0;
        if (_wordIsAutomatic && t >= _wordUntil)
        {
            _wordShape = null;
            _wordIsAutomatic = false;
            _wWords = 0.0;
        }
        bool wordsActive = _wordShape != null && t < _wordUntil;
        if (_wordShape != null && !wordsActive && _wWords < 0.04)
            _wordShape = null; // догорела — облако освобождено
        double wWordsTarget = wordsActive ? 1.0 : 0.0;
        if (wordsActive) { wShapeTarget = 0; wSphereTarget = 0; }
        double wHeadTarget = _particleMode == VoiceParticleMode.Symbols
            ? 0.0
            : (wShapeTarget <= 0.0 && wSphereTarget <= 0.0 && wWordsTarget <= 0.0 ? 1.0 : 0.0);
        double wAlpha = 1.0 - Math.Exp(-dt * 3.4);
        _wHead += (wHeadTarget - _wHead) * wAlpha;
        _wSphere += (wSphereTarget - _wSphere) * wAlpha;
        _wShape += (wShapeTarget - _wShape) * wAlpha;
        _wWords += (wWordsTarget - _wWords) * wAlpha;
        _shapeAngle += dt * (VoiceToolShapes.SpinSpeed(_effKind) + 0.5 * (1.0 - _wShape)); // разгон при сборке → круиз
        _sphRot += dt * 0.45;
    }

    // ---- Оффскрин-рендер для автоматической визуальной приёмки ----

    internal void RenderSnapshotForTest(
        double yawDeg, double pitchDeg, double rollDeg,
        double jaw, double smile, double brow, double blink,
        double gazeX, double gazeY, double scatter,
        VoiceVisualState state, bool darkTheme)
    {
        _manualSnapshot = true;
        StopRendering();
        VisualState = state;
        IsDarkTheme = darkTheme;
        _yawDeg = yawDeg;
        _pitchDeg = pitchDeg;
        _rollDeg = rollDeg;
        _jaw = jaw;
        _smile = smile;
        _funnel = state == VoiceVisualState.Speaking ? Math.Min(0.32, jaw * 0.7) : 0.0;
        _brow = brow;
        _blink = blink;
        _gazeX = gazeX;
        _gazeY = gazeY;
        _scatter = scatter;
        _levelOut = state == VoiceVisualState.Speaking ? 0.72 : 0.0;
        _levelIn = state == VoiceVisualState.Listening ? 0.65 : 0.0;
        // Чистый снапшот головы: слои сферы простоя и фигур инструментов отключены.
        _wHead = 1.0; _wSphere = 0.0; _wShape = 0.0;
        _effKind = VoiceToolVisualKind.None; _hasToolVisual = false; _toolVisual = VoiceToolVisualKind.None;
        _forcedTSet = false; // голова идёт по живым часам, как до появления снапшотов фигур
        _frameDirty = true;
        InvalidateVisual();
    }

    /// <summary>
    /// Детерминированный снапшот живой сферы простоя (для оффскрин-приёмки):
    /// слои головы и фигур выключены, время заморожено на <paramref name="phase"/>.
    /// </summary>
    internal void RenderIdleSphereSnapshotForTest(double phase, bool darkBackdrop)
    {
        _manualSnapshot = true;
        StopRendering();
        VisualState = VoiceVisualState.Idle;
        IsDarkTheme = darkBackdrop;
        _forcedTSet = true;
        _forcedT = phase;
        _wHead = 0.0; _wSphere = 1.0; _wShape = 0.0;
        _effKind = VoiceToolVisualKind.None; _hasToolVisual = false; _toolVisual = VoiceToolVisualKind.None;
        _sphRot = phase * 0.45;
        _frameDirty = true;
        InvalidateVisual();
    }

    /// <summary>
    /// Детерминированный снапшот 3D-фигуры инструмента (для оффскрин-приёмки):
    /// голова и сфера выключены, слой фигуры собран полностью.
    /// </summary>
    internal void RenderToolEffectSnapshotForTest(
        VoiceToolVisualKind kind, double phase, bool darkBackdrop, VoiceFacePalette palette)
    {
        _manualSnapshot = true;
        StopRendering();
        VisualState = VoiceVisualState.ToolActive; // до _hasToolVisual — иначе сбросит флаг
        IsDarkTheme = darkBackdrop;
        FacePalette = palette;
        _forcedTSet = true;
        _forcedT = phase;
        _shapeAngle = phase * 0.34;
        _wHead = 0.0; _wSphere = 0.0; _wShape = 1.0;
        _hasToolVisual = true; _toolVisual = kind;
        _effKind = kind;
        _shape = null; _shapeKind = VoiceToolVisualKind.None; // пересобрать под kind/тему
        _frameDirty = true;
        InvalidateVisual();
    }

    // ---- Рендер через WriteableBitmap (субпиксельный халфтон, 0 аллокаций в кадре) ----

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 16 || h < 16) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        int pw = Math.Clamp((int)Math.Round(w * dpi.DpiScaleX), 32, 1024);
        int ph = Math.Clamp((int)Math.Round(h * dpi.DpiScaleY), 32, 1024);

        EnsureBitmap(pw, ph, dpi.PixelsPerInchX, dpi.PixelsPerInchY);
        if (_frameDirty)
        {
            RenderToPixelBuffer(pw, ph);
            _bitmap!.WritePixels(new Int32Rect(0, 0, pw, ph), _pixels, pw * 4, 0);
            _frameDirty = false;
        }

        dc.DrawImage(_bitmap, new Rect(0, 0, w, h));
    }

    private void EnsureBitmap(int pw, int ph, double dpiX, double dpiY)
    {
        if (_bitmap != null && _bmpW == pw && _bmpH == ph) return;
        _bmpW = pw;
        _bmpH = ph;
        _pixels = new uint[pw * ph];
        _bitmap = new WriteableBitmap(pw, ph, dpiX, dpiY, PixelFormats.Pbgra32, null);
        _frameDirty = true;
    }

    private bool ResolveIsDarkTheme()
    {
        if (IsDarkTheme.HasValue) return IsDarkTheme.Value;
        if (TryFindResource("BgBrush") is SolidColorBrush scb)
        {
            var c = scb.Color;
            double lum = 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
            return lum < 128.0;
        }
        return true;
    }

    private void RenderToPixelBuffer(int W, int H)
    {
        Array.Clear(_pixels, 0, _pixels.Length);

        bool dark = ResolveIsDarkTheme();
        _fallbackBlend = dark ? 0.0 : 1.0;
        if (!_faceBlendInitialized || !_renderHooked)
        {
            double target = double.IsNaN(FaceThemeBlend) ? _fallbackBlend : Math.Clamp(FaceThemeBlend, 0.0, 1.0);
            _faceBlend = target;
            _faceBlendInitialized = true;
        }
        float fb = (float)Math.Clamp(_faceBlend, 0.0, 1.0);
        var state = VisualState;
        float t = _forcedTSet ? (float)_forcedT : (float)_clock.Elapsed.TotalSeconds;

        // Веса слоёв (в ручном снапшоте берутся как есть — StepSimulation не крутится)
        float headW = (float)Math.Clamp(_wHead, 0.0, 1.0);
        float sphW = (float)Math.Clamp(_wSphere, 0.0, 1.0);

        // Базовая палитра точек головы — три стопа вертикального градиента по
        // view-space Y (меш +Y вниз: стоп 0 = макушка, стоп 2 = подбородок/шея)
        // в двух вариантах: светлом (fb→0) и глубоком (fb→1) плюс тона
        // губ/радужки/зрачка. FacePalette выбирает семейство:
        // Color — неон cyan→violet→magenta / midnight-indigo→plum (как всегда);
        // Gray — чистый монохром серебро↔графит (все каналы равны!);
        // Cyan — холодный монохром циан/сталь.
        float n0r, n0g, n0b, n1r, n1g, n1b, n2r, n2g, n2b;
        float d0r, d0g, d0b, d1r, d1g, d1b, d2r, d2g, d2b;
        float lpBr, lpBg, lpBb, lpDr, lpDg, lpDb;   // губы: светлый / глубокий вариант
        float irBr, irBg, irBb, irDr, irDg, irDb;   // радужка: тёмный фон / светлый фон
        float spR, spG, spB;                        // блик зрачка (fb→0)
        float sp2R, sp2G, sp2B;                     // блик зрачка (fb→1, тон темы)
        float ppR, ppG, ppB;                        // зрачок в глубокой теме
        var palette = FacePalette;
        switch (palette)
        {
            case VoiceFacePalette.Gray:
                // Полностью серая голова: серебро на тёмном фоне (fb→0),
                // графит на светлом (fb→1). Ни одного цветного канала.
                n0r = n0g = n0b = 118f; n1r = n1g = n1b = 198f; n2r = n2g = n2b = 238f;
                d0r = d0g = d0b = 158f; d1r = d1g = d1b =  94f; d2r = d2g = d2b =  38f;
                lpBr = lpBg = lpBb = 168f; lpDr = lpDg = lpDb = 16f;
                irBr = irBg = irBb = 152f; irDr = irDg = irDb = 44f;
                spR = spG = spB = 252f; sp2R = sp2G = sp2B = 255f;
                ppR = ppG = ppB = 8f;
                break;
            case VoiceFacePalette.Cyan:
                // Монохромный холодный циан/сталь: R тусклый, G/B доминируют.
                n0r = 12f; n0g = 94f;  n0b = 128f;
                n1r = 26f; n1g = 152f; n1b = 196f;
                n2r = 66f; n2g = 206f; n2b = 244f;
                d0r = 16f; d0g = 78f;  d0b = 104f;
                d1r = 9f;  d1g = 42f;  d1b = 62f;
                d2r = 4f;  d2g = 20f;  d2b = 31f;
                lpBr = 40f; lpBg = 168f; lpBb = 208f; lpDr = 5f; lpDg = 26f; lpDb = 40f;
                irBr = 18f; irBg = 108f; irBb = 148f; irDr = 8f; irDg = 68f; irDb = 96f;
                spR = 230f; spG = 252f; spB = 255f;
                sp2R = 160f; sp2G = 200f; sp2B = 215f;
                ppR = 4f;   ppG = 14f;   ppB = 20f;
                break;
            default: // Color
                n0r = 56f;  n0g = 198f; n0b = 255f;   // cyan (макушка)
                n1r = 168f; n1g = 108f; n1b = 255f;   // violet (середина)
                n2r = 255f; n2g = 96f;  n2b = 190f;   // magenta (подбородок/шея)
                d0r = 22f;  d0g = 26f;  d0b = 96f;    // midnight-indigo
                d1r = 54f;  d1g = 20f;  d1b = 112f;   // dark-violet
                d2r = 128f; d2g = 22f;  d2b = 86f;    // plum/crimson
                lpBr = 255f; lpBg = 120f; lpBb = 190f; lpDr = 150f; lpDg = 30f; lpDb = 96f;
                irBr = 48f;  irBg = 56f;  irBb = n1b;  irDr = 132f; irDg = 60f; irDb = d1b;
                spR = 248f;  spG = 250f;  spB = 255f;
                sp2R = 255f; sp2G = 224f; sp2B = 160f;
                ppR = 14f;   ppG = 18f;   ppB = 26f;
                break;
        }

        // Акцент состояний: неоновый и чернильный варианты лерпятся по fb.
        // В монохромных палитрах (gray/cyan) акцент отображается на яркость и
        // тон палитры — цветной вспышки над серой головой не будет.
        float accR, accG, accB;
        switch (state)
        {
            case VoiceVisualState.Listening:
                accR = 112f + (10f - 112f) * fb; accG = 236f + (140f - 236f) * fb; accB = 178f + (60f - 178f) * fb;
                break;
            case VoiceVisualState.Thinking:
            case VoiceVisualState.ToolActive:
                accR = 250f + (160f - 250f) * fb; accG = 196f + (96f - 196f) * fb; accB = 96f + (20f - 96f) * fb;
                break;
            case VoiceVisualState.MainLlmWorking:
            case VoiceVisualState.Speaking:
                accR = 132f + (42f - 132f) * fb; accG = 168f + (62f - 168f) * fb; accB = 255f + (196f - 255f) * fb;
                break;
            case VoiceVisualState.Reconnecting:
                accR = 250f + (168f - 250f) * fb; accG = 186f + (110f - 186f) * fb; accB = 92f + (24f - 92f) * fb;
                break;
            case VoiceVisualState.Error:
                accR = 255f + (178f - 255f) * fb; accG = 112f + (36f - 112f) * fb; accB = 120f + (56f - 120f) * fb;
                break;
            default:
                accR = 156f + (46f - 156f) * fb; accG = 184f + (58f - 184f) * fb; accB = 255f + (168f - 255f) * fb;
                break;
        }
        if (palette == VoiceFacePalette.Gray)
        {
            float accLum = 0.2126f * accR + 0.7152f * accG + 0.0722f * accB;
            accR = accG = accB = accLum;
        }
        else if (palette == VoiceFacePalette.Cyan)
        {
            float accLum = 0.2126f * accR + 0.7152f * accG + 0.0722f * accB;
            accR = accLum * 0.20f; accG = accLum * 0.74f; accB = accLum;
        }

        // Опорный «средний» цвет градиента — для радужки/склеры в тоне головы.
        float eyeBaseR = n1r + (d1r - n1r) * fb;
        float eyeBaseG = n1g + (d1g - n1g) * fb;
        float eyeBaseB = n1b + (d1b - n1b) * fb;
        // Тон губ (lpBr..lpDb лерпится ниже) и кольцо радужки — по fb с палитрой.
        float irR = irBr + (irDr - irBr) * fb;
        float irG = irBg + (irDg - irBg) * fb;
        float irB = irBb + (irDb - irBb) * fb;
        // Блик зрачка: светлый (fb→0) ↔ глубокий (fb→1) тон палитры.
        float specR = spR + (sp2R - spR) * fb;
        float specG = spG + (sp2G - spG) * fb;
        float specB = spB + (sp2B - spB) * fb;

        // Матрица поворота головы (yaw → pitch → roll)
        float yaw = (float)(_yawDeg * (Math.PI / 180.0));
        float pitch = (float)(_pitchDeg * (Math.PI / 180.0));
        float roll = (float)(_rollDeg * (Math.PI / 180.0));

        float cy = MathF.Cos(yaw), sy = MathF.Sin(yaw);
        float cp = MathF.Cos(pitch), sp = MathF.Sin(pitch);
        float cr = MathF.Cos(roll), sr = MathF.Sin(roll);

        // Композитная 3×3 матрица R = Rz(roll) * Rx(pitch) * Ry(yaw)
        // Применяем к вектору (x, y, z):
        //   v1 = (cy*x + sy*z,  y,  -sy*x + cy*z)
        //   v2 = (v1.x,  cp*v1.y - sp*v1.z,  sp*v1.y + cp*v1.z)
        //   v3 = (cr*v2.x - sr*v2.y,  sr*v2.x + cr*v2.y,  v2.z)
        float m00 = cr * cy + sr * sp * sy;
        float m01 = -sr * cp;
        float m02 = cr * sy - sr * sp * cy;
        float m10 = sr * cy - cr * sp * sy;
        float m11 = cr * cp;
        float m12 = sr * sy + cr * sp * cy;
        float m20 = -cp * sy;
        float m21 = sp;
        float m22 = cp * cy;

        // Студийный свет: мягкий ключевой свет спереди-сверху-слева + заполняющий + контурный rim
        const float k1x = -0.24f, k1y = -0.34f, k1z = 0.91f;
        const float k2x = 0.56f, k2y = 0.14f, k2z = 0.81f;

        float fJaw = (float)_jaw;
        float fSmile = (float)_smile;
        float fFunnel = (float)_funnel;
        float fBlink = (float)_blink;
        float fBrow = (float)_brow;
        float fScatter = (float)Math.Clamp(_scatter, 0.0, 1.15);
        float scatterEase = fScatter * fScatter * (3f - 2f * Math.Min(1f, fScatter));
        float levelIn = (float)_levelIn;
        float levelOut = (float)_levelOut;

        // Геометрия проекции: вся голова с ушами и макушкой комфортно вписана в контрол
        float minDim = MathF.Min(W, H);
        float camDist = 3.9f;
        float focal = minDim * 0.44f * camDist;
        float centerX = W * 0.5f;
        float centerY = H * 0.50f;
        float fit = minDim / 320f;

        // Волна сканирования для Thinking / ToolActive / MainLlmWorking
        bool hasScanWave = state == VoiceVisualState.Thinking
            || state == VoiceVisualState.ToolActive
            || state == VoiceVisualState.MainLlmWorking;
        float scanY = -0.95f + 1.90f * ((t * 0.65f) % 1.0f);
        bool isErr = state == VoiceVisualState.Error || state == VoiceVisualState.Reconnecting;

        var m = _mesh;
        int nHead = m.HeadCount;
        int visCount = 0;
        // ---- 1. Точки головы (5 051 халфтон-точка + 5 реальных ARKit-блендшейпов) ----
        if (headW > 0.005f)
        for (int i = 0; i < nHead; i++)
        {
            float x = m.Px[i] + fJaw * m.Jx[i] + fSmile * m.Sx[i] + fFunnel * m.Fx[i] + fBlink * m.Blx[i] + fBrow * m.Brx[i];
            float y = m.Py[i] + fJaw * m.Jy[i] + fSmile * m.Sy[i] + fFunnel * m.Fy[i] + fBlink * m.Bly[i] + fBrow * m.Bry[i];
            float z = m.Pz[i] + fJaw * m.Jz[i] + fSmile * m.Sz[i] + fFunnel * m.Fz[i] + fBlink * m.Blz[i] + fBrow * m.Brz[i];

            float nx = m.Nx[i], ny = m.Ny[i], nz = m.Nz[i];

            // Рассыпание на парящие 3D-атомы: при наведении мыши (scatterEase) ИЛИ
            // при морфе головы в сферу/фигуру (dispI = 1 - сборка слоя по точке).
            float atomTint = 0f;
            float stag = MathF.Abs(MathF.Sin(i * 12.9898f) * 43758.5453f) % 1f;
            float eAsm = Math.Clamp(headW * 1.35f - stag * 0.35f, 0f, 1f);
            float dispI = Math.Max(scatterEase, 1f - eAsm);
            if (dispI > 0.001f)
            {
                float ph = m.AtomPhase[i];
                float orbit = t * 2.2f + ph;
                float swirl = 0.09f * dispI;
                x += m.Ax[i] * dispI + MathF.Cos(orbit) * swirl;
                y += m.Ay[i] * dispI + MathF.Sin(orbit * 1.15f) * swirl;
                z += m.Az[i] * dispI + MathF.Sin(orbit * 0.85f) * swirl;
                atomTint = dispI * (0.28f + 0.30f * (0.5f + 0.5f * MathF.Sin(orbit * 1.7f)));

                // Вихрь морфа: при распаде головы атомы закручивает спиралью
                // в плоскости экрана — рассыпание превращается в сборку новой фигуры.
                float dm = 1f - eAsm;
                if (dm > 0.02f)
                {
                    float vang = dm * (2.1f + stag * 1.9f) + ph * 0.35f;
                    float ca = MathF.Cos(vang), sa = MathF.Sin(vang);
                    float vx = x * ca - y * sa;
                    float vy = x * sa + y * ca;
                    float vr = 1f + 0.62f * dm;
                    x = vx * vr; y = vy * vr;
                }
            }

            // 3D-поворот точки и нормали
            float xr = m00 * x + m01 * y + m02 * z;
            float yr = m10 * x + m11 * y + m12 * z;
            float zr = m20 * x + m21 * y + m22 * z;

            float nxr = m00 * nx + m01 * ny + m02 * nz;
            float nyr = m10 * nx + m11 * ny + m12 * nz;
            float nzr = m20 * nx + m21 * ny + m22 * nz;

            // Backface culling (во время рассыпания атомы видны со всех сторон!)
            if (dispI < 0.25f && nzr < -0.10f) continue;

            float denom = camDist - zr;
            if (denom < 0.5f) continue;
            float invD = 1f / denom;
            float sxPx = centerX + xr * focal * invD;
            float syPx = centerY + yr * focal * invD;
            if (sxPx < -8 || sxPx > W + 8 || syPx < -8 || syPx > H + 8) continue;

            // Студийное освещение + AO + мягкое затухание к самому краю затылка и низу шеи
            float l1 = MathF.Max(0f, nxr * k1x + nyr * k1y + nzr * k1z);
            float l2 = MathF.Max(0f, nxr * k2x + nyr * k2y + nzr * k2z);
            float rim = MathF.Pow(1f - Math.Clamp(nzr, 0f, 1f), 2.1f);
            float lum = (0.76f * MathF.Pow(l1, 1.15f) + 0.16f * l2 + 0.14f * rim) * m.Ao[i];

            // Фейды силуэта — строго по ИСХОДНОМУ (rest) положению вершины, а не
            // по анимированному x/y/z: иначе нижняя губа и подбородок при
            // открытом рте (jawOpen опускает их в зону y>0.76) проваливались в
            // neckFade → нижняя часть головы гасла прямо во время речи, а
            // атомы рассыпания теряли затухание «на лету».
            float backFade = Math.Clamp((m.Pz[i] + 0.94f) / 0.24f, 0f, 1f);
            float neckFade = Math.Clamp((0.88f - m.Py[i]) / 0.12f, 0f, 1f);
            float frontVis = dispI > 0.25f ? 1f : Math.Clamp((nzr + 0.10f) / 0.24f, 0f, 1f);
            float visFade = backFade * neckFade * frontVis;

            float sh = Math.Clamp(lum * visFade, 0f, 1f);

            // Тонкий акцент состояний
            float tint = atomTint;
            if (hasScanWave)
            {
                float dW = (y - scanY) / 0.22f;
                float wave = MathF.Exp(-dW * dW);
                sh = Math.Clamp(sh + 0.20f * wave * visFade, 0f, 1f);
                tint = MathF.Max(tint, 0.65f * wave);
            }
            else if (state == VoiceVisualState.Listening && levelIn > 0.03f)
            {
                float pulse = 0.5f + 0.5f * MathF.Sin(y * 4.5f - t * 6.5f);
                tint = MathF.Max(tint, levelIn * 0.42f * pulse);
                sh = Math.Clamp(sh + levelIn * 0.08f * pulse, 0f, 1f);
            }
            else if (state == VoiceVisualState.Speaking && levelOut > 0.03f)
            {
                tint = MathF.Max(tint, levelOut * 0.20f);
            }
            else if (isErr)
            {
                tint = 0.65f;
            }

            // Халфтон-сигнал: неоновая (fb→0) и чернильная (fb→1) кривые лерпятся.
            float ink = Math.Clamp((0.20f + 0.82f * sh) * visFade, 0f, 1f);
            float aNeon = Math.Clamp(0.20f + 0.80f * MathF.Pow(sh, 0.65f), 0f, 1f);
            float aInk  = Math.Clamp(0.32f + 0.66f * MathF.Pow(ink, 0.68f), 0f, 0.98f);
            float rNeon = (0.28f + 1.48f * MathF.Pow(sh, 0.82f)) * fit * (camDist * invD);
            float rInk  = (0.36f + 1.40f * MathF.Pow(ink, 0.85f)) * fit * (camDist * invD);
            float rDot  = rNeon + (rInk  - rNeon) * fb;
            float alpha = aNeon + (aInk - aNeon) * fb;
            alpha *= Math.Clamp(headW * 1.55f, 0f, 1f); // слой гаснет при морфе
            if (alpha < 0.02f && dispI < 0.05f) continue;

            if (dispI > 0.01f)
                rDot *= 1f - 0.14f * dispI;

            // Вертикальный градиент по VIEW-SPACE Y: mesh +Y направлен ВНИЗ
            // (подбородок yr≈+0.5, макушка yr≈-0.9) → gu 0 = макушка, gu 1 = низ/шея.
            float gu = Math.Clamp((yr + 1.05f) / 2.05f, 0f, 1f);
            float w2 = gu > 0.5f ? (gu - 0.5f) / 0.5f : 0f;
            float w0 = gu < 0.5f ? 1f - gu / 0.5f : 0f;
            float w1 = 1f - w0 - w2;
            float baseR = (n0r * w0 + n1r * w1 + n2r * w2) + ((d0r * w0 + d1r * w1 + d2r * w2) - (n0r * w0 + n1r * w1 + n2r * w2)) * fb;
            float baseG = (n0g * w0 + n1g * w1 + n2g * w2) + ((d0g * w0 + d1g * w1 + d2g * w2) - (n0g * w0 + n1g * w1 + n2g * w2)) * fb;
            float baseB = (n0b * w0 + n1b * w1 + n2b * w2) + ((d0b * w0 + d1b * w1 + d2b * w2) - (n0b * w0 + n1b * w1 + n2b * w2)) * fb;
            // Оттенение объёма: затемняем цвет точки вместо плоской заливки.
            float cMod = 0.50f + 0.50f * sh;
            baseR *= cMod; baseG *= cMod; baseB *= cMod;

            // Губы: узелки с сильным Funnel-морфом на фронте рта → тон lp* палитры
            // (роза→слива в Color; в Gray/Cyan — монохромный тон темы), чётко
            // читаемый на белом фоне (никакого бледного неона).
            float fmag = MathF.Sqrt(m.Fx[i] * m.Fx[i] + m.Fy[i] * m.Fy[i] + m.Fz[i] * m.Fz[i]);
            float lipW = (fmag > 0.028f && m.Py[i] > 0.30f && m.Py[i] < 0.72f && nzr > 0.06f)
                ? Math.Clamp((fmag - 0.028f) / 0.024f, 0f, 1f) * 0.82f : 0f;
            float crF = baseR + (accR - baseR) * tint;
            float cgF = baseG + (accG - baseG) * tint;
            float cbF = baseB + (accB - baseB) * tint;
            float lpR = lpBr + (lpDr - lpBr) * fb;
            float lpG = lpBg + (lpDg - lpBg) * fb;
            float lpB = lpBb + (lpDb - lpBb) * fb;
            crF += (lpR - crF) * lipW; cgF += (lpG - cgF) * lipW; cbF += (lpB - cbF) * lipW;

            _px[visCount] = sxPx;
            _py[visCount] = syPx;
            _pr[visCount] = Math.Clamp(rDot, 0.35f, 3.6f * fit);
            _pR[visCount] = (byte)Math.Clamp((int)(crF + 0.5f), 0, 255);
            _pG[visCount] = (byte)Math.Clamp((int)(cgF + 0.5f), 0, 255);
            _pB[visCount] = (byte)Math.Clamp((int)(cbF + 0.5f), 0, 255);
            _pAlpha[visCount] = alpha;
            _sortZ[visCount] = zr;
            _sortIdx[visCount] = visCount;
            _sortLayer[visCount] = 0;
            visCount++;
        }

        // ---- 2. Миндалевидные монохромные глаза в тон головы (со слежением за курсором и морганием!) ----
        if (fBlink < 0.92f && headW > 0.005f)
        {
            float gx = (float)_gazeX * 0.25f;
            float gy = (float)_gazeY * 0.16f;
            float gLen = MathF.Sqrt(gx * gx + gy * gy + 1f);
            float gdx = gx / gLen, gdy = gy / gLen, gdz = 1f / gLen;

            // Позиция блика на роговице (следует за взглядом)
            float hlx = gdx - 0.22f, hly = gdy - 0.26f, hlz = gdz + 0.10f;
            float hlLen = MathF.Sqrt(hlx * hlx + hly * hly + hlz * hlz);
            hlx /= hlLen; hly /= hlLen; hlz /= hlLen;

            int nEye = m.EyeCount;
            for (int i = 0; i < nEye; i++)
            {
                // Динамическое смыкание век при моргании: верхнее веко опускается сверху вниз!
                if (m.ElidT[i] < fBlink * 1.06f) continue;

                float x = m.Epx[i];
                float y = m.Epy[i];
                float z = m.Epz[i];

                // Тот же вихрь морфа, что у точек головы: глаза разлетаются
                // и собираются синхронно с остальным слоем.
                float stagE = MathF.Abs(MathF.Sin(i * 91.3458f) * 47453.2315f) % 1f;
                float eAsm = Math.Clamp(headW * 1.35f - stagE * 0.35f, 0f, 1f);
                float dispE = Math.Max(scatterEase, 1f - eAsm);
                if (dispE > 0.001f)
                {
                    float orbit = t * 2.4f + i * 0.37f;
                    x += m.Eax[i] * dispE + MathF.Cos(orbit) * 0.06f * dispE;
                    y += m.Eay[i] * dispE + MathF.Sin(orbit) * 0.06f * dispE;
                    z += m.Eaz[i] * dispE;
                    float dm = 1f - eAsm;
                    if (dm > 0.02f)
                    {
                        float vang = dm * (2.1f + stagE * 1.9f) + i * 0.13f;
                        float ca = MathF.Cos(vang), sa = MathF.Sin(vang);
                        float vx = x * ca - y * sa;
                        float vy = x * sa + y * ca;
                        float vr = 1f + 0.62f * dm;
                        x = vx * vr; y = vy * vr;
                    }
                }

                float xr = m00 * x + m01 * y + m02 * z;
                float yr = m10 * x + m11 * y + m12 * z;
                float zr = m20 * x + m21 * y + m22 * z;

                float elx = m.Elx[i], ely = m.Ely[i], elz = m.Elz[i];
                float nxr = m00 * elx + m01 * ely + m02 * elz;
                float nyr = m10 * elx + m11 * ely + m12 * elz;
                float nzr = m20 * elx + m21 * ely + m22 * elz;

                if (dispE < 0.25f && nzr < 0.26f) continue;

                float denom = camDist - zr;
                if (denom < 0.5f) continue;
                float invD = 1f / denom;
                float sxPx = centerX + xr * focal * invD;
                float syPx = centerY + yr * focal * invD;
                if (sxPx < -6 || sxPx > W + 6 || syPx < -6 || syPx > H + 6) continue;

                // Угол относительно оси взгляда → зрачок / радужка / склера (ВСЁ в монохромной палитре головы!)
                float cosG = Math.Clamp(elx * gdx + ely * gdy + elz * gdz, -1f, 1f);
                float ang = MathF.Acos(cosG);
                float lidShade = 0.42f + 0.58f * MathF.Pow(m.ElidT[i], 0.55f);
                float spec = MathF.Pow(MathF.Max(0f, elx * hlx + ely * hly + elz * hlz), 28f);

                float dotR, alpha;
                float cR, cG, cB;

                if (ang < 0.145f)
                {
                    // Зрачок — глубокая тень (или крошечный живой блик-искра)
                    if (spec > 0.58f)
                    {
                        dotR = 1.00f * fit;
                        alpha = 0.94f;
                        cR = specR; cG = specG; cB = specB;
                    }
                    else if (fb > 0.5f)
                    {
                        // В тёмной палитре зрачок — глубокая тёмная точка
                        dotR = 0.85f * fit;
                        alpha = 0.92f;
                        cR = ppR; cG = ppG; cB = ppB;
                    }
                    else
                    {
                        continue; // На тёмном фоне зрачок остаётся глубокой темнотой
                    }
                }
                else if (ang < 0.34f)
                {
                    // Радужка — кольцо в тоне головы; в чернильной теме — глубокая
                    // фиолетово-синяя, ярко читаемая на белом фоне.
                    float u = (ang - 0.145f) / 0.195f;
                    float ring = (u > 0.78f ? 0.60f : 0.72f + 0.28f * MathF.Sin(u * MathF.PI)) * lidShade;
                    dotR = (0.48f + 0.58f * ring) * fit * (camDist * invD);
                    if (spec > 0.50f)
                    {
                        dotR = MathF.Max(dotR, 1.05f * fit);
                        ring = 1.0f;
                    }
                    alpha = Math.Clamp(0.42f + 0.52f * ring, 0f, 0.96f);
                    cR = eyeBaseR + (irR - eyeBaseR) * ring;
                    cG = eyeBaseG + (irG - eyeBaseG) * ring;
                    cB = eyeBaseB + (irB - eyeBaseB) * ring;
                }
                else
                {
                    // Склера — приглушённая халфтон-поверхность под мягкой тенью верхнего века
                    float l1e = MathF.Max(0f, nxr * k1x + nyr * k1y + nzr * k1z);
                    float scl = (0.28f + 0.44f * l1e) * lidShade;
                    dotR = (0.28f + 0.52f * scl) * fit * (camDist * invD);
                    alpha = Math.Clamp(0.18f + 0.44f * scl + 0.05f * fb, 0f, 0.68f);
                    cR = eyeBaseR; cG = eyeBaseG; cB = eyeBaseB;
                }

                _px[visCount] = sxPx;
                _py[visCount] = syPx;
                _pr[visCount] = Math.Clamp(dotR, 0.32f, 2.8f * fit);
                _pR[visCount] = (byte)Math.Clamp((int)(cR + 0.5f), 0, 255);
                _pG[visCount] = (byte)Math.Clamp((int)(cG + 0.5f), 0, 255);
                _pB[visCount] = (byte)Math.Clamp((int)(cB + 0.5f), 0, 255);
                _pAlpha[visCount] = alpha * Math.Clamp(headW * 1.55f, 0f, 1f);
                _sortZ[visCount] = zr;
                _sortIdx[visCount] = visCount;
                _sortLayer[visCount] = 0;
                visCount++;
            }
        }

        // ---- 3. Живая сфера простоя и фигура инструмента (морф-слои поверх головы) ----
        float sphWE = sphW * sphW * (3f - 2f * sphW);
        float shpWE = Math.Clamp((float)_wShape, 0f, 1f);
        shpWE = shpWE * shpWE * (3f - 2f * shpWE);
        if (sphWE > 0.004f)
            EmitIdleSphereLayer(t, dark, W, H, centerX, centerY, minDim, fit, sphWE, ref visCount);
        if (shpWE > 0.004f)
            EmitToolShapeLayer(t, dark, W, H, centerX, centerY, camDist, focal, fit, shpWE, k1x, k1y, k1z, k2x, k2y, k2z, ref visCount);
        if (_wordShape is { } words && _wWords > 0.004)
        {
            float age = Math.Max(0f, t - (float)_wordStarted);
            float wordScale = minDim * 0.52f;
            EmitWordLayer(words, age, dark, centerX, centerY, wordScale, fit, (float)_wWords, ref visCount);
            if (_wordStyle.NewYear)
                EmitNewYearLayer(age, dark, centerX, centerY, wordScale, fit, (float)_wWords, ref visCount);
        }

        // Painter's algorithm: z-ключ смещён по слою (аура -7 → голова 0 → сфера/
        // фигуры +4): дальние точки первыми, передние поверх. Одна сортировка —
        // порядок слоёв задаёт bias в _sortZ, двойной Sort разрушил бы разбиение.
        Array.Sort(_sortZ, _sortIdx, 0, visCount);

        // Сплаттинг чётких субпиксельных кружочков прямо в Pbgra32 (0 аллокаций!)
        for (int k = 0; k < visCount; k++)
        {
            int idx = _sortIdx[k];
            float cxDot = _px[idx];
            float cyDot = _py[idx];
            float r = _pr[idx];
            float aDot = _pAlpha[idx];
            float crF = _pR[idx];
            float cgF = _pG[idx];
            float cbF = _pB[idx];

            float rOuter = r + 0.55f;
            int x0 = Math.Max(0, (int)MathF.Floor(cxDot - rOuter));
            int x1 = Math.Min(W - 1, (int)MathF.Ceiling(cxDot + rOuter));
            int y0 = Math.Max(0, (int)MathF.Floor(cyDot - rOuter));
            int y1 = Math.Min(H - 1, (int)MathF.Ceiling(cyDot + rOuter));

            for (int py = y0; py <= y1; py++)
            {
                float dy = py + 0.5f - cyDot;
                float dy2 = dy * dy;
                int rowOff = py * W;
                for (int px = x0; px <= x1; px++)
                {
                    float dx = px + 0.5f - cxDot;
                    float dist = MathF.Sqrt(dx * dx + dy2);
                    if (dist >= rOuter) continue;

                    float cov = dist <= r - 0.35f
                        ? 1.0f
                        : Math.Clamp((r + 0.55f - dist) / 0.90f, 0f, 1f);
                    float aSrc = cov * aDot;
                    if (aSrc <= 0.004f) continue;

                    uint dst = _pixels[rowOff + px];
                    float invA = 1f - aSrc;
                    float dB = dst & 0xFFu;
                    float dG = (dst >> 8) & 0xFFu;
                    float dR = (dst >> 16) & 0xFFu;
                    float dA = (dst >> 24) & 0xFFu;

                    uint outB = (uint)Math.Clamp((int)(cbF * aSrc + dB * invA + 0.5f), 0, 255);
                    uint outG = (uint)Math.Clamp((int)(cgF * aSrc + dG * invA + 0.5f), 0, 255);
                    uint outR = (uint)Math.Clamp((int)(crF * aSrc + dR * invA + 0.5f), 0, 255);
                    uint outA = (uint)Math.Clamp((int)(255f * aSrc + dA * invA + 0.5f), 0, 255);

                    _pixels[rowOff + px] = outB | (outG << 8) | (outR << 16) | (outA << 24);
                }
            }
        }
    }

    // =====================================================================
    //  Слой живой сферы простоя (Fibonacci-шар: дыхание + морф формы + аура)
    // =====================================================================

    private void EmitIdleSphereLayer(
        float t, bool dark, int W, int H,
        float centerX, float centerY, float minDim, float fit, float wE,
        ref int visCount)
    {
        EnsureSpherePalette(dark);

        // Аура — 3 больших мягких «ореольных» точки позади шара (дешёвое свечение).
        float auraR0 = minDim * 0.34f * 1.55f;
        float auraA0 = (dark ? 0.16f : 0.09f) * wE;
        for (int g = 0; g < 3; g++)
        {
            float rr = auraR0 * (1f - g * 0.26f);
            float aa = auraA0 * (1f - g * 0.30f);
            _px[visCount] = centerX;
            _py[visCount] = centerY + minDim * 0.012f;
            _pr[visCount] = rr;
            _pR[visCount] = (byte)Math.Clamp((int)(_sphAccR + 0.5f), 0, 255);
            _pG[visCount] = (byte)Math.Clamp((int)(_sphAccG + 0.5f), 0, 255);
            _pB[visCount] = (byte)Math.Clamp((int)(_sphAccB + 0.5f), 0, 255);
            _pAlpha[visCount] = aa;
            _sortZ[visCount] = -7f;              // аура всегда позади
            _sortIdx[visCount] = visCount;
            visCount++;
        }

        // Дыхание и живой морф формы (как у сферы 2.44: радиальная модуляция +
        // лёгкий bounce и сплюснутость на «приземлении» прыжка).
        float breathe = 1f + 0.045f * MathF.Sin(t * 1.5f) + 0.025f * MathF.Sin(t * 2.9f + 1.1f);
        float bounce = 0.052f * MathF.Sin(t * 1.7f + 0.4f);
        float squash = 1f + 0.045f * MathF.Sin(t * 3.4f);
        float baseR = minDim * 0.34f * 0.97f * breathe;
        float cyS = MathF.Cos((float)_sphRot), syS = MathF.Sin((float)_sphRot);

        for (int i = 0; i < SphereCount; i++)
        {
            // Сборка слоя: точки собираются волной от центра (stag по золотой дроби)
            float stag = (i * 0.6180339f) % 1f;
            float eAsm = Math.Clamp(wE * 1.30f - stag * 0.30f, 0f, 1f);
            float dispI = 1f - eAsm;

            // Морф формы: лёгкая неоднородность радиуса + пульсация по фазе точки.
            float jit = _sphJit[i];
            float rr = 1f + 0.11f * MathF.Sin(t * 1.15f + jit * 6.2831f + i * 0.021f)
                           + 0.06f * MathF.Sin(t * 0.9f + _sphY[i] * 3.1f);
            float x = _sphX[i] * rr;
            float y = _sphY[i] * rr * squash + bounce * (1f - jit * 0.4f);
            // z из жёсткой сферы: sqrt(1-x²-y²) со знаком по исходной фазе
            float z2 = 1f - x * x - y * y;
            float z = MathF.Sqrt(MathF.Max(0f, z2)) * (jit > 0.5f ? 1f : -1f);

            if (dispI > 0.001f)
            {
                // Вихрь: разлёт по нормали наружу + закручивание в плоскости экрана.
                float orbit = t * 2.0f + jit * 6.28f;
                x += _sphX[i] * (1.25f * dispI) + MathF.Cos(orbit) * 0.10f * dispI;
                y += _sphY[i] * (1.25f * dispI) + MathF.Sin(orbit * 1.1f) * 0.10f * dispI;
                z += z * 0.9f * dispI;
                float vang = dispI * (2.0f + stag * 2.0f) + jit * 2.2f;
                float ca = MathF.Cos(vang), sa = MathF.Sin(vang);
                float vx = x * ca - y * sa;
                float vy = x * sa + y * ca;
                x = vx * (1f + 0.6f * dispI); y = vy * (1f + 0.6f * dispI);
            }

            // Поворот вокруг Y + перспектива (scale как у сферы 2.44).
            float xz = x * cyS + z * syS;
            float zz = -x * syS + z * cyS;
            float scale = 2.8f / (2.8f - zz);
            float sxPx = centerX + xz * scale * baseR;
            float syPx = centerY + y * scale * baseR;
            if (sxPx < -8 || sxPx > W + 8 || syPx < -8 || syPx > H + 8) continue;

            float zN = Math.Clamp((zz + 1.35f) / 2.7f, 0f, 1f); // 0=ближняя, 1=дальняя
            float zI = 1f - zN;
            float alpha = Math.Clamp((dark ? 0.34f : 0.42f) + (dark ? 0.60f : 0.52f) * zI * zI, 0f, 1f);
            alpha *= eAsm * wE;
            if (alpha < 0.02f && dispI < 0.05f) continue;
            float rDot = (0.45f + 2.4f * zI * zI) * minDim * 0.0046f;
            if (dispI > 0.01f) rDot *= 1f - 0.14f * dispI;

            // Перелив по глубине: передние точки — bright-тон, дальние — base,
            // тонкая акцентная прожилка по меридиану «экватора» для живости.
            float k = zI * zI * (0.72f + 0.28f * jit);
            float cR = _sphBaseR + (_sphBrightR - _sphBaseR) * k;
            float cG = _sphBaseG + (_sphBrightG - _sphBaseG) * k;
            float cB = _sphBaseB + (_sphBrightB - _sphBaseB) * k;
            float eq = MathF.Abs(_sphY[i]);
            if (eq < 0.10f)
            {
                float ak = (0.10f - eq) * 10f * (0.35f + 0.40f * zI);
                cR += (_sphAccR - cR) * ak;
                cG += (_sphAccG - cG) * ak;
                cB += (_sphAccB - cB) * ak;
            }

            _px[visCount] = sxPx;
            _py[visCount] = syPx;
            _pr[visCount] = Math.Clamp(rDot, 0.35f, 3.6f * fit);
            _pR[visCount] = (byte)Math.Clamp((int)(cR + 0.5f), 0, 255);
            _pG[visCount] = (byte)Math.Clamp((int)(cG + 0.5f), 0, 255);
            _pB[visCount] = (byte)Math.Clamp((int)(cB + 0.5f), 0, 255);
            _pAlpha[visCount] = alpha;
            _sortZ[visCount] = zz + 4f;          // слой поверх головы, под… нет: за её фронтом
            _sortIdx[visCount] = visCount;
            _sortLayer[visCount] = 2;
            visCount++;
        }
    }

    private void EnsureSpherePalette(bool dark)
    {
        if (!_sphPaletteDirty && _sphPaletteDark == dark) return;
        _sphPaletteDirty = false;
        _sphPaletteDark = dark;

        // Как в сфере 2.44: base/bright из AccentSoft/AccentText (тема), fallback —
        // классический неоновый акцент. На светлой тона углубляются (Deepen).
        Color baseC = ResolveSphereBrush("AccentSoftBrush", Color.FromRgb(0x8F, 0xB8, 0xFF));
        Color brightC = ResolveSphereBrush("AccentTextBrush", Color.FromRgb(0x6F, 0x8C, 0xFF));
        Color accC = ResolveSphereBrush("AccentBrush", baseC);
        if (!dark)
        {
            baseC = DeepenS(baseC);
            brightC = DeepenS(brightC);
            accC = DeepenS(accC);
        }
        _sphBaseR = baseC.R; _sphBaseG = baseC.G; _sphBaseB = baseC.B;
        _sphBrightR = brightC.R; _sphBrightG = brightC.G; _sphBrightB = brightC.B;
        _sphAccR = accC.R; _sphAccG = accC.G; _sphAccB = accC.B;
    }

    private Color ResolveSphereBrush(string key, Color fallback)
    {
        if (TryFindResource(key) is SolidColorBrush scb) return scb.Color;
        return fallback;
    }

    private static Color DeepenS(Color c)
    {
        // Углубление тона для белого фона: точки не выцветают.
        return Color.FromRgb(
            (byte)Math.Clamp((int)(c.R * 0.62f + 18f), 0, 255),
            (byte)Math.Clamp((int)(c.G * 0.62f + 18f), 0, 255),
            (byte)Math.Clamp((int)(c.B * 0.62f + 22f), 0, 255));
    }

    private void SetWordColorSpan(VoiceToolShape shape, VoiceParticlePaint paint)
    {
        _wordInvWidth = 0f;
        if (paint == VoiceParticlePaint.Solid) return;

        // The actual glyph bounds let short words reach both gradient stops.
        float left = float.PositiveInfinity, right = float.NegativeInfinity;
        for (int i = 0; i < shape.Count; i++)
        {
            if (shape.Tone[i] == 2) continue; // ambient specks, not lettering
            left = Math.Min(left, shape.X[i]);
            right = Math.Max(right, shape.X[i]);
        }
        if (!float.IsFinite(left)) return;
        _wordMinX = left;
        _wordInvWidth = 1f / Math.Max(0.001f, right - left);
    }

    private void EmitWordLayer(VoiceToolShape s, float age, bool dark, float cx, float cy, float scale, float fit, float weight, ref int count)
    {
        float disperse = _wordIsAutomatic ? 0.018f * (1f - weight) : (1f - weight) * 0.35f;
        float driftX = (_wordIsAutomatic ? 0.085f : 0.03f) * MathF.Sin(age * 2.0f);
        float driftY = (_wordIsAutomatic ? 0.065f : 0.022f) * MathF.Cos(age * 1.8f);
        var first = WordColor(_wordStyle.Color ?? DefaultWordColor, dark);
        var second = WordColor(_wordStyle.Color2 ?? DefaultFlowColor, dark);
        float flowPhase = age * 0.50f;
        float rainbowPhase = age * 0.35f;
        for (int i = 0; i < s.Count; i++)
        {
            float x = _wordStyle.Paint == VoiceParticlePaint.Solid || _wordInvWidth == 0f
                ? 0f : Math.Clamp((s.X[i] - _wordMinX) * _wordInvWidth, 0f, 1f);
            uint color = _wordStyle.Paint switch
            {
                VoiceParticlePaint.Gradient => LerpWordColor(first, second, x),
                VoiceParticlePaint.Flow => LerpWordColor(first, second, 0.5f - 0.5f * MathF.Cos(MathF.Tau * (x - flowPhase))),
                VoiceParticlePaint.Rainbow => RainbowColor(x * 0.88f - rainbowPhase, dark),
                _ => first,
            };
            float angle = s.Phase[i] * MathF.Tau + age;
            float pulse = s.Anim[i] == ShapeAnim.Pulse ? 0.87f + 0.13f * MathF.Sin(angle) : 1f;
            int n = count++;
            _px[n] = cx + scale * (s.X[i] + driftX + disperse * MathF.Cos(angle));
            _py[n] = cy + scale * (s.Y[i] + driftY + disperse * MathF.Sin(angle));
            _pr[n] = Math.Max(0.67f, s.Size[i] * fit);
            SetWordColor(n, color);
            _pAlpha[n] = weight * pulse * s.Fade[i];
            _sortZ[n] = 5f + s.Z[i]; _sortIdx[n] = n; _sortLayer[n] = 2;
        }
    }

    private static uint WordColor(VoiceParticleColor color, bool dark) => dark ? color.OnDark : color.OnLight;

    private static uint LerpWordColor(uint a, uint b, float t)
    {
        static uint Mix(uint av, uint bv, float factor) => (uint)(av + ((float)bv - av) * factor + 0.5f);
        return Mix(a >> 16, b >> 16, t) << 16
            | Mix((a >> 8) & 255, (b >> 8) & 255, t) << 8
            | Mix(a & 255, b & 255, t);
    }

    private static uint RainbowColor(float phase, bool dark)
    {
        float pos = (phase - MathF.Floor(phase)) * WordRainbow.Length;
        int from = (int)pos;
        return LerpWordColor(WordColor(WordRainbow[from % WordRainbow.Length], dark),
            WordColor(WordRainbow[(from + 1) % WordRainbow.Length], dark), pos - from);
    }

    private void SetWordColor(int n, uint rgb)
    {
        _pR[n] = (byte)(rgb >> 16); _pG[n] = (byte)(rgb >> 8); _pB[n] = (byte)rgb;
    }

    private void EmitNewYearLayer(float age, bool dark, float cx, float cy, float scale, float fit, float weight, ref int count)
    {
        // Three offset firework bursts framing the text. Geometry is analytic; no meshes or buffers are created here.
        const int burstDots = NewYearDotCount / 3;
        for (int burst = 0; burst < 3; burst++)
        {
            float phase = (age * 0.70f + burst * 0.33f) % 1f;
            float alpha = 0.82f * weight * (1f - phase) * Math.Min(1f, 14f * phase);
            if (alpha < 0.01f) continue;
            float x = burst == 0 ? -0.66f : burst == 1 ? 0.70f : 0.13f;
            float y = burst == 2 ? 0.52f : -0.42f;
            for (int i = 0; i < burstDots; i++)
            {
                float angle = i * 2.39996323f;
                float distance = (0.16f + (i % 7) * 0.024f) * (1f - (1f - phase) * (1f - phase));
                int n = count++;
                _px[n] = cx + scale * (x + distance * MathF.Cos(angle));
                _py[n] = cy + scale * (y + distance * MathF.Sin(angle) + 0.09f * phase * phase);
                _pr[n] = Math.Max(0.66f, fit * (i % 5 == 0 ? 1.32f : 0.74f));
                SetWordColor(n, WordColor(NewYearColors[(burst + i % 2) % NewYearColors.Length], dark));
                float spark = 0.58f + 0.42f * MathF.Sin(angle + age * 15f);
                _pAlpha[n] = alpha * spark;
                _sortZ[n] = 4.8f; _sortIdx[n] = n; _sortLayer[n] = 2;
            }
        }
    }

    // =====================================================================
    //  Слой 3D-фигуры инструмента (VoiceToolShapes): вихрь-сборка + живая анимация
    // =====================================================================

    private void EmitToolShapeLayer(
        float t, bool dark, int W, int H,
        float centerX, float centerY, float camDist, float focal, float fit, float wE,
        float k1x, float k1y, float k1z, float k2x, float k2y, float k2z,
        ref int visCount)
    {
        if (_effKind == VoiceToolVisualKind.None) return;
        bool needShape = _shape == null || _shapeKind != _effKind;
        if (needShape)
        {
            _shape = VoiceToolShapes.Get(_effKind);
            _shapeKind = _effKind;
        }
        if (needShape || _shapeDark != dark)
        {
            _shapeDark = dark;
            VoiceToolShapes.GetPalette(_effKind, dark, _shapePal);
        }
        var s = _shape!;
        var kind = _shapeKind;

        // Медленный поворот фигуры (yaw) + лёгкий наклон и дыхание-масштаб.
        float ya = (float)_shapeAngle;
        float ti = MathF.Sin(t * 0.31f) * 0.10f;
        float cyS = MathF.Cos(ya), syS = MathF.Sin(ya);
        float ctS = MathF.Cos(ti), stS = MathF.Sin(ti);
        // M = Rx(tilt)·Ry(yaw):
        float sm00 = cyS, sm02 = syS;
        float sm10 = stS * syS, sm11 = ctS, sm12 = -stS * cyS;
        float sm20 = -ctS * syS, sm21 = stS, sm22 = ctS * cyS;
        float S = 0.92f * (1f + 0.035f * MathF.Sin(t * 1.1f));

        // Сердцебиение для Heart (двойной удар lub-dub) и «парение» самолётика.
        float beat = kind == VoiceToolVisualKind.Heart
            ? 1f + 0.085f * MathF.Pow(MathF.Max(0f, MathF.Sin(t * 4.4f)), 5f)
                 + 0.045f * MathF.Pow(MathF.Max(0f, MathF.Sin(t * 4.4f + 0.9f)), 7f)
            : 1f;
        float bobY = kind == VoiceToolVisualKind.PaperPlane ? MathF.Sin(t * 1.6f) * 0.06f : 0f;

        float tr = _shapePal[0], tg = _shapePal[1], tb = _shapePal[2];
        float sr = _shapePal[3], sg = _shapePal[4], sb = _shapePal[5];
        float ar = _shapePal[6], ag = _shapePal[7], ab = _shapePal[8];
        bool cull = VoiceToolShapes.CullBack(kind);

        int cnt = s.Count;
        for (int i = 0; i < cnt; i++)
        {
            float stag = (i * 0.7548f) % 1f;
            float eAsm = Math.Clamp(wE * 1.30f - stag * 0.30f, 0f, 1f);
            float dispI = 1f - eAsm;

            float x = s.X[i] * 0.92f, y = s.Y[i] * 0.92f + bobY, z = s.Z[i] * 0.92f;
            float nx = s.Nx[i], ny = s.Ny[i], nz = s.Nz[i];
            float spd = s.Aux[i], fadeMul = s.Fade[i];
            float animA = 1f;

            // Каналы анимации (чистый float math по предвычисленным массивам).
            switch (s.Anim[i])
            {
                case ShapeAnim.FlowPath:
                case ShapeAnim.Slide:
                    {
                        float u = s.Anim[i] == ShapeAnim.FlowPath ? (t * spd + s.Phase[i]) % 1f
                            : 0.5f + 0.5f * MathF.Sin(t * spd + s.Phase[i] * MathF.Tau);
                        x += (s.X2[i] - s.X[i]) * 0.92f * u;
                        y += (s.Y2[i] - s.Y[i]) * 0.92f * u;
                        z += (s.Z2[i] - s.Z[i]) * 0.92f * u;
                        if (s.Anim[i] == ShapeAnim.FlowPath) animA = Math.Clamp(Math.Min(u, 1f - u) * 12f, 0, 1);
                        break;
                    }
                case ShapeAnim.Flow: // струйка песка: свободное падение вниз по циклу
                    {
                        float pr = (t * 0.85f + s.Phase[i]) % 1f;
                        y = -0.14f - 0.80f * pr;
                        animA = 0.25f + 0.75f * MathF.Sin(pr * MathF.PI);
                        break;
                    }
                case ShapeAnim.PingPong: // луч сканирования документа
                    {
                        float u = MathF.Sin(t * 3.1f + s.Phase[i] * 6.28f);
                        y = -0.50f + (u * 0.5f + 0.5f) * 1.00f;
                        animA = 0.5f + 0.5f * MathF.Abs(u);
                        break;
                    }
                case ShapeAnim.Pulse:
                    animA = 0.45f + 0.55f * MathF.Sin(t * spd + s.Phase[i] * 6.28f);
                    break;
                case ShapeAnim.Spark:
                    {
                        float u = (t * spd + s.Phase[i]) % 1f;
                        x += (s.X2[i] - s.X[i]) * u * 0.55f;
                        y += (s.Y2[i] - s.Y[i]) * u * 0.55f;
                        z += (s.Z2[i] - s.Z[i]) * u * 0.55f;
                        animA = MathF.Sin(u * MathF.PI);
                        break;
                    }
                case ShapeAnim.Orbit: // кольцо/спутники глобуса (Родригес вокруг оси)
                    {
                        float a = t * spd + s.Phase[i] * 6.28f;
                        float ca = MathF.Cos(a), sa = MathF.Sin(a);
                        const float ax = VoiceToolShapes.OrbitAx, ay = VoiceToolShapes.OrbitAy, az = VoiceToolShapes.OrbitAz;
                        float nDot = ax * x + ay * y + az * z;
                        float cpx = ay * z - az * y, cpy = az * x - ax * z, cpz = ax * y - ay * x;
                        float rx = x * ca + cpx * sa + ax * nDot * (1f - ca);
                        float ry = y * ca + cpy * sa + ay * nDot * (1f - ca);
                        float rz = z * ca + cpz * sa + az * nDot * (1f - ca);
                        x = rx; y = ry; z = rz;
                        float nDot2 = ax * nx + ay * ny + az * nz;
                        float cnx = ay * nz - az * ny, cny = az * nx - ax * nz, cnz = ax * ny - ay * nx;
                        float rnx = nx * ca + cnx * sa + ax * nDot2 * (1f - ca);
                        float rny = ny * ca + cny * sa + ay * nDot2 * (1f - ca);
                        float rnz = nz * ca + cnz * sa + az * nDot2 * (1f - ca);
                        nx = rnx; ny = rny; nz = rnz;
                        break;
                    }
                case ShapeAnim.SpinCW:
                case ShapeAnim.SpinCCW: // шестерёнки: вращение вокруг центра (X2,Y2)
                    {
                        float dir = s.Anim[i] == ShapeAnim.SpinCW ? 1f : -1f;
                        float a = t * spd * dir;
                        float ca = MathF.Cos(a), sa = MathF.Sin(a);
                        float gx = s.X2[i], gy = s.Y2[i];
                        float lx = x - gx, ly = y - gy;
                        x = gx + lx * ca - ly * sa;
                        y = gy + lx * sa + ly * ca;
                        float lnx = nx, lny = ny;
                        nx = lnx * ca - lny * sa;
                        ny = lnx * sa + lny * ca;
                        break;
                    }
            }

            if (dispI > 0.001f)
            {
                // Вихрь сборки: точки разлетаются наружу и закручиваются.
                float orbit = t * 2.0f + s.Phase[i] * 6.28f;
                x += x * 0.55f * dispI + MathF.Cos(orbit) * 0.12f * dispI;
                y += y * 0.55f * dispI + MathF.Sin(orbit * 1.1f) * 0.12f * dispI;
                z += z * 0.55f * dispI;
                float vang = dispI * (2.0f + stag * 2.2f) + s.Phase[i] * 2.0f;
                float ca = MathF.Cos(vang), sa = MathF.Sin(vang);
                float vx = x * ca - y * sa;
                float vy = x * sa + y * ca;
                x = vx * (1f + 0.55f * dispI); y = vy * (1f + 0.55f * dispI);
            }

            // Поворот фигуры и нормали (тот же свет, что у головы).
            float xr = sm00 * x + sm02 * z;
            float yr = sm10 * x + sm11 * y + sm12 * z;
            float zr = sm20 * x + sm21 * y + sm22 * z;
            float nxr = sm00 * nx + sm02 * nz;
            float nyr = sm10 * nx + sm11 * ny + sm12 * nz;
            float nzr = sm20 * nx + sm21 * ny + sm22 * nz;
            if (cull && dispI < 0.25f && nzr < -0.10f) continue;

            float denom = camDist - zr;
            if (denom < 0.5f) continue;
            float invD = 1f / denom;
            float sxPx = centerX + xr * S * focal * invD;
            float syPx = centerY + yr * S * focal * invD;
            if (sxPx < -10 || sxPx > W + 10 || syPx < -10 || syPx > H + 10) continue;

            // Освещение и цвет по слоту тона (0=тело, 1=второй тон, 2=акцент).
            float l1 = MathF.Max(0f, nxr * k1x + nyr * k1y + nzr * k1z);
            float l2 = MathF.Max(0f, nxr * k2x + nyr * k2y + nzr * k2z);
            float rim = MathF.Pow(1f - Math.Clamp(nzr, 0f, 1f), 2.1f);
            float lum = 0.74f * MathF.Pow(l1, 1.12f) + 0.17f * l2 + 0.16f * rim;
            float tone = s.Tone[i];
            float cR, cG, cB;
            if (tone > 1.5f) { cR = ar; cG = ag; cB = ab; }
            else if (tone > 0.5f) { cR = sr; cG = sg; cB = sb; }
            else { cR = tr; cG = tg; cB = tb; }
            float cMod = 0.34f + 0.80f * Math.Clamp(lum, 0f, 1f);
            cR *= cMod; cG *= cMod; cB *= cMod;

            float alpha = Math.Clamp((0.30f + 0.66f * lum) * animA * fadeMul, 0f, 1f);
            alpha *= eAsm * wE;
            if (alpha < 0.02f && dispI < 0.05f) continue;
            float rDot = s.Size[i] * (0.50f + 1.55f * lum) * fit * (camDist * invD) * beat;
            if (dispI > 0.01f) rDot *= 1f - 0.14f * dispI;

            _px[visCount] = sxPx;
            _py[visCount] = syPx;
            _pr[visCount] = Math.Clamp(rDot, 0.35f, 4.4f * fit);
            _pR[visCount] = (byte)Math.Clamp((int)(cR + 0.5f), 0, 255);
            _pG[visCount] = (byte)Math.Clamp((int)(cG + 0.5f), 0, 255);
            _pB[visCount] = (byte)Math.Clamp((int)(cB + 0.5f), 0, 255);
            _pAlpha[visCount] = alpha;
            _sortZ[visCount] = zr + 4f;          // фигуры поверх головы
            _sortIdx[visCount] = visCount;
            _sortLayer[visCount] = 2;
            visCount++;
        }
    }
}

/// <summary>Цветовая палитра 3D-головы (<see cref="VoiceSphereControl.FacePalette"/>).</summary>
public enum VoiceFacePalette
{
    /// <summary>Цветная: неон cyan→violet→magenta (тёмный фон) ↔ чернила indigo→plum (светлый фон).</summary>
    Color = 0,
    /// <summary>Полностью серая монохромная: серебро (тёмный фон) ↔ графит (светлый фон), серые глаза и губы.</summary>
    Gray = 1,
    /// <summary>Монохромный холодный циан/сталь: лёд (тёмный фон) ↔ тёмная морская (светлый фон).</summary>
    Cyan = 2,
}

/// <summary>
/// Вид 3D-фигуры инструмента, в которую морфируется голова Omni, когда агент
/// молчит и работает с инструментом (см. <see cref="VoiceSphereControl.SetToolVisualKind"/>).
/// Значения индексируют кэш <c>VoiceToolShapes</c>: 1..7 — реальные фигуры.
/// </summary>
/// <summary>
/// Режим частиц Omni (<see cref="VoiceSphereControl.ParticleMode"/>): какие слои
/// рисует сфера. <c>classic</c> — голова + фигуры инструментов (как раньше);
/// <c>mixed</c> — голова + фигуры + слова-фразы; <c>symbols</c> — только фигуры
/// и слова, голова не показывается никогда (ни на один кадр).
/// </summary>
public enum VoiceParticleMode
{
    /// <summary>Классика: голова, фигуры и явные визуальные фразы.</summary>
    Classic = 0,
    /// <summary>Голова + фигуры + слова-фразы поверх.</summary>
    Mixed = 1,
    /// <summary>Фигуры и фразы, включая автоматические субтитры речи Omni; без головы.</summary>
    Symbols = 2,
}

/// <summary>
/// Вид 3D-фигуры инструмента, в которую морфируется голова Omni, когда агент
/// молчит и работает с инструментом (см. <see cref="VoiceSphereControl.SetToolVisualKind"/>).
/// Значения индексируют кэш <c>VoiceToolShapes</c>: 1..12 — реальные фигуры.
/// </summary>
public enum VoiceToolVisualKind
{
    /// <summary>Фигуры нет — показана голова/сфера.</summary>
    None = 0,
    /// <summary>Песочные часы с реально текущим песком: ожидание/дефолт инструмента.</summary>
    Hourglass = 1,
    /// <summary>Глобус с меридианами и орбитой-спутником: web_*/browser_*/fetch.</summary>
    Globe = 2,
    /// <summary>Мозг с двумя полушариями и бегущими синапсами: memory_*/recall/chat_*, Thinking без инструмента.</summary>
    Brain = 3,
    /// <summary>Страница документа со сканирующим лучом: file_*/ocr_*/screen_*/doc_*/pdf.</summary>
    Document = 4,
    /// <summary>Две сцеплённые вращающиеся шестерёнки: os_*/desktop_*/window_*/app_*/shell.</summary>
    Gears = 5,
    /// <summary>Бумажный самолётик с воздушным следом: telegram_*/send_*.</summary>
    PaperPlane = 6,
    /// <summary>Пульсирующее сердце: voice_*/эмоционально-голосовой статус.</summary>
    Heart = 7,
    /// <summary>Терминал с бегущими строками и курсором: os.command/shell/process/voice.oscommands.</summary>
    Terminal = 8,
    /// <summary>Часы-будильник со стрелками: routine_* (расписания, отложенные задачи).</summary>
    Clock = 9,
    /// <summary>Ключ, подъезжающий к замочной скважине: vault_*/секреты/пароли.</summary>
    KeyLock = 10,
    /// <summary>Мишень со стрелой в яблочке: scenario_*/thread.set_goal — цель, сценарий.</summary>
    Target = 11,
    /// <summary>Три изометрические пластины-«слои», средняя парит: space_* (пространства Buddy).</summary>
    Layers = 12,
}
