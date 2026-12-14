namespace BrainstormBuddy.Routines;

/// <summary>
/// Человекочитаемые (RU/EN) имена инструментов для чекбокс-каталога вкладки
/// «Расписания»: технический id — это Descriptor.Name/StableId, который пишется
/// в allowlist спеки; человеку нужен смысл («Поиск в интернете»), а не
/// «web_search». Покрывает весь штатный каталог (BuddyToolImpls.StableIds +
/// self-config + telegram + chat + vault + mcp-install); динамические/новые
/// инструменты без записи получают fallback — техническое имя как есть,
/// каталог их не прячет.
/// </summary>
public static class RoutineToolDisplayNames
{
    // Keep display labels explicit for every static catalog entry.

    private static readonly Dictionary<string, (string Ru, string En)> Names =
        new(StringComparer.OrdinalIgnoreCase)
    {
        // Память и встречи
        ["memory_search"] = ("Поиск в памяти", "Search memory"),
        ["memory.search"] = ("Поиск в памяти", "Search memory"),
        ["memory_save"] = ("Сохранение в память", "Save to memory"),
        ["memory.save"] = ("Сохранение в память", "Save to memory"),
        ["memory_source_read"] = ("Чтение источника памяти", "Read memory source"),
        ["memory.source_read"] = ("Чтение источника памяти", "Read memory source"),
        ["meeting_search"] = ("Поиск по встречам", "Search meetings"),
        ["meeting.search"] = ("Поиск по встречам", "Search meetings"),
        // Документы
        ["doc_read"] = ("Чтение документа", "Read document"),
        ["doc.read"] = ("Чтение документа", "Read document"),
        // MCP
        ["mcp_call"] = ("Вызов MCP-инструмента", "Call MCP tool"),
        ["mcp.call"] = ("Вызов MCP-инструмента", "Call MCP tool"),
        ["mcp_server_search"] = ("Поиск MCP-серверов", "Search MCP servers"),
        ["mcp.server_search"] = ("Поиск MCP-серверов", "Search MCP servers"),
        ["mcp_server_install"] = ("Установка MCP-сервера", "Install MCP server"),
        ["mcp.server_install"] = ("Установка MCP-сервера", "Install MCP server"),
        ["mcp_server_manage"] = ("Управление MCP-серверами", "Manage MCP servers"),
        ["mcp.server_manage"] = ("Управление MCP-серверами", "Manage MCP servers"),
        // Интернет
        ["web_search"] = ("Поиск в интернете", "Web search"),
        ["web.search"] = ("Поиск в интернете", "Web search"),
        ["web_fetch"] = ("Загрузка веб-страницы", "Fetch web page"),
        ["web.fetch"] = ("Загрузка веб-страницы", "Fetch web page"),
        ["web_keyword_stats"] = ("Статистика ключевых слов", "Keyword statistics"),
        ["web.keyword_stats"] = ("Статистика ключевых слов", "Keyword statistics"),
        // Браузер
        ["browser_open"] = ("Открыть страницу в браузере", "Open page in browser"),
        ["browser.open"] = ("Открыть страницу в браузере", "Open page in browser"),
        ["browser_tabs"] = ("Вкладки браузера", "Browser tabs"),
        ["browser.tabs"] = ("Вкладки браузера", "Browser tabs"),
        ["browser_snapshot"] = ("Снимок страницы (DOM)", "Page snapshot (DOM)"),
        ["browser.snapshot"] = ("Снимок страницы (DOM)", "Page snapshot (DOM)"),
        ["browser_screenshot"] = ("Скриншот страницы", "Page screenshot"),
        ["browser.screenshot"] = ("Скриншот страницы", "Page screenshot"),
        ["browser_act"] = ("Действие в браузере", "Act in browser"),
        ["browser.act"] = ("Действие в браузере", "Act in browser"),
        ["browser_close"] = ("Закрыть страницу", "Close page"),
        ["browser.close"] = ("Закрыть страницу", "Close page"),
        ["browser_extension_status"] = ("Статус расширения браузера", "Browser extension status"),
        ["browser.extension_status"] = ("Статус расширения браузера", "Browser extension status"),
        // Окно Buddy
        ["buddy_show"] = ("Показать окно Buddy", "Show Buddy window"),
        ["buddy.show"] = ("Показать окно Buddy", "Show Buddy window"),
        ["buddy_hide"] = ("Скрыть окно Buddy", "Hide Buddy window"),
        ["buddy.hide"] = ("Скрыть окно Buddy", "Hide Buddy window"),
        ["buddy_minimize"] = ("Свернуть Buddy", "Minimize Buddy"),
        ["buddy.minimize"] = ("Свернуть Buddy", "Minimize Buddy"),
        ["buddy_maximize"] = ("Развернуть Buddy", "Maximize Buddy"),
        ["buddy.maximize"] = ("Развернуть Buddy", "Maximize Buddy"),
        ["buddy_restore"] = ("Восстановить окно Buddy", "Restore Buddy window"),
        ["buddy.restore"] = ("Восстановить окно Buddy", "Restore Buddy window"),
        ["buddy_close"] = ("Закрыть окно Buddy", "Close Buddy window"),
        ["buddy.close"] = ("Закрыть окно Buddy", "Close Buddy window"),
        ["buddy_screenshot"] = ("Скриншот окна Buddy", "Buddy window screenshot"),
        ["buddy.screenshot"] = ("Скриншот окна Buddy", "Buddy window screenshot"),
        ["buddy_diagnose"] = ("Диагностика Buddy", "Buddy diagnostics"),
        ["buddy.diagnose"] = ("Диагностика Buddy", "Buddy diagnostics"),
        ["buddy_delegate_to_main_llm"] = ("Делегировать основной LLM", "Delegate to main LLM"),
        ["buddy.delegate_to_main_llm"] = ("Делегировать основной LLM", "Delegate to main LLM"),
        ["buddy_peek_meeting_state"] = ("Состояние встречи", "Peek meeting state"),
        ["buddy.peek_meeting_state"] = ("Состояние встречи", "Peek meeting state"),
        ["buddy_cancel_job"] = ("Отменить фоновую задачу", "Cancel background job"),
        ["buddy_job_status"] = ("Статус фоновой задачи", "Background job status"),
        ["buddy_run_job"] = ("Запустить фоновую задачу", "Run background job"),
        // Захват и голос
        ["capture_pause"] = ("Пауза захвата звука", "Pause audio capture"),
        ["capture.pause"] = ("Пауза захвата звука", "Pause audio capture"),
        ["capture_resume"] = ("Возобновить захват звука", "Resume audio capture"),
        ["capture.resume"] = ("Возобновить захват звука", "Resume audio capture"),
        ["mic_mute"] = ("Выключить микрофон", "Mute microphone"),
        ["mic.mute"] = ("Выключить микрофон", "Mute microphone"),
        ["mic_unmute"] = ("Включить микрофон", "Unmute microphone"),
        ["mic.unmute"] = ("Включить микрофон", "Unmute microphone"),
        ["voice_listen"] = ("Голосовой ввод", "Voice input"),
        ["voice.listen"] = ("Голосовой ввод", "Voice input"),
        ["voice_stop"] = ("Остановить голосовую сессию", "Stop voice session"),
        ["voice.stop"] = ("Остановить голосовую сессию", "Stop voice session"),
        ["voice_show_words"] = ("Показать слова (Omni)", "Show words (Omni)"),
        ["voice.show_words"] = ("Показать слова (Omni)", "Show words (Omni)"),
        ["voice_commands_list"] = ("Список голосовых команд", "List voice commands"),
        ["voice.commands.list"] = ("Список голосовых команд", "List voice commands"),
        ["voice_commands_upsert"] = ("Создать голосовую команду", "Upsert voice command"),
        ["voice.commands.upsert"] = ("Создать голосовую команду", "Upsert voice command"),
        ["voice_commands_delete"] = ("Удалить голосовую команду", "Delete voice command"),
        ["voice.commands.delete"] = ("Удалить голосовую команду", "Delete voice command"),
        // Экран
        ["screen_ocr"] = ("OCR экрана", "Screen OCR"),
        ["screen.ocr"] = ("OCR экрана", "Screen OCR"),
        ["screen_share_to_chat"] = ("Скрин экрана в чат", "Share screen to chat"),
        ["screen.share_to_chat"] = ("Скрин экрана в чат", "Share screen to chat"),
        ["screen_vision"] = ("Анализ экрана (vision)", "Screen analysis (vision)"),
        ["screen.vision"] = ("Анализ экрана (vision)", "Screen analysis (vision)"),
        ["karaoke_set"] = ("Настройка караоке", "Configure karaoke"),
        ["karaoke.set"] = ("Настройка караоке", "Configure karaoke"),
        // Файлы
        ["file_read"] = ("Чтение файла", "Read file"),
        ["file.read"] = ("Чтение файла", "Read file"),
        ["file_find"] = ("Поиск файлов", "Find files"),
        ["file.find"] = ("Поиск файлов", "Find files"),
        ["file_grep"] = ("Поиск по тексту файлов", "Grep files"),
        ["file.grep"] = ("Поиск по тексту файлов", "Grep files"),
        ["file_write"] = ("Запись файла", "Write file"),
        ["file.write"] = ("Запись файла", "Write file"),
        ["file_rename"] = ("Переименование файла", "Rename file"),
        ["file.rename"] = ("Переименование файла", "Rename file"),
        ["file_delete"] = ("Удаление файла", "Delete file"),
        ["file.delete"] = ("Удаление файла", "Delete file"),
        ["file_view_image"] = ("Просмотр изображения", "View image"),
        ["file.view_image"] = ("Просмотр изображения", "View image"),
        ["file_patch"] = ("Точечная правка файла", "Patch file"),
        ["file.patch"] = ("Точечная правка файла", "Patch file"),
        ["file_transcribe"] = ("Транскрибация аудиофайла", "Transcribe audio file"),
        ["file.transcribe"] = ("Транскрибация аудиофайла", "Transcribe audio file"),
        // Система
        ["app_search"] = ("Поиск приложений", "Search apps"),
        ["app.search"] = ("Поиск приложений", "Search apps"),
        ["app_launch"] = ("Запуск приложения", "Launch app"),
        ["app.launch"] = ("Запуск приложения", "Launch app"),
        ["explorer_open"] = ("Открыть в Проводнике", "Open in Explorer"),
        ["explorer.open"] = ("Открыть в Проводнике", "Open in Explorer"),
        ["desktop_open_folder"] = ("Открыть папку", "Open folder"),
        ["desktop.open_folder"] = ("Открыть папку", "Open folder"),
        ["os_command"] = ("Команда ОС", "OS command"),
        ["os.command"] = ("Команда ОС", "OS command"),
        // Окна: наблюдение
        ["desktop_list_windows"] = ("Список окон", "List windows"),
        ["desktop.list_windows"] = ("Список окон", "List windows"),
        ["desktop_observe"] = ("Наблюдение за окном", "Observe window"),
        ["desktop.observe"] = ("Наблюдение за окном", "Observe window"),
        ["desktop_inspect"] = ("Инспекция окна", "Inspect window"),
        ["desktop.inspect"] = ("Инспекция окна", "Inspect window"),
        // Окна: управление
        ["desktop_window_activate"] = ("Активировать окно", "Activate window"),
        ["desktop.window_activate"] = ("Активировать окно", "Activate window"),
        ["desktop_click"] = ("Клик мышью", "Mouse click"),
        ["desktop.click"] = ("Клик мышью", "Mouse click"),
        ["desktop_type"] = ("Ввод текста", "Type text"),
        ["desktop.type"] = ("Ввод текста", "Type text"),
        ["desktop_press_key"] = ("Нажатие клавиши", "Press key"),
        ["desktop.press_key"] = ("Нажатие клавиши", "Press key"),
        ["desktop_scroll"] = ("Прокрутка", "Scroll"),
        ["desktop.scroll"] = ("Прокрутка", "Scroll"),
        ["desktop_drag"] = ("Перетаскивание", "Drag"),
        ["desktop.drag"] = ("Перетаскивание", "Drag"),
        // Telegram
        ["telegram_send_message"] = ("Сообщение в Telegram", "Telegram message"),
        ["telegram.send_message"] = ("Сообщение в Telegram", "Telegram message"),
        ["telegram_send_photo"] = ("Фото в Telegram", "Telegram photo"),
        ["telegram.send_photo"] = ("Фото в Telegram", "Telegram photo"),
        ["telegram_send_audio"] = ("Аудио в Telegram", "Telegram audio"),
        ["telegram.send_audio"] = ("Аудио в Telegram", "Telegram audio"),
        ["telegram_send_video"] = ("Видео в Telegram", "Telegram video"),
        ["telegram.send_video"] = ("Видео в Telegram", "Telegram video"),
        ["telegram_send_document"] = ("Документ в Telegram", "Telegram document"),
        ["telegram.send_document"] = ("Документ в Telegram", "Telegram document"),
        ["telegram_send_voice"] = ("Голосовое в Telegram", "Telegram voice"),
        ["telegram.send_voice"] = ("Голосовое в Telegram", "Telegram voice"),
        // Чат
        ["chat_search_current"] = ("Поиск по текущему чату", "Search current chat"),
        ["chat.search_current"] = ("Поиск по текущему чату", "Search current chat"),
        ["chat_read_messages"] = ("Чтение сообщений чата", "Read chat messages"),
        ["chat.read_messages"] = ("Чтение сообщений чата", "Read chat messages"),
        ["chat_get_outline"] = ("Структура чата", "Chat outline"),
        ["chat.get_outline"] = ("Структура чата", "Chat outline"),
        ["chat_post_image"] = ("Картинка в чат", "Post image to chat"),
        ["chat.post_image"] = ("Картинка в чат", "Post image to chat"),
        // Сейф
        ["vault_list"] = ("Список записей сейфа", "List vault entries"),
        ["vault.list"] = ("Список записей сейфа", "List vault entries"),
        ["vault_autofill"] = ("Автозаполнение пароля", "Autofill password"),
        ["vault.autofill"] = ("Автозаполнение пароля", "Autofill password"),
        // Самонастройка
        ["routine_list"] = ("Список расписаний", "List routines"),
        ["routine.list"] = ("Список расписаний", "List routines"),
        ["routine_upsert"] = ("Создание/правка расписания", "Create/edit routine"),
        ["routine.upsert"] = ("Создание/правка расписания", "Create/edit routine"),
        ["routine_delete"] = ("Удаление расписания", "Delete routine"),
        ["routine.delete"] = ("Удаление расписания", "Delete routine"),
        ["routine_run_now"] = ("Запуск расписания сейчас", "Run routine now"),
        ["routine.run_now"] = ("Запуск расписания сейчас", "Run routine now"),
        ["routine_tools_list"] = ("Каталог инструментов расписаний", "Routine tools catalog"),
        ["routine.tools_list"] = ("Каталог инструментов расписаний", "Routine tools catalog"),
        ["space_list"] = ("Список пространств", "List spaces"),
        ["space.list"] = ("Список пространств", "List spaces"),
        ["space_create"] = ("Создание пространства", "Create space"),
        ["space.create"] = ("Создание пространства", "Create space"),
        ["space_switch"] = ("Переключение пространства", "Switch space"),
        ["space.switch"] = ("Переключение пространства", "Switch space"),
        ["space_update_playbook"] = ("Правка playbook пространства", "Edit space playbook"),
        ["space.update_playbook"] = ("Правка playbook пространства", "Edit space playbook"),
        ["scenario_set"] = ("Выбор сценария", "Set scenario"),
        ["scenario.set"] = ("Выбор сценария", "Set scenario"),
        ["thread_set_goal"] = ("Цель треда", "Set thread goal"),
        ["thread.set_goal"] = ("Цель треда", "Set thread goal"),
        ["thread_rename"] = ("Переименовать тред", "Rename thread"),
        ["thread.rename"] = ("Переименовать тред", "Rename thread"),
        ["settings_search"] = ("Поиск настройки", "Search setting"),
        ["settings.search"] = ("Поиск настройки", "Search setting"),
        ["settings_open"] = ("Открыть настройку", "Open setting"),
        ["settings.open"] = ("Открыть настройку", "Open setting"),
        ["settings_read"] = ("Чтение настройки", "Read setting"),
        ["settings.read"] = ("Чтение настройки", "Read setting"),
        ["settings_update_safe"] = ("Изменение настройки", "Update setting"),
        ["settings.update_safe"] = ("Изменение настройки", "Update setting"),
    };

