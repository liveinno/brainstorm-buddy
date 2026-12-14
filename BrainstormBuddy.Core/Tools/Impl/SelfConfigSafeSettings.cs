using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using BrainstormBuddy.Config;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>Вид значения безопасной настройки: bool | int | double | enum | строка.</summary>
public enum SelfConfigSettingKind
{
    Bool,
    Int,
    Number,
    Choice,
    Text,
}

/// <summary>
/// BB-263: спецификация ОДНОЙ безопасной пользовательской настройки, которую
/// ассистент может читать (settings_read) и менять (settings_update_safe).
/// Key — канонический snake_case-ключ инструмента; CatalogId — стабильный id
/// SettingsCatalog для deeplink'а buddy://settings/&lt;CatalogId&gt;. Значений
/// здесь нет — только домен валидации и навигационная привязка.
/// </summary>
public sealed record SelfConfigSettingSpec(
    string Key,
    string CatalogId,
    SelfConfigSettingKind Kind,
    double Min,
    double Max,
    IReadOnlyList<string>? Allowed,
    int MaxLen)
{
    /// <summary>Локализуемая ссылка на точный контрол настройки.</summary>
    public string Link => SelfConfigSecurityPolicy.SettingsLinkPrefix + CatalogId;
    public string ValueDomain => Kind switch
    {
        SelfConfigSettingKind.Bool => "true | false",
        SelfConfigSettingKind.Choice => string.Join(" | ", Allowed!),
        SelfConfigSettingKind.Text => $"string (1..{MaxLen} chars)",
        _ => FormattableString.Invariant($"{Kind}: {Min}..{Max}"),
    };
    internal SafeConfigField Field { get; init; } = null!;

    public string Read(AppConfig config)
    {
        var v = Field.Get(config);
        return Key switch
        {
            "router_mode" => v is true ? "pinned" : "auto",
            "theme" => Equals(v, "LightTheme") ? "light" : "dark",
            "telegram_format" => v?.ToString()?.ToLowerInvariant() ?? "rich",
            _ => v switch { bool b => b ? "true" : "false", double n => n.ToString("R", CultureInfo.InvariantCulture),
                _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "" },
        };
    }

    internal object? StorageValue(string value) => Key switch
    {
        "router_mode" => value == "pinned",
        "theme" => value == "light" ? "LightTheme" : "HackerTheme",
        "telegram_format" => value switch { "html" => "HTML", "markdownv2" => "MarkdownV2", "plain" => "Plain", _ => "Rich" },
        "voice_local_reasoning" when value.Length == 0 => null,
        _ => Kind switch { SelfConfigSettingKind.Bool => value == "true", SelfConfigSettingKind.Int => int.Parse(value, CultureInfo.InvariantCulture),
            SelfConfigSettingKind.Number => double.Parse(value, CultureInfo.InvariantCulture), _ => value },
    };
}

