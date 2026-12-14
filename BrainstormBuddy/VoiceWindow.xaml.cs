using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using BrainstormBuddy.Config;
using BrainstormBuddy.Native;
using BrainstormBuddy.Voice;
using BrainstormBuddy.Voice.Tts;

using Button = System.Windows.Controls.Button;

namespace BrainstormBuddy;

/// <summary>
/// Компактное голосовое окно Omni (Этап 1): прозрачный корень, скруглённая панель,
/// 3D-сфера состояния, живые субтитры, баннер ошибки с переподключением и 5 контролов.
///
/// Окно тонкое: вся сессионная логика — в VoiceSessionController/App, сюда приходят
/// только проекции состояния (SetVisualState/SetLevels/ShowLiveSubtitle/…), а наружу
/// уходят события (MicMuteToggled, InterruptRequested, SessionClosedByUser, …).
/// </summary>
public partial class VoiceWindow : Window
{
    private VoiceConfig? _config;
    private bool _captureVisible;          // false = окно исключено из захвата экрана (стелс)
    private bool _geometryRestored;
    private bool _micMuted;
    private bool _loopbackActive;
    private bool _collapsed;               // pet-режим: на экране только 3D-голова
    private bool _petDefaultApplied;       // первый показ уже стартовал в pet-режиме
    private double _expandedHeight;        // высота до свёртки — восстанавливаем при развороте
    private double _expandedWidth;         // ширина до свёртки — восстанавливаем при развороте
    private double _expandedMinHeight;     // MinHeight до свёртки — восстанавливаем при развороте
    private double _expandedMinWidth;      // MinWidth до свёртки — восстанавливаем при развороте
    private double _expandedMaxHeight;     // MaxHeight до свёртки
    private double _expandedMaxWidth;      // MaxWidth до свёртки
    private System.Windows.ResizeMode _expandedResizeMode;
    private bool _errorShown;              // баннер ошибки запрошен — показываем только развёрнутым

    // Pet-режим («свернуть до шапки»): парящая 3D-голова ~260×260, которую можно
    // таскать по рабочему столу и растягивать в пределах 140..520; двойной клик
    // по голове разворачивает окно. Фон в этом режиме почти прозрачный, но
    // НЕ нулевой (#01 alpha): AllowsTransparency-окно с полностью прозрачным
    // корнем не хит-тестится — drag/hover до сферы и ресайз-зоны не доходили бы.
    private const double PetSize = 260.0;
    private const double PetMinSize = 140.0;
    private const double PetMaxSize = 520.0;
    private static readonly Brush PetHitTestBrush = CreatePetHitTestBrush();

    private static Brush CreatePetHitTestBrush()
    {
        var brush = new SolidColorBrush(Color.FromArgb(0x01, 0, 0, 0));
        brush.Freeze(); // разделяемый одиночный экземпляр — без аллокаций на свёртку
        return brush;
    }

    // Текущая строка субтитров собирается из переиспользуемых Run'ов — апдейты
    // стрима идут десятки раз в секунду, новые inline-объекты не создаём.
    private readonly Run _subtitleTagRun = new();
    private readonly Run _subtitleBodyRun = new();
    private readonly Run _subtitleTailRun = new();

    // Текущая реплика копится из инкрементальных дельт (VoiceTranscriptEvent.Text —
    // фрагмент; финал несёт полный текст). Устаревшие предложения срезаются по
    // границе, прежняя реплика уходит наверх и гаснет анимацией.
    private readonly StringBuilder _turnText = new();
    private VoiceTurnRole _turnRole;
    private bool _turnActive;
    private bool _turnFinal;
    private string _turnTag = "";

    // ---- Секундомеры стадий оборота (2.54.0) ----
    // Длительности STT/LLM/TTS выводятся из наблюдаемых на окне сигналов
    // (SetVisualState/ShowLiveSubtitle/SetLevels): транспорт стадийные
    // замеры наверх не отдаёт. Точность — UI-уровень (очередь диспетчера
    // добавляет десятки мс, это видно в тултипе «замер по UI-событиям»).
    private bool _tmTurnActive;
    private bool _tmLocalCascade;
    private DateTime _tmSpeechEndUtc;    // последний ненулевой mic-уровень в Listening
    private DateTime _tmUserFinalUtc;    // финал реплики user (ShowLiveSubtitle)
    private DateTime _tmTurnStartUtc;    // вход в Thinking
    private DateTime _tmFirstAssistUtc;  // первая дельта ассистента
    private DateTime _tmSpeakStartUtc;   // вход в Speaking
    private DateTime _tmSpeakEndUtc;     // последнее Speaking
    private DispatcherTimer? _prevFadeTimer;
    private long? _displayedParticleCue;

    // ---- Прогрев локального TTS (2.56.0): баннер «Подготавливаю голос…» ----
    // Пока локальный движок грузит/греет модель и пока реальное приветствие не
    // доехало до аудио-выхода, окно показывает прогресс-баннер и не считает
    // голову «готовой». При переходе состояние визуала сохраняем в
    // _preWarmupVisual, чтобы Ready вернул канву как было.
    private string? _activeToolName;
    private bool _warmupShown;
    private VoiceVisualState? _preWarmupVisual;

    // ---- События наружу (подписывает App/хост) ----

    /// <summary>Пользователь кликнул Mic — хост переключает mute пайплайна.</summary>
    public event Action<bool>? MicMuteToggled;

    /// <summary>Пользователь кликнул Loopback — хост переключает режим прослушивания.</summary>
    public event Action<VoiceInputListenMode>? ListenModeToggled;

    /// <summary>Стоп/прерывание текущего ответа (barge-in кнопкой).</summary>
    public event Action? InterruptRequested;

    /// <summary>Запрошено окно настроек на вкладке «Голосовой режим (Omni)».</summary>
    public event Action? OpenVoiceSettingsRequested;

    /// <summary>Пользователь закрыл голосовую сессию кнопкой Close.</summary>
    public event Action? SessionClosedByUser;

    /// <summary>Кнопка «Переподключить» в баннере ошибки.</summary>
    public event Action? ReconnectRequested;

    /// <summary>Окно вошло в pet-режим (true) или развернулось обратно (false).</summary>
    public event Action<bool>? PetModeChanged;

    /// <summary>Завершён голосовой оборот: (sttSec, llmSec, ttsSec, sourceLabel).
    /// Подписывает App — данные уходят в пилюлю OverlayWindow.</summary>
    public event Action<double?, double?, double?, string>? StageTimingsUpdated;

