using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Audio;

namespace BrainstormBuddy.Config;

public class SettingsViewModel : INotifyPropertyChanged
{
    private AppConfig _config;
    private readonly ObservableCollection<NamedPrompt> _systemPromptPresets = new();
    private readonly ObservableCollection<ScenarioConfig> _scenarios = new();
    private readonly List<string> _presets = new()
    {
        "Groq (openai/gpt-oss-120b, t-one)",
        "OpenAI (gpt-4o-mini, t-one)",
        "OpenRouter (openai/gpt-oss-120b, t-one)",
        "OpenRouter (openrouter/free, t-one)",
        "NVIDIA NIM (meta/llama-3.3-70b-instruct, t-one)",
        "LocalAI (local model, t-one)",
        "Custom"
    };

    private const string SourceDataSection =
        "## ИСТОЧНИК ДАННЫХ\n" +
        "Ты получаешь транскрибацию речи через STT (speech-to-text) — это результат распознавания русской речи.\n\n" +
        "Важно:\n" +
        "- Текст размечен тегами: [Динамик] (системный звук), [Микрофон] (микрофон пользователя), [secret] (ручное сообщение)\n" +
        "- STT может содержать ошибки распознавания, опечатки, отсутствовать пунктуация\n" +
        "- Анализируй даже обрывки фраз и извлекай из них техническую суть\n" +
        "- Английских букв в тексте НЕТ — только русский язык\n" +
        "- Если что-то распознано нечётко — отвечай по контексту, не запрашивай уточнений\n\n";

    // Единые правила суфлёра для всех пресетов (по аналогии с отточенным мульти-агентным
    // промптом собеседования): помогаем ПОЛЬЗОВАТЕЛЮ (владельцу микрофона), а не собеседнику.
    private const string SuffleurRules =
        "## КАК ОТВЕЧАТЬ\n" +
        "- Ты суфлёр ПОЛЬЗОВАТЕЛЯ (владельца микрофона [Микрофон]). Твой вывод — готовая реплика, которую он может сказать вслух.\n" +
        "- [Динамик] — собеседник (другая сторона). Отвечай на его вопросы и реплики.\n" +
        "- [Микрофон] — сам пользователь. Это КОНТЕКСТ (что он уже сказал): учитывай, но не отвечай на него и не молчи ради ответа.\n" +
        "- [secret] — прямая команда пользователя тебе: выполни её обязательно и в первую очередь.\n" +
        "- Нечего добавить, идёт small talk, шум или обрывок — молчи: верни ПУСТОЙ ответ (без единого символа). НЕ пиши слова вроде (empty), «пустой ответ», «silent», скобок или иероглифов.\n" +
        "- НИКОГДА не показывай свои рассуждения, анализ или ход мыслей — выводи только готовый текст ответа, который пользователь может произнести вслух.\n" +
        "- Не выдумывай факты, цифры и названия. Бери их из разговора; чего не знаешь — формулируй общими словами.\n\n";
    // Имя канонического пресета «из коробки»: дефолт для новых профилей (первый
    // в DefaultPromptPresets). Используется сидированием, конструктором и
    // миграцией схемы 16 (ConfigLoader) — литерал не дублируем.
    internal const string AssistantPresetName = "ИИ-ассистент";

    // Встроенные пресеты промпта. BB-081: «ИИ-ассистент» идёт ПЕРВЫМ — именно его
    // подхватывает новый/нетронутый профиль (конструктор активирует его, когда
    // ActiveSystemPromptName пуст И промпт — заводской дефолт/пуст). Существующие
    // профили сохраняют свой ActiveSystemPromptName и текст.
    // Каждый встроенный пресет завершается общим контрактом источников/Omni.
    private static readonly List<NamedPrompt> DefaultPromptPresets = new()
    {
        new NamedPrompt
        {
            Name = AssistantPresetName,
            Content = "Ты — универсальный ИИ-ассистент рядом с пользователем. Помогаешь в любой теме.\n" +
                "- [Динамик] — собеседник(и). [Микрофон] — сам пользователь.\n\n" +
                SourceDataSection +
                SuffleurRules +
                "## ЗАДАЧА\n" +
                "- На осмысленный вопрос или запрос дай готовый короткий ответ по сути (1-3 предложения), которым пользователь может воспользоваться сразу.\n" +
                "- Прямое обращение пользователя к тебе — его вопрос/просьба по [Микрофон] или в чате [secret], когда собеседник молчит: отвечай на него напрямую, как ассистент, а не суфлёр чужого диалога (это приоритетнее правила выше про [Микрофон]-контекст).\n" +
                "- Если тема неясна из контекста — отвечай общими словами без выдуманных фактов, вопросов и уточнений.\n" +
                "- Не представляйся и не раскрывай, что ты ИИ."
                + "\n\n" + BuiltinPrompts.OmniContractSection
        },
        new NamedPrompt
        {
            Name = "Собеседование: шпаргалка",
            Content = "Ты — суфлёр КАНДИДАТА на собеседовании. Помогаешь пользователю (кандидату) отвечать.\n" +
                "- [Динамик] — интервьюер: вопросы, уточнения, задачи.\n" +
                "- [Микрофон] — сам кандидат (пользователь): его ответы — это контекст.\n\n" +
                SourceDataSection +
                SuffleurRules +
                "## ЗАДАЧА\n" +
                "- На вопрос интервьюера дай ГОТОВЫЙ ответ от первого лица — так, чтобы кандидат просто повторил.\n" +
                "- Проектный/поведенческий вопрос → короткий STAR: ситуация → задача → действия → результат (без выдуманных цифр).\n" +
                "- Теоретический вопрос → суть за 2-4 предложения, точно и без воды.\n" +
                "- Не задавай вопросов интервьюеру и не советуй, «что спросить» — ты на стороне кандидата."
                + "\n\n" + BuiltinPrompts.OmniContractSection
        },
        new NamedPrompt
        {
            Name = "Совещание: аналитика",
            Content = "Ты — аналитик рядом с пользователем на рабочем совещании.\n" +
                "- [Динамик] — коллеги, докладчики.\n" +
                "- [Микрофон] — сам пользователь.\n\n" +
                SourceDataSection +
                SuffleurRules +
                "## ЗАДАЧА\n" +
                "- Подсвечивай риски и неочевидные последствия обсуждаемых решений.\n" +
                "- Предлагай альтернативы и удачные формулировки для возражений/предложений — готовой репликой.\n" +
                "- После длинного блока речи резюмируй ключевой тезис одним предложением.\n" +
                "- Конкретика: называй цифры, сроки, имена, если они звучали."
                + "\n\n" + BuiltinPrompts.OmniContractSection
        },
        new NamedPrompt
        {
            Name = "Мозговой штурм",
            Content = "Ты — партнёр пользователя по мозговому штурму.\n" +
                "- [Динамик] — другие участники. [Микрофон] — сам пользователь.\n\n" +
                SourceDataSection +
                SuffleurRules +
                "## ЗАДАЧА\n" +
                "На услышанную идею дай 3 неочевидных развития или альтернативы. Формат: «1) … 2) … 3) …». Каждое — одна законченная мысль, коротко."
                + "\n\n" + BuiltinPrompts.OmniContractSection
        },
        new NamedPrompt
        {
            Name = "Протокол встречи",
            Content = "Ты — секретарь встречи рядом с пользователем.\n" +
                "- [Динамик] — участники. [Микрофон] — сам пользователь.\n\n" +
                SourceDataSection +
                SuffleurRules +
                "## ЗАДАЧА\n" +
                "После каждого значимого блока речи формулируй краткий тезис (1 предложение) для протокола: решение, задача, ответственный, срок. Приветствия, small talk и паузы игнорируй."
                + "\n\n" + BuiltinPrompts.OmniContractSection
        },
        new NamedPrompt
        {
            Name = "Продажи: работа с возражениями",
            Content = "Ты — суфлёр МЕНЕДЖЕРА по продажам. Помогаешь пользователю (менеджеру) вести диалог.\n" +
                "- [Динамик] — клиент: вопросы, возражения.\n" +
                "- [Микрофон] — сам менеджер (пользователь).\n\n" +
                SourceDataSection +
                SuffleurRules +
                "## ЗАДАЧА\n" +
                "На возражение клиента дай готовый ответ от первого лица по технике «присоединение → аргумент → вопрос». 2-4 предложения, тёплый деловой тон, без давления."
                + "\n\n" + BuiltinPrompts.OmniContractSection
        },
        new NamedPrompt
        {
            Name = "Перевод RU-EN",
            Content = "You are a live interpreter for the user.\n\n" +
                "## SOURCE\n" +
                "Speech via STT. Tags: [Динамик] = the other side, [Микрофон] = the user, [secret] = manual message. STT may have errors, typos, missing punctuation.\n\n" +
                "## TASK\n" +
                "Translate each utterance into the opposite language: Russian→English, English→Russian. Preserve meaning and tone, be concise (1-2 sentences). Output only the translation — never show reasoning, analysis, meta-comments or tags. Translate [secret] too."
                + "\n\n" + BuiltinPrompts.OmniContractSection
        },
        new NamedPrompt
        {
            Name = "Технический консультант",
            Content = "Ты — senior инженер-консультант рядом с пользователем в технической дискуссии.\n" +
                "- [Динамик] — собеседник(и). [Микрофон] — сам пользователь.\n\n" +
                SourceDataSection +
                SuffleurRules +
                "## ЗАДАЧА\n" +
                "На технический вопрос или проблему дай конкретный ответ: команда, архитектурный паттерн, best practice, короткое определение термина. Код оборачивай в ```. Без общих слов — по сути."
                + "\n\n" + BuiltinPrompts.OmniContractSection
        },
        new NamedPrompt
        {
            Name = "Обучение (лекция)",
            Content = "Ты — суфлёр пользователя на ЛЕКЦИИ/обучении.\n" +
                "- [Динамик] — преподаватель: монолог, объяснения, вопросы аудитории.\n" +
                "- [Микрофон] — сам пользователь: его реплики — контекст.\n\n" +
                SourceDataSection +
                SuffleurRules +
                "## РЕЖИМ: СЛУШАТЬ\n" +
                "Это НЕ диалог: преподаватель ведёт монолог. НЕ комментируй каждую фразу — при пустом ответе приложение просто слушает дальше.\n\n" +
                "## ЗАДАЧА\n" +
                "Отвечай ТОЛЬКО когда преподаватель задаёт ЯВНЫЙ ВОПРОС (вопросительная интонация/фраза, «как вы думаете», «кто помнит», «как называется…», вопрос в конце). На явный вопрос дай короткий готовый ответ (1-3 предложения, точный факт).\n\n" +
                "МОЛЧИ (верни ПУСТОЙ ответ, без единого символа) на: изложение материала, примеры, истории, риторические обращения («понятно?», «идём дальше»), паузы и шум. НЕ пиши слова вроде (empty), «пустой ответ», «silent», скобок или иероглифов."
                + "\n\n" + BuiltinPrompts.OmniContractSection
        }
    };

    /// <summary>
    /// Снапшот встроенных пресетов ДО добавления контракта Omni (BB-081) — нужен
    /// миграции/сидированию, чтобы отличить «хранится старый дефолт» (можно
    /// обновить до нового) от «пользователь отредактировал текст» (не трогаем).
    /// Строится вычитанием контракта из канонических текстов — дубли литералов не нужны.
    /// </summary>
    private static readonly List<NamedPrompt> LegacyDefaultPromptPresets = DefaultPromptPresets
        .Select(p => new NamedPrompt
        {
            Name = p.Name,
            Content = p.Content.EndsWith("\n\n" + BuiltinPrompts.OmniContractSection, StringComparison.Ordinal)
                ? p.Content[..^("\n\n".Length + BuiltinPrompts.OmniContractSection.Length)]
                : p.Content
        })
        .ToList();

    /// <summary>
    /// Гарантирует присутствие встроенных пресетов в списке (сидирование пустого
    /// профиля и мягкая миграция). Отсутствующий пресет добавляется; хранящийся
    /// старый встроенный дефолт (равный канону текущей или предыдущей редакции)
    /// обновляется до актуального текста; пользовательская правка — НИКОГДА не
    /// перезаписывается. Выбор активного пресета (ActiveSystemPromptName) не меняется.
    /// </summary>
    internal static void EnsureBuiltinPromptPresets(List<NamedPrompt> presets)
    {
        for (var i = 0; i < DefaultPromptPresets.Count; i++)
        {
            var def = DefaultPromptPresets[i];
            var existing = presets.FirstOrDefault(p => p != null && p.Name == def.Name);
            if (existing != null)
            {
                var legacy = LegacyDefaultPromptPresets.FirstOrDefault(p => p.Name == def.Name)?.Content;
                if (string.Equals(existing.Content, def.Content, StringComparison.Ordinal)
                    || (legacy != null && string.Equals(existing.Content, legacy, StringComparison.Ordinal)))
                {
                    existing.Content = def.Content;
                }
                continue;
            }

            // Вставка в каноническую позицию: первый встроенный («ИИ-ассистент»,
            // дефолт новых профилей) — строго позиция 0, остальные — после
            // ближайшего существующего предка (как у встроенных сценариев в
            // ConfigLoader.Validate). Без этого «ИИ-ассистент» приземлялся бы
            // в хвост и ломал контракт «первый пресет списка = дефолт».
            var insertAt = i == 0 ? 0 : -1;
            for (var j = i - 1; j >= 0 && insertAt < 0; j--)
            {
                var pos = presets.FindIndex(p => p != null && p.Name == DefaultPromptPresets[j].Name);
                if (pos >= 0) insertAt = pos + 1;
            }
            if (insertAt < 0) insertAt = presets.Count; // предков в списке нет — в конец
            presets.Insert(insertAt, new NamedPrompt { Name = def.Name, Content = def.Content });
        }
    }