    /// <summary>Человекочитаемое имя: словарь по Name/StableId; fallback —
    /// техническое имя как есть (динамические/новые инструменты не прячем).</summary>
    public static string HumanName(string name, string? stableId = null)
    {
        if (Names.TryGetValue(name, out var n)
            || (stableId != null && Names.TryGetValue(stableId, out n)))
            return UiText.Lang == "en" ? n.En : n.Ru;
        return name;
    }

    public static string ChecklistName(string name, string stableId)
    {
        if (!Names.TryGetValue(name, out var label) && !Names.TryGetValue(stableId, out label)) return name;
        return UiText.Lang == "en" ? label.En : $"{label.Ru} ({label.En})";
    }

    /// <summary>RU/EN имя группы инструментов — заголовки секций каталога.</summary>
    public static string GroupName(Tools.BuddyToolGroup group) => group switch
    {
        Tools.BuddyToolGroup.MemoryMeetings => UiText.Tr("Память и встречи", "Memory & meetings"),
        Tools.BuddyToolGroup.Documents => UiText.Tr("Документы", "Documents"),
        Tools.BuddyToolGroup.Mcp => UiText.Tr("MCP-серверы", "MCP servers"),
        Tools.BuddyToolGroup.Web => UiText.Tr("Интернет", "Web"),
        Tools.BuddyToolGroup.Browser => UiText.Tr("Браузер", "Browser"),
        Tools.BuddyToolGroup.BuddyWindow => UiText.Tr("Buddy и интерфейс", "Buddy & UI"),
        Tools.BuddyToolGroup.LocalFiles => UiText.Tr("Файлы", "Files"),
        Tools.BuddyToolGroup.OsCommands => UiText.Tr("Система и команды", "System & commands"),
        Tools.BuddyToolGroup.DesktopObservation => UiText.Tr("Окна: наблюдение", "Windows: observe"),
        Tools.BuddyToolGroup.DesktopControl => UiText.Tr("Окна: управление", "Windows: control"),
        _ => group.ToString(),
    };

    /// <summary>Подпись риска для тултипа/маркера чекбокса.</summary>
    public static string RiskTag(Tools.BuddyToolRisk risk) => risk switch
    {
        Tools.BuddyToolRisk.High => UiText.Tr("высокий риск", "high risk"),
        Tools.BuddyToolRisk.Medium => UiText.Tr("средний риск", "medium risk"),
        _ => UiText.Tr("низкий риск", "low risk"),
    };
}