/// <summary>
/// BB-263: единый реестр безопасных ключей + чистая валидация значений.
/// Разделяется инструментом (pre-flight до вызова хоста, all-or-nothing) и
/// хостом (defense-in-depth на повторной проверке перед записью в конфиг).
/// Расширение белого списка = добавление спецификации сюда + чтение/запись
/// значения в AppSelfConfigHost — никаких сырых ключей в обход реестра.
/// </summary>
public static class SelfConfigSafeSettings
{
    private static readonly SelfConfigSettingSpec[] _specs =
    {
        // ---- главный оверлей / общие ----
        C("theme", "ui.theme", c => c.Ui.Theme, "dark", "light"),
        C("language", "ui.language", c => c.Ui.Language, "ru", "en"),
        C("router_mode", "control.spacepinnedfield", c => c.Memory.SpacePinned, "auto", "pinned"),
        N("window_opacity", "ui.opacity", c => c.Ui.WindowOpacity, 0.2, 1.0),
        C("window_position", "ui.position", c => c.Ui.WindowPosition, "TopLeft", "TopRight", "BottomLeft", "BottomRight", "Center", "Custom"),
        B("remember_window_geometry", "ui.remembergeometry", c => c.Ui.RememberWindowGeometry),
        B("click_through", "ui.clickthrough", c => c.Ui.ClickThrough),
        B("show_compatibility_border", "ui.compatibilityborder", c => c.Ui.ShowCompatibilityBorder),
        I("font_size", "ui.fontsize", c => c.Ui.FontSize, 10, 22),
        I("answer_collapse_lines", "ui.answercollapselines", c => c.Ui.AnswerCollapseLines, 0, 2000),
        B("show_timing_line", "ui.timings", c => c.Ui.ShowTimingLine),
        B("show_question_timings", "ui.questiontimings", c => c.Ui.ShowQuestionTimingLine),
        B("show_session_stats", "ui.sessionstats", c => c.Ui.ShowSessionStats),
        B("show_meeting_sources", "ui.meetingsources", c => c.Ui.ShowMeetingSources),
        B("engineer_mode", "ui.engineermode", c => c.Ui.EngineerMode),
        B("show_voice_timings", "ui.voicetimings", c => c.Ui.ShowVoiceStageTimings),
        B("always_on_top", "ui.alwaysontop", c => c.Ui.AlwaysOnTop),
        N("message_gap", "ui.messagegap", c => c.Ui.MessageGap, 0, 40),
        N("bubble_padding", "control.bubblepaddingslider", c => c.Ui.BubblePadding, 0, 40),
        B("hide_tray_icon", "control.hidetrayiconfield", c => c.Ui.HideTrayIcon),

        // ---- караоке ----
        B("karaoke_enabled", "karaoke.enabled", c => c.Karaoke.Enabled),
        C("karaoke_position", "karaoke.position", c => c.Karaoke.Position, "Bottom", "Top", "Left", "Right"),
        N("karaoke_font_size", "karaoke.fontsize", c => c.Karaoke.FontSize, 12, 64),
        I("karaoke_max_lines", "karaoke.maxlines", c => c.Karaoke.MaxLines, 1, 30),
        N("karaoke_opacity", "control.karaokeopacityslider", c => c.Karaoke.Opacity, 0.25, 1.0),
        N("karaoke_background_opacity", "control.karaokebgopacityslider", c => c.Karaoke.BackgroundOpacity, 0.0, 1.0),
        B("karaoke_show_background", "control.karaokeshowbackgroundfield", c => c.Karaoke.ShowBackground),
        B("karaoke_word_wrap", "control.karaokewordwrapfield", c => c.Karaoke.WordWrap),
        B("karaoke_show_answers", "control.karaokeshowanswersfield", c => c.Karaoke.ShowAnswers),
        B("karaoke_show_questions", "control.karaokeshowquestionsfield", c => c.Karaoke.ShowQuestions),
        B("karaoke_show_user_lines", "control.karaokeshowuserlinesfield", c => c.Karaoke.ShowUserLines),
        B("karaoke_history_fade", "control.karaokehistoryfadefield", c => c.Karaoke.HistoryFade),
        N("karaoke_min_history_opacity", "control.karaokeminhistoryopacityslider", c => c.Karaoke.MinHistoryOpacity, 0.0, 1.0),
        I("karaoke_history_lines", "control.karaokehistorylinecountslider", c => c.Karaoke.HistoryLineCount, 1, 6),
        B("karaoke_age_color_fade", "control.karaokeagecolorfadefield", c => c.Karaoke.AgeColorFade),
        B("karaoke_show_marker", "control.karaokeshowmarkerfield", c => c.Karaoke.ShowMarker),
        B("karaoke_click_through", "control.karaokeclickthroughfield", c => c.Karaoke.ClickThrough),
        C("karaoke_text_align", "control.karaoketextalignmentfield", c => c.Karaoke.TextAlignment, "Left", "Center"),
        I("karaoke_margin_px", "control.karaokemarginslider", c => c.Karaoke.MarginPx, 0, 200),
        I("karaoke_slide_ms", "control.karaokeslideslider", c => c.Karaoke.SlideDurationMs, 100, 2000),
        I("karaoke_fade_ms", "control.karaokefadeslider", c => c.Karaoke.FadeDurationMs, 100, 2000),
        I("karaoke_width_pct", "control.karaokewidthslider", c => c.Karaoke.WidthPct, 20, 100),
        I("karaoke_inner_padding", "control.karaokepaddingslider", c => c.Karaoke.InnerPadding, 0, 80),
        C("karaoke_content_anchor", "control.karaokecontentanchorfield", c => c.Karaoke.ContentAnchor, "Bottom", "Top"),
        B("karaoke_text_shadow", "control.karaoketextshadowfield", c => c.Karaoke.TextShadow),
        I("karaoke_height_pct", "control.karaokeheightslider", c => c.Karaoke.HeightPct, 0, 100),

        // ---- голосовой режим: отображение и предпочтения ----
        C("voice_listen_mode", "voice.listenmode", c => c.Voice.ListenMode, "mic_only", "mic_and_loopback"),
        B("voice_loop_gate", "voice.loopgate", c => c.Voice.LoopbackGateEnabled),
        I("voice_loop_gate_tail_ms", "control.voicelooptailslider", c => c.Voice.LoopbackGateTailMs, 0, 1000),
        B("voice_barge_in", "voice.bargein", c => c.Voice.BargeInEnabled),
        B("voice_dsp", "voice.dsp", c => c.Voice.VoiceCaptureDspEnabled),
        B("voice_subtitles", "voice.subtitles", c => c.Voice.ShowLiveSubtitles),
        N("voice_window_opacity", "voice.windowopacity", c => c.Voice.WindowOpacity, 0.25, 1.0),
        C("voice_particle_mode", "voice.particlemode", c => c.Voice.ParticleMode, "classic", "mixed", "symbols"),
        C("voice_face_theme", "voice.facetheme", c => c.Voice.FaceTheme, "auto", "gray", "dark", "light", "cyan"),
        C("voice_transport", "voice.transport", c => c.Voice.TransportMode, "cloud-omni", "local-cascade"),
        I("voice_context_budget", "voice.ctxbudget", c => c.Voice.ContextBudgetTokens, 500, 32000),
        C("voice_delegation_mode", "voice.delegation", c => c.Voice.DelegationMode, "strict", "balanced", "custom"),
        T("voice_voice_name", "voice.name", c => c.Voice.VoiceName, 64),
        B("voice_startup_memory", "voice.startupmemory", c => c.Voice.LoadStartupMemory),
        I("voice_startup_facts", "control.voicefactsslider", c => c.Voice.StartupMemoryFactsCount, 0, 50),
        I("voice_startup_meetings", "control.voicemeetingsslider", c => c.Voice.StartupRecentMeetingsCount, 0, 20),
        B("voice_auto_summary", "control.voiceautosummarycheck", c => c.Voice.AutoSummaryAndTitle),
        N("voice_barge_rms", "control.voicebargermsslider", c => c.Voice.BargeInRmsThreshold, 0.005, 0.15),
        I("voice_barge_min_ms", "control.voicebargeminmsslider", c => c.Voice.BargeInMinSpeechMs, 20, 200),
        I("voice_local_endpoint_ms", "voicel.endpointms", c => c.Voice.Local.EndpointSilenceMs, 300, 2000),
        B("tts_unload_on_close", "voicel.lifecycle", c => c.Voice.Local.UnloadModelsOnClose),
        I("tts_idle_minutes", "control.voicelocalttsidleslider", c => c.Voice.Local.UnloadIdleMinutes, 0, 60),
        N("voice_cost_rub_per_usd", "control.voicerubratebox", c => c.Voice.CostRubPerUsd, 0.01, 100000),

        // ---- локальный голосовой каскад ----
        C("tts_voice", "control.voicelocalttssilerospeakercombo", c => c.Voice.Local.SileroSpeaker, "xenia", "kseniya", "baya", "aidar", "eugene"),
        N("tts_speed", "voicel.speed", c => c.Voice.Local.SpeechSpeed, 0.5, 2.0),
        C("voice_local_reasoning", "voicel.reasoningeffort", c => c.Voice.Local.LocalVoiceLlmReasoningEffort, "", "none", "minimal", "low", "medium", "high"),

        // ---- LLM / бюджеты чатового цикла ----
        I("max_response_tokens", "llm.maxtokens", c => c.Advanced.MaxResponseTokens, 50, 32768),
        I("history_size", "llm.history", c => c.Advanced.HistorySize, 2, 20),
        B("merge_mic_loopback", "llm.mergemicloopback", c => c.Advanced.MergeMicLoopback),
        B("stream_llm", "llm.stream", c => c.Advanced.StreamLlmAnswers),
        I("chat_max_steps", "mcp.chatmaxsteps", c => c.Mcp.ChatMaxSteps, 0, 500),
        I("chat_max_seconds", "mcp.chatmaxactiveseconds", c => c.Mcp.ChatMaxActiveSeconds, 0, 86400),
        I("chat_max_tokens", "mcp.chatmaxtokens", c => c.Mcp.ChatMaxTokens, 0, 100000000),

        // ---- лимиты файловых инструментов (только объём выдачи, не права) ----
        I("file_read_max_lines", "voice.filereadmaxlines", c => c.BuddyTools.FileReadMaxLines, 0, 100000),
        I("file_grep_max_matches", "voice.filegrepmaxmatches", c => c.BuddyTools.FileGrepMaxMatches, 0, 100000),
        I("file_grep_max_files", "voice.filegrepmaxfiles", c => c.BuddyTools.FileGrepMaxFiles, 0, 100000),

        // ---- экран OCR ----
        B("ocr_enabled", "control.screenocrenabledfield", c => c.ScreenOcr.Enabled),
        B("ocr_auto_watch", "control.screenocrautowatchfield", c => c.ScreenOcr.AutoWatchEnabled),
        B("ocr_status_indicator", "control.screenocrshowindicatorfield", c => c.ScreenOcr.ShowStatusIndicator),
        B("ocr_auto_answer", "ocr.autoanswer", c => c.ScreenOcr.AutoAnswer),
        C("ocr_engine", "ocr.engine", c => c.ScreenOcr.Engine, "tesseract", "windows"),
        I("ocr_interval_ms", "ocr.interval", c => c.ScreenOcr.PollIntervalMs, 500, 10000),
        N("ocr_threshold", "ocr.threshold", c => c.ScreenOcr.ChangeThreshold, 0.1, 0.95),

        // ---- аудио нарезка ----
        C("audio_endpoint_mode", "audio.endpoint", c => c.Audio.EndpointMode, "manual", "adaptive", "semantic"),
        N("audio_silence_seconds", "control.silencethresholdmsfield", c => c.Audio.SilenceSeconds, 0.5, 2.5),
        N("audio_rms_threshold", "audio.rms", c => c.Audio.RmsThreshold, 0.001, 0.1),
        I("audio_pre_roll_ms", "control.prerollmsuifield", c => c.Audio.PreRollMs, 100, 1000),
        I("audio_post_roll_ms", "control.postrollmsuifield", c => c.Audio.PostRollMs, 100, 500),
        I("audio_min_speech_ms", "control.minspeechmsuifield", c => c.Audio.MinSpeechMs, 200, 1500),
        I("audio_vad_mode", "control.vadmodecombo", c => c.Audio.VadMode, 0, 3),
        B("auto_calibrate_threshold", "control.autocalibratethresholdfield", c => c.Audio.AutoCalibrateThreshold),

        // ---- память / telegram формат ----
        B("memory_enabled", "memory.enabled", c => c.Memory.Enabled),
        B("auto_recall", "control.memoryautorecallfield", c => c.Memory.AutoRecall),
        B("skip_precall_brief_text_chat", "control.skipprecallbrieffortextchatfield", c => c.Memory.SkipPreCallBriefForTextChat),
        C("telegram_format", "telegram.parsemode", c => c.Telegram.ParseMode, "rich", "html", "markdownv2", "plain"),
    };