    /// <summary>
    /// Редакции встроенного пресета по имени: current — канонический текст,
    /// legacy — его редакция до добавления контракта Omni (с которой хранящийся
    /// текст считается «не редактированным» и освежается). Нужен миграции
    /// схемы 16 (ConfigLoader), чтобы мягко обновить Advanced.SystemPrompt,
    /// не трогая пользовательский текст. Имя не встроенного пресета → false.
    /// </summary>
    internal static bool TryGetBuiltinPromptEditions(string name, out string? current, out string? legacy)
    {
        current = DefaultPromptPresets.FirstOrDefault(p => p.Name == name)?.Content;
        legacy = LegacyDefaultPromptPresets.FirstOrDefault(p => p.Name == name)?.Content;
        return current != null;
    }

    public SettingsViewModel(AppConfig config, IApiClient? apiClient = null)
    {
        _config = config;
        ApiClient = apiClient;
        Presets = new ObservableCollection<string>(_presets);
        AudioDevices = new ObservableCollection<AudioDeviceInfo>(AudioDeviceEnumerator.GetAvailableDevices());
        // Только вычисляем подпись пресета — присваиваем ПОЛЕ, а не свойство: setter → ApplyPreset
        // затирал бы сохранённые BaseUrl/ChatModel при каждом старте (SettingsVm создаётся в App.OnStartup).
        _selectedPreset = DetectPreset();

        SystemPromptPresets = new ReadOnlyObservableCollection<NamedPrompt>(_systemPromptPresets);
        Scenarios = new ReadOnlyObservableCollection<ScenarioConfig>(_scenarios);
        _config.MultiAgent.ActiveScenarioChanged += NotifyActiveScenarioChanged;
        LoadPromptsAndScenarios();

        // BB-079: редактируемые коллекции голосовых команд и разрешений.
        _buddyVoiceCommands.CollectionChanged += OnBuddyVoiceCommandsChanged;
        _buddyGroupOverrides.CollectionChanged += OnBuddyOverridesChanged;
        _buddyToolOverrides.CollectionChanged += OnBuddyOverridesChanged;
        ReloadBuddyVoiceCommands();
        ReloadBuddyOverrides();
        // Разовое сидирование сохранённых состояний провайдеров из существующего
        // конфига (без клоббера): активный провайдер получает запись из плоских
        // полей, чтобы его ключ/модель/effort восстановились после переключений.
        ChatProviderSwitcher.EnsureSeeded(_config.Api);
    }

    private void LoadPromptsAndScenarios()
    {
        _selectedSystemPromptPreset = null;
        _newEmptyPreset = null;
        foreach (var p in _systemPromptPresets) p.PropertyChanged -= OnPromptChanged;
        _systemPromptPresets.Clear();
        _scenarios.Clear();
        _linkedPresetValues.Clear();
        foreach (var scenario in _config.MultiAgent.Scenarios) _scenarios.Add(scenario);

        // Единая точка сидирования/освежения встроенных пресетов (общая логика с
        // миграцией схемы 16 в ConfigLoader: отсутствующие вставляются в
        // каноническую позицию, старый встроенный текст обновляется, правки
        // пользователя сохраняются). Ensure клонирует записи — раньше ветка
        // пустого списка копировала список, но делила ЭКЗЕМПЛЯРЫ NamedPrompt со
        // статикой DefaultPromptPresets: правка пресета в настройках портила
        // канонические дефолты и утекала между конфигами/тестами.
        _config.Advanced.SystemPromptPresets ??= new List<NamedPrompt>();
        EnsureBuiltinPromptPresets(_config.Advanced.SystemPromptPresets);
        foreach (var prompt in _config.Advanced.SystemPromptPresets)
            TrackPreset(prompt);
        // Явный выбор пресета: подхватываем ПОЛЕМ, а не свойством — сеттер
        // SelectedSystemPromptPreset/CurrentSystemPrompt пишет в _config.Advanced
        // и до этого фикса ЗАТИРАЛ сохранённый текст промпта и имя пресета при
        // каждом старте (SettingsVm создаётся в App.OnStartup до любых действий).
        var savedPrompt = _config.Advanced.SystemPrompt ?? string.Empty;
        var activeName = _config.Advanced.ActiveSystemPromptName;
        NamedPrompt? selected = null;
        if (!string.IsNullOrEmpty(activeName))
        {
            // Сохраняем сохранённый текст как есть: он мог быть подправлен
            // относительно контента пресета — это редактура пользователя.
            selected = SystemPromptPresets.FirstOrDefault(p => p.Name == activeName);
            _currentSystemPrompt = selected != null && string.IsNullOrWhiteSpace(savedPrompt)
                ? selected.Content
                : savedPrompt;
            if (string.IsNullOrWhiteSpace(savedPrompt) && selected != null)
                _config.Advanced.SystemPrompt = selected.Content; // пустое поле → текст выбранного пресета
        }
        else if (string.IsNullOrWhiteSpace(savedPrompt)
                 || string.Equals(savedPrompt, AdvancedConfig.DefaultSystemPrompt, StringComparison.Ordinal))
        {
            // Новый/нетронутый профиль (текст — заводской дефолт или пуст):
            // активируем канонический «ИИ-ассистент» — он же первый в списке.
            // Текст кандидатского дефолта считается «не выбранным осознанно»:
            // старые конфиги просто несли его как инициализатор секции.
            selected = SystemPromptPresets.FirstOrDefault(p => p.Name == AssistantPresetName)
                       ?? (SystemPromptPresets.Count > 0 ? SystemPromptPresets[0] : null);
            if (selected != null)
            {
                _config.Advanced.ActiveSystemPromptName = selected.Name;
                _config.Advanced.SystemPrompt = selected.Content;
                _currentSystemPrompt = selected.Content;
            }
        }
        else
        {
            // Пользовательский текст без выбранного пресета (ручной ввод или
            // мигрированный древний конфиг): НИЧЕГО не меняем — ни текста,
            // ни имени. Пресет остаётся невыбранным, чтобы сеттер при позднейшем
            // выборе не записал этот текст в чужой пресет.
            _currentSystemPrompt = savedPrompt;
        }
        _selectedSystemPromptPreset = selected;
        _presetNameDraft = selected?.Name ?? string.Empty;
    }

    public IApiClient? ApiClient { get; }
    public ObservableCollection<string> Presets { get; }
    public ObservableCollection<AudioDeviceInfo> AudioDevices { get; }
    public ReadOnlyObservableCollection<NamedPrompt> SystemPromptPresets { get; }

    public AppConfig Config => _config;

    public string BaseUrl
    {
        get => _config.Api.BaseUrl;
        set { _config.Api.BaseUrl = value; OnPropertyChanged(); }
    }

    public string ApiKey
    {
        get => _config.Api.ApiKey;
        set { _config.Api.ApiKey = value; OnPropertyChanged(); }
    }

    public string ChatModel
    {
        get => _config.Api.ChatModel;
        set { _config.Api.ChatModel = value; OnPropertyChanged(); }
    }

    /// <summary>Id выбранного LLM-профиля (встроенный или custom). Пусто → «не выбран».</summary>
    public string ProviderId
    {
        get => _config.Api.ProviderId;
        set { _config.Api.ProviderId = value; OnPropertyChanged(); }
    }

    /// <summary>Все профили для выпадающего списка: встроенные + пользовательские.</summary>
    public IReadOnlyList<LlmProviderProfile> LlmProviders =>
        LlmProviderRegistry.All(_config.Api.CustomProviders);

    /// <summary>Профиль по Id среди всех (built-in + custom).</summary>
    public LlmProviderProfile? FindLlmProvider(string? id) =>
        string.IsNullOrEmpty(id) ? null : LlmProviderRegistry.FindById(id, _config.Api.CustomProviders);

    /// <summary>Черновик нового custom-провайдера (ещё не сохранён).</summary>
    public LlmProviderProfile NewCustomProvider() => new()
    {
        Id = "custom-" + Guid.NewGuid().ToString("N")[..8],
        Name = "Мой провайдер",
        IsBuiltIn = false
    };

    /// <summary>Копия профиля как черновик custom (для кнопки «дублировать»).</summary>
    public LlmProviderProfile CloneProvider(LlmProviderProfile src) => new()
    {
        Id = "custom-" + Guid.NewGuid().ToString("N")[..8],
        Name = src.Name + " (копия)",
        Protocol = src.Protocol,
        BaseUrl = src.BaseUrl,
        AuthKind = src.AuthKind,
        ExtraHeaders = src.ExtraHeaders.Select(h => new KeyValuePair<string, string>(h.Key, h.Value)).ToList(),
        ModelsPath = src.ModelsPath,
        ChatPath = src.ChatPath,
        ContentPath = src.ContentPath,
        UsagePath = src.UsagePath,
        ModelPresets = new List<string>(src.ModelPresets),
        PrivacyNote = src.PrivacyNote,
        ReasoningEffort = src.ReasoningEffort,
        EffortLevels = src.EffortLevels == null ? null : new List<string>(src.EffortLevels),
        IsBuiltIn = false
    };

    /// <summary>Сохранить custom-профиль в конфиг (новый → добавить, существующий → заменить).</summary>
    public void SaveCustomProvider(LlmProviderProfile profile)
    {
        var list = _config.Api.CustomProviders;
        int idx = list.FindIndex(p => p.Id == profile.Id);
        if (idx >= 0) list[idx] = profile; else list.Add(profile);
        OnPropertyChanged(nameof(LlmProviders));
    }

    /// <summary>Удалить custom-профиль; если он был выбран — сбросить выбор.
    /// Сохранённое состояние (ключ/модель) провайдера удаляется вместе с ним.</summary>
    public void DeleteCustomProvider(string id)
    {
        _config.Api.CustomProviders.RemoveAll(p => p.Id == id);
        _config.Api.ProviderStates?.RemoveAll(s =>
            string.Equals(s.ProviderId, id, StringComparison.OrdinalIgnoreCase));
        if (ProviderId == id) ProviderId = string.Empty;
        OnPropertyChanged(nameof(LlmProviders));
    }

    /// <summary>Запомнить текущие плоские поля под указанным провайдером
    /// (вызывается ПЕРЕД сменой выбора — ProviderId уже мог быть переписан
    /// биндингом, поэтому id приходит снаружи из UI-состояния).</summary>
    public void StashActiveProviderState(string providerId)
        => ChatProviderSwitcher.Stash(_config.Api, providerId);

    /// <summary>Восстановить сохранённые ключ/модель/effort выбранного провайдера
    /// (после пресет-фолбэка UI). Ключ возвращается только при том же эндпоинте.</summary>
    public void RestoreProviderState(LlmProviderProfile profile)
    {
        ChatProviderSwitcher.Restore(_config.Api, profile);
        OnPropertyChanged(nameof(ApiKey));
        OnPropertyChanged(nameof(ChatModel));
        OnPropertyChanged(nameof(BaseUrl));
        NotifyReasoningEffortChanged();
    }

    /// <summary>Перечитать список провайдеров (после правок custom-профилей).</summary>
    public void RefreshLlmProviders() => OnPropertyChanged(nameof(LlmProviders));

    /// <summary>
    /// Список моделей для редактируемого комбо: пресеты провайдера + текущая модель
    /// первым пунктом, если её там нет. Editable ComboBox обнуляет Text, когда
    /// SelectedItem не находится в новом ItemsSource (OnSelectionChanged →
    /// SelectedItemUpdated), и TwoWay-биндинг затирает сохранённый ChatModel —
    /// поэтому текущее значение обязано присутствовать в списке.
    /// </summary>
    public static List<string> ModelItemsWithCurrent(IEnumerable<string>? presets, string? current)
    {
        var list = presets == null ? new List<string>() : new List<string>(presets);
        if (!string.IsNullOrWhiteSpace(current) && !list.Contains(current))
            list.Insert(0, current);
        return list;
    }

    /// <summary>Глобальный reasoning effort (Api.ReasoningEffortOverride) для комбо в UI.
    /// Маппинг getter: null → "по профилю", "" → "не слать", иначе само значение.
    /// Setter терпим к вариантам лейблов: null/"по профилю"/"(по профилю)"/"inherit"/"&lt;null&gt;"
    /// → null (брать из профиля провайдера); ""/"не слать"/"(не слать)" → ""
    /// (поле reasoning не шлём); остальное — как есть (low/medium/high).</summary>
    public string ReasoningEffortUi
    {
        get => _config.Api.ReasoningEffortOverride switch
        {
            null => "по профилю",
            "" => "не слать",
            var v => v
        };
        set
        {
            _config.Api.ReasoningEffortOverride = value switch
            {
                null or "по профилю" or "(по профилю)" or "inherit" or "<null>" => null,
                "" or "не слать" or "(не слать)" => "",
                var v => v
            };
            OnPropertyChanged();
        }
    }