    public VoiceWindow()
    {
        InitializeComponent();
        // Стелс-alias в заголовке (Task Manager/Alt-Tab) как у OverlayWindow, но с суффиксом
        // «Voice»: UIA-имя окна = Title (WindowAutomationPeer), иначе оно совпадает с
        // именем оверлея («BrainstormBuddy») и автотесты не находят VoiceWindow.
        Title = StealthModeService.DisplayName + " Voice";
        // Иконки/кольца требуют инфлейтированного шаблона (Cp/Bd внутри
        // ControlTemplate): в конструкторе Apply молча проваливается и кнопки
        // остаются пустыми. Вешаем на первый Loaded — шаблон уже применён.
        Loaded += (_, _) =>
        {
            WireIcons();
            UpdateMicVisual();
            UpdateLoopbackVisual();
            UpdateCollapseVisual();
            // ApplyConfig мог отработать до инфляции шаблона — догоняем кольцо стелса.
            SetStateRing(StealthButton, _captureVisible ? "WarnBrush" : null);
        };

        // Hide() (кнопка «скрыть» шапки, конец сессии): окно снимается с экрана.
        // При hide-only скрытии сессия продолжает жить — но затухание прежней
        // строки субтитров останавливаем, чтобы её таймер и анимация не бежали
        // впустую (тик уровней гасит хост через свой IsVisibleChanged).
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) return;
            StopPrevFade();
            ClearParticlePresentation();
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) ClearParticlePresentation();
        };
    }

    // ---- Иконки через PressedIconSwap (Icon*Viewbox-алиасы из IconsDark/Light;
    //     сами глифы уже заданы Content кнопок — здесь только pressed-подмена) ----

    private void WireIcons()
    {
        PressedIconSwap.Wire(MicButton, "IconMic");
        PressedIconSwap.Wire(LoopbackButton, "IconSpeakerOff");
        PressedIconSwap.Wire(InterruptButton, "IconStop");
        PressedIconSwap.Wire(SettingsButton, "IconSettings");
        PressedIconSwap.Wire(CloseBottomButton, "IconClose");
        PressedIconSwap.Wire(CollapseButton, "IconMinimize");
        PressedIconSwap.Wire(StealthButton, "IconScreenshot");
        PressedIconSwap.Wire(CloseHeaderButton, "IconClose");
    }

    // ---- Публичный API для хоста ----

    /// <summary>Окно сейчас в pet-режиме: на рабочем столе только 3D-голова
    /// (~260×260, drag + ресайз 140..520, двойной клик — разворот).</summary>
    public bool IsPetMode => _collapsed;

    /// <summary>
    /// Старт окна в pet-режиме по умолчанию: хост вызывает при первом показе —
    /// на экране сразу только 3D-голова, без шапки и нижней панели. Вызывать
    /// ПОСЛЕ ApplyConfig: SetCollapsed снимает _expanded* из уже применённой
    /// геометрии (Width/Height/MinWidth/ResizeMode — не 0×0), и первый
    /// двойной клик по голове разворачивает в сохранённый компактный размер.
    /// Разовый: повторные показы не трогают режим, выбранный пользователем.
    /// </summary>
    public void EnterPetModeInitially() => MarshalToUi(() =>
    {
        if (_petDefaultApplied) return;
        _petDefaultApplied = true;
        SetCollapsed(true);
    });

    /// <summary>
    /// Применить конфиг: геометрия окна (Voice.Window через WindowGeometryHelper),
    /// общая прозрачность, стелс-режим захвата, видимость субтитров.
    /// Вызывать после загрузки окна.
    /// </summary>

    public void ApplyConfig(VoiceConfig config) => MarshalToUi(() =>
    {
        _config = config;
        Sphere.ParticleMode = Controls.VoiceSphereControl.ParseParticleMode(config.ParticleMode);
        if (!_geometryRestored)
        {
            _geometryRestored = true;
            if (WindowGeometryHelper.TryGetRestoreRect(config.Window, MinWidth, MinHeight, out var rect))
            {
                Left = rect.Left; Top = rect.Top; Width = rect.Width; Height = rect.Height;
            }
            else
            {
                // Дефолт: правый верхний угол рабочей области.
                var area = SystemParameters.WorkArea;
                Left = Math.Max(area.Left, area.Right - Width - 24);
                Top = area.Top + 24;
            }
        }

        WindowHelper.SetTopmost(this);
        // Общая прозрачность окна — на Window.Opacity (как KaraokeWindow.ApplyConfig);
        // отдельные элементы не трогаем.
        Opacity = Math.Clamp(config.WindowOpacity, 0.25, 1.0);
        if (!_collapsed) // в pet-режиме субтитры всегда скрыты — не пробуждаем полосу
            SubtitleStrip.Visibility = config.ShowLiveSubtitles ? Visibility.Visible : Visibility.Collapsed;
        SetCaptureVisible(!config.HiddenFromCapture, persist: false);
    });

    public bool ShowParticlePhrase(string text, VoiceParticleStyle style = default)
    {
        if (!Dispatcher.CheckAccess()) return Dispatcher.Invoke(() => ShowParticlePhrase(text, style));
        if (!Sphere.SetParticlePhrase(text, style: style)) return false;
        NoteParticleCaptionCleared();
        return true;
    }

    public void ProjectParticleCaption(VoiceParticleCue? cue)
    {
        if (cue is not { } current)
        {
            Sphere.SetPlaybackParticleCaption(null);
            NoteParticleCaptionCleared();
            return;
        }
        if (!Sphere.SetPlaybackParticleCaption(current)) return;
        var restyled = _displayedParticleCue == current.Sequence;
        if (!restyled)
        {
            NoteParticleCaptionCleared();
            _displayedParticleCue = current.Sequence;
        }
        if (!App.Current.Logger.Verbose) return;
        // Only timing, lengths and appearance; never write caption text to logs.
        App.Current.Logger.Debug(FormattableString.Invariant(
            $"{(restyled ? "restyle" : "show")} cue={current.Sequence} source={(current.IsLocal ? "local" : "cloud")} chars={current.Text.Length} pcm_played_ms={current.PlayedMs:F0} cue_start_ms={current.StartMs:F0} cue_end_ms={current.EndMs:F0} tick_ms={Environment.TickCount64} paint={current.Style.Paint} color={DiagnosticColor(current.Style.Color)} color2={DiagnosticColor(current.Style.Color2)} effect={(current.Style.NewYear ? "new_year" : "none")}"),
            "VoiceParticles");
    }

    private static string DiagnosticColor(VoiceParticleColor? color) =>
        color?.OnDark.ToString("X6", System.Globalization.CultureInfo.InvariantCulture) ?? "default";

    private void NoteParticleCaptionCleared()
    {
        if (_displayedParticleCue is not { } cue) return;
        _displayedParticleCue = null;
        if (App.Current.Logger.Verbose)
            App.Current.Logger.Debug($"clear cue={cue} tick_ms={Environment.TickCount64}", "VoiceParticles");
    }

    public void ClearParticlePresentation()
    {
        Sphere.ClearParticlePhrase();
        NoteParticleCaptionCleared();
    }

    /// <summary>Обновить визуальное состояние сферы и пилюлю статуса.
    /// <paramref name="toolName"/> — имя инструмента при ToolActive
    /// (пилюля «Использую инструмент: …»), иначе игнорируется.</summary>
    public void SetVisualState(VoiceVisualState state, string? toolName = null) => MarshalToUi(() =>
    {
        // Трек имя активного инструмента отдельно от пилюли — на выходе из
        // ToolActive контроллер шлёт toolName=null, иначе «последний» застревал.
        OnActiveToolChanged(state == VoiceVisualState.ToolActive ? toolName : null);
        NoteStageState(state);
        // Прогрев TTS: пока баннер «Подготавливаю голос…» висит, голова НЕ
        // выглядит готовой — визуал ждёт подтверждённого аудио-вывода.
        var warmingNow = _warmupShown;
        if (warmingNow && state is VoiceVisualState.Idle or VoiceVisualState.Error or VoiceVisualState.Reconnecting)
        {
            // Сессия разобрана/переподключается — баннер мёртвой сессии не висит.
            _warmupShown = false;
            _preWarmupVisual = null;
            WarmupBanner.Visibility = Visibility.Collapsed;
            warmingNow = false;
        }
        if (warmingNow)
        {
            // Запоминаем последнее состояние — его вернёт Ready(IsAudioVerified).
            // В пилюле статуса держим текст прогрева, а не «Слушаю/Готово».
            _preWarmupVisual = state;
            VoiceStateText.Text = WarmupText.Text;
            VoiceStateText.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
            StatePill.SetResourceReference(Border.BorderBrushProperty, "WarnBrush");
            return;
        }
        Sphere.VisualState = state;
        // Idle приходит только при разъединении (MapVisualState → Disconnected) —
        // хвосты прежней сессии в ленте не должны пережить reconnect/рестарт.
        if (state == VoiceVisualState.Idle) ResetSubtitles();
        if (state is VoiceVisualState.Idle or VoiceVisualState.Error or VoiceVisualState.Reconnecting)
            ClearParticlePresentation();
        var (textKey, brushKey) = state switch
        {
            VoiceVisualState.Listening => ("L_Voice_State_Listening", "SuccessBrush"),
            VoiceVisualState.Thinking => ("L_Voice_State_Thinking", "WarnBrush"),
            VoiceVisualState.MainLlmWorking => ("L_Voice_State_MainLlm", "AccentSoftBrush"),
            VoiceVisualState.Speaking => ("L_Voice_State_Speaking", "AccentBrush"),
            VoiceVisualState.ToolActive => ("L_Voice_State_Tool", "WarnBrush"),
            VoiceVisualState.Reconnecting => ("L_Voice_State_Reconnecting", "WarnBrush"),
            VoiceVisualState.Error => ("L_Voice_State_Error", "ErrorBrush"),
            _ => ("L_Voice_State_Idle", "AccentSoftBrush"),
        };
        if (state == VoiceVisualState.ToolActive && !string.IsNullOrWhiteSpace(toolName))
        {
            var fmt = TryFindResource("L_Voice_State_ToolFmt") as string ?? "Инструмент: {0}…";
            VoiceStateText.Text = string.Format(fmt, PrettyToolName(toolName));
        }
        else if (TryFindResource(textKey) is string text) VoiceStateText.Text = text;
        VoiceStateText.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        StatePill.SetResourceReference(Border.BorderBrushProperty, brushKey);
    });

    /// <summary>
    /// Прогресс прогрева локального TTS → баннер «Подготавливаю голос…».
    /// Ready доезжает только с IsAudioVerified=true (после реального проигрыша
    /// приветствия) — баннер гаснет, визуал возвращается сохранённым.
    /// Облачный режим события не шлёт — баннер там никогда не появится.
    /// </summary>
    public void SetTtsWarmupProgress(BrainstormBuddy.Voice.Tts.TtsWarmupProgress? progress) => MarshalToUi(() =>
    {
        if (progress is null) return;
        var p = progress;
        if (p.Stage == BrainstormBuddy.Voice.Tts.TtsWarmupStage.Ready && p.IsAudioVerified)
        {
            if (_warmupShown)
            {
                _warmupShown = false;
                WarmupBanner.Visibility = Visibility.Collapsed;
                if (_preWarmupVisual is { } prev) SetVisualState(prev);
                _preWarmupVisual = null;
            }
            return;
        }
        if (p.Stage == BrainstormBuddy.Voice.Tts.TtsWarmupStage.Failed)
        {
            if (_warmupShown)
            {
                _warmupShown = false;
                WarmupBanner.Visibility = Visibility.Collapsed;
                if (_preWarmupVisual is { } prevF) SetVisualState(prevF);
                _preWarmupVisual = null;
            }
            return;
        }
        // Checking/Downloading/Warming/Verifying: голова ещё не готова — баннер
        // под сферой, состояние визуально «подготовка» (не Listening).
        if (!_warmupShown)
        {
            _warmupShown = true;
            _preWarmupVisual = Sphere.VisualState;
            WarmupBanner.Visibility = Visibility.Visible;
        }
        WarmupText.Text = p.Message;
        // Пилюля статуса повторяет баннер — «Слушаю/Готово» до аудио-готовности
        // недопустимо (контракт: готово только после реального звука).
        VoiceStateText.Text = p.Message;
        VoiceStateText.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
        StatePill.SetResourceReference(Border.BorderBrushProperty, "WarnBrush");
        if (p.Percent is { } pct)
        {
            WarmupProgress.IsIndeterminate = false;
            WarmupProgress.Value = Math.Clamp(pct, 0, 100);
        }
        else
        {
            WarmupProgress.IsIndeterminate = true;
        }
    });

    /// <summary>Передаёт имя активного инструмента в 3D-голову/сферу для выбора 3D-фигуры.</summary>
    private void OnActiveToolChanged(string? toolName)
    {
        if (string.Equals(_activeToolName, toolName, StringComparison.Ordinal)) return;
        _activeToolName = toolName;
        Sphere.SetActiveTool(toolName);
    }

    /// <summary>«browser_open» → «browser open»: технический id инструмента
    /// модели становится читаемым словом в пилюле статуса.</summary>
    private static string PrettyToolName(string name) => name.Replace('_', ' ').Trim();

    // Точки шкалы оборота (UI-уровень): Thinking = транспорт принял реплику и ждёт
    // модель; Speaking = поток озвучки. Всё вызывается на UI-потоке через MarshalToUi.
    private void NoteStageState(VoiceVisualState state)
    {
        var now = DateTime.UtcNow;
        switch (state)
        {
            case VoiceVisualState.Thinking:
            case VoiceVisualState.MainLlmWorking:
                if (!_tmTurnActive)
                    _tmTurnStartUtc = now;
                _tmTurnActive = true;
                break;
            case VoiceVisualState.ToolActive:
                _tmTurnActive = true; // ход продолжается — ждём результат инструмента
                break;
            case VoiceVisualState.Speaking:
                if (_tmSpeakStartUtc == default) _tmSpeakStartUtc = now;
                _tmSpeakEndUtc = now;
                _tmTurnActive = true;
                break;
            case VoiceVisualState.Listening:
                if (_tmTurnActive) CommitStageTimings(now); // ход завершился или barge-in
                break;
            case VoiceVisualState.Idle:
            case VoiceVisualState.Reconnecting:
            case VoiceVisualState.Error:
                // Разрыв/ошибка — замер недостоверен, сбрасываем без отчёта.
                _tmTurnActive = false;
                _tmSpeechEndUtc = _tmUserFinalUtc = _tmTurnStartUtc = default;
                _tmFirstAssistUtc = _tmSpeakStartUtc = _tmSpeakEndUtc = default;
                break;
        }
    }

    private void CommitStageTimings(DateTime endUtc)
    {
        _tmTurnActive = false;
        double? stt = null, llm = null, tts = null;
        if (_tmTurnStartUtc != default)
        {
            var speechEnd = _tmSpeechEndUtc != default ? _tmSpeechEndUtc : _tmUserFinalUtc;
            if (speechEnd != default && speechEnd <= _tmTurnStartUtc)
                stt = (_tmTurnStartUtc - speechEnd).TotalSeconds;
            // LLM: от старта обработки до первой текстовой дельты ассистента;
            // в полностью голосовом ходу без субтитров — до начала озвучки.
            var llmEnd = _tmFirstAssistUtc != default ? _tmFirstAssistUtc : _tmSpeakStartUtc;
            if (llmEnd != default)
                llm = Math.Max(0, (llmEnd - _tmTurnStartUtc).TotalSeconds);
            // TTS: длительность фазы озвучки (Speaking→Listening). Без Speaking —
            // текстовый ответ Omni, TTS не измеряем.
            if (_tmSpeakStartUtc != default)
            {
                var speakEnd = _tmSpeakEndUtc != default ? _tmSpeakEndUtc : endUtc;
                tts = Math.Max(0, (speakEnd - _tmSpeakStartUtc).TotalSeconds);
            }
        }
        _tmSpeechEndUtc = _tmUserFinalUtc = _tmTurnStartUtc = default;
        _tmFirstAssistUtc = _tmSpeakStartUtc = _tmSpeakEndUtc = default;
        if (stt == null && llm == null && tts == null) return;

        var source = _tmLocalCascade ? "Local" : "Omni";
        ShowStagePill(stt, llm, tts, source);
        StageTimingsUpdated?.Invoke(stt, llm, tts, source);
        // App.Voice.cs не правим: окно само отчитывается в оверлей через App.
        (System.Windows.Application.Current as App)?.ReportVoiceStageTimings(stt, llm, tts, source);
    }

    /// <summary>Компактная строка «STT 0.3с · LLM 1.8с …» в статусе окна; узкое
    /// место подсвечивается Warn/Error-цветом, подробные мс — в тултипе.</summary>
    private void ShowStagePill(double? sttSec, double? llmSec, double? ttsSec, string source)
    {
        var text = VoiceStageTimings.Format(sttSec, llmSec, ttsSec);
        if (text.Length == 0) { VoiceStagePill.Visibility = Visibility.Collapsed; return; }
        var sev = VoiceStageTimings.SeverityOf(sttSec, llmSec, ttsSec);
        var key = sev switch
        {
            VoiceStageTimings.Severity.Error => "ErrorBrush",
            VoiceStageTimings.Severity.Warn => "WarnBrush",
            _ => "AccentBrush",
        };
        StageDot.Fill = (Brush)FindResource(key);
        StageText.Foreground = (Brush)FindResource(
            sev == VoiceStageTimings.Severity.Normal ? "TextMutedBrush" : key);
        StageText.Text = text;
        var tip = VoiceStageTimings.Tooltip(sttSec, llmSec, ttsSec, source);
        VoiceStagePill.ToolTip = tip.Length > 0 ? tip + "\n(замер по UI-событиям окна)" : null;
        VoiceStagePill.Visibility = Visibility.Visible;
    }

    /// <summary>Прямая замена текста пилюли статуса (например «Переподключаюсь…
    /// (попытка 2)» от авто-reconnect) — промежуточный текст, который SetVisualState
    /// не умеет выразить. Следующий SetVisualState перезапишет её штатной строкой.</summary>
    public void SetStatusText(string text, string brushKey) => MarshalToUi(() =>
    {
        VoiceStateText.Text = text;
        VoiceStateText.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        StatePill.SetResourceReference(Border.BorderBrushProperty, brushKey);
    });

    /// <summary>
    /// Пилюля локального движка (Этап 2): хост вызывает при старте каскада и при смене
    /// активного TTS/STT-бэкенда (ILocalTtsManager.StatusChanged → Dispatcher).
    /// Строка приходит готовой («Qwen3-TTS 0.6B · CUDA» / «Silero 5.6 · CPU»);
    /// null/пусто — пилюля скрыта, режим Cloud Omni не меняется.
    /// </summary>
    public void SetLocalEngineStatus(string? description) => MarshalToUi(() =>
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            LocalEnginePill.Visibility = Visibility.Collapsed;
            return;
        }
        LocalEngineText.Text = description;
        LocalEnginePill.Visibility = Visibility.Visible;
        _tmLocalCascade = true; // локальный каскад STT→LLM→TTS — метка отчёта «Local»
    });

    /// <summary>
    /// Типизированная форма SetLocalEngineStatus: хост (TtsLifecycle) передаёт
    /// ILocalTtsManager.StatusChanged снимок; UI форматирует «DisplayName · backend · VRAM~n».
    /// Незагруженный движок помечается локализованной строкой L_Voice_LocalUnloaded;
    /// EstimatedVramMb — это оценка конфига (не замер), поэтому помечаем «~» через
    /// L_Voice_VramEstFmt. null — пилюля скрыта (Cloud Omni / движки ещё не выбраны).
    /// </summary>
    public void SetLocalEngineStatus(BrainstormBuddy.Voice.Tts.LocalTtsEngineStatus? status) => MarshalToUi(() =>
    {
        if (status == null)
        {
            SetLocalEngineStatus((string?)null);
            return;
        }
        var vram = status.EstimatedVramMb > 0
            ? $" · {string.Format(VoiceRes("L_Voice_VramEstFmt", "VRAM~{0} MB"), status.EstimatedVramMb)}"
            : "";
        var unloaded = status.IsLoaded
            ? ""
            : $" · {VoiceRes("L_Voice_LocalUnloaded", "unloaded")}";
        SetLocalEngineStatus($"{status.DisplayName} · {status.ActiveBackend}{vram}{unloaded}");
    });

    private string VoiceRes(string key, string fallback)
        => TryFindResource(key) as string ?? fallback;

    /// <summary>Все публичные API окна можно звать с любого потока: события
    /// контроллера/менеджеров приходят из фоновых потоков. InvokeAsync ставит
    /// апдейт в очередь диспетчера — порядок субтитров/состояний сохраняется,
    /// горячий STT-поток не блокируется; отменённый диспетчер гасит вызов.</summary>
    private void MarshalToUi(Action update)
    {
        if (Dispatcher.CheckAccess()) { update(); return; }
        try { _ = Dispatcher.InvokeAsync(update); }
        catch (System.Threading.Tasks.TaskCanceledException) { /* диспетчер завершён */ }
    }

    /// <summary>Сброс ленты субтитров к плейсхолдеру: пустой текст, гашение
    /// строки «предыдущая реплика» и очистка накопителя реплики.</summary>
    private void ResetSubtitles()
    {
        _turnActive = false;
        _turnFinal = false;
        _turnText.Clear();
        _turnTag = "";
        StopPrevFade();
        SubtitlePrevText.Text = "";
        SubtitlePrevText.Visibility = Visibility.Collapsed;
        SubtitleText.SetResourceReference(TextBlock.TextProperty, "L_Voice_SubtitleEmpty");
    }

    /// <summary>Уровни сигналов (0..1) для деформации сферы.</summary>
    public void SetLevels(double inputLevel, double outputLevel) => MarshalToUi(() =>
    {
        Sphere.InputLevel = inputLevel;
        Sphere.OutputLevel = outputLevel;
        // Конец фразы пользователя для STT-замера: последний «живой» mic-сигнал
        // в Listening (окно скрыто → сигналов нет, берём финал транскрипта).
        if (inputLevel > 0.02 && Sphere.VisualState == VoiceVisualState.Listening)
            _tmSpeechEndUtc = DateTime.UtcNow;
    });

    /// <summary>
    /// Строка расхода текущего разговора (токены + $/₽). Пустой text — скрыть
    /// пилюлю; tooltip — разбивка по модальностям и модель. Потокобезопасно.
    /// </summary>
    public void SetUsageLine(string? text, string? toolTip) => MarshalToUi(() =>
    {
        var show = !string.IsNullOrEmpty(text);
        UsagePill.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        UsageText.Text = text;
        UsagePill.ToolTip = toolTip;
    });

    /// <summary>
    /// Показать живые субтитры: лента из двух строк — предыдущая реплика уходит
    /// наверх приглушённой строкой и плавно затухает, текущая обновляется внизу
    /// с цветным тегом роли и переносится максимум в две строки.
    /// Дельты транспорта инкрементальные (см. VoiceTranscriptEvent), поэтому текст
    /// реплики копится; финал заменяет накопленное полным текстом. Смена роли или
    /// любой текст после финала считается новой репликой: старая строка архивируется
    /// (иначе два подряд final-результата одной роли сливались бы в одну строку).
    /// Устаревший головной текст срезается по границам предложений/слов —
    /// свежий хвост всегда виден целиком, без обрезки одной строкой.
    /// Пустой text — вернуть плейсхолдер и очистить историю строки.
    /// Системные реплики (VoiceTurnRole.System) пропускаются целиком — как в журнале
    /// (OnVoiceTurnCompleted): служебный текст не должен мелькать в ленте под тегом «Omni».
    /// </summary>
    public void ShowLiveSubtitle(VoiceTurnRole role, string text, bool isFinal) => MarshalToUi(() =>
    {
        if (role == VoiceTurnRole.System) return;

        if (string.IsNullOrWhiteSpace(text))
        {
            ResetSubtitles();
            return;
        }

        // Секундомеры стадий: финал реплики пользователя — потолок конца STT
        // (поглощает VAD-тишину); первая дельта ассистента — точка ответа LLM.
        var stageNow = DateTime.UtcNow;
        if (role == VoiceTurnRole.User && isFinal) _tmUserFinalUtc = stageNow;
        else if (role != VoiceTurnRole.User && _tmTurnActive && _tmFirstAssistUtc == default)
            _tmFirstAssistUtc = stageNow;

        // Новая реплика: другая роль или ЛЮБОЙ текст после финала (и дельта,
        // и финал следующей реплики) — прежняя строка уходит наверх и гаснет;
        // та, что была наверху, заменяется.
        bool newTurn = _turnActive && (_turnRole != role || _turnFinal);
        if (newTurn)
        {
            ArchivePrevLine();
            _turnText.Clear();
        }

        // Надёжная проверка состояния, а не флаг: Text-сеттер (плейсхолдер
        // DynamicResource, переоценка локали) сводит Inlines к одному Run —
        // в этом случае переиспользуемые Run'ы нужно собрать заново.
        if (SubtitleText.Inlines.Count != 3)
        {
            // Одноразовая стилизация Run'ов (динамические ссылки живут сами).
            _subtitleTagRun.FontWeight = FontWeights.SemiBold;
            _subtitleTailRun.SetResourceReference(Run.ForegroundProperty, "TextDimBrush");
            SubtitleText.Inlines.Clear();
            SubtitleText.Inlines.Add(_subtitleTagRun);
            SubtitleText.Inlines.Add(_subtitleBodyRun);
            SubtitleText.Inlines.Add(_subtitleTailRun);
        }

        var tagKey = role == VoiceTurnRole.User ? "L_Voice_You" : "L_Voice_Omni";
        var tag = (TryFindResource(tagKey) as string
            ?? (role == VoiceTurnRole.User ? "You" : "Omni")) + ": ";
        _subtitleTagRun.Text = tag;
        _turnTag = tag;
        // Тег роли наследует цвета пилюли состояния: user — успех, ассистент — акцент.
        _subtitleTagRun.SetResourceReference(Run.ForegroundProperty,
            role == VoiceTurnRole.User ? "SuccessBrush" : "AccentBrush");

        if (isFinal)
        {
            // Финал несёт полный текст реплики — заменяем накопленные дельты.
            _turnText.Clear();
            _turnText.Append(text.Trim());
        }
        else
        {
            AppendTurnText(text);
        }

        _subtitleBodyRun.Text = SubtitleTail(_turnText.ToString());
        _subtitleTailRun.Text = isFinal ? "" : " …";

        _turnRole = role;
        _turnActive = true;
        _turnFinal = isFinal;
    });

    /// <summary>
    /// Добавить инкрементальную дельту к накопленной реплике. На стыке без
    /// пробелов/пунктуации вставляем пробел; если транспорт прислал кумулятивный
    /// снимок (текст уже начинается с накопленного) — принимаем его целиком.
    /// </summary>
    private void AppendTurnText(string delta)
    {
        if (delta.Length == 0) return;
        if (_turnText.Length > 0 && delta.StartsWith(_turnText.ToString(), StringComparison.Ordinal))
        {
            _turnText.Clear();
            _turnText.Append(delta);
            return;
        }
        if (_turnText.Length > 0 && !char.IsWhiteSpace(delta[0]))
        {
            char last = _turnText[_turnText.Length - 1];
            if (!char.IsWhiteSpace(last) && last != '-' && delta[0] != '-' && !char.IsPunctuation(delta[0]))
                _turnText.Append(' ');
        }
        _turnText.Append(delta);
    }

    /// <summary>Хвост реплики под бюджет двух строк: срез по границе предложения
    /// (устаревшие предложения отпадают), иначе по границе слова с маркером «… ».
    /// Бюджет считается от фактической ширины строки и размера шрифта.</summary>
    private string SubtitleTail(string full)
    {
        var w = SubtitleText.ActualWidth;
        if (w < 40) w = 340;
        var fontSize = SubtitleText.FontSize;
        var charsPerLine = Math.Max(20, (int)(w / Math.Max(6.0, fontSize * 0.58)));
        var budget = Math.Clamp(charsPerLine * 2, 60, 260);
        if (full.Length <= budget) return full;
        var lower = full.Length - budget;
        // Самая ранняя граница предложения внутри бюджета → максимально длинный хвост.
        for (var i = Math.Max(0, lower - 1); i < full.Length - 1; i++)
        {
            var c = full[i];
            if ((c == '.' || c == '!' || c == '?' || c == '…') && char.IsWhiteSpace(full[i + 1]))
                return full[(i + 1)..].TrimStart();
        }
        // Границы предложения нет — последний пробел в пределах бюджета.
        var cut = full.LastIndexOf(' ', full.Length - 1, budget);
        return cut > 0 ? "… " + full[(cut + 1)..] : "… " + full[lower..];
    }

    /// <summary>Прежняя реплика уходит наверх (тот же обрезанный хвост + тег)
    /// и плавно гаснет: через секунду стартует затухание, по завершении строка
    /// скрывается. Новая архивация до окончания затухания заменяет текст и
    /// перезапускает таймер.</summary>
    private void ArchivePrevLine()
    {
        StopPrevFade();
        // Нечего архивировать (пусто или одни пробелы) — убираем строку,
        // чтобы не остался голый тег/замороженный текст.
        var prevText = _turnText.ToString().Trim();
        if (prevText.Length == 0)
        {
            SubtitlePrevText.Visibility = Visibility.Collapsed;
            SubtitlePrevText.Text = "";
            return;
        }
        SubtitlePrevText.Text = _turnTag + SubtitleTail(prevText);
        SubtitlePrevText.Visibility = Visibility.Visible;
        _prevFadeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.0) };
        _prevFadeTimer.Tick += OnPrevFadeTick;
        _prevFadeTimer.Start();
    }

    private void OnPrevFadeTick(object? sender, EventArgs e)
    {
        _prevFadeTimer?.Stop();
        var anim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(700))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) =>
        {
            SubtitlePrevText.BeginAnimation(UIElement.OpacityProperty, null);
            SubtitlePrevText.Visibility = Visibility.Collapsed;
            SubtitlePrevText.Opacity = 1;
            SubtitlePrevText.Text = "";
        };
        SubtitlePrevText.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    private void StopPrevFade()
    {
        if (_prevFadeTimer != null)
        {
            _prevFadeTimer.Stop();
            _prevFadeTimer.Tick -= OnPrevFadeTick;
            _prevFadeTimer = null;
        }
        SubtitlePrevText.BeginAnimation(UIElement.OpacityProperty, null);
        SubtitlePrevText.Opacity = 1;
        // Частично затухшая строка не должна переживать Hide() → повторный Show():
        // анимация снята, но Visibility остаётся Visible — на экране «призрак».
        SubtitlePrevText.Visibility = Visibility.Collapsed;
        SubtitlePrevText.Text = "";
    }

    /// <summary>Бейдж фоновых задач: 0 — скрыть, >0 — показать счётчик.</summary>
    public void SetBackgroundJobs(int count) => MarshalToUi(() =>
    {
        if (count <= 0)
        {
            JobsBadge.Visibility = Visibility.Collapsed;
            return;
        }
        JobsBadgeText.Text = $"LLM ×{count}";
        JobsBadge.Visibility = Visibility.Visible;
    });

    /// <summary>Показать баннер ошибки с текстом; null — скрыть.</summary>
    public void ShowError(string? message) => MarshalToUi(() =>
    {
        _errorShown = !string.IsNullOrEmpty(message);
        if (!_errorShown)
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
            return;
        }
        ErrorText.Text = message!;
        // В pet-режиме баннер не показываем: всплывёт при развороте окна.
        ErrorBanner.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;
    });

    /// <summary>Обновить визуал кнопки Mic после внешнего переключения mute.</summary>
    public void SetMicMuted(bool muted) => MarshalToUi(() =>
    {
        _micMuted = muted;
        UpdateMicVisual();
    });

    /// <summary>Обновить визуал Loopback после внешней смены режима.</summary>
    public void SetListenMode(VoiceInputListenMode mode) => MarshalToUi(() =>
    {
        _loopbackActive = mode == VoiceInputListenMode.MicAndMeetingAudio;
        UpdateLoopbackVisual();
    });

    // ---- Внутреннее ----

    /// <summary>Кольцо-состояние вокруг иконки (как SetStateRing в OverlayWindow —
    /// рамка x:Name="Bd" внутри шаблона кнопки).</summary>
    private void SetStateRing(Button btn, string? brushKey)
    {
        if (btn.Template.FindName("Bd", btn) is not Border bd) return;
        if (brushKey == null)
        {
            bd.ClearValue(Border.BorderBrushProperty);
            bd.ClearValue(Border.BorderThicknessProperty); // вернуть толщину шаблона (иконки: 1, шапка: 0)
        }
        else
        {
            bd.SetResourceReference(Border.BorderBrushProperty, brushKey);
            bd.BorderThickness = new Thickness(1.5);
        }
    }

    /// <summary>Tooltip + AutomationProperties.Name кнопки из строкового ресурса:
    /// SetResourceReference держит живую ссылку — смена локали обновит подсказку.</summary>
    private void SetButtonHint(Button btn, string key)
    {
        btn.SetResourceReference(ToolTipProperty, key);
        btn.SetResourceReference(
            System.Windows.Automation.AutomationProperties.NameProperty, key);
    }

    /// <summary>
    /// Pet-режим («свернуть до шапки»): от окна остаётся только 3D-голова — шапка,
    /// субтитры, баннер ошибки и нижняя панель скрываются, фон BgLayer уходит в
    /// почти невидимый #01 alpha (невидим, но хит-тестится: полностью прозрачный
    /// AllowsTransparency-корень не ловит drag/hover/клики). Голова занимает всё
    /// окно ~260×260, тащится по столу курсором и растягивается краями в пределах
    /// 140..520 (CanResizeWithGrip сохранён — resize grip на прозрачном окне это
    /// угол-наведение); двойной клик разворачивает обратно. Размеры/пределы окна
    /// сохраняем перед свёрткой и возвращаем на развороте — иначе MinHeight=460
    /// и MaxWidth=∞ не дали бы ни сжаться, ни восстановиться.
    /// </summary>
    private void SetCollapsed(bool collapsed)
    {
        if (_collapsed == collapsed) return;
        _collapsed = collapsed;
        if (collapsed)
        {
            // Геометрию снимаем ДО любых присваиваний размеров.
            _expandedWidth = ActualWidth > 0 ? ActualWidth : Width;
            _expandedHeight = ActualHeight > 0 ? ActualHeight : Height;
            _expandedMinWidth = MinWidth;
            _expandedMinHeight = MinHeight;
            _expandedMaxWidth = MaxWidth;
            _expandedMaxHeight = MaxHeight;
            _expandedResizeMode = ResizeMode;

            HeaderPanel.Visibility = Visibility.Collapsed;
            SubtitleStrip.Visibility = Visibility.Collapsed;
            BottomBar.Visibility = Visibility.Collapsed;
            ErrorBanner.Visibility = Visibility.Collapsed;
            SphereRow.MinHeight = 0;
            SphereRow.Height = new GridLength(1, GridUnitType.Star);
            Sphere.Margin = new Thickness(0);

            BgLayer.Background = PetHitTestBrush;
            BgLayer.ClearValue(Border.BorderBrushProperty);
            BgLayer.BorderThickness = new Thickness(0);
            BgLayer.CornerRadius = new CornerRadius(0);
            BgLayer.Cursor = System.Windows.Input.Cursors.Hand;
            BgLayer.SetResourceReference(FrameworkElement.ToolTipProperty, "L_Voice_Expand");

            // MaxWidth ставим до MinWidth и до Width: выставление MinWidth
            // принудительно поднимает Width, старый MaxWidth=520 к этому моменту
            // уже шире.
            MaxWidth = PetMaxSize;
            MaxHeight = PetMaxSize;
            MinWidth = PetMinSize;
            MinHeight = PetMinSize;
            SizeToContent = System.Windows.SizeToContent.Manual;
            ResizeMode = System.Windows.ResizeMode.CanResizeWithGrip;
            // Голова встаёт по центру прежнего окна; край экрана подтягиваем
            // той же кламп-формулой, что и WindowGeometryHelper.
            Left = ClampToScreenAxis(Left + (_expandedWidth - PetSize) / 2, PetSize,
                SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenWidth);
            Top = ClampToScreenAxis(Top + (_expandedHeight - PetSize) / 2, PetSize,
                SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenHeight);
            Width = PetSize;
            Height = PetSize;
        }
        else
        {
            SizeToContent = System.Windows.SizeToContent.Manual;
            MinWidth = _expandedMinWidth;
            MinHeight = _expandedMinHeight;
            MaxWidth = _expandedMaxWidth;
            MaxHeight = _expandedMaxHeight;
            ResizeMode = _expandedResizeMode;

            BgLayer.SetResourceReference(Border.BackgroundProperty, "PanelBrush");
            BgLayer.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            BgLayer.BorderThickness = new Thickness(1);
            BgLayer.CornerRadius = new CornerRadius(16);
            BgLayer.ClearValue(FrameworkElement.CursorProperty);
            BgLayer.ClearValue(FrameworkElement.ToolTipProperty);

            HeaderPanel.Visibility = Visibility.Visible;
            SphereRow.Height = new GridLength(1, GridUnitType.Star);
            SphereRow.MinHeight = 150;
            Sphere.Margin = new Thickness(8);
            SubtitleStrip.Visibility = _config is { ShowLiveSubtitles: false }
                ? Visibility.Collapsed : Visibility.Visible;
            if (_errorShown) ErrorBanner.Visibility = Visibility.Visible;
            BottomBar.Visibility = Visibility.Visible;

            // Размеры ставим до позиции: кламп нужен по финальной геометрии.
            // Высоту/ширину ставим до MinHeight/MinWidth — иначе окно на
            // мгновение прыгает к минимальному.
            if (_expandedHeight >= _expandedMinHeight) Height = _expandedHeight;
            if (_expandedWidth >= _expandedMinWidth) Width = _expandedWidth;
            Left = ClampToScreenAxis(Left, Width,
                SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenWidth);
            Top = ClampToScreenAxis(Top, Height,
                SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenHeight);
        }
        Sphere.IsPetMode = collapsed;
        UpdateCollapseVisual();
        PetModeChanged?.Invoke(collapsed);
    }

    /// <summary>Подтянуть координату в границы виртуального экрана по одной оси
    /// (формула та же, что в WindowGeometryHelper.TryGetRestoreRect): pet около
    /// края не должен «потерять» развёрнутое окно за монитором.</summary>
    private static double ClampToScreenAxis(double value, double size, double axisStart, double axisLength)
        => Math.Clamp(value, axisStart, Math.Max(axisStart, axisStart + axisLength - size));

    private void UpdateCollapseVisual()
    {
        PressedIconSwap.UpdateKey(CollapseButton,
            _collapsed ? "IconRestore" : "IconMinimize");
        SetButtonHint(CollapseButton, _collapsed ? "L_Voice_Expand" : "L_Voice_Collapse");
    }

    private void OnCollapseClick(object sender, RoutedEventArgs e)
        => SetCollapsed(!_collapsed);

    private void UpdateMicVisual()
    {
        PressedIconSwap.UpdateKey(MicButton,
            _micMuted ? "IconMicOff" : "IconMic");
        SetStateRing(MicButton, _micMuted ? "ErrorBrush" : null);
        SetButtonHint(MicButton, _micMuted ? "L_Voice_UnmuteMic" : "L_Voice_MuteMic");
    }

    private void UpdateLoopbackVisual()
    {
        PressedIconSwap.UpdateKey(LoopbackButton,
            _loopbackActive ? "IconSpeaker" : "IconSpeakerOff");
        SetStateRing(LoopbackButton, _loopbackActive ? "SuccessBrush" : null);
        SetButtonHint(LoopbackButton, "L_Voice_ToggleLoopback");
    }

    /// <summary>
    /// Стелс-режим захвата: captureVisible=false → WDA_EXCLUDEFROMCAPTURE.
    /// persist=true пишет в конфиг сразу (клик по кнопке), false — только применение.
    /// </summary>
    private void SetCaptureVisible(bool visible, bool persist)
    {
        _captureVisible = visible;
        if (IsLoaded)
        {
            if (visible) WindowHelper.RemoveExcludeFromCapture(this);
            else WindowHelper.ApplyExcludeFromCapture(this);
        }
        SetStateRing(StealthButton, visible ? "WarnBrush" : null);
        SetButtonHint(StealthButton, visible ? "L_Voice_PrivacyOn" : "L_Voice_PrivacyTooltip");
        if (persist && _config != null)
        {
            _config.HiddenFromCapture = !visible;
            App.Current.SaveConfigSafe();
        }
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { /* окно могло уйти из-под курсора */ }
            SaveGeometry();
        }
    }

    private bool _petDragArmed;
    private System.Windows.Point _petPressPos;

    private void OnPetAreaMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_collapsed) return;
        if (e.ClickCount == 2)
        {
            _petDragArmed = false;
            SetCollapsed(false);
            return;
        }
        if (e.ClickCount == 1 && e.ButtonState == MouseButtonState.Pressed)
        {
            // DragMove сразу по MouseDown запускает модальный SC_MOVE-цикл и
            // съедает второй клик — ClickCount=2 никогда не доходит, разворот
            // не работает. Взводим drag и стартуем его только после порога.
            _petDragArmed = true;
            _petPressPos = e.GetPosition(this);
        }
    }

    private void OnPetAreaMouseMove(object sender, MouseEventArgs e)
    {
        if (!_petDragArmed) return;
        if (e.LeftButton != MouseButtonState.Pressed || !_collapsed)
        {
            _petDragArmed = false;
            return;
        }
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _petPressPos.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(p.Y - _petPressPos.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        _petDragArmed = false;
        try { DragMove(); } catch { /* окно могло уйти из-под курсора */ }
        SaveGeometry();
    }

    private void OnPetAreaMouseUp(object sender, MouseButtonEventArgs e)
        => _petDragArmed = false;

    private void SaveGeometry()
    {
        if (_config?.Window == null) return;
        if (_collapsed)
        {
            SaveCollapsedGeometry();
            return;
        }
        if (WindowGeometryHelper.TryCapture(this, _config.Window, MinWidth, MinHeight))
            App.Current.SaveConfigSafe();
    }

    /// <summary>
    /// Pet-режим: Window.Width/Height — размер головы (140..520), TryCapture их
    /// отбросил бы и конфиг потерялся. Сохраняем позицию окна и последние
    /// развёрнутые размеры (_expandedWidth/_expandedHeight; если их нет —
    /// последняя валидная геометрия из конфига).
    /// </summary>
    private void SaveCollapsedGeometry()
    {
        double left = Left, top = Top;
        double width = _expandedWidth, height = _expandedHeight;
        if (!double.IsFinite(left) || !double.IsFinite(top)) return;
        if (!double.IsFinite(width) || width < _expandedMinWidth)
            width = _config?.Window?.Width ?? 0;
        if (!double.IsFinite(height) || height < _expandedMinHeight)
            height = _config?.Window?.Height ?? 0;
        if (!double.IsFinite(width) || width < _expandedMinWidth ||
            !double.IsFinite(height) || height < _expandedMinHeight) return;

        // Та же проверка «окно не потеряно за экраном», что и в WindowGeometryHelper.TryCapture.
        var screen = new Rect(SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
        if (screen.IsEmpty || screen.Width <= 0 || screen.Height <= 0) return;
        var visible = Rect.Intersect(new Rect(left, top, width, height), screen);
        if (visible.IsEmpty || visible.Width < 96 || visible.Height < 40) return;

        _config!.Window.Set(left, top, width, height);
        App.Current.SaveConfigSafe();
    }

    private void OnStealthClick(object sender, RoutedEventArgs e)
        => SetCaptureVisible(!_captureVisible, persist: true);

    private void OnMicClick(object sender, RoutedEventArgs e)
        => MicMuteToggled?.Invoke(!_micMuted);

    private void OnLoopbackClick(object sender, RoutedEventArgs e)
        => ListenModeToggled?.Invoke(
            _loopbackActive ? VoiceInputListenMode.MicOnly : VoiceInputListenMode.MicAndMeetingAudio);

    private void OnInterruptClick(object sender, RoutedEventArgs e)
        => InterruptRequested?.Invoke();

    private void OnSettingsClick(object sender, RoutedEventArgs e)
        => OpenVoiceSettingsRequested?.Invoke();

    private void OnReconnectClick(object sender, RoutedEventArgs e)
        => ReconnectRequested?.Invoke();

    /// <summary>Отдельная команда скрытия сохраняет работающую сессию.</summary>
    private void OnHideWindowClick(object sender, RoutedEventArgs e) => Hide();

    /// <summary>Крестик шапки завершает сессию, как нижняя кнопка.</summary>
    private void OnHeaderCloseClick(object sender, RoutedEventArgs e)
        => SessionClosedByUser?.Invoke();

    /// <summary>Close в нижней панели — пользователь явно завершает голосовую сессию.</summary>
    private void OnBottomCloseClick(object sender, RoutedEventArgs e)
        => SessionClosedByUser?.Invoke();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Стелс-атрибут применяем к готовому HWND; конфиг уже мог быть загружен ApplyConfig.
        if (!_captureVisible) WindowHelper.ApplyExcludeFromCapture(this);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        SaveGeometry();
        base.OnClosing(e);
    }

    /// <summary>
    /// Контракт закрытия (как OverlayWindow.OnClosed): DispatcherTimer затухания
    /// предыдущей реплики и CompositionTarget.Rendering сферы гасим явно — окно
    /// при выходе приложения умирает вместе с диспетчером без гарантии Unloaded,
    /// иначе тик/рендер-кадр может прийти в разрушенное состояние.
    /// </summary>
    protected override void OnClosed(EventArgs e)
    {
        StopPrevFade();
        ResetSubtitles();
        ClearParticlePresentation();
        Sphere.StopRendering();
        base.OnClosed(e);
    }
}