    private static readonly Dictionary<string, SelfConfigSettingSpec> _byKey =
        _specs.ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, SelfConfigSettingSpec> _byCatalogId =
        _specs.ToDictionary(s => s.CatalogId, StringComparer.OrdinalIgnoreCase);

    /// <summary>Все спецификации в стабильном порядке объявления.</summary>
    public static IReadOnlyList<SelfConfigSettingSpec> All => _specs;

    private static SelfConfigSettingSpec B(string key, string id, Expression<Func<AppConfig, bool>> field)
        => new(key, id, SelfConfigSettingKind.Bool, 0, 0, null, 16) { Field = SafeConfigField.For(field) };

    private static SelfConfigSettingSpec I(string key, string id, Expression<Func<AppConfig, int>> field, int min, int max)
        => new(key, id, SelfConfigSettingKind.Int, min, max, null, 16) { Field = SafeConfigField.For(field) };

    private static SelfConfigSettingSpec N(string key, string id, Expression<Func<AppConfig, double>> field, double min, double max)
        => new(key, id, SelfConfigSettingKind.Number, min, max, null, 32) { Field = SafeConfigField.For(field) };

    private static SelfConfigSettingSpec C<T>(string key, string id, Expression<Func<AppConfig, T>> field, params string[] allowed)
        => new(key, id, SelfConfigSettingKind.Choice, 0, 0, allowed, 128) { Field = SafeConfigField.For(field) };