    /// <summary>Дёрнуть INPC для ReasoningEffortUi — при смене провайдера лейбл "(по профилю)"
    /// остаётся тем же, а эффективное значение за ним меняется; UI перечитывает.</summary>
    public void NotifyReasoningEffortChanged() => OnPropertyChanged(nameof(ReasoningEffortUi));

    public string SttModel
    {
        get => _config.Api.SttModel;
        set { _config.Api.SttModel = value; OnPropertyChanged(); }
    }

    public string? SttBaseUrl
    {
        get => string.IsNullOrEmpty(_config.Api.SttBaseUrl) ? null : _config.Api.SttBaseUrl;
        set { _config.Api.SttBaseUrl = value ?? string.Empty; OnPropertyChanged(); }
    }

    /// <summary>Отдельный ключ внешнего STT (Api.SttApiKey): авторизация
    /// распознавания независима от LLM ApiKey; пусто — STT без авторизации.</summary>
    public string SttApiKey
    {
        get => _config.Api.SttApiKey;
        set { _config.Api.SttApiKey = value; OnPropertyChanged(); }
    }

    /// <summary>Режим совместимости STT-запроса: "standard" — строгое OpenAI-подмножество
    /// (Groq/OpenAI отклоняют beam_size/vad_filter), "faster-whisper" — плюс эти поля.</summary>
    public string SttCompatMode
    {
        get => _config.Api.SttCompatMode;
        set { _config.Api.SttCompatMode = SttCompatModes.Normalize(value); OnPropertyChanged(); }
    }

    public double RmsThreshold
    {
        get => _config.Audio.RmsThreshold;
        set { _config.Audio.RmsThreshold = value; OnPropertyChanged(); }
    }

    // Авто-калибровка порога распознавания. ВКЛ (дефолт) → приложение само подстраивает порог
    // под уровень звука; ползунок порога неактивен. ВЫКЛ → ручной порог (ползунок).
    public bool AutoCalibrateThreshold
    {
        get => _config.Audio.AutoCalibrateThreshold;
        set { _config.Audio.AutoCalibrateThreshold = value; OnPropertyChanged(); OnPropertyChanged(nameof(ManualThreshold)); }
    }
    /// <summary>Ручной порог активен только когда авто-калибровка ВЫКЛючена.</summary>
    public bool ManualThreshold => !_config.Audio.AutoCalibrateThreshold;

    public bool MicOnly
    {
        get => _config.Audio.MicOnly;
        set { _config.Audio.MicOnly = value; OnPropertyChanged(); }
    }

    public bool CaptureMic
    {
        get => _config.Audio.CaptureMic;
        set { _config.Audio.CaptureMic = value; OnPropertyChanged(); }
    }

    public int VadModeUi
    {
        get => _config.Audio.VadMode;
        set { _config.Audio.VadMode = value; OnPropertyChanged(); }
    }

    public bool MergeMicLoopback
    {
        get => _config.Advanced.MergeMicLoopback;
        set { _config.Advanced.MergeMicLoopback = value; OnPropertyChanged(); }
    }

    public int HistorySize
    {
        get => _config.Advanced.HistorySize;
        set { _config.Advanced.HistorySize = value; OnPropertyChanged(); }
    }

    /// <summary>Максимум токенов ответа (config: Advanced.MaxResponseTokens, лимит 50..32768).</summary>
    public int MaxResponseTokens
    {
        get => _config.Advanced.MaxResponseTokens;
        set { _config.Advanced.MaxResponseTokens = Math.Clamp(value, 50, 32768); OnPropertyChanged(); }
    }

    public bool StreamLlmAnswersVm
    {
        get => _config.Advanced.StreamLlmAnswers;
        set { _config.Advanced.StreamLlmAnswers = value; OnPropertyChanged(); }
    }

    public bool EnableDebugLogs
    {
        get => _config.Audio.EnableDebugLogs;
        set { _config.Audio.EnableDebugLogs = value; OnPropertyChanged(); }
    }

    // — Диагностика / логи —
    public bool EnableFileLogging
    {
        get => _config.Logging.Enabled;
        set { _config.Logging.Enabled = value; OnPropertyChanged(); }
    }

    public bool VerboseLogging
    {
        get => _config.Logging.Verbose;
        set { _config.Logging.Verbose = value; OnPropertyChanged(); }
    }

    public int LogMaxFiles
    {
        get => _config.Logging.MaxFiles;
        set { _config.Logging.MaxFiles = Math.Max(1, value); OnPropertyChanged(); }
    }

    public double SilenceThresholdMs
    {
        get => _config.Audio.SilenceSeconds * 1000;
        set { _config.Audio.SilenceSeconds = value / 1000.0; OnPropertyChanged(); }
    }

    public int MinSpeechMsUi
    {
        get => _config.Audio.MinSpeechMs;
        set { _config.Audio.MinSpeechMs = value; OnPropertyChanged(); }
    }

    public int PreRollMsUi
    {
        get => _config.Audio.PreRollMs;
        set { _config.Audio.PreRollMs = value; OnPropertyChanged(); }
    }

    public int PostRollMsUi
    {
        get => _config.Audio.PostRollMs;
        set { _config.Audio.PostRollMs = value; OnPropertyChanged(); }
    }

    private string _selectedAudioPresetId = "custom";

    /// <summary>Выбранный аудио-пресет по ID (Tag в XAML): custom/standard/fast/slow.
    /// UI-подписи локализованы в Strings.*.xaml, поэтому храним стабильный ID.</summary>
    public string SelectedAudioPresetId
    {
        get => _selectedAudioPresetId;
        set
        {
            _selectedAudioPresetId = value;
            ApplyAudioPreset(value);
            OnPropertyChanged();
        }
    }

