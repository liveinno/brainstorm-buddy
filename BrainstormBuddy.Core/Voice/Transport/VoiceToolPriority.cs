using BrainstormBuddy.Voice.Tools;

namespace BrainstormBuddy.Voice.Transport;

/// <summary>
/// Приоритизация деклараций инструментов перед срезом под лимит шлюза
/// (AIMLAPI: 32 tools/functionDeclarations — проверено live-прогоном 2026-11-25).
/// Общий источник для OpenAiRealtimeProtocol (вкл. xAI-диалект) и
/// GeminiLiveProtocol: раньше приоритеты были дублированы и browser_* падал
/// в дефолтный хвост — при 40+ инструментах Omni терял весь браузерный набор.
/// BB-083: аудит по факту инцидента «медиаплеер на таскбаре» — при лимите 32 у Omni
/// выживал ТОЛЬКО desktop_open_folder: базовый набор управления окнами
/// (list_windows/inspect/window_activate/click/press_key) вытеснялся в хвост,
/// и модель спамила open_folder вместо делегирования. Явные ядра ниже держат
/// под лимитом AIMLAPI маршрутизацию (delegate/peek), весь браузерный набор,
/// экран и десктопный цикл «окно → inspect → действие», а memory/file/os/mcp-хвост
/// осознанно уходит в <c>delegate_to_main_llm</c>.
/// </summary>
internal static class VoiceToolPriority
{
    /// <summary>Жёсткий лимит function-declarations, который шлюз AIMLAPI принимает
    /// в realtime session.update (32 принимает, 33+ отклоняет; прогон 2026-11-25).</summary>
    public const int AimlapiMaxToolDeclarations = 32;

    /// <summary>
    /// Лимит деклараций для конкретного endpoint'а голосового контура.
    /// AIMLAPI-шлюз обрезает setup до 32; остальные провайдеры (xAI/OpenAI/Gemini
    /// напрямую, local-cascade) получают полный каталог. Возвращает
    /// <see cref="int.MaxValue"/> — «без лимита».
    /// </summary>
    public static int GatewayDeclarationLimit(string? baseUrl)
        => AimlapiVoiceCatalog.IsEndpoint(baseUrl) ? AimlapiMaxToolDeclarations : int.MaxValue;

    /// <summary>Порядок внутри тира — исходный (стабильный OrderBy).</summary>
    public static int Priority(string name)
    {
        if (string.IsNullOrEmpty(name)) return 9;
        // Тир 0 — маршрутизация: единственный путь к недекларированному хвосту
        // каталога и мгновенный снимок состояния встречи/чата.
        if (name.Equals("delegate_to_main_llm", StringComparison.OrdinalIgnoreCase)
            || name.Equals(VoiceSetCaptionStyleTool.FunctionName, StringComparison.OrdinalIgnoreCase)
            || name.Equals("voice_show_words", StringComparison.OrdinalIgnoreCase)
            || name.Equals("peek_meeting_state", StringComparison.OrdinalIgnoreCase)
            // screen_vision — главный «глазной» инструмент Omni («посмотри на экран»):
            // при жёстком TPM-бюджете (Groq) он должен пережить срез первым,
            || name.Equals("screen_vision", StringComparison.OrdinalIgnoreCase)
            || name.Equals("screen_see", StringComparison.OrdinalIgnoreCase)
            // memory_search+memory_lookup — пути Omni к памяти (поиск и прямое
            // чтение memory.db). Без них модель отвечала «нет доступа к памяти»
            // и галлюцинировала вместо «что ты знаешь про …» — переживают
            // любое урезание каталога (BB-085).
            || name.Equals("memory_search", StringComparison.OrdinalIgnoreCase)
            || name.Equals("memory_lookup", StringComparison.OrdinalIgnoreCase))
            return 0;
        // Тир 1 — ценность голосового контура: голос/окна-хост/микрофон/захват,
        // экран (screen_ocr — «что на экране»), весь браузерный/web набор
        // («что в браузере», навигация, вкладки).
        if (name.Equals("voice_listen", StringComparison.OrdinalIgnoreCase)
            || name.Equals("voice_stop", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("mic_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("capture_", StringComparison.OrdinalIgnoreCase)
            || name.Equals("buddy_show", StringComparison.OrdinalIgnoreCase)
            || name.Equals("buddy_hide", StringComparison.OrdinalIgnoreCase)
            || name.Equals("buddy_screenshot", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("screen_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("web_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("browser_", StringComparison.OrdinalIgnoreCase)
            // Постраничное чтение ПОЛНОГО архива текущего чата — «что было
            // в начале разговора» не должно упираться в окно свежих реплик.
            || name.Equals("chat_search_current", StringComparison.OrdinalIgnoreCase)
            || name.Equals("chat_read_messages", StringComparison.OrdinalIgnoreCase)
            || name.Equals("chat_get_outline", StringComparison.OrdinalIgnoreCase)
            // space_* — сферы/треды: «создай сферу»/«переключи пространство»
            // должны оставаться видимы Omni даже под лимитом AIMLAPI — иначе
            // create sphere голосом недостижима и отрезается первой (тир 4).
            || name.StartsWith("space_", StringComparison.OrdinalIgnoreCase))
            return 1;
        // Тир 2 — минимальный десктопный цикл «список окон → inspect →
        // activate/click/press_key → verify» + open_folder (строго папки;
        // многошаговые сценарии всё равно уходят в delegate_to_main_llm).
        if (name.Equals("desktop_list_windows", StringComparison.OrdinalIgnoreCase)
            || name.Equals("desktop_inspect", StringComparison.OrdinalIgnoreCase)
            || name.Equals("desktop_window_activate", StringComparison.OrdinalIgnoreCase)
            || name.Equals("desktop_click", StringComparison.OrdinalIgnoreCase)
            || name.Equals("desktop_press_key", StringComparison.OrdinalIgnoreCase)
            || name.Equals("desktop_open_folder", StringComparison.OrdinalIgnoreCase))
            return 2;
        // Тир 3 — прочий desktop/устройства/app/explorer/os/служебные memory_/file_:
        // при лимите первыми уходят в delegate_to_main_llm.
        if (name.StartsWith("desktop_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("buddy_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("voice_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("os_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("device_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("app_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("explorer_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("memory_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("file_", StringComparison.OrdinalIgnoreCase))
            return 3;
        // Тир 4 — вытесняются первыми: всё непредвиденное служебное.
        return 4;
    }

    /// <summary>
    /// Отсортированные по приоритету инструменты для лимитированного setup.
    /// Без лимита (limit &lt;= 0) или когда всё влезает — исходный список.
    /// </summary>
    public static IReadOnlyList<VoiceToolDeclaration> Prioritized(
        IReadOnlyList<VoiceToolDeclaration> tools, int limit)
        => tools.Count <= limit ? tools : tools.OrderBy(t => Priority(t.Name)).Take(limit).ToList();
}