    private static SelfConfigSettingSpec T(string key, string id, Expression<Func<AppConfig, string>> field, int maxLen)
        => new(key, id, SelfConfigSettingKind.Text, 0, 0, null, maxLen) { Field = SafeConfigField.For(field) };

    /// <summary>Канонический ключ по входу модели: snake_key ИЛИ CatalogId
    /// ("karaoke_font_size" ≡ "karaoke.fontsize"). null — неизвестно.</summary>
    public static string? ResolveKey(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
            return null;
        var k = rawKey.Trim();
        if (_byKey.TryGetValue(k, out var direct))
            return direct.Key;
        return _byCatalogId.TryGetValue(k, out var spec) ? spec.Key : null;
    }

    /// <summary>Спецификация по каноническому ключу.</summary>
    public static SelfConfigSettingSpec? SpecFor(string key)
        => _byKey.TryGetValue(key, out var spec) ? spec : null;

    /// <summary>Валидация И нормализация значения до канонической строки
    /// (invariant double, "true"/"false", canonical choice casing).
    /// false + error — значение вне домена; ничего не применять.</summary>
    public static bool TryNormalizeValue(
        string key, string? raw, out string canonical, out string error)
    {
        canonical = "";
        error = "";
        if (!_byKey.TryGetValue(key, out var spec))
        {
            error = $"unknown setting '{key}'";
            return false;
        }
        var v = (raw ?? "").Trim();
        switch (spec.Kind)
        {
            case SelfConfigSettingKind.Bool:
                if (v.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                    v.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                    v.Equals("on", StringComparison.OrdinalIgnoreCase) || v == "1")
                { canonical = "true"; return true; }
                if (v.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                    v.Equals("no", StringComparison.OrdinalIgnoreCase) ||
                    v.Equals("off", StringComparison.OrdinalIgnoreCase) || v == "0")
                { canonical = "false"; return true; }
                error = $"{key} must be true/false";
                return false;

            case SelfConfigSettingKind.Int:
                if (!long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)
                    || i < spec.Min || i > spec.Max)
                {
                    error = $"{key} must be an integer between {(int)spec.Min} and {(int)spec.Max}";
                    return false;
                }
                canonical = i.ToString(CultureInfo.InvariantCulture);
                return true;

            case SelfConfigSettingKind.Number:
                if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    || !double.IsFinite(d) || d < spec.Min || d > spec.Max)
                {
                    error = $"{key} must be a number between {spec.Min.ToString("0.###", CultureInfo.InvariantCulture)}" +
                            $" and {spec.Max.ToString("0.###", CultureInfo.InvariantCulture)}";
                    return false;
                }
                canonical = d.ToString("R", CultureInfo.InvariantCulture);
                return true;

            case SelfConfigSettingKind.Choice:
                var hit = spec.Allowed?.FirstOrDefault(a =>
                    string.Equals(a, v, StringComparison.OrdinalIgnoreCase));
                if (hit == null)
                {
                    error = $"{key} must be one of: {string.Join(" | ", spec.Allowed ?? Array.Empty<string>())}";
                    return false;
                }
                canonical = hit;
                return true;

            case SelfConfigSettingKind.Text:
                if (v.Length == 0 || v.Length > spec.MaxLen)
                {
                    error = $"{key} must be 1..{spec.MaxLen} characters";
                    return false;
                }
                canonical = v;
                return true;

            default:
                error = $"unsupported setting kind for '{key}'";
                return false;
        }
    }
}