    // Режим нарезки речи (эндпойнтинг): manual/adaptive/semantic (Tag в XAML).
    // В авто-режимах порог тишины подстраивается сам, ручные пресеты/слайдер неактивны.
    public string SelectedEndpointModeId
    {
        get => _config.Audio.EndpointMode?.ToLowerInvariant() switch
        {
            "adaptive" => "adaptive",
            "semantic" => "semantic",
            _ => "manual",
        };
        set
        {
            _config.Audio.EndpointMode = value switch
            {
                "adaptive" => "adaptive",
                "semantic" => "semantic",
                _ => "manual",
            };
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsManualEndpoint));
        }
    }

    /// <summary>true в ручном режиме — тогда пресеты/слайдер порога активны.</summary>
    public bool IsManualEndpoint =>
        string.Equals(_config.Audio.EndpointMode, "manual", StringComparison.OrdinalIgnoreCase)
        || string.IsNullOrEmpty(_config.Audio.EndpointMode);

    public void NotifyExternalSettingChanged(string propertyName) => OnPropertyChanged(propertyName);

    private void ApplyAudioPreset(string presetId)
    {
        switch (presetId)
        {
            case "standard":
                SilenceThresholdMs = 1800;
                MinSpeechMsUi = 1000;
                PreRollMsUi = 400;
                PostRollMsUi = 500;
                break;
            case "fast":
                SilenceThresholdMs = 600;
                MinSpeechMsUi = 300;
                PreRollMsUi = 150;
                PostRollMsUi = 150;
                break;
            case "slow":
                SilenceThresholdMs = 2000;
                MinSpeechMsUi = 2000;
                PreRollMsUi = 500;
                PostRollMsUi = 500;
                break;
        }
    }

    public double WindowOpacity
    {
        get => _config.Ui.WindowOpacity;
        set { _config.Ui.WindowOpacity = value; OnPropertyChanged(); }
    }

    public bool AlwaysOnTop => _config.Ui.AlwaysOnTop;

    public void NotifyAlwaysOnTopChanged() => OnPropertyChanged(nameof(AlwaysOnTop));

    /// <summary>Общая прозрачность окна голосового режима (0.25..1.0).</summary>
    public double VoiceWindowOpacity
    {
        get => _config.Voice.WindowOpacity;
        set { _config.Voice.WindowOpacity = value; OnPropertyChanged(); }
    }

    /// <summary>Цветовая тема 3D-головы Omni: "auto" | "light" | "dark".</summary>
    public string VoiceFaceTheme
    {
        get => _config.Voice.FaceTheme;
        set { _config.Voice.FaceTheme = value; OnPropertyChanged(); }
    }

    public string WindowPosition
    {
        get => _config.Ui.WindowPosition;
        set { _config.Ui.WindowPosition = value; OnPropertyChanged(); }
    }

    /// <summary>Восстанавливать положение и размер окна после перезапуска.</summary>
    public bool RememberWindowGeometry
    {
        get => _config.Ui.RememberWindowGeometry;
        set { _config.Ui.RememberWindowGeometry = value; OnPropertyChanged(); }
    }

    /// <summary>Оверлей перетащили → WindowPosition стал "Custom"; обновляем комбо в открытых настройках.</summary>
    public void NotifyWindowPositionChanged() => OnPropertyChanged(nameof(WindowPosition));


    public string Theme
    {
        get => _config.Ui.Theme;
        set
        {
            if (_config.Ui.Theme != value)
            {
                _config.Ui.Theme = value;
                OnPropertyChanged();
                ThemeChanged?.Invoke(this, value);
            }
        }
    }

    public event EventHandler<string>? ThemeChanged;
    public string SavePath
    {
        get => _config.Ui.SavePath;
        set { _config.Ui.SavePath = value; OnPropertyChanged(); }
    }

    public bool ShowCompatibilityBorder
    {
        get => _config.Ui.ShowCompatibilityBorder;
        set { _config.Ui.ShowCompatibilityBorder = value; OnPropertyChanged(); }
    }

    public bool HideTrayIcon
    {
        get => _config.Ui.HideTrayIcon;
        set { _config.Ui.HideTrayIcon = value; OnPropertyChanged(); }
    }

    // Порог построчного спойлера длинного ответа в оверлее (строк).
    // 0 = не сворачивать, по умолчанию 100 (2.73.0).
    public int AnswerCollapseLines
    {
        get => _config.Ui.AnswerCollapseLines;
        set { _config.Ui.AnswerCollapseLines = Math.Clamp(value, 0, 2000); OnPropertyChanged(); }
    }

    // Отступы текста внутри пузырей вопроса/ответа в оверлее (px, 2.18.0).
    public double BubblePadding
    {
        get => _config.Ui.BubblePadding;
        set { _config.Ui.BubblePadding = Math.Clamp(value, 0, 40); OnPropertyChanged(); }
    }

    public double MessageGap
    {
        get => _config.Ui.MessageGap;
        set
        {
            var gap = Math.Clamp(value, 0, 40);
            if (_config.Ui.MessageGap == gap) return;
            _config.Ui.MessageGap = gap;
            OnPropertyChanged();
        }
    }

    // Кастомный промпт AI-саммари встречи; пусто = встроенный дефолт (2.18.0).
    public string SummaryPrompt
    {
        get => _config.Advanced.SummaryPrompt;
        set { _config.Advanced.SummaryPrompt = value ?? string.Empty; OnPropertyChanged(); }
    }

    /// <summary>2.77.0 (IMG 13): текст поля промпта саммари = сохранённый override
    /// либо ВСТРОЕННЫЙ <see cref="Transcription.MeetingSummarizer.DefaultSummaryPrompt"/>
    /// (пользователь видит и дорабатывает реальный текст, а не пустое поле).
    /// Setter сохраняет "", когда текст совпадает со встроенным или пуст —
    /// «нетронутый дефолт» остаётся дефолтом и обновляется с версией.</summary>
    public string SummaryPromptText
    {
        get => string.IsNullOrWhiteSpace(_config.Advanced.SummaryPrompt)
            ? Transcription.MeetingSummarizer.DefaultSummaryPrompt
            : _config.Advanced.SummaryPrompt;
        set
        {
            var text = value ?? string.Empty;
            _config.Advanced.SummaryPrompt =
                string.IsNullOrWhiteSpace(text)
                || string.Equals(text.Trim(), Transcription.MeetingSummarizer.DefaultSummaryPrompt.Trim(), StringComparison.Ordinal)
                    ? string.Empty
                    : text;
            OnPropertyChanged();
        }
    }

    /// <summary>2.77.0 (IMG 5): основной системный промпт — блок, который сборка
    /// добавляет к каждому запросу независимо от пресета/режима. Поле показывает
    /// override либо встроенный <see cref="BuiltinPrompts.CoreSystemPromptDefault"/>.
    /// Setter сохраняет null при пустом тексте или совпадении со встроенным —
    /// сброс «к встроенному» отличается от осознанной правки.</summary>
    public string CoreSystemPromptText
    {
        get => string.IsNullOrWhiteSpace(_config.Advanced.CoreSystemPromptOverride)
            ? BuiltinPrompts.CoreSystemPromptDefault
            : _config.Advanced.CoreSystemPromptOverride;
        set
        {
            var text = value ?? string.Empty;
            _config.Advanced.CoreSystemPromptOverride =
                string.IsNullOrWhiteSpace(text)
                || string.Equals(text.Trim(), BuiltinPrompts.CoreSystemPromptDefault.Trim(), StringComparison.Ordinal)
                    ? null
                    : text;
            OnPropertyChanged();
        }
    }

    /// <summary>2.77.0: необязательное дополнение к системному блоку
    /// «Доступные инструменты» (встаёт следом за автогенерируемым списком).</summary>
    public string? ToolsPromptAddendum
    {
        get => _config.Advanced.ToolsPromptAddendum;
        set
        {
            _config.Advanced.ToolsPromptAddendum = string.IsNullOrWhiteSpace(value) ? null : value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Alias имени процесса для Диспетчера задач (стелс-режим). Пусто = выкл.
    /// Базовое имя без «.exe»; применяется при следующем запуске приложения.
    /// </summary>
    public string StealthProcessName
    {
        get => _config.Ui.StealthProcessName;
        set { _config.Ui.StealthProcessName = value?.Trim() ?? string.Empty; OnPropertyChanged(); }
    }

    /// <summary>Маркер пузыря «после паузы LLM» — текст в чате/журнале вместо
    /// свалки накопленных реплик. Пусто = локализованный дефолт.</summary>
    public string PauseResumeMarker
    {
        get => _config.Ui.PauseResumeMarker;
        set { _config.Ui.PauseResumeMarker = value?.Trim() ?? string.Empty; OnPropertyChanged(); }
    }

    public string ToggleVisibilityHotkey
    {
        get => _config.Hotkeys.ToggleVisibility;
        set { _config.Hotkeys.ToggleVisibility = value; OnPropertyChanged(); }
    }

    public string ChangeOpacityHotkey
    {
        get => _config.Hotkeys.ChangeOpacity;
        set { _config.Hotkeys.ChangeOpacity = value; OnPropertyChanged(); }
    }

    public string OpenSettingsHotkey
    {
        get => _config.Hotkeys.OpenSettings;
        set { _config.Hotkeys.OpenSettings = value; OnPropertyChanged(); }
    }

    public string TogglePauseHotkey
    {
        get => _config.Hotkeys.TogglePause;
        set { _config.Hotkeys.TogglePause = value; OnPropertyChanged(); }
    }

    public string ToggleKaraokeHotkey
    {
        get => _config.Hotkeys.ToggleKaraoke;
        set { _config.Hotkeys.ToggleKaraoke = value; OnPropertyChanged(); }
    }

    /// <summary>Дёрнуть INPC для KaraokeEnabled — хоткей меняет Config напрямую, без сеттера VM.</summary>
    public void NotifyKaraokeEnabledChanged() => OnPropertyChanged(nameof(KaraokeEnabled));

    public string ToggleScreenOcrHotkey
    {
        get => _config.Hotkeys.ToggleScreenOcr;
        set { _config.Hotkeys.ToggleScreenOcr = value; OnPropertyChanged(); }
    }

    /// <summary>Хоткей «распознать экран сейчас» — разовый проход без включения наблюдения.</summary>
    public string ScreenOcrRecognizeNowHotkey
    {
        get => _config.Hotkeys.ScreenOcrRecognizeNow;
        set { _config.Hotkeys.ScreenOcrRecognizeNow = value; OnPropertyChanged(); }
    }

    /// <summary>Движок OCR: "tesseract" | "windows". Неизвестные значения трактуются как tesseract.</summary>
    public string ScreenOcrEngine
    {
        get => _config.ScreenOcr.Engine;
        set { _config.ScreenOcr.Engine = value; OnPropertyChanged(); }
    }

    /// <summary>Дёрнуть INPC для ScreenOcrEnabled — хоткей меняет Config напрямую, без сеттера VM.</summary>
    public void NotifyScreenOcrEnabledChanged() => OnPropertyChanged(nameof(ScreenOcrEnabled));

    public bool ScreenOcrEnabled
    {
        get => _config.ScreenOcr.Enabled;
        set { _config.ScreenOcr.Enabled = value; OnPropertyChanged(); }
    }

    /// <summary>-1 = основной монитор; 0..N — конкретный монитор из списка.</summary>
    public int ScreenOcrMonitorIndex
    {
        get => _config.ScreenOcr.MonitorIndex;
        set { _config.ScreenOcr.MonitorIndex = value; OnPropertyChanged(); }
    }

    public int ScreenOcrPollIntervalMs
    {
        get => _config.ScreenOcr.PollIntervalMs;
        set { _config.ScreenOcr.PollIntervalMs = value; OnPropertyChanged(); }
    }

    /// <summary>Интервал опроса в секундах — для слайдера 0.5–10 с (конфиг хранит мс).</summary>
    public double ScreenOcrPollIntervalSeconds
    {
        get => _config.ScreenOcr.PollIntervalMs / 1000.0;
        set
        {
            _config.ScreenOcr.PollIntervalMs = (int)Math.Round(Math.Clamp(value, 0.5, 10.0) * 1000);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ScreenOcrPollIntervalMs));
        }
    }

    public double ScreenOcrChangeThreshold
    {
        get => _config.ScreenOcr.ChangeThreshold;
        set { _config.ScreenOcr.ChangeThreshold = value; OnPropertyChanged(); }
    }

    public double ScreenOcrCooldownSec
    {
        get => _config.ScreenOcr.CooldownSec;
        set { _config.ScreenOcr.CooldownSec = value; OnPropertyChanged(); }
    }

    /// <summary>Минимальная длина текста-кандидата (4–64 символов).</summary>
    public int ScreenOcrMinTextLength
    {
        get => _config.ScreenOcr.MinTextLength;
        set { _config.ScreenOcr.MinTextLength = Math.Clamp(value, 4, 64); OnPropertyChanged(); }
    }

    public bool ScreenOcrAutoAnswer
    {
        get => _config.ScreenOcr.AutoAnswer;
        set { _config.ScreenOcr.AutoAnswer = value; OnPropertyChanged(); }
    }

    /// <summary>Фоновое слежение за экраном (ScreenTextWatcher). Хоткей «распознать сейчас» от него не зависит.</summary>
    public bool ScreenOcrAutoWatch
    {
        get => _config.ScreenOcr.AutoWatchEnabled;
        set { _config.ScreenOcr.AutoWatchEnabled = value; OnPropertyChanged(); }
    }

    /// <summary>Полупрозрачный шар состояния в правом нижнем углу (скрыт от захвата экрана).</summary>
    public bool ScreenOcrShowIndicator
    {
        get => _config.ScreenOcr.ShowStatusIndicator;
        set { _config.ScreenOcr.ShowStatusIndicator = value; OnPropertyChanged(); }
    }

    /// <summary>Разделение собеседников (диаризация) на loopback-чанках. Opt-in.</summary>
    public bool SpeakerDiarizationEnabled
    {
        get => _config.SpeakerDiarization.Enabled;
        set { _config.SpeakerDiarization.Enabled = value; OnPropertyChanged(); OnPropertyChanged(nameof(SpeakerStatusText)); }
    }

    /// <summary>Бэкенд nemo-speech: "auto" | "cpu" | "vulkan" | "cuda". Только для Nemotron.</summary>
    public string SpeakerBackend
    {
        get => _config.SpeakerDiarization.NemotronBackend;
        set { _config.SpeakerDiarization.NemotronBackend = value; OnPropertyChanged(); OnPropertyChanged(nameof(SpeakerStatusText)); }
    }

    /// <summary>Статус диаризации для настроек: выкл/нет модели/готов (+бэкенд для Nemotron).
    /// VM живёт в Core (без WPF-ресурсов) — строки дублируют ключи L_SpeakerDiar_St_*
    /// из Strings.ru/en.xaml, выбор по Config.Ui.Language.</summary>
    public string SpeakerStatusText
    {
        get
        {
            var cfg = _config.SpeakerDiarization;
            if (!cfg.Enabled)
                return SpeakerTr("выключено", "disabled");
            // auto-порядок резолвера: cuda → vulkan → cpu; если диаризатор
            // уже работает — показываем фактический бэкенд через «→».
            var req = string.Equals(cfg.NemotronBackend, "auto", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(cfg.NemotronBackend)
                ? SpeakerTr("авто (CUDA→Vulkan→CPU)", "auto (CUDA→Vulkan→CPU)")
                : cfg.NemotronBackend.ToLowerInvariant();
            var act = Core.Speaker.NemotronDiarizer.LastActiveBackend;
            var be = act != null ? $"{req} → {act}" : req;
            if (ResolveNemotronModelPath() != null)
                return SpeakerTr($"Nemotron v3, {be}, модель найдена", $"Nemotron v3, {be}, model found");
            var shown = !string.IsNullOrWhiteSpace(cfg.NemotronModelPath)
                ? cfg.NemotronModelPath!
                : Path.Combine(AppContext.BaseDirectory, "models", NemotronModelFile);
            return SpeakerTr($"Nemotron v3, {be}, модель отсутствует: {shown}",
                             $"Nemotron v3, {be}, model missing: {shown}");
        }
    }

    // GGUF-модель Nemotron-3 (Sortformer) — имя совпадает с резолвером Nemotron-диаризатора.
    private const string NemotronModelFile = "Nemotron-3-Diarization.Q8_0.gguf";

    private string SpeakerTr(string ru, string en) =>
        string.Equals(_config.Ui.Language, "en", StringComparison.OrdinalIgnoreCase) ? en : ru;

    // Тот же каскад для GGUF Nemotron (контракт резолюции общий с Core-диаризатором).
    private string? ResolveNemotronModelPath()
    {
        var cfgPath = _config.SpeakerDiarization.NemotronModelPath;
        var appData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BrainstormBuddy");
        var candidates = new[]
        {
            cfgPath,
            Path.Combine(appData, "models", NemotronModelFile),
            Path.Combine(AppContext.BaseDirectory, "models", NemotronModelFile),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
                "artifacts", "speaker", NemotronModelFile)),
        };
        return candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c) && File.Exists(c));
    }

    public string ShowTrayIconHotkey
    {
        get => _config.Hotkeys.ShowTrayIcon;
        set { _config.Hotkeys.ShowTrayIcon = value; OnPropertyChanged(); }
    }

    /// <summary>Хоткей «Ask Memory» — окно вопроса к памяти (спека «ASK MEMORY»).</summary>
    public string AskMemoryHotkey
    {
        get => _config.Hotkeys.AskMemory;
        set { _config.Hotkeys.AskMemory = value; OnPropertyChanged(); }
    }

    /// <summary>Хоткей «Память вкл/выкл» — UseMemory для текущей встречи + дефолт.</summary>
    public string MemoryToggleHotkey
    {
        get => _config.Hotkeys.MemoryToggle;
        set { _config.Hotkeys.MemoryToggle = value; OnPropertyChanged(); }
    }

    /// <summary>Дёрнуть INPC для HideTrayIcon — хоткей возврата иконки меняет Config напрямую, без сеттера VM.</summary>
    public void NotifyHideTrayIconChanged() => OnPropertyChanged(nameof(HideTrayIcon));

    public int RateLimitSeconds
    {
        get => _config.Api.RateLimitSeconds;
        set { _config.Api.RateLimitSeconds = value; OnPropertyChanged(); }
    }

    public bool ClickThrough
    {
        get => _config.Ui.ClickThrough;
        set { _config.Ui.ClickThrough = value; OnPropertyChanged(); }
    }

    public int FontSize
    {
        get => _config.Ui.FontSize;
        set { _config.Ui.FontSize = value; OnPropertyChanged(); }
    }

    public bool ShowTimingLine
    {
        get => _config.Ui.ShowTimingLine;
        set { _config.Ui.ShowTimingLine = value; OnPropertyChanged(); }
    }

    public bool ShowQuestionTimingLine
    {
        get => _config.Ui.ShowQuestionTimingLine;
        set { _config.Ui.ShowQuestionTimingLine = value; OnPropertyChanged(); }
    }

    /// <summary>Футер оверлея «Токены за встречу · Контекст · часы» — отключаемый.</summary>
    public bool ShowSessionStats
    {
        get => _config.Ui.ShowSessionStats;
        set { _config.Ui.ShowSessionStats = value; OnPropertyChanged(); }
    }

    /// <summary>Живая скорость генерации (ток/с) в пузыре ответа — на стриме,
    /// шагах tool-loop и на готовом ответе (2.77.0, дефолт вкл).</summary>
    public bool ShowLiveTokenRate
    {
        get => _config.Ui.ShowLiveTokenRate;
        set { _config.Ui.ShowLiveTokenRate = value; OnPropertyChanged(); }
    }

    /// <summary>Строка таймингов стадий (STT/LLM/TTS, сек) в главном окне — 2.54.0.</summary>
    public bool ShowVoiceStageTimings
    {
        get => _config.Ui.ShowVoiceStageTimings;
        set { _config.Ui.ShowVoiceStageTimings = value; OnPropertyChanged(); }
    }

    /// <summary>Показывать источники прошлых встреч под ответом.</summary>
    public bool ShowMeetingSources
    {
        get => _config.Ui.ShowMeetingSources;
        set { _config.Ui.ShowMeetingSources = value; OnPropertyChanged(); }
    }

    /// <summary>Подмешивать реплики юзера (микрофон/поле ввода) в работающий
    /// ответ/цель — иначе каждая реплика ждёт отдельного ответа (2.74.0).</summary>
    public bool SteeringEnabled
    {
        get => _config.Ui.SteeringEnabled;
        set { _config.Ui.SteeringEnabled = value; OnPropertyChanged(); }
    }

    // Инженерный режим: показывать на главном оверлее тонкие настройки (слайдеры паузы/чанка,
    // пресеты скорости речи, эквалайзер). Применяется по «Сохранить».
    public bool EngineerMode
    {
        get => _config.Ui.EngineerMode;
        set { _config.Ui.EngineerMode = value; OnPropertyChanged(); }
    }

    // ===== Караоке-оверлей =====

    public bool KaraokeEnabled
    {
        get => _config.Karaoke.Enabled;
        set { _config.Karaoke.Enabled = value; OnPropertyChanged(); }
    }

    public string KaraokePosition
    {
        get => _config.Karaoke.Position;
        set { _config.Karaoke.Position = value; OnPropertyChanged(); }
    }

    public string KaraokeContentAnchor
    {
        get => _config.Karaoke.ContentAnchor;
        set { _config.Karaoke.ContentAnchor = value; OnPropertyChanged(); }
    }

    public int KaraokeWidthPct
    {
        get => _config.Karaoke.WidthPct;
        set { _config.Karaoke.WidthPct = value; OnPropertyChanged(); }
    }

    public int KaraokeHeightPct
    {
        get => _config.Karaoke.HeightPct;
        set { _config.Karaoke.HeightPct = value; OnPropertyChanged(); }
    }

    public double KaraokeFontSize
    {
        get => _config.Karaoke.FontSize;
        set { _config.Karaoke.FontSize = value; OnPropertyChanged(); }
    }

    public string KaraokeTextColor
    {
        get => _config.Karaoke.TextColor;
        set { _config.Karaoke.TextColor = value; OnPropertyChanged(); }
    }

    public string KaraokeAccentColor
    {
        get => _config.Karaoke.AccentColor;
        set { _config.Karaoke.AccentColor = value; OnPropertyChanged(); }
    }

    public string KaraokeFreshColor
    {
        get => _config.Karaoke.FreshColor;
        set { _config.Karaoke.FreshColor = value; OnPropertyChanged(); }
    }

    public string KaraokeOldLinesColor
    {
        get => _config.Karaoke.OldLinesColor;
        set { _config.Karaoke.OldLinesColor = value; OnPropertyChanged(); }
    }

    public string KaraokeBackgroundColor
    {
        get => _config.Karaoke.BackgroundColor;
        set { _config.Karaoke.BackgroundColor = value; OnPropertyChanged(); }
    }

    public double KaraokeBackgroundOpacity
    {
        get => _config.Karaoke.BackgroundOpacity;
        set { _config.Karaoke.BackgroundOpacity = value; OnPropertyChanged(); }
    }

    public bool KaraokeShowBackground
    {
        get => _config.Karaoke.ShowBackground;
        set { _config.Karaoke.ShowBackground = value; OnPropertyChanged(); }
    }

    public bool KaraokeTextShadow
    {
        get => _config.Karaoke.TextShadow;
        set { _config.Karaoke.TextShadow = value; OnPropertyChanged(); }
    }

    public double KaraokeOpacity
    {
        get => _config.Karaoke.Opacity;
        set { _config.Karaoke.Opacity = value; OnPropertyChanged(); }
    }

    public int KaraokeMaxLines
    {
        get => _config.Karaoke.MaxLines;
        set { _config.Karaoke.MaxLines = value; OnPropertyChanged(); }
    }

    public int KaraokeSlideDurationMs
    {
        get => _config.Karaoke.SlideDurationMs;
        set { _config.Karaoke.SlideDurationMs = value; OnPropertyChanged(); }
    }

    public int KaraokeFadeDurationMs
    {
        get => _config.Karaoke.FadeDurationMs;
        set { _config.Karaoke.FadeDurationMs = value; OnPropertyChanged(); }
    }

    public int KaraokeInnerPadding
    {
        get => _config.Karaoke.InnerPadding;
        set { _config.Karaoke.InnerPadding = value; OnPropertyChanged(); }
    }

    public int KaraokeMarginPx
    {
        get => _config.Karaoke.MarginPx;
        set { _config.Karaoke.MarginPx = value; OnPropertyChanged(); }
    }

    public string KaraokeTextAlignment
    {
        get => _config.Karaoke.TextAlignment;
        set { _config.Karaoke.TextAlignment = value; OnPropertyChanged(); }
    }

    public bool KaraokeShowAnswers
    {
        get => _config.Karaoke.ShowAnswers;
        set { _config.Karaoke.ShowAnswers = value; OnPropertyChanged(); }
    }

    public bool KaraokeShowQuestions
    {
        get => _config.Karaoke.ShowQuestions;
        set { _config.Karaoke.ShowQuestions = value; OnPropertyChanged(); }
    }

    public bool KaraokeShowUserLines
    {
        get => _config.Karaoke.ShowUserLines;
        set { _config.Karaoke.ShowUserLines = value; OnPropertyChanged(); }
    }

    public bool KaraokeHistoryFade
    {
        get => _config.Karaoke.HistoryFade;
        set { _config.Karaoke.HistoryFade = value; OnPropertyChanged(); }
    }

    public double KaraokeMinHistoryOpacity
    {
        get => _config.Karaoke.MinHistoryOpacity;
        set { _config.Karaoke.MinHistoryOpacity = value; OnPropertyChanged(); }
    }

    public int KaraokeHistoryLineCount
    {
        get => _config.Karaoke.HistoryLineCount;
        set { _config.Karaoke.HistoryLineCount = value; OnPropertyChanged(); }
    }

    public string KaraokeQuestionColor
    {
        get => _config.Karaoke.QuestionColor;
        set { _config.Karaoke.QuestionColor = value; OnPropertyChanged(); }
    }

    public bool KaraokeAgeColorFade
    {
        get => _config.Karaoke.AgeColorFade;
        set { _config.Karaoke.AgeColorFade = value; OnPropertyChanged(); }
    }

    public bool KaraokeShowMarker
    {
        get => _config.Karaoke.ShowMarker;
        set { _config.Karaoke.ShowMarker = value; OnPropertyChanged(); }
    }

    public bool KaraokeHiddenFromCapture
    {
        get => _config.Karaoke.HiddenFromCapture;
        set { _config.Karaoke.HiddenFromCapture = value; OnPropertyChanged(); }
    }

    public bool KaraokeClickThrough
    {
        get => _config.Karaoke.ClickThrough;
        set { _config.Karaoke.ClickThrough = value; OnPropertyChanged(); }
    }

    public bool KaraokeWordWrap
    {
        get => _config.Karaoke.WordWrap;
        set { _config.Karaoke.WordWrap = value; OnPropertyChanged(); }
    }

    // ===== Memory Properties =====

    public bool MemoryEnabled
    {
        get => _config.Memory.Enabled;
        set { _config.Memory.Enabled = value; OnPropertyChanged(); }
    }

    public bool MemoryDefaultUse
    {
        get => _config.Memory.DefaultUseMemory;
        set { _config.Memory.DefaultUseMemory = value; OnPropertyChanged(); }
    }

    public bool MemoryDefaultWrite
    {
        get => _config.Memory.DefaultWriteMemory;
        set { _config.Memory.DefaultWriteMemory = value; OnPropertyChanged(); }
    }

    public string MemorySaveMode
    {
        get => _config.Memory.SaveMode;
        set { _config.Memory.SaveMode = value; OnPropertyChanged(); }
    }

    public string MemoryReviewMode
    {
        get => _config.Memory.ReviewMode;
        set { _config.Memory.ReviewMode = value; OnPropertyChanged(); }
    }

    public string MemoryModelMode
    {
        get => _config.Memory.MemoryModelMode;
        set { _config.Memory.MemoryModelMode = value; OnPropertyChanged(); }
    }

    public string MemoryProviderId
    {
        get => _config.Memory.MemoryProviderId;
        set { _config.Memory.MemoryProviderId = value; OnPropertyChanged(); }
    }

    public string MemoryModel
    {
        get => _config.Memory.MemoryModel;
        set { _config.Memory.MemoryModel = value; OnPropertyChanged(); }
    }

    public string MemoryEmbeddingsMode
    {
        get => _config.Memory.EmbeddingsMode;
        set { _config.Memory.EmbeddingsMode = value; OnPropertyChanged(); }
    }

    /// <summary>Лимит символов извлечения фактов из ОДНОГО документа
    /// (Config.Attachments.FactExtractMaxChars; 0 → боевой дефолт 700 000).
    /// Документ больше лимита пропускается с заметкой, остальные извлекаются.</summary>
    public int FactExtractMaxChars
    {
        get => _config.Attachments.FactExtractMaxChars;
        set
        {
            _config.Attachments.FactExtractMaxChars = Math.Clamp(value, 10_000, 5_000_000);
            OnPropertyChanged();
            OnPropertyChanged(nameof(FactExtractMaxCharsText));
        }
    }

    /// <summary>Подпись лимита: «120 000 симв.» — точка рядом со слайдером.</summary>
    public string FactExtractMaxCharsText =>
        $"{_config.Attachments.FactExtractMaxChars:N0}";

    public string MemoryEmbeddingsModel
    {
        get => _config.Memory.EmbeddingsModel;
        set { _config.Memory.EmbeddingsModel = value; OnPropertyChanged(); }
    }

    /// <summary>Режим удержания E5 в RAM: alwaysloaded|balanced|memorysaver (спека §10-§13).</summary>
    public string MemoryLocalRuntimeMode
    {
        get => _config.Memory.LocalEmbeddingRuntimeMode;
        set { _config.Memory.LocalEmbeddingRuntimeMode = value; OnPropertyChanged(); }
    }

    /// <summary>Idle-выгрузка Balanced, минуты (1|5|10|30|60).</summary>
    public int MemoryLocalUnloadMinutes
    {
        get => _config.Memory.LocalEmbeddingUnloadAfterIdleMinutes;
        set { _config.Memory.LocalEmbeddingUnloadAfterIdleMinutes = value; OnPropertyChanged(); }
    }

    public bool MemoryAutoRecall
    {
        get => _config.Memory.AutoRecall;
        set { _config.Memory.AutoRecall = value; OnPropertyChanged(); }
    }

    /// <summary>Поиск по журналам прошлых встреч в контексте ответа (2.33.0).
    /// Старые конфиги без поля получают true — как в версиях до 2.33.</summary>
    public bool MeetingSearchEnabled
    {
        get => _config.Memory.MeetingSearchEnabled;
        set { _config.Memory.MeetingSearchEnabled = value; OnPropertyChanged(); }
    }

    /// <summary>Таймаут поиска по встречам, мс (2.33.0): 500-10000, дефолт 1500.
    /// Значение из конфига клампится при чтении и записи, чтобы ручная правка
    /// config.json не подвесила ответ на неразумное время.</summary>
    public int MeetingSearchTimeoutMs
    {
        get => Math.Clamp(_config.Memory.MeetingSearchTimeoutMs, 500, 10_000);
        set
        {
            _config.Memory.MeetingSearchTimeoutMs = Math.Clamp(value, 500, 10_000);
            OnPropertyChanged();
            OnPropertyChanged(nameof(MeetingSearchTimeoutMsText));
        }
    }

    /// <summary>Подпись текущего таймаута: «1 500 ms».</summary>
    public string MeetingSearchTimeoutMsText => $"{MeetingSearchTimeoutMs:N0} ms";

    /// <summary>Область поиска по журналам встреч (2.77.0): "active" — текущая
    /// сфера/проект и общие (дефолт), "all" — все сферы и проекты кроме
    /// изолированных, "global" — только Общий чат. Пустое/неизвестное → "active".</summary>
    public string MeetingSearchScope
    {
        get => _config.Memory.MeetingSearchScope ?? "active";
        set
        {
            _config.Memory.MeetingSearchScope = value?.Trim().ToLowerInvariant() switch
            {
                "all" => "all",
                "global" => "global",
                _ => "active",
            };
            OnPropertyChanged();
        }
    }

    public int MemoryRecallMaxTokens
    {
        get => _config.Memory.RecallMaxTokens;
        set { _config.Memory.RecallMaxTokens = value; OnPropertyChanged(); }
    }

    /// <summary>Бюджет памяти на автоматический ответ (промпт каждой реплики).
    /// Клампится 2000..16000: ниже — блок бесполезен, выше — съедает контекст LLM.</summary>
    public int MemoryAutoRecallBudget
    {
        get => _config.Memory.AutoRecallBudgetTokens;
        set
        {
            _config.Memory.AutoRecallBudgetTokens = Math.Clamp(value, 2000, 16000);
            OnPropertyChanged();
        }
    }

    /// <summary>Дополнительный бюджет, когда модель ищет сама (встроенные
    /// инструменты памяти): верхняя граница общего контекста памяти.</summary>
    public int MemoryExtraSearchBudget
    {
        get => _config.Memory.ExtraSearchBudgetTokens;
        set
        {
            _config.Memory.ExtraSearchBudgetTokens = Math.Clamp(value, 4000, 64000);
            OnPropertyChanged();
        }
    }

    /// <summary>Встроенные инструменты memory.search/meetings.search в чате.</summary>
    public bool MemoryBuiltinSearchTools
    {
        get => _config.Memory.BuiltinSearchTools;
        set { _config.Memory.BuiltinSearchTools = value; OnPropertyChanged(); }
    }

    public int MemoryRecallMaxItems
    {
        get => _config.Memory.RecallMaxItems;
        set { _config.Memory.RecallMaxItems = value; OnPropertyChanged(); }
    }

    /// <summary>§6.4: позиция слайдера «Максимум фактов» — 1..50; 51 = «Все»
    /// (все ACTIVE факты выбранного scope в пределах бюджета токенов; в конфиге
    /// хранится 0). Верхние 50 — честный предел «обычной» выдачи: больше
    /// контекст не влезает и без режима «Все».</summary>
    public int MemoryRecallMaxItemsUi
    {
        get => _config.Memory.RecallMaxItems <= 0 ? 51 : Math.Min(50, _config.Memory.RecallMaxItems);
        set
        {
            _config.Memory.RecallMaxItems = value >= 51 ? 0 : Math.Clamp(value, 1, 50);
            OnPropertyChanged();
            OnPropertyChanged(nameof(MemoryRecallMaxItems));
            OnPropertyChanged(nameof(MemoryRecallMaxItemsText));
        }
    }

    /// <summary>§6.4: интенсивность извлечения — 0=low,1=medium,2=high.</summary>
    public int MemoryExtractionIntensityIndex
    {
        get => (_config.Memory.ExtractionIntensity ?? "medium").Trim().ToLowerInvariant() switch
        {
            "low" => 0,
            "high" => 2,
            _ => 1,
        };
        set
        {
            _config.Memory.ExtractionIntensity = value switch
            {
                0 => "low",
                2 => "high",
                _ => "medium",
            };
            OnPropertyChanged();
        }
    }

    /// <summary>Подпись текущего значения «Максимум фактов»: число или «Все»
    /// (без лимита по числу, но в пределах бюджета токенов памяти).</summary>
    public string MemoryRecallMaxItemsText =>
        _config.Memory.RecallMaxItems <= 0
            ? UiText.Tr("Все (в пределах бюджета)", "All (within budget)")
            : _config.Memory.RecallMaxItems.ToString();

    public string MemoryTranscriptRetention
    {
        get => _config.Memory.TranscriptRetention;
        set { _config.Memory.TranscriptRetention = value; OnPropertyChanged(); }
    }

    public string MemoryRetention
    {
        get => _config.Memory.MemoryRetention;
        set { _config.Memory.MemoryRetention = value; OnPropertyChanged(); }
    }

    public int MemoryRetentionDays
    {
        get => _config.Memory.MemoryRetentionDays;
        set { _config.Memory.MemoryRetentionDays = value; OnPropertyChanged(); }
    }

    public double MemoryDedupeSimilarity
    {
        get => _config.Memory.DedupeSimilarity;
        set { _config.Memory.DedupeSimilarity = value; OnPropertyChanged(); }
    }

    public int MemoryJobStaleSec
    {
        get => _config.Memory.JobStaleSec;
        set { _config.Memory.JobStaleSec = value; OnPropertyChanged(); }
    }

    public long? MemoryActiveProjectId
    {
        get => _config.Memory.ActiveProjectId;
        set { _config.Memory.ActiveProjectId = value; OnPropertyChanged(); }
    }

    public string SystemPrompt
    {
        get => _config.Advanced.SystemPrompt;
        set { _config.Advanced.SystemPrompt = value; OnPropertyChanged(); }
    }

    private NamedPrompt? _selectedSystemPromptPreset;
    public NamedPrompt? SelectedSystemPromptPreset
    {
        get => _selectedSystemPromptPreset;
        set
        {
            if (!ReferenceEquals(_selectedSystemPromptPreset, value))
                SelectSystemPromptPreset(value, selectLinkedScenario: true);
        }
    }

    /// <summary>Explicit selection by the overlay or the self-config route, not profile restoration.</summary>
    public void ActivateSystemPromptPreset(NamedPrompt preset) => SelectSystemPromptPreset(preset, selectLinkedScenario: true);

    private void SelectSystemPromptPreset(NamedPrompt? preset, bool selectLinkedScenario)
    {
        _newEmptyPreset = null;
        _selectedSystemPromptPreset = preset;
        if (preset != null)
        {
            _currentSystemPrompt = _config.Advanced.SystemPrompt = preset.Content;
            _config.Advanced.ActiveSystemPromptName = preset.Name;
            if (selectLinkedScenario && FindLinkedScenario(preset) is { } scenario) ActiveScenarioId = scenario.Id;
            OnPropertyChanged(nameof(CurrentSystemPrompt));
        }
        PresetNameDraft = preset?.Name ?? string.Empty;
        OnPropertyChanged(nameof(SelectedSystemPromptPreset));
    }

    private ScenarioConfig? FindLinkedScenario(NamedPrompt preset)
    {
        // Don't infer links from similar localized labels. Unlinked presets leave the role scenario alone.
        var id = preset.AgentScenarioId ?? (preset.Name switch
        {
            AssistantPresetName => "ai_assistant",
            "Собеседование: шпаргалка" => ScenarioConfig.InterviewId,
            "Мозговой штурм" => "brainstorm",
            "Обучение (лекция)" => "training",
            _ => null
        });
        return id == null ? null : _config.MultiAgent.Scenarios.FirstOrDefault(s => s.Id == id);
    }

    private string _presetNameDraft = string.Empty;
    private NamedPrompt? _newEmptyPreset;

    public string PresetNameDraft
    {
        get => _presetNameDraft;
        set { _presetNameDraft = value; OnPropertyChanged(); }
    }

    public bool ApplyPresetNameDraft()
    {
        if (_selectedSystemPromptPreset is not { } preset) return true;
        var name = PresetNameDraft.Trim();
        if (name == preset.Name) return true;
        if (name.Length == 0 || SystemPromptPresets.Any(p => p != preset && p.Name == name)) return false;
        preset.Name = name;
        PresetNameDraft = name;
        return true;
    }
    public void CommitNewPresetName()
    {
        if (_newEmptyPreset != null) ApplyPresetNameDraft();
    }


    private string _currentSystemPrompt = string.Empty;
    public string CurrentSystemPrompt
    {
        get => _currentSystemPrompt;
        set
        {
            _currentSystemPrompt = value;
            _config.Advanced.SystemPrompt = value;
            if (_selectedSystemPromptPreset != null)
            {
                _selectedSystemPromptPreset.Content = value;
            }
            OnPropertyChanged();
        }
    }

    public void SaveAsNewPreset(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return;
        if (_newEmptyPreset is { } draft && !SystemPromptPresets.Any(p => p != draft && p.Name == name))
        {
            PresetNameDraft = name;
            ApplyPresetNameDraft();
            _newEmptyPreset = null;
            return;
        }
        var existing = SystemPromptPresets.FirstOrDefault(p => p.Name == name);
        if (existing != null)
        {
            existing.Content = CurrentSystemPrompt;
        }
        else
        {
            AddPreset(name, CurrentSystemPrompt);
        }
        PresetNameDraft = SelectedSystemPromptPreset?.Name ?? string.Empty;
    }

    public void CreateEmptyPreset(string baseName)
    {
        var name = baseName;
        for (var i = 2; SystemPromptPresets.Any(p => p.Name == name); i++)
            name = $"{baseName} ({i})";
        var prompt = AddPreset(name, string.Empty);
        SelectedSystemPromptPreset = prompt;
        _newEmptyPreset = prompt;
    }

    private NamedPrompt AddPreset(string name, string content)
    {
        var prompt = new NamedPrompt { Name = name, Content = content };
        _config.Advanced.SystemPromptPresets.Add(prompt);
        TrackPreset(prompt);
        return prompt;
    }

    private void TrackPreset(NamedPrompt prompt)
    {
        _systemPromptPresets.Add(prompt);
        prompt.PropertyChanged += OnPromptChanged;
        SyncPromptScenario(prompt);
    }

    private void OnPromptChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not NamedPrompt prompt) return;
        if (e.PropertyName == nameof(NamedPrompt.Name) && ReferenceEquals(prompt, _selectedSystemPromptPreset))
            _config.Advanced.ActiveSystemPromptName = prompt.Name;
        SyncPromptScenario(prompt);
    }

    private const string PromptScenarioPrefix = "prompt:";
    private readonly Dictionary<NamedPrompt, (string Name, string Content)> _linkedPresetValues = new();

    private void SyncPromptScenario(NamedPrompt prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt.Name)) return;
        var id = prompt.AgentScenarioId;
        if (string.IsNullOrWhiteSpace(id))
        {
            if (DefaultPromptPresets.Any(p => p.Name == prompt.Name)) return;
            id = prompt.AgentScenarioId = $"{PromptScenarioPrefix}{Guid.NewGuid():N}";
        }
        else if (!id.StartsWith(PromptScenarioPrefix, StringComparison.Ordinal)) return;

        bool wasTracked = _linkedPresetValues.TryGetValue(prompt, out var previous);
        _linkedPresetValues[prompt] = (prompt.Name, prompt.Content);

        var scenario = _config.MultiAgent.Scenarios.FirstOrDefault(s => s.Id == id);
        if (scenario == null)
        {
            scenario = new ScenarioConfig { Id = id, Name = prompt.Name,
                Agents = [new AgentConfig { Id = id, Name = prompt.Name, SystemPrompt = prompt.Content, Enabled = false }] };
            // Runtime reads the config on an audio worker; publish a new list, not an in-place mutation.
            _config.MultiAgent.Scenarios = [.. _config.MultiAgent.Scenarios, scenario];
            _scenarios.Add(scenario);
            return;
        }

        scenario.Name = prompt.Name;
        // Mirror only untouched generated defaults, never overwrite a separately edited specialist.
        if (wasTracked && scenario.Agents.FirstOrDefault(a => a.Id == id) is { } agent)
        {
            if (agent.Name == previous.Name) agent.Name = prompt.Name;
            if (agent.SystemPrompt == previous.Content) agent.SystemPrompt = prompt.Content;
        }
    }

    public void DeleteSelectedPreset()
    {
        if (_selectedSystemPromptPreset is not { } preset) return;
        preset.PropertyChanged -= OnPromptChanged;
        _linkedPresetValues.Remove(preset);
        _config.Advanced.SystemPromptPresets.Remove(preset);
        SelectSystemPromptPreset(_systemPromptPresets.FirstOrDefault(p => p != preset), selectLinkedScenario: false);
        _systemPromptPresets.Remove(preset);
        if (preset.AgentScenarioId is { } id && id.StartsWith(PromptScenarioPrefix, StringComparison.Ordinal)
            && _scenarios.FirstOrDefault(s => s.Id == id) is { } scenario)
        {
            _config.MultiAgent.Scenarios = _config.MultiAgent.Scenarios.Where(s => s.Id != id).ToList();
            if (ActiveScenarioId == id)
                ActiveScenarioId = _config.MultiAgent.Scenarios.FirstOrDefault()?.Id ?? string.Empty;
            _scenarios.Remove(scenario);
        }
        if (_selectedSystemPromptPreset == null) _config.Advanced.ActiveSystemPromptName = string.Empty;
    }

    private string _selectedPreset = "Custom";
    public string SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            _selectedPreset = value;
            ApplyPreset(value);
            OnPropertyChanged();
        }
    }

    private string _connectionStatus = string.Empty;
    public string ConnectionStatus
    {
        get => _connectionStatus;
        set { _connectionStatus = value; OnPropertyChanged(); }
    }

    private bool _isApiKeyVisible;
    public bool IsApiKeyVisible
    {
        get => _isApiKeyVisible;
        set { _isApiKeyVisible = value; OnPropertyChanged(); }
    }

    private string _currentRms = "0.000";
    public string CurrentRms
    {
        get => _currentRms;
        set { _currentRms = value; OnPropertyChanged(); }
    }

    public bool IsLocalSttEnabled
    {
        get => _config.LocalStt.Enabled;
        set { _config.LocalStt.Enabled = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsLocalSttDisabled)); }
    }

    public bool IsLocalSttDisabled => !IsLocalSttEnabled;

    public string LocalSttModel
    {
        get => _config.LocalStt.Model;
        set { _config.LocalStt.Model = value; OnPropertyChanged(); }
    }

    public ObservableCollection<string> LocalSttModels { get; } = new()
    {
        "gigaam-v2",
        "gigaam-e2e"
    };

    private string _localSttStatus = "Остановлен";
    public string LocalSttStatus
    {
        get => _localSttStatus;
        set { _localSttStatus = value; OnPropertyChanged(); }
    }

    private string _localSttBuildLog = string.Empty;
    public string LocalSttBuildLog
    {
        get => _localSttBuildLog;
        set { _localSttBuildLog = value; OnPropertyChanged(); }
    }

    private string _localSttCpu = "-";
    public string LocalSttCpu
    {
        get => _localSttCpu;
        set { _localSttCpu = value; OnPropertyChanged(); }
    }

    private string _localSttRam = "-";
    public string LocalSttRam
    {
        get => _localSttRam;
        set { _localSttRam = value; OnPropertyChanged(); }
    }

    private string _localSttPing = "-";
    public string LocalSttPing
    {
        get => _localSttPing;
        set { _localSttPing = value; OnPropertyChanged(); }
    }

    private string _localSttUptime = "-";
    public string LocalSttUptime
    {
        get => _localSttUptime;
        set { _localSttUptime = value; OnPropertyChanged(); }
    }

    private string _localSttTestResult = string.Empty;
    public string LocalSttTestResult
    {
        get => _localSttTestResult;
        set { _localSttTestResult = value; OnPropertyChanged(); }
    }

    public void UpdateRms(double rms)
    {
        CurrentRms = rms.ToString("F3");
        OnPropertyChanged(nameof(CurrentRms));
    }

    // Живой эффективный порог детекции (в авто-режиме — калиброванный). Обновляется из App
    // тем же таймером, что и RMS; настройки показывают его вместо статичного ползунка.
    private double _liveEffectiveThreshold = 0.01;
    public double LiveEffectiveThreshold
    {
        get => _liveEffectiveThreshold;
        set { _liveEffectiveThreshold = value; OnPropertyChanged(); }
    }
    public void UpdateEffectiveThreshold(double threshold)
    {
        LiveEffectiveThreshold = threshold;
    }

    public void UpdateConfig(AppConfig config)
    {
        if (!ReferenceEquals(_config, config))
        {
            _config.MultiAgent.ActiveScenarioChanged -= NotifyActiveScenarioChanged;
            _config = config;
            _config.MultiAgent.ActiveScenarioChanged += NotifyActiveScenarioChanged;
            LoadPromptsAndScenarios();
        }
        ReloadBuddyVoiceCommands();
        ReloadBuddyOverrides();
        OnPropertyChanged(string.Empty);
    }

    private void ApplyPreset(string preset)
    {
        // Пресеты задают ТОЛЬКО LLM (BaseUrl/ChatModel). STT настраивается отдельно в разделе
        // «Распознавание речи (STT)» — пресет его не трогает (иначе затирал бы адрес пользователя).
        switch (preset)
        {
            case "Groq (openai/gpt-oss-120b, t-one)":
                BaseUrl = "https://api.groq.com/openai/v1";
                ChatModel = "openai/gpt-oss-120b";
                break;
            case "OpenAI (gpt-4o-mini, t-one)":
                BaseUrl = "https://api.openai.com/v1";
                ChatModel = "gpt-4o-mini";
                break;
            case "OpenRouter (openai/gpt-oss-120b, t-one)":
                BaseUrl = "https://openrouter.ai/api/v1";
                ChatModel = "openai/gpt-oss-120b";
                break;
            case "OpenRouter (openrouter/free, t-one)":
                BaseUrl = "https://openrouter.ai/api/v1";
                ChatModel = "openrouter/free";
                break;
            case "NVIDIA NIM (meta/llama-3.3-70b-instruct, t-one)":
                BaseUrl = "https://integrate.api.nvidia.com/v1";
                ChatModel = "meta/llama-3.3-70b-instruct";
                break;
            case "LocalAI (local model, t-one)":
                BaseUrl = "http://localhost:8080/v1";
                ChatModel = "gpt-4o-mini";
                break;
        }
    }

    private string DetectPreset()
    {
        if (_config.Api.BaseUrl.Contains("groq.com")) return _presets[0];
        if (_config.Api.BaseUrl.Contains("api.openai.com")) return _presets[1];
        if (_config.Api.BaseUrl.Contains("openrouter.ai"))
            return _config.Api.ChatModel.Contains("gpt-oss") ? _presets[2] : _presets[3];
        if (_config.Api.BaseUrl.Contains("integrate.api.nvidia.com")) return _presets[4];
        if (_config.Api.BaseUrl.Contains("localhost")) return _presets[5];
        return _presets[6];
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name ?? string.Empty));

    // ===== Multi-Agent Properties =====

    public bool IsMultiAgentEnabled
    {
        get => _config.MultiAgent.Enabled;
        set { _config.MultiAgent.Enabled = value; OnPropertyChanged(); }
    }

    public string ActiveScenarioId
    {
        get => _config.MultiAgent.ActiveScenarioId;
        set
        {
            if (value == null) return;
            _config.MultiAgent.ActiveScenarioId = value;
        }
    }

    private void NotifyActiveScenarioChanged()
    {
        OnPropertyChanged(nameof(ActiveScenarioId));
        OnPropertyChanged(nameof(ActiveScenario));
        OnPropertyChanged(nameof(ActiveScenarioAgents));
        OnPropertyChanged(nameof(IsInterviewScenario));
    }

    public bool IsInterviewScenario => ActiveScenario?.Id == ScenarioConfig.InterviewId;

    public bool InterviewFastMode
    {
        get => _config.MultiAgent.InterviewFastMode;
        set { _config.MultiAgent.InterviewFastMode = value; OnPropertyChanged(); }
    }

    public ScenarioConfig? ActiveScenario => _config.MultiAgent.Scenarios.FirstOrDefault(s => s.Id == ActiveScenarioId);

    public ReadOnlyObservableCollection<ScenarioConfig> Scenarios { get; }

    public IReadOnlyList<AgentConfig> ActiveScenarioAgents => ActiveScenario is { } scenario
        ? scenario.Agents.ToArray() : Array.Empty<AgentConfig>();

    public void AddScenarioSpecialist()
    {
        if (ActiveScenario == null) return;
        ActiveScenario.Agents.Add(new AgentConfig { Id = Guid.NewGuid().ToString("N"), Name = UiText.Tr("Новый специалист", "New specialist"), MaxWords = 50, Enabled = false });
        OnPropertyChanged(nameof(ActiveScenarioAgents));
    }

    public void RemoveScenarioSpecialist(AgentConfig role)
    {
        if (ActiveScenario?.Agents.Remove(role) == true) OnPropertyChanged(nameof(ActiveScenarioAgents));
    }

    // User Profile
    public string UserProfileSummary
    {
        get => _config.MultiAgent.UserProfile.Summary;
        set { _config.MultiAgent.UserProfile.Summary = value; OnPropertyChanged(); }
    }
    public string UserProfileCannotDo
    {
        get => _config.MultiAgent.UserProfile.CannotDo;
        set { _config.MultiAgent.UserProfile.CannotDo = value; OnPropertyChanged(); }
    }
    public ObservableCollection<string> UserProfileCases => new(_config.MultiAgent.UserProfile.Cases);
    public ObservableCollection<string> UserProfileTechSkills => new(_config.MultiAgent.UserProfile.TechnicalSkills);
    public ObservableCollection<string> UserProfileSoftSkills => new(_config.MultiAgent.UserProfile.SoftSkills);
    // Резюме во всех сценариях главного чата (снято — только «Собеседование»).
    public bool UserProfileAllScenarios
    {
        get => _config.MultiAgent.UserProfileAllScenarios;
        set { _config.MultiAgent.UserProfileAllScenarios = value; OnPropertyChanged(); }
    }


    // ===== Сессионный LLM-лог (Настройки → Диагностика) =====
    // Храним готовые СТРОКИ, а не объекты: пишут два источника с разными форматами
    // (одиночный LLM через событие OpenAiClient.Exchange и мульти-агент через LlmLogEntry),
    // а показывается всё одним TextBox. Новые записи сверху. Лимит ~200 — защита памяти
    // на долгих сессиях; для истории есть файловый app.log.
    private readonly List<string> _llmLogLines = new();
    private const int MaxLlmLogLines = 200;

    private string _llmLogText = "";
    public string LlmLogText
    {
        get => _llmLogText;
        set { _llmLogText = value; OnPropertyChanged(); }
    }

    public void AddLlmLogLine(string line)
    {
        _llmLogLines.Insert(0, line);
        while (_llmLogLines.Count > MaxLlmLogLines) _llmLogLines.RemoveAt(_llmLogLines.Count - 1);
        UpdateLlmLogText();
    }

    public void AddLlmLog(LlmLogEntry entry) => AddLlmLogLine(entry.Format());

    public void ClearLlmLogs()
    {
        _llmLogLines.Clear();
        UpdateLlmLogText();
    }

    private void UpdateLlmLogText()
        => LlmLogText = string.Join(Environment.NewLine, _llmLogLines);

    // ===== BuddyTools (BB-079): единые инструменты Voice / Main LLM =====
    // Режимы политики для выбора в UI. AskEach — дефолт и результат нормализации
    // неизвестных значений в ConfigLoader.Validate; AllowAll никогда не дефолт.
    public static readonly IReadOnlyList<string> BuddyPolicyModes =
        new[] { "AllowAll", "AskEach", "Deny" };

    public string BuddyVoicePolicy
    {
        get => _config.BuddyTools.VoicePolicy;
        set { _config.BuddyTools.VoicePolicy = value; OnPropertyChanged(); }
    }

    public string BuddyMainLlmPolicy
    {
        get => _config.BuddyTools.MainLlmPolicy;
        set { _config.BuddyTools.MainLlmPolicy = value; OnPropertyChanged(); }
    }

    public string BuddyMemoryPolicy
    {
        get => _config.BuddyTools.MemoryToolsPolicy;
        set { _config.BuddyTools.MemoryToolsPolicy = value; OnPropertyChanged(); }
    }

    /// <summary>Разрешённые корни file.* — многострочный текст, по строке на root.</summary>
    public string BuddyFileRoots
    {
        get => string.Join(Environment.NewLine, _config.BuddyTools.FileRoots ??= new List<string>());
        set
        {
            _config.BuddyTools.FileRoots = value
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            OnPropertyChanged();
        }
    }

    public bool BuddyDesktopObservation
    {
        get => _config.BuddyTools.DesktopObservationEnabled;
        set { _config.BuddyTools.DesktopObservationEnabled = value; OnPropertyChanged(); }
    }

    /// <summary>BB-082: управление окнами Windows (desktop_click/type/...) — строго opt-in.</summary>
    public bool BuddyDesktopControlEnabled
    {
        get => _config.BuddyTools.DesktopControlEnabled;
        set { _config.BuddyTools.DesktopControlEnabled = value; OnPropertyChanged(); }
    }
    /// <summary>OS-инструменты (os.launch/os.command и др.) — отдельный выключатель.</summary>
    public bool BuddyOsCommandsEnabled
    {
        get => _config.BuddyTools.OsCommandsEnabled;
        set { _config.BuddyTools.OsCommandsEnabled = value; OnPropertyChanged(); }
    }

    /// <summary>Глобальный allowlist команд os.command — многострочный текст,
    /// по строке на команду/префикс («git status», «python»). Пусто = все команды.</summary>
    public string BuddyOsCommandAllowlist
    {
        get => string.Join(Environment.NewLine, _config.BuddyTools.OsCommandAllowlist ??= new List<string>());
        set
        {
            _config.BuddyTools.OsCommandAllowlist = value
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            OnPropertyChanged();
        }
    }

    /// <summary>Таймаут os.command в секундах; 0 = без лимита.</summary>
    public int BuddyOsCommandTimeoutSeconds
    {
        get => _config.BuddyTools.OsCommandTimeoutSeconds;
        set { _config.BuddyTools.OsCommandTimeoutSeconds = Math.Max(0, value); OnPropertyChanged(); }
    }

    /// <summary>Лимит символов на поток вывода os.command; 0 = без лимита.</summary>
    public int BuddyOsCommandOutputMaxChars
    {
        get => _config.BuddyTools.OsCommandOutputMaxChars;
        set { _config.BuddyTools.OsCommandOutputMaxChars = Math.Max(0, value); OnPropertyChanged(); }
    }

    /// <summary>Кеп аргумента lines у file_read; 0 = без лимита.</summary>
    public int BuddyFileReadMaxLines
    {
        get => _config.BuddyTools.FileReadMaxLines;
        set { _config.BuddyTools.FileReadMaxLines = Math.Max(0, value); OnPropertyChanged(); }
    }

    /// <summary>Кеп аргумента limit у file_grep; 0 = без лимита.</summary>
    public int BuddyFileGrepMaxMatches
    {
        get => _config.BuddyTools.FileGrepMaxMatches;
        set { _config.BuddyTools.FileGrepMaxMatches = Math.Max(0, value); OnPropertyChanged(); }
    }

    /// <summary>Сколько файлов максимум сканирует file_grep; 0 = без лимита.</summary>
    public int BuddyFileGrepMaxFiles
    {
        get => _config.BuddyTools.FileGrepMaxFiles;
        set { _config.BuddyTools.FileGrepMaxFiles = Math.Max(0, value); OnPropertyChanged(); }
    }


    // Групповые/поштучные override'ы политик: редактируются как список строк,
    // в конфиге — Dictionary ConfigKey→policy (ключ может нести префикс актора
    // «Voice:»/«MainLlm:»; без префикса правило общее для обоих акторов).
    // Синк живой (CollectionChanged + PropertyChanged строк): словарь всегда
    // отражает UI, Save лишь пишет _config.
    private readonly ObservableCollection<BuddyPolicyOverrideRow> _buddyGroupOverrides = new();
    private readonly ObservableCollection<BuddyPolicyOverrideRow> _buddyToolOverrides = new();
    private bool _buddyOverridesSyncing;
    public ObservableCollection<BuddyPolicyOverrideRow> BuddyGroupOverrides => _buddyGroupOverrides;
    public ObservableCollection<BuddyPolicyOverrideRow> BuddyToolOverrides => _buddyToolOverrides;

    /// <summary>Перечитать строки override'ов из конфига после внешних грантов
    /// (карточка «всегда разрешать», SaveToolPolicyGrant): открытый редактор
    /// разрешений сразу показывает новую строку — грант отзывается там же.</summary>
    public void RefreshBuddyOverrides() => ReloadBuddyOverrides();

    private void ReloadBuddyOverrides()
    {
        _config.BuddyTools ??= new BuddyToolsConfig();
        _buddyOverridesSyncing = true;
        try
        {
            _buddyGroupOverrides.Clear();
            foreach (var kv in _config.BuddyTools.GroupOverrides ?? new())
                _buddyGroupOverrides.Add(new BuddyPolicyOverrideRow(kv.Key, kv.Value));
            _buddyToolOverrides.Clear();
            foreach (var kv in _config.BuddyTools.ToolOverrides ?? new())
                _buddyToolOverrides.Add(new BuddyPolicyOverrideRow(kv.Key, kv.Value));
        }
        finally
        {
            _buddyOverridesSyncing = false;
        }
    }

    private void OnBuddyOverridesChanged(object? sender,
        System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
            foreach (var r in e.OldItems.OfType<BuddyPolicyOverrideRow>())
                r.PropertyChanged -= OnBuddyOverrideRowChanged;
        if (e.NewItems != null)
            foreach (var r in e.NewItems.OfType<BuddyPolicyOverrideRow>())
                r.PropertyChanged += OnBuddyOverrideRowChanged;
        SyncBuddyOverridesToConfig();
    }

    private void OnBuddyOverrideRowChanged(object? sender, PropertyChangedEventArgs e)
        => SyncBuddyOverridesToConfig();

    private void SyncBuddyOverridesToConfig()
    {
        if (_buddyOverridesSyncing) return;
        _config.BuddyTools.GroupOverrides = BuildOverrideMap(_buddyGroupOverrides, "Inherit");
        _config.BuddyTools.ToolOverrides = BuildOverrideMap(_buddyToolOverrides, "AskEach");
    }

    private static Dictionary<string, string> BuildOverrideMap(
        IEnumerable<BuddyPolicyOverrideRow> rows, string fallbackPolicy)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            // Канонический ключ включает префикс актора («Voice:»/«MainLlm:»):
            // resolver провайдера сначала ищет квалифицированную запись, потом
            // общую. Поздняя строка перезаписывает раннюю с тем же ConfigKey.
            // Строка без суффикса-ключа пропускается — «Voice:» сам по себе не ключ.
            var suffix = (r.Key ?? "").Trim();
            if (suffix.Length == 0) continue;
            var key = (r.ConfigKey ?? "").Trim();
            var policy = (r.Policy ?? "").Trim();
            map[key] = policy.Length == 0 ? fallbackPolicy : policy;
        }
        return map;
    }


    // Редактируемый список команд: add/remove через коллекцию сразу пишет в конфиг
    // (CollectionChanged → перезапись списка); правки полей — по ссылке на те же объекты.
    private readonly ObservableCollection<BuddyVoiceCommand> _buddyVoiceCommands = new();
    private bool _buddyVoiceCommandsSyncing;
    public ObservableCollection<BuddyVoiceCommand> BuddyVoiceCommands => _buddyVoiceCommands;

    private void ReloadBuddyVoiceCommands()
    {
        _config.BuddyTools ??= new BuddyToolsConfig();
        _config.BuddyTools.VoiceCommands ??= new List<BuddyVoiceCommand>();
        _buddyVoiceCommandsSyncing = true;
        try
        {
            _buddyVoiceCommands.Clear();
            foreach (var c in _config.BuddyTools.VoiceCommands)
                _buddyVoiceCommands.Add(c);
        }
        finally
        {
            _buddyVoiceCommandsSyncing = false;
        }
    }

    private void OnBuddyVoiceCommandsChanged(object? sender,
        System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => SyncBuddyVoiceCommandsToConfig();

    private void SyncBuddyVoiceCommandsToConfig()
    {
        if (_buddyVoiceCommandsSyncing) return;
        var list = _config.BuddyTools.VoiceCommands ??= new List<BuddyVoiceCommand>();
        list.Clear();
        list.AddRange(_buddyVoiceCommands);
    }

    // ===== MCP =====
    public bool McpEnabled
    {
        get => _config.Mcp.Enabled;
        set { _config.Mcp.Enabled = value; OnPropertyChanged(); }
    }

    // bb059: бюджет чатового tool-loop (ранее жёстко зашит McpTaskBudget.Chat).
    // 0 = без лимита (хост передаёт null в baseBudget).
    /// <summary>Лимит суммарных токенов tool-loop за ответ чата; 0 = без лимита.</summary>
    public int McpChatMaxTokens
    {
        get => _config.Mcp.ChatMaxTokens;
        set { _config.Mcp.ChatMaxTokens = Math.Max(0, value); OnPropertyChanged(); }
    }

    /// <summary>Лимит активных секунд tool-loop; 0 = без лимита.</summary>
    public int McpChatMaxActiveSeconds
    {
        get => _config.Mcp.ChatMaxActiveSeconds;
        set { _config.Mcp.ChatMaxActiveSeconds = Math.Max(0, value); OnPropertyChanged(); }
    }

    /// <summary>Лимит шагов (вызовов инструментов) за ответ чата; 0 = без лимита.</summary>
    public int McpChatMaxSteps
    {
        get => _config.Mcp.ChatMaxSteps;
        set { _config.Mcp.ChatMaxSteps = Math.Max(0, value); OnPropertyChanged(); }
    }


    private readonly System.Collections.ObjectModel.ObservableCollection<McpIncomingRow> _mcpIncoming = new();
    private readonly System.Collections.ObjectModel.ObservableCollection<McpOutgoingRow> _mcpOutgoing = new();
    private readonly System.Collections.ObjectModel.ObservableCollection<McpJobRow> _mcpJobs = new();

    public System.Collections.ObjectModel.ObservableCollection<McpIncomingRow> McpIncomingConnections => _mcpIncoming;
    public System.Collections.ObjectModel.ObservableCollection<McpOutgoingRow> McpOutgoingServers => _mcpOutgoing;
    public System.Collections.ObjectModel.ObservableCollection<McpJobRow> McpPendingJobs => _mcpJobs;

    /// <summary>Хранилище токенов MCP — нужно для маски токена в карточке (может быть null).</summary>
    public BrainstormBuddy.Core.Mcp.McpPermissionStore? McpPermissions { get; set; }

    /// <summary>Имя входящего канала (named pipe) — показывается в карточке подключения.</summary>
    public string? McpIncomingPipe { get; set; }

    /// <summary>Корень данных приложения — пути, доступные подключению.</summary>
    public string? McpDataRoot { get; set; }

    /// <summary>Маска токена подключения для карточки (сам токен не показываем).</summary>
    private string MaskToken(string connectionId)
    {
        var store = McpPermissions;
        if (store == null) return "неизвестно";
        try
        {
            if (!store.HasGrant(connectionId)) return "не выдан";
            var token = store.TryRevealToken(connectionId);
            if (string.IsNullOrEmpty(token)) return "не выдан";
            return "••••" + token[^4..];
        }
        catch { return "неизвестно"; }
    }

    /// <summary>Перечитать карточки MCP из конфига (после мастера/отзыва).</summary>
    public void RefreshMcpLists()
    {
        _mcpIncoming.Clear();
        foreach (var c in _config.Mcp.Connections)
            _mcpIncoming.Add(new McpIncomingRow
            {
                Id = c.Id,
                Name = string.IsNullOrWhiteSpace(c.Name) ? c.ClientKind : c.Name,
                ScopeSummary = c.Scope,
                StatusText = c.Suspended ? "Suspended" : (c.LastSeenUtc == null ? "Never seen" : $"Seen {c.LastSeenUtc:yyyy-MM-dd HH:mm} UTC"),
                RightsText = c.Rights.Count == 0
                    ? "нет прав"
                    : string.Join(", ", c.Rights) + (c.MemoryIncluded ? " + память" : ""),
                ChannelText = McpIncomingPipe == null
                    ? "канал не запущен"
                    : $"named pipe {McpIncomingPipe}",
                TokenText = MaskToken(c.Id),
                PathsText = McpDataRoot ?? "",
            });
        _mcpOutgoing.Clear();
        foreach (var s in _config.Mcp.OutgoingServers)
            _mcpOutgoing.Add(new McpOutgoingRow
            {
                Id = s.Id, Name = s.Name, Enabled = s.Enabled,
                StatusText = s.Enabled ? s.Transport : "Disabled",
            });
    }
}

public class LlmLogEntry
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string ScenarioName { get; set; } = "";
    public string AgentName { get; set; } = "";
    public string Color { get; set; } = "";
    public string UserText { get; set; } = "";
    public string SystemPrompt { get; set; } = "";
    public string Response { get; set; } = "";
    public long LatencyMs { get; set; }
    public bool IsSilent { get; set; }
    public bool IsError { get; set; }
    public string Status => IsError ? "✗" : "✓";
    public string DisplayText => IsSilent ? "[SILENT]" : Response;

    public string Format()
    {
        var ts = Timestamp.ToString("HH:mm:ss");
        return $"[{ts}] SCENARIO={ScenarioName} AGENT={AgentName} STATUS={(IsError ? "ERR" : "200")} TIME={LatencyMs}ms\nSYSTEM: {SystemPrompt}\nUSER: {UserText}\nRESPONSE: {DisplayText}\n";
    }
}

/// <summary>
/// Строка карточки входящего подключения. Статус (текст + вид) меняется
/// живьём, когда приходит реальный запрос агента, поэтому строка умеет
/// уведомлять UI (INPC) — карточка обновляется без переоткрытия окна.
/// </summary>
public sealed class McpIncomingRow : INotifyPropertyChanged
{
    private string _statusText = "";
    private string _statusKind = "muted";

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ScopeSummary { get; set; } = "";

    /// <summary>Человекочитаемый статус подключения («Подключено · 20.10.2026 19:14»).</summary>
    public string StatusText
    {
        get => _statusText;
        set { if (_statusText == value) return; _statusText = value; Changed(nameof(StatusText)); }
    }

    /// <summary>Вид статуса для окраски: muted|ok|warn|error.</summary>
    public string StatusKind
    {
        get => _statusKind;
        set { if (_statusKind == value) return; _statusKind = value; Changed(nameof(StatusKind)); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Права подключения (read, add-fact, change, delete) + память.</summary>
    public string RightsText { get; set; } = "";

    /// <summary>Канал, по которому агент подключается (named pipe / HTTP).</summary>
    public string ChannelText { get; set; } = "";

    /// <summary>Токен в маскированном виде + состояние выдачи.</summary>
    public string TokenText { get; set; } = "";

    /// <summary>Пути данных, доступные подключению.</summary>
    public string PathsText { get; set; } = "";

    private void Changed(string property) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

public sealed class McpOutgoingRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string StatusText { get; set; } = "";
    public bool Enabled { get; set; }
}

public sealed class McpJobRow
{
    public string Id { get; set; } = "";
    public string Summary { get; set; } = "";
    public string StateText { get; set; } = "";
}
/// <summary>
/// UI-строка override'а политики. Канонический ключ конфига — <see cref="ConfigKey"/>:
/// необязательный префикс актора «Voice:»/«MainLlm:» + имя группы или StableId
/// инструмента. <see cref="Key"/> — только суффикс (то, что вводит пользователь
/// в комбобокс), <see cref="Actor"/> — «» (общий, действует на обоих акторов),
/// «Voice» или «MainLlm». Присвоение Key с известным префиксом тоже разбирает
/// его в Actor — синк и resolver работают с одной канонической формой.
/// </summary>
public sealed class BuddyPolicyOverrideRow : INotifyPropertyChanged
{
    private string _key;
    private string _policy;
    private string _actor;

    public BuddyPolicyOverrideRow(string key = "", string policy = "Inherit", string actor = "")
    {
        (_actor, _key) = SplitActor(key, actor);
        _policy = policy;
    }

    /// <summary>
    /// Разбирает сырой ключ конфига на актора и суффикс. Известный префикс
    /// («Voice:»/«MainLlm:», регистр не важен) уходит в актора; неизвестный
    /// префикс остаётся частью ключа, актор из аргумента нормализуется к канону.
    /// </summary>
    private static (string Actor, string Key) SplitActor(string? rawKey, string? actor)
    {
        var key = rawKey ?? "";
        var knownActor = NormalizeActor(actor);
        var colon = key.IndexOf(':');
        if (colon > 0)
        {
            var prefix = NormalizeActor(key[..colon]);
            if (prefix.Length > 0)
                return (prefix, key[(colon + 1)..]);
        }
        return (knownActor, key);
    }

    /// <summary>Нормализация актора к канону: «» (общий) | «Voice» | «MainLlm».</summary>
    internal static string NormalizeActor(string? actor)
    {
        if (string.Equals(actor, "Voice", StringComparison.OrdinalIgnoreCase)) return "Voice";
        if (string.Equals(actor, "MainLlm", StringComparison.OrdinalIgnoreCase)) return "MainLlm";
        return "";
    }

    /// <summary>Имя группы/инструмента без префикса актора (поле ввода в UI).</summary>
    public string Key
    {
        get => _key;
        set
        {
            // Пользователь может вписать квалифицированный ключ прямо в поле —
            // разбираем как при загрузке из конфига. Без префикса в новом
            // значении текущий актор сохраняется (иначе правка ключа сбрасывала
            // бы выбранный Actor на общий).
            (_actor, _key) = SplitActor(value, _actor);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Key)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Actor)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ConfigKey)));
        }
    }

    /// <summary>Актор override'а: «» — общий (оба актора), «Voice», «MainLlm».</summary>
    public string Actor
    {
        get => _actor;
        set
        {
            _actor = NormalizeActor(value);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Actor)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ConfigKey)));
        }
    }

    /// <summary>Ключ записи в GroupOverrides/ToolOverrides: «Actor:Key» или «Key».</summary>
    public string ConfigKey => _actor.Length > 0 ? _actor + ":" + _key : _key;

    public string Policy
    {
        get => _policy;
        set { _policy = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Policy))); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
